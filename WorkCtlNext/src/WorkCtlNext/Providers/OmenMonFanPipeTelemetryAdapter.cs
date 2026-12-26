using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace WorkCtlNext.Providers;

/// <summary>
/// SC.6A.2/SC.6A.3/SC.6A.4 clean-room out-of-process read-only consumer for the documented
/// OmenMon-Reborn v1.5.0+ (commit 5a2636e / v1.6.2 435df1c) JSON-line named-pipe telemetry protocol
/// (\\.\pipe\OmenMon_FanData, format: {"cpu":4022,"gpu":3623}\n).
/// Never launches OmenMon, never writes to the pipe (PipeDirection.In + TokenImpersonationLevel.Anonymous),
/// never loads drivers, never touches EC registers, requires BOTH canonical executable path AND SHA-256
/// for trusted live verification (OEM-05), validates pipe identifiers before construction (OEM-06),
/// rejects implausible future timestamps (OEM-07), and propagates cancellation with bounded resources (OEM-08).
/// </summary>
public sealed record OmenMonServerIdentityObservation(
    bool IdentityChecked,
    uint? ServerPid,
    string? ExecutablePath,
    DateTimeOffset? ProcessCreationUtc,
    string? ExecutableSha256,
    bool Trusted,
    string TrustStatus,
    string ResidualRaceDisclosure = "Server PID identity is checked post-connect via GetNamedPipeServerProcessId + canonical path + bounded on-disk SHA-256; on-disk executable hashing does not prove loaded DLLs or in-memory state and a residual PID-reuse TOCTOU remains if the server exits before inspection.",
    string? FileVersion = null,
    long? FileSizeBytes = null,
    bool? AuthenticodeObserved = null);

public sealed record OmenMonPipeAdapterOptions(
    bool Enabled = false,
    string PipeName = "OmenMon_FanData",
    int ConnectTimeoutMs = 500,
    int ReadTimeoutMs = 1000,
    int MaxFrameBytes = 1024,
    double StaleThresholdSeconds = 30.0,
    string? ExpectedProviderIdentity = null,
    string? ObservedBoardId = null,
    IReadOnlyCollection<string>? SupportedBoards = null,
    bool IsControlledFixture = false,
    string? TrustedServerExecutablePath = null,
    string? TrustedServerSha256 = null,
    bool RequireVerifiedServerIdentity = true,
    Func<SafePipeHandle, OmenMonServerIdentityObservation>? ServerIdentityVerifier = null,
    bool RequireNewlineTerminator = true,
    double MaxFutureClockSkewSeconds = 5.0,
    bool BypassHashCache = true);

public sealed record OmenMonPipeTelemetryResult(
    bool Succeeded,
    string Status,
    string ProvenanceTag,
    bool ProviderDetected,
    bool ProviderConfigured,
    bool ProviderConnected,
    bool ProviderIdentityVerified,
    bool TelemetryAvailable,
    bool TelemetryStale,
    string HardwareCompatibilityStatus,
    IReadOnlyList<FanSensorObservation> FanSensors,
    double? CpuTempCelsius = null,
    double? GpuTempCelsius = null,
    string? ObservedProviderIdentity = null,
    DateTimeOffset? SampleTimestampUtc = null,
    string? Error = null,
    DateTimeOffset? LocalReceiptUtc = null,
    double? ObservationAgeSeconds = null,
    string FreshnessStatus = "UNKNOWN_OBSERVATION_FRESHNESS",
    string CompatibilityStage = "DOCUMENTED_BOARD_MATCH_ONLY",
    bool LiveTelemetryVerified = false,
    OmenMonServerIdentityObservation? ServerIdentity = null,
    DateTimeOffset? RequestStartedUtc = null,
    DateTimeOffset? ConnectedUtc = null,
    DateTimeOffset? IdentityVerifiedUtc = null);

public static class OmenMonFanPipeTelemetryAdapter
{
    public const int MaxValidFanRpm = 12000;
    public const double MinValidTempCelsius = 0.0;
    public const double MaxValidTempCelsius = 125.0;
    public const long MaxHashableExecutableBytes = 64L * 1024L * 1024L; // 64 MB bound (OEM-05/OEM-08)

    private static readonly Regex ValidLocalPipeNameRegex = new("^[A-Za-z0-9._-]{1,128}$", RegexOptions.Compiled);
    private static readonly Regex ValidSha256HexRegex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);
    private static readonly SemaphoreSlim ConcurrencyGate = new(2, 2);

    private sealed record CachedFileHash(string Sha256, long Length, long LastWriteUtcTicks, DateTimeOffset CachedAtUtc);
    private static readonly ConcurrentDictionary<string, CachedFileHash> FileHashCache = new(StringComparer.OrdinalIgnoreCase);

    public static readonly IReadOnlySet<string> DefaultDocumentedVictusBoards = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "8C3F"
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    public static bool IsValidLocalPipeName(string? pipeName, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pipeName)) { error = "pipe_name_empty"; return false; }
        string trimmed = pipeName.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) || trimmed.Contains('\\') || trimmed.Contains('/') || trimmed.Contains(':'))
        {
            error = "pipe_name_contains_path_or_traversal_characters";
            return false;
        }
        if (!ValidLocalPipeNameRegex.IsMatch(trimmed))
        {
            error = "pipe_name_malformed_or_too_long";
            return false;
        }
        return true;
    }

    public static string EvaluateBoardCompatibility(string? observedBoardId, IReadOnlyCollection<string>? supportedBoards = null)
    {
        if (string.IsNullOrWhiteSpace(observedBoardId)) return "UNKNOWN_BOARD";
        var allow = supportedBoards is { Count: > 0 }
            ? new HashSet<string>(supportedBoards, StringComparer.OrdinalIgnoreCase)
            : DefaultDocumentedVictusBoards;
        return allow.Contains(observedBoardId.Trim()) ? "DOCUMENTED_BOARD_MATCH" : "UNSUPPORTED_BOARD";
    }

    public static OmenMonServerIdentityObservation VerifyConnectedPipeServerIdentity(SafePipeHandle pipeHandle, OmenMonPipeAdapterOptions options)
        => VerifyConnectedPipeServerIdentityAsync(pipeHandle, options, CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<OmenMonServerIdentityObservation> VerifyConnectedPipeServerIdentityAsync(
        SafePipeHandle pipeHandle,
        OmenMonPipeAdapterOptions options,
        CancellationToken ct = default)
    {
        if (options.ServerIdentityVerifier is not null)
            return options.ServerIdentityVerifier(pipeHandle);

        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || pipeHandle is null || pipeHandle.IsInvalid)
            return new OmenMonServerIdentityObservation(false, null, null, null, null, false, "PIPE_HANDLE_INVALID_OR_NON_WINDOWS");

        if (!GetNamedPipeServerProcessId(pipeHandle, out uint serverPid) || serverPid == 0)
            return new OmenMonServerIdentityObservation(true, null, null, null, null, false, $"GET_NAMED_PIPE_SERVER_PID_FAILED:{Marshal.GetLastWin32Error()}");

        string? exePath = null;
        DateTimeOffset? createdUtc = null;
        try
        {
            using Process proc = Process.GetProcessById((int)serverPid);
            try { createdUtc = new DateTimeOffset(proc.StartTime.ToUniversalTime(), TimeSpan.Zero); } catch { }
            try { exePath = proc.MainModule?.FileName; } catch { }
        }
        catch (Exception ex)
        {
            return new OmenMonServerIdentityObservation(true, serverPid, null, null, null, false, $"SERVER_PROCESS_INSPECTION_FAILED:{ex.GetType().Name}");
        }

        // OEM-05: Require BOTH canonical executable path AND valid 64-hex SHA-256. Never accept path-only trust.
        bool hasPathTrust = !string.IsNullOrWhiteSpace(options.TrustedServerExecutablePath);
        bool hasHashTrust = !string.IsNullOrWhiteSpace(options.TrustedServerSha256);
        if (!hasPathTrust && !hasHashTrust)
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "NO_TRUSTED_SERVER_IDENTITY_CONFIGURED");
        if (hasPathTrust && !hasHashTrust)
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "PATH_ONLY_TRUST_REJECTED_SHA256_REQUIRED");
        if (!hasPathTrust && hasHashTrust)
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "HASH_ONLY_TRUST_REJECTED_PATH_REQUIRED");
        if (!ValidSha256HexRegex.IsMatch(options.TrustedServerSha256!.Trim()))
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "INVALID_TRUSTED_SHA256_FORMAT");

        // OR-05: Validate configured trusted executable path safely without unhandled exceptions.
        string rawExpected = options.TrustedServerExecutablePath!.Trim();
        if (rawExpected.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || rawExpected.Any(char.IsControl) || !Path.IsPathFullyQualified(rawExpected))
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "INVALID_TRUSTED_SERVER_PATH");

        string normExpected;
        try
        {
            normExpected = Path.GetFullPath(rawExpected);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "INVALID_TRUSTED_SERVER_PATH");
        }

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "SERVER_EXECUTABLE_PATH_UNAVAILABLE");

        string normActual;
        try
        {
            normActual = Path.GetFullPath(exePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "SERVER_EXECUTABLE_PATH_UNAVAILABLE");
        }

        if (!string.Equals(normActual, normExpected, StringComparison.OrdinalIgnoreCase))
            return new OmenMonServerIdentityObservation(true, serverPid, normActual, createdUtc, null, false, "SERVER_EXECUTABLE_PATH_MISMATCH");

        string? fileVersion = null;
        long fileLength = 0;
        long lastWriteTicks = 0;
        try
        {
            var fi = new FileInfo(normActual);
            fileLength = fi.Length;
            lastWriteTicks = fi.LastWriteTimeUtc.Ticks;
            if (fileLength > MaxHashableExecutableBytes)
                return new OmenMonServerIdentityObservation(true, serverPid, normActual, createdUtc, null, false, "SERVER_EXECUTABLE_TOO_LARGE_FOR_HASH", FileSizeBytes: fileLength);
            try { fileVersion = FileVersionInfo.GetVersionInfo(normActual).FileVersion; } catch { }
        }
        catch (Exception ex)
        {
            return new OmenMonServerIdentityObservation(true, serverPid, normActual, createdUtc, null, false, $"SERVER_EXECUTABLE_STAT_FAILED:{ex.GetType().Name}");
        }

        string exeSha;
        try
        {
            // OR-05: Fresh bounded 64 MiB SHA-256 verification by default (never trust length+mtime cache alone).
            exeSha = await ComputeBoundedSha256Async(normActual, fileLength, lastWriteTicks, options.BypassHashCache, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new OmenMonServerIdentityObservation(true, serverPid, normActual, createdUtc, null, false, $"SERVER_EXECUTABLE_HASH_READ_FAILED:{ex.GetType().Name}", FileVersion: fileVersion, FileSizeBytes: fileLength);
        }

        if (!string.Equals(exeSha, options.TrustedServerSha256!.Trim(), StringComparison.OrdinalIgnoreCase))
            return new OmenMonServerIdentityObservation(true, serverPid, normActual, createdUtc, exeSha, false, "SERVER_EXECUTABLE_SHA256_MISMATCH", FileVersion: fileVersion, FileSizeBytes: fileLength);

        return new OmenMonServerIdentityObservation(true, serverPid, normActual, createdUtc, exeSha, true, "SERVER_IDENTITY_VERIFIED", FileVersion: fileVersion, FileSizeBytes: fileLength);
    }

    internal static async Task<string> ComputeBoundedSha256Async(string path, long fileLength, long lastWriteTicks, bool bypassCache, CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!bypassCache
            && FileHashCache.TryGetValue(path, out CachedFileHash? cached)
            && cached.Length == fileLength
            && cached.LastWriteUtcTicks == lastWriteTicks
            && (now - cached.CachedAtUtc).TotalSeconds < 60.0)
        {
            return cached.Sha256;
        }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = new byte[65536];
        await using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > MaxHashableExecutableBytes)
                throw new IOException("executable_exceeded_max_hash_bound");
            sha.AppendData(buf, 0, read);
        }
        string hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        if (FileHashCache.Count > 32) FileHashCache.Clear();
        FileHashCache[path] = new CachedFileHash(hex, fileLength, lastWriteTicks, now);
        return hex;
    }

    public static async Task<OmenMonPipeTelemetryResult> ReadSingleSampleAsync(
        OmenMonPipeAdapterOptions options,
        Func<DateTimeOffset>? utcNow = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Func<DateTimeOffset> clock = utcNow ?? (() => DateTimeOffset.UtcNow);
        DateTimeOffset requestStartedUtc = clock();
        string compat = EvaluateBoardCompatibility(options.ObservedBoardId, options.SupportedBoards);

        if (!options.Enabled)
            return new(false, "PROVIDER_NOT_CONFIGURED", "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, false, false, false, false, false, compat, [], Error: "oem_pipe_adapter_disabled_explicit_configuration_required", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc);
        if (compat == "UNKNOWN_BOARD")
            return new(false, "UNKNOWN_BOARD_REJECTED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, true, false, false, false, false, compat, [], Error: "hardware_board_identity_unknown", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc);
        if (compat == "UNSUPPORTED_BOARD")
            return new(false, "UNSUPPORTED_BOARD_REJECTED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, true, false, false, false, false, compat, [], Error: $"hardware_board_not_in_allowlist:{options.ObservedBoardId}", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc);

        // OEM-06: Strict local pipe-name validation BEFORE NamedPipeClientStream construction.
        if (!IsValidLocalPipeName(options.PipeName, out string? pipeErr))
            return new(false, "INVALID_PIPE_NAME", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, true, false, false, false, false, compat, [], Error: pipeErr ?? "invalid_named_pipe_identifier", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc);

        if (ct.IsCancellationRequested)
            return new(false, "CANCELLED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED", false, true, false, false, false, false, compat, [], Error: "cancelled_before_connect", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc);

        int connectMs = Math.Clamp(options.ConnectTimeoutMs, 50, 5000);
        int readMs = Math.Clamp(options.ReadTimeoutMs, 50, 5000);
        int maxBytes = Math.Clamp(options.MaxFrameBytes, 32, 8192);

        bool enteredGate = false;
        try
        {
            enteredGate = await ConcurrencyGate.WaitAsync(connectMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(false, "CANCELLED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED", false, true, false, false, false, false, compat, [], Error: "cancelled_waiting_for_concurrency_slot", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc);
        }
        if (!enteredGate)
            return new(false, "CONCURRENCY_LIMIT_REACHED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_TIMEOUT" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, true, false, false, false, false, compat, [], Error: "oem_pipe_concurrency_limit_reached", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc);

        try
        {
            // OEM-06: Restricted client security context (TokenImpersonationLevel.Anonymous, HandleInheritability.None).
            using var pipe = new NamedPipeClientStream(".", options.PipeName.Trim(), PipeDirection.In, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous, HandleInheritability.None);
            try
            {
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connCts.CancelAfter(connectMs);
                await pipe.ConnectAsync(connCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new(false, "CANCELLED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED", false, true, false, false, false, false, compat, [], Error: "cancelled_during_connect", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                return new(false, "CONNECT_TIMEOUT_OR_UNAVAILABLE", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_TIMEOUT" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, true, false, false, false, false, compat, [], Error: $"pipe_connect_failed:{ex.GetType().Name}", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc);
            }
            DateTimeOffset connectedUtc = clock();

            // OEM-05 & OEM-08: Verify connected pipe server identity with cancellation propagation.
            OmenMonServerIdentityObservation serverId;
            try
            {
                serverId = await VerifyConnectedPipeServerIdentityAsync(pipe.SafePipeHandle, options, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new(false, "CANCELLED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED", true, true, true, false, false, false, compat, [], Error: "cancelled_during_identity_verification", LocalReceiptUtc: null, RequestStartedUtc: requestStartedUtc, ConnectedUtc: connectedUtc);
            }
            DateTimeOffset identityVerifiedUtc = clock();

            bool enforceServerTrust = !options.IsControlledFixture
                || options.ServerIdentityVerifier is not null
                || !string.IsNullOrWhiteSpace(options.TrustedServerExecutablePath)
                || !string.IsNullOrWhiteSpace(options.TrustedServerSha256);
            if (options.RequireVerifiedServerIdentity && enforceServerTrust && !serverId.Trusted)
            {
                return new(false, "PROVIDER_IDENTITY_UNVERIFIED", "PROVIDER_IDENTITY_UNVERIFIED",
                    ProviderDetected: true, ProviderConfigured: true, ProviderConnected: true,
                    ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                    HardwareCompatibilityStatus: compat, FanSensors: [],
                    Error: $"server_identity_unverified:{serverId.TrustStatus}",
                    LocalReceiptUtc: null, CompatibilityStage: "DOCUMENTED_BOARD_MATCH_ONLY",
                    LiveTelemetryVerified: false, ServerIdentity: serverId,
                    RequestStartedUtc: requestStartedUtc, ConnectedUtc: connectedUtc, IdentityVerifiedUtc: identityVerifiedUtc);
            }

            byte[] buffer = new byte[maxBytes + 1];
            int totalRead = 0;
            bool sawNewline = false;
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(readMs);
            try
            {
                while (totalRead <= maxBytes)
                {
                    int n = await pipe.ReadAsync(buffer.AsMemory(totalRead, 1), readCts.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        if (totalRead == 0)
                            return new(false, "PROVIDER_DISCONNECTED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_DISCONNECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", true, true, true, serverId.Trusted, false, false, compat, [], Error: "pipe_closed_before_frame", LocalReceiptUtc: null, ServerIdentity: serverId, RequestStartedUtc: requestStartedUtc, ConnectedUtc: connectedUtc, IdentityVerifiedUtc: identityVerifiedUtc);
                        break;
                    }
                    if (buffer[totalRead] == (byte)'\n') { sawNewline = true; break; }
                    totalRead++;
                    if (totalRead > maxBytes)
                        return new(false, "OVERSIZED_FRAME", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", true, true, true, serverId.Trusted, false, false, compat, [], Error: $"frame_exceeded_max_bytes:{maxBytes}", LocalReceiptUtc: null, ServerIdentity: serverId, RequestStartedUtc: requestStartedUtc, ConnectedUtc: connectedUtc, IdentityVerifiedUtc: identityVerifiedUtc);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new(false, "CANCELLED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED", true, true, true, serverId.Trusted, false, false, compat, [], Error: "cancelled_during_read", LocalReceiptUtc: null, ServerIdentity: serverId, RequestStartedUtc: requestStartedUtc, ConnectedUtc: connectedUtc, IdentityVerifiedUtc: identityVerifiedUtc);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                return new(false, "READ_TIMEOUT_OR_DISCONNECT", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_TIMEOUT" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", true, true, true, serverId.Trusted, false, false, compat, [], Error: $"pipe_read_failed:{ex.GetType().Name}", LocalReceiptUtc: null, ServerIdentity: serverId, RequestStartedUtc: requestStartedUtc, ConnectedUtc: connectedUtc, IdentityVerifiedUtc: identityVerifiedUtc);
            }

            // OR-06: Capture LocalReceiptUtc AFTER complete frame receipt.
            DateTimeOffset localReceiptUtc = clock();
            string line = Encoding.UTF8.GetString(buffer, 0, totalRead).TrimEnd('\r', ' ');
            OmenMonPipeTelemetryResult parsed = ParseUntrustedJsonFrame(line, sawNewline, options, compat, localReceiptUtc, serverId);
            return parsed with { RequestStartedUtc = requestStartedUtc, ConnectedUtc = connectedUtc, IdentityVerifiedUtc = identityVerifiedUtc };
        }
        finally
        {
            ConcurrencyGate.Release();
        }
    }

    public static OmenMonPipeTelemetryResult ParseUntrustedJsonFrame(
        string jsonLine,
        bool hadNewlineTerminator,
        OmenMonPipeAdapterOptions options,
        string hardwareCompatibilityStatus,
        DateTimeOffset nowUtc,
        OmenMonServerIdentityObservation? serverIdentity = null)
    {
        bool serverTrusted = serverIdentity?.Trusted == true;
        string rejectProv = options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED";
        if (options.RequireNewlineTerminator && !hadNewlineTerminator)
            return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], Error: "missing_newline_terminator", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);
        if (string.IsNullOrWhiteSpace(jsonLine))
            return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], Error: "empty_json_frame", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);

        if (HasDuplicateTopLevelJsonKeys(jsonLine, out string? dupKey))
            return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], Error: $"duplicate_json_key:{dupKey}", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);

        JsonDocument doc;
        try { doc = JsonDocument.Parse(jsonLine, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow }); }
        catch (JsonException) { return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], Error: "invalid_json_syntax", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity); }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], Error: "json_root_must_be_object", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);

            JsonElement root = doc.RootElement;
            string? selfReportedProvider = null;
            if (root.TryGetProperty("provider", out JsonElement provEl))
            {
                if (provEl.ValueKind != JsonValueKind.String)
                    return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], Error: "invalid_provider_field_type", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);
                selfReportedProvider = provEl.GetString();
            }

            if (!string.IsNullOrWhiteSpace(options.ExpectedProviderIdentity) &&
                !string.Equals(selfReportedProvider, options.ExpectedProviderIdentity, StringComparison.Ordinal))
            {
                return new(false, "UNEXPECTED_PROVIDER_IDENTITY", rejectProv, true, true, true, false, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, Error: $"expected_self_reported_provider:{options.ExpectedProviderIdentity},observed:{selfReportedProvider ?? "none"}", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);
            }

            if (root.TryGetProperty("unit", out JsonElement unitEl) || root.TryGetProperty("units", out unitEl))
            {
                if (unitEl.ValueKind != JsonValueKind.String || !string.Equals(unitEl.GetString(), "rpm", StringComparison.OrdinalIgnoreCase))
                    return new(false, "INVALID_UNITS", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, Error: $"unsupported_fan_units:{unitEl}", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);
            }

            // OEM-07: Distinguish LocalReceiptUtc vs ProviderObservationUtc; reject stale AND implausible future timestamps.
            DateTimeOffset? providerObsUtc = null;
            double? obsAgeSec = null;
            string freshness = "UNKNOWN_OBSERVATION_FRESHNESS";
            if (root.TryGetProperty("timestamp_utc", out JsonElement tsEl) || root.TryGetProperty("timestamp", out tsEl))
            {
                if (tsEl.ValueKind != JsonValueKind.String)
                    return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, Error: $"invalid_timestamp_type:{tsEl.ValueKind}", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);
                if (!DateTimeOffset.TryParse(tsEl.GetString(), out DateTimeOffset parsedTs))
                    return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, Error: "invalid_timestamp_utc", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);
                providerObsUtc = parsedTs.ToUniversalTime();
                obsAgeSec = (nowUtc - providerObsUtc.Value).TotalSeconds;
                double maxFutureSkew = Math.Max(0.0, options.MaxFutureClockSkewSeconds);
                if (obsAgeSec.Value < -maxFutureSkew)
                    return new(false, "FUTURE_TIMESTAMP_REJECTED", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, SampleTimestampUtc: providerObsUtc, Error: $"implausible_future_timestamp_seconds:{Math.Abs(obsAgeSec.Value):F1}", LocalReceiptUtc: nowUtc, ObservationAgeSeconds: obsAgeSec, FreshnessStatus: "IMPLAUSIBLE_FUTURE_OBSERVATION", ServerIdentity: serverIdentity);
                if (obsAgeSec.Value > options.StaleThresholdSeconds)
                    return new(false, "STALE_OBSERVATION", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_STALE" : "LIVE_OEM_TELEMETRY_STALE", true, true, true, serverTrusted, false, true, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, SampleTimestampUtc: providerObsUtc, Error: $"stale_sample_age_seconds:{obsAgeSec.Value:F1}", LocalReceiptUtc: nowUtc, ObservationAgeSeconds: obsAgeSec, FreshnessStatus: "STALE", ServerIdentity: serverIdentity);
                freshness = "FRESH";
            }

            var sensors = new List<FanSensorObservation>();
            string provTag = options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_VERIFIED" : (serverTrusted ? "LIVE_OEM_TELEMETRY_VERIFIED" : "PROVIDER_IDENTITY_UNVERIFIED");

            bool TryReadRpm(string propName, string fanId, string displayName, out string? err)
            {
                err = null;
                if (!root.TryGetProperty(propName, out JsonElement el)) return true;
                if (el.ValueKind == JsonValueKind.Null) return true;
                if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int rpm)) { err = $"invalid_rpm_value:{propName}"; return false; }
                if (rpm < 0 || rpm > MaxValidFanRpm) { err = $"rpm_out_of_range:{propName}={rpm}"; return false; }
                sensors.Add(new FanSensorObservation(
                    FanId: fanId,
                    DisplayName: displayName,
                    Provider: options.IsControlledFixture ? "oem.omenmon_fandata_pipe.fixture" : "oem.omenmon_fandata_pipe",
                    Rpm: rpm,
                    DutyCyclePercent: null,
                    Availability: "AVAILABLE",
                    RequiredPrivilege: "standard_user_ipc_consumer",
                    Freshness: freshness,
                    Note: $"{provTag}; board={hardwareCompatibilityStatus}; server_pid_verified={serverTrusted}; local_receipt_utc={nowUtc:O}; provider_ts={(providerObsUtc?.ToString("O") ?? "absent")}"));
                return true;
            }

            if (!TryReadRpm("cpu", "oem.fan.cpu", "CPU Fan", out string? cpuErr))
                return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, Error: cpuErr, LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);
            if (!TryReadRpm("gpu", "oem.fan.gpu", "GPU Fan", out string? gpuErr))
                return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, Error: gpuErr, LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);

            double? cpuTemp = null, gpuTemp = null;
            if (root.TryGetProperty("cpu_temp_c", out JsonElement ctEl) && ctEl.ValueKind == JsonValueKind.Number && ctEl.TryGetDouble(out double ctVal))
            {
                if (ctVal < MinValidTempCelsius || ctVal > MaxValidTempCelsius)
                    return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, Error: $"temp_out_of_range:cpu_temp_c={ctVal}", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);
                cpuTemp = ctVal;
            }
            if (root.TryGetProperty("gpu_temp_c", out JsonElement gtEl) && gtEl.ValueKind == JsonValueKind.Number && gtEl.TryGetDouble(out double gtVal))
            {
                if (gtVal < MinValidTempCelsius || gtVal > MaxValidTempCelsius)
                    return new(false, "MALFORMED_FRAME", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, Error: $"temp_out_of_range:gpu_temp_c={gtVal}", LocalReceiptUtc: nowUtc, ServerIdentity: serverIdentity);
                gpuTemp = gtVal;
            }

            if (sensors.Count == 0)
                return new(false, "NO_SUPPORTED_SENSORS", rejectProv, true, true, true, serverTrusted, false, false, hardwareCompatibilityStatus, [], cpuTemp, gpuTemp, selfReportedProvider, providerObsUtc, "no_valid_cpu_or_gpu_fan_rpm_fields", nowUtc, obsAgeSec, freshness, ServerIdentity: serverIdentity);

            bool liveVerified = !options.IsControlledFixture && serverTrusted;
            string compatStage = liveVerified ? "LIVE_TELEMETRY_VERIFIED" : (options.IsControlledFixture ? "CONTROLLED_FIXTURE_VERIFIED" : "DOCUMENTED_BOARD_MATCH_ONLY");
            return new(true, "AVAILABLE", provTag, true, true, true, serverTrusted, true, false, hardwareCompatibilityStatus, sensors, cpuTemp, gpuTemp, selfReportedProvider, providerObsUtc, null, nowUtc, obsAgeSec, freshness, compatStage, liveVerified, serverIdentity);
        }
    }

    private static bool HasDuplicateTopLevelJsonKeys(string json, out string? duplicateKey)
    {
        duplicateKey = null;
        try
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    string name = reader.GetString() ?? string.Empty;
                    if (!seen.Add(name)) { duplicateKey = name; return true; }
                    if (!reader.Read()) break;
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        reader.Skip();
                }
            }
            return false;
        }
        catch { return false; }
    }
}
