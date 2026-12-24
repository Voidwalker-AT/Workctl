#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Intelligence;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// WorkCtl R8.3 F1.1 Security, Lifecycle, Privacy &amp; Reliability Qualification Suite.
/// Covers Sections 2, 3, 4, 5, 6, and 9 with real loopback TCP sockets and atomic request counters.
/// </summary>
[Collection("HostIntegrationLiveProcess")]
public sealed class R83F11SecurityLifecycleQualificationTests
{
    private sealed class LoopbackProbeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<string, string, string, Stream, CancellationToken, Task> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _requestCount;

        public int Port { get; }
        public int RequestCount => Volatile.Read(ref _requestCount);
        public ConcurrentQueue<string> CapturedRawRequests { get; } = new();

        public LoopbackProbeServer(
            IPAddress address,
            Func<string, string, string, Stream, CancellationToken, Task> handler)
        {
            _handler = handler;
            _listener = new TcpListener(address, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client, _cts.Token));
                }
                catch
                {
                    client?.Dispose();
                    if (_cts.IsCancellationRequested)
                        break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    Interlocked.Increment(ref _requestCount);
                    await using NetworkStream stream = client.GetStream();
                    byte[] buf = new byte[16384];
                    int total = 0;
                    string raw = string.Empty;
                    while (total < buf.Length)
                    {
                        int r = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
                        if (r == 0)
                            break;
                        total += r;
                        raw = Encoding.ASCII.GetString(buf, 0, total);
                        if (raw.Contains("\r\n\r\n", StringComparison.Ordinal))
                            break;
                    }
                    CapturedRawRequests.Enqueue(raw);
                    string firstLine = raw.Split("\r\n", StringSplitOptions.None)[0];
                    string[] parts = firstLine.Split(' ');
                    string method = parts.Length > 0 ? parts[0] : "GET";
                    string target = parts.Length > 1 ? parts[1] : "/";
                    await _handler(method, target, raw, stream, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Expected on cancelled or intentionally aborted sockets
                }
            }
        }

        public static async Task WriteHttpAsync(
            Stream s,
            int status,
            string reason,
            string contentType,
            byte[] body,
            string extraHeaders = "",
            CancellationToken ct = default,
            bool omitBody = false)
        {
            string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n{extraHeaders}\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
            if (!omitBody && body.Length > 0)
                await s.WriteAsync(body, ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    private static (ObservedDevelopmentService Service, ObservedServiceEndpoint Endpoint, ActionableEndpointIdentity Identity, EndpointRevalidationContext Reval)
        MakeFixture(
            int port,
            string workspaceId = "ws-alpha",
            string sessionId = "sess-alpha",
            string paneId = "pane-alpha-1",
            string componentId = "comp-api",
            string serviceKey = "svc-alpha",
            int pid = 5100,
            long creationTicks = 638800000000000000L,
            long contextGen = 1,
            string localAddress = "127.0.0.1",
            string addressFamily = "IPv4",
            bool wildcardVerified = false,
            bool? revalWildcardOverride = null,
            bool isStale = false,
            bool sessionClosed = false,
            DateTimeOffset? observedAtUtc = null,
            DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        DateTimeOffset obs = observedAtUtc ?? now.AddSeconds(-1);
        var proc = new ProcessIdentityKey(pid, creationTicks, "node", @"C:\tools\node.exe", 100);
        var ep = new ObservedServiceEndpoint(
            LocalAddress: localAddress,
            LocalPort: port,
            AddressFamily: addressFamily,
            BindScope: localAddress is "127.0.0.1" or "::1" ? "Loopback" : "Wildcard",
            OwningPid: pid,
            OwningProcessCreationUtcTicks: creationTicks,
            ObservedAtUtc: obs,
            IsStale: isStale,
            ProtocolNote: "http-declared",
            HttpEvidence: HttpEvidenceKind.HttpDeclared,
            Transport: "tcp",
            WildcardLoopbackVerified: wildcardVerified);
        var svc = new ObservedDevelopmentService(
            ServiceKey: serviceKey,
            DisplayName: $"API ({serviceKey})",
            SessionId: sessionId,
            PaneId: paneId,
            WorkspaceId: workspaceId,
            ComponentId: componentId,
            ComponentRoot: $@"E:\Workspace\Disposable\{workspaceId}",
            ComponentRole: ComponentRoleKind.Backend,
            LifecycleState: DevServiceLifecycleState.Running,
            OwnershipConfidence: DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint,
            OwningProcess: proc,
            ProcessTree: [proc],
            ObservedEndpoints: [ep],
            DeclaredHints: [],
            LastExitCode: null,
            StartedAtUtc: now.AddMinutes(-1),
            LastObservedAtUtc: obs,
            StoppedAtUtc: null,
            StatusSummary: "Running");
        var snap = new SessionDevelopmentServiceSnapshot(
            SessionId: sessionId,
            ContextGeneration: contextGen,
            ComponentRoot: svc.ComponentRoot,
            Services: [svc],
            DeclaredHints: [],
            ObservedAtUtc: obs,
            HasAmbiguousOwnership: false,
            HasStaleEndpoints: isStale);
        var id = ActionableEndpointIdentity.FromObserved(svc, ep, contextGen);
        var reval = new EndpointRevalidationContext(
            FreshSnapshot: snap,
            SessionClosed: sessionClosed,
            CurrentWorkspaceId: workspaceId,
            CurrentComponentId: componentId,
            CurrentContextGeneration: contextGen,
            NowUtc: now,
            MaxObservationAge: TimeSpan.FromSeconds(30),
            ObservationUnavailable: false,
            WildcardMappingVerified: revalWildcardOverride);
        return (svc, ep, id, reval);
    }

    // =========================================================================
    // Section 2: Endpoint Authority, Cross-Project Isolation & Ownership Binding
    // =========================================================================

    [Fact]
    public async Task S2_AlphaBetaCrossProjectAndSamePortReplacement_DeniedWithZeroNetworkHits()
    {
        await using var alphaServer = new LoopbackProbeServer(IPAddress.Loopback, (_, _, _, s, ct) =>
            LoopbackProbeServer.WriteHttpAsync(s, 200, "OK", "application/json", "{\"project\":\"alpha\"}"u8.ToArray(), ct: ct));
        await using var betaServer = new LoopbackProbeServer(IPAddress.Loopback, (_, _, _, s, ct) =>
            LoopbackProbeServer.WriteHttpAsync(s, 200, "OK", "application/json", "{\"project\":\"beta\"}"u8.ToArray(), ct: ct));

        var alpha = MakeFixture(alphaServer.Port, workspaceId: "ws-alpha", serviceKey: "svc-alpha", pid: 6001, creationTicks: 1001);
        var beta = MakeFixture(betaServer.Port, workspaceId: "ws-beta", serviceKey: "svc-beta", pid: 6002, creationTicks: 2002);
        var samePortReplaced = MakeFixture(alphaServer.Port, workspaceId: "ws-alpha", serviceKey: "svc-alpha", pid: 6999, creationTicks: 9999);
        var expired = MakeFixture(alphaServer.Port, observedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-5), nowUtc: DateTimeOffset.UtcNow);
        var wildcardUnverified = MakeFixture(alphaServer.Port, localAddress: "0.0.0.0", wildcardVerified: false, revalWildcardOverride: false);

        using var inspector = new LoopbackApiInspectorSession();

        // 1. Cross-project: request expects Alpha identity, fresh snapshot is Beta
        LoopbackApiResponse rCross = await inspector.ExecuteAsync(
            new LoopbackApiRequest(alpha.Service, alpha.Endpoint, alpha.Identity, LoopbackApiMethod.Get, "/health", true),
            (_, _) => Task.FromResult(beta.Reval));
        Assert.Equal(LoopbackApiOutcome.Unauthorized, rCross.Outcome);

        // 2. Same-port process replacement (PID + creation ticks changed)
        LoopbackApiResponse rReplaced = await inspector.ExecuteAsync(
            new LoopbackApiRequest(alpha.Service, alpha.Endpoint, alpha.Identity, LoopbackApiMethod.Get, "/health", true),
            (_, _) => Task.FromResult(samePortReplaced.Reval));
        Assert.Equal(LoopbackApiOutcome.Unauthorized, rReplaced.Outcome);

        // 3. Expired observation (> MaxObservationAge)
        LoopbackApiResponse rExpired = await inspector.ExecuteAsync(
            new LoopbackApiRequest(expired.Service, expired.Endpoint, expired.Identity, LoopbackApiMethod.Get, "/health", true),
            (_, _) => Task.FromResult(expired.Reval));
        Assert.Equal(LoopbackApiOutcome.Unauthorized, rExpired.Outcome);

        // 4. Unverified wildcard bind
        LoopbackApiResponse rWildcard = await inspector.ExecuteAsync(
            new LoopbackApiRequest(wildcardUnverified.Service, wildcardUnverified.Endpoint, wildcardUnverified.Identity, LoopbackApiMethod.Get, "/health", true),
            (_, _) => Task.FromResult(wildcardUnverified.Reval));
        Assert.Equal(LoopbackApiOutcome.Unauthorized, rWildcard.Outcome);

        // 5. Missing revalidator
        LoopbackApiResponse rNoReval = await inspector.ExecuteAsync(
            new LoopbackApiRequest(alpha.Service, alpha.Endpoint, alpha.Identity, LoopbackApiMethod.Get, "/health", true),
            null);
        Assert.Equal(LoopbackApiOutcome.Unauthorized, rNoReval.Outcome);

        Assert.Equal(0, alphaServer.RequestCount);
        Assert.Equal(0, betaServer.RequestCount);
    }

    // =========================================================================
    // Section 3: Strict URI Target Validation & Encoded / Double-Encoded Matrix
    // =========================================================================

    [Theory]
    [InlineData("/api/%01control", "encoded_forbidden_delimiter")]
    [InlineData("/api/%09tab", "encoded_forbidden_delimiter")]
    [InlineData("/api/%1funitsep", "encoded_forbidden_delimiter")]
    [InlineData("/api/%7fdel", "encoded_forbidden_delimiter")]
    [InlineData("/api/%0d%0aX-Injected:1", "encoded_forbidden_delimiter")]
    [InlineData("/api/%00null", "encoded_forbidden_delimiter")]
    [InlineData("/api/%5csecret", "encoded_forbidden_delimiter")]
    [InlineData("/api/%250d%250a", "double_encoded_forbidden_delimiter")]
    [InlineData("/api/%2500", "double_encoded_forbidden_delimiter")]
    [InlineData("/api/%255c", "double_encoded_forbidden_delimiter")]
    [InlineData("/%252f%252fevil.example", "encoded_authority_delimiter")]
    [InlineData("/%2540evil.example", "encoded_authority_delimiter")]
    [InlineData("/%2f%2fevil.example", "encoded_authority_delimiter")]
    [InlineData("/%40evil.example", "encoded_userinfo_rejected")]
    [InlineData("//evil.example/api", "scheme_relative_rejected")]
    [InlineData("/\\evil.example/api", "scheme_relative_rejected")]
    [InlineData("http://127.0.0.1:8080/health", "absolute_url_rejected")]
    [InlineData("https://127.0.0.1:8080/health", "absolute_url_rejected")]
    [InlineData("file:///etc/passwd", "absolute_url_rejected")]
    [InlineData("/api#frag", "fragment_rejected")]
    [InlineData("/api/%ZZ", "malformed_percent_encoding")]
    [InlineData("/api/%2", "malformed_percent_encoding")]
    public void S3_EncodedAndDoubleEncodedAndAuthorityConfusionTargets_Rejected(string rawTarget, string expectedCode)
    {
        bool ok = LoopbackApiTargetValidator.TryValidateRelativeTarget(
            rawTarget, 2048, out _, out _, out string? errCode, out _);
        Assert.False(ok, $"Target '{rawTarget}' should be rejected.");
        Assert.Equal(expectedCode, errCode);
    }

    [Theory]
    [InlineData("/..")]
    [InlineData("/../")]
    [InlineData("/api/../health")]
    [InlineData("/%2e%2e/health")]
    public void S3_DotSegments_NeverMutateAuthorizedLoopbackSchemeHostPortOrUserInfo(string dotPath)
    {
        bool valid = LoopbackApiTargetValidator.TryValidateRelativeTarget(
            dotPath, 2048, out string normalized, out _, out _, out _);
        if (!valid)
            return; // Rejecting is also safe

        var baseUri = new Uri("http://127.0.0.1:41234/");
        bool built = LoopbackApiTargetValidator.TryBuildAuthorizedLoopbackUri(
            baseUri, normalized, out Uri? finalUri, out _, out _);
        Assert.True(built);
        Assert.NotNull(finalUri);
        Assert.Equal("http", finalUri!.Scheme);
        Assert.Equal("127.0.0.1", finalUri.Host);
        Assert.Equal(41234, finalUri.Port);
        Assert.True(string.IsNullOrEmpty(finalUri.UserInfo));
        Assert.True(string.IsNullOrEmpty(finalUri.Fragment));
    }

    // =========================================================================
    // Section 4: Live Loopback Negative Controls (Proxy, Redirect, Cookie, Auth)
    // =========================================================================

    [Fact]
    public async Task S4_LiveLoopback_NoProxyNoRedirectNoCookieNoAutoAuthNoAutoDecompress()
    {
        await using var spyProxy = new LoopbackProbeServer(IPAddress.Loopback, (_, _, _, s, ct) =>
            LoopbackProbeServer.WriteHttpAsync(s, 200, "OK", "text/plain", "PROXY_HIT"u8.ToArray(), ct: ct));
        await using var redirectTarget = new LoopbackProbeServer(IPAddress.Loopback, (_, _, _, s, ct) =>
            LoopbackProbeServer.WriteHttpAsync(s, 200, "OK", "text/plain", "REDIRECT_TARGET_HIT"u8.ToArray(), ct: ct));

        string? secondReqRaw = null;
        int authReqCount = 0;
        await using var primary = new LoopbackProbeServer(IPAddress.Loopback, async (method, target, raw, s, ct) =>
        {
            if (target == "/redir")
            {
                await LoopbackProbeServer.WriteHttpAsync(
                    s, 302, "Found", "text/plain", "moved"u8.ToArray(),
                    extraHeaders: $"Location: http://127.0.0.1:{redirectTarget.Port}/stolen\r\n", ct: ct);
            }
            else if (target == "/cookie1")
            {
                await LoopbackProbeServer.WriteHttpAsync(
                    s, 200, "OK", "application/json", "{\"step\":1}"u8.ToArray(),
                    extraHeaders: "Set-Cookie: sid=CANARY_COOKIE_999; HttpOnly\r\n", ct: ct);
            }
            else if (target == "/cookie2")
            {
                secondReqRaw = raw;
                await LoopbackProbeServer.WriteHttpAsync(
                    s, 200, "OK", "application/json", "{\"step\":2}"u8.ToArray(), ct: ct);
            }
            else if (target == "/auth")
            {
                Interlocked.Increment(ref authReqCount);
                await LoopbackProbeServer.WriteHttpAsync(
                    s, 401, "Unauthorized", "text/plain", "denied"u8.ToArray(),
                    extraHeaders: "WWW-Authenticate: Negotiate\r\n", ct: ct);
            }
            else if (target == "/gzip")
            {
                await LoopbackProbeServer.WriteHttpAsync(
                    s, 200, "OK", "application/json", new byte[] { 0x1F, 0x8B, 0x08, 0x00 },
                    extraHeaders: "Content-Encoding: gzip\r\n", ct: ct);
            }
        });

        string? prevHttpProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
        string? prevAllProxy = Environment.GetEnvironmentVariable("ALL_PROXY");
        try
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", $"http://127.0.0.1:{spyProxy.Port}");
            Environment.SetEnvironmentVariable("ALL_PROXY", $"http://127.0.0.1:{spyProxy.Port}");

            var fix = MakeFixture(primary.Port);
            using var inspector = new LoopbackApiInspectorSession();

            // 1. Redirect is not followed
            LoopbackApiResponse rRedir = await inspector.ExecuteAsync(
                new LoopbackApiRequest(fix.Service, fix.Endpoint, fix.Identity, LoopbackApiMethod.Get, "/redir", true),
                (_, _) => Task.FromResult(fix.Reval));
            Assert.Equal(LoopbackApiOutcome.Complete, rRedir.Outcome);
            Assert.Equal(302, rRedir.StatusCode);
            Assert.Equal(0, redirectTarget.RequestCount);

            // 2. Cookies are not stored or replayed
            LoopbackApiResponse rC1 = await inspector.ExecuteAsync(
                new LoopbackApiRequest(fix.Service, fix.Endpoint, fix.Identity, LoopbackApiMethod.Get, "/cookie1", true),
                (_, _) => Task.FromResult(fix.Reval));
            Assert.Equal(200, rC1.StatusCode);

            LoopbackApiResponse rC2 = await inspector.ExecuteAsync(
                new LoopbackApiRequest(fix.Service, fix.Endpoint, fix.Identity, LoopbackApiMethod.Get, "/cookie2", true),
                (_, _) => Task.FromResult(fix.Reval));
            Assert.Equal(200, rC2.StatusCode);
            Assert.NotNull(secondReqRaw);
            Assert.DoesNotContain("CANARY_COOKIE_999", secondReqRaw!, StringComparison.Ordinal);
            Assert.DoesNotContain("\r\nCookie:", secondReqRaw!, StringComparison.OrdinalIgnoreCase);

            // 3. 401 does not auto-authenticate or retry
            LoopbackApiResponse rAuth = await inspector.ExecuteAsync(
                new LoopbackApiRequest(fix.Service, fix.Endpoint, fix.Identity, LoopbackApiMethod.Get, "/auth", true),
                (_, _) => Task.FromResult(fix.Reval));
            Assert.Equal(401, rAuth.StatusCode);
            Assert.Equal(1, authReqCount);

            // 4. Gzip is not auto-decompressed
            LoopbackApiResponse rGzip = await inspector.ExecuteAsync(
                new LoopbackApiRequest(fix.Service, fix.Endpoint, fix.Identity, LoopbackApiMethod.Get, "/gzip", true),
                (_, _) => Task.FromResult(fix.Reval));
            Assert.Equal(LoopbackApiBodyKind.UnsupportedCompressed, rGzip.BodyKind);

            // 5. Proxy spy received ZERO requests
            Assert.Equal(0, spyProxy.RequestCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", prevHttpProxy);
            Environment.SetEnvironmentVariable("ALL_PROXY", prevAllProxy);
        }
    }

    // =========================================================================
    // Section 5: Privacy Sink Hardening — Synthetic Secret Canaries
    // =========================================================================

    [Fact]
    public async Task S5_SyntheticSecretCanaries_RedactedFromAllDiagnosticSinksWhileTransientViewIntact()
    {
        const string qCanary = "CANARY_QUERY_SECRET_771";
        const string pathCanary = "CANARY_PATH_SECRET_882";
        const string jwtCanary = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0In0.CANARY_JWT_SIG_993";
        const string cookieCanary = "CANARY_COOKIE_SECRET_114";
        const string xAuthCanary = "CANARY_XAUTH_SECRET_225";
        const string bearerCanary = "CANARY_BEARER_SECRET_336";
        const string bodyCanary = "CANARY_TRANSIENT_BODY_447";

        await using var server = new LoopbackProbeServer(IPAddress.Loopback, (_, _, _, s, ct) =>
            LoopbackProbeServer.WriteHttpAsync(
                s, 200, "OK", "application/json",
                Encoding.UTF8.GetBytes($"{{\"secret\":\"{bodyCanary}\"}}"),
                extraHeaders:
                    $"Set-Cookie: sid={cookieCanary}\r\n" +
                    $"X-Auth-Token: {xAuthCanary}\r\n" +
                    $"X-Debug-Header: Bearer {bearerCanary}\r\n" +
                    $"X-Safe-Header: safe-value\r\n",
                ct: ct));

        var fix = MakeFixture(server.Port);
        using var inspector = new LoopbackApiInspectorSession();

        string targetWithSecrets = $"/tokens/{pathCanary}/jwt/{jwtCanary}?api_key={qCanary}";
        LoopbackApiResponse resp = await inspector.ExecuteAsync(
            new LoopbackApiRequest(fix.Service, fix.Endpoint, fix.Identity, LoopbackApiMethod.Get, targetWithSecrets, true),
            (_, _) => Task.FromResult(fix.Reval));

        Assert.Equal(LoopbackApiOutcome.Complete, resp.Outcome);

        // Operator's transient in-memory view preserves body & headers
        Assert.Contains(bodyCanary, resp.RenderedBodyText);
        Assert.Contains(resp.Headers, h => h.Value.Contains(xAuthCanary, StringComparison.Ordinal));

        // Diagnostic event sink MUST contain ZERO secret canaries
        string diagJson = JsonSerializer.Serialize(resp.Diagnostic);
        Assert.DoesNotContain(qCanary, diagJson, StringComparison.Ordinal);
        Assert.DoesNotContain(pathCanary, diagJson, StringComparison.Ordinal);
        Assert.DoesNotContain(jwtCanary, diagJson, StringComparison.Ordinal);
        Assert.DoesNotContain(cookieCanary, diagJson, StringComparison.Ordinal);
        Assert.DoesNotContain(xAuthCanary, diagJson, StringComparison.Ordinal);
        Assert.DoesNotContain(bearerCanary, diagJson, StringComparison.Ordinal);
        Assert.DoesNotContain(bodyCanary, diagJson, StringComparison.Ordinal);
        Assert.Equal("/tokens/[REDACTED]/jwt/[REDACTED]", resp.Diagnostic.SanitizedPathOnly);

        // Sanitized header diagnostic sink MUST redact cookie, X-Auth-Token, and Bearer value in arbitrary header
        string sanitizedHeaders = LoopbackApiInspectorSession.FormatSanitizedHeadersForDiagnostics(resp.Headers);
        Assert.DoesNotContain(cookieCanary, sanitizedHeaders, StringComparison.Ordinal);
        Assert.DoesNotContain(xAuthCanary, sanitizedHeaders, StringComparison.Ordinal);
        Assert.DoesNotContain(bearerCanary, sanitizedHeaders, StringComparison.Ordinal);
        Assert.Contains("X-Safe-Header: safe-value", sanitizedHeaders, StringComparison.Ordinal);

        // Exception sanitization sink MUST strip query, Bearer, JWT, and sk- tokens
        string sanitizedExc = LoopbackApiInspectorSession.SanitizeExceptionMessage(
            $"Request to http://127.0.0.1:8080/api?token={qCanary} failed with Bearer {bearerCanary} and sk-CANARYSKSECRET9999");
        Assert.DoesNotContain(qCanary, sanitizedExc, StringComparison.Ordinal);
        Assert.DoesNotContain(bearerCanary, sanitizedExc, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-CANARYSKSECRET9999", sanitizedExc, StringComparison.Ordinal);
    }

    // =========================================================================
    // Section 6: Immutable Request Identity & Lifecycle Race Conditions
    // =========================================================================

    [Fact]
    public async Task S6_ImmutableRequestIdentity_And_SlowAlphaSwitchedToBeta_NeverOverwritesLastPublishedOrLastDiagnostic()
    {
        var alphaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAlpha = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var alphaServer = new LoopbackProbeServer(IPAddress.Loopback, async (_, _, _, s, ct) =>
        {
            alphaStarted.TrySetResult();
            await releaseAlpha.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            await LoopbackProbeServer.WriteHttpAsync(s, 200, "OK", "application/json", "{\"svc\":\"alpha-late\"}"u8.ToArray(), ct: ct);
        });
        await using var betaServer = new LoopbackProbeServer(IPAddress.Loopback, (_, _, _, s, ct) =>
            LoopbackProbeServer.WriteHttpAsync(s, 200, "OK", "application/json", "{\"svc\":\"beta-current\"}"u8.ToArray(), ct: ct));

        var alpha = MakeFixture(alphaServer.Port, workspaceId: "ws-alpha", paneId: "pane-alpha", serviceKey: "svc-alpha", contextGen: 1);
        var beta = MakeFixture(betaServer.Port, workspaceId: "ws-beta", paneId: "pane-beta", serviceKey: "svc-beta", contextGen: 2);

        using var inspector = new LoopbackApiInspectorSession();

        // Start slow Alpha request
        Task<LoopbackApiResponse> alphaTask = inspector.ExecuteAsync(
            new LoopbackApiRequest(
                alpha.Service, alpha.Endpoint, alpha.Identity,
                LoopbackApiMethod.Get, "/slow-alpha", true,
                WindowOrWorkspaceId: "ws-alpha", PreviewPaneId: "pane-alpha"),
            (_, _) => Task.FromResult(alpha.Reval));

        await alphaStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Context switch to Beta
        inspector.InvalidateContext(2, "switched_to_beta");
        long genAfterSwitch = inspector.ContextGeneration;
        Assert.Equal(2, genAfterSwitch);

        // Fast Beta request completes
        LoopbackApiResponse betaResp = await inspector.ExecuteAsync(
            new LoopbackApiRequest(
                beta.Service, beta.Endpoint, beta.Identity,
                LoopbackApiMethod.Get, "/fast-beta", true,
                WindowOrWorkspaceId: "ws-beta", PreviewPaneId: "pane-beta"),
            (_, _) => Task.FromResult(beta.Reval));

        Assert.Equal(LoopbackApiOutcome.Complete, betaResp.Outcome);
        Assert.NotNull(betaResp.RequestIdentity);
        Assert.False(string.IsNullOrWhiteSpace(betaResp.RequestIdentity!.RequestId));
        Assert.Equal("ws-beta", betaResp.RequestIdentity.WindowOrWorkspaceId);
        Assert.Equal("pane-beta", betaResp.RequestIdentity.PreviewPaneId);
        Assert.Equal("svc-beta", betaResp.RequestIdentity.AuthorizedServiceKey);
        Assert.Equal(beta.Identity, betaResp.RequestIdentity.EndpointIdentity);
        Assert.Equal(genAfterSwitch, betaResp.RequestIdentity.ContextGeneration);

        // Release slow Alpha request and verify it NEVER overwrites LastPublishedResponse OR LastDiagnostic
        releaseAlpha.TrySetResult();
        LoopbackApiResponse alphaResp = await alphaTask;
        Assert.Equal(LoopbackApiOutcome.ContextInvalidated, alphaResp.Outcome);

        Assert.NotNull(inspector.LastPublishedResponse);
        Assert.Equal("svc-beta", inspector.LastPublishedResponse!.RequestIdentity!.AuthorizedServiceKey);
        Assert.Contains("beta-current", inspector.LastPublishedResponse.RenderedBodyText);

        Assert.NotNull(inspector.LastDiagnostic);
        Assert.Equal("/fast-beta", inspector.LastDiagnostic!.SanitizedPathOnly);
        Assert.Equal(betaResp.RequestSeq, inspector.LastDiagnostic.RequestSeq);
    }

    [Fact]
    public async Task S6_RapidCancelAndDispose_CleanlySuppressesLateResults()
    {
        var serverHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var slowServer = new LoopbackProbeServer(IPAddress.Loopback, async (_, _, _, s, ct) =>
        {
            serverHit.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            await LoopbackProbeServer.WriteHttpAsync(s, 200, "OK", "text/plain", "too-late"u8.ToArray(), ct: ct);
        });

        var fix = MakeFixture(slowServer.Port);
        var inspector = new LoopbackApiInspectorSession();

        Task<LoopbackApiResponse> inFlight = inspector.ExecuteAsync(
            new LoopbackApiRequest(fix.Service, fix.Endpoint, fix.Identity, LoopbackApiMethod.Get, "/slow", true),
            (_, _) => Task.FromResult(fix.Reval));

        await serverHit.Task.WaitAsync(TimeSpan.FromSeconds(3));
        inspector.Dispose();

        LoopbackApiResponse lateResp = await inFlight;
        Assert.Equal(LoopbackApiOutcome.ContextInvalidated, lateResp.Outcome);
        Assert.Null(inspector.LastPublishedResponse);

        // Post-dispose call fails closed immediately
        LoopbackApiResponse afterDispose = await inspector.ExecuteAsync(
            new LoopbackApiRequest(fix.Service, fix.Endpoint, fix.Identity, LoopbackApiMethod.Get, "/after", true),
            (_, _) => Task.FromResult(fix.Reval));
        Assert.Equal(LoopbackApiOutcome.ContextInvalidated, afterDispose.Outcome);
        Assert.Equal("inspector_disposed", afterDispose.ErrorCode);
    }

    // =========================================================================
    // Section 7: 100-Cycle Reproduction + 500-Cycle Resource Retention Plateau
    // =========================================================================

    [Fact]
    public async Task S7_ResourceRetentionPlateau_100And500Cycles_BoundedHandlesMemoryAndLatency()
    {
        string? receiptPath = Environment.GetEnvironmentVariable("WORKCTL_F11_RETENTION_OUT");
        int reproCycles = string.IsNullOrWhiteSpace(receiptPath) ? 20 : 100;
        int plateauCycles = string.IsNullOrWhiteSpace(receiptPath) ? 40 : 500;
        int postIdleMs = string.IsNullOrWhiteSpace(receiptPath) ? 100 : 1500;

        byte[] payload = Encoding.UTF8.GetBytes("{\"ok\":true,\"service\":\"retention-probe\",\"items\":[1,2,3,4,5]}");
        await using var server = new LoopbackProbeServer(IPAddress.Loopback, (_, _, _, s, ct) =>
            LoopbackProbeServer.WriteHttpAsync(s, 200, "OK", "application/json", payload, ct: ct));

        var fix = MakeFixture(server.Port, workspaceId: "ws-retention", serviceKey: "svc-retention");

        static Dictionary<string, object> CaptureSample(string phase, int cycle, int served, int active)
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            p.Refresh();
            return new Dictionary<string, object>
            {
                ["phase"] = phase,
                ["cycle"] = cycle,
                ["private_memory_bytes"] = p.PrivateMemorySize64,
                ["working_set_bytes"] = p.WorkingSet64,
                ["managed_heap_bytes"] = GC.GetTotalMemory(false),
                ["handle_count"] = p.HandleCount,
                ["thread_count"] = p.Threads.Count,
                ["total_cpu_ms"] = Math.Round(p.TotalProcessorTime.TotalMilliseconds, 2),
                ["server_requests_served"] = served,
                ["active_requests"] = active
            };
        }

        static Dictionary<string, double> LatencyStats(List<double> ms)
        {
            ms.Sort();
            double Pct(double p) => ms.Count == 0 ? 0 : Math.Round(ms[Math.Min(ms.Count - 1, (int)Math.Floor((ms.Count - 1) * p))], 3);
            return new Dictionary<string, double>
            {
                ["count"] = ms.Count,
                ["min_ms"] = Pct(0.0),
                ["p50_ms"] = Pct(0.50),
                ["p95_ms"] = Pct(0.95),
                ["p99_ms"] = Pct(0.99),
                ["max_ms"] = Pct(1.0)
            };
        }

        async Task<(List<Dictionary<string, object>> Samples, Dictionary<string, double> Latency)> RunPhaseAsync(string label, int totalCycles)
        {
            var samples = new List<Dictionary<string, object>>();
            var latencies = new List<double>(totalCycles);
            int[] checkpoints = [10, 50, 100, 200, 300, 400, 500];

            samples.Add(CaptureSample($"{label}_cold", 0, server.RequestCount, 0));

            using (var inspector = new LoopbackApiInspectorSession())
            {
                for (int i = 1; i <= totalCycles; i++)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    LoopbackApiResponse resp = await inspector.ExecuteAsync(
                        new LoopbackApiRequest(fix.Service, fix.Endpoint, fix.Identity, LoopbackApiMethod.Get, $"/probe/{i}", true),
                        (_, _) => Task.FromResult(fix.Reval));
                    sw.Stop();
                    Assert.Equal(LoopbackApiOutcome.Complete, resp.Outcome);
                    Assert.Equal(200, resp.StatusCode);
                    latencies.Add(sw.Elapsed.TotalMilliseconds);

                    if (checkpoints.Contains(i) || i == totalCycles)
                        samples.Add(CaptureSample($"{label}_cycle_{i}", i, server.RequestCount, 0));
                }
            }

            samples.Add(CaptureSample($"{label}_post_disposal", totalCycles, server.RequestCount, 0));
            await Task.Delay(postIdleMs);
            samples.Add(CaptureSample($"{label}_post_idle", totalCycles, server.RequestCount, 0));

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            samples.Add(CaptureSample($"{label}_forced_gc_diagnostic", totalCycles, server.RequestCount, 0));

            return (samples, LatencyStats(latencies));
        }

        var (reproSamples, reproLatency) = await RunPhaseAsync("repro100", reproCycles);
        var (plateauSamples, plateauLatency) = await RunPhaseAsync("plateau500", plateauCycles);

        Assert.Equal(reproCycles + plateauCycles, server.RequestCount);

        // Verify handle count does not monotonically explode across 500 cycles
        long warmupHandles = Convert.ToInt64(plateauSamples.First(s => (int)s["cycle"] >= 10)["handle_count"]);
        long postIdleHandles = Convert.ToInt64(plateauSamples.First(s => (string)s["phase"] == "plateau500_post_idle")["handle_count"]);
        Assert.True(postIdleHandles - warmupHandles < 150,
            $"Handle growth exceeded bound: warmup={warmupHandles}, postIdle={postIdleHandles}");

        if (!string.IsNullOrWhiteSpace(receiptPath))
        {
            string asmPath = typeof(LoopbackApiInspectorSession).Assembly.Location;
            string asmSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(asmPath)));
            var doc = new Dictionary<string, object>
            {
                ["timestamp_utc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["process_pid"] = Environment.ProcessId,
                ["process_name"] = System.Diagnostics.Process.GetCurrentProcess().ProcessName,
                ["assembly_path"] = asmPath,
                ["assembly_sha256"] = asmSha,
                ["repro_cycles"] = reproCycles,
                ["plateau_cycles"] = plateauCycles,
                ["repro_latency"] = reproLatency,
                ["plateau_latency"] = plateauLatency,
                ["repro_samples"] = reproSamples,
                ["plateau_samples"] = plateauSamples
            };
            Directory.CreateDirectory(Path.GetDirectoryName(receiptPath)!);
            File.WriteAllText(receiptPath, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
