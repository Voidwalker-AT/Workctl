using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WorkCtlNext.Core;
using WorkCtlNext.Observability;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspace;

namespace WorkCtlTerminal.Surfaces;

public sealed class ProjectRowViewModel
{
    public ProjectRowViewModel(ProjectCardModel model)
    {
        Model = model;
        DisplayName = model.DisplayName;
        CategoryBadge = string.IsNullOrWhiteSpace(model.Category) ? model.RegistrationStatus : model.Category;
        Freshness = model.Freshness;
        FreshnessBrush = model.Freshness.Equals("Fresh", StringComparison.OrdinalIgnoreCase)
            ? (Application.Current.TryFindResource("AccentSuccessBrush") as Brush ?? Brushes.DarkSeaGreen)
            : (Application.Current.TryFindResource("AccentWarningBrush") as Brush ?? Brushes.Khaki);

        string gitText = string.IsNullOrWhiteSpace(model.GitBranch)
            ? "no-git"
            : (model.IsWorktree ? $"git:{model.GitBranch} (worktree)" : $"git:{model.GitBranch}");
        string rtText = model.HasUlvoConnector ? $"runtime:{model.RuntimeProvider}" : "runtime:none";
        SecondaryLine = $"{model.RegistrationStatus} · {gitText} · {rtText}";
        AutomationLabel = $"{DisplayName}, {CategoryBadge}, {SecondaryLine}";
    }

    public ProjectCardModel Model { get; }
    public string DisplayName { get; }
    public string CategoryBadge { get; }
    public string Freshness { get; }
    public Brush FreshnessBrush { get; }
    public string SecondaryLine { get; }
    public string AutomationLabel { get; }
}

public partial class ProjectsSurfaceControl : UserControl, IManagementSurfaceContent, ISurfaceLifecycle, IDisposable
{
    private readonly SharedWorkspaceContextService _workspaceContext;
    private readonly WorkCtlTelemetryLogger _telemetry;
    // F-04: Separate request gates so project selection inspection never cancels a context refresh (or vice versa).
    private readonly AsyncRequestGate _contextGate = new();
    private readonly AsyncRequestGate _inspectGate = new();

    private Func<WorkspaceIntelligenceSettings?> _getWorkspaceSettings = () => null;
    private Func<string> _getWorkspaceRoot = () => string.Empty;

    private List<ProjectCardModel> _allProjects = [];
    private ProjectCardModel? _selectedProject;
    private bool _disposed;

    public string? ScopedProjectId { get; set; }
    public bool PropagateSelectionToSharedContext { get; set; }
    public WorkCtlNext.Intelligence.SharedIntelligenceService? SharedIntelligence { get; set; }

    public WorkCtlNext.Intelligence.ProjectIntelligenceSummary? GetSelectedProjectIntelligence()
        => _selectedProject is null
            ? null
            : SharedIntelligence?.InspectProjectAdvice(_selectedProject.ProjectId, _selectedProject.RootPath);

    public ProjectsSurfaceControl(
        SharedWorkspaceContextService workspaceContext,
        WorkCtlTelemetryLogger telemetry)
    {
        InitializeComponent();
        _workspaceContext = workspaceContext ?? throw new ArgumentNullException(nameof(workspaceContext));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
    }

    public string SurfaceId => "projects";
    public string Title => "Projects & Runtimes";
    public string CategoryBadge => "DEVELOPMENT";
    public string AccentBrushKey => "AccentDevelopmentBrush";
    public ShortcutScope Scope => ShortcutScope.Development;
    public AsyncRequestGate RequestGate => _contextGate;

    public event Action<string>? OpenInFilesRequested;
    public event Action<string>? NavigateShellRequested;
    public event Action<string>? OpenTerminalHereRequested;
    public event Action<string>? OpenProjectInEditorRequested;
    public event Action<string, string>? AskAssistantRequested;
    public event Action<string>? CopyTextRequested;
    public event Action<string>? StatusMessageRequested;
    public event Action<ProjectCardModel>? ProjectSelected;

    public void ConfigureHostCallbacks(
        Func<WorkspaceIntelligenceSettings?> getWorkspaceSettings,
        Func<string> getWorkspaceRoot)
    {
        _getWorkspaceSettings = getWorkspaceSettings;
        _getWorkspaceRoot = getWorkspaceRoot;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
        => await LoadContextAsync(forceRefresh: false).ConfigureAwait(false);

    public void RefreshFromScratch() => _ = LoadContextAsync(forceRefresh: true);

    public void Deactivate() => CancelPending();

    public void CancelPending()
    {
        _contextGate.CancelCurrent();
        _inspectGate.CancelCurrent();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OpenInFilesRequested = null;
        NavigateShellRequested = null;
        OpenTerminalHereRequested = null;
        OpenProjectInEditorRequested = null;
        AskAssistantRequested = null;
        CopyTextRequested = null;
        StatusMessageRequested = null;
        ProjectSelected = null;
        _contextGate.Dispose();
        _inspectGate.Dispose();
    }

    public void FocusFilter()
    {
        FilterBox.Focus();
        FilterBox.SelectAll();
    }

    public async Task LoadContextAsync(bool forceRefresh)
    {
        if (_disposed) return;
        AsyncRequestTicket ticket = _contextGate.Begin(TimeSpan.FromSeconds(15));
        long gen = ticket.Generation;

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            ShowState("Loading Projects & Runtimes...", "Querying warm workspace index, WSCTL, ULVO, and UTAVO...");
        });

        try
        {
            using (ticket)
            {
                SharedProjectContext ctx = await _workspaceContext.RefreshAsync(
                    _getWorkspaceSettings(),
                    _getWorkspaceRoot(),
                    forceRefresh: forceRefresh,
                    cancellationToken: ticket.Token).ConfigureAwait(false);

                if (ticket.Token.IsCancellationRequested || _disposed) return;

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || !_contextGate.IsCurrent(gen)) return;
                    ApplySharedContext(ctx);
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_disposed || !_contextGate.IsCurrent(gen)) return;
                ShowState("Failed to Load Projects", ex.Message);
                StatusMessageRequested?.Invoke($"Projects load failed: {ex.Message}");
            });
        }
    }

    private void ApplySharedContext(SharedProjectContext ctx)
    {
        ApplyProviderPill(PillWsctl, TxtWsctlStatus, ctx.Providers.WsctlStatus, ctx.Providers.WsctlSummary);
        ApplyProviderPill(PillUlvo, TxtUlvoStatus, ctx.Providers.UlvoStatus, ctx.Providers.UlvoSummary);
        ApplyProviderPill(PillUtavo, TxtUtavoStatus, ctx.Providers.UtavoStatus, ctx.Providers.UtavoSummary);

        _allProjects = ctx.Projects.ToList();
        ApplyFilter();

        string? preferredProjectId = !string.IsNullOrWhiteSpace(ScopedProjectId)
            ? ScopedProjectId
            : (PropagateSelectionToSharedContext ? ctx.ActiveProject?.ProjectId : _selectedProject?.ProjectId);
        if (!string.IsNullOrWhiteSpace(preferredProjectId))
        {
            ProjectRowViewModel? match = ProjectsList.Items.OfType<ProjectRowViewModel>()
                .FirstOrDefault(r => string.Equals(r.Model.ProjectId, preferredProjectId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                ProjectsList.SelectedItem = match;
        }
    }

    private void ApplyProviderPill(Border pill, TextBlock label, ProviderStatus status, string text)
    {
        label.Text = text;
        string brushKey = status switch
        {
            ProviderStatus.Available => "AccentSuccessBrush",
            ProviderStatus.Timeout or ProviderStatus.Unavailable => "AccentWarningBrush",
            _ => "AccentErrorBrush"
        };
        Brush brush = TryFindResource(brushKey) as Brush ?? Brushes.Gray;
        pill.BorderBrush = brush;
        label.Foreground = brush;
    }

    private void ApplyFilter()
    {
        string q = FilterBox.Text.Trim();
        TxtFilterPlaceholder.Visibility = string.IsNullOrEmpty(FilterBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        IEnumerable<ProjectCardModel> filtered = string.IsNullOrEmpty(q)
            ? _allProjects
            : _allProjects.Where(p =>
                p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (p.GitBranch?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                p.RuntimeProvider.Contains(q, StringComparison.OrdinalIgnoreCase));

        List<ProjectRowViewModel> rows = filtered.Select(p => new ProjectRowViewModel(p)).ToList();
        ProjectsList.ItemsSource = rows;

        if (rows.Count == 0)
        {
            ShowState("No Projects Found", string.IsNullOrEmpty(q)
                ? "No WSCTL or workspace projects were found under configured managed roots."
                : $"No projects match '{q}'.");
            DetailPane.Visibility = Visibility.Collapsed;
        }
        else
        {
            StateOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowState(string title, string body)
    {
        TxtStateTitle.Text = title;
        TxtStateBody.Text = body;
        StateOverlay.Visibility = Visibility.Visible;
    }

    private void InspectSelectedProject(ProjectCardModel proj)
    {
        if (_disposed) return;
        _selectedProject = proj;
        ScopedProjectId = proj.ProjectId;
        ProjectSelected?.Invoke(proj);
        if (PropagateSelectionToSharedContext)
            _workspaceContext.SelectProject(proj.ProjectId);

        _telemetry.Emit(
            "ProjectsSurfaceControl",
            TelemetryCategory.EssentialDiagnostics,
            DiagnosticSeverity.Info,
            "projects.select",
            "ok",
            metadata: new Dictionary<string, string>
            {
                ["project"] = proj.ProjectId,
                ["runtime"] = proj.RuntimeProvider
            });

        TxtDetailHeader.Text = $"{proj.DisplayName} [{proj.Category} · {proj.RegistrationStatus}]";
        TxtDetailRoot.Text = $"Root: {proj.RootPath}";
        TxtDetailRepo.Text = string.IsNullOrWhiteSpace(proj.GitBranch)
            ? "Git: probing live status..."
            : $"Git: {proj.GitBranch}{(proj.IsWorktree ? " (worktree)" : "")} · probing live status...";
        TxtDetailRuntime.Text = $"Runtime ({proj.RuntimeProvider}): {proj.RuntimeSummary}";
        TxtDetailUtavo.Visibility = Visibility.Collapsed;
        BtnRetryInspect.Visibility = Visibility.Collapsed;
        TxtDetailActions.Text = proj.DeclaredActions.Count == 0
            ? "Declared actions: none"
            : $"Declared actions: {string.Join(", ", proj.DeclaredActions.Take(6))}";

        DocsChipsPanel.Children.Clear();
        foreach (string docPath in proj.DocPaths.Take(5))
        {
            string name = Path.GetFileName(docPath);
            var chip = new Button
            {
                Content = name,
                ToolTip = docPath,
                Padding = new Thickness(6, 2, 6, 2),
                FontSize = 10,
                Margin = new Thickness(0, 2, 4, 2)
            };
            chip.Click += (_, _) => OpenInFilesRequested?.Invoke(Path.GetDirectoryName(docPath) ?? proj.RootPath);
            DocsChipsPanel.Children.Add(chip);
        }

        DetailPane.Visibility = Visibility.Visible;

        // F-04: Dedicated inspection gate so live probe never cancels LoadContextAsync.
        AsyncRequestTicket ticket = _inspectGate.Begin(TimeSpan.FromSeconds(10));
        long gen = ticket.Generation;
        string rootPath = proj.RootPath;

        _ = Task.Run(async () =>
        {
            try
            {
                using (ticket)
                {
                    if (ticket.Token.IsCancellationRequested || _disposed) return;
                    ProjectLiveInspectionResult result =
                        await _workspaceContext.InspectProjectLiveDetailedAsync(rootPath, includeEnvStatus: false, ticket.Token).ConfigureAwait(false);
                    if (ticket.Token.IsCancellationRequested || _disposed) return;

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_disposed || !_inspectGate.IsCurrent(gen) || !string.Equals(_selectedProject?.RootPath, rootPath, StringComparison.OrdinalIgnoreCase))
                            return;

                        ApplyLiveInspectionResult(proj, result);
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || !_inspectGate.IsCurrent(gen) || !string.Equals(_selectedProject?.RootPath, rootPath, StringComparison.OrdinalIgnoreCase))
                        return;
                    TxtDetailRepo.Text = $"Inspection failed: {ex.Message}";
                    BtnRetryInspect.Visibility = Visibility.Visible;
                });
            }
        });
    }

    private void ApplyLiveInspectionResult(ProjectCardModel proj, ProjectLiveInspectionResult result)
    {
        bool anyFailure = false;

        // Path availability + WSCTL registration
        if (result.PathAvailability.Status != ProviderProbeStatus.Healthy)
        {
            TxtDetailRoot.Text = $"Root: {proj.RootPath} (Unavailable: {result.PathAvailability.ErrorMessage ?? "missing"})";
            anyFailure = true;
        }
        else
        {
            string regSuffix = result.WsctlRegistration.Status == ProviderProbeStatus.Healthy && !string.IsNullOrWhiteSpace(result.WsctlRegistration.Value)
                ? $" · WSCTL: {result.WsctlRegistration.Value}"
                : (result.WsctlRegistration.IsStaleFallback ? $" · WSCTL: {result.WsctlRegistration.LastKnownValue} (stale)" : string.Empty);
            TxtDetailRoot.Text = $"Root: {proj.RootPath}{regSuffix}";
        }

        // Git probe (independent)
        if (result.Git.Status == ProviderProbeStatus.Healthy && result.Git.Value is { } git)
        {
            int changeCount = git.StagedCount + git.ModifiedCount + git.UntrackedCount + git.ConflictCount;
            TxtDetailRepo.Text = git.IsGitRepository
                ? $"Git: {git.BranchName ?? "detached"} · {(changeCount > 0 ? $"dirty ({changeCount} changes)" : "clean")}{(git.LastCommitSummary is not null ? $" · {git.LastCommitSummary}" : "")}"
                : "Git: not a repository";
        }
        else if (result.Git.IsStaleFallback && result.Git.LastKnownValue is { } staleGit)
        {
            TxtDetailRepo.Text = $"Git (stale): {staleGit.BranchName ?? "detached"} · probe error: {result.Git.ErrorMessage}";
            anyFailure = true;
        }
        else
        {
            TxtDetailRepo.Text = $"Git: {result.Git.Status} ({result.Git.ErrorMessage ?? "unavailable"})";
            anyFailure = true;
        }

        // ULVO probe (independent)
        if (result.Ulvo.Status == ProviderProbeStatus.Healthy && result.Ulvo.Value is { } ulvo)
        {
            TxtDetailRuntime.Text = ulvo.HasConnector
                ? $"ULVO Runtime: {ulvo.PythonVersion ?? ulvo.EnvironmentMode ?? "bound"} · {ulvo.ComplianceVerdict ?? "verified"} ({ulvo.ManifestName ?? "connector"})"
                : $"ULVO: no connector manifest ({ulvo.EnvironmentMode ?? "unregistered"})";
        }
        else if (result.Ulvo.IsStaleFallback && result.Ulvo.LastKnownValue is { } staleUlvo)
        {
            TxtDetailRuntime.Text = $"ULVO (stale): {staleUlvo.PythonVersion ?? staleUlvo.EnvironmentMode ?? "cached"} · probe error: {result.Ulvo.ErrorMessage}";
            anyFailure = true;
        }
        else
        {
            TxtDetailRuntime.Text = $"ULVO: {result.Ulvo.Status} ({result.Ulvo.ErrorMessage ?? "unavailable"})";
            anyFailure = true;
        }

        // UTAVO probe (independent)
        if (result.Utavo.Status == ProviderProbeStatus.Healthy && result.Utavo.Value is { } utavo)
        {
            TxtDetailUtavo.Text = $"UTAVO: {utavo.Version ?? "available"}";
            TxtDetailUtavo.Visibility = Visibility.Visible;
        }
        else if (result.Utavo.Status != ProviderProbeStatus.Healthy)
        {
            TxtDetailUtavo.Text = result.Utavo.IsStaleFallback && result.Utavo.LastKnownValue is { } staleUtavo
                ? $"UTAVO (stale): {staleUtavo.Version ?? "cached"} · {result.Utavo.ErrorMessage}"
                : $"UTAVO: {result.Utavo.Status} ({result.Utavo.ErrorMessage ?? "unavailable"})";
            TxtDetailUtavo.Visibility = Visibility.Visible;
            anyFailure = true;
        }

        BtnRetryInspect.Visibility = anyFailure ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = LoadContextAsync(forceRefresh: false);
    private void OnRebuildIndexClick(object sender, RoutedEventArgs e) => _ = LoadContextAsync(forceRefresh: true);
    private void OnRetryInspectClick(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null)
            InspectSelectedProject(_selectedProject);
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && ProjectsList.Items.Count > 0)
        {
            ProjectsList.SelectedIndex = 0;
            ProjectsList.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && ProjectsList.Items.Count > 0)
        {
            ProjectsList.SelectedIndex = 0;
            if (_selectedProject is not null && Directory.Exists(_selectedProject.RootPath))
                NavigateShellRequested?.Invoke(_selectedProject.RootPath);
            e.Handled = true;
        }
    }

    private void OnProjectSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProjectsList.SelectedItem is ProjectRowViewModel row)
            InspectSelectedProject(row.Model);
    }

    private void OnProjectDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_selectedProject is not null && Directory.Exists(_selectedProject.RootPath))
            NavigateShellRequested?.Invoke(_selectedProject.RootPath);
    }

    private void OnProjectsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _selectedProject is not null && Directory.Exists(_selectedProject.RootPath))
        {
            NavigateShellRequested?.Invoke(_selectedProject.RootPath);
            e.Handled = true;
        }
    }

    private void OnOpenInFilesClick(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null)
            OpenInFilesRequested?.Invoke(_selectedProject.RootPath);
    }

    private void OnCdShellClick(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null)
            NavigateShellRequested?.Invoke(_selectedProject.RootPath);
    }

    private void OnOpenTerminalClick(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null)
            OpenTerminalHereRequested?.Invoke(_selectedProject.RootPath);
    }

    private void OnOpenEditorClick(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null)
            OpenProjectInEditorRequested?.Invoke(_selectedProject.RootPath);
    }

    private void OnAskAssistantClick(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null)
            AskAssistantRequested?.Invoke($"What runtime and actions are configured for {_selectedProject.DisplayName}?", _selectedProject.RootPath);
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (_selectedProject is not null)
            CopyTextRequested?.Invoke(_selectedProject.RootPath);
    }
}
