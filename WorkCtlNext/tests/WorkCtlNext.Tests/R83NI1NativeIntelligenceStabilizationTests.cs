using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.ShellIntegration;
using WorkCtlNext.Workspace;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// WorkCtl R8.3 NI.1 Native Intelligence Stabilization, Verified Command Correction,
/// Real Watcher Delivery, and Service Prioritization Regression Suite.
/// </summary>
public sealed class R83NI1NativeIntelligenceStabilizationTests
{
    private static CommandOutcomeClassificationInput MakeFailureInput(
        string cmd,
        string? snippet = null,
        string sessionId = "sess-ni1",
        string workspaceId = "ws-ni1",
        long contextGen = 5,
        string? terminalCwd = @"C:\temp\alpha\sub",
        string? projectRoot = @"C:\temp\alpha",
        string? projectId = "proj-alpha",
        string? submissionId = "exec-abc123456789",
        SessionWorkspaceFacts? facts = null,
        SessionRuntimeBinding? runtime = null,
        string? providerCap = null,
        CompletionShellKind shellKind = CompletionShellKind.PowerShell7) =>
        new(
            SessionId: sessionId,
            WorkspaceId: workspaceId,
            ContextGeneration: contextGen,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: null,
            ObservedSuccess: false,
            NativeExitCode: 1,
            PowerShellSucceeded: false,
            NonTerminatingErrorCount: 0,
            WasInterrupted: false,
            TransientEvidenceSnippet: snippet ?? $"'{cmd}' failed",
            Provenance: OutcomeEvidenceProvenance.TerminalOsc133,
            ProjectId: projectId,
            ProjectRoot: projectRoot,
            WorkspaceFacts: facts,
            RuntimeBinding: runtime,
            ObservedCommandText: cmd,
            ShellKind: shellKind,
            SubmissionId: submissionId,
            TerminalCwd: terminalCwd,
            ProviderCapabilityId: providerCap);

    [Fact]
    public void NI01_TerminalCwdPreferredOverProjectRoot_AndFullIdentityBound()
    {
        var input = MakeFailureInput(
            "gti status",
            terminalCwd: @"C:\temp\alpha\nested\subdir",
            projectRoot: @"C:\temp\alpha",
            projectId: "proj-alpha",
            submissionId: "exec-sub-001",
            shellKind: CompletionShellKind.PowerShell7);

        CommandOutcomeAssessment assessment = CommandOutcomeIntelligence.Assess(input);
        CommandCorrectionCandidate cand = Assert.Single(assessment.Corrections!);
        Assert.Equal("git status", cand.SuggestedCommand);
        Assert.Equal(@"C:\temp\alpha\nested\subdir", cand.WorkingDirectory);
        Assert.Equal("exec-sub-001", cand.SubmissionId);
        Assert.Equal("proj-alpha", cand.ProjectId);
        Assert.Equal(CompletionShellKind.PowerShell7, cand.ShellKind);
        Assert.False(cand.AutoExecute);
    }

    [Fact]
    public void NI02_NI03_ValidateCorrectionContext_RejectsNullCwd_AndMismatchedIdentityDimensions()
    {
        var rt = new SessionRuntimeBinding("ulvo", "python", "python3.12", RuntimeResolutionState.Resolved, true, "ulvo exec --");
        var input = MakeFailureInput(
            "gti status",
            terminalCwd: @"C:\temp\alpha\sub",
            projectId: "proj-alpha",
            submissionId: "exec-sub-002",
            runtime: rt,
            providerCap: "ulvo");
        CommandCorrectionCandidate cand = Assert.Single(CommandOutcomeIntelligence.Assess(input).Corrections!);

        // Matching context succeeds
        Assert.True(CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-ni1", "ws-ni1", 5, @"C:\temp\alpha\sub",
            currentProjectId: "proj-alpha",
            currentRuntimeBindingId: CommandCorrectionEngine.FormatRuntimeBindingId(rt),
            currentShellKind: CompletionShellKind.PowerShell7,
            currentProviderCapabilityId: "ulvo",
            expectedSubmissionId: "exec-sub-002").IsValid);

        // NI-03: Null/empty currentWorkingDirectory MUST be blocked for InsertCommand
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-ni1", "ws-ni1", 5, null).IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-ni1", "ws-ni1", 5, "   ").IsValid);

        // NI-02: Mismatched submission, shell, project, runtime, or provider capability MUST be blocked
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-ni1", "ws-ni1", 5, @"C:\temp\alpha\sub", expectedSubmissionId: "exec-other").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-ni1", "ws-ni1", 5, @"C:\temp\alpha\sub", currentShellKind: CompletionShellKind.Cmd).IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-ni1", "ws-ni1", 5, @"C:\temp\alpha\sub", currentProjectId: "proj-beta").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-ni1", "ws-ni1", 5, @"C:\temp\alpha\sub", currentRuntimeBindingId: "rt-other").IsValid);
        Assert.False(CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-ni1", "ws-ni1", 5, @"C:\temp\alpha\sub", currentProviderCapabilityId: "none").IsValid);

        // NI-03: Incomplete SessionId/WorkspaceId degrades InsertCommand to ExplainOnly
        var incomplete = MakeFailureInput("gti status", sessionId: "", workspaceId: "");
        CommandCorrectionCandidate degraded = Assert.Single(CommandOutcomeIntelligence.Assess(incomplete).Corrections!);
        Assert.Equal("ExplainOnly", degraded.ActionKind);
    }

    [Fact]
    public void NI04_SpanPreservingRewrite_PreservesQuotingWhitespaceUnicodeAndTrailingArgs()
    {
        string raw = "gti   commit   -m  \"café  release  notes\"   --no-verify";
        CommandCorrectionCandidate cand = Assert.Single(CommandOutcomeIntelligence.Assess(MakeFailureInput(raw)).Corrections!);
        Assert.Equal("git   commit   -m  \"café  release  notes\"   --no-verify", cand.SuggestedCommand);

        string subRaw = "git  stauts   --short  \"dir with spaces/file.txt\"";
        CommandCorrectionCandidate subCand = Assert.Single(CommandOutcomeIntelligence.Assess(MakeFailureInput(subRaw)).Corrections!);
        Assert.Equal("git  status   --short  \"dir with spaces/file.txt\"", subCand.SuggestedCommand);
    }

    [Fact]
    public void NI05_HonestRiskClassification_NeverFalselyLabelsMutatingOrDestructiveAsReadOnly()
    {
        // Mutating git commit via executable typo -> Mutating (NOT ReadOnly)
        CommandCorrectionCandidate commitCand = Assert.Single(
            CommandOutcomeIntelligence.Assess(MakeFailureInput("gti commit -m \"msg\"")).Corrections!);
        Assert.Equal(CommandRiskLevel.Mutating, commitCand.Risk);

        // Read-only git status via executable typo -> ReadOnly
        CommandCorrectionCandidate statusCand = Assert.Single(
            CommandOutcomeIntelligence.Assess(MakeFailureInput("gti status")).Corrections!);
        Assert.Equal(CommandRiskLevel.ReadOnly, statusCand.Risk);

        // Destructive shutdown typo -> Destructive + RequiresConfirmation
        CommandCorrectionCandidate shutCand = Assert.Single(
            CommandOutcomeIntelligence.Assess(MakeFailureInput("shutdwon /s /t 60")).Corrections!);
        Assert.Equal(CommandRiskLevel.Destructive, shutCand.Risk);
        Assert.True(shutCand.RequiresConfirmation);

        // Mutating ipconfig -flushdns -> Mutating (NOT ReadOnly)
        CommandCorrectionCandidate ipCand = Assert.Single(
            CommandOutcomeIntelligence.Assess(MakeFailureInput("ipconfig -flushdns")).Corrections!);
        Assert.Equal("ipconfig /flushdns", ipCand.SuggestedCommand);
        Assert.Equal(CommandRiskLevel.Mutating, ipCand.Risk);
    }

    [Fact]
    public void NI06_NI07_ExplainOnlyPreserved_AndFixLastUsesConfiguredShortcutWithoutFuckAlias()
    {
        CommandCorrectionCandidate explain = Assert.Single(
            CommandOutcomeIntelligence.Assess(MakeFailureInput("shutdown /s /t")).Corrections!);
        Assert.Equal("ExplainOnly", explain.ActionKind);
        Assert.Null(explain.SuggestedCommand);
        Assert.False(explain.AutoExecute);

        string helper = PowerShellIntegrationScripts.BuildSessionFixLastHelperScript("Ctrl+Alt+P");
        Assert.Contains("Ctrl+Alt+P", helper);
        Assert.DoesNotContain("Ctrl+Shift+P", helper);
        Assert.DoesNotContain("function global:fuck", helper, StringComparison.OrdinalIgnoreCase);
        string executableLines = string.Join("\n", helper.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
        Assert.DoesNotContain("$PROFILE", executableLines, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NI08_NpmScriptMatching_IsCaseSensitive()
    {
        var factsSingle = SessionWorkspaceFacts.Empty with
        {
            RootDirectory = @"C:\temp\alpha",
            HasNodeProject = true,
            DeclaredActions = ["build", "test"],
            CapturedAtUtc = DateTimeOffset.UtcNow
        };

        // Case mismatch 'Build' vs declared 'build' MUST be caught as typo
        CommandCorrectionCandidate c = Assert.Single(
            CommandOutcomeIntelligence.Assess(MakeFailureInput("npm run Build", facts: factsSingle)).Corrections!);
        Assert.Equal("npm run build", c.SuggestedCommand);

        // Exact match 'build' MUST NOT produce a script typo correction
        Assert.Empty(CommandOutcomeIntelligence.Assess(MakeFailureInput("npm run build", facts: factsSingle)).Corrections!);

        // Ambiguous tie -> abstain
        var factsAmbig = factsSingle with { DeclaredActions = ["devA", "devB"] };
        Assert.Empty(CommandOutcomeIntelligence.Assess(MakeFailureInput("npm run devC", facts: factsAmbig)).Corrections!);
    }

    [Fact]
    public void Sec08_ShutdownTimeoutContractDocumentsImpliedForcedClosure()
    {
        CommandToolSpec? shutdown = CommandKnowledgeCatalog.FindTool("shutdown");
        Assert.NotNull(shutdown);
        CommandOptionSpec? tOpt = shutdown!.GlobalOptions.FirstOrDefault(o => o.Name == "/t");
        Assert.NotNull(tOpt);
        Assert.Contains("/f", tOpt!.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("implies", tOpt.Description, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(CommandRiskLevel.ReadOnly, tOpt.Risk);
    }

    [Fact]
    public void NI15_AssistantContextPacket_PrioritizesProjectOwnedServicesBeforeTake4Cap()
    {
        string projRoot = @"C:\temp\proj-owned";
        string otherRoot = @"C:\temp\proj-other";
        DateTimeOffset now = DateTimeOffset.UtcNow;

        ObservedDevelopmentService MakeSvc(string key, string name, string root, int port, DevServiceOwnershipConfidence conf) =>
            new(
                ServiceKey: key,
                DisplayName: name,
                SessionId: "sess-1",
                PaneId: "pane-1",
                WorkspaceId: "ws-1",
                ComponentId: key,
                ComponentRoot: root,
                ComponentRole: ComponentRoleKind.Backend,
                LifecycleState: DevServiceLifecycleState.Running,
                OwnershipConfidence: conf,
                OwningProcess: new ProcessIdentityKey(1000 + port, 123456, "node.exe", null, 1),
                ProcessTree: [],
                ObservedEndpoints: [new ObservedServiceEndpoint("127.0.0.1", port, "IPv4", "Loopback", 1000 + port, 123456, now, false, "http", HttpEvidenceKind.HttpResponseObserved)],
                DeclaredHints: [],
                LastExitCode: null,
                StartedAtUtc: now,
                LastObservedAtUtc: now,
                StoppedAtUtc: null,
                StatusSummary: "Running");

        // Put 5 unrelated services BEFORE our project-owned service in the list!
        var services = new List<ObservedDevelopmentService>
        {
            MakeSvc("o1", "OtherSvc1", otherRoot, 4001, DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint),
            MakeSvc("o2", "OtherSvc2", otherRoot, 4002, DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint),
            MakeSvc("o3", "OtherSvc3", otherRoot, 4003, DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint),
            MakeSvc("o4", "OtherSvc4", otherRoot, 4004, DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint),
            MakeSvc("o5", "OtherSvc5", otherRoot, 4005, DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint),
            MakeSvc("mine", "TargetOwnedApi", projRoot, 5179, DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint)
        };

        var snap = new SessionDevelopmentServiceSnapshot(
            SessionId: "sess-1",
            ContextGeneration: 1,
            ComponentRoot: projRoot,
            Services: services,
            DeclaredHints: [],
            ObservedAtUtc: now,
            HasAmbiguousOwnership: false,
            HasStaleEndpoints: false);

        var wsCtx = new WorkstationContextSnapshot(
            "PowerShell7", projRoot, null, null, null, false, "proj-owned", "OwnedProject",
            ["node"], ["package.json"], "Web", "PS7 #1");

        AssistantContextPacket packet = AssistantContextPacketBuilder.Build("what services are running", wsCtx, developmentServices: snap);
        string joined = string.Join("\n", packet.StructuredFacts);
        Assert.Contains("5179", joined);
        Assert.Contains("TargetOwnedApi", joined);
    }

    [Fact]
    public async Task NI09_RealWorkspaceWatcher_AutomaticallyInvalidatesFactsAndUpdatesCompletions_AlphaVsBeta()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wctl_ni1_watcher_{Guid.NewGuid():N}");
        string alphaDir = Path.Combine(tempRoot, "project-alpha");
        string betaDir = Path.Combine(tempRoot, "project-beta");
        Directory.CreateDirectory(alphaDir);
        Directory.CreateDirectory(betaDir);

        File.WriteAllText(Path.Combine(alphaDir, "package.json"), "{\"name\":\"alpha\",\"scripts\":{\"alpha-init\":\"echo a\"}}");
        File.WriteAllText(Path.Combine(betaDir, "package.json"), "{\"name\":\"beta\",\"scripts\":{\"beta-only\":\"echo b\"}}");

        var indexStore = new WorkspaceKnowledgeIndexStore(Path.Combine(tempRoot, "index.json"));
        var registry = new SessionIntelligenceRegistry();
        var completion = new StructuredCompletionService(workspaceFactsCache: registry.FactsCache);
        registry.RegisterSession("w1", "ws-a", "p1", "sess-alpha", CompletionShellKind.PowerShell7, alphaDir);
        registry.RegisterSession("w1", "ws-b", "p2", "sess-beta", CompletionShellKind.PowerShell7, betaDir);

        using var watcher = new WorkspaceWatcherService([tempRoot], indexStore, debounceMs: 60);
        var pathEventTcs = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.PathsChanged += paths =>
        {
            foreach (string p in paths)
            {
                registry.InvalidateManifestForPathChange(p);
            }
            if (paths.Any(p => p.Contains("project-alpha", StringComparison.OrdinalIgnoreCase)))
                pathEventTcs.TrySetResult(paths);
        };

        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            // Initial completion in Alpha sees alpha-init, NOT alpha-live-added, and NEVER beta-only
            StructuredCompletionResult before = completion.Complete(new StructuredCompletionRequest(
                "npm run ", 8, CompletionShellKind.PowerShell7, TerminalCwd: alphaDir,
                ActiveProjectRoot: alphaDir, WorkspaceFacts: registry.FactsCache.GetOrScan(alphaDir, ct)));
            Assert.Contains(before.Candidates, i => i.InsertText == "alpha-init");
            Assert.DoesNotContain(before.Candidates, i => i.InsertText == "alpha-live-added");
            Assert.DoesNotContain(before.Candidates, i => i.InsertText == "beta-only");

            watcher.StartWatching();
            await Task.Delay(120, ct);

            // Real file modification in Project Alpha — NO manual invalidation call!
            File.WriteAllText(Path.Combine(alphaDir, "package.json"), "{\"name\":\"alpha\",\"scripts\":{\"alpha-init\":\"echo a\",\"alpha-live-added\":\"echo live\"}}");

            Task completed = await Task.WhenAny(pathEventTcs.Task, Task.Delay(5000, ct));
            Assert.Same(pathEventTcs.Task, completed);

            // Fresh completion in Alpha automatically reflects alpha-live-added while Beta remains isolated
            StructuredCompletionResult afterAlpha = completion.Complete(new StructuredCompletionRequest(
                "npm run ", 8, CompletionShellKind.PowerShell7, TerminalCwd: alphaDir,
                ActiveProjectRoot: alphaDir, WorkspaceFacts: registry.FactsCache.GetOrScan(alphaDir, ct)));
            Assert.Contains(afterAlpha.Candidates, i => i.InsertText == "alpha-live-added");
            Assert.DoesNotContain(afterAlpha.Candidates, i => i.InsertText == "beta-only");

            StructuredCompletionResult afterBeta = completion.Complete(new StructuredCompletionRequest(
                "npm run ", 8, CompletionShellKind.PowerShell7, TerminalCwd: betaDir,
                ActiveProjectRoot: betaDir, WorkspaceFacts: registry.FactsCache.GetOrScan(betaDir, ct)));
            Assert.Contains(afterBeta.Candidates, i => i.InsertText == "beta-only");
            Assert.DoesNotContain(afterBeta.Candidates, i => i.InsertText == "alpha-live-added");
        }
        finally
        {
            watcher.StopWatching();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
