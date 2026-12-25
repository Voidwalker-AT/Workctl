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
    uint? ScopeId,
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

/// <summary>
/// Cross-process, OS-locked, expiring, single-use mutation approval store.
/// Persists only SHA-256 token digests and bound scope metadata (never plaintext reusable tokens).
/// Fails closed if the approval store file is corrupt and preserves the corrupt copy for forensics.
/// </summary>
public sealed class MutationApprovalStore
{
    public static readonly TimeSpan DefaultApprovalTtl = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan RetentionAfterExpiry = TimeSpan.FromMinutes(30);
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
        uint? ScopeId,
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
    private readonly object _inProcessLock = new();

    public MutationApprovalStore(
        string? storePath = null,
        TimeSpan? ttl = null,
        Func<DateTimeOffset>? clock = null)
    {
        _storePath = string.IsNullOrWhiteSpace(storePath) ? GetDefaultStorePath() : storePath;
        _ttl = ttl.HasValue && ttl.Value > TimeSpan.Zero ? ttl.Value : DefaultApprovalTtl;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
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

    public (IssuedMutationApproval? Approval, string? ErrorCode, string? ErrorMessage) IssueApproval(MutationApprovalScope scope)
    {
        DateTimeOffset now = _clock();
        DateTimeOffset expiresAt = now + _ttl;
        string approvalId = $"apr-{Guid.NewGuid():N}"[..20];
        byte[] rawTokenBytes = RandomNumberGenerator.GetBytes(24);
        string rawToken = Convert.ToHexString(rawTokenBytes).ToLowerInvariant();
        string tokenSha256 = ComputeSha256Hex(rawToken);

        var entry = new PersistedApprovalEntry(
            ApprovalId: approvalId,
            TokenSha256: tokenSha256,
            Action: scope.Action,
            TargetPid: scope.TargetPid,
            ExpectedCreationTimeUtcTicks: scope.ExpectedCreationTimeUtcTicks,
            TargetPort: scope.TargetPort,
            Protocol: NormalizeNullable(scope.Protocol),
            AddressFamily: NormalizeNullable(scope.AddressFamily),
            LocalAddress: NormalizeNullable(scope.LocalAddress),
            ScopeId: scope.ScopeId,
            RequestedPriority: NormalizeNullable(scope.RequestedPriority),
            OriginalPriority: NormalizeNullable(scope.OriginalPriority),
            ExpectedCurrentPriority: NormalizeNullable(scope.ExpectedCurrentPriority),
            Force: scope.Force,
            CallerUserSid: NormalizeNullable(scope.CallerUserSid),
            CallerSessionId: scope.CallerSessionId,
            IssuedAtUtc: now,
            ExpiresAtUtc: expiresAt,
            Consumed: false,
            ConsumedAtUtc: null,
            ConsumedByPid: null);

        lock (_inProcessLock)
        {
            return WithExclusiveStoreLock<(IssuedMutationApproval?, string?, string?)>(stream =>
            {
                (List<PersistedApprovalEntry>? entries, bool corrupt, string? backupPath) = ReadEntriesLocked(stream);
                if (corrupt || entries is null)
                {
                    return (null, "APPROVAL_STORE_CORRUPT",
                        $"Mutation approval store is corrupt and failed closed (preserved backup: {backupPath ?? "none"}).");
                }

                PruneStaleEntries(entries, now);
                entries.Add(entry);
                WriteEntriesLocked(stream, entries);
                return (new IssuedMutationApproval(approvalId, rawToken, now, expiresAt), null, null);
            });
        }
    }

    public ApprovalConsumptionOutcome TryConsumeApproval(
        string? approvalId,
        string? approvalToken,
        MutationApprovalScope expectedScope)
    {
        if (string.IsNullOrWhiteSpace(approvalId) || string.IsNullOrWhiteSpace(approvalToken))
        {
            return new ApprovalConsumptionOutcome(
                false, "APPROVAL_REQUIRED",
                "Confirmed mutations require an unexpired single-use --approval-id and --approval-token issued by preview.");
        }

        DateTimeOffset now = _clock();
        string providedHash = ComputeSha256Hex(approvalToken.Trim());

        lock (_inProcessLock)
        {
            return WithExclusiveStoreLock(stream =>
            {
                (List<PersistedApprovalEntry>? entries, bool corrupt, string? backupPath) = ReadEntriesLocked(stream);
                if (corrupt || entries is null)
                {
                    return new ApprovalConsumptionOutcome(
                        false, "APPROVAL_STORE_CORRUPT",
                        $"Mutation approval store is corrupt and failed closed (preserved backup: {backupPath ?? "none"}).",
                        approvalId);
                }

                int idx = entries.FindIndex(e => string.Equals(e.ApprovalId, approvalId.Trim(), StringComparison.Ordinal));
                if (idx < 0)
                {
                    return new ApprovalConsumptionOutcome(
                        false, "APPROVAL_NOT_FOUND",
                        $"Approval '{approvalId}' was not found in the cross-process approval store.",
                        approvalId);
                }

                PersistedApprovalEntry stored = entries[idx];

                if (!FixedTimeHexEquals(stored.TokenSha256, providedHash))
                {
                    return new ApprovalConsumptionOutcome(
                        false, "APPROVAL_TOKEN_INVALID",
                        $"Approval token does not match approval '{stored.ApprovalId}'.",
                        stored.ApprovalId, stored.ExpiresAtUtc);
                }

                if (stored.Consumed)
                {
                    return new ApprovalConsumptionOutcome(
                        false, "APPROVAL_ALREADY_CONSUMED",
                        $"Single-use approval '{stored.ApprovalId}' was already consumed at {stored.ConsumedAtUtc:O} by PID {stored.ConsumedByPid}.",
                        stored.ApprovalId, stored.ExpiresAtUtc, AlreadyConsumed: true);
                }

                if (now > stored.ExpiresAtUtc)
                {
                    return new ApprovalConsumptionOutcome(
                        false, "APPROVAL_EXPIRED",
                        $"Approval '{stored.ApprovalId}' expired at {stored.ExpiresAtUtc:O}. Re-run preview to issue a fresh approval.",
                        stored.ApprovalId, stored.ExpiresAtUtc);
                }

                if (!ScopeMatches(stored, expectedScope, out string mismatchDetail))
                {
                    return new ApprovalConsumptionOutcome(
                        false, "APPROVAL_BINDING_MISMATCH",
                        $"Approval '{stored.ApprovalId}' binding mismatch: {mismatchDetail}.",
                        stored.ApprovalId, stored.ExpiresAtUtc);
                }

                entries[idx] = stored with
                {
                    Consumed = true,
                    ConsumedAtUtc = now,
                    ConsumedByPid = Environment.ProcessId
                };

                PruneStaleEntries(entries, now);
                WriteEntriesLocked(stream, entries);

                return new ApprovalConsumptionOutcome(
                    true, "APPROVAL_CONSUMED",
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

        if (!string.IsNullOrWhiteSpace(stored.ExpectedCurrentPriority) &&
            !string.Equals(stored.ExpectedCurrentPriority, NormalizeNullable(expected.ExpectedCurrentPriority), StringComparison.OrdinalIgnoreCase))
        { detail = $"expected_current_priority expected '{stored.ExpectedCurrentPriority}', got '{expected.ExpectedCurrentPriority}'"; return false; }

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

    private T WithExclusiveStoreLock<T>(Func<FileStream, T> operation)
    {
        string? dir = Path.GetDirectoryName(_storePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        const int maxAttempts = 40;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(_storePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return operation(stream);
            }
            catch (IOException) when (attempt < maxAttempts - 1)
            {
                Thread.Sleep(15 + (attempt % 5) * 10);
            }
        }

        using var finalStream = new FileStream(_storePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        return operation(finalStream);
    }

    private (List<PersistedApprovalEntry>? Entries, bool Corrupt, string? BackupPath) ReadEntriesLocked(FileStream stream)
    {
        stream.Seek(0, SeekOrigin.Begin);
        if (stream.Length == 0)
            return (new List<PersistedApprovalEntry>(), false, null);

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        string raw = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(raw))
            return (new List<PersistedApprovalEntry>(), false, null);

        try
        {
            List<PersistedApprovalEntry>? parsed = JsonSerializer.Deserialize<List<PersistedApprovalEntry>>(raw, StoreJsonOptions);
            if (parsed is null)
                return (null, true, PreserveCorruptCopy(raw));
            return (parsed, false, null);
        }
        catch
        {
            return (null, true, PreserveCorruptCopy(raw));
        }
    }

    private string? PreserveCorruptCopy(string rawContent)
    {
        try
        {
            string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
            string backupPath = $"{_storePath}.corrupt.{stamp}.json";
            File.WriteAllText(backupPath, rawContent, Encoding.UTF8);
            return backupPath;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteEntriesLocked(FileStream stream, List<PersistedApprovalEntry> entries)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(entries, StoreJsonOptions);
        stream.Seek(0, SeekOrigin.Begin);
        stream.SetLength(0);
        stream.Write(utf8, 0, utf8.Length);
        stream.Flush(flushToDisk: true);
    }

    private static void PruneStaleEntries(List<PersistedApprovalEntry> entries, DateTimeOffset now)
    {
        DateTimeOffset cutoff = now - RetentionAfterExpiry;
        entries.RemoveAll(e => e.ExpiresAtUtc < cutoff);
    }

    private static string? NormalizeNullable(string? v)
        => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    private static string ComputeSha256Hex(string input)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static bool FixedTimeHexEquals(string expectedHex, string actualHex)
    {
        byte[] a = Encoding.ASCII.GetBytes(expectedHex ?? string.Empty);
        byte[] b = Encoding.ASCII.GetBytes(actualHex ?? string.Empty);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
