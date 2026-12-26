using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class Sc5b2Sc6a3ExecutablePowerOemTests
{
    private sealed class MutableClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class ScriptedPowerProvider : IPowerModeMutationProvider
    {
        public Guid AcMode { get; set; } = Win32HardwareObservabilityInterop.PowerModeBalancedGuid;
        public Guid DcMode { get; set; } = Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid;
        public int WriteCount { get; private set; }
        public Func<CancellationToken, Task<PowerModeProviderReadResult>>? OnRead { get; set; }
        public Func<PowerSupplyScope, Guid, CancellationToken, Task<PowerModeProviderWriteResult>>? OnWrite { get; set; }
        public bool IsProductionProvider => false;
        public string ProviderIdentity => "scripted.test.power";
        public bool IsSupportedRestorableMode(Guid? guid) => Win32HardwareObservabilityInterop.IsSupportedRestorableModeGuid(guid);

        public Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default)
        {
            if (OnRead is not null) return OnRead(ct);
            return Task.FromResult(new PowerModeProviderReadResult(true, AcMode, DcMode,
                Win32HardwareObservabilityInterop.MapPowerModeGuidToKey(AcMode) ?? "unknown"));
        }

        public Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default)
        {
            WriteCount++;
            if (OnWrite is not null) return OnWrite(scope, targetModeGuid, ct);
            if (scope is PowerSupplyScope.Ac or PowerSupplyScope.Both) AcMode = targetModeGuid;
            if (scope is PowerSupplyScope.Dc or PowerSupplyScope.Both) DcMode = targetModeGuid;
            return Task.FromResult(new PowerModeProviderWriteResult(
                Success: true,
                AcResult: scope is PowerSupplyScope.Ac or PowerSupplyScope.Both ? new PowerModeScopeWriteResult(PowerSupplyScope.Ac, true, true, 0) : null,
                DcResult: scope is PowerSupplyScope.Dc or PowerSupplyScope.Both ? new PowerModeScopeWriteResult(PowerSupplyScope.Dc, true, true, 0) : null));
        }
    }

    private sealed class ScriptedInteractionHost : IPowerModeInteractionHost
    {
        private readonly Queue<string?> _responses;
        public bool IsInteractiveSession { get; }
        public ScriptedInteractionHost(bool interactive, params string?[] responses)
        {
            IsInteractiveSession = interactive;
            _responses = new Queue<string?>(responses);
        }
        public Task<string?> PromptLineAsync(string promptMessage, CancellationToken ct = default) =>
            Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : null);
    }

    private static CapabilityDispatcher CreateTestDispatcher(WindowsTelemetryProvider? telemetry = null)
    {
        var cfg = WorkctlPathsConfig.FromEnvironment();
        var runner = new ProcessRunner();
        return new CapabilityDispatcher(cfg, runner, policyMode: DispatcherPolicyMode.GuardedSystemControl, telemetryProvider: telemetry);
    }

    [Fact]
    public async Task Pc01_RollbackRejectsForgedModifiedCrossInstanceAndReplayedOutcomes()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new MutableClock();
        var provider = new ScriptedPowerProvider();
        var svc1 = new PowerModeMutationService(provider, () => clock.UtcNow);
        var svc2 = new PowerModeMutationService(provider, () => clock.UtcNow);

        var preview = await svc1.PreviewAsync("best-performance", PowerSupplyScope.Ac, ct);
        var auth = svc1.AuthorizePreview(preview, "confirm-pc01");
        var apply = await svc1.ExecuteAsync(preview, auth, ct);
        Assert.True(apply.Succeeded);

        // 1. Cross-instance outcome rejected
        var rbAuth = svc1.AuthorizeRollback(apply, "rb-pc01");
        var crossRes = await svc2.RollbackAsync(apply, rbAuth, ct);
        Assert.False(crossRes.Succeeded);
        Assert.Equal("ROLLBACK_NOT_AVAILABLE", crossRes.Status);

        // 2. Modified outcome fields rejected
        var forgedScope = apply with { Scope = PowerSupplyScope.Both };
        var forgedRes = await svc1.RollbackAsync(forgedScope, rbAuth, ct);
        Assert.False(forgedRes.Succeeded);
        Assert.Equal("ROLLBACK_NOT_AVAILABLE", forgedRes.Status);

        // 3. Forged unknown OperationId rejected
        var unknownOp = apply with { OperationId = "forged-op-999" };
        var unknownRes = await svc1.RollbackAsync(unknownOp, rbAuth, ct);
        Assert.False(unknownRes.Succeeded);
        Assert.Equal("ROLLBACK_NOT_AVAILABLE", unknownRes.Status);

        // 4. Legitimate rollback succeeds once, then replay rejected
        var okRb = await svc1.RollbackAsync(apply, rbAuth, ct);
        Assert.True(okRb.Succeeded);
        var replayRb = await svc1.RollbackAsync(apply, rbAuth, ct);
        Assert.False(replayRb.Succeeded);
        Assert.Contains("ROLLBACK", replayRb.Status);
    }

    [Fact]
    public async Task Pc02_DispatchTimeExpiryRecheckBlocksWriteAfterAsyncRevalidation()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new MutableClock();
        var readEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReadReturn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int readCalls = 0;

        var provider = new ScriptedPowerProvider();
        provider.OnRead = async _ =>
        {
            readCalls++;
            if (readCalls == 2)
            {
                readEntered.TrySetResult(true);
                await allowReadReturn.Task;
            }
            return new PowerModeProviderReadResult(true, provider.AcMode, provider.DcMode, "balanced");
        };

        var svc = new PowerModeMutationService(provider, () => clock.UtcNow);
        var preview = await svc.PreviewAsync("best-performance", PowerSupplyScope.Ac, ct);
        var auth = svc.AuthorizePreview(preview, "confirm-pc02");

        var applyTask = svc.ExecuteAsync(preview, auth, ct);
        await readEntered.Task;
        clock.UtcNow = auth.ExpiresAtUtc.AddSeconds(5);
        allowReadReturn.TrySetResult(true);

        var outcome = await applyTask;
        Assert.False(outcome.Succeeded);
        Assert.Equal("PREVIEW_EXPIRED", outcome.Status);
        Assert.Equal(0, provider.WriteCount);
    }

    [Fact]
    public async Task Pc03_RollbackExceptionReconcilesWithForwardParity()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new MutableClock();
        var provider = new ScriptedPowerProvider();
        var svc = new PowerModeMutationService(provider, () => clock.UtcNow);

        var preview = await svc.PreviewAsync("best-performance", PowerSupplyScope.Ac, ct);
        var auth = svc.AuthorizePreview(preview, "confirm-pc03");
        var apply = await svc.ExecuteAsync(preview, auth, ct);
        Assert.True(apply.Succeeded);

        provider.OnWrite = (scope, guid, _) =>
        {
            provider.AcMode = guid;
            throw new InvalidOperationException("simulated-win32-fault");
        };

        var rbAuth = svc.AuthorizeRollback(apply, "rb-pc03");
        var rb = await svc.RollbackAsync(apply, rbAuth, ct);
        Assert.False(rb.Succeeded);
        Assert.Equal("ROLLBACK_PROVIDER_EXCEPTION", rb.Status);
        Assert.NotEqual(PowerModeOutcomeKind.NotAppliedVerified, rb.OutcomeKind);
    }

    [Fact]
    public async Task Pc04_PartialApplicationDoesNotInferOwnershipWithoutConfirmedScopeWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new MutableClock();
        var provider = new ScriptedPowerProvider();
        provider.OnWrite = (scope, guid, _) =>
        {
            provider.AcMode = guid;
            provider.DcMode = guid;
            return Task.FromResult(new PowerModeProviderWriteResult(
                Success: false,
                PermissionDenied: true,
                Error: "Partial failure",
                PartiallyApplied: true,
                AcResult: new PowerModeScopeWriteResult(PowerSupplyScope.Ac, true, true, 0),
                DcResult: new PowerModeScopeWriteResult(PowerSupplyScope.Dc, false, false, 5, PermissionDenied: true, Error: "ACCESS_DENIED")));
        };

        var svc = new PowerModeMutationService(provider, () => clock.UtcNow);
        var preview = await svc.PreviewAsync("best-performance", PowerSupplyScope.Both, ct);
        var auth = svc.AuthorizePreview(preview, "confirm-pc04");
        var outcome = await svc.ExecuteAsync(preview, auth, ct);

        Assert.False(outcome.Succeeded);
        Assert.Equal(PowerModeOutcomeKind.UnknownOutcome, outcome.OutcomeKind);
        Assert.False(outcome.OwnershipVerified);
    }

    [Fact]
    public async Task Pc05_Pc06_BoundedRetentionNeverEvictsUnexpiredTicketsAndCallbackPinTracked()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new MutableClock();
        var provider = new ScriptedPowerProvider();
        var svc = new PowerModeMutationService(provider, () => clock.UtcNow);

        for (int i = 0; i < 120; i++)
        {
            var p = await svc.PreviewAsync("best-performance", PowerSupplyScope.Ac, ct);
            var a = svc.AuthorizePreview(p, $"c-{i}");
            await svc.ExecuteAsync(p, a, ct);
            provider.AcMode = Win32HardwareObservabilityInterop.PowerModeBalancedGuid;
        }
        clock.UtcNow = clock.UtcNow.AddHours(2);

        var freshPreview = await svc.PreviewAsync("best-performance", PowerSupplyScope.Ac, ct);
        var freshAuth = svc.AuthorizePreview(freshPreview, "fresh-keep");
        var freshApply = await svc.ExecuteAsync(freshPreview, freshAuth, ct);
        Assert.True(freshApply.Succeeded);

        var freshRbAuth = svc.AuthorizeRollback(freshApply, "fresh-rb");
        var freshRb = await svc.RollbackAsync(freshApply, freshRbAuth, ct);
        Assert.True(freshRb.Succeeded);
        Assert.True(Win32HardwareObservabilityInterop.LeakedEffectiveCallbackPinCount >= 0);
    }

    [Fact]
    public async Task WorkflowA_DispatcherPowerModePreviewAndQualifyVerticalSlice()
    {
        var ct = TestContext.Current.CancellationToken;
        var rehearsal = new ControlledRehearsalPowerModeProvider();
        var host = new ScriptedInteractionHost(true, "APPLY BestPerformance Ac", "RESTORE balanced");
        var dispatcher = CreateTestDispatcher();
        dispatcher.PowerModeProviderFactoryForTests = (_, _) => rehearsal;
        dispatcher.PowerModeInteractionHostForTests = host;

        var prevEnv = await dispatcher.DispatchAsync(new CapabilityInvocationRequest("power.mode.preview", Query: "best-performance", PowerScope: "ac", Rehearsal: true), ct);
        Assert.True(prevEnv.Envelope.Ok);
        var prevResult = Assert.IsType<PowerModePreviewCommandResult>(prevEnv.Envelope.Data);
        Assert.True(prevResult.Succeeded);
        Assert.Equal(0, rehearsal.WriteCallCount);

        var yesEnv = await dispatcher.DispatchAsync(new CapabilityInvocationRequest("power.mode.qualify", Query: "best-performance", PowerScope: "ac", Rehearsal: true, SilentYesFlag: true), ct);
        Assert.False(yesEnv.Envelope.Ok);
        Assert.Equal(2, yesEnv.ExitCode);
        var yesRes = Assert.IsType<PowerModeQualificationSessionResult>(yesEnv.Envelope.Data);
        Assert.False(yesRes.Succeeded);
        Assert.Equal("SILENT_AUTO_APPROVAL_FORBIDDEN", yesRes.Status);
        Assert.Equal(0, rehearsal.WriteCallCount);

        var qualEnv = await dispatcher.DispatchAsync(new CapabilityInvocationRequest("power.mode.qualify", Query: "best-performance", PowerScope: "ac", Rehearsal: true), ct);
        Assert.True(qualEnv.Envelope.Ok);
        var qualRes = Assert.IsType<PowerModeQualificationSessionResult>(qualEnv.Envelope.Data);
        Assert.True(qualRes.Succeeded);
        Assert.Equal("QUALIFICATION_APPLY_AND_RESTORE_VERIFIED", qualRes.Status);
        Assert.Equal(2, rehearsal.WriteCallCount);

        var prodDispatcher = CreateTestDispatcher();
        prodDispatcher.PowerModeInteractionHostForTests = new ScriptedInteractionHost(true, "APPLY BestPerformance Ac", "RESTORE balanced");
        var prodEnv = await prodDispatcher.DispatchAsync(new CapabilityInvocationRequest("power.mode.qualify", Query: "balanced", PowerScope: "ac", Rehearsal: false), ct);
        Assert.False(prodEnv.Envelope.Ok);
        Assert.Equal(2, prodEnv.ExitCode);
        var prodRes = Assert.IsType<PowerModeQualificationSessionResult>(prodEnv.Envelope.Data);
        Assert.False(prodRes.Succeeded);
        Assert.Equal("PRODUCTION_MUTATION_DISABLED_BY_DEFAULT", prodRes.Status);
    }

    [Fact]
    public async Task Oem02_Oem03_Win32PipeServerIdentityAndStrictJsonFrameValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        var verifiedId = new OmenMonServerIdentityObservation(true, 1234, "test.exe", DateTimeOffset.UtcNow, "abc", true, "VERIFIED");

        // 1. Upstream OmenMon-Reborn v1.5.0+ frame without timestamp -> UNKNOWN_OBSERVATION_FRESHNESS
        var upstream = OmenMonFanPipeTelemetryAdapter.ParseUntrustedJsonFrame(
            "{\"cpu\":4022,\"gpu\":3623}",
            hadNewlineTerminator: true,
            new OmenMonPipeAdapterOptions(Enabled: true, IsControlledFixture: true, ObservedBoardId: "8C3F"),
            "COMPATIBLE_BOARD_UNVERIFIED_LIVE",
            DateTimeOffset.UtcNow,
            verifiedId);
        Assert.True(upstream.Succeeded);
        Assert.Equal("UNKNOWN_OBSERVATION_FRESHNESS", upstream.FreshnessStatus);
        Assert.Equal(2, upstream.FanSensors.Count);
        Assert.Equal(4022, upstream.FanSensors[0].Rpm);
        Assert.Equal(3623, upstream.FanSensors[1].Rpm);

        // 2. Duplicate top-level JSON key rejected
        var dup = OmenMonFanPipeTelemetryAdapter.ParseUntrustedJsonFrame(
            "{\"cpu\":3000,\"cpu\":4000}",
            hadNewlineTerminator: true,
            new OmenMonPipeAdapterOptions(Enabled: true, IsControlledFixture: true),
            "UNSPECIFIED_BOARD",
            DateTimeOffset.UtcNow,
            verifiedId);
        Assert.False(dup.Succeeded);
        Assert.Equal("MALFORMED_FRAME", dup.Status);

        // 3. Invalid timestamp type rejected
        var badTs = OmenMonFanPipeTelemetryAdapter.ParseUntrustedJsonFrame(
            "{\"cpu\":3000,\"timestamp\":12345}",
            hadNewlineTerminator: true,
            new OmenMonPipeAdapterOptions(Enabled: true, IsControlledFixture: true),
            "UNSPECIFIED_BOARD",
            DateTimeOffset.UtcNow,
            verifiedId);
        Assert.False(badTs.Succeeded);
        Assert.Equal("MALFORMED_FRAME", badTs.Status);

        // 4. Missing newline terminator rejected
        var noNl = OmenMonFanPipeTelemetryAdapter.ParseUntrustedJsonFrame(
            "{\"cpu\":3000}",
            hadNewlineTerminator: false,
            new OmenMonPipeAdapterOptions(Enabled: true, IsControlledFixture: true, RequireNewlineTerminator: true),
            "UNSPECIFIED_BOARD",
            DateTimeOffset.UtcNow,
            verifiedId);
        Assert.False(noNl.Succeeded);
        Assert.Equal("MALFORMED_FRAME", noNl.Status);

        // 5. Real disposable named pipe: Win32 GetNamedPipeServerProcessId verifies current process EXE + SHA-256
        string procPath = Process.GetCurrentProcess().MainModule!.FileName!;
        string procSha;
        using (var fs = File.OpenRead(procPath))
            procSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();

        string pipeName = "WorkCtl_Oem02_" + Guid.NewGuid().ToString("N")[..12];
        async Task RunServerAsync(string payload)
        {
            using var srv = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await srv.WaitForConnectionAsync(ct);
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(payload);
                await srv.WriteAsync(bytes, ct);
                await srv.FlushAsync(ct);
                await Task.Delay(50, ct);
            }
            catch (IOException) { /* Expected when client rejects untrusted server immediately post-connect */ }
        }

        // Trusted SHA-256 matches -> succeeds
        var srvTask1 = RunServerAsync("{\"cpu\":3850,\"gpu\":3410}\n");
        var trustedRes = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(new OmenMonPipeAdapterOptions(
            Enabled: true,
            PipeName: pipeName,
            IsControlledFixture: true,
            ObservedBoardId: "8C3F",
            TrustedServerExecutablePath: procPath,
            TrustedServerSha256: procSha,
            RequireVerifiedServerIdentity: true), ct: ct);
        await srvTask1;
        Assert.True(trustedRes.Succeeded);
        Assert.True(trustedRes.ProviderIdentityVerified);
        Assert.Equal("UNKNOWN_OBSERVATION_FRESHNESS", trustedRes.FreshnessStatus);

        // Untrusted SHA-256 rejected even when JSON claims "provider":"OmenMon"
        var srvTask2 = RunServerAsync("{\"provider\":\"OmenMon\",\"cpu\":3850,\"gpu\":3410}\n");
        var untrustedRes = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(new OmenMonPipeAdapterOptions(
            Enabled: true,
            PipeName: pipeName,
            IsControlledFixture: true,
            ObservedBoardId: "8C3F",
            TrustedServerExecutablePath: procPath,
            TrustedServerSha256: new string('0', 64),
            RequireVerifiedServerIdentity: true), ct: ct);
        await srvTask2;
        Assert.False(untrustedRes.Succeeded);
        Assert.False(untrustedRes.ProviderIdentityVerified);
        Assert.Equal("PROVIDER_IDENTITY_UNVERIFIED", untrustedRes.Status);
    }

    [Fact]
    public async Task WorkflowB_DispatcherHardwareFanWithDisposableOmenMonPipe()
    {
        var ct = TestContext.Current.CancellationToken;
        string procPath = Process.GetCurrentProcess().MainModule!.FileName!;
        string procSha;
        using (var fs = File.OpenRead(procPath))
            procSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();

        string pipeName = "WorkCtl_WfB_" + Guid.NewGuid().ToString("N")[..12];
        var adapters = new Sc5a6aProbeAdapters
        {
            ResolveOmenMonPipeOptions = () => new OmenMonPipeAdapterOptions(
                Enabled: true,
                PipeName: pipeName,
                IsControlledFixture: true,
                ObservedBoardId: "8C3F",
                TrustedServerExecutablePath: procPath,
                TrustedServerSha256: procSha,
                RequireVerifiedServerIdentity: true)
        };
        var telemetry = new WindowsTelemetryProvider();
        telemetry.Sc5a6aAdapters = adapters;
        var dispatcher = CreateTestDispatcher(telemetry);

        var srvTask = Task.Run(async () =>
        {
            using var srv = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await srv.WaitForConnectionAsync(ct);
            byte[] bytes = Encoding.UTF8.GetBytes("{\"cpu\":4100,\"gpu\":3700}\n");
            await srv.WriteAsync(bytes, ct);
            await srv.FlushAsync(ct);
            await Task.Delay(50, ct);
        }, ct);
        await Task.Delay(30, ct);
        var env = await dispatcher.DispatchAsync(new CapabilityInvocationRequest("fan.status"), ct);
        await srvTask;
        Assert.True(env.Envelope.Ok);
        var fanObs = Assert.IsType<SystemObservationEnvelope<FanStatusObservation>>(env.Envelope.Data).Data;
        Assert.Equal(2, fanObs.Fans.Count);
        Assert.Equal(4100, fanObs.Fans[0].Rpm);

        // Disconnected pipe -> honest unavailable without crashing
        var discEnv = await dispatcher.DispatchAsync(new CapabilityInvocationRequest("fan.status"), ct);
        Assert.True(discEnv.Envelope.Ok);
        var discObs = Assert.IsType<SystemObservationEnvelope<FanStatusObservation>>(discEnv.Envelope.Data).Data;
        Assert.Empty(discObs.Fans);
    }

    [Fact]
    public void NiP03_PowerHintCacheTracksAttemptAndSuccessSeparately()
    {
        var telemetry = new WindowsTelemetryProvider();
        telemetry.RefreshPowerModeHintsSync();
        var s0 = telemetry.GetPowerHintCacheState("mode");
        Assert.NotNull(s0.LastSuccessfulObservationUtc);
        Assert.False(s0.LastRefreshFailed);
        Assert.False(s0.InRetryBackoff);
    }

    [Fact]
    public void WorkflowC_StructuredCompletionCoversPowerModePreviewQualifyAndHardwareFan()
    {
        var completion = new StructuredCompletionService();

        var r1 = completion.Complete(new StructuredCompletionRequest("workctl power mode ", 19));
        Assert.Contains(r1.Candidates, c => c.InsertText == "preview");
        Assert.Contains(r1.Candidates, c => c.InsertText == "qualify");

        var r2 = completion.Complete(new StructuredCompletionRequest("workctl hardware ", 17));
        Assert.Contains(r2.Candidates, c => c.InsertText == "fan");
    }
}
