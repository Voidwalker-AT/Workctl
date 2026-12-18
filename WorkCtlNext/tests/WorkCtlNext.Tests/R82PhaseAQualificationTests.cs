using System.Net;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Ipc;
using WorkCtlNext.Workspace;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// R8.2 Phase A (A0-03, A0-04, A0-05) qualification tests:
/// - A0-03: Strict predictor IPC response frame identity validation.
/// - A0-04: Genuine in-flight completion context race (barrier-held mutation, close, revocation, supersession, dual-session isolation).
/// - A0-05: Separated privacy controls (completion, feedback persistence with real record + negative control,
///          and real HTTP POST serialization via loopback capturing handler + negative control, zero Ollama startup).
/// </summary>
public sealed class R82PhaseAQualificationTests
{
    private static readonly string[] SyntheticCanaries =
    [
        "sk-CANARY_SECRET_9999999999999999",
        "CANARY_API_KEY_SECRET_424242",
        "CANARY_BEARER_TOKEN_XYZ12345",
        "CANARY_ENV_DB_PASSWORD_8888"
    ];

    // =========================================================================
    // A0-03: Complete IPC Identity Validation in WorkCtlNativePredictor
    // =========================================================================

    [Fact]
    public void A0_03_ValidateResponseFrame_AcceptsValidSuccessEnvelope_AndTracksGeneration()
    {
        byte[] json = Encoding.UTF8.GetBytes(
            """{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":3,"candidates":[]}}""");

        bool valid = WorkCtlPredictorFrameValidator.ValidateResponseFrame(
            json,
            expectedRequestId: "req-101",
            expectedSessionId: "sess-A",
            expectedContextGeneration: 3,
            minObservedContextGeneration: 2,
            out bool isOk,
            out long observedGen);

        Assert.True(valid);
        Assert.True(isOk);
        Assert.Equal(3, observedGen);
    }

    [Theory]
    [InlineData("""{"ok":true,"data":{"sessionId":"sess-A","contextGeneration":3}}""", "missing requestId")]
    [InlineData("""{"ok":true,"requestId":"req-WRONG","data":{"sessionId":"sess-A","contextGeneration":3}}""", "wrong requestId")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"contextGeneration":3}}""", "missing sessionId")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-B","contextGeneration":3}}""", "wrong sessionId")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A"}}""", "missing contextGeneration")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":0}}""", "zero contextGeneration")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":-5}}""", "negative contextGeneration")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":"3"}}""", "non-numeric contextGeneration")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":2}}""", "stale contextGeneration below expected 3")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":4}}""", "unexpected contextGeneration above expected 3")]
    [InlineData("""{"ok":true,"requestId":"req-101","requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":3}}""", "duplicate requestId")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","sessionId":"sess-B","contextGeneration":3}}""", "duplicate conflicting sessionId")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":3,"contextGeneration":9}}""", "duplicate conflicting contextGeneration")]
    [InlineData("""{"ok":true,"ok":false,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":3}}""", "duplicate conflicting ok")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":null}""", "null data on ok:true")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":[]}""", "array data on ok:true")]
    [InlineData("""[]""", "non-object root")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":3}} trailing""", "trailing tokens")]
    [InlineData("""{"ok":true,"requestId":"req-101","data":{"sessionId":"sess-A","contextGeneration":3""", "malformed truncated json")]
    public void A0_03_ValidateResponseFrame_RejectsInvalidOrMismatchedSuccessEnvelopes(string rawJson, string scenario)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(rawJson);
        bool valid = WorkCtlPredictorFrameValidator.ValidateResponseFrame(
            bytes,
            expectedRequestId: "req-101",
            expectedSessionId: "sess-A",
            expectedContextGeneration: 3,
            minObservedContextGeneration: 2,
            out _,
            out _);

        Assert.False(valid, $"Expected ValidateResponseFrame to reject scenario: {scenario}");
    }

    [Fact]
    public void A0_03_ValidateResponseFrame_EnforcesMonotonicGeneration_WhenExpectedGenUnset()
    {
        byte[] staleBytes = Encoding.UTF8.GetBytes(
            """{"ok":true,"requestId":"req-202","data":{"sessionId":"sess-A","contextGeneration":2}}""");

        // When WORKCTL_CONTEXT_GENERATION is not set in env (expectedContextGeneration == 0),
        // predictor still rejects regressive generations below minObservedContextGeneration (4).
        bool staleValid = WorkCtlPredictorFrameValidator.ValidateResponseFrame(
            staleBytes,
            expectedRequestId: "req-202",
            expectedSessionId: "sess-A",
            expectedContextGeneration: 0,
            minObservedContextGeneration: 4,
            out _,
            out _);
        Assert.False(staleValid);

        byte[] freshBytes = Encoding.UTF8.GetBytes(
            """{"ok":true,"requestId":"req-202","data":{"sessionId":"sess-A","contextGeneration":5}}""");
        bool freshValid = WorkCtlPredictorFrameValidator.ValidateResponseFrame(
            freshBytes,
            expectedRequestId: "req-202",
            expectedSessionId: "sess-A",
            expectedContextGeneration: 0,
            minObservedContextGeneration: 4,
            out bool isOk,
            out long observedGen);
        Assert.True(freshValid);
        Assert.True(isOk);
        Assert.Equal(5, observedGen);
    }

    [Fact]
    public void A0_03_ValidateResponseFrame_PreservesExplicitErrorEnvelopes_WhileEnforcingRequestId()
    {
        byte[] validErr = Encoding.UTF8.GetBytes(
            """{"ok":false,"requestId":"req-303","error":{"code":"stale_context","message":"Stale context"}}""");
        bool okValid = WorkCtlPredictorFrameValidator.ValidateResponseFrame(
            validErr,
            expectedRequestId: "req-303",
            expectedSessionId: "sess-A",
            expectedContextGeneration: 3,
            minObservedContextGeneration: 3,
            out bool isOk,
            out long observedGen);
        Assert.True(okValid);
        Assert.False(isOk);
        Assert.Equal(0, observedGen);

        byte[] wrongReqErr = Encoding.UTF8.GetBytes(
            """{"ok":false,"requestId":"req-OTHER","error":{"code":"stale_context","message":"Stale context"}}""");
        bool wrongValid = WorkCtlPredictorFrameValidator.ValidateResponseFrame(
            wrongReqErr,
            expectedRequestId: "req-303",
            expectedSessionId: "sess-A",
            expectedContextGeneration: 3,
            minObservedContextGeneration: 3,
            out _,
            out _);
        Assert.False(wrongValid);
    }

    // =========================================================================
    // A0-04: Genuine In-Flight Context Race Qualification
    // =========================================================================

    [Fact]
    public async Task A0_04_InFlightCompletion_DiscardsObsoleteResult_OnProjectAndCwdMutation()
    {
        string root = CreateTempWorkspacePair(out string alphaDir, out string betaDir, out IReadOnlyList<ProjectSummary> projects);
        try
        {
            var registry = new SessionIntelligenceRegistry();
            (string token, SessionIntelligenceContextSnapshot snap1) = registry.RegisterSession(
                windowId: "win-1", workspaceId: "ws-1", paneId: "pane-1", sessionId: "sess-race-cwd",
                shellKind: CompletionShellKind.PowerShell7, terminalCwd: alphaDir, knownProjects: projects);

            var enteredBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var handler = new IntelligenceIpcHandler("wc-race", registry, new StructuredCompletionService())
            {
                OnBeforePostCompleteReverifyAsync = async ct =>
                {
                    enteredBarrier.TrySetResult();
                    await releaseBarrier.Task.WaitAsync(ct);
                }
            };

            var req = BuildCompleteRequest("req-race-1", "sess-race-cwd", token, "npm run ", snap1.ContextGeneration);
            Task<IpcResponseEnvelope> inFlight = handler.HandleAsync(req, TestContext.Current.CancellationToken);

            // Wait until completion work has executed and is paused right before post-completion re-verification
            await enteredBarrier.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Mutate originating session to ProjectBeta (changes CWD, owning project, and increments ContextGeneration)
            SessionIntelligenceContextSnapshot? updated = registry.UpdateSessionContext("sess-race-cwd", newCwd: betaDir, knownProjects: projects);
            Assert.NotNull(updated);
            Assert.Equal(snap1.ContextGeneration + 1, updated!.ContextGeneration);

            releaseBarrier.TrySetResult();
            IpcResponseEnvelope resp = await inFlight;

            Assert.False(resp.Ok);
            Assert.Equal(IpcErrorCodes.StaleContext, resp.ErrorCode);
            Assert.Null(resp.Data);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public async Task A0_04_InFlightCompletion_DiscardsObsoleteResult_OnPaneCloseAndSessionRevocation()
    {
        string root = CreateTempWorkspacePair(out string alphaDir, out _, out IReadOnlyList<ProjectSummary> projects);
        try
        {
            // 1. Pane close mid-flight
            var registry = new SessionIntelligenceRegistry();
            (string tokenClose, SessionIntelligenceContextSnapshot snapClose) = registry.RegisterSession(
                windowId: "win-1", workspaceId: "ws-1", paneId: "pane-close", sessionId: "sess-close",
                shellKind: CompletionShellKind.PowerShell7, terminalCwd: alphaDir, knownProjects: projects);

            var enteredClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handlerClose = new IntelligenceIpcHandler("wc-race-close", registry, new StructuredCompletionService())
            {
                OnBeforePostCompleteReverifyAsync = async ct =>
                {
                    enteredClose.TrySetResult();
                    await releaseClose.Task.WaitAsync(ct);
                }
            };

            Task<IpcResponseEnvelope> inFlightClose = handlerClose.HandleAsync(
                BuildCompleteRequest("req-close-1", "sess-close", tokenClose, "npm run ", snapClose.ContextGeneration),
                TestContext.Current.CancellationToken);
            await enteredClose.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            registry.UnregisterSession("sess-close");
            releaseClose.TrySetResult();
            IpcResponseEnvelope closeResp = await inFlightClose;
            Assert.False(closeResp.Ok);
            Assert.Equal(IpcErrorCodes.UnauthorizedSession, closeResp.ErrorCode);

            // 2. Session revocation + re-registration (new token) mid-flight
            (string oldToken, SessionIntelligenceContextSnapshot snapRevoke) = registry.RegisterSession(
                windowId: "win-1", workspaceId: "ws-1", paneId: "pane-revoke", sessionId: "sess-revoke",
                shellKind: CompletionShellKind.PowerShell7, terminalCwd: alphaDir, knownProjects: projects);

            var enteredRevoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRevoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handlerRevoke = new IntelligenceIpcHandler("wc-race-revoke", registry, new StructuredCompletionService())
            {
                OnBeforePostCompleteReverifyAsync = async ct =>
                {
                    enteredRevoke.TrySetResult();
                    await releaseRevoke.Task.WaitAsync(ct);
                }
            };

            Task<IpcResponseEnvelope> inFlightRevoke = handlerRevoke.HandleAsync(
                BuildCompleteRequest("req-revoke-1", "sess-revoke", oldToken, "npm run ", snapRevoke.ContextGeneration),
                TestContext.Current.CancellationToken);
            await enteredRevoke.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Re-register rotates cryptographic token
            (string newToken, _) = registry.RegisterSession(
                windowId: "win-1", workspaceId: "ws-1", paneId: "pane-revoke", sessionId: "sess-revoke",
                shellKind: CompletionShellKind.PowerShell7, terminalCwd: alphaDir, knownProjects: projects);
            Assert.NotEqual(oldToken, newToken);

            releaseRevoke.TrySetResult();
            IpcResponseEnvelope revokeResp = await inFlightRevoke;
            Assert.False(revokeResp.Ok);
            Assert.Equal(IpcErrorCodes.UnauthorizedSession, revokeResp.ErrorCode);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    [Fact]
    public async Task A0_04_InFlightCompletion_RapidSupersession_AndConcurrentDualSessionIsolation()
    {
        string root = CreateTempWorkspacePair(out string alphaDir, out string betaDir, out IReadOnlyList<ProjectSummary> projects);
        try
        {
            var registry = new SessionIntelligenceRegistry();
            (string tokenA, SessionIntelligenceContextSnapshot snapA) = registry.RegisterSession(
                "win-1", "ws-1", "pane-A", "sess-alpha", CompletionShellKind.PowerShell7, alphaDir, knownProjects: projects);
            (string tokenB, SessionIntelligenceContextSnapshot snapB) = registry.RegisterSession(
                "win-1", "ws-1", "pane-B", "sess-beta", CompletionShellKind.PowerShell7, betaDir, knownProjects: projects);

            // 1. Concurrent same-input ("npm run ") in two distinct live sessions must never bleed across sessions
            var barrierA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var barrierB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBoth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int enteredCount = 0;

            var handler = new IntelligenceIpcHandler("wc-dual", registry, new StructuredCompletionService())
            {
                OnBeforePostCompleteReverifyAsync = async ct =>
                {
                    int n = Interlocked.Increment(ref enteredCount);
                    if (n == 1) barrierA.TrySetResult();
                    if (n >= 2) barrierB.TrySetResult();
                    await releaseBoth.Task.WaitAsync(ct);
                }
            };

            Task<IpcResponseEnvelope> taskA = handler.HandleAsync(
                BuildCompleteRequest("req-dual-A", "sess-alpha", tokenA, "npm run ", snapA.ContextGeneration),
                TestContext.Current.CancellationToken);
            Task<IpcResponseEnvelope> taskB = handler.HandleAsync(
                BuildCompleteRequest("req-dual-B", "sess-beta", tokenB, "npm run ", snapB.ContextGeneration),
                TestContext.Current.CancellationToken);

            await Task.WhenAll(barrierA.Task, barrierB.Task).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            releaseBoth.TrySetResult();

            IpcResponseEnvelope respA = await taskA;
            IpcResponseEnvelope respB = await taskB;

            Assert.True(respA.Ok);
            Assert.True(respB.Ok);
            var dataA = Assert.IsType<IntelligenceIpcCompleteData>(respA.Data);
            var dataB = Assert.IsType<IntelligenceIpcCompleteData>(respB.Data);

            Assert.Equal("sess-alpha", dataA.SessionId);
            Assert.Equal("sess-beta", dataB.SessionId);
            Assert.Contains(dataA.Candidates, c => c.InsertText == "alpha-build");
            Assert.DoesNotContain(dataA.Candidates, c => c.InsertText == "beta-lint");
            Assert.Contains(dataB.Candidates, c => c.InsertText == "beta-lint");
            Assert.DoesNotContain(dataB.Candidates, c => c.InsertText == "alpha-build");

            // 2. Rapid supersession: two quick context updates while in-flight
            var enteredSup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.OnBeforePostCompleteReverifyAsync = async ct =>
            {
                enteredSup.TrySetResult();
                await releaseSup.Task.WaitAsync(ct);
            };

            Task<IpcResponseEnvelope> supTask = handler.HandleAsync(
                BuildCompleteRequest("req-sup-1", "sess-alpha", tokenA, "npm run ", snapA.ContextGeneration),
                TestContext.Current.CancellationToken);
            await enteredSup.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            registry.UpdateSessionContext("sess-alpha", newCwd: betaDir, knownProjects: projects);
            registry.UpdateSessionContext("sess-alpha", newCwd: alphaDir, knownProjects: projects);
            releaseSup.TrySetResult();

            IpcResponseEnvelope supResp = await supTask;
            Assert.False(supResp.Ok);
            Assert.Equal(IpcErrorCodes.StaleContext, supResp.ErrorCode);
        }
        finally
        {
            TryDeleteDir(root);
        }
    }

    // =========================================================================
    // A0-05: Separated Privacy Controls + Negative Controls (Zero Ollama Startup)
    // =========================================================================

    [Fact]
    public async Task A0_05_FeedbackPersistence_RecordsAcceptedEvent_ExcludesCanaries_WithNegativeControl()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_r82a_a005_fb_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string storePath = Path.Combine(tempDir, "local_learning_events.json");

        try
        {
            var store = new LocalLearningStore(storePath, enabled: true);
            var registry = new SessionIntelligenceRegistry();
            (string token, _) = registry.RegisterSession(
                "win-1", "ws-1", "pane-1", "sess-fb", CompletionShellKind.PowerShell7, tempDir);

            var handler = new IntelligenceIpcHandler(
                "wc-fb",
                registry,
                new StructuredCompletionService(),
                learningStore: store,
                getSettings: () => new IntelligenceSettings { EnableSuggestionFeedbackCapture = true });

            // Send an accepted feedback event whose raw commandStem contains synthetic secret canaries
            var req = new IpcRequestEnvelope(
                ProtocolVersion: IpcProtocol.ProtocolVersion,
                RequestId: "req-fb-1",
                Command: "intelligence.feedback",
                TargetSessionId: "sess-fb",
                Arguments: new Dictionary<string, string>
                {
                    ["sessionToken"] = token,
                    ["eventKind"] = "Accepted",
                    ["commandStem"] = $"git status --token={SyntheticCanaries[0]} --password={SyntheticCanaries[3]}",
                    ["catalogCommandId"] = "git",
                    ["catalogSubcommandId"] = "status",
                    ["suggestionId"] = "sug-git-status",
                    ["suggestionCategory"] = "Subcommand"
                });

            IpcResponseEnvelope resp = await handler.HandleAsync(req, TestContext.Current.CancellationToken);
            Assert.True(resp.Ok);

            // LocalLearningStore persists synchronously on RecordStructuralFeedback; inspect actual file bytes
            Assert.True(File.Exists(storePath));
            string persistedJson = File.ReadAllText(storePath);

            // Real accepted feedback record was actually persisted
            Assert.Contains("\"commandStem\":\"git status\"", persistedJson, StringComparison.Ordinal);
            Assert.Contains("\"eventKind\":\"Accepted\"", persistedJson, StringComparison.Ordinal);
            Assert.Contains("\"accepted\":true", persistedJson, StringComparison.Ordinal);

            // Zero synthetic canaries in persisted feedback file
            Assert.Empty(DetectCanaries(persistedJson));

            // Negative control: intentionally inject a canary and verify our detector catches it
            string poisoned = persistedJson + " " + SyntheticCanaries[0];
            Assert.Contains(SyntheticCanaries[0], DetectCanaries(poisoned));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task A0_05_AiHttpSerialization_ExcludesCanariesAndSecretFiles_WithNegativeControl_ZeroOllama()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_r82a_a005_ai_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string envFile = Path.Combine(tempDir, ".env");
        File.WriteAllText(envFile, $"OPENAI_API_KEY={SyntheticCanaries[0]}\nDB_PASSWORD={SyntheticCanaries[3]}\n");

        try
        {
            // 1. Completion surface excludes .env
            var completionSvc = new StructuredCompletionService();
            var compResp = completionSvc.Complete(new StructuredCompletionRequest("git add .e", "git add .e".Length, TerminalCwd: tempDir));
            Assert.DoesNotContain(compResp.Candidates, c => c.InsertText.Contains(".env", StringComparison.OrdinalIgnoreCase));

            // 2. Build real AssistantContextPacket with synthetic secret canaries in query, selected file (.env), RAG chunk, and file excerpt
            var snapshot = new WorkstationContextSnapshot(
                ShellProfile: "pwsh",
                WorkingDirectory: tempDir,
                SelectedFilePath: envFile,
                SelectedFileExtension: ".env",
                SelectedFileSizeBytes: 64,
                SelectedFileExcludedForPrivacy: true,
                DetectedProjectName: "ProjectAlpha",
                DetectedProjectCategory: "dotnet",
                AvailableTools: ["dotnet", "git", "pytest"],
                NearbyProjectMarkers: ["package.json"],
                DetectedProjectId: "proj-alpha",
                DetectedProjectRoot: tempDir);

            var poisonedChunks = new[]
            {
                new RagDocumentChunk(envFile, "WorkspaceFile", ".env", $"SECRET={SyntheticCanaries[0]}", "proj-alpha"),
                new RagDocumentChunk("README.md", "WorkspaceFile", "README",
                    $"Run tests with api_key={SyntheticCanaries[1]} and Bearer {SyntheticCanaries[2]}", "proj-alpha")
            };

            AssistantContextPacket packet = AssistantContextPacketBuilder.Build(
                query: $"Why did auth fail with {SyntheticCanaries[0]} and password={SyntheticCanaries[3]}?",
                context: snapshot,
                enableLightweightRag: true,
                rawFileExcerpt: $"API_KEY={SyntheticCanaries[1]}\nBearer {SyntheticCanaries[2]}",
                extraProjectChunks: poisonedChunks);

            Assert.True(packet.RedactionsApplied > 0);
            Assert.Contains("[EXCLUDED_SECRET_FILE]", string.Join("\n", packet.StructuredFacts));
            Assert.Null(packet.BoundedFileExcerpt);

            var deterministicHint = new AssistantResponse(
                Answer: "Check test failure output.",
                SuggestedCommand: "dotnet test",
                Shell: "pwsh",
                WorkingDirectory: tempDir,
                Provider: "dotnet",
                Prerequisites: [],
                Risk: "Low",
                Explanation: "Deterministic baseline.",
                Evidence: []);

            string userPrompt = AssistantContextPacketBuilder.RenderUntrustedUserPrompt(packet, deterministicHint);

            // 3. Send through REAL LocalAiRuntimeClient.GenerateStructuredAsync using a capturing loopback HttpMessageHandler (zero Ollama!)
            string? capturedHttpBody = null;
            Uri? capturedUri = null;
            var capturingHandler = new LoopbackCaptureHandler((reqUri, body) =>
            {
                capturedUri = reqUri;
                capturedHttpBody = body;
            });

            using var httpClient = new HttpClient(capturingHandler);
            using var aiClient = new LocalAiRuntimeClient(
                endpointUrl: "http://127.0.0.1:11434",
                model: "qwen3:1.7b",
                apiProfile: LocalLlmApiProfile.OllamaNative,
                enableStreaming: false,
                httpClient: httpClient,
                concurrencyGate: new LocalAiConcurrencyGate(maxQueuedWaiters: 2));

            LocalLlmCallResult callResult = await aiClient.GenerateStructuredAsync(
                systemPrompt: "You are WorkCtl local assistant.",
                userPrompt: userPrompt,
                options: new LocalLlmRequestOptions(Stream: false),
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(callResult.Succeeded);
            Assert.NotNull(capturedUri);
            Assert.Equal("127.0.0.1", capturedUri!.Host);
            Assert.Equal("/api/chat", capturedUri.AbsolutePath);
            Assert.False(string.IsNullOrWhiteSpace(capturedHttpBody));

            // Actual serialized HTTP POST JSON body must contain ZERO synthetic secret canaries
            Assert.Empty(DetectCanaries(capturedHttpBody!));
            Assert.Contains("ProjectAlpha", capturedHttpBody!, StringComparison.Ordinal);

            // Negative control: intentionally inject a canary into a captured payload and verify detector catches it
            string poisonedBody = capturedHttpBody! + " " + SyntheticCanaries[2];
            Assert.Contains(SyntheticCanaries[2], DetectCanaries(poisonedBody));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static IReadOnlyList<string> DetectCanaries(string text)
        => SyntheticCanaries.Where(c => text.Contains(c, StringComparison.Ordinal)).ToArray();

    private static IpcRequestEnvelope BuildCompleteRequest(
        string reqId, string sessionId, string token, string buffer, long expectedGen)
        => new(
            ProtocolVersion: IpcProtocol.ProtocolVersion,
            RequestId: reqId,
            Command: "intelligence.complete",
            TargetSessionId: sessionId,
            Arguments: new Dictionary<string, string>
            {
                ["sessionToken"] = token,
                ["buffer"] = buffer,
                ["cursor"] = buffer.Length.ToString(),
                ["expectedContextGeneration"] = expectedGen.ToString()
            });

    private static string CreateTempWorkspacePair(
        out string alphaDir,
        out string betaDir,
        out IReadOnlyList<ProjectSummary> projects)
    {
        string root = Path.Combine(Path.GetTempPath(), "workctl_r82a_race_" + Guid.NewGuid().ToString("N")[..8]);
        alphaDir = Path.Combine(root, "ProjectAlpha");
        betaDir = Path.Combine(root, "ProjectBeta");
        Directory.CreateDirectory(alphaDir);
        Directory.CreateDirectory(betaDir);

        File.WriteAllText(Path.Combine(alphaDir, "package.json"), """{"name":"alpha","scripts":{"alpha-build":"echo alpha"}}""");
        File.WriteAllText(Path.Combine(betaDir, "package.json"), """{"name":"beta","scripts":{"beta-lint":"echo beta"}}""");

        projects =
        [
            new ProjectSummary("proj-alpha", "ProjectAlpha", "Node", "Active", "Local", alphaDir, true, "OK", "none", true, []),
            new ProjectSummary("proj-beta", "ProjectBeta", "Node", "Active", "Local", betaDir, true, "OK", "none", true, [])
        ];
        return root;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private sealed class LoopbackCaptureHandler(Action<Uri?, string> onCapture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : string.Empty;
            onCapture(request.RequestUri, body);

            string okResponse = JsonSerializer.Serialize(new
            {
                message = new
                {
                    role = "assistant",
                    content = """{"answer":"ok","suggested_command":"dotnet test","risk":"Low","explanation":"captured"}"""
                },
                done = true
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(okResponse, Encoding.UTF8, "application/json")
            };
        }
    }
}
