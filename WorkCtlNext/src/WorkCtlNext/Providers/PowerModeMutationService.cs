using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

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

public static class PowerModeOutcomeKind
{
    public const string NotDispatched = "NOT_DISPATCHED";
    public const string AppliedVerified = "APPLIED_VERIFIED";
    public const string PartiallyApplied = "PARTIALLY_APPLIED";
    public const string NotAppliedVerified = "NOT_APPLIED_VERIFIED";
    public const string UnknownOutcome = "UNKNOWN_OUTCOME";
    public const string ExternalChangeDetected = "EXTERNAL_CHANGE_DETECTED";
}

public sealed record PowerModeScopeWriteResult(
    PowerSupplyScope Scope,
    bool Attempted,
    bool Succeeded,
    uint? NativeReturnCode = null,
    bool PermissionDenied = false,
    bool PolicyRestricted = false,
    bool Cancelled = false,
    bool UnknownOutcome = false,
    string? Error = null);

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
    string? Error = null,
    bool PartiallyApplied = false,
    PowerModeScopeWriteResult? AcResult = null,
    PowerModeScopeWriteResult? DcResult = null,
    string ProviderIdentity = "unknown");

public interface IPowerModeMutationProvider
{
    bool IsProductionProvider { get; }
    string ProviderIdentity => IsProductionProvider ? "win32.powrprof" : "controlled.test";
    bool IsSupportedRestorableMode(Guid? guid) => Win32HardwareObservabilityInterop.IsSupportedRestorableModeGuid(guid);
    Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default);
    Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default);
}

public sealed class NativeWin32PowerModeMutationProvider : IPowerModeMutationProvider
{
    public bool ProductionMutationEnabled { get; }
    public bool AllowBothScopeProductionMutation { get; }
    public bool IsProductionProvider => true;
    public string ProviderIdentity => "win32.powrprof";

    public NativeWin32PowerModeMutationProvider(
        bool productionMutationEnabled = false,
        bool allowBothScopeProductionMutation = false)
    {
        ProductionMutationEnabled = productionMutationEnabled;
        AllowBothScopeProductionMutation = allowBothScopeProductionMutation;
    }

    public bool IsSupportedRestorableMode(Guid? guid) =>
        Win32HardwareObservabilityInterop.IsSupportedRestorableModeGuid(guid);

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
            return Task.FromResult(new PowerModeProviderWriteResult(false, Error: "production_mutation_disabled_pending_operator_qualification", ProviderIdentity: ProviderIdentity));
        if (scope == PowerSupplyScope.Both && !AllowBothScopeProductionMutation)
            return Task.FromResult(new PowerModeProviderWriteResult(false, Error: "both_scope_production_mutation_not_qualified_select_single_ac_or_dc", ProviderIdentity: ProviderIdentity));
        if (ct.IsCancellationRequested)
            return Task.FromResult(new PowerModeProviderWriteResult(false, Cancelled: true, Error: "cancelled_before_dispatch", ProviderIdentity: ProviderIdentity));
        if (!IsSupportedRestorableMode(targetModeGuid))
            return Task.FromResult(new PowerModeProviderWriteResult(false, Error: "unsupported_target_mode_guid", ProviderIdentity: ProviderIdentity));

        PowerModeScopeWriteResult? acRes = null;
        PowerModeScopeWriteResult? dcRes = null;

        if (scope is PowerSupplyScope.Ac or PowerSupplyScope.Both)
        {
            uint rcAc = Win32HardwareObservabilityInterop.SetUserConfiguredAcPowerModeNative(targetModeGuid);
            acRes = new PowerModeScopeWriteResult(
                PowerSupplyScope.Ac, true, rcAc == 0, rcAc,
                PermissionDenied: rcAc == 5,
                PolicyRestricted: rcAc == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy,
                Error: rcAc == 0 ? null : $"powrprof_set_ac_failed:{rcAc}");
        }

        if (scope == PowerSupplyScope.Both && ct.IsCancellationRequested)
        {
            dcRes = new PowerModeScopeWriteResult(PowerSupplyScope.Dc, false, false, Cancelled: true, Error: "cancelled_before_dc_write");
            bool partialCancel = acRes?.Succeeded == true;
            return Task.FromResult(new PowerModeProviderWriteResult(
                false, Cancelled: true, PartiallyApplied: partialCancel,
                AcResult: acRes, DcResult: dcRes,
                Error: partialCancel ? "cancelled_after_ac_write_partial_application" : "cancelled_before_dc_write",
                ProviderIdentity: ProviderIdentity));
        }

        if (scope is PowerSupplyScope.Dc or PowerSupplyScope.Both)
        {
            uint rcDc = Win32HardwareObservabilityInterop.SetUserConfiguredDcPowerModeNative(targetModeGuid);
            dcRes = new PowerModeScopeWriteResult(
                PowerSupplyScope.Dc, true, rcDc == 0, rcDc,
                PermissionDenied: rcDc == 5,
                PolicyRestricted: rcDc == Win32HardwareObservabilityInterop.ErrorAccessDisabledByPolicy,
                Error: rcDc == 0 ? null : $"powrprof_set_dc_failed:{rcDc}");
        }

        bool acOk = scope is PowerSupplyScope.Ac or PowerSupplyScope.Both ? acRes?.Succeeded == true : true;
        bool dcOk = scope is PowerSupplyScope.Dc or PowerSupplyScope.Both ? dcRes?.Succeeded == true : true;
        if (acOk && dcOk)
            return Task.FromResult(new PowerModeProviderWriteResult(true, AcResult: acRes, DcResult: dcRes, ProviderIdentity: ProviderIdentity));

        bool partial = scope == PowerSupplyScope.Both && ((acRes?.Succeeded == true) ^ (dcRes?.Succeeded == true));
        bool denied = acRes?.PermissionDenied == true || dcRes?.PermissionDenied == true;
        bool policy = acRes?.PolicyRestricted == true || dcRes?.PolicyRestricted == true;
        return Task.FromResult(new PowerModeProviderWriteResult(
            false, PermissionDenied: denied, PolicyRestricted: policy, PartiallyApplied: partial,
            AcResult: acRes, DcResult: dcRes,
            Error: $"powrprof_set_failed:ac={acRes?.NativeReturnCode},dc={dcRes?.NativeReturnCode}",
            ProviderIdentity: ProviderIdentity));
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
    string? Error = null,
    string OperationId = "",
    string ProviderIdentity = "",
    DateTimeOffset CreatedAtUtc = default,
    DateTimeOffset ExpiresAtUtc = default,
    string BindingDigest = "",
    bool IsNonAtomicMultiScope = false);

public sealed record PowerModeAuthorizationTicket(
    string OperationId,
    Guid TargetModeGuid,
    PowerSupplyScope Scope,
    Guid? ObservedAcModeGuid,
    Guid? ObservedDcModeGuid,
    string ProviderIdentity,
    DateTimeOffset PreviewCreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    bool OperatorConfirmed,
    string ConfirmationReference,
    string TicketDigest);

public sealed record PowerModeRollbackAuthorization(
    string OperationId,
    string ProviderIdentity,
    Guid? ExpectedAppliedAcGuid,
    Guid? ExpectedAppliedDcGuid,
    Guid? OriginalAcModeGuid,
    Guid? OriginalDcModeGuid,
    bool OperatorConfirmed,
    string ConfirmationReference,
    DateTimeOffset ExpiresAtUtc,
    string TicketDigest);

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
    string? Error = null,
    string OperationId = "",
    string ProviderIdentity = "",
    string OutcomeKind = PowerModeOutcomeKind.NotDispatched,
    bool OwnershipVerified = false,
    bool PartiallyApplied = false,
    PowerModeScopeWriteResult? AcWriteResult = null,
    PowerModeScopeWriteResult? DcWriteResult = null,
    string OsRaceDisclosure = "Windows PowrProf provides no atomic compare-and-set for power modes; an external change between precheck and native write cannot be prevented at the OS layer.");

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
    string? Error = null,
    string OperationId = "",
    string OutcomeKind = PowerModeOutcomeKind.NotDispatched,
    bool PartiallyRolledBack = false,
    PowerModeScopeWriteResult? AcRollbackResult = null,
    PowerModeScopeWriteResult? DcRollbackResult = null,
    string OsRaceDisclosure = "Windows PowrProf provides no atomic compare-and-set; rollback verifies WorkCtl ownership immediately before write and preserves detected external changes.");

public sealed class PowerModeMutationService
{
    private readonly IPowerModeMutationProvider _provider;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _previewTtl;
    private readonly byte[] _hmacKey = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, byte> _consumedOperations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _consumedRollbacks = new(StringComparer.Ordinal);

    public PowerModeMutationService(
        IPowerModeMutationProvider? provider = null,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? previewTtl = null)
    {
        _provider = provider ?? new NativeWin32PowerModeMutationProvider(productionMutationEnabled: false);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _previewTtl = previewTtl ?? TimeSpan.FromMinutes(2);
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
        DateTimeOffset now = _utcNow();
        string provId = _provider.ProviderIdentity;
        if (!Enum.IsDefined(scope))
            return new PowerModeMutationPreview(false, "INVALID_SCOPE", modeInput, null, null, scope, null, null, null, false, true, "standard_user_subject_to_policy", "Unavailable", "invalid_supply_scope", ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: now);

        if (!TryResolveTarget(modeInput, out PowerModeTarget target, out Guid targetGuid, out string? resolveErr))
            return new PowerModeMutationPreview(false, resolveErr ?? "unsupported_target_mode", modeInput, null, null, scope, null, null, null, false, true, "standard_user_subject_to_policy", "Unavailable", resolveErr, ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: now);

        if (ct.IsCancellationRequested)
            return new PowerModeMutationPreview(false, "CANCELLED_BEFORE_DISPATCH", modeInput, target, targetGuid, scope, null, null, null, false, true, "standard_user_subject_to_policy", "Unavailable", "cancelled", ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: now);

        PowerModeProviderReadResult current;
        try { current = await _provider.ReadCurrentStateAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            return new PowerModeMutationPreview(false, "CANCELLED_BEFORE_DISPATCH", modeInput, target, targetGuid, scope, null, null, null, false, true, "standard_user_subject_to_policy", "Unavailable", "cancelled_during_preview", ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: now);
        }
        catch (Exception ex)
        {
            return new PowerModeMutationPreview(false, "READ_FAILED", modeInput, target, targetGuid, scope, null, null, null, false, true, "standard_user_subject_to_policy", "Unavailable", $"preview_read_exception:{ex.GetType().Name}", ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: now);
        }

        if (current.PolicyRestricted)
            return new PowerModeMutationPreview(false, "POLICY_RESTRICTED", modeInput, target, targetGuid, scope, current.AcModeGuid, current.DcModeGuid, current.EffectivePowerMode, false, true, "policy_blocked", "Unavailable", current.Error ?? "policy_restricted", ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: now);
        if (current.PermissionDenied)
            return new PowerModeMutationPreview(false, "PERMISSION_DENIED", modeInput, target, targetGuid, scope, current.AcModeGuid, current.DcModeGuid, current.EffectivePowerMode, false, true, "permission_denied", "Unavailable", current.Error ?? "permission_denied", ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: now);

        bool originalPresent = scope switch
        {
            PowerSupplyScope.Ac => current.Success && current.AcModeGuid.HasValue,
            PowerSupplyScope.Dc => current.Success && current.DcModeGuid.HasValue,
            PowerSupplyScope.Both => current.Success && current.AcModeGuid.HasValue && current.DcModeGuid.HasValue,
            _ => false
        };
        if (!originalPresent)
            return new PowerModeMutationPreview(false, "UNKNOWN_ORIGINAL_MODE", modeInput, target, targetGuid, scope, current.AcModeGuid, current.DcModeGuid, current.EffectivePowerMode, false, true, "standard_user_subject_to_policy", "Cannot rollback unknown original mode", current.Error ?? "original_mode_unknown", ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: now);

        bool originalRestorable = scope switch
        {
            PowerSupplyScope.Ac => _provider.IsSupportedRestorableMode(current.AcModeGuid),
            PowerSupplyScope.Dc => _provider.IsSupportedRestorableMode(current.DcModeGuid),
            PowerSupplyScope.Both => _provider.IsSupportedRestorableMode(current.AcModeGuid) && _provider.IsSupportedRestorableMode(current.DcModeGuid),
            _ => false
        };
        if (!originalRestorable)
            return new PowerModeMutationPreview(false, "UNSUPPORTED_ORIGINAL_MODE", modeInput, target, targetGuid, scope, current.AcModeGuid, current.DcModeGuid, current.EffectivePowerMode, false, true, "standard_user_subject_to_policy", "Cannot safely restore unsupported original mode", "original_mode_not_in_provider_restorable_contract", ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: now);

        bool isNoOp = scope switch
        {
            PowerSupplyScope.Ac => current.AcModeGuid == targetGuid,
            PowerSupplyScope.Dc => current.DcModeGuid == targetGuid,
            PowerSupplyScope.Both => current.AcModeGuid == targetGuid && current.DcModeGuid == targetGuid,
            _ => false
        };

        string opId = $"pm-{Guid.NewGuid():N}";
        DateTimeOffset expiresAt = now.Add(_previewTtl);
        string digest = ComputePreviewDigest(opId, targetGuid, scope, current.AcModeGuid, current.DcModeGuid, provId, now, expiresAt, isNoOp);
        string rollbackSummary = scope == PowerSupplyScope.Both
            ? $"Non-atomic sequential AC+DC restore to AC={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(current.AcModeGuid)}, DC={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(current.DcModeGuid)}."
            : $"Restore {scope} power mode to AC={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(current.AcModeGuid)}, DC={Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(current.DcModeGuid)}.";

        return new PowerModeMutationPreview(
            true, isNoOp ? "NO_OP" : "PREVIEW_READY", modeInput, target, targetGuid, scope,
            current.AcModeGuid, current.DcModeGuid, current.EffectivePowerMode, isNoOp,
            RequiresAuthorization: !isNoOp, RequiredPrivilege: "standard_user_subject_to_policy", RollbackSummary: rollbackSummary,
            OperationId: opId, ProviderIdentity: provId, CreatedAtUtc: now, ExpiresAtUtc: expiresAt,
            BindingDigest: digest, IsNonAtomicMultiScope: scope == PowerSupplyScope.Both);
    }

    public PowerModeAuthorizationTicket AuthorizePreview(PowerModeMutationPreview preview, string confirmationReference)
    {
        if (preview is null || !preview.Valid || !preview.TargetModeGuid.HasValue)
            throw new InvalidOperationException("Cannot authorize an invalid power-mode preview.");
        if (string.IsNullOrWhiteSpace(confirmationReference))
            throw new ArgumentException("Operator confirmation reference is required.", nameof(confirmationReference));
        string expectedPreviewDigest = ComputePreviewDigest(
            preview.OperationId, preview.TargetModeGuid.Value, preview.Scope,
            preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.ProviderIdentity,
            preview.CreatedAtUtc, preview.ExpiresAtUtc, preview.IsNoOp);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(preview.BindingDigest), Encoding.UTF8.GetBytes(expectedPreviewDigest)))
            throw new InvalidOperationException("Preview binding digest verification failed.");

        string ticketDigest = ComputeTicketDigest(
            preview.OperationId, preview.TargetModeGuid.Value, preview.Scope,
            preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.ProviderIdentity,
            preview.CreatedAtUtc, preview.ExpiresAtUtc, true, confirmationReference.Trim());

        return new PowerModeAuthorizationTicket(
            preview.OperationId, preview.TargetModeGuid.Value, preview.Scope,
            preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.ProviderIdentity,
            preview.CreatedAtUtc, preview.ExpiresAtUtc, true, confirmationReference.Trim(), ticketDigest);
    }

    public PowerModeRollbackAuthorization AuthorizeRollback(PowerModeMutationOutcome outcome, string confirmationReference, TimeSpan? ttl = null)
    {
        if (outcome is null || !outcome.RollbackAvailable || !outcome.OwnershipVerified || string.IsNullOrWhiteSpace(outcome.OperationId))
            throw new InvalidOperationException("Cannot authorize rollback for an outcome without verified WorkCtl ownership.");
        if (string.IsNullOrWhiteSpace(confirmationReference))
            throw new ArgumentException("Operator rollback confirmation reference is required.", nameof(confirmationReference));

        DateTimeOffset expiresAt = _utcNow().Add(ttl ?? _previewTtl);
        string digest = ComputeRollbackDigest(
            outcome.OperationId, outcome.ProviderIdentity,
            outcome.VerifiedAcModeGuid, outcome.VerifiedDcModeGuid,
            outcome.OriginalAcModeGuid, outcome.OriginalDcModeGuid,
            true, confirmationReference.Trim(), expiresAt);

        return new PowerModeRollbackAuthorization(
            outcome.OperationId, outcome.ProviderIdentity,
            outcome.VerifiedAcModeGuid, outcome.VerifiedDcModeGuid,
            outcome.OriginalAcModeGuid, outcome.OriginalDcModeGuid,
            true, confirmationReference.Trim(), expiresAt, digest);
    }

    public async Task<PowerModeMutationOutcome> ExecuteAsync(
        PowerModeMutationPreview preview,
        PowerModeAuthorizationTicket? authorization,
        CancellationToken ct = default)
    {
        bool simulated = !_provider.IsProductionProvider;
        string provId = _provider.ProviderIdentity;
        DateTimeOffset now = _utcNow();

        if (preview is null || !preview.Valid || !preview.TargetModeGuid.HasValue || !Enum.IsDefined(preview.Scope))
            return NotDispatched(preview, simulated, provId, preview?.Status ?? "INVALID_PREVIEW", preview?.Error ?? "invalid_preview");

        if (!string.Equals(preview.ProviderIdentity, provId, StringComparison.Ordinal))
            return NotDispatched(preview, simulated, provId, "AUTHORIZATION_BINDING_MISMATCH", "preview_provider_identity_mismatch");

        if (!_provider.IsSupportedRestorableMode(preview.TargetModeGuid))
            return NotDispatched(preview, simulated, provId, "UNSUPPORTED_TARGET_MODE", "unsupported_target_mode_guid");

        string expectedPreviewDigest = ComputePreviewDigest(
            preview.OperationId, preview.TargetModeGuid.Value, preview.Scope,
            preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.ProviderIdentity,
            preview.CreatedAtUtc, preview.ExpiresAtUtc, preview.IsNoOp);
        if (string.IsNullOrWhiteSpace(preview.OperationId) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(preview.BindingDigest ?? string.Empty), Encoding.UTF8.GetBytes(expectedPreviewDigest)))
            return NotDispatched(preview, simulated, provId, "FORGED_OR_TAMPERED_PREVIEW", "preview_binding_digest_invalid");

        if (now > preview.ExpiresAtUtc)
            return NotDispatched(preview, simulated, provId, "PREVIEW_EXPIRED", "preview_expired_before_execution");

        if (!preview.IsNoOp)
        {
            if (authorization is null || !authorization.OperatorConfirmed || string.IsNullOrWhiteSpace(authorization.ConfirmationReference))
                return NotDispatched(preview, simulated, provId, "AUTHORIZATION_REQUIRED", "operator_authorization_not_granted");

            if (!ValidateAuthorizationTicket(preview, authorization, now, out string? authErr))
                return NotDispatched(preview, simulated, provId, "AUTHORIZATION_BINDING_MISMATCH", authErr ?? "authorization_binding_invalid");
        }

        if (ct.IsCancellationRequested)
            return NotDispatched(preview, simulated, provId, "CANCELLED_BEFORE_DISPATCH", "cancelled_before_dispatch");

        if (_consumedOperations.ContainsKey(preview.OperationId))
            return NotDispatched(preview, simulated, provId, "OPERATION_REPLAY_REJECTED", "operation_id_already_consumed");

        PowerModeProviderReadResult recheck;
        try { recheck = await _provider.ReadCurrentStateAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            return NotDispatched(preview, simulated, provId, "CANCELLED_BEFORE_DISPATCH", "cancelled_during_revalidation");
        }
        catch (Exception ex)
        {
            return NotDispatched(preview, simulated, provId, "REVALIDATION_FAILED", $"revalidation_exception:{ex.GetType().Name}");
        }

        if (recheck.PolicyRestricted)
            return NotDispatched(preview, simulated, provId, "POLICY_RESTRICTED", recheck.Error ?? "policy_restricted", recheck);
        if (recheck.PermissionDenied)
            return NotDispatched(preview, simulated, provId, "PERMISSION_DENIED", recheck.Error ?? "permission_denied", recheck);
        if (!recheck.Success)
            return NotDispatched(preview, simulated, provId, "REVALIDATION_FAILED", recheck.Error ?? "fresh_state_revalidation_failed", recheck);

        bool requiredPresent = preview.Scope switch
        {
            PowerSupplyScope.Ac => recheck.AcModeGuid.HasValue && _provider.IsSupportedRestorableMode(recheck.AcModeGuid),
            PowerSupplyScope.Dc => recheck.DcModeGuid.HasValue && _provider.IsSupportedRestorableMode(recheck.DcModeGuid),
            PowerSupplyScope.Both => recheck.AcModeGuid.HasValue && recheck.DcModeGuid.HasValue
                && _provider.IsSupportedRestorableMode(recheck.AcModeGuid) && _provider.IsSupportedRestorableMode(recheck.DcModeGuid),
            _ => false
        };
        if (!requiredPresent)
            return NotDispatched(preview, simulated, provId, "REVALIDATION_FAILED", "revalidated_state_missing_or_unsupported", recheck);

        bool drifted = (preview.Scope is PowerSupplyScope.Ac or PowerSupplyScope.Both && recheck.AcModeGuid != preview.ObservedAcModeGuid)
                    || (preview.Scope is PowerSupplyScope.Dc or PowerSupplyScope.Both && recheck.DcModeGuid != preview.ObservedDcModeGuid);
        if (drifted)
            return NotDispatched(preview, simulated, provId, "STATE_CHANGED_AFTER_PREVIEW", "precondition_state_drift", recheck);

        if (!_consumedOperations.TryAdd(preview.OperationId, 0))
            return NotDispatched(preview, simulated, provId, "OPERATION_REPLAY_REJECTED", "operation_id_already_consumed", recheck);

        if (preview.IsNoOp)
        {
            return new PowerModeMutationOutcome(
                true, "NO_OP", simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                recheck.AcModeGuid, recheck.DcModeGuid, recheck.EffectivePowerMode,
                VerificationPassed: true, RollbackAvailable: false,
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.NotDispatched, OwnershipVerified: false);
        }

        if (ct.IsCancellationRequested)
            return NotDispatched(preview, simulated, provId, "CANCELLED_BEFORE_DISPATCH", "cancelled_before_native_dispatch", recheck);

        PowerModeProviderWriteResult writeRes;
        try { writeRes = await _provider.SetPowerModeAsync(preview.Scope, preview.TargetModeGuid.Value, ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            return await ReconcileAfterUncertainDispatchAsync(preview, simulated, provId, "CANCELLED_AFTER_DISPATCH", "operation_canceled_during_dispatch", null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var errMsg = $"provider_exception:{ex.GetType().Name}";
            var acEx = preview.Scope is PowerSupplyScope.Ac or PowerSupplyScope.Both
                ? new PowerModeScopeWriteResult(PowerSupplyScope.Ac, Attempted: true, Succeeded: false, UnknownOutcome: true, Error: errMsg) : null;
            var dcEx = preview.Scope is PowerSupplyScope.Dc or PowerSupplyScope.Both
                ? new PowerModeScopeWriteResult(PowerSupplyScope.Dc, Attempted: true, Succeeded: false, UnknownOutcome: true, Error: errMsg) : null;
            var exWrite = new PowerModeProviderWriteResult(false, UnknownOutcome: true, Error: errMsg, AcResult: acEx, DcResult: dcEx);
            return await ReconcileAfterUncertainDispatchAsync(preview, simulated, provId, "NATIVE_PROVIDER_EXCEPTION", errMsg, exWrite).ConfigureAwait(false);
        }

        if (writeRes.Cancelled && !writeRes.PartiallyApplied && writeRes.AcResult?.Attempted != true && writeRes.DcResult?.Attempted != true)
            return NotDispatched(preview, simulated, provId, "CANCELLED_BEFORE_DISPATCH", writeRes.Error ?? "cancelled_before_dispatch");

        if (writeRes.UnknownOutcome || writeRes.Cancelled || !writeRes.Success || writeRes.PartiallyApplied)
        {
            string status = writeRes.UnknownOutcome ? "UNKNOWN_NATIVE_OUTCOME"
                : writeRes.PartiallyApplied ? "PARTIALLY_APPLIED"
                : writeRes.Cancelled ? "CANCELLED_AFTER_DISPATCH"
                : writeRes.PolicyRestricted ? "POLICY_RESTRICTED"
                : writeRes.PermissionDenied ? "PERMISSION_DENIED"
                : "NATIVE_PROVIDER_FAILED";
            return await ReconcileAfterUncertainDispatchAsync(preview, simulated, provId, status, writeRes.Error ?? status.ToLowerInvariant(), writeRes).ConfigureAwait(false);
        }

        if (ct.IsCancellationRequested)
            return await ReconcileAfterUncertainDispatchAsync(preview, simulated, provId, "CANCELLED_AFTER_DISPATCH", "cancelled_before_post_verification", writeRes).ConfigureAwait(false);

        PowerModeProviderReadResult verified = await BoundedReconciliationReadAsync().ConfigureAwait(false);
        if (!verified.Success)
        {
            return new PowerModeMutationOutcome(
                false, "UNKNOWN_OUTCOME_VERIFICATION_UNAVAILABLE", simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                verified.AcModeGuid, verified.DcModeGuid, verified.EffectivePowerMode,
                VerificationPassed: false, RollbackAvailable: false,
                Error: verified.Error ?? "post_write_verification_unavailable",
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.UnknownOutcome, OwnershipVerified: false,
                AcWriteResult: writeRes.AcResult, DcWriteResult: writeRes.DcResult);
        }

        bool acMatchesTarget = verified.AcModeGuid == preview.TargetModeGuid;
        bool dcMatchesTarget = verified.DcModeGuid == preview.TargetModeGuid;
        bool matchesTarget = preview.Scope switch
        {
            PowerSupplyScope.Ac => acMatchesTarget,
            PowerSupplyScope.Dc => dcMatchesTarget,
            PowerSupplyScope.Both => acMatchesTarget && dcMatchesTarget,
            _ => false
        };

        if (matchesTarget)
        {
            return new PowerModeMutationOutcome(
                true, simulated ? "VERIFIED_CONTROLLED_SIMULATION" : "VERIFIED_APPLIED", simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                verified.AcModeGuid, verified.DcModeGuid, verified.EffectivePowerMode,
                VerificationPassed: true, RollbackAvailable: true,
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.AppliedVerified, OwnershipVerified: true,
                AcWriteResult: writeRes.AcResult, DcWriteResult: writeRes.DcResult);
        }

        bool stillOriginal = preview.Scope switch
        {
            PowerSupplyScope.Ac => verified.AcModeGuid == preview.ObservedAcModeGuid,
            PowerSupplyScope.Dc => verified.DcModeGuid == preview.ObservedDcModeGuid,
            PowerSupplyScope.Both => verified.AcModeGuid == preview.ObservedAcModeGuid && verified.DcModeGuid == preview.ObservedDcModeGuid,
            _ => false
        };
        if (stillOriginal)
        {
            return new PowerModeMutationOutcome(
                false, "NOT_APPLIED_VERIFIED", simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                verified.AcModeGuid, verified.DcModeGuid, verified.EffectivePowerMode,
                VerificationPassed: false, RollbackAvailable: false,
                Error: "post_mutation_reread_shows_original_unchanged",
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.NotAppliedVerified, OwnershipVerified: false,
                AcWriteResult: writeRes.AcResult, DcWriteResult: writeRes.DcResult);
        }

        bool partialApplied = preview.Scope == PowerSupplyScope.Both && (acMatchesTarget ^ dcMatchesTarget)
            && ((acMatchesTarget && verified.DcModeGuid == preview.ObservedDcModeGuid)
             || (dcMatchesTarget && verified.AcModeGuid == preview.ObservedAcModeGuid));
        if (partialApplied)
        {
            return new PowerModeMutationOutcome(
                false, "PARTIALLY_APPLIED", simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                verified.AcModeGuid, verified.DcModeGuid, verified.EffectivePowerMode,
                VerificationPassed: false, RollbackAvailable: true,
                Error: "both_scope_partially_applied",
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.PartiallyApplied, OwnershipVerified: true, PartiallyApplied: true,
                AcWriteResult: writeRes.AcResult, DcWriteResult: writeRes.DcResult);
        }

        return new PowerModeMutationOutcome(
            false, "EXTERNAL_CHANGE_DETECTED", simulated, preview.Scope,
            preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
            verified.AcModeGuid, verified.DcModeGuid, verified.EffectivePowerMode,
            VerificationPassed: false, RollbackAvailable: false,
            Error: "post_mutation_observed_unexpected_external_state_refusing_ownership",
            OperationId: preview.OperationId, ProviderIdentity: provId,
            OutcomeKind: PowerModeOutcomeKind.ExternalChangeDetected, OwnershipVerified: false,
            AcWriteResult: writeRes.AcResult, DcWriteResult: writeRes.DcResult);
    }

    public async Task<PowerModeRollbackOutcome> RollbackAsync(
        PowerModeMutationOutcome appliedOutcome,
        PowerModeRollbackAuthorization? rollbackAuthorization,
        CancellationToken ct = default)
    {
        if (appliedOutcome is null || !appliedOutcome.RollbackAvailable || !appliedOutcome.OwnershipVerified || !appliedOutcome.TargetModeGuid.HasValue)
            return new PowerModeRollbackOutcome(false, "ROLLBACK_NOT_AVAILABLE", false, appliedOutcome?.VerifiedAcModeGuid, appliedOutcome?.VerifiedDcModeGuid, null, null, null, null, "rollback_not_eligible_or_unowned", appliedOutcome?.OperationId ?? string.Empty, PowerModeOutcomeKind.NotDispatched);

        if (rollbackAuthorization is null || !rollbackAuthorization.OperatorConfirmed || string.IsNullOrWhiteSpace(rollbackAuthorization.ConfirmationReference))
            return new PowerModeRollbackOutcome(false, "ROLLBACK_AUTHORIZATION_REQUIRED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, null, null, null, null, "rollback_authorization_missing", appliedOutcome.OperationId, PowerModeOutcomeKind.NotDispatched);

        if (!ValidateRollbackAuthorization(appliedOutcome, rollbackAuthorization, _utcNow(), out string? authErr))
            return new PowerModeRollbackOutcome(false, "ROLLBACK_AUTHORIZATION_INVALID", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, null, null, null, null, authErr ?? "rollback_authorization_invalid", appliedOutcome.OperationId, PowerModeOutcomeKind.NotDispatched);

        if (ct.IsCancellationRequested)
            return new PowerModeRollbackOutcome(false, "CANCELLED_BEFORE_DISPATCH", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, null, null, null, null, "cancelled_before_rollback_dispatch", appliedOutcome.OperationId, PowerModeOutcomeKind.NotDispatched);

        bool needAc = appliedOutcome.Scope is PowerSupplyScope.Ac or PowerSupplyScope.Both
            && appliedOutcome.VerifiedAcModeGuid == appliedOutcome.TargetModeGuid
            && appliedOutcome.OriginalAcModeGuid != appliedOutcome.VerifiedAcModeGuid;
        bool needDc = appliedOutcome.Scope is PowerSupplyScope.Dc or PowerSupplyScope.Both
            && appliedOutcome.VerifiedDcModeGuid == appliedOutcome.TargetModeGuid
            && appliedOutcome.OriginalDcModeGuid != appliedOutcome.VerifiedDcModeGuid;

        if ((needAc && !_provider.IsSupportedRestorableMode(appliedOutcome.OriginalAcModeGuid))
         || (needDc && !_provider.IsSupportedRestorableMode(appliedOutcome.OriginalDcModeGuid)))
            return new PowerModeRollbackOutcome(false, "UNSUPPORTED_ORIGINAL_MODE", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, null, null, null, null, "original_mode_not_restorable", appliedOutcome.OperationId, PowerModeOutcomeKind.NotDispatched);

        PowerModeProviderReadResult current;
        try { current = await _provider.ReadCurrentStateAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            return new PowerModeRollbackOutcome(false, "CANCELLED_BEFORE_DISPATCH", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, null, null, null, null, "cancelled_during_rollback_precheck", appliedOutcome.OperationId, PowerModeOutcomeKind.NotDispatched);
        }
        catch (Exception ex)
        {
            return new PowerModeRollbackOutcome(false, "ROLLBACK_PRECHECK_FAILED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, null, null, null, null, $"rollback_precheck_exception:{ex.GetType().Name}", appliedOutcome.OperationId, PowerModeOutcomeKind.NotDispatched);
        }

        if (!current.Success)
            return new PowerModeRollbackOutcome(false, "ROLLBACK_PRECHECK_FAILED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, current.Error ?? "rollback_precheck_failed", appliedOutcome.OperationId, PowerModeOutcomeKind.NotDispatched);

        bool externalChange = (needAc && current.AcModeGuid != appliedOutcome.VerifiedAcModeGuid)
                           || (needDc && current.DcModeGuid != appliedOutcome.VerifiedDcModeGuid);
        if (externalChange)
        {
            return new PowerModeRollbackOutcome(false, "CONCURRENT_EXTERNAL_CHANGE_DETECTED", true,
                appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null,
                "Refusing to overwrite newer external power-mode change during rollback.", appliedOutcome.OperationId, PowerModeOutcomeKind.ExternalChangeDetected);
        }

        if (!_consumedRollbacks.TryAdd(appliedOutcome.OperationId, 0))
            return new PowerModeRollbackOutcome(false, "ROLLBACK_REPLAY_REJECTED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, "rollback_already_executed_for_operation", appliedOutcome.OperationId, PowerModeOutcomeKind.NotDispatched);

        PowerModeScopeWriteResult? acRb = null;
        PowerModeScopeWriteResult? dcRb = null;
        if (needAc && appliedOutcome.OriginalAcModeGuid.HasValue)
        {
            var r = await _provider.SetPowerModeAsync(PowerSupplyScope.Ac, appliedOutcome.OriginalAcModeGuid.Value, ct).ConfigureAwait(false);
            acRb = r.AcResult ?? new PowerModeScopeWriteResult(PowerSupplyScope.Ac, true, r.Success, PermissionDenied: r.PermissionDenied, PolicyRestricted: r.PolicyRestricted, Cancelled: r.Cancelled, UnknownOutcome: r.UnknownOutcome, Error: r.Error);
            if (!r.Success)
            {
                var rec = await BoundedReconciliationReadAsync().ConfigureAwait(false);
                return new PowerModeRollbackOutcome(false, "ROLLBACK_FAILED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, rec.AcModeGuid, rec.DcModeGuid, r.Error ?? "rollback_ac_failed", appliedOutcome.OperationId, PowerModeOutcomeKind.UnknownOutcome, AcRollbackResult: acRb);
            }
        }
        if (needDc && appliedOutcome.OriginalDcModeGuid.HasValue)
        {
            var r = await _provider.SetPowerModeAsync(PowerSupplyScope.Dc, appliedOutcome.OriginalDcModeGuid.Value, ct).ConfigureAwait(false);
            dcRb = r.DcResult ?? new PowerModeScopeWriteResult(PowerSupplyScope.Dc, true, r.Success, PermissionDenied: r.PermissionDenied, PolicyRestricted: r.PolicyRestricted, Cancelled: r.Cancelled, UnknownOutcome: r.UnknownOutcome, Error: r.Error);
            if (!r.Success)
            {
                var rec = await BoundedReconciliationReadAsync().ConfigureAwait(false);
                bool partialRb = needAc && acRb?.Succeeded == true;
                return new PowerModeRollbackOutcome(false, partialRb ? "ROLLBACK_PARTIALLY_APPLIED" : "ROLLBACK_FAILED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, rec.AcModeGuid, rec.DcModeGuid, r.Error ?? "rollback_dc_failed", appliedOutcome.OperationId, partialRb ? PowerModeOutcomeKind.PartiallyApplied : PowerModeOutcomeKind.UnknownOutcome, PartiallyRolledBack: partialRb, AcRollbackResult: acRb, DcRollbackResult: dcRb);
            }
        }

        PowerModeProviderReadResult after = await BoundedReconciliationReadAsync().ConfigureAwait(false);
        bool restored = after.Success
            && (!needAc || after.AcModeGuid == appliedOutcome.OriginalAcModeGuid)
            && (!needDc || after.DcModeGuid == appliedOutcome.OriginalDcModeGuid);

        return restored
            ? new PowerModeRollbackOutcome(true, "ROLLBACK_VERIFIED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, after.AcModeGuid, after.DcModeGuid, OperationId: appliedOutcome.OperationId, OutcomeKind: PowerModeOutcomeKind.AppliedVerified, AcRollbackResult: acRb, DcRollbackResult: dcRb)
            : new PowerModeRollbackOutcome(false, "ROLLBACK_VERIFICATION_FAILED", false, appliedOutcome.VerifiedAcModeGuid, appliedOutcome.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, after.AcModeGuid, after.DcModeGuid, after.Error ?? "rollback_reread_mismatch", appliedOutcome.OperationId, after.Success ? PowerModeOutcomeKind.ExternalChangeDetected : PowerModeOutcomeKind.UnknownOutcome, AcRollbackResult: acRb, DcRollbackResult: dcRb);
    }

    private async Task<PowerModeMutationOutcome> ReconcileAfterUncertainDispatchAsync(
        PowerModeMutationPreview preview, bool simulated, string provId, string status, string error, PowerModeProviderWriteResult? writeRes)
    {
        PowerModeProviderReadResult rec = await BoundedReconciliationReadAsync().ConfigureAwait(false);
        if (!rec.Success)
        {
            return new PowerModeMutationOutcome(
                false, status, simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                rec.AcModeGuid, rec.DcModeGuid, rec.EffectivePowerMode,
                VerificationPassed: false, RollbackAvailable: false, Error: error,
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.UnknownOutcome, OwnershipVerified: false,
                PartiallyApplied: writeRes?.PartiallyApplied == true,
                AcWriteResult: writeRes?.AcResult, DcWriteResult: writeRes?.DcResult);
        }

        bool acTarget = rec.AcModeGuid == preview.TargetModeGuid;
        bool dcTarget = rec.DcModeGuid == preview.TargetModeGuid;
        bool acOrig = rec.AcModeGuid == preview.ObservedAcModeGuid;
        bool dcOrig = rec.DcModeGuid == preview.ObservedDcModeGuid;

        bool allOrig = preview.Scope switch
        {
            PowerSupplyScope.Ac => acOrig,
            PowerSupplyScope.Dc => dcOrig,
            PowerSupplyScope.Both => acOrig && dcOrig,
            _ => false
        };
        if (allOrig)
        {
            return new PowerModeMutationOutcome(
                false, status, simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                rec.AcModeGuid, rec.DcModeGuid, rec.EffectivePowerMode,
                VerificationPassed: false, RollbackAvailable: false, Error: error,
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.NotAppliedVerified, OwnershipVerified: false,
                PartiallyApplied: false, AcWriteResult: writeRes?.AcResult, DcWriteResult: writeRes?.DcResult);
        }

        bool partialBoth = preview.Scope == PowerSupplyScope.Both && ((acTarget && dcOrig) || (dcTarget && acOrig));
        if (partialBoth)
        {
            return new PowerModeMutationOutcome(
                false, "PARTIALLY_APPLIED", simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                rec.AcModeGuid, rec.DcModeGuid, rec.EffectivePowerMode,
                VerificationPassed: false, RollbackAvailable: true, Error: error,
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.PartiallyApplied, OwnershipVerified: true,
                PartiallyApplied: true, AcWriteResult: writeRes?.AcResult, DcWriteResult: writeRes?.DcResult);
        }

        bool allTarget = preview.Scope switch
        {
            PowerSupplyScope.Ac => acTarget,
            PowerSupplyScope.Dc => dcTarget,
            PowerSupplyScope.Both => acTarget && dcTarget,
            _ => false
        };
        if (allTarget)
        {
            return new PowerModeMutationOutcome(
                false, status, simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                rec.AcModeGuid, rec.DcModeGuid, rec.EffectivePowerMode,
                VerificationPassed: false, RollbackAvailable: false, Error: error,
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.UnknownOutcome, OwnershipVerified: false,
                PartiallyApplied: false, AcWriteResult: writeRes?.AcResult, DcWriteResult: writeRes?.DcResult);
        }

        return new PowerModeMutationOutcome(
            false, "EXTERNAL_CHANGE_DETECTED", simulated, preview.Scope,
            preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
            rec.AcModeGuid, rec.DcModeGuid, rec.EffectivePowerMode,
            VerificationPassed: false, RollbackAvailable: false, Error: error,
            OperationId: preview.OperationId, ProviderIdentity: provId,
            OutcomeKind: PowerModeOutcomeKind.ExternalChangeDetected, OwnershipVerified: false,
            PartiallyApplied: writeRes?.PartiallyApplied == true,
            AcWriteResult: writeRes?.AcResult, DcWriteResult: writeRes?.DcResult);
    }

    private async Task<PowerModeProviderReadResult> BoundedReconciliationReadAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { return await _provider.ReadCurrentStateAsync(cts.Token).ConfigureAwait(false); }
        catch (Exception ex) { return new PowerModeProviderReadResult(false, null, null, null, Error: $"reconciliation_read_failed:{ex.GetType().Name}"); }
    }

    private static PowerModeMutationOutcome NotDispatched(
        PowerModeMutationPreview? preview, bool simulated, string provId, string status, string error, PowerModeProviderReadResult? rec = null) =>
        new(false, status, simulated, preview?.Scope ?? PowerSupplyScope.Ac,
            preview?.ObservedAcModeGuid, preview?.ObservedDcModeGuid, preview?.TargetModeGuid,
            rec?.AcModeGuid, rec?.DcModeGuid, rec?.EffectivePowerMode,
            VerificationPassed: false, RollbackAvailable: false, Error: error,
            OperationId: preview?.OperationId ?? string.Empty, ProviderIdentity: provId,
            OutcomeKind: PowerModeOutcomeKind.NotDispatched, OwnershipVerified: false);

    private bool ValidateAuthorizationTicket(PowerModeMutationPreview preview, PowerModeAuthorizationTicket ticket, DateTimeOffset now, out string? error)
    {
        error = null;
        if (!string.Equals(ticket.OperationId, preview.OperationId, StringComparison.Ordinal)) { error = "ticket_operation_id_mismatch"; return false; }
        if (ticket.TargetModeGuid != preview.TargetModeGuid) { error = "ticket_target_mode_mismatch"; return false; }
        if (ticket.Scope != preview.Scope) { error = "ticket_scope_mismatch"; return false; }
        if (ticket.ObservedAcModeGuid != preview.ObservedAcModeGuid || ticket.ObservedDcModeGuid != preview.ObservedDcModeGuid) { error = "ticket_original_state_mismatch"; return false; }
        if (!string.Equals(ticket.ProviderIdentity, preview.ProviderIdentity, StringComparison.Ordinal)) { error = "ticket_provider_mismatch"; return false; }
        if (ticket.PreviewCreatedAtUtc != preview.CreatedAtUtc || ticket.ExpiresAtUtc != preview.ExpiresAtUtc) { error = "ticket_timestamp_mismatch"; return false; }
        if (now > ticket.ExpiresAtUtc) { error = "ticket_expired"; return false; }
        string expected = ComputeTicketDigest(ticket.OperationId, ticket.TargetModeGuid, ticket.Scope, ticket.ObservedAcModeGuid, ticket.ObservedDcModeGuid, ticket.ProviderIdentity, ticket.PreviewCreatedAtUtc, ticket.ExpiresAtUtc, ticket.OperatorConfirmed, ticket.ConfirmationReference);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(ticket.TicketDigest ?? string.Empty), Encoding.UTF8.GetBytes(expected))) { error = "ticket_digest_invalid"; return false; }
        return true;
    }

    private bool ValidateRollbackAuthorization(PowerModeMutationOutcome outcome, PowerModeRollbackAuthorization auth, DateTimeOffset now, out string? error)
    {
        error = null;
        if (!string.Equals(auth.OperationId, outcome.OperationId, StringComparison.Ordinal)) { error = "rollback_operation_id_mismatch"; return false; }
        if (!string.Equals(auth.ProviderIdentity, outcome.ProviderIdentity, StringComparison.Ordinal)) { error = "rollback_provider_mismatch"; return false; }
        if (auth.ExpectedAppliedAcGuid != outcome.VerifiedAcModeGuid || auth.ExpectedAppliedDcGuid != outcome.VerifiedDcModeGuid) { error = "rollback_applied_state_mismatch"; return false; }
        if (auth.OriginalAcModeGuid != outcome.OriginalAcModeGuid || auth.OriginalDcModeGuid != outcome.OriginalDcModeGuid) { error = "rollback_original_state_mismatch"; return false; }
        if (now > auth.ExpiresAtUtc) { error = "rollback_authorization_expired"; return false; }
        string expected = ComputeRollbackDigest(auth.OperationId, auth.ProviderIdentity, auth.ExpectedAppliedAcGuid, auth.ExpectedAppliedDcGuid, auth.OriginalAcModeGuid, auth.OriginalDcModeGuid, auth.OperatorConfirmed, auth.ConfirmationReference, auth.ExpiresAtUtc);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(auth.TicketDigest ?? string.Empty), Encoding.UTF8.GetBytes(expected))) { error = "rollback_digest_invalid"; return false; }
        return true;
    }

    private string ComputePreviewDigest(string opId, Guid target, PowerSupplyScope scope, Guid? ac, Guid? dc, string prov, DateTimeOffset created, DateTimeOffset expires, bool isNoOp)
        => ComputeHmac($"preview|{opId}|{target:D}|{scope}|{ac?.ToString("D")}|{dc?.ToString("D")}|{prov}|{created.UtcTicks}|{expires.UtcTicks}|{isNoOp}");

    private string ComputeTicketDigest(string opId, Guid target, PowerSupplyScope scope, Guid? ac, Guid? dc, string prov, DateTimeOffset created, DateTimeOffset expires, bool confirmed, string confRef)
        => ComputeHmac($"auth|{opId}|{target:D}|{scope}|{ac?.ToString("D")}|{dc?.ToString("D")}|{prov}|{created.UtcTicks}|{expires.UtcTicks}|{confirmed}|{confRef}");

    private string ComputeRollbackDigest(string opId, string prov, Guid? expAc, Guid? expDc, Guid? origAc, Guid? origDc, bool confirmed, string confRef, DateTimeOffset expires)
        => ComputeHmac($"rollback|{opId}|{prov}|{expAc?.ToString("D")}|{expDc?.ToString("D")}|{origAc?.ToString("D")}|{origDc?.ToString("D")}|{confirmed}|{confRef}|{expires.UtcTicks}");

    private string ComputeHmac(string payload)
    {
        using var hmac = new HMACSHA256(_hmacKey);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }
}
