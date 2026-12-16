using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace WorkCtlNext.Observability;

public sealed record TelemetryLoggerStats(
    string SessionId,
    string LogDirectory,
    long EmittedCount,
    long WrittenCount,
    long DroppedCount,
    long FilteredOutCount,
    int RecentBufferCount,
    long CurrentStorageBytes,
    int RetainedFileCount);

/// <summary>
/// Bounded, non-blocking local observability logger writing structured JSON Lines (.jsonl)
/// outside the Git repository (%LOCALAPPDATA%\WorkCtl\logs\). Uses a bounded background Channel
/// so terminal input is NEVER blocked on disk writes; enforces file rotation, retention, and
/// total storage budget; tracks dropped events explicitly when the queue is saturated.
/// </summary>
public sealed class WorkCtlTelemetryLogger : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _logDirectory;
    private readonly long _maxFileBytes;
    private readonly long _maxTotalStorageBytes;
    private readonly int _maxRetainedFiles;
    private readonly int _maxRecentInMemory;
    private readonly Channel<WorkCtlDiagnosticEvent> _channel;
    private readonly ConcurrentQueue<WorkCtlDiagnosticEvent> _recent = new();
    private readonly Task _writerTask;
    private readonly CancellationTokenSource _cts = new();

    private long _emittedCount;
    private long _writtenCount;
    private long _droppedCount;
    private long _filteredOutCount;
    private volatile TelemetryPrivacyPolicy _policy;
    private volatile bool _disposed;

    public string SessionId { get; } = $"sess-{Guid.NewGuid():N}"[..17];
    public string LogDirectory => _logDirectory;

    public TelemetryPrivacyPolicy Policy
    {
        get => _policy;
        set => _policy = value ?? new TelemetryPrivacyPolicy();
    }

    public WorkCtlTelemetryLogger(
        string? explicitLogDirectory = null,
        TelemetryPrivacyPolicy? policy = null,
        int queueCapacity = 1024,
        long maxFileBytes = 2 * 1024 * 1024,
        long maxTotalStorageBytes = 32 * 1024 * 1024,
        int maxRetainedFiles = 14,
        int maxRecentInMemory = 250)
    {
        _policy = policy ?? new TelemetryPrivacyPolicy();
        _maxFileBytes = Math.Clamp(maxFileBytes, 4 * 1024, 64 * 1024 * 1024);
        _maxTotalStorageBytes = Math.Clamp(maxTotalStorageBytes, _maxFileBytes, 256 * 1024 * 1024);
        _maxRetainedFiles = Math.Clamp(maxRetainedFiles, 1, 90);
        _maxRecentInMemory = Math.Clamp(maxRecentInMemory, 16, 1000);

        if (!string.IsNullOrWhiteSpace(explicitLogDirectory))
        {
            _logDirectory = Path.GetFullPath(explicitLogDirectory.Trim());
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _logDirectory = Path.Combine(localAppData, "WorkCtl", "logs");
        }

        int boundedCap = Math.Clamp(queueCapacity, 16, 4096);
        _channel = Channel.CreateBounded<WorkCtlDiagnosticEvent>(new BoundedChannelOptions(boundedCap)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        _writerTask = Task.Run(() => ProcessQueueAsync(_cts.Token));
    }

    public static string NewCorrelationId() => $"corr-{Guid.NewGuid():N}"[..17];

    /// <summary>
    /// Enqueues a structured diagnostic event without blocking the calling thread.
    /// Returns false if filtered by privacy policy or dropped due to full queue.
    /// </summary>
    public bool Emit(
        string component,
        TelemetryCategory category,
        DiagnosticSeverity severity,
        string eventName,
        string outcome,
        long? durationMs = null,
        string? correlationId = null,
        string? operationId = null,
        string? errorClassification = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        if (_disposed)
            return false;

        if (!_policy.IsCategoryAllowed(category))
        {
            Interlocked.Increment(ref _filteredOutCount);
            return false;
        }

        var ev = new WorkCtlDiagnosticEvent(
            SchemaVersion: WorkCtlDiagnosticEvent.CurrentSchemaVersion,
            EventId: $"ev-{Guid.NewGuid():N}"[..15],
            TimestampUtc: DateTimeOffset.UtcNow,
            Severity: severity,
            Component: string.IsNullOrWhiteSpace(component) ? "workctl" : TelemetryPrivacyPolicy.SanitizeText(component.Trim(), 64),
            Category: category,
            SessionId: SessionId,
            CorrelationId: correlationId,
            OperationId: operationId,
            EventName: string.IsNullOrWhiteSpace(eventName) ? "event" : TelemetryPrivacyPolicy.SanitizeText(eventName.Trim(), 128),
            DurationMs: durationMs,
            Outcome: string.IsNullOrWhiteSpace(outcome) ? "ok" : TelemetryPrivacyPolicy.SanitizeText(outcome.Trim(), 64),
            ErrorClassification: string.IsNullOrWhiteSpace(errorClassification) ? null : TelemetryPrivacyPolicy.SanitizeText(errorClassification.Trim(), 128),
            Metadata: TelemetryPrivacyPolicy.SanitizeMetadata(metadata));

        Interlocked.Increment(ref _emittedCount);
        _recent.Enqueue(ev);
        while (_recent.Count > _maxRecentInMemory && _recent.TryDequeue(out _)) { }

        if (!_channel.Writer.TryWrite(ev))
        {
            Interlocked.Increment(ref _droppedCount);
            return false;
        }

        return true;
    }

    public IReadOnlyList<WorkCtlDiagnosticEvent> GetRecentEvents(
        string? componentFilter = null,
        DiagnosticSeverity? minSeverity = null,
        string? search = null,
        int limit = 100)
    {
        int cap = Math.Clamp(limit, 1, 500);
        IEnumerable<WorkCtlDiagnosticEvent> q = _recent.ToArray().Reverse();
        if (!string.IsNullOrWhiteSpace(componentFilter))
            q = q.Where(e => e.Component.Equals(componentFilter.Trim(), StringComparison.OrdinalIgnoreCase));
        if (minSeverity.HasValue)
            q = q.Where(e => e.Severity >= minSeverity.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            string s = search.Trim();
            q = q.Where(e =>
                e.EventName.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                e.Component.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                e.Outcome.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                (e.ErrorClassification is not null && e.ErrorClassification.Contains(s, StringComparison.OrdinalIgnoreCase)));
        }
        return q.Take(cap).ToList();
    }

    public TelemetryLoggerStats GetStats()
    {
        long totalBytes = 0;
        int fileCount = 0;
        if (Directory.Exists(_logDirectory))
        {
            foreach (FileInfo fi in new DirectoryInfo(_logDirectory).EnumerateFiles("workctl-*.jsonl"))
            {
                totalBytes += fi.Length;
                fileCount++;
            }
        }

        return new TelemetryLoggerStats(
            SessionId: SessionId,
            LogDirectory: _logDirectory,
            EmittedCount: Interlocked.Read(ref _emittedCount),
            WrittenCount: Interlocked.Read(ref _writtenCount),
            DroppedCount: Interlocked.Read(ref _droppedCount),
            FilteredOutCount: Interlocked.Read(ref _filteredOutCount),
            RecentBufferCount: _recent.Count,
            CurrentStorageBytes: totalBytes,
            RetainedFileCount: fileCount);
    }

    public bool ExportSanitizedDiagnostics(string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
            return false;

        string fullDest = Path.GetFullPath(destinationPath);
        string? dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        TelemetryLoggerStats localStats = GetStats();
        string redactedLogDirectory = RedactExportLogDirectory(localStats.LogDirectory);
        var bundle = new
        {
            schemaVersion = 1,
            exportedUtc = DateTimeOffset.UtcNow,
            sessionId = SessionId,
            externalTelemetryEnabled = false,
            stats = new
            {
                localStats.SessionId,
                logDirectory = redactedLogDirectory,
                localStats.EmittedCount,
                localStats.WrittenCount,
                localStats.DroppedCount,
                localStats.FilteredOutCount,
                localStats.RecentBufferCount,
                localStats.CurrentStorageBytes,
                localStats.RetainedFileCount
            },
            recentEvents = GetRecentEvents(limit: 200)
        };

        File.WriteAllText(fullDest, JsonSerializer.Serialize(bundle, new JsonSerializerOptions(JsonOpts) { WriteIndented = true }), Encoding.UTF8);
        return true;
    }

    private static string RedactExportLogDirectory(string? logDirectory)
    {
        if (string.IsNullOrWhiteSpace(logDirectory))
            return string.Empty;

        try
        {
            string fullLogDir = Path.GetFullPath(logDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            bool underLocalWorkCtl = !string.IsNullOrWhiteSpace(localAppData) &&
                IsSameOrSubPath(fullLogDir, Path.Combine(localAppData, "WorkCtl"));
            bool underUserProfile = !string.IsNullOrWhiteSpace(userProfile) &&
                IsSameOrSubPath(fullLogDir, userProfile);

            if (!underLocalWorkCtl && !underUserProfile)
                return "<CUSTOM_LOG_DIR>";
        }
        catch
        {
            return "<CUSTOM_LOG_DIR>";
        }

        return WorkCtlNext.Core.DiagnosticsRedactor.RedactPath(logDirectory);
    }

    private static bool IsSameOrSubPath(string candidate, string root)
    {
        string normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(candidate, normRoot, StringComparison.OrdinalIgnoreCase))
            return true;
        return candidate.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public int ClearRetainedLogs()
    {
        int deleted = 0;
        if (!Directory.Exists(_logDirectory))
            return 0;

        foreach (string file in Directory.EnumerateFiles(_logDirectory, "workctl-*.jsonl"))
        {
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch { }
        }
        return deleted;
    }

    public async Task FlushAsync(TimeSpan? timeout = null)
    {
        if (_disposed) return;
        _channel.Writer.TryComplete();
        Task waitTask = _writerTask;
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(3);
        await Task.WhenAny(waitTask, Task.Delay(limit)).ConfigureAwait(false);
    }

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        try
        {
            await foreach (WorkCtlDiagnosticEvent ev in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                WriteEventSafe(ev);
            }
        }
        catch (OperationCanceledException)
        {
            // Drain any already queued items on graceful shutdown
            while (_channel.Reader.TryRead(out WorkCtlDiagnosticEvent? ev))
                WriteEventSafe(ev);
        }
    }

    private void WriteEventSafe(WorkCtlDiagnosticEvent ev)
    {
        try
        {
            Directory.CreateDirectory(_logDirectory);
            string activeFile = ResolveActiveLogFile();
            string line = JsonSerializer.Serialize(ev, JsonOpts) + Environment.NewLine;

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    using var fs = new FileStream(activeFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    using var sw = new StreamWriter(fs, new UTF8Encoding(false));
                    sw.Write(line);
                    sw.Flush();
                    Interlocked.Increment(ref _writtenCount);
                    break;
                }
                catch (IOException) when (attempt < 3)
                {
                    Thread.Sleep(15 * attempt);
                }
            }

            EnforceRetentionAndBudget();
        }
        catch
        {
            Interlocked.Increment(ref _droppedCount);
        }
    }

    private string ResolveActiveLogFile()
    {
        string dateStamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd");
        string baseFile = Path.Combine(_logDirectory, $"workctl-{dateStamp}.jsonl");
        if (!File.Exists(baseFile) || new FileInfo(baseFile).Length < _maxFileBytes)
            return baseFile;

        for (int seq = 1; seq <= 99; seq++)
        {
            string rotated = Path.Combine(_logDirectory, $"workctl-{dateStamp}-{seq:D2}.jsonl");
            if (!File.Exists(rotated) || new FileInfo(rotated).Length < _maxFileBytes)
                return rotated;
        }
        return baseFile;
    }

    private void EnforceRetentionAndBudget()
    {
        try
        {
            List<FileInfo> files = new DirectoryInfo(_logDirectory)
                .EnumerateFiles("workctl-*.jsonl")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            // Retention count cap
            for (int i = _maxRetainedFiles; i < files.Count; i++)
            {
                try { files[i].Delete(); } catch { }
            }

            // Storage budget cap (delete oldest beyond budget while keeping at least the active file)
            List<FileInfo> remaining = files.Take(_maxRetainedFiles).ToList();
            long total = remaining.Sum(f => f.Length);
            for (int i = remaining.Count - 1; i >= 1 && total > _maxTotalStorageBytes; i--)
            {
                try
                {
                    long len = remaining[i].Length;
                    remaining[i].Delete();
                    total -= len;
                }
                catch { }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _channel.Writer.TryComplete();
        try { _writerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Cancel();
        _cts.Dispose();
    }
}
