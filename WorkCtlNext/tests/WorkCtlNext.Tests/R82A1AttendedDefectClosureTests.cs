using System.Runtime.Versioning;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspace;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Regression suite for WorkCtl R8.2A.1 attended defect closure:
/// - Mouse selection, bounded edge auto-scroll, keyboard selection extension, and evicted-anchor safety
/// - Keyboard input ownership across all 6 terminal states (preserving PSReadLine authority)
/// - Minimal, safe, session-local PATH recovery & command identity
/// - Session-aware provider availability (including disk-present/PATH-absent negative control & dual-pane isolation)
/// - Command catalog accuracy (wsctl.ps1, utavo 1.4.1 dogfood, ulvo 1.6.4, full-stack discovery foundations)
/// </summary>
public sealed class R82A1AttendedDefectClosureTests
{
    [Theory]
    [InlineData(50.0, 200.0, 18.0, 0)]
    [InlineData(0.0, 200.0, 18.0, 0)]
    [InlineData(200.0, 200.0, 18.0, 0)]
    [InlineData(-5.0, 200.0, 18.0, 1)]
    [InlineData(-36.0, 200.0, 18.0, 2)]
    [InlineData(-90.0, 200.0, 18.0, 3)]
    [InlineData(-200.0, 200.0, 18.0, 4)]
    [InlineData(205.0, 200.0, 18.0, -1)]
    [InlineData(240.0, 200.0, 18.0, -2)]
    [InlineData(290.0, 200.0, 18.0, -3)]
    [InlineData(400.0, 200.0, 18.0, -4)]
    [InlineData(double.NaN, 200.0, 18.0, 0)]
    public void EdgeAutoScrollStep_IsBoundedAndZeroInsideViewport(
        double pointerY, double viewportHeight, double cellHeight, int expectedStep)
    {
        int actual = TerminalInputOwnership.ComputeEdgeAutoScrollStep(pointerY, viewportHeight, cellHeight);
        Assert.Equal(expectedStep, actual);
    }

    [Fact]
    public void VtTerminalBuffer_ExtendSelectionByDelta_PreservesAnchorAndRevealsOffscreenLine()
    {
        var buf = new VtTerminalBuffer(cols: 40, rows: 5, 50);
        for (int i = 1; i <= 15; i++)
        {
            buf.Feed($"LINE-{i:D2}-PAYLOAD\r\n");
        }

        // Select on visible row 2 (cols 0..6) at scrollOffset 0
        TerminalSelectionAnchor? anchor = buf.CreateSelectionAnchorFromViewport(row: 2, col: 0, scrollOffsetFromBottom: 0);
        Assert.NotNull(anchor);
        TerminalSelectionRange? initial = buf.CreateSelectionFromAnchor(anchor.Value, endRow: 2, endCol: 6, scrollOffsetFromBottom: 0);
        Assert.NotNull(initial);
        (bool initialValid, string initialText) = buf.TryGetSelectionText(initial);
        Assert.True(initialValid);
        Assert.Contains("LINE-", initialText);

        // Extend upward by 4 rows into scrollback without losing anchor
        TerminalSelectionRange? extended = initial;
        long activeSeq = anchor.Value.Point.LineSeqId;
        for (int step = 0; step < 4; step++)
        {
            extended = buf.ExtendSelectionByDelta(extended!, anchor.Value, rowDelta: -1, colDelta: 0, toLineStart: false, toLineEnd: false, out activeSeq);
            Assert.NotNull(extended);
        }

        Assert.True(extended!.Start.LineSeqId < anchor.Value.Point.LineSeqId);
        Assert.Equal(anchor.Value.Point.LineSeqId, extended.End.LineSeqId);
        (bool multiValid, string multiLineText) = buf.TryGetSelectionText(extended);
        Assert.True(multiValid);
        Assert.Contains('\n', multiLineText);

        // Viewport scroll offset should advance to reveal the off-screen active endpoint
        int revealOffset = buf.ComputeScrollOffsetToRevealLine(activeSeq, currentScrollOffset: 0);
        Assert.True(revealOffset > 0);
    }

    [Fact]
    public void VtTerminalBuffer_EvictedAnchor_FailsClosedWithoutCopyingUnrelatedText()
    {
        var buf = new VtTerminalBuffer(cols: 30, rows: 4, 10);
        for (int i = 0; i < 6; i++)
            buf.Feed($"OLD-{i:D2}\r\n");

        TerminalSelectionAnchor? anchor = buf.CreateSelectionAnchorFromViewport(row: 0, col: 0, scrollOffsetFromBottom: 2);
        Assert.NotNull(anchor);
        TerminalSelectionRange? sel = buf.CreateSelectionFromAnchor(anchor.Value, endRow: 0, endCol: 5, scrollOffsetFromBottom: 2);
        Assert.NotNull(sel);

        // Overflow scrollback past scrollback capacity (including any minimum floor) so the anchored line is evicted
        for (int i = 0; i < 1500; i++)
            buf.Feed($"NEW-{i:D4}\r\n");

        Assert.False(buf.IsSelectionValid(sel));
        (bool evictedValid, string text) = buf.TryGetSelectionText(sel);
        Assert.False(evictedValid);
        Assert.Equal(string.Empty, text);

        TerminalSelectionRange? extended = buf.ExtendSelectionByDelta(sel, anchor.Value, rowDelta: -1, colDelta: 0, false, false, out _);
        Assert.Null(extended);
    }

    [Fact]
    public void TerminalInputOwnership_ClassifiesAllSixStatesAndProtectsPSReadLineAndApps()
    {
        // 1. ActiveCommandLine -> PSReadLine owns Shift+Up/Down/Left/Right/Home/End
        var activeCmd = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.CommandEditing, false, false, 0, false);
        Assert.Equal(TerminalInputOwner.ActiveCommandLine, TerminalInputOwnership.ClassifyOwner(activeCmd));
        Assert.Equal(TerminalShiftKeyAction.ForwardToShell, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.ActiveCommandLine, TerminalKeyCode.Up, false, true, false));
        Assert.Equal(TerminalShiftKeyAction.ForwardToShell, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.ActiveCommandLine, TerminalKeyCode.Down, false, true, false));
        Assert.Equal(TerminalShiftKeyAction.ForwardToShell, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.ActiveCommandLine, TerminalKeyCode.Home, false, true, false));
        Assert.Equal(TerminalShiftKeyAction.ScrollPageUp, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.ActiveCommandLine, TerminalKeyCode.PageUp, false, true, false));

        // 2. TerminalOutputSelection -> Shift+Arrow/Home/End extends selection without destroying it
        var outputSel = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.PromptReady, false, HasSelection: true, 0, false);
        Assert.Equal(TerminalInputOwner.TerminalOutputSelection, TerminalInputOwnership.ClassifyOwner(outputSel));
        Assert.Equal(TerminalShiftKeyAction.ExtendSelectionUp, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.TerminalOutputSelection, TerminalKeyCode.Up, false, true, false));
        Assert.Equal(TerminalShiftKeyAction.ExtendSelectionDown, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.TerminalOutputSelection, TerminalKeyCode.Down, false, true, false));
        Assert.Equal(TerminalShiftKeyAction.ExtendSelectionHome, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.TerminalOutputSelection, TerminalKeyCode.Home, false, true, false));
        Assert.Equal(TerminalShiftKeyAction.ExtendSelectionEnd, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.TerminalOutputSelection, TerminalKeyCode.End, false, true, false));

        // 3. ScrollbackNavigation -> Shift+Up/Down scrolls lines
        var scrollback = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.PromptReady, false, false, ScrollOffsetFromBottom: 12, false);
        Assert.Equal(TerminalInputOwner.ScrollbackNavigation, TerminalInputOwnership.ClassifyOwner(scrollback));
        Assert.Equal(TerminalShiftKeyAction.ScrollLinesUp, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.ScrollbackNavigation, TerminalKeyCode.Up, false, true, false));
        Assert.Equal(TerminalShiftKeyAction.ScrollLinesDown, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.ScrollbackNavigation, TerminalKeyCode.Down, false, true, false));

        // 4. ForegroundApplication -> forwards to app even if scrolled or selection exists
        var fgApp = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.CommandRunning, true, HasSelection: true, 5, false);
        Assert.Equal(TerminalInputOwner.ForegroundApplication, TerminalInputOwnership.ClassifyOwner(fgApp));
        Assert.Equal(TerminalShiftKeyAction.ForwardToShell, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.ForegroundApplication, TerminalKeyCode.Up, false, true, false));

        // 5. AlternateScreen (e.g. Neovim) -> forwards all keys
        var altScreen = new TerminalInputStateSnapshot(IsAlternateScreen: true, false, false, ShellPromptState.Unknown, false, HasSelection: true, 0, false);
        Assert.Equal(TerminalInputOwner.AlternateScreen, TerminalInputOwnership.ClassifyOwner(altScreen));
        Assert.Equal(TerminalShiftKeyAction.ForwardToShell, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.AlternateScreen, TerminalKeyCode.PageUp, false, true, false));

        // 6. Unknown -> fails conservatively without stealing Shift+Arrow
        var unknown = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.Unknown, false, false, 0, false);
        Assert.Equal(TerminalInputOwner.Unknown, TerminalInputOwnership.ClassifyOwner(unknown));
        Assert.Equal(TerminalShiftKeyAction.ForwardToShell, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.Unknown, TerminalKeyCode.Up, false, true, false));
        Assert.Equal(TerminalShiftKeyAction.ForwardToShell, TerminalInputOwnership.ResolveShiftNavigation(TerminalInputOwner.Unknown, TerminalKeyCode.Down, false, true, false));
    }

    [Fact]
    public void SessionPathRecovery_AppendsValidatedUserToolDirs_RespectsIsolationAndRejectsUnsafePaths()
    {
        var existingDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Windows\System32",
            @"C:\Users\alice\scoop\shims",
            @"C:\Users\alice\.dotnet\tools",
            @"C:\Users\alice\Downloads",
            @"C:\Users\alice\AppData\Local\Temp\evil",
            @"C:\proj\.venv\Scripts"
        };

        // 1. Stale non-interactive parent missing Scoop shims & .dotnet\tools
        string inherited = @"C:\Windows\System32";
        string userRegPath = @"C:\Users\alice\scoop\shims;C:\Users\alice\.dotnet\tools;\\attacker\share;.\rel;C:\Users\alice\Downloads;C:\Users\alice\AppData\Local\Temp\evil;%UNEXPANDED%\bin;C:\DoesNotExist";
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        SessionPathRecoveryResult res = SessionPathRecovery.BuildEffectivePath(
            inherited, userRegPath, env, @"C:\Users\alice", @"C:\Users\alice\AppData\Local\Temp", d => existingDirs.Contains(d));

        Assert.Equal(SessionPathEnvironmentMode.StaleNonInteractiveParent, res.Mode);
        Assert.Equal(2, res.RecoveredEntries.Count);
        Assert.StartsWith(@"C:\Windows\System32;", res.EffectivePath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Users\alice\scoop\shims", res.EffectivePath, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Users\alice\.dotnet\tools", res.EffectivePath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\\attacker\share", res.EffectivePath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Downloads", res.EffectivePath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Temp", res.EffectivePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(res.RejectedEntries.Count >= 5);

        // 2. Explicit isolation via WORKCTL_ISOLATED_PATH=1
        var isolatedEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [SessionPathRecovery.IsolatedPathEnvVar] = "1"
        };
        SessionPathRecoveryResult isoRes = SessionPathRecovery.BuildEffectivePath(
            inherited, userRegPath, isolatedEnv, @"C:\Users\alice", @"C:\Users\alice\AppData\Local\Temp", d => existingDirs.Contains(d));
        Assert.Equal(SessionPathEnvironmentMode.ExplicitlyIsolated, isoRes.Mode);
        Assert.Equal(inherited, isoRes.EffectivePath);
        Assert.Empty(isoRes.RecoveredEntries);

        // 3. Custom runtime env (Python venv) preserves inherited precedence at front
        var venvEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["VIRTUAL_ENV"] = @"C:\proj\.venv"
        };
        SessionPathRecoveryResult venvRes = SessionPathRecovery.BuildEffectivePath(
            @"C:\proj\.venv\Scripts;C:\Windows\System32", userRegPath, venvEnv, @"C:\Users\alice", @"C:\Users\alice\AppData\Local\Temp", d => existingDirs.Contains(d));
        Assert.Equal(SessionPathEnvironmentMode.CustomShellEnvironment, venvRes.Mode);
        Assert.StartsWith(@"C:\proj\.venv\Scripts;C:\Windows\System32;", venvRes.EffectivePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SessionAwareProviderDiscovery_DiskPresentPathAbsentNegativeControl_AbstainsFromCompletions()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl-r82a1-neg-{Guid.NewGuid():N}");
        string fakeProfile = Path.Combine(tempRoot, "profile");
        string fakeShims = Path.Combine(fakeProfile, "scoop", "shims");
        string emptyPathDir = Path.Combine(tempRoot, "empty_path");
        Directory.CreateDirectory(fakeShims);
        Directory.CreateDirectory(emptyPathDir);

        try
        {
            // Place wsctl.cmd and utavo.exe ONLY on disk in Scoop shims, NOT in session PATH
            File.WriteAllText(Path.Combine(fakeShims, "wsctl.cmd"), "@echo off\r\n");
            File.WriteAllText(Path.Combine(fakeShims, "utavo.exe"), "stub");

            var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
            var completion = new StructuredCompletionService();

            // Negative control: session PATH does NOT include fakeShims
            var (exeOff, _, kindOff, stateOff) = ProviderKnowledgeDiscoveryService.ResolveExecutableForSessionPath(
                "wsctl", emptyPathDir, userProfileOverride: fakeProfile);
            Assert.NotNull(exeOff);
            Assert.Equal("DiskOnlyNotOnSessionPath", kindOff);
            Assert.Equal(ProviderAvailabilityState.DiscoveredOnDisk, stateOff);

            IReadOnlyDictionary<string, CommandToolSpec> overlayOff = discovery.BuildSessionScopedCatalogOverlay(
                emptyPathDir, userProfileOverride: fakeProfile);
            Assert.Equal(CommandAvailabilityState.Unavailable, overlayOff["wsctl"].Availability);
            Assert.Equal(CommandAvailabilityState.Unavailable, overlayOff["utavo"].Availability);

            // Typing "ws" or "wsctl " or "utav" MUST abstain completely!
            StructuredCompletionResult resPrefix = completion.Complete(new StructuredCompletionRequest(
                CommandBuffer: "ws",
                CursorPosition: 2,
                Shell: CompletionShellKind.PowerShell7,
                RuntimeToolOverrides: overlayOff));
            Assert.DoesNotContain(resPrefix.Candidates, c => string.Equals(c.ToolId, "wsctl", StringComparison.OrdinalIgnoreCase));

            StructuredCompletionResult resSub = completion.Complete(new StructuredCompletionRequest(
                CommandBuffer: "wsctl ",
                CursorPosition: 6,
                Shell: CompletionShellKind.PowerShell7,
                RuntimeToolOverrides: overlayOff));
            Assert.Empty(resSub.Candidates);

            StructuredCompletionResult resUtavo = completion.Complete(new StructuredCompletionRequest(
                CommandBuffer: "utavo ",
                CursorPosition: 6,
                Shell: CompletionShellKind.PowerShell7,
                RuntimeToolOverrides: overlayOff));
            Assert.Empty(resUtavo.Candidates);

            // Positive control: session PATH includes fakeShims -> resolvable & accurate completions!
            IReadOnlyDictionary<string, CommandToolSpec> overlayOn = discovery.BuildSessionScopedCatalogOverlay(
                fakeShims, userProfileOverride: fakeProfile);
            Assert.Equal(CommandAvailabilityState.Installed, overlayOn["wsctl"].Availability);
            Assert.Equal(CommandAvailabilityState.Installed, overlayOn["utavo"].Availability);

            StructuredCompletionResult resOn = completion.Complete(new StructuredCompletionRequest(
                CommandBuffer: "wsctl ",
                CursorPosition: 6,
                Shell: CompletionShellKind.PowerShell7,
                RuntimeToolOverrides: overlayOn));
            Assert.Contains(resOn.Candidates, c => c.InsertText == "projects");
            Assert.Contains(resOn.Candidates, c => c.InsertText == "doctor");
            Assert.DoesNotContain(resOn.Candidates, c => c.InsertText == "list");
            Assert.DoesNotContain(resOn.Candidates, c => c.InsertText == "inspect");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DualPaneFullStackIsolation_NodeFrontendAndPythonBackendHaveIndependentOverlays()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl-r82a1-dual-{Guid.NewGuid():N}");
        string nodeBin = Path.Combine(tempRoot, "node_bin");
        string pyBin = Path.Combine(tempRoot, "py_bin");
        string fakeProfile = Path.Combine(tempRoot, "empty_profile");
        Directory.CreateDirectory(nodeBin);
        Directory.CreateDirectory(pyBin);
        Directory.CreateDirectory(fakeProfile);

        try
        {
            File.WriteAllText(Path.Combine(nodeBin, "node.exe"), "stub");
            File.WriteAllText(Path.Combine(nodeBin, "npm.cmd"), "@echo off\r\n");
            File.WriteAllText(Path.Combine(pyBin, "python.exe"), "stub");
            File.WriteAllText(Path.Combine(pyBin, "uv.exe"), "stub");

            var registry = new SessionIntelligenceRegistry();
            var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());

            registry.RegisterSession("win-1", "ws-1", "pane-node", "sess-node", CompletionShellKind.PowerShell7, nodeBin, [], []);
            registry.RegisterSession("win-1", "ws-1", "pane-py", "sess-py", CompletionShellKind.PowerShell7, pyBin, [], []);

            Assert.True(registry.UpdateSessionEffectivePath("sess-node", nodeBin));
            Assert.True(registry.UpdateSessionEffectivePath("sess-py", pyBin));

            IReadOnlyDictionary<string, CommandToolSpec> nodeOverlay = registry.GetOrComputeSessionToolOverlay("sess-node", discovery, fakeProfile);
            IReadOnlyDictionary<string, CommandToolSpec> pyOverlay = registry.GetOrComputeSessionToolOverlay("sess-py", discovery, fakeProfile);

            Assert.Equal(CommandAvailabilityState.Installed, nodeOverlay["node"].Availability);
            Assert.Equal(CommandAvailabilityState.Installed, nodeOverlay["npm"].Availability);
            Assert.Equal(CommandAvailabilityState.Unavailable, nodeOverlay["python"].Availability);
            Assert.Equal(CommandAvailabilityState.Unavailable, nodeOverlay["uv"].Availability);

            Assert.Equal(CommandAvailabilityState.Installed, pyOverlay["python"].Availability);
            Assert.Equal(CommandAvailabilityState.Installed, pyOverlay["uv"].Availability);
            Assert.Equal(CommandAvailabilityState.Unavailable, pyOverlay["node"].Availability);
            Assert.Equal(CommandAvailabilityState.Unavailable, pyOverlay["npm"].Availability);

            // Unregistering cleans up session state and returns empty overlay
            registry.UnregisterSession("sess-node");
            IReadOnlyDictionary<string, CommandToolSpec> afterClose = registry.GetOrComputeSessionToolOverlay("sess-node", discovery, fakeProfile);
            Assert.Empty(afterClose);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CommandCatalogAccuracy_MatchesVerifiedWsctlUtavo141Ulvo164AndFullStackFoundations()
    {
        // wsctl matches E:\Workspace\wsctl.ps1
        CommandToolSpec? wsctl = CommandKnowledgeCatalog.FindTool("wsctl");
        Assert.NotNull(wsctl);
        var wsctlSubs = wsctl!.Subcommands.Select(s => s.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("info", wsctlSubs);
        Assert.Contains("doctor", wsctlSubs);
        Assert.Contains("projects", wsctlSubs);
        Assert.Contains("project", wsctlSubs);
        Assert.Contains("run", wsctlSubs);
        Assert.Contains("git", wsctlSubs);
        Assert.Contains("storage", wsctlSubs);
        Assert.Contains("bootstrap", wsctlSubs);
        Assert.Contains("panel", wsctlSubs);
        Assert.Contains("ui", wsctlSubs);
        Assert.Contains("help", wsctlSubs);
        Assert.DoesNotContain("list", wsctlSubs);
        Assert.DoesNotContain("inspect", wsctlSubs);

        // utavo matches 1.4.1 including dogfood
        CommandToolSpec? utavo = CommandKnowledgeCatalog.FindTool("utavo");
        Assert.NotNull(utavo);
        var utavoSubs = utavo!.Subcommands.Select(s => s.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("dogfood", utavoSubs);
        Assert.Contains("dogfood run", utavoSubs);
        Assert.Contains("dogfood scenario validate", utavoSubs);
        Assert.Contains("dogfood scenario approve", utavoSubs);
        Assert.Contains("verify plan", utavoSubs);
        Assert.Contains("verify run", utavoSubs);
        CommandSubcommandSpec dogfoodRun = utavo.Subcommands.First(s => s.FullPath == "dogfood run");
        Assert.Contains(dogfoodRun.Options, o => o.Name == "--disposable-dir");
        Assert.Contains(dogfoodRun.Options, o => o.Name == "--json");

        // ulvo matches 1.6.4
        CommandToolSpec? ulvo = CommandKnowledgeCatalog.FindTool("ulvo");
        Assert.NotNull(ulvo);
        var ulvoSubs = ulvo!.Subcommands.Select(s => s.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("env status", ulvoSubs);
        Assert.Contains("env audit", ulvoSubs);
        Assert.Contains("env reclaim-plan", ulvoSubs);
        Assert.Contains("tools", ulvoSubs);
        CommandSubcommandSpec reclaimPlan = ulvo.Subcommands.First(s => s.FullPath == "env reclaim-plan");
        Assert.Contains(reclaimPlan.Options, o => o.Name == "--apply" && o.Risk == CommandRiskLevel.Mutating);

        // Full-stack discovery foundations registered with truthful Unknown static availability
        foreach (string toolId in new[] { "node", "npm", "python", "uv", "pip", "git", "dotnet", "java", "mvn", "gradle", "cargo", "go", "docker", "wsl" })
        {
            CommandToolSpec? spec = CommandKnowledgeCatalog.FindTool(toolId);
            Assert.NotNull(spec);
            Assert.Equal(CommandAvailabilityState.Unknown, spec!.Availability);
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ConPtyHostedPowerShell_RecoversSessionPath_RespectsPerSessionIsolation_AndNeverMutatesGlobalPath()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string? globalPathBefore = Environment.GetEnvironmentVariable("PATH");
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string pwshCandidate = Path.Combine(userProfile, "scoop", "shims", "pwsh.exe");
        var config = new WorkctlPathsConfig(
            Environment.CurrentDirectory,
            string.Empty,
            string.Empty,
            File.Exists(pwshCandidate) ? pwshCandidate : "pwsh.exe",
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(30));

        using (ConPtyTerminalSession session = ConPtyTerminalSession.Start(
            TerminalShellProfile.PowerShell,
            config,
            workingDirectory: Environment.CurrentDirectory,
            cols: 120,
            rows: 30,
            enableShellIntegration: false,
            allowSilentFallback: true))
        {
            Assert.False(string.IsNullOrWhiteSpace(session.EffectiveSessionPath));
            Assert.NotNull(session.PathRecovery);
            Assert.True(session.ProcessId > 0);
        }

        // Per-session WORKCTL_ISOLATED_PATH=1 passed via extraEnvironmentVariables MUST be honored before recovery
        var isolatedVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [SessionPathRecovery.IsolatedPathEnvVar] = "1"
        };
        using (ConPtyTerminalSession isolatedSession = ConPtyTerminalSession.Start(
            TerminalShellProfile.PowerShell,
            config,
            workingDirectory: Environment.CurrentDirectory,
            cols: 120,
            rows: 30,
            enableShellIntegration: false,
            allowSilentFallback: true,
            extraEnvironmentVariables: isolatedVars))
        {
            Assert.NotNull(isolatedSession.PathRecovery);
            Assert.Equal(SessionPathEnvironmentMode.ExplicitlyIsolated, isolatedSession.PathRecovery!.Mode);
            Assert.Empty(isolatedSession.PathRecovery.RecoveredEntries);
        }

        // Global process PATH must never be mutated
        Assert.Equal(globalPathBefore, Environment.GetEnvironmentVariable("PATH"));
    }

    [Fact]
    public void EmptyEffectivePath_FailsClosed_WithoutFallingBackToGlobalDiskShims()
    {
        var registry = new SessionIntelligenceRegistry();
        var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
        registry.RegisterSession("win-1", "ws-1", "pane-iso", "sess-iso", CompletionShellKind.PowerShell7, Environment.CurrentDirectory, [], []);
        Assert.True(registry.UpdateSessionEffectivePath("sess-iso", string.Empty));
        Assert.True(registry.TryGetSnapshot("sess-iso", out SessionIntelligenceContextSnapshot? snap));
        Assert.NotNull(snap);
        Assert.Equal(string.Empty, snap!.EffectivePath);

        IReadOnlyDictionary<string, CommandToolSpec> overlay = registry.GetOrComputeSessionToolOverlay("sess-iso", discovery);
        Assert.Equal(CommandAvailabilityState.Unavailable, overlay["wsctl"].Availability);
        Assert.Equal(CommandAvailabilityState.Unavailable, overlay["utavo"].Availability);
    }

    [Fact]
    public void UtavoDogfood_PositiveAndNegativeSessionControls()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"workctl-r82a1-utavo-{Guid.NewGuid():N}");
        string shimDir = Path.Combine(tempRoot, "scoop", "shims");
        string emptyDir = Path.Combine(tempRoot, "empty");
        Directory.CreateDirectory(shimDir);
        Directory.CreateDirectory(emptyDir);
        try
        {
            File.WriteAllText(Path.Combine(shimDir, "utavo.cmd"), "@echo off\r\n");
            var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());
            var completion = new StructuredCompletionService();

            // Positive control: utavo resolvable in session PATH -> "utavo dog" returns dogfood.
            IReadOnlyDictionary<string, CommandToolSpec> posOverlay = discovery.BuildSessionScopedCatalogOverlay(
                shimDir, userProfileOverride: tempRoot);
            Assert.Equal(CommandAvailabilityState.Installed, posOverlay["utavo"].Availability);
            StructuredCompletionResult posRes = completion.Complete(new StructuredCompletionRequest(
                CommandBuffer: "utavo dog",
                CursorPosition: 9,
                Shell: CompletionShellKind.PowerShell7,
                RuntimeToolOverrides: posOverlay));
            Assert.Contains(posRes.Candidates, c => c.InsertText.StartsWith("dogfood", StringComparison.OrdinalIgnoreCase));

            // Negative control: utavo exists only on disk under tempRoot/scoop/shims, NOT in session PATH -> abstain!
            IReadOnlyDictionary<string, CommandToolSpec> negOverlay = discovery.BuildSessionScopedCatalogOverlay(
                emptyDir, userProfileOverride: tempRoot);
            Assert.Equal(CommandAvailabilityState.Unavailable, negOverlay["utavo"].Availability);
            StructuredCompletionResult negRes = completion.Complete(new StructuredCompletionRequest(
                CommandBuffer: "utavo dog",
                CursorPosition: 9,
                Shell: CompletionShellKind.PowerShell7,
                RuntimeToolOverrides: negOverlay));
            Assert.DoesNotContain(negRes.Candidates, c => c.InsertText.StartsWith("dogfood", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ActivationDiagnosticsLabel_MapsAllStatesWithoutOverclaimingActive()
    {
        var disabled = new IntelligenceSettings
        {
            EnableCommandKnowledge = true,
            EnableWorkspaceContextIntelligence = true,
            EnableNativePowerShellCompletion = false,
            EnableNativePowerShellPredictor = false
        };
        var enabled = new IntelligenceSettings
        {
            EnableCommandKnowledge = true,
            EnableWorkspaceContextIntelligence = true,
            EnableNativePowerShellCompletion = true,
            EnableNativePowerShellPredictor = true
        };

        Assert.Equal("DISABLED", WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.ToDiagnosticsLabel(
            WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.EvaluateActivationStatus(disabled, isPowerShell7: true, ipcPipeReady: true, predictorAssemblyPresent: true)));
        Assert.Equal("UNAVAILABLE", WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.ToDiagnosticsLabel(
            WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.EvaluateActivationStatus(enabled, isPowerShell7: true, ipcPipeReady: false, predictorAssemblyPresent: true)));
        Assert.Equal("INITIALIZING", WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.ToDiagnosticsLabel(
            WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.EvaluateActivationStatus(enabled, isPowerShell7: true, ipcPipeReady: true, predictorAssemblyPresent: true, scriptInjected: false, liveQueryVerified: false)));
        Assert.Equal("DEGRADED", WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.ToDiagnosticsLabel(
            WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.EvaluateActivationStatus(enabled, isPowerShell7: true, ipcPipeReady: true, predictorAssemblyPresent: true, scriptInjected: true, liveQueryVerified: false)));
        Assert.Equal("ACTIVE", WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.ToDiagnosticsLabel(
            WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.EvaluateActivationStatus(enabled, isPowerShell7: true, ipcPipeReady: true, predictorAssemblyPresent: true, scriptInjected: true, liveQueryVerified: true)));
    }

    [Fact]
    public void UpperWorkspaceTabReorder_PreservesActiveWorkspacePaneGroupsAndSessions()
    {
        var engine = new WorkCtlNext.Workspaces.DynamicWorkspaceEngine();
        WorkCtlNext.Workspaces.WorkspaceTabState ws1 = engine.CreatePresetWorkspace(WorkCtlNext.Workspaces.WorkspacePresetKind.DefaultTerminal, name: "Alpha");
        WorkCtlNext.Workspaces.WorkspaceTabState ws2 = engine.CreatePresetWorkspace(WorkCtlNext.Workspaces.WorkspacePresetKind.DefaultTerminal, name: "Beta");
        WorkCtlNext.Workspaces.WorkspaceTabState ws3 = engine.CreatePresetWorkspace(WorkCtlNext.Workspaces.WorkspacePresetKind.DefaultTerminal, name: "Gamma");

        string? origActiveId = engine.ActiveWorkspaceId;
        string origGroupId = ws2.ActiveGroupId!;
        Assert.True(engine.SelectWorkspace(ws2.WorkspaceId));
        Assert.NotNull(origActiveId);

        // Move Alpha (index 0) after Gamma (visual slot 3) -> [Beta, Gamma, Alpha]
        Assert.True(engine.MoveWorkspace(ws1.WorkspaceId, 3));
        Assert.Equal(["Beta", "Gamma", "Alpha"], engine.Workspaces.Select(w => w.Name).ToArray());
        Assert.Equal(ws2.WorkspaceId, engine.ActiveWorkspaceId);
        Assert.Equal(origGroupId, ws2.ActiveGroupId);

        // Move Alpha back to index 0 -> [Alpha, Beta, Gamma]
        Assert.True(engine.MoveWorkspace(ws1.WorkspaceId, 0));
        Assert.Equal(["Alpha", "Beta", "Gamma"], engine.Workspaces.Select(w => w.Name).ToArray());

        // No-op & invalid ID return false without mutating order
        Assert.False(engine.MoveWorkspace(ws1.WorkspaceId, 0));
        Assert.False(engine.MoveWorkspace("missing-ws-id", 1));
        Assert.Equal(["Alpha", "Beta", "Gamma"], engine.Workspaces.Select(w => w.Name).ToArray());
    }

    [Fact]
    public void AttendedSettingsSchema_DeserializesWithoutUnknownFields()
    {
        const string json = """
        {
          "SchemaVersion": 1,
          "Appearance": {
            "Theme": "Graphite"
          },
          "Intelligence": {
            "EnableCommandKnowledge": true,
            "EnableWorkspaceContextIntelligence": true,
            "EnableContextualRanking": true,
            "EnableNativePowerShellCompletion": true,
            "EnableNativePowerShellPredictor": true
          }
        }
        """;

        WorkCtlSettings? parsed = System.Text.Json.JsonSerializer.Deserialize<WorkCtlSettings>(json, WorkCtlSettingsStore.SerializerOptions);
        Assert.NotNull(parsed);
        Assert.Null(parsed!.UnknownFields);
        Assert.Null(parsed.Intelligence.UnknownFields);
        Assert.True(parsed.Intelligence.EnableNativePowerShellCompletion);
        Assert.True(parsed.Intelligence.EnableNativePowerShellPredictor);
        Assert.Equal("Graphite", parsed.Appearance.Theme);
    }

    [Fact]
    public void NativeShellPrefixRelevance_WctlSt_ReturnsOnlyExactPrefix()
    {
        var svc = new StructuredCompletionService();
        var settings = new IntelligenceSettings
        {
            EnableCommandKnowledge = true,
            EnableWorkspaceContextIntelligence = true,
            EnableContextualRanking = true,
            EnableNativePowerShellCompletion = true,
            EnableNativePowerShellPredictor = true
        };

        var req = new StructuredCompletionRequest(
            CommandBuffer: "wctl st",
            CursorPosition: 7,
            Shell: CompletionShellKind.PowerShell7,
            SessionId: "rel-sess",
            WorkspaceId: "rel-ws",
            TerminalCwd: null,
            ActiveProjectId: null,
            ActiveProjectRoot: null,
            VerificationProjectId: null,
            ContextGeneration: 1,
            Mode: CompletionSurfaceMode.NativeShell,
            MaxItems: 12,
            EnableCommandKnowledge: true,
            IncludeWorkspaceContext: true,
            EnableContextualRanking: true);

        StructuredCompletionResult res = svc.Complete(req, settings);
        Assert.Single(res.Candidates);
        Assert.Equal("status", res.Candidates[0].InsertText);
        Assert.Equal("atus", res.InlineGhostSuffix);
        Assert.DoesNotContain(res.Candidates, c => c.InsertText is "assist-context" or "suggest" or "workspace-context");

        // Terminal/Guide surface keeps fuzzy matching intact
        var terminalRes = svc.Complete(req with { Mode = CompletionSurfaceMode.Terminal }, settings);
        Assert.True(terminalRes.Candidates.Count > 1);
    }

    [Fact]
    public void WorkspaceAndPaneRenamePinningAndBulkClose_PreservesIdsAndProtectsPinnedItems()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkCtlNext.Workspaces.WorkspaceTabState ws1 = engine.CreateWorkspaceTab("Alpha", WorkCtlNext.Workspaces.WorkspacePaneType.Terminal, projectId: "proj-a", workingDirectory: @"C:\Alpha");
        WorkCtlNext.Workspaces.WorkspaceTabState ws2 = engine.CreateWorkspaceTab("Beta", WorkCtlNext.Workspaces.WorkspacePaneType.Terminal, projectId: "proj-b", workingDirectory: @"C:\Beta");
        WorkCtlNext.Workspaces.WorkspaceTabState ws3 = engine.CreateWorkspaceTab("Gamma", WorkCtlNext.Workspaces.WorkspacePaneType.Terminal, projectId: "proj-c", workingDirectory: @"C:\Gamma");

        string origWsId = ws1.WorkspaceId;
        Assert.True(engine.RenameWorkspace(ws1.WorkspaceId, "  Custom\r\nAlpha  "));
        Assert.Equal(origWsId, ws1.WorkspaceId);
        Assert.Equal("proj-a", ws1.ProjectId);
        Assert.Equal("CustomAlpha", ws1.DisplayName);

        Assert.False(engine.RenameWorkspace(ws1.WorkspaceId, "   "));
        Assert.True(engine.SetWorkspacePinned(ws1.WorkspaceId, true));

        // Pinning protects ws1 from bulk close of Beta's "Others" and "ToLeft"
        Assert.Empty(engine.GetWorkspaceBulkCloseTargets(ws2.WorkspaceId, WorkCtlNext.Workspaces.BulkCloseScope.ToLeft));
        var othersOfBeta = engine.GetWorkspaceBulkCloseTargets(ws2.WorkspaceId, WorkCtlNext.Workspaces.BulkCloseScope.Others);
        Assert.Single(othersOfBeta);
        Assert.Equal(ws3.WorkspaceId, othersOfBeta[0].WorkspaceId);

        // Export & restore preserves CustomName and IsPinned without cloning live session IDs
        var persisted = engine.ExportMetadata(ws1);
        Assert.Equal("CustomAlpha", persisted.CustomName);
        Assert.True(persisted.IsPinned);
        var (restored, usedFallback, _) = engine.RestoreFromPersistedMetadata(persisted);
        Assert.False(usedFallback);
        Assert.Equal("CustomAlpha", restored.DisplayName);
        Assert.True(restored.IsPinned);
        Assert.Equal("proj-a", restored.ProjectId);

        // Pane rename & pinning inside tab group preserves PaneId/WorkingDirectory and protects from bulk close
        var grp = DynamicWorkspaceEngine.EnumerateGroups(ws2.Root).First();
        var paneA = grp.Tabs[0];
        Assert.True(engine.AddInternalTab(ws2, grp.GroupId, WorkCtlNext.Workspaces.WorkspacePaneType.Terminal, workingDirectory: @"C:\Beta").Succeeded);
        Assert.True(engine.AddInternalTab(ws2, grp.GroupId, WorkCtlNext.Workspaces.WorkspacePaneType.Terminal, workingDirectory: @"C:\Beta").Succeeded);
        var paneB = grp.Tabs[1];
        var paneC = grp.Tabs[2];

        Assert.True(engine.RenamePane(ws2, paneA.PaneId, "Main Shell"));
        Assert.True(engine.SetPanePinned(ws2, paneA.PaneId, true));
        var updatedPaneA = grp.Tabs.First(t => t.PaneId == paneA.PaneId);
        Assert.Equal("Main Shell", updatedPaneA.DisplayTitle);
        Assert.Equal(paneA.PaneId, updatedPaneA.PaneId);
        Assert.Equal(@"C:\Beta", updatedPaneA.WorkingDirectory);

        var tabTargets = DynamicWorkspaceEngine.GetTabBulkCloseTargets(ws2, grp.GroupId, paneB.PaneId, WorkCtlNext.Workspaces.BulkCloseScope.Others);
        Assert.Single(tabTargets);
        Assert.Equal(paneC.PaneId, tabTargets[0].PaneId);
    }

    [Fact]
    public void PrebuiltPathOverlayIndex_MatchesInstalledToolsAndRespectsDiskOnlyNegativeControl()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wctl-overlay-test-{Guid.NewGuid():N}");
        string fakeUserProfile = Path.Combine(tempRoot, "user");
        string fakeShims = Path.Combine(fakeUserProfile, "scoop", "shims");
        string emptyDir = Path.Combine(tempRoot, "empty");
        Directory.CreateDirectory(fakeShims);
        Directory.CreateDirectory(emptyDir);
        File.WriteAllText(Path.Combine(fakeShims, "utavo.exe"), string.Empty);

        try
        {
            var discovery = new ProviderKnowledgeDiscoveryService(new ProcessRunner());

            // Negative control: utavo exists on disk under fakeShims, NOT in sessionPath -> Unavailable
            var negOverlay = discovery.BuildSessionScopedCatalogOverlay(emptyDir, userProfileOverride: fakeUserProfile);
            Assert.Equal(CommandAvailabilityState.Unavailable, negOverlay["utavo"].Availability);
            Assert.Equal("DiskOnlyNotOnSessionPath", negOverlay["utavo"].ResolutionKind);

            // Positive control: fakeShims IS in sessionPath -> Installed
            var posOverlay = discovery.BuildSessionScopedCatalogOverlay(fakeShims, userProfileOverride: fakeUserProfile);
            Assert.Equal(CommandAvailabilityState.Installed, posOverlay["utavo"].Availability);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CtrlWCloseTabOwnership_ProtectsNeovimAlternateScreenForegroundAndUnknown()
    {
        var promptReady = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.PromptReady, false, false, 0, false);
        var altScreen = new TerminalInputStateSnapshot(true, false, false, ShellPromptState.Unknown, false, false, 0, false);
        var fgApp = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.CommandRunning, true, false, 0, false);
        var unknown = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.Unknown, false, false, 0, false);
        var scrollback = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.PromptReady, false, false, 10, false);
        var selection = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.PromptReady, false, true, 0, false);

        // Allowed when WorkCtl owns prompt / selection / scrollback and EnableCtrlWCloseTab is true
        Assert.True(TerminalInputOwnership.ShouldWorkCtlHandleCloseTabShortcut(promptReady, isEditorPane: false, enableCtrlWCloseTabInTerminal: true));
        Assert.True(TerminalInputOwnership.ShouldWorkCtlHandleCloseTabShortcut(scrollback, isEditorPane: false, enableCtrlWCloseTabInTerminal: true));
        Assert.True(TerminalInputOwnership.ShouldWorkCtlHandleCloseTabShortcut(selection, isEditorPane: false, enableCtrlWCloseTabInTerminal: true));

        // Never intercepted in Neovim/editor, alternate screen, foreground app, or Unknown state
        Assert.False(TerminalInputOwnership.ShouldWorkCtlHandleCloseTabShortcut(promptReady, isEditorPane: true, enableCtrlWCloseTabInTerminal: true));
        Assert.False(TerminalInputOwnership.ShouldWorkCtlHandleCloseTabShortcut(altScreen, isEditorPane: false, enableCtrlWCloseTabInTerminal: true));
        Assert.False(TerminalInputOwnership.ShouldWorkCtlHandleCloseTabShortcut(fgApp, isEditorPane: false, enableCtrlWCloseTabInTerminal: true));
        Assert.False(TerminalInputOwnership.ShouldWorkCtlHandleCloseTabShortcut(unknown, isEditorPane: false, enableCtrlWCloseTabInTerminal: true));

        // Configurable off for PSReadLine Emacs Ctrl+W users
        Assert.False(TerminalInputOwnership.ShouldWorkCtlHandleCloseTabShortcut(promptReady, isEditorPane: false, enableCtrlWCloseTabInTerminal: false));
    }

    [Fact]
    public void WindowCtrlWRoutingGuard_FailsClosedOnDisabledChromeMissingCanvasOverlayContextMenuAndNeovim()
    {
        var promptReady = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.PromptReady, false, false, 0, false);
        var altScreen = new TerminalInputStateSnapshot(true, false, false, ShellPromptState.Unknown, false, false, 0, false);
        var fgApp = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.CommandRunning, true, false, 0, false);
        var unknown = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.Unknown, false, false, 0, false);

        // 1. Disabled in Settings MUST fail closed even on surface pane or chrome focus
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: false, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: false, isActivePaneEditor: false, activeTerminalSnapshot: null));
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: false, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: false, activeTerminalSnapshot: promptReady));

        // 2. Modal/overlay, text input, and context menu MUST fail closed
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: true, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: false, activeTerminalSnapshot: promptReady));
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: false, isTextInputFocused: true, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: false, activeTerminalSnapshot: promptReady));
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: true,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: false, activeTerminalSnapshot: promptReady));

        // 3. Terminal/Editor pane with missing/detached canvas snapshot MUST fail closed
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: false, activeTerminalSnapshot: null));

        // 4. Neovim/Editor, foreground app, alternate screen, and Unknown MUST fail closed
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: true, activeTerminalSnapshot: promptReady));
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: false, activeTerminalSnapshot: altScreen));
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: false, activeTerminalSnapshot: fgApp));
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: false, activeTerminalSnapshot: unknown));

        // 5. WorkCtl-owned PromptReady terminal or non-terminal surface pane succeeds when enabled & clean
        Assert.True(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true, isActivePaneEditor: false, activeTerminalSnapshot: promptReady));
        Assert.True(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true, isModalOrOverlayOpen: false, isTextInputFocused: false, isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: false, isActivePaneEditor: false, activeTerminalSnapshot: null));
    }

    [Fact]
    public void StalePaneCloseLookup_DoesNotFallbackToUnrelatedActiveWorkspace()
    {
        var engine = new DynamicWorkspaceEngine();
        var ws1 = engine.CreateWorkspaceTab("WS-One", WorkCtlNext.Workspaces.WorkspacePaneType.Terminal);
        var ws2 = engine.CreateWorkspaceTab("WS-Two", WorkCtlNext.Workspaces.WorkspacePaneType.Terminal);
        string stalePaneId = DynamicWorkspaceEngine.EnumerateGroups(ws1.Root).First().Tabs[0].PaneId;

        // Close ws1's pane so stalePaneId is no longer present anywhere; ws2 becomes active
        Assert.True(engine.ClosePane(ws1, stalePaneId).Closed);
        Assert.Equal(ws2.WorkspaceId, engine.ActiveWorkspace?.WorkspaceId);

        // Stale lookup across all workspaces MUST return null (never fall back to ActiveWorkspace ws2)
        var resolved = engine.Workspaces.FirstOrDefault(w => engine.FindPaneById(w, stalePaneId).Pane is not null);
        Assert.Null(resolved);
        Assert.Equal(1, DynamicWorkspaceEngine.CountPanes(ws2.Root));
    }

    [Fact]
    public void WorkstationIdentityFormatter_FormatsCleanWindowTitlesAndHidesShellPaths()
    {
        Assert.Equal("WorkCtl", WorkstationIdentityFormatter.ProductName);
        Assert.Equal("Intelligent Developer Workstation", WorkstationIdentityFormatter.ProductDescription);

        // Unassigned / generic workspace -> "WorkCtl"
        Assert.Equal("WorkCtl", WorkstationIdentityFormatter.FormatWindowTitle(null, null));
        Assert.Equal("WorkCtl", WorkstationIdentityFormatter.FormatWindowTitle(null, "Terminal", isCustomOrAssignedWorkspace: false));
        Assert.Equal("WorkCtl", WorkstationIdentityFormatter.FormatWindowTitle(null, @"C:\Users\hp\scoop\apps\pwsh\current\pwsh.exe", isCustomOrAssignedWorkspace: true));

        // Custom / assigned workspace -> "<Workspace> — WorkCtl"
        Assert.Equal("Build & QA \u2014 WorkCtl", WorkstationIdentityFormatter.FormatWindowTitle(null, "Build & QA", isCustomOrAssignedWorkspace: true));

        // Assigned project takes precedence -> "<Project> — WorkCtl"
        Assert.Equal("WorkCtlNext \u2014 WorkCtl", WorkstationIdentityFormatter.FormatWindowTitle("WorkCtlNext", "Build & QA", isCustomOrAssignedWorkspace: true));

        // Shell exe path stays accessible in tooltip details
        string tooltip = WorkstationIdentityFormatter.FormatShellDetailsTooltip("PS7 #1", @"C:\scoop\pwsh.exe", @"E:\Workspace", "WorkCtlNext");
        Assert.Contains("pwsh.exe", tooltip);
        Assert.Contains("WorkCtlNext", tooltip);
    }

    [Fact]
    public void DedicatedApplicationIcon_ContainsAllRequiredMultiResolutionFrames()
    {
        string? dir = AppContext.BaseDirectory;
        string? icoPath = null;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir, "src", "WorkCtlTerminal", "Assets", "workctl.ico");
            if (File.Exists(candidate))
            {
                icoPath = candidate;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(icoPath);
        byte[] bytes = File.ReadAllBytes(icoPath!);
        Assert.True(bytes.Length > 1000);
        Assert.Equal(0, BitConverter.ToUInt16(bytes, 0)); // Reserved
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 2)); // Type = ICO
        int count = BitConverter.ToUInt16(bytes, 4);
        Assert.Equal(7, count);

        var widths = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int entryOffset = 6 + i * 16;
            int w = bytes[entryOffset] == 0 ? 256 : bytes[entryOffset];
            widths.Add(w);
        }
        Assert.Equal(new[] { 16, 24, 32, 48, 64, 128, 256 }, widths);
    }

    [Fact]
    public void GuideContextResolver_NeverFallsBackToFirstUnrelatedProjectAndHandlesSwitchAndAmbiguity()
    {
        // Disposable negative-control unrelated project at index 0 (mirrors Aegic NFC Security Agent defect)
        var unrelatedFirst = new ProjectCardModel(
            ProjectId: "aaa-negative-control",
            DisplayName: "AAA Unrelated Negative Control",
            RootPath: @"C:\Disposable\UnrelatedFirst",
            Category: "active",
            RegistrationStatus: "Registered",
            Freshness: "Live",
            GitBranch: null,
            GitIsDirty: false,
            IsWorktree: false,
            RuntimeProvider: "none",
            RuntimeSummary: "none",
            DeclaredActions: [],
            DocPaths: [],
            HasUlvoConnector: false);

        var realProject = new ProjectCardModel(
            ProjectId: "demo-app",
            DisplayName: "Demo App",
            RootPath: @"C:\Disposable\DemoApp",
            Category: "active",
            RegistrationStatus: "Registered",
            Freshness: "Live",
            GitBranch: "main",
            GitIsDirty: false,
            IsWorktree: false,
            RuntimeProvider: "dotnet",
            RuntimeSummary: "dotnet 10",
            DeclaredActions: ["test", "build"],
            DocPaths: [],
            HasUlvoConnector: false);

        var duplicateRootProject = realProject with
        {
            ProjectId = "demo-app-duplicate",
            DisplayName = "Demo App Duplicate"
        };

        // 1. Unassigned workspace + CWD outside any project -> MUST stay Unassigned (NEVER pick index 0)
        GuideContextResolution unassigned = GuideContextResolver.Resolve(
            activeWorkspaceProjectId: null,
            activeWorkspaceProjectRoot: null,
            activeTerminalCwd: @"C:\Disposable\NeutralFolder",
            knownProjects: [unrelatedFirst, realProject]);
        Assert.Equal(GuideContextKind.Unassigned, unassigned.Kind);
        Assert.Null(unassigned.Project);
        Assert.Equal("General command guide", unassigned.HeaderContextText);
        Assert.Contains("No project assigned", unassigned.SubtitleText);
        Assert.DoesNotContain("AAA Unrelated Negative Control", unassigned.SubtitleText);

        // 2. Assigned workspace project -> exact project
        GuideContextResolution assigned = GuideContextResolver.Resolve(
            activeWorkspaceProjectId: "demo-app",
            activeWorkspaceProjectRoot: null,
            activeTerminalCwd: @"C:\Disposable\NeutralFolder",
            knownProjects: [unrelatedFirst, realProject]);
        Assert.Equal(GuideContextKind.AssignedProject, assigned.Kind);
        Assert.Equal("Demo App", assigned.Project?.DisplayName);
        Assert.Equal("dotnet", assigned.ActiveRuntimeFamily);

        // 3. CWD inside project root -> switches dynamically to matching project
        GuideContextResolution byCwd = GuideContextResolver.Resolve(
            activeWorkspaceProjectId: null,
            activeWorkspaceProjectRoot: null,
            activeTerminalCwd: @"C:\Disposable\DemoApp\src",
            knownProjects: [unrelatedFirst, realProject]);
        Assert.Equal(GuideContextKind.AssignedProject, byCwd.Kind);
        Assert.Equal("Demo App", byCwd.Project?.DisplayName);

        // 4. Ambiguous CWD matching two distinct projects sharing a root -> surfaces ambiguity
        GuideContextResolution ambiguous = GuideContextResolver.Resolve(
            activeWorkspaceProjectId: null,
            activeWorkspaceProjectRoot: null,
            activeTerminalCwd: @"C:\Disposable\DemoApp\src",
            knownProjects: [unrelatedFirst, realProject, duplicateRootProject]);
        Assert.Equal(GuideContextKind.Ambiguous, ambiguous.Kind);
        Assert.Null(ambiguous.Project);
        Assert.Equal(2, ambiguous.AmbiguousMatches.Count);
        Assert.Contains("Ambiguous", ambiguous.SubtitleText);
    }

    [Fact]
    public void GuideCatalogEmptyQuery_PopulatesVerifiedCommandsEvenWhenRuntimeIsNoneAndLabelsUnavailableTools()
    {
        var toolStatuses = new Dictionary<string, GuideCatalog.GuideToolStatus>(StringComparer.OrdinalIgnoreCase)
        {
            ["wsctl"] = GuideCatalog.GuideToolStatus.InstalledVerified,
            ["ulvo"] = GuideCatalog.GuideToolStatus.Unavailable
        };

        // Regression: runtimeFamilies = ["none"] previously returned 0 entries!
        var hitsNone = GuideCatalog.SearchContextual(
            query: string.Empty,
            runtimeFamilies: ["none"],
            toolStatuses: toolStatuses,
            limit: 50);
        Assert.NotEmpty(hitsNone);
        Assert.Contains(hitsNone, h => h.Entry.Provider.Equals("ulvo", StringComparison.OrdinalIgnoreCase) && h.ToolStatus == GuideCatalog.GuideToolStatus.Unavailable);
        Assert.Contains(hitsNone, h => h.Entry.Provider.Equals("wsctl", StringComparison.OrdinalIgnoreCase) && h.ToolStatus == GuideCatalog.GuideToolStatus.InstalledVerified);

        // Empty query with no runtime filter also returns populated verified commands
        var hitsGeneral = GuideCatalog.SearchContextual(
            query: string.Empty,
            runtimeFamilies: null,
            toolStatuses: toolStatuses,
            limit: 50);
        Assert.NotEmpty(hitsGeneral);
    }

    [Fact]
    public void WindowLevelCtrlWGuard_FailsClosedWhenNoActivePaneExists()
    {
        var promptReady = new TerminalInputStateSnapshot(false, false, false, ShellPromptState.PromptReady, false, false, 0, false);

        // Empty workspace or missing active pane MUST fail closed even if surface flags look clean
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true,
            isModalOrOverlayOpen: false,
            isTextInputFocused: false,
            isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: false,
            isActivePaneEditor: false,
            activeTerminalSnapshot: null,
            hasActivePane: false));

        // Even with a PromptReady terminal snapshot, missing active pane MUST fail closed
        Assert.False(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true,
            isModalOrOverlayOpen: false,
            isTextInputFocused: false,
            isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: true,
            isActivePaneEditor: false,
            activeTerminalSnapshot: promptReady,
            hasActivePane: false));

        // Explicit active non-terminal surface pane succeeds when clean (regardless of background terminal state)
        Assert.True(TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
            enableCtrlWCloseTab: true,
            isModalOrOverlayOpen: false,
            isTextInputFocused: false,
            isContextMenuOpen: false,
            isActivePaneTerminalOrEditor: false,
            isActivePaneEditor: false,
            activeTerminalSnapshot: null,
            hasActivePane: true));
    }

    private sealed class FakeHitNode
    {
        public string Name { get; init; } = string.Empty;
        public HitTestNodeKind Kind { get; init; }
        public bool IsTerminalCanvas { get; init; }
        public bool IsScrollableHorizontalViewer { get; init; }
        public FakeHitNode? VisualParent { get; set; }
        public FakeHitNode? LogicalParent { get; set; }
    }

    [Fact]
    public void HorizontalScrollHitTestPolicy_SafelyTraversesVisualVisual3DContentElementNestedDisconnectedAndExcludesTerminal()
    {
        static FakeHitNode? Resolve(FakeHitNode? start) =>
            HorizontalScrollHitTestPolicy.ResolveScrollTarget(
                startNode: start,
                classifyNode: n => n.Kind,
                isExcludedTerminalCanvas: n => n.IsTerminalCanvas,
                isScrollableHorizontalViewer: n => n.IsScrollableHorizontalViewer,
                getVisualParent: n =>
                {
                    // Guard: VisualTreeHelper.GetParent MUST NEVER be invoked on ContentElement or Other
                    Assert.True(
                        n.Kind is HitTestNodeKind.Visual or HitTestNodeKind.Visual3D,
                        $"getVisualParent was illegally invoked on {n.Kind} node '{n.Name}'");
                    return n.VisualParent;
                },
                getLogicalOrContentParent: n => n.LogicalParent);

        // 1. Visual target -> walks visual parent to scrollable ScrollViewer
        var outerScroll = new FakeHitNode { Name = "OuterScroll", Kind = HitTestNodeKind.Visual, IsScrollableHorizontalViewer = true };
        var innerScroll = new FakeHitNode { Name = "InnerScroll", Kind = HitTestNodeKind.Visual, IsScrollableHorizontalViewer = true, VisualParent = outerScroll };
        var visualLeaf = new FakeHitNode { Name = "VisualLeaf", Kind = HitTestNodeKind.Visual, VisualParent = innerScroll };
        Assert.Same(innerScroll, Resolve(visualLeaf));

        // 2. Nested scroll containers -> skips non-scrollable inner viewer and picks outer scrollable viewer
        var nonScrollableInner = new FakeHitNode { Name = "NonScrollableInner", Kind = HitTestNodeKind.Visual, IsScrollableHorizontalViewer = false, VisualParent = outerScroll };
        var nestedChild = new FakeHitNode { Name = "NestedChild", Kind = HitTestNodeKind.Visual, VisualParent = nonScrollableInner };
        Assert.Same(outerScroll, Resolve(nestedChild));

        // 3. Visual3D target -> safely uses visual parent path to reach scrollable viewer
        var viewport3D = new FakeHitNode { Name = "Viewport3D", Kind = HitTestNodeKind.Visual, VisualParent = outerScroll };
        var visual3DLeaf = new FakeHitNode { Name = "ModelVisual3D", Kind = HitTestNodeKind.Visual3D, VisualParent = viewport3D };
        Assert.Same(outerScroll, Resolve(visual3DLeaf));

        // 4. ContentElement target (e.g., Run inside TextBlock inside ScrollViewer) -> NEVER calls getVisualParent on ContentElement
        var textBlock = new FakeHitNode { Name = "TextBlock", Kind = HitTestNodeKind.Visual, VisualParent = innerScroll };
        var span = new FakeHitNode { Name = "Span", Kind = HitTestNodeKind.ContentElement, LogicalParent = textBlock };
        var run = new FakeHitNode { Name = "Run", Kind = HitTestNodeKind.ContentElement, LogicalParent = span };
        Assert.Same(innerScroll, Resolve(run));

        // 5. Other non-Visual DependencyObject -> NEVER calls getVisualParent, uses logical parent
        var otherObj = new FakeHitNode { Name = "CustomObject", Kind = HitTestNodeKind.Other, LogicalParent = textBlock };
        Assert.Same(innerScroll, Resolve(otherObj));

        // 6. Disconnected / null / cyclic targets -> safely return null without throwing or looping
        Assert.Null(Resolve(null));
        var disconnected = new FakeHitNode { Name = "Disconnected", Kind = HitTestNodeKind.ContentElement };
        Assert.Null(Resolve(disconnected));
        var cycleA = new FakeHitNode { Name = "CycleA", Kind = HitTestNodeKind.Visual };
        var cycleB = new FakeHitNode { Name = "CycleB", Kind = HitTestNodeKind.Visual, VisualParent = cycleA };
        cycleA.VisualParent = cycleB;
        Assert.Null(Resolve(cycleA));

        // 7. TerminalCanvasControl exclusion -> returns null even when nested inside a scrollable ScrollViewer
        var terminalCanvas = new FakeHitNode { Name = "TerminalCanvas", Kind = HitTestNodeKind.Visual, IsTerminalCanvas = true, VisualParent = outerScroll };
        var terminalChild = new FakeHitNode { Name = "TerminalChild", Kind = HitTestNodeKind.Visual, VisualParent = terminalCanvas };
        Assert.Null(Resolve(terminalCanvas));
        Assert.Null(Resolve(terminalChild));
    }
}
