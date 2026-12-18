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

/// <summary>
/// Canonical WorkCtl product identity and primary window title formatter.
/// Prevents shell executable paths (e.g. pwsh.exe) from polluting the primary window title
/// while preserving clean project/workspace context and keeping shell runtime details in tooltips.
/// </summary>
public static class WorkstationIdentityFormatter
{
    public const string ProductName = "WorkCtl";
    public const string ProductDescription = "Intelligent Developer Workstation";

    private static readonly HashSet<string> DefaultGenericWorkspaceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Terminal", "Workspace", "Workspace 1", "Default", "Shell"
    };

    public static string FormatWindowTitle(
        string? assignedProjectDisplayName,
        string? workspaceDisplayName,
        bool isCustomOrAssignedWorkspace = false)
    {
        if (!string.IsNullOrWhiteSpace(assignedProjectDisplayName))
            return $"{assignedProjectDisplayName.Trim()} \u2014 {ProductName}";

        if (!string.IsNullOrWhiteSpace(workspaceDisplayName))
        {
            string wsTrimmed = workspaceDisplayName.Trim();
            bool looksLikeExecutablePath =
                wsTrimmed.Contains('\\') ||
                wsTrimmed.Contains('/') ||
                wsTrimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

            if (!looksLikeExecutablePath &&
                (isCustomOrAssignedWorkspace || !DefaultGenericWorkspaceNames.Contains(wsTrimmed)))
            {
                return $"{wsTrimmed} \u2014 {ProductName}";
            }
        }

        return ProductName;
    }

    public static string FormatShellDetailsTooltip(
        string? shellLabel,
        string? shellExecutable,
        string? workingDirectory,
        string? projectDisplayName = null)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(shellLabel))
            parts.Add($"Shell: {shellLabel.Trim()}");
        if (!string.IsNullOrWhiteSpace(shellExecutable))
            parts.Add($"Executable: {shellExecutable.Trim()}");
        if (!string.IsNullOrWhiteSpace(workingDirectory))
            parts.Add($"CWD: {workingDirectory.Trim()}");
        if (!string.IsNullOrWhiteSpace(projectDisplayName))
            parts.Add($"Project: {projectDisplayName.Trim()}");
        return parts.Count > 0 ? string.Join(" Â· ", parts) : ProductName;
    }
}

public enum GuideContextKind
{
    Unassigned,
    AssignedProject,
    Ambiguous
}

public sealed record GuideContextResolution(
    GuideContextKind Kind,
    ProjectCardModel? Project,
    IReadOnlyList<ProjectCardModel> AmbiguousMatches,
    string HeaderContextText,
    string SubtitleText,
    string? ActiveRuntimeFamily);

/// <summary>
/// Resolves authoritative Unified Command Guide context strictly from the active workspace
/// and active terminal session CWD. Never falls back to the first registered project in WSCTL
/// or unrelated global metadata.
/// </summary>
public static class GuideContextResolver
{
    public static GuideContextResolution Resolve(
        string? activeWorkspaceProjectId,
        string? activeWorkspaceProjectRoot,
        string? activeTerminalCwd,
        IReadOnlyList<ProjectCardModel>? knownProjects)
    {
        IReadOnlyList<ProjectCardModel> projects = knownProjects ?? [];

        // 1. Explicit active workspace project assignment (by ProjectId or ProjectRootPath)
        if (!string.IsNullOrWhiteSpace(activeWorkspaceProjectId))
        {
            ProjectCardModel? exact = projects.FirstOrDefault(p =>
                string.Equals(p.ProjectId, activeWorkspaceProjectId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return BuildAssigned(exact);
        }

        if (!string.IsNullOrWhiteSpace(activeWorkspaceProjectRoot))
        {
            string normWsRoot = NormalizePath(activeWorkspaceProjectRoot);
            List<ProjectCardModel> rootMatches = projects
                .Where(p => !string.IsNullOrWhiteSpace(p.RootPath) &&
                            string.Equals(NormalizePath(p.RootPath), normWsRoot, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (rootMatches.Count == 1)
                return BuildAssigned(rootMatches[0]);
            if (rootMatches.Count > 1)
                return BuildAmbiguous(rootMatches);
        }

        // 2. Active terminal session CWD inside a verified project root (longest-prefix match; surface ambiguity if tied)
        if (!string.IsNullOrWhiteSpace(activeTerminalCwd) && projects.Count > 0)
        {
            string normCwd = NormalizePath(activeTerminalCwd);
            int bestLen = -1;
            var bestMatches = new List<ProjectCardModel>();

            foreach (ProjectCardModel p in projects)
            {
                if (string.IsNullOrWhiteSpace(p.RootPath))
                    continue;
                string normRoot = NormalizePath(p.RootPath);
                if (normRoot.Length == 0)
                    continue;

                bool isMatch = string.Equals(normCwd, normRoot, StringComparison.OrdinalIgnoreCase) ||
                               normCwd.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (!isMatch)
                    continue;

                if (normRoot.Length > bestLen)
                {
                    bestLen = normRoot.Length;
                    bestMatches.Clear();
                    bestMatches.Add(p);
                }
                else if (normRoot.Length == bestLen &&
                         !bestMatches.Any(m => string.Equals(m.ProjectId, p.ProjectId, StringComparison.OrdinalIgnoreCase)))
                {
                    bestMatches.Add(p);
                }
            }

            if (bestMatches.Count == 1)
                return BuildAssigned(bestMatches[0]);
            if (bestMatches.Count > 1)
                return BuildAmbiguous(bestMatches);
        }

        // 3. Unassigned: NEVER fall back to projects.FirstOrDefault()
        return new GuideContextResolution(
            Kind: GuideContextKind.Unassigned,
            Project: null,
            AmbiguousMatches: [],
            HeaderContextText: "General command guide",
            SubtitleText: "General command guide Â· No project assigned â€” verified local commands (select to copy or safely insert, no Enter).",
            ActiveRuntimeFamily: null);
    }

    private static GuideContextResolution BuildAssigned(ProjectCardModel project)
    {
        string? runtime = string.IsNullOrWhiteSpace(project.RuntimeProvider) ||
                          project.RuntimeProvider.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                          project.RuntimeProvider.Equals("unknown", StringComparison.OrdinalIgnoreCase)
            ? null
            : project.RuntimeProvider.Trim();

        string runtimeSuffix = runtime is not null ? $" ({runtime})" : string.Empty;
        return new GuideContextResolution(
            Kind: GuideContextKind.AssignedProject,
            Project: project,
            AmbiguousMatches: [],
            HeaderContextText: project.DisplayName,
            SubtitleText: $"Verified local commands Â· Active project: {project.DisplayName}{runtimeSuffix} â€” select to copy or safely insert (no Enter).",
            ActiveRuntimeFamily: runtime);
    }

    private static GuideContextResolution BuildAmbiguous(List<ProjectCardModel> matches)
    {
        string names = string.Join(", ", matches.Take(3).Select(m => m.DisplayName));
        return new GuideContextResolution(
            Kind: GuideContextKind.Ambiguous,
            Project: null,
            AmbiguousMatches: matches,
            HeaderContextText: "Ambiguous project context",
            SubtitleText: $"General command guide Â· Ambiguous project context ({names}) â€” assign a project explicitly to scope project actions.",
            ActiveRuntimeFamily: null);
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd('\\', '/');
        }
    }
}
