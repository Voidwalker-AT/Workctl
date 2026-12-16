using WorkCtlNext.TerminalEngine;

namespace WorkCtlNext.Core;

public sealed record WorkctlPathsConfig(
    string WorkspaceRoot,
    string WsctlScriptPath,
    string PwshExecutable,
    string UlvoExecutable,
    TimeSpan WsctlTimeout,
    TimeSpan UlvoFastTimeout,
    TimeSpan UlvoEnvTimeout)
{
    public TimeSpan GitTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public const string DefaultWorkspaceRoot = @"E:\Workspace";
    public const string DefaultWsctlScript = @"E:\Workspace\wsctl.ps1";
    public const string DefaultUlvoFallbackExe = @"E:\Workspace\Active\ULVO\bin\ulvo.exe";

    public static WorkctlPathsConfig FromEnvironment()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string scoopPwsh = string.IsNullOrWhiteSpace(userProfile)
            ? @"C:\Users\hp\scoop\shims\pwsh.exe"
            : Path.Combine(userProfile, "scoop", "shims", "pwsh.exe");
        string scoopUlvoShim = string.IsNullOrWhiteSpace(userProfile)
            ? @"C:\Users\hp\scoop\shims\ulvo.exe"
            : Path.Combine(userProfile, "scoop", "shims", "ulvo.exe");
        string scoopUlvoCurrent = string.IsNullOrWhiteSpace(userProfile)
            ? @"C:\Users\hp\scoop\apps\ulvo\current\ulvo.exe"
            : Path.Combine(userProfile, "scoop", "apps", "ulvo", "current", "ulvo.exe");

        string workspaceRoot = EnvOrDefault("WORKCTL_NEXT_WORKSPACE_ROOT", DefaultWorkspaceRoot);
        string wsctlScript = EnvOrDefault("WORKCTL_NEXT_WSCTL_SCRIPT", Path.Combine(workspaceRoot, "wsctl.ps1"));
        string pwshExe = EnvOrDefault("WORKCTL_NEXT_PWSH_EXE",
            ProcessRunner.FindExecutableOnPath("pwsh", [scoopPwsh])
            ?? ProcessRunner.FindExecutableOnPath("powershell", [@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"])
            ?? string.Empty);
        pwshExe = ShellSessionStateEvaluator.ResolveScoopShimExecutable(pwshExe);
        string ulvoExe = EnvOrDefault("WORKCTL_NEXT_ULVO_EXE",
            ProcessRunner.FindExecutableOnPath("ulvo", [scoopUlvoShim, scoopUlvoCurrent, DefaultUlvoFallbackExe]) ?? string.Empty);

        return new WorkctlPathsConfig(
            WorkspaceRoot: workspaceRoot,
            WsctlScriptPath: wsctlScript,
            PwshExecutable: pwshExe,
            UlvoExecutable: ulvoExe,
            WsctlTimeout: TimeSpan.FromSeconds(10),
            UlvoFastTimeout: TimeSpan.FromSeconds(5),
            UlvoEnvTimeout: TimeSpan.FromSeconds(15));
    }

    private static string EnvOrDefault(string name, string fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
    }
}