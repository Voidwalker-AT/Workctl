using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace WorkCtlNext.Providers;

/// <summary>
/// SC.6A.2 clean-room out-of-process read-only consumer for the documented OmenMon-Reborn v1.5.0+
/// JSON-line named-pipe telemetry protocol (\\.\pipe\OmenMon_FanData, format: {"cpu":4022,"gpu":3623}\n).
/// Never launches OmenMon, never writes to the pipe (PipeDirection.In only), never loads drivers,
/// never touches EC registers, and treats all pipe input as untrusted.
/// </summary>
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
    bool IsControlledFixture = false);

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
    string? Error = null);

public static class OmenMonFanPipeTelemetryAdapter
{
    public const int MaxValidFanRpm = 25000;
    public const double MinValidTempCelsius = -20.0;
    public const double MaxValidTempCelsius = 135.0;

    private static readonly HashSet<string> DefaultDocumentedVictusBoards = new(StringComparer.OrdinalIgnoreCase)
    {
        "8C3F"
    };

    public static async Task<OmenMonPipeTelemetryResult> ReadSingleSampleAsync(
        OmenMonPipeAdapterOptions options,
        Func<DateTimeOffset>? utcNow = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        DateTimeOffset now = (utcNow ?? (() => DateTimeOffset.UtcNow))();
        string compat = EvaluateBoardCompatibility(options.ObservedBoardId, options.SupportedBoards);

        if (!options.Enabled)
        {
            return new OmenMonPipeTelemetryResult(
                false, "PROVIDER_NOT_CONFIGURED", "LIVE_OEM_PROVIDER_NOT_CONNECTED",
                ProviderDetected: false, ProviderConfigured: false, ProviderConnected: false,
                ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                HardwareCompatibilityStatus: compat, FanSensors: [],
                Error: "oem_pipe_adapter_disabled_explicit_configuration_required");
        }

        if (compat == "UNKNOWN_BOARD")
        {
            return new OmenMonPipeTelemetryResult(
                false, "UNKNOWN_BOARD_REJECTED",
                options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED",
                ProviderDetected: false, ProviderConfigured: true, ProviderConnected: false,
                ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                HardwareCompatibilityStatus: compat, FanSensors: [],
                Error: "hardware_board_identity_unknown");
        }

        if (compat == "UNSUPPORTED_BOARD")
        {
            return new OmenMonPipeTelemetryResult(
                false, "UNSUPPORTED_BOARD_REJECTED",
                options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED",
                ProviderDetected: false, ProviderConfigured: true, ProviderConnected: false,
                ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                HardwareCompatibilityStatus: compat, FanSensors: [],
                Error: $"board_not_in_supported_list:{options.ObservedBoardId}");
        }

        if (string.IsNullOrWhiteSpace(options.PipeName) || options.PipeName.Contains("..", StringComparison.Ordinal)
            || options.PipeName.Contains('\\') || options.PipeName.Contains('/'))
        {
            return new OmenMonPipeTelemetryResult(
                false, "INVALID_PIPE_NAME", "LIVE_OEM_PROVIDER_NOT_CONNECTED",
                ProviderDetected: false, ProviderConfigured: true, ProviderConnected: false,
                ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                HardwareCompatibilityStatus: compat, FanSensors: [],
                Error: "invalid_named_pipe_identifier");
        }

        if (ct.IsCancellationRequested)
        {
            return new OmenMonPipeTelemetryResult(
                false, "CANCELLED",
                options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED",
                ProviderDetected: false, ProviderConfigured: true, ProviderConnected: false,
                ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                HardwareCompatibilityStatus: compat, FanSensors: [],
                Error: "cancelled_before_connect");
        }

        int connectMs = Math.Clamp(options.ConnectTimeoutMs, 50, 3000);
        int readMs = Math.Clamp(options.ReadTimeoutMs, 50, 3000);
        int maxBytes = Math.Clamp(options.MaxFrameBytes, 64, 4096);

        using var pipe = new NamedPipeClientStream(".", options.PipeName, PipeDirection.In, PipeOptions.Asynchronous);
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(connectMs);
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new OmenMonPipeTelemetryResult(
                false, "CANCELLED",
                options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED",
                ProviderDetected: false, ProviderConfigured: true, ProviderConnected: false,
                ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                HardwareCompatibilityStatus: compat, FanSensors: [],
                Error: "cancelled_during_connect");
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException)
        {
            return new OmenMonPipeTelemetryResult(
                false, "CONNECT_TIMEOUT_OR_UNAVAILABLE",
                options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_TIMEOUT" : "LIVE_OEM_PROVIDER_NOT_CONNECTED",
                ProviderDetected: false, ProviderConfigured: true, ProviderConnected: false,
                ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                HardwareCompatibilityStatus: compat, FanSensors: [],
                Error: $"pipe_connect_failed:{ex.GetType().Name}");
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
                    {
                        return new OmenMonPipeTelemetryResult(
                            false, "PROVIDER_DISCONNECTED",
                            options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_DISCONNECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED",
                            ProviderDetected: true, ProviderConfigured: true, ProviderConnected: true,
                            ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                            HardwareCompatibilityStatus: compat, FanSensors: [],
                            Error: "pipe_closed_before_frame");
                    }
                    break;
                }
                if (buffer[totalRead] == (byte)'\n')
                {
                    sawNewline = true;
                    break;
                }
                totalRead++;
                if (totalRead > maxBytes)
                {
                    return new OmenMonPipeTelemetryResult(
                        false, "OVERSIZED_FRAME",
                        options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED",
                        ProviderDetected: true, ProviderConfigured: true, ProviderConnected: true,
                        ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                        HardwareCompatibilityStatus: compat, FanSensors: [],
                        Error: $"frame_exceeded_max_bytes:{maxBytes}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new OmenMonPipeTelemetryResult(
                false, "CANCELLED",
                options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_CANCELLED" : "LIVE_FAN_TELEMETRY_NOT_EXECUTED",
                ProviderDetected: true, ProviderConfigured: true, ProviderConnected: true,
                ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                HardwareCompatibilityStatus: compat, FanSensors: [],
                Error: "cancelled_during_read");
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return new OmenMonPipeTelemetryResult(
                false, "READ_TIMEOUT_OR_DISCONNECT",
                options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_TIMEOUT" : "LIVE_OEM_PROVIDER_NOT_CONNECTED",
                ProviderDetected: true, ProviderConfigured: true, ProviderConnected: true,
                ProviderIdentityVerified: false, TelemetryAvailable: false, TelemetryStale: false,
                HardwareCompatibilityStatus: compat, FanSensors: [],
                Error: $"pipe_read_failed:{ex.GetType().Name}");
        }

        string line = Encoding.UTF8.GetString(buffer, 0, totalRead).TrimEnd('\r', ' ');
        return ParseUntrustedJsonFrame(line, sawNewline, options, compat, now);
    }

    public static OmenMonPipeTelemetryResult ParseUntrustedJsonFrame(
        string jsonLine,
        bool hadNewlineTerminator,
        OmenMonPipeAdapterOptions options,
        string hardwareCompatibilityStatus,
        DateTimeOffset nowUtc)
    {
        string rejectProv = options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_REJECTED" : "LIVE_OEM_PROVIDER_NOT_CONNECTED";
        if (string.IsNullOrWhiteSpace(jsonLine))
        {
            return new OmenMonPipeTelemetryResult(
                false, "MALFORMED_FRAME", rejectProv, true, true, true, false, false, false,
                hardwareCompatibilityStatus, [], Error: "empty_json_frame");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonLine, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException)
        {
            return new OmenMonPipeTelemetryResult(
                false, "MALFORMED_FRAME", rejectProv, true, true, true, false, false, false,
                hardwareCompatibilityStatus, [], Error: "invalid_json_syntax");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new OmenMonPipeTelemetryResult(
                    false, "MALFORMED_FRAME", rejectProv, true, true, true, false, false, false,
                    hardwareCompatibilityStatus, [], Error: "json_root_must_be_object");
            }

            JsonElement root = doc.RootElement;

            // Optional provider identity check
            string? observedProvider = null;
            if (root.TryGetProperty("provider", out JsonElement provEl) && provEl.ValueKind == JsonValueKind.String)
                observedProvider = provEl.GetString();

            bool identityVerified = false;
            if (!string.IsNullOrWhiteSpace(options.ExpectedProviderIdentity))
            {
                if (!string.Equals(observedProvider, options.ExpectedProviderIdentity, StringComparison.Ordinal))
                {
                    return new OmenMonPipeTelemetryResult(
                        false, "UNEXPECTED_PROVIDER_IDENTITY", rejectProv, true, true, true, false, false, false,
                        hardwareCompatibilityStatus, [], ObservedProviderIdentity: observedProvider,
                        Error: $"expected_provider:{options.ExpectedProviderIdentity},observed:{observedProvider ?? "absent"}");
                }
                identityVerified = true;
            }

            // Optional unit validation (must be rpm if specified)
            if (root.TryGetProperty("unit", out JsonElement unitEl) || root.TryGetProperty("units", out unitEl))
            {
                if (unitEl.ValueKind != JsonValueKind.String || !string.Equals(unitEl.GetString()?.Trim(), "rpm", StringComparison.OrdinalIgnoreCase))
                {
                    return new OmenMonPipeTelemetryResult(
                        false, "INVALID_UNITS", rejectProv, true, true, true, identityVerified, false, false,
                        hardwareCompatibilityStatus, [], ObservedProviderIdentity: observedProvider,
                        Error: $"unsupported_fan_unit:{unitEl}");
                }
            }

            // Optional freshness timestamp validation
            DateTimeOffset sampleTime = nowUtc;
            if ((root.TryGetProperty("timestamp_utc", out JsonElement tsEl) || root.TryGetProperty("timestamp", out tsEl)) && tsEl.ValueKind == JsonValueKind.String)
            {
                if (!DateTimeOffset.TryParse(tsEl.GetString(), out DateTimeOffset parsedTs))
                {
                    return new OmenMonPipeTelemetryResult(
                        false, "MALFORMED_FRAME", rejectProv, true, true, true, identityVerified, false, false,
                        hardwareCompatibilityStatus, [], ObservedProviderIdentity: observedProvider,
                        Error: "invalid_timestamp_utc");
                }
                sampleTime = parsedTs.ToUniversalTime();
                double ageSec = (nowUtc - sampleTime).TotalSeconds;
                if (ageSec > Math.Max(1.0, options.StaleThresholdSeconds) || ageSec < -60.0)
                {
                    return new OmenMonPipeTelemetryResult(
                        false, "STALE_OBSERVATION", rejectProv, true, true, true, identityVerified, false, true,
                        hardwareCompatibilityStatus, [], ObservedProviderIdentity: observedProvider,
                        SampleTimestampUtc: sampleTime, Error: $"stale_sample_age_seconds:{ageSec:F1}");
                }
            }

            var sensors = new List<FanSensorObservation>();
            string provSource = options.IsControlledFixture ? "controlled_oem_fandata_pipe_fixture" : "omenmon_fandata_pipe";

            bool TryReadRpm(string propName, string sensorId, string displayName, out string? err)
            {
                err = null;
                if (!root.TryGetProperty(propName, out JsonElement el)) return true; // Missing sensor is NOT 0 RPM
                if (el.ValueKind == JsonValueKind.Null) return true;
                if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int rpm))
                {
                    err = $"invalid_rpm_type:{propName}";
                    return false;
                }
                if (rpm < 0 || rpm > MaxValidFanRpm)
                {
                    err = $"rpm_out_of_range:{propName}={rpm}";
                    return false;
                }
                sensors.Add(new FanSensorObservation(
                    FanId: sensorId,
                    DisplayName: displayName,
                    Provider: "oem.omenmon_fandata_pipe",
                    Rpm: rpm,
                    DutyCyclePercent: null,
                    Availability: HardwareCapabilityStatus.SupportedAndVerified,
                    RequiredPrivilege: "standard_user_ipc_consumer",
                    Freshness: "FRESH",
                    Note: $"Read-only named-pipe telemetry ({provSource}; {(hadNewlineTerminator ? "jsonl" : "eof")}; units=RPM)."));
                return true;
            }

            if (!TryReadRpm("cpu", "oem.fan.cpu", "CPU Fan", out string? cpuErr))
                return new OmenMonPipeTelemetryResult(false, "MALFORMED_FRAME", rejectProv, true, true, true, identityVerified, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: observedProvider, Error: cpuErr);
            if (!TryReadRpm("gpu", "oem.fan.gpu", "GPU Fan", out string? gpuErr))
                return new OmenMonPipeTelemetryResult(false, "MALFORMED_FRAME", rejectProv, true, true, true, identityVerified, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: observedProvider, Error: gpuErr);

            // Optional temperature fields if present in extended frames
            double? cpuTemp = null;
            double? gpuTemp = null;
            if (root.TryGetProperty("cpu_temp_c", out JsonElement ctEl) && ctEl.ValueKind == JsonValueKind.Number && ctEl.TryGetDouble(out double ctVal))
            {
                if (ctVal < MinValidTempCelsius || ctVal > MaxValidTempCelsius)
                    return new OmenMonPipeTelemetryResult(false, "MALFORMED_FRAME", rejectProv, true, true, true, identityVerified, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: observedProvider, Error: $"temp_out_of_range:cpu_temp_c={ctVal}");
                cpuTemp = ctVal;
            }
            if (root.TryGetProperty("gpu_temp_c", out JsonElement gtEl) && gtEl.ValueKind == JsonValueKind.Number && gtEl.TryGetDouble(out double gtVal))
            {
                if (gtVal < MinValidTempCelsius || gtVal > MaxValidTempCelsius)
                    return new OmenMonPipeTelemetryResult(false, "MALFORMED_FRAME", rejectProv, true, true, true, identityVerified, false, false, hardwareCompatibilityStatus, [], ObservedProviderIdentity: observedProvider, Error: $"temp_out_of_range:gpu_temp_c={gtVal}");
                gpuTemp = gtVal;
            }

            if (sensors.Count == 0)
            {
                return new OmenMonPipeTelemetryResult(
                    false, "NO_SUPPORTED_SENSORS", rejectProv, true, true, true, identityVerified, false, false,
                    hardwareCompatibilityStatus, [], cpuTemp, gpuTemp, observedProvider, sampleTime,
                    Error: "frame_contained_no_supported_fan_sensors");
            }

            string okProv = options.IsControlledFixture ? "CONTROLLED_OEM_TELEMETRY_VERIFIED" : "LIVE_OEM_PROVIDER_CONNECTED";
            return new OmenMonPipeTelemetryResult(
                true, "AVAILABLE", okProv, true, true, true, identityVerified, true, false,
                hardwareCompatibilityStatus, sensors, cpuTemp, gpuTemp, observedProvider, sampleTime);
        }
    }

    public static string EvaluateBoardCompatibility(string? observedBoardId, IReadOnlyCollection<string>? supportedBoards)
    {
        if (string.IsNullOrWhiteSpace(observedBoardId)) return "UNKNOWN_BOARD";
        IReadOnlyCollection<string> allow = supportedBoards ?? DefaultDocumentedVictusBoards;
        return allow.Any(b => string.Equals(b, observedBoardId.Trim(), StringComparison.OrdinalIgnoreCase))
            ? "VERIFIED_COMPATIBLE"
            : "UNSUPPORTED_BOARD";
    }
}
