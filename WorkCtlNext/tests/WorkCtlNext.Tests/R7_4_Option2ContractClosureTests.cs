using System.IO;
using System.Text.Json;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;
using WorkCtlNext.ShellIntegration;
using WorkCtlNext.Workspace;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// R7.4 Option 2 Final Intelligence Contract Closure regression & safety test suite.
/// Covers MAJOR-01 (batch predictionSessionId correlation & abstention),
/// MAJOR-02 (canonical path-boundary invalidation, freshness states & live runtime hook),
/// MAJOR-03 (bounded reviewed-learning tie-breaker in StructuredCompletionService),
/// MINOR failure status hint lifecycle, recovery-action safety revalidation, and negative-control cleanup.
/// </summary>
public sealed class R7_4_Option2ContractClosureTests
{
    private sealed class StubProcessRunner : IProcessRunner
    {
        public Task<SubprocessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new SubprocessResult(
                ExitCode: 0,
                Stdout: "1.0.0",
                Stderr: string.Empty,
                DurationMs: 1,
                TimedOut: false,
                Cancelled: false,
                StartFailed: false));
        }
    }

    // =========================================================================
    // MAJOR-01: Prediction Session Correlation, Deduplication & Abstention
    // =========================================================================

    [Fact]
    public void Major01_GeneratedPredictorScript_HoistsPredictionSessionIdOncePerBatch_AndEnforcesSpaceBoundary()
    {
        string script = PowerShellIntegrationScripts.BuildSessionCommandPredictorPrototypeScript(enableFeedback: true);
        Assert.Contains("Add-Type -Path $workctlPredictorDll", script, StringComparison.Ordinal);
        Assert.Contains("RegisterOrReplace($true)", script, StringComparison.Ordinal);

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string predictorSourcePath = Path.Combine(repoRoot, "src", "WorkCtl.Predictor", "WorkCtlNativePredictor.cs");
        if (!File.Exists(predictorSourcePath))
            return; // Portable frozen replay without source tree

        string predictorSrc = File.ReadAllText(predictorSourcePath);
        int predSessIdx = predictorSrc.IndexOf("string predSessId = \"ps-\" + Guid.NewGuid().ToString(\"N\")[..8];", StringComparison.Ordinal);
        int foreachIdx = predictorSrc.IndexOf("foreach (JsonElement cand in cands.EnumerateArray())", StringComparison.Ordinal);
        int sugIdIdx = predictorSrc.IndexOf("string sugId = predSessId + \"-\" + idx.ToString();", StringComparison.Ordinal);

        Assert.True(predSessIdx > 0, "Expected predSessId declaration in precompiled WorkCtlNativePredictor.cs.");
        Assert.True(foreachIdx > predSessIdx, "predSessId MUST be hoisted BEFORE the candidate foreach loop.");
        Assert.True(sugIdIdx > foreachIdx, "sugId MUST remain per-candidate inside the foreach loop.");

        // Duplicate acceptance deduplication and strict whitespace-boundary execution attribution
        Assert.Contains("_acceptedSuggestionIds.Add(meta.SuggestionId)", predictorSrc, StringComparison.Ordinal);
        Assert.Contains("char.IsWhiteSpace(execTrim[accTrim.Length])", predictorSrc, StringComparison.Ordinal);
        Assert.Contains("if (!exactMatch && !spaceBoundaryExtension)", predictorSrc, StringComparison.Ordinal);
        Assert.Contains("SendStructuralFeedbackAsync(\"EditedAfterAcceptance\"", predictorSrc, StringComparison.Ordinal);
        Assert.Contains("SendStructuralFeedbackAsync(\"Accepted\"", predictorSrc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Major01_IpcFeedback_CorrelatesBatchSessionDistinctSuggestions_AndEnforcesImmediateDisable()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"wc-r74-m1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new LocalLearningStore(Path.Combine(tempDir, "learning.json"), enabled: true);
            var registry = new SessionIntelligenceRegistry();
            (string token, _) = registry.RegisterSession("win-1", "ws-1", "pane-1", "sess-m1", CompletionShellKind.PowerShell7, tempDir);

            bool feedbackEnabled = true;
            var handler = new IntelligenceIpcHandler(
                instanceId: "inst-m1",
                registry: registry,
                completion: new StructuredCompletionService(store, () => store.Enabled, registry.FactsCache),
                discovery: null,
                learningStore: store,
                getSettings: () => new IntelligenceSettings { EnableSuggestionFeedbackCapture = feedbackEnabled });

            static IpcRequestEnvelope MakeFb(string token, string eventKind, string cmdId, string predSess, string sugId) =>
                new(
                    ProtocolVersion: IpcProtocol.ProtocolVersion,
                    RequestId: "req-" + Guid.NewGuid().ToString("N")[..8],
                    Command: "intelligence.feedback",
                    TargetSessionId: "sess-m1",
                    Arguments: new Dictionary<string, string>
                    {
                        ["sessionToken"] = token,
                        ["eventKind"] = eventKind,
                        ["catalogCommandId"] = cmdId,
                        ["suggestionId"] = sugId,
                        ["suggestionCategory"] = "Subcommand",
                        ["predictionSessionId"] = predSess
                    });

            var client = new IpcClientIdentity(1, 1, "S-1-5-21-test", 1);
            // Same predictionSessionId across candidates, distinct suggestionIds, distinct acceptance vs execution
            IpcResponseEnvelope r1 = await handler.ExecuteAsync(MakeFb(token, "Accepted", "workctl", "ps-aabbccdd", "ps-aabbccdd-0"), client, TestContext.Current.CancellationToken);
            IpcResponseEnvelope r2 = await handler.ExecuteAsync(MakeFb(token, "EditedAfterAcceptance", "workctl", "ps-aabbccdd", "ps-aabbccdd-0"), client, TestContext.Current.CancellationToken);
            IpcResponseEnvelope r3 = await handler.ExecuteAsync(MakeFb(token, "Succeeded", "workctl", "ps-aabbccdd", "ps-aabbccdd-0"), client, TestContext.Current.CancellationToken);

            Assert.True(r1.Ok);
            Assert.True(r2.Ok);
            Assert.True(r3.Ok);
            Assert.Equal(3, store.GetStats().EventCount);

            // Immediate server-side disable stops recording immediately
            feedbackEnabled = false;
            IpcResponseEnvelope r4 = await handler.ExecuteAsync(MakeFb(token, "Accepted", "workctl", "ps-11223344", "ps-11223344-0"), client, TestContext.Current.CancellationToken);
            Assert.True(r4.Ok);
            string json4 = JsonSerializer.Serialize(r4.Data);
            Assert.Contains("feedback_disabled", json4, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(3, store.GetStats().EventCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // =========================================================================
    // MAJOR-02: Canonical Path-Boundary Invalidation, Freshness & Live Runtime Hook
    // =========================================================================

    [Fact]
    public void Major02_InvalidateForPathChange_EnforcesCanonicalDirectoryBoundary_AndHandlesEdgeCases()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wc-r74-m2-{Guid.NewGuid():N}");
        string providerDir = Path.Combine(tempRoot, "Provider");
        string providerSubDir = Path.Combine(providerDir, "bin");
        string backupDir = Path.Combine(tempRoot, "ProviderBackup");
        Directory.CreateDirectory(providerSubDir);
        Directory.CreateDirectory(backupDir);

        string ulvoExe = Path.Combine(providerDir, "ulvo.exe");
        string utavoExe = Path.Combine(providerSubDir, "utavo.exe");
        string gitExe = Path.Combine(backupDir, "git.exe");
        File.WriteAllText(ulvoExe, "ulvo-v1");
        File.WriteAllText(utavoExe, "utavo-v1");
        File.WriteAllText(gitExe, "git-v1");

        try
        {
            var svc = new ProviderKnowledgeDiscoveryService(new StubProcessRunner());

            void SeedAll()
            {
                svc.CacheSnapshot(new DiscoveredProviderSnapshot("ulvo", CommandAvailabilityState.Installed, "1.0", ulvoExe, ulvoExe, "Direct", CommandKnowledgeProvenance.VerifiedCliProbe, DateTimeOffset.UtcNow, false));
                svc.CacheSnapshot(new DiscoveredProviderSnapshot("utavo", CommandAvailabilityState.Installed, "1.0", utavoExe, utavoExe, "Direct", CommandKnowledgeProvenance.VerifiedCliProbe, DateTimeOffset.UtcNow, false));
                svc.CacheSnapshot(new DiscoveredProviderSnapshot("git", CommandAvailabilityState.Installed, "2.0", gitExe, gitExe, "Direct", CommandKnowledgeProvenance.VerifiedCliProbe, DateTimeOffset.UtcNow, false));
            }

            // 1. Sibling prefix collision MUST NOT invalidate ProviderBackup when Provider changes
            SeedAll();
            int removed = svc.InvalidateForPathChange(providerDir);
            Assert.Equal(2, removed); // ulvo (direct child) + utavo (nested child)
            Assert.Equal(KnowledgeFreshnessState.Known, svc.GetFreshnessState("ulvo"));
            Assert.Equal(KnowledgeFreshnessState.Known, svc.GetFreshnessState("utavo"));
            Assert.Equal(KnowledgeFreshnessState.Verified, svc.GetFreshnessState("git")); // MUST stay cached!

            // 2. Trailing slash normalization
            SeedAll();
            removed = svc.InvalidateForPathChange(providerDir + Path.DirectorySeparatorChar);
            Assert.Equal(2, removed);
            Assert.Equal(KnowledgeFreshnessState.Verified, svc.GetFreshnessState("git"));

            // 3. Relative / mixed separator canonicalization
            SeedAll();
            string mixedPath = providerDir.Replace('\\', '/') + "/../Provider/";
            removed = svc.InvalidateForPathChange(mixedPath);
            Assert.Equal(2, removed);
            Assert.Equal(KnowledgeFreshnessState.Verified, svc.GetFreshnessState("git"));

            // 4. Exact file match only invalidates that exact tool
            SeedAll();
            removed = svc.InvalidateForPathChange(ulvoExe);
            Assert.Equal(1, removed);
            Assert.Equal(KnowledgeFreshnessState.Known, svc.GetFreshnessState("ulvo"));
            Assert.Equal(KnowledgeFreshnessState.Verified, svc.GetFreshnessState("utavo"));
            Assert.Equal(KnowledgeFreshnessState.Verified, svc.GetFreshnessState("git"));

            // 5. Invalid / empty / control-char paths fail safe without throwing
            Assert.Equal(0, svc.InvalidateForPathChange(null));
            Assert.Equal(0, svc.InvalidateForPathChange("   "));
            Assert.Equal(0, svc.InvalidateForPathChange("C:\\bad\0path"));
            Assert.Equal(0, svc.InvalidateForPathChange("not|a<valid>path?"));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Major02_GetFreshnessState_DistinguishesUnknownKnownVerifiedStaleAndUnavailable()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wc-r74-fresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string toolExe = Path.Combine(tempRoot, "ulvo.exe");
        File.WriteAllText(toolExe, "v1");

        try
        {
            var svc = new ProviderKnowledgeDiscoveryService(new StubProcessRunner());

            // Uncached unknown vs known catalog tool
            Assert.Equal(KnowledgeFreshnessState.Unknown, svc.GetFreshnessState("nonexistent_tool_xyz"));
            Assert.Equal(KnowledgeFreshnessState.Known, svc.GetFreshnessState("ulvo"));

            // Cached live tool -> Verified
            var snap = new DiscoveredProviderSnapshot("ulvo", CommandAvailabilityState.Installed, "1.0", toolExe, toolExe, "Direct", CommandKnowledgeProvenance.VerifiedCliProbe, DateTimeOffset.UtcNow, false);
            svc.CacheSnapshot(snap, DateTimeOffset.UtcNow.AddMinutes(10));
            Assert.Equal(KnowledgeFreshnessState.Verified, svc.GetFreshnessState("ulvo"));

            // File modified (size/mtime changed) -> Stale
            File.WriteAllText(toolExe, "v2-updated-binary-payload");
            Assert.Equal(KnowledgeFreshnessState.Stale, svc.GetFreshnessState("ulvo"));

            // Re-cache updated file -> Verified again; then delete -> Stale
            svc.CacheSnapshot(snap, DateTimeOffset.UtcNow.AddMinutes(10));
            Assert.Equal(KnowledgeFreshnessState.Verified, svc.GetFreshnessState("ulvo"));
            File.Delete(toolExe);
            Assert.Equal(KnowledgeFreshnessState.Stale, svc.GetFreshnessState("ulvo"));

            // Expired TTL -> Stale
            File.WriteAllText(toolExe, "v3");
            svc.CacheSnapshot(snap, DateTimeOffset.UtcNow.AddSeconds(-5));
            Assert.Equal(KnowledgeFreshnessState.Stale, svc.GetFreshnessState("ulvo"));

            // Unavailable cached snapshot -> Unavailable
            var unavail = snap with { Availability = CommandAvailabilityState.Unavailable };
            svc.CacheSnapshot(unavail, DateTimeOffset.UtcNow.AddMinutes(10));
            Assert.Equal(KnowledgeFreshnessState.Unavailable, svc.GetFreshnessState("ulvo"));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public async Task Major02_LiveRuntimeInvalidationPath_WatcherToSharedContextToProviderDiscovery()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wc-r74-watch-{Guid.NewGuid():N}");
        string watchedToolsDir = Path.Combine(tempRoot, "ManagedTools");
        string unrelatedDir = Path.Combine(tempRoot, "ManagedToolsBackup");
        Directory.CreateDirectory(watchedToolsDir);
        Directory.CreateDirectory(unrelatedDir);

        string watchedToolExe = Path.Combine(watchedToolsDir, "ulvo.exe");
        string unrelatedToolExe = Path.Combine(unrelatedDir, "git.exe");
        File.WriteAllText(watchedToolExe, "v1");
        File.WriteAllText(unrelatedToolExe, "v1");

        try
        {
            var runner = new StubProcessRunner();
            var cfg = WorkctlPathsConfig.FromEnvironment();
            var indexStore = new WorkspaceKnowledgeIndexStore(Path.Combine(tempRoot, "workspace_index.json"));
            var knowledgeSvc = new WorkspaceKnowledgeService(indexStore);
            using var sharedCtx = new SharedWorkspaceContextService(
                knowledgeSvc,
                new WsctlProvider(runner, cfg),
                new UlvoProvider(runner, cfg),
                new UtavoProvider(runner),
                new GitProvider(cfg, runner));
            var discovery = new ProviderKnowledgeDiscoveryService(runner);

            // Wire the exact production AppServices subscription
            int totalInvalidated = 0;
            sharedCtx.ChangedPathsObserved += paths =>
            {
                foreach (string p in paths)
                    totalInvalidated += discovery.InvalidateForPathChange(p);
            };

            discovery.CacheSnapshot(new DiscoveredProviderSnapshot("ulvo", CommandAvailabilityState.Installed, "1.0", watchedToolExe, watchedToolExe, "Direct", CommandKnowledgeProvenance.VerifiedCliProbe, DateTimeOffset.UtcNow, false));
            discovery.CacheSnapshot(new DiscoveredProviderSnapshot("git", CommandAvailabilityState.Installed, "2.0", unrelatedToolExe, unrelatedToolExe, "Direct", CommandKnowledgeProvenance.VerifiedCliProbe, DateTimeOffset.UtcNow, false));

            using var watcher = new WorkspaceWatcherService([watchedToolsDir], indexStore, debounceMs: 50);
            sharedCtx.AttachWatcher(watcher);
            watcher.StartWatching();

            // Trigger real filesystem update inside watchedToolsDir
            File.WriteAllText(watchedToolExe, "v2-rebuilt");

            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (totalInvalidated == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(40, TestContext.Current.CancellationToken);

            Assert.True(totalInvalidated >= 1, "Expected live WorkspaceWatcherService -> SharedWorkspaceContextService -> ProviderDiscovery invalidation.");
            Assert.Equal(KnowledgeFreshnessState.Known, discovery.GetFreshnessState("ulvo"));
            Assert.Equal(KnowledgeFreshnessState.Verified, discovery.GetFreshnessState("git"));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // =========================================================================
    // MAJOR-03: Reviewed Learning Bounded Tie-Breaker in StructuredCompletionService
    // =========================================================================

    [Fact]
    public void Major03_ReviewedLearning_AppliesBoundedBoostOnlyForApprovedScopedSafeAvailableCandidates()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"wc-r74-m3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new LocalLearningStore(Path.Combine(tempDir, "learning.json"), enabled: true);
            var svc = new StructuredCompletionService(store, isLearningEnabled: () => store.Enabled);

            StructuredCompletionRequest MakeReq(string buffer, string? projectId = "proj-alpha", IReadOnlyDictionary<string, CommandToolSpec>? overrides = null) =>
                new(
                    CommandBuffer: buffer,
                    CursorPosition: buffer.Length,
                    Shell: CompletionShellKind.PowerShell7,
                    SessionId: "sess-m3",
                    WorkspaceId: "ws-m3",
                    TerminalCwd: tempDir,
                    ActiveProjectId: projectId,
                    ActiveProjectRoot: tempDir,
                    VerificationProjectId: null,
                    ContextGeneration: 1,
                    Mode: CompletionSurfaceMode.NativeShell,
                    MaxItems: 20,
                    RuntimeToolOverrides: overrides,
                    EnableCommandKnowledge: true,
                    IncludeWorkspaceContext: true,
                    EnableContextualRanking: true);

            // Baseline: "workctl " subcommands before any reviewed preference
            StructuredCompletionResult baseline = svc.Complete(MakeReq("workctl "));
            StructuredCompletionCandidate baseContext = Assert.Single(baseline.Candidates, c => c.InsertText == "context");
            Assert.Equal(0.0, baseContext.Breakdown.LearningBoost);

            // 1. PendingReview -> 0.0 boost
            ReviewedLearningCandidate? cand = store.ProposeCandidateForReview("workctl context", CompletionSurfaceMode.NativeShell.ToString(), projectScope: "proj-alpha");
            Assert.NotNull(cand);
            Assert.Equal(LearningReviewState.PendingReview, cand!.State);
            StructuredCompletionResult pendingRes = svc.Complete(MakeReq("workctl "));
            Assert.Equal(0.0, Assert.Single(pendingRes.Candidates, c => c.InsertText == "context").Breakdown.LearningBoost);

            // 2. Explicitly Approved -> bounded +4.0 tie-breaker boost in matching project
            Assert.True(store.SetCandidateReviewState(cand.CandidateId, LearningReviewState.Approved, "Operator approved"));
            StructuredCompletionResult approvedRes = svc.Complete(MakeReq("workctl ", projectId: "proj-alpha"));
            StructuredCompletionCandidate boostedContext = Assert.Single(approvedRes.Candidates, c => c.InsertText == "context");
            Assert.Equal(4.0, boostedContext.Breakdown.LearningBoost);
            Assert.Equal(baseContext.Score + 4.0, boostedContext.Score, 2);

            // 3. Different project -> 0.0 boost (project-scoped isolation)
            StructuredCompletionResult otherProjRes = svc.Complete(MakeReq("workctl ", projectId: "proj-beta"));
            Assert.Equal(0.0, Assert.Single(otherProjRes.Candidates, c => c.InsertText == "context").Breakdown.LearningBoost);

            // 4. Learning disabled -> 0.0 boost even when Approved
            store.Enabled = false;
            StructuredCompletionResult disabledRes = svc.Complete(MakeReq("workctl ", projectId: "proj-alpha"));
            Assert.Equal(0.0, Assert.Single(disabledRes.Candidates, c => c.InsertText == "context").Breakdown.LearningBoost);
            store.Enabled = true;

            // 5. Rejected -> 0.0 boost immediately
            Assert.True(store.SetCandidateReviewState(cand.CandidateId, LearningReviewState.Rejected, "Revoked"));
            StructuredCompletionResult rejectedRes = svc.Complete(MakeReq("workctl ", projectId: "proj-alpha"));
            Assert.Equal(0.0, Assert.Single(rejectedRes.Candidates, c => c.InsertText == "context").Breakdown.LearningBoost);

            // 6. Unavailable tool MUST be abstained from actionable completion candidates (R8.2A.1) and never receive boost
            ReviewedLearningCandidate? unavailCand = store.ProposeCandidateForReview("ulvo", CompletionSurfaceMode.NativeShell.ToString(), projectScope: "proj-alpha");
            Assert.NotNull(unavailCand);
            Assert.True(store.SetCandidateReviewState(unavailCand!.CandidateId, LearningReviewState.Approved));
            CommandToolSpec ulvoSpec = CommandKnowledgeCatalog.FindTool("ulvo")!;
            var unavailOverrides = new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase)
            {
                ["ulvo"] = ulvoSpec with { Availability = CommandAvailabilityState.Unavailable }
            };
            StructuredCompletionResult unavailRes = svc.Complete(MakeReq("ul", projectId: "proj-alpha", overrides: unavailOverrides));
            Assert.DoesNotContain(unavailRes.Candidates, c => c.ToolId == "ulvo");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // =========================================================================
    // MINOR: Failure Status Hint Lifecycle Transitions
    // =========================================================================

    [Fact]
    public void Minor_FailureStatusHintTracker_ClearsOnSuccessCwdChangePaneSwitchCloseAndDismiss()
    {
        var tracker = new FailureStatusHintTracker();

        static CommandOutcomeAssessment MakeAssessment(string outcomeId, string sessionId, long gen, bool success)
        {
            var outcome = new CommandOutcomeRecord(
                OutcomeId: outcomeId,
                SessionId: sessionId,
                WorkspaceId: "ws-1",
                ProjectId: "proj-1",
                ContextGeneration: gen,
                LifecycleState: CommandLifecycleState.Completed,
                ObservedCommandCategory: "dotnet",
                KnownCatalogCommandId: "dotnet build",
                StartedAtUtc: DateTimeOffset.UtcNow.AddSeconds(-1),
                CompletedAtUtc: DateTimeOffset.UtcNow,
                ElapsedMs: 250,
                ObservedSuccess: success,
                NativeExitCode: success ? 0 : 1,
                PowerShellSucceeded: success,
                NonTerminatingErrorCount: 0,
                WasInterrupted: false,
                ErrorCategory: success ? CommandErrorCategory.None : CommandErrorCategory.DotnetBuildFailure,
                Certainty: DiagnosticCertainty.VerifiedCause,
                Provenance: OutcomeEvidenceProvenance.TerminalOsc133,
                SymptomSummary: success ? "Succeeded" : "Build failed",
                FailureFilePath: null,
                FailureLineNumber: null);
            return new CommandOutcomeAssessment(outcome, success ? "Succeeded" : "Build failed", []);
        }

        // 1. Failure on active pane sets active hint
        bool changed = tracker.HandleOutcomeRecorded("sess-1", "pane-1", "sess-1", MakeAssessment("out-1", "sess-1", 1, false), out string? msg, out bool clear);
        Assert.True(changed);
        Assert.False(clear);
        Assert.NotNull(msg);
        Assert.NotNull(tracker.ActiveHint);

        // 2. Subsequent success on same session clears obsolete failure hint
        changed = tracker.HandleOutcomeRecorded("sess-1", "pane-1", "sess-1", MakeAssessment("out-2", "sess-1", 1, true), out msg, out clear);
        Assert.True(changed);
        Assert.True(clear);
        Assert.Null(tracker.ActiveHint);

        // 3. CWD / context generation change clears obsolete failure hint
        tracker.HandleOutcomeRecorded("sess-1", "pane-1", "sess-1", MakeAssessment("out-3", "sess-1", 1, false), out _, out _);
        Assert.NotNull(tracker.ActiveHint);
        Assert.True(tracker.HandleContextChanged("sess-1", 2));
        Assert.Null(tracker.ActiveHint);

        // 4. Switching to another pane clears previous pane's failure hint
        tracker.HandleOutcomeRecorded("sess-1", "pane-1", "sess-1", MakeAssessment("out-4", "sess-1", 2, false), out _, out _);
        Assert.NotNull(tracker.ActiveHint);
        Assert.True(tracker.HandleActivePaneChanged("sess-2", "pane-2"));
        Assert.Null(tracker.ActiveHint);

        // 5. Closing session clears hint
        tracker.HandleOutcomeRecorded("sess-2", "pane-2", "sess-2", MakeAssessment("out-5", "sess-2", 1, false), out _, out _);
        Assert.True(tracker.HandleSessionClosed("sess-2"));
        Assert.Null(tracker.ActiveHint);

        // 6. Dismissing outcome clears hint and prevents re-display
        tracker.HandleOutcomeRecorded("sess-1", "pane-1", "sess-1", MakeAssessment("out-6", "sess-1", 2, false), out _, out _);
        Assert.True(tracker.DismissOutcome("out-6"));
        Assert.Null(tracker.ActiveHint);
        Assert.False(tracker.HandleOutcomeRecorded("sess-1", "pane-1", "sess-1", MakeAssessment("out-6", "sess-1", 2, false), out _, out _));
    }

    // =========================================================================
    // Recovery-Action Safety Revalidation & Negative-Control Cleanup
    // =========================================================================

    [Fact]
    public void SafetyRevalidation_RecoveryRecommendations_NeverAutoExecuteOrInjectNewlines()
    {
        var input = new CommandOutcomeClassificationInput(
            SessionId: "sess-safe",
            WorkspaceId: "ws-safe",
            ContextGeneration: 3,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: "dotnet build",
            ObservedSuccess: false,
            NativeExitCode: 1,
            PowerShellSucceeded: false,
            NonTerminatingErrorCount: 0,
            WasInterrupted: false,
            TransientEvidenceSnippet: "Program.cs(12,5): error CS1002: ; expected",
            Provenance: OutcomeEvidenceProvenance.TerminalOsc133,
            StartedAtUtc: DateTimeOffset.UtcNow.AddSeconds(-1),
            ElapsedMs: 120,
            ProjectId: "proj-safe",
            ProjectRoot: Path.GetTempPath());

        CommandOutcomeAssessment assessment = CommandOutcomeIntelligence.Assess(input);
        Assert.All(assessment.Recommendations, rec =>
        {
            Assert.False(rec.AutoExecute);
            Assert.NotEqual(CommandRiskLevel.Destructive, rec.Risk);
            if (!string.IsNullOrEmpty(rec.InsertCommand))
            {
                Assert.DoesNotContain("\r", rec.InsertCommand, StringComparison.Ordinal);
                Assert.DoesNotContain("\n", rec.InsertCommand, StringComparison.Ordinal);
            }
        });
    }
}
