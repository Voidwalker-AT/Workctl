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
    string TicketDigest,
    PowerSupplyScope Scope = PowerSupplyScope.Ac,
    Guid? TargetModeGuid = null,
    string OutcomeKind = PowerModeOutcomeKind.AppliedVerified);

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
    public const string ReconciliationDeadlineSemantics = "COOPERATIVE_CANCELLATION_2000MS_NO_ABANDONED_NATIVE_THREADS";

    private sealed record AuthoritativeOperationRecord(
        string OperationId, string ProviderIdentity, PowerSupplyScope Scope, Guid TargetModeGuid,
        Guid? OriginalAcModeGuid, Guid? OriginalDcModeGuid, Guid? VerifiedAcModeGuid, Guid? VerifiedDcModeGuid,
        string OutcomeKind, bool OwnershipVerified, bool RollbackAvailable, DateTimeOffset RestorationWindowExpiresAtUtc,
        bool RollbackDispatched = false);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _consumedOperations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _consumedRollbacks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AuthoritativeOperationRecord> _authoritativeOperations = new(StringComparer.Ordinal);

    internal int TrackedConsumedOperationsCount => _consumedOperations.Count;
    internal int TrackedConsumedRollbacksCount => _consumedRollbacks.Count;
    internal int TrackedAuthoritativeOperationsCount => _authoritativeOperations.Count;

    private void PruneExpiredEntries(DateTimeOffset now)
    {
        foreach (var kv in _consumedOperations) if (now > kv.Value) _consumedOperations.TryRemove(kv.Key, out _);
        foreach (var kv in _consumedRollbacks) if (now > kv.Value) _consumedRollbacks.TryRemove(kv.Key, out _);
        foreach (var kv in _authoritativeOperations) if (now > kv.Value.RestorationWindowExpiresAtUtc) _authoritativeOperations.TryRemove(kv.Key, out _);
    }

    private void RecordAuthoritativeOutcome(PowerModeMutationOutcome outcome)
    {
        if (!outcome.OwnershipVerified || !outcome.RollbackAvailable || !outcome.TargetModeGuid.HasValue || string.IsNullOrWhiteSpace(outcome.OperationId)) return;
        DateTimeOffset now = _utcNow();
        PruneExpiredEntries(now);
        TimeSpan win = _previewTtl > TimeSpan.FromMinutes(10) ? _previewTtl : TimeSpan.FromMinutes(10);
        _authoritativeOperations[outcome.OperationId] = new AuthoritativeOperationRecord(
            outcome.OperationId, outcome.ProviderIdentity, outcome.Scope, outcome.TargetModeGuid.Value,
            outcome.OriginalAcModeGuid, outcome.OriginalDcModeGuid, outcome.VerifiedAcModeGuid, outcome.VerifiedDcModeGuid,
            outcome.OutcomeKind, outcome.OwnershipVerified, outcome.RollbackAvailable, now.Add(win));
    }

    private bool TryVerifyAuthoritativeOutcome(PowerModeMutationOutcome? outcome, out AuthoritativeOperationRecord? record, out string? error)
    {
        record = null; error = null;
        if (outcome is null || string.IsNullOrWhiteSpace(outcome.OperationId)) { error = "outcome_missing_or_empty_operation_id"; return false; }
        if (!_authoritativeOperations.TryGetValue(outcome.OperationId, out var rec)) { error = "unknown_or_unrecorded_operation_id"; return false; }
        if (_utcNow() > rec.RestorationWindowExpiresAtUtc) { error = "authoritative_restoration_window_expired"; return false; }
        if (rec.RollbackDispatched || _consumedRollbacks.ContainsKey(rec.OperationId)) { error = "rollback_already_consumed_for_operation"; return false; }
        if (!rec.OwnershipVerified || !rec.RollbackAvailable) { error = "authoritative_record_not_rollback_eligible"; return false; }
        if (!string.Equals(rec.ProviderIdentity, outcome.ProviderIdentity, StringComparison.Ordinal) || !string.Equals(rec.ProviderIdentity, _provider.ProviderIdentity, StringComparison.Ordinal)) { error = "authoritative_provider_mismatch"; return false; }
        if (rec.Scope != outcome.Scope || rec.TargetModeGuid != outcome.TargetModeGuid || rec.OriginalAcModeGuid != outcome.OriginalAcModeGuid || rec.OriginalDcModeGuid != outcome.OriginalDcModeGuid || rec.VerifiedAcModeGuid != outcome.VerifiedAcModeGuid || rec.VerifiedDcModeGuid != outcome.VerifiedDcModeGuid || !string.Equals(rec.OutcomeKind, outcome.OutcomeKind, StringComparison.Ordinal)) { error = "outcome_does_not_match_authoritative_record"; return false; }
        record = rec; return true;
    }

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
        if (string.IsNullOrWhiteSpace(confirmationReference))
            throw new ArgumentException("Operator rollback confirmation reference is required.", nameof(confirmationReference));
        if (!TryVerifyAuthoritativeOutcome(outcome, out AuthoritativeOperationRecord? rec, out string? err) || rec is null)
            throw new InvalidOperationException($"Cannot authorize rollback without an authoritative service-recorded owned outcome ({err ?? "unverified_outcome"}).");

        if (rec.RollbackDispatched || _consumedRollbacks.ContainsKey(rec.OperationId))
            throw new InvalidOperationException("Cannot authorize rollback for an operation whose rollback was already dispatched or consumed.");
        DateTimeOffset expiresAt = _utcNow().Add(ttl ?? _previewTtl);
        if (expiresAt > rec.RestorationWindowExpiresAtUtc)
            _authoritativeOperations[rec.OperationId] = rec with { RestorationWindowExpiresAtUtc = expiresAt };

        string digest = ComputeRollbackDigest(
            rec.OperationId, rec.ProviderIdentity, rec.VerifiedAcModeGuid, rec.VerifiedDcModeGuid,
            rec.OriginalAcModeGuid, rec.OriginalDcModeGuid, true, confirmationReference.Trim(), expiresAt,
            rec.Scope, rec.TargetModeGuid, rec.OutcomeKind);

        return new PowerModeRollbackAuthorization(
            rec.OperationId, rec.ProviderIdentity, rec.VerifiedAcModeGuid, rec.VerifiedDcModeGuid,
            rec.OriginalAcModeGuid, rec.OriginalDcModeGuid, true, confirmationReference.Trim(), expiresAt, digest,
            rec.Scope, rec.TargetModeGuid, rec.OutcomeKind);
    }

    public async Task<PowerModeMutationOutcome> ExecuteAsync(
        PowerModeMutationPreview preview,
        PowerModeAuthorizationTicket? authorization,
        CancellationToken ct = default,
        Func<bool>? isAcOnlineCheck = null)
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

        DateTimeOffset dispatchNow = _utcNow();
        PruneExpiredEntries(dispatchNow);
        if (dispatchNow > preview.ExpiresAtUtc || (!preview.IsNoOp && authorization is not null && dispatchNow > authorization.ExpiresAtUtc))
            return NotDispatched(preview, simulated, provId, "PREVIEW_EXPIRED", "authorization_expired_before_dispatch", recheck);
        if (ct.IsCancellationRequested)
            return NotDispatched(preview, simulated, provId, "CANCELLED_BEFORE_DISPATCH", "cancelled_before_native_dispatch", recheck);
        if (!_consumedOperations.TryAdd(preview.OperationId, preview.ExpiresAtUtc))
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

        if (preview.Scope is PowerSupplyScope.Ac or PowerSupplyScope.Both && isAcOnlineCheck is not null && !isAcOnlineCheck())
            return NotDispatched(preview, simulated, provId, "AC_SUPPLY_DISCONNECTED", "ac_supply_disconnected_before_native_dispatch", recheck);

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
            var appliedOutcome = new PowerModeMutationOutcome(
                true, simulated ? "VERIFIED_CONTROLLED_SIMULATION" : "VERIFIED_APPLIED", simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                verified.AcModeGuid, verified.DcModeGuid, verified.EffectivePowerMode,
                VerificationPassed: true, RollbackAvailable: true,
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.AppliedVerified, OwnershipVerified: true,
                AcWriteResult: writeRes.AcResult, DcWriteResult: writeRes.DcResult);
            RecordAuthoritativeOutcome(appliedOutcome);
            return appliedOutcome;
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
            var partialOutcome = new PowerModeMutationOutcome(
                false, "PARTIALLY_APPLIED", simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                verified.AcModeGuid, verified.DcModeGuid, verified.EffectivePowerMode,
                VerificationPassed: false, RollbackAvailable: true,
                Error: "both_scope_partially_applied",
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: PowerModeOutcomeKind.PartiallyApplied, OwnershipVerified: true, PartiallyApplied: true,
                AcWriteResult: writeRes.AcResult, DcWriteResult: writeRes.DcResult);
            RecordAuthoritativeOutcome(partialOutcome);
            return partialOutcome;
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
        DateTimeOffset now = _utcNow();
        PruneExpiredEntries(now);
        if (!TryVerifyAuthoritativeOutcome(appliedOutcome, out AuthoritativeOperationRecord? authRec, out string? recErr) || authRec is null)
            return new PowerModeRollbackOutcome(false, "ROLLBACK_NOT_AVAILABLE", false, appliedOutcome?.VerifiedAcModeGuid, appliedOutcome?.VerifiedDcModeGuid, null, null, null, null, recErr ?? "rollback_not_eligible_or_unowned", appliedOutcome?.OperationId ?? string.Empty, PowerModeOutcomeKind.NotDispatched);
        if (rollbackAuthorization is null || !rollbackAuthorization.OperatorConfirmed || string.IsNullOrWhiteSpace(rollbackAuthorization.ConfirmationReference))
            return new PowerModeRollbackOutcome(false, "ROLLBACK_AUTHORIZATION_REQUIRED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, null, null, null, null, "rollback_authorization_missing", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);
        if (!ValidateRollbackAuthorization(authRec, rollbackAuthorization, now, out string? authErr))
            return new PowerModeRollbackOutcome(false, "ROLLBACK_AUTHORIZATION_INVALID", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, null, null, null, null, authErr ?? "rollback_authorization_invalid", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);
        if (ct.IsCancellationRequested)
            return new PowerModeRollbackOutcome(false, "CANCELLED_BEFORE_DISPATCH", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, null, null, null, null, "cancelled_before_rollback_dispatch", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);
        if (_consumedRollbacks.ContainsKey(authRec.OperationId))
            return new PowerModeRollbackOutcome(false, "ROLLBACK_REPLAY_REJECTED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, null, null, null, null, "rollback_already_executed_for_operation", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);

        bool needAc = authRec.Scope is PowerSupplyScope.Ac or PowerSupplyScope.Both && authRec.VerifiedAcModeGuid == authRec.TargetModeGuid && authRec.OriginalAcModeGuid != authRec.VerifiedAcModeGuid;
        bool needDc = authRec.Scope is PowerSupplyScope.Dc or PowerSupplyScope.Both && authRec.VerifiedDcModeGuid == authRec.TargetModeGuid && authRec.OriginalDcModeGuid != authRec.VerifiedDcModeGuid;
        if ((needAc && !_provider.IsSupportedRestorableMode(authRec.OriginalAcModeGuid)) || (needDc && !_provider.IsSupportedRestorableMode(authRec.OriginalDcModeGuid)))
            return new PowerModeRollbackOutcome(false, "UNSUPPORTED_ORIGINAL_MODE", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, null, null, null, null, "original_mode_not_restorable", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);

        PowerModeProviderReadResult current;
        try { current = await _provider.ReadCurrentStateAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new PowerModeRollbackOutcome(false, "CANCELLED_BEFORE_DISPATCH", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, null, null, null, null, "cancelled_during_rollback_precheck", authRec.OperationId, PowerModeOutcomeKind.NotDispatched); }
        catch (Exception ex) { return new PowerModeRollbackOutcome(false, "ROLLBACK_PRECHECK_FAILED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, null, null, null, null, $"rollback_precheck_exception:{ex.GetType().Name}", authRec.OperationId, PowerModeOutcomeKind.NotDispatched); }

        if (current.PolicyRestricted) return new PowerModeRollbackOutcome(false, "POLICY_RESTRICTED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, current.Error ?? "rollback_precheck_policy_restricted", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);
        if (current.PermissionDenied) return new PowerModeRollbackOutcome(false, "PERMISSION_DENIED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, current.Error ?? "rollback_precheck_permission_denied", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);
        if (!current.Success) return new PowerModeRollbackOutcome(false, "ROLLBACK_PRECHECK_FAILED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, current.Error ?? "rollback_precheck_failed", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);

        if ((needAc && current.AcModeGuid != authRec.VerifiedAcModeGuid) || (needDc && current.DcModeGuid != authRec.VerifiedDcModeGuid))
            return new PowerModeRollbackOutcome(false, "CONCURRENT_EXTERNAL_CHANGE_DETECTED", true, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, "Refusing to overwrite newer external power-mode change during rollback.", authRec.OperationId, PowerModeOutcomeKind.ExternalChangeDetected);

        if (_utcNow() > rollbackAuthorization.ExpiresAtUtc)
            return new PowerModeRollbackOutcome(false, "ROLLBACK_AUTHORIZATION_EXPIRED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, "rollback_authorization_expired_before_dispatch", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);
        if (ct.IsCancellationRequested)
            return new PowerModeRollbackOutcome(false, "CANCELLED_BEFORE_DISPATCH", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, "cancelled_before_rollback_dispatch", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);
        DateTimeOffset terminalReplayUntil = rollbackAuthorization.ExpiresAtUtc > authRec.RestorationWindowExpiresAtUtc
            ? rollbackAuthorization.ExpiresAtUtc
            : authRec.RestorationWindowExpiresAtUtc;
        if (!_consumedRollbacks.TryAdd(authRec.OperationId, terminalReplayUntil))
            return new PowerModeRollbackOutcome(false, "ROLLBACK_REPLAY_REJECTED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, null, null, "rollback_already_executed_for_operation", authRec.OperationId, PowerModeOutcomeKind.NotDispatched);
        // PW-02: Terminal rollback ownership — invalidate authoritative rollback eligibility before dispatch so
        // expired rollback tickets, failed/uncertain/cancelled rollbacks, or external re-selection cannot replay.
        _authoritativeOperations[authRec.OperationId] = authRec with { RollbackAvailable = false, RollbackDispatched = true };

        PowerModeScopeWriteResult? acRb = null, dcRb = null;
        if (needAc && authRec.OriginalAcModeGuid.HasValue)
        {
            PowerModeProviderWriteResult r;
            try { r = await _provider.SetPowerModeAsync(PowerSupplyScope.Ac, authRec.OriginalAcModeGuid.Value, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                acRb = new(PowerSupplyScope.Ac, true, false, Cancelled: true, UnknownOutcome: true, Error: "rollback_ac_cancelled_during_dispatch");
                return await ReconcileRollbackAfterUncertainDispatchAsync(authRec, current, needAc, needDc, "CANCELLED_AFTER_DISPATCH", "rollback_ac_cancelled_during_dispatch", acRb, dcRb).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                string em = $"rollback_provider_exception:{ex.GetType().Name}";
                acRb = new(PowerSupplyScope.Ac, true, false, UnknownOutcome: true, Error: em);
                return await ReconcileRollbackAfterUncertainDispatchAsync(authRec, current, needAc, needDc, "ROLLBACK_PROVIDER_EXCEPTION", em, acRb, dcRb).ConfigureAwait(false);
            }
            acRb = r.AcResult ?? new(PowerSupplyScope.Ac, true, r.Success, PermissionDenied: r.PermissionDenied, PolicyRestricted: r.PolicyRestricted, Cancelled: r.Cancelled, UnknownOutcome: r.UnknownOutcome, Error: r.Error);
            if (!r.Success)
            {
                string st = r.UnknownOutcome ? "UNKNOWN_NATIVE_OUTCOME" : r.Cancelled ? "CANCELLED_AFTER_DISPATCH" : r.PolicyRestricted ? "POLICY_RESTRICTED" : r.PermissionDenied ? "PERMISSION_DENIED" : "ROLLBACK_FAILED";
                return await ReconcileRollbackAfterUncertainDispatchAsync(authRec, current, needAc, needDc, st, r.Error ?? "rollback_ac_failed", acRb, dcRb).ConfigureAwait(false);
            }
        }
        if (needDc && authRec.OriginalDcModeGuid.HasValue)
        {
            PowerModeProviderWriteResult r;
            try { r = await _provider.SetPowerModeAsync(PowerSupplyScope.Dc, authRec.OriginalDcModeGuid.Value, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                dcRb = new(PowerSupplyScope.Dc, true, false, Cancelled: true, UnknownOutcome: true, Error: "rollback_dc_cancelled_during_dispatch");
                return await ReconcileRollbackAfterUncertainDispatchAsync(authRec, current, needAc, needDc, "CANCELLED_AFTER_DISPATCH", "rollback_dc_cancelled_during_dispatch", acRb, dcRb).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                string em = $"rollback_provider_exception:{ex.GetType().Name}";
                dcRb = new(PowerSupplyScope.Dc, true, false, UnknownOutcome: true, Error: em);
                return await ReconcileRollbackAfterUncertainDispatchAsync(authRec, current, needAc, needDc, "ROLLBACK_PROVIDER_EXCEPTION", em, acRb, dcRb).ConfigureAwait(false);
            }
            dcRb = r.DcResult ?? new(PowerSupplyScope.Dc, true, r.Success, PermissionDenied: r.PermissionDenied, PolicyRestricted: r.PolicyRestricted, Cancelled: r.Cancelled, UnknownOutcome: r.UnknownOutcome, Error: r.Error);
            if (!r.Success)
            {
                string st = r.UnknownOutcome ? "UNKNOWN_NATIVE_OUTCOME" : r.Cancelled ? "CANCELLED_AFTER_DISPATCH" : r.PolicyRestricted ? "POLICY_RESTRICTED" : r.PermissionDenied ? "PERMISSION_DENIED" : "ROLLBACK_FAILED";
                return await ReconcileRollbackAfterUncertainDispatchAsync(authRec, current, needAc, needDc, st, r.Error ?? "rollback_dc_failed", acRb, dcRb).ConfigureAwait(false);
            }
        }
        if (ct.IsCancellationRequested)
            return await ReconcileRollbackAfterUncertainDispatchAsync(authRec, current, needAc, needDc, "CANCELLED_AFTER_DISPATCH", "rollback_cancelled_before_post_verification", acRb, dcRb).ConfigureAwait(false);

        PowerModeProviderReadResult after = await BoundedReconciliationReadAsync().ConfigureAwait(false);
        bool restored = after.Success && (!needAc || after.AcModeGuid == authRec.OriginalAcModeGuid) && (!needDc || after.DcModeGuid == authRec.OriginalDcModeGuid);
        return restored
            ? new PowerModeRollbackOutcome(true, "ROLLBACK_VERIFIED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, after.AcModeGuid, after.DcModeGuid, OperationId: authRec.OperationId, OutcomeKind: PowerModeOutcomeKind.AppliedVerified, AcRollbackResult: acRb, DcRollbackResult: dcRb)
            : new PowerModeRollbackOutcome(false, after.Success ? "ROLLBACK_VERIFICATION_FAILED" : "ROLLBACK_VERIFICATION_UNAVAILABLE", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, current.AcModeGuid, current.DcModeGuid, after.AcModeGuid, after.DcModeGuid, after.Error ?? "rollback_reread_mismatch", authRec.OperationId, after.Success ? PowerModeOutcomeKind.ExternalChangeDetected : PowerModeOutcomeKind.UnknownOutcome, AcRollbackResult: acRb, DcRollbackResult: dcRb);
    }

    private async Task<PowerModeRollbackOutcome> ReconcileRollbackAfterUncertainDispatchAsync(
        AuthoritativeOperationRecord authRec, PowerModeProviderReadResult precheck, bool needAc, bool needDc,
        string status, string error, PowerModeScopeWriteResult? acRb, PowerModeScopeWriteResult? dcRb)
    {
        PowerModeProviderReadResult rec = await BoundedReconciliationReadAsync().ConfigureAwait(false);
        bool partialRb = needAc && needDc && ((acRb?.Succeeded == true && dcRb?.Succeeded != true) || (dcRb?.Succeeded == true && acRb?.Succeeded != true));
        if (!rec.Success)
            return new PowerModeRollbackOutcome(false, status, false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, precheck.AcModeGuid, precheck.DcModeGuid, rec.AcModeGuid, rec.DcModeGuid, error, authRec.OperationId, PowerModeOutcomeKind.UnknownOutcome, PartiallyRolledBack: partialRb, AcRollbackResult: acRb, DcRollbackResult: dcRb);
        if ((!needAc || rec.AcModeGuid == authRec.VerifiedAcModeGuid) && (!needDc || rec.DcModeGuid == authRec.VerifiedDcModeGuid))
            return new PowerModeRollbackOutcome(false, status, false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, precheck.AcModeGuid, precheck.DcModeGuid, rec.AcModeGuid, rec.DcModeGuid, error, authRec.OperationId, PowerModeOutcomeKind.NotAppliedVerified, PartiallyRolledBack: false, AcRollbackResult: acRb, DcRollbackResult: dcRb);
        if ((!needAc || rec.AcModeGuid == authRec.OriginalAcModeGuid) && (!needDc || rec.DcModeGuid == authRec.OriginalDcModeGuid))
            return new PowerModeRollbackOutcome(false, status, false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, precheck.AcModeGuid, precheck.DcModeGuid, rec.AcModeGuid, rec.DcModeGuid, error, authRec.OperationId, PowerModeOutcomeKind.UnknownOutcome, PartiallyRolledBack: false, AcRollbackResult: acRb, DcRollbackResult: dcRb);
        if (partialRb && ((acRb?.Succeeded == true && rec.AcModeGuid == authRec.OriginalAcModeGuid) || (dcRb?.Succeeded == true && rec.DcModeGuid == authRec.OriginalDcModeGuid)))
            return new PowerModeRollbackOutcome(false, "ROLLBACK_PARTIALLY_APPLIED", false, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, precheck.AcModeGuid, precheck.DcModeGuid, rec.AcModeGuid, rec.DcModeGuid, error, authRec.OperationId, PowerModeOutcomeKind.PartiallyApplied, PartiallyRolledBack: true, AcRollbackResult: acRb, DcRollbackResult: dcRb);
        return new PowerModeRollbackOutcome(false, status, true, authRec.VerifiedAcModeGuid, authRec.VerifiedDcModeGuid, precheck.AcModeGuid, precheck.DcModeGuid, rec.AcModeGuid, rec.DcModeGuid, error, authRec.OperationId, PowerModeOutcomeKind.ExternalChangeDetected, PartiallyRolledBack: partialRb, AcRollbackResult: acRb, DcRollbackResult: dcRb);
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

        bool acConfirmed = writeRes?.AcResult?.Attempted == true && writeRes.AcResult.Succeeded;
        bool dcConfirmed = writeRes?.DcResult?.Attempted == true && writeRes.DcResult.Succeeded;
        bool partialBoth = preview.Scope == PowerSupplyScope.Both && ((acTarget && dcOrig) || (dcTarget && acOrig));
        if (partialBoth)
        {
            bool confirmedOwn = (acTarget && dcOrig && acConfirmed) || (dcTarget && acOrig && dcConfirmed);
            var po = new PowerModeMutationOutcome(
                false, confirmedOwn ? "PARTIALLY_APPLIED" : status, simulated, preview.Scope,
                preview.ObservedAcModeGuid, preview.ObservedDcModeGuid, preview.TargetModeGuid,
                rec.AcModeGuid, rec.DcModeGuid, rec.EffectivePowerMode,
                VerificationPassed: false, RollbackAvailable: confirmedOwn, Error: error,
                OperationId: preview.OperationId, ProviderIdentity: provId,
                OutcomeKind: confirmedOwn ? PowerModeOutcomeKind.PartiallyApplied : PowerModeOutcomeKind.UnknownOutcome,
                OwnershipVerified: confirmedOwn, PartiallyApplied: confirmedOwn,
                AcWriteResult: writeRes?.AcResult, DcWriteResult: writeRes?.DcResult);
            if (confirmedOwn) RecordAuthoritativeOutcome(po);
            return po;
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

    private bool ValidateRollbackAuthorization(AuthoritativeOperationRecord rec, PowerModeRollbackAuthorization auth, DateTimeOffset now, out string? error)
    {
        error = null;
        if (!string.Equals(auth.OperationId, rec.OperationId, StringComparison.Ordinal)) { error = "rollback_operation_id_mismatch"; return false; }
        if (!string.Equals(auth.ProviderIdentity, rec.ProviderIdentity, StringComparison.Ordinal)) { error = "rollback_provider_mismatch"; return false; }
        if (auth.Scope != rec.Scope) { error = "rollback_scope_mismatch"; return false; }
        if (auth.TargetModeGuid != rec.TargetModeGuid) { error = "rollback_target_mismatch"; return false; }
        if (!string.Equals(auth.OutcomeKind, rec.OutcomeKind, StringComparison.Ordinal)) { error = "rollback_outcome_kind_mismatch"; return false; }
        if (auth.ExpectedAppliedAcGuid != rec.VerifiedAcModeGuid || auth.ExpectedAppliedDcGuid != rec.VerifiedDcModeGuid) { error = "rollback_applied_state_mismatch"; return false; }
        if (auth.OriginalAcModeGuid != rec.OriginalAcModeGuid || auth.OriginalDcModeGuid != rec.OriginalDcModeGuid) { error = "rollback_original_state_mismatch"; return false; }
        if (now > auth.ExpiresAtUtc) { error = "rollback_authorization_expired"; return false; }
        string expected = ComputeRollbackDigest(auth.OperationId, auth.ProviderIdentity, auth.ExpectedAppliedAcGuid, auth.ExpectedAppliedDcGuid, auth.OriginalAcModeGuid, auth.OriginalDcModeGuid, auth.OperatorConfirmed, auth.ConfirmationReference, auth.ExpiresAtUtc, auth.Scope, auth.TargetModeGuid, auth.OutcomeKind);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(auth.TicketDigest ?? string.Empty), Encoding.UTF8.GetBytes(expected))) { error = "rollback_digest_invalid"; return false; }
        return true;
    }

    private string ComputePreviewDigest(string opId, Guid target, PowerSupplyScope scope, Guid? ac, Guid? dc, string prov, DateTimeOffset created, DateTimeOffset expires, bool isNoOp)
        => ComputeHmac($"preview|{opId}|{target:D}|{scope}|{ac?.ToString("D")}|{dc?.ToString("D")}|{prov}|{created.UtcTicks}|{expires.UtcTicks}|{isNoOp}");

    private string ComputeTicketDigest(string opId, Guid target, PowerSupplyScope scope, Guid? ac, Guid? dc, string prov, DateTimeOffset created, DateTimeOffset expires, bool confirmed, string confRef)
        => ComputeHmac($"auth|{opId}|{target:D}|{scope}|{ac?.ToString("D")}|{dc?.ToString("D")}|{prov}|{created.UtcTicks}|{expires.UtcTicks}|{confirmed}|{confRef}");

    private string ComputeRollbackDigest(string opId, string prov, Guid? expAc, Guid? expDc, Guid? origAc, Guid? origDc, bool confirmed, string confRef, DateTimeOffset expires, PowerSupplyScope scope, Guid? target, string outcomeKind)
        => ComputeHmac($"rollback|{opId}|{prov}|{scope}|{target?.ToString("D")}|{outcomeKind}|{expAc?.ToString("D")}|{expDc?.ToString("D")}|{origAc?.ToString("D")}|{origDc?.ToString("D")}|{confirmed}|{confRef}|{expires.UtcTicks}");

    private string ComputeHmac(string payload)
    {
        using var hmac = new HMACSHA256(_hmacKey);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }
}
