using WorkCtlNext.Assistant;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R81EUnifiedFailureWorkflowTests
{
    [Fact]
    public void E1_DeterministicDiagnosticParser_ParsesCSharpRustPytestPythonAndUtavo()
    {
        string csOut = @"E:\Proj\Program.cs(12,19): error CS0103: The name 'foo' does not exist in the current context [E:\Proj\Demo.csproj]";
        var csDiags = DeterministicDiagnosticParser.ParseOutput(csOut, "dotnet build", "proj-cs", @"E:\Proj", "dotnet");
        Assert.Single(csDiags);
        Assert.Equal(DiagnosticSourceKind.CSharpCompiler, csDiags[0].SourceKind);
        Assert.Equal(DiagnosticProvenance.Observed, csDiags[0].Provenance);
        Assert.Equal("CS0103", csDiags[0].DiagnosticCode);
        Assert.Equal(12, csDiags[0].Line);
        Assert.Equal(19, csDiags[0].Column);
        Assert.Equal("The name does not exist in the current context.", csDiags[0].AuthoritativeExplanation);

        string rsOut = "error[E0382]: borrow of moved value: `s`\n --> src/main.rs:4:20";
        var rsDiags = DeterministicDiagnosticParser.ParseOutput(rsOut, "cargo build", "proj-rs", @"E:\RustProj", "rust");
        Assert.Single(rsDiags);
        Assert.Equal(DiagnosticSourceKind.RustCompiler, rsDiags[0].SourceKind);
        Assert.Equal("E0382", rsDiags[0].DiagnosticCode);
        Assert.Equal(4, rsDiags[0].Line);
        Assert.Equal(20, rsDiags[0].Column);
        Assert.Contains("moved value", rsDiags[0].AuthoritativeExplanation!, StringComparison.OrdinalIgnoreCase);

        string ptOut = "FAILED tests/test_calc.py::test_sum - AssertionError: assert 41 == 42\ntests/test_calc.py:9: AssertionError\nE   assert 41 == 42";
        var ptDiags = DeterministicDiagnosticParser.ParseOutput(ptOut, "pytest", "proj-py", @"E:\PyProj", "python");
        Assert.Single(ptDiags);
        Assert.Equal(DiagnosticSourceKind.PytestAssertion, ptDiags[0].SourceKind);
        Assert.Equal("42", ptDiags[0].ExpectedValue);
        Assert.Equal("41", ptDiags[0].ActualValue);
        Assert.Equal(9, ptDiags[0].Line);

        string pyTb = "Traceback (most recent call last):\n  File \"app.py\", line 17, in main\nNameError: name 'x' is not defined";
        var pyDiags = DeterministicDiagnosticParser.ParseOutput(pyTb, "python app.py", "proj-py", @"E:\PyProj", "python");
        Assert.Single(pyDiags);
        Assert.Equal(DiagnosticSourceKind.PythonTraceback, pyDiags[0].SourceKind);
        Assert.Equal("NameError", pyDiags[0].DiagnosticCode);
        Assert.Equal(17, pyDiags[0].Line);

        var receipt = new UtavoVerifyReceiptSummary(false, false, "cons-run-1", "FAILED", @"E:\Ev\run1.json", "1 failed", ProjectId: "proj-u", L4RunIds: ["l4-run-9"], SelectedSuiteIds: ["unit-suite"]);
        var loc = new UtavoFailureLocation(@"E:\UProj\tests\t.py", 22, "test_case_1", "assert 1 == 2", "l4-run-9");
        var uDiag = DeterministicDiagnosticParser.FromUtavoFailure(receipt, loc, @"E:\UProj", "python");
        Assert.Equal(DiagnosticSourceKind.UtavoTestFailure, uDiag.SourceKind);
        Assert.Equal("cons-run-1", uDiag.ConsolidatedRunId);
        Assert.Equal("l4-run-9", uDiag.L4RunId);
        Assert.Equal(22, uDiag.Line);
    }

    [Fact]
    public void E1_DiagnosticOwnership_ProjectSwitchDoesNotRebindOldDiagnostic()
    {
        string csOut = @"E:\ProjA\Program.cs(5,1): error CS0103: missing [E:\ProjA\A.csproj]";
        var diags = DeterministicDiagnosticParser.ParseOutput(
            csOut, "dotnet build", projectId: "proj-A", canonicalProjectRoot: @"E:\ProjA",
            effectiveRuntimeId: "dotnet", currentDisplayProjectId: "proj-B");

        Assert.Single(diags);
        Assert.Equal("proj-A", diags[0].ProjectId);
        Assert.NotNull(diags[0].Ownership);
        Assert.False(diags[0].Ownership!.IsOwnedByCurrentDisplayContext);
    }

    [Theory]
    [InlineData("dotnet build & calc.exe")]
    [InlineData("dotnet build\ncalc.exe")]
    [InlineData("dotnet build\rcalc.exe")]
    [InlineData("dotnet ^build")]
    [InlineData("iex (New-Object Net.WebClient).DownloadString('x')")]
    [InlineData("Invoke-Expression 'whoami'")]
    [InlineData("powershell -EncodedCommand AAA")]
    [InlineData("pwsh -c whoami")]
    [InlineData("cmd /c dir")]
    [InlineData("dotnet build $(whoami)")]
    [InlineData("printenv")]
    [InlineData("Get-ChildItem Env:")]
    [InlineData("gci env:")]
    [InlineData("dir env:")]
    [InlineData("set")]
    [InlineData("env")]
    [InlineData("[Environment]::GetEnvironmentVariables()")]
    [InlineData("cat .env")]
    public void E1_ShellSpecificSafety_BlocksAllR81DCarryoverBypassVectors(string unsafeCmd)
    {
        Assert.True(VerifiedActionAuthorizer.HasUnsafeShellConstruct(unsafeCmd, out string reason), $"Expected blocked: {unsafeCmd}");
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void E1_TypedActionContracts_ConstructsHostOwnedCommandAndRejectsContextDriftAndSensitiveAiTargets()
    {
        var validProp = new VerifiedActionProposal(
            VerifiedActionKind.InsertVerifiedCommand, "diag-1", "proj-A", "dotnet", "sess-1", 5,
            ApprovedCommandTemplateId: "dotnet.build", OriginatedFromAi: true);

        var ok = VerifiedActionAuthorizer.ValidateAndAuthorize(validProp, "proj-A", "dotnet", "sess-1", 5, @"E:\ProjA");
        Assert.True(ok.IsAllowed);
        Assert.Equal("dotnet build", ok.ConstructedCommand);

        var drift = VerifiedActionAuthorizer.ValidateAndAuthorize(validProp, "proj-B", "dotnet", "sess-1", 5, @"E:\ProjB");
        Assert.False(drift.IsAllowed);
        Assert.Equal("ContextDriftOrMissingOwnershipRejected", drift.RejectionReason);

        var unapproved = validProp with { ApprovedCommandTemplateId = "freeform.shell" };
        var rej = VerifiedActionAuthorizer.ValidateAndAuthorize(unapproved, "proj-A", "dotnet", "sess-1", 5, @"E:\ProjA");
        Assert.False(rej.IsAllowed);

        var aiSensitiveOpen = new VerifiedActionProposal(
            VerifiedActionKind.OpenFailureLocation, "diag-1", "proj-A", "dotnet", "sess-1", 5,
            TargetFilePath: @"E:\ProjA\" + ".env", OriginatedFromAi: true);
        var sensRes = VerifiedActionAuthorizer.ValidateAndAuthorize(aiSensitiveOpen, "proj-A", "dotnet", "sess-1", 5, @"E:\ProjA");
        Assert.False(sensRes.IsAllowed);
    }

    [Fact]
    public void E2_FailureMarkerAndExactNeovimNavigation_HandlesDirtyBuffersSpacesUnicodeAndSameNamedFiles()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_e2_nav_{Guid.NewGuid():N}");
        string projA = Path.Combine(tempRoot, "Project A \u03B1");
        string projB = Path.Combine(tempRoot, "Project B");
        Directory.CreateDirectory(projA);
        Directory.CreateDirectory(projB);
        string fileA = Path.Combine(projA, "Program.cs");
        string fileB = Path.Combine(projB, "Program.cs");
        File.WriteAllText(fileA, "Console.WriteLine(missingA);\n");
        File.WriteAllText(fileB, "Console.WriteLine(missingB);\n");

        try
        {
            var diagA = DeterministicDiagnosticParser.ParseOutput(
                $"{fileA}(1,19): error CS0103: missingA [A.csproj]", "dotnet build", "proj-A", projA, "dotnet")[0];
            var marker = ContextualFailureMarkerModel.FromDiagnostic(diagA);
            Assert.Equal("Failed", marker.FailureStatus);
            Assert.Equal("CS0103", marker.CodeOrTestName);
            Assert.Equal("Open failure", marker.PrimaryActionLabel);
            Assert.Equal("Explain", marker.SecondaryActionLabel);
            Assert.False(marker.DetailsExpandedByDefault);
            Assert.True(marker.CanOpenLocation);

            // Clean existing pane for Project A reuses pane A (not B) ONLY when explicitly proven Clean
            var panes = new List<ExistingEditorPaneState>
            {
                new("pane-B", fileB, projB, HasUnsavedChanges: false, BufferState: EditorBufferState.Clean),
                new("pane-A", fileA, projA, HasUnsavedChanges: false, BufferState: EditorBufferState.Clean)
            };
            var reusePlan = EditorFailureNavigator.PlanNavigation(fileA, 1, 19, projA, panes, "term-pane-1");
            Assert.Equal(EditorNavigationDecisionKind.ReuseExistingCleanPane, reusePlan.Decision);
            Assert.Equal("pane-A", reusePlan.TargetPaneId);
            Assert.Equal("term-pane-1", reusePlan.ReturnFocusPaneId);
            Assert.True(reusePlan.PreservesTerminalSession);
            Assert.True(reusePlan.PreservesPendingInput);

            // Dirty buffer protection: offers explicit alternative without discarding unsaved changes
            var dirtyPanes = new List<ExistingEditorPaneState> { new("pane-A", fileA, projA, HasUnsavedChanges: true) };
            var dirtyPlan = EditorFailureNavigator.PlanNavigation(fileA, 1, 19, projA, dirtyPanes, "term-pane-1");
            Assert.Equal(EditorNavigationDecisionKind.OfferExplicitAlternativeForDirtyBuffer, dirtyPlan.Decision);

            // New launch uses exact +call cursor(1,19) and canonical path
            var launchPlan = EditorFailureNavigator.PlanNavigation(fileA, 1, 19, projA, [], "term-pane-1");
            Assert.Equal(EditorNavigationDecisionKind.LaunchNewEditorPane, launchPlan.Decision);
            Assert.Contains("+call cursor(1,19)", launchPlan.LaunchArguments);
            Assert.Equal(Path.GetFullPath(fileA), launchPlan.NormalizedFilePath);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void E3_UtavoRerunAndPreviewOwnership_EnforcesExplicitAuthSuiteExecutionAndNoCrossRunSubstitution()
    {
        var prev = new UtavoVerifyReceiptSummary(false, false, "run-1", "FAILED", @"E:\Ev\missing.json", "Failed",
            ProjectId: "proj-A", ConsolidatedPlanId: "plan-1", Approved: true, Policy: "strict", Seed: 42,
            SelectedSuiteIds: ["suite-1"], L4RunIds: ["l4-1"]);

        // Never auto-executes on save without explicit user authorization; R8.1E.1 (F-03) always requires a fresh plan
        var unauth = UtavoRerunCoordinator.CreateExplicitRerunRequest(prev, "python", @"E:\db\iso.db", "test_add", previousApprovalStale: false, explicitUserAuthorized: false);
        Assert.False(unauth.CanExecuteNow);
        Assert.True(unauth.RequiresNewPlan);

        // Stale approval forces new plan and cannot execute until fresh plan is approved
        var stale = UtavoRerunCoordinator.CreateExplicitRerunRequest(prev, "python", @"E:\db\iso.db", "test_add", previousApprovalStale: true, explicitUserAuthorized: true);
        Assert.False(stale.CanExecuteNow);
        Assert.True(stale.RequiresNewPlan);
        Assert.Null(stale.PreviousPlanId);

        // Never displays PASSED when no project suite executed
        var noSuite = new UtavoVerifyReceiptSummary(true, false, "run-2", "PASSED", null, "Central only", ProjectId: "proj-A", SelectedSuiteIds: [], L4RunIds: []);
        var cmpNoSuite = UtavoRerunCoordinator.CompareRuns(prev, noSuite, "test_add");
        Assert.False(cmpNoSuite.CanDisplayPassed);
        Assert.Equal("NOT_COMPARABLE", cmpNoSuite.CurrentVerdict);
        Assert.Equal("CurrentProjectSuiteNotExecuted", cmpNoSuite.IncomparabilityReason);

        // Missing evidence -> "Evidence unavailable", never substitutes another run
        var missingBinding = new EvidencePreviewBinding("proj-A", @"E:\ProjA", "run-1", "l4-1", 3, @"E:\Ev\nonexistent_r81e.json");
        var missingRes = EvidencePreviewOwnership.ResolveForDisplay(missingBinding, "proj-A", 3);
        Assert.False(missingRes.Available);
        Assert.Equal("Evidence unavailable", missingRes.DisplayStatus);

        // Cross-project switch -> "Evidence unavailable"
        var crossRes = EvidencePreviewOwnership.ResolveForDisplay(missingBinding, "proj-B", 3);
        Assert.False(crossRes.Available);
        Assert.Contains("ProjectOwnershipMismatch", crossRes.RejectionReason);
    }

    [Fact]
    public void E4_StreamingTrustBoundary_BlocksActionableControlsBeforeValidationAndRejectsStale()
    {
        var explaining = StreamingTrustBoundary.BeginExplaining(contextGeneration: 4);
        Assert.Equal(StreamingTrustPhase.Explaining, explaining.Phase);
        Assert.False(explaining.ActionableControlsEnabled);
        Assert.False(explaining.InsertionAllowed);

        var partial = StreamingTrustBoundary.FromUnverifiedTokenDelta("Try running dotnet build", requestGen: 4, currentGen: 4);
        Assert.Equal(StreamingTrustPhase.UnverifiedPartial, partial.Phase);
        Assert.False(partial.ActionableControlsEnabled);
        Assert.False(partial.InsertionAllowed);

        var resp = new AssistantResponse("Explanation", "dotnet build", "PowerShell7", @"E:\ProjA", "local-llm", [], "ReadOnly", "Exp", []);
        var staleDone = StreamingTrustBoundary.CompleteValidated(resp, hostActionValidated: true, requestGen: 4, currentGen: 5);
        Assert.Equal(StreamingTrustPhase.StaleRejected, staleDone.Phase);
        Assert.False(staleDone.InsertionAllowed);

        var validDone = StreamingTrustBoundary.CompleteValidated(resp, hostActionValidated: true, requestGen: 4, currentGen: 4);
        Assert.Equal(StreamingTrustPhase.ValidatedReady, validDone.Phase);
        Assert.True(validDone.ActionableControlsEnabled);
        Assert.True(validDone.InsertionAllowed);
    }

    [Theory]
    [InlineData("wsl.status", "wsl --status", "--status")]
    [InlineData("wsl.list_verbose", "wsl --list --verbose", "--list")]
    [InlineData("wsl.version", "wsl --version", "--version")]
    public void E1_WslActionAuthorization_AllowsTypedReadOnlyInspectionAndValidatedArgumentList(
        string templateId, string expectedCommand, string expectedFirstArg)
    {
        var proposal = new VerifiedActionProposal(
            VerifiedActionKind.InsertVerifiedCommand, "diag-wsl", "proj-A", "native", "sess-1", 1,
            ApprovedCommandTemplateId: templateId);
        var res = VerifiedActionAuthorizer.ValidateAndAuthorize(proposal, "proj-A", "native", "sess-1", 1);
        Assert.True(res.IsAllowed);
        Assert.Equal(expectedCommand, res.ConstructedCommand);
        Assert.True(VerifiedActionAuthorizer.ValidateWslCommandAuthorization(expectedCommand, out _));

        // Direct process launch helper uses validated ArgumentList (no shell interpolation)
        Assert.True(VerifiedActionAuthorizer.TryBuildValidatedProcessInvocation(templateId, null, out var inv, out var rej));
        Assert.NotNull(inv);
        Assert.Null(rej);
        Assert.Equal("wsl", inv!.Executable);
        Assert.True(inv.IsReadOnly);
        Assert.Equal(expectedFirstArg, inv.ArgumentList[0]);
    }

    [Theory]
    [InlineData("wsl --shutdown", "DisruptiveWslOperationRejected")]
    [InlineData("wsl --terminate Ubuntu", "DisruptiveWslOperationRejected")]
    [InlineData("wsl -t Ubuntu", "DisruptiveWslOperationRejected")]
    [InlineData("wsl --unregister Ubuntu", "DisruptiveWslOperationRejected")]
    [InlineData("wsl -e bash -c id", "NestedWslShellInvocationRejected")]
    [InlineData("wsl --exec sh -c whoami", "NestedWslShellInvocationRejected")]
    [InlineData("wsl", "NestedWslShellInvocationRejected")]
    [InlineData("wsl --status --extra", "UnapprovedWslArgumentsRejected")]
    [InlineData("wsl -d Ubuntu ls", "UnapprovedWslArgumentsRejected")]
    public void E1_WslActionAuthorization_RejectsDisruptiveNestedAndUnexpectedArguments(
        string unsafeWslCommand, string expectedReasonPrefix)
    {
        Assert.False(VerifiedActionAuthorizer.ValidateWslCommandAuthorization(unsafeWslCommand, out string wslReason));
        Assert.StartsWith(expectedReasonPrefix, wslReason);
        Assert.True(VerifiedActionAuthorizer.HasUnsafeShellConstruct(unsafeWslCommand, out _));

        // Terminal insertion / independent LLM validation also rejects disruptive/nested WSL commands
        var ctx = new WorkstationContextSnapshot("PowerShell7", @"E:\ProjA", null, null, null, false, "proj-A", "ProjA", [], [], "dotnet", null, null);
        var det = new AssistantResponse("Check WSL", null, "PowerShell7", @"E:\ProjA", "workctl", [], "ReadOnly", "Exp", []);
        var resp = new AssistantResponse("WSL action", unsafeWslCommand, "PowerShell7", @"E:\ProjA", "local-llm", [], "Mutating", "Exp", []);
        Assert.False(WorkCtlAssistantService.ValidateLlmEnrichmentAgainstDeterministic(det, resp, ctx, null, out string insReason));
        Assert.False(string.IsNullOrWhiteSpace(insReason));
    }

    [Fact]
    public void E1_WslAndProcessInvocation_RejectsUnexpectedArgsAndSensitiveTargets_NeverAutoExecutes()
    {
        // Unexpected argument to read-only WSL template rejected
        Assert.False(VerifiedActionAuthorizer.TryBuildValidatedProcessInvocation(
            "wsl.status", new Dictionary<string, string> { ["extra"] = "--shutdown" }, out _, out string? rej1));
        Assert.Equal("UnexpectedArgumentsRejected", rej1);

        // Sensitive target in pytest.run ArgumentList rejected
        Assert.False(VerifiedActionAuthorizer.TryBuildValidatedProcessInvocation(
            "pytest.run", new Dictionary<string, string> { ["test_path"] = "../.env" }, out _, out string? rej2));
        Assert.Equal("SensitiveOrUnsafeArgumentRejected", rej2);

        // Sensitive target in WSL command rejected
        Assert.True(VerifiedActionAuthorizer.HasUnsafeShellConstruct("wsl --status .env", out string sensReason));
        Assert.False(string.IsNullOrWhiteSpace(sensReason));

        // VerifiedActionKind contains only explicit user-triggered actions (no automatic execution kind)
        Assert.DoesNotContain("AutoExecute", Enum.GetNames<VerifiedActionKind>());
    }

    [Fact]
    public void E3_RealUtavoFailToPassReceipt_DrivesProductionNavigationPreviewAndAllNegativeControls()
    {
        string projRoot = Path.Combine(Path.GetTempPath(), $"workctl_r81e_utavo_neg_{Guid.NewGuid():N}");
        string otherProjRoot = Path.Combine(Path.GetTempPath(), $"workctl_r81e_utavo_other_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(projRoot, "tests"));
        Directory.CreateDirectory(Path.Combine(otherProjRoot, "tests"));
        string testFile = Path.Combine(projRoot, "tests", "test_calc.py");
        string otherSameNamedFile = Path.Combine(otherProjRoot, "tests", "test_calc.py");
        string evRun1File = Path.Combine(projRoot, "utavo_l4_run1_stdout.log");
        File.WriteAllText(testFile, "from calc import add\n\ndef test_add_exact():\n    assert add(20, 22) == 42\n");
        File.WriteAllText(otherSameNamedFile, "# other project same-named file\n");
        File.WriteAllText(evRun1File, "tests\\test_calc.py:4: AssertionError: assert 41 == 42\n");

        try
        {
            const string projId = "703b8dac-1882-4f22-8a03-1d1d253a3315";
            const string suiteId = "03b503ca-fe4e-4b0c-8283-6631b3697ca7";
            const string crun1 = "6cb97ae2-8c9f-4ba2-a572-0e4ba4c1d2cf";
            const string l4Run1 = "19f4a59b-b6f0-427f-b34b-5f41a91351c2";
            const string crun2 = "34363261-ecf9-4365-8f2a-f7c1badad79d";
            const string l4Run2 = "60ce37b6-c2d8-45e5-984b-0236281ecda2";

            // 1. Parse actual observed UTAVO Run 1 failure output into VerifiedDiagnosticRecord
            string observedFailure = "FAILED tests/test_calc.py::test_add_exact - AssertionError: assert 41 == 42\ntests/test_calc.py:4: AssertionError";
            var diags = DeterministicDiagnosticParser.ParseOutput(
                observedFailure,
                "utavo verify run 703b8dac-1882-4f22-8a03-1d1d253a3315 --approve",
                projId,
                projRoot,
                "native:host_runtime",
                consolidatedRunId: crun1,
                l4RunId: l4Run1,
                evidenceReference: evRun1File);
            Assert.NotEmpty(diags);
            var diag = diags[0];
            Assert.Equal(projId, diag.ProjectId);
            Assert.Equal(4, diag.Line);
            Assert.Equal(crun1, diag.ConsolidatedRunId);
            Assert.Equal(l4Run1, diag.L4RunId);

            // 2. Editor navigation resolves exact file + line; same-named file in other project NEVER matches
            var openOtherPane = new ExistingEditorPaneState("pane-other", otherSameNamedFile, otherProjRoot, HasUnsavedChanges: false);
            var navPlan = EditorFailureNavigator.PlanNavigation(testFile, diag.Line ?? 4, 1, projRoot, [openOtherPane], "term-pane-1");
            Assert.Equal(EditorNavigationDecisionKind.LaunchNewEditorPane, navPlan.Decision);
            Assert.Equal(Path.GetFullPath(testFile), navPlan.NormalizedFilePath);
            Assert.Contains("+call cursor(4,1)", navPlan.LaunchArguments);

            // 3. Evidence preview ownership resolves Run 1 evidence cleanly (with proven run membership)
            string evRun1Owned = Path.Combine(projRoot, $"evidence_{crun1}_{l4Run1}.json");
            File.WriteAllText(evRun1Owned, $"{{\"consolidated_run_id\":\"{crun1}\",\"l4_run_id\":\"{l4Run1}\"}}");
            string evRun2Owned = Path.Combine(projRoot, $"evidence_{crun2}_{l4Run2}.json");
            File.WriteAllText(evRun2Owned, $"{{\"consolidated_run_id\":\"{crun2}\",\"l4_run_id\":\"{l4Run2}\"}}");
            var evBinding = new EvidencePreviewBinding(projId, projRoot, crun1, l4Run1, 10, evRun1Owned);
            var evOk = EvidencePreviewOwnership.ResolveForDisplay(evBinding, projId, 10);
            Assert.True(evOk.Available);

            // 4. UtavoRerunCoordinator records explicit rerun + fail-to-pass comparison
            var prevReceipt = new UtavoVerifyReceiptSummary(false, false, crun1, "not_accepted", evRun1Owned, "L4 failed",
                ProjectId: projId, ConsolidatedPlanId: "plan-1", Approved: true, Policy: "qualification_first", Seed: 20260412,
                SelectedSuiteIds: [suiteId], L4RunIds: [l4Run1]);
            var currReceipt = new UtavoVerifyReceiptSummary(true, false, crun2, "accepted", evRun2Owned, "L4 passed",
                ProjectId: projId, ConsolidatedPlanId: "plan-2", Approved: true, Policy: "qualification_first", Seed: 20260412,
                SelectedSuiteIds: [suiteId], L4RunIds: [l4Run2]);
            var rerunReq = UtavoRerunCoordinator.CreateExplicitRerunRequest(prevReceipt, "native:host_runtime", @"E:\db\utavo_isolated_e2e.db", "tests/test_calc.py::test_add_exact", previousApprovalStale: false, explicitUserAuthorized: true);
            Assert.True(rerunReq.RequiresNewPlan);
            Assert.False(rerunReq.CanExecuteNow);
            Assert.Contains(suiteId, rerunReq.SuiteSelection);
            var cmp = UtavoRerunCoordinator.CompareRuns(
                prevReceipt, currReceipt, "tests/test_calc.py::test_add_exact",
                previousRuntimeId: "native:host_runtime", currentRuntimeId: "native:host_runtime",
                previousDatabasePath: @"E:\db\utavo_isolated_e2e.db", currentDatabasePath: @"E:\db\utavo_isolated_e2e.db",
                previousTestOutcomes: new Dictionary<string, string> { ["tests/test_calc.py::test_add_exact"] = "FAILED" },
                currentTestOutcomes: new Dictionary<string, string> { ["tests/test_calc.py::test_add_exact"] = "PASSED" });
            Assert.True(cmp.CanDisplayPassed);

            // 5. All 7 Negative Controls actively exercise rejection paths:
            // (a) Wrong project
            var wrongProj = VerifiedActionAuthorizer.ValidateAndAuthorize(
                new VerifiedActionProposal(VerifiedActionKind.OpenFailureLocation, diag.DiagnosticId, projId, "native:host_runtime", "sess-utavo", 10, TargetFilePath: testFile, TargetLine: 4),
                currentProjectId: "other-proj", currentRuntimeId: "native:host_runtime", currentSessionId: "sess-utavo", currentContextGeneration: 10, currentProjectRoot: projRoot);
            Assert.False(wrongProj.IsAllowed);
            Assert.Contains(wrongProj.DriftReasons, d => d.StartsWith("ProjectDrift:"));

            // (b) Wrong file (outside project root from AI)
            var wrongFile = VerifiedActionAuthorizer.ValidateAndAuthorize(
                new VerifiedActionProposal(VerifiedActionKind.OpenFailureLocation, diag.DiagnosticId, projId, "native:host_runtime", "sess-utavo", 10, TargetFilePath: otherSameNamedFile, TargetLine: 4, OriginatedFromAi: true),
                projId, "native:host_runtime", "sess-utavo", 10, projRoot);
            Assert.False(wrongFile.IsAllowed);
            Assert.Equal("SensitiveOrOutOfScopeTargetRejected", wrongFile.RejectionReason);

            // (c) Wrong L4 run / context drift on evidence preview
            var wrongRunPreview = EvidencePreviewOwnership.ResolveForDisplay(evBinding, projId, 11);
            Assert.False(wrongRunPreview.Available);
            Assert.Equal("Evidence unavailable", wrongRunPreview.DisplayStatus);

            // (d) Missing evidence
            var missingEv = EvidencePreviewOwnership.ResolveForDisplay(
                new EvidencePreviewBinding(projId, projRoot, crun1, l4Run1, 10, Path.Combine(projRoot, "missing_evidence.log")),
                projId, 10);
            Assert.False(missingEv.Available);
            Assert.Equal("Evidence unavailable", missingEv.DisplayStatus);

            // (e) Stale context generation
            var staleGen = VerifiedActionAuthorizer.ValidateAndAuthorize(
                new VerifiedActionProposal(VerifiedActionKind.RequestExplicitRerun, diag.DiagnosticId, projId, "native:host_runtime", "sess-utavo", 10),
                projId, "native:host_runtime", "sess-utavo", currentContextGeneration: 12, currentProjectRoot: projRoot);
            Assert.False(staleGen.IsAllowed);
            Assert.Contains(staleGen.DriftReasons, d => d.StartsWith("ContextGenerationDrift:"));

            // (f) Different suite comparison / missing L4 suite execution
            var diffSuiteReceipt = currReceipt with { SelectedSuiteIds = ["different-suite-id"], L4RunIds = [] };
            var cmpDiffSuite = UtavoRerunCoordinator.CompareRuns(prevReceipt, diffSuiteReceipt, "tests/test_calc.py::test_add_exact");
            Assert.False(cmpDiffSuite.CanDisplayPassed);

            // (g) Same-named file in another project never reuses the other project's pane
            Assert.NotEqual(Path.GetFullPath(otherSameNamedFile), navPlan.NormalizedFilePath);
        }
        finally
        {
            if (Directory.Exists(projRoot)) Directory.Delete(projRoot, true);
            if (Directory.Exists(otherProjRoot)) Directory.Delete(otherProjRoot, true);
        }
    }
}
