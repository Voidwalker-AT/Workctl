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
    bool AutoExecute = false);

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
        string? cwd = input.WorkspaceFacts?.RootDirectory ?? input.ProjectRoot;
        var results = new List<CommandCorrectionCandidate>(4);

        // Family J: Verified safe recovery (e.g., git push --set-upstream origin <branch>)
        TryAddVerifiedSafeRecovery(input, snippet, rawCmd, redactedCmd, cwd, results);

        // Tokenize command if available
        List<string> tokens = TokenizeSimple(rawCmd);
        if (tokens.Count > 0)
        {
            string rootToken = tokens[0];
            CommandToolSpec? resolvedTool = CommandKnowledgeCatalog.FindTool(rootToken);

            // Family I: Provider / tool "did you mean" output parsing (validated against catalog/safe tokens)
            TryAddDidYouMeanCorrection(input, snippet, tokens, resolvedTool, redactedCmd, cwd, results);

            if (resolvedTool is null)
            {
                // Family A: Executable / command-name typo
                TryAddExecutableTypoCorrection(input, tokens, redactedCmd, cwd, results);
            }
            else
            {
                // Family D: Shell / option format mismatch (-s / --s on slash tools like shutdown/ipconfig, or /s on dash tools)
                TryAddOptionFormatMismatchCorrection(input, resolvedTool, tokens, redactedCmd, cwd, results);

                // Family E: Missing required argument / incomplete option (explain-only; never fabricates values)
                TryAddMissingRequiredArgumentGuidance(input, resolvedTool, tokens, snippet, redactedCmd, cwd, results);

                // Family B: Subcommand typo
                TryAddSubcommandTypoCorrection(input, resolvedTool, tokens, redactedCmd, cwd, results);

                // Family C: Flag / option typo
                TryAddFlagTypoCorrection(input, resolvedTool, tokens, redactedCmd, cwd, results);

                // Family G: Project script typo (npm run <script>)
                TryAddProjectScriptTypoCorrection(input, resolvedTool, tokens, redactedCmd, cwd, results);
            }

            // Family F: Path / directory / file typo (bounded local directory check)
            TryAddPathTypoCorrection(input, tokens, redactedCmd, cwd, results);

            // Family H: Runtime / environment / provider mismatch
            TryAddRuntimeEnvironmentCorrection(input, outcome, tokens, redactedCmd, cwd, results);
        }

        // Deduplicate by SuggestedCommand + RuleFamily, enforce AutoExecute=false, cap at 3 best candidates.
        var deduped = new List<CommandCorrectionCandidate>(results.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CommandCorrectionCandidate c in results.OrderByDescending(x => x.Confidence))
        {
            string key = $"{c.ActionKind}|{c.SuggestedCommand ?? c.Title}";
            if (!seen.Add(key))
                continue;
            // Hard invariant: never allow AutoExecute=true or destructive unrequested /f injection.
            if (c.AutoExecute)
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
        string? currentWorkingDirectory)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.AutoExecute)
            return new(false, "Blocked: command corrections are strictly insert/copy-only and never auto-execute.");

        if (string.IsNullOrWhiteSpace(currentSessionId) ||
            !string.Equals(candidate.SessionId, currentSessionId, StringComparison.OrdinalIgnoreCase))
            return new(false, "Blocked: terminal session changed since this correction was generated.");

        if (string.IsNullOrWhiteSpace(currentWorkspaceId) ||
            !string.Equals(candidate.WorkspaceId, currentWorkspaceId, StringComparison.OrdinalIgnoreCase))
            return new(false, "Blocked: active workspace changed since this correction was generated.");

        if (candidate.ContextGeneration != currentContextGeneration)
            return new(false, "Blocked: session context generation is stale; rerun or inspect current directory first.");

        if (!string.IsNullOrWhiteSpace(candidate.WorkingDirectory) &&
            !string.IsNullOrWhiteSpace(currentWorkingDirectory) &&
            !string.Equals(
                Path.GetFullPath(candidate.WorkingDirectory).TrimEnd('\\', '/'),
                Path.GetFullPath(currentWorkingDirectory).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "Blocked: working directory changed since this correction was generated.");
        }

        return new(true, "Verified current session, workspace, context generation, and working directory.");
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
            (lower.StartsWith("shutdown", StringComparison.Ordinal) && lower.Contains("/f")))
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

    private static void TryAddExecutableTypoCorrection(
        CommandOutcomeClassificationInput input,
        List<string> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        string root = tokens[0];
        if (root.Length < 2 || root.Contains('\\') || root.Contains('/'))
            return;

        // Well-known quick transposition (e.g., sl -> ls) plus catalog tool IDs and aliases.
        var candidates = new List<(string Name, int Distance, CommandRiskLevel Risk)>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (CommandToolSpec tool in CommandKnowledgeCatalog.All)
        {
            ConsiderName(tool.ToolId, CommandRiskLevel.ReadOnly);
            foreach (string alias in tool.Aliases)
            {
                if (!alias.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    ConsiderName(alias, CommandRiskLevel.ReadOnly);
            }
        }

        void ConsiderName(string candidateName, CommandRiskLevel risk)
        {
            if (!seenNames.Add(candidateName))
                return;
            if (Math.Abs(candidateName.Length - root.Length) > 2)
                return;
            int maxDist = root.Length <= 3 ? 1 : 2;
            int dist = DamerauLevenshteinDistance(root.ToLowerInvariant(), candidateName.ToLowerInvariant());
            if (dist > 0 && dist <= maxDist)
                candidates.Add((candidateName, dist, risk));
        }

        if (candidates.Count == 0)
            return;

        candidates.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        // Abstain on ambiguous ties at minimum distance unless a following subcommand uniquely disambiguates one tool.
        int bestDist = candidates[0].Distance;
        var bestMatches = candidates.Where(c => c.Distance == bestDist).ToList();
        if (bestMatches.Count > 1 && tokens.Count >= 2)
        {
            string nextTok = tokens[1];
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
        string suggested = RebuildCommand(fixedRoot, tokens.Skip(1));
        CommandRiskLevel risk = string.Equals(fixedRoot, "shutdown", StringComparison.OrdinalIgnoreCase)
            ? CommandRiskLevel.Destructive
            : CommandRiskLevel.ReadOnly;

        results.Add(new CommandCorrectionCandidate(
            CorrectionId: $"corr-exe-{fixedRoot.ToLowerInvariant()}",
            RuleFamily: CommandCorrectionRuleFamily.ExecutableTypo,
            Title: $"Fix command typo '{root}' -> '{fixedRoot}'",
            SuggestedCommand: suggested,
            ActionKind: "InsertCommand",
            Risk: risk,
            Confidence: bestDist == 1 ? 0.94 : 0.84,
            GroundingReason: $"'{fixedRoot}' is the unique verified command in WorkCtl's catalog within edit distance {bestDist} of '{root}'.",
            Provenance: CommandKnowledgeProvenance.BuiltInContract,
            SessionId: input.SessionId,
            WorkspaceId: input.WorkspaceId,
            ContextGeneration: input.ContextGeneration,
            WorkingDirectory: cwd,
            OriginalCommandRedacted: redactedCmd,
            RequiresConfirmation: risk == CommandRiskLevel.Destructive,
            AutoExecute: false));
    }

    private static void TryAddSubcommandTypoCorrection(
        CommandOutcomeClassificationInput input,
        CommandToolSpec tool,
        List<string> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (tool.Subcommands.Count == 0 || tokens.Count < 2)
            return;

        string subToken = tokens[1];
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
            if (tokens.Count >= 3 && !tokens[2].StartsWith('-') && !tokens[2].StartsWith('/'))
            {
                string secondTok = tokens[2];
                var secondSegments = tool.Subcommands
                    .Where(s => s.Path.Count > 1 && string.Equals(s.Path[0], subToken, StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.Path[1])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (secondSegments.Count > 0 && !secondSegments.Contains(secondTok, StringComparer.OrdinalIgnoreCase))
                {
                    if (TryFindUniqueClosest(secondTok, secondSegments, out string bestSecond, out int dist2))
                    {
                        var rebuilt = new List<string>(tokens);
                        rebuilt[2] = bestSecond;
                        string suggested2 = string.Join(" ", rebuilt);
                        results.Add(new CommandCorrectionCandidate(
                            CorrectionId: $"corr-sub2-{tool.ToolId}-{bestSecond}",
                            RuleFamily: CommandCorrectionRuleFamily.SubcommandTypo,
                            Title: $"Fix subcommand typo '{secondTok}' -> '{bestSecond}'",
                            SuggestedCommand: suggested2,
                            ActionKind: "InsertCommand",
                            Risk: CommandRiskLevel.ReadOnly,
                            Confidence: dist2 == 1 ? 0.93 : 0.85,
                            GroundingReason: $"'{tool.ToolId} {subToken} {bestSecond}' is a verified subcommand in WorkCtl's catalog (edit distance {dist2}).",
                            Provenance: tool.Provenance,
                            SessionId: input.SessionId,
                            WorkspaceId: input.WorkspaceId,
                            ContextGeneration: input.ContextGeneration,
                            WorkingDirectory: cwd,
                            OriginalCommandRedacted: redactedCmd,
                            AutoExecute: false));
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

            var rebuilt = new List<string>(tokens);
            rebuilt[1] = bestSub;
            string suggested = string.Join(" ", rebuilt);
            results.Add(new CommandCorrectionCandidate(
                CorrectionId: $"corr-sub-{tool.ToolId}-{bestSub}",
                RuleFamily: CommandCorrectionRuleFamily.SubcommandTypo,
                Title: $"Fix subcommand typo '{subToken}' -> '{bestSub}'",
                SuggestedCommand: suggested,
                ActionKind: "InsertCommand",
                Risk: matchedSpec?.Risk ?? CommandRiskLevel.ReadOnly,
                Confidence: dist == 1 ? 0.95 : 0.86,
                GroundingReason: $"'{tool.ToolId} {bestSub}' is the unique verified subcommand within edit distance {dist} of '{subToken}'.",
                Provenance: tool.Provenance,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ContextGeneration: input.ContextGeneration,
                WorkingDirectory: cwd,
                OriginalCommandRedacted: redactedCmd,
                AutoExecute: false));
        }
    }

    private static void TryAddFlagTypoCorrection(
        CommandOutcomeClassificationInput input,
        CommandToolSpec tool,
        List<string> tokens,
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
        foreach (CommandOptionSpec opt in allOptions)
        {
            validNames.Add(opt.Name);
            foreach (string a in opt.Aliases) validNames.Add(a);
            if (opt.Risk != CommandRiskLevel.Destructive)
                safeOptionNames.Add(opt.Name);
        }

        bool usesSlash = allOptions.Any(o => o.Name.StartsWith('/'));
        var rebuilt = new List<string>(tokens);
        bool changed = false;
        string? firstBad = null;
        string? firstGood = null;

        for (int i = 1; i < tokens.Count; i++)
        {
            string tok = tokens[i];
            bool isFlag = tok.StartsWith('-') || (usesSlash && tok.StartsWith('/'));
            if (!isFlag || validNames.Contains(tok))
                continue;

            if (TryFindUniqueClosest(tok, safeOptionNames, out string bestOpt, out _))
            {
                rebuilt[i] = bestOpt;
                changed = true;
                firstBad ??= tok;
                firstGood ??= bestOpt;
            }
        }

        if (!changed || firstBad is null || firstGood is null)
            return;

        string suggested = string.Join(" ", rebuilt);
        results.Add(new CommandCorrectionCandidate(
            CorrectionId: $"corr-flag-{tool.ToolId}-{firstGood.TrimStart('-', '/')}",
            RuleFamily: CommandCorrectionRuleFamily.FlagOrOptionTypo,
            Title: $"Fix option typo '{firstBad}' -> '{firstGood}'",
            SuggestedCommand: suggested,
            ActionKind: "InsertCommand",
            Risk: CommandRiskLevel.ReadOnly,
            Confidence: 0.90,
            GroundingReason: $"'{firstGood}' is a verified non-destructive option for '{tool.ToolId}'.",
            Provenance: tool.Provenance,
            SessionId: input.SessionId,
            WorkspaceId: input.WorkspaceId,
            ContextGeneration: input.ContextGeneration,
            WorkingDirectory: cwd,
            OriginalCommandRedacted: redactedCmd,
            AutoExecute: false));
    }

    private static void TryAddOptionFormatMismatchCorrection(
        CommandOutcomeClassificationInput input,
        CommandToolSpec tool,
        List<string> tokens,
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

        var rebuilt = new List<string>(tokens);
        bool changed = false;

        for (int i = 1; i < tokens.Count; i++)
        {
            string tok = tokens[i];
            if (usesSlash && !usesDash && tok.StartsWith('-'))
            {
                string stem = tok.TrimStart('-');
                if (validByStem.TryGetValue(stem, out CommandOptionSpec? match) &&
                    match.Name.StartsWith('/') &&
                    !string.Equals(match.Name, "/f", StringComparison.OrdinalIgnoreCase))
                {
                    rebuilt[i] = match.Name;
                    changed = true;
                }
            }
            else if (usesDash && !usesSlash && tok.StartsWith('/') && tok.Length > 1 && !tok.Contains('\\'))
            {
                string stem = tok.TrimStart('/');
                if (validByStem.TryGetValue(stem, out CommandOptionSpec? match) &&
                    match.Name.StartsWith('-') &&
                    match.Risk != CommandRiskLevel.Destructive)
                {
                    rebuilt[i] = match.Name;
                    changed = true;
                }
            }
        }

        if (!changed)
            return;

        string suggested = string.Join(" ", rebuilt);
        bool isShutdown = string.Equals(tool.ToolId, "shutdown", StringComparison.OrdinalIgnoreCase);
        results.Add(new CommandCorrectionCandidate(
            CorrectionId: $"corr-fmt-{tool.ToolId}",
            RuleFamily: CommandCorrectionRuleFamily.OptionFormatMismatch,
            Title: usesSlash
                ? $"Convert POSIX-style options to Windows '/' switches for '{tool.ToolId}'"
                : $"Convert '/' switch to '{tool.ToolId}' dash option syntax",
            SuggestedCommand: suggested,
            ActionKind: "InsertCommand",
            Risk: isShutdown ? CommandRiskLevel.Destructive : CommandRiskLevel.ReadOnly,
            Confidence: 0.92,
            GroundingReason: $"'{tool.DisplayName}' uses {(usesSlash ? "'/' switches" : "'-'/'--' options")} per verified command grammar.",
            Provenance: tool.Provenance,
            SessionId: input.SessionId,
            WorkspaceId: input.WorkspaceId,
            ContextGeneration: input.ContextGeneration,
            WorkingDirectory: cwd,
            OriginalCommandRedacted: redactedCmd,
            RequiresConfirmation: isShutdown,
            AutoExecute: false));
    }

    private static void TryAddMissingRequiredArgumentGuidance(
        CommandOutcomeClassificationInput input,
        CommandToolSpec tool,
        List<string> tokens,
        string snippet,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (tokens.Count < 2)
            return;

        List<CommandOptionSpec> allOptions = CollectToolOptionsForTokens(tool, tokens);
        string lastTok = tokens[^1];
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

            results.Add(new CommandCorrectionCandidate(
                CorrectionId: $"corr-missing-arg-{tool.ToolId}-{trailingOpt.Name.TrimStart('-', '/')}",
                RuleFamily: CommandCorrectionRuleFamily.MissingRequiredArgument,
                Title: $"Option '{trailingOpt.Name}' requires a {valueHint} value",
                SuggestedCommand: null,
                ActionKind: "ExplainOnly",
                Risk: CommandRiskLevel.ReadOnly,
                Confidence: 0.91,
                GroundingReason: $"{trailingOpt.Description} WorkCtl will not fabricate a {valueHint} value automatically.",
                Provenance: tool.Provenance,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ContextGeneration: input.ContextGeneration,
                WorkingDirectory: cwd,
                OriginalCommandRedacted: redactedCmd,
                AutoExecute: false));
            return;
        }

        Match m = MissingArgOptionRegex.Match(snippet);
        if (m.Success)
        {
            string optName = m.Groups[1].Value;
            results.Add(new CommandCorrectionCandidate(
                CorrectionId: $"corr-missing-arg-msg-{tool.ToolId}",
                RuleFamily: CommandCorrectionRuleFamily.MissingRequiredArgument,
                Title: $"Provide the required value for '{optName}'",
                SuggestedCommand: null,
                ActionKind: "ExplainOnly",
                Risk: CommandRiskLevel.ReadOnly,
                Confidence: 0.82,
                GroundingReason: $"Observed tool output indicates '{optName}' requires an explicit argument value.",
                Provenance: CommandKnowledgeProvenance.Inferred,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ContextGeneration: input.ContextGeneration,
                WorkingDirectory: cwd,
                OriginalCommandRedacted: redactedCmd,
                AutoExecute: false));
        }
    }

    private static void TryAddPathTypoCorrection(
        CommandOutcomeClassificationInput input,
        List<string> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (tokens.Count < 2 || string.IsNullOrWhiteSpace(cwd) || WorkspaceFactsCache.IsNetworkOrUncPath(cwd))
            return;

        string root = tokens[0].ToLowerInvariant();
        if (root is not ("cd" or "set-location" or "sl" or "ls" or "dir" or "get-childitem" or "cat" or "get-content" or "type"))
            return;

        string rawTarget = tokens[^1].Trim('"', '\'');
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
            var rebuilt = new List<string>(tokens);
            rebuilt[^1] = quoted;
            string suggested = string.Join(" ", rebuilt);

            results.Add(new CommandCorrectionCandidate(
                CorrectionId: $"corr-path-{bestLeaf.ToLowerInvariant()}",
                RuleFamily: CommandCorrectionRuleFamily.PathOrDirectoryTypo,
                Title: $"Fix path typo '{leaf}' -> '{bestLeaf}'",
                SuggestedCommand: suggested,
                ActionKind: "InsertCommand",
                Risk: CommandRiskLevel.ReadOnly,
                Confidence: dist == 1 ? 0.93 : 0.84,
                GroundingReason: $"Verified local {(directoriesOnly ? "directory" : "path")} '{bestLeaf}' exists in '{parentDir}' (edit distance {dist}).",
                Provenance: CommandKnowledgeProvenance.WorkspaceManifest,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ContextGeneration: input.ContextGeneration,
                WorkingDirectory: cwd,
                OriginalCommandRedacted: redactedCmd,
                AutoExecute: false));
        }
    }

    private static void TryAddProjectScriptTypoCorrection(
        CommandOutcomeClassificationInput input,
        CommandToolSpec tool,
        List<string> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        if (!string.Equals(tool.ToolId, "npm", StringComparison.OrdinalIgnoreCase) ||
            tokens.Count < 3 ||
            !string.Equals(tokens[1], "run", StringComparison.OrdinalIgnoreCase))
            return;

        IReadOnlyList<string>? declared = input.WorkspaceFacts?.DeclaredActions;
        if (declared is null || declared.Count == 0)
            return;

        string scriptName = tokens[2];
        if (declared.Contains(scriptName, StringComparer.OrdinalIgnoreCase))
            return;

        if (TryFindUniqueClosest(scriptName, declared, out string bestScript, out int dist))
        {
            var rebuilt = new List<string>(tokens);
            rebuilt[2] = bestScript;
            string suggested = string.Join(" ", rebuilt);
            results.Add(new CommandCorrectionCandidate(
                CorrectionId: $"corr-script-{bestScript}",
                RuleFamily: CommandCorrectionRuleFamily.ProjectScriptTypo,
                Title: $"Fix npm script typo '{scriptName}' -> '{bestScript}'",
                SuggestedCommand: suggested,
                ActionKind: "InsertCommand",
                Risk: CommandRiskLevel.Mutating,
                Confidence: dist == 1 ? 0.95 : 0.87,
                GroundingReason: $"Script '{bestScript}' is declared in this workspace's package.json (edit distance {dist}).",
                Provenance: CommandKnowledgeProvenance.WorkspaceManifest,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ContextGeneration: input.ContextGeneration,
                WorkingDirectory: cwd,
                OriginalCommandRedacted: redactedCmd,
                AutoExecute: false));
        }
    }

    private static void TryAddRuntimeEnvironmentCorrection(
        CommandOutcomeClassificationInput input,
        CommandOutcomeRecord outcome,
        List<string> tokens,
        string redactedCmd,
        string? cwd,
        List<CommandCorrectionCandidate> results)
    {
        string root = tokens[0].ToLowerInvariant();
        if (outcome.ErrorCategory is CommandErrorCategory.PythonImportFailure or CommandErrorCategory.CommandNotFound &&
            root is "python" or "python3" or "pytest" or "pip" &&
            input.RuntimeBinding?.IsUlvoBound == true &&
            input.RuntimeBinding.State == RuntimeResolutionState.Resolved &&
            input.UlvoProviderAvailable)
        {
            string suggested = $"ulvo exec -- {string.Join(" ", tokens)}";
            results.Add(new CommandCorrectionCandidate(
                CorrectionId: "corr-runtime-ulvo-exec",
                RuleFamily: CommandCorrectionRuleFamily.RuntimeOrEnvironmentMismatch,
                Title: "Run inside verified ULVO-bound project runtime",
                SuggestedCommand: suggested,
                ActionKind: "InsertCommand",
                Risk: CommandRiskLevel.Mutating,
                Confidence: 0.86,
                GroundingReason: "Current workspace has a verified ULVO runtime binding; running via 'ulvo exec --' uses the bound environment.",
                Provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
                SessionId: input.SessionId,
                WorkspaceId: input.WorkspaceId,
                ContextGeneration: input.ContextGeneration,
                WorkingDirectory: cwd,
                OriginalCommandRedacted: redactedCmd,
                AutoExecute: false));
        }
    }

    private static void TryAddDidYouMeanCorrection(
        CommandOutcomeClassificationInput input,
        string snippet,
        List<string> tokens,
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

        // Validate against catalog if tool is known to prevent untrusted/hallucinated injection.
        if (tool is not null && tool.Subcommands.Count > 0)
        {
            CommandSubcommandSpec? verified = tool.Subcommands.FirstOrDefault(s =>
                s.Path.Count > 0 && string.Equals(s.Path[0], suggestedSub, StringComparison.OrdinalIgnoreCase));
            if (verified is null || verified.Risk == CommandRiskLevel.Destructive)
                return;
        }

        var rebuilt = new List<string>(tokens);
        rebuilt[1] = suggestedSub;
        string suggested = string.Join(" ", rebuilt);
        results.Add(new CommandCorrectionCandidate(
            CorrectionId: $"corr-dym-{tokens[0].ToLowerInvariant()}-{suggestedSub}",
            RuleFamily: CommandCorrectionRuleFamily.ToolDidYouMeanOutput,
            Title: $"Apply verified tool suggestion '{suggestedSub}'",
            SuggestedCommand: suggested,
            ActionKind: "InsertCommand",
            Risk: CommandRiskLevel.ReadOnly,
            Confidence: 0.94,
            GroundingReason: $"Tool output suggested '{suggestedSub}' and WorkCtl validated it against known safe syntax.",
            Provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
            SessionId: input.SessionId,
            WorkspaceId: input.WorkspaceId,
            ContextGeneration: input.ContextGeneration,
            WorkingDirectory: cwd,
            OriginalCommandRedacted: redactedCmd,
            AutoExecute: false));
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
                    results.Add(new CommandCorrectionCandidate(
                        CorrectionId: "corr-git-set-upstream",
                        RuleFamily: CommandCorrectionRuleFamily.VerifiedSafeRecovery,
                        Title: $"Set upstream branch '{remote}/{branch}' and push",
                        SuggestedCommand: suggested,
                        ActionKind: "InsertCommand",
                        Risk: CommandRiskLevel.Mutating,
                        Confidence: 0.95,
                        GroundingReason: "Grounded in Git's own upstream-branch diagnostic; insert-only and requires explicit user execution.",
                        Provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
                        SessionId: input.SessionId,
                        WorkspaceId: input.WorkspaceId,
                        ContextGeneration: input.ContextGeneration,
                        WorkingDirectory: cwd,
                        OriginalCommandRedacted: redactedCmd,
                        RequiresConfirmation: false,
                        AutoExecute: false));
                }
            }
        }
    }

    private static List<CommandOptionSpec> CollectToolOptionsForTokens(CommandToolSpec tool, List<string> tokens)
    {
        var opts = new List<CommandOptionSpec>(tool.GlobalOptions);
        if (tokens.Count >= 2)
        {
            CommandSubcommandSpec? sub = tool.Subcommands.FirstOrDefault(s =>
                s.Path.Count == 1 && string.Equals(s.Path[0], tokens[1], StringComparison.OrdinalIgnoreCase));
            if (sub is null && tokens.Count >= 3)
            {
                sub = tool.Subcommands.FirstOrDefault(s =>
                    s.Path.Count == 2 &&
                    string.Equals(s.Path[0], tokens[1], StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.Path[1], tokens[2], StringComparison.OrdinalIgnoreCase));
            }
            if (sub is not null)
                opts.AddRange(sub.Options);
        }
        return opts;
    }

    private static bool TryFindUniqueClosest(string input, IEnumerable<string> candidates, out string best, out int bestDistance)
    {
        best = string.Empty;
        bestDistance = int.MaxValue;
        int maxDist = input.Length <= 3 ? 1 : 2;
        string lowerInput = input.ToLowerInvariant();
        int ties = 0;

        foreach (string cand in candidates)
        {
            if (string.IsNullOrWhiteSpace(cand)) continue;
            if (Math.Abs(cand.Length - input.Length) > maxDist) continue;
            int d = DamerauLevenshteinDistance(lowerInput, cand.ToLowerInvariant());
            if (d <= 0 || d > maxDist) continue;
            if (d < bestDistance)
            {
                bestDistance = d;
                best = cand;
                ties = 1;
            }
            else if (d == bestDistance && !string.Equals(best, cand, StringComparison.OrdinalIgnoreCase))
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

    private static List<string> TokenizeSimple(string command)
    {
        var tokens = new List<string>();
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
                tokens.Add(command[start..i]);
            }
            else
            {
                while (i < command.Length && !char.IsWhiteSpace(command[i])) i++;
                tokens.Add(command[start..i]);
            }
        }
        return tokens;
    }

    private static string RebuildCommand(string newRoot, IEnumerable<string> rest)
    {
        var parts = new List<string> { newRoot };
        parts.AddRange(rest);
        return string.Join(" ", parts);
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
