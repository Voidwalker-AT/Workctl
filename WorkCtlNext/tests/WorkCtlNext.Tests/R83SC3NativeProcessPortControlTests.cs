using System.Text.Json;
using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Observability;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83SC3NativeProcessPortControlTests
{
    private const string UserSid = "S-1-5-21-1001-2002-3003-1001";
    private const long TargetTicks = 639000000000000000L;

    private sealed class FakeNativeBackend : INativeProcessControlBackend
    {
        public CallerIdentitySnapshot Caller { get; set; } = new(9000, new HashSet<int> { 8000, 7000 }, 1, UserSid, false);
        public Dictionary<int, FakeProc> Procs { get; } = new();
        public NativeServiceInventorySnapshot ServiceInventory { get; set; } = new([], true, null);
        public Queue<IReadOnlyList<Win32SystemObservabilityInterop.RawPortEndpoint>> PortSnapshots { get; } = new();
        public IReadOnlyList<Win32SystemObservabilityInterop.RawPortEndpoint> DefaultPorts { get; set; } = [];
        public bool WaitExits { get; set; } = true;
        public int? WaitExitCode { get; set; } = 0;
        public int WmCloseCalls { get; private set; }
        public int TerminateCalls { get; private set; }
        public int SetPriorityCalls { get; private set; }
        public int DisposedHandles { get; private set; }

        public sealed class FakeProc
        {
            public int Pid { get; set; }
            public long CreationTicks { get; set; } = TargetTicks;
            public long? LiveTicksOverride { get; set; }
            public string Name { get; set; } = "disposable-worker";
            public string ExePath { get; set; } = @"C:\Temp\disposable-worker.exe";
            public int SessionId { get; set; } = 1;
            public string? OwnerSid { get; set; } = UserSid;
            public bool IsElevated { get; set; }
            public bool IsCritical { get; set; }
            public uint ProtectionLevel { get; set; }
            public string PriorityClass { get; set; } = "Normal";
            public List<IntPtr> Windows { get; } = [];
            public bool AccessDenied { get; set; }
        }

        public CallerIdentitySnapshot GetCallerIdentity() => Caller;

        public NativeProcessHandleInspection OpenAndInspectProcess(int pid, ProcessControlAccess access)
        {
            if (!Procs.TryGetValue(pid, out var p))
                return new(null, pid, null, null, null, null, null, null, null, null, null, true, false, 87, "not_found");
            if (p.AccessDenied)
                return new(null, pid, null, null, null, null, null, null, null, null, null, false, true, 5, "access_denied");
            var handle = new SafeProcessControlHandle(new IntPtr(pid), () => DisposedHandles++);
            return new(handle, pid, p.CreationTicks, p.Name, p.ExePath, p.SessionId, p.OwnerSid,
                p.IsElevated, p.IsCritical, p.ProtectionLevel, p.PriorityClass, false, false, 0, null);
        }

        public long? ReadCreationTimeTicksOnHandle(SafeProcessControlHandle handle)
        {
            int pid = handle.DangerousGetHandle().ToInt32();
            return Procs.TryGetValue(pid, out var p) ? (p.LiveTicksOverride ?? p.CreationTicks) : null;
        }

        public string? ReadPriorityClassOnHandle(SafeProcessControlHandle handle)
        {
            int pid = handle.DangerousGetHandle().ToInt32();
            return Procs.TryGetValue(pid, out var p) ? p.PriorityClass : null;
        }

        public (bool Success, int Win32Error, string? Error) SetPriorityClassOnHandle(SafeProcessControlHandle handle, string priorityLevel)
        {
            SetPriorityCalls++;
            int pid = handle.DangerousGetHandle().ToInt32();
            if (!Procs.TryGetValue(pid, out var p)) return (false, 6, "invalid_handle");
            p.PriorityClass = priorityLevel;
            return (true, 0, null);
        }

        public IReadOnlyList<IntPtr> FindClosableTopLevelWindows(int pid)
            => Procs.TryGetValue(pid, out var p) ? p.Windows : [];

        public (int PostedCount, string? Error) PostWmCloseToWindows(IReadOnlyList<IntPtr> windows)
        {
            WmCloseCalls++;
            return (windows.Count, windows.Count > 0 ? null : "no_windows");
        }

        public (bool Success, int Win32Error, string? Error) TerminateProcessOnHandle(SafeProcessControlHandle handle, uint exitCode = 1)
        {
            TerminateCalls++;
            return (true, 0, null);
        }

        public (bool Exited, int? ExitCode, bool Cancelled) WaitForExitOnHandle(SafeProcessControlHandle handle, TimeSpan timeout, CancellationToken cancellationToken)
            => cancellationToken.IsCancellationRequested ? (false, null, true) : (WaitExits, WaitExitCode, false);

        public NativeServiceInventorySnapshot EnumerateServiceInventory() => ServiceInventory;

        public (IReadOnlyList<Win32SystemObservabilityInterop.RawPortEndpoint> Endpoints, string? Error) EnumeratePortEndpoints()
            => (PortSnapshots.Count > 0 ? PortSnapshots.Dequeue() : DefaultPorts, null);
    }

    [Fact]
    public void ENTRY_SC3_01_ObservationalPortJoinIsExplicitlyNonAuthoritativeForMutation()
    {
        var rec = new Win32SystemObservabilityInterop.NativeProcessRecord(4242, 100, "worker", @"C:\Temp\worker.exe", 1, 1024, 1024, 10, TargetTicks, true, true, false);
        var mapped = WindowsTelemetryProvider.MapPortEndpoint(
            new Win32SystemObservabilityInterop.RawPortEndpoint("tcp", "ipv4", "127.0.0.1", 5050, "0.0.0.0", 0, "LISTEN", 4242, "loopback", null),
            new Dictionary<int, Win32SystemObservabilityInterop.NativeProcessRecord> { [4242] = rec },
            DateTimeOffset.UtcNow);

        Assert.Equal("OBSERVATIONAL_PID_JOIN", mapped.AttributionLevel);
        Assert.False(mapped.MutationAuthoritative);
    }

    [Fact]
    public void ENTRY_SC3_02_SessionIntelligence_Over64Submissions_EvictedOrUnknownNeverRegainsAuthority()
    {
        var reg = new SessionIntelligenceRegistry();
        string cwd = Path.GetTempPath();
        var session = reg.RegisterSession("w1", "ws1", "p1", "sess-sc3-02", CompletionShellKind.PowerShell7, cwd);

        CommandExecutionStartContext? first = null;
        CommandExecutionStartContext? latest = null;
        for (int i = 0; i < 75; i++)
        {
            latest = reg.BeginCommandExecution("sess-sc3-02", $"workctl proc list --limit {i + 1}");
            first ??= latest;
        }
        Assert.NotNull(first);
        Assert.NotNull(latest);
        Assert.Equal(latest!.ExecutionId, reg.GetLatestSubmissionId("sess-sc3-02"));

        // Consume active so latest is completed
        Assert.True(reg.TryConsumeCommandStartContext("sess-sc3-02", out _));
        CommandOutcomeRecord MakeOut(string id, long gen) => new(
            id, "sess-sc3-02", "ws1", null, gen, CommandLifecycleState.Completed,
            "workctl", "workctl", DateTimeOffset.UtcNow.AddMilliseconds(-5), DateTimeOffset.UtcNow,
            5, true, 0, true, 0, false, default, default, "ok", default);

        // Delayed evicted first submission arrives
        reg.RecordSessionOutcome("sess-sc3-02", new CommandOutcomeAssessment(MakeOut("evicted-1", session.Snapshot.ContextGeneration), "old", [], [], SubmissionId: first!.ExecutionId));
        Assert.Equal(latest.ExecutionId, reg.GetLatestSubmissionId("sess-sc3-02"));

        // Unknown submission ID arrives
        reg.RecordSessionOutcome("sess-sc3-02", new CommandOutcomeAssessment(MakeOut("unk-1", session.Snapshot.ContextGeneration), "unknown", [], [], SubmissionId: "sub-never-existed"));
        Assert.Equal(latest.ExecutionId, reg.GetLatestSubmissionId("sess-sc3-02"));

        // Duplicate outcome for latest keeps authority cleanly
        reg.RecordSessionOutcome("sess-sc3-02", new CommandOutcomeAssessment(MakeOut("lat-1", session.Snapshot.ContextGeneration), "latest", [], [], SubmissionId: latest.ExecutionId));
        reg.RecordSessionOutcome("sess-sc3-02", new CommandOutcomeAssessment(MakeOut("lat-2", session.Snapshot.ContextGeneration), "dup", [], [], SubmissionId: latest.ExecutionId));
        Assert.Equal(latest.ExecutionId, reg.GetLatestSubmissionId("sess-sc3-02"));

        // Close and reuse session cleanly resets state
        reg.UnregisterSession("sess-sc3-02");
        Assert.Null(reg.GetLatestSubmissionId("sess-sc3-02"));
        var reused = reg.RegisterSession("w1", "ws1", "p1", "sess-sc3-02", CompletionShellKind.PowerShell7, cwd);
        var fresh = reg.BeginCommandExecution("sess-sc3-02", "workctl sys summary");
        Assert.Equal(fresh!.ExecutionId, reg.GetLatestSubmissionId("sess-sc3-02"));
        Assert.NotEqual(latest.ExecutionId, fresh.ExecutionId);
    }

    [Fact]
    public async Task ENTRY_SC3_03_04_GpuDeep_UsesBoundedProcessRunner_WithTimeoutAndOutputCaps()
    {
        string tempBat = Path.Combine(Path.GetTempPath(), $"fake_smi_{Guid.NewGuid():N}.cmd");
        await File.WriteAllTextAsync(tempBat, "@echo off\r\necho test\r\n", TestContext.Current.CancellationToken);
        try
        {
            var fakeRunner = new StubProcessRunner
            {
                Handler = (_, _, _) => Task.FromResult(new SubprocessResult(
                    -1, string.Empty, string.Empty, 250, TimedOut: true, Cancelled: false, StartFailed: false,
                    StartError: null, OutputTruncated: true, ProcessId: 12345, TerminationAttempted: true, TerminationConfirmed: true))
            };
            var prov = new WindowsTelemetryProvider(processRunner: fakeRunner);
            var env = await prov.GetGpuDeepAsync(tempBat, TimeSpan.FromMilliseconds(250), 2048, TestContext.Current.CancellationToken);
            Assert.Equal("UNAVAILABLE", env.Availability);
            Assert.Equal(SystemObservationProvenance.Timeout, env.Provenance);
            Assert.Contains("nvidia_smi_timeout", env.DegradedReasons);
            Assert.Contains("child_termination_confirmed", env.DegradedReasons);
            Assert.Contains("nvidia_smi_output_truncated", env.DegradedReasons);
        }
        finally
        {
            if (File.Exists(tempBat)) File.Delete(tempBat);
        }
    }

    [Fact]
    public void ProtectedProcessPolicy_BlocksAllRequiredCategories_AndFailsClosedOnIncompleteServices()
    {
        var caller = new CallerIdentitySnapshot(9000, new HashSet<int> { 8000 }, 1, UserSid, false);
        var completeSvc = new NativeServiceInventorySnapshot([new("EventLog", "Event Log", 4, 32, 3940, "Automatic", [], "OK")], true, null);
        var incompleteSvc = new NativeServiceInventorySnapshot([], false, "enum_services_incomplete_more_data");

        AuthoritativeProcessIdentity MakeId(int pid, string name = "worker", int? sess = 1, string? sid = UserSid, bool elev = false, bool crit = false, uint prot = 0, bool svcHost = false)
            => new(pid, TargetTicks, DateTimeOffset.UtcNow, name, @"C:\Temp\worker.exe", sess, sid, elev, crit, prot, svcHost, svcHost ? ["EventLog"] : [], "Normal", true, "Win32HandleVerified");

        Assert.Equal("PROTECTED_SYSTEM_PID", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(4, "System"), caller, completeSvc).ReasonCode);
        Assert.Equal("PROTECTED_SELF_OR_ANCESTOR", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(9000), caller, completeSvc).ReasonCode);
        Assert.Equal("PROTECTED_SELF_OR_ANCESTOR", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(8000), caller, completeSvc).ReasonCode);
        Assert.Equal("PROTECTED_CRITICAL_PROCESS", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(5001, crit: true), caller, completeSvc).ReasonCode);
        Assert.Equal("PROTECTED_PPL_PROCESS", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(5002, prot: 1), caller, completeSvc).ReasonCode);
        Assert.Equal("PROTECTED_CROSS_SESSION", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(5003, sess: 0), caller, completeSvc).ReasonCode);
        Assert.Equal("PROTECTED_ELEVATED_TARGET", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(5004, elev: true), caller, completeSvc).ReasonCode);
        Assert.Equal("PROTECTED_CROSS_USER_OR_UNKNOWN_OWNER", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(5005, sid: null), caller, completeSvc).ReasonCode);
        Assert.Equal("PROTECTED_SYSTEM_INFRASTRUCTURE", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(5006, name: "lsass"), caller, completeSvc).ReasonCode);
        Assert.Equal("PROTECTED_SERVICE_HOST", SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(3940, svcHost: true), caller, completeSvc).ReasonCode);
        var failClosed = SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(5007), caller, incompleteSvc);
        Assert.False(failClosed.Allowed);
        Assert.True(failClosed.FailClosed);
        Assert.Equal("SERVICE_INVENTORY_INCOMPLETE", failClosed.ReasonCode);
        Assert.True(SystemMutationService.EvaluateProtectedProcessPolicy(MakeId(5008), caller, completeSvc).Allowed);
    }

    [Fact]
    public async Task ProcessLifecycle_PreviewDryRun_BareConfirm_PidReuse_GracefulStop_And_ForcedKill()
    {
        var backend = new FakeNativeBackend();
        backend.Procs[4001] = new FakeNativeBackend.FakeProc { Pid = 4001 }; // headless (0 windows)
        backend.Procs[4002] = new FakeNativeBackend.FakeProc { Pid = 4002 };
        backend.Procs[4002].Windows.Add(new IntPtr(0x1001));
        var svc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(Path.Combine(Path.GetTempPath(), $"workctl_sc3_test_{Guid.NewGuid():N}.json")));

        // Preview & dry-run never mutate
        var prev = await svc.ExecuteProcKillAsync(4001, confirmed: false, dryRun: false, expectedCreationTicks: null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, prev.Status);
        Assert.False(prev.Mutated);
        Assert.Equal(0, backend.TerminateCalls);

        var dry = await svc.ExecuteProcKillAsync(4001, confirmed: true, dryRun: true, expectedCreationTicks: TargetTicks, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.DryRunOnly, dry.Status);
        Assert.False(dry.Mutated);
        Assert.Equal(0, backend.TerminateCalls);

        // Bare --confirm without ticks rejected
        var bare = await svc.ExecuteProcKillAsync(4001, confirmed: true, dryRun: false, expectedCreationTicks: null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.Blocked, bare.Status);
        Assert.Equal("CONFIRMATION_IDENTITY_REQUIRED", bare.ErrorCode);
        Assert.Equal(0, backend.TerminateCalls);

        // PID reuse / creation ticks mismatch rejected
        var mismatch = await svc.ExecuteProcKillAsync(4001, confirmed: true, dryRun: false, expectedCreationTicks: TargetTicks + 999, TestContext.Current.CancellationToken, prev.Authorization.ApprovalId, prev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.TargetChanged, mismatch.Status);
        Assert.Equal("TARGET_IDENTITY_MISMATCH", mismatch.ErrorCode);
        Assert.Equal(0, backend.TerminateCalls);

        // Non-GUI graceful stop returns GRACEFUL_STOP_UNSUPPORTED and NEVER escalates to kill
        var nonGuiPrev = await svc.ExecuteProcStopAsync(4001, confirmed: false, dryRun: false, expectedCreationTicks: null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, nonGuiPrev.Status);
        var nonGui = await svc.ExecuteProcStopAsync(4001, confirmed: true, dryRun: false, expectedCreationTicks: TargetTicks, TestContext.Current.CancellationToken, nonGuiPrev.Authorization.ApprovalId, nonGuiPrev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.GracefulStopUnsupported, nonGui.Status);
        Assert.False(nonGui.Mutated);
        Assert.Equal(0, backend.WmCloseCalls);
        Assert.Equal(0, backend.TerminateCalls);

        // GUI graceful stop posts WM_CLOSE and confirms exit
        var guiPrev = await svc.ExecuteProcStopAsync(4002, confirmed: false, dryRun: false, expectedCreationTicks: null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, guiPrev.Status);
        var guiStop = await svc.ExecuteProcStopAsync(4002, confirmed: true, dryRun: false, expectedCreationTicks: TargetTicks, TestContext.Current.CancellationToken, guiPrev.Authorization.ApprovalId, guiPrev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.Executed, guiStop.Status);
        Assert.True(guiStop.Mutated);
        Assert.True(guiStop.ExitConfirmed);
        Assert.Equal(1, backend.WmCloseCalls);
        Assert.Equal(0, backend.TerminateCalls);

        // Single-use replay rejected
        var replay = await svc.ExecuteProcStopAsync(4002, confirmed: true, dryRun: false, expectedCreationTicks: TargetTicks, TestContext.Current.CancellationToken, guiPrev.Authorization.ApprovalId, guiPrev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.Blocked, replay.Status);
        Assert.Equal("APPROVAL_ALREADY_CONSUMED", replay.ErrorCode);

        // Confirmed forced kill succeeds and closes handles cleanly
        var killPrev = await svc.ExecuteProcKillAsync(4001, confirmed: false, dryRun: false, expectedCreationTicks: null, TestContext.Current.CancellationToken);
        var kill = await svc.ExecuteProcKillAsync(4001, confirmed: true, dryRun: false, expectedCreationTicks: TargetTicks, TestContext.Current.CancellationToken, killPrev.Authorization.ApprovalId, killPrev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.Executed, kill.Status);
        Assert.True(kill.Mutated);
        Assert.Equal(1, backend.TerminateCalls);
        Assert.True(backend.DisposedHandles >= 6);
    }

    [Fact]
    public async Task PriorityControl_InspectReadOnly_AllowedMutation_RestoreHint_And_RejectsHighRealtime()
    {
        var backend = new FakeNativeBackend();
        backend.Procs[4100] = new FakeNativeBackend.FakeProc { Pid = 4100, PriorityClass = "Normal" };
        var svc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(Path.Combine(Path.GetTempPath(), $"workctl_sc3_test_{Guid.NewGuid():N}.json")));

        var ro = await svc.ExecuteProcPriorityAsync(4100, null, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.ReadOnly, ro.Status);
        Assert.Equal("Normal", ro.PreviousPriority);
        Assert.Equal(0, backend.SetPriorityCalls);

        var high = await svc.ExecuteProcPriorityAsync(4100, "High", true, false, TargetTicks, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.Blocked, high.Status);
        Assert.Equal("PRIORITY_LEVEL_DISALLOWED", high.ErrorCode);
        Assert.Equal(0, backend.SetPriorityCalls);

        var rt = await svc.ExecuteProcPriorityAsync(4100, "RealTime", true, false, TargetTicks, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.Blocked, rt.Status);
        Assert.Equal("PRIORITY_LEVEL_DISALLOWED", rt.ErrorCode);

        var setPrev = await svc.ExecuteProcPriorityAsync(4100, "BelowNormal", false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, setPrev.Status);
        var set = await svc.ExecuteProcPriorityAsync(4100, "BelowNormal", true, false, TargetTicks, TestContext.Current.CancellationToken, setPrev.Authorization.ApprovalId, setPrev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.Executed, set.Status);
        Assert.True(set.Mutated);
        Assert.Equal("Normal", set.PreviousPriority);
        Assert.Equal("BelowNormal", set.NewPriority);
        Assert.Equal("VERIFIED_APPLIED", set.PriorityVerificationStatus);
        Assert.Contains("proc priority 4100 Normal", set.ReversibleRestoreCommand);
        Assert.DoesNotContain("--confirm", set.ReversibleRestoreCommand);
        Assert.Equal(1, backend.SetPriorityCalls);
    }

    [Fact]
    public async Task PortFree_Filters_Ambiguity_TimeWait_Revalidation_And_PostActionStates()
    {
        var backend = new FakeNativeBackend();
        backend.Procs[4201] = new FakeNativeBackend.FakeProc { Pid = 4201 };
        backend.Procs[4202] = new FakeNativeBackend.FakeProc { Pid = 4202 };
        var svc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(Path.Combine(Path.GetTempPath(), $"workctl_sc3_test_{Guid.NewGuid():N}.json")));

        // TIME_WAIT rejected
        backend.DefaultPorts = [new("tcp", "ipv4", "127.0.0.1", 8100, "127.0.0.1", 55000, "TIME_WAIT", 0, "loopback", null)];
        var tw = await svc.ExecutePortFreeAsync(8100, "tcp", null, null, null, true, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.Blocked, tw.Status);
        Assert.Equal("TIME_WAIT_NOT_MUTABLE", tw.ErrorCode);

        // Multiple owners -> AMBIGUOUS_TARGET
        backend.DefaultPorts =
        [
            new("tcp", "ipv4", "127.0.0.1", 8101, "0.0.0.0", 0, "LISTEN", 4201, "loopback", null),
            new("tcp", "ipv6", "::1", 8101, "::", 0, "LISTEN", 4202, "loopback", null)
        ];
        var amb = await svc.ExecutePortFreeAsync(8101, "tcp", null, null, null, true, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.AmbiguousTarget, amb.Status);
        Assert.Equal("AMBIGUOUS_TARGET", amb.ErrorCode);

        // Handle-held socket revalidation detects moved port -> TARGET_CHANGED (zero mutation)
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8102, "0.0.0.0", 0, "LISTEN", 4201, "loopback", null)]);
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8102, "0.0.0.0", 0, "LISTEN", 4201, "loopback", null)]);
        var movedPrev = await svc.ExecutePortFreeAsync(8102, "tcp", "ipv4", "127.0.0.1", null, true, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, movedPrev.Status);
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8102, "0.0.0.0", 0, "LISTEN", 4201, "loopback", null)]);
        backend.PortSnapshots.Enqueue([]); // vanished before recheck
        var moved = await svc.ExecutePortFreeAsync(8102, "tcp", "ipv4", "127.0.0.1", null, true, true, false, TargetTicks, TestContext.Current.CancellationToken, movedPrev.Authorization.ApprovalId, movedPrev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.TargetChanged, moved.Status);
        Assert.Equal("PORT_OWNER_CHANGED", moved.ErrorCode);
        Assert.Equal(0, backend.TerminateCalls);

        // Confirmed force port free -> PROCESS_EXITED_PORT_RELEASED
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8103, "0.0.0.0", 0, "LISTEN", 4201, "loopback", null)]);
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8103, "0.0.0.0", 0, "LISTEN", 4201, "loopback", null)]);
        var freedPrev = await svc.ExecutePortFreeAsync(8103, "tcp", "ipv4", "127.0.0.1", null, true, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, freedPrev.Status);
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8103, "0.0.0.0", 0, "LISTEN", 4201, "loopback", null)]);
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8103, "0.0.0.0", 0, "LISTEN", 4201, "loopback", null)]);
        backend.PortSnapshots.Enqueue([]);
        var freed = await svc.ExecutePortFreeAsync(8103, "tcp", "ipv4", "127.0.0.1", null, true, true, false, TargetTicks, TestContext.Current.CancellationToken, freedPrev.Authorization.ApprovalId, freedPrev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.ProcessExitedPortReleased, freed.Status);
        Assert.True(freed.Mutated);
        Assert.True(freed.ExitConfirmed);
        Assert.Equal(1, backend.TerminateCalls);

        // Post-action rebound by another PID -> PROCESS_EXITED_PORT_REBOUND
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8104, "0.0.0.0", 0, "LISTEN", 4202, "loopback", null)]);
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8104, "0.0.0.0", 0, "LISTEN", 4202, "loopback", null)]);
        var reboundPrev = await svc.ExecutePortFreeAsync(8104, "tcp", "ipv4", "127.0.0.1", null, true, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, reboundPrev.Status);
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8104, "0.0.0.0", 0, "LISTEN", 4202, "loopback", null)]);
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8104, "0.0.0.0", 0, "LISTEN", 4202, "loopback", null)]);
        backend.PortSnapshots.Enqueue([new("tcp", "ipv4", "127.0.0.1", 8104, "0.0.0.0", 0, "LISTEN", 4999, "loopback", null)]);
        var rebound = await svc.ExecutePortFreeAsync(8104, "tcp", "ipv4", "127.0.0.1", null, true, true, false, TargetTicks, TestContext.Current.CancellationToken, reboundPrev.Authorization.ApprovalId, reboundPrev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.ProcessExitedPortRebound, rebound.Status);
        Assert.Equal(4999, rebound.ReboundOwnerPid);
    }

    [Fact]
    public async Task CliOutput_HumanReadableAndJson_CompletionAndCorrectionSafety()
    {
        var backend = new FakeNativeBackend();
        backend.Procs[4300] = new FakeNativeBackend.FakeProc { Pid = 4300, PriorityClass = "Normal" };
        var mutSvc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(Path.Combine(Path.GetTempPath(), $"workctl_sc3_cli_{Guid.NewGuid():N}.json")));
        var cfg = WorkctlPathsConfig.FromEnvironment();
        var disp = new CapabilityDispatcher(cfg, new StubProcessRunner(), policyMode: DispatcherPolicyMode.GuardedSystemControl, systemMutation: mutSvc);

        // Human-readable output when --json omitted (ENTRY-10)
        var swHuman = new StringWriter();
        var cliHuman = new AgentCli(disp, swHuman, new StringWriter());
        int rcHuman = await cliHuman.ExecuteAsync(["proc", "priority", "4300"], TestContext.Current.CancellationToken);
        Assert.Equal(0, rcHuman);
        string humanOut = swHuman.ToString();
        Assert.Contains("[proc.priority.inspect]", humanOut);
        Assert.DoesNotContain("\u001b", humanOut, StringComparison.Ordinal);

        // ANSI-free JSON when --json passed
        var swJson = new StringWriter();
        var cliJson = new AgentCli(disp, swJson, new StringWriter());
        int rcJson = await cliJson.ExecuteAsync(["proc", "priority", "4300", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, rcJson);
        using var doc = JsonDocument.Parse(swJson.ToString());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("READ_ONLY", doc.RootElement.GetProperty("data").GetProperty("status").GetString());

        // Completion for priority levels includes Idle..AboveNormal and excludes High/RealTime
        var comp = disp.StructuredCompletion.Complete(new StructuredCompletionRequest("workctl proc priority 4300 ", 27, CompletionShellKind.PowerShell7, Path.GetTempPath(), MaxItems: 20));
        Assert.Contains(comp.Candidates, c => c.InsertText == "BelowNormal");
        Assert.DoesNotContain(comp.Candidates, c => c.InsertText is "High" or "RealTime");

        // Command correction safety guard
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl proc list", "workctl proc kill 1234", CommandRiskLevel.Destructive));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl proc kill 1234", "workctl proc kill 1234 --confirm", CommandRiskLevel.Destructive));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl port free 3000", "workctl port free 3000 --force", CommandRiskLevel.Destructive));
        Assert.False(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl proc list", "workctl proc inspect 1234", CommandRiskLevel.ReadOnly));
    }
}
