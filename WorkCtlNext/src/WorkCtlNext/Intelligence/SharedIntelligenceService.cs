using WorkCtlNext.Assistant;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Intelligence;

public sealed record FileIntelligenceAdvice(
    string FilePath,
    string FileKind,
    string? OwningProjectId,
    string? RuntimeHint,
    string? SuggestedRunCommand,
    CommandRiskLevel Risk,
    CommandKnowledgeProvenance Provenance,
    bool PrivacyExcluded,
    string Summary,
    RuntimeResolutionState RuntimeState = RuntimeResolutionState.Unknown,
    DiscoveredComponentDescriptor? ActiveComponent = null,
    string? ComponentBadgeLabel = null);

public sealed record ProjectIntelligenceSummary(
    string ProjectId,
    string ProjectRoot,
    IReadOnlyList<string> DetectedRuntimes,
    IReadOnlyList<string> SuggestedNextCommands,
    bool HasUlvoManifest,
    bool HasGitRepo,
    CommandKnowledgeProvenance Provenance,
    FullStackWorkspaceTopology? Topology = null);

public sealed record VerificationIntelligenceAdvice(
    string ProjectId,
    string? RunId,
    string? PlanId,
    IReadOnlyList<string> NextActions,
    string Explanation,
    CommandKnowledgeProvenance Provenance);

/// <summary>
/// Shared cross-module intelligence vertical slices consuming the exact same CommandKnowledgeCatalog,
/// StructuredCompletionService, and privacy boundaries across Files, Projects, Verification, Assistant,
/// and Command Palette. Never invents locations, never leaks cross-project state, and never auto-executes.
/// </summary>
public sealed class SharedIntelligenceService
{
    private readonly StructuredCompletionService _completion;

    public SharedIntelligenceService(StructuredCompletionService completion)
    {
        _completion = completion ?? throw new ArgumentNullException(nameof(completion));
    }

    /// <summary>
    /// Shared deterministic command outcome classification and grounded recovery advisor (R7.3B).
    /// Consumed by Terminal, Editor, Files, Projects, Verification, Preview, Assistant, and Command Palette.
    /// </summary>
    public CommandOutcomeAssessment AssessCommandOutcome(CommandOutcomeClassificationInput input)
        => CommandOutcomeIntelligence.Assess(input);

    /// <summary>
    /// Phase 4A Stage A3: Read-only projection of observed development services vs static declared hints.
    /// Strictly distinguishes observed listening TCP endpoints from static declarations and never claims HTTP readiness.
    /// </summary>
    public IReadOnlyList<string> BuildDevelopmentServiceDiagnosticsSummary(SessionDevelopmentServiceSnapshot? snapshot)
    {
        if (snapshot is null)
            return Array.Empty<string>();

        var lines = new List<string>(8);
        foreach (ObservedDevelopmentService svc in snapshot.Services)
        {
            lines.Add($"Observed service: {svc.StatusSummary}");
        }
        foreach (DeclaredServiceEndpointHint hint in snapshot.DeclaredHints.Take(4))
        {
            string portLabel = hint.DeclaredPort is int p ? $":{p}" : string.Empty;
            lines.Add($"Declared static hint ({hint.SourceFile}): {hint.ServiceName}{portLabel} (not live verified)");
        }
        return lines;
    }

    /// <summary>
    /// Phase 4B Stage B5: Structured, redacted, read-only service facts for Unified Command Guide,
    /// Command Palette, contextual component badge, Assistant evidence, Verification, and Preview.
    /// Never exposes raw command lines, environment variables, or secrets, and never triggers model inference.
    /// </summary>
    public IReadOnlyList<string> BuildServiceAwareContextFacts(SessionDevelopmentServiceSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.ObservationUnavailable)
            return Array.Empty<string>();

        DevelopmentServiceSurfaceModel surface = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(snapshot);
        var facts = new List<string>(8);
        foreach (DevelopmentServiceCardViewModel svc in surface.LiveServices.Take(6))
        {
            facts.Add($"DevService [{svc.LifecycleBadgeText}] {svc.DisplayName} ({svc.ComponentName}, {svc.RuntimeLabel}) -> {svc.ObservedEndpointLabel} [ownership={svc.OwnershipConfidence}]");
        }
        foreach (DevelopmentServiceCardViewModel hint in surface.DeclaredHints.Take(4))
        {
            facts.Add($"DeclaredService [StaticOnly] {hint.DisplayName} ({hint.ComponentName}, {hint.RuntimeLabel}) -> {hint.ObservedEndpointLabel}");
        }
        return facts;
    }

    public FileIntelligenceAdvice InspectFileAdvice(
        string filePath,
        IReadOnlyList<ProjectSummary>? knownProjects = null,
        CompletionShellKind shell = CompletionShellKind.PowerShell7,
        SessionRuntimeBinding? runtimeBinding = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new FileIntelligenceAdvice(
                "", "Unknown", null, null, null,
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.Inferred, false,
                "No file selected.", RuntimeResolutionState.Unknown);
        }

        if (StructuredCompletionService.IsExcludedSensitivePath(filePath))
        {
            return new FileIntelligenceAdvice(
                filePath, "Sensitive/Excluded", null, null, null,
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, true,
                "Excluded by privacy policy (secrets/credentials/keys are never inspected or run automatically).",
                RuntimeResolutionState.Unknown);
        }

        ProjectSummary? owner = WorkstationContextBuilder.ResolveOwningProject(filePath, knownProjects);
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        string quotedPath = StructuredCompletionService.QuoteArgumentForShell(filePath, shell);

        // Resolve component context cleanly (longest-prefix inside owning project topology, or direct file directory).
        DiscoveredComponentDescriptor? activeComponent = null;
        if (!string.IsNullOrWhiteSpace(owner?.FullPath) && !WorkspaceFactsCache.IsNetworkOrUncPath(owner.FullPath))
        {
            FullStackWorkspaceTopology topo = FullStackComponentDiscovery.DiscoverWorkspaceComponents(owner.FullPath, shell: shell);
            activeComponent = FullStackComponentDiscovery.ResolveComponentForPath(topo, filePath);
        }
        if (activeComponent is null)
        {
            string? fileDir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(fileDir) && Directory.Exists(fileDir) && !WorkspaceFactsCache.IsNetworkOrUncPath(fileDir))
                activeComponent = FullStackComponentDiscovery.InspectComponentDirectory(fileDir, workspaceRoot: owner?.FullPath, shell: shell);
        }
        string? badge = activeComponent is { CompatibilityLevel: >= ComponentCompatibilityLevel.L1StaticManifest }
            ? activeComponent.ShortBadgeLabel
            : null;

        // E4: Explicitly distinguish verified active ULVO runtime binding from static .ulvo/manifest.toml presence.
        string? effectiveUlvoRoot = activeComponent?.ComponentRoot ?? owner?.FullPath;
        bool projectHasUlvoConfig = !string.IsNullOrWhiteSpace(effectiveUlvoRoot) &&
                                    !WorkspaceFactsCache.IsNetworkOrUncPath(effectiveUlvoRoot) &&
                                    File.Exists(Path.Combine(effectiveUlvoRoot, ".ulvo", "manifest.toml"));
        bool isUlvoVerifiedBound = runtimeBinding?.IsUlvoBound == true &&
                                   runtimeBinding.State == RuntimeResolutionState.Resolved;

        if (ext == ".py")
        {
            if (runtimeBinding?.State == RuntimeResolutionState.Unavailable)
            {
                return new FileIntelligenceAdvice(
                    filePath, "Python Script", owner?.Id, "ulvo:python (unavailable)", "ulvo inspect . --json",
                    CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.VerifiedCliProbe, false,
                    "Bound Python runtime is currently unavailable. Inspect ULVO runtime status before running.",
                    RuntimeResolutionState.Unavailable, activeComponent, badge);
            }

            if (isUlvoVerifiedBound)
            {
                return new FileIntelligenceAdvice(
                    filePath, "Python Script", owner?.Id, "ulvo:python", $"ulvo run . -- python {quotedPath}",
                    CommandRiskLevel.Interactive, CommandKnowledgeProvenance.VerifiedCliProbe, false,
                    "Python source file in verified ULVO-bound project. Run through ULVO's bound interpreter (not raw PATH Python).",
                    RuntimeResolutionState.Resolved, activeComponent, badge);
            }

            if (projectHasUlvoConfig)
            {
                return new FileIntelligenceAdvice(
                    filePath, "Python Script", owner?.Id, "ulvo:python (declared)", $"ulvo run . -- python {quotedPath}",
                    CommandRiskLevel.Interactive, CommandKnowledgeProvenance.WorkspaceManifest, false,
                    "ULVO configuration (.ulvo/manifest.toml) detected statically; verify active binding with 'ulvo inspect .' or run via ULVO.",
                    RuntimeResolutionState.Inferred, activeComponent, badge);
            }

            return new FileIntelligenceAdvice(
                filePath, "Python Script", owner?.Id, "python (unverified)", $"python {quotedPath}",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.Inferred, false,
                "Python source file (no verified ULVO binding detected; verify runtime with 'ulvo inspect .' rather than assuming ULVO-bound PATH Python).",
                RuntimeResolutionState.Inferred, activeComponent, badge);
        }

        string fileNameOnly = Path.GetFileName(filePath);
        if (fileNameOnly.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) ||
            fileNameOnly.Equals("compose.yaml", StringComparison.OrdinalIgnoreCase) ||
            fileNameOnly.Equals("compose.yml", StringComparison.OrdinalIgnoreCase) ||
            fileNameOnly.Equals("docker-compose.yml", StringComparison.OrdinalIgnoreCase) ||
            fileNameOnly.Equals("docker-compose.yaml", StringComparison.OrdinalIgnoreCase))
        {
            return new FileIntelligenceAdvice(
                filePath, "Container/Compose Manifest", owner?.Id, "docker (declared static)", $"nvim -R {quotedPath}",
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.WorkspaceManifest, false,
                "Static container/service declaration (ports are declared only, not live verified endpoints; containers are never auto-run).",
                RuntimeResolutionState.Unknown, activeComponent, badge);
        }

        return ext switch
        {
            ".cs" or ".csproj" or ".sln" or ".slnx" => new FileIntelligenceAdvice(
                filePath, ".NET Source/Project", owner?.Id, "dotnet", "dotnet build -c Release",
                CommandRiskLevel.Mutating, CommandKnowledgeProvenance.BuiltInContract, false,
                ".NET project artifact. Use dotnet build or dotnet test from the project root.",
                RuntimeResolutionState.Inferred, activeComponent, badge),
            ".ts" or ".tsx" or ".jsx" => new FileIntelligenceAdvice(
                filePath, "TypeScript/UI Component", owner?.Id, activeComponent?.PrimaryRuntime?.PackageManager ?? "npm",
                activeComponent?.Manifest.Capabilities.FirstOrDefault(c => c.ActionName is "dev" or "build" or "test")?.FullCommandTemplate ?? "npm run build",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.WorkspaceManifest, false,
                "Frontend/TypeScript module scoped to its active component manifest.",
                RuntimeResolutionState.Inferred, activeComponent, badge),
            ".js" or ".mjs" or ".cjs" => new FileIntelligenceAdvice(
                filePath, "JavaScript Module", owner?.Id, "node", $"node {quotedPath}",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.BuiltInContract, false,
                "Node.js JavaScript file.",
                RuntimeResolutionState.Inferred, activeComponent, badge),
            ".ps1" => new FileIntelligenceAdvice(
                filePath, "PowerShell Script", owner?.Id, "pwsh", $"pwsh -NoProfile -File {quotedPath}",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.BuiltInContract, false,
                "PowerShell script. Inspect before running.",
                RuntimeResolutionState.Inferred, activeComponent, badge),
            ".md" or ".txt" or ".json" or ".toml" or ".yaml" or ".yml" or ".log" => new FileIntelligenceAdvice(
                filePath, "Text/Config/Evidence", owner?.Id, null, $"nvim -R {quotedPath}",
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, false,
                "Read-only inspectable text or configuration file.",
                RuntimeResolutionState.Unknown, activeComponent, badge),
            _ => new FileIntelligenceAdvice(
                filePath, string.IsNullOrEmpty(ext) ? "File" : $"{ext} File", owner?.Id, null, null,
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, false,
                "Inspect metadata or open in editor/preview.",
                RuntimeResolutionState.Unknown, activeComponent, badge)
        };
    }

    public ProjectIntelligenceSummary InspectProjectAdvice(string projectId, string projectRoot, string? utavoProjectId = null)
    {
        var runtimes = new List<string>();
        var commands = new List<string>();
        SessionWorkspaceFacts facts = WorkspaceFactsCache.ScanDirectoryBounded(projectRoot);
        bool hasUlvo = facts.HasUlvoManifest;
        bool hasGit = facts.HasGitRepo;

        if (hasUlvo)
        {
            runtimes.Add("ulvo");
            commands.Add("ulvo inspect . --json");
        }
        if (facts.HasDotnetProject)
        {
            runtimes.Add("dotnet");
            commands.Add("dotnet build -c Release");
            commands.Add("dotnet test -c Release");
        }
        if (facts.HasPythonProject)
        {
            runtimes.Add(hasUlvo ? "ulvo:python" : "python");
            commands.Add(hasUlvo ? "ulvo run . -- python -m pytest" : "python -m pytest");
        }
        if (facts.HasNodeProject)
        {
            runtimes.Add("node");
            commands.Add("npm test");
        }
        if (hasGit)
        {
            commands.Add("git status -sb");
        }

        // Only emit utavo verify plan when an explicit UTAVO project ID is provided (never assume WSCTL ID == UTAVO ID).
        string? effectiveUtavoId = !string.IsNullOrWhiteSpace(utavoProjectId) ? utavoProjectId : null;
        if (!string.IsNullOrWhiteSpace(effectiveUtavoId))
        {
            commands.Add($"utavo verify plan {effectiveUtavoId} --json");
        }
        else if (!string.IsNullOrWhiteSpace(projectRoot) && !WorkspaceFactsCache.IsNetworkOrUncPath(projectRoot))
        {
            commands.Add("utavo inspect . --json");
        }

        FullStackWorkspaceTopology topology = FullStackComponentDiscovery.DiscoverWorkspaceComponents(projectRoot);
        foreach (DiscoveredComponentDescriptor comp in topology.Components)
        {
            if (comp.PrimaryRuntime is not null && !string.IsNullOrWhiteSpace(comp.PrimaryRuntime.RuntimeId))
                runtimes.Add(comp.PrimaryRuntime.RuntimeId);
        }

        return new ProjectIntelligenceSummary(
            ProjectId: projectId,
            ProjectRoot: projectRoot,
            DetectedRuntimes: runtimes.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            SuggestedNextCommands: commands.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            HasUlvoManifest: hasUlvo,
            HasGitRepo: hasGit,
            Provenance: CommandKnowledgeProvenance.WorkspaceManifest,
            Topology: topology);
    }

    public VerificationIntelligenceAdvice InspectVerificationNextActions(
        string projectId,
        string? planId,
        string? runId,
        bool hasFailures,
        bool hasVerifiedEvidencePath)
    {
        var actions = new List<string>();
        if (string.IsNullOrWhiteSpace(planId))
        {
            actions.Add($"utavo verify plan {projectId} --json");
            return new VerificationIntelligenceAdvice(
                projectId, runId, planId, actions,
                "No approved verification plan is bound yet. Plan verification first before running.",
                CommandKnowledgeProvenance.BuiltInContract);
        }

        if (string.IsNullOrWhiteSpace(runId))
        {
            actions.Add($"utavo verify run {projectId} --approve --plan-id {planId} --json");
            actions.Add($"utavo verify list --project-id {projectId} --json");
            return new VerificationIntelligenceAdvice(
                projectId, runId, planId, actions,
                $"Approved plan '{planId}' is ready for explicit execution on project '{projectId}'.",
                CommandKnowledgeProvenance.BuiltInContract);
        }

        if (hasFailures)
        {
            if (hasVerifiedEvidencePath)
                actions.Add($"Inspect verified failure evidence for run {runId}");
            actions.Add($"utavo verify list --project-id {projectId} --json");
            return new VerificationIntelligenceAdvice(
                projectId, runId, planId, actions,
                hasVerifiedEvidencePath
                    ? $"Run '{runId}' reported failures with verified evidence on project '{projectId}'."
                    : $"Run '{runId}' reported failures on project '{projectId}', but run-scoped evidence is unavailable (no unrelated log substituted).",
                CommandKnowledgeProvenance.BuiltInContract);
        }

        actions.Add($"utavo verify list --project-id {projectId} --json");
        return new VerificationIntelligenceAdvice(
            projectId, runId, planId, actions,
            $"Run '{runId}' completed for project '{projectId}'.",
            CommandKnowledgeProvenance.BuiltInContract);
    }

    public StructuredCompletionResult SearchCommandPalette(
        string query,
        string? terminalCwd,
        string? activeProjectId,
        IReadOnlyList<ProjectSummary>? knownProjects = null,
        IReadOnlyDictionary<string, CommandToolSpec>? runtimeOverrides = null,
        int maxItems = 12)
    {
        return _completion.Complete(new StructuredCompletionRequest(
            CommandBuffer: query ?? string.Empty,
            CursorPosition: (query ?? string.Empty).Length,
            Shell: CompletionShellKind.WorkCtlTui,
            TerminalCwd: terminalCwd,
            ActiveProjectId: activeProjectId,
            Mode: CompletionSurfaceMode.CommandPalette,
            MaxItems: maxItems,
            KnownProjects: knownProjects,
            RuntimeToolOverrides: runtimeOverrides));
    }

    public IReadOnlyList<CommandToolSpec> QueryAssistantCommandKnowledge(string query, int limit = 8)
        => CommandKnowledgeCatalog.Search(query).Take(Math.Clamp(limit, 1, 20)).ToList();
}
