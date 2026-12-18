using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Assistant;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

/// <summary>
/// Explicit runtime resolution state so WorkCtl never conflates an inferred or PATH runtime
/// with a verified ULVO-bound project runtime.
/// </summary>
public enum RuntimeResolutionState
{
    Unknown,
    Unavailable,
    Inferred,
    Resolved
}

/// <summary>
/// Authoritative project-to-provider mapping resolution state (R7.3A).
/// Distinguishes exact matches, verified subdirectories, ambiguous nested mappings,
/// unregistered directories, unavailable providers, and unknown mappings without
/// ever substituting an arbitrary registered project ID.
/// </summary>
public enum ProjectMappingResolutionState
{
    ExactMatch,
    VerifiedSubdirectory,
    AmbiguousNested,
    UnregisteredDirectory,
    UnavailableProvider,
    UnknownMapping
}

public sealed record AuthoritativeProjectMapping(
    ProjectMappingResolutionState State,
    string? OwningProjectId,
    string? OwningProjectRoot,
    string? VerificationProjectId,
    string Reason);

public sealed record SessionRuntimeBinding(
    string? Provider,
    string? RuntimeKind,
    string? BindingSummary,
    RuntimeResolutionState State,
    bool IsUlvoBound,
    string? RecommendedExecPrefix);

/// <summary>
/// Bounded, cached workspace/repository facts captured off the keystroke completion path.
/// </summary>
public sealed record SessionWorkspaceFacts(
    string? RootDirectory,
    bool HasGitRepo,
    bool IsLinkedWorktree,
    string? CurrentGitBranch,
    IReadOnlyList<string> GitBranches,
    bool HasUlvoManifest,
    bool HasDotnetProject,
    bool HasPythonProject,
    bool HasNodeProject,
    IReadOnlyList<string> DeclaredActions,
    DateTimeOffset CapturedAtUtc)
{
    public static readonly SessionWorkspaceFacts Empty = new(
        RootDirectory: null,
        HasGitRepo: false,
        IsLinkedWorktree: false,
        CurrentGitBranch: null,
        GitBranches: [],
        HasUlvoManifest: false,
        HasDotnetProject: false,
        HasPythonProject: false,
        HasNodeProject: false,
        DeclaredActions: [],
        CapturedAtUtc: DateTimeOffset.MinValue);
}

/// <summary>
/// Immutable per-session intelligence context snapshot.
/// Never falls back to active window/pane state; every session owns its own snapshot and generation.
/// </summary>
public sealed record SessionIntelligenceContextSnapshot(
    string WindowId,
    string WorkspaceId,
    string PaneId,
    string SessionId,
    CompletionShellKind ShellKind,
    string? TerminalCwd,
    string? OwningProjectId,
    string? OwningProjectRoot,
    SessionWorkspaceFacts WorkspaceFacts,
    SessionRuntimeBinding RuntimeBinding,
    IReadOnlyList<ProjectSummary> KnownProjects,
    IReadOnlyList<string> KnownUtavoProjectIds,
    long ContextGeneration,
    bool IsAlive,
    DateTimeOffset UpdatedAtUtc,
    string? EffectivePath = null);

public enum WorkspaceFactsCacheState
{
    Missing,
    Fresh,
    Stale,
    RefreshPending,
    RefreshFailed
}

/// <summary>
/// Bounded, zero-subprocess, UNC-safe workspace & Git metadata scanner with TTL caching.
/// Designed to run off the hot keystroke path and feed immutable SessionWorkspaceFacts snapshots.
/// </summary>
public sealed class WorkspaceFactsCache
{
    private const int MaxGitBranches = 64;
    private const int MaxDeclaredActions = 32;
    private const int MaxProjectProbeEntries = 32;
    private const long MaxPackageJsonBytes = 64 * 1024;

    private sealed record CacheItem(SessionWorkspaceFacts Facts, DateTimeOffset ExpiresAtUtc);

    private readonly ConcurrentDictionary<string, CacheItem> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlightBackgroundScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _ttl;
    private long _backgroundScansCompleted;

    public int InFlightBackgroundScanCount => _inFlightBackgroundScans.Count;
    public long BackgroundScansCompleted => Interlocked.Read(ref _backgroundScansCompleted);

    public WorkspaceFactsCache(TimeSpan? ttl = null)
    {
        _ttl = ttl ?? TimeSpan.FromSeconds(15);
    }

    public void Invalidate(string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            _cache.Clear();
            return;
        }
        _cache.TryRemove(NormalizeKey(directory), out _);
    }

    public SessionWorkspaceFacts GetOrScan(string? directory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || IsNetworkOrUncPath(directory))
            return SessionWorkspaceFacts.Empty;

        string key = NormalizeKey(directory);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_cache.TryGetValue(key, out CacheItem? existing) && now < existing.ExpiresAtUtc)
            return existing.Facts;

        SessionWorkspaceFacts scanned = ScanDirectoryBounded(key, cancellationToken);
        _cache[key] = new CacheItem(scanned, now.Add(_ttl));
        return scanned;
    }

    public SessionWorkspaceFacts? TryGetCached(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || IsNetworkOrUncPath(directory))
            return null;

        string key = NormalizeKey(directory);
        if (_cache.TryGetValue(key, out CacheItem? existing) && DateTimeOffset.UtcNow < existing.ExpiresAtUtc)
            return existing.Facts;

        return null;
    }

    public const int MaxConcurrentBackgroundScans = 2;
    public const int MaxQueuedBackgroundScans = 16;

    private readonly SemaphoreSlim _backgroundConcurrencyGate = new(MaxConcurrentBackgroundScans, MaxConcurrentBackgroundScans);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failedBackgroundScans = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _backgroundCts = new();
    private int _activeBackgroundScans;
    private int _maxObservedConcurrentScans;
    private int _rejectedOverBudgetScans;

    public int ActiveBackgroundScanCount => Volatile.Read(ref _activeBackgroundScans);
    public int MaxObservedConcurrentScans => Volatile.Read(ref _maxObservedConcurrentScans);
    public int RejectedOverBudgetScans => Volatile.Read(ref _rejectedOverBudgetScans);

    public WorkspaceFactsCacheState GetDirectoryCacheState(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || IsNetworkOrUncPath(directory))
            return WorkspaceFactsCacheState.Missing;

        string key = NormalizeKey(directory);
        if (_inFlightBackgroundScans.ContainsKey(key))
            return WorkspaceFactsCacheState.RefreshPending;
        if (_cache.TryGetValue(key, out CacheItem? existing))
            return DateTimeOffset.UtcNow < existing.ExpiresAtUtc
                ? WorkspaceFactsCacheState.Fresh
                : WorkspaceFactsCacheState.Stale;
        if (_failedBackgroundScans.ContainsKey(key))
            return WorkspaceFactsCacheState.RefreshFailed;
        return WorkspaceFactsCacheState.Missing;
    }

    public void CancelPendingBackgroundRefreshes()
    {
        CancellationTokenSource old = Interlocked.Exchange(ref _backgroundCts, new CancellationTokenSource());
        try { old.Cancel(); } catch { }
        old.Dispose();
    }

    /// <summary>
    /// Non-blocking, coalesced, concurrency-bounded background refresh for keystroke/IPC hot paths (R8.1F / R8.1F.1 F-14).
    /// Returns true if a new background scan was queued, false if invalid, UNC, already fresh, already in-flight, or queue cap reached.
    /// </summary>
    public bool RequestBackgroundRefresh(
        string? directory,
        bool force = false,
        Action<string, SessionWorkspaceFacts>? onCompleted = null,
        CancellationToken externalCancellation = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || IsNetworkOrUncPath(directory) || externalCancellation.IsCancellationRequested)
            return false;

        string key = NormalizeKey(directory);
        if (!force && _cache.TryGetValue(key, out CacheItem? existing) && DateTimeOffset.UtcNow < existing.ExpiresAtUtc)
            return false;

        if (_inFlightBackgroundScans.Count >= MaxQueuedBackgroundScans)
        {
            Interlocked.Increment(ref _rejectedOverBudgetScans);
            return false;
        }

        if (!_inFlightBackgroundScans.TryAdd(key, 0))
            return false;

        CancellationToken sharedToken = _backgroundCts.Token;
        _ = Task.Run(async () =>
        {
            bool gateAcquired = false;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(sharedToken, externalCancellation);
                linked.CancelAfter(TimeSpan.FromMilliseconds(500));
                await _backgroundConcurrencyGate.WaitAsync(linked.Token).ConfigureAwait(false);
                gateAcquired = true;

                int current = Interlocked.Increment(ref _activeBackgroundScans);
                int prevMax;
                while (current > (prevMax = Volatile.Read(ref _maxObservedConcurrentScans)))
                {
                    if (Interlocked.CompareExchange(ref _maxObservedConcurrentScans, current, prevMax) == prevMax)
                        break;
                }

                try
                {
                    SessionWorkspaceFacts scanned = ScanDirectoryBounded(key, linked.Token);
                    if (!linked.Token.IsCancellationRequested)
                    {
                        _failedBackgroundScans.TryRemove(key, out _);
                        Interlocked.Increment(ref _backgroundScansCompleted);
                        _cache[key] = new CacheItem(scanned, DateTimeOffset.UtcNow.Add(_ttl));
                        onCompleted?.Invoke(key, scanned);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _activeBackgroundScans);
                }
            }
            catch
            {
                _failedBackgroundScans[key] = DateTimeOffset.UtcNow;
            }
            finally
            {
                if (gateAcquired)
                    _backgroundConcurrencyGate.Release();
                _inFlightBackgroundScans.TryRemove(key, out _);
            }
        });

        return true;
    }

    public static bool IsNetworkOrUncPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string p = path.Trim();
        return p.StartsWith(@"\\", StringComparison.Ordinal) ||
               p.StartsWith("//", StringComparison.Ordinal) ||
               p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase);
    }

    public static SessionWorkspaceFacts ScanDirectoryBounded(string directory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || IsNetworkOrUncPath(directory))
            return SessionWorkspaceFacts.Empty;

        if (cancellationToken.IsCancellationRequested)
            return SessionWorkspaceFacts.Empty;

        try
        {
            string fullDir = Path.GetFullPath(directory);
            if (!Directory.Exists(fullDir))
                return SessionWorkspaceFacts.Empty;

            if (StructuredCompletionService.HasReparsePointInPath(fullDir))
                return SessionWorkspaceFacts.Empty;

            bool hasUlvo = File.Exists(Path.Combine(fullDir, ".ulvo", "manifest.toml"));
            bool hasPython = File.Exists(Path.Combine(fullDir, "pyproject.toml")) ||
                             File.Exists(Path.Combine(fullDir, "requirements.txt"));
            string packageJsonPath = Path.Combine(fullDir, "package.json");
            bool hasNode = File.Exists(packageJsonPath);

            bool hasDotnet = false;
            int probed = 0;
            foreach (string entry in Directory.EnumerateFiles(fullDir))
            {
                if (cancellationToken.IsCancellationRequested || ++probed > MaxProjectProbeEntries)
                    break;
                if (entry.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                    entry.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    hasDotnet = true;
                    break;
                }
            }

            (bool hasGit, bool isWorktree, string? currentBranch, List<string> branches) =
                ReadGitMetadataBounded(fullDir, cancellationToken);

            List<string> actions = hasNode
                ? ReadNpmScriptsBounded(packageJsonPath, cancellationToken)
                : [];

            return new SessionWorkspaceFacts(
                RootDirectory: fullDir,
                HasGitRepo: hasGit,
                IsLinkedWorktree: isWorktree,
                CurrentGitBranch: currentBranch,
                GitBranches: branches,
                HasUlvoManifest: hasUlvo,
                HasDotnetProject: hasDotnet,
                HasPythonProject: hasPython,
                HasNodeProject: hasNode,
                DeclaredActions: actions,
                CapturedAtUtc: DateTimeOffset.UtcNow);
        }
        catch
        {
            return SessionWorkspaceFacts.Empty;
        }
    }

    private static (bool HasGit, bool IsWorktree, string? CurrentBranch, List<string> Branches) ReadGitMetadataBounded(
        string startDir,
        CancellationToken cancellationToken)
    {
        var branches = new List<string>();
        try
        {
            // Walk up at most 6 parent levels to find .git directory or linked-worktree .git file.
            string? probe = startDir;
            string? gitDir = null;
            string? commonDir = null;
            bool isWorktree = false;

            for (int depth = 0; depth < 6 && !string.IsNullOrWhiteSpace(probe); depth++)
            {
                if (cancellationToken.IsCancellationRequested)
                    return (false, false, null, branches);

                string dotGit = Path.Combine(probe, ".git");
                if (Directory.Exists(dotGit))
                {
                    gitDir = dotGit;
                    commonDir = dotGit;
                    break;
                }
                if (File.Exists(dotGit))
                {
                    // Linked Git worktree: .git is a text file containing "gitdir: <path>"
                    string line = File.ReadLines(dotGit).FirstOrDefault()?.Trim() ?? string.Empty;
                    if (line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                    {
                        string rawTarget = line["gitdir:".Length..].Trim();
                        string resolved = Path.IsPathRooted(rawTarget)
                            ? Path.GetFullPath(rawTarget)
                            : Path.GetFullPath(Path.Combine(probe, rawTarget));
                        if (!IsNetworkOrUncPath(resolved) && Directory.Exists(resolved))
                        {
                            gitDir = resolved;
                            isWorktree = true;
                            string commondirFile = Path.Combine(resolved, "commondir");
                            if (File.Exists(commondirFile))
                            {
                                string relCommon = File.ReadAllText(commondirFile).Trim();
                                string candidateCommon = Path.IsPathRooted(relCommon)
                                    ? Path.GetFullPath(relCommon)
                                    : Path.GetFullPath(Path.Combine(resolved, relCommon));
                                if (!IsNetworkOrUncPath(candidateCommon) && Directory.Exists(candidateCommon))
                                    commonDir = candidateCommon;
                            }
                            commonDir ??= resolved;
                            break;
                        }
                    }
                }

                DirectoryInfo? parent = Directory.GetParent(probe);
                probe = parent?.FullName;
            }

            if (string.IsNullOrWhiteSpace(gitDir))
                return (false, false, null, branches);

            string? currentBranch = null;
            string headFile = Path.Combine(gitDir, "HEAD");
            if (File.Exists(headFile))
            {
                string headLine = File.ReadLines(headFile).FirstOrDefault()?.Trim() ?? string.Empty;
                const string refPrefix = "ref: refs/heads/";
                if (headLine.StartsWith(refPrefix, StringComparison.Ordinal))
                    currentBranch = headLine[refPrefix.Length..].Trim();
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(currentBranch) && seen.Add(currentBranch))
                branches.Add(currentBranch);

            // Read loose refs under refs/heads
            string refsHeadsDir = Path.Combine(commonDir ?? gitDir, "refs", "heads");
            if (Directory.Exists(refsHeadsDir))
            {
                foreach (string refFile in Directory.EnumerateFiles(refsHeadsDir, "*", SearchOption.AllDirectories))
                {
                    if (cancellationToken.IsCancellationRequested || branches.Count >= MaxGitBranches)
                        break;
                    string rel = Path.GetRelativePath(refsHeadsDir, refFile).Replace('\\', '/');
                    if (!string.IsNullOrWhiteSpace(rel) && seen.Add(rel))
                        branches.Add(rel);
                }
            }

            // Read packed-refs (bounded)
            string packedRefs = Path.Combine(commonDir ?? gitDir, "packed-refs");
            if (branches.Count < MaxGitBranches && File.Exists(packedRefs))
            {
                var fi = new FileInfo(packedRefs);
                if (fi.Length <= 512 * 1024)
                {
                    int lineCount = 0;
                    foreach (string line in File.ReadLines(packedRefs))
                    {
                        if (cancellationToken.IsCancellationRequested || branches.Count >= MaxGitBranches || ++lineCount > 2000)
                            break;
                        if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#') || line.StartsWith('^'))
                            continue;
                        int sp = line.IndexOf(' ');
                        if (sp <= 0) continue;
                        string refName = line[(sp + 1)..].Trim();
                        const string headsPrefix = "refs/heads/";
                        if (refName.StartsWith(headsPrefix, StringComparison.Ordinal))
                        {
                            string b = refName[headsPrefix.Length..];
                            if (!string.IsNullOrWhiteSpace(b) && seen.Add(b))
                                branches.Add(b);
                        }
                    }
                }
            }

            return (true, isWorktree, currentBranch, branches);
        }
        catch
        {
            return (false, false, null, branches);
        }
    }

    private static List<string> ReadNpmScriptsBounded(string packageJsonPath, CancellationToken cancellationToken)
    {
        var actions = new List<string>();
        try
        {
            if (cancellationToken.IsCancellationRequested)
                return actions;
            var fi = new FileInfo(packageJsonPath);
            if (!fi.Exists || fi.Length > MaxPackageJsonBytes)
                return actions;

            using FileStream fs = File.OpenRead(packageJsonPath);
            using JsonDocument doc = JsonDocument.Parse(fs);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("scripts", out JsonElement scripts) &&
                scripts.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in scripts.EnumerateObject())
                {
                    if (actions.Count >= MaxDeclaredActions)
                        break;
                    if (!string.IsNullOrWhiteSpace(prop.Name) && !prop.Name.Any(char.IsControl))
                        actions.Add(prop.Name);
                }
            }
        }
        catch
        {
            // Ignore malformed package.json
        }
        return actions;
    }

    private static string NormalizeKey(string dir)
    {
        try { return Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return dir.Trim(); }
    }
}

/// <summary>
/// Thread-safe, per-session intelligence context and cryptographic authorization token registry.
/// Enables warm Named Pipe completion without any WPF UI dispatcher hop and strictly rejects
/// unauthorized, unknown, or closed sessions without falling back to the active pane.
/// </summary>
/// <summary>
/// Immutable execution context captured at OSC 133;C (command start) so command completion
/// (OSC 133;D) is attributed to the directory, project, runtime, and generation where the
/// command actually started—never the post-cd or active-pane context (R7.4 Phase A).
/// </summary>
public sealed record CommandExecutionStartContext(
    string ExecutionId,
    string WindowId,
    string WorkspaceId,
    string PaneId,
    string SessionId,
    long ContextGeneration,
    string? TerminalCwd,
    string? OwningProjectId,
    string? OwningProjectRoot,
    SessionRuntimeBinding RuntimeBinding,
    SessionWorkspaceFacts WorkspaceFacts,
    AuthoritativeProjectMapping ProjectMapping,
    string? KnownCatalogCommandId,
    string? KnownSubcommandId,
    string CommandIdentityConfidence,
    DateTimeOffset StartedAtUtc);

/// <summary>
/// Explicit current-vs-historical outcome history wrapper (R7.4 Phase A).
/// </summary>
public sealed record SessionOutcomeHistoryEntry(
    CommandOutcomeAssessment Assessment,
    bool IsCurrentContext);

public sealed class SessionIntelligenceRegistry
{
    public const int MaxOutcomesPerSession = 25;

    private sealed class SessionEntry
    {
        public required byte[] TokenBytes { get; init; }
        public required string TokenString { get; init; }
        public volatile SessionIntelligenceContextSnapshot Snapshot = null!;
        public object OutcomeLock { get; } = new();
        public LinkedList<CommandOutcomeAssessment> RecentOutcomes { get; } = new();
        public CommandExecutionStartContext? ActiveCommandStart;
    }

    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly WorkspaceFactsCache _factsCache;

    /// <summary>
    /// Raised in-memory when a bounded command outcome assessment is recorded for a live session.
    /// Subscribers (Terminal, Verification, Projects, Assistant) read structured assessments from
    /// this single shared registry without creating parallel engines or persisting raw output.
    /// </summary>
    public event Action<string, CommandOutcomeAssessment>? OutcomeRecorded;

    public WorkspaceFactsCache FactsCache => _factsCache;

    public SessionIntelligenceRegistry(WorkspaceFactsCache? factsCache = null)
    {
        _factsCache = factsCache ?? new WorkspaceFactsCache();
    }

    /// <summary>
    /// Registers a live terminal session and returns its process-private cryptographic authorization token
    /// plus initial immutable context snapshot.
    /// </summary>
    public (string AuthToken, SessionIntelligenceContextSnapshot Snapshot) RegisterSession(
        string windowId,
        string workspaceId,
        string paneId,
        string sessionId,
        CompletionShellKind shellKind,
        string? terminalCwd,
        IReadOnlyList<ProjectSummary>? knownProjects = null,
        IReadOnlyList<string>? knownUtavoProjectIds = null,
        SessionRuntimeBinding? runtimeBinding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        byte[] tokenBytes = RandomNumberGenerator.GetBytes(32);
        string tokenString = Convert.ToBase64String(tokenBytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        IReadOnlyList<ProjectSummary> projects = knownProjects ?? [];
        IReadOnlyList<string> utavoIds = knownUtavoProjectIds ?? [];
        SessionWorkspaceFacts facts = _factsCache.GetOrScan(terminalCwd);
        ProjectSummary? owner = !string.IsNullOrWhiteSpace(terminalCwd)
            ? WorkstationContextBuilder.ResolveOwningProject(terminalCwd, projects)
            : null;

        SessionRuntimeBinding effectiveRuntime = runtimeBinding ?? DeriveRuntimeBinding(facts);

        var snapshot = new SessionIntelligenceContextSnapshot(
            WindowId: windowId,
            WorkspaceId: workspaceId,
            PaneId: paneId,
            SessionId: sessionId,
            ShellKind: shellKind,
            TerminalCwd: terminalCwd,
            OwningProjectId: owner?.Id,
            OwningProjectRoot: owner?.FullPath,
            WorkspaceFacts: facts,
            RuntimeBinding: effectiveRuntime,
            KnownProjects: projects,
            KnownUtavoProjectIds: utavoIds,
            ContextGeneration: 1,
            IsAlive: true,
            UpdatedAtUtc: DateTimeOffset.UtcNow);

        var entry = new SessionEntry
        {
            TokenBytes = tokenBytes,
            TokenString = tokenString,
            Snapshot = snapshot
        };
        _sessions[sessionId] = entry;
        return (tokenString, snapshot);
    }

    /// <summary>
    /// Updates a live session's working directory and cached workspace facts, incrementing ContextGeneration.
    /// </summary>
    public SessionIntelligenceContextSnapshot? UpdateSessionContext(
        string sessionId,
        string? newCwd = null,
        IReadOnlyList<ProjectSummary>? knownProjects = null,
        IReadOnlyList<string>? knownUtavoProjectIds = null,
        SessionRuntimeBinding? runtimeBinding = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out SessionEntry? entry))
            return null;

        SessionIntelligenceContextSnapshot prev = entry.Snapshot;
        if (!prev.IsAlive)
            return null;

        string? effectiveCwd = newCwd ?? prev.TerminalCwd;
        IReadOnlyList<ProjectSummary> projects = knownProjects ?? prev.KnownProjects;
        IReadOnlyList<string> utavoIds = knownUtavoProjectIds ?? prev.KnownUtavoProjectIds;
        SessionWorkspaceFacts facts = !string.Equals(effectiveCwd, prev.TerminalCwd, StringComparison.OrdinalIgnoreCase)
            ? _factsCache.GetOrScan(effectiveCwd)
            : prev.WorkspaceFacts;

        ProjectSummary? owner = !string.IsNullOrWhiteSpace(effectiveCwd)
            ? WorkstationContextBuilder.ResolveOwningProject(effectiveCwd, projects)
            : null;

        SessionRuntimeBinding effectiveRuntime = runtimeBinding ?? DeriveRuntimeBinding(facts);

        lock (entry.OutcomeLock)
        {
            if (!entry.Snapshot.IsAlive)
                return null;

            var updated = entry.Snapshot with
            {
                TerminalCwd = effectiveCwd,
                OwningProjectId = owner?.Id,
                OwningProjectRoot = owner?.FullPath,
                WorkspaceFacts = facts,
                RuntimeBinding = effectiveRuntime,
                KnownProjects = projects,
                KnownUtavoProjectIds = utavoIds,
                ContextGeneration = entry.Snapshot.ContextGeneration + 1,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            entry.Snapshot = updated;
            return updated;
        }
    }

    /// <summary>
    /// Captures an immutable CommandExecutionStartContext on OSC 133;C inside the session lock (R7.4 Phase A/B).
    /// Resolves known catalog command/subcommand IDs strictly from validated catalog entries without persisting raw buffers.
    /// </summary>
    public CommandExecutionStartContext? BeginCommandExecution(string? sessionId, string? safeCommandHint = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return null;

        lock (entry.OutcomeLock)
        {
            SessionIntelligenceContextSnapshot snap = entry.Snapshot;
            if (!snap.IsAlive)
                return null;

            string? knownCmdId = null;
            string? knownSubId = null;
            string confidence = "UnknownCommandIdentity";

            if (!string.IsNullOrWhiteSpace(safeCommandHint))
            {
                if (LocalLearningStore.TryResolveValidatedStructuralIdentity(
                        safeCommandHint,
                        explicitCommandId: null,
                        explicitSubcommandId: null,
                        out string cmdId,
                        out string? subId,
                        out _))
                {
                    knownCmdId = cmdId;
                    knownSubId = subId;
                    confidence = "ObservedCatalogIdentity";
                }
            }

            AuthoritativeProjectMapping mapping = ResolveAuthoritativeProjectMapping(
                snap.TerminalCwd,
                snap.KnownProjects,
                snap.KnownUtavoProjectIds);

            var startCtx = new CommandExecutionStartContext(
                ExecutionId: "exec-" + Guid.NewGuid().ToString("N")[..12],
                WindowId: snap.WindowId,
                WorkspaceId: snap.WorkspaceId,
                PaneId: snap.PaneId,
                SessionId: snap.SessionId,
                ContextGeneration: snap.ContextGeneration,
                TerminalCwd: snap.TerminalCwd,
                OwningProjectId: mapping.OwningProjectId ?? snap.OwningProjectId,
                OwningProjectRoot: mapping.OwningProjectRoot ?? snap.OwningProjectRoot,
                RuntimeBinding: snap.RuntimeBinding,
                WorkspaceFacts: snap.WorkspaceFacts,
                ProjectMapping: mapping,
                KnownCatalogCommandId: knownCmdId,
                KnownSubcommandId: knownSubId,
                CommandIdentityConfidence: confidence,
                StartedAtUtc: DateTimeOffset.UtcNow);

            entry.ActiveCommandStart = startCtx;
            return startCtx;
        }
    }

    /// <summary>
    /// Atomically consumes and clears the active CommandExecutionStartContext when OSC 133;D arrives.
    /// </summary>
    public bool TryConsumeCommandStartContext(string? sessionId, out CommandExecutionStartContext? startContext)
    {
        startContext = null;
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return false;

        lock (entry.OutcomeLock)
        {
            if (!entry.Snapshot.IsAlive || entry.ActiveCommandStart is null)
                return false;

            startContext = entry.ActiveCommandStart;
            entry.ActiveCommandStart = null;
            return true;
        }
    }

    /// <summary>
    /// Authorizes a completion/feedback request strictly by (sessionId, sessionAuthToken).
    /// Returns false if session is unknown, closed, or token does not match (constant-time comparison).
    /// Never falls back to any other session or active pane.
    /// </summary>
    public bool TryAuthorizeSession(string? sessionId, string? authToken, out SessionIntelligenceContextSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(authToken))
            return false;

        if (!_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return false;

        byte[] supplied = Encoding.UTF8.GetBytes(authToken.Trim());
        byte[] expected = Encoding.UTF8.GetBytes(entry.TokenString);
        if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected))
            return false;

        SessionIntelligenceContextSnapshot snap = entry.Snapshot;
        if (!snap.IsAlive)
            return false;

        snapshot = snap;
        return true;
    }

    public bool TryGetSnapshot(string? sessionId, out SessionIntelligenceContextSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return false;

        SessionIntelligenceContextSnapshot snap = entry.Snapshot;
        if (!snap.IsAlive)
            return false;

        snapshot = snap;
        return true;
    }

    private sealed record CachedSessionOverlay(
        long ContextGeneration,
        string EffectivePath,
        DateTimeOffset CapturedAtUtc,
        IReadOnlyDictionary<string, CommandToolSpec> Overlay);

    private readonly ConcurrentDictionary<string, CachedSessionOverlay> _sessionOverlays = new(StringComparer.OrdinalIgnoreCase);

    public bool UpdateSessionEffectivePath(string? sessionId, string? effectivePath)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        string key = sessionId.Trim();
        if (!_sessions.TryGetValue(key, out SessionEntry? entry))
            return false;

        lock (entry.OutcomeLock)
        {
            if (!entry.Snapshot.IsAlive)
                return false;

            // Preserve explicit empty string "" distinctly from null (uninitialized) so an
            // intentionally empty isolated PATH fails closed instead of falling back globally.
            string? normalized = effectivePath is null ? null : effectivePath.Trim();
            if (string.Equals(entry.Snapshot.EffectivePath, normalized, StringComparison.Ordinal))
                return true;

            entry.Snapshot = entry.Snapshot with
            {
                EffectivePath = normalized,
                ContextGeneration = entry.Snapshot.ContextGeneration + 1,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
        }

        _sessionOverlays.TryRemove(key, out _);
        return true;
    }

    public IReadOnlyDictionary<string, CommandToolSpec> GetOrComputeSessionToolOverlay(
        string sessionId,
        ProviderKnowledgeDiscoveryService discovery,
        string? userProfileOverride = null)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        string key = sessionId.Trim();
        if (!_sessions.TryGetValue(key, out SessionEntry? entry) || !entry.Snapshot.IsAlive)
            return new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase);

        SessionIntelligenceContextSnapshot snap = entry.Snapshot;
        string effectivePath = snap.EffectivePath ?? string.Empty;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (_sessionOverlays.TryGetValue(key, out CachedSessionOverlay? cached) &&
            cached.ContextGeneration == snap.ContextGeneration &&
            string.Equals(cached.EffectivePath, effectivePath, StringComparison.Ordinal) &&
            (now - cached.CapturedAtUtc) < TimeSpan.FromMinutes(2))
        {
            return cached.Overlay;
        }

        IReadOnlyDictionary<string, CommandToolSpec> computed = discovery.BuildSessionScopedCatalogOverlay(
            effectivePath,
            userProfileOverride: userProfileOverride);

        // Guard cache insertion against concurrent UnregisterSession to prevent orphaned cache entries.
        lock (entry.OutcomeLock)
        {
            if (entry.Snapshot.IsAlive &&
                _sessions.TryGetValue(key, out SessionEntry? current) &&
                ReferenceEquals(current, entry) &&
                entry.Snapshot.ContextGeneration == snap.ContextGeneration)
            {
                _sessionOverlays[key] = new CachedSessionOverlay(snap.ContextGeneration, effectivePath, now, computed);
            }
        }
        return computed;
    }

    /// <summary>
    /// Pre-warms the session-PATH-scoped catalog overlay off the keystroke hot path so the
    /// very first completion/predictor query returns within the strict IPC deadline.
    /// </summary>
    public void WarmSessionToolOverlayAsync(string? sessionId, ProviderKnowledgeDiscoveryService? discovery)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || discovery is null)
            return;

        string key = sessionId.Trim();
        _ = Task.Run(() =>
        {
            try
            {
                GetOrComputeSessionToolOverlay(key, discovery);
            }
            catch
            {
                // Best-effort pre-warm; hot path safely recomputes if needed.
            }
        });
    }

    public void UnregisterSession(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return;

        string key = sessionId.Trim();
        _sessionOverlays.TryRemove(key, out _);
        if (_sessions.TryRemove(key, out SessionEntry? entry))
        {
            lock (entry.OutcomeLock)
            {
                entry.Snapshot = entry.Snapshot with
                {
                    IsAlive = false,
                    ContextGeneration = entry.Snapshot.ContextGeneration + 1,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                };
                entry.ActiveCommandStart = null;
                entry.RecentOutcomes.Clear();
            }
        }
    }

    /// <summary>
    /// Records a bounded in-memory command outcome assessment for a live session (R7.3B / R7.4 Phase A).
    /// Validates IsAlive, SessionId, and ContextGeneration atomically INSIDE entry.OutcomeLock so
    /// concurrent CWD/session transitions can never race with late outcome writes.
    /// When allowMatchedStartContext is true (bound to an observed OSC 133;C CommandExecutionStartContext),
    /// an outcome from a command that changed CWD during execution is retained in bounded history without
    /// driving stale current-context advice.
    /// </summary>
    public bool RecordSessionOutcome(string? sessionId, CommandOutcomeAssessment? assessment, bool allowMatchedStartContext = false)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || assessment is null)
            return false;

        string key = sessionId.Trim();
        if (!_sessions.TryGetValue(key, out SessionEntry? entry))
            return false;

        lock (entry.OutcomeLock)
        {
            SessionIntelligenceContextSnapshot snap = entry.Snapshot;
            if (!snap.IsAlive)
                return false;

            if (!string.Equals(assessment.Outcome.SessionId, snap.SessionId, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!allowMatchedStartContext && assessment.Outcome.ContextGeneration < snap.ContextGeneration)
                return false;

            entry.RecentOutcomes.AddLast(assessment);
            while (entry.RecentOutcomes.Count > MaxOutcomesPerSession)
            {
                entry.RecentOutcomes.RemoveFirst();
            }
        }

        try
        {
            OutcomeRecorded?.Invoke(key, assessment);
        }
        catch
        {
            // Never allow subscriber faults to disrupt session lifecycle.
        }

        return true;
    }

    /// <summary>
    /// Returns the latest outcome for the session. By default (currentContextOnly = true),
    /// excludes outcomes from prior CWD/context generations so stale pre-cd outcomes never
    /// drive automatic contextual advice (R7.4 Phase A).
    /// </summary>
    public CommandOutcomeAssessment? GetLatestOutcome(string? sessionId, bool currentContextOnly = true)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return null;

        lock (entry.OutcomeLock)
        {
            SessionIntelligenceContextSnapshot snap = entry.Snapshot;
            if (!snap.IsAlive)
                return null;

            CommandOutcomeAssessment? latest = entry.RecentOutcomes.Last?.Value;
            if (latest is null)
                return null;

            if (currentContextOnly && latest.Outcome.ContextGeneration != snap.ContextGeneration)
                return null;

            return latest;
        }
    }

    public CommandOutcomeAssessment? GetLatestCurrentContextOutcome(string? sessionId)
        => GetLatestOutcome(sessionId, currentContextOnly: true);

    public IReadOnlyList<CommandOutcomeAssessment> GetRecentOutcomes(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return [];

        lock (entry.OutcomeLock)
        {
            if (!entry.Snapshot.IsAlive)
                return [];

            return entry.RecentOutcomes.ToArray();
        }
    }

    public IReadOnlyList<SessionOutcomeHistoryEntry> GetRecentOutcomesWithContextStatus(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return [];

        lock (entry.OutcomeLock)
        {
            SessionIntelligenceContextSnapshot snap = entry.Snapshot;
            if (!snap.IsAlive)
                return [];

            return entry.RecentOutcomes
                .Select(o => new SessionOutcomeHistoryEntry(o, o.Outcome.ContextGeneration == snap.ContextGeneration))
                .ToArray();
        }
    }

    public void UnregisterWindow(string? windowId)
    {
        if (string.IsNullOrWhiteSpace(windowId))
            return;

        foreach (KeyValuePair<string, SessionEntry> kv in _sessions)
        {
            if (string.Equals(kv.Value.Snapshot.WindowId, windowId, StringComparison.OrdinalIgnoreCase))
            {
                UnregisterSession(kv.Key);
            }
        }
    }

    public void UnregisterWorkspace(string? workspaceId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return;

        foreach (KeyValuePair<string, SessionEntry> kv in _sessions)
        {
            if (string.Equals(kv.Value.Snapshot.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase))
            {
                UnregisterSession(kv.Key);
            }
        }
    }

    public void UnregisterAll()
    {
        foreach (string key in _sessions.Keys.ToArray())
        {
            UnregisterSession(key);
        }
    }

    public int ActiveSessionCount => _sessions.Count;

    /// <summary>
    /// Authoritatively resolves owning project and UTAVO verification project ID for a directory (R7.3A).
    /// Never falls back to an arbitrary first registered UTAVO project ID and never substitutes a WSCTL ID
    /// without verified registration in KnownUtavoProjectIds.
    /// </summary>
    public static AuthoritativeProjectMapping ResolveAuthoritativeProjectMapping(
        string? cwd,
        IReadOnlyList<ProjectSummary>? knownProjects,
        IReadOnlyList<string>? knownUtavoProjectIds,
        bool utavoProviderAvailable = true)
    {
        if (string.IsNullOrWhiteSpace(cwd) || WorkspaceFactsCache.IsNetworkOrUncPath(cwd))
        {
            return new AuthoritativeProjectMapping(
                ProjectMappingResolutionState.UnregisteredDirectory,
                null,
                null,
                null,
                "Directory is empty or non-local.");
        }

        string normalizedCwd;
        try
        {
            normalizedCwd = Path.GetFullPath(cwd.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return new AuthoritativeProjectMapping(
                ProjectMappingResolutionState.UnknownMapping,
                null,
                null,
                null,
                "Directory path could not be normalized.");
        }

        IReadOnlyList<ProjectSummary> projects = knownProjects ?? [];
        var matches = new List<(ProjectSummary Project, string NormalizedRoot, bool IsExact)>();
        foreach (ProjectSummary proj in projects)
        {
            if (string.IsNullOrWhiteSpace(proj.FullPath))
                continue;
            string normRoot;
            try
            {
                normRoot = Path.GetFullPath(proj.FullPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                continue;
            }

            if (string.Equals(normalizedCwd, normRoot, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add((proj, normRoot, true));
            }
            else if (normalizedCwd.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add((proj, normRoot, false));
            }
        }

        if (matches.Count == 0)
        {
            return new AuthoritativeProjectMapping(
                ProjectMappingResolutionState.UnregisteredDirectory,
                null,
                null,
                null,
                "Directory does not belong to any registered project.");
        }

        // Select deepest matching root; if multiple distinct projects share that exact deepest root, treat as AmbiguousNested.
        int maxRootLen = matches.Max(m => m.NormalizedRoot.Length);
        var deepest = matches
            .Where(m => m.NormalizedRoot.Length == maxRootLen)
            .GroupBy(m => m.Project.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (deepest.Count > 1)
        {
            return new AuthoritativeProjectMapping(
                ProjectMappingResolutionState.AmbiguousNested,
                null,
                null,
                null,
                $"Multiple registered projects match root '{deepest[0].NormalizedRoot}'; abstaining from automatic provider mapping.");
        }

        var winner = deepest[0];
        ProjectMappingResolutionState baseState = winner.IsExact
            ? ProjectMappingResolutionState.ExactMatch
            : ProjectMappingResolutionState.VerifiedSubdirectory;

        if (!utavoProviderAvailable)
        {
            return new AuthoritativeProjectMapping(
                ProjectMappingResolutionState.UnavailableProvider,
                winner.Project.Id,
                winner.Project.FullPath,
                null,
                "UTAVO provider is unavailable; project root matched without verification ID.");
        }

        IReadOnlyList<string> utavoIds = knownUtavoProjectIds ?? [];
        string? matchedUtavo = utavoIds.FirstOrDefault(id =>
            string.Equals(id, winner.Project.Id, StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(matchedUtavo))
        {
            return new AuthoritativeProjectMapping(
                ProjectMappingResolutionState.UnknownMapping,
                winner.Project.Id,
                winner.Project.FullPath,
                null,
                $"Project '{winner.Project.Id}' has no verified UTAVO registration; abstaining rather than substituting another project ID.");
        }

        return new AuthoritativeProjectMapping(
            baseState,
            winner.Project.Id,
            winner.Project.FullPath,
            matchedUtavo,
            baseState == ProjectMappingResolutionState.ExactMatch
                ? $"Exact project and UTAVO mapping verified for '{matchedUtavo}'."
                : $"Verified subdirectory project and UTAVO mapping for '{matchedUtavo}'.");
    }

    public static SessionRuntimeBinding DeriveRuntimeBinding(SessionWorkspaceFacts facts)
    {
        if (facts.HasUlvoManifest)
        {
            return new SessionRuntimeBinding(
                Provider: "ulvo",
                RuntimeKind: facts.HasPythonProject ? "python" : (facts.HasNodeProject ? "node" : "ulvo-managed"),
                BindingSummary: "ULVO project manifest detected (.ulvo/manifest.toml); use 'ulvo run' or 'ulvo exec' for bound execution.",
                State: RuntimeResolutionState.Resolved,
                IsUlvoBound: true,
                RecommendedExecPrefix: "ulvo run . --");
        }

        if (facts.HasPythonProject)
        {
            return new SessionRuntimeBinding(
                Provider: null,
                RuntimeKind: "python",
                BindingSummary: "Python project markers detected without verified ULVO manifest (inferred; verify bound interpreter with 'ulvo inspect .').",
                State: RuntimeResolutionState.Inferred,
                IsUlvoBound: false,
                RecommendedExecPrefix: null);
        }

        if (facts.HasDotnetProject)
        {
            return new SessionRuntimeBinding(
                Provider: "dotnet",
                RuntimeKind: "dotnet",
                BindingSummary: ".NET project markers detected (.sln/.csproj).",
                State: RuntimeResolutionState.Inferred,
                IsUlvoBound: false,
                RecommendedExecPrefix: null);
        }

        if (facts.HasNodeProject)
        {
            return new SessionRuntimeBinding(
                Provider: "node",
                RuntimeKind: "node",
                BindingSummary: "Node.js package.json detected.",
                State: RuntimeResolutionState.Inferred,
                IsUlvoBound: false,
                RecommendedExecPrefix: null);
        }

        return new SessionRuntimeBinding(
            Provider: null,
            RuntimeKind: null,
            BindingSummary: null,
            State: RuntimeResolutionState.Unknown,
            IsUlvoBound: false,
            RecommendedExecPrefix: null);
    }
}
