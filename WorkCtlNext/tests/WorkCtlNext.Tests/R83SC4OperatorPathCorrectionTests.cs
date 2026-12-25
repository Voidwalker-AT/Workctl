using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83SC4OperatorPathCorrectionTests
{
    private static string ResolveCompiledBinary(string projectDirName, string exeName)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", projectDirName, $"{projectDirName}.csproj")))
            dir = dir.Parent;
        if (dir is null)
            throw new DirectoryNotFoundException($"Could not locate WorkCtlNext root for {projectDirName}.");
        string releasePath = Path.Combine(dir.FullName, "src", projectDirName, "bin", "Release", "net10.0-windows", exeName);
        if (File.Exists(releasePath)) return releasePath;
        string debugPath = Path.Combine(dir.FullName, "src", projectDirName, "bin", "Debug", "net10.0-windows", exeName);
        if (File.Exists(debugPath)) return debugPath;
        throw new FileNotFoundException($"Compiled binary not found for {projectDirName}/{exeName}.");
    }

    private static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private sealed class StubDeploymentProbe(bool valid, string? reason = null) : BrokerDeploymentTrustHardening.IBrokerDeploymentProbe
    {
        public BrokerTrustAssessment AssessBase(string? candidatePath) => new(
            IsTrustedForRealElevation: false,
            StatusCode: valid ? BrokerTrustState.DeploymentMetadataVerified : ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
            BrokerExecutablePath: candidatePath ?? @"C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe",
            ExecutableExists: true,
            InProtectedDirectory: valid,
            DirectoryAclProtected: valid,
            WritableByStandardUsers: !valid,
            UntrustedLocationReason: valid ? null : (reason ?? "Invalid deployment probe."),
            Prerequisites: valid ? [] : [reason ?? "Invalid deployment probe."]);

        public string? ComputeCanonicalSha256(string fullPath, out string? error)
        {
            error = valid ? null : "unavailable";
            return valid ? new string('a', 64) : null;
        }
        public bool HasReparsePointInChain(string fullPath) => !valid;
        public bool IsOwnerTrusted(string fullPath) => valid;
        public bool AreAncestorsTrusted(string directoryPath) => valid;
        public bool AreDependenciesTrusted(string directoryPath, ref bool reparseAbsent) => valid;
    }

    private sealed class RecordingSpawner : IBrokerProcessSpawner
    {
        public int SpawnCount { get; private set; }
        public bool LastElevateViaRunAs { get; private set; }
        public string LastArguments { get; private set; } = string.Empty;

        public BrokerSpawnResult Spawn(string brokerExecutablePath, string arguments, bool elevateViaRunAs)
        {
            SpawnCount++;
            LastElevateViaRunAs = elevateViaRunAs;
            LastArguments = arguments;
            return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.CancelledBeforeAuthorization,
                "Controlled spawner intercepted restricted launch adapter cleanly without real UAC.");
        }
    }

    private sealed class RejectingPeerVerifier(string reason) : IBrokerPipePeerVerifier
    {
        public bool VerifyConnectedServer(
            NamedPipeClientStream pipe, int expectedBrokerPid, long expectedBrokerCreationTicks,
            string expectedBrokerExecutablePath, string pipeName,
            out BrokerServerIdentity? serverIdentity, out string? failureReason)
        {
            serverIdentity = null;
            failureReason = reason;
            return false;
        }
    }

    private sealed class StubProcessRunner : IProcessRunner
    {
        public Task<SubprocessResult> RunAsync(string executable, IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(new SubprocessResult(0, string.Empty, string.Empty, 1, false, false, false));

        public Task<SubprocessResult> RunIsolatedAsync(string executable, IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout, IReadOnlyDictionary<string, string?> environmentOverrides, int maxOutputBytes, CancellationToken cancellationToken)
            => Task.FromResult(new SubprocessResult(0, string.Empty, string.Empty, 1, false, false, false));
    }

    private sealed class MockServiceBackend : INativeServiceControlBackend
    {
        public string ServiceName { get; set; } = BrokerProtocolConstants.QualificationServiceName;
        public string State { get; set; } = "Stopped";
        public string BinaryPath { get; set; }
        public string? ServiceAccount { get; set; } = BrokerProtocolConstants.ApprovedQualificationServiceAccount;
        public string StartupType { get; set; } = BrokerProtocolConstants.ApprovedQualificationStartupType;
        public string ServiceType { get; set; } = "WIN32_OWN_PROCESS";
        public string LaunchProtection { get; set; } = BrokerProtocolConstants.ApprovedQualificationLaunchProtection;
        public int NativeMutationCalls { get; private set; }
        public Action? OnInspect { get; set; }
        public Action? OnAfterStop { get; set; }

        public MockServiceBackend(string binaryPath) { BinaryPath = binaryPath; }

        public ServiceQueryResult InspectService(string canonicalServiceName)
        {
            OnInspect?.Invoke();
            if (!string.Equals(canonicalServiceName, ServiceName, StringComparison.OrdinalIgnoreCase))
                return new ServiceQueryResult(null, true, false, "NOT_FOUND");
            bool running = string.Equals(State, "Running", StringComparison.OrdinalIgnoreCase);
            string fp = string.IsNullOrWhiteSpace(ServiceAccount)
                ? string.Empty
                : Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
                    ServiceName, BinaryPath, ServiceAccount, StartupType, ServiceType, LaunchProtection, Array.Empty<string>());
            var rec = new Win32ElevationAndServiceInterop.RawExtendedServiceRecord(
                CanonicalServiceName: ServiceName,
                DisplayName: "Disposable Qualification Test Service (Mock)",
                CurrentState: State,
                RawCurrentState: running ? 4u : 1u,
                StartupType: StartupType,
                ServiceType: ServiceType,
                RawServiceType: ServiceType == "WIN32_SHARE_PROCESS" ? 0x20u : 0x10u,
                ProcessId: running ? 5050 : null,
                AcceptedControls: running ? new[] { "STOP", "SHUTDOWN" } : Array.Empty<string>(),
                Dependencies: Array.Empty<string>(),
                DependentServices: Array.Empty<Win32ElevationAndServiceInterop.RawDependentServiceRecord>(),
                ConfigAvailability: "AVAILABLE",
                DependentsAvailability: "AVAILABLE",
                CheckPoint: 0, WaitHintMs: 0, Win32ExitCode: 0, ServiceSpecificExitCode: 0, ServiceFlags: 0,
                RunsInSystemProcess: false,
                BinaryPath: BinaryPath,
                ServiceAccount: ServiceAccount,
                LaunchProtectionStatus: LaunchProtection,
                ConfigFingerprint: fp);
            return new ServiceQueryResult(rec, false, false, null);
        }

        public IReadOnlyList<Win32HardwareObservabilityInterop.RawServiceRecord> EnumerateServices() => [];
        public ServiceDispatchResult StartService(string canonicalServiceName) { NativeMutationCalls++; State = "Running"; return new(true, 0, 0, "Started"); }
        public ServiceDispatchResult StopService(string canonicalServiceName) { NativeMutationCalls++; State = "Stopped"; OnAfterStop?.Invoke(); return new(true, 0, 0, "Stopped"); }
    }

    private static BrokerRequest MakeRequest(
        string qualSvcExe,
        string cap = "svc.start",
        string op = "start",
        string svcName = BrokerProtocolConstants.QualificationServiceName,
        string state = "Stopped",
        bool qualificationMode = true,
        string? shaOverride = null,
        DateTimeOffset? expiresAtUtc = null,
        string? nonce = null)
    {
        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using var cur = Process.GetCurrentProcess();
        long ticks = cur.StartTime.ToUniversalTime().Ticks;
        string fp = Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
            svcName, qualSvcExe, BrokerProtocolConstants.ApprovedQualificationServiceAccount, "Manual", "WIN32_OWN_PROCESS", "NONE", Array.Empty<string>());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new BrokerRequest(
            ProtocolVersion: BrokerProtocolConstants.ProtocolVersion,
            RequestId: $"req-{Guid.NewGuid():N}",
            CapabilityId: cap,
            Operation: op,
            CanonicalServiceName: svcName,
            CallerUserSid: tok.UserSid ?? string.Empty,
            CallerSessionId: tok.SessionId,
            CallerPid: cur.Id,
            ExpectedCurrentState: state,
            ExpectedStartupType: "Manual",
            ExpectedServiceType: "WIN32_OWN_PROCESS",
            CreatedAtUtc: now,
            ExpiresAtUtc: expiresAtUtc ?? now.AddSeconds(60),
            Nonce: nonce ?? Guid.NewGuid().ToString("N"),
            ExpectedConsequences: [$"Transition {svcName} via {op}."],
            CallerCreationTicks: ticks,
            ExpectedBinaryPath: qualSvcExe,
            ExpectedServiceAccount: BrokerProtocolConstants.ApprovedQualificationServiceAccount,
            ExpectedLaunchProtectionStatus: "NONE",
            ExpectedConfigFingerprint: fp,
            QualificationMode: qualificationMode,
            ExpectedExecutableSha256: shaOverride ?? ComputeSha256(qualSvcExe));
    }

    [Fact]
    public async Task OG01_CircularQualificationGate_ValidProtectedDeploymentReachesRestrictedAdapter_InvalidAndGeneralProductionBlocked()
    {
        string qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string fakeBroker = @"C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe";

        // 1. Trust assessment separates all 5 orthogonal states without falsely marking live qualification complete.
        BrokerTrustAssessment trust = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            fakeBroker, operatorQualificationComplete: false,
            environmentOverride: new Dictionary<string, string?>(),
            workingDirectoryOverride: @"C:\Program Files\WorkCtl",
            probe: new StubDeploymentProbe(valid: true),
            restrictedQualificationRequested: true);

        Assert.True(trust.ProtectedDeploymentMetadataVerified);
        Assert.True(trust.RestrictedQualificationEligible);
        Assert.True(trust.RestrictedQualificationAuthorized);
        Assert.False(trust.LiveQualificationCompleted);
        Assert.False(trust.GeneralProductionExecutionAuthorized);
        Assert.False(trust.IsTrustedForRealElevation);

        // 2. Positive control: valid protected deployment reaches restricted launch adapter.
        var posSpawner = new RecordingSpawner();
        var posLauncher = new NativeScopedBrokerLauncher(
            mode: BrokerExecutionMode.RestrictedQualification,
            spawner: posSpawner,
            deploymentProbe: new StubDeploymentProbe(valid: true),
            environmentOverride: new Dictionary<string, string?>(),
            workingDirectoryOverride: @"C:\Program Files\WorkCtl");

        BrokerLaunchOutcome posOut = await posLauncher.LaunchAndExecuteAsync(fakeBroker, MakeRequest(qualSvcExe), TestContext.Current.CancellationToken);
        Assert.Equal(1, posSpawner.SpawnCount);
        Assert.True(posSpawner.LastElevateViaRunAs);
        Assert.Contains("--qualification-mode", posSpawner.LastArguments);
        Assert.Contains("--interactive-confirm", posSpawner.LastArguments);
        Assert.Equal(ServiceMutationOutcomeStatus.CancelledBeforeAuthorization, posOut.StatusCode);

        // 3. Negative control: invalid deployment NEVER reaches launch adapter.
        var negSpawner = new RecordingSpawner();
        var negLauncher = new NativeScopedBrokerLauncher(
            mode: BrokerExecutionMode.RestrictedQualification,
            spawner: negSpawner,
            deploymentProbe: new StubDeploymentProbe(valid: false, "Untrusted broker directory"),
            environmentOverride: new Dictionary<string, string?>(),
            workingDirectoryOverride: @"C:\Program Files\WorkCtl");

        BrokerLaunchOutcome negOut = await negLauncher.LaunchAndExecuteAsync(fakeBroker, MakeRequest(qualSvcExe), TestContext.Current.CancellationToken);
        Assert.Equal(0, negSpawner.SpawnCount);
        Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, negOut.StatusCode);

        // 4. General production execution remains blocked.
        var prodSpawner = new RecordingSpawner();
        var prodLauncher = new NativeScopedBrokerLauncher(mode: BrokerExecutionMode.ProductionBlocked, spawner: prodSpawner);
        BrokerLaunchOutcome prodOut = await prodLauncher.LaunchAndExecuteAsync(fakeBroker, MakeRequest(qualSvcExe, qualificationMode: false), TestContext.Current.CancellationToken);
        Assert.Equal(0, prodSpawner.SpawnCount);
        Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, prodOut.StatusCode);
    }

    [Fact]
    public async Task OG02_Sec11_ActualProductionCliEntryPoint_StartStopRestart_DualPeerIpc_AndLifecycleReconciliation()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl_oppath_cli_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string noncePath = Path.Combine(tempDir, "nonces.json");
            var initStore = new BrokerNonceStore(noncePath, requireProtectedStorage: false);
            Assert.True(initStore.InitializeProtectedStore().Succeeded);

            string ledgerPath = Path.Combine(tempDir, "ledger.json");
            var ledger = new ManagedProcessLifecycle.ProcessOwnershipLedger(ledgerPath);
            var lifecycle = new BrokerProcessLifecycleCoordinator(ledger);

            async Task<(int ExitCode, string Stdout)> RunCliAsync(string op, string initialState)
            {
                var mockBackend = new MockServiceBackend(qualSvcExe) { State = initialState };
                var launcher = new NativeScopedBrokerLauncher(
                    mode: BrokerExecutionMode.ControlledNonElevatedTest,
                    controlledTestArgsFactory: pipe =>
                        $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-nonce-store \"{noncePath}\" --controlled-require-established-nonce-store --controlled-mock-state {initialState} --controlled-mock-binary \"{qualSvcExe}\"");
                var svcControl = new NativeServiceControlService(
                    backend: mockBackend,
                    explicitBrokerPath: brokerExe,
                    brokerLifecycle: lifecycle,
                    qualificationBrokerLauncher: launcher);
                var dispatcher = new CapabilityDispatcher(new WorkctlPathsConfig(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath(), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)), new StubProcessRunner(), policyMode: DispatcherPolicyMode.ReadOnly, serviceControl: svcControl);
                using var swOut = new StringWriter();
                using var swErr = new StringWriter();
                var cli = new AgentCli(dispatcher, swOut, swErr);
                int rc = await cli.ExecuteAsync(["svc", op, BrokerProtocolConstants.QualificationServiceName, "--execute", "--qualify-disposable-service", "--json"], TestContext.Current.CancellationToken);
                return (rc, swOut.ToString());
            }

            // Positive Start
            var (rcStart, outStart) = await RunCliAsync("start", "Stopped");
            Assert.True(rcStart == 0, $"CLI start failed rc={rcStart}: {outStart}");
            Assert.Contains("VERIFIED_DESIRED_STATE", outStart);
            Assert.Empty(lifecycle.GetUnresolvedBrokers());

            // Positive Stop
            var (rcStop, outStop) = await RunCliAsync("stop", "Running");
            Assert.True(rcStop == 0, $"CLI stop failed rc={rcStop}: {outStop}");
            Assert.Contains("VERIFIED_DESIRED_STATE", outStop);
            Assert.Empty(lifecycle.GetUnresolvedBrokers());

            // Positive Restart
            var (rcRestart, outRestart) = await RunCliAsync("restart", "Running");
            Assert.True(rcRestart == 0, $"CLI restart failed rc={rcRestart}: {outRestart}");
            Assert.Contains("VERIFIED_DESIRED_STATE", outRestart);
            Assert.Empty(lifecycle.GetUnresolvedBrokers());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class ControlledPathExecutableVerifier(string approvedPath) : IQualificationExecutableVerifier
    {
        private readonly DefaultQualificationExecutableVerifier _inner = new();
        public QualificationExecutableVerificationResult Verify(string? rawServiceBinaryPath, string approvedExecutablePath, string? expectedSha256, bool requireProtectedStorage)
            => _inner.Verify(rawServiceBinaryPath, approvedPath, expectedSha256, requireProtectedStorage: false);
    }

    private sealed class ApproveConfirmProvider(Action? onConfirm = null) : IElevatedConfirmationProvider
    {
        public Task<ElevatedConfirmationDecision> ConfirmAsync(
            BrokerRequest request,
            Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
            IReadOnlyList<string> consequences,
            CancellationToken ct)
        {
            onConfirm?.Invoke();
            return Task.FromResult(new ElevatedConfirmationDecision(true, "CONTROLLED_CONFIRMATION_APPROVED", "Approved in test"));
        }
    }

    private sealed class UnverifiedExitLauncher : IScopedBrokerLauncher
    {
        public Task<BrokerLaunchOutcome> LaunchAndExecuteAsync(
            string brokerExecutablePath,
            BrokerRequest request,
            CancellationToken ct = default,
            BrokerProcessLifecycleCoordinator? lifecycle = null,
            string runId = "sc4-exec")
        {
            var resp = new BrokerResponse(
                BrokerProtocolConstants.ProtocolVersion, request.RequestId, "VERIFIED_DESIRED_STATE",
                true, true, request.CapabilityId, request.CanonicalServiceName, "Stopped", "STARTED",
                "Running", "VERIFIED_DESIRED_STATE", "NONE", false, null, null, 10, 0, 0, null, "ok", DateTimeOffset.UtcNow);
            return Task.FromResult(new BrokerLaunchOutcome(
                Launched: true, BrokerPid: 4242, BrokerCreationTicks: 1000,
                StatusCode: "BROKER_EXIT_UNVERIFIED",
                Message: "Broker process did not exit within bounded deadline.",
                Response: resp, ExitVerified: false, BrokerExitCode: null));
        }
    }

    private static BrokerRequest MakeQualRequest(string serviceName, string op, string? expectedSha, bool qualMode = true, string expectedState = "Stopped")
    {
        var now = DateTimeOffset.UtcNow;
        return new BrokerRequest(
            ProtocolVersion: BrokerProtocolConstants.ProtocolVersion,
            RequestId: Guid.NewGuid().ToString("N"),
            CapabilityId: $"svc.{op}",
            Operation: op,
            CanonicalServiceName: serviceName,
            CallerUserSid: "S-1-5-21-1000",
            CallerSessionId: 1,
            CallerPid: Environment.ProcessId,
            ExpectedCurrentState: expectedState,
            ExpectedStartupType: "Manual",
            ExpectedServiceType: "WIN32_OWN_PROCESS",
            CreatedAtUtc: now,
            ExpiresAtUtc: now.AddSeconds(45),
            Nonce: Guid.NewGuid().ToString("N"),
            ExpectedConsequences: [],
            QualificationMode: qualMode,
            ExpectedExecutableSha256: expectedSha);
    }

    // NEGATIVE CONTROLS 1 & 3: Invalid Deployment & Invalid Qualification Mode / CLI Misuse
    [Fact]
    public async Task NegControl_01_03_CliMisuse_And_InvalidDeployment_FailClosed()
    {
        var qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        var mockBackend = new MockServiceBackend(qualSvcExe);
        var svcControl = new NativeServiceControlService(backend: mockBackend, explicitBrokerPath: @"C:\Temp\untrusted\WorkCtl.ElevationBroker.exe");
        var dispatcher = new CapabilityDispatcher(new WorkctlPathsConfig(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath(), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)), new StubProcessRunner(), policyMode: DispatcherPolicyMode.ReadOnly, serviceControl: svcControl);

        async Task<(int Rc, string Out)> RunAsync(params string[] args)
        {
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            var cli = new AgentCli(dispatcher, swOut, swErr);
            int rc = await cli.ExecuteAsync(args, TestContext.Current.CancellationToken);
            return (rc, swOut.ToString() + swErr.ToString());
        }

        // Missing --execute
        var r1 = await RunAsync("svc", "start", BrokerProtocolConstants.QualificationServiceName, "--qualify-disposable-service", "--json");
        Assert.NotEqual(0, r1.Rc);
        Assert.Contains("--execute", r1.Out, StringComparison.OrdinalIgnoreCase);

        // --dry-run combined with --qualify-disposable-service
        var r2 = await RunAsync("svc", "start", BrokerProtocolConstants.QualificationServiceName, "--execute", "--dry-run", "--qualify-disposable-service", "--json");
        Assert.NotEqual(0, r2.Rc);
        Assert.Contains("--dry-run", r2.Out, StringComparison.OrdinalIgnoreCase);

        // Unapproved target via CLI
        var r3 = await RunAsync("svc", "start", "Spooler", "--execute", "--qualify-disposable-service", "--json");
        Assert.NotEqual(0, r3.Rc);
        Assert.Contains("QualDisposableTestSvc", r3.Out, StringComparison.OrdinalIgnoreCase);

        // Invalid deployment in RestrictedQualification mode
        var launcher = new NativeScopedBrokerLauncher(mode: BrokerExecutionMode.RestrictedQualification);
        var req = MakeQualRequest(BrokerProtocolConstants.QualificationServiceName, "start", ComputeSha256(qualSvcExe));
        var outcome = await launcher.LaunchAndExecuteAsync(@"C:\Temp\untrusted\WorkCtl.ElevationBroker.exe", req, TestContext.Current.CancellationToken);
        Assert.False(outcome.Launched);
        Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, outcome.StatusCode);
    }

    // NEGATIVE CONTROL 2 (OG-05): Unexpected Connected Broker IPC Peer Fails Closed Before Sending Request
    [Fact]
    public async Task NegControl_02_OG05_UnexpectedConnectedBrokerPeer_RejectedBeforeRequestSent()
    {
        var brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        var qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        var tempDir = Path.Combine(Path.GetTempPath(), "workctl_oppath_og05_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var noncePath = Path.Combine(tempDir, "nonces.json");
            var store = new BrokerNonceStore(noncePath, requireProtectedStorage: false, requireEstablishedStore: false);
            store.InitializeProtectedStore();

            var launcher = new NativeScopedBrokerLauncher(
                mode: BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-nonce-store \"{noncePath}\" --controlled-require-established-nonce-store --controlled-mock-state Stopped --controlled-mock-binary \"{qualSvcExe}\"",
                peerVerifier: new RejectingPeerVerifier("Simulated impostor named-pipe server PID"));

            var req = MakeQualRequest(BrokerProtocolConstants.QualificationServiceName, "start", ComputeSha256(qualSvcExe));
            var outcome = await launcher.LaunchAndExecuteAsync(brokerExe, req, TestContext.Current.CancellationToken);
            Assert.Null(outcome.Response);
            Assert.Equal(ServiceMutationOutcomeStatus.Blocked, outcome.StatusCode);
            Assert.Contains("impostor", outcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(outcome.ExitVerified);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // NEGATIVE CONTROL 4 (OG-04): Exclusive Broker-Side Qualification Scope
    [Fact]
    public async Task NegControl_04_OG04_BrokerExclusiveQualificationScope_RejectsGeneralAndUnapprovedTargets()
    {
        var qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        var sha = ComputeSha256(qualSvcExe);
        var tempDir = Path.Combine(Path.GetTempPath(), "workctl_oppath_og04_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var noncePath = Path.Combine(tempDir, "nonces.json");
            var store = new BrokerNonceStore(noncePath, requireProtectedStorage: false, requireEstablishedStore: false);
            store.InitializeProtectedStore();

            var backend = new MockServiceBackend(qualSvcExe) { State = "Stopped" };
            var verifier = new ControlledPathExecutableVerifier(qualSvcExe);
            var engine = new ScopedElevationBrokerEngine(
                backend, new ApproveConfirmProvider(), "S-1-5-21-1000", 1,
                persistentNonceStore: store,
                enforceExclusiveQualificationScope: true,
                qualificationExecutableVerifier: verifier);

            // General (QualificationMode=false) rejected
            var rGen = await engine.ExecuteSingleOperationAsync(MakeQualRequest(BrokerProtocolConstants.QualificationServiceName, "start", sha, qualMode: false), TestContext.Current.CancellationToken, enforceSingleOperationPerLaunch: false);
            Assert.False(rGen.Authorized);
            Assert.Equal("QUALIFICATION_SCOPE_VIOLATION", rGen.ErrorCode);

            // Unapproved target Spooler rejected
            var rSpool = await engine.ExecuteSingleOperationAsync(MakeQualRequest("Spooler", "start", sha, qualMode: true), TestContext.Current.CancellationToken, enforceSingleOperationPerLaunch: false);
            Assert.False(rSpool.Authorized);
            Assert.Equal("QUALIFICATION_SCOPE_VIOLATION", rSpool.ErrorCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // NEGATIVE CONTROLS 5 & 6 (OG-03): Executable Identity & Missing Metadata Fail Closed
    [Fact]
    public async Task NegControl_05_06_OG03_ExecutableIdentity_And_MissingMetadata_FailClosed()
    {
        var qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        var sha = ComputeSha256(qualSvcExe);
        var tempDir = Path.Combine(Path.GetTempPath(), "workctl_oppath_og03_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var noncePath = Path.Combine(tempDir, "nonces.json");
            var store = new BrokerNonceStore(noncePath, requireProtectedStorage: false, requireEstablishedStore: false);
            store.InitializeProtectedStore();
            var verifier = new ControlledPathExecutableVerifier(qualSvcExe);

            async Task<BrokerResponse> RunCaseAsync(string binaryPath, string? expectedSha, string? account = @"NT AUTHORITY\LocalService", string startup = "Manual")
            {
                var backend = new MockServiceBackend(binaryPath) { State = "Stopped", ServiceAccount = account, StartupType = startup };
                var engine = new ScopedElevationBrokerEngine(
                    backend, new ApproveConfirmProvider(), "S-1-5-21-1000", 1,
                    persistentNonceStore: store,
                    enforceExclusiveQualificationScope: true,
                    qualificationExecutableVerifier: verifier);
                return await engine.ExecuteSingleOperationAsync(MakeQualRequest(BrokerProtocolConstants.QualificationServiceName, "start", expectedSha) with { ExpectedStartupType = startup }, TestContext.Current.CancellationToken, enforceSingleOperationPerLaunch: false);
            }

            // Substring spoofing path -> rejected
            var rSpoof = await RunCaseAsync(@"C:\Temp\QualDisposableTestSvc.exe", sha);
            Assert.False(rSpoof.Authorized);
            Assert.Equal("QUALIFICATION_EXECUTABLE_LOCATION_MISMATCH", rSpoof.ErrorCode);

            // Extra command-line args -> rejected
            var rArgs = await RunCaseAsync($"\"{qualSvcExe}\" --evil", sha);
            Assert.False(rArgs.Authorized);
            Assert.Equal("QUALIFICATION_EXECUTABLE_PATH_INVALID", rArgs.ErrorCode);

            // Missing ExpectedExecutableSha256 -> rejected
            var rNoSha = await RunCaseAsync(qualSvcExe, null);
            Assert.False(rNoSha.Authorized);
            Assert.Equal("QUALIFICATION_EXECUTABLE_HASH_MISSING", rNoSha.ErrorCode);

            // Wrong SHA-256 -> rejected
            var rBadSha = await RunCaseAsync(qualSvcExe, new string('0', 64));
            Assert.False(rBadSha.Authorized);
            Assert.Equal("QUALIFICATION_EXECUTABLE_HASH_MISMATCH", rBadSha.ErrorCode);

            // Wrong service account -> rejected
            var rBadAcct = await RunCaseAsync(qualSvcExe, sha, account: "LocalSystem");
            Assert.False(rBadAcct.Authorized);
            Assert.Equal("QUALIFICATION_SERVICE_ACCOUNT_INVALID", rBadAcct.ErrorCode);

            // Wrong startup type -> rejected
            var rBadStart = await RunCaseAsync(qualSvcExe, sha, startup: "Automatic");
            Assert.False(rBadStart.Authorized);
            Assert.Equal("QUALIFICATION_SERVICE_STARTUP_INVALID", rBadStart.ErrorCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // NEGATIVE CONTROL 7 (OG-03): Post-Confirmation & Post-Stop Config Drift
    [Fact]
    public async Task NegControl_07_OG03_PostConfirmation_And_PostStop_Drift_FailClosed()
    {
        var qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        var sha = ComputeSha256(qualSvcExe);
        var tempDir = Path.Combine(Path.GetTempPath(), "workctl_oppath_drift_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var noncePath = Path.Combine(tempDir, "nonces.json");
            var store = new BrokerNonceStore(noncePath, requireProtectedStorage: false, requireEstablishedStore: false);
            store.InitializeProtectedStore();
            var verifier = new ControlledPathExecutableVerifier(qualSvcExe);

            // 1. Post-confirmation config drift
            var backend1 = new MockServiceBackend(qualSvcExe) { State = "Stopped" };
            var engine1 = new ScopedElevationBrokerEngine(
                backend1, new ApproveConfirmProvider(() => backend1.ServiceAccount = "LocalSystem"),
                "S-1-5-21-1000", 1, persistentNonceStore: store,
                enforceExclusiveQualificationScope: true, qualificationExecutableVerifier: verifier);
            var r1 = await engine1.ExecuteSingleOperationAsync(MakeQualRequest(BrokerProtocolConstants.QualificationServiceName, "start", sha), TestContext.Current.CancellationToken, enforceSingleOperationPerLaunch: false);
            Assert.False(r1.Authorized);
            Assert.Equal(0, backend1.NativeMutationCalls);

            // 2. Post-stop restart drift (binary changed after stop, before start)
            var backend2 = new MockServiceBackend(qualSvcExe) { State = "Running" };
            backend2.OnAfterStop = () => backend2.BinaryPath = @"C:\Temp\QualDisposableTestSvc.exe";
            var engine2 = new ScopedElevationBrokerEngine(
                backend2, new ApproveConfirmProvider(),
                "S-1-5-21-1000", 1, persistentNonceStore: store,
                enforceExclusiveQualificationScope: true, qualificationExecutableVerifier: verifier);
            var r2 = await engine2.ExecuteSingleOperationAsync(MakeQualRequest(BrokerProtocolConstants.QualificationServiceName, "restart", sha, expectedState: "Running"), TestContext.Current.CancellationToken, enforceSingleOperationPerLaunch: false);
            Assert.NotEqual("VERIFIED_DESIRED_STATE", r2.Status);
            Assert.Equal("Stopped", backend2.State);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // NEGATIVE CONTROLS 8 & 9 (OG-06): Bounded Confirmation Lifetime (Expired & Cancelled) Against Real Broker Binary
    [Fact]
    public async Task NegControl_08_09_OG06_BrokerConfirmation_ExpiredAndCancelled_ReturnPromptlyWithoutHanging()
    {
        var brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        var qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        var sha = ComputeSha256(qualSvcExe);
        var tempDir = Path.Combine(Path.GetTempPath(), "workctl_oppath_og06_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var noncePath = Path.Combine(tempDir, "nonces.json");
            var store = new BrokerNonceStore(noncePath, requireProtectedStorage: false, requireEstablishedStore: false);
            store.InitializeProtectedStore();

            // 1. Expired request against real compiled broker binary -> fails closed promptly
            var launcher1 = new NativeScopedBrokerLauncher(
                mode: BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-nonce-store \"{noncePath}\" --controlled-require-established-nonce-store --controlled-mock-state Stopped --controlled-mock-binary \"{qualSvcExe}\"");
            var expiredReq = MakeQualRequest(BrokerProtocolConstants.QualificationServiceName, "start", sha)
                with { CreatedAtUtc = DateTimeOffset.UtcNow.AddSeconds(-60), ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-5) };
            var sw = Stopwatch.StartNew();
            var expOut = await launcher1.LaunchAndExecuteAsync(brokerExe, expiredReq, TestContext.Current.CancellationToken);
            sw.Stop();
            Assert.NotNull(expOut.Response);
            Assert.False(expOut.Response!.Authorized);
            Assert.Equal("REQUEST_EXPIRED", expOut.Response.ErrorCode);
            Assert.True(expOut.ExitVerified);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));

            // 2. Cancelled confirmation against real compiled broker binary -> fails closed promptly
            var launcher2 = new NativeScopedBrokerLauncher(
                mode: BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm cancel --controlled-nonce-store \"{noncePath}\" --controlled-require-established-nonce-store --controlled-mock-state Stopped --controlled-mock-binary \"{qualSvcExe}\"");
            var validReq = MakeQualRequest(BrokerProtocolConstants.QualificationServiceName, "start", sha);
            sw.Restart();
            var cancelOut = await launcher2.LaunchAndExecuteAsync(brokerExe, validReq, TestContext.Current.CancellationToken);
            sw.Stop();
            Assert.NotNull(cancelOut.Response);
            Assert.False(cancelOut.Response!.Authorized);
            Assert.False(cancelOut.Response.ElevatedSideConfirmed);
            Assert.True(cancelOut.ExitVerified);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // NEGATIVE CONTROLS 10 & 11 (OG-07): Established Nonce Store & Replay Detection
    [Fact]
    public void NegControl_10_11_OG07_EstablishedNonceStore_Required_InitContract_And_ReplayRejected()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "workctl_oppath_og07_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var noncePath = Path.Combine(tempDir, "nonces.json");
            var strictStore = new BrokerNonceStore(noncePath, requireProtectedStorage: false, requireEstablishedStore: true);
            var now = DateTimeOffset.UtcNow;

            var missing = strictStore.TryConsumeNonce("a1b2c3d4e5f60718293a4b5c6d7e8f90", "req-001", "svc.start", BrokerProtocolConstants.QualificationServiceName, now.AddSeconds(45));
            Assert.False(missing.Accepted);
            Assert.Equal("NONCE_STORE_MISSING_ESTABLISHED", missing.ReasonCode);

            var init = strictStore.InitializeProtectedStore();
            Assert.True(init.Succeeded, init.Detail);
            Assert.True(File.Exists(noncePath));

            var first = strictStore.TryConsumeNonce("a1b2c3d4e5f60718293a4b5c6d7e8f90", "req-001", "svc.start", BrokerProtocolConstants.QualificationServiceName, now.AddSeconds(45));
            Assert.True(first.Accepted, first.Detail);

            var replay = strictStore.TryConsumeNonce("a1b2c3d4e5f60718293a4b5c6d7e8f90", "req-001", "svc.start", BrokerProtocolConstants.QualificationServiceName, now.AddSeconds(45));
            Assert.False(replay.Accepted);
            Assert.Equal("REPLAY_DETECTED", replay.ReasonCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // NEGATIVE CONTROL 12 (OG-02 / OG-06): Unverified Child Exit Must Never Report Success
    [Fact]
    public async Task NegControl_12_UnverifiedChildExit_CliReturnsNonZero()
    {
        var qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        var mockBackend = new MockServiceBackend(qualSvcExe) { State = "Stopped" };
        var svcControl = new NativeServiceControlService(
            backend: mockBackend,
            explicitBrokerPath: ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe"),
            qualificationBrokerLauncher: new UnverifiedExitLauncher());
        var dispatcher = new CapabilityDispatcher(new WorkctlPathsConfig(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath(), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)), new StubProcessRunner(), policyMode: DispatcherPolicyMode.ReadOnly, serviceControl: svcControl);
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var cli = new AgentCli(dispatcher, swOut, swErr);
        int rc = await cli.ExecuteAsync(["svc", "start", BrokerProtocolConstants.QualificationServiceName, "--execute", "--qualify-disposable-service", "--json"], TestContext.Current.CancellationToken);
        Assert.NotEqual(0, rc);
    }
}
