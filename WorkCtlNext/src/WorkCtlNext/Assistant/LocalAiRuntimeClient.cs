using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Core;

namespace WorkCtlNext.Assistant;

public enum LocalLlmApiProfile
{
    Auto = 0,
    OllamaNative = 1,
    OpenAiCompatible = 2
}

public enum LocalLlmFailureCategory
{
    None = 0,
    QueueFull = 1,
    LoopbackRejected = 2,
    ConnectTimeout = 3,
    FirstTokenTimeout = 4,
    StreamStallTimeout = 5,
    OverallTimeout = 6,
    Cancelled = 7,
    HttpError = 8,
    InvalidResponse = 9
}

public sealed record LocalLlmRequestOptions(
    string? ModelOverride = null,
    int? NumCtx = null,
    int? MaxTokens = null,
    bool? EnableThinking = null,
    bool Stream = true,
    string? KeepAlive = null,
    object? JsonSchemaFormat = null,
    TimeSpan? ConnectTimeout = null,
    TimeSpan? FirstTokenTimeout = null,
    TimeSpan? StreamStallTimeout = null,
    TimeSpan? OverallTimeout = null);

public sealed record LocalLlmCallResult(
    bool Succeeded,
    string? Content,
    LocalLlmFailureCategory FailureCategory,
    string? ErrorDetail,
    double? TtftMs,
    double TotalMs,
    string ModelUsed,
    LocalLlmApiProfile ProfileUsed,
    int ChunksReceived = 0,
    int? PromptTokens = null,
    int? CompletionTokens = null,
    double? TokensPerSecond = null);

public sealed record OllamaLoadedModelInfo(
    string Name,
    long SizeBytes,
    long SizeVramBytes);

public enum LocalAiCancellationState
{
    Idle = 0,
    Queued = 1,
    Connecting = 2,
    AwaitingFirstToken = 3,
    Streaming = 4,
    CancelRequested = 5,
    CancellingTransport = 6,
    DrainingPostCancel = 7,
    CancelledClean = 8,
    UnloadRequested = 9,
    UnloadedVerified = 10,
    UnloadStatusUnknown = 11
}

/// <summary>
/// Process-wide single-flight concurrency gate with bounded waiting queue (default max 2 waiters)
/// and explicit post-cancel drain guard so a new generation cannot overlap a draining cancelled stream.
/// </summary>
public sealed class LocalAiConcurrencyGate
{
    public static LocalAiConcurrencyGate Shared { get; } = new(maxQueuedWaiters: 2);

    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly int _maxQueuedWaiters;
    private int _waitingCount;
    private long _drainingUntilUtcTicks;
    private int _cancellationState = (int)LocalAiCancellationState.Idle;

    public LocalAiConcurrencyGate(int maxQueuedWaiters = 2)
    {
        _maxQueuedWaiters = Math.Clamp(maxQueuedWaiters, 0, 8);
    }

    public int CurrentWaitingCount => Volatile.Read(ref _waitingCount);

    public LocalAiCancellationState CurrentCancellationState => (LocalAiCancellationState)Volatile.Read(ref _cancellationState);

    public bool IsDrainingPostCancel => DateTime.UtcNow.Ticks < Volatile.Read(ref _drainingUntilUtcTicks);

    public void SetCancellationState(LocalAiCancellationState state)
    {
        Volatile.Write(ref _cancellationState, (int)state);
    }

    public void MarkPostCancelDrain(TimeSpan drainDuration)
    {
        if (drainDuration <= TimeSpan.Zero)
        {
            Volatile.Write(ref _drainingUntilUtcTicks, 0);
            SetCancellationState(LocalAiCancellationState.CancelledClean);
            return;
        }

        long targetTicks = DateTime.UtcNow.Add(drainDuration).Ticks;
        Volatile.Write(ref _drainingUntilUtcTicks, targetTicks);
        SetCancellationState(LocalAiCancellationState.DrainingPostCancel);
    }

    public async Task<IDisposable?> TryAcquireAsync(TimeSpan waitTimeout, CancellationToken cancellationToken)
    {
        // Enforce post-cancel drain gate: block or wait until any cancelled in-flight generation finishes draining.
        long drainUntil = Volatile.Read(ref _drainingUntilUtcTicks);
        long nowTicks = DateTime.UtcNow.Ticks;
        if (drainUntil > nowTicks)
        {
            TimeSpan remaining = TimeSpan.FromTicks(drainUntil - nowTicks);
            if (remaining > waitTimeout)
                return null;
            await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
            if (CurrentCancellationState == LocalAiCancellationState.DrainingPostCancel)
                SetCancellationState(LocalAiCancellationState.CancelledClean);
        }

        // Fast-path uncontended acquisition.
        if (_semaphore.Wait(0))
            return new Lease(_semaphore);

        int queued = Interlocked.Increment(ref _waitingCount);
        if (queued > _maxQueuedWaiters)
        {
            Interlocked.Decrement(ref _waitingCount);
            return null;
        }

        try
        {
            bool acquired = await _semaphore.WaitAsync(waitTimeout, cancellationToken).ConfigureAwait(false);
            return acquired ? new Lease(_semaphore) : null;
        }
        finally
        {
            Interlocked.Decrement(ref _waitingCount);
        }
    }

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                semaphore.Release();
        }
    }
}

public sealed record LocalModelUnloadResult(
    string Model,
    bool RequestSucceeded,
    bool VerifiedUnloaded,
    string Detail,
    string VerificationStatus = "UNKNOWN");

public sealed record LocalModelUnloadSummary(
    IReadOnlyList<LocalModelUnloadResult> Results,
    bool Succeeded,
    string Summary);

/// <summary>
/// Extended local LLM client interface supporting streaming deltas, explicit timeouts,
/// resource-aware model overrides, structured JSON schema enforcement, and explicit unload.
/// </summary>
public interface IStreamingLocalLlmClient : ILocalLlmClient
{
    Task<LocalLlmCallResult> GenerateStructuredAsync(
        string systemPrompt,
        string userPrompt,
        LocalLlmRequestOptions? options = null,
        Action<string>? onTokenDelta = null,
        CancellationToken cancellationToken = default);

    Task<bool> UnloadModelAsync(string? modelOverride = null, CancellationToken cancellationToken = default);

    Task<LocalModelUnloadResult> UnloadModelWithVerificationAsync(string? modelOverride = null, CancellationToken cancellationToken = default);

    void ApplySettings(AssistantSettings settings);

    bool TryApplySettings(AssistantSettings settings, out string? validationError);
}

/// <summary>
/// Hardened loopback-only local LLM runtime client supporting both Ollama native (/api/chat)
/// and OpenAI-compatible (/v1/chat/completions) endpoints, Qwen3 non-thinking sampling defaults,
/// structured JSON schema output, streaming with unified deadlines, cancellation,
/// process-wide single-flight concurrency gating, and verified keep_alive unload.
/// </summary>
public sealed class LocalAiRuntimeClient : IStreamingLocalLlmClient, IDisposable
{
    private readonly object _configSync = new();
    private HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly LocalAiConcurrencyGate _gate;
    private bool _disposed;

    private Uri _endpoint;
    private string _model;
    private LocalLlmApiProfile _apiProfile;
    private int _maxTokens;
    private int _numCtx;
    private int _keepAliveSeconds;
    private bool _enableThinking;
    private bool _enableStreaming;
    private TimeSpan _connectTimeout;
    private TimeSpan _firstTokenTimeout;
    private TimeSpan _streamStallTimeout;
    private TimeSpan _overallTimeout;
    private string? _lastApplyValidationError;

    public string? LastApplyValidationError
    {
        get { lock (_configSync) return _lastApplyValidationError; }
    }

    public Uri CurrentEndpoint
    {
        get { lock (_configSync) return _endpoint; }
    }

    public static readonly object AssistantJsonSchema = new
    {
        type = "object",
        properties = new
        {
            answer = new { type = "string" },
            suggested_command = new { type = new[] { "string", "null" } },
            shell = new { type = "string" },
            provider = new { type = "string" },
            risk = new { type = "string", @enum = new[] { "ReadOnly", "Execution", "Mutating", "Destructive", "Info" } },
            explanation = new { type = "string" },
            prerequisites = new { type = "array", items = new { type = "string" } },
            evidence = new { type = "array", items = new { type = "string" } },
            uncertainty = new { type = new[] { "string", "null" } }
        },
        required = new[] { "answer", "suggested_command", "risk", "explanation" }
    };

    public LocalAiRuntimeClient(
        string? endpointUrl = null,
        string? model = null,
        TimeSpan? timeout = null,
        int maxTokens = 256,
        LocalLlmApiProfile apiProfile = LocalLlmApiProfile.Auto,
        int numCtx = 2048,
        int keepAliveSeconds = 120,
        bool enableThinking = false,
        bool enableStreaming = true,
        HttpClient? httpClient = null,
        LocalAiConcurrencyGate? concurrencyGate = null)
    {
        string resolvedEndpoint = LocalAiRuntimeDiscovery.ResolveEndpointUrl(endpointUrl);
        string resolvedModel = LocalAiRuntimeDiscovery.ResolveModelName(model);

        if (!TryValidateStrictLoopback(resolvedEndpoint, out Uri? uri, out string? err) || uri is null)
            throw new ArgumentException(err ?? "Local AI endpoint must be a loopback (127.0.0.1 / localhost / ::1) URL.", nameof(endpointUrl));

        _endpoint = uri;
        _model = resolvedModel;
        _apiProfile = apiProfile;
        _maxTokens = Math.Clamp(maxTokens, 64, 1024);
        _numCtx = Math.Clamp(numCtx, 512, 8192);
        _keepAliveSeconds = Math.Clamp(keepAliveSeconds, 0, 1800);
        _enableThinking = enableThinking;
        _enableStreaming = enableStreaming;

        TimeSpan overall = timeout ?? TimeSpan.FromSeconds(45);
        _overallTimeout = overall;
        _connectTimeout = TimeSpan.FromSeconds(Math.Min(4, Math.Max(1, overall.TotalSeconds / 3)));
        _firstTokenTimeout = TimeSpan.FromSeconds(Math.Min(overall.TotalSeconds, 35));
        _streamStallTimeout = TimeSpan.FromSeconds(Math.Min(overall.TotalSeconds, 15));

        _gate = concurrencyGate ?? LocalAiConcurrencyGate.Shared;
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? CreateOwnedHttpClient(_connectTimeout);
    }

    private static HttpClient CreateOwnedHttpClient(TimeSpan connectTimeout)
        => new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = connectTimeout
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

    public void Dispose()
    {
        HttpClient? toDispose = null;
        lock (_configSync)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_ownsHttpClient)
                toDispose = _http;
        }
        toDispose?.Dispose();
    }

    public static bool TryValidateStrictLoopback(string? rawUrl, out Uri? uri, out string? error)
    {
        uri = null;
        if (!WorkCtlSettingsValidator.IsValidLoopbackEndpoint(rawUrl, out error))
            return false;

        if (!Uri.TryCreate(rawUrl!.Trim(), UriKind.Absolute, out Uri? parsed))
        {
            error = "Local AI endpoint must be a valid absolute URL.";
            return false;
        }

        uri = parsed;
        return true;
    }

    public static LocalLlmApiProfile ResolveEffectiveProfile(Uri endpoint, LocalLlmApiProfile configured)
    {
        if (configured != LocalLlmApiProfile.Auto)
            return configured;

        string path = endpoint.AbsolutePath;
        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) || endpoint.Port == 11434)
            return LocalLlmApiProfile.OllamaNative;

        return LocalLlmApiProfile.OpenAiCompatible;
    }

    public static bool IsQwen3Model(string modelName)
        => !string.IsNullOrWhiteSpace(modelName) &&
           modelName.Contains("qwen3", StringComparison.OrdinalIgnoreCase);

    public void ApplySettings(AssistantSettings settings)
        => TryApplySettings(settings, out _);

    public bool TryApplySettings(AssistantSettings settings, out string? validationError)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!TryValidateStrictLoopback(settings.LocalEndpointUrl, out Uri? uri, out validationError) || uri is null)
        {
            lock (_configSync)
            {
                _lastApplyValidationError = validationError ?? "Invalid loopback endpoint URL.";
            }
            return false;
        }

        LocalLlmApiProfile parsedProfile = settings.ApiProfile?.Trim() switch
        {
            var p when string.Equals(p, "OllamaNative", StringComparison.OrdinalIgnoreCase) => LocalLlmApiProfile.OllamaNative,
            var p when string.Equals(p, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase) => LocalLlmApiProfile.OpenAiCompatible,
            _ => LocalLlmApiProfile.Auto
        };

        HttpClient? oldClient = null;
        lock (_configSync)
        {
            _lastApplyValidationError = null;
            _endpoint = uri;
            if (!string.IsNullOrWhiteSpace(settings.ModelName))
                _model = settings.ModelName.Trim();
            _apiProfile = parsedProfile;
            _maxTokens = Math.Clamp(settings.MaxResponseTokens, 64, 1024);
            _numCtx = Math.Clamp(settings.NumCtx, 512, 8192);
            _keepAliveSeconds = Math.Clamp(settings.KeepAliveSeconds, 0, 1800);
            _enableThinking = settings.EnableThinkingMode;
            _enableStreaming = settings.EnableStreaming;
            _overallTimeout = TimeSpan.FromSeconds(Math.Clamp(settings.RequestTimeoutSeconds, 3, 120));
            TimeSpan newConnect = TimeSpan.FromSeconds(Math.Min(4, Math.Max(1, _overallTimeout.TotalSeconds / 3)));
            if (_ownsHttpClient && !_disposed && newConnect != _connectTimeout)
            {
                oldClient = _http;
                _http = CreateOwnedHttpClient(newConnect);
            }
            _connectTimeout = newConnect;
            _firstTokenTimeout = TimeSpan.FromSeconds(Math.Min(_overallTimeout.TotalSeconds, Math.Max(10, _overallTimeout.TotalSeconds * 0.85)));
            _streamStallTimeout = TimeSpan.FromSeconds(Math.Min(_overallTimeout.TotalSeconds, 15));
        }

        // Dispose replaced owned client cleanly after swapping reference.
        oldClient?.Dispose();
        return true;
    }

    public async Task<string?> GenerateJsonCompletionAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken)
    {
        LocalLlmCallResult res = await GenerateStructuredAsync(
            systemPrompt,
            userPrompt,
            options: null,
            onTokenDelta: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return res.Succeeded ? res.Content : null;
    }

    public async Task<LocalLlmCallResult> GenerateStructuredAsync(
        string systemPrompt,
        string userPrompt,
        LocalLlmRequestOptions? options = null,
        Action<string>? onTokenDelta = null,
        CancellationToken cancellationToken = default)
    {
        Stopwatch sw = Stopwatch.StartNew();
        Uri endpoint;
        string model;
        LocalLlmApiProfile profile;
        int maxTokens;
        int numCtx;
        int keepAliveSeconds;
        bool enableThinking;
        bool stream;
        TimeSpan firstTokenTimeout;
        TimeSpan stallTimeout;
        TimeSpan overallTimeout;

        lock (_configSync)
        {
            endpoint = _endpoint;
            model = string.IsNullOrWhiteSpace(options?.ModelOverride) ? _model : options.ModelOverride.Trim();
            profile = ResolveEffectiveProfile(_endpoint, _apiProfile);
            maxTokens = Math.Clamp(options?.MaxTokens ?? _maxTokens, 64, 1024);
            numCtx = Math.Clamp(options?.NumCtx ?? _numCtx, 512, 8192);
            keepAliveSeconds = _keepAliveSeconds;
            enableThinking = options?.EnableThinking ?? _enableThinking;
            stream = options?.Stream ?? _enableStreaming;
            firstTokenTimeout = options?.FirstTokenTimeout ?? _firstTokenTimeout;
            stallTimeout = options?.StreamStallTimeout ?? _streamStallTimeout;
            overallTimeout = options?.OverallTimeout ?? _overallTimeout;
        }

        if (!endpoint.IsLoopback)
        {
            return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.LoopbackRejected,
                "Endpoint rejected: non-loopback target.", null, sw.Elapsed.TotalMilliseconds, model, profile);
        }

        using CancellationTokenSource overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallCts.CancelAfter(overallTimeout);

        IDisposable? lease;
        try
        {
            TimeSpan queueWait = TimeSpan.FromSeconds(Math.Min(overallTimeout.TotalSeconds, 10));
            lease = await _gate.TryAcquireAsync(queueWait, overallCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LocalLlmFailureCategory cat = cancellationToken.IsCancellationRequested
                ? LocalLlmFailureCategory.Cancelled
                : LocalLlmFailureCategory.OverallTimeout;
            return new LocalLlmCallResult(false, null, cat, "Cancelled while waiting for local AI slot.", null, sw.Elapsed.TotalMilliseconds, model, profile);
        }

        if (lease is null)
        {
            return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.QueueFull,
                "Local AI concurrency queue is full; falling back to deterministic advisor.", null, sw.Elapsed.TotalMilliseconds, model, profile);
        }

        using (lease)
        {
            try
            {
                return profile == LocalLlmApiProfile.OllamaNative
                    ? await ExecuteOllamaNativeAsync(
                        endpoint, model, systemPrompt, userPrompt, numCtx, maxTokens,
                        enableThinking, stream, options?.KeepAlive ?? $"{keepAliveSeconds}s",
                        options?.JsonSchemaFormat ?? AssistantJsonSchema,
                        firstTokenTimeout, stallTimeout, onTokenDelta, sw, cancellationToken, overallCts.Token).ConfigureAwait(false)
                    : await ExecuteOpenAiCompatibleAsync(
                        endpoint, model, systemPrompt, userPrompt, maxTokens,
                        stream, options?.JsonSchemaFormat ?? AssistantJsonSchema,
                        firstTokenTimeout, stallTimeout, onTokenDelta, sw, cancellationToken, overallCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _gate.SetCancellationState(LocalAiCancellationState.CancellingTransport);
                _gate.MarkPostCancelDrain(TimeSpan.FromMilliseconds(250));
                return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.Cancelled,
                    "Request cancelled by caller; post-cancel drain gate engaged.", null, sw.Elapsed.TotalMilliseconds, model, profile);
            }
            catch (OperationCanceledException)
            {
                return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.OverallTimeout,
                    $"Local AI overall timeout ({overallTimeout.TotalSeconds:F0}s) exceeded.", null, sw.Elapsed.TotalMilliseconds, model, profile);
            }
            catch (HttpRequestException ex)
            {
                return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.HttpError,
                    ex.Message, null, sw.Elapsed.TotalMilliseconds, model, profile);
            }
            catch (Exception ex)
            {
                return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.InvalidResponse,
                    ex.Message, null, sw.Elapsed.TotalMilliseconds, model, profile);
            }
        }
    }

    public async Task<bool> UnloadModelAsync(string? modelOverride = null, CancellationToken cancellationToken = default)
    {
        LocalModelUnloadResult res = await UnloadModelWithVerificationAsync(modelOverride, cancellationToken).ConfigureAwait(false);
        return res.RequestSucceeded && res.VerifiedUnloaded;
    }

    public async Task<LocalModelUnloadResult> UnloadModelWithVerificationAsync(string? modelOverride = null, CancellationToken cancellationToken = default)
    {
        Uri endpoint;
        string model;
        LocalLlmApiProfile profile;
        HttpClient http;
        lock (_configSync)
        {
            endpoint = _endpoint;
            model = string.IsNullOrWhiteSpace(modelOverride) ? _model : modelOverride.Trim();
            profile = ResolveEffectiveProfile(_endpoint, _apiProfile);
            http = _http;
        }

        if (profile != LocalLlmApiProfile.OllamaNative || !endpoint.IsLoopback)
            return new LocalModelUnloadResult(model, false, false, "Skipped (non-Ollama or non-loopback endpoint).", "SKIPPED");

        _gate.SetCancellationState(LocalAiCancellationState.UnloadRequested);
        Uri chatUri = ResolveOllamaChatUri(endpoint);
        Uri psUri = new UriBuilder(endpoint) { Path = "/api/ps", Query = string.Empty }.Uri;
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var payload = new
        {
            model,
            messages = Array.Empty<object>(),
            keep_alive = 0
        };

        try
        {
            using HttpResponseMessage resp = await http.PostAsJsonAsync(chatUri, payload, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _gate.SetCancellationState(LocalAiCancellationState.UnloadStatusUnknown);
                return new LocalModelUnloadResult(model, false, false, $"Unload request returned HTTP {(int)resp.StatusCode}.", "REQUEST_FAILED");
            }

            // Verify residency via /api/ps so we NEVER falsely claim verified unload if /api/ps fails.
            try
            {
                using HttpResponseMessage psResp = await http.GetAsync(psUri, cts.Token).ConfigureAwait(false);
                if (psResp.IsSuccessStatusCode)
                {
                    string psJson = await psResp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(psJson);
                    if (doc.RootElement.TryGetProperty("models", out JsonElement modelsEl) &&
                        modelsEl.ValueKind == JsonValueKind.Array)
                    {
                        bool stillLoaded = false;
                        foreach (JsonElement item in modelsEl.EnumerateArray())
                        {
                            string? loadedName = item.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(loadedName) &&
                                (string.Equals(loadedName, model, StringComparison.OrdinalIgnoreCase) ||
                                 loadedName.StartsWith(model + ":", StringComparison.OrdinalIgnoreCase)))
                            {
                                stillLoaded = true;
                                break;
                            }
                        }

                        if (stillLoaded)
                        {
                            _gate.SetCancellationState(LocalAiCancellationState.UnloadStatusUnknown);
                            return new LocalModelUnloadResult(model, true, false, "Unload requested, but /api/ps still reports model resident.", "STILL_RESIDENT");
                        }

                        _gate.SetCancellationState(LocalAiCancellationState.UnloadedVerified);
                        return new LocalModelUnloadResult(model, true, true, "Unloaded and verified absent from /api/ps.", "VERIFIED_UNLOADED");
                    }
                }
            }
            catch
            {
                // /api/ps probe failed; residency status is strictly UNKNOWN (never claim VerifiedUnloaded = true).
            }

            _gate.SetCancellationState(LocalAiCancellationState.UnloadStatusUnknown);
            return new LocalModelUnloadResult(model, true, false, "Unload request accepted (keep_alive=0), but /api/ps verification failed; residency status UNKNOWN.", "UNKNOWN");
        }
        catch (Exception ex)
        {
            _gate.SetCancellationState(LocalAiCancellationState.UnloadStatusUnknown);
            return new LocalModelUnloadResult(model, false, false, $"Unload failed: {ex.Message}", "REQUEST_FAILED");
        }
    }

    private static Uri ResolveOllamaChatUri(Uri endpoint)
    {
        if (endpoint.AbsolutePath.Equals("/api/chat", StringComparison.OrdinalIgnoreCase))
            return endpoint;

        var builder = new UriBuilder(endpoint) { Path = "/api/chat", Query = string.Empty };
        return builder.Uri;
    }

    private async Task<LocalLlmCallResult> ExecuteOllamaNativeAsync(
        Uri endpoint,
        string model,
        string systemPrompt,
        string userPrompt,
        int numCtx,
        int maxTokens,
        bool enableThinking,
        bool stream,
        string keepAlive,
        object? jsonSchemaFormat,
        TimeSpan firstTokenTimeout,
        TimeSpan stallTimeout,
        Action<string>? onTokenDelta,
        Stopwatch sw,
        CancellationToken callerCt,
        CancellationToken overallCt)
    {
        Uri targetUri = ResolveOllamaChatUri(endpoint);
        bool isQwen3 = IsQwen3Model(model);

        // Qwen3 sampling guidance: non-thinking mode uses temperature=0.7, top_p=0.8, top_k=20
        // (greedy 0.0 causes repetition loops in Qwen3). Thinking mode uses 0.6 / 0.95 / 20.
        double temperature = isQwen3 ? (enableThinking ? 0.6 : 0.7) : 0.2;
        double topP = isQwen3 ? (enableThinking ? 0.95 : 0.8) : 0.9;

        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = stream,
            ["think"] = enableThinking,
            ["keep_alive"] = keepAlive,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            },
            ["options"] = new
            {
                num_ctx = numCtx,
                num_predict = maxTokens,
                temperature,
                top_p = topP,
                top_k = 20
            }
        };

        if (jsonSchemaFormat is not null)
            payload["format"] = jsonSchemaFormat;

        using var req = new HttpRequestMessage(HttpMethod.Post, targetUri)
        {
            Content = JsonContent.Create(payload)
        };

        // Single unified first-token deadline shared across headers + first stream chunk (never budgeted twice).
        using CancellationTokenSource firstTokenCts = CancellationTokenSource.CreateLinkedTokenSource(overallCt);
        firstTokenCts.CancelAfter(firstTokenTimeout);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(
                req,
                stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                firstTokenCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested && !overallCt.IsCancellationRequested)
        {
            return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.FirstTokenTimeout,
                $"Timed out waiting for model load / response headers ({firstTokenTimeout.TotalSeconds:F0}s).",
                null, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OllamaNative);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.HttpError,
                    $"HTTP {(int)resp.StatusCode} from local Ollama endpoint.",
                    null, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OllamaNative);
            }

            if (!stream)
            {
                string raw = await resp.Content.ReadAsStringAsync(overallCt).ConfigureAwait(false);
                double ttft = sw.Elapsed.TotalMilliseconds;
                using JsonDocument doc = JsonDocument.Parse(raw);
                string? content = doc.RootElement.TryGetProperty("message", out JsonElement msg) &&
                                  msg.TryGetProperty("content", out JsonElement c)
                    ? c.GetString()
                    : null;
                ExtractOllamaUsage(doc.RootElement, out int? promptTok, out int? compTok, out double? tokPerSec);
                if (string.IsNullOrWhiteSpace(content))
                {
                    return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.InvalidResponse,
                        "Empty content from Ollama non-streaming response.", ttft, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OllamaNative, 0, promptTok, compTok, tokPerSec);
                }
                onTokenDelta?.Invoke(content);
                return new LocalLlmCallResult(true, content, LocalLlmFailureCategory.None, null, ttft, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OllamaNative, 1, promptTok, compTok, tokPerSec);
            }

            await using Stream bodyStream = await resp.Content.ReadAsStreamAsync(overallCt).ConfigureAwait(false);
            using var reader = new StreamReader(bodyStream, Encoding.UTF8);
            var sb = new StringBuilder();
            double? ttftMs = null;
            int chunks = 0;
            int? streamPromptTokens = null;
            int? streamCompletionTokens = null;
            double? streamTokensPerSec = null;

            while (true)
            {
                CancellationToken readToken;
                CancellationTokenSource? stallCts = null;
                if (ttftMs is null)
                {
                    readToken = firstTokenCts.Token;
                }
                else
                {
                    stallCts = CancellationTokenSource.CreateLinkedTokenSource(overallCt);
                    stallCts.CancelAfter(stallTimeout);
                    readToken = stallCts.Token;
                }

                string? line;
                try
                {
                    line = await reader.ReadLineAsync(readToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!callerCt.IsCancellationRequested && !overallCt.IsCancellationRequested)
                {
                    LocalLlmFailureCategory cat = ttftMs is null
                        ? LocalLlmFailureCategory.FirstTokenTimeout
                        : LocalLlmFailureCategory.StreamStallTimeout;
                    return new LocalLlmCallResult(false, null, cat,
                        ttftMs is null ? "First-token timeout while streaming from Ollama." : "Stream stall timeout between tokens.",
                        ttftMs, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OllamaNative, chunks);
                }
                finally
                {
                    stallCts?.Dispose();
                }

                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                using JsonDocument doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("message", out JsonElement msgEl) &&
                    msgEl.TryGetProperty("content", out JsonElement contentEl))
                {
                    string? delta = contentEl.GetString();
                    if (!string.IsNullOrEmpty(delta))
                    {
                        ttftMs ??= sw.Elapsed.TotalMilliseconds;
                        chunks++;
                        sb.Append(delta);
                        onTokenDelta?.Invoke(delta);
                    }
                }

                if (doc.RootElement.TryGetProperty("done", out JsonElement doneEl) &&
                    doneEl.ValueKind == JsonValueKind.True)
                {
                    ExtractOllamaUsage(doc.RootElement, out streamPromptTokens, out streamCompletionTokens, out streamTokensPerSec);
                    break;
                }
            }

            string finalContent = sb.ToString();
            if (string.IsNullOrWhiteSpace(finalContent))
            {
                return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.InvalidResponse,
                    "Ollama stream completed with empty content.", ttftMs, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OllamaNative, chunks,
                    streamPromptTokens, streamCompletionTokens, streamTokensPerSec);
            }

            return new LocalLlmCallResult(true, finalContent, LocalLlmFailureCategory.None, null,
                ttftMs, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OllamaNative, chunks,
                streamPromptTokens, streamCompletionTokens, streamTokensPerSec);
        }
    }

    private static void ExtractOllamaUsage(JsonElement root, out int? promptTokens, out int? completionTokens, out double? tokensPerSecond)
    {
        promptTokens = root.TryGetProperty("prompt_eval_count", out JsonElement p) && p.TryGetInt32(out int pv) ? pv : null;
        completionTokens = root.TryGetProperty("eval_count", out JsonElement c) && c.TryGetInt32(out int cv) ? cv : null;
        tokensPerSecond = null;
        if (completionTokens.HasValue &&
            root.TryGetProperty("eval_duration", out JsonElement d) &&
            d.TryGetInt64(out long ns) &&
            ns > 0)
        {
            tokensPerSecond = Math.Round(completionTokens.Value / (ns / 1_000_000_000.0), 2);
        }
    }

    public LocalAiCancellationState CurrentCancellationState => _gate.CurrentCancellationState;
    public bool IsDrainingPostCancel => _gate.IsDrainingPostCancel;

    public async Task<(bool ProbeSucceeded, IReadOnlyList<OllamaLoadedModelInfo> Models, string Status)> TryGetLoadedOllamaModelsAsync(CancellationToken cancellationToken = default)
    {
        Uri endpoint;
        LocalLlmApiProfile profile;
        HttpClient http;
        lock (_configSync)
        {
            if (_disposed)
                return (false, Array.Empty<OllamaLoadedModelInfo>(), "UNKNOWN:ClientDisposed");
            endpoint = _endpoint;
            profile = ResolveEffectiveProfile(_endpoint, _apiProfile);
            http = _http;
        }

        if (profile != LocalLlmApiProfile.OllamaNative || !endpoint.IsLoopback)
            return (false, Array.Empty<OllamaLoadedModelInfo>(), "SKIPPED:NonOllamaOrNonLoopback");

        try
        {
            Uri psUri = new UriBuilder(endpoint) { Path = "/api/ps", Query = string.Empty }.Uri;
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using HttpResponseMessage resp = await http.GetAsync(psUri, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, Array.Empty<OllamaLoadedModelInfo>(), $"UNKNOWN:Http{(int)resp.StatusCode}");
            string raw = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("models", out JsonElement models) || models.ValueKind != JsonValueKind.Array)
                return (false, Array.Empty<OllamaLoadedModelInfo>(), "UNKNOWN:MalformedPsPayload");

            var list = new List<OllamaLoadedModelInfo>();
            foreach (JsonElement item in models.EnumerateArray())
            {
                string name = item.TryGetProperty("name", out JsonElement n) ? (n.GetString() ?? string.Empty) : string.Empty;
                long size = item.TryGetProperty("size", out JsonElement s) && s.TryGetInt64(out long sv) ? sv : 0;
                long vram = item.TryGetProperty("size_vram", out JsonElement v) && v.TryGetInt64(out long vv) ? vv : 0;
                if (!string.IsNullOrWhiteSpace(name))
                    list.Add(new OllamaLoadedModelInfo(name, size, vram));
            }
            return (true, list, list.Count == 0 ? "OBSERVED_EMPTY" : $"OBSERVED_{list.Count}_RESIDENT");
        }
        catch (Exception ex)
        {
            return (false, Array.Empty<OllamaLoadedModelInfo>(), $"UNKNOWN:{ex.GetType().Name}");
        }
    }

    public async Task<IReadOnlyList<OllamaLoadedModelInfo>> GetLoadedOllamaModelsAsync(CancellationToken cancellationToken = default)
    {
        var (_, models, _) = await TryGetLoadedOllamaModelsAsync(cancellationToken).ConfigureAwait(false);
        return models;
    }

    private async Task<LocalLlmCallResult> ExecuteOpenAiCompatibleAsync(
        Uri endpoint,
        string model,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        bool stream,
        object? jsonSchemaFormat,
        TimeSpan firstTokenTimeout,
        TimeSpan stallTimeout,
        Action<string>? onTokenDelta,
        Stopwatch sw,
        CancellationToken callerCt,
        CancellationToken overallCt)
    {
        bool isQwen3 = IsQwen3Model(model);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["temperature"] = isQwen3 ? 0.7 : 0.2,
            ["top_p"] = isQwen3 ? 0.8 : 0.9,
            ["max_tokens"] = maxTokens,
            ["stream"] = stream,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            }
        };

        if (jsonSchemaFormat is not null)
        {
            payload["response_format"] = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "workctl_assistant_response",
                    strict = true,
                    schema = jsonSchemaFormat
                }
            };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payload)
        };

        // Single unified first-token deadline shared across headers + first stream chunk.
        using CancellationTokenSource firstTokenCts = CancellationTokenSource.CreateLinkedTokenSource(overallCt);
        firstTokenCts.CancelAfter(firstTokenTimeout);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(
                req,
                stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                firstTokenCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested && !overallCt.IsCancellationRequested)
        {
            return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.FirstTokenTimeout,
                "Timed out waiting for OpenAI-compatible local server.", null, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OpenAiCompatible);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.HttpError,
                    $"HTTP {(int)resp.StatusCode} from OpenAI-compatible endpoint.", null, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OpenAiCompatible);
            }

            if (!stream || (resp.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                string raw = await resp.Content.ReadAsStringAsync(overallCt).ConfigureAwait(false);
                double ttft = sw.Elapsed.TotalMilliseconds;
                using JsonDocument doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("choices", out JsonElement choices) &&
                    choices.ValueKind == JsonValueKind.Array &&
                    choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("message", out JsonElement msg) &&
                    msg.TryGetProperty("content", out JsonElement contentEl))
                {
                    string? text = contentEl.GetString();
                    ExtractOpenAiUsage(doc.RootElement, out int? oaiPrompt, out int? oaiComp, out double? oaiTps);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        onTokenDelta?.Invoke(text);
                        return new LocalLlmCallResult(true, text, LocalLlmFailureCategory.None, null, ttft, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OpenAiCompatible, 1, oaiPrompt, oaiComp, oaiTps);
                    }
                }
                return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.InvalidResponse,
                    "Invalid or empty choices payload from OpenAI-compatible server.", ttft, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OpenAiCompatible);
            }

            await using Stream bodyStream = await resp.Content.ReadAsStreamAsync(overallCt).ConfigureAwait(false);
            using var reader = new StreamReader(bodyStream, Encoding.UTF8);
            var sb = new StringBuilder();
            double? ttftMs = null;
            int chunks = 0;
            int? oaiPromptTokens = null;
            int? oaiCompTokens = null;
            double? oaiTokPerSec = null;

            while (true)
            {
                CancellationToken readToken;
                CancellationTokenSource? stallCts = null;
                if (ttftMs is null)
                {
                    readToken = firstTokenCts.Token;
                }
                else
                {
                    stallCts = CancellationTokenSource.CreateLinkedTokenSource(overallCt);
                    stallCts.CancelAfter(stallTimeout);
                    readToken = stallCts.Token;
                }

                string? line;
                try
                {
                    line = await reader.ReadLineAsync(readToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!callerCt.IsCancellationRequested && !overallCt.IsCancellationRequested)
                {
                    LocalLlmFailureCategory cat = ttftMs is null
                        ? LocalLlmFailureCategory.FirstTokenTimeout
                        : LocalLlmFailureCategory.StreamStallTimeout;
                    return new LocalLlmCallResult(false, null, cat,
                        "Streaming timeout from OpenAI-compatible endpoint.", ttftMs, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OpenAiCompatible, chunks);
                }
                finally
                {
                    stallCts?.Dispose();
                }

                if (line is null)
                    break;
                if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    continue;

                string data = line[5..].Trim();
                if (string.IsNullOrEmpty(data) || data == "[DONE]")
                    break;

                using JsonDocument doc = JsonDocument.Parse(data);
                ExtractOpenAiUsage(doc.RootElement, out int? pTok, out int? cTok, out double? tps);
                if (pTok.HasValue) oaiPromptTokens = pTok;
                if (cTok.HasValue) oaiCompTokens = cTok;
                if (tps.HasValue) oaiTokPerSec = tps;

                if (doc.RootElement.TryGetProperty("choices", out JsonElement choices) &&
                    choices.ValueKind == JsonValueKind.Array &&
                    choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("delta", out JsonElement deltaEl) &&
                    deltaEl.TryGetProperty("content", out JsonElement contentEl))
                {
                    string? delta = contentEl.GetString();
                    if (!string.IsNullOrEmpty(delta))
                    {
                        ttftMs ??= sw.Elapsed.TotalMilliseconds;
                        chunks++;
                        sb.Append(delta);
                        onTokenDelta?.Invoke(delta);
                    }
                }
            }

            string finalContent = sb.ToString();
            if (string.IsNullOrWhiteSpace(finalContent))
            {
                return new LocalLlmCallResult(false, null, LocalLlmFailureCategory.InvalidResponse,
                    "OpenAI-compatible SSE stream returned empty content.", ttftMs, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OpenAiCompatible, chunks,
                    oaiPromptTokens, oaiCompTokens, oaiTokPerSec);
            }

            return new LocalLlmCallResult(true, finalContent, LocalLlmFailureCategory.None, null,
                ttftMs, sw.Elapsed.TotalMilliseconds, model, LocalLlmApiProfile.OpenAiCompatible, chunks,
                oaiPromptTokens, oaiCompTokens, oaiTokPerSec);
        }
    }

    private static void ExtractOpenAiUsage(JsonElement root, out int? promptTokens, out int? completionTokens, out double? tokensPerSecond)
    {
        promptTokens = null;
        completionTokens = null;
        tokensPerSecond = null;
        if (root.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("prompt_tokens", out JsonElement pt) && pt.TryGetInt32(out int ptv))
                promptTokens = ptv;
            if (usage.TryGetProperty("completion_tokens", out JsonElement ct) && ct.TryGetInt32(out int ctv))
                completionTokens = ctv;
        }
        if (root.TryGetProperty("timings", out JsonElement timings) && timings.ValueKind == JsonValueKind.Object)
        {
            if (timings.TryGetProperty("predicted_per_second", out JsonElement pps) && pps.TryGetDouble(out double ppsVal) && ppsVal > 0)
                tokensPerSecond = Math.Round(ppsVal, 2);
            if (!promptTokens.HasValue && timings.TryGetProperty("prompt_n", out JsonElement pn) && pn.TryGetInt32(out int pnv))
                promptTokens = pnv;
            if (!completionTokens.HasValue && timings.TryGetProperty("predicted_n", out JsonElement cn) && cn.TryGetInt32(out int cnv))
                completionTokens = cnv;
        }
    }
}


/// <summary>
/// R8.1E E4 separated cancellation responsiveness telemetry.
/// Distinguishes immediate UI ack and context invalidation from HTTP cancellation,
/// backend drain, model residency, verified unload, and bounded recovery deadline fallback.
/// </summary>
public sealed record CancellationResponsivenessTelemetry(
    double UiCancellationAckMs,
    double ContextInvalidationMs,
    double HttpCancellationMs,
    double BackendDrainMs,
    bool BackendGenerationStopped,
    string ModelResidencyStatus,
    bool VerifiedUnloaded,
    string ResourceRecoveryStatus,
    bool BoundedDrainDeadlineExceeded,
    bool FellBackToDeterministic)
{
    public const int DefaultBoundedDrainDeadlineMs = 10_000;
}
