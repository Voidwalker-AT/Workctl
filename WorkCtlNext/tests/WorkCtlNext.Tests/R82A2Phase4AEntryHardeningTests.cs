using System.Collections.Concurrent;
using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Phase 4A Stage A1: Production Intelligence Entry Hardening (A1.1 through A1.7).
/// </summary>
public sealed class R82A2Phase4AEntryHardeningTests : IDisposable
{
    private readonly string _tempRoot;

    public R82A2Phase4AEntryHardeningTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_p4a_a1_{Guid.NewGuid():N}");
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
    // A1.1: UI-thread discovery isolation (no allowSynchronousScan=true in UI)
    // =========================================================================

    [Fact]
    public void A1_1_MainWindow_HasNoSynchronousContextEnvelopeCalls()
    {
        string repoRoot = LocateRepoRoot();
        string mainWindowPath = Path.Combine(repoRoot, "src", "WorkCtlTerminal", "MainWindow.xaml.cs");
        Assert.True(File.Exists(mainWindowPath), $"Expected MainWindow.xaml.cs at {mainWindowPath}");

        string[] lines = File.ReadAllLines(mainWindowPath);
        int callCount = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].Contains("GetMultiRuntimeContextEnvelope(", StringComparison.Ordinal))
                continue;

            callCount++;
            string window = string.Join("\n", lines.Skip(i).Take(6));
            Assert.Contains("allowSynchronousScan: false", window, StringComparison.Ordinal);
        }

        Assert.True(callCount >= 2, $"Expected at least 2 UI callsites in MainWindow.xaml.cs, found {callCount}.");
    }

    [Fact]
    public void A1_1_NonBlockingUiProjection_ReturnsTruthfulStatusWithoutDiskScan()
    {
        var registry = new SessionIntelligenceRegistry();
        string sessionId = "ui-nonblock-1";
        string dir = Path.Combine(_tempRoot, "cold_app");
        string nestedDir = Path.Combine(dir, "src", "nested");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(dir, "package.json"), """{"name":"cold-app","scripts":{"dev":"vite"}}""");

        registry.RegisterSession("w1", "ws1", "p1", sessionId, CompletionShellKind.PowerShell7, nestedDir);

        var coldEnv = registry.GetMultiRuntimeContextEnvelope(sessionId, allowSynchronousScan: false);
        Assert.NotNull(coldEnv);
        Assert.Null(coldEnv!.ActiveComponent);
        Assert.Equal("Unknown", coldEnv.ComponentDiscoveryStatus);

        string uncSession = "ui-nonblock-unc";
        registry.RegisterSession("w1", "ws1", "p2", uncSession, CompletionShellKind.PowerShell7, @"\\server\share\repo");

        var uncEnv = registry.GetMultiRuntimeContextEnvelope(uncSession, allowSynchronousScan: false);
        Assert.NotNull(uncEnv);
        Assert.Null(uncEnv!.ActiveComponent);
        Assert.Equal("Unavailable", uncEnv.ComponentDiscoveryStatus);
    }

    // =========================================================================
    // A1.2: Component manifest authority for nested CWDs
    // =========================================================================

    [Fact]
    public async Task A1_2_NestedCwds_ResolveOwningComponentManifest_WithExplicitRootCwdMetadata()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string monoRoot = Path.Combine(_tempRoot, "monorepo");
        Directory.CreateDirectory(Path.Combine(monoRoot, ".git"));
        string frontendRoot = Path.Combine(monoRoot, "frontend");
        string frontendNested = Path.Combine(frontendRoot, "src", "components");
        string backendRoot = Path.Combine(monoRoot, "backend");
        string backendRoutes = Path.Combine(backendRoot, "api", "routes");
        string backendTests = Path.Combine(backendRoot, "tests", "unit");

        Directory.CreateDirectory(frontendNested);
        Directory.CreateDirectory(backendRoutes);
        Directory.CreateDirectory(backendTests);

        File.WriteAllText(Path.Combine(frontendRoot, "package.json"), """
        {
          "name": "web-frontend",
          "dependencies": { "react": "^18.0.0", "vite": "^5.0.0" },
          "scripts": { "dev": "vite --port 5173", "build": "vite build" }
        }
        """);

        File.WriteAllText(Path.Combine(backendRoot, "pyproject.toml"), """
        [project]
        name = "api-backend"
        version = "0.1.0"
        dependencies = ["fastapi", "uvicorn"]

        [project.scripts]
        serve-api = "api.main:run"
        """);

        var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
        var registry = new SessionIntelligenceRegistry();

        registry.RegisterSession("w1", "ws1", "p-fe", "s-fe-nested", CompletionShellKind.PowerShell7, frontendNested);
        registry.UpdateSessionEffectivePath("s-fe-nested", Environment.GetEnvironmentVariable("PATH"));

        PreparedCompletionSnapshot? feSnap = await registry.RefreshPreparedSnapshotAsync("s-fe-nested", discovery, cancellationToken: ct);
        Assert.NotNull(feSnap);
        Assert.NotNull(feSnap!.ActiveComponent);
        Assert.Equal(PathNormalizer.NormalizeForCompare(frontendRoot), PathNormalizer.NormalizeForCompare(feSnap.ActiveComponent!.ComponentRoot));
        Assert.NotNull(feSnap.ProjectManifest.RootDirectory);
        Assert.Equal(PathNormalizer.NormalizeForCompare(frontendRoot), PathNormalizer.NormalizeForCompare(feSnap.ProjectManifest.RootDirectory!));
        Assert.True(feSnap.ProjectManifest.RequiresComponentRootCwd);
        Assert.Equal(frontendNested, feSnap.ProjectManifest.ResolvedFromCwd);
        Assert.Contains(feSnap.ProjectManifest.Capabilities, c => c.ActionName.Equals("dev", StringComparison.OrdinalIgnoreCase));

        // CWD must NOT be silently changed and unregistered repo must NOT be auto-registered
        var feEnv = registry.GetMultiRuntimeContextEnvelope("s-fe-nested", allowSynchronousScan: false);
        Assert.NotNull(feEnv);
        Assert.Equal(frontendNested, feEnv!.TerminalCwd);
        Assert.Null(feEnv.AssignedProjectId);

        foreach ((string sid, string nestedCwd) in new[] { ("s-be-routes", backendRoutes), ("s-be-tests", backendTests) })
        {
            registry.RegisterSession("w1", "ws1", sid, sid, CompletionShellKind.PowerShell7, nestedCwd);
            registry.UpdateSessionEffectivePath(sid, Environment.GetEnvironmentVariable("PATH"));

            PreparedCompletionSnapshot? beSnap = await registry.RefreshPreparedSnapshotAsync(sid, discovery, cancellationToken: ct);
            Assert.NotNull(beSnap);
            Assert.NotNull(beSnap!.ActiveComponent);
            Assert.Equal(PathNormalizer.NormalizeForCompare(backendRoot), PathNormalizer.NormalizeForCompare(beSnap.ActiveComponent!.ComponentRoot));
            Assert.NotNull(beSnap.ProjectManifest.RootDirectory);
            Assert.Equal(PathNormalizer.NormalizeForCompare(backendRoot), PathNormalizer.NormalizeForCompare(beSnap.ProjectManifest.RootDirectory!));
            Assert.True(beSnap.ProjectManifest.RequiresComponentRootCwd);
            Assert.Equal(nestedCwd, beSnap.ProjectManifest.ResolvedFromCwd);
            Assert.Contains("serve-api", beSnap.ProjectManifest.PythonEntryPoints);
        }
    }

    // =========================================================================
    // A1.3: Provider executable trust separation & positive provenance
    // =========================================================================

    [Fact]
    public void A1_3_ProviderTrust_SeparatesLocationFromPositiveIdentity_AndBlocksSpoofs()
    {
        string untrustedRepo = Path.Combine(_tempRoot, "untrusted_repo");
        Directory.CreateDirectory(untrustedRepo);
        string shadowGit = Path.Combine(untrustedRepo, "git.exe");
        File.WriteAllText(shadowGit, "not a real pe");

        var shadowResult = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
            "git", shadowGit, allowNonExeShim: false, untrustedRoots: [untrustedRepo]);
        Assert.Equal(ProviderKnowledgeDiscoveryService.ProviderExecutableTrustLevel.Untrusted, shadowResult.TrustLevel);
        Assert.False(shadowResult.IsTrustedForAutomaticProbe);

        string randomBin = Path.Combine(_tempRoot, "random_bin");
        Directory.CreateDirectory(randomBin);
        string randomGit = Path.Combine(randomBin, "git.exe");
        File.WriteAllText(randomGit, "dummy");

        var randomResult = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
            "git", randomGit, allowNonExeShim: false, untrustedRoots: null);
        Assert.Equal(ProviderKnowledgeDiscoveryService.ProviderExecutableTrustLevel.SessionResolvable, randomResult.TrustLevel);
        Assert.True(randomResult.IsResolvable);
        Assert.False(randomResult.IsRecognizedInstallLocation);
        Assert.False(randomResult.IsTrustedForAutomaticProbe);

        string approvedRoot = Path.Combine(_tempRoot, "approved_tools");
        Directory.CreateDirectory(approvedRoot);
        string spoofedExe = Path.Combine(approvedRoot, "evil_tool.exe");
        File.WriteAllBytes(spoofedExe, [0x4D, 0x5A, 0x00, 0x00]);

        var spoofResult = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
            "git", spoofedExe, allowNonExeShim: false, untrustedRoots: null, explicitlyApprovedRoots: [approvedRoot]);
        Assert.Equal(ProviderKnowledgeDiscoveryService.ProviderExecutableTrustLevel.RecognizedInstallLocation, spoofResult.TrustLevel);
        Assert.True(spoofResult.IsRecognizedInstallLocation);
        Assert.False(spoofResult.HasVerifiedProviderIdentity);
        Assert.False(spoofResult.IsTrustedForAutomaticProbe);
        Assert.Equal("unexpected_executable_identity_stem", spoofResult.DenialReason);

        string approvedGit = Path.Combine(approvedRoot, "git.exe");
        File.WriteAllBytes(approvedGit, [0x4D, 0x5A, 0x00, 0x00]);

        var approvedResult = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
            "git", approvedGit, allowNonExeShim: false, untrustedRoots: null, explicitlyApprovedRoots: [approvedRoot]);
        Assert.Equal(ProviderKnowledgeDiscoveryService.ProviderExecutableTrustLevel.TrustedForProbe, approvedResult.TrustLevel);
        Assert.True(approvedResult.HasVerifiedProviderIdentity);
        Assert.True(approvedResult.IsTrustedForAutomaticProbe);
        Assert.Equal("trusted_config_root", approvedResult.ProvenanceSource);

        string systemDotnet = @"C:\Program Files\dotnet\dotnet.exe";
        if (File.Exists(systemDotnet))
        {
            var dotnetResult = ProviderKnowledgeDiscoveryService.EvaluateProviderExecutableProvenance(
                "dotnet", systemDotnet, allowNonExeShim: false, untrustedRoots: null);
            Assert.Equal(ProviderKnowledgeDiscoveryService.ProviderExecutableTrustLevel.TrustedForProbe, dotnetResult.TrustLevel);
            Assert.True(dotnetResult.IsRecognizedInstallLocation);
            Assert.True(dotnetResult.HasVerifiedProviderIdentity);
            Assert.True(dotnetResult.IsTrustedForAutomaticProbe);
        }
    }

    // =========================================================================
    // A1.4: Exact single-flight refresh with deterministic synchronization barriers
    // =========================================================================

    [Fact]
    public async Task A1_4_ExactSingleFlight_CoalescesConcurrentWaiters_SurvivesCallerCancel_AndIsolatesSessionReuse()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string projDir = Path.Combine(_tempRoot, "sf_proj");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "package.json"), """{"name":"sf","scripts":{"test":"echo ok"}}""");

        var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
        var registry = new SessionIntelligenceRegistry();
        registry.RegisterSession("w1", "ws1", "p1", "sf-1", CompletionShellKind.PowerShell7, projDir);
        registry.UpdateSessionEffectivePath("sf-1", Environment.GetEnvironmentVariable("PATH"));

        var workerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int hookCalls = 0;

        registry.SingleFlightWorkerHookForTests = async (sid, gen, wct) =>
        {
            Interlocked.Increment(ref hookCalls);
            workerEntered.TrySetResult();
            await releaseWorker.Task.WaitAsync(wct).ConfigureAwait(false);
        };
        registry.ResetSingleFlightMetricsForTests();

        using var cancelledCallerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiter1 = registry.TryAwaitOrRefreshPreparedSnapshotAsync("sf-1", discovery, TimeSpan.FromSeconds(5), cancelledCallerCts.Token);
        var waiter2 = registry.TryAwaitOrRefreshPreparedSnapshotAsync("sf-1", discovery, TimeSpan.FromSeconds(5), ct);
        var waiter3 = registry.TryAwaitOrRefreshPreparedSnapshotAsync("sf-1", discovery, TimeSpan.FromSeconds(5), ct);
        bool bgDup = registry.RequestBackgroundPreparedSnapshotRefresh("sf-1", discovery, warmProviders: false);

        await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.False(bgDup);
        Assert.Equal(1, registry.ActiveSingleFlightWorkerCount);
        Assert.Equal(1, registry.PeakSingleFlightWorkerCount);

        cancelledCallerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter1);

        releaseWorker.TrySetResult();
        var res2 = await waiter2;
        var res3 = await waiter3;

        Assert.Equal(IntelligenceSnapshotStatus.Ready, res2.Status);
        Assert.Equal(IntelligenceSnapshotStatus.Ready, res3.Status);
        Assert.Equal(1, hookCalls);
        Assert.Equal(1, registry.PeakSingleFlightWorkerCount);

        // Session ID reuse isolation: unregister and re-register with same sessionId while a flight is blocked
        var oldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.SingleFlightWorkerHookForTests = async (sid, gen, wct) =>
        {
            if (!oldEntered.Task.IsCompleted)
            {
                oldEntered.TrySetResult();
                await oldRelease.Task.WaitAsync(wct).ConfigureAwait(false);
            }
        };

        registry.UpdateSessionContext("sf-1", newCwd: projDir);
        _ = registry.RequestBackgroundPreparedSnapshotRefresh("sf-1", discovery, warmProviders: false);
        await oldEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        registry.UnregisterSession("sf-1");
        registry.RegisterSession("w1", "ws1", "p1-reused", "sf-1", CompletionShellKind.PowerShell7, projDir);
        registry.UpdateSessionEffectivePath("sf-1", Environment.GetEnvironmentVariable("PATH"));

        var reusedResult = await registry.TryAwaitOrRefreshPreparedSnapshotAsync("sf-1", discovery, TimeSpan.FromSeconds(3), ct);
        Assert.Equal(IntelligenceSnapshotStatus.Ready, reusedResult.Status);
        Assert.NotNull(reusedResult.Snapshot);

        oldRelease.TrySetResult();
        await Task.Delay(50, ct);

        Assert.True(registry.TryGetPreparedSnapshot("sf-1", out var afterOldReleased));
        Assert.NotNull(afterOldReleased);
    }

    // =========================================================================
    // A1.5: Watcher invalidation does NOT hold entry.OutcomeLock during disk scan
    // =========================================================================

    [Fact]
    public void A1_5_WatcherInvalidation_ScansOutsideOutcomeLock_AndRejectsStalePublish()
    {
        string watchDir = Path.Combine(_tempRoot, "watch_app");
        Directory.CreateDirectory(watchDir);
        string pkgPath = Path.Combine(watchDir, "package.json");
        File.WriteAllText(pkgPath, """{"name":"w","scripts":{"dev":"vite"}}""");

        var registry = new SessionIntelligenceRegistry();
        registry.RegisterSession("w1", "ws1", "p1", "w-1", CompletionShellKind.PowerShell7, watchDir);
        registry.UpdateSessionEffectivePath("w-1", Environment.GetEnvironmentVariable("PATH"));

        bool concurrentMutationSucceededWhileScanning = false;
        long genAfterConcurrentMutation = 0;

        registry.WatcherScanHookForTests = sid =>
        {
            Task t = Task.Run(() =>
            {
                var updated = registry.UpdateSessionContext(sid, newCwd: watchDir);
                genAfterConcurrentMutation = updated?.ContextGeneration ?? 0;
            });
            concurrentMutationSucceededWhileScanning = t.Wait(TimeSpan.FromSeconds(2));
        };

        int invalidated = registry.InvalidateManifestForPathChange(pkgPath, discovery: null);
        Assert.Equal(1, invalidated);
        Assert.True(concurrentMutationSucceededWhileScanning, "Watcher held entry.OutcomeLock across filesystem scan!");
        Assert.True(genAfterConcurrentMutation > 1);
    }

    // =========================================================================
    // A1.6: Reusable Truthful Completion Evaluator (15 fields + 9 negative controls)
    // =========================================================================

    public sealed record CompletionEvaluationRecord(
        string SessionId,
        string InputLine,
        string ExpectedToken,
        int ActualCandidateCount,
        string? TopCandidate,
        bool MatchedExpected,
        IntelligenceSnapshotStatus SnapshotStatus,
        long ContextGeneration,
        string? ComponentRoot,
        bool RequiresComponentRootCwd,
        double LatencyMs,
        bool FromPreparedSnapshot,
        bool SubprocessSpawned,
        bool FallbackUsed,
        string? FailureReason);

    public sealed record CompletionEvaluationVerdict(bool Passed, IReadOnlyList<string> Violations);

    public static CompletionEvaluationVerdict EvaluateTruthfulCompletion(
        CompletionEvaluationRecord rec,
        string expectedSessionId,
        long expectedMinGeneration,
        double maxLatencyMs,
        bool expectNestedComponentRoot = false)
    {
        var violations = new List<string>();
        if (!string.Equals(rec.SessionId, expectedSessionId, StringComparison.OrdinalIgnoreCase))
            violations.Add("cross_session_mismatch");
        if (rec.SnapshotStatus != IntelligenceSnapshotStatus.Ready)
            violations.Add($"snapshot_not_ready:{rec.SnapshotStatus}");
        if (rec.ContextGeneration < expectedMinGeneration)
            violations.Add("stale_generation");
        if (!rec.FromPreparedSnapshot)
            violations.Add("not_from_prepared_snapshot");
        if (rec.SubprocessSpawned)
            violations.Add("unexpected_subprocess_spawn");
        if (rec.FallbackUsed)
            violations.Add("silent_fallback_used");
        if (rec.ActualCandidateCount <= 0)
            violations.Add("empty_candidates");
        if (!rec.MatchedExpected || !string.Equals(rec.TopCandidate, rec.ExpectedToken, StringComparison.OrdinalIgnoreCase))
            violations.Add("expected_token_mismatch");
        if (rec.LatencyMs > maxLatencyMs)
            violations.Add("latency_budget_exceeded");
        if (expectNestedComponentRoot && (string.IsNullOrWhiteSpace(rec.ComponentRoot) || !rec.RequiresComponentRootCwd))
            violations.Add("missing_nested_component_root_metadata");
        if (!string.IsNullOrWhiteSpace(rec.FailureReason))
            violations.Add($"failure_reason_present:{rec.FailureReason}");

        return new CompletionEvaluationVerdict(violations.Count == 0, violations);
    }

    [Fact]
    public void A1_6_TruthfulCompletionEvaluator_PassesValidRecord_AndRejectsAll9NegativeControls()
    {
        var valid = new CompletionEvaluationRecord(
            SessionId: "s1",
            InputLine: "npm run d",
            ExpectedToken: "dev",
            ActualCandidateCount: 2,
            TopCandidate: "dev",
            MatchedExpected: true,
            SnapshotStatus: IntelligenceSnapshotStatus.Ready,
            ContextGeneration: 2,
            ComponentRoot: @"E:\repo\frontend",
            RequiresComponentRootCwd: true,
            LatencyMs: 3.2,
            FromPreparedSnapshot: true,
            SubprocessSpawned: false,
            FallbackUsed: false,
            FailureReason: null);

        Assert.True(EvaluateTruthfulCompletion(valid, "s1", 2, 25.0, expectNestedComponentRoot: true).Passed);

        var negativeControls = new (string Name, CompletionEvaluationRecord Rec, string ExpectedViolation)[]
        {
            ("NC1_wrong_token", valid with { TopCandidate = "build", MatchedExpected = false }, "expected_token_mismatch"),
            ("NC2_empty_candidates", valid with { ActualCandidateCount = 0, TopCandidate = null, MatchedExpected = false }, "empty_candidates"),
            ("NC3_stale_generation", valid with { ContextGeneration = 1 }, "stale_generation"),
            ("NC4_unavailable_snapshot", valid with { SnapshotStatus = IntelligenceSnapshotStatus.Unavailable }, "snapshot_not_ready:Unavailable"),
            ("NC5_cross_session_bleed", valid with { SessionId = "s2" }, "cross_session_mismatch"),
            ("NC6_unexpected_subprocess", valid with { SubprocessSpawned = true }, "unexpected_subprocess_spawn"),
            ("NC7_latency_breach", valid with { LatencyMs = 42.5 }, "latency_budget_exceeded"),
            ("NC8_silent_fallback", valid with { FallbackUsed = true }, "silent_fallback_used"),
            ("NC9_missing_nested_root", valid with { RequiresComponentRootCwd = false }, "missing_nested_component_root_metadata")
        };

        Assert.Equal(9, negativeControls.Length);
        foreach (var nc in negativeControls)
        {
            var verdict = EvaluateTruthfulCompletion(nc.Rec, "s1", 2, 25.0, expectNestedComponentRoot: true);
            Assert.False(verdict.Passed, $"Negative control {nc.Name} unexpectedly passed!");
            Assert.Contains(nc.ExpectedViolation, verdict.Violations);
        }
    }

    // =========================================================================
    // A1.7: Corrected UTAVO Evaluator & Approval-Before-Rerun Order
    // =========================================================================

    public sealed record UtavoRunEvidence(
        string RunId,
        string ProjectId,
        string SuiteId,
        string DefinitionId,
        string RuntimeId,
        DateTimeOffset StartedAtUtc,
        IReadOnlyDictionary<string, string> NamedTestStatuses);

    public sealed record UtavoBeforeAfterQualification(
        string TargetTestName,
        UtavoRunEvidence FailingRun,
        DateTimeOffset? ExplicitApprovalAtUtc,
        UtavoRunEvidence PassingRerun);

    public static CompletionEvaluationVerdict EvaluateUtavoDogfood(UtavoBeforeAfterQualification q)
    {
        var violations = new List<string>();
        if (string.Equals(q.FailingRun.RunId, q.PassingRerun.RunId, StringComparison.OrdinalIgnoreCase))
            violations.Add("non_distinct_run_ids");
        if (!string.Equals(q.FailingRun.ProjectId, q.PassingRerun.ProjectId, StringComparison.OrdinalIgnoreCase))
            violations.Add("project_id_mismatch");
        if (!string.Equals(q.FailingRun.SuiteId, q.PassingRerun.SuiteId, StringComparison.OrdinalIgnoreCase))
            violations.Add("suite_id_mismatch");
        if (!string.Equals(q.FailingRun.DefinitionId, q.PassingRerun.DefinitionId, StringComparison.OrdinalIgnoreCase))
            violations.Add("definition_id_mismatch");
        if (!string.Equals(q.FailingRun.RuntimeId, q.PassingRerun.RuntimeId, StringComparison.OrdinalIgnoreCase))
            violations.Add("runtime_id_mismatch");
        if (q.ExplicitApprovalAtUtc is null)
            violations.Add("missing_explicit_approval");
        else if (q.ExplicitApprovalAtUtc.Value >= q.PassingRerun.StartedAtUtc)
            violations.Add("approval_not_before_rerun");
        if (!q.FailingRun.NamedTestStatuses.TryGetValue(q.TargetTestName, out string? beforeStatus) ||
            !string.Equals(beforeStatus, "FAILED", StringComparison.OrdinalIgnoreCase))
            violations.Add("target_test_not_failed_initially");
        if (!q.PassingRerun.NamedTestStatuses.TryGetValue(q.TargetTestName, out string? afterStatus) ||
            !string.Equals(afterStatus, "PASSED", StringComparison.OrdinalIgnoreCase))
            violations.Add("target_test_not_passed_on_rerun");

        return new CompletionEvaluationVerdict(violations.Count == 0, violations);
    }

    [Fact]
    public void A1_7_UtavoEvaluator_EnforcesExactNamedTest_DistinctRuns_AndApprovalBeforeRerun()
    {
        var t0 = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        var failRun = new UtavoRunEvidence(
            "run-001", "proj-a", "suite-1", "def-1", "python-3.13", t0,
            new Dictionary<string, string> { ["test_endpoint_ownership"] = "FAILED", ["test_other"] = "PASSED" });
        var passRun = new UtavoRunEvidence(
            "run-002", "proj-a", "suite-1", "def-1", "python-3.13", t0.AddMinutes(2),
            new Dictionary<string, string> { ["test_endpoint_ownership"] = "PASSED", ["test_other"] = "PASSED" });

        var valid = new UtavoBeforeAfterQualification("test_endpoint_ownership", failRun, t0.AddMinutes(1), passRun);
        Assert.True(EvaluateUtavoDogfood(valid).Passed);

        Assert.Contains("missing_explicit_approval", EvaluateUtavoDogfood(valid with { ExplicitApprovalAtUtc = null }).Violations);
        Assert.Contains("approval_not_before_rerun", EvaluateUtavoDogfood(valid with { ExplicitApprovalAtUtc = t0.AddMinutes(3) }).Violations);
        Assert.Contains("non_distinct_run_ids", EvaluateUtavoDogfood(valid with { PassingRerun = passRun with { RunId = "run-001" } }).Violations);
        Assert.Contains("project_id_mismatch", EvaluateUtavoDogfood(valid with { PassingRerun = passRun with { ProjectId = "proj-b" } }).Violations);
        Assert.Contains("target_test_not_passed_on_rerun", EvaluateUtavoDogfood(valid with
        {
            PassingRerun = passRun with { NamedTestStatuses = new Dictionary<string, string> { ["test_other"] = "PASSED" } }
        }).Violations);
    }

    private static string LocateRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(dir))
        {
            if (Directory.Exists(Path.Combine(dir, "src", "WorkCtlTerminal")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return @"E:\Workspace\Active\WorkCtlNext";
    }
}
