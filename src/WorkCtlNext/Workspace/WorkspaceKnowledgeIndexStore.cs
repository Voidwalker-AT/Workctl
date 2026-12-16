using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WorkCtlNext.Workspace;

public sealed record WorkspaceIndexLoadResult(
    WorkspaceIndexSnapshot Snapshot,
    bool LoadedFromDisk,
    bool WasCorruptedAndQuarantined,
    string? QuarantinePath,
    string? Warning);

public sealed record WorkspaceIndexSaveResult(
    bool Saved,
    long EffectiveGeneration,
    bool StaleOverwritePrevented,
    string? Warning = null);

/// <summary>
/// Lightweight local derived index store persisted outside the Git repository under
/// %LOCALAPPDATA%\WorkCtl\workspace_index.json (or an isolated test path).
/// Uses a short-lived cross-process named Mutex (ONLY around JSON read/write, never during discovery),
/// optimistic Generation checking, and atomic temp-file replacement so GUI and CLI processes can
/// read and update concurrently without partial reads, corrupted JSON, or stale overwrites.
/// Rebuildable derived cache only; never authoritative over WSCTL, ULVO, UTAVO, or Git.
/// </summary>
public sealed class WorkspaceKnowledgeIndexStore
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string IndexFilePath { get; }
    public string IndexDirectory { get; }
    private readonly string _mutexName;

    public WorkspaceKnowledgeIndexStore(string? explicitIndexFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitIndexFilePath))
        {
            IndexFilePath = Path.GetFullPath(explicitIndexFilePath.Trim());
            IndexDirectory = Path.GetDirectoryName(IndexFilePath) ?? Environment.CurrentDirectory;
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            IndexDirectory = Path.Combine(localAppData, "WorkCtl");
            IndexFilePath = Path.Combine(IndexDirectory, "workspace_index.json");
        }

        byte[] pathHash = SHA256.HashData(Encoding.UTF8.GetBytes(IndexFilePath.ToLowerInvariant()));
        _mutexName = $"Local\\WorkCtl_WsIndex_{Convert.ToHexString(pathHash)[..16]}";
    }

    public WorkspaceIndexLoadResult Load(IReadOnlyList<string>? fallbackManagedRoots = null)
    {
        return WithCrossProcessLock(() => LoadUnlocked(fallbackManagedRoots));
    }

    private WorkspaceIndexLoadResult LoadUnlocked(IReadOnlyList<string>? fallbackManagedRoots)
    {
        if (!File.Exists(IndexFilePath))
        {
            return new WorkspaceIndexLoadResult(
                WorkspaceIndexSnapshot.Empty(fallbackManagedRoots, IndexFilePath),
                LoadedFromDisk: false,
                WasCorruptedAndQuarantined: false,
                QuarantinePath: null,
                Warning: null);
        }

        try
        {
            string raw = ReadAllTextWithRetry(IndexFilePath);
            if (string.IsNullOrWhiteSpace(raw))
                return Quarantine("Workspace index was empty; quarantined for rebuild.", fallbackManagedRoots);

            WorkspaceIndexSnapshot? snap = JsonSerializer.Deserialize<WorkspaceIndexSnapshot>(raw, SerializerOptions);
            if (snap is null || snap.Records is null || snap.SchemaVersion != WorkspaceIndexSnapshot.CurrentSchemaVersion)
                return Quarantine("Workspace index schema mismatch or null payload; quarantined for rebuild.", fallbackManagedRoots);

            return new WorkspaceIndexLoadResult(
                snap with { IndexFilePath = IndexFilePath },
                LoadedFromDisk: true,
                WasCorruptedAndQuarantined: false,
                QuarantinePath: null,
                Warning: null);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return Quarantine($"Workspace index corrupted ({ex.Message}); quarantined for rebuild.", fallbackManagedRoots);
        }
    }

    public WorkspaceIndexSaveResult Save(WorkspaceIndexSnapshot snapshot, long? expectedGeneration = null, bool forceOverwrite = false)
    {
        return WithCrossProcessLock(() =>
        {
            Directory.CreateDirectory(IndexDirectory);

            long diskGeneration = 0;
            if (File.Exists(IndexFilePath))
            {
                try
                {
                    string existingRaw = ReadAllTextWithRetry(IndexFilePath);
                    WorkspaceIndexSnapshot? existing = JsonSerializer.Deserialize<WorkspaceIndexSnapshot>(existingRaw, SerializerOptions);
                    if (existing is not null && existing.SchemaVersion == WorkspaceIndexSnapshot.CurrentSchemaVersion)
                        diskGeneration = existing.Generation;
                }
                catch
                {
                    // Existing file is corrupt/unreadable; allow atomic overwrite
                }
            }

            if (!forceOverwrite && expectedGeneration.HasValue && diskGeneration > expectedGeneration.Value)
            {
                return new WorkspaceIndexSaveResult(
                    Saved: false,
                    EffectiveGeneration: diskGeneration,
                    StaleOverwritePrevented: true,
                    Warning: $"Skipped stale index write (expected generation {expectedGeneration.Value}, disk generation {diskGeneration}).");
            }

            long nextGen = Math.Max(diskGeneration, snapshot.Generation) + 1;
            WorkspaceIndexSnapshot toWrite = snapshot with
            {
                IndexFilePath = IndexFilePath,
                Generation = nextGen
            };

            string tempPath = Path.Combine(IndexDirectory, $".workspace_index.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
            try
            {
                string json = JsonSerializer.Serialize(toWrite, SerializerOptions);
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
                using (var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }

                MoveWithRetry(tempPath, IndexFilePath);
                return new WorkspaceIndexSaveResult(Saved: true, EffectiveGeneration: nextGen, StaleOverwritePrevented: false);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        });
    }

    /// <summary>
    /// Clears ONLY the derived index file on disk. Never deletes projects, source files, or provider state.
    /// </summary>
    public bool ClearDerivedIndex()
    {
        return WithCrossProcessLock(() =>
        {
            if (!File.Exists(IndexFilePath))
                return false;
            File.Delete(IndexFilePath);
            return true;
        });
    }

    private WorkspaceIndexLoadResult Quarantine(string reason, IReadOnlyList<string>? fallbackManagedRoots)
    {
        string? quarantinePath = null;
        try
        {
            quarantinePath = Path.Combine(IndexDirectory, $"workspace_index.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.bak");
            if (File.Exists(IndexFilePath))
                MoveWithRetry(IndexFilePath, quarantinePath);
        }
        catch
        {
            quarantinePath = null;
        }

        return new WorkspaceIndexLoadResult(
            WorkspaceIndexSnapshot.Empty(fallbackManagedRoots, IndexFilePath) with { State = WorkspaceIndexState.Stale, LastError = reason },
            LoadedFromDisk: false,
            WasCorruptedAndQuarantined: true,
            QuarantinePath: quarantinePath,
            Warning: reason);
    }

    private T WithCrossProcessLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, _mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static string ReadAllTextWithRetry(string path)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                return sr.ReadToEnd();
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(20 * attempt);
            }
        }
        return File.ReadAllText(path, Encoding.UTF8);
    }

    private static void MoveWithRetry(string source, string destination)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts)
            {
                Thread.Sleep(25 * attempt);
            }
        }
        File.Move(source, destination, overwrite: true);
    }
}
