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
/// Fixes MON-02 (active-view ownership &amp; exit/reuse invalidation), MON-04 (identity-bound inspection),
/// MON-07 (freshness-gated revalidation), MON-10 (full secondary-view navigation/search/sort),
/// MON-11 (cursor-aware command editor with exact replacement spans &amp; insertable corrections),
/// and 60 FPS unchanged-frame caching.
/// </summary>
public sealed class MonitorStateController
{
    public const double MaxProcessAgeSecondsForMutation = 10.0;
    public const int SystemSectionCount = 6;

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
    public bool SelectedIdentityInvalidated { get; private set; }
    public string StatusBanner { get; private set; } = "Ready -- / search, s sort, t tree, Enter/d details, F9/K stop, : cmd, 1-5 views, q quit";

    // Process details drawer (MON-04: bound to exact ProcessIdentityKey + RequestGeneration)
    public SafeProcessInspectResult? InspectedProcess { get; private set; }
    public int? InspectedPid { get; private set; }
    public ProcessIdentityKey? InspectedIdentity { get; private set; }
    public long InspectedRequestGeneration { get; private set; }

    // Tree expansion state
    private readonly HashSet<ProcessIdentityKey> _collapsedNodes = [];
    private int _collapsedVersion;

    // Cached process projection (60 FPS contract: avoid re-sorting on unchanged frames)
    private long _cachedSnapshotGen = -1;
    private string _cachedSearch = string.Empty;
    private MonitorSortField _cachedSortField = MonitorSortField.Cpu;
    private bool _cachedSortDesc = true;
    private bool _cachedTreeMode;
    private int _cachedCollapsedVersion = -1;

    // Pending confirmation-gated action binding
    public ProcessActionBinding? PendingActionBinding { get; private set; }
    public bool PendingActionForce { get; private set; }

    // Embedded ':' Native Command Editor state (MON-11: cursor + full candidate spans)
    public string CommandBuffer { get; private set; } = string.Empty;
    public int CommandCursorPosition { get; private set; }
    public string CommandGhostSuffix { get; private set; } = string.Empty;
    public IReadOnlyList<StructuredCompletionCandidate> CommandCandidates { get; private set; } = [];
    public int SelectedCandidateIndex { get; private set; }
    public IReadOnlyList<string> CommandSuggestions => CommandCandidates.Select(c => c.InsertText).ToArray();
    public string? LastCommandOutputSummary { get; private set; }
    public string? LastCommandCorrectionHint { get; private set; }
    public bool IsCommandRunning { get; private set; }
    public string? RunningCommandText { get; private set; }

    // Secondary view navigation & filtering state (MON-10)
    public int PortSelectedIndex { get; private set; }
    public int PortScrollOffset { get; private set; }
    public IReadOnlyList<PortEndpointObservation> VisiblePorts { get; private set; } = [];

    public int ServiceSelectedIndex { get; private set; }
    public int ServiceScrollOffset { get; private set; }
    public bool ServiceSortByState { get; private set; } = true;
    public IReadOnlyList<WindowsServiceObservation> VisibleServices { get; private set; } = [];

    public int SystemSectionIndex { get; private set; }
    public int HardwareItemIndex { get; private set; }

    public IReadOnlyList<SafeProcessEntry> VisibleProcesses { get; private set; } = [];
    public IReadOnlyList<MonitorProcessTreeRow> VisibleTreeRows { get; private set; } = [];

    public void ApplySnapshot(MonitorSnapshot snapshot, int viewportRows = 20)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        bool procProjectionDirty =
            _cachedSnapshotGen != snapshot.Generation ||
            !string.Equals(_cachedSearch, SearchQuery, StringComparison.Ordinal) ||
            _cachedSortField != SortField ||
            _cachedSortDesc != SortDescending ||
            _cachedTreeMode != TreeMode ||
            _cachedCollapsedVersion != _collapsedVersion;

        if (procProjectionDirty)
        {
            var filtered = FilterProcesses(snapshot.Processes, SearchQuery);
            var sorted = SortProcesses(filtered, SortField, SortDescending);
            VisibleProcesses = sorted;

            if (TreeMode)
            {
                VisibleTreeRows = BuildProcessTreeRows(sorted);
                ReconcileProcessSelection(VisibleTreeRows.Select(r => r.Entry).ToList(), snapshot.Processes, viewportRows);
            }
            else
            {
                VisibleTreeRows = [];
                ReconcileProcessSelection(sorted, snapshot.Processes, viewportRows);
            }

            VisiblePorts = FilterPorts(snapshot.Ports, SearchQuery);
            VisibleServices = SortServices(FilterServices(snapshot.Services, SearchQuery), ServiceSortByState);

            _cachedSnapshotGen = snapshot.Generation;
            _cachedSearch = SearchQuery;
            _cachedSortField = SortField;
            _cachedSortDesc = SortDescending;
            _cachedTreeMode = TreeMode;
            _cachedCollapsedVersion = _collapsedVersion;
        }

        ClampSecondarySelections(snapshot, viewportRows);
    }

    private void ClampSecondarySelections(MonitorSnapshot snapshot, int viewportRows)
    {
        int rows = Math.Max(1, viewportRows);
        if (VisiblePorts.Count > 0)
        {
            PortSelectedIndex = Math.Clamp(PortSelectedIndex, 0, VisiblePorts.Count - 1);
            if (PortSelectedIndex < PortScrollOffset) PortScrollOffset = PortSelectedIndex;
            else if (PortSelectedIndex >= PortScrollOffset + rows) PortScrollOffset = PortSelectedIndex - rows + 1;
        }
        else
        {
            PortSelectedIndex = 0;
            PortScrollOffset = 0;
        }

        if (VisibleServices.Count > 0)
        {
            ServiceSelectedIndex = Math.Clamp(ServiceSelectedIndex, 0, VisibleServices.Count - 1);
            if (ServiceSelectedIndex < ServiceScrollOffset) ServiceScrollOffset = ServiceSelectedIndex;
            else if (ServiceSelectedIndex >= ServiceScrollOffset + rows) ServiceScrollOffset = ServiceSelectedIndex - rows + 1;
        }
        else
        {
            ServiceSelectedIndex = 0;
            ServiceScrollOffset = 0;
        }

        SystemSectionIndex = Math.Clamp(SystemSectionIndex, 0, SystemSectionCount - 1);
        int hwCount = GetHardwareItemCount(snapshot);
        HardwareItemIndex = hwCount > 0 ? Math.Clamp(HardwareItemIndex, 0, hwCount - 1) : 0;
    }

    public const int MaxDisplayedGpuAdapters = 3;

    public static int GetHardwareItemCount(MonitorSnapshot snapshot)
    {
        int gpuCount = Math.Max(1, Math.Min(MaxDisplayedGpuAdapters, snapshot.Gpu?.Adapters?.Count ?? 0));
        // 1 Power + displayed GPU rows + 1 Thermal + 1 Fan
        return 3 + gpuCount;
    }

    public SafeProcessEntry? GetSelectedProcess()
    {
        if (SelectedIdentityInvalidated)
            return null;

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

    public PortEndpointObservation? GetSelectedPort() =>
        PortSelectedIndex >= 0 && PortSelectedIndex < VisiblePorts.Count
            ? VisiblePorts[PortSelectedIndex]
            : null;

    public WindowsServiceObservation? GetSelectedService() =>
        ServiceSelectedIndex >= 0 && ServiceSelectedIndex < VisibleServices.Count
            ? VisibleServices[ServiceSelectedIndex]
            : null;

    public void SetTab(MonitorViewTab tab)
    {
        if (ActiveTab != tab && InputMode == MonitorInputMode.ConfirmTerminate)
            CancelPendingAction();

        ActiveTab = tab;
        StatusBanner = tab switch
        {
            MonitorViewTab.Processes => "Processes -- / search, s sort, t tree, Enter/d details, F9/K stop, : cmd",
            MonitorViewTab.System => "System Performance -- Up/Down select section, Enter inspect metrics",
            MonitorViewTab.Ports => "Listening Ports -- / search, Up/Down navigate, Enter/d inspect owner (read-only)",
            MonitorViewTab.Services => "Windows Services -- / search, s sort, Up/Down navigate, Enter/d details (read-only; SC.4 blocked)",
            MonitorViewTab.Hardware => "Hardware -- Up/Down select adapter/sensor, Enter inspect provenance (LIVE_OEM_PROVIDER_NOT_CONNECTED)",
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
        int rows = Math.Max(1, viewportRows);
        switch (ActiveTab)
        {
            case MonitorViewTab.Ports:
                if (VisiblePorts.Count == 0) return;
                PortSelectedIndex = Math.Clamp(PortSelectedIndex + delta, 0, VisiblePorts.Count - 1);
                if (PortSelectedIndex < PortScrollOffset) PortScrollOffset = PortSelectedIndex;
                else if (PortSelectedIndex >= PortScrollOffset + rows) PortScrollOffset = PortSelectedIndex - rows + 1;
                return;

            case MonitorViewTab.Services:
                if (VisibleServices.Count == 0) return;
                ServiceSelectedIndex = Math.Clamp(ServiceSelectedIndex + delta, 0, VisibleServices.Count - 1);
                if (ServiceSelectedIndex < ServiceScrollOffset) ServiceScrollOffset = ServiceSelectedIndex;
                else if (ServiceSelectedIndex >= ServiceScrollOffset + rows) ServiceScrollOffset = ServiceSelectedIndex - rows + 1;
                return;

            case MonitorViewTab.System:
                SystemSectionIndex = Math.Clamp(SystemSectionIndex + delta, 0, SystemSectionCount - 1);
                return;

            case MonitorViewTab.Hardware:
                int hwCount = GetHardwareItemCount(snapshot);
                if (hwCount > 0)
                    HardwareItemIndex = Math.Clamp(HardwareItemIndex + delta, 0, hwCount - 1);
                return;

            case MonitorViewTab.Processes:
            default:
                int count = TreeMode ? VisibleTreeRows.Count : VisibleProcesses.Count;
                if (count == 0)
                {
                    SelectedIndex = 0;
                    ScrollOffset = 0;
                    return;
                }
                SelectedIdentityInvalidated = false;
                SelectedIndex = Math.Clamp(SelectedIndex + delta, 0, count - 1);
                EnsureScrollVisible(rows);
                CaptureSelectedIdentity();
                return;
        }
    }

    public void SelectIndex(int index, int viewportRows, MonitorSnapshot? snapshot = null)
    {
        int rows = Math.Max(1, viewportRows);
        switch (ActiveTab)
        {
            case MonitorViewTab.Ports:
                if (VisiblePorts.Count == 0) return;
                PortSelectedIndex = Math.Clamp(index, 0, VisiblePorts.Count - 1);
                if (PortSelectedIndex < PortScrollOffset) PortScrollOffset = PortSelectedIndex;
                else if (PortSelectedIndex >= PortScrollOffset + rows) PortScrollOffset = PortSelectedIndex - rows + 1;
                return;

            case MonitorViewTab.Services:
                if (VisibleServices.Count == 0) return;
                ServiceSelectedIndex = Math.Clamp(index, 0, VisibleServices.Count - 1);
                if (ServiceSelectedIndex < ServiceScrollOffset) ServiceScrollOffset = ServiceSelectedIndex;
                else if (ServiceSelectedIndex >= ServiceScrollOffset + rows) ServiceScrollOffset = ServiceSelectedIndex - rows + 1;
                return;

            case MonitorViewTab.System:
                SystemSectionIndex = Math.Clamp(index, 0, SystemSectionCount - 1);
                return;

            case MonitorViewTab.Hardware:
                int hwCount = snapshot is not null ? GetHardwareItemCount(snapshot) : 4;
                if (hwCount > 0) HardwareItemIndex = Math.Clamp(index, 0, hwCount - 1);
                return;

            case MonitorViewTab.Processes:
            default:
                int count = TreeMode ? VisibleTreeRows.Count : VisibleProcesses.Count;
                if (count == 0) return;
                SelectedIdentityInvalidated = false;
                SelectedIndex = Math.Clamp(index, 0, count - 1);
                EnsureScrollVisible(rows);
                CaptureSelectedIdentity();
                return;
        }
    }

    public void JumpHome(int viewportRows, MonitorSnapshot? snapshot = null) =>
        SelectIndex(0, viewportRows, snapshot);

    public void JumpEnd(int viewportRows, MonitorSnapshot? snapshot = null)
    {
        int count = ActiveTab switch
        {
            MonitorViewTab.Processes => TreeMode ? VisibleTreeRows.Count : VisibleProcesses.Count,
            MonitorViewTab.Ports => VisiblePorts.Count,
            MonitorViewTab.Services => VisibleServices.Count,
            MonitorViewTab.System => SystemSectionCount,
            MonitorViewTab.Hardware => snapshot is not null ? GetHardwareItemCount(snapshot) : 4,
            _ => 0
        };
        if (count > 0) SelectIndex(count - 1, viewportRows, snapshot);
    }

    public void CycleSort(MonitorSnapshot snapshot, int viewportRows)
    {
        if (ActiveTab == MonitorViewTab.Services)
        {
            ServiceSortByState = !ServiceSortByState;
            StatusBanner = $"Services sorted by {(ServiceSortByState ? "State then Name" : "Name (A-Z)")}";
            InvalidateCache();
            ApplySnapshot(snapshot, viewportRows);
            return;
        }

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
            ? "Process Tree mode ON -- Space/+/- expand/collapse branch, * toggle all"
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
        _collapsedVersion++;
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
        _collapsedVersion++;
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
        _collapsedVersion++;
        ApplySnapshot(snapshot, viewportRows);
    }

    public void ToggleDetails() => DetailsOpen = !DetailsOpen;
    public void CloseDetails() => DetailsOpen = false;

    public void SetInspectedProcess(int pid, SafeProcessInspectResult? detail)
    {
        InspectedPid = pid;
        InspectedProcess = detail;
    }

    /// <summary>
    /// Identity-bound, generation-checked inspection publication (MON-04).
    /// Rejects late results from a different process, exited process, reused PID, closed drawer, or non-Process tab.
    /// </summary>
    public bool TryApplyInspectedProcess(
        ProcessIdentityKey targetIdentity,
        long requestGeneration,
        long latestRequestGeneration,
        SafeProcessInspectResult? detail)
    {
        if (!DetailsOpen || ActiveTab != MonitorViewTab.Processes)
            return false;
        if (requestGeneration < latestRequestGeneration)
            return false;
        if (SelectedIdentityInvalidated || SelectedIdentity is not { } cur)
            return false;
        if (cur.Pid != targetIdentity.Pid)
            return false;
        if (cur.CreationTimeUtcTicks > 0 && targetIdentity.CreationTimeUtcTicks > 0 &&
            cur.CreationTimeUtcTicks != targetIdentity.CreationTimeUtcTicks)
            return false;

        InspectedPid = targetIdentity.Pid;
        InspectedIdentity = targetIdentity;
        InspectedRequestGeneration = requestGeneration;
        InspectedProcess = detail;
        return true;
    }

    public void ClearInspectedProcess()
    {
        InspectedPid = null;
        InspectedIdentity = null;
        InspectedProcess = null;
    }

    public void EnterSearchMode()
    {
        InputMode = MonitorInputMode.Search;
        StatusBanner = ActiveTab switch
        {
            MonitorViewTab.Ports => "Search ports by port, address, protocol, or process -- Enter keep, Esc clear",
            MonitorViewTab.Services => "Search services by service name or display name -- Enter keep, Esc clear",
            _ => "Search processes by name, PID, or executable -- Enter keep, Esc clear"
        };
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
        int matchCount = ActiveTab switch
        {
            MonitorViewTab.Ports => VisiblePorts.Count,
            MonitorViewTab.Services => VisibleServices.Count,
            _ => VisibleProcesses.Count
        };
        StatusBanner = string.IsNullOrWhiteSpace(SearchQuery)
            ? "Ready"
            : $"Filter active: '{SearchQuery}' ({matchCount} matches)";
    }

    // === Embedded ':' Command Editor (MON-11) ===
    public void EnterCommandMode(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot, string initialText = "")
    {
        InputMode = MonitorInputMode.Command;
        CommandBuffer = initialText ?? string.Empty;
        CommandCursorPosition = CommandBuffer.Length;
        SelectedCandidateIndex = 0;
        UpdateCommandCompletion(dispatcher, snapshot);
        StatusBanner = "Native Command Mode (:) -- Left/Right/Home/End edit, Tab insert completion, Enter dispatch, Esc cancel";
    }

    public void SetCommandBuffer(string text, CapabilityDispatcher dispatcher, MonitorSnapshot snapshot, int? cursorPosition = null)
    {
        CommandBuffer = text ?? string.Empty;
        CommandCursorPosition = Math.Clamp(cursorPosition ?? CommandBuffer.Length, 0, CommandBuffer.Length);
        SelectedCandidateIndex = 0;
        UpdateCommandCompletion(dispatcher, snapshot);
    }

    public void InsertCommandChar(char c, CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        int pos = Math.Clamp(CommandCursorPosition, 0, CommandBuffer.Length);
        CommandBuffer = CommandBuffer.Insert(pos, c.ToString());
        CommandCursorPosition = pos + 1;
        SelectedCandidateIndex = 0;
        UpdateCommandCompletion(dispatcher, snapshot);
    }

    public void DeleteCommandBackward(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        int pos = Math.Clamp(CommandCursorPosition, 0, CommandBuffer.Length);
        if (pos <= 0) return;
        CommandBuffer = CommandBuffer.Remove(pos - 1, 1);
        CommandCursorPosition = pos - 1;
        SelectedCandidateIndex = 0;
        UpdateCommandCompletion(dispatcher, snapshot);
    }

    public void DeleteCommandForward(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        int pos = Math.Clamp(CommandCursorPosition, 0, CommandBuffer.Length);
        if (pos >= CommandBuffer.Length) return;
        CommandBuffer = CommandBuffer.Remove(pos, 1);
        SelectedCandidateIndex = 0;
        UpdateCommandCompletion(dispatcher, snapshot);
    }

    public void MoveCommandCursor(int delta, CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        CommandCursorPosition = Math.Clamp(CommandCursorPosition + delta, 0, CommandBuffer.Length);
        SelectedCandidateIndex = 0;
        UpdateCommandCompletion(dispatcher, snapshot);
    }

    public void MoveCommandCursorHome(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        CommandCursorPosition = 0;
        SelectedCandidateIndex = 0;
        UpdateCommandCompletion(dispatcher, snapshot);
    }

    public void MoveCommandCursorEnd(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        CommandCursorPosition = CommandBuffer.Length;
        SelectedCandidateIndex = 0;
        UpdateCommandCompletion(dispatcher, snapshot);
    }

    public void CycleCommandCandidate(int delta)
    {
        if (CommandCandidates.Count == 0) return;
        SelectedCandidateIndex = ((SelectedCandidateIndex + delta) % CommandCandidates.Count + CommandCandidates.Count) % CommandCandidates.Count;
    }

    /// <summary>
    /// Applies the selected StructuredCompletionCandidate using its exact ReplaceStart and ReplaceLength
    /// spans (MON-11), preserving trailing arguments untouched. Insert-only; never auto-executes.
    /// </summary>
    public void AcceptCommandGhost(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        int prefixOffset = CommandBuffer.StartsWith("workctl ", StringComparison.OrdinalIgnoreCase) ? 0 : 8;

        if (CommandCandidates.Count > 0)
        {
            int idx = Math.Clamp(SelectedCandidateIndex, 0, CommandCandidates.Count - 1);
            StructuredCompletionCandidate cand = CommandCandidates[idx];
            int start = Math.Clamp(cand.ReplaceStart - prefixOffset, 0, CommandBuffer.Length);
            int len = Math.Clamp(cand.ReplaceLength, 0, CommandBuffer.Length - start);

            string before = CommandBuffer[..start];
            string after = CommandBuffer[(start + len)..];
            CommandBuffer = before + cand.InsertText + after;
            CommandCursorPosition = start + cand.InsertText.Length;
            SelectedCandidateIndex = 0;
            UpdateCommandCompletion(dispatcher, snapshot);
            return;
        }

        if (!string.IsNullOrEmpty(CommandGhostSuffix) && CommandCursorPosition == CommandBuffer.Length)
        {
            CommandBuffer += CommandGhostSuffix;
            CommandCursorPosition = CommandBuffer.Length;
            UpdateCommandCompletion(dispatcher, snapshot);
        }
    }

    /// <summary>
    /// Inserts the last deterministic correction suggestion into ':' command mode (insert-only, never auto-executes).
    /// </summary>
    public bool InsertLastCorrectionIntoCommandMode(CapabilityDispatcher dispatcher, MonitorSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(LastCommandCorrectionHint))
            return false;

        string text = LastCommandCorrectionHint.Trim();
        if (text.StartsWith("workctl ", StringComparison.OrdinalIgnoreCase))
            text = text[8..].Trim();

        EnterCommandMode(dispatcher, snapshot, text);
        StatusBanner = $"Inserted suggested correction (not executed) -- review and press Enter to run, Esc to cancel.";
        return true;
    }

    public void ExitCommandMode()
    {
        InputMode = MonitorInputMode.Normal;
        CommandBuffer = string.Empty;
        CommandCursorPosition = 0;
        CommandGhostSuffix = string.Empty;
        CommandCandidates = [];
        SelectedCandidateIndex = 0;
    }

    public void SetCommandRunning(string? commandText)
    {
        IsCommandRunning = !string.IsNullOrWhiteSpace(commandText);
        RunningCommandText = commandText;
        if (IsCommandRunning)
            StatusBanner = $"Running: {commandText} ... (navigation remains live; Ctrl+C to cancel)";
    }

    public void SetStatusBanner(string message)
    {
        StatusBanner = message;
    }

    public void SetCommandResult(string summary, string? correctionHint = null)
    {
        IsCommandRunning = false;
        RunningCommandText = null;
        LastCommandOutputSummary = summary;
        LastCommandCorrectionHint = correctionHint;
        StatusBanner = summary;
    }

    /// <summary>
    /// Creates an immutable ProcessActionBinding ONLY when the Processes view is active and the selected
    /// process identity is valid (MON-02). Never arms hidden process selections from other tabs.
    /// </summary>
    public bool BeginTerminateConfirmation(MonitorSnapshot snapshot, bool force = false, SafeProcessEntry? explicitProcess = null)
    {
        if (explicitProcess is null && ActiveTab != MonitorViewTab.Processes)
        {
            StatusBanner = $"Process {(force ? "kill" : "stop")} is only available in the Processes view (active view: {ActiveTab}).";
            return false;
        }

        if (explicitProcess is null && SelectedIdentityInvalidated)
        {
            StatusBanner = "Previous process selection exited or was reused -- explicitly select a live process before arming termination.";
            return false;
        }

        SafeProcessEntry? proc = explicitProcess ?? GetSelectedProcess();
        if (proc is null)
        {
            StatusBanner = "No live process selected for termination.";
            return false;
        }

        if (proc.CreationTimeUtcTicks is null or <= 0)
        {
            StatusBanner = $"Cannot bind safe identity for PID {proc.Pid} ({proc.Name}): creation timestamp unavailable (access denied/protected).";
            return false;
        }

        DateTimeOffset? procFreshnessUtc = snapshot.GroupFreshness is not null &&
            snapshot.GroupFreshness.TryGetValue("Processes", out var pf)
            ? pf.LastSucceededUtc
            : null;

        PendingActionBinding = new ProcessActionBinding(
            Pid: proc.Pid,
            CreationTimeUtcTicks: proc.CreationTimeUtcTicks.Value,
            ExpectedName: proc.Name,
            ExpectedExecutablePath: proc.ExecutableName,
            SnapshotGeneration: snapshot.Generation,
            ProcessGroupObservedAtUtc: procFreshnessUtc);
        PendingActionForce = force;
        InputMode = MonitorInputMode.ConfirmTerminate;
        StatusBanner = $"CONFIRM {(force ? "FORCE KILL" : "STOP")} PID {proc.Pid} ({proc.Name}, ticks={proc.CreationTimeUtcTicks.Value})? Press 'y' to execute via SC.3, any other key to cancel.";
        return true;
    }

    public void CancelPendingAction()
    {
        PendingActionBinding = null;
        PendingActionForce = false;
        if (InputMode == MonitorInputMode.ConfirmTerminate)
            InputMode = MonitorInputMode.Normal;
        StatusBanner = "Action cancelled -- no process mutated.";
    }

    /// <summary>
    /// Revalidates a ProcessActionBinding immediately before dispatch against the latest snapshot,
    /// rejecting stale process freshness (MON-07), exited processes, PID reuse, and executable mismatches.
    /// </summary>
    public static ProcessActionValidationResult RevalidateProcessAction(
        ProcessActionBinding binding,
        MonitorSnapshot latestSnapshot,
        DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(latestSnapshot);

        if (binding.Pid <= 4)
            return new(false, "PROTECTED_SYSTEM_PID", $"PID {binding.Pid} is a protected Windows system process.");

        if (binding.CreationTimeUtcTicks <= 0)
            return new(false, "MISSING_CREATION_IDENTITY", $"PID {binding.Pid} lacks authoritative creation identity.");

        if (latestSnapshot.GroupFreshness is not null &&
            latestSnapshot.GroupFreshness.TryGetValue("Processes", out var procGroup))
        {
            if (procGroup.State == TelemetryGroupState.Error)
                return new(false, "PROCESS_TELEMETRY_ERROR", $"Process telemetry is in error state ({procGroup.LastError}); refusing stale mutation authorization.");

            if (procGroup.State == TelemetryGroupState.Stale)
                return new(false, "STALE_PROCESS_OBSERVATION", "Process observation is stale; refusing mutation authorization.");

            if (procGroup.LastSucceededUtc.HasValue)
            {
                double ageSec = ((nowUtc ?? DateTimeOffset.UtcNow) - procGroup.LastSucceededUtc.Value).TotalSeconds;
                if (ageSec > MaxProcessAgeSecondsForMutation)
                    return new(false, "STALE_PROCESS_OBSERVATION", $"Process snapshot age ({ageSec:F1}s) exceeds {MaxProcessAgeSecondsForMutation:F0}s authorization freshness limit.");
            }
        }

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
            int cursor = Math.Clamp(CommandCursorPosition, 0, buf.Length);
            bool hasWorkctlPrefix = buf.StartsWith("workctl ", StringComparison.OrdinalIgnoreCase);
            string effectiveBuf = hasWorkctlPrefix ? buf : $"workctl {buf}";
            int effectiveCursor = hasWorkctlPrefix ? cursor : cursor + 8;

            var req = new StructuredCompletionRequest(
                CommandBuffer: effectiveBuf,
                CursorPosition: effectiveCursor,
                Shell: CompletionShellKind.PowerShell7,
                TerminalCwd: Environment.CurrentDirectory,
                ContextGeneration: snapshot.Generation);

            StructuredCompletionResult res = dispatcher.StructuredCompletion.Complete(req);

            var candidates = res.Candidates
                .Where(c => !string.IsNullOrWhiteSpace(c.InsertText))
                .Take(6)
                .ToList();

            // Inject contextual selected-PID / observed-port candidate preserving exact replacement span
            SafeProcessEntry? selProc = ActiveTab == MonitorViewTab.Processes ? GetSelectedProcess() : null;
            if (selProc is not null &&
                (buf.StartsWith("proc inspect ", StringComparison.OrdinalIgnoreCase) ||
                 buf.StartsWith("proc stop ", StringComparison.OrdinalIgnoreCase) ||
                 buf.StartsWith("proc kill ", StringComparison.OrdinalIgnoreCase)) &&
                !buf.Contains(selProc.Pid.ToString(), StringComparison.Ordinal))
            {
                candidates.Insert(0, new StructuredCompletionCandidate(
                    Label: $"--pid {selProc.Pid} ({selProc.Name})",
                    InsertText: $"--pid {selProc.Pid}",
                    ReplaceStart: res.ReplaceStart,
                    ReplaceLength: res.ReplaceLength,
                    Category: CompletionCategory.Suggestion,
                    ToolId: "workctl",
                    Score: 100.0,
                    Breakdown: new CompletionScoreBreakdown(100, 0, 0, 0, 0, 0),
                    Provenance: CommandKnowledgeProvenance.BuiltInContract,
                    Availability: CommandAvailabilityState.Available,
                    Risk: buf.StartsWith("proc inspect", StringComparison.OrdinalIgnoreCase) ? CommandRiskLevel.ReadOnly : CommandRiskLevel.Mutating,
                    Reason: "Selected monitor process"));
            }

            PortEndpointObservation? selPort = ActiveTab == MonitorViewTab.Ports ? GetSelectedPort() : null;
            if (selPort is not null &&
                buf.StartsWith("port who ", StringComparison.OrdinalIgnoreCase) &&
                !buf.Contains(selPort.LocalPort.ToString(), StringComparison.Ordinal))
            {
                candidates.Insert(0, new StructuredCompletionCandidate(
                    Label: $"--port {selPort.LocalPort} ({selPort.ProcessName ?? "unknown"})",
                    InsertText: $"--port {selPort.LocalPort}",
                    ReplaceStart: res.ReplaceStart,
                    ReplaceLength: res.ReplaceLength,
                    Category: CompletionCategory.Suggestion,
                    ToolId: "workctl",
                    Score: 100.0,
                    Breakdown: new CompletionScoreBreakdown(100, 0, 0, 0, 0, 0),
                    Provenance: CommandKnowledgeProvenance.BuiltInContract,
                    Availability: CommandAvailabilityState.Available,
                    Risk: CommandRiskLevel.ReadOnly,
                    Reason: "Selected monitor port"));
            }

            CommandCandidates = candidates;
            CommandGhostSuffix = cursor == buf.Length ? (res.InlineGhostSuffix ?? string.Empty) : string.Empty;
        }
        catch
        {
            CommandCandidates = [];
            CommandGhostSuffix = string.Empty;
        }
    }

    private void ReconcileProcessSelection(
        IReadOnlyList<SafeProcessEntry> visible,
        IReadOnlyList<SafeProcessEntry> allProcesses,
        int viewportRows)
    {
        if (visible.Count == 0)
        {
            SelectedIndex = 0;
            ScrollOffset = 0;
            if (SelectedIdentity.HasValue)
            {
                SelectedIdentityInvalidated = true;
                SelectedIdentity = null;
                ClearInspectedProcess();
                if (PendingActionBinding is not null)
                    CancelPendingAction();
            }
            return;
        }

        if (SelectedIdentity is { } id)
        {
            for (int i = 0; i < visible.Count; i++)
            {
                if (id.Matches(visible[i]))
                {
                    SelectedIndex = i;
                    EnsureScrollVisible(viewportRows);
                    return;
                }
            }

            SafeProcessEntry? samePid = allProcesses.FirstOrDefault(p => p.Pid == id.Pid);
            if (samePid is not null && id.IsPidReuseFor(samePid))
            {
                SelectedIdentityInvalidated = true;
                SelectedIdentity = null;
                ClearInspectedProcess();
                if (PendingActionBinding?.Pid == id.Pid)
                    CancelPendingAction();
                StatusBanner = $"PID {id.Pid} reused by '{samePid.Name}' (was '{id.Name}') -- selection invalidated; reselect explicitly.";
                return;
            }
            if (samePid is null)
            {
                SelectedIdentityInvalidated = true;
                SelectedIdentity = null;
                ClearInspectedProcess();
                if (PendingActionBinding?.Pid == id.Pid)
                    CancelPendingAction();
                StatusBanner = $"Selected process PID {id.Pid} ({id.Name}) exited -- selection invalidated; reselect explicitly.";
                return;
            }

            // Process is still alive with matching identity but hidden by active filter or collapsed tree branch.
            // Never silently jump SelectedIdentity to a different visible process.
            SelectedIdentityInvalidated = true;
            ClearInspectedProcess();
            if (PendingActionBinding?.Pid == id.Pid)
                CancelPendingAction();
            StatusBanner = $"Selected process PID {id.Pid} ({id.Name}) hidden by filter/collapsed tree -- reselect explicitly.";
            return;
        }

        if (!SelectedIdentityInvalidated)
        {
            SelectedIndex = Math.Clamp(SelectedIndex, 0, visible.Count - 1);
            EnsureScrollVisible(viewportRows);
            CaptureSelectedIdentity();
        }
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

    private void InvalidateCache() => _cachedSnapshotGen = -1;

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

    public static IReadOnlyList<PortEndpointObservation> FilterPorts(IReadOnlyList<PortEndpointObservation> ports, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return ports;

        string f = query.Trim();
        return ports.Where(p =>
            p.LocalPort.ToString().Contains(f, StringComparison.Ordinal) ||
            (p.LocalAddress?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (p.Protocol?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (p.ProcessName?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false) ||
            p.OwningPid.ToString().Contains(f, StringComparison.Ordinal)).ToList();
    }

    public static IReadOnlyList<WindowsServiceObservation> FilterServices(IReadOnlyList<WindowsServiceObservation> services, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return services;

        string f = query.Trim();
        return services.Where(s =>
            s.ServiceName.Contains(f, StringComparison.OrdinalIgnoreCase) ||
            (s.DisplayName?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
    }

    public static IReadOnlyList<WindowsServiceObservation> SortServices(IReadOnlyList<WindowsServiceObservation> services, bool byState)
    {
        return byState
            ? services.OrderBy(s => s.CurrentState, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.ServiceName, StringComparer.OrdinalIgnoreCase).ToList()
            : services.OrderBy(s => s.ServiceName, StringComparer.OrdinalIgnoreCase).ToList();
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
