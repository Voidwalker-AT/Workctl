using System.Diagnostics;
using WorkCtlNext.Assistant;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;
using WorkCtlNext.TerminalEngine;

namespace WorkCtlNext.Core;

public sealed record DispatchOutcome(
    int ExitCode,
    CapabilityEnvelope<object?> Envelope);

public sealed record CompactProjectItem(
    string Id,
    string Name,
    string Path,
    string Category,
    string Status,
    bool Accessible,
    string Environment,
    IReadOnlyList<string> Actions);

public sealed record ProjectsPayload(
    int TotalMatched,
    int Returned,
    bool NormalizedFromSingleObject,
    IReadOnlyList<object> Items);

public sealed record LiveWindowContextInfo(
    bool Available,
    string Scope,
    string Reason);

public sealed record ProjectContextPayload(
    object Project,
    IReadOnlyList<ProjectActionSummary> Actions,
    UlvoProjectInspection? Runtime,
    IReadOnlyList<ToolAvailability> Tools,
    string Note,
    LiveWindowContextInfo? LiveWindowContext = null);

public sealed record GeneralContextPayload(
    string CurrentDirectory,
    MachineSnapshot Machine,
    ProviderStatus WsctlStatus,
    ProjectSummary? DetectedProject,
    UlvoStatusSummary Ulvo,
    IReadOnlyList<ToolAvailability> Tools,
    IReadOnlyList<SuggestionItem> Suggestions,
    ErrorDetail? WsctlError = null,
    LiveWindowContextInfo? LiveWindowContext = null);

public sealed record HealthPayload(
    string OverallStatus,
    MachineSnapshot Machine,
    WsctlHealthSnapshot Wsctl,
    UlvoStatusSummary Ulvo);

/// <summary>
/// Single command/capability dispatcher shared by BOTH Agent CLI and Human TUI.
/// Enforces Phase 1 RiskClassification.ReadOnly gate identically across all callers.
/// </summary>
public sealed class CapabilityDispatcher
{
    public const RiskClassification Phase1MaxAllowedRisk = RiskClassification.ReadOnly;

    private static readonly HashSet<string> KnownMutatingCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "fs.mkdir", "fs.copy", "fs.move", "fs.rename", "fs.delete", "tasks.terminate",
        "proc.stop", "proc.kill", "proc.priority", "port.free", "svc.start", "svc.stop", "svc.restart"
    };

    private static readonly HashSet<string> GuardedSystemControlCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        "power.mode.qualify",
        "proc.stop", "proc.kill", "proc.priority", "port.free", "svc.start", "svc.stop", "svc.restart"
    };

    public WorkctlPathsConfig Config { get; }
    public IProcessRunner Runner { get; }
    public DispatcherPolicyMode PolicyMode { get; }
    public WindowsMachineProvider Machine { get; }
    public WindowsTelemetryProvider Telemetry { get; }
    internal Func<bool, bool, IPowerModeMutationProvider>? PowerModeProviderFactoryForTests { get; set; }
    internal IPowerModeInteractionHost? PowerModeInteractionHostForTests { get; set; }
    internal Func<bool>? PowerAcOnlineCheckForTests { get; set; }
    public ProcessTerminationService ProcessTermination { get; }
    public SystemMutationService SystemMutation { get; }
    public NativeServiceControlService ServiceControl { get; }
    public WsctlProvider Wsctl { get; }
    public UlvoProvider Ulvo { get; }
    public UtavoProvider Utavo { get; }
    public PackageProvider Packages { get; }
    public GitProvider Git { get; }
    public FileSystemService FileSystem { get; }
    public CapabilityRegistry Registry { get; }
    public ISuggestionRanker Suggestions { get; }
    public StructuredCompletionService StructuredCompletion { get; }
    public ProviderKnowledgeDiscoveryService ProviderDiscovery { get; }
    public SharedIntelligenceService SharedIntelligence { get; }

    public CapabilityDispatcher(
        WorkctlPathsConfig config,
        IProcessRunner runner,
        ISuggestionRanker? suggestionRanker = null,
        DispatcherPolicyMode policyMode = DispatcherPolicyMode.ReadOnly,
        FileSystemService? fileSystem = null,
        GitProvider? gitProvider = null,
        WindowsTelemetryProvider? telemetryProvider = null,
        SystemMutationService? systemMutation = null,
        NativeServiceControlService? serviceControl = null)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        Runner = runner ?? throw new ArgumentNullException(nameof(runner));

        PolicyMode = policyMode;
        Machine = new WindowsMachineProvider();
        Telemetry = telemetryProvider ?? new WindowsTelemetryProvider(Config, runner);
        ProcessTermination = new ProcessTerminationService(Telemetry);
        SystemMutation = systemMutation ?? new SystemMutationService();
        ServiceControl = serviceControl ?? new NativeServiceControlService();
        Wsctl = new WsctlProvider(runner, config);
        Ulvo = new UlvoProvider(runner, config);
        Utavo = new UtavoProvider(runner);
        Packages = new PackageProvider(runner, config);
        Git = gitProvider ?? new GitProvider(config, runner);
        FileSystem = fileSystem ?? new FileSystemService(config);
        Suggestions = suggestionRanker ?? new DeterministicSuggestionRanker();
        StructuredCompletion = new StructuredCompletionService(
            pidHintsProvider: () => Telemetry.GetCachedPidHints(),
            portHintsProvider: () => Telemetry.GetCachedPortHints(),
            serviceHintsProvider: () => Telemetry.GetCachedServiceHints(),
            gpuHintsProvider: () => Telemetry.GetCachedGpuAdapterHints(),
            netInterfaceHintsProvider: () => Telemetry.GetCachedNetworkInterfaceHints(),
            powerPlanHintsProvider: () => Telemetry.GetCachedPowerPlanHints(),
            powerModeHintsProvider: () => Telemetry.GetCachedPowerModeHints());
        ProviderDiscovery = new ProviderKnowledgeDiscoveryService(runner);
        SharedIntelligence = new SharedIntelligenceService(StructuredCompletion);
        Registry = BuildDefaultRegistry();
    }

    private CapabilityRegistry BuildDefaultRegistry()
    {
        var reg = new CapabilityRegistry();
        string[] formats = ["json", "tui"];

        reg.Register(new RegisteredCapability(
            "workctl.capabilities",
            "List Capabilities",
            "Discover implemented capabilities, providers, risk classes, and availability.",
            "core",
            RiskClassification.ReadOnly,
            [],
            formats,
            "capabilities --json",
            ExecuteCapabilitiesAsync,
            CanonicalCommand: "workctl capabilities [--compact] --json",
            Aliases: ["capabilities"]));

        reg.Register(new RegisteredCapability(
            "workctl.context",
            "Workstation / Project Context",
            "Retrieve compact machine + WSCTL + ULVO context for CWD or --project <id>.",
            "core",
            RiskClassification.ReadOnly,
            [],
            formats,
            "context --json",
            ExecuteContextAsync,
            CanonicalCommand: "workctl context [--project <id>] [--compact] --json",
            Aliases: ["context"]));

        reg.Register(new RegisteredCapability(
            "wsctl.projects",
            "List WSCTL Projects",
            "Catalog registered WSCTL projects through verified no-write CLI.",
            "wsctl",
            RiskClassification.ReadOnly,
            [],
            formats,
            "projects --json",
            ExecuteProjectsAsync,
            CanonicalCommand: "workctl project list [--compact] --json",
            Aliases: ["projects", "project list"]));

        reg.Register(new RegisteredCapability(
            "wsctl.project.inspect",
            "Inspect WSCTL Project",
            "Resolve project root, accessibility, and registered action metadata.",
            "wsctl",
            RiskClassification.ReadOnly,
            ["project"],
            formats,
            "project inspect <project> --json",
            ExecuteProjectInspectAsync,
            CanonicalCommand: "workctl project inspect <project> [--compact] --json",
            Aliases: ["project-inspect", "project inspect"]));

        reg.Register(new RegisteredCapability(
            "ulvo.runtimes",
            "Inspect ULVO Runtimes",
            "Inspect ULVO status and bounded recorded runtime catalog without heavy vault scans.",
            "ulvo",
            RiskClassification.ReadOnly,
            [],
            formats,
            "runtimes --json",
            ExecuteRuntimesAsync));

        reg.Register(new RegisteredCapability(
            "ulvo.project.inspect",
            "Inspect Project Runtime (ULVO)",
            "Run fast zero-write ulvo inspect on an accessible project directory.",
            "ulvo",
            RiskClassification.ReadOnly,
            ["projectPath"],
            formats,
            "context --project <id> --json",
            ExecuteUlvoInspectAsync));

        reg.Register(new RegisteredCapability(
            "windows.machine",
            "Windows Machine Snapshot",
            "Read-only OS, CPU, RAM, fixed disk, and process count metrics.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "context --json",
            (req, ct) => Task.FromResult<object?>(Machine.GetSnapshot())));

        reg.Register(new RegisteredCapability(
            "workctl.health",
            "Workstation Health Summary",
            "Aggregate read-only machine, WSCTL cached doctor freshness, and ULVO status.",
            "core",
            RiskClassification.ReadOnly,
            [],
            formats,
            "health --json",
            ExecuteHealthAsync));

        reg.Register(new RegisteredCapability(
            "workctl.suggest",
            "Command Suggestions",
            "Deterministic prefix, fuzzy, and contextual command ranking (no history or ML).",
            "core",
            RiskClassification.ReadOnly,
            [],
            formats,
            "suggest --query <text> --json",
            ExecuteSuggestAsync));

        reg.Register(new RegisteredCapability(
            "workspace.context",
            "Workspace Knowledge Context",
            "Compact read-only workspace knowledge lookup reusing the shared persistent index (project identity, repo, runtime, docs, audit evidence, ambiguity, freshness).",
            "core",
            RiskClassification.ReadOnly,
            [],
            formats,
            "workspace-context [--path <path>] [--query <text>] [--limit <n>] --json",
            ExecuteWorkspaceContextAsync));

        reg.Register(new RegisteredCapability(
            "workctl.complete",
            "Structured Deterministic Completion",
            "Compute structured, shell-aware, provenance-tagged deterministic completions for a command buffer.",
            "core",
            RiskClassification.ReadOnly,
            [],
            formats,
            "complete --query <buffer> [--cursor <n>] [--shell <pwsh7|winps|cmd>] [--cwd <dir>] --json",
            ExecuteCompleteAsync));

        reg.Register(new RegisteredCapability(
            "workctl.knowledge",
            "Unified Command Knowledge",
            "Inspect version-aware, provenance-tagged command knowledge and discovered provider availability.",
            "core",
            RiskClassification.ReadOnly,
            [],
            formats,
            "knowledge [--query <term>] [--detailed] --json",
            ExecuteKnowledgeAsync));

        // Phase 2 / 2.1 read-only machine, task-manager, Git, app, and filesystem inspection capabilities
        reg.Register(new RegisteredCapability(
            "windows.processes",
            "Windows Task Manager List",
            "Inspect live Windows processes with PID, PPID, CPU%, memory, executable path, and sorting.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "tasks [--sort <cpu|mem|pid|name>] [--filter <text>] [--limit <n>] --json",
            (req, ct) => Task.FromResult<object?>(ExecuteTasksList(req))));

        reg.Register(new RegisteredCapability(
            "tasks.inspect",
            "Inspect Process Identity & Relations",
            "Inspect single PID metadata, verified parent/children, owner, services, and safety flags.",
            "windows",
            RiskClassification.ReadOnly,
            ["pid"],
            formats,
            "tasks inspect --pid <pid> --json",
            (req, ct) => Task.FromResult<object?>(ExecuteTaskInspect(req))));

        reg.Register(new RegisteredCapability(
            "windows.performance",
            "Windows Performance",
            "Live CPU utilization delta, thread count, and RAM pressure via Win32 APIs.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            string.Empty,
            async (req, ct) => await Telemetry.GetPerformanceSnapshotAsync(ct).ConfigureAwait(false)));

        reg.Register(new RegisteredCapability(
            "windows.storage",
            "Windows Storage Volumes",
            "Mounted Windows drives, volume labels, filesystems, and free capacity.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "storage --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetStorageSnapshot())));

        reg.Register(new RegisteredCapability(
            "windows.network",
            "Windows Network Interfaces",
            "Network adapters, operational status, IPv4 addresses, gateways, and counters.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "network --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetNetworkSnapshot())));

        // SC.1 Native Windows System Observability (strictly ReadOnly, non-elevated)
        reg.Register(new RegisteredCapability(
            "sys.summary",
            "System Summary",
            "Native read-only OS, CPU topology, physical vs committed memory, uptime, storage, and security summary.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "sys summary --json",
            (req, ct) => Task.FromResult<object?>(Machine.GetSystemSummary())));

        reg.Register(new RegisteredCapability(
            "sys.health",
            "System Health",
            "Native read-only memory pressure, volume usage, process count, and telemetry degradation signals.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "sys health --json",
            (req, ct) => Task.FromResult<object?>(Machine.GetSystemHealth())));

        reg.Register(new RegisteredCapability(
            "sys.hardware",
            "System Hardware Inventory",
            "Cached read-only OS edition/build, CPU topology, physical RAM, and display adapters (no serials/keys).",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "sys hardware --json",
            (req, ct) => Task.FromResult<object?>(Machine.GetSystemHardware())));

        reg.Register(new RegisteredCapability(
            "sys.security",
            "System Security Posture",
            "Read-only UAC, VBS/HVCI registry configuration, and current token elevation state.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "sys security --json",
            (req, ct) => Task.FromResult<object?>(Machine.GetSystemSecurity())));

        reg.Register(new RegisteredCapability(
            "proc.list",
            "Process List",
            "Read-only native Windows process list (omits command lines and environment variables).",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "proc list [--sort <mem|pid|name>] [--filter <text>] [--limit <n>] --json",
            (req, ct) =>
            {
                string rawSort = (req.Tag ?? "mem").Trim().ToLowerInvariant();
                if (rawSort == "cpu")
                    throw new DispatchFailureException(2, new ErrorDetail("INVALID_ARGUMENTS", "'proc list' is a single-instant snapshot and does not support '--sort cpu'; use 'workctl proc top' for interval-sampled CPU deltas.", "windows"));
                ProcessSortField sort = rawSort switch
                {
                    "mem" or "memory" => ProcessSortField.Memory,
                    "pid" => ProcessSortField.Pid,
                    "name" => ProcessSortField.Name,
                    _ => throw new DispatchFailureException(2, new ErrorDetail("INVALID_ARGUMENTS", $"Invalid '--sort' value '{req.Tag}' for 'proc list'. Allowed: mem, pid, name.", "windows"))
                };
                return Task.FromResult<object?>(Telemetry.GetSafeProcessList(req.Limit ?? 50, sort, req.Query));
            }));

        reg.Register(new RegisteredCapability(
            "proc.inspect",
            "Process Inspect",
            "Inspect single process identity, parent/child counts, memory, and protection flags (no command line).",
            "windows",
            RiskClassification.ReadOnly,
            ["pid"],
            formats,
            "proc inspect <pid> --json",
            (req, ct) =>
            {
                if (req.Pid is null || req.Pid <= 0)
                    throw new DispatchFailureException(2, new ErrorDetail("INVALID_ARGUMENTS", "Valid positive integer PID is required for 'proc inspect'.", "windows"));
                var env = Telemetry.GetSafeProcessInspect(req.Pid.Value);
                if (env.Data is null)
                    throw new DispatchFailureException(1, new ErrorDetail("PROCESS_NOT_FOUND", $"Process {req.Pid.Value} was not found.", "windows"));
                return Task.FromResult<object?>(env);
            }));

        reg.Register(new RegisteredCapability(
            "proc.tree",
            "Process Tree",
            "Read-only causal Windows process tree accounting for parent exit and PID reuse.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "proc tree [--limit <n>] --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetSafeProcessTree(req.Limit ?? 200))));

        reg.Register(new RegisteredCapability(
            "proc.top",
            "Process Top (Interval CPU Delta)",
            "One-shot bounded interval CPU delta sampling normalized as percent of total machine CPU.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "proc top [--limit <n>] [--interval-ms <100..2000>] --json",
            async (req, ct) => await Telemetry.GetSafeProcessTopAsync(req.Limit ?? 20, req.IntervalMs ?? 250, ct).ConfigureAwait(false)));

        reg.Register(new RegisteredCapability(
            "port.list",
            "Port & Listener List",
            "Native iphlpapi.dll IPv4/IPv6 TCP and UDP endpoint table with owning PID and binding scope.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "port list [--protocol <tcp|udp>] [--state <LISTEN|BOUND|ESTABLISHED>] [--limit <n>] --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetPortList(req.Protocol, req.StateFilter, req.Limit ?? 200))));

        reg.Register(new RegisteredCapability(
            "port.who",
            "Port Owner Lookup",
            "Return all matching IPv4/IPv6 TCP and UDP endpoints and owning processes for a local port.",
            "windows",
            RiskClassification.ReadOnly,
            ["port"],
            formats,
            "port who <port> --json",
            (req, ct) =>
            {
                if (req.Port is null || req.Port < 1 || req.Port > 65535)
                    throw new DispatchFailureException(2, new ErrorDetail("INVALID_ARGUMENTS", "Valid port number (1-65535) is required for 'port who'.", "windows"));
                return Task.FromResult<object?>(Telemetry.GetPortWho(req.Port.Value));
            }));

        reg.Register(new RegisteredCapability(
            "disk.list",
            "Disk Volume List",
            "Read-only list of Windows volumes with drive type, filesystem, readiness, and capacities.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "disk list --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetDiskList())));

        reg.Register(new RegisteredCapability(
            "disk.usage",
            "Disk Volume Usage",
            "Report containing volume usage for a local path (volume-scoped; does not recursively scan directories or UNC paths).",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            "disk usage [path] --json",
            (req, ct) =>
            {
                string? p = req.TargetPath ?? req.WorkingDirectory;
                var env = Telemetry.GetDiskUsage(p);
                if (env.Availability is "INVALID_PATH" or "BLOCKED_NETWORK_PATH")
                    throw new DispatchFailureException(2, new ErrorDetail(env.Availability, env.Data.AccountingNote, "windows"));
                if (env.Availability == "PATH_NOT_FOUND")
                    throw new DispatchFailureException(1, new ErrorDetail("PATH_NOT_FOUND", env.Data.AccountingNote, "windows"));
                return Task.FromResult<object?>(env);
            }));

        reg.Register(new RegisteredCapability(
            "gpu.status", "GPU Adapter Status",
            "Read-only DXGI adapter identity and WDDM adapter memory observation (never invokes nvidia-smi).",
            "windows", RiskClassification.ReadOnly, [], formats, "gpu status --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetGpuStatus())));

        reg.Register(new RegisteredCapability(
            "gpu.procs", "GPU Process Observation",
            "Read-only per-process WDDM GPU memory attribution joined to verified process identity.",
            "windows", RiskClassification.ReadOnly, [], formats, "gpu procs [--limit <n>] --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetGpuProcs(req.Limit ?? 50))));

        reg.Register(new RegisteredCapability(
            "gpu.deep", "Explicit NVIDIA Deep Inspection",
            "Explicit on-demand bounded read-only nvidia-smi inspection (may wake discrete GPU).",
            "windows", RiskClassification.ReadOnly, [], formats, "gpu deep --json",
            async (req, ct) => (object?)await Telemetry.GetGpuDeepAsync(ct).ConfigureAwait(false)));

        reg.Register(new RegisteredCapability(
            "thermal.status", "Thermal Sensor Status",
            "Read-only ACPI thermal zone observation with explicit sensor provenance (OmenMon deferred to SC.6).",
            "windows", RiskClassification.ReadOnly, [], formats, "thermal status --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetThermalStatus())));

        reg.Register(new RegisteredCapability(
            "power.status", "Power & AC Status",
            "Read-only AC line, battery state, battery saver, and active power plan observation.",
            "windows", RiskClassification.ReadOnly, [], formats, "power status --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetPowerStatus())));

        reg.Register(new RegisteredCapability(
            "power.plans", "Power Plan Inventory",
            "Read-only native Windows power scheme GUIDs and localized friendly names.",
            "windows", RiskClassification.ReadOnly, [], formats, "power plans --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetPowerPlans())));

        reg.Register(new RegisteredCapability(
            "power.battery", "Battery Telemetry",
            "Read-only battery capacity, charge state, rate, and honest health calculation.",
            "windows", RiskClassification.ReadOnly, [], formats, "power battery --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetPowerBattery())));

        reg.Register(new RegisteredCapability(
            "svc.list", "Windows Service List",
            "Read-only SCM service enumeration using minimal standard-user query rights.",
            "windows", RiskClassification.ReadOnly, [], formats, "svc list [--state <Running|Stopped>] [--limit <n>] --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetServiceList(req.StateFilter, req.Limit ?? 100))));

        reg.Register(new RegisteredCapability(
            "svc.inspect", "Windows Service Inspect",
            "Read-only SCM service status, start type, PID, and dependencies (omits arguments/credentials).",
            "windows", RiskClassification.ReadOnly, ["name"], formats, "svc inspect <name> --json",
            (req, ct) =>
            {
                string? svcName = req.Query ?? req.TargetPath;
                if (string.IsNullOrWhiteSpace(svcName))
                    throw new DispatchFailureException(2, new ErrorDetail("INVALID_ARGUMENTS", "Service name is required for 'svc inspect'.", "windows"));
                var env = Telemetry.GetServiceInspect(svcName);
                if (env.Availability == "NOT_FOUND")
                    throw new DispatchFailureException(1, new ErrorDetail("NOT_FOUND", $"Service '{svcName}' not found.", "windows"));
                return Task.FromResult<object?>(env);
            }));

        reg.Register(new RegisteredCapability(
            "svc.dependencies", "Windows Service Dependencies",
            "Read-only SCM service dependencies, dependent services, accepted controls, checkpoints, and wait hints.",
            "windows", RiskClassification.ReadOnly, ["name"], formats, "svc dependencies <name> --json",
            (req, ct) =>
            {
                string? svcName = req.Query ?? req.TargetPath;
                if (string.IsNullOrWhiteSpace(svcName))
                    throw new DispatchFailureException(2, new ErrorDetail("INVALID_ARGUMENTS", "Service name is required for 'svc dependencies'.", "windows"));
                var res = ServiceControl.GetServiceDependencies(svcName);
                if (!res.Found && res.ErrorCode == "SERVICE_NOT_FOUND")
                    throw new DispatchFailureException(1, new ErrorDetail("NOT_FOUND", res.Message, "windows"));
                if (!res.Found && res.ErrorCode is "INVALID_ARGUMENTS" or "INVALID_SERVICE_NAME")
                    throw new DispatchFailureException(2, new ErrorDetail(res.ErrorCode, res.Message, "windows"));
                return Task.FromResult<object?>(res);
            }));

        reg.Register(new RegisteredCapability(
            "elevate.status", "Elevation & Broker Status",
            "Read-only Win32 token elevation, integrity level, admin-group membership, broker trust, and Windows Sudo status.",
            "windows", RiskClassification.ReadOnly, [], formats, "elevate status --json",
            (req, ct) => Task.FromResult<object?>(ServiceControl.GetElevationStatus())));

        reg.Register(new RegisteredCapability(
            "elevate.doctor", "Elevation & Broker Diagnostics",
            "Read-only diagnostic checks and prerequisites for SC.4 scoped elevation broker trust and readiness.",
            "windows", RiskClassification.ReadOnly, [], formats, "elevate doctor --json",
            (req, ct) => Task.FromResult<object?>(ServiceControl.GetElevationDoctor())));

        // SC.5A ? Windows Sudo & Power Management Read-Only Foundation
        reg.Register(new RegisteredCapability(
            "sudo.status", "Windows Sudo Status",
            "Read-only Windows Sudo executable, version, registry/policy state, OS build eligibility, and UAC boundary inspection (never enables Sudo).",
            "windows", RiskClassification.ReadOnly, [], formats, "elevate sudo --json",
            async (req, ct) => (object?)await Telemetry.GetSudoStatusAsync(ct).ConfigureAwait(false)));

        reg.Register(new RegisteredCapability(
            "sudo.doctor", "Windows Sudo Diagnostics",
            "Read-only diagnostic checks for Windows Sudo eligibility, binary presence, and safety boundaries.",
            "windows", RiskClassification.ReadOnly, [], formats, "elevate sudo-doctor --json",
            async (req, ct) => (object?)await Telemetry.GetSudoDoctorAsync(ct).ConfigureAwait(false)));

        reg.Register(new RegisteredCapability(
            "power.inspect", "Power Plan Setting Inspection",
            "Read-only inspection of active or queried Windows power scheme settings and sleep states (never mutates power plans).",
            "windows", RiskClassification.ReadOnly, [], formats, "power inspect [plan] --json",
            async (req, ct) =>
            {
                string? q = req.Query ?? req.TargetPath;
                var env = await Telemetry.GetPowerInspectAsync(q, ct).ConfigureAwait(false);
                if (env.Availability == "NOT_FOUND")
                    throw new DispatchFailureException(1, new ErrorDetail("NOT_FOUND", $"Power scheme '{q}' not found.", "windows"));
                return (object?)env;
            }));

        reg.Register(new RegisteredCapability(
            "power.capabilities", "Power Capability Discovery",
            "Read-only Modern Standby (S0 vs S3), OEM scheme restriction, and power capability matrix discovery.",
            "windows", RiskClassification.ReadOnly, [], formats, "power capabilities --json",
            async (req, ct) => (object?)await Telemetry.GetPowerCapabilitiesAsync(ct).ConfigureAwait(false)));

        // SC.5B — Native Windows Power Mode Observation (read-only)
        reg.Register(new RegisteredCapability(
            "power.mode", "Windows Power Mode Status",
            "Read-only observation of user-configured AC/DC Windows power modes and effective power mode (never mutates power modes).",
            "windows", RiskClassification.ReadOnly, [], formats, "power mode --json",
            (_, _) => Task.FromResult<object?>(Telemetry.GetPowerModeStatus())));

        reg.Register(new RegisteredCapability(
            "power.mode.list", "Windows Power Mode Catalog",
            "List documented Windows power modes with canonical GUIDs and current AC/DC active status (read-only).",
            "windows", RiskClassification.ReadOnly, [], formats, "power mode list --json",
            (_, _) => Task.FromResult<object?>(Telemetry.GetPowerModeList())));

        reg.Register(new RegisteredCapability(
            "power.mode.inspect", "Windows Power Mode Inspection",
            "Read-only inspection of a documented Windows power mode by key, display name, or GUID (never mutates power modes).",
            "windows", RiskClassification.ReadOnly, [], formats, "power mode inspect [mode] --json",
            (req, _) =>
            {
                string? q = req.Query ?? req.TargetPath;
                return Task.FromResult<object?>(Telemetry.GetPowerModeInspect(q));
            }));

        reg.Register(new RegisteredCapability(
            "power.mode.preview", "Windows Power Mode Preview",
            "Read-only preview of a reversible Windows power mode change with supply state, restoration plan, and OS race disclosure (0 native writes).",
            "windows", RiskClassification.ReadOnly, [], formats, "power mode preview balanced --ac --json",
            async (req, ct) =>
            {
                string? target = req.Query ?? req.TargetPath;
                if (!PowerModeOperatorWorkflow.TryParseScope(req.PowerScope, out PowerSupplyScope scope, out string? scopeErr))
                    throw new DispatchFailureException(2, new ErrorDetail("INVALID_POWER_SCOPE", scopeErr ?? "Invalid power scope.", "windows"));
                IPowerModeMutationProvider provider = PowerModeProviderFactoryForTests is not null
                    ? PowerModeProviderFactoryForTests(req.Rehearsal, false)
                    : (req.Rehearsal ? new ControlledRehearsalPowerModeProvider() : new NativeWin32PowerModeMutationProvider(productionMutationEnabled: false, allowBothScopeProductionMutation: false));
                var svc = new PowerModeMutationService(provider);
                var pwr = Telemetry.GetPowerStatus().Data;
                string supply = string.Equals(pwr.PowerSource, "AC", StringComparison.OrdinalIgnoreCase) ? "AC Online" : (string.Equals(pwr.PowerSource, "Battery", StringComparison.OrdinalIgnoreCase) || string.Equals(pwr.PowerSource, "DC", StringComparison.OrdinalIgnoreCase) ? "DC Battery" : (pwr.AcConnectionState ?? "Unknown"));
                return (object?)await PowerModeOperatorWorkflow.RunPreviewAsync(svc, target, scope, supply, false, false, ct).ConfigureAwait(false);
            }));

        if (PolicyMode is DispatcherPolicyMode.InteractivePhase2 or DispatcherPolicyMode.GuardedSystemControl)
        {
        reg.Register(new RegisteredCapability(
            "power.mode.qualify", "Windows Power Mode Operator Qualification",
            "Single-session executable power-mode preview, explicit interactive confirmation, verification, and restoration workflow (production writes disabled by default; --rehearsal simulates safely; --admit-live-ac-qualification admits one interactive AC-only live session).",
            "windows", RiskClassification.Modifying, [], formats, "power mode qualify balanced --ac --rehearsal --json",
            async (req, ct) =>
            {
                string? target = req.Query ?? req.TargetPath;
                if (!PowerModeOperatorWorkflow.TryParseScope(req.PowerScope, out PowerSupplyScope scope, out string? scopeErr))
                    throw new DispatchFailureException(2, new ErrorDetail("INVALID_POWER_SCOPE", scopeErr ?? "Invalid power scope.", "windows"));
                // PW-01: Shipped default keeps productionMutationEnabled=false. Only explicit single-session
                // --admit-live-ac-qualification with AC scope enables live single-scope AC admission.
                bool liveAcAdmitted = !req.Rehearsal && req.AdmitLiveAcQualification && scope == PowerSupplyScope.Ac;
                IPowerModeMutationProvider provider = PowerModeProviderFactoryForTests is not null
                    ? PowerModeProviderFactoryForTests(req.Rehearsal, liveAcAdmitted)
                    : (req.Rehearsal
                        ? new ControlledRehearsalPowerModeProvider()
                        : new NativeWin32PowerModeMutationProvider(productionMutationEnabled: liveAcAdmitted, allowBothScopeProductionMutation: false));
                IPowerModeInteractionHost host = PowerModeInteractionHostForTests ?? new ConsolePowerModeInteractionHost();
                var svc = new PowerModeMutationService(provider);
                var pwr = Telemetry.GetPowerStatus().Data;
                string supply = string.Equals(pwr.PowerSource, "AC", StringComparison.OrdinalIgnoreCase) ? "AC Online" : (string.Equals(pwr.PowerSource, "Battery", StringComparison.OrdinalIgnoreCase) || string.Equals(pwr.PowerSource, "DC", StringComparison.OrdinalIgnoreCase) ? "DC Battery" : (pwr.AcConnectionState ?? "Unknown"));
                bool isProd = provider.IsProductionProvider;
                bool prodEnabled = provider is NativeWin32PowerModeMutationProvider np ? np.ProductionMutationEnabled : (isProd && liveAcAdmitted);
                bool allowBoth = provider is NativeWin32PowerModeMutationProvider np2 && np2.AllowBothScopeProductionMutation;
                Func<bool> acOnlineCheck = PowerAcOnlineCheckForTests ?? (() =>
                    string.Equals(Telemetry.GetPowerStatus().Data.PowerSource, "AC", StringComparison.OrdinalIgnoreCase));
                PowerModeQualificationSessionResult res = await PowerModeOperatorWorkflow.RunQualifySessionAsync(
                    svc, host, target, scope, supply, isProd, prodEnabled, allowBoth, req.SilentYesFlag, ct, acOnlineCheck).ConfigureAwait(false);
                if (!res.Succeeded)
                {
                    int exitCode = res.Status is
                        "PRODUCTION_MUTATION_DISABLED_BY_DEFAULT" or
                        "SILENT_AUTO_APPROVAL_FORBIDDEN" or
                        "NON_INTERACTIVE_CONFIRMATION_REJECTED" or
                        "LIVE_QUALIFICATION_AC_SCOPE_ONLY" or
                        "NO_OP_NOT_ELIGIBLE_FOR_LIVE_QUALIFICATION" or
                        "OPERATOR_DECLINED_APPLY" or
                        "OPERATOR_DECLINED_RESTORE" or
                        "AC_SUPPLY_DISCONNECTED" or
                        "INVALID_POWER_SCOPE" or
                        "CONFLICTING_POWER_SCOPES"
                        ? 2 : 1;
                    throw new DispatchFailureException(exitCode, new ErrorDetail(res.Status, res.Error ?? res.Status, "windows"), res);
                }
                return (object?)res;
            }));
        }

        // SC.6A ? Dynamic Hardware, GPU, Thermal & Fan Capability Discovery
        reg.Register(new RegisteredCapability(
            "gpu.capabilities", "GPU Capability Discovery",
            "Read-only DXGI adapter and NVIDIA/vendor telemetry capability discovery (never wakes idle discrete GPU).",
            "windows", RiskClassification.ReadOnly, [], formats, "gpu capabilities --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetGpuCapabilities())));

        reg.Register(new RegisteredCapability(
            "fan.status", "Fan Telemetry Status",
            "Read-only fan sensor observation with honest availability and permission classification (never fabricates RPM).",
            "windows", RiskClassification.ReadOnly, [], formats, "hardware fan --json",
            async (req, ct) => (object?)await Telemetry.GetFanStatusAsync(ct).ConfigureAwait(false)));

        reg.Register(new RegisteredCapability(
            "hardware.capabilities", "Hardware Capability Matrix",
            "Read-only unified capability discovery across Sudo, Power, GPU, Thermal, Fan, and OEM hardware interfaces.",
            "windows", RiskClassification.ReadOnly, [], formats, "hardware capabilities --json",
            async (req, ct) => (object?)await Telemetry.GetHardwareCapabilitiesAsync(ct).ConfigureAwait(false)));

        reg.Register(new RegisteredCapability(
            "hardware.providers", "Hardware Provider Inventory",
            "Read-only inventory of native Win32, WMI, NVIDIA, OEM service, kernel driver, and external CLI hardware providers (never launches OmenMon).",
            "windows", RiskClassification.ReadOnly, [], formats, "hardware providers --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetHardwareProviders())));

        reg.Register(new RegisteredCapability(
            "hardware.doctor", "Hardware Discovery Diagnostics",
            "Read-only diagnostic checks for platform identity, snapshot freshness, OEM/driver conflicts, and read-only safety boundaries.",
            "windows", RiskClassification.ReadOnly, [], formats, "hardware doctor --json",
            async (req, ct) => (object?)await Telemetry.GetHardwareDoctorAsync(ct).ConfigureAwait(false)));

        reg.Register(new RegisteredCapability(
            "net.interfaces", "Network Interface Inventory",
            "Read-only Windows network interface classification, link speed, MTU, and IPv4/IPv6 addresses (MAC omitted).",
            "windows", RiskClassification.ReadOnly, [], formats, "net interfaces --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetNetworkInterfaces())));

        reg.Register(new RegisteredCapability(
            "net.connections", "Network Connections",
            "Read-only IPv4/IPv6 TCP/UDP connections reusing SC.1.1 IP Helper and verified process identity.",
            "windows", RiskClassification.ReadOnly, [], formats, "net connections [--protocol <tcp|udp>] [--state <state>] [--limit <n>] --json",
            (req, ct) => Task.FromResult<object?>(Telemetry.GetNetworkConnections(req.Protocol, req.StateFilter, req.Limit ?? 200))));

        reg.Register(new RegisteredCapability(
            "apps.running",
            "Running Windowed Applications",
            "Inspect active processes owning visible top-level windows.",
            "windows",
            RiskClassification.ReadOnly,
            [],
            formats,
            string.Empty,
            (req, ct) => Task.FromResult<object?>(Telemetry.GetRunningApps(req.Limit ?? 40))));

        reg.Register(new RegisteredCapability(
            "git.status",
            "Git Repository Status",
            "Inspect branch, upstream divergence, and working tree status via git --no-optional-locks.",
            "git",
            RiskClassification.ReadOnly,
            [],
            formats,
            "git --path <dir> --json",
            ExecuteGitStatusAsync));

        reg.Register(new RegisteredCapability(
            "fs.list",
            "List Directory Entries",
            "List directory entries, reparse points, and hardlink metadata.",
            "fs",
            RiskClassification.ReadOnly,
            [],
            formats,
            "ls --path <dir> --json",
            ExecuteFsListAsync));

        reg.Register(new RegisteredCapability(
            "fs.inspect",
            "Inspect Filesystem Metadata",
            "Inspect NTFS hardlinks, junctions, symlinks, protection tier, and timestamps.",
            "fs",
            RiskClassification.ReadOnly,
            ["path"],
            formats,
            "stat --path <target> --json",
            ExecuteFsInspectAsync));

        reg.Register(new RegisteredCapability(
            "fs.preview",
            "Preview Text File",
            "Read bounded binary-safe UTF-8/UTF-16 preview of a text file.",
            "fs",
            RiskClassification.ReadOnly,
            ["path"],
            formats,
            "preview --path <file> --json",
            ExecuteFsPreviewAsync));

        reg.Register(new RegisteredCapability(
            "fs.resolve",
            "Resolve Filesystem Path",
            "Resolve relative/tilde/junction paths against working directory safely.",
            "fs",
            RiskClassification.ReadOnly,
            ["path"],
            formats,
            "resolve --path <target> --json",
            ExecuteFsResolveAsync));

        reg.Register(new RegisteredCapability(
            "packages.list",
            "List Installed Packages (WinGet & Scoop)",
            "Inspect installed Scoop and WinGet packages with strict provider identity.",
            "packages",
            RiskClassification.ReadOnly,
            [],
            formats,
            "packages [--query <text>] [--limit <n>] --json",
            ExecutePackagesListAsync));

        reg.Register(new RegisteredCapability(
            "utavo.status",
            "Inspect UTAVO Status",
            "Inspect installed UTAVO version and runtime environment metadata.",
            "utavo",
            RiskClassification.ReadOnly,
            [],
            formats,
            "utavo --json",
            ExecuteUtavoStatusAsync));

        reg.Register(new RegisteredCapability(
            "workctl.guide",
            "Search Unified Command Guide",
            "Search verified workstation commands across WorkCtl, ULVO, UTAVO, WSCTL, WinGet, Scoop, PowerShell, CMD, Git, rg, and fd.",
            "core",
            RiskClassification.ReadOnly,
            [],
            formats,
            "guide [--query <text>] [--category <provider>] [--limit <n>] --json",
            ExecuteGuideAsync));

        reg.Register(new RegisteredCapability(
            "workctl.assist.context",
            "Compact Grounded Assistant Context",
            "Return bounded secret-free workstation context, optional deterministic file-run advice, and ranked command guides.",
            "core",
            RiskClassification.ReadOnly,
            [],
            formats,
            "assist-context [--path <file>] [--query <text>] [--cwd <dir>] --json",
            ExecuteAssistContextAsync));

        if (PolicyMode is DispatcherPolicyMode.InteractivePhase2 or DispatcherPolicyMode.GuardedSystemControl)
        {
            reg.Register(new RegisteredCapability(
                "proc.stop",
                "Graceful Process Stop (Guarded)",
                "Preview, dry-run, or gracefully stop a handle-verified standard-user GUI process via WM_CLOSE.",
                "windows",
                RiskClassification.Destructive,
                ["pid"],
                formats,
                "proc stop <pid> [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]",
                ExecuteProcStopAsync,
                CanonicalCommand: "workctl proc stop <pid> [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]"));

            reg.Register(new RegisteredCapability(
                "proc.kill",
                "Force Terminate Process (Guarded)",
                "Preview, dry-run, or force-terminate a handle-verified standard-user process after explicit identity-bound confirmation.",
                "windows",
                RiskClassification.Destructive,
                ["pid"],
                formats,
                "proc kill <pid> [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]",
                ExecuteProcKillAsync,
                CanonicalCommand: "workctl proc kill <pid> [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]"));

            reg.Register(new RegisteredCapability(
                "proc.priority",
                "Inspect or Set Process Priority (Guarded)",
                "Read process priority class or safely adjust to Idle/BelowNormal/Normal/AboveNormal with identity-bound confirmation.",
                "windows",
                RiskClassification.Modifying,
                ["pid"],
                formats,
                "proc priority <pid> [Idle|BelowNormal|Normal|AboveNormal] [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]",
                ExecuteProcPriorityAsync,
                CanonicalCommand: "workctl proc priority <pid> [level] [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]"));

            reg.Register(new RegisteredCapability(
                "port.free",
                "Free Network Port (Guarded)",
                "Preview, dry-run, or release a verified TCP LISTEN (or UDP BOUND) port by stopping/killing its handle-verified owner process.",
                "windows",
                RiskClassification.Destructive,
                ["port"],
                formats,
                "port free <port> [--protocol tcp|udp] [--family ipv4|ipv6] [--address <ip>] [--pid <pid>] [--force] [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]",
                ExecutePortFreeAsync,
                CanonicalCommand: "workctl port free <port> [--protocol tcp|udp] [--family ipv4|ipv6] [--address <ip>] [--pid <pid>] [--force] [--dry-run] [--confirm --expected-creation-ticks <ticks>] [--json]"));

            reg.Register(new RegisteredCapability(
                "svc.start",
                "Start Windows Service (Preview / Scoped Broker)",
                "Preview, dry-run, or request scoped-broker start of a non-protected Windows service (no automatic elevation).",
                "windows",
                RiskClassification.Modifying,
                ["name"],
                formats,
                "svc start <name> [--dry-run] [--execute] [--qualify-disposable-service] [--json]",
                (req, ct) => ExecuteServiceControlCapabilityAsync("svc.start", req, ct),
                CanonicalCommand: "workctl svc start <name> [--dry-run] [--execute] [--json]"));

            reg.Register(new RegisteredCapability(
                "svc.stop",
                "Stop Windows Service (Preview / Scoped Broker)",
                "Preview, dry-run, or request scoped-broker stop of a non-protected Windows service (blocks active dependents).",
                "windows",
                RiskClassification.Destructive,
                ["name"],
                formats,
                "svc stop <name> [--dry-run] [--execute] [--qualify-disposable-service] [--json]",
                (req, ct) => ExecuteServiceControlCapabilityAsync("svc.stop", req, ct),
                CanonicalCommand: "workctl svc stop <name> [--dry-run] [--execute] [--json]"));

            reg.Register(new RegisteredCapability(
                "svc.restart",
                "Restart Windows Service (Preview / Scoped Broker)",
                "Preview, dry-run, or request scoped-broker restart of a non-protected Windows service with explicit partial-failure accounting.",
                "windows",
                RiskClassification.Destructive,
                ["name"],
                formats,
                "svc restart <name> [--dry-run] [--execute] [--qualify-disposable-service] [--json]",
                (req, ct) => ExecuteServiceControlCapabilityAsync("svc.restart", req, ct),
                CanonicalCommand: "workctl svc restart <name> [--dry-run] [--execute] [--json]"));
        }

        if (PolicyMode == DispatcherPolicyMode.InteractivePhase2)
        {
            reg.Register(new RegisteredCapability(
                "fs.mkdir",
                "Create Directory",
                "Create a directory inside an allowed destination after policy checks.",
                "fs",
                RiskClassification.Modifying,
                ["path"],
                formats,
                string.Empty,
                ExecuteFsMkdirAsync));

            reg.Register(new RegisteredCapability(
                "fs.copy",
                "Copy Files or Directories",
                "Copy selected files/directories without silent overwrite.",
                "fs",
                RiskClassification.Modifying,
                [],
                formats,
                string.Empty,
                ExecuteFsCopyAsync));

            reg.Register(new RegisteredCapability(
                "fs.move",
                "Move Files or Directories",
                "Move selected items with cross-volume copy-verify-delete safety.",
                "fs",
                RiskClassification.Modifying,
                [],
                formats,
                string.Empty,
                ExecuteFsMoveAsync));

            reg.Register(new RegisteredCapability(
                "fs.rename",
                "Rename File or Directory",
                "Rename item safely with conflict and Windows device-name checks.",
                "fs",
                RiskClassification.Modifying,
                ["path", "newName"],
                formats,
                string.Empty,
                ExecuteFsRenameAsync));

            reg.Register(new RegisteredCapability(
                "fs.delete",
                "Delete Files or Directories",
                "Send to Recycle Bin (or unlink reparse points without recursion) after confirmation.",
                "fs",
                RiskClassification.Destructive,
                [],
                formats,
                string.Empty,
                ExecuteFsDeleteAsync));

            reg.Register(new RegisteredCapability(
                "tasks.terminate",
                "Terminate Process (Human Guarded)",
                "Gracefully close or force-terminate a verified PID after impact preview and explicit human confirmation.",
                "windows",
                RiskClassification.Destructive,
                ["pid"],
                formats,
                string.Empty,
                ExecuteTaskTerminateAsync));
        }

        return reg;
    }

    public async Task<DispatchOutcome> DispatchAsync(
        CapabilityInvocationRequest request,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        if (!Registry.TryGet(request.CapabilityId, out RegisteredCapability? cap) || cap is null)
        {
            if (request.QualifyDisposableService &&
                request.CapabilityId is "svc.start" or "svc.stop" or "svc.restart")
            {
                try
                {
                    object? qData = await ExecuteServiceControlCapabilityAsync(request.CapabilityId, request, cancellationToken).ConfigureAwait(false);
                    return new DispatchOutcome(0, new CapabilityEnvelope<object?>(1, true, request.CapabilityId, now, "live", sw.ElapsedMilliseconds, qData));
                }
                catch (DispatchFailureException ex)
                {
                    return MakeError(ex.ExitCode, request.CapabilityId, now, sw.ElapsedMilliseconds, ex.Detail, ex.DataPayload);
                }
                catch (OperationCanceledException)
                {
                    return MakeError(1, request.CapabilityId, now, sw.ElapsedMilliseconds,
                        new ErrorDetail("CANCELLED", "Disposable service qualification was cancelled.", "windows"));
                }
                catch (Exception ex)
                {
                    return MakeError(1, request.CapabilityId, now, sw.ElapsedMilliseconds,
                        new ErrorDetail("QUALIFICATION_EXECUTION_ERROR", ex.Message, "windows"));
                }
            }

            if (KnownMutatingCapabilities.Contains(request.CapabilityId))
            {
                return MakeError(2, request.CapabilityId, now, sw.ElapsedMilliseconds,
                    new ErrorDetail("POLICY_BLOCKED", $"Mutating capability '{request.CapabilityId}' is blocked under policy '{PolicyMode}' (Agent CLI / ReadOnly surfaces remain strictly ReadOnly).", "core"));
            }

            return MakeError(2, request.CapabilityId, now, sw.ElapsedMilliseconds,
                new ErrorDetail("UNKNOWN_CAPABILITY", $"Capability '{request.CapabilityId}' is not registered.", "core"));
        }

        bool isGuardedSc3 = GuardedSystemControlCapabilities.Contains(cap.Id) &&
            PolicyMode is DispatcherPolicyMode.GuardedSystemControl or DispatcherPolicyMode.InteractivePhase2;

        RiskClassification effectiveLimit = (PolicyMode == DispatcherPolicyMode.InteractivePhase2 && request.Caller == CallerSurface.HumanTui) || isGuardedSc3
            ? RiskClassification.Destructive
            : Phase1MaxAllowedRisk;

        if (cap.Risk > effectiveLimit)
        {
            return MakeError(2, cap.Id, now, sw.ElapsedMilliseconds,
                new ErrorDetail("POLICY_BLOCKED", $"Capability '{cap.Id}' requires risk '{cap.Risk}', blocked on '{request.Caller}' under policy '{PolicyMode}' (max allowed: {effectiveLimit}).", "core"));
        }

        if (cap.Risk > RiskClassification.ReadOnly && !request.Confirmed && !isGuardedSc3)
        {
            return MakeError(2, cap.Id, now, sw.ElapsedMilliseconds,
                new ErrorDetail("CONFIRMATION_REQUIRED", $"Capability '{cap.Id}' requires explicit human confirmation before execution.", "core"));
        }

        foreach (string reqArg in cap.RequiredArguments)
        {
            bool present = reqArg switch
            {
                "project" => !string.IsNullOrWhiteSpace(request.ProjectId),
                "projectPath" => !string.IsNullOrWhiteSpace(request.ProjectPath),
                "path" => !string.IsNullOrWhiteSpace(request.TargetPath),
                "newName" => !string.IsNullOrWhiteSpace(request.NewName),
                "pid" => request.Pid is > 0,
                "port" => request.Port is >= 1 and <= 65535,
                _ => true
            };
            if (!present)
            {
                return MakeError(2, cap.Id, now, sw.ElapsedMilliseconds,
                    new ErrorDetail("MISSING_ARGUMENT", $"Capability '{cap.Id}' requires argument '--{reqArg}'.", "core"));
            }
        }

        try
        {
            object? payload = await cap.Executor(request, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            return new DispatchOutcome(
                0,
                new CapabilityEnvelope<object?>(1, true, cap.Id, now, "live", sw.ElapsedMilliseconds, payload));
        }
        catch (DispatchFailureException dfx)
        {
            sw.Stop();
            return MakeError(dfx.ExitCode, cap.Id, now, sw.ElapsedMilliseconds, dfx.Detail, dfx.DataPayload);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return MakeError(5, cap.Id, now, sw.ElapsedMilliseconds,
                new ErrorDetail("CANCELLED", $"Execution of '{cap.Id}' was cancelled.", "core"));
        }
        catch (Exception ex)
        {
            sw.Stop();
            return MakeError(1, cap.Id, now, sw.ElapsedMilliseconds,
                new ErrorDetail("INTERNAL_ERROR", ex.Message, "core"));
        }
    }

    private Task<object?> ExecuteCapabilitiesAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        IReadOnlyList<CapabilityInfo> caps = Registry.DescribeAll(Config, Git.IsGitAvailable());
        string mode = PolicyMode == DispatcherPolicyMode.InteractivePhase2 && req.Caller == CallerSurface.HumanTui
            ? "interactive_guarded"
            : "read_only";

        if (req.Compact)
        {
            var compactCaps = caps.Select(c =>
            {
                Registry.TryGet(c.Id, out RegisteredCapability? reg);
                return new
                {
                    id = c.Id,
                    cmd = reg?.CanonicalCommand ?? c.CliCommand,
                    risk = c.Risk,
                    avail = c.Availability
                };
            }).ToList();

            return Task.FromResult<object?>(new
            {
                phase = 2,
                mode,
                compact = true,
                total = compactCaps.Count,
                capabilities = compactCaps
            });
        }

        return Task.FromResult<object?>(new
        {
            phase = 2,
            mode,
            total = caps.Count,
            capabilities = caps
        });
    }

    private async Task<object?> ExecuteProjectsAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        WsctlProjectsResult res = await Wsctl.GetProjectsAsync(ct).ConfigureAwait(false);
        if (res.Status != ProviderStatus.Available)
            throw new DispatchFailureException(MapProviderExitCode(res.Status, res.Error), res.Error!);

        IEnumerable<ProjectSummary> filtered = res.Projects;
        if (!string.IsNullOrWhiteSpace(req.Category))
            filtered = filtered.Where(p => string.Equals(p.Category, req.Category.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(req.Tag))
            filtered = filtered.Where(p => p.Tags is not null && p.Tags.Any(t => string.Equals(t, req.Tag.Trim(), StringComparison.OrdinalIgnoreCase)));

        var matched = filtered.ToList();
        int limit = req.Limit is > 0 ? req.Limit.Value : 50;
        var bounded = matched.Take(limit).ToList();

        var items = new List<object>(bounded.Count);
        foreach (ProjectSummary p in bounded)
        {
            if (req.Compact)
            {
                items.Add(new
                {
                    id = p.Id,
                    name = p.Name,
                    category = p.Category,
                    accessible = p.Accessible,
                    env = p.Environment
                });
            }
            else if (req.Detailed)
            {
                items.Add(p);
            }
            else
            {
                items.Add(new CompactProjectItem(
                    Id: p.Id,
                    Name: p.Name,
                    Path: p.FullPath,
                    Category: p.Category,
                    Status: p.Status,
                    Accessible: p.Accessible,
                    Environment: p.Environment,
                    Actions: p.Actions.Select(a => a.Name).ToList()));
            }
        }

        return new ProjectsPayload(matched.Count, items.Count, res.NormalizedFromSingleObject, items);
    }

    private async Task<object?> ExecuteProjectInspectAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        WsctlProjectsResult res = await Wsctl.GetProjectsAsync(ct).ConfigureAwait(false);
        if (res.Status != ProviderStatus.Available)
            throw new DispatchFailureException(MapProviderExitCode(res.Status, res.Error), res.Error!);

        (ProjectSummary? proj, ErrorDetail? lookupErr) = WsctlProvider.ResolveProject(res.Projects, req.ProjectId!);
        if (proj is null)
            throw new DispatchFailureException(3, lookupErr!);

        if (req.Compact)
        {
            return new
            {
                id = proj.Id,
                name = proj.Name,
                path = proj.FullPath,
                category = proj.Category,
                status = proj.Status,
                accessible = proj.Accessible,
                environment = proj.Environment,
                actions = proj.Actions.Select(a => a.Name).ToList()
            };
        }

        return proj;
    }

    private async Task<object?> ExecuteUlvoInspectAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        UlvoProjectInspection res = await Ulvo.InspectProjectAsync(req.ProjectPath!, req.IncludeEnvStatus, ct).ConfigureAwait(false);
        if (res.Status is ProviderStatus.Unavailable or ProviderStatus.Timeout or ProviderStatus.Error)
            throw new DispatchFailureException(MapProviderExitCode(res.Status, res.Error), res.Error!);
        return res;
    }

    private async Task<object?> ExecuteContextAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        var liveWindowCtx = req.Caller == CallerSurface.AgentCli
            ? new LiveWindowContextInfo(
                Available: false,
                Scope: "standalone_cli",
                Reason: "Standalone CLI execution; live terminal window/pane IPC is deferred to R5.2.")
            : new LiveWindowContextInfo(
                Available: true,
                Scope: "in_process_host",
                Reason: "Invoked inside WorkCtl host session.");

        IReadOnlyList<ToolAvailability> tools = ProbeRelevantTools();

        if (!string.IsNullOrWhiteSpace(req.ProjectId))
        {
            WsctlProjectsResult projRes = await Wsctl.GetProjectsAsync(ct).ConfigureAwait(false);
            if (projRes.Status != ProviderStatus.Available)
                throw new DispatchFailureException(MapProviderExitCode(projRes.Status, projRes.Error), projRes.Error!);

            (ProjectSummary? proj, ErrorDetail? lookupErr) = WsctlProvider.ResolveProject(projRes.Projects, req.ProjectId);
            if (proj is null)
                throw new DispatchFailureException(3, lookupErr!);

            UlvoProjectInspection? runtime = null;
            if (proj.Accessible)
            {
                runtime = await Ulvo.InspectProjectAsync(proj.FullPath, req.IncludeEnvStatus, ct).ConfigureAwait(false);
            }
            else
            {
                runtime = new UlvoProjectInspection(
                    ProviderStatus.Unavailable,
                    proj.FullPath,
                    false,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    [],
                    ["Project directory missing on disk; ULVO inspect skipped."],
                    false,
                    null,
                    0,
                    new ErrorDetail("PROJECT_DIR_MISSING", $"Project directory '{proj.FullPath}' does not exist on disk.", "wsctl"));
            }

            if (req.Compact)
            {
                return new
                {
                    compact = true,
                    liveWindowContext = liveWindowCtx,
                    project = new
                    {
                        id = proj.Id,
                        name = proj.Name,
                        path = proj.FullPath,
                        category = proj.Category,
                        accessible = proj.Accessible,
                        environment = proj.Environment
                    },
                    ulvoStatus = runtime.Status.ToString(),
                    actionCount = proj.Actions.Count
                };
            }

            object projectView = req.Detailed
                ? proj
                : new
                {
                    id = proj.Id,
                    name = proj.Name,
                    path = proj.FullPath,
                    category = proj.Category,
                    status = proj.Status,
                    accessible = proj.Accessible,
                    environment = proj.Environment,
                    gpu = proj.Gpu,
                    git = proj.Git
                };

            return new ProjectContextPayload(
                Project: projectView,
                Actions: proj.Actions,
                Runtime: runtime,
                Tools: tools,
                Note: "Read-only context: registered action execution is disabled.",
                LiveWindowContext: liveWindowCtx);
        }

        // General workstation context (no --project specified): probe machine + WSCTL + ULVO concurrently.
        Task<WsctlProjectsResult> wsctlTask = Wsctl.GetProjectsAsync(ct);
        Task<UlvoStatusSummary> ulvoTask = Ulvo.GetStatusAsync(ct);
        MachineSnapshot machine = Machine.GetSnapshot();
        await Task.WhenAll(wsctlTask, ulvoTask).ConfigureAwait(false);

        WsctlProjectsResult wsRes = wsctlTask.Result;
        UlvoStatusSummary ulvoRes = ulvoTask.Result;

        string cwd = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Environment.CurrentDirectory;
        ProjectSummary? detected = wsRes.Status == ProviderStatus.Available
            ? wsRes.Projects.FirstOrDefault(p => PathNormalizer.IsSameOrSubdirectory(cwd, p.FullPath))
            : null;

        if (req.Compact)
        {
            return new
            {
                compact = true,
                currentDirectory = cwd,
                liveWindowContext = liveWindowCtx,
                wsctlStatus = wsRes.Status.ToString(),
                ulvoStatus = ulvoRes.Status.ToString(),
                detectedProject = detected is null ? null : new { id = detected.Id, name = detected.Name, path = detected.FullPath }
            };
        }

        var sugContext = new SuggestionContext(
            req.CurrentScreen ?? "Home",
            detected,
            wsRes.Status == ProviderStatus.Available,
            ulvoRes.Status == ProviderStatus.Available);
        IReadOnlyList<SuggestionItem> suggestions = Suggestions.Suggest(string.Empty, Registry.DescribeAll(Config), sugContext, 5);

        return new GeneralContextPayload(
            CurrentDirectory: cwd,
            Machine: machine,
            WsctlStatus: wsRes.Status,
            DetectedProject: detected,
            Ulvo: ulvoRes,
            Tools: tools,
            Suggestions: suggestions,
            WsctlError: wsRes.Error,
            LiveWindowContext: liveWindowCtx);
    }

    private async Task<object?> ExecuteRuntimesAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        Task<UlvoStatusSummary> statusTask = Ulvo.GetStatusAsync(ct);
        Task<(ProviderStatus Status, IReadOnlyList<UlvoListedProject> Projects, long DurationMs, ErrorDetail? Error)>? lsTask =
            req.IncludeProjects ? Ulvo.ListProjectsAsync(ct) : null;

        await statusTask.ConfigureAwait(false);
        UlvoStatusSummary status = statusTask.Result;
        if (status.Status != ProviderStatus.Available)
            throw new DispatchFailureException(MapProviderExitCode(status.Status, status.Error), status.Error!);

        if (lsTask is null)
        {
            return new UlvoRuntimesPayload(
                Summary: status,
                ListStatus: ProviderStatus.Available,
                ListedTotal: status.RegisteredProjects,
                Projects: [],
                PolicyNote: "Fast bounded mode: pass --include-projects for normalized ulvo ls catalog. Heavy vault scans (env audit/ps) are disabled in Phase 1.");
        }

        var lsRes = await lsTask.ConfigureAwait(false);
        int limit = req.Limit is > 0 ? req.Limit.Value : 25;
        return new UlvoRuntimesPayload(
            Summary: status,
            ListStatus: lsRes.Status,
            ListedTotal: lsRes.Projects.Count,
            Projects: lsRes.Projects.Take(limit).ToList(),
            PolicyNote: "envHealthChecked=false on 'ulvo ls'; pass --project <id> --include-env-status to probe an individual project.",
            ListError: lsRes.Error);
    }

    private async Task<object?> ExecuteHealthAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        Task<WsctlHealthSnapshot> wsTask = Wsctl.GetWorkspaceHealthAsync(ct);
        Task<UlvoStatusSummary> ulvoTask = Ulvo.GetStatusAsync(ct);
        MachineSnapshot machine = Machine.GetSnapshot();
        await Task.WhenAll(wsTask, ulvoTask).ConfigureAwait(false);

        WsctlHealthSnapshot ws = wsTask.Result;
        UlvoStatusSummary ulvo = ulvoTask.Result;

        string overall = (machine.Status == "ok" && ws.InfoStatus == ProviderStatus.Available && ulvo.Status == ProviderStatus.Available && !ws.DoctorSnapshotStale)
            ? "healthy"
            : "degraded";

        return new HealthPayload(overall, machine, ws, ulvo);
    }

    private async Task<object?> ExecuteSuggestAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        ProjectSummary? active = req.ActiveProject;
        bool wsctlAvail = !string.IsNullOrWhiteSpace(Config.PwshExecutable) && File.Exists(Config.WsctlScriptPath);
        bool ulvoAvail = !string.IsNullOrWhiteSpace(Config.UlvoExecutable)
            && (Path.IsPathRooted(Config.UlvoExecutable)
                ? File.Exists(Config.UlvoExecutable)
                : ProcessRunner.FindExecutableOnPath(Config.UlvoExecutable) is not null);

        if (active is null && !string.IsNullOrWhiteSpace(req.ProjectId))
        {
            WsctlProjectsResult projRes = await Wsctl.GetProjectsAsync(ct).ConfigureAwait(false);
            if (projRes.Status != ProviderStatus.Available)
                throw new DispatchFailureException(MapProviderExitCode(projRes.Status, projRes.Error), projRes.Error!);

            (ProjectSummary? resolved, ErrorDetail? lookupErr) = WsctlProvider.ResolveProject(projRes.Projects, req.ProjectId);
            if (resolved is null)
                throw new DispatchFailureException(3, lookupErr!);
            active = resolved;
        }

        var ctx = new SuggestionContext(req.CurrentScreen ?? "Palette", active, wsctlAvail, ulvoAvail);
        var items = Suggestions.Suggest(req.Query ?? string.Empty, Registry.DescribeAll(Config, Git.IsGitAvailable()), ctx, req.Limit ?? 15);
        return new
        {
            query = req.Query ?? string.Empty,
            contextProject = active?.Id,
            autoExecute = false,
            count = items.Count,
            suggestions = items
        };
    }

    private async Task<object?> ExecuteGitStatusAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string targetDir = !string.IsNullOrWhiteSpace(req.TargetPath)
            ? req.TargetPath
            : !string.IsNullOrWhiteSpace(req.WorkingDirectory)
                ? req.WorkingDirectory
                : Config.WorkspaceRoot;

        if (!Git.IsGitAvailable())
            throw new DispatchFailureException(4, new ErrorDetail("PROVIDER_UNAVAILABLE", "Git executable is not installed or unavailable on PATH.", "git"));

        GitRepositorySnapshot snap = await Git.GetStatusAsync(targetDir, ct).ConfigureAwait(false);
        return snap;
    }

    private Task<object?> ExecuteFsListAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string baseDir = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Config.WorkspaceRoot;
        string target = string.IsNullOrWhiteSpace(req.TargetPath) ? baseDir : req.TargetPath;
        (bool ok, string? resolved, string? err) = FileSystem.ResolveDirectoryTarget(target, baseDir);
        if (!ok || resolved is null)
            throw new DispatchFailureException(3, new ErrorDetail("DIRECTORY_NOT_FOUND", err ?? $"Directory not found: '{target}'.", "fs"));

        FsDirectoryListing listing = FileSystem.ListDirectory(resolved, req.Limit ?? 500, req.RegisteredProjectPaths);
        return Task.FromResult<object?>(listing);
    }

    private Task<object?> ExecuteFsInspectAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string baseDir = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Config.WorkspaceRoot;
        string target = FileSystem.ResolvePathRelativeTo(req.TargetPath!, baseDir);
        FsMetadataSnapshot meta = FileSystem.InspectPath(target, req.RegisteredProjectPaths);
        if (!meta.Exists)
            throw new DispatchFailureException(3, new ErrorDetail("NOT_FOUND", meta.ErrorMessage ?? $"Path not found: '{target}'.", "fs"));
        return Task.FromResult<object?>(meta);
    }

    private Task<object?> ExecuteFsPreviewAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string baseDir = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Config.WorkspaceRoot;
        string target = FileSystem.ResolvePathRelativeTo(req.TargetPath!, baseDir);
        int maxLines = req.Limit is > 0 ? Math.Clamp(req.Limit.Value, 1, 200) : 120;
        FsPreviewSnapshot preview = FileSystem.PreviewFile(target, maxBytes: 64 * 1024, maxLines: maxLines);
        if (!preview.Exists)
            throw new DispatchFailureException(3, new ErrorDetail("NOT_FOUND", preview.DisabledReason ?? $"File not found: '{target}'.", "fs"));
        return Task.FromResult<object?>(preview);
    }

    private Task<object?> ExecuteFsResolveAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string baseDir = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Config.WorkspaceRoot;
        (bool isDir, string? resolvedDir, string? err) = FileSystem.ResolveDirectoryTarget(req.TargetPath!, baseDir);
        string resolved = resolvedDir ?? FileSystem.ResolvePathRelativeTo(req.TargetPath!, baseDir);
        bool exists = isDir || File.Exists(PathNormalizer.EnsureLongPathPrefix(resolved));
        return Task.FromResult<object?>(new
        {
            input = req.TargetPath,
            workingDirectory = baseDir,
            resolvedPath = resolved,
            exists,
            isDirectory = isDir,
            note = exists ? null : err
        });
    }

    private Task<object?> ExecuteFsMkdirAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string baseDir = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Config.WorkspaceRoot;
        FsMutationResult res = FileSystem.CreateDirectory(baseDir, req.TargetPath!, req.RegisteredProjectPaths);
        EnsureMutationSucceeded(res);
        return Task.FromResult<object?>(res);
    }

    private Task<object?> ExecuteFsCopyAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string baseDir = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Config.WorkspaceRoot;
        IReadOnlyList<string> sources = ResolveSourceList(req, baseDir);
        string destDir = string.IsNullOrWhiteSpace(req.DestinationPath)
            ? baseDir
            : FileSystem.ResolvePathRelativeTo(req.DestinationPath, baseDir);
        FsMutationResult res = FileSystem.CopyItems(sources, destDir, req.RegisteredProjectPaths);
        EnsureMutationSucceeded(res);
        return Task.FromResult<object?>(res);
    }

    private Task<object?> ExecuteFsMoveAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string baseDir = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Config.WorkspaceRoot;
        IReadOnlyList<string> sources = ResolveSourceList(req, baseDir);
        string destRaw = string.IsNullOrWhiteSpace(req.DestinationPath) ? baseDir : req.DestinationPath;
        string destResolved = FileSystem.ResolvePathRelativeTo(destRaw, baseDir);

        bool destIsExistingDir = Directory.Exists(PathNormalizer.EnsureLongPathPrefix(destResolved));
        string? explicitSingleDst = (sources.Count == 1 && !destIsExistingDir) ? destResolved : null;
        string destDir = explicitSingleDst is not null
            ? (Path.GetDirectoryName(explicitSingleDst) ?? baseDir)
            : destResolved;

        FsMutationResult res = FileSystem.MoveItems(sources, destDir, explicitSingleDst, req.RegisteredProjectPaths);
        EnsureMutationSucceeded(res);
        return Task.FromResult<object?>(res);
    }

    private Task<object?> ExecuteFsRenameAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string baseDir = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Config.WorkspaceRoot;
        string target = FileSystem.ResolvePathRelativeTo(req.TargetPath!, baseDir);
        FsMutationResult res = FileSystem.RenameItem(target, req.NewName!, req.RegisteredProjectPaths);
        EnsureMutationSucceeded(res);
        return Task.FromResult<object?>(res);
    }

    private Task<object?> ExecuteFsDeleteAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string baseDir = !string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Config.WorkspaceRoot;
        IReadOnlyList<string> targets = ResolveSourceList(req, baseDir);
        FsMutationResult res = FileSystem.DeleteItems(targets, req.Permanent, req.RegisteredProjectPaths);
        EnsureMutationSucceeded(res);
        return Task.FromResult<object?>(res);
    }

    private object ExecuteTasksList(CapabilityInvocationRequest req)
    {
        ProcessSortField sort = req.Tag?.Trim().ToLowerInvariant() switch
        {
            "mem" or "memory" => ProcessSortField.Memory,
            "pid" => ProcessSortField.Pid,
            "name" => ProcessSortField.Name,
            _ => ProcessSortField.Cpu
        };
        int cap = Math.Clamp(req.Limit ?? 50, 1, 200);
        ProcessListSnapshot snap = Telemetry.GetProcesses(limit: cap, sort: sort, filter: req.Query, resolveOwners: req.Detailed);
        if (req.Detailed)
        {
            return new ProcessListSnapshot(snap.TopProcesses, snap.TotalProcessCount, snap.TotalWorkingSetBytes, snap.CapturedAtUtc);
        }

        // Compact default Agent CLI representation (pid, name, cpuPercent, workingSetMb) to minimize token cost.
        return new
        {
            topProcesses = snap.TopProcesses.Select(p => new
            {
                pid = p.Pid,
                name = p.Name,
                cpuPercent = Math.Round(p.CpuPercentApprox, 2),
                workingSetMb = Math.Round(p.WorkingSetBytes / (1024.0 * 1024.0), 1)
            }).ToArray(),
            totalProcessCount = snap.TotalProcessCount,
            totalWorkingSetMb = Math.Round(snap.TotalWorkingSetBytes / (1024.0 * 1024.0), 1),
            capturedAtUtc = snap.CapturedAtUtc,
            mode = "compact"
        };
    }

    private ProcessDetailedInspection ExecuteTaskInspect(CapabilityInvocationRequest req)
    {
        int pid = req.Pid ?? throw new DispatchFailureException(2, new ErrorDetail("MISSING_ARGUMENT", "Missing '--pid'.", "core"));
        ProcessDetailedInspection? detail = Telemetry.InspectProcess(pid);
        if (detail is null)
            throw new DispatchFailureException(3, new ErrorDetail("PROCESS_NOT_FOUND", $"Process PID {pid} was not found.", "windows"));
        return detail;
    }

    private async Task<object?> ExecuteTaskTerminateAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        int pid = req.Pid ?? req.ExpectedProcessIdentity?.Pid ?? throw new DispatchFailureException(2, new ErrorDetail("MISSING_ARGUMENT", "Missing '--pid'.", "core"));
        ProcessIdentityToken identity = req.ExpectedProcessIdentity ?? new ProcessIdentityToken(pid, 0, $"PID {pid}", null);
        ProcessTerminationResult res = req.ForceTerminate
            ? ProcessTermination.ForceTerminate(identity, secondConfirmationExplicit: req.Confirmed)
            : await ProcessTermination.TryGracefulCloseAsync(identity, ct).ConfigureAwait(false);

        if (!res.Success)
        {
            string code = res.ErrorCode ?? "TERMINATE_FAILED";
            int exitCode = code switch
            {
                "PROTECTED_PROCESS" or "ACCESS_DENIED" or "SECOND_CONFIRMATION_REQUIRED" => 2,
                "PROCESS_EXITED" or "PID_REUSED" => 3,
                _ => 1
            };
            throw new DispatchFailureException(exitCode, new ErrorDetail(code, res.Message, "windows"));
        }
        return res;
    }

    private IReadOnlyList<string> ResolveSourceList(CapabilityInvocationRequest req, string baseDir)
    {
        if (req.SourcePaths is { Count: > 0 })
            return req.SourcePaths.Select(s => FileSystem.ResolvePathRelativeTo(s, baseDir)).ToArray();

        if (!string.IsNullOrWhiteSpace(req.TargetPath))
            return [FileSystem.ResolvePathRelativeTo(req.TargetPath, baseDir)];

        throw new DispatchFailureException(2, new ErrorDetail("MISSING_ARGUMENT", $"Capability '{req.CapabilityId}' requires source path(s).", "core"));
    }

    private static void EnsureMutationSucceeded(FsMutationResult res)
    {
        if (res.Success)
            return;

        string code = res.ErrorCode ?? "FS_ERROR";
        int exitCode = code switch
        {
            "POLICY_BLOCKED" or "INVALID_NAME" or "INVALID_DESTINATION" or "EMPTY_SELECTION" => 2,
            "NOT_FOUND" or "DESTINATION_NOT_FOUND" => 3,
            _ => 1
        };

        string failedDetails = res.ItemResults.Count > 0
            ? string.Join("; ", res.ItemResults.Where(r => !r.Succeeded).Select(r => $"{Path.GetFileName(r.SourcePath)} ({r.ErrorCode}): {r.Message}"))
            : res.Message;

        string msg = res.ItemResults.Any(r => !r.Succeeded)
            ? $"{res.Message} [{failedDetails}]"
            : res.Message;

        throw new DispatchFailureException(exitCode, new ErrorDetail(code, msg, "fs"));
    }

    public IReadOnlyList<ToolAvailability> ProbeRelevantTools()
    {
        var specs = new (string Name, string[] Fallbacks)[]
        {
            ("wsctl", [Config.WsctlScriptPath]),
            ("ulvo", [Config.UlvoExecutable]),
            ("utavo", [UtavoProvider.ResolveUtavoExecutable() ?? string.Empty]),
            ("pwsh", [Config.PwshExecutable]),
            ("winget", [PackageProvider.ResolveWingetExecutable() ?? string.Empty]),
            ("scoop", [PackageProvider.ResolveScoopScript() ?? string.Empty]),
            ("git", []),
            ("dotnet", []),
            ("python", []),
            ("uv", []),
            ("rg", []),
            ("fd", []),
            ("fzf", []),
            ("yazi", []),
            ("lazygit", [])
        };

        var result = new List<ToolAvailability>(specs.Length);
        foreach ((string name, string[] fallbacks) in specs)
        {
            string? path = ProcessRunner.FindExecutableOnPath(name, fallbacks);
            result.Add(new ToolAvailability(name, path is not null, path));
        }
        return result;
    }

    private async Task<object?> ExecutePackagesListAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        int limit = req.Limit ?? 100;
        return await Packages.ListInstalledAsync(req.Query, limit, ct).ConfigureAwait(false);
    }

    private async Task<object?> ExecuteUtavoStatusAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        UtavoStatusResult res = await Utavo.GetStatusAsync(ct).ConfigureAwait(false);
        if (res.Status == ProviderStatus.Unavailable)
        {
            throw new DispatchFailureException(4, new ErrorDetail("UTAVO_UNAVAILABLE", res.ErrorMessage ?? "UTAVO is unavailable.", "utavo"));
        }
        if (res.Status == ProviderStatus.Timeout)
        {
            throw new DispatchFailureException(5, new ErrorDetail("UTAVO_TIMEOUT", res.ErrorMessage ?? "UTAVO timed out.", "utavo", Retryable: true));
        }
        if (res.Status == ProviderStatus.Error)
        {
            throw new DispatchFailureException(1, new ErrorDetail("UTAVO_ERROR", res.ErrorMessage ?? "UTAVO returned an error.", "utavo"));
        }
        return res;
    }

    private static Task<object?> ExecuteGuideAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        IReadOnlyList<GuideEntry> entries = GuideCatalog.Search(req.Query, req.Category, req.Limit ?? 50);
        return Task.FromResult<object?>(new
        {
            query = req.Query,
            provider = req.Category,
            returned = entries.Count,
            total = GuideCatalog.All.Count,
            entries
        });
    }

    private async Task<object?> ExecuteAssistContextAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        string cwd = !string.IsNullOrWhiteSpace(req.WorkingDirectory) && Directory.Exists(req.WorkingDirectory)
            ? req.WorkingDirectory
            : Environment.CurrentDirectory;

        TerminalShellProfile shellProfile = req.Tag?.Trim().ToLowerInvariant() switch
        {
            "cmd" => TerminalShellProfile.Cmd,
            "winps" or "windowspowershell" => TerminalShellProfile.WindowsPowerShell,
            _ => TerminalShellProfile.PowerShell
        };

        ProjectSummary? owningProject = req.ActiveProject;
        string probeTarget = !string.IsNullOrWhiteSpace(req.TargetPath)
            ? (Path.IsPathFullyQualified(req.TargetPath) ? req.TargetPath : Path.Combine(cwd, req.TargetPath))
            : cwd;

        if (owningProject is null)
        {
            try
            {
                WsctlProjectsResult wsRes = await Wsctl.GetProjectsAsync(ct).ConfigureAwait(false);
                if (wsRes.Projects.Count > 0)
                    owningProject = WorkstationContextBuilder.ResolveOwningProject(probeTarget, wsRes.Projects);
            }
            catch
            {
            }
        }

        UlvoProjectInspection? ulvoRuntime = null;
        string? inspectDir = owningProject?.FullPath
            ?? (File.Exists(probeTarget) ? Path.GetDirectoryName(probeTarget) : (Directory.Exists(probeTarget) ? probeTarget : null));
        if (!string.IsNullOrWhiteSpace(inspectDir) &&
            (File.Exists(Path.Combine(inspectDir, "ulvo.toml")) || owningProject is not null))
        {
            try
            {
                UlvoProjectInspection insp = await Ulvo.InspectProjectAsync(inspectDir, includeEnvStatus: false, ct).ConfigureAwait(false);
                if (insp.HasConnector)
                    ulvoRuntime = insp;
            }
            catch
            {
            }
        }

        WorkstationContextSnapshot snapshot = WorkstationContextBuilder.Build(
            shellProfile,
            cwd,
            req.TargetPath,
            owningProject,
            ulvoRuntime: ulvoRuntime);

        AssistantResponse? runAdvice = !string.IsNullOrWhiteSpace(req.TargetPath)
            ? FileRunAdvisor.AdviseHowToRun(req.TargetPath, snapshot)
            : null;

        AssistantResponse? queryAdvice = !string.IsNullOrWhiteSpace(req.Query)
            ? DeterministicWorkCtlAdvisor.Answer(req.Query, snapshot)
            : null;

        IReadOnlyList<GuideEntry> guides = GuideCatalog.SearchRanked(req.Query, req.Limit ?? 5);

        return new
        {
            context = snapshot,
            fileRunAdvice = runAdvice,
            queryAdvice,
            guides
        };
    }

    private Task<object?> ExecuteWorkspaceContextAsync(CapabilityInvocationRequest req, CancellationToken cancellationToken)
    {
        if (req.Limit.HasValue && (req.Limit.Value <= 0 || req.Limit.Value > WorkspaceIntelligenceSettings.MaxAllowedResultLimit))
        {
            throw new DispatchFailureException(
                2,
                new ErrorDetail(
                    "INVALID_ARGUMENTS",
                    $"--limit must be between 1 and {WorkspaceIntelligenceSettings.MaxAllowedResultLimit} (got {req.Limit.Value}).",
                    "core"));
        }

        string? settingsPathOverride = Environment.GetEnvironmentVariable(WorkCtlSettingsStore.SettingsPathEnvVar);
        WorkspaceIntelligenceSettings? wsSettings = null;
        if (!string.IsNullOrWhiteSpace(settingsPathOverride) && File.Exists(settingsPathOverride))
        {
            wsSettings = new WorkCtlSettingsStore(settingsPathOverride).Load().Settings.Workspace;
        }
        else
        {
            var defaultStore = new WorkCtlSettingsStore();
            if (File.Exists(defaultStore.SettingsFilePath))
                wsSettings = defaultStore.Load().Settings.Workspace;
        }

        string fallbackRoot = !string.IsNullOrWhiteSpace(Config.WorkspaceRoot) && Directory.Exists(Config.WorkspaceRoot)
            ? Config.WorkspaceRoot
            : Environment.CurrentDirectory;

        if (wsSettings is null)
        {
            wsSettings = new WorkspaceIntelligenceSettings { ManagedRoots = [fallbackRoot] };
        }
        else if (wsSettings.ManagedRoots is null || wsSettings.ManagedRoots.Count == 0)
        {
            wsSettings.ManagedRoots = [fallbackRoot];
        }

        string? explicitIndexPath = Environment.GetEnvironmentVariable("WORKCTL_WORKSPACE_INDEX_PATH");
        var indexStore = new WorkCtlNext.Workspace.WorkspaceKnowledgeIndexStore(
            string.IsNullOrWhiteSpace(explicitIndexPath) ? null : explicitIndexPath);
        var service = new WorkCtlNext.Workspace.WorkspaceKnowledgeService(indexStore);

        string targetPath = !string.IsNullOrWhiteSpace(req.TargetPath)
            ? req.TargetPath
            : (!string.IsNullOrWhiteSpace(req.WorkingDirectory) ? req.WorkingDirectory : Environment.CurrentDirectory);

        string? wsJson = File.Exists(Path.Combine(fallbackRoot, "workspace.json"))
            ? Path.Combine(fallbackRoot, "workspace.json")
            : null;

        WorkCtlNext.Workspace.WorkspaceSnapshotResult snapRes = service.GetOrReconcileSnapshot(
            wsSettings,
            fallbackWorkspaceRoot: fallbackRoot,
            wsctlWorkspaceJsonPath: wsJson,
            targetPathForLiveCheck: targetPath,
            allowStale: false,
            forceRefresh: false,
            cancellationToken: cancellationToken);

        WorkCtlNext.Workspace.WorkspaceIndexSnapshot snap = snapRes.Snapshot;
        WorkCtlNext.Workspace.WorkspaceContextResolution resolved = WorkCtlNext.Workspace.WorkspaceContextResolver.ResolvePath(snap, targetPath);

        int effectiveMax = Math.Clamp(wsSettings.MaxResultLimit, 1, WorkspaceIntelligenceSettings.MaxAllowedResultLimit);
        int limit = req.Limit ?? Math.Min(10, effectiveMax);

        IReadOnlyList<WorkCtlNext.Workspace.WorkspaceSearchHit> allHits = !string.IsNullOrWhiteSpace(req.Query)
            ? WorkCtlNext.Workspace.WorkspaceContextResolver.Search(snap, req.Query, scopeProjectId: resolved.Project?.ProjectId, limit: WorkspaceIntelligenceSettings.MaxAllowedResultLimit)
            : [];

        IReadOnlyList<WorkCtlNext.Workspace.WorkspaceKnowledgeRecord> allRuntimes = resolved.RuntimeBindings
            ?? (resolved.RuntimeBinding is not null ? [resolved.RuntimeBinding] : []);
        IReadOnlyList<WorkCtlNext.Workspace.WorkspaceKnowledgeRecord> allCandidates = resolved.IsAmbiguous
            ? resolved.CandidateProjects
            : [];

        var declaredActions = resolved.DeclaredActions.Take(limit).Select(a => new { name = a.DisplayName, summary = a.Summary }).ToList();
        var relevantDocs = resolved.RelevantDocs.Take(limit).Select(d => new { name = d.DisplayName, path = d.Path, summary = d.Summary }).ToList();
        var auditEvidence = resolved.VerificationRecords.Take(limit).Select(v => new { name = v.DisplayName, path = v.Path, summary = v.Summary }).ToList();
        var searchHits = allHits.Take(limit).Select(h => new { id = h.Record.StableId, type = h.Record.EntityType.ToString(), name = h.Record.DisplayName, path = h.Record.Path, layer = h.RetrievalLayer, score = h.Score }).ToList();
        var runtimeBindings = allRuntimes.Take(limit).Select(r => new { provider = r.Provider, name = r.DisplayName, summary = r.Summary, source = r.Source, freshness = r.Freshness.ToString() }).ToList();
        var ambiguousCandidates = allCandidates.Take(limit).Select(c => new { id = c.ProjectId, stableId = c.StableId, name = c.DisplayName, path = c.Path }).ToList();

        bool truncated =
            resolved.DeclaredActions.Count > limit ||
            resolved.RelevantDocs.Count > limit ||
            resolved.VerificationRecords.Count > limit ||
            allHits.Count > limit ||
            allRuntimes.Count > limit ||
            allCandidates.Count > limit;

        object payload = new
        {
            schemaVersion = snap.SchemaVersion,
            generation = snap.Generation,
            indexSource = snapRes.Source,
            wasReusedFromDisk = snapRes.WasReusedFromDisk,
            indexReadMs = snapRes.IndexReadMs,
            discoveryMs = snapRes.DiscoveryMs,
            indexState = snap.State.ToString(),
            freshness = resolved.Freshness.ToString(),
            lastReconciledUtc = snap.LastReconciledUtc,
            workspaceRoot = resolved.WorkspaceRoot,
            unavailableRoots = snapRes.UnavailableRoots,
            project = resolved.Project is null ? null : new
            {
                id = resolved.Project.ProjectId,
                stableId = resolved.Project.StableId,
                name = resolved.Project.DisplayName,
                path = resolved.Project.Path,
                registrationStatus = resolved.RegistrationStatus.ToString(),
                provider = resolved.Project.Provider
            },
            isAmbiguous = resolved.IsAmbiguous,
            ambiguityReason = resolved.AmbiguityReason,
            ambiguousCandidates,
            repository = resolved.Repository is null ? null : new
            {
                branch = resolved.Repository.SourceRevision,
                path = resolved.Repository.Path,
                isWorktree = resolved.Repository.EntityType == WorkCtlNext.Workspace.WorkspaceEntityType.Worktree
            },
            runtimeBinding = resolved.RuntimeBinding is null ? null : new
            {
                provider = resolved.RuntimeBinding.Provider,
                summary = resolved.RuntimeBinding.Summary,
                source = resolved.RuntimeBinding.Source,
                freshness = resolved.RuntimeBinding.Freshness.ToString()
            },
            runtimeBindings,
            declaredActions,
            relevantDocs,
            auditEvidence,
            searchHits,
            counts = new
            {
                limitApplied = limit,
                truncated,
                totalDeclaredActions = resolved.DeclaredActions.Count,
                totalRelevantDocs = resolved.RelevantDocs.Count,
                totalAuditEvidence = resolved.VerificationRecords.Count,
                totalSearchHits = allHits.Count,
                totalRuntimeBindings = allRuntimes.Count,
                totalAmbiguousCandidates = allCandidates.Count
            },
            warnings = snapRes.Warnings,
            provenanceNote = resolved.ProvenanceNote
        };

        return Task.FromResult<object?>(payload);
    }

    /// <summary>
    /// Optional settings override for deterministic testing or host-injected settings snapshots.
    /// When null, ExecuteCompleteAsync loads persisted WorkCtlSettings safely (defaulting to safe defaults if absent).
    /// </summary>
    public WorkCtlSettings? SettingsOverride { get; set; }

    private Task<object?> ExecuteCompleteAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        WorkCtlSettings effectiveSettings = SettingsOverride ?? new WorkCtlSettingsStore().Load().Settings;
        IntelligenceSettings intel = effectiveSettings.Intelligence ?? new IntelligenceSettings();

        string buffer = req.Query ?? string.Empty;
        int cursor = req.CursorPosition ?? buffer.Length;
        CompletionShellKind shell = (req.ShellName ?? "pwsh7").Trim().ToLowerInvariant() switch
        {
            "winps" or "powershell51" or "powershell" => CompletionShellKind.WindowsPowerShell51,
            "cmd" or "cmd.exe" => CompletionShellKind.Cmd,
            "tui" or "workctl" => CompletionShellKind.WorkCtlTui,
            _ => CompletionShellKind.PowerShell7
        };

        IReadOnlyDictionary<string, CommandToolSpec> cachedOverlay = ProviderDiscovery.GetCachedRuntimeCatalogOverlay();
        var structuredReq = new StructuredCompletionRequest(
            CommandBuffer: buffer,
            CursorPosition: cursor,
            Shell: shell,
            TerminalCwd: req.WorkingDirectory ?? Environment.CurrentDirectory,
            ActiveProjectId: req.ProjectId,
            Mode: CompletionSurfaceMode.NativeShell,
            MaxItems: req.Limit ?? 12,
            RuntimeToolOverrides: cachedOverlay.Count > 0 ? cachedOverlay : null,
            EnableCommandKnowledge: intel.EnableCommandKnowledge,
            IncludeWorkspaceContext: intel.EnableWorkspaceContextIntelligence,
            EnableContextualRanking: intel.EnableContextualRanking);

        StructuredCompletionResult res = StructuredCompletion.Complete(structuredReq, intel);
        return Task.FromResult<object?>(res);
    }

    private async Task<object?> ExecuteKnowledgeAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        IReadOnlyList<CommandToolSpec> tools = CommandKnowledgeCatalog.Search(req.Query);
        if (req.Detailed)
        {
            IReadOnlyDictionary<string, CommandToolSpec> overlay = await ProviderDiscovery
                .BuildRuntimeCatalogOverlayAsync(tools.Select(t => t.ToolId), forceRefresh: false, cancellationToken: ct)
                .ConfigureAwait(false);
            tools = tools.Select(t => overlay.TryGetValue(t.ToolId, out CommandToolSpec? ov) ? ov : t).ToList();
        }
        else
        {
            IReadOnlyDictionary<string, CommandToolSpec> cachedOverlay = ProviderDiscovery.GetCachedRuntimeCatalogOverlay();
            if (cachedOverlay.Count > 0)
                tools = tools.Select(t => cachedOverlay.TryGetValue(t.ToolId, out CommandToolSpec? ov) ? ov : t).ToList();
        }

        int limit = Math.Clamp(req.Limit ?? 25, 1, 50);
        return new
        {
            totalMatched = tools.Count,
            shellCompatibilityMatrix = WorkCtlNext.ShellIntegration.PowerShellIntegrationScripts.ShellCompatibilityMatrix,
            tools = tools.Take(limit).Select(t => new
            {
                toolId = t.ToolId,
                displayName = t.DisplayName,
                priority = t.Priority,
                verifiedVersion = t.VerifiedVersion,
                availability = t.Availability.ToString(),
                provenance = t.Provenance.ToString(),
                resolutionKind = t.ResolutionKind,
                executablePath = t.ExecutablePath,
                resolvedRealPath = t.ResolvedRealPath,
                subcommandCount = t.Subcommands.Count,
                globalOptionCount = t.GlobalOptions.Count,
                summary = t.Summary
            }).ToList()
        };
    }

    private static DispatchOutcome MakeError(int exitCode, string capId, DateTimeOffset now, long durationMs, ErrorDetail err, object? data = null)
        => new(exitCode, new CapabilityEnvelope<object?>(1, false, capId, now, "live", durationMs, data, err));

    private async Task<object?> ExecuteServiceControlCapabilityAsync(string capabilityId, CapabilityInvocationRequest req, CancellationToken ct)
    {
        if (req.QualifyDisposableService)
        {
            if (req.DryRun || !req.Confirmed)
            {
                throw new DispatchFailureException(
                    2,
                    new ErrorDetail("INVALID_QUALIFICATION_INVOCATION",
                        "'--qualify-disposable-service' requires explicit '--execute' and cannot be combined with '--dry-run'.",
                        "windows"));
            }

            ServiceQualificationExecutionResult qualRes = await ServiceControl.ExecuteQualificationViaBrokerAsync(
                capabilityId, req.Query ?? req.TargetPath, ct).ConfigureAwait(false);
            if (!qualRes.Succeeded)
            {
                throw new DispatchFailureException(
                    qualRes.ExitCode == 0 ? 1 : qualRes.ExitCode,
                    new ErrorDetail(qualRes.ErrorCode ?? qualRes.Status, qualRes.Message, "windows"),
                    qualRes);
            }
            return qualRes;
        }

        return ServiceControl.EvaluateServiceMutation(capabilityId, req.Query ?? req.TargetPath, req.DryRun, req.Confirmed);
    }

    private static int MapProviderExitCode(ProviderStatus status, ErrorDetail? err)
        => status switch
        {
            ProviderStatus.Unavailable => 4,
            ProviderStatus.Timeout => 5,
            _ when err?.Code is "WSCTL_CANCELLED" or "ULVO_CANCELLED" => 5,
            _ => 1
        };

    private sealed class DispatchFailureException(int exitCode, ErrorDetail detail, object? dataPayload = null) : Exception(detail.Message)
    {
        public int ExitCode { get; } = exitCode;
        public ErrorDetail Detail { get; } = detail;
        public object? DataPayload { get; } = dataPayload;
    }

    private async Task<object?> ExecuteProcStopAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        ProcessMutationResult res = await SystemMutation.ExecuteProcStopAsync(
            req.Pid!.Value, req.Confirmed, req.DryRun, req.ExpectedCreationTimeUtcTicks, ct,
            req.ApprovalId, req.ApprovalToken).ConfigureAwait(false);
        ThrowIfMutationFailed(res.Status, res.ErrorCode, res.Message, res);
        return res;
    }

    private async Task<object?> ExecuteProcKillAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        ProcessMutationResult res = await SystemMutation.ExecuteProcKillAsync(
            req.Pid!.Value, req.Confirmed, req.DryRun, req.ExpectedCreationTimeUtcTicks, ct,
            req.ApprovalId, req.ApprovalToken).ConfigureAwait(false);
        ThrowIfMutationFailed(res.Status, res.ErrorCode, res.Message, res);
        return res;
    }

    private async Task<object?> ExecuteProcPriorityAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        ProcessMutationResult res = await SystemMutation.ExecuteProcPriorityAsync(
            req.Pid!.Value, req.PriorityLevel, req.Confirmed, req.DryRun, req.ExpectedCreationTimeUtcTicks, ct,
            req.ApprovalId, req.ApprovalToken, req.ExpectedCurrentPriority).ConfigureAwait(false);
        ThrowIfMutationFailed(res.Status, res.ErrorCode, res.Message, res);
        return res;
    }

    private async Task<object?> ExecutePortFreeAsync(CapabilityInvocationRequest req, CancellationToken ct)
    {
        PortFreeResult res = await SystemMutation.ExecutePortFreeAsync(
            req.Port!.Value, req.Protocol, req.AddressFamily, req.LocalAddress, req.Pid,
            req.ForceTerminate, req.Confirmed, req.DryRun, req.ExpectedCreationTimeUtcTicks, ct,
            req.ApprovalId, req.ApprovalToken).ConfigureAwait(false);
        ThrowIfMutationFailed(res.Status, res.ErrorCode, res.Message, res);
        return res;
    }

    private static void ThrowIfMutationFailed(string status, string? errorCode, string message, object payload)
    {
        if (status is NativeMutationStatus.PreviewOnly or NativeMutationStatus.DryRunOnly or NativeMutationStatus.ReadOnly
            or NativeMutationStatus.Executed or NativeMutationStatus.VerifiedApplied or NativeMutationStatus.ProcessExitedPortReleased)
            return;

        int exitCode = status switch
        {
            NativeMutationStatus.Blocked or NativeMutationStatus.AmbiguousTarget => 2,
            NativeMutationStatus.NotFound or NativeMutationStatus.TargetChanged or NativeMutationStatus.GracefulStopUnsupported
                or NativeMutationStatus.ProcessExitUnconfirmed or NativeMutationStatus.ProcessExitedPortRebound
                or NativeMutationStatus.ProcessExitedPortStillPresent or NativeMutationStatus.PortVerificationUnavailable
                or NativeMutationStatus.AppliedReadbackUnavailable or NativeMutationStatus.AppliedReadbackMismatch => 3,
            NativeMutationStatus.Cancelled => 5,
            _ => 1
        };
        throw new DispatchFailureException(exitCode, new ErrorDetail(errorCode ?? status, message, "windows"), payload);
    }
}
