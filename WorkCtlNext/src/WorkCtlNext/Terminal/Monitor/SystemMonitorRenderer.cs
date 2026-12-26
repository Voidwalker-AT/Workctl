using System.Globalization;
using System.Text;
using WorkCtlNext.Providers;
using WorkCtlNext.ShellIntegration;

namespace WorkCtlNext.Terminal.Monitor;

/// <summary>
/// Builds Quiet Graphite / High Contrast ANSI frames for WorkCtl's interactive system monitor.
/// Inspired by btop/htop layout clarity with Unicode sparklines, crisp column alignment,
/// visually distinct ghost text (SGR 2 dim+italic), and narrow-width graceful degradation.
/// </summary>
public static class SystemMonitorRenderer
{
    private const string Reset = "\u001b[0m";
    private const string Bold = "\u001b[1m";
    private const string Dim = "\u001b[2m";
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
        bool asciiOnly = false)
    {
        int w = Math.Max(40, width);
        int h = Math.Max(10, height);
        var lines = new List<string>(h);

        // Row 1: Title & View Tabs
        lines.Add(BuildHeaderBar(snapshot, state, w, lastRenderMs, highContrast));

        // Row 2: Live CPU & Memory Sparkline Telemetry Ribbon
        lines.Add(BuildSparklineRibbon(snapshot, w, asciiOnly));

        // Row 3: Search / Command / Confirm Context Bar
        lines.Add(BuildContextBar(snapshot, state, w, highContrast));

        // Reserve bottom 2 rows for Status + Keybind Footer (and optional Details drawer)
        int detailsHeight = (state.ActiveTab == MonitorViewTab.Processes && state.DetailsOpen && h >= 16) ? 4 : 0;
        int bodyHeight = Math.Max(3, h - 5 - detailsHeight);

        switch (state.ActiveTab)
        {
            case MonitorViewTab.Processes:
                RenderProcessesBody(lines, snapshot, state, w, bodyHeight, asciiOnly);
                break;
            case MonitorViewTab.System:
                RenderSystemBody(lines, snapshot, w, bodyHeight, asciiOnly);
                break;
            case MonitorViewTab.Ports:
                RenderPortsBody(lines, snapshot, state, w, bodyHeight);
                break;
            case MonitorViewTab.Services:
                RenderServicesBody(lines, snapshot, state, w, bodyHeight);
                break;
            case MonitorViewTab.Hardware:
                RenderHardwareBody(lines, snapshot, w, bodyHeight);
                break;
        }

        while (lines.Count < 3 + bodyHeight)
            lines.Add(string.Empty);

        if (detailsHeight > 0)
            RenderProcessDetailsDrawer(lines, state, w, detailsHeight);

        // Footer Row 1: Status / Command Result
        string statusColor = state.InputMode == MonitorInputMode.ConfirmTerminate ? Red : Muted;
        lines.Add($"{statusColor}{TruncatePlain(state.StatusBanner, w)}{Reset}");

        // Footer Row 2: Keybind Bar
        lines.Add($"{HeaderBg} [↑↓/jk]Nav [/]Search [s]Sort [t]Tree [Enter/d]Details [k]Stop [:]Cmd [1-5/Tab]Views [q]Quit {Reset}");

        return lines;
    }

    private static string BuildHeaderBar(
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        double lastRenderMs,
        bool highContrast)
    {
        string Tab(MonitorViewTab t, string label) =>
            state.ActiveTab == t
                ? $"{Bold}{Accent}[{(int)t}:{label}]{Reset}{HeaderBg}"
                : $"{Muted} {(int)t}:{label} {Reset}{HeaderBg}";

        string tabs = $"{Tab(MonitorViewTab.Processes, "Proc")}{Tab(MonitorViewTab.System, "Sys")}{Tab(MonitorViewTab.Ports, "Ports")}{Tab(MonitorViewTab.Services, "Svc")}{Tab(MonitorViewTab.Hardware, "Hw")}";
        string provTag = snapshot.IsControlledFixture ? "FIXTURE" : "LIVE";
        string right = $"{provTag} gen:{snapshot.Generation} {lastRenderMs:F1}ms";
        string prefix = highContrast ? $"{Bold} WORKCTL MONITOR " : $"{HeaderBg}{Bold} WORKCTL MONITOR {Reset}{HeaderBg}";
        return $"{prefix}{tabs}  {Dim}{right}{Reset}";
    }

    private static string BuildSparklineRibbon(MonitorSnapshot snapshot, int width, bool asciiOnly)
    {
        string cpuVal = snapshot.CpuTotalPercent.HasValue
            ? $"{snapshot.CpuTotalPercent.Value,5:F1}%"
            : "  n/a ";
        string memVal = snapshot.MemoryTotalBytes > 0
            ? $"{snapshot.MemoryUsedPercent,4:F0}% ({FormatBytes(snapshot.MemoryUsedBytes)}/{FormatBytes(snapshot.MemoryTotalBytes)})"
            : "n/a";

        int graphLen = width >= 100 ? 16 : (width >= 72 ? 10 : 0);
        string cpuGraph = graphLen > 0 ? " " + BuildSparkline(snapshot.CpuHistory, graphLen, asciiOnly) : string.Empty;
        string memGraph = graphLen > 0 ? " " + BuildSparkline(snapshot.MemoryHistory, graphLen, asciiOnly) : string.Empty;

        string cpuColor = snapshot.CpuTotalPercent is >= 80 ? Red : (snapshot.CpuTotalPercent is >= 50 ? Amber : Green);
        string memColor = snapshot.MemoryUsedPercent >= 85 ? Red : (snapshot.MemoryUsedPercent >= 65 ? Amber : Green);

        return $" {Bold}CPU{Reset} {cpuColor}{cpuVal}{cpuGraph}{Reset}  |  {Bold}MEM{Reset} {memColor}{memVal}{memGraph}{Reset}  |  {Bold}PROCS{Reset} {snapshot.TotalProcessCount}";
    }

    private static string BuildContextBar(MonitorSnapshot snapshot, MonitorStateController state, int width, bool highContrast)
    {
        if (state.InputMode == MonitorInputMode.Search)
        {
            return $" {Accent}/{Reset} {Bold}{state.SearchQuery}{Reset}_  {Muted}({state.VisibleProcesses.Count} matches; Enter keep, Esc clear){Reset}";
        }

        if (state.InputMode == MonitorInputMode.Command)
        {
            string ghostVt = PowerShellIntegrationScripts.ResolveInlinePredictionVt(highContrast: highContrast);
            string ghost = string.IsNullOrEmpty(state.CommandGhostSuffix)
                ? string.Empty
                : $"{ghostVt}{state.CommandGhostSuffix}{Reset}";
            string hint = state.CommandSuggestions.Count > 0
                ? $"  {Muted}[Tab: {string.Join(", ", state.CommandSuggestions.Take(3))}]{Reset}"
                : string.Empty;
            return $" {Amber}:{Reset} {state.CommandBuffer}{ghost}{hint}";
        }

        if (state.InputMode == MonitorInputMode.ConfirmTerminate && state.PendingActionBinding is { } b)
        {
            return $" {Red}{Bold}CONFIRM {(state.PendingActionForce ? "KILL" : "STOP")}:{Reset} PID {b.Pid} ({b.ExpectedName}) [y=confirm / any key=cancel]";
        }

        string filterTag = string.IsNullOrWhiteSpace(state.SearchQuery) ? "none" : $"'{state.SearchQuery}'";
        string modeTag = state.TreeMode ? "TREE" : "FLAT";
        string sortArrow = state.SortDescending ? "v" : "^";
        return $" {Muted}View:{state.ActiveTab}  Mode:{modeTag}  Sort:{state.SortField}({sortArrow})  Filter:{filterTag}  Power:{snapshot.PowerMode?.EffectivePowerMode ?? "n/a"}{Reset}";
    }

    private static void RenderProcessesBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int bodyHeight,
        bool asciiOnly)
    {
        bool wide = width >= 88;
        string header = wide
            ? $" {"PID",7}  {"CPU%",6}  {"MEM",9}  {"THR",4}  {"ACCESS",6}  {"NAME / TREE"}"
            : $" {"PID",6} {"CPU%",5} {"MEM",7} {"NAME"}";
        lines.Add($"{Bold}{Muted}{header}{Reset}");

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
            bool selected = i == state.SelectedIndex;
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
                displayName = $"{indent}{marker}{p.Name}";
            }
            else
            {
                p = state.VisibleProcesses[i];
                displayName = p.Name;
            }

            string cpuStr = p.CpuPercent.HasValue ? $"{p.CpuPercent.Value,5:F1}%" : "   n/a";
            string memStr = p.WorkingSetBytes.HasValue ? FormatBytes(p.WorkingSetBytes.Value) : "n/a";
            string accStr = string.Equals(p.AccessState, "OK", StringComparison.OrdinalIgnoreCase) ? "OK" : "RESTR";

            string rowText = wide
                ? $" {p.Pid,7}  {cpuStr,6}  {memStr,9}  {p.ThreadCount,4}  {accStr,6}  {displayName}"
                : $" {p.Pid,6} {cpuStr,5} {memStr,7} {displayName}";

            lines.Add(selected ? $"{SelectedBg}{rowText}{Reset}" : rowText);
        }
    }

    private static void RenderSystemBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        int width,
        int bodyHeight,
        bool asciiOnly)
    {
        lines.Add($" {Bold}{Accent}CPU & Memory Utilization{Reset}");
        int barW = Math.Clamp(width - 30, 10, 40);
        double cpu = snapshot.CpuTotalPercent ?? 0;
        lines.Add($"  CPU Total : [{BuildBar(cpu, barW, asciiOnly)}] {(snapshot.CpuTotalPercent.HasValue ? $"{cpu:F1}%" : "sampling...")}");
        lines.Add($"  RAM Used  : [{BuildBar(snapshot.MemoryUsedPercent, barW, asciiOnly)}] {snapshot.MemoryUsedPercent:F1}% ({FormatBytes(snapshot.MemoryUsedBytes)} / {FormatBytes(snapshot.MemoryTotalBytes)})");
        lines.Add(string.Empty);
        lines.Add($" {Bold}{Accent}Storage Volumes ({snapshot.Disks.Count}){Reset}");
        foreach (var d in snapshot.Disks.Take(Math.Max(1, bodyHeight - 5)))
        {
            string usedPct = d.UsedPercent.HasValue ? $"{d.UsedPercent.Value,5:F1}%" : "  n/a ";
            string avail = d.AvailableBytes.HasValue ? FormatBytes(d.AvailableBytes.Value) : "n/a";
            string total = d.TotalBytes.HasValue ? FormatBytes(d.TotalBytes.Value) : "n/a";
            lines.Add($"  {d.VolumeName,-6} {d.FileSystem ?? "n/a",-6} {usedPct}  Free: {avail,9} / {total,9}  ({d.Label ?? d.DriveType})");
        }
    }

    private static void RenderPortsBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int bodyHeight)
    {
        lines.Add($"{Bold}{Muted} {"PROTO",5}  {"PORT",6}  {"STATE",11}  {"PID",7}  {"ADDRESS",-20}  {"PROCESS"}{Reset}");
        int dataRows = Math.Max(1, bodyHeight - 1);
        if (snapshot.Ports.Count == 0)
        {
            lines.Add($" {Muted}(No listening ports sampled yet){Reset}");
            return;
        }

        int start = Math.Max(0, state.PortSelectedIndex - dataRows / 2);
        int end = Math.Min(snapshot.Ports.Count, start + dataRows);
        for (int i = start; i < end; i++)
        {
            var p = snapshot.Ports[i];
            bool sel = i == state.PortSelectedIndex;
            string row = $" {p.Protocol,5}  {p.LocalPort,6}  {p.State ?? "n/a",11}  {p.OwningPid,7}  {TruncatePlain(p.LocalAddress, 20),-20}  {p.ProcessName ?? "n/a"}";
            lines.Add(sel ? $"{SelectedBg}{row}{Reset}" : row);
        }
    }

    private static void RenderServicesBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        MonitorStateController state,
        int width,
        int bodyHeight)
    {
        lines.Add($"{Bold}{Muted} {"STATE",10}  {"PID",7}  {"START",10}  {"SERVICE NAME",-26}  {"DISPLAY NAME"}  {Amber}[READ-ONLY]{Reset}");
        int dataRows = Math.Max(1, bodyHeight - 1);
        if (snapshot.Services.Count == 0)
        {
            lines.Add($" {Muted}(Loading Windows services inventory...){Reset}");
            return;
        }

        int start = Math.Max(0, state.ServiceSelectedIndex - dataRows / 2);
        int end = Math.Min(snapshot.Services.Count, start + dataRows);
        for (int i = start; i < end; i++)
        {
            var s = snapshot.Services[i];
            bool sel = i == state.ServiceSelectedIndex;
            string pidStr = s.ProcessId.HasValue && s.ProcessId.Value > 0 ? s.ProcessId.Value.ToString(CultureInfo.InvariantCulture) : "-";
            string row = $" {TruncatePlain(s.CurrentState, 10),10}  {pidStr,7}  {TruncatePlain(s.StartType ?? "-", 10),10}  {TruncatePlain(s.ServiceName, 26),-26}  {s.DisplayName}";
            lines.Add(sel ? $"{SelectedBg}{row}{Reset}" : row);
        }
    }

    private static void RenderHardwareBody(
        List<string> lines,
        MonitorSnapshot snapshot,
        int width,
        int bodyHeight)
    {
        lines.Add($" {Bold}{Accent}Power Mode (Read-Only){Reset}");
        if (snapshot.PowerMode is { } pm)
            lines.Add($"  Supply: {pm.SupplyState}  Effective: {pm.EffectivePowerMode ?? "n/a"}  AC: {pm.ConfiguredAcModeKey ?? "n/a"}  DC: {pm.ConfiguredDcModeKey ?? "n/a"}");
        else
            lines.Add($"  {Muted}Power mode snapshot pending...{Reset}");

        lines.Add($" {Bold}{Accent}GPU Adapters (WDDM Read-Only, Zero dGPU Wake){Reset}");
        if (snapshot.Gpu is { Adapters.Count: > 0 } gpu)
        {
            foreach (var a in gpu.Adapters.Take(3))
                lines.Add($"  {a.Description} ({a.AdapterType}) VRAM: {FormatBytes(a.DedicatedVideoMemoryBytes)} Driver: {a.DriverVersion ?? "n/a"}");
        }
        else
        {
            lines.Add($"  {Muted}No GPU adapters observed yet.{Reset}");
        }

        lines.Add($" {Bold}{Accent}Thermal & Fan Telemetry (Honest Provenance){Reset}");
        if (snapshot.Thermal is { } th)
            lines.Add($"  Thermal Sensors: {th.SensorCount}  CPU Package Temp: {th.CpuPackageTempAvailability}  OmenMon: {th.OmenMonStatus}");
        if (snapshot.Fan is { } fan)
            lines.Add($"  Fan Status: {fan.CapabilityStatus}  Live Readable Fans: {fan.LiveReadableFanCount}/{fan.FanCount}  HPOmenCap: {(fan.HpOmenCapRunning ? "Running" : "Stopped")}");
        else
            lines.Add($"  {Muted}Fan telemetry status pending...{Reset}");
    }

    private static void RenderProcessDetailsDrawer(List<string> lines, MonitorStateController state, int width, int detailsHeight)
    {
        var sel = state.GetSelectedProcess();
        var det = state.InspectedProcess;
        lines.Add($"{HeaderBg} PROCESS DETAILS {(sel is not null ? $"PID {sel.Pid} ({sel.Name})" : "(none)")} {Reset}");
        if (sel is null)
        {
            lines.Add($" {Muted}No process selected.{Reset}");
        }
        else
        {
            string startStr = sel.StartTimeUtc.HasValue ? sel.StartTimeUtc.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) : "unavailable";
            string exe = det?.ExecutablePath ?? sel.ExecutableName ?? "access_denied / unavailable";
            string parentInfo = det is not null ? $"{det.ParentName ?? "n/a"} (PPID {det.ParentPid?.ToString() ?? "-"}, Children: {det.ChildCount})" : $"PPID {sel.ParentPid?.ToString() ?? "-"}";
            string prot = det is not null && det.IsProtectedSystemProcess ? $"{Red}PROTECTED{Reset}" : $"{Green}Standard{Reset}";
            lines.Add($"  Identity: PID={sel.Pid}  Created={startStr}  Ticks={sel.CreationTimeUtcTicks?.ToString() ?? "n/a"}  Policy={prot}");
            lines.Add($"  Parent  : {parentInfo}  Threads={sel.ThreadCount}  WS={FormatBytes(sel.WorkingSetBytes ?? 0)}  Priv={FormatBytes(sel.PrivateMemoryBytes ?? 0)}");
            lines.Add($"  Path    : {TruncatePlain(exe, Math.Max(20, width - 12))}");
        }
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
