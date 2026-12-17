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
    /// Word-boundary-aware deterministic retrieval for natural-language assistant queries.
    /// Prevents short greetings/tokens (e.g. "hi") from matching substrings inside unrelated words ("hidden").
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
        foreach (GuideEntry entry in Entries)
        {
            // Architecture entries require explicit product/provider topic mention in the user's query
            // so generic words ("architecture", "overview", "system", "runtime") never falsely match ULVO/UTAVO.
            if (string.Equals(entry.Topic, "Architecture", StringComparison.OrdinalIgnoreCase) &&
                !tokens.Any(t => string.Equals(t, entry.Provider, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(t, entry.Category, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            HashSet<string> summaryWords = Tokenize(entry.Summary).ToHashSet(StringComparer.OrdinalIgnoreCase);
            HashSet<string> cmdWords = Tokenize(entry.Command).ToHashSet(StringComparer.OrdinalIgnoreCase);

            int score = 0;
            foreach (string tok in tokens)
            {
                if (string.Equals(entry.Provider, tok, StringComparison.OrdinalIgnoreCase)) score += 36;
                if (string.Equals(entry.Category, tok, StringComparison.OrdinalIgnoreCase)) score += 20;
                if (entry.Tags.Any(t => string.Equals(t, tok, StringComparison.OrdinalIgnoreCase))) score += 28;
                else if (tok.Length >= 4 && entry.Tags.Any(t => t.StartsWith(tok, StringComparison.OrdinalIgnoreCase))) score += 14;
                if (cmdWords.Contains(tok)) score += 22;
                if (summaryWords.Contains(tok)) score += 12;
                if (entry.Id.Equals(tok, StringComparison.OrdinalIgnoreCase)) score += 30;
            }
            if (score >= minScore)
                scored.Add(new RankedGuideHit(entry, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.Id, StringComparer.OrdinalIgnoreCase)
            .Take(capped)
            .ToList();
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
            ["TypeError"] = "Operation or function applied to an object of inappropriate type."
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
