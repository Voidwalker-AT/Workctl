using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using WorkCtlNext.ShellIntegration;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R7_2_NativeIntelligenceTests
{
    [Fact]
    public void F01_NodeNpmSeparated_TestRisksInteractive_UlvoContractsAccurate()
    {
        CommandToolSpec? node = CommandKnowledgeCatalog.FindTool("node");
        CommandToolSpec? npm = CommandKnowledgeCatalog.FindTool("npm");
        Assert.NotNull(node);
        Assert.NotNull(npm);
        Assert.Equal("node", node!.ToolId);
        Assert.Equal("npm", npm!.ToolId);
        Assert.DoesNotContain("npm", node.Aliases, StringComparer.OrdinalIgnoreCase);
        Assert.Empty(node.Subcommands);

        CommandSubcommandSpec npmTest = Assert.Single(npm.Subcommands, s => s.FullPath == "test");
        Assert.Equal(CommandRiskLevel.Interactive, npmTest.Risk);
        CommandSubcommandSpec npmRun = Assert.Single(npm.Subcommands, s => s.FullPath == "run");
        Assert.Equal(CommandRiskLevel.Interactive, npmRun.Risk);

        CommandToolSpec dotnet = CommandKnowledgeCatalog.FindTool("dotnet")!;
        CommandSubcommandSpec dotnetTest = Assert.Single(dotnet.Subcommands, s => s.FullPath == "test");
        Assert.Equal(CommandRiskLevel.Interactive, dotnetTest.Risk);

        // Actual ULVO 1.6.3 contracts
        CommandToolSpec ulvo = CommandKnowledgeCatalog.FindTool("ulvo")!;
        CommandSubcommandSpec ulvoExec = Assert.Single(ulvo.Subcommands, s => s.FullPath == "exec");
        Assert.Contains(ulvoExec.Options, o => o.Name == "--tool");
        Assert.Contains(ulvoExec.Options, o => o.Name == "--toolchain");
        Assert.DoesNotContain("<env>", ulvoExec.Usage, StringComparison.OrdinalIgnoreCase);

        CommandSubcommandSpec ulvoRun = Assert.Single(ulvo.Subcommands, s => s.FullPath == "run");
        Assert.Contains(ulvoRun.Options, o => o.Name == "--keep-env");
        Assert.Contains(ulvoRun.Options, o => o.Name == "--mode");

        CommandSubcommandSpec ulvoEnv = Assert.Single(ulvo.Subcommands, s => s.FullPath == "env");
        Assert.DoesNotContain("create", ulvoEnv.Usage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("remove", ulvoEnv.Usage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ulvo.Subcommands, s => s.FullPath == "env audit");
        Assert.Contains(ulvo.Subcommands, s => s.FullPath == "env reclaim-plan");

        CommandSubcommandSpec ulvoCache = Assert.Single(ulvo.Subcommands, s => s.FullPath == "cache");
        Assert.DoesNotContain("prune", ulvoCache.Usage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ulvo.Subcommands, s => s.FullPath == "cache clear");
        Assert.Contains(ulvo.Subcommands, s => s.FullPath == "cache history");
    }

    private sealed class StubProbeRunner : IProcessRunner
    {
        private readonly Func<string, IReadOnlyList<string>, SubprocessResult> _fn;
        public StubProbeRunner(Func<string, IReadOnlyList<string>, SubprocessResult> fn) => _fn = fn;
        public Task<SubprocessResult> RunAsync(string executable, IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout, CancellationToken cancellationToken = default)
            => Task.FromResult(_fn(executable, arguments));
    }

    [Fact]
    public async Task F01_ProviderDiscovery_DoesNotOverstateSubcommandSyntaxProvenance()
    {
        var fakeRunner = new StubProbeRunner((exe, args) =>
            new SubprocessResult(0, "ulvo 1.6.3\n", "", 12, false, false, false, TerminationConfirmed: true));
        var discovery = new ProviderKnowledgeDiscoveryService(fakeRunner);
        IReadOnlyDictionary<string, CommandToolSpec> overlay = await discovery.BuildRuntimeCatalogOverlayAsync(
            ["ulvo"], forceRefresh: true, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(overlay.TryGetValue("ulvo", out CommandToolSpec? ulvoSpec));
        // Even when --version succeeds (or if unavailable in test), syntax provenance stays StaticCatalog (never promoted to VerifiedCliProbe).
        Assert.Equal(CommandKnowledgeProvenance.StaticCatalog, ulvoSpec!.Provenance);
    }

    [Fact]
    public void F05_RuntimeAwareAdvice_DistinguishesResolvedInferredUnavailableAndNeverConflatesPathPython()
    {
        var comp = new StructuredCompletionService();
        var shared = new SharedIntelligenceService(comp);

        var ulvoResolved = new SessionRuntimeBinding("ulvo", "python", "ULVO bound Python 3.12", RuntimeResolutionState.Resolved, IsUlvoBound: true, RecommendedExecPrefix: "ulvo run . --");
        FileIntelligenceAdvice boundAdvice = shared.InspectFileAdvice(@"E:\ProjA\train.py", shell: CompletionShellKind.PowerShell7, runtimeBinding: ulvoResolved);
        Assert.Equal(RuntimeResolutionState.Resolved, boundAdvice.RuntimeState);
        Assert.Equal("ulvo:python", boundAdvice.RuntimeHint);
        Assert.StartsWith("ulvo run . -- python ", boundAdvice.SuggestedRunCommand, StringComparison.Ordinal);

        var unavailable = new SessionRuntimeBinding("ulvo", "python", "Unavailable", RuntimeResolutionState.Unavailable, IsUlvoBound: false, RecommendedExecPrefix: null);
        FileIntelligenceAdvice unavailAdvice = shared.InspectFileAdvice(@"E:\ProjA\train.py", runtimeBinding: unavailable);
        Assert.Equal(RuntimeResolutionState.Unavailable, unavailAdvice.RuntimeState);
        Assert.Equal("ulvo inspect . --json", unavailAdvice.SuggestedRunCommand);
        Assert.Equal(CommandRiskLevel.ReadOnly, unavailAdvice.Risk);

        FileIntelligenceAdvice inferredAdvice = shared.InspectFileAdvice(@"E:\ProjA\train.py");
        Assert.Equal(RuntimeResolutionState.Inferred, inferredAdvice.RuntimeState);
        Assert.Equal("python (unverified)", inferredAdvice.RuntimeHint);
        Assert.Contains("no verified ULVO binding", inferredAdvice.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void F06_QuotingHardening_CurlyApostrophesMetacharsControlCharsAndCmdSemantics()
    {
        // PowerShell treats Unicode curly apostrophe (U+2019) as a string delimiter — must double-escape inside single quotes!
        string curly = "Anmol\u2019s Script & Notes.ps1";
        string psQuoted = StructuredCompletionService.QuoteArgumentForShell(curly, CompletionShellKind.PowerShell7);
        Assert.StartsWith("'", psQuoted);
        Assert.EndsWith("'", psQuoted);
        Assert.Contains("\u2019\u2019", psQuoted);

        // Control characters stripped so newline injection is impossible
        string injected = "safe.txt\r\nwhoami";
        string safePs = StructuredCompletionService.QuoteArgumentForShell(injected, CompletionShellKind.PowerShell7);
        Assert.DoesNotContain("\r", safePs);
        Assert.DoesNotContain("\n", safePs);

        // CMD double-quoting with embedded quote and trailing backslash
        string cmdArg = @"C:\My Folder\";
        string cmdQuoted = StructuredCompletionService.QuoteArgumentForShell(cmdArg, CompletionShellKind.Cmd);
        Assert.StartsWith("\"", cmdQuoted);
        Assert.EndsWith("\\\\\"", cmdQuoted);
    }

    [Fact]
    public void F04_F06_UncPathRejection_And_PairedPositiveNegativeControls()
    {
        Assert.True(WorkspaceFactsCache.IsNetworkOrUncPath(@"\\fileserver\share\repo"));
        Assert.True(WorkspaceFactsCache.IsNetworkOrUncPath("//fileserver/share"));
        Assert.True(StructuredCompletionService.IsExcludedSensitivePath(@"\\fileserver\share\file.txt"));

        string tempRoot = Path.Combine(Path.GetTempPath(), "workctl_r7_2_posneg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // Paired positive + negative fixture (F-02): valid file MUST appear while secret file MUST be excluded!
            File.WriteAllText(Path.Combine(tempRoot, "README.md"), "# ok");
            File.WriteAllText(Path.Combine(tempRoot, ".env"), "SECRET=123");
            File.WriteAllText(Path.Combine(tempRoot, "id_rsa"), "PRIVATE KEY");

            var svc = new StructuredCompletionService();
            StructuredCompletionResult res = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "ls ",
                CursorPosition: 3,
                TerminalCwd: tempRoot));

            // Positive control assertion: valid candidate is actually present
            Assert.Contains(res.Candidates, c => c.Label.Equals("README.md", StringComparison.OrdinalIgnoreCase));
            // Negative control assertions: sensitive files are strictly absent
            Assert.DoesNotContain(res.Candidates, c => c.Label.Contains(".env", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(res.Candidates, c => c.Label.Contains("id_rsa", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public void Section11_GitBranchesLinkedWorktree_NpmScripts_And_UtavoVsWsctlIsolation()
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_r7_2_ctx_" + Guid.NewGuid().ToString("N"));
        string mainGit = Path.Combine(root, "main_git");
        string worktreeDir = Path.Combine(root, "linked_wt");
        string wtMetaDir = Path.Combine(mainGit, "worktrees", "linked_wt");
        Directory.CreateDirectory(Path.Combine(mainGit, "refs", "heads"));
        Directory.CreateDirectory(wtMetaDir);
        Directory.CreateDirectory(worktreeDir);

        try
        {
            // Simulate a real linked Git worktree (.git file -> gitdir -> commondir -> refs/heads)
            File.WriteAllText(Path.Combine(mainGit, "refs", "heads", "main"), "0000000000000000000000000000000000000000\n");
            File.WriteAllText(Path.Combine(mainGit, "refs", "heads", "feat-r7-2"), "0000000000000000000000000000000000000000\n");
            File.WriteAllText(Path.Combine(wtMetaDir, "HEAD"), "ref: refs/heads/feat-r7-2\n");
            File.WriteAllText(Path.Combine(wtMetaDir, "commondir"), "../..\n");
            File.WriteAllText(Path.Combine(worktreeDir, ".git"), $"gitdir: {wtMetaDir}\n");
            File.WriteAllText(Path.Combine(worktreeDir, "package.json"), "{\"name\":\"demo\",\"scripts\":{\"build\":\"tsc\",\"lint\":\"eslint .\"}}");

            SessionWorkspaceFacts facts = WorkspaceFactsCache.ScanDirectoryBounded(worktreeDir, TestContext.Current.CancellationToken);
            Assert.True(facts.HasGitRepo);
            Assert.True(facts.IsLinkedWorktree);
            Assert.Equal("feat-r7-2", facts.CurrentGitBranch);
            Assert.Contains("main", facts.GitBranches);
            Assert.Contains("feat-r7-2", facts.GitBranches);
            Assert.Contains("build", facts.DeclaredActions);
            Assert.Contains("lint", facts.DeclaredActions);

            var svc = new StructuredCompletionService();

            // Git branch completion on linked worktree (zero subprocess spawn!)
            StructuredCompletionResult gitRes = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "git switch ",
                CursorPosition: 11,
                TerminalCwd: worktreeDir,
                WorkspaceFacts: facts));
            Assert.Contains(gitRes.Candidates, c => c.InsertText == "main");
            Assert.Contains(gitRes.Candidates, c => c.InsertText == "feat-r7-2");

            // npm run declared script completion
            StructuredCompletionResult npmRes = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "npm run ",
                CursorPosition: 8,
                TerminalCwd: worktreeDir,
                WorkspaceFacts: facts));
            Assert.Contains(npmRes.Candidates, c => c.InsertText == "build");
            Assert.Contains(npmRes.Candidates, c => c.InsertText == "lint");

            // Strict UTAVO vs WSCTL ID separation: WSCTL project IDs MUST NOT be substituted for UTAVO project IDs!
            var wsctlProjects = new List<ProjectSummary>
            {
                new("wsctl-only-id", "WSCTL Only", "active", "active/wsctl-only", worktreeDir, "active", true, "healthy", "ok", true, [])
            };
            StructuredCompletionResult utavoNoIdRes = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "utavo verify plan ",
                CursorPosition: 18,
                TerminalCwd: worktreeDir,
                ActiveProjectId: "wsctl-only-id",
                KnownProjects: wsctlProjects,
                VerificationProjectId: null,
                KnownUtavoProjectIds: []));
            Assert.DoesNotContain(utavoNoIdRes.Candidates, c => c.InsertText.Contains("wsctl-only-id", StringComparison.OrdinalIgnoreCase));

            StructuredCompletionResult utavoWithIdRes = svc.Complete(new StructuredCompletionRequest(
                CommandBuffer: "utavo verify plan ",
                CursorPosition: 18,
                TerminalCwd: worktreeDir,
                ActiveProjectId: "wsctl-only-id",
                KnownProjects: wsctlProjects,
                VerificationProjectId: "utavo-real-01",
                KnownUtavoProjectIds: ["utavo-real-01", "utavo-real-02"]));
            Assert.Contains(utavoWithIdRes.Candidates, c => c.InsertText == "utavo-real-01");
            Assert.DoesNotContain(utavoWithIdRes.Candidates, c => c.InsertText.Contains("wsctl-only-id", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task WarmIpc_AuthorizationIsolationStaleShutdownAndLatency_VerifiedOverRealNamedPipe()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_r7_2_ipc_" + Guid.NewGuid().ToString("N"));
        string repoA = Path.Combine(tempDir, "repoA");
        string repoB = Path.Combine(tempDir, "repoB");
        Directory.CreateDirectory(Path.Combine(repoA, ".git", "refs", "heads"));
        Directory.CreateDirectory(Path.Combine(repoB, ".git", "refs", "heads"));
        File.WriteAllText(Path.Combine(repoA, ".git", "HEAD"), "ref: refs/heads/branch-alpha\n");
        File.WriteAllText(Path.Combine(repoA, ".git", "refs", "heads", "branch-alpha"), "0000\n");
        File.WriteAllText(Path.Combine(repoB, ".git", "HEAD"), "ref: refs/heads/branch-beta\n");
        File.WriteAllText(Path.Combine(repoB, ".git", "refs", "heads", "branch-beta"), "0000\n");

        try
        {
            var learningStore = new LocalLearningStore(Path.Combine(tempDir, "learning.json"), enabled: false);
            var registry = new SessionIntelligenceRegistry();
            var completion = new StructuredCompletionService(learningStore, () => learningStore.Enabled, registry.FactsCache);
            var settings = new IntelligenceSettings
            {
                EnableCommandKnowledge = true,
                EnableWorkspaceContextIntelligence = true,
                EnableContextualRanking = true,
                EnableSuggestionFeedbackCapture = false
            };

            (string tokenA, _) = registry.RegisterSession("win-1", "ws-1", "pane-a", "sess-a", CompletionShellKind.PowerShell7, repoA, knownUtavoProjectIds: ["utavo-alpha"]);
            (string tokenB, _) = registry.RegisterSession("win-2", "ws-2", "pane-b", "sess-b", CompletionShellKind.PowerShell7, repoB, knownUtavoProjectIds: ["utavo-beta"]);

            var handler = new IntelligenceIpcHandler("wc-test-r72", registry, completion, learningStore: learningStore, getSettings: () => settings);
            var instRegistry = new WorkCtlInstanceRegistry(Path.Combine(tempDir, "ipc"));
            using var server = new WorkCtlIpcServer(handler, instRegistry, tempDir);
            server.Start();

            // 1. Unauthorized token strictly rejected (never falls back to active pane)
            IpcResponseEnvelope badAuth = await SendPipeRequestAsync(server.PipeName, new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-unauth", Command: "intelligence.complete",
                TargetSessionId: "sess-a",
                Arguments: new() { ["sessionToken"] = "wrong-token", ["buffer"] = "git switch ", ["cursor"] = "11" }));
            Assert.False(badAuth.Ok);
            Assert.Equal(IpcErrorCodes.UnauthorizedSession, badAuth.ErrorCode);

            // 2. Multi-session isolation: sess-a gets branch-alpha (never branch-beta); sess-b gets branch-beta (never branch-alpha)
            IpcResponseEnvelope resA = await SendPipeRequestAsync(server.PipeName, new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-a", Command: "intelligence.complete",
                TargetSessionId: "sess-a",
                Arguments: new() { ["sessionToken"] = tokenA, ["buffer"] = "git switch ", ["cursor"] = "11" }));
            Assert.True(resA.Ok);
            string jsonA = JsonSerializer.Serialize(resA.Data, IpcProtocol.JsonOptions);
            Assert.Contains("branch-alpha", jsonA);
            Assert.DoesNotContain("branch-beta", jsonA);

            IpcResponseEnvelope resB = await SendPipeRequestAsync(server.PipeName, new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-b", Command: "intelligence.complete",
                TargetSessionId: "sess-b",
                Arguments: new() { ["sessionToken"] = tokenB, ["buffer"] = "git switch ", ["cursor"] = "11" }));
            Assert.True(resB.Ok);
            string jsonB = JsonSerializer.Serialize(resB.Data, IpcProtocol.JsonOptions);
            Assert.Contains("branch-beta", jsonB);
            Assert.DoesNotContain("branch-alpha", jsonB);

            // 3. Stale context generation rejection
            IpcResponseEnvelope staleRes = await SendPipeRequestAsync(server.PipeName, new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-stale", Command: "intelligence.complete",
                TargetSessionId: "sess-a",
                Arguments: new() { ["sessionToken"] = tokenA, ["buffer"] = "ulvo ", ["cursor"] = "5", ["expectedContextGeneration"] = "999" }));
            Assert.False(staleRes.Ok);
            Assert.Equal(IpcErrorCodes.StaleContext, staleRes.ErrorCode);

            // 4. Oversized buffer rejection
            IpcResponseEnvelope bigRes = await SendPipeRequestAsync(server.PipeName, new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-big", Command: "intelligence.complete",
                TargetSessionId: "sess-a",
                Arguments: new() { ["sessionToken"] = tokenA, ["buffer"] = new string('a', 3000), ["cursor"] = "10" }));
            Assert.False(bigRes.Ok);
            Assert.Equal(IpcErrorCodes.PayloadTooLarge, bigRes.ErrorCode);

            // 5. Feedback disabled by default -> records NOTHING
            IpcResponseEnvelope fbOff = await SendPipeRequestAsync(server.PipeName, new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-fb-off", Command: "intelligence.feedback",
                TargetSessionId: "sess-a",
                Arguments: new() { ["sessionToken"] = tokenA, ["eventKind"] = "Accepted", ["commandStem"] = "ulvo inspect secret.env" }));
            Assert.True(fbOff.Ok);
            Assert.Empty(learningStore.InspectEvents());

            // 6. Opt-in feedback enabled -> stores ONLY normalized stem (no raw arguments/paths/secrets)
            settings.EnableSuggestionFeedbackCapture = true;
            learningStore.Enabled = true;
            IpcResponseEnvelope fbOn = await SendPipeRequestAsync(server.PipeName, new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-fb-on", Command: "intelligence.feedback",
                TargetSessionId: "sess-a",
                Arguments: new() { ["sessionToken"] = tokenA, ["eventKind"] = "Executed", ["commandStem"] = "ulvo inspect C:\\Users\\hp\\.env --token=abc" }));
            Assert.True(fbOn.Ok);
            IReadOnlyList<LocalUsageEvent> evs = learningStore.InspectEvents();
            LocalUsageEvent ev = Assert.Single(evs);
            Assert.Equal("ulvo inspect", ev.CommandStem);
            Assert.Equal("Executed", ev.EventKind);
            Assert.DoesNotContain(".env", ev.CommandStem, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("token", ev.CommandStem, StringComparison.OrdinalIgnoreCase);

            // 7. Warm Named Pipe round-trip latency measurement (20 warm requests)
            var warmSamplesMs = new List<double>(20);
            for (int i = 0; i < 20; i++)
            {
                var sw = Stopwatch.StartNew();
                IpcResponseEnvelope w = await SendPipeRequestAsync(server.PipeName, new IpcRequestEnvelope(
                    ProtocolVersion: 1, RequestId: $"req-warm-{i}", Command: "intelligence.complete",
                    TargetSessionId: "sess-a",
                    Arguments: new() { ["sessionToken"] = tokenA, ["buffer"] = "utavo verify pl", ["cursor"] = "15" }));
                sw.Stop();
                Assert.True(w.Ok);
                warmSamplesMs.Add(sw.Elapsed.TotalMilliseconds);
            }
            warmSamplesMs.Sort();
            double p50 = warmSamplesMs[warmSamplesMs.Count / 2];
            Assert.True(p50 < 500.0, $"Warm IPC median latency unexpectedly high even under parallel test load: {p50:F2} ms");

            // 8. Closed session strictly rejected after UnregisterSession
            registry.UnregisterSession("sess-a");
            IpcResponseEnvelope closedRes = await SendPipeRequestAsync(server.PipeName, new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-closed", Command: "intelligence.complete",
                TargetSessionId: "sess-a",
                Arguments: new() { ["sessionToken"] = tokenA, ["buffer"] = "ulvo ", ["cursor"] = "5" }));
            Assert.False(closedRes.Ok);
            Assert.Equal(IpcErrorCodes.UnauthorizedSession, closedRes.ErrorCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Section16_WinPs51Compatibility_DisablesPredictorCleanlyAndPreservesCompleter()
    {
        var enabledAll = new IntelligenceSettings
        {
            EnableCommandKnowledge = true,
            EnableWorkspaceContextIntelligence = true,
            EnableNativePowerShellCompletion = true,
            EnableNativePowerShellPredictor = true
        };

        // PowerShell 7 gets both completer and dynamic predictor
        string? pwsh7Script = PowerShellIntegrationScripts.BuildCombinedSessionIntelligenceScript(enabledAll, @"C:\dummy\workctl-next.exe", isPowerShell7: true);
        Assert.NotNull(pwsh7Script);
        Assert.Contains("Register-ArgumentCompleter", pwsh7Script);
        Assert.Contains("ICommandPredictor", pwsh7Script);
        Assert.Contains("HistoryAndPlugin", pwsh7Script);

        // WinPS 5.1 gets completer ONLY, zero ICommandPredictor, zero ArgumentList
        string? winPs51Script = PowerShellIntegrationScripts.BuildCombinedSessionIntelligenceScript(enabledAll, @"C:\dummy\workctl-next.exe", isPowerShell7: false);
        Assert.NotNull(winPs51Script);
        Assert.Contains("Register-ArgumentCompleter", winPs51Script);
        Assert.DoesNotContain("ICommandPredictor", winPs51Script);
        Assert.DoesNotContain("ArgumentList.Add", winPs51Script);

        // Default settings produce null script (Plain Terminal default!)
        string? defaultScript = PowerShellIntegrationScripts.BuildCombinedSessionIntelligenceScript(new IntelligenceSettings(), @"C:\dummy\workctl-next.exe", isPowerShell7: true);
        Assert.Null(defaultScript);
    }

    [Fact]
    public async Task Remediation_Major01_DynamicCwdTransition_TwoProjectsUnregisteredAndEdgePaths()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_r72_m01_{Guid.NewGuid():N}");
        string alphaDir = Path.Combine(tempRoot, "Project Alpha");
        string betaDir = Path.Combine(tempRoot, "Project Beta Café");
        string unregDir = Path.Combine(tempRoot, "Unregistered Scratch");
        string worktreeDir = Path.Combine(tempRoot, "Worktree Child");
        string worktreeGitStore = Path.Combine(tempRoot, "git_store", "worktrees", "wt1");
        string deletedDir = Path.Combine(tempRoot, "DeletedSoon");

        try
        {
            Directory.CreateDirectory(Path.Combine(alphaDir, ".ulvo"));
            File.WriteAllText(Path.Combine(alphaDir, ".ulvo", "manifest.toml"), "[project]\nname = \"alpha\"\n");
            File.WriteAllText(Path.Combine(alphaDir, "package.json"), "{\"scripts\":{\"alpha-build\":\"echo alpha\"}}");
            Directory.CreateDirectory(Path.Combine(alphaDir, ".git", "refs", "heads"));
            File.WriteAllText(Path.Combine(alphaDir, ".git", "HEAD"), "ref: refs/heads/feat/alpha\n");
            File.WriteAllText(Path.Combine(alphaDir, ".git", "refs", "heads", "feat-alpha-marker"), "0000000000000000000000000000000000000000\n");

            Directory.CreateDirectory(betaDir);
            File.WriteAllText(Path.Combine(betaDir, "package.json"), "{\"scripts\":{\"beta-test\":\"echo beta\"}}");
            Directory.CreateDirectory(Path.Combine(betaDir, ".git", "refs", "heads"));
            File.WriteAllText(Path.Combine(betaDir, ".git", "HEAD"), "ref: refs/heads/feat/beta\n");

            Directory.CreateDirectory(unregDir);

            // Linked worktree (.git file pointing to worktreeGitStore)
            Directory.CreateDirectory(worktreeDir);
            Directory.CreateDirectory(worktreeGitStore);
            File.WriteAllText(Path.Combine(worktreeDir, ".git"), $"gitdir: {worktreeGitStore}\n");
            File.WriteAllText(Path.Combine(worktreeGitStore, "HEAD"), "ref: refs/heads/wt/branch\n");

            Directory.CreateDirectory(deletedDir);
            Directory.Delete(deletedDir);

            var knownProjects = new List<ProjectSummary>
            {
                new(Id: "alpha", Name: "Project Alpha", RelativePath: "Project Alpha", FullPath: alphaDir, Category: "Active", Status: "Active", Accessible: true, Environment: "node", Gpu: "none", Git: true, Actions: []),
                new(Id: "beta", Name: "Project Beta Café", RelativePath: "Project Beta Café", FullPath: betaDir, Category: "Active", Status: "Active", Accessible: true, Environment: "node", Gpu: "none", Git: true, Actions: [])
            };
            var knownUtavo = new List<string> { "alpha", "beta" };

            var registry = new SessionIntelligenceRegistry();
            (string token, SessionIntelligenceContextSnapshot snap1) = registry.RegisterSession(
                windowId: "win-1",
                workspaceId: "ws-1",
                paneId: "pane-1",
                sessionId: "sess-dyn",
                shellKind: CompletionShellKind.PowerShell7,
                terminalCwd: alphaDir,
                knownProjects: knownProjects,
                knownUtavoProjectIds: knownUtavo);

            Assert.Equal(1, snap1.ContextGeneration);
            Assert.Equal("alpha", snap1.OwningProjectId);
            Assert.True(snap1.WorkspaceFacts.HasUlvoManifest);
            Assert.Contains("alpha-build", snap1.WorkspaceFacts.DeclaredActions);

            var vtBuffer = new WorkCtlNext.TerminalEngine.VtTerminalBuffer(80, 24, 500);
            var cwdEvents = new List<string>();
            vtBuffer.WorkingDirectoryChanged += newCwd =>
            {
                cwdEvents.Add(newCwd);
                registry.UpdateSessionContext("sess-dyn", newCwd: newCwd);
            };

            var completion = new StructuredCompletionService(workspaceFactsCache: registry.FactsCache);
            var settings = new IntelligenceSettings
            {
                EnableCommandKnowledge = true,
                EnableWorkspaceContextIntelligence = true,
                EnableContextualRanking = true,
                EnableNativePowerShellCompletion = true,
                EnableNativePowerShellPredictor = true
            };
            var handler = new IntelligenceIpcHandler("inst-m01", registry, completion, getSettings: () => settings);

            // Step 1: Completion in Alpha yields Alpha script & branch
            IpcResponseEnvelope resAlpha = await handler.HandleAsync(new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "r-alpha", Command: "intelligence.complete", TargetSessionId: "sess-dyn",
                Arguments: new() { ["sessionToken"] = token, ["buffer"] = "npm run ", ["cursor"] = "8", ["shell"] = "pwsh7" }),
                CancellationToken.None);
            Assert.True(resAlpha.Ok);
            string alphaJson = System.Text.Json.JsonSerializer.Serialize(resAlpha.Data);
            Assert.Contains("alpha-build", alphaJson);
            Assert.DoesNotContain("beta-test", alphaJson);

            // Step 2: OSC 9;9 fires CWD transition from Alpha -> Beta (with spaces + Unicode)
            vtBuffer.Feed($"\u001b]9;9;{betaDir}\u0007");
            Assert.Single(cwdEvents);
            Assert.Equal(betaDir, cwdEvents[0]);
            Assert.True(registry.TryGetSnapshot("sess-dyn", out SessionIntelligenceContextSnapshot? snap2));
            Assert.NotNull(snap2);
            Assert.Equal(2, snap2!.ContextGeneration);
            Assert.Equal("beta", snap2.OwningProjectId);
            Assert.False(snap2.WorkspaceFacts.HasUlvoManifest);
            Assert.Contains("beta-test", snap2.WorkspaceFacts.DeclaredActions);
            Assert.DoesNotContain("alpha-build", snap2.WorkspaceFacts.DeclaredActions);

            // Step 3: Stale contextGeneration (1) rejected after transition to generation 2
            IpcResponseEnvelope staleRes = await handler.HandleAsync(new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "r-stale", Command: "intelligence.complete", TargetSessionId: "sess-dyn",
                Arguments: new() { ["sessionToken"] = token, ["buffer"] = "npm run ", ["cursor"] = "8", ["expectedContextGeneration"] = "1" }),
                CancellationToken.None);
            Assert.False(staleRes.Ok);
            Assert.Equal(IpcErrorCodes.StaleContext, staleRes.ErrorCode);

            // Step 4: Completion in Beta yields Beta script & does NOT leak Alpha
            IpcResponseEnvelope resBeta = await handler.HandleAsync(new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "r-beta", Command: "intelligence.complete", TargetSessionId: "sess-dyn",
                Arguments: new() { ["sessionToken"] = token, ["buffer"] = "npm run ", ["cursor"] = "8", ["shell"] = "pwsh7" }),
                CancellationToken.None);
            Assert.True(resBeta.Ok);
            string betaJson = System.Text.Json.JsonSerializer.Serialize(resBeta.Data);
            Assert.Contains("beta-test", betaJson);
            Assert.DoesNotContain("alpha-build", betaJson);

            // Step 5: Client cwd hint to unregistered directory clears owning project (no Alpha/Beta leak)
            IpcResponseEnvelope resUnreg = await handler.HandleAsync(new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "r-unreg", Command: "intelligence.complete", TargetSessionId: "sess-dyn",
                Arguments: new() { ["sessionToken"] = token, ["buffer"] = "npm run ", ["cursor"] = "8", ["cwd"] = unregDir }),
                CancellationToken.None);
            Assert.True(resUnreg.Ok);
            string unregJson = System.Text.Json.JsonSerializer.Serialize(resUnreg.Data);
            Assert.DoesNotContain("alpha-build", unregJson);
            Assert.DoesNotContain("beta-test", unregJson);

            // Step 6: Linked Git worktree CWD hint triggers non-blocking background scan (R8.1F) and resolves wt/branch once warm
            IpcResponseEnvelope resWtWarmTrigger = await handler.HandleAsync(new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "r-wt-0", Command: "intelligence.complete", TargetSessionId: "sess-dyn",
                Arguments: new() { ["sessionToken"] = token, ["buffer"] = "git checkout ", ["cursor"] = "13", ["cwd"] = worktreeDir }),
                CancellationToken.None);
            Assert.True(resWtWarmTrigger.Ok);

            DateTime wtDeadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < wtDeadline && registry.FactsCache.TryGetCached(worktreeDir) is null)
                await Task.Delay(15, TestContext.Current.CancellationToken);

            IpcResponseEnvelope resWt = await handler.HandleAsync(new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "r-wt", Command: "intelligence.complete", TargetSessionId: "sess-dyn",
                Arguments: new() { ["sessionToken"] = token, ["buffer"] = "git checkout ", ["cursor"] = "13", ["cwd"] = worktreeDir }),
                CancellationToken.None);
            Assert.True(resWt.Ok);
            string wtJson = System.Text.Json.JsonSerializer.Serialize(resWt.Data);
            Assert.Contains("wt/branch", wtJson);

            // Step 7: UNC and deleted directory hints never throw or leak
            IpcResponseEnvelope resUnc = await handler.HandleAsync(new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "r-unc", Command: "intelligence.complete", TargetSessionId: "sess-dyn",
                Arguments: new() { ["sessionToken"] = token, ["buffer"] = "workctl ", ["cursor"] = "8", ["cwd"] = @"\\evil-host\share\proj" }),
                CancellationToken.None);
            Assert.True(resUnc.Ok);

            IpcResponseEnvelope resDel = await handler.HandleAsync(new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "r-del", Command: "intelligence.complete", TargetSessionId: "sess-dyn",
                Arguments: new() { ["sessionToken"] = token, ["buffer"] = "npm run ", ["cursor"] = "8", ["cwd"] = deletedDir }),
                CancellationToken.None);
            Assert.True(resDel.Ok);

            // Step 8: Precompiled predictor wires WORKCTL_SESSION_CWD into warm IPC requests
            string predictorScript = PowerShellIntegrationScripts.BuildSessionCommandPredictorPrototypeScript();
            Assert.Contains("Add-Type -Path $workctlPredictorDll", predictorScript);
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            string predictorSourcePath = Path.Combine(repoRoot, "src", "WorkCtl.Predictor", "WorkCtlNativePredictor.cs");
            if (File.Exists(predictorSourcePath))
            {
                string predictorSrc = File.ReadAllText(predictorSourcePath);
                Assert.Contains("WORKCTL_SESSION_CWD", predictorSrc);
                Assert.Contains("\"cwd\"", predictorSrc);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public async Task Remediation_Major02_SessionRevocationMatrix_PaneWorkspaceWindowAndShutdown()
    {
        var registry = new SessionIntelligenceRegistry();
        (string tokW1A, _) = registry.RegisterSession("win-1", "ws-1", "p-1", "s-w1-ws1-a", CompletionShellKind.PowerShell7, Path.GetTempPath());
        (string tokW1B, _) = registry.RegisterSession("win-1", "ws-1", "p-2", "s-w1-ws1-b", CompletionShellKind.PowerShell7, Path.GetTempPath());
        (string tokW1Ws2, _) = registry.RegisterSession("win-1", "ws-2", "p-3", "s-w1-ws2", CompletionShellKind.PowerShell7, Path.GetTempPath());
        (string tokW2, _) = registry.RegisterSession("win-2", "ws-3", "p-4", "s-w2-ws3", CompletionShellKind.PowerShell7, Path.GetTempPath());

        var completion = new StructuredCompletionService(workspaceFactsCache: registry.FactsCache);
        var settings = new IntelligenceSettings { EnableCommandKnowledge = true, EnableNativePowerShellCompletion = true };
        var handler = new IntelligenceIpcHandler("inst-m02", registry, completion, getSettings: () => settings);

        async Task<IpcResponseEnvelope> CompleteAsync(string sid, string? tok) =>
            await handler.HandleAsync(new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: $"req-{sid}", Command: "intelligence.complete", TargetSessionId: sid,
                Arguments: tok is null
                    ? new() { ["buffer"] = "workctl ", ["cursor"] = "8" }
                    : new() { ["sessionToken"] = tok, ["buffer"] = "workctl ", ["cursor"] = "8" }),
                CancellationToken.None);

        // 1. Live session succeeds
        Assert.True((await CompleteAsync("s-w1-ws1-a", tokW1A)).Ok);

        // 2. Wrong token rejected
        IpcResponseEnvelope wrongTok = await CompleteAsync("s-w1-ws1-a", "wrong-token");
        Assert.False(wrongTok.Ok);
        Assert.Equal(IpcErrorCodes.UnauthorizedSession, wrongTok.ErrorCode);

        // 3. Missing token rejected
        IpcResponseEnvelope missingTok = await CompleteAsync("s-w1-ws1-a", null);
        Assert.False(missingTok.Ok);
        Assert.Equal(IpcErrorCodes.UnauthorizedSession, missingTok.ErrorCode);

        // 4. Unknown session rejected
        IpcResponseEnvelope unknownSess = await CompleteAsync("s-nonexistent", tokW1A);
        Assert.False(unknownSess.Ok);
        Assert.Equal(IpcErrorCodes.UnauthorizedSession, unknownSess.ErrorCode);

        // 5. Pane close revokes only that session
        registry.UnregisterSession("s-w1-ws1-a");
        IpcResponseEnvelope afterPaneClose = await CompleteAsync("s-w1-ws1-a", tokW1A);
        Assert.False(afterPaneClose.Ok);
        Assert.Equal(IpcErrorCodes.UnauthorizedSession, afterPaneClose.ErrorCode);
        Assert.True((await CompleteAsync("s-w1-ws1-b", tokW1B)).Ok);

        // 6. Revoked session feedback also rejected
        IpcResponseEnvelope revokedFeedback = await handler.HandleAsync(new IpcRequestEnvelope(
            ProtocolVersion: 1, RequestId: "fb-revoked", Command: "intelligence.feedback", TargetSessionId: "s-w1-ws1-a",
            Arguments: new() { ["sessionToken"] = tokW1A, ["eventKind"] = "Accepted", ["commandStem"] = "workctl context" }),
            CancellationToken.None);
        Assert.False(revokedFeedback.Ok);
        Assert.Equal(IpcErrorCodes.UnauthorizedSession, revokedFeedback.ErrorCode);

        // 7. Workspace close revokes all remaining sessions in ws-1, preserves ws-2 and win-2
        registry.UnregisterWorkspace("ws-1");
        Assert.Equal(IpcErrorCodes.UnauthorizedSession, (await CompleteAsync("s-w1-ws1-b", tokW1B)).ErrorCode);
        Assert.True((await CompleteAsync("s-w1-ws2", tokW1Ws2)).Ok);
        Assert.True((await CompleteAsync("s-w2-ws3", tokW2)).Ok);

        // 8. Window close revokes all remaining sessions in win-1, preserves win-2
        registry.UnregisterWindow("win-1");
        Assert.Equal(IpcErrorCodes.UnauthorizedSession, (await CompleteAsync("s-w1-ws2", tokW1Ws2)).ErrorCode);
        Assert.True((await CompleteAsync("s-w2-ws3", tokW2)).Ok);

        // 9. App shutdown (UnregisterAll) revokes all remaining sessions
        registry.UnregisterAll();
        Assert.Equal(0, registry.ActiveSessionCount);
        Assert.Equal(IpcErrorCodes.UnauthorizedSession, (await CompleteAsync("s-w2-ws3", tokW2)).ErrorCode);
    }

    [Fact]
    public void Remediation_Minor01And02_BoundedStderrDrainAndNativeCompleterOwnership()
    {
        var settings = new IntelligenceSettings
        {
            EnableCommandKnowledge = true,
            EnableNativePowerShellCompletion = true,
            EnableNativePowerShellPredictor = false
        };
        string? completerScript = PowerShellIntegrationScripts.BuildCombinedSessionIntelligenceScript(settings, @"C:\dummy\workctl-next.exe", isPowerShell7: false);
        Assert.NotNull(completerScript);

        // R7.3A privacy & deadline contract: warm IPC ONLY (zero subprocess fallback) + async end-to-end deadline
        Assert.Contains("NamedPipeClientStream", completerScript);
        Assert.Contains("ConnectAsync", completerScript);
        Assert.Contains("ReadAsync", completerScript);
        Assert.DoesNotContain("ProcessStartInfo", completerScript);
        Assert.DoesNotContain("Invoke-WorkCtlBoundedFallback", completerScript);
        Assert.DoesNotContain("ReadToEndAsync", completerScript);

        // MINOR-02: Explicit native completer ownership boundary (git/npm/dotnet excluded from -Native registration)
        Assert.Contains("Intentional Native Completer Ownership Boundary", completerScript);
        Assert.Contains("@('workctl', 'wctl', 'workctl-next', 'ulvo', 'utavo', 'wsctl')", completerScript);
        Assert.DoesNotContain("Register-ArgumentCompleter -Native -CommandName 'git'", completerScript);
        Assert.DoesNotContain("Register-ArgumentCompleter -Native -CommandName 'npm'", completerScript);
        Assert.DoesNotContain("Register-ArgumentCompleter -Native -CommandName 'dotnet'", completerScript);
    }

    private static async Task<IpcResponseEnvelope> SendPipeRequestAsync(string pipeName, IpcRequestEnvelope request)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(2000);
        await IpcProtocol.WriteFrameAsync(client, request, IpcProtocol.MaxRequestBytes, CancellationToken.None);
        byte[] bytes = await IpcProtocol.ReadFrameBytesAsync(client, IpcProtocol.MaxResponseBytes, CancellationToken.None);
        return IpcProtocol.DeserializeChecked<IpcResponseEnvelope>(bytes);
    }
}
