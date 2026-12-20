using System.Collections.Concurrent;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Phase 4B.1 Stage S1 + S2 qualification tests:
/// - E01-E32 shared endpoint action authority security matrix across BOTH Services and Preview routes.
/// - C01-C11 service identity continuity (no port-only fallback), HttpEvidenceKind classification,
///   workspace multi-session surface modeling, and production UI wiring verification.
/// </summary>
public sealed class R82A2Phase4B1EndpointAuthorityAndIntegrationTests
{
    private sealed class RecordingLauncher : ISystemBrowserLauncher
    {
        private readonly Action? _onLaunch;
        public ConcurrentQueue<Uri> Launches { get; } = new();

        public RecordingLauncher(Action? onLaunch = null)
        {
            _onLaunch = onLaunch;
        }

        public bool Launch(Uri verifiedLoopbackUri, out string? error)
        {
            _onLaunch?.Invoke();
            Launches.Enqueue(verifiedLoopbackUri);
            error = null;
            return true;
        }
    }

    private static ObservedDevelopmentService MakeService(
        string serviceKey = "svc-vite-01",
        string displayName = "Vite Dev Server",
        string processName = "node",
        string localAddr = "127.0.0.1",
        int localPort = 5173,
        string? addressFamily = null,
        string? bindScope = null,
        int pid = 7100,
        long creationTicks = 638950000000000000L,
        string workspaceId = "ws-01",
        string sessionId = "sess-01",
        string componentId = "frontend",
        string componentRoot = @"E:\FakeApp\frontend",
        DevServiceLifecycleState state = DevServiceLifecycleState.Running,
        DevServiceOwnershipConfidence ownership = DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint,
        bool isStale = false,
        string protocolNote = "tcp-listener-unverified-protocol",
        HttpEvidenceKind httpEvidence = HttpEvidenceKind.HttpDeclared,
        IReadOnlyList<DeclaredServiceEndpointHint>? hints = null,
        DateTimeOffset? observedAtUtc = null)
    {
        DateTimeOffset obs = observedAtUtc ?? DateTimeOffset.UtcNow;
        string fam = addressFamily ?? (localAddr.Contains(':') ? "IPv6" : "IPv4");
        string scope = bindScope ?? (localAddr is "0.0.0.0" or "::" ? "Wildcard" : "Loopback");
        var proc = new ProcessIdentityKey(pid, creationTicks, processName, $@"C:\tools\{processName}.exe", 1000);
        var ep = new ObservedServiceEndpoint(
            LocalAddress: localAddr,
            LocalPort: localPort,
            AddressFamily: fam,
            BindScope: scope,
            OwningPid: pid,
            OwningProcessCreationUtcTicks: creationTicks,
            ObservedAtUtc: obs,
            IsStale: isStale,
            ProtocolNote: protocolNote,
            HttpEvidence: httpEvidence,
            Transport: "tcp");

        IReadOnlyList<DeclaredServiceEndpointHint> resolvedHints = hints ?? new[]
        {
            new DeclaredServiceEndpointHint("vite", "package.json", componentRoot, localPort, "127.0.0.1", "node", $"vite --port {localPort}")
        };

        return new ObservedDevelopmentService(
            ServiceKey: serviceKey,
            DisplayName: displayName,
            SessionId: sessionId,
            PaneId: "pane-term-01",
            WorkspaceId: workspaceId,
            ComponentId: componentId,
            ComponentRoot: componentRoot,
            ComponentRole: ComponentRoleKind.Frontend,
            LifecycleState: state,
            OwnershipConfidence: ownership,
            OwningProcess: proc,
            ProcessTree: new[] { proc },
            ObservedEndpoints: new[] { ep },
            DeclaredHints: resolvedHints,
            LastExitCode: null,
            StartedAtUtc: obs.AddMinutes(-1),
            LastObservedAtUtc: obs,
            StoppedAtUtc: null,
            StatusSummary: "Running");
    }

    private static SessionDevelopmentServiceSnapshot MakeSnapshot(
        ObservedDevelopmentService service,
        DateTimeOffset? observedAtUtc = null,
        bool unavailable = false)
    {
        return new SessionDevelopmentServiceSnapshot(
            SessionId: service.SessionId,
            ContextGeneration: 5,
            ComponentRoot: service.ComponentRoot,
            Services: new[] { service },
            DeclaredHints: service.DeclaredHints,
            ObservedAtUtc: observedAtUtc ?? DateTimeOffset.UtcNow,
            HasAmbiguousOwnership: false,
            HasStaleEndpoints: false,
            FromCoalescedCache: false,
            ObservationUnavailable: unavailable,
            ObservationError: unavailable ? "tcp table unavailable" : null);
    }

    private static EndpointRevalidationContext MakeFreshContext(
        ObservedDevelopmentService service,
        bool sessionClosed = false,
        string? workspaceId = null,
        string? componentId = null,
        long contextGeneration = 5,
        DateTimeOffset? nowUtc = null,
        bool unavailable = false,
        bool wildcardMappingVerified = true,
        DateTimeOffset? snapshotObservedAt = null)
    {
        SessionDevelopmentServiceSnapshot snap = MakeSnapshot(service, snapshotObservedAt, unavailable);
        return new EndpointRevalidationContext(
            FreshSnapshot: unavailable ? null : snap,
            SessionClosed: sessionClosed,
            CurrentWorkspaceId: workspaceId ?? service.WorkspaceId,
            CurrentComponentId: componentId ?? service.ComponentId,
            CurrentContextGeneration: contextGeneration,
            NowUtc: nowUtc ?? DateTimeOffset.UtcNow,
            MaxObservationAge: TimeSpan.FromSeconds(30),
            ObservationUnavailable: unavailable,
            WildcardMappingVerified: wildcardMappingVerified);
    }

    // =========================================================================
    // E01 - E08: Authorized Loopback & Wildcard Cases (Both Services & Preview)
    // =========================================================================

    [Theory]
    [InlineData("services_pane")]
    [InlineData("preview_pane")]
    public void E01_To_E08_AuthorizedLoopbackAndWildcard_BothRoutes_LaunchExactIpLiteral(string route)
    {
        var auth = new DevelopmentServiceActionAuthority();

        // E01: IPv4 loopback 127.0.0.1
        {
            var launcher = new RecordingLauncher();
            ObservedDevelopmentService svc = MakeService(localAddr: "127.0.0.1", localPort: 5173);
            ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);
            BrowserLaunchDecision dec = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc), RouteName: route),
                launcher, out bool launched, out _);
            Assert.True(dec.Allowed);
            Assert.True(launched);
            Assert.Single(launcher.Launches);
            Assert.Equal("http://127.0.0.1:5173/", launcher.Launches.First().AbsoluteUri);
        }

        // E02: IPv6 loopback [::1]
        {
            var launcher = new RecordingLauncher();
            ObservedDevelopmentService svc = MakeService(localAddr: "::1", localPort: 3000);
            ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);
            BrowserLaunchDecision dec = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc), RouteName: route),
                launcher, out bool launched, out _);
            Assert.True(dec.Allowed);
            Assert.True(launched);
            Assert.Single(launcher.Launches);
            Assert.Equal("http://[::1]:3000/", launcher.Launches.First().AbsoluteUri);
        }

        // E03: IPv4 loopback 127.0.0.2
        {
            var launcher = new RecordingLauncher();
            ObservedDevelopmentService svc = MakeService(localAddr: "127.0.0.2", localPort: 8080);
            ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);
            BrowserLaunchDecision dec = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc), RouteName: route),
                launcher, out bool launched, out _);
            Assert.True(dec.Allowed);
            Assert.True(launched);
            Assert.Equal("http://127.0.0.2:8080/", launcher.Launches.First().AbsoluteUri);
        }

        // E04: Wildcard 0.0.0.0 with wildcardMappingVerified=true
        {
            var launcher = new RecordingLauncher();
            ObservedDevelopmentService svc = MakeService(localAddr: "0.0.0.0", localPort: 8000);
            ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);
            BrowserLaunchDecision dec = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc, wildcardMappingVerified: true), RouteName: route),
                launcher, out bool launched, out _);
            Assert.True(dec.Allowed);
            Assert.True(launched);
            Assert.Equal("http://127.0.0.1:8000/", launcher.Launches.First().AbsoluteUri);
            Assert.Contains("0.0.0.0", dec.BindScopeNote ?? string.Empty);
        }

        // E05: Wildcard 0.0.0.0 with wildcardMappingVerified=false -> DENIED
        {
            var launcher = new RecordingLauncher();
            ObservedDevelopmentService svc = MakeService(localAddr: "0.0.0.0", localPort: 8000);
            ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);
            BrowserLaunchDecision dec = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc, wildcardMappingVerified: false), RouteName: route),
                launcher, out bool launched, out _);
            Assert.False(dec.Allowed);
            Assert.False(launched);
            Assert.Equal("wildcard_mapping_not_verified", dec.ReasonCode);
            Assert.Empty(launcher.Launches);
        }

        // E06: Wildcard :: with wildcardMappingVerified=true
        {
            var launcher = new RecordingLauncher();
            ObservedDevelopmentService svc = MakeService(localAddr: "::", localPort: 8081);
            ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);
            BrowserLaunchDecision dec = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc, wildcardMappingVerified: true), RouteName: route),
                launcher, out bool launched, out _);
            Assert.True(dec.Allowed);
            Assert.True(launched);
            Assert.Equal("http://[::1]:8081/", launcher.Launches.First().AbsoluteUri);
        }

        // E07: Wildcard :: with wildcardMappingVerified=false -> DENIED
        {
            var launcher = new RecordingLauncher();
            ObservedDevelopmentService svc = MakeService(localAddr: "::", localPort: 8081);
            ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);
            BrowserLaunchDecision dec = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc, wildcardMappingVerified: false), RouteName: route),
                launcher, out bool launched, out _);
            Assert.False(dec.Allowed);
            Assert.False(launched);
            Assert.Equal("wildcard_mapping_not_verified", dec.ReasonCode);
            Assert.Empty(launcher.Launches);
        }

        // E08: Verified HTTPS provenance -> Allowed with https://
        {
            var launcher = new RecordingLauncher();
            ObservedDevelopmentService svc = MakeService(
                localAddr: "127.0.0.1",
                localPort: 5001,
                protocolNote: "https-tls-verified",
                hints: new[] { new DeclaredServiceEndpointHint("kestrel", "launchSettings.json", @"E:\FakeApp\api", 5001, "127.0.0.1", "dotnet", "https://127.0.0.1:5001") });
            ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);
            BrowserLaunchDecision dec = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc), CandidateUrl: "https://127.0.0.1:5001/", RouteName: route),
                launcher, out bool launched, out _);
            Assert.True(dec.Allowed);
            Assert.True(launched);
            Assert.Equal("https://127.0.0.1:5001/", launcher.Launches.First().AbsoluteUri);
        }
    }

    // =========================================================================
    // E09 - E23: Malicious, Unproven, Non-Loopback, Injection & Override Cases
    // =========================================================================

    [Theory]
    [InlineData("E09_unproven_https", "https://127.0.0.1:5173/", null, "127.0.0.1", "services_pane")]
    [InlineData("E09_unproven_https", "https://127.0.0.1:5173/", null, "127.0.0.1", "preview_pane")]
    [InlineData("E10_dns_localhost", "http://localhost:5173/", null, "127.0.0.1", "services_pane")]
    [InlineData("E10_dns_localhost", "http://localhost:5173/", null, "127.0.0.1", "preview_pane")]
    [InlineData("E11_external_domain", "http://evil.example.com:5173/", null, "127.0.0.1", "services_pane")]
    [InlineData("E11_external_domain", "http://evil.example.com:5173/", null, "127.0.0.1", "preview_pane")]
    [InlineData("E12_spoof_localhost", "http://localhost.evil.com:5173/", null, "127.0.0.1", "services_pane")]
    [InlineData("E12_spoof_localhost", "http://localhost.evil.com:5173/", null, "127.0.0.1", "preview_pane")]
    [InlineData("E13_lan_ip_bind", null, null, "192.168.1.50", "services_pane")]
    [InlineData("E13_lan_ip_bind", null, null, "192.168.1.50", "preview_pane")]
    [InlineData("E14_link_local_v4", null, null, "169.254.1.10", "services_pane")]
    [InlineData("E14_link_local_v6", null, null, "fe80::1", "preview_pane")]
    [InlineData("E15_file_scheme", "file:///C:/Windows/System32/cmd.exe", null, "127.0.0.1", "services_pane")]
    [InlineData("E16_javascript_scheme", "javascript:alert(1)", null, "127.0.0.1", "preview_pane")]
    [InlineData("E17_data_scheme", "data:text/html,<script>1</script>", null, "127.0.0.1", "services_pane")]
    [InlineData("E18_ms_msdt_scheme", "ms-msdt:/id", null, "127.0.0.1", "preview_pane")]
    [InlineData("E19_embedded_creds", "http://admin:secret@127.0.0.1:5173/", null, "127.0.0.1", "services_pane")]
    [InlineData("E20_injected_path_query", "http://127.0.0.1:5173/admin?x=1#frag", null, "127.0.0.1", "preview_pane")]
    [InlineData("E21_shell_metachar", "http://127.0.0.1:5173/?a=1&calc", null, "127.0.0.1", "services_pane")]
    [InlineData("E22_port_mismatch", "http://127.0.0.1:9999/", null, "127.0.0.1", "preview_pane")]
    [InlineData("E23_host_override", null, "localhost", "127.0.0.1", "services_pane")]
    [InlineData("E23_host_override_lan", null, "192.168.1.50", "127.0.0.1", "preview_pane")]
    public void E09_To_E23_DeniedDestinations_ZeroLaunches(
        string caseId,
        string? candidateUrl,
        string? hostOverride,
        string observedBindAddr,
        string route)
    {
        Assert.NotEmpty(caseId);
        var auth = new DevelopmentServiceActionAuthority();
        var launcher = new RecordingLauncher();
        ObservedDevelopmentService svc = MakeService(localAddr: observedBindAddr, localPort: 5173);
        ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);

        BrowserLaunchDecision dec = auth.TryExecuteBrowserLaunch(
            new EndpointActionRequest(
                Service: svc,
                Endpoint: svc.ObservedEndpoints[0],
                ExpectedIdentity: id,
                ExplicitUserGesture: true,
                RevalidateOwnership: _ => MakeFreshContext(svc),
                CandidateUrl: candidateUrl,
                BrowserTargetHostOverride: hostOverride,
                RouteName: route),
            launcher,
            out bool launched,
            out _);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Empty(launcher.Launches);
    }

    // =========================================================================
    // E24 - E32: Lifecycle, Identity, Revalidation, Evidence & Concurrency Gates
    // =========================================================================

    [Theory]
    [InlineData("services_pane")]
    [InlineData("preview_pane")]
    public void E24_To_E31_DeniedAuthorityGates_ZeroLaunches(string route)
    {
        var auth = new DevelopmentServiceActionAuthority();
        ObservedDevelopmentService svc = MakeService();
        ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);

        // E24: No explicit user gesture
        {
            var l = new RecordingLauncher();
            var d = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, ExplicitUserGesture: false, _ => MakeFreshContext(svc), RouteName: route),
                l, out bool launched, out _);
            Assert.False(d.Allowed);
            Assert.False(launched);
            Assert.Equal("no_explicit_user_gesture", d.ReasonCode);
            Assert.Empty(l.Launches);
        }

        // E25: Missing ownership revalidator (fail closed)
        {
            var l = new RecordingLauncher();
            var d = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, ExplicitUserGesture: true, RevalidateOwnership: null, RouteName: route),
                l, out bool launched, out _);
            Assert.False(d.Allowed);
            Assert.False(launched);
            Assert.Equal("missing_ownership_revalidator", d.ReasonCode);
            Assert.Empty(l.Launches);
        }

        // E26: Session closed at revalidation
        {
            var l = new RecordingLauncher();
            var d = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc, sessionClosed: true), RouteName: route),
                l, out bool launched, out _);
            Assert.False(d.Allowed);
            Assert.False(launched);
            Assert.Equal("session_closed", d.ReasonCode);
            Assert.Empty(l.Launches);
        }

        // E27: Workspace changed / context generation changed
        {
            var l = new RecordingLauncher();
            var d1 = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc, workspaceId: "ws-other"), RouteName: route),
                l, out bool launched1, out _);
            var d2 = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc, contextGeneration: 99), RouteName: route),
                l, out bool launched2, out _);
            Assert.False(d1.Allowed);
            Assert.False(launched1);
            Assert.Equal("workspace_changed", d1.ReasonCode);
            Assert.False(d2.Allowed);
            Assert.False(launched2);
            Assert.Equal("context_generation_changed", d2.ReasonCode);
            Assert.Empty(l.Launches);
        }

        // E28: PID reused with different creation ticks
        {
            var l = new RecordingLauncher();
            ObservedDevelopmentService reusedPidSvc = MakeService(pid: 7100, creationTicks: 638950000099999999L);
            var d = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(reusedPidSvc), RouteName: route),
                l, out bool launched, out _);
            Assert.False(d.Allowed);
            Assert.False(launched);
            Assert.Empty(l.Launches);
        }

        // E29: Endpoint belongs to another session
        {
            var l = new RecordingLauncher();
            ObservedDevelopmentService otherSessSvc = MakeService(sessionId: "sess-other");
            var d = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(otherSessSvc), RouteName: route),
                l, out bool launched, out _);
            Assert.False(d.Allowed);
            Assert.False(launched);
            Assert.Equal("endpoint_belongs_to_another_session", d.ReasonCode);
            Assert.Empty(l.Launches);
        }

        // E30: Observation unavailable or snapshot too old
        {
            var l = new RecordingLauncher();
            var d1 = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc, unavailable: true), RouteName: route),
                l, out bool launched1, out _);
            var d2 = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc, snapshotObservedAt: DateTimeOffset.UtcNow.AddMinutes(-5)), RouteName: route),
                l, out bool launched2, out _);
            Assert.False(d1.Allowed);
            Assert.False(launched1);
            Assert.Equal("observation_unavailable", d1.ReasonCode);
            Assert.False(d2.Allowed);
            Assert.False(launched2);
            Assert.Empty(l.Launches);
        }

        // E31: Generic node/python socket or misleading "api" name without positive HTTP evidence
        {
            var l = new RecordingLauncher();
            ObservedDevelopmentService genericNode = MakeService(
                serviceKey: "svc-generic-api",
                displayName: "api-worker",
                processName: "node",
                localPort: 9229,
                httpEvidence: HttpEvidenceKind.TcpListenerObserved,
                hints: Array.Empty<DeclaredServiceEndpointHint>());
            ActionableEndpointIdentity gid = ActionableEndpointIdentity.FromObserved(genericNode, genericNode.ObservedEndpoints[0], 5);
            var d = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(genericNode, genericNode.ObservedEndpoints[0], gid, true, _ => MakeFreshContext(genericNode), RouteName: route),
                l, out bool launched, out _);
            Assert.False(d.Allowed);
            Assert.False(launched);
            Assert.Equal("missing_positive_http_evidence", d.ReasonCode);
            Assert.Empty(l.Launches);
        }
    }

    [Fact]
    public async Task E32_RapidDoubleClick_InFlightGuardAllowsOnlyOneLaunch_AndDisclosesResidualToctou()
    {
        Assert.False(string.IsNullOrWhiteSpace(DevelopmentServiceActionAuthority.ResidualToctouDisclosure));
        Assert.Contains("TOCTOU", DevelopmentServiceActionAuthority.ResidualToctouDisclosure, StringComparison.OrdinalIgnoreCase);

        var auth = new DevelopmentServiceActionAuthority();
        ObservedDevelopmentService svc = MakeService();
        ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], 5);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var launcher = new RecordingLauncher(() =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        });

        Task<(BrowserLaunchDecision Dec, bool Launched)> first = Task.Run(() =>
        {
            var dec = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc), RouteName: "services_pane"),
                launcher, out bool launched, out _);
            return (dec, launched);
        }, TestContext.Current.CancellationToken);

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        BrowserLaunchDecision secondDec = auth.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, svc.ObservedEndpoints[0], id, true, _ => MakeFreshContext(svc), RouteName: "preview_pane"),
            launcher, out bool secondLaunched, out _);

        release.Set();
        (BrowserLaunchDecision firstDec, bool firstLaunched) = await first;

        Assert.True(firstDec.Allowed);
        Assert.True(firstLaunched);
        Assert.False(secondDec.Allowed);
        Assert.False(secondLaunched);
        Assert.Equal("launch_already_in_progress", secondDec.ReasonCode);
        Assert.Single(launcher.Launches);
    }

    // =========================================================================
    // C01 - C11: Service Continuity (No Port-Only Fallback), HttpEvidenceKind,
    //            Workspace Multi-Session Presenter & Production Wiring Audit
    // =========================================================================

    [Fact]
    public void C01_To_C05_ServiceContinuity_PreservesProcessTreeIdentity_AndNeverFallsBackToPortOnly()
    {
        var t0 = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var shellProc = new ProcessIdentityKey(1000, 100L, "pwsh", @"C:\Program Files\PowerShell\7\pwsh.exe", 500);
        var childA = new ProcessIdentityKey(2001, 200L, "node", @"C:\tools\node.exe", 1000);
        var grandchildA = new ProcessIdentityKey(2002, 201L, "node", @"C:\tools\node.exe", 2001);
        var unrelatedChildB = new ProcessIdentityKey(3001, 300L, "python", @"C:\tools\python.exe", 1000);
        var reusedPidA = new ProcessIdentityKey(2001, 999L, "node", @"C:\tools\node.exe", 1000);

        IReadOnlyList<ProcessIdentityKey> procs = new[] { shellProc, childA, grandchildA };
        IReadOnlyList<ListeningTcpEndpointSnapshot> listeners = new[]
        {
            new ListeningTcpEndpointSnapshot(2002, "127.0.0.1", 5173, "IPv4", "Loopback")
        };

        // Poll 1: childA -> grandchildA listening on 5173
        SessionDevelopmentServiceSnapshot s1 = DevelopmentServiceStateMachine.Evaluate(
            new SessionProcessObservationInput(
                SessionId: "sess-c",
                PaneId: "pane-c",
                WorkspaceId: "ws-c",
                ContextGeneration: 1,
                ActiveComponentId: "frontend",
                ActiveComponentRoot: @"E:\Fake\frontend",
                ActiveComponentRole: ComponentRoleKind.Frontend,
                LauncherPid: 1000,
                LauncherCreationTimeUtcTicks: 100L,
                ShellPid: null,
                ShellCreationTimeUtcTicks: 0,
                SessionExited: false,
                DeclaredHints: Array.Empty<DeclaredServiceEndpointHint>(),
                ProcessSnapshot: procs,
                ListeningEndpoints: listeners,
                PreviousSnapshot: null,
                NowUtc: t0));

        Assert.Single(s1.Services);
        string key1 = s1.Services[0].ServiceKey;

        // C01 & C02: Poll 2 same process tree (grandchildA still listening) -> preserves exact ServiceKey
        SessionDevelopmentServiceSnapshot s2 = DevelopmentServiceStateMachine.Evaluate(
            new SessionProcessObservationInput(
                "sess-c", "pane-c", "ws-c", 1, "frontend", @"E:\Fake\frontend", ComponentRoleKind.Frontend,
                1000, 100L, null, 0, false, Array.Empty<DeclaredServiceEndpointHint>(),
                procs, listeners, s1, t0.AddSeconds(2)));

        Assert.Single(s2.Services);
        Assert.Equal(key1, s2.Services[0].ServiceKey);

        // C03: Poll 3 completely different process (unrelatedChildB) binds SAME port 5173 -> MUST NOT inherit key1
        SessionDevelopmentServiceSnapshot s3 = DevelopmentServiceStateMachine.Evaluate(
            new SessionProcessObservationInput(
                "sess-c", "pane-c", "ws-c", 1, "frontend", @"E:\Fake\frontend", ComponentRoleKind.Frontend,
                1000, 100L, null, 0, false, Array.Empty<DeclaredServiceEndpointHint>(),
                new[] { shellProc, unrelatedChildB },
                new[] { new ListeningTcpEndpointSnapshot(3001, "127.0.0.1", 5173, "IPv4", "Loopback") },
                s2, t0.AddSeconds(5)));

        ObservedDevelopmentService? newRunning = s3.Services.FirstOrDefault(s => s.LifecycleState == DevServiceLifecycleState.Running);
        Assert.NotNull(newRunning);
        Assert.NotEqual(key1, newRunning!.ServiceKey);

        // C04: PID reuse (same PID 2001, different creation ticks 999L) on SAME port 5173 -> MUST NOT inherit key1
        SessionDevelopmentServiceSnapshot s4 = DevelopmentServiceStateMachine.Evaluate(
            new SessionProcessObservationInput(
                "sess-c", "pane-c", "ws-c", 1, "frontend", @"E:\Fake\frontend", ComponentRoleKind.Frontend,
                1000, 100L, null, 0, false, Array.Empty<DeclaredServiceEndpointHint>(),
                new[] { shellProc, reusedPidA },
                new[] { new ListeningTcpEndpointSnapshot(2001, "127.0.0.1", 5173, "IPv4", "Loopback") },
                s2, t0.AddSeconds(6)));

        ObservedDevelopmentService? reusedRunning = s4.Services.FirstOrDefault(s => s.LifecycleState == DevServiceLifecycleState.Running);
        Assert.NotNull(reusedRunning);
        Assert.NotEqual(key1, reusedRunning!.ServiceKey);
    }

    [Fact]
    public void C06_To_C09_HttpEvidenceKind_Classification_DistinguishesTcpInferredDeclaredAndObserved()
    {
        // C06: Raw TCP listener with no hints -> TcpListenerObserved (NOT browser-openable)
        ObservedDevelopmentService redis = MakeService(
            displayName: "redis-server", processName: "redis-server", localPort: 6379,
            httpEvidence: HttpEvidenceKind.TcpListenerObserved, hints: Array.Empty<DeclaredServiceEndpointHint>());
        Assert.Equal(HttpEvidenceKind.TcpListenerObserved, DevelopmentServiceActionAuthority.ClassifyHttpEvidence(redis, redis.ObservedEndpoints[0]));

        // C07: Generic node/python with misleading "api" name and NO HTTP declaration -> NOT HttpDeclared / NOT openable
        ObservedDevelopmentService misleadingApi = MakeService(
            displayName: "api-socket", processName: "python", localPort: 9000,
            httpEvidence: HttpEvidenceKind.HttpInferred, hints: Array.Empty<DeclaredServiceEndpointHint>());
        HttpEvidenceKind kind = DevelopmentServiceActionAuthority.ClassifyHttpEvidence(misleadingApi, misleadingApi.ObservedEndpoints[0]);
        Assert.True(kind is HttpEvidenceKind.TcpListenerObserved or HttpEvidenceKind.HttpInferred);
        Assert.False(ServiceBrowserLaunchPolicy.HasPositiveHttpEvidence(misleadingApi, misleadingApi.ObservedEndpoints[0]));

        // C08: Matching HTTP manifest declaration -> HttpDeclared (openable)
        ObservedDevelopmentService vite = MakeService(localPort: 5173, httpEvidence: HttpEvidenceKind.HttpDeclared);
        Assert.Equal(HttpEvidenceKind.HttpDeclared, DevelopmentServiceActionAuthority.ClassifyHttpEvidence(vite, vite.ObservedEndpoints[0]));
        Assert.True(ServiceBrowserLaunchPolicy.HasPositiveHttpEvidence(vite, vite.ObservedEndpoints[0]));

        // C09: Observed HTTP response -> HttpResponseObserved (openable)
        ObservedDevelopmentService observedHttp = MakeService(localPort: 8000, httpEvidence: HttpEvidenceKind.HttpResponseObserved, hints: Array.Empty<DeclaredServiceEndpointHint>());
        Assert.Equal(HttpEvidenceKind.HttpResponseObserved, DevelopmentServiceActionAuthority.ClassifyHttpEvidence(observedHttp, observedHttp.ObservedEndpoints[0]));
        Assert.True(ServiceBrowserLaunchPolicy.HasPositiveHttpEvidence(observedHttp, observedHttp.ObservedEndpoints[0]));
    }

    [Fact]
    public void C10_WorkspaceSurfacePresenter_GroupsMultipleSessionsWithExplicitScopeAndCachedFlag()
    {
        ObservedDevelopmentService fe = MakeService(serviceKey: "svc-fe", displayName: "Vite Frontend", sessionId: "sess-1", localPort: 5173);
        ObservedDevelopmentService be = MakeService(serviceKey: "svc-be", displayName: "FastAPI Backend", processName: "python", sessionId: "sess-2", localPort: 8000);
        var s1 = MakeSnapshot(fe);
        var s2 = MakeSnapshot(be);

        DevelopmentServiceSurfaceModel model = DevelopmentServiceSurfacePresenter.BuildWorkspaceSurfaceModel(
            new (string, SessionDevelopmentServiceSnapshot?)[] { ("PS7 #1", s1), ("PS7 #2", s2) },
            workspaceLabel: "Workspace scope · 2 sessions",
            isCachedFallback: true);

        Assert.Contains("Workspace scope · 2 sessions", model.ObservationScopeLabel ?? string.Empty);
        Assert.True(model.IsCachedFallback);
        Assert.Equal(2, model.LiveServices.Count);
        Assert.Contains(model.LiveServices, r => r.ServiceKey == "svc-fe");
        Assert.Contains(model.LiveServices, r => r.ServiceKey == "svc-be");
    }

    [Fact]
    public void C11_ProductionUiWiring_UsesSharedAuthorityRealObserveSessionRealRevealAndRealPreview()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string wsFile = File.ReadAllText(Path.Combine(repoRoot, "src", "WorkCtlTerminal", "MainWindow.Workspaces.cs"));
        string svcPane = File.ReadAllText(Path.Combine(repoRoot, "src", "WorkCtlTerminal", "Surfaces", "DevelopmentServicesPaneControl.cs"));
        string prevPane = File.ReadAllText(Path.Combine(repoRoot, "src", "WorkCtlTerminal", "Surfaces", "VisualPreviewPaneControl.cs"));

        // Real live ObserveSession called in MainWindow.Workspaces.cs (not TryGetCached-only)
        Assert.Contains("_services.DevelopmentServiceObserver.ObserveSession(", wsFile);
        // Real Reveal navigates FilesExplorerControl
        Assert.Contains("_filesSurface.NavigateTo(componentRoot", wsFile);
        // Real Preview creates/focuses VisualPreview pane and wires shared authority + live revalidator
        Assert.Contains("WorkspacePaneType.VisualPreview", wsFile);
        Assert.Contains("revalidateEndpointAsync: RevalidateEndpointAsync", wsFile);
        Assert.Contains("actionAuthority: DevelopmentServiceActionAuthority.Shared", wsFile);
        // Lifecycle cleanup & stale preview invalidation
        Assert.Contains("servicesControl.DisposeLifecycle()", wsFile);
        Assert.Contains("InvalidateServiceEndpointPreview(", wsFile);
        // Both panes use IEndpointActionAuthority
        Assert.Contains("IEndpointActionAuthority", svcPane);
        Assert.Contains("IEndpointActionAuthority", prevPane);
    }
}
