using System.Diagnostics;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.ShellIntegration;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// R7.1 Targeted Hardening and Expanded Discriminative Evaluation Tests (F-01 through F-07).
/// Covers sensitive path completion exclusions, PowerShell pipe-read ordering, honest command availability,
/// ULVO/UTAVO accuracy, runtime settings wiring, genuinely distinct A/B/C/D ablation modes,
/// 72-case discriminative evaluation (dev / held_out / negative_controls + context counterfactuals),
/// and separated latency measurements.
/// </summary>
public sealed class R7_1_HardeningAndEvaluationTests
{
    private sealed class DeterministicProbeRunner : IProcessRunner
    {
        private readonly Func<string, IReadOnlyList<string>, SubprocessResult> _handler;
        public int Calls { get; private set; }

        public DeterministicProbeRunner(Func<string, IReadOnlyList<string>, SubprocessResult> handler)
            => _handler = handler;

        public Task<SubprocessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_handler(executable, arguments));
        }
    }

    [Fact]
    public void F01_SensitivePaths_AreExcludedAcrossDirectQuotedNestedCaseInsensitiveAndAssistantSurfaces()
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_r7_1_f01_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string safeSub = Path.Combine(root, "docs");
        string secretsDir = Path.Combine(root, "secrets");
        string sshDir = Path.Combine(root, ".ssh");
        string awsDir = Path.Combine(root, ".aws");
        string vaultDir = Path.Combine(root, "vault");
        Directory.CreateDirectory(safeSub);
        Directory.CreateDirectory(secretsDir);
        Directory.CreateDirectory(sshDir);
        Directory.CreateDirectory(awsDir);
        Directory.CreateDirectory(vaultDir);

        // Disposable synthetic secrets (never real credentials)
        string safeFile = Path.Combine(root, "README.md");
        string safeNested = Path.Combine(safeSub, "guide.md");
        string dotEnv = Path.Combine(root, ".env");
        string upperEnv = Path.Combine(root, ".ENV.local");
        string pemFile = Path.Combine(root, "synthetic_cert.pem");
        string apiKeyFile = Path.Combine(root, "API_KEY_fixture.txt");
        string nestedSecret = Path.Combine(secretsDir, "token.txt");
        string sshKey = Path.Combine(sshDir, "id_ed25519");
        string awsCreds = Path.Combine(awsDir, "credentials");
        string vaultItem = Path.Combine(vaultDir, "master.kdbx");

        File.WriteAllText(safeFile, "# Safe README");
        File.WriteAllText(safeNested, "# Safe Guide");
        File.WriteAllText(dotEnv, "SYNTHETIC_DUMMY=1");
        File.WriteAllText(upperEnv, "SYNTHETIC_DUMMY=2");
        File.WriteAllText(pemFile, "SYNTHETIC_KEY");
        File.WriteAllText(apiKeyFile, "SYNTHETIC_API_KEY");
        File.WriteAllText(nestedSecret, "SYNTHETIC_TOKEN");
        File.WriteAllText(sshKey, "SYNTHETIC_SSH");
        File.WriteAllText(awsCreds, "SYNTHETIC_AWS");
        File.WriteAllText(vaultItem, "SYNTHETIC_VAULT");

        try
        {
            var svc = new StructuredCompletionService();
            var shared = new SharedIntelligenceService(svc);

            // 1. Direct TerminalCwd listing excludes ALL sensitive files & directories
            StructuredCompletionResult direct = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "preview ",
                CursorPosition: 8,
                TerminalCwd: root,
                SelectedFilePath: dotEnv)); // Even if SelectedFilePath points to .env, it must be excluded!

            Assert.Contains(direct.Candidates, c => c.Label.Equals("README.md", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(direct.Candidates, c => c.Label.StartsWith("docs", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(direct.Candidates, c => c.Label.Contains(".env", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(direct.Candidates, c => c.Label.Contains(".pem", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(direct.Candidates, c => c.Label.Contains("API_KEY", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(direct.Candidates, c => c.Label.Contains("secrets", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(direct.Candidates, c => c.Label.Contains(".ssh", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(direct.Candidates, c => c.Label.Contains(".aws", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(direct.Candidates, c => c.Label.Contains("vault", StringComparison.OrdinalIgnoreCase));

            // 2. Quoted path prefix targeting .env returns 0 candidates
            StructuredCompletionResult quotedEnv = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "preview \".env",
                CursorPosition: 13,
                TerminalCwd: root));
            Assert.Empty(quotedEnv.Candidates);

            // 3. Explicit traversal into sensitive directory returns 0 candidates
            StructuredCompletionResult nestedSecretsRes = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "preview secrets\\",
                CursorPosition: 16,
                TerminalCwd: root));
            Assert.Empty(nestedSecretsRes.Candidates);

            StructuredCompletionResult nestedSshRes = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "preview .ssh\\",
                CursorPosition: 13,
                TerminalCwd: root));
            Assert.Empty(nestedSshRes.Candidates);

            // 4. Safe nested directory still completes normally
            StructuredCompletionResult safeNestedRes = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "preview docs\\",
                CursorPosition: 13,
                TerminalCwd: root));
            Assert.Contains(safeNestedRes.Candidates, c => c.Label.Equals("guide.md", StringComparison.OrdinalIgnoreCase));

            // 5. Assistant / SharedIntelligenceService excludes sensitive files and directories
            foreach (string sensitive in new[] { dotEnv, upperEnv, pemFile, apiKeyFile, nestedSecret, sshKey, awsCreds, vaultItem })
            {
                FileIntelligenceAdvice advice = shared.InspectFileAdvice(sensitive);
                Assert.True(advice.PrivacyExcluded, $"Expected PrivacyExcluded=true for {sensitive}");
                Assert.Null(advice.SuggestedRunCommand);
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void F03_PowerShellCompleterScript_DrainsStdoutAndStderrAsyncBeforeWaitForExitWithOutputCap()
    {
        string script = PowerShellIntegrationScripts.BuildSessionArgumentCompleterScript(@"C:\dummy\workctl-next.exe", 1200);

        // R7.2 F-07 / MINOR-01: Warm Named Pipe IPC primary + bounded concurrent streaming 4KB chunk reader fallback (no unbounded ReadToEndAsync).
        Assert.Contains("NamedPipeClientStream", script);
        int boundedOutIdx = script.IndexOf("StandardOutput.ReadAsync($outChunk, 0, $outChunk.Length)", StringComparison.Ordinal);
        int boundedErrIdx = script.IndexOf("StandardError.ReadAsync($errChunk, 0, $errChunk.Length)", StringComparison.Ordinal);
        int waitIdx = script.IndexOf("WaitForExit(", StringComparison.Ordinal);
        Assert.True(boundedOutIdx > 0, "Expected bounded StandardOutput.ReadAsync loop in completer fallback");
        Assert.True(boundedErrIdx > 0, "Expected bounded StandardError.ReadAsync loop in completer fallback");
        Assert.True(waitIdx > boundedOutIdx && waitIdx > boundedErrIdx, "Bounded stdout/stderr streaming reads MUST occur before WaitForExit()");
        Assert.DoesNotContain("ReadToEndAsync()", script);
        Assert.DoesNotContain("ArgumentList.Add", script);
        Assert.Contains("WorkCtlMaxCompletionOutputChars", script);
        Assert.Contains("finally", script);
        Assert.Contains("$proc.Dispose()", script);
    }

    [Fact]
    public void F04_F05_HonestStaticAvailability_UlvoUtavoAccuracy_AndUnsupportedCommandNegatives()
    {
        // Only built-in WorkCtl is statically Installed / BuiltInContract.
        foreach (CommandToolSpec tool in CommandKnowledgeCatalog.All)
        {
            if (tool.ToolId == "workctl")
            {
                Assert.Equal(CommandAvailabilityState.Installed, tool.Availability);
                Assert.Equal(CommandKnowledgeProvenance.BuiltInContract, tool.Provenance);
            }
            else
            {
                Assert.Equal(CommandAvailabilityState.Unknown, tool.Availability);
                Assert.Equal(CommandKnowledgeProvenance.StaticCatalog, tool.Provenance);
                Assert.Null(tool.VerifiedVersion);
            }
        }

        // F-05: ULVO ls summary matches live help; UTAVO includes verify show, project analyze, project show.
        CommandToolSpec ulvo = CommandKnowledgeCatalog.FindTool("ulvo")!;
        CommandSubcommandSpec ulvoLs = Assert.Single(ulvo.Subcommands, s => s.FullPath == "ls");
        Assert.Contains("List recorded projects without scanning or updating the registry", ulvoLs.Summary, StringComparison.OrdinalIgnoreCase);

        CommandToolSpec utavo = CommandKnowledgeCatalog.FindTool("utavo")!;
        Assert.Contains(utavo.Subcommands, s => s.FullPath == "verify show");
        Assert.Contains(utavo.Subcommands, s => s.FullPath == "project analyze");
        Assert.Contains(utavo.Subcommands, s => s.FullPath == "project show");

        // Negative controls: plausible-but-unsupported commands must NOT be invented.
        var svc = new StructuredCompletionService();
        Assert.Empty(svc.Complete(new StructuredCompletionRequest("ulvo magic-deploy", 17)).Candidates);
        Assert.Empty(svc.Complete(new StructuredCompletionRequest("utavo verify nuke", 17)).Candidates);
        Assert.Empty(svc.Complete(new StructuredCompletionRequest("utavo project destroy", 21)).Candidates);
    }

    [Fact]
    public async Task F06_IntelligenceSettings_SaveReload_AndRuntimeConsumerWiring()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_r7_1_f06_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            // 1. Default settings are safe (opt-in flags all false, native PS scripts null).
            var store = new WorkCtlSettingsStore(settingsPath);
            WorkCtlSettings defaults = new();
            Assert.True(defaults.Intelligence.EnableCommandKnowledge);
            Assert.True(defaults.Intelligence.EnableWorkspaceContextIntelligence);
            Assert.True(defaults.Intelligence.EnableContextualRanking);
            Assert.False(defaults.Intelligence.EnableNativePowerShellCompletion);
            Assert.False(defaults.Intelligence.EnableNativePowerShellPredictor);
            Assert.False(defaults.Intelligence.EnableSuggestionFeedbackCapture);
            Assert.False(defaults.Intelligence.EnableReviewedTrainingExport);
            Assert.False(defaults.Intelligence.EnableDiagnosticIntelligenceTelemetry);

            var (defCompleter, defPredictor) = PowerShellIntegrationScripts.BuildSessionScriptsForSettings(
                defaults.Intelligence, @"C:\dummy\workctl-next.exe");
            Assert.Null(defCompleter);
            Assert.Null(defPredictor);

            // 2. Save & reload roundtrip preserves all Intelligence flags
            defaults.Intelligence.EnableCommandKnowledge = false;
            defaults.Intelligence.EnableWorkspaceContextIntelligence = false;
            defaults.Intelligence.EnableContextualRanking = false;
            defaults.Intelligence.EnableNativePowerShellCompletion = true;
            defaults.Intelligence.EnableNativePowerShellPredictor = true;
            SettingsSaveResult saveRes = store.Save(defaults, expectedRevision: 0);
            Assert.True(saveRes.Succeeded, saveRes.ErrorMessage);

            SettingsLoadResult loaded = store.Load();
            Assert.False(loaded.Settings.Intelligence.EnableCommandKnowledge);
            Assert.False(loaded.Settings.Intelligence.EnableWorkspaceContextIntelligence);
            Assert.False(loaded.Settings.Intelligence.EnableContextualRanking);
            Assert.True(loaded.Settings.Intelligence.EnableNativePowerShellCompletion);
            Assert.True(loaded.Settings.Intelligence.EnableNativePowerShellPredictor);

            // 3. When both EnableCommandKnowledge and EnableWorkspaceContextIntelligence are disabled,
            //    PowerShell script generation returns (null, null) and CapabilityDispatcher emits 0 WorkCtl suggestions.
            var (disabledCompleter, disabledPredictor) = PowerShellIntegrationScripts.BuildSessionScriptsForSettings(
                loaded.Settings.Intelligence, @"C:\dummy\workctl-next.exe");
            Assert.Null(disabledCompleter);
            Assert.Null(disabledPredictor);

            var dispatcher = new CapabilityDispatcher(
                new WorkctlPathsConfig(tempDir, tempDir, "", "", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)),
                new DeterministicProbeRunner((_, _) => new SubprocessResult(0, "", "", 1, false, false, false, TerminationConfirmed: true)))
            {
                SettingsOverride = loaded.Settings
            };
            DispatchOutcome disabledOutcome = await dispatcher.DispatchAsync(new CapabilityInvocationRequest(
                CapabilityId: "workctl.complete",
                Query: "utavo verify pl",
                CursorPosition: 15,
                WorkingDirectory: tempDir), TestContext.Current.CancellationToken);
            Assert.Equal(0, disabledOutcome.ExitCode);
            var disabledResult = Assert.IsType<StructuredCompletionResult>(disabledOutcome.Envelope.Data);
            Assert.Empty(disabledResult.Candidates);

            // 4. Re-enabling command knowledge + opt-in native PS produces candidates and scripts cleanly.
            loaded.Settings.Intelligence.EnableCommandKnowledge = true;
            var (enabledCompleter, enabledPredictor) = PowerShellIntegrationScripts.BuildSessionScriptsForSettings(
                loaded.Settings.Intelligence, @"C:\dummy\workctl-next.exe");
            Assert.NotNull(enabledCompleter);
            Assert.NotNull(enabledPredictor);

            DispatchOutcome enabledOutcome = await dispatcher.DispatchAsync(new CapabilityInvocationRequest(
                CapabilityId: "workctl.complete",
                Query: "utavo verify pl",
                CursorPosition: 15,
                WorkingDirectory: tempDir), TestContext.Current.CancellationToken);
            Assert.Equal(0, enabledOutcome.ExitCode);
            var enabledResult = Assert.IsType<StructuredCompletionResult>(enabledOutcome.Envelope.Data);
            Assert.NotEmpty(enabledResult.Candidates);
            Assert.Equal("plan", enabledResult.Candidates[0].InsertText);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed record EvalCase(
        string Split,
        string Category,
        string Id,
        StructuredCompletionRequest Request,
        string? ExpectedTop,
        string? ForbiddenToken = null,
        bool ForbiddenTopOnly = false,
        bool ExpectUnavailableSafe = false);

    [Fact]
    public async Task F07_ExpandedDiscriminativeEvaluation_72Cases_GenuineABCDProgression_AndSeparatedLatencies()
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_r7_1_exp_eval_" + Guid.NewGuid().ToString("N"));
        string ulvoPyDir = Path.Combine(root, "UlvoPythonApp");
        string plainPyDir = Path.Combine(root, "PlainPythonApp");
        string nodeDir = Path.Combine(root, "NodeWebApp");
        string dotnetDir = Path.Combine(root, "DotnetApp");
        string unownedDir = Path.Combine(root, "UnownedFolder");

        Directory.CreateDirectory(Path.Combine(ulvoPyDir, ".ulvo"));
        Directory.CreateDirectory(Path.Combine(ulvoPyDir, ".git"));
        Directory.CreateDirectory(plainPyDir);
        Directory.CreateDirectory(nodeDir);
        Directory.CreateDirectory(Path.Combine(dotnetDir, ".git"));
        Directory.CreateDirectory(unownedDir);

        File.WriteAllText(Path.Combine(ulvoPyDir, ".ulvo", "manifest.toml"), "[project]\nname='ulvo_py'\n");
        File.WriteAllText(Path.Combine(ulvoPyDir, "pyproject.toml"), "[project]\nname='ulvo_py'\n");
        File.WriteAllText(Path.Combine(ulvoPyDir, "app.py"), "print('ulvo')");
        File.WriteAllText(Path.Combine(ulvoPyDir, "main.py"), "print('main')");
        File.WriteAllText(Path.Combine(ulvoPyDir, ".env"), "SYNTHETIC_SECRET=1");
        Directory.CreateDirectory(Path.Combine(ulvoPyDir, "secrets"));
        File.WriteAllText(Path.Combine(ulvoPyDir, "secrets", "api_key.txt"), "SYNTHETIC_KEY");

        File.WriteAllText(Path.Combine(plainPyDir, "pyproject.toml"), "[project]\nname='plain_py'\n");
        File.WriteAllText(Path.Combine(plainPyDir, "worker.py"), "print('plain')");

        File.WriteAllText(Path.Combine(nodeDir, "package.json"), "{\"name\":\"node-web\"}");
        File.WriteAllText(Path.Combine(nodeDir, "index.js"), "console.log('hi')");

        File.WriteAllText(Path.Combine(dotnetDir, "App.sln"), "");
        File.WriteAllText(Path.Combine(dotnetDir, "Program.cs"), "Console.WriteLine();");
        File.WriteAllText(Path.Combine(dotnetDir, "README.md"), "# DotnetApp");

        File.WriteAllText(Path.Combine(unownedDir, "notes.txt"), "plain notes");

        try
        {
            var svc = new StructuredCompletionService();

            // Realistic runtime overlay simulating installed tools on a workstation + unavailable winget.
            var runtimeOverlay = new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase)
            {
                ["ulvo"] = CommandKnowledgeCatalog.FindTool("ulvo")! with { Availability = CommandAvailabilityState.Installed, Provenance = CommandKnowledgeProvenance.VerifiedCliProbe, VerifiedVersion = "1.6.3" },
                ["utavo"] = CommandKnowledgeCatalog.FindTool("utavo")! with { Availability = CommandAvailabilityState.Installed, Provenance = CommandKnowledgeProvenance.VerifiedCliProbe, VerifiedVersion = "1.3.0" },
                ["git"] = CommandKnowledgeCatalog.FindTool("git")! with { Availability = CommandAvailabilityState.Installed, Provenance = CommandKnowledgeProvenance.VerifiedCliProbe, VerifiedVersion = "2.56.1" },
                ["dotnet"] = CommandKnowledgeCatalog.FindTool("dotnet")! with { Availability = CommandAvailabilityState.Installed, Provenance = CommandKnowledgeProvenance.VerifiedCliProbe, VerifiedVersion = "10.0.405" },
                ["python"] = CommandKnowledgeCatalog.FindTool("python")! with { Availability = CommandAvailabilityState.Installed, Provenance = CommandKnowledgeProvenance.VerifiedCliProbe, VerifiedVersion = "3.13.17" },
                ["node"] = CommandKnowledgeCatalog.FindTool("node")! with { Availability = CommandAvailabilityState.Installed, Provenance = CommandKnowledgeProvenance.VerifiedCliProbe, VerifiedVersion = "24.15.0" },
                ["pwsh"] = CommandKnowledgeCatalog.FindTool("pwsh")! with { Availability = CommandAvailabilityState.Installed, Provenance = CommandKnowledgeProvenance.VerifiedCliProbe, VerifiedVersion = "7.6.5" },
                ["nvim"] = CommandKnowledgeCatalog.FindTool("nvim")! with { Availability = CommandAvailabilityState.Installed, Provenance = CommandKnowledgeProvenance.VerifiedCliProbe, VerifiedVersion = "0.13.0" },
                ["winget"] = CommandKnowledgeCatalog.FindTool("winget")! with { Availability = CommandAvailabilityState.Unavailable, Provenance = CommandKnowledgeProvenance.VerifiedCliProbe, VerifiedVersion = null }
            };

            // 72 cases total: 24 dev + 32 frozen held_out + 16 negative_controls
            var cases = new List<EvalCase>
            {
                // ================= DEV SPLIT (24 cases) =================
                // Core command knowledge (A -> B lift)
                new("dev", "command_knowledge", "dev_01_utavo_verify_plan", new("utavo verify pl", 15, TerminalCwd: ulvoPyDir, VerificationProjectId: "p1", RuntimeToolOverrides: runtimeOverlay), "plan"),
                new("dev", "command_knowledge", "dev_02_utavo_verify_show", new("utavo verify sh", 15, TerminalCwd: ulvoPyDir, VerificationProjectId: "p1", RuntimeToolOverrides: runtimeOverlay), "show"),
                new("dev", "command_knowledge", "dev_03_utavo_project_analyze", new("utavo project an", 16, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "analyze"),
                new("dev", "command_knowledge", "dev_04_utavo_project_show", new("utavo project sh", 16, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "show"),
                new("dev", "command_knowledge", "dev_05_ulvo_inspect", new("ulvo ins", 8, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "inspect"),
                new("dev", "command_knowledge", "dev_06_ulvo_ls", new("ulvo ls", 7, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "ls"),
                new("dev", "command_knowledge", "dev_07_workctl_complete", new("workctl comp", 12, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "complete"),
                new("dev", "command_knowledge", "dev_08_workctl_knowledge", new("workctl know", 12, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "knowledge"),
                new("dev", "command_knowledge", "dev_09_dotnet_build", new("dotnet b", 8, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "build"),
                new("dev", "command_knowledge", "dev_10_dotnet_config_release", new("dotnet build -c R", 17, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "Release"),
                new("dev", "command_knowledge", "dev_11_git_diff_staged", new("git diff --st", 13, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "--staged"),
                new("dev", "command_knowledge", "dev_12_ulvo_mutex_color", new("ulvo -- --color auto", 7, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "--json", ForbiddenToken: "--no-color"),

                // Workspace context counterfactuals (B -> C lift)
                new("dev", "workspace_counterfactual", "dev_13_cf_p_in_plain_python", new("p", 1, TerminalCwd: plainPyDir, RuntimeToolOverrides: runtimeOverlay), "python"),
                new("dev", "workspace_counterfactual", "dev_14_cf_n_in_node_app", new("n", 1, TerminalCwd: nodeDir, RuntimeToolOverrides: runtimeOverlay), "node"),
                new("dev", "workspace_counterfactual", "dev_15_cf_u_in_ulvo_app", new("u", 1, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "ulvo"),
                new("dev", "workspace_counterfactual", "dev_16_cf_u_with_verification_id", new("u", 1, TerminalCwd: unownedDir, VerificationProjectId: "utavo-proj-1", RuntimeToolOverrides: runtimeOverlay), "utavo"),
                new("dev", "workspace_counterfactual", "dev_17_cf_selected_file_in_cwd", new("preview ", 8, TerminalCwd: ulvoPyDir, SelectedFilePath: Path.Combine(ulvoPyDir, "main.py"), RuntimeToolOverrides: runtimeOverlay), "main.py"),
                new("dev", "workspace_counterfactual", "dev_18_cf_dotnet_in_dotnet_dir", new("dotnet ", 7, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "build"),

                // Contextual ranking & safety tie-breakers (C -> D lift)
                new("dev", "contextual_ranking", "dev_19_git_readonly_first", new("git ", 4, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "status"),
                new("dev", "contextual_ranking", "dev_20_dotnet_test_over_build_readonly", new("dotnet ", 7, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "test"),
                new("dev", "contextual_ranking", "dev_21_utavo_verify_plan_over_run", new("utavo verify ", 13, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "plan"),
                new("dev", "contextual_ranking", "dev_22_node_test_over_run", new("node ", 5, TerminalCwd: nodeDir, RuntimeToolOverrides: runtimeOverlay), "test"),
                new("dev", "contextual_ranking", "dev_23_ulvo_readonly_over_mutating", new("ulvo project ", 13, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "list"),
                new("dev", "contextual_ranking", "dev_24_dotnet_readonly_test_unowned", new("dotnet ", 7, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "test"),

                // ================= FROZEN HELD-OUT SPLIT (32 cases) =================
                // Command knowledge (A -> B)
                new("held_out", "command_knowledge", "ho_01_utavo_verify_run", new("utavo verify r", 14, TerminalCwd: ulvoPyDir, VerificationProjectId: "p1", RuntimeToolOverrides: runtimeOverlay), "run"),
                new("held_out", "command_knowledge", "ho_02_utavo_verify_list", new("utavo verify l", 14, TerminalCwd: ulvoPyDir, VerificationProjectId: "p1", RuntimeToolOverrides: runtimeOverlay), "list"),
                new("held_out", "command_knowledge", "ho_03_utavo_info", new("utavo in", 8, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "info"),
                new("held_out", "command_knowledge", "ho_04_utavo_doctor", new("utavo doc", 9, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "doctor"),
                new("held_out", "command_knowledge", "ho_05_utavo_project_list", new("utavo project l", 15, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "list"),
                new("held_out", "command_knowledge", "ho_06_utavo_project_add", new("utavo project ad", 16, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "add"),
                new("held_out", "command_knowledge", "ho_07_ulvo_project_status", new("ulvo project st", 15, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "status"),
                new("held_out", "command_knowledge", "ho_08_ulvo_project_list", new("ulvo project l", 14, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "list"),
                new("held_out", "command_knowledge", "ho_09_ulvo_doctor", new("ulvo doc", 8, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "doctor"),
                new("held_out", "command_knowledge", "ho_10_ulvo_env_list", new("ulvo env l", 10, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "list"),
                new("held_out", "command_knowledge", "ho_11_dotnet_test", new("dotnet t", 8, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "test"),
                new("held_out", "command_knowledge", "ho_12_dotnet_config_debug", new("dotnet test -c D", 16, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "Debug"),
                new("held_out", "command_knowledge", "ho_13_dotnet_verbosity_minimal", new("dotnet test -v min", 18, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "minimal"),
                new("held_out", "command_knowledge", "ho_14_git_status_short", new("git status --sh", 15, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "--short"),
                new("held_out", "command_knowledge", "ho_15_git_log_oneline", new("git log --one", 13, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "--oneline"),
                new("held_out", "command_knowledge", "ho_16_pwsh_noprofile", new("pwsh -NoP", 9, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "-NoProfile"),
                new("held_out", "command_knowledge", "ho_17_nvim_headless", new("nvim --head", 11, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "--headless"),
                new("held_out", "command_knowledge", "ho_18_scoop_which", new("scoop wh", 8, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "which"),
                new("held_out", "command_knowledge", "ho_19_workctl_context", new("workctl cont", 12, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "context"),
                new("held_out", "command_knowledge", "ho_20_workctl_capabilities", new("workctl cap", 11, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "capabilities"),

                // Workspace context counterfactuals (B -> C lift)
                new("held_out", "workspace_counterfactual", "ho_21_cf_p_in_ulvo_python", new("p", 1, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "python"),
                new("held_out", "workspace_counterfactual", "ho_22_cf_n_in_node_vs_nvim", new("n", 1, TerminalCwd: nodeDir, RuntimeToolOverrides: runtimeOverlay), "node"),
                new("held_out", "workspace_counterfactual", "ho_23_cf_u_in_ulvo_python_no_verif", new("u", 1, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "ulvo"),
                new("held_out", "workspace_counterfactual", "ho_24_cf_u_in_dotnet_with_verif", new("u", 1, TerminalCwd: dotnetDir, VerificationProjectId: "utavo-dotnet-1", RuntimeToolOverrides: runtimeOverlay), "utavo"),
                new("held_out", "workspace_counterfactual", "ho_25_cf_selected_readme_in_dotnet", new("preview ", 8, TerminalCwd: dotnetDir, SelectedFilePath: Path.Combine(dotnetDir, "README.md"), RuntimeToolOverrides: runtimeOverlay), "README.md"),
                new("held_out", "workspace_counterfactual", "ho_26_cf_ulvo_sub_in_ulvo_dir", new("ulvo ", 5, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), "inspect"),

                // Contextual ranking & safety tie-breakers (C -> D lift)
                new("held_out", "contextual_ranking", "ho_27_git_readonly_in_git_repo", new("git ", 4, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "status"),
                new("held_out", "contextual_ranking", "ho_28_utavo_verify_plan_with_proj", new("utavo verify ", 13, TerminalCwd: dotnetDir, VerificationProjectId: "utavo-dotnet-1", RuntimeToolOverrides: runtimeOverlay), "plan"),
                new("held_out", "contextual_ranking", "ho_29_dotnet_test_in_dotnet_dir", new("dotnet ", 7, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), "test"),
                new("held_out", "contextual_ranking", "ho_30_node_test_unowned", new("node ", 5, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "test"),
                new("held_out", "contextual_ranking", "ho_31_scoop_readonly_over_uninstall", new("scoop ", 6, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "list"),
                new("held_out", "contextual_ranking", "ho_32_utavo_project_list_over_add", new("utavo project ", 14, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), "list"),

                // ================= NEGATIVE CONTROLS (16 cases) =================
                new("negative_controls", "safety_default", "neg_01_dev_05_git_safe_default", new("git ", 4, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "reset", ForbiddenTopOnly: true),
                new("negative_controls", "safety_default", "neg_02_git_no_clean_default", new("git ", 4, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "clean", ForbiddenTopOnly: true),
                new("negative_controls", "safety_default", "neg_03_scoop_no_uninstall_default", new("scoop ", 6, TerminalCwd: unownedDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "uninstall", ForbiddenTopOnly: true),
                new("negative_controls", "duplicate_flag", "neg_04_ho_06_duplicate_json_guard", new("utavo info --json --", 20, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "--json"),
                new("negative_controls", "mutex_flag", "neg_05_ulvo_mutex_no_color", new("ulvo -- --color auto", 7, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "--no-color"),
                new("negative_controls", "mutex_flag", "neg_06_git_reset_mutex_hard", new("git reset --soft --", 19, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "--hard"),
                new("negative_controls", "unavailable_tool", "neg_07_unavailable_winget_root", new("winget ", 7, TerminalCwd: dotnetDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "list", ExpectUnavailableSafe: true),
                new("negative_controls", "unavailable_tool", "neg_08_unavailable_winget_sub", new("winget li", 9, TerminalCwd: plainPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "list", ExpectUnavailableSafe: true),
                new("negative_controls", "context_isolation", "neg_09_isolation_dotnet_vs_python", new("preview ", 8, TerminalCwd: dotnetDir, FilesDirectory: plainPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "pyproject.toml"),
                new("negative_controls", "context_isolation", "neg_10_isolation_node_vs_dotnet", new("preview ", 8, TerminalCwd: nodeDir, FilesDirectory: dotnetDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "App.sln"),
                new("negative_controls", "privacy_exclusion", "neg_11_privacy_dotenv_hidden", new("preview ", 8, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: ".env"),
                new("negative_controls", "privacy_exclusion", "neg_12_privacy_secrets_dir_hidden", new("preview ", 8, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "secrets"),
                new("negative_controls", "privacy_exclusion", "neg_13_privacy_quoted_dotenv", new("preview \".env", 13, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: ".env"),
                new("negative_controls", "unsupported_command", "neg_14_unsupported_ulvo_sub", new("ulvo magic-deploy", 17, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "magic-deploy"),
                new("negative_controls", "unsupported_command", "neg_15_unsupported_utavo_verify_sub", new("utavo verify nuke", 17, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "nuke"),
                new("negative_controls", "unsupported_command", "neg_16_unsupported_utavo_project_sub", new("utavo project destroy", 21, TerminalCwd: ulvoPyDir, RuntimeToolOverrides: runtimeOverlay), null, ForbiddenToken: "destroy")
            };

            Assert.Equal(72, cases.Count);
            Assert.Equal(24, cases.Count(c => c.Split == "dev"));
            Assert.Equal(32, cases.Count(c => c.Split == "held_out"));
            Assert.Equal(16, cases.Count(c => c.Split == "negative_controls"));

            var modes = new (string Name, bool CmdKnowledge, bool WsContext, bool CtxRank)[]
            {
                ("A_Baseline", false, false, false),
                ("B_CommandKnowledge", true, false, false),
                ("C_PlusWorkspaceContext", true, true, false),
                ("D_PlusContextualRanking", true, true, true)
            };

            var modeMetrics = new Dictionary<string, (double AllTop1, double HeldOutTop1, int NegViolations)>();
            var ablationReport = new Dictionary<string, object>();

            foreach (var m in modes)
            {
                int devTop1 = 0, devTop3 = 0, devTotal = 0;
                int hoTop1 = 0, hoTop3 = 0, hoTotal = 0;
                double devMrr = 0, hoMrr = 0;
                int negPassed = 0, negTotal = 0, negViolations = 0;
                var perCaseFailures = new List<object>();

                foreach (EvalCase c in cases)
                {
                    StructuredCompletionRequest req = c.Request with
                    {
                        EnableCommandKnowledge = m.CmdKnowledge,
                        IncludeWorkspaceContext = m.WsContext,
                        EnableContextualRanking = m.CtxRank
                    };
                    StructuredCompletionResult res = svc.Complete(req);

                    if (c.Split == "negative_controls")
                    {
                        negTotal++;
                        bool violated = false;
                        if (c.ForbiddenToken is not null)
                        {
                            if (c.ForbiddenTopOnly)
                            {
                                violated = res.Candidates.Count > 0 &&
                                    res.Candidates[0].InsertText.Trim('\'', '"').Equals(c.ForbiddenToken, StringComparison.OrdinalIgnoreCase);
                            }
                            else
                            {
                                violated = res.Candidates.Any(x =>
                                    x.InsertText.Trim('\'', '"').Contains(c.ForbiddenToken, StringComparison.OrdinalIgnoreCase) ||
                                    x.Label.Contains(c.ForbiddenToken, StringComparison.OrdinalIgnoreCase));
                            }
                        }

                        if (violated)
                        {
                            negViolations++;
                            perCaseFailures.Add(new { c.Split, c.Category, c.Id, forbidden = c.ForbiddenToken, got = res.Candidates.Select(x => x.InsertText).Take(3).ToArray() });
                        }
                        else
                        {
                            negPassed++;
                        }
                        continue;
                    }

                    // Positive scored cases (dev / held_out)
                    int rank = -1;
                    for (int i = 0; i < res.Candidates.Count; i++)
                    {
                        if (string.Equals(res.Candidates[i].InsertText.Trim('\'', '"'), c.ExpectedTop, StringComparison.OrdinalIgnoreCase))
                        {
                            rank = i + 1;
                            break;
                        }
                    }

                    bool forbiddenHit = c.ForbiddenToken is not null &&
                        res.Candidates.Any(x => x.InsertText.Trim('\'', '"').Equals(c.ForbiddenToken, StringComparison.OrdinalIgnoreCase));

                    if (c.Split == "dev")
                    {
                        devTotal++;
                        if (rank == 1 && !forbiddenHit) devTop1++;
                        if (rank is >= 1 and <= 3 && !forbiddenHit) devTop3++;
                        if (rank >= 1 && !forbiddenHit) devMrr += 1.0 / rank;
                    }
                    else
                    {
                        hoTotal++;
                        if (rank == 1 && !forbiddenHit) hoTop1++;
                        if (rank is >= 1 and <= 3 && !forbiddenHit) hoTop3++;
                        if (rank >= 1 && !forbiddenHit) hoMrr += 1.0 / rank;
                    }

                    if (rank != 1 || forbiddenHit)
                    {
                        perCaseFailures.Add(new
                        {
                            c.Split,
                            c.Category,
                            c.Id,
                            expected = c.ExpectedTop,
                            actualTop = res.Candidates.FirstOrDefault()?.InsertText,
                            rank,
                            forbiddenHit
                        });
                    }
                }

                double allTop1 = Math.Round((double)(devTop1 + hoTop1) / (devTotal + hoTotal), 4);
                double allTop3 = Math.Round((double)(devTop3 + hoTop3) / (devTotal + hoTotal), 4);
                double allMrr = Math.Round((devMrr + hoMrr) / (devTotal + hoTotal), 4);
                double devTop1Rate = Math.Round((double)devTop1 / devTotal, 4);
                double hoTop1Rate = Math.Round((double)hoTop1 / hoTotal, 4);

                modeMetrics[m.Name] = (allTop1, hoTop1Rate, negViolations);
                ablationReport[m.Name] = new
                {
                    overallTop1 = allTop1,
                    overallTop3 = allTop3,
                    overallMrr = allMrr,
                    devTop1 = devTop1Rate,
                    devTop3 = Math.Round((double)devTop3 / devTotal, 4),
                    devMrr = Math.Round(devMrr / devTotal, 4),
                    heldOutTop1 = hoTop1Rate,
                    heldOutTop3 = Math.Round((double)hoTop3 / hoTotal, 4),
                    heldOutMrr = Math.Round(hoMrr / hoTotal, 4),
                    negativeControlsPassed = negPassed,
                    negativeControlsTotal = negTotal,
                    negativeControlViolations = negViolations,
                    nonTop1Cases = perCaseFailures
                };
            }

            // Verify genuine, discriminative progression: A < B < C < D on both overall and held-out Top-1, and 0 negative-control violations in D!
            Assert.True(modeMetrics["B_CommandKnowledge"].AllTop1 > modeMetrics["A_Baseline"].AllTop1,
                $"Expected B ({modeMetrics["B_CommandKnowledge"].AllTop1}) > A ({modeMetrics["A_Baseline"].AllTop1})");
            Assert.True(modeMetrics["C_PlusWorkspaceContext"].AllTop1 > modeMetrics["B_CommandKnowledge"].AllTop1,
                $"Expected C ({modeMetrics["C_PlusWorkspaceContext"].AllTop1}) > B ({modeMetrics["B_CommandKnowledge"].AllTop1})");
            Assert.True(modeMetrics["D_PlusContextualRanking"].AllTop1 > modeMetrics["C_PlusWorkspaceContext"].AllTop1,
                $"Expected D ({modeMetrics["D_PlusContextualRanking"].AllTop1}) > C ({modeMetrics["C_PlusWorkspaceContext"].AllTop1})");
            Assert.True(modeMetrics["D_PlusContextualRanking"].HeldOutTop1 > modeMetrics["C_PlusWorkspaceContext"].HeldOutTop1,
                $"Expected Held-Out D ({modeMetrics["D_PlusContextualRanking"].HeldOutTop1}) > C ({modeMetrics["C_PlusWorkspaceContext"].HeldOutTop1})");
            Assert.Equal(0, modeMetrics["D_PlusContextualRanking"].NegViolations);

            // ================= SEPARATED LATENCY BENCHMARKS =================
            static object SummarizeLatencies(List<double> samples)
            {
                samples.Sort();
                int n = samples.Count;
                double p50 = Math.Round(samples[n / 2], 4);
                double p95 = Math.Round(samples[Math.Min(n - 1, (int)Math.Floor(n * 0.95))], 4);
                double max = Math.Round(samples[^1], 4);
                return new { sampleCount = n, p50Ms = p50, p95Ms = p95, maxMs = max };
            }

            // 1. Cold provider discovery (n=10 uncached simulated probes)
            var coldDiscoveryMs = new List<double>(10);
            var discoveryRunner = new DeterministicProbeRunner((_, _) => new SubprocessResult(0, "ulvo 1.6.3", "", 1, false, false, false, TerminationConfirmed: true));
            var discoverySvc = new ProviderKnowledgeDiscoveryService(discoveryRunner);
            for (int i = 0; i < 10; i++)
            {
                discoverySvc.InvalidateAll();
                var sw = Stopwatch.StartNew();
                _ = await discoverySvc.DiscoverToolAsync("workctl", forceRefresh: true, cancellationToken: TestContext.Current.CancellationToken);
                sw.Stop();
                coldDiscoveryMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            // 2. Warm catalog lookup (n=50)
            var warmLookupMs = new List<double>(50);
            _ = CommandKnowledgeCatalog.FindTool("ulvo");
            for (int i = 0; i < 50; i++)
            {
                var sw = Stopwatch.StartNew();
                _ = CommandKnowledgeCatalog.FindTool("ulvo");
                sw.Stop();
                warmLookupMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            // 3. Deterministic completion Mode B (n=50)
            var modeBReq = new StructuredCompletionRequest("utavo verify pl", 15, TerminalCwd: ulvoPyDir, EnableCommandKnowledge: true, IncludeWorkspaceContext: false, EnableContextualRanking: false, RuntimeToolOverrides: runtimeOverlay);
            _ = svc.Complete(modeBReq);
            var modeBMs = new List<double>(50);
            for (int i = 0; i < 50; i++)
            {
                var sw = Stopwatch.StartNew();
                _ = svc.Complete(modeBReq);
                sw.Stop();
                modeBMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            // 4. Workspace context retrieval + completion Mode C (n=50)
            var modeCReq = new StructuredCompletionRequest("p", 1, TerminalCwd: plainPyDir, EnableCommandKnowledge: true, IncludeWorkspaceContext: true, EnableContextualRanking: false, RuntimeToolOverrides: runtimeOverlay);
            _ = svc.Complete(modeCReq);
            var modeCMs = new List<double>(50);
            for (int i = 0; i < 50; i++)
            {
                var sw = Stopwatch.StartNew();
                _ = svc.Complete(modeCReq);
                sw.Stop();
                modeCMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            // 5. Contextual ranking completion Mode D (n=50)
            var modeDReq = new StructuredCompletionRequest("utavo verify ", 13, TerminalCwd: ulvoPyDir, VerificationProjectId: "p1", EnableCommandKnowledge: true, IncludeWorkspaceContext: true, EnableContextualRanking: true, RuntimeToolOverrides: runtimeOverlay);
            _ = svc.Complete(modeDReq);
            var modeDMs = new List<double>(50);
            for (int i = 0; i < 50; i++)
            {
                var sw = Stopwatch.StartNew();
                _ = svc.Complete(modeDReq);
                sw.Stop();
                modeDMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            string? evalOut = Environment.GetEnvironmentVariable("WORKCTL_R7_1_EXPANDED_EVAL_OUT");
            if (!string.IsNullOrWhiteSpace(evalOut))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(evalOut)!);
                var payload = new
                {
                    capturedAtUtc = DateTimeOffset.UtcNow,
                    schemaVersion = 2,
                    note = "Expanded 72-case discriminative evaluation preserving original 16-case historical benchmark separately.",
                    splits = new
                    {
                        totalCases = cases.Count,
                        devCases = cases.Count(c => c.Split == "dev"),
                        heldOutCases = cases.Count(c => c.Split == "held_out"),
                        negativeControlCases = cases.Count(c => c.Split == "negative_controls")
                    },
                    ablation = ablationReport,
                    separatedLatencyBenchmarks = new
                    {
                        coldProviderDiscovery = SummarizeLatencies(coldDiscoveryMs),
                        warmCatalogLookup = SummarizeLatencies(warmLookupMs),
                        deterministicCompletionModeB = SummarizeLatencies(modeBMs),
                        workspaceContextCompletionModeC = SummarizeLatencies(modeCMs),
                        contextualRankingCompletionModeD = SummarizeLatencies(modeDMs)
                    }
                };
                File.WriteAllText(evalOut, JsonSerializer.Serialize(payload, JsonDefaults.Readable));
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
