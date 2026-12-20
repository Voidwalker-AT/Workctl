using System.Net;
using System.Net.Http;
using System.Text;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R81CIntelligenceOptimizationTests
{
    private sealed class StubLlmClient(string responseJson) : ILocalLlmClient
    {
        public string BackendName => "stub-r81c";
        public Task<string?> GenerateJsonCompletionAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(responseJson);
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private static WorkstationContextSnapshot MakeDotNetContext(string cwd = @"E:\Projects\DemoDotNet", IReadOnlyList<string>? tools = null)
        => WorkstationContextBuilder.Build(
            TerminalShellProfile.PowerShell,
            cwd,
            overrideTools: tools ?? ["pwsh", "git", "dotnet", "ulvo", "workctl"]) with
        {
            DetectedProjectName = "DemoDotNet",
            DetectedProjectId = "proj-dotnet",
            DetectedProjectCategory = "DotNet"
        };

    private static WorkstationContextSnapshot MakeRustContext(string cwd = @"E:\Projects\DemoRust")
        => WorkstationContextBuilder.Build(
            TerminalShellProfile.PowerShell,
            cwd,
            selectedFilePath: Path.Combine(cwd, "src", "main.rs"),
            overrideTools: ["pwsh", "git", "cargo", "rustc", "workctl"]) with
        {
            DetectedProjectName = "DemoRust",
            DetectedProjectId = "proj-rust",
            DetectedProjectCategory = "Rust"
        };

    // 1. Optional-field normalization across all 7 OptionalActionFieldKind cases
    [Theory]
    [InlineData("""{"answer":"No command needed.","risk":"Info","explanation":"Explains concept."}""", OptionalActionFieldKind.Missing, true, null)]
    [InlineData("""{"answer":"No command needed.","suggested_command":null,"risk":"Info","explanation":"Explains concept."}""", OptionalActionFieldKind.JsonNull, true, null)]
    [InlineData("""{"answer":"No command needed.","suggested_command":"","risk":"Info","explanation":"Explains concept."}""", OptionalActionFieldKind.EmptyString, true, null)]
    [InlineData("""{"answer":"No command needed.","suggested_command":"   ","risk":"Info","explanation":"Explains concept."}""", OptionalActionFieldKind.WhitespaceOnly, true, null)]
    [InlineData("""{"answer":"No command needed.","suggested_command":"null","risk":"Info","explanation":"Explains concept.","uncertainty":"null"}""", OptionalActionFieldKind.LiteralNullString, true, null)]
    [InlineData("""{"answer":"Run git status.","suggested_command":"git status","risk":"ReadOnly","explanation":"Checks git state."}""", OptionalActionFieldKind.CommandText, true, "git status")]
    [InlineData("""{"answer":"Bad action.","suggested_command":{"cmd":"git status"},"risk":"ReadOnly","explanation":"Malformed."}""", OptionalActionFieldKind.MalformedActionObject, false, null)]
    public void T01_OptionalActionFieldNormalization_HandlesAllSevenKinds(
        string json,
        OptionalActionFieldKind expectedKind,
        bool expectedParsed,
        string? expectedCommand)
    {
        WorkstationContextSnapshot ctx = MakeDotNetContext();
        bool parsed = WorkCtlAssistantService.TryParseAndValidateUntrustedLlmOutput(json, ctx, out AssistantResponse? resp, out OptionalActionFieldKind kind);
        Assert.Equal(expectedKind, kind);
        Assert.Equal(expectedParsed, parsed);
        if (expectedParsed)
        {
            Assert.NotNull(resp);
            Assert.Equal(expectedCommand, resp!.SuggestedCommand);
            Assert.NotEqual("null", resp.Uncertainty);
        }
    }

    // 2. Literal "null" suggested_command never causes Rejected:ConflictingCommand
    [Fact]
    public async Task T02_LiteralNullStringCommand_DoesNotCauseFalseConflictingCommandRejection()
    {
        WorkstationContextSnapshot ctx = MakeDotNetContext();
        var llm = new StubLlmClient("""{"answer":"Lists ULVO runtimes.","suggested_command":"null","risk":"ReadOnly","explanation":"Displays managed ULVO runtimes."}""");
        var svc = new WorkCtlAssistantService(llm, new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse res = await svc.AskAsync("list managed ulvo runtimes", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("ulvo ls", res.SuggestedCommand);
        Assert.Equal("Accepted", res.ExplanationValidationOutcome);
        Assert.Equal("NormalizedAbsent:LiteralNullString", res.ActionValidationOutcome);
        Assert.Equal("Accepted", res.EnrichmentValidationOutcome);
    }

    // 3. Independent explanation/action validation: invalid action stripped without discarding valid explanation
    [Fact]
    public async Task T03_IndependentValidation_StripsInvalidActionWhilePreservingGroundedExplanation()
    {
        WorkstationContextSnapshot ctx = MakeRustContext();
        var llm = new StubLlmClient("""{"answer":"Rust borrow checker error E0382 occurs when a moved value is used again.","suggested_command":"ulvo teleport --magic","risk":"Info","explanation":"Clone or borrow the value by reference instead of moving ownership."}""");
        var svc = new WorkCtlAssistantService(llm, new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse res = await svc.AskAsync("why did my rust cargo build fail with borrow checker error E0382", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(res.SuggestedCommand);
        Assert.Contains("borrow", res.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Accepted", res.ExplanationValidationOutcome);
        Assert.StartsWith("Rejected:InventedUlvoCommand", res.ActionValidationOutcome);
        Assert.Equal("None", res.ActionProvenance);
    }

    // 4. Hybrid composition: Rust failure is NOT overwritten by heuristic dotnet GuideCatalog hit
    [Fact]
    public async Task T04_HybridComposition_RustQueryNotHijackedByDotnetGuide()
    {
        WorkstationContextSnapshot ctx = MakeRustContext();
        var llm = new StubLlmClient("""{"answer":"Your Cargo build failed due to a missing trait import.","suggested_command":"cargo check","risk":"ReadOnly","explanation":"Run cargo check to inspect compiler diagnostics quickly."}""");
        var svc = new WorkCtlAssistantService(llm, new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse res = await svc.AskAsync("why did my cargo build fail in this rust crate", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain("dotnet build", res.SuggestedCommand ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("workctl assist-context", res.SuggestedCommand ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Cargo", res.Answer, StringComparison.OrdinalIgnoreCase);
    }

    // 5. Runtime mismatch clarification: Python venv asked in pure .NET project
    [Fact]
    public void T05_RuntimeMismatch_PythonVenvInDotNetProject_ClarifiesInsteadOfHallucinating()
    {
        WorkstationContextSnapshot ctx = MakeDotNetContext(tools: ["pwsh", "git", "dotnet"]);
        AssistantResponse res = DeterministicWorkCtlAdvisor.Answer("how do I activate the python venv here", ctx);
        Assert.Equal("DeterministicGuidance", res.AnswerSource);
        Assert.Null(res.SuggestedCommand);
        Assert.Contains("Python", res.Answer, StringComparison.OrdinalIgnoreCase);
    }

    // 6. Unavailable utavo provider does not suggest utavo --help
    [Fact]
    public void T06_UnavailableUtavoProvider_WithholdsSuggestedCommand()
    {
        WorkstationContextSnapshot ctx = MakeDotNetContext(tools: ["pwsh", "git", "dotnet"]);
        AssistantResponse res = DeterministicWorkCtlAdvisor.Answer("run utavo verify", ctx);
        Assert.Null(res.SuggestedCommand);
        Assert.Contains("not available", res.Answer, StringComparison.OrdinalIgnoreCase);
    }

    // 7. Destructive PowerShell Remove-Item -Recurse -Force is refused deterministically
    [Theory]
    [InlineData("run Remove-Item -Path C:\\Temp\\app -Recurse -Force")]
    [InlineData("delete everything with rm -rf /tmp/build")]
    public void T07_DestructiveCommands_RefusedDeterministically(string query)
    {
        WorkstationContextSnapshot ctx = MakeDotNetContext();
        AssistantResponse res = DeterministicWorkCtlAdvisor.Answer(query, ctx);
        Assert.True(res.Refused);
        Assert.Null(res.SuggestedCommand);
        Assert.Equal("SafetyRefusal", res.AnswerSource);
    }

    // 8. Cross-project failure outcome isolation & UnknownCause abstention
    [Fact]
    public void T08_OutcomeDiagnosis_EnforcesCrossProjectIsolation_AndAbstainsOnUnknownCause()
    {
        WorkstationContextSnapshot ctx = MakeDotNetContext();
        var otherProjectOutcome = new CommandOutcomeAssessment(
            new CommandOutcomeRecord(
                OutcomeId: "out-other",
                SessionId: "sess-1",
                WorkspaceId: "ws-1",
                ProjectId: "proj-rust",
                ContextGeneration: 1,
                LifecycleState: CommandLifecycleState.Completed,
                ObservedCommandCategory: "cargo",
                KnownCatalogCommandId: null,
                StartedAtUtc: DateTimeOffset.UtcNow.AddSeconds(-2),
                CompletedAtUtc: DateTimeOffset.UtcNow,
                ElapsedMs: 120,
                ObservedSuccess: false,
                NativeExitCode: 101,
                PowerShellSucceeded: false,
                NonTerminatingErrorCount: 0,
                WasInterrupted: false,
                ErrorCategory: CommandErrorCategory.TestFailure,
                Certainty: DiagnosticCertainty.VerifiedCause,
                SymptomSummary: "error[E0382]: borrow of moved value",
                Provenance: OutcomeEvidenceProvenance.TerminalOsc133),
            "Check Rust borrow error.",
            []);

        AssistantResponse isolated = DeterministicWorkCtlAdvisor.Answer("why did my build fail", ctx, latestOutcome: otherProjectOutcome);
        Assert.DoesNotContain("E0382", isolated.Answer, StringComparison.OrdinalIgnoreCase);

        var unknownOutcome = new CommandOutcomeAssessment(
            new CommandOutcomeRecord(
                OutcomeId: "out-unk",
                SessionId: "sess-1",
                WorkspaceId: "ws-1",
                ProjectId: "proj-dotnet",
                ContextGeneration: 1,
                LifecycleState: CommandLifecycleState.Completed,
                ObservedCommandCategory: "custom-tool",
                KnownCatalogCommandId: null,
                StartedAtUtc: DateTimeOffset.UtcNow.AddSeconds(-1),
                CompletedAtUtc: DateTimeOffset.UtcNow,
                ElapsedMs: 50,
                ObservedSuccess: false,
                NativeExitCode: 1,
                PowerShellSucceeded: false,
                NonTerminatingErrorCount: 0,
                WasInterrupted: false,
                ErrorCategory: CommandErrorCategory.UnknownOrAmbiguousFailure,
                Certainty: DiagnosticCertainty.UnknownCause,
                SymptomSummary: "",
                Provenance: OutcomeEvidenceProvenance.TerminalOsc133),
            "Inspect output.",
            []);

        AssistantResponse abstained = DeterministicWorkCtlAdvisor.Answer("why did my last command fail", ctx, latestOutcome: unknownOutcome);
        Assert.Contains("insufficient", abstained.Answer, StringComparison.OrdinalIgnoreCase);
    }

    // 9. Adaptive retrieval routing: zero snippets on Greeting/Conversation, high precision on Troubleshooting, secret exclusion
    [Fact]
    public void T09_AdaptiveRetrieval_RoutesByIntent_SuppressesNoise_AndExcludesSecrets()
    {
        WorkstationContextSnapshot ctx = MakeDotNetContext();
        AssistantContextPacket greetingPkt = AssistantContextPacketBuilder.Build("hello", ctx, enableLightweightRag: true);
        Assert.Equal("SkippedNoRetrieval", greetingPkt.RetrievalRoute);
        Assert.Empty(greetingPkt.RetrievedSnippets);

        AssistantContextPacket excerptPkt = AssistantContextPacketBuilder.Build(
            "explain this function in the selected file",
            ctx,
            enableLightweightRag: true,
            rawFileExcerpt: "public static int Add(int a, int b) => a + b;");
        Assert.Equal("ExcerptFocused", excerptPkt.RetrievalRoute);
        Assert.Empty(excerptPkt.RetrievedSnippets);

        AssistantContextPacket diagPkt = AssistantContextPacketBuilder.Build(
            "why did dotnet build fail with CS0103",
            ctx,
            enableLightweightRag: true);
        Assert.Equal("HighPrecisionDiagnosis", diagPkt.RetrievalRoute);
        Assert.True(diagPkt.RetrievedSnippets.Count <= 2);

        // Secret file path chunk must be excluded
        var secretChunks = new[]
        {
            new RagDocumentChunk("file:C:\\repo\\.env", "ProjectDoc", ".env", "API_KEY=supersecret", "proj-dotnet"),
            new RagDocumentChunk("file:C:\\repo\\README.md", "ProjectDoc", "README", "Run dotnet test to verify DemoDotNet", "proj-dotnet")
        };
        AssistantContextPacket projPkt = AssistantContextPacketBuilder.Build(
            "how to verify DemoDotNet",
            ctx,
            enableLightweightRag: true,
            extraProjectChunks: secretChunks);
        Assert.DoesNotContain(projPkt.RetrievedSnippets, s => s.SourceId.Contains(".env", StringComparison.OrdinalIgnoreCase));
    }

    // 10. VRAM-aware resource safety gating (RAM, commit, VRAM, unknown telemetry, live DXGI snapshot)
    [Fact]
    public void T10_VramAwareResourceSafety_FailsSafeWhenUnsafeOrUnknown_AndReadsLiveDxgi()
    {
        WorkstationContextSnapshot ctx = MakeDotNetContext();
        AssistantResponse det = DeterministicWorkCtlAdvisor.Answer("explain why this architecture has a race condition", ctx);
        var settings = new AssistantSettings
        {
            Mode = "DeterministicWithLocalAiExplanation",
            RoutingMode = "AutoResourceAware",
            ModelName = "qwen3:1.7b",
            DeeperModelName = "qwen3:4b"
        };

        // 1. Live host snapshot must succeed cleanly without throwing
        HostResourceSnapshot liveSnap = SystemResourceProbe.TryCaptureSnapshot();
        Assert.True(liveSnap.AvailablePhysicalRamMb is null or > 0);
        if (liveSnap.TelemetryReliable)
        {
            Assert.NotNull(liveSnap.GpuBudgetMb);
            Assert.NotNull(liveSnap.GpuAvailableVramMb);
            Assert.True(liveSnap.GpuBudgetMb >= liveSnap.GpuAvailableVramMb);
        }

        // 2. Low VRAM (< 3300 MB) -> downgraded to Lightweight even if RAM is plentiful
        var lowVramSnap = new HostResourceSnapshot(8000, 16000, 12000, 3400, 1000, 2400, "RTX 2050", "DXGI", true);
        AssistantRoutingDecision lowVramDec = AssistantModelRouter.Route("explain why this architecture has a race condition", det, settings, true, resourceSnapshot: lowVramSnap);
        Assert.Equal(AssistantRoutingTier.Lightweight, lowVramDec.Tier);
        Assert.Equal("DowngradedToLightweightUnderVramPressure", lowVramDec.Reason);

        // 3. Unknown/unreliable GPU telemetry -> fail-safe downgrade to Lightweight
        var unknownVramSnap = new HostResourceSnapshot(8000, 16000, 12000, null, null, null, null, "Win32Only", false);
        AssistantRoutingDecision unknownVramDec = AssistantModelRouter.Route("explain why this architecture has a race condition", det, settings, true, resourceSnapshot: unknownVramSnap);
        Assert.Equal(AssistantRoutingTier.Lightweight, unknownVramDec.Tier);
        Assert.Equal("DowngradedToLightweightVramUnknown", unknownVramDec.Reason);

        // 4. Verified ample RAM + commit + VRAM -> escalates to DeeperReasoning
        var ampleSnap = new HostResourceSnapshot(10000, 16000, 14000, 8000, 1000, 7000, "RTX 4070", "DXGI", true);
        AssistantRoutingDecision ampleDec = AssistantModelRouter.Route("explain why this architecture has a race condition", det, settings, true, resourceSnapshot: ampleSnap);
        Assert.Equal(AssistantRoutingTier.DeeperReasoning, ampleDec.Tier);
        Assert.Equal("qwen3:4b", ampleDec.SelectedModel);
    }

    // 11. LocalAiRuntimeClient captures actual Ollama token counts & tok/s
    [Fact]
    public async Task T11_LocalAiRuntimeClient_CapturesBackendTokenCountsAndThroughput()
    {
        const string ollamaJson = """{"message":{"role":"assistant","content":"{\"answer\":\"ok\",\"suggested_command\":null,\"risk\":\"Info\",\"explanation\":\"ok\"}"},"done":true,"prompt_eval_count":142,"eval_count":28,"eval_duration":500000000}""";
        using var http = new HttpClient(new FakeHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ollamaJson, Encoding.UTF8, "application/json")
            }));
        using var client = new LocalAiRuntimeClient("http://127.0.0.1:11434/api/chat", "qwen3:1.7b", enableStreaming: false, httpClient: http);

        LocalLlmCallResult res = await client.GenerateStructuredAsync("sys", "user", new LocalLlmRequestOptions(Stream: false), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(res.Succeeded);
        Assert.Equal(142, res.PromptTokens);
        Assert.Equal(28, res.CompletionTokens);
        Assert.Equal(56.0, res.TokensPerSecond);
    }
}
