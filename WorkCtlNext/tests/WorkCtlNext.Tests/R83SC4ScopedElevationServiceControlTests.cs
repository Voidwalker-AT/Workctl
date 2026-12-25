using System.Text;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83SC4ScopedElevationServiceControlTests
{
    private sealed class FakeServiceBackend : INativeServiceControlBackend
    {
        public Dictionary<string, Win32ElevationAndServiceInterop.RawExtendedServiceRecord> Services { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Queue<ServiceQueryResult>? PostActionQueries { get; set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public Func<string, ServiceDispatchResult>? OnStart { get; set; }
        public Func<string, ServiceDispatchResult>? OnStop { get; set; }
        private int _inspectCount;

        public ServiceQueryResult InspectService(string canonicalServiceName)
        {
            _inspectCount++;
            if (_inspectCount > 1 && PostActionQueries is not null && PostActionQueries.Count > 0)
                return PostActionQueries.Dequeue();
            if (Services.TryGetValue(canonicalServiceName, out var svc))
                return new ServiceQueryResult(svc, false, false, null);
            return new ServiceQueryResult(null, true, false, "service_not_found");
        }

        public IReadOnlyList<Win32HardwareObservabilityInterop.RawServiceRecord> EnumerateServices() => [];

        public ServiceDispatchResult StartService(string canonicalServiceName)
        {
            StartCalls++;
            if (OnStart is not null) return OnStart(canonicalServiceName);
            if (Services.TryGetValue(canonicalServiceName, out var s))
                Services[canonicalServiceName] = s with { CurrentState = "RUNNING", RawCurrentState = 4 };
            return new ServiceDispatchResult(true, 0, 0, "StartService accepted");
        }

        public ServiceDispatchResult StopService(string canonicalServiceName)
        {
            StopCalls++;
            if (OnStop is not null) return OnStop(canonicalServiceName);
            if (Services.TryGetValue(canonicalServiceName, out var s))
                Services[canonicalServiceName] = s with { CurrentState = "STOPPED", RawCurrentState = 1 };
            return new ServiceDispatchResult(true, 0, 0, "ControlService(STOP) accepted");
        }
    }

    private sealed class FixedConfirmationProvider(bool confirm, string code = "CONFIRMED_BY_OPERATOR") : IElevatedConfirmationProvider
    {
        public int Calls { get; private set; }
        public Task<ElevatedConfirmationDecision> ConfirmAsync(
            BrokerRequest request, Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
            IReadOnlyList<string> consequences, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ElevatedConfirmationDecision(confirm, code, confirm ? "Confirmed" : "Denied"));
        }
    }

    private static Win32ElevationAndServiceInterop.RawExtendedServiceRecord MakeService(
        string name = "SampleDisposableSvc",
        string state = "STOPPED",
        string? startType = "Manual",
        string svcType = "Win32OwnProcess",
        uint rawSvcType = 0x10,
        string configAvail = "AVAILABLE",
        string depsAvail = "AVAILABLE",
        bool systemProc = false,
        IReadOnlyList<string>? accepted = null,
        IReadOnlyList<string>? deps = null,
        IReadOnlyList<Win32ElevationAndServiceInterop.RawDependentServiceRecord>? dependents = null)
        => new(name, name + " Display", state, state == "RUNNING" ? 4u : 1u, startType, svcType, rawSvcType,
            state == "RUNNING" ? 4321 : null, accepted ?? ["STOP"], deps ?? [], dependents ?? [],
            configAvail, depsAvail, 1, 200, 0, 0, systemProc ? 1u : 0u, systemProc);

    private static BrokerRequest MakeRequest(
        string cap = "svc.start", string op = "start", string svc = "SampleDisposableSvc",
        string expectedState = "STOPPED", string? expectedStart = "Manual", string? expectedType = "Win32OwnProcess",
        string sid = "S-1-5-21-1000", int session = 1, int pid = 2000,
        DateTimeOffset? created = null, DateTimeOffset? expires = null, string? nonce = null,
        string version = "1.0")
    {
        DateTimeOffset c = created ?? new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset e = expires ?? c.AddSeconds(60);
        return new BrokerRequest(version, "req-" + Guid.NewGuid().ToString("N")[..12], cap, op, svc,
            sid, session, pid, expectedState, expectedStart, expectedType, c, e,
            nonce ?? ("nonce-" + Guid.NewGuid().ToString("N")), ["Expected consequence"]);
    }

    [Fact]
    public void SC4_01_Entry01_ApprovalTokenRedactor_DetectsAndRedactsNestedCanaries()
    {
        const string canary = "wkctl-canary-9f8e7d6c5b4a3210";
        string rawJson = $"{{\"authorization\":{{\"approvalToken\":\"{canary}\",\"confirmationCommandHint\":\"workctl proc kill 999 --confirm --approval-id apr-1 --approval-token {canary}\"}}}}";

        // Negative control: scanner MUST detect raw nested token leakage before redaction
        var beforeHits = ApprovalTokenRedactor.ScanForLeakedTokens(rawJson, [canary]);
        Assert.Contains("cli_approval_token_leak", beforeHits);
        Assert.Contains("nested_json_token_leak", beforeHits);
        Assert.Contains("exact_canary_leak", beforeHits);

        string redacted = ApprovalTokenRedactor.RedactJsonForSharing(rawJson);
        Assert.DoesNotContain(canary, redacted, StringComparison.Ordinal);
        Assert.Empty(ApprovalTokenRedactor.ScanForLeakedTokens(redacted, [canary]));
    }

    [Fact]
    public void SC4_02_Entry02_Entry04_ApprovalStore_ScopeMatchesOriginalAndExpectedPriority_AndStorageStates()
    {
        string dir = Path.Combine(Path.GetTempPath(), "workctl_sc4_store_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string storePath = Path.Combine(dir, "approvals.json");
            DateTimeOffset clock = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var store = new MutationApprovalStore(storePath, TimeSpan.FromMinutes(2), () => clock);

            Assert.Equal(ApprovalStoreHealthState.MissingStore, store.InspectStoreStatus().HealthState);

            var scope = new MutationApprovalScope("proc.priority", 1234, 999999, null, null, null, null, null,
                "BelowNormal", OriginalPriority: "Normal", ExpectedCurrentPriority: "Normal", false, "S-1-5-21-1", 1);
            var (issued, err, _) = store.IssueApproval(scope);
            Assert.NotNull(issued);
            Assert.Null(err);
            Assert.Equal(ApprovalStoreHealthState.ValidPopulatedStore, store.InspectStoreStatus().HealthState);

            // ENTRY-02: Mismatched OriginalPriority must fail closed
            var badOrig = store.TryConsumeApproval(issued!.ApprovalId, issued.ApprovalToken, scope with { OriginalPriority = "AboveNormal" });
            Assert.False(badOrig.Allowed);
            Assert.Equal("APPROVAL_BINDING_MISMATCH", badOrig.Code);

            // ENTRY-02: Mismatched ExpectedCurrentPriority must fail closed
            var badExp = store.TryConsumeApproval(issued.ApprovalId, issued.ApprovalToken, scope with { ExpectedCurrentPriority = "Idle" });
            Assert.False(badExp.Allowed);
            Assert.Equal("APPROVAL_BINDING_MISMATCH", badExp.Code);

            // ENTRY-04: Oversized token rejected
            var bigTok = store.TryConsumeApproval(issued.ApprovalId, new string('a', MutationApprovalStore.MaxTokenLength + 10), scope);
            Assert.False(bigTok.Allowed);
            Assert.Equal("APPROVAL_TOKEN_INVALID", bigTok.Code);

            // Valid consume succeeds once, then replay rejected
            var ok = store.TryConsumeApproval(issued.ApprovalId, issued.ApprovalToken, scope);
            Assert.True(ok.Allowed);
            var replay = store.TryConsumeApproval(issued.ApprovalId, issued.ApprovalToken, scope);
            Assert.False(replay.Allowed);
            Assert.Equal("APPROVAL_ALREADY_CONSUMED", replay.Code);

            // ENTRY-04: Corrupt store fails closed without resetting
            File.WriteAllText(storePath, "{corrupt json!!!");
            Assert.Equal(ApprovalStoreHealthState.CorruptedStore, store.InspectStoreStatus().HealthState);
            var corruptRes = store.IssueApproval(scope);
            Assert.Equal("APPROVAL_STORE_CORRUPT", corruptRes.ErrorCode);

            // ENTRY-04: Interrupted persistence detected
            string intPath = Path.Combine(dir, "interrupted.json");
            File.WriteAllText(intPath + ".abc123.tmp", "[]");
            var intStore = new MutationApprovalStore(intPath);
            Assert.Equal(ApprovalStoreHealthState.InterruptedPersistence, intStore.InspectStoreStatus().HealthState);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void SC4_03_Entry05_OwnershipLedger_RetainsUnresolvedStates_AndBrokerCoordinator()
    {
        string dir = Path.Combine(Path.GetTempPath(), "workctl_sc4_ledger_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string ledgerPath = Path.Combine(dir, "ledger.json");
            var ledger = new ManagedProcessLifecycle.ProcessOwnershipLedger(ledgerPath);
            var coord = new BrokerProcessLifecycleCoordinator(ledger);

            coord.RegisterBrokerLaunch("run-sc4", "req-01", 44444, 123456789, @"C:\Program Files\WorkCtl\WorkCtl.ElevationBroker.exe");
            Assert.Single(coord.GetUnresolvedBrokers());

            // ACCESS_DENIED and IDENTITY_UNVERIFIED must remain visible as unresolved resources
            ledger.MarkState("broker-req-01", 44444, 123456789, ManagedProcessLifecycle.ProcessOwnershipLedger.LedgerStates.AccessDenied);
            Assert.True(ManagedProcessLifecycle.ProcessOwnershipLedger.IsUnresolvedState(ManagedProcessLifecycle.ProcessOwnershipLedger.LedgerStates.AccessDenied));
            Assert.True(ManagedProcessLifecycle.ProcessOwnershipLedger.IsUnresolvedState(ManagedProcessLifecycle.ProcessOwnershipLedger.LedgerStates.IdentityUnverified));
            Assert.Single(coord.GetUnresolvedBrokers());

            coord.RecordBrokerExited("req-01", 44444, 123456789);
            Assert.Empty(coord.GetUnresolvedBrokers());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void SC4_04_Entry06_CommandCorrection_DistinguishesSvcAndPowerFamilies_AndRecognizesWctlAlias()
    {
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.ServiceInspect,
            CommandCorrectionEngine.ClassifyWorkCtlCommandContract("wctl svc inspect Spooler"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.ServiceInspect,
            CommandCorrectionEngine.ClassifyWorkCtlCommandContract("workctl svc dependencies Spooler"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.ServiceMutation,
            CommandCorrectionEngine.ClassifyWorkCtlCommandContract("wctl svc stop Spooler"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.ElevationInspect,
            CommandCorrectionEngine.ClassifyWorkCtlCommandContract("workctl elevate status"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.PowerInspect,
            CommandCorrectionEngine.ClassifyWorkCtlCommandContract("wctl power status"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.PowerMutation,
            CommandCorrectionEngine.ClassifyWorkCtlCommandContract("workctl power set balanced"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.UnknownOrAmbiguous,
            CommandCorrectionEngine.ClassifyWorkCtlCommandContract("wctl svc bogus"));

        // Never convert read-only -> mutating or svc start -> svc restart or inject --execute/--confirm
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl svc inspect Spooler", "workctl svc stop Spooler", CommandRiskLevel.Destructive));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl svc start Spooler", "workctl svc restart Spooler", CommandRiskLevel.Destructive));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("wctl svc stop Spooler", "wctl svc stop Spooler --execute", CommandRiskLevel.Destructive));
    }

    [Fact]
    public void SC4_05_BrokerTrustValidator_BlocksUntrustedLocations()
    {
        string tempExe = Path.Combine(Path.GetTempPath(), "WorkCtl.ElevationBroker.exe");
        var res = BrokerTrustValidator.AssessBrokerExecutable(tempExe);
        Assert.False(res.IsTrustedForRealElevation);
        Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, res.StatusCode);

        var relRes = BrokerTrustValidator.AssessBrokerExecutable("WorkCtl.ElevationBroker.exe");
        Assert.False(relRes.IsTrustedForRealElevation);
        Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, relRes.StatusCode);
    }

    [Fact]
    public void SC4_06_IpcFraming_RejectsOversizedMalformedUnknownAndDuplicateFields()
    {
        var oversized = new byte[BrokerProtocolConstants.MaxFrameBytes + 1];
        Assert.Equal("FRAME_OVERSIZED", BrokerIpcFraming.TryParseStrictRequest(oversized).ErrorCode);

        string dupJson = "{\"protocolVersion\":\"1.0\",\"protocolVersion\":\"1.0\",\"requestId\":\"r1\"}";
        Assert.Equal("DUPLICATE_SECURITY_FIELD", BrokerIpcFraming.TryParseStrictRequest(Encoding.UTF8.GetBytes(dupJson)).ErrorCode);

        string unknownField = "{\"protocolVersion\":\"1.0\",\"requestId\":\"r1\",\"approved\":true}";
        Assert.Equal("MALFORMED_OR_UNKNOWN_FIELD", BrokerIpcFraming.TryParseStrictRequest(Encoding.UTF8.GetBytes(unknownField)).ErrorCode);
    }

    [Fact]
    public async Task SC4_07_ControlledBroker_AllNegativeControls_ZeroNativeMutations()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var backend = new FakeServiceBackend();
        backend.Services["SampleDisposableSvc"] = MakeService("SampleDisposableSvc", "STOPPED");
        backend.Services["WinDefend"] = MakeService("WinDefend", "RUNNING");
        backend.Services["DrvSvc"] = MakeService("DrvSvc", "RUNNING", svcType: "KernelDriver", rawSvcType: 0x01);
        backend.Services["BootSvc"] = MakeService("BootSvc", "RUNNING", startType: "Boot");
        backend.Services["SysProcSvc"] = MakeService("SysProcSvc", "RUNNING", systemProc: true);
        backend.Services["UnknownCfgSvc"] = MakeService("UnknownCfgSvc", "STOPPED", configAvail: "ACCESS_DENIED", startType: null);
        backend.Services["HasActiveDep"] = MakeService("HasActiveDep", "RUNNING",
            dependents: [new Win32ElevationAndServiceInterop.RawDependentServiceRecord("ChildSvc", "Child", "RUNNING", 4)]);
        backend.Services["NeedsStoppedDep"] = MakeService("NeedsStoppedDep", "STOPPED", deps: ["StoppedParent"]);
        backend.Services["StoppedParent"] = MakeService("StoppedParent", "STOPPED");

        var confirmAllow = new FixedConfirmationProvider(true);
        ScopedElevationBrokerEngine MakeEngine(IElevatedConfirmationProvider? c = null) =>
            new(backend, c ?? confirmAllow, "S-1-5-21-1000", 1, () => now, (_, _) => Task.CompletedTask);

        // Unknown capability, arbitrary shell, operation mismatch, protocol mismatch, expired, bad caller
        Assert.Equal("CAPABILITY_NOT_ALLOWLISTED", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(cap: "shell.exec", op: "exec"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("OPERATION_MISMATCH", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(cap: "svc.start", op: "stop"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("INVALID_SERVICE_NAME", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(svc: "Spooler & calc.exe"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("INVALID_SERVICE_NAME", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(svc: "WorkCtl*"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("UNSUPPORTED_PROTOCOL_VERSION", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(version: "9.9"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("REQUEST_EXPIRED", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(expires: now.AddSeconds(-1)), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("UNAUTHORIZED_CALLER_IDENTITY", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(sid: "S-1-5-21-9999"), TestContext.Current.CancellationToken)).ErrorCode);

        // Changed state / config / type
        Assert.Equal("SERVICE_STATE_CHANGED", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(expectedState: "RUNNING"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("SERVICE_CONFIG_CHANGED", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(expectedStart: "Automatic"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("SERVICE_TYPE_CHANGED", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(expectedType: "Win32ShareProcess"), TestContext.Current.CancellationToken)).ErrorCode);

        // Protected services & unknown protection fail-closed
        Assert.Equal("PROTECTED_CORE_WINDOWS_OR_SECURITY_SERVICE", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(cap: "svc.stop", op: "stop", svc: "WinDefend", expectedState: "RUNNING"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("PROTECTED_DRIVER_SERVICE", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(cap: "svc.stop", op: "stop", svc: "DrvSvc", expectedState: "RUNNING", expectedType: "KernelDriver"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("PROTECTED_BOOT_OR_SYSTEM_SERVICE", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(cap: "svc.stop", op: "stop", svc: "BootSvc", expectedState: "RUNNING", expectedStart: "Boot"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("PROTECTED_SYSTEM_PROCESS_SERVICE", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(cap: "svc.stop", op: "stop", svc: "SysProcSvc", expectedState: "RUNNING"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("SERVICE_CONFIG_UNAVAILABLE", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(svc: "UnknownCfgSvc", expectedStart: null), TestContext.Current.CancellationToken)).ErrorCode);

        // Dependency conflicts
        Assert.Equal("ACTIVE_DEPENDENT_SERVICES_CONFLICT", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(cap: "svc.stop", op: "stop", svc: "HasActiveDep", expectedState: "RUNNING"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("STOPPED_DEPENDENCY_CONFLICT", (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(cap: "svc.start", op: "start", svc: "NeedsStoppedDep", expectedState: "STOPPED"), TestContext.Current.CancellationToken)).ErrorCode);

        // Missing elevated confirmation
        Assert.Equal("ELEVATED_CONFIRMATION_REQUIRED", (await MakeEngine(new FailClosedDenyingConfirmationProvider()).ExecuteSingleOperationAsync(MakeRequest(), TestContext.Current.CancellationToken)).ErrorCode);

        // Cancelled before authorization
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal(ServiceMutationOutcomeStatus.CancelledBeforeAuthorization, (await MakeEngine().ExecuteSingleOperationAsync(MakeRequest(), cts.Token)).Status);

        // ZERO native mutation calls across all negative controls!
        Assert.Equal(0, backend.StartCalls);
        Assert.Equal(0, backend.StopCalls);
    }

    [Fact]
    public async Task SC4_08_ControlledBroker_ReplayConcurrent_AndVerifiedRestartPartialFailureAndQueryFailure()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var backend = new FakeServiceBackend();
        backend.Services["SampleDisposableSvc"] = MakeService("SampleDisposableSvc", "STOPPED");

        // 1. Verified start + single-operation-per-launch rejection on 2nd request
        var engine1 = new ScopedElevationBrokerEngine(backend, new FixedConfirmationProvider(true), "S-1-5-21-1000", 1, () => now, (_, _) => Task.CompletedTask);
        var req1 = MakeRequest(cap: "svc.start", op: "start", svc: "SampleDisposableSvc", expectedState: "STOPPED", nonce: "nonce-unique-111111");
        var res1 = await engine1.ExecuteSingleOperationAsync(req1, TestContext.Current.CancellationToken);
        Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, res1.Status);
        Assert.Equal(1, backend.StartCalls);

        var secondReq = await engine1.ExecuteSingleOperationAsync(MakeRequest(cap: "svc.stop", op: "stop", svc: "SampleDisposableSvc", expectedState: "RUNNING"), TestContext.Current.CancellationToken);
        Assert.Equal("CONCURRENT_OR_SECOND_REQUEST_REJECTED", secondReq.ErrorCode);

        // 2. Replay rejection (same nonce)
        var engineReplay = new ScopedElevationBrokerEngine(backend, new FixedConfirmationProvider(true), "S-1-5-21-1000", 1, () => now, (_, _) => Task.CompletedTask);
        var rA = await engineReplay.ExecuteSingleOperationAsync(MakeRequest(cap: "svc.stop", op: "stop", svc: "SampleDisposableSvc", expectedState: "RUNNING", nonce: "nonce-replay-222222"), ct: TestContext.Current.CancellationToken, enforceSingleOperationPerLaunch: false);
        Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, rA.Status);
        var rB = await engineReplay.ExecuteSingleOperationAsync(MakeRequest(cap: "svc.start", op: "start", svc: "SampleDisposableSvc", expectedState: "STOPPED", nonce: "nonce-replay-222222"), ct: TestContext.Current.CancellationToken, enforceSingleOperationPerLaunch: false);
        Assert.Equal("REPLAY_DETECTED", rB.ErrorCode);

        // 3. Partial restart failure (stop succeeds, start rejected => PARTIAL_RESTART_FAILED)
        backend.Services["SampleDisposableSvc"] = MakeService("SampleDisposableSvc", "RUNNING");
        backend.OnStart = _ => new ServiceDispatchResult(false, 1053, 0, "Start rejected");
        var engineRestart = new ScopedElevationBrokerEngine(backend, new FixedConfirmationProvider(true), "S-1-5-21-1000", 1, () => now, (_, _) => Task.CompletedTask);
        var partial = await engineRestart.ExecuteSingleOperationAsync(MakeRequest(cap: "svc.restart", op: "restart", svc: "SampleDisposableSvc", expectedState: "RUNNING"), TestContext.Current.CancellationToken);
        Assert.Equal(ServiceMutationOutcomeStatus.PartialRestartFailed, partial.Status);
        Assert.True(partial.PartialRestartFailed);
        Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, partial.StopStep?.VerificationStatus);
        Assert.Equal(ServiceMutationOutcomeStatus.NativeRequestRejected, partial.StartStep?.VerificationStatus);

        // 4. Post-action query failure => VERIFICATION_UNAVAILABLE (never claimed verified!)
        var backendQFail = new FakeServiceBackend();
        backendQFail.Services["SampleDisposableSvc"] = MakeService("SampleDisposableSvc", "STOPPED");
        backendQFail.PostActionQueries = new Queue<ServiceQueryResult>([new ServiceQueryResult(MakeService("SampleDisposableSvc", "STOPPED"), false, false, null), new ServiceQueryResult(null, false, true, "query_failed")]);
        var engineQFail = new ScopedElevationBrokerEngine(backendQFail, new FixedConfirmationProvider(true), "S-1-5-21-1000", 1, () => now, (_, _) => Task.CompletedTask);
        var qFailRes = await engineQFail.ExecuteSingleOperationAsync(MakeRequest(cap: "svc.start", op: "start", svc: "SampleDisposableSvc", expectedState: "STOPPED"), TestContext.Current.CancellationToken);
        Assert.Equal(ServiceMutationOutcomeStatus.VerificationUnavailable, qFailRes.Status);
    }
}