using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R82A1CrashAndReliabilityTests
{
    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WorkCtlNext.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate WorkCtlNext.slnx above test output directory.");
    }

    [Fact]
    public void Predecessor_ApplyWorkspaceProjectContext_MustNotMutateTabsDuringEnumeration()
    {
        // 1. Reproduce the exact predecessor failure mechanism on DynamicWorkspaceEngine:
        //    enumerating grp.Tabs while calling UpdatePaneMetadata replaces grp.Tabs[idx] and invalidates the enumerator.
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("WS-1", WorkspacePaneType.Projects, workingDirectory: Path.GetTempPath());
        WorkspaceOperationResult split1 = engine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.Verification, workingDirectory: Path.GetTempPath());
        Assert.True(split1.Succeeded);
        PaneTabGroup secondGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).Last();
        WorkspaceOperationResult addFiles = engine.AddInternalTab(ws, secondGroup.GroupId, WorkspacePaneType.Files, workingDirectory: Path.GetTempPath());
        Assert.True(addFiles.Succeeded);

        // Confirm that direct enumeration + UpdatePaneMetadata throws the exact Incident A exception
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
        {
            foreach (PaneTabGroup grp in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
            {
                foreach (WorkspacePaneDescriptor p in grp.Tabs)
                {
                    if (p.ContextSyncMode != PaneContextSyncMode.FollowWorkspace)
                        continue;
                    if (p.PaneType is WorkspacePaneType.Verification or WorkspacePaneType.Files or WorkspacePaneType.VisualPreview)
                    {
                        engine.UpdatePaneMetadata(ws, p.PaneId, projectId: "ProjectAlpha", workingDirectory: Path.GetTempPath());
                    }
                }
            }
        });
        Assert.Contains("Collection was modified", ex.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Verify MainWindow.Workspaces.cs no longer contains the unsafe direct foreach (grp.Tabs) mutation in ApplyWorkspaceProjectContext
        //    or SyncLivePaneMetadataBeforeSave.
        string workspacesCsPath = Path.Combine(FindRepoRoot(), "src", "WorkCtlTerminal", "MainWindow.Workspaces.cs");
        string source = File.ReadAllText(workspacesCsPath);

        int applyStart = source.IndexOf("private void ApplyWorkspaceProjectContext(", StringComparison.Ordinal);
        Assert.True(applyStart >= 0, "ApplyWorkspaceProjectContext not found.");
        int applyEnd = source.IndexOf("private void OpenOrFocusVerificationForWorkspace(", applyStart, StringComparison.Ordinal);
        Assert.True(applyEnd > applyStart);
        string applyBody = source[applyStart..applyEnd];
        Assert.DoesNotContain("foreach (WorkspacePaneDescriptor p in grp.Tabs)", applyBody, StringComparison.Ordinal);

        int syncStart = source.IndexOf("private void SyncLivePaneMetadataBeforeSave(", StringComparison.Ordinal);
        Assert.True(syncStart >= 0, "SyncLivePaneMetadataBeforeSave not found.");
        int syncEnd = source.IndexOf("private void SaveWorkspaceLayoutsToSettings(", syncStart, StringComparison.Ordinal);
        Assert.True(syncEnd > syncStart);
        string syncBody = source[syncStart..syncEnd];
        Assert.DoesNotContain("foreach (WorkspacePaneDescriptor p in group.Tabs)", syncBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyWorkspaceProjectContext_SingleGroupAndMultiGroupWithMultipleTabs_UpdatesAllFollowWorkspacePanesWithoutException()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("WS-Multi", WorkspacePaneType.Projects, workingDirectory: @"C:\Temp\Init");
        string projectsPaneId = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First().Tabs[0].PaneId;

        // Add Files and Verification into the same group as Projects
        string group1Id = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First().GroupId;
        WorkspaceOperationResult g1Files = engine.AddInternalTab(ws, group1Id, WorkspacePaneType.Files, workingDirectory: @"C:\Temp\Init");
        WorkspaceOperationResult g1Verify = engine.AddInternalTab(ws, group1Id, WorkspacePaneType.Verification, workingDirectory: @"C:\Temp\Init");
        Assert.True(g1Files.Succeeded && g1Verify.Succeeded);

        // Split into a second group with VisualPreview + Terminal + Editor
        WorkspaceOperationResult split = engine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.VisualPreview, workingDirectory: @"C:\Temp\Init");
        Assert.True(split.Succeeded);
        string group2Id = split.AffectedGroupId!;
        WorkspaceOperationResult g2Term = engine.AddInternalTab(ws, group2Id, WorkspacePaneType.Terminal, workingDirectory: @"C:\Temp\Init");
        WorkspaceOperationResult g2Editor = engine.AddInternalTab(ws, group2Id, WorkspacePaneType.Editor, workingDirectory: @"C:\Temp\Init");
        Assert.True(g2Term.Succeeded && g2Editor.Succeeded);

        long beforeGen = ws.ContextGeneration;
        var notified = new List<ProjectContextPaneNotification>();
        long gen = engine.ApplyWorkspaceProjectContext(ws, "ProjectAlpha", @"C:\Temp\ProjectAlpha", projectsPaneId, note => notified.Add(note));

        Assert.Equal(beforeGen + 1, gen);
        Assert.Equal("ProjectAlpha", ws.ProjectId);
        Assert.Equal(@"C:\Temp\ProjectAlpha", ws.ProjectRootPath);
        Assert.Equal(3, notified.Count);
        Assert.Contains(notified, n => n.PaneId == g1Files.AffectedPaneId && n.PaneType == WorkspacePaneType.Files);
        Assert.Contains(notified, n => n.PaneId == g1Verify.AffectedPaneId && n.PaneType == WorkspacePaneType.Verification);
        Assert.Contains(notified, n => n.PaneId == split.AffectedPaneId && n.PaneType == WorkspacePaneType.VisualPreview);

        // Terminal and Editor panes are untouched
        (_, WorkspacePaneDescriptor? termDesc) = engine.FindPaneById(ws, g2Term.AffectedPaneId!);
        (_, WorkspacePaneDescriptor? edDesc) = engine.FindPaneById(ws, g2Editor.AffectedPaneId!);
        Assert.Equal(@"C:\Temp\Init", termDesc!.WorkingDirectory);
        Assert.Equal(@"C:\Temp\Init", edDesc!.WorkingDirectory);

        // VisualPreview metadata cleared and context generation updated
        (_, WorkspacePaneDescriptor? prevDesc) = engine.FindPaneById(ws, split.AffectedPaneId!);
        Assert.Equal("ProjectAlpha", prevDesc!.ProjectId);
        Assert.Null(prevDesc.TargetFilePath);
        Assert.Equal(gen, prevDesc.PreviewContextGeneration);
    }

    [Fact]
    public void ApplyWorkspaceProjectContext_MixedFollowWorkspaceAndIndependentPanes_RespectsIndependentMode()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("WS-Mix", WorkspacePaneType.Projects, workingDirectory: @"C:\Temp\Init");
        string g1 = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First().GroupId;
        WorkspaceOperationResult followFiles = engine.AddInternalTab(ws, g1, WorkspacePaneType.Files, workingDirectory: @"C:\Temp\Init");
        WorkspaceOperationResult indepFiles = engine.AddInternalTab(ws, g1, WorkspacePaneType.Files, workingDirectory: @"C:\Temp\Pinned");
        engine.UpdatePaneMetadata(ws, indepFiles.AffectedPaneId!, contextSyncMode: PaneContextSyncMode.Independent, projectId: "PinnedProject");

        var notified = new List<string>();
        engine.ApplyWorkspaceProjectContext(ws, "ProjectAlpha", @"C:\Temp\ProjectAlpha", onPaneNotified: n => notified.Add(n.PaneId));

        Assert.Single(notified);
        Assert.Equal(followFiles.AffectedPaneId, notified[0]);
        (_, WorkspacePaneDescriptor? pinned) = engine.FindPaneById(ws, indepFiles.AffectedPaneId!);
        Assert.Equal("PinnedProject", pinned!.ProjectId);
        Assert.Equal(@"C:\Temp\Pinned", pinned.WorkingDirectory);
    }

    [Fact]
    public void ApplyWorkspaceProjectContext_RapidRepeatedSwitchingAndMissingRoot_MonotonicallyAdvancesGeneration()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("WS-Rapid", WorkspacePaneType.Files, workingDirectory: @"C:\Temp\A");
        string g1 = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First().GroupId;
        engine.AddInternalTab(ws, g1, WorkspacePaneType.Verification, workingDirectory: @"C:\Temp\A");
        engine.AddInternalTab(ws, g1, WorkspacePaneType.VisualPreview, workingDirectory: @"C:\Temp\A");

        long gA = engine.ApplyWorkspaceProjectContext(ws, "Alpha", @"C:\Temp\Alpha");
        long gB = engine.ApplyWorkspaceProjectContext(ws, "Beta", @"C:\NonExistent\DeletedRoot_12345");
        long gC = engine.ApplyWorkspaceProjectContext(ws, null, null);

        Assert.True(gA < gB && gB < gC);
        Assert.Null(ws.ProjectId);
        Assert.Null(ws.ProjectRootPath);
    }

    [Fact]
    public void ApplyWorkspaceProjectContext_ReentrantContextChangeOrPaneClosureDuringCallback_StopsStalePropagation()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState ws = engine.CreateWorkspaceTab("WS-Reentry", WorkspacePaneType.Files, workingDirectory: @"C:\Temp\Init");
        string g1 = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).First().GroupId;
        WorkspaceOperationResult verify = engine.AddInternalTab(ws, g1, WorkspacePaneType.Verification, workingDirectory: @"C:\Temp\Init");
        WorkspaceOperationResult preview = engine.AddInternalTab(ws, g1, WorkspacePaneType.VisualPreview, workingDirectory: @"C:\Temp\Init");

        var delivered = new List<(string PaneId, string? ProjectId)>();
        bool triggeredReentry = false;

        engine.ApplyWorkspaceProjectContext(ws, "ProjectAlpha", @"C:\Temp\Alpha", onPaneNotified: note =>
        {
            delivered.Add((note.PaneId, note.ProjectId));
            if (!triggeredReentry)
            {
                triggeredReentry = true;
                // Simulate closing a pane and triggering a newer project selection synchronously during UI callback
                engine.ClosePane(ws, preview.AffectedPaneId!);
                engine.ApplyWorkspaceProjectContext(ws, "ProjectBeta", @"C:\Temp\Beta", onPaneNotified: inner => delivered.Add((inner.PaneId, inner.ProjectId)));
            }
        });

        // Stale Alpha notifications must stop after reentrant Beta update; final workspace state is Beta
        Assert.Equal("ProjectBeta", ws.ProjectId);
        Assert.Equal(@"C:\Temp\Beta", ws.ProjectRootPath);
        Assert.DoesNotContain(delivered, d => d.PaneId == verify.AffectedPaneId && d.ProjectId == "ProjectAlpha");
        Assert.Contains(delivered, d => d.PaneId == verify.AffectedPaneId && d.ProjectId == "ProjectBeta");
        Assert.DoesNotContain(delivered, d => d.PaneId == preview.AffectedPaneId);
    }
}
