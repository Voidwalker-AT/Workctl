using System.ComponentModel;

using System.Runtime.InteropServices;

using System.Security.Principal;

using System.Text;



namespace WorkCtlNext.Providers;



[Flags]

public enum ProcessControlAccess : uint

{

    QueryLimitedAndSync = 0x00001000 | 0x00100000,

    SetPriority = 0x00001000 | 0x00100000 | 0x00000200,

    Terminate = 0x00001000 | 0x00100000 | 0x00000001

}



public sealed class SafeProcessControlHandle : IDisposable

{

    private IntPtr _handle;

    private readonly Action? _onDispose;

    private bool _disposed;



    public SafeProcessControlHandle(IntPtr handle, Action? onDispose = null)

    {

        _handle = handle;

        _onDispose = onDispose;

    }



    public IntPtr DangerousGetHandle() => _disposed ? IntPtr.Zero : _handle;

    public bool IsValid => !_disposed && _handle != IntPtr.Zero;



    public void Dispose()

    {

        if (_disposed) return;

        _disposed = true;

        if (_onDispose is not null)

        {

            _onDispose();

        }

        else if (_handle != IntPtr.Zero)

        {

            Win32ProcessControlInterop.CloseHandleNative(_handle);

        }

        _handle = IntPtr.Zero;

    }

}



public sealed record CallerIdentitySnapshot(

    int CurrentPid,

    IReadOnlySet<int> AncestorPids,

    int SessionId,

    string? UserSid,

    bool IsElevated,

    bool AncestryComplete = true,

    bool ElevationVerified = true,

    string? AncestryError = null);



public sealed record NativeProcessHandleInspection(

    SafeProcessControlHandle? Handle,

    int Pid,

    long? CreationTimeUtcTicks,

    string? Name,

    string? ExecutablePath,

    int? SessionId,

    string? OwnerSid,

    bool? IsElevated,

    bool? IsCritical,

    uint? ProtectionLevel,

    string? PriorityClass,

    bool NotFound,

    bool AccessDenied,

    int OpenWin32Error,

    string? ErrorMessage) : IDisposable

{

    public void Dispose() => Handle?.Dispose();

}



public sealed record NativeServiceInventorySnapshot(

    IReadOnlyList<Win32HardwareObservabilityInterop.RawServiceRecord> Services,

    bool IsComplete,

    string? Error);



public interface INativeProcessControlBackend

{

    CallerIdentitySnapshot GetCallerIdentity();

    NativeProcessHandleInspection OpenAndInspectProcess(int pid, ProcessControlAccess access);

    long? ReadCreationTimeTicksOnHandle(SafeProcessControlHandle handle);

    string? ReadPriorityClassOnHandle(SafeProcessControlHandle handle);

    (bool Success, int Win32Error, string? Error) SetPriorityClassOnHandle(SafeProcessControlHandle handle, string priorityLevel);

    IReadOnlyList<IntPtr> FindClosableTopLevelWindows(int pid);

    (int PostedCount, string? Error) PostWmCloseToWindows(IReadOnlyList<IntPtr> windows);

    (int PostedCount, string? Error) PostWmCloseToWindowsVerified(
        IReadOnlyList<IntPtr> windows,
        int expectedPid,
        long expectedCreationTicks,
        SafeProcessControlHandle processHandle)
        => PostWmCloseToWindows(windows);

    (bool Success, int Win32Error, string? Error) TerminateProcessOnHandle(SafeProcessControlHandle handle, uint exitCode = 1);

    (bool Exited, int? ExitCode, bool Cancelled) WaitForExitOnHandle(SafeProcessControlHandle handle, TimeSpan timeout, CancellationToken cancellationToken);

    NativeServiceInventorySnapshot EnumerateServiceInventory();

    (IReadOnlyList<Win32SystemObservabilityInterop.RawPortEndpoint> Endpoints, string? Error) EnumeratePortEndpoints();

}



public static class Win32ProcessControlInterop

{

    public const uint PRIORITY_IDLE = 0x00000040;

    public const uint PRIORITY_BELOW_NORMAL = 0x00004000;

    public const uint PRIORITY_NORMAL = 0x00000020;

    public const uint PRIORITY_ABOVE_NORMAL = 0x00008000;

    public const uint PRIORITY_HIGH = 0x00000080;

    public const uint PRIORITY_REALTIME = 0x00000100;



    private const uint TOKEN_QUERY = 0x0008;

    private const int TokenUser = 1;

    private const int TokenElevation = 20;

    private const int ProcessProtectionLevelInfo = 7;

    private const uint PROTECTION_LEVEL_NONE = 0xFFFFFFFE;

    private const uint WM_CLOSE = 0x0010;

    private const uint GW_OWNER = 4;

    private const uint WAIT_OBJECT_0 = 0x00000000;

    private const uint STILL_ACTIVE = 259;



    [StructLayout(LayoutKind.Sequential)]

    private struct FILETIME { public uint Low; public uint High; }



    [StructLayout(LayoutKind.Sequential)]

    private struct PROCESS_PROTECTION_LEVEL_INFORMATION { public uint ProtectionLevel; }



    [StructLayout(LayoutKind.Sequential)]

    private struct TOKEN_ELEVATION { public uint TokenIsElevated; }



    [StructLayout(LayoutKind.Sequential)]

    private struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }



    [StructLayout(LayoutKind.Sequential)]

    private struct TOKEN_USER { public SID_AND_ATTRIBUTES User; }



    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);



    [DllImport("kernel32.dll", SetLastError = true)]

    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);



    [DllImport("kernel32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool CloseHandle(IntPtr hObject);



    [DllImport("kernel32.dll", SetLastError = true)]

    private static extern uint GetProcessId(IntPtr process);



    [DllImport("kernel32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool GetProcessTimes(IntPtr hProcess, out FILETIME lpCreationTime, out FILETIME lpExitTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);



    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);



    [DllImport("kernel32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);



    [DllImport("kernel32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool IsProcessCritical(IntPtr hProcess, [MarshalAs(UnmanagedType.Bool)] out bool critical);



    [DllImport("kernel32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool GetProcessInformation(IntPtr hProcess, int processInformationClass, ref PROCESS_PROTECTION_LEVEL_INFORMATION info, int infoSize);



    [DllImport("kernel32.dll", SetLastError = true)]

    private static extern uint GetPriorityClass(IntPtr hProcess);



    [DllImport("kernel32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);



    [DllImport("kernel32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);



    [DllImport("kernel32.dll", SetLastError = true)]

    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);



    [DllImport("kernel32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);



    [DllImport("advapi32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);



    [DllImport("advapi32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);



    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool ConvertSidToStringSidW(IntPtr pSid, out IntPtr stringSid);



    [DllImport("kernel32.dll", SetLastError = true)]

    private static extern IntPtr LocalFree(IntPtr hMem);



    [DllImport("user32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);



    [DllImport("user32.dll")]

    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);



    [DllImport("user32.dll")]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);



    [DllImport("user32.dll")]

    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);



    [DllImport("user32.dll", SetLastError = true)]

    [return: MarshalAs(UnmanagedType.Bool)]

    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);



    internal static void CloseHandleNative(IntPtr handle)

    {

        if (handle != IntPtr.Zero) CloseHandle(handle);

    }



    public static string? MapPriorityClassToName(uint cls) => cls switch

    {

        PRIORITY_IDLE => "Idle",

        PRIORITY_BELOW_NORMAL => "BelowNormal",

        PRIORITY_NORMAL => "Normal",

        PRIORITY_ABOVE_NORMAL => "AboveNormal",

        PRIORITY_HIGH => "High",

        PRIORITY_REALTIME => "RealTime",

        _ => null

    };



    public static bool TryMapAllowedPriorityNameToWin32(string? name, out string canonical, out uint win32Value)

    {

        canonical = string.Empty;

        win32Value = 0;

        if (string.IsNullOrWhiteSpace(name)) return false;

        switch (name.Trim().ToLowerInvariant())

        {

            case "idle": canonical = "Idle"; win32Value = PRIORITY_IDLE; return true;

            case "belownormal": case "below_normal": case "below-normal": canonical = "BelowNormal"; win32Value = PRIORITY_BELOW_NORMAL; return true;

            case "normal": canonical = "Normal"; win32Value = PRIORITY_NORMAL; return true;

            case "abovenormal": case "above_normal": case "above-normal": canonical = "AboveNormal"; win32Value = PRIORITY_ABOVE_NORMAL; return true;

            default: return false;

        }

    }



    public static bool IsDisallowedHighPriorityName(string? name)

    {

        if (string.IsNullOrWhiteSpace(name)) return false;

        string n = name.Trim().ToLowerInvariant();

        return n is "high" or "realtime" or "real_time" or "real-time";

    }



    public static long? ReadCreationTimeTicks(IntPtr handle)

    {

        if (handle == IntPtr.Zero) return null;

        if (!GetProcessTimes(handle, out FILETIME c, out _, out _, out _)) return null;

        long fileTime = ((long)c.High << 32) | c.Low;

        if (fileTime <= 0) return null;

        try { return DateTime.FromFileTimeUtc(fileTime).Ticks; }

        catch { return null; }

    }



    public static string? ReadImagePath(IntPtr handle)

    {

        if (handle == IntPtr.Zero) return null;

        char[] buf = new char[1024];

        uint sz = (uint)buf.Length;

        return QueryFullProcessImageNameW(handle, 0, buf, ref sz) && sz > 0

            ? new string(buf, 0, (int)sz)

            : null;

    }



    public static (string? OwnerSid, bool? IsElevated) ReadTokenIdentity(IntPtr handle)

    {

        if (handle == IntPtr.Zero) return (null, null);

        if (!OpenProcessToken(handle, TOKEN_QUERY, out IntPtr token) || token == IntPtr.Zero)

            return (null, null);

        try

        {

            string? sidStr = null;

            GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out int needed);

            if (needed > 0)

            {

                IntPtr buf = Marshal.AllocHGlobal(needed);

                try

                {

                    if (GetTokenInformation(token, TokenUser, buf, needed, out _))

                    {

                        var tu = Marshal.PtrToStructure<TOKEN_USER>(buf);

                        if (tu.User.Sid != IntPtr.Zero && ConvertSidToStringSidW(tu.User.Sid, out IntPtr pStr))

                        {

                            try { sidStr = Marshal.PtrToStringUni(pStr); }

                            finally { LocalFree(pStr); }

                        }

                    }

                }

                finally { Marshal.FreeHGlobal(buf); }

            }



            bool? elevated = null;

            int elevSize = Marshal.SizeOf<TOKEN_ELEVATION>();

            IntPtr elevBuf = Marshal.AllocHGlobal(elevSize);

            try

            {

                if (GetTokenInformation(token, TokenElevation, elevBuf, elevSize, out _))

                {

                    var te = Marshal.PtrToStructure<TOKEN_ELEVATION>(elevBuf);

                    elevated = te.TokenIsElevated != 0;

                }

            }

            finally { Marshal.FreeHGlobal(elevBuf); }



            return (sidStr, elevated);

        }

        finally { CloseHandle(token); }

    }



    public static NativeProcessHandleInspection OpenAndInspect(int pid, ProcessControlAccess access)

    {

        if (!OperatingSystem.IsWindows())

            return new NativeProcessHandleInspection(null, pid, null, null, null, null, null, null, null, null, null, false, false, -1, "non_windows");

        if (pid <= 0)

            return new NativeProcessHandleInspection(null, pid, null, null, null, null, null, null, null, null, null, true, false, 87, "invalid_pid");



        IntPtr h = OpenProcess((uint)access, false, (uint)pid);

        if (h == IntPtr.Zero)

        {

            int err = Marshal.GetLastWin32Error();

            bool accessDenied = err == 5;

            bool notFound = err == 87;

            return new NativeProcessHandleInspection(null, pid, null, null, null, null, null, null, null, null, null,

                notFound, accessDenied, err, $"OpenProcess_win32:{err}");

        }



        var safeHandle = new SafeProcessControlHandle(h);

        try

        {

            uint verifiedPid = GetProcessId(h);

            if (verifiedPid != (uint)pid)

            {

                safeHandle.Dispose();

                return new NativeProcessHandleInspection(null, pid, null, null, null, null, null, null, null, null, null,

                    false, false, 0, "handle_pid_mismatch");

            }



            long? createdTicks = ReadCreationTimeTicks(h);

            string? exePath = ReadImagePath(h);

            string? name = !string.IsNullOrWhiteSpace(exePath) ? Path.GetFileNameWithoutExtension(exePath) : null;

            int? sessionId = ProcessIdToSessionId((uint)pid, out uint sidNum) ? (int)sidNum : null;

            (string? ownerSid, bool? isElevated) = ReadTokenIdentity(h);

            bool? isCritical = IsProcessCritical(h, out bool crit) ? crit : null;

            uint? protLevel = null;

            var prot = new PROCESS_PROTECTION_LEVEL_INFORMATION();

            if (GetProcessInformation(h, ProcessProtectionLevelInfo, ref prot, Marshal.SizeOf<PROCESS_PROTECTION_LEVEL_INFORMATION>()))

                protLevel = prot.ProtectionLevel == PROTECTION_LEVEL_NONE ? 0u : (prot.ProtectionLevel == 0u ? 0x10000u : prot.ProtectionLevel);

            uint priRaw = GetPriorityClass(h);

            string? priName = priRaw != 0 ? MapPriorityClassToName(priRaw) : null;



            return new NativeProcessHandleInspection(

                safeHandle, pid, createdTicks, name, exePath, sessionId, ownerSid,

                isElevated, isCritical, protLevel, priName, false, false, 0, null);

        }

        catch (Exception ex)

        {

            safeHandle.Dispose();

            return new NativeProcessHandleInspection(null, pid, null, null, null, null, null, null, null, null, null,

                false, false, 0, ex.Message);

        }

    }



    public static IReadOnlyList<IntPtr> FindClosableWindows(int pid)

    {

        var result = new List<IntPtr>();

        if (!OperatingSystem.IsWindows() || pid <= 0) return result;

        EnumWindows((hwnd, _) =>

        {

            GetWindowThreadProcessId(hwnd, out uint wPid);

            if (wPid == (uint)pid && IsWindowVisible(hwnd) && GetWindow(hwnd, GW_OWNER) == IntPtr.Zero)

                result.Add(hwnd);

            return true;

        }, IntPtr.Zero);

        return result;

    }



    public static (int PostedCount, string? Error) PostWmClose(IReadOnlyList<IntPtr> windows)

    {

        int posted = 0;

        string? lastErr = null;

        foreach (IntPtr hwnd in windows)

        {

            if (PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))

                posted++;

            else

                lastErr = $"PostMessageW_win32:{Marshal.GetLastWin32Error()}";

        }

        return (posted, posted > 0 ? null : lastErr);

    }

    public static (int PostedCount, string? Error) PostWmCloseVerified(
        IReadOnlyList<IntPtr> windows,
        int expectedPid,
        long expectedCreationTicks,
        SafeProcessControlHandle processHandle)
    {
        if (!OperatingSystem.IsWindows())
            return (0, "not_windows");
        if (!processHandle.IsValid)
            return (0, "invalid_process_handle");

        int posted = 0;
        string? lastErr = null;
        foreach (IntPtr hwnd in windows)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            {
                lastErr = "window_not_valid";
                continue;
            }

            _ = GetWindowThreadProcessId(hwnd, out uint ownerPid);
            if ((int)ownerPid != expectedPid)
            {
                lastErr = $"window_owner_mismatch:expected={expectedPid},actual={ownerPid}";
                continue;
            }

            long? liveTicks = ReadCreationTimeTicks(processHandle.DangerousGetHandle());
            if (!liveTicks.HasValue || liveTicks.Value != expectedCreationTicks)
            {
                lastErr = $"process_identity_changed:expected={expectedCreationTicks},actual={liveTicks?.ToString() ?? "null"}";
                break;
            }

            if (PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                posted++;
            else
                lastErr = $"PostMessageW_win32:{Marshal.GetLastWin32Error()}";
        }

        return (posted, posted > 0 ? null : lastErr ?? "no_verified_windows_posted");
    }



    public static (bool Success, int Win32Error, string? Error) TerminateHandle(SafeProcessControlHandle handle, uint exitCode)

    {

        if (!handle.IsValid) return (false, 6, "invalid_handle");

        if (TerminateProcess(handle.DangerousGetHandle(), exitCode))

            return (true, 0, null);

        int err = Marshal.GetLastWin32Error();

        return (false, err, $"TerminateProcess_win32:{err}");

    }



    public static (bool Success, int Win32Error, string? Error) SetPriorityOnHandle(SafeProcessControlHandle handle, uint win32Priority)

    {

        if (!handle.IsValid) return (false, 6, "invalid_handle");

        if (SetPriorityClass(handle.DangerousGetHandle(), win32Priority))

            return (true, 0, null);

        int err = Marshal.GetLastWin32Error();

        return (false, err, $"SetPriorityClass_win32:{err}");

    }



    public static string? ReadPriorityOnHandle(SafeProcessControlHandle handle)

    {

        if (!handle.IsValid) return null;

        uint raw = GetPriorityClass(handle.DangerousGetHandle());

        return raw != 0 ? MapPriorityClassToName(raw) : null;

    }



    public static (bool Exited, int? ExitCode, bool Cancelled) WaitForExit(SafeProcessControlHandle handle, TimeSpan timeout, CancellationToken ct)

    {

        if (!handle.IsValid) return (false, null, false);

        var deadline = DateTimeOffset.UtcNow + timeout;

        IntPtr h = handle.DangerousGetHandle();

        while (true)

        {

            if (ct.IsCancellationRequested)

                return (false, null, true);

            uint wait = WaitForSingleObject(h, 50);

            if (wait == WAIT_OBJECT_0)

            {

                int? code = GetExitCodeProcess(h, out uint rawCode) && rawCode != STILL_ACTIVE ? unchecked((int)rawCode) : null;

                return (true, code, false);

            }

            if (DateTimeOffset.UtcNow >= deadline)

                return (false, null, false);

        }

    }

}



public sealed class Win32NativeProcessControlBackend : INativeProcessControlBackend

{

    public CallerIdentitySnapshot GetCallerIdentity()

    {

        int curPid = Environment.ProcessId;

        var ancestors = new HashSet<int>();
        bool ancestryComplete = false;
        string? ancestryError = null;

        try
        {
            var inv = Win32SystemObservabilityInterop.CaptureFastProcessInventory();
            var map = new Dictionary<int, int>(inv.Count);
            foreach (var rec in inv) map[rec.Pid] = rec.ParentPid;
            if (map.ContainsKey(curPid))
            {
                int walk = curPid;
                for (int depth = 0; depth < 32 && map.TryGetValue(walk, out int ppid); depth++)
                {
                    if (ppid <= 0 || ppid == walk || !ancestors.Add(ppid)) break;
                    walk = ppid;
                }
                ancestryComplete = true;
            }
            else
            {
                ancestryError = "current_pid_missing_from_process_inventory";
            }
        }
        catch (Exception ex)
        {
            ancestryError = ex.GetType().Name + ": " + ex.Message;
        }

        int sessionId = -1;
        try { sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId; } catch { }

        string? sid = null;
        bool elevated = false;
        bool elevationVerified = false;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                sid = id.User?.Value;
                elevated = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                elevationVerified = !string.IsNullOrWhiteSpace(sid);
            }
            catch
            {
                elevationVerified = false;
            }
        }

        return new CallerIdentitySnapshot(curPid, ancestors, sessionId, sid, elevated, ancestryComplete, elevationVerified, ancestryError);

    }



    public NativeProcessHandleInspection OpenAndInspectProcess(int pid, ProcessControlAccess access)

        => Win32ProcessControlInterop.OpenAndInspect(pid, access);



    public long? ReadCreationTimeTicksOnHandle(SafeProcessControlHandle handle)

        => handle.IsValid ? Win32ProcessControlInterop.ReadCreationTimeTicks(handle.DangerousGetHandle()) : null;



    public string? ReadPriorityClassOnHandle(SafeProcessControlHandle handle)

        => Win32ProcessControlInterop.ReadPriorityOnHandle(handle);



    public (bool Success, int Win32Error, string? Error) SetPriorityClassOnHandle(SafeProcessControlHandle handle, string priorityLevel)

    {

        if (!Win32ProcessControlInterop.TryMapAllowedPriorityNameToWin32(priorityLevel, out _, out uint val))

            return (false, 87, "priority_level_not_allowed");

        return Win32ProcessControlInterop.SetPriorityOnHandle(handle, val);

    }



    public IReadOnlyList<IntPtr> FindClosableTopLevelWindows(int pid)

        => Win32ProcessControlInterop.FindClosableWindows(pid);



    public (int PostedCount, string? Error) PostWmCloseToWindows(IReadOnlyList<IntPtr> windows)

        => Win32ProcessControlInterop.PostWmClose(windows);

    public (int PostedCount, string? Error) PostWmCloseToWindowsVerified(
        IReadOnlyList<IntPtr> windows,
        int expectedPid,
        long expectedCreationTicks,
        SafeProcessControlHandle processHandle)
        => Win32ProcessControlInterop.PostWmCloseVerified(windows, expectedPid, expectedCreationTicks, processHandle);



    public (bool Success, int Win32Error, string? Error) TerminateProcessOnHandle(SafeProcessControlHandle handle, uint exitCode = 1)

        => Win32ProcessControlInterop.TerminateHandle(handle, exitCode);



    public (bool Exited, int? ExitCode, bool Cancelled) WaitForExitOnHandle(SafeProcessControlHandle handle, TimeSpan timeout, CancellationToken cancellationToken)

        => Win32ProcessControlInterop.WaitForExit(handle, timeout, cancellationToken);



    public NativeServiceInventorySnapshot EnumerateServiceInventory()

    {

        (var services, bool isComplete, string? err) = Win32HardwareObservabilityInterop.EnumerateServicesReadOnly(includeConfig: false);

        return new NativeServiceInventorySnapshot(services, isComplete, err);

    }



    public (IReadOnlyList<Win32SystemObservabilityInterop.RawPortEndpoint> Endpoints, string? Error) EnumeratePortEndpoints()

    {

        (var eps, var errs) = Win32SystemObservabilityInterop.EnumeratePortEndpoints();

        return (eps, errs.Count > 0 ? string.Join("; ", errs) : null);

    }

}

