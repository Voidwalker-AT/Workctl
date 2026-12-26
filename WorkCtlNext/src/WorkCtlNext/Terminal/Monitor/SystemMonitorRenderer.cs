using System.Globalization;
using System.Text;
using WorkCtlNext.Providers;
using WorkCtlNext.ShellIntegration;

namespace WorkCtlNext.Terminal.Monitor;

public enum MonitorHitKind
{
    Tab = 0,
    SortColumn = 1,
    Row = 2
}

/// <summary>
/// Exact 1-based terminal cell region recorded during frame rendering for accurate mouse hit-testing (MON-09).
/// </summary>
public sealed record MonitorHitRegion(
    MonitorHitKind Kind,
    int Row1Based,
    int StartCol1Based,
    int EndCol1Based,
    MonitorViewTab? Tab = null,
    MonitorSortField? SortField = null,
    int? RowIndex = null);

public sealed record MonitorRenderedFrame(
    IReadOnlyList<string> Lines,
    IReadOnlyList<MonitorHitRegion> HitRegions,
    int Width,
    int Height);

/// <summary>
/// Builds Quiet Graphite / High Contrast ANSI frames for WorkCtl's interactive system monitor.
/// Fixes MON-08 (strict actual-dimension enforcement, ANSI/Rune-aware clipping, untrusted string sanitization,
/// &lt;32x8 minimal fallback), MON-09 (exact rendered hit-region map), MON-10 (full navigable secondary views),
/// MON-13 (zero null-to-zero conversions), MON-14 (honest GPU/OEM provenance), and 60 FPS deterministic idle output.
/// </summary>
public static class SystemMonitorRenderer
{
    private const string Reset = "\u001b[0m";
    private const string Bold = "\u001b[1m";
    private const string Dim = "\u001b[2m";
    private const string Inverse = "\u001b[7m";
    private const string Accent = "\u001b[38;2;122;162;247m";
    private const string Green = "\u001b[38;2;115;218;202m";
    private const string Amber = "\u001b[38;2;224;175;104m";
    private const string Red = "\u001b[38;2;247;118;142m";
    private const string Muted = "\u001b[38;2;130;138;150m";
    private const string SelectedBg = "\u001b[48;2;41;46;66m\u001b[38;2;235;240;250m";
    private const string HeaderBg = "\u001b[48;2;28;31;43m\u001b[38;2;192;202;245m";

    private static readonly char[] SparkBlocks = ['▁', '▂', '▃', '▄', '▅', '▆', '▇', '█'];

    public static IReadOnlyList<string> BuildFrame(
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int height,
        double lastRenderMs,
        bool highContrast = false,
        bool asciiOnly = false) =>
        BuildFrameWithLayout(snapshot, state, width, height, lastRenderMs, highContrast, asciiOnly).Lines;

    public static MonitorRenderedFrame BuildFrameWithLayout(
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int height,
        double lastRenderMs = 0,
        bool highContrast = false,
        bool asciiOnly = false)
    {
        // MON-08: Never inflate width or height above actual terminal dimensions
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        var hitRegions = new List<MonitorHitRegion>(32);

        // MON-08: Minimal clean fallback for tiny terminals (< 32x8)
        if (w < 32 || h < 8)
        {
            return BuildMinimalFallbackFrame(snapshot, state, w, h, hitRegions);
        }

        var rawLines = new List<string>(h);

        // Row 1: Title & View Tabs (with exact hit regions, deterministic for 0-byte idle frames)
        rawLines.Add(BuildHeaderBar(snapshot, state, w, highContrast, hitRegions));

        // Row 2: Live CPU & Memory Sparkline Telemetry Ribbon
        rawLines.Add(BuildSparklineRibbon(snapshot, w, asciiOnly));

        // Row 3: Search / Command / Confirm Context Bar
        rawLines.Add(BuildContextBar(snapshot, state, w, highContrast));

        // Reserve bottom 2 rows for Status + Keybind Footer (and optional Details drawer)
        int detailsHeight = (state.ActiveTab == MonitorViewTab.Processes && state.DetailsOpen && h >= 16) ? 4 : 0;
        int bodyHeight = Math.Max(2, h - 5 - detailsHeight);

        switch (state.ActiveTab)
        {
            case MonitorViewTab.Processes:
                RenderProcessesBody(rawLines, snapshot, state, w, bodyHeight, asciiOnly, hitRegions);
                break;
            case MonitorViewTab.System:
                RenderSystemBody(rawLines, snapshot, state, w, bodyHeight, asciiOnly, hitRegions);
                break;
            case MonitorViewTab.Ports:
                RenderPortsBody(rawLines, snapshot, state, w, bodyHeight, hitRegions);
                break;
            case MonitorViewTab.Services:
                RenderServicesBody(rawLines, snapshot, state, w, bodyHeight, hitRegions);
                break;
            case MonitorViewTab.Hardware:
                RenderHardwareBody(rawLines, snapshot, state, w, bodyHeight, hitRegions);
                break;
        }

        while (rawLines.Count < 3 + bodyHeight)
            rawLines.Add(string.Empty);
        if (rawLines.Count > 3 + bodyHeight)
            rawLines.RemoveRange(3 + bodyHeight, rawLines.Count - (3 + bodyHeight));

        if (detailsHeight > 0)
            RenderProcessDetailsDrawer(rawLines, state, w, detailsHeight);

        // Footer Row 1: Status / Command Result (sanitized)
        string statusColor = state.InputMode == MonitorInputMode.ConfirmTerminate
            ? Red
            : (state.IsCommandRunning ? Amber : Muted);
        string safeBanner = SanitizeUntrusted(state.StatusBanner);
        rawLines.Add($"{statusColor}{safeBanner}{Reset}");

        // Footer Row 2: Keybind Bar
        string footerKeys = state.LastCommandCorrectionHint is not null && state.InputMode == MonitorInputMode.Normal
            ? " [↑↓/jk]Nav [/]Search [s]Sort [t]Tree [Enter]Details [F2]InsertFix [:]Cmd [1-5]Views [q]Quit "
            : " [↑↓/jk]Nav [/]Search [s]Sort [t]Tree [Enter/d]Details [F9/K]Stop [:]Cmd [1-5/Tab]Views [q]Quit ";
        rawLines.Add($"{HeaderBg}{footerKeys}{Reset}");

        // Enforce exact height and strict ANSI/grapheme-aware width clipping on EVERY line (MON-08)
        var clipped = new List<string>(h);
        for (int i = 0; i < Math.Min(h, rawLines.Count); i++)
            clipped.Add(ClipAnsiLineToWidth(rawLines[i], w));
        while (clipped.Count < h)
            clipped.Add(string.Empty);

        return new MonitorRenderedFrame(clipped, hitRegions, w, h);
    }

    private static MonitorRenderedFrame BuildMinimalFallbackFrame(
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int w,
        int h,
        List<MonitorHitRegion> hitRegions)
    {
        var lines = new List<string>(h);
        string cpu = snapshot.CpuTotalPercent.HasValue ? $"{snapshot.CpuTotalPercent.Value:F0}%" : "n/a";
        string mem = snapshot.MemoryUsedPercent.HasValue ? $"{snapshot.MemoryUsedPercent.Value:F0}%" : "n/a";

        if (h >= 1) lines.Add(ClipAnsiLineToWidth($"{Bold}WORKCTL {state.ActiveTab}{Reset}", w));
        if (h >= 2) lines.Add(ClipAnsiLineToWidth($"CPU:{cpu} MEM:{mem} P:{snapshot.TotalProcessCount}", w));
        if (h >= 3) lines.Add(ClipAnsiLineToWidth($"Resize >=32x8 ({w}x{h}) [q]Quit", w));
        while (lines.Count < h)
            lines.Add(string.Empty);

        return new MonitorRenderedFrame(lines, hitRegions, w, h);
    }

    private static string BuildHeaderBar(
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        bool highContrast,
        List<MonitorHitRegion> hitRegions)
    {
        var sb = new StringBuilder(width + 96);
        int col = 1;

        string title = width >= 64 ? " WORKCTL MONITOR " : " WORKCTL ";
        sb.Append(highContrast ? Bold : $"{HeaderBg}{Bold}");
        sb.Append(title);
        sb.Append(highContrast ? Reset : $"{Reset}{HeaderBg}");
        col += title.Length;

        (MonitorViewTab Tab, string Label)[] tabs =
        [
            (MonitorViewTab.Processes, "Proc"),
            (MonitorViewTab.System, "Sys"),
            (MonitorViewTab.Ports, "Ports"),
            (MonitorViewTab.Services, "Svc"),
            (MonitorViewTab.Hardware, "Hw")
        ];

        foreach (var (tab, label) in tabs)
        {
            bool active = state.ActiveTab == tab;
            string visible = active ? $"[{(int)tab}:{label}]" : $" {(int)tab}:{label} ";
            int startCol = col;
            int endCol = col + visible.Length - 1;
            if (startCol <= width)
            {
                hitRegions.Add(new MonitorHitRegion(
                    MonitorHitKind.Tab,
                    Row1Based: 1,
                    StartCol1Based: startCol,
                    EndCol1Based: Math.Min(width, endCol),
                    Tab: tab));
            }

            sb.Append(active ? $"{Bold}{Accent}{visible}{Reset}{HeaderBg}" : $"{Muted}{visible}{Reset}{HeaderBg}");
            col += visible.Length;
        }

        string provTag = snapshot.IsControlledFixture ? "FIXTURE" : "LIVE";
        string degradedTag = snapshot.DegradedReasons.Count > 0 ? $" WARN:{snapshot.DegradedReasons.Count}" : string.Empty;
        string right = $"  {provTag} gen:{snapshot.Generation}{degradedTag}";
        sb.Append($"{Dim}{right}{Reset}");
        return sb.ToString();
    }

    private static string BuildSparklineRibbon(MonitorSnapshot snapshot, int width, bool asciiOnly)
    {
        string cpuVal = snapshot.CpuTotalPercent.HasValue
            ? $"{snapshot.CpuTotalPercent.Value,5:F1}%"
            : "  n/a ";

        // MON-13: Never substitute 0 for null memory telemetry
        string memVal = (snapshot.MemoryUsedPercent.HasValue && snapshot.MemoryUsedBytes.HasValue && snapshot.MemoryTotalBytes is > 0)
            ? $"{snapshot.MemoryUsedPercent.Value,4:F0}% ({FormatBytes(snapshot.MemoryUsedBytes)}/{FormatBytes(snapshot.MemoryTotalBytes)})"
            : "n/a";

        int graphLen = width >= 100 ? 16 : (width >= 76 ? 10 : 0);
        string cpuGraph = graphLen > 0 ? " " + BuildSparkline(snapshot.CpuHistory, graphLen, asciiOnly) : string.Empty;
        string memGraph = graphLen > 0 ? " " + BuildSparkline(snapshot.MemoryHistory, graphLen, asciiOnly) : string.Empty;

        string cpuColor = snapshot.CpuTotalPercent is >= 80 ? Red : (snapshot.CpuTotalPercent is >= 50 ? Amber : Green);
        string memColor = snapshot.MemoryUsedPercent is >= 85 ? Red : (snapshot.MemoryUsedPercent is >= 65 ? Amber : Green);

        return $" {Bold}CPU{Reset} {cpuColor}{cpuVal}{cpuGraph}{Reset}  |  {Bold}MEM{Reset} {memColor}{memVal}{memGraph}{Reset}  |  {Bold}PROCS{Reset} {snapshot.TotalProcessCount}";
    }

    private static string BuildContextBar(MonitorSnapshot snapshot, MonitorStateController state, int width, bool highContrast)
    {
        if (state.InputMode == MonitorInputMode.Search)
        {
            int matchCount = state.ActiveTab switch
            {
                MonitorViewTab.Ports => state.VisiblePorts.Count,
                MonitorViewTab.Services => state.VisibleServices.Count,
                _ => state.VisibleProcesses.Count
            };
            string safeQuery = SanitizeUntrusted(state.SearchQuery);
            return $" {Accent}/{Reset} {Bold}{safeQuery}{Reset}_  {Muted}({matchCount} matches; Enter keep, Esc clear){Reset}";
        }

        if (state.InputMode == MonitorInputMode.Command)
        {
            string buf = SanitizeUntrusted(state.CommandBuffer);
            int cur = Math.Clamp(state.CommandCursorPosition, 0, buf.Length);
            string before = buf[..cur];
            string cursorCh = cur < buf.Length ? buf[cur].ToString() : " ";
            string after = cur < buf.Length ? buf[(cur + 1)..] : string.Empty;

            string ghostVt = PowerShellIntegrationScripts.ResolveInlinePredictionVt(highContrast: highContrast);
            string ghost = (cur == buf.Length && !string.IsNullOrEmpty(state.CommandGhostSuffix))
                ? $"{ghostVt}{SanitizeUntrusted(state.CommandGhostSuffix)}{Reset}"
                : string.Empty;

            string hint = string.Empty;
            if (state.CommandCandidates.Count > 0)
            {
                int sel = Math.Clamp(state.SelectedCandidateIndex, 0, state.CommandCandidates.Count - 1);
                var preview = state.CommandCandidates.Take(3).Select((c, idx) =>
                    idx == sel ? $"*{SanitizeUntrusted(c.InsertText)}*" : SanitizeUntrusted(c.InsertText));
                hint = $"  {Muted}[Tab: {string.Join(", ", preview)}]{Reset}";
            }

            return $" {Amber}:{Reset} {before}{Inverse}{cursorCh}{Reset}{after}{ghost}{hint}";
        }

        if (state.InputMode == MonitorInputMode.ConfirmTerminate && state.PendingActionBinding is { } b)
        {
            string safeName = SanitizeUntrusted(b.ExpectedName);
            return $" {Red}{Bold}CONFIRM {(state.PendingActionForce ? "KILL" : "STOP")}:{Reset} PID {b.Pid} ({safeName}) [y=confirm / any key=cancel]";
        }

        string filterTag = string.IsNullOrWhiteSpace(state.SearchQuery) ? "none" : $"'{SanitizeUntrusted(state.SearchQuery)}'";
        string modeTag = state.TreeMode ? "TREE" : "FLAT";
        string sortArrow = state.SortDescending ? "v" : "^";
        string powerTag = SanitizeUntrusted(snapshot.PowerMode?.EffectivePowerMode) is { Length: > 0 } pm ? pm : "n/a";
        string invalidTag = state.SelectedIdentityInvalidated ? $"  {Amber}[SEL EXITED - RESELECT]{Reset}" : string.Empty;
        return $" {Muted}View:{state.ActiveTab}  Mode:{modeTag}  Sort:{state.SortField}({sortArrow})  Filter:{filterTag}  Power:{powerTag}{Reset}{invalidTag}";
    }

    private static void RenderProcessesBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int bodyHeight,
        bool asciiOnly,
        List<MonitorHitRegion> hitRegions)
    {
        bool wide = width >= 84;
        int headerRow = lines.Count + 1; // 1-based row 4

        if (wide)
        {
            string header = $" {"PID",7}  {"CPU%",6}  {"MEM",9}  {"THR",4}  {"ACCESS",6}  {"NAME / TREE"}";
            lines.Add($"{Bold}{Muted}{header}{Reset}");
            hitRegions.Add(new(MonitorHitKind.SortColumn, headerRow, 2, 8, SortField: MonitorSortField.Pid));
            hitRegions.Add(new(MonitorHitKind.SortColumn, headerRow, 11, 16, SortField: MonitorSortField.Cpu));
            hitRegions.Add(new(MonitorHitKind.SortColumn, headerRow, 19, 27, SortField: MonitorSortField.Memory));
            hitRegions.Add(new(MonitorHitKind.SortColumn, headerRow, 30, 33, SortField: MonitorSortField.Threads));
            hitRegions.Add(new(MonitorHitKind.SortColumn, headerRow, 44, width, SortField: MonitorSortField.Name));
        }
        else
        {
            string header = $" {"PID",6} {"CPU%",5} {"MEM",7} {"NAME"}";
            lines.Add($"{Bold}{Muted}{header}{Reset}");
            hitRegions.Add(new(MonitorHitKind.SortColumn, headerRow, 2, 7, SortField: MonitorSortField.Pid));
            hitRegions.Add(new(MonitorHitKind.SortColumn, headerRow, 9, 13, SortField: MonitorSortField.Cpu));
            hitRegions.Add(new(MonitorHitKind.SortColumn, headerRow, 15, 21, SortField: MonitorSortField.Memory));
            hitRegions.Add(new(MonitorHitKind.SortColumn, headerRow, 23, width, SortField: MonitorSortField.Name));
        }

        int dataRows = Math.Max(1, bodyHeight - 1);
        int totalRows = state.TreeMode ? state.VisibleTreeRows.Count : state.VisibleProcesses.Count;

        if (totalRows == 0)
        {
            lines.Add($" {Muted}(No matching processes){Reset}");
            return;
        }

        int start = Math.Clamp(state.ScrollOffset, 0, Math.Max(0, totalRows - 1));
        int end = Math.Min(totalRows, start + dataRows);

        for (int i = start; i < end; i++)
        {
            bool selected = !state.SelectedIdentityInvalidated && i == state.SelectedIndex;
            SafeProcessEntry p;
            string displayName;

            if (state.TreeMode)
            {
                var row = state.VisibleTreeRows[i];
                p = row.Entry;
                string indent = row.Depth > 0
                    ? new string(' ', Math.Min(row.Depth, 8) * 2) + (asciiOnly ? "+- " : "└─ ")
                    : string.Empty;
                string marker = row.HasChildren ? (row.IsExpanded ? "[-] " : "[+] ") : "    ";
                displayName = $"{indent}{marker}{SanitizeUntrusted(p.Name)}";
            }
            else
            {
                p = state.VisibleProcesses[i];
                displayName = SanitizeUntrusted(p.Name);
            }

            string cpuStr = p.CpuPercent.HasValue ? $"{p.CpuPercent.Value,5:F1}%" : "   n/a";
            string memStr = p.WorkingSetBytes.HasValue ? FormatBytes(p.WorkingSetBytes) : "n/a";
            string accStr = string.Equals(p.AccessState, "OK", StringComparison.OrdinalIgnoreCase) ? "OK" : "RESTR";

            string rowText = wide
                ? $" {p.Pid,7}  {cpuStr,6}  {memStr,9}  {p.ThreadCount,4}  {accStr,6}  {displayName}"
                : $" {p.Pid,6} {cpuStr,5} {memStr,7} {displayName}";

            int row1Based = lines.Count + 1;
            hitRegions.Add(new(MonitorHitKind.Row, row1Based, 1, width, Tab: MonitorViewTab.Processes, RowIndex: i));
            lines.Add(selected ? $"{SelectedBg}{rowText}{Reset}" : rowText);
        }
    }

    private static void RenderSystemBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int bodyHeight,
        bool asciiOnly,
        List<MonitorHitRegion> hitRegions)
    {
        int barW = Math.Clamp(width - 36, 8, 36);

        void AddSectionRow(int secIdx, string text)
        {
            if (lines.Count - 3 >= bodyHeight) return;
            int row1Based = lines.Count + 1;
            hitRegions.Add(new(MonitorHitKind.Row, row1Based, 1, width, Tab: MonitorViewTab.System, RowIndex: secIdx));
            lines.Add(state.SystemSectionIndex == secIdx ? $"{SelectedBg}{text}{Reset}" : text);
        }

        // Section 0: CPU Total + Provenance (MON-12)
        string cpuBar = snapshot.CpuTotalPercent.HasValue
            ? $"[{BuildBar(snapshot.CpuTotalPercent.Value, barW, asciiOnly)}] {snapshot.CpuTotalPercent.Value,5:F1}%"
            : $"[{new string(asciiOnly ? '.' : '·', barW)}] sampling...";
        AddSectionRow(0, $" {Bold}CPU Total{Reset} : {cpuBar} ({SanitizeUntrusted(snapshot.CpuProvenance)})");

        // Section 1: Per-Core CPU summary (MON-12)
        if (snapshot.PerCoreCpuPercent is { Count: > 0 } cores)
        {
            int maxShow = Math.Min(cores.Count, Math.Max(2, (width - 14) / 11));
            var coreParts = new List<string>(maxShow);
            for (int c = 0; c < maxShow; c++)
                coreParts.Add($"C{c}:{cores[c],4:F0}%");
            string more = cores.Count > maxShow ? $" +{cores.Count - maxShow}" : string.Empty;
            AddSectionRow(1, $" {Bold}Per-Core{Reset}  : {string.Join(" ", coreParts)}{more}");
        }
        else
        {
            AddSectionRow(1, $" {Bold}Per-Core{Reset}  : {Muted}per-core counters sampling / unavailable{Reset}");
        }

        // Section 2: Memory (MON-13: zero null-to-zero)
        string ramText = (snapshot.MemoryUsedPercent.HasValue && snapshot.MemoryUsedBytes.HasValue && snapshot.MemoryTotalBytes is > 0)
            ? $"[{BuildBar(snapshot.MemoryUsedPercent.Value, barW, asciiOnly)}] {snapshot.MemoryUsedPercent.Value:F1}% ({FormatBytes(snapshot.MemoryUsedBytes)} / {FormatBytes(snapshot.MemoryTotalBytes)})"
            : "n/a (memory telemetry unavailable)";
        AddSectionRow(2, $" {Bold}RAM Used{Reset}  : {ramText}");

        // Section 3: Process & Thread Totals
        AddSectionRow(3, $" {Bold}Processes{Reset} : Total={snapshot.TotalProcessCount}  Threads={snapshot.TotalThreadCount}  Restricted={snapshot.AccessDeniedProcessCount}");

        // Section 4: Storage Volumes
        AddSectionRow(4, $" {Bold}{Accent}Storage Volumes ({snapshot.Disks.Count}){Reset}");
        foreach (var d in snapshot.Disks.Take(Math.Max(1, bodyHeight - 7)))
        {
            if (lines.Count - 3 >= bodyHeight - 1) break;
            string usedPct = d.UsedPercent.HasValue ? $"{d.UsedPercent.Value,5:F1}%" : "  n/a ";
            string avail = FormatBytes(d.AvailableBytes);
            string total = FormatBytes(d.TotalBytes);
            string vol = SanitizeUntrusted(d.VolumeName);
            string fs = SanitizeUntrusted(d.FileSystem ?? "n/a");
            string lbl = SanitizeUntrusted(d.Label ?? d.DriveType);
            lines.Add($"   {vol,-6} {fs,-6} {usedPct}  Free: {avail,9} / {total,9}  ({lbl})");
        }

        // Section 5: Network & Freshness Summary (MON-07)
        int upNics = snapshot.NetworkInterfaces.Count(n => string.Equals(n.OperationalState, "Up", StringComparison.OrdinalIgnoreCase));
        int errGroups = snapshot.GroupFreshness?.Values.Count(g => g.State == TelemetryGroupState.Error) ?? 0;
        AddSectionRow(5, $" {Bold}Network{Reset}   : {upNics}/{snapshot.NetworkInterfaces.Count} UP  |  Listening Ports: {snapshot.Ports.Count}  |  Group Errors: {errGroups}");
    }

    private static void RenderPortsBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int bodyHeight,
        List<MonitorHitRegion> hitRegions)
    {
        lines.Add($"{Bold}{Muted} {"PROTO",5}  {"PORT",6}  {"STATE",11}  {"PID",7}  {"ADDRESS",-18}  {"PROCESS"}  [READ-ONLY]{Reset}");
        int dataRows = Math.Max(1, bodyHeight - 1);
        var ports = state.VisiblePorts;

        if (ports.Count == 0)
        {
            lines.Add($" {Muted}(No matching listening ports){Reset}");
            return;
        }

        int start = Math.Clamp(state.PortScrollOffset, 0, Math.Max(0, ports.Count - 1));
        int end = Math.Min(ports.Count, start + dataRows);
        for (int i = start; i < end; i++)
        {
            var p = ports[i];
            bool sel = i == state.PortSelectedIndex;
            string addr = TruncatePlain(SanitizeUntrusted(p.LocalAddress), 18);
            string proc = SanitizeUntrusted(p.ProcessName ?? "n/a");
            string st = TruncatePlain(SanitizeUntrusted(p.State ?? "n/a"), 11);
            string row = $" {SanitizeUntrusted(p.Protocol),5}  {p.LocalPort,6}  {st,11}  {p.OwningPid,7}  {addr,-18}  {proc}";
            int row1Based = lines.Count + 1;
            hitRegions.Add(new(MonitorHitKind.Row, row1Based, 1, width, Tab: MonitorViewTab.Ports, RowIndex: i));
            lines.Add(sel ? $"{SelectedBg}{row}{Reset}" : row);
        }
    }

    private static void RenderServicesBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int bodyHeight,
        List<MonitorHitRegion> hitRegions)
    {
        lines.Add($"{Bold}{Muted} {"STATE",10}  {"PID",7}  {"START",10}  {"SERVICE NAME",-24}  {"DISPLAY NAME"}  {Amber}[READ-ONLY]{Reset}");
        int dataRows = Math.Max(1, bodyHeight - 1);
        var services = state.VisibleServices;

        if (services.Count == 0)
        {
            lines.Add($" {Muted}(No matching Windows services){Reset}");
            return;
        }

        int start = Math.Clamp(state.ServiceScrollOffset, 0, Math.Max(0, services.Count - 1));
        int end = Math.Min(services.Count, start + dataRows);
        for (int i = start; i < end; i++)
        {
            var s = services[i];
            bool sel = i == state.ServiceSelectedIndex;
            string pidStr = s.ProcessId is > 0 ? s.ProcessId.Value.ToString(CultureInfo.InvariantCulture) : "-";
            string row = $" {TruncatePlain(SanitizeUntrusted(s.CurrentState), 10),10}  {pidStr,7}  {TruncatePlain(SanitizeUntrusted(s.StartType ?? "-"), 10),10}  {TruncatePlain(SanitizeUntrusted(s.ServiceName), 24),-24}  {SanitizeUntrusted(s.DisplayName)}";
            int row1Based = lines.Count + 1;
            hitRegions.Add(new(MonitorHitKind.Row, row1Based, 1, width, Tab: MonitorViewTab.Services, RowIndex: i));
            lines.Add(sel ? $"{SelectedBg}{row}{Reset}" : row);
        }
    }

    private static void RenderHardwareBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int bodyHeight,
        List<MonitorHitRegion> hitRegions)
    {
        int itemIdx = 0;
        void AddHwItem(string text)
        {
            if (lines.Count - 3 >= bodyHeight) return;
            int idx = itemIdx++;
            int row1Based = lines.Count + 1;
            hitRegions.Add(new(MonitorHitKind.Row, row1Based, 1, width, Tab: MonitorViewTab.Hardware, RowIndex: idx));
            lines.Add(state.HardwareItemIndex == idx ? $"{SelectedBg}{text}{Reset}" : text);
        }

        // Item 0: Power Mode
        lines.Add($" {Bold}{Accent}Power Mode (Read-Only; LIVE_POWER_MUTATION_PENDING_OPERATOR){Reset}");
        if (snapshot.PowerMode is { } pm)
            AddHwItem($"  Supply: {SanitizeUntrusted(pm.SupplyState)}  Effective: {SanitizeUntrusted(pm.EffectivePowerMode ?? "n/a")}  AC: {SanitizeUntrusted(pm.ConfiguredAcModeKey ?? "n/a")}  DC: {SanitizeUntrusted(pm.ConfiguredDcModeKey ?? "n/a")}");
        else
            AddHwItem($"  {Muted}Power mode snapshot pending...{Reset}");

        // Items 1..N: GPU Adapters (MON-14: NEVER claim "Zero dGPU Wake" without measured power-state proof!)
        lines.Add($" {Bold}{Accent}GPU Adapters (WDDM Read-Only; GPU_WAKE_STATE_NOT_MEASURED){Reset}");
        if (snapshot.Gpu is { Adapters.Count: > 0 } gpu)
        {
            foreach (var a in gpu.Adapters.Take(MonitorStateController.MaxDisplayedGpuAdapters))
                AddHwItem($"  {SanitizeUntrusted(a.Description)} ({SanitizeUntrusted(a.AdapterType)}) VRAM: {FormatBytes(a.DedicatedVideoMemoryBytes)} Driver: {SanitizeUntrusted(a.DriverVersion ?? "n/a")}");
        }
        else
        {
            AddHwItem($"  {Muted}No GPU adapters observed yet.{Reset}");
        }

        // Thermal & Fan (MON-14: honest provenance, LIVE_OEM_PROVIDER_NOT_CONNECTED)
        lines.Add($" {Bold}{Accent}Thermal & Fan Telemetry (LIVE_OEM_PROVIDER_NOT_CONNECTED){Reset}");
        if (snapshot.Thermal is { } th)
            AddHwItem($"  Thermal Sensors: {th.SensorCount}  CPU Pkg Temp: {SanitizeUntrusted(th.CpuPackageTempAvailability)}  OmenMon: {SanitizeUntrusted(th.OmenMonStatus)}");
        else
            AddHwItem($"  {Muted}Thermal telemetry pending...{Reset}");

        if (snapshot.Fan is { } fan)
            AddHwItem($"  Fan Status: {SanitizeUntrusted(fan.CapabilityStatus)}  Live Readable Fans: {fan.LiveReadableFanCount}/{fan.FanCount}  HPOmenCap: {(fan.HpOmenCapRunning ? "Running" : "Stopped")}");
        else
            AddHwItem($"  {Muted}Fan telemetry pending...{Reset}");
    }

    private static void RenderProcessDetailsDrawer(List<string> lines, MonitorStateController state, int width, int detailsHeight)
    {
        var sel = state.GetSelectedProcess();
        var det = state.InspectedProcess;
        string hdrName = sel is not null ? $"PID {sel.Pid} ({SanitizeUntrusted(sel.Name)})" : "(none)";
        lines.Add($"{HeaderBg} PROCESS DETAILS {hdrName} {Reset}");

        if (sel is null)
        {
            lines.Add($" {Muted}No process selected (or previous selection exited).{Reset}");
            lines.Add(string.Empty);
            lines.Add(string.Empty);
            return;
        }

        string startStr = sel.StartTimeUtc.HasValue
            ? sel.StartTimeUtc.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)
            : "unavailable";
        string exe = SanitizeUntrusted(det?.ExecutablePath ?? sel.ExecutableName ?? "access_denied / unavailable");
        string parentInfo = det is not null
            ? $"{SanitizeUntrusted(det.ParentName ?? "n/a")} (PPID {det.ParentPid?.ToString(CultureInfo.InvariantCulture) ?? "-"}, Children: {det.ChildCount})"
            : $"PPID {sel.ParentPid?.ToString(CultureInfo.InvariantCulture) ?? "-"}";
        string prot = det is not null && det.IsProtectedSystemProcess ? $"{Red}PROTECTED{Reset}" : $"{Green}Standard{Reset}";

        // MON-13: Never coerce nullable WorkingSetBytes / PrivateMemoryBytes to 0
        string wsStr = FormatBytes(sel.WorkingSetBytes);
        string privStr = FormatBytes(sel.PrivateMemoryBytes);

        lines.Add($"  Identity: PID={sel.Pid}  Created={startStr}  Ticks={sel.CreationTimeUtcTicks?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}  Policy={prot}");
        lines.Add($"  Parent  : {parentInfo}  Threads={sel.ThreadCount}  WS={wsStr}  Priv={privStr}");
        lines.Add($"  Path    : {exe}");
    }

    /// <summary>
    /// Strips ALL ANSI/VT escape sequences (CSI/OSC/ESC) and control characters from untrusted OS/provider strings (MON-08).
    /// </summary>
    public static string SanitizeUntrusted(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            char ch = text[i];
            if (ch == '\u001b')
            {
                i++;
                if (i < text.Length && text[i] == '[')
                {
                    i++;
                    while (i < text.Length && (text[i] < 0x40 || text[i] > 0x7E)) i++;
                    if (i < text.Length) i++;
                }
                else if (i < text.Length && text[i] == ']')
                {
                    i++;
                    while (i < text.Length && text[i] != '\u0007')
                    {
                        if (text[i] == '\u001b' && i + 1 < text.Length && text[i + 1] == '\\')
                        {
                            i += 2;
                            break;
                        }
                        i++;
                    }
                    if (i < text.Length && text[i] == '\u0007') i++;
                }
                else if (i < text.Length)
                {
                    i++;
                }
                continue;
            }

            if (ch == '\u009b')
            {
                i++;
                while (i < text.Length && (text[i] < 0x40 || text[i] > 0x7E)) i++;
                if (i < text.Length) i++;
                continue;
            }

            if (ch is '\r' or '\n' or '\t')
            {
                sb.Append(' ');
                i++;
                continue;
            }

            if (char.IsControl(ch))
            {
                i++;
                continue;
            }

            sb.Append(ch);
            i++;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Clips an ANSI-styled line to at most <paramref name="maxCells"/> visible terminal cells,
    /// preserving valid SGR sequences, avoiding split surrogate pairs or wide characters,
    /// and guaranteeing an SGR reset when styled text is clipped (MON-08).
    /// </summary>
    public static string ClipAnsiLineToWidth(string line, int maxCells)
    {
        if (string.IsNullOrEmpty(line) || maxCells <= 0)
            return string.Empty;

        var sb = new StringBuilder(line.Length + 8);
        int visibleWidth = 0;
        bool sawAnsi = false;
        bool clipped = false;
        int i = 0;

        while (i < line.Length)
        {
            if (line[i] == '\u001b' && i + 1 < line.Length && line[i + 1] == '[')
            {
                int start = i;
                i += 2;
                while (i < line.Length && (line[i] < 0x40 || line[i] > 0x7E))
                    i++;
                if (i < line.Length)
                    i++;

                sawAnsi = true;
                sb.Append(line, start, i - start);
                continue;
            }

            if (!Rune.TryGetRuneAt(line, i, out Rune rune))
            {
                i++;
                continue;
            }

            int runeWidth = GetRuneDisplayWidth(rune);
            if (visibleWidth + runeWidth > maxCells)
            {
                clipped = true;
                break;
            }

            sb.Append(rune.ToString());
            visibleWidth += runeWidth;
            i += rune.Utf16SequenceLength;
        }

        if (sawAnsi && (clipped || !sb.ToString().EndsWith(Reset, StringComparison.Ordinal)))
            sb.Append(Reset);

        return sb.ToString();
    }

    /// <summary>
    /// Measures visible terminal cell width of an ANSI-styled string (excluding CSI escape sequences).
    /// </summary>
    public static int MeasureVisibleWidth(string line)
    {
        if (string.IsNullOrEmpty(line))
            return 0;

        int width = 0;
        int i = 0;
        while (i < line.Length)
        {
            if (line[i] == '\u001b' && i + 1 < line.Length && line[i + 1] == '[')
            {
                i += 2;
                while (i < line.Length && (line[i] < 0x40 || line[i] > 0x7E))
                    i++;
                if (i < line.Length)
                    i++;
                continue;
            }

            if (Rune.TryGetRuneAt(line, i, out Rune rune))
            {
                width += GetRuneDisplayWidth(rune);
                i += rune.Utf16SequenceLength;
            }
            else
            {
                i++;
            }
        }

        return width;
    }

    public static int GetRuneDisplayWidth(Rune rune)
    {
        int v = rune.Value;
        if (v == 0 || Rune.IsControl(rune))
            return 0;

        UnicodeCategory cat = Rune.GetUnicodeCategory(rune);
        if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;

        // East Asian Wide / Fullwidth / Emoji ranges
        if (v >= 0x1100 && (
            v <= 0x115F ||
            v == 0x2329 || v == 0x232A ||
            (v >= 0x2E80 && v <= 0xA4CF && v != 0x303F) ||
            (v >= 0xAC00 && v <= 0xD7A3) ||
            (v >= 0xF900 && v <= 0xFAFF) ||
            (v >= 0xFE10 && v <= 0xFE19) ||
            (v >= 0xFE30 && v <= 0xFE6F) ||
            (v >= 0xFF00 && v <= 0xFF60) ||
            (v >= 0xFFE0 && v <= 0xFFE6) ||
            (v >= 0x1F300 && v <= 0x1FAFF) ||
            (v >= 0x20000 && v <= 0x2FFFD) ||
            (v >= 0x30000 && v <= 0x3FFFD)))
        {
            return 2;
        }

        return 1;
    }

    public static string BuildSparkline(IReadOnlyList<double> values, int width, bool asciiOnly)
    {
        if (width <= 0) return string.Empty;
        if (values.Count == 0) return new string(asciiOnly ? '.' : '·', width);

        var sb = new StringBuilder(width);
        int start = Math.Max(0, values.Count - width);
        int pad = width - (values.Count - start);
        if (pad > 0) sb.Append(asciiOnly ? '.' : '·', pad);

        for (int i = start; i < values.Count; i++)
        {
            double v = Math.Clamp(values[i], 0.0, 100.0);
            int idx = (int)Math.Round(v / 100.0 * (SparkBlocks.Length - 1));
            sb.Append(asciiOnly ? (v >= 75 ? '#' : v >= 40 ? '=' : v >= 10 ? '-' : '.') : SparkBlocks[idx]);
        }
        return sb.ToString();
    }

    public static string BuildBar(double percent, int width, bool asciiOnly)
    {
        double clamped = Math.Clamp(percent, 0.0, 100.0);
        int filled = (int)Math.Round(clamped / 100.0 * width);
        return new string(asciiOnly ? '#' : '█', filled) + new string(asciiOnly ? '-' : '░', Math.Max(0, width - filled));
    }

    public static string FormatBytes(long? bytes)
    {
        if (!bytes.HasValue || bytes.Value < 0) return "n/a";
        return FormatBytes(bytes.Value);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "n/a";
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024.0:F2} GB";
    }

    private static string TruncatePlain(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
            return text ?? string.Empty;
        return maxLen > 3 ? text[..(maxLen - 3)] + "..." : text[..maxLen];
    }
}
