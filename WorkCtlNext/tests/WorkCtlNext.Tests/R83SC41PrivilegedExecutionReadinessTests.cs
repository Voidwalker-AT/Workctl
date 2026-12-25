using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83SC41PrivilegedExecutionReadinessTests
{
    private const string TestSid = "S-1-5-21-1000-2000-3000-1001";
    private const int TestSession = 1;

    private sealed class ControlledBackend : INativeServiceControlBackend
    {
        private readonly Dictionary<string, Win32ElevationAndServiceInterop.RawExtendedServiceRecord> _services =
            new(StringComparer.OrdinalIgnoreCase);

        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public Action<string>? OnAfterStop { get; set; }

        public void Put(Win32ElevationAndServiceInterop.RawExtendedServiceRecord rec)
            => _services[rec.CanonicalServiceName] = rec;

        public IReadOnlyList<Win32HardwareObservabilityInterop.RawServiceRecord> EnumerateServices()
            => _services.Values.Select(s => new Win32HardwareObservabilityInterop.RawServiceRecord(
                s.CanonicalServiceName, s.DisplayName, s.RawCurrentState, s.RawServiceType,
                s.ProcessId, s.StartupType, s.Dependencies, s.ConfigAvailability)).ToList();

        public ServiceQueryResult InspectService(string canonicalServiceName)
        {
            if (!_services.TryGetValue(canonicalServiceName, out var rec))
                return new ServiceQueryResult(null, NotFound: true, AccessDenied: false, Error: null);
            return new ServiceQueryResult(rec, NotFound: false, AccessDenied: false, Error: null);
        }

        public ServiceDispatchResult StartService(string canonicalServiceName)
        {
            StartCalls++;
            if (_services.TryGetValue(canonicalServiceName, out var rec))
                _services[canonicalServiceName] = rec with { CurrentState = "RUNNING", RawCurrentState = 4 };
            return new ServiceDispatchResult(true, 0, 0, "Controlled start accepted.");
        }

        public ServiceDispatchResult StopService(string canonicalServiceName)
        {
            StopCalls++;
            if (_services.TryGetValue(canonicalServiceName, out var rec))
                _services[canonicalServiceName] = rec with { CurrentState = "STOPPED", RawCurrentState = 1 };
            OnAfterStop?.Invoke(canonicalServiceName);
            return new ServiceDispatchResult(true, 0, 0, "Controlled stop accepted.");
        }
    }

    private sealed class CapturingConfirmationProvider : IElevatedConfirmationProvider
    {
        private readonly Func<BrokerRequest, Win32ElevationAndServiceInterop.RawExtendedServiceRecord, IReadOnlyList<string>, ElevatedConfirmationDecision> _handler;
        public IReadOnlyList<string>? CapturedConsequences { get; private set; }

        public CapturingConfirmationProvider(
            Func<BrokerRequest, Win32ElevationAndServiceInterop.RawExtendedServiceRecord, IReadOnlyList<string>, ElevatedConfirmationDecision>? handler = null)
        {
            _handler = handler ?? ((_, _, _) => new ElevatedConfirmationDecision(true, "CONFIRMED", "Approved in controlled test."));
        }

        public Task<ElevatedConfirmationDecision> ConfirmAsync(
            BrokerRequest request,
            Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
            IReadOnlyList<string> consequences,
            CancellationToken ct)
        {
            CapturedConsequences = consequences;
            return Task.FromResult(_handler(request, liveService, consequences));
        }
    }

    private static Win32ElevationAndServiceInterop.RawExtendedServiceRecord MakeService(
        string name = "QualDisposableTestSvc",
        string state = "RUNNING",
        string startup = "Manual",
        string serviceType = "Win32OwnProcess",
        uint rawType = 0x10,
        IReadOnlyList<string>? deps = null,
        IReadOnlyList<Win32ElevationAndServiceInterop.RawDependentServiceRecord>? dependents = null,
        bool runsInSystemProcess = false)
        => new(
            CanonicalServiceName: name,
            DisplayName: name + " Display",
            CurrentState: state,
            RawCurrentState: state == "RUNNING" ? 4u : 1u,
            StartupType: startup,
            ServiceType: serviceType,
            RawServiceType: rawType,
            ProcessId: state == "RUNNING" ? 4321 : null,
            AcceptedControls: ["STOP"],
            Dependencies: deps ?? [],
            DependentServices: dependents ?? [],
            ConfigAvailability: "AVAILABLE",
            DependentsAvailability: "AVAILABLE",
            CheckPoint: 0,
            WaitHintMs: 100,
            Win32ExitCode: 0,
            ServiceSpecificExitCode: 0,
            ServiceFlags: runsInSystemProcess ? 1u : 0u,
            RunsInSystemProcess: runsInSystemProcess);

    private static BrokerRequest MakeRequest(
        string cap = "svc.stop",
        string op = "stop",
        string svc = "QualDisposableTestSvc",
        string expectedState = "RUNNING",
        string expectedStartup = "Manual",
        DateTimeOffset? now = null,
        string? nonce = null,
        int callerPid = 9001,
        long? callerCreationTicks = 638000000000000000L,
        IReadOnlyList<string>? consequences = null)
    {
        DateTimeOffset t = now ?? DateTimeOffset.UtcNow;
        return new BrokerRequest(
            ProtocolVersion: BrokerProtocolConstants.ProtocolVersion,
            RequestId: "req-" + Guid.NewGuid().ToString("N")[..12],
            CapabilityId: cap,
            Operation: op,
            CanonicalServiceName: svc,
            CallerUserSid: TestSid,
            CallerSessionId: TestSession,
            CallerPid: callerPid,
            ExpectedCurrentState: expectedState,
            ExpectedStartupType: expectedStartup,
            ExpectedServiceType: "Win32OwnProcess",
            CreatedAtUtc: t,
            ExpiresAtUtc: t.AddSeconds(60),
            Nonce: nonce ?? ("nonce_" + Guid.NewGuid().ToString("N")),
            ExpectedConsequences: consequences ?? ["Client supplied preview"],
            CallerCreationTicks: callerCreationTicks);
    }

    [Fact]
    public void SC41_01_StrictDeploymentTrust_BlocksUserWritableTempPath_AndHashesCanonicalBinary()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_sc41_trust_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeBroker = Path.Combine(tempDir, "WorkCtl.ElevationBroker.exe");
            File.WriteAllBytes(fakeBroker, "MZ-SC41-TEST-PLACEHOLDER"u8.ToArray());

            BrokerTrustAssessment assessment = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(fakeBroker);

            Assert.True(assessment.ExecutableExists);
            Assert.False(assessment.InProtectedDirectory);
            Assert.False(assessment.IsTrustedForRealElevation);
            Assert.Equal(BrokerTrustState.BrokerPresent, assessment.TrustTier);
            Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, assessment.StatusCode);
            Assert.NotNull(assessment.CanonicalExecutableSha256);
            Assert.Equal(64, assessment.CanonicalExecutableSha256!.Length);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SC41_02_VerifiedClientIdentityMismatch_RejectedBeforeInspection()
    {
        var ct = TestContext.Current.CancellationToken;
        var backend = new ControlledBackend();
        backend.Put(MakeService());
        var engine = new ScopedElevationBrokerEngine(backend, new CapturingConfirmationProvider(), TestSid, TestSession);

        BrokerRequest req = MakeRequest(callerPid: 9001, callerCreationTicks: 111111111L);
        var mismatchedClient = new BrokerClientIdentity(Pid: 9999, CreationTicks: 111111111L, SessionId: TestSession, UserSid: TestSid, IntegrityRid: 0x2000);

        BrokerResponse resp = await engine.ExecuteSingleOperationAsync(req, ct: ct, verifiedClient: mismatchedClient);

        Assert.Equal(ServiceMutationOutcomeStatus.Blocked, resp.Status);
        Assert.Equal("CALLER_IDENTITY_MISMATCH", resp.ErrorCode);
        Assert.Equal(0, backend.StopCalls);

        var reusedPidClient = new BrokerClientIdentity(Pid: 9001, CreationTicks: 222222222L, SessionId: TestSession, UserSid: TestSid, IntegrityRid: 0x2000);
        var engine2 = new ScopedElevationBrokerEngine(backend, new CapturingConfirmationProvider(), TestSid, TestSession);
        BrokerResponse resp2 = await engine2.ExecuteSingleOperationAsync(req, ct: ct, verifiedClient: reusedPidClient);

        Assert.Equal("CALLER_CREATION_TIME_MISMATCH", resp2.ErrorCode);
        Assert.Equal(0, backend.StopCalls);
    }

    [Fact]
    public async Task SC41_03_SC41_07_PostConfirmationRevalidation_BlocksExpiry_DeadCaller_AndServiceDrift()
    {
        var ct = TestContext.Current.CancellationToken;
        DateTimeOffset clockNow = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        var backend1 = new ControlledBackend();
        backend1.Put(MakeService());
        var conf1 = new CapturingConfirmationProvider((_, _, _) =>
        {
            clockNow = clockNow.AddSeconds(120);
            return new ElevatedConfirmationDecision(true, "CONFIRMED", "Late confirm.");
        });
        var engine1 = new ScopedElevationBrokerEngine(backend1, conf1, TestSid, TestSession, clock: () => clockNow);
        BrokerResponse r1 = await engine1.ExecuteSingleOperationAsync(MakeRequest(now: clockNow), ct: ct);
        Assert.Equal("REQUEST_EXPIRED_POST_CONFIRMATION", r1.ErrorCode);
        Assert.Equal(0, backend1.StopCalls);

        clockNow = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        bool callerAlive = true;
        var backend2 = new ControlledBackend();
        backend2.Put(MakeService());
        var conf2 = new CapturingConfirmationProvider((_, _, _) =>
        {
            callerAlive = false;
            return new ElevatedConfirmationDecision(true, "CONFIRMED", "Confirm after caller died.");
        });
        var engine2 = new ScopedElevationBrokerEngine(
            backend2, conf2, TestSid, TestSession, clock: () => clockNow,
            liveCallerVerifier: (_, _) => (callerAlive, callerAlive ? null : "Caller exited"));
        BrokerResponse r2 = await engine2.ExecuteSingleOperationAsync(MakeRequest(now: clockNow), ct: ct);
        Assert.Equal("CALLER_IDENTITY_CHANGED_POST_CONFIRMATION", r2.ErrorCode);
        Assert.Equal(0, backend2.StopCalls);

        var backend3 = new ControlledBackend();
        backend3.Put(MakeService());
        var conf3 = new CapturingConfirmationProvider((_, _, _) =>
        {
            backend3.Put(MakeService(startup: "Disabled"));
            return new ElevatedConfirmationDecision(true, "CONFIRMED", "Confirm after drift.");
        });
        var engine3 = new ScopedElevationBrokerEngine(backend3, conf3, TestSid, TestSession, clock: () => clockNow);
        BrokerResponse r3 = await engine3.ExecuteSingleOperationAsync(MakeRequest(now: clockNow), ct: ct);
        Assert.Equal("SERVICE_DRIFT_POST_CONFIRMATION", r3.ErrorCode);
        Assert.Equal(0, backend3.StopCalls);
    }

    [Fact]
    public async Task SC41_04_RestartSharesStartPreconditionsBeforeStopping_AndRevalidatesPostStop()
    {
        var ct = TestContext.Current.CancellationToken;

        var b1 = new ControlledBackend();
        b1.Put(MakeService(state: "RUNNING", startup: "Disabled"));
        var e1 = new ScopedElevationBrokerEngine(b1, new CapturingConfirmationProvider(), TestSid, TestSession);
        BrokerResponse r1 = await e1.ExecuteSingleOperationAsync(MakeRequest(cap: "svc.restart", op: "restart", expectedStartup: "Disabled"), ct: ct);
        Assert.Equal("SERVICE_DISABLED", r1.ErrorCode);
        Assert.Equal(0, b1.StopCalls);

        var b2 = new ControlledBackend();
        b2.Put(MakeService(name: "DepSvc", state: "STOPPED"));
        b2.Put(MakeService(name: "QualDisposableTestSvc", state: "RUNNING", deps: ["DepSvc"]));
        var e2 = new ScopedElevationBrokerEngine(b2, new CapturingConfirmationProvider(), TestSid, TestSession);
        BrokerResponse r2 = await e2.ExecuteSingleOperationAsync(MakeRequest(cap: "svc.restart", op: "restart"), ct: ct);
        Assert.Equal("STOPPED_DEPENDENCY_CONFLICT", r2.ErrorCode);
        Assert.Equal(0, b2.StopCalls);

        var b3 = new ControlledBackend();
        b3.Put(MakeService(state: "RUNNING", startup: "Manual"));
        b3.OnAfterStop = name => b3.Put(MakeService(name: name, state: "STOPPED", startup: "Disabled"));
        var e3 = new ScopedElevationBrokerEngine(b3, new CapturingConfirmationProvider(), TestSid, TestSession);
        BrokerResponse r3 = await e3.ExecuteSingleOperationAsync(MakeRequest(cap: "svc.restart", op: "restart"), ct: ct);
        Assert.Equal(ServiceMutationOutcomeStatus.PartialRestartFailed, r3.Status);
        Assert.Equal("POST_STOP_REVALIDATION_FAILED", r3.ErrorCode);
        Assert.Equal(1, b3.StopCalls);
        Assert.Equal(0, b3.StartCalls);
    }

    [Fact]
    public async Task SC41_05_ProtectionPolicy_BlocksLaunchProtected_SharedHost_AndPlusDependencyGroups()
    {
        var ct = TestContext.Current.CancellationToken;
        var rec = MakeService(name: "QualDisposableTestSvc", deps: ["+NetworkProvider"]);
        var polPlus = ServiceProtectionPolicy.Evaluate(rec);
        Assert.False(polPlus.Allowed);
        Assert.Equal("UNRESOLVED_DEPENDENCY_GROUP", polPlus.ReasonCode);

        var clean = MakeService(name: "QualDisposableTestSvc");
        var polLaunch = ServiceProtectionPolicy.Evaluate(clean, launchProtectionStatus: "ANTIMALWARE_LIGHT");
        Assert.False(polLaunch.Allowed);
        Assert.Equal("PROTECTED_LAUNCH_PROTECTED_SERVICE", polLaunch.ReasonCode);

        var shared = MakeService(name: "SharedHostSvc", serviceType: "Win32ShareProcess", rawType: 0x20);
        var polShared = ServiceProtectionPolicy.Evaluate(shared, rejectSharedHostProcess: true);
        Assert.False(polShared.Allowed);
        Assert.Equal("PROTECTED_SHARED_HOST_SERVICE", polShared.ReasonCode);

        var b = new ControlledBackend();
        b.Put(MakeService(state: "STOPPED", deps: ["+TDI"]));
        var engine = new ScopedElevationBrokerEngine(b, new CapturingConfirmationProvider(), TestSid, TestSession);
        BrokerResponse resp = await engine.ExecuteSingleOperationAsync(MakeRequest(cap: "svc.start", op: "start", expectedState: "STOPPED"), ct: ct);
        Assert.Equal("UNRESOLVED_DEPENDENCY_GROUP", resp.ErrorCode);
        Assert.Equal(0, b.StartCalls);
    }

    [Fact]
    public async Task SC41_06_ConfirmationPromptIsBrokerAuthoritative_IgnoresSpoofedClientText()
    {
        var ct = TestContext.Current.CancellationToken;
        var backend = new ControlledBackend();
        backend.Put(MakeService(state: "RUNNING"));
        var conf = new CapturingConfirmationProvider();
        var engine = new ScopedElevationBrokerEngine(backend, conf, TestSid, TestSession);

        BrokerRequest spoofed = MakeRequest(consequences: ["SAFE_NO_OP_SPOOFED_CLIENT_TEXT"]);
        BrokerResponse resp = await engine.ExecuteSingleOperationAsync(spoofed, ct: ct);

        Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, resp.Status);
        Assert.NotNull(conf.CapturedConsequences);
        Assert.DoesNotContain(conf.CapturedConsequences!, c => c.Contains("SAFE_NO_OP_SPOOFED_CLIENT_TEXT", StringComparison.Ordinal));
        Assert.Contains(conf.CapturedConsequences!, c => c.Contains("QualDisposableTestSvc", StringComparison.Ordinal));
        Assert.NotNull(engine.LastAuthoritativePrompt);
        Assert.Equal("QualDisposableTestSvc", engine.LastAuthoritativePrompt!.CanonicalServiceName);
    }

    [Fact]
    public void SC41_08_TokenQueryFailure_ReturnsUnverifiedNullable_NeverFalseStandardUser()
    {
        var failed = Win32ElevationAndServiceInterop.EvaluateTokenQueryResults(
            elevQueryOk: false, observedElevated: false,
            elevTypeQueryOk: false, observedElevationType: "UNKNOWN",
            integrityQueryOk: true, observedIntegrity: "MEDIUM", observedIntegrityRid: 0x2000,
            observedAdminGroup: false,
            userSid: TestSid, sessionId: TestSession,
            errorDetail: "Simulated GetTokenInformation(TokenElevation) failure");

        Assert.Equal("TOKEN_QUERY_FAILED", failed.VerificationStatus);
        Assert.Null(failed.VerifiedIsElevated);

        var partial = Win32ElevationAndServiceInterop.EvaluateTokenQueryResults(
            elevQueryOk: true, observedElevated: false,
            elevTypeQueryOk: true, observedElevationType: "LIMITED",
            integrityQueryOk: false, observedIntegrity: "UNKNOWN", observedIntegrityRid: null,
            observedAdminGroup: true,
            userSid: TestSid, sessionId: TestSession,
            errorDetail: "Simulated TokenIntegrityLevel failure");

        Assert.Equal("PARTIAL_TOKEN_VERIFICATION", partial.VerificationStatus);
        Assert.Equal(false, partial.VerifiedIsElevated);
        Assert.Equal(true, partial.VerifiedIsAdminGroup);
    }

    [Fact]
    public async Task SC41_09_V19_CrossLaunchNonceStore_AndWiredBrokerLauncherLifecycle()
    {
        var ct = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), "workctl_sc41_nonce_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string storePath = Path.Combine(tempDir, "nonces.json");
            var storeA = new BrokerNonceStore(storePath);
            var storeB = new BrokerNonceStore(storePath);

            var backend = new ControlledBackend();
            backend.Put(MakeService(state: "RUNNING"));

            string sharedNonce = "cross_launch_nonce_1234567890";
            BrokerRequest req1 = MakeRequest(nonce: sharedNonce);

            var engineA = new ScopedElevationBrokerEngine(backend, new CapturingConfirmationProvider(), TestSid, TestSession, persistentNonceStore: storeA);
            BrokerResponse r1 = await engineA.ExecuteSingleOperationAsync(req1, ct: ct);
            Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, r1.Status);

            string rawDisk = File.ReadAllText(storePath);
            Assert.DoesNotContain(sharedNonce, rawDisk, StringComparison.Ordinal);
            Assert.Contains(BrokerNonceStore.HashNonce(sharedNonce), rawDisk, StringComparison.Ordinal);

            backend.Put(MakeService(state: "RUNNING"));
            var engineB = new ScopedElevationBrokerEngine(backend, new CapturingConfirmationProvider(), TestSid, TestSession, persistentNonceStore: storeB);
            BrokerResponse r2 = await engineB.ExecuteSingleOperationAsync(req1, ct: ct);
            Assert.Equal("REPLAY_DETECTED", r2.ErrorCode);

            File.WriteAllText(storePath, "{corrupted-json");
            var storeCorrupt = new BrokerNonceStore(storePath);
            var corruptRes = storeCorrupt.TryConsumeNonce("fresh_nonce_1234567890", "req-c", "svc.stop", "QualDisposableTestSvc", DateTimeOffset.UtcNow.AddSeconds(60));
            Assert.False(corruptRes.Accepted);
            Assert.Equal("NONCE_STORE_CORRUPTED", corruptRes.ReasonCode);

            var svcDefault = new NativeServiceControlService(backend: backend);
            var (prevDefault, outDefault) = await svcDefault.ExecuteServiceMutationViaBrokerAsync("svc.stop", "QualDisposableTestSvc", executeRequested: true, ct: ct);
            Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, prevDefault.Status);
            Assert.NotNull(outDefault);
            Assert.False(outDefault!.Launched);
            Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, outDefault.StatusCode);

            string ledgerPath = Path.Combine(tempDir, "broker_ledger.json");
            var ledger = new ManagedProcessLifecycle.ProcessOwnershipLedger(ledgerPath);
            var lifecycle = new BrokerProcessLifecycleCoordinator(ledger);
            var controlledLauncher = new InlineControlledLauncher(backend);
            var svcWired = new NativeServiceControlService(backend: backend, brokerLauncher: controlledLauncher, brokerLifecycle: lifecycle);
            var (_, wiredOut) = await svcWired.ExecuteServiceMutationViaBrokerAsync("svc.stop", "QualDisposableTestSvc", executeRequested: true, ct: ct);
            Assert.NotNull(wiredOut);
            Assert.True(wiredOut!.Launched);
            Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, wiredOut.Response?.Status);
            Assert.Empty(lifecycle.GetUnresolvedBrokers());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class InlineControlledLauncher : IScopedBrokerLauncher
    {
        private readonly ControlledBackend _backend;
        public InlineControlledLauncher(ControlledBackend backend) => _backend = backend;

        public async Task<BrokerLaunchOutcome> LaunchAndExecuteAsync(string brokerExecutablePath, BrokerRequest request, CancellationToken ct = default, BrokerProcessLifecycleCoordinator? lifecycle = null, string runId = "sc4-exec")
        {
            var engine = new ScopedElevationBrokerEngine(
                _backend, new CapturingConfirmationProvider(),
                expectedCallerSid: request.CallerUserSid,
                expectedCallerSessionId: request.CallerSessionId);
            BrokerResponse resp = await engine.ExecuteSingleOperationAsync(request, ct).ConfigureAwait(false);
            return new BrokerLaunchOutcome(true, Environment.ProcessId, 12345L, resp.Status, resp.Message, resp);
        }
    }

    [Fact]
    public void SC41_11_ProductionCompletionAndCorrection_ReconciledAcrossAliases_AndStrictAbstention()
    {
        var completion = new StructuredCompletionService();
        (string Buffer, string ExpectedTopContains)[] cases =
        [
            ("workctl elev", "elevate"),
            ("workctl-next elev", "elevate"),
            ("wctl elev", "elevate"),
            ("workctl elevate st", "status"),
            ("workctl elevate doc", "doctor"),
            ("workctl svc dep", "dependencies"),
            ("wctl svc dep", "dependencies"),
            ("workctl svc st", "start"),
            ("workctl-next svc rest", "restart")
        ];

        foreach (var (buf, expected) in cases)
        {
            var req = new StructuredCompletionRequest(
                CommandBuffer: buf,
                CursorPosition: buf.Length,
                Shell: CompletionShellKind.PowerShell7,
                TerminalCwd: Path.GetTempPath());
            var res = completion.Complete(req, settings: null);
            Assert.NotEmpty(res.Candidates);
            Assert.Contains(res.Candidates.Take(3), item => item.InsertText.Contains(expected, StringComparison.OrdinalIgnoreCase) || item.Label.Contains(expected, StringComparison.OrdinalIgnoreCase));
        }

        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl svc start QualDisposableTestSvc", "workctl svc start QualDisposableTestSvc --execute", CommandRiskLevel.Mutating));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl svc list", "workctl svc stop QualDisposableTestSvc", CommandRiskLevel.Destructive));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl elevate status", "workctl elevate status --elevate", CommandRiskLevel.ReadOnly));
        Assert.False(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl elevate sttaus", "workctl elevate status", CommandRiskLevel.ReadOnly));
    }

    private sealed class ControlledBrokerDeploymentProbe : BrokerDeploymentTrustHardening.IBrokerDeploymentProbe
    {
        public bool ExecutableExists { get; init; } = true;
        public bool InProtectedDirectory { get; init; } = true;
        public bool DirectoryAclProtected { get; init; } = true;
        public bool WritableByStandardUsers { get; init; } = false;
        public string? CanonicalSha256 { get; init; } = new string('a', 64);
        public bool HasReparsePoint { get; init; } = false;
        public bool OwnerTrusted { get; init; } = true;
        public bool AncestorsTrusted { get; init; } = true;
        public bool DependenciesTrusted { get; init; } = true;

        public BrokerTrustAssessment AssessBase(string? candidatePath) => new(
            BrokerExecutablePath: candidatePath,
            ExecutableExists: ExecutableExists,
            InProtectedDirectory: InProtectedDirectory,
            DirectoryAclProtected: DirectoryAclProtected,
            WritableByStandardUsers: WritableByStandardUsers,
            IsTrustedForRealElevation: false,
            StatusCode: ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
            UntrustedLocationReason: InProtectedDirectory ? null : "Outside protected directory",
            Prerequisites: []);

        public string? ComputeCanonicalSha256(string fullPath, out string? error)
        {
            error = CanonicalSha256 is null ? "missing-sha" : null;
            return CanonicalSha256;
        }

        public bool HasReparsePointInChain(string fullPath) => HasReparsePoint;
        public bool IsOwnerTrusted(string fullPath) => OwnerTrusted;
        public bool AreAncestorsTrusted(string directoryPath) => AncestorsTrusted;
        public bool AreDependenciesTrusted(string directoryPath, ref bool reparseAbsent) => DependenciesTrusted;
    }

    [Fact]
    public void SC41_01_DeploymentTrustBoundaries_IndependentlyEnforcedIncludingProtectedRoot()
    {
        string safeCwd = @"C:\Windows\System32";
        var cleanEnv = new Dictionary<string, string?>();
        string candidate = @"C:\Program Files\WorkCtl\WorkCtl.ElevationBroker.exe";

        // Baseline: all 8 trust checks pass -> reaches OperatorQualificationPending (still blocked for real elevation without operator gate)
        var allPass = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            candidate, operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe());
        Assert.Equal(BrokerTrustState.OperatorQualificationPending, allPass.TrustTier);
        Assert.False(allPass.IsTrustedForRealElevation);

        // 1. Protected installation root (kills M01_DisableProtectedDirCheck independently of ACL/owner checks)
        var badRoot = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            @"C:\CustomUnprotected\WorkCtl.ElevationBroker.exe", operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe { InProtectedDirectory = false });
        Assert.Equal(BrokerTrustState.BrokerPresent, badRoot.TrustTier);
        Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, badRoot.StatusCode);
        Assert.False(badRoot.IsTrustedForRealElevation);

        // 2. Directory/executable ownership
        var badOwner = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            candidate, operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe { OwnerTrusted = false });
        Assert.Equal(BrokerTrustState.BrokerPresent, badOwner.TrustTier);
        Assert.False(badOwner.IsTrustedForRealElevation);

        // 3. Executable/directory ACL
        var badAcl = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            candidate, operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe { DirectoryAclProtected = false });
        Assert.Equal(BrokerTrustState.BrokerPresent, badAcl.TrustTier);
        Assert.False(badAcl.IsTrustedForRealElevation);

        // 4. Ancestor ACL
        var badAnc = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            candidate, operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe { AncestorsTrusted = false });
        Assert.Equal(BrokerTrustState.BrokerPresent, badAnc.TrustTier);
        Assert.False(badAnc.IsTrustedForRealElevation);

        // 5. Dependency ACL
        var badDep = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            candidate, operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe { DependenciesTrusted = false });
        Assert.Equal(BrokerTrustState.BrokerPresent, badDep.TrustTier);
        Assert.False(badDep.IsTrustedForRealElevation);

        // 6. Reparse-point handling
        var badReparse = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            candidate, operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe { HasReparsePoint = true });
        Assert.Equal(BrokerTrustState.BrokerPresent, badReparse.TrustTier);
        Assert.False(badReparse.IsTrustedForRealElevation);

        // 7. Untrusted writable paths
        var badWritable = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            candidate, operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe { WritableByStandardUsers = true });
        Assert.Equal(BrokerTrustState.BrokerPresent, badWritable.TrustTier);
        Assert.False(badWritable.IsTrustedForRealElevation);

        // 8. Missing trust information (missing SHA / missing executable)
        var missingSha = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            candidate, operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe { CanonicalSha256 = null });
        Assert.Equal(BrokerTrustState.BrokerPresent, missingSha.TrustTier);
        Assert.False(missingSha.IsTrustedForRealElevation);

        var missingExe = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            candidate, operatorQualificationComplete: false, environmentOverride: cleanEnv, workingDirectoryOverride: safeCwd,
            probe: new ControlledBrokerDeploymentProbe { ExecutableExists = false });
        Assert.Equal(BrokerTrustState.RealExecutionBlocked, missingExe.TrustTier);
        Assert.False(missingExe.IsTrustedForRealElevation);
    }
}
