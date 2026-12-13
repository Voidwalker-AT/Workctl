using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;

namespace WorkCtlTerminal;

public partial class MainWindow : Window
{
    private sealed class TerminalTabSession
    {
        public required int Id { get; init; }
        public required TerminalShellProfile Profile { get; init; }
        public required VtTerminalBuffer Buffer { get; init; }
        public required ConPtyTerminalSession Session { get; init; }
        public volatile bool Dirty;
        public string Label => $"{Profile switch { TerminalShellProfile.PowerShell => "PS7", TerminalShellProfile.WindowsPowerShell => "WinPS", _ => "CMD" }} #{Id}";
    }

    private sealed record DrawerItem(string Display, object Payload);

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
    private readonly DispatcherTimer _renderTimer;
    private readonly string? _initialCwd;

    private readonly List<TerminalTabSession> _tabs = [];
    private TerminalTabSession? _activeTab;
    private int _nextTabId = 1;

    private string? _activeModule;
    private List<DrawerItem> _allDrawerItems = [];
    private List<DrawerItem> _filteredDrawerItems = [];
    private string _currentFileBrowserDir;
    private string _taskSortMode = "mem";
    private bool _forceKillArmed;
    private int _searchSkipMatches;
    private AssistantResponse? _lastAssistantResponse;
    private string? _assistantContextFile;
    private CancellationTokenSource? _assistantCts;

    public MainWindow(TerminalShellProfile initialProfile, string? initialCwd = null)
    {
        InitializeComponent();

        _config = WorkctlPathsConfig.FromEnvironment();
        _runner = new ProcessRunner();
        _telemetryProvider = new WindowsTelemetryProvider(_config);
        _terminationService = new ProcessTerminationService(_telemetryProvider);
        _wsctlProvider = new WsctlProvider(_runner, _config);
        _ulvoProvider = new UlvoProvider(_runner, _config);
        _utavoProvider = new UtavoProvider(_runner);
        _packageProvider = new PackageProvider(_runner, _config);
        _fileSystemService = new FileSystemService(_config);
        _assistantService = new WorkCtlAssistantService(new LocalOpenAiCompatibleLlmClient());
        _initialCwd = initialCwd;
        _currentFileBrowserDir = !string.IsNullOrWhiteSpace(initialCwd) && Directory.Exists(initialCwd)
            ? initialCwd
            : (Directory.Exists(_config.WorkspaceRoot) ? _config.WorkspaceRoot : Environment.CurrentDirectory);

        TerminalCanvas.StatusNotification += msg => Dispatcher.Invoke(() => StatusText.Text = msg);

        _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _renderTimer.Tick += (_, _) =>
        {
            TerminalTabSession? tab = _activeTab;
            if (tab is not null && tab.Dirty)
            {
                tab.Dirty = false;
                TerminalCanvas.RefreshDisplay();
                Title = $"{tab.Buffer.WindowTitle} — {tab.Label}";
                UpdateProfileFooter(tab);
            }
        };

        Loaded += (_, _) =>
        {
            OpenNewTab(initialProfile, _initialCwd);
            _renderTimer.Start();
            TerminalCanvas.Focus();
        };

        Closed += (_, _) =>
        {
            _renderTimer.Stop();
            try { _assistantCts?.Cancel(); } catch { }
            foreach (TerminalTabSession tab in _tabs.ToArray())
            {
                tab.Session.Dispose();
            }
            _tabs.Clear();
            _activeTab = null;
        };

        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    private void OpenNewTab(TerminalShellProfile profile, string? cwd = null)
    {
        var buffer = new VtTerminalBuffer(120, 32);
        int tabId = _nextTabId++;
        TerminalTabSession? tabRef = null;

        var session = ConPtyTerminalSession.Start(
            profile,
            _config,
            cwd ?? _activeTab?.Buffer.CurrentWorkingDirectory ?? _initialCwd,
            120,
            32,
            onOutput: chunk =>
            {
                buffer.Feed(chunk);
                if (tabRef is not null) tabRef.Dirty = true;
            },
            enableShellIntegration: profile != TerminalShellProfile.Cmd);

        tabRef = new TerminalTabSession
        {
            Id = tabId,
            Profile = profile,
            Buffer = buffer,
            Session = session,
            Dirty = true
        };

        session.Exited += code =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                StatusText.Text = $"{tabRef.Label} exited (code {code}).";
                CloseTab(tabRef);
            });
        };

        _tabs.Add(tabRef);
        ActivateTab(tabRef);
    }

    private void ActivateTab(TerminalTabSession tab)
    {
        _activeTab = tab;
        tab.Dirty = true;
        TerminalCanvas.Attach(tab.Buffer, tab.Session);
        RebuildTabStrip();
        UpdateProfileFooter(tab);
        StatusText.Text = $"Active tab: {tab.Label} ({Path.GetFileName(tab.Session.ShellExecutable)}) · PID {tab.Session.ProcessId}";
        TerminalCanvas.Focus();
    }

    private void CloseTab(TerminalTabSession tab)
    {
        if (!_tabs.Remove(tab)) return;
        tab.Session.Dispose();

        if (_tabs.Count == 0)
        {
            _activeTab = null;
            Close();
            return;
        }

        if (_activeTab == tab)
        {
            ActivateTab(_tabs[^1]);
        }
        else
        {
            RebuildTabStrip();
        }
    }

    private void RebuildTabStrip()
    {
        TabStripPanel.Children.Clear();
        foreach (TerminalTabSession tab in _tabs)
        {
            bool isActive = tab == _activeTab;
            var border = new Border
            {
                Background = new SolidColorBrush(isActive ? Color.FromRgb(0x1E, 0x1E, 0x1E) : Color.FromRgb(0x11, 0x11, 0x11)),
                BorderBrush = new SolidColorBrush(isActive ? Color.FromRgb(0xE6, 0xE6, 0xE6) : Color.FromRgb(0x2A, 0x2A, 0x2A)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(0, 4, 4, 4),
                Padding = new Thickness(6, 1, 4, 1)
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var selectBtn = new Button
            {
                Content = tab.Label,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(isActive ? Color.FromRgb(0xFF, 0xFF, 0xFF) : Color.FromRgb(0x88, 0x88, 0x88)),
                FontSize = 11,
                Padding = new Thickness(2, 1, 6, 1),
                Cursor = Cursors.Hand
            };
            TerminalTabSession captured = tab;
            selectBtn.Click += (_, _) => ActivateTab(captured);

            var closeBtn = new Button
            {
                Content = "×",
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)),
                FontSize = 12,
                Padding = new Thickness(3, 0, 3, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"Close {tab.Label}"
            };
            closeBtn.Click += (_, _) => CloseTab(captured);

            row.Children.Add(selectBtn);
            row.Children.Add(closeBtn);
            border.Child = row;
            TabStripPanel.Children.Add(border);
        }
    }

    private void UpdateProfileFooter(TerminalTabSession tab)
    {
        string cwdPart = !string.IsNullOrWhiteSpace(tab.Buffer.CurrentWorkingDirectory)
            ? $" · {tab.Buffer.CurrentWorkingDirectory}"
            : string.Empty;
        string stateTag = tab.Buffer.PromptState switch
        {
            ShellPromptState.PromptReady or ShellPromptState.CommandEditing => "Ready",
            ShellPromptState.CommandRunning => "Running",
            ShellPromptState.AlternateScreen => "AltScreen",
            _ => "Unverified"
        };
        TxtProfileInfo.Text = $"{tab.Label} [{stateTag}] · PID {tab.Session.ProcessId}{cwdPart} | Ctrl+Shift+A AI | Ctrl+Shift+F Find | Ctrl+Shift+K Palette";
    }

    private bool HasActiveShellChild(TerminalTabSession tab)
    {
        ProcessDetailedInspection? procInfo = _telemetryProvider.InspectProcess(tab.Session.ProcessId);
        return procInfo is not null && procInfo.VerifiedChildren.Count > 0;
    }

    private CommandInsertionDecision EvaluateActiveShellInsertion(string? command)
    {
        if (_activeTab is null)
            return new CommandInsertionDecision(false, null, "No active shell tab.", "COPY");

        return ConPtyTerminalSession.EvaluateCommandInsertion(
            command,
            _activeTab.Buffer.PromptState,
            _activeTab.Buffer.IsAlternateScreen,
            HasActiveShellChild(_activeTab),
            _activeTab.Session.HasExited);
    }

    private bool TrySafeInsertIntoActiveShell(string command)
    {
        CommandInsertionDecision decision = EvaluateActiveShellInsertion(command);
        if (!decision.CanInsert || decision.SanitizedCommand is null || _activeTab is null)
        {
            StatusText.Text = decision.Reason;
            return false;
        }

        // Strictly NEVER append Enter (\r / \n) on insertion.
        _activeTab.Session.WriteInput(decision.SanitizedCommand);
        StatusText.Text = "Inserted command into shell prompt (not executed — review and press Enter).";
        TerminalCanvas.Focus();
        return true;
    }

    private void SendToActiveShell(string text, bool execute = false)
    {
        if (_activeTab is null || _activeTab.Session.HasExited) return;
        _activeTab.Session.WriteInput(execute ? text + "\r" : text);
        TerminalCanvas.Focus();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && shift)
        {
            switch (e.Key)
            {
                case Key.A: ToggleAssistantOverlay(); e.Handled = true; return;
                case Key.T: ToggleTasksOverlay(); e.Handled = true; return;
                case Key.P: ToggleProjectsOverlay(); e.Handled = true; return;
                case Key.E: ToggleFilesOverlay(); e.Handled = true; return;
                case Key.G: TogglePackagesOverlay(); e.Handled = true; return;
                case Key.H: ToggleGuideOverlay(); e.Handled = true; return;
                case Key.K: ToggleCommandPalette(); e.Handled = true; return;
                case Key.F: OpenSearchBar(); e.Handled = true; return;
                case Key.N: OpenNewTab(TerminalShellProfile.PowerShell); e.Handled = true; return;
                case Key.W:
                    if (_activeTab is not null) CloseTab(_activeTab);
                    e.Handled = true;
                    return;
            }
        }

        if (e.Key == Key.F1)
        {
            ToggleGuideOverlay();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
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
                CloseOverlay();
                e.Handled = true;
            }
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
        TerminalCanvas.SearchHighlightQuery = null;
        SearchStatus.Text = string.Empty;
        TerminalCanvas.Focus();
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
            TerminalCanvas.SearchHighlightQuery = null;
            SearchStatus.Text = string.Empty;
            return;
        }
        bool found = TerminalCanvas.ScrollToSearchMatch(q, _searchSkipMatches);
        if (!found && wrapOnMiss && _searchSkipMatches > 0)
        {
            _searchSkipMatches = 0;
            found = TerminalCanvas.ScrollToSearchMatch(q, 0);
        }
        SearchStatus.Text = found ? $"Match #{_searchSkipMatches + 1}" : "No match";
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
        AssistantOverlay.Visibility = Visibility.Collapsed;
        TerminalCanvas.Focus();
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

    private async Task ExecuteAssistantQueryAsync(string query)
    {
        CancellationTokenSource? prev = _assistantCts;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        _assistantCts = cts;
        try { prev?.Cancel(); } catch { }
        CancellationToken ct = cts.Token;

        TxtAssistantAnswer.Text = "Thinking (grounded in local workstation context)...";
        AssistantCmdBox.Visibility = Visibility.Collapsed;
        BtnAssistantCopy.Visibility = Visibility.Collapsed;
        BtnAssistantInsert.Visibility = Visibility.Collapsed;
        BtnAssistantExplain.Visibility = Visibility.Collapsed;
        TxtAssistantExplanation.Visibility = Visibility.Collapsed;
        TxtAssistantInsertGuard.Text = string.Empty;

        TerminalShellProfile profile = _activeTab?.Profile ?? TerminalShellProfile.PowerShell;
        string cwd = _activeTab?.Buffer.CurrentWorkingDirectory ?? _currentFileBrowserDir;
        bool useLlm = ChkUseLocalLlm.IsChecked == true;
        string? contextFile = _assistantContextFile;

        AssistantResponse resp;
        try
        {
            resp = await Task.Run(async () =>
            {
                WorkstationContextSnapshot ctx = WorkstationContextBuilder.Build(profile, cwd, contextFile);
                return await _assistantService.AskAsync(query, ctx, useLocalLlm: useLlm, cancellationToken: ct).ConfigureAwait(false);
            }, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            cts.Dispose();
        }

        if (!ReferenceEquals(_assistantCts, cts))
            return;

        _lastAssistantResponse = resp;
        TxtAssistantAnswer.Text = resp.Answer;

        if (!string.IsNullOrWhiteSpace(resp.SuggestedCommand) && !resp.Refused)
        {
            TxtAssistantMeta.Text = $"[{resp.Risk}] · Provider: {resp.Provider} · Backend: {resp.BackendUsed} · Shell: {resp.Shell}";
            TxtAssistantCommand.Text = resp.SuggestedCommand;
            AssistantCmdBox.Visibility = Visibility.Visible;
            BtnAssistantCopy.Visibility = Visibility.Visible;
            BtnAssistantInsert.Visibility = Visibility.Visible;
            BtnAssistantExplain.Visibility = Visibility.Visible;

            CommandInsertionDecision guard = EvaluateActiveShellInsertion(resp.SuggestedCommand);
            BtnAssistantInsert.IsEnabled = guard.CanInsert;
            TxtAssistantInsertGuard.Text = guard.CanInsert
                ? "Safe Insert ready (inserts text only; never presses Enter)."
                : guard.Reason;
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
            $"Explanation: {resp.Explanation}",
            $"Evidence: {string.Join(", ", resp.Evidence)}"
        };
        if (resp.Prerequisites.Count > 0)
            detailLines.Add($"Prerequisites: {string.Join("; ", resp.Prerequisites)}");
        if (!string.IsNullOrWhiteSpace(resp.Uncertainty))
            detailLines.Add($"Uncertainty: {resp.Uncertainty}");
        TxtAssistantExplanation.Text = string.Join(Environment.NewLine, detailLines);
    }

    private void OnAssistantCopyCommand(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastAssistantResponse?.SuggestedCommand))
            SafeCopyToClipboard(_lastAssistantResponse.SuggestedCommand);
    }

    private void OnAssistantInsertCommand(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastAssistantResponse?.SuggestedCommand))
        {
            if (TrySafeInsertIntoActiveShell(_lastAssistantResponse.SuggestedCommand))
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
        ModuleOverlay.Visibility = Visibility.Collapsed;
        OverlayDetailPanel.Visibility = Visibility.Collapsed;
        OverlayHeaderActions.Children.Clear();
        _activeModule = null;
        _forceKillArmed = false;
        TerminalCanvas.Focus();
    }

    private bool BeginModule(string moduleName, string title, string subtitle)
    {
        if (_activeModule == moduleName && ModuleOverlay.Visibility == Visibility.Visible)
        {
            CloseOverlay();
            return false;
        }

        AssistantOverlay.Visibility = Visibility.Collapsed;
        _activeModule = moduleName;
        _allDrawerItems = [];
        _filteredDrawerItems = [];
        _forceKillArmed = false;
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
        foreach (DrawerItem item in _allDrawerItems)
        {
            if (string.IsNullOrEmpty(filter) || item.Display.Contains(filter, StringComparison.OrdinalIgnoreCase))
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

        if (_activeModule == "projects" && item.Payload is ProjectSummary proj && Directory.Exists(proj.FullPath))
        {
            NavigateShellToDirectory(proj.FullPath);
            CloseOverlay();
            return;
        }

        if (_activeModule == "files" && item.Payload is FsEntry fsEntry)
        {
            if (fsEntry.IsDirectory)
                LoadFilesDirectory(fsEntry.FullPath);
            return;
        }

        if (_activeModule == "guide" && item.Payload is GuideEntry guide)
        {
            if (TrySafeInsertIntoActiveShell(guide.Example))
                CloseOverlay();
        }
    }

    private void NavigateShellToDirectory(string dirPath)
    {
        if (_activeTab is null || _activeTab.Session.HasExited) return;

        bool hasActiveChild = HasActiveShellChild(_activeTab);
        if (!ConPtyTerminalSession.TryBuildDirectoryNavigationCommand(
                dirPath,
                _activeTab.Profile,
                _activeTab.Buffer.IsAlternateScreen,
                hasActiveChild,
                out string? cmd,
                out string? error) || cmd is null)
        {
            StatusText.Text = error ?? "Blocked shell navigation.";
            return;
        }

        SendToActiveShell(cmd, execute: true);
        StatusText.Text = $"Navigated active shell to {dirPath}";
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

        OverlayHeaderActions.Children.Add(MakeDrawerButton("Sort: RAM", (_, _) => { _taskSortMode = "mem"; RefreshTasksList(); }));
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Sort: CPU", (_, _) => { _taskSortMode = "cpu"; RefreshTasksList(); }));
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Sort: PID", (_, _) => { _taskSortMode = "pid"; RefreshTasksList(); }));
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Sort: Name", (_, _) => { _taskSortMode = "name"; RefreshTasksList(); }));
        OverlayHeaderActions.Children.Add(MakeDrawerButton("Refresh", (_, _) => RefreshTasksList()));

        RefreshTasksList();
    }

    private void RefreshTasksList()
    {
        string sortMode = _taskSortMode;
        Task.Run(() =>
        {
            ProcessListSnapshot snap = _telemetryProvider.GetTopProcesses(80);
            IEnumerable<ProcessEntrySnapshot> sorted = sortMode switch
            {
                "cpu" => snap.TopProcesses.OrderByDescending(p => p.TotalProcessorTime),
                "pid" => snap.TopProcesses.OrderBy(p => p.Pid),
                "name" => snap.TopProcesses.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
                _ => snap.TopProcesses.OrderByDescending(p => p.WorkingSetBytes)
            };
            List<ProcessEntrySnapshot> list = sorted.Take(60).ToList();

            Dispatcher.Invoke(() =>
            {
                if (_activeModule != "tasks") return;
                double totalGb = snap.TotalWorkingSetBytes / (1024.0 * 1024.0 * 1024.0);
                OverlaySubtitle.Text = $"{snap.TotalProcessCount} processes · {totalGb:F2} GB RAM · Sort: {sortMode.ToUpperInvariant()} · Select for Impact Preview";
                var items = new List<DrawerItem>(list.Count);
                foreach (ProcessEntrySnapshot p in list)
                {
                    double mb = p.WorkingSetBytes / (1024.0 * 1024.0);
                    items.Add(new DrawerItem($"{p.Pid,6}  {mb,7:F1} MB  {p.Name}", p));
                }
                PopulateDrawerItems(items);
            });
        });
    }

    // --- 2. Projects & Runtimes Drawer (WSCTL + ULVO + UTAVO) ---
    private void ToggleProjectsOverlay()
    {
        if (!BeginModule("projects", "Projects & Runtimes", "Loading WSCTL projects, ULVO & UTAVO status..."))
            return;

        Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<WsctlProjectsResult> wsctlTask = _wsctlProvider.GetProjectsAsync(cts.Token);
            Task<UlvoStatusSummary> ulvoTask = _ulvoProvider.GetStatusAsync(cts.Token);
            Task<UtavoStatusResult> utavoTask = _utavoProvider.GetStatusAsync(cts.Token);
            await Task.WhenAll(wsctlTask, ulvoTask, utavoTask).ConfigureAwait(false);

            WsctlProjectsResult wsRes = await wsctlTask;
            UlvoStatusSummary ulvoRes = await ulvoTask;
            UtavoStatusResult utavoRes = await utavoTask;

            Dispatcher.Invoke(() =>
            {
                if (_activeModule != "projects") return;
                string ulvoText = ulvoRes.Status == ProviderStatus.Available ? $"ULVO {ulvoRes.Version ?? "ok"}" : $"ULVO {ulvoRes.Status}";
                string utavoText = utavoRes.Status == ProviderStatus.Available ? $"UTAVO {utavoRes.Version ?? "ok"}" : $"UTAVO {utavoRes.Status}";
                OverlaySubtitle.Text = $"{wsRes.Projects.Count} WSCTL projects · {ulvoText} · {utavoText} (double-click to CD)";

                var items = new List<DrawerItem>();
                foreach (ProjectSummary proj in wsRes.Projects)
                {
                    items.Add(new DrawerItem($"{proj.Name,-26} [{proj.Category}] {proj.FullPath}", proj));
                }
                PopulateDrawerItems(items);
            });
        });
    }

    // --- 3. Files Drawer (FileSystemService + ProtectedPathPolicy) ---
    private void ToggleFilesOverlay()
    {
        if (!BeginModule("files", "Files Explorer", $"Directory: {_currentFileBrowserDir}"))
            return;
        LoadFilesDirectory(_currentFileBrowserDir);
    }

    private void LoadFilesDirectory(string dir)
    {
        _currentFileBrowserDir = dir;
        OverlaySubtitle.Text = $"Directory: {dir} (double-click folder to open)";
        Task.Run(() =>
        {
            FsDirectoryListing res = _fileSystemService.ListDirectory(dir, maxEntries: 200);
            Dispatcher.Invoke(() =>
            {
                if (_activeModule != "files") return;
                var items = new List<DrawerItem>();
                DirectoryInfo? parent = Directory.GetParent(dir);
                if (parent is not null)
                {
                    items.Add(new DrawerItem("[DIR]  ..", new FsEntry("..", parent.FullName, FsEntryKind.Directory, true, false, false, false, false, FsReparseKind.None, null, 0, 1, DateTimeOffset.MinValue, string.Empty, FsProtectionTier.None, null)));
                }
                foreach (FsEntry entry in res.Entries)
                {
                    string kind = entry.IsReparsePoint ? "[LINK]" : (entry.IsDirectory ? "[DIR] " : "[FILE]");
                    string size = entry.IsDirectory ? "" : $" ({entry.SizeBytes / 1024.0:F1} KB)";
                    string prot = entry.ProtectionTier != FsProtectionTier.None ? $" [{entry.ProtectionTier}]" : "";
                    items.Add(new DrawerItem($"{kind} {entry.Name}{size}{prot}", entry));
                }
                PopulateDrawerItems(items);
            });
        });
    }

    // --- 4. Packages Drawer (WinGet + Scoop, Strict Separation + Cached Freshness) ---
    private void TogglePackagesOverlay()
    {
        if (!BeginModule("packages", "Packages (WinGet & Scoop)", "Querying installed Scoop and WinGet packages (read-only)..."))
            return;

        OverlayHeaderActions.Children.Add(MakeDrawerButton("Force Refresh", (_, _) => LoadPackages(forceRefresh: true)));
        LoadPackages(forceRefresh: false);
    }

    private void LoadPackages(bool forceRefresh)
    {
        OverlaySubtitle.Text = forceRefresh ? "Refreshing live Scoop & WinGet inventory..." : "Loading Scoop & WinGet inventory...";
        Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            PackageListResult res = await _packageProvider.ListInstalledAsync(limit: 200, cancellationToken: cts.Token, forceRefresh: forceRefresh).ConfigureAwait(false);
            Dispatcher.Invoke(() =>
            {
                if (_activeModule != "packages") return;
                string fresh = res.FromCache ? "cached" : "live";
                OverlaySubtitle.Text = $"Scoop: {res.ScoopStatus} · WinGet: {res.WinGetStatus} · {res.Packages.Count} packages ({fresh})";
                var items = new List<DrawerItem>(res.Packages.Count);
                foreach (PackageEntry pkg in res.Packages)
                {
                    string badge = pkg.Manager == PackageManagerKind.Scoop ? "[Scoop] " : "[WinGet]";
                    items.Add(new DrawerItem($"{badge} {pkg.Name,-28} {pkg.Version,-14} ({pkg.Source})", pkg));
                }
                PopulateDrawerItems(items);
            });
        });
    }

    // --- 5. Unified Command Guide Drawer ---
    private void ToggleGuideOverlay()
    {
        if (!BeginModule("guide", "Unified Command Guide", "Verified local commands — select to copy or safely insert (no Enter)."))
            return;

        var items = GuideCatalog.All
            .Select(g => new DrawerItem($"[{g.Provider,-10}] {g.Command,-34} {g.Summary}", g))
            .ToList();
        PopulateDrawerItems(items);
    }

    // --- 6. Command Palette ---
    private void ToggleCommandPalette()
    {
        if (!BeginModule("palette", "Command Palette", "Type to filter actions and press Enter."))
            return;

        var items = new List<DrawerItem>
        {
            new("Open Local AI Assistant (Ctrl+Shift+A)", (Action)(() => ToggleAssistantOverlay())),
            new("New PowerShell 7 Tab (Ctrl+Shift+N)", (Action)(() => OpenNewTab(TerminalShellProfile.PowerShell))),
            new("New Windows PowerShell 5.1 Tab", (Action)(() => OpenNewTab(TerminalShellProfile.WindowsPowerShell))),
            new("New CMD Tab", (Action)(() => OpenNewTab(TerminalShellProfile.Cmd))),
            new("Open Task Manager Drawer (Ctrl+Shift+T)", (Action)ToggleTasksOverlay),
            new("Open Projects & Runtimes Drawer (Ctrl+Shift+P)", (Action)ToggleProjectsOverlay),
            new("Open Files Explorer Drawer (Ctrl+Shift+E)", (Action)ToggleFilesOverlay),
            new("Open Packages Drawer — WinGet & Scoop (Ctrl+Shift+G)", (Action)TogglePackagesOverlay),
            new("Open Unified Command Guide (Ctrl+Shift+H / F1)", (Action)ToggleGuideOverlay),
            new("Find in Terminal (Ctrl+Shift+F)", (Action)OpenSearchBar),
            new("Zoom In Font (Ctrl+=)", (Action)(() => TerminalCanvas.AdjustFontSize(1.0))),
            new("Zoom Out Font (Ctrl+-)", (Action)(() => TerminalCanvas.AdjustFontSize(-1.0))),
            new("Reset Font Size (Ctrl+0)", (Action)(() => TerminalCanvas.ResetFontSize())),
            new("Copy Terminal Selection / Buffer (Ctrl+Shift+C)", (Action)(() => TerminalCanvas.CopySelectionOrVisibleToClipboard()))
        };
        PopulateDrawerItems(items);
    }

    // --- Selection Detail Panel ---
    private void SafeCopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
            StatusText.Text = $"Copied: {text}";
        }
        catch
        {
            StatusText.Text = "Clipboard unavailable; copy skipped.";
        }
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

        if (_activeModule == "projects" && item.Payload is ProjectSummary proj)
        {
            OverlayDetailText.Text = $"{proj.Name} [{proj.Category}]\nPath: {proj.FullPath}\nStatus: {proj.Status}";
            OverlayDetailPanel.Visibility = Visibility.Visible;
            OverlayActionButtons.Children.Add(MakeDrawerButton("CD in Active Shell", (_, _) =>
            {
                NavigateShellToDirectory(proj.FullPath);
                CloseOverlay();
            }, 0xE6E6E6, 0x0A0A0A));
            OverlayActionButtons.Children.Add(MakeDrawerButton("Copy Path", (_, _) => SafeCopyToClipboard(proj.FullPath)));
            return;
        }

        if (_activeModule == "files" && item.Payload is FsEntry fsEntry)
        {
            OverlayDetailText.Text = $"{fsEntry.FullPath}\nTier: {fsEntry.ProtectionTier} · Size: {fsEntry.SizeBytes:N0} bytes";
            OverlayDetailPanel.Visibility = Visibility.Visible;
            if (fsEntry.IsDirectory)
            {
                OverlayActionButtons.Children.Add(MakeDrawerButton("Open Folder", (_, _) => LoadFilesDirectory(fsEntry.FullPath), 0xE6E6E6, 0x0A0A0A));
                OverlayActionButtons.Children.Add(MakeDrawerButton("CD in Shell", (_, _) =>
                {
                    NavigateShellToDirectory(fsEntry.FullPath);
                    CloseOverlay();
                }));
            }
            else
            {
                OverlayActionButtons.Children.Add(MakeDrawerButton("Ask AI: How to Run", (_, _) =>
                {
                    ToggleAssistantOverlay($"How do I run {fsEntry.Name}?", fsEntry.FullPath);
                }, 0xE6E6E6, 0x0A0A0A));
            }
            OverlayActionButtons.Children.Add(MakeDrawerButton("Copy Path", (_, _) => SafeCopyToClipboard(fsEntry.FullPath)));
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
                    if (TrySafeInsertIntoActiveShell(preview.ExactCommand))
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
            OverlayDetailText.Text = $"{guide.Command}\n{guide.Summary}\nExample: {guide.Example}";
            OverlayDetailPanel.Visibility = Visibility.Visible;
            OverlayActionButtons.Children.Add(MakeDrawerButton("Copy Command", (_, _) => SafeCopyToClipboard(guide.Example)));
            OverlayActionButtons.Children.Add(MakeDrawerButton("Insert into Shell (No Run)", (_, _) =>
            {
                if (TrySafeInsertIntoActiveShell(guide.Example))
                    CloseOverlay();
            }, 0xE6E6E6, 0x0A0A0A));
            return;
        }

        OverlayDetailPanel.Visibility = Visibility.Collapsed;
    }
}
