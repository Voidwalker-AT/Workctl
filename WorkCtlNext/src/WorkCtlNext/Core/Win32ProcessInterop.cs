using System.Runtime.InteropServices;

namespace WorkCtlNext.Core;

public sealed record ListeningTcpEndpointSnapshot(
    int OwningPid,
    string LocalAddress,
    int LocalPort,
    string AddressFamily,
    string BindScope);

public sealed record TcpTableEnumerationResult(
    bool Succeeded,
    IReadOnlyList<ListeningTcpEndpointSnapshot> Endpoints,
    uint? NativeErrorCode = null,
    string? ErrorMessage = null,
    int RetryCount = 0,
    bool Truncated = false);

internal static class Win32ProcessInterop
{
    private const uint Th32csSnapProcess = 0x00000002;
    internal const uint ProcessQueryLimitedInformation = 0x1000;
    internal const uint ProcessTerminate = 0x0001;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;
    private const uint ScManagerEnumerateService = 0x0004;
    private const int ScEnumProcessInfo = 0;
    private const uint ServiceWin32 = 0x00000030;
    private const uint ServiceActive = 0x00000001;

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
    private struct ENUM_SERVICE_STATUS_PROCESSW
    {
        public nint lpServiceName;
        public nint lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        nint hProcess,
        out Win32SystemInterop.FILETIME lpCreationTime,
        out Win32SystemInterop.FILETIME lpExitTime,
        out Win32SystemInterop.FILETIME lpKernelTime,
        out Win32SystemInterop.FILETIME lpUserTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char[] lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(nint hProcess, uint uExitCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint ProcessHandle, uint DesiredAccess, out nint TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(nint TokenHandle, int TokenInformationClass, nint TokenInformation, int TokenInformationLength, out int ReturnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupAccountSidW(
        string? lpSystemName,
        nint Sid,
        char[] Name,
        ref int cchName,
        char[] ReferencedDomainName,
        ref int cchReferencedDomainName,
        out int peUse);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusExW(
        nint hSCManager,
        int InfoLevel,
        uint dwServiceType,
        uint dwServiceState,
        nint lpServices,
        uint cbBufSize,
        out uint pcbBytesNeeded,
        out uint lpServicesReturned,
        ref uint lpResumeHandle,
        string? pszGroupName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint hSCObject);

    public sealed record ToolhelpEntry(int Pid, int ParentPid, string ExeFile, uint Threads);

    public static Dictionary<int, ToolhelpEntry> CaptureToolhelpMap()
    {
        var map = new Dictionary<int, ToolhelpEntry>(512);
        if (!OperatingSystem.IsWindows())
            return map;

        nint snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snap == nint.Zero || snap == -1)
            return map;

        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>(), szExeFile = string.Empty };
            if (!Process32FirstW(snap, ref entry))
                return map;

            do
            {
                int pid = unchecked((int)entry.th32ProcessID);
                int ppid = unchecked((int)entry.th32ParentProcessID);
                map[pid] = new ToolhelpEntry(pid, ppid, entry.szExeFile ?? string.Empty, entry.cntThreads);
            }
            while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }

        return map;
    }

    public static bool TryQueryProcessMetadata(
        int pid,
        bool includeOwner,
        out long creationUtcTicks,
        out string? exePath,
        out string? owner,
        out string? ownerUnavailableReason)
    {
        creationUtcTicks = 0;
        exePath = null;
        owner = null;
        ownerUnavailableReason = null;

        if (!OperatingSystem.IsWindows() || pid <= 0)
        {
            ownerUnavailableReason = "System idle/kernel pseudo-process";
            return false;
        }

        nint hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProc == nint.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            ownerUnavailableReason = err == 5 ? "Access denied" : $"Unavailable (Win32 {err})";
            return false;
        }

        try
        {
            if (GetProcessTimes(hProc, out Win32SystemInterop.FILETIME created, out _, out _, out _))
                creationUtcTicks = FileTimeToUtcTicks(created);

            var buf = new char[1024];
            int len = buf.Length;
            if (QueryFullProcessImageNameW(hProc, 0, buf, ref len) && len > 0)
                exePath = new string(buf, 0, len);

            if (includeOwner)
            {
                if (!TryReadTokenOwner(hProc, out owner, out ownerUnavailableReason))
                    owner = null;
            }
            return true;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static bool TryReadTokenOwner(nint hProcess, out string? owner, out string? reason)
    {
        owner = null;
        reason = null;

        if (!OpenProcessToken(hProcess, TokenQuery, out nint hToken) || hToken == nint.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            reason = err == 5 ? "Access denied (protected token)" : $"Token unavailable (Win32 {err})";
            return false;
        }

        nint tokenBuf = nint.Zero;
        try
        {
            _ = GetTokenInformation(hToken, TokenUserClass, nint.Zero, 0, out int needed);
            if (needed <= 0)
            {
                reason = "Token query failed";
                return false;
            }

            tokenBuf = Marshal.AllocHGlobal(needed);
            if (!GetTokenInformation(hToken, TokenUserClass, tokenBuf, needed, out _))
            {
                int err = Marshal.GetLastWin32Error();
                reason = $"Token read failed (Win32 {err})";
                return false;
            }

            nint sid = Marshal.ReadIntPtr(tokenBuf);
            var name = new char[256];
            var dom = new char[256];
            int cName = name.Length;
            int cDom = dom.Length;
            if (!LookupAccountSidW(null, sid, name, ref cName, dom, ref cDom, out _))
            {
                reason = "SID lookup failed";
                return false;
            }

            string acct = new(name, 0, cName);
            string domain = cDom > 0 ? new string(dom, 0, cDom) : string.Empty;
            owner = string.IsNullOrEmpty(domain) ? acct : $"{domain}\\{acct}";
            return true;
        }
        finally
        {
            if (tokenBuf != nint.Zero)
                Marshal.FreeHGlobal(tokenBuf);
            CloseHandle(hToken);
        }
    }

    public static Dictionary<int, List<ProcessServiceAssociation>> CaptureServicesByPid()
    {
        var result = new Dictionary<int, List<ProcessServiceAssociation>>();
        if (!OperatingSystem.IsWindows())
            return result;

        nint scm = OpenSCManagerW(null, null, ScManagerEnumerateService);
        if (scm == nint.Zero)
            return result;

        nint buf = nint.Zero;
        try
        {
            uint resume = 0;
            _ = EnumServicesStatusExW(scm, ScEnumProcessInfo, ServiceWin32, ServiceActive, nint.Zero, 0, out uint bytesNeeded, out _, ref resume, null);
            if (bytesNeeded == 0)
                return result;

            uint alloc = bytesNeeded + 4096;
            buf = Marshal.AllocHGlobal((int)alloc);
            resume = 0;
            if (!EnumServicesStatusExW(scm, ScEnumProcessInfo, ServiceWin32, ServiceActive, buf, alloc, out _, out uint count, ref resume, null))
                return result;

            int stride = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESSW>();
            for (int i = 0; i < count; i++)
            {
                ENUM_SERVICE_STATUS_PROCESSW item = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESSW>(buf + i * stride);
                int pid = unchecked((int)item.ServiceStatusProcess.dwProcessId);
                if (pid <= 0)
                    continue;

                string svcName = Marshal.PtrToStringUni(item.lpServiceName) ?? string.Empty;
                string dispName = Marshal.PtrToStringUni(item.lpDisplayName) ?? svcName;
                string state = item.ServiceStatusProcess.dwCurrentState switch
                {
                    4 => "Running",
                    2 => "StartPending",
                    3 => "StopPending",
                    7 => "Paused",
                    _ => "Active"
                };

                if (!result.TryGetValue(pid, out var list))
                {
                    list = [];
                    result[pid] = list;
                }
                list.Add(new ProcessServiceAssociation(svcName, dispName, state));
            }
        }
        finally
        {
            if (buf != nint.Zero)
                Marshal.FreeHGlobal(buf);
            CloseServiceHandle(scm);
        }

        return result;
    }

    public static bool TryVerifyProcessHandleIdentity(
        nint hProc,
        ProcessIdentityToken expectedIdentity,
        out string errorCode,
        out string errorMessage)
    {
        errorCode = string.Empty;
        errorMessage = string.Empty;

        if (expectedIdentity.CreationTimeUtcTicks <= 0)
        {
            errorCode = "IDENTITY_UNVERIFIED";
            errorMessage = $"PID {expectedIdentity.Pid} has no verified creation timestamp; refusing termination (fail-closed).";
            return false;
        }

        long liveCreated = 0;
        if (GetProcessTimes(hProc, out Win32SystemInterop.FILETIME created, out _, out _, out _))
            liveCreated = FileTimeToUtcTicks(created);

        if (liveCreated <= 0)
        {
            errorCode = "IDENTITY_UNVERIFIED";
            errorMessage = $"Unable to read live creation timestamp for PID {expectedIdentity.Pid}; refusing termination (fail-closed).";
            return false;
        }

        if (liveCreated != expectedIdentity.CreationTimeUtcTicks)
        {
            errorCode = "PID_REUSED";
            errorMessage = $"PID {expectedIdentity.Pid} creation timestamp changed ({expectedIdentity.CreationTimeUtcTicks} -> {liveCreated}); aborted due to PID reuse.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedIdentity.ExecutablePath))
        {
            var buf = new char[2048];
            int len = buf.Length;
            if (!QueryFullProcessImageNameW(hProc, 0, buf, ref len) || len <= 0)
            {
                errorCode = "IDENTITY_UNVERIFIED";
                errorMessage = $"Unable to verify executable path for PID {expectedIdentity.Pid}; refusing termination (fail-closed).";
                return false;
            }

            string liveExe = new(buf, 0, len);
            if (!string.Equals(liveExe, expectedIdentity.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                errorCode = "PID_REUSED";
                errorMessage = $"PID {expectedIdentity.Pid} executable path changed; aborted due to PID reuse.";
                return false;
            }
        }

        return true;
    }

    public static ProcessTerminationResult TerminateVerifiedPid(
        ProcessIdentityToken expectedIdentity)
    {
        if (!OperatingSystem.IsWindows() || expectedIdentity.Pid <= 4)
            return new ProcessTerminationResult(false, expectedIdentity.Pid, expectedIdentity.Name, "force", "Refused protected/kernel PID.", "PROTECTED_PROCESS");

        if (expectedIdentity.CreationTimeUtcTicks <= 0)
            return new ProcessTerminationResult(false, expectedIdentity.Pid, expectedIdentity.Name, "force",
                $"PID {expectedIdentity.Pid} has no verified creation timestamp; refusing termination (fail-closed).",
                "IDENTITY_UNVERIFIED");

        nint hProc = OpenProcess(ProcessTerminate | ProcessQueryLimitedInformation, false, expectedIdentity.Pid);
        if (hProc == nint.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            string code = err == 5 ? "ACCESS_DENIED" : (err == 87 ? "PROCESS_EXITED" : "OPEN_FAILED");
            string msg = err == 5
                ? $"Windows denied termination access for PID {expectedIdentity.Pid} (elevation never bypassed)."
                : (err == 87 ? $"Process PID {expectedIdentity.Pid} has already exited." : $"OpenProcess failed with Win32 error {err}.");
            return new ProcessTerminationResult(false, expectedIdentity.Pid, expectedIdentity.Name, "force", msg, code);
        }

        try
        {
            // Revalidate creation time + executable on THIS handle immediately prior to TerminateProcess (prevents TOCTOU PID reuse!)
            if (!TryVerifyProcessHandleIdentity(hProc, expectedIdentity, out string verifyCode, out string verifyMsg))
            {
                return new ProcessTerminationResult(false, expectedIdentity.Pid, expectedIdentity.Name, "force", verifyMsg, verifyCode);
            }

            if (!TerminateProcess(hProc, 1))
            {
                int err = Marshal.GetLastWin32Error();
                return new ProcessTerminationResult(false, expectedIdentity.Pid, expectedIdentity.Name, "force",
                    $"TerminateProcess failed (Win32 error {err}).", "TERMINATE_FAILED");
            }

            return new ProcessTerminationResult(true, expectedIdentity.Pid, expectedIdentity.Name, "force",
                $"Force-terminated {expectedIdentity.Name} (PID {expectedIdentity.Pid}).", null, 1);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static long FileTimeToUtcTicks(Win32SystemInterop.FILETIME ft)
    {
        long raw = unchecked((long)ft.ToUInt64());
        return raw > 0 ? DateTime.FromFileTimeUtc(raw).Ticks : 0;
    }

    // =========================================================================
    // Phase 4A: Read-only Native Windows Listening TCP Endpoint Observation
    // (iphlpapi.dll GetExtendedTcpTable — zero netstat/pwsh subprocess spawning)
    // =========================================================================

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;
    private const uint ErrorInsufficientBuffer = 122;
    private const int MaxTcpTableBufferBytes = 8 * 1024 * 1024;
    private const int MaxListeningEndpointsReturned = 4096;
    public const int DefaultMaxTcpTableRetries = 4;

    internal delegate uint GetExtendedTcpTableDelegate(
        nint pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        nint pTcpTable,
        ref int pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved = 0);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MIB_TCPROW_OWNER_PID
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    /// <summary>
    /// Enumerates local TCP listening sockets (IPv4 + IPv6) with owning PID via native Windows
    /// iphlpapi.dll GetExtendedTcpTable. Strictly read-only: sends ZERO network packets and spawns
    /// ZERO subprocesses. Never classifies arbitrary TCP sockets as HTTP APIs.
    /// </summary>
    public static IReadOnlyList<ListeningTcpEndpointSnapshot> EnumerateListeningTcpEndpoints()
        => EnumerateListeningTcpEndpointsDetailed().Endpoints;

    /// <summary>
    /// Bounded, cancellable, fail-closed enumeration of local TCP listening sockets (IPv4 + IPv6).
    /// Preserves native error codes and NEVER fabricates a successful empty table when native
    /// observation fails, exceeds safe caps, is truncated, or is cancelled.
    /// </summary>
    public static TcpTableEnumerationResult EnumerateListeningTcpEndpointsDetailed(
        CancellationToken cancellationToken = default,
        TimeSpan? elapsedBudget = null,
        int maxRetries = DefaultMaxTcpTableRetries)
    {
        if (!OperatingSystem.IsWindows())
            return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), null, "unsupported_platform");

        return EnumerateListeningTcpEndpointsCore(
            (nint buf, ref int size, bool order, int af, int cls, uint res) =>
                GetExtendedTcpTable(buf, ref size, order, af, cls, res),
            cancellationToken,
            elapsedBudget,
            maxRetries);
    }

    internal static TcpTableEnumerationResult EnumerateListeningTcpEndpointsCore(
        GetExtendedTcpTableDelegate nativeCall,
        CancellationToken cancellationToken = default,
        TimeSpan? elapsedBudget = null,
        int maxRetries = DefaultMaxTcpTableRetries,
        int maxBufferBytes = MaxTcpTableBufferBytes,
        int maxEndpoints = MaxListeningEndpointsReturned)
    {
        ArgumentNullException.ThrowIfNull(nativeCall);
        int boundedRetries = Math.Clamp(maxRetries, 1, 16);
        int boundedBufferCap = Math.Clamp(maxBufferBytes, 64, MaxTcpTableBufferBytes);
        int boundedEndpointCap = Math.Clamp(maxEndpoints, 1, MaxListeningEndpointsReturned);
        TimeSpan budget = elapsedBudget ?? TimeSpan.FromSeconds(2);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var results = new List<ListeningTcpEndpointSnapshot>(64);
        int totalRetries = 0;
        bool truncated = false;

        TcpTableEnumerationResult v4 = CollectTcpListenersForFamily(
            nativeCall, AfInet, results, cancellationToken, sw, budget, boundedRetries, boundedBufferCap, boundedEndpointCap);
        totalRetries += v4.RetryCount;
        truncated |= v4.Truncated;
        if (!v4.Succeeded)
            return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), v4.NativeErrorCode, v4.ErrorMessage, totalRetries, truncated);

        TcpTableEnumerationResult v6 = CollectTcpListenersForFamily(
            nativeCall, AfInet6, results, cancellationToken, sw, budget, boundedRetries, boundedBufferCap, boundedEndpointCap);
        totalRetries += v6.RetryCount;
        truncated |= v6.Truncated;
        if (!v6.Succeeded)
            return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), v6.NativeErrorCode, v6.ErrorMessage, totalRetries, truncated);

        return new TcpTableEnumerationResult(true, results, 0, null, totalRetries, truncated);
    }

    private static TcpTableEnumerationResult CollectTcpListenersForFamily(
        GetExtendedTcpTableDelegate nativeCall,
        int addressFamily,
        List<ListeningTcpEndpointSnapshot> results,
        CancellationToken cancellationToken,
        System.Diagnostics.Stopwatch sw,
        TimeSpan budget,
        int maxRetries,
        int maxBufferBytes,
        int maxEndpoints)
    {
        if (cancellationToken.IsCancellationRequested)
            return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), null, "cancelled");

        int bufferSize = 0;
        uint queryRet = nativeCall(nint.Zero, ref bufferSize, true, addressFamily, TcpTableOwnerPidListener, 0);
        if (queryRet != ErrorInsufficientBuffer && queryRet != 0)
            return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), queryRet, $"native_size_query_failed:{queryRet}");

        if (bufferSize == 0 && queryRet == 0)
            return new TcpTableEnumerationResult(true, Array.Empty<ListeningTcpEndpointSnapshot>(), 0, null, 0, false);

        if (bufferSize < 4 || bufferSize > maxBufferBytes)
            return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), queryRet, $"invalid_or_oversized_buffer:{bufferSize}");

        nint buffer = nint.Zero;
        int retries = 0;
        try
        {
            uint ret = ErrorInsufficientBuffer;
            int allocatedSize = 0;
            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), null, "cancelled", retries);
                if (sw.Elapsed > budget)
                    return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), null, "elapsed_budget_exceeded", retries);

                if (bufferSize < 4 || bufferSize > maxBufferBytes)
                    return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), ret, $"invalid_or_oversized_buffer:{bufferSize}", retries);

                if (buffer != nint.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = nint.Zero;
                }

                allocatedSize = bufferSize;
                buffer = Marshal.AllocHGlobal(allocatedSize);
                ret = nativeCall(buffer, ref bufferSize, true, addressFamily, TcpTableOwnerPidListener, 0);
                if (ret == 0)
                    break;
                if (ret == ErrorInsufficientBuffer)
                {
                    retries++;
                    if (attempt == maxRetries)
                        return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), ret, $"retry_limit_exceeded:{retries}", retries);
                    // Ensure growth if native returned same or smaller size under oscillation
                    if (bufferSize <= allocatedSize)
                        bufferSize = allocatedSize <= maxBufferBytes / 2 ? allocatedSize * 2 : maxBufferBytes + 1;
                    continue;
                }

                return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), ret, $"native_query_failed:{ret}", retries);
            }

            if (ret != 0 || buffer == nint.Zero)
                return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), ret, $"native_query_failed:{ret}", retries);

            int entryCount = Marshal.ReadInt32(buffer);
            if (entryCount < 0)
                return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), ret, $"malformed_negative_entry_count:{entryCount}", retries);
            if (entryCount == 0)
                return new TcpTableEnumerationResult(true, Array.Empty<ListeningTcpEndpointSnapshot>(), 0, null, retries, false);

            int rowSize = addressFamily == AfInet
                ? Marshal.SizeOf<MIB_TCPROW_OWNER_PID>()
                : Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();

            long requiredPayloadBytes = 4L + ((long)entryCount * rowSize);
            if (requiredPayloadBytes > allocatedSize)
            {
                return new TcpTableEnumerationResult(
                    false,
                    Array.Empty<ListeningTcpEndpointSnapshot>(),
                    ret,
                    $"malformed_or_truncated_native_table:entries={entryCount},rowSize={rowSize},allocated={allocatedSize}",
                    retries);
            }

            int remainingCap = Math.Max(0, maxEndpoints - results.Count);
            bool truncated = entryCount > remainingCap;
            int countToRead = Math.Min(entryCount, remainingCap);
            nint rowPtr = nint.Add(buffer, 4);

            if (addressFamily == AfInet)
            {
                for (int i = 0; i < countToRead; i++)
                {
                    var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                    rowPtr = nint.Add(rowPtr, rowSize);

                    int port = NetworkOrderToHostPort(row.LocalPort);
                    if (port <= 0 || port > 65535)
                        continue;

                    var ip = new System.Net.IPAddress(row.LocalAddr);
                    string addrStr = ip.ToString();
                    string scope = ClassifyBindScope(ip);
                    results.Add(new ListeningTcpEndpointSnapshot(
                        OwningPid: unchecked((int)row.OwningPid),
                        LocalAddress: addrStr,
                        LocalPort: port,
                        AddressFamily: "IPv4",
                        BindScope: scope));
                }
            }
            else if (addressFamily == AfInet6)
            {
                for (int i = 0; i < countToRead; i++)
                {
                    var row = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(rowPtr);
                    rowPtr = nint.Add(rowPtr, rowSize);

                    int port = NetworkOrderToHostPort(row.LocalPort);
                    if (port <= 0 || port > 65535 || row.LocalAddr is null || row.LocalAddr.Length != 16)
                        continue;

                    var ip = new System.Net.IPAddress(row.LocalAddr, row.LocalScopeId);
                    string addrStr = ip.ToString();
                    string scope = ClassifyBindScope(ip);
                    results.Add(new ListeningTcpEndpointSnapshot(
                        OwningPid: unchecked((int)row.OwningPid),
                        LocalAddress: addrStr,
                        LocalPort: port,
                        AddressFamily: "IPv6",
                        BindScope: scope));
                }
            }

            return new TcpTableEnumerationResult(true, results, 0, null, retries, truncated);
        }
        catch (OperationCanceledException)
        {
            return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), null, "cancelled", retries);
        }
        catch (Exception ex)
        {
            return new TcpTableEnumerationResult(false, Array.Empty<ListeningTcpEndpointSnapshot>(), null, $"interop_exception:{ex.GetType().Name}", retries);
        }
        finally
        {
            if (buffer != nint.Zero)
                Marshal.FreeHGlobal(buffer);
        }
    }

    public static int NetworkOrderToHostPort(uint rawPort)
    {
        uint low16 = rawPort & 0xFFFFu;
        return (int)(((low16 & 0xFFu) << 8) | ((low16 >> 8) & 0xFFu));
    }

    public static string ClassifyBindScope(System.Net.IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);

        // Unwrap IPv4-mapped IPv6 addresses (e.g., ::ffff:127.0.0.1, ::ffff:0.0.0.0, ::ffff:192.168.1.10)
        // so dual-stack sockets are classified by their actual semantic address rather than raw IPv6 prefix.
        System.Net.IPAddress effective = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

        if (System.Net.IPAddress.IsLoopback(effective))
            return "Loopback";
        if (effective.Equals(System.Net.IPAddress.Any) || effective.Equals(System.Net.IPAddress.IPv6Any))
            return "Wildcard";
        if (effective.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && effective.IsIPv6LinkLocal)
            return "LinkLocal";
        if (effective.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] bytes = effective.GetAddressBytes();
            if (bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254)
                return "LinkLocal";
        }
        return "Lan";
    }
}
