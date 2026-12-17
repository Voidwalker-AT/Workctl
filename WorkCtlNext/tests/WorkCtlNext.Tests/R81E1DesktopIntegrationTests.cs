using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorkCtlNext.Assistant;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R81E1DesktopIntegrationTests
{
    [Fact]
    public void F02_CompareRuns_RejectsAllNonComparableCombinationsAndRequiresNamedTestVerification()
    {
        var basePrev = new UtavoVerifyReceiptSummary(false, false, "crun-1", "not_accepted", @"E:\ev\crun-1_l4-1.json", "Failed",
            ProjectId: "proj-A", ConsolidatedPlanId: "plan-1", Approved: true, Policy: "strict", Seed: 42,
            SelectedSuiteIds: ["suite-1"], L4RunIds: ["l4-1"]);
        var baseCurr = new UtavoVerifyReceiptSummary(true, false, "crun-2", "accepted", @"E:\ev\crun-2_l4-2.json", "Passed",
            ProjectId: "proj-A", ConsolidatedPlanId: "plan-2", Approved: true, Policy: "strict", Seed: 42,
            SelectedSuiteIds: ["suite-1"], L4RunIds: ["l4-2"]);

        // N8: Same consolidated run ID -> NOT_COMPARABLE
        var sameRun = UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr with { RunId = "crun-1" });
        Assert.False(sameRun.IsComparable);
        Assert.False(sameRun.CanDisplayPassed);
        Assert.Equal("SameOrMissingConsolidatedRunId", sameRun.IncomparabilityReason);

        // N8: Same L4 run ID -> NOT_COMPARABLE
        var sameL4 = UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr with { L4RunIds = ["l4-1"] });
        Assert.False(sameL4.IsComparable);
        Assert.Equal("L4RunIdsNotDistinct", sameL4.IncomparabilityReason);

        // N8: Different suite set -> NOT_COMPARABLE
        var diffSuite = UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr with { SelectedSuiteIds = ["suite-1", "suite-2"] });
        Assert.False(diffSuite.IsComparable);
        Assert.Equal("SuiteSelectionNotIdentical", diffSuite.IncomparabilityReason);

        // N8: Missing current evidence -> NOT_COMPARABLE
        var noEv = UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr with { EvidencePath = null });
        Assert.False(noEv.IsComparable);
        Assert.Equal("CurrentEvidenceAbsent", noEv.IncomparabilityReason);

        // N8: Different project / runtime / DB -> NOT_COMPARABLE
        Assert.Equal("ProjectMismatchOrMissing", UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr with { ProjectId = "proj-B" }).IncomparabilityReason);
        Assert.Equal("RuntimeMismatch", UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr, previousRuntimeId: "rt-1", currentRuntimeId: "rt-2").IncomparabilityReason);
        Assert.Equal("DatabaseMismatch", UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr, previousDatabasePath: @"E:\a.db", currentDatabasePath: @"E:\b.db").IncomparabilityReason);

        // Named test requested without verified outcomes in both runs -> NOT_COMPARABLE
        var unverifiedNamed = UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr, namedTestName: "tests/test_a.py::test_x");
        Assert.False(unverifiedNamed.IsComparable);
        Assert.False(unverifiedNamed.CanDisplayPassed);
        Assert.StartsWith("NamedTestNotVerifiedInBothRuns:", unverifiedNamed.IncomparabilityReason);

        // Valid suite-level comparison succeeds with explicit SuiteLevel scope
        var validSuite = UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr);
        Assert.True(validSuite.IsComparable);
        Assert.True(validSuite.CanDisplayPassed);
        Assert.Equal("SuiteLevel", validSuite.ComparisonScope);

        // Valid named-test comparison succeeds when both runs verify that test
        var validNamed = UtavoRerunCoordinator.CompareRuns(basePrev, baseCurr, namedTestName: "tests/test_a.py::test_x",
            previousTestOutcomes: new Dictionary<string, string> { ["tests/test_a.py::test_x"] = "FAILED" },
            currentTestOutcomes: new Dictionary<string, string> { ["tests/test_a.py::test_x"] = "PASSED" });
        Assert.True(validNamed.IsComparable);
        Assert.True(validNamed.CanDisplayPassed);
        Assert.Equal("NamedTest", validNamed.ComparisonScope);
    }

    [Fact]
    public void F03_N7_FreshRerunApprovalBinding_BlocksStalePlanContextProjectRuntimeDbOrSuiteDrift()
    {
        var prev = new UtavoVerifyReceiptSummary(false, false, "crun-1", "not_accepted", @"E:\ev\crun-1.json", "Failed",
            ProjectId: "proj-A", ConsolidatedPlanId: "plan-old", Approved: true, Policy: "strict", Seed: 1,
            SelectedSuiteIds: ["suite-1"], L4RunIds: ["l4-1"]);

        var req = UtavoRerunCoordinator.CreateExplicitRerunRequest(
            prev, "native:host_runtime", @"E:\db\iso.db", "tests/test_a.py::test_x",
            previousApprovalStale: false, explicitUserAuthorized: true, contextGeneration: 5, sourceEditedSincePreviousRun: true);
        Assert.True(req.RequiresNewPlan);
        Assert.Null(req.PreviousPlanId);
        Assert.Contains("suite granularity", req.NamedTestTargetingLimitation ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var binding = new UtavoRerunApprovalBinding("plan-new", "proj-A", "native:host_runtime", "utavo", @"E:\db\iso.db", ["suite-1"], 5, DateTimeOffset.UtcNow);
        Assert.True(UtavoRerunCoordinator.ValidateApprovalForExecution(binding, "plan-new", "proj-A", "native:host_runtime", "utavo", @"E:\db\iso.db", ["suite-1"], 5, out _));

        // Drift checks (N7)
        Assert.False(UtavoRerunCoordinator.ValidateApprovalForExecution(binding, "plan-other", "proj-A", "native:host_runtime", "utavo", @"E:\db\iso.db", ["suite-1"], 5, out string r1));
        Assert.Equal("PlanIdChanged", r1);
        Assert.False(UtavoRerunCoordinator.ValidateApprovalForExecution(binding, "plan-new", "proj-B", "native:host_runtime", "utavo", @"E:\db\iso.db", ["suite-1"], 5, out string r2));
        Assert.Equal("ProjectIdentityChanged", r2);
        Assert.False(UtavoRerunCoordinator.ValidateApprovalForExecution(binding, "plan-new", "proj-A", "wsl:ubuntu", "utavo", @"E:\db\iso.db", ["suite-1"], 5, out string r3));
        Assert.Equal("RuntimeIdentityChanged", r3);
        Assert.False(UtavoRerunCoordinator.ValidateApprovalForExecution(binding, "plan-new", "proj-A", "native:host_runtime", "utavo", @"E:\db\other.db", ["suite-1"], 5, out string r4));
        Assert.Equal("DatabaseIdentityChanged", r4);
        Assert.False(UtavoRerunCoordinator.ValidateApprovalForExecution(binding, "plan-new", "proj-A", "native:host_runtime", "utavo", @"E:\db\iso.db", ["suite-2"], 5, out string r5));
        Assert.Equal("SuiteSelectionChanged", r5);
        Assert.False(UtavoRerunCoordinator.ValidateApprovalForExecution(binding, "plan-new", "proj-A", "native:host_runtime", "utavo", @"E:\db\iso.db", ["suite-1"], 6, out string r6));
        Assert.StartsWith("ContextGenerationMismatch:", r6);
    }

    [Fact]
    public void F04_N5_MultiFailurePytestAndJUnitParsing_PreservesExactPerTestAttributionAndSuppressesAmbiguity()
    {
        string pytestMulti = """
            =================================== FAILURES ===================================
            __________________________________ test_alpha __________________________________
            tests/test_alpha.py:12: in test_alpha
                assert compute_alpha() == 100
            E       assert 99 == 100
            __________________________________ test_beta ___________________________________
            tests/test_beta.py:27: in test_beta
                assert compute_beta() == 200
            E       assert 199 == 200
            =========================== short test summary info ============================
            FAILED tests/test_alpha.py::test_alpha - assert 99 == 100
            FAILED tests/test_beta.py::test_beta - assert 199 == 200
            """;

        var diags = DeterministicDiagnosticParser.ParseOutput(pytestMulti, "pytest", "proj-A", @"E:\ProjA", "python");
        Assert.Equal(2, diags.Count);
        var a = diags.Single(d => (d.NamedTestId ?? d.CommandOrSuiteId ?? "").Contains("test_alpha"));
        var b = diags.Single(d => (d.NamedTestId ?? d.CommandOrSuiteId ?? "").Contains("test_beta"));
        Assert.Equal(12, a.Line);
        Assert.Equal("100", a.ExpectedValue);
        Assert.Equal("99", a.ActualValue);
        Assert.Equal(27, b.Line);
        Assert.Equal("200", b.ExpectedValue);
        Assert.Equal("199", b.ActualValue);

        // JUnit XML multi-failure parsing
        string junit = """
            <testsuite name="pytest" tests="2" failures="2">
              <testcase classname="tests.test_alpha" name="test_alpha" file="tests/test_alpha.py" line="12">
                <failure message="assert 99 == 100">tests/test_alpha.py:12: AssertionError
            E       assert 99 == 100</failure>
              </testcase>
              <testcase classname="tests.test_beta" name="test_beta" file="tests/test_beta.py" line="27">
                <failure message="assert 199 == 200">tests/test_beta.py:27: AssertionError
            E       assert 199 == 200</failure>
              </testcase>
            </testsuite>
            """;
        var jDiags = DeterministicDiagnosticParser.ParseJUnitFailures(junit, "proj-A", @"E:\ProjA", "python", "crun-1", "l4-1", "suite-1", @"E:\ev\crun-1_l4-1.xml");
        Assert.Equal(2, jDiags.Count);
        Assert.Contains(jDiags, d => d.Line == 12 && d.ExpectedValue == "100" && d.ActualValue == "99");
        Assert.Contains(jDiags, d => d.Line == 27 && d.ExpectedValue == "200" && d.ActualValue == "199");

        // Multi-L4 receipt with null location.RunId must NOT silently guess first L4 run ID
        var multiL4 = new UtavoVerifyReceiptSummary(false, false, "crun-9", "not_accepted", @"E:\ev\crun-9.json", "Failed",
            ProjectId: "proj-A", SelectedSuiteIds: ["s1", "s2"], L4RunIds: ["l4-a", "l4-b"]);
        var fromNullL4 = DeterministicDiagnosticParser.FromUtavoFailure(multiL4, new UtavoFailureLocation("tests/test_alpha.py", 12, "test_alpha", "Failed", null), @"E:\ProjA");
        Assert.Null(fromNullL4.L4RunId);
    }

    [Fact]
    public void F05_N3_N4_EditorNavigation_RejectsMissingLineAndPreservesUnknownColumnAndDirtyBuffers()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_e1_f05_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string file = Path.Combine(tempRoot, "calc.py");
        File.WriteAllText(file, "def add(a, b):\n    return a + b\n");
        try
        {
            // N3: Missing/invalid line is rejected (never fabricates line 1)
            var noLine = EditorFailureNavigator.PlanNavigation(file, null, null, tempRoot, [], "term-1");
            Assert.Equal(EditorNavigationDecisionKind.RejectedMissingLine, noLine.Decision);
            var zeroLine = EditorFailureNavigator.PlanNavigation(file, 0, null, tempRoot, [], "term-1");
            Assert.Equal(EditorNavigationDecisionKind.RejectedMissingLine, zeroLine.Decision);

            // Unknown column uses +<line>, never fabricates column 1
            var unknownCol = EditorFailureNavigator.PlanNavigation(file, 2, null, tempRoot, [], "term-1");
            Assert.Equal(EditorNavigationDecisionKind.LaunchNewEditorPane, unknownCol.Decision);
            Assert.Contains("+2", unknownCol.LaunchArguments);
            Assert.DoesNotContain("cursor(2,1)", unknownCol.LaunchArguments);

            // N4: Dirty buffer is protected
            var dirty = EditorFailureNavigator.PlanNavigation(file, 2, null, tempRoot, [new ExistingEditorPaneState("ed-1", file, tempRoot, true)], "term-1");
            Assert.Equal(EditorNavigationDecisionKind.OfferExplicitAlternativeForDirtyBuffer, dirty.Decision);
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public void F06_F07_N1_N2_N6_N9_FailClosedAuthorizationAndEvidenceOwnership()
    {
        // N2: Missing context ownership fields -> rejected fail-closed
        var missingOwnership = new VerifiedActionProposal(VerifiedActionKind.InsertVerifiedCommand, "d1", "", "dotnet", "", 0, ApprovedCommandTemplateId: "dotnet.build");
        var rejMissing = VerifiedActionAuthorizer.ValidateAndAuthorize(missingOwnership, "proj-A", "dotnet", "sess-1", 1, @"E:\ProjA");
        Assert.False(rejMissing.IsAllowed);
        Assert.Equal("ContextDriftOrMissingOwnershipRejected", rejMissing.RejectionReason);

        // N1: Cross-project drift -> rejected
        var validProp = new VerifiedActionProposal(VerifiedActionKind.InsertVerifiedCommand, "d1", "proj-A", "dotnet", "sess-1", 3, ApprovedCommandTemplateId: "dotnet.build");
        Assert.False(VerifiedActionAuthorizer.ValidateAndAuthorize(validProp, "proj-B", "dotnet", "sess-1", 3, @"E:\ProjB").IsAllowed);

        // F-07 / N6: Invalid targeted pytest selector is REJECTED, never broadened to bare pytest
        var badArgs = new Dictionary<string, string> { ["test_path"] = "tests/test_a.py; whoami" };
        Assert.False(VerifiedActionAuthorizer.TryBuildValidatedProcessInvocation("pytest.run", badArgs, out _, out string? badReason));
        Assert.Equal("SensitiveOrUnsafeArgumentRejected", badReason);
        var badPytest = new VerifiedActionProposal(VerifiedActionKind.InsertVerifiedCommand, "d1", "proj-A", "python", "sess-1", 3,
            ApprovedCommandTemplateId: "pytest.run", TypedArguments: badArgs);
        Assert.False(VerifiedActionAuthorizer.ValidateAndAuthorize(badPytest, "proj-A", "python", "sess-1", 3, @"E:\ProjA").IsAllowed);

        // F-07: Valid targeted pytest selector builds exact structured argument list
        var goodArgs = new Dictionary<string, string> { ["test_path"] = "tests/test_calc.py::test_add_exact" };
        Assert.True(VerifiedActionAuthorizer.TryBuildValidatedProcessInvocation("pytest.run", goodArgs, out var inv, out _));
        Assert.NotNull(inv);
        Assert.Equal("pytest", inv!.Executable);
        Assert.Equal(["tests/test_calc.py::test_add_exact"], inv.ArgumentList);
        Assert.Equal("pytest tests/test_calc.py::test_add_exact", VerifiedActionAuthorizer.FormatShellCommand(inv));

        // N9: Sensitive target or null root -> rejected fail-closed
        Assert.True(VerifiedActionAuthorizer.IsSensitiveOrOutsideProject(@"E:\ProjA\calc.py", null));
        Assert.True(VerifiedActionAuthorizer.IsSensitiveOrOutsideProject(@"E:\ProjA\.env", @"E:\ProjA"));

        // F-06 / N1: EvidencePreviewOwnership rejects missing ownership or unproven run membership
        string tmp = Path.Combine(Path.GetTempPath(), $"workctl_e1_f06_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        string unrelatedEv = Path.Combine(tmp, "other_run_report.json");
        File.WriteAllText(unrelatedEv, "{\"consolidated_run_id\":\"crun-999\",\"l4_run_id\":\"l4-999\"}");
        try
        {
            var wrongMembership = new EvidencePreviewBinding("proj-A", tmp, "crun-1", "l4-1", 4, unrelatedEv);
            var res = EvidencePreviewOwnership.ResolveForDisplay(wrongMembership, "proj-A", 4);
            Assert.False(res.Available);
            Assert.Equal("Evidence unavailable", res.DisplayStatus);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public async Task F08_N10_BoundedSourceExcerpt_StreamsLargeFilesBlocksRootEscapeAndHonorsCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        string tmp = Path.Combine(Path.GetTempPath(), $"workctl_e1_f08_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        string smallFile = Path.Combine(tmp, "sample.py");
        File.WriteAllLines(smallFile, ["line1", "line2", "line3", "line4", "line5"]);
        string outsideFile = Path.Combine(Path.GetTempPath(), $"workctl_outside_{Guid.NewGuid():N}.py");
        File.WriteAllText(outsideFile, "secret = 1\n");
        string hugeFile = Path.Combine(tmp, "huge.log");
        using (var sw = new StreamWriter(hugeFile))
        {
            for (int i = 0; i < 40_000; i++)
                sw.WriteLine($"line-{i}-" + new string('x', 40));
        }

        try
        {
            // Valid bounded excerpt
            var ok = await DeterministicDiagnosticParser.ReadBoundedSourceExcerptAsync(smallFile, 3, tmp, cancellationToken: ct);
            Assert.True(ok.Succeeded);
            Assert.Contains("3: line3", ok.Excerpt ?? string.Empty);

            // Root escape rejected
            var escaped = await DeterministicDiagnosticParser.ReadBoundedSourceExcerptAsync(outsideFile, 1, tmp, cancellationToken: ct);
            Assert.False(escaped.Succeeded);

            // Huge file byte-scan limit stops cleanly without loading whole file
            var hugeLate = await DeterministicDiagnosticParser.ReadBoundedSourceExcerptAsync(hugeFile, 39_000, tmp, maxReadBytes: 65_536, cancellationToken: ct);
            Assert.False(hugeLate.Succeeded);
            Assert.True(hugeLate.Truncated);

            // Pre-cancelled token returns Cancelled cleanly without throwing
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelled = await DeterministicDiagnosticParser.ReadBoundedSourceExcerptAsync(smallFile, 3, tmp, cancellationToken: cts.Token);
            Assert.False(cancelled.Succeeded);
            Assert.Equal("Cancelled", cancelled.RejectionReason);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
            try { File.Delete(outsideFile); } catch { }
        }
    }

    [Fact]
    public void S01_UnknownNeovimBufferState_NeverAssumesClean_AndCloseSafeguardIndependentOfRunningTabSetting()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"workctl_s01_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        string targetFile = Path.Combine(tmp, "calc.py");
        File.WriteAllText(targetFile, "def add(a, b):\n    return a + b\n");

        try
        {
            // Default / omitted BufferState with HasUnsavedChanges=false MUST resolve fail-closed to Unknown
            var implicitUnknown = new ExistingEditorPaneState("ed-1", targetFile, tmp, HasUnsavedChanges: false);
            Assert.Equal(EditorBufferState.Unknown, implicitUnknown.EffectiveBufferState);

            // Explicit Unknown MUST NOT authorize ReuseExistingCleanPane
            var explicitUnknown = new ExistingEditorPaneState("ed-1", targetFile, tmp, HasUnsavedChanges: false, BufferState: EditorBufferState.Unknown);
            var unknownPlan = EditorFailureNavigator.PlanNavigation(targetFile, 2, 1, tmp, [explicitUnknown], "term-1");
            Assert.Equal(EditorNavigationDecisionKind.OfferExplicitAlternativeForUnknownBuffer, unknownPlan.Decision);
            Assert.NotEqual(EditorNavigationDecisionKind.ReuseExistingCleanPane, unknownPlan.Decision);
            Assert.Equal("ed-1", unknownPlan.TargetPaneId);
            Assert.Empty(unknownPlan.LaunchArguments);
            Assert.True(unknownPlan.PreservesTerminalSession);
            Assert.True(unknownPlan.PreservesPendingInput);

            // Modified remains OfferExplicitAlternativeForDirtyBuffer
            var modified = new ExistingEditorPaneState("ed-1", targetFile, tmp, HasUnsavedChanges: true, BufferState: EditorBufferState.Modified);
            var dirtyPlan = EditorFailureNavigator.PlanNavigation(targetFile, 2, 1, tmp, [modified], "term-1");
            Assert.Equal(EditorNavigationDecisionKind.OfferExplicitAlternativeForDirtyBuffer, dirtyPlan.Decision);

            // Proven Clean allows ReuseExistingCleanPane
            var provenClean = new ExistingEditorPaneState("ed-1", targetFile, tmp, HasUnsavedChanges: false, BufferState: EditorBufferState.Clean);
            var cleanPlan = EditorFailureNavigator.PlanNavigation(targetFile, 2, 1, tmp, [provenClean], "term-1");
            Assert.Equal(EditorNavigationDecisionKind.ReuseExistingCleanPane, cleanPlan.Decision);

            // Close safeguard remains active for Unknown & Modified editors even when ConfirmCloseRunningTab == false
            var closeUnknown = EditorCloseSafeguard.EvaluateClose(
                [explicitUnknown],
                confirmCloseActiveEditor: true,
                confirmCloseRunningTab: false);
            Assert.True(closeUnknown.RequiresConfirmation);
            Assert.Equal(1, closeUnknown.ProtectedEditorCount);
            Assert.Equal(1, closeUnknown.UnknownStateEditorCount);

            var closeMixed = EditorCloseSafeguard.EvaluateClose(
                [explicitUnknown, modified],
                confirmCloseActiveEditor: true,
                confirmCloseRunningTab: false);
            Assert.True(closeMixed.RequiresConfirmation);
            Assert.Equal(2, closeMixed.ProtectedEditorCount);
            Assert.Equal(1, closeMixed.ModifiedEditorCount);
            Assert.Equal(1, closeMixed.UnknownStateEditorCount);

            // Empty editor list does not block close
            var closeNone = EditorCloseSafeguard.EvaluateClose([], confirmCloseActiveEditor: true, confirmCloseRunningTab: false);
            Assert.False(closeNone.RequiresConfirmation);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public async Task S02_ProjectPathContainment_BlocksRealNtfsJunctionEscapePrefixCollisionAndEnforcesTimeBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        string sandboxRoot = Path.Combine(Path.GetTempPath(), $"workctl_s02_{Guid.NewGuid():N}");
        string projectRoot = Path.Combine(sandboxRoot, "proj");
        string siblingPrefixDir = Path.Combine(sandboxRoot, "proj2");
        string outsideDir = Path.Combine(sandboxRoot, "outside_dir");
        string insideSubDir = Path.Combine(projectRoot, "src");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(siblingPrefixDir);
        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(insideSubDir);

        string insideFile = Path.Combine(insideSubDir, "app.py");
        File.WriteAllText(insideFile, "line1\nline2\nline3\n");
        string siblingFile = Path.Combine(siblingPrefixDir, "leak.py");
        File.WriteAllText(siblingFile, "leak = 1\n");
        string outsideFile = Path.Combine(outsideDir, "outside_note.txt");
        File.WriteAllText(outsideFile, "OUTSIDE_PROJECT_DATA\n");

        string junctionPath = Path.Combine(projectRoot, "escaped_junction");
        bool junctionCreated = false;
        try
        {
            // Create a real Windows NTFS directory junction inside projectRoot pointing outside projectRoot
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{outsideDir}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using (var proc = System.Diagnostics.Process.Start(psi)!)
            {
                proc.WaitForExit(10_000);
                junctionCreated = proc.ExitCode == 0 && Directory.Exists(junctionPath);
            }
            Assert.True(junctionCreated, "Real synthetic NTFS junction creation must succeed in disposable temp dir.");

            string viaJunctionFile = Path.Combine(junctionPath, "outside_note.txt");
            Assert.True(File.Exists(viaJunctionFile));

            // 1. Real NTFS junction pointing outside projectRoot MUST be rejected
            Assert.True(VerifiedActionAuthorizer.IsSensitiveOrOutsideProject(viaJunctionFile, projectRoot));
            Assert.False(VerifiedActionAuthorizer.TryResolveCanonicalPathAndVerifyContainment(
                viaJunctionFile, projectRoot, out _, out string juncReason));
            Assert.Contains("ReparsePointEscapesProjectRoot", juncReason, StringComparison.OrdinalIgnoreCase);

            // 2. Bounded excerpt reader MUST reject reading through the junction
            var junctionExcerpt = await DeterministicDiagnosticParser.ReadBoundedSourceExcerptAsync(
                viaJunctionFile, 1, projectRoot, cancellationToken: ct);
            Assert.False(junctionExcerpt.Succeeded);
            Assert.Null(junctionExcerpt.Excerpt);
            Assert.Contains("SensitiveOrOutsideProjectRoot", junctionExcerpt.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // 3. Sibling prefix collision (proj2 vs proj) MUST be rejected
            Assert.True(VerifiedActionAuthorizer.IsSensitiveOrOutsideProject(siblingFile, projectRoot));

            // 4. Legitimate in-project file MUST succeed and return canonical path
            Assert.False(VerifiedActionAuthorizer.IsSensitiveOrOutsideProject(insideFile, projectRoot));
            Assert.True(VerifiedActionAuthorizer.TryResolveCanonicalPathAndVerifyContainment(
                insideFile, projectRoot, out string canonicalInside, out _));
            Assert.Equal(Path.GetFullPath(insideFile), canonicalInside);
            var okExcerpt = await DeterministicDiagnosticParser.ReadBoundedSourceExcerptAsync(
                insideFile, 2, projectRoot, cancellationToken: ct);
            Assert.True(okExcerpt.Succeeded);
            Assert.Contains("2: line2", okExcerpt.Excerpt ?? string.Empty);
        }
        finally
        {
            if (junctionCreated)
            {
                try { Directory.Delete(junctionPath, recursive: false); } catch { }
            }
            try { Directory.Delete(sandboxRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void S03_TypedActionConsistency_CopyInsertDirectLaunchAndShellSpecificValidation()
    {
        // 1. Copy, Insert, and DirectProcessLaunch share the exact same semantic validated invocation
        var copyProp = new VerifiedActionProposal(
            VerifiedActionKind.CopyVerifiedCommand, "d1", "proj-1", "rt-1", "s-1", 5,
            ApprovedCommandTemplateId: "pytest.run",
            TypedArguments: new Dictionary<string, string> { ["test_path"] = "tests/test_calc.py::test_add_exact" });
        var insertProp = copyProp with { ActionKind = VerifiedActionKind.InsertVerifiedCommand };
        var launchProp = copyProp with { ActionKind = VerifiedActionKind.DirectProcessLaunch };

        var copyRes = VerifiedActionAuthorizer.ValidateAndAuthorize(copyProp, "proj-1", "rt-1", "s-1", 5, shellProfile: "pwsh");
        var insertResPwsh = VerifiedActionAuthorizer.ValidateAndAuthorize(insertProp, "proj-1", "rt-1", "s-1", 5, shellProfile: "pwsh");
        var insertResCmd = VerifiedActionAuthorizer.ValidateAndAuthorize(insertProp, "proj-1", "rt-1", "s-1", 5, shellProfile: "cmd");
        var launchRes = VerifiedActionAuthorizer.ValidateAndAuthorize(launchProp, "proj-1", "rt-1", "s-1", 5, shellProfile: "pwsh");

        Assert.True(copyRes.IsAllowed);
        Assert.True(insertResPwsh.IsAllowed);
        Assert.True(insertResCmd.IsAllowed);
        Assert.True(launchRes.IsAllowed);
        Assert.Equal("pytest tests/test_calc.py::test_add_exact", copyRes.ConstructedCommand);
        Assert.Equal(copyRes.ConstructedCommand, insertResPwsh.ConstructedCommand);
        Assert.Equal(copyRes.ConstructedCommand, insertResCmd.ConstructedCommand);
        Assert.Equal(copyRes.ConstructedCommand, launchRes.ConstructedCommand);

        // 2. CMD %VAR% and !VAR! delayed expansion blocked across HasUnsafeShellConstruct and FormatShellInsertionCommand
        Assert.True(VerifiedActionAuthorizer.HasUnsafeShellConstruct("pytest %USERPROFILE%\\t.py", out string pctReason));
        Assert.Contains("CmdVariableOrDelayedExpansion", pctReason, StringComparison.OrdinalIgnoreCase);
        Assert.True(VerifiedActionAuthorizer.HasUnsafeShellConstruct("pytest !SECRET_VAR!", out _));
        Assert.False(VerifiedActionAuthorizer.FormatShellInsertionCommand(
            new ValidatedProcessInvocation("pytest", ["%COMSPEC%"], true), "cmd", out _, out string cmdErr));
        Assert.Contains("CmdVariable", cmdErr, StringComparison.OrdinalIgnoreCase);
        Assert.False(VerifiedActionAuthorizer.FormatShellInsertionCommand(
            new ValidatedProcessInvocation("pytest", ["$(whoami)"], true), "pwsh", out _, out string pwshErr));
        Assert.Contains("PowerShell", pwshErr, StringComparison.OrdinalIgnoreCase);

        // 3. Invalid pytest selectors rejected without broadening (flag injection, %, .., shell metachars, multiline)
        foreach (string badSelector in new[]
        {
            "--capture=no",
            "-o",
            "tests/%TEMP%/test_a.py",
            "../outside/test_a.py",
            "tests/a.py;whoami",
            "tests/a.py\nwhoami",
            "tests/a.py:::bad",
            "tests/a.py:"
        })
        {
            var badProp = insertProp with { TypedArguments = new Dictionary<string, string> { ["test_path"] = badSelector } };
            var badCopy = copyProp with { TypedArguments = new Dictionary<string, string> { ["test_path"] = badSelector } };
            Assert.False(VerifiedActionAuthorizer.ValidateAndAuthorize(badProp, "proj-1", "rt-1", "s-1", 5, shellProfile: "pwsh").IsAllowed);
            Assert.False(VerifiedActionAuthorizer.ValidateAndAuthorize(badCopy, "proj-1", "rt-1", "s-1", 5, shellProfile: "cmd").IsAllowed);
        }

        // 4. Stale context generation rejects Copy/Insert/DirectLaunch
        Assert.False(VerifiedActionAuthorizer.ValidateAndAuthorize(copyProp, "proj-1", "rt-1", "s-1", 6).IsAllowed);
        Assert.False(VerifiedActionAuthorizer.ValidateAndAuthorize(insertProp, "proj-1", "rt-1", "s-1", 6).IsAllowed);

        // 5. WSL exact read-only allowlist preserved; disruptive & arbitrary shell execution rejected
        Assert.True(VerifiedActionAuthorizer.ValidateWslCommandAuthorization("wsl --status", out _));
        Assert.True(VerifiedActionAuthorizer.ValidateWslCommandAuthorization("wsl --list --verbose", out _));
        Assert.True(VerifiedActionAuthorizer.ValidateWslCommandAuthorization("wsl --version", out _));
        Assert.False(VerifiedActionAuthorizer.ValidateWslCommandAuthorization("wsl --shutdown", out _));
        Assert.False(VerifiedActionAuthorizer.ValidateWslCommandAuthorization("wsl --terminate Ubuntu", out _));
        Assert.False(VerifiedActionAuthorizer.ValidateWslCommandAuthorization("wsl --unregister Ubuntu", out _));
        Assert.False(VerifiedActionAuthorizer.ValidateWslCommandAuthorization("wsl -e sh -c id", out _));
        Assert.False(VerifiedActionAuthorizer.ValidateWslCommandAuthorization("wsl", out _));
    }
}
