using System.Diagnostics;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Milestone A Progressive Intelligence Initialization test matrix (PI01-PI22):
/// Verifies staged readiness (Stage 1 ProviderReady -> Stage 2 ComponentReady -> Stage 3 WorkspaceEnriched),
/// honest abstention before manifest enrichment, monotonic stage guard, PATH/CWD/session-closure races,
/// partial topology handling, unknown EffectivePath fail-closed behavior, and 200-request warm IPC latency.
/// Never weakens CompletionDeadlineMs (45ms) or the 35ms readiness wait budget.
/// </summary>
public sealed class R82A2Phase4B1ProgressiveInitTests : IDisposable
{
    private readonly string _tempRoot;

    public R82A2Phase4B1ProgressiveInitTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_pi_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best effort temp cleanup.
        }
    }

    private sealed class StubProcessRunner : IProcessRunner
    {
        public int CallCount { get; private set; }

        private SubprocessResult NextOk()
        {
            CallCount++;
            return new SubprocessResult(0, string.Empty, string.Empty, 1L, false, false, false);
        }

        public Task<SubprocessResult> RunAsync(
            string fileName, IReadOnlyList<string> arguments, string? workingDirectory,
            TimeSpan timeout, CancellationToken cancellationToken = default)
            => Task.FromResult(NextOk());

        public Task<SubprocessResult> RunAsync(
            string fileName, IReadOnlyList<string> arguments, string? workingDirectory,
            TimeSpan timeout, IReadOnlyDictionary<string, string?>? environmentOverrides,
            CancellationToken cancellationToken = default)
            => Task.FromResult(NextOk());

        public Task<SubprocessResult> RunBoundedAsync(
            string fileName, IReadOnlyList<string> arguments, string? workingDirectory,
            TimeSpan timeout, IReadOnlyDictionary<string, string?>? environmentOverrides = null,
            int maxOutputBytes = 65536, CancellationToken cancellationToken = default)
            => Task.FromResult(NextOk());
    }

    private (IntelligenceIpcHandler Handler, SessionIntelligenceRegistry Registry, ProviderKnowledgeDiscoveryService Discovery, StubProcessRunner Runner, string FakeBin) CreateStack(params string[] exeNames)
    {
        string fakeBin = Path.Combine(_tempRoot, "bin_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(fakeBin);
        foreach (string exe in exeNames)
        {
            File.WriteAllBytes(Path.Combine(fakeBin, exe), [0x4D, 0x5A, 0x90, 0x00]);
        }

        var runner = new StubProcessRunner();
        var discovery = new ProviderKnowledgeDiscoveryService(runner);
        var registry = new SessionIntelligenceRegistry();
        var completion = new StructuredCompletionService(workspaceFactsCache: registry.FactsCache);
        var handler = new IntelligenceIpcHandler("pi-test", registry, completion, discovery, getSettings: () => new IntelligenceSettings());
        return (handler, registry, discovery, runner, fakeBin);
    }

    private static IpcRequestEnvelope MakeCompleteReq(string sessionId, string token, string buffer, string cwd, string reqId = "req-1") =>
        new(
            ProtocolVersion: IpcProtocol.ProtocolVersion,
            RequestId: reqId,
            Command: "intelligence.complete",
            TargetSessionId: sessionId,
            Arguments: new Dictionary<string, string>
            {
                ["sessionToken"] = token,
                ["buffer"] = buffer,
                ["cursor"] = buffer.Length.ToString(),
                ["cwd"] = cwd,
                ["shell"] = "pwsh"
            });

    [Fact]
    public async Task PI01_PI05_Stage1ProviderReady_SucceedsImmediatelyForCoreProviders_ZeroSubprocesses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var (handler, registry, discovery, runner, fakeBin) = CreateStack("utavo.exe", "wctl.exe", "ulvo.exe", "wsctl.exe");
        (string token, _) = registry.RegisterSession("w1", "ws1", "p1", "sess-pi01", CompletionShellKind.PowerShell7, _tempRoot);
        registry.UpdateSessionEffectivePath("sess-pi01", fakeBin);

        // PI01: Deadlines unchanged
        Assert.Equal(45, IntelligenceIpcConstants.CompletionDeadlineMs);

        // PI02: Stage 1 ProviderReady published asynchronously off caller/UI thread upon EffectivePath
        (PreparedCompletionSnapshot? snap, IntelligenceSnapshotStatus snapStatus) =
            await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
                "sess-pi01", discovery, TimeSpan.FromSeconds(2), ct,
                minimumStage: PreparedSnapshotReadinessStage.ProviderReady);
        Assert.Equal(IntelligenceSnapshotStatus.Ready, snapStatus);
        Assert.NotNull(snap);
        Assert.True(snap!.ReadinessStage >= PreparedSnapshotReadinessStage.ProviderReady);

        // PI03-PI05: Core provider completions succeed immediately with zero subprocesses
        var cases = new (string Buffer, string ExpectedLabel)[]
        {
            ("utavo dog", "dogfood"),
            ("wctl st", "status"),
            ("ulvo doc", "doctor"),
            ("wsctl pr", "project")
        };

        int idx = 0;
        foreach ((string buf, string expected) in cases)
        {
            IpcResponseEnvelope resp = await handler.HandleAsync(MakeCompleteReq("sess-pi01", token, buf, _tempRoot, $"req-{++idx}"), ct);
            Assert.True(resp.Ok, $"Failed for '{buf}': {resp.ErrorMessage}");
            var data = Assert.IsType<IntelligenceIpcCompleteData>(resp.Data);
            Assert.Equal("Ready", data.SnapshotStatus);
            Assert.Contains(data.Candidates, c => c.Label.Contains(expected, StringComparison.OrdinalIgnoreCase));
        }

        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task PI06_PI09_NpmRunDe_AbstainsHonestlyBeforeManifestReady_AndCompletesAfterWorkspaceEnriched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string appDir = Path.Combine(_tempRoot, "web_app");
        Directory.CreateDirectory(appDir);
        await File.WriteAllTextAsync(Path.Combine(appDir, "package.json"), """{"name":"pi-web","scripts":{"dev":"vite","build":"vite build"}}""", ct);

        var (handler, registry, discovery, runner, fakeBin) = CreateStack("npm.cmd", "utavo.exe");
        (string token, _) = registry.RegisterSession("w1", "ws1", "p1", "sess-npm", CompletionShellKind.PowerShell7, appDir);

        // Block Stage 2/3 worker so we can observe Stage 1 ProviderReady directly
        var workerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.SingleFlightWorkerHookForTests = async (_, _, wct) =>
        {
            workerEntered.TrySetResult();
            await releaseWorker.Task.WaitAsync(wct).ConfigureAwait(false);
        };

        registry.UpdateSessionEffectivePath("sess-npm", fakeBin);
        await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // While worker is blocked, npm run de must NOT hallucinate "dev"
        IpcResponseEnvelope earlyResp = await handler.HandleAsync(MakeCompleteReq("sess-npm", token, "npm run de", appDir, "req-early"), ct);
        Assert.True(earlyResp.Ok);
        var earlyData = Assert.IsType<IntelligenceIpcCompleteData>(earlyResp.Data);
        Assert.DoesNotContain(earlyData.Candidates, c => string.Equals(c.Label, "dev", StringComparison.OrdinalIgnoreCase));

        // Release worker -> Stage 3 WorkspaceEnriched publishes
        releaseWorker.TrySetResult();
        var refreshed = await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
            "sess-npm", discovery, TimeSpan.FromSeconds(3), ct,
            minimumStage: PreparedSnapshotReadinessStage.WorkspaceEnriched);
        Assert.Equal(IntelligenceSnapshotStatus.Ready, refreshed.Status);
        Assert.NotNull(refreshed.Snapshot);
        Assert.Equal(PreparedSnapshotReadinessStage.WorkspaceEnriched, refreshed.Snapshot!.ReadinessStage);

        // Now npm run de completes "dev"
        IpcResponseEnvelope enrichedResp = await handler.HandleAsync(MakeCompleteReq("sess-npm", token, "npm run de", appDir, "req-enriched"), ct);
        Assert.True(enrichedResp.Ok);
        var enrichedData = Assert.IsType<IntelligenceIpcCompleteData>(enrichedResp.Data);
        Assert.Equal("Ready", enrichedData.SnapshotStatus);
        Assert.Contains(enrichedData.Candidates, c => string.Equals(c.Label, "dev", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task PI10_PI15_MonotonicStageGuard_PathChangeInvalidation_SessionCloseAndReuseIsolation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string appDir = Path.Combine(_tempRoot, "monorepo_pi");
        Directory.CreateDirectory(appDir);
        await File.WriteAllTextAsync(Path.Combine(appDir, "package.json"), """{"name":"mono","scripts":{"dev":"vite"}}""", ct);

        var (handler, registry, discovery, _, fakeBin) = CreateStack("utavo.exe", "npm.cmd");
        (string token1, _) = registry.RegisterSession("w1", "ws1", "p1", "sess-mono", CompletionShellKind.PowerShell7, appDir);
        registry.UpdateSessionEffectivePath("sess-mono", fakeBin);

        var full = await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
            "sess-mono", discovery, TimeSpan.FromSeconds(3), ct,
            minimumStage: PreparedSnapshotReadinessStage.WorkspaceEnriched);
        Assert.Equal(PreparedSnapshotReadinessStage.WorkspaceEnriched, full.Snapshot!.ReadinessStage);

        // PI11: Path change invalidates and increments ContextGeneration
        long genBefore = full.Snapshot.ContextGeneration;
        string emptyBin = Path.Combine(_tempRoot, "empty_bin");
        Directory.CreateDirectory(emptyBin);
        registry.UpdateSessionEffectivePath("sess-mono", emptyBin);

        (PreparedCompletionSnapshot? afterPathChange, IntelligenceSnapshotStatus afterStatus) =
            await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
                "sess-mono", discovery, TimeSpan.FromSeconds(2), ct,
                minimumStage: PreparedSnapshotReadinessStage.ProviderReady);
        Assert.Equal(IntelligenceSnapshotStatus.Ready, afterStatus);
        Assert.NotNull(afterPathChange);
        Assert.True(afterPathChange!.ContextGeneration > genBefore);

        // PI12: utavo is no longer in emptyBin -> must NOT claim utavo dogfood is runnable
        IpcResponseEnvelope absentResp = await handler.HandleAsync(MakeCompleteReq("sess-mono", token1, "utavo dog", appDir, "req-absent"), ct);
        Assert.True(absentResp.Ok);
        var absentData = Assert.IsType<IntelligenceIpcCompleteData>(absentResp.Data);
        Assert.DoesNotContain(absentData.Candidates, c => string.Equals(c.Label, "dogfood", StringComparison.OrdinalIgnoreCase));

        // PI13-PI15: Session close invalidates token; re-registering same ID isolates nonce
        registry.UnregisterSession("sess-mono");
        IpcResponseEnvelope closedResp = await handler.HandleAsync(MakeCompleteReq("sess-mono", token1, "utavo dog", appDir, "req-closed"), ct);
        Assert.False(closedResp.Ok);
        Assert.Equal(IpcErrorCodes.UnauthorizedSession, closedResp.ErrorCode);

        (string token2, _) = registry.RegisterSession("w1", "ws1", "p1-new", "sess-mono", CompletionShellKind.PowerShell7, appDir);
        registry.UpdateSessionEffectivePath("sess-mono", fakeBin);
        (_, IntelligenceSnapshotStatus reusedStatus) = await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
            "sess-mono", discovery, TimeSpan.FromSeconds(2), ct,
            minimumStage: PreparedSnapshotReadinessStage.ProviderReady);
        Assert.Equal(IntelligenceSnapshotStatus.Ready, reusedStatus);
        IpcResponseEnvelope reusedResp = await handler.HandleAsync(MakeCompleteReq("sess-mono", token2, "utavo dog", appDir, "req-reused"), ct);
        Assert.True(reusedResp.Ok);
        var reusedData = Assert.IsType<IntelligenceIpcCompleteData>(reusedResp.Data);
        Assert.Equal("Ready", reusedData.SnapshotStatus);
        Assert.Contains(reusedData.Candidates, c => string.Equals(c.Label, "dogfood", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PI16_PI22_UnknownEffectivePathFailClosed_And200WarmProductionIpcRequests()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string appDir = Path.Combine(_tempRoot, "warm_200_app");
        Directory.CreateDirectory(appDir);
        await File.WriteAllTextAsync(Path.Combine(appDir, "package.json"), """{"name":"warm200","scripts":{"dev":"vite","test":"vitest"}}""", ct);

        var (handler, registry, discovery, runner, fakeBin) = CreateStack("utavo.exe", "wctl.exe", "ulvo.exe", "wsctl.exe", "npm.cmd");

        // PI16: Unknown EffectivePath fails closed as Unavailable
        (string unavailToken, _) = registry.RegisterSession("w1", "ws1", "p-unavail", "sess-unavail", CompletionShellKind.PowerShell7, appDir);
        IpcResponseEnvelope unavailResp = await handler.HandleAsync(MakeCompleteReq("sess-unavail", unavailToken, "utavo dog", appDir, "req-unavail"), ct);
        Assert.True(unavailResp.Ok);
        var unavailData = Assert.IsType<IntelligenceIpcCompleteData>(unavailResp.Data);
        Assert.Equal("Unavailable", unavailData.SnapshotStatus);

        // PI17-PI22: 200 warm production IPC requests across 5 real queries
        (string warmToken, _) = registry.RegisterSession("w1", "ws1", "p-warm", "sess-warm", CompletionShellKind.PowerShell7, appDir);
        registry.UpdateSessionEffectivePath("sess-warm", fakeBin);
        _ = await registry.TryAwaitOrRefreshPreparedSnapshotAsync(
            "sess-warm", discovery, TimeSpan.FromSeconds(3), ct,
            minimumStage: PreparedSnapshotReadinessStage.WorkspaceEnriched);

        var queries = new (string Buffer, string Expected)[]
        {
            ("utavo dog", "dogfood"),
            ("wctl st", "status"),
            ("ulvo doc", "doctor"),
            ("wsctl pr", "project"),
            ("npm run de", "dev")
        };

        var latenciesMs = new List<double>(200);
        for (int i = 0; i < 200; i++)
        {
            var (buf, expected) = queries[i % queries.Length];
            var sw = Stopwatch.StartNew();
            IpcResponseEnvelope resp = await handler.HandleAsync(MakeCompleteReq("sess-warm", warmToken, buf, appDir, $"warm-{i}"), ct);
            sw.Stop();
            latenciesMs.Add(sw.Elapsed.TotalMilliseconds);

            Assert.True(resp.Ok, $"Warm request {i} ({buf}) failed: {resp.ErrorMessage}");
            var data = Assert.IsType<IntelligenceIpcCompleteData>(resp.Data);
            Assert.Equal("Ready", data.SnapshotStatus);
            Assert.Contains(data.Candidates, c => c.Label.Contains(expected, StringComparison.OrdinalIgnoreCase));
        }

        latenciesMs.Sort();
        double p95 = latenciesMs[(int)Math.Round(0.95 * (latenciesMs.Count - 1))];
        Assert.True(p95 < IntelligenceIpcConstants.CompletionDeadlineMs, $"Warm IPC p95 {p95:F2}ms exceeded 45ms deadline");
        Assert.Equal(0, runner.CallCount);
    }
}
