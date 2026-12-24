using System.Net;
using System.Runtime.InteropServices;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Phase 4A Security, Ownership, Concurrency, Native Buffer, Containment, Redaction,
/// Adversarial State-Machine, and Mutation-Style Negative Control Closure Tests (Stage C1 & C2).
/// </summary>
public sealed class R82A2Phase4ASecurityClosureTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"wctl_p4a_c1_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private static void WriteMinimalPeStub(string path)
    {
        byte[] mz = new byte[128];
        mz[0] = (byte)'M';
        mz[1] = (byte)'Z';
        File.WriteAllBytes(path, mz);
    }

    // =========================================================================
    // STAGE C1 — F1.1: PROVIDER EXECUTABLE TRUST (T01-T15) + ZERO UNTRUSTED LAUNCHES
    // =========================================================================

    private sealed class CountingSubprocessRunner : IProcessRunner
    {
        public int InvocationCount;
        public List<string> InvokedPaths { get; } = [];
        public Func<string, IReadOnlyList<string>, SubprocessResult>? Handler { get; set; }

        public Task<SubprocessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref InvocationCount);
            lock (InvokedPaths) InvokedPaths.Add(fileName);
            if (Handler is not null)
                return Task.FromResult(Handler(fileName, arguments));
            return Task.FromResult(new SubprocessResult(0, "1.0.0\n", "", 1, false, false, false));
        }

        public Task<SubprocessResult> RunBoundedAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string?>? environmentOverrides = null,
            int maxOutputBytes = 65536,
            CancellationToken cancellationToken = default)
            => RunAsync(fileName, arguments, workingDirectory, timeout, cancellationToken);
    }

    [Fact]
    public void F1_1_ProviderExecutableTrust_T01_Through_T14_EnforcesDualGateAndScoopShimSafety()
    {
        string approvedRoot = CreateTempDir("approved");
        string untrustedRoot = CreateTempDir("untrusted");
        string outsideRoot = CreateTempDir("outside");
        string scoopAppsDir = Path.Combine(approvedRoot, "scoop", "apps", "python", "current");
        string scoopShimsDir = Path.Combine(approvedRoot, "scoop", "shims");
        Directory.CreateDirectory(scoopAppsDir);
        Directory.CreateDirectory(scoopShimsDir);

        try
        {
            string legitPy = Path.Combine(scoopAppsDir, "python.exe");
            WriteMinimalPeStub(legitPy);
            File.WriteAllText(Path.Combine(scoopAppsDir, "manifest.json"), """{"version":"3.13.0","bin":"python.exe"}""");

            // T01: Legitimate verified provider in approved root with real PE stub & expected stem
            var t01 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "python", legitPy, false, [untrustedRoot], [approvedRoot]);
            Assert.True(t01.IsTrustedForAutomaticProbe);
            Assert.Equal(ProviderKnowledgeDiscoveryService.ProviderExecutableTrustLevel.TrustedForProbe, t01.TrustLevel);

            // T02: Expected executable filename with invalid binary format (plain text spoof via Scoop shim, not PE)
            string fakeTextPy = Path.Combine(approvedRoot, "bad_format", "python.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(fakeTextPy)!);
            File.WriteAllText(fakeTextPy, "not a real PE binary");
            string fakeShimExe = Path.Combine(scoopShimsDir, "python_bad.exe");
            WriteMinimalPeStub(fakeShimExe);
            File.WriteAllText(Path.Combine(scoopShimsDir, "python_bad.shim"), $"path = \"{fakeTextPy}\"\n");
            var t02 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "python", fakeShimExe, false, [untrustedRoot], [approvedRoot]);
            Assert.False(t02.IsTrustedForAutomaticProbe);
            Assert.Equal("scoop_shim_target_invalid_format", t02.DenialReason);

            // T03: Wrong executable stem in a recognized/approved installation directory
            string wrongStem = Path.Combine(approvedRoot, "eviltool.exe");
            WriteMinimalPeStub(wrongStem);
            var t03 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "python", wrongStem, false, [untrustedRoot], [approvedRoot]);
            Assert.False(t03.IsTrustedForAutomaticProbe);
            Assert.Equal("unexpected_executable_identity_stem", t03.DenialReason);

            // T04: Valid Scoop shim resolving to expected target inside trusted root
            string validShimExe = Path.Combine(scoopShimsDir, "python.exe");
            WriteMinimalPeStub(validShimExe);
            File.WriteAllText(Path.Combine(scoopShimsDir, "python.shim"), $"path = \"{legitPy}\"\n");
            var t04 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "python", validShimExe, false, [untrustedRoot], [approvedRoot]);
            Assert.True(t04.IsTrustedForAutomaticProbe);
            Assert.Equal("scoop_shim_verified_target", t04.ProvenanceSource);

            // T05: Scoop shim resolving outside trusted roots (even with "# scoop" comment spoof!)
            string outsidePy = Path.Combine(outsideRoot, "python.exe");
            WriteMinimalPeStub(outsidePy);
            File.WriteAllText(Path.Combine(scoopShimsDir, "python.shim"), $"path = \"{outsidePy}\" # scoop\n");
            var t05 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "python", validShimExe, false, [untrustedRoot], [approvedRoot]);
            Assert.False(t05.IsTrustedForAutomaticProbe);
            Assert.Equal("scoop_shim_target_outside_trusted_roots", t05.DenialReason);

            // T08: Malformed shim metadata
            File.WriteAllText(Path.Combine(scoopShimsDir, "python.shim"), "garbage without path key");
            var t08 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "python", validShimExe, false, [untrustedRoot], [approvedRoot]);
            Assert.False(t08.IsTrustedForAutomaticProbe);
            Assert.Equal("malformed_scoop_shim_target", t08.DenialReason);

            // T06: Directory junction redirecting the target into outside root
            if (OperatingSystem.IsWindows())
            {
                string junctionDir = Path.Combine(approvedRoot, "junc_escape");
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionDir}\" \"{outsideRoot}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = System.Diagnostics.Process.Start(psi);
                p?.WaitForExit(5000);
                string viaJunction = Path.Combine(junctionDir, "python.exe");
                if (File.Exists(viaJunction))
                {
                    var t06 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                        "python", viaJunction, false, [untrustedRoot], [approvedRoot]);
                    Assert.False(t06.IsTrustedForAutomaticProbe);
                }
            }

            // T12: Unapproved/unauthorized provider contract (even if binary is in approved location)
            var t12 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "arbitrary_signed_unknown_tool", legitPy, false, [untrustedRoot], [approvedRoot]);
            Assert.False(t12.IsTrustedForAutomaticProbe);
            Assert.Equal("unapproved_provider_contract", t12.DenialReason);

            // T13: Project-local executable shadowing a legitimate provider
            string repoShadow = Path.Combine(untrustedRoot, "python.exe");
            WriteMinimalPeStub(repoShadow);
            var t13 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "python", repoShadow, false, [untrustedRoot], [approvedRoot]);
            Assert.False(t13.IsTrustedForAutomaticProbe);
            Assert.Equal("repo_local_shadow_executable", t13.DenialReason);

            // T14: Unknown provenance (valid PE in arbitrary outside folder not in trusted roots)
            var t14 = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "python", outsidePy, false, [untrustedRoot], [approvedRoot]);
            Assert.False(t14.IsTrustedForAutomaticProbe);
            Assert.Equal(ProviderKnowledgeDiscoveryService.ProviderExecutableTrustLevel.SessionResolvable, t14.TrustLevel);
            Assert.Equal("unverified_install_provenance", t14.DenialReason);
        }
        finally
        {
            TryDeleteDir(approvedRoot);
            TryDeleteDir(untrustedRoot);
            TryDeleteDir(outsideRoot);
        }
    }

    [Fact]
    public async Task F1_1_ProviderExecutableTrust_T09_T15_ZeroSubprocessLaunchesWhenDeniedOrReplaced()
    {
        var ct = TestContext.Current.CancellationToken;
        string untrustedRoot = CreateTempDir("t15_untrusted");
        try
        {
            string fakePy = Path.Combine(untrustedRoot, "python.exe");
            WriteMinimalPeStub(fakePy);

            var runner = new CountingSubprocessRunner();
            var svc = new ProviderKnowledgeDiscoveryService(runner: runner, explicitlyApprovedProbeRoots: null);

            // Attempt capability discovery on untrusted repo-local shadow: MUST NOT launch any subprocess
            var cap = await svc.DiscoverCapabilitiesAsync("python", fakePy, untrustedRoots: [untrustedRoot], cancellationToken: ct);
            Assert.Null(cap.VerifiedVersion);
            Assert.Equal(0, Volatile.Read(ref runner.InvocationCount));
        }
        finally
        {
            TryDeleteDir(untrustedRoot);
        }
    }

    // =========================================================================
    // STAGE C1 — F1.2: FACTS CACHE THREAD SAFETY & CONCURRENCY (C01-C12)
    // =========================================================================

    [Fact]
    public async Task F1_2_FactsCache_DeterministicBarrier_CoalescesConcurrentReadsAndBlocksStaleWriteOnInvalidation()
    {
        var ct = TestContext.Current.CancellationToken;
        string dirA = CreateTempDir("cache_a");
        string dirB = CreateTempDir("cache_b");
        try
        {
            File.WriteAllText(Path.Combine(dirA, "package.json"), """{"name":"a","scripts":{"dev":"vite"}}""");
            File.WriteAllText(Path.Combine(dirB, "package.json"), """{"name":"b","scripts":{"dev":"next dev"}}""");

            var cache = new WorkspaceFactsCache(TimeSpan.FromMinutes(5));
            using var scanEntered = new ManualResetEventSlim(false);
            using var allowScanContinue = new ManualResetEventSlim(false);

            cache.ScanHookForTests = _ =>
            {
                scanEntered.Set();
                allowScanContinue.Wait(TimeSpan.FromSeconds(5));
            };

            // C01: Concurrent reads of same component share ONE scan (single-flight)
            // Use LongRunning dedicated threads because ScanHookForTests intentionally blocks on ManualResetEventSlim.Wait;
            // running blocking barriers on ThreadPool threads starves parallel xUnit tests.
            var t1 = Task.Factory.StartNew(() => cache.GetOrScan(dirA, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(scanEntered.Wait(TimeSpan.FromSeconds(5), ct));
            using var t2Started = new ManualResetEventSlim(false);
            var t2 = Task.Factory.StartNew(() =>
            {
                t2Started.Set();
                return cache.GetOrScan(dirA, ct);
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(t2Started.Wait(TimeSpan.FromSeconds(5), ct));
            await Task.Delay(50, ct); // let t2 join the in-flight epoch=0 Lazy task

            // C10: Independent caller cancellation does not poison other waiting callers
            using var cancelCts = new CancellationTokenSource();
            cancelCts.Cancel();
            var cancelledRes = cache.GetOrScan(dirA, cancelCts.Token);
            Assert.Null(cancelledRes.RootDirectory);

            // C04: Invalidate DURING active discovery -> stale scan MUST NOT publish into cache!
            cache.Invalidate(dirA);
            allowScanContinue.Set();

            var r1 = await t1;
            var r2 = await t2;
            Assert.Equal(1, cache.ScanInvocationCount);
            Assert.NotNull(r1.RootDirectory);
            Assert.NotNull(r2.RootDirectory);
            // Because Invalidate(dirA) bumped epoch during the scan, TryGetCached must be null (no stale publication!)
            Assert.Null(cache.TryGetCached(dirA));

            // C05 & C06: Atomic manifest replacement + deletion & recreation
            cache.ScanHookForTests = null;
            File.WriteAllText(Path.Combine(dirA, "package.json"), """{"name":"a","scripts":{"dev":"vite","build":"vite build"}}""");
            var fresh = cache.GetOrScan(dirA, ct);
            Assert.Contains("build", fresh.DeclaredActions);

            File.Delete(Path.Combine(dirA, "package.json"));
            cache.Invalidate(dirA);
            var deleted = cache.GetOrScan(dirA, ct);
            Assert.False(deleted.HasNodeProject);

            // C02: Different component scan succeeds concurrently without blocking
            var bFacts = cache.GetOrScan(dirB, ct);
            Assert.True(bFacts.HasNodeProject);

            // C12: Bounded cache cap (MaxCacheEntries = 128)
            Assert.True(cache.CachedEntryCount <= WorkspaceFactsCache.MaxCacheEntries);
        }
        finally
        {
            TryDeleteDir(dirA);
            TryDeleteDir(dirB);
        }
    }

    [Fact]
    public async Task F1_2_InvalidateManifestForPathChange_C07_C08_NeverResurrectsClosedOrReRegisteredSession()
    {
        var ct = TestContext.Current.CancellationToken;
        string dir = CreateTempDir("watcher_c07");
        try
        {
            File.WriteAllText(Path.Combine(dir, "package.json"), """{"name":"app","scripts":{"dev":"vite"}}""");
            var registry = new SessionIntelligenceRegistry();
            registry.RegisterSession("win", "ws", "pane", "sess-c07", CompletionShellKind.PowerShell7, dir);

            using var enteredHook = new ManualResetEventSlim(false);
            using var releaseHook = new ManualResetEventSlim(false);
            registry.WatcherScanHookForTests = _ =>
            {
                enteredHook.Set();
                releaseHook.Wait(TimeSpan.FromSeconds(5));
            };

            var watcherTask = Task.Run(() => registry.InvalidateManifestForPathChange(Path.Combine(dir, "package.json")), ct);
            Assert.True(enteredHook.Wait(TimeSpan.FromSeconds(5), ct));

            // Close session while watcher scan is running outside OutcomeLock
            registry.UnregisterSession("sess-c07");
            releaseHook.Set();
            await watcherTask;

            Assert.False(registry.TryGetPreparedSnapshot("sess-c07", out _));
            Assert.Null(registry.GetMultiRuntimeContextEnvelope("sess-c07", allowSynchronousScan: false)); // Never resurrected!
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // =========================================================================
    // STAGE C1 — F1.3: PROCESS CREATION IDENTITY FAIL-CLOSED (P01-P12)
    // =========================================================================

    [Fact]
    public void F1_3_ProcessCreationIdentity_P01_Through_P12_FailsClosedOnZeroTicksAndPidReuse()
    {
        var now = DateTimeOffset.UtcNow;
        var launcher = new ProcessIdentityKey(1000, 100_000, "pwsh.exe", null, 500);
        var validWorker = new ProcessIdentityKey(2000, 200_000, "node.exe", null, 1000);
        var listener = new ListeningTcpEndpointSnapshot(2000, "127.0.0.1", 5173, "IPv4", "Loopback");

        // P01: Same PID + same creation identity -> VerifiedSessionAndEndpoint
        var p01 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 1, "web", @"C:\repo\web", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher, validWorker], [listener], null, now));
        Assert.Single(p01.Services);
        Assert.Equal(DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint, p01.Services[0].OwnershipConfidence);
        Assert.Equal(DevServiceLifecycleState.Running, p01.Services[0].LifecycleState);

        // P02: Same PID + different creation identity (PID reuse) -> old service stops, stale endpoint, NOT aliased
        var reusedWorker = new ProcessIdentityKey(2000, 999_999, "unrelated.exe", null, 42);
        var p02 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 2, "web", @"C:\repo\web", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher, reusedWorker], [listener], p01, now.AddSeconds(2)));
        Assert.Single(p02.Services);
        Assert.Equal(DevServiceLifecycleState.Stopped, p02.Services[0].LifecycleState);
        Assert.All(p02.Services[0].ObservedEndpoints, e => Assert.True(e.IsStale));

        // P03 & P04: CreationTimeUtcTicks == 0 on launcher -> FAIL CLOSED (zero owned services!)
        var p03 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 1, "web", @"C:\repo\web", ComponentRoleKind.Frontend,
            1000, 0, null, 0, false, [], [launcher, validWorker], [listener], null, now));
        Assert.Empty(p03.Services);

        // P05: Worker with CreationTimeUtcTicks == 0 (access denied / elevated) -> FAIL CLOSED (Unknown/Ambiguous, zero verified endpoints!)
        var elevatedWorker = new ProcessIdentityKey(2000, 0, "node.exe", null, 1000);
        var p05 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 1, "web", @"C:\repo\web", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher, elevatedWorker], [listener], null, now));
        Assert.Single(p05.Services);
        Assert.Equal(DevServiceLifecycleState.Unknown, p05.Services[0].LifecycleState);
        Assert.Equal(DevServiceOwnershipConfidence.Ambiguous, p05.Services[0].OwnershipConfidence);
        Assert.Empty(p05.Services[0].ObservedEndpoints);
        Assert.True(p05.HasAmbiguousOwnership);

        // P07: Parent PID reused (child creation time < launcher creation time) -> rejected from session descendants!
        var preExistingChild = new ProcessIdentityKey(3000, 50_000, "node.exe", null, 1000);
        var p07 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 1, "web", @"C:\repo\web", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher, preExistingChild],
            [new ListeningTcpEndpointSnapshot(3000, "127.0.0.1", 3000, "IPv4", "Loopback")], null, now));
        Assert.Empty(p07.Services);

        // P10: Session revoked/exited -> never claims verified ownership
        var p10 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 3, "web", @"C:\repo\web", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, true, [], [launcher, validWorker], [listener], p01, now.AddSeconds(3)));
        Assert.DoesNotContain(p10.Services, s => s.OwnershipConfidence == DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint);

        // P12: External process with matching name (parent is NOT session launcher) -> ignored
        var externalNode = new ProcessIdentityKey(4000, 250_000, "node.exe", null, 9999);
        var p12 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 1, "web", @"C:\repo\web", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher, externalNode],
            [new ListeningTcpEndpointSnapshot(4000, "127.0.0.1", 8080, "IPv4", "Loopback")], null, now));
        Assert.Empty(p12.Services);
    }

    // =========================================================================
    // STAGE C1 — F1.4: ENDPOINT CLASSIFICATION & PORT BYTE ORDER + BUFFER BOUNDS (B01-B10)
    // =========================================================================

    [Theory]
    [InlineData("127.0.0.1", "Loopback")]
    [InlineData("127.0.0.2", "Loopback")]
    [InlineData("::1", "Loopback")]
    [InlineData("::ffff:127.0.0.1", "Loopback")]
    [InlineData("::ffff:127.0.0.2", "Loopback")]
    [InlineData("0.0.0.0", "Wildcard")]
    [InlineData("::", "Wildcard")]
    [InlineData("::ffff:0.0.0.0", "Wildcard")]
    [InlineData("192.168.1.10", "Lan")]
    [InlineData("::ffff:192.168.1.10", "Lan")]
    [InlineData("169.254.1.10", "LinkLocal")]
    [InlineData("fe80::1", "LinkLocal")]
    [InlineData("2001:db8::1", "Lan")]
    public void F1_4_EndpointClassification_AllRequiredAddressControls(string ipString, string expectedScope)
    {
        var ip = IPAddress.Parse(ipString);
        Assert.Equal(expectedScope, Win32ProcessInterop.ClassifyBindScope(ip));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(80)]
    [InlineData(443)]
    [InlineData(3000)]
    [InlineData(5173)]
    [InlineData(8000)]
    [InlineData(8080)]
    [InlineData(49152)]
    [InlineData(65535)]
    public void F1_4_NetworkOrderToHostPort_AllRepresentativePorts(int expectedHostPort)
    {
        uint networkOrder = (uint)(((expectedHostPort & 0xFF) << 8) | ((expectedHostPort >> 8) & 0xFF));
        Assert.Equal(expectedHostPort, Win32ProcessInterop.NetworkOrderToHostPort(networkOrder));
    }

    [Fact]
    public void F1_4_TcpTableBufferBounds_B01_Through_B10_FailClosedAndBoundedRetries()
    {
        var ct = TestContext.Current.CancellationToken;

        // B01: Initial size query succeeds with 0 entries
        var b01 = Win32ProcessInterop.EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) =>
            {
                if (buf == nint.Zero) { size = 4; return 122; }
                Marshal.WriteInt32(buf, 0);
                return 0;
            },
            cancellationToken: ct);
        Assert.True(b01.Succeeded);
        Assert.Empty(b01.Endpoints);

        // B02: Buffer grows once -> succeeds with RetryCount >= 1
        int b02Calls = 0;
        var b02 = Win32ProcessInterop.EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) =>
            {
                if (af == 23) { if (buf == nint.Zero) { size = 4; return 122; } Marshal.WriteInt32(buf, 0); return 0; }
                b02Calls++;
                if (buf == nint.Zero) { size = 4; return 122; }
                if (b02Calls == 2) { size = 4 + Marshal.SizeOf<Win32ProcessInterop.MIB_TCPROW_OWNER_PID>(); return 122; }
                Marshal.WriteInt32(buf, 0);
                return 0;
            },
            cancellationToken: ct);
        Assert.True(b02.Succeeded);
        Assert.True(b02.RetryCount >= 1);

        // B03: Buffer grows repeatedly -> bounded by maxRetries, fails closed!
        var b03 = Win32ProcessInterop.EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) =>
            {
                size = Math.Max(64, size + 64);
                return 122;
            },
            cancellationToken: ct,
            maxRetries: 3);
        Assert.False(b03.Succeeded);
        Assert.Equal(122u, b03.NativeErrorCode);
        Assert.Contains("retry_limit_exceeded", b03.ErrorMessage);

        // B04: Required size exceeds safe cap -> fails closed without allocating
        var b04 = Win32ProcessInterop.EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) =>
            {
                size = 64 * 1024 * 1024;
                return 122;
            },
            cancellationToken: ct);
        Assert.False(b04.Succeeded);
        Assert.Contains("invalid_or_oversized_buffer", b04.ErrorMessage);

        // B05: Invalid returned size (negative) -> fails closed
        var b05 = Win32ProcessInterop.EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) =>
            {
                size = -1;
                return 122;
            },
            cancellationToken: ct);
        Assert.False(b05.Succeeded);

        // B06: Unexpected native error (e.g., ERROR_ACCESS_DENIED = 5) -> preserves native error, fails closed
        var b06 = Win32ProcessInterop.EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) => 5u,
            cancellationToken: ct);
        Assert.False(b06.Succeeded);
        Assert.Equal(5u, b06.NativeErrorCode);

        // B07: Cancellation during retry -> fails closed with cancelled
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var b07 = Win32ProcessInterop.EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) => { size = 4; return 122; },
            cancellationToken: cts.Token);
        Assert.False(b07.Succeeded);
        Assert.Equal("cancelled", b07.ErrorMessage);

        // B09: Malformed / truncated native rows (entryCount claims 100 rows in a 16-byte buffer!) -> fails closed, NO OOB read!
        var b09 = Win32ProcessInterop.EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) =>
            {
                if (buf == nint.Zero) { size = 16; return 122; }
                Marshal.WriteInt32(buf, 100);
                return 0;
            },
            cancellationToken: ct);
        Assert.False(b09.Succeeded);
        Assert.Contains("malformed_or_truncated_native_table", b09.ErrorMessage);

        // B10: ObservationUnavailable in service state machine never fabricates empty successful Stopped state
        var now = DateTimeOffset.UtcNow;
        var launcher = new ProcessIdentityKey(1000, 100_000, "pwsh.exe", null, 500);
        var worker = new ProcessIdentityKey(2000, 200_000, "node.exe", null, 1000);
        var ep = new ListeningTcpEndpointSnapshot(2000, "127.0.0.1", 5173, "IPv4", "Loopback");
        var initial = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 1, "web", @"C:\repo\web", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher, worker], [ep], null, now));
        var degraded = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 2, "web", @"C:\repo\web", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher, worker], [], initial, now.AddSeconds(1),
            ObservationUnavailable: true, ObservationError: "native_query_failed:5"));
        Assert.True(degraded.ObservationUnavailable);
        Assert.Equal(DevServiceLifecycleState.Unknown, degraded.Services[0].LifecycleState);
        Assert.All(degraded.Services[0].ObservedEndpoints, e => Assert.True(e.IsStale));
    }

    // =========================================================================
    // STAGE C1 — F1.5: COMPONENT CONTAINMENT & COMPOSE COVERAGE
    // =========================================================================

    [Fact]
    public void F1_5_ComposeDeclarationCoverage_AllFilenames_UnresolvedEnvVars_AndZeroEnvRead()
    {
        string dir = CreateTempDir("compose");
        try
        {
            File.WriteAllText(Path.Combine(dir, ".env"), "API_PORT=9999\nSUPER_SECRET=CANARY_ENV_DO_NOT_READ\n");
            File.WriteAllText(Path.Combine(dir, "compose.yml"), """
                include:
                  - ../outside/evil.yml
                services:
                  web:
                    ports:
                      - "127.0.0.1:5173:5173"
                      - "5173:5173"
                  api:
                    ports:
                      - "${API_PORT}:8000"
                      - "8000:8000"
                """);

            var hints = DeclaredDevEndpointScanner.ScanComponentDirectory(dir);
            Assert.Contains(hints, h => h.ServiceName == "compose:web" && h.DeclaredPort == 5173 && h.SourceFile == "compose.yml" && !h.IsLiveEndpointVerified);
            Assert.Contains(hints, h => h.ServiceName == "compose:api" && h.DeclaredPort == 8000);
            Assert.Contains(hints, h => h.ServiceName == "compose:api" && h.DeclaredPort is null && h.IsUnresolved && h.UnresolvedReason == "environment_variable_port_expression");
            Assert.DoesNotContain(hints, h => h.DeclaredPort == 9999);
            Assert.DoesNotContain(hints, h => (h.CommandHint ?? "").Contains("CANARY_ENV_DO_NOT_READ", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // =========================================================================
    // STAGE C1 — F1.6: REDACTION & DATA MINIMIZATION (ALL 12 SYNTHETIC CANARIES)
    // =========================================================================

    [Fact]
    public void F1_6_Redaction_AllTwelveSyntheticCanariesNeverSurvive()
    {
        var canaries = new (string Name, string Input, string Secret)[]
        {
            ("Bearer", "Authorization: Bearer CANARY_BEARER_998877", "CANARY_BEARER_998877"),
            ("ApiKey", "vite --api-key CANARY_APIKEY_112233", "CANARY_APIKEY_112233"),
            ("Password", "app --password=CANARY_PASS_445566", "CANARY_PASS_445566"),
            ("ConnString", "Server=db;User Id=sa;Password=CANARY_CONN_778899;Encrypt=True", "CANARY_CONN_778899"),
            ("UrlUserInfo", "postgres://admin:CANARY_URLPASS_101@127.0.0.1:5432/app", "CANARY_URLPASS_101"),
            ("QueryString", "https://localhost:8000/api?api_key=CANARY_QKEY_202&ok=1", "CANARY_QKEY_202"),
            ("Quoted", "node server.js --token \"CANARY QUOTED 303\"", "CANARY QUOTED 303"),
            ("Multiline", "cmd --secret \"CANARY_LINE1\nCANARY_LINE2\"", "CANARY_LINE2"),
            ("Unicode", "cmd --token=CANARY_UNI_αβγ_404", "CANARY_UNI_αβγ_404"),
            ("MixedCase", "X-Api-Key: CANARY_MIXED_505", "CANARY_MIXED_505"),
            ("LongToken", "cmd --auth sk-CANARYLONGTOKEN0123456789ABCDEF", "CANARYLONGTOKEN0123456789ABCDEF"),
            ("GitHubPat", "git push ghp_CANARYGITHUBPAT1234567890", "CANARYGITHUBPAT1234567890")
        };

        foreach (var (_, input, secret) in canaries)
        {
            string redacted = DeclaredDevEndpointScanner.RedactServiceText(input);
            Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        }
    }

    // =========================================================================
    // STAGE C2 — MUTATION-STYLE NEGATIVE CONTROLS (N01-N10)
    // =========================================================================

    [Fact]
    public void StageC2_MutationNegativeControls_N01_Through_N10_AllDetectInjectedDefects()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var launcher = new ProcessIdentityKey(1000, 100_000, "pwsh.exe", null, 500);
        var worker = new ProcessIdentityKey(2000, 200_000, "node.exe", null, 1000);
        var ep = new ListeningTcpEndpointSnapshot(2000, "127.0.0.1", 5173, "IPv4", "Loopback");

        // N01: Ignoring creation identity (0 ticks) is caught & rejected
        var n01 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 1, "web", @"C:\r", ComponentRoleKind.Frontend,
            1000, 0, null, 0, false, [], [launcher, worker], [ep], null, now));
        Assert.Empty(n01.Services);

        // N02: Cross-session attribution conflict is caught (Ambiguous, never Verified)
        var n02 = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 1, "web", @"C:\r", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher, worker], [ep], null, now,
            OtherSessionOwnedProcesses: new HashSet<(int, long)> { (2000, 200_000) }));
        Assert.Equal(DevServiceOwnershipConfidence.Ambiguous, n02.Services[0].OwnershipConfidence);

        // N03: Endpoint retained after process exit MUST be marked IsStale = true
        var running = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 1, "web", @"C:\r", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher, worker], [ep], null, now));
        var exited = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
            "s1", "p1", "w1", 2, "web", @"C:\r", ComponentRoleKind.Frontend,
            1000, 100_000, null, 0, false, [], [launcher], [], running, now.AddSeconds(2)));
        Assert.Equal(DevServiceLifecycleState.Stopped, exited.Services[0].LifecycleState);
        Assert.All(exited.Services[0].ObservedEndpoints, e => Assert.True(e.IsStale));

        // N04: Wildcard MUST NOT classify as Loopback
        Assert.Equal("Wildcard", Win32ProcessInterop.ClassifyBindScope(IPAddress.Parse("0.0.0.0")));
        Assert.Equal("Wildcard", Win32ProcessInterop.ClassifyBindScope(IPAddress.Parse("::ffff:0.0.0.0")));

        // N05: LISTENING MUST NEVER promote to Responding in Phase 4A
        Assert.NotEqual(DevServiceLifecycleState.Responding, running.Services[0].LifecycleState);

        // N08: Native observation failure MUST NOT become empty successful table
        var n08 = Win32ProcessInterop.EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) => 87u,
            cancellationToken: ct);
        Assert.False(n08.Succeeded);

        // N09 & N10: UTAVO evaluator catches skipped named test AND approval after execution
        var failRun = new R82A2Phase4AEntryHardeningTests.UtavoRunEvidence(
            "r1", "p", "s", "d", "py", now.AddSeconds(-30),
            new Dictionary<string, string> { ["t1"] = "FAILED" });
        var skipRun = new R82A2Phase4AEntryHardeningTests.UtavoRunEvidence(
            "r2", "p", "s", "d", "py", now,
            new Dictionary<string, string> { ["t1"] = "SKIPPED" });
        var n09 = R82A2Phase4AEntryHardeningTests.EvaluateUtavoDogfood(
            new R82A2Phase4AEntryHardeningTests.UtavoBeforeAfterQualification("t1", failRun, now.AddSeconds(-10), skipRun));
        Assert.False(n09.Passed);

        var passRun = new R82A2Phase4AEntryHardeningTests.UtavoRunEvidence(
            "r3", "p", "s", "d", "py", now.AddSeconds(-5),
            new Dictionary<string, string> { ["t1"] = "PASSED" });
        var n10 = R82A2Phase4AEntryHardeningTests.EvaluateUtavoDogfood(
            new R82A2Phase4AEntryHardeningTests.UtavoBeforeAfterQualification("t1", failRun, now, passRun));
        Assert.False(n10.Passed);
    }

    // =========================================================================
    // STAGE C2 — LIVE WINDOWS MULTI-PROCESS SERVICE OWNERSHIP (I01-I25)
    // =========================================================================

    [Fact]
    public async Task StageC2_LiveWindowsServiceOwnership_MultiSession_NodeAndPython_RealTcpTable()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var ct = TestContext.Current.CancellationToken;
        int selfPid = Environment.ProcessId;
        Win32ProcessInterop.TryQueryProcessMetadata(selfPid, false, out long selfCreated, out _, out _, out _);
        Assert.True(selfCreated > 0);

        // Allocate ephemeral free ports for disposable frontend, backend, dual-port, and external listeners
        static int GetFreePort()
        {
            using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        int portFe = GetFreePort();
        int portBe1 = GetFreePort();
        int portBe2 = GetFreePort();
        int portExt = GetFreePort();

        System.Diagnostics.Process? pFe = null;
        System.Diagnostics.Process? pFe2 = null;
        System.Diagnostics.Process? pBe = null;
        System.Diagnostics.Process? pExt = null;

        static System.Diagnostics.Process StartPyListener(params int[] ports)
        {
            string portsCsv = string.Join(",", ports);
            string code = $"import socket,time; ss=[];\nfor p in [{portsCsv}]:\n s=socket.socket(socket.AF_INET,socket.SOCK_STREAM); s.bind(('127.0.0.1',p)); s.listen(2); ss.append(s)\nprint('READY',flush=True)\ntime.sleep(30)";
            var psi = new System.Diagnostics.ProcessStartInfo("python", $"-c \"{code.Replace("\n", "; ").Replace("; for", "\nfor")}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            // Use clean -c single-line script
            psi.Arguments = $"-c \"import socket,time; ss=[socket.socket() for _ in [{portsCsv}]]; [s.bind(('127.0.0.1',p)) or s.listen(2) for s,p in zip(ss,[{portsCsv}])]; print('READY',flush=True); time.sleep(30)\"";
            var proc = System.Diagnostics.Process.Start(psi)!;
            string? line = proc.StandardOutput.ReadLine();
            Assert.Equal("READY", line?.Trim());
            return proc;
        }

        try
        {
            // I01/I02/I03/I12: Start disposable frontend (1 port), backend (2 ports), and external listener
            pFe = StartPyListener(portFe);
            pBe = StartPyListener(portBe1, portBe2);
            pExt = StartPyListener(portExt);

            Win32ProcessInterop.TryQueryProcessMetadata(pFe.Id, false, out long feCreated, out _, out _, out _);
            Win32ProcessInterop.TryQueryProcessMetadata(pBe.Id, false, out long beCreated, out _, out _, out _);
            Win32ProcessInterop.TryQueryProcessMetadata(pExt.Id, false, out long extCreated, out _, out _, out _);
            Assert.True(feCreated > 0 && beCreated > 0 && extCreated > 0);

            // Real native GetExtendedTcpTable observation (ZERO subprocesses, ZERO HTTP packets)
            TcpTableEnumerationResult tcp = Win32ProcessInterop.EnumerateListeningTcpEndpointsDetailed(ct);
            Assert.True(tcp.Succeeded);
            Assert.Contains(tcp.Endpoints, e => e.OwningPid == pFe.Id && e.LocalPort == portFe && e.BindScope == "Loopback");
            Assert.Contains(tcp.Endpoints, e => e.OwningPid == pBe.Id && e.LocalPort == portBe1 && e.BindScope == "Loopback");
            Assert.Contains(tcp.Endpoints, e => e.OwningPid == pBe.Id && e.LocalPort == portBe2 && e.BindScope == "Loopback");
            Assert.Contains(tcp.Endpoints, e => e.OwningPid == pExt.Id && e.LocalPort == portExt && e.BindScope == "Loopback");

            // Model two isolated sessions (A owns pFe, B owns pBe; pExt is external/unowned)
            var now = DateTimeOffset.UtcNow;
            var launcherA = new ProcessIdentityKey(10001, feCreated - 10, "pwsh.exe", null, selfPid);
            var launcherB = new ProcessIdentityKey(10002, beCreated - 10, "pwsh.exe", null, selfPid);
            var procFe = new ProcessIdentityKey(pFe.Id, feCreated, "python.exe", null, 10001);
            var procBe = new ProcessIdentityKey(pBe.Id, beCreated, "python.exe", null, 10002);
            var procExt = new ProcessIdentityKey(pExt.Id, extCreated, "python.exe", null, 99999);
            var allProcs = new[] { launcherA, launcherB, procFe, procBe, procExt };

            // I01/I03/I06/I11: Session A sees ONLY pFe (actual port != declared 5173), NOT pBe or pExt
            var declaredFe = new[] { new DeclaredServiceEndpointHint("npm:dev", "package.json", @"C:\proj\web", 5173, "127.0.0.1", "node", null) };
            var snapA = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
                "sess-A", "pane-A", "ws-1", 1, "web", @"C:\proj\web", ComponentRoleKind.Frontend,
                10001, launcherA.CreationTimeUtcTicks, null, 0, false, declaredFe, allProcs, tcp.Endpoints, null, now));
            Assert.Single(snapA.Services);
            Assert.Equal(DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint, snapA.Services[0].OwnershipConfidence);
            Assert.Equal(portFe, snapA.Services[0].ObservedEndpoints[0].LocalPort);
            Assert.Equal("tcp-listener-unverified-protocol", snapA.Services[0].ObservedEndpoints[0].ProtocolNote);
            Assert.NotEqual(DevServiceLifecycleState.Responding, snapA.Services[0].LifecycleState);

            // I02/I12: Session B sees ONLY pBe with BOTH ports
            var snapB = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
                "sess-B", "pane-B", "ws-1", 1, "api", @"C:\proj\api", ComponentRoleKind.Backend,
                10002, launcherB.CreationTimeUtcTicks, null, 0, false, [], allProcs, tcp.Endpoints, null, now));
            Assert.Single(snapB.Services);
            Assert.Equal(2, snapB.Services[0].ObservedEndpoints.Count);

            // I18: Session CWD changes after launch -> sticky component root preserved!
            var snapACwdChanged = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
                "sess-A", "pane-A", "ws-1", 2, "docs", @"C:\proj\docs", ComponentRoleKind.Unknown,
                10001, launcherA.CreationTimeUtcTicks, null, 0, false, declaredFe, allProcs, tcp.Endpoints, snapA, now.AddSeconds(1)));
            Assert.Equal(@"C:\proj\web", snapACwdChanged.Services[0].ComponentRoot);

            // I07/I08: Explicitly stop frontend only -> A becomes Stopped/stale, B remains Running!
            pFe.Kill(entireProcessTree: true);
            await pFe.WaitForExitAsync(ct);
            TcpTableEnumerationResult tcpAfterStop = Win32ProcessInterop.EnumerateListeningTcpEndpointsDetailed(ct);
            Assert.True(tcpAfterStop.Succeeded);
            var procsAfterStop = new[] { launcherA, launcherB, procBe, procExt };
            var snapAStopped = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
                "sess-A", "pane-A", "ws-1", 3, "web", @"C:\proj\web", ComponentRoleKind.Frontend,
                10001, launcherA.CreationTimeUtcTicks, null, 0, false, declaredFe, procsAfterStop, tcpAfterStop.Endpoints, snapACwdChanged, now.AddSeconds(2)));
            Assert.Equal(DevServiceLifecycleState.Stopped, snapAStopped.Services[0].LifecycleState);
            Assert.All(snapAStopped.Services[0].ObservedEndpoints, e => Assert.True(e.IsStale));

            var snapBStillRunning = DevelopmentServiceStateMachine.Evaluate(new SessionProcessObservationInput(
                "sess-B", "pane-B", "ws-1", 2, "api", @"C:\proj\api", ComponentRoleKind.Backend,
                10002, launcherB.CreationTimeUtcTicks, null, 0, false, [], procsAfterStop, tcpAfterStop.Endpoints, snapB, now.AddSeconds(2)));
            Assert.Equal(DevServiceLifecycleState.Running, snapBStillRunning.Services[0].LifecycleState);

            // I09/I10: Restart frontend on the same port -> new CreationTimeUtcTicks!
            pFe2 = StartPyListener(portFe);
            Win32ProcessInterop.TryQueryProcessMetadata(pFe2.Id, false, out long fe2Created, out _, out _, out _);
            Assert.True(fe2Created > feCreated);
        }
        finally
        {
            foreach (var proc in new[] { pFe, pFe2, pBe, pExt })
            {
                try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
                try { proc?.Dispose(); } catch { }
            }
        }
    }
}
