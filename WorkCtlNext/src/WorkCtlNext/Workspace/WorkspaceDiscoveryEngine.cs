using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkCtlNext.Core;

namespace WorkCtlNext.Workspace;

/// <summary>
/// Explicit exclusion, privacy, size-bounding, and symlink/junction traversal policy for workspace discovery.
/// </summary>
public sealed class WorkspaceExclusionPolicy
{
    public const long DefaultMaxIndexedFileBytes = 256 * 1024; // 256 KB
    public const int DefaultMaxDiscoveryDepth = 4;

    /// <summary>
    /// Mandatory security and privacy directories that can NEVER be disabled even if user clears custom exclusions.
    /// </summary>
    public static readonly IReadOnlySet<string> MandatorySecurityExcludedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".env", "vault", ".ulvo-vault", ".ssh", ".gnupg", ".aws", ".kube", "secrets"
    };

    public static readonly IReadOnlySet<string> DefaultExcludedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", ".venv", "venv", "env", ".env", "__pycache__",
        "bin", "obj", "target", "dist", "build", ".pytest_cache", ".mypy_cache",
        ".cache", ".tmp", "temp", "TempBuild", "Backups", ".vs", ".idea",
        "vault", ".ulvo-vault", ".ssh", ".gnupg", ".aws", ".kube", "secrets",
        "packages", ".nuget"
    };

    internal static readonly HashSet<string> SensitiveFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".key", ".pfx", ".p12", ".jks", ".kdbx", ".ppk", ".cer",
        ".gguf", ".pt", ".pth", ".safetensors", ".onnx", ".ckpt", ".parquet"
    };

    internal static readonly string[] SensitiveNameTokens =
    [
        ".env", "secret", "credential", "password", "token", "id_rsa", "id_ed25519",
        "consolehost_history", "apikey", "api_key", "private_key", "kubeconfig"
    ];

    public static readonly IReadOnlySet<string> SupportedManifestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "pyproject.toml", "requirements.txt", "package.json", "Cargo.toml",
        "go.mod", "pom.xml", "build.gradle", "build.gradle.kts",
        "CMakeLists.txt", "manifest.toml", "workspace.json"
    };

    public HashSet<string> ExcludedDirectories { get; }
    public long MaxIndexedFileBytes { get; }
    public int MaxDiscoveryDepth { get; }
    public bool IndexDocumentContent { get; }

    public WorkspaceExclusionPolicy(
        IEnumerable<string>? additionalExcludedDirs = null,
        long maxIndexedFileBytes = DefaultMaxIndexedFileBytes,
        int maxDiscoveryDepth = DefaultMaxDiscoveryDepth,
        bool useDefaultConvenienceExclusions = true,
        bool indexDocumentContent = true)
    {
        // Mandatory security exclusions are ALWAYS enforced and cannot be cleared by user settings.
        ExcludedDirectories = new HashSet<string>(
            useDefaultConvenienceExclusions ? DefaultExcludedDirectories : MandatorySecurityExcludedDirectories,
            StringComparer.OrdinalIgnoreCase);
        foreach (string mandatory in MandatorySecurityExcludedDirectories)
            ExcludedDirectories.Add(mandatory);

        if (additionalExcludedDirs is not null)
        {
            foreach (string d in additionalExcludedDirs)
            {
                if (!string.IsNullOrWhiteSpace(d))
                    ExcludedDirectories.Add(d.Trim());
            }
        }
        MaxIndexedFileBytes = Math.Clamp(maxIndexedFileBytes, 4096, 4 * 1024 * 1024);
        MaxDiscoveryDepth = Math.Clamp(maxDiscoveryDepth, 1, 8);
        IndexDocumentContent = indexDocumentContent;
    }

    public static WorkspaceExclusionPolicy FromSettings(WorkspaceIntelligenceSettings? settings)
    {
        WorkspaceIntelligenceSettings effective = settings ?? new WorkspaceIntelligenceSettings();
        var normalized = new WorkspaceIntelligenceSettings
        {
            IndexingEnabled = effective.IndexingEnabled,
            AutoUpdateOnFileChanges = effective.AutoUpdateOnFileChanges,
            BackgroundRefreshEnabled = effective.BackgroundRefreshEnabled,
            ManagedRoots = [.. (effective.ManagedRoots ?? [])],
            ExcludedDirectories = [.. (effective.ExcludedDirectories ?? [])],
            ContentIndexingPolicy = effective.ContentIndexingPolicy,
            MaxIndexedFileSizeKb = effective.MaxIndexedFileSizeKb,
            WatcherDebounceMs = effective.WatcherDebounceMs,
            StaleThresholdSeconds = effective.StaleThresholdSeconds,
            MaxResultLimit = effective.MaxResultLimit,
            MaxPendingWatcherEvents = effective.MaxPendingWatcherEvents
        };
        normalized.NormalizeInPlace();

        // User-supplied ExcludedDirectories customize convenience exclusions only;
        // MandatorySecurityExcludedDirectories are ALWAYS enforced regardless.
        return new WorkspaceExclusionPolicy(
            additionalExcludedDirs: normalized.ExcludedDirectories,
            maxIndexedFileBytes: (long)normalized.MaxIndexedFileSizeKb * 1024L,
            maxDiscoveryDepth: DefaultMaxDiscoveryDepth,
            useDefaultConvenienceExclusions: false,
            indexDocumentContent: !string.Equals(normalized.ContentIndexingPolicy, "MetadataOnly", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Verifies a file is safe to inspect: not a symlink/reparse point escaping approved roots or
    /// targeting a sensitive/excluded location, and within the configured byte budget.
    /// </summary>
    public bool IsSafeFileToIndex(string filePath, IReadOnlyList<string> approvedRoots)
    {
        try
        {
            if (IsSensitiveFile(filePath)) return false;
            var info = new FileInfo(filePath);
            if (!info.Exists) return false;
            if (info.Length > MaxIndexedFileBytes) return false;

            string canonical = Path.GetFullPath(filePath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null) return false;
                canonical = Path.GetFullPath(target.FullName);
                if (IsSensitiveFile(canonical)) return false;
            }

            string? matchingRoot = approvedRoots.FirstOrDefault(r => IsSubPathOf(canonical, r));
            if (matchingRoot is null) return false;
            if (IsPathInsideExcludedDirectory(canonical, matchingRoot)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool IsExcludedDirectoryName(string directoryName)
        => string.IsNullOrWhiteSpace(directoryName) || ExcludedDirectories.Contains(directoryName.Trim());

    public bool IsPathInsideExcludedDirectory(string fullPath, string managedRoot)
    {
        string rel = Path.GetRelativePath(managedRoot, fullPath);
        if (rel.StartsWith("..", StringComparison.Ordinal))
            return true;
        string[] segments = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        // Check all directory segments (excluding leaf filename if file)
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (ExcludedDirectories.Contains(seg))
                return true;
            // Never descend into ULVO vault directories
            if (seg.Equals("vault", StringComparison.OrdinalIgnoreCase) && i > 0 && segments[i - 1].Equals(".ulvo", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool IsSensitiveFile(string filePath)
    {
        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(fileName))
            return true;
        if (fileName.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
            return true;

        string ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && SensitiveFileExtensions.Contains(ext))
            return true;

        string lower = fileName.ToLowerInvariant();
        foreach (string token in SensitiveNameTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public bool IsApprovedManifestFile(string filePath)
    {
        if (IsSensitiveFile(filePath)) return false;
        string name = Path.GetFileName(filePath);
        if (SupportedManifestNames.Contains(name)) return true;
        string ext = Path.GetExtension(name);
        return ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".sln", StringComparison.OrdinalIgnoreCase);
    }

    public bool IsApprovedDocumentationFile(string filePath)
    {
        if (IsSensitiveFile(filePath)) return false;
        string name = Path.GetFileName(filePath);
        if (name.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("README", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return true;
        return name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) &&
               (filePath.Contains($"{Path.DirectorySeparatorChar}docs{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                filePath.Contains("/docs/", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Checks whether a directory is a symlink/junction targeting outside approved roots or creating a loop.
    /// Returns true if safe to traverse, false if it must be skipped.
    /// </summary>
    public static bool IsSafeDirectoryToTraverse(
        string directoryPath,
        IReadOnlyList<string> approvedRoots,
        HashSet<string> visitedCanonicalPaths)
    {
        try
        {
            var info = new DirectoryInfo(directoryPath);
            if (!info.Exists) return false;

            string canonical = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null)
                    return false; // Broken or unreadable symlink/junction -> fail closed
                canonical = Path.GetFullPath(target.FullName).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                bool insideApproved = approvedRoots.Any(r => IsSubPathOf(canonical, r));
                if (!insideApproved)
                    return false; // Never follow symlinks/junctions outside approved roots
            }

            return visitedCanonicalPaths.Add(canonical);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSubPathOf(string candidatePath, string rootPath)
    {
        string c = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string r = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(c, r, StringComparison.OrdinalIgnoreCase))
            return true;
        return c.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Bounded, read-only workspace discovery engine. Reads WSCTL workspace.json, Git metadata,
/// .ulvo/manifest.toml bindings, supported native manifests, approved docs, and audit evidence
/// without ever executing scripts, installing packages, or mutating provider registries.
/// </summary>
public sealed class WorkspaceDiscoveryEngine
{
    private readonly WorkspaceExclusionPolicy _policy;

    public WorkspaceDiscoveryEngine(WorkspaceExclusionPolicy? policy = null)
    {
        _policy = policy ?? new WorkspaceExclusionPolicy();
    }

    public WorkspaceIndexSnapshot Discover(
        IReadOnlyList<string> managedRoots,
        string? wsctlWorkspaceJsonPath = null,
        string? indexFilePath = null,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<string> normalizedRoots = managedRoots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.GetFullPath(r.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var records = new List<WorkspaceKnowledgeRecord>();
        var registeredByPath = new Dictionary<string, WorkspaceKnowledgeRecord>(StringComparer.OrdinalIgnoreCase);
        bool anyRootUnavailable = false;
        string? lastError = null;

        // 1. Register managed workspace roots
        foreach (string root in normalizedRoots)
        {
            bool exists = Directory.Exists(root);
            if (!exists) anyRootUnavailable = true;
            records.Add(new WorkspaceKnowledgeRecord(
                EntityType: WorkspaceEntityType.WorkspaceRoot,
                StableId: $"root:{ComputeShortHash(root)}",
                DisplayName: Path.GetFileName(root) is { Length: > 0 } n ? n : root,
                Source: "workctl.config",
                Path: root,
                Provider: "workctl",
                ObservedUtc: now,
                VerifiedUtc: exists ? now : null,
                Freshness: exists ? KnowledgeFreshness.Fresh : KnowledgeFreshness.Unavailable,
                Availability: exists ? "available" : "unavailable",
                Summary: exists ? $"Managed workspace root ({root})" : $"Managed workspace root unavailable ({root})"));
        }

        // 2. Read authoritative WSCTL workspace.json (read-only; preserves stable WSCTL project IDs)
        string? wsJson = wsctlWorkspaceJsonPath;
        if (string.IsNullOrWhiteSpace(wsJson) && normalizedRoots.Count > 0)
        {
            string candidate = Path.Combine(normalizedRoots[0], "workspace.json");
            if (File.Exists(candidate)) wsJson = candidate;
        }

        if (!string.IsNullOrWhiteSpace(wsJson) && File.Exists(wsJson))
        {
            try
            {
                LoadWsctlProjects(wsJson, now, records, registeredByPath);
            }
            catch (Exception ex)
            {
                lastError = $"WSCTL workspace.json read error: {ex.Message}";
            }
        }

        // 3. Inspect each registered project root + bounded discovery of unregistered projects, docs, manifests, git, ULVO, and audits
        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkspaceKnowledgeRecord reg in registeredByPath.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(reg.Path))
            {
                InspectProjectDirectory(reg.Path, reg.StableId, reg.DisplayName, reg.RegistrationStatus, normalizedRoots, now, records);
            }
        }

        foreach (string root in normalizedRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            DiscoverRootRecursive(root, root, depth: 0, normalizedRoots, visitedDirs, registeredByPath, now, records, cancellationToken);
        }

        // Deduplicate by StableId (keeping freshest)
        List<WorkspaceKnowledgeRecord> deduped = records
            .GroupBy(r => r.StableId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.ObservedUtc).First())
            .OrderBy(r => r.EntityType)
            .ThenBy(r => r.StableId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        WorkspaceIndexState state = lastError is not null
            ? WorkspaceIndexState.Error
            : (anyRootUnavailable ? WorkspaceIndexState.Partial : WorkspaceIndexState.Ready);

        return new WorkspaceIndexSnapshot(
            SchemaVersion: WorkspaceIndexSnapshot.CurrentSchemaVersion,
            GeneratedUtc: now,
            LastReconciledUtc: now,
            State: state,
            ManagedRoots: normalizedRoots,
            Records: deduped,
            IndexFilePath: indexFilePath,
            LastError: lastError);
    }

    private void LoadWsctlProjects(
        string workspaceJsonPath,
        DateTimeOffset now,
        List<WorkspaceKnowledgeRecord> records,
        Dictionary<string, WorkspaceKnowledgeRecord> registeredByPath)
    {
        string raw = File.ReadAllText(workspaceJsonPath, Encoding.UTF8);
        using JsonDocument doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("projects", out JsonElement projectsEl) || projectsEl.ValueKind != JsonValueKind.Array)
            return;

        string wsRoot = Path.GetDirectoryName(Path.GetFullPath(workspaceJsonPath)) ?? string.Empty;
        foreach (JsonElement p in projectsEl.EnumerateArray())
        {
            string id = p.TryGetProperty("id", out JsonElement idEl) ? (idEl.GetString() ?? string.Empty).Trim() : string.Empty;
            string name = p.TryGetProperty("name", out JsonElement nEl) ? (nEl.GetString() ?? id).Trim() : id;
            string category = p.TryGetProperty("category", out JsonElement cEl) ? (cEl.GetString() ?? "unknown").Trim() : "unknown";
            string relOrAbsPath = p.TryGetProperty("path", out JsonElement pathEl) ? (pathEl.GetString() ?? string.Empty).Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(relOrAbsPath))
                continue;

            string fullPath = Path.IsPathRooted(relOrAbsPath)
                ? Path.GetFullPath(relOrAbsPath)
                : Path.GetFullPath(Path.Combine(wsRoot, relOrAbsPath));
            fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            bool exists = Directory.Exists(fullPath);
            ProjectRegistrationStatus status = !exists
                ? ProjectRegistrationStatus.Missing
                : (category.Equals("completed", StringComparison.OrdinalIgnoreCase) || category.Equals("archived", StringComparison.OrdinalIgnoreCase)
                    ? ProjectRegistrationStatus.Archived
                    : ProjectRegistrationStatus.Registered);

            string stableId = $"project:wsctl:{id}";
            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["wsctl_id"] = id,
                ["category"] = category
            };

            var rec = new WorkspaceKnowledgeRecord(
                EntityType: WorkspaceEntityType.Project,
                StableId: stableId,
                DisplayName: name,
                Source: workspaceJsonPath,
                Path: fullPath,
                Provider: "wsctl",
                ObservedUtc: now,
                VerifiedUtc: now,
                Freshness: exists ? KnowledgeFreshness.Fresh : KnowledgeFreshness.Stale,
                Availability: exists ? "available" : "missing",
                ProjectId: id,
                RegistrationStatus: status,
                Summary: $"{name} ({category}, {status})",
                Tags: ["project", "wsctl", category, id],
                Metadata: meta);

            records.Add(rec);
            registeredByPath[fullPath] = rec;

            // Capture any declared WSCTL actions (read-only metadata; never auto-executed)
            if (p.TryGetProperty("actions", out JsonElement actionsEl) && actionsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty act in actionsEl.EnumerateObject())
                {
                    string actionCmd = act.Value.ValueKind == JsonValueKind.String ? (act.Value.GetString() ?? string.Empty) : act.Value.ToString();
                    records.Add(new WorkspaceKnowledgeRecord(
                        EntityType: WorkspaceEntityType.RegisteredAction,
                        StableId: $"action:{id}:{act.Name}",
                        DisplayName: $"{id}:{act.Name}",
                        Source: workspaceJsonPath,
                        Path: fullPath,
                        Provider: "wsctl",
                        ObservedUtc: now,
                        VerifiedUtc: now,
                        Freshness: KnowledgeFreshness.Fresh,
                        Availability: exists ? "available" : "unavailable",
                        ProjectId: id,
                        RegistrationStatus: status,
                        Summary: $"Declared WSCTL action '{act.Name}' for '{name}' (preview only; never auto-executed).",
                        Tags: ["action", "wsctl", id, act.Name],
                        RelatedIds: [stableId],
                        Metadata: new Dictionary<string, string> { ["action_name"] = act.Name, ["command_preview"] = actionCmd }));
                }
            }
        }
    }

    private void DiscoverRootRecursive(
        string managedRoot,
        string currentDir,
        int depth,
        IReadOnlyList<string> approvedRoots,
        HashSet<string> visitedCanonicalDirs,
        Dictionary<string, WorkspaceKnowledgeRecord> registeredByPath,
        DateTimeOffset now,
        List<WorkspaceKnowledgeRecord> records,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > _policy.MaxDiscoveryDepth)
            return;

        if (!WorkspaceExclusionPolicy.IsSafeDirectoryToTraverse(currentDir, approvedRoots, visitedCanonicalDirs))
            return;

        // Check root-level AGENTS.md or docs
        if (depth == 0)
        {
            string agentsPath = Path.Combine(currentDir, "AGENTS.md");
            if (File.Exists(agentsPath))
                TryIndexDocument(agentsPath, projectId: null, projectStableId: null, now, records);
        }

        // Check if this directory is an Audits folder (index manifest/zip metadata only, never extract private content)
        string dirName = Path.GetFileName(currentDir);
        if (dirName.Equals("Audits", StringComparison.OrdinalIgnoreCase))
        {
            DiscoverAuditEvidence(currentDir, now, records);
            return;
        }

        // Detect unregistered project candidate (has .git or native manifest, not already registered)
        if (depth >= 1 && !registeredByPath.ContainsKey(currentDir) && IsProjectCandidateDirectory(currentDir))
        {
            string unregId = $"unreg-{ComputeShortHash(currentDir)}";
            string stableId = $"project:discovered:{unregId}";
            var rec = new WorkspaceKnowledgeRecord(
                EntityType: WorkspaceEntityType.Project,
                StableId: stableId,
                DisplayName: dirName,
                Source: "workctl.discovery",
                Path: currentDir,
                Provider: "workctl",
                ObservedUtc: now,
                VerifiedUtc: now,
                Freshness: KnowledgeFreshness.Fresh,
                Availability: "available",
                ProjectId: unregId,
                RegistrationStatus: ProjectRegistrationStatus.Unregistered,
                Summary: $"Discovered unregistered project '{dirName}' at {currentDir}",
                Tags: ["project", "unregistered", dirName.ToLowerInvariant()]);
            records.Add(rec);
            InspectProjectDirectory(currentDir, stableId, dirName, ProjectRegistrationStatus.Unregistered, approvedRoots, now, records);
            // Still check for nested subprojects up to MaxDiscoveryDepth
        }

        string[] subdirs;
        try
        {
            subdirs = Directory.GetDirectories(currentDir);
        }
        catch
        {
            return;
        }

        foreach (string sub in subdirs)
        {
            string subName = Path.GetFileName(sub);
            if (_policy.IsExcludedDirectoryName(subName))
                continue;
            DiscoverRootRecursive(managedRoot, sub, depth + 1, approvedRoots, visitedCanonicalDirs, registeredByPath, now, records, cancellationToken);
        }
    }

    private bool IsProjectCandidateDirectory(string dir)
    {
        if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git")))
            return true;
        foreach (string manifest in WorkspaceExclusionPolicy.SupportedManifestNames)
        {
            if (manifest.Equals("workspace.json", StringComparison.OrdinalIgnoreCase))
                continue;
            if (File.Exists(Path.Combine(dir, manifest)))
                return true;
        }
        if (File.Exists(Path.Combine(dir, ".ulvo", "manifest.toml")))
            return true;
        try
        {
            return Directory.EnumerateFiles(dir, "*.csproj").Any() ||
                   Directory.EnumerateFiles(dir, "*.slnx").Any() ||
                   Directory.EnumerateFiles(dir, "*.sln").Any();
        }
        catch
        {
            return false;
        }
    }

    private void InspectProjectDirectory(
        string projectDir,
        string projectStableId,
        string projectName,
        ProjectRegistrationStatus regStatus,
        IReadOnlyList<string> approvedRoots,
        DateTimeOffset now,
        List<WorkspaceKnowledgeRecord> records)
    {
        string projectId = projectStableId.Split(':').Last();

        // 1. Git repository / worktree metadata (fast read-only .git/HEAD parse; zero subprocess overhead)
        string gitMarker = Path.Combine(projectDir, ".git");
        if (Directory.Exists(gitMarker) || File.Exists(gitMarker))
        {
            InspectGitMetadata(projectDir, gitMarker, projectId, projectStableId, projectName, now, records);
        }

        // 2. ULVO connector manifest (.ulvo/manifest.toml) — read-only metadata only, NEVER touches vault
        string ulvoManifest = Path.Combine(projectDir, ".ulvo", "manifest.toml");
        if (File.Exists(ulvoManifest))
        {
            InspectUlvoManifest(ulvoManifest, projectDir, projectId, projectStableId, projectName, now, records);
        }

        // 3. Supported native manifests & approved docs in project root
        try
        {
            foreach (string file in Directory.EnumerateFiles(projectDir))
            {
                if (_policy.IsSensitiveFile(file))
                    continue;
                if (_policy.IsApprovedManifestFile(file))
                    TryIndexManifest(file, projectId, projectStableId, now, records);
                else if (_policy.IsApprovedDocumentationFile(file))
                    TryIndexDocument(file, projectId, projectStableId, now, records);
            }

            string docsDir = Path.Combine(projectDir, "docs");
            if (Directory.Exists(docsDir) && WorkspaceExclusionPolicy.IsSafeDirectoryToTraverse(docsDir, approvedRoots, new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
            {
                foreach (string docFile in Directory.EnumerateFiles(docsDir, "*.md"))
                {
                    if (!_policy.IsSensitiveFile(docFile))
                        TryIndexDocument(docFile, projectId, projectStableId, now, records);
                }
            }
        }
        catch
        {
            // Inaccessible directory/file must not abort workspace discovery
        }
    }

    private static void InspectGitMetadata(
        string projectDir,
        string gitMarker,
        string projectId,
        string projectStableId,
        string projectName,
        DateTimeOffset now,
        List<WorkspaceKnowledgeRecord> records)
    {
        bool isWorktree = File.Exists(gitMarker);
        string branch = "unknown";
        try
        {
            string headFile = Path.Combine(gitMarker, "HEAD");
            if (isWorktree)
            {
                string gitDirLine = File.ReadAllText(gitMarker, Encoding.UTF8).Trim();
                if (gitDirLine.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    string target = gitDirLine["gitdir:".Length..].Trim();
                    string resolved = Path.IsPathRooted(target) ? target : Path.GetFullPath(Path.Combine(projectDir, target));
                    headFile = Path.Combine(resolved, "HEAD");
                }
            }
            if (File.Exists(headFile))
            {
                string headText = File.ReadAllText(headFile, Encoding.UTF8).Trim();
                branch = headText.StartsWith("ref: refs/heads/", StringComparison.Ordinal)
                    ? headText["ref: refs/heads/".Length..]
                    : (headText.Length >= 12 ? $"detached@{headText[..12]}" : headText);
            }
        }
        catch
        {
            branch = "unreadable";
        }

        records.Add(new WorkspaceKnowledgeRecord(
            EntityType: isWorktree ? WorkspaceEntityType.Worktree : WorkspaceEntityType.Repository,
            StableId: $"{(isWorktree ? "worktree" : "repo")}:{ComputeShortHash(projectDir)}",
            DisplayName: $"{projectName} ({branch})",
            Source: gitMarker,
            Path: projectDir,
            Provider: "git",
            ObservedUtc: now,
            VerifiedUtc: now,
            Freshness: KnowledgeFreshness.Fresh,
            Availability: "available",
            SourceRevision: branch,
            ProjectId: projectId,
            Summary: $"{(isWorktree ? "Git worktree" : "Git repository")} on branch '{branch}'",
            Tags: ["git", isWorktree ? "worktree" : "repository", branch, projectId],
            RelatedIds: [projectStableId],
            Metadata: new Dictionary<string, string> { ["branch"] = branch, ["is_worktree"] = isWorktree.ToString().ToLowerInvariant() }));
    }

    private void InspectUlvoManifest(
        string manifestPath,
        string projectDir,
        string projectId,
        string projectStableId,
        string projectName,
        DateTimeOffset now,
        List<WorkspaceKnowledgeRecord> records)
    {
        string? content = TryReadBoundedText(manifestPath, out string? hash);
        if (content is null) return;

        string? runtimeHint = null;
        foreach (string rawLine in content.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("python", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("runtime", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("version", StringComparison.OrdinalIgnoreCase))
            {
                runtimeHint = line;
                break;
            }
        }

        records.Add(new WorkspaceKnowledgeRecord(
            EntityType: WorkspaceEntityType.RuntimeBinding,
            StableId: $"runtime:ulvo:{ComputeShortHash(projectDir)}",
            DisplayName: $"ULVO Binding ({projectName})",
            Source: manifestPath,
            Path: manifestPath,
            Provider: "ulvo",
            ObservedUtc: now,
            VerifiedUtc: now,
            Freshness: KnowledgeFreshness.Fresh,
            Availability: "available",
            ContentHash: hash,
            ProjectId: projectId,
            Summary: string.IsNullOrWhiteSpace(runtimeHint)
                ? $"ULVO-managed runtime binding declared in {manifestPath}"
                : $"ULVO-managed runtime binding ({runtimeHint})",
            Tags: ["ulvo", "runtime", "binding", projectId],
            RelatedIds: [projectStableId],
            Metadata: new Dictionary<string, string> { ["manager"] = "ulvo", ["hint"] = runtimeHint ?? "declared" }));
    }

    private void TryIndexManifest(string filePath, string projectId, string projectStableId, DateTimeOffset now, List<WorkspaceKnowledgeRecord> records)
    {
        string? content = TryReadBoundedText(filePath, out string? hash);
        if (content is null) return;
        string name = Path.GetFileName(filePath);
        string firstLine = content.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => !string.IsNullOrEmpty(l)) ?? name;
        if (firstLine.Length > 140) firstLine = firstLine[..140] + "...";

        records.Add(new WorkspaceKnowledgeRecord(
            EntityType: WorkspaceEntityType.Manifest,
            StableId: $"manifest:{ComputeShortHash(filePath)}",
            DisplayName: name,
            Source: filePath,
            Path: filePath,
            Provider: "workctl",
            ObservedUtc: now,
            VerifiedUtc: now,
            Freshness: KnowledgeFreshness.Fresh,
            Availability: "available",
            ContentHash: hash,
            ProjectId: projectId,
            Summary: $"Manifest '{name}': {firstLine}",
            Tags: ["manifest", name.ToLowerInvariant(), projectId],
            RelatedIds: [projectStableId]));
    }

    private void TryIndexDocument(string filePath, string? projectId, string? projectStableId, DateTimeOffset now, List<WorkspaceKnowledgeRecord> records)
    {
        string? content = TryReadBoundedText(filePath, out string? hash);
        if (content is null) return;
        string name = Path.GetFileName(filePath);
        string heading = content.Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith('#') || l.Length > 12) ?? name;
        heading = heading.TrimStart('#', ' ');
        if (heading.Length > 160) heading = heading[..160] + "...";

        records.Add(new WorkspaceKnowledgeRecord(
            EntityType: WorkspaceEntityType.DocumentationSection,
            StableId: $"doc:{ComputeShortHash(filePath)}",
            DisplayName: name,
            Source: filePath,
            Path: filePath,
            Provider: "workctl",
            ObservedUtc: now,
            VerifiedUtc: now,
            Freshness: KnowledgeFreshness.Fresh,
            Availability: "available",
            ContentHash: hash,
            ProjectId: projectId,
            Summary: $"{name}: {heading}",
            Tags: projectId is null ? ["docs", name.ToLowerInvariant()] : ["docs", name.ToLowerInvariant(), projectId],
            RelatedIds: projectStableId is null ? null : [projectStableId]));
    }

    private static void DiscoverAuditEvidence(string auditsDir, DateTimeOffset now, List<WorkspaceKnowledgeRecord> records)
    {
        try
        {
            foreach (string zip in Directory.EnumerateFiles(auditsDir, "*.zip", SearchOption.AllDirectories).Take(40))
            {
                var fi = new FileInfo(zip);
                string name = fi.Name;
                records.Add(new WorkspaceKnowledgeRecord(
                    EntityType: WorkspaceEntityType.AuditEvidence,
                    StableId: $"audit:{ComputeShortHash(zip)}",
                    DisplayName: name,
                    Source: zip,
                    Path: zip,
                    Provider: "workctl.audit",
                    ObservedUtc: now,
                    VerifiedUtc: now,
                    Freshness: KnowledgeFreshness.Fresh,
                    Availability: "available",
                    Summary: $"Sealed audit evidence archive '{name}' ({fi.Length:N0} bytes, modified {fi.LastWriteTimeUtc:yyyy-MM-dd HH:mm}Z)",
                    Tags: ["audit", "evidence", "zip", name.ToLowerInvariant()],
                    Metadata: new Dictionary<string, string>
                    {
                        ["size_bytes"] = fi.Length.ToString(),
                        ["last_write_utc"] = fi.LastWriteTimeUtc.ToString("O")
                    }));
            }
        }
        catch
        {
            // Non-fatal on inaccessible audit subdirectories
        }
    }

    private string? TryReadBoundedText(string filePath, out string? contentHash)
    {
        contentHash = null;
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length > _policy.MaxIndexedFileBytes)
                return null;
            byte[] bytes = File.ReadAllBytes(filePath);
            contentHash = Convert.ToHexString(SHA256.HashData(bytes));
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    public static string ComputeShortHash(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim().ToLowerInvariant()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
