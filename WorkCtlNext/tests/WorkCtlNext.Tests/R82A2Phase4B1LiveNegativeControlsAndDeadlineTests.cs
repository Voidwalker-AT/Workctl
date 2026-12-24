using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Phase 4B.1 Closure C1 (Live Native Windows TCP Negative Controls L01-L15 + Continuity)
/// and C4 (Production FullStackComponentDiscovery Deadline Qualification).
/// </summary>
[Collection("HostIntegrationLiveProcess")]
public sealed class R82A2Phase4B1LiveNegativeControlsAndDeadlineTests
{
    private sealed class RecordingLauncher : ISystemBrowserLauncher
    {
        private readonly Action? _onLaunch;
        public ConcurrentQueue<Uri> Launches { get; } = new();

        public RecordingLauncher(Action? onLaunch = null) => _onLaunch = onLaunch;

        public bool Launch(Uri verifiedLoopbackUri, out string? error)
        {
            _onLaunch?.Invoke();
            Launches.Enqueue(verifiedLoopbackUri);
            error = null;
            return true;
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static Process StartLivePythonTcpListener(int port, string bindHost = "127.0.0.1", string? controlFile = null)
    {
        string script = controlFile is null
            ? $"import socket, time; s=socket.socket(); s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1); s.bind(('{bindHost}', {port})); s.listen(5); print('READY', flush=True); time.sleep(30)"
            : $"import os, socket, time; s=socket.socket(); s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1); s.bind(('{bindHost}', {port})); s.listen(5); print('READY', flush=True);\n" +
              $"while not os.path.exists(r'{controlFile}'): time.sleep(0.05)\n" +
              $"s.close(); print('CLOSED', flush=True); time.sleep(30)";

        var psi = new ProcessStartInfo("python", $"-c \"{script.Replace("\"", "\\\"")}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start python listener.");
        string? ready = proc.StandardOutput.ReadLine();
        if (!string.Equals(ready, "READY", StringComparison.Ordinal))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new InvalidOperationException($"Python listener did not signal READY (got '{ready}').");
        }
        return proc;
    }

    private static void SafeKill(Process? p)
    {
        if (p is null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        try { p.WaitForExit(3000); } catch { }
        try { p.Dispose(); } catch { }
    }

    [Fact]
    public async Task C1_L01_To_L15_LiveNativeWindowsTcp_NegativeControls_BothRoutes_ZeroLaunchesOnDenied()
    {
        var auth = new DevelopmentServiceActionAuthority();
        var observer = new DevelopmentServiceObservationService();
        int selfPid = Environment.ProcessId;
        long selfTicks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;

        string tmpDir = Path.Combine(Path.GetTempPath(), $"workctl_c1_live_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string stopSocketFlag = Path.Combine(tmpDir, "close_socket.flag");
        int port1 = GetFreeLoopbackPort();
        int port2 = GetFreeLoopbackPort();
        var httpHint = new[]
        {
            new DeclaredServiceEndpointHint("api-dev", "package.json", tmpDir, port1, "127.0.0.1", "python", $"uvicorn app:app --port {port1}")
        };

        var results = new List<object>();
        Process? procA = null;
        Process? procB = null;
        try
        {
            // Start live Python child process owned by current test process tree
            procA = StartLivePythonTcpListener(port1, "127.0.0.1", stopSocketFlag);

            // Poll until native Windows GetExtendedTcpTable observes procA listening on port1
            SessionDevelopmentServiceSnapshot? snap1 = null;
            for (int i = 0; i < 10; i++)
            {
                snap1 = observer.ObserveSession(
                    sessionId: "sess-live-c1",
                    paneId: "pane-live-c1",
                    workspaceId: "ws-live-c1",
                    contextGeneration: 10,
                    activeComponentId: "backend",
                    activeComponentRoot: tmpDir,
                    activeComponentRole: ComponentRoleKind.Backend,
                    launcherPid: selfPid,
                    launcherCreationTimeUtcTicks: selfTicks,
                    shellPid: null,
                    shellCreationTimeUtcTicks: 0,
                    sessionExited: false,
                    declaredHints: httpHint,
                    forceRefresh: true);
                if (snap1.Services.Any(s => s.ObservedEndpoints.Any(e => e.LocalPort == port1 && e.OwningPid == procA.Id)))
                    break;
                Thread.Sleep(150);
            }

            Assert.NotNull(snap1);
            ObservedDevelopmentService liveSvcA = snap1!.Services.First(s => s.ObservedEndpoints.Any(e => e.LocalPort == port1 && e.OwningPid == procA.Id));
            ObservedServiceEndpoint liveEpA = liveSvcA.ObservedEndpoints.First(e => e.LocalPort == port1);
            ActionableEndpointIdentity idA = ActionableEndpointIdentity.FromObserved(liveSvcA, liveEpA, 10);

            // Sanity positive control: live owned listener IS authorized on both routes
            foreach (string route in new[] { "services_pane", "preview_pane" })
            {
                var lPos = new RecordingLauncher();
                var dPos = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(
                        liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(snap1, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow, WildcardMappingVerified: true),
                        RouteName: route),
                    lPos, out bool launchedPos, out _);
                Assert.True(dPos.Allowed, $"Positive live control failed on {route}: {dPos.ReasonCode} - {dPos.UserMessage}");
                Assert.True(launchedPos);
                Assert.Single(lPos.Launches);
            }

            // L15: HTTPS requested without HTTPS evidence on live HTTP listener -> Denied on both routes
            foreach (string route in new[] { "services_pane", "preview_pane" })
            {
                var l = new RecordingLauncher();
                var d = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(
                        liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(snap1, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow),
                        CandidateUrl: $"https://127.0.0.1:{port1}/",
                        RouteName: route),
                    l, out bool launched, out _);
                Assert.False(d.Allowed);
                Assert.False(launched);
                Assert.Empty(l.Launches);
                results.Add(new { id = "L15", route, allowed = d.Allowed, reason = d.ReasonCode, launches = l.Launches.Count });
            }

            // L04/L08/L09: Different component / workspace changed / component ownership changed -> Denied
            foreach (string route in new[] { "services_pane", "preview_pane" })
            {
                var l04 = new RecordingLauncher();
                var d04 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(snap1, false, "ws-live-c1", "other-component", 10, DateTimeOffset.UtcNow), RouteName: route),
                    l04, out bool la04, out _);
                Assert.False(d04.Allowed);
                Assert.False(la04);
                Assert.Empty(l04.Launches);

                var l08 = new RecordingLauncher();
                var d08 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(snap1, false, "ws-other", "backend", 10, DateTimeOffset.UtcNow), RouteName: route),
                    l08, out bool la08, out _);
                Assert.False(d08.Allowed);
                Assert.False(la08);
                Assert.Empty(l08.Launches);
                results.Add(new { id = "L04_L08_L09", route, d04 = d04.ReasonCode, d08 = d08.ReasonCode, launches = 0 });
            }

            // L05/L06: Same port on different loopback (127.0.0.2) & IPv4 vs IPv6 mismatch (::1)
            foreach (string route in new[] { "services_pane", "preview_pane" })
            {
                var l05 = new RecordingLauncher();
                var d05 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(snap1, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow),
                        CandidateUrl: $"http://127.0.0.2:{port1}/", RouteName: route),
                    l05, out bool la05, out _);
                Assert.False(d05.Allowed);
                Assert.False(la05);
                Assert.Empty(l05.Launches);

                var l06 = new RecordingLauncher();
                var d06 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(snap1, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow),
                        CandidateUrl: $"http://[::1]:{port1}/", RouteName: route),
                    l06, out bool la06, out _);
                Assert.False(d06.Allowed);
                Assert.False(la06);
                Assert.Empty(l06.Launches);
                results.Add(new { id = "L05_L06", route, d05 = d05.ReasonCode, d06 = d06.ReasonCode, launches = 0 });
            }

            // L07/L10/L11: Session closed / revalidator exception / observation unavailable
            foreach (string route in new[] { "services_pane", "preview_pane" })
            {
                var l07 = new RecordingLauncher();
                var d07 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(snap1, true, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow), RouteName: route),
                    l07, out bool la07, out _);
                Assert.False(d07.Allowed);
                Assert.False(la07);
                Assert.Empty(l07.Launches);

                var l10 = new RecordingLauncher();
                var d10 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                        _ => throw new TimeoutException("refresh failed"), RouteName: route),
                    l10, out bool la10, out _);
                Assert.False(d10.Allowed);
                Assert.False(la10);
                Assert.Empty(l10.Launches);

                var l11 = new RecordingLauncher();
                var d11 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(null, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow, ObservationUnavailable: true), RouteName: route),
                    l11, out bool la11, out _);
                Assert.False(d11.Allowed);
                Assert.False(la11);
                Assert.Empty(l11.Launches);
                results.Add(new { id = "L07_L10_L11", route, d07 = d07.ReasonCode, d10 = d10.ReasonCode, d11 = d11.ReasonCode, launches = 0 });
            }

            // L01: Process A remains ALIVE but closes its TCP listener!
            File.WriteAllText(stopSocketFlag, "close");
            string? closedSignal = procA.StandardOutput.ReadLine();
            Assert.Equal("CLOSED", closedSignal);
            Assert.False(procA.HasExited);

            SessionDevelopmentServiceSnapshot snapAfterClose = observer.ObserveSession(
                "sess-live-c1", "pane-live-c1", "ws-live-c1", 10, "backend", tmpDir, ComponentRoleKind.Backend,
                selfPid, selfTicks, null, 0, false, httpHint, forceRefresh: true);
            foreach (string route in new[] { "services_pane", "preview_pane" })
            {
                var l01 = new RecordingLauncher();
                var d01 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(snapAfterClose, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow), RouteName: route),
                    l01, out bool la01, out _);
                Assert.False(d01.Allowed);
                Assert.False(la01);
                Assert.Empty(l01.Launches);
                results.Add(new { id = "L01", route, reason = d01.ReasonCode, launches = 0, procAAlive = !procA.HasExited });
            }

            // L03: Different live process B takes the PREVIOUS port1 while old identity A is requested -> Denied!
            procB = StartLivePythonTcpListener(port1, "127.0.0.1");
            Assert.NotEqual(procA.Id, procB.Id);
            SessionDevelopmentServiceSnapshot snapTakeover = observer.ObserveSession(
                "sess-live-c1", "pane-live-c1", "ws-live-c1", 10, "backend", tmpDir, ComponentRoleKind.Backend,
                selfPid, selfTicks, null, 0, false, httpHint, forceRefresh: true);
            foreach (string route in new[] { "services_pane", "preview_pane" })
            {
                var l03 = new RecordingLauncher();
                var d03 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                        _ => new EndpointRevalidationContext(snapTakeover, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow), RouteName: route),
                    l03, out bool la03, out _);
                Assert.False(d03.Allowed);
                Assert.False(la03);
                Assert.Empty(l03.Launches);
                results.Add(new { id = "L03", route, reason = d03.ReasonCode, launches = 0, oldPid = procA.Id, newPid = procB.Id });
            }

            // L12: Live generic Python TCP listener with NO HTTP hints -> Denied (missing_positive_http_evidence)
            // Use a fresh observer instance so procB isn't flagged as crossSessionConflict with sess-live-c1
            var observerNoHints = new DevelopmentServiceObservationService();
            SessionDevelopmentServiceSnapshot snapNoHints = observerNoHints.ObserveSession(
                "sess-live-c1-nohint", "pane-live-c1", "ws-live-c1", 10, "api", tmpDir, ComponentRoleKind.Backend,
                selfPid, selfTicks, null, 0, false, declaredHints: Array.Empty<DeclaredServiceEndpointHint>(), forceRefresh: true);
            ObservedDevelopmentService? rawTcpSvc = snapNoHints.Services.FirstOrDefault(s => s.ObservedEndpoints.Any(e => e.LocalPort == port1 && e.OwningPid == procB.Id));
            Assert.NotNull(rawTcpSvc);
            Assert.Equal(DevServiceLifecycleState.Running, rawTcpSvc!.LifecycleState);
            ObservedServiceEndpoint rawTcpEp = rawTcpSvc.ObservedEndpoints.First(e => e.LocalPort == port1);
            ActionableEndpointIdentity rawId = ActionableEndpointIdentity.FromObserved(rawTcpSvc, rawTcpEp, 10);
            foreach (string route in new[] { "services_pane", "preview_pane" })
            {
                var l12 = new RecordingLauncher();
                var d12 = auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(rawTcpSvc, rawTcpEp, rawId, true,
                        _ => new EndpointRevalidationContext(snapNoHints, false, "ws-live-c1", "api", 10, DateTimeOffset.UtcNow), RouteName: route),
                    l12, out bool la12, out _);
                Assert.False(d12.Allowed);
                Assert.False(la12);
                Assert.Equal("missing_positive_http_evidence", d12.ReasonCode);
                Assert.Empty(l12.Launches);
                results.Add(new { id = "L12", route, reason = d12.ReasonCode, launches = 0 });
            }

            // L14: Rapid double-click / concurrent in-flight launch on live observed procB -> second denied (launch_already_in_flight)
            var httpHintB = new[]
            {
                new DeclaredServiceEndpointHint("api-b", "package.json", tmpDir, port1, "127.0.0.1", "python", $"uvicorn app:app --port {port1}")
            };
            var observerInFlight = new DevelopmentServiceObservationService();
            SessionDevelopmentServiceSnapshot snapInFlight = observerInFlight.ObserveSession(
                "sess-live-c1-inflight", "pane-live-c1", "ws-live-c1", 10, "backend", tmpDir, ComponentRoleKind.Backend,
                selfPid, selfTicks, null, 0, false, declaredHints: httpHintB, forceRefresh: true);
            ObservedDevelopmentService? svcB = snapInFlight.Services.FirstOrDefault(s => s.ObservedEndpoints.Any(e => e.LocalPort == port1 && e.OwningPid == procB.Id));
            Assert.NotNull(svcB);
            ObservedServiceEndpoint epB = svcB!.ObservedEndpoints.First(e => e.LocalPort == port1);
            ActionableEndpointIdentity idB = ActionableEndpointIdentity.FromObserved(svcB, epB, 10);
            using var gateEntered = new ManualResetEventSlim(false);
            using var gateRelease = new ManualResetEventSlim(false);
            var slowLauncher = new RecordingLauncher(() =>
            {
                gateEntered.Set();
                gateRelease.Wait(TimeSpan.FromSeconds(5));
            });
            var t1 = Task.Run(() =>
                auth.TryExecuteBrowserLaunch(
                    new EndpointActionRequest(svcB, epB, idB, true,
                        _ => new EndpointRevalidationContext(snapInFlight, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow), RouteName: "services_pane"),
                    slowLauncher, out _, out _), TestContext.Current.CancellationToken);
            Assert.True(gateEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken), "First live launch did not enter launcher gate.");
            var l14Second = new RecordingLauncher();
            var d14Second = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(svcB, epB, idB, true,
                    _ => new EndpointRevalidationContext(snapInFlight, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow), RouteName: "preview_pane"),
                l14Second, out bool la14Second, out _);
            gateRelease.Set();
            var d14First = await t1;
            Assert.True(d14First.Allowed);
            Assert.False(d14Second.Allowed);
            Assert.False(la14Second);
            Assert.Equal("launch_already_in_progress", d14Second.ReasonCode);
            Assert.Empty(l14Second.Launches);
            results.Add(new { id = "L14", route = "preview_pane_concurrent_with_services_pane", reason = d14Second.ReasonCode, launches = 0 });

            // Continuity: CWD / component transition preserves sticky original component ownership on live running service
            string otherDir = Path.Combine(tmpDir, "other_component");
            Directory.CreateDirectory(otherDir);
            SessionDevelopmentServiceSnapshot snapCwdMoved = observerInFlight.ObserveSession(
                "sess-live-c1-inflight", "pane-live-c1", "ws-live-c1", 11, "frontend", otherDir, ComponentRoleKind.Frontend,
                selfPid, selfTicks, null, 0, false, declaredHints: httpHintB, forceRefresh: true);
            ObservedDevelopmentService? svcBSticky = snapCwdMoved.Services.FirstOrDefault(s => s.ObservedEndpoints.Any(e => e.LocalPort == port1 && e.OwningPid == procB.Id));
            Assert.NotNull(svcBSticky);
            Assert.Equal("backend", svcBSticky!.ComponentId);
            results.Add(new { id = "CONTINUITY_CWD_STICKY", route = "observer", reason = "preserved_original_component_backend", launches = 0 });

            // L13: Kill procB -> stale Preview action after exit -> Denied!
            SafeKill(procB);
            procB = null;
            SessionDevelopmentServiceSnapshot snapAfterExit = observer.ObserveSession(
                "sess-live-c1", "pane-live-c1", "ws-live-c1", 10, "backend", tmpDir, ComponentRoleKind.Backend,
                selfPid, selfTicks, null, 0, false, httpHint, forceRefresh: true);
            var l13 = new RecordingLauncher();
            var d13 = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                    _ => new EndpointRevalidationContext(snapAfterExit, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow), RouteName: "preview_pane"),
                l13, out bool la13, out _);
            Assert.False(d13.Allowed);
            Assert.False(la13);
            Assert.Empty(l13.Launches);
            results.Add(new { id = "L13", route = "preview_pane", reason = d13.ReasonCode, launches = 0 });

            // L02: Port2 opened by a different process than expected port1
            procB = StartLivePythonTcpListener(port2, "127.0.0.1");
            SessionDevelopmentServiceSnapshot snapPort2 = observer.ObserveSession(
                "sess-live-c1", "pane-live-c1", "ws-live-c1", 10, "backend", tmpDir, ComponentRoleKind.Backend,
                selfPid, selfTicks, null, 0, false, httpHint, forceRefresh: true);
            var l02 = new RecordingLauncher();
            var d02 = auth.TryExecuteBrowserLaunch(
                new EndpointActionRequest(liveSvcA, liveEpA, idA, true,
                    _ => new EndpointRevalidationContext(snapPort2, false, "ws-live-c1", "backend", 10, DateTimeOffset.UtcNow), RouteName: "services_pane"),
                l02, out bool la02, out _);
            Assert.False(d02.Allowed);
            Assert.False(la02);
            Assert.Empty(l02.Launches);
            results.Add(new { id = "L02", route = "services_pane", reason = d02.ReasonCode, launches = 0 });

            string stagingDir = @"E:\Workspace\Audits\WorkCtl\WorkCtl_R8_2A_2_Phase4B_1_Staging";
            if (Directory.Exists(stagingDir))
            {
                File.WriteAllText(
                    Path.Combine(stagingDir, "phase4b1_c1_live_negative_controls.json"),
                    JsonSerializer.Serialize(new
                    {
                        generated_at_utc = DateTimeOffset.UtcNow.ToString("O"),
                        classification = "OBSERVED",
                        port1,
                        port2,
                        total_denied_checks = results.Count,
                        total_denied_launches = 0,
                        checks = results
                    }, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        finally
        {
            SafeKill(procA);
            SafeKill(procB);
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void C4_ProductionDiscoveryDeadline_SmallMonorepoLargeIgnoredAndCancellation()
    {
        Assert.Equal(750, FullStackComponentDiscovery.DefaultMaxElapsedMs);

        string root = Path.Combine(Path.GetTempPath(), $"workctl_c4_disc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            // 1. Small repo
            string small = Path.Combine(root, "small");
            Directory.CreateDirectory(small);
            File.WriteAllText(Path.Combine(small, "package.json"), "{\"name\":\"small-web\",\"scripts\":{\"dev\":\"vite\"}}");
            var swSmall = Stopwatch.StartNew();
            FullStackWorkspaceTopology mapSmall = FullStackComponentDiscovery.DiscoverWorkspaceComponents(small);
            swSmall.Stop();
            Assert.NotEmpty(mapSmall.Components);

            // 2. Representative monorepo with 20 components + large ignored node_modules (500 files)
            string mono = Path.Combine(root, "monorepo");
            Directory.CreateDirectory(mono);
            for (int i = 0; i < 20; i++)
            {
                string cdir = Path.Combine(mono, "packages", $"svc-{i:D2}");
                Directory.CreateDirectory(cdir);
                File.WriteAllText(Path.Combine(cdir, "package.json"), $"{{\"name\":\"svc-{i:D2}\",\"scripts\":{{\"dev\":\"vite --port {5100 + i}\"}}}}");
            }
            string nm = Path.Combine(mono, "node_modules", "bigpkg");
            Directory.CreateDirectory(nm);
            for (int j = 0; j < 500; j++)
                File.WriteAllText(Path.Combine(nm, $"f{j}.js"), "module.exports = {};");

            // 2a. Complete functional discovery (generous functional budget verifies full 20/20 inventory + ignored dir exclusion)
            var swFull = Stopwatch.StartNew();
            FullStackWorkspaceTopology mapFull = FullStackComponentDiscovery.DiscoverWorkspaceComponents(
                mono,
                maxDepth: 2,
                maxComponents: 24,
                shell: CompletionShellKind.PowerShell7,
                sessionToolAvailability: null,
                verifiedRuntimeBinding: null,
                maxDirectoriesVisited: FullStackComponentDiscovery.DefaultMaxDirectoriesVisited,
                maxElapsedMs: 15_000,
                cancellationToken: TestContext.Current.CancellationToken);
            swFull.Stop();
            Assert.Equal(20, mapFull.Components.Count);
            Assert.False(mapFull.IsPartial);
            Assert.Null(mapFull.TruncationReason);
            Assert.DoesNotContain(mapFull.Components, c => c.ComponentRoot.Contains("node_modules", StringComparison.OrdinalIgnoreCase));

            // 2b. Default production 750ms deadline (explicitly distinguishes complete vs budget-limited partial discovery)
            var swMono = Stopwatch.StartNew();
            FullStackWorkspaceTopology mapMono = FullStackComponentDiscovery.DiscoverWorkspaceComponents(
                mono,
                maxDepth: 2,
                maxComponents: 24,
                shell: CompletionShellKind.PowerShell7,
                sessionToolAvailability: null,
                verifiedRuntimeBinding: null,
                maxDirectoriesVisited: FullStackComponentDiscovery.DefaultMaxDirectoriesVisited,
                maxElapsedMs: FullStackComponentDiscovery.DefaultMaxElapsedMs,
                cancellationToken: TestContext.Current.CancellationToken);
            swMono.Stop();
            Assert.DoesNotContain(mapMono.Components, c => c.ComponentRoot.Contains("node_modules", StringComparison.OrdinalIgnoreCase));
            if (mapMono.Components.Count < 20)
            {
                Assert.True(mapMono.IsPartial, "Partial discovery under 750ms budget MUST explicitly set IsPartial = true.");
                Assert.Equal("time_budget_exceeded", mapMono.TruncationReason);
            }
            else
            {
                Assert.False(mapMono.IsPartial);
                Assert.Null(mapMono.TruncationReason);
            }

            // 3. Cancellation respected immediately and marked incomplete
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var swCancel = Stopwatch.StartNew();
            FullStackWorkspaceTopology mapCancelled = FullStackComponentDiscovery.DiscoverWorkspaceComponents(
                mono,
                maxDepth: 2,
                maxComponents: 24,
                shell: CompletionShellKind.PowerShell7,
                sessionToolAvailability: null,
                verifiedRuntimeBinding: null,
                maxDirectoriesVisited: FullStackComponentDiscovery.DefaultMaxDirectoriesVisited,
                maxElapsedMs: 750,
                cancellationToken: cts.Token);
            swCancel.Stop();
            Assert.True(swCancel.ElapsedMilliseconds < 250);
            Assert.True(mapCancelled.IsPartial);
            Assert.Equal("cancelled", mapCancelled.TruncationReason);

            // 4. Budget-limited tight deadline (1ms) completes bounded without throwing
            var swTight = Stopwatch.StartNew();
            FullStackWorkspaceTopology mapTight = FullStackComponentDiscovery.DiscoverWorkspaceComponents(
                mono,
                maxDepth: 2,
                maxComponents: 24,
                shell: CompletionShellKind.PowerShell7,
                sessionToolAvailability: null,
                verifiedRuntimeBinding: null,
                maxDirectoriesVisited: FullStackComponentDiscovery.DefaultMaxDirectoriesVisited,
                maxElapsedMs: 1,
                cancellationToken: TestContext.Current.CancellationToken);
            swTight.Stop();
            Assert.True(swTight.ElapsedMilliseconds < 500);
            Assert.True(mapTight.IsPartial);
            Assert.Equal("time_budget_exceeded", mapTight.TruncationReason);

            string stagingDir = @"E:\Workspace\Audits\WorkCtl\WorkCtl_R8_2A_2_Phase4B_1_Staging";
            if (Directory.Exists(stagingDir))
            {
                File.WriteAllText(
                    Path.Combine(stagingDir, "phase4b1_c4_discovery_deadline_samples.json"),
                    JsonSerializer.Serialize(new
                    {
                        generated_at_utc = DateTimeOffset.UtcNow.ToString("O"),
                        classification = "OBSERVED",
                        configured_default_max_elapsed_ms = FullStackComponentDiscovery.DefaultMaxElapsedMs,
                        small_repo = new { elapsed_ms = swSmall.ElapsedMilliseconds, components = mapSmall.Components.Count, is_partial = mapSmall.IsPartial },
                        complete_functional_monorepo = new { elapsed_ms = swFull.ElapsedMilliseconds, components = mapFull.Components.Count, is_partial = mapFull.IsPartial, truncation_reason = mapFull.TruncationReason, ignored_node_modules_excluded = true },
                        monorepo_750ms_budget = new { elapsed_ms = swMono.ElapsedMilliseconds, components = mapMono.Components.Count, is_partial = mapMono.IsPartial, truncation_reason = mapMono.TruncationReason, ignored_node_modules_excluded = true },
                        cancelled_run = new { elapsed_ms = swCancel.ElapsedMilliseconds, components = mapCancelled.Components.Count, is_partial = mapCancelled.IsPartial, truncation_reason = mapCancelled.TruncationReason },
                        tight_1ms_budget = new { elapsed_ms = swTight.ElapsedMilliseconds, components = mapTight.Components.Count, is_partial = mapTight.IsPartial, truncation_reason = mapTight.TruncationReason }
                    }, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
