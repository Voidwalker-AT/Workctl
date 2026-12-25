using System.IO.Pipes;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;

namespace WorkCtl.ElevationBroker;

/// <summary>
/// Minimal, single-operation SC.4 / SC.4.1 / Operator-Gate scoped elevation broker.
/// - Executes at most one explicitly authorized typed service operation per launch, then exits.
/// - Enforces strict protected deployment trust, protected ProgramData nonce storage,
///   verified client identity binding, and trusted Win32 elevated confirmation (fail-closed by default).
/// - Also supports a strictly non-elevated --controlled-test-pipe mode (refuses to run if elevated)
///   against an isolated in-memory mock service backend for real process-boundary IPC qualification.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--version", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("WorkCtl.ElevationBroker 1.0.0-sc4-opgate (single-operation scoped broker)");
            return 0;
        }

        if (args.Contains("--self-check", StringComparer.OrdinalIgnoreCase))
        {
            var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
            var trust = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(Environment.ProcessPath);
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
                realElevationAllowed = trust.IsTrustedForRealElevation,
                protectedNonceStorePath = BrokerNonceStore.GetProtectedProductionStorePath(),
                qualificationServiceName = BrokerProtocolConstants.QualificationServiceName,
                qualificationServiceExe = BrokerProtocolConstants.QualificationServiceExeName,
                allowedCapabilities = BrokerProtocolConstants.AllowedCapabilities
            }));
            return 0;
        }

        string? controlledPipe = GetArgValue(args, "--controlled-test-pipe");
        if (!string.IsNullOrWhiteSpace(controlledPipe))
            return await RunControlledNonElevatedTestSliceAsync(args, controlledPipe).ConfigureAwait(false);

        string? pipeName = GetArgValue(args, "--pipe");
        if (string.IsNullOrWhiteSpace(pipeName) || !pipeName.StartsWith("workctl_sc4_broker_", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("BROKER_INVALID_INVOCATION: Expected '--pipe workctl_sc4_broker_<id>' or '--self-check'.");
            return 2;
        }

        bool qualificationMode = args.Contains("--qualification-mode", StringComparer.OrdinalIgnoreCase);
        bool interactiveConfirm = args.Contains("--interactive-confirm", StringComparer.OrdinalIgnoreCase);

        // SC41-01 / GATE-06: Strict protected deployment assessment before opening any elevated IPC channel.
        BrokerTrustAssessment deployment = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(Environment.ProcessPath);
        if (!deployment.IsTrustedForRealElevation)
        {
            Console.Error.WriteLine($"{ServiceMutationOutcomeStatus.BrokerRealElevationBlocked}: {deployment.UntrustedLocationReason ?? "Protected deployment required."}");
            return 3;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(BrokerProtocolConstants.MaxRequestLifetimeSeconds));
        var callerTok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using NamedPipeServerStream pipe = BrokerIpcFraming.CreateSingleUseBrokerPipe(pipeName);
        await pipe.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);

        // SC41-02: Verify connected client PID, creation ticks, SID, session, and integrity level.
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

        if (qualificationMode &&
            (!req.QualificationMode || !string.Equals(req.CanonicalServiceName, BrokerProtocolConstants.QualificationServiceName, StringComparison.OrdinalIgnoreCase)))
        {
            var denied = new BrokerResponse(
                ProtocolVersion: BrokerProtocolConstants.ProtocolVersion,
                RequestId: req.RequestId,
                Status: ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                Authorized: false,
                ElevatedSideConfirmed: false,
                CapabilityId: req.CapabilityId,
                CanonicalServiceName: req.CanonicalServiceName,
                PreActionState: null,
                NativeResult: "QUALIFICATION_SCOPE_VIOLATION",
                PostActionState: null,
                VerificationStatus: "NOT_EXECUTED",
                CancellationStatus: "NONE",
                PartialRestartFailed: false,
                StopStep: null,
                StartStep: null,
                DurationMs: 0,
                Win32Error: 0,
                ServiceSpecificError: 0,
                ErrorCode: "QUALIFICATION_SCOPE_VIOLATION",
                Message: $"Qualification mode strictly permits '{BrokerProtocolConstants.QualificationServiceName}' only.",
                CompletedAtUtc: DateTimeOffset.UtcNow);
            await BrokerIpcFraming.WriteFramedMessageAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(denied), cts.Token).ConfigureAwait(false);
            return 7;
        }

        // GATE-05: Protected ProgramData nonce store with strict owner/ACL/reparse enforcement.
        string protectedNoncePath = BrokerNonceStore.GetProtectedProductionStorePath();
        var nonceStore = new BrokerNonceStore(protectedNoncePath, requireProtectedStorage: true);

        // GATE-02: Fail-closed by default; interactive Win32 elevated confirmation only when explicitly requested.
        IElevatedConfirmationProvider confirmProvider = interactiveConfirm
            ? new Win32TrustedElevatedConfirmationProvider()
            : new FailClosedDenyingConfirmationProvider();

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
            });

        BrokerResponse resp = await engine.ExecuteSingleOperationAsync(req, cts.Token, verifiedClient: clientId).ConfigureAwait(false);
        byte[] respBytes = JsonSerializer.SerializeToUtf8Bytes(resp);
        await BrokerIpcFraming.WriteFramedMessageAsync(pipe, respBytes, cts.Token).ConfigureAwait(false);
        return resp.Status == ServiceMutationOutcomeStatus.VerifiedDesiredState ? 0 : 1;
    }

    private static async Task<int> RunControlledNonElevatedTestSliceAsync(string[] args, string pipeName)
    {
        // HARD SAFETY GUARD: Controlled non-elevated test mode MUST NEVER execute in an elevated token.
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
        string nonceStorePath = GetArgValue(args, "--controlled-nonce-store")
            ?? Path.Combine(Path.GetTempPath(), $"workctl_ctrl_nonce_{Guid.NewGuid():N}.json");
        string mockServiceName = GetArgValue(args, "--controlled-mock-service") ?? BrokerProtocolConstants.QualificationServiceName;
        string mockInitialState = GetArgValue(args, "--controlled-mock-state") ?? "Running";
        string mockBinary = GetArgValue(args, "--controlled-mock-binary")
            ?? $@"C:\Program Files\WorkCtl\Qualification\{BrokerProtocolConstants.QualificationServiceExeName}";
        string mockAccount = GetArgValue(args, "--controlled-mock-account") ?? "NT AUTHORITY\\LocalService";
        string mockLaunchProtection = GetArgValue(args, "--controlled-mock-protected") ?? "NONE";
        bool mockSharedHost = args.Contains("--controlled-mock-shared-host", StringComparer.OrdinalIgnoreCase);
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
            mockServiceName, mockInitialState, mockBinary, mockAccount, mockLaunchProtection, mockSharedHost);
        var nonceStore = new BrokerNonceStore(nonceStorePath, requireProtectedStorage: false);
        var confirmProvider = new ControlledNonElevatedTestConfirmationProvider(confirmMode);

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
            });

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
        private readonly string _launchProtection;
        private readonly bool _sharedHost;

        public ControlledInMemoryServiceBackend(
            string serviceName,
            string initialState,
            string binaryPath,
            string account,
            string launchProtection,
            bool sharedHost)
        {
            _serviceName = serviceName;
            _state = initialState;
            _binaryPath = binaryPath;
            _account = account;
            _launchProtection = launchProtection;
            _sharedHost = sharedHost;
        }

        public ServiceQueryResult InspectService(string canonicalServiceName)
        {
            if (!string.Equals(canonicalServiceName, _serviceName, StringComparison.OrdinalIgnoreCase))
                return new ServiceQueryResult(null, true, false, "NOT_FOUND");

            string svcType = _sharedHost ? "WIN32_SHARE_PROCESS" : "WIN32_OWN_PROCESS";
            uint rawSvcType = _sharedHost ? 0x20u : 0x10u;
            uint rawState = string.Equals(_state, "Running", StringComparison.OrdinalIgnoreCase) ? 4u : 1u;
            string fp = Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
                _serviceName, _binaryPath, _account, "Manual", svcType, _launchProtection, Array.Empty<string>());
            var rec = new Win32ElevationAndServiceInterop.RawExtendedServiceRecord(
                CanonicalServiceName: _serviceName,
                DisplayName: "Disposable Qualification Test Service (Mock)",
                CurrentState: _state,
                RawCurrentState: rawState,
                StartupType: "Manual",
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
                ServiceAccount: _account,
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