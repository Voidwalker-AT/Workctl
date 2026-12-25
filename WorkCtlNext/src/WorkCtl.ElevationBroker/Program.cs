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
            Console.WriteLine("WorkCtl.ElevationBroker 1.0.0-sc4-oppath (single-operation scoped broker)");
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
            requireProtectedQualificationExecutable: true);

        BrokerResponse resp = await engine.ExecuteSingleOperationAsync(req, cts.Token, verifiedClient: clientId).ConfigureAwait(false);
        byte[] respBytes = JsonSerializer.SerializeToUtf8Bytes(resp);
        await BrokerIpcFraming.WriteFramedMessageAsync(pipe, respBytes, cts.Token).ConfigureAwait(false);
        return resp.Status == ServiceMutationOutcomeStatus.VerifiedDesiredState ? 0 : 1;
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

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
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
        var confirmProvider = new ControlledNonElevatedTestConfirmationProvider(confirmMode, confirmDelayMs);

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
            pinnedQualificationExeSha256: pinnedExeSha,
            requireProtectedQualificationExecutable: false);

        BrokerResponse resp = await engine.ExecuteSingleOperationAsync(req, cts.Token, verifiedClient: clientId).ConfigureAwait(false);
        await BrokerIpcFraming.WriteFramedMessageAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(resp), cts.Token).ConfigureAwait(false);
        await pipe.FlushAsync(cts.Token).ConfigureAwait(false);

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
            if (!string.Equals(canonicalServiceName, _serviceName, StringComparison.OrdinalIgnoreCase))
                return new ServiceDispatchResult(false, 1060, 0, "NOT_FOUND");
            _state = "Running";
            return new ServiceDispatchResult(true, 0, 0, "Started mock qualification service.");
        }

        public ServiceDispatchResult StopService(string canonicalServiceName)
        {
            if (!string.Equals(canonicalServiceName, _serviceName, StringComparison.OrdinalIgnoreCase))
                return new ServiceDispatchResult(false, 1060, 0, "NOT_FOUND");
            _state = "Stopped";
            return new ServiceDispatchResult(true, 0, 0, "Stopped mock qualification service.");
        }
    }
}
