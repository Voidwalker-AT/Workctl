using System.Globalization;
using System.Text.Json;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Cli;

/// <summary>
/// Deterministic, zero-ANSI, low-token JSON command surface for AI agents.
/// Shares CapabilityDispatcher directly with the Human TUI.
/// </summary>
public sealed class AgentCli
{
    private readonly CapabilityDispatcher _dispatcher;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;

    public AgentCli(CapabilityDispatcher dispatcher, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
    }

    public static bool IsCliCommand(string[] args)
    {
        if (args.Length == 0)
            return false;

        string first = args[0];
        return !string.Equals(first, "tui", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(first, "monitor", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(first, "top", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(first, "htop", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
            return 2;

        string cmd = args[0].Trim();
        if (cmd is "--help" or "-h" or "help")
        {
            _stdout.WriteLine(BuildHelpText());
            return 0;
        }

        if (cmd is "--version" or "-V" or "version")
        {
            return EmitVersion(args[1..]);
        }

        if (LiveIpcCliRouter.TryMatchLiveCommand(args, out string ipcCommand, out Dictionary<string, string> ipcArgs, out string[] ipcFlags))
        {
            return await LiveIpcCliRouter.ExecuteLiveAsync(ipcCommand, ipcArgs, ipcFlags, _stdout, _stderr, cancellationToken).ConfigureAwait(false);
        }

        string[] flagArgs = args[1..];
        string lowerCmd = cmd.ToLowerInvariant();
        if (lowerCmd is "tasks" or "processes" && flagArgs.Length > 0 && string.Equals(flagArgs[0], "inspect", StringComparison.OrdinalIgnoreCase))
        {
            lowerCmd = "tasks inspect";
            flagArgs = flagArgs[1..];
        }
        else if (lowerCmd is "project" or "projects" && flagArgs.Length > 0 &&
                 (string.Equals(flagArgs[0], "list", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(flagArgs[0], "inspect", StringComparison.OrdinalIgnoreCase)))
        {
            lowerCmd = $"project {flagArgs[0].ToLowerInvariant()}";
            flagArgs = flagArgs[1..];
        }
        else if (lowerCmd is "sys" or "proc" or "port" or "disk" or "gpu" or "thermal" or "power" or "svc" or "net" or "elevate" or "hardware" && flagArgs.Length > 0 && !flagArgs[0].StartsWith('-'))
        {
            lowerCmd = $"{lowerCmd} {flagArgs[0].ToLowerInvariant()}";
            flagArgs = flagArgs[1..];
            if (lowerCmd == "power mode" && flagArgs.Length > 0 &&
                (string.Equals(flagArgs[0], "list", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(flagArgs[0], "inspect", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(flagArgs[0], "preview", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(flagArgs[0], "qualify", StringComparison.OrdinalIgnoreCase)))
            {
                lowerCmd = $"power mode {flagArgs[0].ToLowerInvariant()}";
                flagArgs = flagArgs[1..];
            }
        }

        string capabilityId = TryResolveSystemControlCapabilityId(lowerCmd) ?? (lowerCmd switch
        {
            "capabilities" => "workctl.capabilities",
            "context" => "workctl.context",
            "projects" or "project list" => "wsctl.projects",
            "project inspect" or "project-inspect" => "wsctl.project.inspect",
            "runtimes" => "ulvo.runtimes",
            "health" => "workctl.health",
            "suggest" => "workctl.suggest",
            "ls" or "dir" => "fs.list",
            "stat" or "inspect-file" => "fs.inspect",
            "preview" => "fs.preview",
            "resolve" => "fs.resolve",
            "tasks" or "processes" => "windows.processes",
            "tasks inspect" => "tasks.inspect",
            "storage" => "windows.storage",
            "network" => "windows.network",
            "git" => "git.status",
            "packages" or "pkg" => "packages.list",
            "utavo" => "utavo.status",
            "guide" => "workctl.guide",
            "assist-context" or "assist" => "workctl.assist.context",
            "workspace-context" or "ws-context" => "workspace.context",
            "complete" => "workctl.complete",
            "knowledge" => "workctl.knowledge",
            "rm" or "delete" or "del" => "fs.delete",
            "mv" or "move" => "fs.move",
            "cp" or "copy" => "fs.copy",
            "mkdir" => "fs.mkdir",
            "rename" => "fs.rename",
            "kill" or "terminate" or "end-task" => "tasks.terminate",
            "pwsh" or "pwsh.exe" or "ps1" or "psh" or "powershell" or "powershell.exe" or "cmd" or "cmd.exe" or "fg" or "run" => "shell.exec",
            _ => string.Empty
        });

        if (string.IsNullOrEmpty(capabilityId))
        {
            return EmitError(2, cmd, "UNKNOWN_COMMAND", $"Unknown CLI command '{cmd}'. Run '--help' for supported commands.", pretty: false, verbose: false);
        }

        if (capabilityId is "fs.delete" or "fs.move" or "fs.copy" or "fs.mkdir" or "fs.rename" or "tasks.terminate" or "shell.exec")
        {
            return EmitError(2, capabilityId, "POLICY_BLOCKED", $"Command '{cmd}' ({capabilityId}) is mutating or shell execution and is blocked on Agent CLI (read-only surface).", pretty: false, verbose: false);
        }

        if (!TryParseFlags(flagArgs, capabilityId, out ParsedFlags? flags, out string? flagErr))
        {
            return EmitError(2, capabilityId, "INVALID_ARGUMENTS", flagErr!, pretty: false, verbose: false);
        }

        var req = new CapabilityInvocationRequest(
            CapabilityId: capabilityId,
            ProjectId: flags!.ProjectId,
            Category: flags.Category,
            Tag: flags.Tag,
            Query: flags.Query,
            Detailed: flags.Detailed,
            IncludeEnvStatus: flags.IncludeEnvStatus,
            IncludeProjects: flags.IncludeProjects,
            Limit: flags.Limit,
            TargetPath: flags.TargetPath,
            WorkingDirectory: flags.WorkingDirectory ?? Environment.CurrentDirectory,
            Caller: CallerSurface.AgentCli,
            Pid: flags.Pid,
            Compact: flags.Compact,
            CursorPosition: flags.CursorPosition,
            ShellName: flags.ShellName,
            Confirmed: flags.Confirmed,
            ForceTerminate: flags.Force,
            Port: flags.Port,
            Protocol: flags.Protocol,
            StateFilter: flags.StateFilter,
            IntervalMs: flags.IntervalMs,
            DryRun: flags.DryRun,
            ExpectedCreationTimeUtcTicks: flags.ExpectedCreationTicks,
            PriorityLevel: flags.PriorityLevel,
            AddressFamily: flags.AddressFamily,
            LocalAddress: flags.LocalAddress,
            ApprovalId: flags.ApprovalId,
            ApprovalToken: flags.ApprovalToken,
            ExpectedCurrentPriority: flags.ExpectedCurrentPriority,
            QualifyDisposableService: flags.QualifyDisposableService,
            PowerScope: flags.PowerScope,
            Rehearsal: flags.Rehearsal,
            SilentYesFlag: flags.SilentYesFlag,
            AdmitLiveAcQualification: flags.AdmitLiveAcQualification);

        DispatchOutcome outcome = await _dispatcher.DispatchAsync(req, cancellationToken).ConfigureAwait(false);
        if (flags.ExplicitJson || flags.Pretty)
        {
            JsonSerializerOptions jsonOpts = flags.Pretty ? JsonDefaults.Readable : JsonDefaults.Compact;
            string serialized = JsonSerializer.Serialize(outcome.Envelope, jsonOpts);
            _stdout.WriteLine(serialized);
        }
        else
        {
            _stdout.WriteLine(FormatHumanReadable(outcome));
        }

        if (!outcome.Envelope.Ok && outcome.Envelope.Error is not null)
        {
            _stderr.WriteLine($"[{outcome.Envelope.Error.Provider}] {outcome.Envelope.Error.Code}: {outcome.Envelope.Error.Message}");
        }

        return outcome.ExitCode;
    }

    private int EmitError(int exitCode, string cap, string code, string msg, bool pretty, bool verbose)
    {
        var env = new CapabilityEnvelope<object?>(
            SchemaVersion: 1,
            Ok: false,
            Capability: cap,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Freshness: "live",
            DurationMs: 0,
            Data: null,
            Error: new ErrorDetail(code, msg, "core"));

        _stdout.WriteLine(JsonSerializer.Serialize(env, pretty ? JsonDefaults.Readable : JsonDefaults.Compact));
        _stderr.WriteLine($"{code}: {msg}");
        return exitCode;
    }

    private static bool TryParseFlags(string[] rest, string capabilityId, out ParsedFlags? parsed, out string? error)
    {
        parsed = null;
        error = null;

        string? projectId = null;
        string? category = null;
        string? tag = null;
        string? query = null;
        string? targetPath = null;
        string? workingDir = null;
        bool detailed = false;
        bool compact = false;
        bool pretty = false;
        bool verbose = false;
        bool includeEnvStatus = false;
        bool includeProjects = false;
        int? limit = null;
        int? pid = null;
        int? cursorPosition = null;
        string? shellName = null;
        int? port = null;
        string? protocol = null;
        string? stateFilter = null;
        int? intervalMs = null;
        bool explicitJson = false;
        bool confirmed = false;
        bool dryRun = false;
        bool force = false;
        long? expectedCreationTicks = null;
        string? priorityLevel = null;
        string? addressFamily = null;
        string? localAddress = null;
        string? approvalId = null;
        string? approvalToken = null;
        string? expectedCurrentPriority = null;
        bool qualifyDisposableService = false;
        string? powerScope = null;
        var explicitScopes = new List<string>();
        bool rehearsal = false;
        bool silentYesFlag = false;
        bool admitLiveAcQualification = false;

        for (int i = 0; i < rest.Length; i++)
        {
            string arg = rest[i];
            switch (arg)
            {
                case "--json":
                    explicitJson = true;
                    break;
                case "--confirm":
                case "--execute":
                    confirmed = true;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--qualify-disposable-service":
                    qualifyDisposableService = true;
                    break;
                case "--ac":
                    explicitScopes.Add("ac");
                    powerScope = "ac";
                    break;
                case "--dc":
                    explicitScopes.Add("dc");
                    powerScope = "dc";
                    break;
                case "--both":
                    explicitScopes.Add("both");
                    powerScope = "both";
                    break;
                case "--scope":
                    if (i + 1 >= rest.Length || rest[i + 1].StartsWith('-')) { error = "Option '--scope' requires a value (ac, dc, or both)."; return false; }
                    string scVal = rest[++i].Trim();
                    explicitScopes.Add(scVal.ToLowerInvariant());
                    powerScope = scVal;
                    break;
                case "--rehearsal":
                    rehearsal = true;
                    break;
                case "--admit-live-ac-qualification":
                    admitLiveAcQualification = true;
                    break;
                case "--yes":
                case "-y":
                    silentYesFlag = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--expected-creation-ticks":
                    if (i + 1 >= rest.Length || !long.TryParse(rest[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedTicks) || parsedTicks <= 0)
                    {
                        error = "'--expected-creation-ticks' requires a positive 64-bit integer.";
                        return false;
                    }
                    expectedCreationTicks = parsedTicks;
                    break;
                case "--family":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--family'."; return false; }
                    addressFamily = rest[++i];
                    if (!addressFamily.Equals("ipv4", StringComparison.OrdinalIgnoreCase) && !addressFamily.Equals("ipv6", StringComparison.OrdinalIgnoreCase))
                    {
                        error = "'--family' must be 'ipv4' or 'ipv6'.";
                        return false;
                    }
                    break;
                case "--address":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--address'."; return false; }
                    localAddress = rest[++i];
                    break;
                case "--approval-id":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--approval-id'."; return false; }
                    approvalId = rest[++i];
                    break;
                case "--approval-token":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--approval-token'."; return false; }
                    approvalToken = rest[++i];
                    break;
                case "--expected-current-priority":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--expected-current-priority'."; return false; }
                    expectedCurrentPriority = rest[++i];
                    break;
                case "--compact":
                    compact = true;
                    break;
                case "--pretty":
                    pretty = true;
                    break;
                case "--detailed":
                    detailed = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                case "--include-env-status":
                    includeEnvStatus = true;
                    break;
                case "--include-projects":
                    includeProjects = true;
                    break;
                case "--project":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--project'."; return false; }
                    projectId = rest[++i];
                    break;
                case "--category":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--category'."; return false; }
                    category = rest[++i];
                    break;
                case "--tag":
                case "--sort":
                    if (i + 1 >= rest.Length) { error = $"Missing value for '{arg}'."; return false; }
                    tag = rest[++i];
                    break;
                case "--query":
                case "--filter":
                    if (i + 1 >= rest.Length) { error = $"Missing value for '{arg}'."; return false; }
                    query = rest[++i];
                    break;
                case "--path":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--path'."; return false; }
                    targetPath = rest[++i];
                    break;
                case "--cwd":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--cwd'."; return false; }
                    workingDir = rest[++i];
                    break;
                case "--pid":
                    if (i + 1 >= rest.Length || !int.TryParse(rest[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPid) || parsedPid <= 0)
                    {
                        error = "'--pid' requires a positive integer.";
                        return false;
                    }
                    pid = parsedPid;
                    break;
                case "--limit":
                    if (i + 1 >= rest.Length || !int.TryParse(rest[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLim) || parsedLim <= 0)
                    {
                        error = "'--limit' requires a positive integer.";
                        return false;
                    }
                    limit = parsedLim;
                    break;
                case "--cursor":
                    if (i + 1 >= rest.Length || !int.TryParse(rest[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCursor) || parsedCursor < 0)
                    {
                        error = "'--cursor' requires a non-negative integer.";
                        return false;
                    }
                    cursorPosition = parsedCursor;
                    break;
                case "--shell":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--shell'."; return false; }
                    shellName = rest[++i];
                    break;
                case "--port":
                    if (i + 1 >= rest.Length || !int.TryParse(rest[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort) || parsedPort < 1 || parsedPort > 65535)
                    {
                        error = "'--port' requires an integer between 1 and 65535.";
                        return false;
                    }
                    port = parsedPort;
                    break;
                case "--protocol":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--protocol'."; return false; }
                    protocol = rest[++i];
                    if (!protocol.Equals("tcp", StringComparison.OrdinalIgnoreCase) && !protocol.Equals("udp", StringComparison.OrdinalIgnoreCase))
                    {
                        error = "'--protocol' must be 'tcp' or 'udp'.";
                        return false;
                    }
                    break;
                case "--state":
                    if (i + 1 >= rest.Length) { error = "Missing value for '--state'."; return false; }
                    stateFilter = rest[++i];
                    break;
                case "--interval-ms":
                    if (i + 1 >= rest.Length || !int.TryParse(rest[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedInt) || parsedInt < 100 || parsedInt > 2000)
                    {
                        error = "'--interval-ms' requires an integer between 100 and 2000.";
                        return false;
                    }
                    intervalMs = parsedInt;
                    break;
                default:
                    if (!arg.StartsWith('-') && capabilityId == "wsctl.project.inspect" && projectId is null)
                    {
                        projectId = arg;
                        break;
                    }
                    if (!arg.StartsWith('-') && capabilityId is "fs.list" or "fs.inspect" or "fs.preview" or "fs.resolve" or "git.status" && targetPath is null)
                    {
                        targetPath = arg;
                        break;
                    }
                    if (!arg.StartsWith('-') && capabilityId is "tasks.inspect" or "proc.inspect" or "proc.stop" or "proc.kill" or "proc.priority" && pid is null)
                    {
                        if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int posPid) || posPid <= 0)
                        {
                            error = $"Invalid PID '{arg}'. Expected a positive integer.";
                            return false;
                        }
                        pid = posPid;
                        break;
                    }
                    if (!arg.StartsWith('-') && capabilityId == "proc.priority" && pid is not null && priorityLevel is null)
                    {
                        priorityLevel = arg;
                        break;
                    }
                    if (!arg.StartsWith('-') && capabilityId is "port.who" or "port.free" && port is null)
                    {
                        if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int posPort) || posPort < 1 || posPort > 65535)
                        {
                            error = $"Invalid port '{arg}'. Expected an integer between 1 and 65535.";
                            return false;
                        }
                        port = posPort;
                        break;
                    }
                    if (!arg.StartsWith('-') && capabilityId == "disk.usage" && targetPath is null)
                    {
                        targetPath = arg;
                        break;
                    }
                    if (!arg.StartsWith('-') && capabilityId is "workctl.guide" or "packages.list" or "workctl.knowledge" or "workctl.complete" or "svc.inspect" or "svc.dependencies" or "svc.start" or "svc.stop" or "svc.restart" or "power.inspect" or "power.mode.inspect" or "power.mode.preview" or "power.mode.qualify" && query is null)
                    {
                        query = arg;
                        break;
                    }
                    error = $"Unknown option '{arg}' for '{capabilityId}'.";
                    return false;
            }
        }

        if (!ValidateSystemControlFlags(capabilityId, rest, out string? flagErr))
        {
            error = flagErr;
            return false;
        }

        if (qualifyDisposableService && (!confirmed || dryRun))
        {
            error = "'--qualify-disposable-service' requires explicit '--execute' and cannot be combined with '--dry-run'.";
            return false;
        }

        if (explicitScopes.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
        {
            error = $"CONFLICTING_POWER_SCOPES: Conflicting power scope flags provided ({string.Join(", ", explicitScopes.Distinct(StringComparer.OrdinalIgnoreCase))}). Specify at most one scope (--ac, --dc, or --both).";
            return false;
        }
        if (powerScope is not null && !WorkCtlNext.Providers.PowerModeOperatorWorkflow.TryParseScope(powerScope, out _, out string? scopeErr))
        {
            error = $"INVALID_POWER_SCOPE: {scopeErr}";
            return false;
        }

        parsed = new ParsedFlags(projectId, category, tag, query, targetPath, workingDir, detailed, compact, pretty, verbose, includeEnvStatus, includeProjects, limit, pid, cursorPosition, shellName, port, protocol, stateFilter, intervalMs, explicitJson, confirmed, dryRun, force, expectedCreationTicks, priorityLevel, addressFamily, localAddress, approvalId, approvalToken, expectedCurrentPriority, qualifyDisposableService, powerScope, rehearsal, silentYesFlag, admitLiveAcQualification);
        return true;
    }

    /// <summary>
    /// Canonical single source of truth mapping system-control CLI verbs to capability IDs.
    /// Shared by AgentCli and MonitorCommandParser to prevent command-grammar divergence.
    /// </summary>
    internal static string? TryResolveSystemControlCapabilityId(string lowerCmd) => lowerCmd switch
    {
        "sys summary" => "sys.summary",
        "sys health" => "sys.health",
        "sys hardware" => "sys.hardware",
        "sys security" => "sys.security",
        "proc list" => "proc.list",
        "proc inspect" => "proc.inspect",
        "proc tree" => "proc.tree",
        "proc top" => "proc.top",
        "proc stop" => "proc.stop",
        "proc kill" => "proc.kill",
        "proc priority" => "proc.priority",
        "port list" => "port.list",
        "port who" => "port.who",
        "port free" => "port.free",
        "disk list" => "disk.list",
        "disk usage" => "disk.usage",
        "gpu status" => "gpu.status",
        "gpu procs" => "gpu.procs",
        "gpu deep" => "gpu.deep",
        "thermal status" => "thermal.status",
        "power status" => "power.status",
        "power plans" => "power.plans",
        "power battery" => "power.battery",
        "svc list" => "svc.list",
        "svc inspect" => "svc.inspect",
        "svc dependencies" => "svc.dependencies",
        "svc start" => "svc.start",
        "svc stop" => "svc.stop",
        "svc restart" => "svc.restart",
        "elevate status" => "elevate.status",
        "elevate doctor" => "elevate.doctor",
        "elevate sudo" => "sudo.status",
        "elevate sudo-doctor" => "sudo.doctor",
        "power inspect" => "power.inspect",
        "power capabilities" => "power.capabilities",
        "power mode" => "power.mode",
        "power mode list" => "power.mode.list",
        "power mode inspect" => "power.mode.inspect",
        "power mode preview" => "power.mode.preview",
        "power mode qualify" => "power.mode.qualify",
        "gpu capabilities" => "gpu.capabilities",
        "hardware fan" => "fan.status",
        "hardware capabilities" => "hardware.capabilities",
        "hardware providers" => "hardware.providers",
        "hardware doctor" => "hardware.doctor",
        "net interfaces" => "net.interfaces",
        "net connections" => "net.connections",
        _ => null
    };

    private static bool ValidateSystemControlFlags(string capabilityId, string[] rest, out string? error)
    {
        error = null;
        HashSet<string>? allowed = capabilityId switch
        {
            "sys.summary" or "sys.health" or "sys.hardware" or "sys.security" or "disk.list"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose" },
            "proc.list"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--sort", "--filter", "--limit" },
            "proc.inspect"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--pid" },
            "proc.tree"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--limit" },
            "proc.top"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--limit", "--interval-ms" },
            "port.list"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--protocol", "--state", "--limit" },
            "port.who"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--port" },
            "disk.usage"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--path" },
            "gpu.status" or "gpu.deep" or "thermal.status" or "power.status" or "power.plans" or "power.battery" or "net.interfaces"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose" },
            "gpu.procs"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--limit" },
            "svc.list"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--state", "--limit" },
            "svc.inspect" or "svc.dependencies"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--query" },
            "svc.start" or "svc.stop" or "svc.restart"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--query", "--dry-run", "--execute", "--confirm", "--qualify-disposable-service" },
            "elevate.status" or "elevate.doctor" or "sudo.status" or "sudo.doctor" or "power.capabilities" or "power.mode" or "power.mode.list" or "gpu.capabilities" or "fan.status" or "hardware.capabilities" or "hardware.providers" or "hardware.doctor"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose" },
            "power.inspect" or "power.mode.inspect"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--query" },
            "power.mode.preview"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--query", "--ac", "--dc", "--both", "--scope", "--rehearsal" },
            "power.mode.qualify"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--query", "--ac", "--dc", "--both", "--scope", "--rehearsal", "--admit-live-ac-qualification", "--yes", "-y" },
            "net.connections"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--protocol", "--state", "--limit" },
            "proc.stop" or "proc.kill"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--pid", "--dry-run", "--confirm", "--expected-creation-ticks", "--approval-id", "--approval-token" },
            "proc.priority"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--pid", "--dry-run", "--confirm", "--expected-creation-ticks", "--approval-id", "--approval-token", "--expected-current-priority" },
            "port.free"
                => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "--json", "--pretty", "--compact", "--verbose", "--port", "--protocol", "--family", "--address", "--pid", "--force", "--dry-run", "--confirm", "--expected-creation-ticks", "--approval-id", "--approval-token" },
            _ => null
        };
        if (allowed is null) return true;

        foreach (string tok in rest)
        {
            if (tok.StartsWith('-') && !allowed.Contains(tok))
            {
                error = $"Option '{tok}' is not supported for '{capabilityId}'.";
                return false;
            }
        }
        return true;
    }

    private int EmitVersion(string[] flagArgs)
    {
        bool json = false;
        bool pretty = false;
        foreach (string raw in flagArgs)
        {
            string arg = raw.Trim();
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase)) json = true;
            else if (arg.Equals("--pretty", StringComparison.OrdinalIgnoreCase)) { json = true; pretty = true; }
            else
            {
                return EmitError(2, "workctl.version", "INVALID_ARGUMENTS", $"Unknown option '{arg}' for 'version'.", pretty: false, verbose: false);
            }
        }

        WorkCtlVersionSnapshot info = WorkCtlVersionInfo.GetCurrent();
        if (json)
        {
            var env = new CapabilityEnvelope<WorkCtlVersionSnapshot>(
                SchemaVersion: 1,
                Ok: true,
                Capability: "workctl.version",
                CapturedAtUtc: DateTimeOffset.UtcNow,
                Freshness: "live",
                DurationMs: 0,
                Data: info,
                Error: null);
            _stdout.WriteLine(JsonSerializer.Serialize(env, pretty ? JsonDefaults.Readable : JsonDefaults.Compact));
        }
        else
        {
            _stdout.WriteLine(WorkCtlVersionInfo.FormatPlainText(info));
        }
        return 0;
    }

    public static string BuildHelpText() => string.Join(Environment.NewLine,
    [
        "workctl (R5.2B — Native Command System, Live Local IPC Control & Workstation Context CLI)",
        "",
        "Human TUI:",
        "  workctl                       Launch interactive full-screen workstation shell inside current tab",
        "  workctl tui                   Explicit TUI launch",
        "",
        "Live WorkCtl Control (Local Same-User Named Pipe IPC):",
        "  workctl status [--instance <id>] [--json] [--compact]",
        "  workctl window list [--instance <id>] [--json]",
        "  workctl workspace list [--window <id>] [--instance <id>] [--json]",
        "  workctl pane list [--workspace <id>] [--instance <id>] [--json]",
        "  workctl session list [--workspace <id>] [--instance <id>] [--json]",
        "  workctl session inspect [<sessionId>] [--pane <id>] [--instance <id>] [--json]",
        "  workctl window new --expected-revision <n> [--cwd <dir>] [--json]",
        "  workctl workspace new [<name>] --expected-revision <n> [--cwd <dir>] [--json]",
        "  workctl workspace switch <name>|--workspace <id> --expected-revision <n> [--json]",
        "  workctl workspace save <name> --expected-revision <n> [--json]",
        "  workctl workspace restore <name> --expected-revision <n> [--json]",
        "  workctl split right|down --expected-revision <n> [--pane <id>] [--json]",
        "  workctl focus left|right|up|down --expected-revision <n> [--json]",
        "  workctl pane maximize|restore --expected-revision <n> [--pane <id>] [--json]",
        "  workctl open files|projects|tasks|assistant|guide|settings --expected-revision <n> [--json]",
        "",
        "Canonical Native Commands (compact JSON on stdout, diagnostics on stderr, zero ANSI, read-only):",
        "  workctl --help",
        "  workctl --version | workctl version [--json] [--pretty]",
        "  workctl capabilities --json",
        "  workctl capabilities --compact --json",
        "  workctl context [--project <id>] [--detailed] [--compact] [--include-env-status] --json",
        "  workctl project list [--category <cat>] [--tag <tag>] [--detailed] [--compact] [--limit <n>] --json",
        "  workctl project inspect <project> [--compact] --json",
        "  workctl runtimes [--include-projects] [--limit <n>] --json",
        "  workctl health --json",
        "  workctl suggest [--query <text>] [--project <id>] [--limit <n>] --json",
        "  workctl ls [--path <dir>] [--limit <n>] --json",
        "  workctl stat --path <target> --json",
        "  workctl preview --path <file> [--limit <lines>] --json",
        "  workctl resolve --path <target> [--cwd <dir>] --json",
        "  workctl tasks [--sort <cpu|mem|pid|name>] [--filter <text>] [--limit <n>] --json",
        "  workctl tasks inspect --pid <pid> --json",
        "  workctl processes [--limit <n>] --json",
        "  workctl storage --json",
        "  workctl network --json",
        "  workctl git [--path <dir>] --json",
        "  workctl packages [--query <text>] [--limit <n>] --json",
        "  workctl utavo --json",
        "  workctl guide [--query <text>] [--category <provider>] [--limit <n>] --json",
        "  workctl complete --query <buffer> [--cursor <n>] [--shell <pwsh7|winps|cmd>] [--cwd <dir>] [--limit <n>] --json",
        "  workctl knowledge [--query <text>] [--detailed] [--limit <n>] --json",
        "  workctl assist-context [--path <file>] [--query <text>] [--cwd <dir>] [--limit <n>] --json",
        "",
        "Guarded Native System Control (SC.3 ? preview by default; mutation requires --confirm --expected-creation-ticks):",
        "  workctl proc stop <pid> [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]",
        "  workctl proc kill <pid> [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]",
        "  workctl proc priority <pid> [Idle|BelowNormal|Normal|AboveNormal] [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]",
        "  workctl port free <port> [--protocol tcp|udp] [--family ipv4|ipv6] [--address <ip>] [--pid <pid>] [--force] [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]",
        "",
        "Legacy Aliases (preserved): projects -> project list, project-inspect -> project inspect, workctl-next -> workctl",
        "Flags: --json (default on CLI commands), --compact (minimal agent payload), --pretty, --verbose (stderr diagnostics)",
        "Exit codes: 0=ok, 1=error, 2=usage/policy, 3=not_found/ambiguous, 4=provider_unavailable, 5=timeout/cancelled"
    ]);

    private sealed record ParsedFlags(
        string? ProjectId,
        string? Category,
        string? Tag,
        string? Query,
        string? TargetPath,
        string? WorkingDirectory,
        bool Detailed,
        bool Compact,
        bool Pretty,
        bool Verbose,
        bool IncludeEnvStatus,
        bool IncludeProjects,
        int? Limit,
        int? Pid,
        int? CursorPosition,
        string? ShellName,
        int? Port,
        string? Protocol,
        string? StateFilter,
        int? IntervalMs,
        bool ExplicitJson,
        bool Confirmed,
        bool DryRun,
        bool Force,
        long? ExpectedCreationTicks,
        string? PriorityLevel,
        string? AddressFamily,
        string? LocalAddress,
        string? ApprovalId,
        string? ApprovalToken,
        string? ExpectedCurrentPriority,
        bool QualifyDisposableService = false,
        string? PowerScope = null,
        bool Rehearsal = false,
        bool SilentYesFlag = false,
        bool AdmitLiveAcQualification = false);

    private static string FormatHumanReadable(DispatchOutcome outcome)
    {
        var env = outcome.Envelope;
        if (env.Data is ProcessMutationResult pm)
        {
            var lines = new List<string>
            {
                $"[{pm.Action}] status={pm.Status} mode={pm.Mode} mutated={pm.Mutated} dryRun={pm.DryRun}",
                $"  message: {pm.Message}"
            };
            if (pm.Target is not null)
                lines.Add($"  target: pid={pm.Target.Pid} name={pm.Target.Name ?? "unknown"} creationTicks={pm.Target.CreationTimeUtcTicks?.ToString() ?? "unknown"} priority={pm.Target.PriorityClass ?? "unknown"}");
            if (pm.PreviousPriority is not null || pm.NewPriority is not null)
                lines.Add($"  priority: previous={pm.PreviousPriority ?? "unknown"} new={pm.NewPriority ?? "unchanged"}");
            if (!string.IsNullOrWhiteSpace(pm.Authorization.ConfirmationCommandHint))
                lines.Add($"  confirm: {pm.Authorization.ConfirmationCommandHint}");
            if (!string.IsNullOrWhiteSpace(pm.ReversibleRestoreCommand))
                lines.Add($"  restore: {pm.ReversibleRestoreCommand}");
            if (pm.ErrorCode is not null)
                lines.Add($"  error: {pm.ErrorCode}");
            return string.Join(Environment.NewLine, lines);
        }

        if (env.Data is PortFreeResult pf)
        {
            var lines = new List<string>
            {
                $"[{pf.Action}] port={pf.RequestedPort}/{pf.Protocol} status={pf.Status} mode={pf.Mode} mutated={pf.Mutated} dryRun={pf.DryRun}",
                $"  message: {pf.Message}"
            };
            if (pf.TargetProcess is not null)
                lines.Add($"  owner: pid={pf.TargetProcess.Pid} name={pf.TargetProcess.Name ?? "unknown"} creationTicks={pf.TargetProcess.CreationTimeUtcTicks?.ToString() ?? "unknown"}");
            if (pf.PostActionPortState is not null)
                lines.Add($"  postState: {pf.PostActionPortState}" + (pf.ReboundOwnerPid.HasValue ? $" (reboundPid={pf.ReboundOwnerPid})" : string.Empty));
            if (!string.IsNullOrWhiteSpace(pf.Authorization.ConfirmationCommandHint))
                lines.Add($"  confirm: {pf.Authorization.ConfirmationCommandHint}");
            if (pf.ErrorCode is not null)
                lines.Add($"  error: {pf.ErrorCode}");
            return string.Join(Environment.NewLine, lines);
        }

        if (!env.Ok && env.Error is not null)
            return $"[{env.Capability}] ERROR {env.Error.Code}: {env.Error.Message}";

        string summaryJson = JsonSerializer.Serialize(env.Data, JsonDefaults.Compact);
        if (summaryJson.Length > 400) summaryJson = summaryJson[..400] + "...";
        return $"[{env.Capability}] ok=true durationMs={env.DurationMs} data={summaryJson}";
    }
}