using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WorkCtlNext.Core;
using WorkCtlNext.Observability;
using WorkCtlNext.Workspace;

namespace WorkCtlTerminal.Surfaces;

public sealed class FileRowViewModel
{
    public FileRowViewModel(FsEntry entry, bool isCompactWidth, bool isParentLink = false)
    {
        Entry = entry;
        IsParentLink = isParentLink;
        DisplayName = isParentLink ? ".. (Parent)" : entry.Name;
        FullPath = entry.FullPath;
        SizeDisplay = entry.IsDirectory ? "—" : FormatSize(entry.SizeBytes);
        ModifiedDisplay = entry.LastWriteTime == DateTimeOffset.MinValue
            ? "—"
            : entry.LastWriteTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        TypeDisplay = isParentLink
            ? "Parent"
            : (entry.IsReparsePoint ? "Link" : (entry.IsDirectory ? "Folder" : (string.IsNullOrWhiteSpace(entry.Extension) ? "File" : entry.Extension.TrimStart('.').ToUpperInvariant())));
        TypeColumnWidth = isCompactWidth ? new GridLength(0) : new GridLength(68);
        TypeVisibility = isCompactWidth ? Visibility.Collapsed : Visibility.Visible;

        string iconKey = entry.IsReparsePoint ? "IconDevelopment" : (entry.IsDirectory ? "IconFiles" : "IconGuide");
        IconGeometry = Application.Current.TryFindResource(iconKey) as Geometry ?? Geometry.Empty;
        IconBrush = entry.IsDirectory
            ? (Application.Current.TryFindResource("AccentFilesBrush") as Brush ?? Brushes.LightSteelBlue)
            : (Application.Current.TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray);
        NameBrush = Application.Current.TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.White;

        if (entry.ProtectionTier != FsProtectionTier.None)
        {
            ProtectionVisibility = Visibility.Visible;
            ProtectionLabel = entry.ProtectionTier.ToString().ToUpperInvariant();
            ProtectionBrush = entry.ProtectionTier == FsProtectionTier.Blocked
                ? (Application.Current.TryFindResource("AccentErrorBrush") as Brush ?? Brushes.IndianRed)
                : (Application.Current.TryFindResource("AccentWarningBrush") as Brush ?? Brushes.Khaki);
        }
        else
        {
            ProtectionVisibility = Visibility.Collapsed;
            ProtectionLabel = string.Empty;
            ProtectionBrush = Brushes.Transparent;
        }

        AutomationLabel = $"{DisplayName}, {TypeDisplay}, {SizeDisplay}";
    }

    public FsEntry Entry { get; }
    public bool IsParentLink { get; }
    public string DisplayName { get; }
    public string FullPath { get; }
    public string SizeDisplay { get; }
    public string ModifiedDisplay { get; }
    public string TypeDisplay { get; }
    public GridLength TypeColumnWidth { get; }
    public Visibility TypeVisibility { get; }
    public Geometry IconGeometry { get; }
    public Brush IconBrush { get; }
    public Brush NameBrush { get; }
    public Visibility ProtectionVisibility { get; }
    public string ProtectionLabel { get; }
    public Brush ProtectionBrush { get; }
    public string AutomationLabel { get; }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}

public partial class FilesExplorerControl : UserControl, IManagementSurfaceContent, ISurfaceLifecycle, IDisposable
{
    public WorkCtlNext.Intelligence.SharedIntelligenceService? SharedIntelligence { get; set; }

    public WorkCtlNext.Intelligence.FileIntelligenceAdvice? InspectPathAdvice(
        string path,
        WorkCtlNext.Intelligence.CompletionShellKind shell = WorkCtlNext.Intelligence.CompletionShellKind.PowerShell7)
        => SharedIntelligence?.InspectFileAdvice(path, shell: shell);

    private enum PendingInlineAction
    {
        None,
        NewFolder,
        Rename,
        Delete
    }

    private readonly FileSystemService _fsService;
    private readonly IWorkspaceContextProvider _workspaceContext;
    private readonly WorkCtlTelemetryLogger _telemetry;
    private readonly AsyncRequestGate _gate = new();
    private readonly SemaphoreSlim _mutationLock = new(1, 1);
    private readonly SurfaceSelectionState _selection = new();
    private readonly Stack<string> _backHistory = new();
    private readonly Stack<string> _forwardHistory = new();

    private Func<string> _getWorkspaceRoot = () => string.Empty;
    private Func<string?> _getTerminalCwd = () => null;
    private Func<bool> _getShowHiddenDefault = () => false;
    private Func<bool> _getDirsFirstDefault = () => true;
    private Func<WorkspaceIntelligenceSettings?> _getWorkspaceSettings = () => null;

    private List<FsEntry> _currentEntries = [];
    private string? _parentPath;
    private string? _lastValidDirectory;
    private string? _failedNavigationTarget;
    private bool _isCompactWidth;
    private bool _suppressHiddenEvent;
    private bool _mutationInFlight;
    private int _disposedState;
    private Task? _activeMutationTask;
    private bool _disposed => Volatile.Read(ref _disposedState) != 0;
    private PendingInlineAction _pendingAction = PendingInlineAction.None;
    private List<string> _pendingTargets = [];

    public bool IsMutationInFlight => _mutationInFlight;
    public Task ActiveMutationTask => _activeMutationTask ?? Task.CompletedTask;

    public FilesExplorerControl(
        FileSystemService fsService,
        IWorkspaceContextProvider workspaceContext,
        WorkCtlTelemetryLogger telemetry)
    {
        InitializeComponent();
        _fsService = fsService ?? throw new ArgumentNullException(nameof(fsService));
        _workspaceContext = workspaceContext ?? throw new ArgumentNullException(nameof(workspaceContext));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        // F-01: Subscribe to ContextChanged so project ownership and protection tiers update live.
        _workspaceContext.ContextChanged += OnWorkspaceContextChanged;
    }

    public string SurfaceId => "files";
    public string Title => "Files Explorer";
    public string CategoryBadge => "FILESYSTEM";
    public string AccentBrushKey => "AccentFilesBrush";
    public ShortcutScope Scope => ShortcutScope.Files;
    public AsyncRequestGate RequestGate => _gate;
    public string CurrentDirectory => _selection.CurrentDirectory;

    public event Action<string>? NavigateShellRequested;
    public event Action<string>? OpenTerminalHereRequested;
    public event Action<string>? OpenFileInEditorRequested;
    public event Action<string>? PreviewFileRequested;
    public event Action<string, string>? AskAssistantRequested;
    public event Action<string>? StatusMessageRequested;
    public event Action<string>? CopyTextRequested;
    public event Action<string>? DirectoryChanged;

    public void ConfigureHostCallbacks(
        Func<string> getWorkspaceRoot,
        Func<string?> getTerminalCwd,
        Func<bool> getShowHiddenDefault,
        Func<bool> getDirsFirstDefault,
        Func<WorkspaceIntelligenceSettings?>? getWorkspaceSettings = null)
    {
        _getWorkspaceRoot = getWorkspaceRoot;
        _getTerminalCwd = getTerminalCwd;
        _getShowHiddenDefault = getShowHiddenDefault;
        _getDirsFirstDefault = getDirsFirstDefault;
        _getWorkspaceSettings = getWorkspaceSettings ?? (() => null);

        _suppressHiddenEvent = true;
        ChkShowHidden.IsChecked = _getShowHiddenDefault();
        _suppressHiddenEvent = false;
    }

    private void OnWorkspaceContextChanged(object? sender, SharedProjectContext ctx)
    {
        if (_disposed) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (!string.IsNullOrWhiteSpace(_selection.CurrentDirectory))
                UpdateProjectContextUI(_selection.CurrentDirectory);
            UpdateToolbarEnablement();
        });
    }

    public bool TryDismissInlineBar()
    {
        if (InlineActionBar.Visibility != Visibility.Visible)
            return false;
        HideInlineAction();
        EntriesList.Focus();
        return true;
    }

    public void InitializeDirectory(string initialDirectory)
    {
        NavigateTo(initialDirectory, pushHistory: false);
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(_selection.CurrentDirectory))
            NavigateTo(_selection.CurrentDirectory, pushHistory: false);
        return Task.CompletedTask;
    }

    public void Deactivate()
    {
        CancelPending();
        HideInlineAction();
    }

    public void CancelPending() => _gate.CancelCurrent();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedState, 1) != 0) return;
        _workspaceContext.ContextChanged -= OnWorkspaceContextChanged;
        NavigateShellRequested = null;
        OpenTerminalHereRequested = null;
        OpenFileInEditorRequested = null;
        PreviewFileRequested = null;
        AskAssistantRequested = null;
        StatusMessageRequested = null;
        CopyTextRequested = null;
        DirectoryChanged = null;
        _gate.Dispose();
        // Do not call _mutationLock.Dispose() while an in-flight filesystem mutation may still be
        // executing on its immutable snapshot; SemaphoreSlim without AvailableWaitHandle allocates
        // no OS kernel handle, so letting the active mutation complete and release cleanly avoids
        // ObjectDisposedException and prevents abandoning an active filesystem operation.
    }

    public void FocusFilter()
    {
        FilterBox.Focus();
        FilterBox.SelectAll();
    }

    public void FocusAddressBar()
    {
        AddressBox.Text = _selection.CurrentDirectory;
        BreadcrumbBarBorder.Visibility = Visibility.Collapsed;
        AddressBox.Visibility = Visibility.Visible;
        AddressBox.Focus();
        AddressBox.SelectAll();
    }

    public void ToggleHidden()
    {
        ChkShowHidden.IsChecked = !(ChkShowHidden.IsChecked ?? false);
    }

    public void NavigateBack()
    {
        if (_backHistory.Count == 0) return;
        string prev = _backHistory.Pop();
        if (!string.IsNullOrWhiteSpace(_selection.CurrentDirectory))
            _forwardHistory.Push(_selection.CurrentDirectory);
        NavigateTo(prev, pushHistory: false);
    }

    public void NavigateForward()
    {
        if (_forwardHistory.Count == 0) return;
        string next = _forwardHistory.Pop();
        if (!string.IsNullOrWhiteSpace(_selection.CurrentDirectory))
            _backHistory.Push(_selection.CurrentDirectory);
        NavigateTo(next, pushHistory: false);
    }

    public void NavigateUp()
    {
        if (!string.IsNullOrWhiteSpace(_parentPath))
            NavigateTo(_parentPath, pushHistory: true);
    }

    public void TriggerNewFolder()
    {
        if (_mutationInFlight || string.IsNullOrWhiteSpace(_selection.CurrentDirectory)) return;
        _pendingAction = PendingInlineAction.NewFolder;
        _pendingTargets = [_selection.CurrentDirectory];
        TxtInlinePrompt.Text = "New folder name:";
        InlineInputBox.Text = "NewFolder";
        InlineInputBox.Visibility = Visibility.Visible;
        ClearInlineFeedback();
        BtnInlineConfirm.Content = "Create";
        BtnInlineConfirm.IsEnabled = true;
        InlineActionBar.Visibility = Visibility.Visible;
        InlineInputBox.Focus();
        InlineInputBox.SelectAll();
    }

    public void TriggerRename()
    {
        if (_mutationInFlight) return;
        List<FsEntry> selected = GetSelectedActionableEntries();
        if (selected.Count != 1)
        {
            StatusMessageRequested?.Invoke("Select a single file or folder to rename.");
            return;
        }
        FsEntry target = selected[0];
        _pendingAction = PendingInlineAction.Rename;
        _pendingTargets = [target.FullPath];
        TxtInlinePrompt.Text = $"Rename '{target.Name}' to:";
        InlineInputBox.Text = target.Name;
        InlineInputBox.Visibility = Visibility.Visible;
        ClearInlineFeedback();
        BtnInlineConfirm.Content = "Rename";
        BtnInlineConfirm.IsEnabled = true;
        InlineActionBar.Visibility = Visibility.Visible;
        InlineInputBox.Focus();
        InlineInputBox.SelectAll();
    }

    public void TriggerDelete()
    {
        if (_mutationInFlight) return;
        List<FsEntry> selected = GetSelectedActionableEntries();
        if (selected.Count == 0)
        {
            StatusMessageRequested?.Invoke("Select one or more items to delete.");
            return;
        }
        _pendingAction = PendingInlineAction.Delete;
        _pendingTargets = selected.Select(s => s.FullPath).ToList();
        string preview = selected.Count == 1 ? $"'{selected[0].Name}'" : $"{selected.Count} items";
        bool hasProtected = selected.Any(s => s.ProtectionTier != FsProtectionTier.None);
        TxtInlinePrompt.Text = hasProtected
            ? $"Move {preview} to Recycle Bin? Warning: selection includes protected/project paths."
            : $"Move {preview} to Recycle Bin?";
        InlineInputBox.Visibility = Visibility.Collapsed;
        ClearInlineFeedback();
        BtnInlineConfirm.Content = "Move to Recycle Bin";
        BtnInlineConfirm.IsEnabled = true;
        InlineActionBar.Visibility = Visibility.Visible;
        BtnInlineConfirm.Focus();
    }

    public void CopySelected()
    {
        List<FsEntry> selected = GetSelectedActionableEntries();
        if (selected.Count == 0) return;
        _selection.SetClipboard(selected.Select(s => s.FullPath), SurfaceClipboardMode.Copy);
        UpdateClipboardUi();
        StatusMessageRequested?.Invoke($"Copied {selected.Count} item(s) to Files clipboard.");
    }

    public void CutSelected()
    {
        List<FsEntry> selected = GetSelectedActionableEntries();
        if (selected.Count == 0) return;
        _selection.SetClipboard(selected.Select(s => s.FullPath), SurfaceClipboardMode.Cut);
        UpdateClipboardUi();
        StatusMessageRequested?.Invoke($"Cut {selected.Count} item(s) to Files clipboard.");
    }

    public void PasteIntoCurrent() => _activeMutationTask = PasteIntoCurrentAsync();

    public Task PasteIntoCurrentAsync()
    {
        Task task = PasteIntoCurrentCoreAsync();
        _activeMutationTask = task;
        return task;
    }

    private async Task PasteIntoCurrentCoreAsync()
    {
        if (_disposed || _mutationInFlight) return;
        if (_selection.ClipboardPaths.Count == 0 || _selection.ClipboardMode == SurfaceClipboardMode.None)
            return;
        if (string.IsNullOrWhiteSpace(_selection.CurrentDirectory))
            return;

        // F-06: Capture immutable snapshot before dispatching off UI thread.
        List<string> snapshotSources = _selection.ClipboardPaths.ToList();
        string snapshotDest = _selection.CurrentDirectory;
        bool isCut = _selection.ClipboardMode == SurfaceClipboardMode.Cut;

        if (!await _mutationLock.WaitAsync(0).ConfigureAwait(true))
            return;

        if (_disposed)
        {
            _mutationLock.Release();
            return;
        }

        _mutationInFlight = true;
        UpdateToolbarEnablement();
        StatusMessageRequested?.Invoke(isCut ? $"Moving {snapshotSources.Count} item(s)..." : $"Copying {snapshotSources.Count} item(s)...");

        try
        {
            // F-01: Revalidate protected-path authority immediately before executing mutation (fail closed).
            (bool authOk, IReadOnlyCollection<string> regPaths, string? authErr) = await RevalidateAuthorityForMutationAsync().ConfigureAwait(true);
            if (!authOk)
            {
                StatusMessageRequested?.Invoke(authErr ?? "Operation blocked: project registration authority is unavailable.");
                return;
            }

            FsMutationResult res = await Task.Run(() => isCut
                ? _fsService.MoveItems(snapshotSources, snapshotDest, registeredProjectPaths: regPaths)
                : _fsService.CopyItems(snapshotSources, snapshotDest, registeredProjectPaths: regPaths)).ConfigureAwait(true);

            if (_disposed) return;

            _telemetry.Emit(
                "FilesExplorerControl",
                TelemetryCategory.EssentialDiagnostics,
                res.Success ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
                isCut ? "files.operation.move" : "files.operation.copy",
                res.Success ? "ok" : (res.ErrorCode ?? "failed"),
                metadata: new Dictionary<string, string>
                {
                    ["count"] = snapshotSources.Count.ToString(),
                    ["destination"] = snapshotDest
                });

            if (res.Success)
            {
                if (isCut)
                {
                    _selection.ClearClipboard();
                    UpdateClipboardUi();
                }
                StatusMessageRequested?.Invoke(res.Message);
                NavigateTo(snapshotDest, pushHistory: false);
            }
            else
            {
                // Preserve clipboard and selection on failure.
                StatusMessageRequested?.Invoke(res.Message);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
                StatusMessageRequested?.Invoke($"File operation failed: {ex.Message}");
        }
        finally
        {
            _mutationInFlight = false;
            _mutationLock.Release();
            if (!_disposed) UpdateToolbarEnablement();
        }
    }

    /// <summary>
    /// F-01: Clears old directory contents when a workspace switches to a project whose root
    /// does not exist on disk, preventing Project A files from appearing under Project B identity.
    /// </summary>
    public void ShowMissingProjectRoot(string? projectId, string? missingPath)
    {
        if (_disposed) return;
        _gate.CancelCurrent();
        _currentEntries = [];
        _selection.CurrentDirectory = string.Empty;
        _failedNavigationTarget = missingPath;
        RebuildBreadcrumbs(missingPath ?? string.Empty);
        string projLabel = string.IsNullOrWhiteSpace(projectId) ? "Active project" : $"Project '{projectId}'";
        ShowStateOverlay(
            "Project Root Unavailable",
            $"{projLabel} root does not exist on disk: {missingPath ?? "(none)"}",
            showUp: false,
            showRetry: !string.IsNullOrWhiteSpace(missingPath),
            primaryLabel: "Retry");
        StatusMessageRequested?.Invoke($"{projLabel} root unavailable.");
    }

    public void NavigateTo(string rawTarget, bool pushHistory = true)
    {
        if (_disposed) return;
        string current = _selection.CurrentDirectory;
        (bool ok, string? resolved, string? err) = _fsService.ResolveDirectoryTarget(rawTarget, current);
        if (!ok || string.IsNullOrWhiteSpace(resolved))
        {
            // F-02: Preserve last valid directory on failed resolution and offer Retry / Return recovery.
            _failedNavigationTarget = rawTarget;
            ShowStateOverlay(
                "Cannot Open Directory",
                err ?? $"Unable to open '{rawTarget}'.",
                showUp: !string.IsNullOrWhiteSpace(_lastValidDirectory) || !string.IsNullOrWhiteSpace(_parentPath),
                showRetry: true,
                primaryLabel: !string.IsNullOrWhiteSpace(_lastValidDirectory) ? "Return to Last Valid" : "Up One Level");
            StatusMessageRequested?.Invoke(err ?? "Directory unavailable.");
            return;
        }

        string previousValid = !string.IsNullOrWhiteSpace(_lastValidDirectory) ? _lastValidDirectory : current;
        if (pushHistory && !string.IsNullOrWhiteSpace(current) && !string.Equals(current, resolved, StringComparison.OrdinalIgnoreCase))
        {
            _backHistory.Push(current);
            _forwardHistory.Clear();
        }

        _failedNavigationTarget = null;
        _selection.CurrentDirectory = resolved;
        UpdateHistoryButtons();
        RebuildBreadcrumbs(resolved);
        UpdateProjectContextUI(resolved);
        DirectoryChanged?.Invoke(resolved);

        AsyncRequestTicket ticket = _gate.Begin(TimeSpan.FromSeconds(10));
        long gen = ticket.Generation;
        IReadOnlyCollection<string> regPaths = GetRegisteredProjectPaths();

        ShowStateOverlay("Loading...", $"Reading {resolved}", showUp: false, showRetry: false);

        // F-02: Observe all asynchronous exceptions so background failures never stall in Loading state.
        _ = Task.Run(() =>
        {
            using (ticket)
            {
                try
                {
                    if (ticket.Token.IsCancellationRequested || _disposed) return;
                    FsDirectoryListing listing = _fsService.ListDirectory(resolved, maxEntries: 400, registeredProjectPaths: regPaths);
                    if (ticket.Token.IsCancellationRequested || _disposed)
                    {
                        _telemetry.Emit("FilesExplorerControl", TelemetryCategory.Performance, DiagnosticSeverity.Info, "files.stale_rejected", "cancelled");
                        return;
                    }

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_disposed || !_gate.IsCurrent(gen))
                        {
                            _telemetry.Emit("FilesExplorerControl", TelemetryCategory.Performance, DiagnosticSeverity.Info, "files.stale_rejected", "superseded");
                            return;
                        }

                        if (!string.IsNullOrWhiteSpace(listing.AccessWarning) && listing.Entries.Count == 0)
                        {
                            _failedNavigationTarget = resolved;
                            if (!string.IsNullOrWhiteSpace(previousValid) && Directory.Exists(previousValid))
                                _lastValidDirectory = previousValid;
                            ShowStateOverlay(
                                "Directory Unavailable",
                                listing.AccessWarning,
                                showUp: !string.IsNullOrWhiteSpace(_lastValidDirectory) || !string.IsNullOrWhiteSpace(listing.ParentPath),
                                showRetry: true,
                                primaryLabel: !string.IsNullOrWhiteSpace(_lastValidDirectory) ? "Return to Last Valid" : "Up One Level");
                            StatusMessageRequested?.Invoke(listing.AccessWarning);
                            return;
                        }

                        _lastValidDirectory = resolved;
                        _failedNavigationTarget = null;
                        _parentPath = listing.ParentPath;
                        _currentEntries = listing.Entries.ToList();
                        UpdateHistoryButtons();
                        ApplyFilterAndBind();

                        _telemetry.Emit(
                            "FilesExplorerControl",
                            TelemetryCategory.EssentialDiagnostics,
                            DiagnosticSeverity.Info,
                            "files.navigate",
                            "ok",
                            metadata: new Dictionary<string, string>
                            {
                                ["entries"] = _currentEntries.Count.ToString()
                            });
                    });
                }
                catch (OperationCanceledException)
                {
                    _telemetry.Emit("FilesExplorerControl", TelemetryCategory.Performance, DiagnosticSeverity.Info, "files.stale_rejected", "cancelled");
                }
                catch (Exception ex)
                {
                    _telemetry.Emit("FilesExplorerControl", TelemetryCategory.EssentialDiagnostics, DiagnosticSeverity.Warning, "files.navigate_failed", ex.GetType().Name);
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_disposed || !_gate.IsCurrent(gen)) return;
                        _failedNavigationTarget = resolved;
                        if (!string.IsNullOrWhiteSpace(previousValid) && Directory.Exists(previousValid))
                            _lastValidDirectory = previousValid;
                        ShowStateOverlay(
                            "Directory Load Failed",
                            ex.Message,
                            showUp: !string.IsNullOrWhiteSpace(_lastValidDirectory) || !string.IsNullOrWhiteSpace(_parentPath),
                            showRetry: true,
                            primaryLabel: !string.IsNullOrWhiteSpace(_lastValidDirectory) ? "Return to Last Valid" : "Up One Level");
                        StatusMessageRequested?.Invoke($"Failed to read directory: {ex.Message}");
                    });
                }
            }
        });
    }

    private void ApplyFilterAndBind()
    {
        string filter = FilterBox.Text.Trim();
        TxtFilterPlaceholder.Visibility = string.IsNullOrEmpty(FilterBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        bool showHidden = ChkShowHidden.IsChecked ?? false;
        bool dirsFirst = _getDirsFirstDefault();

        IEnumerable<FsEntry> filtered = _currentEntries;
        if (!showHidden)
            filtered = filtered.Where(e => !e.IsHidden);
        if (!string.IsNullOrEmpty(filter))
            filtered = filtered.Where(e => e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

        filtered = dirsFirst
            ? filtered.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            : filtered.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase);

        var rows = new List<FileRowViewModel>();
        if (!string.IsNullOrWhiteSpace(_parentPath) && string.IsNullOrEmpty(filter))
        {
            var parentEntry = new FsEntry("..", _parentPath, FsEntryKind.Directory, true, false, false, false, false, FsReparseKind.None, null, 0, 1, DateTimeOffset.MinValue, string.Empty, FsProtectionTier.None, null);
            rows.Add(new FileRowViewModel(parentEntry, _isCompactWidth, isParentLink: true));
        }

        foreach (FsEntry entry in filtered)
            rows.Add(new FileRowViewModel(entry, _isCompactWidth));

        EntriesList.ItemsSource = rows;
        if (rows.Count == 0)
        {
            string msg = string.IsNullOrEmpty(filter)
                ? "This folder is empty. Create a new folder or navigate up."
                : $"No items match '{filter}'.";
            ShowStateOverlay("No Items", msg, showUp: !string.IsNullOrWhiteSpace(_parentPath), showRetry: false);
        }
        else
        {
            StateOverlay.Visibility = Visibility.Collapsed;
        }

        UpdateDetailBar();
        UpdateToolbarEnablement();
    }

    private string? _activeProjectRoot;

    private void UpdateProjectContextUI(string dir)
    {
        SharedProjectContext ctx = _workspaceContext.CurrentContext;
        ProjectCardModel? owner = _workspaceContext.ResolveProjectForPath(dir);
        if (owner is not null)
        {
            ProjectOwnerBadge.Visibility = Visibility.Visible;
            TxtProjectOwner.Text = owner.DisplayName;
            _activeProjectRoot = owner.RootPath;
        }
        else if (ctx.ActiveProject is not null)
        {
            ProjectOwnerBadge.Visibility = Visibility.Collapsed;
            _activeProjectRoot = ctx.ActiveProject.RootPath;
        }
        else
        {
            ProjectOwnerBadge.Visibility = Visibility.Collapsed;
            _activeProjectRoot = null;
        }
    }

    private void RebuildBreadcrumbs(string path)
    {
        BreadcrumbPanel.Children.Clear();
        BreadcrumbBarBorder.ToolTip = path;
        if (string.IsNullOrWhiteSpace(path)) return;

        string? root = Path.GetPathRoot(path);
        var segments = new List<(string Label, string FullPath)>();
        if (!string.IsNullOrWhiteSpace(root))
        {
            segments.Add((root.TrimEnd('\\'), root));
            string remainder = path[root.Length..];
            string acc = root;
            foreach (string part in remainder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                acc = Path.Combine(acc, part);
                segments.Add((part, acc));
            }
        }
        else
        {
            segments.Add((path, path));
        }

        // Collapse middle segments cleanly when path depth exceeds 4 segments
        List<(string Label, string FullPath, bool IsEllipsis)> visible = [];
        if (segments.Count > 4)
        {
            visible.Add((segments[0].Label, segments[0].FullPath, false));
            visible.Add(("\u2026", segments[^3].FullPath, true));
            visible.Add((segments[^2].Label, segments[^2].FullPath, false));
            visible.Add((segments[^1].Label, segments[^1].FullPath, false));
        }
        else
        {
            foreach (var seg in segments)
                visible.Add((seg.Label, seg.FullPath, false));
        }

        for (int i = 0; i < visible.Count; i++)
        {
            if (i > 0)
            {
                BreadcrumbPanel.Children.Add(new TextBlock
                {
                    Text = "›",
                    Foreground = TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(1, 0, 1, 0)
                });
            }

            (string label, string target, bool isEllipsis) = visible[i];
            var btn = new Button
            {
                Content = label,
                Padding = new Thickness(4, 1, 4, 1),
                FontSize = 11,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                ToolTip = isEllipsis ? path : target,
                Foreground = i == visible.Count - 1
                    ? (TryFindResource("AccentFilesBrush") as Brush ?? Brushes.LightSteelBlue)
                    : (TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray)
            };
            System.Windows.Automation.AutomationProperties.SetName(btn, $"Breadcrumb {label}");
            btn.Click += (_, _) => NavigateTo(target, pushHistory: true);
            BreadcrumbPanel.Children.Add(btn);
        }
    }

    private void UpdateHistoryButtons()
    {
        BtnBack.IsEnabled = _backHistory.Count > 0;
        BtnForward.IsEnabled = _forwardHistory.Count > 0;
        BtnUp.IsEnabled = !string.IsNullOrWhiteSpace(_parentPath);
    }

    private void UpdateClipboardUi()
    {
        bool hasItems = _selection.ClipboardPaths.Count > 0 && _selection.ClipboardMode != SurfaceClipboardMode.None;
        ClipboardBadge.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        if (hasItems)
        {
            string verb = _selection.ClipboardMode == SurfaceClipboardMode.Cut ? "cut" : "copied";
            TxtClipboardStatus.Text = $"{_selection.ClipboardPaths.Count} {verb}";
        }
    }

    private void UpdateToolbarEnablement()
    {
        bool canMutate = !_mutationInFlight;
        BtnNewFolder.IsEnabled = canMutate && !string.IsNullOrWhiteSpace(_selection.CurrentDirectory);
    }

    private void UpdateDetailBar()
    {
        List<FileRowViewModel> selected = EntriesList.SelectedItems.OfType<FileRowViewModel>().ToList();
        if (selected.Count == 0)
        {
            TxtDetailSummary.Text = $"{_currentEntries.Count} items · {Path.GetFileName(_selection.CurrentDirectory.TrimEnd('\\', '/'))}";
            TxtDetailSummary.ToolTip = _selection.CurrentDirectory;
            DetailActionsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        DetailActionsPanel.Visibility = Visibility.Visible;
        if (selected.Count > 1)
        {
            TxtDetailSummary.Text = $"{selected.Count} items selected";
            BtnDetailEditor.IsEnabled = false;
            BtnDetailPreview.IsEnabled = false;
            return;
        }

        FileRowViewModel row = selected[0];
        string tierSuffix = row.Entry.ProtectionTier != FsProtectionTier.None ? $" · {row.Entry.ProtectionTier}" : string.Empty;
        TxtDetailSummary.Text = $"{row.DisplayName} · {row.TypeDisplay} · {row.SizeDisplay}{tierSuffix}";
        TxtDetailSummary.ToolTip = row.FullPath;
        BtnDetailEditor.IsEnabled = !row.IsParentLink && !row.Entry.IsDirectory;
        BtnDetailPreview.IsEnabled = !row.IsParentLink && !row.Entry.IsDirectory;
    }

    private void OnFilesOverflowClick(object sender, RoutedEventArgs e)
    {
        List<FsEntry> selected = GetSelectedActionableEntries();
        bool hasAny = selected.Count > 0;
        bool hasSingle = selected.Count == 1;
        bool hasClipboard = _selection.ClipboardPaths.Count > 0 && _selection.ClipboardMode != SurfaceClipboardMode.None;
        bool canMutate = !_mutationInFlight;

        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "SurfacePanelBrush");
        menu.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        menu.SetResourceReference(Control.BorderBrushProperty, "BorderSubtleBrush");

        void AddItem(string header, RoutedEventHandler handler, bool enabled = true, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled, InputGestureText = gesture ?? string.Empty };
            System.Windows.Automation.AutomationProperties.SetName(mi, header);
            mi.Click += handler;
            menu.Items.Add(mi);
        }

        AddItem("Jump to Workspace Root", OnJumpWorkspaceClick);
        if (!string.IsNullOrWhiteSpace(_activeProjectRoot))
            AddItem("Jump to Active Project Root", OnJumpProjectClick);
        AddItem("Jump to Active Shell CWD", OnJumpTerminalCwdClick);
        menu.Items.Add(new Separator());
        AddItem("New Folder", OnNewFolderClick, canMutate && !string.IsNullOrWhiteSpace(_selection.CurrentDirectory), "Ctrl+N");
        AddItem("Copy", OnCopyClick, hasAny, "Ctrl+C");
        AddItem("Cut", OnCutClick, canMutate && hasAny, "Ctrl+X");
        AddItem("Paste", OnPasteClick, canMutate && hasClipboard, "Ctrl+V");
        AddItem("Rename", OnRenameClick, canMutate && hasSingle, "F2");
        AddItem("Delete (Recycle Bin)", OnDeleteClick, canMutate && hasAny, "Del");
        menu.Items.Add(new Separator());
        AddItem("Open Terminal Here", OnCtxOpenTerminalClick);
        AddItem("Ask Assistant", OnCtxAskAssistantClick);
        AddItem("Copy Path", OnCtxCopyPathClick);

        menu.PlacementTarget = BtnFilesOverflow;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnDetailMoreClick(object sender, RoutedEventArgs e)
    {
        OnContextMenuOpened(EntryContextMenu, e);
        EntryContextMenu.PlacementTarget = BtnDetailMore;
        EntryContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        EntryContextMenu.IsOpen = true;
    }

    private List<FsEntry> GetSelectedActionableEntries()
        => EntriesList.SelectedItems
            .OfType<FileRowViewModel>()
            .Where(r => !r.IsParentLink)
            .Select(r => r.Entry)
            .ToList();

    private IReadOnlyCollection<string> GetRegisteredProjectPaths()
        => _workspaceContext.CurrentContext.Projects
            .Where(p => !string.IsNullOrWhiteSpace(p.RootPath))
            .Select(p => p.RootPath)
            .ToList();

    /// <summary>
    /// F-01: Revalidates protected-path authority immediately before any filesystem mutation.
    /// Fails closed if authority cannot reach Ready state (distinguishing an empty Ready
    /// registry from an unavailable/failed registry).
    /// </summary>
    private async Task<(bool Ok, IReadOnlyCollection<string> RegisteredPaths, string? ErrorMessage)> RevalidateAuthorityForMutationAsync()
    {
        SharedProjectContext ctx = _workspaceContext.CurrentContext;
        if (ctx.AuthorityState != ProjectAuthorityState.Ready)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                string root = _getWorkspaceRoot();
                if (string.IsNullOrWhiteSpace(root))
                    root = _selection.CurrentDirectory;
                ctx = await _workspaceContext.EnsureAuthorityReadyAsync(_getWorkspaceSettings(), root, cts.Token).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                return (false, Array.Empty<string>(), $"Mutation blocked: failed to verify project registration authority ({ex.Message}).");
            }
        }

        if (ctx.AuthorityState != ProjectAuthorityState.Ready)
        {
            string reason = !string.IsNullOrWhiteSpace(ctx.AuthorityError)
                ? ctx.AuthorityError
                : $"Project registration authority is {ctx.AuthorityState}.";
            return (false, Array.Empty<string>(), $"Mutation blocked (fail-closed): {reason}");
        }

        List<string> paths = ctx.Projects
            .Where(p => !string.IsNullOrWhiteSpace(p.RootPath))
            .Select(p => p.RootPath)
            .ToList();
        return (true, paths, null);
    }

    private void ShowStateOverlay(string title, string body, bool showUp, bool showRetry = false, string primaryLabel = "Up One Level")
    {
        TxtStateTitle.Text = title;
        TxtStateBody.Text = body;
        BtnStateRetry.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
        BtnStatePrimary.Content = primaryLabel;
        BtnStatePrimary.Visibility = showUp ? Visibility.Visible : Visibility.Collapsed;
        StateOverlay.Visibility = Visibility.Visible;
    }

    private void ClearInlineFeedback()
    {
        TxtInlineFeedback.Text = string.Empty;
        TxtInlineFeedback.Visibility = Visibility.Collapsed;
    }

    private void ShowInlineFeedback(string message)
    {
        TxtInlineFeedback.Text = message;
        TxtInlineFeedback.Visibility = Visibility.Visible;
    }

    private void HideInlineAction()
    {
        _pendingAction = PendingInlineAction.None;
        _pendingTargets = [];
        ClearInlineFeedback();
        InlineActionBar.Visibility = Visibility.Collapsed;
    }

    private void OpenSelectedEntry()
    {
        FileRowViewModel? row = EntriesList.SelectedItems.OfType<FileRowViewModel>().FirstOrDefault();
        if (row is null) return;
        if (row.Entry.IsDirectory)
        {
            NavigateTo(row.FullPath, pushHistory: true);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(row.FullPath) { UseShellExecute = true });
            StatusMessageRequested?.Invoke($"Opened '{row.Entry.Name}' with default association.");
        }
        catch (Exception ex)
        {
            StatusMessageRequested?.Invoke($"Unable to open '{row.Entry.Name}': {ex.Message}");
        }
    }

    // --- Event Handlers ---
    private void OnControlSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 520;
        if (compact == _isCompactWidth) return;
        _isCompactWidth = compact;
        HeaderTypeCol.Width = compact ? new GridLength(0) : new GridLength(68);
        HeaderTypeLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        if (_currentEntries.Count > 0)
            ApplyFilterAndBind();
    }

    private void OnControlPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool isTextBox = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

        if (isTextBox) return;

        if (ctrl && e.Key == Key.A) { EntriesList.SelectAll(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.C) { CopySelected(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.X) { CutSelected(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.V) { PasteIntoCurrent(); e.Handled = true; return; }
        if (e.Key == Key.Delete) { TriggerDelete(); e.Handled = true; return; }
        if (e.Key == Key.Back && !alt) { NavigateUp(); e.Handled = true; }
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => NavigateBack();
    private void OnForwardClick(object sender, RoutedEventArgs e) => NavigateForward();
    private void OnUpClick(object sender, RoutedEventArgs e) => NavigateUp();
    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = RefreshAsync();
    private void OnEditAddressClick(object sender, RoutedEventArgs e) => FocusAddressBar();

    private void OnBreadcrumbBarDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2) FocusAddressBar();
    }

    private void OnAddressBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            string target = AddressBox.Text.Trim();
            AddressBox.Visibility = Visibility.Collapsed;
            BreadcrumbBarBorder.Visibility = Visibility.Visible;
            if (!string.IsNullOrWhiteSpace(target))
                NavigateTo(target, pushHistory: true);
            EntriesList.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            AddressBox.Visibility = Visibility.Collapsed;
            BreadcrumbBarBorder.Visibility = Visibility.Visible;
            EntriesList.Focus();
            e.Handled = true;
        }
    }

    private void OnAddressBoxLostFocus(object sender, RoutedEventArgs e)
    {
        AddressBox.Visibility = Visibility.Collapsed;
        BreadcrumbBarBorder.Visibility = Visibility.Visible;
    }

    private void OnJumpWorkspaceClick(object sender, RoutedEventArgs e)
    {
        string root = _getWorkspaceRoot();
        if (!string.IsNullOrWhiteSpace(root))
            NavigateTo(root, pushHistory: true);
    }

    private void OnJumpProjectClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_activeProjectRoot))
            NavigateTo(_activeProjectRoot, pushHistory: true);
    }

    private void OnJumpTerminalCwdClick(object sender, RoutedEventArgs e)
    {
        string? cwd = _getTerminalCwd();
        if (!string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd))
            NavigateTo(cwd, pushHistory: true);
        else
            StatusMessageRequested?.Invoke("Active shell directory is unavailable.");
    }

    private void OnShowHiddenChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppressHiddenEvent)
            ApplyFilterAndBind();
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => ApplyFilterAndBind();

    private void OnFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && EntriesList.Items.Count > 0)
        {
            EntriesList.SelectedIndex = 0;
            EntriesList.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && EntriesList.Items.Count > 0)
        {
            EntriesList.SelectedIndex = 0;
            OpenSelectedEntry();
            e.Handled = true;
        }
    }

    private void OnNewFolderClick(object sender, RoutedEventArgs e) => TriggerNewFolder();
    private void OnCopyClick(object sender, RoutedEventArgs e) => CopySelected();
    private void OnCutClick(object sender, RoutedEventArgs e) => CutSelected();
    private void OnPasteClick(object sender, RoutedEventArgs e) => PasteIntoCurrent();
    private void OnRenameClick(object sender, RoutedEventArgs e) => TriggerRename();
    private void OnDeleteClick(object sender, RoutedEventArgs e) => TriggerDelete();

    private void OnInlineInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { _activeMutationTask = ExecuteInlineActionAsync(); e.Handled = true; }
        else if (e.Key == Key.Escape) { HideInlineAction(); e.Handled = true; }
    }

    private void OnInlineConfirmClick(object sender, RoutedEventArgs e) => _activeMutationTask = ExecuteInlineActionAsync();
    private void OnInlineCancelClick(object sender, RoutedEventArgs e) => HideInlineAction();

    public Task ExecuteInlineActionAsync()
    {
        Task task = ExecuteInlineActionCoreAsync();
        _activeMutationTask = task;
        return task;
    }

    private async Task ExecuteInlineActionCoreAsync()
    {
        if (_disposed || _mutationInFlight || _pendingAction == PendingInlineAction.None)
            return;

        // F-06: Capture immutable snapshot before dispatching off UI thread.
        PendingInlineAction action = _pendingAction;
        List<string> targets = _pendingTargets.ToList();
        string currentDir = _selection.CurrentDirectory;
        string inputValue = InlineInputBox.Text.Trim();

        if (!await _mutationLock.WaitAsync(0).ConfigureAwait(true))
            return;

        if (_disposed)
        {
            _mutationLock.Release();
            return;
        }

        _mutationInFlight = true;
        BtnInlineConfirm.IsEnabled = false;
        UpdateToolbarEnablement();
        ClearInlineFeedback();

        try
        {
            // F-01: Revalidate protected-path authority immediately before executing mutation (fail closed).
            (bool authOk, IReadOnlyCollection<string> regPaths, string? authErr) = await RevalidateAuthorityForMutationAsync().ConfigureAwait(true);
            if (!authOk)
            {
                string msg = authErr ?? "Operation blocked: project registration authority is unavailable.";
                ShowInlineFeedback(msg);
                StatusMessageRequested?.Invoke(msg);
                return;
            }

            string opName = action switch
            {
                PendingInlineAction.NewFolder => "files.operation.mkdir",
                PendingInlineAction.Rename => "files.operation.rename",
                PendingInlineAction.Delete => "files.operation.delete",
                _ => string.Empty
            };

            FsMutationResult? res = await Task.Run(() => action switch
            {
                PendingInlineAction.NewFolder => _fsService.CreateDirectory(currentDir, inputValue, regPaths),
                PendingInlineAction.Rename when targets.Count == 1 => _fsService.RenameItem(targets[0], inputValue, regPaths),
                PendingInlineAction.Delete when targets.Count > 0 => _fsService.DeleteItems(targets, permanent: false, regPaths),
                _ => null
            }).ConfigureAwait(true);

            if (_disposed || res is null) return;

            _telemetry.Emit(
                "FilesExplorerControl",
                TelemetryCategory.EssentialDiagnostics,
                res.Success ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
                opName,
                res.Success ? "ok" : (res.ErrorCode ?? "failed"));

            if (res.Success)
            {
                HideInlineAction();
                StatusMessageRequested?.Invoke(res.Message);
                NavigateTo(currentDir, pushHistory: false);
            }
            else
            {
                // F-06: Preserve inline input/selection and display meaningful error on failure without losing user state.
                ShowInlineFeedback(res.Message);
                StatusMessageRequested?.Invoke(res.Message);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ShowInlineFeedback($"Operation failed: {ex.Message}");
                StatusMessageRequested?.Invoke($"Operation failed: {ex.Message}");
            }
        }
        finally
        {
            _mutationInFlight = false;
            _mutationLock.Release();
            if (!_disposed)
            {
                BtnInlineConfirm.IsEnabled = true;
                UpdateToolbarEnablement();
            }
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDetailBar();
        UpdateToolbarEnablement();
    }

    private void OnEntriesDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelectedEntry();

    private void OnEntriesKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OpenSelectedEntry();
            e.Handled = true;
        }
    }

    private void OnStateRetryClick(object sender, RoutedEventArgs e)
    {
        string target = !string.IsNullOrWhiteSpace(_failedNavigationTarget)
            ? _failedNavigationTarget
            : _selection.CurrentDirectory;
        if (!string.IsNullOrWhiteSpace(target))
            NavigateTo(target, pushHistory: false);
    }

    private void OnStatePrimaryClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_failedNavigationTarget) &&
            !string.IsNullOrWhiteSpace(_lastValidDirectory) &&
            Directory.Exists(_lastValidDirectory))
        {
            NavigateTo(_lastValidDirectory, pushHistory: false);
            return;
        }
        NavigateUp();
    }

    private void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        List<FsEntry> selected = GetSelectedActionableEntries();
        bool hasSingle = selected.Count == 1;
        bool hasSingleFile = hasSingle && !selected[0].IsDirectory;
        bool hasAny = selected.Count > 0;
        CtxOpen.IsEnabled = hasSingle;
        CtxOpenEditor.IsEnabled = hasSingle;
        CtxPreview.IsEnabled = hasSingleFile;
        CtxCopy.IsEnabled = hasAny;
        CtxCut.IsEnabled = hasAny;
        CtxPaste.IsEnabled = _selection.ClipboardPaths.Count > 0;
        CtxRename.IsEnabled = hasSingle;
        CtxDelete.IsEnabled = hasAny;
    }

    private void OnCtxOpenClick(object sender, RoutedEventArgs e) => OpenSelectedEntry();

    private void OnCtxOpenEditorClick(object sender, RoutedEventArgs e)
    {
        FsEntry? sel = GetSelectedActionableEntries().FirstOrDefault();
        string target = sel?.FullPath ?? _selection.CurrentDirectory;
        if (!string.IsNullOrWhiteSpace(target))
            OpenFileInEditorRequested?.Invoke(target);
    }

    private void OnCtxPreviewClick(object sender, RoutedEventArgs e)
    {
        FsEntry? sel = GetSelectedActionableEntries().FirstOrDefault();
        if (sel is null || sel.IsDirectory)
        {
            StatusMessageRequested?.Invoke("Select a file to open in Visual Preview.");
            return;
        }
        PreviewFileRequested?.Invoke(sel.FullPath);
    }

    private void OnCtxCdShellClick(object sender, RoutedEventArgs e)
    {
        FsEntry? sel = GetSelectedActionableEntries().FirstOrDefault();
        string target = sel is not null
            ? (sel.IsDirectory ? sel.FullPath : (Path.GetDirectoryName(sel.FullPath) ?? _selection.CurrentDirectory))
            : _selection.CurrentDirectory;
        if (!string.IsNullOrWhiteSpace(target))
            NavigateShellRequested?.Invoke(target);
    }

    private void OnCtxOpenTerminalClick(object sender, RoutedEventArgs e)
    {
        FsEntry? sel = GetSelectedActionableEntries().FirstOrDefault();
        string target = sel is not null
            ? (sel.IsDirectory ? sel.FullPath : (Path.GetDirectoryName(sel.FullPath) ?? _selection.CurrentDirectory))
            : _selection.CurrentDirectory;
        if (!string.IsNullOrWhiteSpace(target))
            OpenTerminalHereRequested?.Invoke(target);
    }

    private void OnCtxAskAssistantClick(object sender, RoutedEventArgs e)
    {
        FsEntry? sel = GetSelectedActionableEntries().FirstOrDefault();
        if (sel is null)
        {
            AskAssistantRequested?.Invoke($"Explain the structure of {_selection.CurrentDirectory}", _selection.CurrentDirectory);
            return;
        }
        string prompt = sel.IsDirectory
            ? $"What is in folder {sel.Name}?"
            : $"How do I run or inspect {sel.Name}?";
        AskAssistantRequested?.Invoke(prompt, sel.FullPath);
    }

    private void OnCtxCopyPathClick(object sender, RoutedEventArgs e)
    {
        FsEntry? sel = GetSelectedActionableEntries().FirstOrDefault();
        string path = sel?.FullPath ?? _selection.CurrentDirectory;
        if (!string.IsNullOrWhiteSpace(path))
            CopyTextRequested?.Invoke(path);
    }
}
