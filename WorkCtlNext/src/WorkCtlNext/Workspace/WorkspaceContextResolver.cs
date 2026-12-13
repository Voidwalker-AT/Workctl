namespace WorkCtlNext.Workspace;

/// <summary>
/// Shared workspace context resolver and layered RAG retriever (Layer A: Structured Lookup,
/// Layer B: Keyword Retrieval). Resolves nested project roots by longest path prefix,
/// detects duplicate/ambiguous ownership, preserves ULVO runtime authority, and enforces
/// project-scoped retrieval with explicit freshness and provenance.
/// </summary>
public static class WorkspaceContextResolver
{
    public static WorkspaceContextResolution ResolvePath(WorkspaceIndexSnapshot snapshot, string targetPath)
    {
        string normalized = Path.GetFullPath(targetPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        string? matchedRoot = snapshot.ManagedRoots
            .Where(r => WorkspaceExclusionPolicy.IsSubPathOf(normalized, r))
            .OrderByDescending(r => r.Length)
            .FirstOrDefault();

        // Longest-prefix match among all known projects (handles nested project roots accurately)
        List<WorkspaceKnowledgeRecord> matchingProjects = snapshot.Records
            .Where(r => r.EntityType == WorkspaceEntityType.Project && WorkspaceExclusionPolicy.IsSubPathOf(normalized, r.Path))
            .OrderByDescending(r => r.Path.Length)
            .ToList();

        WorkspaceKnowledgeRecord? owner = matchingProjects.FirstOrDefault();
        bool isProjectAmbiguous = matchingProjects.Count > 1 && matchingProjects[0].Path.Length == matchingProjects[1].Path.Length;

        if (owner is null)
        {
            return new WorkspaceContextResolution(
                QueryPath: normalized,
                WorkspaceRoot: matchedRoot,
                Project: null,
                RegistrationStatus: ProjectRegistrationStatus.Unknown,
                IsAmbiguous: false,
                CandidateProjects: [],
                Repository: null,
                RuntimeBinding: null,
                DeclaredActions: [],
                RelevantDocs: [],
                VerificationRecords: [],
                Artifacts: [],
                Freshness: snapshot.State == WorkspaceIndexState.Ready ? KnowledgeFreshness.Fresh : KnowledgeFreshness.Stale,
                ProvenanceNote: matchedRoot is null
                    ? "Path is outside managed workspace roots."
                    : "Path is inside managed workspace root but no owning project record matched.",
                RuntimeBindings: [],
                AmbiguityReason: null);
        }

        string? pid = owner.ProjectId;
        WorkspaceKnowledgeRecord? repo = snapshot.Records
            .Where(r => r.EntityType is WorkspaceEntityType.Repository or WorkspaceEntityType.Worktree &&
                        WorkspaceExclusionPolicy.IsSubPathOf(normalized, r.Path))
            .OrderByDescending(r => r.Path.Length)
            .FirstOrDefault();

        // Collect ALL runtime bindings for the project so multiple/conflicting bindings are surfaced explicitly
        List<WorkspaceKnowledgeRecord> runtimeBindings = snapshot.Records
            .Where(r => r.EntityType == WorkspaceEntityType.RuntimeBinding &&
                        string.Equals(r.ProjectId, pid, StringComparison.OrdinalIgnoreCase))
            .ToList();

        bool isRuntimeAmbiguous = runtimeBindings.Count > 1;
        WorkspaceKnowledgeRecord? runtime = runtimeBindings.Count == 1 ? runtimeBindings[0] : null;
        bool isAmbiguous = isProjectAmbiguous || isRuntimeAmbiguous;
        string? ambiguityReason = isProjectAmbiguous
            ? $"Multiple project records match path '{normalized}' with equal specificity ({string.Join(", ", matchingProjects.Take(5).Select(p => $"{p.DisplayName} [{p.ProjectId}]"))})."
            : isRuntimeAmbiguous
                ? $"Multiple runtime bindings declared for project '{owner.DisplayName}' ({string.Join(", ", runtimeBindings.Take(5).Select(r => $"{r.Provider}:{r.DisplayName}"))})."
                : null;

        List<WorkspaceKnowledgeRecord> actions = snapshot.Records
            .Where(r => r.EntityType == WorkspaceEntityType.RegisteredAction &&
                        string.Equals(r.ProjectId, pid, StringComparison.OrdinalIgnoreCase))
            .ToList();

        List<WorkspaceKnowledgeRecord> docs = snapshot.Records
            .Where(r => r.EntityType == WorkspaceEntityType.DocumentationSection &&
                        string.Equals(r.ProjectId, pid, StringComparison.OrdinalIgnoreCase))
            .ToList();

        List<WorkspaceKnowledgeRecord> verifications = snapshot.Records
            .Where(r => r.EntityType is WorkspaceEntityType.VerificationRecord or WorkspaceEntityType.AuditEvidence &&
                        (string.Equals(r.ProjectId, pid, StringComparison.OrdinalIgnoreCase) ||
                         r.DisplayName.Contains(owner.DisplayName, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        List<WorkspaceKnowledgeRecord> artifacts = snapshot.Records
            .Where(r => r.EntityType == WorkspaceEntityType.Artifact &&
                        string.Equals(r.ProjectId, pid, StringComparison.OrdinalIgnoreCase))
            .ToList();

        KnowledgeFreshness freshness = snapshot.State switch
        {
            WorkspaceIndexState.Ready => owner.Freshness,
            WorkspaceIndexState.Stale => KnowledgeFreshness.Stale,
            WorkspaceIndexState.Error => KnowledgeFreshness.Error,
            _ => KnowledgeFreshness.Cached
        };

        return new WorkspaceContextResolution(
            QueryPath: normalized,
            WorkspaceRoot: matchedRoot,
            Project: isProjectAmbiguous ? null : owner,
            RegistrationStatus: isProjectAmbiguous ? ProjectRegistrationStatus.Unknown : owner.RegistrationStatus,
            IsAmbiguous: isAmbiguous,
            CandidateProjects: matchingProjects,
            Repository: repo,
            RuntimeBinding: runtime,
            DeclaredActions: actions,
            RelevantDocs: docs,
            VerificationRecords: verifications,
            Artifacts: artifacts,
            Freshness: freshness,
            ProvenanceNote: $"Resolved via {owner.Provider} ({owner.Source}); index state={snapshot.State}, generation={snapshot.Generation}, last_reconciled={snapshot.LastReconciledUtc:O}.",
            RuntimeBindings: runtimeBindings,
            AmbiguityReason: ambiguityReason);
    }

    /// <summary>
    /// Resolves a project by name or ID, explicitly surfacing ambiguity when duplicate project names exist.
    /// </summary>
    public static (WorkspaceKnowledgeRecord? Match, bool IsAmbiguous, IReadOnlyList<WorkspaceKnowledgeRecord> Candidates) ResolveProjectByNameOrId(
        WorkspaceIndexSnapshot snapshot,
        string nameOrId)
    {
        string q = (nameOrId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q))
            return (null, false, []);

        List<WorkspaceKnowledgeRecord> projects = snapshot.Records
            .Where(r => r.EntityType == WorkspaceEntityType.Project)
            .ToList();

        // Exact stable ID or WSCTL project ID wins unambiguously
        WorkspaceKnowledgeRecord? exactId = projects.FirstOrDefault(p =>
            string.Equals(p.StableId, q, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.ProjectId, q, StringComparison.OrdinalIgnoreCase));
        if (exactId is not null)
            return (exactId, false, [exactId]);

        List<WorkspaceKnowledgeRecord> nameMatches = projects
            .Where(p => string.Equals(p.DisplayName, q, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Path.GetFileName(p.Path), q, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (nameMatches.Count == 1)
            return (nameMatches[0], false, nameMatches);
        if (nameMatches.Count > 1)
            return (null, true, nameMatches);

        return (null, false, []);
    }

    /// <summary>
    /// Layered workspace RAG search: Layer A (exact ID/path structured lookup) + Layer B (token-scored keyword retrieval),
    /// optionally scoped to a single project to prevent cross-project context contamination.
    /// </summary>
    public static IReadOnlyList<WorkspaceSearchHit> Search(
        WorkspaceIndexSnapshot snapshot,
        string query,
        string? scopeProjectId = null,
        WorkspaceEntityType? entityTypeFilter = null,
        int limit = 10)
    {
        int capped = Math.Clamp(limit, 1, 50);
        string q = (query ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(q))
            return [];

        IEnumerable<WorkspaceKnowledgeRecord> pool = snapshot.Records;
        if (!string.IsNullOrWhiteSpace(scopeProjectId))
            pool = pool.Where(r => string.Equals(r.ProjectId, scopeProjectId, StringComparison.OrdinalIgnoreCase));
        if (entityTypeFilter.HasValue)
            pool = pool.Where(r => r.EntityType == entityTypeFilter.Value);

        string[] tokens = q.ToLowerInvariant()
            .Split([' ', '\t', '\r', '\n', ',', '?', '!', ':', ';', '/', '\\', '"', '\''], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('.'))
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (tokens.Length == 0)
            return [];

        var hits = new List<WorkspaceSearchHit>();
        foreach (WorkspaceKnowledgeRecord rec in pool)
        {
            // Layer A: Exact structured match
            if (string.Equals(rec.StableId, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rec.ProjectId, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rec.Path, q, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(new WorkspaceSearchHit(rec, 100, "LayerA:Structured", "Exact ID/path match"));
                continue;
            }

            // Layer B: Keyword retrieval across display name, path, summary, tags, provider
            int score = 0;
            int matchedTokens = 0;
            foreach (string tok in tokens)
            {
                int tokScore = 0;
                if (rec.DisplayName.Contains(tok, StringComparison.OrdinalIgnoreCase)) tokScore += 24;
                if (rec.ProjectId is not null && rec.ProjectId.Equals(tok, StringComparison.OrdinalIgnoreCase)) tokScore += 30;
                if (rec.Provider.Equals(tok, StringComparison.OrdinalIgnoreCase)) tokScore += 20;
                if (rec.Tags is not null && rec.Tags.Any(t => t.Equals(tok, StringComparison.OrdinalIgnoreCase))) tokScore += 22;
                if (rec.Summary is not null && rec.Summary.Contains(tok, StringComparison.OrdinalIgnoreCase)) tokScore += 12;
                if (rec.Path.Contains(tok, StringComparison.OrdinalIgnoreCase)) tokScore += 10;
                if (tokScore > 0)
                {
                    score += tokScore;
                    matchedTokens++;
                }
            }

            if (score >= 20)
                hits.Add(new WorkspaceSearchHit(rec, score, "LayerB:Keyword", $"Matched {matchedTokens}/{tokens.Length} query token(s)"));
        }

        return hits
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.Record.EntityType)
            .ThenBy(h => h.Record.StableId, StringComparer.OrdinalIgnoreCase)
            .Take(capped)
            .ToList();
    }
}
