using System.Collections.Concurrent;

namespace WorkCtlNext.Workspace;

/// <summary>
/// Dynamic incremental workspace knowledge updater backed by FileSystemWatcher with debouncing,
/// event coalescing, bounded pending queue, excluded-directory pre-filtering, overflow recovery,
/// and explicit bounded reconciliation.
/// </summary>
public sealed class WorkspaceWatcherService : IDisposable
{
    public const int MaxPendingEvents = 512;

    private readonly WorkspaceDiscoveryEngine _discovery;
    private readonly WorkspaceExclusionPolicy _policy;
    private readonly WorkspaceKnowledgeIndexStore _store;
    private readonly IReadOnlyList<string> _managedRoots;
    private readonly string? _wsctlWorkspaceJsonPath;
    private readonly int _debounceMs;

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, byte> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private Timer? _debounceTimer;
    private volatile bool _overflowOccurred;
    private volatile bool _disposed;
    private WorkspaceIndexSnapshot _current;

    public event Action<WorkspaceIndexSnapshot>? SnapshotUpdated;
    public event Action<IReadOnlyList<string>>? PathsChanged;

    public WorkspaceIndexSnapshot CurrentSnapshot
    {
        get { lock (_sync) return _current; }
    }

    public int OverflowCount { get; private set; }
    public int ReconciliationCount { get; private set; }

    public WorkspaceWatcherService(
        IReadOnlyList<string> managedRoots,
        WorkspaceKnowledgeIndexStore store,
        WorkspaceExclusionPolicy? policy = null,
        string? wsctlWorkspaceJsonPath = null,
        int debounceMs = 150)
    {
        _managedRoots = managedRoots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.GetFullPath(r.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _store = store;
        _policy = policy ?? new WorkspaceExclusionPolicy();
        _discovery = new WorkspaceDiscoveryEngine(_policy);
        _wsctlWorkspaceJsonPath = wsctlWorkspaceJsonPath;
        _debounceMs = Math.Clamp(debounceMs, 25, 5000);
        _current = _store.Load(_managedRoots).Snapshot;
    }

    public WorkspaceIndexSnapshot ReconcileNow(CancellationToken cancellationToken = default)
    {
        if (_disposed) return CurrentSnapshot;

        WorkspaceIndexSnapshot fresh = _discovery.Discover(
            _managedRoots,
            _wsctlWorkspaceJsonPath,
            _store.IndexFilePath,
            cancellationToken);

        lock (_sync)
        {
            _current = fresh;
            ReconciliationCount++;
        }

        _store.Save(fresh);
        SnapshotUpdated?.Invoke(fresh);
        return fresh;
    }

    public void StartWatching()
    {
        if (_disposed) return;
        StopWatching();

        foreach (string root in _managedRoots)
        {
            if (!Directory.Exists(root))
                continue;

            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                InternalBufferSize = 32 * 1024,
                EnableRaisingEvents = true
            };

            watcher.Created += (_, e) => OnFsEvent(root, e.FullPath);
            watcher.Changed += (_, e) => OnFsEvent(root, e.FullPath);
            watcher.Deleted += (_, e) => OnFsEvent(root, e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                OnFsEvent(root, e.OldFullPath);
                OnFsEvent(root, e.FullPath);
            };
            watcher.Error += (_, _) => SimulateOrHandleWatcherOverflow();

            _watchers.Add(watcher);
        }
    }

    public void StopWatching()
    {
        foreach (FileSystemWatcher w in _watchers)
        {
            try
            {
                w.EnableRaisingEvents = false;
                w.Dispose();
            }
            catch { }
        }
        _watchers.Clear();
    }

    /// <summary>
    /// Marks overflow state and triggers bounded reconciliation (also callable by tests to verify overflow recovery).
    /// </summary>
    public void SimulateOrHandleWatcherOverflow()
    {
        if (_disposed) return;
        _overflowOccurred = true;
        lock (_sync)
        {
            OverflowCount++;
            _current = _current with { State = WorkspaceIndexState.Updating };
        }
        ScheduleDebouncedFlush();
    }

    private void OnFsEvent(string managedRoot, string fullPath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(fullPath))
            return;

        // Pre-filter excluded dependency trees and sensitive files before enqueueing
        if (_policy.IsPathInsideExcludedDirectory(fullPath, managedRoot) || _policy.IsSensitiveFile(fullPath))
            return;

        if (_pendingPaths.Count >= MaxPendingEvents)
        {
            SimulateOrHandleWatcherOverflow();
            return;
        }

        _pendingPaths[fullPath] = 0;
        ScheduleDebouncedFlush();
    }

    private void ScheduleDebouncedFlush()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ => FlushPendingEvents(), null, _debounceMs, Timeout.Infinite);
        }
    }

    public void FlushPendingEvents()
    {
        if (_disposed) return;
        bool hadOverflow = _overflowOccurred;
        _overflowOccurred = false;
        string[] drainedPaths = _pendingPaths.Keys.ToArray();
        int drained = drainedPaths.Length;
        _pendingPaths.Clear();

        if (!hadOverflow && drained == 0)
            return;

        if (drainedPaths.Length > 0)
        {
            try
            {
                PathsChanged?.Invoke(drainedPaths);
            }
            catch
            {
            }
        }

        try
        {
            ReconcileNow();
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _current = _current with
                {
                    State = WorkspaceIndexState.Error,
                    LastError = $"Incremental update failed: {ex.Message}"
                };
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatching();
        lock (_sync)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
    }
}
