using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

/// <summary>
/// Production SC.4 single-operation elevation broker engine (Sec 8, 10, 15, 16, 17, 18, 22).
/// Shared identically by WorkCtl.ElevationBroker.exe and controlled non-elevated qualification.
/// </summary>
public sealed class ScopedElevationBrokerEngine
{
    private static readonly Regex ValidServiceNameRegex = new(@"^[A-Za-z0-9_.\-$]{1,128}$", RegexOptions.Compiled);

    private readonly INativeServiceControlBackend _backend;
    private readonly IElevatedConfirmationProvider _confirmation;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<int, CancellationToken, Task> _delayAsync;
    private readonly string _expectedCallerSid;
    private readonly int _expectedCallerSessionId;
    private readonly IReadOnlySet<string>? _operatorProtectedServices;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _usedNonces = new(StringComparer.Ordinal);
    private readonly List<ServiceAuditReceipt> _auditReceipts = [];
    private int _operationExecutedFlag;

    public ScopedElevationBrokerEngine(
        INativeServiceControlBackend backend,
        IElevatedConfirmationProvider confirmation,
        string expectedCallerSid,
        int expectedCallerSessionId,
        Func<DateTimeOffset>? clock = null,
        Func<int, CancellationToken, Task>? delayAsync = null,
        IReadOnlySet<string>? operatorProtectedServices = null)
    {
        _backend = backend;
        _confirmation = confirmation;
        _expectedCallerSid = expectedCallerSid;
        _expectedCallerSessionId = expectedCallerSessionId;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _delayAsync = delayAsync ?? ((ms, ct) => Task.Delay(ms, ct));
        _operatorProtectedServices = operatorProtectedServices;
    }

    public IReadOnlyList<ServiceAuditReceipt> AuditReceipts => _auditReceipts;

    public async Task<BrokerResponse> ExecuteSingleOperationAsync(
        BrokerRequest request,
        CancellationToken ct = default,
        int pollBudgetMs = BrokerProtocolConstants.DefaultPollBudgetMs,
        bool enforceSingleOperationPerLaunch = true)
    {
        var sw = Stopwatch.StartNew();
        DateTimeOffset now = _clock();

        if (enforceSingleOperationPerLaunch && Interlocked.Exchange(ref _operationExecutedFlag, 1) != 0)
            return Reject(request, "CONCURRENT_OR_SECOND_REQUEST_REJECTED",
                "Broker executes at most one operation per launch; concurrent or subsequent requests are rejected.", sw, now);

        if (ct.IsCancellationRequested)
            return Reject(request, "CANCELLED_BEFORE_AUTHORIZATION",
                "Operation cancelled before authorization.", sw, now,
                status: ServiceMutationOutcomeStatus.CancelledBeforeAuthorization,
                cancelStatus: ServiceMutationOutcomeStatus.CancelledBeforeAuthorization);

        if (!string.Equals(request.ProtocolVersion, BrokerProtocolConstants.ProtocolVersion, StringComparison.Ordinal))
            return Reject(request, "UNSUPPORTED_PROTOCOL_VERSION", $"Unsupported protocol version '{request.ProtocolVersion}'.", sw, now);

        if (string.IsNullOrWhiteSpace(request.RequestId) || string.IsNullOrWhiteSpace(request.Nonce) || request.Nonce.Length < 12)
            return Reject(request, "INVALID_REQUEST_IDENTITY", "RequestId and single-use Nonce (>=12 chars) are required.", sw, now);

        if (!BrokerProtocolConstants.AllowedCapabilities.Contains(request.CapabilityId, StringComparer.OrdinalIgnoreCase))
            return Reject(request, "CAPABILITY_NOT_ALLOWLISTED", $"Capability '{request.CapabilityId}' is not on the SC.4 allowlist.", sw, now);

        string expectedOp = request.CapabilityId.ToLowerInvariant() switch
        {
            "svc.start" => "start",
            "svc.stop" => "stop",
            "svc.restart" => "restart",
            _ => string.Empty
        };
        if (!string.Equals(request.Operation, expectedOp, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "OPERATION_MISMATCH", $"Operation '{request.Operation}' does not match capability '{request.CapabilityId}'.", sw, now);

        if (string.IsNullOrWhiteSpace(request.CanonicalServiceName) || !ValidServiceNameRegex.IsMatch(request.CanonicalServiceName))
            return Reject(request, "INVALID_SERVICE_NAME", "Service name failed strict canonical syntax validation.", sw, now);

        if (request.ExpiresAtUtc <= now)
            return Reject(request, "REQUEST_EXPIRED", $"Request expired at {request.ExpiresAtUtc:O}.", sw, now);
        if ((request.ExpiresAtUtc - request.CreatedAtUtc).TotalSeconds > BrokerProtocolConstants.MaxRequestLifetimeSeconds ||
            request.CreatedAtUtc > now.AddSeconds(30))
            return Reject(request, "INVALID_REQUEST_LIFETIME", "Request lifetime exceeds broker bounds.", sw, now);

        if (!string.Equals(request.CallerUserSid, _expectedCallerSid, StringComparison.OrdinalIgnoreCase) ||
            request.CallerSessionId != _expectedCallerSessionId ||
            request.CallerPid <= 0)
            return Reject(request, "UNAUTHORIZED_CALLER_IDENTITY", "Caller SID, session ID, or PID failed broker verification.", sw, now);

        if (!_usedNonces.TryAdd(request.Nonce, request.ExpiresAtUtc))
            return Reject(request, "REPLAY_DETECTED", "Single-use request nonce was already seen; replay rejected.", sw, now);

        ServiceQueryResult pre = _backend.InspectService(request.CanonicalServiceName);
        if (pre.NotFound) return Reject(request, "SERVICE_NOT_FOUND", $"Service '{request.CanonicalServiceName}' was not found.", sw, now);
        if (pre.AccessDenied) return Reject(request, "SERVICE_ACCESS_DENIED", $"Access denied inspecting '{request.CanonicalServiceName}'.", sw, now);
        if (pre.Service is null || pre.Error is not null) return Reject(request, "SERVICE_INSPECTION_FAILED", $"Service inspection failed: {pre.Error}.", sw, now);

        var live = pre.Service;
        if (!string.Equals(live.CanonicalServiceName, request.CanonicalServiceName, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_IDENTITY_MISMATCH", $"Live service identity '{live.CanonicalServiceName}' does not match '{request.CanonicalServiceName}'.", sw, now, preState: live.CurrentState);
        if (!string.IsNullOrWhiteSpace(request.ExpectedCurrentState) &&
            !string.Equals(live.CurrentState, request.ExpectedCurrentState, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_STATE_CHANGED", $"Service state changed: expected '{request.ExpectedCurrentState}', observed '{live.CurrentState}'.", sw, now, preState: live.CurrentState);
        if (!string.IsNullOrWhiteSpace(request.ExpectedStartupType) &&
            !string.Equals(live.StartupType, request.ExpectedStartupType, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_CONFIG_CHANGED", $"Service startup type changed: expected '{request.ExpectedStartupType}', observed '{live.StartupType}'.", sw, now, preState: live.CurrentState);
        if (!string.IsNullOrWhiteSpace(request.ExpectedServiceType) &&
            !string.Equals(live.ServiceType, request.ExpectedServiceType, StringComparison.OrdinalIgnoreCase))
            return Reject(request, "SERVICE_TYPE_CHANGED", $"Service type changed: expected '{request.ExpectedServiceType}', observed '{live.ServiceType}'.", sw, now, preState: live.CurrentState);

        ServiceProtectionDecision policy = ServiceProtectionPolicy.Evaluate(live, _operatorProtectedServices);
        if (!policy.Allowed)
            return Reject(request, policy.ReasonCode, policy.ReasonMessage, sw, now, preState: live.CurrentState);

        string op = expectedOp;
        if (op is "stop" or "restart")
        {
            var activeDeps = live.DependentServices.Where(d => !string.Equals(d.CurrentState, "STOPPED", StringComparison.OrdinalIgnoreCase)).ToList();
            if (activeDeps.Count > 0)
                return Reject(request, "ACTIVE_DEPENDENT_SERVICES_CONFLICT",
                    $"Cannot {op} '{live.CanonicalServiceName}': active dependent services ({string.Join(", ", activeDeps.Select(d => d.ServiceName))}).", sw, now, preState: live.CurrentState);
            if (string.Equals(live.CurrentState, "RUNNING", StringComparison.OrdinalIgnoreCase) &&
                !live.AcceptedControls.Contains("STOP", StringComparer.OrdinalIgnoreCase))
                return Reject(request, "SERVICE_DOES_NOT_ACCEPT_STOP", $"Service '{live.CanonicalServiceName}' does not accept STOP.", sw, now, preState: live.CurrentState);
        }

        if (op == "start")
        {
            if (string.Equals(live.StartupType, "Disabled", StringComparison.OrdinalIgnoreCase))
                return Reject(request, "SERVICE_DISABLED", $"Service '{live.CanonicalServiceName}' is Disabled.", sw, now, preState: live.CurrentState);
            var stoppedDeps = new List<string>();
            foreach (string depName in live.Dependencies)
            {
                if (string.IsNullOrWhiteSpace(depName) || depName.StartsWith('+')) continue;
                var depQ = _backend.InspectService(depName);
                if (depQ.Service is null)
                    return Reject(request, "DEPENDENCY_STATE_UNVERIFIED", $"Dependency '{depName}' could not be verified; failing closed.", sw, now, preState: live.CurrentState);
                if (!string.Equals(depQ.Service.CurrentState, "RUNNING", StringComparison.OrdinalIgnoreCase))
                    stoppedDeps.Add(depName);
            }
            if (stoppedDeps.Count > 0)
                return Reject(request, "STOPPED_DEPENDENCY_CONFLICT",
                    $"Starting '{live.CanonicalServiceName}' would implicitly start stopped dependencies ({string.Join(", ", stoppedDeps)}); blocked.", sw, now, preState: live.CurrentState);
        }

        if ((op == "start" && string.Equals(live.CurrentState, "RUNNING", StringComparison.OrdinalIgnoreCase)) ||
            (op == "stop" && string.Equals(live.CurrentState, "STOPPED", StringComparison.OrdinalIgnoreCase)))
        {
            var already = new BrokerResponse(
                BrokerProtocolConstants.ProtocolVersion, request.RequestId, ServiceMutationOutcomeStatus.AlreadyInDesiredState,
                false, false, request.CapabilityId, live.CanonicalServiceName, live.CurrentState, "NO_NATIVE_DISPATCH",
                live.CurrentState, ServiceMutationOutcomeStatus.AlreadyInDesiredState, "NONE", false, null, null,
                sw.ElapsedMilliseconds, 0, 0, null, $"Service '{live.CanonicalServiceName}' is already {live.CurrentState}.", _clock());
            RecordAudit(request, already);
            return already;
        }

        ElevatedConfirmationDecision conf = await _confirmation.ConfirmAsync(request, live, request.ExpectedConsequences, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return Reject(request, "CANCELLED_BEFORE_DISPATCH", "Cancelled before native dispatch.", sw, now, preState: live.CurrentState,
                status: ServiceMutationOutcomeStatus.CancelledBeforeDispatch, cancelStatus: ServiceMutationOutcomeStatus.CancelledBeforeDispatch);
        if (!conf.Confirmed)
            return Reject(request, conf.Code, conf.Detail, sw, now, preState: live.CurrentState);

        if (op == "start") return await ExecuteSingleStepAsync(request, live.CurrentState, true, pollBudgetMs, sw, ct).ConfigureAwait(false);
        if (op == "stop") return await ExecuteSingleStepAsync(request, live.CurrentState, false, pollBudgetMs, sw, ct).ConfigureAwait(false);

        ServiceStepOutcome stopStep = string.Equals(live.CurrentState, "STOPPED", StringComparison.OrdinalIgnoreCase)
            ? new ServiceStepOutcome("stop", false, "ALREADY_STOPPED", ServiceMutationOutcomeStatus.AlreadyInDesiredState, "STOPPED", 0, 0, 0, "Already stopped.")
            : await RunStepAsync(live.CanonicalServiceName, false, pollBudgetMs / 2, ct).ConfigureAwait(false);

        if (!string.Equals(stopStep.VerificationStatus, ServiceMutationOutcomeStatus.VerifiedDesiredState, StringComparison.Ordinal) &&
            !string.Equals(stopStep.VerificationStatus, ServiceMutationOutcomeStatus.AlreadyInDesiredState, StringComparison.Ordinal))
        {
            var failStop = new BrokerResponse(
                BrokerProtocolConstants.ProtocolVersion, request.RequestId, stopStep.VerificationStatus,
                true, true, request.CapabilityId, live.CanonicalServiceName, live.CurrentState, stopStep.NativeResult,
                stopStep.ObservedStateAfter, stopStep.VerificationStatus,
                ct.IsCancellationRequested ? ServiceMutationOutcomeStatus.CancelledAfterDispatchPending : "NONE",
                false, stopStep, null, sw.ElapsedMilliseconds, stopStep.Win32Error, stopStep.ServiceSpecificError,
                stopStep.VerificationStatus, $"Restart aborted because stop phase ended in {stopStep.VerificationStatus}.", _clock());
            RecordAudit(request, failStop);
            return failStop;
        }

        if (ct.IsCancellationRequested)
        {
            var canc = new BrokerResponse(
                BrokerProtocolConstants.ProtocolVersion, request.RequestId, ServiceMutationOutcomeStatus.PartialRestartFailed,
                true, true, request.CapabilityId, live.CanonicalServiceName, live.CurrentState, "STOP_VERIFIED_START_CANCELLED",
                stopStep.ObservedStateAfter, ServiceMutationOutcomeStatus.PartialRestartFailed, ServiceMutationOutcomeStatus.CancelledBeforeDispatch,
                true, stopStep, null, sw.ElapsedMilliseconds, 0, 0, "PARTIAL_RESTART_CANCELLED_BEFORE_START",
                "Restart stopped service, but cancellation prevented start; service remains STOPPED.", _clock());
            RecordAudit(request, canc);
            return canc;
        }

        ServiceStepOutcome startStep = await RunStepAsync(live.CanonicalServiceName, true, pollBudgetMs / 2, ct).ConfigureAwait(false);
        bool startOk = string.Equals(startStep.VerificationStatus, ServiceMutationOutcomeStatus.VerifiedDesiredState, StringComparison.Ordinal);
        string finalStatus = startOk ? ServiceMutationOutcomeStatus.VerifiedDesiredState : ServiceMutationOutcomeStatus.PartialRestartFailed;
        var resp = new BrokerResponse(
            BrokerProtocolConstants.ProtocolVersion, request.RequestId, finalStatus, true, true,
            request.CapabilityId, live.CanonicalServiceName, live.CurrentState, startStep.NativeResult,
            startStep.ObservedStateAfter, finalStatus,
            ct.IsCancellationRequested ? ServiceMutationOutcomeStatus.CancelledAfterDispatchPending : "NONE",
            !startOk, stopStep, startStep, sw.ElapsedMilliseconds, startStep.Win32Error, startStep.ServiceSpecificError,
            startOk ? null : "PARTIAL_RESTART_FAILED",
            startOk ? $"Service '{live.CanonicalServiceName}' restarted and verified RUNNING."
                    : $"PARTIAL_RESTART_FAILED: stopped, but start ended in {startStep.VerificationStatus}.", _clock());
        RecordAudit(request, resp);
        return resp;
    }

    private async Task<BrokerResponse> ExecuteSingleStepAsync(BrokerRequest request, string preState, bool isStart, int pollBudgetMs, Stopwatch sw, CancellationToken ct)
    {
        ServiceStepOutcome step = await RunStepAsync(request.CanonicalServiceName, isStart, pollBudgetMs, ct).ConfigureAwait(false);
        var resp = new BrokerResponse(
            BrokerProtocolConstants.ProtocolVersion, request.RequestId, step.VerificationStatus, true, true,
            request.CapabilityId, request.CanonicalServiceName, preState, step.NativeResult, step.ObservedStateAfter,
            step.VerificationStatus, ct.IsCancellationRequested ? ServiceMutationOutcomeStatus.CancelledAfterDispatchPending : "NONE",
            false, isStart ? null : step, isStart ? step : null, sw.ElapsedMilliseconds, step.Win32Error, step.ServiceSpecificError,
            step.VerificationStatus == ServiceMutationOutcomeStatus.VerifiedDesiredState ? null : step.VerificationStatus,
            step.Detail ?? step.VerificationStatus, _clock());
        RecordAudit(request, resp);
        return resp;
    }

    private async Task<ServiceStepOutcome> RunStepAsync(string serviceName, bool isStart, int pollBudgetMs, CancellationToken ct)
    {
        var stepSw = Stopwatch.StartNew();
        string stepName = isStart ? "start" : "stop";
        string desired = isStart ? "RUNNING" : "STOPPED";
        string pending = isStart ? "START_PENDING" : "STOP_PENDING";

        ServiceDispatchResult disp = isStart ? _backend.StartService(serviceName) : _backend.StopService(serviceName);
        if (!disp.Accepted)
            return new ServiceStepOutcome(stepName, false, ServiceMutationOutcomeStatus.NativeRequestRejected,
                ServiceMutationOutcomeStatus.NativeRequestRejected, null, disp.Win32Error, disp.ServiceSpecificError,
                stepSw.ElapsedMilliseconds, disp.Detail ?? $"Native {stepName} rejected (Win32={disp.Win32Error}).");

        int remainingMs = Math.Max(100, pollBudgetMs);
        string? lastObserved = null;
        for (int iter = 0; iter < 40 && remainingMs > 0; iter++)
        {
            ServiceQueryResult q = _backend.InspectService(serviceName);
            if (q.Service is null || q.Error is not null)
                return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted,
                    ServiceMutationOutcomeStatus.VerificationUnavailable, lastObserved, 0, 0,
                    stepSw.ElapsedMilliseconds, $"Post-action status query failed ({q.Error ?? "unavailable"}).");

            lastObserved = q.Service.CurrentState;
            if (string.Equals(lastObserved, desired, StringComparison.OrdinalIgnoreCase))
                return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted,
                    ServiceMutationOutcomeStatus.VerifiedDesiredState, lastObserved, (int)q.Service.Win32ExitCode,
                    q.Service.ServiceSpecificExitCode, stepSw.ElapsedMilliseconds, $"Verified service '{serviceName}' reached {desired}.");

            if (ct.IsCancellationRequested)
                return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted,
                    ServiceMutationOutcomeStatus.CancelledAfterDispatchPending, lastObserved, 0, 0,
                    stepSw.ElapsedMilliseconds, $"Cancelled after dispatch; service currently {lastObserved}.");

            int waitSlice = q.Service.WaitHintMs > 0 ? Math.Clamp((int)(q.Service.WaitHintMs / 10), 50, 1000) : 150;
            waitSlice = Math.Min(waitSlice, remainingMs);
            try { await _delayAsync(waitSlice, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted,
                    ServiceMutationOutcomeStatus.CancelledAfterDispatchPending, lastObserved, 0, 0,
                    stepSw.ElapsedMilliseconds, $"Cancellation interrupted poll; last observed {lastObserved}.");
            }
            remainingMs -= waitSlice;
        }

        string st = string.Equals(lastObserved, pending, StringComparison.OrdinalIgnoreCase)
            ? ServiceMutationOutcomeStatus.TransitionPending : ServiceMutationOutcomeStatus.Timeout;
        return new ServiceStepOutcome(stepName, true, ServiceMutationOutcomeStatus.NativeRequestAccepted, st, lastObserved, 0, 0,
            stepSw.ElapsedMilliseconds, $"Poll budget elapsed without reaching {desired} (last observed: {lastObserved ?? "UNKNOWN"}).");
    }

    private BrokerResponse Reject(BrokerRequest req, string code, string msg, Stopwatch sw, DateTimeOffset now,
        string? preState = null, string? status = null, string cancelStatus = "NONE")
    {
        var resp = new BrokerResponse(BrokerProtocolConstants.ProtocolVersion, req.RequestId ?? string.Empty,
            status ?? ServiceMutationOutcomeStatus.Blocked, false, false, req.CapabilityId ?? string.Empty,
            req.CanonicalServiceName ?? string.Empty, preState, "NOT_DISPATCHED", preState,
            status ?? ServiceMutationOutcomeStatus.Blocked, cancelStatus, false, null, null,
            sw.ElapsedMilliseconds, 0, 0, code, msg, now);
        RecordAudit(req, resp);
        return resp;
    }

    private void RecordAudit(BrokerRequest req, BrokerResponse resp)
    {
        _auditReceipts.Add(new ServiceAuditReceipt(
            resp.RequestId, resp.CapabilityId, resp.CanonicalServiceName,
            $"sid_verified_session_{req.CallerSessionId}",
            resp.Authorized ? "AUTHORIZED_ELEVATED_CONFIRMED" : (resp.ErrorCode ?? "DENIED"),
            "SC4_SCOPED_ELEVATION_BROKER", resp.PreActionState, resp.NativeResult, resp.PostActionState,
            resp.VerificationStatus, resp.CancellationStatus, resp.DurationMs, resp.Win32Error, resp.ErrorCode, resp.CompletedAtUtc));
    }
}