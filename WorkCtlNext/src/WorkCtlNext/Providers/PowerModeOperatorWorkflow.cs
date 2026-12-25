namespace WorkCtlNext.Providers;

/// <summary>
/// SC.5B.2 interactive confirmation contract for executable power-mode operator workflows.
/// Never accepts piped text, environment variables, AI output, or a generic --yes flag for live mutation.
/// </summary>
public interface IPowerModeInteractionHost
{
    bool IsInteractiveSession { get; }
    Task<string?> PromptLineAsync(string promptMessage, CancellationToken ct = default);
}

public sealed class ConsolePowerModeInteractionHost : IPowerModeInteractionHost
{
    public bool IsInteractiveSession => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    public Task<string?> PromptLineAsync(string promptMessage, CancellationToken ct = default)
    {
        if (!IsInteractiveSession || ct.IsCancellationRequested)
            return Task.FromResult<string?>(null);
        Console.Error.Write(promptMessage);
        return Task.FromResult(Console.ReadLine());
    }
}

public sealed class ControlledRehearsalPowerModeProvider : IPowerModeMutationProvider
{
    private Guid _acMode;
    private Guid _dcMode;
    private string _effectiveMode;

    public ControlledRehearsalPowerModeProvider(Guid? initialAc = null, Guid? initialDc = null)
    {
        _acMode = initialAc ?? Win32HardwareObservabilityInterop.PowerModeBalancedGuid;
        _dcMode = initialDc ?? Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid;
        _effectiveMode = MapModeName(_acMode);
    }

    public bool IsProductionProvider => false;
    public string ProviderIdentity => "controlled.rehearsal.power_mode";
    public int WriteCallCount { get; private set; }

    public bool IsSupportedRestorableMode(Guid? guid) =>
        Win32HardwareObservabilityInterop.IsSupportedRestorableModeGuid(guid);

    public Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new PowerModeProviderReadResult(
            true, _acMode, _dcMode, _effectiveMode));
    }

    public Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        WriteCallCount++;
        PowerModeScopeWriteResult? acRes = null;
        PowerModeScopeWriteResult? dcRes = null;
        if (scope is PowerSupplyScope.Ac or PowerSupplyScope.Both)
        {
            _acMode = targetModeGuid;
            _effectiveMode = MapModeName(targetModeGuid);
            acRes = new PowerModeScopeWriteResult(PowerSupplyScope.Ac, true, true, 0);
        }
        if (scope is PowerSupplyScope.Dc or PowerSupplyScope.Both)
        {
            _dcMode = targetModeGuid;
            dcRes = new PowerModeScopeWriteResult(PowerSupplyScope.Dc, true, true, 0);
        }
        return Task.FromResult(new PowerModeProviderWriteResult(true, AcResult: acRes, DcResult: dcRes));
    }

    private static string MapModeName(Guid g) =>
        Win32HardwareObservabilityInterop.MapPowerModeGuidToDisplayName(g);
}

public sealed record PowerModeOperatorSummary(
    string? OriginalAcModeKey,
    string? OriginalDcModeKey,
    string RequestedTarget,
    string RequestedScope,
    string SupplyStateSummary,
    string ProviderIdentity,
    string PermissionRestrictions,
    string ExpectedOperation,
    string RestorationPlan,
    string ResidualRaceLimitations);

public sealed record PowerModePreviewCommandResult(
    bool Succeeded,
    string Status,
    string ProvenanceTag,
    PowerModeMutationPreview Preview,
    PowerModeOperatorSummary OperatorSummary);

public sealed record PowerModeQualificationSessionResult(
    bool Succeeded,
    string Status,
    string ProvenanceTag,
    string SessionMode,
    bool ProductionMutationEnabled,
    bool AllowBothScopeProductionMutation,
    PowerModeMutationPreview Preview,
    PowerModeOperatorSummary OperatorSummary,
    PowerModeMutationOutcome? ApplyOutcome = null,
    PowerModeRollbackOutcome? RollbackOutcome = null,
    string? RecoveryInstructions = null,
    string? Error = null);

public static class PowerModeOperatorWorkflow
{
    public static PowerSupplyScope ParseScope(string? scopeArg) =>
        (scopeArg ?? "ac").Trim().ToLowerInvariant() switch
        {
            "dc" or "--dc" => PowerSupplyScope.Dc,
            "both" or "--both" => PowerSupplyScope.Both,
            _ => PowerSupplyScope.Ac
        };

    public static PowerModeOperatorSummary BuildSummary(
        PowerModeMutationPreview preview,
        string supplyStateSummary,
        bool productionMutationEnabled,
        bool allowBothScope)
    {
        string origAc = Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(preview.ObservedAcModeGuid) ?? "unknown";
        string origDc = Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(preview.ObservedDcModeGuid) ?? "unknown";
        string targetKey = preview.TargetMode?.ToString() ?? "unknown";
        string perm = productionMutationEnabled
            ? (allowBothScope ? "Production single-scope and Both-scope enabled for this session." : "Production AC-only session gate enabled; Both-scope remains disabled.")
            : "Shipped defaults active (productionMutationEnabled=false, allowBothScopeProductionMutation=false); live native writes blocked.";
        string expectedOp = preview.IsNoOp
            ? $"No-op: current {preview.Scope} mode already matches {targetKey} (0 native writes)."
            : $"Set {preview.Scope} configured power mode from {(preview.Scope == PowerSupplyScope.Dc ? origDc : origAc)} to {targetKey}, independently re-read configured and effective state, then offer explicit restoration.";
        string restorePlan = preview.IsNoOp
            ? "No restoration needed (no-op)."
            : $"Restore {preview.Scope} configured power mode back to {(preview.Scope == PowerSupplyScope.Dc ? origDc : origAc)} within the same process session after explicit operator confirmation; never overwrite external changes.";
        return new PowerModeOperatorSummary(
            origAc, origDc, targetKey, preview.Scope.ToString(), supplyStateSummary,
            preview.ProviderIdentity, perm, expectedOp, restorePlan, "OS effective power mode may differ from requested overlay due to battery saver, thermal policy, or OEM overrides.");
    }

    public static async Task<PowerModePreviewCommandResult> RunPreviewAsync(
        PowerModeMutationService service,
        string? targetMode,
        PowerSupplyScope scope,
        string supplyStateSummary,
        bool productionMutationEnabled,
        bool allowBothScope,
        CancellationToken ct = default)
    {
        PowerModeMutationPreview preview = await service.PreviewAsync(targetMode, scope, ct).ConfigureAwait(false);
        PowerModeOperatorSummary summary = BuildSummary(preview, supplyStateSummary, productionMutationEnabled, allowBothScope);
        string prov = string.Equals(preview.ProviderIdentity, "win32.powrprof", StringComparison.Ordinal)
            ? "READ_ONLY_LIVE_PREVIEW"
            : "CONTROLLED_PREVIEW";
        return new PowerModePreviewCommandResult(preview.Valid, preview.Status, prov, preview, summary);
    }

    public static async Task<PowerModeQualificationSessionResult> RunQualifySessionAsync(
        PowerModeMutationService service,
        IPowerModeInteractionHost interactionHost,
        string? targetMode,
        PowerSupplyScope scope,
        string supplyStateSummary,
        bool isProductionProvider,
        bool productionMutationEnabled,
        bool allowBothScopeProductionMutation,
        bool silentYesFlagPassed,
        CancellationToken ct = default)
    {
        PowerModeMutationPreview preview = await service.PreviewAsync(targetMode, scope, ct).ConfigureAwait(false);
        PowerModeOperatorSummary summary = BuildSummary(preview, supplyStateSummary, productionMutationEnabled, allowBothScopeProductionMutation);
        string sessionMode = isProductionProvider
            ? (productionMutationEnabled ? "LIVE_OPERATOR_SESSION" : "LIVE_GATED_BLOCKED")
            : "CONTROLLED_REHEARSAL";

        if (silentYesFlagPassed)
        {
            return new PowerModeQualificationSessionResult(
                false, "SILENT_AUTO_APPROVAL_FORBIDDEN", "AUTHORIZATION_POLICY_BLOCKED", sessionMode,
                productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: "Silent auto-approval flags (--yes / -y) are forbidden for power-mode qualification; explicit interactive confirmation is required.");
        }

        if (!preview.Valid)
        {
            return new PowerModeQualificationSessionResult(
                false, preview.Status, isProductionProvider ? "LIVE_POWER_MUTATION_PENDING_OPERATOR" : "CONTROLLED_QUALIFICATION_FAILED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: preview.Error ?? "preview_invalid");
        }

        if (isProductionProvider && !productionMutationEnabled)
        {
            return new PowerModeQualificationSessionResult(
                false, "PRODUCTION_MUTATION_DISABLED_BY_DEFAULT", "LIVE_POWER_MUTATION_PENDING_OPERATOR",
                sessionMode, false, allowBothScopeProductionMutation, preview, summary,
                Error: "Production power-mode mutation is disabled by default (productionMutationEnabled=false). Use --rehearsal for controlled simulation or activate the explicit operator live gate during a separately approved live session.");
        }

        if (isProductionProvider && scope != PowerSupplyScope.Ac)
        {
            return new PowerModeQualificationSessionResult(
                false, "LIVE_QUALIFICATION_AC_SCOPE_ONLY", "LIVE_POWER_MUTATION_PENDING_OPERATOR",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: "First live operator power-mode qualification is restricted to AC scope only.");
        }

        if (!interactionHost.IsInteractiveSession)
        {
            return new PowerModeQualificationSessionResult(
                false, "NON_INTERACTIVE_CONFIRMATION_REJECTED",
                isProductionProvider ? "LIVE_POWER_MUTATION_PENDING_OPERATOR" : "CONTROLLED_QUALIFICATION_BLOCKED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: "Interactive terminal confirmation is required; piped stdin or non-interactive execution is rejected.");
        }

        string expectedApplyToken = $"APPLY {summary.RequestedTarget} {summary.RequestedScope}";
        string? applyInput = await interactionHost.PromptLineAsync(
            $"Confirm power mode change ({summary.ExpectedOperation}). Type '{expectedApplyToken}' to proceed: ", ct).ConfigureAwait(false);
        if (!string.Equals(applyInput?.Trim(), expectedApplyToken, StringComparison.Ordinal))
        {
            return new PowerModeQualificationSessionResult(
                false, "OPERATOR_DECLINED_APPLY",
                isProductionProvider ? "LIVE_POWER_MUTATION_PENDING_OPERATOR" : "CONTROLLED_QUALIFICATION_DECLINED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: "Operator did not confirm exact apply token; 0 writes dispatched.");
        }

        PowerModeAuthorizationTicket ticket = service.AuthorizePreview(preview, $"interactive:{expectedApplyToken}");
        PowerModeMutationOutcome applyOutcome = await service.ExecuteAsync(preview, ticket, ct).ConfigureAwait(false);

        if (!applyOutcome.Succeeded)
        {
            string recovery = $"Apply did not complete cleanly (status={applyOutcome.Status}, outcomeKind={applyOutcome.OutcomeKind}, observedAc={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedAcModeGuid) ?? "unknown"}, observedDc={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedDcModeGuid) ?? "unknown"}). Run 'workctl power mode --json' to verify current Windows power mode before taking manual recovery action.";
            return new PowerModeQualificationSessionResult(
                false, applyOutcome.Status,
                isProductionProvider ? "LIVE_MUTATION_UNCERTAIN_OR_FAILED" : "CONTROLLED_QUALIFICATION_FAILED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: applyOutcome, RecoveryInstructions: recovery, Error: applyOutcome.Error);
        }

        if (!applyOutcome.RollbackAvailable || !applyOutcome.OwnershipVerified)
        {
            return new PowerModeQualificationSessionResult(
                true, applyOutcome.Status,
                isProductionProvider ? "LIVE_MUTATION_VERIFIED_NO_ROLLBACK_NEEDED" : "CONTROLLED_QUALIFICATION_VERIFIED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: applyOutcome);
        }

        string origKey = scope == PowerSupplyScope.Dc ? (summary.OriginalDcModeKey ?? "original") : (summary.OriginalAcModeKey ?? "original");
        string expectedRestoreToken = $"RESTORE {origKey}";
        string? restoreInput = await interactionHost.PromptLineAsync(
            $"Applied and verified (configuredAc={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedAcModeGuid) ?? "unknown"}, effective={applyOutcome.VerifiedEffectiveMode ?? "unknown"}). Type '{expectedRestoreToken}' to restore original state: ", ct).ConfigureAwait(false);
        if (!string.Equals(restoreInput?.Trim(), expectedRestoreToken, StringComparison.Ordinal))
        {
            string recovery = $"Operator declined automatic restoration. Current observed AC mode is {Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedAcModeGuid) ?? "unknown"}; original was {origKey}. Restore manually via Windows Settings -> System -> Power & battery or a new WorkCtl session.";
            return new PowerModeQualificationSessionResult(
                false, "OPERATOR_DECLINED_RESTORE",
                isProductionProvider ? "LIVE_MUTATION_APPLIED_RESTORE_DECLINED" : "CONTROLLED_QUALIFICATION_RESTORE_DECLINED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: applyOutcome, RecoveryInstructions: recovery, Error: "Operator declined restoration confirmation.");
        }

        PowerModeRollbackAuthorization rbAuth = service.AuthorizeRollback(applyOutcome, $"interactive:{expectedRestoreToken}");
        PowerModeRollbackOutcome rbOutcome = await service.RollbackAsync(applyOutcome, rbAuth, ct).ConfigureAwait(false);
        string? rbRecovery = rbOutcome.Succeeded
            ? null
            : $"Restoration did not verify cleanly (status={rbOutcome.Status}, outcomeKind={rbOutcome.OutcomeKind}, observedAc={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(rbOutcome.RestoredAcGuid) ?? "unknown"}). Do NOT assume original state was restored; inspect with 'workctl power mode --json'.";

        return new PowerModeQualificationSessionResult(
            rbOutcome.Succeeded,
            rbOutcome.Succeeded ? "QUALIFICATION_APPLY_AND_RESTORE_VERIFIED" : rbOutcome.Status,
            isProductionProvider ? "LIVE_QUALIFICATION_COMPLETED" : "CONTROLLED_QUALIFICATION_VERIFIED",
            sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
            ApplyOutcome: applyOutcome, RollbackOutcome: rbOutcome,
            RecoveryInstructions: rbRecovery, Error: rbOutcome.Error);
    }
}
