using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace WorkCtlNext.Providers;

/// <summary>
/// SC.6A.2/SC.6A.3 clean-room out-of-process read-only consumer for the documented OmenMon-Reborn
/// v1.5.0+ (commit 5a2636e / v1.6.2 435df1c) JSON-line named-pipe telemetry protocol
/// (\\.\pipe\OmenMon_FanData, format: {"cpu":4022,"gpu":3623}\n).
/// Never launches OmenMon, never writes to the pipe (PipeDirection.In only), never loads drivers,
/// never touches EC registers, authenticates pipe server PID/executable/hash via Win32
/// GetNamedPipeServerProcessId, and treats all pipe input as untrusted.
/// </summary>
public sealed record OmenMonServerIdentityObservation(
    bool IdentityChecked,
    uint? ServerPid,
    string? ExecutablePath,
    DateTimeOffset? ProcessCreationUtc,
    string? ExecutableSha256,
    bool Trusted,
    string TrustStatus,
    string ResidualRaceDisclosure = "Server PID identity is checked post-connect via GetNamedPipeServerProcessId + executable path/SHA-256; residual PID-reuse TOCTOU exists if the server exits and its PID is recycled before process inspection.");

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
    bool RequireNewlineTerminator = true);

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
    OmenMonServerIdentityObservation? ServerIdentity = null);

public static class OmenMonFanPipeTelemetryAdapter
{
    public const int MaxValidFanRpm = 25000;
    public const double MinValidTempCelsius = -20.0;
    public const double MaxValidTempCelsius = 135.0;

    private static readonly HashSet<string> DefaultDocumentedVictusBoards = new(StringComparer.OrdinalIgnoreCase)
    {
        "8C3F"
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    public static string EvaluateBoardCompatibility(string? observedBoardId, IReadOnlyCollection<string>? supportedBoards = null)
    {
        if (string.IsNullOrWhiteSpace(observedBoardId)) return "UNKNOWN_BOARD";
        var allow = supportedBoards is { Count: > 0 }
            ? new HashSet<string>(supportedBoards, StringComparer.OrdinalIgnoreCase)
            : DefaultDocumentedVictusBoards;
        return allow.Contains(observedBoardId.Trim()) ? "DOCUMENTED_BOARD_MATCH" : "UNSUPPORTED_BOARD";
    }

    public static OmenMonServerIdentityObservation VerifyConnectedPipeServerIdentity(SafePipeHandle pipeHandle, OmenMonPipeAdapterOptions options)
    {
        if (options.ServerIdentityVerifier is not null)
            return options.ServerIdentityVerifier(pipeHandle);

        if (!OperatingSystem.IsWindows() || pipeHandle is null || pipeHandle.IsInvalid)
            return new OmenMonServerIdentityObservation(false, null, null, null, null, false, "PIPE_HANDLE_INVALID_OR_NON_WINDOWS");

        if (!GetNamedPipeServerProcessId(pipeHandle, out uint serverPid) || serverPid == 0)
            return new OmenMonServerIdentityObservation(true, null, null, null, null, false, $"GET_NAMED_PIPE_SERVER_PID_FAILED:{Marshal.GetLastWin32Error()}");

        string? exePath = null;
        DateTimeOffset? createdUtc = null;
        string? exeSha = null;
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

        bool hasPathTrust = !string.IsNullOrWhiteSpace(options.TrustedServerExecutablePath);
        bool hasHashTrust = !string.IsNullOrWhiteSpace(options.TrustedServerSha256);
        if (!hasPathTrust && !hasHashTrust)
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "NO_TRUSTED_SERVER_IDENTITY_CONFIGURED");

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "SERVER_EXECUTABLE_PATH_UNAVAILABLE");

        if (hasPathTrust)
        {
            string normActual = Path.GetFullPath(exePath);
            string normExpected = Path.GetFullPath(options.TrustedServerExecutablePath!.Trim());
            if (!string.Equals(normActual, normExpected, StringComparison.OrdinalIgnoreCase))
                return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, "SERVER_EXECUTABLE_PATH_MISMATCH");
        }

        if (hasHashTrust)
        {
            try
            {
                using FileStream fs = new(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                exeSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            }
            catch (Exception ex)
            {
                return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, null, false, $"SERVER_EXECUTABLE_HASH_READ_FAILED:{ex.GetType().Name}");
            }
            if (!string.Equals(exeSha, options.TrustedServerSha256!.Trim(), StringComparison.OrdinalIgnoreCase))
                return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, exeSha, false, "SERVER_EXECUTABLE_SHA256_MISMATCH");
        }

        return new OmenMonServerIdentityObservation(true, serverPid, exePath, createdUtc, exeSha, true, "SERVER_IDENTITY_VERIFIED");
    }

    public static async Task<OmenMonPipeTelemetryResult> ReadSingleSampleAsync(
        OmenMonPipeAdapterOptions options,
        Func<DateTimeOffset>? utcNow = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        DateTimeOffset now = (utcNow ?? (() => DateTimeOffset.UtcNow))();
        string compat = EvaluateBoardCompatibility(options.ObservedBoardId, options.SupportedBoards);

        if (!options.Enabled)
            return new(false, "PROVIDER_NOT_CONFIGURED", "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, false, false, false, false, false, compat, [], Error: "oem_pipe_adapter_disabled_explicit_configuration_required", LocalReceiptUtc: now);
        if (compat == "UNKNOWN_BOARD")
            return new(false, "UNKNOWN_BOARD_REJECTED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, true, false, false, false, false, compat, [], Error: "hardware_board_identity_unknown", LocalReceiptUtc: now);
        if (compat == "UNSUPPORTED_BOARD")
            return new(false, "UNSUPPORTED_BOARD_REJECTED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, true, false, false, false, false, compat, [], Error: $"hardware_board_not_in_allowlist:{options.ObservedBoardId}", LocalReceiptUtc: now);

        int connectMs = Math.Clamp(options.ConnectTimeoutMs, 50, 5000);
        int readMs = Math.Clamp(options.ReadTimeoutMs, 50, 5000);
        int maxBytes = Math.Clamp(options.MaxFrameBytes, 32, 8192);

        using var pipe = new NamedPipeClientStream(".", options.PipeName, PipeDirection.In, PipeOptions.Asynchronous);
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(connectMs);
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(false, "CANCELLED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED", false, true, false, false, false, false, compat, [], Error: "cancelled_during_connect", LocalReceiptUtc: now);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException)
        {
            return new(false, "CONNECT_TIMEOUT_OR_UNAVAILABLE", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_TIMEOUT" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", false, true, false, false, false, false, compat, [], Error: $"pipe_connect_failed:{ex.GetType().Name}", LocalReceiptUtc: now);
        }

        // OEM-02: Verify connected named-pipe server process identity via Win32 GetNamedPipeServerProcessId.
        OmenMonServerIdentityObservation serverId = VerifyConnectedPipeServerIdentity(pipe.SafePipeHandle, options);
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
                LocalReceiptUtc: now, CompatibilityStage: "DOCUMENTED_BOARD_MATCH_ONLY",
                LiveTelemetryVerified: false, ServerIdentity: serverId);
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
                        return new(false, "PROVIDER_DISCONNECTED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_DISCONNECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", true, true, true, serverId.Trusted, false, false, compat, [], Error: "pipe_closed_before_frame", LocalReceiptUtc: now, ServerIdentity: serverId);
                    break;
                }
                if (buffer[totalRead] == (byte)'\n') { sawNewline = true; break; }
                totalRead++;
                if (totalRead > maxBytes)
                    return new(false, "OVERSIZED_FRAME", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", true, true, true, serverId.Trusted, false, false, compat, [], Error: $"frame_exceeded_max_bytes:{maxBytes}", LocalReceiptUtc: now, ServerIdentity: serverId);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(false, "CANCELLED", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED", true, true, true, serverId.Trusted, false, false, compat, [], Error: "cancelled_during_read", LocalReceiptUtc: now, ServerIdentity: serverId);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return new(false, "READ_TIMEOUT_OR_DISCONNECT", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_TIMEOUT" : "LIVE_OEM_PROVIDER_NOT_CONNECTED", true, true, true, serverId.Trusted, false, false, compat, [], Error: $"pipe_read_failed:{ex.GetType().Name}", LocalReceiptUtc: now, ServerIdentity: serverId);
        }

        string line = Encoding.UTF8.GetString(buffer, 0, totalRead).TrimEnd('\r', ' ');
        return ParseUntrustedJsonFrame(line, sawNewline, options, compat, now, serverId);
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

        // OEM-03: Reject duplicate top-level JSON keys before JsonDocument materialization.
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

            // OEM-03: Distinguish LocalReceiptUtc vs ProviderObservationUtc (SampleTimestampUtc).
            // Missing provider timestamp MUST NOT become FRESH.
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
                if (obsAgeSec.Value > options.StaleThresholdSeconds)
                    return new(false, "STALE_OBSERVATION", options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_STALE" : "LIVE_OEM_TELEMETRY_STALE", true, true, true, serverTrusted, false, true, hardwareCompatibilityStatus, [], ObservedProviderIdentity: selfReportedProvider, SampleTimestampUtc: providerObsUtc, Error: $"stale_sample_age_seconds:{obsAgeSec.Value:F1}", LocalReceiptUtc: nowUtc, ObservationAgeSeconds: obsAgeSec, FreshnessStatus: "STALE", ServerIdentity: serverIdentity);
                freshness = "FRESH";
            }

            var sensors = new List<FanSensorObservation>();
            string provTag = options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_VERIFIED" : (serverTrusted ? "LIVE_OEM_TELEMETRY_VERIFIED" : "PROVIDER_IDENTITY_UNVERIFIED");

            bool TryReadRpm(string propName, string fanId, string displayName, out string? err)
            {
                err = null;
                if (!root.TryGetProperty(propName, out JsonElement el)) return true; // Missing sensor is NOT 0 RPM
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
