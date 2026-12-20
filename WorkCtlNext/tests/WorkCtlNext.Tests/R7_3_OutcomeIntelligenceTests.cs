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

public sealed class R7_3_OutcomeIntelligenceTests
{
    private static ProjectSummary MakeProject(string id, string name, string root)
        => new(
            Id: id,
            Name: name,
            RelativePath: name,
            FullPath: root,
            Category: "active",
            Status: "active",
            Accessible: true,
            Environment: "python",
            Gpu: "none",
            Git: true,
            Actions: []);

    [Fact]
    public void R7_3A_Scripts_EliminateSubprocessFallbackAndDuplicatedFallbackCatalog()
    {
        var settings = new IntelligenceSettings
        {
            EnableCommandKnowledge = true,
            EnableWorkspaceContextIntelligence = true,
            EnableNativePowerShellCompletion = true,
            EnableNativePowerShellPredictor = true,
            EnableSuggestionFeedbackCapture = true,
            EnableOutcomeAssistance = true
        };

        string script7 = PowerShellIntegrationScripts.BuildCombinedSessionIntelligenceScript(
            settings,
            workCtlExePath: @"C:\fake\workctl-next.exe",
            isPowerShell7: true)!;

        string script51 = PowerShellIntegrationScripts.BuildCombinedSessionIntelligenceScript(
            settings,
            workCtlExePath: @"C:\fake\workctl-next.exe",
            isPowerShell7: false)!;

        Assert.DoesNotContain("Invoke-WorkCtlBoundedFallback", script7, StringComparison.Ordinal);
        Assert.DoesNotContain("Format-WorkCtlCmdArg", script7, StringComparison.Ordinal);
        Assert.DoesNotContain("FallbackEntries", script7, StringComparison.Ordinal);
        Assert.DoesNotContain("ProcessStartInfo", script7, StringComparison.Ordinal);
        Assert.DoesNotContain("Start-Process", script7, StringComparison.Ordinal);

        Assert.DoesNotContain("Invoke-WorkCtlBoundedFallback", script51, StringComparison.Ordinal);
        Assert.DoesNotContain("Format-WorkCtlCmdArg", script51, StringComparison.Ordinal);
        Assert.DoesNotContain("FallbackEntries", script51, StringComparison.Ordinal);
        Assert.DoesNotContain("ProcessStartInfo", script51, StringComparison.Ordinal);
        Assert.DoesNotContain("Start-Process", script51, StringComparison.Ordinal);

        Assert.Contains("Add-Type -Path $workctlPredictorDll", script7, StringComparison.Ordinal);
        Assert.DoesNotContain("Add-Type -TypeDefinition", script7, StringComparison.Ordinal);
        Assert.Contains("QueryWarmIpcRaw", script7, StringComparison.Ordinal);
        Assert.Contains("PipeOptions]::Asynchronous", script51, StringComparison.Ordinal);

        // Precompiled predictor C# source retains async NamedPipe + CancellationTokenSource deadline discipline
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string predictorSourcePath = Path.Combine(repoRoot, "src", "WorkCtl.Predictor", "WorkCtlNativePredictor.cs");
        if (File.Exists(predictorSourcePath))
        {
            string predictorSrc = File.ReadAllText(predictorSourcePath);
            Assert.Contains("PipeOptions.Asynchronous", predictorSrc, StringComparison.Ordinal);
            Assert.Contains("CancellationTokenSource", predictorSrc, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void R7_3A_CommandKnowledge_SingleAuthority_UtavoInfoHasNoJsonFlag_UtavoDoctorHasJsonFlag()
    {
        CommandToolSpec utavo = CommandKnowledgeCatalog.FindTool("utavo")!;
        CommandSubcommandSpec doctor = Assert.Single(utavo.Subcommands, s => s.FullPath == "doctor");
        CommandSubcommandSpec info = Assert.Single(utavo.Subcommands, s => s.FullPath == "info");

        Assert.Contains(doctor.Options, f => string.Equals(f.Name, "--json", StringComparison.Ordinal));
        Assert.DoesNotContain(info.Options, f => string.Equals(f.Name, "--json", StringComparison.Ordinal));

        var comp = new StructuredCompletionService();
        StructuredCompletionResult doctorRes = comp.Complete(new StructuredCompletionRequest(
            CommandBuffer: "utavo doctor --",
            CursorPosition: "utavo doctor --".Length,
            Shell: CompletionShellKind.PowerShell7,
            TerminalCwd: Path.GetTempPath()));
        Assert.Contains(doctorRes.Candidates, c => string.Equals(c.InsertText, "--json", StringComparison.Ordinal));

        StructuredCompletionResult infoRes = comp.Complete(new StructuredCompletionRequest(
            CommandBuffer: "utavo info --",
            CursorPosition: "utavo info --".Length,
            Shell: CompletionShellKind.PowerShell7,
            TerminalCwd: Path.GetTempPath()));
        Assert.DoesNotContain(infoRes.Candidates, c => string.Equals(c.InsertText, "--json", StringComparison.Ordinal));
    }

    [Fact]
    public void R7_3A_AuthoritativeProjectMapping_EliminatesFirstProjectFallbackAndHandlesAllEdgeCases()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "workctl_r73_map_" + Guid.NewGuid().ToString("N"));
        string alphaRoot = Path.Combine(tempRoot, "alpha");
        string betaRoot = Path.Combine(tempRoot, "beta");
        string alphaNested = Path.Combine(alphaRoot, "sub");
        string unregistered = Path.Combine(tempRoot, "unregistered");
        string deletedRoot = Path.Combine(tempRoot, "deleted_proj");
        string unmappedRoot = Path.Combine(tempRoot, "unmapped");
        Directory.CreateDirectory(alphaNested);
        Directory.CreateDirectory(betaRoot);
        Directory.CreateDirectory(unregistered);
        Directory.CreateDirectory(unmappedRoot);

        try
        {
            File.WriteAllText(Path.Combine(alphaRoot, "app.py"), "print('alpha')");
            File.WriteAllText(Path.Combine(betaRoot, "app.py"), "print('beta')");

            var projects = new List<ProjectSummary>
            {
                MakeProject("proj-alpha", "Alpha", alphaRoot),
                MakeProject("proj-beta", "Beta", betaRoot),
                MakeProject("proj-unmapped", "Unmapped", unmappedRoot)
            };
            var utavoIds = new List<string> { "proj-alpha", "proj-beta" };

            AuthoritativeProjectMapping mAlpha = SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                alphaRoot, projects, utavoIds, utavoProviderAvailable: true);
            Assert.Equal(ProjectMappingResolutionState.ExactMatch, mAlpha.State);
            Assert.Equal("proj-alpha", mAlpha.OwningProjectId);
            Assert.Equal("proj-alpha", mAlpha.VerificationProjectId);

            AuthoritativeProjectMapping mSub = SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                alphaNested, projects, utavoIds, utavoProviderAvailable: true);
            Assert.Equal(ProjectMappingResolutionState.VerifiedSubdirectory, mSub.State);
            Assert.Equal("proj-alpha", mSub.OwningProjectId);
            Assert.Equal("proj-alpha", mSub.VerificationProjectId);

            AuthoritativeProjectMapping mBeta = SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                betaRoot, projects, utavoIds, utavoProviderAvailable: true);
            Assert.Equal(ProjectMappingResolutionState.ExactMatch, mBeta.State);
            Assert.Equal("proj-beta", mBeta.VerificationProjectId);

            AuthoritativeProjectMapping mUnreg = SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                unregistered, projects, utavoIds, utavoProviderAvailable: true);
            Assert.Equal(ProjectMappingResolutionState.UnregisteredDirectory, mUnreg.State);
            Assert.Null(mUnreg.OwningProjectId);
            Assert.Null(mUnreg.VerificationProjectId);

            AuthoritativeProjectMapping mUnknown = SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                unmappedRoot, projects, utavoIds, utavoProviderAvailable: true);
            Assert.Equal(ProjectMappingResolutionState.UnknownMapping, mUnknown.State);
            Assert.Equal("proj-unmapped", mUnknown.OwningProjectId);
            Assert.Null(mUnknown.VerificationProjectId);

            AuthoritativeProjectMapping mUnavail = SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                alphaRoot, projects, utavoIds, utavoProviderAvailable: false);
            Assert.Equal(ProjectMappingResolutionState.UnavailableProvider, mUnavail.State);
            Assert.Equal("proj-alpha", mUnavail.OwningProjectId);
            Assert.Null(mUnavail.VerificationProjectId);

            var ambiguousProjects = new List<ProjectSummary>
            {
                MakeProject("proj-a1", "A1", alphaRoot),
                MakeProject("proj-a2", "A2", alphaRoot)
            };
            AuthoritativeProjectMapping mAmbig = SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                alphaNested, ambiguousProjects, ["proj-a1", "proj-a2"], utavoProviderAvailable: true);
            Assert.Equal(ProjectMappingResolutionState.AmbiguousNested, mAmbig.State);
            Assert.Null(mAmbig.VerificationProjectId);

            AuthoritativeProjectMapping mDel = SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                deletedRoot, projects, utavoIds, utavoProviderAvailable: true);
            Assert.Equal(ProjectMappingResolutionState.UnregisteredDirectory, mDel.State);
            Assert.Null(mDel.VerificationProjectId);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task R7_3A_StalledPipeAndEndToEndDeadline_NeverHangsOnMalformedOrSilentPeer()
    {
        CancellationToken testCt = TestContext.Current.CancellationToken;
        string pipeName = "workctl_r73_stall_" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        Task acceptTask = server.WaitForConnectionAsync(testCt);

        var sw = Stopwatch.StartNew();
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(testCt);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(220));
        await client.ConnectAsync(deadline.Token);
        await acceptTask;

        byte[] payload = Encoding.UTF8.GetBytes("{\"protocolVersion\":1,\"requestId\":\"1\",\"command\":\"intelligence.complete\"}\n");
        var buf = new byte[256];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await client.WriteAsync(payload, deadline.Token);
            await client.FlushAsync(deadline.Token);
            await client.ReadExactlyAsync(buf, deadline.Token);
        });

        sw.Stop();
        Assert.InRange(sw.ElapsedMilliseconds, 120, 2000);
    }

    [Fact]
    public async Task R7_3A_IpcHandler_IsolatesConcurrentSessionsAndRejectsClosedOrCrossTokenRequests()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempRoot = Path.Combine(Path.GetTempPath(), "workctl_r73_ipc_" + Guid.NewGuid().ToString("N"));
        string alphaRoot = Path.Combine(tempRoot, "alpha");
        string betaRoot = Path.Combine(tempRoot, "beta");
        Directory.CreateDirectory(alphaRoot);
        Directory.CreateDirectory(betaRoot);

        try
        {
            var registry = new SessionIntelligenceRegistry(new WorkspaceFactsCache());
            var comp = new StructuredCompletionService();
            var service = new SharedIntelligenceService(comp);
            var settings = new IntelligenceSettings
            {
                EnableCommandKnowledge = true,
                EnableWorkspaceContextIntelligence = true,
                EnableNativePowerShellCompletion = true,
                EnableNativePowerShellPredictor = true,
                EnableSuggestionFeedbackCapture = true
            };

            var projects = new List<ProjectSummary>
            {
                MakeProject("alpha-id", "Alpha", alphaRoot),
                MakeProject("beta-id", "Beta", betaRoot)
            };

            (string tokenA, _) = registry.RegisterSession(
                "win-1", "ws-1", "pane-1", "sess-a",
                CompletionShellKind.PowerShell7, alphaRoot, projects, ["alpha-id", "beta-id"]);

            (string tokenB, _) = registry.RegisterSession(
                "win-1", "ws-2", "pane-2", "sess-b",
                CompletionShellKind.PowerShell7, betaRoot, projects, ["alpha-id", "beta-id"]);

            var handler = new IntelligenceIpcHandler(
                instanceId: "inst-r73",
                registry: registry,
                completion: comp,
                discovery: null,
                learningStore: null,
                getSettings: () => settings);

            var reqA = new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-a", Command: "intelligence.complete",
                TargetSessionId: "sess-a",
                Arguments: new() { ["sessionToken"] = tokenA, ["buffer"] = "utavo verify ", ["cursor"] = "13" });

            var reqB = new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-b", Command: "intelligence.complete",
                TargetSessionId: "sess-b",
                Arguments: new() { ["sessionToken"] = tokenB, ["buffer"] = "utavo verify ", ["cursor"] = "13" });

            IpcResponseEnvelope[] responses = await Task.WhenAll(
                handler.HandleAsync(reqA, ct),
                handler.HandleAsync(reqB, ct));

            Assert.True(responses[0].Ok);
            Assert.True(responses[1].Ok);

            registry.UnregisterSession("sess-a");
            IpcResponseEnvelope closedResp = await handler.HandleAsync(reqA, ct);
            Assert.False(closedResp.Ok);
            Assert.Equal(IpcErrorCodes.UnauthorizedSession, closedResp.ErrorCode);

            var crossReq = new IpcRequestEnvelope(
                ProtocolVersion: 1, RequestId: "req-cross", Command: "intelligence.complete",
                TargetSessionId: "sess-b",
                Arguments: new() { ["sessionToken"] = tokenA, ["buffer"] = "git ", ["cursor"] = "4" });
            IpcResponseEnvelope crossResp = await handler.HandleAsync(crossReq, ct);
            Assert.False(crossResp.Ok);
            Assert.Equal(IpcErrorCodes.UnauthorizedSession, crossResp.ErrorCode);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void R7_3A_FeedbackStore_ValidatesStructuralIdsAndNeverDoubleCountsAcceptance()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_r73_fb_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string storePath = Path.Combine(tempDir, "learning.json");
            var store = new LocalLearningStore(storePath, enabled: true);

            Assert.True(store.RecordStructuralFeedback(
                "utavo doctor", "Returned", "terminal", tempDir,
                catalogCommandId: "utavo", catalogSubcommandId: "doctor",
                suggestionId: "sug-1", suggestionCategory: "subcommand"));
            Assert.True(store.RecordStructuralFeedback(
                "utavo doctor", "Displayed", "terminal", tempDir,
                catalogCommandId: "utavo", catalogSubcommandId: "doctor",
                suggestionId: "sug-1", suggestionCategory: "subcommand"));
            Assert.True(store.RecordStructuralFeedback(
                "utavo doctor", "Accepted", "terminal", tempDir,
                catalogCommandId: "utavo", catalogSubcommandId: "doctor",
                suggestionId: "sug-1", suggestionCategory: "subcommand"));
            Assert.True(store.RecordStructuralFeedback(
                "utavo doctor", "Executed", "terminal", tempDir,
                catalogCommandId: "utavo", catalogSubcommandId: "doctor",
                suggestionId: "sug-1", suggestionCategory: "subcommand"));
            Assert.True(store.RecordStructuralFeedback(
                "utavo doctor", "Succeeded", "terminal", tempDir,
                catalogCommandId: "utavo", catalogSubcommandId: "doctor",
                suggestionId: "sug-1", suggestionCategory: "subcommand"));

            IReadOnlyList<LocalUsageEvent> events = store.InspectEvents();
            int acceptedCount = events.Count(e => e.Accepted);
            Assert.Equal(1, acceptedCount);

            Assert.False(store.RecordStructuralFeedback(
                "secret-tool-ghp_12345678901234567890 --token=supersecret",
                "Accepted", "terminal", tempDir));

            string rawJson = File.Exists(storePath) ? File.ReadAllText(storePath) : string.Empty;
            Assert.DoesNotContain("supersecret", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ghp_12345678901234567890", rawJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void R7_3B_VtTerminalBuffer_ParsesOsc133LifecycleAndDistinguishesEmptyPromptAndExitCode()
    {
        var buffer = new VtTerminalBuffer(80, 24);
        var signals = new List<VtCommandLifecycleSignal>();
        buffer.CommandLifecycleSignaled += s => signals.Add(s);

        buffer.Feed("\x1b]133;C\x07output\r\n\x1b]133;D;1;ok=0;err=2;ms=45\x07");
        buffer.Feed("\x1b]133;D;empty\x07");
        buffer.Feed("\x1b]133;C\x07ok\r\n\x1b]133;D;0;ok=1;err=0;ms=12\x07");

        Assert.Equal(5, signals.Count);
        Assert.Equal('C', signals[0].Marker);

        Assert.Equal('D', signals[1].Marker);
        Assert.Equal(1, signals[1].ExitCode);
        Assert.False(signals[1].PowerShellOk);
        Assert.Equal(2, signals[1].NonTerminatingErrorCount);
        Assert.Equal(45, signals[1].ElapsedMs);
        Assert.False(signals[1].IsEmptyPrompt);

        Assert.Equal('D', signals[2].Marker);
        Assert.True(signals[2].IsEmptyPrompt);

        Assert.Equal('C', signals[3].Marker);

        Assert.Equal('D', signals[4].Marker);
        Assert.Equal(0, signals[4].ExitCode);
        Assert.True(signals[4].PowerShellOk);
        Assert.Equal(0, signals[4].NonTerminatingErrorCount);
        Assert.Equal(12, signals[4].ElapsedMs);
    }

    [Fact]
    public void R7_3B_SessionOutcomeRingBuffer_IsBoundedClearedOnCloseAndRejectsStaleGeneration()
    {
        var registry = new SessionIntelligenceRegistry(new WorkspaceFactsCache());
        var intel = new SharedIntelligenceService(new StructuredCompletionService());
        (_, SessionIntelligenceContextSnapshot snap) = registry.RegisterSession(
            "win-1", "ws-1", "pane-1", "sess-ring",
            CompletionShellKind.PowerShell7, Path.GetTempPath());

        for (int i = 0; i < SessionIntelligenceRegistry.MaxOutcomesPerSession + 7; i++)
        {
            CommandOutcomeAssessment a = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
                SessionId: "sess-ring",
                WorkspaceId: "ws-1",
                ContextGeneration: snap.ContextGeneration,
                LifecycleState: CommandLifecycleState.Completed,
                KnownCatalogCommandId: "git",
                ObservedSuccess: true,
                NativeExitCode: 0,
                PowerShellSucceeded: true,
                NonTerminatingErrorCount: 0,
                WasInterrupted: false,
                TransientEvidenceSnippet: null,
                Provenance: OutcomeEvidenceProvenance.TerminalOsc133));
            Assert.True(registry.RecordSessionOutcome("sess-ring", a));
        }

        IReadOnlyList<CommandOutcomeAssessment> recent = registry.GetRecentOutcomes("sess-ring");
        Assert.Equal(SessionIntelligenceRegistry.MaxOutcomesPerSession, recent.Count);
        Assert.NotNull(registry.GetLatestOutcome("sess-ring"));

        registry.UpdateSessionContext("sess-ring", newCwd: Environment.SystemDirectory);
        CommandOutcomeAssessment stale = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
            SessionId: "sess-ring",
            WorkspaceId: "ws-1",
            ContextGeneration: snap.ContextGeneration,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: "git",
            ObservedSuccess: false,
            NativeExitCode: 1,
            PowerShellSucceeded: false,
            NonTerminatingErrorCount: 0,
            WasInterrupted: false,
            TransientEvidenceSnippet: "fatal: not a git repository",
            Provenance: OutcomeEvidenceProvenance.TerminalOsc133));
        Assert.False(registry.RecordSessionOutcome("sess-ring", stale));

        registry.UnregisterSession("sess-ring");
        Assert.Null(registry.GetLatestOutcome("sess-ring"));
        Assert.Empty(registry.GetRecentOutcomes("sess-ring"));
    }

    [Theory]
    [InlineData("foo : The term 'foo' is not recognized as the name of a cmdlet", CommandErrorCategory.CommandNotFound)]
    [InlineData("python.exe: command not found or executable not installed in PATH", CommandErrorCategory.UnavailableExecutable)]
    [InlineData("error: unrecognized arguments: --bogus-flag", CommandErrorCategory.InvalidCommandOrOption)]
    [InlineData("File \"E:\\proj\\app.py\", line 14\nModuleNotFoundError: No module named 'httpx'", CommandErrorCategory.PythonImportFailure)]
    [InlineData("File \"E:\\proj\\app.py\", line 22\nSyntaxError: invalid syntax", CommandErrorCategory.PythonSyntaxError)]
    [InlineData("Cannot find module 'lodash' from 'src/index.ts'", CommandErrorCategory.MissingProjectDependency)]
    [InlineData("fatal: not a git repository (or any of the parent directories): .git", CommandErrorCategory.GitRepositoryError)]
    [InlineData("error: pathspec 'feat/nonexistent' did not match any file(s) known to git", CommandErrorCategory.GitBranchOrRefError)]
    [InlineData("src\\Program.cs(42,10): error CS1002: ; expected", CommandErrorCategory.DotnetBuildFailure)]
    [InlineData("npm ERR! Missing script: \"build-prod\"", CommandErrorCategory.NodeNpmScriptFailure)]
    [InlineData("ulvo: failed to resolve project runtime manifest (.ulvo/manifest.toml)", CommandErrorCategory.UlvoRuntimeResolutionFailure)]
    [InlineData("utavo: L4 qualification FAILED (run_id=utv-2026-001)", CommandErrorCategory.UtavoQualificationFailure)]
    [InlineData("Failed!  - Failed:     2, Passed:    18, Skipped:     0, Total:    20", CommandErrorCategory.TestFailure)]
    public void R7_3B_DeterministicErrorClassifier_ClassifiesAllConcreteCategories(
        string snippet,
        CommandErrorCategory expectedCategory)
    {
        var intel = new SharedIntelligenceService(new StructuredCompletionService());
        CommandOutcomeAssessment res = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
            SessionId: "sess-cls",
            WorkspaceId: "ws-1",
            ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: null,
            ObservedSuccess: false,
            NativeExitCode: 1,
            PowerShellSucceeded: false,
            NonTerminatingErrorCount: 1,
            WasInterrupted: false,
            TransientEvidenceSnippet: snippet,
            Provenance: OutcomeEvidenceProvenance.SyntheticEvaluation));

        Assert.Equal(expectedCategory, res.Outcome.ErrorCategory);
        Assert.All(res.Recommendations, r => Assert.False(r.AutoExecute));
    }

    [Fact]
    public void R7_3B_Classifier_HandlesInterruptedUnknownStderrOnSuccessAndSecretRedaction()
    {
        var intel = new SharedIntelligenceService(new StructuredCompletionService());

        CommandOutcomeAssessment interrupted = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
            SessionId: "sess-1", WorkspaceId: "ws-1", ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Interrupted,
            KnownCatalogCommandId: null, ObservedSuccess: false, NativeExitCode: 130,
            PowerShellSucceeded: false, NonTerminatingErrorCount: 0, WasInterrupted: true,
            TransientEvidenceSnippet: null, Provenance: OutcomeEvidenceProvenance.TerminalOsc133));
        Assert.Equal(CommandErrorCategory.InterruptedExecution, interrupted.Outcome.ErrorCategory);

        CommandOutcomeAssessment unknown = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
            SessionId: "sess-1", WorkspaceId: "ws-1", ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: null, ObservedSuccess: false, NativeExitCode: 42,
            PowerShellSucceeded: false, NonTerminatingErrorCount: 0, WasInterrupted: false,
            TransientEvidenceSnippet: "opaque custom failure code 42", Provenance: OutcomeEvidenceProvenance.SyntheticEvaluation));
        Assert.Equal(CommandErrorCategory.UnknownOrAmbiguousFailure, unknown.Outcome.ErrorCategory);
        Assert.Equal(DiagnosticCertainty.UnknownCause, unknown.Outcome.Certainty);

        CommandOutcomeAssessment stderrOk = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
            SessionId: "sess-1", WorkspaceId: "ws-1", ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: "git", ObservedSuccess: true, NativeExitCode: 0,
            PowerShellSucceeded: true, NonTerminatingErrorCount: 0, WasInterrupted: false,
            TransientEvidenceSnippet: "warning: LF will be replaced by CRLF", Provenance: OutcomeEvidenceProvenance.TerminalOsc133));
        Assert.Equal(CommandErrorCategory.None, stderrOk.Outcome.ErrorCategory);
        Assert.Empty(stderrOk.Recommendations);

        CommandOutcomeAssessment redacted = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
            SessionId: "sess-1", WorkspaceId: "ws-1", ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: null, ObservedSuccess: false, NativeExitCode: 1,
            PowerShellSucceeded: false, NonTerminatingErrorCount: 1, WasInterrupted: false,
            TransientEvidenceSnippet: "error: auth failed token=ghp_1234567890abcdef1234567890 password=topsecret",
            Provenance: OutcomeEvidenceProvenance.SyntheticEvaluation));
        Assert.DoesNotContain("ghp_1234567890abcdef1234567890", redacted.Outcome.SymptomSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("topsecret", redacted.Outcome.SymptomSummary, StringComparison.Ordinal);
        Assert.All(redacted.Recommendations, r =>
        {
            Assert.DoesNotContain("topsecret", r.Title, StringComparison.Ordinal);
            Assert.DoesNotContain("topsecret", r.InsertCommand ?? string.Empty, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void R7_3B_ContextualRecovery_RespectsUlvoGitAndUtavoSafetyAndGrounding()
    {
        var intel = new SharedIntelligenceService(new StructuredCompletionService());

        var ulvoBinding = new SessionRuntimeBinding(
            Provider: "ulvo",
            RuntimeKind: "python",
            BindingSummary: "ULVO manifest detected",
            State: RuntimeResolutionState.Resolved,
            IsUlvoBound: true,
            RecommendedExecPrefix: "ulvo run . --");

        CommandOutcomeAssessment pyUlvo = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
            SessionId: "sess-py", WorkspaceId: "ws-1", ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: "python", ObservedSuccess: false, NativeExitCode: 1,
            PowerShellSucceeded: false, NonTerminatingErrorCount: 1, WasInterrupted: false,
            TransientEvidenceSnippet: "File \"E:\\proj\\main.py\", line 19\nModuleNotFoundError: No module named 'pydantic'",
            Provenance: OutcomeEvidenceProvenance.SyntheticEvaluation,
            RuntimeBinding: ulvoBinding));

        Assert.Equal(CommandErrorCategory.PythonImportFailure, pyUlvo.Outcome.ErrorCategory);
        Assert.Equal(@"E:\proj\main.py", pyUlvo.Outcome.FailureFilePath);
        Assert.Equal(19, pyUlvo.Outcome.FailureLineNumber);
        Assert.DoesNotContain(pyUlvo.Recommendations, r =>
            (r.InsertCommand ?? string.Empty).Contains("pip install", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(pyUlvo.Recommendations, r =>
            (r.InsertCommand ?? string.Empty).Contains("ulvo", StringComparison.OrdinalIgnoreCase));
        Assert.All(pyUlvo.Recommendations, r => Assert.False(r.AutoExecute));

        CommandOutcomeAssessment gitErr = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
            SessionId: "sess-git", WorkspaceId: "ws-1", ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: "git", ObservedSuccess: false, NativeExitCode: 1,
            PowerShellSucceeded: false, NonTerminatingErrorCount: 1, WasInterrupted: false,
            TransientEvidenceSnippet: "error: pathspec 'bad-branch' did not match any file(s) known to git",
            Provenance: OutcomeEvidenceProvenance.SyntheticEvaluation));

        Assert.DoesNotContain(gitErr.Recommendations, r =>
            (r.InsertCommand ?? string.Empty).Contains("reset --hard", StringComparison.OrdinalIgnoreCase)
            || (r.InsertCommand ?? string.Empty).Contains("clean -fd", StringComparison.OrdinalIgnoreCase));
        Assert.All(gitErr.Recommendations, r => Assert.False(r.AutoExecute));

        var mapping = new AuthoritativeProjectMapping(
            ProjectMappingResolutionState.ExactMatch, "proj-alpha", @"E:\proj\alpha", "proj-alpha", "Verified");
        CommandOutcomeAssessment utavoErr = intel.AssessCommandOutcome(new CommandOutcomeClassificationInput(
            SessionId: "sess-utv", WorkspaceId: "ws-1", ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: "utavo", ObservedSuccess: false, NativeExitCode: 1,
            PowerShellSucceeded: false, NonTerminatingErrorCount: 1, WasInterrupted: false,
            TransientEvidenceSnippet: "utavo: L4 qualification failed on REQ-04",
            Provenance: OutcomeEvidenceProvenance.StructuredProvider,
            ProjectId: "proj-alpha",
            ProjectMapping: mapping,
            VerificationPlanId: "plan-100",
            VerificationRunId: "run-200",
            VerificationL4RunId: "l4-300",
            FailedRequirement: "REQ-04",
            EvidenceRef: "ev-400"));

        Assert.Equal(CommandErrorCategory.UtavoQualificationFailure, utavoErr.Outcome.ErrorCategory);
        Assert.Equal("run-200", utavoErr.Outcome.VerificationRunId);
        Assert.Equal("l4-300", utavoErr.Outcome.VerificationL4RunId);
        Assert.Equal("REQ-04", utavoErr.Outcome.FailedRequirement);
        Assert.Contains(utavoErr.Recommendations, r =>
            (r.InsertCommand ?? string.Empty).Contains("utavo", StringComparison.OrdinalIgnoreCase)
            && !r.AutoExecute);
    }

    [Fact]
    public void R7_3C_Settings_OptInDefaultsPreservePlainTerminal()
    {
        var defaults = new WorkCtlSettings();
        Assert.False(defaults.Intelligence.EnableNativePowerShellCompletion);
        Assert.False(defaults.Intelligence.EnableNativePowerShellPredictor);
        Assert.False(defaults.Intelligence.EnableSuggestionFeedbackCapture);
        Assert.False(defaults.Intelligence.EnableOutcomeAssistance);
    }
}
