using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Observability;
using WorkCtlNext.ShellIntegration;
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
    private readonly NamedLayoutRevisionTracker _namedLayoutRevisionTracker = new();
    private TerminalPaneRuntime? _activeTerminalRuntime;
    private ContextMenu? _activeWorkspaceMenu;
    private bool _bypassWindowCloseConfirm;
    private bool _isCommittingTabMove;

    private TerminalCanvasControl? ActiveTerminalCanvas => _activeTerminalRuntime?.Canvas;
    private TerminalPaneRuntime? ActiveTerminal => _activeTerminalRuntime;

    private void InitializeWorkspaceViewport()
    {
        WorkspaceViewport.ResolvePaneRuntime = ResolveOrCreatePaneRuntime;
        WorkspaceViewport.LookupPaneRuntime = paneId => _paneRegistry.TryGet(paneId, out IPaneRuntime? rt) ? rt : null;
        WorkspaceViewport.PaneFocused += FocusPaneGroup;
        WorkspaceViewport.InternalTabSelected += SelectInternalTab;
        WorkspaceViewport.AddInternalTabRequested += AddInternalTabToGroup;
        WorkspaceViewport.SplitPaneRequested += (groupId, orientation) => SplitActivePane(orientation, WorkspacePaneType.Terminal, groupId);
        WorkspaceViewport.ClosePaneRequested += paneId => RequestClosePane(paneId);
        WorkspaceViewport.ToggleMaximizeRequested += groupId => ToggleMaximizePane(groupId);
        WorkspaceViewport.SplitRatioChanged += OnViewportSplitRatioChanged;
        WorkspaceViewport.SplitEqualizeRequested += OnViewportSplitEqualizeRequested;
        WorkspaceViewport.TabMoveRequested += OnWorkspaceTabMoveRequested;
        WorkspaceViewport.TabMoveRelativeRequested += OnWorkspaceTabMoveRelativeRequested;
        WorkspaceViewport.TabRenameRequested += OnWorkspaceTabRenameRequested;
        WorkspaceViewport.TabDuplicateTerminalRequested += DuplicateTerminalTab;
        WorkspaceViewport.TabCopyCwdRequested += CopyTabWorkingDirectory;
        WorkspaceViewport.TabPinToggleRequested += OnWorkspaceTabPinToggleRequested;
        WorkspaceViewport.TabBulkCloseRequested += RequestBulkCloseTabs;
    }

    private void OnWorkspaceTabRenameRequested(string paneId, string newTitle)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (_workspaceEngine.RenamePane(ws, paneId, newTitle))
        {
            SyncActiveWorkspaceView(focusActivePane: false);
            StatusText.Text = $"Renamed tab to '{newTitle}'.";
        }
    }

    private void OnWorkspaceTabPinToggleRequested(string paneId, bool pinned)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (_workspaceEngine.SetPanePinned(ws, paneId, pinned))
        {
            SyncActiveWorkspaceView(focusActivePane: false);
            StatusText.Text = pinned ? "Pinned tab (protected from bulk close)." : "Unpinned tab.";
        }
    }

    private void DuplicateTerminalTab(string paneId)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        (PaneTabGroup? grp, WorkspacePaneDescriptor? tab) = _workspaceEngine.FindPaneById(ws, paneId);
        if (grp is null || tab is null || tab.PaneType != WorkspacePaneType.Terminal)
            return;

        string? cwd = _paneRegistry.GetTerminal(paneId)?.CurrentWorkingDirectory ?? tab.WorkingDirectory ?? ResolveDefaultStartingDirectory();
        WorkspaceOperationResult res = _workspaceEngine.AddInternalTab(ws, grp.GroupId, WorkspacePaneType.Terminal, workingDirectory: cwd);
        if (res.Succeeded)
        {
            SyncActiveWorkspaceView(focusActivePane: true);
            StatusText.Text = $"Opened fresh terminal in '{cwd}'.";
        }
        else
        {
            StatusText.Text = res.Message ?? "Cannot duplicate terminal tab.";
        }
    }

    private void CopyTabWorkingDirectory(string paneId)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        string? cwd = _paneRegistry.GetTerminal(paneId)?.CurrentWorkingDirectory
            ?? _workspaceEngine.FindPaneById(ws, paneId).Pane?.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(cwd))
        {
            StatusText.Text = "Working directory is not established for this tab.";
            return;
        }
        try
        {
            Clipboard.SetText(cwd);
            StatusText.Text = $"Copied working directory: {cwd}";
        }
        catch
        {
            StatusText.Text = "Could not copy working directory to clipboard.";
        }
    }

    private void RequestBulkCloseWorkspaces(string targetWorkspaceId, BulkCloseScope scope, bool bypassConfirm = false)
    {
        IReadOnlyList<WorkspaceTabState> targets = _workspaceEngine.GetWorkspaceBulkCloseTargets(targetWorkspaceId, scope);
        if (targets.Count == 0)
        {
            StatusText.Text = "No unpinned workspaces match this close action.";
            return;
        }

        if (!bypassConfirm && (_effectiveSettings.Startup.ConfirmCloseActiveEditor || _effectiveSettings.Startup.ConfirmCloseRunningTab))
        {
            var protectedNames = new List<string>();
            int editorCount = 0;
            foreach (WorkspaceTabState ws in targets)
            {
                List<TerminalPaneRuntime> liveTerms = _paneRegistry.GetTerminalsInWorkspace(ws.WorkspaceId)
                    .Where(t => !t.Session.HasExited)
                    .ToList();
                List<ExistingEditorPaneState> liveEditors = liveTerms
                    .Where(t => t.IsEditor)
                    .Select(t => new ExistingEditorPaneState(t.PaneId, t.Session.EditorTargetFilePath, ws.ProjectRootPath, HasUnsavedChanges: false, BufferState: EditorBufferState.Unknown))
                    .ToList();
                EditorCloseDecision edDec = EditorCloseSafeguard.EvaluateClose(
                    liveEditors,
                    confirmCloseActiveEditor: _effectiveSettings.Startup.ConfirmCloseActiveEditor,
                    confirmCloseRunningTab: _effectiveSettings.Startup.ConfirmCloseRunningTab);
                if (edDec.RequiresConfirmation)
                    editorCount += liveEditors.Count;

                bool hasBusy = liveTerms.Any(t =>
                    (t.IsEditor && edDec.RequiresConfirmation) ||
                    (!t.IsEditor && _effectiveSettings.Startup.ConfirmCloseRunningTab && EvaluateTerminalRuntime(t).ShouldConfirmTabClose));
                if (hasBusy)
                    protectedNames.Add(ws.DisplayName);
            }

            if (protectedNames.Count > 0)
            {
                string detail = editorCount > 0
                    ? $"Closing {targets.Count} workspace(s) includes {editorCount} active Neovim editor pane(s) (unsaved state unverified without RPC) and active sessions in: {string.Join(", ", protectedNames)}.\n\nNo workspaces have been closed yet. Close all {targets.Count} unpinned workspace(s)?"
                    : $"Closing {targets.Count} workspace(s) includes active terminal sessions in: {string.Join(", ", protectedNames)}.\n\nNo workspaces have been closed yet. Close all {targets.Count} unpinned workspace(s)?";
                ShowDarkConfirmation(
                    "Confirm Close Multiple Workspaces",
                    detail,
                    $"Close {targets.Count} Workspaces",
                    () => ExecuteBulkCloseWorkspacesSnapshot(targets.Select(w => w.WorkspaceId).ToList()));
                return;
            }
        }

        ExecuteBulkCloseWorkspacesSnapshot(targets.Select(w => w.WorkspaceId).ToList());
    }

    private void ExecuteBulkCloseWorkspacesSnapshot(IReadOnlyList<string> workspaceIds)
    {
        foreach (string wsId in workspaceIds)
        {
            RequestCloseWorkspace(wsId, bypassRunningConfirm: true);
        }
    }

    private void RequestBulkCloseTabs(string groupId, string targetPaneId, BulkCloseScope scope)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;

        IReadOnlyList<WorkspacePaneDescriptor> targets = DynamicWorkspaceEngine.GetTabBulkCloseTargets(ws, groupId, targetPaneId, scope);
        if (targets.Count == 0)
        {
            StatusText.Text = "No unpinned tabs match this close action.";
            return;
        }

        if (_effectiveSettings.Startup.ConfirmCloseActiveEditor || _effectiveSettings.Startup.ConfirmCloseRunningTab)
        {
            var protectedNames = new List<string>();
            int editorCount = 0;
            foreach (WorkspacePaneDescriptor tab in targets)
            {
                if (_paneRegistry.GetTerminal(tab.PaneId) is not { } termRt || termRt.Session.HasExited)
                    continue;
                if (termRt.IsEditor)
                {
                    EditorCloseDecision edDec = EditorCloseSafeguard.EvaluateClose(
                        [new ExistingEditorPaneState(termRt.PaneId, termRt.Session.EditorTargetFilePath, ws.ProjectRootPath, HasUnsavedChanges: false, BufferState: EditorBufferState.Unknown)],
                        confirmCloseActiveEditor: _effectiveSettings.Startup.ConfirmCloseActiveEditor,
                        confirmCloseRunningTab: _effectiveSettings.Startup.ConfirmCloseRunningTab);
                    if (edDec.RequiresConfirmation)
                    {
                        editorCount++;
                        protectedNames.Add(tab.DisplayTitle);
                    }
                }
                else if (_effectiveSettings.Startup.ConfirmCloseRunningTab && EvaluateTerminalRuntime(termRt).ShouldConfirmTabClose)
                {
                    protectedNames.Add(tab.DisplayTitle);
                }
            }

            if (protectedNames.Count > 0)
            {
                string detail = editorCount > 0
                    ? $"Closing {targets.Count} tab(s) includes {editorCount} active Neovim editor pane(s) (unsaved state unverified without RPC) and active tabs: {string.Join(", ", protectedNames)}.\n\nNo tabs have been closed yet. Close all {targets.Count} unpinned tab(s)?"
                    : $"Closing {targets.Count} tab(s) includes active terminal sessions: {string.Join(", ", protectedNames)}.\n\nNo tabs have been closed yet. Close all {targets.Count} unpinned tab(s)?";
                List<string> snapshotIds = targets.Select(t => t.PaneId).ToList();
                ShowDarkConfirmation(
                    "Confirm Close Multiple Tabs",
                    detail,
                    $"Close {snapshotIds.Count} Tabs",
                    () => ExecuteBulkCloseTabsSnapshot(snapshotIds));
                return;
            }
        }

        ExecuteBulkCloseTabsSnapshot(targets.Select(t => t.PaneId).ToList());
    }

    private void ExecuteBulkCloseTabsSnapshot(IReadOnlyList<string> paneIds)
    {
        foreach (string pId in paneIds)
        {
            RequestClosePane(pId, bypassRunningConfirm: true);
        }
    }

    private void OnWorkspaceTabMoveRequested(string paneId, string targetGroupId, TabDropZone dropZone, int? insertIndex)
    {
        if (_isCommittingTabMove || _windowClosed)
            return;

        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null)
            return;

        _isCommittingTabMove = true;
        try
        {
            WorkspaceOperationResult res = _workspaceEngine.MoveTab(ws, paneId, targetGroupId, dropZone, insertIndex);
            if (res.Succeeded)
            {
                WorkspaceViewport.ForceResetStructureCache();
                SyncActiveWorkspaceView(focusActivePane: true);
                StatusText.Text = res.Message ?? "Moved tab.";
            }
            else if (!string.IsNullOrWhiteSpace(res.Message))
            {
                StatusText.Text = res.Message;
            }
        }
        finally
        {
            _isCommittingTabMove = false;
        }
    }

    private void OnWorkspaceTabMoveRelativeRequested(string paneId, int delta)
    {
        if (_isCommittingTabMove || _windowClosed)
            return;

        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null)
            return;

        _isCommittingTabMove = true;
        try
        {
            WorkspaceOperationResult res = _workspaceEngine.MoveTabToRelativeGroup(ws, paneId, delta);
            if (res.Succeeded)
            {
                WorkspaceViewport.ForceResetStructureCache();
                SyncActiveWorkspaceView(focusActivePane: true);
                StatusText.Text = res.Message ?? "Moved tab to adjacent pane.";
            }
            else if (!string.IsNullOrWhiteSpace(res.Message))
            {
                StatusText.Text = res.Message;
            }
        }
        finally
        {
            _isCommittingTabMove = false;
        }
    }

    private void OnViewportSplitRatioChanged(string splitNodeId, double newRatio)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (_workspaceEngine.ResizeSplit(ws, splitNodeId, newRatio))
            StatusText.Text = $"Split ratio updated ({newRatio * 100:F0}% / {(1.0 - newRatio) * 100:F0}%).";
    }

    private void OnViewportSplitEqualizeRequested(string splitNodeId)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        if (_workspaceEngine.ResizeSplit(ws, splitNodeId, 0.5))
        {
            WorkspaceViewport.ForceResetStructureCache();
            SyncActiveWorkspaceView(focusActivePane: false);
            StatusText.Text = "Equalized split ratio (50% / 50%).";
        }
    }

    private void ResizeActiveWorkspaceSplit(string direction)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        double axisPx = (direction.Equals("left", StringComparison.OrdinalIgnoreCase) || direction.Equals("right", StringComparison.OrdinalIgnoreCase))
            ? WorkspaceViewport.ActualWidth
            : WorkspaceViewport.ActualHeight;
        WorkspaceOperationResult res = _workspaceEngine.ResizeActiveSplit(ws, direction, containerAxisPx: axisPx, stepDelta: 0.05);
        if (res.Succeeded)
        {
            WorkspaceViewport.ForceResetStructureCache();
            SyncActiveWorkspaceView(focusActivePane: false);
            StatusText.Text = res.Message ?? $"Resized active split ({direction}).";
        }
        else if (!string.IsNullOrWhiteSpace(res.Message))
        {
            StatusText.Text = res.Message;
        }
    }

    private void FocusActivePane()
    {
        if (_windowClosed || !IsActive || ConfirmDialogOverlay.Visibility == Visibility.Visible ||
            _activeWorkspaceMenu?.IsOpen == true || WorkspaceViewport.IsAddTabMenuOpen)
            return;

        _focusReleasedToChrome = false;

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
                if (_windowClosed || !IsActive || ConfirmDialogOverlay.Visibility == Visibility.Visible ||
                    _activeWorkspaceMenu?.IsOpen == true || WorkspaceViewport.IsAddTabMenuOpen)
                    return;
                ResolveCurrentActiveRuntime()?.FocusContent();
            }));
            return;
        }
        ActiveTerminalCanvas?.Focus();
    }

    private static TerminalShellProfile ParseSavedShellProfile(string? profileId, TerminalShellProfile fallback)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return fallback;
        return profileId.Trim().ToLowerInvariant() switch
        {
            "powershell" or "powershell7" or "pwsh" or "ps7" => TerminalShellProfile.PowerShell,
            "windowspowershell" or "winps" => TerminalShellProfile.WindowsPowerShell,
            "cmd" => TerminalShellProfile.Cmd,
            _ => fallback
        };
    }

    private IPaneRuntime ResolveOrCreatePaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        if (_paneRegistry.TryGet(pane.PaneId, out IPaneRuntime? existing)
            && existing is not null
            && string.Equals(existing.WorkspaceId, ws.WorkspaceId, StringComparison.OrdinalIgnoreCase))
        {
            return existing;
        }
        return pane.PaneType switch
        {
            WorkspacePaneType.Terminal => ResolveOrRecoverTerminalPaneRuntime(ws, pane),
            WorkspacePaneType.Editor => CreateEditorPaneRuntime(ws, pane),
            WorkspacePaneType.Files => CreateFilesPaneRuntime(ws, pane),
            WorkspacePaneType.Projects => CreateProjectsPaneRuntime(ws, pane),
            WorkspacePaneType.VisualPreview => CreateVisualPreviewPaneRuntime(ws, pane),
            WorkspacePaneType.Verification => CreateVerificationPaneRuntime(ws, pane),
            WorkspacePaneType.DevelopmentServices => CreateDevelopmentServicesPaneRuntime(ws, pane),
            _ => CreatePlaceholderSurfaceRuntime(ws, pane)
        };
    }

    private IPaneRuntime ResolveOrRecoverTerminalPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        TerminalShellProfile defaultProfile = _effectiveSettings.Startup.ResolveShellProfile();
        TerminalShellProfile requestedProfile = ParseSavedShellProfile(pane.ShellProfileId, defaultProfile);

        ConPtyTerminalSession.ShellProfileResolutionResult shellRes = ConPtyTerminalSession.TryResolveShellProfile(
            requestedProfile,
            _config,
            pane.ShellExecutable,
            allowSilentFallback: false);

        bool hasSavedDir = !string.IsNullOrWhiteSpace(pane.WorkingDirectory);
        bool dirMissing = hasSavedDir && !Directory.Exists(pane.WorkingDirectory);

        if (!shellRes.Resolved || shellRes.SavedExecutableRejected || dirMissing)
        {
            var issues = new List<string>();
            if (!shellRes.Resolved || shellRes.SavedExecutableRejected)
                issues.Add(shellRes.FallbackReason ?? $"Saved shell profile '{requestedProfile}' could not be validated.");
            if (dirMissing)
                issues.Add($"Saved directory does not exist: {pane.WorkingDirectory}");
            return CreateRecoveryPaneRuntime(ws, pane, requestedProfile, string.Join("\n", issues));
        }

        return CreateTerminalPaneRuntime(ws, pane, shellRes.ResolvedProfile, shellRes.ResolvedExecutable);
    }

    private SurfacePaneRuntime CreateRecoveryPaneRuntime(
        WorkspaceTabState ws,
        WorkspacePaneDescriptor pane,
        TerminalShellProfile requestedProfile,
        string issueSummary)
    {
        string capturedWsId = ws.WorkspaceId;
        string capturedPaneId = pane.PaneId;

        var panel = new Border { Padding = new Thickness(20) };
        panel.SetResourceReference(Border.BackgroundProperty, "SurfacePanelBrush");

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 460
        };

        var title = new TextBlock
        {
            Text = "Saved Pane Needs Recovery",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "AccentWarningBrush");

        string requestedDirDisplay = string.IsNullOrWhiteSpace(pane.WorkingDirectory) ? "(not specified)" : pane.WorkingDirectory;
        bool savedDirExists = !string.IsNullOrWhiteSpace(pane.WorkingDirectory) && Directory.Exists(pane.WorkingDirectory);
        string workspaceRootDir = ResolveWorkspaceRootForPane(capturedWsId);
        TerminalShellProfile fallbackProfile = ConPtyTerminalSession.TryResolveShellProfile(requestedProfile, _config, allowSilentFallback: true).ResolvedProfile;
        string proposedDirDisplay = savedDirExists
            ? pane.WorkingDirectory!
            : $"{workspaceRootDir} (broad workspace root fallback — saved directory unavailable)";

        var body = new TextBlock
        {
            Text =
                $"Requested Shell: {requestedProfile}\n" +
                $"Requested Directory: {requestedDirDisplay}\n" +
                $"Reason:\n{issueSummary}\n\n" +
                $"Proposed Replacement:\n" +
                $"• Shell: {fallbackProfile} (or choose Windows PowerShell / CMD below)\n" +
                $"• Directory: {proposedDirDisplay}\n\n" +
                "WorkCtl did not silently substitute an unverified shell, change directory, or replay commands. Choose how to recover this pane:",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var actions = new WrapPanel { Orientation = Orientation.Horizontal };

        void RecoverWith(TerminalShellProfile chosenProfile, string? fallbackDir)
        {
            WorkspaceTabState? targetWs = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, capturedWsId, StringComparison.OrdinalIgnoreCase));
            if (targetWs is null) return;
            string safeDir = !string.IsNullOrWhiteSpace(fallbackDir) && Directory.Exists(fallbackDir)
                ? fallbackDir
                : ResolveWorkspaceRootForPane(capturedWsId);
            _workspaceEngine.UpdatePaneMetadata(targetWs, capturedPaneId, workingDirectory: safeDir, shellProfileId: chosenProfile.ToString(), shellExecutable: null);
            _paneRegistry.DisposePane(capturedPaneId);
            (_, WorkspacePaneDescriptor? updatedPane) = _workspaceEngine.FindPaneById(targetWs, capturedPaneId);
            if (updatedPane is not null)
            {
                CreateTerminalPaneRuntime(targetWs, updatedPane, chosenProfile);
                WorkspaceViewport.ForceResetStructureCache();
                SyncActiveWorkspaceView(focusActivePane: true);
                StatusText.Text = $"Recovered pane with {chosenProfile} in {safeDir}.";
            }
        }

        var btnWinPs = new Button { Content = "Launch Windows PowerShell", Margin = new Thickness(0, 0, 8, 8) };
        AutomationProperties.SetName(btnWinPs, "Recover with Windows PowerShell");
        btnWinPs.Click += (_, _) => RecoverWith(TerminalShellProfile.WindowsPowerShell, Directory.Exists(pane.WorkingDirectory) ? pane.WorkingDirectory : null);

        var btnCmd = new Button { Content = "Launch CMD", Margin = new Thickness(0, 0, 8, 8) };
        AutomationProperties.SetName(btnCmd, "Recover with CMD");
        btnCmd.Click += (_, _) => RecoverWith(TerminalShellProfile.Cmd, Directory.Exists(pane.WorkingDirectory) ? pane.WorkingDirectory : null);

        var btnRoot = new Button { Content = "Open in Workspace Root", Margin = new Thickness(0, 0, 8, 8) };
        AutomationProperties.SetName(btnRoot, "Recover in Workspace Root");
        btnRoot.Click += (_, _) => RecoverWith(
            ConPtyTerminalSession.TryResolveShellProfile(requestedProfile, _config, allowSilentFallback: true).ResolvedProfile,
            ResolveWorkspaceRootForPane(capturedWsId));

        actions.Children.Add(btnWinPs);
        actions.Children.Add(btnCmd);
        actions.Children.Add(btnRoot);

        stack.Children.Add(title);
        stack.Children.Add(body);
        stack.Children.Add(actions);
        panel.Child = stack;

        var runtime = new SurfacePaneRuntime(capturedPaneId, capturedWsId, WorkspacePaneType.Terminal, panel);
        _paneRegistry.Register(runtime);
        return runtime;
    }

    private TerminalPaneRuntime CreateTerminalPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane, TerminalShellProfile profile, string? validatedShellExe = null)
    {
        int numericTabId = _paneRegistry.AllocateNumericTabId();
        string sessionId = !string.IsNullOrWhiteSpace(pane.SessionId) ? pane.SessionId : $"term-{Guid.NewGuid():N}"[..13];
        string? startDir = ResolvePaneDirectory(ws, pane);
        var buffer = new VtTerminalBuffer(120, 32, _effectiveSettings.Terminal.ScrollbackCapacity)
        {
            CaptureTransientCommandOutput = _effectiveSettings.Intelligence.EnableOutcomeAssistance
        };
        CompletionShellKind intelShellKind = profile switch
        {
            TerminalShellProfile.PowerShell => CompletionShellKind.PowerShell7,
            TerminalShellProfile.WindowsPowerShell => CompletionShellKind.WindowsPowerShell51,
            TerminalShellProfile.Cmd => CompletionShellKind.Cmd,
            _ => CompletionShellKind.PowerShell7
        };
        (string intelAuthToken, _) = _services.SessionIntelligence.RegisterSession(
            windowId: _windowId,
            workspaceId: ws.WorkspaceId,
            paneId: pane.PaneId,
            sessionId: sessionId,
            shellKind: intelShellKind,
            terminalCwd: startDir);

        buffer.WorkingDirectoryChanged += newCwd =>
        {
            _services.SessionIntelligence.UpdateSessionContext(sessionId, newCwd: newCwd);
            _services.SessionIntelligence.RequestBackgroundPreparedSnapshotRefresh(sessionId, _services.ProviderDiscovery, warmProviders: false);
            if (_services.SessionIntelligence.TryGetSnapshot(sessionId, out SessionIntelligenceContextSnapshot? updatedSnap) &&
                updatedSnap is not null)
            {
                ClearActiveFailureStatusHintIfNeeded(_failureHintTracker.HandleContextChanged(sessionId, updatedSnap.ContextGeneration));
            }
        };

        buffer.CommandLifecycleSignaled += sig =>
        {
            if (!_effectiveSettings.Intelligence.EnableOutcomeAssistance)
                return;

            // R7.4 Phase B: Bind command execution start (OSC 133;C) to immutable start context.
            if (sig.Marker == 'C')
            {
                _services.SessionIntelligence.BeginCommandExecution(sessionId, sig.SafeCommandHint);
                return;
            }

            if (sig.Marker != 'D' || sig.IsEmptyPrompt)
                return;
            if (!_services.SessionIntelligence.TryGetSnapshot(sessionId, out SessionIntelligenceContextSnapshot? snap) || snap is null)
                return;

            bool hasStartCtx = _services.SessionIntelligence.TryConsumeCommandStartContext(
                sessionId,
                out CommandExecutionStartContext? startCtx);

            string? attributionCwd = !string.IsNullOrWhiteSpace(startCtx?.TerminalCwd)
                ? startCtx.TerminalCwd
                : snap.TerminalCwd;
            long attributionGen = startCtx?.ContextGeneration ?? snap.ContextGeneration;

            AuthoritativeProjectMapping mapping = startCtx?.ProjectMapping ?? SessionIntelligenceRegistry.ResolveAuthoritativeProjectMapping(
                attributionCwd,
                snap.KnownProjects,
                snap.KnownUtavoProjectIds);

            string? knownCatalogCmdId = startCtx?.KnownCatalogCommandId;

            bool observedInterrupted = sig.ObservedInterruption;
            bool? observedOk = sig.PowerShellOk ?? (sig.ExitCode.HasValue ? sig.ExitCode.Value == 0 : null);
            string? transientFailureSnippet = observedOk == false ? sig.TransientOutputSnippet : null;

            var input = new CommandOutcomeClassificationInput(
                SessionId: snap.SessionId,
                WorkspaceId: snap.WorkspaceId,
                ContextGeneration: attributionGen,
                LifecycleState: observedInterrupted ? CommandLifecycleState.Interrupted : CommandLifecycleState.Completed,
                KnownCatalogCommandId: knownCatalogCmdId,
                ObservedSuccess: observedOk,
                NativeExitCode: sig.ExitCode,
                PowerShellSucceeded: sig.PowerShellOk,
                NonTerminatingErrorCount: sig.NonTerminatingErrorCount,
                WasInterrupted: observedInterrupted,
                TransientEvidenceSnippet: transientFailureSnippet,
                Provenance: OutcomeEvidenceProvenance.TerminalOsc133,
                StartedAtUtc: startCtx?.StartedAtUtc,
                ElapsedMs: sig.ElapsedMs,
                ProjectId: mapping.OwningProjectId,
                ProjectRoot: mapping.OwningProjectRoot,
                WorkspaceFacts: snap.WorkspaceFacts,
                RuntimeBinding: snap.RuntimeBinding,
                ProjectMapping: mapping,
                ObservedCommandText: sig.SafeCommandHint,
                ShellKind: snap.ShellKind,
                SubmissionId: startCtx?.ExecutionId,
                TerminalCwd: attributionCwd,
                ProviderCapabilityId: snap.RuntimeBinding?.IsUlvoBound == true ? "ulvo" : null);

            CommandOutcomeAssessment assessment = _services.SharedIntelligence.AssessCommandOutcome(input);
            _services.SessionIntelligence.RecordSessionOutcome(sessionId, assessment, allowMatchedStartContext: hasStartCtx);
        };

        var sessionEnvHints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.InstanceIdEnvVar] = _services.InstanceId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.WindowIdEnvVar] = _windowId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.WorkspaceIdEnvVar] = ws.WorkspaceId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.PaneIdEnvVar] = pane.PaneId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.SessionIdEnvVar] = sessionId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.IpcDirEnvVar] = _services.InstanceRegistry.RegistryDirectory,
            [IntelligenceIpcConstants.SessionAuthTokenEnvVar] = intelAuthToken
        };
        if (!string.IsNullOrWhiteSpace(_services.ActivePipeName))
        {
            sessionEnvHints[IntelligenceIpcConstants.PipeNameEnvVar] = _services.ActivePipeName;
        }

        string? nativeIntelScript = null;
        if (profile is TerminalShellProfile.PowerShell or TerminalShellProfile.WindowsPowerShell)
        {
            string? cliExe = ConPtyTerminalSession.ResolveWorkctlCliExecutable();
            string paletteShortcut = ShortcutRegistry.GetChord(_effectiveSettings.Shortcuts, "open.palette");
            nativeIntelScript = PowerShellIntegrationScripts.BuildCombinedSessionIntelligenceScript(
                _effectiveSettings.Intelligence,
                cliExe,
                isPowerShell7: profile == TerminalShellProfile.PowerShell,
                highContrast: IsEffectiveHighContrast(_effectiveSettings.Appearance),
                commandPaletteShortcut: paletteShortcut);
        }

        var session = ConPtyTerminalSession.Start(
            profile,
            _config,
            startDir,
            120,
            32,
            onOutput: null,
            enableShellIntegration: profile != TerminalShellProfile.Cmd,
            enableShortWcAlias: _effectiveSettings.Terminal.EnableShortWcAlias,
            savedShellExecutable: validatedShellExe,
            allowSilentFallback: false,
            extraEnvironmentVariables: sessionEnvHints,
            nativeIntelligenceScript: nativeIntelScript);

        if (!string.IsNullOrWhiteSpace(nativeIntelScript))
        {
            bool predictorIntended = profile == TerminalShellProfile.PowerShell &&
                                     _effectiveSettings.Intelligence.EnableNativePowerShellPredictor &&
                                     File.Exists(PowerShellIntegrationScripts.ResolvePredictorAssemblyPath());
            _services.SessionIntelligence.MarkSessionIntegrationInjected(sessionId, predictorRegistered: predictorIntended);
        }

        _services.SessionIntelligence.UpdateSessionEffectivePath(sessionId, session.EffectiveSessionPath);
        _services.SessionIntelligence.WarmSessionToolOverlayAsync(sessionId, _services.ProviderDiscovery);

        var canvas = new TerminalCanvasControl
        {
            CopyOnSelect = _effectiveSettings.Terminal.CopyOnSelect,
            ConfirmMultilinePaste = _effectiveSettings.Terminal.ConfirmMultilinePaste,
            ConfirmPasteAsyncHandler = ShowDarkConfirmation
        };
        bool hc = IsEffectiveHighContrast(_effectiveSettings.Appearance);
        canvas.ApplyAppearance(_effectiveSettings.Appearance.FontFamily, _effectiveSettings.Appearance.FontSize, _effectiveSettings.Appearance.LineSpacingMultiplier, _effectiveSettings.Appearance.CursorShape, hc);
        canvas.Attach(buffer, session);

        string capturedWorkspaceId = ws.WorkspaceId;
        string capturedPaneId = pane.PaneId;

        var runtime = new TerminalPaneRuntime(
            capturedPaneId, capturedWorkspaceId, numericTabId, sessionId, session.Profile, buffer, session, canvas,
            onExited: code => Dispatcher.BeginInvoke(() =>
            {
                _services.SessionIntelligence.UnregisterSession(sessionId);
                if (_windowClosed || !_paneRegistry.TryGet(capturedPaneId, out _)) return;
                StatusText.Text = $"Terminal #{numericTabId} exited (code {code}).";
                RequestClosePane(capturedPaneId, bypassRunningConfirm: true);
            }),
            onStatus: msg => Dispatcher.BeginInvoke(() => { if (!_windowClosed) StatusText.Text = msg; }));

        _paneRegistry.Register(runtime);
        _workspaceEngine.UpdatePaneMetadata(
            ws,
            capturedPaneId,
            title: runtime.Label,
            workingDirectory: startDir,
            shellProfileId: session.Profile.ToString(),
            shellExecutable: session.ShellExecutable);
        return runtime;
    }

    private IPaneRuntime CreateEditorPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        string capturedWorkspaceId = ws.WorkspaceId;
        string capturedPaneId = pane.PaneId;
        string? startDir = ResolvePaneDirectory(ws, pane);
        string? targetFile = !string.IsNullOrWhiteSpace(pane.TargetFilePath) ? pane.TargetFilePath : null;
        string sessionId = !string.IsNullOrWhiteSpace(pane.SessionId) ? pane.SessionId : $"nvim-{Guid.NewGuid():N}"[..13];

        var sessionEnvHints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.InstanceIdEnvVar] = _services.InstanceId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.WindowIdEnvVar] = _windowId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.WorkspaceIdEnvVar] = capturedWorkspaceId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.PaneIdEnvVar] = capturedPaneId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.SessionIdEnvVar] = sessionId,
            [WorkCtlNext.Ipc.WorkCtlInstanceRegistry.IpcDirEnvVar] = _services.InstanceRegistry.RegistryDirectory
        };

        int? targetLineNumber = _pendingEditorLineByPaneId.Remove(pane.PaneId, out int pendingLine) ? pendingLine : null;

        NeovimLaunchPlan plan = NeovimEditorService.BuildLaunchPlan(
            workingDirectory: startDir,
            targetFilePath: targetFile,
            useWorkCtlConfig: true,
            extraEnvironmentVariables: sessionEnvHints,
            targetLineNumber: targetLineNumber);

        if (!plan.Ready)
        {
            return CreateEditorUnavailableSurfaceRuntime(ws, pane, plan.ErrorMessage ?? "Neovim could not be launched.");
        }

        try
        {
            int numericTabId = _paneRegistry.AllocateNumericTabId();
            var buffer = new VtTerminalBuffer(120, 36, _effectiveSettings.Terminal.ScrollbackCapacity);
            var session = ConPtyTerminalSession.StartNeovim(plan, cols: 120, rows: 36);

            var canvas = new TerminalCanvasControl
            {
                CopyOnSelect = _effectiveSettings.Terminal.CopyOnSelect,
                ConfirmMultilinePaste = _effectiveSettings.Terminal.ConfirmMultilinePaste,
                ConfirmPasteAsyncHandler = ShowDarkConfirmation
            };
            bool hc = IsEffectiveHighContrast(_effectiveSettings.Appearance);
            canvas.ApplyAppearance(_effectiveSettings.Appearance.FontFamily, _effectiveSettings.Appearance.FontSize, _effectiveSettings.Appearance.LineSpacingMultiplier, _effectiveSettings.Appearance.CursorShape, hc);
            canvas.Attach(buffer, session);

            var runtime = new TerminalPaneRuntime(
                capturedPaneId, capturedWorkspaceId, numericTabId, sessionId, TerminalShellProfile.Neovim, buffer, session, canvas,
                onExited: code => Dispatcher.BeginInvoke(() =>
                {
                    if (_windowClosed || !_paneRegistry.TryGet(capturedPaneId, out _)) return;
                    StatusText.Text = $"Neovim editor #{numericTabId} exited (code {code}).";
                    RequestClosePane(capturedPaneId, bypassRunningConfirm: true);
                }),
                onStatus: msg => Dispatcher.BeginInvoke(() => { if (!_windowClosed) StatusText.Text = msg; }),
                paneType: WorkspacePaneType.Editor);

            _paneRegistry.Register(runtime);
            _workspaceEngine.UpdatePaneMetadata(
                ws,
                capturedPaneId,
                title: runtime.Label,
                workingDirectory: plan.WorkingDirectory,
                shellProfileId: TerminalShellProfile.Neovim.ToString(),
                shellExecutable: session.ShellExecutable,
                targetFilePath: plan.TargetFilePath);
            return runtime;
        }
        catch (Exception ex)
        {
            return CreateEditorUnavailableSurfaceRuntime(ws, pane, $"Failed to start Neovim: {ex.Message}");
        }
    }

    private SurfacePaneRuntime CreateEditorUnavailableSurfaceRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane, string reason)
    {
        var panel = new Border { Padding = new Thickness(20) };
        panel.SetResourceReference(Border.BackgroundProperty, "SurfacePanelBrush");
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 440 };
        var title = new TextBlock { Text = "Neovim Editor Unavailable", FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "AccentWarningBrush");
        var body = new TextBlock { Text = reason, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        body.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        stack.Children.Add(title);
        stack.Children.Add(body);
        panel.Child = stack;

        var runtime = new SurfacePaneRuntime(pane.PaneId, ws.WorkspaceId, WorkspacePaneType.Editor, panel);
        _paneRegistry.Register(runtime);
        return runtime;
    }

    private readonly Dictionary<string, VisualPreviewResult> _pendingPreloadedPreviewByPaneId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _pendingEditorLineByPaneId = new(StringComparer.OrdinalIgnoreCase);

    private SurfacePaneRuntime CreateVisualPreviewPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        var previewControl = new VisualPreviewPaneControl();
        string? effectiveProjectId = pane.ProjectId ?? ws.ProjectId;
        string? effectiveProjectRoot = !string.IsNullOrWhiteSpace(pane.PreviewProjectRoot)
            ? pane.PreviewProjectRoot
            : (!string.IsNullOrWhiteSpace(pane.WorkingDirectory) ? pane.WorkingDirectory : ws.ProjectRootPath);
        long effectiveGen = pane.PreviewContextGeneration > 0 ? pane.PreviewContextGeneration : ws.ContextGeneration;
        if (_pendingPreloadedPreviewByPaneId.Remove(pane.PaneId, out VisualPreviewResult? preloaded))
        {
            _ = previewControl.LoadPreloadedAsync(
                preloaded,
                effectiveProjectId,
                pane.PreviewRunId,
                effectiveProjectRoot,
                pane.PreviewL4RunId,
                effectiveGen);
        }
        else if (!string.IsNullOrWhiteSpace(pane.TargetFilePath))
        {
            _ = previewControl.LoadFileAsync(
                pane.TargetFilePath,
                effectiveProjectId,
                pane.PreviewRunId,
                effectiveProjectRoot,
                pane.PreviewL4RunId,
                effectiveGen);
        }

        var runtime = new SurfacePaneRuntime(pane.PaneId, ws.WorkspaceId, WorkspacePaneType.VisualPreview, previewControl, previewControl: previewControl);
        _paneRegistry.Register(runtime);
        return runtime;
    }

    private SurfacePaneRuntime CreateDevelopmentServicesPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        string capturedWorkspaceId = ws.WorkspaceId;
        var servicesControl = new DevelopmentServicesPaneControl(actionAuthority: DevelopmentServiceActionAuthority.Shared);
        CancellationTokenSource? refreshCts = null;
        int disposedFlag = 0;

        WorkspaceTabState? ResolveWorkspace() =>
            _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, capturedWorkspaceId, StringComparison.OrdinalIgnoreCase));

        long ResolveContextGeneration()
        {
            WorkspaceTabState? currentWs = ResolveWorkspace();
            return currentWs is not null && currentWs.ContextGeneration > 0 ? currentWs.ContextGeneration : 1;
        }

        Task<SessionDevelopmentServiceSnapshot> ObserveTerminalLiveAsync(TerminalPaneRuntime term, bool forceRefresh, CancellationToken ct)
        {
            long ctxGen = ResolveContextGeneration();
            string? cwd = term.CurrentWorkingDirectory;
            int launcherPid = term.Session.ProcessId;
            long launcherTicks = term.Session.ProcessCreationTimeUtcTicks;
            bool exited = term.Session.HasExited;
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return _services.DevelopmentServiceObserver.ObserveSession(
                    sessionId: term.SessionId,
                    paneId: term.PaneId,
                    workspaceId: term.WorkspaceId,
                    contextGeneration: ctxGen,
                    activeComponentId: null,
                    activeComponentRoot: cwd,
                    activeComponentRole: ComponentRoleKind.Unknown,
                    launcherPid: launcherPid,
                    launcherCreationTimeUtcTicks: launcherTicks,
                    shellPid: null,
                    shellCreationTimeUtcTicks: 0,
                    sessionExited: exited,
                    declaredHints: null,
                    forceRefresh: forceRefresh);
            }, ct);
        }

        async Task<EndpointRevalidationContext> RevalidateEndpointAsync(ActionableEndpointIdentity endpoint, CancellationToken ct)
        {
            long currentGen = ResolveContextGeneration();
            if (Volatile.Read(ref disposedFlag) != 0)
            {
                return new EndpointRevalidationContext(
                    FreshSnapshot: null,
                    SessionClosed: true,
                    CurrentWorkspaceId: capturedWorkspaceId,
                    CurrentComponentId: endpoint.ComponentId,
                    CurrentContextGeneration: currentGen,
                    NowUtc: DateTimeOffset.UtcNow,
                    ObservationUnavailable: true);
            }

            IReadOnlyList<TerminalPaneRuntime> wsTerminals = _paneRegistry.GetTerminalsInWorkspace(capturedWorkspaceId);
            TerminalPaneRuntime? owningTerm = wsTerminals.FirstOrDefault(t =>
                string.Equals(t.SessionId, endpoint.SessionId, StringComparison.OrdinalIgnoreCase));

            if (owningTerm is null || owningTerm.Session.HasExited)
            {
                return new EndpointRevalidationContext(
                    FreshSnapshot: null,
                    SessionClosed: true,
                    CurrentWorkspaceId: capturedWorkspaceId,
                    CurrentComponentId: endpoint.ComponentId,
                    CurrentContextGeneration: currentGen,
                    NowUtc: DateTimeOffset.UtcNow,
                    ObservationUnavailable: false);
            }

            using var boundedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            boundedCts.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                SessionDevelopmentServiceSnapshot fresh = await ObserveTerminalLiveAsync(owningTerm, forceRefresh: true, boundedCts.Token).ConfigureAwait(false);
                return new EndpointRevalidationContext(
                    FreshSnapshot: fresh,
                    SessionClosed: owningTerm.Session.HasExited,
                    CurrentWorkspaceId: capturedWorkspaceId,
                    CurrentComponentId: owningTerm.CurrentWorkingDirectory ?? endpoint.ComponentId,
                    CurrentContextGeneration: ResolveContextGeneration(),
                    NowUtc: DateTimeOffset.UtcNow,
                    ObservationUnavailable: false);
            }
            catch
            {
                return new EndpointRevalidationContext(
                    FreshSnapshot: null,
                    SessionClosed: owningTerm.Session.HasExited,
                    CurrentWorkspaceId: capturedWorkspaceId,
                    CurrentComponentId: owningTerm.CurrentWorkingDirectory ?? endpoint.ComponentId,
                    CurrentContextGeneration: ResolveContextGeneration(),
                    NowUtc: DateTimeOffset.UtcNow,
                    ObservationUnavailable: true);
            }
        }

        void InvalidateStaleServicePreviews(IReadOnlyList<(string SessionLabel, SessionDevelopmentServiceSnapshot? Snapshot)> freshSnapshots)
        {
            WorkspaceTabState? targetWs = ResolveWorkspace();
            if (targetWs is null) return;
            foreach (WorkspacePaneDescriptor tab in DynamicWorkspaceEngine.EnumerateGroups(targetWs.Root).SelectMany(g => g.Tabs))
            {
                if (tab.PaneType != WorkspacePaneType.VisualPreview) continue;
                if (!_paneRegistry.TryGet(tab.PaneId, out IPaneRuntime? rt) ||
                    rt is not SurfacePaneRuntime { PreviewControl: { } previewCtrl })
                    continue;
                ContextualServicePreviewModel? currentPreview = previewCtrl.CurrentServicePreview;
                if (currentPreview is null) continue;
                ActionableEndpointIdentity? id = currentPreview.EndpointIdentity;
                if (id is null)
                {
                    previewCtrl.InvalidateServiceEndpointPreview("Preview endpoint identity unavailable after refresh.");
                    continue;
                }
                bool stillOwned = DevelopmentServiceActionAuthority.IsEndpointIdentityStillActive(
                    id,
                    freshSnapshots.Select(s => s.Snapshot),
                    expectedWorkspaceId: capturedWorkspaceId,
                    currentContextGeneration: ResolveContextGeneration());
                if (!stillOwned)
                {
                    previewCtrl.InvalidateServiceEndpointPreview("Observed service stopped or is no longer owned by this workspace session.");
                }
            }
        }

        async void RefreshObservedServicesAsync(bool forceRefresh)
        {
            if (Volatile.Read(ref disposedFlag) != 0) return;

            CancellationTokenSource? prior = Interlocked.Exchange(ref refreshCts, new CancellationTokenSource(TimeSpan.FromSeconds(5)));
            if (prior is not null)
            {
                try { prior.Cancel(); } catch { }
                prior.Dispose();
            }
            CancellationToken ct = refreshCts!.Token;

            List<TerminalPaneRuntime> terminals = _paneRegistry.GetTerminalsInWorkspace(capturedWorkspaceId).ToList();
            if (terminals.Count == 0)
            {
                var empty = Array.Empty<(string SessionLabel, SessionDevelopmentServiceSnapshot? Snapshot)>();
                servicesControl.UpdateWorkspaceSnapshots(
                    empty,
                    workspaceLabel: $"Workspace {capturedWorkspaceId} (0 terminal sessions)",
                    isCachedFallback: false);
                InvalidateStaleServicePreviews(empty);
                return;
            }

            try
            {
                var results = new List<(string SessionLabel, SessionDevelopmentServiceSnapshot? Snapshot)>(terminals.Count);
                foreach (TerminalPaneRuntime term in terminals)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref disposedFlag) != 0) return;
                    SessionDevelopmentServiceSnapshot snap = await ObserveTerminalLiveAsync(term, forceRefresh, ct).ConfigureAwait(true);
                    results.Add((term.Label, snap));
                }

                if (ct.IsCancellationRequested || Volatile.Read(ref disposedFlag) != 0) return;
                string workspaceLabel = terminals.Count == 1
                    ? $"Workspace scope · 1 session ({terminals[0].Label})"
                    : $"Workspace scope · {terminals.Count} sessions";
                servicesControl.UpdateWorkspaceSnapshots(results, workspaceLabel, isCachedFallback: false);
                InvalidateStaleServicePreviews(results);
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer refresh or pane disposal.
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref disposedFlag) != 0) return;
                var cached = new List<(string SessionLabel, SessionDevelopmentServiceSnapshot? Snapshot)>();
                foreach (TerminalPaneRuntime term in terminals)
                {
                    SessionDevelopmentServiceSnapshot? c = _services.DevelopmentServiceObserver.TryGetCached(term.SessionId);
                    if (c is not null) cached.Add((term.Label, c));
                }
                servicesControl.UpdateWorkspaceSnapshots(
                    cached,
                    workspaceLabel: $"Workspace scope · cached fallback ({terminals.Count} sessions)",
                    isCachedFallback: true);
                StatusText.Text = $"Service observation refresh degraded: {ex.Message}";
            }
        }

        servicesControl.ConfigureEndpointRevalidator(RevalidateEndpointAsync);

        Action onRefresh = () => RefreshObservedServicesAsync(forceRefresh: true);
        Action<string> onFocusPane = targetPaneId =>
        {
            WorkspaceTabState? targetWs = ResolveWorkspace();
            if (targetWs is null) return;
            (PaneTabGroup? grp, _) = _workspaceEngine.FindPaneById(targetWs, targetPaneId);
            if (grp is not null)
            {
                SelectInternalTab(grp.GroupId, targetPaneId);
                FocusPaneGroup(grp.GroupId);
            }
        };
        Action<string> onRevealRoot = componentRoot =>
        {
            if (string.IsNullOrWhiteSpace(componentRoot) || !Directory.Exists(componentRoot))
            {
                StatusText.Text = $"Reveal unavailable: component root does not exist ({componentRoot}).";
                return;
            }
            if (_activeModule != _filesSurface.SurfaceId || ModuleOverlay.Visibility != Visibility.Visible)
            {
                BeginSurfaceHost(_filesSurface, "Project-aware Explorer · ProtectedPathPolicy · Recycle Bin delete");
            }
            string authorityRoot = Directory.Exists(_config.WorkspaceRoot) ? _config.WorkspaceRoot : componentRoot;
            _ = _sharedWorkspaceContext.EnsureAuthorityReadyAsync(_effectiveSettings.Workspace, authorityRoot);
            _currentFileBrowserDir = componentRoot;
            _filesSurface.NavigateTo(componentRoot, pushHistory: true);
            _filesSurface.FocusFilter();
            StatusText.Text = $"Revealed component root in Files Explorer: {componentRoot}";
        };
        Action<ContextualServicePreviewModel> onPreviewService = previewModel =>
        {
            WorkspaceTabState? targetWs = ResolveWorkspace();
            if (targetWs is null)
            {
                StatusText.Text = "Preview unavailable: workspace no longer exists.";
                return;
            }

            WorkspacePaneDescriptor? targetPreviewPane = DynamicWorkspaceEngine.EnumerateGroups(targetWs.Root)
                .SelectMany(g => g.Tabs)
                .FirstOrDefault(t => t.PaneType == WorkspacePaneType.VisualPreview);

            if (targetPreviewPane is null)
            {
                string? sourceRoot = previewModel.SourceService?.ComponentRoot;
                string? workingDir = !string.IsNullOrWhiteSpace(sourceRoot) && Directory.Exists(sourceRoot)
                    ? sourceRoot
                    : ResolveWorkspaceRootForPane(capturedWorkspaceId);
                WorkspaceOperationResult splitRes = _workspaceEngine.SplitActiveGroup(
                    targetWs,
                    SplitOrientation.Vertical,
                    WorkspacePaneType.VisualPreview,
                    workingDirectory: workingDir);
                if (!splitRes.Succeeded || string.IsNullOrWhiteSpace(splitRes.AffectedPaneId))
                {
                    splitRes = _workspaceEngine.AddInternalTab(
                        targetWs,
                        targetWs.ActiveGroupId,
                        WorkspacePaneType.VisualPreview,
                        title: "Preview",
                        workingDirectory: workingDir);
                }
                if (!splitRes.Succeeded || string.IsNullOrWhiteSpace(splitRes.AffectedPaneId))
                {
                    StatusText.Text = $"Preview unavailable: {splitRes.Message ?? "could not open Visual Preview pane."}";
                    return;
                }
                SyncActiveWorkspaceView(focusActivePane: false);
                (_, targetPreviewPane) = _workspaceEngine.FindPaneById(targetWs, splitRes.AffectedPaneId);
            }

            if (targetPreviewPane is not null &&
                _paneRegistry.TryGet(targetPreviewPane.PaneId, out IPaneRuntime? rt) &&
                rt is SurfacePaneRuntime { PreviewControl: { } previewCtrl })
            {
                previewCtrl.ShowServiceEndpointPreview(
                    previewModel,
                    revalidateEndpointAsync: RevalidateEndpointAsync,
                    actionAuthority: DevelopmentServiceActionAuthority.Shared);
                (PaneTabGroup? pGrp, _) = _workspaceEngine.FindPaneById(targetWs, targetPreviewPane.PaneId);
                if (pGrp is not null)
                {
                    SelectInternalTab(pGrp.GroupId, targetPreviewPane.PaneId);
                    FocusPaneGroup(pGrp.GroupId);
                }
                StatusText.Text = $"Opened Preview pane for {previewModel.Title} ({previewModel.EndpointDisplay}).";
            }
            else
            {
                StatusText.Text = "Preview unavailable: Visual Preview pane runtime could not be attached.";
            }
        };
        Action<string> onStatus = msg => StatusText.Text = msg;

        servicesControl.RefreshRequested += onRefresh;
        servicesControl.FocusTerminalPaneRequested += onFocusPane;
        servicesControl.RevealComponentRootRequested += onRevealRoot;
        servicesControl.PreviewServiceRequested += onPreviewService;
        servicesControl.StatusMessagePublished += onStatus;

        RefreshObservedServicesAsync(forceRefresh: false);
        var runtime = new SurfacePaneRuntime(
            pane.PaneId,
            ws.WorkspaceId,
            WorkspacePaneType.DevelopmentServices,
            servicesControl,
            onDispose: () =>
            {
                Interlocked.Exchange(ref disposedFlag, 1);
                CancellationTokenSource? cts = Interlocked.Exchange(ref refreshCts, null);
                if (cts is not null)
                {
                    try { cts.Cancel(); } catch { }
                    cts.Dispose();
                }
                servicesControl.RefreshRequested -= onRefresh;
                servicesControl.FocusTerminalPaneRequested -= onFocusPane;
                servicesControl.RevealComponentRootRequested -= onRevealRoot;
                servicesControl.PreviewServiceRequested -= onPreviewService;
                servicesControl.StatusMessagePublished -= onStatus;
                servicesControl.DisposeLifecycle();
            });
        _paneRegistry.Register(runtime);
        return runtime;
    }

    private void OpenDevelopmentServicesSurface()
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;

        WorkspacePaneDescriptor? existing = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .SelectMany(g => g.Tabs)
            .FirstOrDefault(t => t.PaneType == WorkspacePaneType.DevelopmentServices);
        if (existing is not null)
        {
            (PaneTabGroup? grp, _) = _workspaceEngine.FindPaneById(ws, existing.PaneId);
            if (grp is not null)
            {
                SelectInternalTab(grp.GroupId, existing.PaneId);
                FocusPaneGroup(grp.GroupId);
                StatusText.Text = "Focused Development Services pane.";
                return;
            }
        }

        WorkspaceOperationResult res = _workspaceEngine.AddInternalTab(ws, ws.ActiveGroupId, WorkspacePaneType.DevelopmentServices, title: "Services");
        if (res.Succeeded)
        {
            SyncActiveWorkspaceView(focusActivePane: true);
            StatusText.Text = "Opened Development Services pane (read-only).";
        }
        else
        {
            StatusText.Text = res.Message ?? "Could not open Development Services pane.";
        }
    }

    private SurfacePaneRuntime CreateVerificationPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        string capturedWorkspaceId = ws.WorkspaceId;
        string? dir = ResolvePaneDirectory(ws, pane);
        var verificationControl = new VerificationPaneControl(_runner, _utavoProvider, _ulvoProvider, pane.ProjectId ?? ws.ProjectId, dir)
        {
            ContextSyncMode = pane.ContextSyncMode,
            SharedIntelligence = _services.SharedIntelligence
        };
        verificationControl.OpenFailureLocationRequested += (filePath, lineNum, _) =>
        {
            OpenEditorPaneInWorkspace(capturedWorkspaceId, filePath, targetLineNumber: lineNum);
        };
        verificationControl.OpenEvidenceInPreviewRequested += (filePath, runId, projectId) =>
        {
            WorkspaceTabState? wsNow = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, capturedWorkspaceId, StringComparison.OrdinalIgnoreCase));
            string? effectiveRoot = verificationControl.ContextSyncMode == PaneContextSyncMode.Independent
                ? (!string.IsNullOrWhiteSpace(verificationControl.WorkingDirectory) ? verificationControl.WorkingDirectory : wsNow?.ProjectRootPath)
                : (wsNow?.ProjectRootPath ?? verificationControl.WorkingDirectory);
            OpenPreviewPaneInWorkspace(
                capturedWorkspaceId,
                filePath,
                runId: runId,
                projectId: projectId ?? wsNow?.ProjectId,
                projectRoot: effectiveRoot,
                l4RunId: verificationControl.SelectedFailureL4RunId,
                contextGeneration: wsNow?.ContextGeneration ?? 0);
        };
        // Initial ULVO refresh is triggered once on VerificationPaneControl.Loaded (avoiding duplicate probes).
        var runtime = new SurfacePaneRuntime(pane.PaneId, ws.WorkspaceId, WorkspacePaneType.Verification, verificationControl, verificationControl: verificationControl);
        _paneRegistry.Register(runtime);
        return runtime;
    }

    private SurfacePaneRuntime CreateFilesPaneRuntime(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        string capturedWorkspaceId = ws.WorkspaceId;
        string capturedPaneId = pane.PaneId;
        var filesControl = new FilesExplorerControl(_fileSystemService, _sharedWorkspaceContext, _telemetryLogger)
        {
            SharedIntelligence = _services.SharedIntelligence
        };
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
        filesControl.OpenFileInEditorRequested += path => OpenEditorPaneInWorkspace(capturedWorkspaceId, path);
        filesControl.PreviewFileRequested += path => OpenPreviewPaneInWorkspace(capturedWorkspaceId, path);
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
            PropagateSelectionToSharedContext = false,
            SharedIntelligence = _services.SharedIntelligence
        };
        projectsControl.ConfigureHostCallbacks(
            getWorkspaceSettings: () => _effectiveSettings.Workspace,
            getWorkspaceRoot: () => ResolveWorkspaceRootForPane(capturedWorkspaceId));

        projectsControl.ProjectSelected += proj =>
        {
            ApplyWorkspaceProjectContext(capturedWorkspaceId, proj.ProjectId, proj.RootPath, sourcePaneId: capturedPaneId);
        };
        projectsControl.OpenInFilesRequested += dir => OpenDirectoryInWorkspaceFilesPane(capturedWorkspaceId, dir);
        projectsControl.NavigateShellRequested += dir => NavigateWorkspaceTerminalToDirectory(capturedWorkspaceId, dir);
        projectsControl.OpenTerminalHereRequested += dir => OpenTerminalPaneInWorkspace(capturedWorkspaceId, dir);
        projectsControl.OpenProjectInEditorRequested += dir => OpenEditorPaneInWorkspace(capturedWorkspaceId, dir);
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

    private void ApplyWorkspaceProjectContext(string workspaceId, string? projectId, string? projectRootPath, string? sourcePaneId = null)
    {
        WorkspaceTabState? targetWs = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (targetWs is null) return;

        _workspaceEngine.ApplyWorkspaceProjectContext(
            targetWs,
            projectId,
            projectRootPath,
            sourcePaneId,
            note =>
            {
                if (note.PaneType == WorkspacePaneType.Verification)
                {
                    _paneRegistry.GetSurface(note.PaneId)?.VerificationControl?.ApplyWorkspaceProjectContext(note.ProjectId, note.ProjectRootPath, note.Generation);
                }
                else if (note.PaneType == WorkspacePaneType.Files)
                {
                    if (!string.IsNullOrWhiteSpace(note.ProjectRootPath) && Directory.Exists(note.ProjectRootPath))
                        _paneRegistry.GetSurface(note.PaneId)?.FilesControl?.NavigateTo(note.ProjectRootPath, pushHistory: true);
                    else
                        _paneRegistry.GetSurface(note.PaneId)?.FilesControl?.ShowMissingProjectRoot(note.ProjectId, note.ProjectRootPath);
                }
                else if (note.PaneType == WorkspacePaneType.VisualPreview)
                {
                    _paneRegistry.GetSurface(note.PaneId)?.PreviewControl?.ClearForProjectContextChange(note.ProjectId, note.ProjectRootPath, note.Generation);
                }
            });

        _services.NotifyLiveStateChanged();
    }

    private void OpenOrFocusVerificationForWorkspace(string workspaceId)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null) return;

        string? rootDir = ResolveWorkspaceRootForPane(workspaceId);
        foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
        {
            WorkspacePaneDescriptor? existing = group.Tabs.FirstOrDefault(t => t.PaneType == WorkspacePaneType.Verification);
            if (existing is not null)
            {
                _workspaceEngine.SwitchInternalTab(ws, group.GroupId, existing.PaneId);
                SyncActiveWorkspaceView(focusActivePane: true);
                StatusText.Text = $"Focused Verification pane for {ws.ProjectId ?? Path.GetFileName(rootDir)}.";
                return;
            }
        }

        WorkspaceOperationResult res = _workspaceEngine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.Verification, workingDirectory: rootDir);
        if (res.Succeeded)
        {
            SyncActiveWorkspaceView(focusActivePane: true);
            StatusText.Text = $"Opened Verification pane for {ws.ProjectId ?? Path.GetFileName(rootDir)} (not auto-executed).";
        }
        else
        {
            StatusText.Text = res.Message ?? "Could not open Verification pane.";
        }
    }

    private string? ResolvePaneDirectory(WorkspaceTabState ws, WorkspacePaneDescriptor pane)
    {
        if (!string.IsNullOrWhiteSpace(pane.WorkingDirectory) && Directory.Exists(pane.WorkingDirectory))
            return pane.WorkingDirectory;
        if (!string.IsNullOrWhiteSpace(ws.ProjectRootPath) && Directory.Exists(ws.ProjectRootPath))
            return ws.ProjectRootPath;
        if (!string.IsNullOrWhiteSpace(ws.ProjectId))
        {
            ProjectCardModel? proj = _sharedWorkspaceContext.CurrentContext.Projects
                .FirstOrDefault(x => string.Equals(x.ProjectId, ws.ProjectId, StringComparison.OrdinalIgnoreCase));
            if (proj is not null && Directory.Exists(proj.RootPath))
                return proj.RootPath;
        }
        return GetPreferredTerminalForWorkspace(ws.WorkspaceId)?.CurrentWorkingDirectory ?? _initialCwd ?? ResolveDefaultStartingDirectory();
    }

    private string ResolveWorkspaceRootForPane(string workspaceId)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is not null)
        {
            if (!string.IsNullOrWhiteSpace(ws.ProjectRootPath) && Directory.Exists(ws.ProjectRootPath))
                return ws.ProjectRootPath;
            if (!string.IsNullOrWhiteSpace(ws.ProjectId))
            {
                ProjectCardModel? proj = _sharedWorkspaceContext.CurrentContext.Projects
                    .FirstOrDefault(x => string.Equals(x.ProjectId, ws.ProjectId, StringComparison.OrdinalIgnoreCase));
                if (proj is not null && Directory.Exists(proj.RootPath))
                    return proj.RootPath;
            }
            string? paneDir = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
                .SelectMany(g => g.Tabs)
                .Select(t => t.WorkingDirectory)
                .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d));
            if (!string.IsNullOrWhiteSpace(paneDir))
                return paneDir;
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

    private List<(WorkspaceActionTarget Target, string Label, string ShellProfile, string? Cwd, bool IsReady, string ReadinessSummary)> BuildWorkspaceActionTargets(string workspaceId, string dirPath)
    {
        var targets = new List<(WorkspaceActionTarget, string, string, string?, bool, string)>();
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        foreach (TerminalPaneRuntime term in _paneRegistry.GetTerminalsInWorkspace(workspaceId))
        {
            if (term.Session.HasExited) continue;
            ShellSessionEvaluation eval = EvaluateTerminalRuntime(term);
            bool ready = eval.State == ShellSessionStateKind.IdleReady;
            string readiness = ready ? "Ready" : eval.StatusTag;
            var target = new WorkspaceActionTarget(
                WindowId: _windowId,
                WorkspaceId: workspaceId,
                SourcePaneId: ws?.ActiveGroupId,
                ProjectId: ws?.ProjectId,
                SelectedPath: dirPath,
                DestinationDirectory: dirPath,
                TargetPaneId: term.PaneId,
                TargetSessionId: term.SessionId);
            targets.Add((target, term.Label, term.Profile.ToString(), term.CurrentWorkingDirectory, ready, readiness));
        }
        return targets;
    }

    private void ExecuteValidatedWorkspaceNavigation(WorkspaceActionTarget target, string label)
    {
        // Revalidate target existence, workspace membership, session identity, and live readiness immediately before insertion
        TerminalPaneRuntime? live = !string.IsNullOrWhiteSpace(target.TargetPaneId)
            ? _paneRegistry.GetTerminal(target.TargetPaneId)
            : null;
        if (live is null || live.Session.HasExited ||
            !string.Equals(live.WorkspaceId, target.WorkspaceId, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(target.TargetSessionId) && !string.Equals(live.SessionId, target.TargetSessionId, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = $"Navigation rejected: target '{label}' is no longer live in this workspace.";
            return;
        }
        NavigateTerminalRuntimeToDirectory(live, target.DestinationDirectory);
    }

    private void NavigateWorkspaceTerminalToDirectory(string workspaceId, string dirPath)
    {
        var targets = BuildWorkspaceActionTargets(workspaceId, dirPath);
        if (targets.Count == 0)
        {
            StatusText.Text = "Navigation unavailable: no live terminal pane in this workspace.";
            return;
        }
        if (targets.Count == 1)
        {
            ExecuteValidatedWorkspaceNavigation(targets[0].Target, targets[0].Label);
            return;
        }

        // >1 live terminal in workspace: show explicit target selector with shell, CWD, and readiness
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "SurfacePanelBrush");
        menu.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        menu.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");

        var headerItem = new MenuItem { Header = $"Select target terminal for CD -> {Path.GetFileName(dirPath)}", IsEnabled = false };
        menu.Items.Add(headerItem);
        menu.Items.Add(new Separator());

        foreach (var entry in targets)
        {
            var captured = entry;
            string shortCwd = string.IsNullOrWhiteSpace(entry.Cwd) ? "" : $" \u00B7 {entry.Cwd}";
            string statusTag = entry.IsReady ? "Ready" : $"Blocked: {entry.ReadinessSummary}";
            var mi = new MenuItem
            {
                Header = $"{entry.Label} ({entry.ShellProfile}){shortCwd} [{statusTag}]"
            };
            AutomationProperties.SetName(mi, $"Target {entry.Label} ({statusTag})");
            mi.Click += (_, _) => ExecuteValidatedWorkspaceNavigation(captured.Target, captured.Label);
            menu.Items.Add(mi);
        }

        menu.PlacementTarget = WorkspaceViewport;
        menu.Placement = PlacementMode.MousePoint;
        _activeWorkspaceMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWorkspaceMenu, menu))
                _activeWorkspaceMenu = null;
        };
        menu.IsOpen = true;
        StatusText.Text = $"Choose which of the {targets.Count} workspace terminals should navigate to {dirPath}.";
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
        if (res.Succeeded)
        {
            SyncActiveWorkspaceView(focusActivePane: true);
            StatusText.Text = $"Opened terminal pane in {dirPath}";
            return;
        }

        // Explain split limit before offering top-level workspace tab fallback
        string reason = res.Message ?? $"Workspace '{ws.Name}' reached its split limit.";
        StatusText.Text = reason;
        ShowDarkConfirmation(
            "Workspace Split Limit Reached",
            $"{reason}\n\nOpen a new top-level workspace tab in '{dirPath}' instead?",
            "Open New Tab",
            () => OpenNewTab(_effectiveSettings.Startup.ResolveShellProfile(), dirPath));
    }

    internal sealed record EditorOpenOutcome(
        bool Ok,
        EditorLaunchStatus Status,
        string? Error,
        string? PaneId,
        string? SessionId,
        int? Pid,
        string? RequestedWorkingDirectory,
        string? ActualWorkingDirectory,
        string? TargetFilePath);

    private EditorOpenOutcome OpenEditorPaneInWorkspace(string workspaceId, string? targetPath = null, string? explicitCwd = null, int? targetLineNumber = null, int? targetColumn = null)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null)
            return new EditorOpenOutcome(false, EditorLaunchStatus.EditorLaunchFailed, $"Workspace '{workspaceId}' not found.", null, null, null, explicitCwd, null, targetPath);

        string? validatedTarget = null;
        string? cwd = null;
        if (!string.IsNullOrWhiteSpace(explicitCwd))
        {
            if (!NeovimEditorService.TryValidateWorkingDirectory(explicitCwd, out string normDir, out string? dirErr))
            {
                StatusText.Text = dirErr ?? "Invalid editor working directory.";
                return new EditorOpenOutcome(false, EditorLaunchStatus.EditorLaunchFailed, dirErr ?? "Invalid editor working directory.", null, null, null, explicitCwd, null, targetPath);
            }
            cwd = normDir;
        }

        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            if (!NeovimEditorService.TryValidateEditorTargetPath(targetPath, out string norm, out string? pathErr))
            {
                StatusText.Text = pathErr ?? "Invalid editor target path.";
                return new EditorOpenOutcome(false, EditorLaunchStatus.EditorLaunchFailed, pathErr ?? "Invalid editor target path.", null, null, null, explicitCwd, null, targetPath);
            }
            if (Directory.Exists(norm))
            {
                cwd = norm;
                validatedTarget = null;
            }
            else
            {
                validatedTarget = norm;
                cwd ??= Path.GetDirectoryName(norm);
            }
        }

        // Safe reuse: if a live Neovim editor pane in this workspace is already open to the exact same file
        // and no specific line jump was requested, focus it instead of spawning a duplicate session or discarding buffers.
        if (!string.IsNullOrWhiteSpace(validatedTarget) && (!targetLineNumber.HasValue || targetLineNumber.Value <= 0))
        {
            foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
            {
                foreach (WorkspacePaneDescriptor p in group.Tabs)
                {
                    if (p.PaneType != WorkspacePaneType.Editor) continue;
                    TerminalPaneRuntime? existingEd = _paneRegistry.GetTerminal(p.PaneId);
                    if (existingEd is null || !existingEd.IsEditor || existingEd.Session.HasExited) continue;
                    string? existingFile = existingEd.Session.EditorTargetFilePath ?? p.TargetFilePath;
                    if (!string.IsNullOrWhiteSpace(existingFile)
                        && string.Equals(Path.GetFullPath(existingFile), Path.GetFullPath(validatedTarget), StringComparison.OrdinalIgnoreCase))
                    {
                        _workspaceEngine.SwitchInternalTab(ws, group.GroupId, p.PaneId);
                        if (string.Equals(_workspaceEngine.ActiveWorkspaceId, ws.WorkspaceId, StringComparison.OrdinalIgnoreCase))
                            SyncActiveWorkspaceView(focusActivePane: true);
                        StatusText.Text = $"Focused existing Neovim tab for {Path.GetFileName(validatedTarget)} (PID {existingEd.Session.ProcessId}).";
                        return new EditorOpenOutcome(
                            Ok: true,
                            Status: EditorLaunchStatus.EditorProcessStarted,
                            Error: null,
                            PaneId: p.PaneId,
                            SessionId: existingEd.SessionId,
                            Pid: existingEd.Session.ProcessId,
                            RequestedWorkingDirectory: cwd,
                            ActualWorkingDirectory: existingEd.CurrentWorkingDirectory,
                            TargetFilePath: existingFile);
                    }
                }
            }
        }

        // Scope directory fallback strictly to the explicitly targeted workspace (never another workspace's active terminal).
        cwd ??= GetPreferredTerminalForWorkspace(workspaceId)?.CurrentWorkingDirectory ?? ResolveWorkspaceRootForPane(workspaceId);
        string title = validatedTarget is not null
            ? (targetLineNumber is > 0 ? $"Neovim · {Path.GetFileName(validatedTarget)}:{targetLineNumber.Value}" : $"Neovim · {Path.GetFileName(validatedTarget)}")
            : "Neovim";

        // R8.1E.1 F-05: Route exact failure-line navigation through EditorFailureNavigator.PlanNavigation

        // so dirty buffers are never overwritten and unknown lines never silently default to line 1.

        if (!string.IsNullOrWhiteSpace(validatedTarget) && targetLineNumber is > 0)

        {

            var existingStates = new List<ExistingEditorPaneState>();

            foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))

            {

                foreach (WorkspacePaneDescriptor p in group.Tabs)

                {

                    if (p.PaneType != WorkspacePaneType.Editor) continue;

                    TerminalPaneRuntime? ed = _paneRegistry.GetTerminal(p.PaneId);

                    if (ed is null || !ed.IsEditor || ed.Session.HasExited) continue;

                    existingStates.Add(new ExistingEditorPaneState(p.PaneId, ed.Session.EditorTargetFilePath ?? p.TargetFilePath, ws.ProjectRootPath, HasUnsavedChanges: false, BufferState: EditorBufferState.Unknown));

                }

            }

            EditorNavigationPlan navPlan = EditorFailureNavigator.PlanNavigation(
                validatedTarget, targetLineNumber, column: targetColumn is > 0 ? targetColumn : null, projectRoot: ws.ProjectRootPath,
                existingPanes: existingStates, returnFocusPaneId: _activeTerminalRuntime?.PaneId ?? ws.ActiveGroupId);
            if (navPlan.Decision is EditorNavigationDecisionKind.RejectedSensitiveOrInvalid or EditorNavigationDecisionKind.RejectedMissingLine)

            {

                StatusText.Text = navPlan.Message ?? "Editor failure navigation rejected.";

                return new EditorOpenOutcome(false, EditorLaunchStatus.EditorLaunchFailed, navPlan.Message ?? "Editor navigation rejected.", null, null, null, cwd, null, validatedTarget);

            }

            if (navPlan.Decision is EditorNavigationDecisionKind.OfferExplicitAlternativeForDirtyBuffer or EditorNavigationDecisionKind.OfferExplicitAlternativeForUnknownBuffer)

            {

                StatusText.Text = navPlan.Message ?? "Existing editor buffer state cannot be safely replaced; existing session preserved.";

                return new EditorOpenOutcome(false, EditorLaunchStatus.EditorLaunchFailed, navPlan.Message ?? "Existing editor session preserved.", navPlan.TargetPaneId, null, null, cwd, null, validatedTarget);

            }

        }



        // Pre-flight launch plan BEFORE mutating workspace panes so missing nvim/config fails honestly.
        NeovimLaunchPlan preflight = NeovimEditorService.BuildLaunchPlan(workingDirectory: cwd, targetFilePath: validatedTarget, useWorkCtlConfig: true, targetLineNumber: targetLineNumber);
        if (!preflight.Ready)
        {
            string errMsg = preflight.ErrorMessage ?? "Neovim editor is unavailable.";
            StatusText.Text = errMsg;
            return new EditorOpenOutcome(false, EditorLaunchStatus.EditorUnavailable, errMsg, null, null, null, cwd, null, validatedTarget);
        }

        // Try adding as an internal tab to an existing Editor pane group first, otherwise split
        PaneTabGroup? existingEditorGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .FirstOrDefault(g => g.Tabs.Any(t => t.PaneType == WorkspacePaneType.Editor));

        WorkspaceOperationResult res = existingEditorGroup is not null
            ? _workspaceEngine.AddInternalTab(ws, existingEditorGroup.GroupId, WorkspacePaneType.Editor, title: title, workingDirectory: cwd)
            : _workspaceEngine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.Editor, workingDirectory: cwd);

        if (!res.Succeeded || string.IsNullOrWhiteSpace(res.AffectedPaneId))
        {
            string msg = res.Message ?? "Could not open Neovim editor pane.";
            StatusText.Text = msg;
            return new EditorOpenOutcome(false, EditorLaunchStatus.EditorLaunchFailed, msg, null, null, null, cwd, null, validatedTarget);
        }

        if (targetLineNumber is > 0)
            _pendingEditorLineByPaneId[res.AffectedPaneId] = targetLineNumber.Value;

        _workspaceEngine.UpdatePaneMetadata(ws, res.AffectedPaneId, title: title, workingDirectory: cwd, targetFilePath: validatedTarget);
        if (string.Equals(_workspaceEngine.ActiveWorkspaceId, ws.WorkspaceId, StringComparison.OrdinalIgnoreCase))
        {
            SyncActiveWorkspaceView(focusActivePane: true);
        }
        else
        {
            // Target workspace is inactive: materialize the editor runtime directly without disturbing the active workspace.
            (_, WorkspacePaneDescriptor? createdPane) = _workspaceEngine.FindPaneById(ws, res.AffectedPaneId);
            if (createdPane is not null)
                ResolveOrCreatePaneRuntime(ws, createdPane);
            RebuildTabStrip();
            _services.NotifyLiveStateChanged();
        }

        // Verify actual live Neovim process identity; never report success if a recovery/unavailable card was mounted.
        TerminalPaneRuntime? liveEditor = _paneRegistry.GetTerminal(res.AffectedPaneId);
        if (liveEditor is null || !liveEditor.IsEditor || liveEditor.Session.HasExited || liveEditor.Session.ProcessId <= 0)
        {
            string failMsg = "Editor pane was created, but the Neovim process failed to start or exited immediately.";
            // Roll back the failed newly created editor pane descriptor and any partial runtime without touching unrelated sessions.
            _pendingEditorLineByPaneId.Remove(res.AffectedPaneId);
            _paneRegistry.DisposePane(res.AffectedPaneId);
            _workspaceEngine.ClosePane(ws, res.AffectedPaneId);
            if (string.Equals(_workspaceEngine.ActiveWorkspaceId, ws.WorkspaceId, StringComparison.OrdinalIgnoreCase))
                SyncActiveWorkspaceView(focusActivePane: false);
            else
            {
                RebuildTabStrip();
                _services.NotifyLiveStateChanged();
            }
            StatusText.Text = failMsg;
            return new EditorOpenOutcome(false, EditorLaunchStatus.EditorLaunchFailed, failMsg, null, null, null, cwd, null, validatedTarget);
        }

        StatusText.Text = validatedTarget is not null
            ? $"Opened {Path.GetFileName(validatedTarget)} in Neovim (PID {liveEditor.Session.ProcessId})."
            : $"Opened Neovim editor in {liveEditor.CurrentWorkingDirectory} (PID {liveEditor.Session.ProcessId}).";
        return new EditorOpenOutcome(
            Ok: true,
            Status: EditorLaunchStatus.EditorProcessStarted,
            Error: null,
            PaneId: res.AffectedPaneId,
            SessionId: liveEditor.SessionId,
            Pid: liveEditor.Session.ProcessId,
            RequestedWorkingDirectory: cwd,
            ActualWorkingDirectory: liveEditor.CurrentWorkingDirectory,
            TargetFilePath: liveEditor.Session.EditorTargetFilePath ?? validatedTarget);
    }

    private (bool Ok, string? Error, string? PaneId, string? PreviewKindName) OpenPreviewPaneInWorkspace(
        string workspaceId,
        string filePath,
        string? runId = null,
        string? projectId = null,
        string? projectRoot = null,
        string? l4RunId = null,
        long contextGeneration = 0)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null)
            return (false, $"Workspace '{workspaceId}' not found.", null, null);

        string? effectiveProjectId = !string.IsNullOrWhiteSpace(projectId) ? projectId : ws.ProjectId;
        string? effectiveProjectRoot = !string.IsNullOrWhiteSpace(projectRoot) ? projectRoot : ws.ProjectRootPath;
        long effectiveGen = contextGeneration > 0 ? contextGeneration : ws.ContextGeneration;

        if (string.IsNullOrWhiteSpace(filePath))
            return (false, "Preview file path is required.", null, null);

        // Fast zero-content-read path/policy preflight on UI thread; actual file read, header check,
        // and image/text decoding execute asynchronously off the UI thread inside VisualPreviewPaneControl.
        VisualPreviewResult preCheck = VisualPreviewService.PreflightValidate(filePath);
        if (!preCheck.Succeeded)
        {
            string errMsg = preCheck.ErrorMessage ?? $"Preview target rejected ({preCheck.Kind}).";
            StatusText.Text = errMsg;
            return (false, errMsg, null, preCheck.Kind.ToString());
        }

        string fullPath = preCheck.FilePath;
        string kindName = preCheck.Kind.ToString();

        bool isActiveWs = string.Equals(_workspaceEngine.ActiveWorkspaceId, ws.WorkspaceId, StringComparison.OrdinalIgnoreCase);

        foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
        {
            WorkspacePaneDescriptor? existingPreview = group.Tabs.FirstOrDefault(t => t.PaneType == WorkspacePaneType.VisualPreview);
            if (existingPreview is not null)
            {
                _pendingPreloadedPreviewByPaneId.Remove(existingPreview.PaneId);
                _workspaceEngine.UpdatePaneMetadata(
                    ws,
                    existingPreview.PaneId,
                    projectId: effectiveProjectId,
                    workingDirectory: effectiveProjectRoot,
                    targetFilePath: fullPath,
                    previewRunId: runId,
                    clearPreviewRunId: string.IsNullOrWhiteSpace(runId),
                    previewProjectRoot: effectiveProjectRoot,
                    clearPreviewProjectRoot: string.IsNullOrWhiteSpace(effectiveProjectRoot),
                    previewL4RunId: l4RunId,
                    clearPreviewL4RunId: string.IsNullOrWhiteSpace(l4RunId),
                    previewContextGeneration: effectiveGen);
                _workspaceEngine.SwitchInternalTab(ws, group.GroupId, existingPreview.PaneId);
                if (isActiveWs)
                {
                    SyncActiveWorkspaceView(focusActivePane: false);
                    SurfacePaneRuntime? surf = _paneRegistry.GetSurface(existingPreview.PaneId);
                    if (surf?.PreviewControl is not null)
                        _ = surf.PreviewControl.LoadFileAsync(fullPath, effectiveProjectId, runId, effectiveProjectRoot, l4RunId, effectiveGen);
                }
                else
                {
                    // Inactive workspace: never disturb active workspace view; dispatch async load if already mounted,
                    // otherwise TargetFilePath + Preview* metadata will trigger async load with full ownership when first mounted.
                    SurfacePaneRuntime? surf = _paneRegistry.GetSurface(existingPreview.PaneId);
                    if (surf?.PreviewControl is not null)
                        _ = surf.PreviewControl.LoadFileAsync(fullPath, effectiveProjectId, runId, effectiveProjectRoot, l4RunId, effectiveGen);
                    RebuildTabStrip();
                    _services.NotifyLiveStateChanged();
                }
                StatusText.Text = $"Loading preview: {Path.GetFileName(fullPath)} ({kindName})...";
                return (true, null, existingPreview.PaneId, kindName);
            }
        }

        string? dir = Path.GetDirectoryName(fullPath);
        string? paneWorkingDir = !string.IsNullOrWhiteSpace(effectiveProjectRoot) ? effectiveProjectRoot : dir;
        WorkspaceOperationResult res = _workspaceEngine.SplitActiveGroup(ws, SplitOrientation.Vertical, WorkspacePaneType.VisualPreview, workingDirectory: paneWorkingDir);
        if (!res.Succeeded || string.IsNullOrWhiteSpace(res.AffectedPaneId))
        {
            string msg = res.Message ?? "Could not open Visual Preview pane.";
            StatusText.Text = msg;
            return (false, msg, null, null);
        }

        _pendingPreloadedPreviewByPaneId.Remove(res.AffectedPaneId);
        _workspaceEngine.UpdatePaneMetadata(
            ws,
            res.AffectedPaneId,
            title: "Preview",
            projectId: effectiveProjectId,
            workingDirectory: paneWorkingDir,
            targetFilePath: fullPath,
            previewRunId: runId,
            clearPreviewRunId: string.IsNullOrWhiteSpace(runId),
            previewProjectRoot: effectiveProjectRoot,
            clearPreviewProjectRoot: string.IsNullOrWhiteSpace(effectiveProjectRoot),
            previewL4RunId: l4RunId,
            clearPreviewL4RunId: string.IsNullOrWhiteSpace(l4RunId),
            previewContextGeneration: effectiveGen);
        if (isActiveWs)
        {
            SyncActiveWorkspaceView(focusActivePane: false);
        }
        else
        {
            // Inactive workspace: keep pending preview owned by this pane until it mounts (or is released on pane/workspace close).
            RebuildTabStrip();
            _services.NotifyLiveStateChanged();
        }
        StatusText.Text = $"Previewing {Path.GetFileName(fullPath)} ({kindName}).";
        return (true, null, res.AffectedPaneId, kindName);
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
            _workspaceEngine.UpdatePaneMetadata(ws, pane.PaneId, shellProfileId: profile.ToString());
            WorkspacePaneDescriptor updatedPane = ws.Root.TabGroup?.ActivePane ?? pane;
            IPaneRuntime runtime = ResolveOrRecoverTerminalPaneRuntime(ws, updatedPane);
            if (runtime is TerminalPaneRuntime terminalRuntime)
            {
                ws.Name = terminalRuntime.Label;
                SetActiveTerminalRuntime(ws.WorkspaceId, terminalRuntime);
            }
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
        StatusText.Text = "Opened Coding Workspace (Focused).";
    }

    private void OpenQuadWorkspacePreset()
    {
        string? startDir = _activeTerminalRuntime?.CurrentWorkingDirectory ?? _initialCwd ?? ResolveDefaultStartingDirectory();
        _workspaceEngine.CreateQuadWorkspacePreset(workingDirectory: startDir);
        SyncActiveWorkspaceView(focusActivePane: true);
        StatusText.Text = "Opened Quad Workspace (4-Pane).";
    }

    private void OpenFullStackWorkspacePreset()
    {
        string? startDir = _activeTerminalRuntime?.CurrentWorkingDirectory ?? _initialCwd ?? ResolveDefaultStartingDirectory();
        _workspaceEngine.CreateFullStackWorkspacePreset(workingDirectory: startDir);
        SyncActiveWorkspaceView(focusActivePane: true);
        StatusText.Text = "Opened Full Stack workstation layout.";
    }

    private void SwitchActiveWorkspacePreset(string targetPreset)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        WorkspaceOperationResult res = _workspaceEngine.SwitchWorkspacePresetPreservingPanes(ws, targetPreset);
        if (res.Succeeded)
        {
            SyncActiveWorkspaceView(focusActivePane: true);
            StatusText.Text = res.Message ?? $"Switched workspace layout to {targetPreset}.";
        }
        else
        {
            // Phase 3.1 Sec 17: Always surface layout switch refusal reason truthfully.
            StatusText.Text = !string.IsNullOrWhiteSpace(res.Message)
                ? res.Message
                : $"Could not switch workspace layout to {targetPreset}.";
        }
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

    private void RequestCloseActivePane(bool preventWindowClose = false)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null) return;
        PaneTabGroup? activeGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .FirstOrDefault(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
        if (activeGroup?.ActivePane is { } pane)
            RequestClosePane(pane.PaneId, preventWindowClose: preventWindowClose);
    }

    private void RequestClosePane(string paneId, bool bypassRunningConfirm = false, bool preventWindowClose = false)
    {
        WorkspaceTabState? ws = null;
        if (_paneRegistry.TryGet(paneId, out IPaneRuntime? paneRt) && paneRt is not null)
            ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, paneRt.WorkspaceId, StringComparison.OrdinalIgnoreCase));
        ws ??= _workspaceEngine.Workspaces.FirstOrDefault(w => _workspaceEngine.FindPaneById(w, paneId).Pane is not null);
        // Never fall back to _workspaceEngine.ActiveWorkspace: a stale callback after pane/workspace close,
        // docking, bulk close, or confirmation cancellation must return safely without touching another workspace.
        if (ws is null) return;
        bool isActiveWorkspace = string.Equals(ws.WorkspaceId, _workspaceEngine.ActiveWorkspaceId, StringComparison.OrdinalIgnoreCase);

        if (preventWindowClose &&
            _workspaceEngine.Workspaces.Count == 1 &&
            DynamicWorkspaceEngine.CountPanes(ws.Root) <= 1)
        {
            StatusText.Text = "Last remaining tab in window — use Alt+F4 or the window close button to exit WorkCtl.";
            return;
        }

        if (!bypassRunningConfirm &&
            _paneRegistry.GetTerminal(paneId) is { } termRuntime && !termRuntime.Session.HasExited)
        {
            if (termRuntime.IsEditor)
            {
                var editorCloseDecision = EditorCloseSafeguard.EvaluateClose(
                    [new ExistingEditorPaneState(termRuntime.PaneId, termRuntime.Session.EditorTargetFilePath, ws.ProjectRootPath, HasUnsavedChanges: false, BufferState: EditorBufferState.Unknown)],
                    confirmCloseActiveEditor: _effectiveSettings.Startup.ConfirmCloseActiveEditor,
                    confirmCloseRunningTab: _effectiveSettings.Startup.ConfirmCloseRunningTab);
                if (editorCloseDecision.RequiresConfirmation)
                {
                    string capturedPaneId = paneId;
                    _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "editor.close_confirm_prompted", "prompted");
                    ShowDarkConfirmation(
                        "Confirm Close Neovim Editor",
                        $"{termRuntime.Label} is active ({editorCloseDecision.Reason ?? "unsaved buffer state cannot be verified without RPC"}).\n\nUse :w or :wq inside Neovim to save first, or discard and close this editor pane?",
                        "Close Editor Pane",
                        () => RequestClosePane(capturedPaneId, bypassRunningConfirm: true, preventWindowClose: preventWindowClose));
                    return;
                }
            }
            else if (_effectiveSettings.Startup.ConfirmCloseRunningTab && EvaluateTerminalRuntime(termRuntime).ShouldConfirmTabClose)
            {
                string capturedPaneId = paneId;
                _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "pane.close_confirm_prompted", "prompted");
                ShowDarkConfirmation(
                    "Confirm Close Running Pane",
                    $"{termRuntime.Label} appears to have a running command or active child process.\n\nClose this pane anyway?",
                    "Close Pane",
                    () => RequestClosePane(capturedPaneId, bypassRunningConfirm: true, preventWindowClose: preventWindowClose));
                return;
            }
        }

        (bool closed, WorkspacePaneDescriptor? removed, _) = _workspaceEngine.ClosePane(ws, paneId);
        if (!closed) return;
        _pendingPreloadedPreviewByPaneId.Remove(paneId);
        _pendingEditorLineByPaneId.Remove(paneId);
        if (_paneRegistry.GetTerminal(paneId) is TerminalPaneRuntime closingTerm)
        {
            _services.SessionIntelligence.UnregisterSession(closingTerm.SessionId);
            ClearActiveFailureStatusHintIfNeeded(_failureHintTracker.HandleSessionClosed(closingTerm.SessionId));
        }
        _paneRegistry.GetSurface(paneId)?.PreviewControl?.CancelPendingLoad();
        _paneRegistry.DisposePane(paneId);
        if (removed is not null && string.Equals(_activeTerminalRuntime?.PaneId, removed.PaneId, StringComparison.OrdinalIgnoreCase))
            _activeTerminalRuntime = null;

        _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "pane.closed", "ok");
        if (_workspaceEngine.Workspaces.Count == 0) { _bypassWindowCloseConfirm = true; Close(); return; }
        if (isActiveWorkspace)
            SyncActiveWorkspaceView(focusActivePane: true);
        else
        {
            RebuildTabStrip();
            _services.NotifyLiveStateChanged();
        }
    }

    private void RequestCloseWorkspace(string workspaceId, bool bypassRunningConfirm = false)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null) return;

        if (!bypassRunningConfirm && (_effectiveSettings.Startup.ConfirmCloseActiveEditor || _effectiveSettings.Startup.ConfirmCloseRunningTab))
        {
            List<TerminalPaneRuntime> liveTerminals = _paneRegistry.GetTerminalsInWorkspace(workspaceId)
                .Where(t => !t.Session.HasExited)
                .ToList();
            List<ExistingEditorPaneState> liveEditors = liveTerminals
                .Where(t => t.IsEditor)
                .Select(t => new ExistingEditorPaneState(t.PaneId, t.Session.EditorTargetFilePath, ws.ProjectRootPath, HasUnsavedChanges: false, BufferState: EditorBufferState.Unknown))
                .ToList();
            EditorCloseDecision editorCloseDecision = EditorCloseSafeguard.EvaluateClose(
                liveEditors,
                confirmCloseActiveEditor: _effectiveSettings.Startup.ConfirmCloseActiveEditor,
                confirmCloseRunningTab: _effectiveSettings.Startup.ConfirmCloseRunningTab);
            List<TerminalPaneRuntime> busy = liveTerminals
                .Where(t => (t.IsEditor && editorCloseDecision.RequiresConfirmation) ||
                     (!t.IsEditor && _effectiveSettings.Startup.ConfirmCloseRunningTab && EvaluateTerminalRuntime(t).ShouldConfirmTabClose))
                .ToList();
            if (busy.Count > 0)
            {
                string capturedWsId = workspaceId;
                int editorCount = busy.Count(t => t.IsEditor);
                string names = string.Join(", ", busy.Select(t => t.Label));
                string detail = editorCount > 0
                    ? $"Workspace '{ws.Name}' has {editorCount} active Neovim editor pane(s) ({editorCloseDecision.Reason ?? "unsaved buffer state cannot be verified without RPC"}) and {busy.Count} active session(s) ({names}).\n\nSave with :w/:wq first, or close this workspace and terminate its sessions?"
                    : $"Workspace '{ws.Name}' has {busy.Count} active terminal session(s) ({names}).\n\nClose this workspace and terminate its sessions?";
                ShowDarkConfirmation(
                    editorCount > 0 ? "Confirm Close Workspace With Active Editor" : "Confirm Close Running Workspace",
                    detail,
                    "Close Workspace",
                    () => RequestCloseWorkspace(capturedWsId, bypassRunningConfirm: true));
                return;
            }
        }

        foreach (PaneTabGroup grp in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
        {
            foreach (WorkspacePaneDescriptor p in grp.Tabs)
            {
                _pendingPreloadedPreviewByPaneId.Remove(p.PaneId);
                _pendingEditorLineByPaneId.Remove(p.PaneId);
                _paneRegistry.GetSurface(p.PaneId)?.PreviewControl?.CancelPendingLoad();
            }
        }
        _workspaceEngine.CloseWorkspace(workspaceId);
        _services.SessionIntelligence.UnregisterWorkspace(workspaceId);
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
            {
                _activeTerminalRuntime = GetPreferredTerminalForWorkspace(ws.WorkspaceId);
                ClearActiveFailureStatusHintIfNeeded(_failureHintTracker.HandleActivePaneChanged(_activeTerminalRuntime?.SessionId, _activeTerminalRuntime?.PaneId));
            }
        }
        else
        {
            _activeTerminalRuntime = null;
            ClearActiveFailureStatusHintIfNeeded(_failureHintTracker.HandleActivePaneChanged(null, null));
        }

        RebuildTabStrip();
        if (_activeTerminalRuntime is not null) UpdateProfileFooter(_activeTerminalRuntime);
        else TxtProfileInfo.Text = ws is not null ? $"{ws.Name} · Surface" : "No Workspace";
        UpdateWindowTitle();
        RefreshGuideOverlayIfOpen();
        RevalidateAssistantInsertUi();
        _services.NotifyLiveStateChanged();
        if (focusActivePane)
            FocusActivePane();
    }

    private void SetActiveTerminalRuntime(string workspaceId, TerminalPaneRuntime runtime)
    {
        _activeTerminalRuntime = runtime;
        ClearActiveFailureStatusHintIfNeeded(_failureHintTracker.HandleActivePaneChanged(runtime.SessionId, runtime.PaneId));
        _lastActiveTerminalByWorkspace[workspaceId] = runtime.PaneId;
        runtime.Dirty = true;
        UpdateWindowTitle();
    }

    private void SyncLivePaneMetadataBeforeSave()
    {
        foreach (WorkspaceTabState ws in _workspaceEngine.Workspaces)
        {
            foreach (TerminalPaneRuntime term in _paneRegistry.GetTerminalsInWorkspace(ws.WorkspaceId))
            {
                _workspaceEngine.UpdatePaneMetadata(
                    ws,
                    term.PaneId,
                    title: term.Label,
                    workingDirectory: term.CurrentWorkingDirectory,
                    shellProfileId: term.Profile.ToString(),
                    shellExecutable: term.Session.ShellExecutable,
                    targetFilePath: term.Session.EditorTargetFilePath);
            }

            var previewUpdates = new List<(string PaneId, string FilePath, string? RunId)>();
            foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
            {
                foreach (WorkspacePaneDescriptor pane in group.Tabs)
                {
                    if (_paneRegistry.GetSurface(pane.PaneId)?.PreviewControl is { } prev &&
                        !string.IsNullOrWhiteSpace(prev.CurrentFilePath))
                    {
                        previewUpdates.Add((pane.PaneId, prev.CurrentFilePath, prev.PreviewRunId));
                    }
                }
            }

            foreach ((string paneId, string filePath, string? runId) in previewUpdates)
            {
                _workspaceEngine.UpdatePaneMetadata(
                    ws,
                    paneId,
                    targetFilePath: filePath,
                    previewRunId: runId,
                    clearPreviewRunId: string.IsNullOrWhiteSpace(runId));
            }
        }
    }

    private void SaveWorkspaceLayoutsToSettings(bool silent = false)
        => SaveNamedWorkspaceLayout("Default", silent: silent, overwriteSameNameConflict: false);

    private void SyncKnownNamedLayoutRevisions(WorkCtlSettings settings)
    {
        _namedLayoutRevisionTracker.InitializeFromStartupSettings(settings);
    }

    private void SaveNamedWorkspaceLayout(string layoutName, bool silent = false, bool overwriteSameNameConflict = false, long? authorizedOverwriteRevision = null)
    {
        if (_workspaceEngine.Workspaces.Count == 0) return;
        SyncLivePaneMetadataBeforeSave();

        int activeIdx = 0;
        for (int i = 0; i < _workspaceEngine.Workspaces.Count; i++)
        {
            if (string.Equals(_workspaceEngine.Workspaces[i].WorkspaceId, _workspaceEngine.ActiveWorkspaceId, StringComparison.OrdinalIgnoreCase))
            { activeIdx = i; break; }
        }

        long expectedLayoutRev = _namedLayoutRevisionTracker.GetExpectedRevision(layoutName);

        var namedLayout = new PersistedNamedLayout
        {
            Name = layoutName,
            Revision = expectedLayoutRev,
            Workspaces = _workspaceEngine.Workspaces.Select(w => _workspaceEngine.ExportMetadata(w)).ToList(),
            ActiveWorkspaceIndex = activeIdx,
            UpdatedUtc = DateTimeOffset.UtcNow,
            SourceWindowId = _windowId
        };

        SettingsSaveResult save = _settingsStore.SaveNamedLayout(
            layoutName,
            namedLayout,
            _loadedSettingsRevision,
            overwriteSameNameConflict,
            expectedLayoutRevision: expectedLayoutRev,
            authorizedOverwriteRevision: authorizedOverwriteRevision);

        if (save.IsBusy)
        {
            if (!silent)
                StatusText.Text = save.ErrorMessage ?? $"Settings file is busy; retry saving layout '{layoutName}' shortly.";
            return;
        }

        if (save.ConflictDetected && !overwriteSameNameConflict)
        {
            string capturedName = layoutName;
            long conflictingDiskRev = save.DiskLayoutRevision;
            StatusText.Text = save.ErrorMessage ?? $"Layout '{layoutName}' was modified on disk (rev {conflictingDiskRev}).";
            ShowDarkConfirmation(
                "Named Layout Conflict",
                $"{save.ErrorMessage}\n\nOverwrite '{layoutName}' (disk revision {conflictingDiskRev}) with this window's current layout?",
                "Overwrite Layout",
                () =>
                {
                    SettingsLoadResult refreshed = _settingsStore.Load();
                    if (refreshed.IsBusy)
                    {
                        StatusText.Text = "Settings file is busy; retry overwriting the layout shortly.";
                        return;
                    }
                    _loadedSettingsRevision = refreshed.Settings.Revision;
                    SaveNamedWorkspaceLayout(capturedName, silent: false, overwriteSameNameConflict: true, authorizedOverwriteRevision: conflictingDiskRev);
                });
            return;
        }

        if (save.Succeeded)
        {
            SettingsLoadResult reloaded = _settingsStore.Load();
            if (!reloaded.IsBusy)
            {
                _effectiveSettings = reloaded.Settings;
                _loadedSettingsRevision = reloaded.Settings.Revision;
                RefreshShortcutLookupSnapshot();
                UpdateTopBarTooltips(_effectiveSettings.Shortcuts);
            }
            // F-01: Update ONLY the saved layout's tracked revision; never silently advance unrelated layouts.
            _namedLayoutRevisionTracker.RecordSavedLayout(layoutName, save.SavedLayoutRevision);
        }

        if (!silent)
            StatusText.Text = save.Succeeded
                ? $"Saved named layout '{layoutName}' ({_workspaceEngine.Workspaces.Count} workspace(s), layout rev {save.SavedLayoutRevision}, settings rev {save.SavedRevision}; startup restore unchanged; commands never replayed)."
                : $"Could not save workspace layout: {save.ErrorMessage}";
    }

    private void RestoreNamedWorkspaceLayout(string layoutName)
    {
        SettingsLoadResult fresh = _settingsStore.Load();
        if (fresh.IsBusy)
        {
            StatusText.Text = $"Settings file is busy; retry restoring layout '{layoutName}' shortly.";
            return;
        }
        _effectiveSettings = fresh.Settings;
        _loadedSettingsRevision = fresh.Settings.Revision;
        RefreshShortcutLookupSnapshot();
        UpdateTopBarTooltips(_effectiveSettings.Shortcuts);

        if (!_effectiveSettings.Layout.NamedLayouts.TryGetValue(layoutName, out PersistedNamedLayout? layout) ||
            layout.Workspaces is not { Count: > 0 })
        {
            StatusText.Text = $"Named layout '{layoutName}' was not found or is empty.";
            return;
        }

        // F-01: Update ONLY the restored layout's tracked revision; never silently advance unrelated layouts.
        _namedLayoutRevisionTracker.RecordLoadedOrRestoredLayout(layoutName, layout.Revision);

        var restoredWorkspaces = new List<WorkspaceTabState>();
        int fallbackCount = 0;
        foreach (PersistedWorkspaceLayout persisted in layout.Workspaces.Take(12))
        {
            (WorkspaceTabState restoredWs, bool usedFallback, _) = _workspaceEngine.RestoreFromPersistedMetadata(persisted);
            restoredWorkspaces.Add(restoredWs);
            if (usedFallback) fallbackCount++;
        }

        if (restoredWorkspaces.Count > 0)
        {
            int targetIdx = Math.Clamp(layout.ActiveWorkspaceIndex, 0, restoredWorkspaces.Count - 1);
            _workspaceEngine.SelectWorkspace(restoredWorkspaces[targetIdx].WorkspaceId);
            SyncActiveWorkspaceView(focusActivePane: true);
            StatusText.Text = fallbackCount > 0
                ? $"Restored named layout '{layoutName}' ({restoredWorkspaces.Count} workspace(s), active #{targetIdx + 1}, {fallbackCount} safe fallback)."
                : $"Restored named layout '{layoutName}' ({restoredWorkspaces.Count} workspace(s), active #{targetIdx + 1}, fresh sessions).";
        }
    }

    private void ToggleRestoreLayoutOnStartup()
    {
        SettingsLoadResult fresh = _settingsStore.Load();
        WorkCtlSettings updated = fresh.Settings.Clone();
        bool nextState = !updated.Layout.RestoreWorkspaceLayoutOnStartup;
        updated.Layout.RestoreWorkspaceLayoutOnStartup = nextState;
        updated.Layout.RestoreLayoutOnStartup = nextState;
        if (nextState && string.IsNullOrWhiteSpace(updated.Layout.StartupWorkspaceLayoutName))
            updated.Layout.StartupWorkspaceLayoutName = updated.Layout.NamedLayouts.ContainsKey("Default")
                ? "Default"
                : updated.Layout.NamedLayouts.Keys.FirstOrDefault() ?? "Default";

        SettingsSaveResult save = _settingsStore.Save(updated, fresh.Settings.Revision, forceOverwrite: false);
        if (save.Succeeded)
        {
            _effectiveSettings = updated;
            _loadedSettingsRevision = save.SavedRevision;
            RefreshShortcutLookupSnapshot();
            StatusText.Text = nextState
                ? $"Restore layout on startup ENABLED (layout: '{updated.Layout.StartupWorkspaceLayoutName}')."
                : "Restore layout on startup DISABLED.";
        }
        else
        {
            StatusText.Text = $"Could not update startup restore setting: {save.ErrorMessage}";
        }
    }

    private bool TryRestoreSavedLayoutsOnStartup()
    {
        bool restoreEnabled = _effectiveSettings.Layout.RestoreWorkspaceLayoutOnStartup || _effectiveSettings.Layout.RestoreLayoutOnStartup;
        if (!_restoreSavedLayoutOnStartup || !restoreEnabled)
            return false;

        List<PersistedWorkspaceLayout>? toRestore = null;
        int activeIdx = _effectiveSettings.Layout.ActiveWorkspaceIndex;
        string? layoutLabel = null;

        string targetName = !string.IsNullOrWhiteSpace(_effectiveSettings.Layout.StartupWorkspaceLayoutName)
            ? _effectiveSettings.Layout.StartupWorkspaceLayoutName!
            : "Default";

        if (_effectiveSettings.Layout.NamedLayouts.TryGetValue(targetName, out PersistedNamedLayout? named) &&
            named.Workspaces is { Count: > 0 })
        {
            toRestore = named.Workspaces;
            activeIdx = named.ActiveWorkspaceIndex;
            layoutLabel = named.Name;
        }
        else if (_effectiveSettings.Layout.SavedWorkspaces is { Count: > 0 })
        {
            toRestore = _effectiveSettings.Layout.SavedWorkspaces;
            layoutLabel = "Legacy Saved";
        }

        if (toRestore is not { Count: > 0 })
            return false;

        int restoredCount = 0, fallbackCount = 0;
        foreach (PersistedWorkspaceLayout persisted in toRestore.Take(12))
        {
            (_, bool usedFallback, _) = _workspaceEngine.RestoreFromPersistedMetadata(persisted);
            restoredCount++;
            if (usedFallback) fallbackCount++;
        }
        if (restoredCount == 0) return false;

        int targetIdx = Math.Clamp(activeIdx, 0, _workspaceEngine.Workspaces.Count - 1);
        _workspaceEngine.SelectWorkspace(_workspaceEngine.Workspaces[targetIdx].WorkspaceId);
        SyncActiveWorkspaceView(focusActivePane: true);
        StatusText.Text = fallbackCount > 0
            ? $"Restored '{layoutLabel}' ({restoredCount} workspace(s), {fallbackCount} safe fallback)."
            : $"Restored '{layoutLabel}' ({restoredCount} workspace(s) with fresh sessions).";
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

        if (_workspaceEngine.ActiveWorkspace is not null)
        {
            AddItem("Switch Layout: Terminal (Preserve Sessions)", () => SwitchActiveWorkspacePreset("Terminal"), "Switch to Terminal Layout");
            AddItem("Switch Layout: Coding (Preserve Sessions)", () => SwitchActiveWorkspacePreset("Coding"), "Switch to Coding Layout");
            AddItem("Switch Layout: Full Stack (Preserve Sessions)", () => SwitchActiveWorkspacePreset("FullStack"), "Switch to Full Stack Layout");
            menu.Items.Add(new Separator());
        }
        AddItem("New Workspace: Terminal", () => OpenPresetWorkspace(WorkspacePresetKind.DefaultTerminal), "New Terminal Workspace");
        AddItem("New Workspace: Coding", OpenCodingWorkspacePreset, "New Coding Workspace");
        AddItem("New Workspace: Full Stack", OpenFullStackWorkspacePreset, "New Full Stack Workspace");
        AddItem("New Workspace: Dual Terminal", () => OpenPresetWorkspace(WorkspacePresetKind.DualTerminal));
        AddItem("New Workspace: Project Workspace", () => OpenPresetWorkspace(WorkspacePresetKind.ProjectWorkspace));
        menu.Items.Add(new Separator());
        AddItem("Split Pane Right (Alt+Shift+V)", () => SplitActivePane(SplitOrientation.Vertical), "Split Pane Right");
        AddItem("Split Pane Down (Alt+Shift+H)", () => SplitActivePane(SplitOrientation.Horizontal), "Split Pane Down");
        AddItem("Add Editor Pane (Neovim)", () => SplitActivePane(SplitOrientation.Vertical, WorkspacePaneType.Editor));
        AddItem("Add Files Pane", () => SplitActivePane(SplitOrientation.Vertical, WorkspacePaneType.Files));
        AddItem("Add Projects Pane", () => SplitActivePane(SplitOrientation.Vertical, WorkspacePaneType.Projects));
        AddItem("Add Verification Pane (UTAVO/ULVO)", () => SplitActivePane(SplitOrientation.Vertical, WorkspacePaneType.Verification));
        AddItem("Add Visual Preview Pane", () => SplitActivePane(SplitOrientation.Vertical, WorkspacePaneType.VisualPreview));
        AddItem("Equalize Splits (Alt+Shift+B)", EqualizeActiveWorkspaceSplits, "Equalize Splits");
        menu.Items.Add(new Separator());
        AddItem("Duplicate Workspace Layout", DuplicateActiveWorkspaceLayout);
        AddItem("Save Current Window Snapshot (Default)", () => SaveNamedWorkspaceLayout("Default", silent: false), "Save Workspace Layout");
        string activeWsLayoutName = !string.IsNullOrWhiteSpace(_workspaceEngine.ActiveWorkspace?.ProjectId)
            ? _workspaceEngine.ActiveWorkspace!.ProjectId!
            : (!string.IsNullOrWhiteSpace(_workspaceEngine.ActiveWorkspace?.Name) ? _workspaceEngine.ActiveWorkspace!.Name : "Workspace");
        AddItem($"Save Named Layout as '{activeWsLayoutName}'", () => SaveNamedWorkspaceLayout(activeWsLayoutName, silent: false), "Save Named Layout");

        if (_effectiveSettings.Layout.NamedLayouts.Count > 0)
        {
            var restoreSub = new MenuItem { Header = "Restore Named Layout" };
            foreach (string savedName in _effectiveSettings.Layout.NamedLayouts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                string capturedName = savedName;
                var subMi = new MenuItem { Header = savedName };
                subMi.Click += (_, _) => RestoreNamedWorkspaceLayout(capturedName);
                restoreSub.Items.Add(subMi);
            }
            menu.Items.Add(restoreSub);
        }

        bool restoreOnStart = _effectiveSettings.Layout.RestoreWorkspaceLayoutOnStartup || _effectiveSettings.Layout.RestoreLayoutOnStartup;
        AddItem($"Restore Layout on Startup: {(restoreOnStart ? "ON" : "OFF")}", ToggleRestoreLayoutOnStartup, "Toggle Restore Layout on Startup");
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
        if (_bypassWindowCloseConfirm || _windowClosed)
            return;
        if (!_effectiveSettings.Startup.ConfirmCloseActiveEditor && !_effectiveSettings.Startup.ConfirmCloseRunningTab)
            return;

        List<TerminalPaneRuntime> liveTerminals = _paneRegistry.GetAllTerminals()
            .Where(t => !t.Session.HasExited)
            .ToList();
        List<ExistingEditorPaneState> liveEditors = liveTerminals
            .Where(t => t.IsEditor)
            .Select(t => new ExistingEditorPaneState(t.PaneId, t.Session.EditorTargetFilePath, null, HasUnsavedChanges: false, BufferState: EditorBufferState.Unknown))
            .ToList();
        EditorCloseDecision editorCloseDecision = EditorCloseSafeguard.EvaluateClose(
            liveEditors,
            confirmCloseActiveEditor: _effectiveSettings.Startup.ConfirmCloseActiveEditor,
            confirmCloseRunningTab: _effectiveSettings.Startup.ConfirmCloseRunningTab);

        List<TerminalPaneRuntime> busy = liveTerminals
            .Where(t => (t.IsEditor && editorCloseDecision.RequiresConfirmation) ||
                 (!t.IsEditor && _effectiveSettings.Startup.ConfirmCloseRunningTab && EvaluateTerminalRuntime(t).ShouldConfirmTabClose))
            .ToList();
        if (busy.Count == 0) return;

        e.Cancel = true;
        int editorCount = busy.Count(t => t.IsEditor);
        string names = string.Join(", ", busy.Select(t => t.Label));
        string detail = editorCount > 0
            ? $"This window has {editorCount} active Neovim editor pane(s) ({editorCloseDecision.Reason ?? "unsaved buffer state cannot be verified without RPC"}) and {busy.Count} active session(s) ({names}).\n\nSave with :w/:wq first, or close this window anyway?"
            : $"This window has {busy.Count} running terminal session(s) ({names}).\n\nClose this window anyway?";
        ShowDarkConfirmation(
            editorCount > 0 ? "Confirm Close Window With Active Editor" : "Confirm Close Window",
            detail,
            "Close Window",
            () => { _bypassWindowCloseConfirm = true; Close(); });
    }
}
