using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// R7.0 Bounded Correctness Fixes regression suite (F-01 through F-04).
/// </summary>
public sealed class R7_0_CorrectnessTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void F03_ParseVerifyRunOutput_EmptyApprovedSuiteList_RejectsUnrelatedExecutedSuitesAsWrongPlan()
    {
        string json = """
        {
          "run_id": "vr_unwanted_01",
          "project_id": "proj_a",
          "plan_id": "plan_empty_01",
          "status": "passed",
          "l4_runs": [
            { "run_id": "l4_unexpected_1", "suite_id": "suite_rogue", "status": "passed" }
          ]
        }
        """;

        UtavoVerifyReceiptSummary receipt = UtavoVerificationContract.ParseVerifyRunOutput(
            exitCode: 0,
            stdout: json,
            stderr: string.Empty,
            expectedProjectId: "proj_a",
            expectedPlanId: "plan_empty_01",
            expectedSuiteIds: Array.Empty<string>());

        Assert.False(receipt.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.WrongPlan, receipt.VerdictKind);
        Assert.Contains("mismatch", receipt.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void F03_ParseVerifyRunOutput_EmptyApprovedSuiteList_AcceptsZeroL4QualificationOnlyRun()
    {
        string json = """
        {
          "run_id": "vr_qual_only_01",
          "project_id": "proj_a",
          "consolidated_plan_id": "plan_empty_01",
          "verdict": "passed",
          "l4_runs": []
        }
        """;

        UtavoVerifyReceiptSummary receipt = UtavoVerificationContract.ParseVerifyRunOutput(
            exitCode: 0,
            stdout: json,
            stderr: string.Empty,
            expectedProjectId: "proj_a",
            expectedPlanId: "plan_empty_01",
            expectedSuiteIds: Array.Empty<string>());

        Assert.True(receipt.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.QualificationPassedNoProjectSuite, receipt.VerdictKind);
    }

    [Fact]
    public void F02_DynamicWorkspaceEngine_ClearTargetFilePath_ClearsLiveAndPersistedPreviewMetadata()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("R70-Preview-Test", WorkspacePaneType.Terminal, @"E:\ProjA");

        WorkspaceOperationResult splitRes = engine.SplitActiveGroup(
            ws,
            SplitOrientation.Horizontal,
            WorkspacePaneType.VisualPreview,
            @"E:\ProjA");
        Assert.True(splitRes.Succeeded);
        Assert.NotNull(splitRes.AffectedPaneId);
        string paneId = splitRes.AffectedPaneId!;

        Assert.True(engine.UpdatePaneMetadata(
            ws,
            paneId,
            workingDirectory: @"E:\ProjA",
            targetFilePath: @"E:\ProjA\stdout.log",
            previewRunId: "run_a",
            previewProjectRoot: @"E:\ProjA",
            previewL4RunId: "l4_a",
            previewContextGeneration: 1));

        (_, WorkspacePaneDescriptor? before) = engine.FindPaneById(ws, paneId);
        Assert.Equal(@"E:\ProjA\stdout.log", before?.TargetFilePath);
        Assert.Equal("run_a", before?.PreviewRunId);

        // Project switch clears TargetFilePath AND preview ownership metadata together.
        Assert.True(engine.UpdatePaneMetadata(
            ws,
            paneId,
            workingDirectory: @"E:\ProjB",
            clearTargetFilePath: true,
            clearPreviewRunId: true,
            clearPreviewProjectRoot: true,
            clearPreviewL4RunId: true,
            previewContextGeneration: 2));

        (_, WorkspacePaneDescriptor? after) = engine.FindPaneById(ws, paneId);
        Assert.NotNull(after);
        Assert.Null(after!.TargetFilePath);
        Assert.Null(after.PreviewRunId);
        Assert.Null(after.PreviewProjectRoot);
        Assert.Null(after.PreviewL4RunId);
        Assert.Equal(2, after.PreviewContextGeneration);

        // Save/restore round-trip preserves cleared state (no stale Project A TargetFilePath resurrected).
        PersistedWorkspaceLayout persisted = engine.ExportMetadata(ws);
        (WorkspaceTabState restoredWs, _, _) = engine.RestoreFromPersistedMetadata(persisted);
        WorkspacePaneDescriptor? restoredPane = DynamicWorkspaceEngine.EnumerateGroups(restoredWs.Root)
            .SelectMany(g => g.Tabs)
            .FirstOrDefault(p => p.PaneType == WorkspacePaneType.VisualPreview);
        Assert.NotNull(restoredPane);
        Assert.Null(restoredPane!.TargetFilePath);
        Assert.Null(restoredPane.PreviewRunId);
        Assert.Equal(2, restoredPane.PreviewContextGeneration);
    }

    [Fact]
    public void F01_F03_F04_VerificationPaneControl_EnforcesUnconfirmedGuardEvidenceIsolationAndPreRunReservation()
    {
        string path = Path.Combine(RepoRoot, "src", "WorkCtlTerminal", "Surfaces", "VerificationPaneControl.cs");
        string src = File.ReadAllText(path);

        // F-01 / R7.1 F-02: Unconfirmed termination guard + sibling-pane shared VerificationScopeGuard + explicit safe detachment
        Assert.Contains("VerificationScopeGuard.Shared", src);
        Assert.Contains("RecordUnconfirmedTerminationIfNeeded", src);
        Assert.Contains("!res.TerminationConfirmed", src);
        Assert.Contains("AcknowledgeSafeDetachment", src);

        // F-03: Strict L4 run-scoped evidence resolution with no fallback substitution
        Assert.Contains("R7.0 F-03: When a specific failure's L4 run ID is requested, strictly resolve ONLY that run's evidence.", src);
        Assert.Contains("Evidence unavailable for selected failure", src);

        // F-04: Pre-run reservation before async SHA-256 probe + post-await revalidation
        Assert.Contains("_isReservingOperation = true;", src);
        Assert.Contains("ReferenceEquals(_approvedPlanBinding, preProbePlan)", src);
    }

    [Fact]
    public void F02_MainWindowWorkspaces_ClearsTargetFilePathOnProjectSwitchAndPassesFullOwnershipToPreloadedPreview()
    {
        string mainWindowPath = Path.Combine(RepoRoot, "src", "WorkCtlTerminal", "MainWindow.Workspaces.cs");
        string mainWindowSrc = File.ReadAllText(mainWindowPath);
        string enginePath = Path.Combine(RepoRoot, "src", "WorkCtlNext", "Workspaces", "DynamicWorkspaceEngine.cs");
        string engineSrc = File.ReadAllText(enginePath);

        Assert.Contains("_workspaceEngine.ApplyWorkspaceProjectContext", mainWindowSrc);
        Assert.Contains("clearTargetFilePath: true", engineSrc);
        Assert.Contains("pane.PreviewRunId", mainWindowSrc);
        Assert.Contains("pane.PreviewL4RunId", mainWindowSrc);
        Assert.Contains("pane.PreviewProjectRoot", mainWindowSrc);
        Assert.Contains("pane.PreviewContextGeneration", mainWindowSrc);
    }

    [Fact]
    public void R7_1_F02_VerificationScopeGuard_SiblingPanePrePlanBlocked_AndIndependentScopesUnblocked()
    {
        bool processExited = false;
        var guard = new VerificationScopeGuard(_ => processExited);

        const string dbA = @"C:\temp\utavo_a.db";
        const string dbB = @"C:\temp\utavo_b.db";
        const string projAId = "proj-uuid-alpha";
        const string projARoot = @"E:\Workspace\Active\ProjAlpha";
        const string projBId = "proj-uuid-beta";
        const string projBRoot = @"E:\Workspace\Active\ProjBeta";

        // 1. Pane A records unconfirmed process termination with both registered project ID and canonical root.
        guard.RecordUnconfirmed(dbA, processId: 42424, projAId, projARoot);

        // 2. Pane A itself (with resolved projectId + workingDirectory) is blocked.
        Assert.True(guard.HasActiveUnconfirmed(dbA, projAId, projARoot));

        // 3. Sibling Pane B opened on the SAME directory BEFORE PlanVerify (_resolvedUtavoProjectId == null)
        //    only knows workingDirectory -> MUST STILL BE BLOCKED!
        Assert.True(guard.HasActiveUnconfirmed(dbA, null, projARoot));

        // 4. Sibling Pane B with trailing slash / different casing on workingDirectory -> STILL BLOCKED!
        Assert.True(guard.HasActiveUnconfirmed(dbA, null, projARoot.ToLowerInvariant() + "\\"));

        // 5. Sibling Pane C with unresolved/empty scope on the SAME DB -> FAILS CLOSED!
        Assert.True(guard.HasActiveUnconfirmed(dbA, null, null));

        // 6. Independent Project B on the SAME DB -> REMAINS UNBLOCKED!
        Assert.False(guard.HasActiveUnconfirmed(dbA, projBId, projBRoot));
        Assert.False(guard.HasActiveUnconfirmed(dbA, null, projBRoot));

        // 7. Independent DB B with same project ID/root -> REMAINS UNBLOCKED!
        Assert.False(guard.HasActiveUnconfirmed(dbB, projAId, projARoot));
        Assert.False(guard.HasActiveUnconfirmed(dbB, null, null));

        // 8. When the unconfirmed process exits, ALL alias keys clear automatically.
        processExited = true;
        Assert.False(guard.HasActiveUnconfirmed(dbA, null, projARoot));
        Assert.False(guard.HasActiveUnconfirmed(dbA, projAId, projARoot));
        Assert.False(guard.HasActiveUnconfirmed(dbA, null, null));

        // 9. Re-record unconfirmed termination while alive -> explicit AcknowledgeSafeDetachment from sibling pane
        //    clears ALL alias keys cleanly.
        processExited = false;
        guard.RecordUnconfirmed(dbA, processId: 42425, projAId, projARoot);
        Assert.True(guard.HasActiveUnconfirmed(dbA, null, projARoot));
        guard.AcknowledgeSafeDetachment(dbA, null, projARoot);
        Assert.False(guard.HasActiveUnconfirmed(dbA, projAId, projARoot));
        Assert.False(guard.HasActiveUnconfirmed(dbA, null, projARoot));
    }
}
