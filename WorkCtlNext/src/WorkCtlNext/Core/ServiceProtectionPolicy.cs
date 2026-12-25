using WorkCtlNext.Providers;

namespace WorkCtlNext.Core;

public sealed record ServiceQueryResult(
    Win32ElevationAndServiceInterop.RawExtendedServiceRecord? Service,
    bool NotFound,
    bool AccessDenied,
    string? Error);

public sealed record ServiceDispatchResult(bool Accepted, int Win32Error, uint ServiceSpecificError, string? Detail);

public interface INativeServiceControlBackend
{
    ServiceQueryResult InspectService(string canonicalServiceName);
    IReadOnlyList<Win32HardwareObservabilityInterop.RawServiceRecord> EnumerateServices();
    ServiceDispatchResult StartService(string canonicalServiceName);
    ServiceDispatchResult StopService(string canonicalServiceName);
}

public sealed class Win32NativeServiceControlBackend : INativeServiceControlBackend
{
    public ServiceQueryResult InspectService(string canonicalServiceName)
    {
        var (svc, nf, ad, err) = Win32ElevationAndServiceInterop.InspectServiceExtendedReadOnly(canonicalServiceName);
        return new ServiceQueryResult(svc, nf, ad, err);
    }

    public IReadOnlyList<Win32HardwareObservabilityInterop.RawServiceRecord> EnumerateServices()
        => Win32HardwareObservabilityInterop.EnumerateServicesReadOnly(includeConfig: false).Services;

    public ServiceDispatchResult StartService(string canonicalServiceName)
    {
        var (ok, err, detail) = Win32ElevationAndServiceInterop.DispatchStartServiceNative(canonicalServiceName);
        return new ServiceDispatchResult(ok, err, 0, detail);
    }

    public ServiceDispatchResult StopService(string canonicalServiceName)
    {
        var (ok, err, detail) = Win32ElevationAndServiceInterop.DispatchStopServiceNative(canonicalServiceName);
        return new ServiceDispatchResult(ok, err, 0, detail);
    }
}

public sealed record ElevatedConfirmationDecision(bool Confirmed, string Code, string Detail);

public interface IElevatedConfirmationProvider
{
    Task<ElevatedConfirmationDecision> ConfirmAsync(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
        IReadOnlyList<string> consequences,
        CancellationToken ct);
}

public sealed class FailClosedDenyingConfirmationProvider : IElevatedConfirmationProvider
{
    public Task<ElevatedConfirmationDecision> ConfirmAsync(
        BrokerRequest request,
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord liveService,
        IReadOnlyList<string> consequences,
        CancellationToken ct)
        => Task.FromResult(new ElevatedConfirmationDecision(false, "ELEVATED_CONFIRMATION_REQUIRED",
            "No interactive elevated-side confirmation was obtained; failing closed."));
}

/// <summary>
/// Conservative fail-closed service protection policy (SC.4 Sec 15).
/// Evaluates verified metadata, service type, start type, system-process flag, and core-infrastructure
/// classification; fails closed whenever metadata or configuration is unavailable.
/// </summary>
public static class ServiceProtectionPolicy
{
    private static readonly HashSet<string> ProtectedCoreServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "WdNisSvc", "Sense", "SecurityHealthService", "wscsvc", "mpssvc", "BFE",
        "MDCoreSvc", "SgrmBroker", "MsSecFlt",
        "SamSs", "VaultSvc", "KeyIso", "Netlogon", "Kdc", "LsaIso", "NgcSvc", "NgcCtnrSvc", "CredentialManager",
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "Power", "PlugPlay", "BrokerInfrastructure",
        "SystemEventsBroker", "EventLog", "Schedule", "Winmgmt", "ProfSvc", "UserManager", "CoreMessagingRegistrar",
        "StateRepository", "CryptSvc", "TrustedInstaller", "Appinfo", "gpsvc", "TermService", "AudioSrv",
        "Dhcp", "Dnscache", "NlaSvc", "Netman", "nsi", "Netprofm", "LanmanWorkstation", "LanmanServer", "IKEEXT", "PolicyAgent",
        "WorkCtl", "WorkCtlNext", "WorkCtlBroker", "WorkCtlIpc"
    };

    private static readonly string[] ProtectedNamePrefixes =
    [
        "WinDefend", "WdNis", "Defender", "CrowdStrike", "CSFalcon", "Sentinel", "CarbonBlack",
        "McAfee", "Symantec", "Norton", "Kaspersky", "Bitdefender", "ESET", "Sophos",
        "WorkCtl", "Astrarun", "Antigravity"
    ];

    public static ServiceProtectionDecision Evaluate(
        Win32ElevationAndServiceInterop.RawExtendedServiceRecord? service,
        IReadOnlySet<string>? operatorProtectedServices = null,
        string? launchProtectionStatus = null,
        bool rejectSharedHostProcess = false,
        IReadOnlySet<string>? explicitlyRegisteredDisposableServices = null)
    {
        if (service is null)
            return new ServiceProtectionDecision(false, "SERVICE_METADATA_UNAVAILABLE",
                "Service metadata is unavailable; failing closed.", "UNKNOWN_FAIL_CLOSED");

        if (!string.Equals(service.ConfigAvailability, "AVAILABLE", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(service.StartupType))
            return new ServiceProtectionDecision(false, "SERVICE_CONFIG_UNAVAILABLE",
                $"Service configuration could not be verified ({service.ConfigAvailability}); failing closed.", "UNKNOWN_FAIL_CLOSED");

        if (!string.Equals(service.DependentsAvailability, "AVAILABLE", StringComparison.OrdinalIgnoreCase))
            return new ServiceProtectionDecision(false, "SERVICE_DEPENDENTS_UNAVAILABLE",
                $"Dependent service inventory could not be verified ({service.DependentsAvailability}); failing closed.", "UNKNOWN_FAIL_CLOSED");

        if ((service.RawServiceType & 0x01) != 0 || (service.RawServiceType & 0x02) != 0 ||
            string.Equals(service.ServiceType, "KernelDriver", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(service.ServiceType, "FileSystemDriver", StringComparison.OrdinalIgnoreCase))
            return new ServiceProtectionDecision(false, "PROTECTED_DRIVER_SERVICE",
                $"Driver service '{service.CanonicalServiceName}' ({service.ServiceType}) is protected and blocked.", "DRIVER");

        if (string.Equals(service.StartupType, "Boot", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(service.StartupType, "System", StringComparison.OrdinalIgnoreCase))
            return new ServiceProtectionDecision(false, "PROTECTED_BOOT_OR_SYSTEM_SERVICE",
                $"Boot/System service '{service.CanonicalServiceName}' (StartType={service.StartupType}) is protected and blocked.", "BOOT_SYSTEM");

        if (service.RunsInSystemProcess)
            return new ServiceProtectionDecision(false, "PROTECTED_SYSTEM_PROCESS_SERVICE",
                $"Service '{service.CanonicalServiceName}' runs in a critical system process; blocked.", "SYSTEM_PROCESS");

        if (ProtectedCoreServices.Contains(service.CanonicalServiceName))
            return new ServiceProtectionDecision(false, "PROTECTED_CORE_WINDOWS_OR_SECURITY_SERVICE",
                $"Service '{service.CanonicalServiceName}' is a protected core Windows, security, firewall, auth, networking, or WorkCtl service.", "CORE_PROTECTED");

        foreach (string prefix in ProtectedNamePrefixes)
        {
            if (service.CanonicalServiceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                service.DisplayName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return new ServiceProtectionDecision(false, "PROTECTED_SECURITY_OR_AGENT_SERVICE",
                    $"Service '{service.CanonicalServiceName}' matches protected security/agent family '{prefix}'.", "SECURITY_AGENT");
        }

        if (operatorProtectedServices is not null && operatorProtectedServices.Contains(service.CanonicalServiceName))
            return new ServiceProtectionDecision(false, "PROTECTED_OPERATOR_SERVICE",
                $"Service '{service.CanonicalServiceName}' is explicitly protected by operator policy.", "OPERATOR_PROTECTED");

        if (!string.IsNullOrWhiteSpace(launchProtectionStatus) &&
            !string.Equals(launchProtectionStatus, "NONE", StringComparison.OrdinalIgnoreCase))
            return new ServiceProtectionDecision(false, "PROTECTED_LAUNCH_PROTECTED_SERVICE",
                $"Service '{service.CanonicalServiceName}' has launch protection '{launchProtectionStatus}' and cannot be mutated.", "LAUNCH_PROTECTED");

        bool isOwnProcess = (service.RawServiceType & 0x10) != 0;
        bool isShareProcess = (service.RawServiceType & 0x20) != 0;
        if (!isOwnProcess && !isShareProcess)
            return new ServiceProtectionDecision(false, "UNSUPPORTED_SERVICE_TYPE",
                $"Service '{service.CanonicalServiceName}' has unsupported Win32 service type 0x{service.RawServiceType:X}.", "UNSUPPORTED_TYPE");

        if (rejectSharedHostProcess && isShareProcess && !isOwnProcess &&
            (explicitlyRegisteredDisposableServices is null || !explicitlyRegisteredDisposableServices.Contains(service.CanonicalServiceName)))
            return new ServiceProtectionDecision(false, "PROTECTED_SHARED_HOST_SERVICE",
                $"Service '{service.CanonicalServiceName}' runs in a shared host process (SERVICE_WIN32_SHARE_PROCESS) and is blocked conservatively.", "SHARED_HOST");

        if (service.Dependencies is not null && service.Dependencies.Any(d => !string.IsNullOrWhiteSpace(d) && d.TrimStart().StartsWith('+')))
            return new ServiceProtectionDecision(false, "UNRESOLVED_DEPENDENCY_GROUP",
                $"Service '{service.CanonicalServiceName}' declares a '+' load-order dependency group which cannot be safely skipped; failing closed.", "DEPENDENCY_GROUP");

        return new ServiceProtectionDecision(true, "ALLOWED_BY_CONSERVATIVE_POLICY",
            $"Service '{service.CanonicalServiceName}' passed conservative SC.4 protection checks.", "STANDARD_SERVICE");
    }
}