namespace WorkCtlNext.Providers;

public enum NativeMutationActionKind
{
    ProcStop,
    ProcKill,
    ProcPriorityInspect,
    ProcPrioritySet,
    PortFree
}

public static class NativeMutationStatus
{
    public const string PreviewOnly = "PREVIEW_ONLY";
    public const string DryRunOnly = "DRY_RUN_ONLY";
    public const string ReadOnly = "READ_ONLY";
    public const string Executed = "EXECUTED";
    public const string VerifiedApplied = "VERIFIED_APPLIED";
    public const string AppliedReadbackUnavailable = "APPLIED_READBACK_UNAVAILABLE";
    public const string AppliedReadbackMismatch = "APPLIED_READBACK_MISMATCH";
    public const string MutationFailed = "MUTATION_FAILED";
    public const string Blocked = "BLOCKED";
    public const string Failed = "FAILED";
    public const string NotFound = "NOT_FOUND";
    public const string GracefulStopUnsupported = "GRACEFUL_STOP_UNSUPPORTED";
    public const string AmbiguousTarget = "AMBIGUOUS_TARGET";
    public const string TargetChanged = "TARGET_CHANGED";
    public const string ProcessExitedPortReleased = "PROCESS_EXITED_PORT_RELEASED";
    public const string ProcessExitedPortRebound = "PROCESS_EXITED_PORT_REBOUND";
    public const string ProcessExitedPortStillPresent = "PROCESS_EXITED_PORT_STILL_PRESENT";
    public const string ProcessExitUnconfirmed = "PROCESS_EXIT_UNCONFIRMED";
    public const string PortVerificationUnavailable = "PORT_VERIFICATION_UNAVAILABLE";
    public const string Cancelled = "CANCELLED";
}

public sealed record AuthoritativeProcessIdentity(
    int Pid,
    long? CreationTimeUtcTicks,
    DateTimeOffset? CreationTimeUtc,
    string? Name,
    string? ExecutablePath,
    int? SessionId,
    string? OwnerSid,
    bool? IsElevated,
    bool? IsCritical,
    uint? ProtectionLevel,
    bool IsServiceHost,
    IReadOnlyList<string> ServiceNames,
    string? PriorityClass,
    bool HandleVerified,
    string Provenance);

public sealed record ProtectedProcessDecision(
    bool Allowed,
    string ReasonCode,
    string ReasonMessage,
    string PolicyCategory,
    bool FailClosed = false);

public sealed record MutationAuthorizationRecord(
    string AuthorizationId,
    string Action,
    string Mode,
    int? TargetPid,
    long? ExpectedCreationTimeUtcTicks,
    int? TargetPort,
    string? Protocol,
    string? AddressFamily,
    string? LocalAddress,
    string? RequestedPriority,
    bool Force,
    bool SingleUseConsumed,
    DateTimeOffset EvaluatedAtUtc,
    string? ConfirmationCommandHint,
    string? ApprovalId = null,
    DateTimeOffset? ExpiresAtUtc = null,
    string? ApprovalToken = null,
    string? CallerBoundary = null,
    string? ExpectedCurrentPriority = null,
    uint? ScopeId = null);

public sealed record ProcessMutationResult(
    string SchemaVersion,
    string Action,
    string Mode,
    string Status,
    bool Mutated,
    bool DryRun,
    AuthoritativeProcessIdentity? Target,
    ProtectedProcessDecision? PolicyDecision,
    MutationAuthorizationRecord Authorization,
    string? PreviousPriority,
    string? NewPriority,
    string? ReversibleRestoreCommand,
    int? GracefulWindowCount,
    int? ExitCode,
    bool? ExitConfirmed,
    string? ErrorCode,
    string Message,
    long ElapsedMs,
    DateTimeOffset ObservedAtUtc,
    string? PriorityVerificationStatus = null);

public sealed record PortFreeEndpointSummary(
    string Protocol,
    string AddressFamily,
    string LocalAddress,
    int LocalPort,
    string? RemoteAddress,
    int? RemotePort,
    string State,
    int OwningPid,
    string? ProcessName,
    long? CreationTimeUtcTicks,
    uint? ScopeId);

public sealed record PortFreeResult(
    string SchemaVersion,
    string Action,
    string Mode,
    string Status,
    bool Mutated,
    bool DryRun,
    int RequestedPort,
    string Protocol,
    string? AddressFamilyFilter,
    string? LocalAddressFilter,
    int? PidFilter,
    bool Force,
    IReadOnlyList<PortFreeEndpointSummary> MatchedEndpoints,
    int DistinctOwnerCount,
    AuthoritativeProcessIdentity? TargetProcess,
    ProtectedProcessDecision? PolicyDecision,
    MutationAuthorizationRecord Authorization,
    string? PostActionPortState,
    int? ReboundOwnerPid,
    bool? ExitConfirmed,
    string? ErrorCode,
    string Message,
    long ElapsedMs,
    DateTimeOffset ObservedAtUtc,
    IReadOnlyList<PortFreeEndpointSummary>? CollateralEndpoints = null,
    string? PostActionVerificationError = null);
