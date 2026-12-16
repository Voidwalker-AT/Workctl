using System.Text;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R6_2_UnifiedModuleIntegrationTests : IDisposable
{
    private readonly string _tempRoot;

    public R6_2_UnifiedModuleIntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_r6_2_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    // -------------------------------------------------------------------------
    // F-01: Authoritative Project Context & Context Generation
    // -------------------------------------------------------------------------

    [Fact]
    public void F01_SetWorkspaceProjectContext_AdvancesGeneration_AndPersistsRoot()
    {
        var engine = new DynamicWorkspaceEngine();
        string projA = Path.Combine(_tempRoot, "proj_a");
        string projB = Path.Combine(_tempRoot, "proj_b");
        Directory.CreateDirectory(projA);
        Directory.CreateDirectory(projB);

        WorkspaceTabState ws = engine.CreateCodingWorkspacePreset(projectId: "proj-a", workingDirectory: projA);
        long gen1 = ws.ContextGeneration;
        Assert.Equal("proj-a", ws.ProjectId);

        long gen2 = engine.SetWorkspaceProjectContext(ws, "proj-b", projB);
        Assert.True(gen2 > gen1);
        Assert.Equal("proj-b", ws.ProjectId);
        Assert.Equal(Path.GetFullPath(projB), ws.ProjectRootPath);

        PersistedWorkspaceLayout exported = engine.ExportMetadata(ws);
        Assert.Equal("proj-b", exported.ProjectId);
        Assert.Equal(Path.GetFullPath(projB), exported.ProjectRootPath);

        var engine2 = new DynamicWorkspaceEngine();
        (WorkspaceTabState restored, bool usedFallback, _) = engine2.RestoreFromPersistedMetadata(exported);
        Assert.False(usedFallback);
        Assert.Equal("proj-b", restored.ProjectId);
        Assert.Equal(Path.GetFullPath(projB), restored.ProjectRootPath);
    }

    [Fact]
    public void F01_PaneContextSyncMode_PersistsAndRestores_IndependentAndFollowModes()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateQuadWorkspacePreset(projectId: "proj-a", workingDirectory: _tempRoot);
        WorkspacePaneDescriptor? verPane = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .SelectMany(g => g.Tabs)
            .FirstOrDefault(t => t.PaneType == WorkspacePaneType.Verification);
        Assert.NotNull(verPane);
        Assert.Equal(PaneContextSyncMode.FollowWorkspace, verPane!.ContextSyncMode);

        Assert.True(engine.UpdatePaneMetadata(ws, verPane.PaneId, contextSyncMode: PaneContextSyncMode.Independent));
        PersistedWorkspaceLayout exported = engine.ExportMetadata(ws);

        var engine2 = new DynamicWorkspaceEngine();
        (WorkspaceTabState restored, _, _) = engine2.RestoreFromPersistedMetadata(exported);
        WorkspacePaneDescriptor? restoredVer = DynamicWorkspaceEngine.EnumerateGroups(restored.Root)
            .SelectMany(g => g.Tabs)
            .FirstOrDefault(t => t.PaneType == WorkspacePaneType.Verification);
        Assert.NotNull(restoredVer);
        Assert.Equal(PaneContextSyncMode.Independent, restoredVer!.ContextSyncMode);
    }

    // -------------------------------------------------------------------------
    // F-02: Bound Verification Operations & Scoop Shim Resolution
    // -------------------------------------------------------------------------

    [Fact]
    public void F02_UtavoPlanBinding_MatchesIdentical_AndRejectsEveryMaterialDrift()
    {
        var baseline = new UtavoPlanBinding(
            RealExecutablePath: @"C:\tools\utavo\utavo.exe",
            ProviderVersion: "UTAVO version 1.3.0",
            EffectiveDatabasePath: @"C:\temp\isolated_utavo.db",
            RegisteredProjectId: "11111111-1111-1111-1111-111111111111",
            CanonicalProjectRoot: @"E:\Projects\Alpha",
            ConsolidatedPlanId: "plan-abc-123",
            SelectedSuiteIds: ["pytest_unit"],
            Policy: "strict",
            Seed: 42,
            ContextGeneration: 3,
            ExecutableSha256: "deadbeef0123456789abcdef");

        Assert.True(baseline.Matches(baseline with { }, out string? noErr));
        Assert.Null(noErr);

        // Negative controls: drift in any bound field invalidates the plan
        Assert.False(baseline.Matches(baseline with { RealExecutablePath = @"C:\other\utavo.exe" }, out string? exeErr));
        Assert.Contains("executable", exeErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(baseline.Matches(baseline with { ProviderVersion = "UTAVO version 1.4.0" }, out string? verErr));
        Assert.Contains("version", verErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(baseline.Matches(baseline with { EffectiveDatabasePath = @"C:\temp\other.db" }, out string? dbErr));
        Assert.Contains("database", dbErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(baseline.Matches(baseline with { RegisteredProjectId = "22222222-2222-2222-2222-222222222222" }, out string? projErr));
        Assert.Contains("project", projErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(baseline.Matches(baseline with { CanonicalProjectRoot = @"E:\Projects\Beta" }, out string? rootErr));
        Assert.Contains("root", rootErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(baseline.Matches(baseline with { ContextGeneration = 4 }, out string? genErr));
        Assert.Contains("context", genErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(baseline.Matches(baseline with { SelectedSuiteIds = ["pytest_unit", "integration"] }, out string? suiteErr));
        Assert.Contains("suite", suiteErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void F02_TryResolveScoopShimTarget_ResolvesRealBinaryBehindShim()
    {
        string shimDir = Path.Combine(_tempRoot, "shims");
        string appDir = Path.Combine(_tempRoot, "apps", "utavo");
        Directory.CreateDirectory(shimDir);
        Directory.CreateDirectory(appDir);

        string realExe = Path.Combine(appDir, "utavo.exe");
        string shimExe = Path.Combine(shimDir, "utavo.exe");
        string shimFile = Path.Combine(shimDir, "utavo.shim");
        File.WriteAllText(realExe, "stub");
        File.WriteAllText(shimExe, "shim-stub");
        File.WriteAllText(shimFile, $"path = \"{realExe}\"\nargs = \n");

        string? resolved = UtavoProvider.TryResolveScoopShimTarget(shimExe);
        Assert.Equal(Path.GetFullPath(realExe), resolved);
    }

    // -------------------------------------------------------------------------
    // F-03: Truthful UTAVO v1.3.0 Receipt Parsing & Failure Location Extraction
    // -------------------------------------------------------------------------

    [Fact]
    public void F03_ParseVerifyRunOutput_QualificationOnlyWithNoSuites_DistinguishesTruthfully()
    {
        // Real sanitized UTAVO v1.3.0 qualification-only receipt shape (selected_suite_ids = [])
        const string json = """
        {
          "run_id": "run-qual-001",
          "project_id": "proj-111",
          "project_name": "demo_qual",
          "consolidated_plan_id": "plan-111",
          "approved": true,
          "policy": "standard",
          "seed": 1337,
          "selected_suite_ids": [],
          "verdict": "qualified",
          "qualification_verdict": "qualified",
          "capability_verdict": "pass",
          "l4_verdict": null,
          "l4_run_ids": [],
          "evidence_refs": {
            "l4_evidence_dirs": {}
          }
        }
        """;

        UtavoVerifyReceiptSummary receipt = UtavoVerificationContract.ParseVerifyRunOutput(
            exitCode: 0,
            stdout: json,
            stderr: string.Empty,
            expectedProjectId: "proj-111",
            expectedPlanId: "plan-111",
            canonicalProjectRoot: _tempRoot);

        Assert.True(receipt.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.QualificationPassedNoProjectSuite, receipt.VerdictKind);
        Assert.Equal("Qualification passed. No project suite executed.", receipt.DisplayHeadline);
        Assert.Empty(receipt.SelectedSuiteIds ?? []);
    }

    [Fact]
    public void F03_ParseVerifyRunOutput_RealL4Failure_ParsesObjectEvidenceDirs_AndSafeInProjectFailureLocation()
    {
        string projRoot = Path.Combine(_tempRoot, "py_app");
        string testsDir = Path.Combine(projRoot, "tests");
        string l4Dir = Path.Combine(_tempRoot, "utavo_evidence", "l4_run_777");
        Directory.CreateDirectory(testsDir);
        Directory.CreateDirectory(l4Dir);

        string testFile = Path.Combine(testsDir, "test_math.py");
        File.WriteAllText(testFile, "def test_add():\n    assert 1 + 1 == 3\n");

        // Include both ANSI-colored pytest failure output (as emitted by live UTAVO/pytest) and an out-of-project traversal negative control
        string stdoutLog = Path.Combine(l4Dir, "stdout.log");
        File.WriteAllText(stdoutLog,
            "FAILED tests/test_math.py::test_add - assert 2 == 3\n" +
            "\u001b[1m\u001b[31mtests\\test_math.py\u001b[0m:2: in test_add\n" +
            "../../outside_secret.py:9: AssertionError\n");

        string json = $$"""
        {
          "run_id": "run-l4-fail-001",
          "project_id": "proj-222",
          "project_name": "py_app",
          "consolidated_plan_id": "plan-222",
          "approved": true,
          "policy": "standard",
          "seed": 42,
          "selected_suite_ids": ["pytest_unit"],
          "verdict": "fail",
          "qualification_verdict": "qualified",
          "capability_verdict": "pass",
          "l4_verdict": "fail",
          "l4_run_ids": ["l4-run-777"],
          "evidence_refs": {
            "l4_evidence_dirs": {
              "l4-run-777": "{{l4Dir.Replace("\\", "\\\\")}}"
            }
          }
        }
        """;

        UtavoVerifyReceiptSummary receipt = UtavoVerificationContract.ParseVerifyRunOutput(
            exitCode: 1,
            stdout: json,
            stderr: string.Empty,
            expectedProjectId: "proj-222",
            expectedPlanId: "plan-222",
            canonicalProjectRoot: projRoot);

        Assert.False(receipt.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.ProjectSuiteFailed, receipt.VerdictKind);
        Assert.NotNull(receipt.L4EvidenceDirsByRunId);
        Assert.True(receipt.L4EvidenceDirsByRunId!.ContainsKey("l4-run-777"));
        Assert.NotNull(receipt.FailureLocations);
        Assert.Single(receipt.FailureLocations!);
        Assert.Equal(Path.GetFullPath(testFile), Path.GetFullPath(receipt.FailureLocations![0].FilePath));
        Assert.Equal(2, receipt.FailureLocations[0].LineNumber);
        // Negative control: traversal outside project root must not be included
        Assert.DoesNotContain(receipt.FailureLocations, f => f.FilePath.Contains("outside_secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void F03_ParseVerifyRunOutput_NegativeControls_RejectUnapprovedMismatchedOrL4Error()
    {
        const string l4ErrorJson = """
        {
          "run_id": "run-err-001",
          "project_id": "proj-333",
          "consolidated_plan_id": "plan-333",
          "approved": true,
          "selected_suite_ids": ["pytest_unit"],
          "verdict": "error",
          "l4_verdict": "error",
          "evidence_refs": { "l4_evidence_dirs": {} }
        }
        """;

        UtavoVerifyReceiptSummary errReceipt = UtavoVerificationContract.ParseVerifyRunOutput(
            exitCode: 0, stdout: l4ErrorJson, stderr: string.Empty, expectedProjectId: "proj-333", expectedPlanId: "plan-333");
        Assert.False(errReceipt.Passed);

        const string mismatchedProjectJson = """
        {
          "run_id": "run-wrong-proj",
          "project_id": "proj-OTHER",
          "consolidated_plan_id": "plan-333",
          "approved": true,
          "selected_suite_ids": ["pytest_unit"],
          "verdict": "pass",
          "l4_verdict": "pass",
          "evidence_refs": { "l4_evidence_dirs": {} }
        }
        """;

        UtavoVerifyReceiptSummary mismatchReceipt = UtavoVerificationContract.ParseVerifyRunOutput(
            exitCode: 0, stdout: mismatchedProjectJson, stderr: string.Empty, expectedProjectId: "proj-333", expectedPlanId: "plan-333");
        Assert.False(mismatchReceipt.Passed);
    }

    // -------------------------------------------------------------------------
    // F-05: Neovim Line Jump Launch Plan
    // -------------------------------------------------------------------------

    [Fact]
    public void F05_NeovimBuildLaunchPlan_IncludesTargetLineNumber_AndIgnoresInvalidLine()
    {
        string targetFile = Path.Combine(_tempRoot, "sample.py");
        File.WriteAllText(targetFile, "x = 1\ny = 2\n");

        NeovimLaunchPlan withLine = NeovimEditorService.BuildLaunchPlan(_tempRoot, targetFile, useWorkCtlConfig: false, targetLineNumber: 2);
        if (withLine.Ready)
        {
            int lineIdx = withLine.Arguments.ToList().IndexOf("+2");
            int sepIdx = withLine.Arguments.ToList().IndexOf("--");
            Assert.True(lineIdx >= 0, "Expected +2 argument in Neovim launch plan.");
            Assert.True(sepIdx > lineIdx, "Expected +2 before -- separator.");
        }

        NeovimLaunchPlan invalidLine = NeovimEditorService.BuildLaunchPlan(_tempRoot, targetFile, useWorkCtlConfig: false, targetLineNumber: 0);
        if (invalidLine.Ready)
        {
            Assert.DoesNotContain("+0", invalidLine.Arguments);
        }
    }

    // -------------------------------------------------------------------------
    // F-06: Preserve Working Position Across Focused <-> Quad Preset Switch
    // -------------------------------------------------------------------------

    [Fact]
    public void F06_SwitchWorkspacePresetPreservingPanes_PreservesActiveInternalTab_FocusedRole_AndMaximize()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateCodingWorkspacePreset(projectId: "proj-1", workingDirectory: _tempRoot);

        // Find the Editor group and add a second Editor tab (Editor B) and make Editor B active
        PaneTabGroup editorGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .First(g => g.Tabs.Any(t => t.PaneType == WorkspacePaneType.Editor));
        WorkspacePaneDescriptor editorA = editorGroup.Tabs[0];

        WorkspaceOperationResult addRes = engine.AddInternalTab(ws, editorGroup.GroupId, WorkspacePaneType.Editor, title: "Editor B", workingDirectory: _tempRoot);
        Assert.True(addRes.Succeeded);
        string editorBId = addRes.AffectedPaneId!;

        Assert.True(engine.SwitchInternalTab(ws, editorGroup.GroupId, editorBId).Succeeded);
        Assert.Equal(editorBId, editorGroup.ActivePaneId);

        // Switch Focused -> Quad: Editor B MUST remain active (not silently reset to Editor A), and focused role stays Editor
        WorkspaceOperationResult toQuad = engine.SwitchWorkspacePresetPreservingPanes(ws, "QuadWorkspace");
        Assert.True(toQuad.Succeeded);
        Assert.Equal("QuadWorkspace", ws.PresetName);

        PaneTabGroup quadActiveGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .First(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(editorBId, quadActiveGroup.ActivePaneId);
        Assert.NotEqual(editorA.PaneId, quadActiveGroup.ActivePaneId);

        // Maximize Editor B, then switch Quad -> Focused: maximize state for Editor B stays compatible & preserved
        Assert.True(engine.ToggleMaximizeActivePane(ws).Succeeded);
        Assert.Equal(editorBId, ws.MaximizedPaneId);

        WorkspaceOperationResult toFocused = engine.SwitchWorkspacePresetPreservingPanes(ws, "CodingWorkspace");
        Assert.True(toFocused.Succeeded);
        Assert.Equal("CodingWorkspace", ws.PresetName);
        Assert.Equal(editorBId, ws.MaximizedPaneId);

        PaneTabGroup focusedActiveGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .First(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(editorBId, focusedActiveGroup.ActivePaneId);
    }

    // -------------------------------------------------------------------------
    // F-07: Preview Security, Malformed Image, and RunId Persistence
    // -------------------------------------------------------------------------

    [Fact]
    public void F07_PreviewService_BlocksActiveContent_RejectsMalformedImage_AndPersistsRunId()
    {
        var svc = new VisualPreviewService();

        CancellationToken ct = TestContext.Current.CancellationToken;
        string htmlFile = Path.Combine(_tempRoot, "index.html");
        File.WriteAllText(htmlFile, "<script>alert(1)</script>");
        VisualPreviewResult htmlRes = svc.LoadPreview(htmlFile, svc.BeginRequest(), ct);
        Assert.False(htmlRes.Succeeded);

        string svgFile = Path.Combine(_tempRoot, "icon.svg");
        File.WriteAllText(svgFile, "<svg onload='alert(1)'></svg>");
        VisualPreviewResult svgRes = svc.LoadPreview(svgFile, svc.BeginRequest(), ct);
        Assert.False(svgRes.Succeeded);

        string badPng = Path.Combine(_tempRoot, "corrupt.png");
        File.WriteAllBytes(badPng, Encoding.ASCII.GetBytes("NOT_A_REAL_PNG_HEADER"));
        VisualPreviewResult badPngRes = svc.LoadPreview(badPng, svc.BeginRequest(), ct);
        Assert.False(badPngRes.Succeeded);

        string mdFile = Path.Combine(_tempRoot, "notes.md");
        File.WriteAllText(mdFile, "# Hello WorkCtl R6.2\n");
        VisualPreviewResult mdRes = svc.LoadPreview(mdFile, svc.BeginRequest(), ct);
        Assert.True(mdRes.Succeeded);
        Assert.Equal(PreviewKind.Markdown, mdRes.Kind);
        Assert.Contains("Hello WorkCtl R6.2", mdRes.TextContent);

        // Verify PreviewRunId persists and restores across layout save/load
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateCodingWorkspacePreset(workingDirectory: _tempRoot);
        WorkspacePaneDescriptor? prevPane = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .SelectMany(g => g.Tabs)
            .FirstOrDefault(t => t.PaneType == WorkspacePaneType.VisualPreview);
        Assert.NotNull(prevPane);
        Assert.True(engine.UpdatePaneMetadata(ws, prevPane!.PaneId, targetFilePath: mdFile, previewRunId: "run-ev-999"));

        PersistedWorkspaceLayout exported = engine.ExportMetadata(ws);
        var engine2 = new DynamicWorkspaceEngine();
        (WorkspaceTabState restored, _, _) = engine2.RestoreFromPersistedMetadata(exported);
        WorkspacePaneDescriptor? restoredPrev = DynamicWorkspaceEngine.EnumerateGroups(restored.Root)
            .SelectMany(g => g.Tabs)
            .FirstOrDefault(t => t.PaneType == WorkspacePaneType.VisualPreview);
        Assert.NotNull(restoredPrev);
        Assert.Equal("run-ev-999", restoredPrev!.PreviewRunId);
        Assert.Equal(mdFile, restoredPrev.TargetFilePath);
    }
}
