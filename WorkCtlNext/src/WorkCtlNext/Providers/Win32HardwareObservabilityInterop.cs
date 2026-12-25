using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace WorkCtlNext.Providers;

/// <summary>
/// Strictly read-only native Windows hardware and OS observability interop for SC.2.
/// Covers DXGI adapter enumeration, WDDM PDH GPU memory/engine counters, PDH ACPI thermal zones,
/// Win32 Power Management (GetSystemPowerStatus, powrprof.dll), and read-only SCM service queries.
/// Zero mutation APIs, zero kernel drivers, zero EC writes, zero elevation.
/// </summary>
public static partial class Win32HardwareObservabilityInterop
{
    public sealed record RawDxgiAdapter(
        string AdapterLuid,
        uint VendorId,
        uint DeviceId,
        string Description,
        bool IsSoftwareAdapter,
        long DedicatedVideoMemoryBytes,
        long DedicatedSystemMemoryBytes,
        long SharedSystemMemoryBytes,
        long? CallingProcessLocalBudgetBytes,
        long? CallingProcessLocalUsageBytes);

    public sealed record RawWddmAdapterMemory(long? DedicatedUsageBytes, long? SharedUsageBytes);

    public sealed record RawWddmProcessGpu(
        int Pid,
        string AdapterLuid,
        long? DedicatedUsageBytes,
        long? SharedUsageBytes,
        double? BusiestEnginePercent,
        string? BusiestEngineType,
        int EngineCount);

    public sealed record RawThermalZone(string InstanceName, double Celsius);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiQueryVideoMemoryInfo
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        int GetParent(ref Guid riid, out IntPtr parent);
        int EnumAdapters(uint adapter, out IntPtr ppAdapter);
        int MakeWindowAssociation(IntPtr windowHandle, uint flags);
        int GetWindowAssociation(out IntPtr windowHandle);
        int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);
        int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
        [PreserveSig] int EnumAdapters1(uint adapter, out IntPtr ppAdapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        int GetParent(ref Guid riid, out IntPtr parent);
        int EnumOutputs(uint output, out IntPtr ppOutput);
        int GetDesc(IntPtr pDesc);
        int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
        [PreserveSig] int GetDesc1(out DxgiAdapterDesc1 pDesc);
    }

    [ComImport, Guid("645967A4-1392-4310-A798-8053CE3E93FD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter3
    {
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
        int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
        int GetParent(ref Guid riid, out IntPtr parent);
        int EnumOutputs(uint output, out IntPtr ppOutput);
        int GetDesc(IntPtr pDesc);
        int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);
        int GetDesc1(out DxgiAdapterDesc1 pDesc);
        int GetDesc2(IntPtr pDesc);
        int RegisterHardwareContentProtectionTeardownStatusEvent(IntPtr hEvent, out uint cookie);
        void UnregisterHardwareContentProtectionTeardownStatus(uint cookie);
        [PreserveSig] int QueryVideoMemoryInfo(uint nodeIndex, uint memorySegmentGroup, out DxgiQueryVideoMemoryInfo pVideoMemoryInfo);
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    public static string FormatLuid(int high, uint low) => $"luid_0x{unchecked((uint)high):X8}_0x{low:X8}";

    public static string ResolveVendorName(uint vendorId) => vendorId switch
    {
        0x8086 => "Intel",
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x1414 => "Microsoft",
        0x5143 => "Qualcomm",
        _ => $"Vendor_0x{vendorId:X4}"
    };

    public static (IReadOnlyList<RawDxgiAdapter> Adapters, string? Error) EnumerateDxgiAdapters()
    {
        var list = new List<RawDxgiAdapter>();
        if (!OperatingSystem.IsWindows()) return (list, "non_windows");
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            Guid iid = typeof(IDXGIFactory1).GUID;
            int hr = CreateDXGIFactory1(ref iid, out factoryPtr);
            if (hr != 0 || factoryPtr == IntPtr.Zero) return (list, $"dxgi_factory_hr:0x{hr:X8}");

            var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
            try
            {
                for (uint i = 0; i < 32; i++)
                {
                    int ehr = factory.EnumAdapters1(i, out IntPtr adapterPtr);
                    if (ehr != 0 || adapterPtr == IntPtr.Zero) break;
                    try
                    {
                        var adapter1 = (IDXGIAdapter1)Marshal.GetObjectForIUnknown(adapterPtr);
                        try
                        {
                            if (adapter1.GetDesc1(out DxgiAdapterDesc1 desc) == 0)
                            {
                                long? budget = null;
                                long? usage = null;
                                if (adapter1 is IDXGIAdapter3 adapter3 &&
                                    adapter3.QueryVideoMemoryInfo(0, 0, out DxgiQueryVideoMemoryInfo mem) == 0)
                                {
                                    budget = unchecked((long)Math.Min(mem.Budget, (ulong)long.MaxValue));
                                    usage = unchecked((long)Math.Min(mem.CurrentUsage, (ulong)long.MaxValue));
                                }

                                bool isSw = (desc.Flags & 2u) != 0;
                                list.Add(new RawDxgiAdapter(
                                    FormatLuid(desc.AdapterLuidHigh, desc.AdapterLuidLow),
                                    desc.VendorId,
                                    desc.DeviceId,
                                    (desc.Description ?? string.Empty).Trim(),
                                    isSw,
                                    unchecked((long)(ulong)desc.DedicatedVideoMemory),
                                    unchecked((long)(ulong)desc.DedicatedSystemMemory),
                                    unchecked((long)(ulong)desc.SharedSystemMemory),
                                    budget,
                                    usage));
                            }
                        }
                        finally { Marshal.ReleaseComObject(adapter1); }
                    }
                    finally { Marshal.Release(adapterPtr); }
                }
            }
            finally { Marshal.ReleaseComObject(factory); }
            return (list, null);
        }
        catch (Exception ex) { return (list, $"dxgi_error:{ex.Message}"); }
        finally { if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr); }
    }

    private static readonly Regex LuidRegex = new(@"luid_0x([0-9A-Fa-f]{8})_0x([0-9A-Fa-f]{8})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PidLuidRegex = new(@"pid_(\d+)_luid_0x([0-9A-Fa-f]{8})_0x([0-9A-Fa-f]{8})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EngTypeRegex = new(@"engtype_([^_]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static (int Pid, string Luid, string? EngType)? ParseGpuCounterInstance(string instanceName)
    {
        if (string.IsNullOrWhiteSpace(instanceName)) return null;
        var m = PidLuidRegex.Match(instanceName);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out int pid)) return null;
        string luid = $"luid_0x{m.Groups[2].Value.ToUpperInvariant()}_0x{m.Groups[3].Value.ToUpperInvariant()}";
        var em = EngTypeRegex.Match(instanceName);
        return (pid, luid, em.Success ? em.Groups[1].Value : null);
    }

    private const uint PdhFmtLarge = 0x00000400;
    private const uint PdhMoreData = 0x800007D2;

    [StructLayout(LayoutKind.Explicit)]
    private struct PdhFmtCounterValue
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public long LargeValue;
        [FieldOffset(8)] public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItemW
    {
        public IntPtr SzName;
        public PdhFmtCounterValue FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    private static (Dictionary<string, long> Values, string? Error) ReadPdhLargeWildcard(string englishCounterPath)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        IntPtr query = IntPtr.Zero;
        try
        {
            uint st = PdhOpenQueryW(null, IntPtr.Zero, out query);
            if (st != 0) return (result, $"pdh_open_failed:0x{st:X8}");
            st = PdhAddEnglishCounterW(query, englishCounterPath, IntPtr.Zero, out IntPtr counter);
            if (st != 0) return (result, $"pdh_add_failed:0x{st:X8}");
            st = PdhCollectQueryData(query);
            if (st != 0) return (result, $"pdh_collect_failed:0x{st:X8}");

            uint bufSize = 0, count = 0;
            st = PdhGetFormattedCounterArrayW(counter, PdhFmtLarge, ref bufSize, ref count, IntPtr.Zero);
            if (st != PdhMoreData || bufSize == 0)
                return (result, st == 0 ? null : $"pdh_size_failed:0x{st:X8}");

            IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
            try
            {
                st = PdhGetFormattedCounterArrayW(counter, PdhFmtLarge, ref bufSize, ref count, buf);
                if (st != 0) return (result, $"pdh_read_failed:0x{st:X8}");
                int itemSize = Marshal.SizeOf<PdhFmtCounterValueItemW>();
                for (uint i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PdhFmtCounterValueItemW>(buf + (int)(i * (uint)itemSize));
                    if (item.FmtValue.CStatus != 0) continue;
                    string? name = Marshal.PtrToStringUni(item.SzName);
                    if (!string.IsNullOrWhiteSpace(name))
                        result[name] = item.FmtValue.LargeValue;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return (result, null);
        }
        catch (Exception ex) { return (result, $"pdh_exception:{ex.Message}"); }
        finally { if (query != IntPtr.Zero) PdhCloseQuery(query); }
    }

    public static (Dictionary<string, RawWddmAdapterMemory> MemoryByLuid, string? Error) ReadWddmAdapterMemory()
    {
        var map = new Dictionary<string, RawWddmAdapterMemory>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return (map, "non_windows");
        (var ded, string? err1) = ReadPdhLargeWildcard(@"\GPU Adapter Memory(*)\Dedicated Usage");
        (var shr, string? err2) = ReadPdhLargeWildcard(@"\GPU Adapter Memory(*)\Shared Usage");
        if (ded.Count == 0 && shr.Count == 0)
            return (map, err1 ?? err2 ?? "pdh_gpu_adapter_memory_unavailable");

        var names = new HashSet<string>(ded.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (string k in shr.Keys) names.Add(k);
        foreach (string inst in names)
        {
            var lm = LuidRegex.Match(inst);
            if (!lm.Success) continue;
            string luid = $"luid_0x{lm.Groups[1].Value.ToUpperInvariant()}_0x{lm.Groups[2].Value.ToUpperInvariant()}";
            long? dVal = ded.TryGetValue(inst, out long dv) ? dv : null;
            long? sVal = shr.TryGetValue(inst, out long sv) ? sv : null;
            if (map.TryGetValue(luid, out var existing))
            {
                long? mergedDed = existing.DedicatedUsageBytes.HasValue || dVal.HasValue ? (existing.DedicatedUsageBytes ?? 0) + (dVal ?? 0) : null;
                long? mergedShr = existing.SharedUsageBytes.HasValue || sVal.HasValue ? (existing.SharedUsageBytes ?? 0) + (sVal ?? 0) : null;
                map[luid] = new RawWddmAdapterMemory(mergedDed, mergedShr);
            }
            else
            {
                map[luid] = new RawWddmAdapterMemory(dVal, sVal);
            }
        }
        string? partialErr = (err1 is not null || err2 is not null)
            ? string.Join(";", new[] { err1, err2 }.Where(e => !string.IsNullOrWhiteSpace(e)))
            : null;
        return (map, partialErr);
    }

    public static (IReadOnlyList<RawWddmProcessGpu> Procs, string? Error) ReadWddmProcessGpu()
    {
        var list = new List<RawWddmProcessGpu>();
        if (!OperatingSystem.IsWindows()) return (list, "non_windows");
        (var ded, string? err1) = ReadPdhLargeWildcard(@"\GPU Process Memory(*)\Dedicated Usage");
        (var shr, string? err2) = ReadPdhLargeWildcard(@"\GPU Process Memory(*)\Shared Usage");
        if (ded.Count == 0 && shr.Count == 0)
            return (list, err1 ?? err2 ?? "pdh_gpu_process_memory_unavailable");

        var agg = new Dictionary<(int Pid, string Luid), (long Ded, bool HasDed, long Shr, bool HasShr)>();
        var names = new HashSet<string>(ded.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (string k in shr.Keys) names.Add(k);
        foreach (string inst in names)
        {
            var parsed = ParseGpuCounterInstance(inst);
            if (parsed is null) continue;
            var key = (parsed.Value.Pid, parsed.Value.Luid);
            agg.TryGetValue(key, out var cur);
            if (ded.TryGetValue(inst, out long dv)) { cur.Ded += dv; cur.HasDed = true; }
            if (shr.TryGetValue(inst, out long sv)) { cur.Shr += sv; cur.HasShr = true; }
            agg[key] = cur;
        }
        foreach (var kv in agg)
        {
            if ((!kv.Value.HasDed || kv.Value.Ded <= 0) && (!kv.Value.HasShr || kv.Value.Shr <= 0)) continue;
            list.Add(new RawWddmProcessGpu(
                kv.Key.Pid, kv.Key.Luid,
                kv.Value.HasDed ? kv.Value.Ded : null,
                kv.Value.HasShr ? kv.Value.Shr : null,
                null, null, 0));
        }
        string? partialErr = (err1 is not null || err2 is not null)
            ? string.Join(";", new[] { err1, err2 }.Where(e => !string.IsNullOrWhiteSpace(e)))
            : null;
        return (list, partialErr);
    }

    public static (IReadOnlyList<RawThermalZone> Zones, string? Error) ReadAcpiThermalZones()
    {
        var list = new List<RawThermalZone>();
        if (!OperatingSystem.IsWindows()) return (list, "non_windows");
        (var temps, string? err) = ReadPdhLargeWildcard(@"\Thermal Zone Information(*)\Temperature");
        if (temps.Count == 0)
            return (list, err ?? "pdh_thermal_zone_unavailable");
        foreach (var kv in temps)
        {
            long rawKelvin = kv.Value;
            if (rawKelvin <= 100 || rawKelvin > 600) continue;
            double celsius = Math.Round(rawKelvin - 273.15, 2);
            list.Add(new RawThermalZone(kv.Key, celsius));
        }
        return (list, null);
    }
}
