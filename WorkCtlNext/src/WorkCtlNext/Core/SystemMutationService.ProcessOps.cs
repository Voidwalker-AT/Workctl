using System.Diagnostics;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

public sealed partial class SystemMutationService
{
    public Task<ProcessMutationResult> ExecuteProcStopAsync(
        int pid,
        bool confirmed,
        bool dryRun,
        long? expectedCreationTicks,
        CancellationToken cancellationToken,
        string? approvalId = null,
        string? approvalToken = null)
        => ExecuteProcessLifecycleAsync(
            NativeMutationActionKind.ProcStop, pid, confirmed, dryRun, expectedCreationTicks,
            approvalId, approvalToken, cancellationToken);

    public Task<ProcessMutationResult> ExecuteProcKillAsync(
        int pid,
        bool confirmed,
        bool dryRun,
        long? expectedCreationTicks,
        CancellationToken cancellationToken,
        string? approvalId = null,
        string? approvalToken = null)
        => ExecuteProcessLifecycleAsync(
            NativeMutationActionKind.ProcKill, pid, confirmed, dryRun, expectedCreationTicks,
            approvalId, approvalToken, cancellationToken);

    public Task<ProcessMutationResult> ExecuteProcPriorityAsync(
        int pid,
        string? requestedPriority,
        bool confirmed,
        bool dryRun,
        long? expectedCreationTicks,
        CancellationToken cancellationToken,
        string? approvalId = null,
        string? approvalToken = null,
        string? expectedCurrentPriority = null)
    {
        var sw = Stopwatch.StartNew();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool isInspectOnly = string.IsNullOrWhiteSpace(requestedPriority);
        string actionName = isInspectOnly ? "proc.priority.inspect" : "proc.priority.set";
        string mode = isInspectOnly ? "READ_ONLY" : (dryRun ? "DRY_RUN" : (confirmed ? "CONFIRMED" : "PREVIEW"));
        string authId = $"auth-{Guid.NewGuid():N}"[..17];
        string? canonicalExpectedCurrent = null;

        if (!isInspectOnly)
        {
            if (Win32ProcessControlInterop.IsDisallowedHighPriorityName(requestedPriority))
            {
                var rejAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, false, now, null, approvalId, null, null, StandardUserCallerBoundary, expectedCurrentPriority);
                var rej = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, dryRun, null,
                    new ProtectedProcessDecision(false, "PRIORITY_LEVEL_DISALLOWED", $"Priority '{requestedPriority}' is disallowed in SC.3/SC.3.1 standard-user control. Allowed: Idle, BelowNormal, Normal, AboveNormal.", "priority_policy", FailClosed: true),
                    rejAuth, null, null, null, null, null, null, "PRIORITY_LEVEL_DISALLOWED",
                    $"Priority level '{requestedPriority}' is rejected. Allowed levels: Idle, BelowNormal, Normal, AboveNormal.", sw.ElapsedMilliseconds, now);
                EmitAudit(actionName, mode, rej.Status, false, pid, expectedCreationTicks, null, "PRIORITY_LEVEL_DISALLOWED", rej.ErrorCode, sw.ElapsedMilliseconds, approvalId);
                return Task.FromResult(rej);
            }

            if (!Win32ProcessControlInterop.TryMapAllowedPriorityNameToWin32(requestedPriority, out string canonicalPri, out _))
            {
                var invAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, false, now, null, approvalId, null, null, StandardUserCallerBoundary, expectedCurrentPriority);
                var inv = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Failed, false, dryRun, null, null, invAuth,
                    null, null, null, null, null, null, "INVALID_PRIORITY_LEVEL",
                    $"Unknown priority level '{requestedPriority}'. Allowed: Idle, BelowNormal, Normal, AboveNormal.", sw.ElapsedMilliseconds, now);
                EmitAudit(actionName, mode, inv.Status, false, pid, expectedCreationTicks, null, null, inv.ErrorCode, sw.ElapsedMilliseconds, approvalId);
                return Task.FromResult(inv);
            }
            requestedPriority = canonicalPri;

            if (!string.IsNullOrWhiteSpace(expectedCurrentPriority))
            {
                canonicalExpectedCurrent = Win32ProcessControlInterop.TryMapAllowedPriorityNameToWin32(expectedCurrentPriority, out string canonicalExp, out _)
                    ? canonicalExp
                    : expectedCurrentPriority.Trim();
            }

            if (confirmed && !dryRun)
            {
                if (!expectedCreationTicks.HasValue || expectedCreationTicks.Value <= 0)
                {
                    var reqAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, false, now, null, approvalId, null, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
                    var fail = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, false, null, null, reqAuth,
                        null, null, null, null, null, null, "CONFIRMATION_IDENTITY_REQUIRED",
                        "Bare --confirm is rejected. Provide --expected-creation-ticks, --approval-id, and --approval-token from preview output.", sw.ElapsedMilliseconds, now);
                    EmitAudit(actionName, mode, fail.Status, false, pid, expectedCreationTicks, null, null, fail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
                    return Task.FromResult(fail);
                }

                if (string.IsNullOrWhiteSpace(approvalId) || string.IsNullOrWhiteSpace(approvalToken))
                {
                    var reqAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, false, now, null, approvalId, null, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
                    var fail = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, false, null, null, reqAuth,
                        null, null, null, null, null, null, "APPROVAL_REQUIRED",
                        "Confirmed priority mutation requires --approval-id and --approval-token issued by preview.", sw.ElapsedMilliseconds, now);
                    EmitAudit(actionName, mode, fail.Status, false, pid, expectedCreationTicks, null, null, fail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
                    return Task.FromResult(fail);
                }
            }
        }

        ProcessControlAccess access = (!isInspectOnly && confirmed && !dryRun)
            ? ProcessControlAccess.SetPriority
            : ProcessControlAccess.QueryLimitedAndSync;

        using NativeProcessHandleInspection insp = _backend.OpenAndInspectProcess(pid, access);
        if (insp.NotFound || insp.Handle is null || !insp.Handle.IsValid)
        {
            string status = insp.AccessDenied ? NativeMutationStatus.Blocked : NativeMutationStatus.NotFound;
            string errCode = insp.AccessDenied ? "ACCESS_DENIED" : "PROCESS_NOT_FOUND";
            var missAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, false, now, null, approvalId, null, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
            var miss = new ProcessMutationResult(SchemaVersion, actionName, mode, status, false, dryRun, null, null, missAuth,
                null, null, null, null, null, null, errCode,
                insp.AccessDenied ? $"Access denied opening PID {pid} ({insp.ErrorMessage})." : $"Process PID {pid} was not found ({insp.ErrorMessage}).",
                sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, miss.Status, false, pid, expectedCreationTicks, null, null, errCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(miss);
        }

        CallerIdentitySnapshot caller = _backend.GetCallerIdentity();
        NativeServiceInventorySnapshot svcInv = _backend.EnumerateServiceInventory();
        AuthoritativeProcessIdentity identity = BuildIdentity(insp, svcInv);

        if (isInspectOnly)
        {
            var roAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, identity.CreationTimeUtcTicks, null, null, null, null, null, false, false, now, null, null, null, null, StandardUserCallerBoundary);
            var roRes = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.ReadOnly, false, false, identity, null, roAuth,
                identity.PriorityClass, identity.PriorityClass, null, null, null, null, null,
                $"PID {pid} ({identity.Name ?? "unknown"}) current priority class is {identity.PriorityClass ?? "Unknown"}.",
                sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, roRes.Status, false, pid, identity.CreationTimeUtcTicks, null, null, null, sw.ElapsedMilliseconds);
            return Task.FromResult(roRes);
        }

        ProtectedProcessDecision policy = EvaluateProtectedProcessPolicy(identity, caller, svcInv);
        if (!policy.Allowed)
        {
            var blkAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, false, now, null, approvalId, null, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
            var blk = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, dryRun, identity, policy, blkAuth,
                identity.PriorityClass, null, null, null, null, null, policy.ReasonCode, policy.ReasonMessage, sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, blk.Status, false, pid, identity.CreationTimeUtcTicks, null, policy.ReasonCode, policy.ReasonCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(blk);
        }

        if (!identity.CreationTimeUtcTicks.HasValue || identity.CreationTimeUtcTicks.Value <= 0)
        {
            var idAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, false, now, null, approvalId, null, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
            var idFail = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, dryRun, identity, policy, idAuth,
                identity.PriorityClass, null, null, null, null, null, "PROCESS_CREATION_TIME_UNAVAILABLE",
                $"Process PID {pid} creation timestamp could not be verified on handle; failing closed.", sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, idFail.Status, false, pid, null, null, policy.ReasonCode, idFail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(idFail);
        }

        if (dryRun || !confirmed)
        {
            string status = dryRun ? NativeMutationStatus.DryRunOnly : NativeMutationStatus.PreviewOnly;
            IssuedMutationApproval? issued = null;
            string? confirmHint = null;

            if (!dryRun)
            {
                var scope = new MutationApprovalScope(
                    actionName, pid, identity.CreationTimeUtcTicks.Value, null, null, null, null, null,
                    requestedPriority, identity.PriorityClass, canonicalExpectedCurrent, false, caller.UserSid, caller.SessionId);

                (issued, string? issueErrCode, string? issueErrMsg) = _approvalStore.IssueApproval(scope);
                if (issued is null)
                {
                    var errAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, identity.CreationTimeUtcTicks, null, null, null, null, requestedPriority, false, false, now, null, null, null, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
                    var errRes = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, false, identity, policy, errAuth,
                        identity.PriorityClass, null, null, null, null, null, issueErrCode ?? "APPROVAL_ISSUE_FAILED",
                        issueErrMsg ?? "Failed to issue mutation approval.", sw.ElapsedMilliseconds, now);
                    EmitAudit(actionName, mode, errRes.Status, false, pid, identity.CreationTimeUtcTicks, null, policy.ReasonCode, errRes.ErrorCode, sw.ElapsedMilliseconds);
                    return Task.FromResult(errRes);
                }

                string expCurFlag = !string.IsNullOrWhiteSpace(canonicalExpectedCurrent) ? $" --expected-current-priority {canonicalExpectedCurrent}" : "";
                confirmHint = $"workctl proc priority {pid} {requestedPriority}{expCurFlag} --confirm --expected-creation-ticks {identity.CreationTimeUtcTicks.Value} --approval-id {issued.ApprovalId} --approval-token <approval-token>";
            }

            var prevAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, identity.CreationTimeUtcTicks, null, null, null, null, requestedPriority, false, false, now, confirmHint,
                issued?.ApprovalId, issued?.ExpiresAtUtc, issued?.ApprovalToken, StandardUserCallerBoundary, canonicalExpectedCurrent);
            var prev = new ProcessMutationResult(SchemaVersion, actionName, mode, status, false, dryRun, identity, policy, prevAuth,
                identity.PriorityClass, requestedPriority, null, null, null, null, null,
                $"{(dryRun ? "Dry-run" : "Preview")}: would change PID {pid} ({identity.Name ?? "unknown"}) priority from {identity.PriorityClass ?? "Unknown"} to {requestedPriority}. No mutation performed.",
                sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, prev.Status, false, pid, identity.CreationTimeUtcTicks, null, policy.ReasonCode, null, sw.ElapsedMilliseconds, issued?.ApprovalId);
            return Task.FromResult(prev);
        }

        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(BuildCancelledProcessResult(actionName, mode, authId, pid, expectedCreationTicks, requestedPriority, identity, policy, sw.ElapsedMilliseconds, now, approvalId, canonicalExpectedCurrent));

        long? liveTicks = _backend.ReadCreationTimeTicksOnHandle(insp.Handle);
        if (!liveTicks.HasValue || liveTicks.Value != expectedCreationTicks!.Value)
        {
            var chgAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, false, now, null, approvalId, null, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
            var chg = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.TargetChanged, false, false, identity, policy, chgAuth,
                identity.PriorityClass, null, null, null, null, null, "TARGET_IDENTITY_MISMATCH",
                $"Process identity mismatch for PID {pid}: expected creation ticks {expectedCreationTicks}, observed {liveTicks?.ToString() ?? "null"}. Mutation aborted.",
                sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, chg.Status, false, pid, liveTicks, null, policy.ReasonCode, chg.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(chg);
        }

        string? prevPriority = _backend.ReadPriorityClassOnHandle(insp.Handle) ?? identity.PriorityClass;
        if (!string.IsNullOrWhiteSpace(canonicalExpectedCurrent) &&
            !string.Equals(prevPriority, canonicalExpectedCurrent, StringComparison.OrdinalIgnoreCase))
        {
            var prioChgAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, false, now, null, approvalId, null, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
            var prioChg = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.TargetChanged, false, false, identity, policy, prioChgAuth,
                prevPriority, null, null, null, null, null, "EXPECTED_CURRENT_PRIORITY_MISMATCH",
                $"Process PID {pid} current priority is '{prevPriority ?? "Unknown"}', which does not match expected '{canonicalExpectedCurrent}'. Mutation aborted.",
                sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, prioChg.Status, false, pid, liveTicks, null, policy.ReasonCode, prioChg.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(prioChg);
        }

        var expectedScope = new MutationApprovalScope(
            actionName, pid, liveTicks.Value, null, null, null, null, null,
            requestedPriority, prevPriority, canonicalExpectedCurrent, false, caller.UserSid, caller.SessionId);

        ApprovalConsumptionOutcome consumption = _approvalStore.TryConsumeApproval(approvalId, approvalToken, expectedScope);
        if (!consumption.Allowed)
        {
            var repAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, consumption.AlreadyConsumed, now, null,
                consumption.ApprovalId ?? approvalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
            var rep = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, false, identity, policy, repAuth,
                prevPriority, null, null, null, null, null, consumption.Code, consumption.Message, sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, rep.Status, false, pid, liveTicks, null, policy.ReasonCode, rep.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId ?? approvalId);
            return Task.FromResult(rep);
        }

        (bool setOk, _, string? setErr) = _backend.SetPriorityClassOnHandle(insp.Handle, requestedPriority!);
        if (!setOk)
        {
            var failAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, true, now, null,
                consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary, canonicalExpectedCurrent);
            var fail = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.MutationFailed, false, false, identity, policy, failAuth,
                prevPriority, null, null, null, null, null, "SET_PRIORITY_FAILED",
                $"Failed to set priority of PID {pid} to {requestedPriority}: {setErr}.", sw.ElapsedMilliseconds, now,
                PriorityVerificationStatus: NativeMutationStatus.MutationFailed);
            EmitAudit(actionName, mode, fail.Status, false, pid, liveTicks, null, policy.ReasonCode, fail.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
            return Task.FromResult(fail);
        }

        string? observedAfter = _backend.ReadPriorityClassOnHandle(insp.Handle);
        string? restoreCmd = null;
        if (liveTicks.HasValue && liveTicks.Value > 0 &&
            !string.IsNullOrWhiteSpace(prevPriority) &&
            Win32ProcessControlInterop.TryMapAllowedPriorityNameToWin32(prevPriority, out string canonicalPrev, out _) &&
            !string.IsNullOrWhiteSpace(observedAfter) &&
            string.Equals(observedAfter, requestedPriority, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(consumption.ApprovalId))
        {
            restoreCmd = $"workctl proc priority {pid} {canonicalPrev} --expected-creation-ticks {liveTicks.Value} --expected-current-priority {observedAfter}";
        }

        var okAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, requestedPriority, false, true, now, null,
            consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary, canonicalExpectedCurrent);

        if (string.IsNullOrWhiteSpace(observedAfter))
        {
            var unavRes = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.AppliedReadbackUnavailable, true, false, identity, policy, okAuth,
                prevPriority, null, restoreCmd, null, null, null, "PRIORITY_READBACK_UNAVAILABLE",
                $"SetPriorityClass succeeded for PID {pid} -> {requestedPriority}, but post-write priority readback was unavailable; cannot claim verified priority.",
                sw.ElapsedMilliseconds, now, PriorityVerificationStatus: NativeMutationStatus.AppliedReadbackUnavailable);
            EmitAudit(actionName, mode, unavRes.Status, true, pid, liveTicks, null, policy.ReasonCode, unavRes.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
            return Task.FromResult(unavRes);
        }

        if (!string.Equals(observedAfter, requestedPriority, StringComparison.OrdinalIgnoreCase))
        {
            var misRes = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.AppliedReadbackMismatch, true, false, identity, policy, okAuth,
                prevPriority, observedAfter, restoreCmd, null, null, null, "PRIORITY_READBACK_MISMATCH",
                $"SetPriorityClass returned success for PID {pid} -> {requestedPriority}, but live readback observed '{observedAfter}'.",
                sw.ElapsedMilliseconds, now, PriorityVerificationStatus: NativeMutationStatus.AppliedReadbackMismatch);
            EmitAudit(actionName, mode, misRes.Status, true, pid, liveTicks, null, policy.ReasonCode, misRes.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
            return Task.FromResult(misRes);
        }

        var okRes = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Executed, true, false, identity, policy, okAuth,
            prevPriority, observedAfter, restoreCmd, null, null, null, null,
            $"Changed PID {pid} ({identity.Name ?? "unknown"}) priority from {prevPriority ?? "Unknown"} to {observedAfter} (verified via handle readback).",
            sw.ElapsedMilliseconds, now, PriorityVerificationStatus: NativeMutationStatus.VerifiedApplied);
        EmitAudit(actionName, mode, okRes.Status, true, pid, liveTicks, null, policy.ReasonCode, null, sw.ElapsedMilliseconds, consumption.ApprovalId);
        return Task.FromResult(okRes);
    }

    private Task<ProcessMutationResult> ExecuteProcessLifecycleAsync(
        NativeMutationActionKind kind,
        int pid,
        bool confirmed,
        bool dryRun,
        long? expectedCreationTicks,
        string? approvalId,
        string? approvalToken,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool isKill = kind == NativeMutationActionKind.ProcKill;
        string actionName = isKill ? "proc.kill" : "proc.stop";
        string mode = dryRun ? "DRY_RUN" : (confirmed ? "CONFIRMED" : "PREVIEW");
        string authId = $"auth-{Guid.NewGuid():N}"[..17];

        if (confirmed && !dryRun)
        {
            if (!expectedCreationTicks.HasValue || expectedCreationTicks.Value <= 0)
            {
                var reqAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, isKill, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
                var fail = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, false, null, null, reqAuth,
                    null, null, null, null, null, null, "CONFIRMATION_IDENTITY_REQUIRED",
                    "Bare --confirm is rejected. Provide --expected-creation-ticks, --approval-id, and --approval-token from preview output.", sw.ElapsedMilliseconds, now);
                EmitAudit(actionName, mode, fail.Status, false, pid, expectedCreationTicks, null, null, fail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
                return Task.FromResult(fail);
            }

            if (string.IsNullOrWhiteSpace(approvalId) || string.IsNullOrWhiteSpace(approvalToken))
            {
                var reqAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, isKill, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
                var fail = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, false, null, null, reqAuth,
                    null, null, null, null, null, null, "APPROVAL_REQUIRED",
                    $"Confirmed {actionName} requires --approval-id and --approval-token issued by preview.", sw.ElapsedMilliseconds, now);
                EmitAudit(actionName, mode, fail.Status, false, pid, expectedCreationTicks, null, null, fail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
                return Task.FromResult(fail);
            }
        }

        ProcessControlAccess access = (isKill && confirmed && !dryRun)
            ? ProcessControlAccess.Terminate
            : ProcessControlAccess.QueryLimitedAndSync;

        using NativeProcessHandleInspection insp = _backend.OpenAndInspectProcess(pid, access);
        if (insp.NotFound || insp.Handle is null || !insp.Handle.IsValid)
        {
            string status = insp.AccessDenied ? NativeMutationStatus.Blocked : NativeMutationStatus.NotFound;
            string errCode = insp.AccessDenied ? "ACCESS_DENIED" : "PROCESS_NOT_FOUND";
            var missAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, isKill, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            var miss = new ProcessMutationResult(SchemaVersion, actionName, mode, status, false, dryRun, null, null, missAuth,
                null, null, null, null, null, null, errCode,
                insp.AccessDenied ? $"Access denied opening PID {pid} ({insp.ErrorMessage})." : $"Process PID {pid} was not found ({insp.ErrorMessage}).",
                sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, miss.Status, false, pid, expectedCreationTicks, null, null, errCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(miss);
        }

        CallerIdentitySnapshot caller = _backend.GetCallerIdentity();
        NativeServiceInventorySnapshot svcInv = _backend.EnumerateServiceInventory();
        AuthoritativeProcessIdentity identity = BuildIdentity(insp, svcInv);
        ProtectedProcessDecision policy = EvaluateProtectedProcessPolicy(identity, caller, svcInv);

        if (!policy.Allowed)
        {
            var blkAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, isKill, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            var blk = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, dryRun, identity, policy, blkAuth,
                null, null, null, null, null, null, policy.ReasonCode, policy.ReasonMessage, sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, blk.Status, false, pid, identity.CreationTimeUtcTicks, null, policy.ReasonCode, policy.ReasonCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(blk);
        }

        if (!identity.CreationTimeUtcTicks.HasValue || identity.CreationTimeUtcTicks.Value <= 0)
        {
            var idAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, isKill, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            var idFail = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, dryRun, identity, policy, idAuth,
                null, null, null, null, null, null, "PROCESS_CREATION_TIME_UNAVAILABLE",
                $"Process PID {pid} creation timestamp could not be verified on handle; failing closed.", sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, idFail.Status, false, pid, null, null, policy.ReasonCode, idFail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(idFail);
        }

        IReadOnlyList<IntPtr> windows = !isKill ? _backend.FindClosableTopLevelWindows(pid) : [];
        if (dryRun || !confirmed)
        {
            string status = dryRun ? NativeMutationStatus.DryRunOnly : NativeMutationStatus.PreviewOnly;
            IssuedMutationApproval? issued = null;
            string? confirmHint = null;

            if (!dryRun)
            {
                var scope = new MutationApprovalScope(
                    actionName, pid, identity.CreationTimeUtcTicks.Value, null, null, null, null, null,
                    null, null, null, isKill, caller.UserSid, caller.SessionId);

                (issued, string? issueErrCode, string? issueErrMsg) = _approvalStore.IssueApproval(scope);
                if (issued is null)
                {
                    var errAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, identity.CreationTimeUtcTicks, null, null, null, null, null, isKill, false, now, null, null, null, null, StandardUserCallerBoundary);
                    var errRes = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, false, identity, policy, errAuth,
                        null, null, null, !isKill ? windows.Count : null, null, null, issueErrCode ?? "APPROVAL_ISSUE_FAILED",
                        issueErrMsg ?? "Failed to issue mutation approval.", sw.ElapsedMilliseconds, now);
                    EmitAudit(actionName, mode, errRes.Status, false, pid, identity.CreationTimeUtcTicks, null, policy.ReasonCode, errRes.ErrorCode, sw.ElapsedMilliseconds);
                    return Task.FromResult(errRes);
                }

                confirmHint = $"workctl {(isKill ? "proc kill" : "proc stop")} {pid} --confirm --expected-creation-ticks {identity.CreationTimeUtcTicks.Value} --approval-id {issued.ApprovalId} --approval-token <approval-token>";
            }

            string msg = isKill
                ? $"{(dryRun ? "Dry-run" : "Preview")}: would force-terminate PID {pid} ({identity.Name ?? "unknown"}). No mutation performed."
                : windows.Count > 0
                    ? $"{(dryRun ? "Dry-run" : "Preview")}: would send graceful WM_CLOSE to {windows.Count} top-level window(s) of PID {pid} ({identity.Name ?? "unknown"}). No mutation performed."
                    : $"{(dryRun ? "Dry-run" : "Preview")}: PID {pid} ({identity.Name ?? "unknown"}) has no closable top-level GUI windows; confirmed stop would return GRACEFUL_STOP_UNSUPPORTED without escalating to kill.";

            var prevAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, identity.CreationTimeUtcTicks, null, null, null, null, null, isKill, false, now, confirmHint,
                issued?.ApprovalId, issued?.ExpiresAtUtc, issued?.ApprovalToken, StandardUserCallerBoundary);
            var prev = new ProcessMutationResult(SchemaVersion, actionName, mode, status, false, dryRun, identity, policy, prevAuth,
                null, null, null, !isKill ? windows.Count : null, null, null, null, msg, sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, prev.Status, false, pid, identity.CreationTimeUtcTicks, null, policy.ReasonCode, null, sw.ElapsedMilliseconds, issued?.ApprovalId);
            return Task.FromResult(prev);
        }

        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(BuildCancelledProcessResult(actionName, mode, authId, pid, expectedCreationTicks, null, identity, policy, sw.ElapsedMilliseconds, now, approvalId));

        long? liveTicks = _backend.ReadCreationTimeTicksOnHandle(insp.Handle);
        if (!liveTicks.HasValue || liveTicks.Value != expectedCreationTicks!.Value)
        {
            var chgAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, isKill, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            var chg = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.TargetChanged, false, false, identity, policy, chgAuth,
                null, null, null, null, null, null, "TARGET_IDENTITY_MISMATCH",
                $"Process identity mismatch for PID {pid}: expected creation ticks {expectedCreationTicks}, observed {liveTicks?.ToString() ?? "null"}. Mutation aborted.",
                sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, chg.Status, false, pid, liveTicks, null, policy.ReasonCode, chg.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(chg);
        }

        var expectedScope = new MutationApprovalScope(
            actionName, pid, liveTicks.Value, null, null, null, null, null,
            null, null, null, isKill, caller.UserSid, caller.SessionId);

        ApprovalConsumptionOutcome consumption = _approvalStore.TryConsumeApproval(approvalId, approvalToken, expectedScope);
        if (!consumption.Allowed)
        {
            var repAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, isKill, consumption.AlreadyConsumed, now, null,
                consumption.ApprovalId ?? approvalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary);
            var rep = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Blocked, false, false, identity, policy, repAuth,
                null, null, null, null, null, null, consumption.Code, consumption.Message, sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, rep.Status, false, pid, liveTicks, null, policy.ReasonCode, rep.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId ?? approvalId);
            return Task.FromResult(rep);
        }

        if (!isKill)
        {
            if (windows.Count == 0)
            {
                var unsupAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, false, true, now, null,
                    consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary);
                var unsup = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.GracefulStopUnsupported, false, false, identity, policy, unsupAuth,
                    null, null, null, 0, null, false, "GRACEFUL_STOP_UNSUPPORTED",
                    $"PID {pid} ({identity.Name ?? "unknown"}) has no closable top-level GUI window. Graceful stop does not broadcast Ctrl+C and never auto-escalates to kill.",
                    sw.ElapsedMilliseconds, now);
                EmitAudit(actionName, mode, unsup.Status, false, pid, liveTicks, null, policy.ReasonCode, unsup.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
                return Task.FromResult(unsup);
            }

            (int posted, string? postErr) = _backend.PostWmCloseToWindowsVerified(windows, pid, liveTicks.Value, insp.Handle);
            if (posted <= 0)
            {
                var failAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, false, true, now, null,
                    consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary);
                var fail = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Failed, false, false, identity, policy, failAuth,
                    null, null, null, windows.Count, null, false, "WM_CLOSE_FAILED",
                    $"Failed to post verified WM_CLOSE to PID {pid}: {postErr}.", sw.ElapsedMilliseconds, now);
                EmitAudit(actionName, mode, fail.Status, false, pid, liveTicks, null, policy.ReasonCode, fail.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
                return Task.FromResult(fail);
            }

            (bool exited, int? exitCode, bool waitCancelled) = _backend.WaitForExitOnHandle(insp.Handle, _exitWaitTimeout, cancellationToken);
            string finalStatus = waitCancelled ? NativeMutationStatus.Cancelled
                : exited ? NativeMutationStatus.Executed
                : NativeMutationStatus.ProcessExitUnconfirmed;
            var stopAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, false, true, now, null,
                consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary);
            var stopRes = new ProcessMutationResult(SchemaVersion, actionName, mode, finalStatus, true, false, identity, policy, stopAuth,
                null, null, null, posted, exitCode, exited, exited ? null : (waitCancelled ? "WAIT_CANCELLED" : "EXIT_UNCONFIRMED"),
                exited
                    ? $"Gracefully stopped PID {pid} ({identity.Name ?? "unknown"}) via verified WM_CLOSE ({posted} window(s); exit confirmed)."
                    : $"Posted verified WM_CLOSE to PID {pid} ({posted} window(s)), but process exit was not confirmed within {_exitWaitTimeout.TotalSeconds:F1}s.",
                sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, stopRes.Status, true, pid, liveTicks, null, policy.ReasonCode, stopRes.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
            return Task.FromResult(stopRes);
        }

        (bool termOk, _, string? termErr) = _backend.TerminateProcessOnHandle(insp.Handle, 1);
        if (!termOk)
        {
            var failAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, true, true, now, null,
                consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary);
            var fail = new ProcessMutationResult(SchemaVersion, actionName, mode, NativeMutationStatus.Failed, false, false, identity, policy, failAuth,
                null, null, null, null, null, false, "TERMINATE_FAILED",
                $"TerminateProcess failed for PID {pid}: {termErr}.", sw.ElapsedMilliseconds, now);
            EmitAudit(actionName, mode, fail.Status, false, pid, liveTicks, null, policy.ReasonCode, fail.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
            return Task.FromResult(fail);
        }

        (bool kExited, int? kExitCode, bool kWaitCancelled) = _backend.WaitForExitOnHandle(insp.Handle, _exitWaitTimeout, cancellationToken);
        string kFinalStatus = kWaitCancelled ? NativeMutationStatus.Cancelled
            : kExited ? NativeMutationStatus.Executed
            : NativeMutationStatus.ProcessExitUnconfirmed;
        var killAuth = new MutationAuthorizationRecord(authId, actionName, mode, pid, expectedCreationTicks, null, null, null, null, null, true, true, now, null,
            consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary);
        var killRes = new ProcessMutationResult(SchemaVersion, actionName, mode, kFinalStatus, true, false, identity, policy, killAuth,
            null, null, null, null, kExitCode, kExited, kExited ? null : (kWaitCancelled ? "WAIT_CANCELLED" : "EXIT_UNCONFIRMED"),
            kExited
                ? $"Force-terminated PID {pid} ({identity.Name ?? "unknown"}) via verified handle (exit confirmed)."
                : $"Issued TerminateProcess on PID {pid}, but exit was not confirmed within {_exitWaitTimeout.TotalSeconds:F1}s.",
            sw.ElapsedMilliseconds, now);
        EmitAudit(actionName, mode, killRes.Status, true, pid, liveTicks, null, policy.ReasonCode, killRes.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
        return Task.FromResult(killRes);
    }
}
