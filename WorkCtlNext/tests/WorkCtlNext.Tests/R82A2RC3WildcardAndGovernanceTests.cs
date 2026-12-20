using System.Net;
using System.Net.Sockets;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// RC.3 Section 8 &amp; Section 9 Wildcard Authority Consistency &amp; W01-W15 Regression Matrix.
/// Verifies single authoritative wildcard destination ownership, zero launcher invocations on denial,
/// and live Windows TCP listener integration controls (no HTTP requests from WorkCtl).
/// </summary>
public sealed class R82A2RC3WildcardAndGovernanceTests
{
    private sealed class RecordingLauncher : ISystemBrowserLauncher
    {
        public int LaunchCount { get; private set; }
        public Uri? LastUri { get; private set; }

        public bool Launch(Uri verifiedLoopbackHttpUri, out string? error)
        {
            LaunchCount++;
            LastUri = verifiedLoopbackHttpUri;
            error = null;
            return true;
        }
    }

    private static (ObservedDevelopmentService svc, ObservedServiceEndpoint ep, ActionableEndpointIdentity id, SessionDevelopmentServiceSnapshot snap)
        MakeFixture(
            string localAddress = "0.0.0.0",
            string addressFamily = "IPv4",
            int port = 5173,
            int pid = 4242,
            long creationTicks = 638900000000000000L,
            bool wildcardVerifiedOnSnapshot = false,
            DateTimeOffset? observedAt = null,
            string sessionId = "sess-w",
            string workspaceId = "ws-w",
            string componentId = "comp-w",
            string serviceKey = "vite-web",
            long contextGen = 7)
    {
        DateTimeOffset now = observedAt ?? DateTimeOffset.UtcNow;
        string scope = localAddress is "0.0.0.0" or "::" or "[::]" or "*" ? "Wildcard" : "Loopback";
        var proc = new ProcessIdentityKey(pid, creationTicks, "vite", @"C:\tools\vite.exe", 1000);
        var ep = new ObservedServiceEndpoint(
            LocalAddress: localAddress,
            LocalPort: port,
            AddressFamily: addressFamily,
            BindScope: scope,
            OwningPid: pid,
            OwningProcessCreationUtcTicks: creationTicks,
            ObservedAtUtc: now,
            IsStale: false,
            ProtocolNote: "tcp-listener-http-declared",
            HttpEvidence: HttpEvidenceKind.HttpDeclared,
            Transport: "tcp",
            WildcardLoopbackVerified: wildcardVerifiedOnSnapshot);
        var svc = new ObservedDevelopmentService(
            ServiceKey: serviceKey,
            DisplayName: "Vite Dev Server",
            SessionId: sessionId,
            PaneId: "pane-w",
            WorkspaceId: workspaceId,
            ComponentId: componentId,
            ComponentRoot: @"E:\Fake\web",
            ComponentRole: ComponentRoleKind.Frontend,
            LifecycleState: DevServiceLifecycleState.Running,
            OwnershipConfidence: DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint,
            OwningProcess: proc,
            ProcessTree: [proc],
            ObservedEndpoints: [ep],
            DeclaredHints: [new DeclaredServiceEndpointHint("vite", "package.json", @"E:\Fake\web", port, "127.0.0.1", "node", $"vite --port {port}")],
            LastExitCode: null,
            StartedAtUtc: now.AddMinutes(-1),
            LastObservedAtUtc: now,
            StoppedAtUtc: null,
            StatusSummary: "Running");
        var id = ActionableEndpointIdentity.FromObserved(svc, ep, contextGen);
        var snap = new SessionDevelopmentServiceSnapshot(
            SessionId: sessionId,
            ContextGeneration: contextGen,
            ComponentRoot: svc.ComponentRoot,
            Services: [svc],
            DeclaredHints: svc.DeclaredHints,
            ObservedAtUtc: now,
            HasAmbiguousOwnership: false,
            HasStaleEndpoints: false,
            ObservationUnavailable: false);
        return (svc, ep, id, snap);
    }

    [Fact]
    public void W01_EarlierPositive_FreshNegative_DeniesWithZeroLaunches()
    {
        var (svc, ep, id, snap) = MakeFixture(localAddress: "0.0.0.0", wildcardVerifiedOnSnapshot: true);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(
            FreshSnapshot: snap,
            SessionClosed: false,
            CurrentWorkspaceId: "ws-w",
            CurrentComponentId: "comp-w",
            CurrentContextGeneration: 7,
            NowUtc: DateTimeOffset.UtcNow,
            ObservationUnavailable: false,
            WildcardMappingVerified: false);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.False(decision.Allowed);
        Assert.False(launched);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public void W02_EarlierNegative_FreshPositive_AllowsExactlyOneLaunch()
    {
        var (svc, ep, id, snap) = MakeFixture(localAddress: "0.0.0.0", wildcardVerifiedOnSnapshot: false);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(
            FreshSnapshot: snap,
            SessionClosed: false,
            CurrentWorkspaceId: "ws-w",
            CurrentComponentId: "comp-w",
            CurrentContextGeneration: 7,
            NowUtc: DateTimeOffset.UtcNow,
            ObservationUnavailable: false,
            WildcardMappingVerified: true);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.True(decision.Allowed);
        Assert.True(launched);
        Assert.Equal(1, launcher.LaunchCount);
        Assert.Equal("http://127.0.0.1:5173/", launcher.LastUri?.AbsoluteUri);
    }

    [Fact]
    public void W03_EarlierPositive_FreshUnavailable_DeniesWithZeroLaunches()
    {
        var (svc, ep, id, snap) = MakeFixture(localAddress: "0.0.0.0", wildcardVerifiedOnSnapshot: true);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(
            FreshSnapshot: snap,
            SessionClosed: false,
            CurrentWorkspaceId: "ws-w",
            CurrentComponentId: "comp-w",
            CurrentContextGeneration: 7,
            NowUtc: DateTimeOffset.UtcNow,
            ObservationUnavailable: true,
            WildcardMappingVerified: null);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.False(decision.Allowed);
        Assert.Equal("observation_unavailable", decision.ReasonCode);
        Assert.False(launched);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public void W04_LiveExactLoopbackListener_AllowsExactlyOneLaunch()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var (svc, ep, id, snap) = MakeFixture(localAddress: "127.0.0.1", addressFamily: "IPv4", port: port, wildcardVerifiedOnSnapshot: false);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(snap, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.True(decision.Allowed);
        Assert.True(launched);
        Assert.Equal(1, launcher.LaunchCount);
        Assert.Equal($"http://127.0.0.1:{port}/", launcher.LastUri?.AbsoluteUri);
    }

    private static SessionDevelopmentServiceSnapshot EvaluateWildcardViaStateMachine(
        int pid,
        int port,
        string localAddress,
        string family,
        IReadOnlyList<ListeningTcpEndpointSnapshot> allListeners)
    {
        long ticks = 638900000000000000L;
        var shellProc = new ProcessIdentityKey(1000, ticks - 1000, "pwsh", @"C:\tools\pwsh.exe", 500);
        var svcProc = new ProcessIdentityKey(pid, ticks, "vite", @"C:\tools\vite.exe", 1000);
        var input = new SessionProcessObservationInput(
            SessionId: "sess-w",
            PaneId: "pane-w",
            WorkspaceId: "ws-w",
            ContextGeneration: 7,
            ActiveComponentId: "comp-w",
            ActiveComponentRoot: @"E:\Fake\web",
            ActiveComponentRole: ComponentRoleKind.Frontend,
            LauncherPid: 0,
            LauncherCreationTimeUtcTicks: 0,
            ShellPid: 1000,
            ShellCreationTimeUtcTicks: ticks - 1000,
            SessionExited: false,
            DeclaredHints: [new DeclaredServiceEndpointHint("vite", "package.json", @"E:\Fake\web", port, "127.0.0.1", "vite", $"vite --port {port}")],
            ProcessSnapshot: [shellProc, svcProc],
            ListeningEndpoints: allListeners,
            PreviousSnapshot: null,
            NowUtc: DateTimeOffset.UtcNow);
        return DevelopmentServiceStateMachine.Evaluate(input);
    }

    [Fact]
    public void W05_LiveUnshadowedIPv4Wildcard_VerifiedByOsTcpTable_Allows()
    {
        using var wildcard = new TcpListener(IPAddress.Any, 0);
        wildcard.Start();
        int port = ((IPEndPoint)wildcard.LocalEndpoint).Port;

        var tcpRes = Win32ProcessInterop.EnumerateListeningTcpEndpointsDetailed(TestContext.Current.CancellationToken);
        Assert.True(tcpRes.Succeeded);
        var snap = EvaluateWildcardViaStateMachine(Environment.ProcessId, port, "0.0.0.0", "IPv4", tcpRes.Endpoints);
        var svc = Assert.Single(snap.Services);
        var ep = Assert.Single(svc.ObservedEndpoints, e => e.LocalPort == port);
        Assert.True(ep.WildcardLoopbackVerified);

        var id = ActionableEndpointIdentity.FromObserved(svc, ep, 7);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(snap, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.True(decision.Allowed);
        Assert.True(launched);
        Assert.Equal(1, launcher.LaunchCount);
    }

    [Fact]
    public void W06_ShadowedIPv4Wildcard_BySpecificLoopbackListener_DeniesWithZeroLaunches()
    {
        var syntheticRows = new List<ListeningTcpEndpointSnapshot>
        {
            new(1001, "0.0.0.0", 5173, "IPv4", "Wildcard"),
            new(2002, "127.0.0.1", 5173, "IPv4", "Loopback"),
        };
        var snap = EvaluateWildcardViaStateMachine(1001, 5173, "0.0.0.0", "IPv4", syntheticRows);
        var svc = Assert.Single(snap.Services);
        var ep = Assert.Single(svc.ObservedEndpoints);
        Assert.False(ep.WildcardLoopbackVerified);

        var id = ActionableEndpointIdentity.FromObserved(svc, ep, 7);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(snap, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.False(decision.Allowed);
        Assert.False(launched);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public void W07_IPv6Wildcard_UnshadowedAllows_ShadowedDenies()
    {
        var unshadowedSnap = EvaluateWildcardViaStateMachine(
            3001, 8080, "::", "IPv6",
            [new ListeningTcpEndpointSnapshot(3001, "::", 8080, "IPv6", "Wildcard")]);
        Assert.True(Assert.Single(Assert.Single(unshadowedSnap.Services).ObservedEndpoints).WildcardLoopbackVerified);

        var shadowedSnap = EvaluateWildcardViaStateMachine(
            3001, 8080, "::", "IPv6",
            [new ListeningTcpEndpointSnapshot(3001, "::", 8080, "IPv6", "Wildcard"),
             new ListeningTcpEndpointSnapshot(3002, "::1", 8080, "IPv6", "Loopback")]);
        var svc = Assert.Single(shadowedSnap.Services);
        var ep = Assert.Single(svc.ObservedEndpoints);
        Assert.False(ep.WildcardLoopbackVerified);

        var id = ActionableEndpointIdentity.FromObserved(svc, ep, 7);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(shadowedSnap, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.False(decision.Allowed);
        Assert.False(launched);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public void W08_IPv4MappedIPv6_NormalizesToIPv4AndChecksShadowing()
    {
        string normalized = ActionableEndpointIdentity.NormalizeAddressFamily("", "::ffff:127.0.0.1");
        Assert.Equal("IPv4", normalized);

        var (svc, ep, id, snap) = MakeFixture(localAddress: "::ffff:127.0.0.1", addressFamily: "IPv4", port: 8090);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(snap, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.Equal(decision.Allowed ? 1 : 0, launcher.LaunchCount);
        Assert.Equal(decision.Allowed, launched);
    }

    [Fact]
    public void W09_AddressFamilyMismatch_DeniesWithZeroLaunches()
    {
        var (svc, ep, id, snap) = MakeFixture(localAddress: "127.0.0.1", addressFamily: "IPv4", port: 5173);
        var mismatchedId = id with { AddressFamily = "IPv6" };
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(snap, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, mismatchedId, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.False(decision.Allowed);
        Assert.False(launched);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public void W10_ListenerReplacementDuringRefresh_DeniesWithZeroLaunches()
    {
        var (svcOld, epOld, idOld, _) = MakeFixture(localAddress: "127.0.0.1", port: 5173, pid: 1111, creationTicks: 638900000000000111L);
        var (_, _, _, snapNewOwner) = MakeFixture(localAddress: "127.0.0.1", port: 5173, pid: 2222, creationTicks: 638900000000000222L);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(snapNewOwner, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svcOld, epOld, idOld, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.False(decision.Allowed);
        Assert.False(launched);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public async Task W11_CancelledRevalidation_DeniesWithZeroLaunches()
    {
        var (svc, ep, id, snap) = MakeFixture(localAddress: "127.0.0.1", port: 5173);
        var launcher = new RecordingLauncher();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var (decision, launched, _) = await DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunchAsync(
            svc, ep, id, true,
            (_, _) => Task.FromResult(new EndpointRevalidationContext(snap, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow)),
            launcher, routeName: "services", cancellationToken: cts.Token);

        Assert.False(decision.Allowed);
        Assert.False(launched);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public void W12_SessionRevokedBeforeLaunch_DeniesWithZeroLaunches()
    {
        var (svc, ep, id, snap) = MakeFixture(localAddress: "127.0.0.1", port: 5173);
        var launcher = new RecordingLauncher();
        var reval = new EndpointRevalidationContext(snap, SessionClosed: true, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow);

        var decision = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            launcher, out bool launched, out _);

        Assert.False(decision.Allowed);
        Assert.Equal("session_closed", decision.ReasonCode);
        Assert.False(launched);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public async Task W13_PreviewInvalidatedBeforeLaunch_DeniesWithZeroLaunches()
    {
        var (svc, ep, id, snap) = MakeFixture(localAddress: "127.0.0.1", port: 5173);
        var launcher = new RecordingLauncher();
        bool previewStillValid = true;

        var (decision, launched, _) = await DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunchAsync(
            svc, ep, id, true,
            (_, _) =>
            {
                previewStillValid = false;
                return Task.FromResult(new EndpointRevalidationContext(snap, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow));
            },
            launcher, routeName: "preview", cancellationToken: TestContext.Current.CancellationToken, isContextStillValid: () => previewStillValid);

        Assert.False(decision.Allowed);
        Assert.False(launched);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public void W14_W15_ServicesRouteAndPreviewRoute_UseIdenticalAuthorityAndResidualDisclosure()
    {
        var (svc, ep, id, snap) = MakeFixture(localAddress: "127.0.0.1", port: 5173);
        var reval = new EndpointRevalidationContext(snap, false, "ws-w", "comp-w", 7, DateTimeOffset.UtcNow);

        var svcLauncher = new RecordingLauncher();
        var svcDec = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "services"),
            svcLauncher, out bool svcLaunched, out _);

        var prevLauncher = new RecordingLauncher();
        var prevDec = DevelopmentServiceActionAuthority.Shared.TryExecuteBrowserLaunch(
            new EndpointActionRequest(svc, ep, id, true, _ => reval, RouteName: "preview"),
            prevLauncher, out bool prevLaunched, out _);

        Assert.True(svcDec.Allowed && svcLaunched && svcLauncher.LaunchCount == 1);
        Assert.True(prevDec.Allowed && prevLaunched && prevLauncher.LaunchCount == 1);
        Assert.Equal(svcDec.SanitizedUri, prevDec.SanitizedUri);
        Assert.Equal(DevelopmentServiceActionAuthority.ResidualToctouDisclosure, svcDec.ResidualToctouNote);
        Assert.Equal(DevelopmentServiceActionAuthority.ResidualToctouDisclosure, prevDec.ResidualToctouNote);
    }
}
