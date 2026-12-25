using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// WorkCtl R8.3 SC.4 Final Operator Preflight qualification suite (OP-01, OP-02, OP-03, OP-05, OP-06).
/// Executes strictly without real UAC, without installing services, and without touching Program Files.
/// </summary>
public sealed class R83SC4FinalOperatorPreflightTests
{
    private static string ResolveCompiledBinary(string projectFolder, string exeName)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            string candidate = Path.Combine(dir, "src", projectFolder, "bin", "Release", "net10.0-windows", exeName);
            if (File.Exists(candidate)) return candidate;
            string debugCand = Path.Combine(dir, "src", projectFolder, "bin", "Debug", "net10.0-windows", exeName);
            if (File.Exists(debugCand)) return debugCand;
            string? parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || parent == dir) break;
            dir = parent;
        }
        throw new FileNotFoundException($"Could not locate compiled binary '{exeName}' under '{projectFolder}'.");
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static BrokerRequest CreateLiveCallerRequest(
        string capabilityId, string operation, string expectedState, string binaryPath, string? expectedSha256, TimeSpan lifetime)
    {
        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using Process cur = Process.GetCurrentProcess();
        long ticks = cur.StartTime.ToUniversalTime().Ticks;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string fp = Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
            BrokerProtocolConstants.QualificationServiceName, binaryPath,
            BrokerProtocolConstants.ApprovedQualificationServiceAccount,
            BrokerProtocolConstants.ApprovedQualificationStartupType,
            "WIN32_OWN_PROCESS", BrokerProtocolConstants.ApprovedQualificationLaunchProtection, Array.Empty<string>());

        return new BrokerRequest(
            BrokerProtocolConstants.ProtocolVersion, $"req-{Guid.NewGuid():N}", capabilityId, operation,
            BrokerProtocolConstants.QualificationServiceName, tok.UserSid ?? string.Empty, tok.SessionId, cur.Id,
            expectedState, BrokerProtocolConstants.ApprovedQualificationStartupType, "WIN32_OWN_PROCESS",
            now, now.Add(lifetime), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            ["Controlled preflight qualification test."], ticks, null, binaryPath,
            BrokerProtocolConstants.ApprovedQualificationServiceAccount,
            BrokerProtocolConstants.ApprovedQualificationLaunchProtection, fp, true, expectedSha256);
    }

    private static int ReadMutationCallCount(string countFilePath)
    {
        Assert.True(File.Exists(countFilePath), $"Expected controlled mutation count file at '{countFilePath}'.");
        using var doc = JsonDocument.Parse(File.ReadAllText(countFilePath));
        return doc.RootElement.GetProperty("mutationCalls").GetInt32();
    }

    private static string WriteFixtureManifest(string manifestPath, string qualExePath, string? exeShaOverride = null, string? dllShaOverride = null)
    {
        string dir = Path.GetDirectoryName(qualExePath)!;
        string exeSha = exeShaOverride ?? ComputeFileSha256(qualExePath);
        var requiredFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["QualDisposableTestSvc.exe"] = exeSha,
            ["QualDisposableTestSvc.dll"] = dllShaOverride ?? ComputeFileSha256(Path.Combine(dir, "QualDisposableTestSvc.dll")),
            ["QualDisposableTestSvc.deps.json"] = ComputeFileSha256(Path.Combine(dir, "QualDisposableTestSvc.deps.json")),
            ["QualDisposableTestSvc.runtimeconfig.json"] = ComputeFileSha256(Path.Combine(dir, "QualDisposableTestSvc.runtimeconfig.json"))
        };
        var manifest = new QualificationFixtureManifest(
            "1.0", BrokerProtocolConstants.QualificationServiceName, Path.GetFullPath(qualExePath), exeSha,
            BrokerProtocolConstants.ApprovedQualificationServiceAccount, BrokerProtocolConstants.ApprovedQualificationStartupType,
            "WIN32_OWN_PROCESS", BrokerProtocolConstants.ApprovedQualificationLaunchProtection, requiredFiles);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest));
        return exeSha;
    }

    [Fact]
    public void OP01_DefaultLifecycleDeadlines_AreCoherentAndBounded()
    {
        var launcher = new NativeScopedBrokerLauncher(BrokerExecutionMode.RestrictedQualification);
        Assert.Equal(BrokerProtocolConstants.DefaultConnectTimeoutMs, launcher.ConnectTimeoutMs);
        Assert.Equal(BrokerProtocolConstants.DefaultResponseTimeoutMs, launcher.ResponseTimeoutMs);
        Assert.Equal(BrokerProtocolConstants.DefaultExitWaitTimeoutMs, launcher.ExitWaitTimeoutMs);
        int confirmMs = (int)Win32TrustedElevatedConfirmationProvider.DefaultMaxConfirmationLifetime.TotalMilliseconds;
        Assert.Equal(BrokerProtocolConstants.DefaultConfirmationTimeoutMs, confirmMs);
        Assert.True(launcher.ResponseTimeoutMs >= confirmMs + BrokerProtocolConstants.DefaultOperationExecutionBudgetMs);
        Assert.True(launcher.ResponseTimeoutMs < BrokerProtocolConstants.MaxRequestLifetimeSeconds * 1000);
    }

    [Fact]
    public async Task OP01_Control1_ClientDisconnectDuringConfirmation_CancelsBeforeDispatch_ZeroMutations()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string sha = ComputeFileSha256(qualExe);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"wpf_op01_c1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string countFile = Path.Combine(tmpDir, "mutations.json");
            var launcher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-confirm-delay-ms 4000 " +
                    $"--controlled-nonce-store \"{Path.Combine(tmpDir, "nonces.json")}\" --controlled-mock-state Stopped " +
                    $"--controlled-mock-binary \"{qualExe}\" --controlled-approved-exe-path \"{qualExe}\" " +
                    $"--controlled-expected-exe-sha256 {sha} --controlled-mutation-count-file \"{countFile}\"",
                exitWaitTimeoutMs: 6000);
            using var cts = new CancellationTokenSource();
            var launchTask = launcher.LaunchAndExecuteAsync(brokerExe,
                CreateLiveCallerRequest("svc.start", "start", "Stopped", qualExe, sha, TimeSpan.FromSeconds(30)), cts.Token);
            DateTime syncDeadline = DateTime.UtcNow.AddSeconds(5);
            while (launcher.LastTransmissionStage < BrokerTransmissionStage.CompleteTransmissionObserved && !launchTask.IsCompleted && DateTime.UtcNow < syncDeadline)
                await Task.Delay(15, TestContext.Current.CancellationToken);
            cts.Cancel();
            var outcome = await launchTask;
            int actualMutationCalls = ReadMutationCallCount(countFile);
            Assert.Equal(0, actualMutationCalls);
            Assert.True(outcome.Launched);
            Assert.Equal(ServiceMutationOutcomeStatus.OutcomeUnknown, outcome.StatusCode);
            Assert.True(outcome.ExitVerified);
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    [Fact]
    public async Task OP01_Control2_ClientTimeoutDuringConfirmation_ClosesPipeAndAbortsBeforeDispatch_ZeroMutations()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string sha = ComputeFileSha256(qualExe);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"wpf_op01_c2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string countFile = Path.Combine(tmpDir, "mutations.json");
            var launcher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-confirm-delay-ms 4000 " +
                    $"--controlled-nonce-store \"{Path.Combine(tmpDir, "nonces.json")}\" --controlled-mock-state Stopped " +
                    $"--controlled-mock-binary \"{qualExe}\" --controlled-approved-exe-path \"{qualExe}\" " +
                    $"--controlled-expected-exe-sha256 {sha} --controlled-mutation-count-file \"{countFile}\"",
                responseTimeoutMs: 400, exitWaitTimeoutMs: 6000);
            var outcome = await launcher.LaunchAndExecuteAsync(brokerExe,
                CreateLiveCallerRequest("svc.start", "start", "Stopped", qualExe, sha, TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken);
            Assert.True(outcome.Launched);
            Assert.Equal(ServiceMutationOutcomeStatus.OutcomeUnknown, outcome.StatusCode);
            Assert.True(outcome.ExitVerified);
            Assert.Equal(0, ReadMutationCallCount(countFile));
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    [Fact]
    public async Task OP01_Control3_ConfirmationAfterClientCancellation_RejectedBeforeDispatch_ZeroMutations()
    {
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string sha = ComputeFileSha256(qualExe);
        var backend = new CountingMockServiceBackend(qualExe, "Stopped");
        using var cts = new CancellationTokenSource();
        var latePositiveConfirm = new DelegateConfirmationProvider((_, _, _, _) =>
        {
            cts.Cancel();
            return Task.FromResult(new ElevatedConfirmationDecision(true, "LATE_POSITIVE_AFTER_CANCEL", "Approved right as caller cancelled."));
        });
        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        var engine = new ScopedElevationBrokerEngine(
            backend, latePositiveConfirm, tok.UserSid ?? "S-1-5-21-TEST", tok.SessionId,
            explicitlyRegisteredDisposableServices: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { BrokerProtocolConstants.QualificationServiceName },
            enforceExclusiveQualificationScope: true, approvedQualificationExePath: qualExe,
            pinnedQualificationExeSha256: sha, requireProtectedQualificationExecutable: false);
        var resp = await engine.ExecuteSingleOperationAsync(
            CreateLiveCallerRequest("svc.start", "start", "Stopped", qualExe, sha, TimeSpan.FromSeconds(30)), cts.Token);
        Assert.Equal(ServiceMutationOutcomeStatus.CancelledBeforeDispatch, resp.Status);
        Assert.Equal("CANCELLED_BEFORE_DISPATCH", resp.ErrorCode);
        Assert.Equal(0, backend.MutationCalls);
    }

    [Fact]
    public async Task OP01_Control4_RequestExpiryDuringConfirmation_RejectedBeforeDispatch_ZeroMutations()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string sha = ComputeFileSha256(qualExe);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"wpf_op01_c4_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string countFile = Path.Combine(tmpDir, "mutations.json");
            var launcher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-confirm-delay-ms 1500 " +
                    $"--controlled-nonce-store \"{Path.Combine(tmpDir, "nonces.json")}\" --controlled-mock-state Stopped " +
                    $"--controlled-mock-binary \"{qualExe}\" --controlled-approved-exe-path \"{qualExe}\" " +
                    $"--controlled-expected-exe-sha256 {sha} --controlled-mutation-count-file \"{countFile}\"",
                exitWaitTimeoutMs: 6000);
            var outcome = await launcher.LaunchAndExecuteAsync(brokerExe,
                CreateLiveCallerRequest("svc.start", "start", "Stopped", qualExe, sha, TimeSpan.FromMilliseconds(900)), TestContext.Current.CancellationToken);
            Assert.True(outcome.Launched);
            Assert.True(outcome.ExitVerified);
            Assert.NotNull(outcome.Response);
            Assert.False(outcome.Response!.Authorized);
            Assert.Equal("REQUEST_EXPIRED", outcome.Response.ErrorCode);
            Assert.Equal(0, ReadMutationCallCount(countFile));
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    [Fact]
    public async Task OP01_Control5_LateConfirmationResponseAfterExpiry_RejectedBeforeDispatch_ZeroMutations()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string sha = ComputeFileSha256(qualExe);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"wpf_op01_c5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string countFile = Path.Combine(tmpDir, "mutations.json");
            var launcher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-confirm-delay-ms 1500 " +
                    $"--controlled-late-positive-after-expiry --controlled-nonce-store \"{Path.Combine(tmpDir, "nonces.json")}\" --controlled-mock-state Stopped " +
                    $"--controlled-mock-binary \"{qualExe}\" --controlled-approved-exe-path \"{qualExe}\" " +
                    $"--controlled-expected-exe-sha256 {sha} --controlled-mutation-count-file \"{countFile}\"",
                exitWaitTimeoutMs: 6000);
            var outcome = await launcher.LaunchAndExecuteAsync(brokerExe,
                CreateLiveCallerRequest("svc.start", "start", "Stopped", qualExe, sha, TimeSpan.FromMilliseconds(900)), TestContext.Current.CancellationToken);
            Assert.True(outcome.Launched);
            Assert.True(outcome.ExitVerified);
            Assert.NotNull(outcome.Response);
            Assert.False(outcome.Response!.Authorized);
            Assert.Equal("REQUEST_EXPIRED_POST_CONFIRMATION", outcome.Response.ErrorCode);
            Assert.Equal(0, ReadMutationCallCount(countFile));
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    [Fact]
    public async Task OP01_Control6_ResponseLossAfterControlledDispatch_ReportsOutcomeUnknown_NoSilentRetry()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string sha = ComputeFileSha256(qualExe);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"wpf_op01_c6_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string countFile = Path.Combine(tmpDir, "mutations.json");
            var launcher = new NativeScopedBrokerLauncher(
                BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-drop-response-after-dispatch " +
                    $"--controlled-nonce-store \"{Path.Combine(tmpDir, "nonces.json")}\" --controlled-mock-state Stopped " +
                    $"--controlled-mock-binary \"{qualExe}\" --controlled-approved-exe-path \"{qualExe}\" " +
                    $"--controlled-expected-exe-sha256 {sha} --controlled-mutation-count-file \"{countFile}\"",
                exitWaitTimeoutMs: 6000);
            var outcome = await launcher.LaunchAndExecuteAsync(brokerExe,
                CreateLiveCallerRequest("svc.start", "start", "Stopped", qualExe, sha, TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken);
            Assert.True(outcome.Launched);
            Assert.True(outcome.ExitVerified);
            Assert.Equal(ServiceMutationOutcomeStatus.OutcomeUnknown, outcome.StatusCode);
            Assert.Null(outcome.Response);
            Assert.Equal(1, ReadMutationCallCount(countFile));
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    [Fact]
    public async Task OP02_IndependentFixtureManifest_PositiveAndNegativeControls()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string tmpDir = Path.Combine(Path.GetTempPath(), $"wpf_op02_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            async Task<(BrokerLaunchOutcome Out, int MutCount)> RunManifestCase(string tag, string? manifestFile, string? clientSha)
            {
                string countFile = Path.Combine(tmpDir, $"cnt_{tag}.json");
                string mFlag = manifestFile is null ? string.Empty : $"--controlled-fixture-manifest \"{manifestFile}\" ";
                var launcher = new NativeScopedBrokerLauncher(
                    BrokerExecutionMode.ControlledNonElevatedTest,
                    controlledTestArgsFactory: pipe =>
                        $"--controlled-test-pipe {pipe} --controlled-confirm approve {mFlag}--controlled-require-independent-manifest " +
                        $"--controlled-nonce-store \"{Path.Combine(tmpDir, $"n_{tag}.json")}\" --controlled-mock-state Stopped " +
                        $"--controlled-mock-binary \"{qualExe}\" --controlled-approved-exe-path \"{qualExe}\" " +
                        $"--controlled-mutation-count-file \"{countFile}\"",
                    exitWaitTimeoutMs: 6000);
                var o = await launcher.LaunchAndExecuteAsync(brokerExe,
                    CreateLiveCallerRequest("svc.start", "start", "Stopped", qualExe, clientSha, TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken);
                return (o, ReadMutationCallCount(countFile));
            }

            string goodManifest = Path.Combine(tmpDir, "good_manifest.json");
            string goodSha = WriteFixtureManifest(goodManifest, qualExe);
            var (posOut, posCnt) = await RunManifestCase("pos", goodManifest, goodSha);
            Assert.Equal(ServiceMutationOutcomeStatus.VerifiedDesiredState, posOut.StatusCode);
            Assert.Equal(1, posCnt);

            string badExeManifest = Path.Combine(tmpDir, "bad_exe.json");
            WriteFixtureManifest(badExeManifest, qualExe, exeShaOverride: new string('a', 64));
            var (badExeOut, badExeCnt) = await RunManifestCase("badexe", badExeManifest, goodSha);
            Assert.Equal("QUALIFICATION_EXECUTABLE_HASH_MISMATCH", badExeOut.Response!.ErrorCode);
            Assert.Equal(0, badExeCnt);

            string badDepManifest = Path.Combine(tmpDir, "bad_dep.json");
            WriteFixtureManifest(badDepManifest, qualExe, dllShaOverride: new string('b', 64));
            var (badDepOut, badDepCnt) = await RunManifestCase("baddep", badDepManifest, goodSha);
            Assert.Equal("QUALIFICATION_DEPENDENCY_HASH_MISMATCH", badDepOut.Response!.ErrorCode);
            Assert.Equal(0, badDepCnt);

            var (clmOut, clmCnt) = await RunManifestCase("clm", goodManifest, new string('c', 64));
            Assert.Equal("QUALIFICATION_CLIENT_HASH_MISMATCH", clmOut.Response!.ErrorCode);
            Assert.Equal(0, clmCnt);

            var (nomOut, nomCnt) = await RunManifestCase("nom", null, goodSha);
            Assert.Equal("QUALIFICATION_FIXTURE_MANIFEST_MISSING", nomOut.Response!.ErrorCode);
            Assert.Equal(0, nomCnt);

            Assert.False(DefaultQualificationExecutableVerifier.TryExtractExactExecutablePath(
                @"C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe", out _, out string? parseErr));
            Assert.Contains("quoted", parseErr!, StringComparison.OrdinalIgnoreCase);
            Assert.True(DefaultQualificationExecutableVerifier.TryExtractExactExecutablePath(
                "\"C:\\Program Files\\WorkCtl\\Qualification\\QualDisposableTestSvc.exe\"", out string? quotedCanon, out _));
            Assert.Equal(@"C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe", quotedCanon);
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    [Fact]
    public async Task OP03_ConfirmationWindowLifecycle_PreWindowCancel_LocalDeadline_AndBoundedThreadJoin()
    {
        var live = new Win32ElevationAndServiceInterop.RawExtendedServiceRecord(
            BrokerProtocolConstants.QualificationServiceName, "Disposable Test", "Stopped", 1,
            "Manual", "WIN32_OWN_PROCESS", 0x10, null, Array.Empty<string>(), Array.Empty<string>(),
            Array.Empty<Win32ElevationAndServiceInterop.RawDependentServiceRecord>(), "AVAILABLE", "AVAILABLE",
            0, 0, 0, 0, 0, false,
            "\"C:\\Program Files\\WorkCtl\\Qualification\\QualDisposableTestSvc.exe\"",
            BrokerProtocolConstants.ApprovedQualificationServiceAccount, "NONE", "fp");
        var req = CreateLiveCallerRequest("svc.start", "start", "Stopped",
            "\"C:\\Program Files\\WorkCtl\\Qualification\\QualDisposableTestSvc.exe\"", new string('1', 64), TimeSpan.FromSeconds(110));

        int invokerCalls = 0;
        var provider1 = new Win32TrustedElevatedConfirmationProvider(
            dialogInvoker: (_, _) => { Interlocked.Increment(ref invokerCalls); return 6; },
            maxConfirmationLifetime: TimeSpan.FromSeconds(45));
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            var d1 = await provider1.ConfirmAsync(req, live, ["Test consequence"], preCancelled.Token);
            Assert.False(d1.Confirmed);
            Assert.Equal("ELEVATED_CONFIRMATION_CANCELLED", d1.Code);
            Assert.Equal(0, invokerCalls);
            Assert.True(provider1.LastLifecycleState!.CancelledBeforeWindowCreation);
            Assert.True(provider1.LastLifecycleState.ConfirmationDecisionCompleted);
            Assert.True(provider1.LastLifecycleState.ConfirmationWindowClosed);
            Assert.True(provider1.LastLifecycleState.ConfirmationThreadTerminated);
        }

        using var closeSignal = new ManualResetEventSlim(false);
        var provider2 = new Win32TrustedElevatedConfirmationProvider(
            dialogInvoker: (_, _) => { closeSignal.Wait(TimeSpan.FromSeconds(5)); return 7; },
            maxConfirmationLifetime: TimeSpan.FromMilliseconds(150),
            closeJoinTimeoutMs: 1000,
            onCloseRequested: _ => closeSignal.Set());
        var d2 = await provider2.ConfirmAsync(req, live, ["Test consequence"], TestContext.Current.CancellationToken);
        Assert.False(d2.Confirmed);
        Assert.Equal("ELEVATED_CONFIRMATION_TIMEOUT", d2.Code);
        Assert.True(provider2.LastLifecycleState!.LocalDeadlineEnforced);
        Assert.True(provider2.LastLifecycleState.CloseRequested);
        Assert.True(provider2.LastLifecycleState.ConfirmationDecisionCompleted);
        Assert.True(provider2.LastLifecycleState.ConfirmationWindowClosed);
        Assert.True(provider2.LastLifecycleState.ConfirmationThreadTerminated);

        using var releaseHung = new ManualResetEventSlim(false);
        try
        {
            var provider3 = new Win32TrustedElevatedConfirmationProvider(
                dialogInvoker: (_, _) => { releaseHung.Wait(TimeSpan.FromSeconds(5)); return 0; },
                maxConfirmationLifetime: TimeSpan.FromMilliseconds(100),
                closeJoinTimeoutMs: 120);
            var d3 = await provider3.ConfirmAsync(req, live, ["Test consequence"], TestContext.Current.CancellationToken);
            Assert.False(d3.Confirmed);
            Assert.True(provider3.LastLifecycleState!.ConfirmationDecisionCompleted);
            Assert.True(provider3.LastLifecycleState.CloseRequested);
            Assert.False(provider3.LastLifecycleState.ConfirmationWindowClosed);
            Assert.False(provider3.LastLifecycleState.ConfirmationThreadTerminated);
        }
        finally { releaseHung.Set(); }
    }

    [Fact]
    public async Task OP05_M6_DiscriminatingPostConfirmationExpiry_ValidCaller_LatePositive_ZeroNativeDispatch()
    {
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string sha = ComputeFileSha256(qualExe);
        var backend = new CountingMockServiceBackend(qualExe, "Stopped");
        DateTimeOffset now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        var latePositiveProvider = new DelegateConfirmationProvider((_, _, _, _) =>
        {
            now = now.AddSeconds(20);
            return Task.FromResult(new ElevatedConfirmationDecision(true, "ELEVATED_CONFIRMATION_APPROVED", "Late positive decision after expiry."));
        });

        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using Process cur = Process.GetCurrentProcess();
        long ticks = cur.StartTime.ToUniversalTime().Ticks;

        var engine = new ScopedElevationBrokerEngine(
            backend, latePositiveProvider, tok.UserSid ?? "S-1-5-21-TEST", tok.SessionId,
            clock: () => now,
            liveCallerVerifier: (pid, t) => (pid == cur.Id && t == ticks, null),
            explicitlyRegisteredDisposableServices: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { BrokerProtocolConstants.QualificationServiceName },
            enforceExclusiveQualificationScope: true, approvedQualificationExePath: qualExe,
            pinnedQualificationExeSha256: sha, requireProtectedQualificationExecutable: false);

        string fp = Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
            BrokerProtocolConstants.QualificationServiceName, qualExe,
            BrokerProtocolConstants.ApprovedQualificationServiceAccount,
            BrokerProtocolConstants.ApprovedQualificationStartupType,
            "WIN32_OWN_PROCESS", BrokerProtocolConstants.ApprovedQualificationLaunchProtection, Array.Empty<string>());

        var req = new BrokerRequest(
            BrokerProtocolConstants.ProtocolVersion, $"req-m6-{Guid.NewGuid():N}", "svc.start", "start",
            BrokerProtocolConstants.QualificationServiceName, tok.UserSid ?? "S-1-5-21-TEST", tok.SessionId, cur.Id,
            "Stopped", BrokerProtocolConstants.ApprovedQualificationStartupType, "WIN32_OWN_PROCESS",
            now, now.AddSeconds(10), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            ["M6 post-confirmation expiry test."], ticks, null, qualExe,
            BrokerProtocolConstants.ApprovedQualificationServiceAccount,
            BrokerProtocolConstants.ApprovedQualificationLaunchProtection, fp, true, sha);

        BrokerResponse resp = await engine.ExecuteSingleOperationAsync(req, TestContext.Current.CancellationToken);

        Assert.False(resp.Authorized);
        Assert.Equal("REQUEST_EXPIRED_POST_CONFIRMATION", resp.ErrorCode);
        Assert.Equal(0, backend.MutationCalls);
    }

    [Fact]
    public async Task OP06_DefaultProductionResolutionAndAdmissionPath_CliToRestrictedLauncherBoundary()
    {
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string expectedDefaultBroker = BrokerProtocolConstants.ApprovedProductionBrokerExePath;

        var validSpawner = new RecordingControlledElevationSpawner();
        var validProbe = new ControlledDeploymentProbe(expectedDefaultBroker, validProtected: true);
        var validLauncher = new NativeScopedBrokerLauncher(
            BrokerExecutionMode.RestrictedQualification, validSpawner, deploymentProbe: validProbe,
            environmentOverride: new Dictionary<string, string?>(),
            workingDirectoryOverride: @"C:\Program Files\WorkCtl\ElevationBroker");

        var svcValid = new NativeServiceControlService(
            backend: new CountingMockServiceBackend(qualExe, "Stopped"),
            explicitBrokerPath: null,
            qualificationBrokerLauncher: validLauncher,
            deploymentProbe: validProbe,
            defaultBrokerFileExistsProbe: p => string.Equals(p, expectedDefaultBroker, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(expectedDefaultBroker, svcValid.ResolveBrokerExecutablePath());

        var cfg = new WorkctlPathsConfig(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath(), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        var dispatcherValid = new CapabilityDispatcher(cfg, new StubProcessRunner(), policyMode: DispatcherPolicyMode.ReadOnly, serviceControl: svcValid);
        var swPos = new StringWriter();
        int rcPos = await new AgentCli(dispatcherValid, swPos, new StringWriter()).ExecuteAsync(
            ["svc", "start", "QualDisposableTestSvc", "--execute", "--qualify-disposable-service", "--json"],
            TestContext.Current.CancellationToken);

        Assert.Equal(1, validSpawner.SpawnCount);
        Assert.Equal(expectedDefaultBroker, validSpawner.LastBrokerPath);
        Assert.True(validSpawner.LastElevateViaRunAs);
        Assert.Contains("--qualification-mode", validSpawner.LastArguments);
        Assert.Contains("--interactive-confirm", validSpawner.LastArguments);
        Assert.Equal(1, rcPos);

        var invalidSpawner = new RecordingControlledElevationSpawner();
        var invalidProbe = new ControlledDeploymentProbe(expectedDefaultBroker, validProtected: false);
        var invalidLauncher = new NativeScopedBrokerLauncher(
            BrokerExecutionMode.RestrictedQualification, invalidSpawner, deploymentProbe: invalidProbe,
            environmentOverride: new Dictionary<string, string?>(),
            workingDirectoryOverride: @"C:\Program Files\WorkCtl\ElevationBroker");
        var svcInvalid = new NativeServiceControlService(
            backend: new CountingMockServiceBackend(qualExe, "Stopped"),
            explicitBrokerPath: null,
            qualificationBrokerLauncher: invalidLauncher,
            deploymentProbe: invalidProbe,
            defaultBrokerFileExistsProbe: p => string.Equals(p, expectedDefaultBroker, StringComparison.OrdinalIgnoreCase));
        var dispatcherInvalid = new CapabilityDispatcher(cfg, new StubProcessRunner(), policyMode: DispatcherPolicyMode.ReadOnly, serviceControl: svcInvalid);
        var swInv = new StringWriter();
        int rcInv = await new AgentCli(dispatcherInvalid, swInv, new StringWriter()).ExecuteAsync(
            ["svc", "start", "QualDisposableTestSvc", "--execute", "--qualify-disposable-service", "--json"],
            TestContext.Current.CancellationToken);
        Assert.NotEqual(0, rcInv);
        Assert.Equal(0, invalidSpawner.SpawnCount);
        Assert.Contains("BROKER_REAL_ELEVATION_BLOCKED", swInv.ToString(), StringComparison.OrdinalIgnoreCase);

        var swUnapproved = new StringWriter();
        int rcUnapproved = await new AgentCli(dispatcherValid, swUnapproved, new StringWriter()).ExecuteAsync(
            ["svc", "start", "Spooler", "--execute", "--qualify-disposable-service", "--json"],
            TestContext.Current.CancellationToken);
        Assert.NotEqual(0, rcUnapproved);
        Assert.Equal(1, validSpawner.SpawnCount);
        Assert.Contains("QUALIFICATION_SCOPE_VIOLATION", swUnapproved.ToString(), StringComparison.OrdinalIgnoreCase);

        int rcGeneral = await new AgentCli(dispatcherValid, new StringWriter(), new StringWriter()).ExecuteAsync(
            ["svc", "start", "QualDisposableTestSvc", "--execute", "--json"],
            TestContext.Current.CancellationToken);
        Assert.NotEqual(0, rcGeneral);
        Assert.Equal(1, validSpawner.SpawnCount);

        int rcNoExec = await new AgentCli(dispatcherValid, new StringWriter(), new StringWriter()).ExecuteAsync(
            ["svc", "start", "QualDisposableTestSvc", "--qualify-disposable-service", "--json"],
            TestContext.Current.CancellationToken);
        Assert.NotEqual(0, rcNoExec);
        Assert.Equal(1, validSpawner.SpawnCount);
    }

    private sealed class DelegateConfirmationProvider : IElevatedConfirmationProvider
    {
        private readonly Func<BrokerRequest, Win32ElevationAndServiceInterop.RawExtendedServiceRecord, IReadOnlyList<string>, CancellationToken, Task<ElevatedConfirmationDecision>> _fn;
        public DelegateConfirmationProvider(Func<BrokerRequest, Win32ElevationAndServiceInterop.RawExtendedServiceRecord, IReadOnlyList<string>, CancellationToken, Task<ElevatedConfirmationDecision>> fn) => _fn = fn;
        public Task<ElevatedConfirmationDecision> ConfirmAsync(BrokerRequest request, Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService, IReadOnlyList<string> consequences, CancellationToken ct)
            => _fn(request, liveService, consequences, ct);
    }

    private sealed class CountingMockServiceBackend : INativeServiceControlBackend
    {
        private readonly string _binaryPath;
        private string _state;
        private int _mutationCalls;
        public int MutationCalls => Volatile.Read(ref _mutationCalls);
        public CountingMockServiceBackend(string binaryPath, string initialState) { _binaryPath = binaryPath; _state = initialState; }

        public ServiceQueryResult InspectService(string canonicalServiceName)
        {
            if (!string.Equals(canonicalServiceName, BrokerProtocolConstants.QualificationServiceName, StringComparison.OrdinalIgnoreCase))
                return new ServiceQueryResult(null, true, false, "NOT_FOUND");
            uint rawState = string.Equals(_state, "Running", StringComparison.OrdinalIgnoreCase) ? 4u : 1u;
            string fp = Win32ElevationAndServiceInterop.ComputeServiceConfigFingerprint(
                BrokerProtocolConstants.QualificationServiceName, _binaryPath,
                BrokerProtocolConstants.ApprovedQualificationServiceAccount,
                BrokerProtocolConstants.ApprovedQualificationStartupType,
                "WIN32_OWN_PROCESS", BrokerProtocolConstants.ApprovedQualificationLaunchProtection, Array.Empty<string>());
            return new ServiceQueryResult(new Win32ElevationAndServiceInterop.RawExtendedServiceRecord(
                BrokerProtocolConstants.QualificationServiceName, "Disposable Test Service", _state, rawState,
                BrokerProtocolConstants.ApprovedQualificationStartupType, "WIN32_OWN_PROCESS", 0x10u,
                rawState == 4u ? 5151 : null, rawState == 4u ? ["STOP"] : Array.Empty<string>(),
                Array.Empty<string>(), Array.Empty<Win32ElevationAndServiceInterop.RawDependentServiceRecord>(),
                "AVAILABLE", "AVAILABLE", 0, 0, 0, 0, 0, false,
                _binaryPath, BrokerProtocolConstants.ApprovedQualificationServiceAccount,
                BrokerProtocolConstants.ApprovedQualificationLaunchProtection, fp), false, false, null);
        }

        public IReadOnlyList<Win32HardwareObservabilityInterop.RawServiceRecord> EnumerateServices()
            => Array.Empty<Win32HardwareObservabilityInterop.RawServiceRecord>();

        public ServiceDispatchResult StartService(string canonicalServiceName)
        {
            Interlocked.Increment(ref _mutationCalls);
            _state = "Running";
            return new ServiceDispatchResult(true, 0, 0, "Started");
        }

        public ServiceDispatchResult StopService(string canonicalServiceName)
        {
            Interlocked.Increment(ref _mutationCalls);
            _state = "Stopped";
            return new ServiceDispatchResult(true, 0, 0, "Stopped");
        }
    }

    private sealed class RecordingControlledElevationSpawner : IBrokerProcessSpawner
    {
        public int SpawnCount { get; private set; }
        public string? LastBrokerPath { get; private set; }
        public string LastArguments { get; private set; } = string.Empty;
        public bool LastElevateViaRunAs { get; private set; }

        public BrokerSpawnResult Spawn(string brokerExecutablePath, string arguments, bool elevateViaRunAs)
        {
            SpawnCount++;
            LastBrokerPath = brokerExecutablePath;
            LastArguments = arguments;
            LastElevateViaRunAs = elevateViaRunAs;
            return new BrokerSpawnResult(false, null, ServiceMutationOutcomeStatus.CancelledBeforeAuthorization,
                "Controlled elevation boundary adapter recorded launch admission without requesting real UAC.");
        }
    }

    private sealed class ControlledDeploymentProbe : BrokerDeploymentTrustHardening.IBrokerDeploymentProbe
    {
        private readonly string _path;
        private readonly bool _valid;
        public ControlledDeploymentProbe(string path, bool validProtected) { _path = path; _valid = validProtected; }

        public BrokerTrustAssessment AssessBase(string? candidatePath)
            => new(_valid, _valid ? "PROTECTED_DEPLOYMENT_VERIFIED" : ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                candidatePath ?? _path, _valid, _valid, _valid, !_valid,
                _valid ? null : "Simulated unprotected broker deployment.", []);

        public string? ComputeCanonicalSha256(string fullPath, out string? error) { error = null; return new string('9', 64); }
        public bool HasReparsePointInChain(string fullPath) => !_valid;
        public bool IsOwnerTrusted(string fullPath) => _valid;
        public bool AreAncestorsTrusted(string directoryPath) => _valid;
        public bool AreDependenciesTrusted(string directoryPath, ref bool reparseAbsent) => _valid;
    }
}
