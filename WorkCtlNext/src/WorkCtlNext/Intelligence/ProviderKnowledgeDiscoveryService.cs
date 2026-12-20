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

    private sealed record CapabilityCacheEntry(
        string CacheKey,
        string IdentityStamp,
        DiscoveredProviderCapabilities Capabilities,
        CommandToolSpec? MergedSpec,
        DateTimeOffset ExpiresAtUtc);

    public const int MaxConcurrentCapabilityProbes = 3;
    public const int MaxCapabilityCacheEntries = 128;

    private readonly IProcessRunner _runner;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CapabilityCacheEntry> _capabilityCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<DiscoveredProviderCapabilities>>> _inFlightCapabilityProbes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<DiscoveredProviderCapabilities>>> _inFlightReverifies = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _capabilityProbeGate = new(MaxConcurrentCapabilityProbes, MaxConcurrentCapabilityProbes);

    internal int InFlightReverifyCount => _inFlightReverifies.Count;
    private readonly object _capabilityCacheEvictionLock = new();
    private sealed record SharedDynamicOverlayState(
        IReadOnlyDictionary<string, CommandToolSpec> Overlay,
        DateTimeOffset ExpiresAtUtc);

    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _cacheTtl;
    private readonly IReadOnlyList<string>? _explicitlyApprovedProbeRoots;
    private volatile SharedDynamicOverlayState? _sharedDynamicOverlayState;
    private long _invalidationEpoch;
    private int _activeCapabilityProbes;
    private int _maxObservedConcurrentProbes;

    private static readonly Lazy<IReadOnlyDictionary<string, CommandToolSpec>> s_failClosedUnavailableOverlay = new(() =>
    {
        var dict = new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (CommandToolSpec baseSpec in CommandKnowledgeCatalog.All)
        {
            CommandAvailabilityState avail = string.Equals(baseSpec.ToolId, "workctl", StringComparison.OrdinalIgnoreCase) &&
                                             baseSpec.Availability == CommandAvailabilityState.Available
                ? CommandAvailabilityState.Available
                : CommandAvailabilityState.Unavailable;
            CommandToolSpec updated = baseSpec with
            {
                Availability = avail,
                ResolutionKind = "FailClosedAwaitingPreparedSnapshot"
            };
            dict[updated.ToolId] = updated;
            foreach (string alias in updated.Aliases)
                dict[alias] = updated;
        }
        return dict;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// O(1) allocation-free fail-closed overlay used on hot paths when a session has an explicit
    /// EffectivePath but its PreparedCompletionSnapshot is still refreshing asynchronously (B1).
    /// </summary>
    public static IReadOnlyDictionary<string, CommandToolSpec> FailClosedUnavailableOverlay => s_failClosedUnavailableOverlay.Value;

    public int ActiveCapabilityProbeCount => Volatile.Read(ref _activeCapabilityProbes);
    public int MaxObservedConcurrentProbes => Volatile.Read(ref _maxObservedConcurrentProbes);
    public int CapabilityCacheCount => _capabilityCache.Count;

    public ProviderKnowledgeDiscoveryService(
        IProcessRunner runner,
        TimeSpan? probeTimeout = null,
        TimeSpan? cacheTtl = null,
        IReadOnlyList<string>? explicitlyApprovedProbeRoots = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _probeTimeout = probeTimeout ?? TimeSpan.FromMilliseconds(1500);
        _cacheTtl = cacheTtl ?? TimeSpan.FromMinutes(10);
        _explicitlyApprovedProbeRoots = explicitlyApprovedProbeRoots;
    }

    public void InvalidateAll()
    {
        _cache.Clear();
        _capabilityCache.Clear();
        ResetSharedOverlayCache();
    }

    public void Invalidate(string toolId)
    {
        if (!string.IsNullOrWhiteSpace(toolId))
        {
            string key = CommandKnowledgeCatalog.NormalizeToolToken(toolId);
            _cache.TryRemove(key, out _);
            foreach (KeyValuePair<string, CapabilityCacheEntry> kv in _capabilityCache)
            {
                if (string.Equals(kv.Value.Capabilities.ToolId, key, StringComparison.OrdinalIgnoreCase))
                    _capabilityCache.TryRemove(kv.Key, out _);
            }
            ResetSharedOverlayCache();
        }
    }

    private void ResetSharedOverlayCache()
    {
        Interlocked.Increment(ref _invalidationEpoch);
        _sharedDynamicOverlayState = null;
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
        foreach (KeyValuePair<string, CapabilityCacheEntry> kv in _capabilityCache)
        {
            string? capExe = kv.Value.Capabilities.ResolvedExecutablePath;
            if (IsSameOrDescendantPath(capExe, normChanged))
            {
                if (_capabilityCache.TryRemove(kv.Key, out _))
                    removed++;
            }
        }
        if (removed > 0)
            ResetSharedOverlayCache();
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
        string? userProfileOverride = null,
        IReadOnlyList<string>? untrustedRoots = null,
        Func<IReadOnlyList<string>?>? untrustedRootsProvider = null)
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

            // Merge dynamically discovered capabilities for the exact resolved executable identity (B1/B2).
            if (sessionState == ProviderAvailabilityState.ResolvableInSession)
            {
                CapabilityCacheEntry? matchedCap = FindMatchingCapabilityEntry(
                    baseSpec.ToolId,
                    realPath ?? exe,
                    now,
                    scheduleBackgroundReverifyOnMismatch: true,
                    untrustedRoots: untrustedRoots,
                    untrustedRootsProvider: untrustedRootsProvider);
                if (matchedCap?.MergedSpec is { } capSpec)
                {
                    updated = capSpec with
                    {
                        Availability = CommandAvailabilityState.Installed,
                        ExecutablePath = exe ?? capSpec.ExecutablePath,
                        ResolvedRealPath = realPath ?? capSpec.ResolvedRealPath,
                        ResolutionKind = $"{resolutionKind}:DynamicVerified"
                    };
                }
            }

            overlay[updated.ToolId] = updated;
            foreach (string alias in updated.Aliases)
                overlay[alias] = updated;
        }

        // Also surface non-catalog approved dynamic providers whose resolved executable is on sessionPath,
        // strictly following actual session PATH directory precedence (Phase 2.0 H5) rather than arbitrary cache order.
        if (!string.IsNullOrWhiteSpace(sessionPath))
        {
            string[] pathDirs = sessionPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var bestNonCatalogByTool = new Dictionary<string, (CapabilityCacheEntry Entry, int DirRank)>(StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, CapabilityCacheEntry> kv in _capabilityCache)
            {
                CapabilityCacheEntry capEntry = kv.Value;
                if (now >= capEntry.ExpiresAtUtc || capEntry.MergedSpec is null)
                    continue;
                if (overlay.ContainsKey(capEntry.MergedSpec.ToolId))
                    continue;
                string? capExe = capEntry.Capabilities.ResolvedExecutablePath;
                if (string.IsNullOrWhiteSpace(capExe))
                    continue;
                string? capDir = Path.GetDirectoryName(capExe);
                if (string.IsNullOrWhiteSpace(capDir))
                    continue;

                int dirRank = -1;
                for (int i = 0; i < pathDirs.Length; i++)
                {
                    if (PathsMatch(pathDirs[i], capDir))
                    {
                        dirRank = i;
                        break;
                    }
                }
                if (dirRank < 0)
                    continue;

                // Verify executable identity matches cached stamp (H4) before surfacing; if replaced in place,
                // skip stale entry and schedule bounded background re-verification.
                string currentStamp = BuildFastFileIdentityStamp(capExe);
                if (!string.Equals(currentStamp, capEntry.IdentityStamp, StringComparison.Ordinal))
                {
                    _ = ScheduleBackgroundCapabilityReverify(
                        capEntry.Capabilities.ToolId,
                        capExe,
                        untrustedRoots,
                        untrustedRootsProvider);
                    continue;
                }

                string toolKey = capEntry.MergedSpec.ToolId;
                if (!bestNonCatalogByTool.TryGetValue(toolKey, out var existingBest) ||
                    dirRank < existingBest.DirRank ||
                    (dirRank == existingBest.DirRank && capEntry.Capabilities.CapturedAtUtc > existingBest.Entry.Capabilities.CapturedAtUtc))
                {
                    bestNonCatalogByTool[toolKey] = (capEntry, dirRank);
                }
            }

            foreach ((CapabilityCacheEntry winner, _) in bestNonCatalogByTool.Values)
            {
                CommandToolSpec spec = winner.MergedSpec!;
                overlay[spec.ToolId] = spec;
                foreach (string alias in spec.Aliases)
                    overlay[alias] = spec;
            }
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

        // F1.1: Enforce full provider provenance authorization right before subprocess launch.
        if (!AuthorizeProviderProbeExecution(
                toolId,
                exePath,
                allowNonExeShim: false,
                untrustedRoots: null,
                explicitlyApprovedRoots: _explicitlyApprovedProbeRoots,
                out _))
        {
            return null;
        }

        try
        {
            SubprocessResult res = await _runner.RunAsync(
                exePath,
                args,
                workingDirectory: EnsureNeutralIsolatedProbeDirectory(),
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

    /// <summary>
    /// R8.2A.2 Phase 1 dynamic capability discovery with strict security isolation:
    /// - Unknown providers without an approved discovery contract are NEVER executed.
    /// - Verified absolute executable paths only (no relative names, no repo-local shadowing, no UNC).
    /// - Neutral isolated empty working directory (%LOCALAPPDATA%\WorkCtl\probe-cwd).
    /// - Bounded global concurrency (max 3), duplicate refresh coalescing, bounded cache (max 128).
    /// - Git defense-in-depth config overrides (-c core.fsmonitor=false -c core.pager=cat -c protocol.ext.allow=never)
    ///   and env sanitization (GIT_CONFIG_NOSYSTEM=1, GIT_CONFIG_GLOBAL=NUL, GIT_TERMINAL_PROMPT=0).
    /// - Untrusted stdout/stderr sanitized (ANSI/OSC/hostile instruction/secret stripping, 256 KB cap).
    /// - Discovered capabilities are strictly descriptive knowledge, NEVER execution authorization.
    /// </summary>
    public Task<DiscoveredProviderCapabilities> DiscoverCapabilitiesAsync(
        string toolId,
        string? explicitAbsoluteExePath = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? untrustedRoots = null,
        Func<IReadOnlyList<string>?>? untrustedRootsProvider = null)
    {
        string normalized = CommandKnowledgeCatalog.NormalizeToolToken(toolId);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return Task.FromResult(new DiscoveredProviderCapabilities(
                ToolId: toolId ?? string.Empty,
                ResolvedExecutablePath: null,
                VerifiedVersion: null,
                CapabilitySchemaVersion: "r8.2a.2-v1",
                Mechanism: ProviderDiscoveryMechanism.CuratedCatalogFallback,
                Provenance: UnifiedKnowledgeProvenance.Unknown,
                Freshness: KnowledgeFreshnessState.Unknown,
                Commands: [],
                CapturedAtUtc: DateTimeOffset.UtcNow,
                FromCache: false,
                RequiresApprovedContract: true));
        }

        // Security invariant (Section 6/7): Unknown providers MUST NEVER be executed automatically.
        ApprovedProviderDiscoveryContract? contract = ApprovedProviderDiscoveryContracts.TryGet(normalized);
        if (contract is null)
        {
            return Task.FromResult(new DiscoveredProviderCapabilities(
                ToolId: normalized,
                ResolvedExecutablePath: null,
                VerifiedVersion: null,
                CapabilitySchemaVersion: "r8.2a.2-v1",
                Mechanism: ProviderDiscoveryMechanism.CuratedCatalogFallback,
                Provenance: UnifiedKnowledgeProvenance.Unknown,
                Freshness: KnowledgeFreshnessState.Unknown,
                Commands: [],
                CapturedAtUtc: DateTimeOffset.UtcNow,
                FromCache: false,
                RequiresApprovedContract: true));
        }

        IReadOnlyList<string>? effectiveUntrustedRoots = MergeUntrustedRoots(untrustedRoots, untrustedRootsProvider?.Invoke());
        string? resolvedExe = null;
        if (!string.IsNullOrWhiteSpace(explicitAbsoluteExePath))
        {
            if (AuthorizeProviderProbeExecution(normalized, explicitAbsoluteExePath, contract.AllowNonExeShim, effectiveUntrustedRoots, _explicitlyApprovedProbeRoots, out _))
                resolvedExe = NormalizeExecutablePathForIdentity(explicitAbsoluteExePath);
        }
        else
        {
            (_, string? realPath, _) = ResolveExecutableAndShim(normalized);
            if (!string.IsNullOrWhiteSpace(realPath) &&
                AuthorizeProviderProbeExecution(normalized, realPath, contract.AllowNonExeShim, effectiveUntrustedRoots, _explicitlyApprovedProbeRoots, out _))
                resolvedExe = NormalizeExecutablePathForIdentity(realPath);
        }

        if (string.IsNullOrWhiteSpace(resolvedExe))
        {
            return Task.FromResult(new DiscoveredProviderCapabilities(
                ToolId: normalized,
                ResolvedExecutablePath: null,
                VerifiedVersion: null,
                CapabilitySchemaVersion: contract.CapabilitySchemaVersion,
                Mechanism: contract.Mechanism,
                Provenance: UnifiedKnowledgeProvenance.Unknown,
                Freshness: KnowledgeFreshnessState.Unavailable,
                Commands: [],
                CapturedAtUtc: DateTimeOffset.UtcNow,
                FromCache: false));
        }

        string identityStamp = BuildFastFileIdentityStamp(resolvedExe);
        string cacheKey = BuildNormalizedCapabilityIdentityKey(normalized, resolvedExe, identityStamp, contract.CapabilitySchemaVersion);

        if (!forceRefresh &&
            _capabilityCache.TryGetValue(cacheKey, out CapabilityCacheEntry? existing) &&
            DateTimeOffset.UtcNow < existing.ExpiresAtUtc)
        {
            return Task.FromResult(existing.Capabilities with { FromCache = true });
        }

        // True single-flight coalescing via Lazy<Task> (ExecutionAndPublication) so concurrent callers
        // for the exact same (tool, canonicalExePath, fileIdentityStamp, schemaVersion) launch at most
        // one probe, and individual caller cancellation never aborts the shared operation for others (B3).
        // Caller-specific authorization already ran above before joining any shared cache or in-flight probe.
        Lazy<Task<DiscoveredProviderCapabilities>> lazy = _inFlightCapabilityProbes.GetOrAdd(
            cacheKey,
            _ => new Lazy<Task<DiscoveredProviderCapabilities>>(
                () => ExecuteCoalescedCapabilityProbeAsync(
                    normalized,
                    contract,
                    resolvedExe,
                    identityStamp,
                    cacheKey,
                    untrustedRoots,
                    untrustedRootsProvider),
                LazyThreadSafetyMode.ExecutionAndPublication));

        Task<DiscoveredProviderCapabilities> sharedTask = lazy.Value;
        return cancellationToken.CanBeCanceled
            ? AwaitCallerCancellableAsync(sharedTask, cancellationToken)
            : sharedTask;
    }

    private static async Task<DiscoveredProviderCapabilities> AwaitCallerCancellableAsync(
        Task<DiscoveredProviderCapabilities> sharedTask,
        CancellationToken cancellationToken)
    {
        return await sharedTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<DiscoveredProviderCapabilities> ExecuteCoalescedCapabilityProbeAsync(
        string normalizedToolId,
        ApprovedProviderDiscoveryContract contract,
        string resolvedExe,
        string identityStamp,
        string cacheKey,
        IReadOnlyList<string>? untrustedRoots = null,
        Func<IReadOnlyList<string>?>? untrustedRootsProvider = null)
    {
        bool gateAcquired = false;
        long startInvalidationEpoch = Volatile.Read(ref _invalidationEpoch);

        // R-03: Separate semaphore queue wait lifetime from probe execution timeout so queued probes
        // do not burn their execution budget waiting on the concurrency semaphore.
        using var queueWaitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(2000, _probeTimeout.TotalMilliseconds * 2 + 1000)));
        try
        {
            await _capabilityProbeGate.WaitAsync(queueWaitCts.Token).ConfigureAwait(false);
            gateAcquired = true;

            // Re-enforce authorization and file identity right before launching any subprocess to account for
            // project/context or executable-replacement changes that occurred while this refresh was queued (T15).
            IReadOnlyList<string>? preExecUntrustedRoots = MergeUntrustedRoots(untrustedRoots, untrustedRootsProvider?.Invoke());
            string liveStamp = BuildFastFileIdentityStamp(resolvedExe);
            if (!string.Equals(liveStamp, identityStamp, StringComparison.Ordinal) ||
                !AuthorizeProviderProbeExecution(normalizedToolId, resolvedExe, contract.AllowNonExeShim, preExecUntrustedRoots, _explicitlyApprovedProbeRoots, out _))
            {
                return new DiscoveredProviderCapabilities(
                    ToolId: normalizedToolId,
                    ResolvedExecutablePath: null,
                    VerifiedVersion: null,
                    CapabilitySchemaVersion: contract.CapabilitySchemaVersion,
                    Mechanism: contract.Mechanism,
                    Provenance: UnifiedKnowledgeProvenance.Unknown,
                    Freshness: KnowledgeFreshnessState.Unavailable,
                    Commands: [],
                    CapturedAtUtc: DateTimeOffset.UtcNow,
                    FromCache: false,
                    Completeness: DiscoveryCompleteness.FailedDiscovery);
            }

            using var probeExecCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(3000, _probeTimeout.TotalMilliseconds * 3 + 1000)));
            CancellationToken opToken = probeExecCts.Token;

            int current = Interlocked.Increment(ref _activeCapabilityProbes);
            int observed;
            do
            {
                observed = Volatile.Read(ref _maxObservedConcurrentProbes);
                if (current <= observed) break;
            } while (Interlocked.CompareExchange(ref _maxObservedConcurrentProbes, current, observed) != observed);

            string neutralCwd = EnsureNeutralIsolatedProbeDirectory();
            IReadOnlyDictionary<string, string?> envOverrides =
                ApprovedProviderDiscoveryContracts.BuildProbeEnvironmentOverrides(contract.RequiresGitHardening);

            string? detectedVersion = null;
            bool anyTruncated = false;
            int rejectedLines = 0;
            bool probeFailed = false;
            bool capProbeReturnedNonZero = false;
            bool jsonMalformed = false;

            if (contract.VersionArgs.Count > 0)
            {
                IReadOnlyList<string> verArgs = ApprovedProviderDiscoveryContracts.BuildEffectiveProbeArgs(contract, contract.VersionArgs);
                SubprocessResult verRes = await _runner.RunBoundedAsync(
                    resolvedExe,
                    verArgs,
                    neutralCwd,
                    _probeTimeout,
                    envOverrides,
                    DynamicDiscoveryProbeSanitizer.MaxProbeBytes,
                    opToken).ConfigureAwait(false);

                if (verRes.OutputTruncated) anyTruncated = true;
                if (verRes.StartFailed || verRes.TimedOut || verRes.Cancelled)
                {
                    probeFailed = true;
                }
                else if (verRes.ExitCode == 0)
                {
                    (string cleanVer, int verRejected, bool verTrunc) = DynamicDiscoveryProbeSanitizer.SanitizeRawOutput(verRes.Stdout);
                    rejectedLines += verRejected;
                    if (verTrunc) anyTruncated = true;
                    string? firstLine = cleanVer.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
                    if (!string.IsNullOrWhiteSpace(firstLine))
                        detectedVersion = firstLine.Length > 80 ? firstLine[..80] : firstLine;
                }
            }

            IReadOnlyList<DiscoveredCapabilityEntry> commands = [];
            if (contract.CapabilityProbeArgs is { Count: > 0 })
            {
                IReadOnlyList<string> capArgs = ApprovedProviderDiscoveryContracts.BuildEffectiveProbeArgs(contract, contract.CapabilityProbeArgs);
                SubprocessResult capRes = await _runner.RunBoundedAsync(
                    resolvedExe,
                    capArgs,
                    neutralCwd,
                    _probeTimeout,
                    envOverrides,
                    DynamicDiscoveryProbeSanitizer.MaxProbeBytes,
                    opToken).ConfigureAwait(false);

                if (capRes.OutputTruncated) anyTruncated = true;
                if (capRes.StartFailed || capRes.TimedOut || capRes.Cancelled)
                {
                    probeFailed = true;
                }
                else
                {
                    string combined = !string.IsNullOrWhiteSpace(capRes.Stdout) ? capRes.Stdout : capRes.Stderr;
                    if (contract.ExpectsJsonMetadata)
                    {
                        var parsed = DynamicDiscoveryProbeSanitizer.ParseStructuredJsonMetadata(combined, detectedVersion);
                        commands = parsed.Commands;
                        detectedVersion = parsed.DetectedVersion ?? detectedVersion;
                        rejectedLines += parsed.RejectedLines;
                        if (parsed.Truncated) anyTruncated = true;
                        if (commands.Count == 0 && !string.IsNullOrWhiteSpace(combined))
                            jsonMalformed = true;
                    }
                    else
                    {
                        var parsed = DynamicDiscoveryProbeSanitizer.ParseBoundedHelpOutput(combined, detectedVersion);
                        commands = parsed.Commands;
                        rejectedLines += parsed.RejectedLines;
                        if (parsed.Truncated) anyTruncated = true;
                    }

                    if (capRes.ExitCode != 0)
                    {
                        capProbeReturnedNonZero = true;
                        probeFailed = true;
                    }
                }
            }

            if (jsonMalformed)
                probeFailed = true;

            bool hasVerifiedOutput = !probeFailed && (commands.Count > 0 || !string.IsNullOrWhiteSpace(detectedVersion));

            // H3: Strictly distinguish AuthoritativeComplete, PartialDiscovery, CuratedFallback, and FailedDiscovery.
            // Truncated, nonzero-failed, malformed, or bounded-help output is NEVER treated as AuthoritativeComplete.
            DiscoveryCompleteness completeness;
            if (probeFailed || capProbeReturnedNonZero || jsonMalformed)
            {
                completeness = DiscoveryCompleteness.FailedDiscovery;
            }
            else if (!anyTruncated &&
                     commands.Count > 0 &&
                     (contract.ProducesAuthoritativeCompleteSchema ||
                      (contract.ExpectsJsonMetadata &&
                       contract.Mechanism is ProviderDiscoveryMechanism.MachineReadableMetadata or ProviderDiscoveryMechanism.StructuredCliMetadata)))
            {
                completeness = DiscoveryCompleteness.AuthoritativeComplete;
            }
            else if (hasVerifiedOutput)
            {
                completeness = DiscoveryCompleteness.PartialDiscovery;
            }
            else
            {
                completeness = DiscoveryCompleteness.CuratedFallback;
            }

            var caps = new DiscoveredProviderCapabilities(
                ToolId: normalizedToolId,
                ResolvedExecutablePath: resolvedExe,
                VerifiedVersion: detectedVersion,
                CapabilitySchemaVersion: contract.CapabilitySchemaVersion,
                Mechanism: contract.Mechanism,
                Provenance: hasVerifiedOutput
                    ? UnifiedKnowledgeProvenance.VerifiedProviderDiscovery
                    : (probeFailed ? UnifiedKnowledgeProvenance.Unknown : UnifiedKnowledgeProvenance.VersionedStatic),
                Freshness: probeFailed ? KnowledgeFreshnessState.Unavailable : KnowledgeFreshnessState.Verified,
                Commands: commands,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                FromCache: false,
                OutputTruncated: anyTruncated,
                RequiresApprovedContract: false,
                RejectedHostileLines: rejectedLines,
                Completeness: completeness);

            // Never permanently poison the capability cache with failed/timed-out/cancelled/malformed probes (B3),
            // and never commit an in-flight probe whose executable identity changed, was invalidated, or became untrusted mid-flight!
            bool invalidatedMidFlight = Volatile.Read(ref _invalidationEpoch) != startInvalidationEpoch;
            bool identityStillMatches = string.Equals(BuildFastFileIdentityStamp(resolvedExe), identityStamp, StringComparison.Ordinal);
            IReadOnlyList<string>? postProbeUntrustedRoots = MergeUntrustedRoots(untrustedRoots, untrustedRootsProvider?.Invoke());
            bool stillAuthorized = AuthorizeProviderProbeExecution(normalizedToolId, resolvedExe, contract.AllowNonExeShim, postProbeUntrustedRoots, _explicitlyApprovedProbeRoots, out _);
            if (!probeFailed && !invalidatedMidFlight && identityStillMatches && stillAuthorized)
            {
                CommandToolSpec? mergedSpec = BuildMergedToolSpecFromCapabilities(caps);
                lock (_capabilityCacheEvictionLock)
                {
                    EnforceBoundedCapabilityCacheSizeUnlocked();
                    _capabilityCache[cacheKey] = new CapabilityCacheEntry(
                        cacheKey,
                        identityStamp,
                        caps,
                        mergedSpec,
                        DateTimeOffset.UtcNow.Add(_cacheTtl));
                }
                _sharedDynamicOverlayState = null;
            }

            return caps;
        }
        finally
        {
            if (gateAcquired)
            {
                Interlocked.Decrement(ref _activeCapabilityProbes);
                _capabilityProbeGate.Release();
            }
            _inFlightCapabilityProbes.TryRemove(cacheKey, out _);
        }
    }

    /// <summary>
    /// Boundedly warms approved provider capability caches off the hot path for providers
    /// currently resolvable in the target session PATH (or current process PATH).
    /// </summary>
    public async Task WarmApprovedProvidersAsync(
        string? sessionPath = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? untrustedRoots = null,
        Func<IReadOnlyList<string>?>? untrustedRootsProvider = null)
    {
        var tasks = new List<Task>();
        foreach (ApprovedProviderDiscoveryContract contract in ApprovedProviderDiscoveryContracts.All)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            string? resolvedExe = null;
            if (!string.IsNullOrWhiteSpace(sessionPath))
            {
                (_, string? realPath, _, ProviderAvailabilityState state) =
                    ResolveExecutableForSessionPath(contract.ToolId, sessionPath);
                if (state == ProviderAvailabilityState.ResolvableInSession)
                    resolvedExe = realPath;
            }
            else
            {
                (_, string? realPath, _) = ResolveExecutableAndShim(contract.ToolId);
                resolvedExe = realPath;
            }

            IReadOnlyList<string>? effectiveUntrustedRoots = MergeUntrustedRoots(untrustedRoots, untrustedRootsProvider?.Invoke());
            if (string.IsNullOrWhiteSpace(resolvedExe) ||
                !AuthorizeProviderProbeExecution(contract.ToolId, resolvedExe, contract.AllowNonExeShim, effectiveUntrustedRoots, _explicitlyApprovedProbeRoots, out _))
                continue;

            tasks.Add(DiscoverCapabilitiesAsync(
                contract.ToolId,
                explicitAbsoluteExePath: resolvedExe,
                forceRefresh: false,
                cancellationToken: cancellationToken,
                untrustedRoots: untrustedRoots,
                untrustedRootsProvider: untrustedRootsProvider));
        }

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort bounded background warmup.
            }
        }
    }

    private CapabilityCacheEntry? FindMatchingCapabilityEntry(
        string toolId,
        string? resolvedExePath,
        DateTimeOffset now,
        bool scheduleBackgroundReverifyOnMismatch = true,
        IReadOnlyList<string>? untrustedRoots = null,
        Func<IReadOnlyList<string>?>? untrustedRootsProvider = null)
    {
        string normalized = CommandKnowledgeCatalog.NormalizeToolToken(toolId);
        string? currentStamp = !string.IsNullOrWhiteSpace(resolvedExePath)
            ? BuildFastFileIdentityStamp(resolvedExePath)
            : null;

        CapabilityCacheEntry? best = null;
        bool sawSamePathStaleIdentity = false;

        foreach (KeyValuePair<string, CapabilityCacheEntry> kv in _capabilityCache)
        {
            CapabilityCacheEntry entry = kv.Value;
            if (now >= entry.ExpiresAtUtc)
                continue;
            if (!string.Equals(entry.Capabilities.ToolId, normalized, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrWhiteSpace(resolvedExePath))
            {
                if (!PathsMatch(resolvedExePath, entry.Capabilities.ResolvedExecutablePath))
                    continue;

                // H4: Verify current executable identity stamp (lightweight stat metadata, zero hashing).
                // If an executable was replaced in-place at the same path, reject the stale entry and
                // schedule bounded background re-verification.
                if (!string.Equals(currentStamp, entry.IdentityStamp, StringComparison.Ordinal))
                {
                    sawSamePathStaleIdentity = true;
                    continue;
                }
            }
            if (best is null || entry.Capabilities.CapturedAtUtc > best.Capabilities.CapturedAtUtc)
                best = entry;
        }

        if (best is null && sawSamePathStaleIdentity && scheduleBackgroundReverifyOnMismatch && !string.IsNullOrWhiteSpace(resolvedExePath))
        {
            _ = ScheduleBackgroundCapabilityReverify(normalized, resolvedExePath, untrustedRoots, untrustedRootsProvider);
        }

        return best;
    }

    internal Task<DiscoveredProviderCapabilities>? ScheduleBackgroundCapabilityReverify(
        string toolId,
        string resolvedExePath,
        IReadOnlyList<string>? untrustedRoots = null,
        Func<IReadOnlyList<string>?>? untrustedRootsProvider = null,
        CancellationToken cancellationToken = default)
    {
        string normalizedTool = CommandKnowledgeCatalog.NormalizeToolToken(toolId);
        if (string.IsNullOrWhiteSpace(normalizedTool) || string.IsNullOrWhiteSpace(resolvedExePath))
            return null;

        ApprovedProviderDiscoveryContract? contract = ApprovedProviderDiscoveryContracts.TryGet(normalizedTool);
        if (contract is null)
            return null;

        IReadOnlyList<string>? effectiveUntrustedRoots = MergeUntrustedRoots(untrustedRoots, untrustedRootsProvider?.Invoke());
        if (!AuthorizeProviderProbeExecution(normalizedTool, resolvedExePath, contract.AllowNonExeShim, effectiveUntrustedRoots, _explicitlyApprovedProbeRoots, out _))
            return null;

        string canonicalExe = NormalizeExecutablePathForIdentity(resolvedExePath);
        string identityStamp = BuildFastFileIdentityStamp(canonicalExe);
        string reverifyKey = BuildNormalizedCapabilityIdentityKey(normalizedTool, canonicalExe, identityStamp, contract.CapabilitySchemaVersion);

        Lazy<Task<DiscoveredProviderCapabilities>> lazy = _inFlightReverifies.GetOrAdd(
            reverifyKey,
            key => new Lazy<Task<DiscoveredProviderCapabilities>>(
                () => Task.Run(async () =>
                {
                    try
                    {
                        return await DiscoverCapabilitiesAsync(
                            normalizedTool,
                            canonicalExe,
                            forceRefresh: true,
                            cancellationToken: cancellationToken,
                            untrustedRoots: untrustedRoots,
                            untrustedRootsProvider: untrustedRootsProvider).ConfigureAwait(false);
                    }
                    finally
                    {
                        _inFlightReverifies.TryRemove(key, out _);
                    }
                }),
                LazyThreadSafetyMode.ExecutionAndPublication));

        return lazy.Value;
    }

    internal static string NormalizeExecutablePathForIdentity(string path)
    {
        string full = Path.GetFullPath(path.Trim());
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    internal static string BuildNormalizedCapabilityIdentityKey(
        string normalizedToolId,
        string canonicalExePath,
        string identityStamp,
        string capabilitySchemaVersion)
        => $"{normalizedToolId}|{canonicalExePath}|{identityStamp}|{capabilitySchemaVersion}";

    private static IReadOnlyList<string>? MergeUntrustedRoots(
        IReadOnlyList<string>? staticRoots,
        IReadOnlyList<string>? dynamicRoots)
    {
        bool hasStatic = staticRoots is { Count: > 0 };
        bool hasDynamic = dynamicRoots is { Count: > 0 };
        if (!hasStatic && !hasDynamic) return null;
        if (hasStatic && !hasDynamic) return staticRoots;
        if (!hasStatic && hasDynamic) return dynamicRoots;

        var merged = new List<string>(staticRoots!.Count + dynamicRoots!.Count);
        foreach (string r in staticRoots)
        {
            if (!string.IsNullOrWhiteSpace(r) && !merged.Contains(r, StringComparer.OrdinalIgnoreCase))
                merged.Add(r);
        }
        foreach (string r in dynamicRoots!)
        {
            if (!string.IsNullOrWhiteSpace(r) && !merged.Contains(r, StringComparer.OrdinalIgnoreCase))
                merged.Add(r);
        }
        return merged.Count > 0 ? merged : null;
    }

    /// <summary>
    /// Returns a shared immutable runtime catalog overlay merging cached provider availability
    /// and dynamically discovered provider capabilities (reused across sessions with matching identities).
    /// Zero subprocesses, zero PATH scans — safe on hot completion paths. Rebuilds automatically on TTL expiry (B2/R-02).
    /// </summary>
    public IReadOnlyDictionary<string, CommandToolSpec> GetSharedDynamicProviderOverlay()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SharedDynamicOverlayState? cachedState = _sharedDynamicOverlayState;
        if (cachedState is not null && now < cachedState.ExpiresAtUtc)
            return cachedState.Overlay;

        var overlay = new Dictionary<string, CommandToolSpec>(GetCachedRuntimeCatalogOverlay(), StringComparer.OrdinalIgnoreCase);
        DateTimeOffset earliestExpiry = now.Add(_cacheTtl);

        foreach (KeyValuePair<string, CacheEntry> kv in _cache)
        {
            if (now < kv.Value.ExpiresAtUtc && kv.Value.ExpiresAtUtc < earliestExpiry)
                earliestExpiry = kv.Value.ExpiresAtUtc;
        }

        // Order oldest-to-newest so if multiple identities exist for the same tool, the freshest wins in the shared view.
        foreach (CapabilityCacheEntry capEntry in _capabilityCache.Values
                     .Where(e => now < e.ExpiresAtUtc && e.MergedSpec is not null)
                     .OrderBy(e => e.Capabilities.CapturedAtUtc))
        {
            if (capEntry.ExpiresAtUtc < earliestExpiry)
                earliestExpiry = capEntry.ExpiresAtUtc;

            CommandToolSpec spec = capEntry.MergedSpec!;
            overlay[spec.ToolId] = spec;
            foreach (string alias in spec.Aliases)
                overlay[alias] = spec;
        }

        IReadOnlyDictionary<string, CommandToolSpec> immutableView = overlay;
        _sharedDynamicOverlayState = new SharedDynamicOverlayState(immutableView, earliestExpiry);
        return immutableView;
    }

    public DiscoveredProviderCapabilities? TryGetCachedCapabilities(
        string toolId,
        string? explicitAbsoluteExePath = null,
        IReadOnlyList<string>? untrustedRoots = null,
        Func<IReadOnlyList<string>?>? untrustedRootsProvider = null)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return null;
        CapabilityCacheEntry? match = FindMatchingCapabilityEntry(
            toolId,
            explicitAbsoluteExePath,
            DateTimeOffset.UtcNow,
            scheduleBackgroundReverifyOnMismatch: true,
            untrustedRoots: untrustedRoots,
            untrustedRootsProvider: untrustedRootsProvider);
        return match is not null ? match.Capabilities with { FromCache = true } : null;
    }

    public IntelligenceStatusSummary BuildIntelligenceStatusSummary()
    {
        if (ActiveCapabilityProbeCount > 0)
        {
            return new IntelligenceStatusSummary(
                "Refreshing",
                [$"Active discovery probes: {ActiveCapabilityProbeCount}", $"Cached provider specs: {_capabilityCache.Count}"]);
        }

        var details = new List<string>();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int verifiedCount = 0;
        foreach (KeyValuePair<string, CapabilityCacheEntry> kv in _capabilityCache)
        {
            if (now >= kv.Value.ExpiresAtUtc) continue;
            verifiedCount++;
            DiscoveredProviderCapabilities c = kv.Value.Capabilities;
            details.Add($"{c.ToolId}: {c.VerifiedVersion ?? "verified"} ({c.Provenance}, {c.Commands.Count} commands, schema {c.CapabilitySchemaVersion})");
        }

        int liveInstalledCount = 0;
        int liveUnavailableCount = 0;
        foreach (KeyValuePair<string, CacheEntry> kv in _cache)
        {
            if (now >= kv.Value.ExpiresAtUtc) continue;
            if (kv.Value.Snapshot.Availability == CommandAvailabilityState.Installed)
                liveInstalledCount++;
            else if (kv.Value.Snapshot.Availability == CommandAvailabilityState.Unavailable)
                liveUnavailableCount++;
        }

        if (verifiedCount == 0 && liveInstalledCount == 0 && liveUnavailableCount > 0)
        {
            return new IntelligenceStatusSummary(
                "Unavailable",
                [$"No live providers available in current session ({liveUnavailableCount} probed unavailable)."]);
        }

        if (verifiedCount == 0 && _cache.IsEmpty)
        {
            return new IntelligenceStatusSummary(
                "Ready",
                ["Baseline: VERSIONED_STATIC curated catalog active; live provider discovery on demand."]);
        }

        if (details.Count == 0 && liveInstalledCount > 0)
        {
            details.Add($"Verified live providers in cache: {liveInstalledCount}");
        }

        return new IntelligenceStatusSummary("Ready", details);
    }

    private static CommandToolSpec? BuildMergedToolSpecFromCapabilities(DiscoveredProviderCapabilities caps)
    {
        CommandToolSpec? baseSpec = CommandKnowledgeCatalog.FindTool(caps.ToolId);
        var discoveredSubs = caps.Commands
            .Select(c => new CommandSubcommandSpec(
                Path: [c.Name],
                Summary: c.Summary,
                Usage: $"{caps.ToolId} {c.Name}",
                Options: c.Options.Select(o => new CommandOptionSpec(o, [], CommandOptionValueKind.Flag, $"Discovered option {o}")).ToList(),
                PositionalArgKinds: [],
                Risk: CommandRiskLevel.ReadOnly,
                Provenance: UnifiedProvenanceMapper.ToLegacy(c.Provenance),
                MinVersion: caps.VerifiedVersion,
                Availability: CommandAvailabilityState.Installed))
            .ToList();

        if (baseSpec is null)
        {
            // Dynamically discovered provider not in static catalog (e.g. Scenario A versioned mock CLI)
            if (discoveredSubs.Count == 0)
                return null;

            return new CommandToolSpec(
                ToolId: caps.ToolId,
                DisplayName: caps.ToolId,
                Aliases: [],
                Priority: 65,
                Summary: $"Dynamically discovered provider ({caps.VerifiedVersion ?? "verified"})",
                VerifiedVersion: caps.VerifiedVersion,
                Availability: CommandAvailabilityState.Installed,
                Provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
                GlobalOptions: [],
                Subcommands: discoveredSubs,
                ExecutablePath: caps.ResolvedExecutablePath,
                ResolvedRealPath: caps.ResolvedExecutablePath,
                ResolutionKind: $"DynamicDiscovery:{caps.Mechanism}");
        }

        // H3: Only AuthoritativeComplete discovery may prune deprecated commands on a cataloged provider.
        // PartialDiscovery, CuratedFallback, and FailedDiscovery NEVER remove valid baseline commands.
        List<CommandSubcommandSpec> mergedSubs;
        if (caps.Completeness == DiscoveryCompleteness.AuthoritativeComplete && discoveredSubs.Count > 0)
        {
            var baseByPath = new Dictionary<string, CommandSubcommandSpec>(StringComparer.OrdinalIgnoreCase);
            foreach (CommandSubcommandSpec b in baseSpec.Subcommands)
                baseByPath[b.FullPath] = b;

            mergedSubs = new List<CommandSubcommandSpec>(discoveredSubs.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CommandSubcommandSpec sub in discoveredSubs)
            {
                if (!seen.Add(sub.FullPath))
                    continue;
                // Preserve richer curated descriptions/options for retained commands while updating provenance.
                mergedSubs.Add(baseByPath.TryGetValue(sub.FullPath, out CommandSubcommandSpec? curated)
                    ? curated with
                    {
                        Summary = string.IsNullOrWhiteSpace(curated.Summary) ? sub.Summary : curated.Summary,
                        Provenance = CommandKnowledgeProvenance.VerifiedCliProbe
                    }
                    : sub);
            }
        }
        else
        {
            // Merge newly discovered subcommands onto curated baseline without removing existing commands.
            mergedSubs = new List<CommandSubcommandSpec>(baseSpec.Subcommands);
            var existingPaths = new HashSet<string>(baseSpec.Subcommands.Select(s => s.FullPath), StringComparer.OrdinalIgnoreCase);
            foreach (CommandSubcommandSpec sub in discoveredSubs)
            {
                if (existingPaths.Add(sub.FullPath))
                    mergedSubs.Add(sub);
            }
        }

        return baseSpec with
        {
            Availability = CommandAvailabilityState.Installed,
            VerifiedVersion = caps.VerifiedVersion ?? baseSpec.VerifiedVersion,
            ExecutablePath = caps.ResolvedExecutablePath ?? baseSpec.ExecutablePath,
            ResolvedRealPath = caps.ResolvedExecutablePath ?? baseSpec.ResolvedRealPath,
            ResolutionKind = $"DynamicDiscovery:{caps.Mechanism}:{caps.Completeness}",
            Provenance = caps.Commands.Count > 0 ? CommandKnowledgeProvenance.VerifiedCliProbe : baseSpec.Provenance,
            Subcommands = mergedSubs
        };
    }

    private void EnforceBoundedCapabilityCacheSizeUnlocked()
    {
        if (_capabilityCache.Count < MaxCapabilityCacheEntries)
            return;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<string, CapabilityCacheEntry> kv in _capabilityCache)
        {
            if (now >= kv.Value.ExpiresAtUtc)
                _capabilityCache.TryRemove(kv.Key, out _);
        }

        while (_capabilityCache.Count >= MaxCapabilityCacheEntries)
        {
            string? oldestKey = _capabilityCache
                .OrderBy(kv => kv.Value.Capabilities.CapturedAtUtc)
                .Select(kv => kv.Key)
                .FirstOrDefault();
            if (oldestKey is null || !_capabilityCache.TryRemove(oldestKey, out _))
                break;
        }
    }

    private static readonly string[] ScriptShimExtensions = [".cmd", ".bat", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh"];

    /// <summary>
    /// E2 + Phase 4A A1.3: Explicit trust levels separating passive discovery, session resolution,
    /// recognized install locations, verified positive provider identity, and automatic probe authorization.
    /// </summary>
    public enum ProviderExecutableTrustLevel
    {
        Untrusted = 0,
        Discovered = 1,
        SessionResolvable = 2,
        RecognizedInstallLocation = 3,
        VerifiedProviderIdentity = 4,
        TrustedForProbe = 5,
        VerifiedCapability = 6
    }

    public sealed record ProviderExecutableProvenanceResult(
        string ToolId,
        string? ResolvedPath,
        string? CanonicalPath,
        ProviderExecutableTrustLevel TrustLevel,
        bool IsDiscovered,
        bool IsResolvable,
        bool IsRecognizedInstallLocation,
        bool HasVerifiedProviderIdentity,
        bool IsTrustedForAutomaticProbe,
        string ProvenanceSource,
        string? DenialReason);

    /// <summary>
    /// Explicitly separates descriptive discovery from probe execution authorization (Phase 2.0 H6 + Phase 3.0 E2 + Phase 4A A1.3).
    /// Blocks repo-local shadow executables, unapproved identities, unexpected reparse-point targets,
    /// untrusted script shims, unverified install provenance locations, spoofed filenames, and unexpected PATH-precedence replacements.
    /// </summary>
    public static bool AuthorizeProviderProbeExecution(
        string toolId,
        string? resolvedExePath,
        bool allowNonExeShim,
        IReadOnlyList<string>? untrustedRoots,
        out string? denialReason)
        => AuthorizeProviderProbeExecution(toolId, resolvedExePath, allowNonExeShim, untrustedRoots, explicitlyApprovedRoots: null, out denialReason);

    public static bool AuthorizeProviderProbeExecution(
        string toolId,
        string? resolvedExePath,
        bool allowNonExeShim,
        IReadOnlyList<string>? untrustedRoots,
        IReadOnlyList<string>? explicitlyApprovedRoots,
        out string? denialReason)
    {
        ProviderExecutableTrustLevel trust = EvaluateProviderExecutableTrustLevel(
            toolId, resolvedExePath, allowNonExeShim, untrustedRoots, explicitlyApprovedRoots, out denialReason);
        return trust >= ProviderExecutableTrustLevel.TrustedForProbe;
    }

    public static ProviderExecutableTrustLevel EvaluateProviderExecutableTrustLevel(
        string toolId,
        string? resolvedExePath,
        bool allowNonExeShim,
        IReadOnlyList<string>? untrustedRoots,
        IReadOnlyList<string>? explicitlyApprovedRoots,
        out string? denialReason)
    {
        ProviderExecutableProvenanceResult result = EvaluateProviderExecutableProvenance(
            toolId,
            resolvedExePath,
            allowNonExeShim,
            untrustedRoots,
            explicitlyApprovedRoots,
            verifiedUlvoBindingPath: null);
        denialReason = result.DenialReason;
        return result.TrustLevel;
    }

    public static ProviderExecutableProvenanceResult EvaluateProviderExecutableProvenance(
        string toolId,
        string? resolvedExePath,
        bool allowNonExeShim,
        IReadOnlyList<string>? untrustedRoots,
        IReadOnlyList<string>? explicitlyApprovedRoots = null,
        string? verifiedUlvoBindingPath = null)
    {
        if (string.IsNullOrWhiteSpace(toolId) || ApprovedProviderDiscoveryContracts.TryGet(toolId) is null)
        {
            return new ProviderExecutableProvenanceResult(
                toolId ?? string.Empty, resolvedExePath, null,
                ProviderExecutableTrustLevel.Untrusted,
                IsDiscovered: !string.IsNullOrWhiteSpace(resolvedExePath),
                IsResolvable: false,
                IsRecognizedInstallLocation: false,
                HasVerifiedProviderIdentity: false,
                IsTrustedForAutomaticProbe: false,
                ProvenanceSource: "none",
                DenialReason: "unapproved_provider_contract");
        }

        if (!IsSafeVerifiedAbsoluteExecutablePath(resolvedExePath, allowNonExeShim, untrustedRoots, out string? safeDenial))
        {
            return new ProviderExecutableProvenanceResult(
                toolId, resolvedExePath, null,
                ProviderExecutableTrustLevel.Untrusted,
                IsDiscovered: !string.IsNullOrWhiteSpace(resolvedExePath),
                IsResolvable: false,
                IsRecognizedInstallLocation: false,
                HasVerifiedProviderIdentity: false,
                IsTrustedForAutomaticProbe: false,
                ProvenanceSource: "rejected_path",
                DenialReason: safeDenial);
        }

        string full = Path.GetFullPath(resolvedExePath!.Trim());
        string? canonicalTarget = null;
        if (ProjectManifestDiscovery.TryResolveCanonicalPathForFile(full, out string resolvedCanonical))
        {
            canonicalTarget = resolvedCanonical;
            if (WorkspaceFactsCache.IsNetworkOrUncPath(canonicalTarget))
            {
                return new ProviderExecutableProvenanceResult(
                    toolId, full, canonicalTarget,
                    ProviderExecutableTrustLevel.Untrusted,
                    true, true, false, false, false, "unc_canonical_target", "canonical_target_unc_path");
            }
            if (IsUnderAnyUntrustedRoot(canonicalTarget, untrustedRoots))
            {
                return new ProviderExecutableProvenanceResult(
                    toolId, full, canonicalTarget,
                    ProviderExecutableTrustLevel.Untrusted,
                    true, true, false, false, false, "untrusted_canonical_target", "canonical_target_untrusted_root");
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            return new ProviderExecutableProvenanceResult(
                toolId, full, null,
                ProviderExecutableTrustLevel.Untrusted,
                true, true, false, false, false, "unresolvable_canonical", "canonical_target_unresolvable");
        }

        bool lexicalInRecognizedLocation = IsVerifiedInstallProvenancePath(full, explicitlyApprovedRoots);
        bool canonicalInRecognizedLocation = canonicalTarget is null || IsVerifiedInstallProvenancePath(canonicalTarget, explicitlyApprovedRoots);
        if (!lexicalInRecognizedLocation)
        {
            return new ProviderExecutableProvenanceResult(
                toolId, full, canonicalTarget,
                ProviderExecutableTrustLevel.SessionResolvable,
                true, true, false, false, false, "session_path_only", "unverified_install_provenance");
        }

        if (!canonicalInRecognizedLocation)
        {
            return new ProviderExecutableProvenanceResult(
                toolId, full, canonicalTarget,
                ProviderExecutableTrustLevel.SessionResolvable,
                true, true, false, false, false, "canonical_outside_install_roots", "canonical_target_unverified_install_provenance");
        }

        // Phase 4A A1.3 + C1 F1.1: Recognized install location alone is NOT sufficient; require positive provider identity evidence
        // (explicitly approved config/test root, verified ULVO runtime binding, Scoop manifest/shim metadata, or PE/known executable identity).
        bool hasPositiveIdentity = TryVerifyPositiveProviderIdentity(
            toolId,
            full,
            canonicalTarget ?? full,
            untrustedRoots,
            explicitlyApprovedRoots,
            verifiedUlvoBindingPath,
            out string provenanceSource,
            out string? identityDenial);

        if (!hasPositiveIdentity)
        {
            return new ProviderExecutableProvenanceResult(
                toolId, full, canonicalTarget,
                ProviderExecutableTrustLevel.RecognizedInstallLocation,
                IsDiscovered: true,
                IsResolvable: true,
                IsRecognizedInstallLocation: true,
                HasVerifiedProviderIdentity: false,
                IsTrustedForAutomaticProbe: false,
                ProvenanceSource: provenanceSource,
                DenialReason: identityDenial ?? "unverified_provider_identity");
        }

        return new ProviderExecutableProvenanceResult(
            toolId, full, canonicalTarget,
            ProviderExecutableTrustLevel.TrustedForProbe,
            IsDiscovered: true,
            IsResolvable: true,
            IsRecognizedInstallLocation: true,
            HasVerifiedProviderIdentity: true,
            IsTrustedForAutomaticProbe: true,
            ProvenanceSource: provenanceSource,
            DenialReason: null);
    }

    private static bool TryVerifyPositiveProviderIdentity(
        string toolId,
        string lexicalPath,
        string canonicalPath,
        IReadOnlyList<string>? untrustedRoots,
        IReadOnlyList<string>? explicitlyApprovedRoots,
        string? verifiedUlvoBindingPath,
        out string provenanceSource,
        out string? denialReason)
    {
        provenanceSource = "recognized_location_unverified_identity";
        denialReason = null;

        string normalizedCanonical = PathNormalizer.NormalizeForCompare(canonicalPath);
        string normalizedLexical = PathNormalizer.NormalizeForCompare(lexicalPath);
        string fileName = Path.GetFileNameWithoutExtension(canonicalPath);
        string lexicalFileName = Path.GetFileNameWithoutExtension(lexicalPath);

        // 1. Filename must match an expected executable stem for the approved contract (prevents spoofed/arbitrary binaries).
        if (!IsExpectedExecutableStemForTool(toolId, fileName) && !IsExpectedExecutableStemForTool(toolId, lexicalFileName))
        {
            denialReason = "unexpected_executable_identity_stem";
            return false;
        }

        // 2. If a Scoop .shim sidecar exists next to the lexical executable, it MUST resolve cleanly to a safe,
        //    canonical, recognized/approved target matching the expected tool stem (even inside an approved root).
        string? shimSidecar = Path.ChangeExtension(lexicalPath, ".shim");
        if (!string.IsNullOrWhiteSpace(shimSidecar) && File.Exists(shimSidecar))
        {
            if (HasVerifiedScoopShimSidecar(toolId, shimSidecar, untrustedRoots, explicitlyApprovedRoots, out string? shimDenial))
            {
                provenanceSource = "scoop_shim_verified_target";
                return true;
            }
            denialReason = shimDenial ?? "malformed_or_untrusted_scoop_shim";
            return false;
        }

        // 3. Explicitly approved trusted config / isolated test root (requires matching executable stem above;
        //    never reachable from unauthenticated IPC).
        if (explicitlyApprovedRoots is not null &&
            (IsUnderAnyRootList(normalizedCanonical, explicitlyApprovedRoots) || IsUnderAnyRootList(normalizedLexical, explicitlyApprovedRoots)))
        {
            provenanceSource = "trusted_config_root";
            return true;
        }

        // 4. Verified ULVO runtime binding exact match.
        if (!string.IsNullOrWhiteSpace(verifiedUlvoBindingPath))
        {
            string normBinding = PathNormalizer.NormalizeForCompare(verifiedUlvoBindingPath);
            if (!string.IsNullOrEmpty(normBinding) &&
                (normalizedCanonical.Equals(normBinding, StringComparison.OrdinalIgnoreCase) ||
                 normalizedLexical.Equals(normBinding, StringComparison.OrdinalIgnoreCase)))
            {
                provenanceSource = "ulvo_runtime_binding";
                return true;
            }
        }

        // 5. Scoop installation metadata: Scoop apps/<app>/current/... with valid manifest.json/install.json.
        if (HasVerifiedScoopAppTreeMetadata(canonicalPath))
        {
            provenanceSource = "scoop_manifest_metadata";
            return true;
        }

        // 6. Native Windows PE / FileVersionInfo identity or system/ProgramFiles verified binary.
        if (HasVerifiedSystemOrPeIdentity(toolId, canonicalPath))
        {
            provenanceSource = "pe_version_identity";
            return true;
        }

        // 7. Script shim (.cmd/.bat) in a recognized install root whose sidecar/parent directory matches the tool ecosystem (e.g. npm.cmd next to node.exe).
        string ext = Path.GetExtension(canonicalPath);
        if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            string? dir = Path.GetDirectoryName(canonicalPath);
            if (!string.IsNullOrWhiteSpace(dir) &&
                (File.Exists(Path.Combine(dir, "node.exe")) ||
                 File.Exists(Path.Combine(dir, "npm-cli.js")) ||
                 File.Exists(Path.Combine(dir, "node_modules", "npm", "package.json")) ||
                 File.Exists(Path.Combine(dir, "package.json"))))
            {
                provenanceSource = "recognized_shim_ecosystem";
                return true;
            }
        }

        denialReason = "unverified_provider_identity";
        return false;
    }

    private static bool IsExpectedExecutableStemForTool(string toolId, string stem)
    {
        if (string.IsNullOrWhiteSpace(stem))
            return false;

        string t = toolId.Trim().ToLowerInvariant();
        string s = stem.Trim().ToLowerInvariant();
        if (s == t || s.StartsWith(t + "_", StringComparison.Ordinal) || s.StartsWith(t + "-", StringComparison.Ordinal))
            return true;

        return t switch
        {
            "python" or "python3" => s is "python" or "python3" or "py" or "pythonw",
            "pip" or "pip3" => s is "pip" or "pip3",
            "node" or "nodejs" => s is "node" or "nodejs",
            "npm" => s is "npm" or "npm-cli",
            "npx" => s is "npx" or "npx-cli",
            "pnpm" => s is "pnpm" or "pnpx",
            "yarn" => s is "yarn" or "yarnpkg",
            "pwsh" or "powershell" => s is "pwsh" or "powershell",
            "dotnet" => s is "dotnet",
            "git" => s is "git" or "git-cmd",
            "docker" => s is "docker" or "docker-compose",
            "ulvo" => s is "ulvo",
            "utavo" => s is "utavo",
            "wsctl" => s is "wsctl",
            "uv" => s is "uv" or "uvx",
            "cargo" => s is "cargo",
            "rustc" => s is "rustc",
            "go" => s is "go",
            "java" => s is "java" or "javaw",
            "mvn" or "maven" => s is "mvn" or "mvnw",
            "gradle" => s is "gradle" or "gradlew",
            "nvim" or "neovim" => s is "nvim",
            "winget" => s is "winget",
            "scoop" => s is "scoop",
            "choco" => s is "choco",
            _ => s == t
        };
    }

    private static bool HasBasicExecutableFormat(string canonicalPath)
    {
        try
        {
            if (!File.Exists(canonicalPath))
                return false;
            string ext = Path.GetExtension(canonicalPath);
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                Span<byte> header = stackalloc byte[2];
                using var fs = new FileStream(canonicalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return fs.Read(header) == 2 && header[0] == (byte)'M' && header[1] == (byte)'Z';
            }
            var fi = new FileInfo(canonicalPath);
            return fi.Length > 0 && fi.Length <= 1024 * 1024;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasVerifiedScoopShimSidecar(
        string toolId,
        string shimSidecarPath,
        IReadOnlyList<string>? untrustedRoots,
        IReadOnlyList<string>? explicitlyApprovedRoots,
        out string? denialReason)
    {
        denialReason = null;
        try
        {
            var fi = new FileInfo(shimSidecarPath);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > 16 * 1024 ||
                StructuredCompletionService.HasReparsePointInPath(shimSidecarPath))
            {
                denialReason = "malformed_or_reparse_scoop_shim";
                return false;
            }

            string? targetRaw = null;
            foreach (string line in File.ReadLines(shimSidecarPath).Take(16))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("path", StringComparison.OrdinalIgnoreCase))
                {
                    int eq = trimmed.IndexOf('=');
                    if (eq > 0 && eq + 1 < trimmed.Length)
                    {
                        string rhs = trimmed[(eq + 1)..].Trim();
                        if (rhs.StartsWith('"'))
                        {
                            int endQuote = rhs.IndexOf('"', 1);
                            targetRaw = endQuote > 1 ? rhs[1..endQuote].Trim() : rhs.Trim('"');
                        }
                        else
                        {
                            int commentIdx = rhs.IndexOf('#');
                            if (commentIdx >= 0) rhs = rhs[..commentIdx];
                            targetRaw = rhs.Trim().Trim('"');
                        }
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(targetRaw) || !Path.IsPathRooted(targetRaw) ||
                WorkspaceFactsCache.IsNetworkOrUncPath(targetRaw))
            {
                denialReason = "malformed_scoop_shim_target";
                return false;
            }

            string fullTarget = Path.GetFullPath(targetRaw);
            if (!File.Exists(fullTarget))
            {
                denialReason = "scoop_shim_target_missing";
                return false;
            }

            // Reject directory junctions or leaf symlinks escaping trusted roots
            if (StructuredCompletionService.HasReparsePointInPath(fullTarget))
            {
                denialReason = "scoop_shim_target_reparse_point";
                return false;
            }

            string canonicalTarget = fullTarget;
            if (OperatingSystem.IsWindows())
            {
                if (!ProjectManifestDiscovery.TryResolveCanonicalPathForFile(fullTarget, out string resolved))
                {
                    denialReason = "scoop_shim_target_unresolvable";
                    return false;
                }
                canonicalTarget = resolved;
            }

            if (WorkspaceFactsCache.IsNetworkOrUncPath(canonicalTarget) ||
                IsUnderAnyUntrustedRoot(canonicalTarget, untrustedRoots))
            {
                denialReason = "scoop_shim_target_untrusted";
                return false;
            }

            if (!IsVerifiedInstallProvenancePath(canonicalTarget, explicitlyApprovedRoots))
            {
                denialReason = "scoop_shim_target_outside_trusted_roots";
                return false;
            }

            string targetStem = Path.GetFileNameWithoutExtension(canonicalTarget);
            if (!IsExpectedExecutableStemForTool(toolId, targetStem))
            {
                denialReason = "scoop_shim_target_unexpected_stem";
                return false;
            }

            if (!HasBasicExecutableFormat(canonicalTarget))
            {
                denialReason = "scoop_shim_target_invalid_format";
                return false;
            }

            return true;
        }
        catch
        {
            denialReason = "scoop_shim_verification_exception";
            return false;
        }
    }

    private static bool HasVerifiedScoopAppTreeMetadata(string canonicalPath)
    {
        try
        {
            string norm = PathNormalizer.NormalizeForCompare(canonicalPath);
            if (!norm.Contains($"{Path.DirectorySeparatorChar}scoop{Path.DirectorySeparatorChar}apps{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                return false;

            string? dir = Path.GetDirectoryName(canonicalPath);
            for (int depth = 0; depth < 5 && !string.IsNullOrWhiteSpace(dir); depth++)
            {
                string manifest = Path.Combine(dir, "manifest.json");
                string install = Path.Combine(dir, "install.json");
                if (File.Exists(manifest) || File.Exists(install))
                {
                    string chosen = File.Exists(manifest) ? manifest : install;
                    var fi = new FileInfo(chosen);
                    if (fi.Length > 2 && fi.Length <= 256 * 1024 && !StructuredCompletionService.HasReparsePointInPath(chosen))
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(chosen));
                        if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                            return HasBasicExecutableFormat(canonicalPath);
                    }
                }
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch
        {
            // Fall through conservatively.
        }
        return false;
    }

    private static bool HasVerifiedSystemOrPeIdentity(string toolId, string canonicalPath)
    {
        try
        {
            if (!File.Exists(canonicalPath))
                return false;

            // Verify real PE MZ header for .exe binaries (rejects empty/text dummy files dropped into user-writable install paths).
            string ext = Path.GetExtension(canonicalPath);
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                Span<byte> header = stackalloc byte[2];
                using var fs = new FileStream(canonicalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Read(header) < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
                    return false;

                // In admin-protected Windows / Program Files roots, a real PE executable matching the tool stem is verified.
                string norm = PathNormalizer.NormalizeForCompare(canonicalPath);
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                bool inSystemProtectedRoot =
                    (!string.IsNullOrEmpty(winDir) && IsUnderAnyRootList(norm, [winDir])) ||
                    (!string.IsNullOrEmpty(pf) && IsUnderAnyRootList(norm, [pf])) ||
                    (!string.IsNullOrEmpty(pf86) && IsUnderAnyRootList(norm, [pf86]));

                if (inSystemProtectedRoot)
                    return true;

                // Outside system-protected roots, require FileVersionInfo metadata to positively match the tool identity
                // (prevents an unrelated binary renamed to e.g. python.exe from passing on arbitrary metadata).
                var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(canonicalPath);
                string combined = $"{fvi.OriginalFilename} {fvi.InternalName} {fvi.ProductName} {fvi.FileDescription}".ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(combined))
                    return false;

                string t = toolId.Trim().ToLowerInvariant();
                if (combined.Contains(t, StringComparison.Ordinal))
                    return true;

                return t switch
                {
                    "python" or "python3" => combined.Contains("python", StringComparison.Ordinal),
                    "node" or "nodejs" => combined.Contains("node", StringComparison.Ordinal),
                    "pwsh" or "powershell" => combined.Contains("powershell", StringComparison.Ordinal) || combined.Contains("pwsh", StringComparison.Ordinal),
                    "dotnet" => combined.Contains(".net", StringComparison.Ordinal) || combined.Contains("dotnet", StringComparison.Ordinal),
                    "nvim" or "neovim" => combined.Contains("neovim", StringComparison.Ordinal) || combined.Contains("nvim", StringComparison.Ordinal),
                    "rg" => combined.Contains("ripgrep", StringComparison.Ordinal),
                    "fd" => combined.Contains("fd", StringComparison.Ordinal),
                    _ => false
                };
            }
        }
        catch
        {
            // Fall through conservatively.
        }
        return false;
    }

    public static bool IsVerifiedInstallProvenancePath(
        string fullPath,
        IReadOnlyList<string>? explicitlyApprovedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        string normPath = PathNormalizer.NormalizeForCompare(fullPath);
        if (string.IsNullOrEmpty(normPath))
            return false;

        if (explicitlyApprovedRoots is not null && IsUnderAnyRootList(normPath, explicitlyApprovedRoots))
            return true;

        var trustedRoots = new List<string>(16);
        void AddIfNonEmpty(string? root)
        {
            if (!string.IsNullOrWhiteSpace(root))
                trustedRoots.Add(root);
        }

        AddIfNonEmpty(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        AddIfNonEmpty(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddIfNonEmpty(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
            trustedRoots.Add(Path.Combine(programData, "chocolatey"));

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            trustedRoots.Add(Path.Combine(userProfile, "scoop"));
            trustedRoots.Add(Path.Combine(userProfile, ".dotnet"));
            trustedRoots.Add(Path.Combine(userProfile, ".cargo", "bin"));
            trustedRoots.Add(Path.Combine(userProfile, ".local", "bin"));
            trustedRoots.Add(Path.Combine(userProfile, "go", "bin"));
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            trustedRoots.Add(Path.Combine(localAppData, "Programs"));
            trustedRoots.Add(Path.Combine(localAppData, "Microsoft"));
            trustedRoots.Add(Path.Combine(localAppData, "pnpm"));
            trustedRoots.Add(Path.Combine(localAppData, "Volta"));
            trustedRoots.Add(Path.Combine(localAppData, "uv"));
        }

        string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(roamingAppData))
            trustedRoots.Add(Path.Combine(roamingAppData, "npm"));

        AddIfNonEmpty(AppContext.BaseDirectory);

        return IsUnderAnyRootList(normPath, trustedRoots);
    }

    private static bool IsUnderAnyRootList(string normPath, IReadOnlyList<string> roots)
    {
        foreach (string rawRoot in roots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;
            string normRoot = PathNormalizer.NormalizeForCompare(rawRoot);
            if (string.IsNullOrEmpty(normRoot))
                continue;
            if (normPath.Equals(normRoot, StringComparison.OrdinalIgnoreCase) ||
                normPath.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsSafeVerifiedAbsoluteExecutablePath(
        string? path,
        bool allowNonExeShim = false,
        IReadOnlyList<string>? untrustedRoots = null)
        => IsSafeVerifiedAbsoluteExecutablePath(path, allowNonExeShim, untrustedRoots, out _);

    public static bool IsSafeVerifiedAbsoluteExecutablePath(
        string? path,
        bool allowNonExeShim,
        IReadOnlyList<string>? untrustedRoots,
        out string? denialReason)
    {
        denialReason = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            denialReason = "empty_path";
            return false;
        }

        string trimmed = path.Trim();
        if (trimmed.Any(char.IsControl) || WorkspaceFactsCache.IsNetworkOrUncPath(trimmed))
        {
            denialReason = "control_or_unc_path";
            return false;
        }

        if (!Path.IsPathRooted(trimmed))
        {
            denialReason = "non_absolute_path";
            return false;
        }

        string ext = Path.GetExtension(trimmed);
        bool isExe = string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase);
        bool isScriptShim = ScriptShimExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);

        if (!isExe && (!allowNonExeShim || !isScriptShim))
        {
            denialReason = "untrusted_extension_or_shim";
            return false;
        }

        try
        {
            string full = Path.GetFullPath(trimmed);
            if (!File.Exists(full))
            {
                denialReason = "file_not_found";
                return false;
            }

            // H6: Block repo-local / workspace-local / CWD-local shadow executables.
            if (IsUnderAnyUntrustedRoot(full, untrustedRoots))
            {
                denialReason = "repo_local_shadow_executable";
                return false;
            }

            // H6: Reject unexpected reparse-point targets (symlink/junction escape or UNC target).
            var fi = new FileInfo(full);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                FileSystemInfo? target = fi.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !File.Exists(target.FullName) || WorkspaceFactsCache.IsNetworkOrUncPath(target.FullName))
                {
                    denialReason = "unexpected_reparse_point_target";
                    return false;
                }
                string resolvedTarget = Path.GetFullPath(target.FullName);
                if (IsUnderAnyUntrustedRoot(resolvedTarget, untrustedRoots))
                {
                    denialReason = "reparse_point_targets_untrusted_root";
                    return false;
                }
                if (!allowNonExeShim && !resolvedTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    denialReason = "reparse_point_targets_non_exe";
                    return false;
                }
            }
            else if (StructuredCompletionService.HasReparsePointInPath(Path.GetDirectoryName(full) ?? string.Empty))
            {
                // Reject executables reached through a directory junction/symlink escape.
                denialReason = "directory_reparse_point_in_executable_path";
                return false;
            }

            return true;
        }
        catch
        {
            denialReason = "path_verification_exception";
            return false;
        }
    }

    private static bool IsUnderAnyUntrustedRoot(string fullPath, IReadOnlyList<string>? untrustedRoots)
    {
        if (untrustedRoots is null || untrustedRoots.Count == 0)
            return false;

        string normPath = PathNormalizer.NormalizeForCompare(fullPath);
        foreach (string rawRoot in untrustedRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;
            string normRoot = PathNormalizer.NormalizeForCompare(rawRoot);
            if (string.IsNullOrEmpty(normRoot))
                continue;
            if (normPath.Equals(normRoot, StringComparison.OrdinalIgnoreCase) ||
                normPath.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string EnsureNeutralIsolatedProbeDirectory()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string probeDir = !string.IsNullOrWhiteSpace(baseDir)
            ? Path.Combine(baseDir, "WorkCtl", "probe-cwd")
            : Path.Combine(Path.GetTempPath(), "WorkCtl", "probe-cwd");
        try
        {
            Directory.CreateDirectory(probeDir);
        }
        catch
        {
            probeDir = Path.GetTempPath();
        }
        return probeDir;
    }
}
