using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WorkCtlNext.Core;

namespace WorkCtlNext.TerminalEngine;

public enum TerminalShellProfile
{
    PowerShell = 0,
    Cmd = 1,
    WindowsPowerShell = 2,
    Neovim = 3
}

public sealed record CommandInsertionDecision(
    bool CanInsert,
    string? SanitizedCommand,
    string Reason,
    string FallbackAction);

public enum ShellActionKind
{
    InsertNoEnter = 0,
    DirectoryNavigation = 1
}

public enum NavigationVerificationStatus
{
    Requested = 0,
    Confirmed = 1,
    Failed = 2,
    Unavailable = 3
}

public sealed record ShellReadinessSnapshot(
    int TabId,
    int SessionPid,
    TerminalShellProfile Profile,
    string? WorkingDirectory,
    ShellPromptState PromptState,
    bool IsAlternateScreen,
    bool HasActiveChildProcess,
    bool SessionExited,
    bool HasPartiallyTypedInput = false,
    bool IsMultilinePrompt = false,
    int? InteractiveShellPid = null);

public sealed record ShellActionDecision(
    bool Allowed,
    ShellActionKind Kind,
    string? SanitizedCommand,
    bool AppendEnter,
    string Reason,
    string FallbackAction,
    string? CopyFallbackCommand = null);

/// <summary>
/// Genuine Windows ConPTY-backed persistent interactive shell session.
/// Hosts real PowerShell (pwsh / powershell.exe) or CMD (cmd.exe) with persistent
/// working directory, environment variables, pipelines, quoting, interactive child apps,
/// dynamic resizing, optional session-scoped OSC 133 shell integration, and clean owned-process lifecycle.
/// </summary>
public sealed class ConPtyTerminalSession : IDisposable
{
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseStdHandles = 0x00000100;
    private static readonly nint ProcThreadAttributePseudoConsole = 0x00020016;
    private const uint WaitObject0 = 0x00000000;

    private readonly object _writeLock = new();
    private readonly object _ptyHandleLock = new();
    private readonly CancellationTokenSource _readCts = new();
    private nint _hPc;
    private SafeProcessHandle? _hProcess;
    private ManagedProcessLifecycle.DisposableProcessJob? _processJob;
    private SafeProcessHandle? _hThread;
    private SafeFileHandle? _inputWrite;
    private SafeFileHandle? _outputRead;
    private FileStream? _inputStream;
    private FileStream? _outputStream;
    private Task? _readLoopTask;
    private string? _sessionShimDir;
    private volatile bool _disposed;
    private volatile bool _exited;
    private int _exitCode = -1;
    private volatile bool _cachedHasActiveChildProcess;
    private long _lastChildProbeUtcTicks;
    private int _childProbeInFlight;

    public int ProcessId { get; private set; }
    public long ProcessCreationTimeUtcTicks { get; private set; }
    public TerminalShellProfile Profile { get; }
    public string ShellExecutable { get; }
    public string InitialWorkingDirectory { get; }
    public string? EditorTargetFilePath { get; private set; }
    public bool IsEditorSession => Profile == TerminalShellProfile.Neovim;
    public short Columns { get; private set; }
    public short Rows { get; private set; }
    public bool HasExited => _exited;
    public int ExitCode => _exitCode;
    public bool NativeIntelligenceInjected { get; private set; }
    public string EffectiveSessionPath { get; private set; } = string.Empty;
    public SessionPathRecoveryResult? PathRecovery { get; private set; }

    /// <summary>
    /// Non-blocking cached indicator of whether a non-infrastructure foreground child process
    /// is currently running under this ConPTY shell. Refreshes asynchronously on a background
    /// thread at most every 250ms so the WPF keyboard hot path never blocks.
    /// </summary>
    public bool CachedHasActiveChildProcess
    {
        get
        {
            if (_exited || _disposed || ProcessId <= 0)
                return false;

            long nowTicks = DateTime.UtcNow.Ticks;
            long lastTicks = Interlocked.Read(ref _lastChildProbeUtcTicks);
            if (nowTicks - lastTicks >= TimeSpan.FromMilliseconds(250).Ticks &&
                Interlocked.CompareExchange(ref _childProbeInFlight, 1, 0) == 0)
            {
                Interlocked.Exchange(ref _lastChildProbeUtcTicks, nowTicks);
                int pid = ProcessId;
                TerminalShellProfile profile = Profile;
                string shellExe = ShellExecutable;
                _ = Task.Run(() =>
                {
                    try
                    {
                        _cachedHasActiveChildProcess = ProbeHasActiveChildProcessFast(pid, profile, shellExe);
                    }
                    catch
                    {
                        // Leave previous cached signal untouched on transient snapshot failure.
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _childProbeInFlight, 0);
                    }
                });
            }

            return _cachedHasActiveChildProcess;
        }
    }

    private static bool ProbeHasActiveChildProcessFast(int launcherPid, TerminalShellProfile profile, string? shellExe)
    {
        if (!OperatingSystem.IsWindows() || launcherPid <= 0)
            return false;

        Dictionary<int, Win32ProcessInterop.ToolhelpEntry> map = Win32ProcessInterop.CaptureToolhelpMap();
        if (!map.ContainsKey(launcherPid))
            return false;

        static bool IsInfra(string exeFile)
        {
            string stem = Path.GetFileNameWithoutExtension(exeFile);
            return string.Equals(stem, "conhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(stem, "OpenConsole", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsExpectedShell(string exeFile, TerminalShellProfile p)
        {
            string stem = Path.GetFileNameWithoutExtension(exeFile);
            return p switch
            {
                TerminalShellProfile.PowerShell => string.Equals(stem, "pwsh", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stem, "powershell", StringComparison.OrdinalIgnoreCase),
                TerminalShellProfile.WindowsPowerShell => string.Equals(stem, "powershell", StringComparison.OrdinalIgnoreCase),
                TerminalShellProfile.Cmd => string.Equals(stem, "cmd", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }

        var directNonInfra = new List<Win32ProcessInterop.ToolhelpEntry>();
        foreach (Win32ProcessInterop.ToolhelpEntry e in map.Values)
        {
            if (e.ParentPid == launcherPid && e.Pid != launcherPid && !IsInfra(e.ExeFile))
                directNonInfra.Add(e);
        }

        bool isShim = !string.IsNullOrWhiteSpace(shellExe) &&
            shellExe.Contains("\\shims\\", StringComparison.OrdinalIgnoreCase);

        if (isShim && directNonInfra.Count == 1 && IsExpectedShell(directNonInfra[0].ExeFile, profile))
        {
            int shellPid = directNonInfra[0].Pid;
            foreach (Win32ProcessInterop.ToolhelpEntry e in map.Values)
            {
                if (e.ParentPid == shellPid && e.Pid != shellPid && !IsInfra(e.ExeFile))
                    return true;
            }
            return false;
        }

        return directNonInfra.Count > 0;
    }

    public event Action<string>? OutputReceived;
    public event Action<int>? Exited;

    /// <summary>
    /// Single unified shell-readiness boundary for ALL application-generated shell actions
    /// (InsertNoEnter from Assistant/Guide/Packages/Palette AND DirectoryNavigation from Files/Projects).
    /// Fails closed with a Copy-only fallback whenever readiness, session identity, shell profile,
    /// CWD, or prompt cleanliness is unverified. Never auto-sends Enter for InsertNoEnter.
    /// </summary>
    public static ShellActionDecision EvaluateShellAction(
        ShellActionKind kind,
        string? payloadOrDir,
        ShellReadinessSnapshot current,
        int? expectedTabId = null,
        int? expectedSessionPid = null,
        TerminalShellProfile? expectedProfile = null,
        string? expectedWorkingDirectory = null)
    {
        if (current is null)
            return new ShellActionDecision(false, kind, null, false, "Blocked: no active shell session.", "COPY");

        string? copyFallback = null;
        string? validatedCommand = null;

        if (kind == ShellActionKind.DirectoryNavigation)
        {
            if (!TryBuildDirectoryNavigationSyntax(payloadOrDir, current.Profile, out string? navCmd, out string? navErr) || navCmd is null)
                return new ShellActionDecision(false, kind, null, false, navErr ?? "Blocked shell navigation: invalid target directory.", "NONE");

            validatedCommand = navCmd;
            copyFallback = navCmd;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(payloadOrDir))
                return new ShellActionDecision(false, kind, null, false, "No command to insert.", "NONE");

            if (payloadOrDir.Any(c =>
                    char.IsControl(c) ||
                    c is '\r' or '\n' or '\u2028' or '\u2029' ||
                    System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
                return new ShellActionDecision(false, kind, null, false, "Blocked insertion: command contains newlines, control, or Unicode format/BiDi characters.", "COPY");

            validatedCommand = payloadOrDir.Trim();
            copyFallback = validatedCommand;
        }

        // 1. Target tab / session identity verification
        if (expectedTabId.HasValue && current.TabId != expectedTabId.Value)
            return new ShellActionDecision(false, kind, null, false, $"Blocked: active tab changed (expected Tab #{expectedTabId.Value}, active Tab #{current.TabId}). Use Copy Command or regenerate.", "COPY", copyFallback);

        if (expectedSessionPid.HasValue && current.SessionPid != expectedSessionPid.Value)
            return new ShellActionDecision(false, kind, null, false, $"Blocked: shell session PID changed (expected {expectedSessionPid.Value}, active {current.SessionPid}). Use Copy Command or regenerate.", "COPY", copyFallback);

        // 2. Shell profile compatibility check (never insert PowerShell into CMD or CMD into PowerShell)
        if (expectedProfile.HasValue && !AreShellProfilesCompatible(expectedProfile.Value, current.Profile))
            return new ShellActionDecision(false, kind, null, false, $"Blocked: shell profile mismatch (expected {expectedProfile.Value}, active {current.Profile}). Use Copy Command or regenerate.", "COPY", copyFallback);

        // 3. Working directory drift check (when bound to an expected CWD)
        if (!string.IsNullOrWhiteSpace(expectedWorkingDirectory) &&
            !string.IsNullOrWhiteSpace(current.WorkingDirectory) &&
            !PathsEqual(expectedWorkingDirectory, current.WorkingDirectory))
            return new ShellActionDecision(false, kind, null, false, $"Blocked: working directory changed from '{expectedWorkingDirectory}' to '{current.WorkingDirectory}'. Use Copy Command or regenerate.", "COPY", copyFallback);

        // 4. Shared live shell readiness checks (identical for InsertNoEnter and DirectoryNavigation)
        string verb = kind == ShellActionKind.DirectoryNavigation ? "navigation" : "insertion";

        if (current.SessionExited)
            return new ShellActionDecision(false, kind, null, false, $"Blocked {verb}: shell session has exited.", "COPY", copyFallback);

        if (current.IsAlternateScreen || current.PromptState == ShellPromptState.AlternateScreen)
            return new ShellActionDecision(false, kind, null, false, $"Blocked {verb}: alternate-screen interactive app is active. Use Copy Command.", "COPY", copyFallback);

        if (current.HasActiveChildProcess)
            return new ShellActionDecision(false, kind, null, false, $"Blocked {verb}: foreground child process is active. Use Copy Command.", "COPY", copyFallback);

        if (current.PromptState == ShellPromptState.CommandRunning)
            return new ShellActionDecision(false, kind, null, false, $"Blocked {verb}: shell command is currently running (including in-process prompts like Read-Host). Use Copy Command.", "COPY", copyFallback);

        if (current.PromptState == ShellPromptState.Unknown)
            return new ShellActionDecision(false, kind, null, false, $"Blocked {verb}: shell prompt readiness is unverified ({current.Profile} has no active OSC 133 marker). Use Copy Command.", "COPY", copyFallback);

        if (current.IsMultilinePrompt)
            return new ShellActionDecision(false, kind, null, false, $"Blocked {verb}: multiline continuation prompt is active. Finish or cancel current input, or use Copy Command.", "COPY", copyFallback);

        if (current.HasPartiallyTypedInput)
            return new ShellActionDecision(false, kind, null, false, $"Blocked {verb}: partially typed command detected on the prompt line. Clear prompt or use Copy Command.", "COPY", copyFallback);

        bool appendEnter = kind == ShellActionKind.DirectoryNavigation;
        string reason = kind == ShellActionKind.DirectoryNavigation
            ? $"Prompt verified idle ({current.Profile} OSC 133); safe to request directory navigation."
            : $"Prompt verified idle ({current.Profile} OSC 133); safe to insert without pressing Enter.";

        return new ShellActionDecision(
            Allowed: true,
            Kind: kind,
            SanitizedCommand: validatedCommand,
            AppendEnter: appendEnter,
            Reason: reason,
            FallbackAction: kind == ShellActionKind.DirectoryNavigation ? "NAVIGATE" : "INSERT_OR_COPY",
            CopyFallbackCommand: copyFallback);
    }

    public static bool AreShellProfilesCompatible(TerminalShellProfile expected, TerminalShellProfile actual)
    {
        if (expected == actual) return true;
        // PowerShell 7 and Windows PowerShell 5.1 share PowerShell command syntax; CMD is strictly incompatible with both.
        bool expectedIsPs = expected is TerminalShellProfile.PowerShell or TerminalShellProfile.WindowsPowerShell;
        bool actualIsPs = actual is TerminalShellProfile.PowerShell or TerminalShellProfile.WindowsPowerShell;
        return expectedIsPs && actualIsPs;
    }

    public static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        try
        {
            string a = Path.GetFullPath(left).TrimEnd('\\', '/');
            string b = Path.GetFullPath(right).TrimEnd('\\', '/');
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Evaluates whether a suggested command can be safely inserted (WITHOUT pressing Enter)
    /// into the active terminal session. Delegates to the unified EvaluateShellAction boundary.
    /// </summary>
    public static CommandInsertionDecision EvaluateCommandInsertion(
        string? command,
        ShellPromptState promptState,
        bool isAlternateScreen,
        bool hasActiveChildProcess,
        bool sessionExited,
        bool hasPartiallyTypedInput = false,
        bool isMultilinePrompt = false)
    {
        var snap = new ShellReadinessSnapshot(
            TabId: 0,
            SessionPid: 0,
            Profile: TerminalShellProfile.PowerShell,
            WorkingDirectory: null,
            PromptState: promptState,
            IsAlternateScreen: isAlternateScreen,
            HasActiveChildProcess: hasActiveChildProcess,
            SessionExited: sessionExited,
            HasPartiallyTypedInput: hasPartiallyTypedInput,
            IsMultilinePrompt: isMultilinePrompt);

        ShellActionDecision decision = EvaluateShellAction(ShellActionKind.InsertNoEnter, command, snap);
        return new CommandInsertionDecision(decision.Allowed, decision.SanitizedCommand, decision.Reason, decision.FallbackAction);
    }

    /// <summary>
    /// Quotes a literal argument for PowerShell (both PS7 and Windows PowerShell 5.1).
    /// PowerShell treats ASCII apostrophe (U+0027) AND Unicode single-quote delimiters
    /// (U+2018, U+2019, U+201A, U+201B) as string delimiters; doubling each preserves the exact
    /// literal character without breaking out of the single-quoted string or mutating the path.
    /// </summary>
    public static string QuotePowerShellLiteral(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('\'');
        foreach (char c in value)
        {
            if (c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B')
            {
                sb.Append(c);
                sb.Append(c);
            }
            else
            {
                sb.Append(c);
            }
        }
        sb.Append('\'');
        return sb.ToString();
    }

    /// <summary>
    /// Validates a target directory and builds the shell-specific navigation command syntax
    /// without bypassing shell readiness checks (use EvaluateShellAction to check readiness).
    /// </summary>
    public static bool TryBuildDirectoryNavigationSyntax(
        string? dirPath,
        TerminalShellProfile profile,
        out string? command,
        out string? error)
    {
        command = null;
        error = null;

        if (string.IsNullOrWhiteSpace(dirPath))
        {
            error = "Blocked shell navigation: directory path is empty.";
            return false;
        }

        if (dirPath.Any(c => char.IsControl(c) || c == '"'))
        {
            error = "Blocked shell navigation: path contains control characters or quotes.";
            return false;
        }

        if (!Path.IsPathFullyQualified(dirPath))
        {
            error = "Blocked shell navigation: path must be fully qualified.";
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(dirPath);
        }
        catch (Exception ex)
        {
            error = $"Blocked shell navigation: invalid path ({ex.Message}).";
            return false;
        }

        if (!Directory.Exists(normalized))
        {
            error = $"Blocked shell navigation: directory does not exist ({normalized}).";
            return false;
        }

        if (profile == TerminalShellProfile.Cmd)
        {
            // CMD expands %VAR% even inside double quotes, and !VAR! when delayed expansion is enabled.
            if (normalized.IndexOfAny(['%', '!']) >= 0)
            {
                error = "Blocked CMD navigation: path contains '%' or '!' which CMD may expand inside quotes.";
                return false;
            }

            command = $"cd /d \"{normalized}\"";
            return true;
        }

        // PowerShell single-quoted literal treats $, &, ;, |, (), `, and % literally;
        // ASCII ' and Unicode single-quote delimiters (U+2018..U+201B) are doubled.
        command = $"Set-Location -LiteralPath {QuotePowerShellLiteral(normalized)}";
        return true;
    }

    /// <summary>
    /// Legacy helper preserved for compatibility; validates target directory and foreground state.
    /// Live UI navigation MUST use EvaluateShellAction(ShellActionKind.DirectoryNavigation, ...).
    /// </summary>
    public static bool TryBuildDirectoryNavigationCommand(
        string? dirPath,
        TerminalShellProfile profile,
        bool isAlternateScreen,
        bool hasActiveChildProcess,
        out string? command,
        out string? error)
    {
        command = null;
        error = null;

        if (isAlternateScreen)
        {
            error = "Blocked shell navigation: terminal is in alternate-screen mode (interactive program active).";
            return false;
        }

        if (hasActiveChildProcess)
        {
            error = "Blocked shell navigation: shell has an active foreground child process.";
            return false;
        }

        return TryBuildDirectoryNavigationSyntax(dirPath, profile, out command, out error);
    }

    private ConPtyTerminalSession(
        TerminalShellProfile profile,
        string shellExecutable,
        string workingDirectory,
        short cols,
        short rows)
    {
        Profile = profile;
        ShellExecutable = shellExecutable;
        InitialWorkingDirectory = workingDirectory;
        Columns = cols;
        Rows = rows;
    }

    public sealed record ShellProfileResolutionResult(
        bool Resolved,
        TerminalShellProfile RequestedProfile,
        TerminalShellProfile ResolvedProfile,
        string? ResolvedExecutable,
        string? FallbackReason,
        bool SavedExecutableRejected = false);

    public sealed record SessionShimPlan(
        bool CreateWorkctlShim,
        bool CreateWctlShim,
        bool CreateWcShim,
        string? WctlSkippedReason = null,
        string? WcSkippedReason = null,
        string? WorkctlSkippedReason = null,
        string? ExistingWorkctlOnPath = null,
        string? ExistingWctlOnPath = null,
        string? ExistingWcOnPath = null);

    public sealed record SessionCommandDiagnosticsInfo(
        TerminalShellProfile RequestedProfile,
        TerminalShellProfile ResolvedProfile,
        string ShellExecutable,
        string? ResolvedCliExecutable,
        SessionShimPlan ShimPlan,
        string PathInjectionMode,
        string? SessionShimDirectory,
        string? EffectiveWorkctlResolution = null,
        string? EffectiveWctlResolution = null,
        string? EffectiveWcResolution = null,
        string? PowerShellCollisionStatus = null);

    public SessionCommandDiagnosticsInfo? CommandDiagnostics { get; private set; }

    private static readonly HashSet<string> AllowedShellFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pwsh.exe",
        "powershell.exe",
        "cmd.exe"
    };

    private static bool IsPathUnderDirectory(string fullFilePath, string? rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            return false;
        try
        {
            string normalizedRoot = Path.GetFullPath(rootDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string normalizedFile = Path.GetFullPath(fullFilePath.Trim());
            return normalizedFile.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyList<string> GetTrustedShellRoots(TerminalShellProfile profile)
    {
        var roots = new List<string>();
        string sysDir = Environment.SystemDirectory;

        if (profile == TerminalShellProfile.Cmd)
        {
            if (!string.IsNullOrWhiteSpace(sysDir))
                roots.Add(sysDir);
            return roots;
        }

        if (profile == TerminalShellProfile.WindowsPowerShell)
        {
            if (!string.IsNullOrWhiteSpace(sysDir))
                roots.Add(Path.Combine(sysDir, "WindowsPowerShell", "v1.0"));
            return roots;
        }

        // PowerShell 7 trusted installation roots
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(pf)) roots.Add(Path.Combine(pf, "PowerShell"));
        if (!string.IsNullOrWhiteSpace(pf86)) roots.Add(Path.Combine(pf86, "PowerShell"));
        if (!string.IsNullOrWhiteSpace(localAppData)) roots.Add(Path.Combine(localAppData, "Microsoft", "WindowsApps"));
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            roots.Add(Path.Combine(userProfile, ".dotnet", "tools"));
            roots.Add(Path.Combine(userProfile, "scoop", "apps", "pwsh"));
            roots.Add(Path.Combine(userProfile, "scoop", "shims"));
        }

        string? scoopEnv = Environment.GetEnvironmentVariable("SCOOP");
        if (!string.IsNullOrWhiteSpace(scoopEnv))
        {
            roots.Add(Path.Combine(scoopEnv, "apps", "pwsh"));
            roots.Add(Path.Combine(scoopEnv, "shims"));
        }

        string? scoopGlobal = Environment.GetEnvironmentVariable("SCOOP_GLOBAL");
        if (!string.IsNullOrWhiteSpace(scoopGlobal))
        {
            roots.Add(Path.Combine(scoopGlobal, "apps", "pwsh"));
            roots.Add(Path.Combine(scoopGlobal, "shims"));
        }

        return roots;
    }

    public static bool IsTrustedShellExecutable(TerminalShellProfile requestedProfile, string? candidatePath, WorkctlPathsConfig? config = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        string trimmed = candidatePath.Trim();
        // Reject UNC paths, extended device paths, and forward-slash network paths.
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            return false;

        if (!Path.IsPathRooted(trimmed))
            return false;

        string? fileName = Path.GetFileName(trimmed);
        bool matchesProfileName = requestedProfile switch
        {
            TerminalShellProfile.PowerShell => string.Equals(fileName, "pwsh.exe", StringComparison.OrdinalIgnoreCase),
            TerminalShellProfile.WindowsPowerShell => string.Equals(fileName, "powershell.exe", StringComparison.OrdinalIgnoreCase),
            TerminalShellProfile.Cmd => string.Equals(fileName, "cmd.exe", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
        if (!matchesProfileName || string.IsNullOrWhiteSpace(fileName) || !AllowedShellFileNames.Contains(fileName))
            return false;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch
        {
            return false;
        }

        if (!File.Exists(fullPath))
            return false;

        // Explicitly reject Temp and Downloads directories regardless of environment configuration.
        string tempPath = Path.GetTempPath();
        if (IsPathUnderDirectory(fullPath, tempPath))
            return false;

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile) && IsPathUnderDirectory(fullPath, Path.Combine(userProfile, "Downloads")))
            return false;

        // For CMD and Windows PowerShell, require exact parent directory match (no subdirectories).
        if (requestedProfile == TerminalShellProfile.Cmd)
        {
            string expectedCmd = Path.GetFullPath(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
            return string.Equals(fullPath, expectedCmd, StringComparison.OrdinalIgnoreCase);
        }

        if (requestedProfile == TerminalShellProfile.WindowsPowerShell)
        {
            string expectedWinPs = Path.GetFullPath(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
            return string.Equals(fullPath, expectedWinPs, StringComparison.OrdinalIgnoreCase);
        }

        foreach (string root in GetTrustedShellRoots(TerminalShellProfile.PowerShell))
        {
            if (IsPathUnderDirectory(fullPath, root))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Unified trusted shell profile resolver used for both normal launch and layout restoration.
    /// Never blindly executes arbitrary paths, UNC/device paths, Temp/Downloads binaries, or spoofed
    /// filenames, and never silently substitutes a different shell profile when allowSilentFallback is false.
    /// </summary>
    public static ShellProfileResolutionResult TryResolveShellProfile(
        TerminalShellProfile requestedProfile,
        WorkctlPathsConfig config,
        string? savedShellExecutable = null,
        bool allowSilentFallback = false)
    {
        bool savedRejected = false;
        string? rejectedSavedPath = null;
        if (!string.IsNullOrWhiteSpace(savedShellExecutable))
        {
            string trimmedSaved = savedShellExecutable.Trim();
            string? savedName = Path.GetFileName(trimmedSaved);
            bool matchesProfile = requestedProfile switch
            {
                TerminalShellProfile.PowerShell => string.Equals(savedName, "pwsh.exe", StringComparison.OrdinalIgnoreCase),
                TerminalShellProfile.WindowsPowerShell => string.Equals(savedName, "powershell.exe", StringComparison.OrdinalIgnoreCase),
                TerminalShellProfile.Cmd => string.Equals(savedName, "cmd.exe", StringComparison.OrdinalIgnoreCase),
                _ => false
            };

            bool isBareAllowedName = matchesProfile
                && !Path.IsPathRooted(trimmedSaved)
                && string.Equals(trimmedSaved, savedName, StringComparison.OrdinalIgnoreCase);

            if (!isBareAllowedName)
            {
                if (IsTrustedShellExecutable(requestedProfile, trimmedSaved, config))
                {
                    return new ShellProfileResolutionResult(
                        Resolved: true,
                        RequestedProfile: requestedProfile,
                        ResolvedProfile: requestedProfile,
                        ResolvedExecutable: Path.GetFullPath(trimmedSaved),
                        FallbackReason: null,
                        SavedExecutableRejected: false);
                }

                savedRejected = true;
                rejectedSavedPath = trimmedSaved;
            }
        }

        string? trustedExecutable = null;
        if (requestedProfile == TerminalShellProfile.Cmd)
        {
            string sysCmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            if (IsTrustedShellExecutable(TerminalShellProfile.Cmd, sysCmd, config))
                trustedExecutable = Path.GetFullPath(sysCmd);
        }
        else if (requestedProfile == TerminalShellProfile.WindowsPowerShell)
        {
            string sysPs = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (IsTrustedShellExecutable(TerminalShellProfile.WindowsPowerShell, sysPs, config))
                trustedExecutable = Path.GetFullPath(sysPs);
        }
        else
        {
            // PowerShell 7: probe only trusted locations (Scoop, ProgramFiles, WindowsApps, .dotnet/tools)
            string resolvedScoop = ShellSessionStateEvaluator.ResolveScoopShimExecutable(config.PwshExecutable);
            if (IsTrustedShellExecutable(TerminalShellProfile.PowerShell, resolvedScoop, config))
                trustedExecutable = Path.GetFullPath(resolvedScoop);
            else if (IsTrustedShellExecutable(TerminalShellProfile.PowerShell, config.PwshExecutable, config))
                trustedExecutable = Path.GetFullPath(config.PwshExecutable);
            else
            {
                string? pwshOnPath = ProcessRunner.FindExecutableOnPath("pwsh.exe");
                if (IsTrustedShellExecutable(TerminalShellProfile.PowerShell, pwshOnPath, config))
                    trustedExecutable = Path.GetFullPath(pwshOnPath!);
                else
                {
                    string pfPwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
                    if (IsTrustedShellExecutable(TerminalShellProfile.PowerShell, pfPwsh, config))
                        trustedExecutable = Path.GetFullPath(pfPwsh);
                }
            }
        }

        if (savedRejected)
        {
            // Fail closed (Resolved=false, SavedExecutableRejected=true) while exposing the trusted profile
            // executable (if available) for explicit recovery UI without ever launching the rejected path.
            return new ShellProfileResolutionResult(
                Resolved: false,
                RequestedProfile: requestedProfile,
                ResolvedProfile: requestedProfile,
                ResolvedExecutable: trustedExecutable,
                FallbackReason: $"Saved shell executable '{rejectedSavedPath}' is not a trusted {requestedProfile} binary.",
                SavedExecutableRejected: true);
        }

        if (!string.IsNullOrWhiteSpace(trustedExecutable))
        {
            return new ShellProfileResolutionResult(true, requestedProfile, requestedProfile, trustedExecutable, null, false);
        }

        if (requestedProfile == TerminalShellProfile.PowerShell && allowSilentFallback)
        {
            string sysPs = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (IsTrustedShellExecutable(TerminalShellProfile.WindowsPowerShell, sysPs, config))
            {
                return new ShellProfileResolutionResult(
                    Resolved: true,
                    RequestedProfile: requestedProfile,
                    ResolvedProfile: TerminalShellProfile.WindowsPowerShell,
                    ResolvedExecutable: Path.GetFullPath(sysPs),
                    FallbackReason: "PowerShell 7 (pwsh.exe) was not found; fell back to Windows PowerShell.",
                    SavedExecutableRejected: false);
            }
        }

        string unavailableReason = requestedProfile switch
        {
            TerminalShellProfile.Cmd => "Trusted Windows CMD (System32\\cmd.exe) could not be found.",
            TerminalShellProfile.WindowsPowerShell => "Trusted Windows PowerShell 5.1 (System32\\WindowsPowerShell\\v1.0\\powershell.exe) could not be found.",
            _ => "PowerShell 7 (pwsh.exe) is not installed in a trusted location."
        };
        return new ShellProfileResolutionResult(false, requestedProfile, requestedProfile, null, unavailableReason, false);
    }

    public static bool IsCommandOnPath(string commandName, string? pathEnv, string? pathExtEnv = null)
        => FindCommandOnPath(commandName, pathEnv, pathExtEnv) is not null;

    public static string? FindCommandOnPath(string commandName, string? pathEnv, string? pathExtEnv = null)
    {
        if (string.IsNullOrWhiteSpace(commandName) || string.IsNullOrWhiteSpace(pathEnv))
            return null;

        string effectivePathExt = string.IsNullOrWhiteSpace(pathExtEnv)
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD;.VBS;.VBE;.JS;.JSE;.WSF;.WSH;.MSC;.PS1")
            : pathExtEnv;

        var extList = new List<string>();
        var extSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawExt in effectivePathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string normalized = rawExt.StartsWith('.') ? rawExt : "." + rawExt;
            if (extSeen.Add(normalized))
                extList.Add(normalized);
        }
        foreach (string required in new[] { ".exe", ".cmd", ".bat", ".com", ".ps1" })
        {
            if (extSeen.Add(required))
                extList.Add(required);
        }

        foreach (string rawDir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            foreach (string ext in extList)
            {
                string candidate = Path.Combine(dir, commandName + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    public static SessionShimPlan PlanSessionShims(string? cliExe, string? existingPath, bool enableShortWcAlias, string? pathExtEnv = null)
    {
        string? existingWorkctl = FindCommandOnPath("workctl", existingPath, pathExtEnv);
        string? existingWctl = FindCommandOnPath("wctl", existingPath, pathExtEnv);
        string? existingWc = FindCommandOnPath("wc", existingPath, pathExtEnv);

        if (string.IsNullOrWhiteSpace(cliExe))
            return new SessionShimPlan(
                false, false, false,
                "CLI executable unavailable", "CLI executable unavailable", "CLI executable unavailable",
                ExistingWorkctlOnPath: existingWorkctl,
                ExistingWctlOnPath: existingWctl,
                ExistingWcOnPath: existingWc);

        bool workctlExists = existingWorkctl is not null;
        bool createWorkctl = !workctlExists;
        string? workctlSkipped = workctlExists ? "Skipped session 'workctl' shim to avoid shadowing existing command on PATH." : null;

        bool wctlExists = existingWctl is not null;
        bool createWctl = !wctlExists;
        string? wctlSkipped = wctlExists ? "Skipped session 'wctl' shim to avoid shadowing existing command on PATH." : null;

        bool createWc = false;
        string? wcSkipped = null;
        if (!enableShortWcAlias)
        {
            wcSkipped = "Opt-in short alias 'wc' is disabled by default.";
        }
        else if (existingWc is not null)
        {
            wcSkipped = "Skipped opt-in 'wc' shim to avoid shadowing existing command on PATH.";
        }
        else
        {
            createWc = true;
        }

        return new SessionShimPlan(
            CreateWorkctlShim: createWorkctl,
            CreateWctlShim: createWctl,
            CreateWcShim: createWc,
            WctlSkippedReason: wctlSkipped,
            WcSkippedReason: wcSkipped,
            WorkctlSkippedReason: workctlSkipped,
            ExistingWorkctlOnPath: existingWorkctl,
            ExistingWctlOnPath: existingWctl,
            ExistingWcOnPath: existingWc);
    }

    public static ConPtyTerminalSession Start(
        TerminalShellProfile profile,
        WorkctlPathsConfig config,
        string? workingDirectory = null,
        short cols = 120,
        short rows = 32,
        string? workctlCliExecutable = null,
        Action<string>? onOutput = null,
        bool enableShellIntegration = false,
        bool enableShortWcAlias = false,
        string? savedShellExecutable = null,
        bool allowSilentFallback = false,
        IReadOnlyDictionary<string, string>? extraEnvironmentVariables = null,
        string? nativeIntelligenceScript = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("ConPtyTerminalSession requires Windows 10 1809+.");

        string cwd = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : (Directory.Exists(config.WorkspaceRoot) ? config.WorkspaceRoot : Environment.CurrentDirectory);

        ShellProfileResolutionResult resolved = TryResolveShellProfile(profile, config, savedShellExecutable, allowSilentFallback);
        if (!resolved.Resolved || resolved.SavedExecutableRejected || string.IsNullOrWhiteSpace(resolved.ResolvedExecutable))
            throw new InvalidOperationException(resolved.FallbackReason ?? $"Shell profile '{profile}' could not be resolved.");

        var session = new ConPtyTerminalSession(resolved.ResolvedProfile, resolved.ResolvedExecutable, cwd, cols, rows);
        if (onOutput is not null)
            session.OutputReceived += onOutput;
        session.StartInternal(profile, resolved.ResolvedProfile, resolved.ResolvedExecutable, workctlCliExecutable, enableShellIntegration, enableShortWcAlias, extraEnvironmentVariables, nativeIntelligenceScript: nativeIntelligenceScript);
        return session;
    }

    /// <summary>
    /// Starts a directly owned Neovim process inside a Windows ConPTY session without invoking
    /// an intermediate shell. Uses structured Win32 command-line quoting, isolated NVIM_APPNAME=workctl
    /// when WorkCtl's lightweight config is enabled, and exact absolute target file paths.
    /// </summary>
    public static ConPtyTerminalSession StartNeovim(
        WorkCtlNext.Workspaces.NeovimLaunchPlan plan,
        short cols = 120,
        short rows = 36,
        Action<string>? onOutput = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("ConPTY Neovim sessions are supported on Windows.");
        if (plan is null || !plan.Ready || string.IsNullOrWhiteSpace(plan.ExecutablePath) || string.IsNullOrWhiteSpace(plan.WorkingDirectory))
            throw new InvalidOperationException(plan?.ErrorMessage ?? "Neovim launch plan is not ready.");

        string cmdLine = WorkCtlNext.Workspaces.NeovimEditorService.BuildWin32CommandLine(plan.ExecutablePath, plan.Arguments);
        var session = new ConPtyTerminalSession(TerminalShellProfile.Neovim, plan.ExecutablePath, plan.WorkingDirectory, cols, rows)
        {
            EditorTargetFilePath = plan.TargetFilePath
        };
        if (onOutput is not null)
            session.OutputReceived += onOutput;
        session.StartInternal(
            TerminalShellProfile.Neovim,
            TerminalShellProfile.Neovim,
            plan.ExecutablePath,
            workctlCliExecutable: null,
            enableShellIntegration: false,
            enableShortWcAlias: false,
            extraEnvironmentVariables: plan.EnvironmentVariables,
            explicitCommandLine: cmdLine,
            skipSessionShim: true);
        return session;
    }

    private void StartInternal(
        TerminalShellProfile requestedProfile,
        TerminalShellProfile profile,
        string exe,
        string? workctlCliExecutable,
        bool enableShellIntegration,
        bool enableShortWcAlias,
        IReadOnlyDictionary<string, string>? extraEnvironmentVariables,
        string? explicitCommandLine = null,
        bool skipSessionShim = false,
        string? nativeIntelligenceScript = null)
    {
        if (!CreatePipe(out SafeFileHandle ptyInRead, out SafeFileHandle ptyInWrite, nint.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (stdin) failed.");
        if (!CreatePipe(out SafeFileHandle ptyOutRead, out SafeFileHandle ptyOutWrite, nint.Zero, 0))
        {
            ptyInRead.Dispose();
            ptyInWrite.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (stdout) failed.");
        }

        var size = new COORD { X = Columns, Y = Rows };
        int hr = CreatePseudoConsole(size, ptyInRead, ptyOutWrite, 0, out _hPc);
        // Close the PTY-side pipe ends in the parent once CreatePseudoConsole duplicates them.
        ptyInRead.Dispose();
        ptyOutWrite.Dispose();

        if (hr != 0)
        {
            ptyInWrite.Dispose();
            ptyOutRead.Dispose();
            throw new Win32Exception(hr, $"CreatePseudoConsole failed (HRESULT 0x{hr:X8}).");
        }

        _inputWrite = ptyInWrite;
        _outputRead = ptyOutRead;
        _inputStream = new FileStream(_inputWrite, FileAccess.Write, bufferSize: 4096, isAsync: false);
        _outputStream = new FileStream(_outputRead, FileAccess.Read, bufferSize: 8192, isAsync: false);

        // Prepare session-scoped workctl shim + optional OSC 133 init script + opt-in native intelligence script (never touches global PATH or user profiles).
        string? cliExe = skipSessionShim ? null : ResolveWorkctlCliExecutable(workctlCliExecutable);
        string? envBlock = BuildSessionEnvironmentBlock(
            cliExe,
            !skipSessionShim && enableShellIntegration && profile != TerminalShellProfile.Cmd,
            !skipSessionShim && enableShortWcAlias,
            extraEnvironmentVariables,
            !skipSessionShim && profile is TerminalShellProfile.PowerShell or TerminalShellProfile.WindowsPowerShell ? nativeIntelligenceScript : null,
            out _sessionShimDir,
            out string? initScriptPath,
            out SessionShimPlan shimPlan,
            out string pathInjectionMode,
            out bool intelInjected,
            out string effectiveSessionPath,
            out SessionPathRecoveryResult? pathRecovery);
        NativeIntelligenceInjected = intelInjected;
        EffectiveSessionPath = effectiveSessionPath;
        PathRecovery = pathRecovery;

        string effectiveWorkctl = shimPlan.CreateWorkctlShim && !string.IsNullOrWhiteSpace(_sessionShimDir)
            ? $"Session shim ({Path.Combine(_sessionShimDir, "workctl.cmd")})"
            : (!string.IsNullOrWhiteSpace(shimPlan.ExistingWorkctlOnPath)
                ? $"Existing PATH ({shimPlan.ExistingWorkctlOnPath})"
                : (shimPlan.WorkctlSkippedReason ?? "Unavailable"));
        string effectiveWctl = shimPlan.CreateWctlShim && !string.IsNullOrWhiteSpace(_sessionShimDir)
            ? $"Session shim ({Path.Combine(_sessionShimDir, "wctl.cmd")})"
            : (!string.IsNullOrWhiteSpace(shimPlan.ExistingWctlOnPath)
                ? $"Existing PATH ({shimPlan.ExistingWctlOnPath})"
                : (shimPlan.WctlSkippedReason ?? "Unavailable"));
        string effectiveWc = shimPlan.CreateWcShim && !string.IsNullOrWhiteSpace(_sessionShimDir)
            ? $"Opt-in session shim ({Path.Combine(_sessionShimDir, "wc.cmd")})"
            : (!string.IsNullOrWhiteSpace(shimPlan.ExistingWcOnPath)
                ? $"Existing PATH ({shimPlan.ExistingWcOnPath})"
                : (shimPlan.WcSkippedReason ?? "Disabled"));
        string psCollisionStatus = profile == TerminalShellProfile.Cmd
            ? "Not applicable (CMD shell)"
            : (!string.IsNullOrWhiteSpace(initScriptPath)
                ? "Live shell state not inspected by host (session-init check sets WORKCTL_SHIM_PS_COLLISIONS inside PowerShell)"
                : "Live shell state not inspected (shell integration disabled)");

        CommandDiagnostics = new SessionCommandDiagnosticsInfo(
            RequestedProfile: requestedProfile,
            ResolvedProfile: profile,
            ShellExecutable: exe,
            ResolvedCliExecutable: cliExe,
            ShimPlan: shimPlan,
            PathInjectionMode: pathInjectionMode,
            SessionShimDirectory: _sessionShimDir,
            EffectiveWorkctlResolution: effectiveWorkctl,
            EffectiveWctlResolution: effectiveWctl,
            EffectiveWcResolution: effectiveWc,
            PowerShellCollisionStatus: psCollisionStatus);

        string commandLine;
        if (!string.IsNullOrWhiteSpace(explicitCommandLine))
        {
            commandLine = explicitCommandLine;
        }
        else if (profile == TerminalShellProfile.Cmd)
        {
            commandLine = $"\"{exe}\"";
        }
        else if (!string.IsNullOrWhiteSpace(initScriptPath) && File.Exists(initScriptPath))
        {
            commandLine = $"\"{exe}\" -NoLogo -NoExit -ExecutionPolicy Bypass -File \"{initScriptPath}\"";
        }
        else
        {
            commandLine = $"\"{exe}\" -NoLogo";
        }

        nint attrSize = nint.Zero;
        InitializeProcThreadAttributeList(nint.Zero, 1, 0, ref attrSize);
        nint attrList = Marshal.AllocHGlobal(attrSize);
        nint envPtr = nint.Zero;

        try
        {
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");

            if (!UpdateProcThreadAttribute(attrList, 0, ProcThreadAttributePseudoConsole, _hPc, (nint)IntPtr.Size, nint.Zero, nint.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute failed.");

            var siEx = new STARTUPINFOEX
            {
                StartupInfo = new STARTUPINFO
                {
                    cb = Marshal.SizeOf<STARTUPINFOEX>(),
                    dwFlags = StartfUseStdHandles,
                    hStdInput = nint.Zero,
                    hStdOutput = nint.Zero,
                    hStdError = nint.Zero
                },
                lpAttributeList = attrList
            };

            uint flags = ExtendedStartupInfoPresent;
            if (envBlock is not null)
            {
                flags |= CreateUnicodeEnvironment;
                envPtr = Marshal.StringToHGlobalUni(envBlock);
            }

            PROCESS_INFORMATION pi;
            bool created;
            using (ManagedProcessLifecycle.EnterChildErrorModeScope())
            {
                created = CreateProcessW(
                    null,
                    commandLine,
                    nint.Zero,
                    nint.Zero,
                    false,
                    flags,
                    envPtr,
                    InitialWorkingDirectory,
                    ref siEx,
                    out pi);
            }
            if (!created)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW failed for '{commandLine}'.");
            }

            _hProcess = pi.hProcess != nint.Zero ? new SafeProcessHandle(pi.hProcess, ownsHandle: true) : null;
            _hThread = pi.hThread != nint.Zero ? new SafeProcessHandle(pi.hThread, ownsHandle: true) : null;
            if (pi.hProcess != nint.Zero)
            {
                _processJob = ManagedProcessLifecycle.DisposableProcessJob.TryCreate();
                _processJob?.TryAssignProcess(pi.hProcess);
            }
            ProcessId = (int)pi.dwProcessId;
            if (Win32ProcessInterop.TryQueryProcessMetadata(ProcessId, includeOwner: false, out long createdTicks, out _, out _, out _))
                ProcessCreationTimeUtcTicks = createdTicks;
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            DeleteProcThreadAttributeList(attrList);
            Marshal.FreeHGlobal(attrList);
            if (envPtr != nint.Zero)
                Marshal.FreeHGlobal(envPtr);
        }

        _readLoopTask = Task.Run(ReadOutputLoopAsync);
        _ = Task.Run(MonitorProcessExitLoop);
    }

    /// <summary>
    /// Watches the directly owned ConPTY child process handle so that when a direct non-shell
    /// child (such as nvim.exe) exits, ClosePseudoConsole is invoked immediately to flush remaining
    /// output and signal EOF to ReadOutputLoopAsync instead of leaving the PTY pipe open.
    /// </summary>
    private void MonitorProcessExitLoop()
    {
        SafeProcessHandle? proc = TryAcquireProcessHandle(out bool addedRef);
        if (proc is null)
            return;
        try
        {
            nint handle = proc.DangerousGetHandle();
            while (!_disposed && !_readCts.IsCancellationRequested)
            {
                uint res = WaitForSingleObject(handle, 200);
                if (res == WaitObject0)
                {
                    if (GetExitCodeProcess(handle, out uint code))
                        _exitCode = unchecked((int)code);

                    nint hPcToClose = nint.Zero;
                    lock (_ptyHandleLock)
                    {
                        if (!_disposed && _hPc != nint.Zero)
                        {
                            hPcToClose = _hPc;
                            _hPc = nint.Zero;
                        }
                    }

                    if (hPcToClose != nint.Zero)
                    {
                        ClosePseudoConsole(hPcToClose);
                    }
                    break;
                }
            }
        }
        catch
        {
            // Ignore shutdown races
        }
        finally
        {
            if (addedRef)
                proc.DangerousRelease();
        }
    }

    private SafeProcessHandle? TryAcquireProcessHandle(out bool addedRef)
    {
        addedRef = false;
        SafeProcessHandle? proc = Volatile.Read(ref _hProcess);
        if (proc is null || proc.IsInvalid || proc.IsClosed)
            return null;
        try
        {
            proc.DangerousAddRef(ref addedRef);
            return addedRef ? proc : null;
        }
        catch (ObjectDisposedException)
        {
            addedRef = false;
            return null;
        }
    }

    private async Task ReadOutputLoopAsync()
    {
        var buf = new byte[8192];
        var decoder = Encoding.UTF8.GetDecoder();
        var charBuf = new char[8192];

        try
        {
            while (!_readCts.IsCancellationRequested && _outputStream is not null)
            {
                int read = await _outputStream.ReadAsync(buf.AsMemory(0, buf.Length), _readCts.Token).ConfigureAwait(false);
                if (read <= 0)
                    break;

                int chars = decoder.GetChars(buf, 0, read, charBuf, 0, flush: false);
                if (chars > 0)
                {
                    OutputReceived?.Invoke(new string(charBuf, 0, chars));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            SafeProcessHandle? proc = TryAcquireProcessHandle(out bool addedRef);
            if (proc is not null)
            {
                try
                {
                    nint handle = proc.DangerousGetHandle();
                    WaitForSingleObject(handle, 1000);
                    if (GetExitCodeProcess(handle, out uint code))
                        _exitCode = unchecked((int)code);
                }
                finally
                {
                    if (addedRef)
                        proc.DangerousRelease();
                }
            }
            _exited = true;
            Exited?.Invoke(_exitCode);
        }
    }

    public void WriteInput(string text)
    {
        if (string.IsNullOrEmpty(text) || _disposed || _exited)
            return;
        WriteBytes(Encoding.UTF8.GetBytes(text));
    }

    public void WriteBytes(byte[] bytes)
    {
        if (bytes.Length == 0 || _disposed || _exited)
            return;
        lock (_writeLock)
        {
            if (_disposed || _inputStream is null)
                return;
            try
            {
                _inputStream.Write(bytes, 0, bytes.Length);
                _inputStream.Flush();
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public bool Resize(short cols, short rows)
    {
        short safeCols = Math.Max((short)20, cols);
        short safeRows = Math.Max((short)5, rows);
        lock (_ptyHandleLock)
        {
            if (_disposed || _hPc == nint.Zero)
                return false;
            Columns = safeCols;
            Rows = safeRows;
            return ResizePseudoConsole(_hPc, new COORD { X = safeCols, Y = safeRows }) == 0;
        }
    }

    public bool WaitForExit(int timeoutMs)
    {
        SafeProcessHandle? proc = TryAcquireProcessHandle(out bool addedRef);
        if (proc is null)
            return true;
        try
        {
            nint handle = proc.DangerousGetHandle();
            uint res = WaitForSingleObject(handle, (uint)Math.Max(0, timeoutMs));
            if (res == WaitObject0)
            {
                if (GetExitCodeProcess(handle, out uint code))
                    _exitCode = unchecked((int)code);
                _exited = true;
                return true;
            }
            return false;
        }
        finally
        {
            if (addedRef)
                proc.DangerousRelease();
        }
    }

    public void Dispose()
    {
        nint hPcToClose;
        lock (_ptyHandleLock)
        {
            if (_disposed) return;
            _disposed = true;
            hPcToClose = _hPc;
            _hPc = nint.Zero;
        }

        // SC.3 Lifecycle Remediation: terminate any still-running ConPTY child process tree BEFORE
        // calling ClosePseudoConsole so tearing down the ConPTY server cannot race child DllMain
        // initialization (which triggers STATUS_DLL_INIT_FAILED / 0xc0000142 dialogs on cmd.exe/powershell.exe).
        ManagedProcessLifecycle.DisposableProcessJob? job = Interlocked.Exchange(ref _processJob, null);
        SafeProcessHandle? proc = Interlocked.Exchange(ref _hProcess, null);
        if (proc is not null)
        {
            bool addedRef = false;
            try
            {
                if (!proc.IsInvalid && !proc.IsClosed)
                {
                    proc.DangerousAddRef(ref addedRef);
                    if (addedRef)
                    {
                        nint handle = proc.DangerousGetHandle();
                        if (WaitForSingleObject(handle, 0) != WaitObject0)
                        {
                            job?.TerminateAndClose(1);
                            try
                            {
                                using Process p = Process.GetProcessById(ProcessId);
                                p.Kill(entireProcessTree: true);
                            }
                            catch
                            {
                                TerminateProcess(handle, 1);
                            }
                            _ = WaitForSingleObject(handle, 1500);
                        }
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (addedRef)
                    proc.DangerousRelease();
                proc.Dispose();
            }
        }
        job?.Dispose();

        // ClosePseudoConsole AFTER child termination (or already-exited child) and BEFORE cancelling
        // _readCts so the read loop drains any final flush bytes cleanly without deadlocking.
        if (hPcToClose != nint.Zero)
        {
            ClosePseudoConsole(hPcToClose);
        }

        try { _readLoopTask?.Wait(300); } catch { }
        try { _readCts.Cancel(); } catch { }

        lock (_writeLock)
        {
            try { _inputStream?.Dispose(); } catch { }
            _inputStream = null;
            try { _inputWrite?.Dispose(); } catch { }
            _inputWrite = null;
        }

        try { _outputStream?.Dispose(); } catch { }
        _outputStream = null;
        try { _outputRead?.Dispose(); } catch { }
        _outputRead = null;

        SafeProcessHandle? thread = Interlocked.Exchange(ref _hThread, null);
        thread?.Dispose();

        if (!string.IsNullOrWhiteSpace(_sessionShimDir))
        {
            try { Directory.Delete(_sessionShimDir, recursive: true); } catch { }
            _sessionShimDir = null;
        }

        _readCts.Dispose();
    }

    public static string? ResolveWorkctlCliExecutable(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return explicitPath;

        string sameDir = Path.Combine(AppContext.BaseDirectory, "workctl-next.exe");
        if (File.Exists(sameDir))
            return sameDir;

        // Sibling project build output when running WorkCtlTerminal from repo checkout (Release then Debug).
        foreach (string configName in new[] { "Release", "Debug" })
        {
            string candidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "WorkCtlNext", "bin", configName, "net10.0", "workctl-next.exe"));
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static string? BuildSessionEnvironmentBlock(
        string? cliExe,
        bool createPsShellIntegrationScript,
        bool enableShortWcAlias,
        IReadOnlyDictionary<string, string>? extraEnvironmentVariables,
        string? nativeIntelligenceScript,
        out string? shimDir,
        out string? initScriptPath,
        out SessionShimPlan shimPlan,
        out string pathInjectionMode,
        out bool nativeIntelligenceInjected,
        out string effectiveSessionPath,
        out SessionPathRecoveryResult? pathRecovery)
    {
        shimDir = null;
        initScriptPath = null;
        shimPlan = new SessionShimPlan(false, false, false, "CLI executable unavailable", "CLI executable unavailable", "CLI executable unavailable");
        pathInjectionMode = "Unmodified";
        nativeIntelligenceInjected = false;
        effectiveSessionPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        pathRecovery = null;

        try
        {
            var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
            {
                if (de.Key is string k && de.Value is string v)
                    env[k] = v;
            }

            // Merge non-PATH/non-COMSPEC session overrides BEFORE PATH recovery so per-session
            // WORKCTL_ISOLATED_PATH=1, VIRTUAL_ENV, CONDA_PREFIX, ULVO_ACTIVE_ENV, and USERPROFILE are honored.
            if (extraEnvironmentVariables is not null)
            {
                foreach (var kv in extraEnvironmentVariables)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) ||
                        kv.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase) ||
                        kv.Key.Equals("COMSPEC", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    env[kv.Key] = kv.Value ?? string.Empty;
                }
            }

            string inheritedPath = env.TryGetValue("PATH", out string? p) ? p : string.Empty;
            string? existingPathExt = env.TryGetValue("PATHEXT", out string? pe) ? pe : null;

            // Minimal, session-local PATH recovery (appends validated missing user tool dirs without altering precedence or global PATH).
            pathRecovery = SessionPathRecovery.BuildEffectivePath(inheritedPath, env);
            string existingPath = pathRecovery.EffectivePath;
            if (!string.Equals(existingPath, inheritedPath, StringComparison.Ordinal))
            {
                env["PATH"] = existingPath;
            }

            shimPlan = PlanSessionShims(cliExe, existingPath, enableShortWcAlias, existingPathExt);

            bool anyShimCreated = !string.IsNullOrWhiteSpace(cliExe)
                && (shimPlan.CreateWorkctlShim || shimPlan.CreateWctlShim || shimPlan.CreateWcShim);
            bool needTempDir = anyShimCreated || createPsShellIntegrationScript;
            if (needTempDir)
            {
                string dir = Path.Combine(Path.GetTempPath(), $"workctl-term-shim-{Environment.ProcessId}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(dir);
                shimDir = dir;

                if (anyShimCreated && !string.IsNullOrWhiteSpace(cliExe))
                {
                    string shimBody = $"@echo off\r\n\"{cliExe}\" %*\r\n";
                    if (shimPlan.CreateWorkctlShim)
                        File.WriteAllText(Path.Combine(dir, "workctl.cmd"), shimBody, new UTF8Encoding(false));
                    if (shimPlan.CreateWctlShim)
                        File.WriteAllText(Path.Combine(dir, "wctl.cmd"), shimBody, new UTF8Encoding(false));
                    if (shimPlan.CreateWcShim)
                        File.WriteAllText(Path.Combine(dir, "wc.cmd"), shimBody, new UTF8Encoding(false));
                }

                if (createPsShellIntegrationScript)
                {
                    string psInit = Path.Combine(dir, "workctl-init.ps1");
                    // Session-scoped OSC 133 + OSC 9;9 prompt wrapper + non-destructive PowerShell alias/function/cmdlet collision guard.
                    // Never modifies user's global PowerShell profile or removes/overrides existing commands.
                    const string initScript = """
                        try {
                            [Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
                            [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
                            $__wcCollisions = @()
                            foreach ($__wcName in @('workctl', 'wctl', 'wc')) {
                                $existingCmd = Get-Command -Name $__wcName -CommandType Alias,Function,Filter,Cmdlet -ErrorAction SilentlyContinue
                                if ($null -ne $existingCmd) {
                                    $__wcCollisions += "$($__wcName):$($existingCmd.CommandType)"
                                }
                            }
                            if ($__wcCollisions.Count -gt 0) {
                                $env:WORKCTL_SHIM_PS_COLLISIONS = ($__wcCollisions -join ';')
                            }
                            $script:__workctlOrigPrompt = $function:prompt
                            $script:__wcCmdSubmitted = $false
                            $script:__wcPreErrCount = $global:Error.Count
                            $script:__wcCmdStartMs = 0L
                            function global:prompt {
                                $__wcOk = $?
                                $__wcNativeEc = $global:LASTEXITCODE
                                $esc = [char]27
                                $bel = [char]7
                                $cwd = (Get-Location).ProviderPath
                                [Environment]::SetEnvironmentVariable('WORKCTL_SESSION_CWD', $cwd)
                                if (-not $script:__wcCmdSubmitted) {
                                    [Console]::Write("$esc]133;D;empty$bel$esc]9;9;$cwd$bel$esc]133;A$bel")
                                } else {
                                    $script:__wcCmdSubmitted = $false
                                    $__wcErrDelta = [Math]::Max(0, $global:Error.Count - $script:__wcPreErrCount)
                                    $__wcNowMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
                                    $__wcElapsed = if ($script:__wcCmdStartMs -gt 0) { [Math]::Max(0, $__wcNowMs - $script:__wcCmdStartMs) } else { 0 }
                                    # Never attach a stale non-zero $LASTEXITCODE to a succeeding PowerShell command ($? -eq $true and errDelta -eq 0).
                                    $__wcEffectiveEc = if ($__wcOk -and $__wcErrDelta -eq 0) { 0 } elseif ($__wcNativeEc -is [int] -and $__wcNativeEc -ne 0 -and $__wcErrDelta -eq 0) { $__wcNativeEc } else { 1 }
                                    $__wcOkInt = if ($__wcOk -and $__wcErrDelta -eq 0) { 1 } else { 0 }
                                    [Console]::Write("$esc]133;D;$__wcEffectiveEc;ok=$__wcOkInt;err=$__wcErrDelta;ms=$__wcElapsed$bel$esc]9;9;$cwd$bel$esc]133;A$bel")
                                }
                                $out = if ($null -ne $script:__workctlOrigPrompt) { & $script:__workctlOrigPrompt } else { "PS $cwd> " }
                                return "$out$esc]133;B$bel"
                            }
                            if (Get-Module -Name PSReadLine -ErrorAction SilentlyContinue) {
                                $__wcHasCustomEnter = $false
                                try {
                                    $__wcHandlers = Get-PSReadLineKeyHandler -Bound -ErrorAction SilentlyContinue | Where-Object { $_.Key -eq 'Enter' }
                                    if ($__wcHandlers -and $__wcHandlers[0].Function -eq 'CustomAction') {
                                        $__wcHasCustomEnter = $true
                                    }
                                } catch { }
                                if (-not $__wcHasCustomEnter) {
                                    Set-PSReadLineKeyHandler -Key Enter -ScriptBlock {
                                    $__wcBuf = $null
                                    $__wcCur = 0
                                    try { [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$__wcBuf, [ref]$__wcCur) } catch { $__wcBuf = '' }
                                    if (-not [string]::IsNullOrWhiteSpace($__wcBuf)) {
                                        $esc = [char]27
                                        $bel = [char]7
                                        $script:__wcCmdSubmitted = $true
                                        $script:__wcPreErrCount = $global:Error.Count
                                        $script:__wcCmdStartMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
                                        $__wcSafeStem = ''
                                        try {
                                            $__wcToks = ($__wcBuf.Trim() -split '\s+') | Where-Object { $_ -ne '' }
                                            if ($__wcToks.Count -ge 1 -and $__wcToks[0] -match '^[A-Za-z0-9._-]+$') {
                                                $__wcSafeStem = $__wcToks[0]
                                                if ($__wcToks.Count -ge 2 -and $__wcToks[1] -match '^[A-Za-z0-9._-]+$' -and (-not $__wcToks[1].StartsWith('-'))) {
                                                    $__wcSafeStem = "$__wcSafeStem $($__wcToks[1])"
                                                }
                                            }
                                        } catch { $__wcSafeStem = '' }
                                        if (-not [string]::IsNullOrEmpty($__wcSafeStem)) {
                                            [Console]::Write("$esc]133;C;cmd=$__wcSafeStem$bel")
                                        } else {
                                            [Console]::Write("$esc]133;C$bel")
                                        }
                                    } else {
                                        $script:__wcCmdSubmitted = $false
                                    }
                                    [Microsoft.PowerShell.PSConsoleReadLine]::AcceptLine()
                                    }
                                }
                            }
                        } catch { }
                        """;
                    string effectiveInit = initScript;
                    if (!string.IsNullOrWhiteSpace(nativeIntelligenceScript))
                    {
                        string intelPath = Path.Combine(dir, "workctl-intelligence.ps1");
                        File.WriteAllText(intelPath, nativeIntelligenceScript, new UTF8Encoding(false));
                        effectiveInit += Environment.NewLine + """
                            try {
                                $__wcIntel = Join-Path $PSScriptRoot 'workctl-intelligence.ps1'
                                if (Test-Path -LiteralPath $__wcIntel) { . $__wcIntel }
                            } catch { }
                            """;
                        nativeIntelligenceInjected = true;
                    }
                    File.WriteAllText(psInit, effectiveInit, new UTF8Encoding(false));
                    initScriptPath = psInit;
                }
            }

            // Append (never prepend) session shim directory to session-local PATH so existing PATH tools always win.
            if (anyShimCreated && !string.IsNullOrWhiteSpace(shimDir))
            {
                env["PATH"] = string.IsNullOrEmpty(existingPath) ? shimDir : $"{existingPath};{shimDir}";
                pathInjectionMode = "Appended";
            }

            effectiveSessionPath = env.TryGetValue("PATH", out string? finalPath) ? finalPath : existingPath;

            env["WORKCTL_TERMINAL"] = "1";
            env["TERM"] = "xterm-256color";

            if (extraEnvironmentVariables is not null)
            {
                foreach (var kv in extraEnvironmentVariables)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) ||
                        kv.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase) ||
                        kv.Key.Equals("COMSPEC", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    env[kv.Key] = kv.Value ?? string.Empty;
                }
            }

            var sb = new StringBuilder();
            foreach (var kv in env)
            {
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
            }
            sb.Append('\0');
            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD { public short X; public short Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, nint lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out nint phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(nint hPC, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(nint hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint lpAttributeList, int dwAttributeCount, int dwFlags, ref nint lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint lpAttributeList, uint dwFlags, nint attribute, nint lpValue, nint cbSize, nint lpPreviousValue, nint lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(nint lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        string lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(nint hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}
