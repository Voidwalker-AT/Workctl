using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace WorkCtlNext.Providers;

public sealed partial class WindowsMachineProvider
{
    private static readonly object StaticHardwareLock = new();
    private static SystemHardwareObservation? _cachedHardware;
    private static IReadOnlyList<string> _cachedHardwareDegraded = [];
    private static DateTimeOffset _cachedHardwareAtUtc = DateTimeOffset.MinValue;
    private static readonly TimeSpan StaticHardwareTtl = TimeSpan.FromMinutes(10);

    private static string CurrentPrivilege() => Win32SystemObservabilityInterop.QueryActualExecutionPrivilege();

    public SystemObservationEnvelope<SystemSummaryObservation> GetSystemSummary()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();
        var mem = Win32SystemObservabilityInterop.ReadMemoryMetrics();
        if (!string.IsNullOrWhiteSpace(mem.Error))
            degraded.Add($"memory: {mem.Error}");

        var hw = GetSystemHardwareInternal(degraded);
        var sec = GetSystemSecurityInternal(degraded);

        var diskErrors = new List<string>();
        int procCount = ReadProcessCount(diskErrors);
        degraded.AddRange(diskErrors);

        int readyVols = 0;
        long totalVolBytes = 0;
        long availVolBytes = 0;
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                readyVols++;
                totalVolBytes += d.TotalSize;
                availVolBytes += d.AvailableFreeSpace;
            }
            catch (Exception ex)
            {
                degraded.Add($"volume:{d.Name}:{ex.GetType().Name}");
            }
        }

        var memAcct = new SystemMemoryAccounting(
            InstalledPhysicalBytes: mem.InstalledPhysicalBytes,
            UsablePhysicalBytes: mem.UsablePhysicalBytes,
            AvailablePhysicalBytes: mem.AvailablePhysicalBytes,
            CommittedBytes: mem.CommittedBytes,
            CommitLimitBytes: mem.CommitLimitBytes,
            MemoryLoadPercent: mem.MemoryLoadPercent,
            AccountingNote: "Physical RAM (installed/usable/available) is reported separately from virtual commit (committed/commitLimit).");

        var summary = new SystemSummaryObservation(
            OsEdition: hw.OsEdition,
            OsBuild: hw.OsBuild,
            OsArchitecture: RuntimeInformation.OSArchitecture.ToString(),
            CpuModel: hw.CpuModel,
            PhysicalCores: hw.PhysicalCores,
            LogicalProcessors: hw.LogicalProcessors,
            UptimeSeconds: Math.Max(0, Environment.TickCount64 / 1000L),
            Memory: memAcct,
            ProcessCount: procCount,
            ReadyVolumeCount: readyVols,
            TotalVolumeBytes: totalVolBytes,
            AvailableVolumeBytes: availVolBytes,
            SecuritySummary: $"UAC={sec.UacState}, VBS={sec.VbsConfiguredState}, HVCI={sec.HvciConfiguredState}, Elevation={sec.ElevationState}");

        string prov = degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial;
        return new SystemObservationEnvelope<SystemSummaryObservation>(
            "1.0", "sys.summary", now, "WindowsMachineProvider", prov,
            degraded.Count == 0 ? "AVAILABLE" : "DEGRADED", actualPriv, degraded, summary,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<SystemHealthObservation> GetSystemHealth()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();
        var signals = new List<string>();
        var mem = Win32SystemObservabilityInterop.ReadMemoryMetrics();
        if (!string.IsNullOrWhiteSpace(mem.Error))
            degraded.Add($"memory: {mem.Error}");

        double? highestUsed = null;
        int unready = 0;
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) { unready++; continue; }
                if (d.TotalSize > 0)
                {
                    long usedBytes = Math.Max(0, d.TotalSize - d.TotalFreeSpace);
                    double usedPct = Math.Round((double)usedBytes / d.TotalSize * 100.0, 1);
                    if (highestUsed is null || usedPct > highestUsed.Value) highestUsed = usedPct;
                    if (usedPct >= 90.0) signals.Add($"Volume {d.Name.TrimEnd('\\')} is {usedPct:F1}% full.");
                }
            }
            catch (Exception ex) { degraded.Add($"volume:{d.Name}:{ex.GetType().Name}"); }
        }

        if (mem.MemoryLoadPercent is >= 90) signals.Add($"High physical memory load ({mem.MemoryLoadPercent}%).");
        if (degraded.Count > 0) signals.Add($"Partial telemetry ({degraded.Count} degraded probe(s)).");

        var procErrors = new List<string>();
        int procCount = ReadProcessCount(procErrors);
        degraded.AddRange(procErrors);

        string overall = degraded.Count > 0 ? "DEGRADED" : signals.Count > 0 ? "WARNING" : "OK";
        var data = new SystemHealthObservation(overall, mem.MemoryLoadPercent, highestUsed, procCount, unready, signals);

        return new SystemObservationEnvelope<SystemHealthObservation>(
            "1.0", "sys.health", now, "WindowsMachineProvider",
            degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            degraded.Count == 0 ? "AVAILABLE" : "DEGRADED", actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<SystemHardwareObservation> GetSystemHardware()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();
        var data = GetSystemHardwareInternal(degraded);
        string prov = degraded.Count > 0
            ? SystemObservationProvenance.Partial
            : (data.FromStaticCache ? SystemObservationProvenance.CachedProvider : SystemObservationProvenance.LiveProvider);

        return new SystemObservationEnvelope<SystemHardwareObservation>(
            "1.0", "sys.hardware", now, "WindowsMachineProvider", prov,
            degraded.Count == 0 ? "AVAILABLE" : "DEGRADED", actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<SystemSecurityObservation> GetSystemSecurity()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();
        var data = GetSystemSecurityInternal(degraded);
        return new SystemObservationEnvelope<SystemSecurityObservation>(
            "1.0", "sys.security", now, "WindowsMachineProvider",
            degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            degraded.Count == 0 ? "AVAILABLE" : "DEGRADED", actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    /// <summary>
    /// Test helper to seed a degraded hardware cache entry and verify SC11-11 degraded preservation on cache hit.
    /// </summary>
    internal static void SeedHardwareCacheForTests(SystemHardwareObservation observation, IReadOnlyList<string> degradedReasons)
    {
        lock (StaticHardwareLock)
        {
            _cachedHardware = observation;
            _cachedHardwareDegraded = degradedReasons.ToList();
            _cachedHardwareAtUtc = DateTimeOffset.UtcNow;
        }
    }

    internal static void ClearHardwareCacheForTests()
    {
        lock (StaticHardwareLock)
        {
            _cachedHardware = null;
            _cachedHardwareDegraded = [];
            _cachedHardwareAtUtc = DateTimeOffset.MinValue;
        }
    }

    private SystemHardwareObservation GetSystemHardwareInternal(List<string> degraded)
    {
        lock (StaticHardwareLock)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_cachedHardware is not null && (now - _cachedHardwareAtUtc) < StaticHardwareTtl)
            {
                if (_cachedHardwareDegraded.Count > 0)
                    degraded.AddRange(_cachedHardwareDegraded);
                return _cachedHardware with
                {
                    FromStaticCache = true,
                    OriginalDegradedReasons = _cachedHardwareDegraded,
                    Completeness = _cachedHardwareDegraded.Count == 0 ? "COMPLETE" : "PARTIAL"
                };
            }

            var localDegraded = new List<string>();
            string cpuName = ReadCpuName(out string? cpuErr);
            if (cpuErr is not null) localDegraded.Add($"cpu: {cpuErr}");

            (string edition, string build) = ReadOsRegistryIdentity();
            int? physCores = Win32SystemObservabilityInterop.TryGetPhysicalCoreCount();
            if (physCores is null) localDegraded.Add("cpu: physical_core_count_unavailable");

            var mem = Win32SystemObservabilityInterop.ReadMemoryMetrics();
            if (!string.IsNullOrWhiteSpace(mem.Error)) localDegraded.Add($"memory: {mem.Error}");

            var adapters = ReadDisplayAdaptersFromRegistry();

            var fresh = new SystemHardwareObservation(
                edition, build, cpuName, physCores, Environment.ProcessorCount,
                mem.InstalledPhysicalBytes, mem.UsablePhysicalBytes, adapters, false, now,
                OriginalDegradedReasons: localDegraded,
                Completeness: localDegraded.Count == 0 ? "COMPLETE" : "PARTIAL");

            _cachedHardware = fresh;
            _cachedHardwareDegraded = localDegraded;
            _cachedHardwareAtUtc = now;
            if (localDegraded.Count > 0)
                degraded.AddRange(localDegraded);
            return fresh;
        }
    }

    private static (string Edition, string Build) ReadOsRegistryIdentity()
    {
        string fallbackEdition = RuntimeInformation.OSDescription.Trim();
        string fallbackBuild = Environment.OSVersion.Version.Build.ToString();
        if (!OperatingSystem.IsWindows()) return (fallbackEdition, fallbackBuild);
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key is null) return (fallbackEdition, fallbackBuild);
            string product = key.GetValue("ProductName")?.ToString()?.Trim() ?? fallbackEdition;
            string currentBuild = key.GetValue("CurrentBuildNumber")?.ToString()?.Trim() ?? fallbackBuild;
            string? ubr = key.GetValue("UBR")?.ToString()?.Trim();
            if (int.TryParse(currentBuild, out int bNum) && bNum >= 22000 && product.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
                product = product.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
            return (product, string.IsNullOrWhiteSpace(ubr) ? currentBuild : $"{currentBuild}.{ubr}");
        }
        catch { return (fallbackEdition, fallbackBuild); }
    }

    private static IReadOnlyList<DisplayAdapterSummary> ReadDisplayAdaptersFromRegistry()
    {
        var list = new List<DisplayAdapterSummary>();
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (classKey is null) return list;
            foreach (string sub in classKey.GetSubKeyNames())
            {
                if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
                try
                {
                    using RegistryKey? dev = classKey.OpenSubKey(sub);
                    string? desc = dev?.GetValue("DriverDesc")?.ToString()?.Trim();
                    string? ver = dev?.GetValue("DriverVersion")?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(desc))
                        list.Add(new DisplayAdapterSummary(
                            desc, ver, "HKLM_DisplayClassRegistry_InstalledAdapter",
                            "Registered display-class registry entry; does not prove active GPU telemetry or rendering load."));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static SystemSecurityObservation GetSystemSecurityInternal(List<string> degraded)
    {
        string uacState = SystemObservationProvenance.Unknown;
        int? enableLua = null;
        string vbsState = SystemObservationProvenance.Unknown;
        string hvciState = SystemObservationProvenance.Unknown;
        string elevState = SystemObservationProvenance.Unknown;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using WindowsIdentity id = WindowsIdentity.GetCurrent();
                elevState = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator) ? "ELEVATED_ADMIN" : "STANDARD_USER";
            }
            catch { elevState = SystemObservationProvenance.Unknown; }

            try
            {
                object? lua = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", null);
                if (lua is int i) { enableLua = i; uacState = i == 1 ? "ENABLED" : "DISABLED"; }
            }
            catch (UnauthorizedAccessException) { uacState = SystemObservationProvenance.AccessDenied; degraded.Add("security:uac:ACCESS_DENIED"); }
            catch (Exception ex) { degraded.Add($"security:uac:{ex.GetType().Name}"); }

            try
            {
                object? vbs = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity", null);
                if (vbs is int v) vbsState = v != 0 ? "CONFIGURED_ENABLED" : "CONFIGURED_DISABLED";
            }
            catch (UnauthorizedAccessException) { vbsState = SystemObservationProvenance.AccessDenied; degraded.Add("security:vbs:ACCESS_DENIED"); }
            catch { }

            try
            {
                object? hvci = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", null);
                if (hvci is int h) hvciState = h != 0 ? "CONFIGURED_ENABLED" : "CONFIGURED_DISABLED";
            }
            catch (UnauthorizedAccessException) { hvciState = SystemObservationProvenance.AccessDenied; degraded.Add("security:hvci:ACCESS_DENIED"); }
            catch { }
        }

        return new SystemSecurityObservation(
            uacState, enableLua, vbsState, hvciState, elevState,
            "Read-only registry/token observation. Configured VBS/HVCI registry state does not modify OS security settings.");
    }
}
