using System.Reflection;
using System.Runtime.InteropServices;

namespace WorkCtlNext.Core;

public sealed record WorkCtlVersionSnapshot(
    string ProductName,
    string Version,
    string InformationalVersion,
    string Commit,
    string TargetFramework,
    string OsDescription);

/// <summary>
/// Authoritative version and build-metadata resolver for WorkCtl CLI and Terminal UI.
/// Reports "unavailable" for commit metadata whenever the binary was not built with SourceLink/git commit stamping.
/// </summary>
public static class WorkCtlVersionInfo
{
    public const string FallbackVersion = "0.5.1";

    public static WorkCtlVersionSnapshot GetCurrent(Assembly? assembly = null)
    {
        Assembly asm = assembly ?? typeof(WorkCtlVersionInfo).Assembly;

        string? infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string? fileVersion = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        string? asmVersion = asm.GetName().Version?.ToString();

        string rawInfo = !string.IsNullOrWhiteSpace(infoVersion)
            ? infoVersion.Trim()
            : (!string.IsNullOrWhiteSpace(fileVersion) ? fileVersion.Trim() : (asmVersion ?? FallbackVersion));

        string version = rawInfo;
        string commit = "unavailable";

        int plusIdx = rawInfo.IndexOf('+');
        if (plusIdx >= 0)
        {
            version = rawInfo[..plusIdx].Trim();
            string meta = rawInfo[(plusIdx + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(meta))
                commit = meta;
        }

        if (string.IsNullOrWhiteSpace(version))
            version = FallbackVersion;

        return new WorkCtlVersionSnapshot(
            ProductName: "WorkCtl",
            Version: version,
            InformationalVersion: rawInfo,
            Commit: commit,
            TargetFramework: RuntimeInformation.FrameworkDescription,
            OsDescription: RuntimeInformation.OSDescription);
    }

    public static string FormatPlainText(WorkCtlVersionSnapshot snapshot)
        => $"{snapshot.ProductName} {snapshot.Version} (commit: {snapshot.Commit}; {snapshot.TargetFramework})";
}
