using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WorkCtlNext.Core;

public enum NonceStoreHealthState
{
    MissingStore,
    ValidEmptyStore,
    ValidPopulatedStore,
    CorruptedStore,
    InterruptedPersistence,
    AccessDenied,
    UnavailableStorage,
    UnprotectedStorage,
    UnexpectedMissingEstablishedStore
}

public sealed record NonceConsumptionResult(
    bool Accepted,
    string ReasonCode,
    string Detail,
    NonceStoreHealthState StoreHealth);

public sealed record NonceStoreInitResult(
    bool Succeeded,
    string ReasonCode,
    string Detail,
    NonceStoreHealthState StoreHealth);

public sealed record NonceStoreEntry(
    string NonceHashHex,
    string RequestId,
    string CapabilityId,
    string CanonicalServiceName,
    DateTimeOffset ConsumedAtUtc,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Bounded, crash-safe, cross-process persistent nonce ledger (SC.4.1 / Operator-Gate GATE-05).
/// - Production contract targets administrator-protected %ProgramData%\WorkCtl\ElevationBroker\broker_nonces.json
///   with Global\ cross-session Mutex synchronization and strict owner/ACL/reparse-point verification.
/// - Controlled non-elevated qualification uses explicit temporary store paths with requireProtectedStorage=false.
/// - Stores only SHA-256 hashes of consumed nonces (never plaintext reusable secrets).
/// - Fails closed on serialized null, malformed JSON, invalid entry records, interrupted persistence,
///   unexpected missing established store, or storage bounds overflow.
/// </summary>
public sealed class BrokerNonceStore
{
    public const int MaxEntryCount = 512;
    public const int MaxStoreBytes = 256 * 1024;
    public const int MaxNonceLength = 128;
    public static readonly TimeSpan DefaultLockWaitTimeout = TimeSpan.FromSeconds(5);

    private readonly string _storePath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly string _mutexName;
    private readonly bool _requireProtectedStorage;
    private readonly bool _requireEstablishedStore;
    private readonly Func<string, (bool Protected, string? Reason)>? _protectedStorageVerifier;

    public static string GetProtectedProductionStorePath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "WorkCtl",
            "ElevationBroker",
            "broker_nonces.json");

    public BrokerNonceStore(
        string storePath,
        Func<DateTimeOffset>? clock = null,
        bool requireProtectedStorage = false,
        bool requireEstablishedStore = false,
        Func<string, (bool Protected, string? Reason)>? protectedStorageVerifier = null)
    {
        if (string.IsNullOrWhiteSpace(storePath))
            throw new ArgumentException("Store path is required.", nameof(storePath));
        _storePath = Path.GetFullPath(storePath);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _requireProtectedStorage = requireProtectedStorage;
        _requireEstablishedStore = requireEstablishedStore;
        _protectedStorageVerifier = protectedStorageVerifier;
        string pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_storePath.ToLowerInvariant())))[..16];
        string scopePrefix = requireProtectedStorage ? "Global" : "Local";
        _mutexName = $"{scopePrefix}\\WorkCtl_SC4_BrokerNonceStore_{pathHash}";
    }

    public string StorePath => _storePath;
    public bool RequiresProtectedStorage => _requireProtectedStorage;
    public bool RequiresEstablishedStore => _requireEstablishedStore;
    public string MutexName => _mutexName;

    /// <summary>
    /// Explicit first-authorized initialization contract for protected nonce storage (OG-07).
    /// Creates an empty valid JSON ledger ONLY when protected storage checks pass and no store exists yet.
    /// Never overwrites an established store or clears an interrupted persistence artifact.
    /// </summary>
    public NonceStoreInitResult InitializeProtectedStore()
    {
        if (_requireProtectedStorage)
        {
            var check = _protectedStorageVerifier is not null
                ? _protectedStorageVerifier(_storePath)
                : VerifyProtectedStoragePath(_storePath);
            if (!check.Protected)
                return new NonceStoreInitResult(false, "NONCE_STORE_UNPROTECTED_STORAGE", check.Reason ?? "Nonce store is not in administrator-protected storage.", NonceStoreHealthState.UnprotectedStorage);
        }

        using var mutex = new Mutex(false, _mutexName);
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(DefaultLockWaitTimeout); }
            catch (AbandonedMutexException) { acquired = true; }

            if (!acquired)
                return new NonceStoreInitResult(false, "NONCE_STORE_LOCK_TIMEOUT", "Timed out acquiring cross-process nonce ledger lock.", NonceStoreHealthState.UnavailableStorage);

            string tmpPath = _storePath + ".tmp";
            if (File.Exists(tmpPath))
                return new NonceStoreInitResult(false, "NONCE_STORE_INTERRUPTED_PERSISTENCE", "Interrupted temp file detected; refuse to overwrite.", NonceStoreHealthState.InterruptedPersistence);

            if (File.Exists(_storePath))
                return new NonceStoreInitResult(false, "NONCE_STORE_ALREADY_ESTABLISHED", "Established nonce store already exists; refusing to reinitialize.", InspectHealth());

            string? dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            byte[] emptyPayload = Encoding.UTF8.GetBytes("[]\n");
            File.WriteAllBytes(tmpPath, emptyPayload);
            File.Move(tmpPath, _storePath, overwrite: false);
            return new NonceStoreInitResult(true, "NONCE_STORE_INITIALIZED", "Protected nonce store initialized atomically.", NonceStoreHealthState.ValidEmptyStore);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new NonceStoreInitResult(false, "NONCE_STORE_ACCESS_DENIED", ApprovalTokenRedactor.RedactText(ex.Message), NonceStoreHealthState.AccessDenied);
        }
        catch (Exception ex)
        {
            return new NonceStoreInitResult(false, "NONCE_STORE_IO_ERROR", ApprovalTokenRedactor.RedactText(ex.Message), NonceStoreHealthState.UnavailableStorage);
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { /* ignore */ }
            }
        }
    }

    public static string HashNonce(string nonce) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant();

    public static (bool Protected, string? Reason) VerifyProtectedStoragePath(string storePath)
    {
        try
        {
            string full = Path.GetFullPath(storePath);
            string progData = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
            if (!full.StartsWith(progData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return (false, $"Nonce store path '{full}' is outside administrator-protected ProgramData root '{progData}'.");

            if (BrokerDeploymentTrustHardening.HasReparsePointInPathChainPublic(full))
                return (false, "Reparse point / symlink / junction detected in nonce store path chain.");

            string? dir = Path.GetDirectoryName(full);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return (false, "Administrator-protected nonce store directory does not exist.");

            if (OperatingSystem.IsWindows())
            {
                if (!BrokerDeploymentTrustHardening.AreAncestorDirectoriesProtectedPublic(dir))
                    return (false, "One or more ancestor directories of the nonce store allow write/modify access to non-administrative identities.");
                if (!BrokerDeploymentTrustHardening.IsTrustedAdminOwnerPublic(dir))
                    return (false, "Nonce store directory is not owned by Administrators, SYSTEM, or TrustedInstaller.");
                if (BrokerDeploymentTrustHardening.IsPathWritableByNonAdminsPublic(dir))
                    return (false, "Nonce store directory allows write/modify access to non-administrative identities.");
                if (File.Exists(full))
                {
                    if (!BrokerDeploymentTrustHardening.IsTrustedAdminOwnerPublic(full))
                        return (false, "Nonce store file is not owned by Administrators, SYSTEM, or TrustedInstaller.");
                    if (BrokerDeploymentTrustHardening.IsPathWritableByNonAdminsPublic(full))
                        return (false, "Nonce store file allows write/modify access to non-administrative identities.");
                }
            }
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"Protected storage verification failed: {ex.Message}");
        }
    }

    private static bool TryParseStrictEntries(string rawJson, out List<NonceStoreEntry>? entries, out string? error)
    {
        entries = null;
        error = null;
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            error = "Nonce store file is empty.";
            return false;
        }
        string trimmed = rawJson.Trim();
        if (string.Equals(trimmed, "null", StringComparison.Ordinal))
        {
            error = "Nonce store JSON evaluated to literal null; failing closed.";
            return false;
        }
        try
        {
            var parsed = JsonSerializer.Deserialize<List<NonceStoreEntry>>(trimmed);
            if (parsed is null)
            {
                error = "Nonce store JSON deserialized to null; failing closed.";
                return false;
            }
            if (parsed.Count > MaxEntryCount)
            {
                error = $"Nonce store entry count ({parsed.Count}) exceeds MaxEntryCount ({MaxEntryCount}).";
                return false;
            }
            foreach (NonceStoreEntry e in parsed)
            {
                if (e is null ||
                    string.IsNullOrWhiteSpace(e.NonceHashHex) ||
                    e.NonceHashHex.Length != 64 ||
                    !e.NonceHashHex.All(Uri.IsHexDigit) ||
                    string.IsNullOrWhiteSpace(e.RequestId) ||
                    string.IsNullOrWhiteSpace(e.CapabilityId) ||
                    string.IsNullOrWhiteSpace(e.CanonicalServiceName) ||
                    e.ConsumedAtUtc == default ||
                    e.ExpiresAtUtc == default)
                {
                    error = "Nonce store contains an invalid or incomplete entry record; failing closed.";
                    return false;
                }
            }
            entries = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Nonce store JSON is malformed: {ex.Message}";
            return false;
        }
    }

    public NonceStoreHealthState InspectHealth()
    {
        try
        {
            if (_requireProtectedStorage)
            {
                var check = _protectedStorageVerifier is not null
                    ? _protectedStorageVerifier(_storePath)
                    : VerifyProtectedStoragePath(_storePath);
                if (!check.Protected)
                    return NonceStoreHealthState.UnprotectedStorage;
            }
            if (File.Exists(_storePath + ".tmp"))
                return NonceStoreHealthState.InterruptedPersistence;
            if (!File.Exists(_storePath))
                return _requireEstablishedStore ? NonceStoreHealthState.UnexpectedMissingEstablishedStore : NonceStoreHealthState.MissingStore;
            var fi = new FileInfo(_storePath);
            if (fi.Length > MaxStoreBytes)
                return NonceStoreHealthState.CorruptedStore;
            string json = File.ReadAllText(_storePath, Encoding.UTF8);
            if (!TryParseStrictEntries(json, out List<NonceStoreEntry>? entries, out _) || entries is null)
                return NonceStoreHealthState.CorruptedStore;
            return entries.Count == 0 ? NonceStoreHealthState.ValidEmptyStore : NonceStoreHealthState.ValidPopulatedStore;
        }
        catch (UnauthorizedAccessException) { return NonceStoreHealthState.AccessDenied; }
        catch (IOException) { return NonceStoreHealthState.UnavailableStorage; }
    }

    public NonceConsumptionResult TryConsumeNonce(
        string nonce,
        string requestId,
        string capabilityId,
        string canonicalServiceName,
        DateTimeOffset expiresAtUtc)
    {
        if (string.IsNullOrWhiteSpace(nonce) || nonce.Length < 12 || nonce.Length > MaxNonceLength)
            return new NonceConsumptionResult(false, "INVALID_NONCE_BOUNDS", "Nonce is empty or outside allowed length bounds.", NonceStoreHealthState.ValidEmptyStore);

        if (_requireProtectedStorage)
        {
            var check = _protectedStorageVerifier is not null
                ? _protectedStorageVerifier(_storePath)
                : VerifyProtectedStoragePath(_storePath);
            if (!check.Protected)
                return new NonceConsumptionResult(false, "NONCE_STORE_UNPROTECTED_STORAGE", check.Reason ?? "Nonce store is not in administrator-protected storage.", NonceStoreHealthState.UnprotectedStorage);
        }

        using var mutex = new Mutex(false, _mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(DefaultLockWaitTimeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
                return new NonceConsumptionResult(false, "NONCE_STORE_LOCK_TIMEOUT", "Timed out acquiring cross-process nonce ledger lock.", NonceStoreHealthState.UnavailableStorage);

            DateTimeOffset now = _clock();
            if (expiresAtUtc <= now)
                return new NonceConsumptionResult(false, "REQUEST_EXPIRED", $"Request expired at {expiresAtUtc:O} (now={now:O}).", NonceStoreHealthState.ValidEmptyStore);

            string tmpPath = _storePath + ".tmp";
            if (File.Exists(tmpPath))
                return new NonceConsumptionResult(false, "NONCE_STORE_INTERRUPTED_PERSISTENCE", "Interrupted temp file detected in nonce ledger; failing closed.", NonceStoreHealthState.InterruptedPersistence);

            List<NonceStoreEntry> entries = [];
            if (File.Exists(_storePath))
            {
                var fi = new FileInfo(_storePath);
                if (fi.Length > MaxStoreBytes)
                    return new NonceConsumptionResult(false, "NONCE_STORE_CORRUPTED", "Nonce ledger exceeds maximum size bound.", NonceStoreHealthState.CorruptedStore);
                string raw = File.ReadAllText(_storePath, Encoding.UTF8);
                if (!TryParseStrictEntries(raw, out List<NonceStoreEntry>? parsed, out string? parseErr) || parsed is null)
                    return new NonceConsumptionResult(false, "NONCE_STORE_CORRUPTED", parseErr ?? "Nonce ledger JSON is corrupted; failing closed.", NonceStoreHealthState.CorruptedStore);
                entries = parsed;
            }
            else if (_requireEstablishedStore)
            {
                return new NonceConsumptionResult(false, "NONCE_STORE_MISSING_ESTABLISHED", "Established nonce store is unexpectedly missing; failing closed.", NonceStoreHealthState.UnexpectedMissingEstablishedStore);
            }

            entries.RemoveAll(e => e.ExpiresAtUtc <= now);

            string nonceHash = HashNonce(nonce);
            if (entries.Any(e => string.Equals(e.NonceHashHex, nonceHash, StringComparison.OrdinalIgnoreCase)))
                return new NonceConsumptionResult(false, "REPLAY_DETECTED", "Single-use nonce was already consumed in persistent cross-launch ledger.", NonceStoreHealthState.ValidPopulatedStore);

            if (entries.Count >= MaxEntryCount)
                return new NonceConsumptionResult(false, "NONCE_STORE_CAPACITY_EXCEEDED", $"Nonce ledger reached max active capacity ({MaxEntryCount}).", NonceStoreHealthState.ValidPopulatedStore);

            entries.Add(new NonceStoreEntry(nonceHash, requestId, capabilityId, canonicalServiceName, now, expiresAtUtc));

            string? dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(entries, new JsonSerializerOptions { WriteIndented = true });
            if (payload.Length > MaxStoreBytes)
                return new NonceConsumptionResult(false, "NONCE_STORE_SIZE_EXCEEDED", "Serialized nonce ledger exceeds maximum byte bound.", NonceStoreHealthState.ValidPopulatedStore);

            File.WriteAllBytes(tmpPath, payload);
            File.Move(tmpPath, _storePath, overwrite: true);

            return new NonceConsumptionResult(true, "NONCE_CONSUMED", "Single-use nonce recorded atomically in cross-launch ledger.", NonceStoreHealthState.ValidPopulatedStore);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new NonceConsumptionResult(false, "NONCE_STORE_ACCESS_DENIED", ApprovalTokenRedactor.RedactText(ex.Message), NonceStoreHealthState.AccessDenied);
        }
        catch (Exception ex)
        {
            return new NonceConsumptionResult(false, "NONCE_STORE_IO_ERROR", ApprovalTokenRedactor.RedactText(ex.Message), NonceStoreHealthState.UnavailableStorage);
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { /* ignore */ }
            }
        }
    }
}
