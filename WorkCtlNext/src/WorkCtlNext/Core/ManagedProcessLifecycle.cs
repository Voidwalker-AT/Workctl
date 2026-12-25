using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

/// <summary>
/// Narrowly scoped Windows process, Job Object, child error-mode, ownership ledger,
/// and target-specific error-dialog lifecycle utilities reused by ProcessRunner,
/// ConPtyTerminalSession, and test qualification harnesses.
/// Never modifies global registry, WER settings, or unrelated operator applications.
/// </summary>
public static class ManagedProcessLifecycle
{
    private const uint SEM_FAILCRITICALERRORS = 0x0001;
    private const uint SEM_NOGPFAULTERRORBOX = 0x0002;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_COMMAND = 0x0111;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int IDOK = 1;
    private const int IDCANCEL = 2;

    private static readonly JsonSerializerOptions LedgerJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly HashSet<string> SharedHostNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowsterminal", "windowsterminal.exe",
        "explorer", "explorer.exe",
        "code", "code.exe",
        "antigravity", "antigravity.exe"
    };

    /// <summary>
    /// Temporarily sets thread-scoped SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX so newly
    /// spawned child processes inherit suppression of modal initialization-error dialogs (e.g., 0xc0000142)
    /// while still exiting with their real NTSTATUS failure code. Restores previous thread error mode on Dispose.
    /// </summary>
    public static IDisposable EnterChildErrorModeScope()
    {
        if (!OperatingSystem.IsWindows())
            return NoOpDisposable.Instance;
        if (SetThreadErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX, out uint prev))
            return new ThreadErrorModeRestorer(prev);
        return NoOpDisposable.Instance;
    }

    public static bool HasConsoleWindow()
    {
        if (!OperatingSystem.IsWindows())
            return true;
        return GetConsoleWindow() != nint.Zero;
    }

    public static bool IsSharedTerminalOrOperatorHost(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;
        string trimmed = Path.GetFileName(processName.Trim());
        return SharedHostNames.Contains(trimmed);
    }

    /// <summary>
    /// Creates an anonymous Windows Job Object configured with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    /// for disposable child process trees. Never assigns existing operator applications.
    /// </summary>
    public sealed class DisposableProcessJob : IDisposable
    {
        private nint _hJob;
        private bool _disposed;

        private DisposableProcessJob(nint hJob) => _hJob = hJob;

        public bool IsValid => !_disposed && _hJob != nint.Zero;

        public static DisposableProcessJob? TryCreate()
        {
            if (!OperatingSystem.IsWindows())
                return null;
            nint hJob = CreateJobObjectW(nint.Zero, null);
            if (hJob == nint.Zero)
                return null;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            if (!SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                CloseHandle(hJob);
                return null;
            }
            return new DisposableProcessJob(hJob);
        }

        public bool TryAssignProcess(nint hProcess)
        {
            if (!IsValid || hProcess == nint.Zero)
                return false;
            return AssignProcessToJobObject(_hJob, hProcess);
        }

        public bool TerminateAndClose(uint exitCode = 1)
        {
            nint h = Interlocked.Exchange(ref _hJob, nint.Zero);
            _disposed = true;
            if (h == nint.Zero)
                return false;
            try
            {
                return TerminateJobObject(h, exitCode);
            }
            finally
            {
                CloseHandle(h);
            }
        }

        public void Dispose()
        {
            nint h = Interlocked.Exchange(ref _hJob, nint.Zero);
            _disposed = true;
            if (h != nint.Zero)
            {
                CloseHandle(h);
            }
        }
    }

    public sealed record OwnedResourceEntry(
        string RunId,
        string FixtureId,
        int Pid,
        long CreationTimeUtcTicks,
        string ExecutablePath,
        string ProcessName,
        string ExpectedCleanupAction,
        DateTimeOffset RegisteredAtUtc,
        long? WindowHandle = null,
        string? SocketEndpoint = null,
        string State = "ACTIVE");

    public sealed record LedgerCleanupItemResult(
        string FixtureId,
        int Pid,
        long ExpectedCreationTimeUtcTicks,
        string Outcome,
        bool Mutated,
        string Message);

    /// <summary>
    /// Durable JSON-persisted resource ownership ledger supporting idempotent, identity-verified
    /// (PID + CreationTimeUtcTicks) teardown and connector-disconnect recovery.
    /// </summary>
    public sealed class ProcessOwnershipLedger
    {
        private readonly string _ledgerPath;
        private readonly object _sync = new();
        private readonly List<OwnedResourceEntry> _entries = [];

        public ProcessOwnershipLedger(string ledgerPath)
        {
            _ledgerPath = ledgerPath;
            LoadIfExists();
        }

        public string LedgerPath => _ledgerPath;

        public IReadOnlyList<OwnedResourceEntry> Snapshot()
        {
            lock (_sync) { return _entries.ToList(); }
        }

        public void Register(OwnedResourceEntry entry)
        {
            lock (_sync)
            {
                _entries.RemoveAll(e => e.Pid == entry.Pid && e.CreationTimeUtcTicks == entry.CreationTimeUtcTicks && e.FixtureId == entry.FixtureId);
                _entries.Add(entry);
                PersistLocked();
            }
        }

        public void MarkCleaned(string fixtureId, int pid, long creationTicks, string finalState = "CLEANED")
        {
            lock (_sync)
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].FixtureId == fixtureId && _entries[i].Pid == pid && _entries[i].CreationTimeUtcTicks == creationTicks)
                    {
                        _entries[i] = _entries[i] with { State = finalState };
                    }
                }
                PersistLocked();
            }
        }

        public IReadOnlyList<LedgerCleanupItemResult> CleanupAllActive(
            INativeProcessControlBackend? backend = null,
            int waitTimeoutMs = 1500)
        {
            backend ??= new Win32NativeProcessControlBackend();
            var results = new List<LedgerCleanupItemResult>();
            List<OwnedResourceEntry> toClean;
            lock (_sync)
            {
                toClean = _entries.Where(e => string.Equals(e.State, "ACTIVE", StringComparison.OrdinalIgnoreCase)).ToList();
            }

            foreach (OwnedResourceEntry entry in toClean)
            {
                if (IsSharedTerminalOrOperatorHost(entry.ProcessName) || entry.Pid <= 4)
                {
                    MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, "SKIPPED_PROTECTED_HOST");
                    results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                        "SKIPPED_PROTECTED_HOST", false, $"Refused to terminate shared/protected host '{entry.ProcessName}' (PID {entry.Pid})."));
                    continue;
                }

                using NativeProcessHandleInspection insp = backend.OpenAndInspectProcess(entry.Pid, ProcessControlAccess.Terminate);
                if (insp.NotFound || insp.Handle is null || !insp.Handle.IsValid)
                {
                    MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, "ALREADY_EXITED");
                    results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                        "ALREADY_EXITED", false, $"PID {entry.Pid} already exited or stale."));
                    continue;
                }

                if (!insp.CreationTimeUtcTicks.HasValue || insp.CreationTimeUtcTicks.Value != entry.CreationTimeUtcTicks)
                {
                    MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, "SKIPPED_PID_REUSED");
                    results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                        "SKIPPED_PID_REUSED", false, $"PID {entry.Pid} creation ticks mismatch (expected {entry.CreationTimeUtcTicks}, actual {insp.CreationTimeUtcTicks}); refused termination."));
                    continue;
                }

                var term = backend.TerminateProcessOnHandle(insp.Handle, 1);
                var wait = term.Success
                    ? backend.WaitForExitOnHandle(insp.Handle, TimeSpan.FromMilliseconds(waitTimeoutMs), CancellationToken.None)
                    : (Exited: false, ExitCode: (int?)null, Cancelled: false);
                string outcome = wait.Exited ? "TERMINATED_CONFIRMED" : "TERMINATION_UNCONFIRMED";
                MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, outcome);
                results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                    outcome, term.Success, wait.Exited ? $"PID {entry.Pid} terminated and exit confirmed." : $"PID {entry.Pid} exit unconfirmed (win32Err={term.Win32Error})."));
            }

            return results;
        }

        private void LoadIfExists()
        {
            if (!File.Exists(_ledgerPath))
                return;
            try
            {
                string raw = File.ReadAllText(_ledgerPath, Encoding.UTF8);
                List<OwnedResourceEntry>? loaded = JsonSerializer.Deserialize<List<OwnedResourceEntry>>(raw, LedgerJsonOptions);
                if (loaded is not null)
                    _entries.AddRange(loaded);
            }
            catch
            {
                // Keep empty if corrupt; caller can re-register.
            }
        }

        private void PersistLocked()
        {
            string? dir = Path.GetDirectoryName(_ledgerPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(_ledgerPath, JsonSerializer.Serialize(_entries, LedgerJsonOptions), Encoding.UTF8);
        }
    }

    public sealed record ObservedErrorDialog(
        long Hwnd,
        int OwningPid,
        string ClassName,
        string Title,
        IReadOnlyList<string> ChildTexts,
        DateTimeOffset CapturedAtUtc);

    public sealed record ErrorDialogDismissalReceipt(
        ObservedErrorDialog Dialog,
        bool OwnershipVerified,
        bool DismissalAttempted,
        bool ClosedVerified,
        string Outcome,
        string Message);

    public interface IDialogWindowOperations
    {
        IReadOnlyList<ObservedErrorDialog> EnumerateVisibleErrorDialogs();
        bool PostCloseToDialog(long hwnd);
        bool IsWindowAlive(long hwnd);
    }

    public sealed class Win32DialogWindowOperations : IDialogWindowOperations
    {
        public IReadOnlyList<ObservedErrorDialog> EnumerateVisibleErrorDialogs()
        {
            var found = new List<ObservedErrorDialog>();
            if (!OperatingSystem.IsWindows())
                return found;

            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd))
                    return true;
                string cls = ReadClassName(hwnd);
                string title = ReadWindowText(hwnd);
                if (string.Equals(cls, "#32770", StringComparison.OrdinalIgnoreCase)
                    || title.Contains("Application Error", StringComparison.OrdinalIgnoreCase))
                {
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    var texts = new List<string>();
                    EnumChildWindows(hwnd, (ch, _) =>
                    {
                        string t = ReadWindowText(ch).Trim();
                        if (!string.IsNullOrEmpty(t))
                            texts.Add(t);
                        return true;
                    }, nint.Zero);
                    found.Add(new ObservedErrorDialog(hwnd.ToInt64(), (int)pid, cls, title, texts, DateTimeOffset.UtcNow));
                }
                return true;
            }, nint.Zero);
            return found;
        }

        public bool PostCloseToDialog(long hwnd)
        {
            if (!OperatingSystem.IsWindows() || hwnd == 0)
                return false;
            nint h = new(hwnd);
            // Target-specific WM_COMMAND(IDCANCEL/IDOK) and WM_CLOSE directly to the verified dialog HWND.
            // Never sends global Enter or Alt+F4.
            bool sent = SendMessageTimeoutW(h, WM_COMMAND, new nint(IDCANCEL), nint.Zero, SMTO_ABORTIFHUNG, 500, out _) != nint.Zero;
            if (IsWindow(h))
                sent |= SendMessageTimeoutW(h, WM_COMMAND, new nint(IDOK), nint.Zero, SMTO_ABORTIFHUNG, 500, out _) != nint.Zero;
            if (IsWindow(h))
                sent |= PostMessageW(h, WM_CLOSE, nint.Zero, nint.Zero);
            return sent;
        }

        public bool IsWindowAlive(long hwnd)
            => OperatingSystem.IsWindows() && hwnd != 0 && IsWindow(new nint(hwnd));

        private static string ReadWindowText(nint hwnd)
        {
            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(len + 1);
            _ = GetWindowTextW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string ReadClassName(nint hwnd)
        {
            var sb = new StringBuilder(256);
            int n = GetClassNameW(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString(0, n) : string.Empty;
        }
    }

    /// <summary>
    /// Inspects visible #32770 error dialogs and dismisses ONLY dialogs whose ownership is
    /// positively verified against the registered mission-owned PID set or explicit owned HWND set.
    /// Ambiguous or unrelated dialogs are left untouched and reported explicitly.
    /// </summary>
    public static IReadOnlyList<ErrorDialogDismissalReceipt> InspectAndDismissOwnedErrorDialogs(
        IReadOnlySet<int> ownedPids,
        IReadOnlySet<long>? ownedHwnds = null,
        IDialogWindowOperations? ops = null,
        int verifyTimeoutMs = 1000)
    {
        ops ??= new Win32DialogWindowOperations();
        var receipts = new List<ErrorDialogDismissalReceipt>();
        IReadOnlyList<ObservedErrorDialog> dialogs = ops.EnumerateVisibleErrorDialogs();

        foreach (ObservedErrorDialog dlg in dialogs)
        {
            // Never dismiss UAC, security, or unrelated operator prompts.
            bool isSecurityPrompt = dlg.Title.Contains("User Account Control", StringComparison.OrdinalIgnoreCase)
                || dlg.Title.Contains("Windows Security", StringComparison.OrdinalIgnoreCase);
            bool verifiedOwned = !isSecurityPrompt && (ownedPids.Contains(dlg.OwningPid)
                || (ownedHwnds is not null && ownedHwnds.Contains(dlg.Hwnd)));

            if (!verifiedOwned)
            {
                receipts.Add(new ErrorDialogDismissalReceipt(
                    dlg, OwnershipVerified: false, DismissalAttempted: false, ClosedVerified: false,
                    Outcome: "UNOWNED_LEFT_UNTOUCHED",
                    Message: $"Dialog HWND 0x{dlg.Hwnd:X} ('{dlg.Title}', PID {dlg.OwningPid}) is not positively mission-owned; left untouched."));
                continue;
            }

            bool posted = ops.PostCloseToDialog(dlg.Hwnd);
            var sw = Stopwatch.StartNew();
            bool closed = !ops.IsWindowAlive(dlg.Hwnd);
            while (!closed && sw.ElapsedMilliseconds < verifyTimeoutMs)
            {
                Thread.Sleep(25);
                closed = !ops.IsWindowAlive(dlg.Hwnd);
            }

            receipts.Add(new ErrorDialogDismissalReceipt(
                dlg,
                OwnershipVerified: true,
                DismissalAttempted: posted,
                ClosedVerified: closed,
                Outcome: closed ? "DISMISSED_VERIFIED" : "DISMISSAL_FAILED",
                Message: closed
                    ? $"Owned dialog HWND 0x{dlg.Hwnd:X} ('{dlg.Title}') dismissed and closure verified."
                    : $"Owned dialog HWND 0x{dlg.Hwnd:X} ('{dlg.Title}') remained alive after targeted close attempt."));
        }

        return receipts;
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class ThreadErrorModeRestorer(uint previousMode) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _ = SetThreadErrorMode(previousMode, out _);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint dwNewMode, out uint lpOldMode);

    [DllImport("kernel32.dll")]
    private static extern nint GetConsoleWindow();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint hJob, int jobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, int cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(nint hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint hwndParent, EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint hWnd, uint msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);
}
