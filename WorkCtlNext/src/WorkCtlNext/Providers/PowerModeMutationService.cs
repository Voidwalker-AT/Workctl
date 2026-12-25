namespace WorkCtlNext.Providers;

public enum PowerModeTarget
{
    BestEfficiency,
    Balanced,
    BestPerformance
}

public enum PowerSupplyScope
{
    Ac,
    Dc,
    Both
}

public sealed record PowerModeProviderReadResult(
    bool Success,
    Guid? AcModeGuid,
    Guid? DcModeGuid,
    string? EffectivePowerMode,
    bool PermissionDenied = false,
    bool PolicyRestricted = false,
    string? Error = null);

public sealed record PowerModeProviderWriteResult(
    bool Success,
    bool UnknownOutcome = false,
    bool PermissionDenied = false,
    bool PolicyRestricted = false,
    bool Cancelled = false,
    string? Error = null);

public interface IPowerModeMutationProvider
{
    bool IsProductionProvider { get; }
    Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default);
    Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default);
}

public sealed class NativeWin32PowerModeMutationProvider : IPowerModeMutationProvider
{
    public bool ProductionMutationEnabled { get; }
    public bool IsProductionProvider => true;

    public NativeWin32PowerModeMutationProvider(bool productionMutationEnabled = false)
    {
        ProductionMutationEnabled = productionMutationEnabled;
    }

    public Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (_, activeGuid, _) = Win32HardwareObservabilityInterop.EnumeratePowerPlans();
        var snap = Win32HardwareObservabilityInterop.ReadWindowsPowerModesReadOnly(activeGuid);
        bool policyRestricted = snap.AccessActiveSchemeCode == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy
                             || snap.AccessSchemeCode == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy;
        bool ok = snap.GetAcExportAvailable && snap.GetDcExportAvailable && snap.AcReturnCode == 0 && snap.DcReturnCode == 0;
        return Task.FromResult(new PowerModeProviderReadResult(
            ok, snap.AcModeGuid, snap.DcModeGuid, snap.EffectiveModeName,
            PermissionDenied: snap.AcReturnCode == 5 || snap.DcReturnCode == 5,
            PolicyRestricted: policyRestricted,
            Error: ok ? null : $"powrprof_read_failed:ac={snap.AcReturnCode},dc={snap.DcReturnCode}"));
    }

    public Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default)
    {
        if (!ProductionMutationEnabled)
            return Task.FromResult(new PowerModeProviderWriteResult(false, Error: "production_mutation_disabled_pending_operator_qualification"));
        if (ct.IsCancellationRequested)
            return Task.FromResult(new PowerModeProviderWriteResult(false, Cancelled: true, Error: "cancelled_before_dispatch"));
        if (targetModeGuid != Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid &&
            targetModeGuid != Win32HardwareObservabilityInterop.PowerModeBalancedGuid &&
            targetModeGuid != Win32HardwareObservabilityInterop.PowerModeBestPerformanceGuid)
            return Task.FromResult(new PowerModeProviderWriteResult(false, Error: "unsupported_target_mode_guid"));

        uint rcAc = 0, rcDc = 0;
        if (scope is PowerSupplyScope.Ac or PowerSupplyScope.Both)
            rcAc = Win32HardwareObservabilityInterop.SetUserConfiguredAcPowerModeNative(targetModeGuid);
        if (scope is PowerSupplyScope.Dc or PowerSupplyScope.Both)
            rcDc = Win32HardwareObservabilityInterop.SetUserConfiguredDcPowerModeNative(targetModeGuid);

        if (rcAc == 0 && rcDc == 0)
            return Task.FromResult(new PowerModeProviderWriteResult(true));

        bool denied = rcAc == 5 || rcDc == 5;
        bool policy = rcAc == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy || rcDc == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy;
        return Task.FromResult(new PowerModeProviderWriteResult(false, PermissionDenied: denied, PolicyRestricted: policy, Error: $"powrprof_set_failed:ac={rcAc},dc={rcDc}"));
    }
}

public sealed record PowerModeMutationPreview(
    bool Valid,
    string Status,
    string? RequestedModeInput,
    PowerModeTarget? TargetMode,
    Guid? TargetModeGuid,
    PowerSupplyScope Scope,
    Guid? ObservedAcModeGuid,
    Guid? ObservedDcModeGuid,
    string? ObservedEffectiveMode,
    bool IsNoOp,
    bool RequiresAuthorization,
    string RequiredPrivilege,
    string RollbackSummary,
    string? Error = null);

public sealed record PowerModeMutationOutcome(
    bool Succeeded,
    string Status,
    bool IsSimulatedControlledProvider,
    PowerSupplyScope Scope,
    Guid? OriginalAcModeGuid,
    Guid? OriginalDcModeGuid,
    Guid? TargetModeGuid,
    Guid? VerifiedAcModeGuid,
    Guid? VerifiedDcModeGuid,
    string? VerifiedEffectiveMode,
    bool VerificationPassed,
    bool RollbackAvailable,
    string? Error = null);

public sealed record PowerModeRollbackOutcome(
    bool Succeeded,
    string Status,
    bool ConcurrentExternalChangeDetected,
    Guid? ExpectedPostMutationAcGuid,
    Guid? ExpectedPostMutationDcGuid,
    Guid? ObservedCurrentAcGuid,
    Guid? ObservedCurrentDcGuid,
    Guid? RestoredAcGuid,
    Guid? RestoredDcGuid,
    string? Error = null);

public sealed class PowerModeMutationService
{
    private readonly IPowerModeMutationProvider _provider;

    public PowerModeMutationService(IPowerModeMutationProvider? provider = null)
    {
        _provider = provider ?? new NativeWin32PowerModeMutationProvider(productionMutationEnabled: false);
    }

    public static bool TryResolveTarget(string? modeInput, out PowerModeTarget target, out Guid guid, out string? error)
    {
        target = default;
        guid = Guid.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(modeInput)) { error = "ambiguous_or_missing_target_mode"; return false; }
        if (!Win32HardwareObservabilityInterop.TryParsePowerModeKey(modeInput, out guid, out string key, out _))
        {
            error = "unsupported_target_mode";
            return false;
        }
        target = key switch
        {
            "best-efficiency" => PowerModeTarget.BestEfficiency,
            "balanced" => PowerModeTarget.Balanced,
            "best-performance" => PowerModeTarget.BestPerformance,
            _ => PowerModeTarget.Balanced
        };
        return true;
    }

    public async Task<PowerModeMutationPreview> PreviewAsync(string? modeInput, PowerSupplyScope scope, CancellationToken ct = default)
    {
        if (!TryResolveTarget(modeInput, out PowerModeTarget target, out Guid targetGuid, out string? resolveErr))
            return new PowerModeMutationPreview(false, resolveErr ?? "unsupported_target_mode", modeInput, null, null, scope, null, null, null, false, true, "standard_user_subject_to_policy", "Unavailable", resolveErr);

        if (ct.IsCancellationRequested)
            return new PowerModeMutationPreview(false, "CANCELLED_BEFORE_DISPATCH", modeInput, target, targetGuid, scope, null, null, null, false, true, "standard_user_subject_to_policy", "Unavailable", "cancelled");

        PowerModeProviderReadResult current = await _provider.ReadCurrentStateAsync(ct).ConfigureAwait(false);
        if (current.PolicyRestricted)
            return new PowerModeMutationPreview(false, "POLICY_RESTRICTED", modeInput, target, targetGuid, scope, current.AcModeGuid, current.DcModeGuid, current.EffectivePowerMode, false, true, "policy_blocked", "Unavailable", current.Error ?? "policy_restricted");
        if (current.PermissionDenied)
            return new PowerModeMutationPreview(false, "PERMISSION_DENIED", modeInput, target, targetGuid, scope, current.AcModeGuid, current.DcModeGuid, current.EffectivePowerMode, false, true, "permission_denied", "Unavailable", current.Error ?? "permission_denied");

        bool originalKnown = scope switch
        {
            PowerSupplyScope.Ac => current.Success && current.AcModeGuid.HasValue,
            PowerSupplyScope.Dc => current.Success && current.DcModeGuid.HasValue,
            PowerSupplyScope.Both => current.Success && current.AcModeGuid.HasValue && current.DcModeGuid.HasValue,
            _ => false
        };
        if (!originalKnown)
            return new PowerModeMutationPreview(false, "UNKNOWN_ORIGINAL_MODE", modeInput, target, targetGuid, scope, current.AcModeGuid, current.DcModeGuid, current.EffectivePowerMode, false, true, "standard_user_subject_to_policy", "Cannot rollback unknown original mode", current.Error ?? "original_mode_unknown");

        bool isNoOp = scope switch
        {
            PowerSupplyScope.Ac => current.AcModeGuid == targetGuid,
            PowerSupplyScope.Dc => current.DcModeGuid == targetGuid,
            PowerSupplyScope.Both => current.AcModeGuid == targetGuid && current.DcModeGuid == targetGuid,
            _ => false
        };

        string rollbackSummary = $"Restore {scope} power mode to AC={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(current.AcModeGuid)}, DC={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(current.DcModeGuid)}.";
        return new PowerModeMutationPreview(
            true, isNoOp ? "NO_OP" : "PREVIEW_READY", modeInput, target, targetGuid, scope,
            current.AcModeGuid, current.DcModeGuid, current.EffectivePowerMode, isNoOp,
            RequiresAuthorization: !isNoOp, RequiredPrivilege: "standard_user_subject_to_policy", RollbackSummary: rollbackSummary);
    }

    public async Task<PowerModeMutationOutcome> ExecuteAsync(PowerModeMutationPreview preview, bool operatorAuthorized, CancellationToken ct = default)
    {
        bool simulated = !_provider.IsProductionProvider;
        if (!preview.Valid || !preview.TargetModeGuid.HasValue)
            return new PowerModeMutationOutcome(false, preview.Status, simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, null, null, null, false, false, preview.Error ?? "invalid_preview");

        if (preview.IsNoOp)
            return new PowerModeMutationOutcome(true, "NO_OP", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.ObservedEffectiveMode, true, false);

        if (!operatorAuthorized)
            return new PowerModeMutationOutcome(false, "AUTHORIZATION_REQUIRED", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, null, null, null, false, false, "operator_authorization_not_granted");

        if (ct.IsCancellationRequested)
            return new PowerModeMutationOutcome(false, "CANCELLED_BEFORE_DISPATCH", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, null, null, null, false, false, "cancelled_before_dispatch");

        PowerModeProviderReadResult recheck = await _provider.ReadCurrentStateAsync(ct).ConfigureAwait(false);
        if (recheck.PolicyRestricted)
            return new PowerModeMutationOutcome(false, "POLICY_RESTRICTED", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, recheck.AcModeGuid, recheck.DcModeGuid, recheck.EffectivePowerMode, false, false, recheck.Error ?? "policy_restricted");
        if (recheck.PermissionDenied)
            return new PowerModeMutationOutcome(false, "PERMISSION_DENIED", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, recheck.AcModeGuid, recheck.DcModeGuid, recheck.EffectivePowerMode, false, false, recheck.Error ?? "permission_denied");

        bool drifted = (preview.Scope is PowerSupplyScope.Ac or PowerSupplyScope.Both && recheck.AcModeGuid != preview.ObservedAcModeGuid)
                    || (preview.Scope is PowerSupplyScope.Dc or PowerSupplyScope.Both && recheck.DcModeGuid != preview.ObservedDcModeGuid);
        if (drifted)
            return new PowerModeMutationOutcome(false, "STATE_CHANGED_AFTER_PREVIEW", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, recheck.AcModeGuid, recheck.DcModeGuid, recheck.EffectivePowerMode, false, false, "precondition_state_drift");

        PowerModeProviderWriteResult writeRes = await _provider.SetPowerModeAsync(preview.Scope, preview.TargetModeGuid.Value, ct).ConfigureAwait(false);
        if (writeRes.UnknownOutcome)
            return new PowerModeMutationOutcome(false, "UNKNOWN_NATIVE_OUTCOME", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, null, null, null, false, false, writeRes.Error ?? "unknown_native_outcome");
        if (writeRes.Cancelled)
            return new PowerModeMutationOutcome(false, "CANCELLED_AFTER_DISPATCH", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, null, null, null, false, false, writeRes.Error ?? "cancelled_after_dispatch");
        if (writeRes.PolicyRestricted)
            return new PowerModeMutationOutcome(false, "POLICY_RESTRICTED", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, null, null, null, false, false, writeRes.Error ?? "policy_restricted");
        if (writeRes.PermissionDenied)
            return new PowerModeMutationOutcome(false, "PERMISSION_DENIED", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, null, null, null, false, false, writeRes.Error ?? "permission_denied");
        if (!writeRes.Success)
            return new PowerModeMutationOutcome(false, "NATIVE_PROVIDER_FAILED", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, null, null, null, false, false, writeRes.Error ?? "native_provider_failed");

        if (ct.IsCancellationRequested)
            return new PowerModeMutationOutcome(false, "CANCELLED_AFTER_DISPATCH", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, null, null, null, false, true, "cancelled_before_post_verification");

        PowerModeProviderReadResult verified = await _provider.ReadCurrentStateAsync(ct).ConfigureAwait(false);
        bool matchesTarget = verified.Success && preview.Scope switch
        {
            PowerSupplyScope.Ac => verified.AcModeGuid == preview.TargetModeGuid,
            PowerSupplyScope.Dc => verified.DcModeGuid == preview.TargetModeGuid,
            PowerSupplyScope.Both => verified.AcModeGuid == preview.TargetModeGuid && verified.DcModeGuid == preview.TargetModeGuid,
            _ => false
        };

        if (!matchesTarget)
            return new PowerModeMutationOutcome(false, "VERIFICATION_FAILED", simulated, preview.Scope, preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid, verified.AcModeGuid, verified.DcModeGuid, verified.EffectivePowerMode, false, true, verified.Error ?? "post_mutation_reread_mismatch");

        return new PowerModeMutationOutcome(
            true, simulated ? "VERIFIED_CONTROLLED_SIMULATION" : "VERIFIED_APPLIED", simulated, preview.Scope,
            preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
            verified.AcModeGuid, verified.DcModeGuid, verified.EffectivePowerMode, true, true);
    }

    public async Task<PowerModeRollbackOutcome> RollbackAsync(PowerModeMutationOutcome appliedOutcome, CancellationToken ct = default)
    {
        if (!appliedOutcome.RollbackAvailable || !appliedOutcome.TargetModeGuid.HasValue)
            return new PowerModeRollbackOutcome(false, "ROLLBACK_NOT_AVAILABLE", false, null, null, null, null, null, null, "rollback_not_available");

        PowerModeProviderReadResult current = await _provider.ReadCurrentStateAsync(ct).ConfigureAwait(false);
        if (!current.Success)
            return new PowerModeRollbackOutcome(false, "ROLLBACK_PRECHECK_FAILED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, current.Error ?? "rollback_precheck_failed");

        bool externalChange = (appliedOutcome.Scope is PowerSupplyScope.Ac or PowerSupplyScope.Both && current.AcModeGuid != appliedOutcome.VerifiedAcModeGuid)
                           || (appliedOutcome.Scope is PowerSupplyScope.Dc or PowerSupplyScope.Both && current.DcModeGuid != appliedOutcome.VerifiedDcModeGuid);
        if (externalChange)
        {
            return new PowerModeRollbackOutcome(false, "CONCURRENT_EXTERNAL_CHANGE_DETECTED", true,
                appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null,
                "Refusing to overwrite newer external power-mode change during rollback.");
        }

        if (appliedOutcome.Scope is PowerSupplyScope.Ac or PowerSupplyScope.Both && appliedOutcome.OriginalAcModeGuid.HasValue)
        {
            var r = await _provider.SetPowerModeAsync(PowerSupplyScope.Ac, appliedOutcome.OriginalAcModeGuid.Value, ct).ConfigureAwait(false);
            if (!r.Success)
                return new PowerModeRollbackOutcome(false, "ROLLBACK_FAILED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, r.Error ?? "rollback_ac_failed");
        }
        if (appliedOutcome.Scope is PowerSupplyScope.Dc or PowerSupplyScope.Both && appliedOutcome.OriginalDcModeGuid.HasValue)
        {
            var r = await _provider.SetPowerModeAsync(PowerSupplyScope.Dc, appliedOutcome.OriginalDcModeGuid.Value, ct).ConfigureAwait(false);
            if (!r.Success)
                return new PowerModeRollbackOutcome(false, "ROLLBACK_FAILED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, r.Error ?? "rollback_dc_failed");
        }

        PowerModeProviderReadResult after = await _provider.ReadCurrentStateAsync(ct).ConfigureAwait(false);
        bool restored = after.Success
            && (appliedOutcome.Scope is not (PowerSupplyScope.Ac or PowerSupplyScope.Both) || after.AcModeGuid == appliedOutcome.OriginalAcModeGuid)
            && (appliedOutcome.Scope is not (PowerSupplyScope.Dc or PowerSupplyScope.Both) || after.DcModeGuid == appliedOutcome.OriginalDcModeGuid);

        return restored
            ? new PowerModeRollbackOutcome(true, "ROLLBACK_VERIFIED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, after.AcModeGuid, after.DcModeGuid)
            : new PowerModeRollbackOutcome(false, "ROLLBACK_VERIFICATION_FAILED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, after.AcModeGuid, after.DcModeGuid, after.Error ?? "rollback_reread_mismatch");
    }
}
