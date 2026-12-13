using System.Windows;
using WorkCtlNext.TerminalEngine;

namespace WorkCtlTerminal;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        TerminalShellProfile profile = TerminalShellProfile.PowerShell;
        string? initialCwd = null;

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
        }

        var win = new MainWindow(profile, initialCwd);
        MainWindow = win;
        win.Show();
    }
}
