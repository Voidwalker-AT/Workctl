using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

/// <summary>
/// Complete 12-field identity binding an actionable development service endpoint (Phase 4B.1 Section 5).
/// </summary>
public sealed record ActionableEndpointIdentity(
    string WorkspaceId,
    string SessionId,
    string ComponentId,
    string ServiceKey,
    int ProcessPid,
    long ProcessCreationUtcTicks,
    string Transport,
    string AddressFamily,
    string LocalAddress,
    int LocalPort,
    DateTimeOffset ObservedAtUtc,
    long ContextGeneration)
{
    public static ActionableEndpointIdentity FromObserved(
        ObservedDevelopmentService service,
        ObservedServiceEndpoint endpoint,
        long contextGeneration = 0)
    {
        return new ActionableEndpointIdentity(
            WorkspaceId: service.WorkspaceId ?? string.Empty,
            SessionId: service.SessionId ?? string.Empty,
            ComponentId: service.ComponentId ?? service.ComponentRoot ?? string.Empty,
            ServiceKey: service.ServiceKey ?? string.Empty,
            ProcessPid: endpoint.OwningPid > 0 ? endpoint.OwningPid : (service.OwningProcess?.Pid ?? 0),
            ProcessCreationUtcTicks: endpoint.OwningProcessCreationUtcTicks > 0
                ? endpoint.OwningProcessCreationUtcTicks
                : (service.OwningProcess?.CreationTimeUtcTicks ?? 0),
            Transport: string.IsNullOrWhiteSpace(endpoint.Transport) ? "tcp" : endpoint.Transport.Trim().ToLowerInvariant(),
            AddressFamily: NormalizeAddressFamily(endpoint.AddressFamily, endpoint.LocalAddress),
            LocalAddress: (endpoint.LocalAddress ?? string.Empty).Trim(),
            LocalPort: endpoint.LocalPort,
            ObservedAtUtc: endpoint.ObservedAtUtc,
            ContextGeneration: contextGeneration);
    }

    internal static string NormalizeAddressFamily(string? declaredFamily, string? rawAddress)
    {
        string fam = (declaredFamily ?? string.Empty).Trim();
        if (fam.Contains("v6", StringComparison.OrdinalIgnoreCase) || fam.Contains("InterNetworkV6", StringComparison.OrdinalIgnoreCase))
            return "IPv6";
        if (fam.Contains("v4", StringComparison.OrdinalIgnoreCase) || fam.Contains("InterNetwork", StringComparison.OrdinalIgnoreCase))
            return "IPv4";

        string cleaned = (rawAddress ?? string.Empty).Trim().Trim('[', ']');
        if (IPAddress.TryParse(cleaned, out IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                return "IPv4";
            return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
        }
        return fam;
    }
}

/// <summary>
/// Fresh revalidation context supplied immediately before external browser execution.
/// </summary>
public sealed record EndpointRevalidationContext(
    SessionDevelopmentServiceSnapshot? FreshSnapshot,
    bool SessionClosed,
    string? CurrentWorkspaceId,
    string? CurrentComponentId,
    long CurrentContextGeneration,
    DateTimeOffset NowUtc,
    TimeSpan? MaxObservationAge = null,
    bool ObservationUnavailable = false,
    bool? WildcardMappingVerified = null)
{
    public static readonly TimeSpan DefaultMaxObservationAge = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Presentation-only eligibility snapshot. May be used by UI to render enabled/disabled hints
/// from cached state, but NEVER authorizes external execution.
/// </summary>
public sealed record EndpointPresentationEligibility(
    bool LooksEligible,
    string ReasonCode,
    string UserMessage,
    HttpEvidenceKind HttpEvidence,
    Uri? PreviewDisplayUri,
    string? BindScopeNote);

/// <summary>
/// Typed request for authoritative endpoint execution through <see cref="IEndpointActionAuthority"/>.
/// </summary>
public sealed record EndpointActionRequest(
    ObservedDevelopmentService? Service,
    ObservedServiceEndpoint? Endpoint,
    ActionableEndpointIdentity? ExpectedIdentity,
    bool ExplicitUserGesture,
    Func<ActionableEndpointIdentity, EndpointRevalidationContext>? RevalidateOwnership,
    string? CandidateUrl = null,
    string? BrowserTargetHostOverride = null,
    bool WildcardMappingVerified = false,
    string RouteName = "unknown");

/// <summary>
/// Single shared authoritative endpoint action contract for all production UI and command routes
/// (Services -> Open in Browser, Services -> Preview -> Open in Browser, Command Palette).
/// </summary>
public interface IEndpointActionAuthority
{
    EndpointPresentationEligibility EvaluatePresentationEligibility(
        ObservedDevelopmentService? service,
        ObservedServiceEndpoint? endpoint,
        bool wildcardMappingVerified = false);

    BrowserLaunchDecision AuthorizeExecution(EndpointActionRequest request);

    BrowserLaunchDecision TryExecuteBrowserLaunch(
        EndpointActionRequest request,
        ISystemBrowserLauncher launcher,
        out bool launched,
        out string? launchError);

    Task<(BrowserLaunchDecision Decision, bool Launched, string? LaunchError)> TryExecuteBrowserLaunchAsync(
        ObservedDevelopmentService? service,
        ObservedServiceEndpoint? endpoint,
        ActionableEndpointIdentity? expectedIdentity,
        bool explicitUserGesture,
        Func<ActionableEndpointIdentity, CancellationToken, Task<EndpointRevalidationContext>> revalidateAsync,
        ISystemBrowserLauncher launcher,
        string? candidateUrl = null,
        string? browserTargetHostOverride = null,
        bool wildcardMappingVerified = false,
        string routeName = "unknown",
        CancellationToken cancellationToken = default,
        Func<bool>? isContextStillValid = null);
}

/// <summary>
/// Shared, fail-closed endpoint action authority (Phase 4B.1 Sections 4, 5, 6, 8, 13).
/// Residual TOCTOU boundary: OS socket observation and external ShellExecute browser launch are
/// distinct OS operations; bounded fresh revalidation immediately before launch narrows but
/// cannot mathematically eliminate the OS-level TOCTOU race window.
/// </summary>
public sealed class DevelopmentServiceActionAuthority : IEndpointActionAuthority
{
    public const string ResidualToctouDisclosure =
        "Bounded fresh ownership revalidation runs immediately before ShellExecute launch; " +
        "an OS-level TOCTOU window still exists between final socket observation and browser connection.";

    private static readonly char[] ForbiddenChars =
        [' ', '\t', '\r', '\n', '"', '\'', '<', '>', '|', '&', ';', '`', '$', '\0'];

    public static DevelopmentServiceActionAuthority Shared { get; } = new();

    private readonly ConcurrentDictionary<string, byte> _inFlightKeys = new(StringComparer.OrdinalIgnoreCase);

    public EndpointPresentationEligibility EvaluatePresentationEligibility(
        ObservedDevelopmentService? service,
        ObservedServiceEndpoint? endpoint,
        bool wildcardMappingVerified = false)
    {
        if (service is null)
            return new(false, "no_observed_service", "No live observed service is selected.", HttpEvidenceKind.TcpListenerObserved, null, null);

        if (service.LifecycleState is not (DevServiceLifecycleState.Running or DevServiceLifecycleState.Responding))
            return new(false, "service_not_running", $"Service state is {service.LifecycleState}.", HttpEvidenceKind.TcpListenerObserved, null, null);

        if (service.OwnershipConfidence != DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint)
            return new(false, "ownership_not_verified", $"Service ownership is {service.OwnershipConfidence}.", HttpEvidenceKind.TcpListenerObserved, null, null);

        if (endpoint is null)
            return new(false, "no_observed_endpoint", "No observed listening endpoint is available.", HttpEvidenceKind.TcpListenerObserved, null, null);

        if (endpoint.IsStale)
            return new(false, "stale_endpoint", "Observed endpoint is stale.", endpoint.HttpEvidence, null, null);

        HttpEvidenceKind httpEvidence = ClassifyHttpEvidence(service, endpoint);
        if (httpEvidence is not (HttpEvidenceKind.HttpDeclared or HttpEvidenceKind.HttpResponseObserved))
        {
            return new(
                false,
                "missing_positive_http_evidence",
                "Endpoint lacks positive HTTP evidence (arbitrary TCP sockets are not opened as web URLs).",
                httpEvidence,
                null,
                null);
        }

        if (!TryBuildVerifiedDestinationUri(
                service,
                endpoint,
                candidateUrl: null,
                hostOverride: null,
                wildcardMappingVerified: endpoint.WildcardLoopbackVerified || wildcardMappingVerified,
                out Uri? uri,
                out string? bindScopeNote,
                out string? denyCode,
                out string? denyMsg))
        {
            return new(false, denyCode ?? "invalid_destination", denyMsg ?? "Endpoint destination could not be verified.", httpEvidence, null, bindScopeNote);
        }

        return new(true, "presentation_eligible", $"Eligible for revalidated launch: {uri!.AbsoluteUri}", httpEvidence, uri, bindScopeNote);
    }

    public BrowserLaunchDecision AuthorizeExecution(EndpointActionRequest request)
    {
        if (request is null)
            return Deny("null_request", "Browser launch request was missing.");

        if (!request.ExplicitUserGesture)
            return Deny("no_explicit_user_gesture", "System browser opening requires an explicit user action.");

        if (request.RevalidateOwnership is null)
            return Deny("missing_ownership_revalidator", "Cannot open in browser: fresh ownership revalidator is required.");

        if (request.Service is null)
            return Deny("no_observed_service", "Cannot open in browser: no live observed service is selected.");

        if (request.Endpoint is null)
            return Deny("no_observed_endpoint", "Cannot open in browser: no observed listening endpoint is available.");

        if (request.Endpoint.IsStale)
            return Deny("stale_endpoint", "Cannot open in browser: observed endpoint is stale.");

        ActionableEndpointIdentity expected = request.ExpectedIdentity
            ?? ActionableEndpointIdentity.FromObserved(request.Service, request.Endpoint);

        EndpointRevalidationContext reval;
        try
        {
            reval = request.RevalidateOwnership(expected);
        }
        catch
        {
            return Deny("ownership_revalidation_failed", "Cannot open in browser: live ownership revalidation threw an error.");
        }

        return EvaluateWithRevalidation(request, expected, reval);
    }

    public BrowserLaunchDecision TryExecuteBrowserLaunch(
        EndpointActionRequest request,
        ISystemBrowserLauncher launcher,
        out bool launched,
        out string? launchError)
    {
        launched = false;
        launchError = null;
        if (launcher is null)
            throw new ArgumentNullException(nameof(launcher));
        if (request is null)
            return Deny("null_request", "Browser launch request was missing.");

        string flightKey = BuildFlightKey(request.Service, request.Endpoint, request.ExpectedIdentity);
        if (!_inFlightKeys.TryAdd(flightKey, 1))
            return Deny("launch_already_in_progress", "A browser launch for this endpoint is already in progress.");

        try
        {
            BrowserLaunchDecision decision = AuthorizeExecution(request);
            if (!decision.Allowed || decision.SanitizedUri is null)
                return decision;

            launched = launcher.Launch(decision.SanitizedUri, out launchError);
            if (!launched)
            {
                return decision with
                {
                    Allowed = false,
                    ReasonCode = "launcher_execution_failed",
                    UserMessage = launchError ?? "System browser launcher reported failure."
                };
            }
            return decision;
        }
        finally
        {
            _inFlightKeys.TryRemove(flightKey, out _);
        }
    }

    public async Task<(BrowserLaunchDecision Decision, bool Launched, string? LaunchError)> TryExecuteBrowserLaunchAsync(
        ObservedDevelopmentService? service,
        ObservedServiceEndpoint? endpoint,
        ActionableEndpointIdentity? expectedIdentity,
        bool explicitUserGesture,
        Func<ActionableEndpointIdentity, CancellationToken, Task<EndpointRevalidationContext>> revalidateAsync,
        ISystemBrowserLauncher launcher,
        string? candidateUrl = null,
        string? browserTargetHostOverride = null,
        bool wildcardMappingVerified = false,
        string routeName = "unknown",
        CancellationToken cancellationToken = default,
        Func<bool>? isContextStillValid = null)
    {
        if (launcher is null)
            throw new ArgumentNullException(nameof(launcher));
        if (!explicitUserGesture)
            return (Deny("no_explicit_user_gesture", "System browser opening requires an explicit user action."), false, null);
        if (revalidateAsync is null)
            return (Deny("missing_ownership_revalidator", "Cannot open in browser: fresh ownership revalidator is required."), false, null);
        if (service is null)
            return (Deny("no_observed_service", "Cannot open in browser: no live observed service is selected."), false, null);
        if (endpoint is null)
            return (Deny("no_observed_endpoint", "Cannot open in browser: no observed listening endpoint is available."), false, null);

        if (cancellationToken.IsCancellationRequested || (isContextStillValid is not null && !isContextStillValid()))
            return (Deny("revalidation_cancelled", "Browser launch cancelled before ownership revalidation."), false, null);

        ActionableEndpointIdentity expected = expectedIdentity
            ?? ActionableEndpointIdentity.FromObserved(service, endpoint);

        string flightKey = BuildFlightKey(service, endpoint, expected);
        if (!_inFlightKeys.TryAdd(flightKey, 1))
            return (Deny("launch_already_in_progress", "A browser launch for this endpoint is already in progress."), false, null);

        try
        {
            EndpointRevalidationContext reval;
            try
            {
                reval = await revalidateAsync(expected, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return (Deny("revalidation_cancelled", "Browser launch cancelled during ownership revalidation."), false, null);
            }
            catch
            {
                return (Deny("ownership_revalidation_failed", "Cannot open in browser: live ownership revalidation failed."), false, null);
            }

            if (cancellationToken.IsCancellationRequested || (isContextStillValid is not null && !isContextStillValid()))
                return (Deny("revalidation_cancelled", "Browser launch cancelled after ownership revalidation."), false, null);

            var req = new EndpointActionRequest(
                Service: service,
                Endpoint: endpoint,
                ExpectedIdentity: expected,
                ExplicitUserGesture: explicitUserGesture,
                RevalidateOwnership: _ => reval,
                CandidateUrl: candidateUrl,
                BrowserTargetHostOverride: browserTargetHostOverride,
                WildcardMappingVerified: reval.WildcardMappingVerified ?? false,
                RouteName: routeName);

            BrowserLaunchDecision decision = EvaluateWithRevalidation(req, expected, reval);
            if (!decision.Allowed || decision.SanitizedUri is null)
                return (decision, false, null);

            // Final pre-launch cancellation and UI/session context gate immediately before ShellExecute.
            if (cancellationToken.IsCancellationRequested || (isContextStillValid is not null && !isContextStillValid()))
                return (Deny("launch_cancelled_before_execution", "Browser launch cancelled immediately before external execution."), false, null);

            bool launched = launcher.Launch(decision.SanitizedUri, out string? launchError);
            if (!launched)
            {
                var failed = decision with
                {
                    Allowed = false,
                    ReasonCode = "launcher_execution_failed",
                    UserMessage = launchError ?? "System browser launcher reported failure."
                };
                return (failed, false, launchError);
            }

            return (decision, true, null);
        }
        finally
        {
            _inFlightKeys.TryRemove(flightKey, out _);
        }
    }

    private static BrowserLaunchDecision EvaluateWithRevalidation(
        EndpointActionRequest request,
        ActionableEndpointIdentity expected,
        EndpointRevalidationContext reval)
    {
        if (reval is null)
            return Deny("ownership_revalidation_failed", "Cannot open in browser: ownership revalidation returned no context.");

        if (reval.SessionClosed)
            return Deny("session_closed", "Cannot open in browser: owning terminal session is closed.");

        if (reval.ObservationUnavailable || reval.FreshSnapshot is null || reval.FreshSnapshot.ObservationUnavailable)
            return Deny("observation_unavailable", "Cannot open in browser: live process/socket observation is currently unavailable.");

        if (!string.IsNullOrWhiteSpace(expected.WorkspaceId) &&
            !string.IsNullOrWhiteSpace(reval.CurrentWorkspaceId) &&
            !string.Equals(expected.WorkspaceId, reval.CurrentWorkspaceId, StringComparison.OrdinalIgnoreCase))
        {
            return Deny("workspace_changed", "Cannot open in browser: active workspace changed since endpoint was observed.");
        }

        if (!string.IsNullOrWhiteSpace(expected.ComponentId) &&
            !string.IsNullOrWhiteSpace(reval.CurrentComponentId) &&
            !string.Equals(expected.ComponentId, reval.CurrentComponentId, StringComparison.OrdinalIgnoreCase))
        {
            return Deny("component_changed", "Cannot open in browser: active component changed since endpoint was observed.");
        }

        if (expected.ContextGeneration > 0 &&
            reval.CurrentContextGeneration > 0 &&
            expected.ContextGeneration != reval.CurrentContextGeneration)
        {
            return Deny("context_generation_changed", "Cannot open in browser: workspace context changed while authorizing launch.");
        }

        SessionDevelopmentServiceSnapshot fresh = reval.FreshSnapshot;
        if (!string.IsNullOrWhiteSpace(expected.SessionId) &&
            !string.Equals(fresh.SessionId, expected.SessionId, StringComparison.OrdinalIgnoreCase))
        {
            return Deny("endpoint_belongs_to_another_session", "Cannot open in browser: endpoint belongs to a different terminal session.");
        }

        // Locate exact service in fresh snapshot
        ObservedDevelopmentService? currentSvc = fresh.Services.FirstOrDefault(s =>
            string.Equals(s.ServiceKey, expected.ServiceKey, StringComparison.OrdinalIgnoreCase));
        if (currentSvc is null)
            return Deny("service_not_found_in_fresh_snapshot", "Cannot open in browser: service is no longer present in live observation.");

        if (!string.IsNullOrWhiteSpace(expected.SessionId) &&
            !string.Equals(currentSvc.SessionId, expected.SessionId, StringComparison.OrdinalIgnoreCase))
        {
            return Deny("endpoint_belongs_to_another_session", "Cannot open in browser: service belongs to another terminal session.");
        }

        string currentComp = currentSvc.ComponentId ?? currentSvc.ComponentRoot ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(expected.ComponentId) &&
            !string.IsNullOrWhiteSpace(currentComp) &&
            !string.Equals(currentComp, expected.ComponentId, StringComparison.OrdinalIgnoreCase))
        {
            return Deny("endpoint_belongs_to_another_component", "Cannot open in browser: service belongs to another component.");
        }

        if (currentSvc.LifecycleState is not (DevServiceLifecycleState.Running or DevServiceLifecycleState.Responding))
            return Deny("service_not_running", $"Cannot open in browser while service state is {currentSvc.LifecycleState}.");

        if (currentSvc.OwnershipConfidence != DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint)
            return Deny("ownership_not_verified", $"Cannot open in browser: service ownership is {currentSvc.OwnershipConfidence}.");

        // Verify exact process identity (rejects exited processes and PID reuse)
        if (expected.ProcessPid <= 0 || expected.ProcessCreationUtcTicks <= 0)
            return Deny("invalid_process_identity", "Cannot open in browser: owning process identity is incomplete.");

        bool serviceProcessMatches = currentSvc.OwningProcess is { } curProc &&
            curProc.Pid == expected.ProcessPid &&
            curProc.CreationTimeUtcTicks == expected.ProcessCreationUtcTicks;

        // Verify exact endpoint in fresh service record
        ObservedServiceEndpoint? currentEp = currentSvc.ObservedEndpoints.FirstOrDefault(e =>
            e.LocalPort == expected.LocalPort &&
            AddressesMatchExact(e.LocalAddress, expected.LocalAddress) &&
            string.Equals(
                ActionableEndpointIdentity.NormalizeAddressFamily(e.AddressFamily, e.LocalAddress),
                expected.AddressFamily,
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(
                string.IsNullOrWhiteSpace(e.Transport) ? "tcp" : e.Transport.Trim(),
                expected.Transport,
                StringComparison.OrdinalIgnoreCase));

        if (currentEp is null)
            return Deny("endpoint_not_listening_or_changed", "Cannot open in browser: exact listening endpoint is no longer active on this service.");

        if (currentEp.IsStale)
            return Deny("stale_endpoint", "Cannot open in browser: observed endpoint is stale.");

        bool endpointOwnerMatches = currentEp.OwningPid == expected.ProcessPid &&
            currentEp.OwningProcessCreationUtcTicks == expected.ProcessCreationUtcTicks;

        if (!serviceProcessMatches && !endpointOwnerMatches)
            return Deny("process_identity_mismatch", "Cannot open in browser: owning process exited or PID was reused.");

        if (!endpointOwnerMatches)
            return Deny("endpoint_owner_mismatch", "Cannot open in browser: listening port is now owned by a different process.");

        // Check observation freshness (both snapshot timestamp and endpoint timestamp must be fresh)
        TimeSpan maxAge = reval.MaxObservationAge ?? EndpointRevalidationContext.DefaultMaxObservationAge;
        DateTimeOffset observedAt = currentEp.ObservedAtUtc != default ? currentEp.ObservedAtUtc : fresh.ObservedAtUtc;
        if (fresh.ObservedAtUtc != default && observedAt != default && fresh.ObservedAtUtc < observedAt)
            observedAt = fresh.ObservedAtUtc;
        if (observedAt == default || (reval.NowUtc - observedAt) > maxAge)
            return Deny("observation_expired", "Cannot open in browser: endpoint observation has expired; refresh required.");

        // Check positive HTTP evidence (strictly excludes generic non-HTTP sockets and misleading "api" names)
        HttpEvidenceKind httpEvidence = ClassifyHttpEvidence(currentSvc, currentEp);
        if (httpEvidence is not (HttpEvidenceKind.HttpDeclared or HttpEvidenceKind.HttpResponseObserved))
            return Deny("missing_positive_http_evidence", "Cannot open in browser: endpoint lacks positive HTTP evidence (arbitrary TCP sockets are not opened as web URLs).");

        // Section 8 (RC.3): Single authoritative wildcard loopback result.
        // If fresh revalidation explicitly supplies a boolean (true/false), it is authoritative
        // and a fresh negative (false) CANNOT be overridden by an earlier positive snapshot flag.
        // Otherwise defer to the fresh snapshot endpoint's live OS-wide unshadowed observation.
        bool wildcardAllowed = reval.WildcardMappingVerified ?? currentEp.WildcardLoopbackVerified;
        if (!TryBuildVerifiedDestinationUri(
                currentSvc,
                currentEp,
                request.CandidateUrl,
                request.BrowserTargetHostOverride,
                wildcardAllowed,
                out Uri? verifiedUri,
                out string? bindScopeNote,
                out string? denyCode,
                out string? denyMsg))
        {
            return Deny(denyCode ?? "invalid_destination", denyMsg ?? "Cannot open in browser: destination validation failed.");
        }

        return new BrowserLaunchDecision(
            Allowed: true,
            ReasonCode: "allowed_verified_loopback_http",
            UserMessage: $"Verified loopback endpoint ready to open: {verifiedUri!.AbsoluteUri}",
            SanitizedUri: verifiedUri,
            BindScopeNote: bindScopeNote,
            ResidualToctouNote: ResidualToctouDisclosure,
            HttpEvidence: httpEvidence);
    }

    /// <summary>
    /// Strict HTTP evidence classification (Phase 4B.1 Sections 7 &amp; 8).
    /// Generic node/python non-HTTP sockets and misleading service names containing "api" are NEVER promoted.
    /// </summary>
    public static HttpEvidenceKind ClassifyHttpEvidence(ObservedDevelopmentService? service, ObservedServiceEndpoint? endpoint)
    {
        if (service is null || endpoint is null)
            return HttpEvidenceKind.TcpListenerObserved;

        string procName = service.OwningProcess?.ProcessName ?? string.Empty;
        if (IsNonHttpInfrastructureProcess(procName))
            return HttpEvidenceKind.TcpListenerObserved;

        // 1. Authoritative HTTP response observed (never fabricated from TCP observation)
        if (endpoint.HttpEvidence == HttpEvidenceKind.HttpResponseObserved ||
            (!string.IsNullOrWhiteSpace(endpoint.ProtocolNote) &&
             (endpoint.ProtocolNote.Contains("http-response-observed", StringComparison.OrdinalIgnoreCase) ||
              endpoint.ProtocolNote.Contains("http-verified", StringComparison.OrdinalIgnoreCase) ||
              endpoint.ProtocolNote.Contains("https-verified", StringComparison.OrdinalIgnoreCase))))
        {
            return HttpEvidenceKind.HttpResponseObserved;
        }

        // 2. Explicit HTTP/HTTPS declaration on endpoint
        if (endpoint.HttpEvidence == HttpEvidenceKind.HttpDeclared ||
            (!string.IsNullOrWhiteSpace(endpoint.ProtocolNote) &&
             (endpoint.ProtocolNote.Contains("http-declared", StringComparison.OrdinalIgnoreCase) ||
              endpoint.ProtocolNote.Contains("https-declared", StringComparison.OrdinalIgnoreCase))))
        {
            return HttpEvidenceKind.HttpDeclared;
        }

        // 3. Matching declared hint on the exact observed port with explicit HTTP/HTTPS URL or known HTTP web framework
        foreach (DeclaredServiceEndpointHint hint in service.DeclaredHints)
        {
            if (hint.DeclaredPort == endpoint.LocalPort && HasExplicitHttpFrameworkEvidence(hint.CommandHint, hint.ServiceName))
                return HttpEvidenceKind.HttpDeclared;
        }

        // 4. Dedicated web-server executable name itself (e.g., uvicorn.exe, gunicorn, vite) — NEVER generic node.exe/python.exe or displayName "api"
        if (IsDedicatedHttpServerProcessName(procName))
            return HttpEvidenceKind.HttpDeclared;

        if (endpoint.HttpEvidence == HttpEvidenceKind.HttpInferred)
            return HttpEvidenceKind.HttpInferred;

        return HttpEvidenceKind.TcpListenerObserved;
    }

    private static bool TryBuildVerifiedDestinationUri(
        ObservedDevelopmentService service,
        ObservedServiceEndpoint endpoint,
        string? candidateUrl,
        string? hostOverride,
        bool wildcardMappingVerified,
        out Uri? verifiedUri,
        out string? bindScopeNote,
        out string? denyCode,
        out string? denyMsg)
    {
        verifiedUri = null;
        bindScopeNote = null;
        denyCode = null;
        denyMsg = null;

        if (endpoint.LocalPort <= 0 || endpoint.LocalPort > 65535)
        {
            denyCode = "invalid_endpoint_port";
            denyMsg = "Cannot open in browser: observed endpoint port is out of range.";
            return false;
        }

        string transport = string.IsNullOrWhiteSpace(endpoint.Transport) ? "tcp" : endpoint.Transport.Trim().ToLowerInvariant();
        if (!string.Equals(transport, "tcp", StringComparison.OrdinalIgnoreCase))
        {
            denyCode = "unsupported_transport";
            denyMsg = $"Cannot open in browser: transport '{transport}' is not supported.";
            return false;
        }

        string rawLocalAddr = (endpoint.LocalAddress ?? string.Empty).Trim();
        string cleanedLocal = rawLocalAddr.Trim('[', ']');
        if (!IPAddress.TryParse(cleanedLocal, out IPAddress? observedIp))
        {
            denyCode = "non_literal_endpoint_address";
            denyMsg = $"Cannot open in browser: observed endpoint address '{rawLocalAddr}' is not a verified IP literal.";
            return false;
        }

        // Normalize IPv4-mapped IPv6 strictly against declared address family
        string declaredFamily = ActionableEndpointIdentity.NormalizeAddressFamily(endpoint.AddressFamily, rawLocalAddr);
        bool isMappedV4 = observedIp.IsIPv4MappedToIPv6;
        if (isMappedV4)
            observedIp = observedIp.MapToIPv4();

        bool actualIsV6 = observedIp.AddressFamily == AddressFamily.InterNetworkV6;
        if ((declaredFamily == "IPv6" && !actualIsV6) || (declaredFamily == "IPv4" && actualIsV6))
        {
            denyCode = "address_family_mismatch";
            denyMsg = $"Cannot open in browser: endpoint address family ({declaredFamily}) mismatches observed IP ({observedIp}).";
            return false;
        }

        bool isWildcardV4 = observedIp.Equals(IPAddress.Any);
        bool isWildcardV6 = observedIp.Equals(IPAddress.IPv6Any);
        string canonicalLiteralHost;
        IPAddress canonicalIp;

        if (isWildcardV4)
        {
            if (!wildcardMappingVerified)
            {
                denyCode = "wildcard_mapping_not_verified";
                denyMsg = $"Cannot open in browser: wildcard listener 0.0.0.0:{endpoint.LocalPort} lacks verified loopback mapping.";
                return false;
            }
            canonicalIp = IPAddress.Loopback;
            canonicalLiteralHost = "127.0.0.1";
            bindScopeNote = $"Wildcard bind 0.0.0.0:{endpoint.LocalPort} (all IPv4 interfaces); verified loopback destination http://127.0.0.1:{endpoint.LocalPort}/.";
        }
        else if (isWildcardV6)
        {
            if (!wildcardMappingVerified)
            {
                denyCode = "wildcard_mapping_not_verified";
                denyMsg = $"Cannot open in browser: wildcard listener [::]:{endpoint.LocalPort} lacks verified loopback mapping.";
                return false;
            }
            canonicalIp = IPAddress.IPv6Loopback;
            canonicalLiteralHost = "[::1]";
            bindScopeNote = $"Wildcard bind [::]:{endpoint.LocalPort} (all IPv6 interfaces); verified loopback destination http://[::1]:{endpoint.LocalPort}/.";
        }
        else if (IPAddress.IsLoopback(observedIp))
        {
            canonicalIp = observedIp;
            canonicalLiteralHost = actualIsV6 ? $"[{observedIp}]" : observedIp.ToString();
            bindScopeNote = $"Loopback bind ({canonicalLiteralHost}:{endpoint.LocalPort}).";
        }
        else
        {
            denyCode = "non_loopback_endpoint_bind";
            denyMsg = $"Cannot open in browser: observed address '{observedIp}' is not a loopback address (LAN/remote binds blocked).";
            return false;
        }

        // Reject arbitrary host overrides (must match exact canonical IP literal if supplied)
        if (!string.IsNullOrWhiteSpace(hostOverride))
        {
            string trimmedOverride = hostOverride.Trim().Trim('[', ']');
            if (!IPAddress.TryParse(trimmedOverride, out IPAddress? overrideIp) ||
                !NormalizeForComparison(overrideIp).Equals(canonicalIp) ||
                overrideIp.AddressFamily != canonicalIp.AddressFamily)
            {
                denyCode = "host_override_rejected";
                denyMsg = $"Cannot open in browser: caller host override '{hostOverride}' does not match verified loopback literal '{canonicalLiteralHost}'.";
                return false;
            }
        }

        // Determine authorized scheme (HTTPS only if explicitly proven by endpoint/hint; never inferred from port!)
        bool httpsProven = HasExplicitHttpsProvenance(service, endpoint);
        string expectedScheme = httpsProven ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;

        // If a candidate URL was supplied, validate it strictly against exact IP literal, scheme, port, no userinfo/query/fragment/path
        if (!string.IsNullOrWhiteSpace(candidateUrl))
        {
            string raw = candidateUrl.Trim();
            if (raw.IndexOfAny(ForbiddenChars) >= 0)
            {
                denyCode = "forbidden_uri_characters";
                denyMsg = "Cannot open in browser: URL contains forbidden characters.";
                return false;
            }
            foreach (char c in raw)
            {
                if (char.IsControl(c))
                {
                    denyCode = "control_character_in_uri";
                    denyMsg = "Cannot open in browser: URL contains control characters.";
                    return false;
                }
            }
            if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? parsed) || parsed is null)
            {
                denyCode = "invalid_uri_syntax";
                denyMsg = "Cannot open in browser: URL failed structured URI validation.";
                return false;
            }
            if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                denyCode = "disallowed_uri_scheme";
                denyMsg = $"Cannot open in browser: scheme '{parsed.Scheme}' is blocked.";
                return false;
            }
            if (string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && !httpsProven)
            {
                denyCode = "unverified_https_scheme";
                denyMsg = "Cannot open in browser: HTTPS scheme is not supported by verified endpoint provenance.";
                return false;
            }
            if (!string.IsNullOrEmpty(parsed.UserInfo))
            {
                denyCode = "embedded_credentials_blocked";
                denyMsg = "Cannot open in browser: URLs with embedded credentials are blocked.";
                return false;
            }
            if (!string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
            {
                denyCode = "unexpected_query_or_fragment";
                denyMsg = "Cannot open in browser: arbitrary query strings and fragments are blocked.";
                return false;
            }
            if (parsed.AbsolutePath != "/" && !string.IsNullOrEmpty(parsed.AbsolutePath))
            {
                denyCode = "unexpected_uri_path";
                denyMsg = "Cannot open in browser: arbitrary path overrides are blocked.";
                return false;
            }
            if (parsed.Port != endpoint.LocalPort)
            {
                denyCode = "port_mismatch";
                denyMsg = $"Cannot open in browser: target port {parsed.Port} does not match verified port {endpoint.LocalPort}.";
                return false;
            }

            // Must be an exact IP literal matching canonicalIp (no DNS 'localhost', no different loopback IP, no family mismatch)
            string hostNoBrackets = parsed.Host.Trim('[', ']');
            if (!IPAddress.TryParse(hostNoBrackets, out IPAddress? parsedIp))
            {
                denyCode = "dns_host_disallowed";
                denyMsg = $"Cannot open in browser: host '{parsed.Host}' is not a verified IP literal.";
                return false;
            }
            if (parsedIp.AddressFamily != canonicalIp.AddressFamily)
            {
                denyCode = "address_family_mismatch";
                denyMsg = $"Cannot open in browser: target address family ({parsedIp.AddressFamily}) mismatches verified endpoint ({canonicalIp.AddressFamily}).";
                return false;
            }
            if (!parsedIp.Equals(canonicalIp))
            {
                denyCode = "loopback_address_mismatch";
                denyMsg = $"Cannot open in browser: target loopback address '{parsedIp}' does not match observed address '{canonicalIp}'.";
                return false;
            }
        }

        string constructed = $"{expectedScheme}://{canonicalLiteralHost}:{endpoint.LocalPort}/";
        if (!Uri.TryCreate(constructed, UriKind.Absolute, out Uri? finalUri) || finalUri is null)
        {
            denyCode = "uri_construction_failed";
            denyMsg = "Cannot open in browser: failed to construct verified loopback URI.";
            return false;
        }

        verifiedUri = finalUri;
        return true;
    }

    private static bool HasExplicitHttpsProvenance(ObservedDevelopmentService service, ObservedServiceEndpoint endpoint)
    {
        if (!string.IsNullOrWhiteSpace(endpoint.ProtocolNote) &&
            (endpoint.ProtocolNote.Contains("https-declared", StringComparison.OrdinalIgnoreCase) ||
             endpoint.ProtocolNote.Contains("https-verified", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        foreach (DeclaredServiceEndpointHint hint in service.DeclaredHints)
        {
            if (hint.DeclaredPort == endpoint.LocalPort &&
                !string.IsNullOrWhiteSpace(hint.CommandHint) &&
                hint.CommandHint.Contains("https://", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasExplicitHttpFrameworkEvidence(string? commandHint, string? serviceName)
    {
        string cmd = (commandHint ?? string.Empty).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(cmd))
            return false;

        if (cmd.Contains("postgres") || cmd.Contains("redis") || cmd.Contains("mongo") ||
            cmd.Contains("mysql") || cmd.Contains("mariadb") || cmd.Contains("amqp") ||
            cmd.Contains("rabbitmq") || cmd.Contains("kafka") || cmd.Contains("ssh") ||
            cmd.Contains("net.createserver") || cmd.Contains("socket.socket"))
        {
            return false;
        }

        return cmd.Contains("vite") || cmd.Contains("next dev") || cmd.Contains("next start") ||
               cmd.Contains("react-scripts") || cmd.Contains("vue-cli") || cmd.Contains("svelte") ||
               cmd.Contains("ng serve") || cmd.Contains("astro") || cmd.Contains("uvicorn") ||
               cmd.Contains("fastapi") || cmd.Contains("flask") || cmd.Contains("django") ||
               cmd.Contains("manage.py runserver") || cmd.Contains("gunicorn") ||
               cmd.Contains("http.server") || cmd.Contains("express") || cmd.Contains("nestjs") ||
               cmd.Contains("kestrel") || cmd.Contains("dotnet run") && cmd.Contains("http://") ||
               cmd.Contains("http://") || cmd.Contains("https://") ||
               cmd.Contains("spring-boot:run");
    }

    private static bool IsDedicatedHttpServerProcessName(string processName)
    {
        string n = processName.Trim().ToLowerInvariant();
        if (n.EndsWith(".exe", StringComparison.Ordinal))
            n = n[..^4];
        return n is "uvicorn" or "gunicorn" or "flask" or "vite" or "caddy" or "nginx" or "httpd" or "iisexpress";
    }

    private static bool IsNonHttpInfrastructureProcess(string processName)
    {
        string n = processName.ToLowerInvariant();
        return n.Contains("postgres") || n.Contains("redis") || n.Contains("mongod") ||
               n.Contains("mysqld") || n.Contains("sqlservr") || n.Contains("sshd") ||
               n.Contains("memcached") || n.Contains("etcd");
    }

    private static IPAddress NormalizeForComparison(IPAddress ip)
        => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    /// <summary>
    /// Section 8 authoritative identity check for preview invalidation: verifies full endpoint identity
    /// (workspace, session, component, service key, lifecycle Running/Responding, VerifiedSessionAndEndpoint,
    /// PID + CreationTicks, exact normalized LocalAddress, AddressFamily, Transport, LocalPort, !IsStale,
    /// and context generation when supplied).
    /// </summary>
    public static bool IsEndpointIdentityStillActive(
        ActionableEndpointIdentity? expected,
        IEnumerable<SessionDevelopmentServiceSnapshot?> freshSnapshots,
        string? expectedWorkspaceId = null,
        long? currentContextGeneration = null)
    {
        if (expected is null || freshSnapshots is null)
            return false;

        if (expected.ProcessPid <= 0 || expected.ProcessCreationUtcTicks <= 0 || expected.LocalPort <= 0)
            return false;

        if (!string.IsNullOrWhiteSpace(expectedWorkspaceId) &&
            !string.IsNullOrWhiteSpace(expected.WorkspaceId) &&
            !string.Equals(expected.WorkspaceId, expectedWorkspaceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (currentContextGeneration is > 0 &&
            expected.ContextGeneration > 0 &&
            expected.ContextGeneration != currentContextGeneration.Value)
        {
            return false;
        }

        foreach (SessionDevelopmentServiceSnapshot? snap in freshSnapshots)
        {
            if (snap is null || snap.ObservationUnavailable)
                continue;

            if (!string.IsNullOrWhiteSpace(expected.SessionId) &&
                !string.Equals(snap.SessionId, expected.SessionId, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (ObservedDevelopmentService svc in snap.Services)
            {
                if (!string.Equals(svc.ServiceKey, expected.ServiceKey, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(expected.SessionId) &&
                    !string.Equals(svc.SessionId, expected.SessionId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(expected.WorkspaceId) &&
                    !string.IsNullOrWhiteSpace(svc.WorkspaceId) &&
                    !string.Equals(svc.WorkspaceId, expected.WorkspaceId, StringComparison.OrdinalIgnoreCase))
                    continue;

                string svcComp = svc.ComponentId ?? svc.ComponentRoot ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(expected.ComponentId) &&
                    !string.IsNullOrWhiteSpace(svcComp) &&
                    !string.Equals(svcComp, expected.ComponentId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (svc.LifecycleState is not (DevServiceLifecycleState.Running or DevServiceLifecycleState.Responding))
                    continue;
                if (svc.OwnershipConfidence != DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint)
                    continue;

                foreach (ObservedServiceEndpoint ep in svc.ObservedEndpoints)
                {
                    if (ep.IsStale)
                        continue;
                    if (ep.LocalPort != expected.LocalPort)
                        continue;
                    if (ep.OwningPid != expected.ProcessPid ||
                        ep.OwningProcessCreationUtcTicks != expected.ProcessCreationUtcTicks)
                        continue;
                    if (!AddressesMatchExact(ep.LocalAddress, expected.LocalAddress))
                        continue;
                    if (!string.Equals(
                            ActionableEndpointIdentity.NormalizeAddressFamily(ep.AddressFamily, ep.LocalAddress),
                            expected.AddressFamily,
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    string epTransport = string.IsNullOrWhiteSpace(ep.Transport) ? "tcp" : ep.Transport.Trim();
                    if (!string.Equals(epTransport, expected.Transport, StringComparison.OrdinalIgnoreCase))
                        continue;

                    return true;
                }
            }
        }

        return false;
    }

    private static bool AddressesMatchExact(string? a, string? b)
    {
        string ca = (a ?? string.Empty).Trim().Trim('[', ']');
        string cb = (b ?? string.Empty).Trim().Trim('[', ']');
        if (IPAddress.TryParse(ca, out IPAddress? ipa) && IPAddress.TryParse(cb, out IPAddress? ipb))
        {
            if (ipa.IsIPv4MappedToIPv6) ipa = ipa.MapToIPv4();
            if (ipb.IsIPv4MappedToIPv6) ipb = ipb.MapToIPv4();
            return ipa.AddressFamily == ipb.AddressFamily && ipa.Equals(ipb);
        }
        return string.Equals(ca, cb, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildFlightKey(
        ObservedDevelopmentService? svc,
        ObservedServiceEndpoint? ep,
        ActionableEndpointIdentity? id)
    {
        if (id is not null)
            return $"{id.SessionId}|{id.ServiceKey}|{id.LocalAddress}|{id.LocalPort}";
        return $"{svc?.SessionId}|{svc?.ServiceKey}|{ep?.LocalAddress}|{ep?.LocalPort}";
    }

    private static BrowserLaunchDecision Deny(string reasonCode, string message)
        => new(false, reasonCode, message, null, null, ResidualToctouDisclosure, HttpEvidenceKind.TcpListenerObserved);
}
