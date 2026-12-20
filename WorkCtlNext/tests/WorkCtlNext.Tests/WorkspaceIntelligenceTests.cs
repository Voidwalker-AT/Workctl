using System.Text.Json;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Workspace;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class WorkspaceIntelligenceTests
{
    private static string CreateTempWorkspaceRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_ws_intel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void SetupSyntheticWorkspace(string root, out string wsJsonPath, out string regProjDir, out string unregProjDir, out string nestedProjDir)
    {
        regProjDir = Path.Combine(root, "Active", "AlphaApp");
        unregProjDir = Path.Combine(root, "Experiments", "BetaLab");
        nestedProjDir = Path.Combine(regProjDir, "subprojects", "GammaTool");
        string missingProjDir = Path.Combine(root, "Active", "MissingApp");
        string auditsDir = Path.Combine(root, "Audits", "WorkCtl");
        string excludedDir = Path.Combine(regProjDir, "node_modules", "left-pad");

        Directory.CreateDirectory(regProjDir);
        Directory.CreateDirectory(Path.Combine(regProjDir, ".git"));
        Directory.CreateDirectory(Path.Combine(regProjDir, ".ulvo"));
        Directory.CreateDirectory(Path.Combine(regProjDir, "docs"));
        Directory.CreateDirectory(unregProjDir);
        Directory.CreateDirectory(nestedProjDir);
        Directory.CreateDirectory(auditsDir);
        Directory.CreateDirectory(excludedDir);

        File.WriteAllText(Path.Combine(regProjDir, ".git", "HEAD"), "ref: refs/heads/feat/alpha\n");
        File.WriteAllText(Path.Combine(regProjDir, ".ulvo", "manifest.toml"), "python = \"3.12\"\nmanager = \"ulvo\"\n");
        File.WriteAllText(Path.Combine(regProjDir, "pyproject.toml"), "[project]\nname = \"alpha-app\"\n");
        File.WriteAllText(Path.Combine(regProjDir, "README.md"), "# AlphaApp Overview\nCore service.\n");
        File.WriteAllText(Path.Combine(regProjDir, "docs", "ARCHITECTURE.md"), "# Alpha Architecture\n");
        File.WriteAllText(Path.Combine(regProjDir, ".env"), "SECRET_API_KEY=do_not_index\n");
        File.WriteAllText(Path.Combine(regProjDir, "private_key.pem"), "-----BEGIN PRIVATE KEY-----\n");
        File.WriteAllText(Path.Combine(excludedDir, "package.json"), "{\"name\":\"excluded\"}");

        File.WriteAllText(Path.Combine(unregProjDir, "Cargo.toml"), "[package]\nname = \"beta-lab\"\n");
        File.WriteAllText(Path.Combine(nestedProjDir, "package.json"), "{\"name\":\"gamma-tool\"}");
        File.WriteAllText(Path.Combine(auditsDir, "WorkCtl_Sample_Evidence.zip"), "PK-dummy");

        wsJsonPath = Path.Combine(root, "workspace.json");
        var wsJson = new
        {
            projects = new object[]
            {
                new
                {
                    id = "alpha-app",
                    name = "AlphaApp",
                    category = "active",
                    path = regProjDir,
                    actions = new Dictionary<string, string> { ["test"] = "pytest -q" }
                },
                new
                {
                    id = "missing-app",
                    name = "MissingApp",
                    category = "active",
                    path = missingProjDir
                }
            }
        };
        File.WriteAllText(wsJsonPath, JsonSerializer.Serialize(wsJson));
    }

    [Fact]
    public void Discovery_ClassifiesRegisteredUnregisteredMissing_AndExcludesSecretsAndNodeModules()
    {
        string root = CreateTempWorkspaceRoot();
        try
        {
            SetupSyntheticWorkspace(root, out string wsJson, out string regProjDir, out string unregProjDir, out _);

            var engine = new WorkspaceDiscoveryEngine();
            WorkspaceIndexSnapshot snap = engine.Discover([root], wsJson, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(WorkspaceIndexState.Ready, snap.State);
            Assert.Contains(snap.Records, r => r.EntityType == WorkspaceEntityType.Project && r.ProjectId == "alpha-app" && r.RegistrationStatus == ProjectRegistrationStatus.Registered);
            Assert.Contains(snap.Records, r => r.EntityType == WorkspaceEntityType.Project && r.ProjectId == "missing-app" && r.RegistrationStatus == ProjectRegistrationStatus.Missing);
            Assert.Contains(snap.Records, r => r.EntityType == WorkspaceEntityType.Project && r.Path.Equals(unregProjDir, StringComparison.OrdinalIgnoreCase) && r.RegistrationStatus == ProjectRegistrationStatus.Unregistered);
            Assert.Contains(snap.Records, r => r.EntityType == WorkspaceEntityType.RuntimeBinding && r.Provider == "ulvo" && r.ProjectId == "alpha-app");
            Assert.Contains(snap.Records, r => r.EntityType == WorkspaceEntityType.Repository && r.SourceRevision == "feat/alpha");
            Assert.Contains(snap.Records, r => r.EntityType == WorkspaceEntityType.RegisteredAction && r.ProjectId == "alpha-app");
            Assert.Contains(snap.Records, r => r.EntityType == WorkspaceEntityType.AuditEvidence && r.DisplayName == "WorkCtl_Sample_Evidence.zip");

            // Sensitive files and excluded directories MUST NEVER be indexed
            Assert.DoesNotContain(snap.Records, r => r.Path.Contains(".env", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(snap.Records, r => r.Path.Contains("private_key.pem", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(snap.Records, r => r.Path.Contains("node_modules", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ContextResolver_HandlesNestedRoots_DuplicateProjectNames_AndScopedRag()
    {
        string root = CreateTempWorkspaceRoot();
        try
        {
            SetupSyntheticWorkspace(root, out string wsJson, out string regProjDir, out _, out string nestedProjDir);
            // Add a second project with duplicate display name "AlphaApp" in another directory
            string dupDir = Path.Combine(root, "Research", "AlphaApp");
            Directory.CreateDirectory(dupDir);
            File.WriteAllText(Path.Combine(dupDir, "go.mod"), "module dup\n");

            var engine = new WorkspaceDiscoveryEngine();
            WorkspaceIndexSnapshot snap = engine.Discover([root], wsJson, cancellationToken: TestContext.Current.CancellationToken);

            // Nested project root resolves to GammaTool (longest prefix), not parent AlphaApp
            WorkspaceContextResolution nestedRes = WorkspaceContextResolver.ResolvePath(snap, Path.Combine(nestedProjDir, "package.json"));
            Assert.NotNull(nestedRes.Project);
            Assert.Equal("GammaTool", nestedRes.Project!.DisplayName);

            // Parent project resolves to AlphaApp with ULVO binding and Git branch
            WorkspaceContextResolution alphaRes = WorkspaceContextResolver.ResolvePath(snap, Path.Combine(regProjDir, "README.md"));
            Assert.NotNull(alphaRes.Project);
            Assert.Equal("alpha-app", alphaRes.Project!.ProjectId);
            Assert.NotNull(alphaRes.RuntimeBinding);
            Assert.Equal("ulvo", alphaRes.RuntimeBinding!.Provider);
            Assert.Equal("feat/alpha", alphaRes.Repository?.SourceRevision);

            // Duplicate name surfaces explicit ambiguity; exact project ID resolves unambiguously
            var (byName, isAmbiguous, candidates) = WorkspaceContextResolver.ResolveProjectByNameOrId(snap, "AlphaApp");
            Assert.Null(byName);
            Assert.True(isAmbiguous);
            Assert.True(candidates.Count >= 2);

            var (byId, isIdAmbiguous, _) = WorkspaceContextResolver.ResolveProjectByNameOrId(snap, "alpha-app");
            Assert.NotNull(byId);
            Assert.False(isIdAmbiguous);

            // Scoped RAG search does not mix unrelated projects
            IReadOnlyList<WorkspaceSearchHit> scopedHits = WorkspaceContextResolver.Search(snap, "Cargo.toml", scopeProjectId: "alpha-app");
            Assert.Empty(scopedHits);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void IndexStore_PersistsRecoversCorruptedIndex_AndClearsOnlyDerivedFile()
    {
        string root = CreateTempWorkspaceRoot();
        string indexPath = Path.Combine(root, "derived", "workspace_index.json");
        try
        {
            SetupSyntheticWorkspace(root, out string wsJson, out string regProjDir, out _, out _);
            var engine = new WorkspaceDiscoveryEngine();
            var store = new WorkspaceKnowledgeIndexStore(indexPath);

            WorkspaceIndexSnapshot snap = engine.Discover([root], wsJson, indexPath, TestContext.Current.CancellationToken);
            store.Save(snap);
            Assert.True(File.Exists(indexPath));

            WorkspaceIndexLoadResult loaded = store.Load([root]);
            Assert.True(loaded.LoadedFromDisk);
            Assert.False(loaded.WasCorruptedAndQuarantined);
            Assert.Equal(snap.Records.Count, loaded.Snapshot.Records.Count);

            // Corrupt index -> must quarantine and recover cleanly without crashing
            File.WriteAllText(indexPath, "{corrupted json!!!");
            WorkspaceIndexLoadResult recovered = store.Load([root]);
            Assert.False(recovered.LoadedFromDisk);
            Assert.True(recovered.WasCorruptedAndQuarantined);
            Assert.Equal(WorkspaceIndexState.Stale, recovered.Snapshot.State);
            Assert.NotNull(recovered.QuarantinePath);
            Assert.True(File.Exists(recovered.QuarantinePath!));

            // Rebuild & ClearDerivedIndex -> must delete ONLY index file, never projects/source
            store.Save(snap);
            Assert.True(store.ClearDerivedIndex());
            Assert.False(File.Exists(indexPath));
            Assert.True(Directory.Exists(regProjDir));
            Assert.True(File.Exists(wsJson));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WatcherService_HandlesDynamicCreateModifyDeleteRename_AndOverflowReconciliation()
    {
        string root = CreateTempWorkspaceRoot();
        string indexPath = Path.Combine(root, "derived", "workspace_index.json");
        try
        {
            SetupSyntheticWorkspace(root, out string wsJson, out string regProjDir, out _, out _);
            var store = new WorkspaceKnowledgeIndexStore(indexPath);
            using var watcher = new WorkspaceWatcherService([root], store, wsctlWorkspaceJsonPath: wsJson, debounceMs: 50);

            WorkspaceIndexSnapshot initial = watcher.ReconcileNow(TestContext.Current.CancellationToken);
            Assert.Equal(WorkspaceIndexState.Ready, initial.State);

            // Create new documentation file + modify git branch -> reconcile reflects both
            string newDoc = Path.Combine(regProjDir, "docs", "RUNBOOK.md");
            File.WriteAllText(newDoc, "# Alpha Runbook\n");
            File.WriteAllText(Path.Combine(regProjDir, ".git", "HEAD"), "ref: refs/heads/feat/alpha-v2\n");

            // Simulate watcher overflow -> bounded reconciliation recovers cleanly
            watcher.SimulateOrHandleWatcherOverflow();
            watcher.FlushPendingEvents();

            WorkspaceIndexSnapshot updated = watcher.CurrentSnapshot;
            Assert.Equal(WorkspaceIndexState.Ready, updated.State);
            Assert.True(watcher.OverflowCount >= 1);
            Assert.Contains(updated.Records, r => r.Path.Equals(newDoc, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(updated.Records, r => r.EntityType == WorkspaceEntityType.Repository && r.SourceRevision == "feat/alpha-v2");

            // Delete file -> reconcile removes stale record
            File.Delete(newDoc);
            WorkspaceIndexSnapshot afterDelete = watcher.ReconcileNow(TestContext.Current.CancellationToken);
            Assert.DoesNotContain(afterDelete.Records, r => r.Path.Equals(newDoc, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AssistantAndToolDispatcher_AnswerWorkspaceQuestions_WithExplicitFreshnessAndBounds()
    {
        string root = CreateTempWorkspaceRoot();
        try
        {
            SetupSyntheticWorkspace(root, out string wsJson, out string regProjDir, out _, out _);
            WorkspaceIndexSnapshot snap = new WorkspaceDiscoveryEngine().Discover([root], wsJson, cancellationToken: TestContext.Current.CancellationToken);

            var ctx = new WorkstationContextSnapshot(
                ShellProfile: "PowerShell",
                WorkingDirectory: regProjDir,
                SelectedFilePath: null,
                SelectedFileExtension: null,
                SelectedFileSizeBytes: null,
                SelectedFileExcludedForPrivacy: false,
                DetectedProjectName: "AlphaApp",
                DetectedProjectCategory: "active",
                AvailableTools: ["pwsh", "git", "ulvo", "utavo"],
                NearbyProjectMarkers: ["pyproject.toml"],
                DetectedProjectId: "alpha-app",
                DetectedProjectRoot: regProjDir);

            AssistantResponse whereResp = DeterministicWorkCtlAdvisor.Answer("Where is this project?", ctx, snap);
            Assert.Equal("GroundedWorkspaceKnowledge", whereResp.AnswerSource);
            Assert.Contains("AlphaApp", whereResp.Answer);

            AssistantResponse runtimeResp = DeterministicWorkCtlAdvisor.Answer("Which runtime does this project use?", ctx, snap);
            Assert.Equal("GroundedWorkspaceKnowledge", runtimeResp.AnswerSource);
            Assert.Contains("ulvo", runtimeResp.Answer, StringComparison.OrdinalIgnoreCase);

            AssistantResponse auditResp = DeterministicWorkCtlAdvisor.Answer("Find the latest WorkCtl audit evidence", ctx, snap);
            Assert.Equal("GroundedWorkspaceKnowledge", auditResp.AnswerSource);
            Assert.Contains("WorkCtl_Sample_Evidence.zip", auditResp.Answer);

            // Read-only workspace tools succeed; unknown mutation tools remain rejected
            AssistantToolCallResult wsStatus = AssistantToolDispatcher.ExecuteReadOnly(new("workspace_index_status"), ctx, workspaceIndex: snap);
            Assert.True(wsStatus.Allowed && wsStatus.Succeeded);
            Assert.Contains("State=Ready", wsStatus.Summary);

            AssistantToolCallResult blockedTool = AssistantToolDispatcher.ExecuteReadOnly(new("workspace_delete_project"), ctx, workspaceIndex: snap);
            Assert.False(blockedTool.Allowed);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExclusionPolicy_BlocksTraversalLoops_AndOutOfRootEscape()
    {
        string root = CreateTempWorkspaceRoot();
        string outside = CreateTempWorkspaceRoot();
        try
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Assert.True(WorkspaceExclusionPolicy.IsSafeDirectoryToTraverse(root, [root], visited));
            // Visiting same canonical directory twice must return false (loop prevention)
            Assert.False(WorkspaceExclusionPolicy.IsSafeDirectoryToTraverse(root, [root], visited));
            // Subpath check rejects outside directory
            Assert.False(WorkspaceExclusionPolicy.IsSubPathOf(outside, root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void SharedIndexService_ReusesFreshPersistedIndex_RecoversCorruption_HandlesUnavailableRoot_AndInvalidatesOnSettingsChange()
    {
        string root = CreateTempWorkspaceRoot();
        string indexPath = Path.Combine(root, "derived", "workspace_index.json");
        try
        {
            SetupSyntheticWorkspace(root, out string wsJson, out string regProjDir, out _, out _);
            var settings = new WorkspaceIntelligenceSettings
            {
                ManagedRoots = [root],
                StaleThresholdSeconds = 300,
                MaxIndexedFileSizeKb = 256
            };
            var service = new WorkspaceKnowledgeService(new WorkspaceKnowledgeIndexStore(indexPath));
            CancellationToken ct = TestContext.Current.CancellationToken;

            // 1. Missing index -> InitialDiscovery (Generation 1)
            WorkspaceSnapshotResult first = service.GetOrReconcileSnapshot(settings, root, wsJson, regProjDir, cancellationToken: ct);
            Assert.Equal("InitialDiscovery", first.Source);
            Assert.False(first.WasReusedFromDisk);
            Assert.Equal(1, first.Snapshot.Generation);

            // 2. Second query with live .git/HEAD branch update -> reuses persisted index (DiscoveryMs == 0) + targeted live branch verification
            File.WriteAllText(Path.Combine(regProjDir, ".git", "HEAD"), "ref: refs/heads/feat/live-verified\n");
            WorkspaceSnapshotResult second = service.GetOrReconcileSnapshot(settings, root, wsJson, regProjDir, cancellationToken: ct);
            Assert.Equal("PersistedIndex", second.Source);
            Assert.True(second.WasReusedFromDisk);
            Assert.Equal(0, second.DiscoveryMs);
            WorkspaceContextResolution liveRes = WorkspaceContextResolver.ResolvePath(second.Snapshot, regProjDir);
            Assert.Equal("feat/live-verified", liveRes.Repository?.SourceRevision);

            // 3. Settings change -> invalidates fingerprint and reconciles new generation
            settings.MaxIndexedFileSizeKb = 128;
            WorkspaceSnapshotResult changed = service.GetOrReconcileSnapshot(settings, root, wsJson, regProjDir, cancellationToken: ct);
            Assert.Equal("ReconciledSettingsChange", changed.Source);
            Assert.True(changed.SettingsChanged);
            Assert.True(changed.Snapshot.Generation > first.Snapshot.Generation);

            // 4. Unavailable root -> reported cleanly with Partial state
            string missingRoot = Path.Combine(root, "NonExistentDriveRoot");
            settings.ManagedRoots = [root, missingRoot];
            WorkspaceSnapshotResult partial = service.GetOrReconcileSnapshot(settings, root, wsJson, regProjDir, cancellationToken: ct);
            Assert.Single(partial.UnavailableRoots);
            Assert.Equal(WorkspaceIndexState.Partial, partial.Snapshot.State);

            // 5. Corrupted index -> quarantined and rebuilt automatically
            File.WriteAllText(indexPath, "{corrupt_json_payload!!!");
            settings.ManagedRoots = [root];
            WorkspaceSnapshotResult recovered = service.GetOrReconcileSnapshot(settings, root, wsJson, regProjDir, cancellationToken: ct);
            Assert.Equal("RecoveredFromCorruption", recovered.Source);
            Assert.True(recovered.WasRecoveredFromCorruption);
            Assert.Equal(WorkspaceIndexState.Ready, recovered.Snapshot.State);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IndexStore_ConcurrentReadersWriters_AndStaleGenerationProtection()
    {
        string root = CreateTempWorkspaceRoot();
        string indexPath = Path.Combine(root, "derived", "workspace_index.json");
        try
        {
            SetupSyntheticWorkspace(root, out string wsJson, out _, out _, out _);
            var store = new WorkspaceKnowledgeIndexStore(indexPath);
            WorkspaceIndexSnapshot baseSnap = new WorkspaceDiscoveryEngine().Discover([root], wsJson, indexPath, TestContext.Current.CancellationToken);

            WorkspaceIndexSaveResult r1 = store.Save(baseSnap);
            Assert.True(r1.Saved);
            Assert.Equal(1, r1.EffectiveGeneration);

            // Advance to generation 2
            WorkspaceIndexSaveResult r2 = store.Save(baseSnap with { Generation = r1.EffectiveGeneration }, expectedGeneration: 1);
            Assert.True(r2.Saved);
            Assert.Equal(2, r2.EffectiveGeneration);

            // Stale writer expecting generation 1 must be prevented from overwriting generation 2
            WorkspaceIndexSaveResult stale = store.Save(baseSnap with { Generation = 1 }, expectedGeneration: 1);
            Assert.False(stale.Saved);
            Assert.True(stale.StaleOverwritePrevented);
            Assert.Equal(2, stale.EffectiveGeneration);

            // Concurrent readers and writers must produce zero corruption or partial reads
            Task[] tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            {
                if (i % 2 == 0)
                {
                    WorkspaceIndexSaveResult sr = store.Save(baseSnap with { Generation = 2 + i }, forceOverwrite: true);
                    Assert.True(sr.Saved);
                }
                else
                {
                    WorkspaceIndexLoadResult lr = store.Load([root]);
                    Assert.False(lr.WasCorruptedAndQuarantined);
                    Assert.True(lr.LoadedFromDisk);
                }
            }, TestContext.Current.CancellationToken)).ToArray();

            await Task.WhenAll(tasks);

            WorkspaceIndexLoadResult finalLoad = store.Load([root]);
            Assert.True(finalLoad.LoadedFromDisk);
            Assert.False(finalLoad.WasCorruptedAndQuarantined);
            Assert.True(finalLoad.Snapshot.Generation >= 2);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Assistant_RuntimeProviderCorrectness_GuardsUlvo_HandlesNonUlvo_Unknown_Unavailable_Multiple_AndStale()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string projPath = @"E:\Synthetic\ProjA";
        var projRec = new WorkspaceKnowledgeRecord(
            WorkspaceEntityType.Project, "project:proja", "ProjA", "wsctl", projPath, "wsctl",
            now, now, KnowledgeFreshness.Fresh, "available", ProjectId: "proja", RegistrationStatus: ProjectRegistrationStatus.Registered);

        WorkstationContextSnapshot MakeCtx(string[] tools) => new(
            ShellProfile: "PowerShell",
            WorkingDirectory: projPath,
            SelectedFilePath: null,
            SelectedFileExtension: null,
            SelectedFileSizeBytes: null,
            SelectedFileExcludedForPrivacy: false,
            DetectedProjectName: "ProjA",
            DetectedProjectCategory: "active",
            AvailableTools: tools,
            NearbyProjectMarkers: [],
            DetectedProjectId: "proja",
            DetectedProjectRoot: projPath);

        // 1. ULVO runtime + ulvo available -> suggests verified 'ulvo inspect . --json'
        var ulvoRb = new WorkspaceKnowledgeRecord(
            WorkspaceEntityType.RuntimeBinding, "runtime:ulvo:proja", "ULVO Env", ".ulvo/manifest.toml", projPath, "ulvo",
            now, now, KnowledgeFreshness.Fresh, "available", ProjectId: "proja", Summary: "ULVO Python 3.13");
        var snapUlvo = new WorkspaceIndexSnapshot(1, now, now, WorkspaceIndexState.Ready, [@"E:\Synthetic"], [projRec, ulvoRb]);
        AssistantResponse ulvoOk = DeterministicWorkCtlAdvisor.Answer("Which runtime does this project use?", MakeCtx(["ulvo", "pwsh"]), snapUlvo);
        Assert.Equal("ulvo inspect . --json", ulvoOk.SuggestedCommand);

        // 2. ULVO runtime + ulvo UNAVAILABLE -> MUST NOT suggest 'ulvo inspect . --json'
        AssistantResponse ulvoMissing = DeterministicWorkCtlAdvisor.Answer("Which runtime does this project use?", MakeCtx(["pwsh"]), snapUlvo);
        Assert.Null(ulvoMissing.SuggestedCommand);
        Assert.Contains("unavailable", ulvoMissing.Answer, StringComparison.OrdinalIgnoreCase);

        // 3. Non-ULVO runtime (dotnet) -> MUST NOT suggest 'ulvo inspect . --json', suggests 'dotnet --info'
        var dotnetRb = new WorkspaceKnowledgeRecord(
            WorkspaceEntityType.RuntimeBinding, "runtime:dotnet:proja", ".NET 10", "global.json", projPath, "dotnet",
            now, now, KnowledgeFreshness.Fresh, "available", ProjectId: "proja", Summary: ".NET SDK 10.0");
        var snapDotnet = new WorkspaceIndexSnapshot(1, now, now, WorkspaceIndexState.Ready, [@"E:\Synthetic"], [projRec, dotnetRb]);
        AssistantResponse dotnetResp = DeterministicWorkCtlAdvisor.Answer("Which runtime does this project use?", MakeCtx(["dotnet", "ulvo"]), snapDotnet);
        Assert.Equal("dotnet --info", dotnetResp.SuggestedCommand);
        Assert.DoesNotContain("ulvo inspect", dotnetResp.Answer, StringComparison.OrdinalIgnoreCase);

        // 4. Unknown provider -> explicit unsupported guidance, no invented command
        var unknownRb = new WorkspaceKnowledgeRecord(
            WorkspaceEntityType.RuntimeBinding, "runtime:custom:proja", "CustomRT", "custom.toml", projPath, "my-custom-rt",
            now, now, KnowledgeFreshness.Fresh, "available", ProjectId: "proja", Summary: "Custom runtime");
        var snapUnknown = new WorkspaceIndexSnapshot(1, now, now, WorkspaceIndexState.Ready, [@"E:\Synthetic"], [projRec, unknownRb]);
        AssistantResponse unknownResp = DeterministicWorkCtlAdvisor.Answer("Which runtime does this project use?", MakeCtx(["ulvo", "dotnet"]), snapUnknown);
        Assert.Null(unknownResp.SuggestedCommand);
        Assert.Contains("no verified", unknownResp.Answer, StringComparison.OrdinalIgnoreCase);

        // 5. Missing runtime binding -> explicit no-binding response, no command
        var snapNone = new WorkspaceIndexSnapshot(1, now, now, WorkspaceIndexState.Ready, [@"E:\Synthetic"], [projRec]);
        AssistantResponse noneResp = DeterministicWorkCtlAdvisor.Answer("Which runtime does this project use?", MakeCtx(["ulvo"]), snapNone);
        Assert.Null(noneResp.SuggestedCommand);
        Assert.Contains("No runtime binding", noneResp.Answer, StringComparison.OrdinalIgnoreCase);

        // 6. Multiple runtime bindings -> explicit ClarificationRequested, no arbitrary choice
        var snapMulti = new WorkspaceIndexSnapshot(1, now, now, WorkspaceIndexState.Ready, [@"E:\Synthetic"], [projRec, ulvoRb, dotnetRb]);
        AssistantResponse multiResp = DeterministicWorkCtlAdvisor.Answer("Which runtime does this project use?", MakeCtx(["ulvo", "dotnet"]), snapMulti);
        Assert.Equal("ClarificationRequested", multiResp.AnswerSource);
        Assert.Null(multiResp.SuggestedCommand);

        // 7. Stale runtime metadata -> warns explicitly
        var snapStale = new WorkspaceIndexSnapshot(1, now, now.AddHours(-2), WorkspaceIndexState.Stale, [@"E:\Synthetic"], [projRec, ulvoRb with { Freshness = KnowledgeFreshness.Stale }]);
        AssistantResponse staleResp = DeterministicWorkCtlAdvisor.Answer("Which runtime does this project use?", MakeCtx(["ulvo"]), snapStale);
        Assert.Contains("stale", staleResp.Answer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ContextResolution_AndAssistant_SurfaceExplicitAmbiguity_WithoutArbitrarySelection()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string sharedPath = @"E:\Synthetic\SameDir";
        var p1 = new WorkspaceKnowledgeRecord(
            WorkspaceEntityType.Project, "project:p1", "ProjOne", "wsctl", sharedPath, "wsctl",
            now, now, KnowledgeFreshness.Fresh, "available", ProjectId: "p1", RegistrationStatus: ProjectRegistrationStatus.Registered);
        var p2 = new WorkspaceKnowledgeRecord(
            WorkspaceEntityType.Project, "project:p2", "ProjTwo", "wsctl", sharedPath, "wsctl",
            now, now, KnowledgeFreshness.Fresh, "available", ProjectId: "p2", RegistrationStatus: ProjectRegistrationStatus.Registered);

        var snap = new WorkspaceIndexSnapshot(1, now, now, WorkspaceIndexState.Ready, [@"E:\Synthetic"], [p1, p2]);
        WorkspaceContextResolution res = WorkspaceContextResolver.ResolvePath(snap, sharedPath);
        Assert.True(res.IsAmbiguous);
        Assert.Null(res.Project);
        Assert.NotNull(res.AmbiguityReason);
        Assert.Equal(2, res.CandidateProjects.Count);

        var ctx = new WorkstationContextSnapshot(
            "PowerShell", sharedPath, null, null, null, false, null, null, ["pwsh"], []);
        AssistantResponse resp = DeterministicWorkCtlAdvisor.Answer("Where is this project?", ctx, snap);
        Assert.Equal("ClarificationRequested", resp.AnswerSource);
        Assert.Null(resp.SuggestedCommand);
        Assert.Contains("ambiguous", resp.Answer, StringComparison.OrdinalIgnoreCase);

        AssistantToolCallResult toolRes = AssistantToolDispatcher.ExecuteReadOnly(new("workspace_context"), ctx, workspaceIndex: snap);
        Assert.True(toolRes.Succeeded);
        Assert.Contains("AMBIGUOUS:", toolRes.Summary);
    }

    [Fact]
    public void SettingsValidation_ClampsBounds_AndMandatorySecurityExclusionsCannotBeCleared()
    {
        var badSettings = new WorkCtlSettings();
        badSettings.Workspace.MaxIndexedFileSizeKb = -10;
        badSettings.Workspace.WatcherDebounceMs = 0;
        badSettings.Workspace.StaleThresholdSeconds = 99999;
        badSettings.Workspace.MaxResultLimit = 500;
        badSettings.Workspace.MaxPendingWatcherEvents = 1;
        badSettings.Workspace.ContentIndexingPolicy = "IndexEverythingUnsafe";

        SettingsValidationResult val = WorkCtlSettingsValidator.Validate(badSettings);
        Assert.False(val.IsValid);
        Assert.Contains(val.Errors, e => e.Field == "Workspace.MaxIndexedFileSizeKb");
        Assert.Contains(val.Errors, e => e.Field == "Workspace.WatcherDebounceMs");
        Assert.Contains(val.Errors, e => e.Field == "Workspace.StaleThresholdSeconds");
        Assert.Contains(val.Errors, e => e.Field == "Workspace.MaxResultLimit");
        Assert.Contains(val.Errors, e => e.Field == "Workspace.MaxPendingWatcherEvents");
        Assert.Contains(val.Errors, e => e.Field == "Workspace.ContentIndexingPolicy");

        var warnings = new List<string>();
        badSettings.Workspace.NormalizeInPlace(warnings);
        Assert.Equal(WorkspaceIntelligenceSettings.MinIndexedFileSizeKb, badSettings.Workspace.MaxIndexedFileSizeKb);
        Assert.Equal(WorkspaceIntelligenceSettings.MinWatcherDebounceMs, badSettings.Workspace.WatcherDebounceMs);
        Assert.Equal(WorkspaceIntelligenceSettings.MaxStaleThresholdSeconds, badSettings.Workspace.StaleThresholdSeconds);
        Assert.Equal(WorkspaceIntelligenceSettings.MaxAllowedResultLimit, badSettings.Workspace.MaxResultLimit);
        Assert.Equal(WorkspaceIntelligenceSettings.MinPendingWatcherEvents, badSettings.Workspace.MaxPendingWatcherEvents);
        Assert.Equal("ApprovedDocsAndManifests", badSettings.Workspace.ContentIndexingPolicy);
        Assert.True(warnings.Count >= 6);

        // User clears configurable ExcludedDirectories -> mandatory security exclusions MUST still hold
        badSettings.Workspace.ExcludedDirectories = [];
        WorkspaceExclusionPolicy policy = WorkspaceExclusionPolicy.FromSettings(badSettings.Workspace);
        Assert.True(policy.IsExcludedDirectoryName(".git"));
        Assert.True(policy.IsExcludedDirectoryName("vault"));
        Assert.True(policy.IsExcludedDirectoryName(".ulvo-vault"));
        Assert.True(policy.IsExcludedDirectoryName(".env"));
        Assert.True(policy.IsExcludedDirectoryName(".ssh"));
        Assert.True(policy.IsSensitiveFile(@"E:\Workspace\Proj\.env.local"));
        Assert.True(policy.IsSensitiveFile(@"E:\Workspace\Proj\id_rsa"));
        Assert.True(policy.IsSensitiveFile(@"E:\Workspace\Proj\cert.pem"));
    }

    [Fact]
    public async Task AgentCli_WorkspaceContext_EnforcesOutputCaps_ReusesIndex_AndRejectsInvalidLimits()
    {
        string root = CreateTempWorkspaceRoot();
        string indexPath = Path.Combine(root, "derived", "cli_ws_index.json");
        string? prevIndexEnv = Environment.GetEnvironmentVariable("WORKCTL_WORKSPACE_INDEX_PATH");
        try
        {
            SetupSyntheticWorkspace(root, out string wsJson, out string regProjDir, out _, out _);
            // Add 12 declared actions to alpha-app in workspace.json to test strict output capping
            var actions = Enumerable.Range(1, 12).ToDictionary(i => $"act{i}", i => $"echo action {i}");
            var wsObj = new
            {
                projects = new object[]
                {
                    new { id = "alpha-app", name = "AlphaApp", path = regProjDir, category = "active", actions }
                }
            };
            File.WriteAllText(wsJson, JsonSerializer.Serialize(wsObj));
            Environment.SetEnvironmentVariable("WORKCTL_WORKSPACE_INDEX_PATH", indexPath);

            var cfg = new WorkctlPathsConfig(root, Path.Combine(root, "wsctl.ps1"), "", "", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            var dispatcher = new CapabilityDispatcher(cfg, new ProcessRunner(), policyMode: DispatcherPolicyMode.ReadOnly);

            // 1. Invalid negative, zero, and excessive limits must fail with INVALID_ARGUMENTS (exit 2)
            foreach (int badLimit in new[] { -1, 0, 999 })
            {
                DispatchOutcome bad = await dispatcher.DispatchAsync(
                    new CapabilityInvocationRequest("workspace.context", Caller: CallerSurface.AgentCli, TargetPath: regProjDir, Limit: badLimit),
                    TestContext.Current.CancellationToken);
                Assert.Equal(2, bad.ExitCode);
                Assert.False(bad.Envelope.Ok);
                Assert.Equal("INVALID_ARGUMENTS", bad.Envelope.Error?.Code);
            }

            // 2. First call with --limit 3 -> InitialDiscovery, declaredActions capped to 3 with total=12 & truncated=true
            DispatchOutcome first = await dispatcher.DispatchAsync(
                new CapabilityInvocationRequest("workspace.context", Caller: CallerSurface.AgentCli, TargetPath: regProjDir, Limit: 3),
                TestContext.Current.CancellationToken);
            Assert.Equal(0, first.ExitCode);
            Assert.True(first.Envelope.Ok);
            string json1 = JsonSerializer.Serialize(first.Envelope.Data);
            using JsonDocument doc1 = JsonDocument.Parse(json1);
            Assert.Equal("InitialDiscovery", doc1.RootElement.GetProperty("indexSource").GetString());
            Assert.False(doc1.RootElement.GetProperty("wasReusedFromDisk").GetBoolean());
            Assert.Equal(3, doc1.RootElement.GetProperty("declaredActions").GetArrayLength());
            Assert.Equal(12, doc1.RootElement.GetProperty("counts").GetProperty("totalDeclaredActions").GetInt32());
            Assert.True(doc1.RootElement.GetProperty("counts").GetProperty("truncated").GetBoolean());

            // 3. Second call -> MUST reuse persisted index (wasReusedFromDisk == true, indexSource == PersistedIndex)
            DispatchOutcome second = await dispatcher.DispatchAsync(
                new CapabilityInvocationRequest("workspace.context", Caller: CallerSurface.AgentCli, TargetPath: regProjDir, Limit: 3),
                TestContext.Current.CancellationToken);
            Assert.Equal(0, second.ExitCode);
            string json2 = JsonSerializer.Serialize(second.Envelope.Data);
            using JsonDocument doc2 = JsonDocument.Parse(json2);
            Assert.Equal("PersistedIndex", doc2.RootElement.GetProperty("indexSource").GetString());
            Assert.True(doc2.RootElement.GetProperty("wasReusedFromDisk").GetBoolean());
        }
        finally
        {
            Environment.SetEnvironmentVariable("WORKCTL_WORKSPACE_INDEX_PATH", prevIndexEnv);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
