using System.Text;

namespace WorkCtlNext.Providers;

/// <summary>
/// SC.5B.2/SC.5B.3 interactive confirmation contract for executable power-mode operator workflows.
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

    /// <summary>
    /// PW-04: Cancellation-aware interactive console line reader. Polls Console.KeyAvailable with
    /// cooperative Task.Delay(25, ct) so cancellation terminates promptly without spawning orphan
    /// blocking Console.ReadLine() threads.
    /// </summary>
    public async Task<string?> PromptLineAsync(string promptMessage, CancellationToken ct = default)
    {
        if (!IsInteractiveSession)
            return null;
        ct.ThrowIfCancellationRequested();
        Console.Error.Write(promptMessage);
        Console.Error.Flush();

        var sb = new StringBuilder();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!Console.KeyAvailable)
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
                continue;
            }

            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return sb.ToString();
            }
            if (key.Key == ConsoleKey.Escape)
            {
                Console.Error.WriteLine();
                return null;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0)
                {
                    sb.Length--;
                    Console.Error.Write("\b \b");
                }
                continue;
            }
            if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
                Console.Error.Write(key.KeyChar);
            }
        }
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
    string? Error = null,
    bool RestorationAttempted = false,
    bool RestorationVerified = false,
    string QualificationOutcomeKind = "NOT_DISPATCHED",
    bool LiveMutationGateClosed = false);

public static class PowerModeOperatorWorkflow
{
    /// <summary>
    /// PW-03: Strict scope parser. Null means omitted (defaults to AC). Any explicit non-null string
    /// must match ac, dc, or both; invalid strings are rejected instead of silently defaulting to AC.
    /// </summary>
    public static bool TryParseScope(string? scopeArg, out PowerSupplyScope scope, out string? error)
    {
        error = null;
        if (scopeArg is null)
        {
            scope = PowerSupplyScope.Ac;
            return true;
        }
        string normalized = scopeArg.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "ac":
            case "--ac":
                scope = PowerSupplyScope.Ac;
                return true;
            case "dc":
            case "--dc":
                scope = PowerSupplyScope.Dc;
                return true;
            case "both":
            case "--both":
                scope = PowerSupplyScope.Both;
                return true;
            default:
                scope = PowerSupplyScope.Ac;
                error = $"Unsupported power scope '{scopeArg}'. Allowed values: ac, dc, both.";
                return false;
        }
    }

    public static PowerSupplyScope ParseScope(string? scopeArg)
    {
        if (!TryParseScope(scopeArg, out PowerSupplyScope scope, out string? error))
            throw new ArgumentException(error ?? "Invalid power scope.", nameof(scopeArg));
        return scope;
    }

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
            ? (allowBothScope ? "Production single-scope and Both-scope enabled for this session." : "Production single-session AC-only live admission active (--admit-live-ac-qualification); Both-scope and DC-scope remain disabled.")
            : "Shipped defaults active (productionMutationEnabled=false, allowBothScopeProductionMutation=false); live native writes blocked.";
        string expectedOp = preview.IsNoOp
            ? $"No-op: current {preview.Scope} mode already matches {targetKey} (0 native writes)."
            : $"Set {preview.Scope} configured power mode from {(preview.Scope == PowerSupplyScope.Dc ? origDc : origAc)} to {targetKey}, independently re-read configured and effective state, then offer explicit restoration.";
        string restorePlan = preview.IsNoOp
            ? "No restoration needed (no-op; 0 native writes; does NOT close live mutation qualification gate)."
            : $"Restore {preview.Scope} configured power mode back to {(preview.Scope == PowerSupplyScope.Dc ? origDc : origAc)} within the same process session after explicit operator confirmation; if AC disconnects after apply, restoration of the configured AC mode setting remains permitted so the original AC setting is not left mutated; never overwrite external changes.";
        return new PowerModeOperatorSummary(
            origAc, origDc, targetKey, preview.Scope.ToString(), supplyStateSummary,
            preview.ProviderIdentity, perm, expectedOp, restorePlan, "OS effective power mode may differ from requested overlay due to battery saver, thermal policy, or OEM overrides; AC-online check is enforced at the closest practical native dispatch boundary inside PowerModeMutationService.ExecuteAsync, but a narrow Windows check-to-write race remains possible.");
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
        CancellationToken ct = default,
        Func<bool>? isAcOnlineCheck = null)
    {
        PowerModeMutationPreview preview;
        try
        {
            preview = await service.PreviewAsync(targetMode, scope, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var cancelledPreview = new PowerModeMutationPreview(false, "CANCELLED_BEFORE_PREVIEW", targetMode, null, null, scope, null, null, null, false, false, "standard_user", "Cancelled before preview", Error: "cancelled_before_preview", OperationId: string.Empty, ProviderIdentity: isProductionProvider ? "win32.powrprof" : "controlled.rehearsal.power_mode", CreatedAtUtc: DateTimeOffset.UtcNow, ExpiresAtUtc: DateTimeOffset.UtcNow);
            var cancelledSummary = BuildSummary(cancelledPreview, supplyStateSummary, productionMutationEnabled, allowBothScopeProductionMutation);
            return new PowerModeQualificationSessionResult(
                false, "CANCELLED_BEFORE_PREVIEW",
                isProductionProvider ? "LIVE_POWER_MUTATION_PENDING_OPERATOR" : "CONTROLLED_QUALIFICATION_CANCELLED",
                isProductionProvider ? (productionMutationEnabled ? "LIVE_OPERATOR_SESSION" : "LIVE_GATED_BLOCKED") : "CONTROLLED_REHEARSAL",
                productionMutationEnabled, allowBothScopeProductionMutation, cancelledPreview, cancelledSummary,
                Error: "Qualification cancelled before preview completed; 0 writes dispatched.");
        }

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
                Error: "Production power-mode mutation is disabled by default (productionMutationEnabled=false). Use --rehearsal for controlled simulation or pass --admit-live-ac-qualification during a separately approved interactive AC-only live session.");
        }

        if (isProductionProvider && scope != PowerSupplyScope.Ac)
        {
            return new PowerModeQualificationSessionResult(
                false, "LIVE_QUALIFICATION_AC_SCOPE_ONLY", "LIVE_POWER_MUTATION_PENDING_OPERATOR",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: "First live operator power-mode qualification is restricted to AC scope only.");
        }

        if (isProductionProvider && productionMutationEnabled && isAcOnlineCheck is not null && !isAcOnlineCheck())
        {
            return new PowerModeQualificationSessionResult(
                false, "AC_SUPPLY_DISCONNECTED", "LIVE_POWER_MUTATION_PENDING_OPERATOR",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: "AC power supply is not connected; live AC power-mode qualification requires AC online before confirmation and dispatch (0 writes dispatched).");
        }

        // OR-03: Distinguish NO_OP_VERIFIED from APPLIED_VERIFIED and APPLY_AND_RESTORE_VERIFIED.
        // A no-op (0 writes) MUST NEVER close the first live mutation qualification gate.
        if (preview.IsNoOp)
        {
            if (isProductionProvider)
            {
                return new PowerModeQualificationSessionResult(
                    false, "NO_OP_NOT_ELIGIBLE_FOR_LIVE_QUALIFICATION", "LIVE_POWER_MUTATION_PENDING_OPERATOR",
                    sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                    Error: $"Target '{summary.RequestedTarget}' already matches the current configured {summary.RequestedScope} power mode (0 writes). A no-op does NOT close the live mutation qualification gate. Run 'workctl power mode --json' and select a target different from '{summary.OriginalAcModeKey}'.",
                    QualificationOutcomeKind: "NO_OP_VERIFIED", LiveMutationGateClosed: false);
            }
            PowerModeMutationOutcome noOpOutcome = await service.ExecuteAsync(preview, null, ct, isAcOnlineCheck).ConfigureAwait(false);
            if (!noOpOutcome.Succeeded)
            {
                string noOpKind = MapFailedQualificationOutcomeKind(noOpOutcome);
                return new PowerModeQualificationSessionResult(
                    false, noOpOutcome.Status, "CONTROLLED_NO_OP_REVALIDATION_FAILED",
                    sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                    ApplyOutcome: noOpOutcome, Error: noOpOutcome.Error ?? $"No-op revalidation failed ({noOpOutcome.Status}).",
                    RestorationAttempted: false, RestorationVerified: false,
                    QualificationOutcomeKind: noOpKind, LiveMutationGateClosed: false);
            }
            return new PowerModeQualificationSessionResult(
                true, "NO_OP_VERIFIED", "CONTROLLED_NO_OP_VERIFIED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: noOpOutcome, RestorationAttempted: false, RestorationVerified: false,
                QualificationOutcomeKind: "NO_OP_VERIFIED", LiveMutationGateClosed: false);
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
        string? applyInput;
        try
        {
            applyInput = await interactionHost.PromptLineAsync(
                $"Confirm power mode change ({summary.ExpectedOperation}). Type '{expectedApplyToken}' to proceed: ", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new PowerModeQualificationSessionResult(
                false, "CANCELLED_DURING_APPLY_CONFIRMATION",
                isProductionProvider ? "LIVE_POWER_MUTATION_PENDING_OPERATOR" : "CONTROLLED_QUALIFICATION_CANCELLED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: "Operator session cancelled while awaiting apply confirmation; 0 writes dispatched.");
        }
        catch (Exception ex)
        {
            return new PowerModeQualificationSessionResult(
                false, "INTERACTION_ERROR_BEFORE_APPLY",
                isProductionProvider ? "LIVE_POWER_MUTATION_PENDING_OPERATOR" : "CONTROLLED_QUALIFICATION_FAILED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: $"Interactive prompt error before apply ({ex.GetType().Name}); 0 writes dispatched.");
        }

        if (!string.Equals(applyInput?.Trim(), expectedApplyToken, StringComparison.Ordinal))
        {
            return new PowerModeQualificationSessionResult(
                false, "OPERATOR_DECLINED_APPLY",
                isProductionProvider ? "LIVE_POWER_MUTATION_PENDING_OPERATOR" : "CONTROLLED_QUALIFICATION_DECLINED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: "Operator did not confirm exact apply token; 0 writes dispatched.");
        }

        if (isProductionProvider && productionMutationEnabled && isAcOnlineCheck is not null && !isAcOnlineCheck())
        {
            return new PowerModeQualificationSessionResult(
                false, "AC_SUPPLY_DISCONNECTED", "LIVE_POWER_MUTATION_PENDING_OPERATOR",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                Error: "AC power supply disconnected before native dispatch; stopping without writing (0 writes dispatched).");
        }

        PowerModeAuthorizationTicket ticket = service.AuthorizePreview(preview, $"interactive:{expectedApplyToken}");
        Func<bool>? dispatchAcCheck = (isProductionProvider && productionMutationEnabled) ? isAcOnlineCheck : null;
        PowerModeMutationOutcome applyOutcome = await service.ExecuteAsync(preview, ticket, ct, dispatchAcCheck).ConfigureAwait(false);

        if (!applyOutcome.Succeeded)
        {
            string recovery = $"Apply did not complete cleanly (status={applyOutcome.Status}, outcomeKind={applyOutcome.OutcomeKind}, originalAc={summary.OriginalAcModeKey}, target={summary.RequestedTarget}, observedAc={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedAcModeGuid) ?? "unknown"}, effective={applyOutcome.VerifiedEffectiveMode ?? "unknown"}). Run 'workctl power mode --json' to verify current Windows power mode before taking manual recovery action.";
            return new PowerModeQualificationSessionResult(
                false, applyOutcome.Status,
                applyOutcome.Status == "AC_SUPPLY_DISCONNECTED"
                    ? "LIVE_POWER_MUTATION_PENDING_OPERATOR"
                    : (isProductionProvider ? "LIVE_MUTATION_UNCERTAIN_OR_FAILED" : "CONTROLLED_QUALIFICATION_FAILED"),
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: applyOutcome, RecoveryInstructions: recovery, Error: applyOutcome.Error,
                RestorationAttempted: false, RestorationVerified: false,
                QualificationOutcomeKind: MapFailedQualificationOutcomeKind(applyOutcome), LiveMutationGateClosed: false);
        }

        if (!applyOutcome.RollbackAvailable || !applyOutcome.OwnershipVerified)
        {
            bool isNoOpOutcome = string.Equals(applyOutcome.Status, "NO_OP", StringComparison.Ordinal);
            return new PowerModeQualificationSessionResult(
                !isNoOpOutcome || !isProductionProvider,
                isNoOpOutcome ? "NO_OP_VERIFIED" : "APPLIED_VERIFIED",
                isNoOpOutcome
                    ? (isProductionProvider ? "LIVE_POWER_MUTATION_PENDING_OPERATOR" : "CONTROLLED_NO_OP_VERIFIED")
                    : (isProductionProvider ? "LIVE_MUTATION_APPLIED_NO_ROLLBACK" : "CONTROLLED_QUALIFICATION_APPLIED"),
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: applyOutcome, RestorationAttempted: false, RestorationVerified: false,
                QualificationOutcomeKind: isNoOpOutcome ? "NO_OP_VERIFIED" : "APPLIED_VERIFIED",
                LiveMutationGateClosed: false);
        }

        string origKey = scope == PowerSupplyScope.Dc ? (summary.OriginalDcModeKey ?? "original") : (summary.OriginalAcModeKey ?? "original");
        string expectedRestoreToken = $"RESTORE {origKey}";
        string? restoreInput;
        try
        {
            restoreInput = await interactionHost.PromptLineAsync(
                $"Applied and verified (configuredAc={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedAcModeGuid) ?? "unknown"}, effective={applyOutcome.VerifiedEffectiveMode ?? "unknown"}). Type '{expectedRestoreToken}' to restore original state: ", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            string recovery = $"Session cancelled while awaiting restoration confirmation. Original mode was {origKey}; target was {summary.RequestedTarget}; last verified configured AC mode is {Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedAcModeGuid) ?? "unknown"} (effective={applyOutcome.VerifiedEffectiveMode ?? "unknown"}). Restoration was NOT attempted. Inspect via 'workctl power mode --json' and restore manually if desired.";
            return new PowerModeQualificationSessionResult(
                false, "CANCELLED_AWAITING_RESTORE",
                isProductionProvider ? "LIVE_MUTATION_APPLIED_RESTORE_INTERRUPTED" : "CONTROLLED_QUALIFICATION_RESTORE_INTERRUPTED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: applyOutcome, RecoveryInstructions: recovery, Error: "Operator session cancelled while awaiting restoration confirmation.",
                RestorationAttempted: false, RestorationVerified: false,
                QualificationOutcomeKind: "APPLIED_VERIFIED", LiveMutationGateClosed: false);
        }
        catch (Exception ex)
        {
            string recovery = $"Interactive error while awaiting restoration confirmation ({ex.GetType().Name}). Original mode was {origKey}; last verified configured AC mode is {Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedAcModeGuid) ?? "unknown"}. Restoration was NOT attempted. Inspect via 'workctl power mode --json'.";
            return new PowerModeQualificationSessionResult(
                false, "INTERACTION_ERROR_AWAITING_RESTORE",
                isProductionProvider ? "LIVE_MUTATION_APPLIED_RESTORE_INTERRUPTED" : "CONTROLLED_QUALIFICATION_RESTORE_INTERRUPTED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: applyOutcome, RecoveryInstructions: recovery, Error: $"Interactive error awaiting restoration ({ex.GetType().Name}).",
                RestorationAttempted: false, RestorationVerified: false,
                QualificationOutcomeKind: "APPLIED_VERIFIED", LiveMutationGateClosed: false);
        }

        if (!string.Equals(restoreInput?.Trim(), expectedRestoreToken, StringComparison.Ordinal))
        {
            string recovery = $"Operator declined automatic restoration. Current observed AC mode is {Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedAcModeGuid) ?? "unknown"}; original was {origKey}. Restore manually via Windows Settings -> System -> Power & battery or a new WorkCtl session.";
            return new PowerModeQualificationSessionResult(
                false, "OPERATOR_DECLINED_RESTORE",
                isProductionProvider ? "LIVE_MUTATION_APPLIED_RESTORE_DECLINED" : "CONTROLLED_QUALIFICATION_RESTORE_DECLINED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: applyOutcome, RecoveryInstructions: recovery, Error: "Operator declined restoration confirmation.",
                RestorationAttempted: false, RestorationVerified: false,
                QualificationOutcomeKind: "APPLIED_VERIFIED", LiveMutationGateClosed: false);
        }

        PowerModeRollbackAuthorization rbAuth;
        try
        {
            rbAuth = service.AuthorizeRollback(applyOutcome, $"interactive:{expectedRestoreToken}");
        }
        catch (Exception ex)
        {
            string recovery = $"Rollback authorization could not be issued ({ex.Message}). Original mode was {origKey}; last verified AC mode is {Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(applyOutcome.VerifiedAcModeGuid) ?? "unknown"}. Inspect via 'workctl power mode --json'.";
            return new PowerModeQualificationSessionResult(
                false, "ROLLBACK_AUTHORIZATION_EXPIRED_OR_INVALID",
                isProductionProvider ? "LIVE_MUTATION_APPLIED_RESTORE_UNAVAILABLE" : "CONTROLLED_QUALIFICATION_RESTORE_FAILED",
                sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
                ApplyOutcome: applyOutcome, RecoveryInstructions: recovery, Error: ex.Message,
                RestorationAttempted: false, RestorationVerified: false,
                QualificationOutcomeKind: "APPLIED_VERIFIED", LiveMutationGateClosed: false);
        }

        PowerModeRollbackOutcome rbOutcome = await service.RollbackAsync(applyOutcome, rbAuth, ct).ConfigureAwait(false);
        string? rbRecovery = rbOutcome.Succeeded
            ? null
            : $"Restoration did not verify cleanly (status={rbOutcome.Status}, outcomeKind={rbOutcome.OutcomeKind}, original={origKey}, observedAc={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(rbOutcome.RestoredAcGuid) ?? "unknown"}). Do NOT assume original state was restored; inspect with 'workctl power mode --json'.";

        return new PowerModeQualificationSessionResult(
            rbOutcome.Succeeded,
            rbOutcome.Succeeded ? "QUALIFICATION_APPLY_AND_RESTORE_VERIFIED" : rbOutcome.Status,
            rbOutcome.Succeeded
                ? (isProductionProvider ? "LIVE_QUALIFICATION_COMPLETED" : "CONTROLLED_QUALIFICATION_VERIFIED")
                : (isProductionProvider ? "LIVE_MUTATION_APPLIED_RESTORE_FAILED" : "CONTROLLED_QUALIFICATION_RESTORE_FAILED"),
            sessionMode, productionMutationEnabled, allowBothScopeProductionMutation, preview, summary,
            ApplyOutcome: applyOutcome, RollbackOutcome: rbOutcome,
            RecoveryInstructions: rbRecovery, Error: rbOutcome.Error,
            RestorationAttempted: true, RestorationVerified: rbOutcome.Succeeded,
            QualificationOutcomeKind: rbOutcome.Succeeded ? "APPLY_AND_RESTORE_VERIFIED" : "APPLIED_VERIFIED",
            LiveMutationGateClosed: isProductionProvider && rbOutcome.Succeeded);
    }

    internal static string MapFailedQualificationOutcomeKind(PowerModeMutationOutcome outcome)
    {
        if (outcome.PartiallyApplied || string.Equals(outcome.OutcomeKind, PowerModeOutcomeKind.PartiallyApplied, StringComparison.Ordinal))
            return "PARTIAL_APPLICATION";
        if (string.Equals(outcome.OutcomeKind, PowerModeOutcomeKind.NotDispatched, StringComparison.Ordinal))
            return "NOT_DISPATCHED";
        if (string.Equals(outcome.OutcomeKind, PowerModeOutcomeKind.UnknownOutcome, StringComparison.Ordinal))
            return "UNKNOWN_OUTCOME";
        if (string.Equals(outcome.OutcomeKind, PowerModeOutcomeKind.NotAppliedVerified, StringComparison.Ordinal))
            return "WRITE_ATTEMPTED_NOT_APPLIED_VERIFIED";
        if (string.Equals(outcome.OutcomeKind, PowerModeOutcomeKind.ExternalChangeDetected, StringComparison.Ordinal))
            return "WRITE_ATTEMPTED_VERIFICATION_FAILED";
        if (string.Equals(outcome.OutcomeKind, PowerModeOutcomeKind.AppliedVerified, StringComparison.Ordinal))
            return "APPLIED_VERIFIED";
        return "UNKNOWN_OUTCOME";
    }
}
