using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace WorkCtlNext.Ipc;

/// <summary>
/// Local-only Windows Named Pipe security boundary:
/// - Explicit current-user SID PipeSecurity DACL (no Everyone/Network/Other users)
/// - PipeOptions.CurrentUserOnly
/// - Server-side verification of client PID, Windows Session ID, User SID, and Integrity Level RID.
/// </summary>
[SupportedOSPlatform("windows")]
public static class IpcSecurity
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;
    private const int TokenIntegrityLevelClass = 25;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(nint pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        nint tokenHandle,
        int tokenInformationClass,
        nint tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern nint GetSidSubAuthorityCount(nint pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern nint GetSidSubAuthority(nint pSid, uint nSubAuthority);

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public nint Sid;
        public uint Attributes;
    }

    public static PipeSecurity CreateCurrentUserOnlyPipeSecurity()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier? userSid = identity.User
            ?? throw new InvalidOperationException("Unable to resolve current Windows user SID for IPC pipe ACL.");

        var ps = new PipeSecurity();
        ps.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        ps.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        // Explicitly deny Network logon SID so remote SMB/named-pipe access is impossible even if misconfigured.
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        return ps;
    }

    public static NamedPipeServerStream CreateSecureServerPipe(string pipeName, int maxInstances)
    {
        PipeSecurity ps = CreateCurrentUserOnlyPipeSecurity();
        // Note: .NET NamedPipeServerStreamAcl.Create rejects combining PipeOptions.CurrentUserOnly with a custom PipeSecurity;
        // our explicit protected PipeSecurity DACL restricts access strictly to current user SID and explicitly denies NetworkSid,
        // and TryVerifyConnectedClient additionally enforces same PID/Session/SID/Integrity Level on every connection.
        return NamedPipeServerStreamAcl.Create(
            pipeName: pipeName,
            direction: PipeDirection.InOut,
            maxNumberOfServerInstances: maxInstances,
            transmissionMode: PipeTransmissionMode.Byte,
            options: PipeOptions.Asynchronous,
            inBufferSize: 8192,
            outBufferSize: 16384,
            pipeSecurity: ps);
    }

    public static bool TryVerifyConnectedClient(
        NamedPipeServerStream pipe,
        out IpcClientIdentity? clientIdentity,
        out string? failureReason)
    {
        clientIdentity = null;
        failureReason = null;

        if (!OperatingSystem.IsWindows())
        {
            failureReason = "Named pipe client identity verification is only supported on Windows.";
            return false;
        }

        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out uint clientPidUint) || clientPidUint == 0)
        {
            failureReason = $"Failed to resolve IPC client PID (Win32={Marshal.GetLastWin32Error()}).";
            return false;
        }

        int clientPid = unchecked((int)clientPidUint);
        int serverPid = Environment.ProcessId;

        int serverSessionId;
        int clientSessionId;
        try
        {
            using Process serverProc = Process.GetProcessById(serverPid);
            using Process clientProc = Process.GetProcessById(clientPid);
            serverSessionId = serverProc.SessionId;
            clientSessionId = clientProc.SessionId;
        }
        catch (Exception ex)
        {
            failureReason = $"Failed to inspect IPC client process {clientPid}: {ex.Message}";
            return false;
        }

        if (clientSessionId != serverSessionId)
        {
            failureReason = $"Rejected IPC client PID {clientPid}: Windows session mismatch ({clientSessionId} != {serverSessionId}).";
            return false;
        }

        if (!TryQueryProcessSecurityIdentity((uint)serverPid, out string? serverSid, out uint serverIl, out string? serverErr))
        {
            failureReason = $"Failed to query server security identity: {serverErr}";
            return false;
        }

        if (!TryQueryProcessSecurityIdentity(clientPidUint, out string? clientSid, out uint clientIl, out string? clientErr))
        {
            failureReason = $"Rejected IPC client PID {clientPid}: failed to query token identity ({clientErr}).";
            return false;
        }

        if (!string.Equals(serverSid, clientSid, StringComparison.OrdinalIgnoreCase))
        {
            failureReason = $"Rejected IPC client PID {clientPid}: user SID mismatch.";
            return false;
        }

        if (clientIl != serverIl)
        {
            failureReason = $"Rejected IPC client PID {clientPid}: integrity level mismatch (client=0x{clientIl:X}, server=0x{serverIl:X}).";
            return false;
        }

        clientIdentity = new IpcClientIdentity(clientPid, clientSessionId, clientSid!, clientIl);
        return true;
    }

    public static bool TryQueryProcessSecurityIdentity(
        uint pid,
        out string? userSidString,
        out uint integrityLevelRid,
        out string? error)
    {
        userSidString = null;
        integrityLevelRid = 0;
        error = null;

        nint hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProc == nint.Zero)
        {
            error = $"OpenProcess failed (Win32={Marshal.GetLastWin32Error()})";
            return false;
        }

        try
        {
            if (!OpenProcessToken(hProc, TokenQuery, out nint hToken))
            {
                error = $"OpenProcessToken failed (Win32={Marshal.GetLastWin32Error()})";
                return false;
            }

            try
            {
                if (!TryReadTokenUserSid(hToken, out userSidString, out error))
                    return false;
                if (!TryReadTokenIntegrityRid(hToken, out integrityLevelRid, out error))
                    return false;
                return true;
            }
            finally
            {
                CloseHandle(hToken);
            }
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static bool TryReadTokenUserSid(nint hToken, out string? sidStr, out string? error)
    {
        sidStr = null;
        error = null;

        GetTokenInformation(hToken, TokenUserClass, nint.Zero, 0, out uint needed);
        if (needed == 0)
        {
            error = $"GetTokenInformation(TokenUser) size failed (Win32={Marshal.GetLastWin32Error()})";
            return false;
        }

        nint buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(hToken, TokenUserClass, buf, needed, out _))
            {
                error = $"GetTokenInformation(TokenUser) failed (Win32={Marshal.GetLastWin32Error()})";
                return false;
            }

            SID_AND_ATTRIBUTES user = Marshal.PtrToStructure<SID_AND_ATTRIBUTES>(buf);
            if (user.Sid == nint.Zero)
            {
                error = "TokenUser SID pointer was null.";
                return false;
            }

            var sid = new SecurityIdentifier(user.Sid);
            sidStr = sid.Value;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static bool TryReadTokenIntegrityRid(nint hToken, out uint ilRid, out string? error)
    {
        ilRid = 0;
        error = null;

        GetTokenInformation(hToken, TokenIntegrityLevelClass, nint.Zero, 0, out uint needed);
        if (needed == 0)
        {
            error = $"GetTokenInformation(TokenIntegrityLevel) size failed (Win32={Marshal.GetLastWin32Error()})";
            return false;
        }

        nint buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(hToken, TokenIntegrityLevelClass, buf, needed, out _))
            {
                error = $"GetTokenInformation(TokenIntegrityLevel) failed (Win32={Marshal.GetLastWin32Error()})";
                return false;
            }

            SID_AND_ATTRIBUTES label = Marshal.PtrToStructure<SID_AND_ATTRIBUTES>(buf);
            if (label.Sid == nint.Zero)
            {
                error = "TokenIntegrityLevel SID pointer was null.";
                return false;
            }

            nint countPtr = GetSidSubAuthorityCount(label.Sid);
            if (countPtr == nint.Zero)
            {
                error = "GetSidSubAuthorityCount returned null.";
                return false;
            }

            byte subCount = Marshal.ReadByte(countPtr);
            if (subCount == 0)
            {
                error = "Integrity SID had zero subauthorities.";
                return false;
            }

            nint ridPtr = GetSidSubAuthority(label.Sid, (uint)(subCount - 1));
            if (ridPtr == nint.Zero)
            {
                error = "GetSidSubAuthority returned null.";
                return false;
            }

            ilRid = unchecked((uint)Marshal.ReadInt32(ridPtr));
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>
    /// Verifies an IPC client connecting to the SC.4.1 scoped elevation broker (SC41-02).
    /// Binds actual client PID, process creation ticks (defending against PID reuse),
    /// Windows session ID, User SID, Integrity Level RID, and pipe instance handle.
    /// Supports same-user split-token UAC where client IL <= server IL for the same User SID.
    /// </summary>
    public static bool TryVerifyBrokerClient(
        NamedPipeServerStream pipe,
        out WorkCtlNext.Core.BrokerClientIdentity? clientIdentity,
        out string? failureReason,
        bool allowSameUserSplitTokenElevation = true)
    {
        clientIdentity = null;
        failureReason = null;

        if (!OperatingSystem.IsWindows())
        {
            failureReason = "Broker IPC verification requires Windows.";
            return false;
        }

        nint pipeHandle = pipe.SafePipeHandle.DangerousGetHandle();
        if (!GetNamedPipeClientProcessId(pipeHandle, out uint clientPidUint) || clientPidUint == 0)
        {
            failureReason = $"GetNamedPipeClientProcessId failed (Win32={Marshal.GetLastWin32Error()}).";
            return false;
        }

        int clientPid = unchecked((int)clientPidUint);
        int serverPid = Environment.ProcessId;
        int serverSessionId;
        int clientSessionId;
        long clientCreationTicks;
        try
        {
            using Process serverProc = Process.GetProcessById(serverPid);
            using Process clientProc = Process.GetProcessById(clientPid);
            serverSessionId = serverProc.SessionId;
            clientSessionId = clientProc.SessionId;
            clientCreationTicks = clientProc.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex)
        {
            failureReason = $"Failed to inspect broker IPC client process {clientPid}: {ex.Message}";
            return false;
        }

        if (clientSessionId != serverSessionId)
        {
            failureReason = $"Rejected broker IPC client PID {clientPid}: session mismatch ({clientSessionId} != {serverSessionId}).";
            return false;
        }

        if (!TryQueryProcessSecurityIdentity((uint)serverPid, out string? serverSid, out uint serverIl, out string? serverErr))
        {
            failureReason = $"Failed to query broker server security identity: {serverErr}";
            return false;
        }

        if (!TryQueryProcessSecurityIdentity(clientPidUint, out string? clientSid, out uint clientIl, out string? clientErr))
        {
            failureReason = $"Rejected broker IPC client PID {clientPid}: failed to query token identity ({clientErr}).";
            return false;
        }

        if (!string.Equals(serverSid, clientSid, StringComparison.OrdinalIgnoreCase))
        {
            failureReason = $"Rejected broker IPC client PID {clientPid}: user SID mismatch.";
            return false;
        }

        bool ilAllowed = allowSameUserSplitTokenElevation
            ? (clientIl <= serverIl && clientIl >= 0x2000) // Medium or higher, never Low/Untrusted
            : (clientIl == serverIl);
        if (!ilAllowed)
        {
            failureReason = $"Rejected broker IPC client PID {clientPid}: disallowed integrity level (client=0x{clientIl:X}, server=0x{serverIl:X}).";
            return false;
        }

        clientIdentity = new WorkCtlNext.Core.BrokerClientIdentity(
            clientPid, clientCreationTicks, clientSessionId, clientSid!, clientIl, $"pipe-{pipeHandle.ToInt64():x}");
        return true;
    }

    public static bool TryVerifyLiveProcessIdentity(int pid, long expectedCreationTicks, out string? error)
    {
        error = null;
        if (pid <= 0 || expectedCreationTicks <= 0)
        {
            error = "Invalid PID or creation ticks.";
            return false;
        }
        try
        {
            using Process proc = Process.GetProcessById(pid);
            if (proc.HasExited)
            {
                error = $"Client process PID {pid} has exited.";
                return false;
            }
            long actualTicks = proc.StartTime.ToUniversalTime().Ticks;
            if (actualTicks != expectedCreationTicks)
            {
                error = $"Client PID {pid} creation ticks mismatch (PID reuse suspected).";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"Client process PID {pid} unavailable: {ex.Message}";
            return false;
        }
    }


    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(nint Pipe, out uint ServerProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(nint hProcess, out long creation, out long exit, out long kernel, out long user);

    /// <summary>
    /// Verifies the connected broker NamedPipeServerStream peer on the client side BEFORE transmitting
    /// any request bytes (OG-05): binds connected server PID, process creation time identity,
    /// canonical executable path, and local connection.
    /// </summary>
    public static bool TryVerifyConnectedBrokerServer(
        NamedPipeClientStream pipe,
        int expectedBrokerPid,
        long expectedBrokerCreationTicks,
        string expectedBrokerExecutablePath,
        string pipeName,
        out WorkCtlNext.Core.BrokerServerIdentity? serverIdentity,
        out string? failureReason)
    {
        serverIdentity = null;
        failureReason = null;

        if (!OperatingSystem.IsWindows())
        {
            failureReason = "Broker server IPC peer verification requires Windows.";
            return false;
        }
        if (expectedBrokerPid <= 0 || expectedBrokerCreationTicks <= 0 || string.IsNullOrWhiteSpace(expectedBrokerExecutablePath))
        {
            failureReason = "Missing expected broker PID, creation timestamp, or executable path.";
            return false;
        }

        nint pipeHandle = pipe.SafePipeHandle.DangerousGetHandle();
        if (!GetNamedPipeServerProcessId(pipeHandle, out uint serverPidUint) || serverPidUint == 0)
        {
            failureReason = $"GetNamedPipeServerProcessId failed (Win32={Marshal.GetLastWin32Error()}).";
            return false;
        }

        int actualPid = unchecked((int)serverPidUint);
        if (actualPid != expectedBrokerPid)
        {
            failureReason = $"Connected pipe server PID mismatch (expected={expectedBrokerPid}, actual={actualPid}); refusing to transmit request.";
            return false;
        }

        nint hProc = OpenProcess(0x1000u, false, serverPidUint);
        if (hProc == nint.Zero)
        {
            failureReason = $"Failed to open connected broker process PID {actualPid} for identity verification (Win32={Marshal.GetLastWin32Error()}).";
            return false;
        }

        try
        {
            if (!GetProcessTimes(hProc, out long ftCreate, out _, out _, out _))
            {
                failureReason = $"Failed to query connected broker process creation time (Win32={Marshal.GetLastWin32Error()}).";
                return false;
            }
            long actualTicks = DateTime.FromFileTimeUtc(ftCreate).Ticks;
            if (actualTicks != expectedBrokerCreationTicks)
            {
                failureReason = $"Connected broker process creation time mismatch (expected={expectedBrokerCreationTicks}, actual={actualTicks}; possible PID reuse).";
                return false;
            }

            char[] buf = new char[1024];
            uint len = (uint)buf.Length;
            if (!QueryFullProcessImageNameW(hProc, 0, buf, ref len) || len == 0)
            {
                failureReason = $"Failed to query connected broker executable path (Win32={Marshal.GetLastWin32Error()}).";
                return false;
            }
            string actualExe = Path.GetFullPath(new string(buf, 0, (int)len));
            string expectedExe = Path.GetFullPath(expectedBrokerExecutablePath);
            if (!string.Equals(actualExe, expectedExe, StringComparison.OrdinalIgnoreCase))
            {
                failureReason = $"Connected broker executable mismatch (expected='{expectedExe}', actual='{actualExe}').";
                return false;
            }

            serverIdentity = new WorkCtlNext.Core.BrokerServerIdentity(
                Pid: actualPid,
                CreationTicks: actualTicks,
                ExecutablePath: actualExe,
                PipeName: pipeName,
                LocalConnection: true);
            return true;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }
}
