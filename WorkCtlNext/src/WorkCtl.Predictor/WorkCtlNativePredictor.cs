using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Management.Automation.Subsystem;
using System.Management.Automation.Subsystem.Prediction;
using System.Text;
using System.Text.Json;

/// <summary>
/// Precompiled, thin PowerShell 7+ ICommandPredictor adapter for WorkCtl R8.1F.
/// Eliminates per-pane Roslyn Add-Type compilation (~1.8s -> ~30-80ms) while keeping
/// WorkCtl's warm Named Pipe IPC server as the single authoritative command knowledge source.
/// Zero duplicated command catalogs; zero bundled System.Management.Automation copy;
/// zero raw command logging; strict single end-to-end deadline.
/// </summary>
public sealed class WorkCtlNativePredictor : ICommandPredictor
{
    public static readonly Guid PredictorId = new("d93f7a44-6f35-4d06-a2a9-7c8d94b71a12");
    public const string PredictorName = "WorkCtl";
    public const int DefaultEndToEndDeadlineMs = 45;
    private const int MaxResponseBytes = 65536;
    private const int FeedbackDeadlineMs = 35;

    private static readonly object RegistrationLock = new();
    private static WorkCtlNativePredictor? _registeredInstance;
    private static readonly object ObservedGenLock = new();
    private static readonly Dictionary<string, long> ObservedMaxGenerationBySession = new(StringComparer.Ordinal);

    private readonly bool _feedbackEnabled;
    private readonly object _corrLock = new();
    private readonly Dictionary<string, (string PredictionSessionId, string SuggestionId, string ToolId, string Category, string? Cwd, uint? NativeSession)> _returnedSuggestions
        = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _returnedOrder = new();
    private readonly HashSet<string> _acceptedSuggestionIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _acceptedOrder = new();
    private (string CommandLine, string PredictionSessionId, string SuggestionId, string ToolId, string Category, string? Cwd, uint NativeSession)? _lastAccepted;
    private uint? _lastDisplayedNativeSession;

    public WorkCtlNativePredictor() : this(false) { }

    public WorkCtlNativePredictor(bool feedbackEnabled)
    {
        _feedbackEnabled = feedbackEnabled;
    }

    public Guid Id => PredictorId;
    public string Name => PredictorName;
    public string Description => "WorkCtl R8.1F precompiled dynamic inline command predictor (warm local IPC; single knowledge authority)";

    /// <summary>
    /// Idempotently registers or replaces the WorkCtl predictor in PowerShell's SubsystemManager
    /// without duplicate registrations.
    /// </summary>
    public static WorkCtlNativePredictor RegisterOrReplace(bool feedbackEnabled)
    {
        lock (RegistrationLock)
        {
            if (_registeredInstance is not null && _registeredInstance._feedbackEnabled == feedbackEnabled)
                return _registeredInstance;

            try
            {
                SubsystemManager.UnregisterSubsystem(SubsystemKind.CommandPredictor, PredictorId);
            }
            catch
            {
                // Not registered yet.
            }

            var instance = new WorkCtlNativePredictor(feedbackEnabled);
            SubsystemManager.RegisterSubsystem(SubsystemKind.CommandPredictor, instance);
            _registeredInstance = instance;
            return instance;
        }
    }

    public static void Unregister()
    {
        lock (RegistrationLock)
        {
            try
            {
                SubsystemManager.UnregisterSubsystem(SubsystemKind.CommandPredictor, PredictorId);
            }
            catch
            {
                // Ignore if already unregistered.
            }
            _registeredInstance = null;
        }
    }

    public SuggestionPackage GetSuggestion(PredictionClient client, PredictionContext context, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return default;

        string input = context.InputAst?.Extent?.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(input) || input.Length < 2 || input.Length > 512)
            return default;

        if (input.IndexOf('\n') >= 0 || input.IndexOf('\r') >= 0)
            return default;

        List<PredictiveSuggestion> results = QueryWarmIpc(input, cancellationToken);
        return results.Count > 0 ? new SuggestionPackage(results) : default;
    }

    /// <summary>
    /// Shared compiled async Named Pipe client with ONE strict end-to-end deadline covering
    /// connect, zero-reflection Utf8JsonWriter serialization, write, server processing,
    /// response header read, and response body read.
    /// Reused by both WorkCtlNativePredictor and PowerShell 7 Register-ArgumentCompleter.
    /// </summary>
    public static string? QueryWarmIpcRaw(
        string input,
        int cursor,
        string shellName,
        string? cwd,
        int maxItems,
        int deadlineMs,
        CancellationToken ct = default)
    {
        string? pipeName = Environment.GetEnvironmentVariable("WORKCTL_IPC_PIPE");
        string? sessionId = Environment.GetEnvironmentVariable("WORKCTL_SESSION_ID");
        string? token = Environment.GetEnvironmentVariable("WORKCTL_INTELLIGENCE_TOKEN");
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(token))
            return null;

        int boundedDeadline = Math.Clamp(deadlineMs, 10, 500);
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(boundedDeadline);
        CancellationToken dTok = deadlineCts.Token;

        try
        {
            return QueryWarmIpcRawAsync(pipeName, sessionId, token, input, cursor, shellName, cwd, maxItems, dTok)
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> QueryWarmIpcRawAsync(
        string pipeName,
        string sessionId,
        string token,
        string input,
        int cursor,
        string shellName,
        string? cwd,
        int maxItems,
        CancellationToken dTok)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(dTok).ConfigureAwait(false);
        if (dTok.IsCancellationRequested)
            return null;

        string? effectiveCwd = !string.IsNullOrWhiteSpace(cwd)
            ? cwd
            : Environment.GetEnvironmentVariable("WORKCTL_SESSION_CWD");

        string requestId = string.Concat("pred-", Guid.NewGuid().ToString("N").AsSpan(0, 10));
        string? expectedGenEnv = Environment.GetEnvironmentVariable("WORKCTL_CONTEXT_GENERATION");
        long expectedContextGeneration = long.TryParse(expectedGenEnv, out long parsedGen) && parsedGen > 0 ? parsedGen : 0;

        var bufferWriter = new ArrayBufferWriter<byte>(512);
        // Reserve 4 bytes for length prefix
        Span<byte> headerSpan = bufferWriter.GetSpan(4);
        bufferWriter.Advance(4);

        using (var writer = new Utf8JsonWriter(bufferWriter))
        {
            writer.WriteStartObject();
            writer.WriteNumber("protocolVersion", 1);
            writer.WriteString("requestId", requestId);
            writer.WriteString("command", "intelligence.complete");
            writer.WriteString("targetSessionId", sessionId);
            writer.WriteStartObject("arguments");
            writer.WriteString("sessionToken", token);
            writer.WriteString("buffer", input ?? string.Empty);
            writer.WriteString("cursor", cursor.ToString());
            writer.WriteString("shell", string.IsNullOrWhiteSpace(shellName) ? "pwsh7" : shellName);
            writer.WriteString("maxItems", Math.Clamp(maxItems, 1, 24).ToString());
            if (!string.IsNullOrWhiteSpace(effectiveCwd))
                writer.WriteString("cwd", effectiveCwd);
            if (expectedContextGeneration > 0)
                writer.WriteString("expectedContextGeneration", expectedContextGeneration.ToString());
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        int payloadLen = bufferWriter.WrittenCount - 4;
        byte[] frameBuf = ArrayPool<byte>.Shared.Rent(bufferWriter.WrittenCount);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(frameBuf.AsSpan(0, 4), payloadLen);
            bufferWriter.WrittenSpan.Slice(4).CopyTo(frameBuf.AsSpan(4));
            await pipe.WriteAsync(frameBuf.AsMemory(0, bufferWriter.WrittenCount), dTok).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frameBuf);
        }

        byte[] respHdr = new byte[4];
        if (!await ReadExactAsync(pipe, respHdr, 4, dTok).ConfigureAwait(false))
            return null;

        int respLen = BinaryPrimitives.ReadInt32LittleEndian(respHdr);
        if (respLen <= 0 || respLen > MaxResponseBytes)
            return null;

        byte[] respBuf = ArrayPool<byte>.Shared.Rent(respLen);
        try
        {
            if (!await ReadExactAsync(pipe, respBuf, respLen, dTok).ConfigureAwait(false))
                return null;

            long minObservedGen = 0;
            lock (ObservedGenLock)
            {
                ObservedMaxGenerationBySession.TryGetValue(sessionId, out minObservedGen);
            }

            // R8.2A (A0-03): Complete IPC identity and envelope validation (requestId, sessionId, contextGeneration, duplicate keys).
            if (!ValidateResponseFrame(
                respBuf.AsSpan(0, respLen),
                requestId,
                sessionId,
                expectedContextGeneration,
                minObservedGen,
                out bool isOk,
                out long observedGen))
                return null;

            if (isOk && observedGen > 0)
            {
                lock (ObservedGenLock)
                {
                    if (ObservedMaxGenerationBySession.Count > 64 && !ObservedMaxGenerationBySession.ContainsKey(sessionId))
                        ObservedMaxGenerationBySession.Clear();
                    if (!ObservedMaxGenerationBySession.TryGetValue(sessionId, out long prev) || observedGen > prev)
                        ObservedMaxGenerationBySession[sessionId] = observedGen;
                }
            }

            return Encoding.UTF8.GetString(respBuf, 0, respLen);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(respBuf);
        }
    }

    private static bool IsValidJsonObjectFrame(
        ReadOnlySpan<byte> utf8Bytes,
        string expectedRequestId,
        string expectedSessionId,
        long expectedContextGeneration)
        => ValidateResponseFrame(utf8Bytes, expectedRequestId, expectedSessionId, expectedContextGeneration, 0, out _, out _);

    /// <summary>
    /// Validates a framed JSON IPC response against strict R8.2A (A0-03) identity contracts:
    /// - Rejects malformed JSON, non-object roots, trailing tokens, and duplicate identity/envelope keys.
    /// - Requires boolean 'ok'.
    /// - Preserves explicit error responses (ok == false) without requiring data.sessionId/contextGeneration,
    ///   while still enforcing requestId match if present.
    /// - Requires successful responses (ok == true) to contain exact requestId, data object,
    ///   exact data.sessionId, and valid positive data.contextGeneration matching expectedContextGeneration
    ///   when authorized (> 0) or non-regressing against minObservedContextGeneration.
    /// </summary>
    public static bool ValidateResponseFrame(ReadOnlySpan<byte> utf8Bytes,string expectedRequestId,string expectedSessionId,long expectedContextGeneration,long minObservedContextGeneration,out bool isOk,out long observedContextGeneration)
        => WorkCtlPredictorFrameValidator.ValidateResponseFrame(utf8Bytes,expectedRequestId,expectedSessionId,expectedContextGeneration,minObservedContextGeneration,out isOk,out observedContextGeneration);

    private List<PredictiveSuggestion> QueryWarmIpc(string input, CancellationToken ct)
    {
        var list = new List<PredictiveSuggestion>(4);
        string? sessionCwd = Environment.GetEnvironmentVariable("WORKCTL_SESSION_CWD");
        string? respJson = QueryWarmIpcRaw(input, input.Length, "pwsh7", sessionCwd, 6, DefaultEndToEndDeadlineMs, ct);
        if (string.IsNullOrWhiteSpace(respJson))
            return list;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(respJson);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("ok", out JsonElement okEl) || !okEl.GetBoolean())
                return list;
            if (!root.TryGetProperty("data", out JsonElement dataEl) || dataEl.ValueKind != JsonValueKind.Object)
                return list;

            int replaceStart = dataEl.TryGetProperty("replaceStart", out JsonElement rsEl) ? rsEl.GetInt32() : input.Length;
            int replaceLen = dataEl.TryGetProperty("replaceLength", out JsonElement rlEl) ? rlEl.GetInt32() : 0;
            if (replaceStart < 0 || replaceStart > input.Length)
                return list;

            if (dataEl.TryGetProperty("candidates", out JsonElement cands) && cands.ValueKind == JsonValueKind.Array)
            {
                string predSessId = "ps-" + Guid.NewGuid().ToString("N")[..8];
                int idx = 0;
                foreach (JsonElement cand in cands.EnumerateArray())
                {
                    if (ct.IsCancellationRequested || list.Count >= 4)
                        break;
                    if (cand.TryGetProperty("isDestructive", out JsonElement destEl) && destEl.GetBoolean())
                        continue;

                    string? insertText = cand.TryGetProperty("insertText", out JsonElement itEl) ? itEl.GetString() : null;
                    if (string.IsNullOrEmpty(insertText))
                        continue;

                    int end = Math.Min(input.Length, replaceStart + Math.Max(0, replaceLen));
                    string candidateLine = string.Concat(input.AsSpan(0, replaceStart), insertText, input.AsSpan(end));

                    if (candidateLine.StartsWith(input, StringComparison.OrdinalIgnoreCase) &&
                        candidateLine.Length > input.Length &&
                        candidateLine.IndexOf('\n') < 0 &&
                        candidateLine.IndexOf('\r') < 0)
                    {
                        string tip = cand.TryGetProperty("description", out JsonElement descEl) && descEl.ValueKind == JsonValueKind.String
                            ? descEl.GetString() ?? "WorkCtl"
                            : (cand.TryGetProperty("reason", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() ?? "WorkCtl" : "WorkCtl");
                        string toolId = cand.TryGetProperty("toolId", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
                        string category = cand.TryGetProperty("category", out JsonElement catEl) && catEl.ValueKind == JsonValueKind.String ? catEl.GetString() ?? "Command" : "Command";
                        string sugId = predSessId + "-" + idx.ToString();
                        idx++;

                        lock (_corrLock)
                        {
                            if (!_returnedSuggestions.ContainsKey(candidateLine))
                                _returnedOrder.Enqueue(candidateLine);

                            _returnedSuggestions[candidateLine] = (predSessId, sugId, toolId, category, sessionCwd, null);
                            while (_returnedOrder.Count > 32)
                            {
                                string oldest = _returnedOrder.Dequeue();
                                if (!string.Equals(oldest, candidateLine, StringComparison.OrdinalIgnoreCase))
                                    _returnedSuggestions.Remove(oldest);
                            }
                        }

                        list.Add(new PredictiveSuggestion(candidateLine, tip));
                    }
                }
            }
        }
        catch
        {
            // Never throw from ICommandPredictor; fail silent so PSReadLine stays responsive.
        }
        return list;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (n <= 0)
                return false;
            offset += n;
        }
        return true;
    }

    private void SendStructuralFeedbackAsync(string eventKind, string catalogCommandId, string suggestionId, string category, string predictionSessionId)
    {
        if (!_feedbackEnabled || string.IsNullOrWhiteSpace(catalogCommandId))
            return;

        string? pipeName = Environment.GetEnvironmentVariable("WORKCTL_IPC_PIPE");
        string? sessionId = Environment.GetEnvironmentVariable("WORKCTL_SESSION_ID");
        string? token = Environment.GetEnvironmentVariable("WORKCTL_INTELLIGENCE_TOKEN");
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(token))
            return;

        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(FeedbackDeadlineMs);
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);

                var bufferWriter = new ArrayBufferWriter<byte>(384);
                bufferWriter.GetSpan(4);
                bufferWriter.Advance(4);

                using (var writer = new Utf8JsonWriter(bufferWriter))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("protocolVersion", 1);
                    writer.WriteString("requestId", string.Concat("fb-", Guid.NewGuid().ToString("N").AsSpan(0, 10)));
                    writer.WriteString("command", "intelligence.feedback");
                    writer.WriteString("targetSessionId", sessionId);
                    writer.WriteStartObject("arguments");
                    writer.WriteString("sessionToken", token);
                    writer.WriteString("eventKind", eventKind);
                    writer.WriteString("catalogCommandId", catalogCommandId);
                    writer.WriteString("suggestionId", suggestionId ?? string.Empty);
                    writer.WriteString("suggestionCategory", category ?? string.Empty);
                    writer.WriteString("predictionSessionId", predictionSessionId ?? string.Empty);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                int payloadLen = bufferWriter.WrittenCount - 4;
                byte[] frameBuf = ArrayPool<byte>.Shared.Rent(bufferWriter.WrittenCount);
                try
                {
                    BinaryPrimitives.WriteInt32LittleEndian(frameBuf.AsSpan(0, 4), payloadLen);
                    bufferWriter.WrittenSpan.Slice(4).CopyTo(frameBuf.AsSpan(4));
                    await pipe.WriteAsync(frameBuf.AsMemory(0, bufferWriter.WrittenCount), cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(frameBuf);
                }
            }
            catch
            {
                // Non-blocking best-effort structural feedback.
            }
        });
    }

    public bool CanAcceptFeedback(PredictionClient client, PredictorFeedbackKind feedback) => _feedbackEnabled;

    public void OnSuggestionDisplayed(PredictionClient client, uint session, int countOrIndex)
    {
        if (!_feedbackEnabled)
            return;

        lock (_corrLock)
        {
            _lastDisplayedNativeSession = session;
        }
    }

    public void OnSuggestionAccepted(PredictionClient client, uint session, string acceptedSuggestion)
    {
        if (!_feedbackEnabled || string.IsNullOrWhiteSpace(acceptedSuggestion))
            return;

        string? currentCwd = Environment.GetEnvironmentVariable("WORKCTL_SESSION_CWD");
        (string PredictionSessionId, string SuggestionId, string ToolId, string Category, string? Cwd, uint? NativeSession) meta;
        lock (_corrLock)
        {
            // F-08: Require native prediction-session correlation and matching CWD; abstain if ambiguous.
            if (!_lastDisplayedNativeSession.HasValue || _lastDisplayedNativeSession.Value != session)
                return;
            if (!_returnedSuggestions.TryGetValue(acceptedSuggestion, out meta))
                return;
            if (!string.IsNullOrWhiteSpace(meta.Cwd) && !string.IsNullOrWhiteSpace(currentCwd) &&
                !string.Equals(meta.Cwd, currentCwd, StringComparison.OrdinalIgnoreCase))
                return;
            if (!_acceptedSuggestionIds.Add(meta.SuggestionId))
                return;

            _acceptedOrder.Enqueue(meta.SuggestionId);
            while (_acceptedOrder.Count > 64)
            {
                string oldSug = _acceptedOrder.Dequeue();
                _acceptedSuggestionIds.Remove(oldSug);
            }
            _lastAccepted = (acceptedSuggestion, meta.PredictionSessionId, meta.SuggestionId, meta.ToolId, meta.Category, meta.Cwd, session);
        }

        SendStructuralFeedbackAsync("Accepted", meta.ToolId, meta.SuggestionId, meta.Category, meta.PredictionSessionId);
    }

    public void OnCommandLineAccepted(PredictionClient client, IReadOnlyList<string> history) { }

    public void OnCommandLineExecuted(PredictionClient client, string commandLine, bool success)
    {
        if (!_feedbackEnabled || string.IsNullOrWhiteSpace(commandLine))
            return;

        string? currentCwd = Environment.GetEnvironmentVariable("WORKCTL_SESSION_CWD");
        (string CommandLine, string PredictionSessionId, string SuggestionId, string ToolId, string Category, string? Cwd, uint NativeSession)? corr;
        lock (_corrLock)
        {
            corr = _lastAccepted;
            _lastAccepted = null;
        }
        if (!corr.HasValue)
            return;

        // F-08: Do not attribute execution if CWD changed between acceptance and execution.
        if (!string.IsNullOrWhiteSpace(corr.Value.Cwd) && !string.IsNullOrWhiteSpace(currentCwd) &&
            !string.Equals(corr.Value.Cwd, currentCwd, StringComparison.OrdinalIgnoreCase))
            return;

        string execTrim = commandLine.Trim();
        string accTrim = corr.Value.CommandLine.Trim();
        if (string.IsNullOrEmpty(accTrim))
            return;

        bool exactMatch = string.Equals(execTrim, accTrim, StringComparison.OrdinalIgnoreCase);
        bool spaceBoundaryExtension = !exactMatch &&
            execTrim.Length > accTrim.Length &&
            execTrim.StartsWith(accTrim, StringComparison.OrdinalIgnoreCase) &&
            char.IsWhiteSpace(execTrim[accTrim.Length]);

        if (!exactMatch && !spaceBoundaryExtension)
            return;

        if (spaceBoundaryExtension)
        {
            SendStructuralFeedbackAsync("EditedAfterAcceptance", corr.Value.ToolId, corr.Value.SuggestionId, corr.Value.Category, corr.Value.PredictionSessionId);
        }
        SendStructuralFeedbackAsync(success ? "Succeeded" : "Failed", corr.Value.ToolId, corr.Value.SuggestionId, corr.Value.Category, corr.Value.PredictionSessionId);
    }
}
