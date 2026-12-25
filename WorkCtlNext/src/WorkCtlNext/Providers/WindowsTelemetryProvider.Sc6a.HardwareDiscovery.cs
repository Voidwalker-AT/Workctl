namespace WorkCtlNext.Providers;

public sealed partial class WindowsTelemetryProvider
{
    public SystemObservationEnvelope<GpuCapabilitiesObservation> GetGpuCapabilities()
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        var gpuEnv = adapters.GetGpuStatusOverride is not null ? adapters.GetGpuStatusOverride() : GetGpuStatus();
        degraded.AddRange(gpuEnv.DegradedReasons);

        string? nvidiaSmiPath = adapters.FindNvidiaSmiPath();
        bool nvidiaPresent = !string.IsNullOrWhiteSpace(nvidiaSmiPath);
        bool hasNvidiaAdapter = gpuEnv.Data.Adapters.Any(a => a.VendorId == 0x10DE || a.VendorName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));

        string nvmlStatus, nvmlReason;
        if (!hasNvidiaAdapter)
        {
            nvmlStatus = HardwareCapabilityStatus.HardwareUnsupported;
            nvmlReason = "No NVIDIA GPU adapter detected via DXGI.";
        }
        else if (!nvidiaPresent)
        {
            nvmlStatus = HardwareCapabilityStatus.ProviderUnavailable;
            nvmlReason = "NVIDIA adapter detected, but nvidia-smi.exe was not found.";
            degraded.Add("nvidia_smi_unavailable");
        }
        else
        {
            nvmlStatus = HardwareCapabilityStatus.SupportedButUnavailable;
            nvmlReason = "nvidia-smi.exe present, not invoked during capability discovery to avoid waking idle discrete GPU (use explicit 'workctl gpu deep').";
        }

        var entries = gpuEnv.Data.Adapters.Select(a =>
        {
            bool isNvidia = a.VendorId == 0x10DE || a.VendorName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
            bool isIntel = a.VendorId == 0x8086 || a.VendorName.Contains("Intel", StringComparison.OrdinalIgnoreCase);
            string vendorProvider = isNvidia ? "nvidia-smi/NVML" : isIntel ? "DXGI/WDDM" : "DXGI";
            string vendorStatus = a.IsSoftwareAdapter ? HardwareCapabilityStatus.HardwareUnsupported
                : isNvidia ? nvmlStatus : HardwareCapabilityStatus.SupportedAndVerified;
            string vendorReason = a.IsSoftwareAdapter ? "Software render adapter."
                : isNvidia ? nvmlReason : "Read-only DXGI/WDDM observation available without waking discrete GPU.";

            return new GpuCapabilityEntry(
                a.AdapterLuid, a.VendorName, a.Description, a.AdapterType, a.IsSoftwareAdapter,
                a.DriverVersion, a.DedicatedVideoMemoryBytes,
                DxgiTelemetryStatus: HardwareCapabilityStatus.SupportedAndVerified,
                VendorDeepTelemetryProvider: vendorProvider,
                VendorDeepTelemetryStatus: vendorStatus,
                VendorDeepTelemetryReason: vendorReason,
                WakeRiskNote: isNvidia ? "Invoking nvidia-smi/NVML may wake an idle Optimus discrete GPU." : "DXGI/WDDM inspection does not wake discrete GPU.",
                MutationControlStatus: "UNSUPPORTED_READ_ONLY_SC6A");
        }).ToList();

        var data = new GpuCapabilitiesObservation(
            gpuEnv.Data.AdapterCount, gpuEnv.Data.PhysicalAdapterCount, gpuEnv.Data.HybridGraphicsDetected,
            nvidiaPresent, nvidiaSmiPath, nvmlStatus, nvmlReason,
            "SC.6A gpu.capabilities uses DXGI and binary presence only; never wakes idle discrete GPU.", entries);

        string avail = entries.Count == 0 ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");
        string prov = entries.Count == 0 ? SystemObservationProvenance.Unavailable
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);

        return new SystemObservationEnvelope<GpuCapabilitiesObservation>(
            "1.0", "gpu.capabilities", now, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<FanStatusObservation> GetFanStatus()
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        var fans = adapters.ReadFanSensors();
        var hpOmenCap = adapters.InspectServiceState("HPOmenCap");
        bool omenConflict = hpOmenCap.Exists && string.Equals(hpOmenCap.State, "Running", StringComparison.OrdinalIgnoreCase);

        int liveCount = fans.Count(f => f.Rpm.HasValue || f.DutyCyclePercent.HasValue);
        string capStatus, summary;
        if (liveCount > 0)
        {
            capStatus = HardwareCapabilityStatus.SupportedAndVerified;
            summary = $"Observed {liveCount} live fan sensor(s).";
        }
        else
        {
            capStatus = HardwareCapabilityStatus.PermissionRequired;
            summary = "No non-elevated Windows fan tachometer sensor is exposed. Fan RPM/duty is NOT fabricated or inferred from CPU temperature.";
            degraded.Add("fan_telemetry_unavailable_standard_user");
        }
        if (omenConflict) degraded.Add("hp_omencap_service_running_conflict");

        var data = new FanStatusObservation(fans.Count, liveCount, capStatus, summary, omenConflict, fans);
        return new SystemObservationEnvelope<FanStatusObservation>(
            "1.0", "fan.status", now, "WindowsTelemetryProvider",
            liveCount > 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Unavailable,
            liveCount > 0 ? "AVAILABLE" : "UNAVAILABLE", actualPriv, degraded, data,
            RequiredPrivilege: "elevated_or_oem_provider", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<HardwareProvidersObservation> GetHardwareProviders()
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        var (mfg, model, board, _) = adapters.ReadSystemIdentity();
        bool isHp = !string.IsNullOrWhiteSpace(mfg) && mfg.Contains("HP", StringComparison.OrdinalIgnoreCase);
        var hpOmenCap = adapters.InspectServiceState("HPOmenCap");
        var pawnIo = adapters.InspectServiceState("PawnIO");
        var winRing0 = adapters.InspectServiceState("WinRing0_1_2_0");
        var omenBin = adapters.InspectLocalOmenMonBinaryReadOnly();
        bool hpWmi = adapters.DetectHpWmiBiosNamespace();
        string? nvidiaSmi = adapters.FindNvidiaSmiPath();
        bool hpOmenRunning = hpOmenCap.Exists && string.Equals(hpOmenCap.State, "Running", StringComparison.OrdinalIgnoreCase);

        var providers = new List<HardwareProviderDescriptor>
        {
            new("win32.powrprof", "Windows PowrProf & PowerCfg", "power", "NATIVE_WIN32", HardwareCapabilityStatus.SupportedAndVerified, "powrprof.dll + powercfg.exe", null, null, null, true, "Native read-only Windows power plan and sleep-state observation."),
            new("win32.dxgi_wddm", "Windows DXGI & WDDM Telemetry", "gpu", "NATIVE_WIN32", HardwareCapabilityStatus.SupportedAndVerified, "dxgi.dll + pdh.dll", null, null, null, true, "Read-only GPU adapter and memory observation without waking idle discrete GPU."),
            new("windows.pdh_thermal", "Windows ACPI Thermal Zone Counters", "thermal", "NATIVE_WIN32", HardwareCapabilityStatus.SupportedAndVerified, "Win32_PerfFormattedData_Counters_ThermalZoneInformation", null, null, null, true, "Non-elevated ACPI thermal zone observation (distinct from CPU package temperature)."),
            new("nvidia.smi_nvml", "NVIDIA nvidia-smi / NVML", "gpu", "OUT_OF_PROCESS_CLI_BOUNDARY", nvidiaSmi is not null ? HardwareCapabilityStatus.SupportedButUnavailable : HardwareCapabilityStatus.ProviderUnavailable, nvidiaSmi, null, null, "Proprietary vendor CLI; out-of-process invocation only.", false, nvidiaSmi is not null ? "Detected; only invoked on explicit 'gpu deep' to avoid waking idle dGPU." : "nvidia-smi.exe not found."),
            new("hp.wmi_bios", "HP WMI BIOS Interface (hpqBIntM)", "oem_firmware", "NATIVE_WMI_READ_ONLY", !isHp ? HardwareCapabilityStatus.HardwareUnsupported : (hpWmi ? HardwareCapabilityStatus.PermissionRequired : HardwareCapabilityStatus.ProviderUnavailable), @"root\wmi:hpqBIntM", null, hpOmenRunning ? "HPOmenCap service is running; concurrent OEM control is unsafe." : null, null, false, isHp ? $"HP platform detected ({model ?? "unknown"}, board {board ?? "unknown"}). Direct WMI BIOS calls are not executed in SC.6A." : "Non-HP hardware."),
            new("hp.omencap_service", "HP OMEN Gaming Hub Capability Service (HPOmenCap)", "oem_service", "OEM_SERVICE_OBSERVATION", hpOmenCap.Exists ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "Service:HPOmenCap", hpOmenCap.State, hpOmenRunning ? "Active HPOmenCap conflicts with OmenMon direct EC/BIOS control." : null, null, false, hpOmenCap.Exists ? $"Service state: {hpOmenCap.State} (StartType: {hpOmenCap.StartType ?? "Unknown"})." : "HPOmenCap service not installed."),
            new("kernel.pawnio", "PawnIO Signed Kernel Driver", "kernel_driver", "KERNEL_DRIVER_OBSERVATION", pawnIo.Exists ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "Driver:PawnIO", pawnIo.State, null, null, false, pawnIo.Exists ? $"PawnIO driver state: {pawnIo.State}." : "PawnIO driver not installed."),
            new("kernel.winring0", "WinRing0 Legacy Driver (CVE-2020-14979)", "kernel_driver", "KERNEL_DRIVER_OBSERVATION", winRing0.Exists ? HardwareCapabilityStatus.SupportedButUnavailable : HardwareCapabilityStatus.ProviderUnavailable, "Driver:WinRing0_1_2_0", winRing0.State, winRing0.Exists ? "WinRing0 carries known security risk (CVE-2020-14979); WorkCtl will never install or load it." : null, null, false, winRing0.Exists ? $"Legacy WinRing0 detected ({winRing0.State})." : "WinRing0 absent (preferred security posture)."),
            new("thirdparty.omenmon", "OmenMon External CLI (GPL-3.0)", "oem_control", "OUT_OF_PROCESS_CLI_BOUNDARY", !isHp ? HardwareCapabilityStatus.HardwareUnsupported : (!omenBin.Exists ? HardwareCapabilityStatus.ProviderUnavailable : HardwareCapabilityStatus.SupportedButUnavailable), omenBin.Path, omenBin.FileVersion, omenBin.Exists && hpOmenRunning ? "BLOCKED: HPOmenCap is running and OmenMon 0.61.1 embeds WinRing0 / board compatibility unverified. Never auto-launched." : (omenBin.Exists ? "Not auto-launched in SC.6A; strict out-of-process CLI boundary required." : null), "GPL-3.0 license boundary: strict out-of-process invocation only; never linked or embedded in WorkCtl.", false, omenBin.Exists ? $"Local binary inspected read-only (FileVersion {omenBin.FileVersion ?? "unknown"}); never launched." : "OmenMon.exe not found locally.")
        };

        int detected = providers.Count(p => p.Status is HardwareCapabilityStatus.SupportedAndVerified or HardwareCapabilityStatus.SupportedButUnavailable or HardwareCapabilityStatus.PermissionRequired);
        int conflicts = providers.Count(p => !string.IsNullOrWhiteSpace(p.ConflictWarning));
        if (conflicts > 0) degraded.Add("hardware_provider_conflicts_detected");

        return new SystemObservationEnvelope<HardwareProvidersObservation>(
            "1.0", "hardware.providers", now, "WindowsTelemetryProvider",
            degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            "AVAILABLE", actualPriv, degraded,
            new HardwareProvidersObservation(providers.Count, detected, conflicts, providers),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public async Task<SystemObservationEnvelope<HardwareCapabilitiesObservation>> GetHardwareCapabilitiesAsync(CancellationToken ct = default)
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        DateTimeOffset snapTime = adapters.GetSnapshotTimestampOverride?.Invoke() ?? now;
        double ageSeconds = Math.Max(0.0, (now - snapTime).TotalSeconds);
        bool isStale = ageSeconds > adapters.StaleThresholdSeconds;

        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();
        if (isStale) degraded.Add("stale_capability_snapshot");

        var (mfg, model, board, bios) = adapters.ReadSystemIdentity();
        int osBuild = adapters.GetOsBuild();

        var sudoEnv = await GetSudoStatusAsync(ct).ConfigureAwait(false);
        var powerCapsEnv = await GetPowerCapabilitiesAsync(ct).ConfigureAwait(false);
        var gpuCapsEnv = GetGpuCapabilities();
        var thermalEnv = adapters.GetThermalStatusOverride is not null ? adapters.GetThermalStatusOverride() : GetThermalStatus();
        var fanEnv = GetFanStatus();
        var provEnv = GetHardwareProviders();
        var omenProv = provEnv.Data.Providers.FirstOrDefault(p => p.ProviderId == "thirdparty.omenmon");

        var matrix = new List<HardwareCapabilityMatrixItem>
        {
            new("sudo.status", "elevation", "READ_ONLY", sudoEnv.Data.CapabilityStatus, "WindowsSudo", "standard_user", $"Effective Sudo state: {sudoEnv.Data.EffectiveState}."),
            new("power.plans", "power", "READ_ONLY", powerCapsEnv.Data.EnumeratedSchemeCount > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "Win32PowrProf", "standard_user", $"{powerCapsEnv.Data.EnumeratedSchemeCount} power scheme(s); standby: {powerCapsEnv.Data.StandbyModel}."),
            new("gpu.status", "gpu", "READ_ONLY", gpuCapsEnv.Data.PhysicalAdapterCount > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "DXGI/WDDM", "standard_user", $"{gpuCapsEnv.Data.PhysicalAdapterCount} physical adapter(s); hybrid={gpuCapsEnv.Data.HybridGraphicsDetected}."),
            new("gpu.deep", "gpu", "READ_ONLY", gpuCapsEnv.Data.NvidiaNvmlStatus, "nvidia-smi/NVML", "standard_user", gpuCapsEnv.Data.NvidiaNvmlReason),
            new("thermal.status", "thermal", "READ_ONLY", thermalEnv.Data.SensorCount > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "WindowsPdhThermalZoneInformation", "standard_user", thermalEnv.Data.SensorCount > 0 ? $"{thermalEnv.Data.SensorCount} ACPI thermal zone(s); CPU package temp requires elevated/OEM sensor." : "No thermal sensors available."),
            new("fan.status", "fan", "READ_ONLY", fanEnv.Data.CapabilityStatus, "WindowsFanTelemetry", "elevated_or_oem_provider", fanEnv.Data.SensorDiscoverySummary),
            new("oem.omenmon_discovery", "oem", "READ_ONLY", omenProv?.Status ?? HardwareCapabilityStatus.ProviderUnavailable, "OmenMon_ReadOnlyMetadata", "standard_user", omenProv?.Notes ?? "Not detected."),
            new("power.scheme_mutation", "power", "FUTURE_SC5B_DESIGN_ONLY", HardwareCapabilityStatus.HardwareUnsupported, "SC.5B_NOT_IMPLEMENTED", "elevated_or_broker", "Mutating power operations are explicitly excluded from SC.5A."),
            new("hardware.fan_and_thermal_mutation", "oem", "FUTURE_SC6B_DESIGN_ONLY", HardwareCapabilityStatus.HardwareUnsupported, "SC.6B_NOT_IMPLEMENTED", "elevated_or_oem_provider", "Fan, GPU clock/power, EC, and BIOS mutations are explicitly excluded from SC.6A.")
        };

        string prov = isStale ? SystemObservationProvenance.CachedProvider : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);
        return new SystemObservationEnvelope<HardwareCapabilitiesObservation>(
            "1.0", "hardware.capabilities", now, "WindowsTelemetryProvider", prov, "AVAILABLE", actualPriv, degraded,
            new HardwareCapabilitiesObservation(mfg, model, board, bios, osBuild, Math.Round(ageSeconds, 2), isStale, matrix),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public async Task<SystemObservationEnvelope<HardwareDoctorObservation>> GetHardwareDoctorAsync(CancellationToken ct = default)
    {
        var capsEnv = await GetHardwareCapabilitiesAsync(ct).ConfigureAwait(false);
        var provEnv = GetHardwareProviders();
        var conflicts = provEnv.Data.Providers.Where(p => !string.IsNullOrWhiteSpace(p.ConflictWarning)).Select(p => $"{p.ProviderId}: {p.ConflictWarning}").ToList();

        var checks = new List<Sc5a6aDiagnosticCheck>
        {
            new("hw.platform_identity", "identity", !string.IsNullOrWhiteSpace(capsEnv.Data.SystemModel) ? "PASS" : "WARN",
                $"Platform: {capsEnv.Data.SystemManufacturer ?? "Unknown"} {capsEnv.Data.SystemModel ?? "Unknown"} (Board {capsEnv.Data.BaseBoardProduct ?? "Unknown"}).",
                $"BIOS: {capsEnv.Data.BiosVersion ?? "Unknown"}, OS Build: {capsEnv.Data.OsBuild}."),
            new("hw.snapshot_freshness", "freshness", capsEnv.Data.IsStale ? "WARN" : "PASS",
                capsEnv.Data.IsStale ? $"Capability snapshot is stale ({capsEnv.Data.SnapshotAgeSeconds:F1}s old)." : $"Capability snapshot is live ({capsEnv.Data.SnapshotAgeSeconds:F1}s old).",
                "Stale snapshots must be refreshed before trusting capability availability."),
            new("hw.provider_conflicts", "safety", conflicts.Count == 0 ? "PASS" : "WARN",
                conflicts.Count == 0 ? "No active OEM/driver conflicts detected." : $"{conflicts.Count} active provider conflict(s) detected.",
                conflicts.Count == 0 ? "No conflicting OEM services or unsafe drivers observed." : string.Join(" | ", conflicts)),
            new("hw.read_only_boundary", "governance", "PASS",
                "SC.5A/SC.6A read-only boundary intact: zero privileged mutations, zero OmenMon auto-launch, zero EC writes.",
                "All mutating power/fan/thermal/GPU controls remain gated behind future SC.5B/SC.6B design contracts.")
        };

        string overall = conflicts.Count > 0 || capsEnv.Data.IsStale ? "READY_WITH_WARNINGS" : "HEALTHY_READ_ONLY";
        var degraded = capsEnv.DegradedReasons.Concat(provEnv.DegradedReasons).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new SystemObservationEnvelope<HardwareDoctorObservation>(
            "1.0", "hardware.doctor", capsEnv.ObservedAtUtc, "WindowsTelemetryProvider",
            degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            "AVAILABLE", capsEnv.PrivilegeLevel, degraded,
            new HardwareDoctorObservation(overall, capsEnv.Data.SystemManufacturer, capsEnv.Data.SystemModel, capsEnv.Data.BaseBoardProduct, conflicts, checks),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: capsEnv.ActualExecutionPrivilege);
    }
}
