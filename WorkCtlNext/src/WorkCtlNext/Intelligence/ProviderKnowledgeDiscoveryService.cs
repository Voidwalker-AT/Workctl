using System.Collections.Concurrent;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

public enum KnowledgeFreshnessState
{
    Unknown,
    Known,
    Verified,
    Stale,
    Unavailable,
    Ambiguous
}

public sealed record DiscoveredProviderSnapshot(
    string ToolId,
    CommandAvailabilityState Availability,
    string? DetectedVersion,
    string? ExecutablePath,
    string? ResolvedRealPath,
    string ResolutionKind,
    CommandKnowledgeProvenance Provenance,
    DateTimeOffset CapturedAtUtc,
    bool FromCache);

/// <summary>
/// Bounded, read-only provider discovery and caching service.
/// Resolves Scoop shims vs real executables vs PATH without running destructive commands
/// or hashing large binaries on the UI thread. Cache keys bind to (realExePath, mtime, fileLength)
/// so provider updates invalidate automatically.
/// </summary>
public sealed class ProviderKnowledgeDiscoveryService
{
    private sealed record CacheEntry(
        string IdentityStamp,
        DiscoveredProviderSnapshot Snapshot,
        DateTimeOffset ExpiresAtUtc);

    private readonly IProcessRunner _runner;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _cacheTtl;

    public ProviderKnowledgeDiscoveryService(
        IProcessRunner runner,
        TimeSpan? probeTimeout = null,
        TimeSpan? cacheTtl = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _probeTimeout = probeTimeout ?? TimeSpan.FromMilliseconds(2500);
        _cacheTtl = cacheTtl ?? TimeSpan.FromMinutes(10);
    }

    public void InvalidateAll() => _cache.Clear();

    public void Invalidate(string toolId)
    {
        if (!string.IsNullOrWhiteSpace(toolId))
            _cache.TryRemove(toolId.Trim(), out _);
    }

    /// <summary>
    /// Builds authoritative runtime CommandToolSpec overrides from currently cached, non-expired
    /// provider discovery snapshots so Assistant validation reflects verified live tool availability.
    /// </summary>
    public IReadOnlyDictionary<string, CommandToolSpec>? GetCachedToolOverrides()
    {
        if (_cache.IsEmpty)
            return null;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var overrides = new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, CacheEntry> kv in _cache)
        {
            if (kv.Value.ExpiresAtUtc <= now)
                continue;
            CommandToolSpec? baseSpec = CommandKnowledgeCatalog.FindTool(kv.Key);
            if (baseSpec is null)
                continue;
            DiscoveredProviderSnapshot snap = kv.Value.Snapshot;
            overrides[baseSpec.ToolId] = baseSpec with
            {
                Availability = snap.Availability,
                Provenance = snap.Provenance
            };
        }

        return overrides.Count > 0 ? overrides : null;
    }

    /// <summary>
    /// Registers a verified provider snapshot into the in-memory discovery cache using the
    /// live file identity stamp of its target executable path.
    /// </summary>
    public void CacheSnapshot(DiscoveredProviderSnapshot snapshot, DateTimeOffset? expiresAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        string normalized = CommandKnowledgeCatalog.NormalizeToolToken(snapshot.ToolId);
        if (string.IsNullOrWhiteSpace(normalized))
            return;

        string? targetPath = snapshot.ResolvedRealPath ?? snapshot.ExecutablePath;
        string stamp = !string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath)
            ? BuildFastFileIdentityStamp(targetPath)
            : "missing";
        _cache[normalized] = new CacheEntry(stamp, snapshot, expiresAtUtc ?? DateTimeOffset.UtcNow.Add(_cacheTtl));
    }

    /// <summary>
    /// Targeted invalidation when an executable or project path changes without flushing unrelated tools (R7.4 Phase D).
    /// Enforces canonical path normalization and strict directory-separator boundaries so e.g.
    /// C:\Tools\Provider never matches C:\Tools\ProviderBackup.
    /// </summary>
    public int InvalidateForPathChange(string? changedPath)
    {
        if (!TryNormalizeCanonicalPath(changedPath, out string normChanged))
            return 0;

        int removed = 0;
        foreach (KeyValuePair<string, CacheEntry> kv in _cache)
        {
            string? exe = kv.Value.Snapshot.ExecutablePath;
            string? real = kv.Value.Snapshot.ResolvedRealPath;
            if (IsSameOrDescendantPath(exe, normChanged) ||
                IsSameOrDescendantPath(real, normChanged))
            {
                if (_cache.TryRemove(kv.Key, out _))
                    removed++;
            }
        }
        return removed;
    }

    internal static bool TryNormalizeCanonicalPath(string? rawPath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        string trimmed = rawPath.Trim();
        if (trimmed.Any(char.IsControl))
            return false;

        try
        {
            string full = Path.GetFullPath(trimmed);
            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                normalized = full;
            }
            else
            {
                normalized = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            return !string.IsNullOrEmpty(normalized);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsSameOrDescendantPath(string? candidatePath, string normalizedChangedPath)
    {
        if (!TryNormalizeCanonicalPath(candidatePath, out string normCand))
            return false;

        if (string.Equals(normCand, normalizedChangedPath, StringComparison.OrdinalIgnoreCase))
            return true;

        string boundaryPrefix = normalizedChangedPath.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedChangedPath
            : normalizedChangedPath + Path.DirectorySeparatorChar;
        return normCand.StartsWith(boundaryPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Explicit knowledge freshness state (Known, Verified, Stale, Unavailable, Ambiguous, Unknown) (R7.4 Phase D).
    /// </summary>
    public KnowledgeFreshnessState GetFreshnessState(string toolId)
    {
        string normalized = CommandKnowledgeCatalog.NormalizeToolToken(toolId);
        if (string.IsNullOrWhiteSpace(normalized))
            return KnowledgeFreshnessState.Unknown;

        if (!_cache.TryGetValue(normalized, out CacheEntry? entry))
        {
            return CommandKnowledgeCatalog.FindTool(normalized) is not null
                ? KnowledgeFreshnessState.Known
                : KnowledgeFreshnessState.Unknown;
        }

        if (entry.Snapshot.Availability == CommandAvailabilityState.Unavailable)
            return KnowledgeFreshnessState.Unavailable;

        if (DateTimeOffset.UtcNow >= entry.ExpiresAtUtc)
            return KnowledgeFreshnessState.Stale;

        string? targetPath = entry.Snapshot.ResolvedRealPath ?? entry.Snapshot.ExecutablePath;
        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            if (!File.Exists(targetPath))
                return KnowledgeFreshnessState.Stale;
            string currentStamp = BuildFastFileIdentityStamp(targetPath);
            if (!string.Equals(currentStamp, entry.IdentityStamp, StringComparison.Ordinal))
                return KnowledgeFreshnessState.Stale;
        }

        return entry.Snapshot.Provenance is CommandKnowledgeProvenance.VerifiedCliProbe or CommandKnowledgeProvenance.BuiltInContract
            ? KnowledgeFreshnessState.Verified
            : KnowledgeFreshnessState.Known;
    }

    public async Task<DiscoveredProviderSnapshot> DiscoverToolAsync(
        string toolId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        string normalized = CommandKnowledgeCatalog.NormalizeToolToken(toolId);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return new DiscoveredProviderSnapshot(
                toolId,
                CommandAvailabilityState.Unknown,
                null,
                null,
                null,
                "InvalidToolId",
                CommandKnowledgeProvenance.Inferred,
                DateTimeOffset.UtcNow,
                false);
        }

        if (normalized is "workctl" or "workctl-next" or "wctl")
        {
            string? procPath = Environment.ProcessPath;
            return new DiscoveredProviderSnapshot(
                "workctl",
                CommandAvailabilityState.Installed,
                WorkCtlVersionInfo.GetCurrent().Version,
                procPath,
                procPath,
                "CurrentProcess",
                CommandKnowledgeProvenance.BuiltInContract,
                DateTimeOffset.UtcNow,
                false);
        }

        (string? exePath, string? realPath, string resolutionKind) = ResolveExecutableAndShim(normalized);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            var unavailable = new DiscoveredProviderSnapshot(
                normalized,
                CommandAvailabilityState.Unavailable,
                null,
                null,
                null,
                "Unavailable",
                CommandKnowledgeProvenance.VerifiedCliProbe,
                DateTimeOffset.UtcNow,
                false);
            _cache[normalized] = new CacheEntry("unavailable", unavailable, DateTimeOffset.UtcNow.Add(_cacheTtl));
            return unavailable;
        }

        string identityStamp = BuildFastFileIdentityStamp(realPath ?? exePath);
        if (!forceRefresh &&
            _cache.TryGetValue(normalized, out CacheEntry? existing) &&
            DateTimeOffset.UtcNow < existing.ExpiresAtUtc &&
            string.Equals(existing.IdentityStamp, identityStamp, StringComparison.Ordinal))
        {
            return existing.Snapshot with { FromCache = true };
        }

        string? version = await ProbeReadOnlyVersionAsync(normalized, realPath ?? exePath, cancellationToken).ConfigureAwait(false);
        var snapshot = new DiscoveredProviderSnapshot(
            ToolId: normalized,
            Availability: CommandAvailabilityState.Installed,
            DetectedVersion: version,
            ExecutablePath: exePath,
            ResolvedRealPath: realPath ?? exePath,
            ResolutionKind: resolutionKind,
            Provenance: version is not null ? CommandKnowledgeProvenance.VerifiedCliProbe : CommandKnowledgeProvenance.StaticCatalog,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            FromCache: false);

        _cache[normalized] = new CacheEntry(identityStamp, snapshot, DateTimeOffset.UtcNow.Add(_cacheTtl));
        return snapshot;
    }

    public async Task<IReadOnlyDictionary<string, CommandToolSpec>> BuildRuntimeCatalogOverlayAsync(
        IEnumerable<string>? toolIds = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        string[] targets = toolIds?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            ?? CommandKnowledgeCatalog.All.Select(t => t.ToolId).ToArray();

        var tasks = targets.Select(t => DiscoverToolAsync(t, forceRefresh, cancellationToken)).ToArray();
        DiscoveredProviderSnapshot[] snapshots = await Task.WhenAll(tasks).ConfigureAwait(false);

        var overlay = new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (DiscoveredProviderSnapshot snap in snapshots)
        {
            CommandToolSpec? baseSpec = CommandKnowledgeCatalog.FindTool(snap.ToolId);
            if (baseSpec is null) continue;

            // Keep syntax provenance honest: --version probing verifies binary availability & version,
            // not full subcommand/option syntax (which remains StaticCatalog or BuiltInContract).
            CommandToolSpec updated = baseSpec with
            {
                Availability = snap.Availability,
                VerifiedVersion = snap.Availability == CommandAvailabilityState.Installed ? snap.DetectedVersion : null,
                ExecutablePath = snap.ExecutablePath,
                ResolvedRealPath = snap.ResolvedRealPath,
                ResolutionKind = snap.Provenance == CommandKnowledgeProvenance.VerifiedCliProbe
                    ? $"{snap.ResolutionKind}:VersionProbed"
                    : snap.ResolutionKind,
                Provenance = baseSpec.Provenance
            };
            overlay[updated.ToolId] = updated;
            foreach (string alias in updated.Aliases)
                overlay[alias] = updated;
        }

        return overlay;
    }

    /// <summary>
    /// Returns a zero-spawn runtime overlay built strictly from currently valid cached discovery snapshots.
    /// Safe for latency-sensitive completion paths.
    /// </summary>
    public IReadOnlyDictionary<string, CommandToolSpec> GetCachedRuntimeCatalogOverlay()
    {
        var overlay = new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, CacheEntry> kv in _cache)
        {
            if (now >= kv.Value.ExpiresAtUtc)
                continue;

            DiscoveredProviderSnapshot snap = kv.Value.Snapshot;
            CommandToolSpec? baseSpec = CommandKnowledgeCatalog.FindTool(snap.ToolId);
            if (baseSpec is null) continue;

            // Keep syntax provenance honest: --version probing verifies binary availability & version,
            // not full subcommand/option syntax (which remains StaticCatalog or BuiltInContract).
            CommandToolSpec updated = baseSpec with
            {
                Availability = snap.Availability,
                VerifiedVersion = snap.Availability == CommandAvailabilityState.Installed ? snap.DetectedVersion : null,
                ExecutablePath = snap.ExecutablePath,
                ResolvedRealPath = snap.ResolvedRealPath,
                ResolutionKind = snap.Provenance == CommandKnowledgeProvenance.VerifiedCliProbe
                    ? $"{snap.ResolutionKind}:VersionProbed"
                    : snap.ResolutionKind,
                Provenance = baseSpec.Provenance
            };
            overlay[updated.ToolId] = updated;
            foreach (string alias in updated.Aliases)
                overlay[alias] = updated;
        }
        return overlay;
    }

    public static (string? ExePath, string? RealPath, string ResolutionKind) ResolveExecutableAndShim(string toolId)
    {
        // Check Scoop shims first for priority tools if not on restricted PATH.
        string? exe = ProcessRunner.FindExecutableOnPath(toolId);
        if (string.IsNullOrWhiteSpace(exe))
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                string[] shimCandidates =
                [
                    Path.Combine(userProfile, "scoop", "shims", $"{toolId}.exe"),
                    Path.Combine(userProfile, "scoop", "shims", $"{toolId}.cmd"),
                    Path.Combine(userProfile, "scoop", "shims", $"{toolId}.ps1")
                ];
                exe = shimCandidates.FirstOrDefault(File.Exists);
            }
        }

        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return (null, null, "Unavailable");

        // Resolve Scoop .shim sidecar if present (read-only text file, never executes the binary).
        string? shimTarget = TryResolveScoopShimTarget(exe);
        if (!string.IsNullOrWhiteSpace(shimTarget) && File.Exists(shimTarget))
            return (exe, Path.GetFullPath(shimTarget), "ScoopShim");

        // Resolve filesystem symlink/reparse target if present.
        try
        {
            FileSystemInfo? target = File.ResolveLinkTarget(exe, returnFinalTarget: true);
            if (target is not null && File.Exists(target.FullName))
                return (exe, Path.GetFullPath(target.FullName), "Symlink");
        }
        catch
        {
            // Fall back to direct path
        }

        return (Path.GetFullPath(exe), Path.GetFullPath(exe), "PathResolved");
    }

    public static string? TryResolveScoopShimTarget(string exePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(exePath);
            string name = Path.GetFileNameWithoutExtension(exePath);
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(name))
                return null;

            string shimFile = Path.Combine(dir, name + ".shim");
            if (!File.Exists(shimFile))
                return null;

            foreach (string line in File.ReadLines(shimFile).Take(10))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("path", StringComparison.OrdinalIgnoreCase))
                {
                    int eq = trimmed.IndexOf('=');
                    if (eq > 0 && eq + 1 < trimmed.Length)
                    {
                        string target = trimmed[(eq + 1)..].Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(target))
                            return target;
                    }
                }
            }
        }
        catch
        {
            // Read-only best effort
        }
        return null;
    }

    private static string BuildFastFileIdentityStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return "missing";
            return $"{info.FullName.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return path.ToLowerInvariant();
        }
    }

    private async Task<string?> ProbeReadOnlyVersionAsync(string toolId, string exePath, CancellationToken cancellationToken)
    {
        // Strict allowlist of safe read-only version probe arguments. Never runs arbitrary or mutating commands.
        string[]? args = toolId switch
        {
            "ulvo" => ["--version"],
            "utavo" => ["--version"],
            "git" => ["--version"],
            "python" or "py" or "python3" => ["--version"],
            "node" => ["--version"],
            "dotnet" => ["--version"],
            "nvim" or "neovim" => ["--version"],
            "pwsh" => ["--version"],
            "winget" => ["--version"],
            "rg" => ["--version"],
            "fd" => ["--version"],
            _ => null
        };

        if (args is null)
            return null;

        // Only execute direct .exe binaries (never invoke .ps1/.cmd via shell interpolation).
        if (!exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            SubprocessResult res = await _runner.RunAsync(
                exePath,
                args,
                workingDirectory: null,
                timeout: _probeTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (res.StartFailed || res.TimedOut || res.ExitCode != 0)
                return null;

            string? firstLine = (res.Stdout ?? string.Empty)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim();
            if (string.IsNullOrWhiteSpace(firstLine))
                return null;

            return firstLine.Length > 80 ? firstLine[..80] : firstLine;
        }
        catch
        {
            return null;
        }
    }
}
