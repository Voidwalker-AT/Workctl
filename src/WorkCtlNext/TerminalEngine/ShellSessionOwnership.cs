using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtlNext.TerminalEngine;

public enum ShellSessionStateKind
{
    Unknown,
    IdleReady,
    EditingInput,
    RunningCommand,
    BusyWithChildProcess,
    AlternateScreen,
    Exited
}

public sealed record ShellProcessOwnershipResolution(
    int LauncherPid,
    long LauncherCreationTimeUtcTicks,
    int InteractiveShellPid,
    long InteractiveShellCreationTimeUtcTicks,
    bool UnwrappedFromLauncher,
    bool ShellProcessAlive,
    IReadOnlyList<ProcessEntrySnapshot> ActiveChildProcesses,
    IReadOnlyList<ProcessEntrySnapshot> IgnoredInfrastructureProcesses);

public sealed record ShellSessionEvaluation(
    ShellSessionStateKind State,
    ShellProcessOwnershipResolution ProcessOwnership,
    bool ShouldConfirmTabClose,
    string StatusTag,
    string DiagnosticSummary,
    ShellReadinessSnapshot ReadinessSnapshot);

/// <summary>
/// Single authoritative evaluator for shell process ownership and session busy/idle state.
/// Shared across Tab Close confirmation, CD in Shell, Assistant/Guide/Packages insertion,
/// and diagnostics so shim launchers (e.g. Scoop .shim) and ConPTY host processes are never
/// misclassified as active user workloads.
/// </summary>
public static class ShellSessionStateEvaluator
{
    private static readonly HashSet<string> InfrastructureProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "conhost",
        "OpenConsole"
    };

    /// <summary>
    /// Resolves a Scoop shim executable (e.g. C:\Users\...\scoop\shims\pwsh.exe) to its
    /// canonical target executable when a sibling .shim sidecar defines a valid existing path
    /// without custom args. Returns the original path unchanged if not a shim or if args exist.
    /// </summary>
    public static string ResolveScoopShimExecutable(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return executablePath;

        string trimmed = executablePath.Trim();
        try
        {
            if (!File.Exists(trimmed))
                return trimmed;

            string? dir = Path.GetDirectoryName(trimmed);
            string stem = Path.GetFileNameWithoutExtension(trimmed);
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem))
                return trimmed;

            string shimFile = Path.Combine(dir, stem + ".shim");
            if (!File.Exists(shimFile))
                return trimmed;

            string? targetPath = null;
            string? customArgs = null;
            foreach (string rawLine in File.ReadLines(shimFile))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                    continue;

                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;

                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim().Trim('"');

                if (string.Equals(key, "path", StringComparison.OrdinalIgnoreCase))
                    targetPath = val;
                else if (string.Equals(key, "args", StringComparison.OrdinalIgnoreCase))
                    customArgs = val;
            }

            if (!string.IsNullOrWhiteSpace(customArgs))
                return trimmed;

            if (!string.IsNullOrWhiteSpace(targetPath))
            {
                string resolved = Path.IsPathRooted(targetPath)
                    ? targetPath
                    : Path.GetFullPath(Path.Combine(dir, targetPath));
                if (File.Exists(resolved))
                    return Path.GetFullPath(resolved);
            }
        }
        catch
        {
            // Fall back safely to the original executable path on any I/O error.
        }

        return trimmed;
    }

    public static bool IsShimLauncherPath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;

        string normalized = executablePath.Replace('/', '\\');
        if (normalized.Contains(@"\shims\", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            string? dir = Path.GetDirectoryName(normalized);
            string stem = Path.GetFileNameWithoutExtension(normalized);
            if (!string.IsNullOrWhiteSpace(dir) && !string.IsNullOrWhiteSpace(stem))
            {
                if (File.Exists(Path.Combine(dir, stem + ".shim")))
                    return true;
            }
        }
        catch
        {
        }

        return false;
    }

    public static bool IsInfrastructureProcess(ProcessEntrySnapshot proc)
        => InfrastructureProcessNames.Contains(proc.Name);

    public static bool IsExpectedShellProcessName(string? processName, TerminalShellProfile profile)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        return profile switch
        {
            TerminalShellProfile.PowerShell => string.Equals(processName, "pwsh", StringComparison.OrdinalIgnoreCase)
                                               || string.Equals(processName, "powershell", StringComparison.OrdinalIgnoreCase),
            TerminalShellProfile.WindowsPowerShell => string.Equals(processName, "powershell", StringComparison.OrdinalIgnoreCase),
            TerminalShellProfile.Cmd => string.Equals(processName, "cmd", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    /// <summary>
    /// Resolves launcher vs interactive shell process identity and active child workloads
    /// from a process snapshot, verifying causal creation-time ordering and PID reuse protection.
    /// </summary>
    public static ShellProcessOwnershipResolution ResolveProcessOwnership(
        int launcherPid,
        long expectedLauncherCreationTimeUtcTicks,
        TerminalShellProfile profile,
        string? launchedExecutablePath,
        IReadOnlyList<ProcessEntrySnapshot> processSnapshot)
    {
        if (launcherPid <= 0 || processSnapshot is null || processSnapshot.Count == 0)
        {
            return new ShellProcessOwnershipResolution(
                LauncherPid: launcherPid,
                LauncherCreationTimeUtcTicks: expectedLauncherCreationTimeUtcTicks,
                InteractiveShellPid: launcherPid,
                InteractiveShellCreationTimeUtcTicks: expectedLauncherCreationTimeUtcTicks,
                UnwrappedFromLauncher: false,
                ShellProcessAlive: false,
                ActiveChildProcesses: Array.Empty<ProcessEntrySnapshot>(),
                IgnoredInfrastructureProcesses: Array.Empty<ProcessEntrySnapshot>());
        }

        ProcessEntrySnapshot? launcher = processSnapshot.FirstOrDefault(p => p.Pid == launcherPid);
        if (launcher is null)
        {
            return new ShellProcessOwnershipResolution(
                LauncherPid: launcherPid,
                LauncherCreationTimeUtcTicks: expectedLauncherCreationTimeUtcTicks,
                InteractiveShellPid: launcherPid,
                InteractiveShellCreationTimeUtcTicks: expectedLauncherCreationTimeUtcTicks,
                UnwrappedFromLauncher: false,
                ShellProcessAlive: false,
                ActiveChildProcesses: Array.Empty<ProcessEntrySnapshot>(),
                IgnoredInfrastructureProcesses: Array.Empty<ProcessEntrySnapshot>());
        }

        // PID reuse protection: if we recorded creation ticks and the live PID has different creation ticks,
        // the original shell process has exited and the OS reused its PID for an unrelated process.
        if (expectedLauncherCreationTimeUtcTicks > 0 &&
            launcher.CreationTimeUtcTicks > 0 &&
            launcher.CreationTimeUtcTicks != expectedLauncherCreationTimeUtcTicks)
        {
            return new ShellProcessOwnershipResolution(
                LauncherPid: launcherPid,
                LauncherCreationTimeUtcTicks: expectedLauncherCreationTimeUtcTicks,
                InteractiveShellPid: launcherPid,
                InteractiveShellCreationTimeUtcTicks: expectedLauncherCreationTimeUtcTicks,
                UnwrappedFromLauncher: false,
                ShellProcessAlive: false,
                ActiveChildProcesses: Array.Empty<ProcessEntrySnapshot>(),
                IgnoredInfrastructureProcesses: Array.Empty<ProcessEntrySnapshot>());
        }

        var ignored = new List<ProcessEntrySnapshot>();
        List<ProcessEntrySnapshot> launcherDirectChildren = GetVerifiedDirectChildren(launcher, processSnapshot);
        var launcherNonInfra = new List<ProcessEntrySnapshot>();
        foreach (ProcessEntrySnapshot child in launcherDirectChildren)
        {
            if (IsInfrastructureProcess(child))
                ignored.Add(child);
            else
                launcherNonInfra.Add(child);
        }

        // Unwrap shim/launcher process (e.g. Scoop shim pwsh.exe -> apps/pwsh/current/pwsh.exe)
        bool isShim = IsShimLauncherPath(launchedExecutablePath) || IsShimLauncherPath(launcher.ExecutablePath);
        if (isShim && launcherNonInfra.Count == 1 && IsExpectedShellProcessName(launcherNonInfra[0].Name, profile))
        {
            ProcessEntrySnapshot interactiveShell = launcherNonInfra[0];
            List<ProcessEntrySnapshot> shellDirectChildren = GetVerifiedDirectChildren(interactiveShell, processSnapshot);
            var activeChildren = new List<ProcessEntrySnapshot>();
            foreach (ProcessEntrySnapshot grandChild in shellDirectChildren)
            {
                if (IsInfrastructureProcess(grandChild))
                    ignored.Add(grandChild);
                else
                    activeChildren.Add(grandChild);
            }

            return new ShellProcessOwnershipResolution(
                LauncherPid: launcher.Pid,
                LauncherCreationTimeUtcTicks: launcher.CreationTimeUtcTicks,
                InteractiveShellPid: interactiveShell.Pid,
                InteractiveShellCreationTimeUtcTicks: interactiveShell.CreationTimeUtcTicks,
                UnwrappedFromLauncher: true,
                ShellProcessAlive: true,
                ActiveChildProcesses: activeChildren,
                IgnoredInfrastructureProcesses: ignored);
        }

        return new ShellProcessOwnershipResolution(
            LauncherPid: launcher.Pid,
            LauncherCreationTimeUtcTicks: launcher.CreationTimeUtcTicks,
            InteractiveShellPid: launcher.Pid,
            InteractiveShellCreationTimeUtcTicks: launcher.CreationTimeUtcTicks,
            UnwrappedFromLauncher: false,
            ShellProcessAlive: true,
            ActiveChildProcesses: launcherNonInfra,
            IgnoredInfrastructureProcesses: ignored);
    }

    public static ShellSessionEvaluation EvaluateSession(
        int tabId,
        int launcherPid,
        long launcherCreationTimeUtcTicks,
        TerminalShellProfile profile,
        string? launchedExecutablePath,
        string? workingDirectory,
        ShellPromptState promptState,
        bool isAlternateScreen,
        bool sessionExited,
        bool hasPartiallyTypedInput,
        bool isMultilinePrompt,
        IReadOnlyList<ProcessEntrySnapshot> processSnapshot)
    {
        ShellProcessOwnershipResolution ownership = sessionExited
            ? new ShellProcessOwnershipResolution(
                LauncherPid: launcherPid,
                LauncherCreationTimeUtcTicks: launcherCreationTimeUtcTicks,
                InteractiveShellPid: launcherPid,
                InteractiveShellCreationTimeUtcTicks: launcherCreationTimeUtcTicks,
                UnwrappedFromLauncher: false,
                ShellProcessAlive: false,
                ActiveChildProcesses: Array.Empty<ProcessEntrySnapshot>(),
                IgnoredInfrastructureProcesses: Array.Empty<ProcessEntrySnapshot>())
            : ResolveProcessOwnership(launcherPid, launcherCreationTimeUtcTicks, profile, launchedExecutablePath, processSnapshot);

        bool effectivelyExited = sessionExited || !ownership.ShellProcessAlive;
        bool hasActiveChild = !effectivelyExited && ownership.ActiveChildProcesses.Count > 0;

        ShellSessionStateKind state;
        if (effectivelyExited)
            state = ShellSessionStateKind.Exited;
        else if (isAlternateScreen || promptState == ShellPromptState.AlternateScreen)
            state = ShellSessionStateKind.AlternateScreen;
        else if (promptState == ShellPromptState.CommandRunning)
            state = ShellSessionStateKind.RunningCommand;
        else if (hasActiveChild)
            state = ShellSessionStateKind.BusyWithChildProcess;
        else if (promptState is ShellPromptState.PromptReady or ShellPromptState.CommandEditing &&
                 (hasPartiallyTypedInput || isMultilinePrompt))
            state = ShellSessionStateKind.EditingInput;
        else if (promptState is ShellPromptState.PromptReady or ShellPromptState.CommandEditing)
            state = ShellSessionStateKind.IdleReady;
        else
            state = ShellSessionStateKind.Unknown;

        bool shouldConfirmClose = state is ShellSessionStateKind.RunningCommand
            or ShellSessionStateKind.BusyWithChildProcess
            or ShellSessionStateKind.AlternateScreen;

        string statusTag = state switch
        {
            ShellSessionStateKind.IdleReady => "Ready",
            ShellSessionStateKind.EditingInput => "Editing",
            ShellSessionStateKind.RunningCommand => "Running",
            ShellSessionStateKind.BusyWithChildProcess => "Busy",
            ShellSessionStateKind.AlternateScreen => "AltScreen",
            ShellSessionStateKind.Exited => "Exited",
            _ => "Unverified"
        };

        string childList = ownership.ActiveChildProcesses.Count == 0
            ? "none"
            : string.Join(", ", ownership.ActiveChildProcesses.Select(c => $"{c.Name}:{c.Pid}"));
        string diag = $"state={state} launcherPid={ownership.LauncherPid} shellPid={ownership.InteractiveShellPid} unwrapped={ownership.UnwrappedFromLauncher} activeChildren=[{childList}]";

        var readiness = new ShellReadinessSnapshot(
            TabId: tabId,
            SessionPid: ownership.LauncherPid,
            Profile: profile,
            WorkingDirectory: workingDirectory,
            PromptState: promptState,
            IsAlternateScreen: isAlternateScreen,
            HasActiveChildProcess: hasActiveChild,
            SessionExited: effectivelyExited,
            HasPartiallyTypedInput: hasPartiallyTypedInput,
            IsMultilinePrompt: isMultilinePrompt,
            InteractiveShellPid: ownership.InteractiveShellPid);

        return new ShellSessionEvaluation(
            State: state,
            ProcessOwnership: ownership,
            ShouldConfirmTabClose: shouldConfirmClose,
            StatusTag: statusTag,
            DiagnosticSummary: diag,
            ReadinessSnapshot: readiness);
    }

    private static List<ProcessEntrySnapshot> GetVerifiedDirectChildren(
        ProcessEntrySnapshot parent,
        IReadOnlyList<ProcessEntrySnapshot> processSnapshot)
    {
        var list = new List<ProcessEntrySnapshot>();
        foreach (ProcessEntrySnapshot candidate in processSnapshot)
        {
            if (candidate.Pid != parent.Pid &&
                candidate.ParentPid == parent.Pid &&
                WindowsTelemetryProvider.IsCausallyValidParent(parent, candidate))
            {
                list.Add(candidate);
            }
        }
        return list;
    }
}
