using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

[Collection("HostIntegrationLiveProcess")]
public sealed class R82A2Phase4BDevelopmentServicesTests
{
    private sealed class RecordingBrowserLauncher : ISystemBrowserLauncher
    {
        public List<Uri> LaunchedUris { get; } = new();
        public bool ShouldFail { get; set; }

        public bool Launch(Uri validatedLoopbackHttpUri, out string? error)
        {
            if (ShouldFail)
            {
                error = "Simulated launcher failure";
                return false;
            }
            LaunchedUris.Add(validatedLoopbackHttpUri);
            error = null;
            return true;
        }
    }

    private static ObservedDevelopmentService MakeObservedService(
        string key = "svc-vite",
        string displayName = "Vite Dev Server",
        DevServiceLifecycleState state = DevServiceLifecycleState.Running,
        DevServiceOwnershipConfidence ownership = DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint,
        ComponentRoleKind role = ComponentRoleKind.Frontend,
        string localAddr = "127.0.0.1",
        int localPort = 5173,
        bool isStale = false,
        string processName = "node",
        string protocolNote = "tcp-listener-http-declared",
        bool includeEndpoint = true,
        IReadOnlyList<DeclaredServiceEndpointHint>? hints = null,
        int? lastExitCode = null)
    {
        var proc = new ProcessIdentityKey(4242, 638900000000000000L, processName, $@"C:\tools\{processName}.exe", 1000);
        IReadOnlyList<ObservedServiceEndpoint> eps = includeEndpoint
            ? [new ObservedServiceEndpoint(localAddr, localPort, localAddr.Contains(':') ? "IPv6" : "IPv4", localAddr is "0.0.0.0" or "::" ? "Wildcard" : "Loopback", 4242, proc.CreationTimeUtcTicks, DateTimeOffset.UtcNow, isStale, protocolNote, WildcardLoopbackVerified: localAddr is "0.0.0.0" or "::")]
            : Array.Empty<ObservedServiceEndpoint>();

        return new ObservedDevelopmentService(
            ServiceKey: key,
            DisplayName: displayName,
            SessionId: "sess-phase4b-01",
            PaneId: "pane-term-01",
            WorkspaceId: "ws-fullstack-01",
            ComponentId: "frontend",
            ComponentRoot: @"E:\FakeProject\frontend",
            ComponentRole: role,
            LifecycleState: state,
            OwnershipConfidence: ownership,
            OwningProcess: proc,
            ProcessTree: [proc],
            ObservedEndpoints: eps,
            DeclaredHints: hints ?? [new DeclaredServiceEndpointHint("vite", "package.json", @"E:\FakeProject\frontend", localPort, "localhost", "node", "vite --port 5173")],
            LastExitCode: lastExitCode,
            StartedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-2),
            LastObservedAtUtc: DateTimeOffset.UtcNow,
            StoppedAtUtc: state == DevServiceLifecycleState.Stopped ? DateTimeOffset.UtcNow : null,
            StatusSummary: $"{displayName} ({state})");
    }

    private static Func<ActionableEndpointIdentity, EndpointRevalidationContext> MakeFreshReval(
        ObservedDevelopmentService svc,
        ObservedServiceEndpoint? epOverride = null,
        bool sessionClosed = false)
    {
        return _ =>
        {
            ObservedDevelopmentService effectiveSvc = epOverride is not null && !svc.ObservedEndpoints.Contains(epOverride)
                ? svc with { ObservedEndpoints = [epOverride] }
                : svc;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var snap = new SessionDevelopmentServiceSnapshot(
                SessionId: effectiveSvc.SessionId,
                ContextGeneration: 1,
                ComponentRoot: effectiveSvc.ComponentRoot,
                Services: [effectiveSvc],
                DeclaredHints: effectiveSvc.DeclaredHints,
                ObservedAtUtc: now,
                HasAmbiguousOwnership: false,
                HasStaleEndpoints: effectiveSvc.ObservedEndpoints.Any(e => e.IsStale));
            return new EndpointRevalidationContext(
                FreshSnapshot: snap,
                SessionClosed: sessionClosed,
                CurrentWorkspaceId: effectiveSvc.WorkspaceId,
                CurrentComponentId: effectiveSvc.ComponentId ?? effectiveSvc.ComponentRoot,
                CurrentContextGeneration: 1,
                NowUtc: now);
        };
    }

    // =========================================================================
    // BR01 - BR22: Controlled System Browser Launch Policy & Seam Verification
    // =========================================================================

    [Fact]
    public void BR01_Allowed_VerifiedLoopbackIpv4Http_LaunchesOnce()
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService(localAddr: "127.0.0.1", localPort: 5173);
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, ExplicitUserGesture: true, PositiveHttpEvidence: true, RevalidateOwnership: _ => true, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out string? err);

        Assert.True(dec.Allowed);
        Assert.True(launched);
        Assert.Null(err);
        Assert.Single(launcher.LaunchedUris);
        Assert.Equal("http://127.0.0.1:5173/", launcher.LaunchedUris[0].AbsoluteUri);
    }

    [Fact]
    public void BR02_Allowed_VerifiedLoopbackIpv6Http_LaunchesOnce()
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService(localAddr: "::1", localPort: 8000);
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, true, true, _ => true, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out _);

        Assert.True(dec.Allowed);
        Assert.True(launched);
        Assert.Single(launcher.LaunchedUris);
        Assert.Equal("http://[::1]:8000/", launcher.LaunchedUris[0].AbsoluteUri);
    }

    [Fact]
    public void BR03_Allowed_WildcardIpv4_MapsToLoopbackWithBindScopeDisclosure()
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService(localAddr: "0.0.0.0", localPort: 3000);
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, true, true, _ => true, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out _);

        Assert.True(dec.Allowed);
        Assert.True(launched);
        Assert.Single(launcher.LaunchedUris);
        Assert.Equal("http://127.0.0.1:3000/", launcher.LaunchedUris[0].AbsoluteUri);
        Assert.Contains("0.0.0.0:3000", dec.BindScopeNote);
    }

    [Fact]
    public void BR04_Allowed_WildcardIpv6_MapsToLoopbackIpv6WithBindScopeDisclosure()
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService(localAddr: "::", localPort: 8080);
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, true, true, _ => true, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out _);

        Assert.True(dec.Allowed);
        Assert.True(launched);
        Assert.Equal("http://[::1]:8080/", launcher.LaunchedUris[0].AbsoluteUri);
        Assert.Contains("::", dec.BindScopeNote);
    }

    [Fact]
    public void BR05_Allowed_LoopbackHttps_ExplicitCandidate_LaunchesOnce()
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService(
            localAddr: "127.0.0.1",
            localPort: 5001,
            protocolNote: "https-tls-verified",
            hints: new[]
            {
                new DeclaredServiceEndpointHint("kestrel-https", "launchSettings.json", @"E:\FakeProject\backend", 5001, "127.0.0.1", "dotnet", "https://127.0.0.1:5001")
            });
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], "https://127.0.0.1:5001/", true, true, _ => true, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out _);

        Assert.True(dec.Allowed);
        Assert.True(launched);
        Assert.Equal("https://127.0.0.1:5001/", launcher.LaunchedUris[0].AbsoluteUri);
    }

    [Theory]
    [InlineData("BR06_file_scheme", "file:///C:/Windows/System32/cmd.exe", "disallowed_uri_scheme")]
    [InlineData("BR07_javascript_scheme", "javascript:alert(1)", "disallowed_uri_scheme")]
    [InlineData("BR08_data_scheme", "data:text/html,<script>alert(1)</script>", "forbidden_uri_characters")]
    [InlineData("BR09_ms_msdt_scheme", "ms-msdt:/id", "disallowed_uri_scheme")]
    [InlineData("BR10_embedded_credentials", "http://admin:secret@127.0.0.1:5173/", "embedded_credentials_blocked")]
    [InlineData("BR11_external_domain", "http://evil.example.com:5173/", "dns_host_disallowed")]
    [InlineData("BR12_localhost_spoof_domain", "http://localhost.evil.com:5173/", "dns_host_disallowed")]
    [InlineData("BR13_lan_ip_target", "http://192.168.1.50:5173/", "loopback_address_mismatch")]
    [InlineData("BR14_port_mismatch", "http://127.0.0.1:9999/", "port_mismatch")]
    [InlineData("BR15_shell_metachar_ampersand", "http://127.0.0.1:5173/?a=1&calc", "forbidden_uri_characters")]
    [InlineData("BR16_crlf_injection", "http://127.0.0.1:5173/\r\nX-Injected:1", "forbidden_uri_characters")]
    public void BR06_To_BR16_Denied_MaliciousOrInvalidUrls_ZeroLaunches(string caseId, string badUrl, string expectedReason)
    {
        Assert.NotEmpty(caseId);
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService(localAddr: "127.0.0.1", localPort: 5173);
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], badUrl, true, true, _ => true, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out _);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal(expectedReason, dec.ReasonCode);
        Assert.Empty(launcher.LaunchedUris);
    }

    [Fact]
    public void BR17_Denied_NoExplicitUserGesture_ZeroLaunches()
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService();
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, ExplicitUserGesture: false, PositiveHttpEvidence: true, RevalidateOwnership: _ => true),
            launcher, out bool launched, out _);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal("no_explicit_user_gesture", dec.ReasonCode);
        Assert.Empty(launcher.LaunchedUris);
    }

    [Fact]
    public void BR18_Denied_MissingPositiveHttpEvidence_ArbitraryTcpSocket_ZeroLaunches()
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService redisSvc = MakeObservedService(
            key: "svc-redis", displayName: "Redis", processName: "redis-server",
            localPort: 6379, protocolNote: "tcp-listener-unverified-protocol", hints: Array.Empty<DeclaredServiceEndpointHint>());

        Assert.False(ServiceBrowserLaunchPolicy.HasPositiveHttpEvidence(redisSvc, redisSvc.ObservedEndpoints[0]));

        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(redisSvc, redisSvc.ObservedEndpoints[0], null, true, PositiveHttpEvidence: false, RevalidateOwnership: _ => true),
            launcher, out bool launched, out _);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal("missing_positive_http_evidence", dec.ReasonCode);
        Assert.Empty(launcher.LaunchedUris);
    }

    [Theory]
    [InlineData(DevServiceOwnershipConfidence.Unowned)]
    [InlineData(DevServiceOwnershipConfidence.Ambiguous)]
    [InlineData(DevServiceOwnershipConfidence.Detached)]
    [InlineData(DevServiceOwnershipConfidence.SessionProcessOwned)]
    public void BR19_Denied_UnverifiedOwnership_ZeroLaunches(DevServiceOwnershipConfidence confidence)
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService(ownership: confidence);
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, true, true, RevalidateOwnership: _ => true, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out _);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal("ownership_not_verified", dec.ReasonCode);
        Assert.Empty(launcher.LaunchedUris);
    }

    [Theory]
    [InlineData(DevServiceLifecycleState.Stopped)]
    [InlineData(DevServiceLifecycleState.Failed)]
    [InlineData(DevServiceLifecycleState.Starting)]
    [InlineData(DevServiceLifecycleState.Unknown)]
    public void BR20_Denied_NonRunningLifecycle_ZeroLaunches(DevServiceLifecycleState state)
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService(state: state);
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, true, true, RevalidateOwnership: _ => true, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out _);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal("service_not_running", dec.ReasonCode);
        Assert.Empty(launcher.LaunchedUris);
    }

    [Fact]
    public void BR21_Denied_StaleEndpoint_ZeroLaunches()
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService(isStale: true);
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, true, true, RevalidateOwnership: _ => true, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out _);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal("stale_endpoint", dec.ReasonCode);
        Assert.Empty(launcher.LaunchedUris);
    }

    [Fact]
    public void BR22_Denied_OwnershipRevalidationFailure_ZeroLaunches()
    {
        var launcher = new RecordingBrowserLauncher();
        ObservedDevelopmentService svc = MakeObservedService();
        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, true, true, RevalidateOwnership: _ => false, RevalidateContext: MakeFreshReval(svc)),
            launcher, out bool launched, out _);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal("ownership_revalidation_failed", dec.ReasonCode);
        Assert.Empty(launcher.LaunchedUris);
    }

    // =========================================================================
    // U01 - U46: Surface Presenter, Contextual Preview, FullStack Layout, B5 Intelligence
    // =========================================================================

    [Fact]
    public void U01_To_U05_SurfacePresenter_HandlesEmptyLoadingErrorUnknownAndReadyStates()
    {
        DevelopmentServiceSurfaceModel loading = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(null, isLoading: true);
        Assert.Equal(DevelopmentServiceSurfaceState.Loading, loading.State);

        DevelopmentServiceSurfaceModel unknown = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(null, isLoading: false);
        Assert.Equal(DevelopmentServiceSurfaceState.Unknown, unknown.State);

        DevelopmentServiceSurfaceModel empty = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(
            SessionDevelopmentServiceSnapshot.Empty("s1", 1, @"E:\Fake"));
        Assert.Equal(DevelopmentServiceSurfaceState.Empty, empty.State);

        var errSnap = new SessionDevelopmentServiceSnapshot("s1", 1, null, [], [], DateTimeOffset.UtcNow, false, false, false, ObservationUnavailable: true, ObservationError: "API_KEY=sk-1234567890abcdef123456 denied");
        DevelopmentServiceSurfaceModel error = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(errSnap);
        Assert.Equal(DevelopmentServiceSurfaceState.Error, error.State);
        Assert.DoesNotContain("sk-1234567890abcdef123456", error.ErrorMessage ?? string.Empty);

        var readySnap = new SessionDevelopmentServiceSnapshot("s1", 2, @"E:\Fake", [MakeObservedService()], [], DateTimeOffset.UtcNow, false, false);
        DevelopmentServiceSurfaceModel ready = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(readySnap, sessionDisplayName: "PS7 #1");
        Assert.Equal(DevelopmentServiceSurfaceState.Ready, ready.State);
        Assert.Single(ready.LiveServices);
        Assert.Equal("Running (Listening)", ready.LiveServices[0].LifecycleBadgeText);
        Assert.Equal(DevServiceLifecycleState.Running, ready.LiveServices[0].LifecycleState); // Never promoted to Responding!
    }

    [Fact]
    public void U06_To_U12_SurfacePresenter_RedactsSecretsAndSeparatesDeclaredHints()
    {
        ObservedDevelopmentService dirtySvc = MakeObservedService(
            displayName: "API Server Bearer eyJhbGciOiJIUzI1NiJ9.secret.sig",
            localAddr: "0.0.0.0", localPort: 8000);
        var hint = new DeclaredServiceEndpointHint("api", "pyproject.toml", @"E:\Fake\api", 8000, "127.0.0.1", "python", "uvicorn app:app");
        var snap = new SessionDevelopmentServiceSnapshot("s1", 3, @"E:\Fake", [dirtySvc], [hint], DateTimeOffset.UtcNow, false, false);

        DevelopmentServiceSurfaceModel model = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(snap);
        Assert.Single(model.LiveServices);
        Assert.Single(model.DeclaredHints);

        DevelopmentServiceCardViewModel live = model.LiveServices[0];
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", live.DisplayName);
        Assert.Contains("[REDACTED_SECRET]", live.DisplayName);
        Assert.True(live.IsLiveObserved);
        Assert.True(live.CanOpenInBrowser);
        Assert.Contains(live.DetailLines, l => l.Contains("0.0.0.0:8000"));

        DevelopmentServiceCardViewModel decl = model.DeclaredHints[0];
        Assert.False(decl.IsLiveObserved);
        Assert.False(decl.CanOpenInBrowser);
        Assert.False(decl.CanCopyVerifiedEndpoint);
        Assert.Equal("Declared (Not Running)", decl.LifecycleBadgeText);
    }

    [Fact]
    public void U13_To_U20_ContextualPreview_DistinguishesAllSixPreviewTargetKinds()
    {
        Assert.Equal(PreviewTargetKind.StaticDocument, VisualPreviewService.ClassifyFileTargetKind(@"E:\Docs\README.md"));
        Assert.Equal(PreviewTargetKind.SourceArtifact, VisualPreviewService.ClassifyFileTargetKind(@"E:\Repo\src\App.tsx"));
        Assert.Equal(PreviewTargetKind.VerificationEvidence, VisualPreviewService.ClassifyFileTargetKind(@"E:\Repo\results.trx"));
        Assert.Equal(PreviewTargetKind.VerificationEvidence, VisualPreviewService.ClassifyFileTargetKind(@"E:\Repo\notes.txt", runId: "utavo-run-1"));

        ObservedDevelopmentService liveSvc = MakeObservedService();
        ContextualServicePreviewModel observedPrev = ContextualServicePreviewBuilder.BuildFromObservedService(liveSvc);
        Assert.Equal(PreviewTargetKind.ObservedOwnedEndpoint, observedPrev.TargetKind);
        Assert.True(observedPrev.CanOpenInBrowser);

        ContextualServicePreviewModel declaredPrev = ContextualServicePreviewBuilder.BuildFromDeclaredHint(liveSvc.DeclaredHints[0]);
        Assert.Equal(PreviewTargetKind.DeclaredServiceEndpoint, declaredPrev.TargetKind);
        Assert.False(declaredPrev.CanOpenInBrowser);

        ObservedDevelopmentService stoppedSvc = MakeObservedService(state: DevServiceLifecycleState.Stopped);
        ContextualServicePreviewModel unavailPrev = ContextualServicePreviewBuilder.BuildFromObservedService(stoppedSvc);
        Assert.Equal(PreviewTargetKind.UnavailableEndpoint, unavailPrev.TargetKind);
        Assert.False(unavailPrev.CanOpenInBrowser);
    }

    [Fact]
    public void U21_To_U28_FullStackPreset_IncludesDevelopmentServicesAndPreservesLiveSessions()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState defaultWs = engine.CreatePresetWorkspace(WorkspacePresetKind.DefaultTerminal, workingDirectory: @"E:\Fake");
        Assert.Single(DynamicWorkspaceEngine.EnumerateGroups(defaultWs.Root));
        Assert.Equal(WorkspacePaneType.Terminal, DynamicWorkspaceEngine.EnumerateGroups(defaultWs.Root).First().Tabs[0].PaneType);

        WorkspaceTabState fsWs = engine.CreateFullStackWorkspacePreset(projectId: "proj1", workingDirectory: @"E:\Fake", name: "Full Stack");
        List<WorkspacePaneDescriptor> panes = DynamicWorkspaceEngine.EnumerateGroups(fsWs.Root).SelectMany(g => g.Tabs).ToList();
        Assert.Contains(panes, p => p.PaneType == WorkspacePaneType.Editor);
        Assert.Contains(panes, p => p.PaneType == WorkspacePaneType.Terminal);
        Assert.Contains(panes, p => p.PaneType == WorkspacePaneType.Files);
        Assert.Contains(panes, p => p.PaneType == WorkspacePaneType.DevelopmentServices);
        Assert.Contains(panes, p => p.PaneType == WorkspacePaneType.VisualPreview);
        Assert.Contains(panes, p => p.PaneType == WorkspacePaneType.Verification);

        string originalTerminalPaneId = panes.First(p => p.PaneType == WorkspacePaneType.Terminal).PaneId;
        WorkspaceOperationResult toTerm = engine.SwitchWorkspacePresetPreservingPanes(fsWs, "Terminal");
        Assert.True(toTerm.Succeeded);
        WorkspaceOperationResult backToFs = engine.SwitchWorkspacePresetPreservingPanes(fsWs, "FullStack");
        Assert.True(backToFs.Succeeded);

        List<WorkspacePaneDescriptor> afterPanes = DynamicWorkspaceEngine.EnumerateGroups(fsWs.Root).SelectMany(g => g.Tabs).ToList();
        Assert.Contains(afterPanes, p => p.PaneId == originalTerminalPaneId && p.PaneType == WorkspacePaneType.Terminal);
        Assert.Contains(afterPanes, p => p.PaneType == WorkspacePaneType.DevelopmentServices);
    }

    [Fact]
    public void U29_To_U38_StageB5_SharedIntelligence_GuideCatalog_And_AssistantContextPacket_ServiceIntegration()
    {
        ObservedDevelopmentService pySvc = MakeObservedService(
            key: "svc-py", displayName: "FastAPI Backend", processName: "python",
            role: ComponentRoleKind.Backend, localAddr: "127.0.0.1", localPort: 8000,
            hints: [new DeclaredServiceEndpointHint("fastapi", "pyproject.toml", @"E:\Fake\backend", 8000, "127.0.0.1", "python", "uvicorn main:app")]);
        var snap = new SessionDevelopmentServiceSnapshot("s-b5", 7, @"E:\Fake", [pySvc], pySvc.DeclaredHints, DateTimeOffset.UtcNow, false, false);

        // PreparedCompletionSnapshot carries DevelopmentServices without breaking IsFreshFor
        var prepared = new PreparedCompletionSnapshot(
            "s-b5", 7, IntelligenceSnapshotStatus.Ready,
            new Dictionary<string, CommandToolSpec>(),
            new Dictionary<string, ProviderAvailabilityState>(),
            ProjectManifestSnapshot.Empty,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1),
            DevelopmentServices: snap);
        Assert.True(prepared.IsFreshFor(7, DateTimeOffset.UtcNow));
        Assert.Same(snap, prepared.DevelopmentServices);

        // SharedIntelligenceService emits clean service facts
        var shared = new SharedIntelligenceService(new StructuredCompletionService());
        IReadOnlyList<string> facts = shared.BuildServiceAwareContextFacts(snap);
        Assert.NotEmpty(facts);
        Assert.Contains(facts, f => f.Contains("FastAPI Backend") && f.Contains("127.0.0.1:8000"));
        Assert.Contains(facts, f => f.Contains("DeclaredService [StaticOnly]"));

        // Synchronous, non-blocking GuideCatalog.SearchContextualWithServices boosts Python/ports entries
        var sw = Stopwatch.StartNew();
        IReadOnlyList<GuideCatalog.ContextualGuideHit> hits = GuideCatalog.SearchContextualWithServices(
            "python", null, null, null, snap, limit: 10);
        sw.Stop();
        Assert.NotEmpty(hits);
        Assert.True(sw.ElapsedMilliseconds < 250, $"Guide search took {sw.ElapsedMilliseconds}ms");
        Assert.Contains(hits, h => h.Entry.Id == "python.run" && h.MatchReason.Contains("service runtime match", StringComparison.OrdinalIgnoreCase));

        // AssistantContextPacket includes structured service facts and redacts secrets
        var wsCtx = new WorkstationContextSnapshot(
            "PowerShell7", @"E:\Fake", null, null, null, false, "proj1", "FakeProject",
            ["python", "utavo"], ["pyproject.toml"], "Web", "PS7 #1");
        AssistantContextPacket packet = AssistantContextPacketBuilder.Build(
            "check running backend port", wsCtx, developmentServices: snap);
        Assert.Contains(packet.StructuredFacts, f => f.Contains("ObservedService:") && f.Contains("FastAPI Backend"));
        Assert.Contains(packet.StructuredFacts, f => f.Contains("DeclaredServiceHint:"));
    }

    // =========================================================================
    // 1000-Seed Deterministic State-Machine Adversarial Invariant Suite
    // =========================================================================

    [Fact]
    public void U39_To_U46_AdversarialStateMachine_1000Seeds_EnforcesAllInvariants()
    {
        var states = Enum.GetValues<DevServiceLifecycleState>();
        var ownerships = Enum.GetValues<DevServiceOwnershipConfidence>();
        string[] addrs = ["127.0.0.1", "::1", "0.0.0.0", "::", "192.168.1.25", "10.0.0.4", "8.8.8.8"];
        string[] procs = ["node", "python", "redis-server", "postgres", "dotnet"];

        for (int seed = 1; seed <= 1000; seed++)
        {
            var rng = new Random(seed);
            DevServiceLifecycleState state = states[rng.Next(states.Length)];
            DevServiceOwnershipConfidence ownership = ownerships[rng.Next(ownerships.Length)];
            string addr = addrs[rng.Next(addrs.Length)];
            int port = rng.Next(1024, 65000);
            bool stale = rng.Next(3) == 0;
            bool gesture = rng.Next(4) != 0;
            bool revalidate = rng.Next(5) != 0;
            string proc = procs[rng.Next(procs.Length)];
            bool isNonHttp = proc is "redis-server" or "postgres";

            ObservedDevelopmentService svc = MakeObservedService(
                key: $"svc-{seed}",
                displayName: $"Service-{seed} password=supersecret{seed}",
                state: state,
                ownership: ownership,
                localAddr: addr,
                localPort: port,
                isStale: stale,
                processName: proc,
                protocolNote: isNonHttp ? "tcp-listener-unverified-protocol" : "tcp-listener-http-declared",
                hints: isNonHttp ? Array.Empty<DeclaredServiceEndpointHint>() : [new DeclaredServiceEndpointHint("web", "package.json", @"E:\Fake", port, "localhost", "node", "vite")]);

            bool positiveHttp = ServiceBrowserLaunchPolicy.HasPositiveHttpEvidence(svc, svc.ObservedEndpoints[0]);
            if (isNonHttp)
                Assert.False(positiveHttp);

            var launcher = new RecordingBrowserLauncher();
            BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
                new BrowserLaunchRequest(svc, svc.ObservedEndpoints[0], null, gesture, positiveHttp, _ => revalidate, RevalidateContext: MakeFreshReval(svc)),
                launcher, out bool launched, out _);

            bool shouldAllow =
                gesture &&
                revalidate &&
                !stale &&
                positiveHttp &&
                (state is DevServiceLifecycleState.Running or DevServiceLifecycleState.Responding) &&
                ownership == DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint &&
                (addr is "127.0.0.1" or "::1" or "0.0.0.0" or "::");

            Assert.Equal(shouldAllow, dec.Allowed);
            Assert.Equal(shouldAllow, launched);
            Assert.Equal(shouldAllow ? 1 : 0, launcher.LaunchedUris.Count);
            if (launched)
            {
                Assert.True(launcher.LaunchedUris[0].Scheme is "http" or "https");
                Assert.True(launcher.LaunchedUris[0].Host is "127.0.0.1" or "[::1]" or "localhost");
                Assert.Equal(port, launcher.LaunchedUris[0].Port);
            }

            // Presenter must never leak the embedded password and never promote Running->Responding
            DevelopmentServiceCardViewModel card = DevelopmentServiceSurfacePresenter.MapObservedService(svc, "PS7 #1");
            Assert.DoesNotContain($"supersecret{seed}", card.DisplayName);
            if (state == DevServiceLifecycleState.Running)
                Assert.Equal(DevServiceLifecycleState.Running, card.LifecycleState);
        }
    }

    // =========================================================================
    // N01 - N12: Mutation Negative Controls
    // =========================================================================

    [Fact]
    public void N01_To_N12_MutationNegativeControls_EverySingleGateDetectsTampering()
    {
        ObservedDevelopmentService valid = MakeObservedService();
        ObservedServiceEndpoint ep = valid.ObservedEndpoints[0];

        // Baseline valid
        Assert.True(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, ep, null, true, true, _ => true, RevalidateContext: MakeFreshReval(valid))).Allowed);

        // N01: mutate gesture -> false
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, ep, null, false, true, _ => true, RevalidateContext: MakeFreshReval(valid))).Allowed);
        // N02: mutate positiveHttp -> false
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, ep, null, true, false, _ => true, RevalidateContext: MakeFreshReval(valid))).Allowed);
        // N03: mutate revalidation -> false
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, ep, null, true, true, _ => false, RevalidateContext: MakeFreshReval(valid))).Allowed);
        // N04: mutate stale -> true
        ObservedServiceEndpoint staleEp = ep with { IsStale = true };
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, staleEp, null, true, true, _ => true, RevalidateContext: MakeFreshReval(valid, staleEp))).Allowed);
        // N05: mutate lifecycle -> Stopped
        ObservedDevelopmentService stoppedSvc = valid with { LifecycleState = DevServiceLifecycleState.Stopped };
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(stoppedSvc, ep, null, true, true, _ => true, RevalidateContext: MakeFreshReval(stoppedSvc))).Allowed);
        // N06: mutate ownership -> Ambiguous
        ObservedDevelopmentService ambigSvc = valid with { OwnershipConfidence = DevServiceOwnershipConfidence.Ambiguous };
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(ambigSvc, ep, null, true, true, _ => true, RevalidateContext: MakeFreshReval(ambigSvc))).Allowed);
        // N07: mutate scheme -> file
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, ep, "file:///C:/test.html", true, true, _ => true, RevalidateContext: MakeFreshReval(valid))).Allowed);
        // N08: mutate host -> external
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, ep, "http://example.com:5173/", true, true, _ => true, RevalidateContext: MakeFreshReval(valid))).Allowed);
        // N09: mutate port -> mismatch
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, ep, "http://127.0.0.1:5174/", true, true, _ => true, RevalidateContext: MakeFreshReval(valid))).Allowed);
        // N10: mutate credentials -> userinfo
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, ep, "http://u:p@127.0.0.1:5173/", true, true, _ => true, RevalidateContext: MakeFreshReval(valid))).Allowed);
        // N11: mutate bind address -> LAN IP
        ObservedServiceEndpoint lanEp = ep with { LocalAddress = "192.168.1.5" };
        Assert.False(ServiceBrowserLaunchPolicy.Evaluate(new BrowserLaunchRequest(valid, lanEp, null, true, true, _ => true, RevalidateContext: MakeFreshReval(valid, lanEp))).Allowed);
        // N12: mutate declared hint -> cannot open
        Assert.False(ContextualServicePreviewBuilder.BuildFromDeclaredHint(valid.DeclaredHints[0]).CanOpenInBrowser);
    }

    // =========================================================================
    // I01 - I32: Real Full-Stack Node.js + Python Integration Fixture
    // =========================================================================

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool WaitForTcpPortListening(int port, int timeoutMs = 6000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                using var client = new TcpClient();
                IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);
                if (ar.AsyncWaitHandle.WaitOne(150))
                {
                    client.EndConnect(ar);
                    return true;
                }
            }
            catch
            {
                // Retry until bound
            }
            Thread.Sleep(100);
        }
        return false;
    }

    [Fact]
    public void I01_To_I32_LiveFullStack_NodeAndPythonFixture_EndToEndObservationPreviewAndPolicy()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wctl_p4b_fs_{Guid.NewGuid():N}");
        string feDir = Path.Combine(tempRoot, "frontend");
        string beDir = Path.Combine(tempRoot, "backend");
        Directory.CreateDirectory(feDir);
        Directory.CreateDirectory(beDir);

        int nodePort = GetFreeLoopbackPort();
        int pyPort = GetFreeLoopbackPort();

        // Write static manifests + secret .env file that MUST NEVER leak
        File.WriteAllText(Path.Combine(feDir, "package.json"), $"{{\"name\":\"p4b-frontend\",\"scripts\":{{\"dev\":\"vite --port {nodePort}\"}}}}");
        File.WriteAllText(Path.Combine(beDir, "pyproject.toml"), $"[project]\nname = \"p4b-backend\"\n[tool.uvicorn]\nport = {pyPort}\n");
        File.WriteAllText(Path.Combine(beDir, ".env"), "DATABASE_URL=postgres://admin:supersecret@localhost/db\nAPI_KEY=sk-live-secret-do-not-leak-9876543210\n");

        Process? nodeProc = null;
        Process? pyProc = null;
        try
        {
            // Spawn real loopback Node.js HTTP server
            string nodeScript = $"const http=require('http');http.createServer((q,s)=>{{s.end('ok')}}).listen({nodePort},'127.0.0.1');";
            nodeProc = Process.Start(new ProcessStartInfo
            {
                FileName = "node",
                ArgumentList = { "-e", nodeScript },
                WorkingDirectory = feDir,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            // Spawn real loopback Python HTTP server
            pyProc = Process.Start(new ProcessStartInfo
            {
                FileName = "python",
                ArgumentList = { "-m", "http.server", pyPort.ToString(), "--bind", "127.0.0.1" },
                WorkingDirectory = beDir,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            Assert.NotNull(nodeProc);
            Assert.NotNull(pyProc);
            Assert.True(WaitForTcpPortListening(nodePort), $"Node server failed to bind 127.0.0.1:{nodePort}");
            Assert.True(WaitForTcpPortListening(pyPort), $"Python server failed to bind 127.0.0.1:{pyPort}");

            // Static scanner must discover package.json/pyproject hints and NEVER read .env secrets
            IReadOnlyList<DeclaredServiceEndpointHint> feHints = DeclaredDevEndpointScanner.ScanComponentDirectory(feDir);
            IReadOnlyList<DeclaredServiceEndpointHint> beHints = DeclaredDevEndpointScanner.ScanComponentDirectory(beDir);
            Assert.Contains(feHints, h => h.DeclaredPort == nodePort);
            Assert.DoesNotContain(beHints, h => (h.SourceFile ?? "").Contains(".env", StringComparison.OrdinalIgnoreCase));

            // Observe live processes & listening sockets via REAL OS Win32 snapshots in DevelopmentServiceObservationService
            int selfPid = Environment.ProcessId;
            long selfTicks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

            var observer = new DevelopmentServiceObservationService();
            SessionDevelopmentServiceSnapshot liveSnap = observer.ObserveSession(
                sessionId: "sess-live-fullstack",
                paneId: "pane-live-1",
                workspaceId: "ws-live-1",
                contextGeneration: 1,
                activeComponentId: "fullstack",
                activeComponentRoot: tempRoot,
                activeComponentRole: ComponentRoleKind.FullStack,
                launcherPid: selfPid,
                launcherCreationTimeUtcTicks: selfTicks,
                shellPid: selfPid,
                shellCreationTimeUtcTicks: selfTicks,
                sessionExited: false,
                declaredHints: feHints.Concat(beHints).ToList(),
                forceRefresh: true);

            Assert.True(liveSnap.Services.Count >= 2, $"Expected >=2 live observed services (node+python), got {liveSnap.Services.Count}");
            ObservedDevelopmentService nodeSvc = liveSnap.Services.First(s => s.ObservedEndpoints.Any(e => e.LocalPort == nodePort));
            ObservedDevelopmentService pySvc = liveSnap.Services.First(s => s.ObservedEndpoints.Any(e => e.LocalPort == pyPort));
            Assert.Equal(DevServiceLifecycleState.Running, nodeSvc.LifecycleState);
            Assert.Equal(DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint, nodeSvc.OwnershipConfidence);
            Assert.Equal(DevServiceLifecycleState.Running, pySvc.LifecycleState);
            Assert.Equal(DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint, pySvc.OwnershipConfidence);

            // Presenter + Preview + Browser launch seam on live Node.js service
            DevelopmentServiceSurfaceModel surface = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(liveSnap, sessionDisplayName: "PS7 #Live");
            Assert.Equal(DevelopmentServiceSurfaceState.Ready, surface.State);
            Assert.True(surface.LiveServices.Count >= 2);

            ContextualServicePreviewModel nodePreview = ContextualServicePreviewBuilder.BuildFromObservedService(nodeSvc);
            Assert.Equal(PreviewTargetKind.ObservedOwnedEndpoint, nodePreview.TargetKind);
            Assert.True(nodePreview.CanOpenInBrowser);

            var launcher = new RecordingBrowserLauncher();
            BrowserLaunchDecision launchDec = ServiceBrowserLaunchPolicy.TryLaunch(
                new BrowserLaunchRequest(nodeSvc, nodeSvc.ObservedEndpoints[0], null, true, ServiceBrowserLaunchPolicy.HasPositiveHttpEvidence(nodeSvc, nodeSvc.ObservedEndpoints[0]), _ => !nodeProc!.HasExited, RevalidateContext: MakeFreshReval(nodeSvc)),
                launcher, out bool launched, out _);
            Assert.True(launchDec.Allowed);
            Assert.True(launched);
            Assert.Equal($"http://127.0.0.1:{nodePort}/", launcher.LaunchedUris[0].AbsoluteUri);

            // Stage B5 AssistantContextPacket with live snapshot must include services and zero .env secrets
            var wsCtx = new WorkstationContextSnapshot(
                "PowerShell7", tempRoot, null, null, null, false, "p4b-fs", "FullStackFixture",
                ["node", "python"], ["package.json", "pyproject.toml"], "Web", "PS7 #Live");
            AssistantContextPacket packet = AssistantContextPacketBuilder.Build("what services are running", wsCtx, developmentServices: liveSnap);
            string joinedFacts = string.Join("\n", packet.StructuredFacts);
            Assert.Contains(nodePort.ToString(), joinedFacts);
            Assert.Contains(pyPort.ToString(), joinedFacts);
            Assert.DoesNotContain("sk-live-secret-do-not-leak-9876543210", joinedFacts);
            Assert.DoesNotContain("supersecret", joinedFacts);

            // Stop real processes -> ownership revalidation MUST immediately deny launch
            nodeProc.Kill(entireProcessTree: true);
            nodeProc.WaitForExit(3000);
            pyProc.Kill(entireProcessTree: true);
            pyProc.WaitForExit(3000);

            BrowserLaunchDecision postStopDec = ServiceBrowserLaunchPolicy.TryLaunch(
                new BrowserLaunchRequest(nodeSvc, nodeSvc.ObservedEndpoints[0], null, true, true, _ => !nodeProc.HasExited, RevalidateContext: MakeFreshReval(nodeSvc)),
                launcher, out bool launchedAfterStop, out _);
            Assert.False(postStopDec.Allowed);
            Assert.False(launchedAfterStop);
            Assert.Equal("ownership_revalidation_failed", postStopDec.ReasonCode);
            Assert.Single(launcher.LaunchedUris); // Still only 1 launch total
        }
        finally
        {
            try { if (nodeProc is { HasExited: false }) nodeProc.Kill(entireProcessTree: true); } catch { }
            try { if (pyProc is { HasExited: false }) pyProc.Kill(entireProcessTree: true); } catch { }
            try { nodeProc?.Dispose(); pyProc?.Dispose(); } catch { }
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
