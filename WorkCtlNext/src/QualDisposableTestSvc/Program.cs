using System.Runtime.InteropServices;
using System.Text.Json;

namespace QualDisposableTestSvc;

/// <summary>
/// Minimal, standalone, zero-privilege-side-effect disposable Windows service binary
/// exclusively for WorkCtl SC.4 operator-supervised qualification (GATE-04).
/// - Dedicated WIN32_OWN_PROCESS service named QualDisposableTestSvc.
/// - Zero network sockets, zero filesystem/registry mutations, zero child processes, zero drivers.
/// - Responds cleanly to SCM START, STOP, SHUTDOWN, and INTERROGATE via native Win32 SCM APIs.
/// - Does NOT self-install or modify SCM; operator installs/removes manually during supervised qualification.
/// </summary>
public static class Program
{
    public const string ServiceName = "QualDisposableTestSvc";

    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_STOPPED = 0x00000001;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;
    private const uint SERVICE_ACCEPT_STOP = 0x00000001;
    private const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_CONTROL_INTERROGATE = 0x00000004;
    private const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;
    private const uint NO_ERROR = 0;
    private const uint ERROR_CALL_NOT_IMPLEMENTED = 120;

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

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainCallback(uint dwNumServicesArgs, nint lpServiceArgVectors);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint HandlerExCallback(uint dwControl, uint dwEventType, nint lpEventData, nint lpContext);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_TABLE_ENTRYW
    {
        public nint lpServiceName;
        public nint lpServiceProc;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcherW(SERVICE_TABLE_ENTRYW[] lpServiceStartTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint RegisterServiceCtrlHandlerExW(string lpServiceName, HandlerExCallback lpHandlerProc, nint lpContext);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(nint hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    private static nint s_statusHandle = nint.Zero;
    private static readonly ManualResetEventSlim s_stopSignal = new(false);
    private static ServiceMainCallback? s_serviceMainDelegate;
    private static HandlerExCallback? s_handlerDelegate;

    public static int Main(string[] args)
    {
        if (args.Contains("--version", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("QualDisposableTestSvc 1.0.0-sc4-opgate (disposable qualification service)");
            return 0;
        }

        if (args.Contains("--self-check", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                serviceName = ServiceName,
                executableName = "QualDisposableTestSvc.exe",
                serviceType = "WIN32_OWN_PROCESS",
                controlsAccepted = new[] { "STOP", "SHUTDOWN", "INTERROGATE" },
                networkAccess = false,
                filesystemMutation = false,
                registryMutation = false,
                childProcesses = false,
                selfInstall = false,
                processPath = Environment.ProcessPath
            }));
            return 0;
        }

        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("QualDisposableTestSvc requires Windows SCM.");
            return 2;
        }

        s_serviceMainDelegate = ServiceMain;
        nint namePtr = Marshal.StringToHGlobalUni(ServiceName);
        try
        {
            var table = new SERVICE_TABLE_ENTRYW[]
            {
                new()
                {
                    lpServiceName = namePtr,
                    lpServiceProc = Marshal.GetFunctionPointerForDelegate(s_serviceMainDelegate)
                },
                new() { lpServiceName = nint.Zero, lpServiceProc = nint.Zero }
            };

            if (!StartServiceCtrlDispatcherW(table))
            {
                int err = Marshal.GetLastWin32Error();
                Console.Error.WriteLine($"StartServiceCtrlDispatcherW failed (Win32 error {err}). Run via Windows SCM or pass '--self-check'.");
                return 3;
            }
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
        }
    }

    private static void ServiceMain(uint dwNumServicesArgs, nint lpServiceArgVectors)
    {
        s_handlerDelegate = ControlHandler;
        s_statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, s_handlerDelegate, nint.Zero);
        if (s_statusHandle == nint.Zero)
            return;

        ReportStatus(SERVICE_START_PENDING, 0, 1, 2000);
        s_stopSignal.Reset();
        ReportStatus(SERVICE_RUNNING, SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN, 0, 0);

        s_stopSignal.Wait();

        ReportStatus(SERVICE_STOP_PENDING, 0, 1, 2000);
        ReportStatus(SERVICE_STOPPED, 0, 0, 0);
    }

    private static uint ControlHandler(uint dwControl, uint dwEventType, nint lpEventData, nint lpContext)
    {
        switch (dwControl)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                ReportStatus(SERVICE_STOP_PENDING, 0, 1, 2000);
                s_stopSignal.Set();
                return NO_ERROR;
            case SERVICE_CONTROL_INTERROGATE:
                return NO_ERROR;
            default:
                return ERROR_CALL_NOT_IMPLEMENTED;
        }
    }

    private static void ReportStatus(uint currentState, uint controlsAccepted, uint checkPoint, uint waitHint)
    {
        if (s_statusHandle == nint.Zero)
            return;
        var status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = currentState,
            dwControlsAccepted = controlsAccepted,
            dwWin32ExitCode = NO_ERROR,
            dwServiceSpecificExitCode = 0,
            dwCheckPoint = checkPoint,
            dwWaitHint = waitHint
        };
        SetServiceStatus(s_statusHandle, ref status);
    }
}