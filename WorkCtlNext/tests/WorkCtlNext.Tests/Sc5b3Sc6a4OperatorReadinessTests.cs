using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class Sc5b3Sc6a4OperatorReadinessTests
{
    private sealed class ScriptedHost : IPowerModeInteractionHost
    {
        private readonly Queue<Func<CancellationToken, Task<string?>>> _steps = new();
        public bool IsInteractiveSession { get; init; } = true;
        public ScriptedHost(params Func<CancellationToken, Task<string?>>[] steps)
        {
            foreach (var s in steps) _steps.Enqueue(s);
        }
        public Task<string?> PromptLineAsync(string promptMessage, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (_steps.Count == 0) return Task.FromResult<string?>(null);
            return _steps.Dequeue()(ct);
        }
    }

    private sealed class ControlledLiveSimProvider : IPowerModeMutationProvider
    {
        public Guid Ac { get; set; } = Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid;
        public Guid Dc { get; set; } = Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid;
        public bool IsProductionProvider { get; init; } = true;
        public string ProviderIdentity => "controlled.live_admission_sim";
        public int WriteCalls { get; private set; }
        public Func<PowerSupplyScope, Guid, CancellationToken, Task<PowerModeProviderWriteResult>>? OnWrite { get; set; }

        public bool IsSupportedRestorableMode(Guid? guid) => Win32HardwareObservabilityInterop.IsSupportedRestorableModeGuid(guid);

        public Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new PowerModeProviderReadResult(true, Ac, Dc, Win32HardwareObservabilityInterop.MapPowerModeGuidToDisplayName(Ac)));
        }

        public async Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            WriteCalls++;
            if (OnWrite is not null) return await OnWrite(scope, targetModeGuid, ct).ConfigureAwait(false);
            if (scope is PowerSupplyScope.Ac or PowerSupplyScope.Both) Ac = targetModeGuid;
            if (scope is PowerSupplyScope.Dc or PowerSupplyScope.Both) Dc = targetModeGuid;
            return new PowerModeProviderWriteResult(true,
                AcResult: scope is PowerSupplyScope.Ac or PowerSupplyScope.Both ? new PowerModeScopeWriteResult(PowerSupplyScope.Ac, true, true, 0) : null,
                DcResult: scope is PowerSupplyScope.Dc or PowerSupplyScope.Both ? new PowerModeScopeWriteResult(PowerSupplyScope.Dc, true, true, 0) : null);
        }
    }

    private static (AgentCli Cli, CapabilityDispatcher Dispatcher, StringWriter Out, StringWriter Err) BuildCli(WindowsTelemetryProvider? telemetry = null)
    {
        var cfg = WorkctlPathsConfig.FromEnvironment();
        var disp = new CapabilityDispatcher(cfg, new ProcessRunner(), policyMode: DispatcherPolicyMode.GuardedSystemControl, telemetryProvider: telemetry);
        var swOut = new StringWriter();
        var swErr = new StringWriter();
        var cli = new AgentCli(disp, swOut, swErr);
        return (cli, disp, swOut, swErr);
    }

    [Fact]
    public async Task PW_01_And_PW_05_LiveAdmission_DefaultBlocked_ExplicitFlagAdmitsAcOnly_And_ChecksExitCodes()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Shipped default: blocked with exit code 2, ok=false, 0 native writes
        var (cli1, disp1, out1, _) = BuildCli();
        var sim1 = new ControlledLiveSimProvider();
        bool sawAdmit1 = false;
        disp1.PowerModeProviderFactoryForTests = (_, admit) => { sawAdmit1 = admit; return sim1; };
        disp1.PowerModeInteractionHostForTests = new ScriptedHost();
        int exit1 = await cli1.ExecuteAsync(["power", "mode", "qualify", "balanced", "--ac", "--json"], ct);
        Assert.Equal(2, exit1);
        Assert.False(sawAdmit1);
        Assert.Equal(0, sim1.WriteCalls);
        using (JsonDocument doc = JsonDocument.Parse(out1.ToString()))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("PRODUCTION_MUTATION_DISABLED_BY_DEFAULT", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // 2. Explicit --admit-live-ac-qualification on AC scope: reaches admission gate, applies + verifies + restores + verifies, exit 0
        var (cli2, disp2, out2, _) = BuildCli();
        var sim2 = new ControlledLiveSimProvider();
        bool sawAdmit2 = false;
        disp2.PowerModeProviderFactoryForTests = (_, admit) => { sawAdmit2 = admit; return sim2; };
        disp2.PowerAcOnlineCheckForTests = () => true;
        disp2.PowerModeInteractionHostForTests = new ScriptedHost(
            _ => Task.FromResult<string?>("APPLY Balanced Ac"),
            _ => Task.FromResult<string?>("RESTORE best-efficiency"));
        int exit2 = await cli2.ExecuteAsync(["power", "mode", "qualify", "balanced", "--ac", "--admit-live-ac-qualification", "--json"], ct);
        Assert.Equal(0, exit2);
        Assert.True(sawAdmit2);
        Assert.Equal(2, sim2.WriteCalls);
        Assert.Equal(Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid, sim2.Ac);
        using (JsonDocument doc = JsonDocument.Parse(out2.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal("QUALIFICATION_APPLY_AND_RESTORE_VERIFIED", data.GetProperty("status").GetString());
            Assert.True(data.GetProperty("restorationAttempted").GetBoolean());
            Assert.True(data.GetProperty("restorationVerified").GetBoolean());
        }

        // 3. AC disconnected before dispatch -> AC_SUPPLY_DISCONNECTED, exit 2, 0 writes
        var (cli3, disp3, out3, _) = BuildCli();
        var sim3 = new ControlledLiveSimProvider();
        disp3.PowerModeProviderFactoryForTests = (_, _) => sim3;
        disp3.PowerAcOnlineCheckForTests = () => false;
        disp3.PowerModeInteractionHostForTests = new ScriptedHost(_ => Task.FromResult<string?>("APPLY Balanced Ac"));
        int exit3 = await cli3.ExecuteAsync(["power", "mode", "qualify", "balanced", "--ac", "--admit-live-ac-qualification", "--json"], ct);
        Assert.Equal(2, exit3);
        Assert.Equal(0, sim3.WriteCalls);
        Assert.Contains("AC_SUPPLY_DISCONNECTED", out3.ToString());

        // 4. Both scope with --admit-live-ac-qualification -> blocked, exit 2, 0 writes
        var (cli4, disp4, out4, _) = BuildCli();
        var sim4 = new ControlledLiveSimProvider();
        disp4.PowerModeProviderFactoryForTests = (_, _) => sim4;
        disp4.PowerAcOnlineCheckForTests = () => true;
        disp4.PowerModeInteractionHostForTests = new ScriptedHost();
        int exit4 = await cli4.ExecuteAsync(["power", "mode", "qualify", "balanced", "--both", "--admit-live-ac-qualification", "--json"], ct);
        Assert.Equal(2, exit4);
        Assert.Equal(0, sim4.WriteCalls);
    }

    [Fact]
    public async Task PW_02_TerminalRollbackOwnership_ReplayAfterRollbackExpiry_ZeroAdditionalWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        DateTimeOffset now = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var provider = new ControlledLiveSimProvider { IsProductionProvider = false };
        var svc = new PowerModeMutationService(provider, utcNow: () => now, previewTtl: TimeSpan.FromMinutes(10));

        // 1. Apply mode
        var preview = await svc.PreviewAsync("balanced", PowerSupplyScope.Ac, ct);
        var ticket = svc.AuthorizePreview(preview, "op:apply");
        var applied = await svc.ExecuteAsync(preview, ticket, ct);
        Assert.True(applied.Succeeded);
        Assert.Equal(1, provider.WriteCalls);

        // 2. Authorize rollback with short 30s TTL and execute rollback
        var rbAuth = svc.AuthorizeRollback(applied, "op:restore", ttl: TimeSpan.FromSeconds(30));
        var rbOut = await svc.RollbackAsync(applied, rbAuth, ct);
        Assert.True(rbOut.Succeeded);
        Assert.Equal(2, provider.WriteCalls);

        // 3. Advance clock beyond rollback ticket expiry (60s) while 10-minute authoritative window is still valid
        now = now.AddSeconds(60);

        // 4. Simulate external actor selecting the previously applied mode again
        provider.Ac = Win32HardwareObservabilityInterop.PowerModeBalancedGuid;

        // 5. Attempt new rollback authorization -> MUST throw (terminal consumption)
        Assert.Throws<InvalidOperationException>(() => svc.AuthorizeRollback(applied, "op:replay"));

        // 6. Attempt direct RollbackAsync with old ticket -> MUST fail with 0 additional writes
        var replay = await svc.RollbackAsync(applied, rbAuth, ct);
        Assert.False(replay.Succeeded);
        Assert.Equal(2, provider.WriteCalls);

        // 7. Failed rollback also permanently consumes rollback ownership (no automatic retry)
        var provider2 = new ControlledLiveSimProvider { IsProductionProvider = false };
        var svc2 = new PowerModeMutationService(provider2, utcNow: () => now, previewTtl: TimeSpan.FromMinutes(10));
        var p2 = await svc2.PreviewAsync("balanced", PowerSupplyScope.Ac, ct);
        var a2 = await svc2.ExecuteAsync(p2, svc2.AuthorizePreview(p2, "op:apply2"), ct);
        provider2.OnWrite = (_, _, _) => Task.FromResult(new PowerModeProviderWriteResult(false, Error: "simulated_native_fail"));
        var rb2Auth = svc2.AuthorizeRollback(a2, "op:rb2", ttl: TimeSpan.FromSeconds(30));
        var rb2 = await svc2.RollbackAsync(a2, rb2Auth, ct);
        Assert.False(rb2.Succeeded);
        now = now.AddSeconds(60);
        Assert.Throws<InvalidOperationException>(() => svc2.AuthorizeRollback(a2, "op:rb2_retry"));
    }

    [Fact]
    public async Task PW_03_StrictScopeParsing_ConflictingAndInvalidScopesRejectedViaAgentCli()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (string[] args in new[]
        {
            new[] { "power", "mode", "preview", "balanced", "--ac", "--dc", "--json" },
            new[] { "power", "mode", "preview", "balanced", "--ac", "--both", "--json" },
            new[] { "power", "mode", "qualify", "balanced", "--dc", "--both", "--rehearsal", "--json" },
            new[] { "power", "mode", "preview", "balanced", "--scope", "turbo", "--json" }
        })
        {
            var (cli, _, swOut, _) = BuildCli();
            int exit = await cli.ExecuteAsync(args, ct);
            Assert.Equal(2, exit);
            using JsonDocument doc = JsonDocument.Parse(swOut.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Omitted scope defaults cleanly to AC for read-only preview
        var (cliOk, dispOk, outOk, _) = BuildCli();
        dispOk.PowerModeProviderFactoryForTests = (_, _) => new ControlledRehearsalPowerModeProvider();
        int okExit = await cliOk.ExecuteAsync(["power", "mode", "preview", "best-performance", "--rehearsal", "--json"], ct);
        Assert.Equal(0, okExit);
        using JsonDocument okDoc = JsonDocument.Parse(outOk.ToString());
        Assert.True(okDoc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task PW_04_InteractiveCancellation_And_PostApplyInterruptionRecovery()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Cancellation during apply confirmation -> 0 writes, non-zero exit
        var (cli1, disp1, out1, _) = BuildCli();
        var sim1 = new ControlledRehearsalPowerModeProvider();
        disp1.PowerModeProviderFactoryForTests = (_, _) => sim1;
        disp1.PowerModeInteractionHostForTests = new ScriptedHost(_ => Task.FromException<string?>(new OperationCanceledException()));
        int exit1 = await cli1.ExecuteAsync(["power", "mode", "qualify", "best-performance", "--ac", "--rehearsal", "--json"], ct);
        Assert.Equal(1, exit1);
        Assert.Equal(0, sim1.WriteCallCount);
        Assert.Contains("CANCELLED_DURING_APPLY_CONFIRMATION", out1.ToString());

        // 2. Cancellation while awaiting restore -> preserves ApplyOutcome, RestorationAttempted=false, safe recovery instructions
        var (cli2, disp2, out2, _) = BuildCli();
        var sim2 = new ControlledRehearsalPowerModeProvider();
        disp2.PowerModeProviderFactoryForTests = (_, _) => sim2;
        disp2.PowerModeInteractionHostForTests = new ScriptedHost(
            _ => Task.FromResult<string?>("APPLY BestPerformance Ac"),
            _ => Task.FromException<string?>(new OperationCanceledException()));
        int exit2 = await cli2.ExecuteAsync(["power", "mode", "qualify", "best-performance", "--ac", "--rehearsal", "--json"], ct);
        Assert.Equal(1, exit2);
        Assert.Equal(1, sim2.WriteCallCount);
        using JsonDocument doc2 = JsonDocument.Parse(out2.ToString());
        Assert.False(doc2.RootElement.GetProperty("ok").GetBoolean());
        var data2 = doc2.RootElement.GetProperty("data");
        Assert.Equal("CANCELLED_AWAITING_RESTORE", data2.GetProperty("status").GetString());
        Assert.False(data2.GetProperty("restorationAttempted").GetBoolean());
        Assert.False(data2.GetProperty("restorationVerified").GetBoolean());
        Assert.Contains("Restoration was NOT attempted", data2.GetProperty("recoveryInstructions").GetString());
    }

    [Fact]
    public async Task OEM_05_06_07_08_09_TrustedIdentity_PipeValidation_FutureTimestamp_Cancellation_And_Coexistence()
    {
        var ct = TestContext.Current.CancellationToken;

        // OEM-06: Strict pipe name validation before construction
        foreach (string badName in new[] { "", "  ", "..\\evil", "sub\\pipe", "a/b", "host:pipe" })
        {
            var r = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(
                new OmenMonPipeAdapterOptions(Enabled: true, PipeName: badName, ObservedBoardId: "8C3F", IsControlledFixture: true), ct: ct);
            Assert.False(r.Succeeded);
            Assert.Equal("INVALID_PIPE_NAME", r.Status);
        }

        // OEM-07: Future timestamp beyond 5s skew rejected; upstream timestamp-free frame accepted with UNKNOWN_OBSERVATION_FRESHNESS
        DateTimeOffset now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var opts = new OmenMonPipeAdapterOptions(Enabled: true, ObservedBoardId: "8C3F", IsControlledFixture: true, MaxFutureClockSkewSeconds: 5.0);
        var futureRes = OmenMonFanPipeTelemetryAdapter.ParseUntrustedJsonFrame(
            "{\"cpu\":3200,\"gpu\":2900,\"timestamp_utc\":\"2026-12-26T12:00:30Z\"}", true, opts, "DOCUMENTED_BOARD_MATCH", now);
        Assert.False(futureRes.Succeeded);
        Assert.Equal("FUTURE_TIMESTAMP_REJECTED", futureRes.Status);
        Assert.Equal("IMPLAUSIBLE_FUTURE_OBSERVATION", futureRes.FreshnessStatus);

        var upstreamRes = OmenMonFanPipeTelemetryAdapter.ParseUntrustedJsonFrame(
            "{\"cpu\":4022,\"gpu\":3623}", true, opts, "DOCUMENTED_BOARD_MATCH", now);
        Assert.True(upstreamRes.Succeeded);
        Assert.Equal("UNKNOWN_OBSERVATION_FRESHNESS", upstreamRes.FreshnessStatus);
        Assert.Equal(2, upstreamRes.FanSensors.Count);

        // OEM-05 & Workflow B via actual workctl hardware fan --json:
        string hostExe = Process.GetCurrentProcess().MainModule!.FileName!;
        string hostSha;
        using (FileStream fs = File.OpenRead(hostExe))
            hostSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();

        // Path-only trust MUST be rejected
        string pipePathOnly = $"WorkCtl_SC6A4_PathOnly_{Guid.NewGuid():N}";
        using (var srvCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        using (var srv = new NamedPipeServerStream(pipePathOnly, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        {
            var srvTask = Task.Run(async () =>
            {
                try
                {
                    await srv.WaitForConnectionAsync(srvCts.Token);
                    byte[] b = Encoding.UTF8.GetBytes("{\"cpu\":3500,\"gpu\":3100}\n");
                    await srv.WriteAsync(b, srvCts.Token);
                    await srv.FlushAsync(srvCts.Token);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            }, srvCts.Token);
            var pathOnlyRes = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(
                new OmenMonPipeAdapterOptions(Enabled: true, PipeName: pipePathOnly, ObservedBoardId: "8C3F", IsControlledFixture: false,
                    TrustedServerExecutablePath: hostExe, TrustedServerSha256: null, RequireVerifiedServerIdentity: true), ct: ct);
            Assert.False(pathOnlyRes.Succeeded);
            Assert.Equal("PROVIDER_IDENTITY_UNVERIFIED", pathOnlyRes.Status);
            Assert.Equal("PATH_ONLY_TRUST_REJECTED_SHA256_REQUIRED", pathOnlyRes.ServerIdentity?.TrustStatus);
            srvCts.Cancel();
            await srvTask;
        }

        // Full canonical workctl hardware fan --json with BOTH path + SHA-256 + OEM-09 coexistence check
        string pipeValid = $"WorkCtl_SC6A4_Valid_{Guid.NewGuid():N}";
        using (var srv = new NamedPipeServerStream(pipeValid, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        {
            var srvTask = Task.Run(async () =>
            {
                await srv.WaitForConnectionAsync(ct);
                byte[] b = Encoding.UTF8.GetBytes("{\"cpu\":4022,\"gpu\":3623}\n");
                await srv.WriteAsync(b, ct);
                await srv.FlushAsync(ct);
            }, ct);

            var telemetry = new WindowsTelemetryProvider();
            telemetry.Sc5a6aAdapters = new Sc5a6aProbeAdapters
            {
                InspectServiceState = name => name == "HPOmenCap" ? new Sc5a6aServiceQueryResult(true, "Running", "Automatic", "OK") : new Sc5a6aServiceQueryResult(false, null, null, "NOT_FOUND"),
                ResolveOmenMonPipeOptions = () => new OmenMonPipeAdapterOptions(
                    Enabled: true, PipeName: pipeValid, ObservedBoardId: "8C3F", IsControlledFixture: true,
                    TrustedServerExecutablePath: hostExe, TrustedServerSha256: hostSha, RequireVerifiedServerIdentity: true)
            };
            var (cli, _, swOut, _) = BuildCli(telemetry);

            int fanExit = await cli.ExecuteAsync(["hardware", "fan", "--json"], ct);
            Assert.Equal(0, fanExit);
            await srvTask;

            using JsonDocument fanDoc = JsonDocument.Parse(swOut.ToString());
            Assert.True(fanDoc.RootElement.GetProperty("ok").GetBoolean());
            var data = fanDoc.RootElement.GetProperty("data").GetProperty("data");
            Assert.Equal("CONTROLLED_FIXTURE", fanDoc.RootElement.GetProperty("data").GetProperty("provenance").GetString());
            Assert.Equal(2, data.GetProperty("observedSensorCount").GetInt32());
            Assert.Equal(0, data.GetProperty("actualLiveHardwareSensorCount").GetInt32());
            Assert.Equal(0, data.GetProperty("liveReadableFanCount").GetInt32());
            Assert.True(data.GetProperty("isControlledFixture").GetBoolean());
            Assert.True(data.GetProperty("hpOmenCapRunning").GetBoolean());
            Assert.False(data.GetProperty("omenMonConflictDetected").GetBoolean());
            Assert.Equal("POTENTIAL_COEXISTENCE_CONCERN", data.GetProperty("coexistenceStatus").GetString());
        }

        // OEM-08: Cancellation propagated through CapabilityDispatcher -> GetFanStatusAsync
        var cancelTel = new WindowsTelemetryProvider();
        cancelTel.Sc5a6aAdapters = new Sc5a6aProbeAdapters
        {
            ResolveOmenMonPipeOptions = () => new OmenMonPipeAdapterOptions(
                Enabled: true, PipeName: $"WorkCtl_SC6A4_NoServer_{Guid.NewGuid():N}", ObservedBoardId: "8C3F", IsControlledFixture: true, ConnectTimeoutMs: 4000)
        };
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelEnv = await cancelTel.GetFanStatusAsync(cts.Token);
        Assert.Equal(0, cancelEnv.Data.LiveReadableFanCount);
        Assert.Contains(cancelEnv.DegradedReasons, r => r.Contains("CANCELLED", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WorkflowC_NativeIntelligence_ExposesPowerQualifyAdmissionAndFan()
    {
        var completer = new StructuredCompletionService();
        var flagRes = completer.Complete(new StructuredCompletionRequest("workctl power mode qualify --", 29));
        Assert.Contains(flagRes.Candidates, c => c.InsertText == "--admit-live-ac-qualification");
        var fanRes = completer.Complete(new StructuredCompletionRequest("workctl hardware ", 17));
        Assert.Contains(fanRes.Candidates, c => c.InsertText == "fan");
    }
}
