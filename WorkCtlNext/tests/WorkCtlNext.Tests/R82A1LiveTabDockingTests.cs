using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R82A1LiveTabDockingTests
{
    [Fact]
    public void MoveTab_SameGroupReorder_PreservesDescriptorIdentityAndOrder()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("WS-Reorder", WorkspacePaneType.Terminal, workingDirectory: @"C:\Work\Alpha", sessionId: "sess-t1");
        PaneTabGroup grp = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First();
        string p1 = grp.Tabs[0].PaneId;
        string p2 = engine.AddInternalTab(ws, grp.GroupId, WorkspacePaneType.Files, workingDirectory: @"C:\Work\Alpha").AffectedPaneId!;
        string p3 = engine.AddInternalTab(ws, grp.GroupId, WorkspacePaneType.Verification, workingDirectory: @"C:\Work\Alpha").AffectedPaneId!;

        // Move p1 to end (index 3 -> settles at index 2)
        WorkspaceOperationResult res = engine.MoveTab(ws, p1, grp.GroupId, TabDropZone.TabStripInsert, targetInsertIndex: 3);
        Assert.True(res.Succeeded);
        Assert.Equal([p2, p3, p1], grp.Tabs.Select(t => t.PaneId).ToArray());
        Assert.Equal(p1, grp.ActivePaneId);

        // Verify live session identity and working directory untouched
        (_, WorkspacePaneDescriptor? moved) = engine.FindPaneById(ws, p1);
        Assert.Equal("sess-t1", moved!.SessionId);
        Assert.Equal(@"C:\Work\Alpha", moved.WorkingDirectory);

        // Move p1 back to index 0
        WorkspaceOperationResult res2 = engine.MoveTab(ws, p1, grp.GroupId, TabDropZone.TabStripInsert, targetInsertIndex: 0);
        Assert.True(res2.Succeeded);
        Assert.Equal([p1, p2, p3], grp.Tabs.Select(t => t.PaneId).ToArray());
    }

    [Fact]
    public void MoveTab_CrossGroupAndEmptySourceCollapse_PreservesLiveSessionAndContext()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("WS-Cross", WorkspacePaneType.Terminal, projectId: "ProjA", workingDirectory: @"C:\Work\Alpha", sessionId: "sess-alpha");
        PaneTabGroup g1 = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First();
        string alphaPaneId = g1.Tabs[0].PaneId;
        engine.UpdatePaneMetadata(ws, alphaPaneId, contextSyncMode: PaneContextSyncMode.Independent, projectId: "PinnedAlpha");

        WorkspaceOperationResult split = engine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.Files, workingDirectory: @"C:\Work\Beta");
        Assert.True(split.Succeeded);
        string g2Id = split.AffectedGroupId!;
        string betaPaneId = split.AffectedPaneId!;

        // Move sole tab from g1 into g2 (center docking) -> g1 must collapse cleanly
        WorkspaceOperationResult move = engine.MoveTab(ws, alphaPaneId, g2Id, TabDropZone.Center);
        Assert.True(move.Succeeded);

        List<PaneTabGroup> remainingGroups = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).ToList();
        Assert.Single(remainingGroups);
        Assert.Equal(g2Id, remainingGroups[0].GroupId);
        Assert.Equal(2, remainingGroups[0].Tabs.Count);
        Assert.Equal(alphaPaneId, remainingGroups[0].ActivePaneId);

        // Verify zero silent CWD/project/mode/session mutation
        (_, WorkspacePaneDescriptor? movedAlpha) = engine.FindPaneById(ws, alphaPaneId);
        Assert.Equal("sess-alpha", movedAlpha!.SessionId);
        Assert.Equal(@"C:\Work\Alpha", movedAlpha.WorkingDirectory);
        Assert.Equal("PinnedAlpha", movedAlpha.ProjectId);
        Assert.Equal(PaneContextSyncMode.Independent, movedAlpha.ContextSyncMode);

        // Beta pane also untouched
        (_, WorkspacePaneDescriptor? untouchedBeta) = engine.FindPaneById(ws, betaPaneId);
        Assert.Equal(@"C:\Work\Beta", untouchedBeta!.WorkingDirectory);
    }

    [Theory]
    [InlineData(TabDropZone.Left, SplitOrientation.Vertical, true)]
    [InlineData(TabDropZone.Right, SplitOrientation.Vertical, false)]
    [InlineData(TabDropZone.Top, SplitOrientation.Horizontal, true)]
    [InlineData(TabDropZone.Bottom, SplitOrientation.Horizontal, false)]
    public void MoveTab_EdgeDocking_CreatesExpectedDirectionalSplitAndPreservesPanes(
        TabDropZone zone,
        SplitOrientation expectedOrientation,
        bool expectMovedFirst)
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("WS-Edge", WorkspacePaneType.Terminal, workingDirectory: @"C:\Work\A", sessionId: "sess-1");
        PaneTabGroup g1 = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First();
        string p1 = g1.Tabs[0].PaneId;
        string p2 = engine.AddInternalTab(ws, g1.GroupId, WorkspacePaneType.Editor, workingDirectory: @"C:\Work\A").AffectedPaneId!;

        WorkspaceOperationResult res = engine.MoveTab(ws, p2, g1.GroupId, zone);
        Assert.True(res.Succeeded);
        Assert.True(ws.Root.IsSplit);
        Assert.Equal(expectedOrientation, ws.Root.Orientation);
        Assert.Equal(2, DynamicWorkspaceEngine.CountPanes(ws.Root));

        string firstPaneId = ws.Root.First!.TabGroup!.Tabs[0].PaneId;
        string secondPaneId = ws.Root.Second!.TabGroup!.Tabs[0].PaneId;
        if (expectMovedFirst)
        {
            Assert.Equal(p2, firstPaneId);
            Assert.Equal(p1, secondPaneId);
        }
        else
        {
            Assert.Equal(p1, firstPaneId);
            Assert.Equal(p2, secondPaneId);
        }
    }

    [Fact]
    public void MoveTab_SingleTabOwnEdgeIsNoOp_AndRejectsInvalidIdsAndTabLimit()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("WS-Guard", WorkspacePaneType.Terminal, workingDirectory: @"C:\Work\A");
        PaneTabGroup g1 = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First();
        string p1 = g1.Tabs[0].PaneId;

        // Dropping sole tab onto its own edge is a safe no-op
        WorkspaceOperationResult selfEdge = engine.MoveTab(ws, p1, g1.GroupId, TabDropZone.Right);
        Assert.True(selfEdge.Succeeded);
        Assert.False(ws.Root.IsSplit);

        // Reject unknown pane / group
        Assert.False(engine.MoveTab(ws, "nonexistent-pane", g1.GroupId, TabDropZone.Center).Succeeded);
        Assert.False(engine.MoveTab(ws, p1, "nonexistent-group", TabDropZone.Center).Succeeded);

        // Enforce MaxTabsPerGroup on target group
        WorkspaceOperationResult split = engine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.Files);
        string g2Id = split.AffectedGroupId!;
        for (int i = 1; i < WorkspaceLayoutLimits.MaxTabsPerGroup; i++)
            Assert.True(engine.AddInternalTab(ws, g2Id, WorkspacePaneType.Files).Succeeded);

        int beforeCount = DynamicWorkspaceEngine.CountPanes(ws.Root);
        WorkspaceOperationResult blocked = engine.MoveTab(ws, p1, g2Id, TabDropZone.Center);
        Assert.False(blocked.Succeeded);
        Assert.Equal(beforeCount, DynamicWorkspaceEngine.CountPanes(ws.Root));
    }

    [Fact]
    public void MoveTab_KeyboardRelativeMove_AndLayoutSaveRestoreInCodingPreset()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateCodingWorkspacePreset(projectId: "ProjectAlpha", workingDirectory: @"C:\Work\Alpha");
        List<PaneTabGroup> groups = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).ToList();
        Assert.Equal(3, groups.Count);
        int totalPanes = DynamicWorkspaceEngine.CountPanes(ws.Root);

        // Find Verification tab in bottom tools group and move it via keyboard helper to next group
        WorkspacePaneDescriptor verify = groups.SelectMany(g => g.Tabs).First(t => t.PaneType == WorkspacePaneType.Verification);
        WorkspaceOperationResult moved = engine.MoveTabToRelativeGroup(ws, verify.PaneId, +1);
        Assert.True(moved.Succeeded);
        Assert.Equal(totalPanes, DynamicWorkspaceEngine.CountPanes(ws.Root));

        // Verify adaptive mode transitions preserve all tabs
        engine.UpdateAdaptiveMode(ws, 900, 700);
        Assert.Equal(totalPanes, DynamicWorkspaceEngine.CountPanes(ws.Root));
        engine.UpdateAdaptiveMode(ws, 1600, 900);
        Assert.Equal(totalPanes, DynamicWorkspaceEngine.CountPanes(ws.Root));

        // Export and restore layout round-trip
        PersistedWorkspaceLayout exported = engine.ExportMetadata(ws);
        var restoredEngine = new DynamicWorkspaceEngine();
        (WorkspaceTabState restoredWs, bool usedFallback, _) = restoredEngine.RestoreFromPersistedMetadata(exported);
        Assert.False(usedFallback);
        Assert.Equal(totalPanes, DynamicWorkspaceEngine.CountPanes(restoredWs.Root));
    }
}
