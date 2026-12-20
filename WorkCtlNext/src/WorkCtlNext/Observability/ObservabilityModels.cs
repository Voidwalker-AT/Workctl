using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WorkCtlNext.Observability;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TelemetryCategory
{
    EssentialDiagnostics,
    Performance,
    Debug,
    PersonalizedLearning,
    AiTrainingData,
    RawTerminalRecording
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DiagnosticSeverity
{
    Debug,
    Info,
    Warning,
    Error,
    Critical
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExecutionReceiptState
{
    Requested,
    Running,
    Completed,
    Failed,
    Cancelled,
    TimedOut,
    Unknown
}

public sealed record WorkCtlDiagnosticEvent(
    int SchemaVersion,
    string EventId,
    DateTimeOffset TimestampUtc,
    DiagnosticSeverity Severity,
    string Component,
    TelemetryCategory Category,
    string SessionId,
    string? CorrelationId,
    string? OperationId,
    string EventName,
    long? DurationMs,
    string Outcome,
    string? ErrorClassification = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    public const int CurrentSchemaVersion = 1;
}

/// <summary>
/// Reusable execution and verification receipt contract for future Output and Verification panes.
/// Never infers success from terminal text alone; preserves explicit exit code, cancellation, and provenance.
/// </summary>
public sealed record ExecutionReceipt(
    string RunId,
    string? ProjectId,
    string Provider,
    string? DeclaredAction,
    string AuthorizedOperation,
    string WorkingDirectory,
    DateTimeOffset StartedUtc,
    DateTimeOffset? EndedUtc,
    long? DurationMs,
    int? ExitCode,
    bool Cancelled,
    ExecutionReceiptState State,
    string Provenance,
    IReadOnlyList<string>? ArtifactRefs = null);

/// <summary>
/// Privacy-first telemetry policy. Essential diagnostics and bounded performance metrics are local-only
/// by default; debug, learning, training data, and raw terminal recording are disabled by default;
/// external telemetry upload is permanently disabled.
/// </summary>
public sealed class TelemetryPrivacyPolicy
{
    public bool EssentialDiagnosticsEnabled { get; init; } = true;
    public bool PerformanceTelemetryEnabled { get; init; } = true;
    public bool DebugLoggingEnabled { get; init; } = false;
    public bool PersonalizedLearningEnabled { get; init; } = false;
    public bool AiTrainingDataEnabled { get; init; } = false;
    public bool RawTerminalRecordingEnabled { get; init; } = false;

    /// <summary>External telemetry transmission is strictly disabled and non-configurable.</summary>
    public bool ExternalTelemetryEnabled => false;

    private static readonly string[] ForbiddenMetadataKeys =
    [
        "password", "passwd", "secret", "token", "apikey", "api_key", "x-api-key", "authorization",
        "auth_header", "cookie", "jwt", "connection_string", "connectionstring", "private_key",
        "credential", "env", "raw_command", "raw_prompt", "raw_response", "keystroke",
        "shell_history", "vault_secret", "vault_token", "ulvo_vault", "file_content", "source_code",
        "exception_message", "stack_trace", "clipboard", "process_args", "command_args", "provider_output"
    ];

    private static readonly Regex SecretValueRegex = new(
        @"(?i)(bearer\s+[a-z0-9\-._~+/]+=*|authorization\s*[:=]\s*[^\s,;]+|gh[pous]_[a-z0-9]{16,}|github_pat_[a-z0-9_]{20,}|sk-[a-z0-9]{16,}|aiza[0-9a-z\-_]{20,}|(?:akia|asia)[0-9a-z]{16}|eyj[a-z0-9_\-]{10,}\.[a-z0-9_\-]{10,}\.[a-z0-9_\-]{10,}|https?://[^/\s:@]+:[^/\s@]+@[^\s]+|(?:password|passwd|api_key|apikey|token|secret)\s*[:=]\s*[^\s,;""']+|-----BEGIN\s+[A-Z ]+PRIVATE KEY-----)",
        RegexOptions.Compiled);

    public static bool ContainsSecret(string? value)
        => !string.IsNullOrWhiteSpace(value) && SecretValueRegex.IsMatch(value);

    public static string SanitizeText(string? raw, int maxLength = 256)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        // Always redact BEFORE truncating so secrets near the end of long strings cannot leak or evade matching.
        string cleanVal = SecretValueRegex.IsMatch(raw)
            ? SecretValueRegex.Replace(raw, "[REDACTED_SECRET]")
            : raw;

        if (cleanVal.Length > maxLength)
            cleanVal = cleanVal[..maxLength] + "...";
        return cleanVal;
    }

    public bool IsCategoryAllowed(TelemetryCategory category) => category switch
    {
        TelemetryCategory.EssentialDiagnostics => EssentialDiagnosticsEnabled,
        TelemetryCategory.Performance => PerformanceTelemetryEnabled,
        TelemetryCategory.Debug => DebugLoggingEnabled,
        TelemetryCategory.PersonalizedLearning => PersonalizedLearningEnabled,
        TelemetryCategory.AiTrainingData => AiTrainingDataEnabled,
        TelemetryCategory.RawTerminalRecording => RawTerminalRecordingEnabled,
        _ => false
    };

    public static IReadOnlyDictionary<string, string>? SanitizeMetadata(IReadOnlyDictionary<string, string>? raw)
    {
        if (raw is null || raw.Count == 0)
            return null;

        var safe = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in raw)
        {
            if (string.IsNullOrWhiteSpace(key))
                continue;

            string lowerKey = key.Trim().ToLowerInvariant();
            if (ForbiddenMetadataKeys.Any(f => lowerKey.Contains(f, StringComparison.Ordinal)))
            {
                safe[key] = "[EXCLUDED_SENSITIVE]";
                continue;
            }

            safe[key] = SanitizeText(value, 256);
        }

        return safe;
    }
}
