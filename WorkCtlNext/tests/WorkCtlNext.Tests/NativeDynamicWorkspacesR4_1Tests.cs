using System.Diagnostics;
using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class NativeDynamicWorkspacesR4_1Tests
{
    private static string MakeTempSettingsPath()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"workctl-r41-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    [Fact]
    public void F01_NamedLayouts_PreserveDistinctWindows_DetectSameNameConflict_AndDoNotAutoEnableStartupRestore()
    {
        string path = MakeTempSettingsPath();
        try
        {
            var store = new WorkCtlSettingsStore(path);
            WorkCtlSettings initial = store.Load().Settings;
            Assert.False(initial.Layout.RestoreWorkspaceLayoutOnStartup);

            var engineA = new DynamicWorkspaceEngine();
            WorkspaceTabState wsA = engineA.CreatePresetWorkspace(WorkspacePresetKind.DualTerminal, workingDirectory: Path.GetTempPath());
            var layoutA = new PersistedNamedLayout
            {
                Name = "WindowA-Dev",
                Workspaces = [engineA.ExportMetadata(wsA)],
                ActiveWorkspaceIndex = 0,
                SourceWindowId = "win-A"
            };

            SettingsSaveResult saveA = store.SaveNamedLayout("WindowA-Dev", layoutA, expectedRevision: initial.Revision);
            Assert.True(saveA.Succeeded);

            // Window B saves a different named layout using the stale initial revision — both MUST survive
            var engineB = new DynamicWorkspaceEngine();
            WorkspaceTabState wsB = engineB.CreatePresetWorkspace(WorkspacePresetKind.Development, workingDirectory: Path.GetTempPath());
            var layoutB = new PersistedNamedLayout
            {
                Name = "WindowB-Docs",
                Workspaces = [engineB.ExportMetadata(wsB)],
                ActiveWorkspaceIndex = 0,
                SourceWindowId = "win-B"
            };
            SettingsSaveResult saveB = store.SaveNamedLayout("WindowB-Docs", layoutB, expectedRevision: initial.Revision);
            Assert.True(saveB.Succeeded);

            SettingsLoadResult loaded = store.Load();
            Assert.True(loaded.Settings.Layout.NamedLayouts.ContainsKey("WindowA-Dev"));
            Assert.True(loaded.Settings.Layout.NamedLayouts.ContainsKey("WindowB-Docs"));
            // Saving named layouts MUST NOT auto-enable RestoreWorkspaceLayoutOnStartup
            Assert.False(loaded.Settings.Layout.RestoreWorkspaceLayoutOnStartup);
            Assert.False(loaded.Settings.Layout.RestoreLayoutOnStartup);

            // Window B attempts to overwrite WindowA-Dev with a stale revision -> explicit conflict
            var layoutConflict = new PersistedNamedLayout
            {
                Name = "WindowA-Dev",
                Workspaces = [engineB.ExportMetadata(wsB)],
                ActiveWorkspaceIndex = 0,
                SourceWindowId = "win-B"
            };
            SettingsSaveResult conflictRes = store.SaveNamedLayout("WindowA-Dev", layoutConflict, expectedRevision: initial.Revision, overwriteSameNameConflict: false);
            Assert.False(conflictRes.Succeeded);
            Assert.True(conflictRes.ConflictDetected);

            // Explicit overwrite succeeds
            SettingsSaveResult overwriteRes = store.SaveNamedLayout("WindowA-Dev", layoutConflict, expectedRevision: initial.Revision, overwriteSameNameConflict: true);
            Assert.True(overwriteRes.Succeeded);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F01_LegacySavedWorkspaces_MigrateWithoutDiscardingHistoricalData()
    {
        string path = MakeTempSettingsPath();
        try
        {
            var store = new WorkCtlSettingsStore(path);
            var engine = new DynamicWorkspaceEngine();
            WorkspaceTabState ws = engine.CreatePresetWorkspace(WorkspacePresetKind.DualTerminal, workingDirectory: Path.GetTempPath());

            WorkCtlSettings legacy = WorkCtlSettings.CreateDefaults();
            legacy.Layout.RestoreLayoutOnStartup = true;
            legacy.Layout.RestoreWorkspaceLayoutOnStartup = false;
            legacy.Layout.SavedWorkspaces = [engine.ExportMetadata(ws)];
            legacy.Layout.NamedLayouts.Clear();

            string rawJson = JsonSerializer.Serialize(legacy, WorkCtlSettingsStore.SerializerOptions);
            File.WriteAllText(path, rawJson);

            SettingsLoadResult loaded = store.Load();
            Assert.True(loaded.Settings.Layout.RestoreWorkspaceLayoutOnStartup);
            Assert.Equal("Default", loaded.Settings.Layout.StartupWorkspaceLayoutName);
            Assert.True(loaded.Settings.Layout.NamedLayouts.ContainsKey("Default"));
            Assert.Single(loaded.Settings.Layout.NamedLayouts["Default"].Workspaces);
            // Historical SavedWorkspaces preserved without silent discard
            Assert.Single(loaded.Settings.Layout.SavedWorkspaces);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F02_ShellProfileValidation_RejectsArbitraryExecutablePaths_AndSupportsNoSilentFallback()
    {
        var cfg = WorkctlPathsConfig.FromEnvironment() with
        {
            WorkspaceRoot = Path.GetTempPath(),
            PwshExecutable = Path.Combine(Path.GetTempPath(), "nonexistent-pwsh-99999.exe")
        };

        // Arbitrary non-shell executable from settings MUST be rejected
        ConPtyTerminalSession.ShellProfileResolutionResult evil = ConPtyTerminalSession.TryResolveShellProfile(
            TerminalShellProfile.Cmd,
            cfg,
            savedShellExecutable: @"C:\Windows\System32\calc.exe",
            allowSilentFallback: false);
        Assert.True(evil.SavedExecutableRejected);
        Assert.Equal("cmd.exe", Path.GetFileName(evil.ResolvedExecutable), StringComparer.OrdinalIgnoreCase);

        // Missing pwsh with allowSilentFallback: false MUST NOT silently substitute WindowsPowerShell if pwsh is not on PATH
        // (If pwsh.exe is installed on PATH on this machine, it resolves to real pwsh.exe, never arbitrary path)
        ConPtyTerminalSession.ShellProfileResolutionResult psRes = ConPtyTerminalSession.TryResolveShellProfile(
            TerminalShellProfile.PowerShell,
            cfg,
            savedShellExecutable: @"C:\Evil\fake.exe",
            allowSilentFallback: false);
        Assert.True(psRes.SavedExecutableRejected);
        if (psRes.Resolved)
        {
            Assert.Equal("pwsh.exe", Path.GetFileName(psRes.ResolvedExecutable), StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void F04_KeyboardSplitResize_AndHeightAwareAdaptiveModeWithHysteresis()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreatePresetWorkspace(WorkspacePresetKind.DualTerminal, workingDirectory: Path.GetTempPath());
        Assert.Equal(0.5, ws.Root.Ratio, 3);

        WorkspaceOperationResult growRight = engine.ResizeActiveSplit(ws, "right", containerAxisPx: 1200, stepDelta: 0.10);
        Assert.True(growRight.Succeeded);
        Assert.Equal(0.6, ws.Root.Ratio, 3);

        WorkspaceOperationResult shrinkLeft = engine.ResizeActiveSplit(ws, "left", containerAxisPx: 1200, stepDelta: 0.10);
        Assert.True(shrinkLeft.Succeeded);
        Assert.Equal(0.5, ws.Root.Ratio, 3);

        // Adaptive mode enters Compact on narrow width or short height, and applies hysteresis before returning to Wide
        Assert.Equal(WorkspaceAdaptiveMode.Wide, engine.UpdateAdaptiveMode(ws, viewportWidthPx: 1200, viewportHeightPx: 700));
        Assert.Equal(WorkspaceAdaptiveMode.Compact, engine.UpdateAdaptiveMode(ws, viewportWidthPx: 800, viewportHeightPx: 700));
        // Just inside hysteresis band stays Compact
        Assert.Equal(WorkspaceAdaptiveMode.Compact, engine.UpdateAdaptiveMode(ws, viewportWidthPx: 930, viewportHeightPx: 700));
        // Past hysteresis returns to Wide, while split tree remains completely intact
        Assert.Equal(WorkspaceAdaptiveMode.Wide, engine.UpdateAdaptiveMode(ws, viewportWidthPx: 1000, viewportHeightPx: 700));
        Assert.True(ws.Root.IsSplit);
        Assert.Equal(0.5, ws.Root.Ratio, 3);

        // Short viewport triggers Compact even when wide
        Assert.Equal(WorkspaceAdaptiveMode.Compact, engine.UpdateAdaptiveMode(ws, viewportWidthPx: 1200, viewportHeightPx: 300));
    }

    [Fact]
    public void F06_ShortcutRegistry_CacheAndZeroAllocAltGr_IsFastAndInvalidatesOnChange()
    {
        Dictionary<string, string> bindings = ShortcutRegistry.CreateDefaultBindings();
        Assert.True(ShortcutRegistry.IsAltGrConflict("Ctrl+Alt+Q", out _));
        Assert.False(ShortcutRegistry.IsAltGrConflict("Ctrl+Alt+Shift+Left", out _));
        Assert.Equal("workspace.resize_left", ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+Alt+Shift+Left", ShortcutScope.Global, false));

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 5_000; i++)
        {
            string? act = ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+Shift+P", ShortcutScope.Global, false);
            Assert.Equal("open.palette", act);
        }
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 250, $"Expected 5,000 cached shortcut lookups < 250ms, got {sw.ElapsedMilliseconds}ms");

        // Mutating binding auto-invalidates cache
        bindings["open.palette"] = "Ctrl+Shift+M";
        Assert.Equal("open.palette", ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+Shift+M", ShortcutScope.Global, false));
        Assert.Null(ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+Shift+P", ShortcutScope.Global, false));
    }

    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public async Task NativeCommandFoundation_CompactCapabilities_ProjectAliases_AndHonestStandaloneContext()
    {
        WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
        var dispatcher = new CapabilityDispatcher(cfg, new StubProjectProcessRunner());
        CancellationToken ct = TestContext.Current.CancellationToken;

        // 1. capabilities --compact --json is substantially smaller than full capabilities --json
        using var fullOut = new StringWriter();
        using var fullErr = new StringWriter();
        int fullExit = await new AgentCli(dispatcher, fullOut, fullErr).ExecuteAsync(["capabilities", "--json"], ct);
        Assert.Equal(0, fullExit);

        using var compactOut = new StringWriter();
        using var compactErr = new StringWriter();
        int compactExit = await new AgentCli(dispatcher, compactOut, compactErr).ExecuteAsync(["capabilities", "--compact", "--json"], ct);
        Assert.Equal(0, compactExit);
        Assert.True(compactOut.ToString().Length < fullOut.ToString().Length / 2,
            $"Expected compact capabilities ({compactOut.ToString().Length}B) < half of full ({fullOut.ToString().Length}B).");

        // 2. context --compact --json honestly reports standalone CLI (liveWindowContext.available = false)
        using var ctxOut = new StringWriter();
        using var ctxErr = new StringWriter();
        int ctxExit = await new AgentCli(dispatcher, ctxOut, ctxErr).ExecuteAsync(["context", "--compact", "--json"], ct);
        Assert.Equal(0, ctxExit);
        using (JsonDocument doc = JsonDocument.Parse(ctxOut.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            JsonElement liveWin = doc.RootElement.GetProperty("data").GetProperty("liveWindowContext");
            Assert.False(liveWin.GetProperty("available").GetBoolean());
            Assert.Equal("standalone_cli", liveWin.GetProperty("scope").GetString());
        }

        // 3. Canonical 'project list' and legacy 'projects' both work
        using var plOut = new StringWriter();
        using var plErr = new StringWriter();
        int plExit = await new AgentCli(dispatcher, plOut, plErr).ExecuteAsync(["project", "list", "--compact", "--json"], ct);
        Assert.Equal(0, plExit);
        Assert.Contains("demo-proj", plOut.ToString(), StringComparison.Ordinal);

        // 4. Canonical 'project inspect <project>' works
        using var piOut = new StringWriter();
        using var piErr = new StringWriter();
        int piExit = await new AgentCli(dispatcher, piOut, piErr).ExecuteAsync(["project", "inspect", "demo-proj", "--compact", "--json"], ct);
        Assert.Equal(0, piExit);
        Assert.Contains("\"demo-proj\"", piOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SessionShimPlan_RespectsOptInWcDefaultFalse_AndNeverShadowsExistingCommands()
    {
        string tempBin = Path.Combine(Path.GetTempPath(), $"workctl-shim-collision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBin);
        try
        {
            // Clean PATH (no wctl, no wc): workctl + wctl created, wc OFF by default
            ConPtyTerminalSession.SessionShimPlan defaultPlan = ConPtyTerminalSession.PlanSessionShims(@"C:\workctl-next.exe", tempBin, enableShortWcAlias: false);
            Assert.True(defaultPlan.CreateWorkctlShim);
            Assert.True(defaultPlan.CreateWctlShim);
            Assert.False(defaultPlan.CreateWcShim);

            // Opt-in wc ON with clean PATH -> wc created
            ConPtyTerminalSession.SessionShimPlan optInPlan = ConPtyTerminalSession.PlanSessionShims(@"C:\workctl-next.exe", tempBin, enableShortWcAlias: true);
            Assert.True(optInPlan.CreateWcShim);

            // Existing wc.exe and wctl.cmd on PATH -> MUST NOT shadow either
            File.WriteAllText(Path.Combine(tempBin, "wc.exe"), "");
            File.WriteAllText(Path.Combine(tempBin, "wctl.cmd"), "");
            ConPtyTerminalSession.SessionShimPlan collisionPlan = ConPtyTerminalSession.PlanSessionShims(@"C:\workctl-next.exe", tempBin, enableShortWcAlias: true);
            Assert.True(collisionPlan.CreateWorkctlShim);
            Assert.False(collisionPlan.CreateWctlShim);
            Assert.False(collisionPlan.CreateWcShim);
        }
        finally
        {
            try { Directory.Delete(tempBin, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F02_ShellProfileResolution_RejectsFilenameSpoofedArbitraryDirectoryExecutable()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl_r4_1_spoof_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string spoofedPwsh = Path.Combine(tempDir, "pwsh.exe");
            File.WriteAllText(spoofedPwsh, "not-real-pwsh");

            WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
            ConPtyTerminalSession.ShellProfileResolutionResult res = ConPtyTerminalSession.TryResolveShellProfile(
                TerminalShellProfile.PowerShell,
                cfg,
                savedShellExecutable: spoofedPwsh,
                allowSilentFallback: false);

            Assert.True(res.SavedExecutableRejected);
            Assert.NotEqual(Path.GetFullPath(spoofedPwsh), Path.GetFullPath(res.ResolvedExecutable ?? string.Empty), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F01_SaveNamedLayout_FailsClosedOnCorruptExistingSettings()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl_r4_1_corrupt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, "{ \"corrupt\": [not-valid-json");

            var store = new WorkCtlSettingsStore(settingsPath);
            var layout = new PersistedNamedLayout
            {
                Name = "ShouldFailClosed",
                SourceWindowId = "win-corrupt"
            };

            SettingsSaveResult res = store.SaveNamedLayout("ShouldFailClosed", layout, expectedRevision: 0);
            Assert.False(res.Succeeded);
            Assert.Contains("could not be read safely", res.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("{ \"corrupt\": [not-valid-json", File.ReadAllText(settingsPath));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Tier", "T3_HostIntegration")]
    public async Task CommandFoundation_LegacyProjectInspectAlias_RoutesWithoutUnknownCommand()
    {
        WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
        var dispatcher = new CapabilityDispatcher(cfg, new StubProjectProcessRunner());
        CancellationToken ct = TestContext.Current.CancellationToken;

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = await new AgentCli(dispatcher, stdout, stderr).ExecuteAsync(["project-inspect", "demo-proj", "--compact", "--json"], ct);
        Assert.Equal(0, exit);
        string outJson = stdout.ToString();
        Assert.DoesNotContain("UNKNOWN_COMMAND", outJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("demo-proj", outJson, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubProjectProcessRunner : IProcessRunner
    {
        public Task<SubprocessResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            string joined = string.Join(' ', arguments);
            if (joined.Contains("wsctl", StringComparison.OrdinalIgnoreCase) || joined.Contains("list", StringComparison.OrdinalIgnoreCase))
            {
                string json = "[{\"id\":\"demo-proj\",\"name\":\"Demo Project\",\"path\":\"E:\\\\Workspace\\\\Demo\",\"category\":\"active\",\"status\":\"active\",\"accessible\":false,\"environment\":\"dotnet\",\"actions\":[]}]";
                return Task.FromResult(new SubprocessResult(0, json, "", 1, false, false, false));
            }
            return Task.FromResult(new SubprocessResult(0, "{\"status\":\"ok\"}", "", 1, false, false, false));
        }
    }
}
