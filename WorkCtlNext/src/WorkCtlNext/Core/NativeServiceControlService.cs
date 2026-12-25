using System.Diagnostics;
using System.Text.RegularExpressions;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

/// <summary>
/// Standard-user SC.4 service observability, elevation status/doctor, and preview-first
/// service mutation facade (Sec 12, 13, 14, 23).
/// Never requests UAC elevation automatically and never mutates Windows services directly.
/// </summary>
public sealed class NativeServiceControlService
{
    public const string SchemaVersion = "1.0";
    private static readonly Regex ValidServiceNameRegex = new(@"^[A-Za-z0-9_.\-$]{1,128}$", RegexOptions.Compiled);

    private readonly INativeServiceControlBackend _backend;
    private readonly string? _explicitBrokerPath;
    private readonly IReadOnlySet<string>? _operatorProtectedServices;

    public NativeServiceControlService(
        INativeServiceControlBackend? backend = null,
        string? explicitBrokerPath = null,
        IReadOnlySet<string>? operatorProtectedServices = null)
    {
        _backend = backend ?? new Win32NativeServiceControlBackend();
        _explicitBrokerPath = explicitBrokerPath;
        _operatorProtectedServices = operatorProtectedServices;
    }

    public ElevationStatusReport GetElevationStatus()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var tok = Win32ElevationAndServiceInterop.InspectCurrentTokenReadOnly();
        var sudo = Win32ElevationAndServiceInterop.InspectWindowsSudoReadOnly();
        var trust = BrokerTrustValidator.AssessBrokerExecutable(_explicitBrokerPath);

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
            CapturedAtUtc: now);
    }

    public ElevationDoctorReport GetElevationDoctor()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ElevationStatusReport status = GetElevationStatus();
        BrokerTrustAssessment trust = BrokerTrustValidator.AssessBrokerExecutable(_explicitBrokerPath);

        var checks = new List<string>
        {
            $"token_elevation: {(status.CurrentTokenElevated ? "ELEVATED" : "STANDARD_USER")} (type={status.TokenElevationType}, integrity={status.IntegrityLevel})",
            $"admin_group_member: {status.AdministratorGroupMember} (distinct from elevated token)",
            $"broker_executable_exists: {trust.ExecutableExists} ({trust.BrokerExecutablePath ?? "none"})",
            $"broker_protected_directory: {trust.InProtectedDirectory}",
            $"broker_acl_protected: {trust.DirectoryAclProtected} (writable_by_standard_users={trust.WritableByStandardUsers})",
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
            OverallReadiness: trust.IsTrustedForRealElevation ? "READY_FOR_OPERATOR_QUALIFICATION" : ServiceMutationOutcomeStatus.BrokerRealElevationBlocked,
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

        // Reject ambiguous display-name matches if exact canonical service name does not exist.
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
        ServiceProtectionDecision policy = ServiceProtectionPolicy.Evaluate(live, _operatorProtectedServices);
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

        if (executeRequested && !dryRun)
        {
            BrokerTrustAssessment trust = BrokerTrustValidator.AssessBrokerExecutable(_explicitBrokerPath);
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
        if (op == "start" && live.Dependencies.Count > 0)
            list.Add($"Declared dependencies ({string.Join(", ", live.Dependencies)}) must already be running; implicit dependency starts are blocked.");
        return list;
    }

    private static ServiceMutationPreviewResult Blocked(
        string cap, string mode, string reqName, string op, string code, string msg, Stopwatch sw, DateTimeOffset now)
        => new(SchemaVersion, cap, mode, ServiceMutationOutcomeStatus.Blocked, false, false, reqName, null, null, null,
            op, null, null, null, [], [], "UNAVAILABLE", "UNAVAILABLE", "elevated_scoped_broker", [], null,
            "UNAVAILABLE", code, msg, sw.ElapsedMilliseconds, now);
}