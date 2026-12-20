using System.Diagnostics;
using System.Text.Json;
using WorkCtlNext.Core;
using Xunit;

namespace WorkCtlNext.Tests;

[Collection("ConPtySerial")]
public sealed class KeyboardProductivityTests
{
    [Fact]
    public void DefaultBindings_HaveZeroConflicts_AcrossAllScopes()
    {
        Dictionary<string, string> defaults = ShortcutRegistry.CreateDefaultBindings();
        Assert.True(defaults.Count >= 39, $"Expected at least 39 registered actions, got {defaults.Count}.");

        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(defaults);
        Assert.Empty(conflicts);
    }

    [Theory]
    [InlineData("Ctrl+Alt+Q")]
    [InlineData("Ctrl+Alt+E")]
    [InlineData("Ctrl+Alt+7")]
    [InlineData("Ctrl+Alt+8")]
    [InlineData("Ctrl+Alt+0")]
    [InlineData("Ctrl+Alt+M")]
    [InlineData("Ctrl+Alt+OemOpenBrackets")]
    [InlineData("Ctrl+Alt+OemCloseBrackets")]
    [InlineData("Ctrl+Alt+OemPipe")]
    [InlineData("Ctrl+Alt+OemTilde")]
    [InlineData("Ctrl+Alt+Oem102")]
    [InlineData("Ctrl+Alt+D2")]
    [InlineData("Ctrl+Alt+Shift+E")]
    [InlineData("Ctrl+Alt+OemUnknownCustom")]
    public void AltGrPrintableChords_AreRejectedByValidationAndNeverIntercepted(string chord)
    {
        string normalized = ShortcutRegistry.NormalizeChord(chord);
        Assert.True(ShortcutRegistry.IsAltGrConflict(normalized, out string reason));
        Assert.Contains("AltGr", reason, StringComparison.OrdinalIgnoreCase);

        Dictionary<string, string> bindings = ShortcutRegistry.CreateDefaultBindings();
        bindings["open.tasks"] = normalized;

        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(bindings);
        Assert.Contains(conflicts, c => c.ActionId == "open.tasks" && c.IsAltGrConflict && c.IsShellProtected);

        // Even if manually injected into a JSON file, runtime resolution must never steal AltGr input.
        string? resolved = ShortcutRegistry.ResolveActionForChord(bindings, normalized, ShortcutScope.Terminal);
        Assert.Null(resolved);
    }

    [Theory]
    [InlineData("Ctrl+Shift+Esc")]
    [InlineData("Ctrl+Shift+Escape")]
    [InlineData("Alt+F4")]
    [InlineData("Alt+Tab")]
    [InlineData("Ctrl+Alt+Delete")]
    public void OsReservedChords_AreRejected(string chord)
    {
        string normalized = ShortcutRegistry.NormalizeChord(chord);
        Assert.True(ShortcutRegistry.IsOsReservedChord(normalized, out _));

        Dictionary<string, string> bindings = ShortcutRegistry.CreateDefaultBindings();
        bindings["open.files"] = normalized;

        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(bindings);
        Assert.Contains(conflicts, c => c.ActionId == "open.files" && c.IsOsReserved);
    }

    [Theory]
    [InlineData("Ctrl+C")]
    [InlineData("Tab")]
    [InlineData("Shift+Tab")]
    [InlineData("Enter")]
    [InlineData("Ctrl+R")]
    [InlineData("Ctrl+D")]
    [InlineData("Ctrl+Z")]
    [InlineData("A")]
    public void ProtectedShellAndBareChords_AreRejected(string chord)
    {
        string normalized = ShortcutRegistry.NormalizeChord(chord);
        Assert.True(ShortcutRegistry.IsProtectedShellChord(normalized, out _));

        Dictionary<string, string> bindings = ShortcutRegistry.CreateDefaultBindings();
        bindings["open.packages"] = normalized;

        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(bindings);
        Assert.Contains(conflicts, c => c.ActionId == "open.packages" && c.IsShellProtected);
    }

    [Fact]
    public void ScopeOverlap_AllowsMutuallyExclusiveModules_RejectsGlobalCollision()
    {
        Assert.False(ShortcutRegistry.ScopesOverlap(ShortcutScope.Files, ShortcutScope.Tasks));
        Assert.False(ShortcutRegistry.ScopesOverlap(ShortcutScope.Packages, ShortcutScope.Development));
        Assert.True(ShortcutRegistry.ScopesOverlap(ShortcutScope.Global, ShortcutScope.Files));
        Assert.True(ShortcutRegistry.ScopesOverlap(ShortcutScope.Terminal, ShortcutScope.Global));

        // Mutually exclusive: Files and Tasks both using Alt+R is valid.
        Dictionary<string, string> okBindings = ShortcutRegistry.CreateDefaultBindings();
        okBindings["files.refresh"] = "Alt+R";
        okBindings["tasks.refresh"] = "Alt+R";
        Assert.Empty(ShortcutRegistry.ValidateBindings(okBindings));

        // Overlapping: Global action using Ctrl+F collides with Files/Tasks/etc.
        Dictionary<string, string> badBindings = ShortcutRegistry.CreateDefaultBindings();
        badBindings["open.guide"] = "Ctrl+F";
        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(badBindings);
        Assert.Contains(conflicts, c => c.ConflictingActionId == "open.guide" || c.ActionId == "open.guide");
    }

    [Fact]
    public void ContextualResolution_DispatchesPerScope_WithoutStealingShellKeys()
    {
        Dictionary<string, string> defaults = ShortcutRegistry.CreateDefaultBindings();

        Assert.Equal("files.search", ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+F", ShortcutScope.Files));
        Assert.Equal("tasks.search", ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+F", ShortcutScope.Tasks));
        Assert.Equal("packages.search", ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+F", ShortcutScope.Packages));
        Assert.Equal("dev.search", ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+F", ShortcutScope.Development));
        Assert.Equal("settings.search", ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+F", ShortcutScope.Settings));

        // In Terminal scope, Ctrl+F must NOT be intercepted so native shell/CLI tools keep it.
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+F", ShortcutScope.Terminal));

        // Global shortcuts still work from contextual scopes.
        Assert.Equal("open.settings", ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+,", ShortcutScope.Tasks));
        Assert.Equal("open.shortcut_reference", ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+Shift+/", ShortcutScope.Files));
    }

    [Fact]
    public void ModalScope_TrapsFocus_AndNeverFallsBackToGlobalShortcuts()
    {
        Dictionary<string, string> defaults = ShortcutRegistry.CreateDefaultBindings();

        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+Shift+N", ShortcutScope.Modal));
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+Shift+W", ShortcutScope.Modal));
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+Shift+T", ShortcutScope.Modal));
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+,", ShortcutScope.Modal));
        Assert.Null(ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+Shift+F", ShortcutScope.Modal));
    }

    [Fact]
    public void TextInputFocus_ProtectsStandardEditingChords()
    {
        Dictionary<string, string> bindings = ShortcutRegistry.CreateDefaultBindings();
        bindings["open.tasks"] = "Ctrl+V"; // hypothetical conflicting binding
        bindings["open.files"] = "Ctrl+Y";
        bindings["open.packages"] = "Ctrl+Shift+Z";

        string[] protectedEditingChords =
        [
            "Ctrl+C", "Ctrl+V", "Ctrl+X", "Ctrl+A", "Ctrl+Z", "Ctrl+Y", "Ctrl+Shift+Z",
            "Backspace", "Ctrl+Backspace", "Delete", "Ctrl+Delete", "Enter",
            "Ctrl+Left", "Ctrl+Right", "Home", "End", "Ctrl+Home", "Ctrl+End",
            "Shift+Insert", "Ctrl+Insert"
        ];

        foreach (string chord in protectedEditingChords)
        {
            Assert.True(ShortcutRegistry.IsTextEditingChord(chord), $"Expected '{chord}' to be protected in text inputs.");
            Assert.Null(ShortcutRegistry.ResolveActionForChord(bindings, chord, ShortcutScope.Settings, isTextInputFocused: true));
        }

        // Global non-editing shortcut still resolves while text box has focus.
        Assert.Equal("open.settings", ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+,", ShortcutScope.Settings, isTextInputFocused: true));
    }

    [Fact]
    public void EmptyBinding_AllowedForOptionalActions_RejectedForRequiredSettingsAction()
    {
        Dictionary<string, string> bindings = ShortcutRegistry.CreateDefaultBindings();
        bindings["open.tasks"] = string.Empty;
        Assert.Empty(ShortcutRegistry.ValidateBindings(bindings));
        Assert.Null(ShortcutRegistry.ResolveActionForChord(bindings, "Ctrl+Shift+Y", ShortcutScope.Terminal));

        bindings["open.settings"] = string.Empty;
        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(bindings);
        Assert.Contains(conflicts, c => c.ActionId == "open.settings");
    }

    [Fact]
    public void SettingsPersistence_PreservesNestedUnknownJsonProperties_AndRejectsWildcardLoopback()
    {
        Assert.True(WorkCtlSettingsValidator.IsValidLoopbackEndpoint("http://127.0.0.1:11434", out _));
        Assert.True(WorkCtlSettingsValidator.IsValidLoopbackEndpoint("http://localhost:8080", out _));
        Assert.True(WorkCtlSettingsValidator.IsValidLoopbackEndpoint("http://[::1]:8080", out _));

        Assert.False(WorkCtlSettingsValidator.IsValidLoopbackEndpoint("http://0.0.0.0:11434", out _));
        Assert.False(WorkCtlSettingsValidator.IsValidLoopbackEndpoint("http://[::]:11434", out _));
        Assert.False(WorkCtlSettingsValidator.IsValidLoopbackEndpoint("https://api.example.com/v1", out _));
        Assert.False(WorkCtlSettingsValidator.IsValidLoopbackEndpoint("http://user:pass@127.0.0.1:11434", out _));
        Assert.False(WorkCtlSettingsValidator.IsValidLoopbackEndpoint("file://localhost/C:/Windows/System32", out _));
        Assert.False(WorkCtlSettingsValidator.IsValidLoopbackEndpoint("http://127.0.0.1:11434#fragment", out _));

        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_kbd_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            const string futureJson = """
            {
              "schemaVersion": 1,
              "futureTopLevelFlag": true,
              "terminal": {
                "fontSize": 14,
                "futureTerminalCursorStyle": "beam"
              },
              "appearance": {
                "density": "Compact",
                "futureAccentPreset": "nord-mono"
              },
              "assistant": {
                "endpointUrl": "http://127.0.0.1:11434",
                "futureMaxTokens": 1024
              },
              "security": {
                "confirmBeforeRunningCommands": true,
                "futureAuditLevel": "strict"
              }
            }
            """;
            File.WriteAllText(settingsPath, futureJson);

            var store = new WorkCtlSettingsStore(settingsPath);
            SettingsLoadResult loaded = store.Load();
            Assert.False(loaded.RecoveredFromCorruption);

            SettingsSaveResult saved = store.Save(loaded.Settings, loaded.Settings.Revision);
            Assert.True(saved.Succeeded, saved.ErrorMessage ?? string.Join("; ", saved.ValidationErrors.Select(e => e.Message)));

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
            Assert.True(doc.RootElement.GetProperty("futureTopLevelFlag").GetBoolean());
            Assert.Equal("beam", doc.RootElement.GetProperty("terminal").GetProperty("futureTerminalCursorStyle").GetString());
            Assert.Equal("nord-mono", doc.RootElement.GetProperty("appearance").GetProperty("futureAccentPreset").GetString());
            Assert.Equal(1024, doc.RootElement.GetProperty("assistant").GetProperty("futureMaxTokens").GetInt32());
            Assert.Equal("strict", doc.RootElement.GetProperty("security").GetProperty("futureAuditLevel").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ShortcutResolution_IsSubMillisecondUnderRepeatedDispatch()
    {
        Dictionary<string, string> defaults = ShortcutRegistry.CreateDefaultBindings();
        // Warmup
        _ = ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+Shift+P", ShortcutScope.Terminal);

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 10_000; i++)
        {
            string? action = ShortcutRegistry.ResolveActionForChord(defaults, "Ctrl+Shift+P", ShortcutScope.Terminal);
            Assert.Equal("open.palette", action);
        }
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 250, $"10,000 shortcut lookups took {sw.ElapsedMilliseconds}ms (expected < 250ms).");
    }
}
