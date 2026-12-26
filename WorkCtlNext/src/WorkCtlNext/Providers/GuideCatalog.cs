namespace WorkCtlNext.Providers;

public sealed record GuideEntry(
    string Id,
    string Provider,
    string Command,
    string Summary,
    string Example,
    IReadOnlyList<string> Tags,
    string Category = "General",
    string Topic = "Commands",
    string Version = "current",
    string SideEffects = "Read-only");

public sealed record RankedGuideHit(GuideEntry Entry, int Score);

/// <summary>
/// Unified searchable workstation Knowledge Center & command guide backed by verified local tool interfaces.
/// Shared by the WorkCtl Terminal Guide overlay, Assistant RAG retrieval, completion context, and Agent CLI.
/// </summary>
public static class GuideCatalog
{
    public const int MinimumAssistantConfidenceScore = 24;

    private static readonly GuideEntry[] Entries =
    [
        // WorkCtl
        new("workctl.context", "workctl", "workctl context --json", "Return compact workstation, active project, git, and runtime context.", "workctl context --json", ["context", "machine", "agent"], "WorkCtl", "Agent & Context"),
        new("workctl.capabilities.compact", "workctl", "workctl capabilities --compact --json", "List registered WorkCtl capabilities in minimal agent-optimized JSON.", "workctl capabilities --compact --json", ["capabilities", "compact", "agent", "commands"], "WorkCtl", "Agent & Context"),
        new("workctl.project.list", "workctl", "workctl project list --json", "List registered WSCTL workspace projects (canonical alias for projects).", "workctl project list --json", ["projects", "project", "list", "wsctl"], "WorkCtl", "Projects"),
        new("workctl.project.inspect", "workctl", "workctl project inspect <project> --json", "Inspect a single registered WSCTL workspace project.", "workctl project inspect WorkCtlNext --json", ["project", "inspect", "wsctl"], "WorkCtl", "Projects"),
        new("workctl.projects", "workctl", "workctl projects --json", "List registered WSCTL workspace projects (legacy alias).", "workctl projects --json", ["projects", "wsctl"], "WorkCtl", "Projects"),
        new("workctl.tasks", "workctl", "workctl tasks --json --limit 25", "List top running Windows processes by memory/CPU.", "workctl tasks --json --limit 20", ["tasks", "processes", "cpu", "ram", "memory"], "WorkCtl", "Machine"),
        new("workctl.tasks.inspect", "workctl", "workctl tasks inspect --pid <PID> --json", "Inspect process identity, parent/children, and impact preview.", "workctl tasks inspect --pid 1234 --json", ["tasks", "inspect", "kill", "pid"], "WorkCtl", "Machine"),
        new("workctl.packages", "workctl", "workctl packages --json", "List installed Scoop and WinGet packages with provider identity.", "workctl packages --query git --json", ["packages", "winget", "scoop"], "WorkCtl", "Packages"),
        new("workctl.health", "workctl", "workctl health --json", "Check workstation CPU, memory, storage, and provider health.", "workctl health --json", ["health", "telemetry", "resources"], "WorkCtl", "Machine"),
        new("workctl.guide", "workctl", "workctl guide --query <term> --json", "Search verified workstation command guides.", "workctl guide --query ulvo --json", ["help", "guide", "docs"], "WorkCtl", "Knowledge Center"),
        new("workctl.assist.context", "workctl", "workctl assist-context [--path <file>] --json", "Return compact grounded workstation context, file-run advice, and relevant guides.", "workctl assist-context --json", ["assist", "ai", "context", "run", "file"], "WorkCtl", "Assistant"),
        new("workctl.live.status", "workctl", "workctl status --json", "Query live WorkCtl terminal instance status, protocol version, and state revision over local same-user Named Pipe IPC.", "workctl status --json", ["live", "ipc", "status", "window", "workspace", "revision"], "WorkCtl", "Live Control"),
        new("workctl.live.inspect", "workctl", "workctl session list --json", "Inspect live WorkCtl windows, workspaces, panes, and ConPTY terminal sessions.", "workctl session inspect --json", ["live", "ipc", "window", "workspace", "pane", "session", "inspect"], "WorkCtl", "Live Control"),
        new("workctl.live.mutate", "workctl", "workctl split right --expected-revision <n> --json", "Execute revision-checked non-destructive live layout and surface commands (split, focus, pane maximize/restore, workspace new/switch/save/restore, open).", "workctl open settings --expected-revision 1 --json", ["live", "ipc", "split", "focus", "workspace", "open", "maximize"], "WorkCtl", "Live Control", "current", "Revision-checked UI state update"),

        // WorkCtl SC.1 Native System Observability (Read-Only)
        new("workctl.sys.summary", "workctl", "workctl sys summary --json", "Inspect native OS edition/build, CPU topology, physical vs committed memory, uptime, storage, and security summary.", "workctl sys summary --json", ["sys", "system", "summary", "cpu", "ram", "memory", "uptime"], "WorkCtl", "System Control"),
        new("workctl.sys.health", "workctl", "workctl sys health --json", "Inspect read-only system memory load, volume saturation, process count, and degraded provider signals.", "workctl sys health --json", ["sys", "health", "pressure", "diagnostics"], "WorkCtl", "System Control"),
        new("workctl.sys.hardware", "workctl", "workctl sys hardware --json", "Inspect cached static CPU topology, physical RAM, and display adapters without serial numbers or keys.", "workctl sys hardware --json", ["sys", "hardware", "cpu", "gpu", "adapters"], "WorkCtl", "System Control"),
        new("workctl.sys.security", "workctl", "workctl sys security --json", "Inspect read-only UAC, VBS/HVCI configuration, and current elevation posture without modifying settings.", "workctl sys security --json", ["sys", "security", "uac", "vbs", "hvci"], "WorkCtl", "System Control"),
        new("workctl.proc.list", "workctl", "workctl proc list --json", "List running Windows processes (safe metadata only; omits command lines and environment variables).", "workctl proc list --limit 25 --json", ["proc", "process", "processes", "list", "pid"], "WorkCtl", "System Control"),
        new("workctl.proc.inspect", "workctl", "workctl proc inspect <pid> --json", "Inspect a single process by PID including parent/child counts, memory, and protection flags.", "workctl proc inspect 1234 --json", ["proc", "inspect", "pid", "process"], "WorkCtl", "System Control"),
        new("workctl.proc.tree", "workctl", "workctl proc tree --json", "Display causal Windows process tree accounting for parent exit and PID reuse.", "workctl proc tree --json", ["proc", "tree", "parent", "ppid"], "WorkCtl", "System Control"),
        new("workctl.proc.top", "workctl", "workctl proc top --json", "Sample bounded interval CPU deltas normalized as percent of total machine CPU (one-shot).", "workctl proc top --interval-ms 250 --json", ["proc", "top", "cpu", "delta"], "WorkCtl", "System Control"),
        new("workctl.monitor", "workctl", "workctl monitor", "Launch WorkCtl's integrated interactive system monitor (aliases: workctl top, workctl htop) with live search, sorting, expandable process tree, native ':' command mode, and views for System, Ports, Services (read-only), and Hardware.", "workctl monitor", ["monitor", "top", "htop", "btop", "processes", "interactive", "tui", "cpu", "memory"], "WorkCtl", "System Control"),
        new("workctl.port.list", "workctl", "workctl port list --json", "List native IPv4/IPv6 TCP and UDP endpoints with owning PID and binding scope.", "workctl port list --protocol tcp --state LISTEN --json", ["port", "ports", "tcp", "udp", "listen", "socket"], "WorkCtl", "System Control"),
        new("workctl.port.who", "workctl", "workctl port who <port> --json", "Find all IPv4/IPv6 TCP and UDP endpoints and owning processes bound to a local port.", "workctl port who 3000 --json", ["port", "who", "owner", "pid", "listen"], "WorkCtl", "System Control"),
        new("workctl.disk.list", "workctl", "workctl disk list --json", "List Windows volumes with drive type, filesystem, readiness, and capacities.", "workctl disk list --json", ["disk", "storage", "volumes", "drives"], "WorkCtl", "System Control"),
        new("workctl.disk.usage", "workctl", "workctl disk usage [path] --json", "Report containing volume usage for a local path (volume-scoped; does not recursively scan directories).", "workctl disk usage C:\\ --json", ["disk", "usage", "volume", "space"], "WorkCtl", "System Control"),
        new("workctl.power.mode", "workctl", "workctl power mode --json", "Observe user-configured AC/DC Windows power modes (Best Power Efficiency, Balanced, Best Performance) and effective power mode without mutating system state.", "workctl power mode list --json", ["power", "mode", "efficiency", "balanced", "performance", "ac", "dc"], "WorkCtl", "System Control"),
        new("workctl.power.mode.operator", "workctl", "workctl power mode --json", "Live power mode mutations require explicit operator authorization and remain LIVE_POWER_MUTATION_PENDING_OPERATOR until verified live on the target host.", "workctl power mode --json", ["power", "mutation", "operator", "pending", "authorization", "policy"], "WorkCtl", "System Control"),
        new("workctl.hardware.fan", "workctl", "workctl hardware fan --json", "Report honest fan sensor availability (LIVE_OEM_PROVIDER_NOT_CONNECTED when no trusted OEM telemetry provider is connected; never fabricates RPM values).", "workctl hardware providers --json", ["hardware", "fan", "rpm", "thermal", "oem", "providers", "unavailable"], "WorkCtl", "System Control"),
        new("workctl.fix.last", "workctl", "fix-last", "Inspect, copy, or explicitly insert a verified correction for the last failed command (non-zero exit required; insert-only; never auto-executes).", "fix-last", ["fix", "fix-last", "correction", "typo", "failed", "thefuck", "recovery"], "WorkCtl", "Intelligence"),

        // ULVO (Verified v1.6.3 Architecture & CLI)
        new("ulvo.architecture", "ulvo", "ulvo info", "ULVO (Unified Local Vault & Orchestrator) is a local Windows runtime and environment manager that stores deduplicated toolchains and Python/language environments in a protected vault and binds projects via connector manifests without polluting global PATH.", "ulvo info", ["ulvo", "architecture", "vault", "runtimes", "environments", "overview"], "ULVO", "Architecture", "v1.6.x (verified 1.6.3)"),
        new("ulvo.ls", "ulvo", "ulvo ls", "List managed ULVO toolchains and environments.", "ulvo ls", ["ulvo", "runtimes", "environments", "env", "list"], "ULVO", "Environments", "v1.6.3"),
        new("ulvo.info", "ulvo", "ulvo info", "Display ULVO installation, vault, and runtime summary.", "ulvo info", ["ulvo", "info", "vault", "status"], "ULVO", "Diagnostics", "v1.6.3"),
        new("ulvo.inspect", "ulvo", "ulvo inspect <project_path> --json", "Inspect a project's ULVO connector manifest and bound Python/toolchain runtimes in JSON.", "ulvo inspect . --json", ["ulvo", "inspect", "project", "binding", "connector"], "ULVO", "Projects", "v1.6.3"),
        new("ulvo.project", "ulvo", "ulvo project status", "Inspect or manage ULVO project runtime bindings.", "ulvo project status", ["ulvo", "project", "binding"], "ULVO", "Projects", "v1.6.3"),
        new("ulvo.toolchain", "ulvo", "ulvo toolchain list", "Inspect managed ULVO toolchains.", "ulvo toolchain list", ["ulvo", "toolchain", "compilers"], "ULVO", "Toolchains", "v1.6.3"),
        new("ulvo.inventory", "ulvo", "ulvo inventory", "Inspect ULVO local runtime inventory.", "ulvo inventory", ["ulvo", "inventory", "storage"], "ULVO", "Diagnostics", "v1.6.3"),

        // UTAVO (Verified v1.3.0 Architecture & CLI)
        new("utavo.architecture", "utavo", "utavo info", "UTAVO (Universal Test and Verification Orchestrator) is a qualification and verification workbench that discovers repository test architecture, resolves scoped test plans through execution providers (integrating with ULVO runtimes), enforces approval gates, and produces structured verification records.", "utavo info", ["utavo", "architecture", "qualification", "verification", "testing", "overview"], "UTAVO", "Architecture", "v1.0.x–v1.3.0"),
        new("utavo.info", "utavo", "utavo info", "Display UTAVO version, environment, and provider metadata.", "utavo info", ["utavo", "info", "version"], "UTAVO", "Diagnostics", "v1.3.0"),
        new("utavo.doctor", "utavo", "utavo doctor --json", "Run UTAVO diagnostic health checks and verify ULVO integration.", "utavo doctor --json", ["utavo", "doctor", "diagnostics", "health"], "UTAVO", "Diagnostics", "v1.3.0"),
        new("utavo.inspect", "utavo", "utavo inspect .", "Inspect repository test structure and capabilities.", "utavo inspect .", ["utavo", "inspect", "test", "discover"], "UTAVO", "Qualification", "v1.3.0"),
        new("utavo.suggest", "utavo", "utavo suggest", "Suggest verification suites for the current repository.", "utavo suggest", ["utavo", "suggest", "plan"], "UTAVO", "Qualification", "v1.3.0"),
        new("utavo.verify.plan", "utavo", "utavo verify plan <project_id> --json", "Compute a consolidated UTAVO verification plan without executing suites.", "utavo verify plan <project_id> --json", ["utavo", "verify", "plan", "qualification"], "UTAVO", "Qualification", "v1.3.0"),
        new("utavo.verify.run", "utavo", "utavo verify run <project_id> --approve --plan-id <plan_id> --json", "Execute an explicitly approved UTAVO verification plan.", "utavo verify run <project_id> --approve --plan-id <plan_id> --json", ["utavo", "verify", "run", "approve"], "UTAVO", "Qualification", "v1.3.0", "Executes approved verification plan"),

        // WSCTL
        new("wsctl.list", "wsctl", "wsctl list", "List all registered workspace projects from workspace.json.", "wsctl list", ["wsctl", "projects", "workspace"], "WSCTL", "Projects"),
        new("wsctl.doctor", "wsctl", "wsctl doctor", "Verify workspace structure and repository health.", "wsctl doctor", ["wsctl", "doctor", "health"], "WSCTL", "Diagnostics"),

        // WinGet & Scoop
        new("winget.list", "winget", "winget list --disable-interactivity", "List installed Windows packages managed or detected by WinGet.", "winget list --disable-interactivity", ["winget", "packages", "installed"], "WinGet", "Packages"),
        new("winget.search", "winget", "winget search <query>", "Search WinGet package repositories.", "winget search ripgrep", ["winget", "search", "packages"], "WinGet", "Packages"),
        new("winget.upgrade", "winget", "winget upgrade", "Check available package upgrades in WinGet (read-only when no target).", "winget upgrade", ["winget", "upgrade", "updates"], "WinGet", "Packages"),
        new("scoop.list", "scoop", "scoop list", "List user-scoped Scoop packages and buckets.", "scoop list", ["scoop", "packages", "installed"], "Scoop", "Packages"),
        new("scoop.status", "scoop", "scoop status", "Check outdated Scoop packages without mutating.", "scoop status", ["scoop", "updates", "status"], "Scoop", "Packages"),
        new("scoop.search", "scoop", "scoop search <query>", "Search configured Scoop buckets.", "scoop search fd", ["scoop", "search", "packages"], "Scoop", "Packages"),

        // PowerShell, CMD, Git & Fast CLI Tools
        new("pwsh.gci", "powershell", "Get-ChildItem -Force", "List files including hidden items in PowerShell.", "Get-ChildItem -Force | Sort-Object Length -Descending", ["powershell", "files", "ls", "hidden", "directory"], "PowerShell", "Files"),
        new("pwsh.processes.ram", "powershell", "Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 15", "List top memory-consuming processes in PowerShell.", "Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 15 Name, Id, @{N='MB';E={[math]::Round($_.WS/1MB,1)}}", ["powershell", "process", "processes", "ram", "memory", "top", "consuming"], "PowerShell", "Processes"),
        new("pwsh.ports", "powershell", "Get-NetTCPConnection -State Listen", "Inspect listening TCP ports and owning process IDs.", "Get-NetTCPConnection -State Listen | Select-Object LocalAddress, LocalPort, OwningProcess", ["powershell", "network", "port", "ports", "listen", "tcp"], "PowerShell", "Networking"),
        new("pwsh.services", "powershell", "Get-Service | Where-Object Status -eq Running", "Inspect running Windows services natively.", "Get-Service | Where-Object Status -eq Running | Select-Object -First 20", ["powershell", "services", "windows"], "PowerShell", "System"),
        new("pwsh.disk", "powershell", "Get-PSDrive -PSProvider FileSystem", "Check free and used space on mounted drives.", "Get-PSDrive -PSProvider FileSystem", ["powershell", "disk", "storage", "drive", "space"], "PowerShell", "Storage"),
        new("cmd.where", "cmd", "where <executable>", "Locate executable resolution order on Windows PATH.", "where pwsh", ["cmd", "path", "which", "locate", "executable"], "CMD", "System"),
        new("win.shutdown", "windows", "shutdown /s /t <seconds>", "Schedule or abort Windows shutdown/restart (/s shut down, /r restart, /t 0-315360000 seconds, /a abort; /f forces app close and is destructive).", "shutdown /a", ["shutdown", "restart", "reboot", "timeout", "windows", "power", "abort"], "Windows", "System", "current", "Destructive when /s, /r, /p, or /f is executed"),
        new("win.taskkill", "windows", "taskkill /pid <pid>", "Terminate a Windows process by PID (/pid) or image name (/im); /t kills child tree and /f forces termination (destructive).", "taskkill /?", ["taskkill", "kill", "process", "pid", "terminate", "windows"], "Windows", "System", "current", "Mutating/Destructive when executed"),
        new("win.tasklist", "windows", "tasklist /fi \"IMAGENAME eq pwsh.exe\"", "Display currently running Windows processes with optional filter (/fi), format (/fo), or hosted services (/svc).", "tasklist /svc", ["tasklist", "processes", "pid", "services", "windows"], "Windows", "System"),
        new("win.sc", "windows", "sc query <serviceName>", "Inspect or control Windows services via Service Control Manager (query, queryex, qc are read-only; start/stop/config mutate; delete is destructive).", "sc qc Spooler", ["sc", "service", "services", "scm", "windows"], "Windows", "System"),
        new("win.powercfg", "windows", "powercfg /getactivescheme", "Inspect Windows power schemes (/list, /getactivescheme, /query, /a) or generate diagnostics (/batteryreport, /requests).", "powercfg /list", ["powercfg", "power", "scheme", "sleep", "battery", "windows"], "Windows", "System"),
        new("win.ipconfig", "windows", "ipconfig /all", "Display Windows TCP/IP adapter configuration (/all, /displaydns) or manage DNS/DHCP (/flushdns, /renew).", "ipconfig /all", ["ipconfig", "network", "ip", "dns", "dhcp", "windows"], "Windows", "Networking"),
        new("win.netstat", "windows", "netstat -ano", "Display active TCP/UDP connections, listening ports, and owning process IDs (-a, -n, -o).", "netstat -ano", ["netstat", "ports", "tcp", "udp", "connections", "windows"], "Windows", "Networking"),
        new("win.whoami", "windows", "whoami /priv", "Display current Windows user identity (/user), group memberships (/groups), or security privileges (/priv).", "whoami /all", ["whoami", "user", "groups", "privileges", "sid", "windows"], "Windows", "Security"),
        new("win.systeminfo", "windows", "systeminfo /fo LIST", "Display Windows OS version, boot time, hardware summary, and installed hotfixes.", "systeminfo /fo LIST", ["systeminfo", "os", "hardware", "hotfix", "windows"], "Windows", "System"),
        new("git.status", "git", "git status -sb", "Compact branch and working-tree status.", "git status -sb", ["git", "vcs", "branch", "changes", "status"], "Git", "Status"),
        new("git.diff", "git", "git diff --stat", "Show compact summary of modified files in working tree.", "git diff --stat", ["git", "diff", "changes"], "Git", "Diff"),
        new("git.log", "git", "git log --oneline --graph -n 15", "Compact commit graph.", "git log --oneline --graph -n 15", ["git", "log", "history", "commits"], "Git", "History"),
        new("dotnet.build", "dotnet", "dotnet build -c Release", "Build a .NET solution or project in Release configuration.", "dotnet build -c Release", ["dotnet", "csharp", "build", "compile"], "Development", ".NET", "current", "Writes build output"),
        new("dotnet.test", "dotnet", "dotnet test", "Run unit tests in a .NET solution or project.", "dotnet test", ["dotnet", "test", "xunit", "tests"], "Development", ".NET", "current", "Executes test suite"),
        new("python.run", "python", "python <script.py>", "Run a Python script using the active Python interpreter.", "python main.py", ["python", "run", "script"], "Development", "Python", "current", "Executes script"),
        new("rg.search", "ripgrep", "rg <pattern>", "Fast recursive text search respecting .gitignore.", "rg --line-number ConPty src/", ["rg", "ripgrep", "search", "grep", "text"], "Development", "Search"),
        new("fd.find", "fd", "fd <pattern>", "Fast file finder respecting .gitignore.", "fd -e cs src/", ["fd", "find", "files", "search"], "Development", "Search")
    ];

    public static IReadOnlyList<GuideEntry> All => Entries;

    public enum GuideToolStatus
    {
        Unknown = 0,
        InstalledVerified = 1,
        InstalledUnverified = 2,
        Unavailable = 3,
        VersionMismatch = 4,
        Stale = 5
    }

    public sealed record ContextualGuideHit(
        GuideEntry Entry,
        double Score,
        bool IsExactMatch,
        GuideToolStatus ToolStatus,
        string MatchReason);

    private sealed class IndexedGuideEntry
    {
        public required GuideEntry Entry { get; init; }
        public required HashSet<string> CommandTokens { get; init; }
        public required HashSet<string> SummaryTokens { get; init; }
        public required HashSet<string> TagTokens { get; init; }
        public required HashSet<string> FlagTokens { get; init; }
        public required int DocLength { get; init; }
    }

    private static readonly IndexedGuideEntry[] IndexedEntries;
    private static readonly Dictionary<string, double> IdfByToken;
    private static readonly double AvgDocLength;

    static GuideCatalog()
    {
        var list = new IndexedGuideEntry[Entries.Length];
        var df = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long totalLen = 0;

        for (int i = 0; i < Entries.Length; i++)
        {
            GuideEntry e = Entries[i];
            var cmdToks = Tokenize(e.Command).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sumToks = Tokenize(e.Summary).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tagToks = e.Tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var flagToks = ExtractFlags(e.Command, e.Example);
            int docLen = cmdToks.Count + sumToks.Count + tagToks.Count;
            totalLen += docLen;

            var union = new HashSet<string>(cmdToks, StringComparer.OrdinalIgnoreCase);
            union.UnionWith(sumToks);
            union.UnionWith(tagToks);
            foreach (string t in union)
                df[t] = df.TryGetValue(t, out int c) ? c + 1 : 1;

            list[i] = new IndexedGuideEntry
            {
                Entry = e,
                CommandTokens = cmdToks,
                SummaryTokens = sumToks,
                TagTokens = tagToks,
                FlagTokens = flagToks,
                DocLength = Math.Max(1, docLen)
            };
        }

        IndexedEntries = list;
        AvgDocLength = Entries.Length > 0 ? Math.Max(1.0, (double)totalLen / Entries.Length) : 1.0;
        IdfByToken = new Dictionary<string, double>(df.Count, StringComparer.OrdinalIgnoreCase);
        double n = Math.Max(1, Entries.Length);
        foreach (KeyValuePair<string, int> kv in df)
        {
            IdfByToken[kv.Key] = Math.Log(1.0 + (n - kv.Value + 0.5) / (kv.Value + 0.5));
        }
    }

    private static HashSet<string> ExtractFlags(string command, string example)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string src in new[] { command, example })
        {
            if (string.IsNullOrWhiteSpace(src)) continue;
            foreach (string part in src.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith('-') && part.Length >= 2)
                    set.Add(part.TrimEnd(',', ';', ')', ']'));
            }
        }
        return set;
    }

    public static IReadOnlyList<string> Categories { get; } =
        Entries.Select(e => e.Category).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static IReadOnlyList<GuideEntry> Search(string? query, string? provider = null, int limit = 50)
    {
        IEnumerable<GuideEntry> seq = Entries;
        if (!string.IsNullOrWhiteSpace(provider))
        {
            string p = provider.Trim();
            seq = seq.Where(e => string.Equals(e.Provider, p, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Category, p, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            seq = seq.Where(e =>
                e.Command.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Provider.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Topic.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        return seq.Take(Math.Clamp(limit, 1, 200)).ToList();
    }

    /// <summary>
    /// Contextual Guide search (R8.1F): pre-tokenized exact-match > BM25-style IDF ranking,
    /// flag &amp; diagnostic error-code matching, runtime-family filtering (preserving mixed-runtime projects),
    /// and explicit tool availability/freshness classification.
    /// </summary>
    /// <summary>
    /// Phase 4B Stage B5: Synchronous, non-blocking service-aware contextual Guide search.
    /// Boosts entries relevant to active observed development services (e.g. ports, processes,
    /// runtimes, verification) without blocking Guide opening or leaking secrets.
    /// </summary>
    public static IReadOnlyList<ContextualGuideHit> SearchContextualWithServices(
        string? query,
        IReadOnlyCollection<string>? runtimeFamilies,
        IReadOnlyDictionary<string, GuideToolStatus>? toolStatuses,
        IReadOnlyDictionary<string, Intelligence.CommandToolSpec>? dynamicProviders,
        Intelligence.SessionDevelopmentServiceSnapshot? activeServices,
        int limit = 12)
    {
        var hits = SearchContextual(query, runtimeFamilies, toolStatuses, dynamicProviders, Math.Max(limit, 16)).ToList();
        if (activeServices is null || activeServices.ObservationUnavailable ||
            (activeServices.Services.Count == 0 && activeServices.DeclaredHints.Count == 0))
        {
            return hits.Take(limit).ToList();
        }

        var activeRuntimeTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasLiveService = activeServices.Services.Any(s =>
            s.LifecycleState is Intelligence.DevServiceLifecycleState.Running or Intelligence.DevServiceLifecycleState.Responding);
        foreach (Intelligence.ObservedDevelopmentService svc in activeServices.Services)
        {
            string proc = svc.OwningProcess?.ProcessName ?? string.Empty;
            if (proc.Contains("python", StringComparison.OrdinalIgnoreCase)) activeRuntimeTokens.Add("python");
            if (proc.Contains("node", StringComparison.OrdinalIgnoreCase)) activeRuntimeTokens.Add("node");
            if (proc.Contains("dotnet", StringComparison.OrdinalIgnoreCase)) activeRuntimeTokens.Add("dotnet");
        }
        foreach (Intelligence.DeclaredServiceEndpointHint hint in activeServices.DeclaredHints)
        {
            if (!string.IsNullOrWhiteSpace(hint.Ecosystem))
                activeRuntimeTokens.Add(hint.Ecosystem);
        }

        var reranked = new List<ContextualGuideHit>(hits.Count);
        foreach (ContextualGuideHit h in hits)
        {
            double boost = 0;
            string reason = h.MatchReason;
            if (hasLiveService &&
                (h.Entry.Tags.Any(t => t.Equals("ports", StringComparison.OrdinalIgnoreCase) || t.Equals("processes", StringComparison.OrdinalIgnoreCase) || t.Equals("qualification", StringComparison.OrdinalIgnoreCase))))
            {
                boost += 4.5;
                reason = string.IsNullOrWhiteSpace(reason) ? "Active development service context" : $"{reason}; active service context";
            }
            if (activeRuntimeTokens.Count > 0 &&
                (activeRuntimeTokens.Contains(h.Entry.Provider) || h.Entry.Tags.Any(t => activeRuntimeTokens.Contains(t))))
            {
                boost += 5.0;
                reason = string.IsNullOrWhiteSpace(reason) ? "Matches observed service runtime" : $"{reason}; service runtime match";
            }
            reranked.Add(boost > 0 ? h with { Score = h.Score + boost, MatchReason = reason } : h);
        }

        return reranked
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.Entry.Command, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    /// <summary>
    /// Contextual Guide search merging curated GuideCatalog entries with dynamically discovered
    /// provider capabilities from ProviderKnowledgeDiscoveryService (R8.2A.2 Phase 1 Scenario G).
    /// </summary>
    public static IReadOnlyList<ContextualGuideHit> SearchContextual(
        string? query,
        IReadOnlyCollection<string>? runtimeFamilies,
        IReadOnlyDictionary<string, GuideToolStatus>? toolStatuses,
        IReadOnlyDictionary<string, Intelligence.CommandToolSpec>? dynamicProviders,
        int limit = 12)
    {
        var baseHits = SearchContextual(query, runtimeFamilies, toolStatuses, limit).ToList();
        if (dynamicProviders is null || dynamicProviders.Count == 0)
            return baseHits;

        string trimmed = query?.Trim() ?? string.Empty;
        var seenCommands = new HashSet<string>(baseHits.Select(h => h.Entry.Command), StringComparer.OrdinalIgnoreCase);
        var added = new List<ContextualGuideHit>();

        foreach (Intelligence.CommandToolSpec spec in dynamicProviders.Values.DistinctBy(s => s.ToolId, StringComparer.OrdinalIgnoreCase))
        {
            if (spec.Availability == Intelligence.CommandAvailabilityState.Unavailable)
                continue;

            foreach (Intelligence.CommandSubcommandSpec sub in spec.Subcommands)
            {
                if (sub.Provenance != Intelligence.CommandKnowledgeProvenance.VerifiedCliProbe)
                    continue;

                string fullCmd = $"{spec.ToolId} {sub.FullPath}".Trim();
                if (!seenCommands.Add(fullCmd))
                    continue;

                bool matches = string.IsNullOrEmpty(trimmed) ||
                    fullCmd.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                    sub.Summary.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                    spec.ToolId.Contains(trimmed, StringComparison.OrdinalIgnoreCase);

                if (!matches)
                    continue;

                var entry = new GuideEntry(
                    Id: $"dyn.{spec.ToolId.ToLowerInvariant()}.{sub.FullPath.Replace(' ', '.')}",
                    Provider: spec.DisplayName,
                    Category: "Discovered Capabilities",
                    Topic: $"{spec.DisplayName} ({spec.VerifiedVersion ?? "verified"})",
                    Command: fullCmd,
                    Summary: sub.Summary,
                    Example: sub.Usage,
                    Tags: [spec.ToolId, sub.FullPath, "discovered", "verified"]);

                if (!MatchesRuntimeFamilies(entry, runtimeFamilies))
                    continue;

                double score;
                bool isExact;
                if (string.IsNullOrEmpty(trimmed))
                {
                    score = 8.0;
                    isExact = false;
                }
                else if (fullCmd.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    score = 140.0;
                    isExact = true;
                }
                else if (fullCmd.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    score = 75.0;
                    isExact = false;
                }
                else
                {
                    score = 50.0;
                    isExact = false;
                }

                GuideToolStatus resolvedStatus = (toolStatuses is not null &&
                    toolStatuses.TryGetValue(spec.ToolId, out GuideToolStatus explicitStatus))
                    ? explicitStatus
                    : GuideToolStatus.InstalledVerified;

                added.Add(new ContextualGuideHit(
                    entry,
                    score,
                    isExact,
                    resolvedStatus,
                    $"VERIFIED_PROVIDER_DISCOVERY ({spec.VerifiedVersion ?? "verified"})"));
            }
        }

        if (added.Count == 0)
            return baseHits;

        return added
            .Concat(baseHits)
            .OrderByDescending(h => h.Score)
            .Take(Math.Clamp(limit, 1, 50))
            .ToList();
    }

    public static IReadOnlyList<ContextualGuideHit> SearchContextual(
        string? query,
        IReadOnlyCollection<string>? runtimeFamilies = null,
        IReadOnlyDictionary<string, GuideToolStatus>? toolStatuses = null,
        int limit = 12)
    {
        int capped = Math.Clamp(limit, 1, 50);
        string trimmed = query?.Trim() ?? string.Empty;
        var results = new List<ContextualGuideHit>();

        // Direct authoritative diagnostic error code lookup (e.g. CS0103, E0382, AssertionError)
        if (!string.IsNullOrEmpty(trimmed) && TryGetAuthoritativeDiagnosticExplanation(trimmed, out string diagExpl))
        {
            var diagEntry = new GuideEntry(
                Id: $"diag.{trimmed.ToLowerInvariant()}",
                Provider: "Diagnostics",
                Category: "Error Codes",
                Topic: "Diagnostic Reference",
                Command: trimmed,
                Summary: diagExpl,
                Example: trimmed,
                Tags: [trimmed, "error", "diagnostic"]);
            results.Add(new ContextualGuideHit(diagEntry, 200.0, true, GuideToolStatus.InstalledVerified, "Exact diagnostic code match"));
        }

        if (string.IsNullOrEmpty(trimmed))
        {
            for (int i = 0; i < IndexedEntries.Length && results.Count < capped; i++)
            {
                GuideEntry e = IndexedEntries[i].Entry;
                if (!MatchesRuntimeFamilies(e, runtimeFamilies))
                    continue;
                GuideToolStatus status = ResolveToolStatus(e.Provider, toolStatuses);
                results.Add(new ContextualGuideHit(e, 10.0, false, status, "Catalog entry"));
            }
            return results;
        }

        string[] tokens = Tokenize(trimmed)
            .Where(t => !StopWords.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        HashSet<string> queryFlags = ExtractFlags(trimmed, string.Empty);

        const double k1 = 1.2;
        const double b = 0.75;

        for (int i = 0; i < IndexedEntries.Length; i++)
        {
            IndexedGuideEntry idx = IndexedEntries[i];
            GuideEntry entry = idx.Entry;

            if (!MatchesRuntimeFamilies(entry, runtimeFamilies))
                continue;

            if (string.Equals(entry.Topic, "Architecture", StringComparison.OrdinalIgnoreCase) &&
                !tokens.Any(t => string.Equals(t, entry.Provider, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(t, entry.Category, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            double score = 0.0;
            bool isExact = false;
            string reason = "BM25 term match";

            if (string.Equals(entry.Command, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                score += 140.0;
                isExact = true;
                reason = "Exact command match";
            }
            else if (entry.Command.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                score += 75.0;
                reason = "Command prefix match";
            }

            foreach (string qf in queryFlags)
            {
                if (idx.FlagTokens.Contains(qf))
                {
                    score += 90.0;
                    isExact = true;
                    reason = $"Exact flag match ({qf})";
                }
            }

            double norm = 1.0 - b + b * (idx.DocLength / AvgDocLength);
            foreach (string tok in tokens)
            {
                double idf = IdfByToken.TryGetValue(tok, out double w) ? w : 1.0;
                double tf = 0.0;
                if (string.Equals(entry.Provider, tok, StringComparison.OrdinalIgnoreCase)) tf += 3.0;
                if (string.Equals(entry.Category, tok, StringComparison.OrdinalIgnoreCase)) tf += 1.8;
                if (idx.TagTokens.Contains(tok)) tf += 2.4;
                else if (tok.Length >= 4 && entry.Tags.Any(t => t.StartsWith(tok, StringComparison.OrdinalIgnoreCase))) tf += 1.1;
                if (idx.CommandTokens.Contains(tok)) tf += 2.2;
                if (idx.SummaryTokens.Contains(tok)) tf += 1.0;
                if (entry.Id.Equals(tok, StringComparison.OrdinalIgnoreCase)) tf += 2.5;

                if (tf > 0.0)
                    score += idf * ((tf * (k1 + 1.0)) / (tf + k1 * norm)) * 12.0;
            }

            if (score > 0.0)
            {
                GuideToolStatus status = ResolveToolStatus(entry.Provider, toolStatuses);
                results.Add(new ContextualGuideHit(entry, Math.Round(score, 2), isExact, status, reason));
            }
        }

        results.Sort(static (a, bHit) =>
        {
            int cmp = bHit.IsExactMatch.CompareTo(a.IsExactMatch);
            if (cmp != 0) return cmp;
            cmp = bHit.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Entry.Id, bHit.Entry.Id);
        });

        if (results.Count > capped)
            results.RemoveRange(capped, results.Count - capped);

        return results;
    }

    private static bool IsUnassignedRuntimeSentinel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        string trimmed = value.Trim();
        return trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("n/a", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("null", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesRuntimeFamilies(GuideEntry entry, IReadOnlyCollection<string>? runtimeFamilies)
    {
        if (runtimeFamilies is null || runtimeFamilies.Count == 0)
            return true;

        bool hasEffectiveRuntime = false;
        foreach (string fam in runtimeFamilies)
        {
            if (IsUnassignedRuntimeSentinel(fam)) continue;
            hasEffectiveRuntime = true;
            string f = fam.Trim();
            if (string.Equals(entry.Provider, f, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Category, f, StringComparison.OrdinalIgnoreCase) ||
                entry.Tags.Any(t => string.Equals(t, f, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // If all supplied runtime values were sentinels (e.g. "none"), do not filter out the catalog.
        return !hasEffectiveRuntime;
    }

    private static GuideToolStatus ResolveToolStatus(string provider, IReadOnlyDictionary<string, GuideToolStatus>? toolStatuses)
    {
        if (toolStatuses is not null && toolStatuses.TryGetValue(provider, out GuideToolStatus status))
            return status;
        return GuideToolStatus.Unknown;
    }

    /// <summary>
    /// Word-boundary-aware deterministic retrieval for natural-language assistant queries.
    /// Uses the pre-tokenized static index (R8.1F) for zero per-query HashSet allocations.
    /// </summary>
    public static IReadOnlyList<RankedGuideHit> SearchRankedWithScores(string? query, int limit = 6, int minScore = 1)
    {
        int capped = Math.Clamp(limit, 1, 50);
        if (string.IsNullOrWhiteSpace(query))
            return [];

        string[] tokens = Tokenize(query)
            .Where(t => !StopWords.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (tokens.Length == 0)
            return [];

        var scored = new List<RankedGuideHit>();
        for (int i = 0; i < IndexedEntries.Length; i++)
        {
            IndexedGuideEntry idx = IndexedEntries[i];
            GuideEntry entry = idx.Entry;

            if (string.Equals(entry.Topic, "Architecture", StringComparison.OrdinalIgnoreCase) &&
                !tokens.Any(t => string.Equals(t, entry.Provider, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(t, entry.Category, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            int score = 0;
            for (int tIdx = 0; tIdx < tokens.Length; tIdx++)
            {
                string tok = tokens[tIdx];
                if (string.Equals(entry.Provider, tok, StringComparison.OrdinalIgnoreCase)) score += 36;
                if (string.Equals(entry.Category, tok, StringComparison.OrdinalIgnoreCase)) score += 20;
                if (idx.TagTokens.Contains(tok)) score += 28;
                else if (tok.Length >= 4 && entry.Tags.Any(t => t.StartsWith(tok, StringComparison.OrdinalIgnoreCase))) score += 14;
                if (idx.CommandTokens.Contains(tok)) score += 22;
                if (idx.SummaryTokens.Contains(tok)) score += 12;
                if (entry.Id.Equals(tok, StringComparison.OrdinalIgnoreCase)) score += 30;
            }
            if (score >= minScore)
                scored.Add(new RankedGuideHit(entry, score));
        }

        scored.Sort(static (a, bHit) =>
        {
            int cmp = bHit.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Entry.Id, bHit.Entry.Id);
        });

        if (scored.Count > capped)
            scored.RemoveRange(capped, scored.Count - capped);

        return scored;
    }

    public static IReadOnlyList<GuideEntry> SearchRanked(string? query, int limit = 6)
        => SearchRankedWithScores(query, limit, minScore: 1).Select(h => h.Entry).ToList();

    private static IEnumerable<string> Tokenize(string text)
        => text.ToLowerInvariant()
            .Split([' ', '\t', '\r', '\n', ',', '.', '?', '!', ':', ';', '/', '\\', '"', '\'', '(', ')', '[', ']'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "how", "do", "does", "can", "the", "this", "that", "for", "with", "from", "into",
        "what", "which", "show", "me", "my", "to", "in", "on", "of", "is", "are", "and", "or", "all",
        "hi", "hey", "hello", "thanks", "thank", "please", "ok", "okay", "yes", "no", "yo",
        "system", "management", "tool", "overview"
    };

    private static readonly IReadOnlyDictionary<string, string> AuthoritativeDiagnosticDefinitions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CS0103"] = "The name does not exist in the current context.",
            ["CS0246"] = "The type or namespace name could not be found (missing using directive or assembly reference).",
            ["CS1002"] = "Syntax error: semicolon (;) expected.",
            ["CS0029"] = "Cannot implicitly convert between incompatible types.",
            ["E0382"] = "Borrow of moved value: value used after ownership moved in Rust.",
            ["E0425"] = "Cannot find value or identifier in this scope.",
            ["E0308"] = "Mismatched types in Rust expression or signature.",
            ["AssertionError"] = "A test assertion evaluated to false (actual value did not match expected value).",
            ["NameError"] = "Python identifier is not defined in the current scope.",
            ["ModuleNotFoundError"] = "Python module could not be located in the active environment.",
            ["SyntaxError"] = "Python source contains invalid syntax.",
            ["TypeError"] = "Operation or function applied to an object of inappropriate type.",
            ["LIVE_OEM_PROVIDER_NOT_CONNECTED"] = "No trusted OEM EC telemetry provider is connected on this host; WorkCtl reports fan telemetry as unavailable rather than fabricating RPM values.",
            ["LIVE_POWER_MUTATION_PENDING_OPERATOR"] = "Live Windows power mode mutation is gated behind explicit operator authorization and has not been executed automatically.",
            ["SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED"] = "Privileged SC.4 qualification requires an explicit elevated operator session and cannot run silently from standard-user execution."
        };

    public static bool TryGetAuthoritativeDiagnosticExplanation(string? diagnosticCode, out string explanation)
    {
        if (!string.IsNullOrWhiteSpace(diagnosticCode) &&
            AuthoritativeDiagnosticDefinitions.TryGetValue(diagnosticCode.Trim(), out string? found))
        {
            explanation = found;
            return true;
        }
        explanation = string.Empty;
        return false;
    }
}
