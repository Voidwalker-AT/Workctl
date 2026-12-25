using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// 17 controlled reversible Windows power-mode mutation & rollback unit tests (SC.5B).
/// Strictly uses an in-memory controlled test provider (zero real host power-mode mutations)
/// and verifies NativeWin32PowerModeMutationProvider disables production writes by default.
/// </summary>
public sealed class Sc5bPowerModeMutationTests
{
    private static readonly Guid BestEff = Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid;
    private static readonly Guid Balanced = Win32HardwareObservabilityInterop.PowerModeBalancedGuid;
    private static readonly Guid BestPerf = Win32HardwareObservabilityInterop.PowerModeBestPerformanceGuid;

    private sealed class ControlledPowerModeProvider : IPowerModeMutationProvider
    {
        public bool IsProductionProvider => false;
        public Guid? AcMode { get; set; } = BestEff;
        public Guid? DcMode { get; set; } = BestEff;
        public bool ReadSucceeds { get; set; } = true;
        public bool ReadPermissionDenied { get; set; }
        public bool ReadPolicyRestricted { get; set; }
        public bool WriteUnknownOutcome { get; set; }
        public bool WritePermissionDenied { get; set; }
        public bool WritePolicyRestricted { get; set; }
        public bool WriteFails { get; set; }
        public bool WriteSilentlyIgnored { get; set; }
        public bool WriteCancelled { get; set; }
        public int WriteCallCount { get; private set; }
        public Action? BeforeWrite { get; set; }
        public Action? AfterWrite { get; set; }

        public Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default)
        {
            return Task.FromResult(new PowerModeProviderReadResult(
                ReadSucceeds, AcMode, DcMode,
                AcMode == BestPerf ? "EffectivePowerModeMaxPerformance" : "EffectivePowerModeBetterBattery",
                PermissionDenied: ReadPermissionDenied,
                PolicyRestricted: ReadPolicyRestricted,
                Error: ReadSucceeds ? null : "simulated_read_error"));
        }

        public Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default)
        {
            WriteCallCount++;
            BeforeWrite?.Invoke();
            if (WriteUnknownOutcome) return Task.FromResult(new PowerModeProviderWriteResult(false, UnknownOutcome: true, Error: "unknown_outcome"));
            if (WriteCancelled) return Task.FromResult(new PowerModeProviderWriteResult(false, Cancelled: true, Error: "cancelled"));
            if (WritePolicyRestricted) return Task.FromResult(new PowerModeProviderWriteResult(false, PolicyRestricted: true, Error: "policy_restricted"));
            if (WritePermissionDenied) return Task.FromResult(new PowerModeProviderWriteResult(false, PermissionDenied: true, Error: "permission_denied"));
            if (WriteFails) return Task.FromResult(new PowerModeProviderWriteResult(false, Error: "native_write_failed"));

            if (!WriteSilentlyIgnored)
            {
                if (scope is PowerSupplyScope.Ac or PowerSupplyScope.Both) AcMode = targetModeGuid;
                if (scope is PowerSupplyScope.Dc or PowerSupplyScope.Both) DcMode = targetModeGuid;
            }
            AfterWrite?.Invoke();
            return Task.FromResult(new PowerModeProviderWriteResult(true));
        }
    }

    // 1. Valid preview for AC power mode
    [Fact]
    public async Task T01_Preview_ValidAcTransition_ReturnsPreviewReadyWithRollbackSummary()
    {
        var svc = new PowerModeMutationService(new ControlledPowerModeProvider());
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        Assert.True(prev.Valid);
        Assert.Equal("PREVIEW_READY", prev.Status);
        Assert.False(prev.IsNoOp);
        Assert.True(prev.RequiresAuthorization);
        Assert.Equal(BestEff, prev.ObservedAcModeGuid);
        Assert.Contains("best-efficiency", prev.RollbackSummary);
    }

    // 2. Valid preview for DC power mode
    [Fact]
    public async Task T02_Preview_ValidDcTransition_ReturnsPreviewReady()
    {
        var svc = new PowerModeMutationService(new ControlledPowerModeProvider());
        var prev = await svc.PreviewAsync("best-performance", PowerSupplyScope.Dc, TestContext.Current.CancellationToken);
        Assert.True(prev.Valid);
        Assert.Equal("PREVIEW_READY", prev.Status);
        Assert.Equal(BestPerf, prev.TargetModeGuid);
    }

    // 3. No-op when target == current
    [Fact]
    public async Task T03_Execute_NoOpTransition_SkipsWriteAndSucceeds()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff, DcMode = BestEff };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("best-efficiency", PowerSupplyScope.Both, TestContext.Current.CancellationToken);
        Assert.True(prev.IsNoOp);
        Assert.Equal("NO_OP", prev.Status);
        var res = await svc.ExecuteAsync(prev, operatorAuthorized: false, TestContext.Current.CancellationToken);
        Assert.True(res.Succeeded);
        Assert.Equal("NO_OP", res.Status);
        Assert.Equal(0, prov.WriteCallCount);
    }

    // 4. Missing / blank target mode rejected
    [Fact]
    public async Task T04_Preview_MissingTargetMode_Rejected()
    {
        var svc = new PowerModeMutationService(new ControlledPowerModeProvider());
        var prev = await svc.PreviewAsync("   ", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        Assert.False(prev.Valid);
        Assert.Equal("ambiguous_or_missing_target_mode", prev.Status);
    }

    // 5. Unsupported / unknown target mode rejected
    [Fact]
    public async Task T05_Preview_UnsupportedTargetMode_Rejected()
    {
        var svc = new PowerModeMutationService(new ControlledPowerModeProvider());
        var prev = await svc.PreviewAsync("turbo-overclock-9000", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        Assert.False(prev.Valid);
        Assert.Equal("unsupported_target_mode", prev.Status);
    }

    // 6. Unknown original mode blocks preview (cannot guarantee rollback)
    [Fact]
    public async Task T06_Preview_UnknownOriginalMode_RefusesMutation()
    {
        var prov = new ControlledPowerModeProvider { ReadSucceeds = false, AcMode = null };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        Assert.False(prev.Valid);
        Assert.Equal("UNKNOWN_ORIGINAL_MODE", prev.Status);
    }

    // 7. Production provider defaults to disabled
    [Fact]
    public async Task T07_NativeProvider_DefaultsToProductionMutationDisabled()
    {
        var native = new NativeWin32PowerModeMutationProvider();
        Assert.False(native.ProductionMutationEnabled);
        var res = await native.SetPowerModeAsync(PowerSupplyScope.Ac, Balanced, TestContext.Current.CancellationToken);
        Assert.False(res.Success);
        Assert.Equal("production_mutation_disabled_pending_operator_qualification", res.Error);
    }

    // 8. Policy-restricted power mode rejected at preview and execute
    [Fact]
    public async Task T08_Preview_PolicyRestricted_Rejected()
    {
        var prov = new ControlledPowerModeProvider { ReadPolicyRestricted = true };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        Assert.False(prev.Valid);
        Assert.Equal("POLICY_RESTRICTED", prev.Status);
    }

    // 9. Permission denied rejected
    [Fact]
    public async Task T09_Preview_PermissionDenied_Rejected()
    {
        var prov = new ControlledPowerModeProvider { ReadPermissionDenied = true };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        Assert.False(prev.Valid);
        Assert.Equal("PERMISSION_DENIED", prev.Status);
    }

    // 10. Unauthorized execute rejected without invoking write
    [Fact]
    public async Task T10_Execute_WithoutOperatorAuthorization_RejectedWithZeroWrites()
    {
        var prov = new ControlledPowerModeProvider();
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var res = await svc.ExecuteAsync(prev, operatorAuthorized: false, TestContext.Current.CancellationToken);
        Assert.False(res.Succeeded);
        Assert.Equal("AUTHORIZATION_REQUIRED", res.Status);
        Assert.Equal(0, prov.WriteCallCount);
    }

    // 11. Precondition drift between preview and execute rejected
    [Fact]
    public async Task T11_Execute_PreconditionDriftAfterPreview_RejectedWithZeroWrites()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        prov.AcMode = BestPerf; // external change before execute
        var res = await svc.ExecuteAsync(prev, operatorAuthorized: true, TestContext.Current.CancellationToken);
        Assert.False(res.Succeeded);
        Assert.Equal("STATE_CHANGED_AFTER_PREVIEW", res.Status);
        Assert.Equal(0, prov.WriteCallCount);
    }

    // 12. Unknown native write outcome reported honestly without claiming success
    [Fact]
    public async Task T12_Execute_UnknownNativeOutcome_ReportedHonestly()
    {
        var prov = new ControlledPowerModeProvider { WriteUnknownOutcome = true };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var res = await svc.ExecuteAsync(prev, operatorAuthorized: true, TestContext.Current.CancellationToken);
        Assert.False(res.Succeeded);
        Assert.Equal("UNKNOWN_NATIVE_OUTCOME", res.Status);
    }

    // 13. Post-write verification mismatch detected when write silently ignored
    [Fact]
    public async Task T13_Execute_PostWriteVerificationMismatch_FailsVerification()
    {
        var prov = new ControlledPowerModeProvider { WriteSilentlyIgnored = true };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var res = await svc.ExecuteAsync(prev, operatorAuthorized: true, TestContext.Current.CancellationToken);
        Assert.False(res.Succeeded);
        Assert.False(res.VerificationPassed);
        Assert.Equal("VERIFICATION_FAILED", res.Status);
    }

    // 14. Successful controlled execute + exact verified rollback restoring original AC & DC modes
    [Fact]
    public async Task T14_ExecuteAndRollback_BothScope_AppliesVerifiesAndRestoresExactOriginalState()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff, DcMode = Balanced };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("best-performance", PowerSupplyScope.Both, TestContext.Current.CancellationToken);
        var applied = await svc.ExecuteAsync(prev, operatorAuthorized: true, TestContext.Current.CancellationToken);

        Assert.True(applied.Succeeded);
        Assert.True(applied.IsSimulatedControlledProvider);
        Assert.True(applied.VerificationPassed);
        Assert.Equal("VERIFIED_CONTROLLED_SIMULATION", applied.Status);
        Assert.Equal(BestPerf, prov.AcMode);
        Assert.Equal(BestPerf, prov.DcMode);

        var rb = await svc.RollbackAsync(applied, TestContext.Current.CancellationToken);
        Assert.True(rb.Succeeded);
        Assert.Equal("ROLLBACK_VERIFIED", rb.Status);
        Assert.Equal(BestEff, prov.AcMode);
        Assert.Equal(Balanced, prov.DcMode);
    }

    // 15. Concurrent external change before rollback detected and refuses to clobber
    [Fact]
    public async Task T15_Rollback_ConcurrentExternalChange_RefusesToOverwrite()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var applied = await svc.ExecuteAsync(prev, operatorAuthorized: true, TestContext.Current.CancellationToken);
        Assert.True(applied.Succeeded);

        // External operator/app changes AC mode to Best Performance
        prov.AcMode = BestPerf;
        var rb = await svc.RollbackAsync(applied, TestContext.Current.CancellationToken);
        Assert.False(rb.Succeeded);
        Assert.True(rb.ConcurrentExternalChangeDetected);
        Assert.Equal("CONCURRENT_EXTERNAL_CHANGE_DETECTED", rb.Status);
        Assert.Equal(BestPerf, prov.AcMode);
    }

    // 16. Cancelled before dispatch performs zero writes
    [Fact]
    public async Task T16_Execute_CancelledBeforeDispatch_PerformsZeroWrites()
    {
        var prov = new ControlledPowerModeProvider();
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var res = await svc.ExecuteAsync(prev, operatorAuthorized: true, cts.Token);
        Assert.False(res.Succeeded);
        Assert.Equal("CANCELLED_BEFORE_DISPATCH", res.Status);
        Assert.Equal(0, prov.WriteCallCount);
    }

    // 17. Native provider write failure during rollback reported cleanly
    [Fact]
    public async Task T17_Rollback_NativeWriteFailure_ReportsRollbackFailed()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var applied = await svc.ExecuteAsync(prev, operatorAuthorized: true, TestContext.Current.CancellationToken);
        Assert.True(applied.Succeeded);

        prov.WriteFails = true;
        var rb = await svc.RollbackAsync(applied, TestContext.Current.CancellationToken);
        Assert.False(rb.Succeeded);
        Assert.Equal("ROLLBACK_FAILED", rb.Status);
    }
}