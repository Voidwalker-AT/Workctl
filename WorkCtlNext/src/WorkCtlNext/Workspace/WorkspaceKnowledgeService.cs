using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Observability;

namespace WorkCtlNext.Workspace;

public sealed record WorkspaceSnapshotResult(
    WorkspaceIndexSnapshot Snapshot,
    string Source,
    bool WasReusedFromDisk,
    bool SettingsChanged,
    bool WasRecoveredFromCorruption,
    IReadOnlyList<string> UnavailableRoots,
    IReadOnlyList<string> Warnings,
    long IndexReadMs,
    long DiscoveryMs);

/// <summary>
/// Single shared Workspace Knowledge service consumed by GUI, Agent CLI, Assistant, and Watcher.
/// Reuses the persistent derived index (%LOCALAPPDATA%\WorkCtl\workspace_index.json) across
/// invocations instead of running full workspace discovery on every CLI startup, while enforcing
/// settings fingerprints, freshness thresholds, corruption recovery, unavailable-root reporting,
/// and targeted live verification (Git branch / path existence) when requested.
/// </summary>
public sealed class WorkspaceKnowledgeService
{
    private readonly WorkspaceKnowledgeIndexStore _store;
    private readonly WorkCtlTelemetryLogger? _telemetry;

    public WorkspaceKnowledgeService(WorkspaceKnowledgeIndexStore? store = null, WorkCtlTelemetryLogger? telemetry = null)
    {
        _store = store ?? new WorkspaceKnowledgeIndexStore();
        _telemetry = telemetry;
    }

    public WorkspaceKnowledgeIndexStore Store => _store;

    public WorkspaceSnapshotResult GetOrReconcileSnapshot(
        WorkspaceIntelligenceSettings? settings,
        string? fallbackWorkspaceRoot = null,
        string? wsctlWorkspaceJsonPath = null,
        string? targetPathForLiveCheck = null,
        bool allowStale = false,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        WorkspaceIntelligenceSettings effective = CloneAndNormalize(settings, fallbackWorkspaceRoot, warnings);
        WorkspaceExclusionPolicy policy = WorkspaceExclusionPolicy.FromSettings(effective);
        string fingerprint = effective.ComputeFingerprint();

        List<string> availableRoots = [];
        List<string> unavailableRoots = [];
        foreach (string r in effective.ManagedRoots)
        {
            string full = Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Directory.Exists(full))
                availableRoots.Add(full);
            else
                unavailableRoots.Add(full);
        }

        if (unavailableRoots.Count > 0)
            warnings.Add($"Unavailable managed root(s): {string.Join(", ", unavailableRoots)}");

        string? resolvedWsJson = wsctlWorkspaceJsonPath;
        if (string.IsNullOrWhiteSpace(resolvedWsJson) && availableRoots.Count > 0)
        {
            string candidate = Path.Combine(availableRoots[0], "workspace.json");
            if (File.Exists(candidate))
                resolvedWsJson = candidate;
        }

        var readSw = Stopwatch.StartNew();
        WorkspaceIndexLoadResult loaded = _store.Load(effective.ManagedRoots);
        readSw.Stop();

        if (!string.IsNullOrWhiteSpace(loaded.Warning))
            warnings.Add(loaded.Warning!);

        if (!effective.IndexingEnabled)
        {
            WorkspaceIndexSnapshot disabledSnap = loaded.LoadedFromDisk
                ? loaded.Snapshot with { State = WorkspaceIndexState.Stale }
                : WorkspaceIndexSnapshot.Empty(effective.ManagedRoots, _store.IndexFilePath) with { State = WorkspaceIndexState.Stale };
            warnings.Add("Workspace indexing is disabled in settings; returning cached or empty snapshot without scanning.");
            return new WorkspaceSnapshotResult(
                disabledSnap,
                Source: loaded.LoadedFromDisk ? "PersistedIndexDisabled" : "DisabledEmpty",
                WasReusedFromDisk: loaded.LoadedFromDisk,
                SettingsChanged: false,
                WasRecoveredFromCorruption: loaded.WasCorruptedAndQuarantined,
                UnavailableRoots: unavailableRoots,
                Warnings: warnings,
                IndexReadMs: readSw.ElapsedMilliseconds,
                DiscoveryMs: 0);
        }

        bool settingsChanged = loaded.LoadedFromDisk &&
                               !string.Equals(loaded.Snapshot.SettingsFingerprint, fingerprint, StringComparison.Ordinal);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool isStale = !loaded.LoadedFromDisk ||
                       loaded.Snapshot.LastReconciledUtc is null ||
                       (now - loaded.Snapshot.LastReconciledUtc.Value).TotalSeconds > effective.StaleThresholdSeconds;

        // Case A: Valid, fresh persisted index with matching settings fingerprint -> reuse without full scan
        if (!forceRefresh && loaded.LoadedFromDisk && !settingsChanged && !isStale)
        {
            WorkspaceIndexSnapshot cached = MarkRecordsCached(loaded.Snapshot, unavailableRoots);
            if (!string.IsNullOrWhiteSpace(targetPathForLiveCheck))
                cached = ApplyTargetedLiveVerification(cached, targetPathForLiveCheck);

            _telemetry?.Emit(
                component: "WorkspaceKnowledgeService",
                category: TelemetryCategory.Performance,
                severity: DiagnosticSeverity.Info,
                eventName: "workspace_index.reused",
                outcome: "ok",
                durationMs: readSw.ElapsedMilliseconds,
                metadata: new Dictionary<string, string>
                {
                    ["source"] = "PersistedIndex",
                    ["record_count"] = cached.Records.Count.ToString(),
                    ["unavailable_roots"] = unavailableRoots.Count.ToString()
                });

            return new WorkspaceSnapshotResult(
                cached,
                Source: "PersistedIndex",
                WasReusedFromDisk: true,
                SettingsChanged: false,
                WasRecoveredFromCorruption: false,
                UnavailableRoots: unavailableRoots,
                Warnings: warnings,
                IndexReadMs: readSw.ElapsedMilliseconds,
                DiscoveryMs: 0);
        }

        // Case B: Valid stale index with allowStale=true -> return explicitly stale cached snapshot
        if (!forceRefresh && allowStale && loaded.LoadedFromDisk && !settingsChanged)
        {
            WorkspaceIndexSnapshot staleSnap = MarkRecordsStale(loaded.Snapshot, unavailableRoots);
            return new WorkspaceSnapshotResult(
                staleSnap,
                Source: "PersistedIndexStale",
                WasReusedFromDisk: true,
                SettingsChanged: false,
                WasRecoveredFromCorruption: false,
                UnavailableRoots: unavailableRoots,
                Warnings: warnings,
                IndexReadMs: readSw.ElapsedMilliseconds,
                DiscoveryMs: 0);
        }

        // Cases C/D/E/F: Missing, Corrupted, Stale (refresh), or Settings Changed -> bounded discovery + atomic persist
        var discSw = Stopwatch.StartNew();
        var engine = new WorkspaceDiscoveryEngine(policy);
        WorkspaceIndexSnapshot discovered = engine.Discover(
            availableRoots,
            resolvedWsJson,
            _store.IndexFilePath,
            cancellationToken);
        discSw.Stop();

        WorkspaceIndexState finalState = availableRoots.Count == 0
            ? WorkspaceIndexState.Error
            : (unavailableRoots.Count > 0 ? WorkspaceIndexState.Partial : discovered.State);

        WorkspaceIndexSnapshot stamped = discovered with
        {
            State = finalState,
            ManagedRoots = effective.ManagedRoots,
            SettingsFingerprint = fingerprint,
            Generation = loaded.LoadedFromDisk ? loaded.Snapshot.Generation : 0,
            LastError = unavailableRoots.Count > 0 ? $"Unavailable roots: {string.Join(", ", unavailableRoots)}" : discovered.LastError
        };

        WorkspaceIndexSaveResult saveRes = _store.Save(
            stamped,
            expectedGeneration: loaded.LoadedFromDisk && !settingsChanged ? loaded.Snapshot.Generation : null,
            forceOverwrite: forceRefresh || settingsChanged || loaded.WasCorruptedAndQuarantined);

        if (!string.IsNullOrWhiteSpace(saveRes.Warning))
            warnings.Add(saveRes.Warning!);

        WorkspaceIndexSnapshot finalSnap = stamped with { Generation = saveRes.EffectiveGeneration };

        string source = loaded.WasCorruptedAndQuarantined
            ? "RecoveredFromCorruption"
            : settingsChanged
                ? "ReconciledSettingsChange"
                : !loaded.LoadedFromDisk
                    ? "InitialDiscovery"
                    : "ReconciledStaleIndex";

        _telemetry?.Emit(
            component: "WorkspaceKnowledgeService",
            category: TelemetryCategory.Performance,
            severity: unavailableRoots.Count > 0 ? DiagnosticSeverity.Warning : DiagnosticSeverity.Info,
            eventName: "workspace_index.reconciled",
            outcome: finalState.ToString(),
            durationMs: readSw.ElapsedMilliseconds + discSw.ElapsedMilliseconds,
            metadata: new Dictionary<string, string>
            {
                ["source"] = source,
                ["record_count"] = finalSnap.Records.Count.ToString(),
                ["discovery_ms"] = discSw.ElapsedMilliseconds.ToString(),
                ["recovered_corruption"] = loaded.WasCorruptedAndQuarantined.ToString()
            });

        return new WorkspaceSnapshotResult(
            finalSnap,
            Source: source,
            WasReusedFromDisk: false,
            SettingsChanged: settingsChanged,
            WasRecoveredFromCorruption: loaded.WasCorruptedAndQuarantined,
            UnavailableRoots: unavailableRoots,
            Warnings: warnings,
            IndexReadMs: readSw.ElapsedMilliseconds,
            DiscoveryMs: discSw.ElapsedMilliseconds);
    }

    private static WorkspaceIntelligenceSettings CloneAndNormalize(
        WorkspaceIntelligenceSettings? settings,
        string? fallbackWorkspaceRoot,
        List<string> warnings)
    {
        var copy = settings is null
            ? new WorkspaceIntelligenceSettings()
            : new WorkspaceIntelligenceSettings
            {
                IndexingEnabled = settings.IndexingEnabled,
                AutoUpdateOnFileChanges = settings.AutoUpdateOnFileChanges,
                BackgroundRefreshEnabled = settings.BackgroundRefreshEnabled,
                ManagedRoots = [.. (settings.ManagedRoots ?? [])],
                ExcludedDirectories = [.. (settings.ExcludedDirectories ?? [])],
                ContentIndexingPolicy = settings.ContentIndexingPolicy,
                MaxIndexedFileSizeKb = settings.MaxIndexedFileSizeKb,
                WatcherDebounceMs = settings.WatcherDebounceMs,
                StaleThresholdSeconds = settings.StaleThresholdSeconds,
                MaxResultLimit = settings.MaxResultLimit,
                MaxPendingWatcherEvents = settings.MaxPendingWatcherEvents
            };

        if (copy.ManagedRoots.Count == 0 && !string.IsNullOrWhiteSpace(fallbackWorkspaceRoot))
            copy.ManagedRoots.Add(fallbackWorkspaceRoot);

        copy.NormalizeInPlace(warnings);
        return copy;
    }

    private static WorkspaceIndexSnapshot MarkRecordsCached(WorkspaceIndexSnapshot snap, List<string> unavailableRoots)
    {
        List<WorkspaceKnowledgeRecord> updated = snap.Records
            .Select(r => r.Freshness == KnowledgeFreshness.Fresh ? r with { Freshness = KnowledgeFreshness.Cached } : r)
            .ToList();
        WorkspaceIndexState state = unavailableRoots.Count > 0 ? WorkspaceIndexState.Partial : snap.State;
        return snap with { Records = updated, State = state };
    }

    private static WorkspaceIndexSnapshot MarkRecordsStale(WorkspaceIndexSnapshot snap, List<string> unavailableRoots)
    {
        List<WorkspaceKnowledgeRecord> updated = snap.Records
            .Select(r => r with { Freshness = KnowledgeFreshness.Stale })
            .ToList();
        return snap with { Records = updated, State = unavailableRoots.Count > 0 ? WorkspaceIndexState.Partial : WorkspaceIndexState.Stale };
    }

    /// <summary>
    /// Targeted live verification for the specific resolved project/repository (existence + live .git/HEAD branch)
    /// without triggering a workspace-wide scan.
    /// </summary>
    private static WorkspaceIndexSnapshot ApplyTargetedLiveVerification(WorkspaceIndexSnapshot snap, string targetPath)
    {
        WorkspaceContextResolution res = WorkspaceContextResolver.ResolvePath(snap, targetPath);
        if (res.Project is null && res.Repository is null)
            return snap;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var records = new List<WorkspaceKnowledgeRecord>(snap.Records.Count);
        foreach (WorkspaceKnowledgeRecord rec in snap.Records)
        {
            if (res.Project is not null && string.Equals(rec.StableId, res.Project.StableId, StringComparison.OrdinalIgnoreCase))
            {
                bool exists = Directory.Exists(rec.Path);
                records.Add(rec with
                {
                    VerifiedUtc = now,
                    Freshness = exists ? KnowledgeFreshness.Fresh : KnowledgeFreshness.Unavailable,
                    Availability = exists ? "available" : "missing"
                });
                continue;
            }

            if (res.Repository is not null && string.Equals(rec.StableId, res.Repository.StableId, StringComparison.OrdinalIgnoreCase))
            {
                LiveGitHeadResult head = ResolveLiveGitHead(rec.Path);
                if (head.Found && !string.IsNullOrWhiteSpace(head.BranchOrRef))
                {
                    records.Add(rec with
                    {
                        SourceRevision = head.BranchOrRef,
                        EntityType = head.IsWorktree ? WorkspaceEntityType.Worktree : rec.EntityType,
                        VerifiedUtc = now,
                        Freshness = KnowledgeFreshness.Fresh,
                        Availability = "available"
                    });
                    continue;
                }
                if (!Directory.Exists(rec.Path))
                {
                    records.Add(rec with
                    {
                        VerifiedUtc = now,
                        Freshness = KnowledgeFreshness.Unavailable,
                        Availability = "missing"
                    });
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(head.Error))
                {
                    records.Add(rec with
                    {
                        VerifiedUtc = now,
                        Freshness = KnowledgeFreshness.Stale,
                        Availability = "error"
                    });
                    continue;
                }
            }

            records.Add(rec);
        }

        return snap with { Records = records };
    }

    public sealed record LiveGitHeadResult(
        bool Found,
        bool IsWorktree,
        bool IsDetached,
        string? BranchOrRef,
        string? ResolvedGitDir,
        string? ResolutionMethod,
        string? Error = null);

    /// <summary>
    /// Resolves the live Git branch or detached HEAD for both standard repositories (.git directory)
    /// and linked Git worktrees (.git file with 'gitdir:' pointer). Uses structured git plumbing
    /// (ProcessStartInfo.ArgumentList, no shell interpolation, no hooks) with safe file fallback when
    /// git is unavailable.
    /// </summary>
    public static LiveGitHeadResult ResolveLiveGitHead(string repoPath, string? gitExecutable = "git")
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return new LiveGitHeadResult(false, false, false, null, null, "none", "Repository or worktree directory does not exist.");

        string dotGitPath = Path.Combine(repoPath, ".git");
        bool isWorktree = false;
        string? resolvedGitDir = null;

        if (Directory.Exists(dotGitPath))
        {
            resolvedGitDir = dotGitPath;
        }
        else if (File.Exists(dotGitPath))
        {
            isWorktree = true;
            try
            {
                string pointerLine = File.ReadLines(dotGitPath).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? string.Empty;
                const string prefix = "gitdir:";
                if (!pointerLine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return new LiveGitHeadResult(false, true, false, null, null, "pointer", "Invalid .git pointer file (missing 'gitdir:' prefix).");

                string rawTarget = pointerLine[prefix.Length..].Trim();
                if (string.IsNullOrWhiteSpace(rawTarget))
                    return new LiveGitHeadResult(false, true, false, null, null, "pointer", "Invalid .git pointer file (empty gitdir target).");

                string candidateDir = Path.IsPathRooted(rawTarget)
                    ? Path.GetFullPath(rawTarget)
                    : Path.GetFullPath(Path.Combine(repoPath, rawTarget));

                if (!Directory.Exists(candidateDir))
                    return new LiveGitHeadResult(false, true, false, null, candidateDir, "pointer", "Linked worktree gitdir target does not exist.");

                resolvedGitDir = candidateDir;
            }
            catch (Exception ex)
            {
                return new LiveGitHeadResult(false, true, false, null, null, "pointer", $"Failed to parse .git pointer: {ex.GetType().Name}");
            }
        }
        else
        {
            return new LiveGitHeadResult(false, false, false, null, null, "none", "No .git directory or worktree pointer found.");
        }

        if (!string.IsNullOrWhiteSpace(gitExecutable))
        {
            if (TryRunGitPlumbing(gitExecutable, repoPath, ["symbolic-ref", "--quiet", "--short", "HEAD"], out string? symRef) &&
                !string.IsNullOrWhiteSpace(symRef))
            {
                return new LiveGitHeadResult(true, isWorktree, false, symRef.Trim(), resolvedGitDir, "git-symbolic-ref");
            }

            if (TryRunGitPlumbing(gitExecutable, repoPath, ["rev-parse", "--short", "HEAD"], out string? shortSha) &&
                !string.IsNullOrWhiteSpace(shortSha))
            {
                return new LiveGitHeadResult(true, isWorktree, true, $"detached@{shortSha.Trim()}", resolvedGitDir, "git-rev-parse");
            }
        }

        try
        {
            string headPath = Path.Combine(resolvedGitDir, "HEAD");
            if (!File.Exists(headPath))
                return new LiveGitHeadResult(false, isWorktree, false, null, resolvedGitDir, "head-file", "Resolved gitdir does not contain HEAD.");

            string line = File.ReadAllText(headPath).Trim();
            const string refPrefix = "ref: refs/heads/";
            if (line.StartsWith(refPrefix, StringComparison.OrdinalIgnoreCase))
                return new LiveGitHeadResult(true, isWorktree, false, line[refPrefix.Length..].Trim(), resolvedGitDir, "head-file");

            if (line.Length >= 7)
                return new LiveGitHeadResult(true, isWorktree, true, $"detached@{line[..Math.Min(8, line.Length)]}", resolvedGitDir, "head-file");

            return new LiveGitHeadResult(false, isWorktree, false, null, resolvedGitDir, "head-file", "Unrecognized HEAD format.");
        }
        catch (Exception ex)
        {
            return new LiveGitHeadResult(false, isWorktree, false, null, resolvedGitDir, "head-file", $"Failed to read HEAD: {ex.GetType().Name}");
        }
    }

    private static bool TryRunGitPlumbing(string gitExe, string repoPath, IReadOnlyList<string> args, out string? output)
    {
        output = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = gitExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(repoPath);
            foreach (string a in args)
                psi.ArgumentList.Add(a);

            using Process? proc = Process.Start(psi);
            if (proc is null)
                return false;

            string stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(2000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                output = stdout.Trim();
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
