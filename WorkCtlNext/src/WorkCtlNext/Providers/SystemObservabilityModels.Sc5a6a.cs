namespace WorkCtlNext.Providers;

/// <summary>
/// Canonical SC.5A / SC.5B / SC.6A / SC.6A.1 capability availability states.
/// Never fabricates unavailable sensor readings or hides permission/hardware/implementation boundaries.
/// </summary>
public static class HardwareCapabilityStatus
{
    public const string SupportedAndVerified = "SUPPORTED_AND_VERIFIED";
    public const string SupportedButUnavailable = "SUPPORTED_BUT_UNAVAILABLE";
    public const string PermissionRequired = "PERMISSION_REQUIRED";
    public const string PermissionDenied = "PERMISSION_DENIED";
    public const string HardwareUnsupported = "HARDWARE_UNSUPPORTED";
    public const string ProviderUnavailable = "PROVIDER_UNAVAILABLE";
    public const string NotImplemented = "NOT_IMPLEMENTED";
    public const string NotProbed = "NOT_PROBED";
    public const string Unknown = "UNKNOWN";
}

public sealed record Sc5a6aDiagnosticCheck(
    string CheckId,
    string Category,
    string Status,
    string Summary,
    string Detail);

// --- SC.5A / PH-03: Windows Sudo Read-Only Foundation ---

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
    string ElevationBoundaryNote,
    string LocalRegistryStatus = "ABSENT",
    string PolicyRegistryStatus = "ABSENT",
    string ConfiguredLocalMode = "Disabled",
    string MaxPolicyPermittedMode = "Inline",
    bool PolicyProhibited = false,
    bool EffectiveExecutionAvailable = false);

public sealed record WindowsSudoDoctorObservation(
    WindowsSudoStatusObservation Status,
    string OverallReadiness,
    bool MutatingActionsSupported,
    IReadOnlyList<Sc5a6aDiagnosticCheck> Checks);

// --- SC.5A / PH-05 / PH-08: Windows Power Management Read-Only Foundation ---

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
    string Provider,
    int TotalSettingsObserved = 0,
    bool IsTruncated = false,
    bool OutputTruncated = false,
    int? NativeExitCode = null,
    string? ParserFailureReason = null,
    IReadOnlyList<string>? AmbiguousCandidates = null);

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
    IReadOnlyList<PowerCapabilityEntry> Capabilities,
    string? ConfiguredAcPowerMode = null,
    string? ConfiguredDcPowerMode = null,
    string? EffectivePowerMode = null,
    bool PowerModeApiAvailable = false,
    bool PolicyOrAclRestrictionDetected = false);

// --- SC.5B: Read-Only Windows Power Mode Observation ---

public sealed record PowerModeDefinition(
    string ModeKey,
    string DisplayName,
    string ModeGuid,
    bool IsConfiguredAc,
    bool IsConfiguredDc,
    string Description);

public sealed record PowerModeStatusObservation(
    string? ConfiguredAcModeKey,
    string? ConfiguredAcModeName,
    string? ConfiguredAcModeGuid,
    string? ConfiguredDcModeKey,
    string? ConfiguredDcModeName,
    string? ConfiguredDcModeGuid,
    string? EffectivePowerMode,
    int? EffectivePowerModeValue,
    string SupplyState,
    string? ActiveSchemeGuid,
    string? ActiveSchemeName,
    bool GetApiAvailable,
    bool SetApiAvailable,
    bool EffectiveNotificationApiAvailable,
    bool PolicyOrAclRestricted,
    string PermissionNote,
    IReadOnlyList<string> SupportedModeKeys,
    string CapabilityStatus,
    string Provider);

public sealed record PowerModeListObservation(
    int ModeCount,
    string? ConfiguredAcModeKey,
    string? ConfiguredDcModeKey,
    string? EffectivePowerMode,
    string SupplyState,
    bool GetApiAvailable,
    IReadOnlyList<PowerModeDefinition> Modes);

public sealed record PowerModeInspectObservation(
    string? RequestedMode,
    PowerModeDefinition? TargetMode,
    PowerModeStatusObservation CurrentStatus,
    string RequiredPrivilege,
    bool ProductionMutationEnabled,
    string MutationGateNote);

// --- SC.6A / SC.6A.1: Dynamic Hardware, GPU, Thermal & Fan Capability Discovery ---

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
    string MutationControlStatus,
    string DeepQueryState = "INTENTIONALLY_SKIPPED",
    string GpuWakeState = "GPU_WAKE_STATE_NOT_MEASURED");

public sealed record GpuCapabilitiesObservation(
    int AdapterCount,
    int PhysicalAdapterCount,
    bool HybridGraphicsDetected,
    bool NvidiaSmiPresent,
    string? NvidiaSmiPath,
    string NvidiaNvmlStatus,
    string NvidiaNvmlReason,
    string WakeBehaviorNote,
    IReadOnlyList<GpuCapabilityEntry> Adapters,
    bool NvmlInterfaceDetected = false,
    string? NvmlInterfacePath = null,
    string DeepQueryState = "INTENTIONALLY_SKIPPED",
    string GpuWakeState = "GPU_WAKE_STATE_NOT_MEASURED");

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
    IReadOnlyList<FanSensorObservation> Fans,
    string ProbeStatus = "NOT_IMPLEMENTED",
    bool HpOmenCapDetected = false,
    bool HpOmenCapRunning = false,
    bool OmenMonDetected = false,
    bool OmenMonRunning = false,
    string CoexistenceStatus = "NO_CONFLICT_OBSERVED",
    int ObservedSensorCount = 0,
    int ActualLiveHardwareSensorCount = 0,
    bool IsControlledFixture = false,
    string? ProviderProvenance = null,
    bool ProviderIdentityVerified = false,
    string? ProviderIdentityStatus = null,
    string? HardwareCompatibilityStatus = null,
    string? CompatibilityStage = null,
    DateTimeOffset? ProviderObservationUtc = null,
    DateTimeOffset? LocalReceiptUtc = null,
    string? ObservationFreshness = null);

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
    string Notes,
    string VerificationStage = "KNOWN",
    bool Known = true,
    bool Detected = false,
    bool Accessible = false,
    bool Probed = false,
    bool OperationVerified = false,
    bool HardwareCompatible = false,
    bool ExecutionAuthorized = false);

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
    IReadOnlyList<HardwareCapabilityMatrixItem> Capabilities,
    DateTimeOffset? OldestChildObservationUtc = null,
    bool HasCachedObservations = false,
    int ChildUnavailableCount = 0);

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
