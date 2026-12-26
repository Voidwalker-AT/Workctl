using WorkCtlNext.Cli;
using WorkCtlNext.Core;
using WorkCtlNext.Terminal;

namespace WorkCtlNext;

public static class Program
{
    private static bool IsTuiLaunch(string[] args)
    {
        if (args.Length == 0)
            return true;

        if (string.Equals(args[0], "tui", StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (string a in args)
        {
            if (a is not ("--no-anim" or "--no-color" or "--ascii" or "--reduced-motion"))
                return false;
        }
        return true;
    }

    private static bool IsMonitorLaunch(string[] args)
    {
        if (args.Length == 0)
            return false;

        string first = args[0].Trim();
        return string.Equals(first, "monitor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(first, "top", StringComparison.OrdinalIgnoreCase)
            || string.Equals(first, "htop", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<int> Main(string[] args)
    {
        WorkctlPathsConfig config = WorkctlPathsConfig.FromEnvironment();
        var runner = new ProcessRunner();

        if (IsMonitorLaunch(args))
        {
            var monitorDispatcher = new CapabilityDispatcher(config, runner, policyMode: DispatcherPolicyMode.InteractivePhase2);
            var monitorBackend = new WindowsTerminalBackend();
            if (!monitorBackend.IsInteractiveTty)
            {
                Console.Error.WriteLine("WorkCtl interactive system monitor ('workctl monitor' / 'top' / 'htop') requires an interactive terminal (stdin/stdout cannot be redirected). Use 'workctl proc top --json' or 'workctl proc list --json' for non-interactive output.");
                return 2;
            }

            try
            {
                bool highContrast = args.Any(a => string.Equals(a, "--high-contrast", StringComparison.OrdinalIgnoreCase));
                bool asciiOnly = args.Any(a => string.Equals(a, "--ascii", StringComparison.OrdinalIgnoreCase));
                var monitor = new WorkCtlNext.Terminal.Monitor.SystemMonitorApp(
                    monitorDispatcher,
                    monitorBackend,
                    highContrast: highContrast,
                    asciiOnly: asciiOnly);
                return await monitor.RunAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Interactive monitor exited unexpectedly after terminal restoration: {ex.Message}");
                return 1;
            }
        }

        if (!IsTuiLaunch(args) && AgentCli.IsCliCommand(args))
        {
            var cliDispatcher = new CapabilityDispatcher(config, runner, policyMode: DispatcherPolicyMode.GuardedSystemControl);
            var cli = new AgentCli(cliDispatcher, Console.Out, Console.Error);
            using var cliCts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                try { cliCts.Cancel(); } catch { }
            };
            Console.CancelKeyPress += cancelHandler;
            try
            {
                return await cli.ExecuteAsync(args, cliCts.Token).ConfigureAwait(false);
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }
        }

        var dispatcher = new CapabilityDispatcher(config, runner, policyMode: DispatcherPolicyMode.InteractivePhase2);

        var backend = new WindowsTerminalBackend();
        if (!backend.IsInteractiveTty)
        {
            Console.Error.WriteLine("WorkCtl Next TUI requires an interactive terminal (stdin/stdout cannot be redirected). Use '--help' or '--json' CLI commands for agent/script invocation.");
            return 2;
        }

        try
        {
            TuiVisualOptions visualOpts = TuiVisualOptions.FromEnvironmentAndArgs(args);
            var app = new TuiApp(dispatcher, backend, visualOpts);
            return await app.RunAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"TUI exited unexpectedly after terminal cleanup: {ex.Message}");
            return 1;
        }
    }
}
