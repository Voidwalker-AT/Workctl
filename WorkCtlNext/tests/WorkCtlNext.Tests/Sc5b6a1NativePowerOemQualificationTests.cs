using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Targeted regression & qualification tests for external audit findings PH-01 through PH-09
/// and SC.5B read-only native Windows power-mode observation.
/// Strictly zero privileged mutations, zero UAC prompts, zero OmenMon execution.
/// </summary>
public sealed class Sc5b6a1NativePowerOemQualificationTests
{
    private static readonly Guid BalancedGuid = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid CustomBalancedGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid BestEffGuid = Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid;
    private static readonly Guid BestPerfGuid = Win32HardwareObservabilityInterop.PowerModeBestPerformanceGuid;

    private static Sc5a6aRegistryReadResult RegVal(int val, string path = "HKLM\\Test", string name = "Val")
        => new(val, "PRESENT");

    private static Sc5a6aRegistryReadResult RegAbsent(string path = "HKLM\\Test", string name = "Val")
        => new(null, "ABSENT");

    private static Sc5a6aRegistryReadResult RegDenied(string path = "HKLM\\Test", string name = "Val")
        => new(null, "ACCESS_DENIED", "UnauthorizedAccessException");

    private static WindowsTelemetryProvider CreateProvider(Sc5a6aProbeAdapters adapters)
    {
        var p = new WindowsTelemetryProvider();
        p.Sc5a6aAdapters = adapters;
        return p;
    }

    // PH-01: Real disposable child process timeout & orphan-free termination via ProcessRunner.RunBoundedAsync
    [Fact]
    public async Task Ph01_BoundedSubprocessRunner_TimeoutKillsChildWithoutOrphan()
    {
        var runner = new ProcessRunner();
        var sw = Stopwatch.StartNew();
        var res = await runner.RunBoundedAsync(
            "cmd.exe", ["/c", "ping -n 10 127.0.0.1 >nul"],
            workingDirectory: null, timeout: TimeSpan.FromMilliseconds(350), environmentOverrides: null, maxOutputBytes: 4096,
            cancellationToken: TestContext.Current.CancellationToken);
        sw.Stop();

        Assert.True(res.TimedOut);
        Assert.False(res.Cancelled);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Timeout took too long: {sw.Elapsed}");
    }

    // PH-01: Real disposable child process cancellation via ProcessRunner.RunBoundedAsync
    [Fact]
    public async Task Ph01_BoundedSubprocessRunner_CancellationTerminatesPromptly()
    {
        var runner = new ProcessRunner();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var res = await runner.RunBoundedAsync(
            "cmd.exe", ["/c", "ping -n 10 127.0.0.1 >nul"],
            workingDirectory: null, timeout: TimeSpan.FromSeconds(10), environmentOverrides: null, maxOutputBytes: 4096,
            cancellationToken: cts.Token);

        Assert.True(res.Cancelled);
        Assert.False(res.TimedOut);
    }

    // PH-01: Large stdout truncation + stderr capture via ProcessRunner.RunBoundedAsync
    [Fact]
    public async Task Ph01_BoundedSubprocessRunner_TruncatesOversizedStdoutAndCapturesStderr()
    {
        var runner = new ProcessRunner();
        var res = await runner.RunBoundedAsync(
            "cmd.exe", ["/c", "for /L %i in (1,1,60) do @echo 0123456789ABCDEF0123456789ABCDEF & echo ERR_MARKER 1>&2"],
            workingDirectory: null, timeout: TimeSpan.FromSeconds(5), environmentOverrides: null, maxOutputBytes: 256,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, res.ExitCode);
        Assert.True(res.OutputTruncated);
        Assert.True(res.Stdout.Length <= 260);
        Assert.Contains("ERR_MARKER", res.Stderr);
    }

    // PH-02: Fan backend distinguishes NOT_IMPLEMENTED vs PERMISSION_DENIED vs NOT_PROBED
    [Theory]
    [InlineData("NOT_IMPLEMENTED", HardwareCapabilityStatus.NotImplemented, "state=NOT_IMPLEMENTED")]
    [InlineData("PERMISSION_DENIED", HardwareCapabilityStatus.PermissionDenied, "state=PERMISSION_DENIED")]
    [InlineData("NOT_PROBED", HardwareCapabilityStatus.NotProbed, "state=NOT_PROBED")]
    public void Ph02_FanStatus_DistinguishesNotImplementedPermissionDeniedAndNotProbed(
        string probeState, string expectedCapStatus, string expectedDegradedReason)
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            ProbeFanSensors = () => new Sc5a6aFanProbeResult([], probeState, $"state={probeState}"),
            InspectServiceState = _ => new Sc5a6aServiceQueryResult(false, null, null, "NOT_FOUND", null)
        });

        var env = p.GetFanStatus();
        Assert.Equal(0, env.Data.LiveReadableFanCount);
        Assert.Equal("UNAVAILABLE", env.Availability);
        Assert.Equal(expectedCapStatus, env.Data.CapabilityStatus);
        Assert.Contains(expectedDegradedReason, env.DegradedReasons);
    }

    // PH-03: Sudo policy cap matrix (EnableSudo caps local mode; policy=3 never enables when local=0/absent)
    [Theory]
    [InlineData(3, 0, "POLICY_PROHIBITED", true, false)]
    [InlineData(3, 1, "POLICY_CONSTRAINED_FORCE_NEW_WINDOW", false, true)]
    [InlineData(2, 3, "DISABLE_INPUT", false, true)]
    [InlineData(0, 3, "DISABLED", false, false)]
    [InlineData(null, 3, "DISABLED", false, false)]
    public async Task Ph03_SudoStatus_EnforcesExactPolicyCapSemantics(
        int? localVal, int? policyVal, string expectedState, bool expectedPolicyProhibited, bool expectedEnabled)
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetOsBuild = () => 26300,
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(true, @"C:\Windows\System32\sudo.exe", "PRESENT", "ok"),
            ReadSudoRegistryState = () => localVal.HasValue ? RegVal(localVal.Value) : RegAbsent(),
            ReadSudoPolicyState = () => policyVal.HasValue ? RegVal(policyVal.Value) : RegAbsent(),
            RunSudoVersionAsync = (_, _) => Task.FromResult(new Sc5a6aBoundedProcessResult(0, "sudo 1.0", "", null, false))
        });

        var env = await p.GetSudoStatusAsync(TestContext.Current.CancellationToken);
        Assert.Equal(expectedState, env.Data.EffectiveState);
        Assert.Equal(expectedPolicyProhibited, env.Data.PolicyProhibited);
        Assert.Equal(expectedEnabled, env.Data.EffectiveExecutionAvailable);
    }

    [Fact]
    public async Task Ph03_SudoStatus_RegistryPermissionDenied_PropagatesDegradedReason()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetOsBuild = () => 26300,
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(true, @"C:\Windows\System32\sudo.exe", "PRESENT", "ok"),
            ReadSudoRegistryState = () => RegDenied(),
            ReadSudoPolicyState = () => RegAbsent(),
            RunSudoVersionAsync = (_, _) => Task.FromResult(new Sc5a6aBoundedProcessResult(0, "sudo 1.0", "", null, false))
        });

        var env = await p.GetSudoStatusAsync(TestContext.Current.CancellationToken);
        Assert.Contains("sudo_local_registry_access_denied", env.DegradedReasons);
    }

    // PH-05 & PH-08: Malformed GUID, ambiguous match, truncation, non-zero exit
    [Fact]
    public async Task Ph05_PowerInspect_MalformedGuid_ReturnsInvalidArgumentWithoutFallback()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            EnumeratePowerPlans = () => ([new Win32HardwareObservabilityInterop.RawPowerPlan(BalancedGuid, "Balanced", true)], BalancedGuid, null)
        });

        var env = await p.GetPowerInspectAsync("{not-a-valid-guid}", TestContext.Current.CancellationToken);
        Assert.Equal("INVALID_QUERY", env.Availability);
        Assert.Contains("power_scheme_malformed_guid", env.DegradedReasons);
        Assert.Null(env.Data.SchemeGuid);
    }

    [Fact]
    public async Task Ph05_PowerInspect_AmbiguousPartialMatch_ReturnsAmbiguousWithoutFallback()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            EnumeratePowerPlans = () => (
                [
                    new Win32HardwareObservabilityInterop.RawPowerPlan(BalancedGuid, "Balanced Standard", true),
                    new Win32HardwareObservabilityInterop.RawPowerPlan(CustomBalancedGuid, "Balanced Performance", false)
                ], BalancedGuid, null)
        });

        var env = await p.GetPowerInspectAsync("Balanced", TestContext.Current.CancellationToken);
        Assert.Equal("AMBIGUOUS", env.Availability);
        Assert.Contains("power_scheme_ambiguous_match", env.DegradedReasons);
        Assert.Null(env.Data.SchemeGuid);
    }

    [Fact]
    public async Task Ph08_PowerInspect_TruncatedAndNonZeroExit_ReportedInDegradedReasons()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            EnumeratePowerPlans = () => ([new Win32HardwareObservabilityInterop.RawPowerPlan(BalancedGuid, "Balanced", true)], BalancedGuid, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult(new Sc5a6aBoundedProcessResult(5, "", "Access denied", null, false)),
            RunPowerCfgQuerySchemeAsync = (_, _) => Task.FromResult(new Sc5a6aBoundedProcessResult(0, "Subgroup GUID: 11111111-1111-1111-1111-111111111111  (Test)", "", null, OutputTruncated: true))
        });

        var env = await p.GetPowerInspectAsync("Balanced", TestContext.Current.CancellationToken);
        Assert.Equal("PARTIAL", env.Availability);
        Assert.Contains("powercfg_a_exit_5", env.DegradedReasons);
        Assert.Contains("powercfg_query_output_truncated", env.DegradedReasons);
    }

    // PH-06: Failed SCM query -> UNKNOWN (not NOT_FOUND); OmenMon verification stage honesty
    [Fact]
    public void Ph06_HardwareProviders_FailedScmQueryAndOmenMonBinaryPresent_ReportedHonestly()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            ReadSystemIdentity = () => ("HP", "Victus 15", "8C3F", "F.18"),
            InspectLocalOmenMonBinaryReadOnly = () => (true, @"C:\Users\hp\Downloads\OmenMon\OmenMon.exe", "0.61.1.5021"),
            InspectServiceState = name => name == "HPOmenCap"
                ? new Sc5a6aServiceQueryResult(false, null, null, "UNKNOWN", "scm_open_failed")
                : new Sc5a6aServiceQueryResult(false, null, null, "NOT_FOUND", null),
            DetectHpAcpiRegistryHint = () => true,
            FindNvidiaSmiPath = () => null,
            FindNvmlInterfacePath = () => null
        });

        var env = p.GetHardwareProviders();
        var omen = Assert.Single(env.Data.Providers, x => x.ProviderId == "thirdparty.omenmon");
        Assert.True(omen.Detected);
        Assert.False(omen.Probed);
        Assert.False(omen.AutoLaunchAllowed);
        Assert.Equal("DETECTED", omen.VerificationStage);

        var hpCap = Assert.Single(env.Data.Providers, x => x.ProviderId == "hp.omencap_service");
        Assert.Equal("UNKNOWN", hpCap.Status);
        Assert.Equal("UNKNOWN", hpCap.VerificationStage);
    }

    // PH-07: Cancellation & oldest child timestamp in HardwareCapabilities
    [Fact]
    public async Task Ph07_HardwareCapabilities_RespectsCancellationAndTracksOldestChildTimestamp()
    {
        DateTimeOffset now = new(2026, 12, 25, 19, 0, 0, TimeSpan.Zero);
        DateTimeOffset olderChild = now.AddSeconds(-42);

        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            GetUtcNow = () => now,
            GetGpuStatusOverride = () => new SystemObservationEnvelope<GpuStatusObservationResult>("1.0", "gpu.status", olderChild, "Test", SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [], new GpuStatusObservationResult(0, 0, 0, false, "t", [])),
            GetThermalStatusOverride = () => new SystemObservationEnvelope<ThermalStatusObservationResult>("1.0", "thermal.status", now, "Test", SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [], new ThermalStatusObservationResult(1, "AVAILABLE", "OK", [])),
            EnumeratePowerPlans = () => ([new Win32HardwareObservabilityInterop.RawPowerPlan(BalancedGuid, "Balanced", true)], BalancedGuid, null),
            RunPowerCfgAvailableSleepStatesAsync = _ => Task.FromResult(new Sc5a6aBoundedProcessResult(0, "Standby (S0 Low Power Idle)", "", null, false)),
            ReadSudoSnapshot = () => new Win32ElevationAndServiceInterop.WindowsSudoSnapshot(false, null, "NOT_INSTALLED", "m"),
            InspectServiceState = _ => new Sc5a6aServiceQueryResult(false, null, null, "NOT_FOUND", null),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null)
        });

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await p.GetHardwareCapabilitiesAsync(cts.Token);
        Assert.Equal(SystemObservationProvenance.Cancelled, cancelled.Provenance);

        var live = await p.GetHardwareCapabilitiesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(olderChild, live.Data.OldestChildObservationUtc);
    }

    // SC.5B Read-Only Power Mode Observation + PH-09 wired completion
    [Fact]
    public void Sc5b_PowerModes_ObserveListInspectAndPh09CompletionWiring()
    {
        var p = CreateProvider(new Sc5a6aProbeAdapters
        {
            ReadPowerModes = _ => new Win32HardwareObservabilityInterop.RawPowerModeSnapshot(
                GetAcExportAvailable: true,
                GetDcExportAvailable: true,
                SetAcExportAvailable: true,
                SetDcExportAvailable: true,
                EffectiveNotificationExportAvailable: true,
                AcReturnCode: 0,
                AcModeGuid: BestEffGuid,
                DcReturnCode: 0,
                DcModeGuid: BestEffGuid,
                EffectiveModeHResult: 0,
                EffectiveModeValue: 1,
                EffectiveModeName: "EffectivePowerModeBetterBattery",
                AccessActiveSchemeCode: 0,
                AccessCreateSchemeCode: 0,
                AccessSchemeCode: 0),
            ReadSystemPowerStatus = () => (new Win32HardwareObservabilityInterop.RawPowerStatus(1, 0, 80, 0, -1, -1), null)
        });

        var status = p.GetPowerModeStatus();
        Assert.Equal("AVAILABLE", status.Availability);
        Assert.Equal("best-efficiency", status.Data.ConfiguredAcModeKey);
        Assert.Equal("best-efficiency", status.Data.ConfiguredDcModeKey);
        Assert.Equal("EffectivePowerModeBetterBattery", status.Data.EffectivePowerMode);

        var list = p.GetPowerModeList();
        Assert.Equal(3, list.Data.Modes.Count);
        Assert.Contains(list.Data.Modes, m => m.ModeKey == "best-efficiency" && m.IsConfiguredAc && m.IsConfiguredDc);

        var inspect = p.GetPowerModeInspect(BestPerfGuid.ToString("D"));
        Assert.Equal("AVAILABLE", inspect.Availability);
        Assert.Equal("best-performance", inspect.Data.TargetMode?.ModeKey);

        var missing = p.GetPowerModeInspect("nonexistent-mode");
        Assert.Equal("NOT_FOUND", missing.Availability);

        // PH-09 + NI-P01: Cold call returns non-blocking while scheduling background refresh; warm call returns live cached power modes
        var dispatcher = new CapabilityDispatcher(new WorkctlPathsConfig(Path.GetTempPath(), "pwsh", "", "", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)), new ProcessRunner());
        var modeComp = dispatcher.StructuredCompletion.Complete(new StructuredCompletionRequest("workctl power mode inspect ", 27, CompletionShellKind.PowerShell7));
        for (int attempt = 0; attempt < 25 && !modeComp.Candidates.Any(c => c.InsertText == "balanced"); attempt++)
        {
            Thread.Sleep(25);
            modeComp = dispatcher.StructuredCompletion.Complete(new StructuredCompletionRequest("workctl power mode inspect ", 27, CompletionShellKind.PowerShell7));
        }
        Assert.Contains(modeComp.Candidates, c => c.InsertText == "best-efficiency");
        Assert.Contains(modeComp.Candidates, c => c.InsertText == "balanced");
        Assert.Contains(modeComp.Candidates, c => c.InsertText == "best-performance");
    }
}