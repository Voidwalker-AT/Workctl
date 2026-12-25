using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

/// <summary>
/// Standard-user SC.4 / SC.4.1 service observability, elevation status/doctor, preview-first
/// service mutation facade, and wired scoped broker launch/lifecycle orchestration.
/// Never requests UAC elevation automatically and never mutates Windows services directly.
/// </summary>
public sealed class NativeServiceControlService
{
    public const string SchemaVersion = "1.0";
    private static readonly Regex ValidServiceNameRegex = new(@"^[A-Za-z0-9_.\-$]{1,128}$", RegexOptions.Compiled);

    private readonly INativeServiceControlBackend _backend;
    private readonly string? _explicitBrokerPath;
    private readonly IReadOnlySet<string>? _operatorProtectedServices;
    private readonly IReadOnlySet<string>? _explicitlyRegisteredDisposableServices;
    private readonly IScopedBrokerLauncher _brokerLauncher;
    private readonly IScopedBrokerLauncher _qualificationBrokerLauncher;
    private readonly BrokerProcessLifecycleCoordinator? _brokerLifecycle;
    private readonly BrokerDeploymentTrustHardening.IBrokerDeploymentProbe? _deploymentProbe;
    private readonly Func<string, bool>? _defaultBrokerFileExistsProbe;

    public NativeServiceControlService(
        INativeServiceControlBackend? backend = null,
        string? explicitBrokerPath = null,
        IReadOnlySet<string>? operatorProtectedServices = null,
        IScopedBrokerLauncher? brokerLauncher = null,
        BrokerProcessLifecycleCoordinator? brokerLifecycle = null,
        IReadOnlySet<string>? explicitlyRegisteredDisposableServices = null,
        IScopedBrokerLauncher? qualificationBrokerLauncher = null,
        BrokerDeploymentTrustHardening.IBrokerDeploymentProbe? deploymentProbe = null,
        Func<string, bool>? defaultBrokerFileExistsProbe = null)
    {
        _backend = backend ?? new Win32NativeServiceControlBackend();
        _explicitBrokerPath = explicitBrokerPath;
        _operatorProtectedServices = operatorProtectedServices;
        _deploymentProbe = deploymentProbe;
        _defaultBrokerFileExistsProbe = defaultBrokerFileExistsProbe;
        _brokerLauncher = brokerLauncher ?? new OperatorGatedScopedBrokerLauncher(allowRealUacLaunch: false);
        _qualificationBrokerLauncher = qualificationBrokerLauncher
            ?? brokerLauncher
            ?? new NativeScopedBrokerLauncher(
                mode: BrokerExecutionMode.RestrictedQualification,
                deploymentProbe: deploymentProbe);
        _brokerLifecycle = brokerLifecycle ?? new BrokerProcessLifecycleCoordinator(new ManagedProcessLifecycle.ProcessOwnershipLedger(Path.Combine(Path.GetTempPath(), "workctl_sc4_broker_lifecycle_ledger.json")));
        _explicitlyRegisteredDisposableServices = explicitlyRegisteredDisposableServices
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { BrokerProtocolConstants.QualificationServiceName };
    }

    public string ResolveBrokerExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(_explicitBrokerPath))
            return _explicitBrokerPath;
        string defaultCandidate = BrokerTrustValidator.ResolveDefaultBrokerExecutablePath(_defaultBrokerFileExistsProbe);
        return BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(defaultCandidate, probe: _deploymentProbe).BrokerExecutablePath
            ?? defaultCandidate;
    }

    public ElevationStatusReport GetElevationStatus()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        var sudo = Win32ElevationAndServiceInterop.InspectWindowsSudoReadOnly();
        var trust = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(_explicitBrokerPath);

        return new ElevationStatusReport(
            SchemaVersion: SchemaVersion,
            CapabilityId: "elevate.status",
            CurrentTokenElevated: tok.IsElevated,
            TokenElevationType: tok.ElevationType,
            IntegrityLevel: tok.IntegrityLevel,
            IntegrityRid: tok.IntegrityRid,
            AdministratorGroupMember: tok.IsMemberOfAdministratorsGroup,
            ElevationVerificationStatus: tok.VerificationStatus,
            BrokerExecutablePresent: trust.ExecutableExists,
            BrokerRealElevationReady: trust.IsTrustedForRealElevation,
            BrokerTrustStatus: trust.StatusCode,
            SupportedPrivilegedCapabilities: BrokerProtocolConstants.AllowedCapabilities,
            WindowsSudoAvailable: sudo.ExecutableAvailable,
            WindowsSudoConfigurationStatus: sudo.ConfigurationStatus,
            CapturedAtUtc: now,
            VerifiedCurrentTokenElevated: tok.VerifiedIsElevated,
            VerifiedAdministratorGroupMember: tok.VerifiedIsAdminGroup,
            TokenQueryError: tok.ErrorDetail);
    }

    public ElevationDoctorReport GetElevationDoctor()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ElevationStatusReport status = GetElevationStatus();
        BrokerTrustAssessment trust = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(_explicitBrokerPath);

        string elevDesc = status.VerifiedCurrentTokenElevated switch
        {
            true => "ELEVATED",
            false => "STANDARD_USER",
            null => $"UNVERIFIED ({status.ElevationVerificationStatus})"
        };

        var checks = new List<string>
        {
            $"token_elevation: {elevDesc} (type={status.TokenElevationType}, integrity={status.IntegrityLevel})",
            $"admin_group_member: {(status.VerifiedAdministratorGroupMember?.ToString() ?? "UNKNOWN")} (distinct from elevated token)",
            $"broker_executable_exists: {trust.ExecutableExists} ({trust.BrokerExecutablePath ?? "none"})",
            $"broker_trust_state: {trust.TrustTier} (sha256={trust.CanonicalExecutableSha256 ?? "none"})",
            $"broker_protected_directory: {trust.InProtectedDirectory} (reparse_free={trust.ReparsePointsAbsent})",
            $"broker_acl_protected: {trust.DirectoryAclProtected} (deps_protected={trust.DependenciesTrusted}, writable_by_standard_users={trust.WritableByStandardUsers})",
            $"windows_sudo: available={status.WindowsSudoAvailable}, config={status.WindowsSudoConfigurationStatus} (read-only; not modified)",
            "real_uac_qualification: NOT_EXECUTED (requires separate explicit operator authorization)"
        };

        var blockers = new List<string>(trust.Prerequisites);
        if (trust.UntrustedLocationReason is not null)
            blockers.Insert(0, trust.UntrustedLocationReason);

        return new ElevationDoctorReport(
            SchemaVersion: SchemaVersion,
            CapabilityId: "elevate.doctor",
            Status: status,
            BrokerTrust: trust,
            Checks: checks,
            BlockingPrerequisites: blockers,
            OverallReadiness: trust.IsTrustedForRealElevation ? BrokerTrustState.OperatorQualificationPending : ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
            CapturedAtUtc: now);
    }

    public ServiceDependenciesResult GetServiceDependencies(string? requestedName)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(requestedName))
            return new ServiceDependenciesResult(SchemaVersion, "svc.dependencies", string.Empty, null, null, false,
                null, null, null, null, [], [], [], "UNAVAILABLE", "UNAVAILABLE", 0, 0, 0, 0,
                "INVALID_ARGUMENTS", "Service name is required for 'svc dependencies'.", now);

        string name = requestedName.Trim();
        if (ContainsWildcardOrBulkSyntax(name))
            return new ServiceDependenciesResult(SchemaVersion, "svc.dependencies", name, null, null, false,
                null, null, null, null, [], [], [], "UNAVAILABLE", "UNAVAILABLE", 0, 0, 0, 0,
                "INVALID_SERVICE_NAME", "Wildcards and bulk service selectors are rejected.", now);

        ServiceQueryResult q = _backend.InspectService(name);
        if (q.NotFound)
            return new ServiceDependenciesResult(SchemaVersion, "svc.dependencies", name, null, null, false,
                null, null, null, null, [], [], [], "UNAVAILABLE", "UNAVAILABLE", 0, 0, 0, 0,
                "SERVICE_NOT_FOUND", $"Service '{name}' was not found.", now);
        if (q.AccessDenied)
            return new ServiceDependenciesResult(SchemaVersion, "svc.dependencies", name, name, null, true,
                "UNKNOWN", null, null, null, [], [], [], "ACCESS_DENIED", "ACCESS_DENIED", 0, 0, 5, 0,
                "ACCESS_DENIED", $"Access denied querying service '{name}'.", now);
        if (q.Service is null || q.Error is not null)
            return new ServiceDependenciesResult(SchemaVersion, "svc.dependencies", name, null, null, false,
                null, null, null, null, [], [], [], "UNAVAILABLE", "UNAVAILABLE", 0, 0, 0, 0,
                "SERVICE_QUERY_FAILED", q.Error ?? "Service query failed.", now);

        var s = q.Service;
        var deps = s.DependentServices.Select(d => new ServiceDependencyItem(d.ServiceName, d.DisplayName, d.CurrentState)).ToList();
        return new ServiceDependenciesResult(SchemaVersion, "svc.dependencies", name, s.CanonicalServiceName, s.DisplayName,
            true, s.CurrentState, s.StartupType, s.ServiceType, s.ProcessId, s.AcceptedControls, s.Dependencies, deps,
            s.ConfigAvailability, s.DependentsAvailability, s.CheckPoint, s.WaitHintMs, s.Win32ExitCode, s.ServiceSpecificExitCode,
            null, $"Inspected dependencies and dependents for '{s.CanonicalServiceName}' ({s.CurrentState}).", now);
    }

    public ServiceMutationPreviewResult EvaluateServiceMutation(string capabilityId, string? requestedName, bool dryRun, bool executeRequested)
    {
        var sw = Stopwatch.StartNew();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string op = capabilityId.ToLowerInvariant() switch
        {
            "svc.start" => "start",
            "svc.stop" => "stop",
            "svc.restart" => "restart",
            _ => "unknown"
        };
        string mode = dryRun ? "DRY_RUN" : (executeRequested ? "EXECUTE_REQUESTED" : "PREVIEW");

        if (op == "unknown")
            return Blocked(capabilityId, mode, requestedName ?? string.Empty, op, "CAPABILITY_NOT_ALLOWLISTED",
                $"Unsupported service mutation capability '{capabilityId}'.", sw, now);

        if (string.IsNullOrWhiteSpace(requestedName))
            return Blocked(capabilityId, mode, string.Empty, op, "INVALID_ARGUMENTS",
                $"Canonical service name is required for '{capabilityId}'.", sw, now);

        string name = requestedName.Trim();
        if (ContainsWildcardOrBulkSyntax(name) || !ValidServiceNameRegex.IsMatch(name))
            return Blocked(capabilityId, mode, name, op, "INVALID_SERVICE_NAME",
                $"Service target '{name}' rejected: wildcards, bulk lists, paths, and shell syntax are forbidden.", sw, now);

        ServiceQueryResult q = _backend.InspectService(name);
        if (q.NotFound)
        {
            var all = _backend.EnumerateServices();
            var dispMatches = all.Where(x => x.DisplayName.Contains(name, StringComparison.OrdinalIgnoreCase)).Take(5).ToList();
            if (dispMatches.Count > 0)
                return Blocked(capabilityId, mode, name, op, "AMBIGUOUS_DISPLAY_NAME_REJECTED",
                    $"'{name}' is not an exact canonical service name; display-name matches ({string.Join(", ", dispMatches.Select(m => m.ServiceName))}) are rejected. Specify an exact canonical service name.", sw, now);
            return Blocked(capabilityId, mode, name, op, "SERVICE_NOT_FOUND", $"Service '{name}' was not found.", sw, now);
        }

        if (q.AccessDenied)
            return Blocked(capabilityId, mode, name, op, "ACCESS_DENIED",
                $"Access denied inspecting service '{name}'. WorkCtl does not automatically elevate after ACCESS_DENIED.", sw, now);

        if (q.Service is null || q.Error is not null)
            return Blocked(capabilityId, mode, name, op, "SERVICE_INSPECTION_FAILED",
                $"Service inspection failed ({q.Error ?? "unavailable"}); failing closed.", sw, now);

        var live = q.Service;
        ServiceProtectionDecision policy = ServiceProtectionPolicy.Evaluate(
            live, _operatorProtectedServices, launchProtectionStatus: live.LaunchProtectionStatus, rejectSharedHostProcess: true, explicitlyRegisteredDisposableServices: _explicitlyRegisteredDisposableServices);
        var activeDeps = live.DependentServices
            .Where(d => !string.Equals(d.CurrentState, "STOPPED", StringComparison.OrdinalIgnoreCase))
            .Select(d => new ServiceDependencyItem(d.ServiceName, d.DisplayName, d.CurrentState))
            .ToList();

        var consequences = BuildExpectedConsequences(op, live, activeDeps);
        string verifyAvail = string.Equals(live.ConfigAvailability, "AVAILABLE", StringComparison.OrdinalIgnoreCase)
            ? "NATIVE_SCM_STATUS_AVAILABLE" : "DEGRADED";

        if (!policy.Allowed)
        {
            return new ServiceMutationPreviewResult(SchemaVersion, capabilityId, mode, ServiceMutationOutcomeStatus.Blocked,
                false, false, name, live.CanonicalServiceName, live.DisplayName, live.CurrentState, op, live.StartupType,
                live.ServiceType, live.ProcessId, live.Dependencies, activeDeps, live.ConfigAvailability, live.DependentsAvailability,
                "elevated_scoped_broker", consequences, policy, verifyAvail, policy.ReasonCode, policy.ReasonMessage, sw.ElapsedMilliseconds, now);
        }

        if ((op is "stop" or "restart") && activeDeps.Count > 0)
        {
            return new ServiceMutationPreviewResult(SchemaVersion, capabilityId, mode, ServiceMutationOutcomeStatus.Blocked,
                false, false, name, live.CanonicalServiceName, live.DisplayName, live.CurrentState, op, live.StartupType,
                live.ServiceType, live.ProcessId, live.Dependencies, activeDeps, live.ConfigAvailability, live.DependentsAvailability,
                "elevated_scoped_broker", consequences, policy, verifyAvail, "ACTIVE_DEPENDENT_SERVICES_CONFLICT",
                $"Blocked: '{live.CanonicalServiceName}' has {activeDeps.Count} active dependent service(s).", sw.ElapsedMilliseconds, now);
        }

        if (op is "start" or "restart")
        {
            if (string.Equals(live.StartupType, "Disabled", StringComparison.OrdinalIgnoreCase))
                return new ServiceMutationPreviewResult(SchemaVersion, capabilityId, mode, ServiceMutationOutcomeStatus.Blocked,
                    false, false, name, live.CanonicalServiceName, live.DisplayName, live.CurrentState, op, live.StartupType,
                    live.ServiceType, live.ProcessId, live.Dependencies, activeDeps, live.ConfigAvailability, live.DependentsAvailability,
                    "elevated_scoped_broker", consequences, policy, verifyAvail, "SERVICE_DISABLED",
                    $"Blocked: '{live.CanonicalServiceName}' is Disabled and cannot {op}.", sw.ElapsedMilliseconds, now);

            string? depGroup = live.Dependencies.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d) && d.StartsWith('+'));
            if (depGroup is not null)
                return new ServiceMutationPreviewResult(SchemaVersion, capabilityId, mode, ServiceMutationOutcomeStatus.Blocked,
                    false, false, name, live.CanonicalServiceName, live.DisplayName, live.CurrentState, op, live.StartupType,
                    live.ServiceType, live.ProcessId, live.Dependencies, activeDeps, live.ConfigAvailability, live.DependentsAvailability,
                    "elevated_scoped_broker", consequences, policy, verifyAvail, "UNRESOLVED_DEPENDENCY_GROUP",
                    $"Blocked: '{live.CanonicalServiceName}' depends on unresolved load-order group '{depGroup}'.", sw.ElapsedMilliseconds, now);
        }

        if (executeRequested && !dryRun)
        {
            BrokerTrustAssessment trust = BrokerDeploymentTrustHardening.AssessBrokerDeploymentStrict(_explicitBrokerPath);
            if (!trust.IsTrustedForRealElevation)
            {
                return new ServiceMutationPreviewResult(SchemaVersion, capabilityId, mode, ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                    false, false, name, live.CanonicalServiceName, live.DisplayName, live.CurrentState, op, live.StartupType,
                    live.ServiceType, live.ProcessId, live.Dependencies, activeDeps, live.ConfigAvailability, live.DependentsAvailability,
                    "elevated_scoped_broker", consequences, policy, verifyAvail, ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
                    $"Real privileged execution is blocked: {trust.UntrustedLocationReason ?? "Protected broker deployment and operator UAC qualification are required."}",
                    sw.ElapsedMilliseconds, now);
            }
        }

        string status = dryRun ? ServiceMutationOutcomeStatus.DryRun : ServiceMutationOutcomeStatus.PreviewOnly;
        return new ServiceMutationPreviewResult(SchemaVersion, capabilityId, mode, status,
            Mutated: false, ElevationRequested: false, name, live.CanonicalServiceName, live.DisplayName, live.CurrentState,
            op, live.StartupType, live.ServiceType, live.ProcessId, live.Dependencies, activeDeps, live.ConfigAvailability,
            live.DependentsAvailability, "elevated_scoped_broker", consequences, policy, verifyAvail, null,
            $"{status}: '{live.CanonicalServiceName}' ({live.CurrentState}) -> {op}. No mutation performed; no UAC elevation requested.",
            sw.ElapsedMilliseconds, now);
    }

    public async Task<(ServiceMutationPreviewResult Preview, BrokerLaunchOutcome? BrokerOutcome)> ExecuteServiceMutationViaBrokerAsync(
        string capabilityId,
        string? requestedName,
        bool executeRequested,
        CancellationToken ct = default,
        bool qualificationMode = false)
    {
        ServiceMutationPreviewResult preview = EvaluateServiceMutation(capabilityId, requestedName, dryRun: !executeRequested, executeRequested: executeRequested);
        if (!executeRequested)
            return (preview, null);

        if (preview.Status == ServiceMutationOutcomeStatus.Blocked)
            return (preview, null);

        string targetName = preview.CanonicalServiceName ?? requestedName ?? string.Empty;
        var liveSnap = _backend.InspectService(targetName).Service;

        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using Process cur = Process.GetCurrentProcess();
        long creationTicks = 0;
        try { creationTicks = cur.StartTime.ToUniversalTime().Ticks; } catch { }
        DateTimeOffset now = DateTimeOffset.UtcNow;

        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string reqId = $"req-{Guid.NewGuid():N}";
        var req = new BrokerRequest(
            ProtocolVersion: BrokerProtocolConstants.ProtocolVersion,
            RequestId: reqId,
            Nonce: nonce,
            CapabilityId: capabilityId,
            Operation: preview.RequestedOperation,
            CanonicalServiceName: targetName,
            ExpectedCurrentState: preview.CurrentState ?? "UNKNOWN",
            ExpectedStartupType: preview.StartupType,
            ExpectedServiceType: preview.ServiceType,
            CallerUserSid: tok.UserSid ?? string.Empty,
            CallerSessionId: tok.SessionId,
            CallerPid: cur.Id,
            CreatedAtUtc: now,
            ExpiresAtUtc: now.AddSeconds(BrokerProtocolConstants.MaxRequestLifetimeSeconds),
            ExpectedConsequences: preview.ExpectedConsequences,
            CallerCreationTicks: creationTicks,
            ExpectedBinaryPath: liveSnap?.BinaryPath,
            ExpectedServiceAccount: liveSnap?.ServiceAccount,
            ExpectedLaunchProtectionStatus: liveSnap?.LaunchProtectionStatus,
            ExpectedConfigFingerprint: liveSnap?.ConfigFingerprint,
            QualificationMode: qualificationMode);

        string brokerPath = ResolveBrokerExecutablePath();
        IScopedBrokerLauncher launcher = qualificationMode ? _qualificationBrokerLauncher : _brokerLauncher;
        BrokerLaunchOutcome outcome = await launcher.LaunchAndExecuteAsync(brokerPath, req, ct, lifecycle: _brokerLifecycle, runId: qualificationMode ? "sc4-qual" : "sc4-exec").ConfigureAwait(false);
        return (preview, outcome);
    }

    /// <summary>
    /// Actual production CLI qualification entry point (OG-02).
    /// Strictly binds the verified disposable service (QualDisposableTestSvc), constructs the typed request
    /// with verified executable SHA-256 content identity, registers broker ownership, executes authenticated
    /// dual-peer IPC through the restricted qualification launcher, and reports actual exit status.
    /// </summary>
    public async Task<ServiceQualificationExecutionResult> ExecuteQualificationViaBrokerAsync(
        string capabilityId,
        string? requestedName,
        CancellationToken ct = default,
        string? expectedExecutableSha256Override = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string op = capabilityId.ToLowerInvariant() switch
        {
            "svc.start" => "start",
            "svc.stop" => "stop",
            "svc.restart" => "restart",
            _ => "unknown"
        };

        string reqName = (requestedName ?? string.Empty).Trim();
        if (op == "unknown")
        {
            return new ServiceQualificationExecutionResult(SchemaVersion, capabilityId, reqName, null, op, true,
                ServiceMutationOutcomeStatus.Blocked, false, 2, "CAPABILITY_NOT_ALLOWLISTED",
                $"Capability '{capabilityId}' is not allowed for disposable service qualification.", null, null, now);
        }

        if (!string.Equals(reqName, BrokerProtocolConstants.QualificationServiceName, StringComparison.OrdinalIgnoreCase))
        {
            return new ServiceQualificationExecutionResult(SchemaVersion, capabilityId, reqName, null, op, true,
                ServiceMutationOutcomeStatus.BrokerRealElevationBlocked, false, 2, "QUALIFICATION_SCOPE_VIOLATION",
                $"Restricted qualification exclusively permits '{BrokerProtocolConstants.QualificationServiceName}'; rejected '{reqName}'.",
                null, null, now);
        }

        ServiceMutationPreviewResult preview = EvaluateServiceMutation(capabilityId, reqName, dryRun: true, executeRequested: false);
        if (preview.Status == ServiceMutationOutcomeStatus.Blocked)
        {
            return new ServiceQualificationExecutionResult(SchemaVersion, capabilityId, reqName, preview.CanonicalServiceName, op, true,
                preview.Status, false, 1, preview.ErrorCode ?? "QUALIFICATION_PRECONDITION_BLOCKED",
                preview.Message, preview, null, now);
        }

        string targetName = preview.CanonicalServiceName ?? BrokerProtocolConstants.QualificationServiceName;
        var liveSnap = _backend.InspectService(targetName).Service;
        if (liveSnap is null)
        {
            return new ServiceQualificationExecutionResult(SchemaVersion, capabilityId, reqName, targetName, op, true,
                ServiceMutationOutcomeStatus.Blocked, false, 1, "SERVICE_INSPECTION_FAILED",
                $"Failed to inspect live metadata for '{targetName}'.", preview, null, now);
        }

        string? exeSha = expectedExecutableSha256Override;
        if (string.IsNullOrWhiteSpace(exeSha) &&
            DefaultQualificationExecutableVerifier.TryExtractExactExecutablePath(liveSnap.BinaryPath, out string? canonExe, out _) &&
            canonExe is not null && File.Exists(canonExe))
        {
            try
            {
                using var fs = File.OpenRead(canonExe);
                exeSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            }
            catch { }
        }

        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        using Process cur = Process.GetCurrentProcess();
        long creationTicks;
        try { creationTicks = cur.StartTime.ToUniversalTime().Ticks; }
        catch (Exception ex)
        {
            return new ServiceQualificationExecutionResult(SchemaVersion, capabilityId, reqName, targetName, op, true,
                ServiceMutationOutcomeStatus.VerificationUnavailable, false, 1, "CALLER_IDENTITY_UNAVAILABLE",
                $"Failed to query caller process creation timestamp: {ex.Message}", preview, null, now);
        }

        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string reqId = $"req-{Guid.NewGuid():N}";
        var req = new BrokerRequest(
            ProtocolVersion: BrokerProtocolConstants.ProtocolVersion,
            RequestId: reqId,
            Nonce: nonce,
            CapabilityId: capabilityId,
            Operation: op,
            CanonicalServiceName: targetName,
            ExpectedCurrentState: liveSnap.CurrentState,
            ExpectedStartupType: liveSnap.StartupType,
            ExpectedServiceType: liveSnap.ServiceType,
            CallerUserSid: tok.UserSid ?? string.Empty,
            CallerSessionId: tok.SessionId,
            CallerPid: cur.Id,
            CreatedAtUtc: now,
            ExpiresAtUtc: now.AddSeconds(BrokerProtocolConstants.MaxRequestLifetimeSeconds),
            ExpectedConsequences: preview.ExpectedConsequences,
            CallerCreationTicks: creationTicks,
            ExpectedBinaryPath: liveSnap.BinaryPath,
            ExpectedServiceAccount: liveSnap.ServiceAccount,
            ExpectedLaunchProtectionStatus: liveSnap.LaunchProtectionStatus,
            ExpectedConfigFingerprint: liveSnap.ConfigFingerprint,
            QualificationMode: true,
            ExpectedExecutableSha256: exeSha);

        string brokerPath = ResolveBrokerExecutablePath();

        BrokerLaunchOutcome outcome = await _qualificationBrokerLauncher.LaunchAndExecuteAsync(
            brokerPath, req, ct, lifecycle: _brokerLifecycle, runId: "sc4-qual").ConfigureAwait(false);

        string effectiveStatus = outcome.Response?.Status ?? outcome.StatusCode;
        string? effectiveErr = outcome.Response?.ErrorCode ?? (outcome.StatusCode == ServiceMutationOutcomeStatus.VerifiedDesiredState ? null : outcome.StatusCode);
        bool opSucceeded = outcome.Launched &&
            outcome.ExitVerified &&
            (string.Equals(effectiveStatus, ServiceMutationOutcomeStatus.VerifiedDesiredState, StringComparison.Ordinal) ||
             string.Equals(effectiveStatus, ServiceMutationOutcomeStatus.AlreadyInDesiredState, StringComparison.Ordinal));
        if (outcome.Launched && !outcome.ExitVerified &&
            (string.Equals(effectiveStatus, ServiceMutationOutcomeStatus.VerifiedDesiredState, StringComparison.Ordinal) ||
             string.Equals(effectiveStatus, ServiceMutationOutcomeStatus.AlreadyInDesiredState, StringComparison.Ordinal)))
        {
            effectiveStatus = ServiceMutationOutcomeStatus.VerificationUnavailable;
            effectiveErr = "BROKER_EXIT_UNVERIFIED";
        }

        int exitCode = opSucceeded ? 0 : 1;
        return new ServiceQualificationExecutionResult(
            SchemaVersion: SchemaVersion,
            CapabilityId: capabilityId,
            RequestedName: reqName,
            CanonicalServiceName: targetName,
            Operation: op,
            QualificationMode: true,
            Status: effectiveStatus,
            Succeeded: opSucceeded,
            ExitCode: exitCode,
            ErrorCode: opSucceeded ? null : effectiveErr,
            Message: outcome.Response?.Message ?? outcome.Message,
            Preview: preview,
            BrokerOutcome: outcome,
            CapturedAtUtc: DateTimeOffset.UtcNow);
    }
    private static bool ContainsWildcardOrBulkSyntax(string s)
        => s.Contains('*') || s.Contains('?') || s.Contains(',') || s.Contains(';') || s.Contains('|') || s.Contains('&') || s.Contains(' ');

    private static IReadOnlyList<string> BuildExpectedConsequences(
        string op, Win32ElevationAndServiceInterop.RawExtendedServiceRecord live, List<ServiceDependencyItem> activeDeps)
    {
        var list = new List<string>
        {
            $"Requested operation '{op}' on canonical service '{live.CanonicalServiceName}' (currently {live.CurrentState}).",
            "Requires scoped elevated broker with explicit elevated-side confirmation (no automatic UAC or main-UI elevation)."
        };
        if (op == "stop" || op == "restart")
        {
            list.Add("Active connections or in-memory state held by this service cannot be automatically rolled back.");
            if (activeDeps.Count > 0)
                list.Add($"Blocked by {activeDeps.Count} active dependent service(s): {string.Join(", ", activeDeps.Select(d => d.ServiceName))}.");
        }
        if ((op == "start" || op == "restart") && live.Dependencies.Count > 0)
            list.Add($"Declared dependencies ({string.Join(", ", live.Dependencies)}) must already be running; implicit dependency starts are blocked.");
        return list;
    }

    private static ServiceMutationPreviewResult Blocked(
        string cap, string mode, string reqName, string op, string code, string msg, Stopwatch sw, DateTimeOffset now)
        => new(SchemaVersion, cap, mode, ServiceMutationOutcomeStatus.Blocked, false, false, reqName, null, null, null,
            op, null, null, null, [], [], "UNAVAILABLE", "UNAVAILABLE", "elevated_scoped_broker", [], null,
            "UNAVAILABLE", code, msg, sw.ElapsedMilliseconds, now);
}
