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
    WindowsPowerShell = 2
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
    private nint _hProcess;
    private nint _hThread;
    private SafeFileHandle? _inputWrite;
    private SafeFileHandle? _outputRead;
    private FileStream? _inputStream;
    private FileStream? _outputStream;
    private Task? _readLoopTask;
    private string? _sessionShimDir;
    private volatile bool _disposed;
    private volatile bool _exited;
    private int _exitCode = -1;

    public int ProcessId { get; private set; }
    public long ProcessCreationTimeUtcTicks { get; private set; }
    public TerminalShellProfile Profile { get; }
    public string ShellExecutable { get; }
    public string InitialWorkingDirectory { get; }
    public short Columns { get; private set; }
    public short Rows { get; private set; }
    public bool HasExited => _exited;
    public int ExitCode => _exitCode;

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
        string? WcSkippedReason = null);

    private static readonly HashSet<string> AllowedShellFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pwsh.exe",
        "powershell.exe",
        "cmd.exe"
    };

    /// <summary>
    /// Resolves a shell profile to a validated executable. Never blindly executes arbitrary paths
    /// from persisted layout settings; saved executables must match the trusted resolved binary
    /// for the requested shell profile.
    /// </summary>
    public static ShellProfileResolutionResult TryResolveShellProfile(
        TerminalShellProfile requestedProfile,
        WorkctlPathsConfig config,
        string? savedShellExecutable = null,
        bool allowSilentFallback = true)
    {
        // Resolve the trusted canonical executable(s) for the requested profile first.
        string? trustedCanonical = null;
        string? trustedAlternate = null;
        if (requestedProfile == TerminalShellProfile.Cmd)
        {
            string sysCmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            trustedCanonical = File.Exists(sysCmd) ? Path.GetFullPath(sysCmd) : null;
        }
        else if (requestedProfile == TerminalShellProfile.WindowsPowerShell)
        {
            string sysPs = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            trustedCanonical = File.Exists(sysPs) ? Path.GetFullPath(sysPs) : null;
        }
        else
        {
            string trustedPwsh = ShellSessionStateEvaluator.ResolveScoopShimExecutable(config.PwshExecutable);
            if (!string.IsNullOrWhiteSpace(trustedPwsh) && File.Exists(trustedPwsh))
                trustedCanonical = Path.GetFullPath(trustedPwsh);
            if (!string.IsNullOrWhiteSpace(config.PwshExecutable) && File.Exists(config.PwshExecutable))
                trustedAlternate = Path.GetFullPath(config.PwshExecutable);
        }

        bool savedRejected = false;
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

            bool matchesTrustedPath = false;
            if (matchesProfile && !string.IsNullOrWhiteSpace(savedName) && AllowedShellFileNames.Contains(savedName))
            {
                if (!Path.IsPathRooted(trimmedSaved))
                {
                    // Bare allowed shell name (e.g., "cmd.exe" / "powershell.exe") is safe to resolve via profile.
                    matchesTrustedPath = string.Equals(trimmedSaved, savedName, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    try
                    {
                        string savedFull = Path.GetFullPath(trimmedSaved);
                        matchesTrustedPath =
                            (!string.IsNullOrWhiteSpace(trustedCanonical) && string.Equals(savedFull, trustedCanonical, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrWhiteSpace(trustedAlternate) && string.Equals(savedFull, trustedAlternate, StringComparison.OrdinalIgnoreCase));
                    }
                    catch
                    {
                        matchesTrustedPath = false;
                    }
                }
            }

            if (!matchesTrustedPath)
            {
                savedRejected = true;
            }
            else if (Path.IsPathRooted(trimmedSaved) && File.Exists(trimmedSaved))
            {
                return new ShellProfileResolutionResult(
                    Resolved: true,
                    RequestedProfile: requestedProfile,
                    ResolvedProfile: requestedProfile,
                    ResolvedExecutable: Path.GetFullPath(trimmedSaved),
                    FallbackReason: null,
                    SavedExecutableRejected: false);
            }
        }

        if (requestedProfile == TerminalShellProfile.Cmd)
        {
            return new ShellProfileResolutionResult(true, requestedProfile, TerminalShellProfile.Cmd, trustedCanonical ?? "cmd.exe", null, savedRejected);
        }

        if (requestedProfile == TerminalShellProfile.WindowsPowerShell)
        {
            return new ShellProfileResolutionResult(true, requestedProfile, TerminalShellProfile.WindowsPowerShell, trustedCanonical ?? "powershell.exe", null, savedRejected);
        }

        // PowerShell 7
        string resolvedPwsh = ShellSessionStateEvaluator.ResolveScoopShimExecutable(config.PwshExecutable);
        if (!string.IsNullOrWhiteSpace(resolvedPwsh) && File.Exists(resolvedPwsh))
        {
            return new ShellProfileResolutionResult(true, requestedProfile, TerminalShellProfile.PowerShell, resolvedPwsh, null, savedRejected);
        }

        string? pwshOnPath = ProcessRunner.FindExecutableOnPath("pwsh.exe");
        if (!string.IsNullOrWhiteSpace(pwshOnPath) && File.Exists(pwshOnPath))
        {
            return new ShellProfileResolutionResult(true, requestedProfile, TerminalShellProfile.PowerShell, pwshOnPath, null, savedRejected);
        }

        if (allowSilentFallback)
        {
            return new ShellProfileResolutionResult(
                Resolved: true,
                RequestedProfile: requestedProfile,
                ResolvedProfile: TerminalShellProfile.WindowsPowerShell,
                ResolvedExecutable: "powershell.exe",
                FallbackReason: "PowerShell 7 (pwsh.exe) was not found; fell back to Windows PowerShell.",
                SavedExecutableRejected: savedRejected);
        }

        return new ShellProfileResolutionResult(
            Resolved: false,
            RequestedProfile: requestedProfile,
            ResolvedProfile: requestedProfile,
            ResolvedExecutable: null,
            FallbackReason: savedRejected
                ? "Saved shell executable is not a supported profile binary and PowerShell 7 (pwsh.exe) is unavailable."
                : "PowerShell 7 (pwsh.exe) is not installed or could not be found.",
            SavedExecutableRejected: savedRejected);
    }

    public static bool IsCommandOnPath(string commandName, string? pathEnv)
    {
        if (string.IsNullOrWhiteSpace(commandName) || string.IsNullOrWhiteSpace(pathEnv))
            return false;

        string[] exts = [".exe", ".cmd", ".bat", ".com", ".ps1"];
        foreach (string rawDir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            foreach (string ext in exts)
            {
                string candidate = Path.Combine(dir, commandName + ext);
                if (File.Exists(candidate))
                    return true;
            }
        }

        return false;
    }

    public static SessionShimPlan PlanSessionShims(string? cliExe, string? existingPath, bool enableShortWcAlias)
    {
        if (string.IsNullOrWhiteSpace(cliExe))
            return new SessionShimPlan(false, false, false, "CLI executable unavailable", "CLI executable unavailable");

        bool wctlExists = IsCommandOnPath("wctl", existingPath);
        bool createWctl = !wctlExists;
        string? wctlSkipped = wctlExists ? "Skipped session 'wctl' shim to avoid shadowing existing command on PATH." : null;

        bool createWc = false;
        string? wcSkipped = null;
        if (!enableShortWcAlias)
        {
            wcSkipped = "Opt-in short alias 'wc' is disabled by default.";
        }
        else if (IsCommandOnPath("wc", existingPath))
        {
            wcSkipped = "Skipped opt-in 'wc' shim to avoid shadowing existing command on PATH.";
        }
        else
        {
            createWc = true;
        }

        return new SessionShimPlan(
            CreateWorkctlShim: true,
            CreateWctlShim: createWctl,
            CreateWcShim: createWc,
            WctlSkippedReason: wctlSkipped,
            WcSkippedReason: wcSkipped);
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
        bool allowSilentFallback = true)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("ConPtyTerminalSession requires Windows 10 1809+.");

        string cwd = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : (Directory.Exists(config.WorkspaceRoot) ? config.WorkspaceRoot : Environment.CurrentDirectory);

        ShellProfileResolutionResult resolved = TryResolveShellProfile(profile, config, savedShellExecutable, allowSilentFallback);
        if (!resolved.Resolved || string.IsNullOrWhiteSpace(resolved.ResolvedExecutable))
            throw new InvalidOperationException(resolved.FallbackReason ?? $"Shell profile '{profile}' could not be resolved.");

        var session = new ConPtyTerminalSession(resolved.ResolvedProfile, resolved.ResolvedExecutable, cwd, cols, rows);
        if (onOutput is not null)
            session.OutputReceived += onOutput;
        session.StartInternal(resolved.ResolvedProfile, resolved.ResolvedExecutable, workctlCliExecutable, enableShellIntegration, enableShortWcAlias);
        return session;
    }

    private void StartInternal(
        TerminalShellProfile profile,
        string exe,
        string? workctlCliExecutable,
        bool enableShellIntegration,
        bool enableShortWcAlias)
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

        // Prepare session-scoped workctl shim + optional OSC 133 init script (never touches global PATH or user profiles).
        string? cliExe = ResolveWorkctlCliExecutable(workctlCliExecutable);
        string? envBlock = BuildSessionEnvironmentBlock(cliExe, enableShellIntegration && profile != TerminalShellProfile.Cmd, enableShortWcAlias, out _sessionShimDir, out string? initScriptPath);

        string commandLine;
        if (profile == TerminalShellProfile.Cmd)
        {
            commandLine = "cmd.exe";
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

            if (!CreateProcessW(
                null,
                commandLine,
                nint.Zero,
                nint.Zero,
                false,
                flags,
                envPtr,
                InitialWorkingDirectory,
                ref siEx,
                out PROCESS_INFORMATION pi))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW failed for '{commandLine}'.");
            }

            _hProcess = pi.hProcess;
            _hThread = pi.hThread;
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
            if (_hProcess != nint.Zero)
            {
                WaitForSingleObject(_hProcess, 1000);
                if (GetExitCodeProcess(_hProcess, out uint code))
                    _exitCode = unchecked((int)code);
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
        if (_hProcess == nint.Zero)
            return true;
        uint res = WaitForSingleObject(_hProcess, (uint)Math.Max(0, timeoutMs));
        if (res == WaitObject0)
        {
            if (GetExitCodeProcess(_hProcess, out uint code))
                _exitCode = unchecked((int)code);
            _exited = true;
            return true;
        }
        return false;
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

        try { _readCts.Cancel(); } catch { }

        if (hPcToClose != nint.Zero)
        {
            ClosePseudoConsole(hPcToClose);
        }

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

        if (_hProcess != nint.Zero)
        {
            if (WaitForSingleObject(_hProcess, 500) != WaitObject0)
            {
                try
                {
                    using Process p = Process.GetProcessById(ProcessId);
                    p.Kill(entireProcessTree: true);
                }
                catch
                {
                    TerminateProcess(_hProcess, 1);
                }
            }
            CloseHandle(_hProcess);
            _hProcess = nint.Zero;
        }

        if (_hThread != nint.Zero)
        {
            CloseHandle(_hThread);
            _hThread = nint.Zero;
        }

        if (!string.IsNullOrWhiteSpace(_sessionShimDir))
        {
            try { Directory.Delete(_sessionShimDir, recursive: true); } catch { }
            _sessionShimDir = null;
        }

        _readCts.Dispose();
    }

    private static string? ResolveWorkctlCliExecutable(string? explicitPath)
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
        out string? shimDir,
        out string? initScriptPath)
    {
        shimDir = null;
        initScriptPath = null;

        try
        {
            var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
            {
                if (de.Key is string k && de.Value is string v)
                    env[k] = v;
            }

            string existingPath = env.TryGetValue("PATH", out string? p) ? p : string.Empty;
            SessionShimPlan shimPlan = PlanSessionShims(cliExe, existingPath, enableShortWcAlias);

            bool needTempDir = shimPlan.CreateWorkctlShim || createPsShellIntegrationScript;
            if (needTempDir)
            {
                string dir = Path.Combine(Path.GetTempPath(), $"workctl-term-shim-{Environment.ProcessId}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(dir);
                shimDir = dir;

                if (shimPlan.CreateWorkctlShim && !string.IsNullOrWhiteSpace(cliExe))
                {
                    string shimBody = $"@echo off\r\n\"{cliExe}\" %*\r\n";
                    File.WriteAllText(Path.Combine(dir, "workctl.cmd"), shimBody, new UTF8Encoding(false));
                    if (shimPlan.CreateWctlShim)
                        File.WriteAllText(Path.Combine(dir, "wctl.cmd"), shimBody, new UTF8Encoding(false));
                    if (shimPlan.CreateWcShim)
                        File.WriteAllText(Path.Combine(dir, "wc.cmd"), shimBody, new UTF8Encoding(false));
                }

                if (createPsShellIntegrationScript)
                {
                    string psInit = Path.Combine(dir, "workctl-init.ps1");
                    // Session-scoped OSC 133 + OSC 9;9 prompt wrapper; never touches user's global PowerShell profile.
                    const string initScript = """
                        try {
                            [Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
                            [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
                            $script:__workctlOrigPrompt = $function:prompt
                            function global:prompt {
                                $ec = if ($global:LASTEXITCODE -is [int]) { $global:LASTEXITCODE } elseif ($?) { 0 } else { 1 }
                                $esc = [char]27
                                $bel = [char]7
                                $cwd = (Get-Location).ProviderPath
                                [Console]::Write("$esc]133;D;$ec$bel$esc]9;9;$cwd$bel$esc]133;A$bel")
                                $out = if ($null -ne $script:__workctlOrigPrompt) { & $script:__workctlOrigPrompt } else { "PS $cwd> " }
                                return "$out$esc]133;B$bel"
                            }
                            if (Get-Module -Name PSReadLine -ErrorAction SilentlyContinue) {
                                Set-PSReadLineKeyHandler -Key Enter -ScriptBlock {
                                    $esc = [char]27
                                    $bel = [char]7
                                    [Console]::Write("$esc]133;C$bel")
                                    [Microsoft.PowerShell.PSConsoleReadLine]::AcceptLine()
                                }
                            }
                        } catch { }
                        """;
                    File.WriteAllText(psInit, initScript, new UTF8Encoding(false));
                    initScriptPath = psInit;
                }
            }

            if (!string.IsNullOrWhiteSpace(shimDir))
            {
                env["PATH"] = string.IsNullOrEmpty(existingPath) ? shimDir : $"{shimDir};{existingPath}";
            }

            env["WORKCTL_TERMINAL"] = "1";
            env["TERM"] = "xterm-256color";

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
