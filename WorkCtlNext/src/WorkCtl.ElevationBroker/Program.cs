using System.IO.Pipes;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;

namespace WorkCtl.ElevationBroker;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--version", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("WorkCtl.ElevationBroker 1.0.0-sc4-preflight (single-operation scoped broker)");
            return 0;
        }

        if (args.Contains("--self-check", StringComparer.OrdinalIgnoreCase))
        {
            var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
            var trust = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
                Environment.ProcessPath,
                operatorQualificationComplete: false,
                restrictedQualificationRequested: true);
            string protectedNoncePath = BrokerNonceStore.GetProtectedProductionStorePath();
            var nonceHealth = new BrokerNonceStore(protectedNoncePath, requireProtectedStorage: true, requireEstablishedStore: true).InspectHealth();
            string manifestPath = ResolveProductionFixtureManifestPath();
            var manifestCheck = DefaultQualificationExecutableVerifier.LoadAndVerifyManifest(manifestPath, requireProtectedStorage: true);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                broker = "WorkCtl.ElevationBroker",
                protocolVersion = BrokerProtocolConstants.ProtocolVersion,
                elevated = tok.IsElevated,
                verifiedElevated = tok.VerifiedIsElevated,
                integrity = tok.IntegrityLevel,
                tokenVerificationStatus = tok.VerificationStatus,
                trustState = trust.TrustTier,
                trustStatus = trust.StatusCode,
                canonicalSha256 = trust.CanonicalExecutableSha256,
                protectedDeploymentMetadataVerified = trust.ProtectedDeploymentMetadataVerified,
                restrictedQualificationEligible = trust.RestrictedQualificationEligible,
                restrictedQualificationAuthorized = trust.RestrictedQualificationAuthorized,
                liveQualificationCompleted = trust.LiveQualificationCompleted,
                generalProductionExecutionAuthorized = trust.GeneralProductionExecutionAuthorized,
                realElevationAllowed = trust.IsTrustedForRealElevation,
                protectedNonceStorePath = protectedNoncePath,
                protectedNonceStoreHealth = nonceHealth.ToString(),
                fixtureManifestPath = manifestPath,
                fixtureManifestLoaded = manifestCheck.Loaded,
                fixtureManifestStatus = manifestCheck.ReasonCode,
                qualificationServiceName = BrokerProtocolConstants.QualificationServiceName,
                approvedQualificationServiceExePath = BrokerProtocolConstants.ApprovedQualificationServiceExePath,
                approvedQualificationServiceAccount = BrokerProtocolConstants.ApprovedQualificationServiceAccount,
                allowedCapabilities = BrokerProtocolConstants.AllowedCapabilities
            }));
            return 0;
        }

        if (args.Contains("--init-nonce-store", StringComparer.OrdinalIgnoreCase))
        {
            var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
            if (!tok.IsElevated || tok.VerifiedIsElevated != true)
            {
                Console.Error.WriteLine("NONCE_STORE_INIT_REQUIRES_ELEVATION: --init-nonce-store must be executed by an administrator.");
                return 3;
            }
            BrokerTrustAssessment deployment = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
                Environment.ProcessPath,
                operatorQualificationComplete: false,
                restrictedQualificationRequested: true);
            if (!deployment.ProtectedDeploymentMetadataVerified || !deployment.RestrictedQualificationEligible)
            {
                Console.Error.WriteLine($"{ServiceMutationOutcomeStatus.BrokerRealElevationBlocked}: {deployment.UntrustedLocationReason ?? "Protected broker deployment required before initializing nonce store."}");
                return 3;
            }
            string protectedNoncePath = BrokerNonceStore.GetProtectedProductionStorePath();
            var store = new BrokerNonceStore(protectedNoncePath, requireProtectedStorage: true, requireEstablishedStore: false);
            NonceStoreInitResult initRes = store.InitializeProtectedStore();
            Console.WriteLine(JsonSerializer.Serialize(initRes));
            return initRes.Succeeded ? 0 : 8;
        }

        string? controlledPipe = GetArgValue(args, "--controlled-test-pipe");
        if (!string.IsNullOrWhiteSpace(controlledPipe))
            return await RunControlledNonElevatedTestSliceAsync(args, controlledPipe).ConfigureAwait(false);

        string? pipeName = GetArgValue(args, "--pipe");
        bool qualificationMode = args.Contains("--qualification-mode", StringComparer.OrdinalIgnoreCase);
        bool interactiveConfirm = args.Contains("--interactive-confirm", StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(pipeName) ||
            !pipeName.StartsWith("workctl_sc4_broker_", StringComparison.Ordinal) ||
            !qualificationMode ||
            !interactiveConfirm)
        {
            Console.Error.WriteLine("BROKER_INVALID_INVOCATION: Production broker requires '--pipe workctl_sc4_broker_<id> --qualification-mode --interactive-confirm'.");
            return 2;
        }

        BrokerTrustAssessment prodDeployment = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
            Environment.ProcessPath,
            operatorQualificationComplete: false,
            restrictedQualificationRequested: true);
        if (!prodDeployment.ProtectedDeploymentMetadataVerified ||
            !prodDeployment.RestrictedQualificationEligible ||
            !prodDeployment.RestrictedQualificationAuthorized)
        {
            Console.Error.WriteLine($"{ServiceMutationOutcomeStatus.BrokerRealElevationBlocked}: {prodDeployment.UntrustedLocationReason ?? "Protected broker deployment metadata verification required."}");
            return 3;
        }

        // OP-02: Load administrator-controlled qualification fixture manifest from protected broker deployment storage.
        string prodManifestPath = ResolveProductionFixtureManifestPath();
        QualificationManifestLoadResult manifestRes = DefaultQualificationExecutableVerifier.LoadAndVerifyManifest(
            prodManifestPath, requireProtectedStorage: true);
        if (!manifestRes.Loaded || manifestRes.Manifest is null)
        {
            Console.Error.WriteLine($"{manifestRes.ReasonCode}: {manifestRes.Detail}");
            return 7;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(BrokerProtocolConstants.MaxRequestLifetimeSeconds));
        var callerTok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using NamedPipeServerStream pipe = BrokerIpcFraming.CreateSingleUseBrokerPipe(pipeName);
        await pipe.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);

        string? failReason = null;
        if (!OperatingSystem.IsWindows() || !IpcSecurity.TryVerifyBrokerClient(pipe, out BrokerClientIdentity? clientId, out failReason) || clientId is null)
        {
            Console.Error.WriteLine($"IPC_CLIENT_VERIFICATION_FAILED: {failReason}");
            return 4;
        }

        var (frame, frameErr, frameMsg) = await BrokerIpcFraming.ReadFramedMessageAsync(pipe, cts.Token).ConfigureAwait(false);
        if (frame is null || frameErr is not null)
        {
            Console.Error.WriteLine($"IPC_FRAME_REJECTED: {frameErr}: {frameMsg}");
            return 5;
        }

        var (req, parseErr, parseMsg) = BrokerIpcFraming.TryParseStrictRequest(frame);
        if (req is null || parseErr is not null)
        {
            Console.Error.WriteLine($"IPC_PARSE_REJECTED: {parseErr}: {parseMsg}");
            return 6;
        }

        string prodNoncePath = BrokerNonceStore.GetProtectedProductionStorePath();
        var nonceStore = new BrokerNonceStore(prodNoncePath, requireProtectedStorage: true, requireEstablishedStore: true);
        IElevatedConfirmationProvider confirmProvider = new Win32TrustedElevatedConfirmationProvider();
        var engine = new ScopedElevationBrokerEngine(
            new Win32NativeServiceControlBackend(),
            confirmProvider,
            expectedCallerSid: callerTok.UserSid ?? string.Empty,
            expectedCallerSessionId: callerTok.SessionId,
            persistentNonceStore: nonceStore,
            explicitlyRegisteredDisposableServices: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { BrokerProtocolConstants.QualificationServiceName },
            liveCallerVerifier: static (pid, ticks) =>
            {
                bool ok = IpcSecurity.TryVerifyLiveProcessIdentity(pid, ticks, out string? err);
                return (ok, err);
            },
            enforceExclusiveQualificationScope: true,
            approvedQualificationExePath: BrokerProtocolConstants.ApprovedQualificationServiceExePath,
            pinnedQualificationExeSha256: manifestRes.Manifest.ExpectedExecutableSha256,
            requireProtectedQualificationExecutable: true,
            qualificationFixtureManifest: manifestRes.Manifest,
            requireIndependentFixtureTrust: true);

        // OP-01: Monitor client pipe disconnect while confirmation/execution is active.
        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        using var monitorStopCts = new CancellationTokenSource();
        Task monitorTask = MonitorClientPipeDisconnectAsync(pipe, opCts, monitorStopCts.Token);

        BrokerResponse resp;
        try
        {
            resp = await engine.ExecuteSingleOperationAsync(req, opCts.Token, verifiedClient: clientId).ConfigureAwait(false);
        }
        finally
        {
            monitorStopCts.Cancel();
            try { await monitorTask.ConfigureAwait(false); } catch { }
        }

        if (pipe.IsConnected && !opCts.IsCancellationRequested)
        {
            try
            {
                byte[] respBytes = JsonSerializer.SerializeToUtf8Bytes(resp);
                await BrokerIpcFraming.WriteFramedMessageAsync(pipe, respBytes, cts.Token).ConfigureAwait(false);
                await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
            }
            catch { }
        }
        return resp.Status == ServiceMutationOutcomeStatus.VerifiedDesiredState ? 0 : 1;
    }

    private static string ResolveProductionFixtureManifestPath()
    {
        string brokerDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        return Path.Combine(brokerDir, BrokerProtocolConstants.QualificationFixtureManifestFileName);
    }

    /// <summary>
    /// OP-01: Observes client named-pipe disconnect (EOF / IOException) during confirmation
    /// so the broker cancels confirmation and aborts before native service dispatch.
    /// </summary>
    private static async Task MonitorClientPipeDisconnectAsync(
        NamedPipeServerStream pipe,
        CancellationTokenSource opCts,
        CancellationToken monitorStop)
    {
        byte[] probe = new byte[1];
        try
        {
            int n = await pipe.ReadAsync(probe.AsMemory(0, 1), monitorStop).ConfigureAwait(false);
            if (!monitorStop.IsCancellationRequested)
            {
                // PF-04: Single-request protocol ? EOF (n == 0) indicates client disconnect, while any
                // unexpected additional bytes (n > 0) are a protocol violation. Either aborts pre-dispatch authorization.
                if (n > 0)
                    Console.Error.WriteLine("IPC_PROTOCOL_VIOLATION_UNEXPECTED_DATA: Unexpected additional bytes received on single-request pipe; aborting pre-dispatch authorization.");
                opCts.Cancel();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown of monitor once operation completes.
        }
        catch (IOException)
        {
            if (!monitorStop.IsCancellationRequested)
                opCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            if (!monitorStop.IsCancellationRequested)
                opCts.Cancel();
        }
    }

    private static async Task<int> RunControlledNonElevatedTestSliceAsync(string[] args, string pipeName)
    {
        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        if (tok.IsElevated || tok.VerifiedIsElevated == true)
        {
            Console.Error.WriteLine("CONTROLLED_TEST_MODE_FORBIDDEN_WHEN_ELEVATED");
            return 99;
        }

        if (!pipeName.StartsWith("workctl_sc4_broker_", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("CONTROLLED_INVALID_PIPE");
            return 2;
        }

        if (args.Contains("--controlled-exit-early", StringComparer.OrdinalIgnoreCase))
            return 42;

        string confirmMode = GetArgValue(args, "--controlled-confirm") ?? "deny";
        int confirmDelayMs = int.TryParse(GetArgValue(args, "--controlled-confirm-delay-ms"), out int cdm) ? Math.Clamp(cdm, 0, 15000) : 0;
        bool latePositiveAfterExpiry = args.Contains("--controlled-late-positive-after-expiry", StringComparer.OrdinalIgnoreCase);
        bool dropResponseAfterDispatch = args.Contains("--controlled-drop-response-after-dispatch", StringComparer.OrdinalIgnoreCase);
        string? mutationCountFile = GetArgValue(args, "--controlled-mutation-count-file");
        string? fixtureManifestPath = GetArgValue(args, "--controlled-fixture-manifest");
        bool requireIndependentManifest = args.Contains("--controlled-require-independent-manifest", StringComparer.OrdinalIgnoreCase);

        string nonceStorePath = GetArgValue(args, "--controlled-nonce-store")
            ?? Path.Combine(Path.GetTempPath(), $"workctl_ctrl_nonce_{Guid.NewGuid():N}.json");
        bool requireEstablishedNonce = args.Contains("--controlled-require-established-nonce-store", StringComparer.OrdinalIgnoreCase);
        string mockServiceName = GetArgValue(args, "--controlled-mock-service") ?? BrokerProtocolConstants.QualificationServiceName;
        string mockInitialState = GetArgValue(args, "--controlled-mock-state") ?? "Running";
        string mockBinary = GetArgValue(args, "--controlled-mock-binary")
            ?? BrokerProtocolConstants.ApprovedQualificationServiceExePath;
        string approvedExePath = GetArgValue(args, "--controlled-approved-exe-path") ?? mockBinary;
        string? pinnedExeSha = GetArgValue(args, "--controlled-expected-exe-sha256");
        string mockAccount = GetArgValue(args, "--controlled-mock-account") ?? BrokerProtocolConstants.ApprovedQualificationServiceAccount;
        string mockStartup = GetArgValue(args, "--controlled-mock-startup") ?? BrokerProtocolConstants.ApprovedQualificationStartupType;
        string mockLaunchProtection = GetArgValue(args, "--controlled-mock-protected") ?? BrokerProtocolConstants.ApprovedQualificationLaunchProtection;
        bool mockSharedHost = args.Contains("--controlled-mock-shared-host", StringComparer.OrdinalIgnoreCase);
        bool mockMissingMeta = args.Contains("--controlled-mock-missing-meta", StringComparer.OrdinalIgnoreCase);
        int hangAfterResponseMs = int.TryParse(GetArgValue(args, "--controlled-hang-ms"), out int hm) ? Math.Clamp(hm, 0, 15000) : 0;

        QualificationFixtureManifest? loadedManifest = null;
        if (!string.IsNullOrWhiteSpace(fixtureManifestPath))
        {
            var mRes = DefaultQualificationExecutableVerifier.LoadAndVerifyManifest(fixtureManifestPath, requireProtectedStorage: false);
            if (mRes.Loaded && mRes.Manifest is not null)
                loadedManifest = mRes.Manifest;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using NamedPipeServerStream pipe = BrokerIpcFraming.CreateSingleUseBrokerPipe(pipeName);
        await pipe.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);

        string? failReason = null;
        if (!OperatingSystem.IsWindows() || !IpcSecurity.TryVerifyBrokerClient(pipe, out BrokerClientIdentity? clientId, out failReason) || clientId is null)
        {
            Console.Error.WriteLine($"IPC_CLIENT_VERIFICATION_FAILED: {failReason}");
            return 4;
        }

        var (frame, frameErr, frameMsg) = await BrokerIpcFraming.ReadFramedMessageAsync(pipe, cts.Token).ConfigureAwait(false);
        if (frame is null || frameErr is not null)
        {
            Console.Error.WriteLine($"IPC_FRAME_REJECTED: {frameErr}: {frameMsg}");
            return 5;
        }

        var (req, parseErr, parseMsg) = BrokerIpcFraming.TryParseStrictRequest(frame);
        if (req is null || parseErr is not null)
        {
            Console.Error.WriteLine($"IPC_PARSE_REJECTED: {parseErr}: {parseMsg}");
            return 6;
        }

        var mockBackend = new ControlledInMemoryServiceBackend(
            mockServiceName, mockInitialState, mockBinary, mockAccount, mockStartup, mockLaunchProtection, mockSharedHost, mockMissingMeta);
        var nonceStore = new BrokerNonceStore(nonceStorePath, requireProtectedStorage: false, requireEstablishedStore: requireEstablishedNonce);
        var confirmProvider = new ControlledNonElevatedTestConfirmationProvider(confirmMode, confirmDelayMs, bypassProviderExpiryCheck: latePositiveAfterExpiry);

        var engine = new ScopedElevationBrokerEngine(
            mockBackend,
            confirmProvider,
            expectedCallerSid: tok.UserSid ?? string.Empty,
            expectedCallerSessionId: tok.SessionId,
            persistentNonceStore: nonceStore,
            explicitlyRegisteredDisposableServices: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { BrokerProtocolConstants.QualificationServiceName },
            liveCallerVerifier: static (pid, ticks) =>
            {
                bool ok = IpcSecurity.TryVerifyLiveProcessIdentity(pid, ticks, out string? err);
                return (ok, err);
            },
            enforceExclusiveQualificationScope: true,
            approvedQualificationExePath: approvedExePath,
            pinnedQualificationExeSha256: loadedManifest?.ExpectedExecutableSha256 ?? pinnedExeSha,
            requireProtectedQualificationExecutable: false,
            qualificationFixtureManifest: loadedManifest,
            requireIndependentFixtureTrust: requireIndependentManifest);

        using var opCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        using var monitorStopCts = new CancellationTokenSource();
        Task monitorTask = MonitorClientPipeDisconnectAsync(pipe, opCts, monitorStopCts.Token);

        BrokerResponse resp;
        try
        {
            resp = await engine.ExecuteSingleOperationAsync(req, opCts.Token, verifiedClient: clientId).ConfigureAwait(false);
        }
        finally
        {
            monitorStopCts.Cancel();
            try { await monitorTask.ConfigureAwait(false); } catch { }
            if (!string.IsNullOrWhiteSpace(mutationCountFile))
            {
                try
                {
                    File.WriteAllText(mutationCountFile, JsonSerializer.Serialize(new
                    {
                        mutationCalls = mockBackend.MutationCallCount,
                        startCalls = mockBackend.StartCallCount,
                        stopCalls = mockBackend.StopCallCount,
                        finalState = mockBackend.CurrentState,
                        opCancelled = opCts.IsCancellationRequested
                    }));
                }
                catch { }
            }
        }

        if (!dropResponseAfterDispatch && pipe.IsConnected && !opCts.IsCancellationRequested)
        {
            try
            {
                await BrokerIpcFraming.WriteFramedMessageAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(resp), cts.Token).ConfigureAwait(false);
                await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        if (hangAfterResponseMs > 0)
            await Task.Delay(hangAfterResponseMs, CancellationToken.None).ConfigureAwait(false);

        return resp.Status == ServiceMutationOutcomeStatus.VerifiedDesiredState ? 0 : 1;
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private sealed class ControlledInMemoryServiceBackend : INativeServiceControlBackend
    {
        private readonly string _serviceName;
        private string _state;
        private readonly string _binaryPath;
        private readonly string _account;
        private readonly string _startup;
        private readonly string _launchProtection;
        private readonly bool _sharedHost;
        private readonly bool _missingMeta;
        private int _startCalls;
        private int _stopCalls;

        public int StartCallCount => Volatile.Read(ref _startCalls);
        public int StopCallCount => Volatile.Read(ref _stopCalls);
        public int MutationCallCount => StartCallCount + StopCallCount;
        public string CurrentState => _state;

        public ControlledInMemoryServiceBackend(
            string serviceName, string initialState, string binaryPath, string account,
            string startup, string launchProtection, bool sharedHost, bool missingMeta)
        {
            _serviceName = serviceName;
            _state = initialState;
            _binaryPath = binaryPath;
            _account = account;
            _startup = startup;
            _launchProtection = launchProtection;
            _sharedHost = sharedHost;
            _missingMeta = missingMeta;
        }

        public ServiceQueryResult InspectService(string canonicalServiceName)
        {
            if (!string.Equals(canonicalServiceName, _serviceName, StringComparison.OrdinalIgnoreCase))
                return new ServiceQueryResult(null, true, false, "NOT_FOUND");

            string svcType = _sharedHost ? "WIN32_SHARE_PROCESS" : "WIN32_OWN_PROCESS";
            uint rawSvcType = _sharedHost ? 0x20u : 0x10u;
            uint rawState = string.Equals(_state, "Running", StringComparison.OrdinalIgnoreCase) ? 4u : 1u;
            string? account = _missingMeta ? null : _account;
            string fp = _missingMeta
                ? string.Empty
                : Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
                    _serviceName, _binaryPath, _account, _startup, svcType, _launchProtection, Array.Empty<string>());
            var rec = new Win32ElevationAndServiceInterop.RawExtendedServiceRecord(
                CanonicalServiceName: _serviceName,
                DisplayName: "Disposable Qualification Test Service (Mock)",
                CurrentState: _state,
                RawCurrentState: rawState,
                StartupType: _startup,
                ServiceType: svcType,
                RawServiceType: rawSvcType,
                ProcessId: rawState == 4u ? 4242 : null,
                AcceptedControls: rawState == 4u ? new[] { "STOP", "SHUTDOWN" } : Array.Empty<string>(),
                Dependencies: Array.Empty<string>(),
                DependentServices: Array.Empty<Win32ElevationAndServiceInterop.RawDependentServiceRecord>(),
                ConfigAvailability: "AVAILABLE",
                DependentsAvailability: "AVAILABLE",
                CheckPoint: 0,
                WaitHintMs: 0,
                Win32ExitCode: 0,
                ServiceSpecificExitCode: 0,
                ServiceFlags: 0,
                RunsInSystemProcess: false,
                BinaryPath: _binaryPath,
                ServiceAccount: account,
                LaunchProtectionStatus: _launchProtection,
                ConfigFingerprint: fp);
            return new ServiceQueryResult(rec, false, false, null);
        }

        public IReadOnlyList<Win32HardwareObservabilityInterop.RawServiceRecord> EnumerateServices()
            => Array.Empty<Win32HardwareObservabilityInterop.RawServiceRecord>();

        public ServiceDispatchResult StartService(string canonicalServiceName)
        {
            Interlocked.Increment(ref _startCalls);
            if (!string.Equals(canonicalServiceName, _serviceName, StringComparison.OrdinalIgnoreCase))
                return new ServiceDispatchResult(false, 1060, 0, "NOT_FOUND");
            _state = "Running";
            return new ServiceDispatchResult(true, 0, 0, "Started mock qualification service.");
        }

        public ServiceDispatchResult StopService(string canonicalServiceName)
        {
            Interlocked.Increment(ref _stopCalls);
            if (!string.Equals(canonicalServiceName, _serviceName, StringComparison.OrdinalIgnoreCase))
                return new ServiceDispatchResult(false, 1060, 0, "NOT_FOUND");
            _state = "Stopped";
            return new ServiceDispatchResult(true, 0, 0, "Stopped mock qualification service.");
        }
    }
}
