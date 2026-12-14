using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WorkCtlNext.Core;
using WorkCtlNext.Observability;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspace;
using WorkCtlNext.Workspaces;
using WorkCtlTerminal.Surfaces;
using WorkCtlTerminal.Workspaces;

namespace WorkCtlTerminal;

public partial class MainWindow
{
    private readonly string _windowId;
    private readonly bool _restoreSavedLayoutOnStartup;
    private readonly DynamicWorkspaceEngine _workspaceEngine;
    private readonly PaneRuntimeRegistry _paneRegistry;
    private readonly Dictionary<string, string> _lastActiveTerminalByWorkspace = new(StringComparer.OrdinalIgnoreCase);
    private TerminalPaneRuntime? _activeTerminalRuntime;
    private ContextMenu? _activeWorkspaceMenu;
    private bool _bypassWindowCloseConfirm;

    private TerminalCanvasControl? ActiveTerminalCanvas => _activeTerminalRuntime?.Canvas;
    private TerminalPaneRuntime? ActiveTerminal => _activeTerminalRuntime;

    private void InitializeWorkspaceViewport()
    {
        WorkspaceViewport.ResolvePaneRuntime = ResolveOrCreatePaneRuntime;
        WorkspaceViewport.PaneFocused += FocusPaneGroup;
        WorkspaceViewport.InternalTabSelected += SelectInternalTab;
        WorkspaceViewport.AddInternalTabRequested += AddInternalTabToGroup;
        WorkspaceViewport.SplitPaneRequested += (groupId, orientation) => SplitActivePane(orientation, WorkspacePaneType.Terminal, groupId);
        WorkspaceViewport.ClosePaneRequested += paneId => RequestClosePane(paneId);
        WorkspaceViewport.ToggleMaximizeRequested += groupId => ToggleMaximizePane(groupId);
        WorkspaceViewport.SplitRatioChanged += OnViewportSplitRatioChanged;
    }

    private void OnViewportSplitRatioChanged(string splitNodeId, double newRatio)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (_workspaceEngine.ResizeSplit(ws, splitNodeId, newRatio))
            StatusText.Text = $"Split ratio updated ({newRatio * 100:F0}% / {(1.0 - newRatio) * 100:F0}%).";
    }

    private void FocusActivePane()
    {
        if (_windowClosed || !IsActive || ConfirmDialogOverlay.Visibility == Visibility.Visible || _activeWorkspaceMenu?.IsOpen == true)
            return;

        IPaneRuntime? ResolveCurrentActiveRuntime()
        {
            WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
            if (ws is null) return null;
            PaneTabGroup? activeGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
                .FirstOrDefault(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
            WorkspacePaneDescriptor? activePane = activeGroup?.ActivePane;
            if (activePane is not null && _paneRegistry.TryGet(activePane.PaneId, out IPaneRuntime? rt))
                return rt;
            return null;
        }

        IPaneRuntime? current = ResolveCurrentActiveRuntime();
        if (current is not null)
        {
            current.FocusContent();
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (_windowClosed || !IsActive || ConfirmDialogOverlay.Visibility == Visibility.Visible || _activeWorkspaceMenu?.IsOpen == true)
                    return;
                ResolveCurrentActiveRuntime()?.FocusContent();
            }));
            return;
        }
        ActiveTerminalCanvas?.Focus();
    }

    private IPaneRuntime ResolveOrCreatePaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        if (_paneRegistry.TryGet(pane.PaneId, out IPaneRuntime? existing) && existing is not null)
            return existing;
        return pane.PaneType switch
        {
            WorkspacePaneType.Terminal => CreateTerminalPaneRuntime(ws, pane, _effectiveSettings.Startup.ResolveShellProfile()),
            WorkspacePaneType.Files => CreateFilesPaneRuntime(ws, pane),
            WorkspacePaneType.Projects => CreateProjectsPaneRuntime(ws, pane),
            _ => CreatePlaceholderSurfaceRuntime(ws, pane)
        };
    }

    private TerminalPaneRuntime CreateTerminalPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane, TerminalShellProfile profile)
    {
        int numericTabId = _paneRegistry.AllocateNumericTabId();
        string sessionId = !string.IsNullOrWhiteSpace(pane.SessionId) ? pane.SessionId : $"term-{Guid.NewGuid():N}"[..13];
        string? startDir = ResolvePaneDirectory(ws, pane);
        var buffer = new VtTerminalBuffer(120, 32, _effectiveSettings.Terminal.ScrollbackCapacity);
        var session = ConPtyTerminalSession.Start(profile, _config, startDir, 120, 32, onOutput: null, enableShellIntegration: profile != TerminalShellProfile.Cmd);

        var canvas = new TerminalCanvasControl
        {
            CopyOnSelect = _effectiveSettings.Terminal.CopyOnSelect,
            ConfirmMultilinePaste = _effectiveSettings.Terminal.ConfirmMultilinePaste,
            ConfirmPasteAsyncHandler = ShowDarkConfirmation
        };
        bool hc = _effectiveSettings.Appearance.Theme.Equals("HighContrast", StringComparison.OrdinalIgnoreCase);
        canvas.ApplyAppearance(_effectiveSettings.Appearance.FontFamily, _effectiveSettings.Appearance.FontSize, _effectiveSettings.Appearance.LineSpacingMultiplier, _effectiveSettings.Appearance.CursorShape, hc);
        canvas.Attach(buffer, session);

        string capturedWorkspaceId = ws.WorkspaceId;
        string capturedPaneId = pane.PaneId;

        var runtime = new TerminalPaneRuntime(
            capturedPaneId, capturedWorkspaceId, numericTabId, sessionId, profile, buffer, session, canvas,
            onExited: code => Dispatcher.BeginInvoke(() =>
            {
                if (_windowClosed || !_paneRegistry.TryGet(capturedPaneId, out _)) return;
                StatusText.Text = $"Terminal #{numericTabId} exited (code {code}).";
                RequestClosePane(capturedPaneId, bypassRunningConfirm: true);
            }),
            onStatus: msg => Dispatcher.BeginInvoke(() => { if (!_windowClosed) StatusText.Text = msg; }));

        _paneRegistry.Register(runtime);
        _workspaceEngine.UpdatePaneMetadata(ws, capturedPaneId, title: runtime.Label);
        return runtime;
    }

    private SurfacePaneRuntime CreateFilesPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        string capturedWorkspaceId = ws.WorkspaceId;
        string capturedPaneId = pane.PaneId;
        var filesControl = new FilesExplorerControl(_fileSystemService, _sharedWorkspaceContext, _telemetryLogger);
        filesControl.ConfigureHostCallbacks(
            getWorkspaceRoot: () => ResolveWorkspaceRootForPane(capturedWorkspaceId),
            getTerminalCwd: () => GetPreferredTerminalForWorkspace(capturedWorkspaceId)?.CurrentWorkingDirectory,
            getShowHiddenDefault: () => _effectiveSettings.Modules.FilesShowHidden,
            getDirsFirstDefault: () => _effectiveSettings.Modules.FilesDirectoriesFirst,
            getWorkspaceSettings: () => _effectiveSettings.Workspace);

        filesControl.DirectoryChanged += dir =>
        {
            WorkspaceTabState? targetWs = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, capturedWorkspaceId, StringComparison.OrdinalIgnoreCase));
            if (targetWs is not null)
                _workspaceEngine.UpdatePaneMetadata(targetWs, capturedPaneId, workingDirectory: dir);
        };
        filesControl.NavigateShellRequested += dir => NavigateWorkspaceTerminalToDirectory(capturedWorkspaceId, dir);
        filesControl.OpenTerminalHereRequested += dir => OpenTerminalPaneInWorkspace(capturedWorkspaceId, dir);
        filesControl.AskAssistantRequested += (q, path) => ToggleAssistantOverlay(q, path);
        filesControl.CopyTextRequested += SafeCopyToClipboard;
        filesControl.StatusMessageRequested += msg => { if (!_windowClosed) StatusText.Text = msg; };
        filesControl.InitializeDirectory(ResolvePaneDirectory(ws, pane) ?? _currentFileBrowserDir);

        var runtime = new SurfacePaneRuntime(capturedPaneId, capturedWorkspaceId, WorkspacePaneType.Files, filesControl, filesControl: filesControl);
        _paneRegistry.Register(runtime);
        return runtime;
    }

    private SurfacePaneRuntime CreateProjectsPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        string capturedWorkspaceId = ws.WorkspaceId;
        string capturedPaneId = pane.PaneId;
        var projectsControl = new ProjectsSurfaceControl(_sharedWorkspaceContext, _telemetryLogger)
        {
            ScopedProjectId = pane.ProjectId ?? ws.ProjectId,
            PropagateSelectionToSharedContext = false
        };
        projectsControl.ConfigureHostCallbacks(
            getWorkspaceSettings: () => _effectiveSettings.Workspace,
            getWorkspaceRoot: () => ResolveWorkspaceRootForPane(capturedWorkspaceId));

        projectsControl.ProjectSelected += proj =>
        {
            WorkspaceTabState? targetWs = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, capturedWorkspaceId, StringComparison.OrdinalIgnoreCase));
            if (targetWs is not null)
            {
                targetWs.ProjectId = proj.ProjectId;
                _workspaceEngine.UpdatePaneMetadata(targetWs, capturedPaneId, projectId: proj.ProjectId, workingDirectory: proj.RootPath);
            }
        };
        projectsControl.OpenInFilesRequested += dir => OpenDirectoryInWorkspaceFilesPane(capturedWorkspaceId, dir);
        projectsControl.NavigateShellRequested += dir => NavigateWorkspaceTerminalToDirectory(capturedWorkspaceId, dir);
        projectsControl.OpenTerminalHereRequested += dir => OpenTerminalPaneInWorkspace(capturedWorkspaceId, dir);
        projectsControl.AskAssistantRequested += (q, path) => ToggleAssistantOverlay(q, path);
        projectsControl.CopyTextRequested += SafeCopyToClipboard;
        projectsControl.StatusMessageRequested += msg => { if (!_windowClosed) StatusText.Text = msg; };
        _ = projectsControl.LoadContextAsync(forceRefresh: false);

        var runtime = new SurfacePaneRuntime(capturedPaneId, capturedWorkspaceId, WorkspacePaneType.Projects, projectsControl, projectsControl: projectsControl);
        _paneRegistry.Register(runtime);
        return runtime;
    }

    private SurfacePaneRuntime CreatePlaceholderSurfaceRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        var panel = new Border { Padding = new Thickness(16) };
        panel.SetResourceReference(Border.BackgroundProperty, "SurfacePanelBrush");
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var title = new TextBlock { Text = pane.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var sub = new TextBlock { Text = $"Workspace pane ({pane.PaneType}) \u00B7 lazy placeholder; no background process spawned.", FontSize = 11, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        stack.Children.Add(title);
        stack.Children.Add(sub);
        panel.Child = stack;
        var runtime = new SurfacePaneRuntime(pane.PaneId, ws.WorkspaceId, pane.PaneType, panel);
        _paneRegistry.Register(runtime);
        return runtime;
    }

    private string? ResolvePaneDirectory(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        if (!string.IsNullOrWhiteSpace(pane.WorkingDirectory) && Directory.Exists(pane.WorkingDirectory))
            return pane.WorkingDirectory;
        if (!string.IsNullOrWhiteSpace(ws.ProjectId))
        {
            ProjectCardModel? proj = _sharedWorkspaceContext.CurrentContext.Projects
                .FirstOrDefault(x => string.Equals(x.ProjectId, ws.ProjectId, StringComparison.OrdinalIgnoreCase));
            if (proj is not null && Directory.Exists(proj.RootPath))
                return proj.RootPath;
        }
        return _activeTerminalRuntime?.CurrentWorkingDirectory ?? _initialCwd ?? ResolveDefaultStartingDirectory();
    }

    private string ResolveWorkspaceRootForPane(string workspaceId)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is not null && !string.IsNullOrWhiteSpace(ws.ProjectId))
        {
            ProjectCardModel? proj = _sharedWorkspaceContext.CurrentContext.Projects
                .FirstOrDefault(x => string.Equals(x.ProjectId, ws.ProjectId, StringComparison.OrdinalIgnoreCase));
            if (proj is not null && Directory.Exists(proj.RootPath))
                return proj.RootPath;
        }
        return Directory.Exists(_config.WorkspaceRoot) ? _config.WorkspaceRoot : _currentFileBrowserDir;
    }

    private TerminalPaneRuntime? GetPreferredTerminalForWorkspace(string workspaceId)
    {
        if (_lastActiveTerminalByWorkspace.TryGetValue(workspaceId, out string? lastPaneId))
        {
            TerminalPaneRuntime? rt = _paneRegistry.GetTerminal(lastPaneId);
            if (rt is not null && !rt.Session.HasExited) return rt;
        }
        return _paneRegistry.GetTerminalsInWorkspace(workspaceId).FirstOrDefault(t => !t.Session.HasExited);
    }

    private void NavigateWorkspaceTerminalToDirectory(string workspaceId, string dirPath)
    {
        TerminalPaneRuntime? target = GetPreferredTerminalForWorkspace(workspaceId);
        if (target is null)
        {
            StatusText.Text = "Navigation unavailable: no active terminal pane in this workspace.";
            return;
        }
        NavigateTerminalRuntimeToDirectory(target, dirPath);
    }

    private void OpenDirectoryInWorkspaceFilesPane(string workspaceId, string dirPath)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null) return;
        foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
        {
            WorkspacePaneDescriptor? existingFiles = group.Tabs.FirstOrDefault(t => t.PaneType == WorkspacePaneType.Files);
            if (existingFiles is not null)
            {
                _workspaceEngine.SwitchInternalTab(ws, group.GroupId, existingFiles.PaneId);
                SyncActiveWorkspaceView(focusActivePane: true);
                _paneRegistry.GetSurface(existingFiles.PaneId)?.FilesControl?.NavigateTo(dirPath, pushHistory: true);
                return;
            }
        }
        WorkspaceOperationResult res = _workspaceEngine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.Files, workingDirectory: dirPath);
        if (res.Succeeded) SyncActiveWorkspaceView(focusActivePane: true);
        else StatusText.Text = res.Message ?? "Could not open Files pane.";
    }

    private void OpenTerminalPaneInWorkspace(string workspaceId, string dirPath)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null) { OpenNewTab(_effectiveSettings.Startup.ResolveShellProfile(), dirPath); return; }
        WorkspaceOperationResult res = _workspaceEngine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.Terminal, workingDirectory: dirPath);
        if (res.Succeeded) { SyncActiveWorkspaceView(focusActivePane: true); StatusText.Text = $"Opened terminal pane in {dirPath}"; }
        else OpenNewTab(_effectiveSettings.Startup.ResolveShellProfile(), dirPath);
    }

    private void OpenNewTab(TerminalShellProfile profile, string? cwd = null)
    {
        string? startDir = cwd ?? _activeTerminalRuntime?.CurrentWorkingDirectory ?? _initialCwd ?? ResolveDefaultStartingDirectory();
        WorkspaceTabState ws = _workspaceEngine.CreateWorkspaceTab(
            name: profile switch { TerminalShellProfile.PowerShell => "PS7", TerminalShellProfile.WindowsPowerShell => "WinPS", _ => "CMD" },
            initialPaneType: WorkspacePaneType.Terminal,
            workingDirectory: startDir);
        WorkspacePaneDescriptor? pane = ws.Root.TabGroup?.ActivePane;
        if (pane is not null)
        {
            TerminalPaneRuntime runtime = CreateTerminalPaneRuntime(ws, pane, profile);
            ws.Name = runtime.Label;
            SetActiveTerminalRuntime(ws.WorkspaceId, runtime);
        }
        SyncActiveWorkspaceView(focusActivePane: true);
    }

    private void OpenPresetWorkspace(WorkspacePresetKind preset, string? projectId = null, string? cwd = null)
    {
        string? startDir = cwd ?? _activeTerminalRuntime?.CurrentWorkingDirectory ?? _initialCwd ?? ResolveDefaultStartingDirectory();
        _workspaceEngine.CreatePresetWorkspace(preset, projectId: projectId, workingDirectory: startDir);
        SyncActiveWorkspaceView(focusActivePane: true);
        StatusText.Text = $"Opened {preset} workspace.";
    }

    private void OpenCodingWorkspacePreset()
    {
        string? startDir = _activeTerminalRuntime?.CurrentWorkingDirectory ?? _initialCwd ?? ResolveDefaultStartingDirectory();
        _workspaceEngine.CreateCodingWorkspacePreset(workingDirectory: startDir);
        SyncActiveWorkspaceView(focusActivePane: true);
        StatusText.Text = "Opened Coding 4-Pane workspace preset.";
    }

    private void DuplicateActiveWorkspaceLayout()
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        WorkspaceTabState? copy = _workspaceEngine.DuplicateWorkspaceLayout(ws.WorkspaceId);
        if (copy is not null)
        {
            SyncActiveWorkspaceView(focusActivePane: true);
            StatusText.Text = $"Duplicated layout structure as '{copy.Name}' (fresh sessions, no commands replayed).";
        }
    }

    private void SplitActivePane(SplitOrientation orientation, WorkspacePaneType paneType = WorkspacePaneType.Terminal, string? groupId = null)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (!string.IsNullOrWhiteSpace(groupId)) ws.ActiveGroupId = groupId;
        WorkspaceOperationResult res = _workspaceEngine.SplitActiveGroup(ws, orientation, paneType, workingDirectory: _activeTerminalRuntime?.CurrentWorkingDirectory ?? ResolveDefaultStartingDirectory());
        if (!res.Succeeded) { StatusText.Text = res.Message ?? "Cannot split workspace further."; return; }
        SyncActiveWorkspaceView(focusActivePane: true);
        StatusText.Text = $"Split pane {(orientation == SplitOrientation.Vertical ? "right" : "down")} ({paneType}).";
    }

    private void AddInternalTabToGroup(string groupId, WorkspacePaneType paneType)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        WorkspaceOperationResult res = _workspaceEngine.AddInternalTab(ws, groupId, paneType, workingDirectory: _activeTerminalRuntime?.CurrentWorkingDirectory ?? ResolveDefaultStartingDirectory());
        if (!res.Succeeded) { StatusText.Text = res.Message ?? "Cannot add internal tab."; return; }
        SyncActiveWorkspaceView(focusActivePane: true);
        StatusText.Text = $"Added {paneType} internal tab.";
    }

    private void SelectInternalTab(string groupId, string paneId)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (_workspaceEngine.SwitchInternalTab(ws, groupId, paneId).Succeeded)
            SyncActiveWorkspaceView(focusActivePane: true);
    }

    private void CycleInternalTab(int delta)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (_workspaceEngine.SwitchInternalTabRelative(ws, ws.ActiveGroupId, delta).Succeeded)
            SyncActiveWorkspaceView(focusActivePane: true);
    }

    private void FocusPaneGroup(string groupId)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null || string.Equals(ws.ActiveGroupId, groupId, StringComparison.OrdinalIgnoreCase)) return;
        ws.ActiveGroupId = groupId;
        SyncActiveWorkspaceView(focusActivePane: false);
    }

    private void FocusPaneDirection(string direction)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (_workspaceEngine.FocusDirection(ws, direction).Succeeded)
            SyncActiveWorkspaceView(focusActivePane: true);
    }

    private void ToggleMaximizePane(string? groupId = null)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (!string.IsNullOrWhiteSpace(groupId)) ws.ActiveGroupId = groupId;
        WorkspaceOperationResult res = _workspaceEngine.ToggleMaximizeActivePane(ws);
        if (res.Succeeded) { SyncActiveWorkspaceView(focusActivePane: true); StatusText.Text = res.Message ?? "Toggled pane maximize."; }
    }

    private void EqualizeActiveWorkspaceSplits()
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        _workspaceEngine.EqualizeSplits(ws);
        WorkspaceViewport.ForceResetStructureCache();
        SyncActiveWorkspaceView(focusActivePane: false);
        StatusText.Text = "Equalized workspace split ratios.";
    }

    private void RequestCloseActivePane()
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        PaneTabGroup? activeGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .FirstOrDefault(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
        if (activeGroup?.ActivePane is { } pane)
            RequestClosePane(pane.PaneId);
    }

    private void RequestClosePane(string paneId, bool bypassRunningConfirm = false)
    {
        WorkspaceTabState? ws = null;
        if (_paneRegistry.TryGet(paneId, out IPaneRuntime? paneRt) && paneRt is not null)
            ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, paneRt.WorkspaceId, StringComparison.OrdinalIgnoreCase));
        ws ??= _workspaceEngine.Workspaces.FirstOrDefault(w => _workspaceEngine.FindPaneById(w, paneId).Pane is not null);
        ws ??= _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        bool isActiveWorkspace = string.Equals(ws.WorkspaceId, _workspaceEngine.ActiveWorkspaceId, StringComparison.OrdinalIgnoreCase);

        if (!bypassRunningConfirm && _effectiveSettings.Startup.ConfirmCloseRunningTab &&
            _paneRegistry.GetTerminal(paneId) is { } termRuntime && !termRuntime.Session.HasExited)
        {
            if (EvaluateTerminalRuntime(termRuntime).ShouldConfirmTabClose)
            {
                string capturedPaneId = paneId;
                _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "pane.close_confirm_prompted", "prompted");
                ShowDarkConfirmation(
                    "Confirm Close Running Pane",
                    $"{termRuntime.Label} appears to have a running command or active child process.\n\nClose this pane anyway?",
                    "Close Pane",
                    () => RequestClosePane(capturedPaneId, bypassRunningConfirm: true));
                return;
            }
        }

        (bool closed, WorkspacePaneDescriptor? removed, _) = _workspaceEngine.ClosePane(ws, paneId);
        if (!closed) return;
        _paneRegistry.DisposePane(paneId);
        if (removed is not null && string.Equals(_activeTerminalRuntime?.PaneId, removed.PaneId, StringComparison.OrdinalIgnoreCase))
            _activeTerminalRuntime = null;

        _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "pane.closed", "ok");
        if (_workspaceEngine.Workspaces.Count == 0) { _bypassWindowCloseConfirm = true; Close(); return; }
        if (isActiveWorkspace)
            SyncActiveWorkspaceView(focusActivePane: true);
        else
            RebuildTabStrip();
    }

    private void RequestCloseWorkspace(string workspaceId, bool bypassRunningConfirm = false)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null) return;

        if (!bypassRunningConfirm && _effectiveSettings.Startup.ConfirmCloseRunningTab)
        {
            List<TerminalPaneRuntime> busy = _paneRegistry.GetTerminalsInWorkspace(workspaceId)
                .Where(t => !t.Session.HasExited && EvaluateTerminalRuntime(t).ShouldConfirmTabClose).ToList();
            if (busy.Count > 0)
            {
                string capturedWsId = workspaceId;
                string names = string.Join(", ", busy.Select(t => t.Label));
                ShowDarkConfirmation(
                    "Confirm Close Running Workspace",
                    $"Workspace '{ws.Name}' has {busy.Count} active terminal session(s) ({names}).\n\nClose this workspace and terminate its sessions?",
                    "Close Workspace",
                    () => RequestCloseWorkspace(capturedWsId, bypassRunningConfirm: true));
                return;
            }
        }

        _workspaceEngine.CloseWorkspace(workspaceId);
        _paneRegistry.DisposeWorkspace(workspaceId);
        _lastActiveTerminalByWorkspace.Remove(workspaceId);
        if (_activeTerminalRuntime is not null && string.Equals(_activeTerminalRuntime.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
            _activeTerminalRuntime = null;

        if (_workspaceEngine.Workspaces.Count == 0) { _bypassWindowCloseConfirm = true; Close(); return; }
        SyncActiveWorkspaceView(focusActivePane: true);
    }

    private void ActivateWorkspace(string workspaceId)
    {
        if (!_workspaceEngine.SelectWorkspace(workspaceId)) return;
        SyncActiveWorkspaceView(focusActivePane: true);
    }

    private void SyncActiveWorkspaceView(bool focusActivePane)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        WorkspaceViewport.SyncFromWorkspace(ws, focusActivePane: false);

        if (ws is not null)
        {
            PaneTabGroup? activeGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
                .FirstOrDefault(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
            if (activeGroup?.ActivePane is { } activePane && _paneRegistry.GetTerminal(activePane.PaneId) is { } termRt)
                SetActiveTerminalRuntime(ws.WorkspaceId, termRt);
            else
                _activeTerminalRuntime = GetPreferredTerminalForWorkspace(ws.WorkspaceId);
        }
        else _activeTerminalRuntime = null;

        RebuildTabStrip();
        if (_activeTerminalRuntime is not null) UpdateProfileFooter(_activeTerminalRuntime);
        else TxtProfileInfo.Text = ws is not null ? $"{ws.Name} · Surface" : "No Workspace";
        RevalidateAssistantInsertUi();
        if (focusActivePane)
            FocusActivePane();
    }

    private void SetActiveTerminalRuntime(string workspaceId, TerminalPaneRuntime runtime)
    {
        _activeTerminalRuntime = runtime;
        _lastActiveTerminalByWorkspace[workspaceId] = runtime.PaneId;
        runtime.Dirty = true;
        Title = $"{runtime.Buffer.WindowTitle} \u00B7 {runtime.Label}";
    }

    private void SaveWorkspaceLayoutsToSettings(bool silent = false)
    {
        if (_workspaceEngine.Workspaces.Count == 0) return;
        WorkCtlSettings draft = _effectiveSettings.Clone();
        draft.Layout.PersistLayoutMetadata = true;
        draft.Layout.RestoreLayoutOnStartup = true;
        draft.Layout.SavedWorkspaces = _workspaceEngine.Workspaces.Select(w => _workspaceEngine.ExportMetadata(w)).ToList();
        int activeIdx = 0;
        for (int i = 0; i < _workspaceEngine.Workspaces.Count; i++)
        {
            if (string.Equals(_workspaceEngine.Workspaces[i].WorkspaceId, _workspaceEngine.ActiveWorkspaceId, StringComparison.OrdinalIgnoreCase))
            { activeIdx = i; break; }
        }
        draft.Layout.ActiveWorkspaceIndex = activeIdx;

        SettingsSaveResult save = _settingsStore.Save(draft, _loadedSettingsRevision, forceOverwrite: false);
        if (save.ConflictDetected)
        {
            SettingsLoadResult fresh = _settingsStore.Load();
            WorkCtlSettings merged = fresh.Settings.Clone();
            merged.Layout.PersistLayoutMetadata = true;
            merged.Layout.RestoreLayoutOnStartup = true;
            merged.Layout.SavedWorkspaces = draft.Layout.SavedWorkspaces;
            merged.Layout.ActiveWorkspaceIndex = draft.Layout.ActiveWorkspaceIndex;
            save = _settingsStore.Save(merged, fresh.Settings.Revision, forceOverwrite: false);
            if (save.Succeeded) { _effectiveSettings = merged; _loadedSettingsRevision = save.SavedRevision; }
        }
        else if (save.Succeeded) { _effectiveSettings = draft; _loadedSettingsRevision = save.SavedRevision; }

        if (!silent)
            StatusText.Text = save.Succeeded
                ? $"Saved {_workspaceEngine.Workspaces.Count} workspace layout(s) (rev {save.SavedRevision}; commands are never replayed)."
                : $"Could not save workspace layout: {save.ErrorMessage}";
    }

    private bool TryRestoreSavedLayoutsOnStartup()
    {
        if (!_restoreSavedLayoutOnStartup || !_effectiveSettings.Layout.RestoreLayoutOnStartup || _effectiveSettings.Layout.SavedWorkspaces is not { Count: > 0 })
            return false;

        int restoredCount = 0, fallbackCount = 0;
        foreach (PersistedWorkspaceLayout persisted in _effectiveSettings.Layout.SavedWorkspaces.Take(12))
        {
            (_, bool usedFallback, _) = _workspaceEngine.RestoreFromPersistedMetadata(persisted);
            restoredCount++;
            if (usedFallback) fallbackCount++;
        }
        if (restoredCount == 0) return false;

        int targetIdx = Math.Clamp(_effectiveSettings.Layout.ActiveWorkspaceIndex, 0, _workspaceEngine.Workspaces.Count - 1);
        _workspaceEngine.SelectWorkspace(_workspaceEngine.Workspaces[targetIdx].WorkspaceId);
        SyncActiveWorkspaceView(focusActivePane: true);
        StatusText.Text = fallbackCount > 0
            ? $"Restored {restoredCount} workspace(s) ({fallbackCount} recovered with safe single-pane fallback)."
            : $"Restored {restoredCount} saved workspace layout(s) with fresh sessions.";
        return true;
    }

    private void OnOpenWorkspaceMenu(object sender, RoutedEventArgs e) => OpenWorkspacePresetMenu();

    private void OpenWorkspacePresetMenu()
    {
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "SurfacePanelBrush");
        menu.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        menu.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");

        void AddItem(string header, Action action, string? automationName = null)
        {
            var mi = new MenuItem { Header = header };
            AutomationProperties.SetName(mi, automationName ?? header);
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }

        AddItem("Preset: Default Terminal", () => OpenPresetWorkspace(WorkspacePresetKind.DefaultTerminal));
        AddItem("Preset: Dual Terminal", () => OpenPresetWorkspace(WorkspacePresetKind.DualTerminal));
        AddItem("Preset: Development", () => OpenPresetWorkspace(WorkspacePresetKind.Development));
        AddItem("Preset: Project Workspace", () => OpenPresetWorkspace(WorkspacePresetKind.ProjectWorkspace));
        menu.Items.Add(new Separator());
        AddItem("Split Pane Right (Alt+Shift+V)", () => SplitActivePane(SplitOrientation.Vertical), "Split Pane Right");
        AddItem("Split Pane Down (Alt+Shift+H)", () => SplitActivePane(SplitOrientation.Horizontal), "Split Pane Down");
        AddItem("Add Files Pane", () => SplitActivePane(SplitOrientation.Vertical, WorkspacePaneType.Files));
        AddItem("Add Projects Pane", () => SplitActivePane(SplitOrientation.Vertical, WorkspacePaneType.Projects));
        AddItem("Equalize Splits (Alt+Shift+B)", EqualizeActiveWorkspaceSplits, "Equalize Splits");
        menu.Items.Add(new Separator());
        AddItem("Duplicate Workspace Layout", DuplicateActiveWorkspaceLayout);
        AddItem("Save Workspace Layout", () => SaveWorkspaceLayoutsToSettings(silent: false));
        AddItem("New Window (Alt+Shift+N)", OpenNewIndependentWindow, "New Window");

        menu.PlacementTarget = BtnWorkspaceMenu;
        menu.Placement = PlacementMode.Bottom;
        _activeWorkspaceMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWorkspaceMenu, menu))
                _activeWorkspaceMenu = null;
            FocusActivePane();
        };
        menu.IsOpen = true;
    }

    private void OpenNewIndependentWindow()
    {
        if (Application.Current is App app)
        {
            app.OpenNewWindow(_effectiveSettings.Startup.ResolveShellProfile(), ResolveDefaultStartingDirectory(), restoreSavedLayout: false);
            StatusText.Text = "Opened new independent WorkCtl window.";
        }
    }

    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_bypassWindowCloseConfirm || _windowClosed || !_effectiveSettings.Startup.ConfirmCloseRunningTab)
            return;

        List<TerminalPaneRuntime> busy = _paneRegistry.GetAllTerminals()
            .Where(t => !t.Session.HasExited && EvaluateTerminalRuntime(t).ShouldConfirmTabClose).ToList();
        if (busy.Count == 0) return;

        e.Cancel = true;
        string names = string.Join(", ", busy.Select(t => t.Label));
        ShowDarkConfirmation(
            "Confirm Close Window",
            $"This window has {busy.Count} running terminal session(s) ({names}).\n\nClose this window anyway?",
            "Close Window",
            () => { _bypassWindowCloseConfirm = true; Close(); });
    }
}
