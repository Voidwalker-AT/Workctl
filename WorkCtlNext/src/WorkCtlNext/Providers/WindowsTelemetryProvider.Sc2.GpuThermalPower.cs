using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace WorkCtlNext.Providers;

public sealed partial class WindowsTelemetryProvider
{
    private static readonly SemaphoreSlim GpuDeepGate = new(1, 1);

    public SystemObservationEnvelope<GpuStatusObservationResult> GetGpuStatus()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        (var dxgiAdapters, string? dxgiErr) = Win32HardwareObservabilityInterop.EnumerateDxgiAdapters();
        if (dxgiErr is not null) degraded.Add(dxgiErr);

        (var wddmMem, string? wddmErr) = Win32HardwareObservabilityInterop.ReadWddmAdapterMemory();
        if (wddmErr is not null) degraded.Add(wddmErr);

        var adapters = new List<GpuAdapterObservation>(dxgiAdapters.Count);
        int physCount = 0;
        int swCount = 0;
        bool hasIntel = false;
        bool hasNvidia = false;

        foreach (var a in dxgiAdapters)
        {
            string vendor = Win32HardwareObservabilityInterop.ResolveVendorName(a.VendorId);
            string adapterType = a.IsSoftwareAdapter ? "software"
                : (a.DedicatedVideoMemoryBytes >= 512L * 1024 * 1024 ? "discrete_or_dedicated_physical" : "integrated_physical");
            if (a.IsSoftwareAdapter) swCount++;
            else
            {
                physCount++;
                if (a.VendorId == 0x8086) hasIntel = true;
                if (a.VendorId == 0x10DE) hasNvidia = true;
            }

            wddmMem.TryGetValue(a.AdapterLuid, out var wMem);
            adapters.Add(new GpuAdapterObservation(
                a.AdapterLuid, a.VendorId, vendor, a.DeviceId, a.Description, adapterType, a.IsSoftwareAdapter,
                a.DedicatedVideoMemoryBytes, a.DedicatedSystemMemoryBytes, a.SharedSystemMemoryBytes,
                wMem?.DedicatedUsageBytes, wMem?.SharedUsageBytes,
                a.CallingProcessLocalBudgetBytes, a.CallingProcessLocalUsageBytes,
                GlobalVramAvailabilityStatus: "UNKNOWN",
                DriverVersion: null,
                Provenance: wMem is not null ? "DXGI_ENUM_ADAPTERS1+WDDM_PDH_ADAPTER_MEMORY" : "DXGI_ENUM_ADAPTERS1"));
        }

        string availability = dxgiAdapters.Count == 0 ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");
        string prov = dxgiAdapters.Count == 0 ? SystemObservationProvenance.Unavailable
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);

        var data = new GpuStatusObservationResult(
            adapters.Count, physCount, swCount, hasIntel && hasNvidia,
            "Lightweight DXGI + WDDM PDH observation; does not invoke nvidia-smi or NVML. Discrete GPU wake behavior via DXGI/PDH is NOT_MEASURED unless externally instrumented.",
            adapters);

        return new SystemObservationEnvelope<GpuStatusObservationResult>(
            "1.0", "gpu.status", now, "WindowsTelemetryProvider", prov, availability, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<GpuProcsObservationResult> GetGpuProcs(int limit = 50)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        int clamped = Math.Clamp(limit, 1, 200);
        var degraded = new List<string>();

        (var dxgiAdapters, string? dxgiErr) = Win32HardwareObservabilityInterop.EnumerateDxgiAdapters();
        if (dxgiErr is not null) degraded.Add(dxgiErr);
        var luidDesc = dxgiAdapters.ToDictionary(a => a.AdapterLuid, a => a.Description, StringComparer.OrdinalIgnoreCase);

        (var rawProcs, string? wddmErr) = Win32HardwareObservabilityInterop.ReadWddmProcessGpu();
        if (wddmErr is not null) degraded.Add(wddmErr);

        var pidMap = BuildPidIdentityMap();
        var list = new List<GpuProcessObservation>(rawProcs.Count);
        foreach (var rp in rawProcs)
        {
            string? pName = null;
            DateTimeOffset? createdUtc = null;
            string attr;
            if (pidMap.TryGetValue(rp.Pid, out var rec))
            {
                pName = rec.Name;
                createdUtc = rec.CreationTimeUtcTicks > 0 ? new DateTimeOffset(rec.CreationTimeUtcTicks, TimeSpan.Zero) : null;
                attr = (!rec.AccessDenied && createdUtc.HasValue) ? "VERIFIED_IDENTITY" : "OBSERVED_PID_ONLY";
            }
            else
            {
                attr = "UNRESOLVED";
            }

            luidDesc.TryGetValue(rp.AdapterLuid, out string? desc);
            list.Add(new GpuProcessObservation(
                rp.Pid, createdUtc, pName, attr, rp.AdapterLuid, desc,
                rp.DedicatedUsageBytes, rp.SharedUsageBytes,
                rp.BusiestEnginePercent, rp.BusiestEngineType, rp.EngineCount));
        }

        var ordered = list
            .OrderByDescending(x => x.DedicatedMemoryBytes ?? -1L)
            .ThenByDescending(x => x.SharedMemoryBytes ?? -1L)
            .ThenBy(x => x.Pid)
            .Take(clamped)
            .ToList();

        string avail = wddmErr is not null ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");
        string prov = wddmErr is not null ? SystemObservationProvenance.Unavailable
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);

        var data = new GpuProcsObservationResult(
            ordered.Count,
            "WDDM GPU Process Memory counters joined by (Pid, LUID) to Toolhelp32+GetProcessTimes identity; engine utilization is busiest-engine duty cycle when sampled, never summed across engines.",
            ordered);

        return new SystemObservationEnvelope<GpuProcsObservationResult>(
            "1.0", "gpu.procs", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public static GpuDeepDeviceObservation ParseNvidiaSmiCsvLine(string line)
    {
        string[] parts = line.Split(',');
        var unavail = new List<string>();
        string? Field(int idx, string name)
        {
            if (idx >= parts.Length) { unavail.Add(name); return null; }
            string v = parts[idx].Trim();
            if (string.IsNullOrEmpty(v) || v.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
                v.Equals("[N/A]", StringComparison.OrdinalIgnoreCase) ||
                v.Contains("Not Supported", StringComparison.OrdinalIgnoreCase))
            {
                unavail.Add(name);
                return null;
            }
            return v;
        }
        double? ParseDouble(int idx, string name)
        {
            string? raw = Field(idx, name);
            if (raw is null) return null;
            string token = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
            unavail.Add(name);
            return null;
        }
        long? ParseMiBToBytes(int idx, string name)
        {
            double? mib = ParseDouble(idx, name);
            return mib.HasValue ? (long)Math.Round(mib.Value * 1024.0 * 1024.0) : null;
        }
        int? ParseInt(int idx, string name)
        {
            double? d = ParseDouble(idx, name);
            return d.HasValue ? (int)Math.Round(d.Value) : null;
        }

        return new GpuDeepDeviceObservation(
            Name: Field(0, "name"),
            DriverVersion: Field(1, "driver_version"),
            MemoryTotalBytes: ParseMiBToBytes(2, "memory.total"),
            MemoryUsedBytes: ParseMiBToBytes(3, "memory.used"),
            MemoryFreeBytes: ParseMiBToBytes(4, "memory.free"),
            GpuUtilizationPercent: ParseDouble(5, "utilization.gpu"),
            MemoryUtilizationPercent: ParseDouble(6, "utilization.memory"),
            TemperatureCelsius: ParseDouble(7, "temperature.gpu"),
            PowerDrawWatts: ParseDouble(8, "power.draw"),
            PowerLimitWatts: ParseDouble(9, "power.limit"),
            GraphicsClockMhz: ParseInt(10, "clocks.current.graphics"),
            MemoryClockMhz: ParseInt(11, "clocks.current.memory"),
            PerformanceState: Field(12, "pstate"),
            UnavailableFields: unavail);
    }

    public async Task<SystemObservationEnvelope<GpuDeepObservationResult>> GetGpuDeepAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        const string wakeNote = "Explicit on-demand NVIDIA deep inspection may wake a suspended discrete GPU. Never invoked during routine status or completion.";

        string smiPath = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(smiPath))
        {
            return new SystemObservationEnvelope<GpuDeepObservationResult>(
                "1.0", "gpu.deep", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "UNAVAILABLE", actualPriv,
                ["nvidia_smi_not_found"],
                new GpuDeepObservationResult(smiPath, -1, "nvidia-smi.exe not found in System32.", wakeNote, []),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        if (!await GpuDeepGate.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false))
        {
            return new SystemObservationEnvelope<GpuDeepObservationResult>(
                "1.0", "gpu.deep", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Timeout, "UNAVAILABLE", actualPriv,
                ["gpu_deep_concurrency_limit"],
                new GpuDeepObservationResult(smiPath, -1, "Another gpu.deep inspection is already running.", wakeNote, []),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            var psi = new ProcessStartInfo
            {
                FileName = smiPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--query-gpu=name,driver_version,memory.total,memory.used,memory.free,utilization.gpu,utilization.memory,temperature.gpu,power.draw,power.limit,clocks.current.graphics,clocks.current.memory,pstate");
            psi.ArgumentList.Add("--format=csv,noheader");

            using var proc = Process.Start(psi);
            if (proc is null)
                return new SystemObservationEnvelope<GpuDeepObservationResult>(
                    "1.0", "gpu.deep", now, "WindowsTelemetryProvider",
                    SystemObservationProvenance.Unavailable, "UNAVAILABLE", actualPriv,
                    ["nvidia_smi_spawn_failed"],
                    new GpuDeepObservationResult(smiPath, -1, "Failed to start nvidia-smi.exe.", wakeNote, []),
                    RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);

            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            string stdout = (await outTask.ConfigureAwait(false)).Trim();
            string stderr = (await errTask.ConfigureAwait(false)).Trim();
            if (stdout.Length > 65536) stdout = stdout[..65536];

            if (proc.ExitCode != 0)
            {
                string errText = !string.IsNullOrWhiteSpace(stderr) ? stderr : (!string.IsNullOrWhiteSpace(stdout) ? stdout : $"exit_code:{proc.ExitCode}");
                return new SystemObservationEnvelope<GpuDeepObservationResult>(
                    "1.0", "gpu.deep", now, "WindowsTelemetryProvider",
                    SystemObservationProvenance.Unavailable, "UNAVAILABLE", actualPriv,
                    [$"nvml_provider_error:{errText}"],
                    new GpuDeepObservationResult(smiPath, proc.ExitCode, errText, wakeNote, []),
                    RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
            }

            var devices = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(ParseNvidiaSmiCsvLine)
                .ToList();
            bool partial = devices.Any(d => d.UnavailableFields.Count > 0);
            var degraded = partial ? new List<string> { "nvidia_mobile_partial_fields_na" } : new List<string>();
            return new SystemObservationEnvelope<GpuDeepObservationResult>(
                "1.0", "gpu.deep", now, "WindowsTelemetryProvider",
                partial ? SystemObservationProvenance.Partial : SystemObservationProvenance.LiveProvider,
                partial ? "PARTIAL" : "AVAILABLE", actualPriv, degraded,
                new GpuDeepObservationResult(smiPath, 0, null, wakeNote, devices),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }
        catch (OperationCanceledException)
        {
            return new SystemObservationEnvelope<GpuDeepObservationResult>(
                "1.0", "gpu.deep", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Timeout, "UNAVAILABLE", actualPriv,
                ["nvidia_smi_timeout_or_cancelled"],
                new GpuDeepObservationResult(smiPath, -1, "nvidia-smi timed out or was cancelled.", wakeNote, []),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }
        finally { GpuDeepGate.Release(); }
    }

    public SystemObservationEnvelope<ThermalStatusObservationResult> GetThermalStatus()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string> { "cpu_package_temperature_unavailable_standard_user" };

        (var zones, string? err) = Win32HardwareObservabilityInterop.ReadAcpiThermalZones();
        if (err is not null) degraded.Add(err);

        var sensors = zones.Select(z => new ThermalSensorObservation(
            z.InstanceName,
            SensorType: "acpi_thermal_zone",
            Provider: "WindowsPdhThermalZoneInformation",
            TemperatureCelsius: z.Celsius,
            Unit: "Celsius",
            ObservedAtUtc: now,
            Freshness: "LIVE",
            Availability: "AVAILABLE",
            RequiredPrivilege: "standard_user",
            Note: "ACPI thermal zone reading; NOT a verified CPU package temperature.")).ToList();

        string avail = sensors.Count > 0 ? "PARTIAL" : "UNAVAILABLE";
        string prov = sensors.Count > 0 ? SystemObservationProvenance.Partial : SystemObservationProvenance.Unavailable;

        var data = new ThermalStatusObservationResult(
            sensors.Count,
            CpuPackageTempAvailability: "UNAVAILABLE_STANDARD_USER",
            OmenMonStatus: "OMENMON_TELEMETRY_DEFERRED_TO_SC6",
            Sensors: sensors);

        return new SystemObservationEnvelope<ThermalStatusObservationResult>(
            "1.0", "thermal.status", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<PowerStatusObservationResult> GetPowerStatus()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        (var raw, string? pErr) = Win32HardwareObservabilityInterop.ReadSystemPowerStatus();
        if (pErr is not null) degraded.Add(pErr);

        (Guid? activeGuid, string? activeName, string? sErr) = Win32HardwareObservabilityInterop.ReadActivePowerScheme();
        if (sErr is not null) degraded.Add(sErr);

        string ac = raw is null ? "Unknown" : raw.AcLineStatus switch { 0 => "Offline", 1 => "Online", _ => "Unknown" };
        bool batPresent = raw is not null && (raw.BatteryFlag & 128) == 0 && raw.BatteryFlag != 255;
        int? pct = (raw is not null && batPresent && raw.BatteryLifePercent <= 100) ? raw.BatteryLifePercent : null;
        string charging = !batPresent ? "NoBattery"
            : raw is null ? "Unknown"
            : (raw.BatteryFlag & 8) != 0 ? "Charging"
            : raw.AcLineStatus == 1 && pct == 100 ? "FullyCharged"
            : raw.AcLineStatus == 0 ? "Discharging"
            : "Unknown";
        string source = ac == "Online" ? "AC" : (batPresent ? "Battery" : "Unknown");
        bool? saver = raw is null ? null : (raw.SystemStatusFlag & 1) != 0;

        string avail = raw is null ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");
        string prov = raw is null ? SystemObservationProvenance.Unavailable
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);

        var data = new PowerStatusObservationResult(
            ac, batPresent, pct, charging, source, saver,
            activeGuid?.ToString("D"), activeName, "Win32GetSystemPowerStatus+PowrProf");

        return new SystemObservationEnvelope<PowerStatusObservationResult>(
            "1.0", "power.status", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<PowerPlansObservationResult> GetPowerPlans()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        (var rawPlans, Guid? activeGuid, string? err) = Win32HardwareObservabilityInterop.EnumeratePowerPlans();
        if (err is not null) degraded.Add(err);

        var plans = rawPlans.Select(p => new PowerPlanObservation(
            p.PlanGuid.ToString("D"), p.DisplayName, p.IsActive, "Win32PowrProfPowerEnumerate", now)).ToList();

        string avail = plans.Count == 0 ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");
        string prov = plans.Count == 0 ? SystemObservationProvenance.Unavailable
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);

        var data = new PowerPlansObservationResult(plans.Count, activeGuid?.ToString("D"), plans);
        return new SystemObservationEnvelope<PowerPlansObservationResult>(
            "1.0", "power.plans", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public static double? ComputeBatteryHealthPercent(long? fullChargeCapacityMwh, long? designCapacityMwh)
    {
        if (!fullChargeCapacityMwh.HasValue || !designCapacityMwh.HasValue ||
            fullChargeCapacityMwh.Value <= 0 || designCapacityMwh.Value <= 0)
            return null;
        double ratio = (double)fullChargeCapacityMwh.Value / designCapacityMwh.Value * 100.0;
        if (double.IsNaN(ratio) || double.IsInfinity(ratio) || ratio <= 0 || ratio > 120.0)
            return null;
        return Math.Round(ratio, 2);
    }

    public SystemObservationEnvelope<BatteryObservationResult> GetPowerBattery()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        (var sps, string? sErr) = Win32HardwareObservabilityInterop.ReadSystemPowerStatus();
        if (sErr is not null) degraded.Add(sErr);

        (var ntBat, string? nErr) = Win32HardwareObservabilityInterop.ReadNtBatteryState();
        if (nErr is not null) degraded.Add(nErr);

        bool present = ntBat?.BatteryPresent ?? (sps is not null && (sps.BatteryFlag & 128) == 0 && sps.BatteryFlag != 255);
        int? pct = (sps is not null && present && sps.BatteryLifePercent <= 100) ? sps.BatteryLifePercent : null;
        string charging = !present ? "NoBattery"
            : ntBat is not null ? (ntBat.Charging ? "Charging" : (ntBat.Discharging ? "Discharging" : (ntBat.AcOnLine && pct == 100 ? "FullyCharged" : "Unknown")))
            : "Unknown";

        long? fullCharge = (ntBat is not null && ntBat.MaxCapacity > 0 && ntBat.MaxCapacity != uint.MaxValue) ? (long)ntBat.MaxCapacity : null;
        long? remaining = (ntBat is not null && ntBat.RemainingCapacity != uint.MaxValue) ? (long)ntBat.RemainingCapacity : null;
        int? rate = (ntBat is not null && ntBat.Rate != int.MinValue) ? ntBat.Rate : null;
        int? estSec = (ntBat is not null && ntBat.EstimatedTimeSeconds > 0 && ntBat.EstimatedTimeSeconds != uint.MaxValue)
            ? (int)Math.Min(ntBat.EstimatedTimeSeconds, int.MaxValue) : null;

        // DesignCapacity is not exposed by CallNtPowerInformation(SystemBatteryState); keep null/UNKNOWN honestly
        long? designCap = null;
        double? health = ComputeBatteryHealthPercent(fullCharge, designCap);
        if (present && designCap is null) degraded.Add("battery_design_capacity_unavailable_standard_user");

        string avail = !present ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");
        string prov = !present ? SystemObservationProvenance.Unavailable
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);

        var data = new BatteryObservationResult(
            present, charging, pct, designCap, fullCharge, remaining, rate, estSec, CycleCount: null,
            health, "Health = FullChargeCapacity / DesignCapacity only when both valid; DesignCapacity is unavailable via standard-user CallNtPowerInformation.",
            "Win32GetSystemPowerStatus+CallNtPowerInformation(SystemBatteryState)");

        return new SystemObservationEnvelope<BatteryObservationResult>(
            "1.0", "power.battery", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }
}
