using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Observability;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;
using System.Windows.Automation;
using WorkCtlNext.Workspace;
using WorkCtlNext.Workspaces;
using WorkCtlTerminal.Surfaces;
using WorkCtlTerminal.Workspaces;

namespace WorkCtlTerminal;

public partial class MainWindow : Window
{
    private sealed record DrawerItem(string Display, object Payload);

    private readonly AppServices _services;
    private readonly WorkctlPathsConfig _config;
    private readonly ProcessRunner _runner;
    private readonly WindowsTelemetryProvider _telemetryProvider;
    private readonly ProcessTerminationService _terminationService;
    private readonly WsctlProvider _wsctlProvider;
    private readonly UlvoProvider _ulvoProvider;
    private readonly UtavoProvider _utavoProvider;
    private readonly PackageProvider _packageProvider;
    private readonly FileSystemService _fileSystemService;
    private readonly WorkCtlAssistantService _assistantService;
    private readonly WorkCtlTelemetryLogger _telemetryLogger;
    private readonly WorkspaceKnowledgeService _workspaceKnowledgeService;
    private readonly GitProvider _gitProvider;
    private readonly SharedWorkspaceContextService _sharedWorkspaceContext;
    private readonly FilesExplorerControl _filesSurface;
    private readonly ProjectsSurfaceControl _projectsSurface;
    private readonly LocalLearningStore _learningStore;
    private readonly AsyncRequestGate _drawerGate = new();
    private readonly AsyncRequestGate _assistantGate = new();
    private readonly DispatcherTimer _renderTimer;
    private readonly string? _initialCwd;

    private volatile bool _windowClosed;

    private sealed record CommandPaletteItem(string Category, string Label, string Shortcut, string SearchAliases, Action Execute)
    {
        public Visibility HasShortcutVisibility => string.IsNullOrWhiteSpace(Shortcut) ? Visibility.Collapsed : Visibility.Visible;
    }

    private string? _activeModule;
    private List<DrawerItem> _allDrawerItems = [];
    private List<DrawerItem> _filteredDrawerItems = [];
    private List<CommandPaletteItem> _paletteAllItems = [];
    private List<CommandPaletteItem> _paletteFilteredItems = [];
    private bool _focusReleasedToChrome;
    private long _safeCopyGeneration;
    private CancellationTokenSource? _safeCopyCts;
    private Action? _pendingConfirmAction;
    private IReadOnlyList<ProcessEntrySnapshot> _lastAllProcesses = [];
    private string _currentFileBrowserDir;
    private string _taskSortMode = "mem";
    private bool _forceKillArmed;
    private int _searchSkipMatches;
    private AssistantResponse? _lastAssistantResponse;
    private string? _lastAssistantQuery;
    private string? _assistantContextFile;

    // Upper workspace tab strip drag-and-drop state (reuses TabDockAdorner).
    private const string WorkspaceTabDragFormat = "WorkCtl.WorkspaceTabDrag";
    private WorkspaceTabDragPayload? _wsTabDragCandidate;
    private Point _wsTabDragStartPos;
    private bool _isDraggingWorkspaceTab;
    private bool _wsTabDropHandlersAttached;
    private System.Windows.Documents.AdornerLayer? _wsTabAdornerLayer;
    private WorkCtlTerminal.Workspaces.TabDockAdorner? _wsTabAdorner;

    public MainWindow(AppServices services, TerminalShellProfile initialProfile, string? initialCwd = null, bool restoreSavedLayout = true)
    {
        InitializeComponent();

        _services = services;
        _windowId = services.NextWindowId();
        _services.RegisterWindow(this);
        _restoreSavedLayoutOnStartup = restoreSavedLayout;
        _settingsStore = services.SettingsStore;
        _config = services.Config;
        _runner = services.Runner;
        _telemetryProvider = services.TelemetryProvider;
        _terminationService = services.TerminationService;
        _wsctlProvider = services.WsctlProvider;
        _ulvoProvider = services.UlvoProvider;
        _utavoProvider = services.UtavoProvider;
        _packageProvider = services.PackageProvider;
        _fileSystemService = services.FileSystemService;
        _assistantService = services.AssistantService;
        _telemetryLogger = services.TelemetryLogger;
        _workspaceKnowledgeService = services.WorkspaceKnowledgeService;
        _gitProvider = services.GitProvider;
        _sharedWorkspaceContext = services.SharedWorkspaceContext;
        _learningStore = services.LearningStore;

        _workspaceEngine = new DynamicWorkspaceEngine(_telemetryLogger);
        _paneRegistry = new PaneRuntimeRegistry(_windowId);
        _services.SessionIntelligence.OutcomeRecorded += OnSessionOutcomeRecorded;
        _services.SessionIntelligence.PreparedSnapshotUpdated += OnPreparedSnapshotUpdated;
        InitializeWorkspaceViewport();

        _initialCwd = initialCwd;
        _currentFileBrowserDir = !string.IsNullOrWhiteSpace(initialCwd) && Directory.Exists(initialCwd)
            ? initialCwd
            : (Directory.Exists(_config.WorkspaceRoot) ? _config.WorkspaceRoot : Environment.CurrentDirectory);

        _filesSurface = new FilesExplorerControl(_fileSystemService, _sharedWorkspaceContext, _telemetryLogger)
        {
            SharedIntelligence = _services.SharedIntelligence
        };
        _filesSurface.ConfigureHostCallbacks(
            getWorkspaceRoot: () => Directory.Exists(_config.WorkspaceRoot) ? _config.WorkspaceRoot : _currentFileBrowserDir,
            getTerminalCwd: () => _activeTerminalRuntime?.CurrentWorkingDirectory,
            getShowHiddenDefault: () => _effectiveSettings.Modules.FilesShowHidden,
            getDirsFirstDefault: () => _effectiveSettings.Modules.FilesDirectoriesFirst,
            getWorkspaceSettings: () => _effectiveSettings.Workspace);
        _filesSurface.DirectoryChanged += dir => _currentFileBrowserDir = dir;
        _filesSurface.NavigateShellRequested += dir => { NavigateShellToDirectory(dir); CloseOverlay(); };
        Deactivated += (_, _) => CancelShortcutCaptureIfActive();
        _filesSurface.OpenTerminalHereRequested += dir => { OpenNewTab(_effectiveSettings.Startup.ResolveShellProfile(), dir); CloseOverlay(); };
        _filesSurface.OpenFileInEditorRequested += path =>
        {
            if (_workspaceEngine.ActiveWorkspace is { } ws)
                OpenEditorPaneInWorkspace(ws.WorkspaceId, path);
            CloseOverlay();
        };
        _filesSurface.PreviewFileRequested += path =>
        {
            if (_workspaceEngine.ActiveWorkspace is { } ws)
                OpenPreviewPaneInWorkspace(ws.WorkspaceId, path);
            CloseOverlay();
        };
        _filesSurface.AskAssistantRequested += (q, path) => ToggleAssistantOverlay(q, path);
        _filesSurface.CopyTextRequested += SafeCopyToClipboard;
        _filesSurface.StatusMessageRequested += msg => StatusText.Text = msg;

        _projectsSurface = new ProjectsSurfaceControl(_sharedWorkspaceContext, _telemetryLogger)
        {
            SharedIntelligence = _services.SharedIntelligence
        };
        _projectsSurface.ConfigureHostCallbacks(
            getWorkspaceSettings: () => _effectiveSettings.Workspace,
            getWorkspaceRoot: () => Directory.Exists(_config.WorkspaceRoot) ? _config.WorkspaceRoot : _currentFileBrowserDir);
        _projectsSurface.OpenInFilesRequested += dir =>
        {
            _currentFileBrowserDir = dir;
            if (_activeModule != "files")
                ToggleFilesOverlay();
            else
                _filesSurface.NavigateTo(dir, pushHistory: true);
        };
        _projectsSurface.NavigateShellRequested += dir => { NavigateShellToDirectory(dir); CloseOverlay(); };
        _projectsSurface.OpenTerminalHereRequested += dir => { OpenNewTab(_effectiveSettings.Startup.ResolveShellProfile(), dir); CloseOverlay(); };
        _projectsSurface.OpenProjectInEditorRequested += dir =>
        {
            if (_workspaceEngine.ActiveWorkspace is { } ws)
                OpenEditorPaneInWorkspace(ws.WorkspaceId, dir);
            CloseOverlay();
        };
        Activated += (_, _) => FocusActivePane();
        _projectsSurface.AskAssistantRequested += (q, path) => ToggleAssistantOverlay(q, path);
        _projectsSurface.CopyTextRequested += SafeCopyToClipboard;
        _projectsSurface.StatusMessageRequested += msg => StatusText.Text = msg;

        _renderTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _renderTimer.Tick += (_, _) =>
        {
            WorkspaceTabState? activeWs = _workspaceEngine.ActiveWorkspace;
            if (activeWs is null) return;
            foreach (TerminalPaneRuntime term in _paneRegistry.GetTerminalsInWorkspace(activeWs.WorkspaceId))
            {
                // Suspend WPF redraw for hidden/inactive terminals while ConPTY continues draining output into VtTerminalBuffer
                if (term.LifecycleState == PaneLifecycleState.Inactive)
                    continue;

                if (term.Dirty)
                {
                    term.Dirty = false;
                    term.Canvas.RefreshDisplay();
                    if (ReferenceEquals(term, _activeTerminalRuntime))
                    {
                        UpdateWindowTitle();
                        UpdateProfileFooter(term);
                    }
                }
            }
        };

        Loaded += (_, _) =>
        {
            InitializeSettingsOnStartup();
            UpdateAdaptiveOverlayLayout();
            if (!TryRestoreSavedLayoutsOnStartup())
            {
                string? launchCwd = _initialCwd ?? ResolveDefaultStartingDirectory();
                TerminalShellProfile launchProfile = initialProfile == TerminalShellProfile.PowerShell
                    ? _effectiveSettings.Startup.ResolveShellProfile()
                    : initialProfile;
                OpenNewTab(launchProfile, launchCwd);
            }
            _renderTimer.Start();
            FocusActivePane();
            string authorityRoot = Directory.Exists(_config.WorkspaceRoot) ? _config.WorkspaceRoot : _currentFileBrowserDir;
            _ = _sharedWorkspaceContext.EnsureAuthorityReadyAsync(_effectiveSettings.Workspace, authorityRoot);
        };

        SizeChanged += (_, _) =>
        {
            UpdateAdaptiveOverlayLayout();
            if (_workspaceEngine.ActiveWorkspace is { } activeWs)
            {
                WorkspaceAdaptiveMode prevMode = activeWs.AdaptiveMode;
                WorkspaceAdaptiveMode nextMode = _workspaceEngine.UpdateAdaptiveMode(activeWs, ActualWidth, ActualHeight);
                if (nextMode != prevMode)
                    SyncActiveWorkspaceView(focusActivePane: false);
            }
        };
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        SourceInitialized += (_, _) =>
        {
            EnableNativeDarkTitleBar();
            AttachHorizontalWheelHook();
        };
        PreviewMouseWheel += OnWindowPreviewMouseWheel;
        Deactivated += (_, _) => CancelShortcutCaptureIfActive();
        Closing += OnMainWindowClosing;

        Closed += (_, _) =>
        {
            _services.SessionIntelligence.OutcomeRecorded -= OnSessionOutcomeRecorded;
            _services.SessionIntelligence.PreparedSnapshotUpdated -= OnPreparedSnapshotUpdated;
            _services.UnregisterWindow(this);
            SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
            CancelShortcutCaptureIfActive();
            _windowClosed = true;
            _renderTimer.Stop();
            _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "window.closed", "ok", metadata: new Dictionary<string, string> { ["window_id"] = _windowId });
            _filesSurface.Dispose();
            _projectsSurface.Dispose();
            _paneRegistry.Dispose();
            _activeTerminalRuntime = null;
            _drawerGate.Dispose();
            _assistantGate.Dispose();
            _settingsGate.Dispose();
        };

        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    private string? ResolveDefaultStartingDirectory()
    {
        return _effectiveSettings.Startup.StartingDirectoryMode switch
        {
            "Custom" when !string.IsNullOrWhiteSpace(_effectiveSettings.Startup.CustomStartingDirectory) &&
                          Directory.Exists(_effectiveSettings.Startup.CustomStartingDirectory)
                => _effectiveSettings.Startup.CustomStartingDirectory,
            "Inherit" => Environment.CurrentDirectory,
            _ => Directory.Exists(_config.WorkspaceRoot) ? _config.WorkspaceRoot : Environment.CurrentDirectory
        };
    }

    private IInputElement? _confirmPreviousFocus;

    private void ShowDarkConfirmation(string title, string message, string proceedLabel, Action onProceed)
    {
        _confirmPreviousFocus = Keyboard.FocusedElement;
        _pendingConfirmAction = onProceed;
        TxtConfirmTitle.Text = title;
        TxtConfirmMessage.Text = message;
        BtnConfirmProceed.Content = proceedLabel;
        ConfirmDialogOverlay.Visibility = Visibility.Visible;
        BtnConfirmCancel.Focus();
    }

    private void OnConfirmDialogCancel(object sender, RoutedEventArgs e)
    {
        _pendingConfirmAction = null;
        ConfirmDialogOverlay.Visibility = Visibility.Collapsed;
        _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "confirm_dialog.cancelled", "cancelled");
        StatusText.Text = "Action cancelled.";
        IInputElement? prev = _confirmPreviousFocus;
        _confirmPreviousFocus = null;
        if (prev is UIElement { IsVisible: true, IsEnabled: true } uiEl && !ReferenceEquals(uiEl, BtnConfirmCancel) && !ReferenceEquals(uiEl, BtnConfirmProceed))
            uiEl.Focus();
        else
            FocusActivePane();
    }

    private void OnConfirmDialogProceed(object sender, RoutedEventArgs e)
    {
        Action? action = _pendingConfirmAction;
        _pendingConfirmAction = null;
        _confirmPreviousFocus = null;
        ConfirmDialogOverlay.Visibility = Visibility.Collapsed;
        if (string.Equals(StatusText.Text, "Action cancelled.", StringComparison.Ordinal))
            StatusText.Text = string.Empty;
        _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "confirm_dialog.confirmed", "confirmed");
        action?.Invoke();
    }

    private void EnsureWorkspaceTabDropHandlers()
    {
        if (_wsTabDropHandlersAttached)
            return;
        _wsTabDropHandlersAttached = true;
        TabStripPanel.AllowDrop = true;
        TabStripPanel.Background ??= Brushes.Transparent;
        TabStripPanel.DragOver += OnWorkspaceTabStripDragOver;
        TabStripPanel.DragLeave += OnWorkspaceTabStripDragLeave;
        TabStripPanel.Drop += OnWorkspaceTabStripDrop;
        TabStripPanel.QueryContinueDrag += OnWorkspaceTabStripQueryContinueDrag;
    }

    private void RebuildTabStrip()
    {
        EnsureWorkspaceTabDropHandlers();
        TabStripPanel.Children.Clear();
        IReadOnlyList<WorkspaceTabState> workspaces = _workspaceEngine.Workspaces;
        string? activeWsId = _workspaceEngine.ActiveWorkspaceId;

        for (int i = 0; i < workspaces.Count; i++)
        {
            WorkspaceTabState ws = workspaces[i];
            bool isActive = string.Equals(ws.WorkspaceId, activeWsId, StringComparison.OrdinalIgnoreCase);
            int displayIndex = i + 1;

            var border = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 4, 4, 4),
                Padding = new Thickness(8, 2, 4, 2)
            };
            border.SetResourceReference(Border.BackgroundProperty, isActive ? "SurfaceControlBrush" : "SurfaceNavBrush");
            border.SetResourceReference(Border.BorderBrushProperty, isActive ? "BorderFocusBrush" : "BorderSubtleBrush");

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (ws.IsPinned)
            {
                var pinGlyph = new TextBlock
                {
                    Text = "\uE718",
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 9,
                    Margin = new Thickness(0, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "Pinned workspace (protected from bulk close)"
                };
                pinGlyph.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
                row.Children.Add(pinGlyph);
            }

            string wsDisplayName = ws.DisplayName;
            var wsLabelBlock = new TextBlock
            {
                Text = wsDisplayName,
                MaxWidth = 150,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 11,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            wsLabelBlock.SetResourceReference(TextBlock.ForegroundProperty, isActive ? "TextPrimaryBrush" : "TextSecondaryBrush");

            string wsTooltip = BuildSafeWorkspaceTooltip(ws);
            var selectBtn = new Button
            {
                Content = wsLabelBlock,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 1, 6, 1),
                Cursor = Cursors.Hand,
                ToolTip = wsTooltip
            };
            AutomationProperties.SetName(selectBtn, $"Workspace Tab {displayIndex}: {wsDisplayName}");
            string capturedWsId = ws.WorkspaceId;
            string capturedWsName = wsDisplayName;
            int capturedIndex = i;
            int totalWorkspaces = workspaces.Count;
            selectBtn.Click += (_, _) => ActivateWorkspace(capturedWsId);
            selectBtn.MouseDoubleClick += (_, e) =>
            {
                e.Handled = true;
                BeginInlineWorkspaceRename(capturedWsId, capturedWsName, row, selectBtn);
            };

            // Middle-click closes the clicked workspace using existing safeguards.
            border.MouseDown += (_, e) =>
            {
                if (e.ChangedButton == MouseButton.Middle)
                {
                    e.Handled = true;
                    RequestCloseWorkspace(capturedWsId);
                }
            };

            var closeBtn = new Button
            {
                Content = "\u00D7",
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                FontSize = 12,
                Padding = new Thickness(3, 0, 3, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"Close {wsDisplayName}"
            };
            closeBtn.SetResourceReference(Control.ForegroundProperty, "TextMutedBrush");
            AutomationProperties.SetName(closeBtn, $"Close Workspace Tab {displayIndex}");
            closeBtn.Click += (_, _) => RequestCloseWorkspace(capturedWsId);

            // Native Quiet Graphite right-click context menu (operates on clicked workspace without stealing focus).
            border.ContextMenu = BuildWorkspaceTabContextMenu(
                ws,
                capturedIndex,
                totalWorkspaces,
                onRename: () => BeginInlineWorkspaceRename(capturedWsId, capturedWsName, row, selectBtn));

            // Upper workspace tab drag-and-drop reorder (never interferes with click or closeBtn).
            border.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (e.OriginalSource is DependencyObject src && IsDescendantOf(src, closeBtn))
                {
                    _wsTabDragCandidate = null;
                    return;
                }
                _wsTabDragCandidate = new WorkspaceTabDragPayload(capturedWsId, capturedWsName);
                _wsTabDragStartPos = e.GetPosition(TabStripPanel);
            };
            border.PreviewMouseMove += (_, e) =>
            {
                if (_isDraggingWorkspaceTab || _wsTabDragCandidate is null)
                    return;
                if (e.LeftButton != MouseButtonState.Pressed)
                {
                    _wsTabDragCandidate = null;
                    return;
                }
                Point current = e.GetPosition(TabStripPanel);
                double dx = Math.Abs(current.X - _wsTabDragStartPos.X);
                double dy = Math.Abs(current.Y - _wsTabDragStartPos.Y);
                if (dx >= SystemParameters.MinimumHorizontalDragDistance || dy >= SystemParameters.MinimumVerticalDragDistance)
                {
                    WorkspaceTabDragPayload payload = _wsTabDragCandidate;
                    _wsTabDragCandidate = null;
                    StartWorkspaceTabDrag(payload, current);
                }
            };
            border.PreviewMouseLeftButtonUp += (_, _) => _wsTabDragCandidate = null;

            row.Children.Add(selectBtn);
            row.Children.Add(closeBtn);
            border.Child = row;
            TabStripPanel.Children.Add(border);
        }
    }

    private static string BuildSafeWorkspaceTooltip(WorkspaceTabState ws)
    {
        int paneCount = DynamicWorkspaceEngine.CountPanes(ws.Root);
        var lines = new List<string>(4)
        {
            ws.IsPinned ? $"{ws.DisplayName} (Pinned)" : ws.DisplayName,
            $"Panes: {paneCount}"
        };
        if (!string.IsNullOrWhiteSpace(ws.ProjectId))
            lines.Add($"Project: {ws.ProjectId}");
        if (!string.IsNullOrWhiteSpace(ws.ProjectRootPath))
            lines.Add($"Root: {ws.ProjectRootPath}");
        return string.Join(Environment.NewLine, lines);
    }

    private void BeginInlineWorkspaceRename(string workspaceId, string currentName, StackPanel row, Button selectBtn)
    {
        int idx = row.Children.IndexOf(selectBtn);
        if (idx < 0)
            return;

        var editor = new TextBox
        {
            Text = currentName,
            MaxLength = WorkspaceLayoutLimits.MaxCustomTitleLength,
            MinWidth = 80,
            MaxWidth = 180,
            FontSize = 11,
            Padding = new Thickness(3, 0, 3, 0),
            VerticalAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1)
        };
        editor.SetResourceReference(Control.BackgroundProperty, "SurfaceControlBrush");
        editor.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        editor.SetResourceReference(Control.BorderBrushProperty, "BorderFocusBrush");
        AutomationProperties.SetName(editor, "Rename workspace");

        bool finished = false;
        void Finish(bool commit)
        {
            if (finished)
                return;
            finished = true;
            if (commit)
            {
                string? cleaned = DynamicWorkspaceEngine.SanitizeCustomTitle(editor.Text);
                if (cleaned is not null && !string.Equals(cleaned, currentName, StringComparison.Ordinal))
                {
                    if (_workspaceEngine.RenameWorkspace(workspaceId, cleaned))
                    {
                        RebuildTabStrip();
                        UpdateWindowTitle();
                        _services.NotifyLiveStateChanged();
                        StatusText.Text = $"Renamed workspace to '{cleaned}'.";
                    }
                    return;
                }
            }
            if (row.Children.Contains(editor))
            {
                int editorIdx = row.Children.IndexOf(editor);
                row.Children.RemoveAt(editorIdx);
                row.Children.Insert(editorIdx, selectBtn);
            }
        }

        editor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Finish(commit: true);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Finish(commit: false);
            }
        };
        editor.LostFocus += (_, _) => Finish(commit: false);

        row.Children.RemoveAt(idx);
        row.Children.Insert(idx, editor);
        editor.Focus();
        editor.SelectAll();
    }

    private ContextMenu BuildWorkspaceTabContextMenu(WorkspaceTabState ws, int index, int totalCount, Action onRename)
    {
        string capturedWsId = ws.WorkspaceId;
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "SurfacePanelBrush");
        menu.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        menu.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");

        void AddItem(string header, Action action, bool isEnabled = true, string? tooltip = null)
        {
            var mi = new MenuItem { Header = header, IsEnabled = isEnabled };
            if (!string.IsNullOrWhiteSpace(tooltip))
                mi.ToolTip = tooltip;
            AutomationProperties.SetName(mi, header);
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }

        AddItem("Rename Workspace", onRename);
        AddItem("Duplicate Layout", () =>
        {
            WorkspaceTabState? copy = _workspaceEngine.DuplicateWorkspaceLayout(capturedWsId);
            if (copy is not null)
            {
                RebuildTabStrip();
                _services.NotifyLiveStateChanged();
                StatusText.Text = $"Duplicated layout structure as '{copy.DisplayName}' (fresh sessions, no commands replayed).";
            }
        });

        menu.Items.Add(new Separator());
        AddItem("Move Left", () =>
        {
            if (_workspaceEngine.MoveWorkspace(capturedWsId, Math.Max(0, index - 1)))
            {
                RebuildTabStrip();
                _services.NotifyLiveStateChanged();
            }
        }, isEnabled: index > 0);
        AddItem("Move Right", () =>
        {
            if (_workspaceEngine.MoveWorkspace(capturedWsId, Math.Min(totalCount, index + 2)))
            {
                RebuildTabStrip();
                _services.NotifyLiveStateChanged();
            }
        }, isEnabled: index < totalCount - 1);
        AddItem(ws.IsPinned ? "Unpin Workspace" : "Pin Workspace", () =>
        {
            if (_workspaceEngine.SetWorkspacePinned(capturedWsId, !ws.IsPinned))
            {
                RebuildTabStrip();
                _services.NotifyLiveStateChanged();
                StatusText.Text = ws.IsPinned
                    ? $"Pinned workspace '{ws.DisplayName}' (protected from bulk close)."
                    : $"Unpinned workspace '{ws.DisplayName}'.";
            }
        });
        AddItem("Save Workspace", () =>
        {
            SaveNamedWorkspaceLayout(ws.DisplayName);
        });

        menu.Items.Add(new Separator());
        AddItem("Close Workspace", () => RequestCloseWorkspace(capturedWsId));
        AddItem("Close Other Workspaces", () => RequestBulkCloseWorkspaces(capturedWsId, BulkCloseScope.Others), isEnabled: totalCount > 1);
        AddItem("Close Workspaces to the Left", () => RequestBulkCloseWorkspaces(capturedWsId, BulkCloseScope.ToLeft), isEnabled: index > 0);
        AddItem("Close Workspaces to the Right", () => RequestBulkCloseWorkspaces(capturedWsId, BulkCloseScope.ToRight), isEnabled: index < totalCount - 1);
        return menu;
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? cur = node;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor))
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void StartWorkspaceTabDrag(WorkspaceTabDragPayload payload, Point startPos)
    {
        if (_isDraggingWorkspaceTab || _windowClosed)
            return;

        _isDraggingWorkspaceTab = true;
        EventHandler deactivatedHandler = (_, _) => CancelWorkspaceTabDrag();
        Deactivated += deactivatedHandler;
        try
        {
            _wsTabAdornerLayer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(TabStripPanel);
            if (_wsTabAdornerLayer is not null)
            {
                _wsTabAdorner = new WorkCtlTerminal.Workspaces.TabDockAdorner(TabStripPanel, payload.Title, startPos);
                _wsTabAdornerLayer.Add(_wsTabAdorner);
            }

            var data = new DataObject();
            data.SetData(WorkspaceTabDragFormat, payload);
            DragDrop.DoDragDrop(TabStripPanel, data, DragDropEffects.Move);
        }
        finally
        {
            Deactivated -= deactivatedHandler;
            RemoveWorkspaceTabAdorner();
            _isDraggingWorkspaceTab = false;
        }
    }

    private void CancelWorkspaceTabDrag()
    {
        _wsTabDragCandidate = null;
        RemoveWorkspaceTabAdorner();
    }

    private void RemoveWorkspaceTabAdorner()
    {
        if (_wsTabAdornerLayer is not null && _wsTabAdorner is not null)
        {
            try { _wsTabAdornerLayer.Remove(_wsTabAdorner); } catch { }
        }
        _wsTabAdorner = null;
        _wsTabAdornerLayer = null;
    }

    private (int InsertSlot, Rect BarRect) ResolveWorkspaceTabDropSlot(Point stripPos)
    {
        int insertSlot = TabStripPanel.Children.Count;
        double barX = 4;
        double barH = Math.Max(14, TabStripPanel.ActualHeight - 8);
        for (int i = 0; i < TabStripPanel.Children.Count; i++)
        {
            if (TabStripPanel.Children[i] is FrameworkElement tabEl && tabEl.ActualWidth > 0)
            {
                Point tabPos;
                try { tabPos = tabEl.TranslatePoint(new Point(0, 0), TabStripPanel); }
                catch { continue; }
                double midX = tabPos.X + (tabEl.ActualWidth / 2.0);
                if (stripPos.X < midX)
                {
                    insertSlot = i;
                    barX = Math.Max(2, tabPos.X - 2.0);
                    break;
                }
                barX = tabPos.X + tabEl.ActualWidth + 1.5;
            }
        }
        return (insertSlot, new Rect(barX, 4, 2.5, barH));
    }

    private void OnWorkspaceTabStripDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(WorkspaceTabDragFormat) || e.Data.GetData(WorkspaceTabDragFormat) is not WorkspaceTabDragPayload)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        Point pos = e.GetPosition(TabStripPanel);
        (_, Rect barRect) = ResolveWorkspaceTabDropSlot(pos);
        e.Effects = DragDropEffects.Move;
        _wsTabAdorner?.UpdateVisual(pos, barRect, isInsertionBar: true);
        e.Handled = true;
    }

    private void OnWorkspaceTabStripDragLeave(object sender, DragEventArgs e)
    {
        Point pos = e.GetPosition(TabStripPanel);
        if (pos.X < 0 || pos.Y < 0 || pos.X > TabStripPanel.ActualWidth || pos.Y > TabStripPanel.ActualHeight)
            _wsTabAdorner?.UpdateVisual(pos, null, isInsertionBar: true);
    }

    private void OnWorkspaceTabStripQueryContinueDrag(object sender, QueryContinueDragEventArgs e)
    {
        if (e.EscapePressed)
        {
            e.Action = DragAction.Cancel;
            e.Handled = true;
            CancelWorkspaceTabDrag();
        }
    }

    private void OnWorkspaceTabStripDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(WorkspaceTabDragFormat) ||
                e.Data.GetData(WorkspaceTabDragFormat) is not WorkspaceTabDragPayload payload)
            {
                e.Effects = DragDropEffects.None;
                return;
            }

            Point pos = e.GetPosition(TabStripPanel);
            (int insertSlot, _) = ResolveWorkspaceTabDropSlot(pos);
            bool moved = _workspaceEngine.MoveWorkspace(payload.WorkspaceId, insertSlot);
            if (moved)
            {
                RebuildTabStrip();
                StatusText.Text = $"Reordered workspace '{payload.Title}'.";
            }
            e.Effects = moved ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }
        finally
        {
            RemoveWorkspaceTabAdorner();
        }
    }

    private void UpdateProfileFooter(TerminalPaneRuntime term)
    {
        string rawCwd = !string.IsNullOrWhiteSpace(term.Buffer.CurrentWorkingDirectory)
            ? term.Buffer.CurrentWorkingDirectory!
            : term.Session.InitialWorkingDirectory;
        string cwdPart = !string.IsNullOrWhiteSpace(rawCwd) ? $" \u00B7 {rawCwd}" : string.Empty;
        string stateTag = term.Session.HasExited
            ? "Exited"
            : (term.Buffer.IsAlternateScreen || term.Buffer.PromptState == ShellPromptState.AlternateScreen)
                ? "AltScreen"
                : term.Buffer.PromptState == ShellPromptState.CommandRunning
                    ? "Running"
                    : "Ready";
        TxtProfileInfo.Text = $"{term.Label}{cwdPart} \u00B7 {stateTag}";
        TxtProfileInfo.ToolTip = WorkstationIdentityFormatter.FormatShellDetailsTooltip(
            term.Label,
            term.Session.ShellExecutable,
            rawCwd,
            ResolveActiveGuideContext().Project?.DisplayName);
        IReadOnlyDictionary<string, string> sc = _effectiveSettings.Shortcuts;
        var shortcutParts = new List<string>(5);
        string splitV = ShortcutRegistry.GetChord(sc, "workspace.split_right");
        string splitH = ShortcutRegistry.GetChord(sc, "workspace.split_down");
        if (!string.IsNullOrEmpty(splitV) || !string.IsNullOrEmpty(splitH))
            shortcutParts.Add($"{(string.IsNullOrEmpty(splitV) ? "-" : splitV)}/{(string.IsNullOrEmpty(splitH) ? "-" : splitH)} Split");
        string maxChord = ShortcutRegistry.GetChord(sc, "workspace.toggle_maximize");
        if (!string.IsNullOrEmpty(maxChord)) shortcutParts.Add($"{maxChord} Maximize");
        string palChord = ShortcutRegistry.GetChord(sc, "open.palette");
        if (!string.IsNullOrEmpty(palChord)) shortcutParts.Add($"{palChord} Palette");
        string setChord = ShortcutRegistry.GetChord(sc, "open.settings");
        if (!string.IsNullOrEmpty(setChord)) shortcutParts.Add($"{setChord} Settings");
        bool isPs7 = term.Profile == TerminalShellProfile.PowerShell;
        bool predictorDllPresent = System.IO.File.Exists(WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.ResolvePredictorAssemblyPath());
        // Phase 3.1 Sec 17: Truthful per-pane diagnostics (never use global ActiveSessionCount as proxy).
        SessionDiagnosticsState paneDiag = _services.SessionIntelligence.GetSessionDiagnosticsState(term.SessionId);
        var intelReport = WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.EvaluateActivationStatus(
            _effectiveSettings.Intelligence,
            isPowerShell7: isPs7,
            ipcPipeReady: _services.IsLiveControlRunning,
            predictorAssemblyPresent: predictorDllPresent,
            scriptInjected: paneDiag.IntegrationScriptInjected,
            liveQueryVerified: paneDiag.LiveQueryVerified);
        string paneStatusLabel = FormatTruthfulPaneDiagnosticsLabel(term.Profile, paneDiag, intelReport, _effectiveSettings.Intelligence);
        string shortcutLine = shortcutParts.Count > 0 ? $"\nShortcuts: {string.Join(" \u00B7 ", shortcutParts)}" : string.Empty;
        TxtProfileInfo.ToolTip = $"{term.Label} \u00B7 PID {term.Session.ProcessId}\nExecutable: {term.Session.ShellExecutable}\nIntelligence: {paneStatusLabel} ({intelReport.Detail}){shortcutLine}";

        UpdateContextualComponentBadge(term.SessionId);
    }

    private static string FormatTruthfulPaneDiagnosticsLabel(
        TerminalShellProfile profile,
        SessionDiagnosticsState paneDiag,
        WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.NativeIntelligenceActivationReport report,
        IntelligenceSettings settings)
    {
        if (!settings.EnableCommandKnowledge && !settings.EnableWorkspaceContextIntelligence)
            return "Disabled";
        if (profile == TerminalShellProfile.Cmd)
            return "Shell connected";
        if (!settings.EnableNativePowerShellCompletion && !settings.EnableNativePowerShellPredictor)
            return "Disabled";
        if (report.State == WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.NativeIntelligenceActivationState.Unavailable)
            return "Unavailable";
        if (paneDiag.LiveQueryVerified)
            return "Responding";
        if (paneDiag.PredictorRegistered)
            return "Predictor registered";
        if (paneDiag.IntegrationScriptInjected)
            return "Integration initializing";
        return paneDiag.IsAlive ? "Shell connected" : "Unavailable";
    }

    private void UpdateContextualComponentBadge(string? sessionId)
    {
        if (ComponentBadgeBorder is null || TxtComponentBadge is null)
            return;

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            ComponentBadgeBorder.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            // Phase 3.1 Sec 11: Strictly non-blocking UI projection (zero filesystem scans on UI thread).
            var envelope = _services.SessionIntelligence.GetMultiRuntimeContextEnvelope(
                sessionId,
                allowSynchronousScan: false,
                discoveryForBackgroundRefresh: _services.ProviderDiscovery);
            if (envelope is null)
            {
                ComponentBadgeBorder.Visibility = Visibility.Collapsed;
                return;
            }

            if (envelope.ActiveComponent is null)
            {
                if (!string.IsNullOrWhiteSpace(envelope.ComponentDiscoveryStatus) &&
                    envelope.ComponentDiscoveryStatus is "Detecting..." or "Refreshing...")
                {
                    TxtComponentBadge.Text = envelope.ComponentDiscoveryStatus;
                    ComponentBadgeBorder.ToolTip = $"Workspace context: {envelope.ComponentDiscoveryStatus}";
                    ComponentBadgeBorder.Visibility = Visibility.Visible;
                }
                else
                {
                    ComponentBadgeBorder.Visibility = Visibility.Collapsed;
                }
                return;
            }

            var comp = envelope.ActiveComponent;
            string badgeText = !string.IsNullOrWhiteSpace(comp.ShortBadgeLabel)
                ? comp.ShortBadgeLabel
                : (!string.IsNullOrWhiteSpace(comp.ComponentId) ? comp.ComponentId : comp.Role.ToString());
            string friendlyStatus = WorkCtlNext.Intelligence.FullStackComponentDiscovery.GetUserFriendlyStatusLabel(comp.CompatibilityLevel);
            string fwDetail = comp.DetectedFrameworks.Count > 0
                ? $"\nFrameworks: {string.Join(", ", comp.DetectedFrameworks)}"
                : string.Empty;

            TxtComponentBadge.Text = badgeText;
            ComponentBadgeBorder.ToolTip = $"{comp.DisplayName} ({comp.Role})\nStatus: {friendlyStatus}\nEcosystem: {comp.PrimaryEcosystem}{fwDetail}";
            ComponentBadgeBorder.Visibility = Visibility.Visible;
        }
        catch
        {
            ComponentBadgeBorder.Visibility = Visibility.Collapsed;
        }
    }

    private ShellSessionEvaluation EvaluateTerminalRuntime(TerminalPaneRuntime term)
    {
        IReadOnlyList<ProcessEntrySnapshot> snapshot = term.Session.HasExited
            ? Array.Empty<ProcessEntrySnapshot>()
            : (_telemetryProvider.GetProcesses(resolveOwners: false).AllProcesses ?? Array.Empty<ProcessEntrySnapshot>());

        return ShellSessionStateEvaluator.EvaluateSession(
            tabId: term.NumericTabId,
            launcherPid: term.Session.ProcessId,
            launcherCreationTimeUtcTicks: term.Session.ProcessCreationTimeUtcTicks,
            profile: term.Profile,
            launchedExecutablePath: term.Session.ShellExecutable,
            workingDirectory: term.Buffer.CurrentWorkingDirectory ?? term.Session.InitialWorkingDirectory,
            promptState: term.Buffer.PromptState,
            isAlternateScreen: term.Buffer.IsAlternateScreen,
            sessionExited: term.Session.HasExited,
            hasPartiallyTypedInput: term.Buffer.HasPartiallyTypedInput,
            isMultilinePrompt: term.Buffer.IsMultilinePrompt,
            processSnapshot: snapshot);
    }

    private ShellReadinessSnapshot? BuildActiveShellReadinessSnapshot()
    {
        TerminalPaneRuntime? term = _activeTerminalRuntime;
        return term is null ? null : EvaluateTerminalRuntime(term).ReadinessSnapshot;
    }

    private ShellActionDecision EvaluateActiveShellAction(
        ShellActionKind kind,
        string? payloadOrDir,
        int? expectedTabId = null,
        int? expectedSessionPid = null,
        TerminalShellProfile? expectedProfile = null,
        string? expectedWorkingDirectory = null)
    {
        ShellReadinessSnapshot? snap = BuildActiveShellReadinessSnapshot();
        if (snap is null)
            return new ShellActionDecision(false, kind, null, false, "No active shell tab.", "COPY");

        return ConPtyTerminalSession.EvaluateShellAction(
            kind,
            payloadOrDir,
            snap,
            expectedTabId,
            expectedSessionPid,
            expectedProfile,
            expectedWorkingDirectory);
    }

    private bool TrySafeInsertIntoActiveShell(
        string command,
        string contextKind = "general",
        int? expectedTabId = null,
        int? expectedSessionPid = null,
        TerminalShellProfile? expectedProfile = null,
        string? expectedWorkingDirectory = null)
    {
        ShellActionDecision decision = EvaluateActiveShellAction(
            ShellActionKind.InsertNoEnter,
            command,
            expectedTabId,
            expectedSessionPid,
            expectedProfile,
            expectedWorkingDirectory);

        if (!decision.Allowed || decision.SanitizedCommand is null || _activeTerminalRuntime is null)
        {
            StatusText.Text = decision.Reason;
            return false;
        }

        // Strictly NEVER append Enter (\r / \n) on insertion.
        _activeTerminalRuntime.Session.WriteInput(decision.SanitizedCommand);
        _learningStore.RecordSelection(decision.SanitizedCommand, contextKind, _activeTerminalRuntime.Buffer.CurrentWorkingDirectory, accepted: true);
        StatusText.Text = "Inserted command into shell prompt (not executed — review and press Enter).";
        FocusActivePane();
        return true;
    }

    private ShortcutScope GetActiveShortcutScope()
    {
        if (ConfirmDialogOverlay.Visibility == Visibility.Visible) return ShortcutScope.Modal;
        if (CommandPaletteOverlay.Visibility == Visibility.Visible) return ShortcutScope.Modal;
        if (ShortcutRefOverlay.Visibility == Visibility.Visible) return ShortcutScope.Modal;
        if (SettingsOverlay.Visibility == Visibility.Visible) return ShortcutScope.Settings;
        if (AssistantOverlay.Visibility == Visibility.Visible) return ShortcutScope.Assistant;
        if (ModuleOverlay.Visibility == Visibility.Visible)
        {
            return _activeModule switch
            {
                "files" => ShortcutScope.Files,
                "tasks" => ShortcutScope.Tasks,
                "packages" => ShortcutScope.Packages,
                "projects" => ShortcutScope.Development,
                _ => ShortcutScope.Modal
            };
        }
        return ShortcutScope.Terminal;
    }

    private void SelectTabByIndex(int zeroBasedIndex)
    {
        if (zeroBasedIndex >= 0 && zeroBasedIndex < _workspaceEngine.Workspaces.Count)
            ActivateWorkspace(_workspaceEngine.Workspaces[zeroBasedIndex].WorkspaceId);
    }

    private void CycleTab(int delta)
    {
        IReadOnlyList<WorkspaceTabState> list = _workspaceEngine.Workspaces;
        if (list.Count <= 1 || _workspaceEngine.ActiveWorkspace is null) return;
        int cur = 0;
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i].WorkspaceId, _workspaceEngine.ActiveWorkspace.WorkspaceId, StringComparison.OrdinalIgnoreCase)) { cur = i; break; }
        ActivateWorkspace(list[(cur + delta + list.Count) % list.Count].WorkspaceId);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 1. Dedicated Shortcut Capture Mode (never forwards keys to shell or executes actions)
        if (_capturingShortcutActionId is not null && SettingsOverlay.Visibility == Visibility.Visible && _settingsDraft is not null)
        {
            Key capKey = e.Key == Key.System ? e.SystemKey : e.Key;
            if (capKey is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt)
                return;

            e.Handled = true;
            if (capKey == Key.Escape)
            {
                _capturingShortcutActionId = null;
                RenderSettingsPage("shortcuts", SettingsSearchBox.Text);
                return;
            }

            var capParts = new List<string>(4);
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) capParts.Add("Ctrl");
            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) capParts.Add("Alt");
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) capParts.Add("Shift");
            capParts.Add(ShortcutRegistry.NormalizeKeyToken(capKey.ToString()));
            string capturedChord = ShortcutRegistry.NormalizeChord(string.Join("+", capParts));

            _settingsDraft.Shortcuts[_capturingShortcutActionId] = capturedChord;
            ShortcutActionDescriptor? capturedDesc = ShortcutRegistry.GetDescriptor(_capturingShortcutActionId);
            _settingsDraft.ShortcutOverrides.RemoveAll(id => id.Equals(_capturingShortcutActionId, StringComparison.OrdinalIgnoreCase));
            if (capturedDesc is null || !string.Equals(capturedChord, capturedDesc.DefaultChord, StringComparison.OrdinalIgnoreCase))
                _settingsDraft.ShortcutOverrides.Add(_capturingShortcutActionId);
            _capturingShortcutActionId = null;
            MarkSettingsDirty();
            RenderSettingsPage("shortcuts", SettingsSearchBox.Text);
            return;
        }

        // Strict modal trap: while ConfirmDialogOverlay is open, enforce ModalKeyboardPolicy
        // before any global or overlay shortcut dispatch.
        if (ConfirmDialogOverlay.Visibility == Visibility.Visible)
        {
            Key modalKey = e.Key == Key.System ? e.SystemKey : e.Key;
            bool isModOnly = modalKey is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;
            TerminalKeyCode mapped = modalKey switch
            {
                Key.Escape => TerminalKeyCode.Escape,
                Key.Tab => TerminalKeyCode.Tab,
                Key.Enter or Key.Return => TerminalKeyCode.Enter,
                Key.Space => TerminalKeyCode.Space,
                _ => TerminalKeyCode.None
            };
            ModalKeyAction decision = ModalKeyboardPolicy.Evaluate(
                mapped,
                ctrl: (Keyboard.Modifiers & ModifierKeys.Control) != 0,
                alt: (Keyboard.Modifiers & ModifierKeys.Alt) != 0,
                shift: (Keyboard.Modifiers & ModifierKeys.Shift) != 0,
                isModifierOnlyKey: isModOnly);

            if (decision == ModalKeyAction.CancelDialog)
            {
                OnConfirmDialogCancel(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (decision == ModalKeyAction.Block)
            {
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (CommandPaletteOverlay.Visibility == Visibility.Visible)
            {
                CloseCommandPalette();
                e.Handled = true;
                return;
            }
            if (ShortcutRefOverlay.Visibility == Visibility.Visible)
            {
                CloseShortcutReference();
                e.Handled = true;
                return;
            }
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                CancelAndCloseSettings();
                e.Handled = true;
                return;
            }
            if (SearchBar.Visibility == Visibility.Visible)
            {
                CloseSearchBar();
                e.Handled = true;
                return;
            }
            if (AssistantOverlay.Visibility == Visibility.Visible)
            {
                CloseAssistantOverlay();
                e.Handled = true;
                return;
            }
            if (ModuleOverlay.Visibility == Visibility.Visible)
            {
                if (_activeModule == "files" && _filesSurface.TryDismissInlineBar())
                {
                    e.Handled = true;
                    return;
                }
                CloseOverlay();
                e.Handled = true;
                return;
            }
            // Route Escape to embedded Files pane inline action bars when active in a split workspace
            if (_workspaceEngine.ActiveWorkspace is { } activeEscWs)
            {
                PaneTabGroup? escGroup = DynamicWorkspaceEngine.EnumerateGroups(activeEscWs.Root)
                    .FirstOrDefault(g => string.Equals(g.GroupId, activeEscWs.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
                if (escGroup?.ActivePane is { PaneType: WorkspacePaneType.Files } filesPane &&
                    _paneRegistry.GetSurface(filesPane.PaneId)?.FilesControl?.TryDismissInlineBar() == true)
                {
                    e.Handled = true;
                    return;
                }
            }
        }

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.ImeProcessed or Key.DeadCharProcessed)
            return;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt)
            return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        bool isFn = key is >= Key.F1 and <= Key.F12;
        if (!ctrl && !alt && !isFn)
            return;

        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(ShortcutRegistry.NormalizeKeyToken(key.ToString()));
        string chord = ShortcutRegistry.NormalizeChord(string.Join("+", parts));

        ShortcutScope activeScope = GetActiveShortcutScope();
        bool isTextFocused = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase
            or PasswordBox
            or ComboBox { IsEditable: true };

        // Ctrl+W: Fail-closed window-level guard for Close Focused Tab.
        // Always enforces EnableCtrlWCloseTab up front and requires verified TerminalInputOwnership approval
        // for Terminal/Editor panes regardless of whether focus is on workspace chrome, canvas is detached,
        // an overlay/modal is open, or a context menu is open.
        if (ctrl && !alt && !shift && key == Key.W)
        {
            bool isModalOrOverlayOpen =
                activeScope == ShortcutScope.Modal ||
                SettingsOverlay.Visibility == Visibility.Visible ||
                CommandPaletteOverlay.Visibility == Visibility.Visible ||
                ShortcutRefOverlay.Visibility == Visibility.Visible ||
                AssistantOverlay.Visibility == Visibility.Visible ||
                ModuleOverlay.Visibility == Visibility.Visible;

            bool isContextMenuOpen =
                Keyboard.FocusedElement is System.Windows.Controls.ContextMenu or System.Windows.Controls.MenuItem ||
                Mouse.Captured is System.Windows.Controls.ContextMenu or System.Windows.Controls.MenuItem;

            WorkspacePaneDescriptor? activePaneDesc = null;
            if (_workspaceEngine.ActiveWorkspace is { } ctrlWWs)
            {
                PaneTabGroup? activeGroup = DynamicWorkspaceEngine.EnumerateGroups(ctrlWWs.Root)
                    .FirstOrDefault(g => string.Equals(g.GroupId, ctrlWWs.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
                activePaneDesc = activeGroup?.ActivePane;
            }

            bool hasActivePane = activePaneDesc is not null || _activeTerminalRuntime is not null;
            bool isActivePaneTerminalOrEditor = activePaneDesc is not null
                ? activePaneDesc.PaneType is WorkspacePaneType.Terminal or WorkspacePaneType.Editor
                : _activeTerminalRuntime is not null;
            bool isActivePaneEditor = activePaneDesc is not null
                ? activePaneDesc.PaneType == WorkspacePaneType.Editor
                : _activeTerminalRuntime?.IsEditor == true;

            TerminalInputStateSnapshot? ownershipSnap = ActiveTerminalCanvas?.CaptureInputOwnershipSnapshot();

            if (!TerminalInputOwnership.ShouldWindowHandleCtrlWCloseTab(
                    enableCtrlWCloseTab: _effectiveSettings.Terminal.EnableCtrlWCloseTab,
                    isModalOrOverlayOpen: isModalOrOverlayOpen,
                    isTextInputFocused: isTextFocused,
                    isContextMenuOpen: isContextMenuOpen,
                    isActivePaneTerminalOrEditor: isActivePaneTerminalOrEditor,
                    isActivePaneEditor: isActivePaneEditor,
                    activeTerminalSnapshot: ownershipSnap,
                    hasActivePane: hasActivePane))
            {
                return;
            }

            RequestCloseActivePane(preventWindowClose: true);
            e.Handled = true;
            return;
        }

        string? actionId = _shortcutLookup.ResolveActionForChord(chord, activeScope, isTextFocused);
        if (actionId is null)
            return;

        if (activeScope == ShortcutScope.Terminal && ActiveTerminalCanvas is { } activeCanvas && IsTerminalKeyboardFocusOwned(activeCanvas))
        {
            var termState = new TerminalRoutingState(
                IsAlternateScreen: activeCanvas.IsAlternateScreenActive,
                HasActiveForegroundChild: activeCanvas.HasActiveForegroundProcess,
                MouseTrackingActive: activeCanvas.IsMouseTrackingActive,
                ApplicationCursorKeys: activeCanvas.IsApplicationCursorKeysActive);
            ForegroundInputRoutingMode routingMode = _effectiveSettings.Terminal.ResolveForegroundInputRoutingMode();
            if (!ShortcutRegistry.ShouldInterceptInTerminal(actionId, chord, routingMode, termState))
                return;
        }

        switch (actionId)
        {
            case "open.settings": ToggleSettingsOverlay(); e.Handled = true; return;
            case "open.palette": ToggleCommandPalette(); e.Handled = true; return;
            case "open.tools": OpenToolsMenu(); e.Handled = true; return;
            case "open.shortcut_reference": ToggleShortcutReference(); e.Handled = true; return;
            case "terminal.focus":
                CloseOverlay();
                CloseAssistantOverlay();
                CloseShortcutReference();
                FocusActivePane();
                e.Handled = true;
                return;
            case "terminal.release_focus_to_workctl":
                ReleaseFocusToWorkCtlChrome();
                e.Handled = true;
                return;
            case "open.assistant": ToggleAssistantOverlay(); e.Handled = true; return;
            case "open.tasks": ToggleTasksOverlay(); e.Handled = true; return;
            case "open.projects": ToggleProjectsOverlay(); e.Handled = true; return;
            case "open.files": ToggleFilesOverlay(); e.Handled = true; return;
            case "open.packages": TogglePackagesOverlay(); e.Handled = true; return;
            case "open.guide": ToggleGuideOverlay(); e.Handled = true; return;
            case "terminal.new_tab": OpenNewTab(_effectiveSettings.Startup.ResolveShellProfile(), ResolveDefaultStartingDirectory()); e.Handled = true; return;
            case "terminal.profile_picker": OpenProfilePickerMenu(); e.Handled = true; return;
            case "terminal.close_tab":
                if (_workspaceEngine.ActiveWorkspace is { } curWs) RequestCloseWorkspace(curWs.WorkspaceId);
                e.Handled = true;
                return;
            case "terminal.next_tab": CycleTab(1); e.Handled = true; return;
            case "terminal.prev_tab": CycleTab(-1); e.Handled = true; return;
            case "terminal.tab_1": SelectTabByIndex(0); e.Handled = true; return;
            case "terminal.tab_2": SelectTabByIndex(1); e.Handled = true; return;
            case "terminal.tab_3": SelectTabByIndex(2); e.Handled = true; return;
            case "terminal.tab_4": SelectTabByIndex(3); e.Handled = true; return;
            case "terminal.find": OpenSearchBar(); e.Handled = true; return;
            case "terminal.select_all": ActiveTerminalCanvas?.SelectAll(); e.Handled = true; return;
            case "terminal.copy": ActiveTerminalCanvas?.CopySelectionToClipboard(); e.Handled = true; return;
            case "terminal.paste": ActiveTerminalCanvas?.PasteFromClipboard(); e.Handled = true; return;
            case "terminal.zoom_in": ActiveTerminalCanvas?.AdjustFontSize(1.0); e.Handled = true; return;
            case "terminal.zoom_out": ActiveTerminalCanvas?.AdjustFontSize(-1.0); e.Handled = true; return;
            case "terminal.zoom_reset": ActiveTerminalCanvas?.ResetFontSize(); e.Handled = true; return;
            case "terminal.prev_command": if (NavigateObservedCommand(previous: true, failuresOnly: false)) e.Handled = true; return;
            case "terminal.next_command": if (NavigateObservedCommand(previous: false, failuresOnly: false)) e.Handled = true; return;
            case "terminal.prev_failure": if (NavigateObservedCommand(previous: true, failuresOnly: true)) e.Handled = true; return;
            case "terminal.next_failure": if (NavigateObservedCommand(previous: false, failuresOnly: true)) e.Handled = true; return;
            case "workspace.split_right": SplitActivePane(SplitOrientation.Vertical); e.Handled = true; return;
            case "workspace.split_down": SplitActivePane(SplitOrientation.Horizontal); e.Handled = true; return;
            case "workspace.new_internal_tab":
                if (_workspaceEngine.ActiveWorkspace is { } wsNewInt) AddInternalTabToGroup(wsNewInt.ActiveGroupId, WorkspacePaneType.Terminal);
                e.Handled = true;
                return;
            case "workspace.next_internal_tab": CycleInternalTab(1); e.Handled = true; return;
            case "workspace.prev_internal_tab": CycleInternalTab(-1); e.Handled = true; return;
            case "workspace.close_internal_tab": RequestCloseActivePane(); e.Handled = true; return;
            case "workspace.close_pane": RequestCloseActivePane(); e.Handled = true; return;
            case "workspace.toggle_maximize": ToggleMaximizePane(); e.Handled = true; return;
            case "workspace.equalize_splits": EqualizeActiveWorkspaceSplits(); e.Handled = true; return;
            case "workspace.preset_picker": OpenWorkspacePresetMenu(); e.Handled = true; return;
            case "workspace.coding_preset": OpenCodingWorkspacePreset(); e.Handled = true; return;
            case "window.new": OpenNewIndependentWindow(); e.Handled = true; return;
            case "workspace.focus_left": FocusPaneDirection("left"); e.Handled = true; return;
            case "workspace.focus_right": FocusPaneDirection("right"); e.Handled = true; return;
            case "workspace.focus_up": FocusPaneDirection("up"); e.Handled = true; return;
            case "workspace.focus_down": FocusPaneDirection("down"); e.Handled = true; return;
            case "workspace.resize_left": ResizeActiveWorkspaceSplit("left"); e.Handled = true; return;
            case "workspace.resize_right": ResizeActiveWorkspaceSplit("right"); e.Handled = true; return;
            case "workspace.resize_up": ResizeActiveWorkspaceSplit("up"); e.Handled = true; return;
            case "workspace.resize_down": ResizeActiveWorkspaceSplit("down"); e.Handled = true; return;

            // Contextual Module Actions (never bypass confirmation or safety guards)
            case "files.search":
                if (_activeModule == "files") _filesSurface.FocusFilter();
                else { OverlayFilterBox.Focus(); OverlayFilterBox.SelectAll(); }
                e.Handled = true;
                return;
            case "tasks.search":
            case "packages.search":
                OverlayFilterBox.Focus();
                OverlayFilterBox.SelectAll();
                e.Handled = true;
                return;
            case "dev.search":
                if (_activeModule == "projects") _projectsSurface.FocusFilter();
                else { OverlayFilterBox.Focus(); OverlayFilterBox.SelectAll(); }
                e.Handled = true;
                return;
            case "files.parent":
                if (_activeModule == "files") _filesSurface.NavigateUp();
                e.Handled = true;
                return;
            case "files.back":
                if (_activeModule == "files") _filesSurface.NavigateBack();
                e.Handled = true;
                return;
            case "files.forward":
                if (_activeModule == "files") _filesSurface.NavigateForward();
                e.Handled = true;
                return;
            case "files.address":
                if (_activeModule == "files") _filesSurface.FocusAddressBar();
                e.Handled = true;
                return;
            case "files.new_folder":
                if (_activeModule == "files") _filesSurface.TriggerNewFolder();
                e.Handled = true;
                return;
            case "files.rename":
                if (_activeModule == "files") _filesSurface.TriggerRename();
                e.Handled = true;
                return;
            case "files.toggle_hidden":
                if (_activeModule == "files") _filesSurface.ToggleHidden();
                e.Handled = true;
                return;
            case "files.refresh":
                if (_activeModule == "files") _ = _filesSurface.RefreshAsync();
                e.Handled = true;
                return;
            case "tasks.refresh": RefreshTasksList(); e.Handled = true; return;
            case "tasks.sort_mem": _taskSortMode = "mem"; RefreshTasksList(); e.Handled = true; return;
            case "tasks.sort_cpu": _taskSortMode = "cpu"; RefreshTasksList(); e.Handled = true; return;
            case "tasks.sort_pid": _taskSortMode = "pid"; RefreshTasksList(); e.Handled = true; return;
            case "tasks.sort_name": _taskSortMode = "name"; RefreshTasksList(); e.Handled = true; return;
            case "packages.refresh": LoadPackages(forceRefresh: true); e.Handled = true; return;
            case "dev.refresh":
                if (_activeModule == "projects") _ = _projectsSurface.LoadContextAsync(forceRefresh: true);
                else { CloseOverlay(); ToggleProjectsOverlay(); }
                e.Handled = true;
                return;
            case "assistant.submit": _ = ExecuteAssistantQueryAsync(AssistantInput.Text); e.Handled = true; return;
            case "settings.search": SettingsSearchBox.Focus(); SettingsSearchBox.SelectAll(); e.Handled = true; return;
            case "settings.save": SaveSettingsDraft(closeAfterSave: false); e.Handled = true; return;
        }
    }

    private void OnNewPowerShellTab(object sender, RoutedEventArgs e) => OpenNewTab(TerminalShellProfile.PowerShell);
    private void OnNewWinPsTab(object sender, RoutedEventArgs e) => OpenNewTab(TerminalShellProfile.WindowsPowerShell);
    private void OnNewCmdTab(object sender, RoutedEventArgs e) => OpenNewTab(TerminalShellProfile.Cmd);
    private void OnToggleTasks(object sender, RoutedEventArgs e) => ToggleTasksOverlay();
    private void OnToggleProjects(object sender, RoutedEventArgs e) => ToggleProjectsOverlay();
    private void OnToggleFiles(object sender, RoutedEventArgs e) => ToggleFilesOverlay();
    private void OnTogglePackages(object sender, RoutedEventArgs e) => TogglePackagesOverlay();
    private void OnToggleGuide(object sender, RoutedEventArgs e) => ToggleGuideOverlay();
    private void OnToggleAssistant(object sender, RoutedEventArgs e) => ToggleAssistantOverlay();
    private void OnTogglePalette(object sender, RoutedEventArgs e) => ToggleCommandPalette();
    private void OnCloseOverlay(object sender, RoutedEventArgs e) => CloseOverlay();
    private void OnCloseAssistant(object sender, RoutedEventArgs e) => CloseAssistantOverlay();

    // --- In-Terminal Search ---
    private void OpenSearchBar()
    {
        SearchBar.Visibility = Visibility.Visible;
        SearchInput.Focus();
        SearchInput.SelectAll();
    }

    private void CloseSearchBar()
    {
        SearchBar.Visibility = Visibility.Collapsed;
        if (ActiveTerminalCanvas is not null) ActiveTerminalCanvas.SearchHighlightQuery = null;
        SearchStatus.Text = string.Empty;
        FocusActivePane();
    }

    private void OnCloseSearch(object sender, RoutedEventArgs e) => CloseSearchBar();

    private void OnSearchInputChanged(object sender, TextChangedEventArgs e)
    {
        _searchSkipMatches = 0;
        RunSearch();
    }

    private void OnSearchInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _searchSkipMatches++;
            RunSearch(wrapOnMiss: true);
            e.Handled = true;
        }
    }

    private void OnSearchPrev(object sender, RoutedEventArgs e)
    {
        _searchSkipMatches++;
        RunSearch(wrapOnMiss: true);
    }

    private void OnSearchNext(object sender, RoutedEventArgs e)
    {
        _searchSkipMatches = Math.Max(0, _searchSkipMatches - 1);
        RunSearch(wrapOnMiss: false);
    }

    private void RunSearch(bool wrapOnMiss = false)
    {
        string q = SearchInput.Text;
        if (string.IsNullOrEmpty(q))
        {
            if (ActiveTerminalCanvas is not null) ActiveTerminalCanvas.SearchHighlightQuery = null;
            SearchStatus.Text = string.Empty;
            return;
        }
        bool found = ActiveTerminalCanvas is not null && ActiveTerminalCanvas.ScrollToSearchMatch(q, _searchSkipMatches);
        if (!found && wrapOnMiss && _searchSkipMatches > 0)
        {
            _searchSkipMatches = 0;
            found = ActiveTerminalCanvas is not null && ActiveTerminalCanvas.ScrollToSearchMatch(q, 0);
        }
        SearchStatus.Text = found ? $"Match #{_searchSkipMatches + 1}" : "No match";
        _telemetryLogger.Emit(
            "WorkCtlTerminal",
            TelemetryCategory.EssentialDiagnostics,
            DiagnosticSeverity.Info,
            "search.executed",
            found ? "found" : "no_match");
    }

    // --- Collapsible AI Assistant Drawer (Ctrl+Shift+A) ---
    private void ToggleAssistantOverlay(string? prefillQuestion = null, string? selectedFilePath = null)
    {
        if (prefillQuestion is null && AssistantOverlay.Visibility == Visibility.Visible)
        {
            CloseAssistantOverlay();
            return;
        }

        CloseOverlay();
        _assistantContextFile = selectedFilePath;
        AssistantOverlay.Visibility = Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(prefillQuestion))
            AssistantInput.Text = prefillQuestion;
        AssistantInput.Focus();
        AssistantInput.SelectAll();

        _ = Task.Run(async () =>
        {
            LocalAiRuntimeStatus status = await LocalAiRuntimeDiscovery.ProbeAsync().ConfigureAwait(false);
            Dispatcher.Invoke(() => TxtAssistantRuntime.Text = status.Summary);
        });

        if (!string.IsNullOrWhiteSpace(prefillQuestion))
            _ = ExecuteAssistantQueryAsync(prefillQuestion);
    }

    private void CloseAssistantOverlay()
    {
        _assistantGate.CancelCurrent();
        AssistantOverlay.Visibility = Visibility.Collapsed;
        FocusActivePane();
    }

    private void OnAssistantInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = ExecuteAssistantQueryAsync(AssistantInput.Text);
            e.Handled = true;
        }
    }

    private void OnAskAssistant(object sender, RoutedEventArgs e)
        => _ = ExecuteAssistantQueryAsync(AssistantInput.Text);

    private void OnAssistantRegenerate(object sender, RoutedEventArgs e)
    {
        string q = !string.IsNullOrWhiteSpace(_lastAssistantQuery) ? _lastAssistantQuery : AssistantInput.Text;
        if (!string.IsNullOrWhiteSpace(q))
            _ = ExecuteAssistantQueryAsync(q);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _liveRuntimeBindingsByDir = new(StringComparer.OrdinalIgnoreCase);

    private ContextRevalidationResult RevalidateAssistantAgainstLiveState(AssistantRequestContext? reqCtx, string suggestedCommand)
    {
        TerminalPaneRuntime? liveTerm = _activeTerminalRuntime;
        WorkspaceTabState? liveWs = _workspaceEngine.ActiveWorkspace;
        bool targetTabOpen = reqCtx is not null && _paneRegistry.GetAllTerminals().Any(t =>
            t.NumericTabId == reqCtx.TabId &&
            (string.IsNullOrWhiteSpace(reqCtx.PaneId) || string.Equals(t.PaneId, reqCtx.PaneId, StringComparison.OrdinalIgnoreCase)) &&
            !t.Session.HasExited);

        ShellReadinessSnapshot? currentSnap = BuildActiveShellReadinessSnapshot();
        long? liveContextGen = null;
        string? liveProjectId = liveWs?.ProjectId;
        if (liveTerm is not null && _services.SessionIntelligence.TryGetSnapshot(liveTerm.SessionId, out SessionIntelligenceContextSnapshot? liveIntelSnap) && liveIntelSnap is not null)
        {
            liveContextGen = liveIntelSnap.ContextGeneration;
            if (!string.IsNullOrWhiteSpace(liveIntelSnap.OwningProjectId))
                liveProjectId = liveIntelSnap.OwningProjectId;
        }

        string? liveCwd = liveTerm?.CurrentWorkingDirectory ?? liveWs?.ProjectRootPath;
        string? liveRuntimeBinding = null;
        if (!string.IsNullOrWhiteSpace(liveCwd))
        {
            string normDir = liveCwd.TrimEnd('\\', '/');
            _liveRuntimeBindingsByDir.TryGetValue(normDir, out liveRuntimeBinding);
        }

        return AssistantContextValidator.RevalidateForInsertion(
            reqCtx,
            currentSnap,
            suggestedCommand,
            currentSelectedFile: _assistantContextFile,
            currentProjectId: liveProjectId,
            currentRuntimeBinding: liveRuntimeBinding,
            targetTabStillOpen: targetTabOpen,
            currentWindowId: WindowId,
            currentWorkspaceId: liveTerm?.WorkspaceId ?? liveWs?.WorkspaceId,
            currentPaneId: liveTerm?.PaneId,
            currentSessionId: liveTerm?.SessionId,
            currentContextGeneration: liveContextGen);
    }

    private void RevalidateAssistantInsertUi()
    {
        if (AssistantOverlay.Visibility != Visibility.Visible || _lastAssistantResponse is null)
            return;
        if (string.IsNullOrWhiteSpace(_lastAssistantResponse.SuggestedCommand) || _lastAssistantResponse.Refused)
            return;

        ContextRevalidationResult reval = RevalidateAssistantAgainstLiveState(
            _lastAssistantResponse.RequestContext,
            _lastAssistantResponse.SuggestedCommand);

        BtnAssistantInsert.IsEnabled = reval.IsValid;
        BtnAssistantRegenerate.Visibility = reval.IsValid ? Visibility.Collapsed : Visibility.Visible;
        TxtAssistantInsertGuard.Text = reval.Reason ?? string.Empty;
    }

    private Brush SemanticBrush(string resourceKey)
        => (TryFindResource(resourceKey) as Brush) ?? Brushes.LightGray;

    private void ApplyModuleCategoryHeader(string categoryLabel, string accentBrushKey, string? breadcrumb = null)
    {
        Brush accent = SemanticBrush(accentBrushKey);
        OverlayAccentBar.Background = accent;
        OverlayCategoryBadge.Text = categoryLabel;
        OverlayCategoryBadge.Foreground = accent;
        OverlayCategoryPill.BorderBrush = accent;
        if (!string.IsNullOrWhiteSpace(breadcrumb))
        {
            OverlayBreadcrumb.Text = breadcrumb;
            OverlayBreadcrumb.Foreground = accent;
            OverlayBreadcrumb.Visibility = Visibility.Visible;
        }
        else
        {
            OverlayBreadcrumb.Visibility = Visibility.Collapsed;
        }
    }

    private async Task ExecuteAssistantQueryAsync(string query)
    {
        if (_effectiveSettings.Assistant.Mode.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        {
            TxtAssistantSourceBadge.Text = "[DISABLED IN SETTINGS]";
            TxtAssistantSourceBadge.Foreground = SemanticBrush("TextSecondaryBrush");
            TxtAssistantSourceBadge.Visibility = Visibility.Visible;
            TxtAssistantAnswer.Text = "The AI Assistant is currently disabled in Settings → AI Assistant.";
            AssistantCmdBox.Visibility = Visibility.Collapsed;
            return;
        }

        int timeoutSec = Math.Clamp(_effectiveSettings.Assistant.RequestTimeoutSeconds, 3, 120);
        using AsyncRequestTicket ticket = _assistantGate.Begin(TimeSpan.FromSeconds(timeoutSec));
        CancellationToken ct = ticket.Token;
        _lastAssistantQuery = query;

        TxtAssistantSourceBadge.Visibility = Visibility.Collapsed;
        TxtAssistantAnswer.Text = "Thinking (grounded in local workstation context)...";
        AssistantCmdBox.Visibility = Visibility.Collapsed;
        BtnAssistantCopy.Visibility = Visibility.Collapsed;
        BtnAssistantInsert.Visibility = Visibility.Collapsed;
        BtnAssistantRegenerate.Visibility = Visibility.Collapsed;
        BtnAssistantExplain.Visibility = Visibility.Collapsed;
        TxtAssistantExplanation.Visibility = Visibility.Collapsed;
        TxtAssistantInsertGuard.Text = string.Empty;

        TerminalPaneRuntime? boundTab = _activeTerminalRuntime;
        TerminalShellProfile profile = boundTab?.Profile ?? TerminalShellProfile.PowerShell;
        WorkspaceTabState? activeWs = _workspaceEngine.ActiveWorkspace;
        string cwd = boundTab?.Buffer.CurrentWorkingDirectory
            ?? boundTab?.Session.InitialWorkingDirectory
            ?? activeWs?.ProjectRootPath
            ?? _currentFileBrowserDir;
        bool settingsAllowsLlm = !_effectiveSettings.Assistant.Mode.Equals("DeterministicOnly", StringComparison.OrdinalIgnoreCase);
        bool useLlm = settingsAllowsLlm && (ChkUseLocalLlm.IsChecked == true);
        string? contextFile = _assistantContextFile;
        if (string.IsNullOrWhiteSpace(contextFile) && activeWs is not null)
        {
            PaneTabGroup? activeGroup = DynamicWorkspaceEngine.EnumerateGroups(activeWs.Root)
                .FirstOrDefault(g => string.Equals(g.GroupId, activeWs.ActiveGroupId, StringComparison.OrdinalIgnoreCase));
            contextFile = activeGroup?.ActivePane?.TargetFilePath;
        }
        // F-02: Keep Workspace Project, Terminal CWD, Selected File Ownership, and Verification Result strictly separate.
        // Never attach an unrelated project's verification headline as if it belonged to the active workspace project.
        string? activeWsProject = activeWs?.ProjectId;
        string? latestVerifyHeadline = null;
        string? latestVerifyProject = null;
        if (activeWs is not null)
        {
            foreach (PaneTabGroup g in DynamicWorkspaceEngine.EnumerateGroups(activeWs.Root))
            {
                foreach (WorkspacePaneDescriptor t in g.Tabs)
                {
                    if (t.PaneType != WorkspacePaneType.Verification) continue;
                    VerificationPaneControl? vc = _paneRegistry.GetSurface(t.PaneId)?.VerificationControl;
                    if (vc is null) continue;
                    string? headline = vc.LastReceipt?.DisplayHeadline ?? vc.LastVerificationSummary;
                    if (string.IsNullOrWhiteSpace(headline)) continue;
                    string? vProj = vc.LastReceipt?.ProjectId ?? t.ProjectId;
                    bool matchesWs = !string.IsNullOrWhiteSpace(activeWsProject)
                        ? string.Equals(vProj, activeWsProject, StringComparison.OrdinalIgnoreCase)
                        : (string.IsNullOrWhiteSpace(vProj) && string.Equals(vc.WorkingDirectory?.TrimEnd('\\', '/'), cwd.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
                    if (matchesWs)
                    {
                        latestVerifyHeadline = headline;
                        latestVerifyProject = vProj;
                        break;
                    }
                }
                if (latestVerifyHeadline is not null) break;
            }
        }
        var ctxParts = new List<string>
        {
            $"Workspace: {activeWsProject ?? activeWs?.Name ?? "Default"}",
            $"Shell CWD: {Path.GetFileName(cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}"
        };
        if (!string.IsNullOrWhiteSpace(contextFile))
            ctxParts.Add($"File: {Path.GetFileName(contextFile)}");
        if (!string.IsNullOrWhiteSpace(latestVerifyHeadline))
            ctxParts.Add($"Tests ({latestVerifyProject ?? activeWsProject ?? "active"}): {latestVerifyHeadline}");
        TxtAssistantRuntime.Text = string.Join(" · ", ctxParts);

        AssistantResponse resp;
        try
        {
            resp = await Task.Run(async () =>
            {
                ProjectSummary? owningProj = null;
                try
                {
                    WsctlProjectsResult wsRes = await _wsctlProvider.GetProjectsAsync(ct).ConfigureAwait(false);
                    string probe = !string.IsNullOrWhiteSpace(contextFile) ? contextFile : cwd;
                    owningProj = WorkstationContextBuilder.ResolveOwningProject(probe, wsRes.Projects);
                }
                catch
                {
                }

                UlvoProjectInspection? ulvoRuntime = null;
                string? inspectDir = owningProj?.FullPath
                    ?? (!string.IsNullOrWhiteSpace(contextFile) && File.Exists(contextFile) ? Path.GetDirectoryName(contextFile) : cwd);
                if (!string.IsNullOrWhiteSpace(inspectDir) &&
                    (File.Exists(Path.Combine(inspectDir, "ulvo.toml")) || owningProj is not null))
                {
                    try
                    {
                        UlvoProjectInspection insp = await _ulvoProvider.InspectProjectAsync(inspectDir, includeEnvStatus: false, ct).ConfigureAwait(false);
                        if (insp.HasConnector)
                            ulvoRuntime = insp;
                    }
                    catch
                    {
                    }
                }

                string? runtimeBinding = ulvoRuntime is { HasConnector: true }
                    ? $"{ulvoRuntime.ManifestName ?? "ulvo"}:{ulvoRuntime.PythonVersion ?? "managed"}"
                    : null;
                if (!string.IsNullOrWhiteSpace(cwd))
                    _liveRuntimeBindingsByDir[cwd.TrimEnd('\\', '/')] = runtimeBinding;

                long? boundContextGen = null;
                if (boundTab is not null &&
                    _services.SessionIntelligence.TryGetSnapshot(boundTab.SessionId, out SessionIntelligenceContextSnapshot? boundIntelSnap) &&
                    boundIntelSnap is not null)
                {
                    boundContextGen = boundIntelSnap.ContextGeneration;
                }

                var reqCtx = new AssistantRequestContext(
                    RequestId: Guid.NewGuid().ToString("N")[..12],
                    TabId: boundTab?.NumericTabId ?? -1,
                    SessionPid: boundTab?.Session.ProcessId ?? -1,
                    ShellProfile: profile,
                    WorkingDirectory: cwd,
                    SelectedFilePath: contextFile,
                    ProjectId: owningProj?.Id ?? activeWsProject,
                    RuntimeBinding: runtimeBinding,
                    WindowId: WindowId,
                    WorkspaceId: boundTab?.WorkspaceId ?? activeWs?.WorkspaceId,
                    PaneId: boundTab?.PaneId,
                    SessionId: boundTab?.SessionId,
                    ContextGeneration: boundContextGen);

                WorkspaceIndexSnapshot? wsSnap = null;
                try
                {
                    WorkspaceSnapshotResult snapRes = _workspaceKnowledgeService.GetOrReconcileSnapshot(
                        _effectiveSettings.Workspace,
                        fallbackWorkspaceRoot: _config.WorkspaceRoot,
                        targetPathForLiveCheck: cwd,
                        allowStale: true,
                        cancellationToken: ct);
                    wsSnap = snapRes.Snapshot;
                }
                catch
                {
                }

                WorkstationContextSnapshot ctx = WorkstationContextBuilder.Build(profile, cwd, contextFile, owningProj, ulvoRuntime: ulvoRuntime);
                CommandOutcomeAssessment? activeOutcome = null;
                bool activeOutcomeIsCurrent = true;
                string? activeTermSessionId = boundTab?.SessionId;
                if (_effectiveSettings.Intelligence.EnableOutcomeAssistance && !string.IsNullOrWhiteSpace(activeTermSessionId))
                {
                    activeOutcome = _services.SessionIntelligence.GetLatestCurrentContextOutcome(activeTermSessionId);
                    if (activeOutcome is null)
                    {
                        activeOutcome = _services.SessionIntelligence.GetLatestOutcome(activeTermSessionId, currentContextOnly: false);
                        activeOutcomeIsCurrent = false;
                    }
                }

                long? liveAvailableRamMb = SystemResourceProbe.TryGetAvailablePhysicalMemoryMb();
                IReadOnlyDictionary<string, CommandToolSpec>? liveRuntimeOverrides =
                    !string.IsNullOrWhiteSpace(activeTermSessionId) &&
                    _services.SessionIntelligence.TryGetPreparedSnapshot(activeTermSessionId, out PreparedCompletionSnapshot? preparedAssistantSnap) &&
                    preparedAssistantSnap?.ProviderCapabilities is not null
                        ? preparedAssistantSnap.ProviderCapabilities
                        : _services.ProviderDiscovery.GetSharedDynamicProviderOverlay();

                long requestTrustGen = ticket.Generation;
                StreamingTrustState beginTrust = StreamingTrustBoundary.BeginExplaining(requestTrustGen);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_windowClosed && _assistantGate.IsCurrent(requestTrustGen) && AssistantOverlay.Visibility == Visibility.Visible)
                    {
                        TxtAssistantAnswer.Text = beginTrust.DisplayText;
                        BtnAssistantInsert.IsEnabled = beginTrust.ActionableControlsEnabled;
                        BtnAssistantCopy.IsEnabled = beginTrust.ActionableControlsEnabled;
                    }
                });

                int streamedChunks = 0;
                long lastStreamUiTick = 0;
                AssistantResponse result = await _assistantService.AskAsync(
                    query,
                    ctx,
                    useLocalLlm: useLlm,
                    cancellationToken: ct,
                    requestContext: reqCtx,
                    workspaceIndex: wsSnap,
                    latestOutcome: activeOutcome,
                    latestOutcomeIsCurrentContext: activeOutcomeIsCurrent,
                    availableSystemRamMb: liveAvailableRamMb,
                    runtimeToolOverrides: liveRuntimeOverrides,
                    onTokenDelta: _ =>
                    {
                        int count = Interlocked.Increment(ref streamedChunks);
                        long nowTick = Environment.TickCount64;
                        if (nowTick - Volatile.Read(ref lastStreamUiTick) >= 120)
                        {
                            Volatile.Write(ref lastStreamUiTick, nowTick);
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (_windowClosed || AssistantOverlay.Visibility != Visibility.Visible) return;
                                long currentGen = _assistantGate.IsCurrent(requestTrustGen) ? requestTrustGen : requestTrustGen + 1;
                                StreamingTrustState partialTrust = StreamingTrustBoundary.FromUnverifiedTokenDelta(
                                    $"Explaining... (unverified stream, {count} chunks - actions disabled until validated)",
                                    requestTrustGen, currentGen);
                                if (partialTrust.Phase != StreamingTrustPhase.StaleRejected)
                                {
                                    TxtAssistantAnswer.Text = partialTrust.DisplayText;
                                    BtnAssistantInsert.IsEnabled = partialTrust.ActionableControlsEnabled;
                                    BtnAssistantCopy.IsEnabled = partialTrust.ActionableControlsEnabled;
                                }
                            });
                        }
                    }).ConfigureAwait(false);
                _telemetryLogger.Emit(
                    "WorkCtlTerminal",
                    TelemetryCategory.EssentialDiagnostics,
                    DiagnosticSeverity.Info,
                    "assistant.query_completed",
                    result.Refused ? "refused" : (result.EnrichmentValidationOutcome ?? "ok"));
                return result;
            }, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_windowClosed || !_assistantGate.IsCurrent(ticket.Generation) || AssistantOverlay.Visibility != Visibility.Visible)
            return;

        bool hostCmdSafe = !resp.Refused &&
            (string.IsNullOrWhiteSpace(resp.SuggestedCommand) || !VerifiedActionAuthorizer.HasUnsafeShellConstruct(resp.SuggestedCommand, out _));
        long liveTrustGen = _assistantGate.IsCurrent(ticket.Generation) ? ticket.Generation : ticket.Generation + 1;
        StreamingTrustState finalTrust = StreamingTrustBoundary.CompleteValidated(resp, hostCmdSafe, ticket.Generation, liveTrustGen);
        if (finalTrust.Phase == StreamingTrustPhase.StaleRejected)
            return;

        _lastAssistantResponse = resp;
        TxtAssistantAnswer.Text = finalTrust.DisplayText;
        BtnAssistantCopy.IsEnabled = !resp.Refused && !string.IsNullOrWhiteSpace(resp.SuggestedCommand) && hostCmdSafe;
        BtnAssistantInsert.IsEnabled = finalTrust.InsertionAllowed;

        (string badgeText, string badgeBrushKey) = resp.Refused
            ? ("[BLOCKED · SAFETY POLICY]", "AccentErrorBrush")
            : resp.AnswerSource switch
            {
                "VerifiedCommand" => ("[VERIFIED COMMAND · DETERMINISTIC]", "AccentSuccessBrush"),
                "GroundedWorkspaceKnowledge" => ("[GROUNDED WORKSPACE KNOWLEDGE]", "AccentSuccessBrush"),
                "GroundedArchitecture" => ("[GROUNDED ARCHITECTURE]", "AccentSuccessBrush"),
                "AiAssistedExplanation" => ("[VERIFIED COMMAND · AI-ASSISTED EXPLANATION]", "AccentAiBrush"),
                "UnverifiedAiSuggestion" => ("[UNVERIFIED AI SUGGESTION · REVIEW CAREFULLY]", "AccentWarningBrush"),
                "ModelGeneratedExplanation" => ("[MODEL-GENERATED EXPLANATION · UNVERIFIED]", "AccentWarningBrush"),
                "ClarificationRequested" => ("[CLARIFICATION NEEDED]", "TextSecondaryBrush"),
                _ => ("[DETERMINISTIC GUIDANCE]", "TextSecondaryBrush")
            };
        TxtAssistantSourceBadge.Text = badgeText;
        TxtAssistantSourceBadge.Foreground = SemanticBrush(badgeBrushKey);
        TxtAssistantSourceBadge.Visibility = Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(resp.SuggestedCommand) && !resp.Refused)
        {
            TxtAssistantMeta.Text = $"[{resp.Risk}] · {resp.AnswerSource} · Provider: {resp.Provider} · Backend: {resp.BackendUsed} · Shell: {resp.Shell}";
            TxtAssistantCommand.Text = resp.SuggestedCommand;
            AssistantCmdBox.Visibility = Visibility.Visible;
            BtnAssistantCopy.Visibility = Visibility.Visible;
            BtnAssistantInsert.Visibility = Visibility.Visible;
            BtnAssistantExplain.Visibility = Visibility.Visible;
            RevalidateAssistantInsertUi();
        }
        else
        {
            TxtAssistantInsertGuard.Text = resp.Refused
                ? "Blocked by WorkCtl safety policy."
                : (resp.Uncertainty ?? string.Empty);
            BtnAssistantExplain.Visibility = Visibility.Visible;
        }

        var detailLines = new List<string>
        {
            $"Source: {resp.AnswerSource} (Backend: {resp.BackendUsed} · Tier: {resp.RoutingTier ?? "Deterministic"})",
            $"Provenance: Fact={resp.FactSource ?? resp.AnswerSource} · Explanation={resp.ExplanationSource ?? "Deterministic"} · Validation={resp.EnrichmentValidationOutcome ?? "None"}",
            $"Explanation: {resp.Explanation}",
            $"Evidence: {string.Join(", ", resp.Evidence)}"
        };
        if (!string.IsNullOrWhiteSpace(resp.ContextPacketId))
            detailLines.Add($"Context Packet: {resp.ContextPacketId} (fingerprint: {resp.ContextFingerprint ?? "n/a"})");
        if (resp.RequestContext is not null)
            detailLines.Add($"Bound Context: Tab #{resp.RequestContext.TabId} (PID {resp.RequestContext.SessionPid}) · {resp.RequestContext.ShellProfile} · {resp.RequestContext.WorkingDirectory}");
        if (resp.Prerequisites.Count > 0)
            detailLines.Add($"Prerequisites: {string.Join("; ", resp.Prerequisites)}");
        if (!string.IsNullOrWhiteSpace(resp.Uncertainty))
            detailLines.Add($"Uncertainty: {resp.Uncertainty}");
        TxtAssistantExplanation.Text = string.Join(Environment.NewLine, detailLines);
    }

    private void OnAssistantCopyCommand(object sender, RoutedEventArgs e)
    {
        if (_lastAssistantResponse is null || string.IsNullOrWhiteSpace(_lastAssistantResponse.SuggestedCommand) || _lastAssistantResponse.Refused)
            return;
        if (VerifiedActionAuthorizer.HasUnsafeShellConstruct(_lastAssistantResponse.SuggestedCommand, out string unsafeCopyReason))
        {
            TxtAssistantInsertGuard.Text = $"Copy blocked by WorkCtl safety policy ({unsafeCopyReason}).";
            StatusText.Text = TxtAssistantInsertGuard.Text;
            return;
        }
        SafeCopyToClipboard(_lastAssistantResponse.SuggestedCommand);
    }

    private void OnAssistantInsertCommand(object sender, RoutedEventArgs e)
    {
        if (_lastAssistantResponse is null || string.IsNullOrWhiteSpace(_lastAssistantResponse.SuggestedCommand) || _lastAssistantResponse.Refused)
            return;
        if (VerifiedActionAuthorizer.HasUnsafeShellConstruct(_lastAssistantResponse.SuggestedCommand, out string unsafeInsertReason))
        {
            TxtAssistantInsertGuard.Text = $"Blocked by WorkCtl safety policy ({unsafeInsertReason}).";
            BtnAssistantInsert.IsEnabled = false;
            return;
        }

        AssistantRequestContext? reqCtx = _lastAssistantResponse.RequestContext;
        ContextRevalidationResult reval = RevalidateAssistantAgainstLiveState(
            reqCtx,
            _lastAssistantResponse.SuggestedCommand);

        if (!reval.IsValid)
        {
            BtnAssistantInsert.IsEnabled = false;
            BtnAssistantRegenerate.Visibility = Visibility.Visible;
            TxtAssistantInsertGuard.Text = reval.Reason ?? "Context changed — Insert disabled.";
            StatusText.Text = TxtAssistantInsertGuard.Text;
            return;
        }

        if (TrySafeInsertIntoActiveShell(
                _lastAssistantResponse.SuggestedCommand,
                contextKind: "assistant",
                expectedTabId: reqCtx?.TabId,
                expectedSessionPid: reqCtx?.SessionPid,
                expectedProfile: reqCtx?.ShellProfile,
                expectedWorkingDirectory: reqCtx?.WorkingDirectory))
        {
            CloseAssistantOverlay();
        }
    }

    private void OnAssistantExplain(object sender, RoutedEventArgs e)
    {
        TxtAssistantExplanation.Visibility = TxtAssistantExplanation.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    // --- Drawer Common Helpers ---
    private void CloseOverlay()
    {
        _drawerGate.CancelCurrent();
        _filesSurface.Deactivate();
        _projectsSurface.Deactivate();
        SurfaceHostPresenter.Content = null;
        SurfaceHostPresenter.Visibility = Visibility.Collapsed;
        LegacyModulePanel.Visibility = Visibility.Visible;
        ModuleOverlay.Visibility = Visibility.Collapsed;
        OverlayDetailPanel.Visibility = Visibility.Collapsed;
        OverlayHeaderActions.Children.Clear();
        _activeModule = null;
        _forceKillArmed = false;
        FocusActivePane();
    }

    private bool BeginSurfaceHost(IManagementSurfaceContent surface, string subtitle)
    {
        if (_activeModule == surface.SurfaceId && ModuleOverlay.Visibility == Visibility.Visible)
        {
            CloseOverlay();
            return false;
        }

        _drawerGate.CancelCurrent();
        _assistantGate.CancelCurrent();
        AssistantOverlay.Visibility = Visibility.Collapsed;
        _activeModule = surface.SurfaceId;
        _forceKillArmed = false;

        OverlayTitle.Text = surface.Title;
        OverlaySubtitle.Text = subtitle;
        ApplyModuleCategoryHeader(surface.CategoryBadge, surface.AccentBrushKey);

        LegacyModulePanel.Visibility = Visibility.Collapsed;
        SurfaceHostPresenter.Content = surface;
        SurfaceHostPresenter.Visibility = Visibility.Visible;
        ModuleOverlay.Visibility = Visibility.Visible;
        return true;
    }

    private bool BeginModule(string moduleName, string title, string subtitle)
    {
        if (_activeModule == moduleName && ModuleOverlay.Visibility == Visibility.Visible)
        {
            CloseOverlay();
            return false;
        }

        _drawerGate.CancelCurrent();
        _assistantGate.CancelCurrent();
        AssistantOverlay.Visibility = Visibility.Collapsed;
        _activeModule = moduleName;
        _allDrawerItems = [];
        _filteredDrawerItems = [];
        _forceKillArmed = false;
        SurfaceHostPresenter.Content = null;
        SurfaceHostPresenter.Visibility = Visibility.Collapsed;
        LegacyModulePanel.Visibility = Visibility.Visible;
        OverlayHeaderActions.Children.Clear();
        OverlayTitle.Text = title;
        OverlaySubtitle.Text = subtitle;
        OverlayFilterBox.Text = string.Empty;
        OverlayList.Items.Clear();
        OverlayDetailPanel.Visibility = Visibility.Collapsed;
        ModuleOverlay.Visibility = Visibility.Visible;
        OverlayFilterBox.Focus();
        return true;
    }

    private void PopulateDrawerItems(List<DrawerItem> items)
    {
        _allDrawerItems = items;
        ApplyDrawerFilter();
    }

    private void ApplyDrawerFilter()
    {
        string filter = OverlayFilterBox.Text.Trim();
        _filteredDrawerItems.Clear();
        OverlayList.Items.Clear();

        if (_activeModule == "tasks" && _lastAllProcesses.Count > 0)
        {
            // Search the FULL process snapshot BEFORE applying the display cap (matches Name and PID).
            IEnumerable<ProcessEntrySnapshot> matched = string.IsNullOrEmpty(filter)
                ? _lastAllProcesses
                : _lastAllProcesses.Where(p =>
                    p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    p.Pid.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase));

            IEnumerable<ProcessEntrySnapshot> sorted = _taskSortMode switch
            {
                "cpu" => matched.OrderByDescending(p => p.CpuPercentApprox).ThenByDescending(p => p.WorkingSetBytes),
                "pid" => matched.OrderBy(p => p.Pid),
                "name" => matched.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
                _ => matched.OrderByDescending(p => p.WorkingSetBytes)
            };

            int taskLimit = Math.Clamp(_effectiveSettings.Modules.TaskManagerResultLimit, 20, 500);
            foreach (ProcessEntrySnapshot p in sorted.Take(taskLimit))
            {
                double mb = p.WorkingSetBytes / (1024.0 * 1024.0);
                var item = new DrawerItem($"{p.Pid,6}  {p.CpuPercentApprox,5:F1}%  {mb,7:F1} MB  {p.Name}", p);
                _filteredDrawerItems.Add(item);
                OverlayList.Items.Add(item.Display);
            }
            return;
        }

        foreach (DrawerItem item in _allDrawerItems)
        {
            bool matches = string.IsNullOrEmpty(filter) ||
                item.Display.Contains(filter, StringComparison.OrdinalIgnoreCase);

            if (!matches && _activeModule == "guide" && item.Payload is GuideEntry ge)
            {
                matches = ge.Command.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                          ge.Summary.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                          ge.Provider.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                          ge.Category.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                          ge.Topic.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                          ge.Example.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                          ge.Tags.Any(t => t.Contains(filter, StringComparison.OrdinalIgnoreCase));
            }

            if (matches)
            {
                _filteredDrawerItems.Add(item);
                OverlayList.Items.Add(item.Display);
            }
        }
    }

    private DrawerItem? GetSelectedDrawerItem()
    {
        int idx = OverlayList.SelectedIndex;
        if (idx < 0 || idx >= _filteredDrawerItems.Count) return null;
        return _filteredDrawerItems[idx];
    }

    private void OnOverlayFilterChanged(object sender, TextChangedEventArgs e) => ApplyDrawerFilter();

    private void OnOverlayFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && OverlayList.Items.Count > 0)
        {
            OverlayList.SelectedIndex = 0;
            OverlayList.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && OverlayList.Items.Count > 0)
        {
            OverlayList.SelectedIndex = 0;
            ExecuteSelectedDrawerDefaultAction();
            e.Handled = true;
        }
    }

    private void OnOverlayDoubleClick(object sender, MouseButtonEventArgs e) => ExecuteSelectedDrawerDefaultAction();

    private void ExecuteSelectedDrawerDefaultAction()
    {
        DrawerItem? item = GetSelectedDrawerItem();
        if (item is null) return;

        if (_activeModule == "palette" && item.Payload is Action action)
        {
            CloseOverlay();
            action();
            return;
        }

        if (_activeModule == "guide" && item.Payload is GuideEntry guide)
        {
            if (TrySafeInsertIntoActiveShell(guide.Example, contextKind: "guide"))
                CloseOverlay();
        }
    }

    private void NavigateShellToDirectory(string dirPath)
    {
        if (_activeTerminalRuntime is null) { StatusText.Text = "Navigation unavailable: no active shell session."; return; }
        NavigateTerminalRuntimeToDirectory(_activeTerminalRuntime, dirPath);
    }

    private void NavigateTerminalRuntimeToDirectory(TerminalPaneRuntime targetTab, string dirPath)
    {
        if (targetTab.Session.HasExited) { StatusText.Text = "Navigation unavailable: shell session exited."; return; }
        ShellReadinessSnapshot snap = EvaluateTerminalRuntime(targetTab).ReadinessSnapshot;
        ShellActionDecision decision = ConPtyTerminalSession.EvaluateShellAction(
            ShellActionKind.DirectoryNavigation, dirPath, snap,
            expectedTabId: targetTab.NumericTabId, expectedSessionPid: targetTab.Session.ProcessId, expectedProfile: targetTab.Profile);

        if (!decision.Allowed || decision.SanitizedCommand is null)
        {
            if (!string.IsNullOrWhiteSpace(decision.CopyFallbackCommand))
            { SafeCopyToClipboard(decision.CopyFallbackCommand); StatusText.Text = $"{decision.Reason} Copied safe command to clipboard instead."; }
            else StatusText.Text = decision.Reason;
            return;
        }

        targetTab.Session.WriteInput(decision.SanitizedCommand + "\r");
        targetTab.FocusContent();
        StatusText.Text = $"Navigation requested to {dirPath}...";
        _ = ConfirmNavigationAsync(targetTab, dirPath);
    }

    private async Task ConfirmNavigationAsync(TerminalPaneRuntime tab, string expectedDir)
    {
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(100).ConfigureAwait(false);
            if (_windowClosed) return;
            if (tab.Session.HasExited)
            {
                _ = Dispatcher.BeginInvoke(() => { if (!_windowClosed && ReferenceEquals(_activeTerminalRuntime, tab)) StatusText.Text = "Navigation unavailable: shell session exited."; });
                return;
            }
            if (ConPtyTerminalSession.PathsEqual(tab.Buffer.CurrentWorkingDirectory, expectedDir))
            {
                _ = Dispatcher.BeginInvoke(() => { if (!_windowClosed && ReferenceEquals(_activeTerminalRuntime, tab)) StatusText.Text = $"Navigation confirmed: {expectedDir}"; });
                return;
            }
        }
        _ = Dispatcher.BeginInvoke(() => { if (!_windowClosed && ReferenceEquals(_activeTerminalRuntime, tab)) StatusText.Text = $"Navigation unconfirmed (reported CWD: {tab.Buffer.CurrentWorkingDirectory ?? "unknown"})."; });
    }

    private Button MakeDrawerButton(string label, RoutedEventHandler onClick, uint bgRgb = 0x1C1C1C, uint fgRgb = 0xE6E6E6)
    {
        var btn = new Button
        {
            Content = label,
            Margin = new Thickness(0, 0, 6, 4),
            Padding = new Thickness(8, 3, 8, 3),
            FontSize = 11,
            Background = new SolidColorBrush(Color.FromRgb((byte)(bgRgb >> 16), (byte)((bgRgb >> 8) & 0xFF), (byte)(bgRgb & 0xFF))),
            Foreground = new SolidColorBrush(Color.FromRgb((byte)(fgRgb >> 16), (byte)((fgRgb >> 8) & 0xFF), (byte)(fgRgb & 0xFF))),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
            Cursor = Cursors.Hand
        };
        btn.Click += onClick;
        return btn;
    }

    // --- 1. Tasks Drawer (Inspect + Sort + Impact Preview + Guarded Terminate) ---
    private void ToggleTasksOverlay()
    {
        if (!BeginModule("tasks", "Task Manager (Guarded)", "Loading live Windows processes via WindowsTelemetryProvider..."))
            return;

        ApplyModuleCategoryHeader("MACHINE", "AccentNeutralBrush");
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Sort: RAM", (_, _) => { _taskSortMode = "mem"; RefreshTasksList(); }));
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Sort: CPU", (_, _) => { _taskSortMode = "cpu"; RefreshTasksList(); }));
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Sort: PID", (_, _) => { _taskSortMode = "pid"; RefreshTasksList(); }));
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Sort: Name", (_, _) => { _taskSortMode = "name"; RefreshTasksList(); }));
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Refresh", (_, _) => RefreshTasksList()));

        RefreshTasksList();
    }

    private void RefreshTasksList()
    {
        AsyncRequestTicket ticket = _drawerGate.Begin(TimeSpan.FromSeconds(10));
        string sortMode = _taskSortMode;
        ProcessSortField sortField = sortMode switch
        {
            "cpu" => ProcessSortField.Cpu,
            "pid" => ProcessSortField.Pid,
            "name" => ProcessSortField.Name,
            _ => ProcessSortField.Memory
        };

        // Do not pass ticket.Token to Task.Run so the worker always enters `using (ticket)` and disposes its CTS.
        _ = Task.Run(() =>
        {
            using (ticket)
            {
                if (ticket.Token.IsCancellationRequested) return;
                // Capture FULL process snapshot so search/filtering operates over all processes before capping display.
                ProcessListSnapshot snap = _telemetryProvider.GetProcesses(limit: 2000, sort: sortField, filter: null, resolveOwners: false);
                if (ticket.Token.IsCancellationRequested) return;

                long gen = ticket.Generation;
                IReadOnlyList<ProcessEntrySnapshot> allProcs = snap.AllProcesses ?? snap.TopProcesses;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_windowClosed || !_drawerGate.IsCurrent(gen) || _activeModule != "tasks") return;
                    _lastAllProcesses = allProcs;
                    double totalGb = snap.TotalWorkingSetBytes / (1024.0 * 1024.0 * 1024.0);
                    string sortLabel = sortMode == "cpu" ? "CPU% (SAMPLED)" : sortMode.ToUpperInvariant();
                    OverlaySubtitle.Text = $"{snap.TotalProcessCount} processes · {totalGb:F2} GB RAM · Sort: {sortLabel} · Search matches all processes";
                    ApplyDrawerFilter();
                });
            }
        });
    }

    // --- 2. Projects & Runtimes Drawer (WSCTL + ULVO + UTAVO + Workspace Knowledge) ---
    private void ToggleProjectsOverlay()
    {
        if (!BeginSurfaceHost(_projectsSurface, "WSCTL · ULVO · UTAVO · Workspace Knowledge"))
            return;

        _ = _projectsSurface.LoadContextAsync(forceRefresh: false);
        _projectsSurface.FocusFilter();
    }

    // --- 3. Files Explorer Surface (FileSystemService + ProtectedPathPolicy + Project Context) ---
    private void ToggleFilesOverlay()
    {
        if (!BeginSurfaceHost(_filesSurface, "Project-aware Explorer · ProtectedPathPolicy · Recycle Bin delete"))
            return;

        string targetDir = !string.IsNullOrWhiteSpace(_currentFileBrowserDir) && Directory.Exists(_currentFileBrowserDir)
            ? _currentFileBrowserDir
            : (_activeTerminalRuntime?.Buffer.CurrentWorkingDirectory ?? _config.WorkspaceRoot);
        string authorityRoot = Directory.Exists(_config.WorkspaceRoot) ? _config.WorkspaceRoot : targetDir;
        _ = _sharedWorkspaceContext.EnsureAuthorityReadyAsync(_effectiveSettings.Workspace, authorityRoot);
        _filesSurface.InitializeDirectory(targetDir);
        _filesSurface.FocusFilter();
    }

    // --- 4. Packages Drawer (WinGet + Scoop, Strict Separation + Cached Freshness) ---
    private void TogglePackagesOverlay()
    {
        if (!BeginModule("packages", "Packages (WinGet & Scoop)", "Querying installed Scoop and WinGet packages (read-only)..."))
            return;

        ApplyModuleCategoryHeader("PACKAGES", "AccentPackagesBrush", "Scoop · WinGet");
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Force Refresh", (_, _) => LoadPackages(forceRefresh: true)));
        LoadPackages(forceRefresh: false);
    }

    private void LoadPackages(bool forceRefresh)
    {
        AsyncRequestTicket ticket = _drawerGate.Begin(TimeSpan.FromSeconds(20));
        OverlaySubtitle.Text = forceRefresh ? "Refreshing live Scoop & WinGet inventory..." : "Loading Scoop & WinGet inventory...";
        _ = Task.Run(async () =>
        {
            using (ticket)
            {
                try
                {
                    if (ticket.Token.IsCancellationRequested) return;
                    int pkgLimit = Math.Clamp(_effectiveSettings.Modules.PackagesResultLimit, 20, 1000);
                    PackageListResult res = await _packageProvider.ListInstalledAsync(limit: pkgLimit, cancellationToken: ticket.Token, forceRefresh: forceRefresh).ConfigureAwait(false);
                    long gen = ticket.Generation;
                    string pkgFilter = _effectiveSettings.Modules.PackagesDefaultProviderFilter;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_windowClosed || !_drawerGate.IsCurrent(gen) || _activeModule != "packages") return;
                        string fresh = res.FromCache ? "cached" : "live";
                        IEnumerable<PackageEntry> pkgs = res.Packages;
                        if (pkgFilter.Equals("Scoop", StringComparison.OrdinalIgnoreCase))
                            pkgs = pkgs.Where(p => p.Manager == PackageManagerKind.Scoop);
                        else if (pkgFilter.Equals("WinGet", StringComparison.OrdinalIgnoreCase))
                            pkgs = pkgs.Where(p => p.Manager == PackageManagerKind.WinGet);
                        List<PackageEntry> filteredPkgs = pkgs.ToList();
                        OverlaySubtitle.Text = $"Scoop: {res.ScoopStatus} · WinGet: {res.WinGetStatus} · {filteredPkgs.Count} packages ({fresh}, filter: {pkgFilter})";
                        var items = new List<DrawerItem>(filteredPkgs.Count);
                        foreach (PackageEntry pkg in filteredPkgs)
                        {
                            string badge = pkg.Manager == PackageManagerKind.Scoop ? "[Scoop] " : "[WinGet]";
                            items.Add(new DrawerItem($"{badge} {pkg.Name,-28} {pkg.Version,-14} ({pkg.Source})", pkg));
                        }
                        PopulateDrawerItems(items);
                    });
                }
                catch (OperationCanceledException)
                {
                }
            }
        });
    }

    // --- 5. Unified Command Guide Drawer ---
    private GuideContextResolution ResolveActiveGuideContext()
    {
        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
        string? activeCwd = _activeTerminalRuntime?.CurrentWorkingDirectory;
        IReadOnlyList<ProjectCardModel> knownProjects = _sharedWorkspaceContext.CurrentContext.Projects;
        return GuideContextResolver.Resolve(
            activeWorkspaceProjectId: ws?.ProjectId,
            activeWorkspaceProjectRoot: ws?.ProjectRootPath,
            activeTerminalCwd: activeCwd,
            knownProjects: knownProjects);
    }

    private IReadOnlyDictionary<string, GuideCatalog.GuideToolStatus> BuildGuideToolStatuses()
    {
        var statuses = new Dictionary<string, GuideCatalog.GuideToolStatus>(StringComparer.OrdinalIgnoreCase);
        ProviderAvailabilitySummary prov = _sharedWorkspaceContext.CurrentContext.Providers;
        statuses["wsctl"] = prov.WsctlStatus == ProviderStatus.Available ? GuideCatalog.GuideToolStatus.InstalledVerified : GuideCatalog.GuideToolStatus.Unavailable;
        statuses["ulvo"] = prov.UlvoStatus == ProviderStatus.Available ? GuideCatalog.GuideToolStatus.InstalledVerified : GuideCatalog.GuideToolStatus.Unavailable;
        statuses["utavo"] = prov.UtavoStatus == ProviderStatus.Available ? GuideCatalog.GuideToolStatus.InstalledVerified : GuideCatalog.GuideToolStatus.Unavailable;
        statuses["wctl"] = GuideCatalog.GuideToolStatus.InstalledVerified;
        statuses["workctl"] = GuideCatalog.GuideToolStatus.InstalledVerified;

        IReadOnlyDictionary<string, CommandToolSpec>? discovered =
            _activeTerminalRuntime is not null &&
            _services.SessionIntelligence.TryGetPreparedSnapshot(_activeTerminalRuntime.SessionId, out PreparedCompletionSnapshot? guidePreparedSnap) &&
            guidePreparedSnap?.ProviderCapabilities is not null
                ? guidePreparedSnap.ProviderCapabilities
                : _services.ProviderDiscovery.GetSharedDynamicProviderOverlay();
        if (discovered is not null)
        {
            foreach ((string key, CommandToolSpec spec) in discovered)
            {
                statuses[key] = spec.Availability == CommandAvailabilityState.Installed
                    ? GuideCatalog.GuideToolStatus.InstalledVerified
                    : GuideCatalog.GuideToolStatus.Unavailable;
            }
        }
        return statuses;
    }

    private void RefreshGuideOverlayIfOpen()
    {
        if (ModuleOverlay.Visibility == Visibility.Visible && _activeModule == "guide")
            PopulateGuideOverlayContent();
    }

    private void ToggleGuideOverlay()
    {
        GuideContextResolution guideCtx = ResolveActiveGuideContext();
        if (!BeginModule("guide", "Unified Command Guide", guideCtx.SubtitleText))
            return;

        PopulateGuideOverlayContent();
    }

    private void PopulateGuideOverlayContent()
    {
        GuideContextResolution guideCtx = ResolveActiveGuideContext();
        OverlaySubtitle.Text = guideCtx.SubtitleText;
        ApplyModuleCategoryHeader("REFERENCE", "AccentNeutralBrush", guideCtx.HeaderContextText);

        // Phase 4A A1.1: Strictly non-blocking UI projection (zero filesystem scans on UI thread).
        MultiRuntimeContextEnvelope? runtimeEnvelope = _activeTerminalRuntime is not null
            ? _services.SessionIntelligence.GetMultiRuntimeContextEnvelope(
                _activeTerminalRuntime.SessionId,
                allowSynchronousScan: false,
                discoveryForBackgroundRefresh: _services.ProviderDiscovery)
            : null;
        PreparedCompletionSnapshot? overlayPreparedSnap = null;
        if (_activeTerminalRuntime is not null)
            _services.SessionIntelligence.TryGetPreparedSnapshot(_activeTerminalRuntime.SessionId, out overlayPreparedSnap);

        var activeRuntimeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(guideCtx.ActiveRuntimeFamily))
            activeRuntimeSet.Add(guideCtx.ActiveRuntimeFamily);
        if (!string.IsNullOrWhiteSpace(runtimeEnvelope?.RuntimeBinding.RuntimeKind))
            activeRuntimeSet.Add(runtimeEnvelope.RuntimeBinding.RuntimeKind);
        if (overlayPreparedSnap?.ProjectManifest?.DetectedEcosystems is { Count: > 0 } ecosystems)
        {
            foreach (string rf in ecosystems)
                activeRuntimeSet.Add(rf);
        }
        IReadOnlyCollection<string>? activeRuntimes = activeRuntimeSet.Count > 0 ? activeRuntimeSet : null;
        IReadOnlyDictionary<string, GuideCatalog.GuideToolStatus> toolStatuses = BuildGuideToolStatuses();
        IReadOnlyDictionary<string, CommandToolSpec> dynamicProviders =
            overlayPreparedSnap?.ProviderCapabilities is not null
                ? overlayPreparedSnap.ProviderCapabilities
                : _services.ProviderDiscovery.GetSharedDynamicProviderOverlay();
        IntelligenceStatusSummary intelStatus = _services.ProviderDiscovery.BuildIntelligenceStatusSummary();
        string componentSegment = runtimeEnvelope?.ActiveComponent is { CompatibilityLevel: >= ComponentCompatibilityLevel.L1StaticManifest } activeComp
            ? $" \u00B7 {activeComp.ShortBadgeLabel}"
            : (!string.IsNullOrWhiteSpace(runtimeEnvelope?.ComponentDiscoveryStatus)
                ? $" \u00B7 {runtimeEnvelope.ComponentDiscoveryStatus}"
                : string.Empty);
        OverlaySubtitle.Text = $"{guideCtx.SubtitleText}{componentSegment} \u00B7 Intelligence: {intelStatus.StatusLabel}";
        var tooltipLines = new List<string>(intelStatus.DetailLines);
        if (activeRuntimeSet.Count > 0)
            tooltipLines.Add($"Detected runtimes: {string.Join(", ", activeRuntimeSet.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))}");
        if (!string.IsNullOrWhiteSpace(runtimeEnvelope?.RepositoryRoot))
            tooltipLines.Add($"Repository root: {runtimeEnvelope.RepositoryRoot}");
        if (!string.IsNullOrWhiteSpace(runtimeEnvelope?.ComponentRoot))
            tooltipLines.Add($"Component root: {runtimeEnvelope.ComponentRoot}");
        if (runtimeEnvelope?.ActiveComponent is { } compDetails)
            tooltipLines.Add($"Details: {compDetails.ProvenanceSummary}");
        if (!string.IsNullOrWhiteSpace(runtimeEnvelope?.DevelopmentService))
            tooltipLines.Add($"Dev service (declared static): {runtimeEnvelope.DevelopmentService}");
        if (runtimeEnvelope?.DevelopmentServices is { } devSvcSnap)
        {
            foreach (string line in _services.SharedIntelligence.BuildDevelopmentServiceDiagnosticsSummary(devSvcSnap).Take(6))
                tooltipLines.Add(line);
        }
        OverlaySubtitle.ToolTip = string.Join(Environment.NewLine, tooltipLines);

        var contextualHits = GuideCatalog.SearchContextual(
            query: string.Empty,
            runtimeFamilies: activeRuntimes,
            toolStatuses: toolStatuses,
            dynamicProviders: dynamicProviders,
            limit: Math.Max(50, GuideCatalog.All.Count));

        IEnumerable<GuideCatalog.ContextualGuideHit> ordered = _learningStore.Enabled
            ? contextualHits.OrderByDescending(h => _learningStore.GetHeuristicFrequencyBoost(h.Entry.Example, "guide"))
            : contextualHits;

        var items = new List<DrawerItem>();
        if (guideCtx.Kind == GuideContextKind.AssignedProject && guideCtx.Project is { } activeProj)
        {
            static string QuoteArg(string arg) =>
                arg.Contains(' ') || arg.Contains('\t') ? $"\"{arg.Replace("\"", "\\\"")}\"" : arg;
            foreach (string act in activeProj.DeclaredActions.Take(6))
            {
                string cmdText = $"wsctl run {QuoteArg(activeProj.ProjectId)} {QuoteArg(act)}";
                var projGuide = new GuideEntry(
                    Id: $"project.{activeProj.ProjectId}.{act}",
                    Provider: "wsctl",
                    Command: cmdText,
                    Summary: $"Declared WSCTL action for {activeProj.DisplayName}",
                    Example: cmdText,
                    Tags: ["project", activeProj.ProjectId, act],
                    Category: "Project",
                    Topic: activeProj.DisplayName);
                items.Add(new DrawerItem($"[project   ] {projGuide.Command,-34} {projGuide.Summary}", projGuide));
            }
        }

        foreach (GuideCatalog.ContextualGuideHit hit in ordered)
        {
            GuideEntry g = hit.Entry;
            string availTag = hit.ToolStatus == GuideCatalog.GuideToolStatus.Unavailable ? " [Unavailable]" : string.Empty;
            items.Add(new DrawerItem($"[{g.Provider,-10}] {g.Command,-34} {g.Summary}{availTag}", g));
        }
        PopulateDrawerItems(items);
    }

    private bool IsTerminalKeyboardFocusOwned(TerminalCanvasControl activeCanvas)
    {
        if (activeCanvas.IsKeyboardFocusWithin)
            _focusReleasedToChrome = false;
        return !_focusReleasedToChrome
            && activeCanvas.IsKeyboardFocusWithin
            && SearchBar.Visibility != Visibility.Visible;
    }

    // --- 6. Command Palette (Centered Floating Overlay — Working Features Only) ---
    private void ToggleCommandPalette()
    {
        if (CommandPaletteOverlay.Visibility == Visibility.Visible)
        {
            CloseCommandPalette();
            return;
        }

        LocalLearningStats learnStats = _learningStore.GetStats();
        IReadOnlyDictionary<string, string> sc = _effectiveSettings.Shortcuts;
        string Chord(string id) => ShortcutRegistry.GetChord(sc, id);
        _paletteAllItems =
        [
            // APPLICATION
            new("APPLICATION", "Open Settings", Chord("open.settings"), "preferences config options", () => ToggleSettingsOverlay()),
            new("APPLICATION", "Keyboard Shortcut Reference", Chord("open.shortcut_reference"), "keybindings hotkeys cheatsheet", ToggleShortcutReference),
            new("APPLICATION", "Open Tools Menu", Chord("open.tools"), "modules drawer menu", OpenToolsMenu),
            new("APPLICATION", "Shell Profile Picker", Chord("terminal.profile_picker"), "pwsh powershell cmd", OpenProfilePickerMenu),

            // TERMINAL
            new("TERMINAL", "New Default Shell Tab", Chord("terminal.new_tab"), "open tab shell", () => OpenNewTab(_effectiveSettings.Startup.ResolveShellProfile(), ResolveDefaultStartingDirectory())),
            new("TERMINAL", "New PowerShell 7 Tab", string.Empty, "pwsh shell tab", () => OpenNewTab(TerminalShellProfile.PowerShell)),
            new("TERMINAL", "New Windows PowerShell 5.1 Tab", string.Empty, "powershell.exe winps", () => OpenNewTab(TerminalShellProfile.WindowsPowerShell)),
            new("TERMINAL", "New CMD Tab", string.Empty, "command prompt cmd.exe", () => OpenNewTab(TerminalShellProfile.Cmd)),
            new("TERMINAL", "Find in Terminal", Chord("terminal.find"), "search scrollback", OpenSearchBar),
            new("TERMINAL", "Select All Terminal Output", Chord("terminal.select_all"), "copy all buffer", () => ActiveTerminalCanvas?.SelectAll()),
            new("TERMINAL", "Copy Selected Terminal Text", Chord("terminal.copy"), "clipboard selection", () => ActiveTerminalCanvas?.CopySelectionToClipboard()),
            new("TERMINAL", "Release Focus to WorkCtl Chrome", Chord("terminal.release_focus_to_workctl"), "escape hatch focus", ReleaseFocusToWorkCtlChrome),
            new("TERMINAL", "Zoom In Terminal Font", Chord("terminal.zoom_in"), "larger text font", () => ActiveTerminalCanvas?.AdjustFontSize(1.0)),
            new("TERMINAL", "Zoom Out Terminal Font", Chord("terminal.zoom_out"), "smaller text font", () => ActiveTerminalCanvas?.AdjustFontSize(-1.0)),
            new("TERMINAL", "Reset Terminal Font Size", Chord("terminal.zoom_reset"), "default font zoom", () => ActiveTerminalCanvas?.ResetFontSize()),
            new("TERMINAL", "Previous Command Block", Chord("terminal.prev_command"), "osc 133 previous command navigation", () => NavigateObservedCommand(previous: true, failuresOnly: false)),
            new("TERMINAL", "Next Command Block", Chord("terminal.next_command"), "osc 133 next command navigation", () => NavigateObservedCommand(previous: false, failuresOnly: false)),
            new("TERMINAL", "Previous Failed Command", Chord("terminal.prev_failure"), "osc 133 previous failure navigation", () => NavigateObservedCommand(previous: true, failuresOnly: true)),
            new("TERMINAL", "Next Failed Command", Chord("terminal.next_failure"), "osc 133 next failure navigation", () => NavigateObservedCommand(previous: false, failuresOnly: true)),

            // WORKSPACE
            new("WORKSPACE", "Split Pane Right", Chord("workspace.split_right"), "vertical split pane", () => SplitActivePane(SplitOrientation.Vertical)),
            new("WORKSPACE", "Split Pane Down", Chord("workspace.split_down"), "horizontal split pane", () => SplitActivePane(SplitOrientation.Horizontal)),
            new("WORKSPACE", "Toggle Maximize Pane", Chord("workspace.toggle_maximize"), "zoom pane restore", () => ToggleMaximizePane()),
            new("WORKSPACE", "Equalize Split Ratios", Chord("workspace.equalize_splits"), "balance panes", EqualizeActiveWorkspaceSplits),
            new("WORKSPACE", "Switch Layout: Terminal (Preserve Sessions)", string.Empty, "workspace layout preset terminal focus", () => SwitchActiveWorkspacePreset("Terminal")),
            new("WORKSPACE", "Switch Layout: Coding (Preserve Sessions)", string.Empty, "workspace layout preset coding editor files", () => SwitchActiveWorkspacePreset("Coding")),
            new("WORKSPACE", "Switch Layout: Full Stack (Preserve Sessions)", string.Empty, "workspace layout preset fullstack quad multi-pane", () => SwitchActiveWorkspacePreset("FullStack")),
            new("WORKSPACE", "New Workspace: Coding", string.Empty, "workspace layout coding", OpenCodingWorkspacePreset),
            new("WORKSPACE", "New Workspace: Full Stack", string.Empty, "workspace layout fullstack quad", OpenFullStackWorkspacePreset),
            new("WORKSPACE", "Preset: Dual Terminal", string.Empty, "workspace layout two terminals", () => OpenPresetWorkspace(WorkspacePresetKind.DualTerminal)),
            new("WORKSPACE", "Preset: Development (Files + Terminal)", string.Empty, "workspace layout dev", () => OpenPresetWorkspace(WorkspacePresetKind.Development)),
            new("WORKSPACE", "Preset: Project Workspace", string.Empty, "workspace layout projects files", () => OpenPresetWorkspace(WorkspacePresetKind.ProjectWorkspace)),
            new("WORKSPACE", "Duplicate Workspace Layout", string.Empty, "clone workspace", DuplicateActiveWorkspaceLayout),
            new("WORKSPACE", "Focus Verification for Project", string.Empty, "verify utavo test plan editor", () => { if (_workspaceEngine.ActiveWorkspaceId is { } id) OpenOrFocusVerificationForWorkspace(id); }),
            new("WORKSPACE", "Save Workspace Layout", string.Empty, "persist named layout", () => SaveWorkspaceLayoutsToSettings(silent: false)),
            new("WORKSPACE", "New Independent Window", Chord("window.new"), "window spawn", OpenNewIndependentWindow),

            // TOOLS & MODULES
            new("TOOLS", "Task Manager Drawer", Chord("open.tasks"), "machine processes cpu memory", ToggleTasksOverlay),
            new("TOOLS", "Files Explorer Drawer", Chord("open.files"), "filesystem browse directory", ToggleFilesOverlay),
            new("TOOLS", "Projects & Runtimes (WSCTL / ULVO / UTAVO)", Chord("open.projects"), "development repos", ToggleProjectsOverlay),
            new("TOOLS", "Development Services (Read-Only)", Chord("open.services"), "services ports endpoints dev server", OpenDevelopmentServicesSurface),
            new("TOOLS", "Packages Drawer (WinGet & Scoop)", Chord("open.packages"), "install upgrade packages", TogglePackagesOverlay),
            new("TOOLS", "Local AI Assistant", Chord("open.assistant"), "intelligence help explain", () => ToggleAssistantOverlay()),
            new("TOOLS", $"Local Learning Heuristic: {(learnStats.Enabled ? "ON — Disable" : "OFF — Enable")}", string.Empty, "intelligence frequency", ToggleLocalLearning),
            new("TOOLS", $"Inspect Local Learning ({learnStats.EventCount} events, {learnStats.UniqueStems} stems)", string.Empty, "intelligence stats", InspectLocalLearning),
            new("TOOLS", "Clear Local Learning Data", string.Empty, "intelligence reset", ClearLocalLearning),
            new("TOOLS", "Unified Command Guide", Chord("open.guide"), "reference help commands", ToggleGuideOverlay)
        ];

        PaletteFilterBox.Text = string.Empty;
        ApplyPaletteFilter();
        CommandPaletteOverlay.Visibility = Visibility.Visible;

        // Optional 120ms reduced-motion-aware fade on the card.
        if (SystemParameters.ClientAreaAnimation && !_effectiveSettings.Appearance.ReducedMotion)
        {
            CommandPaletteCard.Opacity = 0.0;
            var fade = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(120))
            {
                FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
            };
            fade.Completed += (_, _) => CommandPaletteCard.Opacity = 1.0;
            CommandPaletteCard.BeginAnimation(OpacityProperty, fade);
        }
        else
        {
            CommandPaletteCard.BeginAnimation(OpacityProperty, null);
            CommandPaletteCard.Opacity = 1.0;
        }

        PaletteFilterBox.Focus();
        Keyboard.Focus(PaletteFilterBox);
        _telemetryLogger.Emit("WorkCtlTerminal", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Info, "palette.opened", "ok");
    }

    private void CloseCommandPalette()
    {
        CommandPaletteOverlay.Visibility = Visibility.Collapsed;
        FocusActivePane();
    }

    private void OnClosePalette(object sender, RoutedEventArgs e) => CloseCommandPalette();

    private void OnPaletteBackdropMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, CommandPaletteOverlay))
            CloseCommandPalette();
    }

    private void OnPaletteFilterChanged(object sender, TextChangedEventArgs e) => ApplyPaletteFilter();

    private readonly FailureStatusHintTracker _failureHintTracker = new();

    private VerifiedDiagnosticRecord? _activeVerifiedDiagnostic;



    private void UpdateFailureMarkerUi(VerifiedDiagnosticRecord? diag)

    {

        _activeVerifiedDiagnostic = diag;

        if (diag is null)

        {

            FailureMarkerStrip.Visibility = Visibility.Collapsed;

            TxtFailureMarkerSummary.Text = string.Empty;

            return;

        }

        string loc = diag.HasExactLocation

            ? $"{Path.GetFileName(diag.FilePath)}:{diag.Line}"

            : (!string.IsNullOrWhiteSpace(diag.FilePath) ? Path.GetFileName(diag.FilePath)! : (diag.DiagnosticCode ?? "failure"));

        TxtFailureMarkerSummary.Text = $"{diag.Summary} · {loc}";

        BtnFailureMarkerOpen.Content = diag.HasExactLocation ? "Open failure" : "Open file";

        BtnFailureMarkerOpen.Visibility = !string.IsNullOrWhiteSpace(diag.FilePath) ? Visibility.Visible : Visibility.Collapsed;

        FailureMarkerStrip.Visibility = Visibility.Visible;

    }



    private void OnFailureMarkerOpenClick(object sender, RoutedEventArgs e)

    {

        VerifiedDiagnosticRecord? diag = _activeVerifiedDiagnostic;

        WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;

        if (diag is null || ws is null || string.IsNullOrWhiteSpace(diag.FilePath)) return;

        long gen = ws.ContextGeneration > 0 ? ws.ContextGeneration : 1;

        string activeProj = ws.ProjectId ?? diag.ProjectId ?? "unknown";

        var proposal = new VerifiedActionProposal(

            ActionKind: diag.HasExactLocation ? VerifiedActionKind.OpenFailureLocation : VerifiedActionKind.OpenFileLocation,

            DiagnosticId: diag.DiagnosticId,

            ExpectedProjectId: diag.ProjectId ?? activeProj,

            ExpectedRuntimeId: diag.EffectiveRuntimeId,

            ExpectedSessionId: diag.SessionId,

            ExpectedContextGeneration: diag.ContextGeneration is > 0 ? diag.ContextGeneration : gen,

            TargetFilePath: diag.FilePath,

            TargetLine: diag.HasExactLocation ? diag.Line : null);

        var auth = VerifiedActionAuthorizer.ValidateAndAuthorize(

            proposal, activeProj, diag.EffectiveRuntimeId, diag.SessionId, gen, ws.ProjectRootPath ?? diag.CanonicalProjectRoot);

        if (!auth.IsAllowed)

        {

            StatusText.Text = $"Open failure blocked: {auth.RejectionReason}";

            return;

        }

        OpenEditorPaneInWorkspace(
            ws.WorkspaceId,
            diag.FilePath,
            ws.ProjectRootPath ?? diag.CanonicalProjectRoot,
            diag.HasExactLocation ? diag.Line : null,
            diag.HasExactColumn ? diag.Column : null);

    }



    private void OnFailureMarkerExplainClick(object sender, RoutedEventArgs e)

    {

        if (_activeVerifiedDiagnostic is not null)

            OpenAssistantForVerifiedDiagnostic(_activeVerifiedDiagnostic);

    }



    private void OnFailureMarkerDetailsClick(object sender, RoutedEventArgs e)

    {

        VerifiedDiagnosticRecord? d = _activeVerifiedDiagnostic;

        if (d is null) return;

        StatusText.Text = $"Details: Project={d.ProjectId ?? "n/a"} | Runtime={d.EffectiveRuntimeId ?? "n/a"} | Suite={d.SuiteId ?? d.CommandOrSuiteId ?? "n/a"} | Test={d.NamedTestId ?? "n/a"} | Run={d.ConsolidatedRunId ?? "n/a"} | L4={d.L4RunId ?? "n/a"} | Evidence={d.EvidenceReference ?? "n/a"}";

    }



    private void OnFailureMarkerDismissClick(object sender, RoutedEventArgs e) => UpdateFailureMarkerUi(null);



    public async void OpenAssistantForVerifiedDiagnostic(VerifiedDiagnosticRecord diag)

    {

        if (_windowClosed || diag is null) return;

        UpdateFailureMarkerUi(diag);

        string excerptNote = string.Empty;

        if (diag.HasExactLocation && !string.IsNullOrWhiteSpace(diag.CanonicalProjectRoot))

        {

            BoundedSourceExcerptResult ex = await DeterministicDiagnosticParser.ReadBoundedSourceExcerptAsync(

                diag.FilePath, diag.Line, diag.CanonicalProjectRoot, evidenceId: diag.EvidenceReference);

            if (ex.Succeeded && !string.IsNullOrWhiteSpace(ex.Excerpt))

                excerptNote = $" [bounded excerpt lines {ex.ReturnedStartLine}-{ex.ReturnedEndLine}]";

        }

        AssistantOverlay.Visibility = Visibility.Visible;
        AssistantInput.Text = $"Explain verified diagnostic {diag.DiagnosticCode ?? diag.SourceKind.ToString()}: {diag.Summary}{excerptNote}";
    }

    private void ClearActiveFailureStatusHintIfNeeded(bool cleared)
    {
        if (!cleared || _windowClosed)
            return;

        if (Dispatcher.CheckAccess())
            StatusText.Text = string.Empty;
        else
            Dispatcher.BeginInvoke(() => { if (!_windowClosed) StatusText.Text = string.Empty; });
    }

    private void OnPreparedSnapshotUpdated(string sessionId)
    {
        if (_windowClosed || string.IsNullOrWhiteSpace(sessionId))
            return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_windowClosed)
                return;

            TerminalPaneRuntime? activeTerm = _activeTerminalRuntime;
            if (activeTerm is not null && string.Equals(activeTerm.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
            {
                UpdateContextualComponentBadge(activeTerm.SessionId);
            }
        });
    }

    private void OnSessionOutcomeRecorded(string sessionId, CommandOutcomeAssessment assessment)
    {
        if (_windowClosed || !_effectiveSettings.Intelligence.EnableOutcomeAssistance)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_windowClosed || !_effectiveSettings.Intelligence.EnableOutcomeAssistance)
                return;

            TerminalPaneRuntime? activeTerm = _activeTerminalRuntime;
            if (activeTerm is null)
                return;

            // Quiet on success (clears obsolete failure hint for this session);
            // non-intrusive dismissible status hint on meaningful failure (zero focus theft).
            if (_failureHintTracker.HandleOutcomeRecorded(
                    activeTerm.SessionId,
                    activeTerm.PaneId,
                    sessionId,
                    assessment,
                    out string? newMessage,
                    out bool clearStatus))
            {
                if (clearStatus)
                {
                    StatusText.Text = string.Empty;
                    UpdateFailureMarkerUi(null);
                }
                else if (newMessage is not null)
                {
                    StatusText.Text = newMessage;
                    WorkspaceTabState? ws = _workspaceEngine.ActiveWorkspace;
                    string? rootPath = ws?.ProjectRootPath ?? activeTerm.CurrentWorkingDirectory;
                    long ctxGen = ws?.ContextGeneration > 0 ? ws.ContextGeneration : 1;
                    var parsedDiags = DeterministicDiagnosticParser.ParseOutput(
                        assessment.Outcome.SymptomSummary,
                        assessment.Outcome.KnownCatalogCommandId ?? assessment.Outcome.ObservedCommandCategory,
                        projectId: ws?.ProjectId ?? assessment.Outcome.ProjectId,
                        canonicalProjectRoot: rootPath,
                        windowId: "main",
                        workspaceId: ws?.WorkspaceId ?? assessment.Outcome.WorkspaceId,
                        paneId: activeTerm.PaneId,
                        sessionId: sessionId,
                        contextGeneration: ctxGen,
                        consolidatedRunId: assessment.Outcome.VerificationRunId,
                        l4RunId: assessment.Outcome.VerificationL4RunId,
                        evidenceReference: assessment.Outcome.EvidenceRef);
                    if (parsedDiags.Count > 0)
                    {
                        UpdateFailureMarkerUi(parsedDiags[0]);
                    }
                    else if (!string.IsNullOrWhiteSpace(assessment.Outcome.FailureFilePath) && !string.IsNullOrWhiteSpace(rootPath))
                    {
                        string candidatePath = Path.IsPathRooted(assessment.Outcome.FailureFilePath)
                            ? Path.GetFullPath(assessment.Outcome.FailureFilePath)
                            : Path.GetFullPath(Path.Combine(rootPath, assessment.Outcome.FailureFilePath));
                        string? effectiveProjectId = ws?.ProjectId ?? assessment.Outcome.ProjectId;
                        if (File.Exists(candidatePath) && !VerifiedActionAuthorizer.IsSensitiveOrOutsideProject(candidatePath, rootPath))
                        {
                            var outcomeDiag = new VerifiedDiagnosticRecord(
                                DiagnosticId: $"outcome-{assessment.Outcome.OutcomeId}",
                                SourceKind: DiagnosticSourceKind.Unknown,
                                Provenance: DiagnosticProvenance.Observed,
                                WindowId: "main",
                                WorkspaceId: ws?.WorkspaceId ?? assessment.Outcome.WorkspaceId,
                                PaneId: activeTerm.PaneId,
                                SessionId: sessionId,
                                ContextGeneration: ctxGen,
                                ProjectId: effectiveProjectId,
                                CanonicalProjectRoot: rootPath,
                                EffectiveRuntimeId: null,
                                CommandOrSuiteId: assessment.Outcome.KnownCatalogCommandId ?? assessment.Outcome.ObservedCommandCategory,
                                ConsolidatedRunId: assessment.Outcome.VerificationRunId,
                                L4RunId: assessment.Outcome.VerificationL4RunId,
                                DiagnosticCode: assessment.Outcome.ErrorCategory.ToString(),
                                Severity: "error",
                                FilePath: candidatePath,
                                Line: assessment.Outcome.FailureLineNumber is > 0 ? assessment.Outcome.FailureLineNumber : null,
                                Column: null,
                                ExpectedValue: null,
                                ActualValue: null,
                                EvidenceReference: assessment.Outcome.EvidenceRef,
                                TimestampUtc: assessment.Outcome.CompletedAtUtc,
                                Summary: assessment.Outcome.SymptomSummary,
                                Ownership: new DiagnosticContextBinding(
                                    effectiveProjectId, rootPath, effectiveProjectId, effectiveProjectId,
                                    "main", ws?.WorkspaceId ?? assessment.Outcome.WorkspaceId, activeTerm.PaneId, sessionId, ctxGen));
                            UpdateFailureMarkerUi(outcomeDiag);
                        }
                    }
                }
            }
        });
    }

    private void ApplyPaletteFilter()
    {
        string filter = PaletteFilterBox.Text.Trim();
        PaletteFilterPlaceholder.Visibility = string.IsNullOrEmpty(PaletteFilterBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        _paletteFilteredItems = string.IsNullOrWhiteSpace(filter)
            ? _paletteAllItems.ToList()
            : _paletteAllItems.Where(i =>
                i.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                i.Category.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                i.Shortcut.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                i.SearchAliases.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        // R7.4 Phase B/C: Current-context failure assistance actions (never auto-executes, never steals focus).
        if (_effectiveSettings.Intelligence.EnableOutcomeAssistance &&
            _activeTerminalRuntime is { } activeOutcomeTerm &&
            !string.IsNullOrWhiteSpace(activeOutcomeTerm.SessionId))
        {
            CommandOutcomeAssessment? latestFailure = _services.SessionIntelligence.GetLatestCurrentContextOutcome(activeOutcomeTerm.SessionId);
            if (latestFailure is not null &&
                latestFailure.Outcome.ObservedSuccess == false &&
                !_failureHintTracker.IsDismissed(latestFailure.Outcome.OutcomeId))
            {
                var failureItems = new List<CommandPaletteItem>();
                // R8.3 NI.1: Verified native C# command corrections (strictly Insert/Copy/ExplainOnly; never auto-executes; revalidates context freshness).
                if (latestFailure.Corrections is { Count: > 0 })
                {
                    foreach (CommandCorrectionCandidate corr in latestFailure.Corrections.Take(3))
                    {
                        if (corr.AutoExecute)
                            continue;

                        if (string.Equals(corr.ActionKind, "ExplainOnly", StringComparison.OrdinalIgnoreCase))
                        {
                            string explanationText = $"{corr.Title}: {corr.GroundingReason}";
                            failureItems.Add(new CommandPaletteItem(
                                Category: "FIX LAST COMMAND",
                                Label: $"{corr.Title} — {corr.GroundingReason}",
                                Shortcut: "GUIDANCE",
                                SearchAliases: $"fix last command explain guidance help {corr.RuleFamily} {corr.Title}",
                                Execute: () =>
                                {
                                    StatusText.Text = explanationText;
                                }));
                            continue;
                        }

                        if (corr.Risk == CommandRiskLevel.Destructive)
                            continue;

                        if (string.Equals(corr.ActionKind, "InsertCommand", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(corr.SuggestedCommand))
                        {
                            string suggestedCmd = corr.SuggestedCommand;
                            CommandCorrectionCandidate capturedCorr = corr;
                            failureItems.Add(new CommandPaletteItem(
                                Category: "FIX LAST COMMAND",
                                Label: $"{corr.Title} — {suggestedCmd}",
                                Shortcut: "INSERT",
                                SearchAliases: $"fix last command correct correction typo insert {corr.RuleFamily} {suggestedCmd}",
                                Execute: () =>
                                {
                                    TerminalPaneRuntime? curTerm = _activeTerminalRuntime;
                                    if (curTerm is null || !_services.SessionIntelligence.TryGetSnapshot(curTerm.SessionId, out SessionIntelligenceContextSnapshot? curSnap) || curSnap is null)
                                    {
                                        StatusText.Text = "Correction blocked: active terminal context unavailable.";
                                        return;
                                    }
                                    string? liveSubmissionId = _services.SessionIntelligence.GetLatestOutcome(curTerm.SessionId, currentContextOnly: true)?.SubmissionId;
                                    CommandCorrectionContextValidation check = CommandCorrectionEngine.ValidateCorrectionContext(
                                        capturedCorr,
                                        curSnap.SessionId,
                                        curSnap.WorkspaceId,
                                        curSnap.ContextGeneration,
                                        curSnap.TerminalCwd,
                                        currentProjectId: curSnap.OwningProjectId,
                                        currentRuntimeBindingId: CommandCorrectionEngine.FormatRuntimeBindingId(curSnap.RuntimeBinding),
                                        currentShellKind: curSnap.ShellKind,
                                        currentProviderCapabilityId: curSnap.RuntimeBinding?.IsUlvoBound == true ? "ulvo" : null,
                                        expectedSubmissionId: liveSubmissionId);
                                    if (!check.IsValid)
                                    {
                                        StatusText.Text = check.Reason;
                                        return;
                                    }
                                    TrySafeInsertIntoActiveShell(suggestedCmd, contextKind: "VerifiedCommandCorrection");
                                }));
                            failureItems.Add(new CommandPaletteItem(
                                Category: "FIX LAST COMMAND",
                                Label: $"Copy fix: {suggestedCmd}",
                                Shortcut: "COPY",
                                SearchAliases: $"fix last command copy correction clipboard {corr.RuleFamily} {suggestedCmd}",
                                Execute: () =>
                                {
                                    try
                                    {
                                        Clipboard.SetText(suggestedCmd);
                                        bool contextStillValid =
                                            _activeTerminalRuntime is { } curTerm &&
                                            _services.SessionIntelligence.TryGetSnapshot(curTerm.SessionId, out SessionIntelligenceContextSnapshot? curSnap) &&
                                            curSnap is not null &&
                                            CommandCorrectionEngine.ValidateCorrectionContext(
                                                capturedCorr,
                                                curSnap.SessionId,
                                                curSnap.WorkspaceId,
                                                curSnap.ContextGeneration,
                                                curSnap.TerminalCwd,
                                                currentProjectId: curSnap.OwningProjectId,
                                                currentRuntimeBindingId: CommandCorrectionEngine.FormatRuntimeBindingId(curSnap.RuntimeBinding),
                                                currentShellKind: curSnap.ShellKind,
                                                currentProviderCapabilityId: curSnap.RuntimeBinding?.IsUlvoBound == true ? "ulvo" : null,
                                                expectedSubmissionId: _services.SessionIntelligence.GetLatestOutcome(curTerm.SessionId, currentContextOnly: true)?.SubmissionId).IsValid;
                                        StatusText.Text = contextStillValid
                                            ? $"Copied verified correction to clipboard: {suggestedCmd}"
                                            : $"Copied correction to clipboard (terminal context changed since failure): {suggestedCmd}";
                                    }
                                    catch { }
                                }));
                        }
                    }
                }
                foreach (RecoveryRecommendation rec in latestFailure.Recommendations.Take(4))
                {
                    if (rec.Risk == CommandRiskLevel.Destructive)
                        continue;

                    if (string.Equals(rec.ActionKind, "InsertCommand", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rec.InsertCommand))
                    {
                        string insertCmd = rec.InsertCommand;
                        failureItems.Add(new CommandPaletteItem(
                            Category: "FAILURE ASSISTANCE",
                            Label: $"{rec.Title} — {insertCmd}",
                            Shortcut: "INSERT",
                            SearchAliases: $"failure error fix recovery insert {latestFailure.Outcome.ErrorCategory} {insertCmd}",
                            Execute: () => TrySafeInsertIntoActiveShell(insertCmd, contextKind: "OutcomeRecovery")));
                    }
                    else if (string.Equals(rec.ActionKind, "OpenFileLocation", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rec.TargetFilePath))
                    {
                        string targetFile = rec.TargetFilePath;
                        int? targetLine = rec.TargetLineNumber;
                        failureItems.Add(new CommandPaletteItem(
                            Category: "FAILURE ASSISTANCE",
                            Label: targetLine.HasValue ? $"{rec.Title} ({Path.GetFileName(targetFile)}:{targetLine.Value})" : $"{rec.Title} ({Path.GetFileName(targetFile)})",
                            Shortcut: "EDITOR",
                            SearchAliases: $"failure error open editor file {targetFile}",
                            Execute: () =>
                            {
                                if (_workspaceEngine.ActiveWorkspace is { } ws)
                                    OpenEditorPaneInWorkspace(ws.WorkspaceId, targetFile, targetLineNumber: targetLine);
                            }));
                    }
                    else if (string.Equals(rec.ActionKind, "InspectVerificationEvidence", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rec.TargetFilePath))
                    {
                        string evidenceFile = rec.TargetFilePath;
                        string? projId = latestFailure.Outcome.ProjectId;
                        failureItems.Add(new CommandPaletteItem(
                            Category: "FAILURE ASSISTANCE",
                            Label: $"{rec.Title} ({Path.GetFileName(evidenceFile)})",
                            Shortcut: "PREVIEW",
                            SearchAliases: $"failure error evidence preview utavo {evidenceFile}",
                            Execute: () =>
                            {
                                if (_workspaceEngine.ActiveWorkspace is { } ws)
                                    OpenPreviewPaneInWorkspace(ws.WorkspaceId, evidenceFile, projectId: projId, projectRoot: activeOutcomeTerm.CurrentWorkingDirectory);
                            }));
                    }
                }

                string capturedOutcomeId = latestFailure.Outcome.OutcomeId;
                failureItems.Add(new CommandPaletteItem(
                    Category: "FAILURE ASSISTANCE",
                    Label: $"Ask Assistant: Why did the last command fail? ({latestFailure.Outcome.ErrorCategory})",
                    Shortcut: "ASSIST",
                    SearchAliases: $"failure error assistant explain why {latestFailure.Outcome.ErrorCategory}",
                    Execute: () => ToggleAssistantOverlay("Why did this fail?", latestFailure.Outcome.FailureFilePath)));

                failureItems.Add(new CommandPaletteItem(
                    Category: "FAILURE ASSISTANCE",
                    Label: "Dismiss last command failure hint",
                    Shortcut: "DISMISS",
                    SearchAliases: "failure error dismiss clear hide",
                    Execute: () =>
                    {
                        _failureHintTracker.DismissOutcome(capturedOutcomeId);
                        StatusText.Text = string.Empty;
                    }));

                IEnumerable<CommandPaletteItem> matchedFailureItems = string.IsNullOrWhiteSpace(filter)
                    ? failureItems
                    : failureItems.Where(i =>
                        i.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        i.Category.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        i.Shortcut.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        i.SearchAliases.Contains(filter, StringComparison.OrdinalIgnoreCase));

                _paletteFilteredItems.InsertRange(0, matchedFailureItems);
            }
        }

        // Shared Intelligence Command Knowledge suggestions (read-only copy; never auto-executes).
        if (!string.IsNullOrWhiteSpace(filter) && _effectiveSettings.Intelligence.EnableCommandKnowledge)
        {
            IReadOnlyDictionary<string, CommandToolSpec> paletteOverrides =
                _activeTerminalRuntime is not null &&
                _services.SessionIntelligence.TryGetPreparedSnapshot(_activeTerminalRuntime.SessionId, out PreparedCompletionSnapshot? palettePreparedSnap) &&
                palettePreparedSnap?.ProviderCapabilities is not null
                    ? palettePreparedSnap.ProviderCapabilities
                    : _services.ProviderDiscovery.GetSharedDynamicProviderOverlay();
            var intelResult = _services.SharedIntelligence.SearchCommandPalette(
                query: filter,
                terminalCwd: _activeTerminalRuntime?.CurrentWorkingDirectory,
                activeProjectId: _workspaceEngine.ActiveWorkspace?.ProjectId,
                knownProjects: null,
                runtimeOverrides: paletteOverrides,
                maxItems: 5);

            foreach (var cand in intelResult.Candidates)
            {
                if (cand.IsDestructive) continue;
                string cmdText = cand.InsertText;
                _paletteFilteredItems.Add(new CommandPaletteItem(
                    Category: "INTELLIGENCE",
                    Label: $"{cand.Label} — {cand.Description ?? cand.Reason}",
                    Shortcut: "COPY",
                    SearchAliases: $"{cand.ToolId} {cand.InsertText}",
                    Execute: () =>
                    {
                        SafeCopyToClipboard(cmdText);
                        if (_effectiveSettings.Intelligence.EnableSuggestionFeedbackCapture)
                            _learningStore.RecordStructuralFeedback(cmdText, "Accepted", "CommandPalette", _activeTerminalRuntime?.CurrentWorkingDirectory);
                    }));
            }
        }

        var view = new System.Windows.Data.ListCollectionView(_paletteFilteredItems);
        view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(CommandPaletteItem.Category)));
        PaletteList.ItemsSource = view;

        bool hasResults = _paletteFilteredItems.Count > 0;
        TxtPaletteEmptyState.Visibility = hasResults ? Visibility.Collapsed : Visibility.Visible;
        if (hasResults)
            PaletteList.SelectedIndex = 0;
    }

    private void OnPaletteFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && PaletteList.Items.Count > 0)
        {
            PaletteList.SelectedIndex = Math.Min(PaletteList.Items.Count - 1, Math.Max(0, PaletteList.SelectedIndex + 1));
            PaletteList.ScrollIntoView(PaletteList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && PaletteList.Items.Count > 0)
        {
            PaletteList.SelectedIndex = Math.Max(0, PaletteList.SelectedIndex - 1);
            PaletteList.ScrollIntoView(PaletteList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            ExecuteSelectedPaletteItem();
            e.Handled = true;
        }
    }

    private bool _paletteExecuting;

    private void OnPaletteListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ExecuteSelectedPaletteItem();
            e.Handled = true;
        }
    }

    private void OnPaletteItemDoubleClick(object sender, MouseButtonEventArgs e) => ExecuteSelectedPaletteItem();

    private void ExecuteSelectedPaletteItem()
    {
        if (_paletteExecuting)
            return;
        if (PaletteList.SelectedItem is not CommandPaletteItem item)
            return;

        _paletteExecuting = true;
        try
        {
            CloseCommandPalette();
            item.Execute();
        }
        finally
        {
            _paletteExecuting = false;
        }
    }

    private void ToggleLocalLearning()
    {
        _learningStore.Enabled = !_learningStore.Enabled;
        if (_learningStore.Enabled)
            _learningStore.LoadFromDisk();
        LocalLearningStats stats = _learningStore.GetStats();
        StatusText.Text = stats.Enabled
            ? $"Opt-in local frequency heuristic ENABLED ({stats.EventCount} stored stems; never imports external PS history)."
            : "Opt-in local frequency heuristic DISABLED (pure deterministic ranking).";
    }

    private void InspectLocalLearning()
    {
        LocalLearningStats stats = _learningStore.GetStats();
        IReadOnlyList<LocalUsageEvent> events = _learningStore.InspectEvents();
        string stems = events.Count == 0
            ? "none"
            : string.Join(", ", events.Select(e => e.CommandStem).Distinct(StringComparer.OrdinalIgnoreCase).Take(12));
        StatusText.Text = $"Local Learning [{(stats.Enabled ? "ON" : "OFF")}]: {stats.EventCount} events · Stems: {stems}";
    }

    private void ClearLocalLearning()
    {
        _learningStore.Clear();
        StatusText.Text = "Cleared all local learning usage events.";
    }

    // --- Selection Detail Panel ---
    private void SafeCopyToClipboard(string text)
    {
        _ = SafeCopyToClipboardAsync(text);
    }

    private async Task SafeCopyToClipboardAsync(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        long gen = Interlocked.Increment(ref _safeCopyGeneration);
        CancellationTokenSource? prev = Interlocked.Exchange(ref _safeCopyCts, new CancellationTokenSource());
        try { prev?.Cancel(); } catch { }
        try { prev?.Dispose(); } catch { }
        CancellationToken ct = _safeCopyCts?.Token ?? CancellationToken.None;

        const int maxAttempts = 5;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _safeCopyGeneration) != gen || _windowClosed)
                return;

            try
            {
                Clipboard.SetDataObject(text, copy: true);
                StatusText.Text = $"Copied: {text}";
                return;
            }
            catch (System.Runtime.InteropServices.COMException) when (attempt < maxAttempts - 1)
            {
                try { await Task.Delay(20 * (attempt + 1), ct); }
                catch (OperationCanceledException) { return; }
            }
            catch
            {
                break;
            }
        }

        if (Volatile.Read(ref _safeCopyGeneration) == gen && !_windowClosed)
            StatusText.Text = "Clipboard is busy in another app; retry copy shortly.";
    }

    private void OnOverlaySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DrawerItem? item = GetSelectedDrawerItem();
        OverlayActionButtons.Children.Clear();
        _forceKillArmed = false;

        if (item is null)
        {
            OverlayDetailPanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (_activeModule == "tasks" && item.Payload is ProcessEntrySnapshot proc)
        {
            ProcessImpactAssessment impact = _terminationService.AnalyzeImpact(proc.Pid, proc.CreationTimeUtcTicks, proc.Name, proc.ExecutablePath);
            var lines = new List<string>
            {
                $"PID {proc.Pid} · {proc.Name} · {(impact.CanTerminate ? "ELIGIBLE" : "BLOCKED: " + impact.BlockReason)}"
            };
            lines.AddRange(impact.VerifiedRelationships.Take(4));
            lines.AddRange(impact.PossibleConsequences.Take(2));
            OverlayDetailText.Text = string.Join(Environment.NewLine, lines);
            OverlayDetailPanel.Visibility = Visibility.Visible;

            OverlayActionButtons.Children.Add(MakeDrawerButton("Cancel", (_, _) => OverlayDetailPanel.Visibility = Visibility.Collapsed));
            if (impact.CanTerminate)
            {
                if (impact.SupportsGracefulClose)
                {
                    OverlayActionButtons.Children.Add(MakeDrawerButton("Graceful Close", async (_, _) =>
                    {
                        try
                        {
                            ProcessTerminationResult res = await _terminationService.TryGracefulCloseAsync(impact.ExpectedIdentity, CancellationToken.None);
                            StatusText.Text = res.Message;
                            OverlayDetailPanel.Visibility = Visibility.Collapsed;
                            RefreshTasksList();
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Graceful close failed: {ex.Message}";
                        }
                    }, 0xE6E6E6, 0x0A0A0A));
                }

                Button? forceBtn = null;
                forceBtn = MakeDrawerButton("Force Kill (Arm)", (_, _) =>
                {
                    if (!_forceKillArmed)
                    {
                        _forceKillArmed = true;
                        if (forceBtn is not null) forceBtn.Content = $"CONFIRM KILL PID {impact.ExpectedIdentity.Pid}";
                        StatusText.Text = $"Click again to confirm force termination of {impact.ExpectedIdentity.Name} (PID {impact.ExpectedIdentity.Pid}).";
                        return;
                    }
                    ProcessTerminationResult res = _terminationService.ForceTerminate(impact.ExpectedIdentity, secondConfirmationExplicit: true);
                    StatusText.Text = res.Message;
                    _forceKillArmed = false;
                    OverlayDetailPanel.Visibility = Visibility.Collapsed;
                    RefreshTasksList();
                }, 0x6E1E24, 0xFFE0E0);
                OverlayActionButtons.Children.Add(forceBtn);
            }
            return;
        }

        if (_activeModule == "packages" && item.Payload is PackageEntry pkg)
        {
            string targetForPreview = pkg.Manager == PackageManagerKind.Scoop ? pkg.Name : pkg.Id;
            try
            {
                PackageActionPreview preview = PackageProvider.BuildActionPreview(pkg.Manager, "upgrade", targetForPreview);
                OverlayDetailText.Text = $"{pkg.Name} ({pkg.Manager}) · Version: {pkg.Version}\nID: {pkg.Id} · Source: {pkg.Source}\nUpgrade preview: {preview.ExactCommand}";
                OverlayDetailPanel.Visibility = Visibility.Visible;
                OverlayActionButtons.Children.Add(MakeDrawerButton("Copy Upgrade Cmd", (_, _) => SafeCopyToClipboard(preview.ExactCommand)));
                OverlayActionButtons.Children.Add(MakeDrawerButton("Insert Upgrade Cmd (No Run)", (_, _) =>
                {
                    if (TrySafeInsertIntoActiveShell(preview.ExactCommand, contextKind: "packages"))
                        CloseOverlay();
                }, 0xE6E6E6, 0x0A0A0A));
            }
            catch (ArgumentException ex)
            {
                OverlayDetailText.Text = $"{pkg.Name} ({pkg.Manager}) · Version: {pkg.Version}\nID: {pkg.Id} · Source: {pkg.Source}\nPreview blocked: {ex.Message}";
                OverlayDetailPanel.Visibility = Visibility.Visible;
            }
            return;
        }

        if (_activeModule == "guide" && item.Payload is GuideEntry guide)
        {
            TerminalPaneRuntime? destRuntime = _activeTerminalRuntime;
            bool hasLiveShellDestination = ActiveTerminalCanvas is not null && destRuntime is not null;
            int? expectedTabId = null;
            int? expectedPid = destRuntime?.Session.ProcessId;
            TerminalShellProfile? expectedProfile = destRuntime?.Profile;
            string? expectedCwd = destRuntime?.Buffer.CurrentWorkingDirectory;

            ShellActionDecision? precheck = hasLiveShellDestination
                ? EvaluateActiveShellAction(
                    ShellActionKind.InsertNoEnter,
                    guide.Example,
                    expectedTabId,
                    expectedPid,
                    expectedProfile,
                    expectedCwd)
                : null;
            bool insertAllowed = precheck is not null && precheck.Allowed;

            string destLabel = hasLiveShellDestination
                ? $"Destination: Pane {destRuntime!.PaneId} · {expectedProfile} · {expectedCwd ?? "(unknown cwd)"}"
                : "Destination: none (no active terminal pane)";
            string safetyNote = insertAllowed
                ? "Safe to insert (no Enter; revalidated on click)."
                : $"Insert disabled ({precheck?.Reason ?? "No live shell destination."}) — use Copy Command instead.";

            IReadOnlyDictionary<string, GuideCatalog.GuideToolStatus> toolStatuses = BuildGuideToolStatuses();
            GuideCatalog.GuideToolStatus providerStatus = toolStatuses.TryGetValue(guide.Provider, out GuideCatalog.GuideToolStatus st)
                ? st
                : GuideCatalog.GuideToolStatus.Unknown;
            string availLabel = providerStatus switch
            {
                GuideCatalog.GuideToolStatus.InstalledVerified => "Available in session",
                GuideCatalog.GuideToolStatus.Unavailable => "Unavailable in current session (documentation still shown)",
                _ => "Availability not verified"
            };

            OverlayDetailText.Text = $"{guide.Command}\n{guide.Summary}\nExample: {guide.Example}\nProvider: {guide.Provider} ({availLabel}) | Category: {guide.Category}\n{destLabel}\n{safetyNote}";
            OverlayDetailPanel.Visibility = Visibility.Visible;
            OverlayActionButtons.Children.Add(MakeDrawerButton("Copy Command", (_, _) => SafeCopyToClipboard(guide.Example)));
            Button insertBtn = MakeDrawerButton("Insert into Shell (No Run)", (_, _) =>
            {
                if (TrySafeInsertIntoActiveShell(
                    guide.Example,
                    contextKind: "guide",
                    expectedTabId: expectedTabId,
                    expectedSessionPid: expectedPid,
                    expectedProfile: expectedProfile,
                    expectedWorkingDirectory: expectedCwd))
                {
                    CloseOverlay();
                }
            }, 0xE6E6E6, 0x0A0A0A);
            insertBtn.IsEnabled = hasLiveShellDestination && insertAllowed;
            OverlayActionButtons.Children.Add(insertBtn);
            return;
        }

        OverlayDetailPanel.Visibility = Visibility.Collapsed;
    }

    private bool NavigateObservedCommand(bool previous, bool failuresOnly)
    {
        if (ActiveTerminalCanvas is null)
            return false;

        CommandNavigationResult res = ActiveTerminalCanvas.TryNavigateCommandBlock(previous, failuresOnly);
        if (res.SuppressedInAlternateScreen)
            return false;

        if (!string.IsNullOrWhiteSpace(res.StatusMessage))
            StatusText.Text = res.StatusMessage;

        return true;
    }

    private void UpdateWindowTitle()
    {
        WorkspaceTabState? activeWs = _workspaceEngine.ActiveWorkspace;
        GuideContextResolution ctx = ResolveActiveGuideContext();
        string? projectName = ctx.Kind == GuideContextKind.AssignedProject ? ctx.Project?.DisplayName : null;
        string? customWsName = activeWs is not null && !string.IsNullOrWhiteSpace(activeWs.CustomName)
            ? activeWs.CustomName
            : null;
        Title = WorkstationIdentityFormatter.FormatWindowTitle(
            assignedProjectDisplayName: projectName,
            workspaceDisplayName: customWsName,
            isCustomOrAssignedWorkspace: customWsName is not null);
    }

    private const int WmMouseHWheel = 0x020E;

    private void AttachHorizontalWheelHook()
    {
        try
        {
            if (PresentationSource.FromVisual(this) is HwndSource source)
                source.AddHook(HandleHorizontalWheelWndProc);
        }
        catch
        {
            // Non-fatal fallback if HwndSource is unavailable.
        }
    }

    private IntPtr HandleHorizontalWheelWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseHWheel)
        {
            int tilt = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (tilt != 0 && TryScrollNonTerminalHorizontalViewer(tilt))
                handled = true;
        }
        return IntPtr.Zero;
    }

    private void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            return;

        // Shift+MouseWheel scrolls horizontal ScrollViewers on non-terminal overlays/chrome only;
        // never intercept wheel events over TerminalCanvasControl.
        if (TryScrollNonTerminalHorizontalViewer(-e.Delta))
            e.Handled = true;
    }

    private bool TryScrollNonTerminalHorizontalViewer(int delta)
    {
        if (Mouse.DirectlyOver is not DependencyObject hovered)
            return false;

        DependencyObject? match = HorizontalScrollHitTestPolicy.ResolveScrollTarget(
            startNode: hovered,
            classifyNode: static node => node switch
            {
                Visual => HitTestNodeKind.Visual,
                System.Windows.Media.Media3D.Visual3D => HitTestNodeKind.Visual3D,
                ContentElement => HitTestNodeKind.ContentElement,
                _ => HitTestNodeKind.Other
            },
            isExcludedTerminalCanvas: static node => node is TerminalCanvasControl,
            isScrollableHorizontalViewer: static node => node is ScrollViewer sv && sv.ScrollableWidth > 0,
            getVisualParent: static node => VisualTreeHelper.GetParent(node),
            getLogicalOrContentParent: static node => node is ContentElement ce
                ? ContentOperations.GetParent(ce) ?? LogicalTreeHelper.GetParent(ce)
                : LogicalTreeHelper.GetParent(node));

        if (match is ScrollViewer targetSv)
        {
            double step = (delta / 120.0) * 48.0;
            double next = Math.Clamp(targetSv.HorizontalOffset + step, 0.0, targetSv.ScrollableWidth);
            targetSv.ScrollToHorizontalOffset(next);
            return true;
        }
        return false;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private void EnableNativeDarkTitleBar()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = 1;
            // Windows 11 / Windows 10 20H1+ (attribute 20), with fallback to 19 for older Win10 builds
            if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                _ = DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
        }
        catch
        {
            // Graceful fallback on unsupported OS versions; never crash startup.
        }
    }
}
