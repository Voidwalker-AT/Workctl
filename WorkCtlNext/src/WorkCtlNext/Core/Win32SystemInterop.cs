using System.Runtime.InteropServices;

namespace WorkCtlNext.Core;

internal static class Win32SystemInterop
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;

        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
    {
        public long IdleTime;
        public long KernelTime;
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
        public uint Reserved;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetSystemTimes(
        out FILETIME lpIdleTime,
        out FILETIME lpKernelTime,
        out FILETIME lpUserTime);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        int systemInformationLength,
        out int returnLength);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowVisible(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MEMORYSTATUSEX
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
    internal static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static bool TryGetSystemTimes(out ulong idleTicks, out ulong kernelTicks, out ulong userTicks)
    {
        if (GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user))
        {
            idleTicks = idle.ToUInt64();
            kernelTicks = kernel.ToUInt64();
            userTicks = user.ToUInt64();
            return true;
        }

        idleTicks = 0;
        kernelTicks = 0;
        userTicks = 0;
        return false;
    }

    /// <summary>
    /// Read-only per-logical-processor cumulative times via NtQuerySystemInformation(SystemProcessorPerformanceInformation = 8).
    /// KernelTime includes IdleTime on Windows.
    /// </summary>
    public static bool TryGetPerCoreCpuTimes(out (ulong Idle, ulong Kernel, ulong User)[] cores)
    {
        cores = [];
        if (!OperatingSystem.IsWindows())
            return false;

        const int SystemProcessorPerformanceInformation = 8;
        int procCount = Math.Max(1, Environment.ProcessorCount);
        int structSize = Marshal.SizeOf<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>();
        int bufferBytes = procCount * structSize;
        IntPtr ptr = Marshal.AllocHGlobal(bufferBytes);
        try
        {
            int status = NtQuerySystemInformation(SystemProcessorPerformanceInformation, ptr, bufferBytes, out int returnLength);
            if (status != 0 || returnLength < structSize)
                return false;

            int count = Math.Min(procCount, returnLength / structSize);
            var result = new (ulong Idle, ulong Kernel, ulong User)[count];
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>(IntPtr.Add(ptr, i * structSize));
                result[i] = (
                    info.IdleTime > 0 ? (ulong)info.IdleTime : 0UL,
                    info.KernelTime > 0 ? (ulong)info.KernelTime : 0UL,
                    info.UserTime > 0 ? (ulong)info.UserTime : 0UL);
            }
            cores = result;
            return count > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public static bool TryGetMemoryStatus(out ulong totalBytes, out ulong availableBytes, out uint memoryLoadPercent)
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref status))
        {
            totalBytes = status.ullTotalPhys;
            availableBytes = status.ullAvailPhys;
            memoryLoadPercent = status.dwMemoryLoad;
            return true;
        }

        totalBytes = 0;
        availableBytes = 0;
        memoryLoadPercent = 0;
        return false;
    }
}
