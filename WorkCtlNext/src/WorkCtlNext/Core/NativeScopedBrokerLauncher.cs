using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

/// <summary>
/// Execution posture for NativeScopedBrokerLauncher.
/// ProductionBlocked keeps ordinary privileged execution fail-closed (no UAC).
/// RestrictedQualification permits elevated launch ONLY for the dedicated disposable qualification service
/// from a verified protected deployment.
/// ControlledNonElevatedTest permits real child-process + real Named Pipe IPC qualification without UAC
/// against an isolated in-memory mock service backend.
/// </summary>
public enum BrokerExecutionMode
{
    ProductionBlocked = 0,
    RestrictedQualification = 1,
    ControlledNonElevatedTest = 2
}

public sealed record BrokerLaunchOutcome(
    bool Launched,
    int? BrokerPid,
    long? BrokerCreationTicks,
    string StatusCode,
    string Message,
    BrokerResponse? Response,
    bool ExitVerified = false,
    int? BrokerExitCode = null)
{
    public string Status => StatusCode;
}

public sealed record BrokerSpawnedProcess(
    int ProcessId,
    long CreationTimeUtcTicks,
    Func<int, CancellationToken, Task<(bool Exited, int? ExitCode)>> WaitForExitAsync,
    Func<bool> CheckHasExited,
    Action DisposeHandle);

public sealed record BrokerSpawnResult(
    bool Success,
    BrokerSpawnedProcess? Process,
    string? ErrorStatus,
    string? ErrorMessage);

public interface IBrokerProcessSpawner
{
    BrokerSpawnResult Spawn(string brokerExecutablePath, string arguments, bool elevateViaRunAs);
}

public interface IScopedBrokerLauncher
{
    Task<BrokerLaunchOutcome> LaunchAndExecuteAsync(
        string brokerExecutablePath,
        BrokerRequest request,
        CancellationToken ct = default,
        BrokerProcessLifecycleCoordinator? lifecycle = null,
        string runId = "sc4-exec");
}

/// <summary>
/// Native Win32 ShellExecuteExW(runas) spawner for RestrictedQualification mode,
/// and non-elevated Process.Start spawner for ControlledNonElevatedTest mode.
/// </summary>

public interface IBrokerPipePeerVerifier
{
    bool VerifyConnectedServer(
        NamedPipeClientStream pipe,
        int expectedBrokerPid,
        long expectedBrokerCreationTicks,
        string expectedBrokerExecutablePath,
        string pipeName,
        out BrokerServerIdentity? serverIdentity,
        out string? failureReason);
}

public sealed class NativeWin32BrokerPipePeerVerifier : IBrokerPipePeerVerifier
{
    public bool VerifyConnectedServer(
        NamedPipeClientStream pipe,
        int expectedBrokerPid,
        long expectedBrokerCreationTicks,
        string expectedBrokerExecutablePath,
        string pipeName,
        out BrokerServerIdentity? serverIdentity,
        out string? failureReason)
    {
        if (!OperatingSystem.IsWindows())
        {
            serverIdentity = null;
            failureReason = "Broker server IPC peer verification requires Windows.";
            return false;
        }
        return IpcSecurity.TryVerifyConnectedBrokerServer(
            pipe, expectedBrokerPid, expectedBrokerCreationTicks, expectedBrokerExecutablePath, pipeName,
            out serverIdentity, out failureReason);
    }
}

public sealed class NativeWin32BrokerProcessSpawner : IBrokerProcessSpawner
{
    private const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040;
    private const uint SEE_MASK_NOASYNC = 0x00000100;
    private const int SW_SHOWNORMAL = 1;
    private const int ERROR_CANCELLED = 1223;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const uint STILL_ACTIVE = 259;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFOW
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIconOrMonitor;
        public nint hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFOW pExecInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetProcessId(nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(nint hProcess, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    public BrokerSpawnResult Spawn(string brokerExecutablePath, string arguments, bool elevateViaRunAs)
    {
        if (string.IsNullOrWhiteSpace(brokerExecutablePath) || !File.Exists(brokerExecutablePath))
            return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.VerificationUnavailable, "Broker executable not found.");

        if (!elevateViaRunAs)
            return SpawnNonElevated(brokerExecutablePath, arguments);

        if (!OperatingSystem.IsWindows())
            return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.VerificationUnavailable, "Elevated broker launch requires Windows.");

        var sei = new SHELLEXECUTEINFOW
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFOW>(),
            fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC,
            lpVerb = "runas",
            lpFile = brokerExecutablePath,
            lpParameters = arguments,
            lpDirectory = Path.GetDirectoryName(brokerExecutablePath),
            nShow = SW_SHOWNORMAL
        };

        if (!ShellExecuteExW(ref sei))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ERROR_CANCELLED)
                return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.CancelledBeforeAuthorization, "Operator cancelled or denied the UAC elevation prompt.");
            return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.VerificationUnavailable, $"ShellExecuteExW(runas) failed with Win32 error {err}.");
        }

        if (sei.hProcess == nint.Zero)
            return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.VerificationUnavailable, "ShellExecuteExW succeeded without returning a broker process handle.");

        nint hProc = sei.hProcess;
        int pid = unchecked((int)GetProcessId(hProc));
        if (pid <= 0 || !GetProcessTimes(hProc, out long ftCreate, out _, out _, out _))
        {
            CloseHandle(hProc);
            return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.VerificationUnavailable,
                "Failed to query authoritative native process identity (PID/creation time) for spawned broker; refusing to fabricate creation timestamp.");
        }
        long creationTicks = DateTime.FromFileTimeUtc(ftCreate).Ticks;

        int disposed = 0;
        var spawned = new BrokerSpawnedProcess(
            ProcessId: pid,
            CreationTimeUtcTicks: creationTicks,
            WaitForExitAsync: async (timeoutMs, ct) =>
            {
                int waited = 0;
                const int slice = 50;
                while (waited < timeoutMs)
                {
                    if (Volatile.Read(ref disposed) != 0)
                        return (false, null);
                    uint w = WaitForSingleObject(hProc, 0);
                    if (w == WAIT_OBJECT_0)
                    {
                        bool gotCode = GetExitCodeProcess(hProc, out uint code);
                        return (true, gotCode ? unchecked((int)code) : null);
                    }
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(slice, ct).ConfigureAwait(false);
                    waited += slice;
                }
                if (Volatile.Read(ref disposed) == 0 && WaitForSingleObject(hProc, 0) == WAIT_OBJECT_0)
                {
                    bool gotCode = GetExitCodeProcess(hProc, out uint code);
                    return (true, gotCode ? unchecked((int)code) : null);
                }
                return (false, null);
            },
            CheckHasExited: () =>
            {
                if (Volatile.Read(ref disposed) != 0) return false;
                if (WaitForSingleObject(hProc, 0) == WAIT_OBJECT_0) return true;
                return GetExitCodeProcess(hProc, out uint code) && code != STILL_ACTIVE;
            },
            DisposeHandle: () =>
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0 && hProc != nint.Zero)
                    CloseHandle(hProc);
            });

        return new BrokerSpawnResult(true, spawned, null, null);
    }

    private static BrokerSpawnResult SpawnNonElevated(string brokerExecutablePath, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = brokerExecutablePath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(brokerExecutablePath) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            Process? proc = Process.Start(psi);
            if (proc is null)
                return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.VerificationUnavailable, "Failed to start non-elevated broker child process.");

            int pid = proc.Id;
            long creationTicks;
            try { creationTicks = proc.StartTime.ToUniversalTime().Ticks; }
            catch (Exception ex)
            {
                try { proc.Dispose(); } catch { }
                return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.VerificationUnavailable,
                    $"Failed to query authoritative process creation time for spawned broker PID {pid}: {ex.Message}");
            }

            var spawned = new BrokerSpawnedProcess(
                ProcessId: pid,
                CreationTimeUtcTicks: creationTicks,
                WaitForExitAsync: async (timeoutMs, ct) =>
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    waitCts.CancelAfter(timeoutMs);
                    try
                    {
                        await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                        return (proc.HasExited, proc.HasExited ? proc.ExitCode : null);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return (proc.HasExited, proc.HasExited ? proc.ExitCode : null);
                    }
                },
                CheckHasExited: () =>
                {
                    try { return proc.HasExited; }
                    catch { return false; }
                },
                DisposeHandle: () =>
                {
                    try { proc.Dispose(); } catch { }
                });

            return new BrokerSpawnResult(true, spawned, null, null);
        }
        catch (Win32Exception ex)
        {
            return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.VerificationUnavailable, $"Non-elevated broker launch failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.VerificationUnavailable, $"Non-elevated broker launch failed: {ex.Message}");
        }
    }
}

/// <summary>
/// Actual SC.4 operator-gate broker launcher implementing:
/// - Fail-closed ProductionBlocked mode (default).
/// - Narrowly restricted RestrictedQualification mode (QualDisposableTestSvc + protected deployment + Win32 runas + real Named Pipe IPC).
/// - Non-elevated ControlledNonElevatedTest mode (real child process + real Named Pipe IPC + controlled mock backend).
/// - Immediate ownership registration upon spawn and verified child exit before marking ExitConfirmed.
/// </summary>
public enum BrokerTransmissionStage
{
    NoTransmissionAttempted = 0,
    TransmissionStarted = 1,
    CompleteTransmissionObserved = 2,
    BrokerResponseVerified = 3,
    OutcomeUnknown = 4
}

public sealed class NativeScopedBrokerLauncher : IScopedBrokerLauncher
{
    private readonly BrokerExecutionMode _mode;
    private readonly IBrokerProcessSpawner _spawner;
    private readonly Func<string, string>? _controlledTestArgsFactory;
    private readonly int _connectTimeoutMs;
    private readonly int _exitWaitTimeoutMs;
    private readonly int _responseTimeoutMs;
    private readonly BrokerDeploymentTrustHardening.IBrokerDeploymentProbe? _deploymentProbe;
    private readonly IBrokerPipePeerVerifier _peerVerifier;
    private readonly IReadOnlyDictionary<string, string?>? _environmentOverride;
    private readonly string? _workingDirectoryOverride;
    private readonly Func<NamedPipeClientStream, byte[], CancellationToken, Task>? _requestWriterOverride;

    public NativeScopedBrokerLauncher(
        BrokerExecutionMode mode = BrokerExecutionMode.ProductionBlocked,
        IBrokerProcessSpawner? spawner = null,
        Func<string, string>? controlledTestArgsFactory = null,
        int connectTimeoutMs = BrokerProtocolConstants.DefaultConnectTimeoutMs,
        int exitWaitTimeoutMs = BrokerProtocolConstants.DefaultExitWaitTimeoutMs,
        int responseTimeoutMs = BrokerProtocolConstants.DefaultResponseTimeoutMs,
        BrokerDeploymentTrustHardening.IBrokerDeploymentProbe? deploymentProbe = null,
        IBrokerPipePeerVerifier? peerVerifier = null,
        IReadOnlyDictionary<string, string?>? environmentOverride = null,
        string? workingDirectoryOverride = null,
        Func<NamedPipeClientStream, byte[], CancellationToken, Task>? requestWriterOverride = null)
    {
        _mode = mode;
        _spawner = spawner ?? new NativeWin32BrokerProcessSpawner();
        _controlledTestArgsFactory = controlledTestArgsFactory;
        _connectTimeoutMs = Math.Clamp(connectTimeoutMs, 250, 20000);
        _exitWaitTimeoutMs = Math.Clamp(exitWaitTimeoutMs, 250, 20000);
        _responseTimeoutMs = Math.Clamp(responseTimeoutMs, 250, BrokerProtocolConstants.MaxResponseTimeoutMs);
        _deploymentProbe = deploymentProbe;
        _peerVerifier = peerVerifier ?? new NativeWin32BrokerPipePeerVerifier();
        _environmentOverride = environmentOverride;
        _workingDirectoryOverride = workingDirectoryOverride;
        _requestWriterOverride = requestWriterOverride;
    }

    public BrokerExecutionMode Mode => _mode;
    public int ConnectTimeoutMs => _connectTimeoutMs;
    public int ResponseTimeoutMs => _responseTimeoutMs;
    public int ExitWaitTimeoutMs => _exitWaitTimeoutMs;
    public BrokerTransmissionStage LastTransmissionStage { get; private set; } = BrokerTransmissionStage.NoTransmissionAttempted;

    public async Task<BrokerLaunchOutcome> LaunchAndExecuteAsync(
        string brokerExecutablePath,
        BrokerRequest request,
        CancellationToken ct = default,
        BrokerProcessLifecycleCoordinator? lifecycle = null,
        string runId = "sc4-exec")
    {
        if (request is null)
        {
            return new BrokerLaunchOutcome(false, null, null, ServiceMutationOutcomeStatus.Blocked,
                "Broker request is null.", null);
        }

        if (_mode == BrokerExecutionMode.ProductionBlocked)
        {
            return new BrokerLaunchOutcome(
                Launched: false,
                StatusCode: ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                Message: "Real privileged broker execution remains disabled in ProductionBlocked mode until operator qualification is completed and explicitly enabled.",
                BrokerPid: null,
                BrokerCreationTicks: null,
                Response: null);
        }

        string pipeName = $"workctl_sc4_broker_{Guid.NewGuid():N}";
        bool elevateViaRunAs;
        string launchArgs;

        if (_mode == BrokerExecutionMode.RestrictedQualification)
        {
            if (!request.QualificationMode ||
                !string.Equals(request.CanonicalServiceName, BrokerProtocolConstants.QualificationServiceName, StringComparison.OrdinalIgnoreCase))
            {
                return new BrokerLaunchOutcome(
                    Launched: false,
                    StatusCode: ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                    Message: $"RestrictedQualification mode exclusively permits '{BrokerProtocolConstants.QualificationServiceName}' with QualificationMode=true.",
                    BrokerPid: null,
                    BrokerCreationTicks: null,
                    Response: null);
            }

            // OG-01: RestrictedQualification requires verified protected deployment metadata without marking live qualification complete.
            BrokerTrustAssessment trust = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(
                brokerExecutablePath,
                operatorQualificationComplete: false,
                environmentOverride: _environmentOverride,
                workingDirectoryOverride: _workingDirectoryOverride,
                probe: _deploymentProbe,
                restrictedQualificationRequested: true);
            if (!trust.ProtectedDeploymentMetadataVerified ||
                !trust.RestrictedQualificationEligible ||
                !trust.RestrictedQualificationAuthorized)
            {
                return new BrokerLaunchOutcome(
                    Launched: false,
                    StatusCode: ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                    Message: trust.UntrustedLocationReason ?? "Broker executable failed strict protected deployment metadata verification.",
                    BrokerPid: null,
                    BrokerCreationTicks: null,
                    Response: null);
            }

            elevateViaRunAs = true;
            launchArgs = $"--pipe {pipeName} --qualification-mode --interactive-confirm";
        }
        else
        {
            if (_controlledTestArgsFactory is null)
            {
                return new BrokerLaunchOutcome(
                    Launched: false,
                    StatusCode: ServiceMutationOutcomeStatus.VerificationUnavailable,
                    Message: "ControlledNonElevatedTest requires an explicit controlledTestArgsFactory.",
                    BrokerPid: null,
                    BrokerCreationTicks: null,
                    Response: null);
            }

            elevateViaRunAs = false;
            launchArgs = _controlledTestArgsFactory(pipeName);
        }

        BrokerSpawnResult spawn = _spawner.Spawn(brokerExecutablePath, launchArgs, elevateViaRunAs);
        if (!spawn.Success || spawn.Process is null)
        {
            return new BrokerLaunchOutcome(
                Launched: false,
                StatusCode: spawn.ErrorStatus ?? ServiceMutationOutcomeStatus.VerificationUnavailable,
                Message: spawn.ErrorMessage ?? "Failed to launch scoped elevation broker.",
                BrokerPid: null,
                BrokerCreationTicks: null,
                Response: null);
        }

        BrokerSpawnedProcess child = spawn.Process;
        // OG-06: Immediately register broker PID and creation ticks upon spawn; fail closed if ledger registration fails.
        bool ledgerRegistered = true;
        string? ledgerError = null;
        if (lifecycle is not null)
        {
            try
            {
                lifecycle.RegisterBrokerLaunch(runId, request.RequestId, child.ProcessId, child.CreationTimeUtcTicks, brokerExecutablePath);
            }
            catch (Exception ex)
            {
                ledgerRegistered = false;
                ledgerError = $"Broker lifecycle ledger registration failed: {ex.Message}";
            }
        }

        BrokerResponse? parsedResponse = null;
        string finalStatus = ServiceMutationOutcomeStatus.VerificationUnavailable;
        string finalMessage = ledgerError ?? "Broker IPC did not return a response.";

        LastTransmissionStage = BrokerTransmissionStage.NoTransmissionAttempted;
        if (ledgerRegistered)
        {
            BrokerTransmissionStage transmissionStage = BrokerTransmissionStage.NoTransmissionAttempted;
            try
            {
                using var pipeClient = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: pipeName,
                    direction: PipeDirection.InOut,
                    options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                bool connected = await ConnectWithChildLivenessCheckAsync(pipeClient, child, _connectTimeoutMs, ct).ConfigureAwait(false);
                if (!connected)
                {
                    finalStatus = child.CheckHasExited()
                        ? ServiceMutationOutcomeStatus.VerificationUnavailable
                        : ServiceMutationOutcomeStatus.Timeout;
                    finalMessage = child.CheckHasExited()
                        ? "Broker process exited before accepting the named pipe connection."
                        : "BROKER_IPC_CONNECT_TIMEOUT: Timed out waiting to connect to the scoped broker named pipe.";
                }
                else if (!_peerVerifier.VerifyConnectedServer(
                    pipeClient, child.ProcessId, child.CreationTimeUtcTicks, brokerExecutablePath, pipeName,
                    out _, out string? peerErr))
                {
                    // OG-05: Refuse to transmit ANY request bytes if connected pipe server identity does not match spawned broker.
                    finalStatus = ServiceMutationOutcomeStatus.Blocked;
                    finalMessage = $"IPC_SERVER_IDENTITY_MISMATCH: {peerErr ?? "Connected named pipe server identity verification failed."}";
                    try { pipeClient.Dispose(); } catch { }
                }
                else
                {
                    using var respCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    respCts.CancelAfter(_responseTimeoutMs);

                    byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(request);
                    // PF-04: Record TransmissionStarted BEFORE writing request bytes so flush/transport failure
                    // after delivery conservatively reports OUTCOME_UNKNOWN with zero silent retries.
                    transmissionStage = BrokerTransmissionStage.TransmissionStarted;
                    LastTransmissionStage = transmissionStage;
                    if (_requestWriterOverride is not null)
                    {
                        await _requestWriterOverride(pipeClient, reqBytes, respCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await BrokerIpcFraming.WriteFramedMessageAsync(pipeClient, reqBytes, respCts.Token).ConfigureAwait(false);
                        await pipeClient.FlushAsync(respCts.Token).ConfigureAwait(false);
                    }
                    transmissionStage = BrokerTransmissionStage.CompleteTransmissionObserved;
                    LastTransmissionStage = transmissionStage;

                    var (respBytes, readErr, readMsg) = await BrokerIpcFraming.ReadFramedMessageAsync(pipeClient, respCts.Token).ConfigureAwait(false);
                    if (respBytes is null || readErr is not null)
                    {
                        // OP-01 / PF-04: Response loss after transmission started can never be assumed unmutated; never silently retry.
                        transmissionStage = BrokerTransmissionStage.OutcomeUnknown;
                        LastTransmissionStage = transmissionStage;
                        finalStatus = ServiceMutationOutcomeStatus.OutcomeUnknown;
                        finalMessage = $"OUTCOME_UNKNOWN: Broker IPC response lost after request transmission ({readErr}: {readMsg}); inspect live SCM state before any retry.";
                    }
                    else
                    {
                        BrokerResponse? resp = JsonSerializer.Deserialize<BrokerResponse>(respBytes, BrokerIpcFraming.StrictJsonOptions);
                        if (resp is null)
                        {
                            transmissionStage = BrokerTransmissionStage.OutcomeUnknown;
                            LastTransmissionStage = transmissionStage;
                            finalStatus = ServiceMutationOutcomeStatus.OutcomeUnknown;
                            finalMessage = "OUTCOME_UNKNOWN: Broker returned a null response payload after request transmission.";
                        }
                        else if (!string.Equals(resp.RequestId, request.RequestId, StringComparison.Ordinal))
                        {
                            finalStatus = ServiceMutationOutcomeStatus.Blocked;
                            finalMessage = $"Broker response RequestId mismatch (expected '{request.RequestId}', got '{resp.RequestId}').";
                        }
                        else if (resp.ProtocolVersion != BrokerProtocolConstants.ProtocolVersion)
                        {
                            finalStatus = ServiceMutationOutcomeStatus.Blocked;
                            finalMessage = $"Broker response protocol version mismatch ({resp.ProtocolVersion}).";
                        }
                        else if (!string.Equals(resp.CanonicalServiceName, request.CanonicalServiceName, StringComparison.OrdinalIgnoreCase))
                        {
                            finalStatus = ServiceMutationOutcomeStatus.Blocked;
                            finalMessage = $"Broker response service mismatch (expected '{request.CanonicalServiceName}', got '{resp.CanonicalServiceName}').";
                        }
                        else
                        {
                            transmissionStage = BrokerTransmissionStage.BrokerResponseVerified;
                            LastTransmissionStage = transmissionStage;
                            parsedResponse = resp;
                            finalStatus = resp.Status;
                            finalMessage = resp.Message;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (transmissionStage >= BrokerTransmissionStage.TransmissionStarted)
                {
                    transmissionStage = BrokerTransmissionStage.OutcomeUnknown;
                    LastTransmissionStage = transmissionStage;
                    finalStatus = ServiceMutationOutcomeStatus.OutcomeUnknown;
                    finalMessage = "OUTCOME_UNKNOWN: Caller cancelled after broker request transmission; pipe closed to abort pre-dispatch confirmation, inspect live SCM state before retrying.";
                }
                else
                {
                    finalStatus = ServiceMutationOutcomeStatus.CancelledBeforeDispatch;
                    finalMessage = "Broker IPC operation was cancelled by caller before request transmission.";
                }
            }
            catch (OperationCanceledException)
            {
                if (transmissionStage >= BrokerTransmissionStage.TransmissionStarted)
                {
                    transmissionStage = BrokerTransmissionStage.OutcomeUnknown;
                    LastTransmissionStage = transmissionStage;
                    finalStatus = ServiceMutationOutcomeStatus.OutcomeUnknown;
                    finalMessage = $"OUTCOME_UNKNOWN: BROKER_IPC_RESPONSE_TIMEOUT after {_responseTimeoutMs}ms waiting for broker IPC response; pipe closed, inspect live SCM state before retrying.";
                }
                else
                {
                    finalStatus = ServiceMutationOutcomeStatus.Timeout;
                    finalMessage = $"BROKER_IPC_RESPONSE_TIMEOUT: Timed out after {_responseTimeoutMs}ms before broker request transmission.";
                }
            }
            catch (Exception ex)
            {
                if (transmissionStage >= BrokerTransmissionStage.TransmissionStarted)
                {
                    transmissionStage = BrokerTransmissionStage.OutcomeUnknown;
                    LastTransmissionStage = transmissionStage;
                    finalStatus = ServiceMutationOutcomeStatus.OutcomeUnknown;
                    finalMessage = $"OUTCOME_UNKNOWN: Broker IPC transport error after request transmission began: {ex.Message}";
                }
                else
                {
                    finalStatus = ServiceMutationOutcomeStatus.VerificationUnavailable;
                    finalMessage = $"Broker IPC transport error: {ex.Message}";
                }
            }
        }

        // GATE-07: Verify actual broker child exit before recording ExitConfirmed in lifecycle ledger.
        bool exitVerified = false;
        int? exitCode = null;
        try
        {
            var (exited, code) = await child.WaitForExitAsync(_exitWaitTimeoutMs, CancellationToken.None).ConfigureAwait(false);
            exitVerified = exited;
            exitCode = code;
            if (exitVerified)
                lifecycle?.RecordBrokerExited(request.RequestId, child.ProcessId, child.CreationTimeUtcTicks);
        }
        finally
        {
            child.DisposeHandle();
        }

        return new BrokerLaunchOutcome(
            Launched: true,
            StatusCode: finalStatus,
            Message: finalMessage,
            BrokerPid: child.ProcessId,
            BrokerCreationTicks: child.CreationTimeUtcTicks,
            Response: parsedResponse,
            ExitVerified: exitVerified,
            BrokerExitCode: exitCode);
    }

    private static async Task<bool> ConnectWithChildLivenessCheckAsync(
        NamedPipeClientStream client,
        BrokerSpawnedProcess child,
        int totalTimeoutMs,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < totalTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await client.ConnectAsync(150, ct).ConfigureAwait(false);
                return client.IsConnected;
            }
            catch (TimeoutException)
            {
                if (child.CheckHasExited())
                    return false;
            }
            catch (IOException)
            {
                if (child.CheckHasExited())
                    return false;
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
        return false;
    }
}

/// <summary>
/// Backwards-compatible default launcher facade that keeps ordinary production execution
/// in ProductionBlocked mode while allowing explicit RestrictedQualification opt-in.
/// </summary>
public sealed class OperatorGatedScopedBrokerLauncher : IScopedBrokerLauncher
{
    private readonly NativeScopedBrokerLauncher _inner;

    public OperatorGatedScopedBrokerLauncher(
        bool allowRealUacLaunch = false,
        IBrokerProcessSpawner? spawner = null)
    {
        _inner = new NativeScopedBrokerLauncher(
            mode: allowRealUacLaunch ? BrokerExecutionMode.RestrictedQualification : BrokerExecutionMode.ProductionBlocked,
            spawner: spawner);
    }

    public Task<BrokerLaunchOutcome> LaunchAndExecuteAsync(
        string brokerExecutablePath,
        BrokerRequest request,
        CancellationToken ct = default,
        BrokerProcessLifecycleCoordinator? lifecycle = null,
        string runId = "sc4-exec")
        => _inner.LaunchAndExecuteAsync(brokerExecutablePath, request, ct, lifecycle, runId);
}