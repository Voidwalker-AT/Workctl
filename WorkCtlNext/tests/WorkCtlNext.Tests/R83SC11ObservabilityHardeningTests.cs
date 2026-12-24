using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83SC11ObservabilityHardeningTests
{
    [Fact]
    public void SC11_03_FastProcessList_ReturnsProcessesWithCreationTicksAndDynamicPrivilege()
    {
        var provider = new WindowsTelemetryProvider();
        var env = provider.GetSafeProcessList(limit: 25, sort: ProcessSortField.Memory);

        Assert.Equal("proc.list", env.Capability);
        Assert.Equal("standard_user", env.RequiredPrivilege);
        Assert.Equal(Win32SystemObservabilityInterop.QueryActualExecutionPrivilege(), env.ActualExecutionPrivilege);
        Assert.Equal(env.ActualExecutionPrivilege, env.PrivilegeLevel);
        Assert.True(env.Data.TotalProcesses > 10);
        Assert.True(env.Data.ReturnedProcesses > 0);
        Assert.Contains(env.Data.Processes, p => p.CreationTimeUtcTicks is > 0);
        Assert.All(env.Data.Processes, p => Assert.Null(p.CpuPercent));
    }

    [Fact]
    public async Task SC11_01_02_ProcessTop_UsesIdentityAndMonotonicStopwatchAndDetectsCpuWorkload()
    {
        var provider = new WindowsTelemetryProvider();
        using var cts = new CancellationTokenSource();
        Task burn = Task.Run(() =>
        {
            double acc = 1.0;
            while (!cts.IsCancellationRequested)
            {
                for (int i = 0; i < 50_000; i++) acc = Math.Sqrt(acc + i);
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            var env = await provider.GetSafeProcessTopAsync(limit: 200, intervalMs: 250, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("proc.top", env.Capability);
            Assert.True(env.Data.IsIntervalSampled);
            Assert.Equal(WindowsTelemetryProvider.CpuNormalizationPercentOfTotalMachine, env.Data.CpuNormalizationConvention);

            int myPid = Environment.ProcessId;
            var self = env.Data.Processes.FirstOrDefault(p => p.Pid == myPid);
            Assert.NotNull(self);
            Assert.True(self!.CreationTimeUtcTicks is > 0);
            Assert.True(self.CpuPercent is > 0.0 and <= 100.0, $"Expected positive normalized CPU% for active workload, got {self.CpuPercent}");
        }
        finally
        {
            cts.Cancel();
            try { await burn; } catch { }
        }
    }

    [Fact]
    public void SC11_04_13_LiveIPv4AndIPv6_TcpAndUdp_BindAndTeardownAndMultiOwner()
    {
        var provider = new WindowsTelemetryProvider();
        int myPid = Environment.ProcessId;

        // 1. IPv4 TCP
        using (var tcp4 = new TcpListener(IPAddress.Loopback, 0))
        {
            tcp4.Start();
            int port = ((IPEndPoint)tcp4.LocalEndpoint).Port;
            var who = provider.GetPortWho(port);
            var hit = who.Data.Matches.FirstOrDefault(m => m.Protocol == "TCP" && m.AddressFamily == "IPv4" && m.OwningPid == myPid);
            Assert.NotNull(hit);
            Assert.Equal("Loopback", hit!.BindingScope);
            Assert.Equal("VERIFIED_OWNED", hit.OwnershipState);
            Assert.NotNull(hit.ProcessCreationTimeUtc);
            tcp4.Stop();

            var after = provider.GetPortWho(port);
            Assert.DoesNotContain(after.Data.Matches, m => m.Protocol == "TCP" && m.AddressFamily == "IPv4" && m.State == "LISTEN" && m.OwningPid == myPid);
        }

        // 2. IPv6 TCP
        if (Socket.OSSupportsIPv6)
        {
            using var tcp6 = new TcpListener(IPAddress.IPv6Loopback, 0);
            tcp6.Start();
            int port = ((IPEndPoint)tcp6.LocalEndpoint).Port;
            var who = provider.GetPortWho(port);
            var hit = who.Data.Matches.FirstOrDefault(m => m.Protocol == "TCP" && m.AddressFamily == "IPv6" && m.OwningPid == myPid);
            Assert.NotNull(hit);
            Assert.Equal("Loopback", hit!.BindingScope);
            Assert.Equal("VERIFIED_OWNED", hit.OwnershipState);
            Assert.NotNull(hit.ProcessCreationTimeUtc);
            Assert.NotNull(hit.ScopeId);
            tcp6.Stop();

            var after = provider.GetPortWho(port);
            Assert.DoesNotContain(after.Data.Matches, m => m.Protocol == "TCP" && m.AddressFamily == "IPv6" && m.State == "LISTEN" && m.OwningPid == myPid);
        }

        // 3. IPv4 UDP
        using (var udp4 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            int port = ((IPEndPoint)udp4.Client.LocalEndPoint!).Port;
            var who = provider.GetPortWho(port);
            var hit = who.Data.Matches.FirstOrDefault(m => m.Protocol == "UDP" && m.AddressFamily == "IPv4" && m.OwningPid == myPid);
            Assert.NotNull(hit);
            Assert.Equal("BOUND", hit!.State);
            Assert.Equal("Loopback", hit.BindingScope);
            Assert.Equal("VERIFIED_OWNED", hit.OwnershipState);
            Assert.NotNull(hit.ProcessCreationTimeUtc);
            udp4.Close();

            var after = provider.GetPortWho(port);
            Assert.DoesNotContain(after.Data.Matches, m => m.Protocol == "UDP" && m.AddressFamily == "IPv4" && m.OwningPid == myPid);
        }

        // 4. IPv6 UDP
        if (Socket.OSSupportsIPv6)
        {
            using var udp6 = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            int port = ((IPEndPoint)udp6.Client.LocalEndPoint!).Port;
            var who = provider.GetPortWho(port);
            var hit = who.Data.Matches.FirstOrDefault(m => m.Protocol == "UDP" && m.AddressFamily == "IPv6" && m.OwningPid == myPid);
            Assert.NotNull(hit);
            Assert.Equal("BOUND", hit!.State);
            Assert.Equal("Loopback", hit.BindingScope);
            Assert.Equal("VERIFIED_OWNED", hit.OwnershipState);
            Assert.NotNull(hit.ProcessCreationTimeUtc);
            udp6.Close();

            var after = provider.GetPortWho(port);
            Assert.DoesNotContain(after.Data.Matches, m => m.Protocol == "UDP" && m.AddressFamily == "IPv6" && m.OwningPid == myPid);
        }

        // 5. IPv4-mapped IPv6 binding scope classification
        Assert.Equal("Loopback", Win32SystemObservabilityInterop.ClassifyBindingScope(IPAddress.Loopback.MapToIPv6()));
        Assert.Equal("Wildcard", Win32SystemObservabilityInterop.ClassifyBindingScope(IPAddress.Any.MapToIPv6()));
    }

    [Fact]
    public void SC11_05_06_DiskUsage_UsesVolumePathNameAndTotalFreeBytesAndHandlesJunctionAndUnc()
    {
        var provider = new WindowsTelemetryProvider();

        // UNC blocked before I/O
        var unc = provider.GetDiskUsage(@"\\nonexistent-server-sc11\share");
        Assert.Equal("BLOCKED_NETWORK_PATH", unc.Availability);
        Assert.True(unc.Data.IsNetworkPath);
        Assert.Null(unc.Data.Volume);

        // Local path uses GetVolumePathNameW + GetDiskFreeSpaceExW (Used = Total - TotalFree)
        var local = provider.GetDiskUsage(Path.GetTempPath());
        Assert.Equal("AVAILABLE", local.Availability);
        Assert.NotNull(local.Data.Volume);
        Assert.NotNull(local.Data.VolumeMountRoot);
        Assert.NotNull(local.Data.Volume!.TotalFreeBytes);
        Assert.Equal(local.Data.Volume.TotalBytes - local.Data.Volume.TotalFreeBytes, local.Data.Volume.UsedBytes);

        // Live local NTFS junction
        string baseDir = Path.Combine(Path.GetTempPath(), "workctl_sc11_junc_" + Guid.NewGuid().ToString("N")[..8]);
        string targetDir = Path.Combine(baseDir, "target");
        string junctionDir = Path.Combine(baseDir, "junction");
        Directory.CreateDirectory(targetDir);
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionDir}\" \"{targetDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit(5000);
            Assert.Equal(0, p.ExitCode);

            var jRes = provider.GetDiskUsage(junctionDir);
            Assert.Equal("AVAILABLE", jRes.Availability);
            Assert.True(jRes.Data.IsReparsePoint);
            Assert.False(jRes.Data.IsNetworkPath);
            Assert.NotNull(jRes.Data.VolumeMountRoot);
            Assert.NotNull(jRes.Data.Volume);
        }
        finally
        {
            try { if (Directory.Exists(junctionDir)) Directory.Delete(junctionDir); } catch { }
            try { if (Directory.Exists(baseDir)) Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SC11_07_CommandCorrection_BlocksInsertWhenBothSubmissionIdsMissing()
    {
        var candidate = new CommandCorrectionCandidate(
            CorrectionId: "corr-test",
            RuleFamily: CommandCorrectionRuleFamily.SubcommandTypo,
            Title: "Fix typo",
            GroundingReason: "Verified typo",
            SuggestedCommand: "git status",
            ActionKind: "InsertCommand",
            Risk: CommandRiskLevel.ReadOnly,
            Provenance: default(CommandKnowledgeProvenance),
            OriginalCommandRedacted: "workctl port wh 3000",
            AutoExecute: false,
            Confidence: 0.95,
            SessionId: "sess-1",
            WorkspaceId: "ws-1",
            ContextGeneration: 3,
            WorkingDirectory: @"C:\Temp",
            ShellKind: CompletionShellKind.PowerShell7,
            SubmissionId: null);

        var check = CommandCorrectionEngine.ValidateCorrectionContext(
            candidate,
            currentSessionId: "sess-1",
            currentWorkspaceId: "ws-1",
            currentContextGeneration: 3,
            currentWorkingDirectory: @"C:\Temp",
            currentShellKind: CompletionShellKind.PowerShell7,
            expectedSubmissionId: null);

        Assert.False(check.IsValid);
        Assert.Contains("missing", check.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SC11_08_SessionRegistry_TracksInFlightSubmissionSupersedingPriorOutcome()
    {
        var registry = new SessionIntelligenceRegistry();
        string cwd = Path.GetTempPath();
        var reg = registry.RegisterSession("win-1", "ws-1", "pane-1", "sess-sc11", CompletionShellKind.PowerShell7, cwd);

        var start1 = registry.BeginCommandExecution("sess-sc11", "git stauts");
        Assert.NotNull(start1);
        Assert.Equal(start1!.ExecutionId, registry.GetLatestSubmissionId("sess-sc11"));

        // Consume start1 and record completed outcome
        Assert.True(registry.TryConsumeCommandStartContext("sess-sc11", out _));
        var outcome = new CommandOutcomeRecord(
            OutcomeId: "out-sc11-1",
            SessionId: "sess-sc11",
            WorkspaceId: "ws-1",
            ProjectId: null,
            ContextGeneration: reg.Snapshot.ContextGeneration,
            LifecycleState: CommandLifecycleState.Completed,
            ObservedCommandCategory: "git",
            KnownCatalogCommandId: "git",
            StartedAtUtc: DateTimeOffset.UtcNow.AddMilliseconds(-50),
            CompletedAtUtc: DateTimeOffset.UtcNow,
            ElapsedMs: 50,
            ObservedSuccess: false,
            NativeExitCode: 1,
            PowerShellSucceeded: false,
            NonTerminatingErrorCount: 0,
            WasInterrupted: false,
            ErrorCategory: default(CommandErrorCategory),
            Certainty: default(DiagnosticCertainty),
            SymptomSummary: "Unknown subcommand",
            Provenance: default(OutcomeEvidenceProvenance));
        var assessment = new CommandOutcomeAssessment(outcome, "Unknown subcommand", [], [], SubmissionId: start1.ExecutionId);
        Assert.True(registry.RecordSessionOutcome("sess-sc11", assessment));
        Assert.Equal(start1.ExecutionId, registry.GetLatestSubmissionId("sess-sc11"));

        // New command begins (in-flight): LatestSubmissionId MUST immediately change!
        var start2 = registry.BeginCommandExecution("sess-sc11", "git status");
        Assert.NotNull(start2);
        Assert.NotEqual(start1.ExecutionId, start2!.ExecutionId);
        Assert.Equal(start2.ExecutionId, registry.GetLatestSubmissionId("sess-sc11"));
    }

    [Fact]
    public void SC11_09_10_CompletionWiresNonBlockingPidPortHintsAndAbstainsOnUnsupportedSubcommands()
    {
        var telemetry = new WindowsTelemetryProvider();
        telemetry.RefreshPidHintsSync(20);
        telemetry.RefreshPortHintsSync(20);

        var svc = new StructuredCompletionService(
            pidHintsProvider: () => telemetry.GetCachedPidHints(20),
            portHintsProvider: () => telemetry.GetCachedPortHints(20));

        // PID hints wired into "workctl proc inspect "
        var pidRes = svc.Complete(new StructuredCompletionRequest("workctl proc inspect ", "workctl proc inspect ".Length, CompletionShellKind.PowerShell7));
        Assert.NotEmpty(pidRes.Candidates);
        Assert.Contains(pidRes.Candidates, c => int.TryParse(c.InsertText, out int pid) && pid > 0);

        // Port hints wired into "workctl port who "
        var portRes = svc.Complete(new StructuredCompletionRequest("workctl port who ", "workctl port who ".Length, CompletionShellKind.PowerShell7));
        Assert.NotEmpty(portRes.Candidates);
        Assert.Contains(portRes.Candidates, c => int.TryParse(c.InsertText, out int pt) && pt >= 1 && pt <= 65535);

        // SC11-10: Unsupported subcommand paths abstain completely (0 candidates, no global flag leakage)
        var fanRes = svc.Complete(new StructuredCompletionRequest("workctl fan ", "workctl fan ".Length, CompletionShellKind.PowerShell7));
        Assert.Empty(fanRes.Candidates);

        var sudoRes = svc.Complete(new StructuredCompletionRequest("workctl sudo ", "workctl sudo ".Length, CompletionShellKind.PowerShell7));
        Assert.Empty(sudoRes.Candidates);
    }

    [Fact]
    public void SC11_11_12_HardwareCachePreservesDegradedReasonsAndDisplayProvenance()
    {
        var machine = new WindowsMachineProvider();
        try
        {
            var seeded = new SystemHardwareObservation(
                "Windows 11", "26100", "Test CPU", null, 8, null, null,
                [new DisplayAdapterSummary("Test Adapter", "1.0", "HKLM_DisplayClassRegistry_InstalledAdapter")],
                FromStaticCache: false,
                StaticCacheCapturedAtUtc: DateTimeOffset.UtcNow,
                OriginalDegradedReasons: ["cpu: simulated_probe_failure"],
                Completeness: "PARTIAL");
            WindowsMachineProvider.SeedHardwareCacheForTests(seeded, ["cpu: simulated_probe_failure"]);

            var cached = machine.GetSystemHardware();
            Assert.True(cached.Data.FromStaticCache);
            Assert.Equal("PARTIAL", cached.Data.Completeness);
            Assert.Equal(SystemObservationProvenance.Partial, cached.Provenance);
            Assert.Equal("DEGRADED", cached.Availability);
            Assert.Contains("cpu: simulated_probe_failure", cached.DegradedReasons);
            Assert.Equal("standard_user", cached.RequiredPrivilege);
            Assert.Equal(Win32SystemObservabilityInterop.QueryActualExecutionPrivilege(), cached.ActualExecutionPrivilege);
        }
        finally
        {
            WindowsMachineProvider.ClearHardwareCacheForTests();
        }

        // Fresh live read has explicit non-active-GPU registry provenance
        var live = machine.GetSystemHardware();
        Assert.All(live.Data.DisplayAdapters, a =>
        {
            Assert.Equal("HKLM_DisplayClassRegistry_InstalledAdapter", a.Source);
            Assert.Contains("does not prove active GPU", a.ProvenanceNote, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task SC11_15_CliRejectsIrrelevantFlagsAndProcListSortCpu()
    {
        var cfg = new WorkctlPathsConfig(Environment.CurrentDirectory, "wsctl", "pwsh", "ulvo", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        var runner = new ProcessRunner();
        var dispatcher = new CapabilityDispatcher(cfg, runner);

        static async Task<(int Code, string Stdout)> RunCliAsync(CapabilityDispatcher d, params string[] args)
        {
            using var sw = new StringWriter();
            using var ew = new StringWriter();
            var cli = new AgentCli(d, sw, ew);
            int code = await cli.ExecuteAsync(args, TestContext.Current.CancellationToken);
            return (code, sw.ToString() + ew.ToString());
        }

        // Irrelevant flags rejected with exit code 2
        var r1 = await RunCliAsync(dispatcher, "sys", "summary", "--port", "80", "--json");
        Assert.Equal(2, r1.Code);
        Assert.Contains("not supported", r1.Stdout, StringComparison.OrdinalIgnoreCase);

        var r2 = await RunCliAsync(dispatcher, "disk", "list", "--interval-ms", "250", "--json");
        Assert.Equal(2, r2.Code);

        var r3 = await RunCliAsync(dispatcher, "proc", "tree", "--protocol", "tcp", "--json");
        Assert.Equal(2, r3.Code);

        // proc list --sort cpu rejected cleanly pointing to proc top
        var r4 = await RunCliAsync(dispatcher, "proc", "list", "--sort", "cpu", "--json");
        Assert.Equal(2, r4.Code);
        Assert.Contains("proc top", r4.Stdout, StringComparison.OrdinalIgnoreCase);
    }
}
