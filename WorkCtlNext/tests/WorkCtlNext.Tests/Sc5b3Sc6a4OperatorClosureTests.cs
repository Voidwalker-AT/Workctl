using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Targeted operator qualification closure tests for OR-01, OR-03, OR-05, OR-06, OR-07,
/// and Section 15 native intelligence risk classification.
/// Zero real workstation mutations, zero elevated privileges, zero external launches.
/// </summary>
public sealed class Sc5b3Sc6a4OperatorClosureTests
{
    private static readonly Guid BalancedGuid = Win32HardwareObservabilityInterop.PowerModeBalancedGuid;
    private static readonly Guid BestPerfGuid = Win32HardwareObservabilityInterop.PowerModeBestPerformanceGuid;
    private static readonly Guid BestEffGuid = Win32HardwareObservabilityInterop.PowerModeBestEfficiencyGuid;

    private sealed class RevalidationToggleProvider : IPowerModeMutationProvider
    {
        private Guid _acMode;
        private Guid _dcMode;
        private int _readCount;
        private readonly Action<int>? _onRead;

        public RevalidationToggleProvider(Guid initialAc, Guid initialDc, bool isProduction, Action<int>? onRead = null)
        {
            _acMode = initialAc;
            _dcMode = initialDc;
            IsProductionProvider = isProduction;
            _onRead = onRead;
        }

        public bool IsProductionProvider { get; }
        public string ProviderIdentity => IsProductionProvider ? "win32.powrprof" : "controlled.rehearsal.power_mode";
        public int WriteCallCount { get; private set; }

        public bool IsSupportedRestorableMode(Guid? guid) =>
            Win32HardwareObservabilityInterop.IsSupportedRestorableModeGuid(guid);

        public Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default)
        {
            _readCount++;
            _onRead?.Invoke(_readCount);
            return Task.FromResult(new PowerModeProviderReadResult(
                true, _acMode, _dcMode, Win32HardwareObservabilityInterop.MapPowerModeGuidToDisplayName(_acMode)));
        }

        public Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default)
        {
            WriteCallCount++;
            if (scope is PowerSupplyScope.Ac or PowerSupplyScope.Both) _acMode = targetModeGuid;
            if (scope is PowerSupplyScope.Dc or PowerSupplyScope.Both) _dcMode = targetModeGuid;
            return Task.FromResult(new PowerModeProviderWriteResult(
                true,
                AcResult: scope is PowerSupplyScope.Ac or PowerSupplyScope.Both ? new PowerModeScopeWriteResult(PowerSupplyScope.Ac, true, true, 0) : null,
                DcResult: scope is PowerSupplyScope.Dc or PowerSupplyScope.Both ? new PowerModeScopeWriteResult(PowerSupplyScope.Dc, true, true, 0) : null));
        }
    }

    private sealed class ScriptedInteractionHost(params string?[] responses) : IPowerModeInteractionHost
    {
        private readonly Queue<string?> _queue = new(responses);
        public bool IsInteractiveSession => true;
        public Task<string?> PromptLineAsync(string promptMessage, CancellationToken ct = default) =>
            Task.FromResult(_queue.Count > 0 ? _queue.Dequeue() : null);
    }

    [Fact]
    public async Task OR01_AcDisconnectsDuringAsyncRevalidation_StopsBeforeNativeDispatchZeroWrites()
    {
        bool acOnline = true;
        // 1st read = PreviewAsync (AC online); 2nd read = ExecuteAsync revalidation -> AC disconnects mid-revalidation!
        var provider = new RevalidationToggleProvider(BalancedGuid, BestEffGuid, isProduction: true, onRead: n =>
        {
            if (n >= 2) acOnline = false;
        });
        var svc = new PowerModeMutationService(provider);
        var host = new ScriptedInteractionHost("APPLY BestPerformance Ac");

        PowerModeQualificationSessionResult res = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            svc, host, "best-performance", PowerSupplyScope.Ac, "AC Online",
            isProductionProvider: true, productionMutationEnabled: true, allowBothScopeProductionMutation: false,
            silentYesFlagPassed: false, ct: TestContext.Current.CancellationToken, isAcOnlineCheck: () => acOnline);

        Assert.False(res.Succeeded);
        Assert.Equal("AC_SUPPLY_DISCONNECTED", res.Status);
        Assert.Equal("LIVE_POWER_MUTATION_PENDING_OPERATOR", res.ProvenanceTag);
        Assert.Equal(0, provider.WriteCallCount);
        Assert.False(res.LiveMutationGateClosed);
    }

    [Fact]
    public async Task OR01_PostApplyAcDisconnect_RestorationOfConfiguredAcModeRemainsPermitted()
    {
        bool acOnline = true;
        var provider = new RevalidationToggleProvider(BalancedGuid, BestEffGuid, isProduction: false);
        var svc = new PowerModeMutationService(provider);
        var preview = await svc.PreviewAsync("best-performance", PowerSupplyScope.Ac, TestContext.Current.CancellationToken);
        var ticket = svc.AuthorizePreview(preview, "interactive:APPLY BestPerformance Ac");
        var apply = await svc.ExecuteAsync(preview, ticket, TestContext.Current.CancellationToken, () => acOnline);
        Assert.True(apply.Succeeded);
        Assert.Equal(1, provider.WriteCallCount);

        // AC disconnects after apply; RollbackAsync must still restore configured AC mode.
        acOnline = false;
        var rbAuth = svc.AuthorizeRollback(apply, "interactive:RESTORE balanced");
        var rb = await svc.RollbackAsync(apply, rbAuth, TestContext.Current.CancellationToken);
        Assert.True(rb.Succeeded);
        Assert.Equal(BalancedGuid, rb.RestoredAcGuid);
        Assert.Equal(2, provider.WriteCallCount);
    }

    [Fact]
    public async Task OR03_NoOpQualification_DistinguishedAndBlockedFromClosingLiveGate()
    {
        // Controlled rehearsal no-op -> NO_OP_VERIFIED, 0 writes, LiveMutationGateClosed=false
        var rehProvider = new ControlledRehearsalPowerModeProvider(initialAc: BalancedGuid, initialDc: BestEffGuid);
        var rehSvc = new PowerModeMutationService(rehProvider);
        var rehHost = new ScriptedInteractionHost();
        var rehRes = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            rehSvc, rehHost, "balanced", PowerSupplyScope.Ac, "AC Online",
            isProductionProvider: false, productionMutationEnabled: false, allowBothScopeProductionMutation: false,
            silentYesFlagPassed: false, ct: TestContext.Current.CancellationToken);

        Assert.True(rehRes.Succeeded);
        Assert.Equal("NO_OP_VERIFIED", rehRes.Status);
        Assert.Equal("NO_OP_VERIFIED", rehRes.QualificationOutcomeKind);
        Assert.False(rehRes.LiveMutationGateClosed);
        Assert.Equal(0, rehProvider.WriteCallCount);

        // Production live no-op -> rejected from closing live mutation gate
        var prodProvider = new RevalidationToggleProvider(BestPerfGuid, BestEffGuid, isProduction: true);
        var prodSvc = new PowerModeMutationService(prodProvider);
        var prodHost = new ScriptedInteractionHost("APPLY BestPerformance Ac");
        var prodRes = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            prodSvc, prodHost, "best-performance", PowerSupplyScope.Ac, "AC Online",
            isProductionProvider: true, productionMutationEnabled: true, allowBothScopeProductionMutation: false,
            silentYesFlagPassed: false, ct: TestContext.Current.CancellationToken, isAcOnlineCheck: () => true);

        Assert.False(prodRes.Succeeded);
        Assert.Equal("NO_OP_NOT_ELIGIBLE_FOR_LIVE_QUALIFICATION", prodRes.Status);
        Assert.Equal("LIVE_POWER_MUTATION_PENDING_OPERATOR", prodRes.ProvenanceTag);
        Assert.Equal("NO_OP_VERIFIED", prodRes.QualificationOutcomeKind);
        Assert.False(prodRes.LiveMutationGateClosed);
        Assert.Equal(0, prodProvider.WriteCallCount);
    }

    [Fact]
    public async Task OR03_AppliedOnlyVsApplyAndRestore_DistinguishedCleanly()
    {
        var p1 = new ControlledRehearsalPowerModeProvider(initialAc: BalancedGuid, initialDc: BestEffGuid);
        var resAppliedOnly = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            new PowerModeMutationService(p1), new ScriptedInteractionHost("APPLY BestPerformance Ac", "nope"),
            "best-performance", PowerSupplyScope.Ac, "AC Online",
            false, false, false, false, TestContext.Current.CancellationToken);
        Assert.False(resAppliedOnly.Succeeded);
        Assert.Equal("OPERATOR_DECLINED_RESTORE", resAppliedOnly.Status);
        Assert.Equal("APPLIED_VERIFIED", resAppliedOnly.QualificationOutcomeKind);
        Assert.False(resAppliedOnly.LiveMutationGateClosed);

        var p2 = new ControlledRehearsalPowerModeProvider(initialAc: BalancedGuid, initialDc: BestEffGuid);
        var resFull = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            new PowerModeMutationService(p2), new ScriptedInteractionHost("APPLY BestPerformance Ac", "RESTORE balanced"),
            "best-performance", PowerSupplyScope.Ac, "AC Online",
            false, false, false, false, TestContext.Current.CancellationToken);
        Assert.True(resFull.Succeeded);
        Assert.Equal("QUALIFICATION_APPLY_AND_RESTORE_VERIFIED", resFull.Status);
        Assert.Equal("APPLY_AND_RESTORE_VERIFIED", resFull.QualificationOutcomeKind);
        Assert.False(resFull.LiveMutationGateClosed); // rehearsal never closes live gate
    }

    [Fact]
    public async Task OR05_ExecutableIdentity_DiscriminatingControls()
    {
        string hostExe = Process.GetCurrentProcess().MainModule!.FileName!;
        string hostSha;
        using (var fs = File.OpenRead(hostExe))
            hostSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        string wrongSha = new string('a', 64);

        async Task<OmenMonPipeTelemetryResult> ProbeWithOptions(OmenMonPipeAdapterOptions opts)
        {
            string pipeName = $"WorkCtl_OR05_{Guid.NewGuid():N}";
            using var server = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var done = new ManualResetEventSlim(false);
            var serverTask = Task.Run(async () =>
            {
                try
                {
                    await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
                    byte[] payload = Encoding.UTF8.GetBytes("{\"cpu\":3000,\"gpu\":2800}\n");
                    await server.WriteAsync(payload, TestContext.Current.CancellationToken);
                    await server.FlushAsync(TestContext.Current.CancellationToken);
                    done.Wait(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                }
                catch { }
                finally { try { server.Disconnect(); } catch { } }
            }, TestContext.Current.CancellationToken);
            try
            {
                return await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(
                    opts with { PipeName = pipeName }, ct: TestContext.Current.CancellationToken);
            }
            finally
            {
                done.Set();
                try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); } catch { }
            }
        }

        // 1. Wrong hash rejected
        var rWrongHash = await ProbeWithOptions(new OmenMonPipeAdapterOptions(
            Enabled: true, ObservedBoardId: "8C3F", IsControlledFixture: true,
            TrustedServerExecutablePath: hostExe, TrustedServerSha256: wrongSha));
        Assert.False(rWrongHash.Succeeded);
        Assert.Equal("PROVIDER_IDENTITY_UNVERIFIED", rWrongHash.Status);
        Assert.Equal("SERVER_EXECUTABLE_SHA256_MISMATCH", rWrongHash.ServerIdentity?.TrustStatus);

        // 2. Path-only trust rejected
        var rPathOnly = await ProbeWithOptions(new OmenMonPipeAdapterOptions(
            Enabled: true, ObservedBoardId: "8C3F", IsControlledFixture: true,
            TrustedServerExecutablePath: hostExe, TrustedServerSha256: null));
        Assert.False(rPathOnly.Succeeded);
        Assert.Equal("PATH_ONLY_TRUST_REJECTED_SHA256_REQUIRED", rPathOnly.ServerIdentity?.TrustStatus);

        // 3. Hash-only trust rejected
        var rHashOnly = await ProbeWithOptions(new OmenMonPipeAdapterOptions(
            Enabled: true, ObservedBoardId: "8C3F", IsControlledFixture: true,
            TrustedServerExecutablePath: null, TrustedServerSha256: hostSha));
        Assert.False(rHashOnly.Succeeded);
        Assert.Equal("HASH_ONLY_TRUST_REJECTED_PATH_REQUIRED", rHashOnly.ServerIdentity?.TrustStatus);

        // 4. Malformed trusted path -> structured INVALID_TRUSTED_SERVER_PATH, no unhandled exception
        var rMalformed = await ProbeWithOptions(new OmenMonPipeAdapterOptions(
            Enabled: true, ObservedBoardId: "8C3F", IsControlledFixture: true,
            TrustedServerExecutablePath: "C:\\invalid\0path\\OmenMon.exe", TrustedServerSha256: hostSha));
        Assert.False(rMalformed.Succeeded);
        Assert.Equal("PROVIDER_IDENTITY_UNVERIFIED", rMalformed.Status);
        Assert.Equal("INVALID_TRUSTED_SERVER_PATH", rMalformed.ServerIdentity?.TrustStatus);

        // 5. Changed executable with preserved length AND mtime detected by fresh bounded SHA-256 (BypassHashCache=true)
        string tmpFile = Path.Combine(Path.GetTempPath(), $"workctl_or05_{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(tmpFile, Encoding.ASCII.GetBytes("ORIGINAL_PAYLOAD_1234567890"), TestContext.Current.CancellationToken);
            var fi1 = new FileInfo(tmpFile);
            DateTime fixedMtime = fi1.LastWriteTimeUtc;
            string h1 = await OmenMonFanPipeTelemetryAdapter.ComputeBoundedSha256Async(tmpFile, fi1.Length, fixedMtime.Ticks, bypassCache: true, TestContext.Current.CancellationToken);

            // Replace content with SAME byte length and restore EXACT same LastWriteTimeUtc
            await File.WriteAllBytesAsync(tmpFile, Encoding.ASCII.GetBytes("TAMPERED_PAYLOAD_1234567890"), TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(tmpFile, fixedMtime);
            var fi2 = new FileInfo(tmpFile);
            Assert.Equal(fi1.Length, fi2.Length);
            Assert.Equal(fixedMtime.Ticks, fi2.LastWriteTimeUtc.Ticks);

            string h2 = await OmenMonFanPipeTelemetryAdapter.ComputeBoundedSha256Async(tmpFile, fi2.Length, fi2.LastWriteTimeUtc.Ticks, bypassCache: true, TestContext.Current.CancellationToken);
            Assert.NotEqual(h1, h2);
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }

    [Fact]
    public async Task OR06_DelayedFrame_LocalReceiptUtcCapturedAfterFrameReceipt()
    {
        string hostExe = Process.GetCurrentProcess().MainModule!.FileName!;
        string hostSha;
        using (var fs = File.OpenRead(hostExe))
            hostSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();

        DateTimeOffset t0 = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset[] ticks = [t0, t0.AddSeconds(1), t0.AddSeconds(2), t0.AddSeconds(20)];
        int idx = 0;
        DateTimeOffset Clock() => ticks[Math.Min(idx++, ticks.Length - 1)];

        // Frame timestamp is t0+18s: 2s before actual receipt (t0+20s), but 18s after request start (t0).
        // Old code (capturing LocalReceiptUtc at t0) would falsely reject this as FUTURE_TIMESTAMP_REJECTED!
        string frameTs = t0.AddSeconds(18).ToString("O");
        string pipeName = $"WorkCtl_OR06_{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var done = new ManualResetEventSlim(false);
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
                byte[] bytes = Encoding.UTF8.GetBytes($"{{\"cpu\":4022,\"gpu\":3623,\"timestamp_utc\":\"{frameTs}\"}}\n");
                await server.WriteAsync(bytes, TestContext.Current.CancellationToken);
                await server.FlushAsync(TestContext.Current.CancellationToken);
                done.Wait(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            }
            catch { }
            finally { try { server.Disconnect(); } catch { } }
        }, TestContext.Current.CancellationToken);

        OmenMonPipeTelemetryResult res;
        try
        {
            res = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(
                new OmenMonPipeAdapterOptions(
                    Enabled: true, PipeName: pipeName, ObservedBoardId: "8C3F", IsControlledFixture: true,
                    TrustedServerExecutablePath: hostExe, TrustedServerSha256: hostSha),
                utcNow: Clock, ct: TestContext.Current.CancellationToken);
        }
        finally
        {
            done.Set();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); } catch { }
        }

        Assert.True(res.Succeeded);
        Assert.Equal("AVAILABLE", res.Status);
        Assert.Equal("FRESH", res.FreshnessStatus);
        Assert.Equal(t0, res.RequestStartedUtc);
        Assert.Equal(t0.AddSeconds(1), res.ConnectedUtc);
        Assert.Equal(t0.AddSeconds(2), res.IdentityVerifiedUtc);
        Assert.Equal(t0.AddSeconds(20), res.LocalReceiptUtc);
        Assert.Equal(2.0, res.ObservationAgeSeconds!.Value, 3);
    }

    [Fact]
    public async Task OR07_ControlledFixture_PreservesStructuredProvenanceAndNeverClaimsLiveProvider()
    {
        string hostExe = Process.GetCurrentProcess().MainModule!.FileName!;
        string hostSha;
        using (var fs = File.OpenRead(hostExe))
            hostSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();

        string pipeName = $"WorkCtl_OR07_{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var done = new ManualResetEventSlim(false);
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
                byte[] bytes = Encoding.UTF8.GetBytes("{\"cpu\":4022,\"gpu\":3623}\n");
                await server.WriteAsync(bytes, TestContext.Current.CancellationToken);
                await server.FlushAsync(TestContext.Current.CancellationToken);
                done.Wait(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            }
            catch { }
            finally { try { server.Disconnect(); } catch { } }
        }, TestContext.Current.CancellationToken);

        var provider = new WindowsTelemetryProvider();
        provider.Sc5a6aAdapters = new Sc5a6aProbeAdapters
        {
            ResolveOmenMonPipeOptions = () => new OmenMonPipeAdapterOptions(
                Enabled: true, PipeName: pipeName, ObservedBoardId: "8C3F", IsControlledFixture: true,
                TrustedServerExecutablePath: hostExe, TrustedServerSha256: hostSha),
            InspectServiceState = _ => new Sc5a6aServiceQueryResult(false, null, null, "NOT_FOUND"),
            InspectLocalOmenMonBinaryReadOnly = () => (false, null, null)
        };

        SystemObservationEnvelope<FanStatusObservation> env;
        try
        {
            env = await provider.GetFanStatusAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            done.Set();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); } catch { }
        }

        Assert.Equal("CONTROLLED_FIXTURE", env.Provenance);
        Assert.NotEqual(SystemObservationProvenance.LiveProvider, env.Provenance);
        Assert.True(env.Data.IsControlledFixture);
        Assert.Equal(2, env.Data.ObservedSensorCount);
        Assert.Equal(0, env.Data.ActualLiveHardwareSensorCount);
        Assert.Equal(0, env.Data.LiveReadableFanCount);
        Assert.Equal("CONTROLLED_FIXTURE_VERIFIED", env.Data.CapabilityStatus);
        Assert.Equal("CONTROLLED_OEM_TELEMETRY_VERIFIED", env.Data.ProviderProvenance);
        Assert.True(env.Data.ProviderIdentityVerified);
        Assert.Equal("SERVER_IDENTITY_VERIFIED", env.Data.ProviderIdentityStatus);
        Assert.Equal("DOCUMENTED_BOARD_MATCH", env.Data.HardwareCompatibilityStatus);
        Assert.Equal("CONTROLLED_FIXTURE_VERIFIED", env.Data.CompatibilityStage);
        Assert.Null(env.Data.ProviderObservationUtc);
        Assert.NotNull(env.Data.LocalReceiptUtc);
        Assert.Equal("UNKNOWN_OBSERVATION_FRESHNESS", env.Data.ObservationFreshness);
    }

    [Fact]
    public void Section15_LiveAdmissionFlag_ClassifiedAsDestructiveAndSuppressedFromGhost()
    {
        var dispatcher = new CapabilityDispatcher(
            new WorkctlPathsConfig(Path.GetTempPath(), "pwsh", "", "", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)),
            new ProcessRunner());

        var res = dispatcher.StructuredCompletion.Complete(
            new StructuredCompletionRequest("workctl power mode qualify --", 29, CompletionShellKind.PowerShell7));
        var admitOpt = Assert.Single(res.Candidates, c => c.InsertText == "--admit-live-ac-qualification");
        Assert.Equal(CommandRiskLevel.Destructive, admitOpt.Risk);
        Assert.True(admitOpt.IsDestructive);

        var ghostRes = dispatcher.StructuredCompletion.Complete(
            new StructuredCompletionRequest("workctl power mode qualify --admit", 34, CompletionShellKind.PowerShell7));
        Assert.Null(ghostRes.InlineGhostSuffix);
    }

    private sealed class FaultInjectingPowerModeProvider : IPowerModeMutationProvider
    {
        private readonly Func<int, PowerModeProviderReadResult> _onRead;
        private readonly Func<PowerSupplyScope, Guid, PowerModeProviderWriteResult> _onWrite;
        private int _readCount;

        public FaultInjectingPowerModeProvider(
            Func<int, PowerModeProviderReadResult> onRead,
            Func<PowerSupplyScope, Guid, PowerModeProviderWriteResult> onWrite,
            bool isProduction = false)
        {
            _onRead = onRead;
            _onWrite = onWrite;
            IsProductionProvider = isProduction;
        }

        public bool IsProductionProvider { get; }
        public string ProviderIdentity => IsProductionProvider ? "win32.powrprof" : "controlled.fault.power_mode";
        public int WriteCallCount { get; private set; }
        public bool IsSupportedRestorableMode(Guid? guid) => Win32HardwareObservabilityInterop.IsSupportedRestorableModeGuid(guid);

        public Task<PowerModeProviderReadResult> ReadCurrentStateAsync(CancellationToken ct = default)
        {
            _readCount++;
            return Task.FromResult(_onRead(_readCount));
        }

        public Task<PowerModeProviderWriteResult> SetPowerModeAsync(PowerSupplyScope scope, Guid targetModeGuid, CancellationToken ct = default)
        {
            WriteCallCount++;
            return Task.FromResult(_onWrite(scope, targetModeGuid));
        }
    }

    [Fact]
    public async Task CL01_UnsuccessfulApply_PreservesActualUnderlyingOutcomeKindAcrossAllFiveCases()
    {
        // 1. Confirmed non-dispatch (AC disconnected during revalidation) -> NOT_DISPATCHED
        bool acOnline = true;
        var pNonDispatch = new FaultInjectingPowerModeProvider(
            onRead: n => { if (n >= 2) acOnline = false; return new(true, BalancedGuid, BestEffGuid, "Balanced"); },
            onWrite: (_, _) => new(true),
            isProduction: true);
        var rNonDispatch = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            new PowerModeMutationService(pNonDispatch), new ScriptedInteractionHost("APPLY BestPerformance Ac"),
            "best-performance", PowerSupplyScope.Ac, "AC Online", true, true, false, false,
            TestContext.Current.CancellationToken, isAcOnlineCheck: () => acOnline);
        Assert.False(rNonDispatch.Succeeded);
        Assert.Equal("NOT_DISPATCHED", rNonDispatch.QualificationOutcomeKind);
        Assert.Equal(0, pNonDispatch.WriteCallCount);

        // 2. Native write attempted, verification failed (post-write read shows unexpected external mode) -> WRITE_ATTEMPTED_VERIFICATION_FAILED
        var pVerifFailed = new FaultInjectingPowerModeProvider(
            onRead: n => n <= 2 ? new(true, BalancedGuid, BestEffGuid, "Balanced") : new(true, BestEffGuid, BestEffGuid, "BestEfficiency"),
            onWrite: (_, _) => new(true, AcResult: new(PowerSupplyScope.Ac, true, true, 0)));
        var rVerifFailed = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            new PowerModeMutationService(pVerifFailed), new ScriptedInteractionHost("APPLY BestPerformance Ac"),
            "best-performance", PowerSupplyScope.Ac, "AC Online", false, false, false, false,
            TestContext.Current.CancellationToken);
        Assert.False(rVerifFailed.Succeeded);
        Assert.Equal("WRITE_ATTEMPTED_VERIFICATION_FAILED", rVerifFailed.QualificationOutcomeKind);
        Assert.Equal(1, pVerifFailed.WriteCallCount);

        // 3. Native write attempted, verified unchanged -> WRITE_ATTEMPTED_NOT_APPLIED_VERIFIED
        var pNotApplied = new FaultInjectingPowerModeProvider(
            onRead: _ => new(true, BalancedGuid, BestEffGuid, "Balanced"),
            onWrite: (_, _) => new(false, Error: "win32_error_5", AcResult: new(PowerSupplyScope.Ac, true, false, 5, Error: "access_denied")));
        var rNotApplied = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            new PowerModeMutationService(pNotApplied), new ScriptedInteractionHost("APPLY BestPerformance Ac"),
            "best-performance", PowerSupplyScope.Ac, "AC Online", false, false, false, false,
            TestContext.Current.CancellationToken);
        Assert.False(rNotApplied.Succeeded);
        Assert.Equal("WRITE_ATTEMPTED_NOT_APPLIED_VERIFIED", rNotApplied.QualificationOutcomeKind);
        Assert.Equal(1, pNotApplied.WriteCallCount);

        // 4. Unknown outcome (post-write verification read fails) -> UNKNOWN_OUTCOME
        var pUnknown = new FaultInjectingPowerModeProvider(
            onRead: n => n <= 2 ? new(true, BalancedGuid, BestEffGuid, "Balanced") : new(false, null, null, null, Error: "reread_failed"),
            onWrite: (_, _) => new(true, AcResult: new(PowerSupplyScope.Ac, true, true, 0)));
        var rUnknown = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            new PowerModeMutationService(pUnknown), new ScriptedInteractionHost("APPLY BestPerformance Ac"),
            "best-performance", PowerSupplyScope.Ac, "AC Online", false, false, false, false,
            TestContext.Current.CancellationToken);
        Assert.False(rUnknown.Succeeded);
        Assert.Equal("UNKNOWN_OUTCOME", rUnknown.QualificationOutcomeKind);
        Assert.Equal(1, pUnknown.WriteCallCount);

        // 5. Partial application (Both scope in rehearsal: AC applied, DC failed) -> PARTIAL_APPLICATION
        var pPartial = new FaultInjectingPowerModeProvider(
            onRead: n => n <= 2 ? new(true, BalancedGuid, BestEffGuid, "Balanced") : new(true, BestPerfGuid, BestEffGuid, "BestPerformance"),
            onWrite: (_, _) => new(false, Error: "dc_write_failed",
                AcResult: new(PowerSupplyScope.Ac, true, true, 0),
                DcResult: new(PowerSupplyScope.Dc, true, false, 5, Error: "dc_failed")));
        var rPartial = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            new PowerModeMutationService(pPartial), new ScriptedInteractionHost("APPLY BestPerformance Both"),
            "best-performance", PowerSupplyScope.Both, "AC Online", false, false, false, false,
            TestContext.Current.CancellationToken);
        Assert.False(rPartial.Succeeded);
        Assert.Equal("PARTIAL_APPLICATION", rPartial.QualificationOutcomeKind);
        Assert.Equal(1, pPartial.WriteCallCount);
    }

    [Fact]
    public async Task CL02_ControlledNoOp_FailedRevalidationPropagatesFailureInsteadOfReportingVerified()
    {
        // 1st read (PreviewAsync): Balanced == Balanced (IsNoOp = true).
        // 2nd read (ExecuteAsync revalidation): fails!
        var pFailNoOp = new FaultInjectingPowerModeProvider(
            onRead: n => n == 1
                ? new(true, BalancedGuid, BestEffGuid, "Balanced")
                : new(false, null, null, null, Error: "revalidation_read_error"),
            onWrite: (_, _) => new(true));

        var res = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
            new PowerModeMutationService(pFailNoOp), new ScriptedInteractionHost(),
            "balanced", PowerSupplyScope.Ac, "AC Online", false, false, false, false,
            TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.NotEqual("NO_OP_VERIFIED", res.Status);
        Assert.NotEqual("NO_OP_VERIFIED", res.QualificationOutcomeKind);
        Assert.Equal("CONTROLLED_NO_OP_REVALIDATION_FAILED", res.ProvenanceTag);
        Assert.False(res.LiveMutationGateClosed);
        Assert.Equal(0, pFailNoOp.WriteCallCount);
    }
}
