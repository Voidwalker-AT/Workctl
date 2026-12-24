namespace WorkCtlNext.Providers;

/// <summary>
/// Strongly-typed SC.2 read-only hardware and OS observability models.
/// Strictly distinguishes adapter-level WDDM memory, calling-process DXGI budget,
/// global VRAM availability (UNKNOWN when unverified), ACPI thermal zones vs CPU package temp,
/// native power/battery state, read-only SCM services, and network interfaces/connections.
/// </summary>
public sealed record GpuAdapterObservation(
    string AdapterLuid,
    uint VendorId,
    string VendorName,
    uint DeviceId,
    string Description,
    string AdapterType,
    bool IsSoftwareAdapter,
    long DedicatedVideoMemoryBytes,
    long DedicatedSystemMemoryBytes,
    long SharedSystemMemoryBytes,
    long? WddmDedicatedUsageBytes,
    long? WddmSharedUsageBytes,
    long? CallingProcessDxgiBudgetBytes,
    long? CallingProcessDxgiUsageBytes,
    string GlobalVramAvailabilityStatus,
    string? DriverVersion,
    string Provenance);

public sealed record GpuStatusObservationResult(
    int AdapterCount,
    int PhysicalAdapterCount,
    int SoftwareAdapterCount,
    bool HybridGraphicsDetected,
    string WakeBehaviorNote,
    IReadOnlyList<GpuAdapterObservation> Adapters);

public sealed record GpuProcessObservation(
    int Pid,
    DateTimeOffset? ProcessCreationTimeUtc,
    string? ProcessName,
    string AttributionLevel,
    string AdapterLuid,
    string? AdapterDescription,
    long? DedicatedMemoryBytes,
    long? SharedMemoryBytes,
    double? BusiestEngineUtilizationPercent,
    string? BusiestEngineType,
    int EngineInstanceCount);

public sealed record GpuProcsObservationResult(
    int ProcessCount,
    string UtilizationAggregationRule,
    IReadOnlyList<GpuProcessObservation> Processes);

public sealed record GpuDeepDeviceObservation(
    string? Name,
    string? DriverVersion,
    double? TemperatureCelsius,
    long? MemoryTotalBytes,
    long? MemoryUsedBytes,
    long? MemoryFreeBytes,
    double? GpuUtilizationPercent,
    double? MemoryUtilizationPercent,
    double? PowerDrawWatts,
    double? PowerLimitWatts,
    int? GraphicsClockMhz,
    int? MemoryClockMhz,
    string? PerformanceState,
    IReadOnlyList<string> UnavailableFields);

public sealed record GpuDeepObservationResult(
    string ToolPath,
    int ExitCode,
    string? ProviderError,
    string WakeBehaviorNote,
    IReadOnlyList<GpuDeepDeviceObservation> Devices);

public sealed record ThermalSensorObservation(
    string SensorId,
    string SensorType,
    string Provider,
    double? TemperatureCelsius,
    string Unit,
    DateTimeOffset ObservedAtUtc,
    string Freshness,
    string Availability,
    string RequiredPrivilege,
    string? Note = null);

public sealed record ThermalStatusObservationResult(
    int SensorCount,
    string CpuPackageTempAvailability,
    string OmenMonStatus,
    IReadOnlyList<ThermalSensorObservation> Sensors);

public sealed record PowerStatusObservationResult(
    string AcConnectionState,
    bool BatteryPresent,
    int? BatteryPercent,
    string ChargingState,
    string PowerSource,
    bool? BatterySaverEnabled,
    string? ActivePlanGuid,
    string? ActivePlanName,
    string Provider);

public sealed record PowerPlanObservation(
    string PlanGuid,
    string DisplayName,
    bool IsActive,
    string Provider,
    DateTimeOffset ObservedAtUtc);

public sealed record PowerPlansObservationResult(
    int PlanCount,
    string? ActivePlanGuid,
    IReadOnlyList<PowerPlanObservation> Plans);

public sealed record BatteryObservationResult(
    bool BatteryPresent,
    string ChargingState,
    int? BatteryPercent,
    long? DesignCapacityMwh,
    long? FullChargeCapacityMwh,
    long? RemainingCapacityMwh,
    int? ChargeDischargeRateMw,
    int? EstimatedRemainingSeconds,
    int? CycleCount,
    double? BatteryHealthPercent,
    string HealthCalculationNote,
    string Provider);

public sealed record WindowsServiceObservation(
    string ServiceName,
    string DisplayName,
    string CurrentState,
    string? StartType,
    string ServiceType,
    int? ProcessId,
    IReadOnlyList<string> Dependencies,
    string AccessState,
    string RequiredPrivilege,
    string ActualExecutionPrivilege,
    DateTimeOffset ObservedAtUtc);

public sealed record ServiceListObservationResult(
    int TotalEnumerated,
    int ReturnedCount,
    string? StateFilter,
    string VisibilityNote,
    IReadOnlyList<WindowsServiceObservation> Services);

public sealed record ServiceInspectObservationResult(
    string RequestedName,
    bool Found,
    WindowsServiceObservation? Service,
    string PrivacyNote);

public sealed record NetworkInterfaceObservation(
    string InterfaceId,
    string Name,
    string Description,
    string Classification,
    string InterfaceType,
    string OperationalState,
    long? ConfiguredLinkSpeedBitsPerSecond,
    int? MtuBytes,
    IReadOnlyList<string> IPv4Addresses,
    IReadOnlyList<string> IPv6Addresses,
    string LinkSpeedNote);

public sealed record NetworkInterfacesObservationResult(
    int InterfaceCount,
    int UpCount,
    string PrivacyNote,
    IReadOnlyList<NetworkInterfaceObservation> Interfaces);

public sealed record NetworkConnectionsObservationResult(
    int TotalConnections,
    int ReturnedConnections,
    string? ProtocolFilter,
    string? StateFilter,
    IReadOnlyList<PortEndpointObservation> Connections,
    string AttributionNote);
