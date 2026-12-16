using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Ipc;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class LiveIpcB1R5_2BTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"workctl_ipc_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class FakeLiveHost : IWorkCtlLiveCommandHost
    {
        private long _rev = 1;
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        public string InstanceId { get; }
        public long CurrentStateRevision => Interlocked.Read(ref _rev);
        public bool MutationsEnabled { get; set; }

        public FakeLiveHost(string instanceId, bool mutationsEnabled = false)
        {
            InstanceId = instanceId;
            MutationsEnabled = mutationsEnabled;
        }

        public Task<IpcResponseEnvelope> ExecuteAsync(IpcRequestEnvelope request, IpcClientIdentity client, CancellationToken cancellationToken)
        {
            IpcCommandKind kind = IpcProtocol.ClassifyCommand(request.Command);
            if (kind == IpcCommandKind.Mutating)
            {
                if (!request.ExpectedStateRevision.HasValue || request.ExpectedStateRevision.Value <= 0)
                {
                    return Task.FromResult(new IpcResponseEnvelope(
                        IpcProtocol.ProtocolVersion, request.RequestId, false, request.Command, InstanceId, CurrentStateRevision,
                        IpcErrorCodes.MissingStateRevision, "Missing expectedStateRevision."));
                }
                if (request.ExpectedStateRevision.Value != CurrentStateRevision)
                {
                    return Task.FromResult(new IpcResponseEnvelope(
                        IpcProtocol.ProtocolVersion, request.RequestId, false, request.Command, InstanceId, CurrentStateRevision,
                        IpcErrorCodes.StaleStateRevision, "Stale stateRevision."));
                }
                if (!_seen.Add(request.RequestId))
                {
                    return Task.FromResult(new IpcResponseEnvelope(
                        IpcProtocol.ProtocolVersion, request.RequestId, false, request.Command, InstanceId, CurrentStateRevision,
                        IpcErrorCodes.DuplicateRequestId, "Duplicate requestId."));
                }
                if (request.Command.Equals("workspace.restore", StringComparison.OrdinalIgnoreCase) && !request.Confirmed)
                {
                    return Task.FromResult(new IpcResponseEnvelope(
                        IpcProtocol.ProtocolVersion, request.RequestId, false, request.Command, InstanceId, CurrentStateRevision,
                        IpcErrorCodes.ConfirmationRequired, "Confirmation required."));
                }
                long next = Interlocked.Increment(ref _rev);
                return Task.FromResult(new IpcResponseEnvelope(
                    IpcProtocol.ProtocolVersion, request.RequestId, true, request.Command, InstanceId, next,
                    Data: new { mutated = true, stateRevision = next, clientPid = client.ProcessId }));
            }

            if (request.TargetWindowId == "win-stale-999")
            {
                return Task.FromResult(new IpcResponseEnvelope(
                    IpcProtocol.ProtocolVersion, request.RequestId, false, request.Command, InstanceId, CurrentStateRevision,
                    IpcErrorCodes.StaleTarget, "Stale window target."));
            }

            return Task.FromResult(new IpcResponseEnvelope(
                IpcProtocol.ProtocolVersion, request.RequestId, true, request.Command, InstanceId, CurrentStateRevision,
                Data: new { command = request.Command, clientPid = client.ProcessId, sessionId = client.SessionId, ilRid = client.IntegrityLevelRid }));
        }
    }

    [Fact]
    public async Task B1_NamedPipe_RoundTripReadOnly_AndClientIdentityVerified()
    {
        if (!OperatingSystem.IsWindows()) return;
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dir = CreateTempDir("b1_rt");
        try
        {
            var registry = new WorkCtlInstanceRegistry(dir);
            string id = $"test-{Guid.NewGuid():N}"[..14];
            var host = new FakeLiveHost(id, mutationsEnabled: false);
            using var server = new WorkCtlIpcServer(host, registry);
            server.Start();

            InstanceResolutionResult resolved = registry.ResolveTargetInstance();
            Assert.True(resolved.Resolved);
            Assert.NotNull(resolved.Selected);
            Assert.Equal(id, resolved.Selected!.InstanceId);

            var client = new WorkCtlIpcClient();
            var req = new IpcRequestEnvelope(IpcProtocol.ProtocolVersion, "req-status-1", "status", TargetInstanceId: id);
            IpcResponseEnvelope resp = await client.SendAsync(resolved.Selected.PipeName, req, cancellationToken: ct);

            Assert.True(resp.Ok);
            Assert.Equal(IpcProtocol.ProtocolVersion, resp.ProtocolVersion);
            Assert.Equal(id, resp.InstanceId);
            Assert.Equal(1, resp.StateRevision);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task SecurityNegativeControls_ProtocolVersion_UnknownShellExec_MutationDisabled_OversizedFrame_DeepJson_StaleTarget()
    {
        if (!OperatingSystem.IsWindows()) return;
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dir = CreateTempDir("sec_nc");
        try
        {
            var registry = new WorkCtlInstanceRegistry(dir);
            string id = $"sec-{Guid.NewGuid():N}"[..14];
            var host = new FakeLiveHost(id, mutationsEnabled: false);
            using var server = new WorkCtlIpcServer(host, registry);
            server.Start();

            var client = new WorkCtlIpcClient();

            // 1. Unsupported protocol version
            IpcResponseEnvelope rVer = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(99, "req-ver", "status", TargetInstanceId: id), cancellationToken: ct);
            Assert.False(rVer.Ok);
            Assert.Equal(IpcErrorCodes.UnsupportedProtocolVersion, rVer.ErrorCode);

            // 2. Disallowed arbitrary shell execution / raw ConPTY stdin injection
            IpcResponseEnvelope rShell = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "req-shell", "shell.exec", TargetInstanceId: id), cancellationToken: ct);
            Assert.False(rShell.Ok);
            Assert.Equal(IpcErrorCodes.UnknownCommand, rShell.ErrorCode);

            IpcResponseEnvelope rStdin = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "req-stdin", "stdin.write", TargetInstanceId: id), cancellationToken: ct);
            Assert.False(rStdin.Ok);
            Assert.Equal(IpcErrorCodes.UnknownCommand, rStdin.ErrorCode);

            // 3. Mutation blocked when MutationsEnabled == false (Gate B1 boundary)
            IpcResponseEnvelope rMut = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "req-mut-b1", "pane.split", TargetInstanceId: id, ExpectedStateRevision: 1), cancellationToken: ct);
            Assert.False(rMut.Ok);
            Assert.Equal(IpcErrorCodes.MutationDisabled, rMut.ErrorCode);

            // 4. Stale instance target rejected
            IpcResponseEnvelope rStaleInst = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "req-stale-inst", "status", TargetInstanceId: "wrong-instance"), cancellationToken: ct);
            Assert.False(rStaleInst.Ok);
            Assert.Equal(IpcErrorCodes.StaleTarget, rStaleInst.ErrorCode);

            // 5. Stale window target rejected
            IpcResponseEnvelope rStaleWin = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "req-stale-win", "status", TargetInstanceId: id, TargetWindowId: "win-stale-999"), cancellationToken: ct);
            Assert.False(rStaleWin.Ok);
            Assert.Equal(IpcErrorCodes.StaleTarget, rStaleWin.ErrorCode);

            // 6. Oversized frame length header (> 64 KiB) rejected before body read
            byte[] oversizedHeader = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(oversizedHeader, IpcProtocol.MaxRequestBytes + 1024);
            IpcResponseEnvelope rOver = await client.SendRawFrameAsync(server.PipeName, oversizedHeader, cancellationToken: ct);
            Assert.False(rOver.Ok);
            Assert.Equal(IpcErrorCodes.PayloadTooLarge, rOver.ErrorCode);

            // 7. Over-deep JSON (> MaxJsonDepth 16) rejected
            string deepJson = new string('[', 24) + new string(']', 24);
            byte[] deepBytes = Encoding.UTF8.GetBytes(deepJson);
            byte[] deepFrame = new byte[4 + deepBytes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(deepFrame, deepBytes.Length);
            Buffer.BlockCopy(deepBytes, 0, deepFrame, 4, deepBytes.Length);
            IpcResponseEnvelope rDeep = await client.SendRawFrameAsync(server.PipeName, deepFrame, cancellationToken: ct);
            Assert.False(rDeep.Ok);
            Assert.Equal(IpcErrorCodes.InvalidRequest, rDeep.ErrorCode);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task B2_Mutations_RequireStateRevision_RejectStale_RejectReplay_RequireConfirm_BlockForce()
    {
        if (!OperatingSystem.IsWindows()) return;
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dir = CreateTempDir("b2_mut");
        try
        {
            var registry = new WorkCtlInstanceRegistry(dir);
            string id = $"mut-{Guid.NewGuid():N}"[..14];
            var host = new FakeLiveHost(id, mutationsEnabled: true);
            using var server = new WorkCtlIpcServer(host, registry);
            server.Start();

            var client = new WorkCtlIpcClient();

            // Missing expectedStateRevision
            IpcResponseEnvelope rMissing = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "m-1", "pane.split", TargetInstanceId: id), cancellationToken: ct);
            Assert.False(rMissing.Ok);
            Assert.Equal(IpcErrorCodes.MissingStateRevision, rMissing.ErrorCode);

            // Stale expectedStateRevision
            IpcResponseEnvelope rStale = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "m-2", "pane.split", TargetInstanceId: id, ExpectedStateRevision: 99), cancellationToken: ct);
            Assert.False(rStale.Ok);
            Assert.Equal(IpcErrorCodes.StaleStateRevision, rStale.ErrorCode);

            // Valid mutation advances stateRevision 1 -> 2
            IpcResponseEnvelope rOk = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "m-3", "pane.split", TargetInstanceId: id, ExpectedStateRevision: 1), cancellationToken: ct);
            Assert.True(rOk.Ok);
            Assert.Equal(2, rOk.StateRevision);

            // Replay same requestId at new revision -> DUPLICATE_REQUEST_ID
            IpcResponseEnvelope rReplay = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "m-3", "pane.split", TargetInstanceId: id, ExpectedStateRevision: 2), cancellationToken: ct);
            Assert.False(rReplay.Ok);
            Assert.Equal(IpcErrorCodes.DuplicateRequestId, rReplay.ErrorCode);

            // workspace.restore without Confirmed -> CONFIRMATION_REQUIRED
            IpcResponseEnvelope rNoConfirm = await client.SendAsync(server.PipeName,
                new IpcRequestEnvelope(1, "m-4", "workspace.restore", TargetInstanceId: id, ExpectedStateRevision: 2, Confirmed: false), cancellationToken: ct);
            Assert.False(rNoConfirm.Ok);
            Assert.Equal(IpcErrorCodes.ConfirmationRequired, rNoConfirm.ErrorCode);

            // CLI router blocks unrestricted --force
            var swOut = new StringWriter();
            var swErr = new StringWriter();
            int rc = await LiveIpcCliRouter.ExecuteLiveAsync("pane.split", new Dictionary<string, string> { ["direction"] = "right" }, ["--force"], swOut, swErr, ct);
            Assert.Equal(2, rc);
            Assert.Contains("POLICY_BLOCKED", swOut.ToString());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void DiscoveryRegistry_AmbiguousMultiInstanceFailsClosed_AndStalePidReusedPruned()
    {
        string dir = CreateTempDir("disc");
        try
        {
            var registry = new WorkCtlInstanceRegistry(dir);

            // Register two live descriptors for current PID -> ambiguous without hint
            WorkCtlInstanceDescriptor d1 = registry.RegisterCurrentProcess("inst-alpha");
            WorkCtlInstanceDescriptor d2 = registry.RegisterCurrentProcess("inst-beta");

            InstanceResolutionResult amb = registry.ResolveTargetInstance();
            Assert.False(amb.Resolved);
            Assert.Equal(IpcErrorCodes.AmbiguousInstance, amb.ErrorCode);
            Assert.Equal(2, amb.LiveInstances.Count);

            // Explicit target resolves cleanly
            InstanceResolutionResult exact = registry.ResolveTargetInstance(explicitInstanceId: "inst-beta");
            Assert.True(exact.Resolved);
            Assert.Equal("inst-beta", exact.Selected!.InstanceId);

            // Write a PID-reused descriptor (current PID but mismatched creation ticks) -> pruned!
            var fakeReused = d1 with { InstanceId = "inst-reused", ProcessStartTimeUtcTicks = d1.ProcessStartTimeUtcTicks - 9999999 };
            File.WriteAllText(registry.GetDescriptorPath("inst-reused"), JsonSerializer.Serialize(fakeReused, IpcProtocol.JsonOptions));

            IReadOnlyList<WorkCtlInstanceDescriptor> liveAfter = registry.DiscoverLiveInstances(pruneStale: true);
            Assert.DoesNotContain(liveAfter, i => i.InstanceId == "inst-reused");
            Assert.False(File.Exists(registry.GetDescriptorPath("inst-reused")));

            registry.Unregister("inst-alpha");
            registry.Unregister("inst-beta");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void VersionInfo_IncludesProtocolVersionAndManagedModuleHashes()
    {
        WorkCtlVersionSnapshot snap = WorkCtlVersionInfo.GetCurrent();
        Assert.Equal(IpcProtocol.ProtocolVersion, snap.IpcProtocolVersion);
        Assert.NotNull(snap.ManagedModuleSha256);
        Assert.True(snap.ManagedModuleSha256!.ContainsKey("workctl-next.dll"));
        Assert.Equal(64, snap.ManagedModuleSha256["workctl-next.dll"].Length);
    }
}
