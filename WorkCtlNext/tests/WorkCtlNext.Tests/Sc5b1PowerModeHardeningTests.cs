using WorkCtlNext.Providers;
using Xunit;
using static WorkCtlNext.Tests.Sc5bPowerModeMutationTests;

namespace WorkCtlNext.Tests;

/// <summary>
/// Discriminating SC.5B.1 hardening tests closing external audit findings PM-01 through PM-06.
/// Strictly uses ControlledPowerModeProvider (zero real host power-mode mutations).
/// </summary>
public sealed class Sc5b1PowerModeHardeningTests
{
    private static readonly Guid BestEff = Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid;
    private static readonly Guid Balanced = Win32HardwareObservabilityInterop.PowerModeBalancedGuid;
    private static readonly Guid BestPerf = Win32HardwareObservabilityInterop.PowerModeBestPerformanceGuid;
    private static readonly Guid UnknownCustomGuid = new("11111111-2222-3333-4444-555555555555");

    // PM-01: recheck.Success == false even when cached/partial GUIDs match -> zero writes
    [Fact]
    public async Task PM01_RecheckReadFailsWithMatchingGuids_RefusesDispatchWithZeroWrites()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff, DcMode = BestEff };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var ticket = svc.AuthorizePreview(prev, "op-pm01-1");
        prov.ReadSucceeds = false; // Read fails while AcMode still equals BestEff

        var res = await svc.ExecuteAsync(prev, ticket, TestContext.Current.CancellationToken);
        Assert.False(res.Succeeded);
        Assert.Equal("REVALIDATION_FAILED", res.Status);
        Assert.Equal(PowerModeOutcomeKind.NotDispatched, res.OutcomeKind);
        Assert.Equal(0, prov.WriteCallCount);
    }

    // PM-01: NO_OP preview with state drift before execute is NOT blindly accepted
    [Fact]
    public async Task PM01_NoOpPreviewWithDriftBeforeExecute_RefusesAsStateChanged()
    {
        var prov = new ControlledPowerModeProvider { AcMode = Balanced };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        Assert.True(prev.IsNoOp);

        prov.AcMode = BestEff; // External drift after NO_OP preview
        var res = await svc.ExecuteAsync(prev, authorization: null, TestContext.Current.CancellationToken);
        Assert.False(res.Succeeded);
        Assert.Equal("STATE_CHANGED_AFTER_PREVIEW", res.Status);
        Assert.Equal(0, prov.WriteCallCount);
    }

    // PM-02: Both-scope AC succeeds, DC fails -> PARTIALLY_APPLIED with per-scope results
    [Fact]
    public async Task PM02_BothScope_AcSucceedsDcFails_ReportsPartiallyAppliedWithPerScopeReceipts()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff, DcMode = BestEff, WriteFailsOnDcOnly = true };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("best-performance", PowerSupplyScope.Both, TestContext.Current.CancellationToken);
        var res = await svc.ExecuteAsync(prev, svc.AuthorizePreview(prev, "op-pm02-1"), TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal("PARTIALLY_APPLIED", res.Status);
        Assert.Equal(PowerModeOutcomeKind.PartiallyApplied, res.OutcomeKind);
        Assert.NotNull(res.AcWriteResult);
        Assert.NotNull(res.DcWriteResult);
        Assert.True(res.AcWriteResult!.Attempted);
        Assert.True(res.AcWriteResult.Succeeded);
        Assert.True(res.DcWriteResult!.Attempted);
        Assert.False(res.DcWriteResult.Succeeded);
        Assert.Equal(BestPerf, prov.AcMode);
        Assert.Equal(BestEff, prov.DcMode);
    }

    // PM-02: Both-scope AC fails -> stops before DC dispatch (zero DC write)
    [Fact]
    public async Task PM02_BothScope_AcFails_StopsBeforeDcWrite()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff, DcMode = BestEff, WriteFailsOnAcOnly = true };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("best-performance", PowerSupplyScope.Both, TestContext.Current.CancellationToken);
        var res = await svc.ExecuteAsync(prev, svc.AuthorizePreview(prev, "op-pm02-2"), TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(1, prov.WriteCallCount);
        Assert.Equal(PowerModeOutcomeKind.NotAppliedVerified, res.OutcomeKind);
        Assert.Equal(BestEff, prov.AcMode);
        Assert.Equal(BestEff, prov.DcMode);
    }

    // PM-02: Both-scope cancelled between AC write and DC write -> PARTIALLY_APPLIED (never pretends NOT_DISPATCHED)
    [Fact]
    public async Task PM02_BothScope_CancelledBetweenAcAndDc_ReportsPartiallyApplied()
    {
        using var cts = new CancellationTokenSource();
        var prov = new ControlledPowerModeProvider { AcMode = BestEff, DcMode = BestEff };
        prov.AfterWrite = (scope, _) => { if (scope == PowerSupplyScope.Ac) cts.Cancel(); };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("best-performance", PowerSupplyScope.Both, TestContext.Current.CancellationToken);
        var res = await svc.ExecuteAsync(prev, svc.AuthorizePreview(prev, "op-pm02-3"), cts.Token);

        Assert.False(res.Succeeded);
        Assert.Equal(PowerModeOutcomeKind.PartiallyApplied, res.OutcomeKind);
        Assert.Equal(1, prov.WriteCallCount);
        Assert.Equal(BestPerf, prov.AcMode);
        Assert.Equal(BestEff, prov.DcMode);
    }

    // PM-02: Native provider refuses Both-scope production mutation by default even if single-scope enabled
    [Fact]
    public async Task PM02_NativeProvider_RefusesBothScopeProductionByDefault()
    {
        var native = new NativeWin32PowerModeMutationProvider(productionMutationEnabled: true, allowBothScopeProductionMutation: false);
        var res = await native.SetPowerModeAsync(PowerSupplyScope.Both, Balanced, TestContext.Current.CancellationToken);
        Assert.False(res.Success);
        Assert.Equal("both_scope_production_mutation_not_qualified_select_single_ac_or_dc", res.Error);
    }

    // PM-03: External app changes mode to another value before rollback -> refuses to overwrite
    [Fact]
    public async Task PM03_Rollback_ExternalChangeBeforeRollback_RefusesToOverwrite()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("best-performance", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var applied = await svc.ExecuteAsync(prev, svc.AuthorizePreview(prev, "op-pm03-1"), TestContext.Current.CancellationToken);
        Assert.True(applied.Succeeded);

        prov.AcMode = Balanced; // External app changed AC to balanced
        var rb = await svc.RollbackAsync(applied, svc.AuthorizeRollback(applied, "op-pm03-rb"), TestContext.Current.CancellationToken);
        Assert.False(rb.Succeeded);
        Assert.True(rb.ConcurrentExternalChangeDetected);
        Assert.Equal(PowerModeOutcomeKind.ExternalChangeDetected, rb.OutcomeKind);
        Assert.Equal(Balanced, prov.AcMode);
    }

    // PM-04: Forged / tampered / expired / mismatched / replayed authorization tickets rejected with 0 writes
    [Fact]
    public async Task PM04_AuthorizationBinding_RejectsTamperedExpiredMismatchedAndReplayedTickets()
    {
        DateTimeOffset clock = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var prov = new ControlledPowerModeProvider { AcMode = BestEff };
        var svc = new PowerModeMutationService(prov, () => clock);

        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var validTicket = svc.AuthorizePreview(prev, "op-pm04-valid");

        // 1. Tampered digest
        var tampered = validTicket with { TicketDigest = "00000000000000000000000000000000" };
        var rTampered = await svc.ExecuteAsync(prev, tampered, TestContext.Current.CancellationToken);
        Assert.False(rTampered.Succeeded);
        Assert.Equal("AUTHORIZATION_BINDING_MISMATCH", rTampered.Status);

        // 2. Expired ticket
        clock = clock.AddMinutes(10);
        var rExpired = await svc.ExecuteAsync(prev, validTicket, TestContext.Current.CancellationToken);
        Assert.False(rExpired.Succeeded);
        Assert.Equal("PREVIEW_EXPIRED", rExpired.Status);

        // 3. Valid execute then replay rejected
        var prev2 = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var ticket2 = svc.AuthorizePreview(prev2, "op-pm04-replay");
        var rOk = await svc.ExecuteAsync(prev2, ticket2, TestContext.Current.CancellationToken);
        Assert.True(rOk.Succeeded);

        var rReplay = await svc.ExecuteAsync(prev2, ticket2, TestContext.Current.CancellationToken);
        Assert.False(rReplay.Succeeded);
        Assert.Equal("OPERATION_REPLAY_REJECTED", rReplay.Status);

        // 4. Rollback without authorization rejected
        var rbNoAuth = await svc.RollbackAsync(rOk, rollbackAuthorization: null, TestContext.Current.CancellationToken);
        Assert.False(rbNoAuth.Succeeded);
        Assert.Equal("ROLLBACK_AUTHORIZATION_REQUIRED", rbNoAuth.Status);
    }

    // PM-05: Unknown/unsupported original GUID blocks preview (not guaranteed restorable)
    [Fact]
    public async Task PM05_Preview_UnsupportedOriginalGuid_BlockedAsUnrestorable()
    {
        var prov = new ControlledPowerModeProvider { AcMode = UnknownCustomGuid };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        Assert.False(prev.Valid);
        Assert.Equal("UNSUPPORTED_ORIGINAL_MODE", prev.Status);
    }

    // PM-06: Provider throws AFTER applying write -> reconciles state honestly as UNKNOWN_OUTCOME_OBSERVED_TARGET
    [Fact]
    public async Task PM06_ProviderThrowsAfterApplyingWrite_ReconcilesHonestlyWithoutClaimingNotDispatched()
    {
        var prov = new ControlledPowerModeProvider
        {
            AcMode = BestEff,
            WriteThrows = true,
            WriteAppliesBeforeThrowing = true
        };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var res = await svc.ExecuteAsync(prev, svc.AuthorizePreview(prev, "op-pm06-1"), TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(PowerModeOutcomeKind.UnknownOutcome, res.OutcomeKind);
        Assert.Equal(Balanced, res.VerifiedAcModeGuid);
        Assert.NotNull(res.AcWriteResult);
        Assert.True(res.AcWriteResult!.Attempted);
    }

    // PM-06: Provider throws and reconciliation read also fails -> UNKNOWN_OUTCOME with null verified state
    [Fact]
    public async Task PM06_ProviderThrowsAndReconciliationReadFails_ReportsUnknownOutcome()
    {
        var prov = new ControlledPowerModeProvider { AcMode = BestEff, WriteThrows = true };
        prov.BeforeWrite = (_, _) => { prov.ReadSucceeds = false; };
        var svc = new PowerModeMutationService(prov);
        var prev = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var res = await svc.ExecuteAsync(prev, svc.AuthorizePreview(prev, "op-pm06-2"), TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(PowerModeOutcomeKind.UnknownOutcome, res.OutcomeKind);
        Assert.False(res.VerificationPassed);
    }
}