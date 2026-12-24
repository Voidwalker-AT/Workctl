using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace WorkCtlNext.Providers;

/// <summary>
/// Read-only Win32 P/Invoke helpers for SC.1 / SC.1.1 native system observability:
/// - kernel32.dll CreateToolhelp32Snapshot / OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION) / GetProcessTimes / K32GetProcessMemoryInfo
/// - iphlpapi.dll GetExtendedTcpTable / GetExtendedUdpTable with bounded ERROR_INSUFFICIENT_BUFFER retry (IPv4 &amp; IPv6)
/// - kernel32.dll GetVolumePathNameW / GetDriveTypeW / GetDiskFreeSpaceExW
/// - kernel32.dll GetPhysicallyInstalledSystemMemory &amp; GetLogicalProcessorInformation
/// - psapi.dll GetPerformanceInfo (accurate commit vs physical memory accounting)
/// - Dynamic WindowsIdentity/WindowsPrincipal execution privilege query
/// Strictly non-elevated and read-only.
/// </summary>
public static class Win32SystemObservabilityInterop
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const int UDP_TABLE_OWNER_PID = 1;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;
    private const uint NO_ERROR = 0;
    private const int MaxTableRetries = 4;

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint DRIVE_UNKNOWN = 0;
    public const uint DRIVE_NO_ROOT_DIR = 1;
    public const uint DRIVE_REMOVABLE = 2;
    public const uint DRIVE_FIXED = 3;
    public const uint DRIVE_REMOTE = 4;
    public const uint DRIVE_CDROM = 5;
    public const uint DRIVE_RAMDISK = 6;

    public sealed record RawPortEndpoint(
        string Protocol,
        string AddressFamily,
        string LocalAddress,
        int LocalPort,
        string? RemoteAddress,
        int? RemotePort,
        string? State,
        int OwningPid,
        string BindingScope,
        uint? ScopeId = null);

    public sealed record NativeMemoryMetrics(
        ulong? InstalledPhysicalBytes,
        ulong? UsablePhysicalBytes,
        ulong? AvailablePhysicalBytes,
        ulong? CommittedBytes,
        ulong? CommitLimitBytes,
        uint? MemoryLoadPercent,
        string? Error);

    public sealed record NativeProcessRecord(
        int Pid,
        int ParentPid,
        string Name,
        string? ExecutableName,
        int ThreadCount,
        long WorkingSetBytes,
        long PrivateMemoryBytes,
        long CreationTimeUtcTicks,
        long TotalCpu100Ns,
        bool HasProcessTimes,
        bool HasMemoryInfo,
        bool AccessDenied);

    public sealed record NativeCpuIdentitySample(
        int Pid,
        long CreationTimeUtcTicks,
        long TotalCpu100Ns,
        long StopwatchTimestamp);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public long ToInt64() => ((long)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX
    {
        public uint cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out FILETIME lpCreationTime,
        out FILETIME lpExitTime,
        out FILETIME lpKernelTime,
        out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(
        IntPtr Process,
        out PROCESS_MEMORY_COUNTERS_EX ppsmemCounters,
        uint cb);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(
        string lpszFileName,
        [Out] char[] lpszVolumePathName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int dwOutBufLen,
        [MarshalAs(UnmanagedType.Bool)] bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable,
        ref int dwOutBufLen,
        [MarshalAs(UnmanagedType.Bool)] bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(ref PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_LOGICAL_PROCESSOR_INFORMATION
    {
        public UIntPtr ProcessorMask;
        public int Relationship;
        public ulong Reserved1;
        public ulong Reserved2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint returnLength);

    public static string QueryActualExecutionPrivilege()
    {
        if (!OperatingSystem.IsWindows())
            return "unknown";
        try
        {
            using WindowsIdentity id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)
                ? "elevated_admin"
                : "standard_user";
        }
        catch
        {
            return "unknown";
        }
    }

    private static long FileTimeToUtcTicks(FILETIME ft)
    {
        long raw = ft.ToInt64();
        if (raw <= 0) return 0;
        try { return DateTime.FromFileTimeUtc(raw).Ticks; }
        catch { return 0; }
    }

    public static IReadOnlyList<NativeProcessRecord> CaptureFastProcessInventory()
    {
        var results = new List<NativeProcessRecord>(384);
        if (!OperatingSystem.IsWindows())
            return results;

        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            return results;

        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry))
                return results;

            uint memCb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX>();
            do
            {
                int pid = unchecked((int)entry.th32ProcessID);
                int ppid = unchecked((int)entry.th32ParentProcessID);
                int threads = unchecked((int)entry.cntThreads);
                string exeFile = entry.szExeFile ?? string.Empty;
                string name = exeFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? exeFile[..^4]
                    : (string.IsNullOrWhiteSpace(exeFile) ? (pid == 0 ? "System Idle Process" : "System") : exeFile);

                long ws = 0;
                long priv = 0;
                long creationTicks = 0;
                long totalCpu100Ns = 0;
                bool hasTimes = false;
                bool hasMem = false;
                bool accessDenied = false;

                if (pid > 0)
                {
                    IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                    if (hProc != IntPtr.Zero)
                    {
                        try
                        {
                            if (GetProcessTimes(hProc, out FILETIME createFt, out _, out FILETIME kernelFt, out FILETIME userFt))
                            {
                                creationTicks = FileTimeToUtcTicks(createFt);
                                totalCpu100Ns = kernelFt.ToInt64() + userFt.ToInt64();
                                hasTimes = true;
                            }
                            if (K32GetProcessMemoryInfo(hProc, out PROCESS_MEMORY_COUNTERS_EX pmc, memCb))
                            {
                                ws = unchecked((long)pmc.WorkingSetSize);
                                priv = unchecked((long)pmc.PrivateUsage);
                                hasMem = true;
                            }
                        }
                        finally
                        {
                            CloseHandle(hProc);
                        }
                    }
                    else
                    {
                        accessDenied = true;
                    }
                }

                results.Add(new NativeProcessRecord(
                    pid, ppid, name,
                    string.IsNullOrWhiteSpace(exeFile) ? null : exeFile,
                    threads, ws, priv, creationTicks, totalCpu100Ns, hasTimes, hasMem, accessDenied));
            }
            while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }

        return results;
    }

    public static Dictionary<int, NativeCpuIdentitySample> CaptureNativeCpuIdentitySamples()
    {
        var map = new Dictionary<int, NativeCpuIdentitySample>(384);
        if (!OperatingSystem.IsWindows())
            return map;

        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            return map;

        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry))
                return map;

            do
            {
                int pid = unchecked((int)entry.th32ProcessID);
                if (pid <= 0) continue;

                IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero) continue;

                try
                {
                    if (GetProcessTimes(hProc, out FILETIME createFt, out _, out FILETIME kernelFt, out FILETIME userFt))
                    {
                        long ts = Stopwatch.GetTimestamp();
                        long creationTicks = FileTimeToUtcTicks(createFt);
                        long totalCpu100Ns = kernelFt.ToInt64() + userFt.ToInt64();
                        map[pid] = new NativeCpuIdentitySample(pid, creationTicks, totalCpu100Ns, ts);
                    }
                }
                finally
                {
                    CloseHandle(hProc);
                }
            }
            while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }

        return map;
    }

    public static bool TryGetVolumePathName(string fullPath, out string volumeMountRoot)
    {
        volumeMountRoot = string.Empty;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(fullPath))
            return false;
        try
        {
            int cap = Math.Max(260, fullPath.Length + 32);
            char[] buf = new char[cap];
            if (GetVolumePathNameW(fullPath, buf, (uint)buf.Length))
            {
                int nul = Array.IndexOf(buf, '\0');
                volumeMountRoot = (nul >= 0 ? new string(buf, 0, nul) : new string(buf)).Trim();
                return !string.IsNullOrWhiteSpace(volumeMountRoot);
            }
        }
        catch { }
        return false;
    }

    public static uint GetDriveTypeKind(string rootPath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(rootPath))
            return DRIVE_UNKNOWN;
        try { return GetDriveTypeW(rootPath); }
        catch { return DRIVE_UNKNOWN; }
    }

    public static bool TryGetDiskFreeSpaceEx(
        string directoryOrVolumeRoot,
        out ulong freeBytesAvailableToCaller,
        out ulong totalBytes,
        out ulong totalFreeBytes)
    {
        freeBytesAvailableToCaller = 0;
        totalBytes = 0;
        totalFreeBytes = 0;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(directoryOrVolumeRoot))
            return false;
        try
        {
            return GetDiskFreeSpaceExW(directoryOrVolumeRoot, out freeBytesAvailableToCaller, out totalBytes, out totalFreeBytes);
        }
        catch { return false; }
    }

    public static int? TryGetPhysicalCoreCount()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            uint len = 0;
            GetLogicalProcessorInformation(IntPtr.Zero, ref len);
            if (len == 0) return null;
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformation(buf, ref len)) return null;
                int structSize = Marshal.SizeOf<SYSTEM_LOGICAL_PROCESSOR_INFORMATION>();
                int count = (int)(len / (uint)structSize);
                int cores = 0;
                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<SYSTEM_LOGICAL_PROCESSOR_INFORMATION>(IntPtr.Add(buf, i * structSize));
                    if (info.Relationship == 0) cores++;
                }
                return cores > 0 ? cores : null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return null; }
    }

    public static NativeMemoryMetrics ReadMemoryMetrics()
    {
        if (!OperatingSystem.IsWindows())
            return new NativeMemoryMetrics(null, null, null, null, null, null, "Win32 memory API unavailable on non-Windows host.");

        ulong? installedBytes = null, usableBytes = null, availBytes = null, committedBytes = null, commitLimitBytes = null;
        uint? memLoad = null;
        var errors = new List<string>();

        try { if (GetPhysicallyInstalledSystemMemory(out ulong kb) && kb > 0) installedBytes = kb * 1024UL; }
        catch (Exception ex) { errors.Add($"GetPhysicallyInstalledSystemMemory: {ex.Message}"); }

        try
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref ms))
            {
                usableBytes = ms.ullTotalPhys;
                availBytes = ms.ullAvailPhys;
                memLoad = ms.dwMemoryLoad;
            }
            else errors.Add($"GlobalMemoryStatusEx failed (Win32={Marshal.GetLastWin32Error()})");
        }
        catch (Exception ex) { errors.Add($"GlobalMemoryStatusEx: {ex.Message}"); }

        try
        {
            var pi = new PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>() };
            if (GetPerformanceInfo(ref pi, pi.cb) && pi.PageSize > 0)
            {
                ulong pageSize = (ulong)pi.PageSize;
                committedBytes = (ulong)pi.CommitTotal * pageSize;
                commitLimitBytes = (ulong)pi.CommitLimit * pageSize;
                usableBytes ??= (ulong)pi.PhysicalTotal * pageSize;
                availBytes ??= (ulong)pi.PhysicalAvailable * pageSize;
            }
            else errors.Add($"GetPerformanceInfo failed (Win32={Marshal.GetLastWin32Error()})");
        }
        catch (Exception ex) { errors.Add($"GetPerformanceInfo: {ex.Message}"); }

        return new NativeMemoryMetrics(installedBytes, usableBytes, availBytes, committedBytes, commitLimitBytes, memLoad,
            errors.Count == 0 ? null : string.Join("; ", errors));
    }

    public static (IReadOnlyList<RawPortEndpoint> Endpoints, IReadOnlyList<string> Errors) EnumeratePortEndpoints()
    {
        var results = new List<RawPortEndpoint>(128);
        var errors = new List<string>();
        if (!OperatingSystem.IsWindows())
        {
            errors.Add("iphlpapi.dll port tables require Windows.");
            return (results, errors);
        }

        ReadTcpV4(results, errors);
        ReadTcpV6(results, errors);
        ReadUdpV4(results, errors);
        ReadUdpV6(results, errors);
        return (results, errors);
    }

    private static int DecodePort(uint rawPort)
    {
        int low = (int)(rawPort & 0xFFFF);
        return ((low & 0xFF) << 8) | ((low >> 8) & 0xFF);
    }

    public static string ClassifyBindingScope(IPAddress addr)
    {
        if (addr.IsIPv4MappedToIPv6)
        {
            IPAddress v4 = addr.MapToIPv4();
            if (IPAddress.IsLoopback(v4)) return "Loopback";
            if (v4.Equals(IPAddress.Any)) return "Wildcard";
            return "SpecificInterface";
        }
        if (IPAddress.IsLoopback(addr)) return "Loopback";
        if (addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any)) return "Wildcard";
        return "SpecificInterface";
    }

    private static string MapTcpState(uint state) => state switch
    {
        1 => "CLOSED", 2 => "LISTEN", 3 => "SYN_SENT", 4 => "SYN_RCVD",
        5 => "ESTABLISHED", 6 => "FIN_WAIT1", 7 => "FIN_WAIT2", 8 => "CLOSE_WAIT",
        9 => "CLOSING", 10 => "LAST_ACK", 11 => "TIME_WAIT", 12 => "DELETE_TCB",
        _ => $"UNKNOWN({state})"
    };

    private delegate uint TableFetchDelegate(IntPtr buffer, ref int size);

    private static bool TryFetchTableWithBoundedRetry(string label, TableFetchDelegate fetcher, List<string> errors, out IntPtr allocatedBuffer)
    {
        allocatedBuffer = IntPtr.Zero;
        int bufSize = 0;
        uint rc = fetcher(IntPtr.Zero, ref bufSize);
        if (rc != ERROR_INSUFFICIENT_BUFFER && rc != NO_ERROR)
        {
            errors.Add($"{label} probe failed (Win32={rc})");
            return false;
        }
        if (bufSize <= 4) return false;

        for (int attempt = 0; attempt < MaxTableRetries; attempt++)
        {
            int allocSize = bufSize + (attempt > 0 ? 4096 : 0);
            IntPtr buf = Marshal.AllocHGlobal(allocSize);
            int callSize = allocSize;
            rc = fetcher(buf, ref callSize);
            if (rc == NO_ERROR)
            {
                allocatedBuffer = buf;
                return true;
            }
            Marshal.FreeHGlobal(buf);
            if (rc == ERROR_INSUFFICIENT_BUFFER)
            {
                bufSize = Math.Max(callSize, allocSize + 4096);
                continue;
            }
            errors.Add($"{label} read failed (Win32={rc})");
            return false;
        }

        errors.Add($"{label} exhausted bounded buffer retries ({MaxTableRetries}) with ERROR_INSUFFICIENT_BUFFER");
        return false;
    }

    private static void ReadTcpV4(List<RawPortEndpoint> results, List<string> errors)
    {
        if (!TryFetchTableWithBoundedRetry("GetExtendedTcpTable(IPv4)",
            (IntPtr b, ref int sz) => GetExtendedTcpTable(b, ref sz, true, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0), errors, out IntPtr buf))
            return;
        try
        {
            int numEntries = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            for (int i = 0; i < numEntries; i++)
            {
                uint state = (uint)Marshal.ReadInt32(rowPtr, 0);
                uint localAddrRaw = (uint)Marshal.ReadInt32(rowPtr, 4);
                uint localPortRaw = (uint)Marshal.ReadInt32(rowPtr, 8);
                uint remoteAddrRaw = (uint)Marshal.ReadInt32(rowPtr, 12);
                uint remotePortRaw = (uint)Marshal.ReadInt32(rowPtr, 16);
                int pid = Marshal.ReadInt32(rowPtr, 20);
                var localIp = new IPAddress(localAddrRaw);
                var remoteIp = new IPAddress(remoteAddrRaw);
                results.Add(new RawPortEndpoint("TCP", "IPv4", localIp.ToString(), DecodePort(localPortRaw),
                    state == 2 ? null : remoteIp.ToString(), state == 2 ? null : DecodePort(remotePortRaw),
                    MapTcpState(state), pid, ClassifyBindingScope(localIp), null));
                rowPtr = IntPtr.Add(rowPtr, 24);
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static void ReadTcpV6(List<RawPortEndpoint> results, List<string> errors)
    {
        if (!TryFetchTableWithBoundedRetry("GetExtendedTcpTable(IPv6)",
            (IntPtr b, ref int sz) => GetExtendedTcpTable(b, ref sz, true, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0), errors, out IntPtr buf))
            return;
        try
        {
            int numEntries = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            byte[] ipBytes = new byte[16];
            for (int i = 0; i < numEntries; i++)
            {
                Marshal.Copy(rowPtr, ipBytes, 0, 16);
                uint localScope = (uint)Marshal.ReadInt32(rowPtr, 16);
                uint localPortRaw = (uint)Marshal.ReadInt32(rowPtr, 20);
                var localIp = new IPAddress(ipBytes, localScope);

                Marshal.Copy(IntPtr.Add(rowPtr, 24), ipBytes, 0, 16);
                uint remoteScope = (uint)Marshal.ReadInt32(rowPtr, 40);
                uint remotePortRaw = (uint)Marshal.ReadInt32(rowPtr, 44);
                var remoteIp = new IPAddress(ipBytes, remoteScope);

                uint state = (uint)Marshal.ReadInt32(rowPtr, 48);
                int pid = Marshal.ReadInt32(rowPtr, 52);
                results.Add(new RawPortEndpoint("TCP", "IPv6", localIp.ToString(), DecodePort(localPortRaw),
                    state == 2 ? null : remoteIp.ToString(), state == 2 ? null : DecodePort(remotePortRaw),
                    MapTcpState(state), pid, ClassifyBindingScope(localIp), localScope));
                rowPtr = IntPtr.Add(rowPtr, 56);
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static void ReadUdpV4(List<RawPortEndpoint> results, List<string> errors)
    {
        if (!TryFetchTableWithBoundedRetry("GetExtendedUdpTable(IPv4)",
            (IntPtr b, ref int sz) => GetExtendedUdpTable(b, ref sz, true, AF_INET, UDP_TABLE_OWNER_PID, 0), errors, out IntPtr buf))
            return;
        try
        {
            int numEntries = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            for (int i = 0; i < numEntries; i++)
            {
                uint localAddrRaw = (uint)Marshal.ReadInt32(rowPtr, 0);
                uint localPortRaw = (uint)Marshal.ReadInt32(rowPtr, 4);
                int pid = Marshal.ReadInt32(rowPtr, 8);
                var localIp = new IPAddress(localAddrRaw);
                results.Add(new RawPortEndpoint("UDP", "IPv4", localIp.ToString(), DecodePort(localPortRaw),
                    null, null, "BOUND", pid, ClassifyBindingScope(localIp), null));
                rowPtr = IntPtr.Add(rowPtr, 12);
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static void ReadUdpV6(List<RawPortEndpoint> results, List<string> errors)
    {
        if (!TryFetchTableWithBoundedRetry("GetExtendedUdpTable(IPv6)",
            (IntPtr b, ref int sz) => GetExtendedUdpTable(b, ref sz, true, AF_INET6, UDP_TABLE_OWNER_PID, 0), errors, out IntPtr buf))
            return;
        try
        {
            int numEntries = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            byte[] ipBytes = new byte[16];
            for (int i = 0; i < numEntries; i++)
            {
                Marshal.Copy(rowPtr, ipBytes, 0, 16);
                uint localScope = (uint)Marshal.ReadInt32(rowPtr, 16);
                uint localPortRaw = (uint)Marshal.ReadInt32(rowPtr, 20);
                int pid = Marshal.ReadInt32(rowPtr, 24);
                var localIp = new IPAddress(ipBytes, localScope);
                results.Add(new RawPortEndpoint("UDP", "IPv6", localIp.ToString(), DecodePort(localPortRaw),
                    null, null, "BOUND", pid, ClassifyBindingScope(localIp), localScope));
                rowPtr = IntPtr.Add(rowPtr, 28);
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
}
