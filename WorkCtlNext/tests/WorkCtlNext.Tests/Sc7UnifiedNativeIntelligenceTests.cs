using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using WorkCtlNext.ShellIntegration;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class Sc7UnifiedNativeIntelligenceTests
{
    private static StructuredCompletionRequest MakeEmptyHistoryRequest(
        string buffer,
        CompletionShellKind shell = CompletionShellKind.PowerShell7,
        SessionWorkspaceFacts? facts = null) =>
        new(
            CommandBuffer: buffer,
            CursorPosition: buffer.Length,
            Shell: shell,
            Mode: CompletionSurfaceMode.NativeShell,
            EnableCommandKnowledge: true,
            IncludeWorkspaceContext: true,
            EnableContextualRanking: true,
            WorkspaceFacts: facts,
            MaxItems: 24);

    private static CommandOutcomeAssessment AssessOutcome(
        string command,
        string? stderr = null,
        bool? observedSuccess = false,
        int? exitCode = 1,
        bool wasInterrupted = false,
        string? cwd = null,
        string sessionId = "sess-sc7-1",
        string workspaceId = "ws-sc7-1",
        long generation = 7,
        string submissionId = "sub-sc7-1")
    {
        var input = new CommandOutcomeClassificationInput(
            SessionId: sessionId,
            WorkspaceId: workspaceId,
            ContextGeneration: generation,
            LifecycleState: wasInterrupted ? CommandLifecycleState.Interrupted : CommandLifecycleState.Completed,
            SubmissionId: submissionId,
            ObservedSuccess: observedSuccess,
            KnownCatalogCommandId: null, NativeExitCode: exitCode, PowerShellSucceeded: null, NonTerminatingErrorCount: 0,
            WasInterrupted: wasInterrupted, Provenance: default,
            TransientEvidenceSnippet: stderr,
            TerminalCwd: cwd ?? @"C:\WorkCtlEvalEmpty",
            ProjectRoot: cwd ?? @"C:\WorkCtlEvalEmpty",
            ObservedCommandText: command,
            ShellKind: CompletionShellKind.PowerShell7);
        return CommandOutcomeIntelligence.Assess(input);
    }

    // =========================================================================
    // SC.7A: Native Windows Command Grammar & Argument Intelligence (Zero History)
    // =========================================================================

    [Theory]
    [InlineData("shutdown")]
    [InlineData("taskkill")]
    [InlineData("tasklist")]
    [InlineData("sc")]
    [InlineData("powercfg")]
    [InlineData("ipconfig")]
    [InlineData("netstat")]
    [InlineData("where")]
    [InlineData("systeminfo")]
    [InlineData("whoami")]
    [InlineData("findstr")]
    public void Sc7A_WindowsNativeCommands_AreRegisteredInCatalog(string toolName)
    {
        CommandToolSpec? spec = CommandKnowledgeCatalog.FindTool(toolName);
        Assert.NotNull(spec);
        Assert.True(spec!.GlobalOptions.Count > 0 || spec.Subcommands.Count > 0);
    }

    [Fact]
    public void Sc7A_Shutdown_EmptyHistory_UnderstandsSlashSwitches_AndSuppressesDestructiveGhost()
    {
        var svc = new StructuredCompletionService();
        StructuredCompletionResult resp = svc.Complete(MakeEmptyHistoryRequest("shutdown /"));

        Assert.NotEmpty(resp.Candidates);
        Assert.Contains(resp.Candidates, c => c.InsertText.Equals("/s", StringComparison.OrdinalIgnoreCase) && c.IsDestructive);
        Assert.Contains(resp.Candidates, c => c.InsertText.Equals("/t", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(resp.Candidates, c => c.InsertText.Equals("/f", StringComparison.OrdinalIgnoreCase) && c.IsDestructive);
        if (resp.InlineGhostSuffix is not null)
        {
            Assert.DoesNotContain("/s", resp.InlineGhostSuffix, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/f", resp.InlineGhostSuffix, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/p", resp.InlineGhostSuffix, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Sc7A_Taskkill_Sc_Powercfg_CompleteNativeArgumentsWithEmptyHistory()
    {
        var svc = new StructuredCompletionService();

        StructuredCompletionResult tk = svc.Complete(MakeEmptyHistoryRequest("taskkill /"));
        Assert.Contains(tk.Candidates, c => c.InsertText.Equals("/pid", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tk.Candidates, c => c.InsertText.Equals("/im", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tk.Candidates, c => c.InsertText.Equals("/f", StringComparison.OrdinalIgnoreCase) && c.IsDestructive);
        Assert.Contains(tk.Candidates, c => c.InsertText.Equals("/t", StringComparison.OrdinalIgnoreCase) && c.IsDestructive);

        StructuredCompletionResult sc = svc.Complete(MakeEmptyHistoryRequest("sc q"));
        Assert.Contains(sc.Candidates, c => c.InsertText.Equals("query", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sc.Candidates, c => c.InsertText.Equals("qc", StringComparison.OrdinalIgnoreCase));

        StructuredCompletionResult scDel = svc.Complete(MakeEmptyHistoryRequest("sc d"));
        Assert.Contains(scDel.Candidates, c => c.InsertText.Equals("delete", StringComparison.OrdinalIgnoreCase) && c.IsDestructive);
        Assert.Null(scDel.InlineGhostSuffix);

        StructuredCompletionResult pcfg = svc.Complete(MakeEmptyHistoryRequest("powercfg /"));
        Assert.Contains(pcfg.Candidates, c => c.InsertText.Equals("/list", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(pcfg.Candidates, c => c.InsertText.Equals("/getactivescheme", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(pcfg.Candidates, c => c.InsertText.Equals("/batteryreport", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // SC.7C: Failure-Based Command Correction (thefuck-inspired, Insert-Only)
    // =========================================================================

    [Fact]
    public void Sc7C_VerifiedFailureGate_NeverSuggestsCorrectionOnSuccessUnknownOrInterrupted()
    {
        Assert.Empty(AssessOutcome("shutdown -s -t 60", observedSuccess: true, exitCode: 0).Corrections ?? []);
        Assert.Empty(AssessOutcome("shutdown -s -t 60", observedSuccess: null, exitCode: null).Corrections ?? []);
        Assert.Empty(AssessOutcome("shutdown -s -t 60", observedSuccess: false, exitCode: 130, wasInterrupted: true).Corrections ?? []);
    }

    [Theory]
    [InlineData("shutdown -s -t 60", "shutdown /s /t 60", true)]
    [InlineData("ipconfig --flushdns", "ipconfig /flushdns", false)]
    [InlineData("powercfg --list", "powercfg /list", false)]
    [InlineData("taskkill -im notepad.exe", "taskkill /im notepad.exe", false)]
    public void Sc7C_OptionFormatMismatch_ConvertsPosixDashesToWindowsSlashes_InsertOnly(
        string failedCmd,
        string expectedSuggested,
        bool expectRequiresConfirmation)
    {
        CommandOutcomeAssessment outcome = AssessOutcome(failedCmd, stderr: "Invalid argument/option");
        IReadOnlyList<CommandCorrectionCandidate> corrections = outcome.Corrections ?? [];

        CommandCorrectionCandidate match = Assert.Single(corrections, c => c.RuleFamily == CommandCorrectionRuleFamily.OptionFormatMismatch);
        Assert.Equal(expectedSuggested, match.SuggestedCommand);
        Assert.Equal("InsertCommand", match.ActionKind);
        Assert.False(match.AutoExecute);
        if (expectRequiresConfirmation)
            Assert.True(match.RequiresConfirmation);
    }

    [Theory]
    [InlineData("shutdown /s /f")]
    [InlineData("taskkill /f /im notepad.exe")]
    [InlineData("sc delete Spooler")]
    public void Sc7C_DestructiveCommands_AbstainCleanly(string destructiveCmd)
    {
        CommandOutcomeAssessment outcome = AssessOutcome(destructiveCmd, stderr: "Access is denied", exitCode: 5);
        Assert.Empty(outcome.Corrections ?? []);
    }

    [Fact]
    public void Sc7C_MissingRequiredArgument_ShutdownSlashT_ExplainsWithoutFabricatingValue()
    {
        CommandOutcomeAssessment outcome = AssessOutcome("shutdown /s /t", stderr: "Invalid argument");
        CommandCorrectionCandidate match = Assert.Single(outcome.Corrections ?? [], c => c.RuleFamily == CommandCorrectionRuleFamily.MissingRequiredArgument);
        Assert.Equal("ExplainOnly", match.ActionKind);
        Assert.Null(match.SuggestedCommand);
        Assert.False(match.AutoExecute);
    }

    [Fact]
    public void Sc7C_GitUpstreamRecovery_AndScSubcommandTypo_AreInsertOnlyAndContextValidated()
    {
        string gitStderr = "fatal: The current branch feat/sc7 has no upstream branch.\nTo push the current branch and set the remote as upstream, use\n    git push --set-upstream origin feat/sc7\n";
        CommandOutcomeAssessment gitOutcome = AssessOutcome("git push", stderr: gitStderr, exitCode: 128);

        CommandCorrectionCandidate gitFix = Assert.Single(gitOutcome.Corrections ?? [], c => c.RuleFamily == CommandCorrectionRuleFamily.VerifiedSafeRecovery);
        Assert.Equal("git push --set-upstream origin feat/sc7", gitFix.SuggestedCommand);
        Assert.False(gitFix.AutoExecute);

        Assert.True(CommandCorrectionEngine.ValidateCorrectionContext(gitFix, "sess-sc7-1", "ws-sc7-1", 7, @"C:\WorkCtlEvalEmpty", expectedSubmissionId: "sub-sc7-1").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(gitFix, "sess-sc7-1", "ws-sc7-1", 8, @"C:\WorkCtlEvalEmpty", expectedSubmissionId: "sub-sc7-1").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(gitFix, "sess-sc7-1", "ws-sc7-1", 7, @"C:\WorkCtlEvalEmpty", expectedSubmissionId: "sub-other").IsValid);

        CommandOutcomeAssessment scOutcome = AssessOutcome("sc qurey Spooler", stderr: "Unrecognized command");
        CommandCorrectionCandidate scFix = Assert.Single(scOutcome.Corrections ?? [], c => c.RuleFamily == CommandCorrectionRuleFamily.SubcommandTypo);
        Assert.Equal("sc query Spooler", scFix.SuggestedCommand);
        Assert.False(scFix.AutoExecute);
    }

    // =========================================================================
    // SC.7D: Visual Inline Prediction Distinction (SGR 2 Faint + SGR 3 Italic)
    // =========================================================================

    [Fact]
    public void Sc7D_GhostTextVtConstants_IncludeFaintAndItalic_AndParseInVtTerminalBuffer()
    {
        foreach ((string vt, string label) in new[]
        {
            (PowerShellIntegrationScripts.QuietGraphiteInlinePredictionVt, "QuietGraphite"),
            (PowerShellIntegrationScripts.HighContrastInlinePredictionVt, "HighContrast"),
            (PowerShellIntegrationScripts.LightThemeInlinePredictionVt, "LightTheme")
        })
        {
            Assert.Contains("2;", vt, StringComparison.Ordinal);
            Assert.Contains(";3m", vt, StringComparison.Ordinal);

            var buf = new VtTerminalBuffer(80, 5);
            buf.Feed("git " + vt + "status\x1b[0m");
            var (grid, _, _, _, _) = buf.Snapshot();

            Assert.False(grid[0, 0].Faint, $"{label}: typed cell must not be faint");
            Assert.False(grid[0, 0].Italic, $"{label}: typed cell must not be italic");
            Assert.True(grid[0, 4].Faint, $"{label}: ghost cell must set SGR 2 Faint");
            Assert.True(grid[0, 4].Italic, $"{label}: ghost cell must set SGR 3 Italic");
            Assert.NotEqual(grid[0, 0].ForegroundRgb, grid[0, 4].ForegroundRgb);
        }
    }

    [Fact]
    public void Sc7D_GhostStylingScript_MatchesAllStockDefaults_PreservesUserCustom_AndNeverWritesProfile()
    {
        string script = PowerShellIntegrationScripts.BuildSessionGhostTextStylingScript(highContrast: false, lightTheme: false);
        Assert.Contains("97;2;3m", script, StringComparison.Ordinal);
        Assert.Contains("38;5;238m", script, StringComparison.Ordinal);
        Assert.Contains("[90m", script, StringComparison.Ordinal);
        Assert.Contains("2;38;2;130;138;150;3m", script, StringComparison.Ordinal);
        Assert.Contains("PreservedUserCustomization", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Set-Content", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Add-Content", script, StringComparison.OrdinalIgnoreCase);

        var completerOnly = new IntelligenceSettings
        {
            EnableCommandKnowledge = true,
            EnableWorkspaceContextIntelligence = true,
            EnableNativePowerShellCompletion = true,
            EnableNativePowerShellPredictor = false,
            EnableOutcomeAssistance = true
        };
        string? combined = PowerShellIntegrationScripts.BuildCombinedSessionIntelligenceScript(
            completerOnly, "workctl-next.exe", isPowerShell7: false, lightTheme: true);
        Assert.NotNull(combined);
        Assert.Contains("2;38;2;110;118;129;3m", combined!, StringComparison.Ordinal);
        Assert.Contains("LightTheme", combined!, StringComparison.Ordinal);
    }

    // =========================================================================
    // SC.7E / SC.7F: Unified Contextual Guide & Provenance Honesty
    // =========================================================================

    [Theory]
    [InlineData("shutdown", "win.shutdown")]
    [InlineData("taskkill", "win.taskkill")]
    [InlineData("powercfg", "win.powercfg")]
    [InlineData("fix-last", "workctl.fix.last")]
    public void Sc7F_GuideCatalog_SurfacesWindowsAndFixLastEntries(string query, string expectedId)
    {
        IReadOnlyList<GuideEntry> hits = GuideCatalog.SearchRanked(query, limit: 5);
        Assert.Contains(hits, h => h.Id == expectedId);
    }

    [Theory]
    [InlineData("LIVE_OEM_PROVIDER_NOT_CONNECTED", "fabricating")]
    [InlineData("LIVE_POWER_MUTATION_PENDING_OPERATOR", "operator authorization")]
    [InlineData("SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED", "elevated operator")]
    public void Sc7E_AuthoritativeDiagnostics_ExplainUnavailableAndGatedStatesHonestly(string code, string expectedPhrase)
    {
        Assert.True(GuideCatalog.TryGetAuthoritativeDiagnosticExplanation(code, out string explanation));
        Assert.Contains(expectedPhrase, explanation, StringComparison.OrdinalIgnoreCase);
    }
}
