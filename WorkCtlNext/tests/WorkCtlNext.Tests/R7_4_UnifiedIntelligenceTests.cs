using System.IO;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using WorkCtlNext.ShellIntegration;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// R7.4 Unified Live Intelligence, Dynamic Knowledge, Contextual Assistance & Reviewed Learning verification suite.
/// Covers Phase A lifecycle/privacy/classification fixes, Phase B/C desktop & assistant outcome integration,
/// Section 16 Decisive Vertical Slice, Phase D feedback attribution & reviewed learning, and strong concurrent isolation.
/// </summary>
public sealed class R7_4_UnifiedIntelligenceTests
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
    public void PhaseA_VtTerminalBuffer_SameReadOrdering_DispatchesOsc133DBeforeOsc99Cwd()
    {
        var buffer = new VtTerminalBuffer(120, 32)
        {
            CaptureTransientCommandOutput = true
        };

        var eventOrder = new List<string>();
        VtCommandLifecycleSignal? capturedD = null;

        buffer.CommandLifecycleSignaled += sig =>
        {
            eventOrder.Add($"OSC133:{sig.Marker}");
            if (sig.Marker == 'D')
                capturedD = sig;
        };
        buffer.WorkingDirectoryChanged += cwd =>
        {
            eventOrder.Add($"CWD:{cwd}");
        };

        // Feed OSC 133;C (with safe cmd hint), failure output, OSC 133;D;1, and OSC 9;9;C:\NextDir in ONE single read!
        string payload =
            "\x1b]133;C;cmd=python\x07" +
            "ModuleNotFoundError: No module named 'requests'\r\n" +
            "\x1b]133;D;1;ok=0;err=0;ms=42\x07" +
            "\x1b]9;9;C:\\NextDir\x07";

        buffer.Feed(payload);

        Assert.Equal(["OSC133:C", "OSC133:D", "CWD:C:\\NextDir"], eventOrder);
        Assert.NotNull(capturedD);
        Assert.Equal(1, capturedD!.ExitCode);
        Assert.False(capturedD.PowerShellOk);
        Assert.Contains("ModuleNotFoundError", capturedD.TransientOutputSnippet ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void PhaseA_VtTerminalBuffer_TransientOutputCapture_OptInOffByDefaultAndClearedOnAltScreen()
    {
        var defaultBuf = new VtTerminalBuffer(120, 32);
        Assert.False(defaultBuf.CaptureTransientCommandOutput);

        VtCommandLifecycleSignal? defaultD = null;
        defaultBuf.CommandLifecycleSignaled += s => { if (s.Marker == 'D') defaultD = s; };
        defaultBuf.Feed("\x1b]133;C;cmd=python\x07Secret output\r\n\x1b]133;D;1;ok=0\x07");
        Assert.NotNull(defaultD);
        Assert.Null(defaultD!.TransientOutputSnippet);

        var optInBuf = new VtTerminalBuffer(120, 32) { CaptureTransientCommandOutput = true };
        VtCommandLifecycleSignal? altScreenD = null;
        optInBuf.CommandLifecycleSignaled += s => { if (s.Marker == 'D') altScreenD = s; };
        // Enter alternate screen (e.g. Neovim) during command — transient buffer must be cleared!
        optInBuf.Feed("\x1b]133;C;cmd=nvim\x07pre-alt\x1b[?1049hfull-screen-tui\x1b[?1049l\x1b]133;D;0;ok=1\x07");
        Assert.NotNull(altScreenD);
        Assert.Null(altScreenD!.TransientOutputSnippet);
    }

    [Fact]
    public void PhaseA_ConPtyBootstrap_EmptyEnterDoesNotEmitOsc133C()
    {
        // Verify the ConPTY PowerShell integration script guards empty Enter via GetBufferState.
        string conPtySource = File.ReadAllText(Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "WorkCtlNext", "TerminalEngine", "ConPtyTerminalSession.cs")));
        Assert.Contains("GetBufferState", conPtySource, StringComparison.Ordinal);
        Assert.Contains("[string]::IsNullOrWhiteSpace($__wcBuf)", conPtySource, StringComparison.Ordinal);
        Assert.Contains("$script:__wcCmdSubmitted = $false", conPtySource, StringComparison.Ordinal);
        Assert.Contains("133;C;cmd=", conPtySource, StringComparison.Ordinal);
    }

    [Fact]
    public void PhaseA_SecretRedaction_RedactsBeforeTruncationAndCoversWhitespaceCliFlags()
    {
        string padding = new string('x', 5000);
        string raw =
            "curl -H \"Authorization: Bearer ghp_SUPERSECRETTOKEN123456\" " +
            "--token my_whitespace_secret_99 --password \"quoted pass 42\" --api-key sk-live-secret-777 " +
            "https://alice:hunter2@api.example.com/v1 " + padding + " --secret trailing_secret_beyond_4kb";

        string redacted = CommandOutcomeIntelligence.RedactSensitiveText(raw);

        Assert.DoesNotContain("ghp_SUPERSECRETTOKEN123456", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("my_whitespace_secret_99", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("quoted pass 42", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-live-secret-777", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("trailing_secret_beyond_4kb", redacted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void PhaseA_Interruption_DistinguishesObservedCtrlCFromInferredExitCode130()
    {
        var observedInput = new CommandOutcomeClassificationInput(
            SessionId: "s-int-1",
            WorkspaceId: "ws-1",
            ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Interrupted,
            KnownCatalogCommandId: "python",
            ObservedSuccess: false,
            NativeExitCode: 130,
            PowerShellSucceeded: false,
            NonTerminatingErrorCount: 0,
            WasInterrupted: true,
            TransientEvidenceSnippet: null,
            Provenance: OutcomeEvidenceProvenance.TerminalOsc133);

        var inferredInput = observedInput with
        {
            LifecycleState = CommandLifecycleState.Completed,
            WasInterrupted = false
        };

        CommandOutcomeAssessment obs = CommandOutcomeIntelligence.Assess(observedInput);
        CommandOutcomeAssessment inf = CommandOutcomeIntelligence.Assess(inferredInput);

        Assert.True(obs.Outcome.WasInterrupted);
        Assert.Equal(DiagnosticCertainty.VerifiedCause, obs.Outcome.Certainty);

        Assert.False(inf.Outcome.WasInterrupted);
        Assert.Equal(DiagnosticCertainty.InferredCause, inf.Outcome.Certainty);
        Assert.Equal(CommandErrorCategory.InterruptedExecution, inf.Outcome.ErrorCategory);
    }

    [Fact]
    public void PhaseA_CommandNotFound_NoIncompleteGetCommandAndSafeTargetExtraction()
    {
        // Case 1: Unknown target name -> must NOT emit bare incomplete "Get-Command -ErrorAction SilentlyContinue"
        var unknownTarget = new CommandOutcomeClassificationInput(
            SessionId: "s-cnf-1",
            WorkspaceId: "ws-1",
            ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Completed,
            KnownCatalogCommandId: null,
            ObservedSuccess: false,
            NativeExitCode: 127,
            PowerShellSucceeded: false,
            NonTerminatingErrorCount: 0,
            WasInterrupted: false,
            TransientEvidenceSnippet: "CommandNotFoundException occurred.",
            Provenance: OutcomeEvidenceProvenance.TerminalOsc133);

        CommandOutcomeAssessment unknownRes = CommandOutcomeIntelligence.Assess(unknownTarget);
        Assert.Equal(CommandErrorCategory.CommandNotFound, unknownRes.Outcome.ErrorCategory);
        Assert.DoesNotContain(unknownRes.Recommendations, r =>
            r.InsertCommand is not null && r.InsertCommand.Contains("Get-Command -ErrorAction", StringComparison.OrdinalIgnoreCase));

        // Case 2: Known safe missing command -> emits complete "Get-Command <name> -ErrorAction SilentlyContinue"
        var knownTarget = unknownTarget with
        {
            TransientEvidenceSnippet = "ruff : The term 'ruff' is not recognized as the name of a cmdlet"
        };
        CommandOutcomeAssessment knownRes = CommandOutcomeIntelligence.Assess(knownTarget);
        Assert.Contains(knownRes.Recommendations, r =>
            string.Equals(r.InsertCommand, "Get-Command ruff -ErrorAction SilentlyContinue", StringComparison.Ordinal));
    }

    [Fact]
    public void PhaseA_FileLineParsing_SupportsSpacesUnicodeAndRejectsPathTraversal()
    {
        string tempProj = Path.Combine(Path.GetTempPath(), "workctl_r74_proj_" + Guid.NewGuid().ToString("N"), "My App Café");
        string srcDir = Path.Combine(tempProj, "src");
        Directory.CreateDirectory(srcDir);
        string csFile = Path.Combine(srcDir, "Program.cs");
        File.WriteAllText(csFile, "class Program { }");

        try
        {
            // Valid in-project path with spaces and Unicode
            var validInput = new CommandOutcomeClassificationInput(
                SessionId: "s-path-1",
                WorkspaceId: "ws-1",
                ContextGeneration: 1,
                LifecycleState: CommandLifecycleState.Completed,
                KnownCatalogCommandId: "dotnet",
                ObservedSuccess: false,
                NativeExitCode: 1,
                PowerShellSucceeded: false,
                NonTerminatingErrorCount: 0,
                WasInterrupted: false,
                TransientEvidenceSnippet: $"{csFile}(42,15): error CS1002: ; expected",
                Provenance: OutcomeEvidenceProvenance.TerminalOsc133,
                ProjectId: "my-app",
                ProjectRoot: tempProj);

            CommandOutcomeAssessment validRes = CommandOutcomeIntelligence.Assess(validInput);
            Assert.Equal(CommandErrorCategory.DotnetBuildFailure, validRes.Outcome.ErrorCategory);
            Assert.Equal(Path.GetFullPath(csFile), validRes.Outcome.FailureFilePath);
            Assert.Equal(42, validRes.Outcome.FailureLineNumber);

            // Out-of-project traversal path MUST be rejected!
            var traversalInput = validInput with
            {
                TransientEvidenceSnippet = @"..\..\Windows\System32\drivers\etc\hosts(10,1): error CS1002: ; expected"
            };
            CommandOutcomeAssessment travRes = CommandOutcomeIntelligence.Assess(traversalInput);
            Assert.Null(travRes.Outcome.FailureFilePath);
            Assert.DoesNotContain(travRes.Recommendations, r => r.ActionKind == "OpenFileLocation");
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(tempProj)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PhaseA_SessionLifecycle_CurrentContextFilteringAndRealCleanupNegativeControl()
    {
        // Fixes the R7.3 false-green cleanup test: real write -> verified read -> close -> negative control!
        string tempRoot = Path.Combine(Path.GetTempPath(), "workctl_r74_ctx_" + Guid.NewGuid().ToString("N"));
        string dirA = Path.Combine(tempRoot, "dirA");
        string dirB = Path.Combine(tempRoot, "dirB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        try
        {
            var registry = new SessionIntelligenceRegistry();
            registry.RegisterSession("win-1", "ws-1", "pane-1", "sess-real-1", CompletionShellKind.PowerShell7, dirA);

            // 1. Begin command in dirA, record failure in dirA
            CommandExecutionStartContext? start = registry.BeginCommandExecution("sess-real-1", "python app.py");
            Assert.NotNull(start);
            Assert.Equal("python", start!.KnownCatalogCommandId);

            var fail = CommandOutcomeIntelligence.Assess(new CommandOutcomeClassificationInput(
                SessionId: "sess-real-1",
                WorkspaceId: "ws-1",
                ContextGeneration: start.ContextGeneration,
                LifecycleState: CommandLifecycleState.Completed,
                KnownCatalogCommandId: "python",
                ObservedSuccess: false,
                NativeExitCode: 1,
                PowerShellSucceeded: false,
                NonTerminatingErrorCount: 0,
                WasInterrupted: false,
                TransientEvidenceSnippet: "ModuleNotFoundError: No module named 'pydantic'",
                Provenance: OutcomeEvidenceProvenance.TerminalOsc133));

            Assert.True(registry.RecordSessionOutcome("sess-real-1", fail));
            Assert.NotNull(registry.GetLatestCurrentContextOutcome("sess-real-1"));

            // 2. Change CWD to dirB -> current-context outcome becomes null, while historical remains explicitly labeled
            registry.UpdateSessionContext("sess-real-1", newCwd: dirB);
            Assert.Null(registry.GetLatestCurrentContextOutcome("sess-real-1"));
            var hist = registry.GetRecentOutcomesWithContextStatus("sess-real-1");
            Assert.Single(hist);
            Assert.False(hist[0].IsCurrentContext);

            // 3. Close session -> outcomes cleared AND late writes rejected (negative control!)
            registry.UnregisterSession("sess-real-1");
            Assert.Null(registry.GetLatestOutcome("sess-real-1", currentContextOnly: false));
            Assert.Empty(registry.GetRecentOutcomes("sess-real-1"));
            Assert.False(registry.RecordSessionOutcome("sess-real-1", fail));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PhaseBC_Section16_DecisiveVerticalSlice_EndToEndFailureToGroundedRecovery()
    {
        // Section 16 Decisive Vertical Slice on a unique per-run disposable fixture project:
        // Command submission (133;C) -> failure output -> completion (133;D) -> project attribution ->
        // deterministic classification -> grounded Assistant & insert-only recovery (ZERO auto-execute).
        string fixtureRoot = Path.Combine(Path.GetTempPath(), "workctl_r74_slice_" + Guid.NewGuid().ToString("N"));
        string ulvoDir = Path.Combine(fixtureRoot, ".ulvo");
        Directory.CreateDirectory(ulvoDir);
        string appPy = Path.Combine(fixtureRoot, "app.py");
        File.WriteAllText(appPy, "import missing_pkg\n");
        File.WriteAllText(Path.Combine(fixtureRoot, "pyproject.toml"), "[project]\nname='slice'\n");
        File.WriteAllText(Path.Combine(ulvoDir, "manifest.toml"), "runtime = 'python'\n");

        try
        {
            var projects = new List<ProjectSummary> { MakeProject("slice-proj", "SliceProj", fixtureRoot) };
            var utavoIds = new List<string> { "slice-proj" };

            var registry = new SessionIntelligenceRegistry();
            registry.RegisterSession("win-1", "ws-slice", "pane-1", "sess-slice", CompletionShellKind.PowerShell7, fixtureRoot, projects, utavoIds);

            var shared = new SharedIntelligenceService(new StructuredCompletionService());
            var buffer = new VtTerminalBuffer(120, 32) { CaptureTransientCommandOutput = true };

            CommandOutcomeAssessment? observedBySubscriber = null;
            registry.OutcomeRecorded += (_, assessment) => observedBySubscriber = assessment;

            buffer.CommandLifecycleSignaled += sig =>
            {
                if (sig.Marker == 'C')
                {
                    registry.BeginCommandExecution("sess-slice", sig.SafeCommandHint);
                    return;
                }
                if (sig.Marker != 'D' || sig.IsEmptyPrompt) return;
                if (!registry.TryGetSnapshot("sess-slice", out var snap) || snap is null) return;
                bool hasStart = registry.TryConsumeCommandStartContext("sess-slice", out var startCtx);
                bool? ok = sig.PowerShellOk ?? (sig.ExitCode.HasValue ? sig.ExitCode.Value == 0 : null);

                var assessment = shared.AssessCommandOutcome(new CommandOutcomeClassificationInput(
                    SessionId: snap.SessionId,
                    WorkspaceId: snap.WorkspaceId,
                    ContextGeneration: startCtx?.ContextGeneration ?? snap.ContextGeneration,
                    LifecycleState: sig.ObservedInterruption ? CommandLifecycleState.Interrupted : CommandLifecycleState.Completed,
                    KnownCatalogCommandId: startCtx?.KnownCatalogCommandId,
                    ObservedSuccess: ok,
                    NativeExitCode: sig.ExitCode,
                    PowerShellSucceeded: sig.PowerShellOk,
                    NonTerminatingErrorCount: sig.NonTerminatingErrorCount,
                    WasInterrupted: sig.ObservedInterruption,
                    TransientEvidenceSnippet: ok == false ? sig.TransientOutputSnippet : null,
                    Provenance: OutcomeEvidenceProvenance.TerminalOsc133,
                    ProjectId: startCtx?.ProjectMapping.OwningProjectId,
                    ProjectRoot: startCtx?.ProjectMapping.OwningProjectRoot,
                    WorkspaceFacts: snap.WorkspaceFacts,
                    RuntimeBinding: snap.RuntimeBinding,
                    ProjectMapping: startCtx?.ProjectMapping));

                registry.RecordSessionOutcome("sess-slice", assessment, allowMatchedStartContext: hasStart);
            };

            // Simulate live terminal execution of failing command
            buffer.Feed(
                "\x1b]133;C;cmd=python\x07" +
                $"Traceback (most recent call last):\r\n  File \"{appPy}\", line 1, in <module>\r\nModuleNotFoundError: No module named 'missing_pkg'\r\n" +
                "\x1b]133;D;1;ok=0;err=0;ms=85\x07");

            Assert.NotNull(observedBySubscriber);
            Assert.Equal("slice-proj", observedBySubscriber!.Outcome.ProjectId);
            Assert.Equal(CommandErrorCategory.PythonImportFailure, observedBySubscriber.Outcome.ErrorCategory);
            Assert.Equal(DiagnosticCertainty.VerifiedCause, observedBySubscriber.Outcome.Certainty);
            Assert.Equal(Path.GetFullPath(appPy), observedBySubscriber.Outcome.FailureFilePath);
            Assert.Equal(1, observedBySubscriber.Outcome.FailureLineNumber);
            Assert.All(observedBySubscriber.Recommendations, r => Assert.False(r.AutoExecute));

            // Grounded Assistant query uses the exact observed outcome
            var wsCtx = WorkstationContextBuilder.Build(TerminalShellProfile.PowerShell, fixtureRoot, null, projects[0], ulvoRuntime: null);
            AssistantResponse reply = DeterministicWorkCtlAdvisor.Answer(
                "Why did this fail?",
                wsCtx,
                workspaceIndex: null,
                latestOutcome: observedBySubscriber,
                latestOutcomeIsCurrentContext: true);

            Assert.False(reply.Refused);
            Assert.Contains("PythonImportFailure", reply.Answer, StringComparison.Ordinal);
            Assert.Contains("missing_pkg", reply.Answer, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", reply.SuggestedCommand ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("\n", reply.SuggestedCommand ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(fixtureRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PhaseD_ReviewedLearning_RequiresExplicitApprovalAndNeverAutoPromotes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_r74_learn_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string storePath = Path.Combine(tempDir, "events.json");

        try
        {
            var store = new LocalLearningStore(storePath, enabled: true);

            // Unique predictionSessionId + EditedAfterAcceptance support
            Assert.True(store.RecordStructuralFeedback(
                "ulvo inspect",
                "Accepted",
                "NativeShell",
                tempDir,
                catalogCommandId: "ulvo",
                catalogSubcommandId: "inspect",
                suggestionId: "ps-abc12345-0",
                suggestionCategory: "Command",
                predictionSessionId: "ps-abc12345"));

            Assert.True(store.RecordStructuralFeedback(
                "ulvo inspect",
                "EditedAfterAcceptance",
                "NativeShell",
                tempDir,
                catalogCommandId: "ulvo",
                catalogSubcommandId: "inspect",
                suggestionId: "ps-abc12345-0",
                suggestionCategory: "Command",
                predictionSessionId: "ps-abc12345"));

            var events = store.InspectEvents();
            Assert.Equal(2, events.Count);
            Assert.Equal("ps-abc12345", events[0].PredictionSessionId);
            Assert.Equal("EditedAfterAcceptance", events[1].EventKind);
            Assert.False(events[1].Accepted); // Never double-counted!

            // Propose candidate -> starts PendingReview, ZERO boost until explicitly Approved!
            ReviewedLearningCandidate? cand = store.ProposeCandidateForReview("ulvo inspect", "NativeShell");
            Assert.NotNull(cand);
            Assert.Equal(LearningReviewState.PendingReview, cand!.State);
            Assert.Equal(0.0, store.GetApprovedPreferenceBoost("ulvo inspect", "NativeShell"));

            // Explicit user Approval -> bounded deterministic boost (4.0)
            Assert.True(store.SetCandidateReviewState(cand.CandidateId, LearningReviewState.Approved, "User approved"));
            Assert.Equal(4.0, store.GetApprovedPreferenceBoost("ulvo inspect", "NativeShell"));

            // Explicit Rejection -> boost immediately drops back to 0.0
            Assert.True(store.SetCandidateReviewState(cand.CandidateId, LearningReviewState.Rejected, "User rejected"));
            Assert.Equal(0.0, store.GetApprovedPreferenceBoost("ulvo inspect", "NativeShell"));

            // Reject arbitrary unknown/secret stems from review proposals
            Assert.Null(store.ProposeCandidateForReview("my_secret_tool --token abc123", "NativeShell"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PhaseE_StrongConcurrentContextIsolation_SameQueryDistinctProjects()
    {
        // Runs the EXACT SAME completion query ("npm run ") concurrently across two distinct disposable projects
        // with distinct package.json scripts and verifies ZERO cross-session leakage!
        string tempRoot = Path.Combine(Path.GetTempPath(), "workctl_r74_conc_" + Guid.NewGuid().ToString("N"));
        string projA = Path.Combine(tempRoot, "projA");
        string projB = Path.Combine(tempRoot, "projB");
        Directory.CreateDirectory(projA);
        Directory.CreateDirectory(projB);
        File.WriteAllText(Path.Combine(projA, "package.json"), "{\"scripts\":{\"alpha_only_task\":\"echo A\"}}");
        File.WriteAllText(Path.Combine(projB, "package.json"), "{\"scripts\":{\"beta_only_task\":\"echo B\"}}");

        try
        {
            var registry = new SessionIntelligenceRegistry();
            (string tokA, _) = registry.RegisterSession("win-1", "ws-a", "pane-a", "sess-a", CompletionShellKind.PowerShell7, projA);
            (string tokB, _) = registry.RegisterSession("win-1", "ws-b", "pane-b", "sess-b", CompletionShellKind.PowerShell7, projB);

            var settings = new IntelligenceSettings
            {
                EnableCommandKnowledge = true,
                EnableWorkspaceContextIntelligence = true,
                EnableContextualRanking = true,
                EnableNativePowerShellCompletion = true
            };
            var handler = new IntelligenceIpcHandler(
                "inst-conc",
                registry,
                new StructuredCompletionService(),
                discovery: null,
                learningStore: null,
                getSettings: () => settings);

            Task<IpcResponseEnvelope>[] tasks = Enumerable.Range(0, 20).Select(i =>
            {
                bool isA = i % 2 == 0;
                var req = new IpcRequestEnvelope(
                    ProtocolVersion: 1,
                    RequestId: $"req-{i}",
                    Command: "intelligence.complete",
                    TargetSessionId: isA ? "sess-a" : "sess-b",
                    Arguments: new Dictionary<string, string>
                    {
                        ["sessionToken"] = isA ? tokA : tokB,
                        ["buffer"] = "npm run ",
                        ["cursor"] = "8",
                        ["shell"] = "pwsh7",
                        ["cwd"] = isA ? projA : projB,
                        ["maxItems"] = "12"
                    });
                return Task.Run(() => handler.HandleAsync(req, CancellationToken.None));
            }).ToArray();

            IpcResponseEnvelope[] responses = await Task.WhenAll(tasks);

            for (int i = 0; i < responses.Length; i++)
            {
                bool isA = i % 2 == 0;
                Assert.True(responses[i].Ok);
                var data = Assert.IsType<IntelligenceIpcCompleteData>(responses[i].Data);
                if (isA)
                {
                    Assert.Equal("sess-a", data.SessionId);
                    Assert.Contains(data.Candidates, c => c.InsertText.Contains("alpha_only_task", StringComparison.Ordinal));
                    Assert.DoesNotContain(data.Candidates, c => c.InsertText.Contains("beta_only_task", StringComparison.Ordinal));
                }
                else
                {
                    Assert.Equal("sess-b", data.SessionId);
                    Assert.Contains(data.Candidates, c => c.InsertText.Contains("beta_only_task", StringComparison.Ordinal));
                    Assert.DoesNotContain(data.Candidates, c => c.InsertText.Contains("alpha_only_task", StringComparison.Ordinal));
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
