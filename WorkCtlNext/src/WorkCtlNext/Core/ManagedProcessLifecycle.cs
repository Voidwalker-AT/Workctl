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
        private readonly string _mutexName;

        public ProcessOwnershipLedger(string ledgerPath)
        {
            _ledgerPath = ledgerPath;
            byte[] h = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(ledgerPath).ToLowerInvariant()));
            _mutexName = $"Local\\WorkCtlNext_ProcessLedger_{Convert.ToHexString(h)[..24]}";
            WithCrossProcessLock(LoadIfExistsLocked);
        }

        private void WithCrossProcessLock(Action action)
        {
            lock (_sync)
            {
                Mutex? mutex = null;
                bool acquired = false;
                try
                {
                    mutex = new Mutex(false, _mutexName);
                    try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
                    catch (AbandonedMutexException) { acquired = true; }
                    action();
                }
                finally
                {
                    if (acquired && mutex is not null) { try { mutex.ReleaseMutex(); } catch { } }
                    mutex?.Dispose();
                }
            }
        }

        public static bool IsUnresolvedState(string? state) =>
            string.Equals(state, LedgerStates.Active, StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, LedgerStates.CleanupPending, StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, LedgerStates.TerminationUnconfirmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, LedgerStates.AccessDenied, StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, LedgerStates.IdentityUnverified, StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, LedgerStates.LedgerCorrupt, StringComparison.OrdinalIgnoreCase);

        public IReadOnlyList<OwnedResourceEntry> GetUnresolvedResources()
        {
            List<OwnedResourceEntry> snapshot = [];
            WithCrossProcessLock(() => { ReloadMergedLocked(); snapshot = _entries.Where(e => IsUnresolvedState(e.State)).ToList(); });
            return snapshot;
        }

        public string LedgerPath => _ledgerPath;

        public bool IsCorrupt { get; private set; }
        public string? CorruptBackupPath { get; private set; }
        public string? LastLoadError { get; private set; }

        public IReadOnlyList<OwnedResourceEntry> Snapshot()
        {
            lock (_sync) { return _entries.ToList(); }
        }

        public void Register(OwnedResourceEntry entry)
        {
            WithCrossProcessLock(() =>
            {
                ReloadMergedLocked();
                _entries.RemoveAll(e => e.Pid == entry.Pid && e.CreationTimeUtcTicks == entry.CreationTimeUtcTicks && e.FixtureId == entry.FixtureId);
                _entries.Add(entry);
                PersistLocked();
            });
        }

        public void MarkState(string fixtureId, int pid, long creationTicks, string newState)
        {
            WithCrossProcessLock(() =>
            {
                ReloadMergedLocked();
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].FixtureId == fixtureId && _entries[i].Pid == pid && _entries[i].CreationTimeUtcTicks == creationTicks)
                        _entries[i] = _entries[i] with { State = newState };
                }
                PersistLocked();
            });
        }

        public void MarkCleaned(string fixtureId, int pid, long creationTicks, string finalState = "CLEANED")
            => MarkState(fixtureId, pid, creationTicks, finalState);

        public static class LedgerStates
        {
            public const string Active = "ACTIVE";
            public const string ExitConfirmed = "EXIT_CONFIRMED";
            public const string TerminationUnconfirmed = "TERMINATION_UNCONFIRMED";
            public const string AccessDenied = "ACCESS_DENIED";
            public const string IdentityUnverified = "IDENTITY_UNVERIFIED";
            public const string PidReused = "PID_REUSED";
            public const string ProtectedResource = "PROTECTED_RESOURCE";
            public const string CleanupPending = "CLEANUP_PENDING";
            public const string LedgerCorrupt = "LEDGER_CORRUPT";
        }

        public IReadOnlyList<LedgerCleanupItemResult> CleanupAllActive(
            INativeProcessControlBackend? backend = null,
            int waitTimeoutMs = 1500,
            bool retryUnresolved = true)
        {
            backend ??= new Win32NativeProcessControlBackend();
            var results = new List<LedgerCleanupItemResult>();
            List<OwnedResourceEntry> toClean = [];
            WithCrossProcessLock(() =>
            {
                ReloadMergedLocked();
                toClean = _entries.Where(e =>
                    string.Equals(e.State, LedgerStates.Active, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.State, LedgerStates.CleanupPending, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.State, LedgerStates.TerminationUnconfirmed, StringComparison.OrdinalIgnoreCase)
                    || (retryUnresolved && (
                        string.Equals(e.State, LedgerStates.AccessDenied, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(e.State, LedgerStates.IdentityUnverified, StringComparison.OrdinalIgnoreCase))))
                    .ToList();
            });

            foreach (OwnedResourceEntry entry in toClean)
            {
                if (IsSharedTerminalOrOperatorHost(entry.ProcessName) || entry.Pid <= 4)
                {
                    MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, LedgerStates.ProtectedResource);
                    results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                        LedgerStates.ProtectedResource, false, $"Refused to terminate shared/protected host '{entry.ProcessName}' (PID {entry.Pid})."));
                    continue;
                }

                if (entry.CreationTimeUtcTicks <= 0)
                {
                    MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, LedgerStates.IdentityUnverified);
                    results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                        LedgerStates.IdentityUnverified, false, $"PID {entry.Pid} ledger entry lacks valid creation ticks; refused termination."));
                    continue;
                }

                using NativeProcessHandleInspection insp = backend.OpenAndInspectProcess(entry.Pid, ProcessControlAccess.Terminate);
                if (insp.AccessDenied)
                {
                    MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, LedgerStates.AccessDenied);
                    results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                        LedgerStates.AccessDenied, false, $"Access denied opening PID {entry.Pid} ({insp.ErrorMessage}); NOT misclassified as exited."));
                    continue;
                }

                if (insp.NotFound)
                {
                    MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, LedgerStates.ExitConfirmed);
                    results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                        LedgerStates.ExitConfirmed, false, $"PID {entry.Pid} confirmed not found / already exited."));
                    continue;
                }

                if (insp.Handle is null || !insp.Handle.IsValid || !insp.CreationTimeUtcTicks.HasValue)
                {
                    MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, LedgerStates.IdentityUnverified);
                    results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                        LedgerStates.IdentityUnverified, false, $"PID {entry.Pid} handle or creation ticks could not be verified ({insp.ErrorMessage}); refused termination."));
                    continue;
                }

                if (insp.CreationTimeUtcTicks.Value != entry.CreationTimeUtcTicks)
                {
                    MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, LedgerStates.PidReused);
                    results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                        LedgerStates.PidReused, false, $"PID {entry.Pid} creation ticks mismatch (expected {entry.CreationTimeUtcTicks}, actual {insp.CreationTimeUtcTicks}); refused termination."));
                    continue;
                }

                var term = backend.TerminateProcessOnHandle(insp.Handle, 1);
                var wait = term.Success
                    ? backend.WaitForExitOnHandle(insp.Handle, TimeSpan.FromMilliseconds(waitTimeoutMs), CancellationToken.None)
                    : (Exited: false, ExitCode: (int?)null, Cancelled: false);
                string outcome = wait.Exited ? LedgerStates.ExitConfirmed : LedgerStates.TerminationUnconfirmed;
                MarkCleaned(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks, outcome);
                results.Add(new LedgerCleanupItemResult(entry.FixtureId, entry.Pid, entry.CreationTimeUtcTicks,
                    outcome, term.Success, wait.Exited
                        ? $"PID {entry.Pid} terminated and exit confirmed."
                        : $"PID {entry.Pid} exit unconfirmed (win32Err={term.Win32Error}); entry retained as recoverable TERMINATION_UNCONFIRMED."));
            }

            return results;
        }

        private void ReloadMergedLocked()
        {
            if (IsCorrupt || !File.Exists(_ledgerPath)) return;
            try
            {
                string raw = File.ReadAllText(_ledgerPath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw)) return;
                List<OwnedResourceEntry>? loaded = JsonSerializer.Deserialize<List<OwnedResourceEntry>>(raw, LedgerJsonOptions);
                if (loaded is null) return;
                _entries.Clear();
                _entries.AddRange(loaded);
            }
            catch { }
        }

        private void LoadIfExistsLocked()
        {
            if (!File.Exists(_ledgerPath))
                return;
            string raw = string.Empty;
            try
            {
                raw = File.ReadAllText(_ledgerPath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw))
                    return;
                List<OwnedResourceEntry>? loaded = JsonSerializer.Deserialize<List<OwnedResourceEntry>>(raw, LedgerJsonOptions);
                if (loaded is null)
                {
                    MarkCorruptLoad(raw, "deserialized_null");
                    return;
                }
                _entries.AddRange(loaded);
            }
            catch (Exception ex)
            {
                MarkCorruptLoad(raw, ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void MarkCorruptLoad(string rawContent, string errorDetail)
        {
            IsCorrupt = true;
            LastLoadError = errorDetail;
            try
            {
                string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
                string backup = $"{_ledgerPath}.corrupt.{stamp}.json";
                File.WriteAllText(backup, rawContent, Encoding.UTF8);
                CorruptBackupPath = backup;
            }
            catch
            {
                CorruptBackupPath = null;
            }

            _entries.Add(new OwnedResourceEntry(
                RunId: "ledger-corrupt",
                FixtureId: "ledger-corrupt-sentinel",
                Pid: 0,
                CreationTimeUtcTicks: 0,
                ExecutablePath: _ledgerPath,
                ProcessName: "ledger_corrupt",
                ExpectedCleanupAction: "MANUAL_INSPECTION_REQUIRED",
                RegisteredAtUtc: DateTimeOffset.UtcNow,
                WindowHandle: null,
                SocketEndpoint: null,
                State: LedgerStates.LedgerCorrupt));
        }

        private void PersistLocked()
        {
            string? dir = Path.GetDirectoryName(_ledgerPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string payload = JsonSerializer.Serialize(_entries, LedgerJsonOptions);
            string tempPath = $"{_ledgerPath}.{Guid.NewGuid():N}.tmp";
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(payload);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, _ledgerPath, overwrite: true);
        }
    }

    public sealed record ObservedErrorDialog(
        long Hwnd,
        int OwningPid,
        string ClassName,
        string Title,
        IReadOnlyList<string> ChildTexts,
        DateTimeOffset CapturedAtUtc,
        long? OwnerCreationTimeUtcTicks = null,
        string? OwnerProcessName = null,
        string? FixtureId = null);

    public sealed record OwnedDialogIdentity(
        int Pid,
        long CreationTimeUtcTicks,
        string FixtureId,
        long? ExpectedHwnd = null);

    public sealed record ErrorDialogDismissalReceipt(
        ObservedErrorDialog Dialog,
        bool OwnershipVerified,
        bool DismissalAttempted,
        bool ClosedVerified,
        string Outcome,
        string Message,
        string? SanitizedDiagnostics = null,
        bool PreDispatchRevalidated = false);

    public interface IDialogWindowOperations
    {
        IReadOnlyList<ObservedErrorDialog> EnumerateVisibleErrorDialogs();
        bool PostCloseToDialog(long hwnd);
        bool IsWindowAlive(long hwnd);
        bool VerifyDialogIdentity(long hwnd, int expectedPid, long expectedCreationTicks, string expectedClassName)
            => IsWindowAlive(hwnd);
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
                    long? ownerTicks = null;
                    string? ownerName = null;
                    if (pid > 4)
                    {
                        using var insp = Win32ProcessControlInterop.OpenAndInspect((int)pid, ProcessControlAccess.QueryLimitedAndSync);
                        ownerTicks = insp.CreationTimeUtcTicks;
                        ownerName = insp.Name;
                    }
                    var texts = new List<string>();
                    EnumChildWindows(hwnd, (ch, _) =>
                    {
                        string t = ReadWindowText(ch).Trim();
                        if (!string.IsNullOrEmpty(t))
                            texts.Add(t);
                        return true;
                    }, nint.Zero);
                    found.Add(new ObservedErrorDialog(hwnd.ToInt64(), (int)pid, cls, title, texts, DateTimeOffset.UtcNow, ownerTicks, ownerName));
                }
                return true;
            }, nint.Zero);
            return found;
        }

        public bool VerifyDialogIdentity(long hwnd, int expectedPid, long expectedCreationTicks, string expectedClassName)
        {
            if (!OperatingSystem.IsWindows() || hwnd == 0 || expectedPid <= 4 || expectedCreationTicks <= 0)
                return false;
            nint h = new(hwnd);
            if (!IsWindow(h) || !IsWindowVisible(h))
                return false;
            if (!string.Equals(ReadClassName(h), expectedClassName, StringComparison.OrdinalIgnoreCase))
                return false;
            _ = GetWindowThreadProcessId(h, out uint livePid);
            if ((int)livePid != expectedPid)
                return false;
            using var insp = Win32ProcessControlInterop.OpenAndInspect(expectedPid, ProcessControlAccess.QueryLimitedAndSync);
            return insp.CreationTimeUtcTicks.HasValue && insp.CreationTimeUtcTicks.Value == expectedCreationTicks;
        }

        public bool PostCloseToDialog(long hwnd)
        {
            if (!OperatingSystem.IsWindows() || hwnd == 0)
                return false;
            nint h = new(hwnd);
            bool sent = SendMessageTimeoutW(h, WM_COMMAND, new nint(IDCANCEL), nint.Zero, SMTO_ABORTIFHUNG, 500, out _) != nint.Zero;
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

    private static readonly string[] DisallowedDialogKeywords =
    [
        "User Account Control", "Windows Security", "Credential", "Sign in", "Password",
        "Installer", "Setup", "Uninstall", "Save", "Save As", "Overwrite", "Replace",
        "Delete", "Confirm", "Permission", "Certificate", "SmartScreen", "BitLocker", "Firewall"
    ];

    private static readonly string[] NarrowApplicationErrorKeywords =
    [
        "Application Error", "0xc0000142", "unable to start correctly",
        "stopped working", "Runtime Error", "STATUS_DLL_INIT_FAILED"
    ];

    public static bool IsNarrowApplicationErrorDialog(ObservedErrorDialog dlg, out string classificationReason)
    {
        if (!string.Equals(dlg.ClassName, "#32770", StringComparison.OrdinalIgnoreCase))
        {
            classificationReason = $"class_not_32770:{dlg.ClassName}";
            return false;
        }

        string combined = dlg.Title + " " + string.Join(" ", dlg.ChildTexts);
        foreach (string denied in DisallowedDialogKeywords)
        {
            if (combined.Contains(denied, StringComparison.OrdinalIgnoreCase))
            {
                classificationReason = $"disallowed_prompt_keyword:{denied}";
                return false;
            }
        }

        foreach (string errKw in NarrowApplicationErrorKeywords)
        {
            if (combined.Contains(errKw, StringComparison.OrdinalIgnoreCase))
            {
                classificationReason = $"matched_application_error:{errKw}";
                return true;
            }
        }

        classificationReason = "not_classified_as_application_error";
        return false;
    }

    public static IReadOnlyList<ErrorDialogDismissalReceipt> InspectAndDismissOwnedErrorDialogsStrict(
        IReadOnlyList<OwnedDialogIdentity> ownedIdentities,
        IDialogWindowOperations? ops = null,
        int verifyTimeoutMs = 1000)
    {
        ops ??= new Win32DialogWindowOperations();
        var receipts = new List<ErrorDialogDismissalReceipt>();
        IReadOnlyList<ObservedErrorDialog> dialogs = ops.EnumerateVisibleErrorDialogs();

        foreach (ObservedErrorDialog dlg in dialogs)
        {
            string diag = $"hwnd=0x{dlg.Hwnd:X};pid={dlg.OwningPid};ticks={dlg.OwnerCreationTimeUtcTicks?.ToString() ?? "null"};cls={dlg.ClassName};title={dlg.Title};texts={string.Join(" | ", dlg.ChildTexts.Take(4))}";

            if (!IsNarrowApplicationErrorDialog(dlg, out string classReason))
            {
                receipts.Add(new ErrorDialogDismissalReceipt(
                    dlg, OwnershipVerified: false, DismissalAttempted: false, ClosedVerified: false,
                    Outcome: "DO_NOT_CLOSE",
                    Message: $"Dialog HWND 0x{dlg.Hwnd:X} ('{dlg.Title}', PID {dlg.OwningPid}) rejected by narrow error classifier ({classReason}); left untouched.",
                    SanitizedDiagnostics: diag, PreDispatchRevalidated: false));
                continue;
            }

            if (!dlg.OwnerCreationTimeUtcTicks.HasValue || dlg.OwnerCreationTimeUtcTicks.Value <= 0)
            {
                receipts.Add(new ErrorDialogDismissalReceipt(
                    dlg, OwnershipVerified: false, DismissalAttempted: false, ClosedVerified: false,
                    Outcome: "DO_NOT_CLOSE",
                    Message: $"Dialog HWND 0x{dlg.Hwnd:X} (PID {dlg.OwningPid}) lacks verified owner creation ticks; refusing to dismiss.",
                    SanitizedDiagnostics: diag, PreDispatchRevalidated: false));
                continue;
            }

            OwnedDialogIdentity? matchedOwner = ownedIdentities.FirstOrDefault(o =>
                o.Pid == dlg.OwningPid
                && o.CreationTimeUtcTicks > 0
                && o.CreationTimeUtcTicks == dlg.OwnerCreationTimeUtcTicks.Value
                && !string.IsNullOrWhiteSpace(o.FixtureId)
                && (!o.ExpectedHwnd.HasValue || o.ExpectedHwnd.Value == dlg.Hwnd));

            if (matchedOwner is null)
            {
                receipts.Add(new ErrorDialogDismissalReceipt(
                    dlg, OwnershipVerified: false, DismissalAttempted: false, ClosedVerified: false,
                    Outcome: "DO_NOT_CLOSE",
                    Message: $"Dialog HWND 0x{dlg.Hwnd:X} (PID {dlg.OwningPid}, ticks {dlg.OwnerCreationTimeUtcTicks}) did not match any ledger/fixture identity; left untouched.",
                    SanitizedDiagnostics: diag, PreDispatchRevalidated: false));
                continue;
            }

            bool revalidated = ops.VerifyDialogIdentity(dlg.Hwnd, matchedOwner.Pid, matchedOwner.CreationTimeUtcTicks, "#32770");
            if (!revalidated)
            {
                receipts.Add(new ErrorDialogDismissalReceipt(
                    dlg, OwnershipVerified: false, DismissalAttempted: false, ClosedVerified: false,
                    Outcome: "DO_NOT_CLOSE",
                    Message: $"Pre-dispatch identity revalidation failed for HWND 0x{dlg.Hwnd:X} (PID {matchedOwner.Pid}); refusing to dismiss.",
                    SanitizedDiagnostics: diag, PreDispatchRevalidated: false));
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
                    ? $"Owned error dialog HWND 0x{dlg.Hwnd:X} (fixture={matchedOwner.FixtureId}, PID {matchedOwner.Pid}) dismissed via IDCANCEL/WM_CLOSE and verified closed."
                    : $"Owned error dialog HWND 0x{dlg.Hwnd:X} (fixture={matchedOwner.FixtureId}, PID {matchedOwner.Pid}) remained alive after targeted close.",
                SanitizedDiagnostics: diag,
                PreDispatchRevalidated: true));
        }

        return receipts;
    }

    public static IReadOnlyList<ErrorDialogDismissalReceipt> InspectAndDismissOwnedErrorDialogs(
        IReadOnlySet<int> ownedPids,
        IReadOnlySet<long>? ownedHwnds = null,
        IDialogWindowOperations? ops = null,
        int verifyTimeoutMs = 1000)
    {
        ops ??= new Win32DialogWindowOperations();
        var dialogs = ops.EnumerateVisibleErrorDialogs();
        var receipts = new List<ErrorDialogDismissalReceipt>();
        foreach (ObservedErrorDialog dlg in dialogs)
        {
            string diag = $"hwnd=0x{dlg.Hwnd:X};pid={dlg.OwningPid};ticks={dlg.OwnerCreationTimeUtcTicks?.ToString() ?? "null"};cls={dlg.ClassName};title={dlg.Title}";
            receipts.Add(new ErrorDialogDismissalReceipt(
                dlg, OwnershipVerified: false, DismissalAttempted: false, ClosedVerified: false,
                Outcome: "DO_NOT_CLOSE",
                Message: $"PID-only/HWND-only dialog dismissal is disabled under SC31-08; use InspectAndDismissOwnedErrorDialogsStrict with verified (Pid, CreationTicks, FixtureId). Left HWND 0x{dlg.Hwnd:X} untouched.",
                SanitizedDiagnostics: diag, PreDispatchRevalidated: false));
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
