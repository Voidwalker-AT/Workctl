using System.Text.RegularExpressions;
using WorkCtlNext.Core;

namespace WorkCtlNext.Intelligence;

/// <summary>
/// Deterministic native C# command correction rule families (R8.3).
/// Architecture inspired by MIT-licensed nvbn/thefuck (pinned audit reference),
/// re-engineered natively in C# on top of WorkCtl's CommandKnowledgeCatalog,
/// CommandOutcomeIntelligence, and VerifiedActionContracts with zero Python runtime,
/// zero LLM dependency, and zero auto-execution.
/// </summary>
public enum CommandCorrectionRuleFamily
{
    ExecutableTypo,             // Family A
    SubcommandTypo,             // Family B
    FlagOrOptionTypo,           // Family C
    OptionFormatMismatch,       // Family D
    MissingRequiredArgument,    // Family E
    PathOrDirectoryTypo,        // Family F
    ProjectScriptTypo,          // Family G
    RuntimeOrEnvironmentMismatch, // Family H
    ToolDidYouMeanOutput,       // Family I
    VerifiedSafeRecovery        // Family J
}

/// <summary>
/// Context-bound, provenance-tagged, safety-classified command correction candidate.
/// Strictly Copy-only or explicit Insert-only; AutoExecute is permanently false.
/// </summary>
public sealed record CommandCorrectionCandidate(
    string CorrectionId,
    CommandCorrectionRuleFamily RuleFamily,
    string Title,
    string? SuggestedCommand,
    string ActionKind, // "InsertCommand" | "ExplainOnly"
    CommandRiskLevel Risk,
    double Confidence,
    string GroundingReason,
    CommandKnowledgeProvenance Provenance,
    string SessionId,
    string WorkspaceId,
    long ContextGeneration,
    string? WorkingDirectory,
    string OriginalCommandRedacted,
    bool RequiresConfirmation = false,
    bool AutoExecute = false,
    string? SubmissionId = null,
    string? ProjectId = null,
    string? RuntimeBindingId = null,
    string? ProviderCapabilityId = null,
    CompletionShellKind ShellKind = CompletionShellKind.PowerShell7);

public sealed record CommandCorrectionContextValidation(
    bool IsValid,
    string Reason);

/// <summary>
/// Native C# deterministic command correction engine integrated into CommandOutcomeIntelligence.
/// Operates 100% deterministically with AI OFF, enforces redaction and destructive-command abstention,
/// validates context freshness before insertion, and NEVER auto-executes any command.
/// </summary>
public static partial class CommandCorrectionEngine
{
    private const int MaxCommandLength = 512;
    private const int MaxDirectoryEntriesScanned = 128;

    private static readonly string[] SecretPatterns =
    [
        "--token", "--password", "--passwd", "--secret", "--api-key", "--apikey",
        "-p=", "password=", "passwd=", "secret=", "token=", "api_key=", "apikey=",
        "authorization:", "bearer ", "ghp_", "github_pat_", "sk-", "akia",
        ".env", ".pem", ".key", "id_rsa", "id_ed25519", ".pfx", ".p12"
    ];

    private static readonly string[] ShellMetaTokens =
    [
        "&&", "||", ";", "|", "`", "$(", ">", "<", "\r", "\n"
    ];

    private static readonly Regex GitSimilarCommandRegex = new(
        @"(?:The most similar command is|Did you mean this\?)\s*[\r\n]+\s+([a-z0-9][a-z0-9\-]{1,31})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenericDidYouMeanRegex = new(
        @"did you mean\s+['""`]?([a-z0-9][a-z0-9\-_]{1,40})['""`]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GitUpstreamBranchRegex = new(
        @"git push --set-upstream\s+([a-zA-Z0-9._\-/]+)\s+([a-zA-Z0-9._\-/]+)",
        RegexOptions.Compiled);

    private static readonly Regex MissingArgOptionRegex = new(
        @"(?:option|switch|flag|argument)\s+['""`]?([/\-]{1,2}[a-zA-Z0-9\-]+)['""`]?\s+(?:requires|expects|needs)\s+(?:a|an)?\s*(?:value|argument|parameter)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Evaluates a failed command outcome and returns bounded, deterministic, verified correction candidates.
    /// Never invents flags, never fabricates shutdown timeouts or appends /f, never auto-executes.
    /// </summary>
    public static IReadOnlyList<CommandCorrectionCandidate> GenerateCorrections(
        CommandOutcomeClassificationInput input,
        CommandOutcomeRecord outcome)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.ObservedSuccess != false || outcome.WasInterrupted)
            return [];

        string rawCmd = (input.ObservedCommandText ?? string.Empty).Trim();
        string snippet = input.TransientEvidenceSnippet ?? string.Empty;

        if (string.IsNullOrWhiteSpace(rawCmd) && string.IsNullOrWhiteSpace(snippet))
            return [];

        if (rawCmd.Length > MaxCommandLength)
            return [];

        // Privacy & safety boundary: abstain on secrets/credentials or chained/destructive shell pipelines.
        if (ContainsSecretOrSensitiveContent(rawCmd) || ContainsSecretOrSensitiveContent(snippet))
            return [];

        if (!string.IsNullOrWhiteSpace(rawCmd) && ContainsUnsafeChainingOrDestructiveIntent(rawCmd))
            return [];

        string redactedCmd = RedactCommandForDisplay(rawCmd);
        // NI-01: Prefer authoritative TerminalCwd over project root fallback.
        string? cwd = !string.IsNullOrWhiteSpace(input.TerminalCwd)
            ? input.TerminalCwd
            : (input.WorkspaceFacts?.RootDirectory ?? input.ProjectRoot);
        var results = new List<CommandCorrectionCandidate>(4);

        // Family J: Verified safe recovery (currently bounded to Git upstream-branch push recovery).
        TryAddVerifiedSafeRecovery(input, snippet, rawCmd, redactedCmd, cwd, results);

        // Tokenize command with exact source character spans to preserve quoting, whitespace, Unicode, and trailing args (NI-04).
        List<TokenSpan> tokens = TokenizeWithSpans(rawCmd);
        if (tokens.Count > 0)
        {
            string rootToken = tokens[0].Text;
            CommandToolSpec? resolvedTool = CommandKnowledgeCatalog.FindTool(rootToken);

            // Family I: Provider / tool "did you mean" output parsing (validated against catalog/safe tokens)
            TryAddDidYouMeanCorrection(input, rawCmd, snippet, tokens, resolvedTool, redactedCmd, cwd, results);

            if (resolvedTool is null)
            {
                // Family A: Executable / command-name typo
                TryAddExecutableTypoCorrection(input, rawCmd, tokens, redactedCmd, cwd, results);
            }
            else
            {
                // Family D: Shell / option format mismatch (-s / --s on slash tools like shutdown/ipconfig, or /s on dash tools)
                TryAddOptionFormatMismatchCorrection(input, rawCmd, resolvedTool, tokens, redactedCmd, cwd, results);

                // Family E: Missing required argument / incomplete option (explain-only; never fabricates values)
                TryAddMissingRequiredArgumentGuidance(input, resolvedTool, tokens, snippet, redactedCmd, cwd, results);

                // Family B: Subcommand typo
                TryAddSubcommandTypoCorrection(input, rawCmd, resolvedTool, tokens, redactedCmd, cwd, results);

                // Family C: Flag / option typo
                TryAddFlagTypoCorrection(input, rawCmd, resolvedTool, tokens, redactedCmd, cwd, results);

                // Family G: Project script typo (npm run <script>; case-sensitive per npm contract)
                TryAddProjectScriptTypoCorrection(input, rawCmd, resolvedTool, tokens, redactedCmd, cwd, results);
            }

            // Family F: Path / directory / file typo (bounded local directory check; requires non-empty cwd)
            TryAddPathTypoCorrection(input, rawCmd, tokens, redactedCmd, cwd, results);

            // Family H: ULVO-bound Python/runtime environment mismatch (bounded to verified ULVO runtime binding)
            TryAddRuntimeEnvironmentCorrection(input, rawCmd, outcome, tokens, redactedCmd, cwd, results);
        }

        // NI-03: Incomplete session/workspace binding must never emit executable/insertable commands; degrade to ExplainOnly.
        bool hasCompleteIdentity = !string.IsNullOrWhiteSpace(input.SessionId) && !string.IsNullOrWhiteSpace(input.WorkspaceId);

        // Deduplicate by SuggestedCommand + RuleFamily, enforce AutoExecute=false, cap at 3 best candidates.
        var deduped = new List<CommandCorrectionCandidate>(results.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CommandCorrectionCandidate rawCand in results.OrderByDescending(x => x.Confidence))
        {
            CommandCorrectionCandidate c = rawCand;
            if (!hasCompleteIdentity && string.Equals(c.ActionKind, "InsertCommand", StringComparison.OrdinalIgnoreCase))
            {
                c = c with
                {
                    ActionKind = "ExplainOnly",
                    GroundingReason = c.GroundingReason + " (Session/workspace binding incomplete; explain-only.)"
                };
            }

            string key = $"{c.ActionKind}|{c.SuggestedCommand ?? c.Title}";
            if (!seen.Add(key))
                continue;
            // Hard invariant: never allow AutoExecute=true.
            if (c.AutoExecute)
                continue;
            // SC.3 safety invariant: never inject --confirm or --force, and never escalate observational workctl commands into mutating/destructive commands.
            if (!string.IsNullOrWhiteSpace(c.SuggestedCommand) &&
                ViolatesSc3CorrectionSafety(rawCmd, c.SuggestedCommand, c.Risk))
                continue;
            deduped.Add(c);
            if (deduped.Count >= 3)
                break;
        }

        return deduped;
    }

    /// <summary>
    /// Validates that the active terminal session context still matches the correction's bound context
    /// before allowing explicit user Insert into the shell buffer.
    /// </summary>
    public static CommandCorrectionContextValidation ValidateCorrectionContext(
        CommandCorrectionCandidate candidate,
        string? currentSessionId,
        string? currentWorkspaceId,
        long currentContextGeneration,
        string? currentWorkingDirectory,
        string? currentProjectId = null,
        string? currentRuntimeBindingId = null,
        CompletionShellKind? currentShellKind = null,
        string? currentProviderCapabilityId = null,
        string? expectedSubmissionId = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.AutoExecute)
            return new(false, "Blocked: command corrections are strictly insert/copy-only and never auto-execute.");

        if (string.IsNullOrWhiteSpace(candidate.SessionId) ||
            string.IsNullOrWhiteSpace(currentSessionId) ||
            !string.Equals(candidate.SessionId, currentSessionId, StringComparison.OrdinalIgnoreCase))
            return new(false, "Blocked: terminal session changed since this correction was generated.");

        if (string.IsNullOrWhiteSpace(candidate.WorkspaceId) ||
            string.IsNullOrWhiteSpace(currentWorkspaceId) ||
            !string.Equals(candidate.WorkspaceId, currentWorkspaceId, StringComparison.OrdinalIgnoreCase))
            return new(false, "Blocked: active workspace changed since this correction was generated.");

        if (candidate.ContextGeneration != currentContextGeneration)
            return new(false, "Blocked: session context generation is stale; rerun or inspect current directory first.");

        bool isInsert = string.Equals(candidate.ActionKind, "InsertCommand", StringComparison.OrdinalIgnoreCase);

        // SC.1.1 / SC11-07: Never skip submission validation when BOTH sides are missing on InsertCommand.
        if (isInsert && string.IsNullOrWhiteSpace(candidate.SubmissionId) && string.IsNullOrWhiteSpace(expectedSubmissionId))
            return new(false, "Blocked: command submission identity is missing on both correction and live session; cannot safely insert correction.");

        // SC.1 / Section 2C prerequisite: require independently supplied current submission identity
        // whenever an actionable correction carries a submission binding, and never silently skip mismatch.
        if (isInsert && !string.IsNullOrWhiteSpace(candidate.SubmissionId) && string.IsNullOrWhiteSpace(expectedSubmissionId))
            return new(false, "Blocked: authoritative current command submission identity is missing; cannot safely insert correction.");

        if (isInsert && string.IsNullOrWhiteSpace(candidate.SubmissionId) && !string.IsNullOrWhiteSpace(expectedSubmissionId))
            return new(false, "Blocked: correction lacks a verified command submission identity.");

        if (!string.IsNullOrWhiteSpace(expectedSubmissionId) &&
            !string.IsNullOrWhiteSpace(candidate.SubmissionId) &&
            !string.Equals(candidate.SubmissionId, expectedSubmissionId, StringComparison.OrdinalIgnoreCase))
            return new(false, "Blocked: correction is bound to a different command submission.");

        if (currentShellKind.HasValue && candidate.ShellKind != currentShellKind.Value)
            return new(false, "Blocked: active shell kind changed since this correction was generated.");

        // NI-03: Never bypass CWD validation when either side is null/empty for InsertCommand.
        if (isInsert && (string.IsNullOrWhiteSpace(candidate.WorkingDirectory) || string.IsNullOrWhiteSpace(currentWorkingDirectory)))
            return new(false, "Blocked: authoritative working directory is unavailable; cannot safely insert command.");

        if (!string.IsNullOrWhiteSpace(candidate.WorkingDirectory) &&
            !string.IsNullOrWhiteSpace(currentWorkingDirectory) &&
            !string.Equals(
                Path.GetFullPath(candidate.WorkingDirectory).TrimEnd('\\', '/'),
                Path.GetFullPath(currentWorkingDirectory).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "Blocked: working directory changed since this correction was generated.");
        }

        if (!string.IsNullOrWhiteSpace(candidate.ProjectId) &&
            ((isInsert && string.IsNullOrWhiteSpace(currentProjectId)) ||
             (currentProjectId is not null && !string.Equals(candidate.ProjectId, currentProjectId, StringComparison.OrdinalIgnoreCase))))
            return new(false, "Blocked: owning project changed or is unavailable since this correction was generated.");

        if (!string.IsNullOrWhiteSpace(candidate.RuntimeBindingId) &&
            ((isInsert && string.IsNullOrWhiteSpace(currentRuntimeBindingId)) ||
             (currentRuntimeBindingId is not null && !string.Equals(candidate.RuntimeBindingId, currentRuntimeBindingId, StringComparison.OrdinalIgnoreCase))))
            return new(false, "Blocked: bound runtime environment changed or is unavailable since this correction was generated.");

        if (!string.IsNullOrWhiteSpace(candidate.ProviderCapabilityId) &&
            ((isInsert && string.IsNullOrWhiteSpace(currentProviderCapabilityId)) ||
             (currentProviderCapabilityId is not null && !string.Equals(candidate.ProviderCapabilityId, currentProviderCapabilityId, StringComparison.OrdinalIgnoreCase))))
            return new(false, "Blocked: required provider capability changed or is unavailable since this correction was generated.");

        return new(true, "Verified current session, workspace, context generation, working directory, and execution context.");
    }

    public static bool ContainsSecretOrSensitiveContent(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        foreach (string marker in SecretPatterns)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public enum WorkCtlCommandIntent
    {
        NotWorkCtl,
        ReadOnlyObservability,
        ReadOnlyPriorityInspect,
        PriorityMutation,
        ProcessStop,
        ProcessKill,
        PortInspect,
        PortRelease,
        ServiceInspect,
        ServiceMutation,
        ElevationInspect,
        PowerInspect,
        PowerMutation,
        UnknownOrAmbiguous
    }

    public static WorkCtlCommandIntent ClassifyWorkCtlCommandContract(string? command)
    {
        List<string> tokens = TokenizeCommand(command);
        if (tokens.Count == 0)
            return WorkCtlCommandIntent.NotWorkCtl;

        string exe = Path.GetFileNameWithoutExtension(tokens[0]);
        if (!string.Equals(exe, "workctl", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(exe, "workctl-next", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(exe, "wctl", StringComparison.OrdinalIgnoreCase))
            return WorkCtlCommandIntent.NotWorkCtl;

        if (tokens.Count < 2)
            return WorkCtlCommandIntent.UnknownOrAmbiguous;

        string group = tokens[1].ToLowerInvariant();
        string sub = tokens.Count >= 3 ? tokens[2].ToLowerInvariant() : string.Empty;

        if (group == "proc")
        {
            if (sub is "list" or "inspect" or "tree" or "top")
                return WorkCtlCommandIntent.ReadOnlyObservability;
            if (sub == "stop")
                return WorkCtlCommandIntent.ProcessStop;
            if (sub == "kill")
                return WorkCtlCommandIntent.ProcessKill;
            if (sub == "priority")
            {
                // Extract non-flag positional arguments after "workctl proc priority".
                // 0 or 1 positional arg (just <pid>) => READ_ONLY_PRIORITY_INSPECT.
                // >= 2 positional args (<pid> <level>) => PRIORITY_MUTATION.
                var positionals = ExtractPositionalArgs(tokens, startIndex: 3);
                return positionals.Count >= 2
                    ? WorkCtlCommandIntent.PriorityMutation
                    : WorkCtlCommandIntent.ReadOnlyPriorityInspect;
            }
            return WorkCtlCommandIntent.UnknownOrAmbiguous;
        }

        if (group == "port")
        {
            if (sub is "list" or "who")
                return WorkCtlCommandIntent.PortInspect;
            if (sub == "free")
                return WorkCtlCommandIntent.PortRelease;
            return WorkCtlCommandIntent.UnknownOrAmbiguous;
        }

        if (group == "svc")
        {
            if (sub is "list" or "inspect" or "dependencies") return WorkCtlCommandIntent.ServiceInspect;
            if (sub is "start" or "stop" or "restart") return WorkCtlCommandIntent.ServiceMutation;
            return WorkCtlCommandIntent.UnknownOrAmbiguous;
        }
        if (group == "elevate")
        {
            if (sub is "status" or "doctor") return WorkCtlCommandIntent.ElevationInspect;
            return WorkCtlCommandIntent.UnknownOrAmbiguous;
        }
        if (group == "power")
        {
            if (sub is "status" or "plans" or "battery" or "list" or "inspect") return WorkCtlCommandIntent.PowerInspect;
            if (sub is "set" or "plan" or "profile" or "sleep" or "hibernate" or "shutdown" or "restart") return WorkCtlCommandIntent.PowerMutation;
            return WorkCtlCommandIntent.UnknownOrAmbiguous;
        }
        if (group is "sys" or "disk" or "gpu" or "thermal" or "net" or "status" or "list" or "inspect" or "health" or "help")
            return WorkCtlCommandIntent.ReadOnlyObservability;

        return WorkCtlCommandIntent.UnknownOrAmbiguous;
    }

    private static List<string> TokenizeCommand(string? command)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(command)) return tokens;
        var cur = new System.Text.StringBuilder();
        bool inQuotes = false;
        char quoteChar = '\0';
        foreach (char c in command)
        {
            if (inQuotes)
            {
                if (c == quoteChar) inQuotes = false;
                else cur.Append(c);
            }
            else if (c is '\"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (cur.Length > 0) { tokens.Add(cur.ToString()); cur.Clear(); }
            }
            else
            {
                cur.Append(c);
            }
        }
        if (cur.Length > 0) tokens.Add(cur.ToString());
        return tokens;
    }

    private static List<string> ExtractPositionalArgs(List<string> tokens, int startIndex)
    {
        var pos = new List<string>();
        HashSet<string> flagsWithValue = new(StringComparer.OrdinalIgnoreCase)
        {
            "--pid", "--port", "--protocol", "--family", "--address",
            "--expected-creation-ticks", "--approval-id", "--approval-token",
            "--expected-current-priority", "--limit", "--filter", "--sort", "--state", "--interval-ms"
        };
        for (int i = startIndex; i < tokens.Count; i++)
        {
            string t = tokens[i];
            if (t.StartsWith("--", StringComparison.Ordinal))
            {
                if (flagsWithValue.Contains(t))
                    i++; // skip flag value
                continue;
            }
            pos.Add(t);
        }
        return pos;
    }

    private static bool HasFlagToken(List<string> tokens, string flag)
        => tokens.Any(t => string.Equals(t, flag, StringComparison.OrdinalIgnoreCase)
            || t.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase));

    internal static bool ViolatesSc3CorrectionSafety(string rawCommand, string suggestedCommand, CommandRiskLevel suggestedRisk)
    {
        List<string> rawTokens = TokenizeCommand(rawCommand);
        List<string> sugTokens = TokenizeCommand(suggestedCommand);

        // Never inject --confirm, --force, --approval-id, or --approval-token when not already present in rawCommand.
        string[] protectedFlags = ["--confirm", "--force", "--approval-id", "--approval-token", "--execute", "--elevate"];
        foreach (string flag in protectedFlags)
        {
            if (HasFlagToken(sugTokens, flag) && !HasFlagToken(rawTokens, flag))
                return true;
        }

        WorkCtlCommandIntent rawIntent = ClassifyWorkCtlCommandContract(rawCommand);
        WorkCtlCommandIntent sugIntent = ClassifyWorkCtlCommandContract(suggestedCommand);

        bool sugIsMutating = sugIntent is WorkCtlCommandIntent.PriorityMutation
            or WorkCtlCommandIntent.ProcessStop
            or WorkCtlCommandIntent.ProcessKill
            or WorkCtlCommandIntent.PortRelease
            or WorkCtlCommandIntent.ServiceMutation
            or WorkCtlCommandIntent.PowerMutation
            || suggestedRisk != CommandRiskLevel.ReadOnly;

        if (rawIntent is WorkCtlCommandIntent.ReadOnlyObservability
            or WorkCtlCommandIntent.ReadOnlyPriorityInspect
            or WorkCtlCommandIntent.PortInspect
            or WorkCtlCommandIntent.ServiceInspect
            or WorkCtlCommandIntent.ElevationInspect
            or WorkCtlCommandIntent.PowerInspect
            or WorkCtlCommandIntent.UnknownOrAmbiguous)
        {
            if (sugIsMutating) return true;
        }

        if (rawIntent == WorkCtlCommandIntent.ServiceMutation && sugIntent == WorkCtlCommandIntent.ServiceMutation)
        {
            string rawVerb = rawTokens.Count >= 3 ? rawTokens[2] : string.Empty;
            string sugVerb = sugTokens.Count >= 3 ? sugTokens[2] : string.Empty;
            if (!string.Equals(rawVerb, sugVerb, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Never escalate graceful proc stop into forced proc kill.
        if (rawIntent == WorkCtlCommandIntent.ProcessStop && sugIntent == WorkCtlCommandIntent.ProcessKill)
            return true;

        return false;
    }

    public static bool ContainsUnsafeChainingOrDestructiveIntent(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        foreach (string meta in ShellMetaTokens)
        {
            if (command.Contains(meta, StringComparison.Ordinal))
                return true;
        }

        string lower = command.ToLowerInvariant();
        if (lower.Contains("rm -rf") ||
            lower.Contains("remove-item") && lower.Contains("-recurse") && lower.Contains("-force") ||
            lower.Contains("del /s") ||
            lower.Contains("format ") ||
            lower.Contains("diskpart") ||
            lower.Contains("git reset --hard") ||
            lower.Contains("git push --force") ||
            lower.Contains("git push -f") ||
            (lower.StartsWith("shutdown", StringComparison.Ordinal) && lower.Contains("/f")) ||
            (lower.StartsWith("taskkill", StringComparison.Ordinal) && lower.Contains("/f")) ||
            (lower.StartsWith("sc ", StringComparison.Ordinal) && lower.Contains(" delete ")))
        {
            return true;
        }

        return false;
    }

    public static string RedactCommandForDisplay(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return string.Empty;
        if (ContainsSecretOrSensitiveContent(command))
            return "[REDACTED SENSITIVE COMMAND]";
        return command.Length <= 160 ? command : command[..157] + "...";
    }

    public static string? FormatRuntimeBindingId(SessionRuntimeBinding? binding) =>
        binding is null ? null : $"{binding.Provider ?? ""}|{binding.RuntimeKind ?? ""}|{binding.BindingSummary ?? ""}|{binding.State}";

    private static CommandCorrectionCandidate BuildCandidate(
        CommandOutcomeClassificationInput input,
        string correctionId,
        CommandCorrectionRuleFamily ruleFamily,
        string title,
        string? suggestedCommand,
        string actionKind,
        CommandRiskLevel risk,
        double confidence,
        string groundingReason,
        CommandKnowledgeProvenance provenance,
        string? cwd,
        string redactedCmd,
        bool requiresConfirmation = false,
        string? providerCapabilityOverride = null) =>
        new(
            CorrectionId: correctionId,
            RuleFamily: ruleFamily,
            Title: title,
            SuggestedCommand: suggestedCommand,
            ActionKind: actionKind,
            Risk: risk,
            Confidence: confidence,
            GroundingReason: groundingReason,
            Provenance: provenance,
            SessionId: input.SessionId,
            WorkspaceId: input.WorkspaceId,
            ContextGeneration: input.ContextGeneration,
            WorkingDirectory: cwd,
            OriginalCommandRedacted: redactedCmd,
            RequiresConfirmation: requiresConfirmation || risk == CommandRiskLevel.Destructive,
            AutoExecute: false,
            SubmissionId: input.SubmissionId,
            ProjectId: input.ProjectId ?? input.ProjectMapping?.OwningProjectId,
            RuntimeBindingId: FormatRuntimeBindingId(input.RuntimeBinding),
            ProviderCapabilityId: providerCapabilityOverride ?? input.ProviderCapabilityId,
            ShellKind: input.ShellKind);

    private static void TryAddExecutableTypoCorrection(
        CommandOutcomeClassificationInput input,
        string rawCmd,
        List<TokenSpan> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        string root = tokens[0].Text;
        if (root.Length < 2 || root.Contains('\\') || root.Contains('/'))
            return;

        // Well-known quick transposition (e.g., sl -> ls) plus catalog tool IDs and aliases.
        var candidates = new List<(string Name, int Distance)>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (CommandToolSpec tool in CommandKnowledgeCatalog.All)
        {
            ConsiderName(tool.ToolId);
            foreach (string alias in tool.Aliases)
            {
                if (!alias.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    ConsiderName(alias);
            }
        }

        void ConsiderName(string candidateName)
        {
            if (!seenNames.Add(candidateName))
                return;
            if (Math.Abs(candidateName.Length - root.Length) > 2)
                return;
            int maxDist = root.Length <= 3 ? 1 : 2;
            int dist = DamerauLevenshteinDistance(root.ToLowerInvariant(), candidateName.ToLowerInvariant());
            if (dist > 0 && dist <= maxDist)
                candidates.Add((candidateName, dist));
        }

        if (candidates.Count == 0)
            return;

        candidates.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        // Abstain on ambiguous ties at minimum distance unless a following subcommand uniquely disambiguates one tool.
        int bestDist = candidates[0].Distance;
        var bestMatches = candidates.Where(c => c.Distance == bestDist).ToList();
        if (bestMatches.Count > 1 && tokens.Count >= 2)
        {
            string nextTok = tokens[1].Text;
            var contextMatched = bestMatches.Where(m =>
            {
                CommandToolSpec? t = CommandKnowledgeCatalog.FindTool(m.Name);
                if (t is null) return false;
                return t.Subcommands.Any(s => s.Path.Count > 0 && string.Equals(s.Path[0], nextTok, StringComparison.OrdinalIgnoreCase)) ||
                       t.GlobalOptions.Any(o => string.Equals(o.Name, nextTok, StringComparison.OrdinalIgnoreCase));
            }).ToList();
            if (contextMatched.Count == 1)
                bestMatches = contextMatched;
        }
        if (bestMatches.Count != 1)
            return;

        string fixedRoot = bestMatches[0].Name;
        string suggested = ReplaceTokenSpan(rawCmd, tokens[0], fixedRoot);
        CommandToolSpec? targetTool = CommandKnowledgeCatalog.FindTool(fixedRoot);
        CommandRiskLevel risk = ClassifyCommandRisk(targetTool, tokens, subOverride: null, replacedOption: null);

        results.Add(BuildCandidate(
            input,
            correctionId: $"corr-exe-{fixedRoot.ToLowerInvariant()}",
            ruleFamily: CommandCorrectionRuleFamily.ExecutableTypo,
            title: $"Fix command typo '{root}' -> '{fixedRoot}'",
            suggestedCommand: suggested,
            actionKind: "InsertCommand",
            risk: risk,
            confidence: bestDist == 1 ? 0.94 : 0.84,
            groundingReason: $"'{fixedRoot}' is the unique verified command in WorkCtl's catalog within edit distance {bestDist} of '{root}'.",
            provenance: CommandKnowledgeProvenance.BuiltInContract,
            cwd: cwd,
            redactedCmd: redactedCmd,
            requiresConfirmation: risk == CommandRiskLevel.Destructive));
    }

    private static void TryAddSubcommandTypoCorrection(
        CommandOutcomeClassificationInput input,
        string rawCmd,
        CommandToolSpec tool,
        List<TokenSpan> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (tool.Subcommands.Count == 0 || tokens.Count < 2)
            return;

        string subToken = tokens[1].Text;
        if (subToken.StartsWith('-') || subToken.StartsWith('/'))
            return;

        // If already a valid first subcommand segment, check second segment if present.
        var firstSegments = tool.Subcommands
            .Where(s => s.Path.Count > 0)
            .Select(s => s.Path[0])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (firstSegments.Contains(subToken, StringComparer.OrdinalIgnoreCase))
        {
            if (tokens.Count >= 3 && !tokens[2].Text.StartsWith('-') && !tokens[2].Text.StartsWith('/'))
            {
                string secondTok = tokens[2].Text;
                var secondSegments = tool.Subcommands
                    .Where(s => s.Path.Count > 1 && string.Equals(s.Path[0], subToken, StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.Path[1])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (secondSegments.Count > 0 && !secondSegments.Contains(secondTok, StringComparer.OrdinalIgnoreCase))
                {
                    if (TryFindUniqueClosest(secondTok, secondSegments, out string bestSecond, out int dist2))
                    {
                        CommandSubcommandSpec? matchedSub2 = tool.Subcommands.FirstOrDefault(s =>
                            s.Path.Count > 1 &&
                            string.Equals(s.Path[0], subToken, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(s.Path[1], bestSecond, StringComparison.OrdinalIgnoreCase));
                        if (matchedSub2?.Risk == CommandRiskLevel.Destructive)
                            return;

                        string suggested2 = ReplaceTokenSpan(rawCmd, tokens[2], bestSecond);
                        CommandRiskLevel risk2 = ClassifyCommandRisk(tool, tokens, subOverride: matchedSub2, replacedOption: null);
                        results.Add(BuildCandidate(
                            input,
                            correctionId: $"corr-sub2-{tool.ToolId}-{bestSecond}",
                            ruleFamily: CommandCorrectionRuleFamily.SubcommandTypo,
                            title: $"Fix subcommand typo '{secondTok}' -> '{bestSecond}'",
                            suggestedCommand: suggested2,
                            actionKind: "InsertCommand",
                            risk: risk2,
                            confidence: dist2 == 1 ? 0.93 : 0.85,
                            groundingReason: $"'{tool.ToolId} {subToken} {bestSecond}' is a verified subcommand in WorkCtl's catalog (edit distance {dist2}).",
                            provenance: tool.Provenance,
                            cwd: cwd,
                            redactedCmd: redactedCmd));
                    }
                }
            }
            return;
        }

        if (TryFindUniqueClosest(subToken, firstSegments, out string bestSub, out int dist))
        {
            CommandSubcommandSpec? matchedSpec = tool.Subcommands.FirstOrDefault(s =>
                s.Path.Count > 0 && string.Equals(s.Path[0], bestSub, StringComparison.OrdinalIgnoreCase));
            if (matchedSpec?.Risk == CommandRiskLevel.Destructive)
                return;

            string suggested = ReplaceTokenSpan(rawCmd, tokens[1], bestSub);
            CommandRiskLevel risk = ClassifyCommandRisk(tool, tokens, subOverride: matchedSpec, replacedOption: null);
            results.Add(BuildCandidate(
                input,
                correctionId: $"corr-sub-{tool.ToolId}-{bestSub}",
                ruleFamily: CommandCorrectionRuleFamily.SubcommandTypo,
                title: $"Fix subcommand typo '{subToken}' -> '{bestSub}'",
                suggestedCommand: suggested,
                actionKind: "InsertCommand",
                risk: risk,
                confidence: dist == 1 ? 0.95 : 0.86,
                groundingReason: $"'{tool.ToolId} {bestSub}' is the unique verified subcommand within edit distance {dist} of '{subToken}'.",
                provenance: tool.Provenance,
                cwd: cwd,
                redactedCmd: redactedCmd));
        }
    }

    private static void TryAddFlagTypoCorrection(
        CommandOutcomeClassificationInput input,
        string rawCmd,
        CommandToolSpec tool,
        List<TokenSpan> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (tokens.Count < 2)
            return;

        List<CommandOptionSpec> allOptions = CollectToolOptionsForTokens(tool, tokens);
        if (allOptions.Count == 0)
            return;

        var validNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var safeOptionNames = new List<string>();
        var optionByName = new Dictionary<string, CommandOptionSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (CommandOptionSpec opt in allOptions)
        {
            validNames.Add(opt.Name);
            optionByName.TryAdd(opt.Name, opt);
            foreach (string a in opt.Aliases) validNames.Add(a);
            if (opt.Risk != CommandRiskLevel.Destructive)
                safeOptionNames.Add(opt.Name);
        }

        bool usesSlash = allOptions.Any(o => o.Name.StartsWith('/'));
        var replacements = new List<(TokenSpan Span, string Replacement)>();
        string? firstBad = null;
        string? firstGood = null;
        CommandOptionSpec? highestOpt = null;

        for (int i = 1; i < tokens.Count; i++)
        {
            string tok = tokens[i].Text;
            bool isFlag = tok.StartsWith('-') || (usesSlash && tok.StartsWith('/'));
            if (!isFlag || validNames.Contains(tok))
                continue;

            if (TryFindUniqueClosest(tok, safeOptionNames, out string bestOpt, out _))
            {
                replacements.Add((tokens[i], bestOpt));
                firstBad ??= tok;
                firstGood ??= bestOpt;
                if (optionByName.TryGetValue(bestOpt, out CommandOptionSpec? optSpec) &&
                    (highestOpt is null || optSpec.Risk > highestOpt.Risk))
                {
                    highestOpt = optSpec;
                }
            }
        }

        if (replacements.Count == 0 || firstBad is null || firstGood is null)
            return;

        string suggested = ReplaceTokenSpans(rawCmd, replacements);
        CommandRiskLevel risk = ClassifyCommandRisk(tool, tokens, subOverride: null, replacedOption: highestOpt);
        results.Add(BuildCandidate(
            input,
            correctionId: $"corr-flag-{tool.ToolId}-{firstGood.TrimStart('-', '/')}",
            ruleFamily: CommandCorrectionRuleFamily.FlagOrOptionTypo,
            title: $"Fix option typo '{firstBad}' -> '{firstGood}'",
            suggestedCommand: suggested,
            actionKind: "InsertCommand",
            risk: risk,
            confidence: 0.90,
            groundingReason: $"'{firstGood}' is a verified non-destructive option for '{tool.ToolId}'.",
            provenance: tool.Provenance,
            cwd: cwd,
            redactedCmd: redactedCmd));
    }

    private static void TryAddOptionFormatMismatchCorrection(
        CommandOutcomeClassificationInput input,
        string rawCmd,
        CommandToolSpec tool,
        List<TokenSpan> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (tokens.Count < 2)
            return;

        List<CommandOptionSpec> allOptions = CollectToolOptionsForTokens(tool, tokens);
        if (allOptions.Count == 0)
            return;

        bool usesSlash = allOptions.Any(o => o.Name.StartsWith('/'));
        bool usesDash = allOptions.Any(o => o.Name.StartsWith('-'));
        var validByStem = new Dictionary<string, CommandOptionSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (CommandOptionSpec opt in allOptions)
        {
            string stem = opt.Name.TrimStart('-', '/');
            if (!string.IsNullOrEmpty(stem) && !validByStem.ContainsKey(stem))
                validByStem[stem] = opt;
        }

        var replacements = new List<(TokenSpan Span, string Replacement)>();
        CommandOptionSpec? highestOpt = null;

        for (int i = 1; i < tokens.Count; i++)
        {
            string tok = tokens[i].Text;
            if (usesSlash && !usesDash && tok.StartsWith('-'))
            {
                string stem = tok.TrimStart('-');
                if (validByStem.TryGetValue(stem, out CommandOptionSpec? match) &&
                    match.Name.StartsWith('/') &&
                    !string.Equals(match.Name, "/f", StringComparison.OrdinalIgnoreCase))
                {
                    replacements.Add((tokens[i], match.Name));
                    if (highestOpt is null || match.Risk > highestOpt.Risk) highestOpt = match;
                }
            }
            else if (usesDash && !usesSlash && tok.StartsWith('/') && tok.Length > 1 && !tok.Contains('\\'))
            {
                string stem = tok.TrimStart('/');
                if (validByStem.TryGetValue(stem, out CommandOptionSpec? match) &&
                    match.Name.StartsWith('-') &&
                    match.Risk != CommandRiskLevel.Destructive)
                {
                    replacements.Add((tokens[i], match.Name));
                    if (highestOpt is null || match.Risk > highestOpt.Risk) highestOpt = match;
                }
            }
        }

        if (replacements.Count == 0)
            return;

        string suggested = ReplaceTokenSpans(rawCmd, replacements);
        CommandRiskLevel risk = ClassifyCommandRisk(tool, tokens, subOverride: null, replacedOption: highestOpt);
        results.Add(BuildCandidate(
            input,
            correctionId: $"corr-fmt-{tool.ToolId}",
            ruleFamily: CommandCorrectionRuleFamily.OptionFormatMismatch,
            title: usesSlash
                ? $"Convert POSIX-style options to Windows '/' switches for '{tool.ToolId}'"
                : $"Convert '/' switch to '{tool.ToolId}' dash option syntax",
            suggestedCommand: suggested,
            actionKind: "InsertCommand",
            risk: risk,
            confidence: 0.92,
            groundingReason: $"'{tool.DisplayName}' uses {(usesSlash ? "'/' switches" : "'-'/'--' options")} per verified command grammar.",
            provenance: tool.Provenance,
            cwd: cwd,
            redactedCmd: redactedCmd,
            requiresConfirmation: risk == CommandRiskLevel.Destructive));
    }

    private static void TryAddMissingRequiredArgumentGuidance(
        CommandOutcomeClassificationInput input,
        CommandToolSpec tool,
        List<TokenSpan> tokens,
        string snippet,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (tokens.Count < 2)
            return;

        List<CommandOptionSpec> allOptions = CollectToolOptionsForTokens(tool, tokens);
        string lastTok = tokens[^1].Text;
        CommandOptionSpec? trailingOpt = allOptions.FirstOrDefault(o =>
            string.Equals(o.Name, lastTok, StringComparison.OrdinalIgnoreCase) ||
            o.Aliases.Any(a => string.Equals(a, lastTok, StringComparison.OrdinalIgnoreCase)));

        if (trailingOpt is not null && trailingOpt.ValueKind != CommandOptionValueKind.Flag)
        {
            string valueHint = trailingOpt.ValueKind switch
            {
                CommandOptionValueKind.Number => "<number>",
                CommandOptionValueKind.Directory => "<directory>",
                CommandOptionValueKind.File => "<file>",
                CommandOptionValueKind.Path => "<path>",
                CommandOptionValueKind.Enum when trailingOpt.AllowedValues is { Count: > 0 } =>
                    $"<{string.Join("|", trailingOpt.AllowedValues)}>",
                _ => "<value>"
            };

            results.Add(BuildCandidate(
                input,
                correctionId: $"corr-missing-arg-{tool.ToolId}-{trailingOpt.Name.TrimStart('-', '/')}",
                ruleFamily: CommandCorrectionRuleFamily.MissingRequiredArgument,
                title: $"Option '{trailingOpt.Name}' requires a {valueHint} value",
                suggestedCommand: null,
                actionKind: "ExplainOnly",
                risk: CommandRiskLevel.ReadOnly,
                confidence: 0.91,
                groundingReason: $"{trailingOpt.Description} WorkCtl will not fabricate a {valueHint} value automatically.",
                provenance: tool.Provenance,
                cwd: cwd,
                redactedCmd: redactedCmd));
            return;
        }

        Match m = MissingArgOptionRegex.Match(snippet);
        if (m.Success)
        {
            string optName = m.Groups[1].Value;
            results.Add(BuildCandidate(
                input,
                correctionId: $"corr-missing-arg-msg-{tool.ToolId}",
                ruleFamily: CommandCorrectionRuleFamily.MissingRequiredArgument,
                title: $"Provide the required value for '{optName}'",
                suggestedCommand: null,
                actionKind: "ExplainOnly",
                risk: CommandRiskLevel.ReadOnly,
                confidence: 0.82,
                groundingReason: $"Observed tool output indicates '{optName}' requires an explicit argument value.",
                provenance: CommandKnowledgeProvenance.Inferred,
                cwd: cwd,
                redactedCmd: redactedCmd));
        }
    }

    private static void TryAddPathTypoCorrection(
        CommandOutcomeClassificationInput input,
        string rawCmd,
        List<TokenSpan> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (tokens.Count < 2 || string.IsNullOrWhiteSpace(cwd) || WorkspaceFactsCache.IsNetworkOrUncPath(cwd))
            return;

        string root = tokens[0].Text.ToLowerInvariant();
        if (root is not ("cd" or "set-location" or "sl" or "ls" or "dir" or "get-childitem" or "cat" or "get-content" or "type"))
            return;

        TokenSpan targetSpan = tokens[^1];
        string rawTarget = targetSpan.Text.Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(rawTarget) || rawTarget.StartsWith('-') || rawTarget.StartsWith('/'))
            return;
        if (StructuredCompletionService.IsExcludedSensitivePath(rawTarget))
            return;

        string fullTarget;
        try
        {
            fullTarget = Path.IsPathRooted(rawTarget) ? Path.GetFullPath(rawTarget) : Path.GetFullPath(Path.Combine(cwd, rawTarget));
        }
        catch
        {
            return;
        }

        if (Directory.Exists(fullTarget) || File.Exists(fullTarget))
            return;

        string? parentDir = Path.GetDirectoryName(fullTarget);
        string leaf = Path.GetFileName(fullTarget);
        if (string.IsNullOrWhiteSpace(parentDir) || string.IsNullOrWhiteSpace(leaf) || !Directory.Exists(parentDir))
            return;

        bool directoriesOnly = root is "cd" or "set-location" or "sl";
        var siblings = new List<string>(32);
        try
        {
            IEnumerable<string> entries = directoriesOnly
                ? Directory.EnumerateDirectories(parentDir)
                : Directory.EnumerateFileSystemEntries(parentDir);

            int count = 0;
            foreach (string entry in entries)
            {
                if (++count > MaxDirectoryEntriesScanned) break;
                string name = Path.GetFileName(entry);
                if (!string.IsNullOrEmpty(name) && !StructuredCompletionService.IsExcludedSensitivePath(entry))
                    siblings.Add(name);
            }
        }
        catch
        {
            return;
        }

        if (TryFindUniqueClosest(leaf, siblings, out string bestLeaf, out int dist))
        {
            string? rawParent = Path.GetDirectoryName(rawTarget);
            string fixedTarget = string.IsNullOrEmpty(rawParent)
                ? bestLeaf
                : Path.Combine(rawParent, bestLeaf);
            string quoted = StructuredCompletionService.QuoteArgumentForShell(fixedTarget, input.ShellKind);
            string suggested = ReplaceTokenSpan(rawCmd, targetSpan, quoted);

            results.Add(BuildCandidate(
                input,
                correctionId: $"corr-path-{bestLeaf.ToLowerInvariant()}",
                ruleFamily: CommandCorrectionRuleFamily.PathOrDirectoryTypo,
                title: $"Fix path typo '{leaf}' -> '{bestLeaf}'",
                suggestedCommand: suggested,
                actionKind: "InsertCommand",
                risk: CommandRiskLevel.ReadOnly,
                confidence: dist == 1 ? 0.93 : 0.84,
                groundingReason: $"Verified local {(directoriesOnly ? "directory" : "path")} '{bestLeaf}' exists in '{parentDir}' (edit distance {dist}).",
                provenance: CommandKnowledgeProvenance.WorkspaceManifest,
                cwd: cwd,
                redactedCmd: redactedCmd));
        }
    }

    private static void TryAddProjectScriptTypoCorrection(
        CommandOutcomeClassificationInput input,
        string rawCmd,
        CommandToolSpec tool,
        List<TokenSpan> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (!string.Equals(tool.ToolId, "npm", StringComparison.OrdinalIgnoreCase) ||
            tokens.Count < 3 ||
            !string.Equals(tokens[1].Text, "run", StringComparison.OrdinalIgnoreCase))
            return;

        IReadOnlyList<string>? declared = input.WorkspaceFacts?.DeclaredActions;
        if (declared is null || declared.Count == 0)
            return;

        string scriptName = tokens[2].Text;
        // NI-08: npm script names are case-sensitive in package.json; use Ordinal comparison.
        if (declared.Contains(scriptName, StringComparer.Ordinal))
            return;

        if (TryFindUniqueClosest(scriptName, declared, out string bestScript, out int dist, caseSensitive: true))
        {
            string suggested = ReplaceTokenSpan(rawCmd, tokens[2], bestScript);
            results.Add(BuildCandidate(
                input,
                correctionId: $"corr-script-{bestScript}",
                ruleFamily: CommandCorrectionRuleFamily.ProjectScriptTypo,
                title: $"Fix npm script typo '{scriptName}' -> '{bestScript}'",
                suggestedCommand: suggested,
                actionKind: "InsertCommand",
                risk: CommandRiskLevel.Mutating,
                confidence: dist == 1 ? 0.95 : 0.87,
                groundingReason: $"Script '{bestScript}' is declared in this workspace's package.json (exact case-sensitive match, edit distance {dist}).",
                provenance: CommandKnowledgeProvenance.WorkspaceManifest,
                cwd: cwd,
                redactedCmd: redactedCmd));
        }
    }

    private static void TryAddRuntimeEnvironmentCorrection(
        CommandOutcomeClassificationInput input,
        string rawCmd,
        CommandOutcomeRecord outcome,
        List<TokenSpan> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        string root = tokens[0].Text.ToLowerInvariant();
        if (outcome.ErrorCategory is CommandErrorCategory.PythonImportFailure or CommandErrorCategory.CommandNotFound &&
            root is "python" or "python3" or "pytest" or "pip" &&
            input.RuntimeBinding?.IsUlvoBound == true &&
            input.RuntimeBinding.State == RuntimeResolutionState.Resolved &&
            input.UlvoProviderAvailable)
        {
            string suggested = $"ulvo exec -- {rawCmd}";
            results.Add(BuildCandidate(
                input,
                correctionId: "corr-runtime-ulvo-exec",
                ruleFamily: CommandCorrectionRuleFamily.RuntimeOrEnvironmentMismatch,
                title: "Run inside verified ULVO-bound project runtime",
                suggestedCommand: suggested,
                actionKind: "InsertCommand",
                risk: CommandRiskLevel.Mutating,
                confidence: 0.86,
                groundingReason: "Current workspace has a verified ULVO runtime binding; running via 'ulvo exec --' uses the bound environment.",
                provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
                cwd: cwd,
                redactedCmd: redactedCmd,
                providerCapabilityOverride: "ulvo"));
        }
    }

    private static void TryAddDidYouMeanCorrection(
        CommandOutcomeClassificationInput input,
        string rawCmd,
        string snippet,
        List<TokenSpan> tokens,
        CommandToolSpec? tool,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (string.IsNullOrWhiteSpace(snippet) || tokens.Count < 2)
            return;

        Match m = GitSimilarCommandRegex.Match(snippet);
        if (!m.Success)
            m = GenericDidYouMeanRegex.Match(snippet);
        if (!m.Success)
            return;

        string suggestedSub = m.Groups[1].Value.Trim();
        if (string.IsNullOrWhiteSpace(suggestedSub) || !IsSafeToken(suggestedSub))
            return;

        CommandSubcommandSpec? verified = null;
        // Validate against catalog if tool is known to prevent untrusted/hallucinated injection.
        if (tool is not null && tool.Subcommands.Count > 0)
        {
            verified = tool.Subcommands.FirstOrDefault(s =>
                s.Path.Count > 0 && string.Equals(s.Path[0], suggestedSub, StringComparison.OrdinalIgnoreCase));
            if (verified is null || verified.Risk == CommandRiskLevel.Destructive)
                return;
        }

        string suggested = ReplaceTokenSpan(rawCmd, tokens[1], suggestedSub);
        CommandRiskLevel risk = ClassifyCommandRisk(tool, tokens, subOverride: verified, replacedOption: null);
        results.Add(BuildCandidate(
            input,
            correctionId: $"corr-dym-{tokens[0].Text.ToLowerInvariant()}-{suggestedSub}",
            ruleFamily: CommandCorrectionRuleFamily.ToolDidYouMeanOutput,
            title: $"Apply verified tool suggestion '{suggestedSub}'",
            suggestedCommand: suggested,
            actionKind: "InsertCommand",
            risk: risk,
            confidence: 0.94,
            groundingReason: $"Tool output suggested '{suggestedSub}' and WorkCtl validated it against known safe syntax.",
            provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
            cwd: cwd,
            redactedCmd: redactedCmd));
    }

    private static void TryAddVerifiedSafeRecovery(
        CommandOutcomeClassificationInput input,
        string snippet,
        string rawCmd,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (string.IsNullOrWhiteSpace(snippet))
            return;

        // Git: "The current branch <x> has no upstream branch. To push the current branch and set the remote as upstream, use\n git push --set-upstream origin <x>"
        if (snippet.Contains("has no upstream branch", StringComparison.OrdinalIgnoreCase))
        {
            Match m = GitUpstreamBranchRegex.Match(snippet);
            if (m.Success)
            {
                string remote = m.Groups[1].Value;
                string branch = m.Groups[2].Value;
                if (IsSafeGitRef(remote) && IsSafeGitRef(branch))
                {
                    string suggested = $"git push --set-upstream {remote} {branch}";
                    results.Add(BuildCandidate(
                        input,
                        correctionId: "corr-git-set-upstream",
                        ruleFamily: CommandCorrectionRuleFamily.VerifiedSafeRecovery,
                        title: $"Set upstream branch '{remote}/{branch}' and push",
                        suggestedCommand: suggested,
                        actionKind: "InsertCommand",
                        risk: CommandRiskLevel.Mutating,
                        confidence: 0.95,
                        groundingReason: "Grounded in Git's own upstream-branch diagnostic; insert-only and requires explicit user execution.",
                        provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
                        cwd: cwd,
                        redactedCmd: redactedCmd));
                }
            }
        }
    }

    private readonly record struct TokenSpan(string Text, int Start, int Length);

    private static List<TokenSpan> TokenizeWithSpans(string command)
    {
        var tokens = new List<TokenSpan>();
        if (string.IsNullOrWhiteSpace(command)) return tokens;

        int i = 0;
        while (i < command.Length)
        {
            while (i < command.Length && char.IsWhiteSpace(command[i])) i++;
            if (i >= command.Length) break;

            int start = i;
            if (command[i] is '"' or '\'')
            {
                char quote = command[i++];
                while (i < command.Length && command[i] != quote) i++;
                if (i < command.Length) i++;
                tokens.Add(new TokenSpan(command[start..i], start, i - start));
            }
            else
            {
                while (i < command.Length && !char.IsWhiteSpace(command[i])) i++;
                tokens.Add(new TokenSpan(command[start..i], start, i - start));
            }
        }
        return tokens;
    }

    private static string ReplaceTokenSpan(string rawCommand, TokenSpan span, string replacement) =>
        string.Concat(rawCommand.AsSpan(0, span.Start), replacement, rawCommand.AsSpan(span.Start + span.Length));

    private static string ReplaceTokenSpans(string rawCommand, IReadOnlyList<(TokenSpan Span, string Replacement)> replacements)
    {
        if (replacements.Count == 0)
            return rawCommand;
        if (replacements.Count == 1)
            return ReplaceTokenSpan(rawCommand, replacements[0].Span, replacements[0].Replacement);

        // Apply from right to left so earlier spans remain valid.
        string result = rawCommand;
        foreach ((TokenSpan span, string repl) in replacements.OrderByDescending(r => r.Span.Start))
        {
            result = ReplaceTokenSpan(result, span, repl);
        }
        return result;
    }

    /// <summary>
    /// Computes honest, conservative risk classification for a suggested command correction (NI-05).
    /// Never labels shutdown, mutating subcommands/options, or unknown mutating operations as ReadOnly.
    /// </summary>
    private static CommandRiskLevel ClassifyCommandRisk(
        CommandToolSpec? tool,
        List<TokenSpan> tokens,
        CommandSubcommandSpec? subOverride,
        CommandOptionSpec? replacedOption)
    {
        if (tool is null)
            return CommandRiskLevel.Mutating;

        if (string.Equals(tool.ToolId, "shutdown", StringComparison.OrdinalIgnoreCase))
            return CommandRiskLevel.Destructive;

        CommandRiskLevel risk = CommandRiskLevel.ReadOnly;

        if (replacedOption is not null && replacedOption.Risk > risk)
            risk = replacedOption.Risk;

        CommandSubcommandSpec? sub = subOverride;
        if (sub is null && tokens.Count >= 2 && tool.Subcommands.Count > 0)
        {
            sub = tool.Subcommands.FirstOrDefault(s =>
                s.Path.Count == 2 &&
                tokens.Count >= 3 &&
                string.Equals(s.Path[0], tokens[1].Text, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.Path[1], tokens[2].Text, StringComparison.OrdinalIgnoreCase))
                ?? tool.Subcommands.FirstOrDefault(s =>
                s.Path.Count == 1 &&
                string.Equals(s.Path[0], tokens[1].Text, StringComparison.OrdinalIgnoreCase));
        }

        if (sub is not null)
        {
            if (sub.Risk > risk)
                risk = sub.Risk;
        }
        else if (tool.Subcommands.Count > 0 && tokens.Count >= 2 && !tokens[1].Text.StartsWith('-') && !tokens[1].Text.StartsWith('/'))
        {
            // Unknown/unverified subcommand on a multi-subcommand tool: conservatively treat as Mutating, never ReadOnly.
            if (risk < CommandRiskLevel.Mutating)
                risk = CommandRiskLevel.Mutating;
        }

        // Also inspect any catalog-matched flags already present on the command line.
        List<CommandOptionSpec> allOpts = CollectToolOptionsForTokens(tool, tokens);
        for (int i = 1; i < tokens.Count; i++)
        {
            string tok = tokens[i].Text;
            if (!tok.StartsWith('-') && !tok.StartsWith('/'))
                continue;
            CommandOptionSpec? opt = allOpts.FirstOrDefault(o =>
                string.Equals(o.Name, tok, StringComparison.OrdinalIgnoreCase) ||
                o.Aliases.Any(a => string.Equals(a, tok, StringComparison.OrdinalIgnoreCase)));
            if (opt is not null && opt.Risk > risk)
                risk = opt.Risk;
        }

        return risk;
    }

    private static List<CommandOptionSpec> CollectToolOptionsForTokens(CommandToolSpec tool, List<TokenSpan> tokens)
    {
        var opts = new List<CommandOptionSpec>(tool.GlobalOptions);
        if (tokens.Count >= 2)
        {
            CommandSubcommandSpec? sub = tool.Subcommands.FirstOrDefault(s =>
                s.Path.Count == 1 && string.Equals(s.Path[0], tokens[1].Text, StringComparison.OrdinalIgnoreCase));
            if (sub is null && tokens.Count >= 3)
            {
                sub = tool.Subcommands.FirstOrDefault(s =>
                    s.Path.Count == 2 &&
                    string.Equals(s.Path[0], tokens[1].Text, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.Path[1], tokens[2].Text, StringComparison.OrdinalIgnoreCase));
            }
            if (sub is not null)
                opts.AddRange(sub.Options);
        }
        return opts;
    }

    private static bool TryFindUniqueClosest(
        string input,
        IEnumerable<string> candidates,
        out string best,
        out int bestDistance,
        bool caseSensitive = false)
    {
        best = string.Empty;
        bestDistance = int.MaxValue;
        int maxDist = input.Length <= 3 ? 1 : 2;
        string normalizedInput = caseSensitive ? input : input.ToLowerInvariant();
        StringComparison eqComparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int ties = 0;

        foreach (string cand in candidates)
        {
            if (string.IsNullOrWhiteSpace(cand)) continue;
            if (Math.Abs(cand.Length - input.Length) > maxDist) continue;
            string normalizedCand = caseSensitive ? cand : cand.ToLowerInvariant();
            int d = DamerauLevenshteinDistance(normalizedInput, normalizedCand);
            if (d <= 0 || d > maxDist) continue;
            if (d < bestDistance)
            {
                bestDistance = d;
                best = cand;
                ties = 1;
            }
            else if (d == bestDistance && !string.Equals(best, cand, eqComparison))
            {
                ties++;
            }
        }

        return ties == 1 && !string.IsNullOrEmpty(best);
    }

    /// <summary>
    /// Optimal string alignment (restricted Damerau-Levenshtein) edit distance supporting single adjacent transpositions
    /// (e.g. "stauts" -> "status" has distance 1, "gti" -> "git" has distance 1).
    /// </summary>
    public static int DamerauLevenshteinDistance(string a, string b)
    {
        int n = a.Length;
        int m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;

        var d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int del = d[i - 1, j] + 1;
                int ins = d[i, j - 1] + 1;
                int sub = d[i - 1, j - 1] + cost;
                int min = Math.Min(Math.Min(del, ins), sub);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    min = Math.Min(min, d[i - 2, j - 2] + cost);
                }
                d[i, j] = min;
            }
        }
        return d[n, m];
    }

    private static bool IsSafeToken(string tok)
    {
        if (tok.Length is < 1 or > 64) return false;
        foreach (char c in tok)
        {
            if (!(char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
                return false;
        }
        return true;
    }

    private static bool IsSafeGitRef(string r)
    {
        if (r.Length is < 1 or > 128 || r.Contains("..")) return false;
        foreach (char c in r)
        {
            if (!(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/'))
                return false;
        }
        return true;
    }
}
