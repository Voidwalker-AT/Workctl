using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83SC1NativeSystemObservabilityTests
{
    private static CapabilityDispatcher CreateDispatcher()
        => new(new WorkctlPathsConfig(Environment.CurrentDirectory, "wsctl", "pwsh", "ulvo", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)), new ProcessRunner());

    // === Section 2C Prerequisite Regression Tests ===

    [Fact]
    public void Section2C_ValidateCorrectionContext_RequiresIndependentSubmissionId_AndIdentityDimensions_ForInsert()
    {
        var cand = new CommandCorrectionCandidate(
            CorrectionId: "corr-sc1-1",
            RuleFamily: CommandCorrectionRuleFamily.SubcommandTypo,
            Title: "Fix subcommand typo",
            SuggestedCommand: "workctl port who 3000",
            ActionKind: "InsertCommand",
            Risk: CommandRiskLevel.ReadOnly,
            Confidence: 0.92,
            GroundingReason: "Typo in subcommand",
            Provenance: CommandKnowledgeProvenance.BuiltInContract,
            SessionId: "sess-1",
            WorkspaceId: "ws-1",
            ContextGeneration: 10,
            WorkingDirectory: @"C:\repo\work",
            OriginalCommandRedacted: "workctl port woh 3000",
            RequiresConfirmation: false,
            AutoExecute: false,
            SubmissionId: "sub-42",
            ProjectId: "proj-1",
            RuntimeBindingId: "rt-1",
            ProviderCapabilityId: "ulvo",
            ShellKind: CompletionShellKind.PowerShell7);

        // Missing expectedSubmissionId MUST be blocked
        var missingSub = CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-1", "ws-1", 10, @"C:\repo\work",
            currentProjectId: "proj-1", currentRuntimeBindingId: "rt-1",
            currentShellKind: CompletionShellKind.PowerShell7, currentProviderCapabilityId: "ulvo",
            expectedSubmissionId: null);
        Assert.False(missingSub.IsValid);

        // Mismatched expectedSubmissionId MUST be blocked
        var wrongSub = CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-1", "ws-1", 10, @"C:\repo\work",
            currentProjectId: "proj-1", currentRuntimeBindingId: "rt-1",
            currentShellKind: CompletionShellKind.PowerShell7, currentProviderCapabilityId: "ulvo",
            expectedSubmissionId: "sub-99");
        Assert.False(wrongSub.IsValid);

        // Missing currentProjectId when candidate requires ProjectId MUST be blocked
        var missingProj = CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-1", "ws-1", 10, @"C:\repo\work",
            currentProjectId: null, currentRuntimeBindingId: "rt-1",
            currentShellKind: CompletionShellKind.PowerShell7, currentProviderCapabilityId: "ulvo",
            expectedSubmissionId: "sub-42");
        Assert.False(missingProj.IsValid);

        // All matching independently supplied identities MUST pass
        var ok = CommandCorrectionEngine.ValidateCorrectionContext(
            cand, "sess-1", "ws-1", 10, @"C:\repo\work",
            currentProjectId: "proj-1", currentRuntimeBindingId: "rt-1",
            currentShellKind: CompletionShellKind.PowerShell7, currentProviderCapabilityId: "ulvo",
            expectedSubmissionId: "sub-42");
        Assert.True(ok.IsValid);
    }

    // === SC.1A Read-Only Registration & Policy Tests ===

    [Fact]
    public async Task SC1_All12Capabilities_RegisteredAsReadOnly_AndAgentCliPreservesMutationBlocks()
    {
        var disp = CreateDispatcher();
        string[] expectedIds =
        [
            "sys.summary", "sys.health", "sys.hardware", "sys.security",
            "proc.list", "proc.inspect", "proc.tree", "proc.top",
            "port.list", "port.who", "disk.list", "disk.usage"
        ];

        foreach (string id in expectedIds)
        {
            Assert.True(disp.Registry.TryGet(id, out var cap), $"Missing capability {id}");
            Assert.Equal(RiskClassification.ReadOnly, cap!.Risk);
        }

        // Negative control: AgentCli must still block mutating commands
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = new AgentCli(disp, stdout, stderr);
        int rc = await cli.ExecuteAsync(["kill", "1234", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(2, rc);
        Assert.Contains("POLICY_BLOCKED", stdout.ToString());
    }

    // === SC.1B System Observation Tests ===

    [Fact]
    public void SC1B_SystemObservation_SummaryHealthHardwareSecurity_AreValidAndNonElevated()
    {
        var wmp = new WindowsMachineProvider();

        var sum = wmp.GetSystemSummary();
        Assert.Equal("sys.summary", sum.Capability);
        Assert.Equal("standard_user", sum.PrivilegeLevel);
        Assert.True(sum.Data.LogicalProcessors >= 1);
        Assert.True(sum.Data.Memory.UsablePhysicalBytes > 0);
        Assert.True(sum.Data.Memory.CommitLimitBytes > 0);
        Assert.Contains("separately", sum.Data.Memory.AccountingNote, StringComparison.OrdinalIgnoreCase);

        var health = wmp.GetSystemHealth();
        Assert.Equal("sys.health", health.Capability);
        Assert.Contains(health.Data.OverallStatus, new[] { "OK", "WARNING", "DEGRADED" });

        var hw1 = wmp.GetSystemHardware();
        var hw2 = wmp.GetSystemHardware();
        Assert.Equal("sys.hardware", hw1.Capability);
        Assert.True(hw2.Data.FromStaticCache);
        Assert.Equal(SystemObservationProvenance.CachedProvider, hw2.Provenance);

        var sec = wmp.GetSystemSecurity();
        Assert.Equal("sys.security", sec.Capability);
        Assert.NotEqual("ELEVATED_ADMIN", sec.Data.ElevationState);
    }

    // === SC.1C Process Observation Tests ===

    [Fact]
    public async Task SC1C_ProcessObservation_ListInspectTreeTop_AndNegativeControls()
    {
        var disp = CreateDispatcher();
        int myPid = Environment.ProcessId;

        var list = disp.Telemetry.GetSafeProcessList(limit: 500, sort: ProcessSortField.Pid);
        Assert.Contains(list.Data.Processes, p => p.Pid == myPid);
        Assert.False(list.Data.IsIntervalSampled);
        Assert.All(list.Data.Processes, p => Assert.Null(p.CpuPercent));

        var insp = disp.Telemetry.GetSafeProcessInspect(myPid);
        Assert.NotNull(insp.Data);
        Assert.Equal(myPid, insp.Data!.Pid);
        Assert.Contains("omitted", insp.Data.PrivacyNote, StringComparison.OrdinalIgnoreCase);

        var badInsp = disp.Telemetry.GetSafeProcessInspect(-5);
        Assert.Null(badInsp.Data);
        Assert.Equal("INVALID_ARGUMENT", badInsp.Availability);

        var tree = disp.Telemetry.GetSafeProcessTree(limit: 500);
        Assert.True(tree.Data.TotalProcesses > 0);
        Assert.True(tree.Data.RootCount > 0);

        var top = await disp.Telemetry.GetSafeProcessTopAsync(limit: 10, intervalMs: 120, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(top.Data.IsIntervalSampled);
        Assert.Equal(WindowsTelemetryProvider.CpuNormalizationPercentOfTotalMachine, top.Data.CpuNormalizationConvention);
        Assert.True(top.Data.SampleIntervalMs >= 100);
    }

    // === SC.1D Live Native Port Ownership Tests ===

    [Fact]
    public void SC1D_PortObservation_LiveTcpIPv4_AndUdpIPv4_Ownership_AndCleanup()
    {
        var disp = CreateDispatcher();
        int myPid = Environment.ProcessId;

        int tcpPort;
        using (var tcpListener = new TcpListener(IPAddress.Loopback, 0))
        {
            tcpListener.Start();
            tcpPort = ((IPEndPoint)tcpListener.LocalEndpoint).Port;

            var who = disp.Telemetry.GetPortWho(tcpPort);
            Assert.Contains(who.Data.Matches, m =>
                m.Protocol == "TCP" &&
                m.AddressFamily == "IPv4" &&
                m.LocalPort == tcpPort &&
                m.State == "LISTEN" &&
                m.BindingScope == "Loopback" &&
                m.OwningPid == myPid);

            var list = disp.Telemetry.GetPortList(protocolFilter: "tcp", stateFilter: "LISTEN", limit: 1000);
            Assert.Contains(list.Data.Endpoints, e => e.LocalPort == tcpPort && e.OwningPid == myPid);
        }

        // After close, endpoint must disappear
        var afterClose = disp.Telemetry.GetPortWho(tcpPort);
        Assert.DoesNotContain(afterClose.Data.Matches, m => m.Protocol == "TCP" && m.State == "LISTEN" && m.OwningPid == myPid);

        // Live UDP IPv4 socket must report State == BOUND (never LISTEN)
        using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            int udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            var udpWho = disp.Telemetry.GetPortWho(udpPort);
            Assert.Contains(udpWho.Data.Matches, m =>
                m.Protocol == "UDP" &&
                m.AddressFamily == "IPv4" &&
                m.LocalPort == udpPort &&
                m.State == "BOUND" &&
                m.State != "LISTEN" &&
                m.OwningPid == myPid);
        }

        // Negative control: invalid port
        var invalid = disp.Telemetry.GetPortWho(70000);
        Assert.Equal("INVALID_ARGUMENT", invalid.Availability);
    }

    // === SC.1E Storage Observation Tests ===

    [Fact]
    public void SC1E_DiskObservation_ListAndVolumeScopedUsage_BlocksUncAndMissingPath()
    {
        var disp = CreateDispatcher();
        var list = disp.Telemetry.GetDiskList();
        Assert.True(list.Data.ReadyVolumeCount >= 1);

        var usage = disp.Telemetry.GetDiskUsage(Environment.CurrentDirectory);
        Assert.Equal("AVAILABLE", usage.Availability);
        Assert.Equal("volume_usage", usage.Data.AccountingScope);
        Assert.NotNull(usage.Data.Volume);
        Assert.True(usage.Data.Volume!.TotalBytes > 0);

        // Negative control: UNC network path blocked by default
        var unc = disp.Telemetry.GetDiskUsage(@"\\localhost\c$");
        Assert.Equal("BLOCKED_NETWORK_PATH", unc.Availability);
        Assert.True(unc.Data.IsNetworkPath);

        // Negative control: missing path
        var missing = disp.Telemetry.GetDiskUsage(@"C:\WorkCtl_SC1_NonExistent_Path_99999");
        Assert.Equal("PATH_NOT_FOUND", missing.Availability);
    }

    // === CLI JSON Output Hygiene (No ANSI) & Exit Codes ===

    [Fact]
    public async Task SC1_AgentCli_EmitsCleanJsonWithoutAnsi_AndRejectsInvalidArguments()
    {
        var disp = CreateDispatcher();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = new AgentCli(disp, stdout, stderr);

        int rc = await cli.ExecuteAsync(["sys", "summary", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, rc);
        string raw = stdout.ToString();
        Assert.DoesNotContain((char)27, raw);
        using var doc = JsonDocument.Parse(raw);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("sys.summary", doc.RootElement.GetProperty("capability").GetString());

        // Invalid PID argument via CLI
        var out2 = new StringWriter();
        var err2 = new StringWriter();
        var cli2 = new AgentCli(disp, out2, err2);
        int rc2 = await cli2.ExecuteAsync(["proc", "inspect", "-42", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(2, rc2);
    }

    // === Unified Native Intelligence (Completion, Correction, Guide) ===

    [Fact]
    public void SC1_UnifiedIntelligence_EmptyHistoryCompletion_Correction_AndGuide()
    {
        var disp = CreateDispatcher();
        var completionSvc = disp.StructuredCompletion;

        // Empty-history Top-1 completion for SC.1 commands
        var r1 = completionSvc.Complete(new StructuredCompletionRequest("workctl sys summ", 16, CompletionShellKind.PowerShell7, Environment.CurrentDirectory));
        Assert.NotEmpty(r1.Candidates);
        Assert.Equal("summary", r1.Candidates[0].InsertText);

        var r2 = completionSvc.Complete(new StructuredCompletionRequest("workctl port wh", 15, CompletionShellKind.PowerShell7, Environment.CurrentDirectory));
        Assert.NotEmpty(r2.Candidates);
        Assert.Equal("who", r2.Candidates[0].InsertText);

        var r3 = completionSvc.Complete(new StructuredCompletionRequest("workctl proc ins", 16, CompletionShellKind.PowerShell7, Environment.CurrentDirectory));
        Assert.NotEmpty(r3.Candidates);
        Assert.Equal("inspect", r3.Candidates[0].InsertText);

        var r4 = completionSvc.Complete(new StructuredCompletionRequest("workctl disk us", 15, CompletionShellKind.PowerShell7, Environment.CurrentDirectory));
        Assert.NotEmpty(r4.Candidates);
        Assert.Equal("usage", r4.Candidates[0].InsertText);

        // Unimplemented SC.2+/SC.6 subcommands must NOT be suggested as executable subcommands
        var rUnimpl = completionSvc.Complete(new StructuredCompletionRequest("workctl fan ", 12, CompletionShellKind.PowerShell7, Environment.CurrentDirectory));
        Assert.DoesNotContain(rUnimpl.Candidates, c => c.Category.ToString() == "Subcommand");
        Assert.DoesNotContain(rUnimpl.Candidates, c => c.InsertText.Contains("fan", StringComparison.OrdinalIgnoreCase));

        // Strict zero-candidate abstention on unknown tool
        var rUnknown = completionSvc.Complete(new StructuredCompletionRequest("workctl_unknown_xyz_999 ", 24, CompletionShellKind.PowerShell7, Environment.CurrentDirectory));
        Assert.Empty(rUnknown.Candidates);

        // Deterministic command correction for misspelled SC.1 commands (insert-only)
        var outcome = CommandOutcomeIntelligence.Assess(new CommandOutcomeClassificationInput(
            SessionId: "sess-sc1",
            WorkspaceId: "ws-sc1",
            ContextGeneration: 1,
            LifecycleState: CommandLifecycleState.Completed,
            ObservedSuccess: false,
            NativeExitCode: 2,
            PowerShellSucceeded: false,
            NonTerminatingErrorCount: 0,
            WasInterrupted: false,
            TransientEvidenceSnippet: "Unknown CLI command 'port woh'.",
            Provenance: OutcomeEvidenceProvenance.TerminalOsc133,
            ObservedCommandText: "workctl port woh 3000",
            KnownCatalogCommandId: "workctl",
            ShellKind: CompletionShellKind.PowerShell7,
            SubmissionId: "sub-sc1-1",
            TerminalCwd: Environment.CurrentDirectory));
        Assert.NotNull(outcome.Corrections);
        Assert.NotEmpty(outcome.Corrections!);
        Assert.Equal("workctl port who 3000", outcome.Corrections![0].SuggestedCommand);
        Assert.False(outcome.Corrections[0].AutoExecute);

        // Guide integration
        var guideHits = GuideCatalog.Search("port who", "workctl");
        Assert.Contains(guideHits, g => g.Id == "workctl.port.who");
    }
}
