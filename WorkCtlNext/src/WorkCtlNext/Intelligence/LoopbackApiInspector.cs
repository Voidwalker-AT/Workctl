using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace WorkCtlNext.Intelligence;

/// <summary>
/// Strictly bounded HTTP methods allowed by Phase F1 Loopback API Inspector.
/// Note: GET and HEAD are not guaranteed side-effect-free on arbitrary user servers;
/// explicit operator invocation is always required.
/// </summary>
public enum LoopbackApiMethod
{
    Get = 0,
    Head = 1
}

public enum LoopbackApiOutcome
{
    Complete = 0,
    Truncated = 1,
    TimedOut = 2,
    Cancelled = 3,
    Unauthorized = 4,
    InvalidRequest = 5,
    UnsupportedScheme = 6,
    TransportFailure = 7,
    ProtocolFailure = 8,
    ContextInvalidated = 9
}

public enum LoopbackApiBodyKind
{
    Empty = 0,
    PlainText = 1,
    Json = 2,
    BinaryUnsupported = 3,
    UnsupportedCompressed = 4
}

/// <summary>
/// Explicit bounded resource limits for the Loopback API Inspector (Phase F1 Section 27).
/// </summary>
public sealed record LoopbackApiInspectorLimits(
    int MaxRequestTargetLength = 2048,
    int MaxResponseHeadersKb = 16,
    int MaxResponseBodyBytes = 1024 * 1024,
    int MaxRenderedTextChars = 128 * 1024,
    int MaxJsonDepth = 32,
    TimeSpan? ConnectTimeout = null,
    TimeSpan? OverallTimeout = null,
    int MaxGlobalConcurrentRequests = 4)
{
    public static LoopbackApiInspectorLimits Default { get; } = new();

    public TimeSpan EffectiveConnectTimeout => ConnectTimeout ?? TimeSpan.FromSeconds(3);
    public TimeSpan EffectiveOverallTimeout => OverallTimeout ?? TimeSpan.FromSeconds(5);
}

public sealed record LoopbackApiRequestIdentity(
    string RequestId,
    string? WindowOrWorkspaceId,
    string? PreviewPaneId,
    string? AuthorizedServiceKey,
    ActionableEndpointIdentity? EndpointIdentity,
    long ContextGeneration);

public sealed record LoopbackApiRequest(
    ObservedDevelopmentService? Service,
    ObservedServiceEndpoint? Endpoint,
    ActionableEndpointIdentity? ExpectedIdentity,
    LoopbackApiMethod Method,
    string? RelativeTarget,
    bool ExplicitUserGesture,
    string? RawMethodOverride = null,
    string? HostHeaderOverrideAttempt = null,
    string? SchemeOverrideAttempt = null,
    string? WindowOrWorkspaceId = null,
    string? PreviewPaneId = null);

public sealed record LoopbackApiHeader(string Name, string Value);

public sealed record LoopbackApiTimingBreakdown(
    double AuthMs,
    double RequestBuildMs,
    double HeadersMs,
    double BodyStreamMs,
    double NormalizeMs,
    double TotalMs);

public sealed record LoopbackApiDiagnosticEvent(
    long RequestSeq,
    long ContextGeneration,
    string Method,
    string SanitizedPathOnly,
    string? DestinationAuthority,
    LoopbackApiOutcome Outcome,
    int? StatusCode,
    long BodyBytesRead,
    double TotalMs,
    string? ErrorCode);

public sealed record LoopbackApiResponse(
    long RequestSeq,
    long ContextGeneration,
    LoopbackApiOutcome Outcome,
    string? ErrorCode,
    string UserMessage,
    int? StatusCode,
    string? ReasonPhrase,
    string? VerifiedDestination,
    string? NormalizedTarget,
    IReadOnlyList<LoopbackApiHeader> Headers,
    LoopbackApiBodyKind BodyKind,
    string? RenderedBodyText,
    long RawBodyBytesRead,
    bool IsTruncated,
    string? ContentType,
    string? ContentEncoding,
    string? JsonFallbackNote,
    LoopbackApiTimingBreakdown Timing,
    LoopbackApiDiagnosticEvent Diagnostic,
    LoopbackApiRequestIdentity? RequestIdentity = null);

/// <summary>
/// Strict relative-target URI validator for Loopback API Inspector (Phase F1 Sections 22-23).
/// Prevents host/scheme/port/authority/userinfo/CRLF/fragment confusion.
/// </summary>
public static class LoopbackApiTargetValidator
{
    public static bool TryParseMethod(string? rawMethod, out LoopbackApiMethod method)
    {
        method = LoopbackApiMethod.Get;
        if (string.IsNullOrWhiteSpace(rawMethod))
            return false;
        string trimmed = rawMethod.Trim();
        if (string.Equals(trimmed, "GET", StringComparison.OrdinalIgnoreCase))
        {
            method = LoopbackApiMethod.Get;
            return true;
        }
        if (string.Equals(trimmed, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            method = LoopbackApiMethod.Head;
            return true;
        }
        return false;
    }

    public static bool TryValidateRelativeTarget(
        string? rawTarget,
        int maxLength,
        out string normalizedTarget,
        out string sanitizedPathOnly,
        out string? errorCode,
        out string? errorMessage)
    {
        normalizedTarget = "/";
        sanitizedPathOnly = "/";
        errorCode = null;
        errorMessage = null;

        string target = string.IsNullOrWhiteSpace(rawTarget) ? "/" : rawTarget.Trim();
        if (target.Length > maxLength)
        {
            errorCode = "target_too_long";
            errorMessage = $"Request path exceeds maximum allowed length of {maxLength} characters.";
            return false;
        }

        // Reject control characters (including CR, LF, NUL, tabs)
        foreach (char c in target)
        {
            if (c < 0x20 || c == 0x7F)
            {
                errorCode = "control_character_in_target";
                errorMessage = "Request path contains forbidden control characters.";
                return false;
            }
        }

        // Reject scheme, absolute URLs, scheme-relative, backslashes, userinfo, fragments
        if (target.Contains("://", StringComparison.Ordinal))
        {
            errorCode = "absolute_url_rejected";
            errorMessage = "Enter a relative API path starting with '/' (absolute URLs are not allowed).";
            return false;
        }
        if (!target.StartsWith('/'))
        {
            errorCode = "relative_path_must_start_with_slash";
            errorMessage = "Request path must be a relative path starting with '/'.";
            return false;
        }
        if (target.StartsWith("//", StringComparison.Ordinal) || target.StartsWith("/\\", StringComparison.Ordinal))
        {
            errorCode = "scheme_relative_rejected";
            errorMessage = "Scheme-relative or authority-changing paths are not allowed.";
            return false;
        }
        if (target.Contains('\\'))
        {
            errorCode = "backslash_rejected";
            errorMessage = "Backslashes are not allowed in API request paths.";
            return false;
        }
        if (target.Contains('#'))
        {
            errorCode = "fragment_rejected";
            errorMessage = "URI fragments ('#') are not allowed in API request paths.";
            return false;
        }

        // Split path and query to inspect path-level authority confusion
        int qIdx = target.IndexOf('?');
        string pathPart = qIdx >= 0 ? target[..qIdx] : target;
        string queryPart = qIdx >= 0 ? target[qIdx..] : string.Empty;

        if (pathPart.Contains('@'))
        {
            errorCode = "userinfo_syntax_rejected";
            errorMessage = "Userinfo syntax ('@') is not allowed in API request paths.";
            return false;
        }

        // Validate percent-encoding syntax and reject encoded control/authority/backslash delimiters
        for (int i = 0; i < target.Length; i++)
        {
            if (target[i] != '%')
                continue;
            if (i + 2 >= target.Length || !IsHex(target[i + 1]) || !IsHex(target[i + 2]))
            {
                errorCode = "malformed_percent_encoding";
                errorMessage = "Request path contains malformed percent-encoding.";
                return false;
            }
            string hex = target.Substring(i + 1, 2).ToUpperInvariant();
            byte decodedByte = Convert.ToByte(hex, 16);
            if (decodedByte < 0x20 || decodedByte == 0x7F || decodedByte == 0x5C)
            {
                errorCode = "encoded_forbidden_delimiter";
                errorMessage = "Request path contains forbidden encoded control characters or delimiters.";
                return false;
            }
            if (i < pathPart.Length && hex == "40")
            {
                errorCode = "encoded_userinfo_rejected";
                errorMessage = "Encoded userinfo ('%40') is not allowed in API request paths.";
                return false;
            }
        }

        if (target.Contains("%250d", StringComparison.OrdinalIgnoreCase) ||
            target.Contains("%250a", StringComparison.OrdinalIgnoreCase) ||
            target.Contains("%2500", StringComparison.OrdinalIgnoreCase) ||
            target.Contains("%255c", StringComparison.OrdinalIgnoreCase))
        {
            errorCode = "double_encoded_forbidden_delimiter";
            errorMessage = "Double-encoded control characters or backslashes are not allowed in API request paths.";
            return false;
        }

        if (pathPart.Contains("%2f%2f", StringComparison.OrdinalIgnoreCase) ||
            pathPart.Contains("%252f%252f", StringComparison.OrdinalIgnoreCase) ||
            pathPart.Contains("%2540", StringComparison.OrdinalIgnoreCase))
        {
            errorCode = "encoded_authority_delimiter";
            errorMessage = "Encoded authority or userinfo delimiters are not allowed in API request paths.";
            return false;
        }

        // Verify URI parsing with dummy loopback base to ensure host/port cannot mutate
        if (!Uri.TryCreate($"http://127.0.0.1:80{target}", UriKind.Absolute, out Uri? probe) ||
            probe.Scheme != Uri.UriSchemeHttp ||
            probe.Host != "127.0.0.1" ||
            probe.Port != 80 ||
            !string.IsNullOrEmpty(probe.UserInfo) ||
            !string.IsNullOrEmpty(probe.Fragment))
        {
            errorCode = "uri_parse_failed";
            errorMessage = "Request path could not be safely parsed as a relative HTTP target.";
            return false;
        }

        normalizedTarget = target;
        sanitizedPathOnly = SanitizePathForDiagnostics(pathPart);
        return true;
    }

    private static readonly HashSet<string> SensitivePathKeySegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "tokens", "auth", "secret", "secrets", "key", "keys",
        "apikey", "api-key", "session", "sessions", "password", "passwd",
        "credential", "credentials", "bearer", "jwt", "oauth", "callback",
        "reset", "invite", "magic-link"
    };

    public static string SanitizePathForDiagnostics(string? pathOnly)
    {
        if (string.IsNullOrWhiteSpace(pathOnly))
            return "/";
        int qIdx = pathOnly.IndexOf('?');
        string raw = qIdx >= 0 ? pathOnly[..qIdx] : pathOnly;
        if (!raw.StartsWith('/'))
            raw = "/" + raw;

        string[] segments = raw.Split('/');
        bool redactNext = false;
        for (int i = 1; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (string.IsNullOrEmpty(seg))
            {
                redactNext = false;
                continue;
            }

            if (redactNext || LooksLikeSecretSegment(seg))
            {
                segments[i] = "[REDACTED]";
                redactNext = false;
                continue;
            }

            redactNext = SensitivePathKeySegments.Contains(seg);
        }

        return string.Join('/', segments);
    }

    private static bool LooksLikeSecretSegment(string segment)
    {
        if (segment.StartsWith("eyJ", StringComparison.Ordinal) && segment.Count(c => c == '.') >= 2)
            return true;
        if (segment.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
            segment.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase) ||
            segment.StartsWith("gho_", StringComparison.OrdinalIgnoreCase) ||
            segment.StartsWith("glpat-", StringComparison.OrdinalIgnoreCase) ||
            segment.StartsWith("AKIA", StringComparison.Ordinal) ||
            segment.StartsWith("xoxb-", StringComparison.OrdinalIgnoreCase) ||
            segment.StartsWith("xoxp-", StringComparison.OrdinalIgnoreCase))
            return true;
        if (segment.Contains("token=", StringComparison.OrdinalIgnoreCase) ||
            segment.Contains("secret=", StringComparison.OrdinalIgnoreCase) ||
            segment.Contains("apikey=", StringComparison.OrdinalIgnoreCase) ||
            segment.Contains("password=", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public static bool TryBuildAuthorizedLoopbackUri(
        Uri authorizedBaseUri,
        string normalizedRelativeTarget,
        out Uri? finalUri,
        out string? errorCode,
        out string? errorMessage)
    {
        finalUri = null;
        errorCode = null;
        errorMessage = null;

        if (!string.Equals(authorizedBaseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            errorCode = "unsupported_https_scheme";
            errorMessage = "Only local HTTP endpoints are supported by the Loopback API Inspector in this phase.";
            return false;
        }

        string hostClean = authorizedBaseUri.Host.Trim('[', ']');
        if (!IPAddress.TryParse(hostClean, out IPAddress? ip))
        {
            errorCode = "non_literal_destination_rejected";
            errorMessage = "Destination must be a verified loopback IP literal (127.0.0.1 or ::1).";
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        bool isLoopbackLiteral = ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback);
        if (!isLoopbackLiteral)
        {
            errorCode = "non_loopback_destination_rejected";
            errorMessage = "Only verified loopback destinations (127.0.0.1 or ::1) are permitted.";
            return false;
        }

        int port = authorizedBaseUri.Port;
        if (port is < 1 or > 65535)
        {
            errorCode = "invalid_port";
            errorMessage = "Authorized endpoint port is invalid.";
            return false;
        }

        string formattedHost = ip.AddressFamily == AddressFamily.InterNetworkV6 ? "[::1]" : "127.0.0.1";
        string rawFinal = $"http://{formattedHost}:{port}{normalizedRelativeTarget}";
        if (!Uri.TryCreate(rawFinal, UriKind.Absolute, out Uri? candidate) ||
            candidate.Scheme != Uri.UriSchemeHttp ||
            candidate.Port != port ||
            !string.IsNullOrEmpty(candidate.UserInfo) ||
            !string.IsNullOrEmpty(candidate.Fragment))
        {
            errorCode = "final_uri_validation_failed";
            errorMessage = "Final request URI failed strict loopback authority validation.";
            return false;
        }

        string finalHostClean = candidate.Host.Trim('[', ']');
        if (!IPAddress.TryParse(finalHostClean, out IPAddress? finalIp) ||
            !(finalIp.Equals(IPAddress.Loopback) || finalIp.Equals(IPAddress.IPv6Loopback)))
        {
            errorCode = "final_uri_host_mismatch";
            errorMessage = "Final request URI host did not match verified loopback literal.";
            return false;
        }

        finalUri = candidate;
        return true;
    }

    private static bool IsHex(char c)
        => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}

/// <summary>
/// Cohesive, bounded, fail-closed Loopback API Inspector session (Phase F1 / 4C).
/// Reuses <see cref="IEndpointActionAuthority"/> exclusively; never duplicates service observation
/// or authorization policy, never enables redirects/proxies/cookies/credentials/decompression,
/// never persists response bodies, and never publishes stale or cross-project results.
/// </summary>
public sealed class LoopbackApiInspectorSession : IDisposable
{
    public const string ResidualToctouDisclosure =
        "Bounded fresh ownership revalidation runs immediately before HTTP connection; " +
        "an OS-level TOCTOU window still exists between final socket observation and TCP connect.";

    private static readonly HashSet<string> SensitiveHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Proxy-Authorization",
        "Cookie",
        "Set-Cookie",
        "X-Api-Key",
        "X-Auth-Token",
        "X-Access-Token",
        "X-Session-Token",
        "X-CSRF-Token",
        "X-XSRF-Token",
        "X-Secret",
        "WWW-Authenticate",
        "Proxy-Authenticate"
    };

    private static readonly string[] SensitiveHeaderNameFragments =
    [
        "token", "secret", "apikey", "api-key", "password", "passwd",
        "credential", "auth", "cookie", "session"
    ];

    public static bool IsSensitiveHeaderName(string? headerName)
    {
        if (string.IsNullOrWhiteSpace(headerName))
            return false;
        if (SensitiveHeaderNames.Contains(headerName))
            return true;
        foreach (string fragment in SensitiveHeaderNameFragments)
        {
            if (headerName.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool ContainsSensitiveHeaderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        return value.Contains("Bearer ", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("Basic ", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("eyJ", StringComparison.Ordinal) ||
               value.Contains("sk-", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("ghp_", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("glpat-", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("AKIA", StringComparison.Ordinal) ||
               value.Contains("xoxb-", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly SemaphoreSlim GlobalConcurrencyGate = new(4, 4);

    private readonly IEndpointActionAuthority _authority;
    private readonly LoopbackApiInspectorLimits _limits;
    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _httpClient;
    private readonly object _stateLock = new();

    private CancellationTokenSource? _activeRequestCts;
    private long _requestSeq;
    private long _contextGeneration;
    private bool _disposed;

    public LoopbackApiInspectorSession(
        IEndpointActionAuthority? authority = null,
        LoopbackApiInspectorLimits? limits = null)
    {
        _authority = authority ?? DevelopmentServiceActionAuthority.Shared;
        _limits = limits ?? LoopbackApiInspectorLimits.Default;

        _handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            Proxy = null,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = _limits.EffectiveConnectTimeout,
            MaxResponseHeadersLength = _limits.MaxResponseHeadersKb,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            MaxConnectionsPerServer = 2
        };

        _httpClient = new HttpClient(_handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan // Enforced per-request via linked CTS
        };
    }

    public long ContextGeneration
    {
        get { lock (_stateLock) return _contextGeneration; }
    }

    public bool IsDisposed
    {
        get { lock (_stateLock) return _disposed; }
    }

    public LoopbackApiResponse? LastPublishedResponse { get; private set; }
    public LoopbackApiDiagnosticEvent? LastDiagnostic { get; private set; }

    public void InvalidateContext(long newContextGeneration, string? reason = null)
    {
        CancellationTokenSource? toCancel;
        lock (_stateLock)
        {
            _contextGeneration = Math.Max(_contextGeneration + 1, newContextGeneration);
            toCancel = _activeRequestCts;
            _activeRequestCts = null;
            LastPublishedResponse = null;
        }
        SafeCancelAndDispose(toCancel);
    }

    public void CancelActive()
    {
        CancellationTokenSource? toCancel;
        lock (_stateLock)
        {
            toCancel = _activeRequestCts;
            _activeRequestCts = null;
        }
        SafeCancelAndDispose(toCancel);
    }

    public async Task<LoopbackApiResponse> ExecuteAsync(
        LoopbackApiRequest request,
        Func<ActionableEndpointIdentity, CancellationToken, Task<EndpointRevalidationContext>>? revalidateAsync,
        CancellationToken callerToken = default)
    {
        Stopwatch totalSw = Stopwatch.StartNew();
        long seq;
        long gen;
        CancellationTokenSource requestCts;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return BuildTerminalResponse(
                    0, _contextGeneration, LoopbackApiOutcome.ContextInvalidated, "inspector_disposed",
                    "API inspector is closed.", request?.Method.ToString().ToUpperInvariant() ?? "GET",
                    "/", null, totalSw, 0, 0, 0, 0, 0,
                    BuildRequestIdentity(0, _contextGeneration, request, request?.ExpectedIdentity));
            }

            seq = ++_requestSeq;
            gen = _contextGeneration;
            CancellationTokenSource? prev = _activeRequestCts;
            requestCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            _activeRequestCts = requestCts;
            SafeCancelAndDispose(prev);
        }

        LoopbackApiRequestIdentity reqIdentity = BuildRequestIdentity(seq, gen, request, request?.ExpectedIdentity);
        string methodStr = request?.Method == LoopbackApiMethod.Head ? "HEAD" : "GET";
        if (request is null)
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.InvalidRequest, "null_request",
                "API inspection request was missing.", methodStr, "/", null, totalSw, 0, 0, 0, 0, 0, reqIdentity));
        }

        // 1. Explicit method / header / scheme policy checks
        if (!string.IsNullOrWhiteSpace(request.RawMethodOverride) &&
            !LoopbackApiTargetValidator.TryParseMethod(request.RawMethodOverride, out _))
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.InvalidRequest, "unsupported_http_method",
                $"HTTP method '{request.RawMethodOverride}' is not allowed. Only GET and HEAD are supported.",
                request.RawMethodOverride.Trim().ToUpperInvariant(), "/", null, totalSw, 0, 0, 0, 0, 0));
        }

        if (!string.IsNullOrWhiteSpace(request.HostHeaderOverrideAttempt))
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.InvalidRequest, "host_override_forbidden",
                "Custom Host header overrides are not permitted.",
                methodStr, "/", null, totalSw, 0, 0, 0, 0, 0));
        }

        if (!string.IsNullOrWhiteSpace(request.SchemeOverrideAttempt) &&
            !string.Equals(request.SchemeOverrideAttempt.Trim(), "http", StringComparison.OrdinalIgnoreCase))
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.UnsupportedScheme, "unsupported_https_scheme",
                "HTTPS endpoints are not supported by the Loopback API Inspector in Phase F1.",
                methodStr, "/", null, totalSw, 0, 0, 0, 0, 0));
        }

        if (!request.ExplicitUserGesture)
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.Unauthorized, "no_explicit_user_gesture",
                "API inspection requires an explicit operator action.",
                methodStr, "/", null, totalSw, 0, 0, 0, 0, 0));
        }

        // 2. Validate relative target BEFORE revalidation or network activity
        Stopwatch buildSw = Stopwatch.StartNew();
        if (!LoopbackApiTargetValidator.TryValidateRelativeTarget(
                request.RelativeTarget,
                _limits.MaxRequestTargetLength,
                out string normalizedTarget,
                out string sanitizedPath,
                out string? targetErrCode,
                out string? targetErrMsg))
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.InvalidRequest, targetErrCode ?? "invalid_target",
                targetErrMsg ?? "Invalid API request path.",
                methodStr, "/", null, totalSw, 0, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0));
        }

        // Reject HTTPS protocol hints on the observed endpoint without inferring HTTPS from port
        if (request.Endpoint is not null &&
            !string.IsNullOrWhiteSpace(request.Endpoint.ProtocolNote) &&
            request.Endpoint.ProtocolNote.Contains("https", StringComparison.OrdinalIgnoreCase))
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.UnsupportedScheme, "unsupported_https_scheme",
                "HTTPS endpoints are not supported by the Loopback API Inspector in Phase F1 (no TLS validation bypass).",
                methodStr, sanitizedPath, null, totalSw, 0, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0));
        }
        buildSw.Stop();

        if (revalidateAsync is null)
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.Unauthorized, "missing_ownership_revalidator",
                "Cannot inspect endpoint: fresh ownership revalidator is required.",
                methodStr, sanitizedPath, null, totalSw, 0, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0));
        }

        if (request.Service is null || request.Endpoint is null)
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.Unauthorized, "no_observed_endpoint",
                "Select a running, verified development service endpoint first.",
                methodStr, sanitizedPath, null, totalSw, 0, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0));
        }

        ActionableEndpointIdentity expectedIdentity = request.ExpectedIdentity
            ?? ActionableEndpointIdentity.FromObserved(request.Service, request.Endpoint, gen);
        reqIdentity = reqIdentity with
        {
            WindowOrWorkspaceId = reqIdentity.WindowOrWorkspaceId ?? expectedIdentity.WorkspaceId,
            AuthorizedServiceKey = reqIdentity.AuthorizedServiceKey ?? expectedIdentity.ServiceKey,
            EndpointIdentity = expectedIdentity
        };

        // 3. Fresh endpoint ownership revalidation via shared IEndpointActionAuthority
        Stopwatch authSw = Stopwatch.StartNew();
        EndpointRevalidationContext reval;
        try
        {
            reval = await revalidateAsync(expectedIdentity, requestCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.Cancelled, "revalidation_cancelled",
                "Request cancelled during endpoint ownership verification.",
                methodStr, sanitizedPath, null, totalSw, authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0));
        }
        catch
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.Unauthorized, "ownership_revalidation_failed",
                "Live endpoint ownership verification failed.",
                methodStr, sanitizedPath, null, totalSw, authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0));
        }

        // Guard even if revalidator ignored cancellation token or context advanced
        if (requestCts.IsCancellationRequested || !IsStillCurrent(seq, gen))
        {
            return BuildTerminalResponse(
                seq, gen,
                requestCts.IsCancellationRequested ? LoopbackApiOutcome.Cancelled : LoopbackApiOutcome.ContextInvalidated,
                requestCts.IsCancellationRequested ? "cancelled_after_revalidation" : "context_invalidated",
                "Request was cancelled or superseded before sending.",
                methodStr, sanitizedPath, null, totalSw, authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0);
        }

        BrowserLaunchDecision decision = _authority.AuthorizeExecution(new EndpointActionRequest(
            Service: request.Service,
            Endpoint: request.Endpoint,
            ExpectedIdentity: expectedIdentity,
            ExplicitUserGesture: true,
            RevalidateOwnership: _ => reval,
            RouteName: "loopback_api_inspector"));
        authSw.Stop();

        if (!decision.Allowed || decision.SanitizedUri is null)
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.Unauthorized, decision.ReasonCode,
                decision.UserMessage,
                methodStr, sanitizedPath, null, totalSw, authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0));
        }

        // 4. Construct final verified loopback literal URI
        buildSw.Start();
        if (!LoopbackApiTargetValidator.TryBuildAuthorizedLoopbackUri(
                decision.SanitizedUri,
                normalizedTarget,
                out Uri? finalUri,
                out string? uriErrCode,
                out string? uriErrMsg) || finalUri is null)
        {
            LoopbackApiOutcome outc = uriErrCode == "unsupported_https_scheme"
                ? LoopbackApiOutcome.UnsupportedScheme
                : LoopbackApiOutcome.Unauthorized;
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, outc, uriErrCode ?? "invalid_destination",
                uriErrMsg ?? "Destination failed strict loopback verification.",
                methodStr, sanitizedPath, null, totalSw, authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0));
        }
        string verifiedAuthority = $"{finalUri.Scheme}://{finalUri.Authority}";
        buildSw.Stop();

        // 5. Execute bounded HTTP request under global concurrency + overall timeout gate
        bool gateAcquired = false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(requestCts.Token);
        timeoutCts.CancelAfter(_limits.EffectiveOverallTimeout);

        Stopwatch headersSw = new();
        Stopwatch bodySw = new();
        Stopwatch normSw = new();

        try
        {
            await GlobalConcurrencyGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            gateAcquired = true;

            if (!IsStillCurrent(seq, gen))
            {
                return BuildTerminalResponse(
                    seq, gen, LoopbackApiOutcome.ContextInvalidated, "context_invalidated",
                    "Request superseded before network send.",
                    methodStr, sanitizedPath, verifiedAuthority, totalSw, authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds, 0, 0, 0);
            }

            using var httpReq = new HttpRequestMessage(
                request.Method == LoopbackApiMethod.Head ? HttpMethod.Head : HttpMethod.Get,
                finalUri);
            httpReq.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain;q=0.9, */*;q=0.1");

            headersSw.Start();
            using HttpResponseMessage httpResp = await _httpClient.SendAsync(
                httpReq,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token).ConfigureAwait(false);
            headersSw.Stop();

            // Collect response headers (preserving repeated headers)
            var headers = new List<LoopbackApiHeader>();
            foreach (KeyValuePair<string, IEnumerable<string>> h in httpResp.Headers)
            {
                foreach (string v in h.Value)
                    headers.Add(new LoopbackApiHeader(h.Key, v));
            }
            foreach (KeyValuePair<string, IEnumerable<string>> h in httpResp.Content.Headers)
            {
                foreach (string v in h.Value)
                    headers.Add(new LoopbackApiHeader(h.Key, v));
            }

            string? contentType = httpResp.Content.Headers.ContentType?.MediaType;
            string? contentEncoding = httpResp.Content.Headers.ContentEncoding.Count > 0
                ? string.Join(", ", httpResp.Content.Headers.ContentEncoding)
                : null;

            // Stream response body with strict byte cap (no unlimited buffering)
            bodySw.Start();
            byte[] rawBytes;
            bool truncated = false;
            if (request.Method == LoopbackApiMethod.Head ||
                httpResp.StatusCode == HttpStatusCode.NoContent ||
                httpResp.StatusCode == HttpStatusCode.NotModified)
            {
                rawBytes = Array.Empty<byte>();
            }
            else
            {
                (rawBytes, truncated) = await ReadBoundedBytesAsync(
                    httpResp.Content,
                    _limits.MaxResponseBodyBytes,
                    timeoutCts.Token).ConfigureAwait(false);
            }
            bodySw.Stop();

            // Normalize response as inert data
            normSw.Start();
            (LoopbackApiBodyKind bodyKind, string? renderedText, string? jsonNote) = NormalizeInertBody(
                rawBytes,
                contentType,
                contentEncoding,
                _limits.MaxRenderedTextChars,
                _limits.MaxJsonDepth);
            normSw.Stop();

            LoopbackApiOutcome outcome = truncated ? LoopbackApiOutcome.Truncated : LoopbackApiOutcome.Complete;
            string msg = truncated
                ? $"HTTP {(int)httpResp.StatusCode} {httpResp.ReasonPhrase} (response truncated at {_limits.MaxResponseBodyBytes:N0} bytes)."
                : $"HTTP {(int)httpResp.StatusCode} {httpResp.ReasonPhrase} ({rawBytes.Length:N0} bytes).";

            var timing = new LoopbackApiTimingBreakdown(
                Math.Round(authSw.Elapsed.TotalMilliseconds, 2),
                Math.Round(buildSw.Elapsed.TotalMilliseconds, 2),
                Math.Round(headersSw.Elapsed.TotalMilliseconds, 2),
                Math.Round(bodySw.Elapsed.TotalMilliseconds, 2),
                Math.Round(normSw.Elapsed.TotalMilliseconds, 2),
                Math.Round(totalSw.Elapsed.TotalMilliseconds, 2));

            var diag = new LoopbackApiDiagnosticEvent(
                seq, gen, methodStr, sanitizedPath, verifiedAuthority,
                outcome, (int)httpResp.StatusCode, rawBytes.Length, timing.TotalMs,
                truncated ? "response_body_truncated" : null);

            var resp = new LoopbackApiResponse(
                seq, gen, outcome,
                truncated ? "response_body_truncated" : null,
                msg,
                (int)httpResp.StatusCode,
                httpResp.ReasonPhrase,
                verifiedAuthority,
                normalizedTarget,
                headers,
                bodyKind,
                renderedText,
                rawBytes.Length,
                truncated,
                contentType,
                contentEncoding,
                jsonNote,
                timing,
                diag,
                reqIdentity);

            return PublishIfCurrent(seq, gen, resp);
        }
        catch (OperationCanceledException) when (requestCts.IsCancellationRequested || callerToken.IsCancellationRequested)
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.Cancelled, "request_cancelled",
                "API inspection request was cancelled.",
                methodStr, sanitizedPath, verifiedAuthority, totalSw,
                authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds,
                headersSw.Elapsed.TotalMilliseconds, bodySw.Elapsed.TotalMilliseconds, 0));
        }
        catch (OperationCanceledException)
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.TimedOut, "request_timed_out",
                $"API inspection request timed out after {_limits.EffectiveOverallTimeout.TotalSeconds:0.#}s.",
                methodStr, sanitizedPath, verifiedAuthority, totalSw,
                authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds,
                headersSw.Elapsed.TotalMilliseconds, bodySw.Elapsed.TotalMilliseconds, 0));
        }
        catch (HttpRequestException ex)
        {
            LoopbackApiOutcome outc = ex.HttpRequestError is HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded
                ? LoopbackApiOutcome.ProtocolFailure
                : LoopbackApiOutcome.TransportFailure;
            string code = ex.HttpRequestError == HttpRequestError.ConnectionError
                ? "connection_refused_or_unreachable"
                : ex.HttpRequestError.ToString().ToLowerInvariant();
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, outc, code,
                $"Local request failed ({code}): {SanitizeExceptionMessage(ex.Message)}",
                methodStr, sanitizedPath, verifiedAuthority, totalSw,
                authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds,
                headersSw.Elapsed.TotalMilliseconds, bodySw.Elapsed.TotalMilliseconds, 0));
        }
        catch (IOException ex)
        {
            return PublishIfCurrent(seq, gen, BuildTerminalResponse(
                seq, gen, LoopbackApiOutcome.ProtocolFailure, "stream_interrupted",
                $"Connection closed mid-response: {SanitizeExceptionMessage(ex.Message)}",
                methodStr, sanitizedPath, verifiedAuthority, totalSw,
                authSw.Elapsed.TotalMilliseconds, buildSw.Elapsed.TotalMilliseconds,
                headersSw.Elapsed.TotalMilliseconds, bodySw.Elapsed.TotalMilliseconds, 0));
        }
        finally
        {
            if (gateAcquired)
                GlobalConcurrencyGate.Release();

            lock (_stateLock)
            {
                if (ReferenceEquals(_activeRequestCts, requestCts))
                    _activeRequestCts = null;
            }
            try { requestCts.Dispose(); } catch { }
        }
    }

    public static string FormatSanitizedHeadersForDiagnostics(IReadOnlyList<LoopbackApiHeader> headers)
    {
        var sb = new StringBuilder();
        foreach (LoopbackApiHeader h in headers)
        {
            string val = IsSensitiveHeaderName(h.Name) || ContainsSensitiveHeaderValue(h.Value)
                ? "[REDACTED]"
                : h.Value;
            sb.Append(h.Name).Append(": ").AppendLine(val);
        }
        return sb.ToString();
    }

    private static async Task<(byte[] Data, bool Truncated)> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(Math.Min(maxBytes, 64 * 1024));
        byte[] buffer = new byte[16 * 1024];
        int totalRead = 0;
        bool truncated = false;

        while (true)
        {
            int toRead = Math.Min(buffer.Length, (maxBytes - totalRead) + 1);
            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            if (totalRead + read > maxBytes)
            {
                int keep = maxBytes - totalRead;
                if (keep > 0)
                    ms.Write(buffer, 0, keep);
                truncated = true;
                break;
            }

            ms.Write(buffer, 0, read);
            totalRead += read;
        }

        return (ms.ToArray(), truncated);
    }

    private static (LoopbackApiBodyKind Kind, string? RenderedText, string? JsonNote) NormalizeInertBody(
        byte[] rawBytes,
        string? contentType,
        string? contentEncoding,
        int maxRenderedChars,
        int maxJsonDepth)
    {
        if (rawBytes.Length == 0)
            return (LoopbackApiBodyKind.Empty, string.Empty, null);

        if (!string.IsNullOrWhiteSpace(contentEncoding) &&
            !string.Equals(contentEncoding.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            return (
                LoopbackApiBodyKind.UnsupportedCompressed,
                $"Compressed response ('{contentEncoding}') is not automatically decompressed ({rawBytes.Length:N0} raw bytes).",
                null);
        }

        if (LooksBinary(rawBytes, contentType))
        {
            return (
                LoopbackApiBodyKind.BinaryUnsupported,
                $"Binary response ({contentType ?? "application/octet-stream"}, {rawBytes.Length:N0} bytes) cannot be rendered as text.",
                null);
        }

        // Strict UTF-8 decode with replacement fallback (never throws on invalid bytes)
        string decoded = Encoding.UTF8.GetString(rawBytes);

        bool looksJson = (!string.IsNullOrWhiteSpace(contentType) &&
                          contentType.Contains("json", StringComparison.OrdinalIgnoreCase)) ||
                         (decoded.TrimStart().StartsWith('{') || decoded.TrimStart().StartsWith('['));

        if (looksJson)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(decoded, new JsonDocumentOptions { MaxDepth = maxJsonDepth });
                string pretty = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
                if (pretty.Length > maxRenderedChars)
                    pretty = pretty[..maxRenderedChars] + "\n... [rendered text truncated]";
                return (LoopbackApiBodyKind.Json, pretty, null);
            }
            catch (JsonException ex)
            {
                string fallback = decoded.Length > maxRenderedChars
                    ? decoded[..maxRenderedChars] + "\n... [rendered text truncated]"
                    : decoded;
                return (LoopbackApiBodyKind.PlainText, fallback, $"Invalid or overly deep JSON; shown as plain text ({ex.Message}).");
            }
        }

        if (decoded.Length > maxRenderedChars)
            decoded = decoded[..maxRenderedChars] + "\n... [rendered text truncated]";
        return (LoopbackApiBodyKind.PlainText, decoded, null);
    }

    private static bool LooksBinary(byte[] bytes, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            string ct = contentType.ToLowerInvariant();
            if (ct.StartsWith("image/", StringComparison.Ordinal) ||
                ct.StartsWith("audio/", StringComparison.Ordinal) ||
                ct.StartsWith("video/", StringComparison.Ordinal) ||
                ct is "application/octet-stream" or "application/pdf" or "application/zip")
            {
                return true;
            }
        }

        int sample = Math.Min(bytes.Length, 4096);
        int suspicious = 0;
        for (int i = 0; i < sample; i++)
        {
            byte b = bytes[i];
            if (b == 0)
                return true;
            if (b < 0x09 || (b > 0x0D && b < 0x20))
                suspicious++;
        }
        return sample > 0 && (double)suspicious / sample > 0.15;
    }

    public static string SanitizeExceptionMessage(string? msg)
    {
        if (string.IsNullOrWhiteSpace(msg))
            return "transport error";
        string cleaned = msg;
        // Strip query strings from any embedded URLs
        cleaned = System.Text.RegularExpressions.Regex.Replace(
            cleaned, @"\?[^\s""'<>]+", "?[REDACTED]", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        // Strip Bearer / Basic auth tokens
        cleaned = System.Text.RegularExpressions.Regex.Replace(
            cleaned, @"\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/=]+", "$1 [REDACTED]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        // Strip JWTs and known API secret prefixes
        cleaned = System.Text.RegularExpressions.Regex.Replace(
            cleaned, @"\b(eyJ[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+\.[A-Za-z0-9\-_]+|sk-[A-Za-z0-9\-_]{8,}|ghp_[A-Za-z0-9]{8,}|glpat-[A-Za-z0-9\-_]{8,}|AKIA[0-9A-Z]{12,}|xox[bp]-[A-Za-z0-9\-]{8,})\b",
            "[REDACTED]", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        // Strip key=value secrets
        cleaned = System.Text.RegularExpressions.Regex.Replace(
            cleaned, @"\b(token|secret|apikey|api_key|password|passwd|auth|session)=([^\s&;""']+)",
            "$1=[REDACTED]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return cleaned.Length > 200 ? cleaned[..200] : cleaned;
    }

    private bool IsStillCurrent(long seq, long gen)
    {
        lock (_stateLock)
        {
            return !_disposed && _contextGeneration == gen && _requestSeq == seq;
        }
    }

    private LoopbackApiResponse PublishIfCurrent(long seq, long gen, LoopbackApiResponse response)
    {
        lock (_stateLock)
        {
            if (!_disposed && _contextGeneration == gen && _requestSeq == seq)
            {
                LastDiagnostic = response.Diagnostic;
                LastPublishedResponse = response;
                return response;
            }
        }
        return response with
        {
            Outcome = LoopbackApiOutcome.ContextInvalidated,
            ErrorCode = "stale_result_suppressed",
            UserMessage = "Response ignored because the inspector context or request changed."
        };
    }

    private static LoopbackApiRequestIdentity BuildRequestIdentity(
        long seq,
        long gen,
        LoopbackApiRequest? request,
        ActionableEndpointIdentity? endpointIdentity)
    {
        return new LoopbackApiRequestIdentity(
            RequestId: $"req-{gen}-{seq}-{Guid.NewGuid():N}",
            WindowOrWorkspaceId: request?.WindowOrWorkspaceId ?? request?.Service?.WorkspaceId ?? endpointIdentity?.WorkspaceId,
            PreviewPaneId: request?.PreviewPaneId ?? request?.Service?.PaneId,
            AuthorizedServiceKey: request?.Service?.ServiceKey ?? endpointIdentity?.ServiceKey,
            EndpointIdentity: endpointIdentity,
            ContextGeneration: gen);
    }

    private static LoopbackApiResponse BuildTerminalResponse(
        long seq,
        long gen,
        LoopbackApiOutcome outcome,
        string errorCode,
        string userMessage,
        string method,
        string sanitizedPath,
        string? destinationAuthority,
        Stopwatch totalSw,
        double authMs,
        double buildMs,
        double headersMs,
        double bodyMs,
        double normMs,
        LoopbackApiRequestIdentity? requestIdentity = null)
    {
        var timing = new LoopbackApiTimingBreakdown(
            Math.Round(authMs, 2),
            Math.Round(buildMs, 2),
            Math.Round(headersMs, 2),
            Math.Round(bodyMs, 2),
            Math.Round(normMs, 2),
            Math.Round(totalSw.Elapsed.TotalMilliseconds, 2));

        var diag = new LoopbackApiDiagnosticEvent(
            seq, gen, method, sanitizedPath, destinationAuthority,
            outcome, null, 0, timing.TotalMs, errorCode);

        return new LoopbackApiResponse(
            seq, gen, outcome, errorCode, userMessage,
            null, null, destinationAuthority, sanitizedPath,
            Array.Empty<LoopbackApiHeader>(),
            LoopbackApiBodyKind.Empty, null, 0, false, null, null, null,
            timing, diag, requestIdentity);
    }

    private static void SafeCancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    public void Dispose()
    {
        CancellationTokenSource? toCancel;
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _contextGeneration++;
            toCancel = _activeRequestCts;
            _activeRequestCts = null;
            LastPublishedResponse = null;
        }
        SafeCancelAndDispose(toCancel);
        try { _httpClient.Dispose(); } catch { }
        try { _handler.Dispose(); } catch { }
    }
}
