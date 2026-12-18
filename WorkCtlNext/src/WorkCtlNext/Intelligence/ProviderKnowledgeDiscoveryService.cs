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

/// <summary>
/// Single authoritative provider availability model distinguishing catalog knowledge,
/// disk-only discovery (e.g. Scoop shim on disk but NOT in session PATH), live session
/// PATH resolvability, version verification, version mismatch, unavailable, and unknown.
/// </summary>
public enum ProviderAvailabilityState
{
    CatalogKnown,
    DiscoveredOnDisk,
    ResolvableInSession,
    VersionVerified,
    VersionMismatch,
    Unavailable,
    Unknown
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
    bool FromCache,
    ProviderAvailabilityState SessionAvailability = ProviderAvailabilityState.Unknown);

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

    /// <summary>
    /// Builds a zero-spawn, session-PATH-scoped catalog overlay so intelligence reflects what the
    /// actual hosted shell session can resolve right now. A tool present only on disk (for example
    /// in %USERPROFILE%\scoop\shims) but absent from <paramref name="sessionPath"/> is classified
    /// as DiskOnlyNotOnSessionPath / Unavailable for actionable completions rather than runnable.
    /// </summary>
    public IReadOnlyDictionary<string, CommandToolSpec> BuildSessionScopedCatalogOverlay(
        string? sessionPath,
        string? pathExt = null,
        string? userProfileOverride = null)
    {
        var overlay = new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Pre-index only catalog tool IDs and aliases in a single pass over sessionPath directories
        // (preserving exact PATH and PATHEXT precedence) instead of issuing thousands of File.Exists calls.
        var wantedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CommandToolSpec baseSpec in CommandKnowledgeCatalog.All)
        {
            if (!string.IsNullOrWhiteSpace(baseSpec.ToolId))
                wantedNames.Add(baseSpec.ToolId);
            foreach (string alias in baseSpec.Aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                    wantedNames.Add(alias);
            }
        }

        Dictionary<string, string> sessionExeIndex = BuildSessionPathExecutableIndex(sessionPath, pathExt, wantedNames);
        string userProfile = userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Dictionary<string, string> diskScoopIndex = BuildScoopDiskShimIndex(userProfile, wantedNames);

        foreach (CommandToolSpec baseSpec in CommandKnowledgeCatalog.All)
        {
            (string? exe, string? realPath, string resolutionKind, ProviderAvailabilityState sessionState) =
                ResolveFromPrebuiltIndex(baseSpec.ToolId, sessionExeIndex, diskScoopIndex);

            // Also check aliases (e.g. workctl-next, wctl, py, python3) if primary toolId was not on sessionPath.
            if (sessionState is ProviderAvailabilityState.Unavailable or ProviderAvailabilityState.DiscoveredOnDisk)
            {
                foreach (string alias in baseSpec.Aliases)
                {
                    var aliasRes = ResolveFromPrebuiltIndex(alias, sessionExeIndex, diskScoopIndex);
                    if (aliasRes.SessionState == ProviderAvailabilityState.ResolvableInSession)
                    {
                        (exe, realPath, resolutionKind, sessionState) = aliasRes;
                        break;
                    }
                }
            }

            string? verifiedVersion = null;
            CommandAvailabilityState effectiveAvailability;

            if (sessionState == ProviderAvailabilityState.ResolvableInSession)
            {
                effectiveAvailability = CommandAvailabilityState.Installed;
                if (_cache.TryGetValue(baseSpec.ToolId, out CacheEntry? cached) &&
                    now < cached.ExpiresAtUtc &&
                    !string.IsNullOrWhiteSpace(cached.Snapshot.DetectedVersion) &&
                    PathsMatch(realPath ?? exe, cached.Snapshot.ResolvedRealPath ?? cached.Snapshot.ExecutablePath))
                {
                    verifiedVersion = cached.Snapshot.DetectedVersion;
                    resolutionKind = $"{resolutionKind}:VersionVerified";
                }
            }
            else if (sessionState == ProviderAvailabilityState.DiscoveredOnDisk)
            {
                // Disk-only Scoop shim is NOT runnable in this session; abstain from actionable completions.
                effectiveAvailability = CommandAvailabilityState.Unavailable;
            }
            else if (string.Equals(baseSpec.ToolId, "workctl", StringComparison.OrdinalIgnoreCase) &&
                     baseSpec.Availability == CommandAvailabilityState.Available)
            {
                effectiveAvailability = CommandAvailabilityState.Available;
            }
            else
            {
                effectiveAvailability = CommandAvailabilityState.Unavailable;
            }

            CommandToolSpec updated = baseSpec with
            {
                Availability = effectiveAvailability,
                VerifiedVersion = verifiedVersion,
                ExecutablePath = exe,
                ResolvedRealPath = realPath,
                ResolutionKind = resolutionKind,
                Provenance = baseSpec.Provenance
            };
            overlay[updated.ToolId] = updated;
            foreach (string alias in updated.Aliases)
                overlay[alias] = updated;
        }

        return overlay;
    }

    private static Dictionary<string, string> BuildSessionPathExecutableIndex(
        string? sessionPath,
        string? pathExt,
        HashSet<string> wantedNames)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(sessionPath) || wantedNames.Count == 0)
            return result;

        string effectivePathExt = string.IsNullOrWhiteSpace(pathExt)
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD;.VBS;.VBE;.JS;.JSE;.WSF;.WSH;.MSC;.PS1")
            : pathExt;

        var extRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int rank = 0;
        foreach (string rawExt in effectivePathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string norm = rawExt.StartsWith('.') ? rawExt : "." + rawExt;
            extRank.TryAdd(norm, rank++);
        }
        foreach (string required in new[] { ".exe", ".cmd", ".bat", ".com", ".ps1" })
        {
            extRank.TryAdd(required, rank++);
        }

        foreach (string rawDir in sessionPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir))
                continue;

            IEnumerable<string> files;
            try
            {
                if (!Directory.Exists(dir))
                    continue;
                files = Directory.EnumerateFiles(dir);
            }
            catch
            {
                continue;
            }

            // Collect best PATHEXT match within this single directory before merging into result
            // so PATH directory order and PATHEXT extension priority are both strictly preserved.
            Dictionary<string, (string FullPath, int Rank)>? dirMatches = null;
            try
            {
                foreach (string fullPath in files)
                {
                    string fileName = Path.GetFileName(fullPath);
                    int dot = fileName.LastIndexOf('.');
                    if (dot <= 0)
                        continue;

                    string stem = fileName[..dot];
                    if (!wantedNames.Contains(stem) || result.ContainsKey(stem))
                        continue;

                    string ext = fileName[dot..];
                    if (!extRank.TryGetValue(ext, out int thisRank))
                        continue;

                    dirMatches ??= new Dictionary<string, (string, int)>(StringComparer.OrdinalIgnoreCase);
                    if (!dirMatches.TryGetValue(stem, out var existing) || thisRank < existing.Rank)
                    {
                        dirMatches[stem] = (fullPath, thisRank);
                    }
                }
            }
            catch
            {
                // Ignore unreadable directory entries and continue with remaining PATH entries.
            }

            if (dirMatches is not null)
            {
                foreach (var kv in dirMatches)
                    result.TryAdd(kv.Key, kv.Value.FullPath);

                if (result.Count == wantedNames.Count)
                    break;
            }
        }

        return result;
    }

    private static Dictionary<string, string> BuildScoopDiskShimIndex(string? userProfile, HashSet<string> wantedNames)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(userProfile) || wantedNames.Count == 0)
            return result;

        string shimsDir = Path.Combine(userProfile, "scoop", "shims");
        if (!Directory.Exists(shimsDir))
            return result;

        var extRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [".exe"] = 0,
            [".cmd"] = 1,
            [".ps1"] = 2
        };

        var bestRanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string fullPath in Directory.EnumerateFiles(shimsDir))
            {
                string fileName = Path.GetFileName(fullPath);
                int dot = fileName.LastIndexOf('.');
                if (dot <= 0)
                    continue;
                string stem = fileName[..dot];
                if (!wantedNames.Contains(stem))
                    continue;
                string ext = fileName[dot..];
                if (!extRank.TryGetValue(ext, out int r))
                    continue;
                if (!bestRanks.TryGetValue(stem, out int prev) || r < prev)
                {
                    bestRanks[stem] = r;
                    result[stem] = fullPath;
                }
            }
        }
        catch
        {
            // Best-effort diagnostics only.
        }

        return result;
    }

    private static (string? ExePath, string? RealPath, string ResolutionKind, ProviderAvailabilityState SessionState)
        ResolveFromPrebuiltIndex(
            string toolId,
            Dictionary<string, string> sessionExeIndex,
            Dictionary<string, string> diskScoopIndex)
    {
        if (string.IsNullOrWhiteSpace(toolId))
            return (null, null, "Unavailable", ProviderAvailabilityState.Unavailable);

        if (sessionExeIndex.TryGetValue(toolId, out string? sessionExe))
        {
            string? shimTarget = TryResolveScoopShimTarget(sessionExe);
            if (!string.IsNullOrWhiteSpace(shimTarget) && File.Exists(shimTarget))
                return (Path.GetFullPath(sessionExe), Path.GetFullPath(shimTarget), "SessionPath:ScoopShim", ProviderAvailabilityState.ResolvableInSession);

            try
            {
                FileSystemInfo? target = File.ResolveLinkTarget(sessionExe, returnFinalTarget: true);
                if (target is not null && File.Exists(target.FullName))
                    return (Path.GetFullPath(sessionExe), Path.GetFullPath(target.FullName), "SessionPath:Symlink", ProviderAvailabilityState.ResolvableInSession);
            }
            catch
            {
                // Fall back to direct path
            }

            return (Path.GetFullPath(sessionExe), Path.GetFullPath(sessionExe), "SessionPath", ProviderAvailabilityState.ResolvableInSession);
        }

        if (diskScoopIndex.TryGetValue(toolId, out string? diskShim))
        {
            string? shimTarget = TryResolveScoopShimTarget(diskShim);
            string real = !string.IsNullOrWhiteSpace(shimTarget) && File.Exists(shimTarget)
                ? Path.GetFullPath(shimTarget)
                : Path.GetFullPath(diskShim);
            return (Path.GetFullPath(diskShim), real, "DiskOnlyNotOnSessionPath", ProviderAvailabilityState.DiscoveredOnDisk);
        }

        return (null, null, "Unavailable", ProviderAvailabilityState.Unavailable);
    }

    /// <summary>
    /// Resolves a tool strictly against the target session's effective PATH first.
    /// If absent from session PATH, checks whether a Scoop shim exists on disk so callers can
    /// distinguish DiscoveredOnDisk (not runnable in this session) from Unavailable.
    /// </summary>
    public static (string? ExePath, string? RealPath, string ResolutionKind, ProviderAvailabilityState SessionState)
        ResolveExecutableForSessionPath(
            string toolId,
            string? sessionPath,
            string? pathExt = null,
            string? userProfileOverride = null)
    {
        if (string.IsNullOrWhiteSpace(toolId))
            return (null, null, "Unavailable", ProviderAvailabilityState.Unavailable);

        string? sessionExe = TerminalEngine.ConPtyTerminalSession.FindCommandOnPath(toolId, sessionPath, pathExt);
        if (!string.IsNullOrWhiteSpace(sessionExe) && File.Exists(sessionExe))
        {
            string? shimTarget = TryResolveScoopShimTarget(sessionExe);
            if (!string.IsNullOrWhiteSpace(shimTarget) && File.Exists(shimTarget))
                return (Path.GetFullPath(sessionExe), Path.GetFullPath(shimTarget), "SessionPath:ScoopShim", ProviderAvailabilityState.ResolvableInSession);

            try
            {
                FileSystemInfo? target = File.ResolveLinkTarget(sessionExe, returnFinalTarget: true);
                if (target is not null && File.Exists(target.FullName))
                    return (Path.GetFullPath(sessionExe), Path.GetFullPath(target.FullName), "SessionPath:Symlink", ProviderAvailabilityState.ResolvableInSession);
            }
            catch
            {
                // Fall back to direct path
            }

            return (Path.GetFullPath(sessionExe), Path.GetFullPath(sessionExe), "SessionPath", ProviderAvailabilityState.ResolvableInSession);
        }

        // Not resolvable in session PATH; check disk-only Scoop shim for truthful diagnostics only.
        string userProfile = userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string[] shimCandidates =
            [
                Path.Combine(userProfile, "scoop", "shims", $"{toolId}.exe"),
                Path.Combine(userProfile, "scoop", "shims", $"{toolId}.cmd"),
                Path.Combine(userProfile, "scoop", "shims", $"{toolId}.ps1")
            ];
            string? diskShim = shimCandidates.FirstOrDefault(File.Exists);
            if (!string.IsNullOrWhiteSpace(diskShim))
            {
                string? shimTarget = TryResolveScoopShimTarget(diskShim);
                string real = !string.IsNullOrWhiteSpace(shimTarget) && File.Exists(shimTarget)
                    ? Path.GetFullPath(shimTarget)
                    : Path.GetFullPath(diskShim);
                return (Path.GetFullPath(diskShim), real, "DiskOnlyNotOnSessionPath", ProviderAvailabilityState.DiscoveredOnDisk);
            }
        }

        return (null, null, "Unavailable", ProviderAvailabilityState.Unavailable);
    }

    private static bool PathsMatch(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    public static (string? ExePath, string? RealPath, string ResolutionKind) ResolveExecutableAndShim(string toolId)
    {
        string? exe = ProcessRunner.FindExecutableOnPath(toolId);
        bool diskOnlyFallback = false;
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
                diskOnlyFallback = !string.IsNullOrWhiteSpace(exe);
            }
        }

        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return (null, null, "Unavailable");

        // Resolve Scoop .shim sidecar if present (read-only text file, never executes the binary).
        string? shimTarget = TryResolveScoopShimTarget(exe);
        if (!string.IsNullOrWhiteSpace(shimTarget) && File.Exists(shimTarget))
            return (exe, Path.GetFullPath(shimTarget), diskOnlyFallback ? "ScoopShimDiskOnly" : "ScoopShim");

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
