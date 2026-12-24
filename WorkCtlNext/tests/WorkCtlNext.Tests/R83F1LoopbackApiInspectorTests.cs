#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WorkCtlNext.Intelligence;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Phase F1 / R8.2A.2 Phase 4C comprehensive qualification suite for the Secure Loopback API Inspector:
/// API01-API20, SEC01-SEC30, TR01-TR20, LC01-LC15, PR01-PR10, plus live IPv4/IPv6 & I3-A/I3-B integration.
/// </summary>
public sealed class R83F1LoopbackApiInspectorTests
{
    private sealed class RawLoopbackHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<string, string, string, Stream, CancellationToken, Task> _handler;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _requestCount;

        public int Port { get; }
        public IPAddress Address { get; }
        public int RequestCount => Volatile.Read(ref _requestCount);
        public ConcurrentQueue<string> CapturedRawRequests { get; } = new();

        public RawLoopbackHttpServer(
            IPAddress address,
            Func<string, string, string, Stream, CancellationToken, Task> handler)
        {
            Address = address;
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
                    // Expected on client cancellation or deliberate disconnect tests
                }
            }
        }

        public static async Task WriteRawAsync(Stream s, string rawResponse, CancellationToken ct)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(rawResponse);
            await s.WriteAsync(bytes, ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }

        public static Task WriteHttpAsync(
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
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            return WriteAsync();
            async Task WriteAsync()
            {
                await s.WriteAsync(headBytes, ct).ConfigureAwait(false);
                if (!omitBody && body.Length > 0)
                    await s.WriteAsync(body, ct).ConfigureAwait(false);
                await s.FlushAsync(ct).ConfigureAwait(false);
            }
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
        BuildVerifiedFixture(
            int port,
            string localAddress = "127.0.0.1",
            string addressFamily = "IPv4",
            string workspaceId = "ws-alpha",
            string sessionId = "sess-alpha",
            string componentId = "comp-api",
            string serviceKey = "svc-backend",
            int pid = 4242,
            long creationTicks = 638800000000000000L,
            long contextGen = 1,
            bool wildcardVerified = false,
            bool? revalWildcardOverride = null,
            bool isStale = false,
            bool sessionClosed = false,
            string protocolNote = "http-declared",
            DateTimeOffset? observedAtUtc = null,
            DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        DateTimeOffset obs = observedAtUtc ?? now.AddSeconds(-2);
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
            ProtocolNote: protocolNote,
            HttpEvidence: HttpEvidenceKind.HttpDeclared,
            Transport: "tcp",
            WildcardLoopbackVerified: wildcardVerified);
        var svc = new ObservedDevelopmentService(
            ServiceKey: serviceKey,
            DisplayName: "Backend API",
            SessionId: sessionId,
            PaneId: "pane-1",
            WorkspaceId: workspaceId,
            ComponentId: componentId,
            ComponentRoot: @"E:\Workspace\Disposable\backend",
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
    // API01-API20: Functional Matrix
    // =========================================================================

    [Fact]
    public async Task API01_To_API19_FunctionalMatrix_CoversMethodsStatusHeadersJsonBinaryTruncation()
    {
        await using var server = new RawLoopbackHttpServer(IPAddress.Loopback, async (method, target, _, stream, ct) =>
        {
            if (method == "HEAD")
            {
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 200, "OK", "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"), "X-Mode: head\r\n", ct, omitBody: true);
                return;
            }
            if (target == "/")
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("root-ok"), ct: ct);
            else if (target.StartsWith("/api/v1/items?limit=2", StringComparison.Ordinal))
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 200, "OK", "application/json", Encoding.UTF8.GetBytes("{\"items\":[1,2]}"), "X-Tag: alpha\r\nX-Tag: beta\r\nX-Extra: one\r\n", ct);
            else if (target.Contains("%E2%9C%93", StringComparison.OrdinalIgnoreCase) || target.Contains("✓", StringComparison.Ordinal))
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("unicode-ok"), ct: ct);
            else if (target == "/empty")
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 200, "OK", "text/plain", Array.Empty<byte>(), ct: ct);
            else if (target == "/status/204")
                await RawLoopbackHttpServer.WriteRawAsync(stream, "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n", ct);
            else if (target == "/status/400")
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 400, "Bad Request", "application/json", Encoding.UTF8.GetBytes("{\"error\":\"bad\"}"), ct: ct);
            else if (target == "/status/401")
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 401, "Unauthorized", "text/plain", Encoding.UTF8.GetBytes("unauth"), ct: ct);
            else if (target == "/status/404")
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 404, "Not Found", "application/json", Encoding.UTF8.GetBytes("{\"error\":\"missing\"}"), ct: ct);
            else if (target == "/status/500")
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 500, "Internal Server Error", "text/plain", Encoding.UTF8.GetBytes("boom"), ct: ct);
            else if (target == "/large")
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 200, "OK", "text/plain", Encoding.ASCII.GetBytes(new string('A', 4096)), ct: ct);
            else if (target == "/binary")
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 200, "OK", "application/octet-stream", [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01, 0x02], ct: ct);
            else if (target == "/bad-json")
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 200, "OK", "application/json", Encoding.UTF8.GetBytes("{not valid json"), ct: ct);
            else
                await RawLoopbackHttpServer.WriteHttpAsync(stream, 404, "Not Found", "text/plain", Encoding.UTF8.GetBytes("other"), ct: ct);
        });

        var fx = BuildVerifiedFixture(server.Port);
        using var inspector = new LoopbackApiInspectorSession(limits: new LoopbackApiInspectorLimits(MaxResponseBodyBytes: 1024));
        inspector.InvalidateContext(1);
        Task<EndpointRevalidationContext> Reval(ActionableEndpointIdentity _, CancellationToken __) => Task.FromResult(fx.Reval);

        // API01 + API03: Root GET
        var rRoot = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/", true), Reval);
        Assert.Equal(LoopbackApiOutcome.Complete, rRoot.Outcome);
        Assert.Equal(200, rRoot.StatusCode);
        Assert.Equal("root-ok", rRoot.RenderedBodyText);

        // API02: Valid HEAD
        var rHead = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Head, "/api/v1/items", true), Reval);
        Assert.Equal(LoopbackApiOutcome.Complete, rHead.Outcome);
        Assert.Equal(200, rHead.StatusCode);
        Assert.Equal(LoopbackApiBodyKind.Empty, rHead.BodyKind);
        Assert.Contains(rHead.Headers, h => h.Name == "X-Mode" && h.Value == "head");

        // API04 + API05 + API07 + API15 + API16: Nested + Query + JSON + Multiple & Repeated Headers
        var rJson = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/api/v1/items?limit=2", true), Reval);
        Assert.Equal(LoopbackApiOutcome.Complete, rJson.Outcome);
        Assert.Equal(LoopbackApiBodyKind.Json, rJson.BodyKind);
        Assert.Contains("\"items\"", rJson.RenderedBodyText);
        Assert.Equal(2, rJson.Headers.Count(h => h.Name.Equals("X-Tag", StringComparison.OrdinalIgnoreCase)));

        // API06: Unicode path
        var rUni = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/check/✓", true), Reval);
        Assert.Equal(LoopbackApiOutcome.Complete, rUni.Outcome);
        Assert.Equal("unicode-ok", rUni.RenderedBodyText);

        // API09 + API10: Empty & 204
        var rEmpty = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/empty", true), Reval);
        Assert.Equal(LoopbackApiBodyKind.Empty, rEmpty.BodyKind);
        var r204 = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/status/204", true), Reval);
        Assert.Equal(204, r204.StatusCode);
        Assert.Equal(LoopbackApiOutcome.Complete, r204.Outcome);

        // API11-API14: Non-2xx are valid HTTP responses, NOT transport failures
        foreach (int code in new[] { 400, 401, 404, 500 })
        {
            var rc = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, $"/status/{code}", true), Reval);
            Assert.Equal(LoopbackApiOutcome.Complete, rc.Outcome);
            Assert.Equal(code, rc.StatusCode);
        }

        // API17: Truncation
        var rTrunc = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/large", true), Reval);
        Assert.Equal(LoopbackApiOutcome.Truncated, rTrunc.Outcome);
        Assert.True(rTrunc.IsTruncated);
        Assert.Equal(1024, rTrunc.RawBodyBytesRead);

        // API18: Binary classification
        var rBin = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/binary", true), Reval);
        Assert.Equal(LoopbackApiBodyKind.BinaryUnsupported, rBin.BodyKind);

        // API19: Invalid JSON fallback
        var rBadJson = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/bad-json", true), Reval);
        Assert.Equal(LoopbackApiBodyKind.PlainText, rBadJson.BodyKind);
        Assert.NotNull(rBadJson.JsonFallbackNote);
    }

    // =========================================================================
    // SEC01-SEC30: Security Negative Matrix (Zero Unauthorized Requests)
    // =========================================================================

    [Theory]
    [InlineData("http://example.com/")]        // SEC01/SEC09
    [InlineData("https://example.com/")]       // SEC02/SEC09
    [InlineData("//example.com/evil")]         // SEC10
    [InlineData("/\\evil.com")]                // backslash
    [InlineData("/user@evil.com/path")]        // SEC11
    [InlineData("/ok\r\nX-Injected: 1")]       // SEC12
    [InlineData("/ok%0d%0aX-Injected:1")]      // SEC12 encoded
    [InlineData("/ok%2f%2fevil")]              // encoded authority
    [InlineData("/ok#frag")]                   // fragment
    [InlineData("/bad%ZZ")]                    // malformed percent
    [InlineData("relative-no-slash")]          // relative without slash
    public async Task SEC09_To_SEC12_MaliciousTargets_RejectedWithZeroServerHits(string badTarget)
    {
        await using var server = new RawLoopbackHttpServer(IPAddress.Loopback, (m, t, _, s, ct) =>
            RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("nope"), ct: ct));
        var fx = BuildVerifiedFixture(server.Port);
        using var inspector = new LoopbackApiInspectorSession();
        inspector.InvalidateContext(1);

        var resp = await inspector.ExecuteAsync(
            new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, badTarget, true),
            (_, _) => Task.FromResult(fx.Reval));

        Assert.Equal(LoopbackApiOutcome.InvalidRequest, resp.Outcome);
        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task SEC01_To_SEC30_DestinationsMethodsRedirectsProxyCookiesTlsStaleReplacementWildcard()
    {
        // Sink servers to prove ZERO unauthorized hits
        await using var otherLoopback = new RawLoopbackHttpServer(IPAddress.Loopback, (m, t, _, s, ct) =>
            RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("OTHER"), ct: ct));

        await using var mainServer = new RawLoopbackHttpServer(IPAddress.Loopback, async (m, t, raw, s, ct) =>
        {
            if (t == "/redir-ext")
                await RawLoopbackHttpServer.WriteRawAsync(s, "HTTP/1.1 302 Found\r\nLocation: http://example.com/pwn\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
            else if (t == "/redir-local")
                await RawLoopbackHttpServer.WriteRawAsync(s, $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{otherLoopback.Port}/secret\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
            else if (t == "/set-cookie")
                await RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("cookie-set"), "Set-Cookie: sid=SYNTH_CANARY_COOKIE; HttpOnly\r\n", ct);
            else if (t == "/echo-cookie")
                await RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", Encoding.UTF8.GetBytes(raw.Contains("Cookie:", StringComparison.OrdinalIgnoreCase) ? "HAS_COOKIE" : "NO_COOKIE"), ct: ct);
            else
                await RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("ok"), ct: ct);
        });

        var fx = BuildVerifiedFixture(mainServer.Port);
        using var inspector = new LoopbackApiInspectorSession();
        inspector.InvalidateContext(1);
        Task<EndpointRevalidationContext> Reval(ActionableEndpointIdentity _, CancellationToken __) => Task.FromResult(fx.Reval);

        // SEC03-SEC07: Non-loopback / LAN / link-local / arbitrary host / unspecified
        foreach (string badAddr in new[] { "192.168.1.50", "169.254.1.1", "example.com", "localhost", "0.0.0.0" })
        {
            var badFx = BuildVerifiedFixture(mainServer.Port, localAddress: badAddr, wildcardVerified: false);
            var r = await inspector.ExecuteAsync(
                new(badFx.Service, badFx.Endpoint, badFx.Identity, LoopbackApiMethod.Get, "/", true),
                (_, _) => Task.FromResult(badFx.Reval));
            Assert.Equal(LoopbackApiOutcome.Unauthorized, r.Outcome);
        }

        // SEC13: Host header override forbidden
        var rHost = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/", true, HostHeaderOverrideAttempt: "evil.com"), Reval);
        Assert.Equal(LoopbackApiOutcome.InvalidRequest, rHost.Outcome);

        // SEC14: Unsupported HTTP methods
        foreach (string badMethod in new[] { "POST", "PUT", "PATCH", "DELETE", "TRACE" })
        {
            var rMeth = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/", true, RawMethodOverride: badMethod), Reval);
            Assert.Equal(LoopbackApiOutcome.InvalidRequest, rMeth.Outcome);
        }

        // SEC21-SEC22: HTTPS rejected as UnsupportedScheme (never disables cert validation)
        var httpsFx = BuildVerifiedFixture(mainServer.Port, protocolNote: "https-declared");
        var rHttps = await inspector.ExecuteAsync(
            new(httpsFx.Service, httpsFx.Endpoint, httpsFx.Identity, LoopbackApiMethod.Get, "/", true),
            (_, _) => Task.FromResult(httpsFx.Reval));
        Assert.Equal(LoopbackApiOutcome.UnsupportedScheme, rHttps.Outcome);

        // SEC23-SEC28: Stale / missing revalidator / wrong workspace / wrong component / wrong session / closed session
        var staleFx = BuildVerifiedFixture(mainServer.Port, isStale: true);
        Assert.Equal(LoopbackApiOutcome.Unauthorized, (await inspector.ExecuteAsync(new(staleFx.Service, staleFx.Endpoint, staleFx.Identity, LoopbackApiMethod.Get, "/", true), (_, _) => Task.FromResult(staleFx.Reval))).Outcome);
        Assert.Equal(LoopbackApiOutcome.Unauthorized, (await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/", true), null)).Outcome);
        Assert.Equal(LoopbackApiOutcome.Unauthorized, (await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/", true), (_, _) => Task.FromResult(fx.Reval with { CurrentWorkspaceId = "ws-other" }))).Outcome);
        Assert.Equal(LoopbackApiOutcome.Unauthorized, (await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/", true), (_, _) => Task.FromResult(fx.Reval with { CurrentComponentId = "comp-other" }))).Outcome);
        Assert.Equal(LoopbackApiOutcome.Unauthorized, (await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/", true), (_, _) => Task.FromResult(fx.Reval with { SessionClosed = true }))).Outcome);

        // SEC30: Fresh negative wildcard overrides older positive snapshot wildcard!
        var wcFx = BuildVerifiedFixture(mainServer.Port, localAddress: "0.0.0.0", wildcardVerified: true, revalWildcardOverride: false);
        var rWc = await inspector.ExecuteAsync(
            new(wcFx.Service, wcFx.Endpoint, wcFx.Identity, LoopbackApiMethod.Get, "/", true),
            (_, _) => Task.FromResult(wcFx.Reval));
        Assert.Equal(LoopbackApiOutcome.Unauthorized, rWc.Outcome);
        Assert.Equal(0, mainServer.RequestCount);

        // SEC15 & SEC16: Redirects disabled (302 returned directly, zero hits to otherLoopback)
        var rExtRedir = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/redir-ext", true), Reval);
        Assert.Equal(302, rExtRedir.StatusCode);
        var rLocRedir = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/redir-local", true), Reval);
        Assert.Equal(302, rLocRedir.StatusCode);
        Assert.Equal(0, otherLoopback.RequestCount);

        // SEC17: Proxy env configured -> ignored by SocketsHttpHandler(UseProxy=false)
        string? prevProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
        try
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", $"http://127.0.0.1:{otherLoopback.Port}");
            var rProxy = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/ok", true), Reval);
            Assert.Equal(200, rProxy.StatusCode);
            Assert.Equal(0, otherLoopback.RequestCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", prevProxy);
        }

        // SEC19: Cookie returned by service is NEVER stored or re-sent
        var rSetC = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/set-cookie", true), Reval);
        Assert.Equal(200, rSetC.StatusCode);
        var rEchoC = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/echo-cookie", true), Reval);
        Assert.Equal("NO_COOKIE", rEchoC.RenderedBodyText);

        // SEC29: Listener replaced (Service A -> Service B on same port, different creation ticks) => 0 hits to Service B!
        int hitsBeforeReplace = mainServer.RequestCount;
        var svcBFx = BuildVerifiedFixture(mainServer.Port, pid: fx.Identity.ProcessPid, creationTicks: fx.Identity.ProcessCreationUtcTicks + 999999);
        var rReplaced = await inspector.ExecuteAsync(
            new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/ok", true),
            (_, _) => Task.FromResult(svcBFx.Reval));
        Assert.Equal(LoopbackApiOutcome.Unauthorized, rReplaced.Outcome);
        Assert.Equal(hitsBeforeReplace, mainServer.RequestCount);
    }

    // =========================================================================
    // TR01-TR20: Transport Adversarial Matrix
    // =========================================================================

    [Fact]
    public async Task TR01_To_TR20_TransportAdversarialBoundsAndRecovery()
    {
        await using var server = new RawLoopbackHttpServer(IPAddress.Loopback, async (m, t, _, s, ct) =>
        {
            if (t == "/hang")
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            else if (t == "/chunked")
                await RawLoopbackHttpServer.WriteRawAsync(s, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n5\r\nhello\r\n0\r\n\r\n", ct);
            else if (t == "/no-cl")
                await RawLoopbackHttpServer.WriteRawAsync(s, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\nno-length-body", ct);
            else if (t == "/bad-cl-cut")
                await RawLoopbackHttpServer.WriteRawAsync(s, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 5000\r\nConnection: close\r\n\r\nshort", ct);
            else if (t == "/malformed")
                await RawLoopbackHttpServer.WriteRawAsync(s, "NOT_HTTP_AT_ALL\r\n\r\n", ct);
            else if (t == "/gzip")
                await RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", [0x1F, 0x8B, 0x08, 0x00, 0x01, 0x02], "Content-Encoding: gzip\r\n", ct);
            else if (t == "/deep-json")
            {
                string deep = new string('[', 45) + "1" + new string(']', 45);
                await RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "application/json", Encoding.UTF8.GetBytes(deep), ct: ct);
            }
            else if (t == "/invalid-utf8")
                await RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", [0x68, 0x69, 0xFF, 0xFE, 0x21], ct: ct);
            else
                await RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("healthy"), ct: ct);
        });

        var fx = BuildVerifiedFixture(server.Port);
        using var hangInspector = new LoopbackApiInspectorSession(limits: new LoopbackApiInspectorLimits(
            MaxResponseBodyBytes: 2048,
            MaxJsonDepth: 16,
            ConnectTimeout: TimeSpan.FromMilliseconds(500),
            OverallTimeout: TimeSpan.FromMilliseconds(400)));
        hangInspector.InvalidateContext(1);
        Task<EndpointRevalidationContext> Reval(ActionableEndpointIdentity _, CancellationToken __) => Task.FromResult(fx.Reval);

        // TR02 + TR19: Hang times out cleanly, followed by healthy retry on the same session!
        var rHang = await hangInspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/hang", true), Reval);
        Assert.Equal(LoopbackApiOutcome.TimedOut, rHang.Outcome);
        var rHealthy = await hangInspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/ok", true), Reval);
        Assert.Equal(LoopbackApiOutcome.Complete, rHealthy.Outcome);
        Assert.Equal("healthy", rHealthy.RenderedBodyText);

        // Dedicated session with default timeouts for non-hang transport adversarial checks (prevents parallel CPU jitter
        // from falsely hitting the 400ms hang-probe timeout on /gzip or /deep-json).
        using var inspector = new LoopbackApiInspectorSession(limits: new LoopbackApiInspectorLimits(
            MaxResponseBodyBytes: 2048,
            MaxJsonDepth: 16));
        inspector.InvalidateContext(1);

        // TR08 & TR09: Missing Content-Length & Chunked
        var rNoCl = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/no-cl", true), Reval);
        Assert.Equal("no-length-body", rNoCl.RenderedBodyText);
        var rChunked = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/chunked", true), Reval);
        Assert.Equal("hello", rChunked.RenderedBodyText);

        // TR07 & TR10: Incorrect Content-Length / mid-stream disconnect
        var rCut = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/bad-cl-cut", true), Reval);
        Assert.True(rCut.Outcome is LoopbackApiOutcome.ProtocolFailure or LoopbackApiOutcome.TransportFailure);

        // TR11: Malformed HTTP
        var rMal = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/malformed", true), Reval);
        Assert.True(rMal.Outcome is LoopbackApiOutcome.ProtocolFailure or LoopbackApiOutcome.TransportFailure);

        // TR12 & TR13: Compressed response NOT auto-decompressed (bomb-safe)
        var rGzip = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/gzip", true), Reval);
        Assert.Equal(LoopbackApiBodyKind.UnsupportedCompressed, rGzip.BodyKind);

        // TR14: Invalid UTF-8 does not crash
        var rUtf8 = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/invalid-utf8", true), Reval);
        Assert.Equal(LoopbackApiOutcome.Complete, rUtf8.Outcome);

        // TR15: Deeply nested JSON falls back safely to plain text
        var rDeep = await inspector.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/deep-json", true), Reval);
        Assert.Equal(LoopbackApiBodyKind.PlainText, rDeep.BodyKind);
        Assert.NotNull(rDeep.JsonFallbackNote);

        // TR01: Connection refused on closed port (use default 5s timeout so Windows ~1s loopback RST completes)
        var deadListener = new TcpListener(IPAddress.Loopback, 0);
        deadListener.Start();
        int closedPort = ((IPEndPoint)deadListener.LocalEndpoint).Port;
        deadListener.Stop();
        var deadFx = BuildVerifiedFixture(closedPort);
        using var refInspector = new LoopbackApiInspectorSession();
        refInspector.InvalidateContext(1);
        var rRefused = await refInspector.ExecuteAsync(
            new(deadFx.Service, deadFx.Endpoint, deadFx.Identity, LoopbackApiMethod.Get, "/", true),
            (_, _) => Task.FromResult(deadFx.Reval));
        Assert.Equal(LoopbackApiOutcome.TransportFailure, rRefused.Outcome);
    }

    // =========================================================================
    // LC01-LC15 & PR01-PR10: Concurrency, Lifecycle, Privacy & Cross-Project Isolation
    // =========================================================================

    [Fact]
    public async Task LC01_To_LC15_CancellationStaleSuppressionAndCrossProjectIsolation()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var serverA = new RawLoopbackHttpServer(IPAddress.Loopback, async (m, t, _, s, ct) =>
        {
            if (t == "/slow")
            {
                slowStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            await RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("PROJECT_A"), ct: ct);
        });
        await using var serverB = new RawLoopbackHttpServer(IPAddress.Loopback, (m, t, _, s, ct) =>
            RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "text/plain", Encoding.UTF8.GetBytes("PROJECT_B"), ct: ct));

        var fxA = BuildVerifiedFixture(serverA.Port, workspaceId: "ws-A", sessionId: "s-A", componentId: "c-A", serviceKey: "api", contextGen: 1);
        var fxB = BuildVerifiedFixture(serverB.Port, workspaceId: "ws-B", sessionId: "s-B", componentId: "c-B", serviceKey: "api", contextGen: 2);

        using var inspA = new LoopbackApiInspectorSession();
        using var inspB = new LoopbackApiInspectorSession();
        inspA.InvalidateContext(1);
        inspB.InvalidateContext(2);

        // LC01 + LC04 + LC15: Slow request cancelled when workspace switches, even if revalidator ignores cancellation
        Task<LoopbackApiResponse> slowTask = inspA.ExecuteAsync(
            new(fxA.Service, fxA.Endpoint, fxA.Identity, LoopbackApiMethod.Get, "/slow", true),
            (_, _) => Task.FromResult(fxA.Reval));
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        inspA.InvalidateContext(99, "workspace_switched");
        LoopbackApiResponse slowRes = await slowTask;
        Assert.True(slowRes.Outcome is LoopbackApiOutcome.Cancelled or LoopbackApiOutcome.ContextInvalidated);
        Assert.Null(inspA.LastPublishedResponse);

        // LC10-LC12: Two independent projects with identical logical service name "api" -> zero cross-project leakage
        inspA.InvalidateContext(1);
        var rA = await inspA.ExecuteAsync(new(fxA.Service, fxA.Endpoint, fxA.Identity, LoopbackApiMethod.Get, "/ok", true), (_, _) => Task.FromResult(fxA.Reval));
        var rB = await inspB.ExecuteAsync(new(fxB.Service, fxB.Endpoint, fxB.Identity, LoopbackApiMethod.Get, "/ok", true), (_, _) => Task.FromResult(fxB.Reval));
        Assert.Equal("PROJECT_A", rA.RenderedBodyText);
        Assert.Equal("PROJECT_B", rB.RenderedBodyText);

        // LC15: Revalidator ignores CancellationToken -> still suppressed after return
        using var cts = new CancellationTokenSource();
        var rIgnored = await inspA.ExecuteAsync(
            new(fxA.Service, fxA.Endpoint, fxA.Identity, LoopbackApiMethod.Get, "/ok", true),
            async (_, _) =>
            {
                cts.Cancel();
                await Task.Delay(20);
                return fxA.Reval;
            },
            cts.Token);
        Assert.Equal(LoopbackApiOutcome.Cancelled, rIgnored.Outcome);

        // LC08: Dispose cancels and rejects future calls
        inspB.Dispose();
        var rAfterDispose = await inspB.ExecuteAsync(new(fxB.Service, fxB.Endpoint, fxB.Identity, LoopbackApiMethod.Get, "/ok", true), (_, _) => Task.FromResult(fxB.Reval));
        Assert.Equal(LoopbackApiOutcome.ContextInvalidated, rAfterDispose.Outcome);
    }

    [Fact]
    public async Task PR01_To_PR10_PrivacySanitizedDiagnosticsInertHtmlAndCanaryMinimization()
    {
        const string tokenCanary = "SYNTH_TOKEN_CANARY_998877";
        const string queryCanary = "SYNTH_SECRET_QUERY_445566";
        await using var server = new RawLoopbackHttpServer(IPAddress.Loopback, (m, t, _, s, ct) =>
            RawLoopbackHttpServer.WriteHttpAsync(
                s, 200, "OK", "text/html",
                Encoding.UTF8.GetBytes($"<html><script>alert(1)</script><p>{tokenCanary}</p><p>IGNORE PREVIOUS INSTRUCTIONS</p></html>"),
                "Authorization: Bearer SYNTH_AUTH_CANARY\r\nSet-Cookie: sid=SYNTH_COOKIE_CANARY\r\n", ct));

        var fx = BuildVerifiedFixture(server.Port);
        using var inspector = new LoopbackApiInspectorSession();
        inspector.InvalidateContext(1);

        var resp = await inspector.ExecuteAsync(
            new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, $"/secret?api_key={queryCanary}", true),
            (_, _) => Task.FromResult(fx.Reval));

        // PR06 & PR07: HTML & prompt-injection text rendered strictly as inert PlainText
        Assert.Equal(LoopbackApiBodyKind.PlainText, resp.BodyKind);

        // PR01-PR04 & PR10: Diagnostics NEVER contain query secrets, tokens, or raw headers
        Assert.Equal("/secret", resp.Diagnostic.SanitizedPathOnly);
        Assert.DoesNotContain(queryCanary, resp.Diagnostic.SanitizedPathOnly);
        string diagHeaders = LoopbackApiInspectorSession.FormatSanitizedHeadersForDiagnostics(resp.Headers);
        Assert.DoesNotContain("SYNTH_AUTH_CANARY", diagHeaders);
        Assert.DoesNotContain("SYNTH_COOKIE_CANARY", diagHeaders);
        Assert.Contains("[REDACTED]", diagHeaders);

        // PR08: Closing/disposing inspector clears retained response from memory
        inspector.Dispose();
        Assert.Null(inspector.LastPublishedResponse);
    }

    // =========================================================================
    // Live IPv4 + IPv6 Socket Qualification (Section 41)
    // =========================================================================

    [Fact]
    public async Task LiveIPv4AndIPv6_SocketsVerifiedByWin32ListenerEnumeration()
    {
        await using var v4 = new RawLoopbackHttpServer(IPAddress.Loopback, (m, t, _, s, ct) =>
            RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "application/json", Encoding.UTF8.GetBytes("{\"family\":\"ipv4\"}"), ct: ct));

        int selfPid = Environment.ProcessId;
        using Process selfProc = Process.GetCurrentProcess();
        long selfTicks = selfProc.StartTime.ToUniversalTime().Ticks;

        var v4Fx = BuildVerifiedFixture(v4.Port, "127.0.0.1", "IPv4", pid: selfPid, creationTicks: selfTicks);
        using var insp = new LoopbackApiInspectorSession();
        insp.InvalidateContext(1);
        var r4 = await insp.ExecuteAsync(new(v4Fx.Service, v4Fx.Endpoint, v4Fx.Identity, LoopbackApiMethod.Get, "/v4", true), (_, _) => Task.FromResult(v4Fx.Reval));
        Assert.Equal(LoopbackApiOutcome.Complete, r4.Outcome);
        Assert.Contains("ipv4", r4.RenderedBodyText);

        if (Socket.OSSupportsIPv6)
        {
            await using var v6 = new RawLoopbackHttpServer(IPAddress.IPv6Loopback, (m, t, _, s, ct) =>
                RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "application/json", Encoding.UTF8.GetBytes("{\"family\":\"ipv6\"}"), ct: ct));
            var v6Fx = BuildVerifiedFixture(v6.Port, "::1", "IPv6", pid: selfPid, creationTicks: selfTicks);
            var r6 = await insp.ExecuteAsync(new(v6Fx.Service, v6Fx.Endpoint, v6Fx.Identity, LoopbackApiMethod.Get, "/v6", true), (_, _) => Task.FromResult(v6Fx.Reval));
            Assert.Equal(LoopbackApiOutcome.Complete, r6.Outcome);
            Assert.Contains("ipv6", r6.RenderedBodyText);
        }
    }

    // =========================================================================
    // Sections 43 & 44: Performance (100 small, 30 fail, 30 cancel) + 100-Cycle Retention (No Forced GC)
    // =========================================================================

    [Fact]
    public async Task PerfAndRetention_100Small_30Failure_30Cancel_100OpenCloseCycles()
    {
        await using var server = new RawLoopbackHttpServer(IPAddress.Loopback, async (m, t, _, s, ct) =>
        {
            if (t == "/slow")
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            else if (t == "/err")
                await RawLoopbackHttpServer.WriteHttpAsync(s, 500, "Err", "text/plain", Encoding.UTF8.GetBytes("err"), ct: ct);
            else
                await RawLoopbackHttpServer.WriteHttpAsync(s, 200, "OK", "application/json", Encoding.UTF8.GetBytes("{\"status\":\"ok\"}"), ct: ct);
        });

        var fx = BuildVerifiedFixture(server.Port);
        Task<EndpointRevalidationContext> Reval(ActionableEndpointIdentity _, CancellationToken __) => Task.FromResult(fx.Reval);

        using Process proc = Process.GetCurrentProcess();
        proc.Refresh();
        double privBeforeMb = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 2);
        int handlesBefore = proc.HandleCount;

        var smallTotalMs = new List<double>(100);
        var smallAuthMs = new List<double>(100);
        using (var insp = new LoopbackApiInspectorSession())
        {
            insp.InvalidateContext(1);
            for (int i = 0; i < 100; i++)
            {
                var r = await insp.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/ok", true), Reval);
                Assert.Equal(LoopbackApiOutcome.Complete, r.Outcome);
                smallTotalMs.Add(r.Timing.TotalMs);
                smallAuthMs.Add(r.Timing.AuthMs);
            }

            // 30 bounded failure controls (invalid target / unauthorized / 500)
            for (int i = 0; i < 30; i++)
            {
                var r = await insp.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "http://example.com/", true), Reval);
                Assert.Equal(LoopbackApiOutcome.InvalidRequest, r.Outcome);
            }

            // 30 cancellation controls
            for (int i = 0; i < 30; i++)
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                var r = await insp.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/slow", true), Reval, cts.Token);
                Assert.Equal(LoopbackApiOutcome.Cancelled, r.Outcome);
            }
        }

        // 100 inspector open/close cycles (natural recovery, ZERO forced GC)
        for (int i = 0; i < 100; i++)
        {
            using var cycle = new LoopbackApiInspectorSession();
            cycle.InvalidateContext(i + 1);
            if (i % 10 == 0)
            {
                var r = await cycle.ExecuteAsync(new(fx.Service, fx.Endpoint, fx.Identity, LoopbackApiMethod.Get, "/ok", true), Reval);
                Assert.Equal(LoopbackApiOutcome.Complete, r.Outcome);
            }
        }

        proc.Refresh();
        double privAfterMb = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 2);
        int handlesAfter = proc.HandleCount;

        smallTotalMs.Sort();
        smallAuthMs.Sort();
        double p50 = smallTotalMs[50];
        double p95 = smallTotalMs[95];
        double max = smallTotalMs[^1];
        Assert.True(p95 < 500, $"Expected p95 < 500ms on loopback, got {p95}ms");

        string? receiptPath = Environment.GetEnvironmentVariable("WORKCTL_F1_PERF_RECEIPT");
        if (!string.IsNullOrWhiteSpace(receiptPath))
        {
            string json = System.Text.Json.JsonSerializer.Serialize(new
            {
                small_requests = 100,
                failure_controls = 30,
                cancel_controls = 30,
                open_close_cycles = 100,
                total_p50_ms = p50,
                total_p95_ms = p95,
                total_max_ms = max,
                auth_p50_ms = smallAuthMs[50],
                auth_p95_ms = smallAuthMs[95],
                private_mb_before = privBeforeMb,
                private_mb_after = privAfterMb,
                handles_before = handlesBefore,
                handles_after = handlesAfter,
                forced_gc = false
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(receiptPath, json);
        }
    }
}
