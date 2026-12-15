using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace WorkCtlNext.Core;

public sealed record WorkCtlVersionSnapshot(
    string ProductName,
    string Version,
    string InformationalVersion,
    string Commit,
    string TargetFramework,
    string OsDescription,
    int IpcProtocolVersion = 1,
    string WorkingTreeState = "unavailable",
    IReadOnlyDictionary<string, string>? ManagedModuleSha256 = null);

/// <summary>
/// Authoritative version and build-metadata resolver for WorkCtl CLI and Terminal UI.
/// Reports "unavailable" for commit/working-tree metadata whenever the binary was not built with
/// SourceLink/git stamping, and computes real SHA-256 hashes of loaded managed WorkCtl assemblies.
/// </summary>
public static class WorkCtlVersionInfo
{
    public const string FallbackVersion = "0.5.2-b";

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

        string workingTreeState = "unavailable";
        foreach (AssemblyMetadataAttribute attr in asm.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attr.Key, "WorkCtlWorkingTreeState", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(attr.Value))
            {
                workingTreeState = attr.Value.Trim();
            }
        }

        IReadOnlyDictionary<string, string> hashes = ComputeManagedModuleHashes();

        return new WorkCtlVersionSnapshot(
            ProductName: "WorkCtl",
            Version: version,
            InformationalVersion: rawInfo,
            Commit: commit,
            TargetFramework: RuntimeInformation.FrameworkDescription,
            OsDescription: RuntimeInformation.OSDescription,
            IpcProtocolVersion: WorkCtlNext.Ipc.IpcProtocol.ProtocolVersion,
            WorkingTreeState: workingTreeState,
            ManagedModuleSha256: hashes);
    }

    public static IReadOnlyDictionary<string, string> ComputeManagedModuleHashes()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string baseDir = AppContext.BaseDirectory;
        foreach (string dllName in new[] { "workctl-next.dll", "workctl-terminal.dll" })
        {
            string fullPath = Path.Combine(baseDir, dllName);
            if (!File.Exists(fullPath))
                continue;
            try
            {
                using FileStream fs = File.OpenRead(fullPath);
                byte[] hash = SHA256.HashData(fs);
                result[dllName] = Convert.ToHexString(hash).ToLowerInvariant();
            }
            catch
            {
                // Ignore transient file read errors
            }
        }
        return result;
    }

    public static string FormatPlainText(WorkCtlVersionSnapshot snapshot)
        => $"{snapshot.ProductName} {snapshot.Version} (commit: {snapshot.Commit}; ipc: v{snapshot.IpcProtocolVersion}; {snapshot.TargetFramework})";
}
