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
    string Summary);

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

    public FileIntelligenceAdvice InspectFileAdvice(
        string filePath,
        IReadOnlyList<ProjectSummary>? knownProjects = null,
        CompletionShellKind shell = CompletionShellKind.PowerShell7)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new FileIntelligenceAdvice(
                "", "Unknown", null, null, null,
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.Inferred, false,
                "No file selected.");
        }

        if (StructuredCompletionService.IsExcludedSensitivePath(filePath))
        {
            return new FileIntelligenceAdvice(
                filePath, "Sensitive/Excluded", null, null, null,
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, true,
                "Excluded by privacy policy (secrets/credentials/keys are never inspected or run automatically).");
        }

        ProjectSummary? owner = WorkstationContextBuilder.ResolveOwningProject(filePath, knownProjects);
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        string quotedPath = StructuredCompletionService.QuoteArgumentForShell(filePath, shell);

        return ext switch
        {
            ".py" => new FileIntelligenceAdvice(
                filePath, "Python Script", owner?.Id, "python", $"python {quotedPath}",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.BuiltInContract, false,
                "Python source file. Run with the active or ULVO-bound Python interpreter."),
            ".cs" or ".csproj" or ".sln" => new FileIntelligenceAdvice(
                filePath, ".NET Source/Project", owner?.Id, "dotnet", "dotnet build -c Release",
                CommandRiskLevel.Mutating, CommandKnowledgeProvenance.BuiltInContract, false,
                ".NET project artifact. Use dotnet build or dotnet test from the project root."),
            ".js" or ".mjs" or ".cjs" => new FileIntelligenceAdvice(
                filePath, "JavaScript Module", owner?.Id, "node", $"node {quotedPath}",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.BuiltInContract, false,
                "Node.js JavaScript file."),
            ".ps1" => new FileIntelligenceAdvice(
                filePath, "PowerShell Script", owner?.Id, "pwsh", $"pwsh -NoProfile -File {quotedPath}",
                CommandRiskLevel.Interactive, CommandKnowledgeProvenance.BuiltInContract, false,
                "PowerShell script. Inspect before running."),
            ".md" or ".txt" or ".json" or ".toml" or ".yaml" or ".yml" or ".log" => new FileIntelligenceAdvice(
                filePath, "Text/Config/Evidence", owner?.Id, null, $"nvim -R {quotedPath}",
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, false,
                "Read-only inspectable text or configuration file."),
            _ => new FileIntelligenceAdvice(
                filePath, string.IsNullOrEmpty(ext) ? "File" : $"{ext} File", owner?.Id, null, null,
                CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, false,
                "Inspect metadata or open in editor/preview.")
        };
    }

    public ProjectIntelligenceSummary InspectProjectAdvice(string projectId, string projectRoot)
    {
        var runtimes = new List<string>();
        var commands = new List<string>();
        bool hasUlvo = false;
        bool hasGit = false;

        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
            hasUlvo = File.Exists(Path.Combine(projectRoot, ".ulvo", "manifest.toml"));
            hasGit = Directory.Exists(Path.Combine(projectRoot, ".git"));

            if (hasUlvo)
            {
                runtimes.Add("ulvo");
                commands.Add("ulvo inspect . --json");
            }
            if (Directory.EnumerateFiles(projectRoot, "*.sln").Any() || Directory.EnumerateFiles(projectRoot, "*.csproj").Any())
            {
                runtimes.Add("dotnet");
                commands.Add("dotnet build -c Release");
                commands.Add("dotnet test -c Release");
            }
            if (File.Exists(Path.Combine(projectRoot, "pyproject.toml")) || File.Exists(Path.Combine(projectRoot, "requirements.txt")))
            {
                runtimes.Add("python");
                commands.Add("python -m pytest");
            }
            if (File.Exists(Path.Combine(projectRoot, "package.json")))
            {
                runtimes.Add("node");
                commands.Add("npm test");
            }
            if (hasGit)
            {
                commands.Add("git status -sb");
            }
        }

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            commands.Add($"utavo verify plan {projectId} --json");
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
