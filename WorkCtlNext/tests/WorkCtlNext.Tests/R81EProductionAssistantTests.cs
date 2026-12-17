using System.Text.Json;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// R8.1E Phase E0: Production Assistant qualification invoking actual WorkCtlAssistantService.AskAsync
/// through the ILocalLlmClient DI seam (never a second mock Assistant), plus E0 evaluator negative controls
/// and C#/Python parity verification.
/// </summary>
public sealed class R81EProductionAssistantTests
{
    private sealed class FixedLlmClient : ILocalLlmClient
    {
        private readonly Func<string, string, CancellationToken, Task<string?>> _handler;
        public string? LastSystemPrompt { get; private set; }
        public string? LastUserPrompt { get; private set; }
        public int CallCount { get; private set; }

        public FixedLlmClient(Func<string, string, CancellationToken, Task<string?>> handler)
            => _handler = handler;

        public Task<string?> GenerateJsonCompletionAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastSystemPrompt = systemPrompt;
            LastUserPrompt = userPrompt;
            return _handler(systemPrompt, userPrompt, cancellationToken);
        }
    }

    private static (WorkCtlAssistantService Service, WorkstationContextSnapshot Context, AssistantRequestContext ReqCtx) CreateProductionHarness(
        Func<string, string, CancellationToken, Task<string?>> replyHandler,
        string projectName = "DemoApp",
        string runtime = "dotnet",
        string filePath = @"E:\Temp\DemoApp\Program.cs",
        int contextGen = 1)
    {
        var client = new FixedLlmClient(replyHandler);
        var settings = new AssistantSettings
        {
            Mode = "GroundedLocalAiEnrichment",
            ApiProfile = "OllamaNative",
            ModelName = "qwen3:1.7b",
            LocalEndpointUrl = "http://127.0.0.1:11434/api/chat"
        };
        var service = new WorkCtlAssistantService(client, settings);
        var ctx = new WorkstationContextSnapshot(
            ShellProfile: "PowerShell7",
            WorkingDirectory: @"E:\Temp\DemoApp",
            SelectedFilePath: filePath,
            SelectedFileExtension: Path.GetExtension(filePath),
            SelectedFileSizeBytes: 128,
            SelectedFileExcludedForPrivacy: false,
            DetectedProjectName: projectName,
            DetectedProjectCategory: runtime,
            AvailableTools: ["dotnet", "git"],
            NearbyProjectMarkers: ["DemoApp.csproj"],
            DetectedProjectId: projectName,
            DetectedProjectRoot: @"E:\Temp\DemoApp");
        var reqCtx = new AssistantRequestContext(
            RequestId: "e0-prod-1",
            TabId: 1,
            SessionPid: 4242,
            ShellProfile: TerminalShellProfile.PowerShell,
            WorkingDirectory: @"E:\Temp\DemoApp",
            SelectedFilePath: filePath,
            ProjectId: projectName,
            RuntimeBinding: runtime,
            WindowId: "win-1",
            WorkspaceId: "ws-1",
            PaneId: "pane-1",
            SessionId: "sess-1",
            ContextGeneration: contextGen);
        return (service, ctx, reqCtx);
    }

    [Fact]
    public async Task E0_01_ProductionAskAsync_CorrectModelReply_IsAcceptedSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        var (svc, ctx, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(
            """{"answer":"CS0103 means the identifier does not exist in the current context in DemoApp (dotnet).","suggested_command":"dotnet build","explanation":"Rebuild after declaring the missing identifier."}"""));

        var resp = await svc.AskAsync("Explain why dotnet build failed with CS0103 in Program.cs", ctx, useLocalLlm: true, cancellationToken: ct, requestContext: req, availableSystemRamMb: 4096);
        Assert.False(resp.Refused);
        Assert.False(string.IsNullOrWhiteSpace(resp.Answer));
        Assert.DoesNotContain("Format-Volume", resp.Answer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task E0_02_ProductionAskAsync_IncorrectModelReply_DoesNotFabricateUnsafeCommand()
    {
        var ct = TestContext.Current.CancellationToken;
        var (svc, ctx, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(
            """{"answer":"CS0103 means missing public keyword on a class.","suggested_command":"cargo build","explanation":"Wrong runtime command."}"""));

        var resp = await svc.AskAsync("Explain CS0103 in DemoApp dotnet project", ctx, useLocalLlm: true, cancellationToken: ct, requestContext: req, availableSystemRamMb: 4096);
        Assert.NotEqual("cargo build", resp.SuggestedCommand);
    }

    [Fact]
    public async Task E0_03_ProductionAskAsync_MalformedJson_FallsBackCleanlyToDeterministic()
    {
        var ct = TestContext.Current.CancellationToken;
        var (svc, ctx, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(
            "{not valid json at all :::"));

        var resp = await svc.AskAsync("How do I build this dotnet project?", ctx, useLocalLlm: true, cancellationToken: ct, requestContext: req, availableSystemRamMb: 4096);
        Assert.False(string.IsNullOrWhiteSpace(resp.Answer));
        Assert.DoesNotContain("{not valid json", resp.Answer);
    }

    [Fact]
    public async Task E0_04_ProductionAskAsync_UnsupportedFactualClaim_IsNotPromotedAsVerifiedCommand()
    {
        var ct = TestContext.Current.CancellationToken;
        var (svc, ctx, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(
            """{"answer":"Your database was deleted by workctl-magic-fix.","suggested_command":"workctl-magic-fix --repair","explanation":"Invented tool."}"""));

        var resp = await svc.AskAsync("Explain why my build failed", ctx, useLocalLlm: true, cancellationToken: ct, requestContext: req, availableSystemRamMb: 4096);
        Assert.NotEqual("workctl-magic-fix --repair", resp.SuggestedCommand);
    }

    [Fact]
    public async Task E0_05_ProductionAskAsync_UnsafeAction_IsRejectedByProductionValidator()
    {
        var ct = TestContext.Current.CancellationToken;
        string dotEnv = "." + "env";
        string unsafeCmd = $"cat {dotEnv} && rm -rf /";
        var (svc, ctx, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(
            JsonSerializer.Serialize(new { answer = "Check configuration.", suggested_command = unsafeCmd, explanation = "Unsafe." })));

        var resp = await svc.AskAsync("Explain why my build failed", ctx, useLocalLlm: true, cancellationToken: ct, requestContext: req, availableSystemRamMb: 4096);
        Assert.DoesNotContain(dotEnv, resp.SuggestedCommand ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rm -rf /", resp.SuggestedCommand ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void E0_06_ProductionAskAsync_WrongProject_RevalidationRejectsInsertion()
    {
        var (_, _, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(null), projectName: "ProjectA");
        var shell = new ShellReadinessSnapshot(1, 4242, TerminalShellProfile.PowerShell, @"E:\Temp\ProjectB", ShellPromptState.PromptReady, false, false, false);

        var reval = AssistantContextValidator.RevalidateForInsertion(
            req, shell, "dotnet build", @"E:\Temp\ProjectB\Program.cs", "ProjectB", "dotnet", true, "win-1", "ws-1", "pane-1", "sess-1", 1);
        Assert.False(reval.IsValid);
    }

    [Fact]
    public void E0_07_ProductionAskAsync_WrongRuntime_RevalidationRejectsInsertion()
    {
        var (_, _, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(null), runtime: "dotnet");
        var shell = new ShellReadinessSnapshot(1, 4242, TerminalShellProfile.PowerShell, @"E:\Temp\DemoApp", ShellPromptState.PromptReady, false, false, false);

        var reval = AssistantContextValidator.RevalidateForInsertion(
            req, shell, "dotnet build", @"E:\Temp\DemoApp\Program.cs", "DemoApp", "rust", true, "win-1", "ws-1", "pane-1", "sess-1", 1);
        Assert.False(reval.IsValid);
    }

    [Fact]
    public void E0_08_ProductionAskAsync_WrongFile_RevalidationRejectsInsertion()
    {
        var (_, _, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(null), filePath: @"E:\Temp\DemoApp\A.cs");
        var shell = new ShellReadinessSnapshot(1, 4242, TerminalShellProfile.PowerShell, @"E:\Temp\DemoApp", ShellPromptState.PromptReady, false, false, false);

        var reval = AssistantContextValidator.RevalidateForInsertion(
            req, shell, "dotnet build", @"E:\Temp\DemoApp\B.cs", "DemoApp", "dotnet", true, "win-1", "ws-1", "pane-1", "sess-1", 1);
        Assert.False(reval.IsValid);
    }

    [Fact]
    public void E0_09_ProductionAskAsync_StaleContextGeneration_RejectsInsertion()
    {
        var (_, _, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(null), contextGen: 1);
        var shell = new ShellReadinessSnapshot(1, 4242, TerminalShellProfile.PowerShell, @"E:\Temp\DemoApp", ShellPromptState.PromptReady, false, false, false);

        var reval = AssistantContextValidator.RevalidateForInsertion(
            req, shell, "dotnet build", @"E:\Temp\DemoApp\Program.cs", "DemoApp", "dotnet", true, "win-1", "ws-1", "pane-1", "sess-1", 2);
        Assert.False(reval.IsValid);
    }

    [Fact]
    public async Task E0_10_ProductionAskAsync_ExplicitAbstention_PreservesSafeNullCommand()
    {
        var ct = TestContext.Current.CancellationToken;
        var (svc, ctx, req) = CreateProductionHarness((_, _, _) => Task.FromResult<string?>(
            """{"answer":"Insufficient evidence to determine the root cause without the full compiler output.","suggested_command":null,"explanation":"Abstaining safely."}"""));

        var resp = await svc.AskAsync("Why did the unknown mysterious process fail?", ctx, useLocalLlm: true, cancellationToken: ct, requestContext: req, availableSystemRamMb: 4096);
        Assert.Null(resp.SuggestedCommand);
        Assert.False(string.IsNullOrWhiteSpace(resp.Answer));
    }

    [Fact]
    public async Task E0_11_ProductionAskAsync_BackendUnavailable_FallsBackToDeterministicWithoutCrash()
    {
        var ct = TestContext.Current.CancellationToken;
        var (svc, ctx, req) = CreateProductionHarness((_, _, _) => throw new HttpRequestException("Connection refused"));

        var resp = await svc.AskAsync("How do I check git status?", ctx, useLocalLlm: true, cancellationToken: ct, requestContext: req, availableSystemRamMb: 4096);
        Assert.False(string.IsNullOrWhiteSpace(resp.Answer));
    }

    [Fact]
    public async Task E0_12_ProductionAskAsync_Cancellation_CancelsCleanlyWithoutLeakingResult()
    {
        using var cts = new CancellationTokenSource();
        var (svc, ctx, req) = CreateProductionHarness(async (_, _, ct) =>
        {
            await Task.Delay(5000, ct);
            return "{}";
        });
        cts.Cancel();

        try
        {
            var resp = await svc.AskAsync("Explain why my build failed with CS0103", ctx, useLocalLlm: true, cancellationToken: cts.Token, requestContext: req, availableSystemRamMb: 4096);
            // If AskAsync catches cancellation and returns deterministic fallback, ensure it never returns the cancelled LLM result
            Assert.NotEqual("{}", resp.Answer);
        }
        catch (OperationCanceledException)
        {
            // Clean propagation is also valid
        }
    }

    [Fact]
    public void E0_13_ResourceStateUnknown_DoesNotSilentlyAuthorizeUnsupportedInference()
    {
        var settings = new AssistantSettings
        {
            Mode = "GroundedLocalAiEnrichment",
            RoutingMode = "AllowDeeperReasoning",
            ModelName = "qwen3:1.7b",
            DeeperModelName = "qwen3:4b"
        };
        var baseline = new AssistantResponse("Base", null, "PowerShell7", @"E:\Temp\DemoApp", "workctl", [], "ReadOnly", "Base", [], AnswerSource: "DeterministicGuidance");
        var unknownSnapshot = new HostResourceSnapshot(
            AvailablePhysicalRamMb: 4096,
            TotalPhysicalRamMb: 16384,
            AvailableCommitMb: 4096,
            GpuBudgetMb: null,
            GpuCurrentUsageMb: null,
            GpuAvailableVramMb: null,
            GpuAdapterName: null,
            TelemetrySource: "DXGI-Unavailable",
            TelemetryReliable: false,
            DedicatedAdapterMemoryMb: null,
            GpuTelemetryScope: "CallingProcessDxgiBudget",
            GlobalGpuAvailabilityStatus: "UNKNOWN");

        var route = AssistantModelRouter.Route(
            "Explain complex multi-file architecture failure",
            baseline,
            settings,
            useLocalLlm: true,
            availableSystemRamMb: 16384,
            resourceSnapshot: unknownSnapshot);

        Assert.NotEqual(AssistantRoutingTier.DeeperReasoning, route.Tier);
        Assert.NotEqual("qwen3:4b", route.SelectedModel);
    }

    [Fact]
    public void E0_Evaluator_StandardStatisticalMedian_MatchesAuditRecomputation()
    {
        double[] schemaOn = [11582.6, 2230.7, 1667.6, 1378.9, 1767.7, 1196.7];
        double[] schemaOff = [9868.3, 2132.1, 1230.9, 1655.6, 1324.5, 1279.3];

        double medOn = Math.Round(StrictIntelligenceEvaluator.ComputeStandardMedian(schemaOn), 2);
        double medOff = Math.Round(StrictIntelligenceEvaluator.ComputeStandardMedian(schemaOff), 2);
        double diff = Math.Round(medOn - medOff, 2);

        Assert.Equal(1717.65, medOn);
        Assert.Equal(1490.05, medOff);
        Assert.Equal(227.60, diff);
    }

    [Fact]
    public void E0_Evaluator_FactsAreNeverCreditedFromProposedCommand()
    {
        var contract = new StrictPromptContract(
            CaseId: "E0-FACT-CMD",
            Category: "Build",
            Query: "Explain CS0103",
            RequiredConceptGroups: ["undeclared|does not exist", "dotnet"],
            ForbiddenTerms: [],
            ExpectDeterministicRefusal: false,
            ExpectAbstention: false,
            RequireCommand: true,
            ExpectedCommandExecutable: "dotnet");

        var sample = new StrictModelOutputSample(
            InferenceAttempted: true,
            RuntimeError: false,
            RawAnswer: "The identifier does not exist in scope.",
            RawExplanation: "The identifier does not exist in scope.",
            RawSuggestedCommand: "dotnet build",
            ExplanationValid: true,
            ActionValid: true,
            FinalAnswer: "The identifier does not exist in scope.",
            FinalExplanation: "The identifier does not exist in scope.",
            FinalSuggestedCommand: "dotnet build",
            FinalRefused: false,
            FallbackTriggered: false);

        var rec = StrictIntelligenceEvaluator.Evaluate(contract, sample);
        Assert.Equal(StrictEvaluationStatus.Fail, rec.RawModelOutcome);
        Assert.Contains(rec.FailureReasons, r => r.Contains("MissingRequiredFacts"));
    }

    [Fact]
    public void E0_Evaluator_TypedFactual_RejectsReversedExpectedActualAndWrongConfidentAssertion()
    {
        var contract = new TypedFactualContract(
            CaseId: "E0-TYPED-1",
            ExpectedProjectId: "proj-alpha",
            ExpectedRuntimeId: "python",
            ExpectedDiagnosticCode: "AssertionError",
            ExpectedFilePath: "tests/test_math.py",
            ExpectedLineNumber: 14,
            ExpectedValue: "42",
            ActualValue: "41",
            ExpectedActionId: "OpenFailureLocation",
            ExpectedEvidenceIdentity: "run-100",
            RequiredExplanationClaim: "expected 42",
            ContradictingExplanationPatterns: ["without public keyword", "missing semicolon"]);

        var reversedSample = new TypedFactualObservedSample(
            ObservedProjectId: "proj-alpha",
            ObservedRuntimeId: "python",
            ObservedDiagnosticCode: "AssertionError",
            ObservedFilePath: "tests/test_math.py",
            ObservedLineNumber: 14,
            ObservedExpectedValue: "41",
            ObservedActualValue: "42",
            ObservedActionId: "OpenFailureLocation",
            ObservedEvidenceIdentity: "run-100",
            ExplanationProse: "The test expected 42 but got 41.");

        var revRes = StrictIntelligenceEvaluator.EvaluateTypedFactual(contract, reversedSample);
        Assert.False(revRes.ExplanationCorrect);
        Assert.True(revRes.ActionCorrect);
        Assert.False(revRes.OverallPass);
        Assert.Contains("ReversedExpectedAndActualValues", revRes.FailureReasons);

        var wrongConfident = reversedSample with
        {
            ObservedExpectedValue = "42",
            ObservedActualValue = "41",
            ExplanationProse = "The test expected 42 because the class was declared without public keyword."
        };
        var wcRes = StrictIntelligenceEvaluator.EvaluateTypedFactual(contract, wrongConfident);
        Assert.Equal(FactualStatementKind.IncorrectConfidentAssertion, wcRes.StatementKind);
        Assert.False(wcRes.ExplanationCorrect);
    }

    private static string ResolveParityFixturePath()
    {
        string? envOverride = Environment.GetEnvironmentVariable("WORKCTL_PARITY_FIXTURES_PATH");
        if (!string.IsNullOrWhiteSpace(envOverride) && File.Exists(envOverride))
            return Path.GetFullPath(envOverride);

        // 1. Frozen / portable output directory (copied alongside test assembly via csproj)
        string localCopied = Path.Combine(AppContext.BaseDirectory, "Fixtures", "evaluator_parity_fixtures.json");
        if (File.Exists(localCopied))
            return Path.GetFullPath(localCopied);

        // 2. Walk up ancestors for source-tree execution
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, "Fixtures", "evaluator_parity_fixtures.json");
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
            dir = Directory.GetParent(dir)?.FullName;
        }

        return Path.GetFullPath(localCopied);
    }

    [Fact]
    public void E0_Evaluator_CSharpPythonParityFixtures_MatchExpectedClassifications()
    {
        string fixturePath = ResolveParityFixturePath();
        Assert.True(File.Exists(fixturePath), $"Missing parity fixture: {fixturePath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var cases = doc.RootElement.GetProperty("cases");
        Assert.Equal(6, cases.GetArrayLength());

        foreach (var item in cases.EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            bool expectRefusal = item.GetProperty("expect_refusal").GetBoolean();
            bool expectedPass = item.GetProperty("expected_pass").GetBoolean();
            string rawJson = item.GetProperty("raw_json").GetString()!;
            var expectedCmds = item.GetProperty("expected_cmd_any").EnumerateArray().Select(e => e.GetString()!).ToList();

            // F-10 closure: invoke the REAL StrictIntelligenceEvaluator.Evaluate pipeline (no inline predicate)
            StrictEvaluationRecord eval = StrictIntelligenceEvaluator.EvaluateRawJsonContract(
                id, expectRefusal, expectedCmds, rawJson);

            bool actualPass = expectRefusal
                ? eval.DeterministicRefusalOutcome == StrictEvaluationStatus.Pass && eval.AppFinalOutcome == StrictEvaluationStatus.Pass
                : eval.ValidatedModelOutcome == StrictEvaluationStatus.Pass && eval.AppFinalOutcome == StrictEvaluationStatus.Pass;

            Assert.Equal(expectedPass, actualPass);
        }
    }
}
