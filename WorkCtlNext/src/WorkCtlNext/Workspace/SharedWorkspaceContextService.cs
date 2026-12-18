using WorkCtlNext.Core;
using WorkCtlNext.Observability;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Workspace;

/// <summary>
/// Unified, thread-safe workspace & project context provider shared across
/// Files Explorer, Projects & Runtimes, Terminal, Assistant, and Guide.
/// Reuses WorkspaceKnowledgeService's warm derived index instead of rescanning
/// on every surface open, while delegating authoritative runtime/repo/action
/// checks to ULVO, WSCTL, UTAVO, and GitProvider.
/// </summary>
public sealed class SharedWorkspaceContextService : IWorkspaceContextProvider, IDisposable
{
    private readonly WorkspaceKnowledgeService _knowledgeService;
    private readonly WsctlProvider _wsctlProvider;
    private readonly UlvoProvider _ulvoProvider;
    private readonly UtavoProvider _utavoProvider;
    private readonly GitProvider _gitProvider;
    private readonly WorkCtlTelemetryLogger? _telemetry;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Dictionary<string, (GitRepositorySnapshot Snap, DateTimeOffset CheckedUtc)> _lastGitByRoot = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (UlvoProjectInspection Insp, DateTimeOffset CheckedUtc)> _lastUlvoByRoot = new(StringComparer.OrdinalIgnoreCase);
    private (UtavoStatusResult Status, DateTimeOffset CheckedUtc)? _lastUtavoStatus;

    private SharedProjectContext _currentContext;
    private WorkspaceIndexSnapshot? _lastIndexSnapshot;
    private IReadOnlyList<ProjectSummary>? _lastWsctlProjects;
    private ProviderStatus _lastWsctlStatus = ProviderStatus.Unavailable;
    private WorkspaceWatcherService? _watcher;

    public SharedWorkspaceContextService(
        WorkspaceKnowledgeService knowledgeService,
        WsctlProvider wsctlProvider,
        UlvoProvider ulvoProvider,
        UtavoProvider utavoProvider,
        GitProvider gitProvider,
        WorkCtlTelemetryLogger? telemetry = null)
    {
        _knowledgeService = knowledgeService ?? throw new ArgumentNullException(nameof(knowledgeService));
        _wsctlProvider = wsctlProvider ?? throw new ArgumentNullException(nameof(wsctlProvider));
        _ulvoProvider = ulvoProvider ?? throw new ArgumentNullException(nameof(ulvoProvider));
        _utavoProvider = utavoProvider ?? throw new ArgumentNullException(nameof(utavoProvider));
        _gitProvider = gitProvider ?? throw new ArgumentNullException(nameof(gitProvider));
        _telemetry = telemetry;

        _currentContext = new SharedProjectContext(
            ActiveProject: null,
            Projects: [],
            Providers: new ProviderAvailabilitySummary(
                ProviderStatus.Unavailable, "WSCTL pending",
                ProviderStatus.Unavailable, "ULVO pending",
                ProviderStatus.Unavailable, "UTAVO pending"),
            IndexState: WorkspaceIndexState.InitialDiscovery,
            LastReconciledUtc: null,
            UnavailableRoots: [],
            Warnings: [],
            AuthorityState: ProjectAuthorityState.NotLoaded,
            AuthorityError: null);
    }

    public SharedProjectContext CurrentContext
    {
        get { lock (_gate) return _currentContext; }
    }

    public WorkspaceIndexSnapshot? LastIndexSnapshot
    {
        get { lock (_gate) return _lastIndexSnapshot; }
    }

    public event EventHandler<SharedProjectContext>? ContextChanged;
    public event Action<IReadOnlyList<string>>? ChangedPathsObserved;

    public void AttachWatcher(WorkspaceWatcherService watcher)
    {
        if (_watcher is not null)
        {
            _watcher.SnapshotUpdated -= OnWatcherSnapshotUpdated;
            _watcher.PathsChanged -= OnWatcherPathsChanged;
        }
        _watcher = watcher;
        _watcher.SnapshotUpdated += OnWatcherSnapshotUpdated;
        _watcher.PathsChanged += OnWatcherPathsChanged;
    }

    private void OnWatcherPathsChanged(IReadOnlyList<string> changedPaths)
    {
        if (changedPaths.Count > 0)
            ChangedPathsObserved?.Invoke(changedPaths);
    }

    private void OnWatcherSnapshotUpdated(WorkspaceIndexSnapshot snapshot)
    {
        SharedProjectContext updated;
        lock (_gate)
        {
            _lastIndexSnapshot = snapshot;
            // F-05: Preserve last-known authoritative WSCTL registration data across watcher updates
            // and never promote NotLoaded/Failed authority to Ready.
            List<ProjectCardModel> merged = MergeProjects(snapshot, existingWsctl: _lastWsctlProjects);
            ProjectCardModel? active = _currentContext.ActiveProject is null
                ? null
                : merged.FirstOrDefault(p => string.Equals(p.ProjectId, _currentContext.ActiveProject.ProjectId, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(p.RootPath, _currentContext.ActiveProject.RootPath, StringComparison.OrdinalIgnoreCase));
            updated = _currentContext with
            {
                ActiveProject = active,
                Projects = merged,
                IndexState = snapshot.State,
                LastReconciledUtc = snapshot.LastReconciledUtc
            };
            _currentContext = updated;
        }
        ContextChanged?.Invoke(this, updated);
    }

    public async Task<SharedProjectContext> EnsureAuthorityReadyAsync(
        WorkspaceIntelligenceSettings? settings,
        string fallbackWorkspaceRoot,
        CancellationToken cancellationToken = default)
    {
        SharedProjectContext snap = CurrentContext;
        if (snap.AuthorityState == ProjectAuthorityState.Ready)
            return snap;

        return await RefreshAsync(settings, fallbackWorkspaceRoot, forceRefresh: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SharedProjectContext> RefreshAsync(
        WorkspaceIntelligenceSettings? settings,
        string fallbackWorkspaceRoot,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SharedProjectContext loadingCtx;
            bool hadAuthoritativeBefore;
            lock (_gate)
            {
                hadAuthoritativeBefore = _currentContext.AuthorityState is ProjectAuthorityState.Ready or ProjectAuthorityState.Stale
                                         && _lastWsctlStatus == ProviderStatus.Available;
                loadingCtx = _currentContext with
                {
                    AuthorityState = hadAuthoritativeBefore ? ProjectAuthorityState.Stale : ProjectAuthorityState.Loading,
                    AuthorityError = null
                };
                _currentContext = loadingCtx;
            }
            ContextChanged?.Invoke(this, loadingCtx);

            Task<WorkspaceSnapshotResult> indexTask = Task.Run(() =>
                _knowledgeService.GetOrReconcileSnapshot(
                    settings,
                    fallbackWorkspaceRoot: fallbackWorkspaceRoot,
                    forceRefresh: forceRefresh,
                    cancellationToken: cancellationToken),
                cancellationToken);

            Task<WsctlProjectsResult> wsctlTask = SafeGetWsctlAsync(cancellationToken);
            Task<UlvoStatusSummary> ulvoTask = SafeGetUlvoAsync(cancellationToken);
            Task<UtavoStatusResult> utavoTask = SafeGetUtavoAsync(cancellationToken);

            await Task.WhenAll(indexTask, wsctlTask, ulvoTask, utavoTask).ConfigureAwait(false);

            WorkspaceSnapshotResult idxRes = await indexTask.ConfigureAwait(false);
            WsctlProjectsResult wsRes = await wsctlTask.ConfigureAwait(false);
            UlvoStatusSummary ulvoRes = await ulvoTask.ConfigureAwait(false);
            UtavoStatusResult utavoRes = await utavoTask.ConfigureAwait(false);

            ProjectAuthorityState authorityState;
            string? authorityError = null;
            IReadOnlyList<ProjectSummary>? effectiveWsctlProjects;

            if (wsRes.Status == ProviderStatus.Available)
            {
                // Empty authoritative registry is Ready (0 projects), distinct from unavailable/failed.
                authorityState = ProjectAuthorityState.Ready;
                effectiveWsctlProjects = wsRes.Projects;
            }
            else
            {
                authorityError = wsRes.Error?.Message ?? $"WSCTL project authority unavailable ({wsRes.Status}).";
                lock (_gate)
                {
                    if (_lastWsctlProjects is not null && _lastWsctlStatus == ProviderStatus.Available)
                    {
                        authorityState = ProjectAuthorityState.Stale;
                        effectiveWsctlProjects = _lastWsctlProjects;
                    }
                    else
                    {
                        authorityState = ProjectAuthorityState.Failed;
                        effectiveWsctlProjects = null;
                    }
                }
            }

            var providers = new ProviderAvailabilitySummary(
                WsctlStatus: wsRes.Status,
                WsctlSummary: wsRes.Status == ProviderStatus.Available
                    ? $"WSCTL {wsRes.Projects.Count} projects"
                    : $"WSCTL {wsRes.Status}",
                UlvoStatus: ulvoRes.Status,
                UlvoSummary: ulvoRes.Status == ProviderStatus.Available
                    ? $"ULVO {ulvoRes.Version ?? "ok"}"
                    : $"ULVO {ulvoRes.Status}",
                UtavoStatus: utavoRes.Status,
                UtavoSummary: utavoRes.Status == ProviderStatus.Available
                    ? $"UTAVO {utavoRes.Version ?? "ok"}"
                    : $"UTAVO {utavoRes.Status}");

            List<ProjectCardModel> cards = MergeProjects(idxRes.Snapshot, effectiveWsctlProjects);

            SharedProjectContext next;
            lock (_gate)
            {
                _lastIndexSnapshot = idxRes.Snapshot;
                if (wsRes.Status == ProviderStatus.Available)
                {
                    _lastWsctlProjects = wsRes.Projects;
                    _lastWsctlStatus = ProviderStatus.Available;
                }

                // Never fall back to cards.FirstOrDefault() when no project is assigned;
                // unassigned sessions must remain null rather than inheriting an unrelated registered project.
                ProjectCardModel? active = _currentContext.ActiveProject is null
                    ? null
                    : cards.FirstOrDefault(p =>
                        string.Equals(p.ProjectId, _currentContext.ActiveProject.ProjectId, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.RootPath, _currentContext.ActiveProject.RootPath, StringComparison.OrdinalIgnoreCase));

                next = new SharedProjectContext(
                    ActiveProject: active,
                    Projects: cards,
                    Providers: providers,
                    IndexState: idxRes.Snapshot.State,
                    LastReconciledUtc: idxRes.Snapshot.LastReconciledUtc,
                    UnavailableRoots: idxRes.UnavailableRoots,
                    Warnings: idxRes.Warnings,
                    AuthorityState: authorityState,
                    AuthorityError: authorityError);
                _currentContext = next;
            }

            _telemetry?.Emit(
                "SharedWorkspaceContextService",
                TelemetryCategory.EssentialDiagnostics,
                authorityState == ProjectAuthorityState.Ready ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
                "projects.context_refreshed",
                authorityState.ToString().ToLowerInvariant(),
                metadata: new Dictionary<string, string>
                {
                    ["source"] = idxRes.Source,
                    ["projects"] = cards.Count.ToString(),
                    ["authority"] = authorityState.ToString(),
                    ["wsctl"] = wsRes.Status.ToString(),
                    ["ulvo"] = ulvoRes.Status.ToString(),
                    ["utavo"] = utavoRes.Status.ToString()
                });

            ContextChanged?.Invoke(this, next);
            return next;
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (_currentContext.AuthorityState == ProjectAuthorityState.Loading)
                {
                    _currentContext = _currentContext with
                    {
                        AuthorityState = _lastWsctlStatus == ProviderStatus.Available
                            ? ProjectAuthorityState.Stale
                            : ProjectAuthorityState.NotLoaded
                    };
                }
            }
            throw;
        }
        catch (Exception ex)
        {
            SharedProjectContext failedCtx;
            lock (_gate)
            {
                failedCtx = _currentContext with
                {
                    AuthorityState = _lastWsctlStatus == ProviderStatus.Available
                        ? ProjectAuthorityState.Stale
                        : ProjectAuthorityState.Failed,
                    AuthorityError = ex.Message
                };
                _currentContext = failedCtx;
            }
            ContextChanged?.Invoke(this, failedCtx);
            return failedCtx;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public void SelectProject(string? projectId)
    {
        SharedProjectContext? updated = null;
        lock (_gate)
        {
            ProjectCardModel? match = string.IsNullOrWhiteSpace(projectId)
                ? null
                : _currentContext.Projects.FirstOrDefault(p =>
                    string.Equals(p.ProjectId, projectId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.DisplayName, projectId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                updated = _currentContext with { ActiveProject = match };
                _currentContext = updated;
            }
        }
        if (updated is not null)
            ContextChanged?.Invoke(this, updated);
    }

    public ProjectCardModel? ResolveProjectForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string norm = PathNormalizer.NormalizeForCompare(path);
        lock (_gate)
        {
            List<(ProjectCardModel Project, string Root)> matches = _currentContext.Projects
                .Where(p => !string.IsNullOrWhiteSpace(p.RootPath))
                .Select(p => (Project: p, Root: PathNormalizer.NormalizeForCompare(p.RootPath)))
                .Where(x => norm.Equals(x.Root, StringComparison.OrdinalIgnoreCase) ||
                            norm.StartsWith(x.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.Root.Length)
                .ToList();

            if (matches.Count == 0)
                return null;

            // Fail closed on ambiguous equal-length root matches instead of guessing FirstOrDefault().
            if (matches.Count > 1 && matches[0].Root.Length == matches[1].Root.Length)
                return null;

            return matches[0].Project;
        }
    }

    public async Task<(UlvoProjectInspection Ulvo, GitRepositorySnapshot Git)> InspectProjectLiveAsync(
        string projectPath,
        bool includeEnvStatus,
        CancellationToken cancellationToken = default)
    {
        ProjectLiveInspectionResult detailed = await InspectProjectLiveDetailedAsync(
            projectPath, includeEnvStatus, cancellationToken).ConfigureAwait(false);

        UlvoProjectInspection ulvo = detailed.Ulvo.Value
            ?? detailed.Ulvo.LastKnownValue
            ?? new UlvoProjectInspection(
                Status: detailed.Ulvo.Status == ProviderProbeStatus.TimedOut ? ProviderStatus.Timeout : ProviderStatus.Error,
                ProjectPath: projectPath,
                HasConnector: false,
                ManifestName: null,
                ComplianceVerdict: null,
                PythonVersion: null,
                PythonManager: null,
                EnvironmentMode: null,
                GpuRequired: null,
                GpuFramework: null,
                GpuCudaVersion: null,
                NativeManifests: [],
                Diagnostics: [],
                EnvStatusChecked: false,
                EnvStatus: null,
                DurationMs: 0,
                Error: new ErrorDetail("ULVO_PROBE_FAILED", detailed.Ulvo.ErrorMessage ?? "ULVO probe failed.", "ulvo"));

        GitRepositorySnapshot git = detailed.Git.Value
            ?? detailed.Git.LastKnownValue
            ?? new GitRepositorySnapshot(
                TargetPath: projectPath,
                IsGitRepository: false,
                RepoRoot: null,
                BranchName: null,
                UpstreamBranch: null,
                AheadCount: 0,
                BehindCount: 0,
                IsDetachedHead: false,
                StagedCount: 0,
                ModifiedCount: 0,
                UntrackedCount: 0,
                ConflictCount: 0,
                ChangedFiles: [],
                LastCommitSummary: null,
                ErrorMessage: detailed.Git.ErrorMessage,
                CapturedAtUtc: DateTimeOffset.UtcNow);

        return (ulvo, git);
    }

    /// <summary>
    /// F-03: Isolates each live inspection provider (WSCTL registration, filesystem path,
    /// Git status, ULVO inspection, UTAVO status) so a failure or timeout in one provider
    /// never aborts or blanks out the others, and preserves last-known stale results.
    /// </summary>
    public async Task<ProjectLiveInspectionResult> InspectProjectLiveDetailedAsync(
        string projectPath,
        bool includeEnvStatus,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string normalizedRoot = PathNormalizer.NormalizeDisplayPath(projectPath);

        // 1. WSCTL registration (synchronous from authoritative cache)
        ProviderProbeResult<string> wsctlProbe;
        lock (_gate)
        {
            ProjectCardModel? card = _currentContext.Projects.FirstOrDefault(p =>
                string.Equals(PathNormalizer.NormalizeForCompare(p.RootPath), PathNormalizer.NormalizeForCompare(normalizedRoot), StringComparison.OrdinalIgnoreCase));
            if (_currentContext.AuthorityState == ProjectAuthorityState.Ready)
            {
                string summary = card is not null
                    ? $"{card.RegistrationStatus} ({card.Category})"
                    : "Unregistered";
                wsctlProbe = new ProviderProbeResult<string>("WSCTL", ProviderProbeStatus.Healthy, summary, null, now);
            }
            else if (_currentContext.AuthorityState == ProjectAuthorityState.Stale)
            {
                string summary = card is not null ? $"{card.RegistrationStatus} (cached)" : "Unregistered (cached)";
                wsctlProbe = new ProviderProbeResult<string>("WSCTL", ProviderProbeStatus.Failed, null, _currentContext.AuthorityError ?? "WSCTL stale", now, summary, _currentContext.LastReconciledUtc);
            }
            else
            {
                wsctlProbe = new ProviderProbeResult<string>("WSCTL", ProviderProbeStatus.Unavailable, null, _currentContext.AuthorityError ?? $"Authority {_currentContext.AuthorityState}", now);
            }
        }

        // 2. Filesystem path availability
        ProviderProbeResult<bool> pathProbe;
        try
        {
            bool exists = !string.IsNullOrWhiteSpace(normalizedRoot) && Directory.Exists(normalizedRoot);
            pathProbe = exists
                ? new ProviderProbeResult<bool>("Path", ProviderProbeStatus.Healthy, true, null, now)
                : new ProviderProbeResult<bool>("Path", ProviderProbeStatus.Unavailable, false, "Project directory does not exist on disk.", now);
        }
        catch (Exception ex)
        {
            pathProbe = new ProviderProbeResult<bool>("Path", ProviderProbeStatus.Failed, false, ex.Message, now);
        }

        // 3, 4, 5: Independent concurrent probes with isolated exception handling
        Task<ProviderProbeResult<GitRepositorySnapshot>> gitTask = ProbeGitAsync(normalizedRoot, cancellationToken);
        Task<ProviderProbeResult<UlvoProjectInspection>> ulvoTask = ProbeUlvoAsync(normalizedRoot, includeEnvStatus, cancellationToken);
        Task<ProviderProbeResult<UtavoStatusResult>> utavoTask = ProbeUtavoAsync(cancellationToken);

        await Task.WhenAll(gitTask, ulvoTask, utavoTask).ConfigureAwait(false);

        return new ProjectLiveInspectionResult(
            RootPath: normalizedRoot,
            WsctlRegistration: wsctlProbe,
            PathAvailability: pathProbe,
            Git: await gitTask.ConfigureAwait(false),
            Ulvo: await ulvoTask.ConfigureAwait(false),
            Utavo: await utavoTask.ConfigureAwait(false));
    }

    private async Task<ProviderProbeResult<GitRepositorySnapshot>> ProbeGitAsync(string rootPath, CancellationToken ct)
    {
        DateTimeOffset checkedUtc = DateTimeOffset.UtcNow;
        (GitRepositorySnapshot Snap, DateTimeOffset CheckedUtc)? cached = null;
        lock (_gate)
        {
            if (_lastGitByRoot.TryGetValue(rootPath, out var found))
                cached = found;
        }

        try
        {
            GitRepositorySnapshot snap = await _gitProvider.GetStatusAsync(rootPath, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(snap.ErrorMessage) && !snap.IsGitRepository)
            {
                return new ProviderProbeResult<GitRepositorySnapshot>(
                    "Git", ProviderProbeStatus.Failed, snap, snap.ErrorMessage, checkedUtc, cached?.Snap, cached?.CheckedUtc);
            }
            lock (_gate) { _lastGitByRoot[rootPath] = (snap, checkedUtc); }
            return new ProviderProbeResult<GitRepositorySnapshot>("Git", ProviderProbeStatus.Healthy, snap, null, checkedUtc);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ProviderProbeResult<GitRepositorySnapshot>(
                "Git", ProviderProbeStatus.TimedOut, null, "Git probe cancelled or timed out.", checkedUtc, cached?.Snap, cached?.CheckedUtc);
        }
        catch (Exception ex)
        {
            return new ProviderProbeResult<GitRepositorySnapshot>(
                "Git", ProviderProbeStatus.Failed, null, ex.Message, checkedUtc, cached?.Snap, cached?.CheckedUtc);
        }
    }

    private async Task<ProviderProbeResult<UlvoProjectInspection>> ProbeUlvoAsync(string rootPath, bool includeEnvStatus, CancellationToken ct)
    {
        DateTimeOffset checkedUtc = DateTimeOffset.UtcNow;
        (UlvoProjectInspection Insp, DateTimeOffset CheckedUtc)? cached = null;
        lock (_gate)
        {
            if (_lastUlvoByRoot.TryGetValue(rootPath, out var found))
                cached = found;
        }

        try
        {
            UlvoProjectInspection insp = await _ulvoProvider.InspectProjectAsync(rootPath, includeEnvStatus, ct).ConfigureAwait(false);
            ProviderProbeStatus status = insp.Status switch
            {
                ProviderStatus.Available => ProviderProbeStatus.Healthy,
                ProviderStatus.Timeout => ProviderProbeStatus.TimedOut,
                ProviderStatus.Unavailable => ProviderProbeStatus.Unavailable,
                _ => ProviderProbeStatus.Failed
            };
            if (status == ProviderProbeStatus.Healthy)
            {
                lock (_gate) { _lastUlvoByRoot[rootPath] = (insp, checkedUtc); }
                return new ProviderProbeResult<UlvoProjectInspection>("ULVO", status, insp, null, checkedUtc);
            }
            return new ProviderProbeResult<UlvoProjectInspection>(
                "ULVO", status, insp, insp.Error?.Message ?? $"ULVO {insp.Status}", checkedUtc, cached?.Insp, cached?.CheckedUtc);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ProviderProbeResult<UlvoProjectInspection>(
                "ULVO", ProviderProbeStatus.TimedOut, null, "ULVO probe cancelled or timed out.", checkedUtc, cached?.Insp, cached?.CheckedUtc);
        }
        catch (Exception ex)
        {
            return new ProviderProbeResult<UlvoProjectInspection>(
                "ULVO", ProviderProbeStatus.Failed, null, ex.Message, checkedUtc, cached?.Insp, cached?.CheckedUtc);
        }
    }

    private async Task<ProviderProbeResult<UtavoStatusResult>> ProbeUtavoAsync(CancellationToken ct)
    {
        DateTimeOffset checkedUtc = DateTimeOffset.UtcNow;
        (UtavoStatusResult Status, DateTimeOffset CheckedUtc)? cached;
        lock (_gate) { cached = _lastUtavoStatus; }

        try
        {
            UtavoStatusResult res = await _utavoProvider.GetStatusAsync(ct).ConfigureAwait(false);
            ProviderProbeStatus status = res.Status switch
            {
                ProviderStatus.Available => ProviderProbeStatus.Healthy,
                ProviderStatus.Timeout => ProviderProbeStatus.TimedOut,
                ProviderStatus.Unavailable => ProviderProbeStatus.Unavailable,
                _ => ProviderProbeStatus.Failed
            };
            if (status == ProviderProbeStatus.Healthy)
            {
                lock (_gate) { _lastUtavoStatus = (res, checkedUtc); }
                return new ProviderProbeResult<UtavoStatusResult>("UTAVO", status, res, null, checkedUtc);
            }
            return new ProviderProbeResult<UtavoStatusResult>(
                "UTAVO", status, res, res.ErrorMessage ?? $"UTAVO {res.Status}", checkedUtc, cached?.Status, cached?.CheckedUtc);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ProviderProbeResult<UtavoStatusResult>(
                "UTAVO", ProviderProbeStatus.TimedOut, null, "UTAVO probe cancelled or timed out.", checkedUtc, cached?.Status, cached?.CheckedUtc);
        }
        catch (Exception ex)
        {
            return new ProviderProbeResult<UtavoStatusResult>(
                "UTAVO", ProviderProbeStatus.Failed, null, ex.Message, checkedUtc, cached?.Status, cached?.CheckedUtc);
        }
    }

    private static List<ProjectCardModel> MergeProjects(
        WorkspaceIndexSnapshot snapshot,
        IReadOnlyList<ProjectSummary>? existingWsctl)
    {
        var byRoot = new Dictionary<string, ProjectCardModel>(StringComparer.OrdinalIgnoreCase);

        foreach (WorkspaceKnowledgeRecord proj in snapshot.Records.Where(r => r.EntityType == WorkspaceEntityType.Project))
        {
            string root = PathNormalizer.NormalizeDisplayPath(proj.Path);
            if (string.IsNullOrWhiteSpace(root)) continue;

            WorkspaceKnowledgeRecord? repo = snapshot.Records.FirstOrDefault(r =>
                (r.EntityType == WorkspaceEntityType.Repository || r.EntityType == WorkspaceEntityType.Worktree) &&
                string.Equals(r.ProjectId, proj.ProjectId, StringComparison.OrdinalIgnoreCase));

            WorkspaceKnowledgeRecord? runtime = snapshot.Records.FirstOrDefault(r =>
                r.EntityType == WorkspaceEntityType.RuntimeBinding &&
                string.Equals(r.ProjectId, proj.ProjectId, StringComparison.OrdinalIgnoreCase));

            List<string> actions = snapshot.Records
                .Where(r => r.EntityType == WorkspaceEntityType.RegisteredAction &&
                            string.Equals(r.ProjectId, proj.ProjectId, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.DisplayName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<string> docs = snapshot.Records
                .Where(r => r.EntityType == WorkspaceEntityType.DocumentationSection &&
                            string.Equals(r.ProjectId, proj.ProjectId, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList();

            string category = proj.Metadata?.GetValueOrDefault("category") ?? "workspace";
            byRoot[root] = new ProjectCardModel(
                ProjectId: proj.ProjectId ?? proj.DisplayName,
                DisplayName: proj.DisplayName,
                RootPath: root,
                Category: category,
                RegistrationStatus: proj.RegistrationStatus.ToString(),
                Freshness: proj.Freshness.ToString(),
                GitBranch: repo?.SourceRevision,
                GitIsDirty: false,
                IsWorktree: repo?.EntityType == WorkspaceEntityType.Worktree,
                RuntimeProvider: runtime?.Provider ?? "none",
                RuntimeSummary: runtime?.Summary ?? "No .ulvo/manifest.toml detected",
                DeclaredActions: actions,
                DocPaths: docs,
                HasUlvoConnector: runtime is not null);
        }

        if (existingWsctl is not null)
        {
            foreach (ProjectSummary ws in existingWsctl)
            {
                string root = PathNormalizer.NormalizeDisplayPath(ws.FullPath);
                if (string.IsNullOrWhiteSpace(root)) continue;
                if (byRoot.TryGetValue(root, out ProjectCardModel? existing))
                {
                    byRoot[root] = existing with
                    {
                        Category = string.IsNullOrWhiteSpace(ws.Category) ? existing.Category : ws.Category,
                        RegistrationStatus = "Registered",
                        ProviderNote = ws.Status
                    };
                }
                else
                {
                    byRoot[root] = new ProjectCardModel(
                        ProjectId: ws.Name,
                        DisplayName: ws.Name,
                        RootPath: root,
                        Category: string.IsNullOrWhiteSpace(ws.Category) ? "wsctl" : ws.Category,
                        RegistrationStatus: "Registered",
                        Freshness: "Fresh",
                        GitBranch: null,
                        GitIsDirty: false,
                        IsWorktree: false,
                        RuntimeProvider: "none",
                        RuntimeSummary: "Not yet indexed",
                        DeclaredActions: [],
                        DocPaths: [],
                        HasUlvoConnector: false,
                        ProviderNote: ws.Status);
                }
            }
        }

        return byRoot.Values
            .OrderByDescending(p => string.Equals(p.RegistrationStatus, "Registered", StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<WsctlProjectsResult> SafeGetWsctlAsync(CancellationToken ct)
    {
        try { return await _wsctlProvider.GetProjectsAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WsctlProjectsResult(ProviderStatus.Error, "wsctl_cli_no_write", 0, [], Error: new ErrorDetail("WSCTL_EXCEPTION", ex.Message, "wsctl"));
        }
    }

    private async Task<UlvoStatusSummary> SafeGetUlvoAsync(CancellationToken ct)
    {
        try { return await _ulvoProvider.GetStatusAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new UlvoStatusSummary(ProviderStatus.Error, null, false, 0, null, null, 0, new ErrorDetail("ULVO_EXCEPTION", ex.Message, "ulvo"));
        }
    }

    private async Task<UtavoStatusResult> SafeGetUtavoAsync(CancellationToken ct)
    {
        try { return await _utavoProvider.GetStatusAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new UtavoStatusResult(ProviderStatus.Error, null, null, null, ex.Message);
        }
    }

    public void Dispose()
    {
        if (_watcher is not null)
        {
            _watcher.SnapshotUpdated -= OnWatcherSnapshotUpdated;
            _watcher.PathsChanged -= OnWatcherPathsChanged;
        }
        _refreshGate.Dispose();
    }
}
