using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// WorkCtl R8.3 SC.4 Operator-Gate Implementation Closure verification suite.
/// Covers GATE-01 through GATE-08 plus Section 13 decisive non-elevated process-boundary vertical slice
/// over real WorkCtl.ElevationBroker.exe child processes and real Windows Named Pipe IPC (0 UAC, 0 real SCM mutations).
/// </summary>
public sealed class R83SC4OperatorGateClosureTests
{
    private static string ResolveCompiledBinary(string projectDirName, string exeName)
    {
        // Locate relative to test assembly output: .../tests/WorkCtlNext.Tests/bin/<Config>/net10.0/
        string baseDir = AppContext.BaseDirectory;
        DirectoryInfo? dir = new(baseDir);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "WorkCtlNext.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        string releasePath = Path.Combine(dir!.FullName, "src", projectDirName, "bin", "Release", "net10.0-windows", exeName);
        if (File.Exists(releasePath)) return releasePath;
        string debugPath = Path.Combine(dir.FullName, "src", projectDirName, "bin", "Debug", "net10.0-windows", exeName);
        if (File.Exists(debugPath)) return debugPath;
        throw new FileNotFoundException($"Compiled binary not found for {projectDirName}/{exeName}. Checked {releasePath} and {debugPath}.");
    }

    private static BrokerRequest MakeQualificationRequest(
        string capabilityId = "svc.stop",
        string operation = "stop",
        string serviceName = BrokerProtocolConstants.QualificationServiceName,
        string expectedState = "Running",
        string? expectedBinary = null,
        string? expectedAccount = "NT AUTHORITY\\LocalService",
        string? expectedLaunchProtection = "NONE",
        string? expectedFingerprint = null,
        bool qualificationMode = true,
        DateTimeOffset? expiresAtUtc = null,
        string? nonce = null)
    {
        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using Process cur = Process.GetCurrentProcess();
        long creationTicks = cur.StartTime.ToUniversalTime().Ticks;
        string binPath = expectedBinary ?? ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string? exeSha = null;
        if (File.Exists(binPath))
        {
            using var fs = File.OpenRead(binPath);
            exeSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
        }
        string fp = expectedFingerprint ?? Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
            serviceName, binPath, expectedAccount, "Manual", "WIN32_OWN_PROCESS", expectedLaunchProtection ?? "NONE", Array.Empty<string>());

        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new BrokerRequest(
            ProtocolVersion: BrokerProtocolConstants.ProtocolVersion,
            RequestId: $"req-{Guid.NewGuid():N}",
            CapabilityId: capabilityId,
            Operation: operation,
            CanonicalServiceName: serviceName,
            CallerUserSid: tok.UserSid ?? string.Empty,
            CallerSessionId: tok.SessionId,
            CallerPid: Environment.ProcessId,
            ExpectedCurrentState: expectedState,
            ExpectedStartupType: "Manual",
            ExpectedServiceType: "WIN32_OWN_PROCESS",
            CreatedAtUtc: now,
            ExpiresAtUtc: expiresAtUtc ?? now.AddSeconds(60),
            Nonce: nonce ?? Guid.NewGuid().ToString("N"),
            ExpectedConsequences: new[] { $"Transition {serviceName} via {operation}." },
            CallerCreationTicks: creationTicks,
            PipeInstanceId: null,
            ExpectedBinaryPath: binPath,
            ExpectedServiceAccount: expectedAccount,
            ExpectedLaunchProtectionStatus: expectedLaunchProtection,
            ExpectedConfigFingerprint: fp,
            QualificationMode: qualificationMode,
            ExpectedExecutableSha256: exeSha);
    }

    [Fact]
    public async Task GATE01_GATE07_DecisiveVerticalSlice_RealBrokerChildProcess_StopStartRestart_AndLifecycleVerification()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl_opgate_vs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string noncePath = Path.Combine(tempDir, "nonces.json");
            string ledgerPath = Path.Combine(tempDir, "ledger.json");
            var ledger = new ManagedProcessLifecycle.ProcessOwnershipLedger(ledgerPath);
            var lifecycle = new BrokerProcessLifecycleCoordinator(ledger);

            // 1. Positive control: svc.stop on Running QualDisposableTestSvc over real Named Pipe IPC
            var stopLauncher = new NativeScopedBrokerLauncher(
                mode: BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-nonce-store \"{noncePath}\" --controlled-mock-state Running --controlled-mock-binary \"{qualSvcExe}\"");

            BrokerRequest stopReq = MakeQualificationRequest("svc.stop", "stop", expectedState: "Running");
            BrokerLaunchOutcome stopOut = await stopLauncher.LaunchAndExecuteAsync(brokerExe, stopReq, TestContext.Current.CancellationToken, lifecycle, "opgate-vs");

            Assert.True(stopOut.Launched, stopOut.Message);
            Assert.NotNull(stopOut.BrokerPid);
            Assert.NotEqual(Environment.ProcessId, stopOut.BrokerPid);
            Assert.True(stopOut.ExitVerified);
            Assert.True(stopOut.BrokerExitCode == 0, $"Expected exit 0, got {stopOut.BrokerExitCode}: status={stopOut.StatusCode} err={stopOut.Response?.ErrorCode} msg={stopOut.Message}");
            Assert.NotNull(stopOut.Response);
            Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, stopOut.Response!.Status);
            Assert.True(stopOut.Response.Authorized);
            Assert.True(stopOut.Response.ElevatedSideConfirmed);
            Assert.Equal("Stopped", stopOut.Response.PostActionState);
            Assert.Empty(lifecycle.GetUnresolvedBrokers());

            // 2. Positive control: svc.start on Stopped QualDisposableTestSvc
            var startLauncher = new NativeScopedBrokerLauncher(
                mode: BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-nonce-store \"{noncePath}\" --controlled-mock-state Stopped --controlled-mock-binary \"{qualSvcExe}\"");

            BrokerRequest startReq = MakeQualificationRequest("svc.start", "start", expectedState: "Stopped");
            BrokerLaunchOutcome startOut = await startLauncher.LaunchAndExecuteAsync(brokerExe, startReq, TestContext.Current.CancellationToken, lifecycle, "opgate-vs");
            Assert.True(startOut.Launched, startOut.Message);
            Assert.True(startOut.ExitVerified);
            Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, startOut.Response!.Status);
            Assert.Equal("Running", startOut.Response.PostActionState);

            // 3. Positive control: svc.restart on Running QualDisposableTestSvc
            BrokerRequest restartReq = MakeQualificationRequest("svc.restart", "restart", expectedState: "Running");
            BrokerLaunchOutcome restartOut = await stopLauncher.LaunchAndExecuteAsync(brokerExe, restartReq, TestContext.Current.CancellationToken, lifecycle, "opgate-vs");
            Assert.True(restartOut.Launched, restartOut.Message);
            Assert.True(restartOut.ExitVerified);
            Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, restartOut.Response!.Status);
            Assert.Equal("Running", restartOut.Response.PostActionState);
            Assert.Empty(lifecycle.GetUnresolvedBrokers());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GATE01_DecisiveVerticalSlice_NegativeControls_DenyCancelExpiryReplayDriftEarlyExitHang()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualSvcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl_opgate_neg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string noncePath = Path.Combine(tempDir, "nonces.json");
            string ledgerPath = Path.Combine(tempDir, "ledger.json");
            var ledger = new ManagedProcessLifecycle.ProcessOwnershipLedger(ledgerPath);
            var lifecycle = new BrokerProcessLifecycleCoordinator(ledger);

            // A. Confirmation denied
            var denyLauncher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm deny --controlled-nonce-store \"{noncePath}\" --controlled-mock-binary \"{qualSvcExe}\"");
            BrokerLaunchOutcome denyOut = await denyLauncher.LaunchAndExecuteAsync(brokerExe, MakeQualificationRequest(), TestContext.Current.CancellationToken, lifecycle);
            Assert.True(denyOut.Launched);
            Assert.True(denyOut.ExitVerified);
            Assert.NotNull(denyOut.Response);
            Assert.Equal(ServiceMutationOutcomeStatus.Blocked, denyOut.Response!.Status);
            Assert.Equal("ELEVATED_CONFIRMATION_DENIED", denyOut.Response.ErrorCode);
            Assert.False(denyOut.Response.ElevatedSideConfirmed);

            // B. Confirmation cancelled
            var cancelLauncher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm cancel --controlled-nonce-store \"{noncePath}\" --controlled-mock-binary \"{qualSvcExe}\"");
            BrokerLaunchOutcome cancelOut = await cancelLauncher.LaunchAndExecuteAsync(brokerExe, MakeQualificationRequest(), TestContext.Current.CancellationToken, lifecycle);
            Assert.True(cancelOut.ExitVerified);
            Assert.Equal(ServiceMutationOutcomeStatus.Blocked, cancelOut.Response!.Status);
            Assert.Equal("ELEVATED_CONFIRMATION_CANCELLED", cancelOut.Response.ErrorCode);

            // C. Expired request rejected even with approve
            var approveLauncher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-nonce-store \"{noncePath}\" --controlled-mock-binary \"{qualSvcExe}\"");
            BrokerRequest expiredReq = MakeQualificationRequest(expiresAtUtc: DateTimeOffset.UtcNow.AddSeconds(-5));
            BrokerLaunchOutcome expiredOut = await approveLauncher.LaunchAndExecuteAsync(brokerExe, expiredReq, TestContext.Current.CancellationToken, lifecycle);
            Assert.True(expiredOut.ExitVerified);
            Assert.Equal(ServiceMutationOutcomeStatus.Blocked, expiredOut.Response!.Status);
            Assert.False(expiredOut.Response.Authorized);

            // D. Cross-launch nonce replay across two real broker processes
            string sharedNonce = $"replay-{Guid.NewGuid():N}";
            BrokerRequest firstReq = MakeQualificationRequest(nonce: sharedNonce);
            BrokerLaunchOutcome firstOut = await approveLauncher.LaunchAndExecuteAsync(brokerExe, firstReq, TestContext.Current.CancellationToken, lifecycle);
            Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, firstOut.Response!.Status);

            BrokerRequest replayReq = MakeQualificationRequest(nonce: sharedNonce);
            BrokerLaunchOutcome replayOut = await approveLauncher.LaunchAndExecuteAsync(brokerExe, replayReq, TestContext.Current.CancellationToken, lifecycle);
            Assert.Equal(ServiceMutationOutcomeStatus.Blocked, replayOut.Response!.Status);
            Assert.Contains("REPLAY", replayOut.Response.ErrorCode ?? replayOut.Response.Message, StringComparison.OrdinalIgnoreCase);

            // E. Config/binary drift rejected over real IPC
            BrokerRequest driftReq = MakeQualificationRequest(expectedBinary: @"C:\Tampered\Other.exe");
            BrokerLaunchOutcome driftOut = await approveLauncher.LaunchAndExecuteAsync(brokerExe, driftReq, TestContext.Current.CancellationToken, lifecycle);
            Assert.Equal(ServiceMutationOutcomeStatus.Blocked, driftOut.Response!.Status);

            // F. Shared-host & Launch-protected services blocked over real IPC
            var sharedLauncher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-nonce-store \"{noncePath}\" --controlled-mock-shared-host");
            BrokerLaunchOutcome sharedOut = await sharedLauncher.LaunchAndExecuteAsync(brokerExe, MakeQualificationRequest(), TestContext.Current.CancellationToken, lifecycle);
            Assert.Equal(ServiceMutationOutcomeStatus.Blocked, sharedOut.Response!.Status);

            var pplLauncher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-nonce-store \"{noncePath}\" --controlled-mock-protected WINDOWS_LIGHT");
            BrokerLaunchOutcome pplOut = await pplLauncher.LaunchAndExecuteAsync(brokerExe, MakeQualificationRequest(), TestContext.Current.CancellationToken, lifecycle);
            Assert.Equal(ServiceMutationOutcomeStatus.Blocked, pplOut.Response!.Status);

            // G. Unexpected early broker exit before pipe connect
            var earlyExitLauncher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe => $"--controlled-test-pipe {pipe} --controlled-exit-early",
                connectTimeoutMs: 2000);
            BrokerLaunchOutcome earlyOut = await earlyExitLauncher.LaunchAndExecuteAsync(brokerExe, MakeQualificationRequest(), TestContext.Current.CancellationToken, lifecycle);
            Assert.True(earlyOut.Launched);
            Assert.True(earlyOut.ExitVerified);
            Assert.Equal(42, earlyOut.BrokerExitCode);
            Assert.Equal(ServiceMutationOutcomeStatus.VerificationUnavailable, earlyOut.StatusCode);

            // H. Hanging child process: ExitVerified=false, remains Active in ledger, ReconcileOutstandingBrokers terminates it
            var hangLauncher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-nonce-store \"{noncePath}\" --controlled-hang-ms 8000",
                exitWaitTimeoutMs: 350);
            BrokerLaunchOutcome hangOut = await hangLauncher.LaunchAndExecuteAsync(brokerExe, MakeQualificationRequest(), TestContext.Current.CancellationToken, lifecycle);
            Assert.True(hangOut.Launched);
            Assert.False(hangOut.ExitVerified);
            Assert.NotEmpty(lifecycle.GetUnresolvedBrokers());
            var cleaned = lifecycle.ReconcileOutstandingBrokers(waitTimeoutMs: 2000);
            Assert.NotEmpty(cleaned);
            Assert.Empty(lifecycle.GetUnresolvedBrokers());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GATE04_QualDisposableTestSvc_SelfCheck_VerifiesMinimalZeroSideEffectContract()
    {
        string svcExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        var psi = new ProcessStartInfo
        {
            FileName = svcExe,
            Arguments = "--self-check",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using Process proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);

        using JsonDocument doc = JsonDocument.Parse(stdout);
        JsonElement root = doc.RootElement;
        Assert.Equal(BrokerProtocolConstants.QualificationServiceName, root.GetProperty("serviceName").GetString());
        Assert.Equal(BrokerProtocolConstants.QualificationServiceExeName, root.GetProperty("executableName").GetString());
        Assert.Equal("WIN32_OWN_PROCESS", root.GetProperty("serviceType").GetString());
        Assert.False(root.GetProperty("networkAccess").GetBoolean());
        Assert.False(root.GetProperty("filesystemMutation").GetBoolean());
        Assert.False(root.GetProperty("registryMutation").GetBoolean());
        Assert.False(root.GetProperty("selfInstall").GetBoolean());
    }

    [Fact]
    public void GATE05_BrokerNonceStore_ProtectedPath_NullRejection_AndMissingEstablishedStore()
    {
        string prodPath = BrokerNonceStore.GetProtectedProductionStorePath();
        Assert.Contains("ProgramData", prodPath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Local", prodPath, StringComparison.OrdinalIgnoreCase);

        string tempDir = Path.Combine(Path.GetTempPath(), $"workctl_nonce_gate05_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // User-writable temp path rejected when requireProtectedStorage=true
            string tempNonceFile = Path.Combine(tempDir, "unprotected.json");
            var protectedStore = new BrokerNonceStore(tempNonceFile, requireProtectedStorage: true);
            NonceConsumptionResult rProt = protectedStore.TryConsumeNonce("valid-nonce-00000001", "req-1", "S-1-5-21-1", "svc.stop", DateTimeOffset.UtcNow.AddSeconds(30));
            Assert.False(rProt.Accepted);
            Assert.Equal("NONCE_STORE_UNPROTECTED_STORAGE", rProt.ReasonCode);

            // Serialized literal JSON "null" rejected fail-closed
            string nullFile = Path.Combine(tempDir, "null.json");
            File.WriteAllText(nullFile, "null");
            var nullStore = new BrokerNonceStore(nullFile, requireProtectedStorage: false);
            NonceConsumptionResult rNull = nullStore.TryConsumeNonce("valid-nonce-00000002", "req-2", "S-1-5-21-1", "svc.stop", DateTimeOffset.UtcNow.AddSeconds(30));
            Assert.False(rNull.Accepted);
            Assert.Equal("NONCE_STORE_CORRUPTED", rNull.ReasonCode);

            // Malformed entry rejected fail-closed
            string badEntryFile = Path.Combine(tempDir, "bad_entry.json");
            File.WriteAllText(badEntryFile, "{\"entries\":[{\"nonce\":\"\",\"expiresAtUtc\":\"not-a-date\"}]}");
            var badEntryStore = new BrokerNonceStore(badEntryFile, requireProtectedStorage: false);
            NonceConsumptionResult rBad = badEntryStore.TryConsumeNonce("valid-nonce-00000003", "req-3", "S-1-5-21-1", "svc.stop", DateTimeOffset.UtcNow.AddSeconds(30));
            Assert.False(rBad.Accepted);
            Assert.Equal("NONCE_STORE_CORRUPTED", rBad.ReasonCode);

            // Missing established store rejected when requireEstablishedStore=true
            string missingFile = Path.Combine(tempDir, "deleted_established.json");
            var establishedStore = new BrokerNonceStore(missingFile, requireProtectedStorage: false, requireEstablishedStore: true);
            NonceConsumptionResult rMiss = establishedStore.TryConsumeNonce("valid-nonce-00000004", "req-4", "S-1-5-21-1", "svc.stop", DateTimeOffset.UtcNow.AddSeconds(30));
            Assert.False(rMiss.Accepted);
            Assert.Equal("NONCE_STORE_MISSING_ESTABLISHED", rMiss.ReasonCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void GATE06_AclAtomicRights_AndTrustedAdminSidAllowlist()
    {
        if (!OperatingSystem.IsWindows()) return;

        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var trustedInstaller = new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

        // ReadAndExecute + Synchronize for non-admin SIDs is NOT writable
        Assert.False(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(
            FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, users));
        Assert.False(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(
            FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, everyone));

        // Any atomic write/ACL right for non-admin SIDs IS flagged as writable
        Assert.True(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(FileSystemRights.WriteData, users));
        Assert.True(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(FileSystemRights.AppendData, authUsers));
        Assert.True(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(FileSystemRights.Delete, everyone));
        Assert.True(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(FileSystemRights.ChangePermissions, users));
        Assert.True(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(FileSystemRights.TakeOwnership, authUsers));

        // Trusted admin SIDs with FullControl are permitted
        Assert.False(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(FileSystemRights.FullControl, admins));
        Assert.False(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(FileSystemRights.FullControl, system));
        Assert.False(BrokerDeploymentTrustHardening.IsAclWritableByNonAdminsForMaskAndSid(FileSystemRights.FullControl, trustedInstaller));
    }

    [Fact]
    public async Task GATE07_ProductionBlocked_AndRestrictedQualificationScopeGuards()
    {
        var prodLauncher = new NativeScopedBrokerLauncher(BrokerExecutionMode.ProductionBlocked);
        BrokerLaunchOutcome prodOut = await prodLauncher.LaunchAndExecuteAsync(
            @"C:\Program Files\WorkCtl\WorkCtl.ElevationBroker.exe",
            MakeQualificationRequest(), TestContext.Current.CancellationToken);
        Assert.False(prodOut.Launched);
        Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, prodOut.StatusCode);

        // RestrictedQualification rejects non-qualification service names without invoking spawner
        var qualLauncher = new NativeScopedBrokerLauncher(BrokerExecutionMode.RestrictedQualification);
        BrokerLaunchOutcome badTarget = await qualLauncher.LaunchAndExecuteAsync(
            @"C:\Program Files\WorkCtl\WorkCtl.ElevationBroker.exe",
            MakeQualificationRequest(serviceName: "Spooler", qualificationMode: true), TestContext.Current.CancellationToken);
        Assert.False(badTarget.Launched);
        Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, badTarget.StatusCode);

        // RestrictedQualification rejects untrusted executable location without invoking UAC spawner
        BrokerLaunchOutcome badPath = await qualLauncher.LaunchAndExecuteAsync(
            Path.Combine(Path.GetTempPath(), "WorkCtl.ElevationBroker.exe"),
            MakeQualificationRequest(), TestContext.Current.CancellationToken);
        Assert.False(badPath.Launched);
        Assert.Equal(ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, badPath.StatusCode);
    }

    [Fact]
    public void GATE03_GATE08_LaunchProtection_SharedHost_AndConfigFingerprintDrift()
    {
        var baseRec = new Win32ElevationAndServiceInterop.RawExtendedServiceRecord(
            CanonicalServiceName: BrokerProtocolConstants.QualificationServiceName,
            DisplayName: "Disposable Qualification Test Service",
            CurrentState: "Running",
            RawCurrentState: 4u,
            StartupType: "Manual",
            ServiceType: "WIN32_OWN_PROCESS",
            RawServiceType: 0x10u,
            ProcessId: 4242,
            AcceptedControls: new[] { "STOP" },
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
            BinaryPath: @"C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe",
            ServiceAccount: "NT AUTHORITY\\LocalService",
            LaunchProtectionStatus: "WINDOWS_LIGHT",
            ConfigFingerprint: "fp-test");

        // Launch-protected service MUST be blocked
        var pplEval = ServiceProtectionPolicy.Evaluate(
            baseRec,
            launchProtectionStatus: "WINDOWS_LIGHT",
            rejectSharedHostProcess: true);
        Assert.False(pplEval.Allowed);
        Assert.Equal("LAUNCH_PROTECTED", pplEval.Classification);

        // Shared-host service MUST be blocked when rejectSharedHostProcess=true
        var sharedRec = baseRec with { ServiceType = "WIN32_SHARE_PROCESS", RawServiceType = 0x20u, LaunchProtectionStatus = "NONE" };
        var sharedEval = ServiceProtectionPolicy.Evaluate(
            sharedRec,
            launchProtectionStatus: "NONE",
            rejectSharedHostProcess: true);
        Assert.False(sharedEval.Allowed);
        Assert.Contains("SHARE", sharedEval.ReasonCode, StringComparison.OrdinalIgnoreCase);

        var cleanRec = baseRec with { LaunchProtectionStatus = "NONE" };
        var cleanEval = ServiceProtectionPolicy.Evaluate(cleanRec, launchProtectionStatus: "NONE", rejectSharedHostProcess: true, explicitlyRegisteredDisposableServices: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { BrokerProtocolConstants.QualificationServiceName });
        Assert.True(cleanEval.Allowed, cleanEval.ReasonMessage);

        // Config fingerprint changes whenever binary path, account, or launch protection changes
        string fp1 = Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
            "QualDisposableTestSvc", @"C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe",
            "NT AUTHORITY\\LocalService", "Manual", "WIN32_OWN_PROCESS", "NONE", Array.Empty<string>());
        string fp2 = Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
            "QualDisposableTestSvc", @"C:\Tampered\QualDisposableTestSvc.exe",
            "NT AUTHORITY\\LocalService", "Manual", "WIN32_OWN_PROCESS", "NONE", Array.Empty<string>());
        string fp3 = Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
            "QualDisposableTestSvc", @"C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe",
            "LocalSystem", "Manual", "WIN32_OWN_PROCESS", "NONE", Array.Empty<string>());
        Assert.NotEqual(fp1, fp2);
        Assert.NotEqual(fp1, fp3);
    }
}