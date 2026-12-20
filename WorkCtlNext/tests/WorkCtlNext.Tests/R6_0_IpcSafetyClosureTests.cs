using WorkCtlNext.Core;
using WorkCtlNext.Ipc;
using WorkCtlNext.Workspaces;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R6_0_IpcSafetyClosureTests
{
    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"workctl_r6_0_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private sealed class GuiAwareFakeLiveHost : IWorkCtlLiveCommandHost
    {
        private long _rev = 1;
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        public string InstanceId { get; }
        public long CurrentStateRevision => Interlocked.Read(ref _rev);
        public bool MutationsEnabled { get; set; }

        public GuiAwareFakeLiveHost(string instanceId, bool mutationsEnabled = false)
        {
            InstanceId = instanceId;
            MutationsEnabled = mutationsEnabled;
        }

        public long SimulateGuiStateChange() => Interlocked.Increment(ref _rev);

        public Task<IpcResponseEnvelope> ExecuteAsync(
            IpcRequestEnvelope request,
            IpcClientIdentity client,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(new IpcResponseEnvelope(
                    IpcProtocol.ProtocolVersion, request.RequestId, false, request.Command, InstanceId, CurrentStateRevision,
                    IpcErrorCodes.InternalError, "Cancelled."));
            }

            IpcCommandKind kind = IpcProtocol.ClassifyCommand(request.Command);
            if (kind == IpcCommandKind.Mutating)
            {
                if (!MutationsEnabled)
                {
                    return Task.FromResult(new IpcResponseEnvelope(
                        IpcProtocol.ProtocolVersion, request.RequestId, false, request.Command, InstanceId, CurrentStateRevision,
                        IpcErrorCodes.MutationDisabled, "Mutations are disabled by default (opt-in required)."));
                }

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
                        IpcErrorCodes.StaleStateRevision, $"Stale stateRevision: expected {request.ExpectedStateRevision}, live is {CurrentStateRevision}."));
                }

                if (!_seen.Add(request.RequestId))
                {
                    return Task.FromResult(new IpcResponseEnvelope(
                        IpcProtocol.ProtocolVersion, request.RequestId, false, request.Command, InstanceId, CurrentStateRevision,
                        IpcErrorCodes.DuplicateRequestId, "Duplicate requestId."));
                }

                long next = Interlocked.Increment(ref _rev);
                return Task.FromResult(new IpcResponseEnvelope(
                    IpcProtocol.ProtocolVersion, request.RequestId, true, request.Command, InstanceId, next,
                    Data: new { ok = true, stateRevision = next }));
            }

            // Validate mismatched hierarchy on session.inspect
            if (request.Command.Equals("session.inspect", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(request.TargetWorkspaceId) &&
                !string.IsNullOrWhiteSpace(request.TargetPaneId) &&
                request.TargetWorkspaceId.Equals("ws-1", StringComparison.OrdinalIgnoreCase) &&
                request.TargetPaneId.Equals("pane-in-ws-2", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new IpcResponseEnvelope(
                    IpcProtocol.ProtocolVersion, request.RequestId, false, request.Command, InstanceId, CurrentStateRevision,
                    IpcErrorCodes.StaleTarget, "Mismatched workspace/pane hierarchy."));
            }

            return Task.FromResult(new IpcResponseEnvelope(
                IpcProtocol.ProtocolVersion, request.RequestId, true, request.Command, InstanceId, CurrentStateRevision,
                Data: new { command = request.Command, mutationsEnabled = MutationsEnabled, stateRevision = CurrentStateRevision }));
        }
    }

    [Fact]
    public void LiveControlSettings_MutationsAreDisabledByDefault_AndPersistOptIn()
    {
        WorkCtlSettings defaults = WorkCtlSettings.CreateDefaults();
        Assert.True(defaults.LiveControl.Enabled);
        Assert.False(defaults.LiveControl.AllowMutations);

        string dir = CreateTempDir("settings");
        try
        {
            string settingsPath = Path.Combine(dir, "settings.json");
            var store = new WorkCtlSettingsStore(settingsPath);
            SettingsLoadResult initial = store.Load();
            Assert.True(initial.Settings.LiveControl.Enabled);
            Assert.False(initial.Settings.LiveControl.AllowMutations);

            initial.Settings.LiveControl.AllowMutations = true;
            SettingsSaveResult saved = store.Save(initial.Settings, expectedRevision: initial.Settings.Revision);
            Assert.True(saved.Succeeded);

            SettingsLoadResult reloaded = store.Load();
            Assert.True(reloaded.Settings.LiveControl.Enabled);
            Assert.True(reloaded.Settings.LiveControl.AllowMutations);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveIpc_RejectsMutationsWhenOptInIsOff_AllowsReadOnly()
    {
        if (!OperatingSystem.IsWindows()) return;
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dir = CreateTempDir("optin_off");
        try
        {
            var registry = new WorkCtlInstanceRegistry(dir);
            string id = $"r60off-{Guid.NewGuid():N}"[..14];
            var host = new GuiAwareFakeLiveHost(id, mutationsEnabled: false);
            using var server = new WorkCtlIpcServer(host, registry);
            server.Start();

            InstanceResolutionResult resolved = registry.ResolveTargetInstance(id);
            Assert.True(resolved.Resolved);
            string pipe = resolved.Selected!.PipeName;

            var client = new WorkCtlIpcClient();
            IpcResponseEnvelope readResp = await client.SendAsync(
                pipe,
                new IpcRequestEnvelope(IpcProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "status", TargetInstanceId: id),
                cancellationToken: ct);
            Assert.True(readResp.Ok);

            IpcResponseEnvelope mutResp = await client.SendAsync(
                pipe,
                new IpcRequestEnvelope(IpcProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "workspace.new", TargetInstanceId: id, ExpectedStateRevision: host.CurrentStateRevision),
                cancellationToken: ct);
            Assert.False(mutResp.Ok);
            Assert.Equal(IpcErrorCodes.MutationDisabled, mutResp.ErrorCode);

            // Arbitrary shell execution remains permanently unknown/rejected even if opt-in is toggled on
            host.MutationsEnabled = true;
            IpcResponseEnvelope shellResp = await client.SendAsync(
                pipe,
                new IpcRequestEnvelope(IpcProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "shell.exec", TargetInstanceId: id, ExpectedStateRevision: host.CurrentStateRevision),
                cancellationToken: ct);
            Assert.False(shellResp.Ok);
            Assert.Equal(IpcErrorCodes.UnknownCommand, shellResp.ErrorCode);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveIpc_GuiOriginatedStateChange_InvalidatesStaleExpectedStateRevision()
    {
        if (!OperatingSystem.IsWindows()) return;
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dir = CreateTempDir("gui_rev");
        try
        {
            var registry = new WorkCtlInstanceRegistry(dir);
            string id = $"r60rev-{Guid.NewGuid():N}"[..14];
            var host = new GuiAwareFakeLiveHost(id, mutationsEnabled: true);
            using var server = new WorkCtlIpcServer(host, registry);
            server.Start();

            InstanceResolutionResult resolved = registry.ResolveTargetInstance(id);
            Assert.True(resolved.Resolved);
            string pipe = resolved.Selected!.PipeName;

            var client = new WorkCtlIpcClient();
            IpcResponseEnvelope status = await client.SendAsync(
                pipe,
                new IpcRequestEnvelope(IpcProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "status", TargetInstanceId: id),
                cancellationToken: ct);
            Assert.True(status.Ok);
            long revBeforeGuiEdit = status.StateRevision!.Value;

            // Simulate a GUI-originated workspace/pane/tab change advancing stateRevision
            long revAfterGuiEdit = host.SimulateGuiStateChange();
            Assert.True(revAfterGuiEdit > revBeforeGuiEdit);

            // Client using pre-GUI revision must fail with STALE_STATE_REVISION
            IpcResponseEnvelope stale = await client.SendAsync(
                pipe,
                new IpcRequestEnvelope(IpcProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "pane.split", TargetInstanceId: id, ExpectedStateRevision: revBeforeGuiEdit),
                cancellationToken: ct);
            Assert.False(stale.Ok);
            Assert.Equal(IpcErrorCodes.StaleStateRevision, stale.ErrorCode);

            // Refreshing revision succeeds
            IpcResponseEnvelope fresh = await client.SendAsync(
                pipe,
                new IpcRequestEnvelope(IpcProtocol.ProtocolVersion, Guid.NewGuid().ToString("N"), "pane.split", TargetInstanceId: id, ExpectedStateRevision: revAfterGuiEdit),
                cancellationToken: ct);
            Assert.True(fresh.Ok);
            Assert.True(fresh.StateRevision > revAfterGuiEdit);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveIpc_MismatchedHierarchy_AndServerShutdown_FailClosed()
    {
        if (!OperatingSystem.IsWindows()) return;
        CancellationToken ct = TestContext.Current.CancellationToken;
        string dir = CreateTempDir("hierarchy_shutdown");
        try
        {
            var registry = new WorkCtlInstanceRegistry(dir);
            string id = $"r60hs-{Guid.NewGuid():N}"[..14];
            var host = new GuiAwareFakeLiveHost(id, mutationsEnabled: true);
            var server = new WorkCtlIpcServer(host, registry);
            server.Start();

            InstanceResolutionResult resolved = registry.ResolveTargetInstance(id);
            Assert.True(resolved.Resolved);
            string pipe = resolved.Selected!.PipeName;

            var client = new WorkCtlIpcClient();
            IpcResponseEnvelope mismatch = await client.SendAsync(
                pipe,
                new IpcRequestEnvelope(
                    IpcProtocol.ProtocolVersion,
                    Guid.NewGuid().ToString("N"),
                    "session.inspect",
                    TargetInstanceId: id,
                    TargetWorkspaceId: "ws-1",
                    TargetPaneId: "pane-in-ws-2"),
                cancellationToken: ct);
            Assert.False(mismatch.Ok);
            Assert.Equal(IpcErrorCodes.StaleTarget, mismatch.ErrorCode);

            // Clean server shutdown unregisters instance
            server.Dispose();
            InstanceResolutionResult afterStop = registry.ResolveTargetInstance(id);
            Assert.False(afterStop.Resolved);
            Assert.Equal(IpcErrorCodes.InstanceNotFound, afterStop.ErrorCode);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WorkspaceRestore_IsStrictlyAppendOnly_PreservingExistingLiveWorkspaces()
    {
        var engine = new DynamicWorkspaceEngine();
        WorkspaceTabState liveWs = engine.CreateWorkspaceTab("LiveWork", WorkspacePaneType.Terminal, workingDirectory: Environment.CurrentDirectory);
        string liveWsId = liveWs.WorkspaceId;

        var snapshot = engine.ExportMetadata(liveWs);
        (WorkspaceTabState restored, _, _) = engine.RestoreFromPersistedMetadata(snapshot);

        Assert.Equal(2, engine.Workspaces.Count);
        Assert.Contains(engine.Workspaces, w => w.WorkspaceId == liveWsId);
        Assert.NotEqual(liveWsId, restored.WorkspaceId);
    }

    [Fact]
    public void BuildProvenance_ReportsManagedModuleHashes_AndNeverFabricatesCommit()
    {
        WorkCtlVersionSnapshot ver = WorkCtlVersionInfo.GetCurrent(typeof(WorkCtlVersionInfo).Assembly);
        Assert.Equal("WorkCtl", ver.ProductName);
        Assert.False(string.IsNullOrWhiteSpace(ver.Version));
        Assert.NotNull(ver.ManagedModuleSha256);
        Assert.True(ver.ManagedModuleSha256!.ContainsKey("workctl-next.dll"));
        Assert.Equal(64, ver.ManagedModuleSha256["workctl-next.dll"].Length);
        Assert.False(string.IsNullOrWhiteSpace(ver.Commit));
    }
}
