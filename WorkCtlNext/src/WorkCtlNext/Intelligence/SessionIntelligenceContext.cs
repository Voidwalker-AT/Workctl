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
    DateTimeOffset CapturedAtUtc,
    ProjectManifestSnapshot? ManifestSnapshot = null,
    DiscoveredComponentDescriptor? ActiveComponent = null)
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
        CapturedAtUtc: DateTimeOffset.MinValue,
        ManifestSnapshot: ProjectManifestSnapshot.Empty,
        ActiveComponent: null);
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
    public const int MaxCacheEntries = 128;

    private sealed record CacheItem(SessionWorkspaceFacts Facts, DateTimeOffset ExpiresAtUtc, long Epoch);

    private readonly ConcurrentDictionary<string, CacheItem> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _keyEpochs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<SessionWorkspaceFacts>>> _inFlightSyncScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlightBackgroundScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _ttl;
    private long _backgroundScansCompleted;
    private long _scanInvocations;

    public int InFlightBackgroundScanCount => _inFlightBackgroundScans.Count;
    public long BackgroundScansCompleted => Interlocked.Read(ref _backgroundScansCompleted);
    public long ScanInvocationCount => Interlocked.Read(ref _scanInvocations);
    public int CachedEntryCount => _cache.Count;

    /// <summary>Optional deterministic test hook invoked inside a scan before cache publication.</summary>
    internal Action<string>? ScanHookForTests { get; set; }

    public WorkspaceFactsCache(TimeSpan? ttl = null)
    {
        _ttl = ttl ?? TimeSpan.FromSeconds(15);
    }

    public void Invalidate(string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            foreach (string existingKey in _cache.Keys)
                _keyEpochs.AddOrUpdate(existingKey, 1, static (_, v) => v + 1);
            _cache.Clear();
            return;
        }
        string key = NormalizeKey(directory);
        _keyEpochs.AddOrUpdate(key, 1, static (_, v) => v + 1);
        _cache.TryRemove(key, out _);
    }

    public SessionWorkspaceFacts GetOrScan(string? directory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || IsNetworkOrUncPath(directory) || cancellationToken.IsCancellationRequested)
            return SessionWorkspaceFacts.Empty;

        string key = NormalizeKey(directory);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long currentEpoch = _keyEpochs.GetOrAdd(key, 0);

        if (_cache.TryGetValue(key, out CacheItem? existing) &&
            existing.Epoch == currentEpoch &&
            now < existing.ExpiresAtUtc)
        {
            string currentStamp = ProjectManifestDiscovery.ComputeManifestStamp(key);
            string cachedStamp = existing.Facts.ManifestSnapshot?.ManifestIdentityStamp ?? "missing";
            if (string.Equals(currentStamp, cachedStamp, StringComparison.Ordinal))
                return existing.Facts;
        }

        // Single-flight coalescing keyed by (normalized directory, invalidation epoch) so concurrent
        // readers share one scan while respecting individual caller cancellation and preventing stale writes.
        string flightKey = $"{key}|{currentEpoch}";
        Lazy<Task<SessionWorkspaceFacts>> lazyTask = _inFlightSyncScans.GetOrAdd(
            flightKey,
            _flightKey => new Lazy<Task<SessionWorkspaceFacts>>(() => Task.Run(() =>
            {
                try
                {
                    Interlocked.Increment(ref _scanInvocations);
                    ScanHookForTests?.Invoke(key);
                    SessionWorkspaceFacts scanned = ScanDirectoryBounded(key, CancellationToken.None);
                    // Only publish if invalidation epoch did not advance while scanning.
                    if (_keyEpochs.GetOrAdd(key, 0) == currentEpoch)
                    {
                        EnforceCacheCap(key);
                        _cache[key] = new CacheItem(scanned, DateTimeOffset.UtcNow.Add(_ttl), currentEpoch);
                    }
                    return scanned;
                }
                finally
                {
                    _inFlightSyncScans.TryRemove(_flightKey, out _);
                }
            }), LazyThreadSafetyMode.ExecutionAndPublication));

        Task<SessionWorkspaceFacts> task = lazyTask.Value;
        try
        {
            return task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return SessionWorkspaceFacts.Empty;
        }
    }

    private void EnforceCacheCap(string incomingKey)
    {
        if (_cache.Count < MaxCacheEntries || _cache.ContainsKey(incomingKey))
            return;

        string? oldest = _cache
            .OrderBy(kv => kv.Value.ExpiresAtUtc)
            .Select(kv => kv.Key)
            .FirstOrDefault();
        if (oldest is not null)
            _cache.TryRemove(oldest, out _);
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
                    long epochAtStart = _keyEpochs.GetOrAdd(key, 0);
                    Interlocked.Increment(ref _scanInvocations);
                    SessionWorkspaceFacts scanned = ScanDirectoryBounded(key, linked.Token);
                    if (!linked.Token.IsCancellationRequested && _keyEpochs.GetOrAdd(key, 0) == epochAtStart)
                    {
                        _failedBackgroundScans.TryRemove(key, out _);
                        Interlocked.Increment(ref _backgroundScansCompleted);
                        EnforceCacheCap(key);
                        _cache[key] = new CacheItem(scanned, DateTimeOffset.UtcNow.Add(_ttl), epochAtStart);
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
                    entry.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
                    entry.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    hasDotnet = true;
                    break;
                }
            }

            (bool hasGit, bool isWorktree, string? currentBranch, List<string> branches) =
                ReadGitMetadataBounded(fullDir, cancellationToken);

            ProjectManifestSnapshot manifest = ProjectManifestDiscovery.ScanDirectory(fullDir);
            List<string> actions = manifest.Capabilities
                .Where(c => string.Equals(c.RunnerTool, "npm", StringComparison.OrdinalIgnoreCase))
                .Select(c => c.ActionName)
                .Distinct(StringComparer.Ordinal)
                .Take(MaxDeclaredActions)
                .ToList();

            DiscoveredComponentDescriptor activeComponent = FullStackComponentDiscovery.InspectComponentDirectory(fullDir);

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
                CapturedAtUtc: DateTimeOffset.UtcNow,
                ManifestSnapshot: manifest,
                ActiveComponent: activeComponent);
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

            using var fs = new FileStream(packageJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument doc = JsonDocument.Parse(fs);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("scripts", out JsonElement scripts) &&
                scripts.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in scripts.EnumerateObject())
                {
                    if (actions.Count >= MaxDeclaredActions)
                        break;
                    if (ProjectManifestDiscovery.TryFormatSafeManifestActionArgument(
                            prop.Name, CompletionShellKind.PowerShell7, out string safeName, out _, out _))
                    {
                        actions.Add(safeName);
                    }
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

/// <summary>
/// Truthful per-session native intelligence diagnostics state (Phase 3.1 Sec 17).
/// Never uses global ActiveSessionCount as a proxy for a specific pane's integration status.
/// </summary>
public sealed record SessionDiagnosticsState(
    bool SessionExists,
    bool IsAlive,
    bool IntegrationScriptInjected,
    bool PredictorRegistered,
    bool LiveQueryVerified,
    DateTimeOffset? LastLiveQueryAtUtc);

public sealed class SessionIntelligenceRegistry
{
    public const int MaxOutcomesPerSession = 25;

    private sealed class SessionEntry
    {
        public long InstanceNonce { get; } = Interlocked.Increment(ref _nextSessionInstanceNonce);
        public required byte[] TokenBytes { get; init; }
        public required string TokenString { get; init; }
        public volatile SessionIntelligenceContextSnapshot Snapshot = null!;
        public volatile PreparedCompletionSnapshot? PreparedSnapshot;
        public volatile SessionDevelopmentServiceSnapshot? DevelopmentServices;
        public object OutcomeLock { get; } = new();
        public LinkedList<CommandOutcomeAssessment> RecentOutcomes { get; } = new();
        public CommandExecutionStartContext? ActiveCommandStart;
        public string? LatestSubmissionId;
        public long LatestSubmissionContextGeneration;
        public long LatestSubmissionSequence;
        public Dictionary<string, long> SubmissionSequences { get; } = new(StringComparer.Ordinal);
        public Queue<string> SubmissionOrder { get; } = new();
        public volatile bool IntegrationScriptInjected;
        public volatile bool PredictorRegistered;
        public volatile bool LiveQueryVerified;
        public long LastLiveQueryUtcTicks;
    }

    private static long _nextSessionInstanceNonce;
    private int _activeSingleFlightWorkers;
    private int _peakSingleFlightWorkers;

    /// <summary>
    /// Phase 4A A1.4: Deterministic test synchronization hook invoked inside the active single-flight
    /// refresh worker (null in production). Never alters production single-flight semantics.
    /// </summary>
    public Func<string, long, CancellationToken, Task>? SingleFlightWorkerHookForTests { get; set; }

    /// <summary>
    /// Phase 4A A1.5: Test observation hook invoked during watcher manifest scan outside entry.OutcomeLock.
    /// </summary>
    public Action<string>? WatcherScanHookForTests { get; set; }

    public int ActiveSingleFlightWorkerCount => Volatile.Read(ref _activeSingleFlightWorkers);
    public int PeakSingleFlightWorkerCount => Volatile.Read(ref _peakSingleFlightWorkers);

    public void ResetSingleFlightMetricsForTests()
    {
        Volatile.Write(ref _peakSingleFlightWorkers, Volatile.Read(ref _activeSingleFlightWorkers));
    }

    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly WorkspaceFactsCache _factsCache;

    /// <summary>
    /// Raised in-memory when a bounded command outcome assessment is recorded for a live session.
    /// Subscribers (Terminal, Verification, Projects, Assistant) read structured assessments from
    /// this single shared registry without creating parallel engines or persisting raw output.
    /// </summary>
    public event Action<string, CommandOutcomeAssessment>? OutcomeRecorded;

    /// <summary>
    /// Raised when a session's PreparedCompletionSnapshot is committed in the background so UI
    /// badges/surfaces can refresh asynchronously without blocking the UI thread (Phase 3.1 Sec 11).
    /// </summary>
    public event Action<string>? PreparedSnapshotUpdated;

    public void MarkSessionIntegrationInjected(string? sessionId, bool predictorRegistered = false)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return;
        entry.IntegrationScriptInjected = true;
        if (predictorRegistered)
            entry.PredictorRegistered = true;
    }

    public void MarkSessionPredictorRegistered(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return;
        entry.IntegrationScriptInjected = true;
        entry.PredictorRegistered = true;
    }

    public void RecordLiveQueryVerified(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return;
        entry.IntegrationScriptInjected = true;
        entry.LiveQueryVerified = true;
        Interlocked.Exchange(ref entry.LastLiveQueryUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
    }

    public SessionDiagnosticsState GetSessionDiagnosticsState(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return new SessionDiagnosticsState(false, false, false, false, false, null);

        long ticks = Interlocked.Read(ref entry.LastLiveQueryUtcTicks);
        return new SessionDiagnosticsState(
            SessionExists: true,
            IsAlive: entry.Snapshot.IsAlive,
            IntegrationScriptInjected: entry.IntegrationScriptInjected,
            PredictorRegistered: entry.PredictorRegistered,
            LiveQueryVerified: entry.LiveQueryVerified,
            LastLiveQueryAtUtc: ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null);
    }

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
            entry.PreparedSnapshot = null; // Invalidate prepared snapshot on generation change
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

            long seq = ++entry.LatestSubmissionSequence;
            entry.SubmissionSequences[startCtx.ExecutionId] = seq;
            entry.SubmissionOrder.Enqueue(startCtx.ExecutionId);
            while (entry.SubmissionOrder.Count > 64)
            {
                string evictedId = entry.SubmissionOrder.Dequeue();
                if (!string.Equals(evictedId, startCtx.ExecutionId, StringComparison.Ordinal))
                    entry.SubmissionSequences.Remove(evictedId);
            }
            entry.ActiveCommandStart = startCtx;
            entry.LatestSubmissionId = startCtx.ExecutionId;
            entry.LatestSubmissionContextGeneration = snap.ContextGeneration;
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
    private volatile ProviderKnowledgeDiscoveryService? _defaultDiscovery;

    internal void AttachDefaultDiscovery(ProviderKnowledgeDiscoveryService? discovery)
    {
        if (discovery is not null)
            _defaultDiscovery = discovery;
    }

    public bool UpdateSessionEffectivePath(string? sessionId, string? effectivePath)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        string key = sessionId.Trim();
        if (!_sessions.TryGetValue(key, out SessionEntry? entry))
            return false;

        string? normalized;
        SessionIntelligenceContextSnapshot? updatedSnapshot = null;
        lock (entry.OutcomeLock)
        {
            if (!entry.Snapshot.IsAlive)
                return false;

            // Preserve explicit empty string "" distinctly from null (uninitialized) so an
            // intentionally empty isolated PATH fails closed instead of falling back globally.
            normalized = effectivePath is null ? null : effectivePath.Trim();
            if (string.Equals(entry.Snapshot.EffectivePath, normalized, StringComparison.Ordinal))
                return true;

            entry.Snapshot = entry.Snapshot with
            {
                EffectivePath = normalized,
                ContextGeneration = entry.Snapshot.ContextGeneration + 1,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            entry.PreparedSnapshot = null; // Invalidate prepared snapshot on EffectivePath change (B2/M5)
            updatedSnapshot = entry.Snapshot;
        }

        _sessionOverlays.TryRemove(key, out _);
        if (normalized is not null && updatedSnapshot is not null && _defaultDiscovery is { } defaultDiscovery)
        {
            // Section 9: Never perform synchronous filesystem PATH scanning on the caller/WPF UI thread.
            // Dispatch progressive Stage 1 (ProviderReady) + Stage 2/3 (WorkspaceEnriched) off-thread via
            // the single-flight background refresh queue.
            RequestBackgroundPreparedSnapshotRefresh(key, defaultDiscovery, warmProviders: false);
        }
        return true;
    }

    /// <summary>
    /// Pure O(1) in-memory lookup of a previously computed session overlay without triggering any
    /// synchronous PATH scan or disk I/O (safe for hot IPC completion paths).
    /// </summary>
    public bool TryGetCachedSessionToolOverlay(
        string? sessionId,
        long expectedGeneration,
        out IReadOnlyDictionary<string, CommandToolSpec>? overlay)
    {
        overlay = null;
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        string key = sessionId.Trim();
        if (!_sessions.TryGetValue(key, out SessionEntry? entry) || !entry.Snapshot.IsAlive)
            return false;

        SessionIntelligenceContextSnapshot snap = entry.Snapshot;
        if (expectedGeneration > 0 && snap.ContextGeneration != expectedGeneration)
            return false;

        if (snap.EffectivePath is null)
            return false;

        string effectivePath = snap.EffectivePath;
        if (_sessionOverlays.TryGetValue(key, out CachedSessionOverlay? cached) &&
            cached.ContextGeneration == snap.ContextGeneration &&
            string.Equals(cached.EffectivePath, effectivePath, StringComparison.Ordinal) &&
            (DateTimeOffset.UtcNow - cached.CapturedAtUtc) < TimeSpan.FromMinutes(2))
        {
            overlay = cached.Overlay;
            return true;
        }
        return false;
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

        IReadOnlyList<string> sessionUntrustedRoots = GetSessionUntrustedRoots(key);
        IReadOnlyDictionary<string, CommandToolSpec> computed = discovery.BuildSessionScopedCatalogOverlay(
            effectivePath,
            userProfileOverride: userProfileOverride,
            untrustedRoots: sessionUntrustedRoots,
            untrustedRootsProvider: () => GetSessionUntrustedRoots(key));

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

    private long _preparedRefreshInvocationCount;

    /// <summary>
    /// Total number of actual single-flight prepared snapshot refresh executions started (Phase 3.1 Sec 13).
    /// </summary>
    public long PreparedRefreshInvocationCount => Interlocked.Read(ref _preparedRefreshInvocationCount);

    public int InFlightPreparedRefreshCount => _inFlightPreparedRefreshes.Count;

    internal IReadOnlyList<string> GetSessionUntrustedRoots(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return [];

        SessionIntelligenceContextSnapshot snap = entry.Snapshot;
        var roots = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(snap.TerminalCwd))
            roots.Add(snap.TerminalCwd);
        if (!string.IsNullOrWhiteSpace(snap.OwningProjectRoot) &&
            !roots.Contains(snap.OwningProjectRoot, StringComparer.OrdinalIgnoreCase))
            roots.Add(snap.OwningProjectRoot);
        if (!string.IsNullOrWhiteSpace(snap.WorkspaceFacts.RootDirectory) &&
            !roots.Contains(snap.WorkspaceFacts.RootDirectory, StringComparer.OrdinalIgnoreCase))
            roots.Add(snap.WorkspaceFacts.RootDirectory);
        return roots;
    }

    /// <summary>
    /// Phase 3.1 Sec 13: Unified single-flight background refresh entry point.
    /// Coalesces with TryAwaitOrRefreshPreparedSnapshotAsync per (sessionId, ContextGeneration) so
    /// concurrent background requests and IPC awaits never run duplicate refreshes for the same context.
    /// </summary>
    public bool RequestBackgroundPreparedSnapshotRefresh(
        string? sessionId,
        ProviderKnowledgeDiscoveryService? discovery,
        bool warmProviders = false)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || discovery is null)
            return false;

        string key = sessionId.Trim();
        if (!_sessions.TryGetValue(key, out SessionEntry? entry) || !entry.Snapshot.IsAlive)
            return false;

        SessionIntelligenceContextSnapshot live = entry.Snapshot;
        string flightKey = BuildSingleFlightKey(live.SessionId, entry.InstanceNonce, live.ContextGeneration);
        bool createdNew = false;

        Lazy<Task<PreparedCompletionSnapshot?>> lazy = _inFlightPreparedRefreshes.GetOrAdd(
            flightKey,
            _ =>
            {
                createdNew = true;
                return CreateCoalescedRefreshLazy(flightKey, entry, live.SessionId, live.ContextGeneration, discovery, warmProviders);
            });

        // Materialize the single-flight task on the thread pool without blocking the caller.
        _ = lazy.Value;
        return createdNew;
    }

    private static string BuildSingleFlightKey(string sessionId, long instanceNonce, long contextGeneration)
        => $"{sessionId}|{instanceNonce}|{contextGeneration}";

    /// <summary>
    /// Pre-warms the session-PATH-scoped catalog overlay and immutable PreparedCompletionSnapshot
    /// off the keystroke hot path so completion/predictor queries return within the strict IPC deadline.
    /// </summary>
    public void WarmSessionToolOverlayAsync(string? sessionId, ProviderKnowledgeDiscoveryService? discovery)
    {
        RequestBackgroundPreparedSnapshotRefresh(sessionId, discovery, warmProviders: true);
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
                entry.PreparedSnapshot = null;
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

            if (!string.IsNullOrWhiteSpace(assessment.SubmissionId))
            {
                bool activeSupersedes = entry.ActiveCommandStart is { } active &&
                    !string.Equals(active.ExecutionId, assessment.SubmissionId, StringComparison.Ordinal);
                bool isCurrentLatest = string.Equals(entry.LatestSubmissionId, assessment.SubmissionId, StringComparison.Ordinal);
                bool hasKnownSeq = entry.SubmissionSequences.TryGetValue(assessment.SubmissionId, out long incomingSeq);
                long latestSeq = 0;
                bool hasLatestSeq = !string.IsNullOrWhiteSpace(entry.LatestSubmissionId) &&
                    entry.SubmissionSequences.TryGetValue(entry.LatestSubmissionId, out latestSeq);
                bool unknownOrEvicted = !isCurrentLatest && !hasKnownSeq && entry.LatestSubmissionSequence > 0;
                bool olderThanLatest = !isCurrentLatest && hasLatestSeq && hasKnownSeq && incomingSeq < latestSeq;

                if (!activeSupersedes && !olderThanLatest && !unknownOrEvicted)
                {
                    if (!hasKnownSeq && entry.LatestSubmissionSequence == 0)
                    {
                        long seq = ++entry.LatestSubmissionSequence;
                        entry.SubmissionSequences[assessment.SubmissionId] = seq;
                        entry.SubmissionOrder.Enqueue(assessment.SubmissionId);
                    }
                    entry.LatestSubmissionId = assessment.SubmissionId;
                    entry.LatestSubmissionContextGeneration = assessment.Outcome.ContextGeneration;
                }
            }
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

    /// <summary>
    /// Returns the authoritative latest command submission identity for the session, including an in-flight
    /// ActiveCommandStart (OSC 133;C) that supersedes earlier completed outcomes (SC.1.1 / SC11-08).
    /// </summary>
    public string? GetLatestSubmissionId(string? sessionId, bool currentContextOnly = true)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return null;

        lock (entry.OutcomeLock)
        {
            SessionIntelligenceContextSnapshot snap = entry.Snapshot;
            if (!snap.IsAlive)
                return null;

            if (entry.ActiveCommandStart is { } active)
            {
                if (!currentContextOnly || active.ContextGeneration == snap.ContextGeneration)
                    return active.ExecutionId;
                return null;
            }

            if (!string.IsNullOrWhiteSpace(entry.LatestSubmissionId))
            {
                if (!currentContextOnly || entry.LatestSubmissionContextGeneration == snap.ContextGeneration)
                    return entry.LatestSubmissionId;
                return null;
            }

            CommandOutcomeAssessment? latest = entry.RecentOutcomes.Last?.Value;
            if (latest is null)
                return null;
            if (currentContextOnly && latest.Outcome.ContextGeneration != snap.ContextGeneration)
                return null;
            return latest.SubmissionId;
        }
    }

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

    /// <summary>
    /// Phase 4A Stage A3: Publishes an immutable read-only development service observation snapshot
    /// for a live session without blocking the UI thread or mutating process state.
    /// </summary>
    public bool UpdateSessionDevelopmentServices(string? sessionId, SessionDevelopmentServiceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return false;

        lock (entry.OutcomeLock)
        {
            if (!entry.Snapshot.IsAlive)
                return false;
            entry.DevelopmentServices = snapshot;
            return true;
        }
    }

    public bool TryGetSessionDevelopmentServices(string? sessionId, out SessionDevelopmentServiceSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return false;
        if (!entry.Snapshot.IsAlive || entry.DevelopmentServices is null)
            return false;
        snapshot = entry.DevelopmentServices;
        return true;
    }

    public int ActiveSessionCount => _sessions.Count;

    /// <summary>
    /// Zero-spawn, O(1) hot-path lookup of a session's prepared immutable completion snapshot (Section 8).
    /// Returns true ONLY when the session is alive, has a prepared snapshot, matches expectedGeneration,
    /// and has not expired. Otherwise returns false so callers abstain and schedule bounded refresh.
    /// </summary>
    public bool TryGetPreparedSnapshot(
        string? sessionId,
        out PreparedCompletionSnapshot? prepared)
        => TryGetPreparedSnapshot(sessionId, 0, out prepared);

    public bool TryGetPreparedSnapshot(
        string? sessionId,
        long expectedGeneration,
        out PreparedCompletionSnapshot? prepared)
    {
        prepared = null;
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return false;

        SessionIntelligenceContextSnapshot live = entry.Snapshot;
        if (!live.IsAlive || (expectedGeneration > 0 && live.ContextGeneration != expectedGeneration))
            return false;

        PreparedCompletionSnapshot? snap = entry.PreparedSnapshot;
        if (snap is null || !snap.IsFreshFor(live.ContextGeneration, DateTimeOffset.UtcNow))
            return false;

        prepared = snap;
        return true;
    }

    private readonly ConcurrentDictionary<string, Lazy<Task<PreparedCompletionSnapshot?>>> _inFlightPreparedRefreshes =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, (long InvalidationStamp, DateTimeOffset CapturedAtUtc, FullStackWorkspaceTopology Topology)> _topologyCache =
        new(StringComparer.OrdinalIgnoreCase);

    private long _topologyInvalidationStamp;

    /// <summary>
    /// H1 / E1: Bounded first-call readiness helper for cold sessions with known EffectivePath.
    /// Coalesces in-flight PreparedCompletionSnapshot refreshes per (sessionId, ContextGeneration) via Lazy
    /// scheduled off the caller thread (Task.Run), and awaits up to boundedWaitBudget (zero subprocesses when warmProviders is false).
    /// Returns Ready with the snapshot if ready within budget, or Initializing if still refreshing in background.
    /// </summary>
    public async Task<(PreparedCompletionSnapshot? Snapshot, IntelligenceSnapshotStatus Status)> TryAwaitOrRefreshPreparedSnapshotAsync(
        string sessionId,
        ProviderKnowledgeDiscoveryService discovery,
        TimeSpan boundedWaitBudget,
        CancellationToken cancellationToken = default,
        PreparedSnapshotReadinessStage minimumStage = PreparedSnapshotReadinessStage.ProviderReady)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return (null, IntelligenceSnapshotStatus.Unavailable);

        SessionIntelligenceContextSnapshot live = entry.Snapshot;
        if (!live.IsAlive)
            return (null, IntelligenceSnapshotStatus.Unavailable);

        if (TryGetPreparedSnapshot(live.SessionId, live.ContextGeneration, out PreparedCompletionSnapshot? existing) &&
            existing is not null &&
            existing.ReadinessStage >= minimumStage)
        {
            return (existing, IntelligenceSnapshotStatus.Ready);
        }

        if (live.EffectivePath is null)
            return (null, IntelligenceSnapshotStatus.Unavailable);

        string key = BuildSingleFlightKey(live.SessionId, entry.InstanceNonce, live.ContextGeneration);
        Lazy<Task<PreparedCompletionSnapshot?>> lazyRefresh = _inFlightPreparedRefreshes.GetOrAdd(
            key,
            _ => CreateCoalescedRefreshLazy(key, entry, live.SessionId, live.ContextGeneration, discovery, warmProviders: false));

        Task<PreparedCompletionSnapshot?> refreshTask = lazyRefresh.Value;

        if (boundedWaitBudget <= TimeSpan.Zero)
            return (null, IntelligenceSnapshotStatus.Initializing);

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(boundedWaitBudget);
            PreparedCompletionSnapshot? built = await refreshTask.WaitAsync(waitCts.Token).ConfigureAwait(false);
            if (built is not null &&
                TryGetPreparedSnapshot(live.SessionId, live.ContextGeneration, out PreparedCompletionSnapshot? verified) &&
                verified is not null &&
                verified.ReadinessStage >= minimumStage)
            {
                return (verified, IntelligenceSnapshotStatus.Ready);
            }
            return (null, IntelligenceSnapshotStatus.Initializing);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Bounded wait budget elapsed; only consume a staged snapshot if it satisfies the requested minimumStage.
            // Manifest-dependent requests (WorkspaceEnriched) must NEVER report Ready from a ProviderReady-only snapshot.
            if (TryGetPreparedSnapshot(live.SessionId, live.ContextGeneration, out PreparedCompletionSnapshot? staged) &&
                staged is not null &&
                staged.ReadinessStage >= minimumStage)
            {
                return (staged, IntelligenceSnapshotStatus.Ready);
            }
            return (null, IntelligenceSnapshotStatus.Initializing);
        }
        catch (TimeoutException)
        {
            if (TryGetPreparedSnapshot(live.SessionId, live.ContextGeneration, out PreparedCompletionSnapshot? staged) &&
                staged is not null &&
                staged.ReadinessStage >= minimumStage)
            {
                return (staged, IntelligenceSnapshotStatus.Ready);
            }
            return (null, IntelligenceSnapshotStatus.Initializing);
        }
    }

    private Lazy<Task<PreparedCompletionSnapshot?>> CreateCoalescedRefreshLazy(
        string flightKey,
        SessionEntry expectedEntry,
        string sessionId,
        long expectedGeneration,
        ProviderKnowledgeDiscoveryService discovery,
        bool warmProviders)
    {
        Lazy<Task<PreparedCompletionSnapshot?>>? holder = null;
        holder = new Lazy<Task<PreparedCompletionSnapshot?>>(
            () => Task.Run(() => RunCoalescedPreparedRefreshAsync(flightKey, holder!, expectedEntry, sessionId, expectedGeneration, discovery, warmProviders)),
            LazyThreadSafetyMode.ExecutionAndPublication);
        return holder;
    }

    private async Task<PreparedCompletionSnapshot?> RunCoalescedPreparedRefreshAsync(
        string key,
        Lazy<Task<PreparedCompletionSnapshot?>> selfLazy,
        SessionEntry expectedEntry,
        string sessionId,
        long expectedGeneration,
        ProviderKnowledgeDiscoveryService discovery,
        bool warmProviders)
    {
        Interlocked.Increment(ref _preparedRefreshInvocationCount);
        int currentActive = Interlocked.Increment(ref _activeSingleFlightWorkers);
        UpdatePeakWorkerCount(currentActive);
        using var workerCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            Func<string, long, CancellationToken, Task>? hook = SingleFlightWorkerHookForTests;
            if (hook is not null)
                await hook(sessionId, expectedGeneration, workerCts.Token).ConfigureAwait(false);

            // Section 9: Stage 1 (ProviderReady) runs asynchronously off the caller/UI thread before
            // Stage 2/3 manifest discovery so cold provider completions become ready quickly with zero
            // synchronous filesystem work on the UI dispatcher.
            if (hook is null &&
                _sessions.TryGetValue(sessionId, out SessionEntry? stage1Entry) &&
                ReferenceEquals(stage1Entry, expectedEntry) &&
                stage1Entry.Snapshot.IsAlive &&
                stage1Entry.Snapshot.ContextGeneration == expectedGeneration &&
                stage1Entry.Snapshot.EffectivePath is not null)
            {
                TryPublishProviderReadySnapshot(stage1Entry, stage1Entry.Snapshot, discovery, ttl: null);
            }

            if (warmProviders &&
                _sessions.TryGetValue(sessionId, out SessionEntry? entry) &&
                ReferenceEquals(entry, expectedEntry) &&
                entry.Snapshot.IsAlive &&
                entry.Snapshot.ContextGeneration == expectedGeneration)
            {
                string? sessionPath = entry.Snapshot.EffectivePath;
                IReadOnlyList<string> untrustedRoots = GetSessionUntrustedRoots(sessionId);
                await discovery.WarmApprovedProvidersAsync(
                    sessionPath,
                    workerCts.Token,
                    untrustedRoots,
                    () => GetSessionUntrustedRoots(sessionId)).ConfigureAwait(false);
            }

            return await RefreshPreparedSnapshotCoreAsync(
                sessionId,
                expectedEntry,
                expectedGeneration,
                discovery,
                beforeCommitHookForTests: null,
                ttl: null,
                cancellationToken: workerCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _activeSingleFlightWorkers);
            // Exact-entry removal ensures a failed/cancelled flight never poisons future refreshes
            // and never evicts a newer flight entry.
            _inFlightPreparedRefreshes.TryRemove(new KeyValuePair<string, Lazy<Task<PreparedCompletionSnapshot?>>>(key, selfLazy));
        }
    }

    private void UpdatePeakWorkerCount(int observed)
    {
        while (true)
        {
            int prior = Volatile.Read(ref _peakSingleFlightWorkers);
            if (observed <= prior)
                return;
            if (Interlocked.CompareExchange(ref _peakSingleFlightWorkers, observed, prior) == prior)
                return;
        }
    }

    /// <summary>
    /// H7 (R-01): Watcher-driven manifest invalidation on active component/project roots.
    /// Invalidates cached workspace facts and active session PreparedCompletionSnapshots when a manifest
    /// file is edited in place, atomically replaced, deleted, or recreated, without requiring a CWD change,
    /// manual scan, restart, or 2-minute TTL expiry. Returns the number of live sessions invalidated.
    /// </summary>
    public int InvalidateManifestForPathChange(
        string? changedPath,
        ProviderKnowledgeDiscoveryService? discovery = null)
    {
        if (string.IsNullOrWhiteSpace(changedPath) || WorkspaceFactsCache.IsNetworkOrUncPath(changedPath))
            return 0;

        string trimmed = changedPath.Trim();
        string? manifestDir;
        try
        {
            string full = Path.GetFullPath(trimmed);
            if (Directory.Exists(full))
            {
                manifestDir = full;
            }
            else
            {
                if (!IsWatchedManifestPath(full))
                    return 0;
                manifestDir = Path.GetDirectoryName(full);
                // If .ulvo/manifest.toml changed, invalidate its parent project root too.
                if (!string.IsNullOrWhiteSpace(manifestDir) &&
                    string.Equals(Path.GetFileName(manifestDir), ".ulvo", StringComparison.OrdinalIgnoreCase))
                {
                    manifestDir = Path.GetDirectoryName(manifestDir) ?? manifestDir;
                }
            }
        }
        catch
        {
            return 0;
        }

        if (string.IsNullOrWhiteSpace(manifestDir))
            return 0;

        string normManifestDir = PathNormalizer.NormalizeForCompare(manifestDir);
        _factsCache.Invalidate(manifestDir);
        Interlocked.Increment(ref _topologyInvalidationStamp);
        InvalidateTopologyCacheForDirectory(normManifestDir);

        int invalidatedSessions = 0;
        var affectedEntries = new List<(SessionEntry Entry, string SessionId, string? TerminalCwd, long InvalidatedGeneration)>();
        foreach (KeyValuePair<string, SessionEntry> kv in _sessions)
        {
            SessionEntry entry = kv.Value;
            lock (entry.OutcomeLock)
            {
                SessionIntelligenceContextSnapshot snap = entry.Snapshot;
                if (!snap.IsAlive)
                    continue;

                bool cwdMatch = PathOverlapsDirectory(snap.TerminalCwd, normManifestDir);
                bool rootMatch = PathOverlapsDirectory(snap.OwningProjectRoot, normManifestDir);
                if (!cwdMatch && !rootMatch)
                    continue;

                if (!string.IsNullOrWhiteSpace(snap.TerminalCwd))
                    _factsCache.Invalidate(snap.TerminalCwd);
                if (!string.IsNullOrWhiteSpace(snap.OwningProjectRoot))
                    _factsCache.Invalidate(snap.OwningProjectRoot);

                // Phase 4A A1.5: Invalidate and bump generation under entry.OutcomeLock ONLY;
                // perform filesystem scan OUTSIDE the lock, then publish only if generation still matches.
                long nextGen = snap.ContextGeneration + 1;
                entry.Snapshot = snap with
                {
                    ContextGeneration = nextGen,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                };
                entry.PreparedSnapshot = null;
                affectedEntries.Add((entry, snap.SessionId, snap.TerminalCwd, nextGen));
                invalidatedSessions++;
            }
        }

        foreach (var item in affectedEntries)
        {
            WatcherScanHookForTests?.Invoke(item.SessionId);
            SessionWorkspaceFacts refreshedFacts = !string.IsNullOrWhiteSpace(item.TerminalCwd)
                ? _factsCache.GetOrScan(item.TerminalCwd)
                : SessionWorkspaceFacts.Empty;

            lock (item.Entry.OutcomeLock)
            {
                if (_sessions.TryGetValue(item.SessionId, out SessionEntry? currentEntry) &&
                    ReferenceEquals(currentEntry, item.Entry) &&
                    item.Entry.Snapshot.IsAlive &&
                    item.Entry.Snapshot.ContextGeneration == item.InvalidatedGeneration)
                {
                    item.Entry.Snapshot = item.Entry.Snapshot with
                    {
                        WorkspaceFacts = refreshedFacts,
                        UpdatedAtUtc = DateTimeOffset.UtcNow
                    };
                }
            }

            if (discovery is not null && !string.IsNullOrWhiteSpace(item.SessionId))
            {
                RequestBackgroundPreparedSnapshotRefresh(item.SessionId, discovery, warmProviders: false);
            }
        }

        return invalidatedSessions;
    }

    public static bool IsWatchedManifestPath(string fullPath)
    {
        string fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        if (fileName.Equals("package.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("package-lock.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("pnpm-lock.yaml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("pnpm-workspace.yaml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("yarn.lock", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("tsconfig.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("angular.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("requirements-dev.txt", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("uv.lock", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("poetry.lock", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("global.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("go.mod", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("pom.xml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("build.gradle", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("build.gradle.kts", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("compose.yaml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("compose.yml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("docker-compose.yml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("docker-compose.yaml", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("manifest.toml", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (fileName.StartsWith("vite.config.", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("next.config.", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string ext = Path.GetExtension(fileName);
        return ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathOverlapsDirectory(string? candidateDir, string normManifestDir)
    {
        if (string.IsNullOrWhiteSpace(candidateDir))
            return false;
        string normCand = PathNormalizer.NormalizeForCompare(candidateDir);
        if (string.IsNullOrEmpty(normCand))
            return false;
        return normCand.Equals(normManifestDir, StringComparison.OrdinalIgnoreCase) ||
               normCand.StartsWith(normManifestDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               normManifestDir.StartsWith(normCand + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds and commits an immutable PreparedCompletionSnapshot off the keystroke path (Sections 8 &amp; 9).
    /// Reuses shared provider capability knowledge across sessions and strictly validates IsAlive and
    /// ContextGeneration inside entry.OutcomeLock before publishing so closed or superseded sessions
    /// NEVER receive late background results (Scenario F).
    /// </summary>
    public async Task<PreparedCompletionSnapshot?> RefreshPreparedSnapshotAsync(
        string sessionId,
        ProviderKnowledgeDiscoveryService discovery,
        Func<CancellationToken, Task>? beforeCommitHookForTests = null,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return null;

        SessionIntelligenceContextSnapshot captured = entry.Snapshot;
        if (!captured.IsAlive)
            return null;

        return await RefreshPreparedSnapshotCoreAsync(
            captured.SessionId,
            entry,
            captured.ContextGeneration,
            discovery,
            beforeCommitHookForTests,
            ttl,
            cancellationToken).ConfigureAwait(false);
    }

    internal bool TryPublishProviderReadySnapshotForTests(string sessionId, ProviderKnowledgeDiscoveryService discovery)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return false;
        return TryPublishProviderReadySnapshot(entry, entry.Snapshot, discovery, ttl: null) is not null;
    }

    private PreparedCompletionSnapshot? TryPublishProviderReadySnapshot(
        SessionEntry expectedEntry,
        SessionIntelligenceContextSnapshot captured,
        ProviderKnowledgeDiscoveryService discovery,
        TimeSpan? ttl)
    {
        if (!captured.IsAlive || captured.EffectivePath is null)
            return null;

        IReadOnlyDictionary<string, CommandToolSpec> scoped = GetOrComputeSessionToolOverlay(captured.SessionId, discovery);
        var sessionAvail = new Dictionary<string, ProviderAvailabilityState>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, CommandToolSpec> kv in scoped)
        {
            sessionAvail[kv.Key] = kv.Value.Availability is CommandAvailabilityState.Installed or CommandAvailabilityState.Available
                ? ProviderAvailabilityState.ResolvableInSession
                : ProviderAvailabilityState.Unavailable;
        }

        DateTimeOffset stage1Now = DateTimeOffset.UtcNow;
        var providerOnly = new PreparedCompletionSnapshot(
            SessionId: captured.SessionId,
            ContextGeneration: captured.ContextGeneration,
            Status: IntelligenceSnapshotStatus.Ready,
            ProviderCapabilities: scoped,
            SessionExecutableAvailability: sessionAvail,
            ProjectManifest: ProjectManifestSnapshot.Empty,
            CapturedAtUtc: stage1Now,
            ExpiresAtUtc: stage1Now.Add(ttl ?? TimeSpan.FromMinutes(2)),
            ActiveComponent: null,
            ReadinessStage: PreparedSnapshotReadinessStage.ProviderReady);

        lock (expectedEntry.OutcomeLock)
        {
            if (_sessions.TryGetValue(captured.SessionId, out SessionEntry? cur) &&
                ReferenceEquals(cur, expectedEntry) &&
                expectedEntry.Snapshot.IsAlive &&
                expectedEntry.Snapshot.ContextGeneration == captured.ContextGeneration &&
                (expectedEntry.PreparedSnapshot is null ||
                 expectedEntry.PreparedSnapshot.ContextGeneration != captured.ContextGeneration ||
                 expectedEntry.PreparedSnapshot.ReadinessStage < PreparedSnapshotReadinessStage.ProviderReady))
            {
                expectedEntry.PreparedSnapshot = providerOnly;
                return providerOnly;
            }
        }

        return null;
    }

    private async Task<PreparedCompletionSnapshot?> RefreshPreparedSnapshotCoreAsync(
        string sessionId,
        SessionEntry expectedEntry,
        long expectedGeneration,
        ProviderKnowledgeDiscoveryService discovery,
        Func<CancellationToken, Task>? beforeCommitHookForTests,
        TimeSpan? ttl,
        CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(sessionId, out SessionEntry? entry) || !ReferenceEquals(entry, expectedEntry))
            return null;

        SessionIntelligenceContextSnapshot captured = entry.Snapshot;
        if (!captured.IsAlive || captured.ContextGeneration != expectedGeneration)
            return null;

        long capturedGen = captured.ContextGeneration;
        string? capturedCwd = captured.TerminalCwd;

        // Shared immutable provider capability overlay (never duplicated per pane)
        IReadOnlyDictionary<string, CommandToolSpec> sharedProviders = discovery.GetSharedDynamicProviderOverlay();
        IReadOnlyDictionary<string, CommandToolSpec> effectiveProviders = sharedProviders;

        // Session-specific executable availability map (R-04: unify Installed or Available across both branches)
        var sessionAvail = new Dictionary<string, ProviderAvailabilityState>(StringComparer.OrdinalIgnoreCase);
        if (captured.EffectivePath is not null)
        {
            IReadOnlyDictionary<string, CommandToolSpec> scoped = GetOrComputeSessionToolOverlay(captured.SessionId, discovery);
            effectiveProviders = scoped;
            foreach (KeyValuePair<string, CommandToolSpec> kv in scoped)
            {
                sessionAvail[kv.Key] = kv.Value.Availability is CommandAvailabilityState.Installed or CommandAvailabilityState.Available
                    ? ProviderAvailabilityState.ResolvableInSession
                    : ProviderAvailabilityState.Unavailable;
            }
        }
        else
        {
            // Unknown/missing session PATH must fail closed: never promote global descriptive provider overlay
            // as actionable session executable availability.
            effectiveProviders = ProviderKnowledgeDiscoveryService.FailClosedUnavailableOverlay;
            foreach (KeyValuePair<string, CommandToolSpec> kv in effectiveProviders)
            {
                sessionAvail[kv.Key] = kv.Value.Availability is CommandAvailabilityState.Installed or CommandAvailabilityState.Available
                    ? ProviderAvailabilityState.ResolvableInSession
                    : ProviderAvailabilityState.Unavailable;
            }
        }

        // Stage 1 (Progressive Initialization): Publish verified ProviderReady snapshot immediately
        // before expensive component/manifest discovery so provider-only queries (e.g. utavo/wctl/ulvo/wsctl)
        // succeed within the 35ms readiness wait without claiming component/manifest readiness.
        if (captured.EffectivePath is not null &&
            beforeCommitHookForTests is null &&
            !cancellationToken.IsCancellationRequested)
        {
            DateTimeOffset stage1Now = DateTimeOffset.UtcNow;
            var providerOnly = new PreparedCompletionSnapshot(
                SessionId: captured.SessionId,
                ContextGeneration: capturedGen,
                Status: IntelligenceSnapshotStatus.Ready,
                ProviderCapabilities: effectiveProviders,
                SessionExecutableAvailability: sessionAvail,
                ProjectManifest: ProjectManifestSnapshot.Empty,
                CapturedAtUtc: stage1Now,
                ExpiresAtUtc: stage1Now.Add(ttl ?? TimeSpan.FromMinutes(2)),
                ActiveComponent: null,
                ReadinessStage: PreparedSnapshotReadinessStage.ProviderReady);

            lock (entry.OutcomeLock)
            {
                if (_sessions.TryGetValue(captured.SessionId, out SessionEntry? cur) &&
                    ReferenceEquals(cur, expectedEntry) &&
                    entry.Snapshot.IsAlive &&
                    entry.Snapshot.ContextGeneration == capturedGen &&
                    (entry.PreparedSnapshot is null ||
                     entry.PreparedSnapshot.ContextGeneration != capturedGen ||
                     entry.PreparedSnapshot.ReadinessStage < PreparedSnapshotReadinessStage.ProviderReady))
                {
                    entry.PreparedSnapshot = providerOnly;
                }
            }
        }

        // Phase 4A A1.2: Resolve owning component root BEFORE scanning ProjectManifestSnapshot so nested CWDs
        // (e.g., frontend/src/components, backend/api/routes, backend/tests/unit) resolve authoritative component
        // manifests while preserving explicit RequiresComponentRootCwd metadata without silently changing CWD.
        DiscoveredComponentDescriptor? projectedActiveComponent = null;
        bool topologyWasPartial = false;
        if (!string.IsNullOrWhiteSpace(capturedCwd) && !cancellationToken.IsCancellationRequested)
        {
            AuthoritativeProjectMapping mapping = ResolveAuthoritativeProjectMapping(
                capturedCwd, captured.KnownProjects, captured.KnownUtavoProjectIds);
            string? registeredRoot = captured.OwningProjectRoot ?? mapping.OwningProjectRoot;
            string? discoveryRoot = !string.IsNullOrWhiteSpace(registeredRoot)
                ? registeredRoot
                : FullStackComponentDiscovery.TryResolveVerifiedUnregisteredDiscoveryRoot(capturedCwd, cancellationToken);

            if (!string.IsNullOrWhiteSpace(discoveryRoot) &&
                !WorkspaceFactsCache.IsNetworkOrUncPath(discoveryRoot) &&
                !StructuredCompletionService.HasReparsePointInPath(discoveryRoot) &&
                Directory.Exists(discoveryRoot))
            {
                FullStackWorkspaceTopology staticTopo = GetOrDiscoverStaticTopology(discoveryRoot, captured.ShellKind, cancellationToken);
                topologyWasPartial = staticTopo.IsPartial;
                DiscoveredComponentDescriptor? staticComp = FullStackComponentDiscovery.ResolveComponentForPath(staticTopo, capturedCwd);
                if (staticComp is not null)
                    projectedActiveComponent = FullStackComponentDiscovery.ProjectDescriptorForSession(staticComp, sessionAvail, captured.RuntimeBinding);
            }

            if (projectedActiveComponent is null &&
                !WorkspaceFactsCache.IsNetworkOrUncPath(capturedCwd) &&
                !StructuredCompletionService.HasReparsePointInPath(capturedCwd) &&
                Directory.Exists(capturedCwd))
            {
                DiscoveredComponentDescriptor staticSingle = FullStackComponentDiscovery.InspectComponentDirectory(
                    capturedCwd, workspaceRoot: registeredRoot, repositoryRoot: null, shell: captured.ShellKind,
                    sessionToolAvailability: null, verifiedRuntimeBinding: null);
                projectedActiveComponent = FullStackComponentDiscovery.ProjectDescriptorForSession(staticSingle, sessionAvail, captured.RuntimeBinding);
            }
        }

        // Scan the authoritative component root when resolved (falling back to capturedCwd only when no component root exists).
        string? manifestScanRoot = !string.IsNullOrWhiteSpace(projectedActiveComponent?.ComponentRoot) &&
                                   Directory.Exists(projectedActiveComponent.ComponentRoot)
            ? projectedActiveComponent.ComponentRoot
            : capturedCwd;

        ProjectManifestSnapshot manifest = !string.IsNullOrWhiteSpace(manifestScanRoot)
            ? ProjectManifestDiscovery.ScanDirectory(manifestScanRoot, captured.ShellKind)
            : ProjectManifestSnapshot.Empty;

        if (!string.IsNullOrWhiteSpace(capturedCwd) && !string.IsNullOrWhiteSpace(manifest.RootDirectory))
        {
            string normCwd = PathNormalizer.NormalizeForCompare(capturedCwd);
            string normManifestRoot = PathNormalizer.NormalizeForCompare(manifest.RootDirectory);
            bool requiresRootCwd = !string.IsNullOrEmpty(normCwd) &&
                                   !string.IsNullOrEmpty(normManifestRoot) &&
                                   !normCwd.Equals(normManifestRoot, StringComparison.OrdinalIgnoreCase);
            if (requiresRootCwd || manifest.ResolvedFromCwd is null)
            {
                manifest = manifest with
                {
                    RequiresComponentRootCwd = requiresRootCwd,
                    ResolvedFromCwd = capturedCwd
                };
            }
        }

        if (beforeCommitHookForTests is not null)
            await beforeCommitHookForTests(cancellationToken).ConfigureAwait(false);

        if (cancellationToken.IsCancellationRequested)
            return null;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        PreparedSnapshotReadinessStage finalStage = topologyWasPartial
            ? PreparedSnapshotReadinessStage.ComponentReady
            : PreparedSnapshotReadinessStage.WorkspaceEnriched;
        var built = new PreparedCompletionSnapshot(
            SessionId: captured.SessionId,
            ContextGeneration: capturedGen,
            Status: IntelligenceSnapshotStatus.Ready,
            ProviderCapabilities: effectiveProviders,
            SessionExecutableAvailability: sessionAvail,
            ProjectManifest: manifest,
            CapturedAtUtc: now,
            ExpiresAtUtc: now.Add(ttl ?? TimeSpan.FromMinutes(2)),
            ActiveComponent: projectedActiveComponent,
            ReadinessStage: finalStage);

        bool committed = false;
        lock (entry.OutcomeLock)
        {
            // Reject late background results if session closed, re-registered, or generation advanced while refreshing!
            if (!_sessions.TryGetValue(captured.SessionId, out SessionEntry? currentEntry) ||
                !ReferenceEquals(currentEntry, expectedEntry) ||
                !entry.Snapshot.IsAlive ||
                entry.Snapshot.ContextGeneration != capturedGen)
            {
                return null;
            }
            if (entry.PreparedSnapshot is not null &&
                entry.PreparedSnapshot.ContextGeneration == capturedGen &&
                entry.PreparedSnapshot.ReadinessStage > finalStage)
            {
                return entry.PreparedSnapshot;
            }

            entry.PreparedSnapshot = built;
            committed = true;
        }

        if (committed)
        {
            try { PreparedSnapshotUpdated?.Invoke(captured.SessionId); } catch { }
        }

        return built;
    }

    /// <summary>
    /// Projects the minimum multi-runtime context envelope from a session's authoritative snapshot (Section 12).
    /// Phase 3.1 Sec 10 &amp; 11:
    /// - Shared topology cache stores ONLY static repository topology; runtime availability and ULVO binding
    ///   are projected independently per session in memory.
    /// - When allowSynchronousScan is false (mandatory for UI thread calls), performs ZERO filesystem scans,
    ///   reusing prepared snapshots and cached static topology only, and returns explicit status
    ///   ("Detecting...", "Refreshing...", "Unknown", "Unavailable") on miss/stale.
    /// </summary>
    public MultiRuntimeContextEnvelope? GetMultiRuntimeContextEnvelope(
        string? sessionId,
        string? workspaceRoot = null,
        string? selectedFile = null,
        string? developmentService = null,
        bool allowSynchronousScan = true,
        ProviderKnowledgeDiscoveryService? discoveryForBackgroundRefresh = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId.Trim(), out SessionEntry? entry))
            return null;

        SessionIntelligenceContextSnapshot snap = entry.Snapshot;
        if (!snap.IsAlive)
            return null;

        AuthoritativeProjectMapping mapping = ResolveAuthoritativeProjectMapping(
            snap.TerminalCwd, snap.KnownProjects, snap.KnownUtavoProjectIds);

        PreparedCompletionSnapshot? prepared = entry.PreparedSnapshot;
        bool preparedFresh = prepared is not null && prepared.IsFreshFor(snap.ContextGeneration, DateTimeOffset.UtcNow);
        IReadOnlyDictionary<string, ProviderAvailabilityState>? sessionAvail = preparedFresh
            ? prepared!.SessionExecutableAvailability
            : null;
        string? effectiveWorkspaceRoot = workspaceRoot ?? snap.OwningProjectRoot ?? mapping.OwningProjectRoot;
        DiscoveredComponentDescriptor? activeComp = null;
        string? discoveryStatus = null;

        if (!allowSynchronousScan)
        {
            // Strictly non-blocking UI path: ZERO Directory.Exists, ZERO disk scans.
            if (preparedFresh && prepared!.ActiveComponent is not null)
            {
                activeComp = FullStackComponentDiscovery.ProjectDescriptorForSession(
                    prepared.ActiveComponent, sessionAvail, snap.RuntimeBinding);
            }
            else if (!string.IsNullOrWhiteSpace(snap.TerminalCwd) && !string.IsNullOrWhiteSpace(effectiveWorkspaceRoot))
            {
                FullStackWorkspaceTopology? cachedStatic = TryGetCachedStaticTopology(effectiveWorkspaceRoot, snap.ShellKind);
                if (cachedStatic is not null)
                {
                    DiscoveredComponentDescriptor? staticComp = FullStackComponentDiscovery.ResolveComponentForPath(cachedStatic, snap.TerminalCwd);
                    if (staticComp is not null)
                        activeComp = FullStackComponentDiscovery.ProjectDescriptorForSession(staticComp, sessionAvail, snap.RuntimeBinding);
                }
            }

            if (activeComp is null &&
                snap.WorkspaceFacts.ActiveComponent is not null &&
                (prepared is not null || snap.WorkspaceFacts.ActiveComponent.PrimaryEcosystem is not ("generic" or "unknown")))
            {
                activeComp = FullStackComponentDiscovery.ProjectDescriptorForSession(
                    snap.WorkspaceFacts.ActiveComponent, sessionAvail, snap.RuntimeBinding);
            }

            if (activeComp is null)
            {
                if (string.IsNullOrWhiteSpace(snap.TerminalCwd) || WorkspaceFactsCache.IsNetworkOrUncPath(snap.TerminalCwd))
                {
                    discoveryStatus = "Unavailable";
                }
                else
                {
                    string flightKey = BuildSingleFlightKey(snap.SessionId, entry.InstanceNonce, snap.ContextGeneration);
                    bool alreadyInFlight = _inFlightPreparedRefreshes.ContainsKey(flightKey);
                    if (discoveryForBackgroundRefresh is not null)
                        RequestBackgroundPreparedSnapshotRefresh(snap.SessionId, discoveryForBackgroundRefresh, warmProviders: false);

                    discoveryStatus = alreadyInFlight || discoveryForBackgroundRefresh is not null
                        ? (prepared is not null ? "Refreshing..." : "Detecting...")
                        : "Unknown";
                }
            }
        }
        else
        {
            // Synchronous/background resolution path: read pure static topology from shared cache, then project
            // THIS session's runtime availability and ULVO binding independently in memory (Sec 10).
            if (!string.IsNullOrWhiteSpace(snap.TerminalCwd) &&
                !string.IsNullOrWhiteSpace(effectiveWorkspaceRoot) &&
                !WorkspaceFactsCache.IsNetworkOrUncPath(effectiveWorkspaceRoot) &&
                Directory.Exists(effectiveWorkspaceRoot))
            {
                FullStackWorkspaceTopology staticTopo = GetOrDiscoverStaticTopology(effectiveWorkspaceRoot, snap.ShellKind);
                DiscoveredComponentDescriptor? staticComp = FullStackComponentDiscovery.ResolveComponentForPath(staticTopo, snap.TerminalCwd);
                if (staticComp is not null)
                    activeComp = FullStackComponentDiscovery.ProjectDescriptorForSession(staticComp, sessionAvail, snap.RuntimeBinding);
            }

            if (activeComp is null && !string.IsNullOrWhiteSpace(snap.TerminalCwd))
            {
                DiscoveredComponentDescriptor staticSingle = FullStackComponentDiscovery.InspectComponentDirectory(
                    snap.TerminalCwd,
                    workspaceRoot: effectiveWorkspaceRoot,
                    repositoryRoot: null,
                    shell: snap.ShellKind,
                    sessionToolAvailability: null,
                    verifiedRuntimeBinding: null);
                activeComp = FullStackComponentDiscovery.ProjectDescriptorForSession(staticSingle, sessionAvail, snap.RuntimeBinding);
            }
            else if (activeComp is null && snap.WorkspaceFacts.ActiveComponent is not null)
            {
                activeComp = FullStackComponentDiscovery.ProjectDescriptorForSession(
                    snap.WorkspaceFacts.ActiveComponent, sessionAvail, snap.RuntimeBinding);
            }
        }

        string? resolvedDevService = developmentService ??
            (activeComp?.DeclaredServices.Count > 0
                ? $"{activeComp.DeclaredServices[0].ServiceName} (declared static)"
                : null);

        return new MultiRuntimeContextEnvelope(
            WorkspaceRoot: effectiveWorkspaceRoot,
            ComponentRoot: activeComp?.ComponentRoot ?? snap.WorkspaceFacts.RootDirectory ?? snap.TerminalCwd,
            AssignedProjectId: mapping.OwningProjectId,
            AssignedProjectRoot: mapping.OwningProjectRoot,
            SelectedFile: selectedFile,
            TerminalCwd: snap.TerminalCwd,
            RuntimeBinding: snap.RuntimeBinding,
            DevelopmentService: resolvedDevService,
            VerificationScope: mapping.VerificationProjectId,
            RepositoryRoot: activeComp?.RepositoryRoot,
            ActiveComponent: activeComp,
            ComponentBadgeLabel: activeComp?.ShortBadgeLabel ?? discoveryStatus,
            ComponentDiscoveryStatus: discoveryStatus,
            DevelopmentServices: entry.DevelopmentServices);
    }

    private FullStackWorkspaceTopology? TryGetCachedStaticTopology(string workspaceRoot, CompletionShellKind shell)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || WorkspaceFactsCache.IsNetworkOrUncPath(workspaceRoot))
            return null;

        string normRoot = PathNormalizer.NormalizeForCompare(workspaceRoot);
        string cacheKey = $"{normRoot}|{shell}";
        long currentStamp = Volatile.Read(ref _topologyInvalidationStamp);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (_topologyCache.TryGetValue(cacheKey, out var cached) &&
            cached.InvalidationStamp == currentStamp &&
            now - cached.CapturedAtUtc < TimeSpan.FromMinutes(2))
        {
            return cached.Topology;
        }
        return null;
    }

    private FullStackWorkspaceTopology GetOrDiscoverStaticTopology(
        string workspaceRoot,
        CompletionShellKind shell,
        CancellationToken cancellationToken = default)
    {
        string normRoot = PathNormalizer.NormalizeForCompare(workspaceRoot);
        string cacheKey = $"{normRoot}|{shell}";
        long currentStamp = Volatile.Read(ref _topologyInvalidationStamp);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (_topologyCache.TryGetValue(cacheKey, out var cached) &&
            cached.InvalidationStamp == currentStamp &&
            now - cached.CapturedAtUtc < TimeSpan.FromMinutes(2))
        {
            return cached.Topology;
        }

        // Phase 3.1 Sec 10: Cache ONLY pure static repository topology (null session availability / null runtime binding).
        FullStackWorkspaceTopology fresh = FullStackComponentDiscovery.DiscoverWorkspaceComponents(
            workspaceRoot,
            maxDepth: 2,
            maxComponents: 24,
            shell: shell,
            sessionToolAvailability: null,
            verifiedRuntimeBinding: null,
            maxDirectoriesVisited: 128,
            cancellationToken: cancellationToken);

        if (_topologyCache.Count >= 32)
            _topologyCache.Clear();

        _topologyCache[cacheKey] = (currentStamp, now, fresh);
        return fresh;
    }

    private void InvalidateTopologyCacheForDirectory(string normManifestDir)
    {
        foreach (string key in _topologyCache.Keys.ToArray())
        {
            int pipe = key.IndexOf('|');
            string root = pipe > 0 ? key[..pipe] : key;
            if (PathOverlapsDirectory(root, normManifestDir))
                _topologyCache.TryRemove(key, out _);
        }
    }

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
