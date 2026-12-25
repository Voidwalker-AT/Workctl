namespace WorkCtlNext.Providers;

/// <summary>
/// Canonical SC.5A / SC.6A capability availability states.
/// Never fabricates unavailable sensor readings or hides permission/hardware boundaries.
/// </summary>
public static class HardwareCapabilityStatus
{
    public const string SupportedAndVerified = "SUPPORTED_AND_VERIFIED";
    public const string SupportedButUnavailable = "SUPPORTED_BUT_UNAVAILABLE";
    public const string PermissionRequired = "PERMISSION_REQUIRED";
    public const string HardwareUnsupported = "HARDWARE_UNSUPPORTED";
    public const string ProviderUnavailable = "PROVIDER_UNAVAILABLE";
    public const string Unknown = "UNKNOWN";
}

public sealed record Sc5a6aDiagnosticCheck(
    string CheckId,
    string Category,
    string Status,
    string Summary,
    string Detail);

// --- SC.5A: Windows Sudo Read-Only Foundation ---

public sealed record WindowsSudoStatusObservation(
    bool ExecutableExists,
    string? ExecutablePath,
    string? Version,
    int OsBuild,
    bool OsBuildEligible,
    int MinimumEligibleBuild,
    int? RegistryEnabledValue,
    int? PolicyEnabledValue,
    string EffectiveState,
    string EffectiveMode,
    string CapabilityStatus,
    string ElevationBoundaryNote);

public sealed record WindowsSudoDoctorObservation(
    WindowsSudoStatusObservation Status,
    string OverallReadiness,
    bool MutatingActionsSupported,
    IReadOnlyList<Sc5a6aDiagnosticCheck> Checks);

// --- SC.5A: Windows Power Management Read-Only Foundation ---

public sealed record PowerSettingObservation(
    string SubgroupGuid,
    string SubgroupName,
    string SettingGuid,
    string SettingName,
    string? AcValue,
    string? DcValue,
    string? Units,
    string Availability,
    string? Note = null);

public sealed record PowerInspectObservation(
    string? RequestedQuery,
    string? SchemeGuid,
    string? SchemeName,
    bool IsActive,
    string StandbyModel,
    IReadOnlyList<string> AvailableSleepStates,
    IReadOnlyList<string> UnavailableSleepStates,
    int SettingCount,
    IReadOnlyList<PowerSettingObservation> Settings,
    string CapabilityStatus,
    string Provider);

public sealed record PowerCapabilityEntry(
    string CapabilityId,
    string Category,
    string Status,
    string RequiredPrivilege,
    string Provider,
    string Reason);

public sealed record PowerCapabilitiesObservation(
    string? ActiveSchemeGuid,
    string? ActiveSchemeName,
    int EnumeratedSchemeCount,
    bool ModernStandbyDetected,
    bool OemPowerRestrictionDetected,
    string StandbyModel,
    IReadOnlyList<string> AvailableSleepStates,
    IReadOnlyList<string> UnavailableSleepStates,
    IReadOnlyList<PowerCapabilityEntry> Capabilities);

// --- SC.6A: Dynamic Hardware, GPU, Thermal & Fan Capability Discovery ---

public sealed record GpuCapabilityEntry(
    string AdapterLuid,
    string VendorName,
    string Description,
    string AdapterType,
    bool IsSoftwareAdapter,
    string? DriverVersion,
    long DedicatedVideoMemoryBytes,
    string DxgiTelemetryStatus,
    string VendorDeepTelemetryProvider,
    string VendorDeepTelemetryStatus,
    string VendorDeepTelemetryReason,
    string WakeRiskNote,
    string MutationControlStatus);

public sealed record GpuCapabilitiesObservation(
    int AdapterCount,
    int PhysicalAdapterCount,
    bool HybridGraphicsDetected,
    bool NvidiaSmiPresent,
    string? NvidiaSmiPath,
    string NvidiaNvmlStatus,
    string NvidiaNvmlReason,
    string WakeBehaviorNote,
    IReadOnlyList<GpuCapabilityEntry> Adapters);

public sealed record FanSensorObservation(
    string FanId,
    string DisplayName,
    string Provider,
    int? Rpm,
    double? DutyCyclePercent,
    string Availability,
    string RequiredPrivilege,
    string Freshness,
    string? Note = null);

public sealed record FanStatusObservation(
    int FanCount,
    int LiveReadableFanCount,
    string CapabilityStatus,
    string SensorDiscoverySummary,
    bool OmenMonConflictDetected,
    IReadOnlyList<FanSensorObservation> Fans);

public sealed record HardwareProviderDescriptor(
    string ProviderId,
    string DisplayName,
    string Category,
    string BoundaryType,
    string Status,
    string? ExecutableOrClassPath,
    string? Version,
    string? ConflictWarning,
    string? LicenseBoundaryNote,
    bool AutoLaunchAllowed,
    string Notes);

public sealed record HardwareCapabilityMatrixItem(
    string CapabilityId,
    string Domain,
    string OperationMode,
    string Status,
    string Provider,
    string RequiredPrivilege,
    string Reason);

public sealed record HardwareCapabilitiesObservation(
    string? SystemManufacturer,
    string? SystemModel,
    string? BaseBoardProduct,
    string? BiosVersion,
    int OsBuild,
    double SnapshotAgeSeconds,
    bool IsStale,
    IReadOnlyList<HardwareCapabilityMatrixItem> Capabilities);

public sealed record HardwareProvidersObservation(
    int ProviderCount,
    int DetectedCount,
    int ConflictCount,
    IReadOnlyList<HardwareProviderDescriptor> Providers);

public sealed record HardwareDoctorObservation(
    string OverallStatus,
    string? SystemManufacturer,
    string? SystemModel,
    string? BaseBoardProduct,
    IReadOnlyList<string> ActiveConflicts,
    IReadOnlyList<Sc5a6aDiagnosticCheck> Checks);
