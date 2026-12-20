using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Phase 4A Stages A4-A5: Unit Matrix, 1,000-Seed Deterministic State-Machine Property Tests,
/// and Real Windows Process + Native GetExtendedTcpTable Integration Tests.
/// </summary>
public sealed class R82A2Phase4AServiceObservationTests : IDisposable
{
    private readonly string _tempRoot;

    public R82A2Phase4AServiceObservationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_p4a_svc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    // =========================================================================
    // Unit Tests: Declared Endpoint Scanning (Zero-Execution, Secret-Safe)
    // =========================================================================

    [Fact]
    public void U01_DeclaredEndpointScanner_ReadsAllSupportedManifests_SkipsEnvSecrets_AndNeverClaimsLive()
    {
        string comp = Path.Combine(_tempRoot, "fullstack_app");
        Directory.CreateDirectory(Path.Combine(comp, "Properties"));
        Directory.CreateDirectory(Path.Combine(comp, "src", "main", "resources"));

        File.WriteAllText(Path.Combine(comp, ".env"), "PORT=9999\nAPI_SECRET=super_secret_token_12345\n");
        File.WriteAllText(Path.Combine(comp, "package.json"), """
        {
          "name": "web",
          "scripts": {
            "dev": "vite --host 127.0.0.1 --port 5173",
            "start": "node server.js --port 4000 --token=ghp_secret1234567890"
          }
        }
        """);
        File.WriteAllText(Path.Combine(comp, "vite.config.ts"), "export default { server: { port: 5174 } };");
        File.WriteAllText(Path.Combine(comp, "pyproject.toml"), """
        [project]
        name = "api"
        [tool.scripts]
        dev = "uvicorn app.main:app --host 127.0.0.1 --port 8000"
        """);
        File.WriteAllText(Path.Combine(comp, "Properties", "launchSettings.json"), """
        {
          "profiles": {
            "http": { "applicationUrl": "http://localhost:5210" }
          }
        }
        """);
        File.WriteAllText(Path.Combine(comp, "src", "main", "resources", "application.properties"), "server.port=8081\n");
        File.WriteAllText(Path.Combine(comp, "compose.yaml"), "services:\n  api:\n    ports:\n      - \"127.0.0.1:8085:8080\"\n");

        IReadOnlyList<DeclaredServiceEndpointHint> hints = DeclaredDevEndpointScanner.ScanComponentDirectory(comp);

        Assert.NotEmpty(hints);
        Assert.All(hints, h =>
        {
            Assert.Equal(DevServiceEndpointOrigin.DeclaredStatic, h.Origin);
            Assert.False(h.IsLiveEndpointVerified);
            Assert.NotEqual(".env", h.SourceFile);
            if (h.CommandHint is not null)
                Assert.DoesNotContain("ghp_secret1234567890", h.CommandHint, StringComparison.Ordinal);
        });

        Assert.DoesNotContain(hints, h => h.DeclaredPort == 9999); // .env MUST NOT be read
        Assert.Contains(hints, h => h.SourceFile == "package.json" && h.DeclaredPort == 5173);
        Assert.Contains(hints, h => h.SourceFile == "vite.config.ts" && h.DeclaredPort == 5174);
        Assert.Contains(hints, h => h.SourceFile == "pyproject.toml" && h.DeclaredPort == 8000);
        Assert.Contains(hints, h => h.SourceFile.EndsWith("launchSettings.json", StringComparison.OrdinalIgnoreCase) && h.DeclaredPort == 5210);
        Assert.Contains(hints, h => h.SourceFile.EndsWith("application.properties", StringComparison.OrdinalIgnoreCase) && h.DeclaredPort == 8081);
        Assert.Contains(hints, h => h.SourceFile == "compose.yaml" && h.DeclaredPort == 8085);
    }

    // =========================================================================
    // Unit Tests: BindScope, Wrapper Trees, Hot Reload, PID Reuse, Detached, Ambiguous, Sticky Component
    // =========================================================================

    [Fact]
    public void U02_BindScopeClassification_DistinguishesLoopbackWildcardAndLan()
    {
        Assert.Equal("Loopback", Win32ProcessInterop.ClassifyBindScope(IPAddress.Loopback));
        Assert.Equal("Loopback", Win32ProcessInterop.ClassifyBindScope(IPAddress.IPv6Loopback));
        Assert.Equal("Wildcard", Win32ProcessInterop.ClassifyBindScope(IPAddress.Any));
        Assert.Equal("Wildcard", Win32ProcessInterop.ClassifyBindScope(IPAddress.IPv6Any));
        Assert.Equal("Lan", Win32ProcessInterop.ClassifyBindScope(IPAddress.Parse("192.168.1.42")));
    }

    [Fact]
    public void U03_StateMachine_TracksWrappersGrandchildren_StickyComponent_HotReload_PidReuse_AndDetached()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        // Step 1: Shell (1000) -> cmd.exe (2000) -> node.exe (2001) starting (no listener yet)
        var procs1 = new List<ProcessIdentityKey>
        {
            new(1000, 100, "pwsh.exe", @"C:\pwsh.exe", 500),
            new(2000, 200, "cmd.exe", @"C:\Windows\System32\cmd.exe", 1000),
            new(2001, 201, "node.exe", @"C:\Program Files\nodejs\node.exe", 2000)
        };

        var s1 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "sess-a", "pane-1", "ws-1", 1, "frontend", @"E:\mono\frontend", ComponentRoleKind.Frontend,
            1000, 100, 1000, 100, false, [], procs1, [], null, t0));

        Assert.Single(s1.Services);
        Assert.Equal(DevServiceLifecycleState.Starting, s1.Services[0].LifecycleState);
        Assert.Equal(DevServiceOwnershipConfidence.SessionProcessOwned, s1.Services[0].OwnershipConfidence);
        Assert.Equal(2001, s1.Services[0].OwningProcess!.Pid);
        Assert.Equal(@"E:\mono\frontend", s1.Services[0].ComponentRoot);

        // Step 2: node.exe (2001) binds 127.0.0.1:5173 -> Running (NEVER Responding!)
        var eps2 = new List<ListeningTcpEndpointSnapshot>
        {
            new(2001, "127.0.0.1", 5173, "IPv4", "Loopback")
        };
        var s2 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "sess-a", "pane-1", "ws-1", 2, "backend", @"E:\mono\backend", ComponentRoleKind.Backend, // CWD changed to backend!
            1000, 100, 1000, 100, false, [], procs1, eps2, s1, t0.AddSeconds(2)));

        Assert.Single(s2.Services);
        Assert.Equal(DevServiceLifecycleState.Running, s2.Services[0].LifecycleState);
        Assert.NotEqual(DevServiceLifecycleState.Responding, s2.Services[0].LifecycleState);
        Assert.Equal(DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint, s2.Services[0].OwnershipConfidence);
        // Sticky component ownership: CWD changed to backend, but running service MUST stay frontend!
        Assert.Equal(@"E:\mono\frontend", s2.Services[0].ComponentRoot);
        Assert.Equal("tcp-listener-unverified-protocol", s2.Services[0].ObservedEndpoints[0].ProtocolNote);

        // Step 3: Hot reload replaces worker 2001 with 2002 on port 5173 under same wrapper 2000
        var procs3 = new List<ProcessIdentityKey>
        {
            new(1000, 100, "pwsh.exe", @"C:\pwsh.exe", 500),
            new(2000, 200, "cmd.exe", @"C:\Windows\System32\cmd.exe", 1000),
            new(2002, 202, "node.exe", @"C:\Program Files\nodejs\node.exe", 2000)
        };
        var eps3 = new List<ListeningTcpEndpointSnapshot>
        {
            new(2002, "127.0.0.1", 5173, "IPv4", "Loopback")
        };
        var s3 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "sess-a", "pane-1", "ws-1", 2, "backend", @"E:\mono\backend", ComponentRoleKind.Backend,
            1000, 100, 1000, 100, false, [], procs3, eps3, s2, t0.AddSeconds(4)));

        Assert.Single(s3.Services);
        Assert.Equal(DevServiceLifecycleState.Running, s3.Services[0].LifecycleState);
        Assert.Equal(2002, s3.Services[0].OwningProcess!.Pid);
        Assert.Equal(s2.Services[0].ServiceKey, s3.Services[0].ServiceKey);

        // Step 4: Worker 2002 exits, and OS reuses PID 2002 for an unrelated process with DIFFERENT creation ticks (9999)
        var procs4 = new List<ProcessIdentityKey>
        {
            new(1000, 100, "pwsh.exe", @"C:\pwsh.exe", 500),
            new(2002, 9999, "notepad.exe", @"C:\Windows\notepad.exe", 400) // external parent + different creation ticks!
        };
        var s4 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "sess-a", "pane-1", "ws-1", 2, "backend", @"E:\mono\backend", ComponentRoleKind.Backend,
            1000, 100, 1000, 100, false, [], procs4, [], s3, t0.AddSeconds(6)));

        Assert.Single(s4.Services);
        Assert.Equal(DevServiceLifecycleState.Stopped, s4.Services[0].LifecycleState);
        Assert.True(s4.HasStaleEndpoints);
        Assert.All(s4.Services[0].ObservedEndpoints, e => Assert.True(e.IsStale));
        Assert.Contains("reused", s4.Services[0].StatusSummary, StringComparison.OrdinalIgnoreCase);

        // Step 5: Detached process detection (same PID + SAME creation ticks alive outside session tree)
        var procsDetached = new List<ProcessIdentityKey>
        {
            new(1000, 100, "pwsh.exe", @"C:\pwsh.exe", 500),
            new(2002, 202, "node.exe", @"C:\Program Files\nodejs\node.exe", 1) // reparented outside session
        };
        var sDetached = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "sess-a", "pane-1", "ws-1", 2, "frontend", @"E:\mono\frontend", ComponentRoleKind.Frontend,
            1000, 100, 1000, 100, false, [], procsDetached, eps3, s3, t0.AddSeconds(6)));

        Assert.Single(sDetached.Services);
        Assert.Equal(DevServiceOwnershipConfidence.Detached, sDetached.Services[0].OwnershipConfidence);
        Assert.Equal(DevServiceLifecycleState.Unknown, sDetached.Services[0].LifecycleState);
        Assert.True(sDetached.HasAmbiguousOwnership);
    }

    [Fact]
    public void U04_CoalescingObserver_AndProductionCallsiteWiring_RespectBoundsAndIsolation()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var fakeProcs = new List<ProcessIdentityKey>
        {
            new(1000, 100, "pwsh.exe", @"C:\pwsh.exe", 500),
            new(2001, 201, "python.exe", @"C:\python.exe", 1000)
        };
        var fakeEps = new List<ListeningTcpEndpointSnapshot>
        {
            new(2001, "127.0.0.1", 8000, "IPv4", "Loopback")
        };

        var observer = new DevelopmentServiceObservationService(
            coalesceWindow: TimeSpan.FromMilliseconds(500),
            captureProcesses: () => fakeProcs,
            captureListeners: () => fakeEps);

        var first = observer.ObserveSession("s-wire", "p1", "ws1", 1, "api", _tempRoot, ComponentRoleKind.Api, 1000, 100, 1000, 100, false, [], nowOverride: t0);
        var second = observer.ObserveSession("s-wire", "p1", "ws1", 1, "api", _tempRoot, ComponentRoleKind.Api, 1000, 100, 1000, 100, false, [], nowOverride: t0.AddMilliseconds(100));

        Assert.False(first.FromCoalescedCache);
        Assert.True(second.FromCoalescedCache);
        Assert.Equal(1, observer.OsRefreshCount);

        // Production callsite wiring: SessionIntelligenceRegistry + SharedIntelligenceService
        var registry = new SessionIntelligenceRegistry();
        registry.RegisterSession("w1", "ws1", "p1", "s-wire", CompletionShellKind.PowerShell7, _tempRoot);
        Assert.True(registry.UpdateSessionDevelopmentServices("s-wire", first));

        var env = registry.GetMultiRuntimeContextEnvelope("s-wire", allowSynchronousScan: false);
        Assert.NotNull(env);
        Assert.NotNull(env!.DevelopmentServices);
        Assert.Single(env.DevelopmentServices!.Services);

        var shared = new SharedIntelligenceService(new StructuredCompletionService());
        var lines = shared.BuildDevelopmentServiceDiagnosticsSummary(env.DevelopmentServices);
        Assert.Single(lines);
        Assert.Contains("127.0.0.1:8000", lines[0], StringComparison.Ordinal);
        Assert.Contains("protocol unverified", lines[0], StringComparison.Ordinal);
    }

    // =========================================================================
    // 1,000-Seed Deterministic State-Machine Property Tests
    // =========================================================================

    [Fact]
    public void P01_ThousandSeedDeterministicStateMachinePropertyTests_EnforceAllInvariants()
    {
        var baseTime = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        string[] componentRoots = [@"E:\mono\frontend", @"E:\mono\backend", @"E:\mono\worker", @"E:\mono\shared", @"E:\mono\infra"];

        for (int seed = 0; seed < 1000; seed++)
        {
            var seqA = RunSeedScenario(seed, baseTime, componentRoots);
            if (seed < 20)
            {
                // Verify exact deterministic replay
                var seqB = RunSeedScenario(seed, baseTime, componentRoots);
                Assert.Equal(seqA.Count, seqB.Count);
                for (int i = 0; i < seqA.Count; i++)
                {
                    Assert.Equal(seqA[i].Services.Count, seqB[i].Services.Count);
                    for (int j = 0; j < seqA[i].Services.Count; j++)
                        Assert.Equal(seqA[i].Services[j].LifecycleState, seqB[i].Services[j].LifecycleState);
                }
            }
        }
    }

    private static List<SessionDevelopmentServiceSnapshot> RunSeedScenario(int seed, DateTimeOffset baseTime, string[] componentRoots)
    {
        var rng = new Random(seed);
        var snapshots = new List<SessionDevelopmentServiceSnapshot>(25);
        var trackedInitialComponent = new Dictionary<(int Pid, long Created), string>();
        SessionDevelopmentServiceSnapshot? prev = null;

        int nextPid = 2000;
        long nextCreated = 10000;
        var activeWorkers = new List<(int Pid, long Created, int Port, bool Detached)>();
        bool sessionExited = false;

        for (int step = 0; step < 25; step++)
        {
            DateTimeOffset now = baseTime.AddSeconds(step * 2);
            string activeCompRoot = componentRoots[rng.Next(componentRoots.Length)];
            int action = rng.Next(7);

            if (!sessionExited)
            {
                if (action == 0 && activeWorkers.Count < 4)
                {
                    activeWorkers.Add((nextPid++, nextCreated++, 0, false));
                }
                else if (action == 1 && activeWorkers.Count > 0)
                {
                    int idx = rng.Next(activeWorkers.Count);
                    var w = activeWorkers[idx];
                    activeWorkers[idx] = (w.Pid, w.Created, 3000 + rng.Next(100), w.Detached);
                }
                else if (action == 2 && activeWorkers.Count > 0)
                {
                    // Exit worker
                    activeWorkers.RemoveAt(rng.Next(activeWorkers.Count));
                }
                else if (action == 3 && activeWorkers.Count > 0)
                {
                    // Detach worker
                    int idx = rng.Next(activeWorkers.Count);
                    var w = activeWorkers[idx];
                    activeWorkers[idx] = (w.Pid, w.Created, w.Port, true);
                }
                else if (action == 4 && activeWorkers.Count > 0)
                {
                    // Hot reload: replace PID on same port
                    int idx = rng.Next(activeWorkers.Count);
                    var w = activeWorkers[idx];
                    activeWorkers[idx] = (nextPid++, nextCreated++, w.Port, false);
                }
                else if (action == 5 && step > 20)
                {
                    sessionExited = true;
                }
            }

            var procs = new List<ProcessIdentityKey>
            {
                new(1000, 100, "pwsh.exe", @"C:\pwsh.exe", 500)
            };
            var eps = new List<ListeningTcpEndpointSnapshot>();
            var otherOwned = new HashSet<(int Pid, long Created)>();

            foreach (var w in activeWorkers)
            {
                procs.Add(new ProcessIdentityKey(w.Pid, w.Created, "node.exe", @"C:\node.exe", w.Detached ? 1 : 1000));
                if (w.Port > 0)
                    eps.Add(new ListeningTcpEndpointSnapshot(w.Pid, "127.0.0.1", w.Port, "IPv4", "Loopback"));
                if (rng.Next(20) == 0)
                    otherOwned.Add((w.Pid, w.Created));
            }

            var snap = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
                $"seed-{seed}", "p1", "ws1", step + 1, Path.GetFileName(activeCompRoot), activeCompRoot, ComponentRoleKind.Backend,
                1000, 100, 1000, 100, sessionExited, [], procs, eps, prev, now, OtherSessionOwnedProcesses: otherOwned));

            // Assert universal Phase 4A invariants on every step of every seed
            Assert.True(snap.Services.Count <= DevelopmentServiceStateMachine.MaxServicesPerSession);
            foreach (var svc in snap.Services)
            {
                Assert.NotEqual(DevServiceLifecycleState.Responding, svc.LifecycleState);
                Assert.True(svc.ObservedEndpoints.Count <= DevelopmentServiceStateMachine.MaxEndpointsPerService);

                if (svc.LifecycleState is DevServiceLifecycleState.Stopped or DevServiceLifecycleState.Failed)
                    Assert.All(svc.ObservedEndpoints, e => Assert.True(e.IsStale));

                if (svc.OwnershipConfidence == DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint)
                {
                    Assert.Equal(DevServiceLifecycleState.Running, svc.LifecycleState);
                    Assert.NotEmpty(svc.ObservedEndpoints);
                }

                if (svc.OwningProcess is { CreationTimeUtcTicks: > 0 } op &&
                    svc.LifecycleState is DevServiceLifecycleState.Starting or DevServiceLifecycleState.Running &&
                    !string.IsNullOrWhiteSpace(svc.ComponentRoot))
                {
                    var key = (op.Pid, op.CreationTimeUtcTicks);
                    if (trackedInitialComponent.TryGetValue(key, out string? origRoot))
                        Assert.Equal(origRoot, svc.ComponentRoot);
                    else
                        trackedInitialComponent[key] = svc.ComponentRoot;
                }
            }

            snapshots.Add(snap);
            prev = snap;
        }

        return snapshots;
    }

    // =========================================================================
    // Real Windows Process + Native GetExtendedTcpTable Integration Tests
    // =========================================================================

    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public async Task I01_RealWindowsPythonListener_ObservedViaNativeGetExtendedTcpTable_ThenCleanlyTransitionsToStopped()
    {
        if (!OperatingSystem.IsWindows())
            return;

        CancellationToken ct = TestContext.Current.CancellationToken;
        int freePort = ReserveEphemeralPort();
        string scriptPath = Path.Combine(_tempRoot, "tcp_listener.py");
        File.WriteAllText(scriptPath, $$"""
        import socket, time, sys
        s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        s.bind(("127.0.0.1", {{freePort}}))
        s.listen(5)
        print("LISTENING", flush=True)
        time.sleep(30)
        """);

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "python",
                Arguments = $"\"{scriptPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        Assert.True(proc.Start(), "Failed to start real Python listener fixture.");
        try
        {
            string? readyLine = await proc.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("LISTENING", readyLine?.Trim());

            int currentPid = Environment.ProcessId;
            Win32ProcessInterop.TryQueryProcessMetadata(currentPid, false, out long currentCreated, out _, out _, out _);

            var observer = new DevelopmentServiceObservationService(coalesceWindow: TimeSpan.Zero);
            SessionDevelopmentServiceSnapshot? observedRunning = null;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                var snap = observer.ObserveSession(
                    "integ-py", "pane-py", "ws-integ", 1, "backend", _tempRoot, ComponentRoleKind.Backend,
                    currentPid, currentCreated, currentPid, currentCreated, false, [], forceRefresh: true);
                if (snap.Services.Any(s => s.OwningProcess?.Pid == proc.Id && s.ObservedEndpoints.Any(e => e.LocalPort == freePort)))
                {
                    observedRunning = snap;
                    break;
                }
                await Task.Delay(100, ct);
            }

            Assert.NotNull(observedRunning);
            var svc = observedRunning!.Services.First(s => s.OwningProcess?.Pid == proc.Id);
            Assert.Equal(DevServiceLifecycleState.Running, svc.LifecycleState);
            Assert.Equal(DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint, svc.OwnershipConfidence);
            Assert.Contains(svc.ObservedEndpoints, e => e.LocalPort == freePort && e.LocalAddress == "127.0.0.1" && e.BindScope == "Loopback");

            // Terminate child fixture and verify Stopped + Stale endpoint transition via live OS tables
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

            var afterExit = observer.ObserveSession(
                "integ-py", "pane-py", "ws-integ", 1, "backend", _tempRoot, ComponentRoleKind.Backend,
                currentPid, currentCreated, currentPid, currentCreated, false, [], forceRefresh: true);

            var stoppedSvc = afterExit.Services.First(s => s.ServiceKey == svc.ServiceKey);
            Assert.Equal(DevServiceLifecycleState.Stopped, stoppedSvc.LifecycleState);
            Assert.True(afterExit.HasStaleEndpoints);
            Assert.All(stoppedSvc.ObservedEndpoints, e => Assert.True(e.IsStale));
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    [Fact]
    public async Task I02_RealWindowsNodeIpv6Listener_ObservedViaNativeGetExtendedTcpTable()
    {
        if (!OperatingSystem.IsWindows())
            return;

        CancellationToken ct = TestContext.Current.CancellationToken;
        int freePort = ReserveEphemeralPort(AddressFamily.InterNetworkV6);
        string scriptPath = Path.Combine(_tempRoot, "node_listener.js");
        File.WriteAllText(scriptPath, $$"""
        const net = require('net');
        const srv = net.createServer();
        srv.listen({ host: '::1', port: {{freePort}} }, () => {
          console.log('LISTENING_V6');
        });
        setTimeout(() => process.exit(0), 30000);
        """);

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "node",
                Arguments = $"\"{scriptPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        Assert.True(proc.Start(), "Failed to start real Node.js IPv6 listener fixture.");
        try
        {
            string? readyLine = await proc.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("LISTENING_V6", readyLine?.Trim());

            int currentPid = Environment.ProcessId;
            Win32ProcessInterop.TryQueryProcessMetadata(currentPid, false, out long currentCreated, out _, out _, out _);

            var observer = new DevelopmentServiceObservationService(coalesceWindow: TimeSpan.Zero);
            SessionDevelopmentServiceSnapshot? observedRunning = null;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                var snap = observer.ObserveSession(
                    "integ-node", "pane-node", "ws-integ", 1, "frontend", _tempRoot, ComponentRoleKind.Frontend,
                    currentPid, currentCreated, currentPid, currentCreated, false, [], forceRefresh: true);
                if (snap.Services.Any(s => s.OwningProcess?.Pid == proc.Id && s.ObservedEndpoints.Any(e => e.LocalPort == freePort)))
                {
                    observedRunning = snap;
                    break;
                }
                await Task.Delay(100, ct);
            }

            Assert.NotNull(observedRunning);
            var svc = observedRunning!.Services.First(s => s.OwningProcess?.Pid == proc.Id);
            Assert.Equal(DevServiceLifecycleState.Running, svc.LifecycleState);
            Assert.Contains(svc.ObservedEndpoints, e => e.LocalPort == freePort && e.AddressFamily == "IPv6" && e.BindScope == "Loopback");
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static int ReserveEphemeralPort(AddressFamily family = AddressFamily.InterNetwork)
    {
        IPAddress addr = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        using var listener = new TcpListener(addr, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
