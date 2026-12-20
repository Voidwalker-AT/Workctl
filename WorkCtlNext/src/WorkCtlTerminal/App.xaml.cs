using System.IO;
using System.Windows;
using System.Windows.Threading;
using WorkCtlNext.Core;
using WorkCtlNext.Observability;
using WorkCtlNext.TerminalEngine;

namespace WorkCtlTerminal;

public partial class App : Application
{
    public AppServices Services { get; private set; } = null!;

    private void AttachCrashDiagnostics()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogSanitizedUnhandledException("dispatcher", args.Exception, isTerminating: true);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogSanitizedUnhandledException("appdomain", ex, isTerminating: args.IsTerminating);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogSanitizedUnhandledException("task_scheduler", args.Exception, isTerminating: false);
        };
    }

    private void LogSanitizedUnhandledException(string source, Exception ex, bool isTerminating)
    {
        try
        {
            string exType = ex.GetType().FullName ?? ex.GetType().Name;
            string redactedMessage = DiagnosticsRedactor.Redact(ex.Message);
            string topFrame = DiagnosticsRedactor.Redact(
                (ex.StackTrace ?? string.Empty)
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault() ?? "(no stack frame)");

            Services?.TelemetryLogger.Emit(
                "WorkCtlTerminal",
                TelemetryCategory.EssentialDiagnostics,
                DiagnosticSeverity.Error,
                "app.unhandled_exception",
                isTerminating ? "terminating" : "observed",
                metadata: new Dictionary<string, string>
                {
                    ["source"] = source,
                    ["exception_type"] = exType,
                    ["message"] = redactedMessage.Length > 320 ? redactedMessage[..320] : redactedMessage,
                    ["top_frame"] = topFrame.Length > 260 ? topFrame[..260] : topFrame
                });
        }
        catch
        {
            // Never throw from crash diagnostic reporting.
        }
    }

    public MainWindow OpenNewWindow(TerminalShellProfile profile = TerminalShellProfile.PowerShell, string? initialCwd = null, bool restoreSavedLayout = false)
    {
        var win = new MainWindow(Services, profile, initialCwd, restoreSavedLayout);
        win.Show();
        return win;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Services?.Dispose();
        base.OnExit(e);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        TerminalShellProfile profile = TerminalShellProfile.PowerShell;
        string? initialCwd = null;

        if (!WorkCtlNext.Core.WorkCtlSettingsStore.TryParseSettingsPathArg(e.Args, out string? rawSettingsPath, out string? argError))
        {
            MessageBox.Show(argError ?? "Invalid --settings-path argument.", "WorkCtl Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
            return;
        }

        string? validatedSettingsPath = null;
        if (!string.IsNullOrWhiteSpace(rawSettingsPath))
        {
            if (!WorkCtlNext.Core.WorkCtlSettingsStore.TryValidateSettingsFilePath(rawSettingsPath, out string resolved, out string? pathError))
            {
                MessageBox.Show(pathError ?? "Invalid settings file path.", "WorkCtl Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(2);
                return;
            }
            validatedSettingsPath = resolved;
        }
        else
        {
            string? envSettingsPath = Environment.GetEnvironmentVariable(WorkCtlNext.Core.WorkCtlSettingsStore.SettingsPathEnvVar);
            if (!string.IsNullOrWhiteSpace(envSettingsPath) &&
                !WorkCtlNext.Core.WorkCtlSettingsStore.TryValidateSettingsFilePath(envSettingsPath, out _, out string? envPathError))
            {
                MessageBox.Show(envPathError ?? "Invalid WORKCTL_SETTINGS_PATH environment variable.", "WorkCtl Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(2);
                return;
            }
        }

        for (int i = 0; i < e.Args.Length; i++)
        {
            string arg = e.Args[i];
            if ((arg.Equals("--shell", StringComparison.OrdinalIgnoreCase) || arg.Equals("-s", StringComparison.OrdinalIgnoreCase)) && i + 1 < e.Args.Length)
            {
                string val = e.Args[++i];
                if (val.Equals("cmd", StringComparison.OrdinalIgnoreCase))
                    profile = TerminalShellProfile.Cmd;
                else
                    profile = TerminalShellProfile.PowerShell;
            }
            else if ((arg.Equals("--cwd", StringComparison.OrdinalIgnoreCase) || arg.Equals("-d", StringComparison.OrdinalIgnoreCase)) && i + 1 < e.Args.Length)
            {
                initialCwd = e.Args[++i];
            }
            else if (arg.Equals("--settings-path", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
            {
                // Already parsed and validated via WorkCtlSettingsStore.TryParseSettingsPathArg without mutating process env
                i++;
            }
        }

        Services = new AppServices(validatedSettingsPath);
        AttachCrashDiagnostics();
        WorkCtlNext.Core.SettingsLoadResult initialSettings = Services.SettingsStore.Load();
        bool needReadOnlyIpc = initialSettings.Settings.LiveControl.Enabled
            || initialSettings.Settings.Intelligence.EnableNativePowerShellCompletion
            || initialSettings.Settings.Intelligence.EnableNativePowerShellPredictor;
        Services.ConfigureLiveControlHost(
            OpenNewWindow,
            enabled: needReadOnlyIpc,
            allowMutations: initialSettings.Settings.LiveControl.Enabled && initialSettings.Settings.LiveControl.AllowMutations);
        var win = new MainWindow(Services, profile, initialCwd, restoreSavedLayout: true);
        MainWindow = win;
        win.Show();
    }
}
