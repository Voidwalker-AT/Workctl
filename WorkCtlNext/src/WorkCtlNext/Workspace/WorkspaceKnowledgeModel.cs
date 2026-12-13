using System.Text.Json.Serialization;

namespace WorkCtlNext.Workspace;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkspaceEntityType
{
    WorkspaceRoot,
    Project,
    Repository,
    Worktree,
    RuntimeBinding,
    Toolchain,
    RegisteredAction,
    Manifest,
    DocumentationSection,
    Artifact,
    VerificationRecord,
    AuditEvidence
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum KnowledgeFreshness
{
    Fresh,
    Cached,
    Stale,
    Unavailable,
    Error
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProjectRegistrationStatus
{
    Registered,
    Unregistered,
    Missing,
    Inaccessible,
    Archived,
    Unknown
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkspaceIndexState
{
    InitialDiscovery,
    Updating,
    Ready,
    Stale,
    Partial,
    Error
}

/// <summary>
/// Lightweight, derived workspace knowledge record with stable identity, source provenance,
/// freshness, and relationships. Never replaces authoritative WSCTL, ULVO, UTAVO, or Git state.
/// </summary>
public sealed record WorkspaceKnowledgeRecord(
    WorkspaceEntityType EntityType,
    string StableId,
    string DisplayName,
    string Source,
    string Path,
    string Provider,
    DateTimeOffset ObservedUtc,
    DateTimeOffset? VerifiedUtc,
    KnowledgeFreshness Freshness,
    string Availability,
    string? SourceVersion = null,
    string? SourceRevision = null,
    string? ContentHash = null,
    string? ProjectId = null,
    ProjectRegistrationStatus RegistrationStatus = ProjectRegistrationStatus.Unknown,
    string? Summary = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? RelatedIds = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record WorkspaceIndexSnapshot(
    int SchemaVersion,
    DateTimeOffset GeneratedUtc,
    DateTimeOffset? LastReconciledUtc,
    WorkspaceIndexState State,
    IReadOnlyList<string> ManagedRoots,
    IReadOnlyList<WorkspaceKnowledgeRecord> Records,
    string? IndexFilePath = null,
    string? LastError = null,
    long Generation = 0,
    string? SettingsFingerprint = null)
{
    public const int CurrentSchemaVersion = 1;

    public static WorkspaceIndexSnapshot Empty(IReadOnlyList<string>? managedRoots = null, string? indexFilePath = null) =>
        new(
            SchemaVersion: CurrentSchemaVersion,
            GeneratedUtc: DateTimeOffset.UtcNow,
            LastReconciledUtc: null,
            State: WorkspaceIndexState.InitialDiscovery,
            ManagedRoots: managedRoots ?? [],
            Records: [],
            IndexFilePath: indexFilePath,
            LastError: null,
            Generation: 0,
            SettingsFingerprint: null);
}

public sealed record WorkspaceContextResolution(
    string QueryPath,
    string? WorkspaceRoot,
    WorkspaceKnowledgeRecord? Project,
    ProjectRegistrationStatus RegistrationStatus,
    bool IsAmbiguous,
    IReadOnlyList<WorkspaceKnowledgeRecord> CandidateProjects,
    WorkspaceKnowledgeRecord? Repository,
    WorkspaceKnowledgeRecord? RuntimeBinding,
    IReadOnlyList<WorkspaceKnowledgeRecord> DeclaredActions,
    IReadOnlyList<WorkspaceKnowledgeRecord> RelevantDocs,
    IReadOnlyList<WorkspaceKnowledgeRecord> VerificationRecords,
    IReadOnlyList<WorkspaceKnowledgeRecord> Artifacts,
    KnowledgeFreshness Freshness,
    string ProvenanceNote,
    IReadOnlyList<WorkspaceKnowledgeRecord>? RuntimeBindings = null,
    string? AmbiguityReason = null);

public sealed record WorkspaceSearchHit(
    WorkspaceKnowledgeRecord Record,
    int Score,
    string RetrievalLayer,
    string MatchReason);
