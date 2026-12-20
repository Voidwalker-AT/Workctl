using System.Text;
using WorkCtlNext.Core;

namespace WorkCtlNext.Workspaces;

public enum EditorLaunchStatus
{
    PaneCreated,
    EditorLaunching,
    EditorProcessStarted,
    EditorReady,
    EditorUnavailable,
    EditorLaunchFailed
}

public sealed record NeovimLaunchPlan(
    bool Ready,
    string? ExecutablePath,
    string? WorkingDirectory,
    string? TargetFilePath,
    string? WorkCtlInitLuaPath,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    string? ErrorMessage = null);

/// <summary>
/// Safe Level-A Neovim discovery, path validation, and structured Win32 launch-plan builder.
/// Resolves the actual nvim.exe executable (preferring the real Scoop app binary over the shim
/// for direct process ownership), enforces exact absolute path validation with '--' flag termination,
/// supports spaces and Unicode paths, and isolates WorkCtl's lightweight Neovim config via
/// NVIM_APPNAME=workctl so personal Neovim configuration remains untouched.
/// </summary>
public static class NeovimEditorService
{
    public const string IsolatedAppName = "workctl";

    public static string? ResolveNeovimExecutable()
    {
        // Prefer actual Scoop binary over shim so ConPTY ProcessId is directly nvim.exe
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string actualScoop = Path.Combine(userProfile, "scoop", "apps", "neovim", "current", "bin", "nvim.exe");
            if (File.Exists(actualScoop))
                return actualScoop;
        }

        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(pf))
        {
            string pfNvim = Path.Combine(pf, "Neovim", "bin", "nvim.exe");
            if (File.Exists(pfNvim))
                return pfNvim;
        }

        string? onPath = ProcessRunner.FindExecutableOnPath("nvim.exe");
        if (!string.IsNullOrWhiteSpace(onPath) && File.Exists(onPath))
            return onPath;

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string shim = Path.Combine(userProfile, "scoop", "shims", "nvim.exe");
            if (File.Exists(shim))
                return shim;
        }

        return null;
    }

    public static string? ResolveWorkCtlInitLuaPath()
    {
        // Strictly resolve from the trusted application-owned packaged resource directory.
        // Never search Environment.CurrentDirectory or arbitrary user project directories.
        if (string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
            return null;

        string packaged = Path.Combine(AppContext.BaseDirectory, "editor", "neovim", "init.lua");
        return File.Exists(packaged) ? Path.GetFullPath(packaged) : null;
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static bool ContainsReservedDeviceSegment(string path)
    {
        string[] segments = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            string baseName = Path.GetFileNameWithoutExtension(seg);
            if (ReservedDeviceNames.Contains(seg) || ReservedDeviceNames.Contains(baseName))
                return true;
        }
        return false;
    }

    public static bool TryValidateWorkingDirectory(string? candidateDir, out string normalizedDir, out string? error)
    {
        normalizedDir = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(candidateDir))
        {
            error = "Working directory is empty.";
            return false;
        }

        string trimmed = candidateDir.Trim();
        if (trimmed.Any(c => c == '\0' || char.IsControl(c)))
        {
            error = "Working directory contains control characters.";
            return false;
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "UNC and Windows device namespace paths are blocked for editor working directories.";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            error = "Editor working directory must be a fully qualified local path.";
            return false;
        }

        if (ContainsReservedDeviceSegment(trimmed))
        {
            error = "Reserved Windows device names are blocked for editor working directories.";
            return false;
        }

        try
        {
            normalizedDir = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            error = $"Invalid working directory path: {ex.Message}";
            return false;
        }

        if (!Directory.Exists(normalizedDir))
        {
            error = $"Editor working directory does not exist: '{normalizedDir}'.";
            return false;
        }

        return true;
    }

    public static bool TryValidateEditorTargetPath(string? candidatePath, out string normalizedPath, out string? error)
    {
        normalizedPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            error = "Target path is empty.";
            return false;
        }

        string trimmed = candidatePath.Trim();
        if (trimmed.Any(c => c == '\0' || char.IsControl(c)))
        {
            error = "Target path contains control characters.";
            return false;
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "UNC and Windows device namespace paths are blocked for editor targets.";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            error = "Editor target path must be an exact fully qualified absolute path.";
            return false;
        }

        if (ContainsReservedDeviceSegment(trimmed))
        {
            error = "Reserved Windows device names are blocked for editor targets.";
            return false;
        }

        try
        {
            normalizedPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            error = $"Invalid target path: {ex.Message}";
            return false;
        }

        return true;
    }

    public static NeovimLaunchPlan BuildLaunchPlan(
        string? workingDirectory,
        string? targetFilePath = null,
        bool useWorkCtlConfig = true,
        string? explicitNeovimExecutable = null,
        string? explicitInitLuaPath = null,
        IReadOnlyDictionary<string, string>? extraEnvironmentVariables = null,
        int? targetLineNumber = null)
    {
        string? exe;
        if (!string.IsNullOrWhiteSpace(explicitNeovimExecutable))
        {
            if (!File.Exists(explicitNeovimExecutable))
            {
                return new NeovimLaunchPlan(
                    false, null, null, null, null, [], new Dictionary<string, string>(),
                    $"Explicit Neovim executable was not found: {explicitNeovimExecutable}");
            }
            exe = explicitNeovimExecutable;
        }
        else
        {
            exe = ResolveNeovimExecutable();
        }
        if (string.IsNullOrWhiteSpace(exe))
        {
            return new NeovimLaunchPlan(
                false, null, null, null, null, [], new Dictionary<string, string>(),
                "Neovim (nvim.exe) was not found. Install Neovim or add it to PATH.");
        }

        string? validatedFile = null;
        if (!string.IsNullOrWhiteSpace(targetFilePath))
        {
            if (!TryValidateEditorTargetPath(targetFilePath, out string normFile, out string? pathErr))
            {
                return new NeovimLaunchPlan(false, exe, null, null, null, [], new Dictionary<string, string>(), pathErr);
            }
            validatedFile = normFile;
        }

        string cwd;
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            if (!TryValidateWorkingDirectory(workingDirectory, out string normDir, out string? dirErr))
            {
                return new NeovimLaunchPlan(false, exe, null, null, null, [], new Dictionary<string, string>(), dirErr);
            }
            cwd = normDir;
        }
        else if (validatedFile is not null)
        {
            string? parent = Directory.Exists(validatedFile) ? validatedFile : Path.GetDirectoryName(validatedFile);
            cwd = !string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent)
                ? parent
                : Environment.CurrentDirectory;
        }
        else
        {
            cwd = Environment.CurrentDirectory;
        }

        var args = new List<string>();
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string? initLua = null;
        if (useWorkCtlConfig)
        {
            if (!string.IsNullOrWhiteSpace(explicitInitLuaPath))
            {
                if (!File.Exists(explicitInitLuaPath))
                {
                    return new NeovimLaunchPlan(
                        false, exe, cwd, validatedFile, null, [], new Dictionary<string, string>(),
                        $"Trusted WorkCtl Neovim configuration is unavailable (missing explicit init.lua: {explicitInitLuaPath}).");
                }
                initLua = Path.GetFullPath(explicitInitLuaPath);
            }
            else
            {
                initLua = ResolveWorkCtlInitLuaPath();
            }
            if (string.IsNullOrWhiteSpace(initLua))
            {
                return new NeovimLaunchPlan(
                    false, exe, cwd, validatedFile, null, [], new Dictionary<string, string>(),
                    "Trusted WorkCtl Neovim configuration is unavailable (missing packaged editor/neovim/init.lua).");
            }
            env["NVIM_APPNAME"] = IsolatedAppName;
            args.Add("-u");
            args.Add(initLua);
        }

        if (validatedFile is not null)
        {
            if (targetLineNumber is > 0)
            {
                args.Add($"+{targetLineNumber.Value}");
            }
            // '--' prevents filenames starting with '-' from being parsed as Neovim options.
            args.Add("--");
            args.Add(validatedFile);
        }

        if (extraEnvironmentVariables is not null)
        {
            foreach (KeyValuePair<string, string> kv in extraEnvironmentVariables)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    env[kv.Key] = kv.Value ?? string.Empty;
            }
        }

        return new NeovimLaunchPlan(
            Ready: true,
            ExecutablePath: exe,
            WorkingDirectory: cwd,
            TargetFilePath: validatedFile,
            WorkCtlInitLuaPath: initLua,
            Arguments: args,
            EnvironmentVariables: env);
    }

    /// <summary>
    /// Formats an executable and structured argument list into a Win32 CreateProcessW command line
    /// following standard Windows CommandLineToArgvW escaping rules (handles spaces, quotes, backslashes, Unicode).
    /// </summary>
    public static string BuildWin32CommandLine(string executablePath, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        sb.Append(QuoteWin32Arg(executablePath));
        foreach (string arg in arguments)
        {
            sb.Append(' ');
            sb.Append(QuoteWin32Arg(arg));
        }
        return sb.ToString();
    }

    public static string QuoteWin32Arg(string arg)
    {
        if (string.IsNullOrEmpty(arg))
            return "\"\"";

        bool needsQuotes = arg.Any(c => char.IsWhiteSpace(c) || c == '"');
        if (!needsQuotes)
            return arg;

        var sb = new StringBuilder(arg.Length + 4);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}


public enum EditorBufferState
{
    Clean = 0,
    Modified = 1,
    Unknown = 2
}

public enum EditorNavigationDecisionKind
{
    ReuseExistingCleanPane = 0,
    OfferExplicitAlternativeForDirtyBuffer = 1,
    LaunchNewEditorPane = 2,
    RejectedSensitiveOrInvalid = 3,
    RejectedMissingLine = 4,
    OfferExplicitAlternativeForUnknownBuffer = 5
}

public sealed record ExistingEditorPaneState(
    string PaneId,
    string? OpenFilePath,
    string? ProjectRoot,
    bool HasUnsavedChanges,
    EditorBufferState? BufferState = null)
{
    public EditorBufferState EffectiveBufferState =>
        BufferState ?? (HasUnsavedChanges ? EditorBufferState.Modified : EditorBufferState.Unknown);
}

public sealed record EditorCloseDecision(
    bool RequiresConfirmation,
    int ProtectedEditorCount,
    int ModifiedEditorCount,
    int UnknownStateEditorCount,
    string? Reason);

public static class EditorCloseSafeguard
{
    /// <summary>
    /// Evaluates whether closing an editor pane, workspace, or window requires confirmation.
    /// Unknown Neovim buffer state is treated fail-closed as potentially modified and remains
    /// protected whenever confirmCloseActiveEditor is enabled, even if confirmCloseRunningTab is false.
    /// </summary>
    public static EditorCloseDecision EvaluateClose(
        IReadOnlyList<ExistingEditorPaneState>? openEditors,
        bool confirmCloseActiveEditor,
        bool confirmCloseRunningTab)
    {
        _ = confirmCloseRunningTab; // Editor protection is independent of generic running-tab confirmation.
        if (openEditors is null || openEditors.Count == 0)
            return new EditorCloseDecision(false, 0, 0, 0, null);

        int modified = 0;
        int unknown = 0;
        foreach (ExistingEditorPaneState ed in openEditors)
        {
            if (ed.EffectiveBufferState == EditorBufferState.Modified) modified++;
            else if (ed.EffectiveBufferState == EditorBufferState.Unknown) unknown++;
        }

        if (!confirmCloseActiveEditor)
            return new EditorCloseDecision(false, 0, modified, unknown, null);

        string reason = modified > 0 && unknown > 0
            ? $"{modified} editor(s) have unsaved changes and {unknown} editor(s) have unknown buffer state."
            : modified > 0
                ? $"{modified} editor(s) have unsaved changes."
                : unknown > 0
                    ? $"{unknown} active Neovim editor(s) have unknown buffer state (cannot be verified without RPC)."
                    : $"{openEditors.Count} active Neovim editor(s) are open.";

        return new EditorCloseDecision(true, openEditors.Count, modified, unknown, reason);
    }
}

public sealed record EditorNavigationPlan(
    EditorNavigationDecisionKind Decision,
    string? TargetPaneId,
    string? NormalizedFilePath,
    int? TargetLine,
    int? TargetColumn,
    string? ReturnFocusPaneId,
    bool PreservesTerminalSession,
    bool PreservesPendingInput,
    IReadOnlyList<string> LaunchArguments,
    string? Message);

public static class EditorFailureNavigator
{
    /// <summary>
    /// Plans exact failure location navigation into native Neovim without discarding dirty buffers,
    /// without injecting unsafe editor commands, and without recreating ConPTY or restarting Neovim.
    /// </summary>
    public static EditorNavigationPlan PlanNavigation(
        string? filePath,
        int? line,
        int? column,
        string? projectRoot,
        IReadOnlyList<ExistingEditorPaneState>? existingPanes,
        string? returnFocusPaneId,
        bool originatedFromAi = false)
    {
        string? err = null;
        if (string.IsNullOrWhiteSpace(filePath) ||
            !NeovimEditorService.TryValidateEditorTargetPath(filePath, out string normalizedPath, out err))
        {
            return new EditorNavigationPlan(
                EditorNavigationDecisionKind.RejectedSensitiveOrInvalid,
                null, null, line, column, returnFocusPaneId,
                PreservesTerminalSession: true, PreservesPendingInput: true,
                LaunchArguments: [], Message: err ?? "Invalid diagnostic file path.");
        }

        if (originatedFromAi && WorkCtlNext.Intelligence.VerifiedActionAuthorizer.IsSensitiveOrOutsideProject(normalizedPath, projectRoot))
        {
            return new EditorNavigationPlan(
                EditorNavigationDecisionKind.RejectedSensitiveOrInvalid,
                null, null, line, column, returnFocusPaneId,
                PreservesTerminalSession: true, PreservesPendingInput: true,
                LaunchArguments: [], Message: "AI-originated navigation to sensitive or out-of-project path is blocked.");
        }

        if (!line.HasValue || line.Value <= 0)
        {
            return new EditorNavigationPlan(
                EditorNavigationDecisionKind.RejectedMissingLine,
                null, Path.GetFullPath(normalizedPath), null, null, returnFocusPaneId,
                PreservesTerminalSession: true, PreservesPendingInput: true,
                LaunchArguments: [], Message: "Exact source line is unknown; use Open file instead of exact failure navigation.");
        }
        int safeLine = line.Value;
        int? safeCol = column.HasValue && column.Value > 0 ? column.Value : null;
        string canonicalTarget = Path.GetFullPath(normalizedPath);

        if (existingPanes is not null)
        {
            foreach (var pane in existingPanes)
            {
                if (string.IsNullOrWhiteSpace(pane.OpenFilePath)) continue;
                string paneCanonical;
                try { paneCanonical = Path.GetFullPath(pane.OpenFilePath); }
                catch { continue; }

                if (string.Equals(paneCanonical, canonicalTarget, StringComparison.OrdinalIgnoreCase))
                {
                    if (pane.EffectiveBufferState == EditorBufferState.Modified)
                    {
                        return new EditorNavigationPlan(
                            EditorNavigationDecisionKind.OfferExplicitAlternativeForDirtyBuffer,
                            pane.PaneId, canonicalTarget, safeLine, safeCol, returnFocusPaneId,
                            PreservesTerminalSession: true, PreservesPendingInput: true,
                            LaunchArguments: [],
                            Message: "Existing editor buffer has unsaved changes; save or open in a separate read-only view instead of replacing the buffer.");
                    }

                    if (pane.EffectiveBufferState == EditorBufferState.Unknown)
                    {
                        return new EditorNavigationPlan(
                            EditorNavigationDecisionKind.OfferExplicitAlternativeForUnknownBuffer,
                            pane.PaneId, canonicalTarget, safeLine, safeCol, returnFocusPaneId,
                            PreservesTerminalSession: true, PreservesPendingInput: true,
                            LaunchArguments: [],
                            Message: "Existing editor buffer state is unknown (cannot be verified without RPC); existing editor session preserved. Save in Neovim or open a separate view instead of replacing it.");
                    }

                    return new EditorNavigationPlan(
                        EditorNavigationDecisionKind.ReuseExistingCleanPane,
                        pane.PaneId, canonicalTarget, safeLine, safeCol, returnFocusPaneId,
                        PreservesTerminalSession: true, PreservesPendingInput: true,
                        LaunchArguments: [],
                        Message: $"Reuse existing clean editor pane {pane.PaneId} at line {safeLine}, column {safeCol}.");
                }
            }
        }

        // Launch new Neovim editor pane with exact +call cursor(line,col) argument (no shell injection, pure Win32 arg vector)
        string jumpArg = safeCol.HasValue ? $"+call cursor({safeLine},{safeCol.Value})" : $"+{safeLine}";
        var args = new List<string> { jumpArg, "--", canonicalTarget };
        return new EditorNavigationPlan(
            EditorNavigationDecisionKind.LaunchNewEditorPane,
            null, canonicalTarget, safeLine, safeCol, returnFocusPaneId,
            PreservesTerminalSession: true, PreservesPendingInput: true,
            LaunchArguments: args,
            Message: $"Open {Path.GetFileName(canonicalTarget)} at line {safeLine}, column {safeCol} in native Neovim.");
    }
}
