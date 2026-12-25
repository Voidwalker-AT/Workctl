using WorkCtlNext.Observability;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

public sealed partial class SystemMutationService
{
    public const string SchemaVersion = "1.1";
    public const string StandardUserCallerBoundary = "standard_user_only_sc3_1";
    private static readonly TimeSpan DefaultExitWaitTimeout = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> ProtectedInfrastructureNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression",
        "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso",
        "svchost", "dwm", "fontdrvhost", "sihost", "explorer", "ctfmon",
        "MsMpEng", "NisSrv", "SecurityHealthService", "SearchIndexer", "spoolsv"
    };

    private readonly INativeProcessControlBackend _backend;
    private readonly WorkCtlTelemetryLogger? _auditLogger;
    private readonly TimeSpan _exitWaitTimeout;
    private readonly MutationApprovalStore _approvalStore;

    public SystemMutationService(
        INativeProcessControlBackend? backend = null,
        WorkCtlTelemetryLogger? auditLogger = null,
        TimeSpan? exitWaitTimeout = null,
        MutationApprovalStore? approvalStore = null)
    {
        _backend = backend ?? new Win32NativeProcessControlBackend();
        _auditLogger = auditLogger;
        _exitWaitTimeout = exitWaitTimeout ?? DefaultExitWaitTimeout;
        _approvalStore = approvalStore ?? new MutationApprovalStore();
    }

    public MutationApprovalStore ApprovalStore => _approvalStore;

    public static ProtectedProcessDecision EvaluateProtectedProcessPolicy(
        AuthoritativeProcessIdentity target,
        CallerIdentitySnapshot caller,
        NativeServiceInventorySnapshot serviceInventory)
    {
        // SC31-03: Explicit standard-user caller boundary. Elevated callers are rejected on all SC.3/SC.3.1
        // mutation paths; administrator operations are deferred to the future SC.4 brokered elevation contract.
        if (!caller.ElevationVerified)
            return new ProtectedProcessDecision(false, "CALLER_ELEVATION_UNKNOWN",
                "Caller elevation status could not be verified; failing closed for standard-user mutation safety.", "caller_boundary", FailClosed: true);

        if (caller.IsElevated)
            return new ProtectedProcessDecision(false, "ELEVATED_CALLER_DISALLOWED_IN_SC3",
                "SC.3/SC.3.1 mutations are restricted to standard-user callers. Elevated/administrator operations are rejected here and deferred to the future SC.4 brokered elevation boundary.", "caller_boundary", FailClosed: true);

        // SC31-02: Incomplete caller ancestry fails closed so self/ancestor processes can never be targeted.
        if (!caller.AncestryComplete)
            return new ProtectedProcessDecision(false, "CALLER_ANCESTRY_INCOMPLETE",
                $"Caller process ancestry could not be verified ({caller.AncestryError ?? "unknown_error"}); failing closed to protect WorkCtl and its parent chain.", "self_or_ancestor", FailClosed: true);

        if (target.Pid <= 4)
            return new ProtectedProcessDecision(false, "PROTECTED_SYSTEM_PID",
                $"PID {target.Pid} is a core Windows kernel/idle process and cannot be mutated.", "kernel", FailClosed: true);

        if (target.Pid == caller.CurrentPid || caller.AncestorPids.Contains(target.Pid))
            return new ProtectedProcessDecision(false, "PROTECTED_SELF_OR_ANCESTOR",
                $"PID {target.Pid} is the active WorkCtl process or one of its ancestors and cannot be mutated.", "self_or_ancestor", FailClosed: true);

        // SC31-02: Unknown protection attributes fail closed for mutations (read-only inspect remains unaffected).
        if (!target.IsCritical.HasValue)
            return new ProtectedProcessDecision(false, "TARGET_CRITICAL_STATUS_UNKNOWN",
                $"PID {target.Pid} critical-process status could not be verified; failing closed.", "critical", FailClosed: true);

        if (target.IsCritical.Value)
            return new ProtectedProcessDecision(false, "PROTECTED_CRITICAL_PROCESS",
                $"PID {target.Pid} is marked as a Windows critical process and cannot be mutated.", "critical", FailClosed: true);

        if (!target.ProtectionLevel.HasValue)
            return new ProtectedProcessDecision(false, "TARGET_PROTECTION_LEVEL_UNKNOWN",
                $"PID {target.Pid} PPL/protection level could not be verified; failing closed.", "ppl", FailClosed: true);

        if (target.ProtectionLevel.Value > 0)
            return new ProtectedProcessDecision(false, "PROTECTED_PPL_PROCESS",
                $"PID {target.Pid} is a Protected / PPL process (level {target.ProtectionLevel}) and cannot be mutated.", "ppl", FailClosed: true);

        if (!target.SessionId.HasValue || target.SessionId.Value == 0 || caller.SessionId <= 0 || target.SessionId.Value != caller.SessionId)
            return new ProtectedProcessDecision(false, "PROTECTED_CROSS_SESSION",
                $"PID {target.Pid} runs in session {target.SessionId?.ToString() ?? "unknown"} (caller session {caller.SessionId}); Session 0 and cross-session processes are blocked.", "session", FailClosed: true);

        if (!target.IsElevated.HasValue)
            return new ProtectedProcessDecision(false, "TARGET_ELEVATION_STATUS_UNKNOWN",
                $"PID {target.Pid} elevation status could not be verified; failing closed.", "elevation", FailClosed: true);

        if (target.IsElevated.Value)
            return new ProtectedProcessDecision(false, "PROTECTED_ELEVATED_TARGET",
                $"PID {target.Pid} is elevated while caller is standard_user; standard-user mutations cannot target elevated processes.", "elevation", FailClosed: true);

        if (string.IsNullOrWhiteSpace(target.OwnerSid) || string.IsNullOrWhiteSpace(caller.UserSid) ||
            !string.Equals(target.OwnerSid, caller.UserSid, StringComparison.OrdinalIgnoreCase))
            return new ProtectedProcessDecision(false, "PROTECTED_CROSS_USER_OR_UNKNOWN_OWNER",
                $"PID {target.Pid} owner SID could not be verified as matching the current user; failing closed.", "owner_sid", FailClosed: true);

        if (!string.IsNullOrWhiteSpace(target.Name) && ProtectedInfrastructureNames.Contains(target.Name))
            return new ProtectedProcessDecision(false, "PROTECTED_SYSTEM_INFRASTRUCTURE",
                $"Process '{target.Name}' (PID {target.Pid}) is protected Windows infrastructure and cannot be mutated.", "infrastructure", FailClosed: true);

        if (!serviceInventory.IsComplete)
            return new ProtectedProcessDecision(false, "SERVICE_INVENTORY_INCOMPLETE",
                $"Windows Service Control Manager inventory is incomplete ({serviceInventory.Error ?? "unknown_error"}); failing closed to avoid mutating a Windows service host.", "service_host", FailClosed: true);

        if (target.IsServiceHost || target.ServiceNames.Count > 0)
            return new ProtectedProcessDecision(false, "PROTECTED_SERVICE_HOST",
                $"PID {target.Pid} hosts active Windows service(s): {string.Join(", ", target.ServiceNames.Take(5))}. Service management is out of SC.3/SC.3.1 scope.", "service_host", FailClosed: true);

        return new ProtectedProcessDecision(true, "ALLOWED_STANDARD_USER_TARGET",
            $"PID {target.Pid} passed handle-verified identity, standard-user caller boundary, and fail-closed protected-process policy checks.", "standard_user", FailClosed: false);
    }

    private static AuthoritativeProcessIdentity BuildIdentity(NativeProcessHandleInspection insp, NativeServiceInventorySnapshot svcInv)
    {
        var hostedServices = svcInv.Services
            .Where(s => s.ProcessId.HasValue && s.ProcessId.Value == insp.Pid)
            .Select(s => s.ServiceName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        DateTimeOffset? createdUtc = insp.CreationTimeUtcTicks is > 0
            ? new DateTimeOffset(insp.CreationTimeUtcTicks.Value, TimeSpan.Zero)
            : null;

        return new AuthoritativeProcessIdentity(
            Pid: insp.Pid,
            CreationTimeUtcTicks: insp.CreationTimeUtcTicks,
            CreationTimeUtc: createdUtc,
            Name: insp.Name,
            ExecutablePath: insp.ExecutablePath,
            SessionId: insp.SessionId,
            OwnerSid: insp.OwnerSid,
            IsElevated: insp.IsElevated,
            IsCritical: insp.IsCritical,
            ProtectionLevel: insp.ProtectionLevel,
            IsServiceHost: hostedServices.Count > 0,
            ServiceNames: hostedServices,
            PriorityClass: insp.PriorityClass,
            HandleVerified: insp.Handle is not null && insp.Handle.IsValid && insp.CreationTimeUtcTicks is > 0,
            Provenance: "Win32HandleVerified");
    }

    private static ProcessMutationResult BuildCancelledProcessResult(
        string actionName, string mode, string authId, int pid, long? expectedTicks, string? prio,
        AuthoritativeProcessIdentity identity, ProtectedProcessDecision policy, long elapsedMs, DateTimeOffset now,
        string? approvalId = null, string? expectedCurrentPriority = null)
    {
        var auth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedTicks, null, null, null, null, prio,
            actionName == "proc.kill", false, now, null, approvalId, null, null, StandardUserCallerBoundary, expectedCurrentPriority);
        return new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Cancelled, false, false, identity, policy, auth,
            identity.PriorityClass, null, null, null, null, false, "CANCELLED",
            $"Operation '{actionName}' on PID {pid} was cancelled before mutation.", elapsedMs, now);
    }

    private void EmitAudit(string action, string mode, string status, bool mutated, int? pid, long? ticks, int? port,
        string? policyReason, string? errorCode, long elapsedMs, string? approvalId = null)
    {
        if (_auditLogger is null) return;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["action"] = action,
            ["mode"] = mode,
            ["status"] = status,
            ["mutated"] = mutated ? "true" : "false",
            ["elapsed_ms"] = elapsedMs.ToString(),
            ["caller_boundary"] = StandardUserCallerBoundary
        };
        if (pid.HasValue) fields["pid"] = pid.Value.ToString();
        if (ticks.HasValue) fields["creation_ticks"] = ticks.Value.ToString();
        if (port.HasValue) fields["port"] = port.Value.ToString();
        if (!string.IsNullOrWhiteSpace(approvalId)) fields["approval_id"] = approvalId;
        if (!string.IsNullOrWhiteSpace(policyReason)) fields["policy_reason"] = policyReason;
        if (!string.IsNullOrWhiteSpace(errorCode)) fields["error_code"] = errorCode;

        _auditLogger.Emit(
            component: "SystemMutationService",
            category: TelemetryCategory.EssentialDiagnostics,
            severity: mutated ? DiagnosticSeverity.Warning : DiagnosticSeverity.Info,
            eventName: $"sc3.{action}",
            outcome: status,
            durationMs: elapsedMs,
            errorClassification: errorCode,
            metadata: fields);
    }
}
