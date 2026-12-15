using System.IO;
using System.Windows;
using WorkCtlNext.TerminalEngine;

namespace WorkCtlTerminal;

public partial class App : Application
{
    public AppServices Services { get; private set; } = null!;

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
        WorkCtlNext.Core.SettingsLoadResult initialSettings = Services.SettingsStore.Load();
        Services.ConfigureLiveControlHost(
            OpenNewWindow,
            enabled: initialSettings.Settings.LiveControl.Enabled,
            allowMutations: initialSettings.Settings.LiveControl.AllowMutations);
        var win = new MainWindow(Services, profile, initialCwd, restoreSavedLayout: true);
        MainWindow = win;
        win.Show();
    }
}
