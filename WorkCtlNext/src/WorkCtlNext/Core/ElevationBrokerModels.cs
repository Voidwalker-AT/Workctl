using System.Text.Json.Serialization;

namespace WorkCtlNext.Core;

public static class BrokerProtocolConstants
{
    public const string ProtocolVersion = "1.0";
    public const int MaxFrameBytes = 32 * 1024;
    public const int MaxJsonDepth = 8;
    public const int MaxRequestLifetimeSeconds = 120;
    public const int MaxConnectTimeoutMs = 5000;
    public const int MaxReadWriteTimeoutMs = 10000;
    public const int DefaultConnectTimeoutMs = 10000;
    public const int DefaultConfirmationTimeoutMs = 45000;
    public const int DefaultOperationExecutionBudgetMs = 20000;
    public const int DefaultResponseTimeoutMs = 70000;
    public const int MaxResponseTimeoutMs = 115000;
    public const int DefaultExitWaitTimeoutMs = 10000;
    public const int DefaultPollBudgetMs = 15000;
    public static readonly string[] AllowedCapabilities = ["svc.start", "svc.stop", "svc.restart"];
    public const string ApprovedProductionBrokerExePath = @"C:\Program Files\WorkCtl\ElevationBroker\WorkCtl.ElevationBroker.exe";
    public const string QualificationFixtureManifestFileName = "qualification_fixture_manifest.json";
    public const string QualificationServiceName = "QualDisposableTestSvc";
    public const string QualificationServiceExeName = "QualDisposableTestSvc.exe";
    public const string ApprovedQualificationServiceExePath = @"C:\Program Files\WorkCtl\Qualification\QualDisposableTestSvc.exe";
    public const string ApprovedQualificationServiceAccount = @"NT AUTHORITY\LocalService";
    public const string ApprovedQualificationStartupType = "Manual";
    public const string ApprovedQualificationLaunchProtection = "NONE";
}

public static class ServiceMutationOutcomeStatus
{
    public const string PreviewOnly = "PREVIEW_ONLY";
    public const string DryRun = "DRY_RUN";
    public const string Blocked = "BLOCKED";
    public const string AlreadyInDesiredState = "ALREADY_IN_DESIRED_STATE";
    public const string NativeRequestAccepted = "NATIVE_REQUEST_ACCEPTED";
    public const string NativeRequestRejected = "NATIVE_REQUEST_REJECTED";
    public const string TransitionPending = "TRANSITION_PENDING";
    public const string VerifiedDesiredState = "VERIFIED_DESIRED_STATE";
    public const string Timeout = "TIMEOUT";
    public const string CancelledBeforeAuthorization = "CANCELLED_BEFORE_AUTHORIZATION";
    public const string CancelledBeforeDispatch = "CANCELLED_BEFORE_DISPATCH";
    public const string CancelledAfterDispatchPending = "CANCELLED_AFTER_DISPATCH_PENDING";
    public const string VerificationUnavailable = "VERIFICATION_UNAVAILABLE";
    public const string DispatchInProgress = "DISPATCH_IN_PROGRESS";
    public const string OutcomeUnknown = "OUTCOME_UNKNOWN";
    public const string PartialFailure = "PARTIAL_FAILURE";
    public const string PartialRestartFailed = "PARTIAL_RESTART_FAILED";
    public const string BrokerRealElevationBlocked = "BROKER_REAL_ELEVATION_BLOCKED";
}

/// <summary>
/// Versioned typed broker request (SC.4 Sec 10). All client-supplied fields are untrusted
/// and independently revalidated by the broker before any elevated confirmation or native call.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrokerRequest(
    string ProtocolVersion,
    string RequestId,
    string CapabilityId,
    string Operation,
    string CanonicalServiceName,
    string CallerUserSid,
    int CallerSessionId,
    int CallerPid,
    string ExpectedCurrentState,
    string? ExpectedStartupType,
    string? ExpectedServiceType,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string Nonce,
    IReadOnlyList<string> ExpectedConsequences,
    long? CallerCreationTicks = null,
    string? PipeInstanceId = null,
    string? ExpectedBinaryPath = null,
    string? ExpectedServiceAccount = null,
    string? ExpectedLaunchProtectionStatus = null,
    string? ExpectedConfigFingerprint = null,
    bool QualificationMode = false,
    string? ExpectedExecutableSha256 = null);

public sealed record ServiceStepOutcome(
    string StepName,
    bool Dispatched,
    string NativeResult,
    string VerificationStatus,
    string? ObservedStateAfter,
    int Win32Error,
    uint ServiceSpecificError,
    long DurationMs,
    string? Detail);

public sealed record BrokerResponse(
    string ProtocolVersion,
    string RequestId,
    string Status,
    bool Authorized,
    bool ElevatedSideConfirmed,
    string CapabilityId,
    string CanonicalServiceName,
    string? PreActionState,
    string NativeResult,
    string? PostActionState,
    string VerificationStatus,
    string CancellationStatus,
    bool PartialRestartFailed,
    ServiceStepOutcome? StopStep,
    ServiceStepOutcome? StartStep,
    long DurationMs,
    int Win32Error,
    uint ServiceSpecificError,
    string? ErrorCode,
    string Message,
    DateTimeOffset CompletedAtUtc);

public sealed record BrokerTrustAssessment(
    bool IsTrustedForRealElevation,
    string StatusCode,
    string? BrokerExecutablePath,
    bool ExecutableExists,
    bool InProtectedDirectory,
    bool DirectoryAclProtected,
    bool WritableByStandardUsers,
    string? UntrustedLocationReason,
    IReadOnlyList<string> Prerequisites,
    bool OwnerTrusted = false,
    bool AncestorDirsTrusted = false,
    bool DependenciesTrusted = false,
    bool ReparsePointsAbsent = false,
    bool EnvironmentAndCwdSafe = false,
    string TrustTier = "REAL_EXECUTION_BLOCKED",
    string? CanonicalExecutableSha256 = null,
    bool ProtectedDeploymentMetadataVerified = false,
    bool RestrictedQualificationEligible = false,
    bool RestrictedQualificationAuthorized = false,
    bool LiveQualificationCompleted = false,
    bool GeneralProductionExecutionAuthorized = false);

public sealed record ElevationStatusReport(
    string SchemaVersion,
    string CapabilityId,
    bool CurrentTokenElevated,
    string TokenElevationType,
    string IntegrityLevel,
    uint? IntegrityRid,
    bool AdministratorGroupMember,
    string ElevationVerificationStatus,
    bool BrokerExecutablePresent,
    bool BrokerRealElevationReady,
    string BrokerTrustStatus,
    IReadOnlyList<string> SupportedPrivilegedCapabilities,
    bool WindowsSudoAvailable,
    string WindowsSudoConfigurationStatus,
    DateTimeOffset CapturedAtUtc,
    bool? VerifiedCurrentTokenElevated = null,
    bool? VerifiedAdministratorGroupMember = null,
    string? TokenQueryError = null);

public sealed record ElevationDoctorReport(
    string SchemaVersion,
    string CapabilityId,
    ElevationStatusReport Status,
    BrokerTrustAssessment BrokerTrust,
    IReadOnlyList<string> Checks,
    IReadOnlyList<string> BlockingPrerequisites,
    string OverallReadiness,
    DateTimeOffset CapturedAtUtc);

public sealed record ServiceDependencyItem(
    string ServiceName,
    string DisplayName,
    string CurrentState);

public sealed record ServiceDependenciesResult(
    string SchemaVersion,
    string CapabilityId,
    string RequestedName,
    string? CanonicalServiceName,
    string? DisplayName,
    bool Found,
    string? CurrentState,
    string? StartupType,
    string? ServiceType,
    int? ProcessId,
    IReadOnlyList<string> AcceptedControls,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<ServiceDependencyItem> DependentServices,
    string ConfigAvailability,
    string DependentsAvailability,
    uint CheckPoint,
    uint WaitHintMs,
    uint Win32ExitCode,
    uint ServiceSpecificExitCode,
    string? ErrorCode,
    string Message,
    DateTimeOffset CapturedAtUtc);

public sealed record ServiceProtectionDecision(
    bool Allowed,
    string ReasonCode,
    string ReasonMessage,
    string Classification);

public sealed record ServiceMutationPreviewResult(
    string SchemaVersion,
    string CapabilityId,
    string Mode,
    string Status,
    bool Mutated,
    bool ElevationRequested,
    string RequestedName,
    string? CanonicalServiceName,
    string? DisplayName,
    string? CurrentState,
    string RequestedOperation,
    string? StartupType,
    string? ServiceType,
    int? ProcessId,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<ServiceDependencyItem> ActiveDependentServices,
    string ConfigAvailability,
    string DependentsAvailability,
    string RequiredPrivilege,
    IReadOnlyList<string> ExpectedConsequences,
    ServiceProtectionDecision? ProtectionPolicy,
    string VerificationAvailability,
    string? ErrorCode,
    string Message,
    long DurationMs,
    DateTimeOffset CapturedAtUtc);

public sealed record ServiceAuditReceipt(
    string RequestId,
    string CapabilityId,
    string CanonicalTarget,
    string CallerIdentityClassification,
    string AuthorizationResult,
    string PrivilegeBoundary,
    string? PreActionState,
    string NativeResult,
    string? PostActionState,
    string VerificationStatus,
    string CancellationStatus,
    long DurationMs,
    int Win32Error,
    string? ErrorCode,
    DateTimeOffset TimestampUtc);
public static class BrokerTrustState
{
    public const string BrokerPresent = "BROKER_PRESENT";
    public const string DeploymentMetadataVerified = "DEPLOYMENT_METADATA_VERIFIED";
    public const string ProtectedDeploymentVerified = "PROTECTED_DEPLOYMENT_VERIFIED";
    public const string OperatorQualificationPending = "OPERATOR_QUALIFICATION_PENDING";
    public const string RealExecutionBlocked = "REAL_EXECUTION_BLOCKED";
}

public sealed record BrokerClientIdentity(
    int Pid,
    long CreationTicks,
    int SessionId,
    string UserSid,
    uint IntegrityRid,
    string? PipeInstanceId = null);

public sealed record AuthoritativeConfirmationPrompt(
    string CanonicalServiceName,
    string Operation,
    string CurrentVerifiedState,
    IReadOnlyList<string> RelevantDependencies,
    IReadOnlyList<string> ActiveDependentServices,
    IReadOnlyList<string> AuthoritativeConsequences,
    IReadOnlyList<string> IrreversibleEffects,
    string RequiredPrivilege,
    DateTimeOffset ExpiresAtUtc);

public sealed record BrokerServerIdentity(
    int Pid,
    long CreationTicks,
    string ExecutablePath,
    string PipeName,
    bool LocalConnection);

public sealed record ServiceQualificationExecutionResult(
    string SchemaVersion,
    string CapabilityId,
    string RequestedName,
    string? CanonicalServiceName,
    string Operation,
    bool QualificationMode,
    string Status,
    bool Succeeded,
    int ExitCode,
    string? ErrorCode,
    string Message,
    ServiceMutationPreviewResult? Preview,
    BrokerLaunchOutcome? BrokerOutcome,
    DateTimeOffset CapturedAtUtc);
