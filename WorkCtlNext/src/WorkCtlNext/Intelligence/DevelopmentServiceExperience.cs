using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

/// <summary>
/// Presentation state for the read-only Development Services surface (Phase 4B Stage B2).
/// </summary>
public enum DevelopmentServiceSurfaceState
{
    Empty = 0,
    Loading = 1,
    Ready = 2,
    Error = 3,
    Unknown = 4
}

/// <summary>
/// Distinguishes contextual preview targets without introducing a second preview engine
/// or an embedded browser (Phase 4B Stage B3).
/// </summary>
public enum PreviewTargetKind
{
    StaticDocument = 0,
    SourceArtifact = 1,
    VerificationEvidence = 2,
    DeclaredServiceEndpoint = 3,
    ObservedOwnedEndpoint = 4,
    UnavailableEndpoint = 5
}

/// <summary>
/// Plain-language presentation row for a single observed or declared development service.
/// Technical process identity and bind scope remain behind Details; raw command lines,
/// environment variables, and secrets are never surfaced; lifecycle mutation controls are excluded.
/// </summary>
public sealed record DevelopmentServiceCardViewModel(
    string ServiceKey,
    string DisplayName,
    string ComponentName,
    string RuntimeLabel,
    DevServiceLifecycleState LifecycleState,
    string LifecycleBadgeText,
    string ObservedEndpointLabel,
    string OwningSessionLabel,
    DevServiceOwnershipConfidence OwnershipConfidence,
    bool IsLiveObserved,
    bool HasPositiveHttpEvidence,
    bool HasAmbiguousOwnership,
    bool IsStale,
    bool CanCopyVerifiedEndpoint,
    string? VerifiedEndpointDisplay,
    bool CanOpenInBrowser,
    string? BrowserOpenDeniedReason,
    string? PaneId,
    string? ComponentRoot,
    string? BindScopeNote,
    IReadOnlyList<string> DetailLines,
    ObservedDevelopmentService? SourceService = null,
    ObservedServiceEndpoint? PrimaryEndpoint = null,
    DeclaredServiceEndpointHint? SourceDeclaredHint = null);

public sealed record DevelopmentServiceSurfaceModel(
    DevelopmentServiceSurfaceState State,
    string Headline,
    string Subheadline,
    IReadOnlyList<DevelopmentServiceCardViewModel> LiveServices,
    IReadOnlyList<DevelopmentServiceCardViewModel> DeclaredHints,
    string? ErrorMessage = null,
    DateTimeOffset? ObservedAtUtc = null);

/// <summary>
/// Domain-owned pre-launch ownership revalidator extracted from desktop presentation
/// so MainWindow never implements process-identity matching inline and revalidation
/// is independently unit-testable without WPF (Phase 4B Maintainability Audit).
/// </summary>
public static class DevelopmentServiceOwnershipRevalidator
{
    public static bool IsStillOwned(
        ObservedDevelopmentService? candidate,
        SessionDevelopmentServiceSnapshot? latestSnapshot,
        bool sessionExited)
    {
        if (candidate is null || sessionExited || latestSnapshot is null || latestSnapshot.ObservationUnavailable)
            return false;

        ObservedDevelopmentService? current = latestSnapshot.Services.FirstOrDefault(s =>
            string.Equals(s.ServiceKey, candidate.ServiceKey, StringComparison.OrdinalIgnoreCase));

        return current is not null &&
               current.OwnershipConfidence == DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint &&
               current.LifecycleState is DevServiceLifecycleState.Running or DevServiceLifecycleState.Responding &&
               current.OwningProcess is not null &&
               current.OwningProcess.MatchesIdentity(candidate.OwningProcess);
    }
}

/// <summary>
/// Controlled system browser launch seam (Phase 4B Stage B3).
/// Production uses ShellExecute only after ServiceBrowserLaunchPolicy approves;
/// tests inject a recording implementation to assert zero launches on denied actions.
/// </summary>
public interface ISystemBrowserLauncher
{
    bool Launch(Uri validatedLoopbackHttpUri, out string? error);
}

public sealed class ShellExecuteSystemBrowserLauncher : ISystemBrowserLauncher
{
    public bool Launch(Uri validatedLoopbackHttpUri, out string? error)
    {
        error = null;
        if (validatedLoopbackHttpUri is null || !validatedLoopbackHttpUri.IsAbsoluteUri)
        {
            error = "Missing validated URI.";
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = validatedLoopbackHttpUri.AbsoluteUri,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            error = $"System browser launch failed: {ex.GetType().Name}";
            return false;
        }
    }
}

public sealed record BrowserLaunchRequest(
    ObservedDevelopmentService? Service,
    ObservedServiceEndpoint? Endpoint,
    string? CandidateUrl,
    bool ExplicitUserGesture,
    bool PositiveHttpEvidence,
    Func<ObservedDevelopmentService, bool>? RevalidateOwnership = null,
    string? BrowserTargetHostOverride = null);

public sealed record BrowserLaunchDecision(
    bool Allowed,
    string ReasonCode,
    string UserMessage,
    Uri? SanitizedUri,
    string? BindScopeNote);

/// <summary>
/// Strict structured URI and ownership policy for explicit user-triggered system browser opening.
/// Enforces: explicit user gesture, live verified owned loopback HTTP/HTTPS endpoint,
/// positive HTTP evidence, wildcard bind-scope disclosure, and pre-launch ownership revalidation.
/// WorkCtl never sends HTTP requests or probes to validate readiness.
/// </summary>
public static class ServiceBrowserLaunchPolicy
{
    private static readonly char[] ForbiddenChars = [' ', '\t', '\r', '\n', '"', '\'', '<', '>', '|', '&', ';', '`', '$', '\0'];

    public static BrowserLaunchDecision Evaluate(BrowserLaunchRequest request)
    {
        if (request is null)
            return Deny("null_request", "Browser launch request was missing.");

        if (!request.ExplicitUserGesture)
            return Deny("no_explicit_user_gesture", "System browser opening requires an explicit user action.");

        if (request.Service is null)
            return Deny("no_observed_service", "Cannot open in browser: no live observed service is selected.");

        ObservedDevelopmentService svc = request.Service;
        if (svc.LifecycleState != DevServiceLifecycleState.Running &&
            svc.LifecycleState != DevServiceLifecycleState.Responding)
        {
            return Deny("service_not_running", $"Cannot open in browser while service state is {svc.LifecycleState}.");
        }

        if (svc.OwnershipConfidence != DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint)
        {
            return Deny("ownership_not_verified", $"Cannot open in browser: service ownership is {svc.OwnershipConfidence}.");
        }

        if (request.Endpoint is null)
            return Deny("no_observed_endpoint", "Cannot open in browser: no observed listening endpoint is available.");

        ObservedServiceEndpoint ep = request.Endpoint;
        if (ep.IsStale)
            return Deny("stale_endpoint", "Cannot open in browser: observed endpoint is stale.");

        if (ep.LocalPort <= 0 || ep.LocalPort > 65535)
            return Deny("invalid_endpoint_port", "Cannot open in browser: observed endpoint port is out of range.");

        if (!request.PositiveHttpEvidence)
            return Deny("missing_positive_http_evidence", "Cannot open in browser: endpoint lacks positive HTTP evidence (arbitrary TCP sockets are not opened as web URLs).");

        // Determine safe loopback host and disclose wildcard bind scope if applicable.
        string rawLocalAddr = (ep.LocalAddress ?? string.Empty).Trim();
        string? bindScopeNote = null;
        string canonicalLoopbackHost;

        if (IsWildcardIpv4(rawLocalAddr))
        {
            canonicalLoopbackHost = "127.0.0.1";
            bindScopeNote = $"Service binds to wildcard {rawLocalAddr}:{ep.LocalPort} (all interfaces); opening loopback http://127.0.0.1:{ep.LocalPort}/.";
        }
        else if (IsWildcardIpv6(rawLocalAddr))
        {
            canonicalLoopbackHost = "[::1]";
            bindScopeNote = $"Service binds to wildcard [{rawLocalAddr}]:{ep.LocalPort} (all IPv6 interfaces); opening loopback http://[::1]:{ep.LocalPort}/.";
        }
        else if (IsStrictLoopbackAddress(rawLocalAddr, out string normalizedHost))
        {
            canonicalLoopbackHost = normalizedHost;
            bindScopeNote = $"Loopback bind ({rawLocalAddr}:{ep.LocalPort}).";
        }
        else
        {
            return Deny("non_loopback_endpoint_bind", $"Cannot open in browser: observed endpoint address '{rawLocalAddr}' is not loopback or local wildcard.");
        }

        // Build or validate candidate URL using structured Uri.TryCreate.
        string rawCandidate = !string.IsNullOrWhiteSpace(request.CandidateUrl)
            ? request.CandidateUrl.Trim()
            : $"http://{(!string.IsNullOrWhiteSpace(request.BrowserTargetHostOverride) ? request.BrowserTargetHostOverride.Trim() : canonicalLoopbackHost)}:{ep.LocalPort}/";

        if (rawCandidate.IndexOfAny(ForbiddenChars) >= 0)
            return Deny("forbidden_uri_characters", "Cannot open in browser: URL contains forbidden whitespace, control, or shell characters.");

        foreach (char c in rawCandidate)
        {
            if (char.IsControl(c))
                return Deny("control_character_in_uri", "Cannot open in browser: URL contains control characters.");
        }

        if (!Uri.TryCreate(rawCandidate, UriKind.Absolute, out Uri? parsed) || parsed is null)
            return Deny("invalid_uri_syntax", "Cannot open in browser: URL failed structured URI validation.");

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Deny("disallowed_uri_scheme", $"Cannot open in browser: scheme '{parsed.Scheme}' is blocked (only http and https are allowed).");
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
            return Deny("embedded_credentials_blocked", "Cannot open in browser: URLs with embedded credentials are blocked.");

        if (!IsStrictLoopbackHost(parsed.Host))
            return Deny("non_loopback_target_host", $"Cannot open in browser: target host '{parsed.Host}' is not a loopback address.");

        if (parsed.Port != ep.LocalPort)
            return Deny("port_mismatch", $"Cannot open in browser: target port {parsed.Port} does not match verified observed port {ep.LocalPort}.");

        // Revalidate ownership immediately before launch so exited or reused PIDs are rejected.
        if (request.RevalidateOwnership is not null)
        {
            bool stillOwned;
            try
            {
                stillOwned = request.RevalidateOwnership(svc);
            }
            catch
            {
                stillOwned = false;
            }
            if (!stillOwned)
                return Deny("ownership_revalidation_failed", "Cannot open in browser: service process ownership could not be revalidated.");
        }

        return new BrowserLaunchDecision(
            Allowed: true,
            ReasonCode: "allowed_verified_loopback_http",
            UserMessage: $"Verified loopback endpoint ready to open: {parsed.AbsoluteUri}",
            SanitizedUri: parsed,
            BindScopeNote: bindScopeNote);
    }

    public static BrowserLaunchDecision TryLaunch(
        BrowserLaunchRequest request,
        ISystemBrowserLauncher launcher,
        out bool launched,
        out string? launchError)
    {
        launched = false;
        launchError = null;
        if (launcher is null)
            throw new ArgumentNullException(nameof(launcher));

        BrowserLaunchDecision decision = Evaluate(request);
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

    public static bool HasPositiveHttpEvidence(ObservedDevelopmentService service, ObservedServiceEndpoint endpoint)
    {
        if (service is null || endpoint is null)
            return false;

        if (!string.IsNullOrWhiteSpace(endpoint.ProtocolNote) &&
            (endpoint.ProtocolNote.Contains("http-verified", StringComparison.OrdinalIgnoreCase) ||
             endpoint.ProtocolNote.Contains("http-declared", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Check declared hints matching this component/port with known HTTP dev frameworks.
        foreach (DeclaredServiceEndpointHint hint in service.DeclaredHints)
        {
            if (hint.DeclaredPort == endpoint.LocalPort && IsKnownHttpDevEcosystem(hint.Ecosystem, hint.CommandHint, hint.ServiceName))
                return true;
        }

        // Check component role + known HTTP dev process name (e.g., frontend/backend web server, never DB/cache).
        string procName = service.OwningProcess?.ProcessName ?? string.Empty;
        if (IsNonHttpInfrastructureProcess(procName))
            return false;

        if ((service.ComponentRole == ComponentRoleKind.Frontend ||
             service.ComponentRole == ComponentRoleKind.Backend ||
             service.ComponentRole == ComponentRoleKind.FullStack) &&
            IsKnownHttpDevProcessOrName(procName, service.DisplayName))
        {
            return true;
        }

        return false;
    }

    private static bool IsKnownHttpDevEcosystem(string? ecosystem, string? commandHint, string? serviceName)
    {
        string combined = $"{ecosystem} {commandHint} {serviceName}".ToLowerInvariant();
        if (combined.Contains("postgres") || combined.Contains("redis") || combined.Contains("mongo") ||
            combined.Contains("mysql") || combined.Contains("mariadb") || combined.Contains("amqp") ||
            combined.Contains("rabbitmq") || combined.Contains("kafka") || combined.Contains("ssh"))
        {
            return false;
        }

        return combined.Contains("vite") || combined.Contains("next") || combined.Contains("react") ||
               combined.Contains("vue") || combined.Contains("svelte") || combined.Contains("angular") ||
               combined.Contains("astro") || combined.Contains("uvicorn") || combined.Contains("fastapi") ||
               combined.Contains("flask") || combined.Contains("django") || combined.Contains("gunicorn") ||
               combined.Contains("http.server") || combined.Contains("express") || combined.Contains("nestjs") ||
               combined.Contains("aspnet") || combined.Contains("kestrel") || combined.Contains("spring") ||
               combined.Contains("http://") || combined.Contains("https://") ||
               string.Equals(ecosystem, "node", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ecosystem, "dotnet", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNonHttpInfrastructureProcess(string processName)
    {
        string n = processName.ToLowerInvariant();
        return n.Contains("postgres") || n.Contains("redis") || n.Contains("mongod") ||
               n.Contains("mysqld") || n.Contains("sqlservr") || n.Contains("sshd") ||
               n.Contains("memcached") || n.Contains("etcd");
    }

    private static bool IsKnownHttpDevProcessOrName(string processName, string displayName)
    {
        string combined = $"{processName} {displayName}".ToLowerInvariant();
        return combined.Contains("vite") || combined.Contains("next") || combined.Contains("uvicorn") ||
               combined.Contains("fastapi") || combined.Contains("flask") || combined.Contains("django") ||
               combined.Contains("http") || combined.Contains("kestrel") || combined.Contains("web") ||
               combined.Contains("api") || combined.Contains("frontend") || combined.Contains("dev server");
    }

    private static bool IsWildcardIpv4(string addr)
        => string.Equals(addr, "0.0.0.0", StringComparison.Ordinal);

    private static bool IsWildcardIpv6(string addr)
        => string.Equals(addr, "::", StringComparison.Ordinal) ||
           string.Equals(addr, "[::]", StringComparison.Ordinal) ||
           string.Equals(addr, "0:0:0:0:0:0:0:0", StringComparison.Ordinal);

    private static bool IsStrictLoopbackAddress(string rawAddr, out string normalizedHost)
    {
        normalizedHost = "127.0.0.1";
        string cleaned = rawAddr.Trim().Trim('[', ']');
        if (string.Equals(cleaned, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            normalizedHost = "localhost";
            return true;
        }
        if (IPAddress.TryParse(cleaned, out IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip))
            {
                normalizedHost = ip.AddressFamily == AddressFamily.InterNetworkV6 ? "[::1]" : ip.ToString();
                return true;
            }
        }
        return false;
    }

    private static bool IsStrictLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        string cleaned = host.Trim().Trim('[', ']');
        if (string.Equals(cleaned, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (IPAddress.TryParse(cleaned, out IPAddress? ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();
            return IPAddress.IsLoopback(ip);
        }
        return false;
    }

    private static BrowserLaunchDecision Deny(string reasonCode, string message)
        => new(false, reasonCode, message, null, null);
}

/// <summary>
/// Builds plain-language Development Services presentation models from observed snapshots.
/// </summary>
public static class DevelopmentServiceSurfacePresenter
{
    public static DevelopmentServiceSurfaceModel BuildSurfaceModel(
        SessionDevelopmentServiceSnapshot? snapshot,
        bool isLoading = false,
        string? sessionDisplayName = null)
    {
        if (isLoading)
        {
            return new DevelopmentServiceSurfaceModel(
                DevelopmentServiceSurfaceState.Loading,
                "Observing development services...",
                "Checking terminal-owned processes and listening sockets (read-only; no probes sent).",
                Array.Empty<DevelopmentServiceCardViewModel>(),
                Array.Empty<DeclaredServiceEndpointHint>().Select(MapDeclaredHint).ToList());
        }

        if (snapshot is null)
        {
            return new DevelopmentServiceSurfaceModel(
                DevelopmentServiceSurfaceState.Unknown,
                "Service observation not initialized",
                "Select an active terminal workspace or refresh to inspect owned development services.",
                Array.Empty<DevelopmentServiceCardViewModel>(),
                Array.Empty<DevelopmentServiceCardViewModel>());
        }

        if (snapshot.ObservationUnavailable)
        {
            string safeErr = SanitizePlainText(snapshot.ObservationError ?? "Process/socket observation is currently unavailable.");
            return new DevelopmentServiceSurfaceModel(
                DevelopmentServiceSurfaceState.Error,
                "Service observation unavailable",
                safeErr,
                Array.Empty<DevelopmentServiceCardViewModel>(),
                snapshot.DeclaredHints.Select(MapDeclaredHint).ToList(),
                ErrorMessage: safeErr,
                ObservedAtUtc: snapshot.ObservedAtUtc);
        }

        string ownerLabel = string.IsNullOrWhiteSpace(sessionDisplayName)
            ? $"Session {TruncateId(snapshot.SessionId)}"
            : SanitizePlainText(sessionDisplayName);

        var liveCards = new List<DevelopmentServiceCardViewModel>(snapshot.Services.Count);
        foreach (ObservedDevelopmentService svc in snapshot.Services)
        {
            liveCards.Add(MapObservedService(svc, ownerLabel));
        }

        var declaredCards = new List<DevelopmentServiceCardViewModel>(snapshot.DeclaredHints.Count);
        foreach (DeclaredServiceEndpointHint hint in snapshot.DeclaredHints)
        {
            declaredCards.Add(MapDeclaredHint(hint));
        }

        if (liveCards.Count == 0 && declaredCards.Count == 0)
        {
            return new DevelopmentServiceSurfaceModel(
                DevelopmentServiceSurfaceState.Empty,
                "No development services observed",
                "Start a dev server in your terminal. WorkCtl observes owned services read-only without launching or polling.",
                liveCards,
                declaredCards,
                ObservedAtUtc: snapshot.ObservedAtUtc);
        }

        int runningCount = liveCards.Count(c => c.LifecycleState is DevServiceLifecycleState.Running or DevServiceLifecycleState.Responding);
        string headline = runningCount > 0
            ? $"{runningCount} active development service{(runningCount == 1 ? "" : "s")}"
            : $"{liveCards.Count} observed · {declaredCards.Count} declared hint{(declaredCards.Count == 1 ? "" : "s")}";
        string sub = snapshot.HasAmbiguousOwnership
            ? "Read-only observation · Ambiguous ownership detected on one or more endpoints."
            : "Read-only observation · Verified against terminal process trees (zero HTTP probes).";

        return new DevelopmentServiceSurfaceModel(
            DevelopmentServiceSurfaceState.Ready,
            headline,
            sub,
            liveCards,
            declaredCards,
            ObservedAtUtc: snapshot.ObservedAtUtc);
    }

    public static DevelopmentServiceCardViewModel MapObservedService(ObservedDevelopmentService svc, string owningSessionLabel)
    {
        ObservedServiceEndpoint? primaryEp = svc.ObservedEndpoints.FirstOrDefault(e => !e.IsStale)
            ?? svc.ObservedEndpoints.FirstOrDefault();

        // Phase 4B strict honesty rule: NEVER promote Listening TCP socket to Responding without authoritative response.
        DevServiceLifecycleState effectiveState = svc.LifecycleState;
        string lifecycleBadge = effectiveState switch
        {
            DevServiceLifecycleState.Starting => "Starting",
            DevServiceLifecycleState.Running => primaryEp is not null && !primaryEp.IsStale ? "Running (Listening)" : "Running",
            DevServiceLifecycleState.Responding => "Responding",
            DevServiceLifecycleState.Failed => svc.LastExitCode is int code ? $"Failed (exit {code})" : "Failed",
            DevServiceLifecycleState.Stopped => "Stopped",
            _ => "Unknown"
        };

        string endpointLabel = primaryEp is not null
            ? (primaryEp.IsStale
                ? $"{primaryEp.LocalAddress}:{primaryEp.LocalPort} (stale)"
                : $"{primaryEp.LocalAddress}:{primaryEp.LocalPort}")
            : "No listening endpoint observed";

        bool hasHttpEvidence = primaryEp is not null && ServiceBrowserLaunchPolicy.HasPositiveHttpEvidence(svc, primaryEp);
        BrowserLaunchDecision previewDecision = ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(
            Service: svc,
            Endpoint: primaryEp,
            CandidateUrl: null,
            ExplicitUserGesture: true,
            PositiveHttpEvidence: hasHttpEvidence));

        bool canCopy = primaryEp is not null &&
                       !primaryEp.IsStale &&
                       svc.OwnershipConfidence == DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint &&
                       (effectiveState == DevServiceLifecycleState.Running || effectiveState == DevServiceLifecycleState.Responding);

        string? verifiedEndpointDisplay = canCopy
            ? (previewDecision.SanitizedUri?.AbsoluteUri ?? $"{primaryEp!.LocalAddress}:{primaryEp.LocalPort}")
            : null;

        string componentName = !string.IsNullOrWhiteSpace(svc.ComponentId)
            ? SanitizePlainText(svc.ComponentId)
            : (!string.IsNullOrWhiteSpace(svc.ComponentRoot) ? SanitizePlainText(Path.GetFileName(svc.ComponentRoot.TrimEnd('\\', '/'))) : "Workspace");

        string runtimeLabel = InferPlainRuntimeLabel(svc);

        var details = new List<string>
        {
            $"Ownership: {svc.OwnershipConfidence}",
            $"Session: {SanitizePlainText(svc.SessionId)}",
            $"Observed: {svc.LastObservedAtUtc:HH:mm:ss} UTC"
        };
        if (svc.OwningProcess is not null)
        {
            details.Add($"Process: {SanitizePlainText(svc.OwningProcess.ProcessName)} (PID {svc.OwningProcess.Pid}, created {svc.OwningProcess.CreationTimeUtcTicks})");
            if (!string.IsNullOrWhiteSpace(svc.OwningProcess.ExecutablePath))
                details.Add($"Executable: {SanitizePlainText(Path.GetFileName(svc.OwningProcess.ExecutablePath))}");
        }
        if (primaryEp is not null)
        {
            details.Add($"Bind Scope: {SanitizePlainText(primaryEp.BindScope)} ({primaryEp.AddressFamily})");
            details.Add($"Protocol Note: {SanitizePlainText(primaryEp.ProtocolNote)}");
            if (!string.IsNullOrWhiteSpace(previewDecision.BindScopeNote))
                details.Add(previewDecision.BindScopeNote);
        }
        if (svc.LastExitCode is int ec)
            details.Add($"Last Exit Code: {ec}");

        return new DevelopmentServiceCardViewModel(
            ServiceKey: svc.ServiceKey,
            DisplayName: SanitizePlainText(svc.DisplayName),
            ComponentName: componentName,
            RuntimeLabel: runtimeLabel,
            LifecycleState: effectiveState,
            LifecycleBadgeText: lifecycleBadge,
            ObservedEndpointLabel: endpointLabel,
            OwningSessionLabel: owningSessionLabel,
            OwnershipConfidence: svc.OwnershipConfidence,
            IsLiveObserved: true,
            HasPositiveHttpEvidence: hasHttpEvidence,
            HasAmbiguousOwnership: svc.OwnershipConfidence is DevServiceOwnershipConfidence.Ambiguous or DevServiceOwnershipConfidence.Unowned,
            IsStale: primaryEp?.IsStale == true,
            CanCopyVerifiedEndpoint: canCopy,
            VerifiedEndpointDisplay: verifiedEndpointDisplay,
            CanOpenInBrowser: previewDecision.Allowed,
            BrowserOpenDeniedReason: previewDecision.Allowed ? null : previewDecision.UserMessage,
            PaneId: svc.PaneId,
            ComponentRoot: svc.ComponentRoot,
            BindScopeNote: previewDecision.BindScopeNote,
            DetailLines: details,
            SourceService: svc,
            PrimaryEndpoint: primaryEp);
    }

    public static DevelopmentServiceCardViewModel MapDeclaredHint(DeclaredServiceEndpointHint hint)
    {
        string portText = hint.DeclaredPort is int p
            ? $"{hint.DeclaredHost ?? "localhost"}:{p} (declared only — not running)"
            : "Declared service (port unresolved)";

        string componentName = !string.IsNullOrWhiteSpace(hint.ComponentRoot)
            ? SanitizePlainText(Path.GetFileName(hint.ComponentRoot.TrimEnd('\\', '/')))
            : "Workspace";

        var details = new List<string>
        {
            $"Origin: Static configuration ({SanitizePlainText(hint.SourceFile)})",
            "Live status: Not observed running — static declaration only.",
            $"Ecosystem: {SanitizePlainText(hint.Ecosystem)}"
        };
        if (hint.IsUnresolved && !string.IsNullOrWhiteSpace(hint.UnresolvedReason))
            details.Add($"Note: {SanitizePlainText(hint.UnresolvedReason)}");

        return new DevelopmentServiceCardViewModel(
            ServiceKey: $"declared:{hint.SourceFile}:{hint.ServiceName}:{hint.DeclaredPort}",
            DisplayName: SanitizePlainText(hint.ServiceName),
            ComponentName: componentName,
            RuntimeLabel: SanitizePlainText(hint.Ecosystem),
            LifecycleState: DevServiceLifecycleState.Stopped,
            LifecycleBadgeText: "Declared (Not Running)",
            ObservedEndpointLabel: portText,
            OwningSessionLabel: "Static config",
            OwnershipConfidence: DevServiceOwnershipConfidence.Unowned,
            IsLiveObserved: false,
            HasPositiveHttpEvidence: false,
            HasAmbiguousOwnership: false,
            IsStale: false,
            CanCopyVerifiedEndpoint: false,
            VerifiedEndpointDisplay: null,
            CanOpenInBrowser: false,
            BrowserOpenDeniedReason: "Declared static endpoints cannot be opened until a live owned service is observed.",
            PaneId: null,
            ComponentRoot: hint.ComponentRoot,
            BindScopeNote: null,
            DetailLines: details,
            SourceDeclaredHint: hint);
    }

    private static string InferPlainRuntimeLabel(ObservedDevelopmentService svc)
    {
        string proc = (svc.OwningProcess?.ProcessName ?? string.Empty).ToLowerInvariant();
        if (proc.Contains("node") || proc.Contains("bun") || proc.Contains("deno")) return "Node.js";
        if (proc.Contains("python") || proc.Contains("uvicorn") || proc.Contains("gunicorn")) return "Python";
        if (proc.Contains("dotnet")) return ".NET";
        if (proc.Contains("java")) return "Java";
        if (proc.Contains("go")) return "Go";
        if (proc.Contains("cargo") || proc.Contains("rustc")) return "Rust";
        if (svc.DeclaredHints.Count > 0) return SanitizePlainText(svc.DeclaredHints[0].Ecosystem);
        return svc.ComponentRole.ToString();
    }

    private static string SanitizePlainText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        return SensitiveTextRedactor.RedactAndSanitizeUntrustedText(raw, out _).Trim();
    }

    private static string TruncateId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "unknown";
        return id.Length <= 8 ? id : id[..8];
    }
}

/// <summary>
/// Contextual preview payload for development service endpoints rendered inside the existing
/// VisualPreviewPaneControl (no WebView2, no embedded browser, no HTTP requests from WorkCtl).
/// </summary>
public sealed record ContextualServicePreviewModel(
    PreviewTargetKind TargetKind,
    string Title,
    string Subtitle,
    string StatusBadge,
    string EndpointDisplay,
    string? BindScopeNote,
    bool CanOpenInBrowser,
    string? BrowserOpenDeniedReason,
    Uri? ValidatedBrowserUri,
    IReadOnlyList<string> SummaryLines,
    ObservedDevelopmentService? SourceService = null,
    ObservedServiceEndpoint? SourceEndpoint = null);

public static class ContextualServicePreviewBuilder
{
    public static ContextualServicePreviewModel BuildFromObservedService(
        ObservedDevelopmentService service,
        ObservedServiceEndpoint? endpoint = null,
        Func<ObservedDevelopmentService, bool>? revalidateOwnership = null)
    {
        if (service is null)
            return BuildUnavailable("Unavailable Service Endpoint", "No observed development service was provided.");

        ObservedServiceEndpoint? ep = endpoint ?? service.ObservedEndpoints.FirstOrDefault(e => !e.IsStale) ?? service.ObservedEndpoints.FirstOrDefault();

        bool isOwnedLive = service.OwnershipConfidence == DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint &&
                           (service.LifecycleState == DevServiceLifecycleState.Running || service.LifecycleState == DevServiceLifecycleState.Responding) &&
                           ep is not null &&
                           !ep.IsStale;

        if (!isOwnedLive)
        {
            string reason = ep is null
                ? $"Service '{service.DisplayName}' ({service.LifecycleState}) has no active listening endpoint."
                : ep.IsStale
                    ? $"Observed endpoint {ep.LocalAddress}:{ep.LocalPort} is stale."
                    : $"Service '{service.DisplayName}' is {service.LifecycleState} with ownership {service.OwnershipConfidence}.";
            return BuildUnavailable(service.DisplayName, reason, service, ep);
        }

        bool hasHttp = ServiceBrowserLaunchPolicy.HasPositiveHttpEvidence(service, ep!);
        BrowserLaunchDecision decision = ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(
            Service: service,
            Endpoint: ep,
            CandidateUrl: null,
            ExplicitUserGesture: true,
            PositiveHttpEvidence: hasHttp,
            RevalidateOwnership: revalidateOwnership));

        var lines = new List<string>
        {
            $"Target Kind: Observed Owned Endpoint",
            $"Service: {SensitiveTextRedactor.RedactAndSanitizeUntrustedText(service.DisplayName, out _)}",
            $"Lifecycle: {service.LifecycleState} (read-only socket observation; no HTTP probes sent)",
            $"Ownership: {service.OwnershipConfidence}",
            $"Endpoint: {ep!.LocalAddress}:{ep.LocalPort} ({ep.BindScope})",
            $"Protocol Evidence: {(hasHttp ? "Positive HTTP dev-service evidence" : "Unverified TCP listener (browser open disabled)")}"
        };
        if (!string.IsNullOrWhiteSpace(decision.BindScopeNote))
            lines.Add(decision.BindScopeNote);

        return new ContextualServicePreviewModel(
            TargetKind: PreviewTargetKind.ObservedOwnedEndpoint,
            Title: SensitiveTextRedactor.RedactAndSanitizeUntrustedText(service.DisplayName, out _),
            Subtitle: $"Observed owned endpoint · {ep.LocalAddress}:{ep.LocalPort}",
            StatusBadge: service.LifecycleState == DevServiceLifecycleState.Responding ? "Responding" : "Running (Listening)",
            EndpointDisplay: decision.SanitizedUri?.AbsoluteUri ?? $"{ep.LocalAddress}:{ep.LocalPort}",
            BindScopeNote: decision.BindScopeNote,
            CanOpenInBrowser: decision.Allowed,
            BrowserOpenDeniedReason: decision.Allowed ? null : decision.UserMessage,
            ValidatedBrowserUri: decision.SanitizedUri,
            SummaryLines: lines,
            SourceService: service,
            SourceEndpoint: ep);
    }

    public static ContextualServicePreviewModel BuildFromDeclaredHint(DeclaredServiceEndpointHint hint)
    {
        if (hint is null)
            return BuildUnavailable("Unavailable Service Endpoint", "No declared endpoint hint was provided.");

        string ep = hint.DeclaredPort is int p ? $"{hint.DeclaredHost ?? "localhost"}:{p}" : "port unresolved";
        var lines = new List<string>
        {
            "Target Kind: Declared Service Endpoint (static config only)",
            $"Service: {SensitiveTextRedactor.RedactAndSanitizeUntrustedText(hint.ServiceName, out _)}",
            $"Source: {SensitiveTextRedactor.RedactAndSanitizeUntrustedText(hint.SourceFile, out _)}",
            $"Declared Address: {ep}",
            "Status: Not observed running. WorkCtl does not launch services or open unverified declared endpoints."
        };

        return new ContextualServicePreviewModel(
            TargetKind: PreviewTargetKind.DeclaredServiceEndpoint,
            Title: SensitiveTextRedactor.RedactAndSanitizeUntrustedText(hint.ServiceName, out _),
            Subtitle: $"Static declaration ({hint.SourceFile}) — not live verified",
            StatusBadge: "Declared (Not Running)",
            EndpointDisplay: ep,
            BindScopeNote: null,
            CanOpenInBrowser: false,
            BrowserOpenDeniedReason: "Cannot open a declared static endpoint until it is observed running and owned by a terminal session.",
            ValidatedBrowserUri: null,
            SummaryLines: lines);
    }

    public static ContextualServicePreviewModel BuildUnavailable(
        string title,
        string reason,
        ObservedDevelopmentService? service = null,
        ObservedServiceEndpoint? endpoint = null)
    {
        string safeTitle = SensitiveTextRedactor.RedactAndSanitizeUntrustedText(title, out _);
        string safeReason = SensitiveTextRedactor.RedactAndSanitizeUntrustedText(reason, out _);
        return new ContextualServicePreviewModel(
            TargetKind: PreviewTargetKind.UnavailableEndpoint,
            Title: string.IsNullOrWhiteSpace(safeTitle) ? "Unavailable Endpoint" : safeTitle,
            Subtitle: safeReason,
            StatusBadge: "Unavailable",
            EndpointDisplay: endpoint is not null ? $"{endpoint.LocalAddress}:{endpoint.LocalPort}" : "Unavailable",
            BindScopeNote: null,
            CanOpenInBrowser: false,
            BrowserOpenDeniedReason: safeReason,
            ValidatedBrowserUri: null,
            SummaryLines:
            [
                "Target Kind: Unavailable Endpoint",
                $"Reason: {safeReason}",
                "System browser launch is disabled."
            ],
            SourceService: service,
            SourceEndpoint: endpoint);
    }
}
