using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.ShellIntegration;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83NativeIntelligenceAndCorrectionTests
{
    // =========================================================================
    // Problem A: Distinct Ghost-Text Rendering (SGR 2/3 + Theme + User Preservation)
    // =========================================================================

    [Fact]
    public void VtTerminalBuffer_ParsesPsReadLineDefaultGhostTextSgr97FaintItalicAndResetsCleanly()
    {
        var buf = new VtTerminalBuffer(80, 10);
        // Typed text "git " in normal style, followed by PSReadLine 2.4.5 stock default \x1b[97;2;3m "status" then \x1b[0m
        buf.Feed("git \x1b[97;2;3mstatus\x1b[0m!");

        var (grid, _, _, _, _) = buf.Snapshot();
        // Typed 'g' at col 0: normal, not faint, not italic
        Assert.Equal('g', grid[0, 0].Char);
        Assert.False(grid[0, 0].Faint);
        Assert.False(grid[0, 0].Italic);
        Assert.False(grid[0, 0].Bold);

        // Ghost 's' at col 4: Bright White (0xFFFFFF) + Faint=true + Italic=true
        Assert.Equal('s', grid[0, 4].Char);
        Assert.Equal(0xFFFFFFu, grid[0, 4].ForegroundRgb);
        Assert.True(grid[0, 4].Faint);
        Assert.True(grid[0, 4].Italic);
        Assert.False(grid[0, 4].Bold);

        // Reset '!' at col 10: Faint=false, Italic=false
        Assert.Equal('!', grid[0, 10].Char);
        Assert.False(grid[0, 10].Faint);
        Assert.False(grid[0, 10].Italic);
    }

    [Fact]
    public void VtTerminalBuffer_Sgr22ResetsBoldAndFaint_Sgr23ResetsItalicOnly()
    {
        var buf = new VtTerminalBuffer(40, 5);
        buf.Feed("\x1b[1;2;3mA\x1b[23mB\x1b[22mC");

        var (grid, _, _, _, _) = buf.Snapshot();
        Assert.True(grid[0, 0].Bold);
        Assert.True(grid[0, 0].Faint);
        Assert.True(grid[0, 0].Italic);

        Assert.True(grid[0, 1].Bold);
        Assert.True(grid[0, 1].Faint);
        Assert.False(grid[0, 1].Italic);

        Assert.False(grid[0, 2].Bold);
        Assert.False(grid[0, 2].Faint);
        Assert.False(grid[0, 2].Italic);
    }

    [Fact]
    public void PowerShellIntegrationScripts_AppliesDistinctGhostColorOnlyWhenDefaultAndPreservesUserCustomization()
    {
        string quietScript = PowerShellIntegrationScripts.BuildSessionCommandPredictorPrototypeScript(
            enableFeedback: false,
            predictorAssemblyPath: @"C:\fake\WorkCtl.Predictor.dll",
            highContrast: false);

        Assert.Contains("38;2;130;138;150;3m", quietScript, StringComparison.Ordinal);
        Assert.Contains("PreservedUserCustomization", quietScript, StringComparison.Ordinal);
        Assert.Contains("$stockDefault = \"$([char]27)[97;2;3m\"", quietScript, StringComparison.Ordinal);
        Assert.DoesNotContain("$PROFILE", quietScript.Replace("zero $PROFILE writes", ""), StringComparison.Ordinal);

        string hcScript = PowerShellIntegrationScripts.BuildSessionCommandPredictorPrototypeScript(
            enableFeedback: false,
            predictorAssemblyPath: @"C:\fake\WorkCtl.Predictor.dll",
            highContrast: true);

        Assert.Contains("38;2;176;184;196;3m", hcScript, StringComparison.Ordinal);
        Assert.Contains("HighContrast", hcScript, StringComparison.Ordinal);
    }

    [Fact]
    public void PowerShellIntegrationScripts_FixLastHelperNeverOverwritesExistingCommandOrProfile()
    {
        string fixScript = PowerShellIntegrationScripts.BuildSessionFixLastHelperScript();
        Assert.Contains("Get-Command -Name 'fix-last'", fixScript, StringComparison.Ordinal);
        Assert.Contains("SkippedCollisionPreservedExisting", fixScript, StringComparison.Ordinal);
        Assert.Contains("never auto-executes", fixScript, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Invoke-Expression", fixScript, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // Problems B & C: History-Independent Knowledge, shutdown /s /t & Windows/PS
    // =========================================================================

    private static StructuredCompletionRequest MakeReq(string buffer, CompletionShellKind shell = CompletionShellKind.PowerShell7) =>
        new(
            CommandBuffer: buffer,
            CursorPosition: buffer.Length,
            Shell: shell,
            Mode: CompletionSurfaceMode.NativeShell,
            EnableCommandKnowledge: true,
            IncludeWorkspaceContext: true,
            EnableContextualRanking: true);

    [Theory]
    [InlineData(CompletionShellKind.PowerShell7)]
    [InlineData(CompletionShellKind.WindowsPowerShell51)]
    [InlineData(CompletionShellKind.Cmd)]
    public void ShutdownCompletion_AfterSlashS_OffersCompatibleSwitchesAndExcludesConflictingModes(CompletionShellKind shell)
    {
        var svc = new StructuredCompletionService();
        StructuredCompletionResult res = svc.Complete(MakeReq("shutdown /s ", shell));
        var labels = res.Candidates.Select(c => c.InsertText).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Must offer compatible options including /t, /c, /hybrid, /d, /m, /fw
        Assert.Contains("/t", labels);
        Assert.Contains("/c", labels);
        Assert.Contains("/hybrid", labels);
        Assert.Contains("/d", labels);

        // Must NEVER offer conflicting primary modes or /o (which requires /r) or duplicate /s
        Assert.DoesNotContain("/s", labels);
        Assert.DoesNotContain("/r", labels);
        Assert.DoesNotContain("/l", labels);
        Assert.DoesNotContain("/a", labels);
        Assert.DoesNotContain("/p", labels);
        Assert.DoesNotContain("/h", labels);
        Assert.DoesNotContain("/o", labels);
    }

    [Theory]
    [InlineData(CompletionShellKind.PowerShell7)]
    [InlineData(CompletionShellKind.Cmd)]
    public void ShutdownCompletion_AfterSlashSSlashT_NeverFabricatesTimeoutOrAppendsSlashF(CompletionShellKind shell)
    {
        var svc = new StructuredCompletionService();
        StructuredCompletionResult res = svc.Complete(MakeReq("shutdown /s /t ", shell));
        // /t expects an explicit user-chosen number (0..315360000); must abstain rather than fabricate a number or /f
        Assert.Empty(res.Candidates);
        Assert.Null(res.InlineGhostSuffix);
    }

    [Fact]
    public void ShutdownCompletion_EnforcesRequiresAndIncompatibilitiesAccurately()
    {
        var svc = new StructuredCompletionService();

        // /r allows /o, excludes /hybrid
        var rRes = svc.Complete(MakeReq("shutdown /r "));
        var rLabels = rRes.Candidates.Select(c => c.InsertText).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("/o", rLabels);
        Assert.Contains("/t", rLabels);
        Assert.DoesNotContain("/hybrid", rLabels);

        // /l is standalone only: excludes /t, /f, /c, /m, /hybrid, /o
        var lRes = svc.Complete(MakeReq("shutdown /l "));
        var lLabels = lRes.Candidates.Select(c => c.InsertText).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("/t", lLabels);
        Assert.DoesNotContain("/f", lLabels);
        Assert.DoesNotContain("/c", lLabels);
        Assert.DoesNotContain("/m", lLabels);
        Assert.DoesNotContain("/hybrid", lLabels);

        // /p is immediate local power-off: excludes /t and /m
        var pRes = svc.Complete(MakeReq("shutdown /p "));
        var pLabels = pRes.Candidates.Select(c => c.InsertText).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("/t", pLabels);
        Assert.DoesNotContain("/m", pLabels);
        Assert.Contains("/d", pLabels);

        // After user enters timeout value "shutdown /s /t 60 ", /t is not repeated and /c, /hybrid remain available
        var afterVal = svc.Complete(MakeReq("shutdown /s /t 60 "));
        var afterLabels = afterVal.Candidates.Select(c => c.InsertText).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("/t", afterLabels);
        Assert.Contains("/c", afterLabels);
        Assert.Contains("/hybrid", afterLabels);
    }

    [Fact]
    public void HistoryIndependentKnowledge_CoversWindowsUtilitiesAndPowerShellCmdletsWithZeroHistory()
    {
        var svc = new StructuredCompletionService();

        var ipRes = svc.Complete(MakeReq("ipconfig /fl"));
        Assert.Contains(ipRes.Candidates, c => c.InsertText == "/flushdns");

        var taskRes = svc.Complete(MakeReq("tasklist /fo "));
        Assert.Contains(taskRes.Candidates, c => c.InsertText == "CSV");
        Assert.Contains(taskRes.Candidates, c => c.InsertText == "TABLE");

        var gciRes = svc.Complete(MakeReq("Get-ChildItem -Rec"));
        Assert.Contains(gciRes.Candidates, c => c.InsertText == "-Recurse");

        var tncRes = svc.Complete(MakeReq("Test-NetConnection -InformationLevel "));
        Assert.Contains(tncRes.Candidates, c => c.InsertText == "Detailed");
        Assert.Contains(tncRes.Candidates, c => c.InsertText == "Quiet");
    }

    // =========================================================================
    // Problem D: Dynamic Native C# Command Correction Engine (Families A-J)
    // =========================================================================

    private static CommandOutcomeAssessment RunFailedOutcome(
        string commandText,
        string snippet = "",
        string? catalogId = null,
        SessionWorkspaceFacts? wsFacts = null,
        SessionRuntimeBinding? runtimeBinding = null,
        string? projectRoot = null)
    {
        var input = new CommandOutcomeClassificationInput(
            SessionId: "sess-1",
            WorkspaceId: "ws-1",
            ContextGeneration: 42,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: catalogId,
            ObservedSuccess: false,
            NativeExitCode: 1,
            PowerShellSucceeded: false,
            NonTerminatingErrorCount: 0,
            WasInterrupted: false,
            TransientEvidenceSnippet: snippet,
            Provenance: OutcomeEvidenceProvenance.TerminalOsc133,
            ProjectRoot: projectRoot,
            WorkspaceFacts: wsFacts,
            RuntimeBinding: runtimeBinding,
            ObservedCommandText: commandText,
            ShellKind: CompletionShellKind.PowerShell7);
        return CommandOutcomeIntelligence.Assess(input);
    }

    [Fact]
    public void CorrectionEngine_CoversAllTenRuleFamiliesDeterministicallyWithZeroAutoExecute()
    {
        // Family A: Executable typo
        var famA = RunFailedOutcome("gti status", "'gti' is not recognized as the name of a cmdlet");
        Assert.NotNull(famA.Corrections);
        Assert.Contains(famA.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.ExecutableTypo && c.SuggestedCommand == "git status" && !c.AutoExecute);

        // Family B: Subcommand typo
        var famB = RunFailedOutcome("git stauts", "git: 'stauts' is not a git command.", catalogId: "git");
        Assert.Contains(famB.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.SubcommandTypo && c.SuggestedCommand == "git status" && !c.AutoExecute);

        // Family C: Flag typo
        var famC = RunFailedOutcome("workctl context --jso", "Unrecognized option '--jso'", catalogId: "workctl");
        Assert.Contains(famC.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.FlagOrOptionTypo && c.SuggestedCommand == "workctl context --json" && !c.AutoExecute);

        // Family D: Option format mismatch (-s -t -> /s /t for shutdown; --all -> /all for ipconfig)
        var famD1 = RunFailedOutcome("shutdown -s -t 60", "Invalid argument/option", catalogId: "shutdown");
        Assert.Contains(famD1.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.OptionFormatMismatch && c.SuggestedCommand == "shutdown /s /t 60" && c.RequiresConfirmation && !c.AutoExecute);

        var famD2 = RunFailedOutcome("ipconfig --all", "Error: unrecognized or incomplete command line", catalogId: "ipconfig");
        Assert.Contains(famD2.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.OptionFormatMismatch && c.SuggestedCommand == "ipconfig /all" && !c.AutoExecute);

        // Family E: Missing required argument (shutdown /s /t -> ExplainOnly, NEVER fabricates timeout or /f)
        var famE = RunFailedOutcome("shutdown /s /t", "Usage: shutdown", catalogId: "shutdown");
        Assert.Contains(famE.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.MissingRequiredArgument && c.ActionKind == "ExplainOnly" && c.SuggestedCommand is null && !c.AutoExecute);
        Assert.DoesNotContain(famE.Corrections!, c => (c.SuggestedCommand ?? "").Contains("/f", StringComparison.OrdinalIgnoreCase));

        // Family F: Path typo (real local temp directory)
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_r83_path_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempRoot, "WorkCtlTerminal"));
        try
        {
            var wsF = SessionWorkspaceFacts.Empty with { RootDirectory = tempRoot };
            var famF = RunFailedOutcome("cd WorkCtlTerimnal", "Cannot find path", wsFacts: wsF, projectRoot: tempRoot);
            Assert.Contains(famF.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.PathOrDirectoryTypo && c.SuggestedCommand == "cd WorkCtlTerminal" && !c.AutoExecute);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }

        // Family G: Project script typo
        var wsG = SessionWorkspaceFacts.Empty with { HasNodeProject = true, DeclaredActions = ["build", "test", "lint"] };
        var famG = RunFailedOutcome("npm run biuld", "Missing script: \"biuld\"", catalogId: "npm", wsFacts: wsG);
        Assert.Contains(famG.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.ProjectScriptTypo && c.SuggestedCommand == "npm run build" && !c.AutoExecute);

        // Family H: Runtime / environment mismatch (verified ULVO binding)
        var ulvoBinding = new SessionRuntimeBinding("ulvo", "python", "ulvo-py312", RuntimeResolutionState.Resolved, true, "ulvo exec --");
        var famH = RunFailedOutcome("python app.py", "ModuleNotFoundError: No module named 'fastapi'", catalogId: "python", runtimeBinding: ulvoBinding);
        Assert.Contains(famH.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.RuntimeOrEnvironmentMismatch && c.SuggestedCommand == "ulvo exec -- python app.py" && !c.AutoExecute);

        // Family I: Tool "Did you mean" output parsing
        var famI = RunFailedOutcome("git stat", "git: 'stat' is not a git command. See 'git --help'.\n\nThe most similar command is\n\tstatus\n", catalogId: "git");
        Assert.Contains(famI.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.ToolDidYouMeanOutput && c.SuggestedCommand == "git status" && !c.AutoExecute);

        // Family J: Verified safe recovery (git push --set-upstream)
        var famJ = RunFailedOutcome(
            "git push",
            "fatal: The current branch feat/demo has no upstream branch.\nTo push the current branch and set the remote as upstream, use\n\n    git push --set-upstream origin feat/demo\n",
            catalogId: "git");
        Assert.Contains(famJ.Corrections!, c => c.RuleFamily == CommandCorrectionRuleFamily.VerifiedSafeRecovery && c.SuggestedCommand == "git push --set-upstream origin feat/demo" && !c.AutoExecute);
    }

    [Fact]
    public void CorrectionEngine_AbstainsOnSecretsDestructiveAndChainedCommands_AndValidatesContextFreshness()
    {
        // Secret-bearing command -> must abstain
        var secretRes = RunFailedOutcome("git stauts --token ghp_1234567890abcdef1234567890", "error");
        Assert.Empty(secretRes.Corrections!);

        // Destructive / chained commands -> must abstain
        var chainedRes = RunFailedOutcome("gti status && rm -rf /tmp/foo", "error");
        Assert.Empty(chainedRes.Corrections!);

        var forceShutdown = RunFailedOutcome("shutdown /s /f /t 0", "error", catalogId: "shutdown");
        Assert.Empty(forceShutdown.Corrections!);

        // Context freshness revalidation
        var validRes = RunFailedOutcome("git stauts", "git: 'stauts' is not a git command.", catalogId: "git", projectRoot: @"C:\repo\a");
        CommandCorrectionCandidate rawCand = Assert.Single(validRes.Corrections!);
        // SC11-07: InsertCommand must fail closed when both submission IDs are missing.
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(rawCand, "sess-1", "ws-1", 42, @"C:\repo\a").IsValid);

        CommandCorrectionCandidate cand = rawCand with { SubmissionId = "sub-sc11-1" };
        Assert.True(CommandCorrectionEngine.ValidateCorrectionContext(cand, "sess-1", "ws-1", 42, @"C:\repo\a", expectedSubmissionId: "sub-sc11-1").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(cand, "sess-2", "ws-1", 42, @"C:\repo\a", expectedSubmissionId: "sub-sc11-1").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(cand, "sess-1", "ws-2", 42, @"C:\repo\a", expectedSubmissionId: "sub-sc11-1").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(cand, "sess-1", "ws-1", 43, @"C:\repo\a", expectedSubmissionId: "sub-sc11-1").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(cand, "sess-1", "ws-1", 42, @"C:\repo\b", expectedSubmissionId: "sub-sc11-1").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(cand, "sess-1", "ws-1", 42, @"C:\repo\a", expectedSubmissionId: "sub-sc11-2").IsValid);
    }

    [Fact]
    public void NativeIntelligenceAndCorrection_LatencyBudgetRemainsSub5MsDeterministic()
    {
        var svc = new StructuredCompletionService();
        // Warmup
        _ = svc.Complete(MakeReq("shutdown /s "));
        _ = RunFailedOutcome("git stauts", "git: 'stauts' is not a git command.", catalogId: "git");

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++)
        {
            _ = svc.Complete(MakeReq("shutdown /s "));
            _ = RunFailedOutcome("git stauts", "git: 'stauts' is not a git command.", catalogId: "git");
        }
        sw.Stop();
        double avgMs = sw.Elapsed.TotalMilliseconds / 100.0;
        Assert.True(avgMs < 5.0, $"Expected average combined completion+correction latency < 5ms, observed {avgMs:F3}ms.");
    }
}
