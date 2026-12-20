using System.Diagnostics;
using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Observability;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class DailyDriverR5_2ATests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"workctl_r52a_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    // F-01: Real cross-process mutex timeout must NEVER execute action() or overwrite settings.json,
    // and must succeed on retry once the external holder releases the mutex.
    [Fact]
    public void SettingsStore_CrossProcessMutexTimeout_ReturnsIsBusy_PreservesDisk_AndRetriesCleanly()
    {
        string dir = CreateTempDir("mutex");
        string settingsPath = Path.Combine(dir, "settings.json");
        string readyFile = Path.Combine(dir, "mutex_ready.flag");
        string releaseFile = Path.Combine(dir, "mutex_release.flag");

        try
        {
            var store = new WorkCtlSettingsStore(settingsPath)
            {
                LockTimeout = TimeSpan.FromMilliseconds(250)
            };

            WorkCtlSettings initial = WorkCtlSettings.CreateDefaults();
            initial.Terminal.ScrollbackCapacity = 2500;
            SettingsSaveResult seed = store.Save(initial, expectedRevision: 0);
            Assert.True(seed.Succeeded);
            string diskBefore = File.ReadAllText(settingsPath, Encoding.UTF8);

            string mutexName = WorkCtlSettingsStore.ComputeMutexName(settingsPath);
            string psScript =
                $"$m = [System.Threading.Mutex]::new($false, '{mutexName}'); " +
                $"$ok = $m.WaitOne(5000); " +
                $"if ($ok) {{ " +
                $"  [System.IO.File]::WriteAllText('{readyFile}', 'LOCKED'); " +
                $"  $sw = [System.Diagnostics.Stopwatch]::StartNew(); " +
                $"  while (-not [System.IO.File]::Exists('{releaseFile}') -and $sw.ElapsedMilliseconds -lt 15000) {{ Start-Sleep -Milliseconds 40 }} " +
                $"  $m.ReleaseMutex(); " +
                $"}}; $m.Dispose()";

            using var holder = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -Command \"{psScript}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            holder.Start();

            // Wait for cross-process holder to acquire the named mutex
            var sw = Stopwatch.StartNew();
            while (!File.Exists(readyFile) && sw.ElapsedMilliseconds < 8000)
                Thread.Sleep(25);
            Assert.True(File.Exists(readyFile), "Child mutex holder did not acquire mutex in time.");

            // 1. Load must return IsBusy=true without reading/mutating disk
            SettingsLoadResult busyLoad = store.Load();
            Assert.True(busyLoad.IsBusy);
            Assert.False(busyLoad.LoadedFromDisk);

            // 2. Save must return IsBusy=true and leave disk byte-for-byte intact
            WorkCtlSettings draft = initial.Clone();
            draft.Terminal.ScrollbackCapacity = 4000;
            SettingsSaveResult busySave = store.Save(draft, expectedRevision: seed.SavedRevision);
            Assert.False(busySave.Succeeded);
            Assert.True(busySave.IsBusy);
            Assert.Equal(diskBefore, File.ReadAllText(settingsPath, Encoding.UTF8));

            // 3. SaveNamedLayout must also return IsBusy=true and leave disk intact
            var namedLayout = new PersistedNamedLayout { Name = "BusyCheck", Workspaces = [] };
            SettingsSaveResult busyLayout = store.SaveNamedLayout("BusyCheck", namedLayout, expectedRevision: seed.SavedRevision);
            Assert.False(busyLayout.Succeeded);
            Assert.True(busyLayout.IsBusy);
            Assert.Equal(diskBefore, File.ReadAllText(settingsPath, Encoding.UTF8));

            // 4. Signal release and wait for holder to exit cleanly
            File.WriteAllText(releaseFile, "GO");
            Assert.True(holder.WaitForExit(8000));

            // 5. Retry Save and SaveNamedLayout — both must now succeed cleanly
            SettingsSaveResult retrySave = store.Save(draft, expectedRevision: seed.SavedRevision);
            Assert.True(retrySave.Succeeded);
            Assert.False(retrySave.IsBusy);

            SettingsSaveResult retryLayout = store.SaveNamedLayout("BusyCheck", namedLayout, expectedRevision: retrySave.SavedRevision);
            Assert.True(retryLayout.Succeeded);
            Assert.False(retryLayout.IsBusy);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // F-02: Atomic shortcut migration detects raw-JSON legacy R4 without shortcutDefaultsVersion,
    // preserves disabled ("") bindings, aborts atomically on conflict, and resolves cleanly when chosen.
    [Fact]
    public void ShortcutMigration_LegacyR4WithoutVersion_DetectsConflict_AbortsAtomically_AndResolves()
    {
        string dir = CreateTempDir("r4mig");
        string settingsPath = Path.Combine(dir, "settings.json");

        try
        {
            // Real legacy R4.2 JSON: omits shortcutDefaultsVersion, custom open.assistant=Ctrl+Shift+P
            // (collides with R5 open.palette=Ctrl+Shift+P), and explicitly disabled open.projects=""
            string legacyJson = """
            {
              "schemaVersion": 1,
              "revision": 3,
              "shortcuts": {
                "open.palette": "Ctrl+Shift+K",
                "open.assistant": "Ctrl+Shift+P",
                "open.projects": "",
                "terminal.new_tab": "Ctrl+Shift+N"
              }
            }
            """;
            File.WriteAllText(settingsPath, legacyJson, new UTF8Encoding(false));

            var store = new WorkCtlSettingsStore(settingsPath);
            SettingsLoadResult loaded = store.Load();
            Assert.True(loaded.LoadedFromDisk);
            Assert.False(loaded.RecoveredFromCorruption);
            Assert.Equal(4, loaded.Settings.ShortcutDefaultsVersion);
            Assert.Equal("", loaded.Settings.Shortcuts["open.projects"]);
            Assert.Equal("Ctrl+Shift+P", loaded.Settings.Shortcuts["open.assistant"]);

            ShortcutMigrationPreview preview = ShortcutRegistry.PreviewR5Migration(loaded.Settings);
            Assert.True(preview.MigrationAvailable);
            Assert.NotNull(preview.Conflicts);
            Assert.NotEmpty(preview.Conflicts!);
            Assert.Contains(preview.PreservedCustomizations, c => c.ActionId == "open.projects" && c.OldChord == "");

            // AdoptNonConflictingOnly MUST abort atomically with ZERO mutations
            string beforePalette = loaded.Settings.Shortcuts["open.palette"];
            string beforeNewTab = loaded.Settings.Shortcuts["terminal.new_tab"];
            ShortcutMigrationPreview aborted = ShortcutRegistry.ApplyR5RecommendedDefaults(
                loaded.Settings,
                ShortcutMigrationResolution.AdoptNonConflictingOnly);
            Assert.False(aborted.Applied);
            Assert.Equal(4, loaded.Settings.ShortcutDefaultsVersion);
            Assert.False(loaded.Settings.ShortcutMigrationDismissed);
            Assert.Equal(beforePalette, loaded.Settings.Shortcuts["open.palette"]);
            Assert.Equal(beforeNewTab, loaded.Settings.Shortcuts["terminal.new_tab"]);

            // AdoptAndOverwriteConflictingCustom MUST commit atomically and preserve unrelated disabled binding
            ShortcutMigrationPreview resolved = ShortcutRegistry.ApplyR5RecommendedDefaults(
                loaded.Settings,
                ShortcutMigrationResolution.AdoptAndOverwriteConflictingCustom);
            Assert.True(resolved.Applied);
            Assert.Empty(resolved.Conflicts!);
            Assert.Equal(ShortcutRegistry.CurrentDefaultsVersion, loaded.Settings.ShortcutDefaultsVersion);
            Assert.Equal("Ctrl+Shift+P", loaded.Settings.Shortcuts["open.palette"]);
            Assert.Equal("Ctrl+Shift+I", loaded.Settings.Shortcuts["open.assistant"]);
            Assert.Equal("", loaded.Settings.Shortcuts["open.projects"]);
            Assert.Empty(ShortcutRegistry.ValidateBindings(loaded.Settings.Shortcuts));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // F-04: Sequence-based selection anchor remains pinned when scrollback grows or viewport scrolls,
    // and invalidates cleanly on eviction, resize, alt-screen transition, and CSI 3 J.
    [Fact]
    public void VtTerminalBuffer_SelectionAnchor_StableAcrossScroll_AndInvalidatesOnEvictionResizeAltScreenCsi3J()
    {
        var buf = new VtTerminalBuffer(cols: 40, rows: 5, maxScrollbackLines: 200);
        for (int i = 0; i < 15; i++)
            buf.Feed($"LINE-{i:D3}-PAYLOAD\r\n");

        // Capture anchor on viewport row 1 at scrollOffset=0
        TerminalSelectionAnchor? anchorOpt = buf.CreateSelectionAnchorFromViewport(row: 1, col: 0, scrollOffsetFromBottom: 0);
        Assert.NotNull(anchorOpt);
        TerminalSelectionAnchor anchor = anchorOpt!.Value;

        // Scroll up by 3 lines and drag to row 3 — anchor LineSeqId must NOT shift
        TerminalSelectionRange? rangeAfterScroll = buf.CreateSelectionFromAnchor(anchor, endRow: 3, endCol: 10, scrollOffsetFromBottom: 3);
        Assert.NotNull(rangeAfterScroll);
        Assert.Equal(anchor.Point.LineSeqId, Math.Max(rangeAfterScroll!.Start.LineSeqId, rangeAfterScroll.End.LineSeqId));

        // Feed 250 more lines to evict the anchor from 200-line scrollback
        for (int i = 0; i < 250; i++)
            buf.Feed($"EVICT-{i:D3}\r\n");
        Assert.Null(buf.CreateSelectionFromAnchor(anchor, endRow: 2, endCol: 5, scrollOffsetFromBottom: 0));

        // Fresh anchor invalidated by CSI 3 J (clear scrollback + bump generation)
        TerminalSelectionAnchor anchor2 = buf.CreateSelectionAnchorFromViewport(0, 0, 0)!.Value;
        long genBefore = buf.BufferGeneration;
        buf.Feed("\x1b[3J");
        Assert.True(buf.BufferGeneration > genBefore);
        Assert.Equal(0, buf.ScrollbackCount);
        Assert.Null(buf.CreateSelectionFromAnchor(anchor2, 1, 5, 0));

        // Fresh anchor invalidated by resize
        buf.Feed("RESIZE-TEST\r\n");
        TerminalSelectionAnchor anchor3 = buf.CreateSelectionAnchorFromViewport(0, 0, 0)!.Value;
        buf.Resize(50, 8);
        Assert.Null(buf.CreateSelectionFromAnchor(anchor3, 1, 5, 0));

        // Fresh anchor invalidated by alt-screen transition
        TerminalSelectionAnchor anchor4 = buf.CreateSelectionAnchorFromViewport(0, 0, 0)!.Value;
        buf.Feed("\x1b[?1049h");
        Assert.Null(buf.CreateSelectionFromAnchor(anchor4, 1, 5, 0));
    }

    // F-06: ConPTY ref-counted SafeProcessHandle teardown under concurrent WaitForExit polling.
    [Fact]
    public async Task ConPtyTerminalSession_ConcurrentWaitForExitAndDispose_DoesNotThrowInvalidHandle()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        WorkctlPathsConfig config = WorkctlPathsConfig.FromEnvironment();
        using var session = ConPtyTerminalSession.Start(TerminalShellProfile.PowerShell, config, Environment.CurrentDirectory, 80, 24);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task waiter = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                _ = session.WaitForExit(15);
            }
        }, ct);

        await Task.Delay(120, ct);
        session.Dispose();
        cts.Cancel();
        await waiter;

        Assert.True(session.WaitForExit(10));
    }

    // F-09: Mutable compatibility dictionary concurrent mutation does not crash ResolveActionForChord.
    [Fact]
    public async Task ShortcutRegistry_ConcurrentMutableDictionaryLookup_DoesNotThrow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var dict = ShortcutRegistry.CreateDefaultBindings();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(350));

        Task writer = Task.Run(() =>
        {
            int i = 0;
            while (!cts.IsCancellationRequested)
            {
                dict["open.palette"] = (i++ & 1) == 0 ? "Ctrl+Shift+P" : "Ctrl+Shift+K";
            }
        }, ct);

        Task reader = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                _ = ShortcutRegistry.ResolveActionForChord(dict, "Ctrl+Shift+P", ShortcutScope.Terminal);
            }
        }, ct);

        await Task.WhenAll(writer, reader);
    }

    // F-10: ExportSanitizedDiagnostics redacts LogDirectory while local GetStats preserves it.
    [Fact]
    public void TelemetryLogger_ExportSanitizedDiagnostics_RedactsLogDirectory()
    {
        string dir = CreateTempDir("telemetry_redact");
        try
        {
            var logger = new WorkCtlTelemetryLogger(dir);
            logger.Emit("WorkCtlTests", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "test.event", "ok");

            TelemetryLoggerStats localStats = logger.GetStats();
            Assert.Equal(dir, localStats.LogDirectory);

            string exportPath = Path.Combine(dir, "sanitized_diag.json");
            Assert.True(logger.ExportSanitizedDiagnostics(exportPath));
            string json = File.ReadAllText(exportPath, Encoding.UTF8);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            string exportedLogDir = doc.RootElement.GetProperty("stats").GetProperty("logDirectory").GetString() ?? "";
            Assert.DoesNotContain(Environment.UserName, exportedLogDir, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(dir, exportedLogDir);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
