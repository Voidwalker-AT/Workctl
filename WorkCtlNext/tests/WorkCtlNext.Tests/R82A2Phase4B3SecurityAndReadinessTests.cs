using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Phase 4B.3 Pre-Release Security &amp; Readiness Regression Suite (Sections 4-10):
/// P1 (Legacy Synthetic Endpoint Revalidation), P2 (Wildcard Endpoint Authority),
/// P3 (Pre-Launch Cancellation &amp; Context Revalidation), Section 8 (Full Authoritative Preview Invalidation),
/// Section 9 (Zero Sync PATH Scan on UI/Caller Thread), Section 10 (Prepared Snapshot Readiness Contract).
/// </summary>
public sealed class R82A2Phase4B3SecurityAndReadinessTests
{
    private sealed class RecordingLauncher : ISystemBrowserLauncher
    {
        public List<Uri> Launched { get; } = new();

        public bool Launch(Uri validatedLoopbackHttpUri, out string? error)
        {
            Launched.Add(validatedLoopbackHttpUri);
            error = null;
            return true;
        }
    }

    private sealed class NoOpProcessRunner : IProcessRunner
    {
        public Task<SubprocessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
            => Task.FromResult(new SubprocessResult(1, "", "disabled", 0, false, false, false));
    }

    private static ObservedDevelopmentService MakeService(
        string localAddr = "127.0.0.1",
        int localPort = 5173,
        bool wildcardLoopbackVerified = false,
        int pid = 4242,
        long createdTicks = 638900000000000000L,
        string transport = "tcp",
        string? addressFamily = null,
        DevServiceLifecycleState state = DevServiceLifecycleState.Running,
        DevServiceOwnershipConfidence ownership = DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint,
        bool isStale = false)
    {
        string fam = addressFamily ?? (localAddr.Contains(':') ? "IPv6" : "IPv4");
        string scope = localAddr is "0.0.0.0" or "::" ? "Wildcard" : "Loopback";
        var proc = new ProcessIdentityKey(pid, createdTicks, "node", @"C:\tools\node.exe", 1000);
        var ep = new ObservedServiceEndpoint(
            LocalAddress: localAddr,
            LocalPort: localPort,
            AddressFamily: fam,
            BindScope: scope,
            OwningPid: pid,
            OwningProcessCreationUtcTicks: createdTicks,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            IsStale: isStale,
            ProtocolNote: "tcp-listener-http-declared",
            HttpEvidence: HttpEvidenceKind.HttpDeclared,
            Transport: transport,
            WildcardLoopbackVerified: wildcardLoopbackVerified);

        return new ObservedDevelopmentService(
            ServiceKey: "svc-web",
            DisplayName: "Web Dev Server",
            SessionId: "sess-sec-01",
            PaneId: "pane-01",
            WorkspaceId: "ws-sec-01",
            ComponentId: "frontend",
            ComponentRoot: @"E:\Fake\frontend",
            ComponentRole: ComponentRoleKind.Frontend,
            LifecycleState: state,
            OwnershipConfidence: ownership,
            OwningProcess: proc,
            ProcessTree: [proc],
            ObservedEndpoints: [ep],
            DeclaredHints: [new DeclaredServiceEndpointHint("vite", "package.json", @"E:\Fake\frontend", localPort, "127.0.0.1", "node", $"vite --port {localPort}")],
            LastExitCode: null,
            StartedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-1),
            LastObservedAtUtc: DateTimeOffset.UtcNow,
            StoppedAtUtc: null,
            StatusSummary: "Running");
    }

    private static SessionDevelopmentServiceSnapshot WrapSnapshot(ObservedDevelopmentService svc, long gen = 1, bool unavailable = false)
    {
        return new SessionDevelopmentServiceSnapshot(
            SessionId: svc.SessionId,
            ContextGeneration: gen,
            ComponentRoot: svc.ComponentRoot,
            Services: unavailable ? [] : [svc],
            DeclaredHints: svc.DeclaredHints,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            HasAmbiguousOwnership: false,
            HasStaleEndpoints: svc.ObservedEndpoints.Any(e => e.IsStale),
            ObservationUnavailable: unavailable);
    }

    // =========================================================================
    // P1: Legacy Synthetic Endpoint Revalidation Fails Closed
    // =========================================================================

    [Fact]
    public void P1_LegacyBooleanRevalidatorWithoutAuthoritativeContext_FailsClosed_ZeroLaunches()
    {
        var launcher = new RecordingLauncher();
        ObservedDevelopmentService svc = MakeService();

        BrowserLaunchDecision dec = ServiceBrowserLaunchPolicy.TryLaunch(
            new BrowserLaunchRequest(
                Service: svc,
                Endpoint: svc.ObservedEndpoints[0],
                CandidateUrl: null,
                ExplicitUserGesture: true,
                PositiveHttpEvidence: true,
                RevalidateOwnership: _ => true,
                RevalidateContext: null),
            launcher,
            out bool launched,
            out _);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal("legacy_boolean_revalidator_unsupported", dec.ReasonCode);
        Assert.Empty(launcher.Launched);
        Assert.Equal(DevelopmentServiceActionAuthority.ResidualToctouDisclosure, dec.ResidualToctouNote);
    }

    // =========================================================================
    // P2: Wildcard Endpoint Authority (No Unconditional WildcardMappingVerified)
    // =========================================================================

    [Theory]
    [InlineData("0.0.0.0", "IPv4")]
    [InlineData("::", "IPv6")]
    public async Task P2_UnverifiedWildcardEndpoint_DeniedEvenIfCallerPassesWildcardTrue_ZeroLaunches(string wildcardAddr, string family)
    {
        var authority = new DevelopmentServiceActionAuthority();
        var launcher = new RecordingLauncher();
        ObservedDevelopmentService svc = MakeService(localAddr: wildcardAddr, localPort: 5173, wildcardLoopbackVerified: false, addressFamily: family);
        ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], contextGeneration: 1);

        (BrowserLaunchDecision dec, bool launched, _) = await authority.TryExecuteBrowserLaunchAsync(
            service: svc,
            endpoint: svc.ObservedEndpoints[0],
            expectedIdentity: id,
            explicitUserGesture: true,
            revalidateAsync: (_, _) => Task.FromResult(new EndpointRevalidationContext(
                FreshSnapshot: WrapSnapshot(svc),
                SessionClosed: false,
                CurrentWorkspaceId: svc.WorkspaceId,
                CurrentComponentId: svc.ComponentId,
                CurrentContextGeneration: 1,
                NowUtc: DateTimeOffset.UtcNow,
                WildcardMappingVerified: false)),
            launcher: launcher,
            wildcardMappingVerified: true, // Caller attempts to override — must be ignored!
            routeName: "p2_test",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal("wildcard_mapping_not_verified", dec.ReasonCode);
        Assert.Empty(launcher.Launched);
    }

    [Fact]
    public void P2_Observer_MarksWildcardUnverified_WhenOtherProcessShadowsLoopbackOnSamePort()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var shell = new ProcessIdentityKey(100, 1000L, "pwsh.exe", @"C:\pwsh.exe", 50);
        var child = new ProcessIdentityKey(200, 2000L, "node.exe", @"C:\node.exe", 100);
        var attacker = new ProcessIdentityKey(999, 9000L, "other.exe", @"C:\other.exe", 1);

        // Child listens on 0.0.0.0:5173, while unrelated PID 999 shadows 127.0.0.1:5173
        var shadowedInput = new SessionProcessObservationInput(
            SessionId: "sess-w1",
            PaneId: "pane-1",
            WorkspaceId: "ws-1",
            ContextGeneration: 1,
            ActiveComponentId: "frontend",
            ActiveComponentRoot: @"E:\Fake\frontend",
            ActiveComponentRole: ComponentRoleKind.Frontend,
            LauncherPid: 50,
            LauncherCreationTimeUtcTicks: 500L,
            ShellPid: 100,
            ShellCreationTimeUtcTicks: 1000L,
            SessionExited: false,
            DeclaredHints: [],
            ProcessSnapshot: [shell, child, attacker],
            ListeningEndpoints:
            [
                new ListeningTcpEndpointSnapshot(200, "0.0.0.0", 5173, "IPv4", "Wildcard"),
                new ListeningTcpEndpointSnapshot(999, "127.0.0.1", 5173, "IPv4", "Loopback")
            ],
            PreviousSnapshot: null,
            NowUtc: now);

        SessionDevelopmentServiceSnapshot shadowedSnap = DevelopmentServiceStateMachine.Evaluate(shadowedInput);
        ObservedServiceEndpoint shadowedEp = Assert.Single(Assert.Single(shadowedSnap.Services).ObservedEndpoints);
        Assert.False(shadowedEp.WildcardLoopbackVerified);

        // Without the shadowing process, 0.0.0.0:5173 IS verified as unshadowed on loopback
        var cleanInput = shadowedInput with
        {
            ListeningEndpoints = [new ListeningTcpEndpointSnapshot(200, "0.0.0.0", 5173, "IPv4", "Wildcard")]
        };
        SessionDevelopmentServiceSnapshot cleanSnap = DevelopmentServiceStateMachine.Evaluate(cleanInput);
        ObservedServiceEndpoint cleanEp = Assert.Single(Assert.Single(cleanSnap.Services).ObservedEndpoints);
        Assert.True(cleanEp.WildcardLoopbackVerified);
    }

    [Fact]
    public async Task P2_LiveLoopbackListener_Ipv4_AuthorizedAndLaunchesOnce()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using Process current = Process.GetCurrentProcess();
        long ticks = current.StartTime.ToUniversalTime().Ticks;
        ObservedDevelopmentService svc = MakeService(localAddr: "127.0.0.1", localPort: port, pid: current.Id, createdTicks: ticks);
        ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], contextGeneration: 1);

        var authority = new DevelopmentServiceActionAuthority();
        var launcher = new RecordingLauncher();
        (BrowserLaunchDecision dec, bool launched, _) = await authority.TryExecuteBrowserLaunchAsync(
            service: svc,
            endpoint: svc.ObservedEndpoints[0],
            expectedIdentity: id,
            explicitUserGesture: true,
            revalidateAsync: (_, _) => Task.FromResult(new EndpointRevalidationContext(
                FreshSnapshot: WrapSnapshot(svc),
                SessionClosed: false,
                CurrentWorkspaceId: svc.WorkspaceId,
                CurrentComponentId: svc.ComponentId,
                CurrentContextGeneration: 1,
                NowUtc: DateTimeOffset.UtcNow)),
            launcher: launcher,
            routeName: "p2_live_ipv4",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(dec.Allowed);
        Assert.True(launched);
        Assert.Single(launcher.Launched);
        Assert.Equal($"http://127.0.0.1:{port}/", launcher.Launched[0].AbsoluteUri);
    }

    // =========================================================================
    // P3: Cancellation & Context Revalidation Immediately Before Launch
    // =========================================================================

    [Fact]
    public async Task P3_CancellationAfterRevalidationBeforeLaunch_BlocksExecution_ZeroLaunches()
    {
        var authority = new DevelopmentServiceActionAuthority();
        var launcher = new RecordingLauncher();
        ObservedDevelopmentService svc = MakeService();
        ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], contextGeneration: 1);
        using var cts = new CancellationTokenSource();

        (BrowserLaunchDecision dec, bool launched, _) = await authority.TryExecuteBrowserLaunchAsync(
            service: svc,
            endpoint: svc.ObservedEndpoints[0],
            expectedIdentity: id,
            explicitUserGesture: true,
            revalidateAsync: (_, _) =>
            {
                // Cancel token as revalidation returns (simulates pane close / click spam race)
                cts.Cancel();
                return Task.FromResult(new EndpointRevalidationContext(
                    FreshSnapshot: WrapSnapshot(svc),
                    SessionClosed: false,
                    CurrentWorkspaceId: svc.WorkspaceId,
                    CurrentComponentId: svc.ComponentId,
                    CurrentContextGeneration: 1,
                    NowUtc: DateTimeOffset.UtcNow));
            },
            launcher: launcher,
            routeName: "p3_cancel_race",
            cancellationToken: cts.Token);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Empty(launcher.Launched);
        Assert.Equal(DevelopmentServiceActionAuthority.ResidualToctouDisclosure, dec.ResidualToctouNote);
    }

    [Fact]
    public async Task P3_ContextInvalidatedImmediatelyBeforeLaunch_BlocksExecution_ZeroLaunches()
    {
        var authority = new DevelopmentServiceActionAuthority();
        var launcher = new RecordingLauncher();
        ObservedDevelopmentService svc = MakeService();
        ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], contextGeneration: 1);
        int checkCount = 0;

        // Valid before & after revalidation, flips false right before final pre-launch check
        bool IsContextValid() => ++checkCount < 3;

        (BrowserLaunchDecision dec, bool launched, _) = await authority.TryExecuteBrowserLaunchAsync(
            service: svc,
            endpoint: svc.ObservedEndpoints[0],
            expectedIdentity: id,
            explicitUserGesture: true,
            revalidateAsync: (_, _) => Task.FromResult(new EndpointRevalidationContext(
                FreshSnapshot: WrapSnapshot(svc),
                SessionClosed: false,
                CurrentWorkspaceId: svc.WorkspaceId,
                CurrentComponentId: svc.ComponentId,
                CurrentContextGeneration: 1,
                NowUtc: DateTimeOffset.UtcNow)),
            launcher: launcher,
            routeName: "p3_context_flip",
            cancellationToken: TestContext.Current.CancellationToken,
            isContextStillValid: IsContextValid);

        Assert.False(dec.Allowed);
        Assert.False(launched);
        Assert.Equal("launch_cancelled_before_execution", dec.ReasonCode);
        Assert.Empty(launcher.Launched);
    }

    // =========================================================================
    // Section 8: Full Authoritative Endpoint Identity Invalidation
    // =========================================================================

    [Fact]
    public void Sec8_IsEndpointIdentityStillActive_VerifiesFullAuthoritativeIdentity()
    {
        ObservedDevelopmentService svc = MakeService(localAddr: "127.0.0.1", localPort: 5173);
        ActionableEndpointIdentity id = ActionableEndpointIdentity.FromObserved(svc, svc.ObservedEndpoints[0], contextGeneration: 5);

        // Exact match -> true
        Assert.True(DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(id, [WrapSnapshot(svc, gen: 5)], "ws-sec-01", 5));

        // Responding lifecycle -> true
        ObservedDevelopmentService responding = svc with { LifecycleState = DevServiceLifecycleState.Responding };
        Assert.True(DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(id, [WrapSnapshot(responding, gen: 5)], "ws-sec-01", 5));

        // Starting lifecycle -> false (previously wrongly accepted!)
        ObservedDevelopmentService starting = svc with { LifecycleState = DevServiceLifecycleState.Starting };
        Assert.False(DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(id, [WrapSnapshot(starting, gen: 5)], "ws-sec-01", 5));

        // Non-verified ownership -> false
        ObservedDevelopmentService ambig = svc with { OwnershipConfidence = DevServiceOwnershipConfidence.Ambiguous };
        Assert.False(DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(id, [WrapSnapshot(ambig, gen: 5)], "ws-sec-01", 5));

        // LocalAddress changed (127.0.0.1 -> 0.0.0.0) on same port/PID -> false
        ObservedDevelopmentService addrChanged = MakeService(localAddr: "0.0.0.0", localPort: 5173);
        Assert.False(DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(id, [WrapSnapshot(addrChanged, gen: 5)], "ws-sec-01", 5));

        // Stale endpoint -> false
        ObservedDevelopmentService stale = MakeService(isStale: true);
        Assert.False(DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(id, [WrapSnapshot(stale, gen: 5)], "ws-sec-01", 5));

        // Context generation changed -> false
        Assert.False(DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(id, [WrapSnapshot(svc, gen: 5)], "ws-sec-01", 6));

        // ObservationUnavailable -> false
        Assert.False(DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(id, [WrapSnapshot(svc, gen: 5, unavailable: true)], "ws-sec-01", 5));

        // ServiceKey changed -> false
        ObservedDevelopmentService keyChanged = svc with { ServiceKey = "svc-other" };
        Assert.False(DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(id, [WrapSnapshot(keyChanged, gen: 5)], "ws-sec-01", 5));
    }

    // =========================================================================
    // Section 9: Zero Sync PATH Scan on Caller/UI Thread
    // =========================================================================

    [Fact]
    public async Task Sec9_UpdateSessionEffectivePath_DoesNotBlockCallerThread_AndPublishesAsync()
    {
        var discovery = new ProviderKnowledgeDiscoveryService(new NoOpProcessRunner());
        var registry = new SessionIntelligenceRegistry();
        registry.AttachDefaultDiscovery(discovery);

        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_sec9_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            registry.RegisterSession("win-1", "ws-1", "pane-1", "sess-sec9", CompletionShellKind.PowerShell7, tempDir);

            string effectivePath = Environment.GetEnvironmentVariable("PATH") ?? tempDir;
            var sw = Stopwatch.StartNew();
            bool updated = registry.UpdateSessionEffectivePath("sess-sec9", effectivePath);
            sw.Stop();

            Assert.True(updated);
            // Must return immediately without synchronously scanning PATH directories
            Assert.True(sw.ElapsedMilliseconds < 25, $"UpdateSessionEffectivePath took {sw.ElapsedMilliseconds} ms (expected < 25 ms non-blocking)");

            // Background refresh should publish at least ProviderReady shortly off-thread
            (PreparedCompletionSnapshot? snap, IntelligenceSnapshotStatus status) =
                await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
                    "sess-sec9",
                    discovery,
                    TimeSpan.FromSeconds(3),
                    TestContext.Current.CancellationToken,
                    minimumStage: PreparedSnapshotReadinessStage.ProviderReady);

            Assert.Equal(IntelligenceSnapshotStatus.Ready, status);
            Assert.NotNull(snap);
            Assert.True(snap!.ReadinessStage >= PreparedSnapshotReadinessStage.ProviderReady);
        }
        finally
        {
            registry.UnregisterSession("sess-sec9");
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // Section 10: Readiness Contract (ProviderReady Never Satisfies WorkspaceEnriched)
    // =========================================================================

    [Fact]
    public async Task Sec10_TryAwaitOrRefreshPreparedSnapshot_NeverReportsReadyForWorkspaceEnriched_WhenOnlyProviderReadyExists()
    {
        var discovery = new ProviderKnowledgeDiscoveryService(new NoOpProcessRunner());
        var registry = new SessionIntelligenceRegistry();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_sec10_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            registry.RegisterSession("win-1", "ws-1", "pane-1", "sess-sec10", CompletionShellKind.PowerShell7, tempDir);
            registry.UpdateSessionEffectivePath("sess-sec10", string.Empty);

            // Wait briefly for initial background refresh? No, block the single-flight worker BEFORE publishing ProviderReady
            // and inject a ProviderReady-only snapshot via RefreshPreparedSnapshotAsync? Better: use the real
            // RefreshPreparedSnapshotCoreAsync / TryGetPreparedSnapshot contract via SingleFlightWorkerHookForTests.
            // First let a ProviderReady snapshot be published on a fresh generation while blocking Stage 2/3!
            registry.SingleFlightWorkerHookForTests = async (_, _, ct) =>
            {
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            };
            registry.UpdateSessionEffectivePath("sess-sec10", tempDir);

            // Publish ONLY Stage 1 (ProviderReady) while Stage 2/3 (WorkspaceEnriched) is blocked on gate
            Assert.True(registry.TryPublishProviderReadySnapshotForTests("sess-sec10", discovery));

            // 1. ProviderReady request succeeds immediately
            (PreparedCompletionSnapshot? provSnap, IntelligenceSnapshotStatus provStatus) =
                await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
                    "sess-sec10",
                    discovery,
                    TimeSpan.FromMilliseconds(20),
                    TestContext.Current.CancellationToken,
                    minimumStage: PreparedSnapshotReadinessStage.ProviderReady);
            Assert.Equal(IntelligenceSnapshotStatus.Ready, provStatus);
            Assert.NotNull(provSnap);
            Assert.Equal(PreparedSnapshotReadinessStage.ProviderReady, provSnap!.ReadinessStage);

            // 2. WorkspaceEnriched (manifest-dependent) request MUST NOT report Ready while only ProviderReady exists!
            (PreparedCompletionSnapshot? wsSnap0, IntelligenceSnapshotStatus wsStatus0) =
                await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
                    "sess-sec10",
                    discovery,
                    TimeSpan.FromMilliseconds(25),
                    TestContext.Current.CancellationToken,
                    minimumStage: PreparedSnapshotReadinessStage.WorkspaceEnriched);
            Assert.Equal(IntelligenceSnapshotStatus.Initializing, wsStatus0);
            Assert.Null(wsSnap0);

            // Now release the gate so WorkspaceEnriched completes cleanly
            gate.TrySetResult();
            (PreparedCompletionSnapshot? wsSnap1, IntelligenceSnapshotStatus wsStatus1) =
                await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
                    "sess-sec10",
                    discovery,
                    TimeSpan.FromSeconds(3),
                    TestContext.Current.CancellationToken,
                    minimumStage: PreparedSnapshotReadinessStage.WorkspaceEnriched);
            Assert.Equal(IntelligenceSnapshotStatus.Ready, wsStatus1);
            Assert.NotNull(wsSnap1);
            Assert.True(wsSnap1!.ReadinessStage >= PreparedSnapshotReadinessStage.WorkspaceEnriched);
        }
        finally
        {
            gate.TrySetResult();
            registry.SingleFlightWorkerHookForTests = null;
            registry.UnregisterSession("sess-sec10");
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
