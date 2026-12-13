namespace WorkCtlNext.Providers;

public sealed record GuideEntry(
    string Id,
    string Provider,
    string Command,
    string Summary,
    string Example,
    IReadOnlyList<string> Tags);

/// <summary>
/// Unified searchable workstation command & tool guide backed by verified local tool interfaces.
/// Shared by the WorkCtl Terminal Guide overlay, completion context, and Agent CLI.
/// </summary>
public static class GuideCatalog
{
    private static readonly GuideEntry[] Entries =
    [
        // WorkCtl
        new("workctl.context", "workctl", "workctl context --json", "Return compact workstation, active project, git, and runtime context.", "workctl context --json", ["context", "machine", "agent"]),
        new("workctl.projects", "workctl", "workctl projects --json", "List registered WSCTL workspace projects.", "workctl projects --json", ["projects", "wsctl"]),
        new("workctl.tasks", "workctl", "workctl tasks --json --limit 25", "List top running Windows processes by memory/CPU.", "workctl tasks --json --limit 20", ["tasks", "processes", "cpu", "ram"]),
        new("workctl.tasks.inspect", "workctl", "workctl tasks inspect --pid <PID> --json", "Inspect process identity, parent/children, and impact preview.", "workctl tasks inspect --pid 1234 --json", ["tasks", "inspect", "kill", "pid"]),
        new("workctl.packages", "workctl", "workctl packages --json", "List installed Scoop and WinGet packages with provider identity.", "workctl packages --query git --json", ["packages", "winget", "scoop"]),
        new("workctl.health", "workctl", "workctl health --json", "Check workstation CPU, memory, storage, and provider health.", "workctl health --json", ["health", "telemetry", "resources"]),
        new("workctl.guide", "workctl", "workctl guide --query <term> --json", "Search verified workstation command guides.", "workctl guide --query ulvo --json", ["help", "guide", "docs"]),
        new("workctl.assist.context", "workctl", "workctl assist-context [--path <file>] --json", "Return compact grounded workstation context, file-run advice, and relevant guides.", "workctl assist-context --json", ["assist", "ai", "context", "run", "file"]),

        // ULVO
        new("ulvo.ls", "ulvo", "ulvo ls", "List managed ULVO toolchains and environments.", "ulvo ls", ["ulvo", "runtimes", "env"]),
        new("ulvo.info", "ulvo", "ulvo info", "Display ULVO installation, vault, and runtime summary.", "ulvo info", ["ulvo", "info"]),
        new("ulvo.project", "ulvo", "ulvo project", "Inspect or manage ULVO project runtime bindings.", "ulvo project status", ["ulvo", "project"]),
        new("ulvo.toolchain", "ulvo", "ulvo toolchain", "Inspect managed ULVO toolchains.", "ulvo toolchain list", ["ulvo", "toolchain"]),
        new("ulvo.inventory", "ulvo", "ulvo inventory", "Inspect ULVO local runtime inventory.", "ulvo inventory", ["ulvo", "inventory"]),

        // UTAVO
        new("utavo.info", "utavo", "utavo info", "Display UTAVO version, environment, and provider metadata.", "utavo info", ["utavo", "info"]),
        new("utavo.doctor", "utavo", "utavo doctor", "Run UTAVO diagnostic health checks.", "utavo doctor", ["utavo", "doctor", "diagnostics"]),
        new("utavo.inspect", "utavo", "utavo inspect", "Inspect repository test structure and capabilities.", "utavo inspect .", ["utavo", "inspect", "test"]),
        new("utavo.suggest", "utavo", "utavo suggest", "Suggest verification suites for the current repository.", "utavo suggest", ["utavo", "suggest"]),

        // WSCTL
        new("wsctl.list", "wsctl", "wsctl list", "List all registered workspace projects from workspace.json.", "wsctl list", ["wsctl", "projects"]),
        new("wsctl.doctor", "wsctl", "wsctl doctor", "Verify workspace structure and repository health.", "wsctl doctor", ["wsctl", "doctor"]),

        // WinGet & Scoop
        new("winget.list", "winget", "winget list --disable-interactivity", "List installed Windows packages managed or detected by WinGet.", "winget list --disable-interactivity", ["winget", "packages"]),
        new("winget.search", "winget", "winget search <query>", "Search WinGet package repositories.", "winget search ripgrep", ["winget", "search", "packages"]),
        new("winget.upgrade", "winget", "winget upgrade", "Check available package upgrades in WinGet (read-only when no target).", "winget upgrade", ["winget", "upgrade", "updates"]),
        new("scoop.list", "scoop", "scoop list", "List user-scoped Scoop packages and buckets.", "scoop list", ["scoop", "packages"]),
        new("scoop.status", "scoop", "scoop status", "Check outdated Scoop packages without mutating.", "scoop status", ["scoop", "updates"]),
        new("scoop.search", "scoop", "scoop search <query>", "Search configured Scoop buckets.", "scoop search fd", ["scoop", "search"]),

        // PowerShell, CMD, Git & Fast CLI Tools
        new("pwsh.gci", "powershell", "Get-ChildItem -Force", "List files including hidden items in PowerShell.", "Get-ChildItem -Force | Sort-Object Length -Descending", ["powershell", "files", "ls", "hidden"]),
        new("pwsh.processes.ram", "powershell", "Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 15", "List top memory-consuming processes in PowerShell.", "Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 15 Name, Id, @{N='MB';E={[math]::Round($_.WS/1MB,1)}}", ["powershell", "process", "ram", "memory", "top"]),
        new("pwsh.ports", "powershell", "Get-NetTCPConnection -State Listen", "Inspect listening TCP ports and owning process IDs.", "Get-NetTCPConnection -State Listen | Select-Object LocalAddress, LocalPort, OwningProcess", ["powershell", "network", "port", "listen", "tcp"]),
        new("pwsh.services", "powershell", "Get-Service | Where-Object Status -eq Running", "Inspect running Windows services natively.", "Get-Service | Where-Object Status -eq Running | Select-Object -First 20", ["powershell", "services", "windows"]),
        new("pwsh.disk", "powershell", "Get-PSDrive -PSProvider FileSystem", "Check free and used space on mounted drives.", "Get-PSDrive -PSProvider FileSystem", ["powershell", "disk", "storage", "drive", "space"]),
        new("cmd.where", "cmd", "where <executable>", "Locate executable resolution order on Windows PATH.", "where pwsh", ["cmd", "path", "which", "find"]),
        new("git.status", "git", "git status -sb", "Compact branch and working-tree status.", "git status -sb", ["git", "vcs", "branch", "changes"]),
        new("git.diff", "git", "git diff --stat", "Show compact summary of modified files in working tree.", "git diff --stat", ["git", "diff", "changes"]),
        new("git.log", "git", "git log --oneline --graph -n 15", "Compact commit graph.", "git log --oneline --graph -n 15", ["git", "log", "history", "commits"]),
        new("dotnet.build", "dotnet", "dotnet build -c Release", "Build a .NET solution or project in Release configuration.", "dotnet build -c Release", ["dotnet", "csharp", "build", "compile"]),
        new("dotnet.test", "dotnet", "dotnet test", "Run unit tests in a .NET solution or project.", "dotnet test", ["dotnet", "test", "xunit"]),
        new("python.run", "python", "python <script.py>", "Run a Python script using the active Python interpreter.", "python main.py", ["python", "run", "script"]),
        new("rg.search", "ripgrep", "rg <pattern>", "Fast recursive text search respecting .gitignore.", "rg --line-number ConPty src/", ["rg", "ripgrep", "search", "files", "grep"]),
        new("fd.find", "fd", "fd <pattern>", "Fast file finder respecting .gitignore.", "fd -e cs src/", ["fd", "find", "files"])
    ];

    public static IReadOnlyList<GuideEntry> All => Entries;

    public static IReadOnlyList<GuideEntry> Search(string? query, string? provider = null, int limit = 50)
    {
        IEnumerable<GuideEntry> seq = Entries;
        if (!string.IsNullOrWhiteSpace(provider))
        {
            string p = provider.Trim();
            seq = seq.Where(e => string.Equals(e.Provider, p, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            seq = seq.Where(e =>
                e.Command.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Provider.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                e.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        return seq.Take(Math.Clamp(limit, 1, 200)).ToList();
    }

    /// <summary>
    /// Token-scored deterministic retrieval for natural-language assistant queries and contextual help.
    /// </summary>
    public static IReadOnlyList<GuideEntry> SearchRanked(string? query, int limit = 6)
    {
        int capped = Math.Clamp(limit, 1, 50);
        if (string.IsNullOrWhiteSpace(query))
            return Entries.Take(capped).ToList();

        string[] tokens = query
            .ToLowerInvariant()
            .Split([' ', '\t', '\r', '\n', ',', '.', '?', '!', ':', ';', '/', '\\', '"', '\''], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2 && !StopWords.Contains(t))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (tokens.Length == 0)
            return Entries.Take(capped).ToList();

        var scored = new List<(GuideEntry Entry, int Score)>();
        foreach (GuideEntry entry in Entries)
        {
            int score = 0;
            foreach (string tok in tokens)
            {
                if (string.Equals(entry.Provider, tok, StringComparison.OrdinalIgnoreCase)) score += 35;
                if (entry.Tags.Any(t => string.Equals(t, tok, StringComparison.OrdinalIgnoreCase))) score += 28;
                else if (entry.Tags.Any(t => t.Contains(tok, StringComparison.OrdinalIgnoreCase))) score += 14;
                if (entry.Command.Contains(tok, StringComparison.OrdinalIgnoreCase)) score += 18;
                if (entry.Summary.Contains(tok, StringComparison.OrdinalIgnoreCase)) score += 10;
                if (entry.Id.Contains(tok, StringComparison.OrdinalIgnoreCase)) score += 12;
            }
            if (score > 0)
                scored.Add((entry, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.Id, StringComparer.OrdinalIgnoreCase)
            .Take(capped)
            .Select(x => x.Entry)
            .ToList();
    }

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "how", "do", "does", "can", "the", "this", "that", "for", "with", "from", "into", "what", "which", "show", "me", "my", "to", "in", "on", "of", "is", "are", "and", "or", "all"
    };
}
