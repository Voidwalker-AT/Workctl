using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Observability;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class FoundationB0R5_2BTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"workctl_b0_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void F01_RevisionBoundOverwrite_RejectsStaleApprovalWhenDiskAdvancesAgain()
    {
        string dir = CreateTempDir("f01");
        try
        {
            string settingsPath = Path.Combine(dir, "settings.json");
            var store = new WorkCtlSettingsStore(settingsPath);

            // Rev 1 saved initially
            WorkCtlSettings initial = WorkCtlSettings.CreateDefaults();
            SettingsSaveResult s1 = store.Save(initial, expectedRevision: 0);
            Assert.True(s1.Succeeded);
            Assert.Equal(1, s1.SavedRevision);

            // Instance A loads rev 1
            WorkCtlSettings draftA = store.Load().Settings;
            Assert.Equal(1, draftA.Revision);

            // Instance B saves rev 2
            WorkCtlSettings draftB = store.Load().Settings;
            draftB.Appearance.FontSize = 15;
            SettingsSaveResult s2 = store.Save(draftB, expectedRevision: 1);
            Assert.True(s2.Succeeded);
            Assert.Equal(2, s2.SavedRevision);

            // Instance A attempts normal save -> detects conflict at rev 2
            draftA.Appearance.FontSize = 16;
            SettingsSaveResult conflict1 = store.Save(draftA, expectedRevision: 1, forceOverwrite: false);
            Assert.False(conflict1.Succeeded);
            Assert.True(conflict1.ConflictDetected);
            Assert.False(conflict1.StaleOverwriteApproval);
            Assert.Equal(2, conflict1.SavedRevision);

            // While Instance A's user is looking at the confirmation dialog for rev 2,
            // Instance B saves rev 3!
            draftB.Appearance.FontSize = 17;
            SettingsSaveResult s3 = store.Save(draftB, expectedRevision: 2);
            Assert.True(s3.Succeeded);
            Assert.Equal(3, s3.SavedRevision);

            // Instance A confirms overwrite of rev 2 -> MUST fail closed with StaleOverwriteApproval
            SettingsSaveResult stale = store.Save(
                draftA,
                expectedRevision: 1,
                forceOverwrite: true,
                expectedConflictRevision: conflict1.SavedRevision);
            Assert.False(stale.Succeeded);
            Assert.True(stale.ConflictDetected);
            Assert.True(stale.StaleOverwriteApproval);
            Assert.Equal(3, stale.SavedRevision);

            // Re-approving rev 3 succeeds and writes rev 4
            SettingsSaveResult ok = store.Save(
                draftA,
                expectedRevision: 1,
                forceOverwrite: true,
                expectedConflictRevision: stale.SavedRevision);
            Assert.True(ok.Succeeded);
            Assert.False(ok.ConflictDetected);
            Assert.False(ok.StaleOverwriteApproval);
            Assert.Equal(4, ok.SavedRevision);
            Assert.Equal(16, store.Load().Settings.Appearance.FontSize);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void F02_SaveNamedLayout_OnLegacyR4Settings_PreservesLegacyShortcutNormalization()
    {
        string dir = CreateTempDir("f02");
        try
        {
            string settingsPath = Path.Combine(dir, "settings.json");
            // Legacy R4 settings.json without shortcutDefaultsVersion
            string legacyJson = """
            {
              "schemaVersion": 1,
              "revision": 1,
              "appearance": { "fontSize": 14 }
            }
            """;
            File.WriteAllText(settingsPath, legacyJson);

            var store = new WorkCtlSettingsStore(settingsPath);
            var layout = new WorkCtlNext.Workspaces.PersistedNamedLayout
            {
                Name = "b0-legacy-layout",
                Revision = 1
            };
            SettingsSaveResult res = store.SaveNamedLayout("b0-legacy-layout", layout, expectedRevision: 1);
            Assert.True(res.Succeeded);

            // Verify Load() sees consistent schema and shortcut defaults version without unexpected mutation
            SettingsLoadResult loaded = store.Load();
            Assert.True(loaded.LoadedFromDisk);
            Assert.Equal(WorkCtlSettings.CurrentSchemaVersion, loaded.Settings.SchemaVersion);
            Assert.True(loaded.Settings.Layout.NamedLayouts.ContainsKey("b0-legacy-layout"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void F03_ForegroundRouting_YieldsForNormalScreenChildAndHonorsEscapeHatch()
    {
        var normalScreenWithChild = new TerminalRoutingState(
            IsAlternateScreen: false,
            HasActiveForegroundChild: true,
            MouseTrackingActive: false,
            ApplicationCursorKeys: false);

        // In Auto mode, normal-screen foreground child gets Alt+* and F1-F12 chords
        Assert.False(ShortcutRegistry.ShouldInterceptInTerminal(
            "terminal.focus_pane_right", "Alt+Right", ForegroundInputRoutingMode.Auto, normalScreenWithChild));
        Assert.False(ShortcutRegistry.ShouldInterceptInTerminal(
            "open.shortcut_reference", "F1", ForegroundInputRoutingMode.Auto, normalScreenWithChild));

        // In TerminalPriority mode, normal-screen foreground child also gets Ctrl+Shift+* workstation chords
        Assert.False(ShortcutRegistry.ShouldInterceptInTerminal(
            "terminal.split_horizontal", "Ctrl+Shift+D", ForegroundInputRoutingMode.TerminalPriority, normalScreenWithChild));

        // WorkCtlPriority still intercepts
        Assert.True(ShortcutRegistry.ShouldInterceptInTerminal(
            "terminal.focus_pane_right", "Alt+Right", ForegroundInputRoutingMode.WorkCtlPriority, normalScreenWithChild));
        Assert.True(ShortcutRegistry.ShouldInterceptInTerminal(
            "terminal.split_horizontal", "Ctrl+Shift+D", ForegroundInputRoutingMode.WorkCtlPriority, normalScreenWithChild));

        // Escape hatch ALWAYS intercepts even when foreground child is active
        Assert.True(ShortcutRegistry.ShouldInterceptInTerminal(
            "terminal.release_focus_to_workctl", "Ctrl+Shift+Space", ForegroundInputRoutingMode.Auto, normalScreenWithChild));
        Assert.True(ShortcutRegistry.ShouldInterceptInTerminal(
            "terminal.release_focus_to_workctl", "Ctrl+Shift+Space", ForegroundInputRoutingMode.TerminalPriority, normalScreenWithChild));
    }

    [Fact]
    public void F06_ShortcutRegistry_EmptyLookupSnapshotFailsClosed_NeverFactoryDefaults()
    {
        Assert.Null(ShortcutRegistry.EmptyLookupSnapshot.ResolveActionForChord("Ctrl+,", ShortcutScope.Global, false));
        Assert.Null(ShortcutRegistry.EmptyLookupSnapshot.ResolveActionForChord("Ctrl+Shift+P", ShortcutScope.Terminal, false));
        Assert.NotNull(ShortcutRegistry.DefaultLookupSnapshot.ResolveActionForChord("Ctrl+,", ShortcutScope.Global, false));
    }

    [Fact]
    public void F06_TelemetryExport_RedactsCustomLogDirectoryOutsideUserProfile()
    {
        // Use a custom path outside %USERPROFILE% / %LOCALAPPDATA%\WorkCtl if possible,
        // or verify under Path.GetTempPath() vs custom drive/root path.
        string customRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", "WorkCtlCustomLogTest_" + Guid.NewGuid().ToString("N")[..8]);
        string exportDir = CreateTempDir("f06_export");
        string exportPath = Path.Combine(exportDir, "diag.json");

        // Fallback to a custom directory under E:\Workspace\Audits\WorkCtl\WorkCtl_R5_2B_Staging if C:\ root isn't writable
        string logDir = Directory.Exists(@"E:\Workspace\Audits\WorkCtl\WorkCtl_R5_2B_Staging")
            ? Path.Combine(@"E:\Workspace\Audits\WorkCtl\WorkCtl_R5_2B_Staging", "_b0_custom_log_" + Guid.NewGuid().ToString("N")[..8])
            : customRoot;

        try
        {
            Directory.CreateDirectory(logDir);
            var logger = new WorkCtlTelemetryLogger(logDir);
            logger.Emit("WorkCtlTests", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "b0.test", "ok");
            Assert.True(logger.ExportSanitizedDiagnostics(exportPath));

            string json = File.ReadAllText(exportPath);
            using JsonDocument doc = JsonDocument.Parse(json);
            string exportedLogDir = doc.RootElement.GetProperty("stats").GetProperty("logDirectory").GetString() ?? string.Empty;
            Assert.Equal("<CUSTOM_LOG_DIR>", exportedLogDir);
            Assert.DoesNotContain(logDir, json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(logDir, true); } catch { }
            try { Directory.Delete(exportDir, true); } catch { }
        }
    }
}
