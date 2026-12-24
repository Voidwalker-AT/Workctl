namespace WorkCtlNext.Providers;

/// <summary>
/// Strongly-typed SC.1 read-only system observability result records.
/// Distinguishes provenance, availability, memory categories, CPU normalization,
/// TCP/UDP port ownership, and volume-scoped disk usage.
/// </summary>
public static class SystemObservationProvenance
{
    public const string LiveProvider = "LIVE_PROVIDER";
    public const string CachedProvider = "CACHED_PROVIDER";
    public const string Partial = "PARTIAL";
    public const string Unavailable = "UNAVAILABLE";
    public const string Unsupported = "UNSUPPORTED";
    public const string AccessDenied = "ACCESS_DENIED";
    public const string Unknown = "UNKNOWN";
    public const string Timeout = "TIMEOUT";
    public const string Cancelled = "CANCELLED";
}

public sealed record SystemObservationEnvelope<T>(
    string SchemaVersion,
    string Capability,
    DateTimeOffset ObservedAtUtc,
    string Provider,
    string Provenance,
    string Availability,
    string PrivilegeLevel,
    IReadOnlyList<string> DegradedReasons,
    T Data);

public sealed record SystemMemoryAccounting(
    ulong? InstalledPhysicalBytes,
    ulong? UsablePhysicalBytes,
    ulong? AvailablePhysicalBytes,
    ulong? CommittedBytes,
    ulong? CommitLimitBytes,
    uint? MemoryLoadPercent,
    string AccountingNote);

public sealed record SystemSummaryObservation(
    string OsEdition,
    string OsBuild,
    string OsArchitecture,
    string CpuModel,
    int? PhysicalCores,
    int LogicalProcessors,
    long UptimeSeconds,
    SystemMemoryAccounting Memory,
    int ProcessCount,
    int ReadyVolumeCount,
    long TotalVolumeBytes,
    long AvailableVolumeBytes,
    string SecuritySummary);

public sealed record SystemHealthObservation(
    string OverallStatus,
    uint? MemoryLoadPercent,
    double? HighestVolumeUsedPercent,
    int ProcessCount,
    int UnreadyVolumeCount,
    IReadOnlyList<string> Signals);

public sealed record DisplayAdapterSummary(
    string Name,
    string? DriverVersion,
    string Source);

public sealed record SystemHardwareObservation(
    string OsEdition,
    string OsBuild,
    string CpuModel,
    int? PhysicalCores,
    int LogicalProcessors,
    ulong? InstalledPhysicalBytes,
    ulong? UsablePhysicalBytes,
    IReadOnlyList<DisplayAdapterSummary> DisplayAdapters,
    bool FromStaticCache,
    DateTimeOffset StaticCacheCapturedAtUtc);

public sealed record SystemSecurityObservation(
    string UacState,
    int? UacEnableLua,
    string VbsConfiguredState,
    string HvciConfiguredState,
    string ElevationState,
    string Note);

public sealed record SafeProcessEntry(
    int Pid,
    int? ParentPid,
    string Name,
    DateTimeOffset? StartTimeUtc,
    string? ExecutableName,
    long WorkingSetBytes,
    long PrivateMemoryBytes,
    double? CpuPercent,
    double? TotalCpuMs,
    int ThreadCount,
    string? AccessState);

public sealed record ProcessObservationResult(
    int TotalProcesses,
    int ReturnedProcesses,
    int AccessDeniedCount,
    string CpuNormalizationConvention,
    int? SampleIntervalMs,
    bool IsIntervalSampled,
    IReadOnlyList<SafeProcessEntry> Processes);

public sealed record SafeProcessTreeNode(
    int Pid,
    int? ParentPid,
    string Name,
    int Depth,
    bool ParentVerified,
    string? ParentRelationNote,
    long WorkingSetBytes,
    int ThreadCount);

public sealed record ProcessTreeObservationResult(
    int TotalProcesses,
    int RootCount,
    int UnverifiedParentCount,
    IReadOnlyList<SafeProcessTreeNode> Nodes);

public sealed record SafeProcessInspectResult(
    int Pid,
    int? ParentPid,
    string Name,
    DateTimeOffset? StartTimeUtc,
    string? ExecutablePath,
    long WorkingSetBytes,
    long PrivateMemoryBytes,
    double? TotalCpuMs,
    int ThreadCount,
    bool IsProtectedSystemProcess,
    string? ParentName,
    int ChildCount,
    string AccessState,
    string PrivacyNote);

public sealed record PortEndpointObservation(
    string Protocol,
    string AddressFamily,
    string LocalAddress,
    int LocalPort,
    string? RemoteAddress,
    int? RemotePort,
    string? State,
    string BindingScope,
    int OwningPid,
    string? ProcessName,
    string ProcessAccessState,
    DateTimeOffset ObservedAtUtc);

public sealed record PortListObservationResult(
    int TotalEndpoints,
    int ReturnedEndpoints,
    string? ProtocolFilter,
    string? StateFilter,
    IReadOnlyList<PortEndpointObservation> Endpoints,
    string ExposureNote);

public sealed record PortWhoObservationResult(
    int QueriedPort,
    int MatchCount,
    IReadOnlyList<PortEndpointObservation> Matches,
    string ExposureNote);

public sealed record DiskVolumeObservation(
    string VolumeName,
    string? Label,
    string DriveType,
    string? FileSystem,
    bool IsReady,
    long? TotalBytes,
    long? AvailableBytes,
    long? UsedBytes,
    double? UsedPercent);

public sealed record DiskListObservationResult(
    int VolumeCount,
    int ReadyVolumeCount,
    long TotalReadyBytes,
    long AvailableReadyBytes,
    IReadOnlyList<DiskVolumeObservation> Volumes);

public sealed record DiskUsageObservationResult(
    string RequestedPath,
    string? ResolvedPath,
    string? ContainingVolume,
    string AccountingScope,
    bool IsReparsePoint,
    bool IsNetworkPath,
    DiskVolumeObservation? Volume,
    string AccountingNote);
