using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WorkCtlNext.Core;

public sealed record MutationApprovalScope(
    string Action,
    int? TargetPid,
    long? ExpectedCreationTimeUtcTicks,
    int? TargetPort,
    string? Protocol,
    string? AddressFamily,
    string? LocalAddress,
    long? ScopeId,
    string? RequestedPriority,
    string? OriginalPriority,
    string? ExpectedCurrentPriority,
    bool Force,
    string? CallerUserSid,
    int CallerSessionId);

public sealed record IssuedMutationApproval(
    string ApprovalId,
    string ApprovalToken,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record ApprovalConsumptionOutcome(
    bool Allowed,
    string Code,
    string Message,
    string? ApprovalId = null,
    DateTimeOffset? ExpiresAtUtc = null,
    bool AlreadyConsumed = false);

public enum ApprovalStoreHealthState
{
    MissingStore,
    ValidEmptyStore,
    ValidPopulatedStore,
    CorruptedStore,
    InterruptedPersistence,
    AccessDenied,
    UnavailableStorage
}

public sealed record ApprovalStoreStatusSnapshot(
    ApprovalStoreHealthState HealthState,
    string StorePath,
    int EntryCount,
    long StoreBytes,
    string? Detail = null,
    string? BackupPath = null);

/// <summary>
/// Cross-process, OS-mutex-synchronized, crash-safe atomic-replace, expiring, single-use
/// standard-user mutation approval store. Never used as privileged SC.4 authorization.
/// </summary>
public sealed class MutationApprovalStore
{
    public static readonly TimeSpan DefaultApprovalTtl = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan RetentionAfterExpiry = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaxRetentionPeriod = TimeSpan.FromHours(24);
    public static readonly TimeSpan DefaultLockWaitTimeout = TimeSpan.FromSeconds(5);
    public const int MaxStoreBytes = 512 * 1024;
    public const int MaxEntryCount = 256;
    public const int MaxTokenLength = 256;

    private static readonly JsonSerializerOptions StoreJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed record PersistedApprovalEntry(
        string ApprovalId,
        string TokenSha256,
        string Action,
        int? TargetPid,
        long? ExpectedCreationTimeUtcTicks,
        int? TargetPort,
        string? Protocol,
        string? AddressFamily,
        string? LocalAddress,
        long? ScopeId,
        string? RequestedPriority,
        string? OriginalPriority,
        string? ExpectedCurrentPriority,
        bool Force,
        string? CallerUserSid,
        int CallerSessionId,
        DateTimeOffset IssuedAtUtc,
        DateTimeOffset ExpiresAtUtc,
        bool Consumed,
        DateTimeOffset? ConsumedAtUtc,
        int? ConsumedByPid);

    private readonly string _storePath;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _lockWaitTimeout;
    private readonly object _inProcessLock = new();
    private readonly string _mutexName;

    public MutationApprovalStore(
        string? storePath = null,
        TimeSpan? ttl = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? lockWaitTimeout = null)
    {
        _storePath = string.IsNullOrWhiteSpace(storePath) ? GetDefaultStorePath() : storePath;
        _ttl = ttl.HasValue && ttl.Value > TimeSpan.Zero ? ttl.Value : DefaultApprovalTtl;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _lockWaitTimeout = lockWaitTimeout.HasValue && lockWaitTimeout.Value > TimeSpan.Zero
            ? lockWaitTimeout.Value
            : DefaultLockWaitTimeout;
        string pathHash = ComputeSha256Hex(Path.GetFullPath(_storePath).ToLowerInvariant())[..24];
        _mutexName = $"Local\\WorkCtlNext_ApprovalStore_{pathHash}";
    }

    public string StorePath => _storePath;

    public static string GetDefaultStorePath()
    {
        string? envOverride = Environment.GetEnvironmentVariable("WORKCTL_APPROVAL_STORE_PATH");
        if (!string.IsNullOrWhiteSpace(envOverride))
            return envOverride.Trim();

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Path.GetTempPath();
        return Path.Combine(localAppData, "WorkCtlNext", "state", "mutation_approvals.json");
    }

    public ApprovalStoreStatusSnapshot InspectStoreStatus()
    {
        lock (_inProcessLock)
        {
            return WithCrossProcessMutex(
                onLockTimeout: () => new ApprovalStoreStatusSnapshot(
                    ApprovalStoreHealthState.UnavailableStorage, _storePath, 0, 0, "Lock wait timeout."),
                onAccessDenied: detail => new ApprovalStoreStatusSnapshot(
                    ApprovalStoreHealthState.AccessDenied, _storePath, 0, 0, detail),
                onUnavailable: detail => new ApprovalStoreStatusSnapshot(
                    ApprovalStoreHealthState.UnavailableStorage, _storePath, 0, 0, detail),
                operation: () =>
                {
                    var load = ReadEntriesAtomicallyLocked();
                    long bytes = File.Exists(_storePath) ? new FileInfo(_storePath).Length : 0;
                    return new ApprovalStoreStatusSnapshot(
                        load.HealthState, _storePath, load.Entries?.Count ?? 0, bytes, load.ErrorDetail, load.BackupPath);
                });
        }
    }

    public (IssuedMutationApproval? Approval, string? ErrorCode, string? ErrorMessage) IssueApproval(MutationApprovalScope scope)
    {
        string approvalId = $"apr-{Guid.NewGuid():N}"[..20];
        byte[] rawTokenBytes = RandomNumberGenerator.GetBytes(24);
        string rawToken = Convert.ToHexString(rawTokenBytes).ToLowerInvariant();
        string tokenSha256 = ComputeSha256Hex(rawToken);

        lock (_inProcessLock)
        {
            return WithCrossProcessMutex<(IssuedMutationApproval?, string?, string?)>(
                onLockTimeout: () => (null, "APPROVAL_STORE_UNAVAILABLE", "Timed out acquiring cross-process approval store lock."),
                onAccessDenied: detail => (null, "APPROVAL_STORE_ACCESS_DENIED", $"Access denied accessing approval store: {detail}"),
                onUnavailable: detail => (null, "APPROVAL_STORE_UNAVAILABLE", $"Approval store unavailable: {detail}"),
                operation: () =>
                {
                    DateTimeOffset now = _clock();
                    DateTimeOffset expiresAt = now + _ttl;

                    var load = ReadEntriesAtomicallyLocked();
                    if (load.HealthState is ApprovalStoreHealthState.CorruptedStore or ApprovalStoreHealthState.InterruptedPersistence)
                        return (null, "APPROVAL_STORE_CORRUPT", $"Mutation approval store is damaged ({load.HealthState}) and failed closed (preserved backup: {load.BackupPath ?? "none"}).");
                    if (load.HealthState == ApprovalStoreHealthState.AccessDenied)
                        return (null, "APPROVAL_STORE_ACCESS_DENIED", load.ErrorDetail ?? "Access denied reading approval store.");
                    if (load.HealthState == ApprovalStoreHealthState.UnavailableStorage || load.Entries is null)
                        return (null, "APPROVAL_STORE_UNAVAILABLE", load.ErrorDetail ?? "Approval store unavailable.");

                    List<PersistedApprovalEntry> entries = load.Entries;
                    PruneStaleEntries(entries, now);

                    entries.Add(new PersistedApprovalEntry(
                        approvalId, tokenSha256, scope.Action, scope.TargetPid, scope.ExpectedCreationTimeUtcTicks,
                        scope.TargetPort, NormalizeNullable(scope.Protocol), NormalizeNullable(scope.AddressFamily),
                        NormalizeNullable(scope.LocalAddress), scope.ScopeId, NormalizeNullable(scope.RequestedPriority),
                        NormalizeNullable(scope.OriginalPriority), NormalizeNullable(scope.ExpectedCurrentPriority),
                        scope.Force, NormalizeNullable(scope.CallerUserSid), scope.CallerSessionId,
                        now, expiresAt, false, null, null));
                    EnforceBounds(entries);

                    (bool wrote, string? writeCode, string? writeErr) = WriteEntriesAtomicallyLocked(entries);
                    if (!wrote)
                        return (null, writeCode ?? "APPROVAL_STORE_UNAVAILABLE", writeErr ?? "Failed to persist approval.");

                    return (new IssuedMutationApproval(approvalId, rawToken, now, expiresAt), null, null);
                });
        }
    }

    public ApprovalConsumptionOutcome TryConsumeApproval(string? approvalId, string? approvalToken, MutationApprovalScope expectedScope)
    {
        if (string.IsNullOrWhiteSpace(approvalId) || string.IsNullOrWhiteSpace(approvalToken))
            return new ApprovalConsumptionOutcome(false, "APPROVAL_REQUIRED",
                "Confirmed mutations require an unexpired single-use --approval-id and --approval-token issued by preview.");

        string trimmedToken = approvalToken.Trim();
        if (trimmedToken.Length > MaxTokenLength)
            return new ApprovalConsumptionOutcome(false, "APPROVAL_TOKEN_INVALID",
                $"Approval token exceeds maximum allowed length ({MaxTokenLength}).", approvalId);

        string providedHash = ComputeSha256Hex(trimmedToken);

        lock (_inProcessLock)
        {
            return WithCrossProcessMutex(
                onLockTimeout: () => new ApprovalConsumptionOutcome(false, "APPROVAL_STORE_UNAVAILABLE", "Timed out acquiring cross-process approval store lock.", approvalId),
                onAccessDenied: detail => new ApprovalConsumptionOutcome(false, "APPROVAL_STORE_ACCESS_DENIED", $"Access denied accessing approval store: {detail}", approvalId),
                onUnavailable: detail => new ApprovalConsumptionOutcome(false, "APPROVAL_STORE_UNAVAILABLE", $"Approval store unavailable: {detail}", approvalId),
                operation: () =>
                {
                    DateTimeOffset now = _clock();
                    var load = ReadEntriesAtomicallyLocked();
                    if (load.HealthState is ApprovalStoreHealthState.CorruptedStore or ApprovalStoreHealthState.InterruptedPersistence)
                        return new ApprovalConsumptionOutcome(false, "APPROVAL_STORE_CORRUPT",
                            $"Mutation approval store is damaged ({load.HealthState}) and failed closed (preserved backup: {load.BackupPath ?? "none"}).", approvalId);
                    if (load.HealthState == ApprovalStoreHealthState.AccessDenied)
                        return new ApprovalConsumptionOutcome(false, "APPROVAL_STORE_ACCESS_DENIED", load.ErrorDetail ?? "Access denied reading approval store.", approvalId);
                    if (load.HealthState == ApprovalStoreHealthState.UnavailableStorage || load.Entries is null)
                        return new ApprovalConsumptionOutcome(false, "APPROVAL_STORE_UNAVAILABLE", load.ErrorDetail ?? "Approval store unavailable.", approvalId);

                    List<PersistedApprovalEntry> entries = load.Entries;
                    int idx = entries.FindIndex(e => string.Equals(e.ApprovalId, approvalId.Trim(), StringComparison.Ordinal));
                    if (idx < 0)
                        return new ApprovalConsumptionOutcome(false, "APPROVAL_NOT_FOUND", $"Approval '{approvalId}' was not found in the cross-process approval store.", approvalId);

                    PersistedApprovalEntry stored = entries[idx];
                    if (!FixedTimeHexEquals(stored.TokenSha256, providedHash))
                        return new ApprovalConsumptionOutcome(false, "APPROVAL_TOKEN_INVALID", $"Approval token does not match approval '{stored.ApprovalId}'.", stored.ApprovalId, stored.ExpiresAtUtc);
                    if (stored.Consumed)
                        return new ApprovalConsumptionOutcome(false, "APPROVAL_ALREADY_CONSUMED",
                            $"Single-use approval '{stored.ApprovalId}' was already consumed at {stored.ConsumedAtUtc:O} by PID {stored.ConsumedByPid}.",
                            stored.ApprovalId, stored.ExpiresAtUtc, AlreadyConsumed: true);
                    if (now > stored.ExpiresAtUtc)
                        return new ApprovalConsumptionOutcome(false, "APPROVAL_EXPIRED",
                            $"Approval '{stored.ApprovalId}' expired at {stored.ExpiresAtUtc:O}. Re-run preview to issue a fresh approval.",
                            stored.ApprovalId, stored.ExpiresAtUtc);
                    if (!ScopeMatches(stored, expectedScope, out string mismatchDetail))
                        return new ApprovalConsumptionOutcome(false, "APPROVAL_BINDING_MISMATCH",
                            $"Approval '{stored.ApprovalId}' binding mismatch: {mismatchDetail}.",
                            stored.ApprovalId, stored.ExpiresAtUtc);

                    entries[idx] = stored with { Consumed = true, ConsumedAtUtc = now, ConsumedByPid = Environment.ProcessId };
                    PruneStaleEntries(entries, now);
                    EnforceBounds(entries);

                    (bool wrote, string? writeCode, string? writeErr) = WriteEntriesAtomicallyLocked(entries);
                    if (!wrote)
                        return new ApprovalConsumptionOutcome(false, writeCode ?? "APPROVAL_STORE_UNAVAILABLE",
                            writeErr ?? "Failed to persist consumed approval state.", stored.ApprovalId, stored.ExpiresAtUtc);

                    return new ApprovalConsumptionOutcome(true, "APPROVAL_CONSUMED",
                        $"Single-use approval '{stored.ApprovalId}' verified and atomically consumed.",
                        stored.ApprovalId, stored.ExpiresAtUtc, AlreadyConsumed: true);
                });
        }
    }

    private static bool ScopeMatches(PersistedApprovalEntry stored, MutationApprovalScope expected, out string detail)
    {
        if (!string.Equals(stored.Action, expected.Action, StringComparison.OrdinalIgnoreCase))
        { detail = $"action expected '{stored.Action}', got '{expected.Action}'"; return false; }
        if (stored.TargetPid != expected.TargetPid)
        { detail = $"target_pid expected {stored.TargetPid}, got {expected.TargetPid}"; return false; }
        if (stored.ExpectedCreationTimeUtcTicks != expected.ExpectedCreationTimeUtcTicks)
        { detail = $"creation_ticks expected {stored.ExpectedCreationTimeUtcTicks}, got {expected.ExpectedCreationTimeUtcTicks}"; return false; }
        if (stored.Force != expected.Force)
        { detail = $"force expected {stored.Force}, got {expected.Force}"; return false; }
        if (!string.Equals(stored.CallerUserSid, NormalizeNullable(expected.CallerUserSid), StringComparison.OrdinalIgnoreCase))
        { detail = "caller_user_sid mismatch"; return false; }
        if (stored.CallerSessionId != expected.CallerSessionId)
        { detail = $"caller_session_id expected {stored.CallerSessionId}, got {expected.CallerSessionId}"; return false; }
        if (!string.Equals(stored.RequestedPriority, NormalizeNullable(expected.RequestedPriority), StringComparison.OrdinalIgnoreCase))
        { detail = $"requested_priority expected '{stored.RequestedPriority}', got '{expected.RequestedPriority}'"; return false; }

        string? storedOrig = NormalizeNullable(stored.OriginalPriority);
        string? expOrig = NormalizeNullable(expected.OriginalPriority);
        if ((storedOrig is not null || expOrig is not null) && !string.Equals(storedOrig, expOrig, StringComparison.OrdinalIgnoreCase))
        { detail = $"original_priority expected '{storedOrig}', got '{expOrig}'"; return false; }

        string? storedExpCur = NormalizeNullable(stored.ExpectedCurrentPriority);
        string? expCur = NormalizeNullable(expected.ExpectedCurrentPriority);
        if ((storedExpCur is not null || expCur is not null) && !string.Equals(storedExpCur, expCur, StringComparison.OrdinalIgnoreCase))
        { detail = $"expected_current_priority expected '{storedExpCur}', got '{expCur}'"; return false; }

        if (stored.TargetPort != expected.TargetPort)
        { detail = $"target_port expected {stored.TargetPort}, got {expected.TargetPort}"; return false; }
        if (!string.Equals(stored.Protocol, NormalizeNullable(expected.Protocol), StringComparison.OrdinalIgnoreCase))
        { detail = $"protocol expected '{stored.Protocol}', got '{expected.Protocol}'"; return false; }
        if (!string.Equals(stored.AddressFamily, NormalizeNullable(expected.AddressFamily), StringComparison.OrdinalIgnoreCase))
        { detail = $"address_family expected '{stored.AddressFamily}', got '{expected.AddressFamily}'"; return false; }
        if (!string.Equals(stored.LocalAddress, NormalizeNullable(expected.LocalAddress), StringComparison.OrdinalIgnoreCase))
        { detail = $"local_address expected '{stored.LocalAddress}', got '{expected.LocalAddress}'"; return false; }
        if (stored.ScopeId != expected.ScopeId)
        { detail = $"scope_id expected {stored.ScopeId}, got {expected.ScopeId}"; return false; }

        detail = string.Empty;
        return true;
    }

    private T WithCrossProcessMutex<T>(Func<T> onLockTimeout, Func<string, T> onAccessDenied, Func<string, T> onUnavailable, Func<T> operation)
    {
        Mutex? mutex = null;
        bool acquired = false;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name: _mutexName);
            try { acquired = mutex.WaitOne(_lockWaitTimeout); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return onLockTimeout();
            return operation();
        }
        catch (UnauthorizedAccessException ex) { return onAccessDenied(ex.Message); }
        catch (IOException ex) { return onUnavailable(ex.Message); }
        finally
        {
            if (acquired && mutex is not null) { try { mutex.ReleaseMutex(); } catch { } }
            mutex?.Dispose();
        }
    }

    private (List<PersistedApprovalEntry>? Entries, ApprovalStoreHealthState HealthState, string? BackupPath, string? ErrorDetail) ReadEntriesAtomicallyLocked()
    {
        try
        {
            if (!File.Exists(_storePath))
            {
                string? dir = Path.GetDirectoryName(_storePath);
                string fileName = Path.GetFileName(_storePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    string[] orphanTmps = Directory.GetFiles(dir, $"{fileName}.*.tmp");
                    if (orphanTmps.Length > 0)
                        return (null, ApprovalStoreHealthState.InterruptedPersistence, orphanTmps[0],
                            "Primary approval store is missing while an interrupted temp file exists; failing closed.");
                }
                return (new List<PersistedApprovalEntry>(), ApprovalStoreHealthState.MissingStore, null, null);
            }
            var info = new FileInfo(_storePath);
            if (info.Length > MaxStoreBytes)
                return (null, ApprovalStoreHealthState.CorruptedStore, PreserveCorruptFileCopy(),
                    $"Approval store size ({info.Length} bytes) exceeds maximum bound ({MaxStoreBytes} bytes).");

            string raw = File.ReadAllText(_storePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
                return (new List<PersistedApprovalEntry>(), ApprovalStoreHealthState.ValidEmptyStore, null, null);

            List<PersistedApprovalEntry>? parsed = JsonSerializer.Deserialize<List<PersistedApprovalEntry>>(raw, StoreJsonOptions);
            if (parsed is null)
                return (null, ApprovalStoreHealthState.CorruptedStore, PreserveCorruptCopy(raw), "Deserialized null approval store.");
            return (parsed, parsed.Count == 0 ? ApprovalStoreHealthState.ValidEmptyStore : ApprovalStoreHealthState.ValidPopulatedStore, null, null);
        }
        catch (UnauthorizedAccessException ex) { return (null, ApprovalStoreHealthState.AccessDenied, null, ex.Message); }
        catch (JsonException ex) { return (null, ApprovalStoreHealthState.CorruptedStore, PreserveCorruptFileCopy(), ex.Message); }
        catch (IOException ex) { return (null, ApprovalStoreHealthState.UnavailableStorage, null, ex.Message); }
    }

    private (bool Success, string? ErrorCode, string? ErrorMessage) WriteEntriesAtomicallyLocked(List<PersistedApprovalEntry> entries)
    {
        string? tempPath = null;
        try
        {
            string? dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(entries, StoreJsonOptions);
            if (utf8.Length > MaxStoreBytes)
                return (false, "APPROVAL_STORE_BOUND_EXCEEDED", $"Serialized approval store ({utf8.Length} bytes) exceeds maximum bound ({MaxStoreBytes} bytes).");

            tempPath = $"{_storePath}.{Guid.NewGuid():N}.tmp";
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(utf8, 0, utf8.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, _storePath, overwrite: true);
            tempPath = null;
            return (true, null, null);
        }
        catch (UnauthorizedAccessException ex) { return (false, "APPROVAL_STORE_ACCESS_DENIED", ex.Message); }
        catch (IOException ex) { return (false, "APPROVAL_STORE_UNAVAILABLE", ex.Message); }
        finally { if (tempPath is not null && File.Exists(tempPath)) { try { File.Delete(tempPath); } catch { } } }
    }

    private string? PreserveCorruptCopy(string rawContent)
    {
        try { string b = $"{_storePath}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.json"; File.WriteAllText(b, rawContent, Encoding.UTF8); return b; }
        catch { return null; }
    }

    private string? PreserveCorruptFileCopy()
    {
        try { if (!File.Exists(_storePath)) return null; string b = $"{_storePath}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.json"; File.Copy(_storePath, b, overwrite: true); return b; }
        catch { return null; }
    }

    private static void PruneStaleEntries(List<PersistedApprovalEntry> entries, DateTimeOffset now)
    {
        DateTimeOffset cutoff = now - RetentionAfterExpiry;
        DateTimeOffset maxRetentionCutoff = now - MaxRetentionPeriod;
        entries.RemoveAll(e => e.ExpiresAtUtc < cutoff || e.IssuedAtUtc < maxRetentionCutoff);
    }

    private static void EnforceBounds(List<PersistedApprovalEntry> entries)
    {
        while (entries.Count > MaxEntryCount)
        {
            int idx = entries.FindIndex(e => e.Consumed);
            entries.RemoveAt(idx >= 0 ? idx : 0);
        }
    }

    private static string? NormalizeNullable(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    private static string ComputeSha256Hex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    private static bool FixedTimeHexEquals(string expectedHex, string actualHex)
    {
        byte[] a = Encoding.ASCII.GetBytes(expectedHex ?? string.Empty);
        byte[] b = Encoding.ASCII.GetBytes(actualHex ?? string.Empty);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}