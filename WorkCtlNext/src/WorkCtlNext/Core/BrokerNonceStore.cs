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
    UnavailableStorage
}

public sealed record NonceConsumptionResult(
    bool Accepted,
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
/// Bounded, crash-safe, cross-process persistent nonce ledger (SC.4.1 Sec 8 / V19).
/// Stores only SHA-256 hashes of consumed nonces (never plaintext reusable secrets),
/// synchronized by a cross-process named Mutex with atomic temp-file swap.
/// Fails closed on corruption, interrupted persistence, or storage bounds overflow.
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

    public BrokerNonceStore(string storePath, Func<DateTimeOffset>? clock = null)
    {
        if (string.IsNullOrWhiteSpace(storePath))
            throw new ArgumentException("Store path is required.", nameof(storePath));
        _storePath = Path.GetFullPath(storePath);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        string pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_storePath.ToLowerInvariant())))[..16];
        _mutexName = $"Local\\WorkCtl_SC41_BrokerNonceStore_{pathHash}";
    }

    public string StorePath => _storePath;

    public static string HashNonce(string nonce) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant();

    public NonceStoreHealthState InspectHealth()
    {
        try
        {
            if (File.Exists(_storePath + ".tmp"))
                return NonceStoreHealthState.InterruptedPersistence;
            if (!File.Exists(_storePath))
                return NonceStoreHealthState.MissingStore;
            var fi = new FileInfo(_storePath);
            if (fi.Length > MaxStoreBytes)
                return NonceStoreHealthState.CorruptedStore;
            string json = File.ReadAllText(_storePath, Encoding.UTF8);
            var entries = JsonSerializer.Deserialize<List<NonceStoreEntry>>(json);
            if (entries is null || entries.Count > MaxEntryCount)
                return NonceStoreHealthState.CorruptedStore;
            return entries.Count == 0 ? NonceStoreHealthState.ValidEmptyStore : NonceStoreHealthState.ValidPopulatedStore;
        }
        catch (UnauthorizedAccessException) { return NonceStoreHealthState.AccessDenied; }
        catch (JsonException) { return NonceStoreHealthState.CorruptedStore; }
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
                acquired = true; // Safe recovery: we still validate file integrity below before trusting state.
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
                try
                {
                    string raw = File.ReadAllText(_storePath, Encoding.UTF8);
                    entries = JsonSerializer.Deserialize<List<NonceStoreEntry>>(raw) ?? [];
                }
                catch
                {
                    return new NonceConsumptionResult(false, "NONCE_STORE_CORRUPTED", "Nonce ledger JSON is corrupted; failing closed.", NonceStoreHealthState.CorruptedStore);
                }
            }

            // Prune expired entries boundedly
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
