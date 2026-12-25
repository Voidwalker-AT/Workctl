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
        CancellationToken cancellationToken)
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
            var invAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            return Task.FromResult(new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, dryRun,
                port, proto, fam, addr, pidFilter, force, [], 0, null, null, invAuth, null, null, null, "INVALID_PORT",
                $"Port {port} is outside valid range 1..65535.", sw.ElapsedMilliseconds, now));
        }

        if (proto is not ("tcp" or "udp"))
        {
            var invAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            return Task.FromResult(new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, dryRun,
                port, proto, fam, addr, pidFilter, force, [], 0, null, null, invAuth, null, null, null, "INVALID_PROTOCOL",
                $"Protocol '{proto}' is invalid. Supported: tcp, udp.", sw.ElapsedMilliseconds, now));
        }

        if (fam is not null && fam is not ("ipv4" or "ipv6"))
        {
            var invAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            return Task.FromResult(new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, dryRun,
                port, proto, fam, addr, pidFilter, force, [], 0, null, null, invAuth, null, null, null, "INVALID_ADDRESS_FAMILY",
                $"Address family '{fam}' is invalid. Supported: ipv4, ipv6.", sw.ElapsedMilliseconds, now));
        }

        if (confirmed && !dryRun && (!expectedCreationTicks.HasValue || expectedCreationTicks.Value <= 0))
        {
            var reqAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            var fail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, false,
                port, proto, fam, addr, pidFilter, force, [], 0, null, null, reqAuth, null, null, null, "CONFIRMATION_IDENTITY_REQUIRED",
                "Bare --confirm is rejected. Provide --expected-creation-ticks <ticks> from preview output.", sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, fail.Status, false, pidFilter, expectedCreationTicks, port, null, fail.ErrorCode, sw.ElapsedMilliseconds);
            return Task.FromResult(fail);
        }

        (var allEndpoints, string? enumErr) = _backend.EnumeratePortEndpoints();
        if (enumErr is not null && allEndpoints.Count == 0)
        {
            var errAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            var fail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, dryRun,
                port, proto, fam, addr, pidFilter, force, [], 0, null, null, errAuth, null, null, null, "PORT_ENUMERATION_FAILED",
                $"Failed to enumerate Windows socket table: {enumErr}.", sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, fail.Status, false, pidFilter, expectedCreationTicks, port, null, fail.ErrorCode, sw.ElapsedMilliseconds);
            return Task.FromResult(fail);
        }

        var portMatchesAllStates = allEndpoints
            .Where(e => e.LocalPort == port
                && string.Equals(e.Protocol, proto, StringComparison.OrdinalIgnoreCase)
                && (fam is null || string.Equals(e.AddressFamily, fam, StringComparison.OrdinalIgnoreCase))
                && (addr is null || string.Equals(e.LocalAddress, addr, StringComparison.OrdinalIgnoreCase))
                && (!pidFilter.HasValue || e.OwningPid == pidFilter.Value))
            .ToList();

        // Default TCP filter: LISTEN only (exclude ESTABLISHED/TIME_WAIT/CLOSE_WAIT etc.). UDP matches BOUND.
        var matched = proto == "tcp"
            ? portMatchesAllStates.Where(e => string.Equals(e.State, "LISTEN", StringComparison.OrdinalIgnoreCase)).ToList()
            : portMatchesAllStates.Where(e => string.Equals(e.State, "BOUND", StringComparison.OrdinalIgnoreCase)).ToList();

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
                    : $"No matching {proto.ToUpperInvariant()} {(proto == "tcp" ? "LISTEN" : "BOUND")} endpoint found on port {port}.";
            var missAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            var missSummaries = portMatchesAllStates.Select(ToEndpointSummary).ToList();
            var miss = new PortFreeResult(SchemaVersion, "port.free", mode, status, false, dryRun,
                port, proto, fam, addr, pidFilter, force, missSummaries, 0, null, null, missAuth, null, null, null, errCode, msg, sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, miss.Status, false, pidFilter, expectedCreationTicks, port, null, errCode, sw.ElapsedMilliseconds);
            return Task.FromResult(miss);
        }

        var matchedSummaries = matched.Select(ToEndpointSummary).ToList();

        if (matched.Any(e => e.OwningPid <= 4))
        {
            var kernAuth = new MutationAuthorizationRecord(authId, "port.free", mode, 0, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            var pol = new ProtectedProcessDecision(false, "PROTECTED_KERNEL_PORT_OWNER",
                $"Port {port}/{proto} is owned by kernel/unowned PID ({string.Join(",", matched.Select(m => m.OwningPid).Distinct())}) and cannot be freed.", "kernel", FailClosed: true);
            var blk = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, dryRun,
                port, proto, fam, addr, pidFilter, force, matchedSummaries, matched.Select(m => m.OwningPid).Distinct().Count(),
                null, pol, kernAuth, null, null, null, pol.ReasonCode, pol.ReasonMessage, sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, blk.Status, false, 0, expectedCreationTicks, port, pol.ReasonCode, pol.ReasonCode, sw.ElapsedMilliseconds);
            return Task.FromResult(blk);
        }

        var distinctPids = matched.Select(e => e.OwningPid).Distinct().ToList();
        var distinctBindings = matched.Select(e => (e.AddressFamily, e.LocalAddress)).Distinct().ToList();
        if (distinctPids.Count > 1 || (distinctBindings.Count > 1 && addr is null && fam is null))
        {
            var ambAuth = new MutationAuthorizationRecord(authId, "port.free", mode, pidFilter, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            string ambMsg = distinctPids.Count > 1
                ? $"Ambiguous port {port}/{proto}: owned by {distinctPids.Count} distinct PIDs ({string.Join(", ", distinctPids)}). Disambiguate with --pid, --address, or --family."
                : $"Ambiguous port {port}/{proto}: {distinctBindings.Count} distinct local bindings matched ({string.Join(", ", distinctBindings.Select(b => $"{b.AddressFamily}:{b.LocalAddress}"))}). Disambiguate with --address or --family.";
            var amb = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.AmbiguousTarget, false, dryRun,
                port, proto, fam, addr, pidFilter, force, matchedSummaries, distinctPids.Count, null, null, ambAuth,
                null, null, null, "AMBIGUOUS_TARGET", ambMsg, sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, amb.Status, false, null, expectedCreationTicks, port, null, "AMBIGUOUS_TARGET", sw.ElapsedMilliseconds);
            return Task.FromResult(amb);
        }

        int ownerPid = distinctPids[0];
        ProcessControlAccess access = (force && confirmed && !dryRun)
            ? ProcessControlAccess.Terminate
            : ProcessControlAccess.QueryLimitedAndSync;

        using NativeProcessHandleInspection insp = _backend.OpenAndInspectProcess(ownerPid, access);
        if (insp.NotFound || insp.Handle is null || !insp.Handle.IsValid)
        {
            string status = insp.AccessDenied ? NativeMutationStatus.Blocked : NativeMutationStatus.TargetChanged;
            string errCode = insp.AccessDenied ? "ACCESS_DENIED" : "OWNER_PROCESS_EXITED";
            var missAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            var miss = new PortFreeResult(SchemaVersion, "port.free", mode, status, false, dryRun,
                port, proto, fam, addr, pidFilter, force, matchedSummaries, 1, null, null, missAuth, null, null, null, errCode,
                insp.AccessDenied ? $"Access denied opening port owner PID {ownerPid} ({insp.ErrorMessage})." : $"Port owner PID {ownerPid} exited before handle verification.",
                sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, miss.Status, false, ownerPid, expectedCreationTicks, port, null, errCode, sw.ElapsedMilliseconds);
            return Task.FromResult(miss);
        }

        CallerIdentitySnapshot caller = _backend.GetCallerIdentity();
        NativeServiceInventorySnapshot svcInv = _backend.EnumerateServiceInventory();
        AuthoritativeProcessIdentity identity = BuildIdentity(insp, svcInv);
        ProtectedProcessDecision policy = EvaluateProtectedProcessPolicy(identity, caller, svcInv);

        // Enrich matched summaries with verified handle identity
        var verifiedSummaries = matched.Select(e => new PortFreeEndpointSummary(
            e.Protocol, e.AddressFamily, e.LocalAddress, e.LocalPort, e.RemoteAddress, e.RemotePort,
            e.State ?? "UNKNOWN", e.OwningPid, identity.Name, identity.CreationTimeUtcTicks, e.ScopeId)).ToList();

        string filterFlags = (proto != "tcp" ? $" --protocol {proto}" : "")
            + (fam is not null ? $" --family {fam}" : "")
            + (addr is not null ? $" --address {addr}" : "")
            + (pidFilter.HasValue ? $" --pid {pidFilter.Value}" : "")
            + (force ? " --force" : "");
        string? confirmHint = identity.CreationTimeUtcTicks.HasValue
            ? $"workctl port free {port}{filterFlags} --confirm --expected-creation-ticks {identity.CreationTimeUtcTicks.Value}"
            : null;

        if (!policy.Allowed)
        {
            var blkAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            var blk = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, dryRun,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, blkAuth,
                null, null, null, policy.ReasonCode, policy.ReasonMessage, sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, blk.Status, false, ownerPid, identity.CreationTimeUtcTicks, port, policy.ReasonCode, policy.ReasonCode, sw.ElapsedMilliseconds);
            return Task.FromResult(blk);
        }

        // Re-read socket table WHILE holding verified handle to eliminate TOCTOU between socket observation and process handle open.
        (var recheckedAll, _) = _backend.EnumeratePortEndpoints();
        bool stillBoundByOwner = recheckedAll.Any(e =>
            e.LocalPort == port
            && e.OwningPid == ownerPid
            && string.Equals(e.Protocol, proto, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.State, proto == "tcp" ? "LISTEN" : "BOUND", StringComparison.OrdinalIgnoreCase)
            && (fam is null || string.Equals(e.AddressFamily, fam, StringComparison.OrdinalIgnoreCase))
            && (addr is null || string.Equals(e.LocalAddress, addr, StringComparison.OrdinalIgnoreCase)));

        if (!stillBoundByOwner)
        {
            var chgAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            var chg = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.TargetChanged, false, dryRun,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, chgAuth,
                null, null, null, "PORT_OWNER_CHANGED",
                $"Port {port}/{proto} is no longer bound by PID {ownerPid} during handle-held socket revalidation. Mutation aborted.",
                sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, chg.Status, false, ownerPid, identity.CreationTimeUtcTicks, port, policy.ReasonCode, chg.ErrorCode, sw.ElapsedMilliseconds);
            return Task.FromResult(chg);
        }

        if (dryRun || !confirmed)
        {
            string status = dryRun ? NativeMutationStatus.DryRunOnly : NativeMutationStatus.PreviewOnly;
            var prevAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, identity.CreationTimeUtcTicks, port, proto, fam, addr, null, force, false, now, confirmHint);
            var prev = new PortFreeResult(SchemaVersion, "port.free", mode, status, false, dryRun,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, prevAuth,
                null, null, null, null,
                $"{(dryRun ? "Dry-run" : "Preview")}: would {(force ? "force-terminate" : "gracefully stop")} PID {ownerPid} ({identity.Name ?? "unknown"}) to free port {port}/{proto}. No mutation performed.",
                sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, prev.Status, false, ownerPid, identity.CreationTimeUtcTicks, port, policy.ReasonCode, null, sw.ElapsedMilliseconds);
            return Task.FromResult(prev);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            var canAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, null);
            return Task.FromResult(new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Cancelled, false, false,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, canAuth, null, null, false, "CANCELLED",
                $"port.free on port {port}/{proto} was cancelled before mutation.", sw.ElapsedMilliseconds, now));
        }

        long? liveTicks = _backend.ReadCreationTimeTicksOnHandle(insp.Handle);
        if (!liveTicks.HasValue || liveTicks.Value != expectedCreationTicks!.Value)
        {
            var chgAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, force, false, now, confirmHint);
            var chg = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.TargetChanged, false, false,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, chgAuth,
                null, null, null, "TARGET_IDENTITY_MISMATCH",
                $"Process identity mismatch for port {port} owner PID {ownerPid}: expected creation ticks {expectedCreationTicks}, observed {liveTicks?.ToString() ?? "null"}. Mutation aborted.",
                sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, chg.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, chg.ErrorCode, sw.ElapsedMilliseconds);
            return Task.FromResult(chg);
        }

        string singleUseKey = $"portfree:{port}:{proto}:{ownerPid}:{liveTicks.Value}:{(force ? "force" : "graceful")}";
        if (!_consumedAuthorizations.TryAdd(singleUseKey, now))
        {
            var repAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, force, true, now, null);
            var rep = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Blocked, false, false,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, repAuth,
                null, null, null, "AUTHORIZATION_ALREADY_CONSUMED",
                $"Single-use authorization for port.free {port}/{proto} (PID {ownerPid}) was already consumed.", sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, rep.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, rep.ErrorCode, sw.ElapsedMilliseconds);
            return Task.FromResult(rep);
        }

        if (!force)
        {
            IReadOnlyList<IntPtr> windows = _backend.FindClosableTopLevelWindows(ownerPid);
            if (windows.Count == 0)
            {
                var unsupAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, false, true, now, null);
                var unsup = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.GracefulStopUnsupported, false, false,
                    port, proto, fam, addr, pidFilter, false, verifiedSummaries, 1, identity, policy, unsupAuth,
                    null, null, false, "GRACEFUL_STOP_UNSUPPORTED",
                    $"Port {port}/{proto} owner PID {ownerPid} ({identity.Name ?? "unknown"}) has no closable top-level GUI window. Use explicit '--force' to force-terminate.",
                    sw.ElapsedMilliseconds, now);
                EmitAudit("port.free", mode, unsup.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, unsup.ErrorCode, sw.ElapsedMilliseconds);
                return Task.FromResult(unsup);
            }

            (int posted, string? postErr) = _backend.PostWmCloseToWindows(windows);
            if (posted <= 0)
            {
                var failAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, false, true, now, null);
                var fail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, false,
                    port, proto, fam, addr, pidFilter, false, verifiedSummaries, 1, identity, policy, failAuth,
                    null, null, false, "WM_CLOSE_FAILED", $"Failed to post WM_CLOSE to PID {ownerPid}: {postErr}.", sw.ElapsedMilliseconds, now);
                EmitAudit("port.free", mode, fail.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, fail.ErrorCode, sw.ElapsedMilliseconds);
                return Task.FromResult(fail);
            }
        }
        else
        {
            (bool termOk, _, string? termErr) = _backend.TerminateProcessOnHandle(insp.Handle, 1);
            if (!termOk)
            {
                var failAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, true, true, now, null);
                var fail = new PortFreeResult(SchemaVersion, "port.free", mode, NativeMutationStatus.Failed, false, false,
                    port, proto, fam, addr, pidFilter, true, verifiedSummaries, 1, identity, policy, failAuth,
                    null, null, false, "TERMINATE_FAILED", $"TerminateProcess failed for PID {ownerPid}: {termErr}.", sw.ElapsedMilliseconds, now);
                EmitAudit("port.free", mode, fail.Status, false, ownerPid, liveTicks, port, policy.ReasonCode, fail.ErrorCode, sw.ElapsedMilliseconds);
                return Task.FromResult(fail);
            }
        }

        (bool exited, _, bool waitCancelled) = _backend.WaitForExitOnHandle(insp.Handle, _exitWaitTimeout, cancellationToken);
        if (!exited)
        {
            string st = waitCancelled ? NativeMutationStatus.Cancelled : NativeMutationStatus.ProcessExitUnconfirmed;
            var uncAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, force, true, now, null);
            var unc = new PortFreeResult(SchemaVersion, "port.free", mode, st, true, false,
                port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, uncAuth,
                st, null, false, waitCancelled ? "WAIT_CANCELLED" : "EXIT_UNCONFIRMED",
                $"Process PID {ownerPid} exit was not confirmed within {_exitWaitTimeout.TotalSeconds:F1}s.", sw.ElapsedMilliseconds, now);
            EmitAudit("port.free", mode, unc.Status, true, ownerPid, liveTicks, port, policy.ReasonCode, unc.ErrorCode, sw.ElapsedMilliseconds);
            return Task.FromResult(unc);
        }

        // Post-action socket state verification (brief bounded settle poll up to 500ms if socket table lags kernel cleanup)
        string postState = NativeMutationStatus.ProcessExitedPortReleased;
        int? reboundPid = null;
        for (int poll = 0; poll < 5; poll++)
        {
            (var postAll, _) = _backend.EnumeratePortEndpoints();
            var postMatches = postAll.Where(e =>
                e.LocalPort == port
                && string.Equals(e.Protocol, proto, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.State, proto == "tcp" ? "LISTEN" : "BOUND", StringComparison.OrdinalIgnoreCase)
                && (fam is null || string.Equals(e.AddressFamily, fam, StringComparison.OrdinalIgnoreCase))
                && (addr is null || string.Equals(e.LocalAddress, addr, StringComparison.OrdinalIgnoreCase)))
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

        string postMsg = postState switch
        {
            NativeMutationStatus.ProcessExitedPortReleased => $"PID {ownerPid} ({identity.Name ?? "unknown"}) exited and port {port}/{proto} is confirmed released.",
            NativeMutationStatus.ProcessExitedPortRebound => $"PID {ownerPid} exited, but port {port}/{proto} was rebound by PID {reboundPid}.",
            _ => $"PID {ownerPid} exited, but port {port}/{proto} is still present in the socket table."
        };
        var okAuth = new MutationAuthorizationRecord(authId, "port.free", mode, ownerPid, expectedCreationTicks, port, proto, fam, addr, null, force, true, now, null);
        var okRes = new PortFreeResult(SchemaVersion, "port.free", mode, postState, true, false,
            port, proto, fam, addr, pidFilter, force, verifiedSummaries, 1, identity, policy, okAuth,
            postState, reboundPid, true, null, postMsg, sw.ElapsedMilliseconds, now);
        EmitAudit("port.free", mode, okRes.Status, true, ownerPid, liveTicks, port, policy.ReasonCode, null, sw.ElapsedMilliseconds);
        return Task.FromResult(okRes);
    }

    private static PortFreeEndpointSummary ToEndpointSummary(Win32SystemObservabilityInterop.RawPortEndpoint e)
        => new(e.Protocol, e.AddressFamily, e.LocalAddress, e.LocalPort, e.RemoteAddress, e.RemotePort, e.State ?? "UNKNOWN", e.OwningPid, null, null, e.ScopeId);
}
