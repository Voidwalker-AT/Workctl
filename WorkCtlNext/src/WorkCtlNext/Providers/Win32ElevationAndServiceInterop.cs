using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace WorkCtlNext.Providers;

/// <summary>
/// Read-only Win32 token elevation/integrity/Sudo inspection and native Windows SCM service
/// control/observability interop (SC.4 Sec 12, 13, 16).
/// Uses minimum required access rights; never requests SC_MANAGER_ALL_ACCESS or SERVICE_ALL_ACCESS,
/// never enables Windows Sudo, and never modifies UAC settings.
/// </summary>
public static class Win32ElevationAndServiceInterop
{
    public const uint SC_MANAGER_CONNECT = 0x0001;
    public const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    public const uint SERVICE_QUERY_CONFIG = 0x0001;
    public const uint SERVICE_QUERY_STATUS = 0x0004;
    public const uint SERVICE_ENUMERATE_DEPENDENTS = 0x0008;
    public const uint SERVICE_START = 0x0010;
    public const uint SERVICE_STOP = 0x0020;

    public const uint SERVICE_CONTROL_STOP = 0x00000001;
    public const uint SERVICE_ACTIVE = 0x00000001;
    public const uint SERVICE_STATE_ALL = 0x00000003;
    public const int SC_STATUS_PROCESS_INFO = 0;

    public const uint SERVICE_RUNS_IN_SYSTEM_PROCESS = 0x00000001;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenElevationTypeClass = 18;
    private const int TokenElevationClass = 20;
    private const int TokenIntegrityLevelClass = 25;
    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_MORE_DATA = 234;
    private const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;

    public sealed record TokenPrivilegeSnapshot(
        bool IsElevated,
        string ElevationType,
        string IntegrityLevel,
        uint? IntegrityRid,
        bool IsMemberOfAdministratorsGroup,
        string? UserSid,
        int SessionId,
        string VerificationStatus,
        string? ErrorDetail = null,
        bool? VerifiedIsElevated = null,
        bool? VerifiedIsAdminGroup = null);

    public sealed record WindowsSudoSnapshot(
        bool ExecutableAvailable,
        string? ExecutablePath,
        string ConfigurationStatus,
        string ModeDescription,
        string? ErrorDetail = null);

    public sealed record RawDependentServiceRecord(
        string ServiceName,
        string DisplayName,
        string CurrentState,
        uint RawState);

    public sealed record RawExtendedServiceRecord(
        string CanonicalServiceName,
        string DisplayName,
        string CurrentState,
        uint RawCurrentState,
        string? StartupType,
        string ServiceType,
        uint RawServiceType,
        int? ProcessId,
        IReadOnlyList<string> AcceptedControls,
        IReadOnlyList<string> Dependencies,
        IReadOnlyList<RawDependentServiceRecord> DependentServices,
        string ConfigAvailability,
        string DependentsAvailability,
        uint CheckPoint,
        uint WaitHintMs,
        uint Win32ExitCode,
        uint ServiceSpecificExitCode,
        uint ServiceFlags,
        bool RunsInSystemProcess,
        string? BinaryPath = null,
        string? ServiceAccount = null,
        string LaunchProtectionStatus = "NONE",
        string ConfigFingerprint = "");

    public static string ComputeServiceConfigFingerprint(
        string canonicalName,
        string? binaryPath,
        string? serviceAccount,
        string serviceType,
        string? startupType,
        string launchProtectionStatus,
        IReadOnlyList<string> dependencies)
    {
        string joined = string.Join("|",
            canonicalName.Trim().ToLowerInvariant(),
            (binaryPath ?? string.Empty).Trim().ToLowerInvariant(),
            (serviceAccount ?? string.Empty).Trim().ToLowerInvariant(),
            serviceType.Trim().ToUpperInvariant(),
            (startupType ?? string.Empty).Trim().ToUpperInvariant(),
            launchProtectionStatus.Trim().ToUpperInvariant(),
            string.Join(",", dependencies.OrderBy(d => d, StringComparer.OrdinalIgnoreCase)));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(joined))).ToLowerInvariant();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUSW
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS ServiceStatus;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QUERY_SERVICE_CONFIGW
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(
        IntPtr hService, int infoLevel, out SERVICE_STATUS_PROCESS lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(
        IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDependentServicesW(
        IntPtr hService, uint dwServiceState, IntPtr lpServices, uint cbBufSize, out uint pcbBytesNeeded, out uint lpServicesReturned);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    public static string MapCanonicalServiceState(uint state) => state switch
    {
        1 => "STOPPED",
        2 => "START_PENDING",
        3 => "STOP_PENDING",
        4 => "RUNNING",
        5 => "CONTINUE_PENDING",
        6 => "PAUSE_PENDING",
        7 => "PAUSED",
        _ => "UNKNOWN"
    };

    public static IReadOnlyList<string> MapAcceptedControls(uint mask)
    {
        var list = new List<string>();
        if ((mask & 0x00000001) != 0) list.Add("STOP");
        if ((mask & 0x00000002) != 0) list.Add("PAUSE_CONTINUE");
        if ((mask & 0x00000004) != 0) list.Add("SHUTDOWN");
        if ((mask & 0x00000008) != 0) list.Add("PARAMCHANGE");
        if ((mask & 0x00000010) != 0) list.Add("NETBINDCHANGE");
        if ((mask & 0x00000100) != 0) list.Add("PRESHUTDOWN");
        return list;
    }

    public static TokenPrivilegeSnapshot InspectCurrentTokenReadOnly()
    {
        if (!OperatingSystem.IsWindows())
            return new TokenPrivilegeSnapshot(false, "UNAVAILABLE", "UNKNOWN", null, false, null, -1, "NON_WINDOWS");

        string? userSid = null;
        bool isAdminGroup = false;
        int sessionId = -1;
        try
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            sessionId = proc.SessionId;
            using WindowsIdentity wi = WindowsIdentity.GetCurrent();
            userSid = wi.User?.Value;
            // Note: IsInRole(Administrator) checks the *current* token (for a split UAC token, returns false until elevated).
            // Check both current token role and TokenElevationType == Limited to report Admin-group membership honestly.
            var principal = new WindowsPrincipal(wi);
            isAdminGroup = principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out IntPtr token))
        {
            return new TokenPrivilegeSnapshot(
                false, "UNKNOWN", "UNKNOWN", null, isAdminGroup, userSid, sessionId,
                "TOKEN_OPEN_FAILED", $"OpenProcessToken Win32={Marshal.GetLastWin32Error()}");
        }

        try
        {
            bool elevOk = false;
            bool isElevated = false;
            bool elevTypeOk = false;
            string elevType = "UNKNOWN";
            bool ilOk = false;
            string integrity = "UNKNOWN";
            uint? integrityRid = null;
            var errors = new List<string>();

            IntPtr buf4 = Marshal.AllocHGlobal(4);
            try
            {
                if (GetTokenInformation(token, TokenElevationClass, buf4, 4, out _))
                {
                    elevOk = true;
                    isElevated = Marshal.ReadInt32(buf4) != 0;
                }
                else
                {
                    errors.Add($"TokenElevation Win32={Marshal.GetLastWin32Error()}");
                }

                if (GetTokenInformation(token, TokenElevationTypeClass, buf4, 4, out _))
                {
                    elevTypeOk = true;
                    int t = Marshal.ReadInt32(buf4);
                    elevType = t switch
                    {
                        1 => "Default",
                        2 => "Full",
                        3 => "Limited",
                        _ => $"Unknown({t})"
                    };
                    if (t == 2 || t == 3)
                        isAdminGroup = true;
                }
                else
                {
                    errors.Add($"TokenElevationType Win32={Marshal.GetLastWin32Error()}");
                }
            }
            finally { Marshal.FreeHGlobal(buf4); }

            GetTokenInformation(token, TokenIntegrityLevelClass, IntPtr.Zero, 0, out uint needed);
            if (needed > 0 && needed <= 4096)
            {
                IntPtr ilBuf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (GetTokenInformation(token, TokenIntegrityLevelClass, ilBuf, needed, out _))
                    {
                        var sidAttr = Marshal.PtrToStructure<SID_AND_ATTRIBUTES>(ilBuf);
                        if (sidAttr.Sid != IntPtr.Zero)
                        {
                            byte subCount = Marshal.ReadByte(GetSidSubAuthorityCount(sidAttr.Sid));
                            if (subCount > 0)
                            {
                                uint rid = (uint)Marshal.ReadInt32(GetSidSubAuthority(sidAttr.Sid, (uint)(subCount - 1)));
                                integrityRid = rid;
                                ilOk = true;
                                integrity = rid switch
                                {
                                    < 0x1000 => "Untrusted",
                                    < 0x2000 => "Low",
                                    < 0x3000 => "Medium",
                                    < 0x4000 => "High",
                                    _ => "System"
                                };
                            }
                        }
                    }
                    else
                    {
                        errors.Add($"TokenIntegrityLevel Win32={Marshal.GetLastWin32Error()}");
                    }
                }
                finally { Marshal.FreeHGlobal(ilBuf); }
            }
            else
            {
                errors.Add($"TokenIntegrityLevelSize Win32={Marshal.GetLastWin32Error()}");
            }

            return EvaluateTokenQueryResults(
                elevOk, isElevated, elevTypeOk, elevType, ilOk, integrity, integrityRid,
                isAdminGroup, userSid, sessionId, errors.Count > 0 ? string.Join("; ", errors) : null);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    public static TokenPrivilegeSnapshot EvaluateTokenQueryResults(
        bool elevQueryOk,
        bool observedElevated,
        bool elevTypeQueryOk,
        string observedElevationType,
        bool integrityQueryOk,
        string observedIntegrity,
        uint? observedIntegrityRid,
        bool observedAdminGroup,
        string? userSid,
        int sessionId,
        string? errorDetail = null)
    {
        if (!elevQueryOk)
        {
            return new TokenPrivilegeSnapshot(
                false,
                elevTypeQueryOk ? observedElevationType : "UNKNOWN",
                integrityQueryOk ? observedIntegrity : "UNKNOWN",
                integrityQueryOk ? observedIntegrityRid : null,
                observedAdminGroup,
                userSid,
                sessionId,
                "TOKEN_QUERY_FAILED",
                errorDetail ?? "TokenElevation native query failed; elevation state is unknown.",
                VerifiedIsElevated: null,
                VerifiedIsAdminGroup: elevTypeQueryOk ? observedAdminGroup : null);
        }

        if (!elevTypeQueryOk || !integrityQueryOk)
        {
            return new TokenPrivilegeSnapshot(
                observedElevated,
                elevTypeQueryOk ? observedElevationType : "UNKNOWN",
                integrityQueryOk ? observedIntegrity : "UNKNOWN",
                integrityQueryOk ? observedIntegrityRid : null,
                observedAdminGroup,
                userSid,
                sessionId,
                "PARTIAL_TOKEN_VERIFICATION",
                errorDetail ?? "One or more required native token queries failed.",
                VerifiedIsElevated: observedElevated,
                VerifiedIsAdminGroup: elevTypeQueryOk ? observedAdminGroup : null);
        }

        return new TokenPrivilegeSnapshot(
            observedElevated,
            observedElevationType,
            observedIntegrity,
            observedIntegrityRid,
            observedAdminGroup,
            userSid,
            sessionId,
            "VERIFIED_NATIVE_TOKEN",
            errorDetail,
            VerifiedIsElevated: observedElevated,
            VerifiedIsAdminGroup: observedAdminGroup);
    }

    public const uint SERVICE_CONFIG_LAUNCH_PROTECTED = 12;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryServiceConfig2W(
        IntPtr hService, uint dwInfoLevel, IntPtr lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

    public static string QueryLaunchProtectionOnHandle(IntPtr svcHandle)
    {
        if (svcHandle == IntPtr.Zero) return "UNAVAILABLE";
        IntPtr buf = Marshal.AllocHGlobal(16);
        try
        {
            if (!QueryServiceConfig2W(svcHandle, SERVICE_CONFIG_LAUNCH_PROTECTED, buf, 16, out _))
                return "UNAVAILABLE";
            uint val = (uint)Marshal.ReadInt32(buf);
            return val switch
            {
                0 => "NONE",
                1 => "WINDOWS",
                2 => "WINDOWS_LIGHT",
                3 => "ANTIMALWARE_LIGHT",
                _ => $"UNKNOWN({val})"
            };
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public static WindowsSudoSnapshot InspectWindowsSudoReadOnly()
    {
        if (!OperatingSystem.IsWindows())
            return new WindowsSudoSnapshot(false, null, "UNAVAILABLE", "Non-Windows OS");

        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string sudoPath = Path.Combine(sys32, "sudo.exe");
        bool exists = File.Exists(sudoPath);

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Sudo", writable: false);
            object? val = key?.GetValue("Enabled");
            if (val is int mode)
            {
                string modeName = mode switch
                {
                    0 => "DISABLED",
                    1 => "ENABLED_FORCE_NEW_WINDOW",
                    2 => "ENABLED_DISABLE_INPUT",
                    3 => "ENABLED_INLINE",
                    _ => $"UNKNOWN_MODE_{mode}"
                };
                return new WindowsSudoSnapshot(exists, exists ? sudoPath : null, modeName, $"Registry Enabled={mode} (read-only inspection; not modified)");
            }
            return new WindowsSudoSnapshot(exists, exists ? sudoPath : null, exists ? "DISABLED_OR_DEFAULT" : "NOT_INSTALLED",
                exists ? "sudo.exe present; registry Enabled value absent (disabled by default)." : "sudo.exe not found in System32.");
        }
        catch (Exception ex)
        {
            return new WindowsSudoSnapshot(exists, exists ? sudoPath : null, "INSPECTION_UNAVAILABLE", "Read-only registry inspection failed.", ex.Message);
        }
    }

    public static (RawExtendedServiceRecord? Service, bool NotFound, bool AccessDenied, string? Error) InspectServiceExtendedReadOnly(string serviceName)
    {
        if (!OperatingSystem.IsWindows()) return (null, false, false, "non_windows");
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return (null, false, false, $"open_scm_win32:{Marshal.GetLastWin32Error()}");
        try
        {
            IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_SERVICE_DOES_NOT_EXIST) return (null, true, false, "service_not_found");
                if (err == ERROR_ACCESS_DENIED) return (null, false, true, "service_access_denied");
                return (null, false, false, $"open_service_win32:{err}");
            }
            try
            {
                if (!QueryServiceStatusEx(svc, SC_STATUS_PROCESS_INFO, out var st, (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                    return (null, false, false, $"query_status_win32:{Marshal.GetLastWin32Error()}");

                var cfg = QueryConfigOnly(scm, serviceName);
                var deps = EnumDependentsOnly(scm, serviceName);
                int? pid = st.dwProcessId > 0 ? (int)st.dwProcessId : null;
                var rec = new RawExtendedServiceRecord(
                    CanonicalServiceName: serviceName,
                    DisplayName: cfg.DisplayName ?? serviceName,
                    CurrentState: MapCanonicalServiceState(st.dwCurrentState),
                    RawCurrentState: st.dwCurrentState,
                    StartupType: cfg.StartType,
                    ServiceType: Win32HardwareObservabilityInterop.MapServiceType(st.dwServiceType),
                    RawServiceType: st.dwServiceType,
                    ProcessId: pid,
                    AcceptedControls: MapAcceptedControls(st.dwControlsAccepted),
                    Dependencies: cfg.Dependencies,
                    DependentServices: deps.Dependents,
                    ConfigAvailability: cfg.Availability,
                    DependentsAvailability: deps.Availability,
                    CheckPoint: st.dwCheckPoint,
                    WaitHintMs: st.dwWaitHint,
                    Win32ExitCode: st.dwWin32ExitCode,
                    ServiceSpecificExitCode: st.dwServiceSpecificExitCode,
                    ServiceFlags: st.dwServiceFlags,
                    RunsInSystemProcess: (st.dwServiceFlags & SERVICE_RUNS_IN_SYSTEM_PROCESS) != 0,
                    BinaryPath: cfg.BinaryPath,
                    ServiceAccount: cfg.ServiceAccount,
                    LaunchProtectionStatus: cfg.LaunchProtectionStatus,
                    ConfigFingerprint: ComputeServiceConfigFingerprint(
                        serviceName, cfg.BinaryPath, cfg.ServiceAccount,
                        Win32HardwareObservabilityInterop.MapServiceType(st.dwServiceType),
                        cfg.StartType, cfg.LaunchProtectionStatus, cfg.Dependencies));
                return (rec, false, false, null);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static (string? StartType, IReadOnlyList<string> Dependencies, string? DisplayName, string Availability, string? BinaryPath, string? ServiceAccount, string LaunchProtectionStatus) QueryConfigOnly(IntPtr scm, string serviceName)
    {
        IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG);
        if (svc == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return (null, [], null, err == ERROR_ACCESS_DENIED ? "ACCESS_DENIED" : $"OPEN_ERR_{err}", null, null, "UNKNOWN");
        }
        try
        {
            string launchProt = QueryLaunchProtectionOnHandle(svc);
            QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint needed);
            if (needed == 0 || needed > 65536) return (null, [], null, "CONFIG_UNAVAILABLE", null, null, launchProt);
            IntPtr buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!QueryServiceConfigW(svc, buf, needed, out _)) return (null, [], null, "CONFIG_UNAVAILABLE", null, null, launchProt);
                var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIGW>(buf);
                var deps = ReadDoubleNullList(cfg.lpDependencies);
                string? disp = cfg.lpDisplayName != IntPtr.Zero ? Marshal.PtrToStringUni(cfg.lpDisplayName) : null;
                string? binPath = cfg.lpBinaryPathName != IntPtr.Zero ? Marshal.PtrToStringUni(cfg.lpBinaryPathName) : null;
                string? acct = cfg.lpServiceStartName != IntPtr.Zero ? Marshal.PtrToStringUni(cfg.lpServiceStartName) : null;
                return (Win32HardwareObservabilityInterop.MapServiceStartType(cfg.dwStartType), deps, disp, "AVAILABLE", binPath, acct, launchProt);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseServiceHandle(svc); }
    }

    private static (IReadOnlyList<RawDependentServiceRecord> Dependents, string Availability) EnumDependentsOnly(IntPtr scm, string serviceName)
    {
        var list = new List<RawDependentServiceRecord>();
        IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_ENUMERATE_DEPENDENTS);
        if (svc == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return (list, err == ERROR_ACCESS_DENIED ? "ACCESS_DENIED" : $"OPEN_ERR_{err}");
        }
        try
        {
            bool ok = EnumDependentServicesW(svc, SERVICE_STATE_ALL, IntPtr.Zero, 0, out uint needed, out uint returned);
            int err = ok ? 0 : Marshal.GetLastWin32Error();
            if (ok && returned == 0) return (list, "AVAILABLE");
            if (err != ERROR_MORE_DATA || needed == 0 || needed > 524288)
                return (list, err == 0 ? "AVAILABLE" : $"ENUM_ERR_{err}");

            IntPtr buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!EnumDependentServicesW(svc, SERVICE_STATE_ALL, buf, needed, out _, out returned))
                    return (list, $"ENUM_ERR_{Marshal.GetLastWin32Error()}");
                int sz = Marshal.SizeOf<ENUM_SERVICE_STATUSW>();
                for (int i = 0; i < returned && i < 256; i++)
                {
                    var item = Marshal.PtrToStructure<ENUM_SERVICE_STATUSW>(IntPtr.Add(buf, i * sz));
                    string sName = Marshal.PtrToStringUni(item.lpServiceName) ?? string.Empty;
                    string dName = Marshal.PtrToStringUni(item.lpDisplayName) ?? sName;
                    list.Add(new RawDependentServiceRecord(sName, dName, MapCanonicalServiceState(item.ServiceStatus.dwCurrentState), item.ServiceStatus.dwCurrentState));
                }
                return (list, "AVAILABLE");
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseServiceHandle(svc); }
    }

    private static IReadOnlyList<string> ReadDoubleNullList(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return [];
        var list = new List<string>();
        int offset = 0;
        while (list.Count < 64)
        {
            string? s = Marshal.PtrToStringUni(IntPtr.Add(ptr, offset));
            if (string.IsNullOrEmpty(s)) break;
            list.Add(s);
            offset += (s.Length + 1) * 2;
        }
        return list;
    }

    // Native start/stop dispatch helpers used exclusively by elevated broker backend with minimum rights.
    public static (bool Accepted, int Win32Error, string? Detail) DispatchStartServiceNative(string canonicalServiceName)
    {
        if (!OperatingSystem.IsWindows()) return (false, -1, "non_windows");
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return (false, Marshal.GetLastWin32Error(), "OpenSCManagerW failed");
        try
        {
            IntPtr svc = OpenServiceW(scm, canonicalServiceName, SERVICE_START | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return (false, Marshal.GetLastWin32Error(), "OpenServiceW(SERVICE_START) failed");
            try
            {
                bool ok = StartServiceW(svc, 0, IntPtr.Zero);
                return ok ? (true, 0, "StartServiceW accepted") : (false, Marshal.GetLastWin32Error(), "StartServiceW rejected");
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static (bool Accepted, int Win32Error, string? Detail) DispatchStopServiceNative(string canonicalServiceName)
    {
        if (!OperatingSystem.IsWindows()) return (false, -1, "non_windows");
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return (false, Marshal.GetLastWin32Error(), "OpenSCManagerW failed");
        try
        {
            IntPtr svc = OpenServiceW(scm, canonicalServiceName, SERVICE_STOP | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return (false, Marshal.GetLastWin32Error(), "OpenServiceW(SERVICE_STOP) failed");
            try
            {
                bool ok = ControlService(svc, SERVICE_CONTROL_STOP, out _);
                return ok ? (true, 0, "ControlService(STOP) accepted") : (false, Marshal.GetLastWin32Error(), "ControlService(STOP) rejected");
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }
}