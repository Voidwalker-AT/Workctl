namespace WorkCtlNext.Intelligence;

public enum CommandAvailabilityState
{
    Installed,
    Available,
    Unavailable,
    VersionSpecific,
    Deprecated,
    Unknown,
    Unsupported
}

public enum CommandKnowledgeProvenance
{
    VerifiedCliProbe,
    BuiltInContract,
    WorkspaceManifest,
    StaticCatalog,
    Inferred
}

public enum CommandRiskLevel
{
    ReadOnly,
    Mutating,
    Destructive,
    Interactive
}

public enum CommandOptionValueKind
{
    Flag,
    String,
    Path,
    Directory,
    File,
    ProjectId,
    UtavoProjectId,
    Branch,
    Enum,
    Number
}

public sealed record CommandOptionSpec(
    string Name,
    IReadOnlyList<string> Aliases,
    CommandOptionValueKind ValueKind,
    string Description,
    IReadOnlyList<string>? AllowedValues = null,
    bool Repeatable = false,
    string? MutuallyExclusiveGroup = null,
    string? MinVersion = null,
    CommandAvailabilityState Availability = CommandAvailabilityState.Available,
    CommandRiskLevel Risk = CommandRiskLevel.ReadOnly,
    IReadOnlyList<string>? RequiresAnyOf = null,
    IReadOnlyList<string>? IncompatibleWith = null);

public sealed record CommandSubcommandSpec(
    IReadOnlyList<string> Path,
    string Summary,
    string Usage,
    IReadOnlyList<CommandOptionSpec> Options,
    IReadOnlyList<string> PositionalArgKinds,
    CommandRiskLevel Risk = CommandRiskLevel.ReadOnly,
    CommandKnowledgeProvenance Provenance = CommandKnowledgeProvenance.BuiltInContract,
    string? MinVersion = null,
    CommandAvailabilityState Availability = CommandAvailabilityState.Available,
    IReadOnlyList<string>? Examples = null)
{
    public string FullPath => string.Join(" ", Path);
}

public sealed record CommandToolSpec(
    string ToolId,
    string DisplayName,
    IReadOnlyList<string> Aliases,
    int Priority,
    string Summary,
    string? VerifiedVersion,
    CommandAvailabilityState Availability,
    CommandKnowledgeProvenance Provenance,
    IReadOnlyList<CommandOptionSpec> GlobalOptions,
    IReadOnlyList<CommandSubcommandSpec> Subcommands,
    string? ExecutablePath = null,
    string? ResolvedRealPath = null,
    string ResolutionKind = "CatalogDefault");

/// <summary>
/// Single authoritative, version-aware, provenance-tagged command knowledge catalog for WorkCtl R7.1.
/// Shared by Terminal autocomplete, native PowerShell integration, Assistant, Command Palette,
/// Verification, Projects, Files, and CLI intelligence endpoints.
/// </summary>
public static class CommandKnowledgeCatalog
{
    private static readonly IReadOnlyList<CommandToolSpec> DefaultTools = BuildDefaultTools();
    private static readonly Dictionary<string, CommandToolSpec> ByNameOrAlias = BuildLookup(DefaultTools);

    public static IReadOnlyList<CommandToolSpec> All => DefaultTools;

    public static CommandToolSpec? FindTool(string? token, IReadOnlyDictionary<string, CommandToolSpec>? runtimeOverrides = null)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        string key = NormalizeToolToken(token);
        if (runtimeOverrides is not null && runtimeOverrides.TryGetValue(key, out CommandToolSpec? overridden))
            return overridden;

        return ByNameOrAlias.TryGetValue(key, out CommandToolSpec? found) ? found : null;
    }

    public static string NormalizeToolToken(string rawToken)
    {
        string trimmed = rawToken.Trim().Trim('"', '\'');
        if (trimmed.Contains('\\') || trimmed.Contains('/'))
            trimmed = Path.GetFileName(trimmed);
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = Path.GetFileNameWithoutExtension(trimmed);
        }
        return trimmed.ToLowerInvariant();
    }

    public static IReadOnlyList<CommandToolSpec> Search(string? query, int? maxPriority = null)
    {
        IEnumerable<CommandToolSpec> seq = DefaultTools;
        if (maxPriority.HasValue)
            seq = seq.Where(t => t.Priority <= maxPriority.Value);

        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            seq = seq.Where(t =>
                t.ToolId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Aliases.Any(a => a.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                t.Subcommands.Any(s =>
                    s.FullPath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    s.Summary.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        return seq.OrderBy(t => t.Priority).ThenBy(t => t.ToolId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static Dictionary<string, CommandToolSpec> BuildLookup(IReadOnlyList<CommandToolSpec> tools)
    {
        var map = new Dictionary<string, CommandToolSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (CommandToolSpec tool in tools)
        {
            map[tool.ToolId] = tool;
            foreach (string alias in tool.Aliases)
                map[alias] = tool;
        }
        return map;
    }

    private static IReadOnlyList<CommandToolSpec> BuildDefaultTools() =>
    [
        BuildWorkCtlSpec(),
        BuildWsctlSpec(),
        BuildUlvo164Spec(),
        BuildUtavo141Spec(),
        BuildPowerShellSpec(),
        BuildCmdSpec(),
        BuildGitSpec(),
        BuildPythonSpec(),
        BuildUvSpec(),
        BuildPipSpec(),
        BuildNodeSpec(),
        BuildNpmSpec(),
        BuildDotnetSpec(),
        BuildJavaSpec(),
        BuildMavenSpec(),
        BuildGradleSpec(),
        BuildCargoSpec(),
        BuildGoSpec(),
        BuildDockerSpec(),
        BuildWslSpec(),
        BuildNeovimSpec(),
        BuildScoopSpec(),
        BuildWingetSpec(),
        BuildRipgrepSpec(),
        BuildFdSpec(),
        // R8.3 Windows system utilities (verified against Microsoft Learn command reference)
        BuildShutdownSpec(),
        BuildIpconfigSpec(),
        BuildNetstatSpec(),
        BuildTasklistSpec(),
        BuildTaskkillSpec(),
        BuildScSpec(),
        BuildPowercfgSpec(),
        BuildRobocopySpec(),
        BuildPingSpec(),
        BuildWhereSpec(),
        BuildSysteminfoSpec(),
        BuildWhoamiSpec(),
        BuildFindstrSpec(),
        // R8.3 Core PowerShell cmdlets
        BuildGetChildItemSpec(),
        BuildGetProcessSpec(),
        BuildSelectStringSpec(),
        BuildTestNetConnectionSpec(),
        BuildGetServiceSpec(),
        BuildGetContentSpec(),
        BuildMeasureObjectSpec()
    ];

    private static CommandToolSpec BuildWorkCtlSpec()
    {
        CommandOptionSpec jsonFlag = new("--json", [], CommandOptionValueKind.Flag, "Emit deterministic machine-readable JSON output.");
        CommandOptionSpec compactFlag = new("--compact", [], CommandOptionValueKind.Flag, "Emit compact low-token JSON output.", MutuallyExclusiveGroup: "verbosity");
        CommandOptionSpec detailedFlag = new("--detailed", [], CommandOptionValueKind.Flag, "Emit detailed JSON output.", MutuallyExclusiveGroup: "verbosity");
        CommandOptionSpec prettyFlag = new("--pretty", [], CommandOptionValueKind.Flag, "Pretty-print JSON output.");
        CommandOptionSpec limitOpt = new("--limit", [], CommandOptionValueKind.Number, "Maximum number of returned entries.");
        CommandOptionSpec queryOpt = new("--query", [], CommandOptionValueKind.String, "Filter or search query text.");
        CommandOptionSpec projectOpt = new("--project", [], CommandOptionValueKind.ProjectId, "Target registered project identifier.");
        CommandOptionSpec cwdOpt = new("--cwd", [], CommandOptionValueKind.Directory, "Explicit working directory context.");

        return new CommandToolSpec(
            ToolId: "workctl",
            DisplayName: "WorkCtl Next",
            Aliases: ["workctl-next", "wctl"],
            Priority: 1,
            Summary: "Native Windows workstation environment and read-only agent/intelligence CLI.",
            VerifiedVersion: WorkCtlNext.Core.WorkCtlVersionInfo.GetCurrent().Version,
            Availability: CommandAvailabilityState.Installed,
            Provenance: CommandKnowledgeProvenance.BuiltInContract,
            GlobalOptions:
            [
                new("--help", ["-h"], CommandOptionValueKind.Flag, "Show WorkCtl CLI help."),
                new("--version", ["-V"], CommandOptionValueKind.Flag, "Show WorkCtl version and build identity."),
                jsonFlag,
                prettyFlag
            ],
            Subcommands:
            [
                new(["context"], "Inspect workstation, active project, git, and runtime context.", "workctl context [--project <id>] [--json]", [projectOpt, cwdOpt, jsonFlag, compactFlag, detailedFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl context --json"]),
                new(["capabilities"], "List registered WorkCtl capabilities and availability.", "workctl capabilities [--compact] [--json]", [compactFlag, detailedFlag, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl capabilities --compact --json"]),
                new(["project", "list"], "List registered WSCTL projects.", "workctl project list [--json]", [jsonFlag, compactFlag, limitOpt], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["project", "inspect"], "Inspect a single registered project.", "workctl project inspect <project> [--json]", [projectOpt, jsonFlag, detailedFlag], ["project"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["projects"], "List registered WSCTL projects (alias).", "workctl projects [--json]", [jsonFlag, compactFlag, limitOpt], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["runtimes"], "Inspect ULVO runtimes and environments.", "workctl runtimes [--json]", [jsonFlag, detailedFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["health"], "Inspect host and provider health.", "workctl health [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["tasks"], "List top running Windows processes.", "workctl tasks [--limit <n>] [--json]", [limitOpt, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["tasks", "inspect"], "Inspect process identity and tree impact.", "workctl tasks inspect --pid <pid> [--json]", [new("--pid", [], CommandOptionValueKind.Number, "Target process ID."), jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                // SC.1 Native Windows System Observability (strictly ReadOnly, non-elevated)
                new(["sys", "summary"], "Observe OS, CPU topology, physical vs committed memory, uptime, storage, and security summary.", "workctl sys summary [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl sys summary --json"]),
                new(["sys", "health"], "Observe memory pressure, volume saturation, process count, and degraded telemetry signals.", "workctl sys health [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl sys health --json"]),
                new(["sys", "hardware"], "Inspect cached static OS edition/build, CPU topology, physical RAM, and display adapters.", "workctl sys hardware [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl sys hardware --json"]),
                new(["sys", "security"], "Inspect read-only UAC, VBS/HVCI configuration, and current elevation state.", "workctl sys security [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl sys security --json"]),
                new(["proc", "list"], "List running Windows processes without exposing command lines or environment variables.", "workctl proc list [--sort <mem|pid|name>] [--filter <text>] [--limit <n>] [--json]", [new("--sort", [], CommandOptionValueKind.Enum, "Sort order.", ["mem", "pid", "name"]), new("--filter", [], CommandOptionValueKind.String, "Process name filter."), limitOpt, jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl proc list --limit 25 --json"]),
                new(["proc", "inspect"], "Inspect a single process by PID (identity, parent/child counts, memory, protection flags).", "workctl proc inspect <pid> [--json]", [new("--pid", [], CommandOptionValueKind.Number, "Target process ID."), jsonFlag, prettyFlag], ["pid"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl proc inspect 1234 --json"]),
                new(["proc", "tree"], "Display causal Windows process tree accounting for parent exit and PID reuse.", "workctl proc tree [--limit <n>] [--json]", [limitOpt, jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl proc tree --json"]),
                new(["proc", "top"], "Sample interval-based CPU deltas normalized as percent of total machine CPU (one-shot).", "workctl proc top [--limit <n>] [--interval-ms <100..2000>] [--json]", [limitOpt, new("--interval-ms", [], CommandOptionValueKind.Number, "Sampling interval in milliseconds (100-2000)."), jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl proc top --interval-ms 250 --json"]),
                new(["monitor"], "Launch the integrated interactive terminal system monitor (aliases: top, htop).", "workctl monitor [--high-contrast] [--ascii]", [new("--high-contrast", [], CommandOptionValueKind.Flag, "Use high-contrast palette."), new("--ascii", [], CommandOptionValueKind.Flag, "Use ASCII-only graphs and tree connectors.")], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl monitor", "workctl top", "workctl htop"]),
                new(["top"], "Alias for 'workctl monitor' — launch the integrated interactive system monitor.", "workctl top [--high-contrast] [--ascii]", [new("--high-contrast", [], CommandOptionValueKind.Flag, "Use high-contrast palette."), new("--ascii", [], CommandOptionValueKind.Flag, "Use ASCII-only graphs and tree connectors.")], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl top"]),
                new(["htop"], "Alias for 'workctl monitor' — launch the integrated interactive system monitor.", "workctl htop [--high-contrast] [--ascii]", [new("--high-contrast", [], CommandOptionValueKind.Flag, "Use high-contrast palette."), new("--ascii", [], CommandOptionValueKind.Flag, "Use ASCII-only graphs and tree connectors.")], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl htop"]),
                new(["proc", "stop"], "Preview, dry-run, or gracefully stop a verified standard-user GUI process via WM_CLOSE.", "workctl proc stop <pid> [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]", [new("--pid", [], CommandOptionValueKind.Number, "Target process ID."), new("--dry-run", [], CommandOptionValueKind.Flag, "Preview without mutating."), new("--expected-creation-ticks", [], CommandOptionValueKind.Number, "Verified process creation ticks."), new("--confirm", [], CommandOptionValueKind.Flag, "Explicitly confirm mutation (requires --expected-creation-ticks).", Risk: CommandRiskLevel.Destructive), jsonFlag, prettyFlag], ["pid"], CommandRiskLevel.Destructive, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl proc stop 1234 --dry-run --json"]),
                new(["proc", "kill"], "Preview, dry-run, or force-terminate a verified standard-user process.", "workctl proc kill <pid> [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]", [new("--pid", [], CommandOptionValueKind.Number, "Target process ID."), new("--dry-run", [], CommandOptionValueKind.Flag, "Preview without mutating."), new("--expected-creation-ticks", [], CommandOptionValueKind.Number, "Verified process creation ticks."), new("--confirm", [], CommandOptionValueKind.Flag, "Explicitly confirm mutation (requires --expected-creation-ticks).", Risk: CommandRiskLevel.Destructive), jsonFlag, prettyFlag], ["pid"], CommandRiskLevel.Destructive, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl proc kill 1234 --dry-run --json"]),
                new(["proc", "priority"], "Inspect or safely adjust process priority (Idle, BelowNormal, Normal, AboveNormal).", "workctl proc priority <pid> [Idle|BelowNormal|Normal|AboveNormal] [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]", [new("--pid", [], CommandOptionValueKind.Number, "Target process ID."), new("--dry-run", [], CommandOptionValueKind.Flag, "Preview without mutating."), new("--expected-creation-ticks", [], CommandOptionValueKind.Number, "Verified process creation ticks."), new("--confirm", [], CommandOptionValueKind.Flag, "Explicitly confirm mutation (requires --expected-creation-ticks).", Risk: CommandRiskLevel.Destructive), jsonFlag, prettyFlag], ["pid", "priority_level"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl proc priority 1234 --json", "workctl proc priority 1234 BelowNormal --dry-run --json"]),
                new(["port", "list"], "List IPv4/IPv6 TCP and UDP endpoints with owning PID and binding scope.", "workctl port list [--protocol <tcp|udp>] [--state <LISTEN|BOUND|ESTABLISHED>] [--limit <n>] [--json]", [new("--protocol", [], CommandOptionValueKind.Enum, "Filter protocol.", ["tcp", "udp"]), new("--state", [], CommandOptionValueKind.String, "Filter endpoint state."), limitOpt, jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl port list --protocol tcp --state LISTEN --json"]),
                new(["port", "who"], "Find all IPv4/IPv6 TCP and UDP endpoints and owning processes bound to a local port.", "workctl port who <port> [--json]", [new("--port", [], CommandOptionValueKind.Number, "Local port number (1-65535)."), jsonFlag, prettyFlag], ["port"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl port who 3000 --json"]),
                new(["port", "free"], "Preview, dry-run, or free a verified TCP LISTEN (or UDP BOUND) port by stopping/killing its owner process.", "workctl port free <port> [--protocol tcp|udp] [--family ipv4|ipv6] [--address <ip>] [--pid <pid>] [--force] [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]", [new("--port", [], CommandOptionValueKind.Number, "Local port number (1-65535)."), new("--protocol", [], CommandOptionValueKind.Enum, "Protocol filter.", ["tcp", "udp"]), new("--family", [], CommandOptionValueKind.Enum, "Address family filter.", ["ipv4", "ipv6"]), new("--address", [], CommandOptionValueKind.String, "Local IP address filter."), new("--pid", [], CommandOptionValueKind.Number, "Owning PID disambiguation filter."), new("--force", [], CommandOptionValueKind.Flag, "Force-terminate port owner process.", Risk: CommandRiskLevel.Destructive), new("--dry-run", [], CommandOptionValueKind.Flag, "Preview without mutating."), new("--expected-creation-ticks", [], CommandOptionValueKind.Number, "Verified process creation ticks."), new("--confirm", [], CommandOptionValueKind.Flag, "Explicitly confirm mutation (requires --expected-creation-ticks).", Risk: CommandRiskLevel.Destructive), jsonFlag, prettyFlag], ["port"], CommandRiskLevel.Destructive, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl port free 3000 --dry-run --json"]),
                new(["disk", "list"], "List Windows storage volumes, drive types, filesystems, readiness, and capacities.", "workctl disk list [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl disk list --json"]),
                new(["disk", "usage"], "Report containing volume usage for a local path (volume-scoped; no recursive directory scan).", "workctl disk usage [path] [--json]", [new("--path", [], CommandOptionValueKind.Path, "Local file or directory path."), jsonFlag, prettyFlag], ["path"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl disk usage C:\\ --json"]),
                new(["gpu", "status"], "Report DXGI GPU adapter identity and WDDM adapter memory (lightweight; never calls nvidia-smi).", "workctl gpu status [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl gpu status --json"]),
                new(["gpu", "procs"], "Report per-process WDDM GPU memory attribution joined to verified process identity.", "workctl gpu procs [--limit <n>] [--json]", [limitOpt, jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl gpu procs --limit 20 --json"]),
                new(["gpu", "deep"], "Explicit on-demand bounded read-only NVIDIA deep telemetry (may wake discrete GPU).", "workctl gpu deep [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl gpu deep --json"]),
                new(["thermal", "status"], "Report read-only ACPI thermal zones with explicit sensor provenance.", "workctl thermal status [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl thermal status --json"]),
                new(["power", "status"], "Report AC line, battery state, battery saver, and active power plan.", "workctl power status [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power status --json"]),
                new(["power", "plans"], "List native Windows power plans with GUIDs and active status.", "workctl power plans [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power plans --json"]),
                new(["power", "battery"], "Report read-only battery capacity, charge state, rate, and honest health calculation.", "workctl power battery [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power battery --json"]),
                new(["svc", "list"], "List Windows services via minimal read-only SCM query rights.", "workctl svc list [--state <Running|Stopped>] [--limit <n>] [--json]", [new("--state", [], CommandOptionValueKind.Enum, "Filter service state.", ["Running", "Stopped", "Paused"]), limitOpt, jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl svc list --state Running --json"]),
                new(["svc", "inspect"], "Inspect a Windows service's status, start type, PID, and dependencies (read-only).", "workctl svc inspect <name> [--json]", [jsonFlag, prettyFlag], ["service_name"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl svc inspect EventLog --json"]),
                // SC.4 / SC.4.1 Scoped Elevation & Native Service Control (reconciled with CapabilityRegistry)
                new(["svc", "dependencies"], "Inspect a Windows service's dependencies and active dependent services (read-only).", "workctl svc dependencies <name> [--json]", [jsonFlag, prettyFlag], ["service_name"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl svc dependencies EventLog --json"]),
                new(["svc", "start"], "Preview, dry-run, or request scoped elevated start of a canonical Windows service.", "workctl svc start <name> [--dry-run] [--execute] [--json]", [new("--dry-run", [], CommandOptionValueKind.Flag, "Preview without mutating."), jsonFlag, prettyFlag], ["service_name"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl svc start Spooler --dry-run --json"]),
                new(["svc", "stop"], "Preview, dry-run, or request scoped elevated stop of a canonical Windows service.", "workctl svc stop <name> [--dry-run] [--execute] [--json]", [new("--dry-run", [], CommandOptionValueKind.Flag, "Preview without mutating."), jsonFlag, prettyFlag], ["service_name"], CommandRiskLevel.Destructive, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl svc stop Spooler --dry-run --json"]),
                new(["svc", "restart"], "Preview, dry-run, or request scoped elevated restart of a canonical Windows service.", "workctl svc restart <name> [--dry-run] [--execute] [--json]", [new("--dry-run", [], CommandOptionValueKind.Flag, "Preview without mutating."), jsonFlag, prettyFlag], ["service_name"], CommandRiskLevel.Destructive, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl svc restart Spooler --dry-run --json"]),
                new(["elevate", "status"], "Inspect current token elevation, integrity level, admin group membership, and broker trust status (read-only).", "workctl elevate status [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl elevate status --json"]),
                new(["elevate", "doctor"], "Run read-only elevation trust, protected deployment, and prerequisite diagnostics.", "workctl elevate doctor [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl elevate doctor --json"]),
                // SC.5A / SC.6A Read-Only Sudo, Power, GPU, Fan & Hardware Capability Discovery
                new(["elevate", "sudo"], "Inspect Windows Sudo binary, version, registry/policy state, and OS build eligibility (read-only).", "workctl elevate sudo [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl elevate sudo --json"]),
                new(["elevate", "sudo-doctor"], "Run read-only Windows Sudo compatibility and safety boundary diagnostics.", "workctl elevate sudo-doctor [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl elevate sudo-doctor --json"]),
                new(["power", "inspect"], "Inspect active or named Windows power scheme settings and sleep states (read-only).", "workctl power inspect [plan] [--json]", [queryOpt, jsonFlag, prettyFlag], ["power_plan"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power inspect Balanced --json"]),
                new(["power", "capabilities"], "Discover Modern Standby (S0 vs S3), OEM restrictions, and power capability matrix (read-only).", "workctl power capabilities [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power capabilities --json"]),
                // SC.5B — Native Windows Power Mode Observation (read-only)
                new(["power", "mode"], "Observe user-configured AC/DC Windows power modes and effective power mode (read-only).", "workctl power mode [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power mode --json"]),
                new(["power", "mode", "list"], "List documented Windows power modes with canonical GUIDs and AC/DC active status (read-only).", "workctl power mode list [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power mode list --json"]),
                new(["power", "mode", "inspect"], "Inspect a documented Windows power mode by key, display name, or GUID (read-only).", "workctl power mode inspect [mode] [--json]", [queryOpt, jsonFlag, prettyFlag], ["power_mode"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power mode inspect best-efficiency --json"]),
        new(["power", "mode", "preview"], "Preview a reversible Windows power mode change with supply state, restoration plan, and OS race disclosure (read-only, 0 writes).", "workctl power mode preview <mode> [--ac|--dc|--both|--scope <scope>] [--rehearsal] [--json]", [queryOpt, new("--ac", [], CommandOptionValueKind.Flag, "Target AC power supply scope (default)."), new("--dc", [], CommandOptionValueKind.Flag, "Target DC battery scope."), new("--both", [], CommandOptionValueKind.Flag, "Target both AC and DC scopes (blocked in production)."), new("--scope", [], CommandOptionValueKind.String, "Explicit power supply scope (ac, dc, or both)."), new("--rehearsal", [], CommandOptionValueKind.Flag, "Use controlled in-memory rehearsal provider."), jsonFlag, prettyFlag], ["power_mode"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power mode preview balanced --ac --json"]),
        new(["power", "mode", "qualify"], "Run single-session interactive power-mode preview, confirmation, verification, and restoration (production writes disabled by default; --rehearsal simulates safely; --admit-live-ac-qualification admits one interactive AC-only live session).", "workctl power mode qualify <mode> [--ac] [--rehearsal | --admit-live-ac-qualification] [--json]", [queryOpt, new("--ac", [], CommandOptionValueKind.Flag, "Target AC power supply scope (required for first live qualification)."), new("--rehearsal", [], CommandOptionValueKind.Flag, "Use controlled in-memory rehearsal provider."), new("--admit-live-ac-qualification", [], CommandOptionValueKind.Flag, "Explicit single-session operator admission for one interactive AC-only live qualification + restoration.", Risk: CommandRiskLevel.Destructive), jsonFlag, prettyFlag], ["power_mode"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl power mode qualify best-performance --ac --rehearsal --json"]),
                new(["gpu", "capabilities"], "Discover DXGI and NVIDIA/vendor GPU telemetry capabilities without waking idle discrete GPU (read-only).", "workctl gpu capabilities [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl gpu capabilities --json"]),
                new(["hardware", "fan"], "Observe fan telemetry sensors with honest availability and privilege classification (read-only).", "workctl hardware fan [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl hardware fan --json"]),
                new(["hardware", "capabilities"], "Inspect unified read-only capability matrix across Sudo, Power, GPU, Thermal, Fan, and OEM hardware.", "workctl hardware capabilities [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl hardware capabilities --json"]),
                new(["hardware", "providers"], "List native Win32, WMI, NVIDIA, OEM service, kernel driver, and external CLI hardware providers (read-only).", "workctl hardware providers [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl hardware providers --json"]),
                new(["hardware", "doctor"], "Run read-only hardware discovery, freshness, and OEM/driver conflict diagnostics.", "workctl hardware doctor [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl hardware doctor --json"]),
                new(["net", "interfaces"], "List Windows network interfaces, classification, configured link speed, MTU, and IP addresses.", "workctl net interfaces [--json]", [jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl net interfaces --json"]),
                new(["net", "connections"], "List IPv4/IPv6 TCP and UDP connections with verified owning process identity.", "workctl net connections [--protocol <tcp|udp>] [--state <state>] [--limit <n>] [--json]", [new("--protocol", [], CommandOptionValueKind.Enum, "Filter protocol.", ["tcp", "udp"]), new("--state", [], CommandOptionValueKind.String, "Filter connection state."), limitOpt, jsonFlag, prettyFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl net connections --protocol tcp --json"]),
                new(["packages"], "List installed Scoop and WinGet packages.", "workctl packages [--query <term>] [--json]", [queryOpt, limitOpt, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["guide"], "Search verified workstation command guides.", "workctl guide --query <term> [--json]", [queryOpt, limitOpt, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["suggest"], "Rank deterministic contextual commands and capabilities.", "workctl suggest [--query <term>] [--project <id>] [--json]", [queryOpt, projectOpt, limitOpt, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["complete"], "Compute deterministic structured completions for a command buffer.", "workctl complete --query <buffer> [--cursor <n>] [--shell <pwsh7|winps|cmd>] [--cwd <dir>] [--json]", [queryOpt, new("--cursor", [], CommandOptionValueKind.Number, "0-based cursor index in command buffer."), new("--shell", [], CommandOptionValueKind.Enum, "Target shell syntax profile.", ["pwsh7", "winps", "cmd", "tui"]), cwdOpt, projectOpt, limitOpt, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl complete --query \"utavo verify \" --shell pwsh7 --json"]),
                new(["knowledge"], "Inspect unified command knowledge catalog and discovered provider versions.", "workctl knowledge [--query <term>] [--detailed] [--json]", [queryOpt, detailedFlag, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract, Examples: ["workctl knowledge --query ulvo --json"]),
                new(["assist-context"], "Return grounded workstation context and file-run advice.", "workctl assist-context [--path <file>] [--json]", [new("--path", [], CommandOptionValueKind.Path, "Target file path for advice."), cwdOpt, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["workspace-context"], "Resolve authoritative workspace context and index metadata.", "workctl workspace-context [--cwd <dir>] [--json]", [cwdOpt, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["status"], "Query live WorkCtl terminal instance status over local IPC.", "workctl status [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["session", "list"], "List live WorkCtl terminal sessions over local IPC.", "workctl session list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract),
                new(["session", "inspect"], "Inspect live WorkCtl windows, workspaces, and panes.", "workctl session inspect [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.BuiltInContract)
            ]);
    }

    private static CommandToolSpec BuildWsctlSpec()
    {
        // Grounded directly in verified E:\Workspace\wsctl.ps1 v1.0 command & flag surface.
        CommandOptionSpec jsonFlag = new("-Json", ["--json"], CommandOptionValueKind.Flag, "Emit structured JSON output.");
        CommandOptionSpec detailedFlag = new("-Detailed", ["--detailed"], CommandOptionValueKind.Flag, "Show detailed metadata.");
        CommandOptionSpec dirtyFlag = new("-Dirty", ["--dirty"], CommandOptionValueKind.Flag, "Filter to repositories with uncommitted changes.");
        CommandOptionSpec cachesFlag = new("-Caches", ["--caches"], CommandOptionValueKind.Flag, "Include workspace cache breakdown.");
        CommandOptionSpec envsFlag = new("-Environments", ["--envs"], CommandOptionValueKind.Flag, "Include virtual/runtime environment breakdown.");
        CommandOptionSpec topOpt = new("-Top", [], CommandOptionValueKind.Number, "Limit top results shown.");
        CommandOptionSpec categoryOpt = new("-Category", [], CommandOptionValueKind.String, "Filter projects by category.");
        CommandOptionSpec tagOpt = new("-Tag", [], CommandOptionValueKind.String, "Filter projects by tag.");
        CommandOptionSpec forceFlag = new("-Force", ["-Yes", "-y"], CommandOptionValueKind.Flag, "Skip confirmation prompts.");

        return new CommandToolSpec(
            ToolId: "wsctl",
            DisplayName: "WSCTL",
            Aliases: [],
            Priority: 1,
            Summary: "Workstation project registry, git status, storage, and workspace health CLI (wsctl.ps1).",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                jsonFlag,
                detailedFlag,
                new("-Help", ["--help", "-h"], CommandOptionValueKind.Flag, "Show WSCTL help.")
            ],
            Subcommands:
            [
                new(["info"], "Display workspace root, environment, and registry summary.", "wsctl info [-Json] [-Detailed]", [jsonFlag, detailedFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["wsctl info -Json"]),
                new(["doctor"], "Verify workspace structure, registry, and repository health.", "wsctl doctor [-Json] [-Detailed]", [jsonFlag, detailedFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["wsctl doctor"]),
                new(["projects"], "List registered workspace projects.", "wsctl projects [-Category <cat>] [-Tag <tag>] [-Dirty] [-Json]", [categoryOpt, tagOpt, dirtyFlag, jsonFlag, detailedFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["wsctl projects -Json"]),
                new(["project"], "Inspect a single registered project by ID.", "wsctl project <project_id> [-Json] [-Detailed]", [jsonFlag, detailedFlag], ["project"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["wsctl project WorkCtlNext -Json"]),
                new(["run"], "Execute a command inside a registered project's directory.", "wsctl run <project_id> <cmd>", [forceFlag], ["project", "string"], CommandRiskLevel.Interactive, CommandKnowledgeProvenance.StaticCatalog),
                new(["git"], "Inspect git status across registered workspace repositories.", "wsctl git [-Dirty] [-Json]", [dirtyFlag, jsonFlag, detailedFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["wsctl git -Dirty"]),
                new(["storage"], "Analyze workspace disk usage, caches, and environments.", "wsctl storage [-Caches] [-Environments] [-Top <n>] [-Json]", [cachesFlag, envsFlag, topOpt, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["bootstrap"], "Bootstrap or initialize workspace structure.", "wsctl bootstrap [-Force]", [forceFlag], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["panel"], "Launch the interactive WSCTL panel (alias: ui).", "wsctl panel", [], [], CommandRiskLevel.Interactive, CommandKnowledgeProvenance.StaticCatalog),
                new(["ui"], "Launch the interactive WSCTL panel (alias for panel).", "wsctl ui", [], [], CommandRiskLevel.Interactive, CommandKnowledgeProvenance.StaticCatalog),
                new(["help"], "Show WSCTL command help.", "wsctl help", [], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog)
            ]);
    }

    private static CommandToolSpec BuildUlvo164Spec()
    {
        CommandOptionSpec jsonFlag = new("--json", [], CommandOptionValueKind.Flag, "Emit structured JSON output.");
        CommandOptionSpec colorOpt = new("--color", [], CommandOptionValueKind.Enum, "Color output mode.", ["auto", "always", "never"], MutuallyExclusiveGroup: "color");
        CommandOptionSpec noColorFlag = new("--no-color", [], CommandOptionValueKind.Flag, "Disable ANSI colors.", MutuallyExclusiveGroup: "color");
        CommandOptionSpec asciiFlag = new("--ascii", [], CommandOptionValueKind.Flag, "Use ASCII-only symbols.");
        CommandOptionSpec vaultRootOpt = new("--vault-root", [], CommandOptionValueKind.Directory, "Override ULVO vault root path.");
        CommandOptionSpec configRootOpt = new("--config-root", [], CommandOptionValueKind.Directory, "Override ULVO config root path.");

        // Static contract baseline grounded in ULVO 1.6.x CLI help; live availability and version come from ProviderKnowledgeDiscoveryService.
        return new CommandToolSpec(
            ToolId: "ulvo",
            DisplayName: "ULVO",
            Aliases: [],
            Priority: 1,
            Summary: "Unified Local Vault & Orchestrator — local Windows runtime, toolchain, and environment authority.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                colorOpt,
                noColorFlag,
                asciiFlag,
                jsonFlag,
                vaultRootOpt,
                configRootOpt,
                new("--help", ["-h"], CommandOptionValueKind.Flag, "Print ULVO help."),
                new("--version", ["-V"], CommandOptionValueKind.Flag, "Print ULVO version.")
            ],
            Subcommands:
            [
                new(["ls"], "List recorded projects without scanning or updating the registry.", "ulvo ls [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["ulvo ls --json"]),
                new(["list"], "Alias for ulvo ls.", "ulvo list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["info"], "Display ULVO installation, vault, and runtime summary.", "ulvo info [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["inspect"], "Inspect a project's ULVO connector manifest and bound runtimes.", "ulvo inspect <path> [--json]", [jsonFlag], ["directory"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["ulvo inspect . --json"]),
                new(["project", "status"], "Show ULVO project runtime binding status.", "ulvo project status [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["project", "list"], "List ULVO-tracked projects.", "ulvo project list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["project", "init"], "Initialize ULVO manifest in a project.", "ulvo project init [path]", [jsonFlag], ["directory"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["workspace"], "Inspect or manage multi-project ULVO workspaces.", "ulvo workspace <subcommand>", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["run"], "Run a command inside a project's bound ULVO runtime.", "ulvo run [OPTIONS] [PROJECT_PATH] <COMMAND>...", [new("--keep-env", [], CommandOptionValueKind.Flag, "Preserve materialized ULVO runtime environment after exit."), new("--session", [], CommandOptionValueKind.String, "Associate execution with a ULVO session identifier."), new("--receipt-file", [], CommandOptionValueKind.File, "Write execution receipt JSON to file."), new("--execution-id", [], CommandOptionValueKind.String, "Explicit execution identifier."), new("--mode", [], CommandOptionValueKind.Enum, "ULVO execution mode.", ["auto", "runtime-only", "dependency-dependent", "build", "interactive-session", "persistent-app"]), jsonFlag], ["string"], CommandRiskLevel.Interactive, CommandKnowledgeProvenance.StaticCatalog, Examples: ["ulvo run . -- python -m pytest"]),
                new(["exec"], "Execute a command inside a ULVO-resolved tool/toolchain environment.", "ulvo exec [OPTIONS] <COMMAND>...", [new("--tool", [], CommandOptionValueKind.String, "Target ULVO-managed tool (e.g. python, node)."), new("--toolchain", [], CommandOptionValueKind.String, "Target ULVO-managed toolchain identifier."), jsonFlag], ["string"], CommandRiskLevel.Interactive, CommandKnowledgeProvenance.StaticCatalog, Examples: ["ulvo exec --tool python -- python --version"]),
                new(["env"], "Inspect or maintain ULVO language environments.", "ulvo env <status|audit|reclaim|prune|reclaim-plan>", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["env", "status"], "Show ULVO environment status.", "ulvo env status [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["env", "audit"], "Audit recorded ULVO environments (aliases: ls, list).", "ulvo env audit [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["env", "list"], "List ULVO environments (alias for ulvo env audit).", "ulvo env list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["env", "ls"], "List ULVO environments (alias for ulvo env audit).", "ulvo env ls [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["env", "reclaim-plan"], "Preview reclaimable ULVO environments (dry-run unless --apply).", "ulvo env reclaim-plan [--apply] [--json]", [new("--apply", [], CommandOptionValueKind.Flag, "Apply reclaim plan instead of dry-run.", Risk: CommandRiskLevel.Mutating), jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["env", "reclaim"], "Reclaim unused ULVO environments.", "ulvo env reclaim [--json]", [jsonFlag], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["env", "prune"], "Prune stale ULVO environments.", "ulvo env prune [--json]", [jsonFlag], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["inventory"], "Inspect local ULVO runtime inventory (alias: tools).", "ulvo inventory [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["tools"], "Inspect local ULVO runtime inventory (alias for inventory).", "ulvo tools [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["vault"], "Inspect or verify ULVO vault integrity.", "ulvo vault <status|verify>", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["toolchain", "list"], "List managed ULVO toolchains.", "ulvo toolchain list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["catalog"], "Browse available ULVO runtime catalog entries.", "ulvo catalog [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["resource"], "Inspect ULVO resource allocations.", "ulvo resource [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["cache"], "Inspect or clear ULVO caches.", "ulvo cache <list|status|history|clear>", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["cache", "list"], "List ULVO cache entries (alias: ls).", "ulvo cache list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["cache", "ls"], "List ULVO cache entries.", "ulvo cache ls [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["cache", "status"], "Show ULVO cache status.", "ulvo cache status [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["cache", "history"], "Show ULVO cache history.", "ulvo cache history [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["cache", "clear"], "Clear ULVO caches (alias: clean).", "ulvo cache clear [--json]", [jsonFlag], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["cache", "clean"], "Clear ULVO caches (alias for ulvo cache clear).", "ulvo cache clean [--json]", [jsonFlag], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["storage"], "Inspect ULVO vault storage usage.", "ulvo storage [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["status"], "Show compact ULVO status.", "ulvo status [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["logs"], "View ULVO operational logs.", "ulvo logs [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["gpu"], "Inspect detected GPU/CUDA runtime capabilities.", "ulvo gpu [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["doctor"], "Run ULVO diagnostic health checks.", "ulvo doctor [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["setup"], "Run initial ULVO workstation setup.", "ulvo setup", [], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["repair"], "Repair ULVO vault or shims.", "ulvo repair", [], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["migrate"], "Migrate ULVO metadata schema.", "ulvo migrate", [], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["agent"], "ULVO machine-readable agent interface.", "ulvo agent <subcommand>", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["ps"], "List ULVO-managed processes.", "ulvo ps [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["session"], "Inspect ULVO sessions.", "ulvo session [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog)
            ]);
    }

    private static CommandToolSpec BuildUtavo141Spec()
    {
        CommandOptionSpec jsonFlag = new("--json", [], CommandOptionValueKind.Flag, "Emit structured JSON output.");
        CommandOptionSpec dbPathOpt = new("--db-path", ["-d"], CommandOptionValueKind.File, "Override UTAVO SQLite database path.");
        CommandOptionSpec projectIdOpt = new("--project-id", [], CommandOptionValueKind.UtavoProjectId, "Registered UTAVO project ID.");
        CommandOptionSpec disposableDirOpt = new("--disposable-dir", [], CommandOptionValueKind.Directory, "Disposable working directory for dogfood execution.");

        // Static contract baseline grounded in verified UTAVO 1.4.1 CLI help; live availability and version come from ProviderKnowledgeDiscoveryService.
        return new CommandToolSpec(
            ToolId: "utavo",
            DisplayName: "UTAVO",
            Aliases: [],
            Priority: 1,
            Summary: "Universal Test and Verification Orchestrator — verification planning, dogfood qualification, approval-gated execution, and evidence authority.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                dbPathOpt,
                new("--version", ["-v"], CommandOptionValueKind.Flag, "Show UTAVO version."),
                new("--help", [], CommandOptionValueKind.Flag, "Show UTAVO help.")
            ],
            Subcommands:
            [
                new(["info"], "Display UTAVO version, database path, and provider metadata.", "utavo info", [], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["doctor"], "Run UTAVO diagnostic health checks and ULVO integration check.", "utavo doctor [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["inspect"], "Inspect a repository's test architecture and verification capabilities.", "utavo inspect <path> [--json]", [jsonFlag], ["directory"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["utavo inspect . --json"]),
                new(["suggest"], "Suggest verification suites for a repository.", "utavo suggest [path] [--json]", [jsonFlag], ["directory"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["project", "list"], "List registered UTAVO projects.", "utavo project list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["project", "add"], "Register a project directory in UTAVO.", "utavo project add <path> --name <name>", [new("--name", [], CommandOptionValueKind.String, "Display name for registered project."), jsonFlag], ["directory"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["project", "analyze"], "Analyze a registered project (read-only static discovery).", "utavo project analyze <project_id> [--json]", [jsonFlag], ["utavo_project"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["project", "show"], "Show details of a registered project.", "utavo project show <project_id> [--json]", [jsonFlag], ["utavo_project"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["dogfood"], "UTAVO v1.4.1 interactive/desktop dogfood qualification commands.", "utavo dogfood <capabilities|providers|run|run-list|run-show|scenario|...>", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "capabilities"], "Show available dogfood execution capabilities.", "utavo dogfood capabilities [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "providers"], "List available dogfood providers.", "utavo dogfood providers [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "run"], "Execute an approved dogfood scenario in a disposable directory.", "utavo dogfood run [--disposable-dir <path>] [--json] <scenario_id>", [disposableDirOpt, jsonFlag], ["string"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0", Examples: ["utavo dogfood run --disposable-dir .\\fixture --json <scenario_id>"]),
                new(["dogfood", "run-list"], "List dogfood runs.", "utavo dogfood run-list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "run-show"], "Show details of a dogfood run.", "utavo dogfood run-show <run_id> [--json]", [jsonFlag], ["string"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "run-status"], "Check status of a dogfood run.", "utavo dogfood run-status <run_id> [--json]", [jsonFlag], ["string"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "active-runs"], "List currently active dogfood runs.", "utavo dogfood active-runs [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "cancel"], "Cancel an active dogfood run.", "utavo dogfood cancel <run_id> [--json]", [jsonFlag], ["string"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "evidence"], "Inspect dogfood run evidence.", "utavo dogfood evidence <run_id> [--json]", [jsonFlag], ["string"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "compare"], "Compare two dogfood runs.", "utavo dogfood compare <run_a> <run_b> [--json]", [jsonFlag], ["string", "string"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "export"], "Export dogfood run evidence bundle.", "utavo dogfood export <run_id> [--json]", [jsonFlag], ["string"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "timeline"], "Show timeline of a dogfood run.", "utavo dogfood timeline <run_id> [--json]", [jsonFlag], ["string"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "audit"], "Audit dogfood run records.", "utavo dogfood audit [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "reattach"], "Reattach to a running dogfood session.", "utavo dogfood reattach <run_id>", [jsonFlag], ["string"], CommandRiskLevel.Interactive, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "reconcile"], "Reconcile stale or orphaned dogfood runs.", "utavo dogfood reconcile [--json]", [jsonFlag], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "scenario", "validate"], "Validate a dogfood scenario definition file.", "utavo dogfood scenario validate <file> [--json]", [jsonFlag], ["file"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "scenario", "register"], "Register a dogfood scenario definition.", "utavo dogfood scenario register <file> [--json]", [jsonFlag], ["file"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "scenario", "list"], "List registered dogfood scenarios.", "utavo dogfood scenario list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "scenario", "show"], "Show a registered dogfood scenario.", "utavo dogfood scenario show <scenario_id> [--json]", [jsonFlag], ["string"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["dogfood", "scenario", "approve"], "Approve a registered dogfood scenario for execution.", "utavo dogfood scenario approve <scenario_id> [--json]", [jsonFlag], ["string"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog, MinVersion: "1.4.0"),
                new(["verify", "plan"], "Compute a consolidated verification plan without executing suites.", "utavo verify plan <project_id> [--json]", [jsonFlag], ["utavo_project"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["utavo verify plan <project_id> --json"]),
                new(["verify", "run"], "Execute an explicitly approved verification plan.", "utavo verify run <project_id> --approve --plan-id <plan_id> [--json]", [new("--approve", [], CommandOptionValueKind.Flag, "Explicit approval gate required to execute verification."), new("--plan-id", [], CommandOptionValueKind.String, "Consolidated plan ID returned by utavo verify plan."), jsonFlag], ["utavo_project"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["verify", "list"], "List past verification runs for a project.", "utavo verify list --project-id <project_id> [--json]", [projectIdOpt, jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["verify", "show"], "Inspect a saved consolidated verification receipt.", "utavo verify show <receipt_id> [--json]", [jsonFlag], ["string"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["qualify", "classify"], "Classify a project's qualification profile.", "utavo qualify classify <project_id>", [jsonFlag], ["utavo_project"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["suite", "list"], "List verification suites.", "utavo suite list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["run", "list"], "List L4 execution runs.", "utavo run list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["def", "list"], "List verification definitions.", "utavo def list [--json]", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["provider"], "Inspect UTAVO execution providers.", "utavo provider <list|status>", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["workbench"], "Inspect or launch UTAVO workbench commands.", "utavo workbench <subcommand>", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["conclude"], "Conclude or summarize a verification run.", "utavo conclude <run_id>", [jsonFlag], ["string"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["security"], "Inspect UTAVO security/policy checks.", "utavo security", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["agent"], "UTAVO agent integration subcommands.", "utavo agent <subcommand>", [jsonFlag], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["mcp"], "UTAVO MCP server interface.", "utavo mcp", [], [], CommandRiskLevel.Interactive, CommandKnowledgeProvenance.StaticCatalog)
            ]);
    }

    private static CommandToolSpec BuildPowerShellSpec() =>
        new(
            ToolId: "pwsh",
            DisplayName: "PowerShell 7",
            Aliases: ["powershell"],
            Priority: 2,
            Summary: "PowerShell 7 cross-platform native shell with PSReadLine and ICommandPredictor support.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-NoProfile", [], CommandOptionValueKind.Flag, "Skip loading user PowerShell profiles."),
                new("-NonInteractive", [], CommandOptionValueKind.Flag, "Disable interactive prompts."),
                new("-Command", ["-c"], CommandOptionValueKind.String, "Execute a PowerShell command string.", MutuallyExclusiveGroup: "execmode"),
                new("-File", ["-f"], CommandOptionValueKind.File, "Execute a PowerShell script file.", MutuallyExclusiveGroup: "execmode"),
                new("-Version", ["-v"], CommandOptionValueKind.Flag, "Display PowerShell version.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildCmdSpec() =>
        new(
            ToolId: "cmd",
            DisplayName: "Windows Command Prompt",
            Aliases: [],
            Priority: 2,
            Summary: "Classic Windows Command Prompt (cmd.exe).",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/c", [], CommandOptionValueKind.String, "Run command and terminate.", MutuallyExclusiveGroup: "cmdmode"),
                new("/k", [], CommandOptionValueKind.String, "Run command and remain open.", MutuallyExclusiveGroup: "cmdmode"),
                new("/u", [], CommandOptionValueKind.Flag, "Output Unicode for internal commands.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildGitSpec() =>
        new(
            ToolId: "git",
            DisplayName: "Git",
            Aliases: [],
            Priority: 2,
            Summary: "Distributed version control system.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-C", [], CommandOptionValueKind.Directory, "Run as if git was started in <path>."),
                new("--version", [], CommandOptionValueKind.Flag, "Print git version.")
            ],
            Subcommands:
            [
                new(["status"], "Show working tree status.", "git status [-sb]", [new("-s", ["--short"], CommandOptionValueKind.Flag, "Short status format."), new("-b", ["--branch"], CommandOptionValueKind.Flag, "Show branch tracking info."), new("--porcelain", [], CommandOptionValueKind.Flag, "Machine-parseable output.")], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog, Examples: ["git status -sb"]),
                new(["diff"], "Show changes between commits or working tree.", "git diff [--stat] [--staged]", [new("--stat", [], CommandOptionValueKind.Flag, "Generate a diffstat."), new("--staged", ["--cached"], CommandOptionValueKind.Flag, "Show staged changes."), new("--name-only", [], CommandOptionValueKind.Flag, "Show only changed file names.")], ["path"], CommandRiskLevel.ReadOnly),
                new(["log"], "Show commit logs.", "git log --oneline -n 15", [new("--oneline", [], CommandOptionValueKind.Flag, "Compact single-line commits."), new("--graph", [], CommandOptionValueKind.Flag, "Draw ASCII branch graph."), new("-n", ["--max-count"], CommandOptionValueKind.Number, "Limit number of commits.")], [], CommandRiskLevel.ReadOnly),
                new(["branch"], "List, create, or manage branches.", "git branch [-a]", [new("-a", ["--all"], CommandOptionValueKind.Flag, "List local and remote branches."), new("-D", [], CommandOptionValueKind.Flag, "Force delete a branch.", Risk: CommandRiskLevel.Destructive)], [], CommandRiskLevel.ReadOnly),
                new(["checkout"], "Switch branches or restore working tree files.", "git checkout <branch>", [new("-b", [], CommandOptionValueKind.String, "Create and switch to new branch.")], ["branch"], CommandRiskLevel.Mutating),
                new(["switch"], "Switch branches cleanly.", "git switch <branch>", [new("-c", [], CommandOptionValueKind.String, "Create and switch to new branch.")], ["branch"], CommandRiskLevel.Mutating),
                new(["add"], "Stage file contents for commit.", "git add <path>", [new("-p", ["--patch"], CommandOptionValueKind.Flag, "Interactively stage hunks.")], ["path"], CommandRiskLevel.Mutating),
                new(["commit"], "Record changes to the repository.", "git commit -m <msg>", [new("-m", ["--message"], CommandOptionValueKind.String, "Commit message.")], [], CommandRiskLevel.Mutating),
                new(["reset"], "Reset current HEAD to specified state.", "git reset [--hard] <ref>", [new("--soft", [], CommandOptionValueKind.Flag, "Keep index and working tree.", MutuallyExclusiveGroup: "resetmode"), new("--hard", [], CommandOptionValueKind.Flag, "Discard all uncommitted changes.", MutuallyExclusiveGroup: "resetmode", Risk: CommandRiskLevel.Destructive)], [], CommandRiskLevel.Destructive),
                new(["clean"], "Remove untracked files from working tree.", "git clean -fd", [new("-n", ["--dry-run"], CommandOptionValueKind.Flag, "Show what would be removed without deleting."), new("-f", ["--force"], CommandOptionValueKind.Flag, "Force removal of untracked files.", Risk: CommandRiskLevel.Destructive)], [], CommandRiskLevel.Destructive)
            ]);

    private static CommandToolSpec BuildPythonSpec() =>
        new(
            ToolId: "python",
            DisplayName: "Python",
            Aliases: ["py", "python3"],
            Priority: 2,
            Summary: "Python interpreter and module runner.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-m", [], CommandOptionValueKind.String, "Run library module as a script (e.g. pytest, venv, pip).", MutuallyExclusiveGroup: "pymode"),
                new("-c", [], CommandOptionValueKind.String, "Execute inline Python code.", MutuallyExclusiveGroup: "pymode"),
                new("--version", ["-V"], CommandOptionValueKind.Flag, "Print Python version.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildNodeSpec() =>
        new(
            ToolId: "node",
            DisplayName: "Node.js",
            Aliases: [],
            Priority: 2,
            Summary: "Node.js JavaScript runtime.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("--version", ["-v"], CommandOptionValueKind.Flag, "Print Node.js version."),
                new("--check", ["-c"], CommandOptionValueKind.Flag, "Syntax check script without executing."),
                new("-e", ["--eval"], CommandOptionValueKind.String, "Evaluate JavaScript string.", Risk: CommandRiskLevel.Interactive)
            ],
            Subcommands: []);

    private static CommandToolSpec BuildNpmSpec() =>
        new(
            ToolId: "npm",
            DisplayName: "npm",
            Aliases: [],
            Priority: 2,
            Summary: "Node.js package manager and script runner.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("--version", ["-v"], CommandOptionValueKind.Flag, "Print npm version."),
                new("--help", ["-h"], CommandOptionValueKind.Flag, "Print npm help.")
            ],
            Subcommands:
            [
                new(["run"], "Run a script declared in package.json.", "npm run <script>", [], ["string"], CommandRiskLevel.Interactive, CommandKnowledgeProvenance.StaticCatalog),
                new(["test"], "Run package.json test script (executes project test code).", "npm test", [], [], CommandRiskLevel.Interactive, CommandKnowledgeProvenance.StaticCatalog),
                new(["install"], "Install project dependencies from package.json.", "npm install [package]", [], ["string"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["ci"], "Clean-install project dependencies from package-lock.json.", "npm ci", [], [], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["list"], "List installed packages in the current project.", "npm list [--depth <n>]", [new("--depth", [], CommandOptionValueKind.Number, "Max display depth of dependency tree.")], [], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog)
            ]);

    private static CommandToolSpec BuildDotnetSpec() =>
        new(
            ToolId: "dotnet",
            DisplayName: ".NET SDK",
            Aliases: [],
            Priority: 2,
            Summary: ".NET SDK CLI for building, testing, and running .NET projects.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("--info", [], CommandOptionValueKind.Flag, "Display .NET SDK and runtime info."),
                new("--version", [], CommandOptionValueKind.Flag, "Display active .NET SDK version.")
            ],
            Subcommands:
            [
                new(["build"], "Build a .NET project or solution.", "dotnet build [-c Release|Debug]", [new("-c", ["--configuration"], CommandOptionValueKind.Enum, "Build configuration.", ["Debug", "Release"]), new("--no-restore", [], CommandOptionValueKind.Flag, "Skip NuGet restore.")], ["path"], CommandRiskLevel.Mutating, Examples: ["dotnet build -c Release"]),
                new(["test"], "Run unit tests in a .NET project or solution (executes project test code).", "dotnet test [-c Release|Debug] [--filter <expr>]", [new("-c", ["--configuration"], CommandOptionValueKind.Enum, "Build configuration.", ["Debug", "Release"]), new("--no-build", [], CommandOptionValueKind.Flag, "Skip building before testing."), new("--filter", [], CommandOptionValueKind.String, "Filter test cases by expression."), new("--verbosity", ["-v"], CommandOptionValueKind.Enum, "Logger verbosity.", ["quiet", "minimal", "normal", "detailed"])], ["path"], CommandRiskLevel.Interactive, Examples: ["dotnet test -c Release --no-build"]),
                new(["run"], "Build and run a .NET project output.", "dotnet run [--project <path>]", [new("--project", [], CommandOptionValueKind.Path, "Path to project file."), new("-c", ["--configuration"], CommandOptionValueKind.Enum, "Build configuration.", ["Debug", "Release"])], [], CommandRiskLevel.Interactive),
                new(["clean"], "Clean build outputs.", "dotnet clean [-c Release|Debug]", [new("-c", ["--configuration"], CommandOptionValueKind.Enum, "Build configuration.", ["Debug", "Release"])], ["path"], CommandRiskLevel.Mutating),
                new(["restore"], "Restore NuGet dependencies.", "dotnet restore", [], ["path"], CommandRiskLevel.Mutating)
            ]);

    private static CommandToolSpec BuildNeovimSpec() =>
        new(
            ToolId: "nvim",
            DisplayName: "Neovim",
            Aliases: ["neovim"],
            Priority: 2,
            Summary: "Hyperextensible Vim-based native terminal editor.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-R", [], CommandOptionValueKind.Flag, "Open file in read-only mode."),
                new("--headless", [], CommandOptionValueKind.Flag, "Start without a UI."),
                new("--version", ["-v"], CommandOptionValueKind.Flag, "Print Neovim version.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildScoopSpec() =>
        new(
            ToolId: "scoop",
            DisplayName: "Scoop",
            Aliases: [],
            Priority: 3,
            Summary: "User-scoped Windows command-line installer.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [new("--version", ["-v"], CommandOptionValueKind.Flag, "Show Scoop version.")],
            Subcommands:
            [
                new(["list"], "List installed Scoop apps.", "scoop list", [], [], CommandRiskLevel.ReadOnly),
                new(["status"], "Show outdated Scoop apps.", "scoop status", [], [], CommandRiskLevel.ReadOnly),
                new(["search"], "Search configured Scoop buckets.", "scoop search <query>", [], ["string"], CommandRiskLevel.ReadOnly),
                new(["which"], "Locate a Scoop shim target.", "scoop which <command>", [], ["string"], CommandRiskLevel.ReadOnly),
                new(["uninstall"], "Uninstall a Scoop app.", "scoop uninstall <app>", [], ["string"], CommandRiskLevel.Destructive)
            ]);

    private static CommandToolSpec BuildWingetSpec() =>
        new(
            ToolId: "winget",
            DisplayName: "WinGet",
            Aliases: [],
            Priority: 3,
            Summary: "Windows Package Manager CLI (availability depends on host installation).",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [new("--version", ["-v"], CommandOptionValueKind.Flag, "Show WinGet version.")],
            Subcommands:
            [
                new(["list"], "List installed Windows packages.", "winget list --disable-interactivity", [new("--disable-interactivity", [], CommandOptionValueKind.Flag, "Disable interactive prompts.")], [], CommandRiskLevel.ReadOnly),
                new(["search"], "Search WinGet package repositories.", "winget search <query>", [], ["string"], CommandRiskLevel.ReadOnly),
                new(["upgrade"], "Check available package upgrades.", "winget upgrade", [], [], CommandRiskLevel.ReadOnly)
            ]);

    private static CommandToolSpec BuildRipgrepSpec() =>
        new(
            ToolId: "rg",
            DisplayName: "ripgrep",
            Aliases: [],
            Priority: 3,
            Summary: "Fast recursive text search respecting .gitignore.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("--line-number", ["-n"], CommandOptionValueKind.Flag, "Show line numbers."),
                new("--ignore-case", ["-i"], CommandOptionValueKind.Flag, "Case-insensitive search."),
                new("--files", [], CommandOptionValueKind.Flag, "List searchable files without reading contents.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildFdSpec() =>
        new(
            ToolId: "fd",
            DisplayName: "fd",
            Aliases: [],
            Priority: 3,
            Summary: "Fast file finder respecting .gitignore.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-e", ["--extension"], CommandOptionValueKind.String, "Filter by file extension."),
                new("-t", ["--type"], CommandOptionValueKind.Enum, "Filter by entry type.", ["f", "d", "l"])
            ],
            Subcommands: []);

    // Full-stack discovery foundation specs (Section 8 — availability resolved strictly per session PATH).
    private static CommandToolSpec BuildUvSpec() =>
        new(
            ToolId: "uv",
            DisplayName: "uv",
            Aliases: [],
            Priority: 2,
            Summary: "Fast Python package and project manager.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [new("--version", ["-V"], CommandOptionValueKind.Flag, "Display uv version.")],
            Subcommands:
            [
                new(["run"], "Run a command in the project environment.", "uv run <cmd>", [], ["string"], CommandRiskLevel.Interactive),
                new(["sync"], "Sync project dependencies.", "uv sync", [], [], CommandRiskLevel.Mutating),
                new(["venv"], "Create a virtual environment.", "uv venv [path]", [], ["directory"], CommandRiskLevel.Mutating),
                new(["pip", "list"], "List installed packages.", "uv pip list", [], [], CommandRiskLevel.ReadOnly)
            ]);

    private static CommandToolSpec BuildPipSpec() =>
        new(
            ToolId: "pip",
            DisplayName: "pip",
            Aliases: ["pip3"],
            Priority: 3,
            Summary: "Python package installer.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [new("--version", ["-V"], CommandOptionValueKind.Flag, "Show pip version and Python location.")],
            Subcommands:
            [
                new(["list"], "List installed Python packages.", "pip list", [], [], CommandRiskLevel.ReadOnly),
                new(["show"], "Show details about an installed package.", "pip show <package>", [], ["string"], CommandRiskLevel.ReadOnly),
                new(["install"], "Install Python packages.", "pip install <package>", [], ["string"], CommandRiskLevel.Mutating)
            ]);

    private static CommandToolSpec BuildJavaSpec() =>
        new(
            ToolId: "java",
            DisplayName: "Java",
            Aliases: [],
            Priority: 3,
            Summary: "Java runtime launcher.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [new("-version", ["--version"], CommandOptionValueKind.Flag, "Print Java runtime version.")],
            Subcommands: []);

    private static CommandToolSpec BuildMavenSpec() =>
        new(
            ToolId: "mvn",
            DisplayName: "Apache Maven",
            Aliases: [],
            Priority: 3,
            Summary: "Java build automation and dependency manager.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [new("--version", ["-v"], CommandOptionValueKind.Flag, "Display Maven version.")],
            Subcommands:
            [
                new(["test"], "Run Maven test phase.", "mvn test", [], [], CommandRiskLevel.ReadOnly),
                new(["package"], "Compile and package project artifact.", "mvn package", [], [], CommandRiskLevel.Mutating)
            ]);

    private static CommandToolSpec BuildGradleSpec() =>
        new(
            ToolId: "gradle",
            DisplayName: "Gradle",
            Aliases: [],
            Priority: 3,
            Summary: "JVM and multi-language build automation tool.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [new("--version", ["-v"], CommandOptionValueKind.Flag, "Print Gradle version.")],
            Subcommands:
            [
                new(["tasks"], "List available Gradle tasks.", "gradle tasks", [], [], CommandRiskLevel.ReadOnly),
                new(["test"], "Run Gradle test suite.", "gradle test", [], [], CommandRiskLevel.ReadOnly),
                new(["build"], "Assemble and test project.", "gradle build", [], [], CommandRiskLevel.Mutating)
            ]);

    private static CommandToolSpec BuildCargoSpec() =>
        new(
            ToolId: "cargo",
            DisplayName: "Cargo",
            Aliases: [],
            Priority: 3,
            Summary: "Rust package manager and build tool.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [new("--version", ["-V"], CommandOptionValueKind.Flag, "Print Cargo version.")],
            Subcommands:
            [
                new(["check"], "Analyze package without producing binaries.", "cargo check", [], [], CommandRiskLevel.ReadOnly),
                new(["test"], "Execute Rust unit and integration tests.", "cargo test", [], [], CommandRiskLevel.ReadOnly),
                new(["build"], "Compile Rust package.", "cargo build [--release]", [new("--release", ["-r"], CommandOptionValueKind.Flag, "Build optimized release artifact.")], [], CommandRiskLevel.Mutating)
            ]);

    private static CommandToolSpec BuildGoSpec() =>
        new(
            ToolId: "go",
            DisplayName: "Go",
            Aliases: [],
            Priority: 3,
            Summary: "Go language toolchain.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [],
            Subcommands:
            [
                new(["version"], "Print Go version.", "go version", [], [], CommandRiskLevel.ReadOnly),
                new(["test"], "Run Go tests.", "go test ./...", [], ["path"], CommandRiskLevel.ReadOnly),
                new(["build"], "Compile Go packages.", "go build ./...", [], ["path"], CommandRiskLevel.Mutating)
            ]);

    private static CommandToolSpec BuildDockerSpec() =>
        new(
            ToolId: "docker",
            DisplayName: "Docker",
            Aliases: [],
            Priority: 3,
            Summary: "Container runtime and image CLI.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions: [new("--version", ["-v"], CommandOptionValueKind.Flag, "Print Docker CLI version.")],
            Subcommands:
            [
                new(["ps"], "List running containers.", "docker ps [-a]", [new("-a", ["--all"], CommandOptionValueKind.Flag, "Show all containers.")], [], CommandRiskLevel.ReadOnly),
                new(["images"], "List local container images.", "docker images", [], [], CommandRiskLevel.ReadOnly),
                new(["compose", "ps"], "List Compose services.", "docker compose ps", [], [], CommandRiskLevel.ReadOnly)
            ]);

    private static CommandToolSpec BuildWslSpec() =>
        new(
            ToolId: "wsl",
            DisplayName: "WSL",
            Aliases: [],
            Priority: 3,
            Summary: "Windows Subsystem for Linux CLI.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("--status", [], CommandOptionValueKind.Flag, "Show WSL status."),
                new("--list", ["-l"], CommandOptionValueKind.Flag, "List installed Linux distributions."),
                new("--version", ["-v"], CommandOptionValueKind.Flag, "Display WSL version information.")
            ],
            Subcommands: []);

    // =========================================================================
    // R8.3 Windows System Utilities (Microsoft Learn command reference)
    // =========================================================================

    private static CommandToolSpec BuildShutdownSpec()
    {
        // Authoritative grammar: https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/shutdown
        // /l is standalone only; /hybrid requires /s; /o requires /r; /p is local immediate power-off (no /t or /m);
        // /t accepts 0..315360000 seconds (default 30); /f forces app close (Destructive, never auto-appended).
        const string modeGroup = "shutdown-mode";
        return new CommandToolSpec(
            ToolId: "shutdown",
            DisplayName: "Windows Shutdown",
            Aliases: ["shutdown.exe"],
            Priority: 3,
            Summary: "Shut down, restart, log off, hibernate, or abort a scheduled Windows shutdown.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/s", [], CommandOptionValueKind.Flag, "Shut down the computer.", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Destructive),
                new("/r", [], CommandOptionValueKind.Flag, "Full shutdown and restart the computer.", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Destructive),
                new("/a", [], CommandOptionValueKind.Flag, "Abort a pending system shutdown.", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Mutating, IncompatibleWith: ["/t", "/f", "/c", "/d", "/hybrid", "/o"]),
                new("/h", [], CommandOptionValueKind.Flag, "Hibernate the local computer.", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Mutating, IncompatibleWith: ["/t", "/f", "/c", "/m", "/fw", "/hybrid", "/o"]),
                new("/l", [], CommandOptionValueKind.Flag, "Log off the current user (standalone only).", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Mutating, IncompatibleWith: ["/t", "/f", "/c", "/m", "/d", "/fw", "/hybrid", "/o"]),
                new("/p", [], CommandOptionValueKind.Flag, "Turn off the local computer with no time-out or warning.", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Destructive, IncompatibleWith: ["/t", "/m", "/c", "/fw", "/hybrid", "/o"]),
                new("/g", [], CommandOptionValueKind.Flag, "Full shutdown and restart, restarting registered applications.", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Destructive),
                new("/sg", [], CommandOptionValueKind.Flag, "Shut down and restart registered applications on next boot.", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Destructive),
                new("/e", [], CommandOptionValueKind.Flag, "Document the reason for an unexpected shutdown.", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Mutating, IncompatibleWith: ["/t", "/f", "/hybrid", "/o", "/fw"]),
                new("/i", [], CommandOptionValueKind.Flag, "Display the Remote Shutdown Dialog GUI (must be first option).", MutuallyExclusiveGroup: modeGroup, Risk: CommandRiskLevel.Interactive, IncompatibleWith: ["/t", "/f", "/c", "/m", "/d", "/fw", "/hybrid", "/o"]),
                new("/t", [], CommandOptionValueKind.Number, "Set time-out period before shutdown in seconds (0-315360000; default 30). Note: on Windows, a positive /t value (> 0) implies /f (forced closure of running applications without forewarning).", Risk: CommandRiskLevel.Mutating, IncompatibleWith: ["/l", "/p", "/h", "/a", "/i", "/e"]),
                new("/c", [], CommandOptionValueKind.String, "Comment on the reason for restart or shutdown (max 512 chars).", Risk: CommandRiskLevel.ReadOnly, IncompatibleWith: ["/l", "/p", "/h", "/a", "/i"]),
                new("/hybrid", [], CommandOptionValueKind.Flag, "Perform a shutdown and prepare for fast startup (requires /s).", Risk: CommandRiskLevel.Mutating, RequiresAnyOf: ["/s"], IncompatibleWith: ["/r", "/l", "/p", "/h", "/a", "/i", "/g", "/sg", "/e"]),
                new("/o", [], CommandOptionValueKind.Flag, "Go to the advanced boot options menu and restart (requires /r).", Risk: CommandRiskLevel.Mutating, RequiresAnyOf: ["/r"], IncompatibleWith: ["/s", "/l", "/p", "/h", "/a", "/i", "/g", "/sg", "/e"]),
                new("/fw", [], CommandOptionValueKind.Flag, "Combine with a shutdown option to boot to firmware UI on next boot.", Risk: CommandRiskLevel.Mutating, IncompatibleWith: ["/l", "/p", "/h", "/i", "/e"]),
                new("/m", [], CommandOptionValueKind.String, "Specify target remote computer (\\\\computername).", Risk: CommandRiskLevel.Mutating, IncompatibleWith: ["/l", "/p", "/h", "/i"]),
                new("/d", [], CommandOptionValueKind.String, "Provide reason code for restart or shutdown ([p|u:]xx:yy).", Risk: CommandRiskLevel.ReadOnly, IncompatibleWith: ["/l", "/a", "/i"]),
                new("/f", [], CommandOptionValueKind.Flag, "Force running applications to close without forewarning users.", Risk: CommandRiskLevel.Destructive, IncompatibleWith: ["/l", "/h", "/a", "/i", "/e"]),
                new("/?", [], CommandOptionValueKind.Flag, "Display shutdown usage help.", Risk: CommandRiskLevel.ReadOnly)
            ],
            Subcommands: []);
    }

    private static CommandToolSpec BuildIpconfigSpec() =>
        new(
            ToolId: "ipconfig",
            DisplayName: "IPConfig",
            Aliases: ["ipconfig.exe"],
            Priority: 3,
            Summary: "Display and manage Windows TCP/IP network configuration.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/all", [], CommandOptionValueKind.Flag, "Display full TCP/IP configuration information."),
                new("/displaydns", [], CommandOptionValueKind.Flag, "Display contents of the DNS Resolver Cache."),
                new("/flushdns", [], CommandOptionValueKind.Flag, "Purge the DNS Resolver cache.", Risk: CommandRiskLevel.Mutating),
                new("/release", [], CommandOptionValueKind.Flag, "Release the IPv4 address for the specified adapter.", Risk: CommandRiskLevel.Mutating),
                new("/renew", [], CommandOptionValueKind.Flag, "Renew the IPv4 address for the specified adapter.", Risk: CommandRiskLevel.Mutating),
                new("/registerdns", [], CommandOptionValueKind.Flag, "Refresh all DHCP leases and re-register DNS names.", Risk: CommandRiskLevel.Mutating),
                new("/?", [], CommandOptionValueKind.Flag, "Display ipconfig usage help.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildNetstatSpec() =>
        new(
            ToolId: "netstat",
            DisplayName: "Netstat",
            Aliases: ["netstat.exe"],
            Priority: 3,
            Summary: "Display active TCP connections, listening ports, and network statistics.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-a", [], CommandOptionValueKind.Flag, "Display all connections and listening ports."),
                new("-n", [], CommandOptionValueKind.Flag, "Display addresses and port numbers in numerical form."),
                new("-o", [], CommandOptionValueKind.Flag, "Display the owning process ID associated with each connection."),
                new("-b", [], CommandOptionValueKind.Flag, "Display the executable involved in creating each connection (requires elevation)."),
                new("-p", [], CommandOptionValueKind.Enum, "Show connections for the specified protocol.", AllowedValues: ["TCP", "UDP", "TCPv6", "UDPv6"]),
                new("-r", [], CommandOptionValueKind.Flag, "Display the routing table."),
                new("-s", [], CommandOptionValueKind.Flag, "Display per-protocol statistics."),
                new("-e", [], CommandOptionValueKind.Flag, "Display Ethernet statistics.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildTasklistSpec() =>
        new(
            ToolId: "tasklist",
            DisplayName: "Tasklist",
            Aliases: ["tasklist.exe"],
            Priority: 3,
            Summary: "Display currently running local or remote Windows processes.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/fi", [], CommandOptionValueKind.String, "Display processes matching a filter expression (e.g. \"IMAGENAME eq pwsh.exe\")."),
                new("/fo", [], CommandOptionValueKind.Enum, "Specify output format.", AllowedValues: ["TABLE", "LIST", "CSV"]),
                new("/svc", [], CommandOptionValueKind.Flag, "Display services hosted in each process."),
                new("/m", [], CommandOptionValueKind.String, "List tasks using the given module/DLL pattern."),
                new("/v", [], CommandOptionValueKind.Flag, "Display verbose task information."),
                new("/nh", [], CommandOptionValueKind.Flag, "Suppress column header in output."),
                new("/?", [], CommandOptionValueKind.Flag, "Display tasklist usage help.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildTaskkillSpec() =>
        new(
            ToolId: "taskkill",
            DisplayName: "Taskkill",
            Aliases: ["taskkill.exe"],
            Priority: 3,
            Summary: "End one or more Windows tasks or processes by process ID (PID) or image name.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/pid", [], CommandOptionValueKind.Number, "Specify the PID of the process to terminate.", Repeatable: true, Risk: CommandRiskLevel.Mutating),
                new("/im", [], CommandOptionValueKind.String, "Specify the image name of the process to terminate (e.g. notepad.exe).", Repeatable: true, Risk: CommandRiskLevel.Mutating),
                new("/fi", [], CommandOptionValueKind.String, "Apply a filter to select target processes.", Repeatable: true, Risk: CommandRiskLevel.Mutating),
                new("/t", [], CommandOptionValueKind.Flag, "Terminate the specified process and any child processes started by it (tree kill).", Risk: CommandRiskLevel.Destructive),
                new("/f", [], CommandOptionValueKind.Flag, "Forcefully terminate the process(es) without graceful shutdown prompt.", Risk: CommandRiskLevel.Destructive),
                new("/?", [], CommandOptionValueKind.Flag, "Display taskkill usage help.", Risk: CommandRiskLevel.ReadOnly)
            ],
            Subcommands: []);

    private static CommandToolSpec BuildScSpec() =>
        new(
            ToolId: "sc",
            DisplayName: "Service Control (sc.exe)",
            Aliases: ["sc.exe"],
            Priority: 3,
            Summary: "Communicate with the Windows Service Control Manager (SCM) to inspect or manage services.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/?", [], CommandOptionValueKind.Flag, "Display sc.exe usage help.", Risk: CommandRiskLevel.ReadOnly)
            ],
            Subcommands:
            [
                new(["query"], "Query the current status of a Windows service or enumerate services.", "sc query [serviceName]", [], ["serviceName"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["queryex"], "Query extended status (including PID and flags) for a Windows service.", "sc queryex [serviceName]", [], ["serviceName"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["qc"], "Query configuration details (binary path, start type, account) for a Windows service.", "sc qc <serviceName>", [], ["serviceName"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["qdescription"], "Query the description string of a Windows service.", "sc qdescription <serviceName>", [], ["serviceName"], CommandRiskLevel.ReadOnly, CommandKnowledgeProvenance.StaticCatalog),
                new(["start"], "Start a stopped Windows service (typically requires elevation).", "sc start <serviceName>", [], ["serviceName"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["stop"], "Send a STOP request to a running Windows service (typically requires elevation).", "sc stop <serviceName>", [], ["serviceName"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["config"], "Modify a Windows service configuration (typically requires elevation).", "sc config <serviceName> [options]", [], ["serviceName"], CommandRiskLevel.Mutating, CommandKnowledgeProvenance.StaticCatalog),
                new(["delete"], "Delete a Windows service registration from the Service Control Manager.", "sc delete <serviceName>", [], ["serviceName"], CommandRiskLevel.Destructive, CommandKnowledgeProvenance.StaticCatalog)
            ]);

    private static CommandToolSpec BuildPowercfgSpec() =>
        new(
            ToolId: "powercfg",
            DisplayName: "PowerCfg",
            Aliases: ["powercfg.exe"],
            Priority: 3,
            Summary: "Inspect and manage Windows power schemes, sleep states, and battery diagnostics.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/list", ["/l"], CommandOptionValueKind.Flag, "List all power schemes in the current user environment.", Risk: CommandRiskLevel.ReadOnly),
                new("/getactivescheme", [], CommandOptionValueKind.Flag, "Retrieve the currently active power scheme GUID and name.", Risk: CommandRiskLevel.ReadOnly),
                new("/query", ["/q"], CommandOptionValueKind.String, "Display the contents of a specified power scheme.", Risk: CommandRiskLevel.ReadOnly),
                new("/a", ["/availablesleepstates"], CommandOptionValueKind.Flag, "Report the sleep states available on the system.", Risk: CommandRiskLevel.ReadOnly),
                new("/batteryreport", [], CommandOptionValueKind.Flag, "Generate a detailed HTML battery usage report.", Risk: CommandRiskLevel.Mutating),
                new("/energy", [], CommandOptionValueKind.Flag, "Analyze the system for common energy-efficiency and battery life problems (requires elevation).", Risk: CommandRiskLevel.Mutating),
                new("/requests", [], CommandOptionValueKind.Flag, "Enumerate application and driver power requests preventing sleep (requires elevation).", Risk: CommandRiskLevel.ReadOnly),
                new("/setactive", ["/s"], CommandOptionValueKind.String, "Make the specified power scheme GUID active on the system.", Risk: CommandRiskLevel.Mutating),
                new("/?", [], CommandOptionValueKind.Flag, "Display powercfg usage help.", Risk: CommandRiskLevel.ReadOnly)
            ],
            Subcommands: []);

    private static CommandToolSpec BuildRobocopySpec() =>
        new(
            ToolId: "robocopy",
            DisplayName: "Robocopy",
            Aliases: ["robocopy.exe"],
            Priority: 3,
            Summary: "Robust Windows file and directory copy utility.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/e", [], CommandOptionValueKind.Flag, "Copy subdirectories, including empty ones.", Risk: CommandRiskLevel.Mutating),
                new("/l", [], CommandOptionValueKind.Flag, "List only — do not copy, timestamp, or delete any files (dry run).", Risk: CommandRiskLevel.ReadOnly),
                new("/z", [], CommandOptionValueKind.Flag, "Copy files in restartable mode.", Risk: CommandRiskLevel.Mutating),
                new("/mt", [], CommandOptionValueKind.Flag, "Do multi-threaded copies (default 8 threads).", Risk: CommandRiskLevel.Mutating),
                new("/xd", [], CommandOptionValueKind.Directory, "Exclude directories matching given names/paths.", Repeatable: true),
                new("/xf", [], CommandOptionValueKind.String, "Exclude files matching given names/wildcards.", Repeatable: true),
                new("/np", [], CommandOptionValueKind.Flag, "No progress — do not display percentage copied."),
                new("/nfl", [], CommandOptionValueKind.Flag, "No file list — do not log file names."),
                new("/ndl", [], CommandOptionValueKind.Flag, "No directory list — do not log directory names."),
                new("/mir", [], CommandOptionValueKind.Flag, "Mirror a directory tree (DELETES extra files at destination!).", Risk: CommandRiskLevel.Destructive),
                new("/?", [], CommandOptionValueKind.Flag, "Display robocopy usage help.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildPingSpec() =>
        new(
            ToolId: "ping",
            DisplayName: "Ping",
            Aliases: ["ping.exe"],
            Priority: 3,
            Summary: "Verify IP-level connectivity to another TCP/IP host.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-n", [], CommandOptionValueKind.Number, "Number of echo requests to send."),
                new("-w", [], CommandOptionValueKind.Number, "Timeout in milliseconds to wait for each reply."),
                new("-l", [], CommandOptionValueKind.Number, "Send buffer size in bytes."),
                new("-4", [], CommandOptionValueKind.Flag, "Force using IPv4.", MutuallyExclusiveGroup: "ip-version"),
                new("-6", [], CommandOptionValueKind.Flag, "Force using IPv6.", MutuallyExclusiveGroup: "ip-version"),
                new("-a", [], CommandOptionValueKind.Flag, "Resolve addresses to hostnames."),
                new("-t", [], CommandOptionValueKind.Flag, "Ping the specified host until stopped.", Risk: CommandRiskLevel.Interactive)
            ],
            Subcommands: []);

    private static CommandToolSpec BuildWhereSpec() =>
        new(
            ToolId: "where",
            DisplayName: "Where",
            Aliases: ["where.exe"],
            Priority: 3,
            Summary: "Locate files matching a search pattern along PATH or a directory.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/r", [], CommandOptionValueKind.Directory, "Recursively search starting from the specified directory."),
                new("/q", [], CommandOptionValueKind.Flag, "Quiet mode — return exit code without displaying files."),
                new("/f", [], CommandOptionValueKind.Flag, "Display matched filenames in double quotes."),
                new("/t", [], CommandOptionValueKind.Flag, "Display file size, last modified date, and time."),
                new("/?", [], CommandOptionValueKind.Flag, "Display where usage help.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildSysteminfoSpec() =>
        new(
            ToolId: "systeminfo",
            DisplayName: "Systeminfo",
            Aliases: ["systeminfo.exe"],
            Priority: 3,
            Summary: "Display detailed Windows OS, hardware, and hotfix configuration.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/fo", [], CommandOptionValueKind.Enum, "Specify output format.", AllowedValues: ["TABLE", "LIST", "CSV"]),
                new("/nh", [], CommandOptionValueKind.Flag, "Suppress column header in output."),
                new("/?", [], CommandOptionValueKind.Flag, "Display systeminfo usage help.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildWhoamiSpec() =>
        new(
            ToolId: "whoami",
            DisplayName: "Whoami",
            Aliases: ["whoami.exe"],
            Priority: 3,
            Summary: "Display current user, group, and privilege information.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/all", [], CommandOptionValueKind.Flag, "Display current user name, groups, and privileges."),
                new("/user", [], CommandOptionValueKind.Flag, "Display current user name and SID."),
                new("/groups", [], CommandOptionValueKind.Flag, "Display group membership for the current user."),
                new("/priv", [], CommandOptionValueKind.Flag, "Display security privileges of the current user."),
                new("/fo", [], CommandOptionValueKind.Enum, "Specify output format.", AllowedValues: ["TABLE", "LIST", "CSV"]),
                new("/?", [], CommandOptionValueKind.Flag, "Display whoami usage help.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildFindstrSpec() =>
        new(
            ToolId: "findstr",
            DisplayName: "Findstr",
            Aliases: ["findstr.exe"],
            Priority: 3,
            Summary: "Search for text patterns in files.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("/i", [], CommandOptionValueKind.Flag, "Case-insensitive search."),
                new("/s", [], CommandOptionValueKind.Flag, "Search current directory and all subdirectories."),
                new("/n", [], CommandOptionValueKind.Flag, "Print the line number before each matching line."),
                new("/r", [], CommandOptionValueKind.Flag, "Use search strings as regular expressions."),
                new("/l", [], CommandOptionValueKind.Flag, "Use search strings literally."),
                new("/v", [], CommandOptionValueKind.Flag, "Print only lines that do not contain a match."),
                new("/m", [], CommandOptionValueKind.Flag, "Print only the filename if a file contains a match."),
                new("/?", [], CommandOptionValueKind.Flag, "Display findstr usage help.")
            ],
            Subcommands: []);

    // =========================================================================
    // R8.3 Core PowerShell Cmdlets
    // =========================================================================

    private static CommandToolSpec BuildGetChildItemSpec() =>
        new(
            ToolId: "Get-ChildItem",
            DisplayName: "Get-ChildItem",
            Aliases: ["gci", "dir", "ls"],
            Priority: 2,
            Summary: "List files and directories in one or more locations.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-Path", [], CommandOptionValueKind.Path, "Path to one or more locations."),
                new("-Filter", [], CommandOptionValueKind.String, "Provider-level wildcard filter (e.g. *.cs)."),
                new("-Recurse", [], CommandOptionValueKind.Flag, "List items in subdirectories recursively."),
                new("-Force", [], CommandOptionValueKind.Flag, "Include hidden and system items."),
                new("-File", [], CommandOptionValueKind.Flag, "Return files only.", MutuallyExclusiveGroup: "gci-kind"),
                new("-Directory", [], CommandOptionValueKind.Flag, "Return directories only.", MutuallyExclusiveGroup: "gci-kind"),
                new("-Depth", [], CommandOptionValueKind.Number, "Maximum recursion depth."),
                new("-Name", [], CommandOptionValueKind.Flag, "Return only the names of items.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildGetProcessSpec() =>
        new(
            ToolId: "Get-Process",
            DisplayName: "Get-Process",
            Aliases: ["gps", "ps"],
            Priority: 2,
            Summary: "List processes running on the local computer.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-Name", [], CommandOptionValueKind.String, "Process name or wildcard pattern."),
                new("-Id", [], CommandOptionValueKind.Number, "Process ID (PID)."),
                new("-FileVersionInfo", [], CommandOptionValueKind.Flag, "Get file version information for the program."),
                new("-Module", [], CommandOptionValueKind.Flag, "List loaded modules for the process.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildSelectStringSpec() =>
        new(
            ToolId: "Select-String",
            DisplayName: "Select-String",
            Aliases: ["sls"],
            Priority: 2,
            Summary: "Search for text and regex patterns in strings and files.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-Pattern", [], CommandOptionValueKind.String, "Text or regular expression pattern to search for."),
                new("-Path", [], CommandOptionValueKind.Path, "Path to files to search."),
                new("-SimpleMatch", [], CommandOptionValueKind.Flag, "Perform a literal (non-regex) match."),
                new("-CaseSensitive", [], CommandOptionValueKind.Flag, "Make the match case-sensitive."),
                new("-Context", [], CommandOptionValueKind.Number, "Capture specified lines before and after each match."),
                new("-List", [], CommandOptionValueKind.Flag, "Return only the first match in each input file."),
                new("-NotMatch", [], CommandOptionValueKind.Flag, "Find text that does not match the specified pattern.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildTestNetConnectionSpec() =>
        new(
            ToolId: "Test-NetConnection",
            DisplayName: "Test-NetConnection",
            Aliases: ["tnc"],
            Priority: 2,
            Summary: "Display diagnostic information for a network connection or TCP port.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-ComputerName", [], CommandOptionValueKind.String, "Target hostname or IP address."),
                new("-Port", [], CommandOptionValueKind.Number, "TCP port number to test."),
                new("-InformationLevel", [], CommandOptionValueKind.Enum, "Detail level of output.", AllowedValues: ["Detailed", "Quiet"]),
                new("-TraceRoute", [], CommandOptionValueKind.Flag, "Trace the route to the remote host.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildGetServiceSpec() =>
        new(
            ToolId: "Get-Service",
            DisplayName: "Get-Service",
            Aliases: ["gsv"],
            Priority: 2,
            Summary: "Get Windows services on the local computer.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-Name", [], CommandOptionValueKind.String, "Service name or wildcard pattern."),
                new("-DisplayName", [], CommandOptionValueKind.String, "Service display name or wildcard pattern."),
                new("-DependentServices", [], CommandOptionValueKind.Flag, "Get services that depend on the specified service."),
                new("-RequiredServices", [], CommandOptionValueKind.Flag, "Get services that the specified service requires.")
            ],
            Subcommands: []);

    private static CommandToolSpec BuildGetContentSpec() =>
        new(
            ToolId: "Get-Content",
            DisplayName: "Get-Content",
            Aliases: ["gc", "cat"],
            Priority: 2,
            Summary: "Read the contents of a file.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-Path", [], CommandOptionValueKind.File, "Path to the file to read."),
                new("-Tail", [], CommandOptionValueKind.Number, "Return the last N lines of the file."),
                new("-TotalCount", [], CommandOptionValueKind.Number, "Return the first N lines of the file."),
                new("-Raw", [], CommandOptionValueKind.Flag, "Return the file as a single string."),
                new("-Wait", [], CommandOptionValueKind.Flag, "Keep the file open and stream new lines.", Risk: CommandRiskLevel.Interactive)
            ],
            Subcommands: []);

    private static CommandToolSpec BuildMeasureObjectSpec() =>
        new(
            ToolId: "Measure-Object",
            DisplayName: "Measure-Object",
            Aliases: ["measure"],
            Priority: 3,
            Summary: "Calculate numeric properties or count lines, words, and characters.",
            VerifiedVersion: null,
            Availability: CommandAvailabilityState.Unknown,
            Provenance: CommandKnowledgeProvenance.StaticCatalog,
            GlobalOptions:
            [
                new("-Property", [], CommandOptionValueKind.String, "Property name to measure."),
                new("-Sum", [], CommandOptionValueKind.Flag, "Display the sum of values."),
                new("-Average", [], CommandOptionValueKind.Flag, "Display the average of values."),
                new("-Maximum", [], CommandOptionValueKind.Flag, "Display the maximum value."),
                new("-Minimum", [], CommandOptionValueKind.Flag, "Display the minimum value."),
                new("-Line", [], CommandOptionValueKind.Flag, "Count lines in text input."),
                new("-Word", [], CommandOptionValueKind.Flag, "Count words in text input."),
                new("-Character", [], CommandOptionValueKind.Flag, "Count characters in text input.")
            ],
            Subcommands: []);
}
