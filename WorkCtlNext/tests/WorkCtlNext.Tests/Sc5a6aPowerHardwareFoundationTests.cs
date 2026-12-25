using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Controlled negative-control and contract tests for SC.5A (Windows Sudo & Power Read-Only Foundation)
/// and SC.6A (Dynamic Hardware, GPU, Thermal & Fan Capability Discovery), updated for SC.5B / SC.6A.1 honesty fixes.
/// Strictly zero privileged mutations, zero UAC prompts, zero OmenMon execution.
/// </summary>
public sealed class Sc5a6aPowerHardwareFoundationTests
{
    private static readonly Guid BalancedGuid = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");

    private static Sc5a6aRegistryReadResult AbsentReg() => new(null, "ABSENT");

    private static Sc5a6aBoundedProcessResult OkProc(string stdout, string stderr = "", bool truncated = false) => new(0, stdout, stderr, null, OutputTruncated: truncated);

    private static Sc5a6aBoundedProcessResult ErrProc(string err, int code = -1) => new(code, string.Empty, string.Empty, err, TimedOut: err == "timeout", Cancelled: err == "cancelled");

    private static Sc5a6aServiceQueryResult AbsentSvc()
        => new(false, null, null, "NOT_FOUND", null);

    private static Sc5a6aServiceQueryResult RunningSvc(string startType = "Automatic")
        => new(true, "Running", startType, "AVAILABLE", null);

    private static WindowsTelemetryProvider CreateProvider(Sc5a6aProbeAdapters adapters)
    {
        var p = new WindowsTelemetryProvider();
        p.Sc5a6aAdapters = adapters;
        return p;
    }

    // 1. Missing sudo.exe
    [Fact]
    public async Task SudoStatus_MissingExecutable_ReportsProviderUnavailable()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetOsBuild = () => 26300,
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(false, null, "NOT_INSTALLED", "missing"),
            ReadSudoRegistryState = () => AbsentReg(),
            ReadSudoPolicyState = () => AbsentReg()
        });

        var env = await p.GetSudoStatusAsync(TestContext.Current.CancellationToken);
        Assert.Equal("UNAVAILABLE", env.Availability);
        Assert.Equal("NOT_INSTALLED", env.Data.EffectiveState);
        Assert.Equal(HardwareCapabilityStatus.ProviderUnavailable, env.Data.CapabilityStatus);
        Assert.Contains("sudo_executable_missing", env.DegradedReasons);
    }

    // 2. Unsupported OS build
    [Fact]
    public async Task SudoStatus_UnsupportedOsBuild_ReportsHardwareUnsupported()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetOsBuild = () => 22631,
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(false, null, "NOT_INSTALLED", "old build"),
            ReadSudoRegistryState = () => AbsentReg(),
            ReadSudoPolicyState = () => AbsentReg()
        });

        var doc = await p.GetSudoDoctorAsync(TestContext.Current.CancellationToken);
        Assert.False(doc.Data.Status.OsBuildEligible);
        Assert.Equal("UNSUPPORTED_OS_BUILD", doc.Data.OverallReadiness);
        Assert.Equal(HardwareCapabilityStatus.HardwareUnsupported, doc.Data.Status.CapabilityStatus);
        Assert.False(doc.Data.MutatingActionsSupported);
    }

    // 3. Unavailable power provider
    [Fact]
    public async Task PowerInspect_UnavailablePowerProvider_ReportsProviderUnavailable()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            EnumeratePowerPlans = () => ([], null, "powrprof_error")
        });

        var env = await p.GetPowerInspectAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal("UNAVAILABLE", env.Availability);
        Assert.Equal(HardwareCapabilityStatus.ProviderUnavailable, env.Data.CapabilityStatus);
        Assert.Contains("power_provider_unavailable", env.DegradedReasons);
    }

    // 4. Missing power scheme
    [Fact]
    public async Task PowerInspect_MissingSchemeQuery_ReportsNotFound()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            EnumeratePowerPlans = () => ([new Win32HardwareObservabilityInterop.RawPowerPlan(BalancedGuid, "Balanced", true)], BalancedGuid, null)
        });

        var env = await p.GetPowerInspectAsync("Ultimate Performance Nonexistent", TestContext.Current.CancellationToken);
        Assert.Equal("NOT_FOUND", env.Availability);
        Assert.Contains("power_scheme_not_found", env.DegradedReasons);
    }

    // 5. Modern Standby S0 with single Balanced scheme does NOT overclaim OEM restriction (PH-05)
    [Fact]
    public async Task PowerCapabilities_ModernStandbySingleScheme_DetectsS0AndUnsupportedS3WithoutOverclaimingOemRestriction()
    {
        const string powerCfgA = """
            The following sleep states are available on this system:
                Standby (S0 Low Power Idle) Network Connected
                Hibernate

            The following sleep states are not available on this system:
                Standby (S1)
                    The system firmware does not support this standby state.
                Standby (S3)
                    The system firmware does not support this standby state.
            """;

        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            EnumeratePowerPlans = () => ([new Win32HardwareObservabilityInterop.RawPowerPlan(BalancedGuid, "Balanced", true)], BalancedGuid, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult(OkProc(powerCfgA))
        });

        var env = await p.GetPowerCapabilitiesAsync(TestContext.Current.CancellationToken);
        Assert.True(env.Data.ModernStandbyDetected);
        Assert.False(env.Data.OemPowerRestrictionDetected);
        Assert.Equal("MODERN_STANDBY_S0_LOW_POWER_IDLE", env.Data.StandbyModel);
        Assert.Contains(env.Data.Capabilities, c => c.CapabilityId == "power.legacy_s3_sleep" && c.Status == HardwareCapabilityStatus.HardwareUnsupported);
        Assert.Contains(env.Data.Capabilities, c => c.CapabilityId == "power.mode" && c.Status == HardwareCapabilityStatus.SupportedAndVerified);
    }

    // 6. Missing OmenMon
    [Fact]
    public void HardwareProviders_MissingOmenMon_ReportsProviderUnavailableAndNeverAutoLaunches()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            ReadSystemIdentity = () => ("HP", "Victus by HP Gaming Laptop 15-fa1xxx", "8C3F", "F.18"),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null),
            InspectServiceState = _ => AbsentSvc(),
            DetectHpAcpiRegistryHint = () => true,
            FindNvidiaSmiPath = () => null,
            FindNvmlInterfacePath = () => null
        });

        var env = p.GetHardwareProviders();
        var omen = Assert.Single(env.Data.Providers, x => x.ProviderId == "thirdparty.omenmon");
        Assert.Equal(HardwareCapabilityStatus.ProviderUnavailable, omen.Status);
        Assert.False(omen.AutoLaunchAllowed);
        Assert.False(omen.Detected);
        Assert.False(omen.Probed);
    }

    // 7. Unsupported HP model (non-HP OEM)
    [Fact]
    public void HardwareProviders_NonHpSystem_ReportsHpHintAndOmenMonHardwareUnsupported()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            ReadSystemIdentity = () => ("LENOVO", "ThinkPad X1 Carbon", "21HM", "N3XET50W"),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null),
            InspectServiceState = _ => AbsentSvc(),
            DetectHpAcpiRegistryHint = () => false,
            FindNvidiaSmiPath = () => null,
            FindNvmlInterfacePath = () => null
        });

        var env = p.GetHardwareProviders();
        var hpHint = Assert.Single(env.Data.Providers, x => x.ProviderId == "hp.wmi_bios");
        var omen = Assert.Single(env.Data.Providers, x => x.ProviderId == "thirdparty.omenmon");
        Assert.Equal(HardwareCapabilityStatus.HardwareUnsupported, hpHint.Status);
        Assert.Equal(HardwareCapabilityStatus.HardwareUnsupported, omen.Status);
    }

    // 8. Unavailable NVIDIA (nvidia-smi missing with NVIDIA DXGI adapter present)
    [Fact]
    public void GpuCapabilities_NvidiaSmiMissing_ReportsProviderUnavailable()
    {
        var fakeGpu = new SystemObservationEnvelope<GpuStatusObservationResult>(
            "1.0", "gpu.status", DateTimeOffset.UtcNow, "Test", SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [],
            new GpuStatusObservationResult(1, 1, 0, false, "test",
            [
                new GpuAdapterObservation("0x1", 0x10DE, "NVIDIA", 0x25AD, "NVIDIA GeForce RTX 2050", "Discrete", false, 4293918720, 0, 8000000000, null, null, null, null, "UNKNOWN", "32.0.16.2147", "DXGI")
            ]));

        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetGpuStatusOverride = () => fakeGpu,
            FindNvidiaSmiPath = () => null,
            FindNvmlInterfacePath = () => null
        });

        var env = p.GetGpuCapabilities();
        Assert.False(env.Data.NvidiaSmiPresent);
        Assert.Equal(HardwareCapabilityStatus.ProviderUnavailable, env.Data.NvidiaNvmlStatus);
        Assert.Contains("nvidia_smi_unavailable", env.DegradedReasons);
    }

    // 9. Idle / inaccessible dGPU (PH-04: never claims dGPU wake state was measured)
    [Fact]
    public void GpuCapabilities_HybridDiscreteGpu_SkipsDeepQueryAndReportsWakeStateNotMeasured()
    {
        var fakeGpu = new SystemObservationEnvelope<GpuStatusObservationResult>(
            "1.0", "gpu.status", DateTimeOffset.UtcNow, "Test", SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [],
            new GpuStatusObservationResult(2, 2, 0, true, "test",
            [
                new GpuAdapterObservation("0x1", 0x8086, "Intel", 0x46A3, "Intel(R) UHD Graphics", "Integrated", false, 134217728, 0, 8000000000, null, null, null, null, "UNKNOWN", "32.0.101.7088", "DXGI"),
                new GpuAdapterObservation("0x2", 0x10DE, "NVIDIA", 0x25AD, "NVIDIA GeForce RTX 2050", "Discrete", false, 4293918720, 0, 8000000000, null, null, null, null, "UNKNOWN", "32.0.16.2147", "DXGI")
            ]));

        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetGpuStatusOverride = () => fakeGpu,
            FindNvidiaSmiPath = () => @"C:\Windows\System32\nvidia-smi.exe",
            FindNvmlInterfacePath = () => @"C:\Windows\System32\nvml.dll"
        });

        var env = p.GetGpuCapabilities();
        Assert.True(env.Data.HybridGraphicsDetected);
        Assert.Equal("GPU_WAKE_STATE_NOT_MEASURED", env.Data.GpuWakeState);
        Assert.Equal("INTENTIONALLY_SKIPPED", env.Data.DeepQueryState);
        Assert.Equal(HardwareCapabilityStatus.NotProbed, env.Data.NvidiaNvmlStatus);
    }

    // 10. Missing thermal sensor
    [Fact]
    public async Task HardwareCapabilities_MissingThermalSensor_ReportsProviderUnavailable()
    {
        var emptyThermal = new SystemObservationEnvelope<ThermalStatusObservationResult>(
            "1.0", "thermal.status", DateTimeOffset.UtcNow, "Test", SystemObservationProvenance.Unavailable, "UNAVAILABLE", "standard_user", ["no_sensors"],
            new ThermalStatusObservationResult(0, "UNAVAILABLE_STANDARD_USER", "OMENMON_TELEMETRY_DEFERRED_TO_SC6", []));

        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetThermalStatusOverride = () => emptyThermal,
            GetGpuStatusOverride = () => new SystemObservationEnvelope<GpuStatusObservationResult>("1.0", "gpu.status", DateTimeOffset.UtcNow, "Test", SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [], new GpuStatusObservationResult(0, 0, 0, false, "t", [])),
            EnumeratePowerPlans = () => ([], null, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult(OkProc("")),
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(false, null, "NOT_INSTALLED", "m"),
            InspectServiceState = _ => AbsentSvc(),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null)
        });

        var env = await p.GetHardwareCapabilitiesAsync(TestContext.Current.CancellationToken);
        var thermalCap = Assert.Single(env.Data.Capabilities, c => c.CapabilityId == "thermal.status");
        Assert.Equal(HardwareCapabilityStatus.ProviderUnavailable, thermalCap.Status);
    }

    // 11. PH-02: Unimplemented fan backend reports NOT_IMPLEMENTED (never PermissionRequired when not probed)
    [Fact]
    public void FanStatus_UnimplementedStandardUserBackend_ReportsNotImplementedAndNeverFabricatesRpm()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            ProbeFanSensors = () => new Sc5a6aFanProbeResult([], "NOT_IMPLEMENTED", "No native Win32 fan sensor backend implemented."),
            InspectServiceState = name => name == "HPOmenCap" ? RunningSvc() : AbsentSvc()
        });

        var env = p.GetFanStatus();
        Assert.Equal(0, env.Data.LiveReadableFanCount);
        Assert.Equal("UNAVAILABLE", env.Availability);
        Assert.Equal(HardwareCapabilityStatus.NotImplemented, env.Data.CapabilityStatus);
        Assert.True(env.Data.OmenMonConflictDetected);
        Assert.Contains("No native Win32 fan sensor backend implemented.", env.DegradedReasons);
    }

    // 12. Provider timeout
    [Fact]
    public async Task SudoStatus_ProviderTimeout_ReportsTimeoutProvenance()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetOsBuild = () => 26300,
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(true, @"C:\Windows\System32\sudo.exe", "DISABLED_OR_DEFAULT", "present"),
            ReadSudoRegistryState = () => AbsentReg(),
            ReadSudoPolicyState = () => AbsentReg(),
            RunSudoVersionAsync = (_, _) => Task.FromResult(ErrProc("timeout"))
        });

        var env = await p.GetSudoStatusAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SystemObservationProvenance.Timeout, env.Provenance);
        Assert.Contains("sudo_version_timeout", env.DegradedReasons);
    }

    // 13. Provider cancellation
    [Fact]
    public async Task PowerInspect_ProviderCancellation_ReportsCancelledProvenance()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            EnumeratePowerPlans = () => ([new Win32HardwareObservabilityInterop.RawPowerPlan(BalancedGuid, "Balanced", true)], BalancedGuid, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult(ErrProc("cancelled"))
        });

        var env = await p.GetPowerInspectAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(SystemObservationProvenance.Cancelled, env.Provenance);
        Assert.Equal("CANCELLED", env.Availability);
        Assert.Contains("provider_cancelled", env.DegradedReasons);
    }

    // 14. Malformed provider output
    [Fact]
    public async Task PowerInspect_MalformedPowerCfgOutput_DegradesCleanlyWithoutCrashing()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            EnumeratePowerPlans = () => ([new Win32HardwareObservabilityInterop.RawPowerPlan(BalancedGuid, "Balanced", true)], BalancedGuid, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult(OkProc("GARBAGE_UNPARSEABLE_OUTPUT")),
            RunPowerCfgQuerySchemeAsync = (_, _) => Task.FromResult(OkProc("CORRUPTED_NO_GUIDS_HERE"))
        });

        var env = await p.GetPowerInspectAsync("Balanced", TestContext.Current.CancellationToken);
        Assert.Equal("PARTIAL", env.Availability);
        Assert.Equal(0, env.Data.SettingCount);
        Assert.Contains("powercfg_query_malformed_output", env.DegradedReasons);
    }

    // 15. Stale capability snapshot
    [Fact]
    public async Task HardwareDoctor_StaleCapabilitySnapshot_FlagsWarningAndCachedProvenance()
    {
        DateTimeOffset now = new(2026, 12, 25, 18, 0, 0, TimeSpan.Zero);
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetUtcNow = () => now,
            GetSnapshotTimestampOverride = () => now.AddMinutes(-15),
            StaleThresholdSeconds = 300.0,
            GetGpuStatusOverride = () => new SystemObservationEnvelope<GpuStatusObservationResult>("1.0", "gpu.status", now, "Test", SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [], new GpuStatusObservationResult(0, 0, 0, false, "t", [])),
            GetThermalStatusOverride = () => new SystemObservationEnvelope<ThermalStatusObservationResult>("1.0", "thermal.status", now, "Test", SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [], new ThermalStatusObservationResult(1, "AVAILABLE", "OK", [])),
            EnumeratePowerPlans = () => ([new Win32HardwareObservabilityInterop.RawPowerPlan(BalancedGuid, "Balanced", true)], BalancedGuid, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult(OkProc("")),
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(false, null, "NOT_INSTALLED", "m"),
            InspectServiceState = _ => AbsentSvc(),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null)
        });

        var caps = await p.GetHardwareCapabilitiesAsync(TestContext.Current.CancellationToken);
        Assert.True(caps.Data.IsStale);
        Assert.True(caps.Provenance is SystemObservationProvenance.CachedProvider or SystemObservationProvenance.Partial);
        Assert.Contains("stale_capability_snapshot", caps.DegradedReasons);

        var doc = await p.GetHardwareDoctorAsync(TestContext.Current.CancellationToken);
        Assert.Equal("READY_WITH_WARNINGS", doc.Data.OverallStatus);
        Assert.Contains(doc.Data.Checks, c => c.CheckId == "hw.snapshot_freshness" && c.Status == "WARN");
    }

    // 16. Unsupported mutation (SC.5B power mode mutation disabled in production; SC.6B design-only)
    [Fact]
    public async Task HardwareCapabilities_MutatingPowerAndFanControl_MarkedHonestly()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetGpuStatusOverride = () => new SystemObservationEnvelope<GpuStatusObservationResult>("1.0", "gpu.status", DateTimeOffset.UtcNow, "Test", SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [], new GpuStatusObservationResult(0, 0, 0, false, "t", [])),
            GetThermalStatusOverride = () => new SystemObservationEnvelope<ThermalStatusObservationResult>("1.0", "thermal.status", DateTimeOffset.UtcNow, "Test", SystemObservationProvenance.Unavailable, "UNAVAILABLE", "standard_user", [], new ThermalStatusObservationResult(0, "UNAVAILABLE", "DEFERRED", [])),
            EnumeratePowerPlans = () => ([], null, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult(OkProc("")),
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(false, null, "NOT_INSTALLED", "m"),
            InspectServiceState = _ => AbsentSvc(),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null)
        });

        var env = await p.GetHardwareCapabilitiesAsync(TestContext.Current.CancellationToken);
        Assert.Contains(env.Data.Capabilities, c => c.CapabilityId == "power.mode_mutation" && c.OperationMode == "SC5B_CONTROLLED_CONTRACT" && c.Status == HardwareCapabilityStatus.SupportedButUnavailable);
        Assert.Contains(env.Data.Capabilities, c => c.CapabilityId == "hardware.fan_and_thermal_mutation" && c.OperationMode == "FUTURE_SC6B_DESIGN_ONLY" && c.Status == HardwareCapabilityStatus.HardwareUnsupported);
    }

    // 18. Completion for unavailable capabilities & live power_plan completion
    [Fact]
    public void StructuredCompletion_PowerInspect_UsesLivePowerPlanHintsAndHandlesEmptyUnavailableProvider()
    {
        var withPlan = new StructuredCompletionService(
            powerPlanHintsProvider: () => [(BalancedGuid.ToString("D"), "Balanced (Active)")]);
        var res1 = withPlan.Complete(new StructuredCompletionRequest("workctl power inspect ", 22, CompletionShellKind.PowerShell7));
        Assert.Contains(res1.Candidates, i => i.InsertText.Contains(BalancedGuid.ToString("D"), StringComparison.OrdinalIgnoreCase));

        var unavailable = new StructuredCompletionService(powerPlanHintsProvider: () => []);
        var res2 = unavailable.Complete(new StructuredCompletionRequest("workctl power inspect ", 22, CompletionShellKind.PowerShell7));
        Assert.DoesNotContain(res2.Candidates, i => i.InsertText.Contains("Ultimate", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CapabilityRegistry_And_CommandCatalog_RegisterAllSc5a6aAndSc5bReadOnlyCapabilities()
    {
        var dispatcher = new CapabilityDispatcher(new WorkctlPathsConfig(Path.GetTempPath(), "pwsh", "", "", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)), new ProcessRunner());
        string[] expectedIds =
        [
            "sudo.status", "sudo.doctor",
            "power.inspect", "power.capabilities",
            "power.mode", "power.mode.list", "power.mode.inspect",
            "gpu.capabilities", "fan.status",
            "hardware.capabilities", "hardware.providers", "hardware.doctor"
        ];

        foreach (string id in expectedIds)
        {
            Assert.True(dispatcher.Registry.TryGet(id, out var cap), $"Capability '{id}' should be registered.");
            Assert.NotNull(cap);
            Assert.Equal(RiskClassification.ReadOnly, cap!.Risk);
        }

        var workctl = CommandKnowledgeCatalog.FindTool("workctl");
        Assert.NotNull(workctl);
        Assert.Contains(workctl!.Subcommands, s => s.Path.SequenceEqual(["elevate", "sudo"]) && s.Risk == CommandRiskLevel.ReadOnly);
        Assert.Contains(workctl.Subcommands, s => s.Path.SequenceEqual(["power", "inspect"]) && s.PositionalArgKinds.Contains("power_plan"));
        Assert.Contains(workctl.Subcommands, s => s.Path.SequenceEqual(["power", "mode", "inspect"]) && s.PositionalArgKinds.Contains("power_mode"));
        Assert.Contains(workctl.Subcommands, s => s.Path.SequenceEqual(["hardware", "doctor"]) && s.Risk == CommandRiskLevel.ReadOnly);
    }
}