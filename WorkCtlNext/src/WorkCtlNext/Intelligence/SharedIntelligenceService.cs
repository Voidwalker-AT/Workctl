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
    RuntimeResolutionState RuntimeState = RuntimeResolutionState.Unknown);

public sealed record ProjectIntelligenceSummary(
    string ProjectId,
    string ProjectRoot,
    IReadOnlyList<string> DetectedRuntimes,
    IReadOnlyList<string> SuggestedNextCommands,
    bool HasUlvoManifest,
    bool HasGitRepo,
    CommandKnowledgeProvenance Provenance);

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

        // Determine runtime binding state explicitly without ever mislabeling PATH Python as verified ULVO-bound.
        bool projectHasUlvo = !string.IsNullOrWhiteSpace(owner?.FullPath) &&
                              !WorkspaceFactsCache.IsNetworkOrUncPath(owner.FullPath) &&
                              File.Exists(Path.Combine(owner.FullPath, ".ulvo", "manifest.toml"));
        bool isUlvoBound = (runtimeBinding?.IsUlvoBound == true && runtimeBinding.State == RuntimeResolutionState.Resolved) ||
                           (runtimeBinding is null && projectHasUlvo);

        if (ext == ".py")
        {
            if (runtimeBinding?.State == RuntimeResolutionState.Unavailable)
            {
                return new FileIntelligenceAdvice(
                    filePath, "Python Script", owner?.Id, "ulvo:python (unavailable)", "ulvo inspect . --json",
                    CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.VerifiedCliProbe, false,
                    "Bound Python runtime is currently unavailable. Inspect ULVO runtime status before running.",
                    RuntimeResolutionState.Unavailable);
            }

            if (isUlvoBound)
            {
                return new FileIntelligenceAdvice(
                    filePath, "Python Script", owner?.Id, "ulvo:python", $"ulvo run . -- python {quotedPath}",
                    CommandRiskLevel.Interactive, CommandKnowledgeProvenance.WorkspaceManifest, false,
                    "Python source file in ULVO-bound project. Run through ULVO's bound interpreter (not raw PATH Python).",
                    RuntimeResolutionState.Resolved);
            }

            return new FileIntelligenceAdvice(
                filePath, "Python Script", owner?.Id, "python (unverified)", $"python {quotedPath}",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.Inferred, false,
                "Python source file (no verified ULVO binding detected; verify runtime with 'ulvo inspect .' rather than assuming ULVO-bound PATH Python).",
                RuntimeResolutionState.Inferred);
        }

        return ext switch
        {
            ".cs" or ".csproj" or ".sln" => new FileIntelligenceAdvice(
                filePath, ".NET Source/Project", owner?.Id, "dotnet", "dotnet build -c Release",
                CommandRiskLevel.Mutating, CommandKnowledgeProvenance.BuiltInContract, false,
                ".NET project artifact. Use dotnet build or dotnet test from the project root.",
                RuntimeResolutionState.Inferred),
            ".js" or ".mjs" or ".cjs" => new FileIntelligenceAdvice(
                filePath, "JavaScript Module", owner?.Id, "node", $"node {quotedPath}",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.BuiltInContract, false,
                "Node.js JavaScript file.",
                RuntimeResolutionState.Inferred),
            ".ps1" => new FileIntelligenceAdvice(
                filePath, "PowerShell Script", owner?.Id, "pwsh", $"pwsh -NoProfile -File {quotedPath}",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.BuiltInContract, false,
                "PowerShell script. Inspect before running.",
                RuntimeResolutionState.Inferred),
            ".md" or ".txt" or ".json" or ".toml" or ".yaml" or ".yml" or ".log" => new FileIntelligenceAdvice(
                filePath, "Text/Config/Evidence", owner?.Id, null, $"nvim -R {quotedPath}",
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, false,
                "Read-only inspectable text or configuration file.",
                RuntimeResolutionState.Unknown),
            _ => new FileIntelligenceAdvice(
                filePath, string.IsNullOrEmpty(ext) ? "File" : $"{ext} File", owner?.Id, null, null,
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, false,
                "Inspect metadata or open in editor/preview.",
                RuntimeResolutionState.Unknown)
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

        return new ProjectIntelligenceSummary(
            ProjectId: projectId,
            ProjectRoot: projectRoot,
            DetectedRuntimes: runtimes,
            SuggestedNextCommands: commands.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            HasUlvoManifest: hasUlvo,
            HasGitRepo: hasGit,
            Provenance: CommandKnowledgeProvenance.WorkspaceManifest);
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
