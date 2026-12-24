using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace WorkCtlNext.Providers;

/// <summary>
/// Read-only Win32 P/Invoke helpers for SC.1 native system observability:
/// - iphlpapi.dll GetExtendedTcpTable / GetExtendedUdpTable (IPv4 & IPv6 owner PID tables)
/// - kernel32.dll GetPhysicallyInstalledSystemMemory & GetLogicalProcessorInformation
/// - psapi.dll GetPerformanceInfo (accurate commit vs physical memory accounting)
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

    public sealed record RawPortEndpoint(
        string Protocol,
        string AddressFamily,
        string LocalAddress,
        int LocalPort,
        string? RemoteAddress,
        int? RemotePort,
        string? State,
        int OwningPid,
        string BindingScope);

    public sealed record NativeMemoryMetrics(
        ulong? InstalledPhysicalBytes,
        ulong? UsablePhysicalBytes,
        ulong? AvailablePhysicalBytes,
        ulong? CommittedBytes,
        ulong? CommitLimitBytes,
        uint? MemoryLoadPercent,
        string? Error);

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

    public static int? TryGetPhysicalCoreCount()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            uint len = 0;
            GetLogicalProcessorInformation(IntPtr.Zero, ref len);
            if (len == 0)
                return null;

            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformation(buf, ref len))
                    return null;

                int structSize = Marshal.SizeOf<SYSTEM_LOGICAL_PROCESSOR_INFORMATION>();
                int count = (int)(len / (uint)structSize);
                int cores = 0;
                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<SYSTEM_LOGICAL_PROCESSOR_INFORMATION>(IntPtr.Add(buf, i * structSize));
                    if (info.Relationship == 0) // RelationProcessorCore
                        cores++;
                }
                return cores > 0 ? cores : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            return null;
        }
    }

    public static NativeMemoryMetrics ReadMemoryMetrics()
    {
        if (!OperatingSystem.IsWindows())
            return new NativeMemoryMetrics(null, null, null, null, null, null, "Win32 memory API unavailable on non-Windows host.");

        ulong? installedBytes = null;
        ulong? usableBytes = null;
        ulong? availBytes = null;
        ulong? committedBytes = null;
        ulong? commitLimitBytes = null;
        uint? memLoad = null;
        var errors = new List<string>();

        try
        {
            if (GetPhysicallyInstalledSystemMemory(out ulong kb) && kb > 0)
                installedBytes = kb * 1024UL;
        }
        catch (Exception ex)
        {
            errors.Add($"GetPhysicallyInstalledSystemMemory: {ex.Message}");
        }

        try
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref ms))
            {
                usableBytes = ms.ullTotalPhys;
                availBytes = ms.ullAvailPhys;
                memLoad = ms.dwMemoryLoad;
            }
            else
            {
                errors.Add($"GlobalMemoryStatusEx failed (Win32={Marshal.GetLastWin32Error()})");
            }
        }
        catch (Exception ex)
        {
            errors.Add($"GlobalMemoryStatusEx: {ex.Message}");
        }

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
            else
            {
                errors.Add($"GetPerformanceInfo failed (Win32={Marshal.GetLastWin32Error()})");
            }
        }
        catch (Exception ex)
        {
            errors.Add($"GetPerformanceInfo: {ex.Message}");
        }

        return new NativeMemoryMetrics(
            installedBytes,
            usableBytes,
            availBytes,
            committedBytes,
            commitLimitBytes,
            memLoad,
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
        if (IPAddress.IsLoopback(addr))
            return "Loopback";
        if (addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any))
            return "Wildcard";
        return "SpecificInterface";
    }

    private static string MapTcpState(uint state) => state switch
    {
        1 => "CLOSED",
        2 => "LISTEN",
        3 => "SYN_SENT",
        4 => "SYN_RCVD",
        5 => "ESTABLISHED",
        6 => "FIN_WAIT1",
        7 => "FIN_WAIT2",
        8 => "CLOSE_WAIT",
        9 => "CLOSING",
        10 => "LAST_ACK",
        11 => "TIME_WAIT",
        12 => "DELETE_TCB",
        _ => $"UNKNOWN({state})"
    };

    private static void ReadTcpV4(List<RawPortEndpoint> results, List<string> errors)
    {
        int bufSize = 0;
        uint rc = GetExtendedTcpTable(IntPtr.Zero, ref bufSize, true, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        if (rc != ERROR_INSUFFICIENT_BUFFER && rc != NO_ERROR)
        {
            errors.Add($"GetExtendedTcpTable(IPv4) probe failed (Win32={rc})");
            return;
        }
        if (bufSize <= 4) return;

        IntPtr buf = Marshal.AllocHGlobal(bufSize);
        try
        {
            rc = GetExtendedTcpTable(buf, ref bufSize, true, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (rc != NO_ERROR)
            {
                errors.Add($"GetExtendedTcpTable(IPv4) read failed (Win32={rc})");
                return;
            }
            int numEntries = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            const int rowSize = 24; // 6 x uint32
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
                string stateName = MapTcpState(state);
                results.Add(new RawPortEndpoint(
                    Protocol: "TCP",
                    AddressFamily: "IPv4",
                    LocalAddress: localIp.ToString(),
                    LocalPort: DecodePort(localPortRaw),
                    RemoteAddress: state == 2 ? null : remoteIp.ToString(),
                    RemotePort: state == 2 ? null : DecodePort(remotePortRaw),
                    State: stateName,
                    OwningPid: pid,
                    BindingScope: ClassifyBindingScope(localIp)));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void ReadTcpV6(List<RawPortEndpoint> results, List<string> errors)
    {
        int bufSize = 0;
        uint rc = GetExtendedTcpTable(IntPtr.Zero, ref bufSize, true, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
        if (rc != ERROR_INSUFFICIENT_BUFFER && rc != NO_ERROR)
        {
            errors.Add($"GetExtendedTcpTable(IPv6) probe failed (Win32={rc})");
            return;
        }
        if (bufSize <= 4) return;

        IntPtr buf = Marshal.AllocHGlobal(bufSize);
        try
        {
            rc = GetExtendedTcpTable(buf, ref bufSize, true, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
            if (rc != NO_ERROR)
            {
                errors.Add($"GetExtendedTcpTable(IPv6) read failed (Win32={rc})");
                return;
            }
            int numEntries = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            const int rowSize = 56; // 16 local + 4 scope + 4 port + 16 remote + 4 scope + 4 port + 4 state + 4 pid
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

                results.Add(new RawPortEndpoint(
                    Protocol: "TCP",
                    AddressFamily: "IPv6",
                    LocalAddress: localIp.ToString(),
                    LocalPort: DecodePort(localPortRaw),
                    RemoteAddress: state == 2 ? null : remoteIp.ToString(),
                    RemotePort: state == 2 ? null : DecodePort(remotePortRaw),
                    State: MapTcpState(state),
                    OwningPid: pid,
                    BindingScope: ClassifyBindingScope(localIp)));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void ReadUdpV4(List<RawPortEndpoint> results, List<string> errors)
    {
        int bufSize = 0;
        uint rc = GetExtendedUdpTable(IntPtr.Zero, ref bufSize, true, AF_INET, UDP_TABLE_OWNER_PID, 0);
        if (rc != ERROR_INSUFFICIENT_BUFFER && rc != NO_ERROR)
        {
            errors.Add($"GetExtendedUdpTable(IPv4) probe failed (Win32={rc})");
            return;
        }
        if (bufSize <= 4) return;

        IntPtr buf = Marshal.AllocHGlobal(bufSize);
        try
        {
            rc = GetExtendedUdpTable(buf, ref bufSize, true, AF_INET, UDP_TABLE_OWNER_PID, 0);
            if (rc != NO_ERROR)
            {
                errors.Add($"GetExtendedUdpTable(IPv4) read failed (Win32={rc})");
                return;
            }
            int numEntries = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            const int rowSize = 12; // 3 x uint32
            for (int i = 0; i < numEntries; i++)
            {
                uint localAddrRaw = (uint)Marshal.ReadInt32(rowPtr, 0);
                uint localPortRaw = (uint)Marshal.ReadInt32(rowPtr, 4);
                int pid = Marshal.ReadInt32(rowPtr, 8);
                var localIp = new IPAddress(localAddrRaw);
                results.Add(new RawPortEndpoint(
                    Protocol: "UDP",
                    AddressFamily: "IPv4",
                    LocalAddress: localIp.ToString(),
                    LocalPort: DecodePort(localPortRaw),
                    RemoteAddress: null,
                    RemotePort: null,
                    State: "BOUND",
                    OwningPid: pid,
                    BindingScope: ClassifyBindingScope(localIp)));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void ReadUdpV6(List<RawPortEndpoint> results, List<string> errors)
    {
        int bufSize = 0;
        uint rc = GetExtendedUdpTable(IntPtr.Zero, ref bufSize, true, AF_INET6, UDP_TABLE_OWNER_PID, 0);
        if (rc != ERROR_INSUFFICIENT_BUFFER && rc != NO_ERROR)
        {
            errors.Add($"GetExtendedUdpTable(IPv6) probe failed (Win32={rc})");
            return;
        }
        if (bufSize <= 4) return;

        IntPtr buf = Marshal.AllocHGlobal(bufSize);
        try
        {
            rc = GetExtendedUdpTable(buf, ref bufSize, true, AF_INET6, UDP_TABLE_OWNER_PID, 0);
            if (rc != NO_ERROR)
            {
                errors.Add($"GetExtendedUdpTable(IPv6) read failed (Win32={rc})");
                return;
            }
            int numEntries = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            const int rowSize = 28; // 16 local + 4 scope + 4 port + 4 pid
            byte[] ipBytes = new byte[16];
            for (int i = 0; i < numEntries; i++)
            {
                Marshal.Copy(rowPtr, ipBytes, 0, 16);
                uint localScope = (uint)Marshal.ReadInt32(rowPtr, 16);
                uint localPortRaw = (uint)Marshal.ReadInt32(rowPtr, 20);
                int pid = Marshal.ReadInt32(rowPtr, 24);
                var localIp = new IPAddress(ipBytes, localScope);
                results.Add(new RawPortEndpoint(
                    Protocol: "UDP",
                    AddressFamily: "IPv6",
                    LocalAddress: localIp.ToString(),
                    LocalPort: DecodePort(localPortRaw),
                    RemoteAddress: null,
                    RemotePort: null,
                    State: "BOUND",
                    OwningPid: pid,
                    BindingScope: ClassifyBindingScope(localIp)));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
