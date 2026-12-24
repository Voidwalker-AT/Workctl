using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using WorkCtlNext.Workspace;

namespace WorkCtlNext.Assistant;

public sealed record RagDocumentChunk(
    string SourceId,
    string SourceKind,
    string Title,
    string Content,
    string? ProjectScope = null);

public sealed record RagSnippet(
    string SourceId,
    string SourceKind,
    string Title,
    string Content,
    double Bm25Score,
    string? ProjectScope = null);

public sealed record AssistantContextPacket(
    string PacketId,
    DateTimeOffset CreatedUtc,
    string ContextFingerprint,
    string Query,
    string ShellProfile,
    string WorkingDirectory,
    string? ProjectId,
    string? ProjectName,
    string? PaneId,
    long? ContextGeneration,
    int BudgetChars,
    int EstimatedTokens,
    IReadOnlyList<string> StructuredFacts,
    IReadOnlyList<RagSnippet> RetrievedSnippets,
    string? BoundedFileExcerpt,
    int RedactionsApplied,
    string? TruncationSummary,
    string? WindowId = null,
    string? WorkspaceId = null,
    string? SessionId = null,
    string RetrievalRoute = "Adaptive");

/// <summary>
/// Deterministic lightweight token estimator for local small-context models (2K–4K num_ctx).
/// </summary>
public static class AssistantTokenEstimator
{
    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        // Conservative ~3.6 chars/token estimate for mixed English + CLI/code tokens.
        return (int)Math.Ceiling(text.Length / 3.6);
    }

    public static string TruncateToChars(string? text, int maxChars, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(text) || maxChars <= 0)
            return string.Empty;
        if (text.Length <= maxChars)
            return text;
        truncated = true;
        int keep = Math.Max(0, maxChars - 16);
        return text[..keep].TrimEnd() + " [truncated]";
    }
}

/// <summary>
/// Secret-redaction and untrusted-data boundary sanitizer for local AI context packets.
/// Ensures secrets are stripped before entering any prompt and untrusted workspace/terminal
/// text is strictly fenced inside passive data tags.
/// </summary>
public static class AssistantPromptSanitizer
{
    /// <summary>
    /// Delegates to the single authoritative WorkstationContextBuilder.IsSensitiveFilePath policy
    /// so sensitive files are excluded uniformly before retrieval and before model serialization.
    /// </summary>
    public static bool IsSecretFilePath(string? path)
        => WorkstationContextBuilder.IsSensitiveFilePath(path);

    public static string RedactAndSanitizeUntrustedText(string? input, out int redactionCount)
        => SensitiveTextRedactor.RedactAndSanitizeUntrustedText(input, out redactionCount);

    public static string WrapUntrustedData(string sourceLabel, string sanitizedContent)
    {
        string safeLabel = Regex.Replace(sourceLabel ?? "workspace", @"[^A-Za-z0-9._:/\-]", "_");
        return $"<untrusted_workspace_data source=\"{safeLabel}\">\n{sanitizedContent}\n</untrusted_workspace_data>";
    }
}

/// <summary>
/// Pure-C# deterministic Okapi BM25 lexical retriever over GuideCatalog, CommandKnowledgeCatalog,
/// and optional project-scoped bounded document chunks. Zero external dependencies, strict project isolation.
/// </summary>
public static class LightweightBm25Retriever
{
    private static readonly Regex TokenRegex = new(@"[A-Za-z0-9_.\-]+", RegexOptions.Compiled);
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "to", "for", "of", "in", "on", "is", "are", "was", "were",
        "how", "do", "i", "my", "me", "what", "why", "can", "with", "this", "that", "it", "and", "or"
    };

    private static readonly Regex ErrorCodeOrFlagRegex = new(@"^(?:--?[a-z0-9\-]+|[a-z]{1,4}\d{3,5})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RustErrorCodeRegex = new(@"\bE0\d{3}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DotNetErrorCodeRegex = new(@"\b(?:CS|MSB|NU)\d{4}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NodeErrorCodeRegex = new(@"\b(?:TS\d{4}|ERR_MODULE_NOT_FOUND|ENOENT)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> KnownProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "ulvo", "utavo", "workctl", "wsctl", "git", "dotnet", "python", "node", "npm", "cargo", "rust", "pwsh", "winget", "scoop", "rg", "fd"
    };

    private static readonly Dictionary<string, string> RuntimeSpecificToolFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dotnet"] = "dotnet",
        ["csharp"] = "dotnet",
        ["msbuild"] = "dotnet",
        ["nuget"] = "dotnet",
        ["python"] = "python",
        ["pip"] = "python",
        ["pytest"] = "python",
        ["uv"] = "python",
        ["node"] = "node",
        ["npm"] = "node",
        ["pnpm"] = "node",
        ["yarn"] = "node",
        ["npx"] = "node",
        ["cargo"] = "rust",
        ["rust"] = "rust",
        ["rustc"] = "rust",
        ["rustup"] = "rust",
        ["go"] = "go"
    };

    private static HashSet<string> ResolveAllowedRuntimeFamilies(string query, HashSet<string> queryProviders, string? activeRuntimeHint)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(activeRuntimeHint))
        {
            foreach (string part in activeRuntimeHint.Split([',', ';', '+', '/', '|', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (RuntimeSpecificToolFamilies.TryGetValue(part, out string? canonical))
                    allowed.Add(canonical);
            }
        }

        foreach (string qp in queryProviders)
        {
            if (RuntimeSpecificToolFamilies.TryGetValue(qp, out string? canonical))
                allowed.Add(canonical);
        }

        if (RustErrorCodeRegex.IsMatch(query)) allowed.Add("rust");
        if (DotNetErrorCodeRegex.IsMatch(query)) allowed.Add("dotnet");
        if (NodeErrorCodeRegex.IsMatch(query)) allowed.Add("node");

        return allowed;
    }

    private static bool IsIncompatibleRuntimeDocument(RagDocumentChunk doc, HashSet<string> allowedRuntimes)
    {
        if (allowedRuntimes.Count == 0)
            return false;
        // Never filter project-scoped chunks here (project isolation already applied).
        if (!string.IsNullOrWhiteSpace(doc.ProjectScope))
            return false;
        string docFamily = ExtractToolFamily(doc.SourceId);
        // General-purpose tools (git, workctl, wsctl, pwsh, rg, fd, ulvo, utavo, etc.) are always preserved.
        if (!RuntimeSpecificToolFamilies.TryGetValue(docFamily, out string? docRuntime))
            return false;
        return !allowedRuntimes.Contains(docRuntime);
    }

    public static IReadOnlyList<RagSnippet> Retrieve(
        string query,
        string? activeProjectScope = null,
        IEnumerable<RagDocumentChunk>? extraProjectChunks = null,
        int topK = 4,
        double minScore = 0.25,
        string? activeRuntimeHint = null,
        bool suppressDuplicateTools = true)
    {
        if (string.IsNullOrWhiteSpace(query) || topK <= 0)
            return [];

        List<string> queryTerms = Tokenize(query);
        if (queryTerms.Count == 0)
            return [];

        var distinctQueryTerms = queryTerms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var queryProviders = distinctQueryTerms.Where(t => KnownProviders.Contains(t)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> allowedRuntimes = ResolveAllowedRuntimeFamilies(query, queryProviders, activeRuntimeHint);

        var corpus = new List<RagDocumentChunk>(GuideCatalog.All.Count + 64);

        foreach (GuideEntry g in GuideCatalog.All)
        {
            var chunk = new RagDocumentChunk(
                SourceId: $"guide:{g.Id}",
                SourceKind: "GuideCatalog",
                Title: g.Command,
                Content: $"{g.Command} — {g.Summary}. Example: {g.Example}. Category: {g.Category}.",
                ProjectScope: null);
            if (!IsIncompatibleRuntimeDocument(chunk, allowedRuntimes))
                corpus.Add(chunk);
        }

        foreach (CommandToolSpec tool in CommandKnowledgeCatalog.All)
        {
            string subSummary = string.Join("; ", tool.Subcommands.Take(8).Select(s => $"{s.FullPath}: {s.Summary}"));
            var chunk = new RagDocumentChunk(
                SourceId: $"catalog:{tool.ToolId}",
                SourceKind: "CommandKnowledgeCatalog",
                Title: $"{tool.DisplayName} ({tool.ToolId})",
                Content: $"{tool.Summary} Subcommands: {subSummary}",
                ProjectScope: null);
            if (!IsIncompatibleRuntimeDocument(chunk, allowedRuntimes))
                corpus.Add(chunk);
        }

        if (extraProjectChunks is not null)
        {
            foreach (RagDocumentChunk chunk in extraProjectChunks)
            {
                // Strict cross-project isolation: if a chunk has a ProjectScope, only include it when
                // it matches activeProjectScope (never leak Project A excerpts into Project B).
                if (!string.IsNullOrWhiteSpace(chunk.ProjectScope))
                {
                    if (string.IsNullOrWhiteSpace(activeProjectScope) ||
                        !string.Equals(chunk.ProjectScope.Trim(), activeProjectScope.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                if (AssistantPromptSanitizer.IsSecretFilePath(chunk.SourceId))
                {
                    continue;
                }
                corpus.Add(chunk);
            }
        }

        if (corpus.Count == 0)
            return [];

        // Pre-tokenize corpus
        var docTokens = new List<List<string>>(corpus.Count);
        var df = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long totalLen = 0;

        foreach (RagDocumentChunk doc in corpus)
        {
            List<string> toks = Tokenize($"{doc.Title} {doc.Content}");
            docTokens.Add(toks);
            totalLen += toks.Count;
            var seen = new HashSet<string>(toks, StringComparer.OrdinalIgnoreCase);
            foreach (string t in seen)
            {
                df[t] = df.TryGetValue(t, out int c) ? c + 1 : 1;
            }
        }

        double avgdl = Math.Max(1.0, (double)totalLen / corpus.Count);
        const double k1 = 1.5;
        const double b = 0.75;
        int n = corpus.Count;

        var scored = new List<RagSnippet>();
        for (int i = 0; i < corpus.Count; i++)
        {
            List<string> toks = docTokens[i];
            if (toks.Count == 0)
                continue;

            var tf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (string t in toks)
                tf[t] = tf.TryGetValue(t, out int c) ? c + 1 : 1;

            RagDocumentChunk doc = corpus[i];
            double score = 0.0;
            foreach (string qt in distinctQueryTerms)
            {
                if (!tf.TryGetValue(qt, out int freq))
                    continue;
                int docFreq = df.TryGetValue(qt, out int d) ? d : 0;
                double idf = Math.Log(1.0 + (n - docFreq + 0.5) / (docFreq + 0.5));
                double denom = freq + k1 * (1.0 - b + b * (toks.Count / avgdl));
                double termScore = idf * ((freq * (k1 + 1.0)) / denom);

                // Boost exact error-code or flag matches
                if (ErrorCodeOrFlagRegex.IsMatch(qt))
                    termScore *= 1.45;
                score += termScore;
            }

            // Exact provider-name match boost & runtime-mismatch penalty
            string docFamily = ExtractToolFamily(doc.SourceId);
            if (queryProviders.Count > 0)
            {
                if (queryProviders.Contains(docFamily))
                    score += 1.5;
                else if (KnownProviders.Contains(docFamily) && string.IsNullOrWhiteSpace(doc.ProjectScope))
                    score *= 0.35; // Suppress unrelated provider docs when query names a specific provider
            }
            else if (!string.IsNullOrWhiteSpace(activeRuntimeHint) && KnownProviders.Contains(docFamily))
            {
                bool matchesRuntime = string.Equals(docFamily, activeRuntimeHint, StringComparison.OrdinalIgnoreCase) ||
                                      (activeRuntimeHint == "node" && docFamily == "npm") ||
                                      (activeRuntimeHint == "rust" && docFamily == "cargo");
                if (matchesRuntime)
                    score += 0.6;
                else if (docFamily is "dotnet" or "python" or "npm" or "node" or "cargo")
                    score *= 0.3;
            }

            // Boost project-scoped chunks belonging to the active project
            if (!string.IsNullOrWhiteSpace(doc.ProjectScope) &&
                !string.IsNullOrWhiteSpace(activeProjectScope) &&
                string.Equals(doc.ProjectScope.Trim(), activeProjectScope.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                score += 1.25;
            }

            if (score >= minScore)
            {
                scored.Add(new RagSnippet(doc.SourceId, doc.SourceKind, doc.Title, doc.Content, Math.Round(score, 3), doc.ProjectScope));
            }
        }

        IEnumerable<RagSnippet> ordered = scored
            .OrderByDescending(s => s.Bm25Score)
            .ThenBy(s => s.SourceId, StringComparer.OrdinalIgnoreCase);

        if (!suppressDuplicateTools)
            return ordered.Take(topK).ToList();

        var deduped = new List<RagSnippet>(topK);
        var familyCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (RagSnippet item in ordered)
        {
            string family = ExtractToolFamily(item.SourceId);
            int cur = familyCounts.TryGetValue(family, out int cnt) ? cnt : 0;
            if (cur >= 2 && string.IsNullOrWhiteSpace(item.ProjectScope))
                continue;
            deduped.Add(item);
            familyCounts[family] = cur + 1;
            if (deduped.Count >= topK)
                break;
        }
        return deduped;
    }

    private static string ExtractToolFamily(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
            return string.Empty;
        int colon = sourceId.IndexOf(':');
        string rest = colon >= 0 ? sourceId[(colon + 1)..] : sourceId;
        int dot = rest.IndexOf('.');
        return dot >= 0 ? rest[..dot] : rest;
    }

    internal static List<string> Tokenize(string text)
    {
        var result = new List<string>();
        foreach (Match m in TokenRegex.Matches(text))
        {
            string tok = m.Value.ToLowerInvariant();
            if (tok.Length <= 1 || StopWords.Contains(tok))
                continue;
            result.Add(tok);
            // Also split hyphen/dot compounds so "dotnet-build" matches "dotnet" and "build".
            if (tok.Contains('-') || tok.Contains('.') || tok.Contains('_'))
            {
                foreach (string part in tok.Split(['-', '.', '_'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.Length > 1 && !StopWords.Contains(part))
                        result.Add(part);
                }
            }
        }
        return result;
    }
}

/// <summary>
/// Builds an immutable, secret-redacted, token-budgeted AssistantContextPacket
/// and computes its context fingerprint for stale-context invalidation.
/// </summary>
public static class AssistantContextPacketBuilder
{
    public static AssistantContextPacket Build(
        string query,
        WorkstationContextSnapshot context,
        AssistantRequestContext? requestContext = null,
        WorkspaceIndexSnapshot? workspaceIndex = null,
        CommandOutcomeAssessment? latestOutcome = null,
        bool latestOutcomeIsCurrentContext = true,
        bool enableLightweightRag = true,
        int budgetChars = 2000,
        string? rawFileExcerpt = null,
        IEnumerable<RagDocumentChunk>? extraProjectChunks = null,
        AssistantIntent? intentOverride = null,
        bool useLegacyR81BRetrieval = false,
        SessionDevelopmentServiceSnapshot? developmentServices = null)
    {
        int clampedBudget = Math.Clamp(budgetChars, 500, 8000);
        int totalRedactions = 0;
        var truncations = new List<string>();

        string safeQuery = AssistantPromptSanitizer.RedactAndSanitizeUntrustedText(query, out int qRed);
        totalRedactions += qRed;
        AssistantIntent effectiveIntent = intentOverride ?? AssistantIntentClassifier.Classify(safeQuery, context);
        string? runtimeHint = InferRuntimeHint(context);

        var facts = new List<string>
        {
            $"Shell: {context.ShellProfile}",
            $"WorkingDirectory: {context.WorkingDirectory}"
        };

        string? projectId = context.DetectedProjectId ?? context.DetectedProjectName;
        if (!string.IsNullOrWhiteSpace(context.DetectedProjectName))
            facts.Add($"Project: {context.DetectedProjectName} [{context.DetectedProjectCategory}]");

        if (!string.IsNullOrWhiteSpace(context.SelectedFilePath))
        {
            if (AssistantPromptSanitizer.IsSecretFilePath(context.SelectedFilePath))
            {
                facts.Add("SelectedFile: [EXCLUDED_SECRET_FILE]");
                totalRedactions++;
            }
            else
            {
                facts.Add($"SelectedFile: {Path.GetFileName(context.SelectedFilePath)} ({context.SelectedFileExtension})");
            }
        }

        if (context.AvailableTools.Count > 0)
            facts.Add($"AvailableTools: {string.Join(", ", context.AvailableTools.Take(16))}");

        if (workspaceIndex is not null && !string.IsNullOrWhiteSpace(context.WorkingDirectory))
        {
            WorkspaceKnowledgeRecord? matchingRec = workspaceIndex.Records.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(r.Path) &&
                context.WorkingDirectory.StartsWith(r.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            if (matchingRec is not null && !string.IsNullOrWhiteSpace(matchingRec.SourceRevision))
                facts.Add($"GitBranch: {matchingRec.SourceRevision}");
        }

        if (latestOutcome is not null)
        {
            string scopeTag = latestOutcomeIsCurrentContext ? "current_context" : "prior_context";
            string symptom = AssistantPromptSanitizer.RedactAndSanitizeUntrustedText(latestOutcome.Outcome.SymptomSummary, out int sRed);
            totalRedactions += sRed;
            symptom = AssistantTokenEstimator.TruncateToChars(symptom, 240, out bool sTrunc);
            if (sTrunc) truncations.Add("outcome_symptom");
            facts.Add($"LatestOutcome ({scopeTag}): success={latestOutcome.Outcome.ObservedSuccess}, category={latestOutcome.Outcome.ErrorCategory}, certainty={latestOutcome.Outcome.Certainty}, summary={symptom}");
        }

        if (developmentServices is not null && !developmentServices.ObservationUnavailable)
        {
            DevelopmentServiceSurfaceModel svcSurface = DevelopmentServiceSurfacePresenter.BuildSurfaceModel(developmentServices);
            string normCwd = string.IsNullOrWhiteSpace(context.WorkingDirectory)
                ? string.Empty
                : context.WorkingDirectory.Trim().TrimEnd('\\', '/');
            IOrderedEnumerable<DevelopmentServiceCardViewModel> prioritizedLiveServices = svcSurface.LiveServices
                .OrderByDescending(svc =>
                {
                    if (string.IsNullOrEmpty(normCwd) || string.IsNullOrWhiteSpace(svc.ComponentRoot))
                        return 0;
                    string normComp = svc.ComponentRoot.Trim().TrimEnd('\\', '/');
                    if (normComp.Equals(normCwd, StringComparison.OrdinalIgnoreCase) ||
                        normComp.StartsWith(normCwd + "\\", StringComparison.OrdinalIgnoreCase) ||
                        normCwd.StartsWith(normComp + "\\", StringComparison.OrdinalIgnoreCase))
                        return 2;
                    return 0;
                })
                .ThenByDescending(svc => svc.OwnershipConfidence == DevServiceOwnershipConfidence.VerifiedSessionAndEndpoint ? 1 : 0)
                .ThenByDescending(svc => svc.HasPositiveHttpEvidence ? 1 : 0)
                .ThenBy(svc => svc.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(svc => svc.ObservedEndpointLabel, StringComparer.OrdinalIgnoreCase);

            foreach (DevelopmentServiceCardViewModel svc in prioritizedLiveServices.Take(4))
            {
                string safeLine = AssistantPromptSanitizer.RedactAndSanitizeUntrustedText(
                    $"ObservedService: {svc.DisplayName} [{svc.LifecycleBadgeText}] component={svc.ComponentName} runtime={svc.RuntimeLabel} endpoint={svc.ObservedEndpointLabel} ownership={svc.OwnershipConfidence}",
                    out int svcRed);
                totalRedactions += svcRed;
                facts.Add(safeLine);
            }
            foreach (DevelopmentServiceCardViewModel hint in svcSurface.DeclaredHints.Take(2))
            {
                string safeHint = AssistantPromptSanitizer.RedactAndSanitizeUntrustedText(
                    $"DeclaredServiceHint: {hint.DisplayName} [StaticOnly] runtime={hint.RuntimeLabel} endpoint={hint.ObservedEndpointLabel}",
                    out int hintRed);
                totalRedactions += hintRed;
                facts.Add(safeHint);
            }
        }

        int usedChars = facts.Sum(f => f.Length + 2);
        int ragBudget = Math.Max(200, (int)(clampedBudget * 0.55));
        int excerptBudget = Math.Max(0, clampedBudget - usedChars - ragBudget);

        var snippets = new List<RagSnippet>();
        string retrievalRoute = "Disabled";
        if (enableLightweightRag)
        {
            IEnumerable<RagDocumentChunk>? safeExtraChunks = extraProjectChunks?
                .Where(c => !AssistantPromptSanitizer.IsSecretFilePath(c.SourceId));

            IReadOnlyList<RagSnippet> rawHits = Array.Empty<RagSnippet>();
            if (useLegacyR81BRetrieval)
            {
                retrievalRoute = "LegacyR81BBm25";
                rawHits = LightweightBm25Retriever.Retrieve(
                    safeQuery,
                    activeProjectScope: projectId,
                    extraProjectChunks: safeExtraChunks,
                    topK: 4,
                    minScore: 0.25,
                    activeRuntimeHint: null,
                    suppressDuplicateTools: false);
            }
            else if (effectiveIntent is AssistantIntent.Greeting or AssistantIntent.Conversation or AssistantIntent.Unsupported or AssistantIntent.Ambiguous)
            {
                retrievalRoute = "SkippedNoRetrieval";
            }
            else if (effectiveIntent == AssistantIntent.CodeExplanation && !string.IsNullOrWhiteSpace(rawFileExcerpt))
            {
                retrievalRoute = "ExcerptFocused";
                if (safeExtraChunks is not null)
                {
                    var extraList = safeExtraChunks.ToList();
                    if (extraList.Count > 0)
                    {
                        rawHits = LightweightBm25Retriever.Retrieve(
                            safeQuery,
                            activeProjectScope: projectId,
                            extraProjectChunks: extraList,
                            topK: 2,
                            minScore: 1.25,
                            activeRuntimeHint: runtimeHint,
                            suppressDuplicateTools: true)
                            .Where(s => !string.IsNullOrWhiteSpace(s.ProjectScope))
                            .ToList();
                    }
                }
            }
            else if (effectiveIntent is AssistantIntent.Troubleshooting or AssistantIntent.RuntimeDiagnosis or AssistantIntent.VerificationInterpretation)
            {
                retrievalRoute = "HighPrecisionDiagnosis";
                rawHits = LightweightBm25Retriever.Retrieve(
                    safeQuery,
                    activeProjectScope: projectId,
                    extraProjectChunks: safeExtraChunks,
                    topK: 2,
                    minScore: 1.15,
                    activeRuntimeHint: runtimeHint,
                    suppressDuplicateTools: true);
            }
            else
            {
                retrievalRoute = "AdaptiveBm25";
                rawHits = LightweightBm25Retriever.Retrieve(
                    safeQuery,
                    activeProjectScope: projectId,
                    extraProjectChunks: safeExtraChunks,
                    topK: 3,
                    minScore: 1.15,
                    activeRuntimeHint: runtimeHint,
                    suppressDuplicateTools: true);
            }

            int ragUsed = 0;
            foreach (RagSnippet hit in rawHits)
            {
                string safeContent = AssistantPromptSanitizer.RedactAndSanitizeUntrustedText(hit.Content, out int rRed);
                totalRedactions += rRed;
                int remaining = ragBudget - ragUsed;
                if (remaining < 60)
                {
                    truncations.Add("rag_budget");
                    break;
                }
                string trimmed = AssistantTokenEstimator.TruncateToChars(safeContent, Math.Min(remaining, 360), out bool rTrunc);
                if (rTrunc) truncations.Add($"rag:{hit.SourceId}");
                snippets.Add(hit with { Content = trimmed });
                ragUsed += trimmed.Length + hit.SourceId.Length + 12;
            }
            usedChars += ragUsed;
        }

        string? boundedExcerpt = null;
        if (!string.IsNullOrWhiteSpace(rawFileExcerpt) &&
            !AssistantPromptSanitizer.IsSecretFilePath(context.SelectedFilePath) &&
            excerptBudget >= 80)
        {
            string safeEx = AssistantPromptSanitizer.RedactAndSanitizeUntrustedText(rawFileExcerpt, out int eRed);
            totalRedactions += eRed;
            boundedExcerpt = AssistantTokenEstimator.TruncateToChars(safeEx, Math.Min(excerptBudget, 900), out bool eTrunc);
            if (eTrunc) truncations.Add("file_excerpt");
            usedChars += boundedExcerpt.Length;
        }

        string? resolvedPaneId = !string.IsNullOrWhiteSpace(requestContext?.PaneId)
            ? requestContext.PaneId
            : null;
        long? resolvedContextGen = requestContext?.ContextGeneration ?? latestOutcome?.Outcome.ContextGeneration;

        string fingerprint = ComputeFingerprint(
            context.ShellProfile,
            context.WorkingDirectory,
            projectId,
            resolvedPaneId,
            context.SelectedFilePath,
            latestOutcome?.Outcome.OutcomeId,
            requestContext?.WindowId,
            requestContext?.WorkspaceId,
            requestContext?.SessionId,
            resolvedContextGen);

        return new AssistantContextPacket(
            PacketId: $"pkt_{Guid.NewGuid():N}"[..16],
            CreatedUtc: DateTimeOffset.UtcNow,
            ContextFingerprint: fingerprint,
            Query: safeQuery,
            ShellProfile: context.ShellProfile,
            WorkingDirectory: context.WorkingDirectory,
            ProjectId: projectId,
            ProjectName: context.DetectedProjectName,
            PaneId: resolvedPaneId,
            ContextGeneration: resolvedContextGen,
            BudgetChars: clampedBudget,
            EstimatedTokens: AssistantTokenEstimator.EstimateTokens(safeQuery) + (int)Math.Ceiling(usedChars / 3.6),
            StructuredFacts: facts,
            RetrievedSnippets: snippets,
            BoundedFileExcerpt: boundedExcerpt,
            RedactionsApplied: totalRedactions,
            TruncationSummary: truncations.Count == 0 ? null : string.Join(", ", truncations),
            WindowId: requestContext?.WindowId,
            WorkspaceId: requestContext?.WorkspaceId,
            SessionId: requestContext?.SessionId,
            RetrievalRoute: retrievalRoute);
    }

    private static string? InferRuntimeHint(WorkstationContextSnapshot context)
    {
        string cat = context.DetectedProjectCategory ?? string.Empty;
        string ext = context.SelectedFileExtension ?? string.Empty;
        if (cat.Contains("rust", StringComparison.OrdinalIgnoreCase) || ext.Equals(".rs", StringComparison.OrdinalIgnoreCase))
            return "cargo";
        if (cat.Contains("python", StringComparison.OrdinalIgnoreCase) || ext.Equals(".py", StringComparison.OrdinalIgnoreCase))
            return "python";
        if (cat.Contains("node", StringComparison.OrdinalIgnoreCase) || cat.Contains("typescript", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ts", StringComparison.OrdinalIgnoreCase) || ext.Equals(".js", StringComparison.OrdinalIgnoreCase))
            return "npm";
        if (cat.Contains("dotnet", StringComparison.OrdinalIgnoreCase) || cat.Contains(".net", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            return "dotnet";
        return null;
    }

    public static bool IsStale(
        AssistantContextPacket packet,
        string? currentShell,
        string? currentWorkingDirectory,
        string? currentProjectId,
        string? currentPaneId,
        string? currentSelectedFilePath,
        string? currentOutcomeId,
        string? currentWindowId = null,
        string? currentWorkspaceId = null,
        string? currentSessionId = null,
        long? currentContextGeneration = null)
    {
        string currentFp = ComputeFingerprint(
            currentShell ?? string.Empty,
            currentWorkingDirectory ?? string.Empty,
            currentProjectId,
            currentPaneId,
            currentSelectedFilePath,
            currentOutcomeId,
            currentWindowId ?? packet.WindowId,
            currentWorkspaceId ?? packet.WorkspaceId,
            currentSessionId ?? packet.SessionId,
            currentContextGeneration ?? packet.ContextGeneration);
        return !string.Equals(packet.ContextFingerprint, currentFp, StringComparison.Ordinal);
    }

    public static string RenderUntrustedUserPrompt(AssistantContextPacket packet, AssistantResponse deterministicHint)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"User question: {packet.Query}");
        sb.AppendLine("Authoritative Workstation Context:");
        foreach (string fact in packet.StructuredFacts)
            sb.AppendLine($"- {fact}");

        if (packet.RetrievedSnippets.Count > 0)
        {
            var ragSb = new StringBuilder();
            foreach (RagSnippet s in packet.RetrievedSnippets)
                ragSb.AppendLine($"[{s.SourceId}] ({s.SourceKind}, score={s.Bm25Score:F2}) {s.Title}: {s.Content}");
            sb.AppendLine(AssistantPromptSanitizer.WrapUntrustedData("bm25_retrieved_knowledge", ragSb.ToString().TrimEnd()));
        }

        if (!string.IsNullOrWhiteSpace(packet.BoundedFileExcerpt))
        {
            sb.AppendLine(AssistantPromptSanitizer.WrapUntrustedData("selected_file_excerpt", packet.BoundedFileExcerpt));
        }

        if (!string.IsNullOrWhiteSpace(deterministicHint.SuggestedCommand))
            sb.AppendLine($"Deterministic baseline suggestion: {deterministicHint.SuggestedCommand}");

        return sb.ToString();
    }

    private static string ComputeFingerprint(
        string shell,
        string cwd,
        string? projectId,
        string? paneId,
        string? selectedFile,
        string? outcomeId,
        string? windowId = null,
        string? workspaceId = null,
        string? sessionId = null,
        long? contextGeneration = null)
    {
        string raw = $"{shell.Trim().ToLowerInvariant()}|{cwd.Trim().ToLowerInvariant()}|{projectId?.Trim().ToLowerInvariant()}|{paneId?.Trim()}|{selectedFile?.Trim().ToLowerInvariant()}|{outcomeId?.Trim()}|{windowId?.Trim()}|{workspaceId?.Trim()}|{sessionId?.Trim()}|{contextGeneration?.ToString(CultureInfo.InvariantCulture)}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
