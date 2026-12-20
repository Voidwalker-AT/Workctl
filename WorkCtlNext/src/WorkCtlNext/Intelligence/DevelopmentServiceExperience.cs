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
    DeclaredServiceEndpointHint? SourceDeclaredHint = null,
    ActionableEndpointIdentity? EndpointIdentity = null,
    HttpEvidenceKind HttpEvidence = HttpEvidenceKind.TcpListenerObserved);

public sealed record DevelopmentServiceSurfaceModel(
    DevelopmentServiceSurfaceState State,
    string Headline,
    string Subheadline,
    IReadOnlyList<DevelopmentServiceCardViewModel> LiveServices,
    IReadOnlyList<DevelopmentServiceCardViewModel> DeclaredHints,
    string? ErrorMessage = null,
    DateTimeOffset? ObservedAtUtc = null,
    string? ObservationScopeLabel = null,
    bool IsCachedFallback = false);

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
    string? BindScopeNote,
    string? ResidualToctouNote = null,
    HttpEvidenceKind HttpEvidence = HttpEvidenceKind.TcpListenerObserved);

/// <summary>
/// Compatibility facade delegating strictly to <see cref="DevelopmentServiceActionAuthority"/>.
/// Phase 4B.1: Single shared endpoint action authority — zero duplicate authorization logic;
/// fails closed when ownership revalidator is missing.
/// </summary>
public static class ServiceBrowserLaunchPolicy
{
    public static BrowserLaunchDecision Evaluate(BrowserLaunchRequest request)
    {
        if (request is null)
            return new(false, "null_request", "Browser launch request was missing.", null, null, DevelopmentServiceActionAuthority.ResidualToctouDisclosure);

        if (!request.ExplicitUserGesture)
            return new(false, "no_explicit_user_gesture", "System browser opening requires an explicit user action.", null, null, DevelopmentServiceActionAuthority.ResidualToctouDisclosure);

        if (request.RevalidateOwnership is null)
            return new(false, "missing_ownership_revalidator", "Cannot open in browser: fresh ownership revalidator is required.", null, null, DevelopmentServiceActionAuthority.ResidualToctouDisclosure);

        if (request.Service is null)
            return new(false, "no_observed_service", "Cannot open in browser: no live observed service is selected.", null, null, DevelopmentServiceActionAuthority.ResidualToctouDisclosure);

        if (request.Endpoint is null)
            return new(false, "no_observed_endpoint", "Cannot open in browser: no observed listening endpoint is available.", null, null, DevelopmentServiceActionAuthority.ResidualToctouDisclosure);

        if (!request.PositiveHttpEvidence)
            return new(false, "missing_positive_http_evidence", "Cannot open in browser: endpoint lacks positive HTTP evidence (arbitrary TCP sockets are not opened as web URLs).", null, null, DevelopmentServiceActionAuthority.ResidualToctouDisclosure);

        bool callbackOk;
        try { callbackOk = request.RevalidateOwnership(request.Service); }
        catch { callbackOk = false; }

        if (!callbackOk)
            return new(false, "ownership_revalidation_failed", "Cannot open in browser: service process ownership could not be revalidated.", null, null, DevelopmentServiceActionAuthority.ResidualToctouDisclosure);

        DateTimeOffset nowUtc = request.Endpoint.ObservedAtUtc != default ? request.Endpoint.ObservedAtUtc : DateTimeOffset.UtcNow;
        ObservedServiceEndpoint ep = request.Endpoint;
        ObservedDevelopmentService svc = request.Service;
        if (!svc.ObservedEndpoints.Contains(ep))
        {
            svc = svc with { ObservedEndpoints = [.. svc.ObservedEndpoints, ep] };
        }
        var syntheticSnap = new SessionDevelopmentServiceSnapshot(
            SessionId: svc.SessionId,
            ContextGeneration: 1,
            ComponentRoot: svc.ComponentRoot,
            Services: [svc],
            DeclaredHints: svc.DeclaredHints,
            ObservedAtUtc: nowUtc,
            HasAmbiguousOwnership: false,
            HasStaleEndpoints: ep.IsStale);

        ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, ep, contextGeneration: 1);
        var actionReq = new EndpointActionRequest(
            Service: svc,
            Endpoint: ep,
            ExpectedIdentity: id,
            ExplicitUserGesture: request.ExplicitUserGesture,
            RevalidateOwnership: _ => new EndpointRevalidationContext(
                FreshSnapshot: syntheticSnap,
                SessionClosed: false,
                CurrentWorkspaceId: svc.WorkspaceId,
                CurrentComponentId: svc.ComponentId ?? svc.ComponentRoot,
                CurrentContextGeneration: 1,
                NowUtc: nowUtc,
                WildcardMappingVerified: true),
            CandidateUrl: request.CandidateUrl,
            BrowserTargetHostOverride: request.BrowserTargetHostOverride,
            WildcardMappingVerified: true,
            RouteName: "legacy_policy_facade");

        return DevelopmentServiceActionAuthority.Shared.AuthorizeExecution(actionReq);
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
        => DevelopmentServiceActionAuthority.ClassifyHttpEvidence(service, endpoint)
            is HttpEvidenceKind.HttpDeclared or HttpEvidenceKind.HttpResponseObserved;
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
            ObservedAtUtc: snapshot.ObservedAtUtc,
            ObservationScopeLabel: $"Scope: {ownerLabel}",
            IsCachedFallback: snapshot.FromCoalescedCache);
    }

    /// <summary>
    /// Aggregates services across all terminal sessions owned by a workspace (e.g., Full Stack
    /// Frontend + Backend terminals) with explicit per-session labels so ownership never silently
    /// shifts when the user focuses a different terminal pane (Phase 4B.1 Section 9).
    /// </summary>
    public static DevelopmentServiceSurfaceModel BuildWorkspaceSurfaceModel(
        IReadOnlyList<(string SessionLabel, SessionDevelopmentServiceSnapshot? Snapshot)> sessionSnapshots,
        string workspaceLabel,
        bool isLoading = false,
        bool isCachedFallback = false)
    {
        if (isLoading)
            return BuildSurfaceModel(null, isLoading: true);

        if (sessionSnapshots is null || sessionSnapshots.Count == 0)
        {
            return new DevelopmentServiceSurfaceModel(
                DevelopmentServiceSurfaceState.Unknown,
                "No terminal sessions in workspace",
                "Open a terminal session in this workspace to observe owned development services.",
                Array.Empty<DevelopmentServiceCardViewModel>(),
                Array.Empty<DevelopmentServiceCardViewModel>(),
                ObservationScopeLabel: $"Workspace scope: {SanitizePlainText(workspaceLabel)} (0 sessions)");
        }

        if (sessionSnapshots.Count == 1)
        {
            var single = BuildSurfaceModel(sessionSnapshots[0].Snapshot, isLoading: false, sessionDisplayName: sessionSnapshots[0].SessionLabel);
            return single with
            {
                ObservationScopeLabel = $"Workspace scope: {SanitizePlainText(workspaceLabel)} · Session: {SanitizePlainText(sessionSnapshots[0].SessionLabel)}",
                IsCachedFallback = isCachedFallback || single.IsCachedFallback
            };
        }

        var liveCards = new List<DevelopmentServiceCardViewModel>();
        var declaredCards = new List<DevelopmentServiceCardViewModel>();
        var seenDeclaredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool anyUnavailable = false;
        bool anyAmbiguous = false;
        DateTimeOffset latestObserved = DateTimeOffset.MinValue;
        string? firstErr = null;

        foreach ((string label, SessionDevelopmentServiceSnapshot? snap) in sessionSnapshots)
        {
            if (snap is null)
                continue;
            if (snap.ObservedAtUtc > latestObserved)
                latestObserved = snap.ObservedAtUtc;
            if (snap.ObservationUnavailable)
            {
                anyUnavailable = true;
                firstErr ??= SanitizePlainText(snap.ObservationError ?? "Observation unavailable for one or more sessions.");
            }
            if (snap.HasAmbiguousOwnership)
                anyAmbiguous = true;

            string safeLabel = SanitizePlainText(string.IsNullOrWhiteSpace(label) ? $"Session {TruncateId(snap.SessionId)}" : label);
            foreach (ObservedDevelopmentService svc in snap.Services)
                liveCards.Add(MapObservedService(svc, safeLabel));

            foreach (DeclaredServiceEndpointHint hint in snap.DeclaredHints)
            {
                DevelopmentServiceCardViewModel card = MapDeclaredHint(hint);
                if (seenDeclaredKeys.Add(card.ServiceKey))
                    declaredCards.Add(card);
            }
        }

        string scopeLabel = $"Workspace scope: {SanitizePlainText(workspaceLabel)} ({sessionSnapshots.Count} sessions)";
        if (liveCards.Count == 0 && declaredCards.Count == 0)
        {
            return new DevelopmentServiceSurfaceModel(
                anyUnavailable ? DevelopmentServiceSurfaceState.Error : DevelopmentServiceSurfaceState.Empty,
                anyUnavailable ? "Service observation unavailable" : "No development services observed",
                anyUnavailable
                    ? (firstErr ?? "Process/socket observation is currently unavailable.")
                    : "Start a dev server in any workspace terminal. WorkCtl observes owned services read-only without launching or polling.",
                liveCards,
                declaredCards,
                ErrorMessage: firstErr,
                ObservedAtUtc: latestObserved == DateTimeOffset.MinValue ? null : latestObserved,
                ObservationScopeLabel: scopeLabel,
                IsCachedFallback: isCachedFallback);
        }

        int runningCount = liveCards.Count(c => c.LifecycleState is DevServiceLifecycleState.Running or DevServiceLifecycleState.Responding);
        string headline = runningCount > 0
            ? $"{runningCount} active development service{(runningCount == 1 ? "" : "s")}"
            : $"{liveCards.Count} observed · {declaredCards.Count} declared hint{(declaredCards.Count == 1 ? "" : "s")}";
        string ageNote = isCachedFallback && latestObserved != DateTimeOffset.MinValue
            ? $" · Cached snapshot ({latestObserved:HH:mm:ss} UTC)"
            : string.Empty;
        string sub = (anyAmbiguous
            ? "Read-only workspace observation · Ambiguous ownership detected on one or more endpoints."
            : $"Read-only workspace observation across {sessionSnapshots.Count} sessions (zero HTTP probes).") + ageNote;

        return new DevelopmentServiceSurfaceModel(
            DevelopmentServiceSurfaceState.Ready,
            headline,
            sub,
            liveCards,
            declaredCards,
            ErrorMessage: firstErr,
            ObservedAtUtc: latestObserved == DateTimeOffset.MinValue ? null : latestObserved,
            ObservationScopeLabel: scopeLabel,
            IsCachedFallback: isCachedFallback);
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
        EndpointPresentationEligibility eligibility = DevelopmentServiceActionAuthority.Shared.EvaluatePresentationEligibility(
            svc,
            primaryEp,
            wildcardMappingVerified: true);
        ActionableEndpointIdentity? epIdentity = primaryEp is not null
            ? ActionableEndpointIdentity.FromObserved(svc, primaryEp)
            : null;

        bool canCopy = primaryEp is not null &&
                       !primaryEp.IsStale &&
                       svc.OwnershipConfidence == DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint &&
                       (effectiveState == DevServiceLifecycleState.Running || effectiveState == DevServiceLifecycleState.Responding);

        string? verifiedEndpointDisplay = canCopy
            ? (eligibility.PreviewDisplayUri?.AbsoluteUri ?? $"{primaryEp!.LocalAddress}:{primaryEp.LocalPort}")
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
            details.Add($"HTTP Evidence: {eligibility.HttpEvidence}");
            if (!string.IsNullOrWhiteSpace(eligibility.BindScopeNote))
                details.Add(eligibility.BindScopeNote);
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
            CanOpenInBrowser: eligibility.LooksEligible,
            BrowserOpenDeniedReason: eligibility.LooksEligible ? null : eligibility.UserMessage,
            PaneId: svc.PaneId,
            ComponentRoot: svc.ComponentRoot,
            BindScopeNote: eligibility.BindScopeNote,
            DetailLines: details,
            SourceService: svc,
            PrimaryEndpoint: primaryEp,
            EndpointIdentity: epIdentity,
            HttpEvidence: eligibility.HttpEvidence);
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
    ObservedServiceEndpoint? SourceEndpoint = null,
    ActionableEndpointIdentity? EndpointIdentity = null,
    HttpEvidenceKind HttpEvidence = HttpEvidenceKind.TcpListenerObserved);

public static class ContextualServicePreviewBuilder
{
    public static ContextualServicePreviewModel BuildFromObservedService(
        ObservedDevelopmentService service,
        ObservedServiceEndpoint? endpoint = null,
        Func<ObservedDevelopmentService, bool>? revalidateOwnership = null,
        long contextGeneration = 0)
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

        // Presentation-only eligibility (never authorizes external browser execution).
        EndpointPresentationEligibility eligibility = DevelopmentServiceActionAuthority.Shared.EvaluatePresentationEligibility(
            service,
            ep!,
            wildcardMappingVerified: true);

        bool looksEligible = eligibility.LooksEligible;
        string? deniedReason = eligibility.LooksEligible ? null : eligibility.UserMessage;
        if (looksEligible && revalidateOwnership is not null)
        {
            bool stillOwned;
            try { stillOwned = revalidateOwnership(service); }
            catch { stillOwned = false; }
            if (!stillOwned)
            {
                looksEligible = false;
                deniedReason = "Cannot open in browser: service process ownership could not be revalidated.";
            }
        }

        ActionableEndpointIdentity epIdentity = ActionableEndpointIdentity.FromObserved(service, ep!, contextGeneration);
        bool hasHttp = eligibility.HttpEvidence is HttpEvidenceKind.HttpDeclared or HttpEvidenceKind.HttpResponseObserved;

        var lines = new List<string>
        {
            $"Target Kind: Observed Owned Endpoint",
            $"Service: {SensitiveTextRedactor.RedactAndSanitizeUntrustedText(service.DisplayName, out _)}",
            $"Lifecycle: {service.LifecycleState} (read-only socket observation; no HTTP probes sent)",
            $"Ownership: {service.OwnershipConfidence}",
            $"Endpoint: {ep!.LocalAddress}:{ep.LocalPort} ({ep.BindScope})",
            $"Protocol Evidence: {eligibility.HttpEvidence} ({(hasHttp ? "eligible for revalidated browser open" : "unverified TCP listener — browser open disabled")})"
        };
        if (!string.IsNullOrWhiteSpace(eligibility.BindScopeNote))
            lines.Add(eligibility.BindScopeNote);

        return new ContextualServicePreviewModel(
            TargetKind: PreviewTargetKind.ObservedOwnedEndpoint,
            Title: SensitiveTextRedactor.RedactAndSanitizeUntrustedText(service.DisplayName, out _),
            Subtitle: $"Observed owned endpoint · {ep.LocalAddress}:{ep.LocalPort}",
            StatusBadge: service.LifecycleState == DevServiceLifecycleState.Responding ? "Responding" : "Running (Listening)",
            EndpointDisplay: eligibility.PreviewDisplayUri?.AbsoluteUri ?? $"{ep.LocalAddress}:{ep.LocalPort}",
            BindScopeNote: eligibility.BindScopeNote,
            CanOpenInBrowser: looksEligible,
            BrowserOpenDeniedReason: deniedReason,
            ValidatedBrowserUri: eligibility.PreviewDisplayUri,
            SummaryLines: lines,
            SourceService: service,
            SourceEndpoint: ep,
            EndpointIdentity: epIdentity,
            HttpEvidence: eligibility.HttpEvidence);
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
