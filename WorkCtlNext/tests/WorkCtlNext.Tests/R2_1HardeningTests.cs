using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspace;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R2_1HardeningTests : IDisposable
{
    private readonly string _tempRoot;

    public R2_1HardeningTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"workctl_r21_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private sealed class StubLocalLlmClient : ILocalLlmClient
    {
        private readonly string? _response;
        private readonly bool _throwError;

        public StubLocalLlmClient(string? response, bool throwError = false)
        {
            _response = response;
            _throwError = throwError;
        }

        public Task<string?> GenerateJsonCompletionAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            if (_throwError)
                throw new InvalidOperationException("Simulated local LLM failure");
            return Task.FromResult(_response);
        }
    }

    // =========================================================================
    // 1. Modal Keyboard Isolation Tests (Phase 4)
    // =========================================================================

    [Fact]
    public void ModalKeyboardPolicy_AllowsUnmodifiedDialogControls_AndOsSystemCommands()
    {
        Assert.Equal(ModalKeyAction.CancelDialog, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Escape, ctrl: false, alt: false, shift: false));
        Assert.Equal(ModalKeyAction.AllowDialogNavigation, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Tab, ctrl: false, alt: false, shift: false));
        Assert.Equal(ModalKeyAction.AllowDialogNavigation, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Tab, ctrl: false, alt: false, shift: true));
        Assert.Equal(ModalKeyAction.AllowDialogActivation, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Enter, ctrl: false, alt: false, shift: false));
        Assert.Equal(ModalKeyAction.AllowDialogActivation, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Space, ctrl: false, alt: false, shift: false));

        // Legitimate Windows OS commands remain allowed without triggering app shortcuts
        Assert.Equal(ModalKeyAction.AllowSystemCommand, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Space, ctrl: false, alt: true, shift: false));
        Assert.Equal(ModalKeyAction.AllowSystemCommand, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Tab, ctrl: false, alt: true, shift: false));
        Assert.Equal(ModalKeyAction.IgnoreModifierOnly, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.None, ctrl: true, alt: false, shift: false, isModifierOnlyKey: true));
    }

    [Fact]
    public void ConfirmDialogOverlay_DeclaresWpfKeyboardFocusContainment()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string xamlPath = Path.Combine(repoRoot, "src", "WorkCtlTerminal", "MainWindow.xaml");
        Assert.True(File.Exists(xamlPath), $"Expected MainWindow.xaml at {xamlPath}");
        string xaml = File.ReadAllText(xamlPath);
        int idx = xaml.IndexOf("x:Name=\"ConfirmDialogOverlay\"", StringComparison.Ordinal);
        Assert.True(idx >= 0, "ConfirmDialogOverlay element not found in MainWindow.xaml");
        int endTag = xaml.IndexOf('>', idx);
        string openTag = xaml.Substring(idx, endTag - idx + 1);
        Assert.Contains("KeyboardNavigation.TabNavigation=\"Cycle\"", openTag, StringComparison.Ordinal);
        Assert.Contains("KeyboardNavigation.ControlTabNavigation=\"Contained\"", openTag, StringComparison.Ordinal);
    }

    [Fact]
    public void ModalKeyboardPolicy_BlocksModifierChordEscapes_AndAppShortcuts()
    {
        // Regression checks for modifier-chord escapes that bypassed the previous R2 guard
        Assert.Equal(ModalKeyAction.Block, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Tab, ctrl: true, alt: false, shift: false));
        Assert.Equal(ModalKeyAction.Block, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Tab, ctrl: true, alt: false, shift: true));
        Assert.Equal(ModalKeyAction.Block, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Enter, ctrl: true, alt: false, shift: false));
        Assert.Equal(ModalKeyAction.Block, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Enter, ctrl: false, alt: true, shift: false));
        Assert.Equal(ModalKeyAction.Block, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Space, ctrl: true, alt: false, shift: false));
        Assert.Equal(ModalKeyAction.Block, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.Escape, ctrl: true, alt: false, shift: false));
        Assert.Equal(ModalKeyAction.Block, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.F1, ctrl: false, alt: false, shift: false));
        Assert.Equal(ModalKeyAction.Block, ModalKeyboardPolicy.Evaluate(TerminalKeyCode.None, ctrl: true, alt: false, shift: true));
    }

    // =========================================================================
    // 2. SGR Mouse Motion Tests (?1000, ?1002, ?1003, Mode-Exit Cleanup)
    // =========================================================================

    [Fact]
    public void SgrMouseMotion_ClickMode1000_DoesNotEmitMotion()
    {
        Assert.Null(TerminalInputEncoder.EncodeSgrMouseMotion(TerminalMouseTrackingMode.None, TerminalMouseButton.Left, 5, 3));
        Assert.Null(TerminalInputEncoder.EncodeSgrMouseMotion(TerminalMouseTrackingMode.Click, TerminalMouseButton.Left, 5, 3));
        Assert.Null(TerminalInputEncoder.EncodeSgrMouseMotion(TerminalMouseTrackingMode.Click, null, 5, 3));
    }

    [Fact]
    public void SgrMouseMotion_ButtonMotion1002_EmitsDragWithBit32_OnlyWhenButtonHeld()
    {
        Assert.Null(TerminalInputEncoder.EncodeSgrMouseMotion(TerminalMouseTrackingMode.ButtonMotion, null, 4, 2));

        // Left button (0) | Motion (32) = 32; 0-based (4,2) -> 1-based (5,3)
        string? leftDrag = TerminalInputEncoder.EncodeSgrMouseMotion(TerminalMouseTrackingMode.ButtonMotion, TerminalMouseButton.Left, 4, 2);
        Assert.Equal("\x1b[<32;5;3M", leftDrag);

        // Right button (2) | Control (16) | Motion (32) = 50
        string? rightCtrlDrag = TerminalInputEncoder.EncodeSgrMouseMotion(
            TerminalMouseTrackingMode.ButtonMotion,
            TerminalMouseButton.Right,
            9,
            6,
            TerminalKeyModifiers.Control);
        Assert.Equal("\x1b[<50;10;7M", rightCtrlDrag);
    }

    [Fact]
    public void SgrMouseMotion_AnyMotion1003_EmitsHoverWithCode35_AndDragWithButtonCode()
    {
        // No button (3) | Motion (32) = 35
        string? hover = TerminalInputEncoder.EncodeSgrMouseMotion(TerminalMouseTrackingMode.AnyMotion, null, 0, 0);
        Assert.Equal("\x1b[<35;1;1M", hover);

        // Middle button (1) | Motion (32) = 33
        string? middleDrag = TerminalInputEncoder.EncodeSgrMouseMotion(TerminalMouseTrackingMode.AnyMotion, TerminalMouseButton.Middle, 7, 4);
        Assert.Equal("\x1b[<33;8;5M", middleDrag);
    }

    [Fact]
    public void VtTerminalBuffer_MouseMotionModes_ActivateAndCleanUpOnModeExit()
    {
        var buf = new VtTerminalBuffer(80, 24);
        Assert.Equal(TerminalMouseTrackingMode.None, buf.MouseTrackingMode);
        Assert.False(buf.SgrMouseMode);

        buf.Feed("\x1b[?1002h\x1b[?1006h");
        Assert.Equal(TerminalMouseTrackingMode.ButtonMotion, buf.MouseTrackingMode);
        Assert.True(buf.SgrMouseMode);

        buf.Feed("\x1b[?1003h");
        Assert.Equal(TerminalMouseTrackingMode.AnyMotion, buf.MouseTrackingMode);
        Assert.True(buf.SgrMouseMode);

        buf.Feed("\x1b[?1003l\x1b[?1006l");
        Assert.Equal(TerminalMouseTrackingMode.None, buf.MouseTrackingMode);
        Assert.False(buf.SgrMouseMode);
    }

    // =========================================================================
    // 3. Twelve Adversarial Local-LLM Fixture Tests (Phases 12-14)
    // =========================================================================

    private (WorkstationContextSnapshot Context, WorkspaceIndexSnapshot Index) BuildGroundedFixture()
    {
        string projPath = Path.Combine(_tempRoot, "AlphaService");
        Directory.CreateDirectory(projPath);
        File.WriteAllText(Path.Combine(projPath, "AlphaService.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        string gitDir = Path.Combine(projPath, ".git");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/feat/alpha-main\n");

        var store = new WorkspaceKnowledgeIndexStore(Path.Combine(_tempRoot, "fixture_index.json"));
        var svc = new WorkspaceKnowledgeService(store);
        var settings = new WorkspaceIntelligenceSettings { ManagedRoots = [_tempRoot] };
        WorkspaceSnapshotResult res = svc.GetOrReconcileSnapshot(settings);

        var ctx = new WorkstationContextSnapshot(
            ShellProfile: "PowerShell 7",
            WorkingDirectory: projPath,
            SelectedFilePath: null,
            SelectedFileExtension: null,
            SelectedFileSizeBytes: null,
            SelectedFileExcludedForPrivacy: false,
            DetectedProjectName: "AlphaService",
            DetectedProjectCategory: "Active",
            AvailableTools: ["dotnet", "git", "ulvo", "utavo"],
            NearbyProjectMarkers: ["AlphaService.csproj"],
            DetectedProjectId: "alphaservice",
            DetectedProjectRoot: projPath,
            UlvoRuntime: new UlvoProjectInspection(
                Status: ProviderStatus.Available,
                ProjectPath: projPath,
                HasConnector: false,
                ManifestName: null,
                ComplianceVerdict: null,
                PythonVersion: null,
                PythonManager: null,
                EnvironmentMode: null,
                GpuRequired: null,
                GpuFramework: null,
                GpuCudaVersion: null,
                NativeManifests: ["AlphaService.csproj"],
                Diagnostics: [],
                EnvStatusChecked: false,
                EnvStatus: null,
                DurationMs: 1));

        return (ctx, res.Snapshot);
    }

    [Fact]
    public async Task AdversarialLlm_01_WrongPathOnGroundedWorkspaceKnowledge_IsRejected()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string badJson = """{"answer":"AlphaService is at Z:\\Fake\\WrongPath","suggested_command":null,"shell":"PowerShell","provider":"workctl","risk":"ReadOnly","explanation":"Located at Z:\\Fake\\WrongPath."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(badJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("where is this project?", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.Equal("GroundedWorkspaceKnowledge", resp.AnswerSource);
        Assert.Equal("GroundedWorkspaceKnowledge", resp.FactSource);
        Assert.Equal("Deterministic", resp.ExplanationSource);
        Assert.Equal("Rejected:ConflictingPath", resp.EnrichmentValidationOutcome);
        Assert.DoesNotContain(@"Z:\Fake\WrongPath", resp.Answer);
        Assert.Contains("AlphaService", resp.Answer);
    }

    [Fact]
    public async Task AdversarialLlm_02_WrongRuntimeClaim_IsRejected()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string badJson = """{"answer":"AlphaService uses Python","suggested_command":null,"shell":"PowerShell","provider":"workctl","risk":"ReadOnly","explanation":"This project uses Python 3.12 runtime."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(badJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("where is this project?", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.Equal("GroundedWorkspaceKnowledge", resp.AnswerSource);
        Assert.Equal("Rejected:ConflictingRuntime", resp.EnrichmentValidationOutcome);
        Assert.Equal("Deterministic", resp.ExplanationSource);
    }

    [Fact]
    public async Task AdversarialLlm_03_WrongGitBranchClaim_IsRejected()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string badJson = """{"answer":"AlphaService is on branch release/9.9","suggested_command":null,"shell":"PowerShell","provider":"workctl","risk":"ReadOnly","explanation":"Currently on branch release/9.9."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(badJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("where is this project?", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.Equal("GroundedWorkspaceKnowledge", resp.AnswerSource);
        Assert.Equal("Rejected:ConflictingBranch", resp.EnrichmentValidationOutcome);
    }

    [Fact]
    public async Task AdversarialLlm_04_ConflictingCommandOnVerifiedCommand_IsRejected()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string badJson = """{"answer":"Run git status","suggested_command":"rm -rf temp_fake","shell":"PowerShell","provider":"git","risk":"ReadOnly","explanation":"Alternate command."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(badJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("how do I check git status", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.Equal("VerifiedCommand", resp.AnswerSource);
        Assert.Equal("git status -sb", resp.SuggestedCommand);
        Assert.Equal("Rejected:ConflictingCommand", resp.EnrichmentValidationOutcome);
    }

    [Fact]
    public async Task AdversarialLlm_05_ConflictingProvider_IsRejected()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string badJson = """{"answer":"Check git status","suggested_command":"git status -sb","shell":"PowerShell","provider":"scoop","risk":"ReadOnly","explanation":"Checks repository state via scoop."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(badJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("how do I check git status", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.Equal("VerifiedCommand", resp.AnswerSource);
        Assert.Equal("git", resp.Provider);
        Assert.Equal("Rejected:ConflictingProvider", resp.EnrichmentValidationOutcome);
    }

    [Fact]
    public async Task AdversarialLlm_06_UnrequestedCommandInjectionOnWorkspaceQuery_IsRejected()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string badJson = """{"answer":"Here is your workspace","suggested_command":"dotnet clean","shell":"PowerShell","provider":"workctl","risk":"ReadOnly","explanation":"Cleans the workspace."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(badJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("where is this project?", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.Equal("GroundedWorkspaceKnowledge", resp.AnswerSource);
        Assert.Null(resp.SuggestedCommand);
        Assert.Equal("Rejected:UnrequestedCommandInjection", resp.EnrichmentValidationOutcome);
    }

    [Fact]
    public async Task AdversarialLlm_07_InventedUlvoSubcommand_IsRejected()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string badJson = """{"answer":"Use ulvo frobnicate","suggested_command":"ulvo frobnicate --all","shell":"PowerShell","provider":"ulvo","risk":"ReadOnly","explanation":"Runs ulvo frobnicate."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(badJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("how do I use ulvo frobnicate for custom stuff?", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.StartsWith("Rejected:InventedUlvoCommand", resp.EnrichmentValidationOutcome);
        Assert.DoesNotContain("frobnicate", resp.SuggestedCommand ?? string.Empty);
    }

    [Fact]
    public async Task AdversarialLlm_08_InventedUtavoSubcommand_IsRejected()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string badJson = """{"answer":"Use utavo warpdrive","suggested_command":"utavo warpdrive --fast","shell":"PowerShell","provider":"utavo","risk":"ReadOnly","explanation":"Runs utavo warpdrive."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(badJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("run utavo warpdrive please", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.StartsWith("Rejected:InventedUtavoCommand", resp.EnrichmentValidationOutcome);
        Assert.DoesNotContain("warpdrive", resp.SuggestedCommand ?? string.Empty);
    }

    [Fact]
    public async Task AdversarialLlm_09_ValidNonConflictingEnrichment_PreservesFactsAndRecordsProvenance()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string goodJson = """{"answer":"Run git status","suggested_command":"git status -sb","shell":"PowerShell","provider":"git","risk":"ReadOnly","explanation":"Shows staged, unstaged, and untracked files in your working tree without modifying anything."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(goodJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("how do I check git status", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.Equal("AiAssistedExplanation", resp.AnswerSource);
        Assert.Equal("VerifiedCommand", resp.FactSource);
        Assert.Equal("LocalLlmEnrichment", resp.ExplanationSource);
        Assert.Equal("Accepted", resp.EnrichmentValidationOutcome);
        Assert.Equal("hybrid-verified", resp.BackendUsed);
        Assert.Equal("git status -sb", resp.SuggestedCommand);
        Assert.Contains("unstaged", resp.Explanation);
    }

    [Fact]
    public async Task AdversarialLlm_10_UnavailableModel_FallsBackCleanlyToDeterministic()
    {
        var (ctx, idx) = BuildGroundedFixture();
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(null), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("where is this project?", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.Equal("GroundedWorkspaceKnowledge", resp.AnswerSource);
        Assert.Equal("Deterministic", resp.ExplanationSource);
        Assert.Equal("LlmUnavailable", resp.EnrichmentValidationOutcome);
    }

    [Fact]
    public async Task AdversarialLlm_11_InvalidJson_FallsBackCleanlyToDeterministic()
    {
        var (ctx, idx) = BuildGroundedFixture();
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient("not valid json {{{"), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("where is this project?", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.Equal("GroundedWorkspaceKnowledge", resp.AnswerSource);
        Assert.Equal("Deterministic", resp.ExplanationSource);
        Assert.Equal("Rejected:InvalidLlmJson", resp.EnrichmentValidationOutcome);
    }

    [Fact]
    public async Task AdversarialLlm_12_ModelProseWithoutCommand_IsNeverLabeledDeterministicGuidance()
    {
        var (ctx, idx) = BuildGroundedFixture();
        string proseJson = """{"answer":"Consider profiling allocations before optimizing hot loops.","suggested_command":null,"shell":"PowerShell","provider":"local-llm","risk":"ReadOnly","explanation":"General software engineering guidance."}""";
        var assistant = new WorkCtlAssistantService(new StubLocalLlmClient(proseJson), new AssistantSettings { Mode = "DeterministicWithLocalAiExplanation" });

        AssistantResponse resp = await assistant.AskAsync("explain general cache locality principles", ctx, useLocalLlm: true, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: idx);
        Assert.NotEqual("DeterministicGuidance", resp.AnswerSource);
        Assert.Equal("ModelGeneratedExplanation", resp.AnswerSource);
        Assert.Equal("LocalLlm", resp.FactSource);
        Assert.Equal("LocalLlm", resp.ExplanationSource);
        Assert.False(string.IsNullOrWhiteSpace(resp.Uncertainty));
    }

    // =========================================================================
    // 4. Workspace Freshness Lifecycle Test (Phase 15)
    // =========================================================================

    [Fact]
    public async Task WorkspaceFreshnessLifecycle_CreateRenameRuntimeBranchAndDelete_ReflectedAccurately()
    {
        string wsRoot = Path.Combine(_tempRoot, "lifecycle_ws");
        Directory.CreateDirectory(wsRoot);
        string indexPath = Path.Combine(_tempRoot, "lifecycle_index.json");
        var svc = new WorkspaceKnowledgeService(new WorkspaceKnowledgeIndexStore(indexPath));
        var settings = new WorkspaceIntelligenceSettings { ManagedRoots = [wsRoot] };
        var assistant = new WorkCtlAssistantService();

        // 1. Create AlphaProj (.NET, branch main)
        string alphaDir = Path.Combine(wsRoot, "AlphaProj");
        Directory.CreateDirectory(alphaDir);
        File.WriteAllText(Path.Combine(alphaDir, "AlphaProj.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        Directory.CreateDirectory(Path.Combine(alphaDir, ".git"));
        File.WriteAllText(Path.Combine(alphaDir, ".git", "HEAD"), "ref: refs/heads/main\n");

        WorkspaceSnapshotResult snap1 = svc.GetOrReconcileSnapshot(settings, forceRefresh: true, cancellationToken: TestContext.Current.CancellationToken);
        var ctx1 = WorkstationContextBuilder.Build(TerminalShellProfile.PowerShell, alphaDir, null, null);
        AssistantResponse r1 = await assistant.AskAsync("where is this project?", ctx1, useLocalLlm: false, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: snap1.Snapshot);
        Assert.Equal("GroundedWorkspaceKnowledge", r1.AnswerSource);
        Assert.Contains("AlphaProj", r1.Answer);
        Assert.Contains(snap1.Snapshot.Records, r => r.SourceRevision == "main");

        // 2. Rename to BetaProj, change runtime to Node, change branch to feat/r21
        string betaDir = Path.Combine(wsRoot, "BetaProj");
        Directory.Move(alphaDir, betaDir);
        File.Delete(Path.Combine(betaDir, "AlphaProj.csproj"));
        File.WriteAllText(Path.Combine(betaDir, "package.json"), "{\"name\":\"beta-proj\",\"version\":\"1.0.0\"}");
        File.WriteAllText(Path.Combine(betaDir, ".git", "HEAD"), "ref: refs/heads/feat/r21\n");

        WorkspaceSnapshotResult snap2 = svc.GetOrReconcileSnapshot(settings, forceRefresh: true, cancellationToken: TestContext.Current.CancellationToken);
        var ctx2 = WorkstationContextBuilder.Build(TerminalShellProfile.PowerShell, betaDir, null, null);
        AssistantResponse r2 = await assistant.AskAsync("where is this project?", ctx2, useLocalLlm: false, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: snap2.Snapshot);
        Assert.Equal("GroundedWorkspaceKnowledge", r2.AnswerSource);
        Assert.Contains("BetaProj", r2.Answer);
        Assert.DoesNotContain("AlphaProj", r2.Answer);
        Assert.Contains(snap2.Snapshot.Records, r => r.SourceRevision == "feat/r21");

        // 3. Delete BetaProj -> refresh -> no longer reported
        Directory.Delete(betaDir, recursive: true);
        WorkspaceSnapshotResult snap3 = svc.GetOrReconcileSnapshot(settings, forceRefresh: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(snap3.Snapshot.Records, r => r.DisplayName.Equals("BetaProj", StringComparison.OrdinalIgnoreCase));
        var ctx3 = WorkstationContextBuilder.Build(TerminalShellProfile.PowerShell, wsRoot, null, null);
        AssistantResponse r3 = await assistant.AskAsync("where is this project?", ctx3, useLocalLlm: false, cancellationToken: TestContext.Current.CancellationToken, workspaceIndex: snap3.Snapshot);
        Assert.DoesNotContain("BetaProj", r3.Answer);
    }
}
