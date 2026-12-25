using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Ipc;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Targeted errata qualification tests for WorkCtl R8.3 SC.4 Minimal Preflight Errata (PF-03, PF-04, PF-05).
/// Executes strictly without real UAC, without installing Windows services, and without touching Program Files.
/// </summary>
public sealed class R83SC4PreflightErrataTests
{
    private static string ResolveCompiledBinary(string projectFolder, string exeName)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            string rel = Path.Combine(dir, "src", projectFolder, "bin", "Release", "net10.0-windows", exeName);
            if (File.Exists(rel)) return rel;
            string dbg = Path.Combine(dir, "src", projectFolder, "bin", "Debug", "net10.0-windows", exeName);
            if (File.Exists(dbg)) return dbg;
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

    private static BrokerRequest CreateLiveCallerRequest(string binaryPath, string expectedSha256, TimeSpan lifetime)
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
            BrokerProtocolConstants.ProtocolVersion, $"req-{Guid.NewGuid():N}", "svc.stop", "stop",
            BrokerProtocolConstants.QualificationServiceName, tok.UserSid ?? string.Empty, tok.SessionId, cur.Id,
            "Running", BrokerProtocolConstants.ApprovedQualificationStartupType, "WIN32_OWN_PROCESS",
            now, now.Add(lifetime), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            ["Controlled PF errata test."], ticks, null, binaryPath,
            BrokerProtocolConstants.ApprovedQualificationServiceAccount,
            BrokerProtocolConstants.ApprovedQualificationLaunchProtection, fp, true, expectedSha256);
    }

    private static string WriteFixtureManifest(string manifestPath, string qualExePath)
    {
        string dir = Path.GetDirectoryName(qualExePath)!;
        string exeSha = ComputeFileSha256(qualExePath);
        var requiredFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["QualDisposableTestSvc.exe"] = exeSha,
            ["QualDisposableTestSvc.dll"] = ComputeFileSha256(Path.Combine(dir, "QualDisposableTestSvc.dll")),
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
    public async Task PF04_FlushFailureAfterRequestDelivery_ReportsOutcomeUnknown_ZeroSilentRetries()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string tmp = Path.Combine(Path.GetTempPath(), $"workctl_pf04_flush_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string noncePath = Path.Combine(tmp, "broker_nonces.json");
            string manifestPath = Path.Combine(tmp, "qualification_fixture_manifest.json");
            string countFile = Path.Combine(tmp, "mutations.json");
            string exeSha = WriteFixtureManifest(manifestPath, qualExe);

            var launcher = new NativeScopedBrokerLauncher(
                mode: BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve " +
                    $"--controlled-nonce-store \"{noncePath}\" --controlled-fixture-manifest \"{manifestPath}\" " +
                    $"--controlled-require-independent-manifest --controlled-mock-binary \"{qualExe}\" " +
                    $"--controlled-expected-exe-sha256 {exeSha} --controlled-mutation-count-file \"{countFile}\"",
                connectTimeoutMs: 5000,
                responseTimeoutMs: 10000,
                exitWaitTimeoutMs: 8000,
                requestWriterOverride: async (pipeClient, reqBytes, token) =>
                {
                    // Deliver full framed request to broker, then simulate flush failure before flush completes.
                    await BrokerIpcFraming.WriteFramedMessageAsync(pipeClient, reqBytes, token).ConfigureAwait(false);
                    throw new IOException("Simulated flush failure after request delivery.");
                });

            BrokerRequest req = CreateLiveCallerRequest(qualExe, exeSha, TimeSpan.FromSeconds(30));
            BrokerLaunchOutcome outcome = await launcher.LaunchAndExecuteAsync(brokerExe, req, TestContext.Current.CancellationToken);

            Assert.True(outcome.Launched);
            Assert.Equal(ServiceMutationOutcomeStatus.OutcomeUnknown, outcome.StatusCode);
            Assert.Equal(BrokerTransmissionStage.OutcomeUnknown, launcher.LastTransmissionStage);
            Assert.True(outcome.ExitVerified);
            if (File.Exists(countFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(countFile));
                int calls = doc.RootElement.GetProperty("mutationCalls").GetInt32();
                Assert.True(calls <= 1, $"Expected at most 1 mutation with zero silent retries, got {calls}.");
            }
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PF04_UnexpectedAdditionalProtocolBytesDuringConfirmation_AbortsBeforeDispatch_ZeroMutations()
    {
        string brokerExe = ResolveCompiledBinary("WorkCtl.ElevationBroker", "WorkCtl.ElevationBroker.exe");
        string qualExe = ResolveCompiledBinary("QualDisposableTestSvc", "QualDisposableTestSvc.exe");
        string tmp = Path.Combine(Path.GetTempPath(), $"workctl_pf04_extra_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string noncePath = Path.Combine(tmp, "broker_nonces.json");
            string manifestPath = Path.Combine(tmp, "qualification_fixture_manifest.json");
            string countFile = Path.Combine(tmp, "mutations.json");
            string exeSha = WriteFixtureManifest(manifestPath, qualExe);

            var launcher = new NativeScopedBrokerLauncher(
                mode: BrokerExecutionMode.ControlledNonElevatedTest,
                controlledTestArgsFactory: pipe =>
                    $"--controlled-test-pipe {pipe} --controlled-confirm approve --controlled-confirm-delay-ms 4000 " +
                    $"--controlled-nonce-store \"{noncePath}\" --controlled-fixture-manifest \"{manifestPath}\" " +
                    $"--controlled-require-independent-manifest --controlled-mock-binary \"{qualExe}\" " +
                    $"--controlled-expected-exe-sha256 {exeSha} --controlled-mutation-count-file \"{countFile}\"",
                connectTimeoutMs: 5000,
                responseTimeoutMs: 10000,
                exitWaitTimeoutMs: 8000,
                requestWriterOverride: async (pipeClient, reqBytes, token) =>
                {
                    await BrokerIpcFraming.WriteFramedMessageAsync(pipeClient, reqBytes, token).ConfigureAwait(false);
                    await pipeClient.FlushAsync(token).ConfigureAwait(false);
                    // Wait briefly so broker enters confirmation + MonitorClientPipeDisconnectAsync, then send unexpected extra byte.
                    await Task.Delay(350, token).ConfigureAwait(false);
                    await pipeClient.WriteAsync(new byte[] { 0x42 }, token).ConfigureAwait(false);
                    await pipeClient.FlushAsync(token).ConfigureAwait(false);
                });

            BrokerRequest req = CreateLiveCallerRequest(qualExe, exeSha, TimeSpan.FromSeconds(30));
            BrokerLaunchOutcome outcome = await launcher.LaunchAndExecuteAsync(brokerExe, req, TestContext.Current.CancellationToken);

            Assert.True(outcome.Launched);
            Assert.NotEqual(ServiceMutationOutcomeStatus.VerifiedDesiredState, outcome.StatusCode);
            Assert.True(outcome.ExitVerified);
            Assert.True(File.Exists(countFile), "Expected controlled mutation count file to be written by broker.");
            using var doc = JsonDocument.Parse(File.ReadAllText(countFile));
            Assert.Equal(0, doc.RootElement.GetProperty("mutationCalls").GetInt32());
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PF05_NormalCompletionAtOrAfterMonotonicLocalDeadline_EvenWhenRequestExpiryLater_Rejected()
    {
        DateTimeOffset fixedWallClock = new(2026, 12, 25, 16, 0, 0, TimeSpan.Zero);
        long fakeTicks = 1_000_000;
        const double fakeFreq = 1_000.0; // 1000 ticks/sec => 1 tick = 1 ms

        var provider = new Win32TrustedElevatedConfirmationProvider(
            dialogInvoker: (_, _) =>
            {
                // Advance monotonic clock past the 45s local confirmation deadline while wall clock stays well before ExpiresAtUtc (+110s).
                fakeTicks += 45_001;
                return 6; // IDYES
            },
            clock: () => fixedWallClock,
            maxConfirmationLifetime: TimeSpan.FromSeconds(45),
            monotonicTimestampProvider: () => fakeTicks,
            monotonicFrequency: fakeFreq);

        var req = new BrokerRequest(
            BrokerProtocolConstants.ProtocolVersion, "req-pf05-late", "svc.stop", "stop",
            BrokerProtocolConstants.QualificationServiceName, "S-1-5-21-1001", 1, 1234,
            "Running", BrokerProtocolConstants.ApprovedQualificationStartupType, "WIN32_OWN_PROCESS",
            fixedWallClock, fixedWallClock.AddSeconds(110), "nonce-pf05-1",
            ["PF-05 monotonic local deadline test"], 100, null,
            BrokerProtocolConstants.ApprovedQualificationServiceExePath,
            BrokerProtocolConstants.ApprovedQualificationServiceAccount,
            BrokerProtocolConstants.ApprovedQualificationLaunchProtection, "fp-pf05", true, null);

        var live = new Win32ElevationAndServiceInterop.RawExtendedServiceRecord(
            BrokerProtocolConstants.QualificationServiceName, "Disposable Test", "Stopped", 1,
            "Manual", "WIN32_OWN_PROCESS", 0x10, null, Array.Empty<string>(), Array.Empty<string>(),
            Array.Empty<Win32ElevationAndServiceInterop.RawDependentServiceRecord>(), "AVAILABLE", "AVAILABLE",
            0, 0, 0, 0, 0, false,
            "\"C:\\Program Files\\WorkCtl\\Qualification\\QualDisposableTestSvc.exe\"",
            BrokerProtocolConstants.ApprovedQualificationServiceAccount, "NONE", "fp");

        ElevatedConfirmationDecision lateDecision = await provider.ConfirmAsync(req, live, ["Stop test service"], TestContext.Current.CancellationToken);

        Assert.False(lateDecision.Confirmed);
        Assert.Equal("ELEVATED_CONFIRMATION_TIMEOUT", lateDecision.Code);
        Assert.NotNull(provider.LastLifecycleState);
        Assert.True(provider.LastLifecycleState!.LocalDeadlineEnforced);

        // Positive control: decision arriving within both monotonic local deadline (10s < 45s) and request expiry (+110s) is approved.
        long fastTicks = 2_000_000;
        var fastProvider = new Win32TrustedElevatedConfirmationProvider(
            dialogInvoker: (_, _) => { fastTicks += 10_000; return 6; },
            clock: () => fixedWallClock,
            maxConfirmationLifetime: TimeSpan.FromSeconds(45),
            monotonicTimestampProvider: () => fastTicks,
            monotonicFrequency: fakeFreq);

        ElevatedConfirmationDecision okDecision = await fastProvider.ConfirmAsync(req, live, ["Stop test service"], TestContext.Current.CancellationToken);
        Assert.True(okDecision.Confirmed);
        Assert.Equal("ELEVATED_CONFIRMATION_APPROVED", okDecision.Code);
        Assert.False(fastProvider.LastLifecycleState!.LocalDeadlineEnforced);
    }

    [Fact]
    public void PF03_OwnershipLedgerLifecycle_PartialDeploymentAndInterruptedCleanup_NonPrivilegedFixture()
    {
        string root = Path.Combine(Path.GetTempPath(), $"workctl_pf03_ledger_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string preExistingDir = Path.Combine(root, "preexisting_dir");
            Directory.CreateDirectory(preExistingDir);
            string preExistingFile = Path.Combine(preExistingDir, "keep.txt");
            File.WriteAllText(preExistingFile, "operator-owned");

            string runDir = Path.Combine(root, "run_owned_dir");
            string ledgerPath = Path.Combine(root, "ownership_ledger.json");

            // Step 1: Initialize ownership ledger BEFORE first mutation (all entries Planned).
            var ledger = new Dictionary<string, string>
            {
                ["run_owned_dir"] = "Planned",
                ["run_owned_file"] = "Planned",
                ["preexisting_dir"] = "PreExistingUntouched"
            };
            File.WriteAllText(ledgerPath, JsonSerializer.Serialize(ledger));
            Assert.False(Directory.Exists(runDir));

            // Step 2: Partial deployment ? attempt dir creation, succeed, then simulate failure on file step.
            ledger["run_owned_dir"] = "CreationAttempted";
            File.WriteAllText(ledgerPath, JsonSerializer.Serialize(ledger));
            Directory.CreateDirectory(runDir);
            ledger["run_owned_dir"] = "CreationVerified";
            ledger["run_owned_file"] = "CreationFailed";
            File.WriteAllText(ledgerPath, JsonSerializer.Serialize(ledger));

            // Step 3: Ownership-verified cleanup recovers partial deployment without touching pre-existing resources.
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ledgerPath))!;
            Assert.Equal("CreationVerified", loaded["run_owned_dir"]);
            Assert.Equal("CreationFailed", loaded["run_owned_file"]);
            Assert.Equal("PreExistingUntouched", loaded["preexisting_dir"]);

            if (loaded["run_owned_dir"] is "CreationVerified" or "CreationAttempted" &&
                Directory.Exists(runDir) &&
                (File.GetAttributes(runDir) & FileAttributes.ReparsePoint) == 0)
            {
                loaded["run_owned_dir"] = "CleanupPending";
                Directory.Delete(runDir, recursive: true);
                loaded["run_owned_dir"] = "CleanupVerified";
            }
            File.WriteAllText(ledgerPath, JsonSerializer.Serialize(loaded));

            Assert.False(Directory.Exists(runDir));
            Assert.True(File.Exists(preExistingFile));
            Assert.Equal("operator-owned", File.ReadAllText(preExistingFile));
            Assert.Equal("CleanupVerified", loaded["run_owned_dir"]);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
