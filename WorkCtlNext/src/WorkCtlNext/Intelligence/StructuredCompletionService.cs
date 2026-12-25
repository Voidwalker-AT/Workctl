using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Workspace;

namespace WorkCtlNext.Intelligence;

public enum CompletionShellKind
{
    PowerShell7,
    WindowsPowerShell51,
    Cmd,
    WorkCtlTui
}

public enum CompletionSurfaceMode
{
    Terminal,
    CommandPalette,
    Assistant,
    NativeShell
}

public sealed record StructuredCompletionRequest(
    string CommandBuffer,
    int CursorPosition,
    CompletionShellKind Shell = CompletionShellKind.PowerShell7,
    string? ShellVersion = null,
    string? SessionId = null,
    string? WorkspaceId = null,
    string? TerminalCwd = null,
    string? ActiveProjectId = null,
    string? ActiveProjectRoot = null,
    string? FilesDirectory = null,
    string? SelectedFilePath = null,
    string? EditorTargetFile = null,
    string? VerificationProjectId = null,
    string? VerificationRunId = null,
    long ContextGeneration = 1,
    CompletionSurfaceMode Mode = CompletionSurfaceMode.Terminal,
    int MaxItems = 12,
    IReadOnlyList<ProjectSummary>? KnownProjects = null,
    IReadOnlyList<CapabilityInfo>? Capabilities = null,
    IReadOnlyDictionary<string, CommandToolSpec>? RuntimeToolOverrides = null,
    WorkspaceContextResolution? WorkspaceContext = null,
    bool EnableCommandKnowledge = true,
    bool IncludeWorkspaceContext = true,
    bool EnableContextualRanking = true,
    SessionWorkspaceFacts? WorkspaceFacts = null,
    IReadOnlyList<string>? KnownUtavoProjectIds = null,
    CancellationToken CancellationToken = default);

public sealed record CompletionScoreBreakdown(
    double MatchScore,
    double ContextBoost,
    double WorkspaceBoost,
    double LearningBoost,
    double RiskAdjustment,
    double AvailabilityAdjustment)
{
    public double Total => Math.Round(MatchScore + ContextBoost + WorkspaceBoost + LearningBoost + RiskAdjustment + AvailabilityAdjustment, 2);
}

public sealed record StructuredCompletionCandidate(
    string Label,
    string InsertText,
    int ReplaceStart,
    int ReplaceLength,
    CompletionCategory Category,
    string ToolId,
    double Score,
    CompletionScoreBreakdown Breakdown,
    CommandKnowledgeProvenance Provenance,
    CommandAvailabilityState Availability,
    CommandRiskLevel Risk,
    string Reason,
    string? Description = null,
    string? GhostSuffix = null,
    bool IsDestructive = false);

public sealed record StructuredCompletionResult(
    string CommandBuffer,
    int CursorPosition,
    int ReplaceStart,
    int ReplaceLength,
    string ActivePrefix,
    CompletionShellKind Shell,
    string? InlineGhostSuffix,
    IReadOnlyList<StructuredCompletionCandidate> Candidates,
    long ElapsedMicroseconds,
    bool ContextIsolated);

/// <summary>
/// Unified deterministic structured completion and contextual ranking engine for WorkCtl R7.1.
/// Reuses CommandLineParser, CommandKnowledgeCatalog, WorkspaceContextSnapshot, and opt-in LocalLearningStore.
/// Never auto-executes suggestions, never defaults to destructive commands, and preserves strict context boundaries.
/// </summary>
public sealed class StructuredCompletionService
{
    private readonly LocalLearningStore? _learningStore;
    private readonly Func<bool>? _isLearningEnabled;
    private readonly WorkspaceFactsCache _workspaceFactsCache;
    private readonly Func<IReadOnlyList<(int Pid, string Name)>>? _pidHintsProvider;
    private readonly Func<IReadOnlyList<(int Port, string Protocol, string? ProcessName)>>? _portHintsProvider;
    private readonly Func<IReadOnlyList<(string Value, string Label)>>? _serviceHintsProvider;
    private readonly Func<IReadOnlyList<(string Value, string Label)>>? _gpuHintsProvider;
    private readonly Func<IReadOnlyList<(string Value, string Label)>>? _netInterfaceHintsProvider;
    private readonly Func<IReadOnlyList<(string Value, string Label)>>? _powerPlanHintsProvider;
    private readonly Func<IReadOnlyList<(string Value, string Label)>>? _powerModeHintsProvider;

    public StructuredCompletionService(
        LocalLearningStore? learningStore = null,
        Func<bool>? isLearningEnabled = null,
        WorkspaceFactsCache? workspaceFactsCache = null,
        Func<IReadOnlyList<(int Pid, string Name)>>? pidHintsProvider = null,
        Func<IReadOnlyList<(int Port, string Protocol, string? ProcessName)>>? portHintsProvider = null,
        Func<IReadOnlyList<(string Value, string Label)>>? serviceHintsProvider = null,
        Func<IReadOnlyList<(string Value, string Label)>>? gpuHintsProvider = null,
        Func<IReadOnlyList<(string Value, string Label)>>? netInterfaceHintsProvider = null,
        Func<IReadOnlyList<(string Value, string Label)>>? powerPlanHintsProvider = null,
        Func<IReadOnlyList<(string Value, string Label)>>? powerModeHintsProvider = null)
    {
        _learningStore = learningStore;
        _isLearningEnabled = isLearningEnabled;
        _workspaceFactsCache = workspaceFactsCache ?? new WorkspaceFactsCache();
        _pidHintsProvider = pidHintsProvider;
        _portHintsProvider = portHintsProvider;
        _serviceHintsProvider = serviceHintsProvider;
        _gpuHintsProvider = gpuHintsProvider;
        _netInterfaceHintsProvider = netInterfaceHintsProvider;
        _powerPlanHintsProvider = powerPlanHintsProvider;
        _powerModeHintsProvider = powerModeHintsProvider;
    }

    public StructuredCompletionResult Complete(StructuredCompletionRequest request, IntelligenceSettings? settings)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (settings is null)
            return Complete(request);

        // F-06: When both command knowledge and workspace context intelligence are disabled,
        // emit zero WorkCtl-generated suggestions while preserving native shell authority.
        if (!settings.EnableCommandKnowledge && !settings.EnableWorkspaceContextIntelligence)
        {
            string buf = request.CommandBuffer ?? string.Empty;
            int cur = Math.Clamp(request.CursorPosition, 0, buf.Length);
            return new StructuredCompletionResult(
                CommandBuffer: buf,
                CursorPosition: cur,
                ReplaceStart: cur,
                ReplaceLength: 0,
                ActivePrefix: string.Empty,
                Shell: request.Shell,
                InlineGhostSuffix: null,
                Candidates: [],
                ElapsedMicroseconds: 0,
                ContextIsolated: true);
        }

        StructuredCompletionRequest gated = request with
        {
            EnableCommandKnowledge = request.EnableCommandKnowledge && settings.EnableCommandKnowledge,
            IncludeWorkspaceContext = request.IncludeWorkspaceContext && settings.EnableWorkspaceContextIntelligence,
            EnableContextualRanking = request.EnableContextualRanking && settings.EnableContextualRanking
        };
        return Complete(gated);
    }

    public StructuredCompletionResult Complete(StructuredCompletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        string buffer = request.CommandBuffer ?? string.Empty;
        int cursor = Math.Clamp(request.CursorPosition, 0, buffer.Length);

        (IReadOnlyList<CommandToken> tokens, int activeIndex) = CommandLineParser.TokenizeForCompletion(buffer, cursor);

        int replaceStart;
        int replaceLen;
        string prefix;
        bool isQuotedPrefix = false;

        if (activeIndex >= 0)
        {
            CommandToken tok = tokens[activeIndex];
            replaceStart = tok.StartIndex;
            replaceLen = tok.EndIndex - tok.StartIndex;
            int offsetInside = Math.Clamp(cursor - tok.StartIndex, 0, tok.RawText.Length);
            prefix = tok.RawText[..offsetInside];
            if (prefix.StartsWith('"') || prefix.StartsWith('\''))
            {
                isQuotedPrefix = true;
                prefix = prefix[1..];
            }
        }
        else
        {
            replaceStart = cursor;
            replaceLen = 0;
            prefix = string.Empty;
        }

        // Determine tokens strictly BEFORE the active cursor slot (supports cursor in middle of line!).
        var precedingTokens = new List<string>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (i == activeIndex)
                break;
            if (tokens[i].EndIndex <= cursor)
                precedingTokens.Add(tokens[i].UnquotedText);
        }

        // Also capture all flags already present anywhere on the line (excluding the active token being edited)
        // so duplicate non-repeatable flags and mutually exclusive groups are respected even with cursor in the middle.
        CommandToolSpec? resolvedRootTool = precedingTokens.Count > 0 && request.EnableCommandKnowledge
            ? CommandKnowledgeCatalog.FindTool(precedingTokens[0], request.RuntimeToolOverrides)
            : null;
        bool allowSlashFlags = request.Shell == CompletionShellKind.Cmd || ToolUsesSlashSwitches(resolvedRootTool);

        var existingFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < tokens.Count; i++)
        {
            if (i == activeIndex) continue;
            string t = tokens[i].UnquotedText;
            if (t.StartsWith('-') || (allowSlashFlags && t.StartsWith('/')))
                existingFlags.Add(t);
        }

        var rawCandidates = new List<StructuredCompletionCandidate>();
        bool isCommandPosition = precedingTokens.Count == 0;

        if (isCommandPosition)
        {
            CollectCommandPositionCandidates(prefix, replaceStart, replaceLen, request, rawCandidates);
        }
        else
        {
            CollectArgumentPositionCandidates(precedingTokens, existingFlags, prefix, replaceStart, replaceLen, request, rawCandidates);
        }

        // In NativeShell mode, avoid noisy mid-word substring or fuzzy subsequence matches
        // for short command prefixes (<= 3 chars) or whenever exact/exact-prefix matches exist.
        // Fuzzy Guide/Terminal search remains unaffected.
        if (request.Mode == CompletionSurfaceMode.NativeShell && !string.IsNullOrEmpty(prefix) && rawCandidates.Count > 0)
        {
            bool hasStrictMatch = rawCandidates.Any(c =>
                c.InsertText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                c.Label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (hasStrictMatch || prefix.Length <= 3)
            {
                rawCandidates.RemoveAll(c =>
                    !c.InsertText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    !c.Label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            }
        }

        int maxItems = Math.Clamp(request.MaxItems, 1, 30);
        var bestByKey = new Dictionary<(CompletionCategory, string), StructuredCompletionCandidate>(
            rawCandidates.Count, new CategoryInsertKeyComparer());
        for (int i = 0; i < rawCandidates.Count; i++)
        {
            StructuredCompletionCandidate cand = rawCandidates[i];
            var key = (cand.Category, cand.InsertText);
            if (!bestByKey.TryGetValue(key, out StructuredCompletionCandidate? existing) || cand.Score > existing.Score)
                bestByKey[key] = cand;
        }

        var deduped = new List<StructuredCompletionCandidate>(bestByKey.Count);
        foreach (StructuredCompletionCandidate cand in bestByKey.Values)
            deduped.Add(cand);

        deduped.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = a.IsDestructive.CompareTo(b.IsDestructive);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label);
        });

        if (deduped.Count > maxItems)
            deduped.RemoveRange(maxItems, deduped.Count - maxItems);

        string? inlineGhost = ComputeInlineGhost(buffer, cursor, replaceStart, replaceLen, prefix, isQuotedPrefix, deduped);

        sw.Stop();
        long elapsedUs = (long)(sw.Elapsed.TotalMilliseconds * 1000.0);

        return new StructuredCompletionResult(
            CommandBuffer: buffer,
            CursorPosition: cursor,
            ReplaceStart: replaceStart,
            ReplaceLength: replaceLen,
            ActivePrefix: prefix,
            Shell: request.Shell,
            InlineGhostSuffix: inlineGhost,
            Candidates: deduped,
            ElapsedMicroseconds: elapsedUs,
            ContextIsolated: true);
    }

    public static string ApplyCandidate(StructuredCompletionResult result, StructuredCompletionCandidate candidate)
    {
        string buf = result.CommandBuffer;
        int start = Math.Clamp(candidate.ReplaceStart, 0, buf.Length);
        int end = Math.Clamp(start + candidate.ReplaceLength, start, buf.Length);
        string before = buf[..start];
        string after = buf[end..];
        string insert = candidate.InsertText;

        bool addTrailingSpace = start == 0 && string.IsNullOrEmpty(after) && !insert.EndsWith(' ');
        return before + insert + (addTrailingSpace ? " " : string.Empty) + after;
    }

    public static string QuoteArgumentForShell(string rawValue, CompletionShellKind shell)
    {
        if (string.IsNullOrEmpty(rawValue))
            return rawValue;

        // Strip ASCII control characters (CR/LF/NUL) so a completion candidate can never inject newlines or execute commands.
        string sanitized = rawValue.Any(char.IsControl)
            ? new string(rawValue.Where(c => !char.IsControl(c)).ToArray())
            : rawValue;

        if (string.IsNullOrEmpty(sanitized))
            return sanitized;

        bool needsQuoting = sanitized.Any(static c =>
            char.IsWhiteSpace(c) ||
            c is '&' or '(' or ')' or ';' or '|' or '<' or '>' or '$' or '`' or '"' or '\''
                or ',' or '{' or '}' or '@' or '#' or '%' or '^' or '!' or '~' or '=' or '*' or '?' or '[' or ']'
                or '\u2018' or '\u2019' or '\u201A' or '\u201B' or '\u201C' or '\u201D');

        if (!needsQuoting)
            return sanitized;

        if (shell is CompletionShellKind.PowerShell7 or CompletionShellKind.WindowsPowerShell51)
        {
            // PowerShell treats ASCII single quotes AND Unicode curly single quotes (U+2018..U+201B)
            // as single-quoted string delimiters. Double each to prevent string breakout.
            var sb = new System.Text.StringBuilder(sanitized.Length + 4);
            sb.Append('\'');
            foreach (char c in sanitized)
            {
                sb.Append(c);
                if (c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B')
                    sb.Append(c);
            }
            sb.Append('\'');
            return sb.ToString();
        }

        // CMD and WorkCtlTui: double-quote delimiters (CMD does not treat single quotes as delimiters).
        // Double embedded quotes and escape trailing backslash before closing quote.
        string escaped = sanitized.Replace("\"", "\\\"", StringComparison.Ordinal);
        if (escaped.EndsWith('\\'))
            escaped += "\\";
        return "\"" + escaped + "\"";
    }

    private void CollectCommandPositionCandidates(
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        // 1. Built-in WorkCtl TUI/shell commands (always available as baseline)
        foreach (BuiltInCommandSpec spec in CommandLineParser.BuiltInCommands)
        {
            double match = ScoreTextMatch(spec.Name, prefix);
            if (!string.IsNullOrEmpty(prefix) && match <= 0)
                continue;

            CommandRiskLevel risk = spec.RequiresConfirmation ? CommandRiskLevel.Destructive : (spec.MutatesFilesystem ? CommandRiskLevel.Mutating : CommandRiskLevel.ReadOnly);
            var breakdown = BuildBreakdown(
                matchScore: string.IsNullOrEmpty(prefix) ? 35.0 : match,
                contextBoost: request.EnableContextualRanking && request.Mode == CompletionSurfaceMode.Terminal ? 12.0 : 0.0,
                workspaceBoost: 0.0,
                learningBoost: GetLearningBoost(spec.Name, request, risk, CommandAvailabilityState.Available),
                risk: risk,
                availability: CommandAvailabilityState.Available,
                explicitlyPrefixed: !string.IsNullOrEmpty(prefix),
                enableContextualRanking: request.EnableContextualRanking);

            output.Add(new StructuredCompletionCandidate(
                Label: spec.Name,
                InsertText: spec.Name,
                ReplaceStart: replaceStart,
                ReplaceLength: replaceLen,
                Category: CompletionCategory.Command,
                ToolId: "workctl",
                Score: breakdown.Total,
                Breakdown: breakdown,
                Provenance: CommandKnowledgeProvenance.BuiltInContract,
                Availability: CommandAvailabilityState.Available,
                Risk: risk,
                Reason: "Built-in WorkCtl command",
                Description: spec.Summary,
                IsDestructive: risk == CommandRiskLevel.Destructive));
        }

        // 2. Unified Command Knowledge tools (gated by EnableCommandKnowledge for clean A/B/C/D ablation)
        if (request.EnableCommandKnowledge)
        {
            foreach (CommandToolSpec baseTool in CommandKnowledgeCatalog.All)
            {
                CommandToolSpec tool = request.RuntimeToolOverrides is not null &&
                    request.RuntimeToolOverrides.TryGetValue(baseTool.ToolId, out CommandToolSpec? ov)
                    ? ov
                    : baseTool;

                // Abstain from suggesting unavailable or unsupported tools even when the user typed a matching prefix.
                if (tool.Availability is CommandAvailabilityState.Unavailable or CommandAvailabilityState.Unsupported)
                    continue;
                double match = ScoreTextMatch(tool.ToolId, prefix);
                if (!string.IsNullOrEmpty(prefix) && match <= 0)
                    continue;

                double wsBoost = ComputeToolWorkspaceBoost(tool.ToolId, request);
                double ctxBoost = request.EnableContextualRanking
                    ? (tool.Priority == 1 ? 18.0 : tool.Priority == 2 ? 10.0 : 4.0)
                    : 0.0;

                var breakdown = BuildBreakdown(
                    matchScore: string.IsNullOrEmpty(prefix) ? 40.0 : match,
                    contextBoost: ctxBoost,
                    workspaceBoost: wsBoost,
                    learningBoost: GetLearningBoost(tool.ToolId, request, CommandRiskLevel.ReadOnly, tool.Availability),
                    risk: CommandRiskLevel.ReadOnly,
                    availability: tool.Availability,
                    explicitlyPrefixed: !string.IsNullOrEmpty(prefix),
                    enableContextualRanking: request.EnableContextualRanking);

                string verTag = string.IsNullOrWhiteSpace(tool.VerifiedVersion) ? string.Empty : $" v{tool.VerifiedVersion}";
                output.Add(new StructuredCompletionCandidate(
                    Label: $"{tool.ToolId}{verTag}",
                    InsertText: tool.ToolId,
                    ReplaceStart: replaceStart,
                    ReplaceLength: replaceLen,
                    Category: CompletionCategory.Tool,
                    ToolId: tool.ToolId,
                    Score: breakdown.Total,
                    Breakdown: breakdown,
                    Provenance: tool.Provenance,
                    Availability: tool.Availability,
                    Risk: CommandRiskLevel.ReadOnly,
                    Reason: wsBoost > 0 ? $"Priority {tool.Priority} tool matching workspace context" : $"Priority {tool.Priority} command knowledge",
                    Description: tool.Summary,
                    IsDestructive: false));
            }
        }
    }

    private void CollectArgumentPositionCandidates(
        IReadOnlyList<string> precedingTokens,
        HashSet<string> existingFlags,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        string rootToken = precedingTokens[0];
        CommandToolSpec? tool = request.EnableCommandKnowledge
            ? CommandKnowledgeCatalog.FindTool(rootToken, request.RuntimeToolOverrides)
            : null;

        // If tool is explicitly Unavailable, do not invent subcommands/flags.
        if (tool is not null && tool.Availability is CommandAvailabilityState.Unavailable or CommandAvailabilityState.Unsupported)
            return;

        bool allowSlashFlags = request.Shell == CompletionShellKind.Cmd || ToolUsesSlashSwitches(tool);

        // Extract non-flag subcommand path tokens after the root tool.
        List<string> subTokens = [];
        string? awaitingOptionValueFor = null;
        for (int i = 1; i < precedingTokens.Count; i++)
        {
            string tok = precedingTokens[i];
            if (tok.StartsWith('-') || (allowSlashFlags && tok.StartsWith('/')))
            {
                awaitingOptionValueFor = tok;
            }
            else if (awaitingOptionValueFor is not null && ExpectsOptionValue(tool, subTokens, awaitingOptionValueFor))
            {
                awaitingOptionValueFor = null;
            }
            else
            {
                awaitingOptionValueFor = null;
                subTokens.Add(tok);
            }
        }

        // Case 1: Previous token is an option expecting a specific value (e.g., --color <val>, --project <id>, --cwd <dir>, shutdown /t <sec>).
        if (tool is not null && awaitingOptionValueFor is not null)
        {
            CommandOptionSpec? optSpec = FindOptionSpec(tool, subTokens, awaitingOptionValueFor);
            if (optSpec is not null && optSpec.ValueKind != CommandOptionValueKind.Flag)
            {
                CollectOptionValueCandidates(tool, optSpec, prefix, replaceStart, replaceLen, request, output);
                return;
            }
        }

        bool typingFlag = prefix.StartsWith('-') || (allowSlashFlags && prefix.StartsWith('/'));

        // Case 2: Tool subcommands & options from unified CommandKnowledgeCatalog
        if (tool is not null)
        {
            CommandSubcommandSpec? exactSub = FindExactSubcommand(tool, subTokens);

            if (!typingFlag)
            {
                // Offer matching child subcommands at depth == subTokens.Count
                var offeredSubNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (CommandSubcommandSpec sub in tool.Subcommands)
                {
                    if (sub.Availability is CommandAvailabilityState.Unavailable or CommandAvailabilityState.Unsupported)
                        continue;
                    if (sub.Path.Count <= subTokens.Count)
                        continue;
                    bool pathMatches = true;
                    for (int i = 0; i < subTokens.Count; i++)
                    {
                        if (!string.Equals(sub.Path[i], subTokens[i], StringComparison.OrdinalIgnoreCase))
                        {
                            pathMatches = false;
                            break;
                        }
                    }
                    if (!pathMatches) continue;

                    string nextSegment = sub.Path[subTokens.Count];
                    if (!offeredSubNames.Add(nextSegment)) continue;

                    double match = ScoreTextMatch(nextSegment, prefix);
                    if (!string.IsNullOrEmpty(prefix) && match <= 0)
                        continue;

                    double wsBoost = ComputeSubcommandWorkspaceBoost(tool.ToolId, sub, request);
                    double ctxBoost = request.EnableContextualRanking ? ComputeSubcommandContextBoost(tool.ToolId, sub, request) : 0.0;

                    var breakdown = BuildBreakdown(
                        matchScore: string.IsNullOrEmpty(prefix) ? 55.0 : match,
                        contextBoost: ctxBoost,
                        workspaceBoost: wsBoost,
                        learningBoost: GetLearningBoost($"{tool.ToolId} {sub.FullPath}", request, sub.Risk, sub.Availability),
                        risk: sub.Risk,
                        availability: sub.Availability,
                        explicitlyPrefixed: !string.IsNullOrEmpty(prefix),
                        enableContextualRanking: request.EnableContextualRanking);

                    output.Add(new StructuredCompletionCandidate(
                        Label: nextSegment,
                        InsertText: nextSegment,
                        ReplaceStart: replaceStart,
                        ReplaceLength: replaceLen,
                        Category: CompletionCategory.Command,
                        ToolId: tool.ToolId,
                        Score: breakdown.Total,
                        Breakdown: breakdown,
                        Provenance: sub.Provenance,
                        Availability: sub.Availability,
                        Risk: sub.Risk,
                        Reason: wsBoost > 0 ? $"Subcommand '{sub.FullPath}' matches active workspace" : $"Verified subcommand of {tool.DisplayName}",
                        Description: sub.Summary,
                        IsDestructive: sub.Risk == CommandRiskLevel.Destructive));
                }

                // Offer positional argument completions (project IDs, UTAVO IDs, Git branches, npm scripts, files/dirs in TerminalCwd) when an exact or prefix subcommand matches.
                CommandSubcommandSpec? posSub = exactSub;
                if (posSub is null && subTokens.Count > 0)
                {
                    foreach (CommandSubcommandSpec cand in tool.Subcommands)
                    {
                        if (cand.Path.Count == 0 || cand.Path.Count > subTokens.Count) continue;
                        bool prefixMatch = true;
                        for (int pi = 0; pi < cand.Path.Count; pi++)
                        {
                            if (!string.Equals(cand.Path[pi], subTokens[pi], StringComparison.OrdinalIgnoreCase))
                            {
                                prefixMatch = false;
                                break;
                            }
                        }
                        if (prefixMatch && (posSub is null || cand.Path.Count > posSub.Path.Count))
                            posSub = cand;
                    }
                }
                int posArgIndex = posSub is not null ? subTokens.Count - posSub.Path.Count : -1;
                if (posSub is not null && posArgIndex >= 0 && posArgIndex < posSub.PositionalArgKinds.Count)
                {
                    CommandSubcommandSpec activeSub = posSub;
                    string argKind = activeSub.PositionalArgKinds[posArgIndex];
                    if (string.Equals(argKind, "project", StringComparison.OrdinalIgnoreCase))
                        CollectProjectIdCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (string.Equals(argKind, "utavo_project", StringComparison.OrdinalIgnoreCase))
                        CollectUtavoProjectIdCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (string.Equals(argKind, "branch", StringComparison.OrdinalIgnoreCase))
                        CollectGitBranchCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (tool.ToolId == "npm" && string.Equals(activeSub.FullPath, "run", StringComparison.OrdinalIgnoreCase))
                        CollectDeclaredActionCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (tool.ToolId == "dotnet" && activeSub.FullPath is "build" or "test" or "run")
                        CollectManifestDotnetProjectCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if ((tool.ToolId == "uv" || tool.ToolId == "python") && string.Equals(activeSub.FullPath, "run", StringComparison.OrdinalIgnoreCase))
                        CollectManifestPythonEntryCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (string.Equals(argKind, "pid", StringComparison.OrdinalIgnoreCase))
                        CollectPidHintCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (string.Equals(argKind, "priority_level", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string lvl in new[] { "Idle", "BelowNormal", "Normal", "AboveNormal" })
            {
                double match = string.IsNullOrEmpty(prefix) ? 60.0 : ScoreTextMatch(lvl, prefix);
                if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;
                var breakdown = BuildBreakdown(match, request.EnableContextualRanking ? 10.0 : 0.0, 0.0, 0.0,
                    CommandRiskLevel.Mutating, CommandAvailabilityState.Available, !string.IsNullOrEmpty(prefix), request.EnableContextualRanking);
                output.Add(new StructuredCompletionCandidate(
                    Label: $"{lvl} (priority)",
                    InsertText: lvl,
                    ReplaceStart: replaceStart,
                    ReplaceLength: replaceLen,
                    Category: CompletionCategory.Command,
                    ToolId: tool.ToolId,
                    Score: breakdown.Total,
                    Breakdown: breakdown,
                    Provenance: CommandKnowledgeProvenance.BuiltInContract,
                    Availability: CommandAvailabilityState.Available,
                    Risk: CommandRiskLevel.Mutating,
                    Reason: "Allowed standard-user priority level (High/RealTime disallowed)",
                    Description: $"Set process priority class to {lvl}"));
            }
        }
        else if (string.Equals(argKind, "port", StringComparison.OrdinalIgnoreCase))
                        CollectPortHintCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (string.Equals(argKind, "service_name", StringComparison.OrdinalIgnoreCase))
                        CollectNamedHintCandidates(_serviceHintsProvider, "service", tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (string.Equals(argKind, "gpu_adapter", StringComparison.OrdinalIgnoreCase))
                        CollectNamedHintCandidates(_gpuHintsProvider, "GPU adapter", tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (string.Equals(argKind, "net_interface", StringComparison.OrdinalIgnoreCase))
                        CollectNamedHintCandidates(_netInterfaceHintsProvider, "network interface", tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (string.Equals(argKind, "power_plan", StringComparison.OrdinalIgnoreCase))
                        CollectNamedHintCandidates(_powerPlanHintsProvider, "power plan", tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (string.Equals(argKind, "power_mode", StringComparison.OrdinalIgnoreCase))
                        CollectNamedHintCandidates(_powerModeHintsProvider, "power mode", tool.ToolId, prefix, replaceStart, replaceLen, request, output);
                    else if (argKind is "path" or "directory" or "file")
                        CollectFilesystemCandidates(tool.ToolId, prefix, replaceStart, replaceLen, directoriesOnly: argKind == "directory", request, output);
                }
                else if (exactSub is null &&
                         (string.Equals(tool.ToolId, "Get-ChildItem", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(tool.ToolId, "Get-Content", StringComparison.OrdinalIgnoreCase)))
                {
                    CollectFilesystemCandidates(tool.ToolId, prefix, replaceStart, replaceLen, directoriesOnly: false, request, output);
                }
            }

            // SC11-10: Do not leak global options onto unknown/unsupported subcommand paths (e.g. "workctl fan ").
            bool unknownSubcommandPath = subTokens.Count > 0 && exactSub is null &&
                !tool.Subcommands.Any(s =>
                    s.Availability is not (CommandAvailabilityState.Unavailable or CommandAvailabilityState.Unsupported) &&
                    s.Path.Count > subTokens.Count &&
                    Enumerable.Range(0, subTokens.Count).All(idx => string.Equals(s.Path[idx], subTokens[idx], StringComparison.OrdinalIgnoreCase)));
            if (unknownSubcommandPath)
                return;

            // Collect applicable options (subcommand options + global options) with duplicate & mutual-exclusion guards.
            IEnumerable<CommandOptionSpec> allOptions = exactSub is not null
                ? exactSub.Options.Concat(tool.GlobalOptions)
                : tool.GlobalOptions;

            // Compute already-satisfied mutually exclusive groups and active incompatibility set.
            var usedMutexGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var blockedByExisting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CommandOptionSpec opt in allOptions)
            {
                if (!IsOptionAlreadyUsed(opt, existingFlags)) continue;
                if (!string.IsNullOrWhiteSpace(opt.MutuallyExclusiveGroup))
                    usedMutexGroups.Add(opt.MutuallyExclusiveGroup!);
                if (opt.IncompatibleWith is not null)
                {
                    foreach (string inc in opt.IncompatibleWith)
                        blockedByExisting.Add(inc);
                }
            }

            foreach (CommandOptionSpec opt in allOptions)
            {
                if (opt.Availability is CommandAvailabilityState.Unavailable or CommandAvailabilityState.Unsupported)
                    continue;
                if (!opt.Repeatable && IsOptionAlreadyUsed(opt, existingFlags))
                    continue;
                if (!string.IsNullOrWhiteSpace(opt.MutuallyExclusiveGroup) && usedMutexGroups.Contains(opt.MutuallyExclusiveGroup!))
                    continue;
                if (blockedByExisting.Contains(opt.Name))
                    continue;
                if (opt.IncompatibleWith is not null && opt.IncompatibleWith.Any(existingFlags.Contains))
                    continue;
                if (opt.RequiresAnyOf is { Count: > 0 } && !opt.RequiresAnyOf.Any(existingFlags.Contains))
                    continue;

                if (!typingFlag && !string.IsNullOrEmpty(prefix))
                    continue;

                double match = ScoreTextMatch(opt.Name, prefix);
                if (!string.IsNullOrEmpty(prefix) && match <= 0)
                    continue;

                double ctxBoost = request.EnableContextualRanking
                    ? (typingFlag ? 16.0 : (exactSub is not null && opt.Name == "--json" ? 8.0 : 2.0))
                    : 0.0;

                var breakdown = BuildBreakdown(
                    matchScore: string.IsNullOrEmpty(prefix) ? (typingFlag ? 50.0 : 25.0) : match,
                    contextBoost: ctxBoost,
                    workspaceBoost: 0.0,
                    learningBoost: 0.0,
                    risk: opt.Risk,
                    availability: opt.Availability,
                    explicitlyPrefixed: !string.IsNullOrEmpty(prefix),
                    enableContextualRanking: request.EnableContextualRanking);

                output.Add(new StructuredCompletionCandidate(
                    Label: opt.Name,
                    InsertText: opt.Name,
                    ReplaceStart: replaceStart,
                    ReplaceLength: replaceLen,
                    Category: CompletionCategory.Flag,
                    ToolId: tool.ToolId,
                    Score: breakdown.Total,
                    Breakdown: breakdown,
                    Provenance: tool.Provenance,
                    Availability: opt.Availability,
                    Risk: opt.Risk,
                    Reason: $"Option for {tool.DisplayName}",
                    Description: opt.Description,
                    IsDestructive: opt.Risk == CommandRiskLevel.Destructive));
            }
        }
        else if (!typingFlag)
        {
            // Fallback for built-in commands like cd, ls, preview, project when CommandKnowledgeCatalog doesn't define subcommands.
            string canonical = CommandLineParser.ResolveCanonicalVerb(rootToken) ?? rootToken.ToLowerInvariant();
            if (canonical is "cd" or "ls" or "preview" or "stat" or "rm" or "cp" or "mv")
            {
                CollectFilesystemCandidates(canonical, prefix, replaceStart, replaceLen, directoriesOnly: canonical == "cd", request, output);
            }
            else if (canonical is "project" or "projects")
            {
                CollectProjectIdCandidates(canonical, prefix, replaceStart, replaceLen, request, output);
            }
        }
    }

    private void CollectOptionValueCandidates(
        CommandToolSpec tool,
        CommandOptionSpec opt,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        if (opt.ValueKind == CommandOptionValueKind.Enum && opt.AllowedValues is not null)
        {
            foreach (string val in opt.AllowedValues)
            {
                double match = ScoreTextMatch(val, prefix);
                if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;
                var bd = BuildBreakdown(string.IsNullOrEmpty(prefix) ? 60.0 : match, 10.0, 0.0, 0.0, CommandRiskLevel.ReadOnly, CommandAvailabilityState.Available, !string.IsNullOrEmpty(prefix), request.EnableContextualRanking);
                output.Add(new StructuredCompletionCandidate(val, val, replaceStart, replaceLen, CompletionCategory.Action, tool.ToolId, bd.Total, bd, tool.Provenance, CommandAvailabilityState.Available, CommandRiskLevel.ReadOnly, $"Allowed value for {opt.Name}", opt.Description));
            }
            return;
        }

        if (opt.ValueKind == CommandOptionValueKind.ProjectId)
        {
            CollectProjectIdCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
            return;
        }

        if (opt.ValueKind == CommandOptionValueKind.UtavoProjectId)
        {
            CollectUtavoProjectIdCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
            return;
        }

        if (opt.ValueKind == CommandOptionValueKind.Branch)
        {
            CollectGitBranchCandidates(tool.ToolId, prefix, replaceStart, replaceLen, request, output);
            return;
        }

        if (opt.ValueKind is CommandOptionValueKind.Path or CommandOptionValueKind.Directory or CommandOptionValueKind.File)
        {
            CollectFilesystemCandidates(tool.ToolId, prefix, replaceStart, replaceLen, directoriesOnly: opt.ValueKind == CommandOptionValueKind.Directory, request, output);
        }
    }

    private void CollectProjectIdCandidates(
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (request.IncludeWorkspaceContext && !string.IsNullOrWhiteSpace(request.ActiveProjectId))
        {
            string activeId = request.ActiveProjectId!;
            double match = ScoreTextMatch(activeId, prefix);
            if (string.IsNullOrEmpty(prefix) || match > 0)
            {
                seen.Add(activeId);
                var bd = BuildBreakdown(
                    string.IsNullOrEmpty(prefix) ? 60.0 : match,
                    request.EnableContextualRanking ? 15.0 : 0.0,
                    request.EnableContextualRanking ? 22.0 : 0.0,
                    0.0,
                    CommandRiskLevel.ReadOnly,
                    CommandAvailabilityState.Available,
                    !string.IsNullOrEmpty(prefix),
                    request.EnableContextualRanking);
                string insert = QuoteArgumentForShell(activeId, request.Shell);
                output.Add(new StructuredCompletionCandidate(activeId, insert, replaceStart, replaceLen, CompletionCategory.Project, toolId, bd.Total, bd, CommandKnowledgeProvenance.WorkspaceManifest, CommandAvailabilityState.Available, CommandRiskLevel.ReadOnly, "Active workspace project"));
            }
        }

        if (request.KnownProjects is not null)
        {
            foreach (ProjectSummary proj in request.KnownProjects)
            {
                if (!seen.Add(proj.Id)) continue;
                double match = ScoreTextMatch(proj.Id, prefix);
                if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;

                bool isActive = string.Equals(proj.Id, request.ActiveProjectId, StringComparison.OrdinalIgnoreCase);
                double wsBoost = request.IncludeWorkspaceContext && isActive ? 20.0 : 0.0;
                var bd = BuildBreakdown(
                    string.IsNullOrEmpty(prefix) ? 45.0 : match,
                    request.EnableContextualRanking ? 6.0 : 0.0,
                    wsBoost,
                    0.0,
                    CommandRiskLevel.ReadOnly,
                    proj.Accessible ? CommandAvailabilityState.Available : CommandAvailabilityState.Unavailable,
                    !string.IsNullOrEmpty(prefix),
                    request.EnableContextualRanking);
                string insert = QuoteArgumentForShell(proj.Id, request.Shell);
                output.Add(new StructuredCompletionCandidate(proj.Id, insert, replaceStart, replaceLen, CompletionCategory.Project, toolId, bd.Total, bd, CommandKnowledgeProvenance.WorkspaceManifest, proj.Accessible ? CommandAvailabilityState.Available : CommandAvailabilityState.Unavailable, CommandRiskLevel.ReadOnly, $"Registered project ({proj.Category})", proj.FullPath));
            }
        }
    }

    private void CollectUtavoProjectIdCandidates(
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        // Strict provider authority: NEVER substitute WSCTL project IDs for UTAVO project IDs.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (request.IncludeWorkspaceContext && !string.IsNullOrWhiteSpace(request.VerificationProjectId))
        {
            string activeUtavo = request.VerificationProjectId!;
            double match = ScoreTextMatch(activeUtavo, prefix);
            if ((string.IsNullOrEmpty(prefix) || match > 0) && seen.Add(activeUtavo))
            {
                var bd = BuildBreakdown(
                    string.IsNullOrEmpty(prefix) ? 65.0 : match,
                    request.EnableContextualRanking ? 16.0 : 0.0,
                    request.EnableContextualRanking ? 22.0 : 0.0,
                    0.0,
                    CommandRiskLevel.ReadOnly,
                    CommandAvailabilityState.Available,
                    !string.IsNullOrEmpty(prefix),
                    request.EnableContextualRanking);
                string insert = QuoteArgumentForShell(activeUtavo, request.Shell);
                output.Add(new StructuredCompletionCandidate(activeUtavo, insert, replaceStart, replaceLen, CompletionCategory.Project, toolId, bd.Total, bd, CommandKnowledgeProvenance.VerifiedCliProbe, CommandAvailabilityState.Available, CommandRiskLevel.ReadOnly, "Bound UTAVO verification project ID"));
            }
        }

        if (request.KnownUtavoProjectIds is not null)
        {
            foreach (string utavoId in request.KnownUtavoProjectIds)
            {
                if (string.IsNullOrWhiteSpace(utavoId) || !seen.Add(utavoId)) continue;
                double match = ScoreTextMatch(utavoId, prefix);
                if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;

                var bd = BuildBreakdown(
                    string.IsNullOrEmpty(prefix) ? 48.0 : match,
                    request.EnableContextualRanking ? 8.0 : 0.0,
                    0.0,
                    0.0,
                    CommandRiskLevel.ReadOnly,
                    CommandAvailabilityState.Available,
                    !string.IsNullOrEmpty(prefix),
                    request.EnableContextualRanking);
                string insert = QuoteArgumentForShell(utavoId, request.Shell);
                output.Add(new StructuredCompletionCandidate(utavoId, insert, replaceStart, replaceLen, CompletionCategory.Project, toolId, bd.Total, bd, CommandKnowledgeProvenance.VerifiedCliProbe, CommandAvailabilityState.Available, CommandRiskLevel.ReadOnly, "Registered UTAVO project ID"));
            }
        }
    }

    private void CollectGitBranchCandidates(
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        SessionWorkspaceFacts facts = ResolveWorkspaceFacts(request);
        if (!facts.HasGitRepo || facts.GitBranches.Count == 0)
            return;

        foreach (string branch in facts.GitBranches)
        {
            double match = ScoreTextMatch(branch, prefix);
            if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;

            bool isCurrent = string.Equals(branch, facts.CurrentGitBranch, StringComparison.OrdinalIgnoreCase);
            var bd = BuildBreakdown(
                string.IsNullOrEmpty(prefix) ? 55.0 : match,
                request.EnableContextualRanking ? (isCurrent ? 4.0 : 12.0) : 0.0,
                request.IncludeWorkspaceContext ? 14.0 : 0.0,
                0.0,
                CommandRiskLevel.ReadOnly,
                CommandAvailabilityState.Available,
                !string.IsNullOrEmpty(prefix),
                request.EnableContextualRanking);
            string insert = QuoteArgumentForShell(branch, request.Shell);
            string reason = isCurrent
                ? (facts.IsLinkedWorktree ? "Current Git branch (linked worktree)" : "Current Git branch")
                : (facts.IsLinkedWorktree ? "Local Git branch (linked worktree)" : "Local Git branch");
            output.Add(new StructuredCompletionCandidate(branch, insert, replaceStart, replaceLen, CompletionCategory.Action, toolId, bd.Total, bd, CommandKnowledgeProvenance.WorkspaceManifest, CommandAvailabilityState.Available, CommandRiskLevel.ReadOnly, reason));
        }
    }

    private static bool PassesShortPrefixManifestRule(string target, string prefix)
        => string.IsNullOrEmpty(prefix) ||
           prefix.Length > 3 ||
           target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    private void CollectDeclaredActionCandidates(
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        SessionWorkspaceFacts facts = ResolveWorkspaceFacts(request);
        // Phase 3.1 Sec 16: Preserve exact case-sensitive identity for provider-defined actions (e.g. dev / Dev / DEV)
        // while keeping prefix matching case-insensitive.
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (string action in facts.DeclaredActions)
        {
            if (string.IsNullOrWhiteSpace(action) || !seen.Add(action)) continue;
            if (!PassesShortPrefixManifestRule(action, prefix)) continue;
            double match = ScoreTextMatch(action, prefix);
            if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;

            var bd = BuildBreakdown(
                string.IsNullOrEmpty(prefix) ? 58.0 : match,
                request.EnableContextualRanking ? 10.0 : 0.0,
                request.IncludeWorkspaceContext ? 16.0 : 0.0,
                0.0,
                CommandRiskLevel.Interactive,
                CommandAvailabilityState.Available,
                !string.IsNullOrEmpty(prefix),
                request.EnableContextualRanking);
            string insert = QuoteArgumentForShell(action, request.Shell);
            output.Add(new StructuredCompletionCandidate(action, insert, replaceStart, replaceLen, CompletionCategory.Action, toolId, bd.Total, bd, CommandKnowledgeProvenance.WorkspaceManifest, CommandAvailabilityState.Available, CommandRiskLevel.Interactive, "Declared package.json script"));
        }

        if (facts.ManifestSnapshot is { Capabilities.Count: > 0 } manifest)
        {
            foreach (ProjectDiscoveredCapability cap in manifest.Capabilities)
            {
                if (!string.Equals(cap.RunnerTool, toolId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.IsNullOrWhiteSpace(cap.ActionName) || !seen.Add(cap.ActionName))
                    continue;
                if (!PassesShortPrefixManifestRule(cap.ActionName, prefix)) continue;
                double match = ScoreTextMatch(cap.ActionName, prefix);
                if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;

                var bd = BuildBreakdown(
                    string.IsNullOrEmpty(prefix) ? 58.0 : match,
                    request.EnableContextualRanking ? 10.0 : 0.0,
                    request.IncludeWorkspaceContext ? 16.0 : 0.0,
                    0.0,
                    CommandRiskLevel.Interactive,
                    CommandAvailabilityState.Available,
                    !string.IsNullOrEmpty(prefix),
                    request.EnableContextualRanking);
                string insert = QuoteArgumentForShell(cap.ActionName, request.Shell);
                output.Add(new StructuredCompletionCandidate(cap.ActionName, insert, replaceStart, replaceLen, CompletionCategory.Action, toolId, bd.Total, bd, CommandKnowledgeProvenance.WorkspaceManifest, CommandAvailabilityState.Available, CommandRiskLevel.Interactive, $"Discovered from {cap.SourceManifestFile}"));
            }
        }
    }

    private void CollectManifestDotnetProjectCandidates(
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        SessionWorkspaceFacts facts = ResolveWorkspaceFacts(request);
        ProjectManifestSnapshot? manifest = facts.ManifestSnapshot;
        if (manifest is null || manifest.DotnetProjects.Count == 0)
            return;

        foreach (string projFile in manifest.DotnetProjects)
        {
            if (!PassesShortPrefixManifestRule(projFile, prefix)) continue;
            double match = ScoreTextMatch(projFile, prefix);
            if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;

            var bd = BuildBreakdown(
                string.IsNullOrEmpty(prefix) ? 56.0 : match,
                request.EnableContextualRanking ? 10.0 : 0.0,
                request.IncludeWorkspaceContext ? 16.0 : 0.0,
                0.0,
                CommandRiskLevel.ReadOnly,
                CommandAvailabilityState.Available,
                !string.IsNullOrEmpty(prefix),
                request.EnableContextualRanking);
            string insert = QuoteArgumentForShell(projFile, request.Shell);
            output.Add(new StructuredCompletionCandidate(projFile, insert, replaceStart, replaceLen, CompletionCategory.Action, toolId, bd.Total, bd, CommandKnowledgeProvenance.WorkspaceManifest, CommandAvailabilityState.Available, CommandRiskLevel.ReadOnly, "Discovered .NET project/solution manifest"));
        }
    }

    private void CollectManifestPythonEntryCandidates(
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        SessionWorkspaceFacts facts = ResolveWorkspaceFacts(request);
        ProjectManifestSnapshot? manifest = facts.ManifestSnapshot;
        if (manifest is null || manifest.PythonEntryPoints.Count == 0)
            return;

        foreach (string entry in manifest.PythonEntryPoints)
        {
            if (!PassesShortPrefixManifestRule(entry, prefix)) continue;
            double match = ScoreTextMatch(entry, prefix);
            if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;

            var bd = BuildBreakdown(
                string.IsNullOrEmpty(prefix) ? 56.0 : match,
                request.EnableContextualRanking ? 10.0 : 0.0,
                request.IncludeWorkspaceContext ? 16.0 : 0.0,
                0.0,
                CommandRiskLevel.Interactive,
                CommandAvailabilityState.Available,
                !string.IsNullOrEmpty(prefix),
                request.EnableContextualRanking);
            string insert = QuoteArgumentForShell(entry, request.Shell);
            output.Add(new StructuredCompletionCandidate(entry, insert, replaceStart, replaceLen, CompletionCategory.Action, toolId, bd.Total, bd, CommandKnowledgeProvenance.WorkspaceManifest, CommandAvailabilityState.Available, CommandRiskLevel.Interactive, "Discovered pyproject.toml entry point"));
        }
    }

    /// <summary>
    /// Walks ancestor path components up to stopAtRoot (or drive root) to detect junctions/symlinks.
    /// </summary>
    public static bool HasReparsePointInPath(string fullPath, string? stopAtRoot = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || WorkspaceFactsCache.IsNetworkOrUncPath(fullPath))
            return true;

        try
        {
            string normStop = !string.IsNullOrWhiteSpace(stopAtRoot)
                ? Path.GetFullPath(stopAtRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : string.Empty;

            string? current = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            int guard = 0;
            while (!string.IsNullOrWhiteSpace(current) && ++guard <= 64)
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    FileAttributes attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return true;
                }

                if (!string.IsNullOrEmpty(normStop) &&
                    string.Equals(current, normStop, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                DirectoryInfo? parent = Directory.GetParent(current);
                if (parent is null || string.Equals(parent.FullName, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }
        catch
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// F-01 / F-06: Mandatory privacy and security exclusion check for filesystem completion and intelligence surfaces.
    /// Excludes sensitive files (.env, keys, tokens, credentials, shell history), mandatory security-excluded
    /// directories (.git, .env, .ssh, .aws, .kube, .gnupg, vault, .ulvo-vault, secrets), UNC/network paths,
    /// and reparse points on the target OR any ancestor directory that escape baseRoot or target sensitive locations.
    /// </summary>
    public static bool IsExcludedSensitivePath(string? candidatePath, string? baseRoot = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        string normalized = candidatePath.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        if (WorkspaceFactsCache.IsNetworkOrUncPath(normalized))
            return true;

        if (IsSensitivePathCore(normalized))
            return true;

        try
        {
            string fullPath = Path.GetFullPath(normalized);
            if (IsSensitivePathCore(fullPath))
                return true;

            string? normBase = !string.IsNullOrWhiteSpace(baseRoot)
                ? Path.GetFullPath(baseRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : null;

            // Walk fullPath and every ancestor up to baseRoot (or drive root) checking reparse points.
            string? probe = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            int depthGuard = 0;
            while (!string.IsNullOrWhiteSpace(probe) && ++depthGuard <= 64)
            {
                if (File.Exists(probe) || Directory.Exists(probe))
                {
                    FileAttributes attrs = File.GetAttributes(probe);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        FileSystemInfo? target = Directory.Exists(probe)
                            ? Directory.ResolveLinkTarget(probe, returnFinalTarget: true)
                            : File.ResolveLinkTarget(probe, returnFinalTarget: true);
                        if (target is null)
                            return true;

                        string targetFull = Path.GetFullPath(target.FullName);
                        if (IsSensitivePathCore(targetFull))
                            return true;

                        if (!string.IsNullOrEmpty(normBase))
                        {
                            bool insideBase = string.Equals(targetFull, normBase, StringComparison.OrdinalIgnoreCase)
                                || targetFull.StartsWith(normBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                            if (!insideBase)
                                return true;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(normBase) &&
                    string.Equals(probe, normBase, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                DirectoryInfo? parent = Directory.GetParent(probe);
                if (parent is null || string.Equals(parent.FullName, probe, StringComparison.OrdinalIgnoreCase))
                    break;
                probe = parent.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }
        catch
        {
            // Fail closed if path normalization or reparse inspection fails on a suspicious entry.
            return true;
        }

        return false;
    }

    private static bool IsSensitivePathCore(string path)
    {
        if (WorkCtlNext.Assistant.WorkstationContextBuilder.IsSensitiveFilePath(path))
            return true;

        string[] segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (WorkspaceExclusionPolicy.MandatorySecurityExcludedDirectories.Contains(seg))
                return true;
        }

        string fileName = Path.GetFileName(path.TrimEnd('\\', '/'));
        if (!string.IsNullOrEmpty(fileName))
        {
            string ext = Path.GetExtension(fileName);
            if (!string.IsNullOrEmpty(ext) && WorkspaceExclusionPolicy.SensitiveFileExtensions.Contains(ext))
                return true;

            string lower = fileName.ToLowerInvariant();
            if (lower == ".env" || lower.StartsWith(".env.", StringComparison.Ordinal))
                return true;

            foreach (string token in WorkspaceExclusionPolicy.SensitiveNameTokens)
            {
                if (lower.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private void CollectFilesystemCandidates(
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        bool directoriesOnly,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        // Strict context ownership: filesystem path completion ONLY reads local TerminalCwd (never UNC/network or another project's directory).
        string? baseDir = request.TerminalCwd;
        if (string.IsNullOrWhiteSpace(baseDir) || WorkspaceFactsCache.IsNetworkOrUncPath(baseDir) || !Directory.Exists(baseDir))
            return;

        if (request.CancellationToken.IsCancellationRequested)
            return;

        try
        {
            int safeStart = Math.Clamp(replaceStart, 0, request.CommandBuffer.Length);
            int safeLen = Math.Clamp(replaceLen, 0, request.CommandBuffer.Length - safeStart);
            string rawToken = safeLen > 0
                ? request.CommandBuffer.Substring(safeStart, safeLen)
                : (prefix ?? string.Empty);
            char? openingQuote = rawToken.Length > 0 && (rawToken[0] == '"' || rawToken[0] == '\'')
                ? rawToken[0]
                : null;
            bool hasTrailingClosingQuoteInToken = openingQuote.HasValue && rawToken.Length >= 2 && rawToken[^1] == openingQuote.Value;
            int afterTokenIdx = Math.Clamp(safeStart + safeLen, 0, request.CommandBuffer.Length);
            bool hasFollowingClosingQuote = openingQuote.HasValue
                && !hasTrailingClosingQuoteInToken
                && afterTokenIdx < request.CommandBuffer.Length
                && request.CommandBuffer[afterTokenIdx] == openingQuote.Value;

            // Reject ambiguous/corrupt mid-token unescaped quotes rather than corrupting user input (F-01).
            string innerPrefix = openingQuote.HasValue
                ? (hasTrailingClosingQuoteInToken ? rawToken[1..^1] : rawToken[1..])
                : rawToken;
            if (openingQuote.HasValue && innerPrefix.Contains(openingQuote.Value))
                return;

            string normalizedPrefix = innerPrefix;
            if (WorkspaceFactsCache.IsNetworkOrUncPath(normalizedPrefix))
                return;
            string searchDir = baseDir;
            string leafPrefix = normalizedPrefix;
            string dirPrefix = string.Empty;

            int lastSep = normalizedPrefix.LastIndexOfAny(['\\', '/']);
            if (lastSep >= 0)
            {
                dirPrefix = normalizedPrefix[..(lastSep + 1)];
                leafPrefix = normalizedPrefix[(lastSep + 1)..];
                string combined = Path.IsPathRooted(dirPrefix) ? dirPrefix : Path.Combine(baseDir, dirPrefix);
                if (WorkspaceFactsCache.IsNetworkOrUncPath(combined))
                    return;
                if (Directory.Exists(combined))
                    searchDir = combined;
                else
                    return;
            }

            // F-01/F-06: Never enumerate inside a sensitive/security-excluded directory or escaping reparse target.
            if (IsExcludedSensitivePath(searchDir, baseDir))
                return;

            int count = 0;
            foreach (string entry in Directory.EnumerateFileSystemEntries(searchDir))
            {
                if (request.CancellationToken.IsCancellationRequested || count >= 80) break;

                // F-01: Apply mandatory sensitive-path exclusions BEFORE matching, ranking, or returning.
                if (IsExcludedSensitivePath(entry, baseDir))
                    continue;

                bool isDir = Directory.Exists(entry);
                if (directoriesOnly && !isDir) continue;

                string name = Path.GetFileName(entry);
                if (string.IsNullOrEmpty(name)) continue;

                double match = ScoreTextMatch(name, leafPrefix);
                if (!string.IsNullOrEmpty(leafPrefix) && match <= 0) continue;

                string relValue = dirPrefix + name + (isDir ? Path.DirectorySeparatorChar : string.Empty);
                string quoted;
                if (openingQuote.HasValue)
                {
                    char q = openingQuote.Value;
                    string escaped = q == '\''
                        ? relValue.Replace("'", "''", StringComparison.Ordinal)
                        : (request.Shell is CompletionShellKind.PowerShell7 or CompletionShellKind.WindowsPowerShell51
                            ? relValue.Replace("\"", "`\"", StringComparison.Ordinal)
                            : relValue.Replace("\"", "\\\"", StringComparison.Ordinal));
                    // Preserve opening quote; avoid duplicating an already-present closing quote right after the token.
                    quoted = hasFollowingClosingQuote
                        ? $"{q}{escaped}"
                        : $"{q}{escaped}{q}";
                }
                else
                {
                    quoted = QuoteArgumentForShell(relValue, request.Shell);
                }

                bool isSelectedFile = request.IncludeWorkspaceContext
                    && !string.IsNullOrWhiteSpace(request.SelectedFilePath)
                    && !IsExcludedSensitivePath(request.SelectedFilePath, baseDir)
                    && string.Equals(Path.GetFullPath(entry), Path.GetFullPath(request.SelectedFilePath), StringComparison.OrdinalIgnoreCase);

                var bd = BuildBreakdown(
                    string.IsNullOrEmpty(leafPrefix) ? 45.0 : match,
                    request.EnableContextualRanking ? (isDir ? 6.0 : 4.0) : 0.0,
                    isSelectedFile ? 14.0 : 0.0,
                    0.0,
                    CommandRiskLevel.ReadOnly,
                    CommandAvailabilityState.Available,
                    !string.IsNullOrEmpty(leafPrefix),
                    request.EnableContextualRanking);

                output.Add(new StructuredCompletionCandidate(
                    Label: isDir ? name + "\\" : name,
                    InsertText: quoted,
                    ReplaceStart: replaceStart,
                    ReplaceLength: replaceLen,
                    Category: isDir ? CompletionCategory.Directory : CompletionCategory.File,
                    ToolId: toolId,
                    Score: bd.Total,
                    Breakdown: bd,
                    Provenance: CommandKnowledgeProvenance.WorkspaceManifest,
                    Availability: CommandAvailabilityState.Available,
                    Risk: CommandRiskLevel.ReadOnly,
                    Reason: isSelectedFile ? "Active selected file in terminal CWD" : (isDir ? "Directory in terminal CWD" : "File in terminal CWD")));
                count++;
            }
        }
        catch
        {
            // Bounded read-only failure isolation
        }
    }

    private SessionWorkspaceFacts ResolveWorkspaceFacts(StructuredCompletionRequest request)
    {
        if (!request.IncludeWorkspaceContext)
            return SessionWorkspaceFacts.Empty;

        if (request.WorkspaceFacts is not null)
            return request.WorkspaceFacts;

        string? cwd = request.TerminalCwd ?? request.ActiveProjectRoot;
        if (string.IsNullOrWhiteSpace(cwd) || WorkspaceFactsCache.IsNetworkOrUncPath(cwd))
            return SessionWorkspaceFacts.Empty;

        return _workspaceFactsCache.GetOrScan(cwd, request.CancellationToken);
    }

    private double ComputeToolWorkspaceBoost(string toolId, StructuredCompletionRequest request)
    {
        // F-07 / F-04: Mode C (IncludeWorkspaceContext=true, EnableContextualRanking=false) consumes cached workspace facts
        // without hot-path synchronous filesystem manifest scans.
        if (!request.IncludeWorkspaceContext)
            return 0.0;

        SessionWorkspaceFacts facts = ResolveWorkspaceFacts(request);
        double boost = 0.0;

        if (toolId == "dotnet" && facts.HasDotnetProject)
            boost += 24.0;
        if (toolId == "python" && facts.HasPythonProject)
            boost += 24.0;
        if (toolId is "node" or "npm" && facts.HasNodeProject)
            boost += 24.0;
        if (toolId == "git" && facts.HasGitRepo)
            boost += 18.0;
        if (toolId == "ulvo" && facts.HasUlvoManifest)
            boost += 22.0;
        if (toolId == "utavo" && !string.IsNullOrWhiteSpace(request.VerificationProjectId))
            boost += 26.0;

        return boost;
    }

    private double ComputeSubcommandWorkspaceBoost(string toolId, CommandSubcommandSpec sub, StructuredCompletionRequest request)
    {
        // F-07 / F-04: Workspace-derived boosts belong to Mode C (IncludeWorkspaceContext) via cached SessionWorkspaceFacts.
        if (!request.IncludeWorkspaceContext)
            return 0.0;

        SessionWorkspaceFacts facts = ResolveWorkspaceFacts(request);

        if (toolId == "utavo" && !string.IsNullOrWhiteSpace(request.VerificationProjectId))
        {
            if (sub.FullPath is "verify plan" or "verify list") return 18.0;
            if (sub.FullPath == "verify run") return 10.0;
        }

        if (toolId == "ulvo" && facts.HasUlvoManifest)
        {
            if (sub.FullPath is "inspect" or "project status" or "run") return 16.0;
        }

        if (toolId == "dotnet" && facts.HasDotnetProject)
        {
            if (sub.FullPath is "build" or "test") return 16.0;
        }

        if (toolId == "npm" && facts.HasNodeProject)
        {
            if (sub.FullPath is "test" or "run") return 16.0;
        }

        return 0.0;
    }

    private static double ComputeSubcommandContextBoost(string toolId, CommandSubcommandSpec sub, StructuredCompletionRequest request)
    {
        if (sub.Risk == CommandRiskLevel.ReadOnly)
            return 10.0;
        if (sub.Risk == CommandRiskLevel.Mutating)
            return 4.0;
        return 0.0;
    }

    private double GetLearningBoost(
        string commandStem,
        StructuredCompletionRequest request,
        CommandRiskLevel risk = CommandRiskLevel.ReadOnly,
        CommandAvailabilityState availability = CommandAvailabilityState.Available)
    {
        if (!request.EnableContextualRanking || _learningStore is null)
            return 0.0;
        if (_isLearningEnabled is not null && !_isLearningEnabled())
            return 0.0;
        // Safety & authority invariant: never apply learning or reviewed-preference boosts to
        // destructive, unavailable, unsupported, or deprecated candidates.
        if (risk == CommandRiskLevel.Destructive ||
            availability is CommandAvailabilityState.Unavailable or CommandAvailabilityState.Unsupported or CommandAvailabilityState.Deprecated)
        {
            return 0.0;
        }

        double freqBoost = _learningStore.GetHeuristicFrequencyBoost(commandStem, request.Mode.ToString());
        double approvedBoost = _learningStore.GetApprovedPreferenceBoost(
            commandStem,
            contextKind: request.Mode.ToString(),
            projectScope: request.ActiveProjectId);
        return Math.Min(12.0, freqBoost + approvedBoost);
    }

    private void CollectNamedHintCandidates(
        Func<IReadOnlyList<(string Value, string Label)>>? provider,
        string kindLabel,
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        if (provider is null) return;
        IReadOnlyList<(string Value, string Label)> hints;
        try { hints = provider(); }
        catch { return; }

        foreach (var (val, lbl) in hints)
        {
            double match = string.IsNullOrEmpty(prefix)
                ? 52.0
                : Math.Max(ScoreTextMatch(val, prefix), ScoreTextMatch(lbl, prefix) * 0.85);
            if (!string.IsNullOrEmpty(prefix) && match <= 0) continue;

            var breakdown = BuildBreakdown(
                matchScore: match,
                contextBoost: request.EnableContextualRanking ? 10.0 : 0.0,
                workspaceBoost: 0.0,
                learningBoost: 0.0,
                risk: CommandRiskLevel.ReadOnly,
                availability: CommandAvailabilityState.Available,
                explicitlyPrefixed: !string.IsNullOrEmpty(prefix),
                enableContextualRanking: request.EnableContextualRanking);

            output.Add(new StructuredCompletionCandidate(
                Label: $"{val} ({lbl})",
                InsertText: val,
                ReplaceStart: replaceStart,
                ReplaceLength: replaceLen,
                Category: CompletionCategory.Command,
                ToolId: toolId,
                Score: breakdown.Total,
                Breakdown: breakdown,
                Provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
                Availability: CommandAvailabilityState.Available,
                Risk: CommandRiskLevel.ReadOnly,
                Reason: $"Cached live {kindLabel} hint (non-blocking, monotonic TTL)",
                Description: $"{kindLabel}: {lbl}"));
        }
    }

    private void CollectPidHintCandidates(
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        if (_pidHintsProvider is null) return;
        IReadOnlyList<(int Pid, string Name)> hints;
        try { hints = _pidHintsProvider(); }
        catch { return; }

        foreach (var (pid, name) in hints)
        {
            string pidText = pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            double match = string.IsNullOrEmpty(prefix)
                ? 52.0
                : Math.Max(ScoreTextMatch(pidText, prefix), ScoreTextMatch(name, prefix) * 0.85);
            if (!string.IsNullOrEmpty(prefix) && match <= 0)
                continue;

            var breakdown = BuildBreakdown(
                matchScore: match,
                contextBoost: request.EnableContextualRanking ? 10.0 : 0.0,
                workspaceBoost: 0.0,
                learningBoost: 0.0,
                risk: CommandRiskLevel.ReadOnly,
                availability: CommandAvailabilityState.Available,
                explicitlyPrefixed: !string.IsNullOrEmpty(prefix),
                enableContextualRanking: request.EnableContextualRanking);

            output.Add(new StructuredCompletionCandidate(
                Label: $"{pidText} ({name})",
                InsertText: pidText,
                ReplaceStart: replaceStart,
                ReplaceLength: replaceLen,
                Category: CompletionCategory.Command,
                ToolId: toolId,
                Score: breakdown.Total,
                Breakdown: breakdown,
                Provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
                Availability: CommandAvailabilityState.Available,
                Risk: CommandRiskLevel.ReadOnly,
                Reason: $"Cached live PID hint for '{name}' (non-blocking)",
                Description: $"Process {name} (PID {pidText})"));
        }
    }

    private void CollectPortHintCandidates(
        string toolId,
        string prefix,
        int replaceStart,
        int replaceLen,
        StructuredCompletionRequest request,
        List<StructuredCompletionCandidate> output)
    {
        if (_portHintsProvider is null) return;
        IReadOnlyList<(int Port, string Protocol, string? ProcessName)> hints;
        try { hints = _portHintsProvider(); }
        catch { return; }

        foreach (var (port, proto, procName) in hints)
        {
            string portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            double match = string.IsNullOrEmpty(prefix)
                ? 52.0
                : Math.Max(ScoreTextMatch(portText, prefix), procName is not null ? ScoreTextMatch(procName, prefix) * 0.8 : 0.0);
            if (!string.IsNullOrEmpty(prefix) && match <= 0)
                continue;

            var breakdown = BuildBreakdown(
                matchScore: match,
                contextBoost: request.EnableContextualRanking ? 10.0 : 0.0,
                workspaceBoost: 0.0,
                learningBoost: 0.0,
                risk: CommandRiskLevel.ReadOnly,
                availability: CommandAvailabilityState.Available,
                explicitlyPrefixed: !string.IsNullOrEmpty(prefix),
                enableContextualRanking: request.EnableContextualRanking);

            string ownerLabel = string.IsNullOrWhiteSpace(procName) ? proto : $"{proto} | {procName}";
            output.Add(new StructuredCompletionCandidate(
                Label: $"{portText} ({ownerLabel})",
                InsertText: portText,
                ReplaceStart: replaceStart,
                ReplaceLength: replaceLen,
                Category: CompletionCategory.Command,
                ToolId: toolId,
                Score: breakdown.Total,
                Breakdown: breakdown,
                Provenance: CommandKnowledgeProvenance.VerifiedCliProbe,
                Availability: CommandAvailabilityState.Available,
                Risk: CommandRiskLevel.ReadOnly,
                Reason: $"Cached live listening port hint ({ownerLabel}, non-blocking)",
                Description: $"Port {portText} ({ownerLabel})"));
        }
    }

    private static CompletionScoreBreakdown BuildBreakdown(
        double matchScore,
        double contextBoost,
        double workspaceBoost,
        double learningBoost,
        CommandRiskLevel risk,
        CommandAvailabilityState availability,
        bool explicitlyPrefixed,
        bool enableContextualRanking)
    {
        // Safety invariant: never default to destructive commands; penalize destructive unless explicitly prefixed.
        double riskAdj = risk == CommandRiskLevel.Destructive
            ? (explicitlyPrefixed ? -12.0 : -45.0)
            : 0.0;

        double availAdj = availability switch
        {
            CommandAvailabilityState.Installed => enableContextualRanking ? 6.0 : 0.0,
            CommandAvailabilityState.Available => enableContextualRanking ? 3.0 : 0.0,
            CommandAvailabilityState.Deprecated => -25.0,
            CommandAvailabilityState.Unavailable or CommandAvailabilityState.Unsupported => -60.0,
            _ => 0.0
        };

        return new CompletionScoreBreakdown(
            MatchScore: Math.Round(matchScore, 2),
            ContextBoost: Math.Round(enableContextualRanking ? contextBoost : 0.0, 2),
            WorkspaceBoost: Math.Round(workspaceBoost, 2),
            LearningBoost: Math.Round(enableContextualRanking ? learningBoost : 0.0, 2),
            RiskAdjustment: Math.Round(riskAdj, 2),
            AvailabilityAdjustment: Math.Round(availAdj, 2));
    }

    private static bool ToolUsesSlashSwitches(CommandToolSpec? tool)
    {
        if (tool is null)
            return false;
        foreach (CommandOptionSpec opt in tool.GlobalOptions)
        {
            if (opt.Name.StartsWith('/'))
                return true;
        }
        foreach (CommandSubcommandSpec sub in tool.Subcommands)
        {
            foreach (CommandOptionSpec opt in sub.Options)
            {
                if (opt.Name.StartsWith('/'))
                    return true;
            }
        }
        return false;
    }

    private static CommandSubcommandSpec? FindExactSubcommand(CommandToolSpec tool, List<string> subTokens)
    {
        if (subTokens.Count == 0) return null;
        foreach (CommandSubcommandSpec sub in tool.Subcommands)
        {
            if (sub.Path.Count != subTokens.Count) continue;
            bool match = true;
            for (int i = 0; i < subTokens.Count; i++)
            {
                if (!string.Equals(sub.Path[i], subTokens[i], StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                    break;
                }
            }
            if (match) return sub;
        }
        return null;
    }

    private static bool ExpectsOptionValue(CommandToolSpec? tool, List<string> subTokens, string flagToken)
    {
        CommandOptionSpec? spec = FindOptionSpec(tool, subTokens, flagToken);
        return spec is not null && spec.ValueKind != CommandOptionValueKind.Flag;
    }

    private static CommandOptionSpec? FindOptionSpec(CommandToolSpec? tool, List<string> subTokens, string flagToken)
    {
        if (tool is null) return null;
        CommandSubcommandSpec? exactSub = FindExactSubcommand(tool, subTokens);
        IEnumerable<CommandOptionSpec> opts = exactSub is not null
            ? exactSub.Options.Concat(tool.GlobalOptions)
            : tool.GlobalOptions;

        foreach (CommandOptionSpec opt in opts)
        {
            if (string.Equals(opt.Name, flagToken, StringComparison.OrdinalIgnoreCase) ||
                opt.Aliases.Any(a => string.Equals(a, flagToken, StringComparison.OrdinalIgnoreCase)))
                return opt;
        }
        return null;
    }

    private static bool IsOptionAlreadyUsed(CommandOptionSpec opt, HashSet<string> existingFlags)
    {
        if (existingFlags.Contains(opt.Name)) return true;
        foreach (string alias in opt.Aliases)
        {
            if (existingFlags.Contains(alias)) return true;
        }
        return false;
    }

    private static double ScoreTextMatch(string target, string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
            return 40.0;
        if (string.Equals(target, prefix, StringComparison.OrdinalIgnoreCase))
            return 100.0;
        if (target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return 90.0 - Math.Min(15.0, (target.Length - prefix.Length) * 0.4);
        int idx = target.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx > 0)
            return 65.0 - Math.Min(15.0, idx * 1.2);

        // Fuzzy subsequence match
        int pi = 0;
        int boundaries = 0;
        for (int ti = 0; ti < target.Length && pi < prefix.Length; ti++)
        {
            if (char.ToUpperInvariant(target[ti]) == char.ToUpperInvariant(prefix[pi]))
            {
                if (ti == 0 || !char.IsLetterOrDigit(target[ti - 1]))
                    boundaries++;
                pi++;
            }
        }
        return pi == prefix.Length ? 35.0 + boundaries * 5.0 : 0.0;
    }

    private static string? ComputeInlineGhost(
        string buffer,
        int cursor,
        int replaceStart,
        int replaceLen,
        string prefix,
        bool isQuotedPrefix,
        IReadOnlyList<StructuredCompletionCandidate> items)
    {
        // Only emit inline ghost suffix when cursor is at the end of the line and the top item is non-destructive and available.
        if (cursor != buffer.Length || items.Count == 0 || isQuotedPrefix)
            return null;

        StructuredCompletionCandidate top = items[0];
        if (top.IsDestructive || top.Availability is CommandAvailabilityState.Unavailable or CommandAvailabilityState.Unsupported)
            return null;

        if (!string.IsNullOrEmpty(prefix) &&
            top.InsertText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            top.InsertText.Length > prefix.Length)
        {
            return top.InsertText[prefix.Length..];
        }

        return null;
    }

    private sealed class CategoryInsertKeyComparer : IEqualityComparer<(CompletionCategory Category, string InsertText)>
    {
        public bool Equals((CompletionCategory Category, string InsertText) x, (CompletionCategory Category, string InsertText) y)
        {
            if (x.Category != y.Category)
                return false;
            StringComparison cmp = x.Category == CompletionCategory.Action
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;
            return string.Equals(x.InsertText, y.InsertText, cmp);
        }

        public int GetHashCode((CompletionCategory Category, string InsertText) obj)
        {
            StringComparer cmp = obj.Category == CompletionCategory.Action
                ? StringComparer.Ordinal
                : StringComparer.OrdinalIgnoreCase;
            return HashCode.Combine(obj.Category, cmp.GetHashCode(obj.InsertText));
        }
    }
}
