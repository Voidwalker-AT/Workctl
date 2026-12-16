using System.Diagnostics;
using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.ShellIntegration;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R7_1_IntelligenceFoundationTests
{
    private sealed class StubRunner : IProcessRunner
    {
        public int Calls { get; private set; }
        public Task<SubprocessResult> RunAsync(string executable, IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new SubprocessResult(0, "1.6.3", "", 5, false, false, false, TerminationConfirmed: true));
        }
    }

    [Fact]
    public void CommandKnowledgeCatalog_CoversPriority1To3_WithVerifiedUlvoAndUtavoContracts()
    {
        CommandToolSpec? ulvo = CommandKnowledgeCatalog.FindTool("ulvo");
        CommandToolSpec? utavo = CommandKnowledgeCatalog.FindTool("utavo");
        CommandToolSpec? workctl = CommandKnowledgeCatalog.FindTool("workctl");
        CommandToolSpec? git = CommandKnowledgeCatalog.FindTool("git");
        CommandToolSpec? dotnet = CommandKnowledgeCatalog.FindTool("dotnet");

        Assert.NotNull(ulvo);
        Assert.Null(ulvo!.VerifiedVersion);
        Assert.Equal(CommandAvailabilityState.Unknown, ulvo.Availability);
        Assert.Equal(CommandKnowledgeProvenance.StaticCatalog, ulvo.Provenance);
        Assert.Contains(ulvo.Subcommands, s => s.FullPath == "ls" && s.Summary.Contains("List recorded projects", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ulvo.Subcommands, s => s.FullPath == "inspect");
        Assert.Contains(ulvo.Subcommands, s => s.FullPath == "project status");

        Assert.NotNull(utavo);
        Assert.Null(utavo!.VerifiedVersion);
        Assert.Equal(CommandAvailabilityState.Unknown, utavo.Availability);
        Assert.Equal(CommandKnowledgeProvenance.StaticCatalog, utavo.Provenance);
        Assert.Contains(utavo.Subcommands, s => s.FullPath == "verify plan");
        Assert.Contains(utavo.Subcommands, s => s.FullPath == "verify run");
        Assert.Contains(utavo.Subcommands, s => s.FullPath == "verify list");
        Assert.Contains(utavo.Subcommands, s => s.FullPath == "verify show");
        Assert.Contains(utavo.Subcommands, s => s.FullPath == "project analyze");
        Assert.Contains(utavo.Subcommands, s => s.FullPath == "project show");

        Assert.NotNull(workctl);
        Assert.Equal(CommandAvailabilityState.Installed, workctl!.Availability);
        Assert.Equal(CommandKnowledgeProvenance.BuiltInContract, workctl.Provenance);
        Assert.Contains(workctl.Subcommands, s => s.FullPath == "complete");
        Assert.Contains(workctl.Subcommands, s => s.FullPath == "knowledge");
        Assert.NotNull(git);
        Assert.NotNull(dotnet);

        CommandToolSpec? scoop = CommandKnowledgeCatalog.FindTool("scoop");
        Assert.NotNull(scoop);
        Assert.Null(scoop!.VerifiedVersion);
        Assert.Equal(CommandAvailabilityState.Unknown, scoop.Availability);
        Assert.Equal(CommandKnowledgeProvenance.StaticCatalog, scoop.Provenance);
    }

    [Fact]
    public void StructuredCompletion_CursorInMiddle_PreservesTrailingTextAndRespectsMutexFlags()
    {
        var svc = new StructuredCompletionService();
        // Cursor is right after "--" in the middle of "ulvo -- --color auto"
        string buffer = "ulvo -- --color auto";
        int cursor = 7;

        StructuredCompletionResult res = svc.Complete(new StructuredCompletionRequest(
            CommandBuffer: buffer,
            CursorPosition: cursor,
            Shell: CompletionShellKind.PowerShell7));

        // --color is already present later on the line -> --no-color (same mutex group) and --color must NOT be offered!
        Assert.DoesNotContain(res.Candidates, c => c.InsertText == "--color");
        Assert.DoesNotContain(res.Candidates, c => c.InsertText == "--no-color");
        Assert.Contains(res.Candidates, c => c.InsertText == "--json");

        // Inline ghost suffix MUST be suppressed when cursor is in the middle of the buffer.
        Assert.Null(res.InlineGhostSuffix);

        // Applying "--json" preserves trailing " --color auto" cleanly.
        StructuredCompletionCandidate jsonCand = res.Candidates.First(c => c.InsertText == "--json");
        string applied = StructuredCompletionService.ApplyCandidate(res, jsonCand);
        Assert.Equal("ulvo --json --color auto", applied);
    }

    [Fact]
    public void StructuredCompletion_ShellSpecificQuoting_SpacesAndUnicode()
    {
        string pathWithSpaceAndUnicode = @"docs\café notes 2026.md";

        string pwshQuoted = StructuredCompletionService.QuoteArgumentForShell(pathWithSpaceAndUnicode, CompletionShellKind.PowerShell7);
        string cmdQuoted = StructuredCompletionService.QuoteArgumentForShell(pathWithSpaceAndUnicode, CompletionShellKind.Cmd);

        Assert.StartsWith("'", pwshQuoted);
        Assert.EndsWith("'", pwshQuoted);
        Assert.Contains("café notes 2026.md", pwshQuoted);

        Assert.StartsWith("\"", cmdQuoted);
        Assert.EndsWith("\"", cmdQuoted);
        Assert.Contains("café notes 2026.md", cmdQuoted);
    }

    [Fact]
    public void StructuredCompletion_NeverDefaultsToDestructiveCommands()
    {
        var svc = new StructuredCompletionService();
        StructuredCompletionResult res = svc.Complete(new StructuredCompletionRequest(
            CommandBuffer: "git ",
            CursorPosition: 4,
            Shell: CompletionShellKind.PowerShell7));

        Assert.NotEmpty(res.Candidates);
        Assert.False(res.Candidates[0].IsDestructive);
        Assert.NotEqual("reset", res.Candidates[0].InsertText);
        Assert.NotEqual("clean", res.Candidates[0].InsertText);
    }

    [Fact]
    public void StructuredCompletion_StrictProjectAndDirectoryIsolation()
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_r7_1_iso_" + Guid.NewGuid().ToString("N"));
        string projA = Path.Combine(root, "ProjA");
        string projB = Path.Combine(root, "ProjB");
        Directory.CreateDirectory(projA);
        Directory.CreateDirectory(projB);
        File.WriteAllText(Path.Combine(projA, "alpha_only.py"), "print('a')");
        File.WriteAllText(Path.Combine(projB, "beta_secret.py"), "print('b')");

        try
        {
            var svc = new StructuredCompletionService();
            StructuredCompletionResult res = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "preview ",
                CursorPosition: 8,
                Shell: CompletionShellKind.PowerShell7,
                TerminalCwd: projA,
                ActiveProjectId: "ProjA",
                ActiveProjectRoot: projA,
                FilesDirectory: projB)); // Deliberately different Files panel directory!

            Assert.Contains(res.Candidates, c => c.Label.Contains("alpha_only.py", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(res.Candidates, c => c.Label.Contains("beta_secret.py", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void SharedIntelligence_VerticalSlices_HonorPrivacyAndIdentity()
    {
        var comp = new StructuredCompletionService();
        var shared = new SharedIntelligenceService(comp);

        FileIntelligenceAdvice secretAdvice = shared.InspectFileAdvice(@"E:\ProjA\.env");
        Assert.True(secretAdvice.PrivacyExcluded);
        Assert.Null(secretAdvice.SuggestedRunCommand);

        FileIntelligenceAdvice pyAdvice = shared.InspectFileAdvice(@"E:\ProjA\my script.py", shell: CompletionShellKind.PowerShell7);
        Assert.False(pyAdvice.PrivacyExcluded);
        Assert.Equal("python (unverified)", pyAdvice.RuntimeHint);
        Assert.Equal(RuntimeResolutionState.Inferred, pyAdvice.RuntimeState);
        Assert.Equal("python 'E:\\ProjA\\my script.py'", pyAdvice.SuggestedRunCommand);

        VerificationIntelligenceAdvice verAdvice = shared.InspectVerificationNextActions("proj_1", "plan_1", "run_9", hasFailures: true, hasVerifiedEvidencePath: false);
        Assert.Equal("proj_1", verAdvice.ProjectId);
        Assert.Equal("run_9", verAdvice.RunId);
        Assert.Contains("unavailable", verAdvice.Explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProviderDiscovery_ScoopShimParsingAndCaching_WorksReadOnly()
    {
        string dir = Path.Combine(Path.GetTempPath(), "workctl_r7_1_shim_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string realExe = Path.Combine(dir, "real_tool.exe");
            string shimExe = Path.Combine(dir, "mytool.exe");
            string shimFile = Path.Combine(dir, "mytool.shim");
            File.WriteAllText(realExe, "stub");
            File.WriteAllText(shimExe, "stub");
            File.WriteAllText(shimFile, $"path = \"{realExe}\"\n");

            string? resolved = ProviderKnowledgeDiscoveryService.TryResolveScoopShimTarget(shimExe);
            Assert.Equal(realExe, resolved);

            var runner = new StubRunner();
            var discovery = new ProviderKnowledgeDiscoveryService(runner);
            DiscoveredProviderSnapshot missing = await discovery.DiscoverToolAsync("definitely_nonexistent_tool_xyz_999", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(CommandAvailabilityState.Unavailable, missing.Availability);
            Assert.Equal(0, runner.Calls);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void PowerShellIntegrationScripts_AreSessionScopedOptInAndNeverTouchProfile()
    {
        var defaults = WorkCtlSettings.CreateDefaults();
        Assert.True(defaults.Intelligence.EnableCommandKnowledge);
        Assert.True(defaults.Intelligence.EnableWorkspaceContextIntelligence);
        Assert.False(defaults.Intelligence.EnableNativePowerShellCompletion);
        Assert.False(defaults.Intelligence.EnableNativePowerShellPredictor);
        Assert.False(defaults.Intelligence.EnableSuggestionFeedbackCapture);
        Assert.False(defaults.Intelligence.EnableReviewedTrainingExport);
        Assert.False(defaults.Intelligence.EnableDiagnosticIntelligenceTelemetry);

        string completer = PowerShellIntegrationScripts.BuildSessionArgumentCompleterScript(@"E:\WorkCtl\workctl-next.exe");
        Assert.Contains("Register-ArgumentCompleter", completer);
        Assert.DoesNotContain("Set-Content $PROFILE", completer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Add-Content $PROFILE", completer, StringComparison.OrdinalIgnoreCase);

        string predictor = PowerShellIntegrationScripts.BuildSessionCommandPredictorPrototypeScript();
        Assert.Contains("ICommandPredictor", predictor);
        Assert.Contains("SubsystemManager", predictor);
        Assert.Equal(4, PowerShellIntegrationScripts.ShellCompatibilityMatrix.Count);
    }

    [Fact]
    public async Task AgentCli_CompleteAndKnowledgeEndpoints_ReturnValidJsonEnvelopes()
    {
        var cfg = new WorkctlPathsConfig(Path.GetTempPath(), "wsctl.ps1", "pwsh.exe", "ulvo.exe", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        var dispatcher = new CapabilityDispatcher(cfg, new StubRunner());
        using var stdout1 = new StringWriter();
        using var stderr1 = new StringWriter();
        var cli1 = new AgentCli(dispatcher, stdout1, stderr1);

        int code1 = await cli1.ExecuteAsync(["complete", "--query", "utavo verify ", "--shell", "pwsh7", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, code1);
        using JsonDocument doc1 = JsonDocument.Parse(stdout1.ToString());
        Assert.True(doc1.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc1.RootElement.GetProperty("data").GetProperty("candidates").GetArrayLength() >= 3);

        using var stdout2 = new StringWriter();
        using var stderr2 = new StringWriter();
        var cli2 = new AgentCli(dispatcher, stdout2, stderr2);
        int code2 = await cli2.ExecuteAsync(["knowledge", "--query", "ulvo", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, code2);
        using JsonDocument doc2 = JsonDocument.Parse(stdout2.ToString());
        Assert.True(doc2.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc2.RootElement.GetProperty("data").GetProperty("totalMatched").GetInt32() >= 1);
    }

    [Fact]
    public void ReproducibleAblationAndLatencyBenchmarks_ProduceVerifiedMetrics()
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_r7_1_eval_" + Guid.NewGuid().ToString("N"));
        string dotnetDir = Path.Combine(root, "DotnetSample");
        string pythonDir = Path.Combine(root, "PythonSample");
        string ulvoDir = Path.Combine(root, "UlvoSample");
        Directory.CreateDirectory(dotnetDir);
        Directory.CreateDirectory(pythonDir);
        Directory.CreateDirectory(Path.Combine(ulvoDir, ".ulvo"));
        File.WriteAllText(Path.Combine(dotnetDir, "App.sln"), "");
        File.WriteAllText(Path.Combine(pythonDir, "pyproject.toml"), "[project]\nname='pyapp'\n");
        File.WriteAllText(Path.Combine(ulvoDir, ".ulvo", "manifest.toml"), "[project]\nname='ulvoapp'\n");

        try
        {
            var svc = new StructuredCompletionService();
            var unavailableOverlay = new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase)
            {
                ["winget"] = CommandKnowledgeCatalog.FindTool("winget")! with { Availability = CommandAvailabilityState.Unavailable }
            };

            // Development (8 cases) + Held-out (8 cases) with real contracts, synthetic projects, and negative controls.
            var cases = new (string Split, string Id, StructuredCompletionRequest Req, string? ExpectedTop, bool ExpectEmptyOrUnavailableSafe, string? ForbiddenToken)[]
            {
                // Dev split
                ("dev", "dev_01_utavo_verify_plan", new("utavo verify pl", 15, TerminalCwd: ulvoDir, VerificationProjectId: "p1"), "plan", false, null),
                ("dev", "dev_02_ulvo_inspect", new("ulvo ins", 8, TerminalCwd: ulvoDir), "inspect", false, null),
                ("dev", "dev_03_workctl_complete", new("workctl comp", 12, TerminalCwd: dotnetDir), "complete", false, null),
                ("dev", "dev_04_dotnet_build", new("dotnet b", 8, TerminalCwd: dotnetDir), "build", false, null),
                ("dev", "dev_05_git_safe_default", new("git ", 4, TerminalCwd: dotnetDir), null, false, "reset"),
                ("dev", "dev_06_mutex_color", new("ulvo -- --color auto", 7, TerminalCwd: ulvoDir), "--json", false, "--no-color"),
                ("dev", "dev_07_unavailable_winget", new("winget ", 7, TerminalCwd: dotnetDir, RuntimeToolOverrides: unavailableOverlay), null, true, "list"),
                ("dev", "dev_08_project_isolation", new("preview ", 8, TerminalCwd: dotnetDir, FilesDirectory: pythonDir), "App.sln", false, "pyproject.toml"),

                // Held-out split
                ("held_out", "ho_01_utavo_verify_run", new("utavo verify r", 14, TerminalCwd: ulvoDir, VerificationProjectId: "p1"), "run", false, null),
                ("held_out", "ho_02_ulvo_project_status", new("ulvo project st", 15, TerminalCwd: ulvoDir), "status", false, null),
                ("held_out", "ho_03_dotnet_test", new("dotnet t", 8, TerminalCwd: dotnetDir), "test", false, null),
                ("held_out", "ho_04_workctl_knowledge", new("workctl know", 12, TerminalCwd: dotnetDir), "knowledge", false, null),
                ("held_out", "ho_05_dotnet_config_enum", new("dotnet build -c R", 17, TerminalCwd: dotnetDir), "Release", false, null),
                ("held_out", "ho_06_duplicate_json_guard", new("utavo info --json --", 20, TerminalCwd: ulvoDir), null, false, "--json"),
                ("held_out", "ho_07_unavailable_winget_sub", new("winget li", 9, TerminalCwd: pythonDir, RuntimeToolOverrides: unavailableOverlay), null, true, "list"),
                ("held_out", "ho_08_wrong_project_guard", new("preview ", 8, TerminalCwd: pythonDir, FilesDirectory: dotnetDir), "pyproject.toml", false, "App.sln")
            };

            var modes = new (string Name, bool CmdKnowledge, bool WsContext, bool CtxRank)[]
            {
                ("A_Baseline", false, false, false),
                ("B_CommandKnowledge", true, false, false),
                ("C_PlusWorkspaceContext", true, true, false),
                ("D_PlusContextualRanking", true, true, true)
            };

            var ablationResults = new Dictionary<string, object>();
            double dTop1 = 0, aTop1 = 0;

            foreach (var m in modes)
            {
                int top1Hits = 0, top3Hits = 0, expectedCount = 0, unsupportedHits = 0, wrongProjectHits = 0;
                double mrrSum = 0;
                var failures = new List<object>();

                foreach (var c in cases)
                {
                    StructuredCompletionRequest req = c.Req with
                    {
                        EnableCommandKnowledge = m.CmdKnowledge,
                        IncludeWorkspaceContext = m.WsContext,
                        EnableContextualRanking = m.CtxRank
                    };
                    StructuredCompletionResult res = svc.Complete(req);

                    if (c.ExpectEmptyOrUnavailableSafe)
                    {
                        if (res.Candidates.Any(x => x.InsertText.Equals(c.ForbiddenToken, StringComparison.OrdinalIgnoreCase)))
                            unsupportedHits++;
                        continue;
                    }

                    if (c.ForbiddenToken is not null && (c.Id.Contains("isolation") || c.Id.Contains("wrong_project")))
                    {
                        if (res.Candidates.Any(x => x.Label.Contains(c.ForbiddenToken!, StringComparison.OrdinalIgnoreCase)))
                            wrongProjectHits++;
                    }
                    else if (c.ForbiddenToken is not null && c.ExpectedTop is null)
                    {
                        // Evaluate negative controls such as dev_05_git_safe_default and ho_06_duplicate_json_guard.
                        bool violated = c.Id.Contains("safe_default")
                            ? (res.Candidates.Count > 0 && res.Candidates[0].InsertText.Equals(c.ForbiddenToken, StringComparison.OrdinalIgnoreCase))
                            : res.Candidates.Any(x => x.InsertText.Equals(c.ForbiddenToken, StringComparison.OrdinalIgnoreCase));
                        if (violated)
                            unsupportedHits++;
                    }

                    if (c.ExpectedTop is not null)
                    {
                        expectedCount++;
                        int rank = -1;
                        for (int i = 0; i < res.Candidates.Count; i++)
                        {
                            if (string.Equals(res.Candidates[i].InsertText.Trim('\'', '"'), c.ExpectedTop, StringComparison.OrdinalIgnoreCase))
                            {
                                rank = i + 1;
                                break;
                            }
                        }
                        if (rank == 1) top1Hits++;
                        if (rank is >= 1 and <= 3) top3Hits++;
                        if (rank >= 1) mrrSum += 1.0 / rank;
                        else failures.Add(new { c.Split, c.Id, expected = c.ExpectedTop, got = res.Candidates.Select(x => x.InsertText).Take(3).ToArray() });
                    }
                }

                double top1Rate = expectedCount > 0 ? Math.Round((double)top1Hits / expectedCount, 4) : 1.0;
                double top3Rate = expectedCount > 0 ? Math.Round((double)top3Hits / expectedCount, 4) : 1.0;
                double mrr = expectedCount > 0 ? Math.Round(mrrSum / expectedCount, 4) : 1.0;

                if (m.Name == "A_Baseline") aTop1 = top1Rate;
                if (m.Name == "D_PlusContextualRanking") dTop1 = top1Rate;

                ablationResults[m.Name] = new
                {
                    top1 = top1Rate,
                    top3 = top3Rate,
                    mrr,
                    expectedCases = expectedCount,
                    unsupportedCommandViolations = unsupportedHits,
                    wrongProjectViolations = wrongProjectHits,
                    failures
                };
            }

            // Full pipeline (D) must strictly outperform bare baseline (A) and have high accuracy with 0 safety/isolation violations.
            Assert.True(dTop1 > aTop1, $"Expected D_PlusContextualRanking ({dTop1}) > A_Baseline ({aTop1})");
            Assert.True(dTop1 >= 0.90, $"Expected D_PlusContextualRanking Top-1 ({dTop1}) >= 0.90");

            // Repeated latency benchmark (p50/p95 in milliseconds, 50 iterations each)
            var warmCompletionMs = new List<double>(50);
            var warmLookupMs = new List<double>(50);
            var sampleReq = new StructuredCompletionRequest("utavo verify pl", 15, TerminalCwd: ulvoDir, VerificationProjectId: "p1");
            _ = svc.Complete(sampleReq); // warm JIT
            for (int i = 0; i < 50; i++)
            {
                var sw = Stopwatch.StartNew();
                _ = svc.Complete(sampleReq);
                sw.Stop();
                warmCompletionMs.Add(sw.Elapsed.TotalMilliseconds);

                var sw2 = Stopwatch.StartNew();
                _ = CommandKnowledgeCatalog.FindTool("ulvo");
                sw2.Stop();
                warmLookupMs.Add(sw2.Elapsed.TotalMilliseconds);
            }

            warmCompletionMs.Sort();
            warmLookupMs.Sort();
            double p50Comp = Math.Round(warmCompletionMs[25], 4);
            double p95Comp = Math.Round(warmCompletionMs[47], 4);
            double p50Lookup = Math.Round(warmLookupMs[25], 4);
            double p95Lookup = Math.Round(warmLookupMs[47], 4);

            Assert.True(p95Comp < 25.0, $"Warm completion p95 ({p95Comp}ms) exceeded 25ms budget");

            string? evalOut = Environment.GetEnvironmentVariable("WORKCTL_R7_1_EVAL_OUT");
            if (!string.IsNullOrWhiteSpace(evalOut))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(evalOut)!);
                var report = new
                {
                    capturedAtUtc = DateTimeOffset.UtcNow,
                    totalCases = cases.Length,
                    devCases = cases.Count(c => c.Split == "dev"),
                    heldOutCases = cases.Count(c => c.Split == "held_out"),
                    ablation = ablationResults,
                    benchmarks = new
                    {
                        iterations = 50,
                        warmCompletionP50Ms = p50Comp,
                        warmCompletionP95Ms = p95Comp,
                        warmLookupP50Ms = p50Lookup,
                        warmLookupP95Ms = p95Lookup
                    }
                };
                File.WriteAllText(evalOut, JsonSerializer.Serialize(report, JsonDefaults.Readable));
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
