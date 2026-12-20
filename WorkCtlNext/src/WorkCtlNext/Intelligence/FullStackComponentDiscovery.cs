using System.Diagnostics;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

/// <summary>
/// Full-stack component compatibility levels (Phase 3.0 E6 reconciled L0-L5).
/// Static discovery produces at most L3RuntimeBound; L4 and L5 require runtime pane/verification authority.
/// </summary>
public enum ComponentCompatibilityLevel
{
    L0Generic = 0,
    L1StaticManifest = 1,
    L2RoleAndFramework = 2,
    L3RuntimeBound = 3,
    L4MultiPaneIsolated = 4,
    L5VerificationOwned = 5
}

public enum ComponentRoleKind
{
    Unknown = 0,
    Frontend = 1,
    Backend = 2,
    Api = 3,
    FullStack = 4,
    Library = 5,
    Infrastructure = 6,
    Cli = 7
}

/// <summary>
/// Explicitly separates declared runtime requirements, on-disk installations, session-resolvable
/// runtimes, version-verified probes, static ULVO config declaration, verified ULVO-managed bindings,
/// and unknown/unavailable states (Phase 3.0 E4).
/// </summary>
public enum RuntimeBindingVerificationState
{
    UnknownOrUnavailable = 0,
    DeclaredRequirement = 1,
    InstalledOnDisk = 2,
    SessionResolvable = 3,
    VersionVerified = 4,
    UlvoConfigDeclared = 5,
    UlvoManaged = 6
}

/// <summary>
/// Static declaration of a development service discovered from Dockerfile or Docker Compose.
/// Declared ports are NEVER equated with live running endpoints, secrets are NEVER extracted,
/// and containers are NEVER auto-executed.
/// </summary>
public sealed record DeclaredDevServiceSpec(
    string ServiceName,
    string SourceFile,
    string? BuildContext,
    IReadOnlyList<string> DeclaredPorts)
{
    public bool IsLiveEndpointVerified => false;
}

public sealed record ComponentRuntimeRequirement(
    string RuntimeId,
    string? DeclaredConstraint,
    string? PackageManager,
    RuntimeBindingVerificationState VerificationState,
    string ProvenanceDetail);

/// <summary>
/// Immutable, zero-execution descriptor of a discovered workspace component (Frontend, Backend, API, Infra, etc.).
/// Keeps Workspace root, Repository root, Component root, Runtime binding, and Declared services strictly distinct.
/// </summary>
public sealed record DiscoveredComponentDescriptor(
    string ComponentId,
    string DisplayName,
    string ComponentRoot,
    string? RepositoryRoot,
    string? WorkspaceRoot,
    ComponentRoleKind Role,
    string PrimaryEcosystem,
    IReadOnlyList<string> DetectedFrameworks,
    IReadOnlyList<string> DetectedTestRunners,
    ComponentCompatibilityLevel CompatibilityLevel,
    ComponentRuntimeRequirement? PrimaryRuntime,
    IReadOnlyList<DeclaredDevServiceSpec> DeclaredServices,
    ProjectManifestSnapshot Manifest,
    string ShortBadgeLabel,
    string ProvenanceSummary,
    bool HasUlvoManifest = false);

public sealed record FullStackWorkspaceTopology(
    string WorkspaceRoot,
    string? RepositoryRoot,
    IReadOnlyList<DiscoveredComponentDescriptor> Components,
    bool IsMonorepo,
    DateTimeOffset CapturedAtUtc,
    bool IsPartial = false,
    string? TruncationReason = null)
{
    public static readonly FullStackWorkspaceTopology Empty = new(
        WorkspaceRoot: string.Empty,
        RepositoryRoot: null,
        Components: [],
        IsMonorepo: false,
        CapturedAtUtc: DateTimeOffset.MinValue);
}

/// <summary>
/// Bounded, zero-execution, reparse-point-safe static multi-component discovery engine (Phase 2.1).
/// Extends ProjectManifestDiscovery across JS/TS Frontend, Node.js Backend, Python Backend,
/// .NET Multi-Project Solutions, Mixed Monorepos, Secondary Ecosystems (Cargo/Go/Maven/Gradle/CMake),
/// and Docker/Compose static service metadata.
/// </summary>
public static class FullStackComponentDiscovery
{
    private const long MaxInspectBytes = 128 * 1024;
    private const int DefaultMaxDepth = 2;
    private const int DefaultMaxComponents = 24;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", "node_modules", "bin", "obj", ".venv", "venv", "__pycache__",
        "dist", "build", ".next", ".nuxt", ".angular", "target", ".vs", ".idea", ".vscode",
        "coverage", "TestResults", "artifacts", "qualification"
    };

    /// <summary>
    /// Discovers a single component descriptor for a directory via pure static inspection (zero subprocesses).
    /// </summary>
    public static DiscoveredComponentDescriptor InspectComponentDirectory(
        string componentDir,
        string? workspaceRoot = null,
        string? repositoryRoot = null,
        CompletionShellKind shell = CompletionShellKind.PowerShell7,
        IReadOnlyDictionary<string, ProviderAvailabilityState>? sessionToolAvailability = null,
        SessionRuntimeBinding? verifiedRuntimeBinding = null)
    {
        if (string.IsNullOrWhiteSpace(componentDir) ||
            WorkspaceFactsCache.IsNetworkOrUncPath(componentDir) ||
            !Directory.Exists(componentDir) ||
            StructuredCompletionService.HasReparsePointInPath(componentDir))
        {
            return new DiscoveredComponentDescriptor(
                ComponentId: "unknown",
                DisplayName: "Unknown",
                ComponentRoot: componentDir ?? string.Empty,
                RepositoryRoot: repositoryRoot,
                WorkspaceRoot: workspaceRoot,
                Role: ComponentRoleKind.Unknown,
                PrimaryEcosystem: "unknown",
                DetectedFrameworks: [],
                DetectedTestRunners: [],
                CompatibilityLevel: ComponentCompatibilityLevel.L0Generic,
                PrimaryRuntime: null,
                DeclaredServices: [],
                Manifest: ProjectManifestSnapshot.Empty,
                ShortBadgeLabel: "Unknown",
                ProvenanceSummary: "Directory is missing, non-local, or contains a reparse point.");
        }

        string normalizedRoot = PathNormalizer.NormalizeDisplayPath(componentDir);
        string? normWs = !string.IsNullOrWhiteSpace(workspaceRoot) ? PathNormalizer.NormalizeDisplayPath(workspaceRoot) : null;
        string? normRepo = !string.IsNullOrWhiteSpace(repositoryRoot)
            ? PathNormalizer.NormalizeDisplayPath(repositoryRoot)
            : FindNearestGitRoot(normalizedRoot);

        ProjectManifestSnapshot manifest = ProjectManifestDiscovery.ScanDirectory(normalizedRoot, shell);

        var frameworks = new List<string>();
        var testRunners = new List<string>();
        var declaredServices = new List<DeclaredDevServiceSpec>();
        string? declaredConstraint = null;
        string? packageManager = null;
        string primaryEcosystem = "generic";
        ComponentRoleKind role = ComponentRoleKind.Unknown;

        bool hasUlvo = File.Exists(Path.Combine(normalizedRoot, ".ulvo", "manifest.toml"));

        // Slice A & B: JS/TS Frontend & Node.js Backend
        string pkgJson = Path.Combine(normalizedRoot, "package.json");
        bool hasNode = File.Exists(pkgJson) && !StructuredCompletionService.IsExcludedSensitivePath(pkgJson);
        if (hasNode)
        {
            primaryEcosystem = "node";
            packageManager = DetectNodePackageManager(normalizedRoot);
            InspectNodePackageMetadata(pkgJson, normalizedRoot, frameworks, testRunners, ref declaredConstraint);

            bool hasFrontendEvidence = frameworks.Any(f => f is "React" or "Vite" or "Next.js" or "Vue" or "Angular");
            bool hasNodeBackendEvidence = frameworks.Any(f => f is "Express" or "Fastify" or "NestJS" or "Hono" or "Koa");

            if (hasFrontendEvidence && hasNodeBackendEvidence)
                role = ComponentRoleKind.FullStack;
            else if (hasFrontendEvidence)
                role = ComponentRoleKind.Frontend;
            else if (hasNodeBackendEvidence)
                role = ComponentRoleKind.Backend;
            else
                role = ComponentRoleKind.Library;
        }

        // Slice C: Python Backend
        string pyprojectPath = Path.Combine(normalizedRoot, "pyproject.toml");
        string reqPath = Path.Combine(normalizedRoot, "requirements.txt");
        bool hasPython = (File.Exists(pyprojectPath) && !StructuredCompletionService.IsExcludedSensitivePath(pyprojectPath)) ||
                         (File.Exists(reqPath) && !StructuredCompletionService.IsExcludedSensitivePath(reqPath));
        if (hasPython)
        {
            if (primaryEcosystem == "generic")
                primaryEcosystem = "python";
            if (string.IsNullOrWhiteSpace(packageManager))
                packageManager = DetectPythonPackageManager(normalizedRoot);

            InspectPythonMetadata(normalizedRoot, pyprojectPath, reqPath, frameworks, testRunners, ref declaredConstraint);
            if (role == ComponentRoleKind.Unknown)
                role = ComponentRoleKind.Backend;
        }

        // Slice D: .NET Multi-Project Solution (strictly static XML, zero MSBuild execution)
        bool hasDotnet = InspectDotnetComponentMetadata(normalizedRoot, frameworks, testRunners, ref declaredConstraint);
        if (hasDotnet)
        {
            if (primaryEcosystem == "generic")
            {
                primaryEcosystem = "dotnet";
                packageManager = "dotnet";
            }
            if (role == ComponentRoleKind.Unknown)
            {
                if (frameworks.Contains("ASP.NET Core", StringComparer.OrdinalIgnoreCase))
                    role = ComponentRoleKind.Api;
                else if (frameworks.Contains("WPF", StringComparer.OrdinalIgnoreCase))
                    role = ComponentRoleKind.Frontend;
                else
                    role = ComponentRoleKind.Backend;
            }
        }

        // Slice E: Docker / Compose static service metadata (zero secret extraction, zero container execution)
        InspectDockerAndComposeStatic(normalizedRoot, declaredServices);
        if (declaredServices.Count > 0 && primaryEcosystem == "generic")
        {
            primaryEcosystem = "docker";
            role = ComponentRoleKind.Infrastructure;
        }

        // Secondary ecosystems (Cargo, Go, Maven, Gradle, CMake)
        if (primaryEcosystem == "generic" && manifest.DetectedEcosystems.Count > 0)
        {
            primaryEcosystem = manifest.DetectedEcosystems[0];
            packageManager ??= primaryEcosystem;
            role = primaryEcosystem is "docker" ? ComponentRoleKind.Infrastructure : ComponentRoleKind.Backend;
        }

        List<string> distinctFrameworks = frameworks.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        List<string> distinctTests = testRunners.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Runtime binding state separation (E4: UlvoConfigDeclared vs verified UlvoManaged)
        ComponentRuntimeRequirement? runtimeReq = BuildRuntimeRequirement(
            primaryEcosystem, declaredConstraint, packageManager, hasUlvo, sessionToolAvailability, verifiedRuntimeBinding);

        // Compatibility Level L0-L5
        ComponentCompatibilityLevel compatLevel = ComputeCompatibilityLevel(
            primaryEcosystem, manifest, distinctFrameworks, declaredServices, runtimeReq);

        string componentId = ComputeComponentId(normalizedRoot, normWs ?? normRepo);
        string displayName = Path.GetFileName(normalizedRoot);
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = componentId;

        string badge = BuildShortBadgeLabel(role, primaryEcosystem);
        string provenance = BuildProvenanceSummary(
            componentId, role, primaryEcosystem, distinctFrameworks, runtimeReq, declaredServices, compatLevel);

        return new DiscoveredComponentDescriptor(
            ComponentId: componentId,
            DisplayName: displayName,
            ComponentRoot: normalizedRoot,
            RepositoryRoot: normRepo,
            WorkspaceRoot: normWs,
            Role: role,
            PrimaryEcosystem: primaryEcosystem,
            DetectedFrameworks: distinctFrameworks,
            DetectedTestRunners: distinctTests,
            CompatibilityLevel: compatLevel,
            PrimaryRuntime: runtimeReq,
            DeclaredServices: declaredServices,
            Manifest: manifest,
            ShortBadgeLabel: badge,
            ProvenanceSummary: provenance,
            HasUlvoManifest: hasUlvo);
    }

    /// <summary>
    /// Phase 3.1 Sec 10: Pure in-memory (zero filesystem I/O) projection of a cached static
    /// DiscoveredComponentDescriptor onto a specific session's runtime availability and ULVO binding.
    /// Ensures shared repository topology caches never leak Pane A's runtime state into Pane B.
    /// </summary>
    public static DiscoveredComponentDescriptor ProjectDescriptorForSession(
        DiscoveredComponentDescriptor staticDescriptor,
        IReadOnlyDictionary<string, ProviderAvailabilityState>? sessionToolAvailability,
        SessionRuntimeBinding? verifiedRuntimeBinding)
    {
        ArgumentNullException.ThrowIfNull(staticDescriptor);
        if (staticDescriptor.PrimaryEcosystem is "unknown" or "generic")
            return staticDescriptor;

        ComponentRuntimeRequirement? runtimeReq = BuildRuntimeRequirement(
            staticDescriptor.PrimaryEcosystem,
            staticDescriptor.PrimaryRuntime?.DeclaredConstraint,
            staticDescriptor.PrimaryRuntime?.PackageManager,
            staticDescriptor.HasUlvoManifest,
            sessionToolAvailability,
            verifiedRuntimeBinding);

        ComponentCompatibilityLevel compatLevel = ComputeCompatibilityLevel(
            staticDescriptor.PrimaryEcosystem,
            staticDescriptor.Manifest,
            staticDescriptor.DetectedFrameworks,
            staticDescriptor.DeclaredServices,
            runtimeReq);

        string provenance = BuildProvenanceSummary(
            staticDescriptor.ComponentId,
            staticDescriptor.Role,
            staticDescriptor.PrimaryEcosystem,
            staticDescriptor.DetectedFrameworks,
            runtimeReq,
            staticDescriptor.DeclaredServices,
            compatLevel);

        return staticDescriptor with
        {
            CompatibilityLevel = compatLevel,
            PrimaryRuntime = runtimeReq,
            ProvenanceSummary = provenance
        };
    }

    /// <summary>
    /// Phase 3.1 Sec 10: Pure in-memory projection of a shared static FullStackWorkspaceTopology
    /// onto a specific session's runtime availability and ULVO binding.
    /// </summary>
    public static FullStackWorkspaceTopology ProjectTopologyForSession(
        FullStackWorkspaceTopology staticTopology,
        IReadOnlyDictionary<string, ProviderAvailabilityState>? sessionToolAvailability,
        SessionRuntimeBinding? verifiedRuntimeBinding)
    {
        ArgumentNullException.ThrowIfNull(staticTopology);
        if (staticTopology.Components.Count == 0)
            return staticTopology;

        var projected = new List<DiscoveredComponentDescriptor>(staticTopology.Components.Count);
        foreach (DiscoveredComponentDescriptor comp in staticTopology.Components)
            projected.Add(ProjectDescriptorForSession(comp, sessionToolAvailability, verifiedRuntimeBinding));

        return staticTopology with { Components = projected };
    }

    public const int DefaultMaxDirectoriesVisited = 128;
    public const int DefaultMaxEntriesExaminedPerDir = 256;
    public const int DefaultMaxSelectedSubdirsPerDir = 48;
    public const int DefaultMaxFilesExaminedPerDir = 128;
    public const int DefaultMaxElapsedMs = 750;

    /// <summary>
    /// Compatibility overload without CancellationToken for synchronous callers.
    /// </summary>
    public static FullStackWorkspaceTopology DiscoverWorkspaceComponents(
        string workspaceRoot,
        int maxDepth = DefaultMaxDepth,
        int maxComponents = DefaultMaxComponents,
        CompletionShellKind shell = CompletionShellKind.PowerShell7,
        IReadOnlyDictionary<string, ProviderAvailabilityState>? sessionToolAvailability = null,
        SessionRuntimeBinding? verifiedRuntimeBinding = null)
        => DiscoverWorkspaceComponents(
            workspaceRoot,
            maxDepth,
            maxComponents,
            shell,
            sessionToolAvailability,
            verifiedRuntimeBinding,
            DefaultMaxDirectoriesVisited,
            DefaultMaxEntriesExaminedPerDir,
            DefaultMaxSelectedSubdirsPerDir,
            DefaultMaxElapsedMs,
            CancellationToken.None);

    /// <summary>
    /// Discovers root and nested components inside a workspace or monorepo root with strict depth,
    /// directory/file/time budgets, CancellationToken support, and filter-before-cap traversal (Phase 3.1 Sec 12).
    /// </summary>
    public static FullStackWorkspaceTopology DiscoverWorkspaceComponents(
        string workspaceRoot,
        int maxDepth,
        int maxComponents,
        CompletionShellKind shell,
        IReadOnlyDictionary<string, ProviderAvailabilityState>? sessionToolAvailability,
        SessionRuntimeBinding? verifiedRuntimeBinding,
        int maxDirectoriesVisited,
        int maxEntriesExaminedPerDir = DefaultMaxEntriesExaminedPerDir,
        int maxSelectedSubdirsPerDir = DefaultMaxSelectedSubdirsPerDir,
        int maxElapsedMs = DefaultMaxElapsedMs,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new FullStackWorkspaceTopology(
                WorkspaceRoot: string.IsNullOrWhiteSpace(workspaceRoot) ? string.Empty : PathNormalizer.NormalizeDisplayPath(workspaceRoot),
                RepositoryRoot: null,
                Components: [],
                IsMonorepo: false,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                IsPartial: true,
                TruncationReason: "cancelled");
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot) ||
            WorkspaceFactsCache.IsNetworkOrUncPath(workspaceRoot) ||
            !Directory.Exists(workspaceRoot) ||
            StructuredCompletionService.HasReparsePointInPath(workspaceRoot))
        {
            return FullStackWorkspaceTopology.Empty;
        }

        string normWs = PathNormalizer.NormalizeDisplayPath(workspaceRoot);
        string? repoRoot = FindNearestGitRoot(normWs);
        var components = new List<DiscoveredComponentDescriptor>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((normWs, 0));

        var sw = Stopwatch.StartNew();
        int visitedDirs = 0;
        bool hitTimeBudget = false;
        bool hitDirBudget = false;
        bool hitComponentBudget = false;

        while (queue.Count > 0)
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            if (sw.ElapsedMilliseconds >= maxElapsedMs)
            {
                hitTimeBudget = true;
                break;
            }
            if (components.Count >= maxComponents)
            {
                hitComponentBudget = true;
                break;
            }
            if (visitedDirs >= maxDirectoriesVisited)
            {
                hitDirBudget = true;
                break;
            }

            (string currentDir, int depth) = queue.Dequeue();
            visitedDirs++;

            if (depth > 0 && StructuredCompletionService.HasReparsePointInPath(currentDir))
                continue;

            DiscoveredComponentDescriptor desc = InspectComponentDirectory(
                currentDir, normWs, repoRoot, shell, sessionToolAvailability, verifiedRuntimeBinding);

            bool hasManifestOrService =
                desc.CompatibilityLevel >= ComponentCompatibilityLevel.L1StaticManifest ||
                desc.DeclaredServices.Count > 0;

            if (hasManifestOrService)
                components.Add(desc);

            if (depth >= maxDepth)
                continue;
            if (cancellationToken.IsCancellationRequested)
                break;
            if (sw.ElapsedMilliseconds >= maxElapsedMs)
            {
                hitTimeBudget = true;
                break;
            }

            try
            {
                // Phase 3.1 Sec 12: Filter ignored/hidden/reparse directories BEFORE applying the
                // bounded per-directory selection cap, and sort ONLY the bounded eligible list
                // (never sorting an unbounded directory listing or letting ignored dirs exhaust the cap).
                var eligibleSubDirs = new List<string>(Math.Min(maxSelectedSubdirsPerDir, 64));
                int examined = 0;
                foreach (string subDir in Directory.EnumerateDirectories(currentDir))
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;
                    if (sw.ElapsedMilliseconds >= maxElapsedMs)
                    {
                        hitTimeBudget = true;
                        break;
                    }

                    if (examined++ >= maxEntriesExaminedPerDir)
                        break;

                    string name = Path.GetFileName(subDir);
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.') || SkippedDirectories.Contains(name))
                        continue;

                    // Never traverse into reparse points / junctions / symlinks.
                    try
                    {
                        var di = new DirectoryInfo(subDir);
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    eligibleSubDirs.Add(subDir);
                    if (eligibleSubDirs.Count >= maxSelectedSubdirsPerDir * 2)
                        break;
                }

                eligibleSubDirs.Sort(StringComparer.OrdinalIgnoreCase);
                int toEnqueue = Math.Min(eligibleSubDirs.Count, maxSelectedSubdirsPerDir);
                for (int i = 0; i < toEnqueue; i++)
                {
                    queue.Enqueue((eligibleSubDirs[i], depth + 1));
                }
            }
            catch
            {
                // Bounded read-only traversal
            }
        }

        bool isMonorepo = components.Count > 1 ||
                          components.Any(c => c.Manifest.NpmWorkspaces.Count > 0);

        string? truncationReason = null;
        if (cancellationToken.IsCancellationRequested)
            truncationReason = "cancelled";
        else if (hitTimeBudget)
            truncationReason = "time_budget_exceeded";
        else if (hitComponentBudget)
            truncationReason = "component_budget_exceeded";
        else if (hitDirBudget)
            truncationReason = "directory_budget_exceeded";

        bool isPartial = truncationReason is not null;

        // E6: Static discovery never claims L4MultiPaneIsolated or L5VerificationOwned without live pane/verification authority.

        return new FullStackWorkspaceTopology(
            WorkspaceRoot: normWs,
            RepositoryRoot: repoRoot,
            Components: components,
            IsMonorepo: isMonorepo,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            IsPartial: isPartial,
            TruncationReason: truncationReason);
    }

    /// <summary>
    /// Resolves the most-specific owning component for a file or directory path using NFC-normalized
    /// longest-prefix matching. Fails closed (returns null) when ambiguous or outside all components;
    /// NEVER falls back to an arbitrary first component.
    /// </summary>
    public static DiscoveredComponentDescriptor? ResolveComponentForPath(
        FullStackWorkspaceTopology? topology,
        string? targetPath)
    {
        if (topology is null || topology.Components.Count == 0 || string.IsNullOrWhiteSpace(targetPath))
            return null;

        if (WorkspaceFactsCache.IsNetworkOrUncPath(targetPath) ||
            StructuredCompletionService.HasReparsePointInPath(targetPath))
        {
            return null;
        }

        string normTarget = PathNormalizer.NormalizeForCompare(targetPath);
        if (string.IsNullOrEmpty(normTarget))
            return null;

        var matches = new List<(DiscoveredComponentDescriptor Component, string NormRoot)>();
        foreach (DiscoveredComponentDescriptor comp in topology.Components)
        {
            if (string.IsNullOrWhiteSpace(comp.ComponentRoot))
                continue;
            string normRoot = PathNormalizer.NormalizeForCompare(comp.ComponentRoot);
            if (string.IsNullOrEmpty(normRoot))
                continue;

            if (normTarget.Equals(normRoot, StringComparison.OrdinalIgnoreCase) ||
                normTarget.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add((comp, normRoot));
            }
        }

        if (matches.Count == 0)
            return null;

        matches.Sort((a, b) => b.NormRoot.Length.CompareTo(a.NormRoot.Length));

        // Fail closed on equal-length ambiguous root match
        if (matches.Count > 1 && matches[0].NormRoot.Length == matches[1].NormRoot.Length)
            return null;

        return matches[0].Component;
    }

    private static string DetectNodePackageManager(string dir)
    {
        if (File.Exists(Path.Combine(dir, "pnpm-lock.yaml")) || File.Exists(Path.Combine(dir, "pnpm-workspace.yaml")))
            return "pnpm";
        if (File.Exists(Path.Combine(dir, "yarn.lock")))
            return "yarn";
        return "npm";
    }

    private static string DetectPythonPackageManager(string dir)
    {
        if (File.Exists(Path.Combine(dir, "uv.lock")))
            return "uv";
        if (File.Exists(Path.Combine(dir, "poetry.lock")))
            return "poetry";
        return "pip";
    }

    private static void InspectNodePackageMetadata(
        string pkgPath,
        string dir,
        List<string> frameworks,
        List<string> testRunners,
        ref string? declaredConstraint)
    {
        if (File.Exists(Path.Combine(dir, "tsconfig.json")))
            frameworks.Add("TypeScript");
        if (File.Exists(Path.Combine(dir, "angular.json")))
            frameworks.Add("Angular");

        try
        {
            int filesExamined = 0;
            foreach (string f in Directory.EnumerateFiles(dir))
            {
                if (filesExamined++ >= DefaultMaxFilesExaminedPerDir)
                    break;
                string fn = Path.GetFileName(f);
                if (fn.StartsWith("vite.config.", StringComparison.OrdinalIgnoreCase))
                    frameworks.Add("Vite");
                else if (fn.StartsWith("next.config.", StringComparison.OrdinalIgnoreCase))
                    frameworks.Add("Next.js");
            }
        }
        catch { }

        try
        {
            if (!ProjectManifestDiscovery.TryReadContainedManifestBytes(dir, pkgPath, MaxInspectBytes, out byte[]? bytes) || bytes is null)
                return;

            using var ms = new MemoryStream(bytes, writable: false);
            using JsonDocument doc = JsonDocument.Parse(ms);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            if (doc.RootElement.TryGetProperty("engines", out JsonElement engines) &&
                engines.ValueKind == JsonValueKind.Object &&
                engines.TryGetProperty("node", out JsonElement nodeVer) &&
                nodeVer.ValueKind == JsonValueKind.String)
            {
                declaredConstraint = nodeVer.GetString()?.Trim();
            }

            foreach (string depSection in new[] { "dependencies", "devDependencies" })
            {
                if (!doc.RootElement.TryGetProperty(depSection, out JsonElement deps) ||
                    deps.ValueKind != JsonValueKind.Object)
                    continue;

                foreach (JsonProperty dep in deps.EnumerateObject())
                {
                    string name = dep.Name.Trim().ToLowerInvariant();
                    switch (name)
                    {
                        case "react": frameworks.Add("React"); break;
                        case "vite": frameworks.Add("Vite"); break;
                        case "next": frameworks.Add("Next.js"); break;
                        case "vue": frameworks.Add("Vue"); break;
                        case "@angular/core": frameworks.Add("Angular"); break;
                        case "express": frameworks.Add("Express"); break;
                        case "fastify": frameworks.Add("Fastify"); break;
                        case "@nestjs/core": frameworks.Add("NestJS"); break;
                        case "hono": frameworks.Add("Hono"); break;
                        case "koa": frameworks.Add("Koa"); break;
                        case "vitest": testRunners.Add("vitest"); break;
                        case "jest": testRunners.Add("jest"); break;
                        case "@playwright/test": testRunners.Add("playwright"); break;
                    }
                }
            }
        }
        catch { }
    }

    private static void InspectPythonMetadata(
        string dir,
        string pyprojectPath,
        string reqPath,
        List<string> frameworks,
        List<string> testRunners,
        ref string? declaredConstraint)
    {
        if (File.Exists(pyprojectPath))
        {
            try
            {
                if (ProjectManifestDiscovery.TryReadContainedManifestText(dir, pyprojectPath, MaxInspectBytes, out string? content) && content is not null)
                {
                    using var reader = new StringReader(content);
                    int lineNum = 0;
                    while (lineNum < 512 && reader.ReadLine() is string rawLine)
                    {
                        lineNum++;
                        string line = rawLine.Trim();
                        if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                            continue;
                        string lower = line.ToLowerInvariant();

                        if (lower.StartsWith("requires-python") && line.Contains('='))
                        {
                            int eq = line.IndexOf('=');
                            string val = line[(eq + 1)..].Trim().Trim('"', '\'');
                            if (!string.IsNullOrWhiteSpace(val) && val.Length <= 48)
                                declaredConstraint ??= val;
                        }

                        if (lower.Contains("[tool.pytest"))
                            testRunners.Add("pytest");

                        CheckPythonDependencyToken(lower, frameworks, testRunners);
                    }
                }
            }
            catch { }
        }

        if (File.Exists(reqPath))
        {
            try
            {
                if (ProjectManifestDiscovery.TryReadContainedManifestText(dir, reqPath, MaxInspectBytes, out string? reqContent) && reqContent is not null)
                {
                    using var reader = new StringReader(reqContent);
                    int lineNum = 0;
                    while (lineNum < 256 && reader.ReadLine() is string rawLine)
                    {
                        lineNum++;
                        string line = rawLine.Trim().ToLowerInvariant();
                        if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith('-'))
                            continue;
                        CheckPythonDependencyToken(line, frameworks, testRunners);
                    }
                }
            }
            catch { }
        }
    }

    private static void CheckPythonDependencyToken(string lowerLine, List<string> frameworks, List<string> testRunners)
    {
        if (lowerLine.Contains("fastapi")) frameworks.Add("FastAPI");
        if (lowerLine.Contains("flask")) frameworks.Add("Flask");
        if (lowerLine.Contains("django")) frameworks.Add("Django");
        if (lowerLine.Contains("uvicorn")) frameworks.Add("Uvicorn");
        if (lowerLine.Contains("pytest")) testRunners.Add("pytest");
    }

    private static bool InspectDotnetComponentMetadata(
        string dir,
        List<string> frameworks,
        List<string> testRunners,
        ref string? declaredConstraint)
    {
        bool found = false;
        var xmlSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = MaxInspectBytes
        };

        string globalJson = Path.Combine(dir, "global.json");
        if (File.Exists(globalJson))
        {
            found = true;
            try
            {
                if (ProjectManifestDiscovery.TryReadContainedManifestBytes(dir, globalJson, MaxInspectBytes, out byte[]? bytes) && bytes is null == false)
                {
                    using var ms = new MemoryStream(bytes, writable: false);
                    using JsonDocument doc = JsonDocument.Parse(ms);
                    if (doc.RootElement.TryGetProperty("sdk", out JsonElement sdk) &&
                        sdk.ValueKind == JsonValueKind.Object &&
                        sdk.TryGetProperty("version", out JsonElement ver) &&
                        ver.ValueKind == JsonValueKind.String)
                    {
                        declaredConstraint ??= $"sdk {ver.GetString()?.Trim()}";
                    }
                }
            }
            catch { }
        }

        if (File.Exists(Path.Combine(dir, "Directory.Build.props")))
            found = true;

        try
        {
            foreach (string file in Directory.EnumerateFiles(dir)
                         .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                         .Take(16))
            {
                found = true;
                if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!ProjectManifestDiscovery.TryReadContainedManifestText(dir, file, MaxInspectBytes, out string? xmlText) || xmlText is null)
                    continue;

                try
                {
                    using var sr = new StringReader(xmlText);
                    using var reader = XmlReader.Create(sr, xmlSettings);
                    XDocument xdoc = XDocument.Load(reader);
                    string? sdkAttr = xdoc.Root?.Attribute("Sdk")?.Value;
                    if (!string.IsNullOrWhiteSpace(sdkAttr) &&
                        sdkAttr.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase))
                    {
                        frameworks.Add("ASP.NET Core");
                    }

                    string? useWpf = xdoc.Descendants("UseWPF").FirstOrDefault()?.Value?.Trim();
                    if (string.Equals(useWpf, "true", StringComparison.OrdinalIgnoreCase))
                        frameworks.Add("WPF");

                    string? tfm = xdoc.Descendants("TargetFramework").FirstOrDefault()?.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(tfm))
                        declaredConstraint ??= tfm;

                    foreach (XElement pkgRef in xdoc.Descendants("PackageReference"))
                    {
                        string? inc = pkgRef.Attribute("Include")?.Value?.ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(inc)) continue;
                        if (inc.Contains("xunit")) testRunners.Add("xunit");
                        else if (inc.Contains("nunit")) testRunners.Add("nunit");
                        else if (inc.Contains("mstest")) testRunners.Add("mstest");
                    }
                }
                catch { }
            }
        }
        catch { }

        return found;
    }

    private static void InspectDockerAndComposeStatic(string dir, List<DeclaredDevServiceSpec> services)
    {
        string dockerfile = Path.Combine(dir, "Dockerfile");
        if (File.Exists(dockerfile) && !StructuredCompletionService.IsExcludedSensitivePath(dockerfile))
        {
            var ports = new List<string>();
            try
            {
                if (ProjectManifestDiscovery.TryReadContainedManifestText(dir, dockerfile, MaxInspectBytes, out string? dfContent) && dfContent is not null)
                {
                    using var reader = new StringReader(dfContent);
                    int lineNum = 0;
                    while (lineNum < 256 && reader.ReadLine() is string rawLine)
                    {
                        lineNum++;
                        string line = rawLine.Trim();
                        if (line.StartsWith("EXPOSE ", StringComparison.OrdinalIgnoreCase))
                        {
                            string portSpec = line["EXPOSE ".Length..].Trim();
                            if (!string.IsNullOrWhiteSpace(portSpec) && portSpec.Length <= 32)
                                ports.Add(portSpec);
                        }
                    }
                }
            }
            catch { }

            services.Add(new DeclaredDevServiceSpec(
                ServiceName: Path.GetFileName(dir),
                SourceFile: "Dockerfile",
                BuildContext: ".",
                DeclaredPorts: ports));
        }

        foreach (string composeName in new[] { "compose.yaml", "compose.yml", "docker-compose.yml", "docker-compose.yaml" })
        {
            string composePath = Path.Combine(dir, composeName);
            if (!File.Exists(composePath) || StructuredCompletionService.IsExcludedSensitivePath(composePath))
                continue;

            ParseComposeServicesStatic(dir, composePath, composeName, services);
            break;
        }
    }

    private static void ParseComposeServicesStatic(string dir, string composePath, string fileName, List<DeclaredDevServiceSpec> services)
    {
        try
        {
            if (!ProjectManifestDiscovery.TryReadContainedManifestText(dir, composePath, MaxInspectBytes, out string? content) || content is null)
                return;

            bool inServices = false;
            string? currentService = null;
            string? currentBuild = null;
            List<string> currentPorts = [];
            bool inPortsBlock = false;
            bool inSensitiveBlock = false;

            void FlushService()
            {
                if (!string.IsNullOrWhiteSpace(currentService))
                {
                    services.Add(new DeclaredDevServiceSpec(
                        ServiceName: currentService,
                        SourceFile: fileName,
                        BuildContext: currentBuild,
                        DeclaredPorts: currentPorts.ToList()));
                }
                currentService = null;
                currentBuild = null;
                currentPorts = [];
                inPortsBlock = false;
                inSensitiveBlock = false;
            }

            using var reader = new StringReader(content);
            int lineNum = 0;
            while (lineNum < 512 && reader.ReadLine() is string rawLine)
            {
                lineNum++;
                if (string.IsNullOrWhiteSpace(rawLine))
                    continue;
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith('#'))
                    continue;

                int indent = 0;
                while (indent < rawLine.Length && rawLine[indent] == ' ')
                    indent++;

                if (indent == 0)
                {
                    FlushService();
                    inServices = trimmed.Equals("services:", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inServices)
                    continue;

                if (indent == 2 && trimmed.EndsWith(':'))
                {
                    FlushService();
                    string svcName = trimmed[..^1].Trim().Trim('"', '\'');
                    if (!string.IsNullOrWhiteSpace(svcName) && !svcName.Any(char.IsControl))
                        currentService = svcName;
                    continue;
                }

                if (currentService is null)
                    continue;

                if (indent == 4)
                {
                    inPortsBlock = trimmed.Equals("ports:", StringComparison.OrdinalIgnoreCase);
                    // Strictly skip environment/env_file/secrets blocks so no secret values are ever read!
                    inSensitiveBlock = trimmed.StartsWith("environment:", StringComparison.OrdinalIgnoreCase) ||
                                       trimmed.StartsWith("env_file:", StringComparison.OrdinalIgnoreCase) ||
                                       trimmed.StartsWith("secrets:", StringComparison.OrdinalIgnoreCase);

                    if (!inSensitiveBlock && trimmed.StartsWith("build:", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = trimmed["build:".Length..].Trim().Trim('"', '\'');
                        if (!string.IsNullOrWhiteSpace(val))
                            currentBuild = val;
                    }
                    continue;
                }

                if (inSensitiveBlock)
                    continue;

                if (indent >= 6 && trimmed.StartsWith("context:", StringComparison.OrdinalIgnoreCase))
                {
                    string ctx = trimmed["context:".Length..].Trim().Trim('"', '\'');
                    if (!string.IsNullOrWhiteSpace(ctx))
                        currentBuild = ctx;
                }
                else if (inPortsBlock && indent >= 6 && trimmed.StartsWith('-'))
                {
                    string port = trimmed[1..].Trim().Trim('"', '\'');
                    if (!string.IsNullOrWhiteSpace(port) && port.Length <= 32 && !port.Any(char.IsControl))
                        currentPorts.Add(port);
                }
            }

            FlushService();
        }
        catch { }
    }

    private static ComponentRuntimeRequirement? BuildRuntimeRequirement(
        string primaryEcosystem,
        string? declaredConstraint,
        string? packageManager,
        bool hasUlvo,
        IReadOnlyDictionary<string, ProviderAvailabilityState>? sessionToolAvailability,
        SessionRuntimeBinding? verifiedRuntimeBinding)
    {
        if (primaryEcosystem == "generic")
            return null;

        string toolKey = primaryEcosystem switch
        {
            "node" => "node",
            "python" => "python",
            "dotnet" => "dotnet",
            "cargo" => "cargo",
            "go" => "go",
            "docker" => "docker",
            _ => primaryEcosystem
        };

        RuntimeBindingVerificationState state = RuntimeBindingVerificationState.UnknownOrUnavailable;
        string detail;

        if (verifiedRuntimeBinding is { IsUlvoBound: true, State: RuntimeResolutionState.Resolved } &&
            primaryEcosystem == "python")
        {
            state = RuntimeBindingVerificationState.UlvoManaged;
            detail = "Verified active ULVO runtime binding from ULVO authority.";
        }
        else if (hasUlvo && primaryEcosystem == "python")
        {
            state = RuntimeBindingVerificationState.UlvoConfigDeclared;
            detail = "ULVO manifest (.ulvo/manifest.toml) declared statically; awaiting verified ULVO runtime binding.";
        }
        else if (sessionToolAvailability is not null &&
                 sessionToolAvailability.TryGetValue(toolKey, out ProviderAvailabilityState avail))
        {
            state = avail switch
            {
                ProviderAvailabilityState.ResolvableInSession => RuntimeBindingVerificationState.SessionResolvable,
                ProviderAvailabilityState.DiscoveredOnDisk => RuntimeBindingVerificationState.InstalledOnDisk,
                _ => !string.IsNullOrWhiteSpace(declaredConstraint)
                    ? RuntimeBindingVerificationState.DeclaredRequirement
                    : RuntimeBindingVerificationState.UnknownOrUnavailable
            };
            detail = $"Session tool '{toolKey}' availability: {avail}.";
        }
        else if (!string.IsNullOrWhiteSpace(declaredConstraint))
        {
            state = RuntimeBindingVerificationState.DeclaredRequirement;
            detail = $"Declared in manifest ({declaredConstraint}); session availability not yet verified.";
        }
        else
        {
            detail = $"Ecosystem '{primaryEcosystem}' detected statically; runtime not verified in session.";
        }

        return new ComponentRuntimeRequirement(
            RuntimeId: toolKey,
            DeclaredConstraint: declaredConstraint,
            PackageManager: packageManager,
            VerificationState: state,
            ProvenanceDetail: detail);
    }

    private static ComponentCompatibilityLevel ComputeCompatibilityLevel(
        string primaryEcosystem,
        ProjectManifestSnapshot manifest,
        IReadOnlyList<string> frameworks,
        IReadOnlyList<DeclaredDevServiceSpec> declaredServices,
        ComponentRuntimeRequirement? runtimeReq)
    {
        if (primaryEcosystem == "generic" && manifest.DetectedEcosystems.Count == 0 && declaredServices.Count == 0)
            return ComponentCompatibilityLevel.L0Generic;

        bool hasFrameworkOrScripts = frameworks.Count > 0 || manifest.Capabilities.Count > 0 || declaredServices.Count > 0;
        if (!hasFrameworkOrScripts)
            return ComponentCompatibilityLevel.L1StaticManifest;

        if (runtimeReq is not null &&
            runtimeReq.VerificationState is RuntimeBindingVerificationState.SessionResolvable
                or RuntimeBindingVerificationState.VersionVerified
                or RuntimeBindingVerificationState.UlvoManaged)
            return ComponentCompatibilityLevel.L3RuntimeBound;

        return ComponentCompatibilityLevel.L2RoleAndFramework;
    }

    /// <summary>
    /// E6: Product-facing plain-language label for UI surfaces (never exposes internal L0-L5 codes).
    /// </summary>
    public static string GetUserFriendlyStatusLabel(ComponentCompatibilityLevel level) => level switch
    {
        ComponentCompatibilityLevel.L1StaticManifest => "Project detected",
        ComponentCompatibilityLevel.L2RoleAndFramework => "Framework detected",
        ComponentCompatibilityLevel.L3RuntimeBound => "Runtime ready",
        ComponentCompatibilityLevel.L4MultiPaneIsolated => "Workspace active",
        ComponentCompatibilityLevel.L5VerificationOwned => "Verification ready",
        _ => "Folder"
    };

    private static string BuildShortBadgeLabel(ComponentRoleKind role, string ecosystem)
    {
        string ecoLabel = ecosystem switch
        {
            "node" => "Node.js",
            "python" => "Python",
            "dotnet" => ".NET",
            "docker" => "Docker",
            "cargo" => "Rust",
            "go" => "Go",
            "maven" or "gradle" => "Java",
            "cmake" => "C/C++",
            _ => "Workspace"
        };

        string roleLabel = role switch
        {
            ComponentRoleKind.Frontend => "Frontend",
            ComponentRoleKind.Backend => "Backend",
            ComponentRoleKind.Api => "API",
            ComponentRoleKind.FullStack => "Full-Stack",
            ComponentRoleKind.Infrastructure => "Infra",
            ComponentRoleKind.Library => "Package",
            ComponentRoleKind.Cli => "CLI",
            _ => "Component"
        };

        return $"{roleLabel} · {ecoLabel}";
    }

    private static string BuildProvenanceSummary(
        string componentId,
        ComponentRoleKind role,
        string ecosystem,
        IReadOnlyList<string> frameworks,
        ComponentRuntimeRequirement? runtime,
        IReadOnlyList<DeclaredDevServiceSpec> services,
        ComponentCompatibilityLevel level)
    {
        string fw = frameworks.Count > 0 ? string.Join(", ", frameworks) : "none";
        string rt = runtime is not null ? $"{runtime.RuntimeId} ({runtime.VerificationState})" : "unverified";
        string svc = services.Count > 0 ? $"{services.Count} declared (static, unverified)" : "none";
        return $"Component={componentId}; Role={role}; Ecosystem={ecosystem}; Frameworks={fw}; Runtime={rt}; DevServices={svc}; Level={level}";
    }

    private static string ComputeComponentId(string componentRoot, string? baseRoot)
    {
        if (!string.IsNullOrWhiteSpace(baseRoot))
        {
            string normComp = PathNormalizer.NormalizeForCompare(componentRoot);
            string normBase = PathNormalizer.NormalizeForCompare(baseRoot);
            if (normComp.Equals(normBase, StringComparison.OrdinalIgnoreCase))
                return "root";
            if (normComp.StartsWith(normBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                string rel = normComp[(normBase.Length + 1)..].Replace('\\', '/');
                if (!string.IsNullOrWhiteSpace(rel))
                    return rel;
            }
        }
        return Path.GetFileName(componentRoot);
    }

    private static readonly string[] SupportedUnregisteredManifestNames =
    [
        "package.json",
        "pyproject.toml",
        "requirements.txt",
        "Cargo.toml",
        "go.mod",
        "pom.xml",
        "build.gradle",
        "build.gradle.kts",
        "CMakeLists.txt"
    ];

    /// <summary>
    /// Phase 3.1 Sec 11: Bounded, zero-subprocess, reparse-point-safe background root discovery for
    /// unregistered repositories. Never registers projects in WSCTL, never implies runtime/UTAVO identity,
    /// never scans external gitdir targets, and rejects symlink/junction boundary escapes.
    /// </summary>
    internal static string? TryResolveVerifiedUnregisteredDiscoveryRoot(
        string? startDir,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(startDir) ||
            WorkspaceFactsCache.IsNetworkOrUncPath(startDir) ||
            !Directory.Exists(startDir) ||
            StructuredCompletionService.HasReparsePointInPath(startDir))
        {
            return null;
        }

        try
        {
            string? cur = Path.GetFullPath(startDir);
            string? nearestManifestAncestor = null;

            for (int depth = 0; depth < 8 && !string.IsNullOrWhiteSpace(cur); depth++)
            {
                if (cancellationToken.IsCancellationRequested)
                    return null;

                if (WorkspaceFactsCache.IsNetworkOrUncPath(cur) ||
                    !Directory.Exists(cur) ||
                    StructuredCompletionService.HasReparsePointInPath(cur))
                {
                    break;
                }

                // Do not treat a bare volume root (e.g. C:\) as an unregistered repository root.
                string? parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrWhiteSpace(parent))
                    break;

                string dotGit = Path.Combine(cur, ".git");
                if (IsVerifiedLocalGitMarker(dotGit, cur))
                    return PathNormalizer.NormalizeDisplayPath(cur);

                if (nearestManifestAncestor is null && depth < 4 && HasNonReparseSupportedManifest(cur))
                    nearestManifestAncestor = PathNormalizer.NormalizeDisplayPath(cur);

                cur = parent;
            }

            return nearestManifestAncestor;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsVerifiedLocalGitMarker(string dotGitPath, string worktreeRoot)
    {
        try
        {
            if (Directory.Exists(dotGitPath))
            {
                FileAttributes attrs = File.GetAttributes(dotGitPath);
                return (attrs & FileAttributes.ReparsePoint) == 0;
            }

            if (File.Exists(dotGitPath))
            {
                var fi = new FileInfo(dotGitPath);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.Length <= 0 || fi.Length > 4096)
                    return false;

                string? firstLine = File.ReadLines(dotGitPath).FirstOrDefault()?.Trim();
                if (string.IsNullOrWhiteSpace(firstLine) ||
                    !firstLine.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                string rawTarget = firstLine["gitdir:".Length..].Trim();
                if (string.IsNullOrWhiteSpace(rawTarget))
                    return false;

                string resolvedTarget = Path.IsPathRooted(rawTarget)
                    ? Path.GetFullPath(rawTarget)
                    : Path.GetFullPath(Path.Combine(worktreeRoot, rawTarget));

                // Validate that the gitdir pointer references an existing local directory without
                // ever using that external gitdir target as a workspace scan root.
                return !WorkspaceFactsCache.IsNetworkOrUncPath(resolvedTarget) &&
                       Directory.Exists(resolvedTarget);
            }
        }
        catch { }
        return false;
    }

    private static bool HasNonReparseSupportedManifest(string dir)
    {
        try
        {
            foreach (string name in SupportedUnregisteredManifestNames)
            {
                string path = Path.Combine(dir, name);
                if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                    return true;
            }

            foreach (string pattern in new[] { "*.csproj", "*.sln", "*.slnx" })
            {
                foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static string? FindNearestGitRoot(string startDir)
    {
        try
        {
            string? cur = Path.GetFullPath(startDir);
            for (int i = 0; i < 8 && !string.IsNullOrWhiteSpace(cur); i++)
            {
                string dotGit = Path.Combine(cur, ".git");
                if (IsVerifiedLocalGitMarker(dotGit, cur))
                    return PathNormalizer.NormalizeDisplayPath(cur);
                cur = Path.GetDirectoryName(cur);
            }
        }
        catch { }
        return null;
    }
}
