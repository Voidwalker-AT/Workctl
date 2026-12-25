using System.Diagnostics;
using System.Net.NetworkInformation;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83SC2HardwareSystemObservabilityTests
{
    [Fact]
    public void ENTRY02_ProcessTop_RejectsPidReuseAfterSample2BeforeInventory()
    {
        // Sample 1 and Sample 2 match creation ticks (1000), but final inventory record has reused PID (2000)
        double? reused = WindowsTelemetryProvider.ComputeMatchedTopCpuPercent(
            sample1CreationTicks: 1000,
            sample2CreationTicks: 1000,
            inventoryCreationTicks: 2000,
            sample1Cpu100Ns: 1_000_000,
            sample2Cpu100Ns: 3_000_000,
            sample1Timestamp: 1000,
            sample2Timestamp: 1000 + Stopwatch.Frequency,
            stopwatchFrequency: Stopwatch.Frequency,
            logicalProcs: 8);
        Assert.Null(reused);

        // When all three match, valid bounded CPU percentage is returned
        double? matched = WindowsTelemetryProvider.ComputeMatchedTopCpuPercent(
            sample1CreationTicks: 1000,
            sample2CreationTicks: 1000,
            inventoryCreationTicks: 1000,
            sample1Cpu100Ns: 1_000_000,
            sample2Cpu100Ns: 5_000_000, // 400 ms CPU
            sample1Timestamp: 1000,
            sample2Timestamp: 1000 + Stopwatch.Frequency, // 1000 ms elapsed
            stopwatchFrequency: Stopwatch.Frequency,
            logicalProcs: 8);
        Assert.NotNull(matched);
        Assert.Equal(5.0, matched!.Value, 2);
    }

    [Fact]
    public void ENTRY03_MissingMemoryInfo_EmitsNullNotZero()
    {
        var entry = new SafeProcessEntry(
            Pid: 42, ParentPid: 4, Name: "ProtectedSvc", StartTimeUtc: null, ExecutableName: null,
            WorkingSetBytes: null, PrivateMemoryBytes: null, CpuPercent: null, TotalCpuMs: null,
            ThreadCount: 2, AccessState: SystemObservationProvenance.AccessDenied,
            CreationTimeUtcTicks: null, HasMemoryInfo: false);
        Assert.False(entry.HasMemoryInfo);
        Assert.Null(entry.WorkingSetBytes);
        Assert.Null(entry.PrivateMemoryBytes);
    }

    [Fact]
    public void ENTRY05_ExpiredPidHints_AbstainsInsteadOfReturningStaleItems()
    {
        var telemetry = new WindowsTelemetryProvider();
        telemetry.SeedExpiredPidHintsForTests([(99999, "stale-proc")]);
        var hints = telemetry.GetCachedPidHints(10);
        // Expired snapshot must abstain (empty) rather than returning stale PID 99999
        Assert.Empty(hints);
    }

    [Fact]
    public void ENTRY04_PortOwnershipStates_DistinguishObservedAndUnowned()
    {
        var now = DateTimeOffset.UtcNow;
        var empty = new Dictionary<int, Win32SystemObservabilityInterop.NativeProcessRecord>();
        var unowned = WindowsTelemetryProvider.MapPortEndpoint(
            new Win32SystemObservabilityInterop.RawPortEndpoint("tcp", "ipv4", "127.0.0.1", 8080, "0.0.0.0", 0, "TIME_WAIT", 0, "loopback", null),
            empty, now);
        Assert.Equal("UNOWNED_KERNEL_OR_TIME_WAIT", unowned.OwnershipState);
        Assert.Equal("UNOWNED", unowned.AttributionLevel);

        var observed = WindowsTelemetryProvider.MapPortEndpoint(
            new Win32SystemObservabilityInterop.RawPortEndpoint("tcp", "ipv4", "127.0.0.1", 8081, "0.0.0.0", 0, "LISTEN", 4242, "loopback", null),
            new Dictionary<int, Win32SystemObservabilityInterop.NativeProcessRecord>
            {
                [4242] = new(4242, 4, "svc.exe", null, 1, 0, 0, 0, 0, false, false, true)
            }, now);
        Assert.Equal("OBSERVED_PID_ONLY", observed.OwnershipState);
        Assert.Equal("OBSERVED_PID_ONLY", observed.AttributionLevel);

        var missing = WindowsTelemetryProvider.MapPortEndpoint(
            new Win32SystemObservabilityInterop.RawPortEndpoint("tcp", "ipv4", "127.0.0.1", 8082, "0.0.0.0", 0, "LISTEN", 987654, "loopback", null),
            empty, now);
        Assert.Equal("UNKNOWN_OR_EXITED", missing.OwnershipState);
        Assert.Equal("UNRESOLVED", missing.AttributionLevel);
    }

    [Fact]
    public void ENTRY06_OlderOutcomeArrival_NeverRegressesLatestSubmissionAuthority()
    {
        var reg = new SessionIntelligenceRegistry();
        string cwd = Path.GetTempPath();
        var session = reg.RegisterSession("win-1", "ws-1", "pane-1", "sess-e06", CompletionShellKind.PowerShell7, cwd);

        var startA = reg.BeginCommandExecution("sess-e06", "workctl gpu status");
        Assert.NotNull(startA);
        Assert.Equal(startA!.ExecutionId, reg.GetLatestSubmissionId("sess-e06"));

        var startB = reg.BeginCommandExecution("sess-e06", "workctl power status");
        Assert.NotNull(startB);
        Assert.Equal(startB!.ExecutionId, reg.GetLatestSubmissionId("sess-e06"));

        CommandOutcomeRecord MakeOutcome(string id, bool ok) => new(
            OutcomeId: id, SessionId: "sess-e06", WorkspaceId: "ws-1", ProjectId: null,
            ContextGeneration: session.Snapshot.ContextGeneration, LifecycleState: CommandLifecycleState.Completed,
            ObservedCommandCategory: "workctl", KnownCatalogCommandId: "workctl",
            StartedAtUtc: DateTimeOffset.UtcNow.AddMilliseconds(-20), CompletedAtUtc: DateTimeOffset.UtcNow,
            ElapsedMs: 20, ObservedSuccess: ok, NativeExitCode: ok ? 0 : 1, PowerShellSucceeded: ok,
            NonTerminatingErrorCount: 0, WasInterrupted: false, ErrorCategory: default, Certainty: default,
            SymptomSummary: ok ? "ok" : "late failure", Provenance: default);

        var assessA = new CommandOutcomeAssessment(MakeOutcome("out-a", false), "late failure A", [], [], SubmissionId: startA.ExecutionId);
        reg.RecordSessionOutcome("sess-e06", assessA);
        Assert.Equal(startB.ExecutionId, reg.GetLatestSubmissionId("sess-e06"));

        Assert.True(reg.TryConsumeCommandStartContext("sess-e06", out _));
        var assessB = new CommandOutcomeAssessment(MakeOutcome("out-b", true), "ok B", [], [], SubmissionId: startB.ExecutionId);
        reg.RecordSessionOutcome("sess-e06", assessB);
        Assert.Equal(startB.ExecutionId, reg.GetLatestSubmissionId("sess-e06"));

        // Second late outcome for A after B completes must NEVER regress authority
        reg.RecordSessionOutcome("sess-e06", assessA);
        Assert.Equal(startB.ExecutionId, reg.GetLatestSubmissionId("sess-e06"));
    }

    [Fact]
    public void SC2_GpuStatus_EnumeratesAdaptersWithExplicitGlobalUnknown()
    {
        var telemetry = new WindowsTelemetryProvider();
        var env = telemetry.GetGpuStatus();
        Assert.Equal("gpu.status", env.Capability);
        Assert.Equal("standard_user", env.RequiredPrivilege);
        Assert.True(env.Data.AdapterCount >= 1);
        Assert.All(env.Data.Adapters, a =>
        {
            Assert.False(string.IsNullOrWhiteSpace(a.AdapterLuid));
            Assert.Equal("UNKNOWN", a.GlobalVramAvailabilityStatus);
        });
    }

    [Fact]
    public void SC2_GpuCounterInstanceParser_And_NvidiaSmiCsvParser_HandleEdgeCases()
    {
        var parsed = Win32HardwareObservabilityInterop.ParseGpuCounterInstance("pid_4321_luid_0x00000000_0x00011B9F_phys_0_eng_0_engtype_3D");
        Assert.NotNull(parsed);
        Assert.Equal(4321, parsed!.Value.Pid);
        Assert.Equal("luid_0x00000000_0x00011B9F", parsed.Value.Luid);
        Assert.Equal("3D", parsed.Value.EngType);
        Assert.Null(Win32HardwareObservabilityInterop.ParseGpuCounterInstance("malformed_instance"));

        var dev = WindowsTelemetryProvider.ParseNvidiaSmiCsvLine(
            "NVIDIA GeForce RTX 2050, 560.94, 4096 MiB, 128 MiB, 3968 MiB, [N/A], N/A, 42, 8.50 W, Not Supported, 1200 MHz, 6000 MHz, P8");
        Assert.Equal("NVIDIA GeForce RTX 2050", dev.Name);
        Assert.Equal(42.0, dev.TemperatureCelsius);
        Assert.Null(dev.GpuUtilizationPercent);
        Assert.Null(dev.MemoryUtilizationPercent);
        Assert.Null(dev.PowerLimitWatts);
        Assert.Contains("utilization.gpu", dev.UnavailableFields);
        Assert.Contains("power.limit", dev.UnavailableFields);
    }

    [Fact]
    public void SC2_ThermalStatus_ReportsAcpiHonestlyAndDefersOmenMon()
    {
        var telemetry = new WindowsTelemetryProvider();
        var env = telemetry.GetThermalStatus();
        Assert.Equal("thermal.status", env.Capability);
        Assert.Equal("UNAVAILABLE_STANDARD_USER", env.Data.CpuPackageTempAvailability);
        Assert.Equal("OMENMON_TELEMETRY_DEFERRED_TO_SC6", env.Data.OmenMonStatus);
        Assert.All(env.Data.Sensors, s =>
        {
            Assert.Equal("acpi_thermal_zone", s.SensorType);
            Assert.NotEqual(0.0, s.TemperatureCelsius);
        });
    }

    [Fact]
    public void SC2_PowerStatus_Plans_And_BatteryHealthArithmetic()
    {
        Assert.Equal(85.0, WindowsTelemetryProvider.ComputeBatteryHealthPercent(42500, 50000));
        Assert.Null(WindowsTelemetryProvider.ComputeBatteryHealthPercent(42500, 0));
        Assert.Null(WindowsTelemetryProvider.ComputeBatteryHealthPercent(42500, null));
        Assert.Null(WindowsTelemetryProvider.ComputeBatteryHealthPercent(-10, 50000));
        Assert.Null(WindowsTelemetryProvider.ComputeBatteryHealthPercent(999999, 50000));

        var telemetry = new WindowsTelemetryProvider();
        var status = telemetry.GetPowerStatus();
        Assert.Equal("power.status", status.Capability);
        Assert.False(string.IsNullOrWhiteSpace(status.Data.ActivePlanGuid));

        var plans = telemetry.GetPowerPlans();
        Assert.Equal("power.plans", plans.Capability);
        Assert.True(plans.Data.PlanCount >= 1);

        var bat = telemetry.GetPowerBattery();
        Assert.Equal("power.battery", bat.Capability);
    }

    [Fact]
    public void SC2_Services_And_Network_ReadOnlyContracts()
    {
        var telemetry = new WindowsTelemetryProvider();
        var svcs = telemetry.GetServiceList(stateFilter: "Running", limit: 25);
        Assert.Equal("svc.list", svcs.Capability);
        Assert.True(svcs.Data.TotalEnumerated > 0);
        Assert.All(svcs.Data.Services, s => Assert.Equal("Running", s.CurrentState));

        var missing = telemetry.GetServiceInspect("WorkCtlNonExistentService_99999");
        Assert.Equal("NOT_FOUND", missing.Availability);
        Assert.False(missing.Data.Found);

        Assert.Equal("Loopback", WindowsTelemetryProvider.ClassifyNetworkInterface(NetworkInterfaceType.Loopback, OperationalStatus.Up, "Loopback", "Loopback"));
        Assert.Equal("Disconnected", WindowsTelemetryProvider.ClassifyNetworkInterface(NetworkInterfaceType.Ethernet, OperationalStatus.Down, "Ethernet", "Realtek"));
        Assert.Equal("VPN", WindowsTelemetryProvider.ClassifyNetworkInterface(NetworkInterfaceType.Ethernet, OperationalStatus.Up, "Tailscale", "WireGuard Tunnel"));

        var nics = telemetry.GetNetworkInterfaces();
        Assert.Equal("net.interfaces", nics.Capability);
        Assert.True(nics.Data.InterfaceCount >= 1);

        var conns = telemetry.GetNetworkConnections(limit: 25);
        Assert.Equal("net.connections", conns.Capability);
    }

    [Fact]
    public async Task SC2_CompletionAndCliContract_CompletesSC2AndRejectsUnsupportedFlags()
    {
        var svc = new StructuredCompletionService(
            serviceHintsProvider: () => [("EventLog", "Windows Event Log (Running)")]);

        var resGpu = svc.Complete(new StructuredCompletionRequest("workctl gpu ", 12));
        Assert.Contains(resGpu.Candidates, c => c.InsertText == "status");
        Assert.Contains(resGpu.Candidates, c => c.InsertText == "procs");
        Assert.Contains(resGpu.Candidates, c => c.InsertText == "deep");

        var resSvc = svc.Complete(new StructuredCompletionRequest("workctl svc inspect Ev", 22));
        Assert.Contains(resSvc.Candidates, c => c.InsertText == "EventLog");

        // SC.4.1 reconciled contract: `svc stop` is now a registered preview/dry-run command.
        // Completion must return safe service/preview candidates without ever injecting privileged execution flags or credentials.
        var resSvcStop = svc.Complete(new StructuredCompletionRequest("workctl svc stop ", 17));
        Assert.Contains(resSvcStop.Candidates, c => c.InsertText == "EventLog");
        Assert.Contains(resSvcStop.Candidates, c => c.InsertText == "--dry-run");
        Assert.DoesNotContain(resSvcStop.Candidates, c => c.InsertText.Contains("--execute", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resSvcStop.Candidates, c => c.InsertText.Contains("--confirm", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resSvcStop.Candidates, c => c.InsertText.Contains("--force", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resSvcStop.Candidates, c => c.InsertText.Contains("token", StringComparison.OrdinalIgnoreCase) || c.InsertText.Contains("approval", StringComparison.OrdinalIgnoreCase) || c.InsertText.Contains("nonce", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resSvcStop.Candidates, c => c.InsertText.Contains("elevate", StringComparison.OrdinalIgnoreCase) || c.InsertText.Contains("sudo", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resSvcStop.Candidates, c => c.InsertText == "*");
        // Unsupported mutation subcommands must still return 0 suggestions
        Assert.Empty(svc.Complete(new StructuredCompletionRequest("workctl power set ", 18)).Candidates);
        Assert.Empty(svc.Complete(new StructuredCompletionRequest("workctl fan ", 12)).Candidates);

        // CLI strict flag rejection on SC.2 commands
        var cfg = new WorkctlPathsConfig(Path.GetTempPath(), "wsctl", "pwsh", "ulvo", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        var disp = new CapabilityDispatcher(cfg, new ProcessRunner());
        static async Task<int> RunCliAsync(CapabilityDispatcher d, params string[] args)
        {
            using var sw = new StringWriter();
            using var ew = new StringWriter();
            var cli = new AgentCli(d, sw, ew);
            return await cli.ExecuteAsync(args, TestContext.Current.CancellationToken);
        }
        Assert.Equal(2, await RunCliAsync(disp, "gpu", "status", "--port", "80"));
        Assert.Equal(2, await RunCliAsync(disp, "power", "plans", "--set", "balanced"));
        Assert.Equal(2, await RunCliAsync(disp, "svc", "stop", "EventLog"));
    }
}
