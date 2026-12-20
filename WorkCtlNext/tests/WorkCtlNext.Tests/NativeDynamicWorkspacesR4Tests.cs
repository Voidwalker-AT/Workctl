using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class NativeDynamicWorkspacesR4Tests
{
    [Fact]
    public void CreatePresetWorkspace_SupportsAllFourR4Presets_WithDistinctIdentities()
    {
        var engine = new DynamicWorkspaceEngine();

        WorkspaceTabState def = engine.CreatePresetWorkspace(WorkspacePresetKind.DefaultTerminal);
        WorkspaceTabState dual = engine.CreatePresetWorkspace(WorkspacePresetKind.DualTerminal);
        WorkspaceTabState dev = engine.CreatePresetWorkspace(WorkspacePresetKind.Development, projectId: "proj-alpha", workingDirectory: @"C:\Temp");
        WorkspaceTabState proj = engine.CreatePresetWorkspace(WorkspacePresetKind.ProjectWorkspace, projectId: "proj-beta", workingDirectory: @"C:\Temp");

        Assert.Equal(4, engine.Workspaces.Count);
        Assert.Equal(4, engine.Workspaces.Select(w => w.WorkspaceId).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        Assert.False(def.Root.IsSplit);
        Assert.Equal(1, DynamicWorkspaceEngine.CountPanes(def.Root));

        Assert.True(dual.Root.IsSplit);
        Assert.Equal(SplitOrientation.Vertical, dual.Root.Orientation);
        Assert.Equal(2, DynamicWorkspaceEngine.CountPanes(dual.Root));
        Assert.All(DynamicWorkspaceEngine.EnumerateGroups(dual.Root).SelectMany(g => g.Tabs), p => Assert.Equal(WorkspacePaneType.Terminal, p.PaneType));

        Assert.True(dev.Root.IsSplit);
        var devTypes = DynamicWorkspaceEngine.EnumerateGroups(dev.Root).SelectMany(g => g.Tabs).Select(p => p.PaneType).ToList();
        Assert.Contains(WorkspacePaneType.Files, devTypes);
        Assert.Contains(WorkspacePaneType.Terminal, devTypes);

        Assert.True(proj.Root.IsSplit);
        var projTypes = DynamicWorkspaceEngine.EnumerateGroups(proj.Root).SelectMany(g => g.Tabs).Select(p => p.PaneType).ToList();
        Assert.Contains(WorkspacePaneType.Projects, projTypes);
        Assert.Contains(WorkspacePaneType.Files, projTypes);
        Assert.Contains(WorkspacePaneType.Terminal, projTypes);
    }

    [Fact]
    public void DuplicateWorkspaceLayout_CreatesFreshIds_AndNeverCopiesLiveSessions()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState original = engine.CreateWorkspaceTab("Main", WorkspacePaneType.Terminal, projectId: "proj-a", workingDirectory: @"C:\Work", sessionId: "term-live-001");
        engine.SplitActiveGroup(original, SplitOrientation.Vertical, WorkspacePaneType.Files, workingDirectory: @"C:\Work");
        engine.AddInternalTab(original, original.ActiveGroupId, WorkspacePaneType.Projects, title: "Projects");

        WorkspaceTabState? copy = engine.DuplicateWorkspaceLayout(original.WorkspaceId);
        Assert.NotNull(copy);
        Assert.NotEqual(original.WorkspaceId, copy!.WorkspaceId);
        Assert.Equal(DynamicWorkspaceEngine.CountPanes(original.Root), DynamicWorkspaceEngine.CountPanes(copy.Root));

        var origGroupIds = DynamicWorkspaceEngine.EnumerateGroups(original.Root).Select(g => g.GroupId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copyGroupIds = DynamicWorkspaceEngine.EnumerateGroups(copy.Root).Select(g => g.GroupId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(origGroupIds.Intersect(copyGroupIds));

        var origPaneIds = DynamicWorkspaceEngine.EnumerateGroups(original.Root).SelectMany(g => g.Tabs).Select(t => t.PaneId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copyPanes = DynamicWorkspaceEngine.EnumerateGroups(copy.Root).SelectMany(g => g.Tabs).ToList();
        Assert.Empty(origPaneIds.Intersect(copyPanes.Select(p => p.PaneId)));
        Assert.All(copyPanes, p =>
        {
            Assert.Null(p.SessionId);
            Assert.False(p.IsSessionSpawned);
        });
    }

    [Fact]
    public void WorkspaceContextIsolation_ProjectBindingInWorkspaceADoesNotAffectWorkspaceB()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState wsA = engine.CreatePresetWorkspace(WorkspacePresetKind.ProjectWorkspace, projectId: "project-a", workingDirectory: @"C:\ProjA");
        WorkspaceTabState wsB = engine.CreatePresetWorkspace(WorkspacePresetKind.ProjectWorkspace, projectId: "project-b", workingDirectory: @"C:\ProjB");

        WorkspacePaneDescriptor paneA = DynamicWorkspaceEngine.EnumerateGroups(wsA.Root).SelectMany(g => g.Tabs).First();
        wsA.ProjectId = "project-a-updated";
        engine.UpdatePaneMetadata(wsA, paneA.PaneId, projectId: "project-a-updated", workingDirectory: @"C:\ProjA\sub");

        Assert.Equal("project-a-updated", wsA.ProjectId);
        Assert.Equal("project-b", wsB.ProjectId);
        Assert.All(DynamicWorkspaceEngine.EnumerateGroups(wsB.Root).SelectMany(g => g.Tabs), p => Assert.Equal("project-b", p.ProjectId));
    }

    [Fact]
    public void InternalTabRelative_FocusDirection_AndEqualizeSplits_BehaveDeterministically()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("Dev");
        string firstGroupId = ws.ActiveGroupId;
        WorkspaceOperationResult add1 = engine.AddInternalTab(ws, firstGroupId, WorkspacePaneType.Files, "Files");
        WorkspaceOperationResult add2 = engine.AddInternalTab(ws, firstGroupId, WorkspacePaneType.Projects, "Projects");
        Assert.True(add1.Succeeded && add2.Succeeded);

        string activeBefore = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First().ActivePane!.PaneId;
        WorkspaceOperationResult next = engine.SwitchInternalTabRelative(ws, firstGroupId, 1);
        Assert.True(next.Succeeded);
        Assert.NotEqual(activeBefore, next.AffectedPaneId);

        WorkspaceOperationResult split = engine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.Terminal);
        Assert.True(split.Succeeded);
        Assert.True(engine.ResizeSplit(ws, ws.Root.NodeId, 0.72));
        Assert.Equal(0.72, ws.Root.Ratio, 3);

        engine.EqualizeSplits(ws);
        Assert.Equal(0.5, ws.Root.Ratio, 3);

        WorkspaceOperationResult focusLeft = engine.FocusDirection(ws, "left");
        Assert.True(focusLeft.Succeeded);
        Assert.Equal(firstGroupId, focusLeft.AffectedGroupId);

        WorkspaceOperationResult focusRight = engine.FocusDirection(ws, "right");
        Assert.True(focusRight.Succeeded);
        Assert.Equal(split.AffectedGroupId, focusRight.AffectedGroupId);
    }

    [Fact]
    public void LayoutPersistence_AtomicSaveRestore_AndCrossWindowRevisionConflict()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl-r4-layout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string settingsPath = Path.Combine(tempDir, "settings.json");
            var store = new WorkCtlSettingsStore(settingsPath);
            var engine = new DynamicWorkspaceEngine();
            WorkspaceTabState ws1 = engine.CreatePresetWorkspace(WorkspacePresetKind.Development, projectId: "proj-one", workingDirectory: tempDir, name: "DevOne");
            WorkspaceTabState ws2 = engine.CreatePresetWorkspace(WorkspacePresetKind.DualTerminal, workingDirectory: tempDir, name: "DualTwo");

            WorkCtlSettings s1 = store.Load().Settings;
            s1.Layout.RestoreLayoutOnStartup = true;
            s1.Layout.SavedWorkspaces = engine.Workspaces.Select(w => engine.ExportMetadata(w)).ToList();
            s1.Layout.ActiveWorkspaceIndex = 1;

            SettingsSaveResult save1 = store.Save(s1, expectedRevision: 1);
            Assert.True(save1.Succeeded);

            // Simulate second window holding stale revision 1 attempting to overwrite
            WorkCtlSettings staleDraft = WorkCtlSettings.CreateDefaults();
            SettingsSaveResult conflict = store.Save(staleDraft, expectedRevision: 1);
            Assert.False(conflict.Succeeded);
            Assert.True(conflict.ConflictDetected);

            // Reload and restore into fresh engine
            SettingsLoadResult loaded = store.Load();
            Assert.True(loaded.LoadedFromDisk);
            Assert.Equal(2, loaded.Settings.Layout.SavedWorkspaces.Count);
            Assert.Equal(1, loaded.Settings.Layout.ActiveWorkspaceIndex);

            var restoredEngine = new DynamicWorkspaceEngine();
            foreach (PersistedWorkspaceLayout layout in loaded.Settings.Layout.SavedWorkspaces)
            {
                (WorkspaceTabState restored, bool fallback, _) = restoredEngine.RestoreFromPersistedMetadata(layout);
                Assert.False(fallback);
                Assert.All(DynamicWorkspaceEngine.EnumerateGroups(restored.Root).SelectMany(g => g.Tabs), p =>
                {
                    Assert.Null(p.SessionId);
                    Assert.False(p.IsSessionSpawned);
                });
            }
            Assert.Equal("DevOne", restoredEngine.Workspaces[0].Name);
            Assert.Equal("DualTwo", restoredEngine.Workspaces[1].Name);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShortcutRegistry_R4WorkspaceBindings_HaveZeroConflicts()
    {
        Dictionary<string, string> defaults = ShortcutRegistry.CreateDefaultBindings();
        IReadOnlyList<ShortcutConflict> conflicts = ShortcutRegistry.ValidateBindings(defaults);
        Assert.Empty(conflicts);

        string[] requiredIds =
        [
            "window.new",
            "workspace.preset_picker",
            "workspace.next_internal_tab",
            "workspace.prev_internal_tab",
            "workspace.close_internal_tab",
            "workspace.equalize_splits",
            "workspace.split_right",
            "workspace.split_down",
            "workspace.toggle_maximize"
        ];
        foreach (string id in requiredIds)
        {
            Assert.True(defaults.ContainsKey(id), $"Missing shortcut action '{id}'.");
            Assert.False(string.IsNullOrWhiteSpace(defaults[id]), $"Empty default chord for '{id}'.");
        }
    }

    [Fact]
    public async Task ConPtyTerminalSession_RapidResizeDuringDispose_NeverThrowsOrDeadlocks()
    {
        WorkctlPathsConfig cfg = WorkctlPathsConfig.FromEnvironment();
        using var session = ConPtyTerminalSession.Start(TerminalShellProfile.Cmd, cfg, Environment.CurrentDirectory, 80, 24, enableShellIntegration: false);

        Task resizer = Task.Run(() =>
        {
            for (short i = 0; i < 40; i++)
            {
                session.Resize((short)(60 + (i % 40)), (short)(18 + (i % 15)));
                Thread.Sleep(2);
            }
        }, TestContext.Current.CancellationToken);

        await Task.Delay(25, TestContext.Current.CancellationToken);
        session.Dispose();
        await resizer;

        Assert.False(session.Resize(100, 30));
    }
}
