using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Controlled reversible Windows power-mode mutation & rollback unit tests (SC.5B + SC.5B.1 PM-01..PM-06).
/// Strictly uses an in-memory controlled test provider (zero real host power-mode mutations)
/// and verifies NativeWin32PowerModeMutationProvider disables production writes by default.
/// </summary>
public sealed class Sc5bPowerModeMutationTests
{
    private static readonly Guid BestEff = Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid;
    private static readonly Guid Balanced = Win32HardwareObservabilityInterop.PowerModeBalancedGuid;
    private static readonly Guid BestPerf = Win32HardwareObservabilityInterop.PowerModeBestPerformanceGuid;

    internal sealed class ControlledPowerModeProvider : IPowerModeMutationProvider
    {
        public bool IsProductionProvider => false;
        public string ProviderIdentity => "controlled.test.power_mode";
        public Guid? AcMode { get; set; } = BestEff;
        public Guid? DcMode { get; set; } = BestEff;
        public bool ReadSucceeds { get; set; } = true;
        public bool ReadPermissionDenied { get; set; }
        public bool ReadPolicyRestricted { get; set; }
        public bool WriteUnknownOutcome { get; set; }
        public bool WritePermissionDenied { get; set; }
        public bool WritePolicyRestricted { get; set; }
        public bool WriteFails { get; set; }
        public bool WriteFailsOnAcOnly { get; set; }
        public bool WriteFailsOnDcOnly { get; set; }
        public bool WriteSilentlyIgnored { get; set; }
        public bool WriteCancelled { get; set; }
        public bool WriteThrows { get; set; }
        public bool WriteAppliesBeforeThrowing { get; set; }
        public int WriteCallCount { get; private set; }
        public int ReadCallCount { get; private set; }
        public Action<int>? OnRead { get; set; }
        public Action<PowerSupplyScope, int>? BeforeWrite { get; set; }
        public Action<PowerSupplyScope, int>? AfterWrite { get; set; }

        public Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default)
        {
            ReadCallCount++;
            OnRead?.Invoke(ReadCallCount);
            if (ct.IsCancellationRequested)
                return Task.FromResult(new PowerModeProviderReadResult(false, null, null, null, Error: "cancelled"));
            return Task.FromResult(new PowerModeProviderReadResult(
                ReadSucceeds, AcMode, DcMode,
                AcMode == BestPerf ? "EffectivePowerModeMaxPerformance" : "EffectivePowerModeBetterBattery",
                PermissionDenied: ReadPermissionDenied,
                PolicyRestricted: ReadPolicyRestricted,
                Error: ReadSucceeds ? null : "simulated_read_error"));
        }

        private PowerModeScopeWriteResult WriteSingleScope(PowerSupplyScope single, Guid targetModeGuid, CancellationToken ct)
        {
            WriteCallCount++;
            BeforeWrite?.Invoke(single, WriteCallCount);
            if (WriteThrows)
            {
                if (WriteAppliesBeforeThrowing)
                {
                    if (single == PowerSupplyScope.Ac) AcMode = targetModeGuid;
                    if (single == PowerSupplyScope.Dc) DcMode = targetModeGuid;
                }
                throw new InvalidOperationException("simulated_provider_exception");
            }
            if (WriteUnknownOutcome) return new PowerModeScopeWriteResult(single, Attempted: true, Succeeded: false, UnknownOutcome: true, Error: "unknown_outcome");
            if (WriteCancelled || ct.IsCancellationRequested) return new PowerModeScopeWriteResult(single, Attempted: false, Succeeded: false, Cancelled: true, Error: "cancelled");
            if (WritePolicyRestricted) return new PowerModeScopeWriteResult(single, Attempted: true, Succeeded: false, PolicyRestricted: true, Error: "policy_restricted");
            if (WritePermissionDenied) return new PowerModeScopeWriteResult(single, Attempted: true, Succeeded: false, PermissionDenied: true, Error: "permission_denied");
            if (WriteFails || (WriteFailsOnAcOnly && single == PowerSupplyScope.Ac) || (WriteFailsOnDcOnly && single == PowerSupplyScope.Dc))
                return new PowerModeScopeWriteResult(single, Attempted: true, Succeeded: false, Error: "native_write_failed");

            if (!WriteSilentlyIgnored)
            {
                if (single == PowerSupplyScope.Ac) AcMode = targetModeGuid;
                if (single == PowerSupplyScope.Dc) DcMode = targetModeGuid;
            }
            AfterWrite?.Invoke(single, WriteCallCount);
            return new PowerModeScopeWriteResult(single, Attempted: true, Succeeded: true);
        }

        public Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default)
        {
            if (scope == PowerSupplyScope.Both)
            {
                var ac = WriteSingleScope(PowerSupplyScope.Ac, targetModeGuid, ct);
                if (!ac.Succeeded)
                    return Task.FromResult(new PowerModeProviderWriteResult(false, UnknownOutcome: ac.UnknownOutcome, PermissionDenied: ac.PermissionDenied, PolicyRestricted: ac.PolicyRestricted, Cancelled: ac.Cancelled, Error: ac.Error, PartiallyApplied: false, AcResult: ac, DcResult: null));
                if (ct.IsCancellationRequested)
                    return Task.FromResult(new PowerModeProviderWriteResult(false, Cancelled: true, Error: "cancelled_between_ac_and_dc", AcResult: ac, DcResult: new PowerModeScopeWriteResult(PowerSupplyScope.Dc, Attempted: false, Succeeded: false, Cancelled: true, Error: "cancelled_before_dc"), PartiallyApplied: true));
                var dc = WriteSingleScope(PowerSupplyScope.Dc, targetModeGuid, ct);
                bool partial = ac.Succeeded && !dc.Succeeded;
                return Task.FromResult(new PowerModeProviderWriteResult(dc.Succeeded, UnknownOutcome: dc.UnknownOutcome, PermissionDenied: dc.PermissionDenied, PolicyRestricted: dc.PolicyRestricted, Cancelled: dc.Cancelled, Error: dc.Error, PartiallyApplied: partial, AcResult: ac, DcResult: dc));
            }
            var singleRes = WriteSingleScope(scope, targetModeGuid, ct);
            return Task.FromResult(new PowerModeProviderWriteResult(
                singleRes.Succeeded, UnknownOutcome: singleRes.UnknownOutcome, PermissionDenied: singleRes.PermissionDenied, PolicyRestricted: singleRes.PolicyRestricted, Cancelled: singleRes.Cancelled, Error: singleRes.Error,
                AcResult: scope == PowerSupplyScope.Ac ? singleRes : null,
                DcResult: scope == PowerSupplyScope.Dc ? singleRes : null,
                PartiallyApplied: false));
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
        Assert.False(string.IsNullOrWhiteSpace(prev.BindingDigest));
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
        var res = await svc.ExecuteAsync(prev, authorization: null, TestContext.Current.CancellationToken);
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

    // 7. Production provider defaults to disabled (and Both-scope production mutation defaults to disabled)
    [Fact]
    public async Task T07_NativeProvider_DefaultsToProductionMutationDisabled()
    {
        var native = new NativeWin32PowerModeMutationProvider();
        Assert.False(native.ProductionMutationEnabled);
        Assert.False(native.AllowBothScopeProductionMutation);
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
        var res = await svc.ExecuteAsync(prev, authorization: null, TestContext.Current.CancellationToken);
        Assert.False(res.Succeeded);
        Assert.Equal("AUTHORIZATION_REQUIRED", res.Status);
        Assert.Equal(PowerModeOutcomeKind.NotDispatched, res.OutcomeKind);
        Assert.Equal(0, prov.WriteCallCount);
    }

    // 11. Precondition drift between preview and execute rejected
    [Fact]
    public async Task T11_Execute_PreconditionDriftAfterPreview_RejectedWithZeroWrites()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var ticket = svc.AuthorizePreview(prev, "op-ref-11");
        prov.AcMode = BestPerf;
        var res = await svc.ExecuteAsync(prev, ticket, TestContext.Current.CancellationToken);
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
        var ticket = svc.AuthorizePreview(prev, "op-ref-12");
        var res = await svc.ExecuteAsync(prev, ticket, TestContext.Current.CancellationToken);
        Assert.False(res.Succeeded);
        Assert.Equal("UNKNOWN_NATIVE_OUTCOME", res.Status);
        Assert.Equal(PowerModeOutcomeKind.NotAppliedVerified, res.OutcomeKind);
    }

    // 13. Post-write verification mismatch detected when write silently ignored
    [Fact]
    public async Task T13_Execute_PostWriteVerificationMismatch_FailsVerification()
    {
        var prov = new ControlledPowerModeProvider { WriteSilentlyIgnored = true };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var ticket = svc.AuthorizePreview(prev, "op-ref-13");
        var res = await svc.ExecuteAsync(prev, ticket, TestContext.Current.CancellationToken);
        Assert.False(res.Succeeded);
        Assert.False(res.VerificationPassed);
        Assert.Equal("NOT_APPLIED_VERIFIED", res.Status);
        Assert.Equal(PowerModeOutcomeKind.NotAppliedVerified, res.OutcomeKind);
    }

    // 14. Successful controlled execute + exact verified rollback restoring original AC & DC modes
    [Fact]
    public async Task T14_ExecuteAndRollback_BothScope_AppliesVerifiesAndRestoresExactOriginalState()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff, DcMode = Balanced };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("best-performance", PowerSupplyScope.Both, TestContext.Current.CancellationToken);
        var ticket = svc.AuthorizePreview(prev, "op-ref-14");
        var applied = await svc.ExecuteAsync(prev, ticket, TestContext.Current.CancellationToken);

        Assert.True(applied.Succeeded);
        Assert.True(applied.IsSimulatedControlledProvider);
        Assert.True(applied.VerificationPassed);
        Assert.Equal("VERIFIED_CONTROLLED_SIMULATION", applied.Status);
        Assert.Equal(PowerModeOutcomeKind.AppliedVerified, applied.OutcomeKind);
        Assert.Equal(BestPerf, prov.AcMode);
        Assert.Equal(BestPerf, prov.DcMode);

        var rbAuth = svc.AuthorizeRollback(applied, "op-rb-14");
        var rb = await svc.RollbackAsync(applied, rbAuth, TestContext.Current.CancellationToken);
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
        var applied = await svc.ExecuteAsync(prev, svc.AuthorizePreview(prev, "op-ref-15"), TestContext.Current.CancellationToken);
        Assert.True(applied.Succeeded);

        prov.AcMode = BestPerf;
        var rb = await svc.RollbackAsync(applied, svc.AuthorizeRollback(applied, "op-rb-15"), TestContext.Current.CancellationToken);
        Assert.False(rb.Succeeded);
        Assert.True(rb.ConcurrentExternalChangeDetected);
        Assert.Equal("CONCURRENT_EXTERNAL_CHANGE_DETECTED", rb.Status);
        Assert.Equal(PowerModeOutcomeKind.ExternalChangeDetected, rb.OutcomeKind);
        Assert.Equal(BestPerf, prov.AcMode);
    }

    // 16. Cancelled before dispatch performs zero writes
    [Fact]
    public async Task T16_Execute_CancelledBeforeDispatch_PerformsZeroWrites()
    {
        var prov = new ControlledPowerModeProvider();
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var ticket = svc.AuthorizePreview(prev, "op-ref-16");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var res = await svc.ExecuteAsync(prev, ticket, cts.Token);
        Assert.False(res.Succeeded);
        Assert.Equal("CANCELLED_BEFORE_DISPATCH", res.Status);
        Assert.Equal(PowerModeOutcomeKind.NotDispatched, res.OutcomeKind);
        Assert.Equal(0, prov.WriteCallCount);
    }

    // 17. Native provider write failure during rollback reported cleanly
    [Fact]
    public async Task T17_Rollback_NativeWriteFailure_ReportsRollbackFailed()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var applied = await svc.ExecuteAsync(prev, svc.AuthorizePreview(prev, "op-ref-17"), TestContext.Current.CancellationToken);
        Assert.True(applied.Succeeded);

        prov.WriteFails = true;
        var rb = await svc.RollbackAsync(applied, svc.AuthorizeRollback(applied, "op-rb-17"), TestContext.Current.CancellationToken);
        Assert.False(rb.Succeeded);
        Assert.Equal("ROLLBACK_FAILED", rb.Status);
    }
}