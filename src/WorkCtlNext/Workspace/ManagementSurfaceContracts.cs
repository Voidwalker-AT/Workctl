using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Workspace;

public enum SurfaceHostKind
{
    Drawer = 0,
    Pane = 1
}

public enum SurfaceClipboardMode
{
    None = 0,
    Copy = 1,
    Cut = 2
}

public enum ProjectAuthorityState
{
    NotLoaded = 0,
    Loading = 1,
    Ready = 2,
    Stale = 3,
    Failed = 4
}

public enum ProviderProbeStatus
{
    Healthy = 0,
    Unavailable = 1,
    Failed = 2,
    TimedOut = 3
}

public sealed record ProviderProbeResult<T>(
    string ProviderName,
    ProviderProbeStatus Status,
    T? Value,
    string? ErrorMessage,
    DateTimeOffset CheckedUtc,
    T? LastKnownValue = default,
    DateTimeOffset? LastKnownUtc = null)
{
    public bool IsStaleFallback =>
        Status is ProviderProbeStatus.Failed or ProviderProbeStatus.TimedOut && LastKnownValue is not null;
}

public sealed record ProjectLiveInspectionResult(
    string RootPath,
    ProviderProbeResult<string> WsctlRegistration,
    ProviderProbeResult<bool> PathAvailability,
    ProviderProbeResult<GitRepositorySnapshot> Git,
    ProviderProbeResult<UlvoProjectInspection> Ulvo,
    ProviderProbeResult<UtavoStatusResult> Utavo);

public interface IManagementSurfaceContent
{
    string SurfaceId { get; }
    string Title { get; }
    string CategoryBadge { get; }
    string AccentBrushKey { get; }
    ShortcutScope Scope { get; }
    Task RefreshAsync(CancellationToken cancellationToken = default);
    void Deactivate();
}

public interface ISurfaceHost
{
    string HostId { get; }
    SurfaceHostKind HostKind { get; }
    void UpdateStatus(string message);
    void CloseHost();
}

public interface ISurfaceLifecycle
{
    AsyncRequestGate RequestGate { get; }
    void CancelPending();
}

public sealed record SurfaceActionTarget(
    string TargetPath,
    ProjectCardModel? ProjectContext,
    string SourceSurfaceId);

public interface ISurfaceAction
{
    string ActionId { get; }
    string Label { get; }
    string Category { get; }
    bool CanExecute(SurfaceActionTarget target);
    void Execute(SurfaceActionTarget target);
}

public sealed class SurfaceSelectionState
{
    public string CurrentDirectory { get; set; } = string.Empty;
    public List<string> SelectedPaths { get; } = [];
    public string? FocusedPath { get; set; }
    public List<string> ClipboardPaths { get; } = [];
    public SurfaceClipboardMode ClipboardMode { get; set; } = SurfaceClipboardMode.None;
    public string? SelectedProjectId { get; set; }

    public void SetClipboard(IEnumerable<string> paths, SurfaceClipboardMode mode)
    {
        ClipboardPaths.Clear();
        ClipboardPaths.AddRange(paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase));
        ClipboardMode = ClipboardPaths.Count > 0 ? mode : SurfaceClipboardMode.None;
    }

    public void ClearClipboard()
    {
        ClipboardPaths.Clear();
        ClipboardMode = SurfaceClipboardMode.None;
    }
}

public sealed record ProjectCardModel(
    string ProjectId,
    string DisplayName,
    string RootPath,
    string Category,
    string RegistrationStatus,
    string Freshness,
    string? GitBranch,
    bool GitIsDirty,
    bool IsWorktree,
    string RuntimeProvider,
    string RuntimeSummary,
    IReadOnlyList<string> DeclaredActions,
    IReadOnlyList<string> DocPaths,
    bool HasUlvoConnector,
    string? ProviderNote = null);

public sealed record ProviderAvailabilitySummary(
    ProviderStatus WsctlStatus,
    string WsctlSummary,
    ProviderStatus UlvoStatus,
    string UlvoSummary,
    ProviderStatus UtavoStatus,
    string UtavoSummary);

public sealed record SharedProjectContext(
    ProjectCardModel? ActiveProject,
    IReadOnlyList<ProjectCardModel> Projects,
    ProviderAvailabilitySummary Providers,
    WorkspaceIndexState IndexState,
    DateTimeOffset? LastReconciledUtc,
    IReadOnlyList<string> UnavailableRoots,
    IReadOnlyList<string> Warnings,
    ProjectAuthorityState AuthorityState = ProjectAuthorityState.NotLoaded,
    string? AuthorityError = null)
{
    /// <summary>
    /// True only when authoritative project registration has been loaded (even if zero projects are registered).
    /// </summary>
    public bool IsAuthoritative => AuthorityState == ProjectAuthorityState.Ready;
}

public interface IWorkspaceContextProvider
{
    SharedProjectContext CurrentContext { get; }
    event EventHandler<SharedProjectContext>? ContextChanged;
    Task<SharedProjectContext> RefreshAsync(
        WorkspaceIntelligenceSettings? settings,
        string fallbackWorkspaceRoot,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);
    Task<SharedProjectContext> EnsureAuthorityReadyAsync(
        WorkspaceIntelligenceSettings? settings,
        string fallbackWorkspaceRoot,
        CancellationToken cancellationToken = default);
    void SelectProject(string? projectId);
    ProjectCardModel? ResolveProjectForPath(string? path);
}
