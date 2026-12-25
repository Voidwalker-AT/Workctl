using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Controlled negative-control and contract tests for SC.5A (Windows Sudo & Power Read-Only Foundation)
/// and SC.6A (Dynamic Hardware, GPU, Thermal & Fan Capability Discovery).
/// Strictly zero privileged mutations, zero UAC prompts, zero OmenMon execution.
/// </summary>
public sealed class Sc5a6aPowerHardwareFoundationTests
{
    private static readonly Guid BalancedGuid = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");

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
            ReadSudoRegistryValue = () => null,
            ReadSudoPolicyValue = () => null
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
            ReadSudoRegistryValue = () => null,
            ReadSudoPolicyValue = () => null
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

    // 5. Unsupported power setting (Modern Standby S0 with S3 disabled + OEM restriction)
    [Fact]
    public async Task PowerCapabilities_ModernStandbySingleScheme_DetectsOemRestrictionAndUnsupportedS3()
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
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult((0, powerCfgA, string.Empty, (string?)null))
        });

        var env = await p.GetPowerCapabilitiesAsync(TestContext.Current.CancellationToken);
        Assert.True(env.Data.ModernStandbyDetected);
        Assert.True(env.Data.OemPowerRestrictionDetected);
        Assert.Equal("MODERN_STANDBY_S0_LOW_POWER_IDLE", env.Data.StandbyModel);
        Assert.Contains(env.Data.Capabilities, c => c.CapabilityId == "power.legacy_s3_sleep" && c.Status == HardwareCapabilityStatus.HardwareUnsupported);
        Assert.Contains(env.Data.Capabilities, c => c.CapabilityId == "power.scheme_switch" && c.Status == HardwareCapabilityStatus.SupportedButUnavailable);
    }

    // 6. Missing OmenMon
    [Fact]
    public void HardwareProviders_MissingOmenMon_ReportsProviderUnavailableAndNeverAutoLaunches()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            ReadSystemIdentity = () => ("HP", "Victus by HP Gaming Laptop 15-fa1xxx", "8C3F", "F.18"),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null),
            InspectServiceState = _ => (false, null, null, null),
            DetectHpWmiBiosNamespace = () => true,
            FindNvidiaSmiPath = () => null
        });

        var env = p.GetHardwareProviders();
        var omen = Assert.Single(env.Data.Providers, x => x.ProviderId == "thirdparty.omenmon");
        Assert.Equal(HardwareCapabilityStatus.ProviderUnavailable, omen.Status);
        Assert.False(omen.AutoLaunchAllowed);
    }

    // 7. Unsupported HP model (non-HP OEM)
    [Fact]
    public void HardwareProviders_NonHpSystem_ReportsHpWmiAndOmenMonHardwareUnsupported()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            ReadSystemIdentity = () => ("LENOVO", "ThinkPad X1 Carbon", "21HM", "N3XET50W"),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null),
            InspectServiceState = _ => (false, null, null, null),
            DetectHpWmiBiosNamespace = () => false,
            FindNvidiaSmiPath = () => null
        });

        var env = p.GetHardwareProviders();
        var hpWmi = Assert.Single(env.Data.Providers, x => x.ProviderId == "hp.wmi_bios");
        var omen = Assert.Single(env.Data.Providers, x => x.ProviderId == "thirdparty.omenmon");
        Assert.Equal(HardwareCapabilityStatus.HardwareUnsupported, hpWmi.Status);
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
            FindNvidiaSmiPath = () => null
        });

        var env = p.GetGpuCapabilities();
        Assert.False(env.Data.NvidiaSmiPresent);
        Assert.Equal(HardwareCapabilityStatus.ProviderUnavailable, env.Data.NvidiaNvmlStatus);
        Assert.Contains("nvidia_smi_unavailable", env.DegradedReasons);
    }

    // 9. Idle / inaccessible dGPU (nvidia-smi present but NOT invoked to avoid waking idle dGPU)
    [Fact]
    public void GpuCapabilities_IdleDiscreteGpu_DoesNotWakeAndReportsSupportedButUnavailable()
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
            FindNvidiaSmiPath = () => @"C:\Windows\System32\nvidia-smi.exe"
        });

        var env = p.GetGpuCapabilities();
        Assert.True(env.Data.HybridGraphicsDetected);
        Assert.Equal(HardwareCapabilityStatus.SupportedButUnavailable, env.Data.NvidiaNvmlStatus);
        Assert.Contains("never wakes idle discrete GPU", env.Data.WakeBehaviorNote, StringComparison.OrdinalIgnoreCase);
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
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult((0, "", "", (string?)null)),
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(false, null, "NOT_INSTALLED", "m"),
            InspectServiceState = _ => (false, null, null, null),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null)
        });

        var env = await p.GetHardwareCapabilitiesAsync(TestContext.Current.CancellationToken);
        var thermalCap = Assert.Single(env.Data.Capabilities, c => c.CapabilityId == "thermal.status");
        Assert.Equal(HardwareCapabilityStatus.ProviderUnavailable, thermalCap.Status);
    }

    // 11. Missing fan telemetry & 17. Permission-required operation
    [Fact]
    public void FanStatus_NoNonElevatedSensors_ReportsPermissionRequiredAndNeverFabricatesRpm()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            ReadFanSensors = () => [],
            InspectServiceState = name => name == "HPOmenCap" ? (true, "Running", "Automatic", null) : (false, null, null, null)
        });

        var env = p.GetFanStatus();
        Assert.Equal(0, env.Data.LiveReadableFanCount);
        Assert.Equal(HardwareCapabilityStatus.PermissionRequired, env.Data.CapabilityStatus);
        Assert.Equal("elevated_or_oem_provider", env.RequiredPrivilege);
        Assert.True(env.Data.OmenMonConflictDetected);
        Assert.Contains("fan_telemetry_unavailable_standard_user", env.DegradedReasons);
    }

    // 12. Provider timeout
    [Fact]
    public async Task SudoStatus_ProviderTimeout_ReportsTimeoutProvenance()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetOsBuild = () => 26300,
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(true, @"C:\Windows\System32\sudo.exe", "DISABLED_OR_DEFAULT", "present"),
            ReadSudoRegistryValue = () => null,
            ReadSudoPolicyValue = () => null,
            RunSudoVersionAsync = (_, _) => Task.FromResult((-1, string.Empty, string.Empty, (string?)"timeout"))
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
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult((-1, string.Empty, string.Empty, (string?)"cancelled"))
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
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult((0, "GARBAGE_UNPARSEABLE_OUTPUT", string.Empty, (string?)null)),
            RunPowerCfgQuerySchemeAsync = (_, _) => Task.FromResult((0, "CORRUPTED_NO_GUIDS_HERE", string.Empty, (string?)null))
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
            GetThermalStatusOverride = () => new SystemObservationEnvelope<ThermalStatusObservationResult>("1.0", "thermal.status", now, "Test", SystemObservationProvenance.Unavailable, "UNAVAILABLE", "standard_user", [], new ThermalStatusObservationResult(0, "UNAVAILABLE", "DEFERRED", [])),
            EnumeratePowerPlans = () => ([], null, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult((0, "", "", (string?)null)),
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(false, null, "NOT_INSTALLED", "m"),
            InspectServiceState = _ => (false, null, null, null),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null)
        });

        var caps = await p.GetHardwareCapabilitiesAsync(TestContext.Current.CancellationToken);
        Assert.True(caps.Data.IsStale);
        Assert.Equal(SystemObservationProvenance.CachedProvider, caps.Provenance);
        Assert.Contains("stale_capability_snapshot", caps.DegradedReasons);

        var doc = await p.GetHardwareDoctorAsync(TestContext.Current.CancellationToken);
        Assert.Equal("READY_WITH_WARNINGS", doc.Data.OverallStatus);
        Assert.Contains(doc.Data.Checks, c => c.CheckId == "hw.snapshot_freshness" && c.Status == "WARN");
    }

    // 16. Unsupported mutation (SC.5A / SC.6A strictly read-only)
    [Fact]
    public async Task HardwareCapabilities_MutatingPowerAndFanControl_MarkedHardwareUnsupportedDesignOnly()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetGpuStatusOverride = () => new SystemObservationEnvelope<GpuStatusObservationResult>("1.0", "gpu.status", DateTimeOffset.UtcNow, "Test", SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [], new GpuStatusObservationResult(0, 0, 0, false, "t", [])),
            GetThermalStatusOverride = () => new SystemObservationEnvelope<ThermalStatusObservationResult>("1.0", "thermal.status", DateTimeOffset.UtcNow, "Test", SystemObservationProvenance.Unavailable, "UNAVAILABLE", "standard_user", [], new ThermalStatusObservationResult(0, "UNAVAILABLE", "DEFERRED", [])),
            EnumeratePowerPlans = () => ([], null, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult((0, "", "", (string?)null)),
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(false, null, "NOT_INSTALLED", "m"),
            InspectServiceState = _ => (false, null, null, null),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null)
        });

        var env = await p.GetHardwareCapabilitiesAsync(TestContext.Current.CancellationToken);
        Assert.Contains(env.Data.Capabilities, c => c.CapabilityId == "power.scheme_mutation" && c.OperationMode == "FUTURE_SC5B_DESIGN_ONLY" && c.Status == HardwareCapabilityStatus.HardwareUnsupported);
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

        // Unavailable power plan provider returns empty hints cleanly without fabricating plans
        var unavailable = new StructuredCompletionService(powerPlanHintsProvider: () => []);
        var res2 = unavailable.Complete(new StructuredCompletionRequest("workctl power inspect ", 22, CompletionShellKind.PowerShell7));
        Assert.DoesNotContain(res2.Candidates, i => i.InsertText.Contains("Ultimate", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CapabilityRegistry_And_CommandCatalog_RegisterAllNineSc5a6aReadOnlyCapabilities()
    {
        var dispatcher = new CapabilityDispatcher(new WorkctlPathsConfig(Path.GetTempPath(), "pwsh", "", "", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)), new ProcessRunner());
        string[] expectedIds =
        [
            "sudo.status", "sudo.doctor",
            "power.inspect", "power.capabilities",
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
        Assert.Contains(workctl.Subcommands, s => s.Path.SequenceEqual(["hardware", "doctor"]) && s.Risk == CommandRiskLevel.ReadOnly);
    }
}
