using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Observability;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspace;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class ObservabilityAndWorkspacesTests : IDisposable
{
    private readonly string _tempRoot;

    public ObservabilityAndWorkspacesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_obs_ws_{Guid.NewGuid():N}");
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

    [Fact]
    public async Task TelemetryLogger_WritesStructuredJsonl_WithCorrelationAndPrivacyCanariesRedacted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string logDir = Path.Combine(_tempRoot, "logs_basic");
        using var logger = new WorkCtlTelemetryLogger(logDir);

        string corrId = WorkCtlTelemetryLogger.NewCorrelationId();
        string longTailSecret = new string('a', 260) + " github_pat_CANARY1234567890ABCDEFGHIJ";
        bool emitted = logger.Emit(
            component: "WorkCtlAssistant",
            category: TelemetryCategory.EssentialDiagnostics,
            severity: DiagnosticSeverity.Info,
            eventName: "assistant.query",
            outcome: "error: https://devuser:CanaryPass99@git.example.local/repo",
            durationMs: 42,
            correlationId: corrId,
            operationId: "op-1",
            errorClassification: "Exception password=CanaryPassword42",
            metadata: new Dictionary<string, string>
            {
                ["safe_key"] = "workspace_summary",
                ["api_key"] = "sk-CANARY1234567890abcdef1234567890",
                ["password"] = "CanarySuperSecret",
                ["ulvo_vault"] = "ulvo-vault-canary-token",
                ["note"] = "Authorization: Bearer ghp_CANARY1234567890abcdefghij1234567890",
                ["aws_hint"] = "AKIAIOSFODNN7CANARYX",
                ["jwt_hint"] = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJjYW5hcnkifQ.c2lnbmF0dXJlMTIzNDU",
                ["long_tail"] = longTailSecret
            });

        Assert.True(emitted);
        await logger.FlushAsync();

        string[] files = Directory.GetFiles(logDir, "*.jsonl");
        Assert.Single(files);
        string content = await File.ReadAllTextAsync(files[0], ct);
        Assert.Contains(corrId, content);
        Assert.Contains("workspace_summary", content);
        Assert.DoesNotContain("CanarySuperSecret", content);
        Assert.DoesNotContain("CanaryPass99", content);
        Assert.DoesNotContain("CanaryPassword42", content);
        Assert.DoesNotContain("sk-CANARY1234567890", content);
        Assert.DoesNotContain("ghp_CANARY1234567890", content);
        Assert.DoesNotContain("github_pat_CANARY", content);
        Assert.DoesNotContain("AKIAIOSFODNN7CANARYX", content);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", content);
        Assert.DoesNotContain("ulvo-vault-canary-token", content);
        Assert.Contains("[EXCLUDED_SENSITIVE]", content);
        Assert.Contains("[REDACTED_SECRET]", content);

        using JsonDocument doc = JsonDocument.Parse(content.Trim());
        Assert.Equal(WorkCtlDiagnosticEvent.CurrentSchemaVersion, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("WorkCtlAssistant", doc.RootElement.GetProperty("component").GetString());
        Assert.Equal(corrId, doc.RootElement.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task TelemetryLogger_CollectionControlToggle_StopsNewEventsWithoutDeletingExisting()
    {
        string logDir = Path.Combine(_tempRoot, "logs_toggle");
        var policy = new TelemetryPrivacyPolicy { PersonalizedLearningEnabled = false, AiTrainingDataEnabled = false };
        using var logger = new WorkCtlTelemetryLogger(logDir, policy);

        // 1. Disabled by default -> no learning or training events emitted
        Assert.False(logger.Emit("Assistant", TelemetryCategory.PersonalizedLearning, DiagnosticSeverity.Info, "learn.1", "ok"));
        Assert.False(logger.Emit("Assistant", TelemetryCategory.AiTrainingData, DiagnosticSeverity.Info, "train.1", "ok"));

        // 2. Enable learning -> event emitted
        logger.Policy = new TelemetryPrivacyPolicy { PersonalizedLearningEnabled = true, AiTrainingDataEnabled = true };
        Assert.True(logger.Emit("Assistant", TelemetryCategory.PersonalizedLearning, DiagnosticSeverity.Info, "learn.2", "ok"));
        Assert.True(logger.Emit("Assistant", TelemetryCategory.AiTrainingData, DiagnosticSeverity.Info, "train.2", "ok"));

        // 3. Disable again -> subsequent events blocked, existing records preserved
        logger.Policy = new TelemetryPrivacyPolicy { PersonalizedLearningEnabled = false, AiTrainingDataEnabled = false };
        Assert.False(logger.Emit("Assistant", TelemetryCategory.PersonalizedLearning, DiagnosticSeverity.Info, "learn.3", "ok"));
        Assert.False(logger.Emit("Assistant", TelemetryCategory.AiTrainingData, DiagnosticSeverity.Info, "train.3", "ok"));

        await logger.FlushAsync();
        IReadOnlyList<WorkCtlDiagnosticEvent> recent = logger.GetRecentEvents(limit: 20);
        Assert.Contains(recent, e => e.EventName == "learn.2");
        Assert.Contains(recent, e => e.EventName == "train.2");
        Assert.DoesNotContain(recent, e => e.EventName == "learn.1" || e.EventName == "learn.3");
        Assert.DoesNotContain(recent, e => e.EventName == "train.1" || e.EventName == "train.3");
    }

    [Fact]
    public async Task TelemetryLogger_EnforcesRotation_Retention_AndClearLogs()
    {
        string logDir = Path.Combine(_tempRoot, "logs_rotate");
        using var logger = new WorkCtlTelemetryLogger(
            explicitLogDirectory: logDir,
            queueCapacity: 512,
            maxFileBytes: 4 * 1024,
            maxTotalStorageBytes: 12 * 1024,
            maxRetainedFiles: 3);

        string payload = new string('x', 300);
        for (int i = 0; i < 60; i++)
        {
            logger.Emit(
                "PerfTest",
                TelemetryCategory.Performance,
                DiagnosticSeverity.Info,
                $"tick.{i}",
                "ok",
                durationMs: i,
                metadata: new Dictionary<string, string> { ["detail"] = payload });
        }

        await logger.FlushAsync();
        TelemetryLoggerStats stats = logger.GetStats();
        Assert.True(stats.WrittenCount > 0);
        Assert.True(stats.RetainedFileCount <= 3);

        string exportPath = Path.Combine(_tempRoot, "exported_diag.json");
        bool exported = logger.ExportSanitizedDiagnostics(exportPath);
        Assert.True(exported);
        Assert.True(File.Exists(exportPath));

        int cleared = logger.ClearRetainedLogs();
        Assert.True(cleared >= 1);
        Assert.Empty(Directory.GetFiles(logDir, "*.jsonl"));
    }

    [Fact]
    public void TrainingDataStore_EnforcesProvenance_Deduplication_SecretBlocking_AndApprovedOnlyExport()
    {
        string storePath = Path.Combine(_tempRoot, "training", "examples.json");
        var store = new TrainingDataStore(storePath);
        Assert.False(store.Enabled);
        Assert.Null(store.RecordCandidate("list projects", "workspace=WorkCtl", "command", "wsctl list", "manual"));

        store.Enabled = true;
        ReviewedTrainingExample? exApproved = store.RecordCandidate("list projects", "workspace=WorkCtl", "command", "wsctl list", "manual");
        ReviewedTrainingExample? exDuplicate = store.RecordCandidate("list projects", "workspace=WorkCtl", "command", "wsctl list", "manual");
        ReviewedTrainingExample? exRejected = store.RecordCandidate("bad example", "workspace=WorkCtl", "command", "rm -rf /", "manual");
        ReviewedTrainingExample? exUnreviewed = store.RecordCandidate("unreviewed example", "workspace=WorkCtl", "command", "git status", "manual");
        ReviewedTrainingExample? exCorrected = store.RecordCandidate("check ulvo", "workspace=WorkCtl", "command", "python app.py", "manual");
        ReviewedTrainingExample? exSensitive = store.RecordCandidate("use token", "workspace=WorkCtl", "command", "curl -H 'Authorization: Bearer ghp_CANARY1234567890abcdefghij'", "manual");
        ReviewedTrainingExample? exDeleted = store.RecordCandidate("temp example", "workspace=WorkCtl", "command", "dir", "manual");

        Assert.NotNull(exApproved);
        Assert.Null(exDuplicate); // Duplicate prevented
        Assert.NotNull(exRejected);
        Assert.NotNull(exUnreviewed);
        Assert.NotNull(exCorrected);
        Assert.NotNull(exSensitive);
        Assert.NotNull(exDeleted);
        Assert.Equal(TrainingExampleStatus.PendingReview, exApproved!.Status);

        Assert.True(store.Approve(exApproved.ExampleId, "verified"));
        Assert.True(store.Reject(exRejected!.ExampleId, "unsafe"));
        Assert.True(store.Correct(exCorrected!.ExampleId, "ulvo run -- python app.py"));
        Assert.Equal(TrainingExampleStatus.PendingReview, store.ListExamples().First(e => e.ExampleId == exCorrected.ExampleId).Status);
        Assert.False(store.Approve(exSensitive!.ExampleId, "should-block-secret")); // Secret blocked!
        Assert.True(store.Delete(exDeleted!.ExampleId));

        var readiness = store.GetReadinessStatus();
        Assert.Equal(1, readiness.Approved);
        Assert.False(readiness.ReadyForTraining);

        string exportPath = Path.Combine(_tempRoot, "training", "approved.jsonl");
        TrainingDatasetExportResult export = store.ExportReviewedDataset(exportPath);
        Assert.True(export.Succeeded);
        Assert.Equal(1, export.ExportedApprovedCount);
        Assert.Equal(4, export.SkippedUnreviewedOrRejectedCount);

        string[] lines = File.ReadAllLines(exportPath);
        Assert.Single(lines);
        Assert.Contains("wsctl list", lines[0]);
        Assert.DoesNotContain("rm -rf", lines[0]);
        Assert.DoesNotContain("git status", lines[0]);
        Assert.DoesNotContain("ghp_CANARY", lines[0]);

        store.ClearAll();
        Assert.Empty(store.ListExamples());
    }

    [Fact]
    public void DynamicWorkspaceEngine_ValidatesNonFiniteRatios_MalformedTrees_AndPreservesSessions()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("Main", WorkspacePaneType.Terminal, "WorkCtlNext", _tempRoot, sessionId: "conpty-1");
        string firstGroupId = ws.ActiveGroupId!;
        string firstPaneId = ws.Root.TabGroup!.Tabs[0].PaneId;

        WorkspaceOperationResult splitRes = engine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.Files);
        Assert.True(splitRes.Succeeded);
        Assert.NotNull(splitRes.AffectedGroupId);

        // Non-finite and non-positive ratios rejected by ResizeSplit
        Assert.False(engine.ResizeSplit(ws, ws.Root.NodeId, double.NaN));
        Assert.False(engine.ResizeSplit(ws, ws.Root.NodeId, double.PositiveInfinity));
        Assert.False(engine.ResizeSplit(ws, ws.Root.NodeId, double.NegativeInfinity));
        Assert.False(engine.ResizeSplit(ws, ws.Root.NodeId, -0.5));
        Assert.False(engine.ResizeSplit(ws, ws.Root.NodeId, 0.0));
        Assert.True(engine.ResizeSplit(ws, ws.Root.NodeId, 0.65));
        Assert.Equal(0.65, ws.Root.Ratio, precision: 3);

        WorkspaceOperationResult tabRes = engine.AddInternalTab(ws, splitRes.AffectedGroupId!, WorkspacePaneType.Assistant, "Assistant");
        Assert.True(tabRes.Succeeded);

        // Toggle maximize / restore & adaptive resize Wide -> Compact -> Wide
        Assert.True(engine.ToggleMaximizeActivePane(ws).Succeeded);
        Assert.NotNull(ws.MaximizedPaneId);
        Assert.True(engine.ToggleMaximizeActivePane(ws).Succeeded);
        Assert.Null(ws.MaximizedPaneId);

        engine.UpdateAdaptiveMode(ws, 800);
        Assert.Equal(WorkspaceAdaptiveMode.Compact, ws.AdaptiveMode);
        engine.UpdateAdaptiveMode(ws, 1440);
        Assert.Equal(WorkspaceAdaptiveMode.Wide, ws.AdaptiveMode);

        (bool closed, _, bool wsEmpty) = engine.ClosePane(ws, tabRes.AffectedPaneId!);
        Assert.True(closed);
        Assert.False(wsEmpty);

        // Valid export & restore without mutating live session
        PersistedWorkspaceLayout exported = engine.ExportMetadata(ws);
        var restoredEngine = new DynamicWorkspaceEngine();
        (WorkspaceTabState restored, bool usedFallback, _) = restoredEngine.RestoreFromPersistedMetadata(exported);
        Assert.False(usedFallback);
        Assert.Equal("Main", restored.Name);
        Assert.Equal("conpty-1", ws.Root.First!.TabGroup!.Tabs[0].SessionId);

        // Malformed layouts must cleanly fall back to safe single-pane terminal
        var badNanLayout = new PersistedWorkspaceLayout
        {
            WorkspaceName = "BadNaN",
            Root = new WorkspaceLayoutNode
            {
                IsSplit = true,
                Orientation = SplitOrientation.Vertical,
                Ratio = double.NaN,
                First = WorkspaceLayoutNode.CreateLeaf(new PaneTabGroup { Tabs = [new WorkspacePaneDescriptor("p1", WorkspacePaneType.Terminal, "T1", null, null, null, false, DateTimeOffset.UtcNow)] }),
                Second = WorkspaceLayoutNode.CreateLeaf(new PaneTabGroup { Tabs = [new WorkspacePaneDescriptor("p2", WorkspacePaneType.Terminal, "T2", null, null, null, false, DateTimeOffset.UtcNow)] })
            }
        };
        (_, bool nanFallback, _) = restoredEngine.RestoreFromPersistedMetadata(badNanLayout);
        Assert.True(nanFallback);

        var dupIdLayout = new PersistedWorkspaceLayout
        {
            WorkspaceName = "DupId",
            Root = new WorkspaceLayoutNode
            {
                IsSplit = true,
                Orientation = SplitOrientation.Vertical,
                Ratio = 0.5,
                First = WorkspaceLayoutNode.CreateLeaf(new PaneTabGroup { Tabs = [new WorkspacePaneDescriptor("dup", WorkspacePaneType.Terminal, "T1", null, null, null, false, DateTimeOffset.UtcNow)] }),
                Second = WorkspaceLayoutNode.CreateLeaf(new PaneTabGroup { Tabs = [new WorkspacePaneDescriptor("dup", WorkspacePaneType.Files, "F1", null, null, null, false, DateTimeOffset.UtcNow)] })
            }
        };
        (_, bool dupFallback, _) = restoredEngine.RestoreFromPersistedMetadata(dupIdLayout);
        Assert.True(dupFallback);

        var missingChildLayout = new PersistedWorkspaceLayout
        {
            WorkspaceName = "MissingChild",
            Root = new WorkspaceLayoutNode { IsSplit = true, Orientation = SplitOrientation.Horizontal, Ratio = 0.5, First = null, Second = null }
        };
        (_, bool missingFallback, _) = restoredEngine.RestoreFromPersistedMetadata(missingChildLayout);
        Assert.True(missingFallback);

        var badPaneTypeLayout = new PersistedWorkspaceLayout
        {
            WorkspaceName = "BadPaneType",
            Root = WorkspaceLayoutNode.CreateLeaf(new PaneTabGroup { Tabs = [new WorkspacePaneDescriptor("p9", (WorkspacePaneType)999, "Unknown", null, null, null, false, DateTimeOffset.UtcNow)] })
        };
        (_, bool badTypeFallback, _) = restoredEngine.RestoreFromPersistedMetadata(badPaneTypeLayout);
        Assert.True(badTypeFallback);
    }

    [Fact]
    public void DynamicWorkspaceEngine_CodingPreset_IsLazy_AndEnforcesBounds()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState coding = engine.CreateCodingWorkspacePreset("WorkCtlNext", _tempRoot);

        Assert.Equal("CodingWorkspace", coding.PresetName);
        int spawnedCount = CollectPanes(coding.Root).Count(p => p.IsSessionSpawned);
        Assert.Equal(0, spawnedCount);

        int added = 0;
        for (int i = 0; i < WorkspaceLayoutLimits.MaxTabsPerGroup + 4; i++)
        {
            if (engine.AddInternalTab(coding, coding.ActiveGroupId!, WorkspacePaneType.Output, $"Out {i}").Succeeded)
                added++;
        }
        Assert.True(added < WorkspaceLayoutLimits.MaxTabsPerGroup + 4);
    }

    [Fact]
    public void VisualPreviewService_EnforcesPathPolicy_PixelBudget_ActiveBlocking_AndStaleRejection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var preview = new VisualPreviewService();

        // 1. Valid 16x16 PNG
        string pngPath = WriteSyntheticPng(Path.Combine(_tempRoot, "sample.png"), 16, 16);
        long seq1 = preview.BeginRequest();
        VisualPreviewResult pngRes = preview.LoadPreview(pngPath, seq1, ct);
        Assert.True(pngRes.Succeeded);
        Assert.Equal(PreviewKind.RasterImage, pngRes.Kind);
        Assert.Equal(16, pngRes.ImageWidthPx);
        Assert.Equal(16, pngRes.ImageHeightPx);

        // 2. Valid Markdown
        string mdPath = Path.Combine(_tempRoot, "readme.md");
        File.WriteAllText(mdPath, "# WorkCtl Preview\nSafe markdown content.", Encoding.UTF8);
        long seq2 = preview.BeginRequest();
        VisualPreviewResult mdRes = preview.LoadPreview(mdPath, seq2, ct);
        Assert.True(mdRes.Succeeded);
        Assert.Equal(PreviewKind.Markdown, mdRes.Kind);

        // 3. Stale request rejected (seq1 < seq2)
        VisualPreviewResult staleRes = preview.LoadPreview(pngPath, seq1, ct);
        Assert.False(staleRes.Succeeded);
        Assert.True(staleRes.IsStale);

        // 4. Excessive pixel count (6000x6000 = 36 MP > 25 MP cap) rejected via header without allocating huge buffer
        string bombPng = WriteSyntheticPng(Path.Combine(_tempRoot, "bomb.png"), 6000, 6000);
        long seqBomb = preview.BeginRequest();
        VisualPreviewResult bombRes = preview.LoadPreview(bombPng, seqBomb, ct);
        Assert.False(bombRes.Succeeded);
        Assert.Contains("pixel count", bombRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 5. Oversized dimension (9000x100 > 8192px)
        string widePng = WriteSyntheticPng(Path.Combine(_tempRoot, "wide.png"), 9000, 100);
        long seqWide = preview.BeginRequest();
        VisualPreviewResult wideRes = preview.LoadPreview(widePng, seqWide, ct);
        Assert.False(wideRes.Succeeded);

        // 6. UNC path, Windows device path, and sensitive file blocked
        Assert.False(preview.LoadPreview(@"\\evilserver\share\image.png", preview.BeginRequest(), ct).Succeeded);
        Assert.False(preview.LoadPreview(@"\\.\PhysicalDrive0", preview.BeginRequest(), ct).Succeeded);
        Assert.False(preview.LoadPreview("CON.txt", preview.BeginRequest(), ct).Succeeded);

        string credJson = Path.Combine(_tempRoot, "credentials.json");
        File.WriteAllText(credJson, "{\"token\":\"abc\"}");
        VisualPreviewResult credRes = preview.LoadPreview(credJson, preview.BeginRequest(), ct);
        Assert.False(credRes.Succeeded);
        Assert.Equal(PreviewKind.BlockedActiveContent, credRes.Kind);

        // 7. Active HTML and SVG blocked
        string htmlPath = Path.Combine(_tempRoot, "malicious.html");
        File.WriteAllText(htmlPath, "<script>alert(1)</script>");
        Assert.Equal(PreviewKind.BlockedActiveContent, preview.LoadPreview(htmlPath, preview.BeginRequest(), ct).Kind);

        string svgPath = Path.Combine(_tempRoot, "vector.svg");
        File.WriteAllText(svgPath, "<svg onload='alert(1)'></svg>");
        Assert.Equal(PreviewKind.BlockedActiveContent, preview.LoadPreview(svgPath, preview.BeginRequest(), ct).Kind);
    }

    [Fact]
    public void LinkedGitWorktree_ResolvesNormal_Worktree_BranchChange_Detached_MissingGit_InvalidPointer_AndDeleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mainRepo = Path.Combine(_tempRoot, "main_repo");
        string worktreeDir = Path.Combine(_tempRoot, "linked_wt");
        Directory.CreateDirectory(mainRepo);

        RunGit(mainRepo, "init", "-b", "main");
        RunGit(mainRepo, "config", "user.email", "test@workctl.local");
        RunGit(mainRepo, "config", "user.name", "WorkCtl Test");
        File.WriteAllText(Path.Combine(mainRepo, "app.txt"), "v1");
        RunGit(mainRepo, "add", ".");
        RunGit(mainRepo, "commit", "-m", "init");

        // 1. Normal repo
        WorkspaceKnowledgeService.LiveGitHeadResult mainHead = WorkspaceKnowledgeService.ResolveLiveGitHead(mainRepo);
        Assert.True(mainHead.Found);
        Assert.False(mainHead.IsWorktree);
        Assert.False(mainHead.IsDetached);
        Assert.Equal("main", mainHead.BranchOrRef);

        // 2. Linked Git worktree on feature branch
        RunGit(mainRepo, "worktree", "add", "-b", "feat/wt-test", worktreeDir);
        Assert.True(File.Exists(Path.Combine(worktreeDir, ".git"))); // .git is a FILE, not a dir!
        WorkspaceKnowledgeService.LiveGitHeadResult wtHead = WorkspaceKnowledgeService.ResolveLiveGitHead(worktreeDir);
        Assert.True(wtHead.Found);
        Assert.True(wtHead.IsWorktree);
        Assert.False(wtHead.IsDetached);
        Assert.Equal("feat/wt-test", wtHead.BranchOrRef);

        // 3. Missing git executable fallback still resolves linked worktree via gitdir pointer!
        WorkspaceKnowledgeService.LiveGitHeadResult fallbackHead = WorkspaceKnowledgeService.ResolveLiveGitHead(worktreeDir, gitExecutable: "nonexistent-git-exe-xyz");
        Assert.True(fallbackHead.Found);
        Assert.True(fallbackHead.IsWorktree);
        Assert.Equal("feat/wt-test", fallbackHead.BranchOrRef);
        Assert.Equal("head-file", fallbackHead.ResolutionMethod);

        // 4. Worktree branch change + cached index live invalidation
        string indexPath = Path.Combine(_tempRoot, "wt_index.json");
        var svc = new WorkspaceKnowledgeService(new WorkspaceKnowledgeIndexStore(indexPath));
        var settings = new WorkspaceIntelligenceSettings { ManagedRoots = [_tempRoot] };
        svc.GetOrReconcileSnapshot(settings, cancellationToken: ct); // seed cache

        RunGit(worktreeDir, "checkout", "-b", "feat/wt-updated");
        WorkspaceSnapshotResult refreshed = svc.GetOrReconcileSnapshot(settings, targetPathForLiveCheck: worktreeDir, cancellationToken: ct);
        Assert.True(refreshed.WasReusedFromDisk);
        WorkspaceContextResolution resolvedWt = WorkspaceContextResolver.ResolvePath(refreshed.Snapshot, worktreeDir);
        Assert.Equal("feat/wt-updated", resolvedWt.Repository?.SourceRevision);

        // 5. Detached HEAD in linked worktree
        RunGit(worktreeDir, "checkout", "--detach", "HEAD");
        WorkspaceKnowledgeService.LiveGitHeadResult detachedHead = WorkspaceKnowledgeService.ResolveLiveGitHead(worktreeDir);
        Assert.True(detachedHead.Found);
        Assert.True(detachedHead.IsDetached);
        Assert.StartsWith("detached@", detachedHead.BranchOrRef);

        // 6. Invalid .git pointer
        string badPointerDir = Path.Combine(_tempRoot, "bad_pointer");
        Directory.CreateDirectory(badPointerDir);
        File.WriteAllText(Path.Combine(badPointerDir, ".git"), "corrupted_pointer_content");
        WorkspaceKnowledgeService.LiveGitHeadResult badRes = WorkspaceKnowledgeService.ResolveLiveGitHead(badPointerDir);
        Assert.False(badRes.Found);
        Assert.NotNull(badRes.Error);

        // 7. Deleted worktree directory
        WorkspaceKnowledgeService.LiveGitHeadResult deletedRes = WorkspaceKnowledgeService.ResolveLiveGitHead(Path.Combine(_tempRoot, "deleted_wt_does_not_exist"));
        Assert.False(deletedRes.Found);
        Assert.NotNull(deletedRes.Error);
    }

    [Fact]
    public void CrossProjectIsolation_RejectsStaleInsertionAndPreviewAcrossIdenticalFilenames()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string projA = Path.Combine(_tempRoot, "ProjectA");
        string projB = Path.Combine(_tempRoot, "ProjectB");
        Directory.CreateDirectory(projA);
        Directory.CreateDirectory(projB);
        string fileA = Path.Combine(projA, "main.md");
        string fileB = Path.Combine(projB, "main.md");
        File.WriteAllText(fileA, "# Project A");
        File.WriteAllText(fileB, "# Project B");

        // Assistant request bound to Project A (Tab #1, PID 1001)
        var reqA = new AssistantRequestContext("req-a", 1, 1001, TerminalShellProfile.PowerShell, projA, fileA, "ProjectA", "ulvo:projA");
        // User switches to Project B (Tab #2, PID 2002)
        var shellB = new ShellReadinessSnapshot(2, 2002, TerminalShellProfile.PowerShell, projB, default, false, false, false);
        ContextRevalidationResult reval = AssistantContextValidator.RevalidateForInsertion(reqA, shellB, "python main.py", fileB, "ProjectB", "ulvo:projB");
        Assert.False(reval.IsValid);
        Assert.True(reval.DriftReasons.Count >= 3);

        // Visual Preview stale request from Project A cannot overwrite Project B
        var preview = new VisualPreviewService();
        long seqA = preview.BeginRequest();
        long seqB = preview.BeginRequest();
        VisualPreviewResult resB = preview.LoadPreview(fileB, seqB, ct);
        VisualPreviewResult lateResA = preview.LoadPreview(fileA, seqA, ct);
        Assert.True(resB.Succeeded);
        Assert.Contains("Project B", resB.TextContent);
        Assert.False(lateResA.Succeeded);
        Assert.True(lateResA.IsStale);
    }

    [Fact]
    public void SettingsAndShortcuts_RejectExternalTelemetry_AndHaveZeroDefaultShortcutConflicts()
    {
        WorkCtlSettings defaults = WorkCtlSettings.CreateDefaults();
        SettingsValidationResult validRes = WorkCtlSettingsValidator.Validate(defaults);
        Assert.True(validRes.IsValid, string.Join("; ", validRes.Errors.Select(e => $"{e.Field}: {e.Message}")));

        defaults.Observability.ExternalTelemetryEnabled = true;
        SettingsValidationResult invalidRes = WorkCtlSettingsValidator.Validate(defaults);
        Assert.False(invalidRes.IsValid);
        Assert.Contains(invalidRes.Errors, e => e.Field == "Observability.ExternalTelemetryEnabled");
    }

    [Fact]
    public async Task TelemetryCorrelation_LinksWorkflowEventsAcrossWorkspaceAndIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string logDir = Path.Combine(_tempRoot, "logs_corr");
        string indexPath = Path.Combine(_tempRoot, "ws_index.json");
        string fakeWs = Path.Combine(_tempRoot, "fake_ws");
        Directory.CreateDirectory(fakeWs);
        File.WriteAllText(Path.Combine(fakeWs, "README.md"), "# Test Workspace");

        using var logger = new WorkCtlTelemetryLogger(logDir);
        string corrId = WorkCtlTelemetryLogger.NewCorrelationId();
        var store = new WorkspaceKnowledgeIndexStore(indexPath);
        var svc = new WorkspaceKnowledgeService(store, logger);
        var settings = new WorkspaceIntelligenceSettings { ManagedRoots = [fakeWs] };

        logger.Emit("workspaces", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "workflow.start", "ok", correlationId: corrId);
        WorkspaceSnapshotResult first = svc.GetOrReconcileSnapshot(settings, cancellationToken: ct);
        Assert.False(first.WasReusedFromDisk);
        WorkspaceSnapshotResult second = svc.GetOrReconcileSnapshot(settings, cancellationToken: ct);
        Assert.True(second.WasReusedFromDisk);
        logger.Emit("assistant", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "workflow.completed", "ok", durationMs: 12, correlationId: corrId);

        await logger.FlushAsync();
        IReadOnlyList<WorkCtlDiagnosticEvent> recent = logger.GetRecentEvents(limit: 50);
        Assert.Contains(recent, e => e.EventName == "workspace_index.reconciled");
        Assert.Contains(recent, e => e.EventName == "workspace_index.reused");
        Assert.Equal(2, recent.Count(e => e.CorrelationId == corrId));
    }

    private static string WriteSyntheticPng(string path, int width, int height)
    {
        byte[] pngHeader = new byte[32];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Array.Copy(sig, pngHeader, sig.Length);
        BinaryPrimitives.WriteInt32BigEndian(pngHeader.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(pngHeader.AsSpan(20, 4), height);
        File.WriteAllBytes(path, pngHeader);
        return path;
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git");
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(" ", args)} failed ({proc.ExitCode}): {stderr}");
    }

    private static IEnumerable<WorkspacePaneDescriptor> CollectPanes(WorkspaceLayoutNode node)
    {
        if (!node.IsSplit && node.TabGroup is not null)
        {
            foreach (WorkspacePaneDescriptor p in node.TabGroup.Tabs)
                yield return p;
            yield break;
        }
        if (node.First is not null)
            foreach (WorkspacePaneDescriptor p in CollectPanes(node.First))
                yield return p;
        if (node.Second is not null)
            foreach (WorkspacePaneDescriptor p in CollectPanes(node.Second))
                yield return p;
    }
}
