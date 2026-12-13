using System.Text.RegularExpressions;
using WorkCtlNext.Core;

namespace WorkCtlNext.Providers;

public enum PackageManagerKind
{
    WinGet = 0,
    Scoop = 1
}

public sealed record PackageEntry(
    string Id,
    string Name,
    string Version,
    string? AvailableVersion,
    string Source,
    PackageManagerKind Manager);

public sealed record PackageListResult(
    ProviderStatus WinGetStatus,
    ProviderStatus ScoopStatus,
    IReadOnlyList<PackageEntry> Packages,
    IReadOnlyList<string> Diagnostics,
    bool FromCache = false,
    DateTimeOffset? CapturedAtUtc = null);

public sealed record PackageActionPreview(
    PackageManagerKind Manager,
    string Action,
    string TargetId,
    string ExactCommand,
    string Warning,
    bool RequiresExplicitConfirmation);

/// <summary>
/// Read-only WinGet and Scoop package inventory provider plus confirmation-gated action preview builder.
/// Preserves strict provider distinction between WinGet and Scoop (never merges by display name).
/// </summary>
public sealed class PackageProvider
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(3);
    private readonly IProcessRunner _runner;
    private readonly WorkctlPathsConfig _config;
    private readonly object _cacheLock = new();
    private PackageListResult? _cachedFull;
    private DateTimeOffset _cachedAtUtc;

    public PackageProvider(IProcessRunner runner, WorkctlPathsConfig config)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cachedFull = null;
            _cachedAtUtc = DateTimeOffset.MinValue;
        }
    }

    public static string? ResolveWingetExecutable()
    {
        string? onPath = ProcessRunner.FindExecutableOnPath("winget.exe");
        if (onPath is not null) return onPath;

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string candidate = Path.Combine(localAppData, "Microsoft", "WindowsApps", "winget.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static string? ResolveScoopScript()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string shim = Path.Combine(userProfile, "scoop", "shims", "scoop.ps1");
            if (File.Exists(shim)) return shim;
        }
        return ProcessRunner.FindExecutableOnPath("scoop.cmd") ?? ProcessRunner.FindExecutableOnPath("scoop.ps1");
    }

    public async Task<PackageListResult> ListInstalledAsync(
        string? query = null,
        int limit = 100,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
    {
        int cappedLimit = Math.Clamp(limit, 1, 500);
        PackageListResult? cachedSnapshot = null;
        if (!forceRefresh)
        {
            lock (_cacheLock)
            {
                if (_cachedFull is not null && DateTimeOffset.UtcNow - _cachedAtUtc <= CacheTtl)
                    cachedSnapshot = _cachedFull;
            }
        }

        if (cachedSnapshot is not null)
        {
            return FilterAndSlice(cachedSnapshot, query, cappedLimit, fromCache: true);
        }

        var diagnostics = new List<string>();
        Task<(ProviderStatus Status, List<PackageEntry> Items, string? Diag)> scoopTask =
            QueryScoopListAsync(cancellationToken);
        Task<(ProviderStatus Status, List<PackageEntry> Items, string? Diag)> wingetTask =
            QueryWinGetListAsync(cancellationToken);

        await Task.WhenAll(scoopTask, wingetTask).ConfigureAwait(false);
        var scoop = await scoopTask.ConfigureAwait(false);
        var winget = await wingetTask.ConfigureAwait(false);

        if (scoop.Diag is not null) diagnostics.Add(scoop.Diag);
        if (winget.Diag is not null) diagnostics.Add(winget.Diag);

        DateTimeOffset captured = DateTimeOffset.UtcNow;
        var fullResult = new PackageListResult(
            winget.Status,
            scoop.Status,
            scoop.Items.Concat(winget.Items).ToList(),
            diagnostics,
            FromCache: false,
            CapturedAtUtc: captured);

        if (scoop.Status == ProviderStatus.Available || winget.Status == ProviderStatus.Available)
        {
            lock (_cacheLock)
            {
                _cachedFull = fullResult;
                _cachedAtUtc = captured;
            }
        }

        return FilterAndSlice(fullResult, query, cappedLimit, fromCache: false);
    }

    private static PackageListResult FilterAndSlice(
        PackageListResult source,
        string? query,
        int cappedLimit,
        bool fromCache)
    {
        IEnumerable<PackageEntry> combined = source.Packages;
        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            combined = combined.Where(p =>
                p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Source.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        return new PackageListResult(
            source.WinGetStatus,
            source.ScoopStatus,
            combined.Take(cappedLimit).ToList(),
            source.Diagnostics,
            FromCache: fromCache,
            CapturedAtUtc: source.CapturedAtUtc);
    }

    private static readonly Regex SafeWinGetTargetRegex = new(@"^[A-Za-z0-9][A-Za-z0-9._+\-]*$", RegexOptions.Compiled);
    private static readonly Regex SafeScoopTargetRegex = new(@"^[A-Za-z0-9][A-Za-z0-9._/@+\-]*$", RegexOptions.Compiled);

    /// <summary>
    /// Builds a confirmation-gated command preview without executing any mutating package operation.
    /// Rejects empty targets, control characters, shell metacharacters, leading option hyphens, and traversal sequences.
    /// </summary>
    public static PackageActionPreview BuildActionPreview(
        PackageManagerKind manager,
        string action,
        string targetId)
    {
        if (string.IsNullOrWhiteSpace(action))
            throw new ArgumentException("Package action cannot be empty.", nameof(action));
        if (string.IsNullOrWhiteSpace(targetId) || targetId.Any(char.IsControl))
            throw new ArgumentException("Package target contains invalid or control characters.", nameof(targetId));

        string cleanAction = action.Trim().ToLowerInvariant();
        string cleanTarget = targetId.Trim();
        Regex allowlist = manager == PackageManagerKind.WinGet ? SafeWinGetTargetRegex : SafeScoopTargetRegex;
        if (cleanTarget.Contains("..", StringComparison.Ordinal) || !allowlist.IsMatch(cleanTarget))
            throw new ArgumentException($"Package target '{cleanTarget}' is not a valid {manager} identifier.", nameof(targetId));

        string exactCmd = (manager, cleanAction) switch
        {
            (PackageManagerKind.WinGet, "install") => $"winget install --exact --id \"{cleanTarget}\"",
            (PackageManagerKind.WinGet, "upgrade") => $"winget upgrade --exact --id \"{cleanTarget}\"",
            (PackageManagerKind.WinGet, "uninstall") => $"winget uninstall --exact --id \"{cleanTarget}\"",
            (PackageManagerKind.Scoop, "install") => $"scoop install {cleanTarget}",
            (PackageManagerKind.Scoop, "upgrade") => $"scoop update {cleanTarget}",
            (PackageManagerKind.Scoop, "uninstall") => $"scoop uninstall {cleanTarget}",
            _ => throw new ArgumentException($"Unsupported package action '{action}' for {manager}.", nameof(action))
        };

        return new PackageActionPreview(
            Manager: manager,
            Action: cleanAction,
            TargetId: cleanTarget,
            ExactCommand: exactCmd,
            Warning: $"This will mutate {manager} package state for '{cleanTarget}'. Review exact command before confirming.",
            RequiresExplicitConfirmation: true);
    }

    private async Task<(ProviderStatus Status, List<PackageEntry> Items, string? Diag)> QueryScoopListAsync(
        CancellationToken cancellationToken)
    {
        string? scoopPath = ResolveScoopScript();
        if (scoopPath is null)
            return (ProviderStatus.Unavailable, [], "scoop not found on PATH or user scoop shims.");

        string pwsh = !string.IsNullOrWhiteSpace(_config.PwshExecutable) && File.Exists(_config.PwshExecutable)
            ? _config.PwshExecutable
            : "powershell.exe";

        string[] args = scoopPath.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
            ? ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scoopPath, "list"]
            : ["/c", scoopPath, "list"];
        string exe = scoopPath.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) ? pwsh : "cmd.exe";

        SubprocessResult res = await _runner.RunAsync(
            exe,
            args,
            workingDirectory: null,
            timeout: TimeSpan.FromSeconds(12),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (res.TimedOut)
            return (ProviderStatus.Timeout, [], "scoop list timed out.");
        if (res.StartFailed || res.ExitCode != 0)
            return (ProviderStatus.Error, [], $"scoop list failed (exit {res.ExitCode}).");

        return (ProviderStatus.Available, ParseScoopListOutput(res.Stdout), null);
    }

    private async Task<(ProviderStatus Status, List<PackageEntry> Items, string? Diag)> QueryWinGetListAsync(
        CancellationToken cancellationToken)
    {
        string? wingetExe = ResolveWingetExecutable();
        if (wingetExe is null)
            return (ProviderStatus.Unavailable, [], "winget.exe not found.");

        SubprocessResult res = await _runner.RunAsync(
            wingetExe,
            ["list", "--disable-interactivity", "--accept-source-agreements"],
            workingDirectory: null,
            timeout: TimeSpan.FromSeconds(15),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (res.TimedOut)
            return (ProviderStatus.Timeout, [], "winget list timed out.");
        if (res.StartFailed || res.ExitCode != 0)
            return (ProviderStatus.Error, [], $"winget list failed (exit {res.ExitCode}).");

        return (ProviderStatus.Available, ParseWinGetListOutput(res.Stdout), null);
    }

    public static List<PackageEntry> ParseScoopListOutput(string stdout)
    {
        var items = new List<PackageEntry>();
        if (string.IsNullOrWhiteSpace(stdout)) return items;

        bool pastDivider = false;
        foreach (string rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("---", StringComparison.Ordinal))
            {
                pastDivider = true;
                continue;
            }
            if (!pastDivider) continue;

            // Columns: Name  Version  Source  Updated  Info
            string[] cols = Regex.Split(line, @"\s{2,}");
            if (cols.Length >= 3)
            {
                string name = cols[0].Trim();
                string version = cols[1].Trim();
                string bucket = cols[2].Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    items.Add(new PackageEntry(
                        Id: $"scoop/{bucket}/{name}",
                        Name: name,
                        Version: version,
                        AvailableVersion: null,
                        Source: bucket,
                        Manager: PackageManagerKind.Scoop));
                }
            }
        }
        return items;
    }

    public static List<PackageEntry> ParseWinGetListOutput(string stdout)
    {
        var items = new List<PackageEntry>();
        if (string.IsNullOrWhiteSpace(stdout)) return items;

        bool pastDivider = false;
        foreach (string rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith("----", StringComparison.Ordinal))
            {
                pastDivider = true;
                continue;
            }
            if (!pastDivider) continue;
            if (trimmed.EndsWith("upgrades available.", StringComparison.OrdinalIgnoreCase)) continue;

            // WinGet table columns separated by 2+ spaces: Name, Id, Version, [Available], [Source]
            string[] cols = Regex.Split(trimmed, @"\s{2,}");
            if (cols.Length >= 3)
            {
                string name = cols[0].Trim();
                string id = cols[1].Trim();
                string version = cols[2].Trim();
                string? available = cols.Length >= 5 ? cols[3].Trim() : null;
                string source = cols.Length >= 5 ? cols[4].Trim() : (cols.Length == 4 ? cols[3].Trim() : "winget");
                if (!string.IsNullOrEmpty(id))
                {
                    items.Add(new PackageEntry(
                        Id: id,
                        Name: name,
                        Version: version,
                        AvailableVersion: string.IsNullOrWhiteSpace(available) ? null : available,
                        Source: source,
                        Manager: PackageManagerKind.WinGet));
                }
            }
        }
        return items;
    }
}
