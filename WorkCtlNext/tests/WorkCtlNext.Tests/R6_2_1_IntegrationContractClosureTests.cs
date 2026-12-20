using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// R6.2.1 Integration Contract Closure regression suite (F-01 through F-07) with explicit negative controls.
/// </summary>
public sealed class R6_2_1_IntegrationContractClosureTests : IDisposable
{
    private readonly string _tempRoot;

    public R6_2_1_IntegrationContractClosureTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_r621_{Guid.NewGuid():N}");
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
        }
    }

    [Fact]
    public void F01_PaneContextSyncMode_OnlyExposesImplementedModes()
    {
        string[] names = Enum.GetNames<PaneContextSyncMode>();
        Assert.Contains("FollowWorkspace", names);
        Assert.Contains("Independent", names);
        Assert.DoesNotContain("FollowSelection", names);
    }

    [Fact]
    public void F03_StrictL4Validation_RejectsSelectedSuitesWithZeroL4Runs()
    {
        string json = """
        {
          "run_id": "run-zero-l4",
          "project_id": "proj-a",
          "consolidated_plan_id": "plan-a",
          "selected_suite_ids": ["suite-1"],
          "verdict": "accepted",
          "qualification_verdict": "qualified",
          "l4_verdict": "passed",
          "l4_run_ids": [],
          "evidence_refs": {
            "qualification_evidence_dir": "C:\\temp\\qual_only",
            "l4_evidence_dirs": {}
          }
        }
        """;

        UtavoVerifyReceiptSummary receipt = UtavoVerificationContract.ParseVerifyRunOutput(
            exitCode: 0,
            stdout: json,
            stderr: string.Empty,
            expectedProjectId: "proj-a",
            expectedPlanId: "plan-a",
            canonicalProjectRoot: _tempRoot,
            expectedSuiteIds: ["suite-1"]);

        Assert.False(receipt.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.IncompleteEvidence, receipt.VerdictKind);
    }

    [Fact]
    public void F03_StrictL4Validation_RejectsCentralQualificationEvidenceAsSubstituteForL4Evidence()
    {
        string json = """
        {
          "run_id": "run-missing-l4-ev",
          "project_id": "proj-a",
          "consolidated_plan_id": "plan-a",
          "selected_suite_ids": ["suite-1"],
          "verdict": "accepted",
          "qualification_verdict": "qualified",
          "l4_verdict": "passed",
          "l4_run_ids": ["l4-run-1"],
          "evidence_refs": {
            "qualification_evidence_dir": "C:\\temp\\qual_only",
            "l4_evidence_dirs": {}
          }
        }
        """;

        UtavoVerifyReceiptSummary receipt = UtavoVerificationContract.ParseVerifyRunOutput(
            exitCode: 0,
            stdout: json,
            stderr: string.Empty,
            expectedProjectId: "proj-a",
            expectedPlanId: "plan-a",
            canonicalProjectRoot: _tempRoot,
            expectedSuiteIds: ["suite-1"]);

        Assert.False(receipt.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.IncompleteEvidence, receipt.VerdictKind);
    }

    [Fact]
    public void F03_StrictL4Validation_RejectsWrongSuitePolicyAndSeed()
    {
        string json = """
        {
          "run_id": "run-wrong-suite",
          "project_id": "proj-a",
          "consolidated_plan_id": "plan-a",
          "policy": "strict",
          "seed": 999,
          "selected_suite_ids": ["suite-other"],
          "verdict": "accepted",
          "qualification_verdict": "qualified",
          "l4_verdict": "passed",
          "l4_run_ids": ["l4-1"],
          "evidence_refs": {
            "l4_evidence_dirs": { "l4-1": "C:\\temp\\ev1" }
          }
        }
        """;

        UtavoVerifyReceiptSummary wrongSuite = UtavoVerificationContract.ParseVerifyRunOutput(
            0, json, string.Empty, "proj-a", "plan-a", _tempRoot, expectedSuiteIds: ["suite-expected"]);
        Assert.False(wrongSuite.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.WrongPlan, wrongSuite.VerdictKind);

        UtavoVerifyReceiptSummary wrongPolicy = UtavoVerificationContract.ParseVerifyRunOutput(
            0, json, string.Empty, "proj-a", "plan-a", _tempRoot, expectedSuiteIds: ["suite-other"], expectedPolicy: "standard");
        Assert.False(wrongPolicy.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.WrongPlan, wrongPolicy.VerdictKind);

        UtavoVerifyReceiptSummary wrongSeed = UtavoVerificationContract.ParseVerifyRunOutput(
            0, json, string.Empty, "proj-a", "plan-a", _tempRoot, expectedSuiteIds: ["suite-other"], expectedPolicy: "strict", expectedSeed: 42);
        Assert.False(wrongSeed.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.WrongPlan, wrongSeed.VerdictKind);
    }

    [Fact]
    public async Task F04_PlanBinding_DetectsProviderBinaryReplacementAtSamePath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string stubPath = Path.Combine(_tempRoot, "utavo_stub.exe");
        await File.WriteAllBytesAsync(stubPath, [0x4D, 0x5A, 0x01, 0x02, 0x03], ct);
        string? sha1 = await UtavoProvider.ComputeBoundedExecutableSha256Async(stubPath, ct);
        Assert.False(string.IsNullOrWhiteSpace(sha1));

        var binding1 = new UtavoPlanBinding(
            RealExecutablePath: stubPath,
            ProviderVersion: "UTAVO version 1.3.0",
            EffectiveDatabasePath: Path.Combine(_tempRoot, "iso.db"),
            RegisteredProjectId: "proj-a",
            CanonicalProjectRoot: _tempRoot,
            ConsolidatedPlanId: "plan-1",
            SelectedSuiteIds: ["suite-1"],
            Policy: "standard",
            Seed: 42,
            ContextGeneration: 1,
            ExecutableSha256: sha1);

        // Replace disposable stub binary at the exact same path with different bytes & different size
        await File.WriteAllBytesAsync(stubPath, [0x4D, 0x5A, 0xFF, 0xEE, 0xDD, 0xCC], ct);
        string? sha2 = await UtavoProvider.ComputeBoundedExecutableSha256Async(stubPath, ct);
        Assert.NotEqual(sha1, sha2);

        var binding2 = binding1 with { ExecutableSha256 = sha2 };
        Assert.False(binding1.Matches(binding2, out string? reason));
        Assert.Contains("SHA-256", reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task F05_ProcessRunner_CancellationConfirmsActualProcessTermination()
    {
        var runner = new ProcessRunner();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        // Real disposable workload: cmd ping/timeout sleep cancelled after 400ms
        SubprocessResult res = await runner.RunAsync(
            "cmd.exe",
            ["/c", "ping -n 15 127.0.0.1 >nul"],
            _tempRoot,
            TimeSpan.FromSeconds(10),
            cts.Token);

        Assert.True(res.Cancelled);
        Assert.True(res.ProcessId.HasValue && res.ProcessId.Value > 0);
        Assert.True(res.ProcessStartTimeUtc.HasValue);
        Assert.True(res.TerminationAttempted);
        Assert.True(res.TerminationConfirmed);

        // Negative control: confirm the PID is no longer alive
        bool stillAlive = false;
        try
        {
            using var proc = Process.GetProcessById(res.ProcessId.Value);
            stillAlive = !proc.HasExited;
        }
        catch (ArgumentException)
        {
            stillAlive = false;
        }
        Assert.False(stillAlive);
    }

    [Fact]
    public void F06_ExtractFailureLocations_HandlesAbsoluteWindowsSpacesUnicodeAnsiAndMultipleSuites_RejectsUnsafe()
    {
        string projRoot = Path.Combine(_tempRoot, "my project");
        string subDir = Path.Combine(projRoot, "tests dir");
        Directory.CreateDirectory(subDir);

        string spaceFile = Path.Combine(subDir, "test calc.py");
        string unicodeFile = Path.Combine(subDir, "tëst_unicøde.py");
        string outsideFile = Path.Combine(_tempRoot, "outside.py");
        File.WriteAllText(spaceFile, "assert False\n");
        File.WriteAllText(unicodeFile, "assert False\n");
        File.WriteAllText(outsideFile, "assert False\n");

        string evDir1 = Path.Combine(_tempRoot, "ev_run_1");
        string evDir2 = Path.Combine(_tempRoot, "ev_run_2");
        Directory.CreateDirectory(evDir1);
        Directory.CreateDirectory(evDir2);

        File.WriteAllText(Path.Combine(evDir1, "stdout.log"),
            $"\u001b[1m\u001b[31m{spaceFile}\u001b[0m:1: AssertionError in space path\n" +
            $"tests dir/test calc.py:0: invalid line zero\n" +
            $"{outsideFile}:1: outside project must be rejected\n" +
            "../outside.py:1: traversal must be rejected\n" +
            "tests dir/missing_file.py:3: missing file must be rejected\n");

        File.WriteAllText(Path.Combine(evDir2, "stdout.log"),
            $"tests dir/{Path.GetFileName(unicodeFile)}:1: Unicode test failure\n");

        IReadOnlyList<UtavoFailureLocation> locs = UtavoVerificationContract.ExtractFailureLocations(
            new Dictionary<string, string>
            {
                ["l4-run-1"] = evDir1,
                ["l4-run-2"] = evDir2
            },
            projRoot);

        Assert.Equal(2, locs.Count);
        Assert.Contains(locs, l => string.Equals(l.FilePath, Path.GetFullPath(spaceFile), StringComparison.OrdinalIgnoreCase) && l.LineNumber == 1 && l.RunId == "l4-run-1");
        Assert.Contains(locs, l => string.Equals(l.FilePath, Path.GetFullPath(unicodeFile), StringComparison.OrdinalIgnoreCase) && l.LineNumber == 1 && l.RunId == "l4-run-2");
        Assert.DoesNotContain(locs, l => l.FilePath.Contains("outside.py", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(locs, l => l.LineNumber <= 0);
    }

    [Fact]
    public void F02_DynamicWorkspaceEngine_PreservesPreviewOwnershipMetadataAcrossNewReusedAndInactivePanes()
    {
        var engine = new DynamicWorkspaceEngine();
        string rootA = Path.Combine(_tempRoot, "proj_alpha");
        string rootB = Path.Combine(_tempRoot, "proj_beta");
        string fileA = Path.Combine(rootA, "report.html");
        string fileB = Path.Combine(rootB, "report.html");
        WorkspaceTabState wsA = engine.CreateWorkspaceTab("Workspace A", WorkspacePaneType.Terminal, projectId: "proj-alpha", workingDirectory: rootA);

        WorkspaceOperationResult split = engine.SplitActiveGroup(
            wsA,
            SplitOrientation.Vertical,
            WorkspacePaneType.VisualPreview,
            workingDirectory: rootA);
        Assert.True(split.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(split.AffectedPaneId));
        string previewPaneId = split.AffectedPaneId!;

        bool updatedA = engine.UpdatePaneMetadata(
            wsA,
            previewPaneId,
            title: "Preview: report.html",
            projectId: "proj-alpha",
            workingDirectory: rootA,
            targetFilePath: fileA,
            previewRunId: "run-a-1",
            previewProjectRoot: rootA,
            previewL4RunId: "l4-a-1",
            previewContextGeneration: 10);
        Assert.True(updatedA);

        WorkspacePaneDescriptor storedA = engine.FindPaneById(wsA, previewPaneId).Pane!;
        Assert.Equal("proj-alpha", storedA.ProjectId);
        Assert.Equal(rootA, storedA.WorkingDirectory);
        Assert.Equal(rootA, storedA.PreviewProjectRoot);
        Assert.Equal(fileA, storedA.TargetFilePath);
        Assert.Equal("run-a-1", storedA.PreviewRunId);
        Assert.Equal("l4-a-1", storedA.PreviewL4RunId);
        Assert.Equal(10, storedA.PreviewContextGeneration);

        // Create and switch to workspace B so workspace A becomes inactive
        WorkspaceTabState wsB = engine.CreateWorkspaceTab("Workspace B", WorkspacePaneType.Terminal, projectId: "proj-beta", workingDirectory: rootB);
        Assert.Equal(wsB.WorkspaceId, engine.ActiveWorkspace!.WorkspaceId);

        // Update preview metadata in inactive workspace A (retarget to same-named file in Project B with new run/gen)
        bool updatedB = engine.UpdatePaneMetadata(
            wsA,
            previewPaneId,
            projectId: "proj-beta",
            workingDirectory: rootB,
            targetFilePath: fileB,
            previewRunId: "run-b-2",
            previewProjectRoot: rootB,
            previewL4RunId: "l4-b-2",
            previewContextGeneration: 22);
        Assert.True(updatedB);

        WorkspacePaneDescriptor updated = engine.FindPaneById(wsA, previewPaneId).Pane!;
        Assert.Equal("proj-beta", updated.ProjectId);
        Assert.Equal(rootB, updated.WorkingDirectory);
        Assert.Equal(rootB, updated.PreviewProjectRoot);
        Assert.Equal(fileB, updated.TargetFilePath);
        Assert.Equal("run-b-2", updated.PreviewRunId);
        Assert.Equal("l4-b-2", updated.PreviewL4RunId);
        Assert.Equal(22, updated.PreviewContextGeneration);

        // Clearing optional ownership fields explicitly resets them to null
        bool clearedOk = engine.UpdatePaneMetadata(
            wsA,
            previewPaneId,
            clearPreviewRunId: true,
            clearPreviewProjectRoot: true,
            clearPreviewL4RunId: true);
        Assert.True(clearedOk);

        WorkspacePaneDescriptor cleared = engine.FindPaneById(wsA, previewPaneId).Pane!;
        Assert.Null(cleared.PreviewRunId);
        Assert.Null(cleared.PreviewProjectRoot);
        Assert.Null(cleared.PreviewL4RunId);
        Assert.Equal(22, cleared.PreviewContextGeneration);
    }

    [Fact]
    public void F03_StrictL4Validation_RequiresEvidenceForAllExecutedL4RunsAndFailsClosedOnMissingPolicyOrSeed()
    {
        string partialMultiL4Json = """
        {
          "run_id": "run-partial-l4",
          "project_id": "proj-a",
          "consolidated_plan_id": "plan-a",
          "policy": "standard",
          "seed": 42,
          "selected_suite_ids": ["suite-1", "suite-2"],
          "verdict": "accepted",
          "qualification_verdict": "qualified",
          "l4_verdict": "passed",
          "l4_run_ids": ["l4-1", "l4-2"],
          "evidence_refs": {
            "l4_evidence_dirs": { "l4-1": "C:\\temp\\ev1" }
          }
        }
        """;

        UtavoVerifyReceiptSummary partial = UtavoVerificationContract.ParseVerifyRunOutput(
            0, partialMultiL4Json, string.Empty, "proj-a", "plan-a", _tempRoot,
            expectedSuiteIds: ["suite-1", "suite-2"], expectedPolicy: "standard", expectedSeed: 42);
        Assert.False(partial.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.IncompleteEvidence, partial.VerdictKind);

        string completeMultiL4Json = """
        {
          "run_id": "run-complete-l4",
          "project_id": "proj-a",
          "consolidated_plan_id": "plan-a",
          "policy": "standard",
          "seed": 42,
          "selected_suite_ids": ["suite-1", "suite-2"],
          "verdict": "accepted",
          "qualification_verdict": "qualified",
          "l4_verdict": "passed",
          "l4_run_ids": ["l4-1", "l4-2"],
          "evidence_refs": {
            "l4_evidence_dirs": { "l4-1": "C:\\temp\\ev1", "l4-2": "C:\\temp\\ev2" }
          }
        }
        """;

        UtavoVerifyReceiptSummary complete = UtavoVerificationContract.ParseVerifyRunOutput(
            0, completeMultiL4Json, string.Empty, "proj-a", "plan-a", _tempRoot,
            expectedSuiteIds: ["suite-1", "suite-2"], expectedPolicy: "standard", expectedSeed: 42);
        Assert.True(complete.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.ProjectSuitePassed, complete.VerdictKind);

        string missingPolicyAndSeedJson = """
        {
          "run_id": "run-missing-policy-seed",
          "project_id": "proj-a",
          "consolidated_plan_id": "plan-a",
          "selected_suite_ids": ["suite-1"],
          "verdict": "accepted",
          "qualification_verdict": "qualified",
          "l4_verdict": "passed",
          "l4_run_ids": ["l4-1"],
          "evidence_refs": {
            "l4_evidence_dirs": { "l4-1": "C:\\temp\\ev1" }
          }
        }
        """;

        UtavoVerifyReceiptSummary missingPolicy = UtavoVerificationContract.ParseVerifyRunOutput(
            0, missingPolicyAndSeedJson, string.Empty, "proj-a", "plan-a", _tempRoot,
            expectedSuiteIds: ["suite-1"], expectedPolicy: "standard");
        Assert.False(missingPolicy.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.WrongPlan, missingPolicy.VerdictKind);

        UtavoVerifyReceiptSummary missingSeed = UtavoVerificationContract.ParseVerifyRunOutput(
            0, missingPolicyAndSeedJson, string.Empty, "proj-a", "plan-a", _tempRoot,
            expectedSuiteIds: ["suite-1"], expectedSeed: 42);
        Assert.False(missingSeed.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.WrongPlan, missingSeed.VerdictKind);

        string qualOnlyJson = """
        {
          "run_id": "run-qual-only",
          "project_id": "proj-a",
          "consolidated_plan_id": "plan-a",
          "selected_suite_ids": [],
          "verdict": "accepted",
          "qualification_verdict": "qualified",
          "l4_verdict": "not_run",
          "l4_run_ids": [],
          "evidence_refs": {
            "qualification_evidence_dir": "C:\\temp\\qual_only",
            "l4_evidence_dirs": {}
          }
        }
        """;

        UtavoVerifyReceiptSummary qualOnly = UtavoVerificationContract.ParseVerifyRunOutput(
            0, qualOnlyJson, string.Empty, "proj-a", "plan-a", _tempRoot,
            expectedSuiteIds: Array.Empty<string>());
        Assert.True(qualOnly.Passed);
        Assert.Equal(UtavoVerificationVerdictKind.QualificationPassedNoProjectSuite, qualOnly.VerdictKind);
    }

    [Fact]
    public void F04_PlanBinding_FailsClosedWhenExecutableSha256IsMissingOnEitherSide()
    {
        var baseBinding = new UtavoPlanBinding(
            RealExecutablePath: Path.Combine(_tempRoot, "utavo.exe"),
            ProviderVersion: "UTAVO version 1.3.0",
            EffectiveDatabasePath: Path.Combine(_tempRoot, "iso.db"),
            RegisteredProjectId: "proj-a",
            CanonicalProjectRoot: _tempRoot,
            ConsolidatedPlanId: "plan-1",
            SelectedSuiteIds: ["suite-1"],
            Policy: "standard",
            Seed: 42,
            ContextGeneration: 1,
            ExecutableSha256: null);

        var bothNull = baseBinding with { ExecutableSha256 = null };
        Assert.False(baseBinding.Matches(bothNull, out string? reasonBothNull));
        Assert.Contains("SHA-256", reasonBothNull ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var planHasHash = baseBinding with { ExecutableSha256 = "abcdef123456" };
        Assert.False(planHasHash.Matches(bothNull, out string? reasonExecNull));
        Assert.Contains("SHA-256", reasonExecNull ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var execHasHash = baseBinding with { ExecutableSha256 = "abcdef123456" };
        Assert.False(bothNull.Matches(execHasHash, out string? reasonPlanNull));
        Assert.Contains("SHA-256", reasonPlanNull ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var bothMatch = baseBinding with { ExecutableSha256 = "ABCDEF123456" };
        Assert.True(planHasHash.Matches(bothMatch, out string? reasonMatch));
        Assert.Null(reasonMatch);
    }
}
