using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkCtlNext.Ipc;

public static class IpcErrorCodes
{
    public const string InvalidFrame = "INVALID_FRAME";
    public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";
    public const string UnsupportedProtocolVersion = "UNSUPPORTED_PROTOCOL_VERSION";
    public const string UnauthorizedClient = "UNAUTHORIZED_CLIENT";
    public const string UnauthorizedSession = "UNAUTHORIZED_SESSION";
    public const string StaleContext = "STALE_CONTEXT";
    public const string FeatureDisabled = "FEATURE_DISABLED";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string UnknownCommand = "UNKNOWN_COMMAND";
    public const string MutationDisabled = "MUTATION_DISABLED";
    public const string MissingStateRevision = "MISSING_STATE_REVISION";
    public const string StaleStateRevision = "STALE_STATE_REVISION";
    public const string StaleTarget = "STALE_TARGET";
    public const string DuplicateRequestId = "DUPLICATE_REQUEST_ID";
    public const string ConfirmationRequired = "CONFIRMATION_REQUIRED";
    public const string ConfirmationMismatch = "CONFIRMATION_MISMATCH";
    public const string ServerBusy = "SERVER_BUSY";
    public const string ServerShuttingDown = "SERVER_SHUTTING_DOWN";
    public const string AmbiguousInstance = "AMBIGUOUS_INSTANCE";
    public const string InstanceNotFound = "INSTANCE_NOT_FOUND";
    public const string InternalError = "INTERNAL_ERROR";
}

public enum IpcCommandKind
{
    Unknown = 0,
    ReadOnly = 1,
    Mutating = 2
}

public sealed record IpcRequestEnvelope(
    int ProtocolVersion,
    string RequestId,
    string Command,
    string? TargetInstanceId = null,
    string? TargetWindowId = null,
    string? TargetWorkspaceId = null,
    string? TargetPaneId = null,
    string? TargetSessionId = null,
    long? ExpectedStateRevision = null,
    Dictionary<string, string>? Arguments = null,
    bool Confirmed = false,
    bool Compact = false);

public sealed record IpcResponseEnvelope(
    int ProtocolVersion,
    string RequestId,
    bool Ok,
    string Command,
    string? InstanceId = null,
    long? StateRevision = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    object? Data = null,
    IReadOnlyList<string>? Warnings = null);

public sealed record IpcClientIdentity(
    int ProcessId,
    int SessionId,
    string UserSid,
    uint IntegrityLevelRid);

public sealed class IpcProtocolException : Exception
{
    public string ErrorCode { get; }
    public IpcProtocolException(string errorCode, string message) : base(message)
    {
        ErrorCode = errorCode;
    }
}

public static class IpcProtocol
{
    public const int ProtocolVersion = 1;
    public const int MaxRequestBytes = 64 * 1024;
    public const int MaxResponseBytes = 1024 * 1024;
    public const int MaxConcurrentConnections = 8;
    public const int ReadTimeoutMs = 3000;
    public const int WriteTimeoutMs = 3000;
    public const int TotalRequestDeadlineMs = 5000;
    public const int MaxJsonDepth = 16;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = MaxJsonDepth,
        WriteIndented = false
    };

    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "context",
        "status",
        "window.list",
        "workspace.list",
        "pane.list",
        "session.list",
        "session.inspect",
        "capabilities",
        "version",
        "intelligence.complete",
        "intelligence.feedback"
    };

    private static readonly HashSet<string> MutatingCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "window.new",
        "workspace.new",
        "workspace.switch",
        "workspace.save",
        "workspace.restore",
        "pane.split",
        "pane.focus",
        "pane.maximize",
        "pane.restore",
        "open.surface",
        "open.editor",
        "open.preview"
    };

    public static IpcCommandKind ClassifyCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return IpcCommandKind.Unknown;

        string trimmed = command.Trim();
        if (ReadOnlyCommands.Contains(trimmed))
            return IpcCommandKind.ReadOnly;
        if (MutatingCommands.Contains(trimmed))
            return IpcCommandKind.Mutating;
        return IpcCommandKind.Unknown;
    }

    public static bool IsValidIdentifier(string? value, int maxLen = 96)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLen)
            return false;
        foreach (char c in value)
        {
            if (!(char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
                return false;
        }
        return true;
    }

    public static async Task WriteFrameAsync<T>(Stream stream, T payload, int maxBytes, CancellationToken cancellationToken)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (body.Length == 0 || body.Length > maxBytes)
            throw new IpcProtocolException(IpcErrorCodes.PayloadTooLarge, $"IPC frame size {body.Length} exceeds limit {maxBytes} bytes.");

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        writeCts.CancelAfter(WriteTimeoutMs);

        await stream.WriteAsync(header, writeCts.Token).ConfigureAwait(false);
        await stream.WriteAsync(body, writeCts.Token).ConfigureAwait(false);
        await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
    }

    public static async Task<byte[]> ReadFrameBytesAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readCts.CancelAfter(ReadTimeoutMs);

        byte[] header = new byte[4];
        await ReadExactAsync(stream, header, readCts.Token).ConfigureAwait(false);

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0)
            throw new IpcProtocolException(IpcErrorCodes.InvalidFrame, $"Invalid IPC frame length {length}.");
        if (length > maxBytes)
            throw new IpcProtocolException(IpcErrorCodes.PayloadTooLarge, $"IPC frame length {length} exceeds maximum allowed {maxBytes} bytes.");

        byte[] body = new byte[length];
        await ReadExactAsync(stream, body, readCts.Token).ConfigureAwait(false);
        return body;
    }

    public static T DeserializeChecked<T>(byte[] utf8Json)
    {
        try
        {
            // Enforce MaxDepth strictly via Utf8JsonReader before binding
            var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = MaxJsonDepth });
            while (reader.Read()) { }

            T? obj = JsonSerializer.Deserialize<T>(utf8Json, JsonOptions);
            if (obj is null)
                throw new IpcProtocolException(IpcErrorCodes.InvalidRequest, "IPC JSON payload deserialized to null.");
            return obj;
        }
        catch (IpcProtocolException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest, $"Malformed or over-deep IPC JSON payload: {ex.Message}");
        }
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
                throw new IpcProtocolException(IpcErrorCodes.InvalidFrame, "Unexpected EOF while reading IPC frame.");
            offset += n;
        }
    }
}
