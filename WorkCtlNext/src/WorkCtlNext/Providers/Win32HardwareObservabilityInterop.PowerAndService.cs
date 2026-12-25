using System.Runtime.InteropServices;

namespace WorkCtlNext.Providers;

public static partial class Win32HardwareObservabilityInterop
{
    public sealed record RawPowerStatus(
        byte AcLineStatus,
        byte BatteryFlag,
        byte BatteryLifePercent,
        byte SystemStatusFlag,
        int BatteryLifeTimeSeconds,
        int BatteryFullLifeTimeSeconds);

    public sealed record RawPowerPlan(Guid PlanGuid, string DisplayName, bool IsActive);

    public sealed record RawBatteryState(
        bool AcOnLine,
        bool BatteryPresent,
        bool Charging,
        bool Discharging,
        uint MaxCapacity,
        uint RemainingCapacity,
        int Rate,
        uint EstimatedTimeSeconds);

    public sealed record RawServiceRecord(
        string ServiceName,
        string DisplayName,
        uint CurrentState,
        uint ServiceType,
        int? ProcessId,
        string? StartType,
        IReadOnlyList<string> Dependencies,
        string AccessState);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatusNative
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemBatteryStateNative
    {
        [MarshalAs(UnmanagedType.U1)] public bool AcOnLine;
        [MarshalAs(UnmanagedType.U1)] public bool BatteryPresent;
        [MarshalAs(UnmanagedType.U1)] public bool Charging;
        [MarshalAs(UnmanagedType.U1)] public bool Discharging;
        public byte Spare1;
        public byte Spare2;
        public byte Spare3;
        public byte Tag;
        public uint MaxCapacity;
        public uint RemainingCapacity;
        public int Rate;
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatusNative status);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(
        IntPtr rootPowerKey, IntPtr schemeGuid, IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags, uint index, IntPtr buffer, ref uint bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid, IntPtr buffer, ref uint bufferSize);

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(
        int informationLevel, IntPtr inputBuffer, int inputBufferLength,
        out SystemBatteryStateNative outputBuffer, int outputBufferLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static (RawPowerStatus? Status, string? Error) ReadSystemPowerStatus()
    {
        if (!OperatingSystem.IsWindows()) return (null, "non_windows");
        if (!GetSystemPowerStatus(out var s))
            return (null, $"get_system_power_status_win32:{Marshal.GetLastWin32Error()}");
        return (new RawPowerStatus(s.ACLineStatus, s.BatteryFlag, s.BatteryLifePercent, s.SystemStatusFlag, s.BatteryLifeTime, s.BatteryFullLifeTime), null);
    }

    public static (Guid? ActiveGuid, string? FriendlyName, string? Error) ReadActivePowerScheme()
    {
        if (!OperatingSystem.IsWindows()) return (null, null, "non_windows");
        IntPtr ptr = IntPtr.Zero;
        try
        {
            uint rc = PowerGetActiveScheme(IntPtr.Zero, out ptr);
            if (rc != 0 || ptr == IntPtr.Zero) return (null, null, $"power_get_active_scheme:{rc}");
            Guid g = Marshal.PtrToStructure<Guid>(ptr);
            string name = ReadPowerSchemeFriendlyName(g) ?? g.ToString("D");
            return (g, name, null);
        }
        catch (Exception ex) { return (null, null, $"power_active_error:{ex.Message}"); }
        finally { if (ptr != IntPtr.Zero) LocalFree(ptr); }
    }

    public static string? ReadPowerSchemeFriendlyName(Guid schemeGuid)
    {
        uint size = 0;
        uint rc = PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if ((rc != 0 && rc != 234) || size == 0 || size > 4096) return null;
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            rc = PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buf, ref size);
            return rc == 0 ? Marshal.PtrToStringUni(buf)?.Trim() : null;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public static (IReadOnlyList<RawPowerPlan> Plans, Guid? ActiveGuid, string? Error) EnumeratePowerPlans()
    {
        var list = new List<RawPowerPlan>();
        if (!OperatingSystem.IsWindows()) return (list, null, "non_windows");
        (Guid? active, _, _) = ReadActivePowerScheme();
        try
        {
            const uint ACCESS_SCHEME = 16;
            IntPtr buf = Marshal.AllocHGlobal(16);
            try
            {
                for (uint i = 0; i < 64; i++)
                {
                    uint sz = 16;
                    uint rc = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, i, buf, ref sz);
                    if (rc == 259) break; // ERROR_NO_MORE_ITEMS
                    if (rc != 0) break;
                    Guid g = Marshal.PtrToStructure<Guid>(buf);
                    string name = ReadPowerSchemeFriendlyName(g) ?? g.ToString("D");
                    list.Add(new RawPowerPlan(g, name, active.HasValue && active.Value == g));
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return (list, active, null);
        }
        catch (Exception ex) { return (list, active, $"power_enumerate_error:{ex.Message}"); }
    }

    public static (RawBatteryState? State, string? Error) ReadNtBatteryState()
    {
        if (!OperatingSystem.IsWindows()) return (null, "non_windows");
        try
        {
            const int SystemBatteryStateInfoLevel = 5;
            int status = CallNtPowerInformation(
                SystemBatteryStateInfoLevel, IntPtr.Zero, 0,
                out SystemBatteryStateNative raw, Marshal.SizeOf<SystemBatteryStateNative>());
            if (status != 0) return (null, $"nt_power_info_status:0x{status:X8}");
            return (new RawBatteryState(
                raw.AcOnLine, raw.BatteryPresent, raw.Charging, raw.Discharging,
                raw.MaxCapacity, raw.RemainingCapacity, raw.Rate, raw.EstimatedTime), null);
        }
        catch (Exception ex) { return (null, $"nt_battery_error:{ex.Message}"); }
    }

    // --- Read-only Service Control Manager (SCM) ---
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_WIN32 = 0x00000030;
    private const uint SERVICE_STATE_ALL = 0x00000003;
    private const int SC_ENUM_PROCESS_INFO = 0;
    private const int ERROR_MORE_DATA = 234;
    private const int ERROR_ACCESS_DENIED = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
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
    private struct EnumServiceStatusProcess
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public ServiceStatusProcess ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryServiceConfigStruct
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

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusExW(
        IntPtr hSCManager, int infoLevel, uint dwServiceType, uint dwServiceState,
        IntPtr lpServices, uint cbBufSize, out uint pcbBytesNeeded,
        out uint lpServicesReturned, ref uint lpResumeHandle, string? pszGroupName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(
        IntPtr hService, int infoLevel, out ServiceStatusProcess lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(
        IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

    public static string MapServiceState(uint state) => state switch
    {
        1 => "Stopped",
        2 => "StartPending",
        3 => "StopPending",
        4 => "Running",
        5 => "ContinuePending",
        6 => "PausePending",
        7 => "Paused",
        _ => "Unknown"
    };

    public static string MapServiceStartType(uint startType) => startType switch
    {
        0 => "Boot",
        1 => "System",
        2 => "Automatic",
        3 => "Manual",
        4 => "Disabled",
        _ => "Unknown"
    };

    public static string MapServiceType(uint serviceType)
    {
        if ((serviceType & 0x10) != 0) return "Win32OwnProcess";
        if ((serviceType & 0x20) != 0) return "Win32ShareProcess";
        if ((serviceType & 0x01) != 0) return "KernelDriver";
        if ((serviceType & 0x02) != 0) return "FileSystemDriver";
        return $"Type_0x{serviceType:X}";
    }

    private static (string? StartType, IReadOnlyList<string> Dependencies, string? DisplayName, string AccessState) QueryServiceConfigSafe(IntPtr scm, string serviceName)
    {
        IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG);
        if (svc == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return (null, [], null, err == ERROR_ACCESS_DENIED ? SystemObservationProvenance.AccessDenied : $"OPEN_ERR_{err}");
        }
        try
        {
            QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint needed);
            if (needed == 0 || needed > 65536) return (null, [], null, "OK");
            IntPtr buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!QueryServiceConfigW(svc, buf, needed, out _)) return (null, [], null, "CONFIG_UNAVAILABLE");
                var cfg = Marshal.PtrToStructure<QueryServiceConfigStruct>(buf);
                var deps = ReadDoubleNullStringList(cfg.lpDependencies);
                string? disp = cfg.lpDisplayName != IntPtr.Zero ? Marshal.PtrToStringUni(cfg.lpDisplayName) : null;
                return (MapServiceStartType(cfg.dwStartType), deps, disp, "OK");
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseServiceHandle(svc); }
    }

    private static IReadOnlyList<string> ReadDoubleNullStringList(IntPtr ptr)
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

    public static (IReadOnlyList<RawServiceRecord> Services, bool IsComplete, string? Error) EnumerateServicesReadOnly(bool includeConfig = false)
    {
        var list = new List<RawServiceRecord>();
        if (!OperatingSystem.IsWindows()) return (list, false, "non_windows");
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) return (list, false, $"open_scm_win32:{Marshal.GetLastWin32Error()}");
        try
        {
            uint resume = 0;
            uint bufSize = 65536;
            IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
            bool isComplete = false;
            string? finalError = null;
            try
            {
                for (int attempt = 0; attempt < 32; attempt++)
                {
                    bool ok = EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_STATE_ALL,
                        buf, bufSize, out uint needed, out uint returned, ref resume, null);
                    int err = ok ? 0 : Marshal.GetLastWin32Error();
                    if (!ok && err == ERROR_MORE_DATA && returned == 0 && needed > bufSize)
                    {
                        Marshal.FreeHGlobal(buf);
                        bufSize = Math.Min(needed + 4096, 524288);
                        buf = Marshal.AllocHGlobal((int)bufSize);
                        continue;
                    }
                    int structSize = Marshal.SizeOf<EnumServiceStatusProcess>();
                    for (int i = 0; i < returned; i++)
                    {
                        var item = Marshal.PtrToStructure<EnumServiceStatusProcess>(IntPtr.Add(buf, i * structSize));
                        string sName = Marshal.PtrToStringUni(item.lpServiceName) ?? string.Empty;
                        string dName = Marshal.PtrToStringUni(item.lpDisplayName) ?? sName;
                        int? pid = item.ServiceStatusProcess.dwProcessId > 0 ? (int)item.ServiceStatusProcess.dwProcessId : null;
                        string? startType = null;
                        IReadOnlyList<string> deps = [];
                        string access = "OK";
                        if (includeConfig)
                        {
                            var cfg = QueryServiceConfigSafe(scm, sName);
                            startType = cfg.StartType;
                            deps = cfg.Dependencies;
                            access = cfg.AccessState;
                        }
                        list.Add(new RawServiceRecord(sName, dName, item.ServiceStatusProcess.dwCurrentState,
                            item.ServiceStatusProcess.dwServiceType, pid, startType, deps, access));
                    }
                    if (ok) { isComplete = true; break; }
                    if (err != ERROR_MORE_DATA) { finalError = $"enum_services_win32:{err}"; break; }
                }
                if (!isComplete && finalError is null) finalError = "enum_services_incomplete_more_data";
            }
            finally { Marshal.FreeHGlobal(buf); }
            return (list, isComplete, finalError);
        }
        finally { CloseServiceHandle(scm); }
    }

    public static (RawServiceRecord? Service, bool NotFound, bool AccessDenied, string? Error) InspectServiceReadOnly(string serviceName)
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
                if (err == 1060) return (null, true, false, "service_not_found");
                if (err == ERROR_ACCESS_DENIED) return (null, false, true, "service_access_denied");
                return (null, false, false, $"open_service_win32:{err}");
            }
            try
            {
                if (!QueryServiceStatusEx(svc, SC_ENUM_PROCESS_INFO, out var st, (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _))
                    return (null, false, false, $"query_status_win32:{Marshal.GetLastWin32Error()}");
                var cfg = QueryServiceConfigSafe(scm, serviceName);
                int? pid = st.dwProcessId > 0 ? (int)st.dwProcessId : null;
                return (new RawServiceRecord(
                    serviceName, cfg.DisplayName ?? serviceName, st.dwCurrentState, st.dwServiceType,
                    pid, cfg.StartType, cfg.Dependencies, cfg.AccessState), false, false, null);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }
}
