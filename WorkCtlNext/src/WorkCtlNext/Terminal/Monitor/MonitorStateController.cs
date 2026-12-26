using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Terminal.Monitor;

public enum MonitorInputMode
{
    Normal = 0,
    Search = 1,
    Command = 2,
    ConfirmTerminate = 3
}

/// <summary>
/// Pure deterministic state controller for WorkCtl's interactive system monitor.
/// Manages search/filtering, sorting, expandable process trees, strict ProcessIdentityKey selection tracking,
/// pre-dispatch action revalidation, and embedded ':' native command mode.
/// </summary>
public sealed class MonitorStateController
{
    public MonitorViewTab ActiveTab { get; private set; } = MonitorViewTab.Processes;
    public MonitorSortField SortField { get; private set; } = MonitorSortField.Cpu;
    public bool SortDescending { get; private set; } = true;
    public bool TreeMode { get; private set; }
    public bool DetailsOpen { get; private set; }
    public MonitorInputMode InputMode { get; private set; } = MonitorInputMode.Normal;

    public string SearchQuery { get; private set; } = string.Empty;
    public int SelectedIndex { get; private set; }
    public int ScrollOffset { get; private set; }
    public ProcessIdentityKey? SelectedIdentity { get; private set; }
    public string StatusBanner { get; private set; } = "Ready — press / to search, t for tree, : for WorkCtl command, ? for help, q to quit";

    // Process details drawer
    public SafeProcessInspectResult? InspectedProcess { get; private set; }
    public int? InspectedPid { get; private set; }

    // Tree expansion state (collapsed set so roots start expanded by default, or toggled explicitly)
    private readonly HashSet<ProcessIdentityKey> _collapsedNodes = [];

    // Pending confirmation-gated action binding
    public ProcessActionBinding? PendingActionBinding { get; private set; }
    public bool PendingActionForce { get; private set; }

    // Embedded ':' Native Command Mode state (insert-only, never auto-executes)
    public string CommandBuffer { get; private set; } = string.Empty;
    public string CommandGhostSuffix { get; private set; } = string.Empty;
    public IReadOnlyList<string> CommandSuggestions { get; private set; } = [];
    public string? LastCommandOutputSummary { get; private set; }
    public string? LastCommandCorrectionHint { get; private set; }

    // Secondary tab selection indices
    public int PortSelectedIndex { get; private set; }
    public int ServiceSelectedIndex { get; private set; }

    public IReadOnlyList<SafeProcessEntry> VisibleProcesses { get; private set; } = [];
    public IReadOnlyList<MonitorProcessTreeRow> VisibleTreeRows { get; private set; } = [];

    public void ApplySnapshot(MonitorSnapshot snapshot, int viewportRows = 20)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var filtered = FilterProcesses(snapshot.Processes, SearchQuery);
        var sorted = SortProcesses(filtered, SortField, SortDescending);
        VisibleProcesses = sorted;

        if (TreeMode)
        {
            VisibleTreeRows = BuildProcessTreeRows(sorted);
            ReconcileSelection(VisibleTreeRows.Select(r => r.Entry).ToList(), snapshot.Processes, viewportRows);
        }
        else
        {
            VisibleTreeRows = [];
            ReconcileSelection(sorted, snapshot.Processes, viewportRows);
        }

        if (snapshot.Ports.Count > 0)
            PortSelectedIndex = Math.Clamp(PortSelectedIndex, 0, snapshot.Ports.Count - 1);
        else
            PortSelectedIndex = 0;

        if (snapshot.Services.Count > 0)
            ServiceSelectedIndex = Math.Clamp(ServiceSelectedIndex, 0, snapshot.Services.Count - 1);
        else
            ServiceSelectedIndex = 0;
    }

    public SafeProcessEntry? GetSelectedProcess()
    {
        if (TreeMode)
        {
            return SelectedIndex >= 0 && SelectedIndex < VisibleTreeRows.Count
                ? VisibleTreeRows[SelectedIndex].Entry
                : null;
        }
        return SelectedIndex >= 0 && SelectedIndex < VisibleProcesses.Count
            ? VisibleProcesses[SelectedIndex]
            : null;
    }

    public int CurrentRowCount => ActiveTab switch
    {
        MonitorViewTab.Processes => TreeMode ? VisibleTreeRows.Count : VisibleProcesses.Count,
        MonitorViewTab.Ports => int.MaxValue,
        MonitorViewTab.Services => int.MaxValue,
        _ => 0
    };

    public void SetTab(MonitorViewTab tab)
    {
        ActiveTab = tab;
        StatusBanner = tab switch
        {
            MonitorViewTab.Processes => "Processes view — / search, s sort, t tree, Enter/d details, k stop, : command",
            MonitorViewTab.System => "System Performance view — live CPU/Memory graphs & Disk volumes",
            MonitorViewTab.Ports => "Listening Ports & Network view — read-only inspection (port free requires explicit confirmation)",
            MonitorViewTab.Services => "Windows Services view (read-only; SC4_LIVE_PRIVILEGED_QUALIFICATION_BLOCKED)",
            MonitorViewTab.Hardware => "Hardware, GPU, Thermal, Fan & Power view (honest provenance; never fabricates unavailable RPM/temps)",
            _ => StatusBanner
        };
    }

    public void CycleTab(int delta = 1)
    {
        int next = (((int)ActiveTab - 1 + delta) % 5 + 5) % 5 + 1;
        SetTab((MonitorViewTab)next);
    }

    public void MoveSelection(int delta, int viewportRows, MonitorSnapshot snapshot)
    {
        if (ActiveTab == MonitorViewTab.Ports)
        {
            if (snapshot.Ports.Count == 0) return;
            PortSelectedIndex = Math.Clamp(PortSelectedIndex + delta, 0, snapshot.Ports.Count - 1);
            return;
        }
        if (ActiveTab == MonitorViewTab.Services)
        {
            if (snapshot.Services.Count == 0) return;
            ServiceSelectedIndex = Math.Clamp(ServiceSelectedIndex + delta, 0, snapshot.Services.Count - 1);
            return;
        }

        int count = TreeMode ? VisibleTreeRows.Count : VisibleProcesses.Count;
        if (count == 0)
        {
            SelectedIndex = 0;
            ScrollOffset = 0;
            return;
        }

        SelectedIndex = Math.Clamp(SelectedIndex + delta, 0, count - 1);
        EnsureScrollVisible(viewportRows);
        CaptureSelectedIdentity();
    }

    public void SelectIndex(int index, int viewportRows)
    {
        int count = TreeMode ? VisibleTreeRows.Count : VisibleProcesses.Count;
        if (count == 0) return;
        SelectedIndex = Math.Clamp(index, 0, count - 1);
        EnsureScrollVisible(viewportRows);
        CaptureSelectedIdentity();
    }

    public void JumpHome(int viewportRows) => SelectIndex(0, viewportRows);

    public void JumpEnd(int viewportRows)
    {
        int count = TreeMode ? VisibleTreeRows.Count : VisibleProcesses.Count;
        if (count > 0) SelectIndex(count - 1, viewportRows);
    }

    public void CycleSort(MonitorSnapshot snapshot, int viewportRows)
    {
        SortField = (MonitorSortField)(((int)SortField + 1) % 5);
        StatusBanner = $"Sorted by {SortField} ({(SortDescending ? "DESC" : "ASC")})";
        ApplySnapshot(snapshot, viewportRows);
    }

    public void SetSort(MonitorSortField field, MonitorSnapshot snapshot, int viewportRows)
    {
        if (SortField == field)
            SortDescending = !SortDescending;
        else
        {
            SortField = field;
            SortDescending = field is not (MonitorSortField.Pid or MonitorSortField.Name);
        }
        StatusBanner = $"Sorted by {SortField} ({(SortDescending ? "DESC" : "ASC")})";
        ApplySnapshot(snapshot, viewportRows);
    }

    public void ToggleSortOrder(MonitorSnapshot snapshot, int viewportRows)
    {
        SortDescending = !SortDescending;
        StatusBanner = $"Sorted by {SortField} ({(SortDescending ? "DESC" : "ASC")})";
        ApplySnapshot(snapshot, viewportRows);
    }

    public void ToggleTreeMode(MonitorSnapshot snapshot, int viewportRows)
    {
        TreeMode = !TreeMode;
        StatusBanner = TreeMode
            ? "Process Tree mode ON — Space/+/- expand/collapse branch, * toggle all"
            : "Process Flat list mode ON";
        ApplySnapshot(snapshot, viewportRows);
    }

    public void ToggleSelectedTreeExpand(MonitorSnapshot snapshot, int viewportRows)
    {
        if (!TreeMode || SelectedIndex < 0 || SelectedIndex >= VisibleTreeRows.Count)
            return;
        var row = VisibleTreeRows[SelectedIndex];
        if (!row.HasChildren) return;

        var key = ToIdentityKey(row.Entry);
        if (!_collapsedNodes.Add(key))
            _collapsedNodes.Remove(key);
        ApplySnapshot(snapshot, viewportRows);
    }

    public void SetSelectedTreeExpanded(bool expanded, MonitorSnapshot snapshot, int viewportRows)
    {
        if (!TreeMode || SelectedIndex < 0 || SelectedIndex >= VisibleTreeRows.Count)
            return;
        var row = VisibleTreeRows[SelectedIndex];
        if (!row.HasChildren) return;

        var key = ToIdentityKey(row.Entry);
        if (expanded) _collapsedNodes.Remove(key);
        else _collapsedNodes.Add(key);
        ApplySnapshot(snapshot, viewportRows);
    }

    public void ToggleAllTreeExpanded(MonitorSnapshot snapshot, int viewportRows)
    {
        if (!TreeMode) return;
        if (_collapsedNodes.Count > 0)
        {
            _collapsedNodes.Clear();
            StatusBanner = "Expanded all process tree branches";
        }
        else
        {
            foreach (var p in snapshot.Processes)
                _collapsedNodes.Add(ToIdentityKey(p));
            StatusBanner = "Collapsed all process tree branches";
        }
        ApplySnapshot(snapshot, viewportRows);
    }

    public void ToggleDetails() => DetailsOpen = !DetailsOpen;

    public void SetInspectedProcess(int pid, SafeProcessInspectResult? detail)
    {
        InspectedPid = pid;
        InspectedProcess = detail;
    }

    public void EnterSearchMode()
    {
        InputMode = MonitorInputMode.Search;
        StatusBanner = "Search processes by name, PID, or executable — Enter to keep, Esc to clear";
    }

    public void UpdateSearch(string query, MonitorSnapshot snapshot, int viewportRows)
    {
        SearchQuery = query ?? string.Empty;
        ApplySnapshot(snapshot, viewportRows);
    }

    public void ClearSearch(MonitorSnapshot snapshot, int viewportRows)
    {
        SearchQuery = string.Empty;
        InputMode = MonitorInputMode.Normal;
        StatusBanner = "Search cleared";
        ApplySnapshot(snapshot, viewportRows);
    }

    public void ExitSearchKeepFilter()
    {
        InputMode = MonitorInputMode.Normal;
        StatusBanner = string.IsNullOrWhiteSpace(SearchQuery)
            ? "Ready"
            : $"Filter active: '{SearchQuery}' ({VisibleProcesses.Count} matches)";
    }

    public void EnterCommandMode(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        InputMode = MonitorInputMode.Command;
        CommandBuffer = string.Empty;
        LastCommandCorrectionHint = null;
        UpdateCommandCompletion(dispatcher, snapshot);
        StatusBanner = "Native Command Mode (:) — Tab accepts completion, Enter dispatches via CapabilityDispatcher, Esc cancels";
    }

    public void SetCommandBuffer(string text, CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        CommandBuffer = text ?? string.Empty;
        UpdateCommandCompletion(dispatcher, snapshot);
    }

    public void AcceptCommandGhost(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        if (!string.IsNullOrEmpty(CommandGhostSuffix))
        {
            CommandBuffer += CommandGhostSuffix;
            UpdateCommandCompletion(dispatcher, snapshot);
        }
        else if (CommandSuggestions.Count > 0)
        {
            string top = CommandSuggestions[0];
            if (CommandBuffer.Length == 0 || CommandBuffer.EndsWith(' '))
                CommandBuffer += top;
            else
            {
                int lastSpace = CommandBuffer.LastIndexOf(' ');
                CommandBuffer = lastSpace >= 0 ? CommandBuffer[..(lastSpace + 1)] + top : top;
            }
            UpdateCommandCompletion(dispatcher, snapshot);
        }
    }

    public void ExitCommandMode()
    {
        InputMode = MonitorInputMode.Normal;
        CommandBuffer = string.Empty;
        CommandGhostSuffix = string.Empty;
        CommandSuggestions = [];
    }

    public void SetCommandResult(string summary, string? correctionHint = null)
    {
        LastCommandOutputSummary = summary;
        LastCommandCorrectionHint = correctionHint;
        StatusBanner = summary;
    }

    /// <summary>
    /// Creates an immutable ProcessActionBinding for the currently selected process and opens
    /// the explicit confirmation prompt (never dispatches silently).
    /// </summary>
    public bool BeginTerminateConfirmation(MonitorSnapshot snapshot, bool force = false)
    {
        SafeProcessEntry? proc = GetSelectedProcess();
        if (proc is null)
        {
            StatusBanner = "No process selected for termination.";
            return false;
        }

        if (proc.CreationTimeUtcTicks is null or <= 0)
        {
            StatusBanner = $"Cannot bind safe identity for PID {proc.Pid} ({proc.Name}): creation timestamp unavailable (access denied/protected).";
            return false;
        }

        PendingActionBinding = new ProcessActionBinding(
            Pid: proc.Pid,
            CreationTimeUtcTicks: proc.CreationTimeUtcTicks.Value,
            ExpectedName: proc.Name,
            ExpectedExecutablePath: proc.ExecutableName,
            SnapshotGeneration: snapshot.Generation);
        PendingActionForce = force;
        InputMode = MonitorInputMode.ConfirmTerminate;
        StatusBanner = $"CONFIRM {(force ? "FORCE KILL" : "STOP")} PID {proc.Pid} ({proc.Name})? Press 'y' to execute via authorized proc.{(force ? "kill" : "stop")}, any other key to cancel.";
        return true;
    }

    public void CancelPendingAction()
    {
        PendingActionBinding = null;
        PendingActionForce = false;
        InputMode = MonitorInputMode.Normal;
        StatusBanner = "Action cancelled — no process mutated.";
    }

    /// <summary>
    /// Revalidates a ProcessActionBinding immediately before dispatch against the latest snapshot
    /// to reject stale selections, exited processes, PID reuse, and executable mismatches.
    /// </summary>
    public static ProcessActionValidationResult RevalidateProcessAction(
        ProcessActionBinding binding,
        MonitorSnapshot latestSnapshot)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(latestSnapshot);

        if (binding.Pid <= 4)
            return new(false, "PROTECTED_SYSTEM_PID", $"PID {binding.Pid} is a protected Windows system process.");

        if (binding.CreationTimeUtcTicks <= 0)
            return new(false, "MISSING_CREATION_IDENTITY", $"PID {binding.Pid} lacks authoritative creation identity.");

        SafeProcessEntry? current = latestSnapshot.Processes.FirstOrDefault(p => p.Pid == binding.Pid);
        if (current is null)
            return new(false, "PROCESS_EXITED", $"Stale selection rejected: PID {binding.Pid} ({binding.ExpectedName}) has already exited.");

        if (current.CreationTimeUtcTicks is null or <= 0)
            return new(false, "IDENTITY_UNVERIFIABLE", $"PID {binding.Pid} creation identity is no longer readable.");

        if (current.CreationTimeUtcTicks.Value != binding.CreationTimeUtcTicks)
            return new(false, "PID_REUSE_DETECTED",
                $"PID reuse detected for PID {binding.Pid}: expected creation ticks {binding.CreationTimeUtcTicks} ({binding.ExpectedName}), observed {current.CreationTimeUtcTicks.Value} ({current.Name}).");

        if (!string.Equals(current.Name, binding.ExpectedName, StringComparison.OrdinalIgnoreCase))
            return new(false, "PROCESS_NAME_MISMATCH",
                $"Process identity mismatch for PID {binding.Pid}: expected '{binding.ExpectedName}', observed '{current.Name}'.");

        if (!string.IsNullOrWhiteSpace(binding.ExpectedExecutablePath) &&
            !string.IsNullOrWhiteSpace(current.ExecutableName) &&
            !string.Equals(current.ExecutableName, binding.ExpectedExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "EXECUTABLE_MISMATCH",
                $"Executable mismatch for PID {binding.Pid}: expected '{binding.ExpectedExecutablePath}', observed '{current.ExecutableName}'.");
        }

        return new(true, "VERIFIED", $"Verified PID {binding.Pid} ({current.Name}) identity.", current);
    }

    private void UpdateCommandCompletion(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        try
        {
            string buf = CommandBuffer;
            string effectiveBuf = buf.StartsWith("workctl ", StringComparison.OrdinalIgnoreCase)
                ? buf
                : (string.IsNullOrWhiteSpace(buf) ? "workctl " : $"workctl {buf}");

            var req = new StructuredCompletionRequest(
                CommandBuffer: effectiveBuf,
                CursorPosition: effectiveBuf.Length,
                Shell: CompletionShellKind.PowerShell7,
                TerminalCwd: Environment.CurrentDirectory,
                ContextGeneration: snapshot.Generation);

            StructuredCompletionResult res = dispatcher.StructuredCompletion.Complete(req);

            var suggestions = res.Candidates
                .Select(c => c.InsertText)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToList();

            // Inject contextual selected-PID / observed-port hints when typing proc/port commands
            SafeProcessEntry? sel = GetSelectedProcess();
            if (sel is not null &&
                (buf.StartsWith("proc inspect", StringComparison.OrdinalIgnoreCase) ||
                 buf.StartsWith("proc stop", StringComparison.OrdinalIgnoreCase) ||
                 buf.StartsWith("proc kill", StringComparison.OrdinalIgnoreCase)) &&
                !buf.Contains(sel.Pid.ToString(), StringComparison.Ordinal))
            {
                suggestions.Insert(0, $"--pid {sel.Pid}");
            }

            CommandSuggestions = suggestions;
            // Preserve destructive ghost suppression from StructuredCompletionService
            CommandGhostSuffix = res.InlineGhostSuffix ?? string.Empty;
        }
        catch
        {
            CommandSuggestions = [];
            CommandGhostSuffix = string.Empty;
        }
    }

    private void ReconcileSelection(
        IReadOnlyList<SafeProcessEntry> visible,
        IReadOnlyList<SafeProcessEntry> allProcesses,
        int viewportRows)
    {
        if (visible.Count == 0)
        {
            SelectedIndex = 0;
            ScrollOffset = 0;
            return;
        }

        if (SelectedIdentity is { } id)
        {
            // 1. Exact identity match (PID + CreationTimeUtcTicks) — preserves selection across reorders!
            for (int i = 0; i < visible.Count; i++)
            {
                if (id.Matches(visible[i]))
                {
                    SelectedIndex = i;
                    EnsureScrollVisible(viewportRows);
                    return;
                }
            }

            // 2. Check if PID was reused by a different process in the full snapshot
            SafeProcessEntry? samePid = allProcesses.FirstOrDefault(p => p.Pid == id.Pid);
            if (samePid is not null && id.IsPidReuseFor(samePid))
            {
                StatusBanner = $"PID {id.Pid} reused by '{samePid.Name}' (was '{id.Name}') — stale selection cleared.";
                if (PendingActionBinding?.Pid == id.Pid)
                    CancelPendingAction();
            }
            else if (samePid is null)
            {
                StatusBanner = $"Selected process PID {id.Pid} ({id.Name}) exited.";
                if (PendingActionBinding?.Pid == id.Pid)
                    CancelPendingAction();
            }
        }

        SelectedIndex = Math.Clamp(SelectedIndex, 0, visible.Count - 1);
        EnsureScrollVisible(viewportRows);
        CaptureSelectedIdentity();
    }

    private void CaptureSelectedIdentity()
    {
        SafeProcessEntry? p = GetSelectedProcess();
        SelectedIdentity = p is not null ? ToIdentityKey(p) : null;
    }

    private void EnsureScrollVisible(int viewportRows)
    {
        int rows = Math.Max(1, viewportRows);
        if (SelectedIndex < ScrollOffset)
            ScrollOffset = SelectedIndex;
        else if (SelectedIndex >= ScrollOffset + rows)
            ScrollOffset = SelectedIndex - rows + 1;
        if (ScrollOffset < 0) ScrollOffset = 0;
    }

    public static ProcessIdentityKey ToIdentityKey(SafeProcessEntry entry) =>
        new(entry.Pid, entry.CreationTimeUtcTicks ?? 0, entry.Name);

    public static IReadOnlyList<SafeProcessEntry> FilterProcesses(IReadOnlyList<SafeProcessEntry> processes, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return processes;

        string f = query.Trim();
        var result = new List<SafeProcessEntry>(Math.Min(processes.Count, 64));
        foreach (var p in processes)
        {
            if (p.Name.Contains(f, StringComparison.OrdinalIgnoreCase) ||
                (p.ExecutableName is not null && p.ExecutableName.Contains(f, StringComparison.OrdinalIgnoreCase)) ||
                p.Pid.ToString().Contains(f, StringComparison.Ordinal))
            {
                result.Add(p);
            }
        }
        return result;
    }

    public static IReadOnlyList<SafeProcessEntry> SortProcesses(
        IReadOnlyList<SafeProcessEntry> processes,
        MonitorSortField sort,
        bool descending)
    {
        IEnumerable<SafeProcessEntry> ordered = (sort, descending) switch
        {
            (MonitorSortField.Cpu, true) => processes.OrderByDescending(p => p.CpuPercent ?? -1.0).ThenByDescending(p => p.WorkingSetBytes ?? -1L).ThenBy(p => p.Pid),
            (MonitorSortField.Cpu, false) => processes.OrderBy(p => p.CpuPercent ?? double.MaxValue).ThenBy(p => p.Pid),
            (MonitorSortField.Memory, true) => processes.OrderByDescending(p => p.WorkingSetBytes ?? -1L).ThenBy(p => p.Pid),
            (MonitorSortField.Memory, false) => processes.OrderBy(p => p.WorkingSetBytes ?? long.MaxValue).ThenBy(p => p.Pid),
            (MonitorSortField.Pid, true) => processes.OrderByDescending(p => p.Pid),
            (MonitorSortField.Pid, false) => processes.OrderBy(p => p.Pid),
            (MonitorSortField.Name, true) => processes.OrderByDescending(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Pid),
            (MonitorSortField.Name, false) => processes.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Pid),
            (MonitorSortField.Threads, true) => processes.OrderByDescending(p => p.ThreadCount).ThenBy(p => p.Pid),
            (MonitorSortField.Threads, false) => processes.OrderBy(p => p.ThreadCount).ThenBy(p => p.Pid),
            _ => processes
        };
        return ordered.ToList();
    }

    private IReadOnlyList<MonitorProcessTreeRow> BuildProcessTreeRows(IReadOnlyList<SafeProcessEntry> processes)
    {
        var byPid = new Dictionary<int, SafeProcessEntry>(processes.Count);
        foreach (var p in processes)
            byPid[p.Pid] = p;

        var childrenMap = new Dictionary<int, List<SafeProcessEntry>>();
        var roots = new List<SafeProcessEntry>();

        foreach (var p in processes)
        {
            bool hasVerifiedParent = p.ParentPid is > 0 &&
                p.ParentPid.Value != p.Pid &&
                byPid.TryGetValue(p.ParentPid.Value, out var parent) &&
                (parent.CreationTimeUtcTicks is null or <= 0 ||
                 p.CreationTimeUtcTicks is null or <= 0 ||
                 parent.CreationTimeUtcTicks.Value <= p.CreationTimeUtcTicks.Value);

            if (hasVerifiedParent)
            {
                int ppid = p.ParentPid!.Value;
                if (!childrenMap.TryGetValue(ppid, out var list))
                {
                    list = [];
                    childrenMap[ppid] = list;
                }
                list.Add(p);
            }
            else
            {
                roots.Add(p);
            }
        }

        var rows = new List<MonitorProcessTreeRow>(processes.Count);
        var visited = new HashSet<int>();

        void Walk(SafeProcessEntry node, int depth, bool parentVerified)
        {
            if (!visited.Add(node.Pid) || depth > 32)
                return;

            bool hasChildren = childrenMap.TryGetValue(node.Pid, out var kids) && kids.Count > 0;
            var key = ToIdentityKey(node);
            bool isExpanded = !_collapsedNodes.Contains(key);

            rows.Add(new MonitorProcessTreeRow(node, depth, hasChildren, isExpanded, parentVerified));

            if (hasChildren && isExpanded)
            {
                foreach (var kid in kids!)
                    Walk(kid, depth + 1, parentVerified: true);
            }
        }

        foreach (var root in roots)
            Walk(root, 0, parentVerified: false);

        return rows;
    }
}
