using WorkCtlNext.Observability;

namespace WorkCtlNext.Workspaces;

public sealed record WorkspaceOperationResult(
    bool Succeeded,
    string? AffectedPaneId,
    string? AffectedGroupId,
    string? Message = null);

public sealed record ProjectContextPaneNotification(
    string PaneId,
    WorkspacePaneType PaneType,
    string? ProjectId,
    string? ProjectRootPath,
    long Generation);

public enum TabDropZone
{
    TabStripInsert = 0,
    Center = 1,
    Left = 2,
    Right = 3,
    Top = 4,
    Bottom = 5
}

/// <summary>
/// Safe, minimal in-process drag payload for moving live workspace tabs.
/// Contains ONLY structural identity fields (never tokens, secrets, or command text).
/// </summary>
public sealed record TabDragPayload(
    string WorkspaceId,
    string SourceGroupId,
    string PaneId,
    string Title,
    WorkspacePaneType PaneType);

public enum BulkCloseScope
{
    Others = 0,
    ToLeft = 1,
    ToRight = 2
}

/// <summary>
/// Safe, minimal in-process drag payload for reordering top-level workspace tabs.
/// Contains ONLY structural identity fields (never tokens, secrets, or command text).
/// </summary>
public sealed record WorkspaceTabDragPayload(
    string WorkspaceId,
    string Title);

/// <summary>
/// Composable, bounded dynamic workspace layout engine supporting top-level workspace tabs,
/// horizontal/vertical splits (max depth 4, max 12 panes), single-level internal tab groups
/// (max 8 tabs), focus navigation, maximize/restore, adaptive Wide/Compact layout without
/// destroying live sessions, optional 4-role coding preset, and safe layout persistence recovery.
/// </summary>
public sealed class DynamicWorkspaceEngine
{
    private readonly List<WorkspaceTabState> _workspaces = [];
    private readonly WorkCtlTelemetryLogger? _telemetry;

    public IReadOnlyList<WorkspaceTabState> Workspaces => _workspaces;
    public string? ActiveWorkspaceId { get; private set; }

    public DynamicWorkspaceEngine(WorkCtlTelemetryLogger? telemetry = null)
    {
        _telemetry = telemetry;
    }

    public WorkspaceTabState? ActiveWorkspace =>
        _workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, ActiveWorkspaceId, StringComparison.OrdinalIgnoreCase))
        ?? _workspaces.FirstOrDefault();

    public bool SelectWorkspace(string workspaceId)
    {
        WorkspaceTabState? ws = _workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null)
            return false;
        ActiveWorkspaceId = ws.WorkspaceId;
        return true;
    }

    public static string? SanitizeCustomTitle(string? raw, int maxLength = WorkspaceLayoutLimits.MaxCustomTitleLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        Span<char> buffer = stackalloc char[Math.Min(raw.Length, Math.Max(1, maxLength))];
        int written = 0;
        foreach (char c in raw.Trim())
        {
            if (char.IsControl(c))
                continue;
            if (written >= buffer.Length)
                break;
            buffer[written++] = c;
        }

        string cleaned = new string(buffer[..written]).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    public bool RenameWorkspace(string workspaceId, string newName)
    {
        string? cleaned = SanitizeCustomTitle(newName);
        if (cleaned is null)
            return false;
        WorkspaceTabState? ws = _workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null)
            return false;
        ws.CustomName = cleaned;
        ws.Name = cleaned;
        return true;
    }

    public bool SetWorkspacePinned(string workspaceId, bool pinned)
    {
        WorkspaceTabState? ws = _workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null)
            return false;
        ws.IsPinned = pinned;
        return true;
    }

    public bool RenamePane(WorkspaceTabState ws, string paneId, string newTitle)
    {
        ArgumentNullException.ThrowIfNull(ws);
        string? cleaned = SanitizeCustomTitle(newTitle);
        if (cleaned is null)
            return false;

        foreach (PaneTabGroup grp in EnumerateGroups(ws.Root))
        {
            int idx = grp.Tabs.FindIndex(t => string.Equals(t.PaneId, paneId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                grp.Tabs[idx] = grp.Tabs[idx] with { CustomTitle = cleaned };
                return true;
            }
        }
        return false;
    }

    public bool SetPanePinned(WorkspaceTabState ws, string paneId, bool pinned)
    {
        ArgumentNullException.ThrowIfNull(ws);
        foreach (PaneTabGroup grp in EnumerateGroups(ws.Root))
        {
            int idx = grp.Tabs.FindIndex(t => string.Equals(t.PaneId, paneId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                grp.Tabs[idx] = grp.Tabs[idx] with { IsPinned = pinned };
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Computes an immutable snapshot of workspace tabs eligible for bulk close,
    /// protecting the target workspace and all pinned workspaces.
    /// </summary>
    public IReadOnlyList<WorkspaceTabState> GetWorkspaceBulkCloseTargets(string targetWorkspaceId, BulkCloseScope scope)
    {
        int targetIdx = _workspaces.FindIndex(w => string.Equals(w.WorkspaceId, targetWorkspaceId, StringComparison.OrdinalIgnoreCase));
        if (targetIdx < 0)
            return [];

        var targets = new List<WorkspaceTabState>();
        for (int i = 0; i < _workspaces.Count; i++)
        {
            if (i == targetIdx)
                continue;
            bool include = scope switch
            {
                BulkCloseScope.Others => true,
                BulkCloseScope.ToLeft => i < targetIdx,
                BulkCloseScope.ToRight => i > targetIdx,
                _ => false
            };
            if (include && !_workspaces[i].IsPinned)
                targets.Add(_workspaces[i]);
        }
        return targets;
    }

    /// <summary>
    /// Computes an immutable snapshot of pane tabs eligible for bulk close inside a tab group,
    /// protecting the target tab and all pinned tabs.
    /// </summary>
    public static IReadOnlyList<WorkspacePaneDescriptor> GetTabBulkCloseTargets(
        WorkspaceTabState ws,
        string groupId,
        string targetPaneId,
        BulkCloseScope scope)
    {
        ArgumentNullException.ThrowIfNull(ws);
        PaneTabGroup? grp = EnumerateGroups(ws.Root)
            .FirstOrDefault(g => string.Equals(g.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        if (grp is null)
            return [];

        int targetIdx = grp.Tabs.FindIndex(t => string.Equals(t.PaneId, targetPaneId, StringComparison.OrdinalIgnoreCase));
        if (targetIdx < 0)
            return [];

        var targets = new List<WorkspacePaneDescriptor>();
        for (int i = 0; i < grp.Tabs.Count; i++)
        {
            if (i == targetIdx)
                continue;
            bool include = scope switch
            {
                BulkCloseScope.Others => true,
                BulkCloseScope.ToLeft => i < targetIdx,
                BulkCloseScope.ToRight => i > targetIdx,
                _ => false
            };
            if (include && !grp.Tabs[i].IsPinned)
                targets.Add(grp.Tabs[i]);
        }
        return targets;
    }

    /// <summary>
    /// Reorders a top-level workspace tab without modifying ActiveWorkspaceId, pane groups,
    /// selected internal tabs, session IDs, running processes, or dirty buffers.
    /// targetIndex is the visual insertion slot in [0, Workspaces.Count].
    /// </summary>
    public bool MoveWorkspace(string workspaceId, int targetIndex)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return false;

        int oldIndex = _workspaces.FindIndex(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (oldIndex < 0)
            return false;

        int clampedSlot = Math.Clamp(targetIndex, 0, _workspaces.Count);
        int insertIndex = oldIndex < clampedSlot ? clampedSlot - 1 : clampedSlot;
        insertIndex = Math.Clamp(insertIndex, 0, _workspaces.Count - 1);
        if (insertIndex == oldIndex)
            return false;

        WorkspaceTabState ws = _workspaces[oldIndex];
        _workspaces.RemoveAt(oldIndex);
        _workspaces.Insert(insertIndex, ws);
        return true;
    }

    public WorkspaceTabState CreatePresetWorkspace(
        WorkspacePresetKind preset,
        string? projectId = null,
        string? workingDirectory = null,
        string? name = null)
    {
        PaneTabGroup MakeGroup(params (WorkspacePaneType Type, string Title)[] items)
        {
            var g = new PaneTabGroup();
            foreach ((WorkspacePaneType type, string title) in items)
            {
                g.Tabs.Add(new WorkspacePaneDescriptor(
                    PaneId: NewPaneId(),
                    PaneType: type,
                    Title: title,
                    ProjectId: projectId,
                    WorkingDirectory: workingDirectory,
                    SessionId: null,
                    IsSessionSpawned: false,
                    CreatedUtc: DateTimeOffset.UtcNow));
            }
            g.ActivePaneId = g.Tabs[0].PaneId;
            return g;
        }

        if (preset == WorkspacePresetKind.DefaultTerminal)
        {
            return CreateWorkspaceTab(
                name: string.IsNullOrWhiteSpace(name) ? "Terminal" : name.Trim(),
                initialPaneType: WorkspacePaneType.Terminal,
                projectId: projectId,
                workingDirectory: workingDirectory);
        }

        if (preset == WorkspacePresetKind.Coding)
            return CreateCodingWorkspacePreset(projectId, workingDirectory, name);

        if (preset == WorkspacePresetKind.FullStack)
            return CreateFullStackWorkspacePreset(projectId, workingDirectory, name);

        WorkspaceLayoutNode root;
        string activeGroupId;
        string defaultTitle;

        switch (preset)
        {
            case WorkspacePresetKind.DualTerminal:
            {
                PaneTabGroup left = MakeGroup((WorkspacePaneType.Terminal, "Terminal 1"));
                PaneTabGroup right = MakeGroup((WorkspacePaneType.Terminal, "Terminal 2"));
                root = WorkspaceLayoutNode.CreateSplit(
                    SplitOrientation.Vertical,
                    WorkspaceLayoutNode.CreateLeaf(left),
                    WorkspaceLayoutNode.CreateLeaf(right),
                    ratio: 0.5);
                activeGroupId = left.GroupId;
                defaultTitle = "Dual Terminal";
                break;
            }
            case WorkspacePresetKind.Development:
            {
                PaneTabGroup left = MakeGroup((WorkspacePaneType.Files, "Files"));
                PaneTabGroup right = MakeGroup((WorkspacePaneType.Terminal, "Terminal"));
                root = WorkspaceLayoutNode.CreateSplit(
                    SplitOrientation.Vertical,
                    WorkspaceLayoutNode.CreateLeaf(left),
                    WorkspaceLayoutNode.CreateLeaf(right),
                    ratio: 0.34);
                activeGroupId = right.GroupId;
                defaultTitle = string.IsNullOrWhiteSpace(projectId) ? "Development" : projectId;
                break;
            }
            case WorkspacePresetKind.ProjectWorkspace:
            {
                PaneTabGroup left = MakeGroup((WorkspacePaneType.Projects, "Projects"), (WorkspacePaneType.Files, "Files"));
                PaneTabGroup right = MakeGroup((WorkspacePaneType.Terminal, "Terminal"));
                root = WorkspaceLayoutNode.CreateSplit(
                    SplitOrientation.Vertical,
                    WorkspaceLayoutNode.CreateLeaf(left),
                    WorkspaceLayoutNode.CreateLeaf(right),
                    ratio: 0.36);
                activeGroupId = right.GroupId;
                defaultTitle = string.IsNullOrWhiteSpace(projectId) ? "Project Workspace" : projectId;
                break;
            }
            default:
                return CreateWorkspaceTab(name ?? "Terminal", WorkspacePaneType.Terminal, projectId, workingDirectory);
        }

        var ws = new WorkspaceTabState
        {
            Name = string.IsNullOrWhiteSpace(name) ? defaultTitle : name.Trim(),
            ProjectId = projectId,
            PresetName = preset.ToString(),
            Root = root,
            ActiveGroupId = activeGroupId
        };

        _workspaces.Add(ws);
        ActiveWorkspaceId = ws.WorkspaceId;
        Emit("workspace.preset_created", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = ws.WorkspaceId,
            ["preset"] = preset.ToString(),
            ["pane_count"] = CountPanes(ws.Root).ToString()
        });
        return ws;
    }

    /// <summary>
    /// Duplicates workspace layout structure ONLY with fresh Node/Group/Pane identities.
    /// Never duplicates live sessions, process handles, terminal history, or commands to replay.
    /// </summary>
    public WorkspaceTabState? DuplicateWorkspaceLayout(string workspaceId, string? newName = null)
    {
        WorkspaceTabState? source = _workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (source is null)
            return null;

        var groupIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        WorkspaceLayoutNode clonedRoot = CloneNodeWithFreshIds(source.Root, groupIdMap);
        string activeGroup = groupIdMap.TryGetValue(source.ActiveGroupId, out string? mappedGroup)
            ? mappedGroup
            : EnumerateGroups(clonedRoot).First().GroupId;

        var copy = new WorkspaceTabState
        {
            Name = string.IsNullOrWhiteSpace(newName) ? $"{source.Name} (Copy)" : newName.Trim(),
            ProjectId = source.ProjectId,
            PresetName = source.PresetName,
            Root = clonedRoot,
            ActiveGroupId = activeGroup,
            MaximizedPaneId = null,
            AdaptiveMode = source.AdaptiveMode
        };

        _workspaces.Add(copy);
        ActiveWorkspaceId = copy.WorkspaceId;
        Emit("workspace.duplicated", "ok", new Dictionary<string, string>
        {
            ["source_workspace_id"] = source.WorkspaceId,
            ["workspace_id"] = copy.WorkspaceId,
            ["pane_count"] = CountPanes(copy.Root).ToString()
        });
        return copy;
    }

    public WorkspaceOperationResult SwitchInternalTabRelative(WorkspaceTabState ws, string groupId, int delta)
    {
        PaneTabGroup? group = EnumerateGroups(ws.Root).FirstOrDefault(g => string.Equals(g.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        if (group is null || group.Tabs.Count == 0)
            return new WorkspaceOperationResult(false, null, null, "Target tab group not found.");

        int idx = group.Tabs.FindIndex(t => string.Equals(t.PaneId, group.ActivePaneId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) idx = 0;
        int nextIdx = ((idx + delta) % group.Tabs.Count + group.Tabs.Count) % group.Tabs.Count;
        string targetPaneId = group.Tabs[nextIdx].PaneId;
        group.ActivePaneId = targetPaneId;
        ws.ActiveGroupId = group.GroupId;
        return new WorkspaceOperationResult(true, targetPaneId, group.GroupId);
    }

    public void EqualizeSplits(WorkspaceTabState ws)
    {
        static void Reset(WorkspaceLayoutNode? node)
        {
            if (node is null || !node.IsSplit) return;
            node.Ratio = 0.5;
            Reset(node.First);
            Reset(node.Second);
        }
        Reset(ws.Root);
    }

    public (PaneTabGroup? Group, WorkspacePaneDescriptor? Pane) FindPaneById(WorkspaceTabState ws, string paneId)
    {
        foreach (PaneTabGroup group in EnumerateGroups(ws.Root))
        {
            WorkspacePaneDescriptor? pane = group.Tabs.FirstOrDefault(t => string.Equals(t.PaneId, paneId, StringComparison.OrdinalIgnoreCase));
            if (pane is not null)
                return (group, pane);
        }
        return (null, null);
    }

    public long SetWorkspaceProjectContext(WorkspaceTabState ws, string? projectId, string? projectRootPath)
    {
        bool changed = !string.Equals(ws.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(ws.ProjectRootPath, projectRootPath, StringComparison.OrdinalIgnoreCase);
        ws.ProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        ws.ProjectRootPath = string.IsNullOrWhiteSpace(projectRootPath) ? null : projectRootPath.Trim();
        if (changed)
            ws.ContextGeneration++;
        return ws.ContextGeneration;
    }

    /// <summary>
    /// Atomically updates workspace project context and propagates metadata to FollowWorkspace panes
    /// using a two-phase snapshot so group.Tabs is never mutated during enumeration and reentrant
    /// context changes or pane closures cannot apply stale updates.
    /// </summary>
    public long ApplyWorkspaceProjectContext(
        WorkspaceTabState targetWs,
        string? projectId,
        string? projectRootPath,
        string? sourcePaneId = null,
        Action<ProjectContextPaneNotification>? onPaneNotified = null)
    {
        ArgumentNullException.ThrowIfNull(targetWs);

        long generation = SetWorkspaceProjectContext(targetWs, projectId, projectRootPath);
        if (!string.IsNullOrWhiteSpace(sourcePaneId))
            UpdatePaneMetadata(targetWs, sourcePaneId, projectId: projectId, workingDirectory: projectRootPath);

        // Phase 1: Collect stable snapshot of eligible FollowWorkspace pane IDs before mutating any group.Tabs list.
        var targets = new List<(string PaneId, WorkspacePaneType PaneType)>();
        foreach (PaneTabGroup grp in EnumerateGroups(targetWs.Root))
        {
            foreach (WorkspacePaneDescriptor p in grp.Tabs)
            {
                if (p.ContextSyncMode != PaneContextSyncMode.FollowWorkspace)
                    continue;
                if (p.PaneType is WorkspacePaneType.Verification or WorkspacePaneType.Files or WorkspacePaneType.VisualPreview)
                    targets.Add((p.PaneId, p.PaneType));
            }
        }

        // Apply metadata updates without holding any active enumerator over group.Tabs.
        var notifications = new List<ProjectContextPaneNotification>(targets.Count);
        foreach ((string paneId, WorkspacePaneType paneType) in targets)
        {
            if (targetWs.ContextGeneration != generation)
                break;

            (_, WorkspacePaneDescriptor? current) = FindPaneById(targetWs, paneId);
            if (current is null || current.ContextSyncMode != PaneContextSyncMode.FollowWorkspace || current.PaneType != paneType)
                continue;

            if (paneType == WorkspacePaneType.VisualPreview)
            {
                UpdatePaneMetadata(
                    targetWs,
                    paneId,
                    projectId: projectId,
                    workingDirectory: projectRootPath,
                    clearProjectId: string.IsNullOrWhiteSpace(projectId),
                    clearTargetFilePath: true,
                    clearPreviewRunId: true,
                    clearPreviewProjectRoot: true,
                    clearPreviewL4RunId: true,
                    previewContextGeneration: generation);
            }
            else
            {
                UpdatePaneMetadata(targetWs, paneId, projectId: projectId, workingDirectory: projectRootPath);
            }

            notifications.Add(new ProjectContextPaneNotification(paneId, paneType, projectId, projectRootPath, generation));
        }

        // Phase 2: Invoke UI/control callbacks with generation and liveness re-validation to guard against reentrancy.
        if (onPaneNotified is not null)
        {
            foreach (ProjectContextPaneNotification note in notifications)
            {
                if (targetWs.ContextGeneration != generation)
                    break;

                (_, WorkspacePaneDescriptor? live) = FindPaneById(targetWs, note.PaneId);
                if (live is null || live.ContextSyncMode != PaneContextSyncMode.FollowWorkspace || live.PaneType != note.PaneType)
                    continue;

                onPaneNotified(note);
            }
        }

        return generation;
    }

    public bool UpdatePaneMetadata(
        WorkspaceTabState ws,
        string paneId,
        string? title = null,
        string? projectId = null,
        string? workingDirectory = null,
        bool clearProjectId = false,
        string? shellProfileId = null,
        string? shellExecutable = null,
        string? targetFilePath = null,
        bool clearTargetFilePath = false,
        PaneContextSyncMode? contextSyncMode = null,
        string? previewRunId = null,
        bool clearPreviewRunId = false,
        string? previewProjectRoot = null,
        bool clearPreviewProjectRoot = false,
        string? previewL4RunId = null,
        bool clearPreviewL4RunId = false,
        long? previewContextGeneration = null)
    {
        foreach (PaneTabGroup group in EnumerateGroups(ws.Root))
        {
            int idx = group.Tabs.FindIndex(t => string.Equals(t.PaneId, paneId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) continue;
            WorkspacePaneDescriptor cur = group.Tabs[idx];
            group.Tabs[idx] = cur with
            {
                Title = string.IsNullOrWhiteSpace(title) ? cur.Title : title.Trim(),
                ProjectId = clearProjectId ? null : (projectId ?? cur.ProjectId),
                WorkingDirectory = workingDirectory ?? cur.WorkingDirectory,
                ShellProfileId = shellProfileId ?? cur.ShellProfileId,
                ShellExecutable = shellExecutable ?? cur.ShellExecutable,
                TargetFilePath = clearTargetFilePath ? null : (targetFilePath ?? cur.TargetFilePath),
                ContextSyncMode = contextSyncMode ?? cur.ContextSyncMode,
                PreviewRunId = clearPreviewRunId ? null : (previewRunId ?? cur.PreviewRunId),
                PreviewProjectRoot = clearPreviewProjectRoot ? null : (previewProjectRoot ?? cur.PreviewProjectRoot),
                PreviewL4RunId = clearPreviewL4RunId ? null : (previewL4RunId ?? cur.PreviewL4RunId),
                PreviewContextGeneration = previewContextGeneration ?? cur.PreviewContextGeneration
            };
            return true;
        }
        return false;
    }

    public const double KeyboardResizeStep = 0.05;

    public WorkspaceOperationResult ResizeActiveSplit(
        WorkspaceTabState ws,
        string direction,
        double containerAxisPx = 0,
        double stepDelta = KeyboardResizeStep)
    {
        if (string.IsNullOrWhiteSpace(ws.ActiveGroupId) || !ws.Root.IsSplit)
            return new WorkspaceOperationResult(false, null, ws.ActiveGroupId, "No active split to resize.");

        List<(WorkspaceLayoutNode Node, bool CameFromFirst)> path = [];
        if (!TryBuildPathToGroup(ws.Root, ws.ActiveGroupId, path))
            return new WorkspaceOperationResult(false, null, ws.ActiveGroupId, "Active pane group not found.");

        bool isHorizontalMove = direction.Equals("left", StringComparison.OrdinalIgnoreCase)
            || direction.Equals("right", StringComparison.OrdinalIgnoreCase);
        SplitOrientation targetOrientation = isHorizontalMove
            ? SplitOrientation.Vertical   // side-by-side (vertical divider)
            : SplitOrientation.Horizontal; // stacked (horizontal divider)

        WorkspaceLayoutNode? targetSplit = null;
        for (int i = path.Count - 1; i >= 0; i--)
        {
            if (path[i].Node.Orientation == targetOrientation)
            {
                targetSplit = path[i].Node;
                break;
            }
        }
        if (targetSplit is null)
            return new WorkspaceOperationResult(false, null, ws.ActiveGroupId, $"No enclosing {targetOrientation.ToString().ToLowerInvariant()} split to resize.");

        double signedDelta = (direction.Equals("left", StringComparison.OrdinalIgnoreCase) || direction.Equals("up", StringComparison.OrdinalIgnoreCase))
            ? -Math.Abs(stepDelta)
            : Math.Abs(stepDelta);

        double minPx = targetOrientation == SplitOrientation.Vertical
            ? WorkspaceLayoutLimits.MinPaneWidthPx
            : WorkspaceLayoutLimits.MinPaneHeightPx;
        double minRatio = containerAxisPx > 0
            ? Math.Clamp(minPx / containerAxisPx, WorkspaceLayoutLimits.MinSplitRatio, 0.45)
            : WorkspaceLayoutLimits.MinSplitRatio;
        double maxRatio = 1.0 - minRatio;

        double clamped = Math.Clamp(targetSplit.Ratio + signedDelta, minRatio, maxRatio);
        if (Math.Abs(clamped - targetSplit.Ratio) < 0.001)
            return new WorkspaceOperationResult(false, null, ws.ActiveGroupId, "Split is already at its minimum or maximum size.");

        targetSplit.Ratio = clamped;
        return new WorkspaceOperationResult(true, null, ws.ActiveGroupId,
            $"Resized split to {(int)Math.Round(clamped * 100)}% / {(int)Math.Round((1.0 - clamped) * 100)}%.");
    }

    public static void EqualizeSplitNode(WorkspaceLayoutNode splitNode)
    {
        if (splitNode.IsSplit)
            splitNode.Ratio = 0.5;
    }

    public WorkspaceOperationResult FocusDirection(WorkspaceTabState ws, string direction)
    {
        List<PaneTabGroup> groups = EnumerateGroups(ws.Root).ToList();
        if (groups.Count <= 1)
            return FocusRelativeGroup(ws, 0);

        bool moveForward = direction.Equals("right", StringComparison.OrdinalIgnoreCase)
            || direction.Equals("down", StringComparison.OrdinalIgnoreCase);
        SplitOrientation desiredOrientation = (direction.Equals("left", StringComparison.OrdinalIgnoreCase) || direction.Equals("right", StringComparison.OrdinalIgnoreCase))
            ? SplitOrientation.Vertical
            : SplitOrientation.Horizontal;

        List<(WorkspaceLayoutNode Node, bool CameFromFirst)> path = [];
        if (TryBuildPathToGroup(ws.Root, ws.ActiveGroupId, path))
        {
            for (int i = path.Count - 1; i >= 0; i--)
            {
                (WorkspaceLayoutNode splitNode, bool cameFromFirst) = path[i];
                if (splitNode.Orientation != desiredOrientation) continue;
                if (moveForward && cameFromFirst && splitNode.Second is not null)
                {
                    PaneTabGroup? target = EnumerateGroups(splitNode.Second).FirstOrDefault();
                    if (target is not null)
                    {
                        ws.ActiveGroupId = target.GroupId;
                        return new WorkspaceOperationResult(true, target.ActivePane?.PaneId, target.GroupId);
                    }
                }
                else if (!moveForward && !cameFromFirst && splitNode.First is not null)
                {
                    PaneTabGroup? target = EnumerateGroups(splitNode.First).LastOrDefault();
                    if (target is not null)
                    {
                        ws.ActiveGroupId = target.GroupId;
                        return new WorkspaceOperationResult(true, target.ActivePane?.PaneId, target.GroupId);
                    }
                }
            }
        }

        return FocusRelativeGroup(ws, moveForward ? 1 : -1);
    }

    private static bool TryBuildPathToGroup(WorkspaceLayoutNode? node, string groupId, List<(WorkspaceLayoutNode Node, bool CameFromFirst)> path)
    {
        if (node is null) return false;
        if (!node.IsSplit)
            return string.Equals(node.TabGroup?.GroupId, groupId, StringComparison.OrdinalIgnoreCase);

        path.Add((node, true));
        if (TryBuildPathToGroup(node.First, groupId, path))
            return true;
        path.RemoveAt(path.Count - 1);

        path.Add((node, false));
        if (TryBuildPathToGroup(node.Second, groupId, path))
            return true;
        path.RemoveAt(path.Count - 1);
        return false;
    }

    private static WorkspaceLayoutNode CloneNodeWithFreshIds(WorkspaceLayoutNode source, Dictionary<string, string> groupIdMap)
    {
        if (source.IsSplit)
        {
            return new WorkspaceLayoutNode
            {
                IsSplit = true,
                Orientation = source.Orientation,
                Ratio = source.Ratio,
                First = source.First is not null ? CloneNodeWithFreshIds(source.First, groupIdMap) : null,
                Second = source.Second is not null ? CloneNodeWithFreshIds(source.Second, groupIdMap) : null
            };
        }

        PaneTabGroup? group = null;
        if (source.TabGroup is not null)
        {
            var newGroup = new PaneTabGroup();
            groupIdMap[source.TabGroup.GroupId] = newGroup.GroupId;
            string? mappedActivePaneId = null;
            foreach (WorkspacePaneDescriptor tab in source.TabGroup.Tabs)
            {
                string freshPaneId = NewPaneId();
                if (string.Equals(tab.PaneId, source.TabGroup.ActivePaneId, StringComparison.OrdinalIgnoreCase))
                    mappedActivePaneId = freshPaneId;

                newGroup.Tabs.Add(tab with
                {
                    PaneId = freshPaneId,
                    SessionId = null,
                    IsSessionSpawned = false,
                    CreatedUtc = DateTimeOffset.UtcNow
                });
            }
            newGroup.ActivePaneId = mappedActivePaneId ?? newGroup.Tabs.FirstOrDefault()?.PaneId;
            group = newGroup;
        }

        return new WorkspaceLayoutNode
        {
            IsSplit = false,
            TabGroup = group
        };
    }

    public WorkspaceTabState CreateWorkspaceTab(
        string name = "Terminal",
        WorkspacePaneType initialPaneType = WorkspacePaneType.Terminal,
        string? projectId = null,
        string? workingDirectory = null,
        string? sessionId = null)
    {
        var pane = new WorkspacePaneDescriptor(
            PaneId: NewPaneId(),
            PaneType: initialPaneType,
            Title: initialPaneType == WorkspacePaneType.Terminal ? "Terminal" : initialPaneType.ToString(),
            ProjectId: projectId,
            WorkingDirectory: workingDirectory,
            SessionId: initialPaneType == WorkspacePaneType.Terminal ? (sessionId ?? NewSessionId()) : null,
            IsSessionSpawned: initialPaneType == WorkspacePaneType.Terminal,
            CreatedUtc: DateTimeOffset.UtcNow);

        var group = new PaneTabGroup { ActivePaneId = pane.PaneId };
        group.Tabs.Add(pane);

        var ws = new WorkspaceTabState
        {
            Name = string.IsNullOrWhiteSpace(name) ? "Terminal" : name.Trim(),
            ProjectId = projectId,
            PresetName = "SinglePane",
            Root = WorkspaceLayoutNode.CreateLeaf(group),
            ActiveGroupId = group.GroupId
        };

        _workspaces.Add(ws);
        ActiveWorkspaceId = ws.WorkspaceId;
        Emit("workspace.created", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = ws.WorkspaceId,
            ["preset"] = ws.PresetName ?? "SinglePane",
            ["pane_type"] = initialPaneType.ToString()
        });
        return ws;
    }

    /// <summary>
    /// Creates the default Focused Coding Workspace preset:
    /// LEFT (~22%): Files + Projects | RIGHT (~78%): TOP (~68%) Editor (Neovim, largest area) + BOTTOM (~32%) Terminal / Verification / Preview.
    /// Assistant remains optional (drawer or user-added pane). No unnecessary background processes are spawned.
    /// </summary>
    public WorkspaceTabState CreateCodingWorkspacePreset(string? projectId = null, string? workingDirectory = null, string? name = null)
    {
        PaneTabGroup MakeGroup(params (WorkspacePaneType Type, string Title)[] items)
        {
            var g = new PaneTabGroup();
            foreach ((WorkspacePaneType type, string title) in items)
            {
                g.Tabs.Add(new WorkspacePaneDescriptor(
                    PaneId: NewPaneId(),
                    PaneType: type,
                    Title: title,
                    ProjectId: projectId,
                    WorkingDirectory: workingDirectory,
                    SessionId: null, // Lazy: no shell spawned until user explicitly activates terminal
                    IsSessionSpawned: false,
                    CreatedUtc: DateTimeOffset.UtcNow));
            }
            g.ActivePaneId = g.Tabs[0].PaneId;
            return g;
        }

        PaneTabGroup leftNav = MakeGroup((WorkspacePaneType.Files, "Files"), (WorkspacePaneType.Projects, "Projects"));
        PaneTabGroup mainEditor = MakeGroup((WorkspacePaneType.Editor, "Editor"));
        PaneTabGroup bottomTools = MakeGroup(
            (WorkspacePaneType.Terminal, "Terminal"),
            (WorkspacePaneType.Verification, "Verification"),
            (WorkspacePaneType.VisualPreview, "Preview"));

        WorkspaceLayoutNode rightStack = WorkspaceLayoutNode.CreateSplit(
            SplitOrientation.Horizontal,
            WorkspaceLayoutNode.CreateLeaf(mainEditor),
            WorkspaceLayoutNode.CreateLeaf(bottomTools),
            ratio: 0.68);

        WorkspaceLayoutNode root = WorkspaceLayoutNode.CreateSplit(
            SplitOrientation.Vertical,
            WorkspaceLayoutNode.CreateLeaf(leftNav),
            rightStack,
            ratio: 0.22);

        var ws = new WorkspaceTabState
        {
            Name = string.IsNullOrWhiteSpace(name) ? (projectId ?? "Coding Workspace") : name.Trim(),
            ProjectId = projectId,
            PresetName = "CodingWorkspace",
            Root = root,
            ActiveGroupId = mainEditor.GroupId
        };

        _workspaces.Add(ws);
        ActiveWorkspaceId = ws.WorkspaceId;
        Emit("workspace.preset_created", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = ws.WorkspaceId,
            ["preset"] = "CodingWorkspace",
            ["pane_count"] = CountPanes(ws.Root).ToString()
        });
        return ws;
    }

    /// <summary>
    /// Creates the optional 4-pane Quad Workspace preset:
    /// TOP-LEFT: Editor | TOP-RIGHT: Terminal + Assistant | BOTTOM-LEFT: Files + Projects | BOTTOM-RIGHT: Verification + Preview.
    /// Does NOT automatically spawn extra shells, AI models, or build commands (all non-primary panes are lazy).
    /// </summary>
    public WorkspaceTabState CreateQuadWorkspacePreset(string? projectId = null, string? workingDirectory = null, string? name = null)
    {
        PaneTabGroup MakeGroup(params (WorkspacePaneType Type, string Title)[] items)
        {
            var g = new PaneTabGroup();
            foreach ((WorkspacePaneType type, string title) in items)
            {
                g.Tabs.Add(new WorkspacePaneDescriptor(
                    PaneId: NewPaneId(),
                    PaneType: type,
                    Title: title,
                    ProjectId: projectId,
                    WorkingDirectory: workingDirectory,
                    SessionId: null,
                    IsSessionSpawned: false,
                    CreatedUtc: DateTimeOffset.UtcNow));
            }
            g.ActivePaneId = g.Tabs[0].PaneId;
            return g;
        }

        PaneTabGroup topLeft = MakeGroup((WorkspacePaneType.Editor, "Editor"));
        PaneTabGroup topRight = MakeGroup((WorkspacePaneType.Terminal, "Terminal"), (WorkspacePaneType.Assistant, "Assistant"));
        PaneTabGroup bottomLeft = MakeGroup((WorkspacePaneType.Files, "Files"), (WorkspacePaneType.Projects, "Projects"));
        PaneTabGroup bottomRight = MakeGroup((WorkspacePaneType.Verification, "Verification"), (WorkspacePaneType.VisualPreview, "Preview"));

        WorkspaceLayoutNode topRow = WorkspaceLayoutNode.CreateSplit(
            SplitOrientation.Vertical,
            WorkspaceLayoutNode.CreateLeaf(topLeft),
            WorkspaceLayoutNode.CreateLeaf(topRight),
            ratio: 0.56);

        WorkspaceLayoutNode bottomRow = WorkspaceLayoutNode.CreateSplit(
            SplitOrientation.Vertical,
            WorkspaceLayoutNode.CreateLeaf(bottomLeft),
            WorkspaceLayoutNode.CreateLeaf(bottomRight),
            ratio: 0.50);

        WorkspaceLayoutNode root = WorkspaceLayoutNode.CreateSplit(
            SplitOrientation.Horizontal,
            topRow,
            bottomRow,
            ratio: 0.64);

        var ws = new WorkspaceTabState
        {
            Name = string.IsNullOrWhiteSpace(name) ? (projectId ?? "Quad Workspace") : name.Trim(),
            ProjectId = projectId,
            PresetName = "QuadWorkspace",
            Root = root,
            ActiveGroupId = topLeft.GroupId
        };

        _workspaces.Add(ws);
        ActiveWorkspaceId = ws.WorkspaceId;
        Emit("workspace.preset_created", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = ws.WorkspaceId,
            ["preset"] = "QuadWorkspace",
            ["pane_count"] = CountPanes(ws.Root).ToString()
        });
        return ws;
    }

    /// <summary>
    /// Creates the first-class Quiet Graphite V4 Full Stack preset:
    /// TOP-LEFT: Editor | TOP-RIGHT: Terminal | BOTTOM-LEFT: Files + Projects | BOTTOM-RIGHT: Verification + Preview.
    /// Assistant remains optional and off by default; all non-primary panes are lazy.
    /// </summary>
    public WorkspaceTabState CreateFullStackWorkspacePreset(string? projectId = null, string? workingDirectory = null, string? name = null)
    {
        PaneTabGroup MakeGroup(params (WorkspacePaneType Type, string Title)[] items)
        {
            var g = new PaneTabGroup();
            foreach ((WorkspacePaneType type, string title) in items)
            {
                g.Tabs.Add(new WorkspacePaneDescriptor(
                    PaneId: NewPaneId(),
                    PaneType: type,
                    Title: title,
                    ProjectId: projectId,
                    WorkingDirectory: workingDirectory,
                    SessionId: null,
                    IsSessionSpawned: false,
                    CreatedUtc: DateTimeOffset.UtcNow));
            }
            g.ActivePaneId = g.Tabs[0].PaneId;
            return g;
        }

        PaneTabGroup topLeft = MakeGroup((WorkspacePaneType.Editor, "Editor"));
        PaneTabGroup topRight = MakeGroup((WorkspacePaneType.Terminal, "Terminal"));
        PaneTabGroup bottomLeft = MakeGroup((WorkspacePaneType.Files, "Files"), (WorkspacePaneType.Projects, "Projects"));
        PaneTabGroup bottomRight = MakeGroup(
            (WorkspacePaneType.DevelopmentServices, "Services"),
            (WorkspacePaneType.VisualPreview, "Preview"),
            (WorkspacePaneType.Verification, "Verification"));

        WorkspaceLayoutNode topRow = WorkspaceLayoutNode.CreateSplit(
            SplitOrientation.Vertical,
            WorkspaceLayoutNode.CreateLeaf(topLeft),
            WorkspaceLayoutNode.CreateLeaf(topRight),
            ratio: 0.54);

        WorkspaceLayoutNode bottomRow = WorkspaceLayoutNode.CreateSplit(
            SplitOrientation.Vertical,
            WorkspaceLayoutNode.CreateLeaf(bottomLeft),
            WorkspaceLayoutNode.CreateLeaf(bottomRight),
            ratio: 0.48);

        WorkspaceLayoutNode root = WorkspaceLayoutNode.CreateSplit(
            SplitOrientation.Horizontal,
            topRow,
            bottomRow,
            ratio: 0.62);

        var ws = new WorkspaceTabState
        {
            Name = string.IsNullOrWhiteSpace(name) ? (projectId ?? "Full Stack") : name.Trim(),
            ProjectId = projectId,
            PresetName = "FullStack",
            Root = root,
            ActiveGroupId = topRight.GroupId
        };

        _workspaces.Add(ws);
        ActiveWorkspaceId = ws.WorkspaceId;
        Emit("workspace.preset_created", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = ws.WorkspaceId,
            ["preset"] = "FullStack",
            ["pane_count"] = CountPanes(ws.Root).ToString()
        });
        return ws;
    }

    /// <summary>
    /// Switches an existing workspace between Terminal ("Terminal"), Focused Coding ("Coding" / "CodingWorkspace"),
    /// and Full Stack ("FullStack" / "QuadWorkspace") layouts
    /// while preserving all existing pane descriptors, PaneIds, live SessionIds, working directories,
    /// active internal tabs (e.g., Editor B instead of resetting to Editor A), focused role, and compatible maximize state.
    /// </summary>
    public WorkspaceOperationResult SwitchWorkspacePresetPreservingPanes(WorkspaceTabState ws, string targetPreset)
    {
        bool toTerminal = string.Equals(targetPreset, "Terminal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(targetPreset, "DefaultTerminal", StringComparison.OrdinalIgnoreCase);
        bool toFullStackName = string.Equals(targetPreset, "FullStack", StringComparison.OrdinalIgnoreCase)
            || string.Equals(targetPreset, "Full Stack", StringComparison.OrdinalIgnoreCase);
        bool toQuad = toFullStackName
            || string.Equals(targetPreset, "QuadWorkspace", StringComparison.OrdinalIgnoreCase)
            || string.Equals(targetPreset, "quad", StringComparison.OrdinalIgnoreCase)
            || string.Equals(targetPreset, "Coding4Pane", StringComparison.OrdinalIgnoreCase);
        string normalizedPreset = toTerminal
            ? "Terminal"
            : toFullStackName
                ? "FullStack"
                : toQuad
                    ? "QuadWorkspace"
                    : string.Equals(targetPreset, "Coding", StringComparison.OrdinalIgnoreCase)
                        ? "Coding"
                        : "CodingWorkspace";

        List<PaneTabGroup> priorGroups = EnumerateGroups(ws.Root).ToList();
        PaneTabGroup? priorActiveGroup = priorGroups.FirstOrDefault(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
        string? priorFocusedPaneId = priorActiveGroup?.ActivePane?.PaneId;
        string? priorMaximizedPaneId = ws.MaximizedPaneId;
        var priorActivePaneIds = new HashSet<string>(
            priorGroups.Select(g => g.ActivePane?.PaneId).Where(id => !string.IsNullOrWhiteSpace(id))!,
            StringComparer.OrdinalIgnoreCase);

        List<WorkspacePaneDescriptor> existing = priorGroups.SelectMany(g => g.Tabs).ToList();
        string? sharedDir = ws.ProjectRootPath ?? existing.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.WorkingDirectory))?.WorkingDirectory;
        string? sharedProject = ws.ProjectId ?? existing.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.ProjectId))?.ProjectId;

        WorkspacePaneDescriptor TakeOrCreate(WorkspacePaneType type, string defaultTitle)
        {
            int idx = existing.FindIndex(p => p.PaneType == type);
            if (idx >= 0)
            {
                WorkspacePaneDescriptor found = existing[idx];
                existing.RemoveAt(idx);
                return found;
            }
            return new WorkspacePaneDescriptor(
                PaneId: NewPaneId(),
                PaneType: type,
                Title: defaultTitle,
                ProjectId: sharedProject,
                WorkingDirectory: sharedDir,
                SessionId: null,
                IsSessionSpawned: false,
                CreatedUtc: DateTimeOffset.UtcNow);
        }

        PaneTabGroup BuildGroup(params WorkspacePaneDescriptor[] panes)
        {
            var g = new PaneTabGroup();
            foreach (WorkspacePaneDescriptor p in panes) g.Tabs.Add(p);
            g.ActivePaneId = g.Tabs[0].PaneId;
            return g;
        }

        void RestoreGroupActiveTab(PaneTabGroup group)
        {
            if (group.Tabs.Count == 0) return;
            if (!string.IsNullOrWhiteSpace(priorFocusedPaneId)
                && group.Tabs.Any(t => string.Equals(t.PaneId, priorFocusedPaneId, StringComparison.OrdinalIgnoreCase)))
            {
                group.ActivePaneId = priorFocusedPaneId;
                return;
            }
            WorkspacePaneDescriptor? matchedActive = group.Tabs.FirstOrDefault(t => priorActivePaneIds.Contains(t.PaneId));
            group.ActivePaneId = matchedActive?.PaneId ?? group.Tabs[0].PaneId;
        }

        PaneTabGroup[] rebuiltGroups;
        PaneTabGroup fallbackActiveGroup;
        WorkspacePaneDescriptor primaryFallbackPane;

        if (toTerminal)
        {
            WorkspacePaneDescriptor terminal = TakeOrCreate(WorkspacePaneType.Terminal, "Terminal");
            PaneTabGroup single = BuildGroup(terminal);
            foreach (WorkspacePaneDescriptor extra in existing)
                single.Tabs.Add(extra);

            rebuiltGroups = [single];
            fallbackActiveGroup = single;
            primaryFallbackPane = terminal;
            ws.Root = WorkspaceLayoutNode.CreateLeaf(single);
        }
        else if (toQuad)
        {
            WorkspacePaneDescriptor editor = TakeOrCreate(WorkspacePaneType.Editor, "Editor");
            WorkspacePaneDescriptor terminal = TakeOrCreate(WorkspacePaneType.Terminal, "Terminal");
            WorkspacePaneDescriptor files = TakeOrCreate(WorkspacePaneType.Files, "Files");
            WorkspacePaneDescriptor verification = TakeOrCreate(WorkspacePaneType.Verification, "Verification");
            WorkspacePaneDescriptor preview = TakeOrCreate(WorkspacePaneType.VisualPreview, "Preview");
            primaryFallbackPane = editor;

            PaneTabGroup topLeft = BuildGroup(editor);
            PaneTabGroup topRight = BuildGroup(terminal);
            PaneTabGroup bottomLeft = BuildGroup(files);
            PaneTabGroup bottomRight = toFullStackName
                ? BuildGroup(TakeOrCreate(WorkspacePaneType.DevelopmentServices, "Services"), preview, verification)
                : BuildGroup(verification, preview);

            foreach (WorkspacePaneDescriptor extra in existing)
            {
                switch (extra.PaneType)
                {
                    case WorkspacePaneType.Editor: topLeft.Tabs.Add(extra); break;
                    case WorkspacePaneType.Files:
                    case WorkspacePaneType.Projects: bottomLeft.Tabs.Add(extra); break;
                    case WorkspacePaneType.DevelopmentServices:
                    case WorkspacePaneType.Verification:
                    case WorkspacePaneType.VisualPreview: bottomRight.Tabs.Add(extra); break;
                    default: topRight.Tabs.Add(extra); break;
                }
            }

            rebuiltGroups = [topLeft, topRight, bottomLeft, bottomRight];
            fallbackActiveGroup = topLeft;

            WorkspaceLayoutNode topRow = WorkspaceLayoutNode.CreateSplit(
                SplitOrientation.Vertical, WorkspaceLayoutNode.CreateLeaf(topLeft), WorkspaceLayoutNode.CreateLeaf(topRight), ratio: 0.56);
            WorkspaceLayoutNode bottomRow = WorkspaceLayoutNode.CreateSplit(
                SplitOrientation.Vertical, WorkspaceLayoutNode.CreateLeaf(bottomLeft), WorkspaceLayoutNode.CreateLeaf(bottomRight), ratio: 0.50);
            ws.Root = WorkspaceLayoutNode.CreateSplit(SplitOrientation.Horizontal, topRow, bottomRow, ratio: 0.64);
        }
        else
        {
            WorkspacePaneDescriptor editor = TakeOrCreate(WorkspacePaneType.Editor, "Editor");
            WorkspacePaneDescriptor terminal = TakeOrCreate(WorkspacePaneType.Terminal, "Terminal");
            WorkspacePaneDescriptor files = TakeOrCreate(WorkspacePaneType.Files, "Files");
            WorkspacePaneDescriptor verification = TakeOrCreate(WorkspacePaneType.Verification, "Verification");
            WorkspacePaneDescriptor preview = TakeOrCreate(WorkspacePaneType.VisualPreview, "Preview");
            primaryFallbackPane = editor;

            PaneTabGroup leftNav = BuildGroup(files);
            PaneTabGroup mainEditor = BuildGroup(editor);
            PaneTabGroup bottomTools = BuildGroup(terminal, verification, preview);

            foreach (WorkspacePaneDescriptor extra in existing)
            {
                switch (extra.PaneType)
                {
                    case WorkspacePaneType.Editor: mainEditor.Tabs.Add(extra); break;
                    case WorkspacePaneType.Files:
                    case WorkspacePaneType.Projects: leftNav.Tabs.Add(extra); break;
                    default: bottomTools.Tabs.Add(extra); break;
                }
            }

            rebuiltGroups = [leftNav, mainEditor, bottomTools];
            fallbackActiveGroup = mainEditor;

            WorkspaceLayoutNode rightStack = WorkspaceLayoutNode.CreateSplit(
                SplitOrientation.Horizontal, WorkspaceLayoutNode.CreateLeaf(mainEditor), WorkspaceLayoutNode.CreateLeaf(bottomTools), ratio: 0.68);
            ws.Root = WorkspaceLayoutNode.CreateSplit(
                SplitOrientation.Vertical, WorkspaceLayoutNode.CreateLeaf(leftNav), rightStack, ratio: 0.22);
        }

        foreach (PaneTabGroup group in rebuiltGroups)
            RestoreGroupActiveTab(group);

        PaneTabGroup? preservedActiveGroup = !string.IsNullOrWhiteSpace(priorFocusedPaneId)
            ? rebuiltGroups.FirstOrDefault(g => g.Tabs.Any(t => string.Equals(t.PaneId, priorFocusedPaneId, StringComparison.OrdinalIgnoreCase)))
            : null;
        PaneTabGroup chosenActiveGroup = preservedActiveGroup ?? fallbackActiveGroup;
        ws.ActiveGroupId = chosenActiveGroup.GroupId;
        ws.PresetName = normalizedPreset;

        bool maximizedStillPresent = !string.IsNullOrWhiteSpace(priorMaximizedPaneId)
            && rebuiltGroups.Any(g => g.Tabs.Any(t => string.Equals(t.PaneId, priorMaximizedPaneId, StringComparison.OrdinalIgnoreCase)));
        ws.MaximizedPaneId = maximizedStillPresent ? priorMaximizedPaneId : null;

        if (toTerminal && rebuiltGroups.Length == 1)
        {
            WorkspacePaneDescriptor? activePane = rebuiltGroups[0].ActivePane;
            if (activePane is null || activePane.PaneType != WorkspacePaneType.Terminal)
                rebuiltGroups[0].ActivePaneId = primaryFallbackPane.PaneId;
        }

        string activePaneId = chosenActiveGroup.ActivePane?.PaneId ?? primaryFallbackPane.PaneId;
        Emit("workspace.preset_switched", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = ws.WorkspaceId,
            ["preset"] = normalizedPreset,
            ["pane_count"] = CountPanes(ws.Root).ToString(),
            ["active_pane_id"] = activePaneId
        });
        return new WorkspaceOperationResult(true, activePaneId, ws.ActiveGroupId, $"Switched layout to {normalizedPreset} (working position and live sessions preserved).");
    }

    public WorkspaceOperationResult SplitActiveGroup(
        WorkspaceTabState ws,
        SplitOrientation orientation,
        WorkspacePaneType newPaneType = WorkspacePaneType.Terminal,
        string? workingDirectory = null,
        string? sessionId = null)
    {
        if (CountPanes(ws.Root) >= WorkspaceLayoutLimits.MaxPanesPerWorkspace)
            return new WorkspaceOperationResult(false, null, ws.ActiveGroupId, $"Workspace pane limit ({WorkspaceLayoutLimits.MaxPanesPerWorkspace}) reached.");

        (WorkspaceLayoutNode? targetLeaf, WorkspaceLayoutNode? parent, bool isFirstChild, int depth) = FindLeafByGroupId(ws.Root, ws.ActiveGroupId, null, false, 0);
        if (targetLeaf is null || targetLeaf.TabGroup is null)
            return new WorkspaceOperationResult(false, null, null, "Active pane group not found.");

        if (depth >= WorkspaceLayoutLimits.MaxSplitDepth)
            return new WorkspaceOperationResult(false, null, ws.ActiveGroupId, $"Maximum split nesting depth ({WorkspaceLayoutLimits.MaxSplitDepth}) reached.");

        var newPane = new WorkspacePaneDescriptor(
            PaneId: NewPaneId(),
            PaneType: newPaneType,
            Title: newPaneType.ToString(),
            ProjectId: ws.ProjectId,
            WorkingDirectory: workingDirectory ?? targetLeaf.TabGroup.ActivePane?.WorkingDirectory,
            SessionId: newPaneType == WorkspacePaneType.Terminal ? (sessionId ?? NewSessionId()) : null,
            IsSessionSpawned: newPaneType == WorkspacePaneType.Terminal,
            CreatedUtc: DateTimeOffset.UtcNow);

        var newGroup = new PaneTabGroup { ActivePaneId = newPane.PaneId };
        newGroup.Tabs.Add(newPane);

        WorkspaceLayoutNode split = WorkspaceLayoutNode.CreateSplit(
            orientation,
            targetLeaf,
            WorkspaceLayoutNode.CreateLeaf(newGroup),
            ratio: 0.5);

        if (parent is null)
            ws.Root = split;
        else if (isFirstChild)
            parent.First = split;
        else
            parent.Second = split;

        ws.MaximizedPaneId = null;
        ws.ActiveGroupId = newGroup.GroupId;
        Emit("workspace.split", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = ws.WorkspaceId,
            ["orientation"] = orientation.ToString(),
            ["pane_id"] = newPane.PaneId,
            ["pane_type"] = newPaneType.ToString()
        });
        return new WorkspaceOperationResult(true, newPane.PaneId, newGroup.GroupId);
    }

    public WorkspaceOperationResult AddInternalTab(
        WorkspaceTabState ws,
        string groupId,
        WorkspacePaneType paneType,
        string? title = null,
        string? workingDirectory = null,
        string? sessionId = null)
    {
        if (CountPanes(ws.Root) >= WorkspaceLayoutLimits.MaxPanesPerWorkspace)
            return new WorkspaceOperationResult(false, null, groupId, $"Workspace pane limit ({WorkspaceLayoutLimits.MaxPanesPerWorkspace}) reached.");

        PaneTabGroup? group = EnumerateGroups(ws.Root).FirstOrDefault(g => string.Equals(g.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        if (group is null)
            return new WorkspaceOperationResult(false, null, null, "Target tab group not found.");

        if (group.Tabs.Count >= WorkspaceLayoutLimits.MaxTabsPerGroup)
            return new WorkspaceOperationResult(false, null, groupId, $"Internal tab limit ({WorkspaceLayoutLimits.MaxTabsPerGroup}) reached.");

        var pane = new WorkspacePaneDescriptor(
            PaneId: NewPaneId(),
            PaneType: paneType,
            Title: string.IsNullOrWhiteSpace(title) ? paneType.ToString() : title.Trim(),
            ProjectId: ws.ProjectId,
            WorkingDirectory: workingDirectory ?? group.ActivePane?.WorkingDirectory,
            SessionId: paneType == WorkspacePaneType.Terminal ? (sessionId ?? NewSessionId()) : null,
            IsSessionSpawned: paneType == WorkspacePaneType.Terminal,
            CreatedUtc: DateTimeOffset.UtcNow);

        group.Tabs.Add(pane);
        group.ActivePaneId = pane.PaneId;
        ws.ActiveGroupId = group.GroupId;

        Emit("workspace.internal_tab_added", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = ws.WorkspaceId,
            ["group_id"] = group.GroupId,
            ["pane_id"] = pane.PaneId,
            ["pane_type"] = paneType.ToString()
        });
        return new WorkspaceOperationResult(true, pane.PaneId, group.GroupId);
    }

    public WorkspaceOperationResult SwitchInternalTab(WorkspaceTabState ws, string groupId, string paneId)
    {
        PaneTabGroup? group = EnumerateGroups(ws.Root).FirstOrDefault(g => string.Equals(g.GroupId, groupId, StringComparison.OrdinalIgnoreCase));
        if (group is null)
            return new WorkspaceOperationResult(false, null, null, "Target tab group not found.");
        if (!group.Tabs.Any(t => string.Equals(t.PaneId, paneId, StringComparison.OrdinalIgnoreCase)))
            return new WorkspaceOperationResult(false, null, groupId, "Pane not found in group.");

        group.ActivePaneId = paneId;
        ws.ActiveGroupId = group.GroupId;
        return new WorkspaceOperationResult(true, paneId, group.GroupId);
    }

    public WorkspaceOperationResult FocusRelativeGroup(WorkspaceTabState ws, int delta)
    {
        List<PaneTabGroup> groups = EnumerateGroups(ws.Root).ToList();
        if (groups.Count == 0)
            return new WorkspaceOperationResult(false, null, null, "Workspace has no pane groups.");

        int idx = groups.FindIndex(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) idx = 0;
        int nextIdx = ((idx + delta) % groups.Count + groups.Count) % groups.Count;
        PaneTabGroup target = groups[nextIdx];
        ws.ActiveGroupId = target.GroupId;
        return new WorkspaceOperationResult(true, target.ActivePane?.PaneId, target.GroupId);
    }

    public bool ResizeSplit(WorkspaceTabState ws, string splitNodeId, double newRatio)
    {
        if (!double.IsFinite(newRatio) || newRatio <= 0)
            return false;
        WorkspaceLayoutNode? node = FindNodeById(ws.Root, splitNodeId);
        if (node is null || !node.IsSplit)
            return false;
        node.Ratio = Math.Clamp(newRatio, WorkspaceLayoutLimits.MinSplitRatio, WorkspaceLayoutLimits.MaxSplitRatio);
        return true;
    }

    public WorkspaceOperationResult ToggleMaximizeActivePane(WorkspaceTabState ws)
    {
        PaneTabGroup? activeGroup = EnumerateGroups(ws.Root).FirstOrDefault(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
        string? paneId = activeGroup?.ActivePane?.PaneId;
        if (paneId is null)
            return new WorkspaceOperationResult(false, null, null, "No active pane.");

        if (string.Equals(ws.MaximizedPaneId, paneId, StringComparison.OrdinalIgnoreCase))
        {
            ws.MaximizedPaneId = null;
            return new WorkspaceOperationResult(true, paneId, activeGroup!.GroupId, "Restored previous layout.");
        }

        ws.MaximizedPaneId = paneId;
        return new WorkspaceOperationResult(true, paneId, activeGroup!.GroupId, "Maximized active pane.");
    }

    /// <summary>
    /// Switches between Wide and Compact adaptive layout modes without destroying or recreating live sessions,
    /// considering both viewport dimensions, split-tree leaf pressure, and 32 DIP hysteresis.
    /// </summary>
    public WorkspaceAdaptiveMode UpdateAdaptiveMode(WorkspaceTabState ws, double viewportWidthPx, double viewportHeightPx = 0)
    {
        if (!ws.Root.IsSplit)
        {
            ws.AdaptiveMode = WorkspaceAdaptiveMode.Wide;
            return ws.AdaptiveMode;
        }

        int horizontalLeaves = CountAxisLeaves(ws.Root, SplitOrientation.Vertical);
        int verticalLeaves = CountAxisLeaves(ws.Root, SplitOrientation.Horizontal);

        double requiredWidth = Math.Max(WorkspaceLayoutLimits.CompactWidthThresholdPx, horizontalLeaves * WorkspaceLayoutLimits.MinPaneWidthPx);
        double requiredHeight = Math.Max(WorkspaceLayoutLimits.CompactHeightThresholdPx, verticalLeaves * WorkspaceLayoutLimits.MinPaneHeightPx);

        bool tooNarrow = viewportWidthPx > 0 && viewportWidthPx < requiredWidth;
        bool tooShort = viewportHeightPx > 0 && viewportHeightPx < requiredHeight;
        bool isCodingPreset = string.Equals(ws.PresetName, "CodingWorkspace", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ws.PresetName, "QuadWorkspace", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ws.PresetName, "Coding4Pane", StringComparison.OrdinalIgnoreCase);

        if (tooNarrow || tooShort)
        {
            ws.AdaptiveMode = WorkspaceAdaptiveMode.Compact;
            return ws.AdaptiveMode;
        }

        if (isCodingPreset)
        {
            double laptopThreshold = WorkspaceLayoutLimits.LaptopWidthThresholdPx;
            if (ws.AdaptiveMode == WorkspaceAdaptiveMode.Compact)
            {
                bool canExitCompact = (viewportWidthPx <= 0 || viewportWidthPx >= requiredWidth + WorkspaceLayoutLimits.CompactHysteresisPx)
                    && (viewportHeightPx <= 0 || viewportHeightPx >= requiredHeight + WorkspaceLayoutLimits.CompactHysteresisPx);
                if (!canExitCompact)
                    return ws.AdaptiveMode;
                ws.AdaptiveMode = (viewportWidthPx > 0 && viewportWidthPx < laptopThreshold)
                    ? WorkspaceAdaptiveMode.Laptop
                    : WorkspaceAdaptiveMode.Wide;
            }
            else if (ws.AdaptiveMode == WorkspaceAdaptiveMode.Wide)
            {
                if (viewportWidthPx > 0 && viewportWidthPx < laptopThreshold)
                    ws.AdaptiveMode = WorkspaceAdaptiveMode.Laptop;
            }
            else if (ws.AdaptiveMode == WorkspaceAdaptiveMode.Laptop)
            {
                if (viewportWidthPx <= 0 || viewportWidthPx >= laptopThreshold + WorkspaceLayoutLimits.CompactHysteresisPx)
                    ws.AdaptiveMode = WorkspaceAdaptiveMode.Wide;
            }
            return ws.AdaptiveMode;
        }

        if (ws.AdaptiveMode != WorkspaceAdaptiveMode.Wide)
        {
            bool wideEnough = viewportWidthPx <= 0 || viewportWidthPx >= requiredWidth + WorkspaceLayoutLimits.CompactHysteresisPx;
            bool tallEnough = viewportHeightPx <= 0 || viewportHeightPx >= requiredHeight + WorkspaceLayoutLimits.CompactHysteresisPx;
            if (wideEnough && tallEnough)
                ws.AdaptiveMode = WorkspaceAdaptiveMode.Wide;
        }

        return ws.AdaptiveMode;
    }

    private static int CountAxisLeaves(WorkspaceLayoutNode? node, SplitOrientation axis)
    {
        if (node is null) return 0;
        if (!node.IsSplit) return 1;
        int first = CountAxisLeaves(node.First, axis);
        int second = CountAxisLeaves(node.Second, axis);
        return node.Orientation == axis ? first + second : Math.Max(first, second);
    }

    /// <summary>
    /// Closes a single pane while preserving all unrelated pane groups and their terminal sessions.
    /// Returns the closed pane descriptor so the host can clean up ONLY that pane's owned resources.
    /// </summary>
    public (bool Closed, WorkspacePaneDescriptor? ClosedPane, bool WorkspaceEmpty) ClosePane(WorkspaceTabState ws, string paneId)
    {
        foreach (PaneTabGroup group in EnumerateGroups(ws.Root))
        {
            int idx = group.Tabs.FindIndex(t => string.Equals(t.PaneId, paneId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) continue;

            WorkspacePaneDescriptor removed = group.Tabs[idx];
            group.Tabs.RemoveAt(idx);

            if (string.Equals(ws.MaximizedPaneId, paneId, StringComparison.OrdinalIgnoreCase))
                ws.MaximizedPaneId = null;

            if (group.Tabs.Count > 0)
            {
                group.ActivePaneId = group.Tabs[Math.Min(idx, group.Tabs.Count - 1)].PaneId;
                Emit("workspace.pane_closed", "ok", new Dictionary<string, string>
                {
                    ["workspace_id"] = ws.WorkspaceId,
                    ["pane_id"] = removed.PaneId
                });
                return (true, removed, false);
            }

            // Group is now empty -> collapse its parent split node cleanly
            bool collapsed = RemoveEmptyGroupNode(ws, group.GroupId);
            List<PaneTabGroup> remaining = EnumerateGroups(ws.Root).ToList();
            if (remaining.Count == 0 || !collapsed)
            {
                _workspaces.Remove(ws);
                if (string.Equals(ActiveWorkspaceId, ws.WorkspaceId, StringComparison.OrdinalIgnoreCase))
                    ActiveWorkspaceId = _workspaces.FirstOrDefault()?.WorkspaceId;
                return (true, removed, true);
            }

            if (string.Equals(ws.ActiveGroupId, group.GroupId, StringComparison.OrdinalIgnoreCase))
                ws.ActiveGroupId = remaining[0].GroupId;

            Emit("workspace.pane_closed", "ok", new Dictionary<string, string>
            {
                ["workspace_id"] = ws.WorkspaceId,
                ["pane_id"] = removed.PaneId
            });
            return (true, removed, false);
        }

        return (false, null, false);
    }

    /// <summary>
    /// Atomically moves an existing live pane tab within a group, into another group, or into a new
    /// directional split (Left/Right/Top/Bottom) without recreating or altering its PaneId, SessionId,
    /// WorkingDirectory, ProjectId, or ContextSyncMode. Collapses empty source groups automatically.
    /// </summary>
    public WorkspaceOperationResult MoveTab(
        WorkspaceTabState ws,
        string paneId,
        string targetGroupId,
        TabDropZone dropZone,
        int? targetInsertIndex = null)
    {
        ArgumentNullException.ThrowIfNull(ws);
        if (string.IsNullOrWhiteSpace(paneId) || string.IsNullOrWhiteSpace(targetGroupId))
            return new WorkspaceOperationResult(false, null, null, "Source pane and target group are required.");

        (PaneTabGroup? sourceGroup, WorkspacePaneDescriptor? pane) = FindPaneById(ws, paneId.Trim());
        if (sourceGroup is null || pane is null)
            return new WorkspaceOperationResult(false, null, null, $"Pane '{paneId}' not found in workspace '{ws.WorkspaceId}'.");

        (WorkspaceLayoutNode? targetLeaf, WorkspaceLayoutNode? _, bool _, int targetDepth) =
            FindLeafByGroupId(ws.Root, targetGroupId.Trim(), null, false, 0);
        if (targetLeaf?.TabGroup is null)
            return new WorkspaceOperationResult(false, null, null, $"Target group '{targetGroupId}' not found in workspace '{ws.WorkspaceId}'.");

        PaneTabGroup targetGroup = targetLeaf.TabGroup;
        bool sameGroup = string.Equals(sourceGroup.GroupId, targetGroup.GroupId, StringComparison.OrdinalIgnoreCase);

        // Case A: Same-group reorder or center no-op
        if (sameGroup && dropZone is TabDropZone.TabStripInsert or TabDropZone.Center)
        {
            int curIdx = sourceGroup.Tabs.FindIndex(t => string.Equals(t.PaneId, pane.PaneId, StringComparison.OrdinalIgnoreCase));
            if (curIdx < 0)
                return new WorkspaceOperationResult(false, null, sourceGroup.GroupId, "Source tab index invalid.");

            if (dropZone == TabDropZone.TabStripInsert && targetInsertIndex.HasValue && sourceGroup.Tabs.Count > 1)
            {
                int desired = Math.Clamp(targetInsertIndex.Value, 0, sourceGroup.Tabs.Count);
                if (desired > curIdx) desired--;
                desired = Math.Clamp(desired, 0, sourceGroup.Tabs.Count - 1);
                if (desired != curIdx)
                {
                    sourceGroup.Tabs.RemoveAt(curIdx);
                    sourceGroup.Tabs.Insert(desired, pane);
                }
            }

            sourceGroup.ActivePaneId = pane.PaneId;
            ws.ActiveGroupId = sourceGroup.GroupId;
            Emit("workspace.tab_moved", "ok", new Dictionary<string, string>
            {
                ["workspace_id"] = ws.WorkspaceId,
                ["pane_id"] = pane.PaneId,
                ["drop_zone"] = dropZone.ToString(),
                ["source_group_id"] = sourceGroup.GroupId,
                ["target_group_id"] = targetGroup.GroupId
            });
            return new WorkspaceOperationResult(true, pane.PaneId, sourceGroup.GroupId, $"Moved '{pane.Title}' within pane.");
        }

        // Case B: Cross-group tab move (tab strip insertion or center docking)
        if (!sameGroup && dropZone is TabDropZone.TabStripInsert or TabDropZone.Center)
        {
            if (targetGroup.Tabs.Count >= WorkspaceLayoutLimits.MaxTabsPerGroup)
                return new WorkspaceOperationResult(false, null, targetGroup.GroupId, $"Target pane reached maximum tabs ({WorkspaceLayoutLimits.MaxTabsPerGroup}).");

            int srcIdx = sourceGroup.Tabs.FindIndex(t => string.Equals(t.PaneId, pane.PaneId, StringComparison.OrdinalIgnoreCase));
            if (srcIdx < 0)
                return new WorkspaceOperationResult(false, null, sourceGroup.GroupId, "Source tab index invalid.");

            sourceGroup.Tabs.RemoveAt(srcIdx);
            int insertAt = dropZone == TabDropZone.TabStripInsert && targetInsertIndex.HasValue
                ? Math.Clamp(targetInsertIndex.Value, 0, targetGroup.Tabs.Count)
                : targetGroup.Tabs.Count;
            targetGroup.Tabs.Insert(insertAt, pane);
            targetGroup.ActivePaneId = pane.PaneId;

            if (sourceGroup.Tabs.Count == 0)
            {
                RemoveEmptyGroupNode(ws, sourceGroup.GroupId);
            }
            else if (string.Equals(sourceGroup.ActivePaneId, pane.PaneId, StringComparison.OrdinalIgnoreCase))
            {
                sourceGroup.ActivePaneId = sourceGroup.Tabs[Math.Min(srcIdx, sourceGroup.Tabs.Count - 1)].PaneId;
            }

            ws.ActiveGroupId = targetGroup.GroupId;
            ws.MaximizedPaneId = null;

            Emit("workspace.tab_moved", "ok", new Dictionary<string, string>
            {
                ["workspace_id"] = ws.WorkspaceId,
                ["pane_id"] = pane.PaneId,
                ["drop_zone"] = dropZone.ToString(),
                ["source_group_id"] = sourceGroup.GroupId,
                ["target_group_id"] = targetGroup.GroupId
            });
            return new WorkspaceOperationResult(true, pane.PaneId, targetGroup.GroupId, $"Moved '{pane.Title}' into target pane.");
        }

        // Case C: Edge docking (Left / Right / Top / Bottom)
        if (sameGroup && sourceGroup.Tabs.Count <= 1)
        {
            ws.ActiveGroupId = sourceGroup.GroupId;
            return new WorkspaceOperationResult(true, pane.PaneId, sourceGroup.GroupId, "Tab is already the only tab in this pane.");
        }

        // Pre-validate split depth (if sourceGroup has >1 tab, source won't collapse so targetDepth stays unchanged)
        if (sourceGroup.Tabs.Count > 1 && targetDepth >= WorkspaceLayoutLimits.MaxSplitDepth)
            return new WorkspaceOperationResult(false, null, targetGroup.GroupId, $"Maximum split nesting depth ({WorkspaceLayoutLimits.MaxSplitDepth}) reached.");

        int removeIdx = sourceGroup.Tabs.FindIndex(t => string.Equals(t.PaneId, pane.PaneId, StringComparison.OrdinalIgnoreCase));
        if (removeIdx < 0)
            return new WorkspaceOperationResult(false, null, sourceGroup.GroupId, "Source tab index invalid.");

        // If source will become empty, verify post-collapse depth of targetLeaf before mutating
        bool sourceWillCollapse = sourceGroup.Tabs.Count == 1;
        if (sourceWillCollapse)
        {
            // Temporarily check if collapsing source still leaves target at max depth:
            // safe when source is not an ancestor/sibling reducing depth; check after collapse with rollback if exceeded.
            WorkspaceLayoutNode? backupRoot = null;
            if (targetDepth >= WorkspaceLayoutLimits.MaxSplitDepth)
            {
                // Only proceed if targetDepth actually shrinks after collapse
                sourceGroup.Tabs.RemoveAt(removeIdx);
                // Re-check depth in a non-destructive way by checking whether sourceGroup and targetGroup share the same parent
                (_, WorkspaceLayoutNode? srcParent, _, _) = FindLeafByGroupId(ws.Root, sourceGroup.GroupId, null, false, 0);
                (_, WorkspaceLayoutNode? tgtParent, _, _) = FindLeafByGroupId(ws.Root, targetGroup.GroupId, null, false, 0);
                if (!ReferenceEquals(srcParent, tgtParent))
                {
                    sourceGroup.Tabs.Insert(removeIdx, pane);
                    return new WorkspaceOperationResult(false, null, targetGroup.GroupId, $"Maximum split nesting depth ({WorkspaceLayoutLimits.MaxSplitDepth}) reached.");
                }
                _ = backupRoot;
            }
            else
            {
                sourceGroup.Tabs.RemoveAt(removeIdx);
            }

            RemoveEmptyGroupNode(ws, sourceGroup.GroupId);
        }
        else
        {
            sourceGroup.Tabs.RemoveAt(removeIdx);
            if (string.Equals(sourceGroup.ActivePaneId, pane.PaneId, StringComparison.OrdinalIgnoreCase))
                sourceGroup.ActivePaneId = sourceGroup.Tabs[Math.Min(removeIdx, sourceGroup.Tabs.Count - 1)].PaneId;
        }

        // Re-locate targetLeaf in updated tree (handles post-collapse parent changes cleanly)
        (WorkspaceLayoutNode? liveTargetLeaf, WorkspaceLayoutNode? liveParent, bool liveIsFirst, _) =
            FindLeafByGroupId(ws.Root, targetGroup.GroupId, null, false, 0);
        if (liveTargetLeaf is null)
        {
            // Defensive fallback: attach as root if tree became unexpected
            var fallbackGroup = new PaneTabGroup { ActivePaneId = pane.PaneId };
            fallbackGroup.Tabs.Add(pane);
            ws.Root = WorkspaceLayoutNode.CreateLeaf(fallbackGroup);
            ws.ActiveGroupId = fallbackGroup.GroupId;
            ws.MaximizedPaneId = null;
            return new WorkspaceOperationResult(true, pane.PaneId, fallbackGroup.GroupId);
        }

        var dockedGroup = new PaneTabGroup { ActivePaneId = pane.PaneId };
        dockedGroup.Tabs.Add(pane);
        WorkspaceLayoutNode dockedLeaf = WorkspaceLayoutNode.CreateLeaf(dockedGroup);

        SplitOrientation orientation = dropZone is TabDropZone.Left or TabDropZone.Right
            ? SplitOrientation.Vertical
            : SplitOrientation.Horizontal;
        bool placeFirst = dropZone is TabDropZone.Left or TabDropZone.Top;

        WorkspaceLayoutNode newSplit = WorkspaceLayoutNode.CreateSplit(
            orientation,
            placeFirst ? dockedLeaf : liveTargetLeaf,
            placeFirst ? liveTargetLeaf : dockedLeaf,
            ratio: 0.5);

        if (liveParent is null)
            ws.Root = newSplit;
        else if (liveIsFirst)
            liveParent.First = newSplit;
        else
            liveParent.Second = newSplit;

        ws.ActiveGroupId = dockedGroup.GroupId;
        ws.MaximizedPaneId = null;

        Emit("workspace.tab_moved", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = ws.WorkspaceId,
            ["pane_id"] = pane.PaneId,
            ["drop_zone"] = dropZone.ToString(),
            ["source_group_id"] = sourceGroup.GroupId,
            ["target_group_id"] = dockedGroup.GroupId
        });
        return new WorkspaceOperationResult(true, pane.PaneId, dockedGroup.GroupId, $"Docked '{pane.Title}' to {dropZone}.");
    }

    /// <summary>
    /// Keyboard-accessible tab movement helper: moves a tab to the previous (-1) or next (+1) pane group.
    /// </summary>
    public WorkspaceOperationResult MoveTabToRelativeGroup(WorkspaceTabState ws, string paneId, int delta)
    {
        ArgumentNullException.ThrowIfNull(ws);
        List<PaneTabGroup> groups = EnumerateGroups(ws.Root).ToList();
        if (groups.Count < 2)
            return new WorkspaceOperationResult(false, null, null, "Need at least two pane groups to move tab to another pane.");

        (PaneTabGroup? srcGroup, WorkspacePaneDescriptor? pane) = FindPaneById(ws, paneId);
        if (srcGroup is null || pane is null)
            return new WorkspaceOperationResult(false, null, null, "Pane not found.");

        int idx = groups.FindIndex(g => string.Equals(g.GroupId, srcGroup.GroupId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            return new WorkspaceOperationResult(false, null, null, "Source pane group not found.");

        int targetIdx = ((idx + delta) % groups.Count + groups.Count) % groups.Count;
        return MoveTab(ws, pane.PaneId, groups[targetIdx].GroupId, TabDropZone.Center);
    }

    public IReadOnlyList<WorkspacePaneDescriptor> CloseWorkspace(string workspaceId)
    {
        WorkspaceTabState? ws = _workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null) return [];

        List<WorkspacePaneDescriptor> ownedPanes = EnumerateGroups(ws.Root).SelectMany(g => g.Tabs).ToList();
        _workspaces.Remove(ws);
        if (string.Equals(ActiveWorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
            ActiveWorkspaceId = _workspaces.FirstOrDefault()?.WorkspaceId;

        Emit("workspace.closed", "ok", new Dictionary<string, string>
        {
            ["workspace_id"] = workspaceId,
            ["closed_panes"] = ownedPanes.Count.ToString()
        });
        return ownedPanes;
    }

    public PersistedWorkspaceLayout ExportMetadata(WorkspaceTabState ws) => new()
    {
        WorkspaceName = ws.Name,
        CustomName = ws.CustomName,
        IsPinned = ws.IsPinned,
        ProjectId = ws.ProjectId,
        ProjectRootPath = ws.ProjectRootPath,
        PresetName = ws.PresetName,
        Root = CloneNode(ws.Root, stripLiveSessions: true),
        ActiveGroupId = ws.ActiveGroupId
    };

    /// <summary>
    /// Validates and restores persisted layout metadata safely; falls back to a clean single-pane
    /// terminal layout on invalid, corrupted, excessive-depth, or excessive-pane-count layouts.
    /// Never claims to restore live shell processes or replay commands.
    /// </summary>
    public (WorkspaceTabState Restored, bool UsedFallback, string? Warning) RestoreFromPersistedMetadata(PersistedWorkspaceLayout? persisted)
    {
        if (persisted?.Root is null)
            return (CreateWorkspaceTab("Terminal"), true, "Persisted layout was null; restored default single-pane terminal.");

        WorkspaceLayoutNode clonedRoot = CloneNode(persisted.Root, stripLiveSessions: true);
        if (!ValidateNodeTree(clonedRoot, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase), out string? structureError))
        {
            return (
                CreateWorkspaceTab(persisted.WorkspaceName),
                true,
                $"Persisted layout failed validation ({structureError}); restored safe single-pane layout.");
        }

        int panes = CountPanes(clonedRoot);
        int depth = MeasureDepth(clonedRoot);
        if (panes == 0 || panes > WorkspaceLayoutLimits.MaxPanesPerWorkspace || depth > WorkspaceLayoutLimits.MaxSplitDepth)
        {
            return (
                CreateWorkspaceTab(persisted.WorkspaceName),
                true,
                $"Persisted layout exceeded bounds (panes={panes}, depth={depth}); restored safe single-pane layout.");
        }

        SanitizeRatiosAndSessions(clonedRoot);
        List<PaneTabGroup> validatedGroups = EnumerateGroups(clonedRoot).ToList();
        if (validatedGroups.Count == 0 || validatedGroups.Any(g => g.Tabs.Count == 0 || g.Tabs.Count > WorkspaceLayoutLimits.MaxTabsPerGroup))
        {
            return (CreateWorkspaceTab(persisted.WorkspaceName), true, "Persisted layout contained empty or oversized tab group; restored safe layout.");
        }

        // Mint fresh runtime identities (NodeId, GroupId, PaneId) and strip SessionId so
        // restored workspaces never collide with live panes or reuse existing IPaneRuntime instances.
        var groupIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        WorkspaceLayoutNode freshRoot = CloneNodeWithFreshIds(clonedRoot, groupIdMap);
        SanitizeRatiosAndSessions(freshRoot);
        List<PaneTabGroup> groups = EnumerateGroups(freshRoot).ToList();

        string activeGroup = !string.IsNullOrWhiteSpace(persisted.ActiveGroupId)
            && groupIdMap.TryGetValue(persisted.ActiveGroupId, out string? mappedActiveGroup)
            && groups.Any(g => string.Equals(g.GroupId, mappedActiveGroup, StringComparison.OrdinalIgnoreCase))
            ? mappedActiveGroup
            : groups[0].GroupId;

        var ws = new WorkspaceTabState
        {
            Name = string.IsNullOrWhiteSpace(persisted.WorkspaceName) ? "Workspace" : persisted.WorkspaceName.Trim(),
            CustomName = SanitizeCustomTitle(persisted.CustomName),
            IsPinned = persisted.IsPinned,
            ProjectId = persisted.ProjectId,
            ProjectRootPath = persisted.ProjectRootPath,
            PresetName = persisted.PresetName,
            Root = freshRoot,
            ActiveGroupId = activeGroup,
            MaximizedPaneId = null
        };

        _workspaces.Add(ws);
        ActiveWorkspaceId = ws.WorkspaceId;
        return (ws, false, null);
    }

    private static WorkspaceLayoutNode CloneNode(WorkspaceLayoutNode source, bool stripLiveSessions)
    {
        if (source.IsSplit)
        {
            return new WorkspaceLayoutNode
            {
                NodeId = source.NodeId,
                IsSplit = true,
                Orientation = source.Orientation,
                Ratio = source.Ratio,
                First = source.First is not null ? CloneNode(source.First, stripLiveSessions) : null,
                Second = source.Second is not null ? CloneNode(source.Second, stripLiveSessions) : null
            };
        }

        PaneTabGroup? group = null;
        if (source.TabGroup is not null)
        {
            group = new PaneTabGroup
            {
                GroupId = source.TabGroup.GroupId,
                ActivePaneId = source.TabGroup.ActivePaneId,
                Tabs = source.TabGroup.Tabs.Select(t => stripLiveSessions
                    ? t with { IsSessionSpawned = false, SessionId = null }
                    : t with { }).ToList()
            };
        }

        return new WorkspaceLayoutNode
        {
            NodeId = source.NodeId,
            TabGroup = group
        };
    }

    public static IEnumerable<PaneTabGroup> EnumerateGroups(WorkspaceLayoutNode? node)
    {
        if (node is null) yield break;
        if (!node.IsSplit)
        {
            if (node.TabGroup is not null)
                yield return node.TabGroup;
            yield break;
        }
        foreach (PaneTabGroup g in EnumerateGroups(node.First)) yield return g;
        foreach (PaneTabGroup g in EnumerateGroups(node.Second)) yield return g;
    }

    public static int CountPanes(WorkspaceLayoutNode? node)
        => EnumerateGroups(node).Sum(g => g.Tabs.Count);

    public static int MeasureDepth(WorkspaceLayoutNode? node, int current = 0)
    {
        if (node is null || !node.IsSplit) return current;
        return Math.Max(MeasureDepth(node.First, current + 1), MeasureDepth(node.Second, current + 1));
    }

    private static bool ValidateNodeTree(
        WorkspaceLayoutNode? node,
        HashSet<string> seenGroupIds,
        HashSet<string> seenPaneIds,
        out string? error)
    {
        error = null;
        if (node is null)
        {
            error = "missing layout node";
            return false;
        }

        if (node.IsSplit)
        {
            if (!Enum.IsDefined(node.Orientation))
            {
                error = $"invalid split orientation '{node.Orientation}'";
                return false;
            }
            if (node.First is null || node.Second is null)
            {
                error = "split node missing child";
                return false;
            }
            if (!double.IsFinite(node.Ratio) || node.Ratio <= 0)
            {
                error = $"non-finite or non-positive split ratio '{node.Ratio}'";
                return false;
            }
            return ValidateNodeTree(node.First, seenGroupIds, seenPaneIds, out error) &&
                   ValidateNodeTree(node.Second, seenGroupIds, seenPaneIds, out error);
        }

        if (node.TabGroup is null || string.IsNullOrWhiteSpace(node.TabGroup.GroupId))
        {
            error = "leaf node missing tab group";
            return false;
        }
        if (!seenGroupIds.Add(node.TabGroup.GroupId))
        {
            error = $"duplicate group id '{node.TabGroup.GroupId}'";
            return false;
        }
        if (node.TabGroup.Tabs.Count == 0 || node.TabGroup.Tabs.Count > WorkspaceLayoutLimits.MaxTabsPerGroup)
        {
            error = $"invalid tab count ({node.TabGroup.Tabs.Count})";
            return false;
        }
        foreach (WorkspacePaneDescriptor pane in node.TabGroup.Tabs)
        {
            if (string.IsNullOrWhiteSpace(pane.PaneId))
            {
                error = "pane missing id";
                return false;
            }
            if (!seenPaneIds.Add(pane.PaneId))
            {
                error = $"duplicate pane id '{pane.PaneId}'";
                return false;
            }
            if (!Enum.IsDefined(pane.PaneType))
            {
                error = $"unknown pane type '{pane.PaneType}'";
                return false;
            }
        }
        return true;
    }

    private static void SanitizeRatiosAndSessions(WorkspaceLayoutNode? node)
    {
        if (node is null) return;
        if (node.IsSplit)
        {
            node.Ratio = double.IsFinite(node.Ratio)
                ? Math.Clamp(node.Ratio, WorkspaceLayoutLimits.MinSplitRatio, WorkspaceLayoutLimits.MaxSplitRatio)
                : 0.5;
            SanitizeRatiosAndSessions(node.First);
            SanitizeRatiosAndSessions(node.Second);
        }
        else if (node.TabGroup is not null)
        {
            // Layout restoration NEVER claims to restore live historical shell sessions
            for (int i = 0; i < node.TabGroup.Tabs.Count; i++)
            {
                node.TabGroup.Tabs[i] = node.TabGroup.Tabs[i] with { IsSessionSpawned = false, SessionId = null };
            }
        }
    }

    private static bool RemoveEmptyGroupNode(WorkspaceTabState ws, string groupId)
    {
        if (!ws.Root.IsSplit)
            return false; // Root itself is the only group

        return TryCollapse(ws.Root, null, false, groupId, ws);
    }

    private static bool TryCollapse(WorkspaceLayoutNode node, WorkspaceLayoutNode? parent, bool isFirstChild, string targetGroupId, WorkspaceTabState ws)
    {
        if (!node.IsSplit)
            return false;

        bool firstMatches = node.First is { IsSplit: false } && string.Equals(node.First.TabGroup?.GroupId, targetGroupId, StringComparison.OrdinalIgnoreCase);
        bool secondMatches = node.Second is { IsSplit: false } && string.Equals(node.Second.TabGroup?.GroupId, targetGroupId, StringComparison.OrdinalIgnoreCase);

        if (firstMatches || secondMatches)
        {
            WorkspaceLayoutNode? survivor = firstMatches ? node.Second : node.First;
            if (survivor is null) return false;
            if (parent is null) ws.Root = survivor;
            else if (isFirstChild) parent.First = survivor;
            else parent.Second = survivor;
            return true;
        }

        return (node.First is not null && TryCollapse(node.First, node, true, targetGroupId, ws)) ||
               (node.Second is not null && TryCollapse(node.Second, node, false, targetGroupId, ws));
    }

    private static (WorkspaceLayoutNode? Leaf, WorkspaceLayoutNode? Parent, bool IsFirst, int Depth) FindLeafByGroupId(
        WorkspaceLayoutNode? node,
        string groupId,
        WorkspaceLayoutNode? parent,
        bool isFirst,
        int depth)
    {
        if (node is null) return (null, null, false, depth);
        if (!node.IsSplit)
        {
            return string.Equals(node.TabGroup?.GroupId, groupId, StringComparison.OrdinalIgnoreCase)
                ? (node, parent, isFirst, depth)
                : (null, null, false, depth);
        }

        var left = FindLeafByGroupId(node.First, groupId, node, true, depth + 1);
        if (left.Leaf is not null) return left;
        return FindLeafByGroupId(node.Second, groupId, node, false, depth + 1);
    }

    private static WorkspaceLayoutNode? FindNodeById(WorkspaceLayoutNode? node, string nodeId)
    {
        if (node is null) return null;
        if (string.Equals(node.NodeId, nodeId, StringComparison.OrdinalIgnoreCase)) return node;
        return FindNodeById(node.First, nodeId) ?? FindNodeById(node.Second, nodeId);
    }

    private void Emit(string eventName, string outcome, IReadOnlyDictionary<string, string> meta)
    {
        _telemetry?.Emit("workspaces", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, eventName, outcome, metadata: meta);
    }

    private static string NewPaneId() => $"pane-{Guid.NewGuid():N}"[..13];
    private static string NewSessionId() => $"term-{Guid.NewGuid():N}"[..13];
}
