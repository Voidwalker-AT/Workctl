using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorkCtlNext.Core;
using static WorkCtlNext.Core.ManagedProcessLifecycle;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83SC31MutationSafetyClosureTests : IDisposable
{
    private const long Ticks = 639100000000000000L;
    private readonly string _tempDir;

    public R83SC31MutationSafetyClosureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"workctl_sc31_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private string NewStorePath(string name) => Path.Combine(_tempDir, $"{name}_{Guid.NewGuid():N}.json");

    private sealed class MockBackend : INativeProcessControlBackend
    {
        public CallerIdentitySnapshot Caller { get; set; } = new(
            2000, new HashSet<int> { 2000, 1500 }, 1, "S-1-5-21-1001", false, true, true, null);

        public Dictionary<int, MockProc> Procs { get; } = new();
        public Queue<(IReadOnlyList<Win32SystemObservabilityInterop.RawPortEndpoint> Endpoints, string? Error)> PortReads { get; } = new();
        public IReadOnlyList<Win32SystemObservabilityInterop.RawPortEndpoint> DefaultPorts { get; set; } = [];
        public string? DefaultPortError { get; set; }
        public int TerminateCalls { get; private set; }
        public int SetPriorityCalls { get; private set; }
        public int VerifiedWmCloseCalls { get; private set; }
        public bool FailPriorityWrite { get; set; }
        public bool FailPriorityReadback { get; set; }
        public string? OverridePriorityReadback { get; set; }
        public bool FailVerifiedWmClose { get; set; }
        public string? VerifiedWmCloseError { get; set; }
        public bool WaitReturnsNotExited { get; set; }

        public sealed class MockProc
        {
            public int Pid { get; init; }
            public string Name { get; set; } = "disposable_worker";
            public string? ExePath { get; set; } = @"C:\Temp\disposable_worker.exe";
            public long? CreationTicks { get; set; } = Ticks;
            public int SessionId { get; set; } = 1;
            public string? OwnerSid { get; set; } = "S-1-5-21-1001";
            public bool? IsElevated { get; set; } = false;
            public bool? IsCritical { get; set; } = false;
            public uint? ProtectionLevel { get; set; } = 0;
            public string PriorityClass { get; set; } = "Normal";
            public bool Alive { get; set; } = true;
            public List<IntPtr> Windows { get; } = new();
        }

        public CallerIdentitySnapshot GetCallerIdentity() => Caller;

        public NativeProcessHandleInspection OpenAndInspectProcess(int pid, ProcessControlAccess access)
        {
            if (!Procs.TryGetValue(pid, out var p) || !p.Alive)
                return new(null, pid, null, null, null, null, null, null, null, null, null, true, false, 87, "not_found");
            var h = new SafeProcessControlHandle(new IntPtr(pid), () => { });
            return new(h, p.Pid, p.CreationTicks, p.Name, p.ExePath, p.SessionId,
                p.OwnerSid, p.IsElevated, p.IsCritical, p.ProtectionLevel, p.PriorityClass, false, false, 0, null);
        }

        public long? ReadCreationTimeTicksOnHandle(SafeProcessControlHandle handle) =>
            Procs.TryGetValue(handle.DangerousGetHandle().ToInt32(), out var p) && p.Alive ? p.CreationTicks : null;

        public string? ReadPriorityClassOnHandle(SafeProcessControlHandle handle)
        {
            if (FailPriorityReadback) return null;
            if (OverridePriorityReadback is not null) return OverridePriorityReadback;
            return Procs.TryGetValue(handle.DangerousGetHandle().ToInt32(), out var p) && p.Alive ? p.PriorityClass : null;
        }

        public (bool Success, int Win32Error, string? Error) SetPriorityClassOnHandle(SafeProcessControlHandle handle, string priorityLevel)
        {
            SetPriorityCalls++;
            if (FailPriorityWrite) return (false, 5, "set_priority_failed");
            if (Procs.TryGetValue(handle.DangerousGetHandle().ToInt32(), out var p) && p.Alive)
            {
                p.PriorityClass = priorityLevel;
                return (true, 0, null);
            }
            return (false, 87, "not_found");
        }

        public IReadOnlyList<IntPtr> FindClosableTopLevelWindows(int pid) =>
            Procs.TryGetValue(pid, out var p) && p.Alive ? p.Windows.ToArray() : [];

        public (int PostedCount, string? Error) PostWmCloseToWindows(IReadOnlyList<IntPtr> windows) =>
            (windows.Count, null);

        public (int PostedCount, string? Error) PostWmCloseToWindowsVerified(
            IReadOnlyList<IntPtr> windows, int expectedPid, long expectedCreationTicks, SafeProcessControlHandle processHandle)
        {
            VerifiedWmCloseCalls++;
            if (FailVerifiedWmClose)
                return (0, VerifiedWmCloseError ?? "TARGET_WINDOW_IDENTITY_CHANGED");
            if (Procs.TryGetValue(expectedPid, out var p) && p.Alive && p.CreationTicks == expectedCreationTicks)
            {
                p.Alive = false;
                return (windows.Count, null);
            }
            return (0, "TARGET_WINDOW_IDENTITY_CHANGED");
        }

        public (bool Success, int Win32Error, string? Error) TerminateProcessOnHandle(SafeProcessControlHandle handle, uint exitCode = 1)
        {
            TerminateCalls++;
            if (Procs.TryGetValue(handle.DangerousGetHandle().ToInt32(), out var p) && p.Alive)
            {
                if (!WaitReturnsNotExited) p.Alive = false;
                return (true, 0, null);
            }
            return (false, 87, "not_found");
        }

        public (bool Exited, int? ExitCode, bool Cancelled) WaitForExitOnHandle(SafeProcessControlHandle handle, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (WaitReturnsNotExited) return (false, null, false);
            bool dead = !Procs.TryGetValue(handle.DangerousGetHandle().ToInt32(), out var p) || !p.Alive;
            return (dead, dead ? 0 : null, false);
        }

        public NativeServiceInventorySnapshot EnumerateServiceInventory() =>
            new([], true, null);

        public (IReadOnlyList<Win32SystemObservabilityInterop.RawPortEndpoint> Endpoints, string? Error) EnumeratePortEndpoints() =>
            PortReads.Count > 0 ? PortReads.Dequeue() : (DefaultPorts, DefaultPortError);
    }

    private sealed class MockDialogOps : IDialogWindowOperations
    {
        public List<ObservedErrorDialog> Dialogs { get; } = new();
        public Func<long, int, long, string, bool>? VerifyIdentityHook { get; set; }
        public int CloseCalls { get; private set; }
        public HashSet<long> ClosedHwnds { get; } = new();

        public IReadOnlyList<ObservedErrorDialog> EnumerateVisibleErrorDialogs() => Dialogs.ToArray();
        public bool VerifyDialogIdentity(long hwnd, int expectedPid, long expectedCreationTicks, string expectedClassName) =>
            VerifyIdentityHook is not null ? VerifyIdentityHook(hwnd, expectedPid, expectedCreationTicks, expectedClassName) : true;
        public bool PostCloseToDialog(long hwnd) { CloseCalls++; ClosedHwnds.Add(hwnd); return true; }
        public bool IsWindowAlive(long hwnd) => !ClosedHwnds.Contains(hwnd);
    }

    [Fact]
    public async Task SC31_01_CrossProcessApprovalStore_SingleUse_Expiry_Tampering_CorruptFailClosed_And_NoPlaintextTokenOnDisk()
    {
        DateTimeOffset now = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        string storePath = NewStorePath("approvals");
        var backend = new MockBackend();
        backend.Procs[5001] = new MockBackend.MockProc { Pid = 5001, PriorityClass = "Normal" };

        // Process A issues preview approval
        var storeA = new MutationApprovalStore(storePath, null, () => now);
        var svcA = new SystemMutationService(backend, approvalStore: storeA);
        var preview = await svcA.ExecuteProcPriorityAsync(5001, "BelowNormal", confirmed: false, dryRun: false, expectedCreationTicks: null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, preview.Status);
        Assert.False(string.IsNullOrWhiteSpace(preview.Authorization.ApprovalId));
        Assert.False(string.IsNullOrWhiteSpace(preview.Authorization.ApprovalToken));
        Assert.NotNull(preview.Authorization.ExpiresAtUtc);

        // Dry-run NEVER issues approval token
        var dry = await svcA.ExecuteProcPriorityAsync(5001, "BelowNormal", confirmed: true, dryRun: true, expectedCreationTicks: Ticks, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.DryRunOnly, dry.Status);
        Assert.Null(dry.Authorization.ApprovalToken);

        // Disk file MUST NOT contain plaintext approval token
        string rawDisk = File.ReadAllText(storePath);
        Assert.DoesNotContain(preview.Authorization.ApprovalToken!, rawDisk, StringComparison.Ordinal);

        // Bare --confirm without approval rejected
        var bare = await svcA.ExecuteProcPriorityAsync(5001, "BelowNormal", confirmed: true, dryRun: false, expectedCreationTicks: Ticks, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.Blocked, bare.Status);
        Assert.Equal("APPROVAL_REQUIRED", bare.ErrorCode);

        // Tampered token rejected
        var tampered = await svcA.ExecuteProcPriorityAsync(5001, "BelowNormal", confirmed: true, dryRun: false, expectedCreationTicks: Ticks, TestContext.Current.CancellationToken, preview.Authorization.ApprovalId, "bad-token-xyz");
        Assert.Equal(NativeMutationStatus.Blocked, tampered.Status);
        Assert.Equal("APPROVAL_TOKEN_INVALID", tampered.ErrorCode);

        // Scope mismatch (different requested priority) rejected
        var scopeMismatch = await svcA.ExecuteProcPriorityAsync(5001, "Idle", confirmed: true, dryRun: false, expectedCreationTicks: Ticks, TestContext.Current.CancellationToken, preview.Authorization.ApprovalId, preview.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.Blocked, scopeMismatch.Status);
        Assert.Equal("APPROVAL_BINDING_MISMATCH", scopeMismatch.ErrorCode);

        // Process B (separate store instance pointing to same file) consumes approval cleanly
        var storeB = new MutationApprovalStore(storePath, null, () => now.AddSeconds(10));
        var svcB = new SystemMutationService(backend, approvalStore: storeB);
        var exec = await svcB.ExecuteProcPriorityAsync(5001, "BelowNormal", confirmed: true, dryRun: false, expectedCreationTicks: Ticks, TestContext.Current.CancellationToken, preview.Authorization.ApprovalId, preview.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.Executed, exec.Status);
        Assert.Equal(NativeMutationStatus.VerifiedApplied, exec.PriorityVerificationStatus);

        // Process C replays consumed approval against STILL-RUNNING process -> REJECTED!
        var storeC = new MutationApprovalStore(storePath, null, () => now.AddSeconds(15));
        var svcC = new SystemMutationService(backend, approvalStore: storeC);
        var replay = await svcC.ExecuteProcPriorityAsync(5001, "BelowNormal", confirmed: true, dryRun: false, expectedCreationTicks: Ticks, TestContext.Current.CancellationToken, preview.Authorization.ApprovalId, preview.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.Blocked, replay.Status);
        Assert.Equal("APPROVAL_ALREADY_CONSUMED", replay.ErrorCode);
        Assert.Equal(1, backend.SetPriorityCalls);

        // Expired approval rejected
        var preview2 = await svcA.ExecuteProcPriorityAsync(5001, "Normal", confirmed: false, dryRun: false, expectedCreationTicks: null, TestContext.Current.CancellationToken);
        var storeExpired = new MutationApprovalStore(storePath, null, () => now.AddMinutes(10));
        var svcExpired = new SystemMutationService(backend, approvalStore: storeExpired);
        var expired = await svcExpired.ExecuteProcPriorityAsync(5001, "Normal", confirmed: true, dryRun: false, expectedCreationTicks: Ticks, TestContext.Current.CancellationToken, preview2.Authorization.ApprovalId, preview2.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.Blocked, expired.Status);
        Assert.Equal("APPROVAL_EXPIRED", expired.ErrorCode);

        // Corrupt store fails closed and preserves backup
        string corruptPath = NewStorePath("corrupt_approvals");
        File.WriteAllText(corruptPath, "{broken_json!!!");
        var corruptSvc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(corruptPath, null, () => now));
        var corruptRes = await corruptSvc.ExecuteProcPriorityAsync(5001, "Normal", confirmed: true, dryRun: false, expectedCreationTicks: Ticks, TestContext.Current.CancellationToken, "id1", "tok1");
        Assert.Equal(NativeMutationStatus.Blocked, corruptRes.Status);
        Assert.Equal("APPROVAL_STORE_CORRUPT", corruptRes.ErrorCode);
        Assert.True(Directory.GetFiles(_tempDir, "corrupt_approvals*.corrupt.*.json").Length >= 1);
    }

    [Fact]
    public async Task SC31_02_FailClosedProcessProtection_UnknownFieldsBlockedOnMutation_ReadOnlyInspectStillWorks()
    {
        var backend = new MockBackend();
        backend.Procs[5101] = new MockBackend.MockProc { Pid = 5101, IsCritical = null };
        backend.Procs[5102] = new MockBackend.MockProc { Pid = 5102, ProtectionLevel = null };
        backend.Procs[5103] = new MockBackend.MockProc { Pid = 5103, IsElevated = null };
        backend.Procs[5104] = new MockBackend.MockProc { Pid = 5104 };
        var svc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(NewStorePath("prot")));

        var r1 = await svc.ExecuteProcKillAsync(5101, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.Blocked, r1.Status);
        Assert.Equal("TARGET_CRITICAL_STATUS_UNKNOWN", r1.ErrorCode);

        var r2 = await svc.ExecuteProcKillAsync(5102, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.Blocked, r2.Status);
        Assert.Equal("TARGET_PROTECTION_LEVEL_UNKNOWN", r2.ErrorCode);

        var r3 = await svc.ExecuteProcKillAsync(5103, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.Blocked, r3.Status);
        Assert.Equal("TARGET_ELEVATION_STATUS_UNKNOWN", r3.ErrorCode);

        // Read-only priority inspection still works even when critical/protection/elevation are unknown
        var ro = await svc.ExecuteProcPriorityAsync(5101, null, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.ReadOnly, ro.Status);
        Assert.Equal("Normal", ro.PreviousPriority);

        // Incomplete caller ancestry fails closed on mutation
        backend.Caller = backend.Caller with { AncestryComplete = false, AncestryError = "toolhelp_failed" };
        var r4 = await svc.ExecuteProcKillAsync(5104, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.Blocked, r4.Status);
        Assert.Equal("CALLER_ANCESTRY_INCOMPLETE", r4.ErrorCode);
    }

    [Fact]
    public async Task SC31_03_StandardUserCallerBoundary_RejectsElevatedOrUnverifiedCallerAcrossAllFourPaths()
    {
        var backend = new MockBackend();
        backend.Procs[5201] = new MockBackend.MockProc { Pid = 5201 };
        backend.DefaultPorts = [new("tcp", "ipv4", "127.0.0.1", 8201, "0.0.0.0", 0, "LISTEN", 5201, "loopback", null)];
        var svc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(NewStorePath("elev")));

        backend.Caller = backend.Caller with { IsElevated = true, ElevationVerified = true };
        Assert.Equal("ELEVATED_CALLER_DISALLOWED_IN_SC3", (await svc.ExecuteProcStopAsync(5201, false, false, null, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("ELEVATED_CALLER_DISALLOWED_IN_SC3", (await svc.ExecuteProcKillAsync(5201, false, false, null, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("ELEVATED_CALLER_DISALLOWED_IN_SC3", (await svc.ExecuteProcPriorityAsync(5201, "BelowNormal", false, false, null, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("ELEVATED_CALLER_DISALLOWED_IN_SC3", (await svc.ExecutePortFreeAsync(8201, "tcp", "ipv4", "127.0.0.1", null, true, false, false, null, TestContext.Current.CancellationToken)).ErrorCode);

        backend.Caller = backend.Caller with { IsElevated = false, ElevationVerified = false };
        Assert.Equal("CALLER_ELEVATION_UNKNOWN", (await svc.ExecuteProcStopAsync(5201, false, false, null, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("CALLER_ELEVATION_UNKNOWN", (await svc.ExecuteProcKillAsync(5201, false, false, null, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("CALLER_ELEVATION_UNKNOWN", (await svc.ExecuteProcPriorityAsync(5201, "BelowNormal", false, false, null, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("CALLER_ELEVATION_UNKNOWN", (await svc.ExecutePortFreeAsync(8201, "tcp", "ipv4", "127.0.0.1", null, true, false, false, null, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal(0, backend.TerminateCalls);
        Assert.Equal(0, backend.SetPriorityCalls);
    }

    [Fact]
    public async Task SC31_04_PortFree_ExactEndpointBinding_CollateralEndpoints_And_HonestVerificationUnavailable()
    {
        var backend = new MockBackend();
        backend.Procs[5301] = new MockBackend.MockProc { Pid = 5301 };
        var svc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(NewStorePath("port")));

        var twoEndpoints = new Win32SystemObservabilityInterop.RawPortEndpoint[]
        {
            new("tcp", "ipv4", "127.0.0.1", 8301, "0.0.0.0", 0, "LISTEN", 5301, "loopback", null),
            new("tcp", "ipv4", "127.0.0.1", 8302, "0.0.0.0", 0, "LISTEN", 5301, "loopback", null)
        };
        backend.PortReads.Enqueue((twoEndpoints, null));
        backend.PortReads.Enqueue((twoEndpoints, null));
        var prev = await svc.ExecutePortFreeAsync(8301, "tcp", "ipv4", "127.0.0.1", null, true, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, prev.Status);
        Assert.NotNull(prev.CollateralEndpoints);
        Assert.Single(prev.CollateralEndpoints!);
        Assert.Equal(8302, prev.CollateralEndpoints![0].LocalPort);

        // Handle-held revalidation enumeration error -> PORT_REVALIDATION_UNAVAILABLE (zero mutation)
        backend.PortReads.Enqueue((twoEndpoints, null));
        backend.PortReads.Enqueue(([], "GetExtendedTcpTable failed"));
        var revalErr = await svc.ExecutePortFreeAsync(8301, "tcp", "ipv4", "127.0.0.1", null, true, true, false, Ticks, TestContext.Current.CancellationToken, prev.Authorization.ApprovalId, prev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.PortVerificationUnavailable, revalErr.Status);
        Assert.Equal("PORT_REVALIDATION_UNAVAILABLE", revalErr.ErrorCode);
        Assert.Equal(0, backend.TerminateCalls);

        // Post-action socket enumeration error -> PORT_VERIFICATION_UNAVAILABLE (never falsely claims released!)
        backend.PortReads.Enqueue((twoEndpoints, null));
        backend.PortReads.Enqueue((twoEndpoints, null));
        var prev2 = await svc.ExecutePortFreeAsync(8301, "tcp", "ipv4", "127.0.0.1", null, true, false, false, null, TestContext.Current.CancellationToken);
        backend.PortReads.Enqueue((twoEndpoints, null));
        backend.PortReads.Enqueue((twoEndpoints, null));
        backend.DefaultPorts = [];
        backend.DefaultPortError = "iphlpapi_unavailable";
        var postErr = await svc.ExecutePortFreeAsync(8301, "tcp", "ipv4", "127.0.0.1", null, true, true, false, Ticks, TestContext.Current.CancellationToken, prev2.Authorization.ApprovalId, prev2.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.PortVerificationUnavailable, postErr.Status);
        Assert.Equal("PORT_VERIFICATION_UNAVAILABLE", postErr.ErrorCode);
        Assert.Equal("iphlpapi_unavailable", postErr.PostActionVerificationError);
    }

    [Fact]
    public async Task SC31_05_PriorityHonestReadback_ExpectedCurrentPriority_And_SafeRestoreHint()
    {
        var backend = new MockBackend();
        backend.Procs[5401] = new MockBackend.MockProc { Pid = 5401, PriorityClass = "High" };
        var svc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(NewStorePath("prio")));

        // Expected current priority mismatch on confirmed execution -> TARGET_CHANGED (zero mutation)
        var prevMmCheck = await svc.ExecuteProcPriorityAsync(5401, "Normal", false, false, null, TestContext.Current.CancellationToken, expectedCurrentPriority: "Idle");
        var mismatch = await svc.ExecuteProcPriorityAsync(5401, "Normal", true, false, Ticks, TestContext.Current.CancellationToken, prevMmCheck.Authorization.ApprovalId, prevMmCheck.Authorization.ApprovalToken, expectedCurrentPriority: "Idle");
        Assert.Equal(NativeMutationStatus.TargetChanged, mismatch.Status);
        Assert.Equal("EXPECTED_CURRENT_PRIORITY_MISMATCH", mismatch.ErrorCode);
        Assert.Equal(0, backend.SetPriorityCalls);

        // Lowering from High -> Normal MUST NOT emit restore command for disallowed High priority
        var prevHigh = await svc.ExecuteProcPriorityAsync(5401, "Normal", false, false, null, TestContext.Current.CancellationToken, expectedCurrentPriority: "High");
        var execHigh = await svc.ExecuteProcPriorityAsync(5401, "Normal", true, false, Ticks, TestContext.Current.CancellationToken, prevHigh.Authorization.ApprovalId, prevHigh.Authorization.ApprovalToken, expectedCurrentPriority: "High");
        Assert.Equal(NativeMutationStatus.Executed, execHigh.Status);
        Assert.Equal(NativeMutationStatus.VerifiedApplied, execHigh.PriorityVerificationStatus);
        Assert.Null(execHigh.ReversibleRestoreCommand);

        // Readback unavailable -> APPLIED_READBACK_UNAVAILABLE (never fabricates NewPriority = requested)
        var prevRb = await svc.ExecuteProcPriorityAsync(5401, "BelowNormal", false, false, null, TestContext.Current.CancellationToken);
        backend.FailPriorityReadback = true;
        var rbUnavail = await svc.ExecuteProcPriorityAsync(5401, "BelowNormal", true, false, Ticks, TestContext.Current.CancellationToken, prevRb.Authorization.ApprovalId, prevRb.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.AppliedReadbackUnavailable, rbUnavail.Status);
        Assert.Equal(NativeMutationStatus.AppliedReadbackUnavailable, rbUnavail.PriorityVerificationStatus);
        Assert.Null(rbUnavail.NewPriority);

        // Readback mismatch -> APPLIED_READBACK_MISMATCH
        backend.FailPriorityReadback = false;
        backend.Procs[5401].PriorityClass = "Normal";
        var prevMm = await svc.ExecuteProcPriorityAsync(5401, "BelowNormal", false, false, null, TestContext.Current.CancellationToken);
        backend.OverridePriorityReadback = "Idle";
        var rbMm = await svc.ExecuteProcPriorityAsync(5401, "BelowNormal", true, false, Ticks, TestContext.Current.CancellationToken, prevMm.Authorization.ApprovalId, prevMm.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.AppliedReadbackMismatch, rbMm.Status);
        Assert.Equal(NativeMutationStatus.AppliedReadbackMismatch, rbMm.PriorityVerificationStatus);
        Assert.Equal("Idle", rbMm.NewPriority);
    }

    [Fact]
    public async Task SC31_06_PreDispatchWindowRevalidation_RejectsStaleOrReusedWindowBeforeWmClose()
    {
        var backend = new MockBackend();
        backend.Procs[5501] = new MockBackend.MockProc { Pid = 5501 };
        backend.Procs[5501].Windows.Add(new IntPtr(0x2001));
        var svc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(NewStorePath("win")));

        var prev = await svc.ExecuteProcStopAsync(5501, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(NativeMutationStatus.PreviewOnly, prev.Status);

        backend.FailVerifiedWmClose = true;
        backend.VerifiedWmCloseError = "TARGET_WINDOW_IDENTITY_CHANGED";
        var res = await svc.ExecuteProcStopAsync(5501, true, false, Ticks, TestContext.Current.CancellationToken, prev.Authorization.ApprovalId, prev.Authorization.ApprovalToken);
        Assert.Equal(NativeMutationStatus.Failed, res.Status);
        Assert.Equal("WM_CLOSE_FAILED", res.ErrorCode);
        Assert.Equal(1, backend.VerifiedWmCloseCalls);
        Assert.True(backend.Procs[5501].Alive);
    }

    [Fact]
    public void SC31_07_DurableAtomicProcessOwnershipLedger_NineStates_CorruptPreservation_And_RecoverableUnconfirmed()
    {
        string ledgerPath = NewStorePath("ledger");
        var backend = new MockBackend();
        backend.Procs[6001] = new MockBackend.MockProc { Pid = 6001, Name = "cmd.exe", CreationTicks = Ticks };
        backend.WaitReturnsNotExited = true;

        var ledger = new ProcessOwnershipLedger(ledgerPath);
        ledger.Register(new OwnedResourceEntry(
            RunId: "run-1", FixtureId: "fix-1", Pid: 6001, CreationTimeUtcTicks: Ticks,
            ExecutablePath: @"C:\Temp\cmd.exe", ProcessName: "cmd.exe",
            ExpectedCleanupAction: "terminate", RegisteredAtUtc: DateTimeOffset.UtcNow,
            State: ProcessOwnershipLedger.LedgerStates.Active));

        // First cleanup fails to confirm exit -> TERMINATION_UNCONFIRMED (NOT closed!)
        var r1 = ledger.CleanupAllActive(backend, waitTimeoutMs: 50);
        Assert.Single(r1);
        Assert.Equal(ProcessOwnershipLedger.LedgerStates.TerminationUnconfirmed, r1[0].Outcome);
        Assert.Equal(ProcessOwnershipLedger.LedgerStates.TerminationUnconfirmed, ledger.Snapshot()[0].State);

        // Subsequent recovery run picks up TERMINATION_UNCONFIRMED and confirms exit -> EXIT_CONFIRMED
        backend.WaitReturnsNotExited = false;
        var ledgerReload = new ProcessOwnershipLedger(ledgerPath);
        var r2 = ledgerReload.CleanupAllActive(backend, waitTimeoutMs: 50);
        Assert.Single(r2);
        Assert.Equal(ProcessOwnershipLedger.LedgerStates.ExitConfirmed, r2[0].Outcome);
        Assert.Equal(ProcessOwnershipLedger.LedgerStates.ExitConfirmed, ledgerReload.Snapshot()[0].State);

        // Corrupt ledger -> IsCorrupt == true and .corrupt.<timestamp>.json preserved
        string corruptLedgerPath = NewStorePath("corrupt_ledger");
        File.WriteAllText(corruptLedgerPath, "NOT_JSON{{{");
        var corruptLedger = new ProcessOwnershipLedger(corruptLedgerPath);
        Assert.True(corruptLedger.IsCorrupt);
        Assert.NotNull(corruptLedger.CorruptBackupPath);
        Assert.True(File.Exists(corruptLedger.CorruptBackupPath!));
        Assert.Contains(corruptLedger.Snapshot(), e => e.State == ProcessOwnershipLedger.LedgerStates.LedgerCorrupt);
    }

    [Fact]
    public void SC31_08_OwnedErrorDialogGuard_StrictClassifier_Denylist_PreDispatchRevalidation_And_DoNotCloseDefault()
    {
        var ops = new MockDialogOps();
        var now = DateTimeOffset.UtcNow;
        // 1. Denied UAC dialog even with matching PID/ticks -> DO_NOT_CLOSE
        ops.Dialogs.Add(new ObservedErrorDialog(
            Hwnd: 0x3001, OwningPid: 7001, ClassName: "#32770", Title: "User Account Control",
            ChildTexts: ["Do you want to allow this app to make changes?"], CapturedAtUtc: now,
            OwnerCreationTimeUtcTicks: Ticks, OwnerProcessName: "consent.exe"));
        // 2. Unowned app error dialog (wrong ticks / PID reuse) -> DO_NOT_CLOSE
        ops.Dialogs.Add(new ObservedErrorDialog(
            Hwnd: 0x3002, OwningPid: 7001, ClassName: "#32770", Title: "cmd.exe - Application Error",
            ChildTexts: ["The application was unable to start correctly (0xc0000142)."], CapturedAtUtc: now,
            OwnerCreationTimeUtcTicks: Ticks + 999, OwnerProcessName: "cmd.exe"));
        // 3. Owned authentic app error dialog -> DISMISSED_VERIFIED
        ops.Dialogs.Add(new ObservedErrorDialog(
            Hwnd: 0x3003, OwningPid: 7001, ClassName: "#32770", Title: "cmd.exe - Application Error",
            ChildTexts: ["The application was unable to start correctly (0xc0000142)."], CapturedAtUtc: now,
            OwnerCreationTimeUtcTicks: Ticks, OwnerProcessName: "cmd.exe"));

        var owned = new[] { new OwnedDialogIdentity(7001, Ticks, "fix-dlg") };
        var receipts = InspectAndDismissOwnedErrorDialogsStrict(owned, ops, verifyTimeoutMs: 100);
        Assert.Equal(3, receipts.Count);
        Assert.Equal("DO_NOT_CLOSE", receipts[0].Outcome);
        Assert.False(receipts[0].DismissalAttempted);
        Assert.Equal("DO_NOT_CLOSE", receipts[1].Outcome);
        Assert.False(receipts[1].DismissalAttempted);
        Assert.Equal("DISMISSED_VERIFIED", receipts[2].Outcome);
        Assert.True(receipts[2].PreDispatchRevalidated);
        Assert.Equal(1, ops.CloseCalls);

        // Pre-dispatch revalidation failure -> DO_NOT_CLOSE
        var ops2 = new MockDialogOps { VerifyIdentityHook = (_, _, _, _) => false };
        ops2.Dialogs.Add(ops.Dialogs[2]);
        var r2 = InspectAndDismissOwnedErrorDialogsStrict(owned, ops2, verifyTimeoutMs: 100);
        Assert.Single(r2);
        Assert.Equal("DO_NOT_CLOSE", r2[0].Outcome);
        Assert.Equal(0, ops2.CloseCalls);

        // Legacy PID-only API refuses to dismiss
        var legacy = InspectAndDismissOwnedErrorDialogs(new HashSet<int> { 7001 }, ops: ops2);
        Assert.All(legacy, x => Assert.False(x.DismissalAttempted));
    }

    [Fact]
    public void SC31_10_StructuredCommandContractClassification_And_CorrectionSafety()
    {
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.ReadOnlyPriorityInspect, CommandCorrectionEngine.ClassifyWorkCtlCommandContract("workctl-next proc priority 1234"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.PriorityMutation, CommandCorrectionEngine.ClassifyWorkCtlCommandContract("workctl-next proc priority 1234 BelowNormal"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.PortInspect, CommandCorrectionEngine.ClassifyWorkCtlCommandContract("workctl-next port who 8080"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.PortRelease, CommandCorrectionEngine.ClassifyWorkCtlCommandContract("workctl-next port free 8080"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.ProcessStop, CommandCorrectionEngine.ClassifyWorkCtlCommandContract("workctl-next proc stop 1234"));
        Assert.Equal(CommandCorrectionEngine.WorkCtlCommandIntent.ProcessKill, CommandCorrectionEngine.ClassifyWorkCtlCommandContract("workctl-next proc kill 1234"));

        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl-next proc kill 1234", "workctl-next proc kill 1234 --confirm", CommandRiskLevel.Destructive));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl-next proc stop 1234", "workctl-next proc kill 1234", CommandRiskLevel.Destructive));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl-next proc priority 1234", "workctl-next proc priority 1234 BelowNormal", CommandRiskLevel.Mutating));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl-next port who 8080", "workctl-next port free 8080", CommandRiskLevel.Destructive));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl-next port free 8080", "workctl-next port free 8080 --force", CommandRiskLevel.Destructive));
        Assert.True(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl-next proc kill 1234", "workctl-next proc kill 1234 --approval-id abc --approval-token xyz", CommandRiskLevel.Destructive));
        Assert.False(CommandCorrectionEngine.ViolatesSc3CorrectionSafety("workctl-next port wh 8080", "workctl-next port who 8080", CommandRiskLevel.ReadOnly));
    }

    [Fact]
    public async Task SC31_02_M04_UnknownProtectionAttributes_ProduceStructuredDenial_NoUnhandledException_NoMutation_NoApprovalBypass()
    {
        var backend = new MockBackend();
        backend.Procs[5111] = new MockBackend.MockProc { Pid = 5111, IsCritical = null, ProtectionLevel = 0, IsElevated = false };
        backend.Procs[5112] = new MockBackend.MockProc { Pid = 5112, IsCritical = false, ProtectionLevel = null, IsElevated = false };
        backend.Procs[5113] = new MockBackend.MockProc { Pid = 5113, IsCritical = false, ProtectionLevel = 0, IsElevated = null };
        var svc = new SystemMutationService(backend, approvalStore: new MutationApprovalStore(NewStorePath("m04_prot")));

        var cases = new (int Pid, string ExpectedCode, string ExpectedCategory)[]
        {
            (5111, "TARGET_CRITICAL_STATUS_UNKNOWN", "critical"),
            (5112, "TARGET_PROTECTION_LEVEL_UNKNOWN", "ppl"),
            (5113, "TARGET_ELEVATION_STATUS_UNKNOWN", "elevation"),
        };

        foreach (var (pid, expectedCode, expectedCategory) in cases)
        {
            // Preview path: structured denial, no unhandled exception, no approval token issued, no mutation
            var prev = await svc.ExecuteProcKillAsync(pid, confirmed: false, dryRun: false, expectedCreationTicks: null, TestContext.Current.CancellationToken);
            Assert.Equal(NativeMutationStatus.Blocked, prev.Status);
            Assert.Equal(expectedCode, prev.ErrorCode);
            Assert.False(prev.Mutated);
            Assert.False(prev.PolicyDecision!.Allowed);
            Assert.True(prev.PolicyDecision!.FailClosed);
            Assert.Equal(expectedCategory, prev.PolicyDecision!.PolicyCategory);
            Assert.Null(prev.Authorization.ApprovalToken);

            // Confirmed-attempt path with fabricated approval: still structured denial, no bypass, no mutation
            var conf = await svc.ExecuteProcKillAsync(pid, confirmed: true, dryRun: false, expectedCreationTicks: Ticks, TestContext.Current.CancellationToken, "fake-id", "fake-token");
            Assert.Equal(NativeMutationStatus.Blocked, conf.Status);
            Assert.Equal(expectedCode, conf.ErrorCode);
            Assert.False(conf.Mutated);
            Assert.False(conf.PolicyDecision!.Allowed);
            Assert.True(conf.PolicyDecision!.FailClosed);
        }

        Assert.Equal(0, backend.TerminateCalls);
        Assert.Equal(0, backend.SetPriorityCalls);
        Assert.Equal(0, backend.VerifiedWmCloseCalls);
    }
}
