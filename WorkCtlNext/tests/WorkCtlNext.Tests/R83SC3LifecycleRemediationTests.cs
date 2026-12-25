using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class R83SC3LifecycleRemediationTests
{
    private sealed class FakeDialogOps(List<ManagedProcessLifecycle.ObservedErrorDialog> dialogs, HashSet<long>? failToCloseHwnds = null)
        : ManagedProcessLifecycle.IDialogWindowOperations
    {
        private readonly HashSet<long> _alive = dialogs.Select(d => d.Hwnd).ToHashSet();
        public List<long> ClosedCalls { get; } = [];

        public IReadOnlyList<ManagedProcessLifecycle.ObservedErrorDialog> EnumerateVisibleErrorDialogs()
            => dialogs.Where(d => _alive.Contains(d.Hwnd)).ToList();

        public bool PostCloseToDialog(long hwnd)
        {
            ClosedCalls.Add(hwnd);
            if (failToCloseHwnds is null || !failToCloseHwnds.Contains(hwnd))
                _alive.Remove(hwnd);
            return true;
        }

        public bool IsWindowAlive(long hwnd) => _alive.Contains(hwnd);
    }

    private sealed class FakeCleanupBackend : INativeProcessControlBackend
    {
        public Dictionary<int, (long Ticks, bool Alive, bool TerminateSucceeds, bool ExitConfirmed)> Procs { get; } = new();
        public List<int> TerminatedPids { get; } = [];

        public CallerIdentitySnapshot GetCallerIdentity() =>
            new(Environment.ProcessId, new HashSet<int> { Environment.ProcessId }, 1, "S-1-5-21-TEST-1001", false);

        public NativeProcessHandleInspection OpenAndInspectProcess(int pid, ProcessControlAccess access)
        {
            if (!Procs.TryGetValue(pid, out var p) || !p.Alive)
                return new NativeProcessHandleInspection(null, pid, null, null, null, null, null, null, null, null, null, true, false, 87, "Not found");
            var h = new SafeProcessControlHandle(new IntPtr(pid), () => { });
            return new NativeProcessHandleInspection(h, pid, p.Ticks, "disposable", @"C:\Temp\disposable.exe", 1, "S-1-5-21-TEST-1001", false, false, 0, "Normal", false, false, 0, null);
        }

        public long? ReadCreationTimeTicksOnHandle(SafeProcessControlHandle handle)
        {
            int pid = handle.DangerousGetHandle().ToInt32();
            return Procs.TryGetValue(pid, out var p) ? p.Ticks : null;
        }

        public string? ReadPriorityClassOnHandle(SafeProcessControlHandle handle) => "Normal";

        public (bool Success, int Win32Error, string? Error) SetPriorityClassOnHandle(SafeProcessControlHandle handle, string priorityLevel) => (true, 0, null);

        public IReadOnlyList<IntPtr> FindClosableTopLevelWindows(int pid) => [];

        public (int PostedCount, string? Error) PostWmCloseToWindows(IReadOnlyList<IntPtr> windows) => (0, null);

        public (bool Success, int Win32Error, string? Error) TerminateProcessOnHandle(SafeProcessControlHandle handle, uint exitCode = 1)
        {
            int pid = handle.DangerousGetHandle().ToInt32();
            TerminatedPids.Add(pid);
            var p = Procs[pid];
            int err = p.TerminateSucceeds ? 0 : 5;
            if (p.TerminateSucceeds && p.ExitConfirmed)
                Procs[pid] = p with { Alive = false };
            return (p.TerminateSucceeds, err, p.TerminateSucceeds ? null : "Access denied");
        }

        public (bool Exited, int? ExitCode, bool Cancelled) WaitForExitOnHandle(SafeProcessControlHandle handle, TimeSpan timeout, CancellationToken cancellationToken)
        {
            int pid = handle.DangerousGetHandle().ToInt32();
            bool exited = Procs.TryGetValue(pid, out var p) && p.ExitConfirmed;
            return (exited, exited ? 1 : null, false);
        }

        public NativeServiceInventorySnapshot EnumerateServiceInventory() => new([], true, null);

        public (IReadOnlyList<Win32SystemObservabilityInterop.RawPortEndpoint> Endpoints, string? Error) EnumeratePortEndpoints() => ([], null);
    }

    [Fact]
    public async Task ProcessRunner_Success_StartFailure_NonZero_Timeout_And_Cancellation_AllConfirmCleanLifecycle()
    {
        if (!OperatingSystem.IsWindows()) return;
        var runner = new ProcessRunner();
        string cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";

        // 1. Successful headless child execution
        SubprocessResult ok = await runner.RunBoundedAsync(cmdExe, ["/c", "echo LIFECYCLE_OK"], Path.GetTempPath(), TimeSpan.FromSeconds(10), null, 4096, TestContext.Current.CancellationToken);
        Assert.False(ok.StartFailed);
        Assert.Equal(0, ok.ExitCode);
        Assert.Contains("LIFECYCLE_OK", ok.Stdout);

        // 2. Failed child initialization produces explicit receipt without hanging
        SubprocessResult bad = await runner.RunBoundedAsync(@"C:\NonExistent_WorkCtl_Dir_999\missing_tool_xyz.exe", [], Path.GetTempPath(), TimeSpan.FromSeconds(5), null, 4096, TestContext.Current.CancellationToken);
        Assert.True(bad.StartFailed);
        Assert.NotEqual(0, bad.ExitCode);

        // 3. Nonzero child exit preserved
        SubprocessResult nz = await runner.RunBoundedAsync(cmdExe, ["/c", "exit /b 42"], Path.GetTempPath(), TimeSpan.FromSeconds(10), null, 4096, TestContext.Current.CancellationToken);
        Assert.False(nz.StartFailed);
        Assert.Equal(42, nz.ExitCode);

        // 4. Child timeout terminates child and confirms exit
        SubprocessResult to = await runner.RunBoundedAsync(cmdExe, ["/c", "ping -n 30 127.0.0.1 >nul"], Path.GetTempPath(), TimeSpan.FromMilliseconds(350), null, 4096, TestContext.Current.CancellationToken);
        Assert.True(to.TimedOut);
        Assert.True(to.TerminationAttempted);
        Assert.True(to.TerminationConfirmed);

        // 5. Child cancellation terminates child and confirms exit
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        SubprocessResult ca = await runner.RunBoundedAsync(cmdExe, ["/c", "ping -n 30 127.0.0.1 >nul"], Path.GetTempPath(), TimeSpan.FromSeconds(10), null, 4096, cts.Token);
        Assert.True(ca.Cancelled);
        Assert.True(ca.TerminationAttempted);
        Assert.True(ca.TerminationConfirmed);
    }

    [Fact]
    public void DisposableProcessJob_CleansUpChildProcessTree_OnTerminateAndClose()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var job = ManagedProcessLifecycle.DisposableProcessJob.TryCreate();
        Assert.NotNull(job);
        Assert.True(job!.IsValid);

        string cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo(cmdExe, "/c ping -n 30 127.0.0.1 >nul")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        using (ManagedProcessLifecycle.EnterChildErrorModeScope())
        {
            Assert.True(proc.Start());
        }
        try
        {
            Assert.True(job.TryAssignProcess(proc.Handle));
            Assert.True(job.TerminateAndClose(1));
            Assert.True(proc.WaitForExit(3000));
        }
        finally
        {
            if (!proc.HasExited)
                try { proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    [Fact]
    public void OwnedErrorDialogGuard_CapturesAndDismissesOwned_HandlesFailure_AndPreservesUnrelatedAndUac()
    {
        var ownedOk = new ManagedProcessLifecycle.ObservedErrorDialog(0x1001, 5001, "#32770", "cmd.exe - Application Error", ["0xc0000142"], DateTimeOffset.UtcNow, OwnerCreationTimeUtcTicks: 1005001);
        var ownedStuck = new ManagedProcessLifecycle.ObservedErrorDialog(0x1002, 5002, "#32770", "powershell.exe - Application Error", ["0xc0000142"], DateTimeOffset.UtcNow, OwnerCreationTimeUtcTicks: 1005002);
        var unrelated = new ManagedProcessLifecycle.ObservedErrorDialog(0x2001, 9001, "#32770", "Unrelated App Dialog", ["Save changes?"], DateTimeOffset.UtcNow, OwnerCreationTimeUtcTicks: 1009001);
        var uacPrompt = new ManagedProcessLifecycle.ObservedErrorDialog(0x2002, 5001, "#32770", "User Account Control", ["Allow app?"], DateTimeOffset.UtcNow, OwnerCreationTimeUtcTicks: 1005001);

        var ops = new FakeDialogOps([ownedOk, ownedStuck, unrelated, uacPrompt], failToCloseHwnds: [0x1002]);
        List<ManagedProcessLifecycle.OwnedDialogIdentity> ownedIdentities =
        [
            new(5001, 1005001, "fix-5001", 0x1001),
            new(5002, 1005002, "fix-5002", 0x1002)
        ];

        var receipts = ManagedProcessLifecycle.InspectAndDismissOwnedErrorDialogsStrict(ownedIdentities, ops: ops, verifyTimeoutMs: 50);

        Assert.Equal(4, receipts.Count);
        var rOk = receipts.Single(r => r.Dialog.Hwnd == 0x1001);
        Assert.True(rOk.OwnershipVerified);
        Assert.True(rOk.ClosedVerified);
        Assert.True(rOk.PreDispatchRevalidated);
        Assert.Equal("DISMISSED_VERIFIED", rOk.Outcome);

        var rStuck = receipts.Single(r => r.Dialog.Hwnd == 0x1002);
        Assert.True(rStuck.OwnershipVerified);
        Assert.False(rStuck.ClosedVerified);
        Assert.Equal("DISMISSAL_FAILED", rStuck.Outcome);

        var rUnrel = receipts.Single(r => r.Dialog.Hwnd == 0x2001);
        Assert.False(rUnrel.OwnershipVerified);
        Assert.False(rUnrel.DismissalAttempted);
        Assert.Equal("DO_NOT_CLOSE", rUnrel.Outcome);

        var rUac = receipts.Single(r => r.Dialog.Hwnd == 0x2002);
        Assert.False(rUac.OwnershipVerified);
        Assert.False(rUac.DismissalAttempted);
        Assert.Equal("DO_NOT_CLOSE", rUac.Outcome);

        Assert.DoesNotContain(0x2001, ops.ClosedCalls);
        Assert.DoesNotContain(0x2002, ops.ClosedCalls);
    }

    [Fact]
    public void ProcessOwnershipLedger_PersistsRecovers_HandlesDuplicateStaleReusedSharedHostAndUnconfirmed()
    {
        string ledgerFile = Path.Combine(Path.GetTempPath(), $"workctl_ledger_test_{Guid.NewGuid():N}.json");
        try
        {
            var ledger1 = new ManagedProcessLifecycle.ProcessOwnershipLedger(ledgerFile);
            ledger1.Register(new("run-1", "fix-active", 6001, 10001, @"C:\Temp\a.exe", "a.exe", "TERMINATE", DateTimeOffset.UtcNow));
            ledger1.Register(new("run-1", "fix-stale", 6002, 10002, @"C:\Temp\b.exe", "b.exe", "TERMINATE", DateTimeOffset.UtcNow));
            ledger1.Register(new("run-1", "fix-reused", 6003, 10003, @"C:\Temp\c.exe", "c.exe", "TERMINATE", DateTimeOffset.UtcNow));
            ledger1.Register(new("run-1", "fix-wt", 6004, 10004, @"C:\Windows\WindowsTerminal.exe", "WindowsTerminal.exe", "NONE", DateTimeOffset.UtcNow));
            ledger1.Register(new("run-1", "fix-unconf", 6005, 10005, @"C:\Temp\d.exe", "d.exe", "TERMINATE", DateTimeOffset.UtcNow));

            // Simulate parent runner interruption & fresh recovery from persisted disk ledger
            var ledgerRecovered = new ManagedProcessLifecycle.ProcessOwnershipLedger(ledgerFile);
            var backend = new FakeCleanupBackend();
            backend.Procs[6001] = (10001, true, true, true);
            backend.Procs[6003] = (99999, true, true, true); // PID reused!
            backend.Procs[6004] = (10004, true, true, true); // Shared WindowsTerminal host!
            backend.Procs[6005] = (10005, true, true, false); // Exit unconfirmed!

            var res1 = ledgerRecovered.CleanupAllActive(backend, waitTimeoutMs: 50);
            Assert.Equal("EXIT_CONFIRMED", res1.Single(r => r.FixtureId == "fix-active").Outcome);
            Assert.Equal("EXIT_CONFIRMED", res1.Single(r => r.FixtureId == "fix-stale").Outcome);
            Assert.Equal("PID_REUSED", res1.Single(r => r.FixtureId == "fix-reused").Outcome);
            Assert.Equal("PROTECTED_RESOURCE", res1.Single(r => r.FixtureId == "fix-wt").Outcome);
            Assert.Equal("TERMINATION_UNCONFIRMED", res1.Single(r => r.FixtureId == "fix-unconf").Outcome);

            // Reused PID and shared WindowsTerminal host were NEVER terminated
            Assert.DoesNotContain(6003, backend.TerminatedPids);
            Assert.DoesNotContain(6004, backend.TerminatedPids);

            // SC31-07: TERMINATION_UNCONFIRMED remains recoverable on retry while confirmed/protected entries do not re-run
            var res2 = ledgerRecovered.CleanupAllActive(backend, waitTimeoutMs: 50);
            Assert.Single(res2);
            Assert.Equal("fix-unconf", res2[0].FixtureId);
        }
        finally
        {
            try { if (File.Exists(ledgerFile)) File.Delete(ledgerFile); } catch { }
        }
    }

    [Fact]
    public void ConPtyImmediateDisposeStress_TerminatesChildBeforeClosingPty_LeavesZeroOrphans()
    {
        if (!OperatingSystem.IsWindows()) return;
        var config = WorkctlPathsConfig.FromEnvironment();
        var pids = new List<int>();

        for (int i = 0; i < 3; i++)
        {
            using ConPtyTerminalSession session = ConPtyTerminalSession.Start(
                TerminalShellProfile.Cmd,
                config,
                workingDirectory: Path.GetTempPath(),
                cols: 100,
                rows: 25,
                enableShellIntegration: false,
                allowSilentFallback: true);
            Assert.True(session.ProcessId > 0);
            pids.Add(session.ProcessId);
            // Immediate dispose right after Start() ? previously caused 0xc0000142 modal dialogs!
        }

        // Verify all 3 child PIDs are cleanly exited
        foreach (int pid in pids)
        {
            bool stillRunning = false;
            try
            {
                using Process p = Process.GetProcessById(pid);
                stillRunning = !p.HasExited;
            }
            catch (ArgumentException) { }
            Assert.False(stillRunning, $"ConPTY child PID {pid} remained alive after immediate Dispose()");
        }
    }
}
