using System.Diagnostics;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

public sealed partial class SystemMutationService
{
    public Task<PortFreeResult> ExecutePortFreeAsync(
        int port,
        string? protocol,
        string? addressFamily,
        string? localAddress,
        int? pidFilter,
        bool force,
        bool confirmed,
        bool dryRun,
        long? expectedCreationTicks,
        CancellationToken cancellationToken,
        string? approvalId = null,
        string? approvalToken = null)
    {
        var sw = Stopwatch.StartNew();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string proto = string.IsNullOrWhiteSpace(protocol) ? "tcp" : protocol.Trim().ToLowerInvariant();
        string? fam = string.IsNullOrWhiteSpace(addressFamily) ? null : addressFamily.Trim().ToLowerInvariant();
        string? addr = string.IsNullOrWhiteSpace(localAddress) ? null : localAddress.Trim();
        string mode = dryRun ? "DRY_RUN" : (confirmed ? "CONFIRMED" : "PREVIEW");
        string authId = $"auth-{Guid.NewGuid():N}"[..17];

        if (port is < 1 or > 65535)
        {
            var invAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            return Task.FromResult(new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, dryRun,
                port, proto, fam, addr, pidFilter, force, [], 0, null, null, invAuth, null, null, null, "INVALID_PORT",
                $"Port {port} is outside valid range 1..65535.", sw.ElapsedMilliseconds, now));
        }

        if (proto is not ("tcp" or "udp"))
        {
            var invAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            return Task.FromResult(new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, dryRun,
                port, proto, fam, addr, pidFilter, force, [], 0, null, null, invAuth, null, null, null, "INVALID_PROTOCOL",
                $"Protocol '{proto}' is invalid. Supported: tcp, udp.", sw.ElapsedMilliseconds, now));
        }

        if (fam is not null && fam is not ("ipv4" or "ipv6"))
        {
            var invAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            return Task.FromResult(new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, dryRun,
                port, proto, fam, addr, pidFilter, force, [], 0, null, null, invAuth, null, null, null, "INVALID_ADDRESS_FAMILY",
                $"Address family '{fam}' is invalid. Supported: ipv4, ipv6.", sw.ElapsedMilliseconds, now));
        }

        if (confirmed && !dryRun)
        {
            if (!expectedCreationTicks.HasValue || expectedCreationTicks.Value <= 0)
            {
                var reqAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
                var fail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, false,
                    port, proto, fam, addr, pidFilter, force, [], 0, null, null, reqAuth, null, null, null, "CONFIRMATION_IDENTITY_REQUIRED",
                    "Bare --confirm is rejected. Provide --expected-creation-ticks, --approval-id, and --approval-token from preview output.", sw.ElapsedMilliseconds, now);
                EmitAudit("port.free", mode, fail.Status, false, pidFilter, expectedCreationTicks, port, null, fail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
                return Task.FromResult(fail);
            }

            if (string.IsNullOrWhiteSpace(approvalId) || string.IsNullOrWhiteSpace(approvalToken))
            {
                var reqAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
                var fail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, false,
                    port, proto, fam, addr, pidFilter, force, [], 0, null, null, reqAuth, null, null, null, "APPROVAL_REQUIRED",
                    "Confirmed port.free requires --approval-id and --approval-token issued by preview.", sw.ElapsedMilliseconds, now);
                EmitAudit("port.free", mode, fail.Status, false, pidFilter, expectedCreationTicks, port, null, fail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
                return Task.FromResult(fail);
            }
        }

        (var allEndpoints, string? enumErr) = _backend.EnumeratePortEndpoints();
        if (enumErr is not null && allEndpoints.Count == 0)
        {
            var errAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            var fail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.PortVerificationUnavailable, false, dryRun,
                port, proto, fam, addr, pidFilter, force, [], 0, null, null, errAuth, NativeMutationStatus.PortVerificationUnavailable, null, null, "PORT_ENUMERATION_FAILED",
                $"Failed to enumerate Windows socket table: {enumErr}.", sw.ElapsedMilliseconds, now, PostActionVerificationError: enumErr);
            EmitAudit("port.free", mode, fail.Status, false, pidFilter, expectedCreationTicks, port, null, fail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(fail);
        }

        var portMatchesAllStates = allEndpoints
            .Where(e => e.LocalPort == port
                && string.Equals(e.Protocol, proto, StringComparison.OrdinalIgnoreCase)
                && (fam is null || string.Equals(e.AddressFamily, fam, StringComparison.OrdinalIgnoreCase))
                && (addr is null || string.Equals(e.LocalAddress, addr, StringComparison.OrdinalIgnoreCase))
                && (!pidFilter.HasValue || e.OwningPid == pidFilter.Value))
            .ToList();

        string targetState = proto == "tcp" ? "LISTEN" : "BOUND";
        var matched = portMatchesAllStates
            .Where(e => string.Equals(e.State, targetState, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matched.Count == 0)
        {
            bool hasTimeWait = portMatchesAllStates.Any(e => string.Equals(e.State, "TIME_WAIT", StringComparison.OrdinalIgnoreCase));
            bool hasNonListener = portMatchesAllStates.Count > 0;
            string status = hasTimeWait ? NativeMutationStatus.Blocked : NativeMutationStatus.NotFound;
            string errCode = hasTimeWait ? "TIME_WAIT_NOT_MUTABLE" : (hasNonListener ? "NO_MATCHING_LISTENER" : "PORT_NOT_IN_USE");
            string msg = hasTimeWait
                ? $"Port {port}/{proto} has only TIME_WAIT/non-listener socket(s), which are kernel-managed and cannot be freed by process termination."
                : hasNonListener
                    ? $"Port {port}/{proto} has {portMatchesAllStates.Count} non-listener socket(s) (e.g. ESTABLISHED) and no matching LISTEN socket; port.free targets TCP LISTEN by default."
                    : $"No matching {proto.ToUpperInvariant()} {targetState} endpoint found on port {port}.";
            var missAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            var missSummaries = portMatchesAllStates.Select(ToEndpointSummary).ToList();
            var miss = new PortFreeResult(SchemaVersion, "port.free", mode, status, false, dryRun,
                port, proto, fam, addr, pidFilter, force, missSummaries, 0, null, null, missAuth, null, null, null, errCode, msg, sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, miss.Status, false, pidFilter, expectedCreationTicks, port, null, errCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(miss);
        }

        var matchedSummaries = matched.Select(ToEndpointSummary).ToList();

        if (matched.Any(e => e.OwningPid <= 4))
        {
            var kernAuth = new MutationAuthorizationRecord(authId, "port.free", mode, 0, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            var pol = new ProtectedProcessDecision(false, "PROTECTED_KERNEL_PORT_OWNER",
                $"Port {port}/{proto} is owned by kernel/unowned PID ({string.Join(",", matched.Select(m => m.OwningPid).Distinct())}) and cannot be freed.", "kernel", FailClosed: true);
            var blk = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, dryRun,
                port, proto, fam, addr, pidFilter, force, matchedSummaries, matched.Select(m => m.OwningPid).Distinct().Count(),
                null, pol, kernAuth, null, null, null, pol.ReasonCode, pol.ReasonMessage, sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, blk.Status, false, 0, expectedCreationTicks, port, pol.ReasonCode, pol.ReasonCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(blk);
        }

        var distinctPids = matched.Select(e => e.OwningPid).Distinct().ToList();
        var distinctBindings = matched.Select(e => (e.AddressFamily, e.LocalAddress, e.ScopeId)).Distinct().ToList();
        if (distinctPids.Count > 1 || distinctBindings.Count > 1)
        {
            var ambAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary);
            string ambMsg = distinctPids.Count > 1
                ? $"Ambiguous port {port}/{proto}: owned by {distinctPids.Count} distinct PIDs ({string.Join(", ", distinctPids)}). Disambiguate with --pid, --address, or --family."
                : $"Ambiguous port {port}/{proto}: {distinctBindings.Count} distinct local bindings matched ({string.Join(", ", distinctBindings.Select(b => $"{b.AddressFamily}:{b.LocalAddress}"))}). Disambiguate with --address or --family.";
            var amb = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.AmbiguousTarget, false, dryRun,
                port, proto, fam, addr, pidFilter, force, matchedSummaries, distinctPids.Count, null, null, ambAuth,
                null, null, null, "AMBIGUOUS_TARGET", ambMsg, sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, amb.Status, false, null, expectedCreationTicks, port, null, "AMBIGUOUS_TARGET", sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(amb);
        }

        var selected = matched[0];
        int ownerPid = selected.OwningPid;
        string boundFam = selected.AddressFamily;
        string boundAddr = selected.LocalAddress;
        uint? boundScopeId = selected.ScopeId;

        ProcessControlAccess access = (force && confirmed && !dryRun)
            ? ProcessControlAccess.Terminate
            : ProcessControlAccess.QueryLimitedAndSync;

        using NativeProcessHandleInspection insp = _backend.OpenAndInspectProcess(ownerPid, access);
        if (insp.NotFound || insp.Handle is null || !insp.Handle.IsValid)
        {
            string status = insp.AccessDenied ? NativeMutationStatus.Blocked : NativeMutationStatus.TargetChanged;
            string errCode = insp.AccessDenied ? "ACCESS_DENIED" : "OWNER_PROCESS_EXITED";
            var missAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
            var miss = new PortFreeResult(SchemaVersion, "port.free", mode, status, false, dryRun,
                port, proto, fam, addr, pidFilter, force, matchedSummaries, 1, null, null, missAuth, null, null, null, errCode,
                insp.AccessDenied ? $"Access denied opening port owner PID {ownerPid} ({insp.ErrorMessage})." : $"Port owner PID {ownerPid} exited before handle verification.",
                sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, miss.Status, false, ownerPid, expectedCreationTicks, port, null, errCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(miss);
        }

        CallerIdentitySnapshot caller = _backend.GetCallerIdentity();
        NativeServiceInventorySnapshot svcInv = _backend.EnumerateServiceInventory();
        AuthoritativeProcessIdentity identity = BuildIdentity(insp, svcInv);
        ProtectedProcessDecision policy = EvaluateProtectedProcessPolicy(identity, caller, svcInv);

        var verifiedSummaries = matched.Select(e => new PortFreeEndpointSummary(
            e.Protocol, e.AddressFamily, e.LocalAddress, e.LocalPort, e.RemoteAddress, e.RemotePort,
            e.State ?? "UNKNOWN", e.OwningPid, identity.Name, identity.CreationTimeUtcTicks, e.ScopeId)).ToList();

        var collateralEndpoints = allEndpoints
            .Where(e => e.OwningPid == ownerPid
                && (string.Equals(e.State, "LISTEN", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.State, "BOUND", StringComparison.OrdinalIgnoreCase))
                && !IsExactEndpointMatch(e, selected))
            .Select(e => new PortFreeEndpointSummary(
                e.Protocol, e.AddressFamily, e.LocalAddress, e.LocalPort, e.RemoteAddress, e.RemotePort,
                e.State ?? "UNKNOWN", e.OwningPid, identity.Name, identity.CreationTimeUtcTicks, e.ScopeId))
            .ToList();

        if (!policy.Allowed)
        {
            var blkAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
            var blk = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, dryRun,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, blkAuth,
                null, null, null, policy.ReasonCode, policy.ReasonMessage, sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
            EmitAudit("port.free", mode, blk.Status, false, ownerPid, identity.CreationTimeUtcTicks, port, policy.ReasonCode, policy.ReasonCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(blk);
        }

        if (!identity.CreationTimeUtcTicks.HasValue || identity.CreationTimeUtcTicks.Value <= 0)
        {
            var idAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
            var idFail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, dryRun,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, idAuth,
                null, null, null, "PROCESS_CREATION_TIME_UNAVAILABLE",
                $"Port owner PID {ownerPid} creation timestamp could not be verified on handle; failing closed.", sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
            EmitAudit("port.free", mode, idFail.Status, false, ownerPid, null, port, policy.ReasonCode, idFail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(idFail);
        }

        (var recheckedAll, string? recheckErr) = _backend.EnumeratePortEndpoints();
        if (recheckErr is not null)
        {
            var recAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
            var recFail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.PortVerificationUnavailable, false, dryRun,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, recAuth,
                NativeMutationStatus.PortVerificationUnavailable, null, null, "PORT_REVALIDATION_UNAVAILABLE",
                $"Handle-held socket revalidation failed ({recheckErr}); failing closed without mutating PID {ownerPid}.",
                sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints, PostActionVerificationError: recheckErr);
            EmitAudit("port.free", mode, recFail.Status, false, ownerPid, identity.CreationTimeUtcTicks, port, policy.ReasonCode, recFail.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(recFail);
        }

        bool stillBoundByOwner = recheckedAll.Any(e =>
            IsExactEndpointMatch(e, selected)
            && e.OwningPid == ownerPid
            && string.Equals(e.State, targetState, StringComparison.OrdinalIgnoreCase));

        if (!stillBoundByOwner)
        {
            var chgAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
            var chg = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.TargetChanged, false, dryRun,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, chgAuth,
                null, null, null, "PORT_OWNER_CHANGED",
                $"Exact endpoint {boundFam}:{boundAddr}:{port}/{proto} is no longer bound by PID {ownerPid} during handle-held socket revalidation. Mutation aborted.",
                sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
            EmitAudit("port.free", mode, chg.Status, false, ownerPid, identity.CreationTimeUtcTicks, port, policy.ReasonCode, chg.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(chg);
        }

        if (dryRun || !confirmed)
        {
            string status = dryRun ? NativeMutationStatus.DryRunOnly : NativeMutationStatus.PreviewOnly;
            IssuedMutationApproval? issued = null;
            string? confirmHint = null;

            if (!dryRun)
            {
                var scope = new MutationApprovalScope(
                    "port.free", ownerPid, identity.CreationTimeUtcTicks.Value, port, proto, boundFam, boundAddr, boundScopeId,
                    null, null, null, force, caller.UserSid, caller.SessionId);

                (issued, string? issueErrCode, string? issueErrMsg) = _approvalStore.IssueApproval(scope);
                if (issued is null)
                {
                    var errAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, identity.CreationTimeUtcTicks, port, proto, boundFam, boundAddr, null, force, false, now, null, null, null, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
                    var errRes = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, false,
                        port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, errAuth,
                        null, null, null, issueErrCode ?? "APPROVAL_ISSUE_FAILED", issueErrMsg ?? "Failed to issue mutation approval.",
                        sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
                    EmitAudit("port.free", mode, errRes.Status, false, ownerPid, identity.CreationTimeUtcTicks, port, policy.ReasonCode, errRes.ErrorCode, sw.ElapsedMilliseconds);
                    return Task.FromResult(errRes);
                }

                string filterFlags = (proto != "tcp" ? $" --protocol {proto}" : "")
                    + $" --family {boundFam} --address {boundAddr} --pid {ownerPid}"
                    + (force ? " --force" : "");
                confirmHint = $"workctl port free {port}{filterFlags} --confirm --expected-creation-ticks {identity.CreationTimeUtcTicks.Value} --approval-id {issued.ApprovalId} --approval-token {issued.ApprovalToken}";
            }

            string collateralNote = collateralEndpoints.Count > 0
                ? $" Collateral impact: PID {ownerPid} also owns {collateralEndpoints.Count} other listening/bound endpoint(s) ({string.Join(", ", collateralEndpoints.Take(5).Select(c => $"{c.Protocol}:{c.LocalAddress}:{c.LocalPort}"))})."
                : "";
            var prevAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, identity.CreationTimeUtcTicks, port, proto, boundFam, boundAddr, null, force, false, now, confirmHint,
                issued?.ApprovalId, issued?.ExpiresAtUtc, issued?.ApprovalToken, StandardUserCallerBoundary, ScopeId: boundScopeId);
            var prev = new PortFreeResult(SchemaVersion, "port.free", mode, status, false, dryRun,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, prevAuth,
                null, null, null, null,
                $"{(dryRun ? "Dry-run" : "Preview")}: would {(force ? "force-terminate" : "gracefully stop")} PID {ownerPid} ({identity.Name ?? "unknown"}) to free {boundFam}:{boundAddr}:{port}/{proto}.{collateralNote} No mutation performed.",
                sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
            EmitAudit("port.free", mode, prev.Status, false, ownerPid, identity.CreationTimeUtcTicks, port, policy.ReasonCode, null, sw.ElapsedMilliseconds, issued?.ApprovalId);
            return Task.FromResult(prev);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            var canAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
            return Task.FromResult(new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Cancelled, false, false,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, canAuth, null, null, false, "CANCELLED",
                $"port.free on port {port}/{proto} was cancelled before mutation.", sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints));
        }

        long? liveTicks = _backend.ReadCreationTimeTicksOnHandle(insp.Handle);
        if (!liveTicks.HasValue || liveTicks.Value != expectedCreationTicks!.Value)
        {
            var chgAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, false, now, null, approvalId, null, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
            var chg = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.TargetChanged, false, false,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, chgAuth,
                null, null, null, "TARGET_IDENTITY_MISMATCH",
                $"Process identity mismatch for port {port} owner PID {ownerPid}: expected creation ticks {expectedCreationTicks}, observed {liveTicks?.ToString() ?? "null"}. Mutation aborted.",
                sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
            EmitAudit("port.free", mode, chg.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, chg.ErrorCode, sw.ElapsedMilliseconds, approvalId);
            return Task.FromResult(chg);
        }

        var expectedScope = new MutationApprovalScope(
            "port.free", ownerPid, liveTicks.Value, port, proto, boundFam, boundAddr, boundScopeId,
            null, null, null, force, caller.UserSid, caller.SessionId);

        ApprovalConsumptionOutcome consumption = _approvalStore.TryConsumeApproval(approvalId, approvalToken, expectedScope);
        if (!consumption.Allowed)
        {
            var repAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, consumption.AlreadyConsumed, now, null,
                consumption.ApprovalId ?? approvalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
            var rep = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, false,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, repAuth,
                null, null, null, consumption.Code, consumption.Message, sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
            EmitAudit("port.free", mode, rep.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, rep.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId ?? approvalId);
            return Task.FromResult(rep);
        }

        if (!force)
        {
            IReadOnlyList<IntPtr> windows = _backend.FindClosableTopLevelWindows(ownerPid);
            if (windows.Count == 0)
            {
                var unsupAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, false, true, now, null,
                    consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
                var unsup = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.GracefulStopUnsupported, false, false,
                    port, proto, fam, addr, pidFilter, false, verifiedSummaries, 1, identity, policy, unsupAuth,
                    null, null, false, "GRACEFUL_STOP_UNSUPPORTED",
                    $"Port {port}/{proto} owner PID {ownerPid} ({identity.Name ?? "unknown"}) has no closable top-level GUI window. Use explicit '--force' to force-terminate.",
                    sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
                EmitAudit("port.free", mode, unsup.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, unsup.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
                return Task.FromResult(unsup);
            }

            (int posted, string? postErr) = _backend.PostWmCloseToWindowsVerified(windows, ownerPid, liveTicks.Value, insp.Handle);
            if (posted <= 0)
            {
                var failAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, false, true, now, null,
                    consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
                var fail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, false,
                    port, proto, fam, addr, pidFilter, false, verifiedSummaries, 1, identity, policy, failAuth,
                    null, null, false, "WM_CLOSE_FAILED", $"Failed to post verified WM_CLOSE to PID {ownerPid}: {postErr}.", sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
                EmitAudit("port.free", mode, fail.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, fail.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
                return Task.FromResult(fail);
            }
        }
        else
        {
            (bool termOk, _, string? termErr) = _backend.TerminateProcessOnHandle(insp.Handle, 1);
            if (!termOk)
            {
                var failAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, true, true, now, null,
                    consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
                var fail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, false,
                    port, proto, fam, addr, pidFilter, true, verifiedSummaries, 1, identity, policy, failAuth,
                    null, null, false, "TERMINATE_FAILED", $"TerminateProcess failed for PID {ownerPid}: {termErr}.", sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
                EmitAudit("port.free", mode, fail.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, fail.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
                return Task.FromResult(fail);
            }
        }

        (bool exited, _, bool waitCancelled) = _backend.WaitForExitOnHandle(insp.Handle, _exitWaitTimeout, cancellationToken);
        if (!exited)
        {
            string st = waitCancelled ? NativeMutationStatus.Cancelled : NativeMutationStatus.ProcessExitUnconfirmed;
            var uncAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, true, now, null,
                consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
            var unc = new PortFreeResult(SchemaVersion, "port.free", mode, st, true, false,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, uncAuth,
                st, null, false, waitCancelled ? "WAIT_CANCELLED" : "EXIT_UNCONFIRMED",
                $"Process PID {ownerPid} exit was not confirmed within {_exitWaitTimeout.TotalSeconds:F1}s.", sw.ElapsedMilliseconds, now, CollateralEndpoints: collateralEndpoints);
            EmitAudit("port.free", mode, unc.Status, true, ownerPid, liveTicks, port, policy.ReasonCode, unc.ErrorCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
            return Task.FromResult(unc);
        }

        string postState = NativeMutationStatus.PortVerificationUnavailable;
        int? reboundPid = null;
        string? lastPostErr = null;
        for (int poll = 0; poll < 5; poll++)
        {
            (var postAll, string? postErr) = _backend.EnumeratePortEndpoints();
            if (postErr is not null)
            {
                lastPostErr = postErr;
                postState = NativeMutationStatus.PortVerificationUnavailable;
                if (poll < 4 && !cancellationToken.IsCancellationRequested)
                    Thread.Sleep(50);
                continue;
            }

            lastPostErr = null;
            var postMatches = postAll.Where(e =>
                IsExactEndpointMatch(e, selected)
                && string.Equals(e.State, targetState, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (postMatches.Count == 0)
            {
                postState = NativeMutationStatus.ProcessExitedPortReleased;
                reboundPid = null;
                break;
            }
            var otherOwner = postMatches.FirstOrDefault(e => e.OwningPid != ownerPid && e.OwningPid > 0);
            if (otherOwner is not null)
            {
                postState = NativeMutationStatus.ProcessExitedPortRebound;
                reboundPid = otherOwner.OwningPid;
                break;
            }
            postState = NativeMutationStatus.ProcessExitedPortStillPresent;
            if (poll < 4 && !cancellationToken.IsCancellationRequested)
                Thread.Sleep(50);
        }

        string? postErrCode = postState == NativeMutationStatus.PortVerificationUnavailable ? "PORT_VERIFICATION_UNAVAILABLE" : null;
        string postMsg = postState switch
        {
            NativeMutationStatus.ProcessExitedPortReleased => $"PID {ownerPid} ({identity.Name ?? "unknown"}) exited and exact endpoint {boundFam}:{boundAddr}:{port}/{proto} is confirmed released.",
            NativeMutationStatus.ProcessExitedPortRebound => $"PID {ownerPid} exited, but exact endpoint {boundFam}:{boundAddr}:{port}/{proto} was rebound by PID {reboundPid}.",
            NativeMutationStatus.PortVerificationUnavailable => $"PID {ownerPid} exited, but post-action socket verification failed ({lastPostErr ?? "unknown_error"}); port release cannot be confirmed.",
            _ => $"PID {ownerPid} exited, but exact endpoint {boundFam}:{boundAddr}:{port}/{proto} is still present in the socket table."
        };
        var okAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, boundFam, boundAddr, null, force, true, now, null,
            consumption.ApprovalId, consumption.ExpiresAtUtc, null, StandardUserCallerBoundary, ScopeId: boundScopeId);
        var okRes = new PortFreeResult(SchemaVersion, "port.free", mode, postState, true, false,
            port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, okAuth,
            postState, reboundPid, true, postErrCode, postMsg, sw.ElapsedMilliseconds, now,
            CollateralEndpoints: collateralEndpoints, PostActionVerificationError: lastPostErr);
        EmitAudit("port.free", mode, okRes.Status, true, ownerPid, liveTicks, port, policy.ReasonCode, postErrCode, sw.ElapsedMilliseconds, consumption.ApprovalId);
        return Task.FromResult(okRes);
    }

    private static bool IsExactEndpointMatch(
        Win32SystemObservabilityInterop.RawPortEndpoint candidate,
        Win32SystemObservabilityInterop.RawPortEndpoint selected)
        => candidate.LocalPort == selected.LocalPort
            && string.Equals(candidate.Protocol, selected.Protocol, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.AddressFamily, selected.AddressFamily, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.LocalAddress, selected.LocalAddress, StringComparison.OrdinalIgnoreCase)
            && candidate.ScopeId == selected.ScopeId;

    private static PortFreeEndpointSummary ToEndpointSummary(Win32SystemObservabilityInterop.RawPortEndpoint e)
        => new(e.Protocol, e.AddressFamily, e.LocalAddress, e.LocalPort, e.RemoteAddress, e.RemotePort, e.State ?? "UNKNOWN", e.OwningPid, null, null, e.ScopeId);
}
