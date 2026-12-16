using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class KeyboardProductivityR5_1Tests
{
    [Fact]
    public void F01_TwoInstanceNamedLayoutConcurrency_SavingUnrelatedLayoutNeverAdvancesStaleTargetRevision()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl-r51-f01-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new WorkCtlSettingsStore(Path.Combine(tempDir, "settings.json"));

            // Seed Development rev 1 on disk
            PersistedNamedLayout seedLayout = MakePersistedLayout("Development", "win-seed", "C:\\Work\\DevV1");
            SettingsSaveResult seedSave = store.SaveNamedLayout("Development", seedLayout, expectedRevision: 0, overwriteSameNameConflict: false, expectedLayoutRevision: 0);
            Assert.True(seedSave.Succeeded);
            Assert.Equal(1, seedSave.SavedLayoutRevision);

            // Instance A and Instance B both start and observe Development rev 1
            SettingsLoadResult loadA = store.Load();
            var trackerA = new NamedLayoutRevisionTracker();
            trackerA.InitializeFromStartupSettings(loadA.Settings);
            Assert.Equal(1, trackerA.GetExpectedRevision("Development"));

            SettingsLoadResult loadB = store.Load();
            var trackerB = new NamedLayoutRevisionTracker();
            trackerB.InitializeFromStartupSettings(loadB.Settings);
            Assert.Equal(1, trackerB.GetExpectedRevision("Development"));

            // Instance B updates Development -> rev 2
            PersistedNamedLayout devV2 = MakePersistedLayout("Development", "win-B", "C:\\Work\\DevV2");
            SettingsSaveResult saveB = store.SaveNamedLayout("Development", devV2, loadB.Settings.Revision, overwriteSameNameConflict: false, expectedLayoutRevision: trackerB.GetExpectedRevision("Development"));
            Assert.True(saveB.Succeeded);
            Assert.Equal(2, saveB.SavedLayoutRevision);
            trackerB.RecordSavedLayout("Development", saveB.SavedLayoutRevision);

            // Instance A saves an UNRELATED layout "Research" -> must NOT advance A's tracked revision for "Development"
            PersistedNamedLayout researchLayout = MakePersistedLayout("Research", "win-A", "C:\\Work\\Research");
            SettingsSaveResult saveResearch = store.SaveNamedLayout("Research", researchLayout, loadA.Settings.Revision, overwriteSameNameConflict: false, expectedLayoutRevision: trackerA.GetExpectedRevision("Research"));
            Assert.True(saveResearch.Succeeded);
            trackerA.RecordSavedLayout("Research", saveResearch.SavedLayoutRevision);

            // Verify F-01 invariant: Instance A still tracks Development at rev 1 (NOT rev 2)
            Assert.Equal(1, trackerA.GetExpectedRevision("Development"));

            // Even if Instance A restores Research, Development's tracked revision must remain 1
            SettingsLoadResult freshA = store.Load();
            trackerA.RecordLoadedOrRestoredLayout("Research", freshA.Settings.Layout.NamedLayouts["Research"].Revision);
            Assert.Equal(1, trackerA.GetExpectedRevision("Development"));

            // Instance A now attempts stale save of Development -> MUST detect conflict and preserve rev 2 on disk
            PersistedNamedLayout staleDevA = MakePersistedLayout("Development", "win-A-stale", "C:\\Work\\StaleA");
            SettingsSaveResult conflictSave = store.SaveNamedLayout("Development", staleDevA, freshA.Settings.Revision, overwriteSameNameConflict: false, expectedLayoutRevision: trackerA.GetExpectedRevision("Development"));
            Assert.False(conflictSave.Succeeded);
            Assert.True(conflictSave.ConflictDetected);
            Assert.Equal(2, conflictSave.DiskLayoutRevision);

            // Verify disk still holds Instance B's rev 2 intact
            SettingsLoadResult finalLoad = store.Load();
            Assert.Equal(2, finalLoad.Settings.Layout.NamedLayouts["Development"].Revision);
            Assert.Equal("win-B", finalLoad.Settings.Layout.NamedLayouts["Development"].SourceWindowId);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F02_SelectAll_IncludesScrollbackAndViewport_JoinsSoftWraps_AndRespectsAltScreen()
    {
        var buf = new VtTerminalBuffer(12, 4, 50);

        // Write 4 hard lines plus a soft-wrapped 20-char line so scrollback is populated
        buf.Feed("LINE_01\r\n");
        buf.Feed("LINE_02\r\n");
        buf.Feed("LINE_03\r\n");
        buf.Feed("LINE_04\r\n");
        buf.Feed("ABCDEFGHIJKLMNOPQRST\r\n"); // 20 chars in 12-col terminal -> soft wraps across 2 rows
        buf.Feed("\r\n"); // blank line
        buf.Feed("TAIL_LINE");

        Assert.True(buf.ScrollbackCount > 0);

        TerminalSelectionRange? sel = buf.CreateSelectAllSelection();
        Assert.NotNull(sel);
        Assert.True(buf.IsSelectionValid(sel!));

        (bool valid, string text) = buf.TryGetSelectionText(sel!);
        Assert.True(valid);
        Assert.Contains("LINE_01", text);
        Assert.Contains("LINE_04", text);
        Assert.Contains("ABCDEFGHIJKLMNOPQRST", text); // soft-wrapped line joined without artificial newline!
        Assert.Contains("TAIL_LINE", text);

        // Switch to alternate screen: Select All must select ONLY alt-screen content, NEVER hidden scrollback
        buf.Feed("\x1b[?1049h");
        Assert.True(buf.IsAlternateScreen);
        // Previous main-screen selection must now be invalid
        Assert.False(buf.IsSelectionValid(sel!));

        buf.Feed("ALT_ONLY_1\r\nALT_ONLY_2");
        TerminalSelectionRange? altSel = buf.CreateSelectAllSelection();
        Assert.NotNull(altSel);
        (bool altValid, string altText) = buf.TryGetSelectionText(altSel!);
        Assert.True(altValid);
        Assert.Contains("ALT_ONLY_1", altText);
        Assert.Contains("ALT_ONLY_2", altText);
        Assert.DoesNotContain("LINE_01", altText);
        Assert.DoesNotContain("ABCDEFGHIJKLMNOPQRST", altText);
    }

    [Fact]
    public void F02_SelectAll_InvalidatesOnScrollbackEvictionAndResize()
    {
        var buf = new VtTerminalBuffer(20, 3, 200);
        for (int i = 1; i <= 10; i++)
            buf.Feed($"ROW_{i}\r\n");

        TerminalSelectionRange? sel = buf.CreateSelectAllSelection();
        Assert.NotNull(sel);
        Assert.True(buf.IsSelectionValid(sel!));

        // Push enough lines (> 200 scrollback capacity) to evict the start of the selection
        for (int i = 11; i <= 230; i++)
            buf.Feed($"ROW_{i}\r\n");

        Assert.False(buf.IsSelectionValid(sel!));
        (bool validAfterEvict, _) = buf.TryGetSelectionText(sel!);
        Assert.False(validAfterEvict);

        // New selection after eviction is valid, then invalidated on resize
        TerminalSelectionRange? sel2 = buf.CreateSelectAllSelection();
        Assert.NotNull(sel2);
        Assert.True(buf.IsSelectionValid(sel2!));
        buf.Resize(40, 6);
        Assert.False(buf.IsSelectionValid(sel2!));
    }

    [Fact]
    public void F04_R5_1DefaultBindings_HaveZeroConflicts_AndMatchWindowsTerminalConventions()
    {
        Dictionary<string, string> defaults = ShortcutRegistry.CreateDefaultBindings();
        Assert.Empty(ShortcutRegistry.ValidateBindings(defaults));

        Assert.Equal("Ctrl+Shift+A", defaults["terminal.select_all"]);
        Assert.Equal("Ctrl+Shift+I", defaults["open.assistant"]);
        Assert.Equal("Ctrl+Shift+P", defaults["open.palette"]);
        Assert.Equal("Ctrl+Shift+T", defaults["terminal.new_tab"]);
        Assert.Equal("Ctrl+Shift+N", defaults["window.new"]);
        Assert.Equal("Ctrl+Shift+J", defaults["open.projects"]);
        Assert.Equal("Ctrl+Shift+Y", defaults["open.tasks"]);
        Assert.Equal("Ctrl+Shift+H", defaults["open.guide"]);
        Assert.Equal("Ctrl+Shift+Space", defaults["terminal.release_focus_to_workctl"]);
        Assert.Equal("Ctrl+Shift+C", defaults["terminal.copy"]);
        Assert.Equal("Ctrl+Shift+V", defaults["terminal.paste"]);
        Assert.Equal("Ctrl+Shift+E", defaults["open.files"]);
        Assert.Equal("Ctrl+Shift+G", defaults["open.packages"]);

        // Native Ctrl+A in terminal is NOT intercepted by WorkCtl (belongs to shell/readline)
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+A", ShortcutScope.Terminal, isTextInputFocused: false));
        // F1 is NOT bound by default (no hardcoded F1 hijack)
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "F1", ShortcutScope.Terminal, isTextInputFocused: false));
    }

    [Fact]
    public void ForegroundInputRoutingModes_YieldToTuiInAutoAndTerminalPriority_WhileEscapeHatchAlwaysWorks()
    {
        var normalShell = new TerminalRoutingState(IsAlternateScreen: false, HasActiveForegroundChild: false, MouseTrackingActive: false, ApplicationCursorKeys: false);
        var tuiApp = new TerminalRoutingState(IsAlternateScreen: true, HasActiveForegroundChild: true, MouseTrackingActive: true, ApplicationCursorKeys: true);

        // Escape hatch ALWAYS intercepted in every mode
        foreach (ForegroundInputRoutingMode mode in Enum.GetValues<ForegroundInputRoutingMode>())
        {
            Assert.True(ShortcutRegistry.ShouldInterceptInTerminal("terminal.release_focus_to_workctl", "Ctrl+Shift+Space", mode, tuiApp));
            Assert.True(ShortcutRegistry.ShouldInterceptInTerminal("terminal.release_focus_to_workctl", "Ctrl+Shift+Space", mode, normalShell));
        }

        // Auto: intercepts in normal shell, yields navigation/single-modifier chords (e.g. terminal.tab_1 / Alt+1) in TUI alt-screen
        Assert.True(ShortcutRegistry.ShouldInterceptInTerminal("terminal.tab_1", "Alt+1", ForegroundInputRoutingMode.Auto, normalShell));
        Assert.False(ShortcutRegistry.ShouldInterceptInTerminal("terminal.tab_1", "Alt+1", ForegroundInputRoutingMode.Auto, tuiApp));

        // TerminalPriority: yields non-essential chords even in normal shell, while WorkCtlPriority always intercepts
        Assert.False(ShortcutRegistry.ShouldInterceptInTerminal("open.tasks", "Ctrl+Shift+Y", ForegroundInputRoutingMode.TerminalPriority, normalShell));
        Assert.True(ShortcutRegistry.ShouldInterceptInTerminal("open.tasks", "Ctrl+Shift+Y", ForegroundInputRoutingMode.WorkCtlPriority, tuiApp));
    }

    [Fact]
    public void LegacyR4SettingsLoad_PreservesR4BindingsWithoutConflict_AndPreviewsOptInR5Migration()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl-r51-mig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Simulate an R4.2 settings.json (schemaVersion 1) without ShortcutDefaultsVersion
            string r4Json = """
            {
              "schemaVersion": 1,
              "revision": 3,
              "shortcuts": {
                "open.palette": "Ctrl+Shift+K",
                "open.tasks": "Ctrl+Shift+T",
                "open.projects": "Ctrl+Shift+P",
                "open.assistant": "Ctrl+Shift+A",
                "terminal.new_tab": "Ctrl+Shift+N",
                "window.new": "Alt+Shift+N",
                "open.guide": "Ctrl+Shift+B"
              }
            }
            """;
            string settingsPath = Path.Combine(tempDir, "settings.json");
            File.WriteAllText(settingsPath, r4Json);

            var store = new WorkCtlSettingsStore(settingsPath);
            SettingsLoadResult loaded = store.Load();

            // Must preserve R4 bindings with zero conflicts (and NOT force Ctrl+Shift+A onto terminal.select_all while open.assistant owns it)
            Assert.Equal("Ctrl+Shift+A", loaded.Settings.Shortcuts["open.assistant"]);
            Assert.Equal("Ctrl+Shift+T", loaded.Settings.Shortcuts["open.tasks"]);
            Assert.Equal("Ctrl+Shift+B", loaded.Settings.Shortcuts["open.guide"]); // custom user override
            Assert.Empty(ShortcutRegistry.ValidateBindings(loaded.Settings.Shortcuts));

            // Migration preview detects available updates and preserves custom override on open.guide
            ShortcutMigrationPreview preview = ShortcutRegistry.PreviewR5Migration(loaded.Settings);
            Assert.True(preview.MigrationAvailable);
            Assert.Contains(preview.ProposedUpdates, u => u.ActionId == "terminal.new_tab" && u.NewChord == "Ctrl+Shift+T");
            Assert.Contains(preview.PreservedCustomizations, p => p.ActionId == "open.guide" && p.OldChord == "Ctrl+Shift+B");

            // Applying R5 recommended defaults updates standard R4 actions while preserving custom open.guide
            ShortcutRegistry.ApplyR5RecommendedDefaults(loaded.Settings, overwriteUserCustomOverrides: false);
            Assert.Equal(ShortcutRegistry.CurrentDefaultsVersion, loaded.Settings.ShortcutDefaultsVersion);
            Assert.Equal("Ctrl+Shift+T", loaded.Settings.Shortcuts["terminal.new_tab"]);
            Assert.Equal("Ctrl+Shift+A", loaded.Settings.Shortcuts["terminal.select_all"]);
            Assert.Equal("Ctrl+Shift+I", loaded.Settings.Shortcuts["open.assistant"]);
            Assert.Equal("Ctrl+Shift+B", loaded.Settings.Shortcuts["open.guide"]); // preserved!
            Assert.Empty(ShortcutRegistry.ValidateBindings(loaded.Settings.Shortcuts));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DiagnosticsRedactor_RedactsSyntheticCanaryPathsSecretsTokensAndEmails()
    {
        string canaryInput =
            "UserPath: C:\\Users\\CanaryUser99\\AppData\\Local\\WorkCtl\\settings.json\n" +
            "Repo: https://alice:SuperSecretPass123@git.example.com/private/repo.git\n" +
            "Auth: Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.canarypayload.sig\n" +
            "GitHub: ghp_CanaryTokenValue1234567890abcdef\n" +
            "OpenAI: sk-CanarySecretKey1234567890abcdef\n" +
            "Contact: canary.user@example.org\n" +
            "Key: -----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQ==\n-----END PRIVATE KEY-----";

        string redacted = DiagnosticsRedactor.Redact(canaryInput);

        Assert.DoesNotContain("CanaryUser99", redacted);
        Assert.DoesNotContain("SuperSecretPass123", redacted);
        Assert.DoesNotContain("canarypayload", redacted);
        Assert.DoesNotContain("ghp_CanaryTokenValue", redacted);
        Assert.DoesNotContain("sk-CanarySecretKey", redacted);
        Assert.DoesNotContain("canary.user@example.org", redacted);
        Assert.DoesNotContain("MIIEvQIBADANBgkqhkiG9w0BAQ==", redacted);
    }

    [Fact]
    public void VersionInfo_ReportsHonestNonEmptyMetadata()
    {
        WorkCtlVersionSnapshot snap = WorkCtlVersionInfo.GetCurrent();
        Assert.Equal("WorkCtl", snap.ProductName);
        Assert.False(string.IsNullOrWhiteSpace(snap.Version));
        Assert.False(string.IsNullOrWhiteSpace(snap.Commit));
        Assert.Contains("WorkCtl", WorkCtlVersionInfo.FormatPlainText(snap));
    }

    [Fact]
    public void SessionShimPlan_SeparatesCandidateCliFromExistingPathResolution()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl-r51-shim-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeExistingWorkctl = Path.Combine(tempDir, "workctl.cmd");
            File.WriteAllText(fakeExistingWorkctl, "@echo off\r\n");

            ConPtyTerminalSession.SessionShimPlan plan = ConPtyTerminalSession.PlanSessionShims(
                cliExe: "C:\\Candidate\\workctl-next.exe",
                existingPath: tempDir,
                enableShortWcAlias: false);

            Assert.False(plan.CreateWorkctlShim);
            Assert.Equal(fakeExistingWorkctl, plan.ExistingWorkctlOnPath, StringComparer.OrdinalIgnoreCase);
            Assert.True(plan.CreateWctlShim);
            Assert.Null(plan.ExistingWctlOnPath);
            Assert.False(plan.CreateWcShim);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShortcutLookupSnapshot_InvalidatesOnMutationDisableScopeAndMigration()
    {
        Dictionary<string, string> bindings = ShortcutRegistry.CreateDefaultBindings();
        Assert.Equal("open.palette", ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+Shift+P", ShortcutScope.Terminal));

        // 1. In-place mutation immediately invalidates cached snapshot (no stale old chord)
        bindings["open.palette"] = "Ctrl+Shift+K";
        Assert.Null(ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+Shift+P", ShortcutScope.Terminal));
        Assert.Equal("open.palette", ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+Shift+K", ShortcutScope.Terminal));

        // 2. Disabled binding (empty string) immediately removes chord
        bindings["open.palette"] = string.Empty;
        Assert.Null(ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+Shift+K", ShortcutScope.Terminal));

        // 3. Snapshot isolation: immutable snapshot does not leak across scopes or modals
        ShortcutLookupSnapshot snap = ShortcutRegistry.CreateLookupSnapshot(ShortcutRegistry.CreateDefaultBindings());
        Assert.Equal("terminal.select_all", snap.ResolveActionForChord("Ctrl+Shift+A", ShortcutScope.Terminal));
        Assert.Null(snap.ResolveActionForChord("Ctrl+Shift+A", ShortcutScope.Modal));
        Assert.Null(snap.ResolveActionForChord("Ctrl+Shift+P", ShortcutScope.Modal));
        Assert.Null(snap.ResolveActionForChord("Ctrl+A", ShortcutScope.Terminal, isTextInputFocused: true));
    }

    [Fact]
    public async Task ShortcutLookupSnapshot_ConcurrentDispatchAndReplacement_NeverThrowsOrReturnsStaleAfterSwap()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ShortcutLookupSnapshot active = ShortcutRegistry.CreateLookupSnapshot(ShortcutRegistry.CreateDefaultBindings());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var readerStarted = new ManualResetEventSlim(false);
        int reads = 0;

        Task reader = Task.Factory.StartNew(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                ShortcutLookupSnapshot current = Volatile.Read(ref active);
                string? act = current.ResolveActionForChord("Ctrl+Shift+A", ShortcutScope.Terminal);
                Assert.True(act is "terminal.select_all" or null);
                if (Interlocked.Increment(ref reads) == 1)
                    readerStarted.Set();
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Assert.True(readerStarted.Wait(TimeSpan.FromSeconds(5), ct), "Reader task did not start within 5 seconds.");

        for (int i = 0; i < 200; i++)
        {
            Dictionary<string, string> next = ShortcutRegistry.CreateDefaultBindings();
            next["terminal.select_all"] = (i % 2 == 0) ? string.Empty : "Ctrl+Shift+A";
            Volatile.Write(ref active, ShortcutRegistry.CreateLookupSnapshot(next));
        }

        cts.Cancel();
        await reader.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(reads > 0);
        Assert.Equal("terminal.select_all", Volatile.Read(ref active).ResolveActionForChord("Ctrl+Shift+A", ShortcutScope.Terminal));
    }

    [Fact]
    public void ShortcutLookup_RepeatedDispatch_HasWidePerformanceMargin()
    {
        Dictionary<string, string> defaults = ShortcutRegistry.CreateDefaultBindings();
        ShortcutLookupSnapshot snap = ShortcutRegistry.CreateLookupSnapshot(defaults);

        // Warmup
        _ = ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+Shift+P", ShortcutScope.Terminal);
        _ = snap.ResolveActionForChord("Ctrl+Shift+P", ShortcutScope.Terminal);

        var swDict = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10_000; i++)
        {
            string? act = ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+Shift+P", ShortcutScope.Terminal);
            if (!string.Equals(act, "open.palette", StringComparison.Ordinal))
                Assert.Fail($"Unexpected action: {act}");
        }
        swDict.Stop();

        var swSnap = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10_000; i++)
        {
            string? act = snap.ResolveActionForChord("Ctrl+Shift+P", ShortcutScope.Terminal);
            if (!string.Equals(act, "open.palette", StringComparison.Ordinal))
                Assert.Fail($"Unexpected action: {act}");
        }
        swSnap.Stop();

        Assert.True(swDict.ElapsedMilliseconds < 250 && swSnap.ElapsedMilliseconds < 50,
            $"10,000 lookups: dict={swDict.ElapsedMilliseconds}ms, snap={swSnap.ElapsedMilliseconds}ms");
    }

    private static PersistedNamedLayout MakePersistedLayout(string name, string windowId, string dir)
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreatePresetWorkspace(WorkspacePresetKind.DualTerminal, workingDirectory: dir);
        return new PersistedNamedLayout
        {
            Name = name,
            Revision = 0,
            SourceWindowId = windowId,
            ActiveWorkspaceIndex = 0,
            Workspaces = [engine.ExportMetadata(ws)]
        };
    }
}
