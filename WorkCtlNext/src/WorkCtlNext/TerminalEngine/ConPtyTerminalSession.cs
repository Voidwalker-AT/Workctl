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
    /// Evaluates whether a suggested command can be safely inserted (WITHOUT pressing Enter)
    /// into the active terminal session. Fails closed when the shell is busy, in alternate-screen,
    /// has an active foreground child, or prompt readiness is not verified (e.g., Read-Host or CMD).
    /// Rejects multi-line / control-character payloads so insertion can never smuggle Enter.
    /// </summary>
    public static CommandInsertionDecision EvaluateCommandInsertion(
        string? command,
        ShellPromptState promptState,
        bool isAlternateScreen,
        bool hasActiveChildProcess,
        bool sessionExited)
    {
        if (string.IsNullOrWhiteSpace(command))
            return new CommandInsertionDecision(false, null, "No command to insert.", "NONE");

        if (command.Any(c =>
                char.IsControl(c) ||
                c is '\r' or '\n' or '\u2028' or '\u2029' ||
                System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            return new CommandInsertionDecision(false, null, "Blocked insertion: command contains newlines, control, or Unicode format/BiDi characters.", "COPY");

        if (sessionExited)
            return new CommandInsertionDecision(false, null, "Blocked insertion: shell session has exited.", "COPY");

        if (isAlternateScreen || promptState == ShellPromptState.AlternateScreen)
            return new CommandInsertionDecision(false, null, "Blocked insertion: alternate-screen interactive app is active. Use Copy Command.", "COPY");

        if (hasActiveChildProcess)
            return new CommandInsertionDecision(false, null, "Blocked insertion: foreground child process is active. Use Copy Command.", "COPY");

        if (promptState == ShellPromptState.CommandRunning)
            return new CommandInsertionDecision(false, null, "Blocked insertion: shell command is currently running (including in-process prompts like Read-Host). Use Copy Command.", "COPY");

        if (promptState == ShellPromptState.Unknown)
            return new CommandInsertionDecision(false, null, "Blocked insertion: shell prompt readiness is unverified (no OSC 133 marker). Use Copy Command.", "COPY");

        return new CommandInsertionDecision(
            CanInsert: true,
            SanitizedCommand: command.Trim(),
            Reason: "Prompt verified idle (OSC 133); safe to insert without pressing Enter.",
            FallbackAction: "INSERT_OR_COPY");
    }

    /// <summary>
    /// Validates a target directory and shell foreground state before constructing a shell-specific
    /// directory navigation command. Fails closed (returns false, command = null) on any unsafe path,
    /// control character, expansion risk, or active non-shell foreground program.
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

        // PowerShell single-quoted string treats $, &, ;, |, (), `, and % literally; only ' is doubled.
        command = $"Set-Location -LiteralPath '{normalized.Replace("'", "''", StringComparison.Ordinal)}'";
        return true;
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

    public static ConPtyTerminalSession Start(
        TerminalShellProfile profile,
        WorkctlPathsConfig config,
        string? workingDirectory = null,
        short cols = 120,
        short rows = 32,
        string? workctlCliExecutable = null,
        Action<string>? onOutput = null,
        bool enableShellIntegration = false)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("ConPtyTerminalSession requires Windows 10 1809+.");

        string cwd = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : (Directory.Exists(config.WorkspaceRoot) ? config.WorkspaceRoot : Environment.CurrentDirectory);

        string exe;
        if (profile == TerminalShellProfile.Cmd)
        {
            exe = "cmd.exe";
        }
        else if (profile == TerminalShellProfile.WindowsPowerShell)
        {
            exe = "powershell.exe";
        }
        else
        {
            exe = !string.IsNullOrWhiteSpace(config.PwshExecutable) && File.Exists(config.PwshExecutable)
                ? config.PwshExecutable
                : "powershell.exe";
        }

        var session = new ConPtyTerminalSession(profile, exe, cwd, cols, rows);
        if (onOutput is not null)
            session.OutputReceived += onOutput;
        session.StartInternal(profile, exe, workctlCliExecutable, enableShellIntegration);
        return session;
    }

    private void StartInternal(
        TerminalShellProfile profile,
        string exe,
        string? workctlCliExecutable,
        bool enableShellIntegration)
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
        string? envBlock = BuildSessionEnvironmentBlock(cliExe, enableShellIntegration && profile != TerminalShellProfile.Cmd, out _sessionShimDir, out string? initScriptPath);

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
        if (_disposed || _hPc == nint.Zero)
            return false;
        short safeCols = Math.Max((short)20, cols);
        short safeRows = Math.Max((short)5, rows);
        Columns = safeCols;
        Rows = safeRows;
        return ResizePseudoConsole(_hPc, new COORD { X = safeCols, Y = safeRows }) == 0;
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
        if (_disposed) return;
        _disposed = true;

        try { _readCts.Cancel(); } catch { }

        if (_hPc != nint.Zero)
        {
            ClosePseudoConsole(_hPc);
            _hPc = nint.Zero;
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
        out string? shimDir,
        out string? initScriptPath)
    {
        shimDir = null;
        initScriptPath = null;

        try
        {
            bool needTempDir = !string.IsNullOrWhiteSpace(cliExe) || createPsShellIntegrationScript;
            if (needTempDir)
            {
                string dir = Path.Combine(Path.GetTempPath(), $"workctl-term-shim-{Environment.ProcessId}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(dir);
                shimDir = dir;

                if (!string.IsNullOrWhiteSpace(cliExe))
                {
                    string cmdPath = Path.Combine(dir, "workctl.cmd");
                    File.WriteAllText(cmdPath, $"@echo off\r\n\"{cliExe}\" %*\r\n", new UTF8Encoding(false));
                }

                if (createPsShellIntegrationScript)
                {
                    string psInit = Path.Combine(dir, "workctl-init.ps1");
                    // Session-scoped OSC 133 + OSC 9;9 prompt wrapper; never touches user's global PowerShell profile.
                    const string initScript = """
                        try {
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

            var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
            {
                if (de.Key is string k && de.Value is string v)
                    env[k] = v;
            }

            if (!string.IsNullOrWhiteSpace(shimDir))
            {
                string existingPath = env.TryGetValue("PATH", out string? p) ? p : string.Empty;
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
