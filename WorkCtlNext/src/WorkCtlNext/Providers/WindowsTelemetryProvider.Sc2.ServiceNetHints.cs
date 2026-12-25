using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WorkCtlNext.Providers;

public sealed partial class WindowsTelemetryProvider
{
    public sealed record PowerHintCacheState(
        DateTimeOffset? LastRefreshAttemptUtc,
        DateTimeOffset? LastSuccessfulObservationUtc,
        double? CachedObservationAgeSeconds,
        bool InRetryBackoff,
        bool LastRefreshFailed,
        string? LastRefreshError,
        int RetainedItemCount,
        bool IsFresh);

    private sealed record StringHintCache(
        long CapturedTimestamp,
        IReadOnlyList<(string Value, string Label)> Items,
        long LastRefreshAttemptTimestamp = 0,
        long LastRefreshAttemptUtcTicks = 0,
        long BackoffUntilTimestamp = 0,
        bool LastRefreshFailed = false,
        string? LastRefreshError = null);

    private StringHintCache _svcHintCache = new(0, []);
    private StringHintCache _gpuHintCache = new(0, []);
    private StringHintCache _netHintCache = new(0, []);
    private StringHintCache _powerPlanHintCache = new(0, []);
    private StringHintCache _powerModeHintCache = new(0, []);
    private int _svcRefreshInFlight;
    private int _gpuRefreshInFlight;
    private int _netRefreshInFlight;
    private int _powerPlanRefreshInFlight;
    private int _powerModeRefreshInFlight;
    private int _powerPlanBackgroundRefreshesStarted;
    private int _powerModeBackgroundRefreshesStarted;
    private long _powerPlanLastObservedUtcTicks;
    private long _powerModeLastObservedUtcTicks;
    internal Action? PowerPlanRefreshHookForTests;
    internal Action? PowerModeRefreshHookForTests;

    public SystemObservationEnvelope<ServiceListObservationResult> GetServiceList(string? stateFilter = null, int limit = 100)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        int clamped = Math.Clamp(limit, 1, 500);
        var degraded = new List<string>();

        (var raw, bool isComplete, string? err) = Win32HardwareObservabilityInterop.EnumerateServicesReadOnly(includeConfig: false);
        if (err is not null) degraded.Add(err);
        if (!isComplete && !degraded.Contains("service_inventory_incomplete")) degraded.Add("service_inventory_incomplete");

        IEnumerable<WindowsServiceObservation> query = raw.Select(r => new WindowsServiceObservation(
            r.ServiceName, r.DisplayName,
            Win32HardwareObservabilityInterop.MapServiceState(r.CurrentState),
            r.StartType,
            Win32HardwareObservabilityInterop.MapServiceType(r.ServiceType),
            r.ProcessId, r.Dependencies, r.AccessState,
            "standard_user", actualPriv, now));

        if (!string.IsNullOrWhiteSpace(stateFilter))
        {
            string sf = stateFilter.Trim();
            query = query.Where(s => s.CurrentState.Equals(sf, StringComparison.OrdinalIgnoreCase));
        }

        var list = query.OrderBy(s => s.ServiceName, StringComparer.OrdinalIgnoreCase).Take(clamped).ToList();
        string avail = err is not null ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");
        string prov = err is not null ? SystemObservationProvenance.Unavailable : SystemObservationProvenance.LiveProvider;

        var data = new ServiceListObservationResult(
            raw.Count, list.Count, stateFilter,
            "Enumerated via read-only SC_MANAGER_ENUMERATE_SERVICE. Services denying SERVICE_QUERY_STATUS to standard users are omitted by Windows SCM.",
            list);

        return new SystemObservationEnvelope<ServiceListObservationResult>(
            "1.0", "svc.list", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<ServiceInspectObservationResult> GetServiceInspect(string? serviceName)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return new SystemObservationEnvelope<ServiceInspectObservationResult>(
                "1.0", "svc.inspect", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "INVALID_ARGUMENT", actualPriv,
                ["service_name_required"],
                new ServiceInspectObservationResult(string.Empty, false, null, "Command-line arguments and service credentials are omitted by default."),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        string name = serviceName.Trim();
        (var raw, bool notFound, bool accessDenied, string? err) = Win32HardwareObservabilityInterop.InspectServiceReadOnly(name);
        if (notFound)
        {
            return new SystemObservationEnvelope<ServiceInspectObservationResult>(
                "1.0", "svc.inspect", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "NOT_FOUND", actualPriv,
                [$"service_not_found:{name}"],
                new ServiceInspectObservationResult(name, false, null, "Command-line arguments and service credentials are omitted by default."),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }
        if (accessDenied)
        {
            return new SystemObservationEnvelope<ServiceInspectObservationResult>(
                "1.0", "svc.inspect", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.AccessDenied, "ACCESS_DENIED", actualPriv,
                [$"service_access_denied:{name}"],
                new ServiceInspectObservationResult(name, true, null, "Command-line arguments and service credentials are omitted by default."),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }
        if (raw is null || err is not null)
        {
            return new SystemObservationEnvelope<ServiceInspectObservationResult>(
                "1.0", "svc.inspect", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "UNAVAILABLE", actualPriv,
                [err ?? "service_inspect_failed"],
                new ServiceInspectObservationResult(name, false, null, "Command-line arguments and service credentials are omitted by default."),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        var obs = new WindowsServiceObservation(
            raw.ServiceName, raw.DisplayName,
            Win32HardwareObservabilityInterop.MapServiceState(raw.CurrentState),
            raw.StartType,
            Win32HardwareObservabilityInterop.MapServiceType(raw.ServiceType),
            raw.ProcessId, raw.Dependencies, raw.AccessState,
            "standard_user", actualPriv, now);

        var degraded = raw.AccessState == "OK" ? new List<string>() : new List<string> { $"service_config:{raw.AccessState}" };
        return new SystemObservationEnvelope<ServiceInspectObservationResult>(
            "1.0", "svc.inspect", now, "WindowsTelemetryProvider",
            degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            degraded.Count == 0 ? "AVAILABLE" : "PARTIAL", actualPriv, degraded,
            new ServiceInspectObservationResult(name, true, obs, "Service binary command-line arguments and account credentials are omitted by default."),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public static string ClassifyNetworkInterface(NetworkInterfaceType type, OperationalStatus status, string name, string description)
    {
        if (type == NetworkInterfaceType.Loopback) return "Loopback";
        if (status != OperationalStatus.Up) return "Disconnected";
        string combined = $"{name} {description}";
        if (combined.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Wintun", StringComparison.OrdinalIgnoreCase))
            return "VPN";
        if (type == NetworkInterfaceType.Tunnel) return "Tunnel";
        if (combined.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("WSL", StringComparison.OrdinalIgnoreCase))
            return "Virtual";
        return "Physical";
    }

    public SystemObservationEnvelope<NetworkInterfacesObservationResult> GetNetworkInterfaces()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();
        var list = new List<NetworkInterfaceObservation>();

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var v4 = new List<string>();
                var v6 = new List<string>();
                int? mtu = null;
                try
                {
                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                            v4.Add(ua.Address.ToString());
                        else if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6)
                            v6.Add(ua.Address.ToString());
                    }
                    try { mtu = props.GetIPv4Properties()?.Mtu; } catch { }
                }
                catch { degraded.Add($"nic_props_unavailable:{nic.Name}"); }

                string cls = ClassifyNetworkInterface(nic.NetworkInterfaceType, nic.OperationalStatus, nic.Name, nic.Description);
                long? speed = nic.Speed > 0 ? nic.Speed : null;
                list.Add(new NetworkInterfaceObservation(
                    nic.Id, nic.Name, nic.Description, cls,
                    nic.NetworkInterfaceType.ToString(), nic.OperationalStatus.ToString(),
                    speed, mtu, v4, v6,
                    "Configured link speed reported by OS; does NOT represent measured network throughput or Internet connectivity."));
            }
        }
        catch (Exception ex) { degraded.Add($"network_interfaces_error:{ex.Message}"); }

        var data = new NetworkInterfacesObservationResult(
            list.Count,
            list.Count(i => i.OperationalState.Equals("Up", StringComparison.OrdinalIgnoreCase)),
            "MAC/physical hardware addresses are omitted by default for privacy.",
            list);

        string avail = list.Count == 0 && degraded.Count > 0 ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");
        string prov = list.Count == 0 && degraded.Count > 0 ? SystemObservationProvenance.Unavailable
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);

        return new SystemObservationEnvelope<NetworkInterfacesObservationResult>(
            "1.0", "net.interfaces", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<NetworkConnectionsObservationResult> GetNetworkConnections(
        string? protocol = null, string? state = null, int limit = 200)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        int clamped = Math.Clamp(limit, 1, 1000);

        (var raw, var errors) = Win32SystemObservabilityInterop.EnumeratePortEndpoints();
        var procMap = BuildPidIdentityMap();

        IEnumerable<Win32SystemObservabilityInterop.RawPortEndpoint> filtered = raw;
        if (!string.IsNullOrWhiteSpace(protocol))
            filtered = filtered.Where(e => e.Protocol.Equals(protocol.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(state))
            filtered = filtered.Where(e => string.Equals(e.State, state.Trim(), StringComparison.OrdinalIgnoreCase));

        var allFiltered = filtered.ToList();
        var mapped = allFiltered
            .Take(clamped)
            .Select(e => MapPortEndpoint(e, procMap, now))
            .ToList();

        var data = new NetworkConnectionsObservationResult(
            allFiltered.Count, mapped.Count, protocol, state, mapped,
            "Reuses SC.1.1 IP Helper table parser. No reverse DNS or external probes. Wildcard listeners do not prove public Internet exposure.");

        return new SystemObservationEnvelope<NetworkConnectionsObservationResult>(
            "1.0", "net.connections", now, "WindowsTelemetryProvider",
            errors.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            errors.Count == 0 ? "AVAILABLE" : "PARTIAL", actualPriv, errors, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    // --- Non-blocking monotonic-TTL dynamic completion hint caches (SC.2) ---
    private IReadOnlyList<(string Value, string Label)> GetCachedStringHints(
        ref StringHintCache cache, ref int inFlight, Action refreshAction, int maxCount)
    {
        var current = Volatile.Read(ref cache);
        int clamped = Math.Clamp(maxCount, 1, 50);
        bool fresh = IsCacheFresh(current.CapturedTimestamp);
        if (!fresh)
        {
            long nowTs = Stopwatch.GetTimestamp();
            bool inBackoff = current.BackoffUntilTimestamp > 0 && nowTs < current.BackoffUntilTimestamp;
            if (!inBackoff && Interlocked.CompareExchange(ref inFlight, 1, 0) == 0)
            {
                _ = Task.Run(() =>
                {
                    try { refreshAction(); }
                    catch { }
                    finally { /* cleared by caller lambda */ }
                });
            }
            return [];
        }
        return current.Items.Count <= clamped ? current.Items : current.Items.Take(clamped).ToList();
    }

    public IReadOnlyList<(string Value, string Label)> GetCachedServiceHints(int maxCount = 25)
        => GetCachedStringHints(ref _svcHintCache, ref _svcRefreshInFlight, () =>
        {
            try { RefreshServiceHintsSync(512); }
            finally { Volatile.Write(ref _svcRefreshInFlight, 0); }
        }, maxCount);

    public IReadOnlyList<(string Value, string Label)> GetCachedGpuAdapterHints(int maxCount = 10)
        => GetCachedStringHints(ref _gpuHintCache, ref _gpuRefreshInFlight, () =>
        {
            try { RefreshGpuAdapterHintsSync(10); }
            finally { Volatile.Write(ref _gpuRefreshInFlight, 0); }
        }, maxCount);

    public IReadOnlyList<(string Value, string Label)> GetCachedNetworkInterfaceHints(int maxCount = 20)
        => GetCachedStringHints(ref _netHintCache, ref _netRefreshInFlight, () =>
        {
            try { RefreshNetworkInterfaceHintsSync(20); }
            finally { Volatile.Write(ref _netRefreshInFlight, 0); }
        }, maxCount);

    public IReadOnlyList<(string Value, string Label)> GetCachedPowerPlanHints(int maxCount = 10)
        => GetCachedStringHints(ref _powerPlanHintCache, ref _powerPlanRefreshInFlight, () =>
        {
            Interlocked.Increment(ref _powerPlanBackgroundRefreshesStarted);
            try
            {
                if (PowerPlanRefreshHookForTests is not null) PowerPlanRefreshHookForTests();
                else RefreshPowerPlanHintsSync(10);
            }
            catch (Exception ex)
            {
                // NI-P03: Never refresh observation freshness timestamp on failure; record attempt + retry backoff while retaining old items/age.
                var cur = Volatile.Read(ref _powerPlanHintCache);
                long nowTs = Stopwatch.GetTimestamp();
                long backoffUntil = nowTs + (long)(Stopwatch.Frequency * 5.0);
                Volatile.Write(ref _powerPlanHintCache, new StringHintCache(
                    cur.CapturedTimestamp, cur.Items,
                    LastRefreshAttemptTimestamp: nowTs,
                    LastRefreshAttemptUtcTicks: DateTimeOffset.UtcNow.UtcTicks,
                    BackoffUntilTimestamp: backoffUntil,
                    LastRefreshFailed: true,
                    LastRefreshError: ex.GetType().Name));
            }
            finally { Volatile.Write(ref _powerPlanRefreshInFlight, 0); }
        }, maxCount);

    public IReadOnlyList<(string Value, string Label)> GetCachedPowerModeHints(int maxCount = 10)
        => GetCachedStringHints(ref _powerModeHintCache, ref _powerModeRefreshInFlight, () =>
        {
            Interlocked.Increment(ref _powerModeBackgroundRefreshesStarted);
            try
            {
                if (PowerModeRefreshHookForTests is not null) PowerModeRefreshHookForTests();
                else RefreshPowerModeHintsSync();
            }
            catch (Exception ex)
            {
                // NI-P03: Never refresh observation freshness timestamp on failure; record attempt + retry backoff while retaining old items/age.
                var cur = Volatile.Read(ref _powerModeHintCache);
                long nowTs = Stopwatch.GetTimestamp();
                long backoffUntil = nowTs + (long)(Stopwatch.Frequency * 5.0);
                Volatile.Write(ref _powerModeHintCache, new StringHintCache(
                    cur.CapturedTimestamp, cur.Items,
                    LastRefreshAttemptTimestamp: nowTs,
                    LastRefreshAttemptUtcTicks: DateTimeOffset.UtcNow.UtcTicks,
                    BackoffUntilTimestamp: backoffUntil,
                    LastRefreshFailed: true,
                    LastRefreshError: ex.GetType().Name));
            }
            finally { Volatile.Write(ref _powerModeRefreshInFlight, 0); }
        }, maxCount);

    internal (int PlanRefreshesStarted, int ModeRefreshesStarted, DateTimeOffset? PlanObservedUtc, DateTimeOffset? ModeObservedUtc, bool PlanInFlight, bool ModeInFlight) GetPowerHintCacheDiagnostics()
    {
        long pTicks = Volatile.Read(ref _powerPlanLastObservedUtcTicks);
        long mTicks = Volatile.Read(ref _powerModeLastObservedUtcTicks);
        return (
            Volatile.Read(ref _powerPlanBackgroundRefreshesStarted),
            Volatile.Read(ref _powerModeBackgroundRefreshesStarted),
            pTicks > 0 ? new DateTimeOffset(pTicks, TimeSpan.Zero) : null,
            mTicks > 0 ? new DateTimeOffset(mTicks, TimeSpan.Zero) : null,
            Volatile.Read(ref _powerPlanRefreshInFlight) != 0,
            Volatile.Read(ref _powerModeRefreshInFlight) != 0);
    }

    public PowerHintCacheState GetPowerHintCacheState(string kind)
    {
        bool isPlan = string.Equals(kind, "plan", StringComparison.OrdinalIgnoreCase);
        var cur = Volatile.Read(ref isPlan ? ref _powerPlanHintCache : ref _powerModeHintCache);
        long obsTicks = Volatile.Read(ref isPlan ? ref _powerPlanLastObservedUtcTicks : ref _powerModeLastObservedUtcTicks);
        DateTimeOffset? obsUtc = obsTicks > 0 ? new DateTimeOffset(obsTicks, TimeSpan.Zero) : null;
        DateTimeOffset? attemptUtc = cur.LastRefreshAttemptUtcTicks > 0
            ? new DateTimeOffset(cur.LastRefreshAttemptUtcTicks, TimeSpan.Zero)
            : obsUtc;
        double? ageSec = obsUtc.HasValue ? Math.Max(0, (DateTimeOffset.UtcNow - obsUtc.Value).TotalSeconds) : null;
        bool inBackoff = cur.BackoffUntilTimestamp > 0 && Stopwatch.GetTimestamp() < cur.BackoffUntilTimestamp;
        return new PowerHintCacheState(
            attemptUtc, obsUtc, ageSec, inBackoff,
            cur.LastRefreshFailed, cur.LastRefreshError,
            cur.Items.Count, IsCacheFresh(cur.CapturedTimestamp));
    }

    internal void ExpirePowerHintCachesForTests()
    {
        Volatile.Write(ref _powerPlanHintCache, new StringHintCache(0, []));
        Volatile.Write(ref _powerModeHintCache, new StringHintCache(0, []));
    }

    public void RefreshPowerModeHintsSync()
    {
        var statusEnv = GetPowerModeStatus();
        var status = statusEnv.Data;
        var items = new List<(string Value, string Label)>();
        foreach (var m in BuildDocumentedPowerModeCatalog(status))
        {
            var tags = new List<string>();
            if (string.Equals(status.ConfiguredAcModeKey, m.ModeKey, StringComparison.OrdinalIgnoreCase)) tags.Add("AC configured");
            if (string.Equals(status.ConfiguredDcModeKey, m.ModeKey, StringComparison.OrdinalIgnoreCase)) tags.Add("DC configured");
            string suffix = tags.Count > 0 ? $" ({string.Join(", ", tags)})" : string.Empty;
            items.Add((m.ModeKey, $"{m.DisplayName}{suffix}"));
        }
        Volatile.Write(ref _powerModeLastObservedUtcTicks, statusEnv.ObservedAtUtc.UtcTicks);
        Volatile.Write(ref _powerModeHintCache, new StringHintCache(Stopwatch.GetTimestamp(), items));
    }

    public void RefreshServiceHintsSync(int maxCount = 512)
    {
        (var raw, _, _) = Win32HardwareObservabilityInterop.EnumerateServicesReadOnly(includeConfig: false);
        var items = raw.OrderBy(s => s.ServiceName, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(maxCount, 1, 512))
            .Select(s => (s.ServiceName, $"{s.DisplayName} ({Win32HardwareObservabilityInterop.MapServiceState(s.CurrentState)})"))
            .ToList();
        _svcHintCache = new StringHintCache(Stopwatch.GetTimestamp(), items);
    }

    public void RefreshGpuAdapterHintsSync(int maxCount = 10)
    {
        (var raw, _) = Win32HardwareObservabilityInterop.EnumerateDxgiAdapters();
        var items = raw.Take(Math.Clamp(maxCount, 1, 10))
            .Select(a => (a.AdapterLuid, a.Description))
            .ToList();
        _gpuHintCache = new StringHintCache(Stopwatch.GetTimestamp(), items);
    }

    public void RefreshNetworkInterfaceHintsSync(int maxCount = 20)
    {
        var items = NetworkInterface.GetAllNetworkInterfaces()
            .Take(Math.Clamp(maxCount, 1, 20))
            .Select(n => (n.Name, $"{n.NetworkInterfaceType} ({n.OperationalStatus})"))
            .ToList();
        _netHintCache = new StringHintCache(Stopwatch.GetTimestamp(), items);
    }

    public void RefreshPowerPlanHintsSync(int maxCount = 10)
    {
        (var raw, _, _) = Win32HardwareObservabilityInterop.EnumeratePowerPlans();
        var items = raw.Take(Math.Clamp(maxCount, 1, 10))
            .Select(p => (p.PlanGuid.ToString("D"), p.IsActive ? $"{p.DisplayName} (active)" : p.DisplayName))
            .ToList();
        Volatile.Write(ref _powerPlanLastObservedUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        Volatile.Write(ref _powerPlanHintCache, new StringHintCache(Stopwatch.GetTimestamp(), items));
    }

    /// <summary>
    /// Lightweight, evidence-bound SC.2 signals for SharedIntelligenceService.
    /// Never invokes nvidia-smi / gpu.deep, never recommends fan/power/process mutations from unverified data.
    /// </summary>
    public IReadOnlyList<string> GetLightweightSystemIntelligenceSignals()
    {
        var signals = new List<string>();
        var pwr = GetPowerStatus();
        if (pwr.Data.ChargingState == "Discharging")
            signals.Add($"power: battery discharging ({pwr.Data.BatteryPercent?.ToString() ?? "unknown"}%)");
        if (pwr.Data.BatterySaverEnabled == true)
            signals.Add("power: battery_saver_enabled");
        var therm = GetThermalStatus();
        if (therm.Data.CpuPackageTempAvailability == "UNAVAILABLE_STANDARD_USER")
            signals.Add("thermal: cpu_package_temperature_unavailable_standard_user");
        return signals;
    }
}
