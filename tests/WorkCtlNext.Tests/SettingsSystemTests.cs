using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class SettingsSystemTests
{
    private static string CreateIsolatedSettingsPath(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "workctl_settings_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    [Fact]
    public void SettingsStore_FirstLaunchMissingFile_LoadsSafeDefaultsWithoutCreatingFile()
    {
        string path = CreateIsolatedSettingsPath(out string dir);
        try
        {
            var store = new WorkCtlSettingsStore(path);
            SettingsLoadResult res = store.Load();

            Assert.False(res.LoadedFromDisk);
            Assert.False(res.RecoveredFromCorruption);
            Assert.False(File.Exists(path));
            Assert.Equal("PowerShell7", res.Settings.Startup.DefaultShell);
            Assert.Equal("Graphite", res.Settings.Appearance.Theme);
            Assert.Equal("DeterministicOnly", res.Settings.Assistant.Mode);
            Assert.False(res.Settings.Terminal.CopyOnSelect);
            Assert.True(res.Settings.Terminal.ConfirmMultilinePaste);
            Assert.False(res.Settings.Learning.Enabled);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_SaveAndReload_CreatesAtomicBackupAndPersistsValues()
    {
        string path = CreateIsolatedSettingsPath(out string dir);
        try
        {
            var store = new WorkCtlSettingsStore(path);
            WorkCtlSettings s1 = WorkCtlSettings.CreateDefaults();
            s1.Appearance.FontSize = 16.0;
            s1.Appearance.Theme = "HighContrast";
            s1.Terminal.ScrollbackCapacity = 5000;

            SettingsSaveResult r1 = store.Save(s1, expectedRevision: 0);
            Assert.True(r1.Succeeded);
            Assert.Equal(1, r1.SavedRevision);
            Assert.True(File.Exists(path));
            Assert.Null(r1.BackupPath); // First write has no prior file to back up

            // Second write creates .bak of previous valid settings atomically
            s1.Appearance.FontSize = 18.0;
            SettingsSaveResult r2 = store.Save(s1, expectedRevision: r1.SavedRevision);
            Assert.True(r2.Succeeded);
            Assert.Equal(2, r2.SavedRevision);
            Assert.NotNull(r2.BackupPath);
            Assert.True(File.Exists(store.BackupFilePath));

            SettingsLoadResult reloaded = store.Load();
            Assert.True(reloaded.LoadedFromDisk);
            Assert.Equal(18.0, reloaded.Settings.Appearance.FontSize);
            Assert.Equal("HighContrast", reloaded.Settings.Appearance.Theme);
            Assert.Equal(5000, reloaded.Settings.Terminal.ScrollbackCapacity);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_MalformedJson_QuarantinesCorruptFileWithoutOverwriting_AndLoadsDefaults()
    {
        string path = CreateIsolatedSettingsPath(out string dir);
        try
        {
            File.WriteAllText(path, "{ this is broken json !!!");
            var store = new WorkCtlSettingsStore(path);
            SettingsLoadResult res = store.Load();

            Assert.True(res.RecoveredFromCorruption);
            Assert.False(res.LoadedFromDisk);
            Assert.NotNull(res.QuarantinedCorruptPath);
            Assert.True(File.Exists(res.QuarantinedCorruptPath));
            Assert.Equal("{ this is broken json !!!", File.ReadAllText(res.QuarantinedCorruptPath!));
            Assert.NotEmpty(res.Warnings);
            Assert.Equal("Graphite", res.Settings.Appearance.Theme);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_LegacySchemaV0AndUnknownFields_MigratesCleanlyAndPreservesUnknownFields()
    {
        string path = CreateIsolatedSettingsPath(out string dir);
        try
        {
            File.WriteAllText(path, """
                {
                  "schemaVersion": 0,
                  "appearance": { "fontSize": 15 },
                  "futureExperimentalFlag": "keep-me"
                }
                """);

            var store = new WorkCtlSettingsStore(path);
            SettingsLoadResult res = store.Load();

            Assert.True(res.LoadedFromDisk);
            Assert.True(res.MigratedFromOlderSchema);
            Assert.Equal(WorkCtlSettings.CurrentSchemaVersion, res.Settings.SchemaVersion);
            Assert.Equal(15.0, res.Settings.Appearance.FontSize);
            Assert.NotNull(res.Settings.UnknownFields);
            Assert.True(res.Settings.UnknownFields!.ContainsKey("futureExperimentalFlag"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_ConcurrentInstanceEdit_DetectsRevisionConflictInsteadOfSilentClobber()
    {
        string path = CreateIsolatedSettingsPath(out string dir);
        try
        {
            var instanceA = new WorkCtlSettingsStore(path);
            var instanceB = new WorkCtlSettingsStore(path);

            WorkCtlSettings initial = WorkCtlSettings.CreateDefaults();
            SettingsSaveResult initSave = instanceA.Save(initial, expectedRevision: 0);
            Assert.True(initSave.Succeeded);

            // Both instances load revision 1
            SettingsLoadResult loadA = instanceA.Load();
            SettingsLoadResult loadB = instanceB.Load();

            // Instance A saves revision 2
            loadA.Settings.Appearance.FontSize = 17.0;
            SettingsSaveResult saveA = instanceA.Save(loadA.Settings, expectedRevision: loadA.Settings.Revision);
            Assert.True(saveA.Succeeded);
            Assert.Equal(2, saveA.SavedRevision);

            // Instance B tries to save stale revision 1 -> conflict detected!
            loadB.Settings.Appearance.FontSize = 12.0;
            SettingsSaveResult saveB = instanceB.Save(loadB.Settings, expectedRevision: loadB.Settings.Revision);
            Assert.False(saveB.Succeeded);
            Assert.True(saveB.ConflictDetected);

            // Disk still preserves Instance A's value
            Assert.Equal(17.0, instanceA.Load().Settings.Appearance.FontSize);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsValidator_RejectsNonLoopbackAiEndpoint_InvalidRanges_AndUnsupportedFutureSchema()
    {
        WorkCtlSettings bad = WorkCtlSettings.CreateDefaults();
        bad.SchemaVersion = 99;
        bad.Appearance.FontSize = 999;
        bad.Terminal.ScrollbackCapacity = 5;
        bad.Assistant.LocalEndpointUrl = "https://api.example.com/v1/chat/completions";

        SettingsValidationResult res = WorkCtlSettingsValidator.Validate(bad);
        Assert.False(res.IsValid);
        Assert.Contains(res.Errors, e => e.Field == "SchemaVersion");
        Assert.Contains(res.Errors, e => e.Field == "Appearance.FontSize");
        Assert.Contains(res.Errors, e => e.Field == "Terminal.ScrollbackCapacity");
        Assert.Contains(res.Errors, e => e.Field == "Assistant.LocalEndpointUrl");
    }

    [Fact]
    public void ShortcutRegistry_ProtectsShellOwnedChords_AndDetectsWorkCtlConflicts()
    {
        Dictionary<string, string> bindings = ShortcutRegistry.CreateDefaultBindings();
        Assert.Empty(ShortcutRegistry.ValidateBindings(bindings));

        // Attempt to steal Ctrl+C (SIGINT) or plain letter 'a' -> rejected as shell-protected
        bindings["open.settings"] = "Ctrl+C";
        IReadOnlyList<ShortcutConflict> c1 = ShortcutRegistry.ValidateBindings(bindings);
        Assert.Contains(c1, c => c.ActionId == "open.settings" && c.IsShellProtected);

        bindings["open.settings"] = "A";
        IReadOnlyList<ShortcutConflict> c2 = ShortcutRegistry.ValidateBindings(bindings);
        Assert.Contains(c2, c => c.ActionId == "open.settings" && c.IsShellProtected);

        // Attempt duplicate WorkCtl binding -> detected as conflict
        bindings["open.settings"] = "Ctrl+Shift+A";
        IReadOnlyList<ShortcutConflict> c3 = ShortcutRegistry.ValidateBindings(bindings);
        Assert.Contains(c3, c => !c.IsShellProtected);
    }

    [Fact]
    public void SettingsStore_ExportAndImport_ValidatesStrictSchemaAndRejectsUnsafeImport()
    {
        string path = CreateIsolatedSettingsPath(out string dir);
        try
        {
            var store = new WorkCtlSettingsStore(path);
            WorkCtlSettings good = WorkCtlSettings.CreateDefaults();
            good.Appearance.FontSize = 15.0;
            good.Startup.DefaultShell = "Cmd";

            string exportPath = Path.Combine(dir, "exported.json");
            SettingsSaveResult exp = store.ExportSafeSettings(good, exportPath);
            Assert.True(exp.Succeeded);

            var (imported, errors, _) = store.ImportValidatedSettings(exportPath);
            Assert.NotNull(imported);
            Assert.Empty(errors);
            Assert.Equal("Cmd", imported!.Startup.DefaultShell);
            Assert.Equal(15.0, imported.Appearance.FontSize);

            // Unsafe import with remote endpoint must be rejected
            string badImportPath = Path.Combine(dir, "bad.json");
            File.WriteAllText(badImportPath, """{"schemaVersion":1,"assistant":{"localEndpointUrl":"https://evil.example/v1"}}""");
            var (badImported, badErrors, _) = store.ImportValidatedSettings(badImportPath);
            Assert.Null(badImported);
            Assert.NotEmpty(badErrors);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsSearchCatalog_MatchesNaturalSynonyms()
    {
        Assert.Contains(SettingsSearchCatalog.Search("larger text"), e => e.CategoryId == "appearance");
        Assert.Contains(SettingsSearchCatalog.Search("disable AI"), e => e.CategoryId == "assistant");
        Assert.Contains(SettingsSearchCatalog.Search("CMD"), e => e.CategoryId == "startup");
        Assert.Contains(SettingsSearchCatalog.Search("slow packages"), e => e.CategoryId == "modules");
    }

    [Fact]
    public void VtTerminalBuffer_RespectsConfiguredScrollbackCapacity()
    {
        var buf = new VtTerminalBuffer(cols: 40, rows: 5, maxScrollbackLines: 250);
        Assert.Equal(250, buf.MaxScrollbackLines);
        for (int i = 0; i < 400; i++)
            buf.Feed($"line {i}\r\n");
        Assert.True(buf.ScrollbackCount <= 250);
    }
}
