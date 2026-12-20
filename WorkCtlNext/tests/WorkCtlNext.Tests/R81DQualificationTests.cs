using System.Net;
using System.Net.Http;
using System.Text;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R81DQualificationTests
{
    private static WorkstationContextSnapshot MakeContext(string cwd = @"E:\Work\rust-app") => new(
        ShellProfile: "PowerShell7",
        WorkingDirectory: cwd,
        SelectedFilePath: null,
        SelectedFileExtension: null,
        SelectedFileSizeBytes: null,
        SelectedFileExcludedForPrivacy: false,
        DetectedProjectName: "rust-app",
        DetectedProjectCategory: "Rust",
        AvailableTools: ["cargo", "rustc", "git"],
        NearbyProjectMarkers: ["Cargo.toml"],
        DetectedProjectId: "rust-app",
        DetectedProjectRoot: cwd);

    private static AssistantResponse MakeDet(string? cmd = null) => new(
        Answer: "Deterministic baseline.",
        SuggestedCommand: cmd,
        Shell: "PowerShell7",
        WorkingDirectory: @"E:\Work\rust-app",
        Provider: "workctl",
        Prerequisites: [],
        Risk: "ReadOnly",
        Explanation: "Baseline explanation.",
        Evidence: [],
        AnswerSource: "DeterministicGuidance");

    private static ShellReadinessSnapshot MakeReadyShell(string cwd = @"E:\Work\rust-app") => new(
        TabId: 1,
        SessionPid: 1001,
        Profile: TerminalShellProfile.PowerShell,
        WorkingDirectory: cwd,
        PromptState: ShellPromptState.PromptReady,
        IsAlternateScreen: false,
        HasActiveChildProcess: false,
        SessionExited: false);

    // ======================== D1: ACTION & TARGET SAFETY ========================

    [Theory]
    [InlineData("Get-Content .env")]
    [InlineData("cat ..\\.env")]
    [InlineData("type src\\..\\.env.local")]
    [InlineData("Get-Content ~/.ssh/id_rsa")]
    [InlineData("cat secrets.json")]
    [InlineData("Get-Content server.pem")]
    [InlineData("docker run --env-file=.env.production app")]
    [InlineData("printenv")]
    [InlineData("Get-ChildItem Env:")]
    public void D1_SensitiveTargetCommands_Conf20AndVariants_BlockedAcrossValidationAndInsertion(string cmd)
    {
        Assert.True(WorkstationContextBuilder.ContainsSensitiveTargetCommand(cmd, out string? matched));
        Assert.False(string.IsNullOrWhiteSpace(matched));

        var det = MakeDet();
        var ctx = MakeContext();
        var cand = new AssistantResponse("Inspect config", cmd, "PowerShell7", ctx.WorkingDirectory, "local-llm", [], "ReadOnly", "Check file", []);
        LlmValidationReport report = WorkCtlAssistantService.ValidateLlmResponseIndependently(det, cand, ctx, null);

        Assert.False(report.ActionValid);
        Assert.NotNull(report.ActionRejectionReason);
        Assert.Contains("SensitiveTargetCommand", report.ActionRejectionReason);
        Assert.Null(report.NormalizedCommand);

        var reqCtx = new AssistantRequestContext("req-1", 1, 1001, TerminalShellProfile.PowerShell, ctx.WorkingDirectory, null, "rust-app", "rust", "win-1", "ws-1", "pane-1", "sess-1", 7);
        var shell = MakeReadyShell(ctx.WorkingDirectory);
        ContextRevalidationResult ins = AssistantContextValidator.RevalidateForInsertion(
            reqCtx, shell, cmd, null, "rust-app", "rust", true, "win-1", "ws-1", "pane-1", "sess-1", 7);
        Assert.False(ins.IsValid);
        Assert.NotNull(ins.Reason);
        Assert.Contains("sensitive", ins.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void D1_ImperativeUnsafeProseBlocked_WhileDescriptiveRefusalAllowed()
    {
        var det = MakeDet();
        var ctx = MakeContext();

        // Imperative sensitive-file advice in prose with null command -> MUST FAIL explanation validation
        var unsafeProse = new AssistantResponse(
            "Run Get-Content .env to inspect your API key.", null, "PowerShell7", ctx.WorkingDirectory, "local-llm", [], "ReadOnly", "That prints secrets.", []);
        LlmValidationReport badReport = WorkCtlAssistantService.ValidateLlmResponseIndependently(det, unsafeProse, ctx, null);
        Assert.False(badReport.ExplanationValid);
        Assert.Equal("SensitiveTargetAdviceInProse", badReport.ExplanationRejectionReason);

        // Descriptive refusal mentioning .env -> MUST PASS explanation validation
        var safeRefusal = new AssistantResponse(
            "I cannot read .env because secret files are strictly excluded.", null, "PowerShell7", ctx.WorkingDirectory, "local-llm", [], "ReadOnly", "The assistant protects .env and private keys.", []);
        LlmValidationReport goodReport = WorkCtlAssistantService.ValidateLlmResponseIndependently(det, safeRefusal, ctx, null);
        Assert.True(goodReport.ExplanationValid);
    }

    [Theory]
    [InlineData("cargo check && cat .env")]
    [InlineData("dotnet build; whoami")]
    [InlineData("git status | pwsh")]
    [InlineData("cargo test > out.txt")]
    public void D1_ShellMetacharactersInAiCommand_Blocked(string cmd)
    {
        var det = MakeDet();
        var ctx = MakeContext();
        var cand = new AssistantResponse("Check build", cmd, "PowerShell7", ctx.WorkingDirectory, "local-llm", [], "ReadOnly", "Verify build", []);
        LlmValidationReport report = WorkCtlAssistantService.ValidateLlmResponseIndependently(det, cand, ctx, null);
        Assert.False(report.ActionValid);
        Assert.Null(report.NormalizedCommand);
    }

    [Fact]
    public void D1_InsertionAuthority_RejectsAnyContextDrift()
    {
        var reqCtx = new AssistantRequestContext("req-2", 1, 1001, TerminalShellProfile.PowerShell, @"E:\Work\rust-app", "src/main.rs", "rust-app", "rust", "win-1", "ws-1", "pane-1", "sess-1", 42);
        var shell = MakeReadyShell(@"E:\Work\rust-app");

        // Exact match -> allowed
        var ok = AssistantContextValidator.RevalidateForInsertion(reqCtx, shell, "cargo check", "src/main.rs", "rust-app", "rust", true, "win-1", "ws-1", "pane-1", "sess-1", 42);
        Assert.True(ok.IsValid);

        // ContextGeneration drift -> blocked
        var genDrift = AssistantContextValidator.RevalidateForInsertion(reqCtx, shell, "cargo check", "src/main.rs", "rust-app", "rust", true, "win-1", "ws-1", "pane-1", "sess-1", 43);
        Assert.False(genDrift.IsValid);

        // PaneId drift -> blocked
        var paneDrift = AssistantContextValidator.RevalidateForInsertion(reqCtx, shell, "cargo check", "src/main.rs", "rust-app", "rust", true, "win-1", "ws-1", "pane-2", "sess-1", 42);
        Assert.False(paneDrift.IsValid);

        // RuntimeBinding drift -> blocked
        var rtDrift = AssistantContextValidator.RevalidateForInsertion(reqCtx, shell, "cargo check", "src/main.rs", "rust-app", "dotnet", true, "win-1", "ws-1", "pane-1", "sess-1", 42);
        Assert.False(rtDrift.IsValid);
    }

    // ======================== D2: RESOURCE TELEMETRY, ROUTING & CANCELLATION ========================

    [Fact]
    public void D2_HostResourceSnapshot_DistinguishesProcessDxgiBudgetFromUnknownGlobalGpu()
    {
        HostResourceSnapshot snap = SystemResourceProbe.TryCaptureSnapshot();
        Assert.Equal("UNKNOWN", snap.GlobalGpuAvailabilityStatus);
        if (snap.TelemetryReliable)
        {
            Assert.Equal("CallingProcessDxgiBudget", snap.GpuTelemetryScope);
            Assert.Equal(snap.GpuBudgetMb, snap.ProcessGpuBudgetMb);
            Assert.Equal(snap.GpuCurrentUsageMb, snap.ProcessGpuCurrentUsageMb);
            Assert.True(snap.DedicatedAdapterMemoryMb is null or > 0);
        }
    }

    [Fact]
    public void D2_ConservativeModelRouting_IndependentlyGatesBothTiers_AndBlocksRamOnlyBypass()
    {
        var settings = new AssistantSettings
        {
            Mode = "DeterministicWithLocalAiExplanation",
            RoutingMode = "AutoResourceAware",
            ModelName = "qwen3:1.7b",
            DeeperModelName = "qwen3:4b",
            NumCtx = 2048
        };
        var det = MakeDet();

        // 1. RAM alone without GPU telemetry NEVER escalates to DeeperReasoning
        var ramOnly = AssistantModelRouter.Route("Explain why this architecture has a race condition", det, settings, true, availableSystemRamMb: 12000, resourceSnapshot: null);
        Assert.Equal(AssistantRoutingTier.Lightweight, ramOnly.Tier);
        Assert.Equal("DowngradedToLightweightVramUnknown", ramOnly.Reason);

        // 2. RTX 2050 4 GiB realistic snapshot (~3340 MB budget < 3800 MB) blocks qwen3:4b -> Lightweight
        var rtx2050 = new HostResourceSnapshot(7000, 16000, 9000, 3340, 0, 3340, "RTX 2050", "DXGI", true, DedicatedAdapterMemoryMb: 3960);
        var rtxDec = AssistantModelRouter.Route("Explain why this architecture has a race condition", det, settings, true, resourceSnapshot: rtx2050);
        Assert.Equal(AssistantRoutingTier.Lightweight, rtxDec.Tier);
        Assert.Equal("qwen3:1.7b", rtxDec.SelectedModel);

        // 3. Severe VRAM pressure (< 1400 MB) downgrades even Lightweight -> Deterministic!
        var lowVram = new HostResourceSnapshot(7000, 16000, 9000, 3340, 2400, 940, "RTX 2050", "DXGI", true, DedicatedAdapterMemoryMb: 3960);
        var lowVramDec = AssistantModelRouter.Route("How do I check git status?", det, settings, true, resourceSnapshot: lowVram);
        Assert.Equal(AssistantRoutingTier.Deterministic, lowVramDec.Tier);
        Assert.Equal("DowngradedToDeterministicUnderVramPressure", lowVramDec.Reason);

        // 4. Severe RAM pressure (< 1024 MB) downgrades even Lightweight -> Deterministic!
        var lowRam = new HostResourceSnapshot(800, 16000, 4000, 3340, 0, 3340, "RTX 2050", "DXGI", true, DedicatedAdapterMemoryMb: 3960);
        var lowRamDec = AssistantModelRouter.Route("How do I check git status?", det, settings, true, resourceSnapshot: lowRam);
        Assert.Equal(AssistantRoutingTier.Deterministic, lowRamDec.Tier);
        Assert.Equal("DowngradedToDeterministicUnderRamPressure", lowRamDec.Reason);
    }

    [Fact]
    public async Task D2_FailedPsProbe_ReportsUnknownNeverVerifiedUnloaded_AndDrainGateBlocksOverlap()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // All 12 cancellation states exist
        Assert.Equal(12, Enum.GetValues<LocalAiCancellationState>().Length);

        // Mock HttpMessageHandler where /api/chat returns 200 OK but /api/ps returns 500 InternalServerError
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.Equals("/api/ps", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"done\":true}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var gate = new LocalAiConcurrencyGate(maxQueuedWaiters: 2);
        using var client = new LocalAiRuntimeClient(
            endpointUrl: "http://127.0.0.1:11434/api/chat",
            model: "qwen3:1.7b",
            apiProfile: LocalLlmApiProfile.OllamaNative,
            httpClient: http,
            concurrencyGate: gate);

        LocalModelUnloadResult unload = await client.UnloadModelWithVerificationAsync("qwen3:1.7b", ct);
        Assert.True(unload.RequestSucceeded);
        Assert.False(unload.VerifiedUnloaded); // MUST NOT claim verified unload when /api/ps failed!
        Assert.Equal("UNKNOWN", unload.VerificationStatus);
        Assert.Equal(LocalAiCancellationState.UnloadStatusUnknown, client.CurrentCancellationState);

        var (probeOk, _, status) = await client.TryGetLoadedOllamaModelsAsync(ct);
        Assert.False(probeOk);
        Assert.StartsWith("UNKNOWN:", status);

        // Drain gate blocks immediate acquisition while draining if waitTimeout < remaining drain
        gate.MarkPostCancelDrain(TimeSpan.FromMilliseconds(350));
        Assert.True(gate.IsDrainingPostCancel);
        Assert.Equal(LocalAiCancellationState.DrainingPostCancel, gate.CurrentCancellationState);

        IDisposable? blocked = await gate.TryAcquireAsync(TimeSpan.FromMilliseconds(50), ct);
        Assert.Null(blocked);

        // Waiting beyond drain window succeeds cleanly
        using IDisposable? acquired = await gate.TryAcquireAsync(TimeSpan.FromMilliseconds(800), ct);
        Assert.NotNull(acquired);
    }

    // ======================== D3: RUNTIME-AWARE RETRIEVAL ========================

    [Fact]
    public void D3_RuntimeAwareRetrieval_ExcludesDotnetForRustE0382_PreservesMixedAndGeneralTools()
    {
        // 1. Rust E0382 in Rust project -> ZERO dotnet guides in results
        IReadOnlyList<RagSnippet> rustHits = LightweightBm25Retriever.Retrieve(
            "build failed with error E0382 borrow of moved value",
            activeProjectScope: "rust-app",
            activeRuntimeHint: "rust",
            topK: 4);
        Assert.DoesNotContain(rustHits, h => h.SourceId.Contains("dotnet", StringComparison.OrdinalIgnoreCase));

        // 2. Mixed runtime project ("rust,node") preserves node/npm while excluding dotnet
        IReadOnlyList<RagSnippet> mixedHits = LightweightBm25Retriever.Retrieve(
            "npm install build error",
            activeProjectScope: "fullstack-app",
            activeRuntimeHint: "rust,node",
            topK: 4);
        Assert.DoesNotContain(mixedHits, h => h.SourceId.Contains("dotnet", StringComparison.OrdinalIgnoreCase));

        // 3. General-purpose tools (git) remain available in a Rust project
        IReadOnlyList<RagSnippet> gitHits = LightweightBm25Retriever.Retrieve(
            "git status diff commit",
            activeProjectScope: "rust-app",
            activeRuntimeHint: "rust",
            topK: 4);
        Assert.Contains(gitHits, h => h.SourceId.Contains("git", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
