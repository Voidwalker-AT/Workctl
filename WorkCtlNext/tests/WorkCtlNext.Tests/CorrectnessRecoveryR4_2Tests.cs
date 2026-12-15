using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class CorrectnessRecoveryR4_2Tests
{
    private static string MakeTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void F01_RestoreFromPersistedMetadata_MintsFreshRuntimeIdentities_AndRemapsSelections()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState original = engine.CreatePresetWorkspace(WorkspacePresetKind.DualTerminal, workingDirectory: Path.GetTempPath());
        List<PaneTabGroup> origGroups = DynamicWorkspaceEngine.EnumerateGroups(original.Root).ToList();
        Assert.Equal(2, origGroups.Count);

        // Select second group and add a second tab there so ActiveGroupId and ActivePaneId are non-default.
        original.ActiveGroupId = origGroups[1].GroupId;
        var addedPane = new WorkspacePaneDescriptor(
            PaneId: "pane-files-orig-2",
            PaneType: WorkspacePaneType.Files,
            Title: "Files",
            ProjectId: null,
            WorkingDirectory: Path.GetTempPath(),
            SessionId: null,
            IsSessionSpawned: false,
            CreatedUtc: DateTimeOffset.UtcNow);
        origGroups[1].Tabs.Add(addedPane);
        origGroups[1].ActivePaneId = addedPane.PaneId;

        PersistedWorkspaceLayout persisted = engine.ExportMetadata(original);

        HashSet<string> origNodeIds = CollectNodeIds(original.Root);
        HashSet<string> origGroupIds = origGroups.Select(g => g.GroupId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> origPaneIds = origGroups.SelectMany(g => g.Tabs).Select(t => t.PaneId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        (WorkspaceTabState r1, bool fb1, string? warn1) = engine.RestoreFromPersistedMetadata(persisted);
        (WorkspaceTabState r2, bool fb2, string? warn2) = engine.RestoreFromPersistedMetadata(persisted);

        Assert.False(fb1, warn1);
        Assert.False(fb2, warn2);
        Assert.NotEqual(original.WorkspaceId, r1.WorkspaceId);
        Assert.NotEqual(original.WorkspaceId, r2.WorkspaceId);
        Assert.NotEqual(r1.WorkspaceId, r2.WorkspaceId);
        Assert.Null(r1.MaximizedPaneId);
        Assert.Null(r2.MaximizedPaneId);

        HashSet<string> r1NodeIds = CollectNodeIds(r1.Root);
        HashSet<string> r2NodeIds = CollectNodeIds(r2.Root);
        Assert.Empty(origNodeIds.Intersect(r1NodeIds, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(origNodeIds.Intersect(r2NodeIds, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(r1NodeIds.Intersect(r2NodeIds, StringComparer.OrdinalIgnoreCase));

        List<PaneTabGroup> r1Groups = DynamicWorkspaceEngine.EnumerateGroups(r1.Root).ToList();
        List<PaneTabGroup> r2Groups = DynamicWorkspaceEngine.EnumerateGroups(r2.Root).ToList();
        Assert.Equal(2, r1Groups.Count);
        Assert.Equal(2, r2Groups.Count);

        HashSet<string> r1GroupIds = r1Groups.Select(g => g.GroupId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> r2GroupIds = r2Groups.Select(g => g.GroupId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(origGroupIds.Intersect(r1GroupIds, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(origGroupIds.Intersect(r2GroupIds, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(r1GroupIds.Intersect(r2GroupIds, StringComparer.OrdinalIgnoreCase));

        HashSet<string> r1PaneIds = r1Groups.SelectMany(g => g.Tabs).Select(t => t.PaneId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> r2PaneIds = r2Groups.SelectMany(g => g.Tabs).Select(t => t.PaneId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(origPaneIds.Intersect(r1PaneIds, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(origPaneIds.Intersect(r2PaneIds, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(r1PaneIds.Intersect(r2PaneIds, StringComparer.OrdinalIgnoreCase));

        // ActiveGroupId must point to the remapped second group, and ActivePaneId must point to the remapped Files pane.
        Assert.Equal(r1Groups[1].GroupId, r1.ActiveGroupId);
        Assert.Equal(r1Groups[1].Tabs[1].PaneId, r1Groups[1].ActivePaneId);
        Assert.Equal(WorkspacePaneType.Files, r1Groups[1].Tabs[1].PaneType);

        // Live session IDs must be stripped on restore (no handle reuse or command replay).
        Assert.All(r1Groups.SelectMany(g => g.Tabs), t =>
        {
            Assert.Null(t.SessionId);
            Assert.False(t.IsSessionSpawned);
        });
    }

    [Fact]
    public void F02_NamedLayoutConcurrency_DetectsStaleRevision_EvenWithIdenticalSourceWindowId()
    {
        string dir = MakeTempDir("workctl-r42-f02");
        string settingsPath = Path.Combine(dir, "settings.json");
        try
        {
            var store = new WorkCtlSettingsStore(settingsPath);
            WorkCtlSettings initial = store.Load().Settings;

            var engine = new DynamicWorkspaceEngine();
            WorkspaceTabState ws = engine.CreatePresetWorkspace(WorkspacePresetKind.DualTerminal, workingDirectory: Path.GetTempPath());
            PersistedWorkspaceLayout exported = engine.ExportMetadata(ws);

            var layoutA = new PersistedNamedLayout
            {
                Name = "Daily",
                Workspaces = [exported],
                ActiveWorkspaceIndex = 0,
                SourceWindowId = "win-same-id"
            };

            // Initial save from expectedLayoutRevision=0 succeeds with SavedLayoutRevision=1
            SettingsSaveResult save1 = store.SaveNamedLayout(
                "Daily", layoutA, expectedRevision: initial.Revision, expectedLayoutRevision: 0);
            Assert.True(save1.Succeeded);
            Assert.Equal(1, save1.SavedLayoutRevision);

            // Second writer with the SAME SourceWindowId and stale expectedLayoutRevision=0 MUST conflict
            var layoutB = new PersistedNamedLayout
            {
                Name = "Daily",
                Workspaces = [exported],
                ActiveWorkspaceIndex = 0,
                SourceWindowId = "win-same-id"
            };
            SettingsSaveResult conflict1 = store.SaveNamedLayout(
                "Daily", layoutB, expectedRevision: save1.SavedRevision, expectedLayoutRevision: 0);
            Assert.False(conflict1.Succeeded);
            Assert.True(conflict1.ConflictDetected);
            Assert.Equal(1, conflict1.DiskLayoutRevision);

            // Explicit overwrite authorized for exact disk revision 1 succeeds -> revision 2
            SettingsSaveResult overwrite1 = store.SaveNamedLayout(
                "Daily", layoutB, expectedRevision: save1.SavedRevision, overwriteSameNameConflict: true, expectedLayoutRevision: 0, authorizedOverwriteRevision: 1);
            Assert.True(overwrite1.Succeeded);
            Assert.Equal(2, overwrite1.SavedLayoutRevision);

            // Stale overwrite authorized for revision 1 when disk is already revision 2 MUST fail
            SettingsSaveResult staleAuth = store.SaveNamedLayout(
                "Daily", layoutA, expectedRevision: overwrite1.SavedRevision, overwriteSameNameConflict: true, expectedLayoutRevision: 1, authorizedOverwriteRevision: 1);
            Assert.False(staleAuth.Succeeded);
            Assert.True(staleAuth.ConflictDetected);
            Assert.Equal(2, staleAuth.DiskLayoutRevision);

            // Backward-compatible legacy revision-0 layout on disk is treated as revision 1
            WorkCtlSettings raw = store.Load().Settings;
            raw.Layout.NamedLayouts["LegacyZero"] = new PersistedNamedLayout
            {
                Name = "LegacyZero",
                Revision = 0,
                Workspaces = [exported],
                ActiveWorkspaceIndex = 0,
                SourceWindowId = "win-legacy"
            };
            SettingsSaveResult seedLegacy = store.Save(raw, raw.Revision, forceOverwrite: true);
            Assert.True(seedLegacy.Succeeded);

            SettingsSaveResult legacyConflict = store.SaveNamedLayout(
                "LegacyZero", layoutA, expectedRevision: seedLegacy.SavedRevision, expectedLayoutRevision: 0);
            Assert.False(legacyConflict.Succeeded);
            Assert.True(legacyConflict.ConflictDetected);
            Assert.Equal(1, legacyConflict.DiskLayoutRevision);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F03_UnifiedTrustedShellResolver_AllowsTrustedRoots_RejectsUntrusted_AndNeverSilentlySubstitutes()
    {
        string tempDir = MakeTempDir("workctl-r42-f03");
        try
        {
            WorkctlPathsConfig config = WorkctlPathsConfig.FromEnvironment();

            // Trusted CMD and Windows PowerShell 5.1 resolve cleanly with allowSilentFallback: false
            ConPtyTerminalSession.ShellProfileResolutionResult cmdRes =
                ConPtyTerminalSession.TryResolveShellProfile(TerminalShellProfile.Cmd, config, allowSilentFallback: false);
            Assert.True(cmdRes.Resolved);
            Assert.Equal(TerminalShellProfile.Cmd, cmdRes.ResolvedProfile);
            Assert.EndsWith("cmd.exe", cmdRes.ResolvedExecutable!, StringComparison.OrdinalIgnoreCase);

            ConPtyTerminalSession.ShellProfileResolutionResult winPsRes =
                ConPtyTerminalSession.TryResolveShellProfile(TerminalShellProfile.WindowsPowerShell, config, allowSilentFallback: false);
            Assert.True(winPsRes.Resolved);
            Assert.Equal(TerminalShellProfile.WindowsPowerShell, winPsRes.ResolvedProfile);
            Assert.EndsWith("powershell.exe", winPsRes.ResolvedExecutable!, StringComparison.OrdinalIgnoreCase);

            // Spoofed pwsh.exe in Temp directory MUST be rejected
            string fakePwsh = Path.Combine(tempDir, "pwsh.exe");
            File.WriteAllText(fakePwsh, "not a real shell");
            Assert.False(ConPtyTerminalSession.IsTrustedShellExecutable(TerminalShellProfile.PowerShell, fakePwsh, config));

            ConPtyTerminalSession.ShellProfileResolutionResult rejectedTemp =
                ConPtyTerminalSession.TryResolveShellProfile(TerminalShellProfile.PowerShell, config, savedShellExecutable: fakePwsh, allowSilentFallback: false);
            Assert.False(rejectedTemp.Resolved);
            Assert.True(rejectedTemp.SavedExecutableRejected);
            Assert.NotEqual(Path.GetFullPath(fakePwsh), rejectedTemp.ResolvedExecutable ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            // UNC and device paths MUST be rejected
            Assert.False(ConPtyTerminalSession.IsTrustedShellExecutable(TerminalShellProfile.PowerShell, @"\\attacker\share\pwsh.exe", config));
            Assert.False(ConPtyTerminalSession.IsTrustedShellExecutable(TerminalShellProfile.Cmd, @"\\?\C:\Windows\System32\cmd.exe", config));

            // Cross-profile filename spoofing (cmd.exe requested with powershell.exe) MUST be rejected
            ConPtyTerminalSession.ShellProfileResolutionResult spoofedProfile =
                ConPtyTerminalSession.TryResolveShellProfile(TerminalShellProfile.Cmd, config, savedShellExecutable: winPsRes.ResolvedExecutable, allowSilentFallback: false);
            Assert.False(spoofedProfile.Resolved);
            Assert.True(spoofedProfile.SavedExecutableRejected);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F04_CommandCollisionProtection_ChecksPathExt_AppendsShimDir_AndProtectsAllCommands()
    {
        string tempBin = MakeTempDir("workctl-r42-f04-bin");
        try
        {
            File.WriteAllText(Path.Combine(tempBin, "workctl.exe"), "stub");
            File.WriteAllText(Path.Combine(tempBin, "wctl.ps1"), "stub");
            File.WriteAllText(Path.Combine(tempBin, "wc.cmd"), "stub");
            File.WriteAllText(Path.Combine(tempBin, "customcmd.xyz"), "stub");

            Assert.True(ConPtyTerminalSession.IsCommandOnPath("customcmd", tempBin, ".XYZ;.EXE"));
            Assert.False(ConPtyTerminalSession.IsCommandOnPath("customcmd", tempBin, ".EXE;.CMD"));

            // All 3 commands collide -> all 3 shims skipped
            ConPtyTerminalSession.SessionShimPlan collidingPlan =
                ConPtyTerminalSession.PlanSessionShims(@"C:\fake\workctl-next.exe", tempBin, enableShortWcAlias: true);
            Assert.False(collidingPlan.CreateWorkctlShim);
            Assert.False(collidingPlan.CreateWctlShim);
            Assert.False(collidingPlan.CreateWcShim);
            Assert.False(string.IsNullOrWhiteSpace(collidingPlan.WorkctlSkippedReason));
            Assert.False(string.IsNullOrWhiteSpace(collidingPlan.WctlSkippedReason));
            Assert.False(string.IsNullOrWhiteSpace(collidingPlan.WcSkippedReason));

            // Clean PATH with default opt-in wc=false -> workctl & wctl created, wc disabled
            string emptyDir = Path.Combine(tempBin, "empty");
            Directory.CreateDirectory(emptyDir);
            ConPtyTerminalSession.SessionShimPlan cleanDefault =
                ConPtyTerminalSession.PlanSessionShims(@"C:\fake\workctl-next.exe", emptyDir, enableShortWcAlias: false);
            Assert.True(cleanDefault.CreateWorkctlShim);
            Assert.True(cleanDefault.CreateWctlShim);
            Assert.False(cleanDefault.CreateWcShim);

            // Real ConPTY CMD session exposes CommandDiagnostics with Appended (or Unmodified) PATH mode
            WorkctlPathsConfig config = WorkctlPathsConfig.FromEnvironment();
            using var session = ConPtyTerminalSession.Start(
                TerminalShellProfile.Cmd,
                config,
                workingDirectory: tempBin,
                enableShellIntegration: false,
                enableShortWcAlias: false,
                allowSilentFallback: false);

            Assert.NotNull(session.CommandDiagnostics);
            Assert.Equal(TerminalShellProfile.Cmd, session.CommandDiagnostics!.ResolvedProfile);
            Assert.EndsWith("cmd.exe", session.CommandDiagnostics.ShellExecutable, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(session.CommandDiagnostics.PathInjectionMode, new[] { "Appended", "Unmodified" });
        }
        finally
        {
            try { Directory.Delete(tempBin, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F05_CamelCaseSettingsFixture_RoundTripsCleanlyWithLayoutRevisionAndActiveIndex()
    {
        string dir = MakeTempDir("workctl-r42-f05");
        string settingsPath = Path.Combine(dir, "settings.json");
        try
        {
            var engine = new DynamicWorkspaceEngine();
            WorkspaceTabState ws1 = engine.CreateWorkspaceTab("Alpha", WorkspacePaneType.Terminal, workingDirectory: Path.GetTempPath());
            WorkspaceTabState ws2 = engine.CreateWorkspaceTab("Beta", WorkspacePaneType.Terminal, workingDirectory: Path.GetTempPath());

            var fixture = WorkCtlSettings.CreateDefaults();
            fixture.Revision = 3;
            fixture.Layout.RestoreWorkspaceLayoutOnStartup = false;
            fixture.Layout.StartupWorkspaceLayoutName = "MultiTab";
            fixture.Layout.NamedLayouts["MultiTab"] = new PersistedNamedLayout
            {
                Name = "MultiTab",
                Revision = 2,
                ActiveWorkspaceIndex = 1,
                SourceWindowId = "win-fixture-1",
                Workspaces = [engine.ExportMetadata(ws1), engine.ExportMetadata(ws2)]
            };

            string json = JsonSerializer.Serialize(fixture, WorkCtlSettingsStore.SerializerOptions);
            Assert.Contains("\"namedLayouts\"", json, StringComparison.Ordinal);
            Assert.Contains("\"activeWorkspaceIndex\"", json, StringComparison.Ordinal);
            File.WriteAllText(settingsPath, json);

            var store = new WorkCtlSettingsStore(settingsPath);
            SettingsLoadResult loaded = store.Load();

            Assert.True(loaded.LoadedFromDisk);
            Assert.False(loaded.RecoveredFromCorruption);
            Assert.Empty(loaded.Warnings);
            Assert.False(loaded.Settings.Layout.RestoreWorkspaceLayoutOnStartup);
            Assert.True(loaded.Settings.Layout.NamedLayouts.TryGetValue("MultiTab", out PersistedNamedLayout? restored));
            Assert.Equal(2, restored!.Revision);
            Assert.Equal(1, restored.ActiveWorkspaceIndex);
            Assert.Equal(2, restored.Workspaces.Count);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F02_AuthorizedOverwriteRevision_RequiresExplicitOverwriteFlag()
    {
        string dir = MakeTempDir("workctl-r42-m01");
        string settingsPath = Path.Combine(dir, "settings.json");
        try
        {
            var store = new WorkCtlSettingsStore(settingsPath);
            var engine = new DynamicWorkspaceEngine();
            WorkspaceTabState ws = engine.CreateWorkspaceTab("Main", WorkspacePaneType.Terminal, workingDirectory: Path.GetTempPath());
            PersistedNamedLayout MakeLayout(string src) => new()
            {
                Name = "Shared",
                SourceWindowId = src,
                Workspaces = [engine.ExportMetadata(ws)]
            };

            SettingsSaveResult s1 = store.SaveNamedLayout("Shared", MakeLayout("w1"), expectedRevision: 0, overwriteSameNameConflict: false, expectedLayoutRevision: 0);
            Assert.True(s1.Succeeded);
            Assert.Equal(1, s1.SavedLayoutRevision);

            SettingsSaveResult s2 = store.SaveNamedLayout("Shared", MakeLayout("w2"), expectedRevision: s1.SavedRevision, overwriteSameNameConflict: false, expectedLayoutRevision: 1);
            Assert.True(s2.Succeeded);
            Assert.Equal(2, s2.SavedLayoutRevision);

            // Passing authorizedOverwriteRevision without overwriteSameNameConflict=true must still conflict.
            SettingsSaveResult rejected = store.SaveNamedLayout(
                "Shared",
                MakeLayout("w1"),
                expectedRevision: s1.SavedRevision,
                overwriteSameNameConflict: false,
                expectedLayoutRevision: 1,
                authorizedOverwriteRevision: 2);
            Assert.False(rejected.Succeeded);
            Assert.True(rejected.ConflictDetected);
            Assert.Equal(2, rejected.DiskLayoutRevision);

            // Passing BOTH overwriteSameNameConflict=true AND exact authorizedOverwriteRevision succeeds.
            SettingsSaveResult accepted = store.SaveNamedLayout(
                "Shared",
                MakeLayout("w1"),
                expectedRevision: s2.SavedRevision,
                overwriteSameNameConflict: true,
                expectedLayoutRevision: 1,
                authorizedOverwriteRevision: 2);
            Assert.True(accepted.Succeeded);
            Assert.False(accepted.ConflictDetected);
            Assert.Equal(3, accepted.SavedLayoutRevision);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static HashSet<string> CollectNodeIds(WorkspaceLayoutNode node)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { node.NodeId };
        if (node.First is not null) ids.UnionWith(CollectNodeIds(node.First));
        if (node.Second is not null) ids.UnionWith(CollectNodeIds(node.Second));
        return ids;
    }
}
