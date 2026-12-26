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
        string? nvmlPath = adapters.FindNvmlInterfacePath();
        bool nvidiaPresent = !string.IsNullOrWhiteSpace(nvidiaSmiPath);
        bool nvmlPresent = !string.IsNullOrWhiteSpace(nvmlPath);
        bool hasNvidiaAdapter = gpuEnv.Data.Adapters.Any(a => a.VendorId == 0x10DE || a.VendorName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));

        string nvmlStatus, nvmlReason, deepQueryState;
        if (!hasNvidiaAdapter)
        {
            nvmlStatus = HardwareCapabilityStatus.HardwareUnsupported;
            nvmlReason = "No NVIDIA GPU adapter detected via DXGI.";
            deepQueryState = "HARDWARE_UNSUPPORTED";
        }
        else if (!nvidiaPresent && !nvmlPresent)
        {
            nvmlStatus = HardwareCapabilityStatus.ProviderUnavailable;
            nvmlReason = "NVIDIA adapter detected, but neither nvidia-smi.exe nor nvml.dll was found.";
            deepQueryState = "PROVIDER_UNAVAILABLE";
            degraded.Add("nvidia_smi_unavailable");
        }
        else
        {
            nvmlStatus = HardwareCapabilityStatus.NotProbed;
            deepQueryState = "INTENTIONALLY_SKIPPED";
            nvmlReason = $"NVIDIA interface detected (nvidia-smi={nvidiaPresent}, nvml.dll={nvmlPresent}); deep query intentionally skipped during discovery to avoid unnecessary dGPU activity (use explicit 'workctl gpu deep').";
        }

        const string wakeState = "GPU_WAKE_STATE_NOT_MEASURED";
        var entries = gpuEnv.Data.Adapters.Select(a =>
        {
            bool isNvidia = a.VendorId == 0x10DE || a.VendorName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
            bool isIntel = a.VendorId == 0x8086 || a.VendorName.Contains("Intel", StringComparison.OrdinalIgnoreCase);
            string vendorProvider = isNvidia ? "nvidia-smi/NVML" : isIntel ? "DXGI/WDDM" : "DXGI";
            string vendorStatus = a.IsSoftwareAdapter ? HardwareCapabilityStatus.HardwareUnsupported
                : isNvidia ? nvmlStatus : HardwareCapabilityStatus.SupportedAndVerified;
            string vendorDeepState = a.IsSoftwareAdapter ? "HARDWARE_UNSUPPORTED"
                : isNvidia ? deepQueryState : "NOT_APPLICABLE";
            string vendorReason = a.IsSoftwareAdapter ? "Software render adapter."
                : isNvidia ? nvmlReason : "Read-only DXGI/WDDM adapter metadata observed.";

            return new GpuCapabilityEntry(
                a.AdapterLuid, a.VendorName, a.Description, a.AdapterType, a.IsSoftwareAdapter,
                a.DriverVersion, a.DedicatedVideoMemoryBytes,
                DxgiTelemetryStatus: HardwareCapabilityStatus.SupportedAndVerified,
                VendorDeepTelemetryProvider: vendorProvider,
                VendorDeepTelemetryStatus: vendorStatus,
                VendorDeepTelemetryReason: vendorReason,
                WakeRiskNote: isNvidia
                    ? "Invoking nvidia-smi/NVML may wake a suspended discrete GPU; DXGI wake impact is not directly measured (GPU_WAKE_STATE_NOT_MEASURED)."
                    : "DXGI/WDDM inspection only; discrete GPU wake state is not directly measured (GPU_WAKE_STATE_NOT_MEASURED).",
                MutationControlStatus: "UNSUPPORTED_READ_ONLY_SC6A1",
                DeepQueryState: vendorDeepState,
                GpuWakeState: wakeState);
        }).ToList();

        var data = new GpuCapabilitiesObservation(
            gpuEnv.Data.AdapterCount, gpuEnv.Data.PhysicalAdapterCount, gpuEnv.Data.HybridGraphicsDetected,
            nvidiaPresent, nvidiaSmiPath, nvmlStatus, nvmlReason,
            "gpu.capabilities uses DXGI and binary/DLL presence only and intentionally skips nvidia-smi/NVML invocation. Discrete GPU wake state is GPU_WAKE_STATE_NOT_MEASURED.",
            entries, nvmlPresent, nvmlPath, deepQueryState, wakeState);

        string avail = entries.Count == 0 ? "UNAVAILABLE" : (degraded.Count == 0 ? "AVAILABLE" : "PARTIAL");
        string prov = entries.Count == 0 ? SystemObservationProvenance.Unavailable
            : (degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial);

        DateTimeOffset gpuObsAt = gpuEnv.ObservedAtUtc < now ? gpuEnv.ObservedAtUtc : now;
        return new SystemObservationEnvelope<GpuCapabilitiesObservation>(
            "1.0", "gpu.capabilities", gpuObsAt, "WindowsTelemetryProvider", prov, avail, actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<FanStatusObservation> GetFanStatus()
        => GetFanStatusAsync(CancellationToken.None).GetAwaiter().GetResult();

    public async Task<SystemObservationEnvelope<FanStatusObservation>> GetFanStatusAsync(CancellationToken ct = default)
    {
        var adapters = Sc5a6aAdapters;
        DateTimeOffset now = adapters.GetUtcNow();
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();

        Sc5a6aFanProbeResult probe;
        OmenMonPipeAdapterOptions? oemOpts = adapters.ResolveOmenMonPipeOptions is not null
            ? adapters.ResolveOmenMonPipeOptions()
            : Sc5a6aProbeAdapters.LoadOmenMonPipeOptionsFromSettings(ReadBoardProductIdSafe());
        if (oemOpts is not null && oemOpts.Enabled)
        {
            probe = await Sc5a6aProbeAdapters.ProbeOmenMonPipeAsync(oemOpts, ct).ConfigureAwait(false);
        }
        else
        {
            ct.ThrowIfCancellationRequested();
            probe = adapters.ProbeFanSensors();
        }
        var fans = probe.Sensors;

        // OEM-09: Distinguish HPOmenCap running from confirmed provider conflict.
        // A running HPOmenCap service alone is a potential coexistence concern, NOT a confirmed conflict.
        var hpOmenCap = adapters.InspectServiceState("HPOmenCap");
        bool hpDetected = hpOmenCap.Exists;
        bool hpRunning = hpOmenCap.Exists && string.Equals(hpOmenCap.State, "Running", StringComparison.OrdinalIgnoreCase);
        var localOmenMon = adapters.InspectLocalOmenMonBinaryReadOnly();
        bool omenMonDetected = localOmenMon.Exists;
        bool omenMonRunning = false;
        try { omenMonRunning = System.Diagnostics.Process.GetProcessesByName("OmenMon").Length > 0; } catch { }
        string coexistenceStatus = (hpRunning && omenMonRunning)
            ? "POTENTIAL_COEXISTENCE_CONCERN_BOTH_RUNNING"
            : (hpRunning ? "POTENTIAL_COEXISTENCE_CONCERN" : "NO_CONFLICT_OBSERVED");
        bool confirmedConflict = false;

        int observedSensorCount = fans.Count(f => f.Rpm.HasValue || f.DutyCyclePercent.HasValue);
        bool isControlledFixture = probe.IsControlledFixture || oemOpts?.IsControlledFixture == true;
        int actualLiveHardwareCount = isControlledFixture ? 0 : observedSensorCount;
        string capStatus, summary, reqPriv, envelopeProvenance, availability;
        if (observedSensorCount > 0 && isControlledFixture)
        {
            capStatus = "CONTROLLED_FIXTURE_VERIFIED";
            summary = $"Observed {observedSensorCount} controlled fixture fan sensor(s) (NOT live workstation hardware RPM).";
            reqPriv = "controlled_fixture";
            envelopeProvenance = "CONTROLLED_FIXTURE";
            availability = "AVAILABLE";
        }
        else if (actualLiveHardwareCount > 0)
        {
            capStatus = HardwareCapabilityStatus.SupportedAndVerified;
            summary = $"Observed {actualLiveHardwareCount} live fan sensor(s).";
            reqPriv = "standard_user_or_provider";
            envelopeProvenance = SystemObservationProvenance.LiveProvider;
            availability = "AVAILABLE";
        }
        else
        {
            capStatus = string.IsNullOrWhiteSpace(probe.ProbeStatus) ? HardwareCapabilityStatus.Unknown : probe.ProbeStatus;
            summary = capStatus switch
            {
                HardwareCapabilityStatus.NotImplemented => "No native Windows fan tachometer provider is implemented in WorkCtl yet. Fan RPM/duty is NOT fabricated or inferred from CPU/GPU temperature.",
                HardwareCapabilityStatus.NotProbed => "Fan telemetry provider has not been probed. Fan RPM/duty is NOT fabricated.",
                HardwareCapabilityStatus.PermissionDenied or HardwareCapabilityStatus.PermissionRequired => "Actual fan telemetry probe was denied due to insufficient privileges. Fan RPM/duty is NOT fabricated.",
                HardwareCapabilityStatus.HardwareUnsupported => "Hardware/firmware reports no supported fan tachometer sensors. Fan RPM/duty is NOT fabricated.",
                HardwareCapabilityStatus.ProviderUnavailable => "No compatible local fan telemetry provider is available. Fan RPM/duty is NOT fabricated.",
                _ => "Fan telemetry probe returned unknown status without live sensor readings. Fan RPM/duty is NOT fabricated."
            };
            reqPriv = capStatus is HardwareCapabilityStatus.PermissionDenied or HardwareCapabilityStatus.PermissionRequired
                ? "elevated_or_oem_provider"
                : "provider_dependent";
            envelopeProvenance = isControlledFixture ? "CONTROLLED_FIXTURE" : SystemObservationProvenance.Unavailable;
            availability = "UNAVAILABLE";
            degraded.Add(probe.ErrorDetail ?? $"fan_telemetry_{capStatus.ToLowerInvariant()}");
        }
        if (hpRunning) degraded.Add("hp_omencap_running_potential_coexistence_concern");

        var data = new FanStatusObservation(
            fans.Count, actualLiveHardwareCount, capStatus, summary, confirmedConflict, fans, probe.ProbeStatus,
            HpOmenCapDetected: hpDetected, HpOmenCapRunning: hpRunning,
            OmenMonDetected: omenMonDetected, OmenMonRunning: omenMonRunning,
            CoexistenceStatus: coexistenceStatus,
            ObservedSensorCount: observedSensorCount,
            ActualLiveHardwareSensorCount: actualLiveHardwareCount,
            IsControlledFixture: isControlledFixture,
            ProviderProvenance: probe.ProviderProvenance ?? (actualLiveHardwareCount > 0 ? "LIVE_PROVIDER" : "LIVE_OEM_PROVIDER_NOT_CONNECTED"),
            ProviderIdentityVerified: probe.ProviderIdentityVerified,
            ProviderIdentityStatus: probe.ProviderIdentityStatus ?? (probe.ProviderIdentityVerified ? "SERVER_IDENTITY_VERIFIED" : "NOT_VERIFIED"),
            HardwareCompatibilityStatus: probe.HardwareCompatibilityStatus ?? OmenMonFanPipeTelemetryAdapter.EvaluateBoardCompatibility(ReadBoardProductIdSafe(), null),
            CompatibilityStage: probe.CompatibilityStage ?? "DOCUMENTED_BOARD_MATCH_ONLY",
            ProviderObservationUtc: probe.ProviderObservationUtc,
            LocalReceiptUtc: probe.LocalReceiptUtc,
            ObservationFreshness: probe.ObservationFreshness ?? "UNKNOWN_OBSERVATION_FRESHNESS");
        return new SystemObservationEnvelope<FanStatusObservation>(
            "1.0", "fan.status", now, "WindowsTelemetryProvider",
            envelopeProvenance,
            availability, actualPriv, degraded, data,
            RequiredPrivilege: reqPriv, ActualExecutionPrivilege: actualPriv);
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
        bool hpAcpiHint = adapters.DetectHpAcpiRegistryHint();
        string? nvidiaSmi = adapters.FindNvidiaSmiPath();
        string? nvmlPath = adapters.FindNvmlInterfacePath();
        bool hpOmenRunning = hpOmenCap.Exists && string.Equals(hpOmenCap.State, "Running", StringComparison.OrdinalIgnoreCase);

        static string MapServiceStatus(Sc5a6aServiceQueryResult svc) => svc.QueryStatus switch
        {
            "OK" => HardwareCapabilityStatus.NotProbed,
            "ACCESS_DENIED" => HardwareCapabilityStatus.PermissionDenied,
            "NOT_FOUND" => HardwareCapabilityStatus.ProviderUnavailable,
            _ => HardwareCapabilityStatus.Unknown
        };

        var providers = new List<HardwareProviderDescriptor>
        {
            new("win32.powrprof", "Windows PowrProf & PowerCfg", "power", "NATIVE_WIN32", HardwareCapabilityStatus.NotProbed, "powrprof.dll + powercfg.exe", null, null, null, true,
                "Documented native Win32 power scheme and Windows 11 power-mode APIs (verified when power commands probe PowrProf).",
                VerificationStage: "DETECTED", Known: true, Detected: OperatingSystem.IsWindows(), Accessible: OperatingSystem.IsWindows(), Probed: false, OperationVerified: false, HardwareCompatible: OperatingSystem.IsWindows(), ExecutionAuthorized: true),

            new("win32.dxgi_wddm", "Windows DXGI & WDDM Telemetry", "gpu", "NATIVE_WIN32", HardwareCapabilityStatus.NotProbed, "dxgi.dll + pdh.dll", null, null, null, true,
                "Read-only DXGI/WDDM adapter observation (GPU wake impact is GPU_WAKE_STATE_NOT_MEASURED).",
                VerificationStage: "DETECTED", Known: true, Detected: OperatingSystem.IsWindows(), Accessible: OperatingSystem.IsWindows(), Probed: false, OperationVerified: false, HardwareCompatible: OperatingSystem.IsWindows(), ExecutionAuthorized: true),

            new("windows.pdh_thermal", "Windows ACPI Thermal Zone Counters", "thermal", "NATIVE_WIN32", HardwareCapabilityStatus.NotProbed, "Win32_PerfFormattedData_Counters_ThermalZoneInformation", null, null, null, true,
                "Non-elevated ACPI thermal zone observation (distinct from CPU package temperature).",
                VerificationStage: "DETECTED", Known: true, Detected: OperatingSystem.IsWindows(), Accessible: OperatingSystem.IsWindows(), Probed: false, OperationVerified: false, HardwareCompatible: OperatingSystem.IsWindows(), ExecutionAuthorized: true),

            new("nvidia.smi_nvml", "NVIDIA nvidia-smi / NVML", "gpu", "OUT_OF_PROCESS_CLI_BOUNDARY",
                (nvidiaSmi is not null || nvmlPath is not null) ? HardwareCapabilityStatus.NotProbed : HardwareCapabilityStatus.ProviderUnavailable,
                nvidiaSmi ?? nvmlPath, null, null, "Proprietary vendor CLI/DLL; out-of-process invocation only.", false,
                (nvidiaSmi is not null || nvmlPath is not null) ? $"Detected (nvidia-smi={nvidiaSmi is not null}, nvml.dll={nvmlPath is not null}); deep probe intentionally skipped during inventory." : "Neither nvidia-smi.exe nor nvml.dll found.",
                VerificationStage: (nvidiaSmi is not null || nvmlPath is not null) ? "DETECTED" : "KNOWN", Known: true, Detected: nvidiaSmi is not null || nvmlPath is not null, Accessible: nvidiaSmi is not null, Probed: false, OperationVerified: false, HardwareCompatible: false, ExecutionAuthorized: false),

            new("hp.wmi_bios", "HP WMI BIOS Interface (hpqBIntM)", "oem_firmware", "NATIVE_WMI_READ_ONLY",
                !isHp ? HardwareCapabilityStatus.HardwareUnsupported : (hpAcpiHint ? HardwareCapabilityStatus.NotProbed : HardwareCapabilityStatus.ProviderUnavailable),
                @"root\wmi:hpqBIntM", null, hpOmenRunning ? "HPOmenCap service is running; concurrent OEM control is unsafe." : null, null, false,
                isHp ? (hpAcpiHint ? $"HP platform ({model ?? "unknown"}, board {board ?? "unknown"}) with ACPI HPQ* registry hint only; WMI BIOS namespace NOT probed (registry hint != callable WMI namespace)." : $"HP platform ({model ?? "unknown"}), no ACPI HPQ* registry hint observed.") : "Non-HP hardware.",
                VerificationStage: isHp && hpAcpiHint ? "DETECTED_HINT_ONLY" : "KNOWN", Known: true, Detected: isHp && hpAcpiHint, Accessible: false, Probed: false, OperationVerified: false, HardwareCompatible: false, ExecutionAuthorized: false),

            new("hp.omencap_service", "HP OMEN Gaming Hub Capability Service (HPOmenCap)", "oem_service", "OEM_SERVICE_OBSERVATION",
                MapServiceStatus(hpOmenCap), "Service:HPOmenCap", hpOmenCap.State,
                hpOmenRunning ? "Active HPOmenCap conflicts with external direct EC/BIOS control." : null, null, false,
                hpOmenCap.QueryStatus == "OK" ? $"Service state: {hpOmenCap.State} (StartType: {hpOmenCap.StartType ?? "Unknown"}). Service observation only; not a WorkCtl telemetry provider."
                : hpOmenCap.QueryStatus == "NOT_FOUND" ? "HPOmenCap service not installed."
                : $"HPOmenCap service query status: {hpOmenCap.QueryStatus} ({hpOmenCap.Error ?? "unknown"}).",
                VerificationStage: hpOmenCap.QueryStatus == "OK" ? "DETECTED" : "UNKNOWN", Known: true, Detected: hpOmenCap.Exists, Accessible: hpOmenCap.QueryStatus == "OK", Probed: hpOmenCap.QueryStatus == "OK", OperationVerified: false, HardwareCompatible: false, ExecutionAuthorized: false),

            new("kernel.pawnio", "PawnIO Kernel Driver", "kernel_driver", "KERNEL_DRIVER_OBSERVATION",
                MapServiceStatus(pawnIo), "Driver:PawnIO", pawnIo.State, null, null, false,
                pawnIo.QueryStatus == "OK" ? $"PawnIO service state: {pawnIo.State}. Service presence does NOT prove driver trust, signed module compatibility, or board safety."
                : pawnIo.QueryStatus == "NOT_FOUND" ? "PawnIO driver not installed."
                : $"PawnIO service query status: {pawnIo.QueryStatus} ({pawnIo.Error ?? "unknown"}).",
                VerificationStage: pawnIo.QueryStatus == "OK" ? "DETECTED" : "UNKNOWN", Known: true, Detected: pawnIo.Exists, Accessible: false, Probed: pawnIo.QueryStatus == "OK", OperationVerified: false, HardwareCompatible: false, ExecutionAuthorized: false),

            new("kernel.winring0", "WinRing0 Legacy Driver (CVE-2020-14979)", "kernel_driver", "KERNEL_DRIVER_OBSERVATION",
                winRing0.QueryStatus == "NOT_FOUND" ? HardwareCapabilityStatus.ProviderUnavailable : (winRing0.QueryStatus == "OK" ? HardwareCapabilityStatus.SupportedButUnavailable : HardwareCapabilityStatus.Unknown),
                "Driver:WinRing0_1_2_0", winRing0.State,
                winRing0.Exists ? "WinRing0 carries known security risk (CVE-2020-14979); WorkCtl will never install or load it." : null, null, false,
                winRing0.Exists ? $"Legacy WinRing0 detected ({winRing0.State})." : (winRing0.QueryStatus == "NOT_FOUND" ? "WinRing0 absent (preferred security posture)." : $"WinRing0 query status: {winRing0.QueryStatus}."),
                VerificationStage: winRing0.Exists ? "DETECTED" : "PROBED_ABSENT", Known: true, Detected: winRing0.Exists, Accessible: false, Probed: winRing0.QueryStatus is "OK" or "NOT_FOUND", OperationVerified: false, HardwareCompatible: false, ExecutionAuthorized: false),

            new("thirdparty.omenmon", "OmenMon External CLI (GPL-3.0)", "oem_control", "OUT_OF_PROCESS_CLI_BOUNDARY",
                !isHp ? HardwareCapabilityStatus.HardwareUnsupported : (!omenBin.Exists ? HardwareCapabilityStatus.ProviderUnavailable : HardwareCapabilityStatus.SupportedButUnavailable),
                omenBin.Path, omenBin.FileVersion,
                omenBin.Exists && hpOmenRunning ? "BLOCKED: HPOmenCap is running and OmenMon 0.61.1 embeds WinRing0 / board 8C3F unverified on 0.61.1 (HasMaxFanFreeze guard only in OmenMon-Reborn >=1.6.1). Never auto-launched."
                : (omenBin.Exists ? "Not auto-launched; strict out-of-process CLI boundary and compatibility qualification required." : null),
                "GPL-3.0 license boundary: strict out-of-process invocation only; never linked or embedded in WorkCtl.", false,
                omenBin.Exists ? $"Local binary metadata inspected read-only via bounded discovery (FileVersion {omenBin.FileVersion ?? "unknown"}); never executed." : "OmenMon.exe not found in bounded search paths.",
                VerificationStage: omenBin.Exists ? "DETECTED" : "KNOWN", Known: true, Detected: omenBin.Exists, Accessible: false, Probed: false, OperationVerified: false, HardwareCompatible: false, ExecutionAuthorized: false),

            new("oem.omenmon_fandata_pipe", "OmenMon-Reborn FanData Named-Pipe Consumer (Read-Only)", "oem_telemetry", "OUT_OF_PROCESS_NAMED_PIPE_READ_ONLY",
                !isHp ? HardwareCapabilityStatus.HardwareUnsupported : HardwareCapabilityStatus.ProviderUnavailable,
                @"\.\pipe\OmenMon_FanData", null,
                hpOmenRunning ? "HPOmenCap is running; WorkCtl never auto-launches OmenMon or stops HPOmenCap." : null,
                "Clean-room out-of-process read-only JSON-line pipe consumer (zero GPL code copied); requires explicit opt-in configuration.", false,
                isHp ? $"Board {board ?? "unknown"} compatibility={OmenMonFanPipeTelemetryAdapter.EvaluateBoardCompatibility(board, null)}; explicit opt-in required; LIVE_OEM_PROVIDER_NOT_CONNECTED." : "Non-HP hardware.",
                VerificationStage: "CONFIG_GATED", Known: true, Detected: false, Accessible: false, Probed: false, OperationVerified: false,
                HardwareCompatible: OmenMonFanPipeTelemetryAdapter.EvaluateBoardCompatibility(board, null) == "VERIFIED_COMPATIBLE", ExecutionAuthorized: false)
        };

        if (hpOmenCap.QueryStatus is "QUERY_FAILED" or "ACCESS_DENIED") degraded.Add("hp_omencap_service_query_degraded");
        if (pawnIo.QueryStatus is "QUERY_FAILED" or "ACCESS_DENIED") degraded.Add("pawnio_service_query_degraded");
        if (winRing0.QueryStatus is "QUERY_FAILED" or "ACCESS_DENIED") degraded.Add("winring0_service_query_degraded");

        int detected = providers.Count(p => p.Detected);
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
        string actualPriv = CurrentPrivilege();
        var degraded = new List<string>();
        var (mfg, model, board, bios) = adapters.ReadSystemIdentity();
        int osBuild = adapters.GetOsBuild();

        if (ct.IsCancellationRequested)
        {
            degraded.Add("provider_cancelled");
            return BuildCancelledEnvelope("hardware.capabilities", now, actualPriv, degraded,
                new HardwareCapabilitiesObservation(mfg, model, board, bios, osBuild, 0.0, false, [], now, false, 0));
        }

        var sudoEnv = await GetSudoStatusAsync(ct).ConfigureAwait(false);
        if (sudoEnv.Provenance == SystemObservationProvenance.Cancelled || ct.IsCancellationRequested)
        {
            degraded.Add("provider_cancelled");
            return BuildCancelledEnvelope("hardware.capabilities", now, actualPriv, degraded,
                new HardwareCapabilitiesObservation(mfg, model, board, bios, osBuild, 0.0, false, [], sudoEnv.ObservedAtUtc, false, 0));
        }

        var powerCapsEnv = await GetPowerCapabilitiesAsync(ct).ConfigureAwait(false);
        if (powerCapsEnv.Provenance == SystemObservationProvenance.Cancelled || ct.IsCancellationRequested)
        {
            degraded.Add("provider_cancelled");
            return BuildCancelledEnvelope("hardware.capabilities", now, actualPriv, degraded,
                new HardwareCapabilitiesObservation(mfg, model, board, bios, osBuild, 0.0, false, [], powerCapsEnv.ObservedAtUtc, false, 0));
        }

        var gpuCapsEnv = GetGpuCapabilities();
        var thermalEnv = adapters.GetThermalStatusOverride is not null ? adapters.GetThermalStatusOverride() : GetThermalStatus();
        var fanEnv = GetFanStatus();
        var provEnv = GetHardwareProviders();
        var omenProv = provEnv.Data.Providers.FirstOrDefault(p => p.ProviderId == "thirdparty.omenmon");

        var childTimestamps = new List<DateTimeOffset>
        {
            sudoEnv.ObservedAtUtc, powerCapsEnv.ObservedAtUtc, gpuCapsEnv.ObservedAtUtc,
            thermalEnv.ObservedAtUtc, fanEnv.ObservedAtUtc, provEnv.ObservedAtUtc
        };
        if (adapters.GetSnapshotTimestampOverride is not null)
        {
            DateTimeOffset? overrideTs = adapters.GetSnapshotTimestampOverride();
            if (overrideTs.HasValue) childTimestamps.Add(overrideTs.Value);
        }
        DateTimeOffset oldestChildTs = childTimestamps.Min();
        double ageSeconds = Math.Max(0.0, (now - oldestChildTs).TotalSeconds);
        bool isStale = ageSeconds > adapters.StaleThresholdSeconds;
        bool hasCached = new[] { sudoEnv.Provenance, powerCapsEnv.Provenance, gpuCapsEnv.Provenance, thermalEnv.Provenance, fanEnv.Provenance, provEnv.Provenance }
            .Any(p => p == SystemObservationProvenance.CachedProvider) || isStale;

        if (isStale) degraded.Add("stale_capability_snapshot");
        foreach (string r in sudoEnv.DegradedReasons) degraded.Add($"sudo:{r}");
        foreach (string r in powerCapsEnv.DegradedReasons) degraded.Add($"power:{r}");
        foreach (string r in gpuCapsEnv.DegradedReasons) degraded.Add($"gpu:{r}");
        foreach (string r in thermalEnv.DegradedReasons) degraded.Add($"thermal:{r}");
        foreach (string r in fanEnv.DegradedReasons) degraded.Add($"fan:{r}");
        foreach (string r in provEnv.DegradedReasons) degraded.Add($"providers:{r}");

        int unavailableChildren = 0;
        if (sudoEnv.Availability == "UNAVAILABLE") unavailableChildren++;
        if (powerCapsEnv.Availability == "UNAVAILABLE") unavailableChildren++;
        if (gpuCapsEnv.Availability == "UNAVAILABLE") unavailableChildren++;
        if (thermalEnv.Availability == "UNAVAILABLE") unavailableChildren++;
        if (fanEnv.Availability == "UNAVAILABLE") unavailableChildren++;
        if (provEnv.Availability == "UNAVAILABLE") unavailableChildren++;

        var matrix = new List<HardwareCapabilityMatrixItem>
        {
            new("sudo.status", "elevation", "READ_ONLY", sudoEnv.Data.CapabilityStatus, "WindowsSudo", "standard_user", $"Effective Sudo state: {sudoEnv.Data.EffectiveState}."),
            new("power.plans", "power", "READ_ONLY", powerCapsEnv.Data.EnumeratedSchemeCount > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "Win32PowrProf", "standard_user", $"{powerCapsEnv.Data.EnumeratedSchemeCount} power scheme(s); standby: {powerCapsEnv.Data.StandbyModel}."),
            new("power.mode", "power", "READ_ONLY", powerCapsEnv.Data.PowerModeApiAvailable ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "Win32PowrProfPowerModes", "standard_user", $"AC={powerCapsEnv.Data.ConfiguredAcPowerMode ?? "unknown"}, DC={powerCapsEnv.Data.ConfiguredDcPowerMode ?? "unknown"}, Effective={powerCapsEnv.Data.EffectivePowerMode ?? "unknown"}."),
            new("gpu.status", "gpu", "READ_ONLY", gpuCapsEnv.Data.PhysicalAdapterCount > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "DXGI/WDDM", "standard_user", $"{gpuCapsEnv.Data.PhysicalAdapterCount} physical adapter(s); hybrid={gpuCapsEnv.Data.HybridGraphicsDetected}; wake={gpuCapsEnv.Data.GpuWakeState}."),
            new("gpu.deep", "gpu", "READ_ONLY", gpuCapsEnv.Data.NvidiaNvmlStatus, "nvidia-smi/NVML", "standard_user", gpuCapsEnv.Data.NvidiaNvmlReason),
            new("thermal.status", "thermal", "READ_ONLY", thermalEnv.Data.SensorCount > 0 ? HardwareCapabilityStatus.SupportedAndVerified : HardwareCapabilityStatus.ProviderUnavailable, "WindowsPdhThermalZoneInformation", "standard_user", thermalEnv.Data.SensorCount > 0 ? $"{thermalEnv.Data.SensorCount} ACPI thermal zone(s); CPU package temp requires elevated/OEM sensor." : "No thermal sensors available."),
            new("fan.status", "fan", "READ_ONLY", fanEnv.Data.CapabilityStatus, "WindowsFanTelemetry", fanEnv.RequiredPrivilege ?? "standard_user", fanEnv.Data.SensorDiscoverySummary),
            new("oem.omenmon_discovery", "oem", "READ_ONLY", omenProv?.Status ?? HardwareCapabilityStatus.ProviderUnavailable, "OmenMon_ReadOnlyMetadata", "standard_user", omenProv?.Notes ?? "Not detected."),
            new("power.mode_mutation", "power", "SC5B_CONTROLLED_CONTRACT", HardwareCapabilityStatus.SupportedButUnavailable, "PowerModeMutationService", "standard_user_subject_to_policy", "Controlled reversible power-mode mutation contract unit-qualified; production execution disabled pending operator qualification."),
            new("hardware.fan_and_thermal_mutation", "oem", "FUTURE_SC6B_DESIGN_ONLY", HardwareCapabilityStatus.HardwareUnsupported, "SC.6B_NOT_IMPLEMENTED", "elevated_or_oem_provider", "Fan, GPU clock/power, EC, and BIOS mutations remain excluded pending safe hardware-compatible provider qualification.")
        };

        var distinctDegraded = degraded.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        bool anyTimeout = new[] { sudoEnv.Provenance, powerCapsEnv.Provenance, gpuCapsEnv.Provenance, thermalEnv.Provenance, fanEnv.Provenance }
            .Any(p => p == SystemObservationProvenance.Timeout) || distinctDegraded.Any(d => d.Contains("timeout", StringComparison.OrdinalIgnoreCase));

        string prov = unavailableChildren >= 5 ? SystemObservationProvenance.Unavailable
            : anyTimeout ? SystemObservationProvenance.Timeout
            : hasCached && distinctDegraded.Count == 0 ? SystemObservationProvenance.CachedProvider
            : distinctDegraded.Count == 0 ? SystemObservationProvenance.LiveProvider
            : SystemObservationProvenance.Partial;

        string avail = unavailableChildren >= 5 ? "UNAVAILABLE"
            : (distinctDegraded.Count == 0 ? "AVAILABLE" : "PARTIAL");

        return new SystemObservationEnvelope<HardwareCapabilitiesObservation>(
            "1.0", "hardware.capabilities", now, "WindowsTelemetryProvider", prov, avail, actualPriv, distinctDegraded,
            new HardwareCapabilitiesObservation(mfg, model, board, bios, osBuild, Math.Round(ageSeconds, 2), isStale, matrix, oldestChildTs, hasCached, unavailableChildren),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public async Task<SystemObservationEnvelope<HardwareDoctorObservation>> GetHardwareDoctorAsync(CancellationToken ct = default)
    {
        var capsEnv = await GetHardwareCapabilitiesAsync(ct).ConfigureAwait(false);
        if (capsEnv.Provenance == SystemObservationProvenance.Cancelled || ct.IsCancellationRequested)
        {
            return BuildCancelledEnvelope("hardware.doctor", capsEnv.ObservedAtUtc, capsEnv.PrivilegeLevel, capsEnv.DegradedReasons.ToList(),
                new HardwareDoctorObservation("CANCELLED", capsEnv.Data.SystemManufacturer, capsEnv.Data.SystemModel, capsEnv.Data.BaseBoardProduct, [], []));
        }

        var provEnv = GetHardwareProviders();
        var conflicts = provEnv.Data.Providers.Where(p => !string.IsNullOrWhiteSpace(p.ConflictWarning)).Select(p => $"{p.ProviderId}: {p.ConflictWarning}").ToList();

        var checks = new List<Sc5a6aDiagnosticCheck>
        {
            new("hw.platform_identity", "identity", !string.IsNullOrWhiteSpace(capsEnv.Data.SystemModel) ? "PASS" : "WARN",
                $"Platform: {capsEnv.Data.SystemManufacturer ?? "Unknown"} {capsEnv.Data.SystemModel ?? "Unknown"} (Board {capsEnv.Data.BaseBoardProduct ?? "Unknown"}).",
                $"BIOS: {capsEnv.Data.BiosVersion ?? "Unknown"}, OS Build: {capsEnv.Data.OsBuild}."),
            new("hw.snapshot_freshness", "freshness", capsEnv.Data.IsStale ? "WARN" : (capsEnv.Data.HasCachedObservations ? "INFO" : "PASS"),
                capsEnv.Data.IsStale ? $"Capability snapshot is stale ({capsEnv.Data.SnapshotAgeSeconds:F1}s old)." : $"Capability snapshot age: {capsEnv.Data.SnapshotAgeSeconds:F1}s (hasCached={capsEnv.Data.HasCachedObservations}).",
                $"Oldest child observation UTC: {capsEnv.Data.OldestChildObservationUtc?.ToString("O") ?? "unknown"}."),
            new("hw.child_availability", "availability", capsEnv.Data.ChildUnavailableCount == 0 ? "PASS" : "WARN",
                $"{capsEnv.Data.ChildUnavailableCount} child provider observation(s) unavailable.",
                capsEnv.DegradedReasons.Count == 0 ? "All child providers reported live data." : string.Join("; ", capsEnv.DegradedReasons.Take(6))),
            new("hw.provider_conflicts", "safety", conflicts.Count == 0 ? "PASS" : "WARN",
                conflicts.Count == 0 ? "No active OEM/driver conflicts detected." : $"{conflicts.Count} active provider conflict(s) detected.",
                conflicts.Count == 0 ? "No conflicting OEM services or unsafe drivers observed." : string.Join(" | ", conflicts)),
            new("hw.read_only_boundary", "governance", "PASS",
                "SC.5B/SC.6A.1 read-only observation boundary intact: zero live mutations, zero OmenMon auto-launch, zero EC writes.",
                "Power-mode mutation is gated behind controlled preview/authorization/verification/rollback contracts; OEM hardware mutations remain disabled.")
        };

        var degraded = capsEnv.DegradedReasons.Concat(provEnv.DegradedReasons).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string overall = capsEnv.Availability == "UNAVAILABLE" ? "UNAVAILABLE"
            : (conflicts.Count > 0 || capsEnv.Data.IsStale || capsEnv.Data.ChildUnavailableCount > 0 || degraded.Count > 0 ? "READY_WITH_WARNINGS" : "HEALTHY_READ_ONLY");

        return new SystemObservationEnvelope<HardwareDoctorObservation>(
            "1.0", "hardware.doctor", capsEnv.ObservedAtUtc, "WindowsTelemetryProvider",
            capsEnv.Provenance, capsEnv.Availability, capsEnv.PrivilegeLevel, degraded,
            new HardwareDoctorObservation(overall, capsEnv.Data.SystemManufacturer, capsEnv.Data.SystemModel, capsEnv.Data.BaseBoardProduct, conflicts, checks),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: capsEnv.ActualExecutionPrivilege);
    }

    private static string? ReadBoardProductIdSafe()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return null;
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            return key?.GetValue("BaseBoardProduct")?.ToString()?.Trim();
        }
        catch { return null; }
    }
}
