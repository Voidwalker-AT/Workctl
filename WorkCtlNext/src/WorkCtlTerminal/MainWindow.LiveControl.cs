using System.Windows;
using WorkCtlNext.Core;
using WorkCtlNext.TerminalEngine;
using WorkCtlNext.Workspaces;
using WorkCtlTerminal.Workspaces;

namespace WorkCtlTerminal;

public partial class MainWindow
{
    internal string WindowId => _windowId;
    internal bool IsWindowClosed => _windowClosed;

    internal object GetLiveWindowSummary()
    {
        WorkspaceTabState? activeWs = _workspaceEngine.ActiveWorkspace;
        PaneTabGroup? activeGroup = activeWs is null
            ? null
            : DynamicWorkspaceEngine.EnumerateGroups(activeWs.Root)
                .FirstOrDefault(g => string.Equals(g.GroupId, activeWs.ActiveGroupId, StringComparison.OrdinalIgnoreCase));

        return new
        {
            windowId = _windowId,
            title = Title,
            isActive = IsActive,
            workspaceCount = _workspaceEngine.Workspaces.Count,
            activeWorkspaceId = activeWs?.WorkspaceId,
            activeWorkspaceName = activeWs?.Name,
            activeGroupId = activeWs?.ActiveGroupId,
            activePaneId = activeGroup?.ActivePane?.PaneId,
            activeSessionId = _activeTerminalRuntime?.SessionId,
            activeWorkingDirectory = _activeTerminalRuntime?.CurrentWorkingDirectory
        };
    }

    internal IReadOnlyList<object> GetLiveWorkspaces()
    {
        var list = new List<object>(_workspaceEngine.Workspaces.Count);
        foreach (WorkspaceTabState ws in _workspaceEngine.Workspaces)
        {
            List<PaneTabGroup> groups = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).ToList();
            int paneCount = groups.Sum(g => g.Tabs.Count);
            PaneTabGroup? activeGroup = groups.FirstOrDefault(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
            list.Add(new
            {
                windowId = _windowId,
                workspaceId = ws.WorkspaceId,
                name = ws.Name,
                isActive = string.Equals(ws.WorkspaceId, _workspaceEngine.ActiveWorkspaceId, StringComparison.OrdinalIgnoreCase),
                groupCount = groups.Count,
                paneCount,
                activeGroupId = ws.ActiveGroupId,
                activePaneId = activeGroup?.ActivePane?.PaneId,
                maximizedPaneId = ws.MaximizedPaneId
            });
        }
        return list;
    }

    internal bool HasWorkspace(string workspaceId)
        => _workspaceEngine.Workspaces.Any(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));

    internal bool HasPane(string paneId)
        => _workspaceEngine.Workspaces.Any(w => _workspaceEngine.FindPaneById(w, paneId).Pane is not null);

    internal bool HasPaneInWorkspace(string workspaceId, string paneId)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        return ws is not null && _workspaceEngine.FindPaneById(ws, paneId).Pane is not null;
    }

    internal bool HasSession(string sessionId)
        => FindPaneIdForSession(sessionId) is not null;

    internal bool HasSessionInWorkspace(string workspaceId, string sessionId)
    {
        WorkspaceTabState? ws = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase));
        if (ws is null) return false;
        foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
        {
            foreach (WorkspacePaneDescriptor pane in group.Tabs)
            {
                _paneRegistry.TryGet(pane.PaneId, out IPaneRuntime? rt);
                string? liveSessionId = (rt as TerminalPaneRuntime)?.SessionId ?? pane.SessionId;
                if (string.Equals(liveSessionId, sessionId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    internal bool HasSessionInPane(string paneId, string sessionId)
    {
        foreach (WorkspaceTabState ws in _workspaceEngine.Workspaces)
        {
            (_, WorkspacePaneDescriptor? pane) = _workspaceEngine.FindPaneById(ws, paneId);
            if (pane is not null)
            {
                _paneRegistry.TryGet(pane.PaneId, out IPaneRuntime? rt);
                string? liveSessionId = (rt as TerminalPaneRuntime)?.SessionId ?? pane.SessionId;
                return string.Equals(liveSessionId, sessionId, StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    internal string? FindPaneIdForSession(string sessionId)
    {
        foreach (WorkspaceTabState ws in _workspaceEngine.Workspaces)
        {
            foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
            {
                foreach (WorkspacePaneDescriptor pane in group.Tabs)
                {
                    _paneRegistry.TryGet(pane.PaneId, out IPaneRuntime? rt);
                    string? liveSessionId = (rt as TerminalPaneRuntime)?.SessionId ?? pane.SessionId;
                    if (string.Equals(liveSessionId, sessionId, StringComparison.OrdinalIgnoreCase))
                        return pane.PaneId;
                }
            }
        }
        return null;
    }

    internal IReadOnlyList<object> GetLivePanes(string? filterWorkspaceId = null)
    {
        var list = new List<object>();
        foreach (WorkspaceTabState ws in _workspaceEngine.Workspaces)
        {
            if (!string.IsNullOrWhiteSpace(filterWorkspaceId) &&
                !string.Equals(ws.WorkspaceId, filterWorkspaceId, StringComparison.OrdinalIgnoreCase))
                continue;

            bool isActiveWs = string.Equals(ws.WorkspaceId, _workspaceEngine.ActiveWorkspaceId, StringComparison.OrdinalIgnoreCase);
            foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
            {
                bool isActiveGroup = isActiveWs && string.Equals(group.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase);
                foreach (WorkspacePaneDescriptor pane in group.Tabs)
                {
                    _paneRegistry.TryGet(pane.PaneId, out IPaneRuntime? rt);
                    TerminalPaneRuntime? termRt = rt as TerminalPaneRuntime;
                    Surfaces.VisualPreviewPaneControl? previewCtrl = rt?.VisualRoot as Surfaces.VisualPreviewPaneControl;
                    list.Add(new
                    {
                        windowId = _windowId,
                        workspaceId = ws.WorkspaceId,
                        groupId = group.GroupId,
                        paneId = pane.PaneId,
                        paneType = pane.PaneType.ToString(),
                        title = termRt?.Label ?? pane.Title,
                        isActive = isActiveGroup && string.Equals(group.ActivePane?.PaneId, pane.PaneId, StringComparison.OrdinalIgnoreCase),
                        sessionId = termRt?.SessionId ?? pane.SessionId,
                        pid = termRt?.Session.ProcessId,
                        hasExited = termRt?.Session.HasExited,
                        workingDirectory = termRt?.CurrentWorkingDirectory ?? pane.WorkingDirectory,
                        targetFilePath = termRt?.Session.EditorTargetFilePath ?? previewCtrl?.CurrentFilePath ?? pane.TargetFilePath,
                        previewState = previewCtrl?.State.ToString(),
                        previewError = previewCtrl?.LastError,
                        renderedWidthPx = previewCtrl?.RenderedWidthPx,
                        renderedHeightPx = previewCtrl?.RenderedHeightPx
                    });
                }
            }
        }
        return list;
    }

    internal IReadOnlyList<object> GetLiveSessions(string? filterWorkspaceId = null)
    {
        var list = new List<object>();
        foreach (WorkspaceTabState ws in _workspaceEngine.Workspaces)
        {
            if (!string.IsNullOrWhiteSpace(filterWorkspaceId) &&
                !string.Equals(ws.WorkspaceId, filterWorkspaceId, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
            {
                foreach (WorkspacePaneDescriptor pane in group.Tabs)
                {
                    TerminalPaneRuntime? rt = _paneRegistry.GetTerminal(pane.PaneId);
                    if (rt is null) continue;
                    list.Add(BuildSessionSummary(rt, includeDetails: false));
                }
            }
        }
        return list;
    }

    internal object? InspectLiveSession(string? sessionId, string? paneId, string? workspaceId = null)
    {
        string? cleanPaneId = string.IsNullOrWhiteSpace(paneId) ? null : paneId.Trim();
        string? cleanSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        string? cleanWorkspaceId = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim();

        TerminalPaneRuntime? target = null;
        if (cleanPaneId is not null)
        {
            target = _paneRegistry.GetTerminal(cleanPaneId);
            if (target is null)
                return null;
            if (cleanSessionId is not null && !string.Equals(target.SessionId, cleanSessionId, StringComparison.OrdinalIgnoreCase))
                return null;
            if (cleanWorkspaceId is not null && !string.Equals(target.WorkspaceId, cleanWorkspaceId, StringComparison.OrdinalIgnoreCase))
                return null;
        }
        else if (cleanSessionId is not null)
        {
            foreach (WorkspaceTabState ws in _workspaceEngine.Workspaces)
            {
                if (cleanWorkspaceId is not null && !string.Equals(ws.WorkspaceId, cleanWorkspaceId, StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (PaneTabGroup group in DynamicWorkspaceEngine.EnumerateGroups(ws.Root))
                {
                    foreach (WorkspacePaneDescriptor pane in group.Tabs)
                    {
                        TerminalPaneRuntime? rt = _paneRegistry.GetTerminal(pane.PaneId);
                        if (rt is not null && string.Equals(rt.SessionId, cleanSessionId, StringComparison.OrdinalIgnoreCase))
                        {
                            target = rt;
                            break;
                        }
                    }
                    if (target is not null) break;
                }
                if (target is not null) break;
            }
        }
        else
        {
            target = _activeTerminalRuntime;
            if (target is not null && cleanWorkspaceId is not null &&
                !string.Equals(target.WorkspaceId, cleanWorkspaceId, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        return target is null ? null : BuildSessionSummary(target, includeDetails: true);
    }

    private object BuildSessionSummary(TerminalPaneRuntime rt, bool includeDetails)
    {
        bool isActive = ReferenceEquals(_activeTerminalRuntime, rt);
        if (!includeDetails)
        {
            return new
            {
                windowId = _windowId,
                workspaceId = rt.WorkspaceId,
                paneId = rt.PaneId,
                sessionId = rt.SessionId,
                label = rt.Label,
                pid = rt.Session.ProcessId,
                profile = rt.Profile.ToString(),
                workingDirectory = rt.CurrentWorkingDirectory,
                promptState = rt.Buffer.PromptState.ToString(),
                isAlternateScreen = rt.Buffer.IsAlternateScreen,
                hasActiveForegroundProcess = rt.Canvas.HasActiveForegroundProcess,
                hasExited = rt.Session.HasExited,
                isActive
            };
        }

        return new
        {
            windowId = _windowId,
            workspaceId = rt.WorkspaceId,
            paneId = rt.PaneId,
            sessionId = rt.SessionId,
            numericTabId = rt.NumericTabId,
            label = rt.Label,
            pid = rt.Session.ProcessId,
            processCreationTimeUtcTicks = rt.Session.ProcessCreationTimeUtcTicks,
            profile = rt.Profile.ToString(),
            shellExecutable = rt.Session.ShellExecutable,
            workingDirectory = rt.CurrentWorkingDirectory,
            initialWorkingDirectory = rt.Session.InitialWorkingDirectory,
            columns = rt.Session.Columns,
            rows = rt.Session.Rows,
            hasShellIntegration = rt.Buffer.HasShellIntegration,
            promptState = rt.Buffer.PromptState.ToString(),
            isAlternateScreen = rt.Buffer.IsAlternateScreen,
            isApplicationCursorKeys = rt.Buffer.ApplicationCursorKeys,
            mouseTrackingMode = rt.Buffer.MouseTrackingMode.ToString(),
            hasActiveForegroundProcess = rt.Canvas.HasActiveForegroundProcess,
            cachedHasActiveChildProcess = rt.Session.CachedHasActiveChildProcess,
            hasExited = rt.Session.HasExited,
            exitCode = rt.Session.HasExited ? (int?)rt.Session.ExitCode : null,
            isActive
        };
    }

    // === Controlled B2 Live Mutations (Always executed on WPF UI thread via TerminalIpcActionHost) ===

    internal object IpcCreateWorkspace(string? name, string? cwd, string? preset = null)
    {
        string normalizedPreset = preset?.Trim() ?? string.Empty;
        if (string.Equals(normalizedPreset, "coding", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedPreset, "quad", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedPreset, "coding4pane", StringComparison.OrdinalIgnoreCase))
        {
            string? startDir = !string.IsNullOrWhiteSpace(cwd) && System.IO.Directory.Exists(cwd)
                ? System.IO.Path.GetFullPath(cwd!.Trim())
                : (_activeTerminalRuntime?.CurrentWorkingDirectory ?? _initialCwd ?? ResolveDefaultStartingDirectory());
            bool isQuad = string.Equals(normalizedPreset, "quad", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedPreset, "coding4pane", StringComparison.OrdinalIgnoreCase);
            WorkspaceTabState codingWs = isQuad
                ? _workspaceEngine.CreateQuadWorkspacePreset(workingDirectory: startDir, name: name)
                : _workspaceEngine.CreateCodingWorkspacePreset(workingDirectory: startDir, name: name);
            SyncActiveWorkspaceView(focusActivePane: true);
            return new
            {
                windowId = _windowId,
                workspaceId = codingWs.WorkspaceId,
                name = codingWs.Name,
                preset = isQuad ? "quad" : "coding",
                presetName = codingWs.PresetName,
                workingDirectory = startDir,
                activePaneId = _activeTerminalRuntime?.PaneId
            };
        }

        OpenNewTab(_effectiveSettings.Startup.ResolveShellProfile(), cwd);
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is not null && !string.IsNullOrWhiteSpace(name))
        {
            ws.Name = name.Trim();
            SyncActiveWorkspaceView(focusActivePane: true);
        }
        return new
        {
            windowId = _windowId,
            workspaceId = ws?.WorkspaceId,
            name = ws?.Name,
            activePaneId = _activeTerminalRuntime?.PaneId
        };
    }

    internal (bool Ok, string? Error, object? Data) IpcOpenEditor(string? filePath, string? cwd, string? targetWorkspaceId = null)
    {
        WorkspaceTabState? ws = !string.IsNullOrWhiteSpace(targetWorkspaceId)
            ? _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, targetWorkspaceId.Trim(), StringComparison.OrdinalIgnoreCase))
            : _workspaceEngine.ActiveWorkspace;
        if (ws is null)
            return (false, "Target workspace was not found.", null);

        EditorOpenOutcome outcome = OpenEditorPaneInWorkspace(ws.WorkspaceId, filePath, cwd);
        object payload = new
        {
            windowId = _windowId,
            workspaceId = ws.WorkspaceId,
            status = outcome.Status.ToString(),
            paneId = outcome.PaneId,
            sessionId = outcome.SessionId,
            pid = outcome.Pid,
            requestedWorkingDirectory = outcome.RequestedWorkingDirectory,
            actualWorkingDirectory = outcome.ActualWorkingDirectory,
            filePath = outcome.TargetFilePath ?? filePath,
            opened = outcome.Ok
        };
        if (!outcome.Ok)
            return (false, outcome.Error ?? "Could not open Neovim editor pane.", payload);

        return (true, null, payload);
    }

    internal (bool Ok, string? Error, object? Data) IpcOpenPreview(string filePath, string? targetWorkspaceId = null)
    {
        WorkspaceTabState? ws = !string.IsNullOrWhiteSpace(targetWorkspaceId)
            ? _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, targetWorkspaceId.Trim(), StringComparison.OrdinalIgnoreCase))
            : _workspaceEngine.ActiveWorkspace;
        if (ws is null)
            return (false, "Target workspace was not found.", null);

        (bool ok, string? err, string? paneId, string? previewKind) = OpenPreviewPaneInWorkspace(ws.WorkspaceId, filePath);
        if (!ok) return (false, err ?? "Could not open Visual Preview pane.", null);

        return (true, null, new
        {
            windowId = _windowId,
            workspaceId = ws.WorkspaceId,
            paneId,
            filePath,
            previewKind,
            previewState = PreviewLifecycleState.Loading.ToString(),
            status = "validated_and_loading",
            opened = true
        });
    }

    internal (bool Ok, string? Error, object? Data) IpcSwitchWorkspace(string? workspaceId, string? name)
    {
        WorkspaceTabState? target = null;
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            target = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else if (!string.IsNullOrWhiteSpace(name))
        {
            target = _workspaceEngine.Workspaces.FirstOrDefault(w => string.Equals(w.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (target is null)
            return (false, $"Workspace '{workspaceId ?? name}' not found in window '{_windowId}'.", null);

        _workspaceEngine.SelectWorkspace(target.WorkspaceId);
        SyncActiveWorkspaceView(focusActivePane: true);
        return (true, null, new
        {
            windowId = _windowId,
            workspaceId = target.WorkspaceId,
            name = target.Name
        });
    }

    internal (bool Ok, string? Error, object? Data) IpcSaveWorkspaceLayout(string layoutName)
    {
        if (string.IsNullOrWhiteSpace(layoutName))
            return (false, "Layout name is required.", null);

        string clean = layoutName.Trim();
        var persistedWorkspaces = _workspaceEngine.Workspaces
            .Select(ws => _workspaceEngine.ExportMetadata(ws))
            .ToList();
        int activeIdx = Math.Max(0, _workspaceEngine.Workspaces.ToList().FindIndex(
            w => string.Equals(w.WorkspaceId, _workspaceEngine.ActiveWorkspaceId, StringComparison.OrdinalIgnoreCase)));
        var snapshot = new PersistedNamedLayout
        {
            Name = clean,
            Workspaces = persistedWorkspaces,
            ActiveWorkspaceIndex = activeIdx,
            UpdatedUtc = DateTimeOffset.UtcNow,
            SourceWindowId = _windowId
        };

        long expectedLayoutRev = _namedLayoutRevisionTracker.GetExpectedRevision(clean);
        SettingsSaveResult res = _settingsStore.SaveNamedLayout(
            clean,
            snapshot,
            expectedRevision: _loadedSettingsRevision,
            overwriteSameNameConflict: expectedLayoutRev > 0,
            expectedLayoutRevision: expectedLayoutRev > 0 ? expectedLayoutRev : null,
            authorizedOverwriteRevision: expectedLayoutRev > 0 ? expectedLayoutRev : null);

        if (!res.Succeeded)
            return (false, res.ConflictDetected
                ? $"Named layout '{clean}' has a concurrent revision conflict (disk revision {res.DiskLayoutRevision}). Refresh/save explicitly in GUI before overwriting."
                : (res.ErrorMessage ?? "Failed to save named layout."), null);

        _loadedSettingsRevision = res.SavedRevision;
        _namedLayoutRevisionTracker.RecordSavedLayout(clean, res.SavedLayoutRevision);
        StatusText.Text = $"Saved workspace layout '{clean}' via live control.";
        return (true, null, new
        {
            windowId = _windowId,
            layoutName = clean,
            savedRevision = res.SavedRevision,
            savedLayoutRevision = res.SavedLayoutRevision
        });
    }

    internal (bool Ok, string? Error, object? Data) IpcRestoreWorkspaceLayout(string layoutName)
    {
        if (string.IsNullOrWhiteSpace(layoutName))
            return (false, "Layout name is required.", null);

        string clean = layoutName.Trim();
        SettingsLoadResult loaded = _settingsStore.Load();
        if (!loaded.Settings.Layout.NamedLayouts.TryGetValue(clean, out PersistedNamedLayout? preset) || preset is null)
            return (false, $"Saved workspace layout '{clean}' was not found.", null);

        int priorCount = _workspaceEngine.Workspaces.Count;
        RestoreNamedWorkspaceLayout(clean);
        return (true, null, new
        {
            windowId = _windowId,
            layoutName = clean,
            restoredMode = "append_only",
            restoreScope = "layout_and_launch_targets",
            existingWorkspacesPreserved = _workspaceEngine.Workspaces.Count >= priorCount,
            priorWorkspaceCount = priorCount,
            workspaceCount = _workspaceEngine.Workspaces.Count,
            activeWorkspaceId = _workspaceEngine.ActiveWorkspaceId
        });
    }

    internal (bool Ok, string? Error, object? Data) IpcSplitPane(string direction, string? targetPaneId, string? targetWorkspaceId = null)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null)
            return (false, "No active workspace.", null);
        if (!string.IsNullOrWhiteSpace(targetWorkspaceId) &&
            !string.Equals(ws.WorkspaceId, targetWorkspaceId.Trim(), StringComparison.OrdinalIgnoreCase))
            return (false, $"Target workspace '{targetWorkspaceId}' does not match active workspace '{ws.WorkspaceId}'.", null);

        string? groupId = null;
        if (!string.IsNullOrWhiteSpace(targetPaneId))
        {
            (PaneTabGroup? grp, WorkspacePaneDescriptor? pane) = _workspaceEngine.FindPaneById(ws, targetPaneId.Trim());
            if (grp is null || pane is null)
                return (false, $"Pane '{targetPaneId}' not found in active workspace.", null);
            groupId = grp.GroupId;
        }

        SplitOrientation orientation = direction.Equals("down", StringComparison.OrdinalIgnoreCase)
            ? SplitOrientation.Horizontal
            : SplitOrientation.Vertical;

        int beforeCount = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).Sum(g => g.Tabs.Count);
        SplitActivePane(orientation, WorkspacePaneType.Terminal, groupId);
        int afterCount = DynamicWorkspaceEngine.EnumerateGroups(ws.Root).Sum(g => g.Tabs.Count);
        if (afterCount <= beforeCount)
            return (false, StatusText.Text, null);

        return (true, null, new
        {
            windowId = _windowId,
            workspaceId = ws.WorkspaceId,
            direction = direction.ToLowerInvariant(),
            paneCount = afterCount,
            activePaneId = _activeTerminalRuntime?.PaneId
        });
    }

    internal (bool Ok, string? Error, object? Data) IpcFocusDirection(string direction, string? targetWorkspaceId = null)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null)
            return (false, "No active workspace.", null);
        if (!string.IsNullOrWhiteSpace(targetWorkspaceId) &&
            !string.Equals(ws.WorkspaceId, targetWorkspaceId.Trim(), StringComparison.OrdinalIgnoreCase))
            return (false, $"Target workspace '{targetWorkspaceId}' does not match active workspace '{ws.WorkspaceId}'.", null);

        FocusPaneDirection(direction);
        PaneTabGroup? activeGroup = DynamicWorkspaceEngine.EnumerateGroups(ws.Root)
            .FirstOrDefault(g => string.Equals(g.GroupId, ws.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
        return (true, null, new
        {
            windowId = _windowId,
            workspaceId = ws.WorkspaceId,
            direction = direction.ToLowerInvariant(),
            activeGroupId = ws.ActiveGroupId,
            activePaneId = activeGroup?.ActivePane?.PaneId
        });
    }

    internal (bool Ok, string? Error, object? Data) IpcSetPaneMaximize(bool maximize, string? targetPaneId, string? targetWorkspaceId = null)
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        if (ws is null)
            return (false, "No active workspace.", null);
        if (!string.IsNullOrWhiteSpace(targetWorkspaceId) &&
            !string.Equals(ws.WorkspaceId, targetWorkspaceId.Trim(), StringComparison.OrdinalIgnoreCase))
            return (false, $"Target workspace '{targetWorkspaceId}' does not match active workspace '{ws.WorkspaceId}'.", null);

        string? groupId = null;
        if (!string.IsNullOrWhiteSpace(targetPaneId))
        {
            (PaneTabGroup? grp, WorkspacePaneDescriptor? pane) = _workspaceEngine.FindPaneById(ws, targetPaneId.Trim());
            if (grp is null || pane is null)
                return (false, $"Pane '{targetPaneId}' not found in active workspace.", null);
            groupId = grp.GroupId;
        }

        bool currentlyMaximized = !string.IsNullOrWhiteSpace(ws.MaximizedPaneId);
        if (maximize && !currentlyMaximized)
        {
            ToggleMaximizePane(groupId);
        }
        else if (!maximize && currentlyMaximized)
        {
            ToggleMaximizePane(groupId);
        }

        return (true, null, new
        {
            windowId = _windowId,
            workspaceId = ws.WorkspaceId,
            maximizedPaneId = ws.MaximizedPaneId,
            isMaximized = !string.IsNullOrWhiteSpace(ws.MaximizedPaneId)
        });
    }

    internal (bool Ok, string? Error, object? Data) IpcOpenSurface(string surface)
    {
        string normalized = (surface ?? string.Empty).Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "files":
                if (_workspaceEngine.ActiveWorkspace is { } wsF)
                    OpenDirectoryInWorkspaceFilesPane(wsF.WorkspaceId, _activeTerminalRuntime?.CurrentWorkingDirectory ?? _currentFileBrowserDir);
                break;
            case "projects":
                if (!string.Equals(_activeModule, "projects", StringComparison.OrdinalIgnoreCase))
                    ToggleProjectsOverlay();
                break;
            case "tasks":
                if (!string.Equals(_activeModule, "tasks", StringComparison.OrdinalIgnoreCase))
                    ToggleTasksOverlay();
                break;
            case "assistant":
                if (AssistantOverlay.Visibility != Visibility.Visible)
                    ToggleAssistantOverlay();
                break;
            case "guide":
                if (!string.Equals(_activeModule, "guide", StringComparison.OrdinalIgnoreCase))
                    ToggleGuideOverlay();
                break;
            case "settings":
                if (SettingsOverlay.Visibility != Visibility.Visible)
                    ToggleSettingsOverlay();
                break;
            default:
                return (false, $"Unsupported surface '{surface}'. Allowed: files, projects, tasks, assistant, guide, settings.", null);
        }

        return (true, null, new
        {
            windowId = _windowId,
            surface = normalized,
            opened = true
        });
    }
}
