using WorkCtlNext.Core;
using System.Diagnostics;

namespace WorkCtlNext.Providers;

public sealed partial class WindowsTelemetryProvider
{
    public const string CpuNormalizationPercentOfTotalMachine = "percent_of_total_machine_cpu";

    private readonly object _hintCacheLock = new();
    private DateTimeOffset _pidHintsAtUtc = DateTimeOffset.MinValue;
    private IReadOnlyList<(int Pid, string Name)> _pidHints = [];
    private DateTimeOffset _portHintsAtUtc = DateTimeOffset.MinValue;
    private IReadOnlyList<(int Port, string Protocol, string? ProcessName)> _portHints = [];

    public SystemObservationEnvelope<ProcessObservationResult> GetSafeProcessList(
        int limit = 50,
        ProcessSortField sort = ProcessSortField.Memory,
        string? filter = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int clamped = Math.Clamp(limit, 1, 500);
        ProcessListSnapshot snap = GetProcesses(limit: clamped, sort: sort, filter: filter, resolveOwners: false);

        int accessDenied = 0;
        var list = new List<SafeProcessEntry>(snap.TopProcesses.Count);
        foreach (ProcessEntrySnapshot p in snap.TopProcesses)
        {
            string? exeName = string.IsNullOrWhiteSpace(p.ExecutablePath) ? null : Path.GetFileName(p.ExecutablePath);
            string access = string.IsNullOrWhiteSpace(p.ExecutablePath) ? SystemObservationProvenance.AccessDenied : "OK";
            if (access == SystemObservationProvenance.AccessDenied) accessDenied++;
            DateTimeOffset? startUtc = p.CreationTimeUtcTicks > 0 ? new DateTimeOffset(p.CreationTimeUtcTicks, TimeSpan.Zero) : null;

            list.Add(new SafeProcessEntry(
                p.Pid, p.ParentPid, p.Name, startUtc, exeName,
                p.WorkingSetBytes, p.PrivateMemoryBytes,
                CpuPercent: null, TotalCpuMs: null, p.ThreadCount, access));
        }

        var degraded = accessDenied > 0 ? new List<string> { $"protected_process_metadata_restricted:{accessDenied}" } : new List<string>();
        var data = new ProcessObservationResult(snap.TotalProcessCount, list.Count, accessDenied, CpuNormalizationPercentOfTotalMachine, null, false, list);

        return new SystemObservationEnvelope<ProcessObservationResult>(
            "1.0", "proc.list", now, "WindowsTelemetryProvider",
            accessDenied > 0 ? SystemObservationProvenance.Partial : SystemObservationProvenance.LiveProvider,
            "AVAILABLE", "standard_user", degraded, data);
    }

    public async Task<SystemObservationEnvelope<ProcessObservationResult>> GetSafeProcessTopAsync(
        int limit = 20,
        int intervalMs = 250,
        CancellationToken cancellationToken = default)
    {
        int clampedLimit = Math.Clamp(limit, 1, 200);
        int clampedInterval = Math.Clamp(intervalMs, 100, 2000);
        int logicalProcs = Math.Max(1, Environment.ProcessorCount);

        var t0 = DateTimeOffset.UtcNow;
        var sample1 = CaptureCpuSampleMap();
        await Task.Delay(clampedInterval, cancellationToken).ConfigureAwait(false);
        var t1 = DateTimeOffset.UtcNow;
        double wallMs = Math.Max(1.0, (t1 - t0).TotalMilliseconds);

        Dictionary<int, Win32ProcessInterop.ToolhelpEntry> toolhelp = Win32ProcessInterop.CaptureToolhelpMap();
        Process[] procs = Process.GetProcesses();
        var entries = new List<SafeProcessEntry>(procs.Length);
        int accessDenied = 0;

        try
        {
            foreach (Process p in procs)
            {
                try
                {
                    int pid = p.Id;
                    string name = p.ProcessName;
                    long ws = p.WorkingSet64;
                    long priv = p.PrivateMemorySize64;
                    double? totalCpuMs = null;
                    double? cpuPct = null;
                    string access = "OK";
                    DateTimeOffset? startUtc = null;
                    string? exeName = null;

                    try
                    {
                        TimeSpan cpu2 = p.TotalProcessorTime;
                        totalCpuMs = Math.Round(cpu2.TotalMilliseconds, 1);
                        if (sample1.TryGetValue(pid, out TimeSpan cpu1))
                        {
                            double deltaMs = (cpu2 - cpu1).TotalMilliseconds;
                            if (deltaMs >= 0)
                                cpuPct = Math.Round(Math.Clamp(deltaMs / (wallMs * logicalProcs) * 100.0, 0.0, 100.0), 2);
                        }
                    }
                    catch
                    {
                        access = SystemObservationProvenance.AccessDenied;
                        accessDenied++;
                    }

                    try { startUtc = p.StartTime.ToUniversalTime(); } catch { }
                    try { exeName = Path.GetFileName(p.MainModule?.FileName); } catch { }

                    int? ppid = null;
                    int threads = 0;
                    if (toolhelp.TryGetValue(pid, out var th))
                    {
                        ppid = unchecked((int)th.ParentPid);
                        threads = unchecked((int)th.Threads);
                    }

                    entries.Add(new SafeProcessEntry(pid, ppid, name, startUtc, exeName, ws, priv, cpuPct, totalCpuMs, threads, access));
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        finally
        {
            foreach (Process p in procs) { try { p.Dispose(); } catch { } }
        }

        var ordered = entries
            .OrderByDescending(e => e.CpuPercent ?? -1.0)
            .ThenByDescending(e => e.WorkingSetBytes)
            .Take(clampedLimit)
            .ToList();

        var degraded = accessDenied > 0 ? new List<string> { $"cpu_access_denied:{accessDenied}" } : new List<string>();
        var data = new ProcessObservationResult(entries.Count, ordered.Count, accessDenied, CpuNormalizationPercentOfTotalMachine, (int)Math.Round(wallMs), true, ordered);

        return new SystemObservationEnvelope<ProcessObservationResult>(
            "1.0", "proc.top", t1, "WindowsTelemetryProvider",
            accessDenied > 0 ? SystemObservationProvenance.Partial : SystemObservationProvenance.LiveProvider,
            "AVAILABLE", "standard_user", degraded, data);
    }

    private static Dictionary<int, TimeSpan> CaptureCpuSampleMap()
    {
        var map = new Dictionary<int, TimeSpan>(384);
        foreach (Process p in Process.GetProcesses())
        {
            try { map[p.Id] = p.TotalProcessorTime; } catch { } finally { p.Dispose(); }
        }
        return map;
    }

    public SystemObservationEnvelope<SafeProcessInspectResult?> GetSafeProcessInspect(int pid)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (pid <= 0)
        {
            return new SystemObservationEnvelope<SafeProcessInspectResult?>(
                "1.0", "proc.inspect", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "INVALID_ARGUMENT", "standard_user",
                ["invalid_pid: must be > 0"], null);
        }

        ProcessDetailedInspection? detail = InspectProcess(pid);
        if (detail is null)
        {
            return new SystemObservationEnvelope<SafeProcessInspectResult?>(
                "1.0", "proc.inspect", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "NOT_FOUND", "standard_user",
                [$"process_not_found:{pid}"], null);
        }

        var p = detail.Process;
        DateTimeOffset? startUtc = p.CreationTimeUtcTicks > 0 ? new DateTimeOffset(p.CreationTimeUtcTicks, TimeSpan.Zero) : null;
        string access = string.IsNullOrWhiteSpace(p.ExecutablePath) ? SystemObservationProvenance.AccessDenied : "OK";
        var degraded = access == SystemObservationProvenance.AccessDenied ? new List<string> { "executable_metadata_access_denied" } : new List<string>();

        var result = new SafeProcessInspectResult(
            p.Pid, p.ParentPid, p.Name, startUtc, p.ExecutablePath,
            p.WorkingSetBytes, p.PrivateMemoryBytes, null, p.ThreadCount,
            detail.IsProtected, detail.VerifiedParentName, detail.VerifiedChildren.Count, access,
            "Command lines and environment variables are intentionally omitted by default to protect credentials.");

        return new SystemObservationEnvelope<SafeProcessInspectResult?>(
            "1.0", "proc.inspect", now, "WindowsTelemetryProvider",
            degraded.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            "AVAILABLE", "standard_user", degraded, result);
    }

    public SystemObservationEnvelope<ProcessTreeObservationResult> GetSafeProcessTree(int limit = 200)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ProcessListSnapshot snap = GetProcesses(limit: 1000, sort: ProcessSortField.Pid, resolveOwners: false);
        IReadOnlyList<ProcessTreeRow> rows = BuildProcessTree(snap.TopProcesses);
        var byPid = snap.TopProcesses.ToDictionary(p => p.Pid);

        int roots = 0;
        int unverified = 0;
        var nodes = new List<SafeProcessTreeNode>(Math.Min(limit, rows.Count));

        foreach (ProcessTreeRow r in rows.Take(Math.Clamp(limit, 1, 1000)))
        {
            bool parentVerified = r.Depth > 0;
            string? note = null;
            if (r.Depth == 0)
            {
                roots++;
                if (r.Process.ParentPid > 0)
                {
                    if (!byPid.ContainsKey(r.Process.ParentPid)) { unverified++; note = "parent_exited_or_not_found"; }
                    else if (!IsCausallyValidParent(byPid[r.Process.ParentPid], r.Process)) { unverified++; note = "parent_pid_reused_or_unverified"; }
                }
            }
            nodes.Add(new SafeProcessTreeNode(r.Process.Pid, r.Process.ParentPid, r.Process.Name, r.Depth, parentVerified, note, r.Process.WorkingSetBytes, r.Process.ThreadCount));
        }

        return new SystemObservationEnvelope<ProcessTreeObservationResult>(
            "1.0", "proc.tree", now, "WindowsTelemetryProvider",
            SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [],
            new ProcessTreeObservationResult(snap.TotalProcessCount, roots, unverified, nodes));
    }

    public SystemObservationEnvelope<PortListObservationResult> GetPortList(
        string? protocolFilter = null, string? stateFilter = null, int limit = 200)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        (var raw, var errors) = Win32SystemObservabilityInterop.EnumeratePortEndpoints();
        var procNames = BuildPidNameMap();

        IEnumerable<Win32SystemObservabilityInterop.RawPortEndpoint> query = raw;
        if (!string.IsNullOrWhiteSpace(protocolFilter))
            query = query.Where(e => string.Equals(e.Protocol, protocolFilter.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(stateFilter))
            query = query.Where(e => string.Equals(e.State, stateFilter.Trim(), StringComparison.OrdinalIgnoreCase));

        var allFiltered = query.OrderBy(e => e.LocalPort).ThenBy(e => e.Protocol, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.AddressFamily, StringComparer.OrdinalIgnoreCase).ToList();
        var mapped = allFiltered.Take(Math.Clamp(limit, 1, 1000)).Select(e => MapPortEndpoint(e, procNames, now)).ToList();

        return new SystemObservationEnvelope<PortListObservationResult>(
            "1.0", "port.list", now, "WindowsTelemetryProvider",
            errors.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            errors.Count == 0 ? "AVAILABLE" : "DEGRADED", "standard_user", errors,
            new PortListObservationResult(allFiltered.Count, mapped.Count, protocolFilter, stateFilter, mapped,
                "A wildcard binding (0.0.0.0 or ::) is not proof of public Internet exposure, and a local port is not proof of HTTP health."));
    }

    public SystemObservationEnvelope<PortWhoObservationResult> GetPortWho(int port)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (port < 1 || port > 65535)
        {
            return new SystemObservationEnvelope<PortWhoObservationResult>(
                "1.0", "port.who", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "INVALID_ARGUMENT", "standard_user",
                ["invalid_port: must be between 1 and 65535"],
                new PortWhoObservationResult(port, 0, [], "Invalid port range."));
        }

        (var raw, var errors) = Win32SystemObservabilityInterop.EnumeratePortEndpoints();
        var procNames = BuildPidNameMap();
        var matches = raw.Where(e => e.LocalPort == port)
            .OrderBy(e => e.Protocol, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.AddressFamily, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.OwningPid)
            .Select(e => MapPortEndpoint(e, procNames, now))
            .ToList();

        return new SystemObservationEnvelope<PortWhoObservationResult>(
            "1.0", "port.who", now, "WindowsTelemetryProvider",
            errors.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            errors.Count == 0 ? "AVAILABLE" : "DEGRADED", "standard_user", errors,
            new PortWhoObservationResult(port, matches.Count, matches,
                "Returns all matching IPv4/IPv6 TCP and UDP endpoints. System-wide listeners are not automatically project-owned services."));
    }

    public SystemObservationEnvelope<DiskListObservationResult> GetDiskList()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        StorageSnapshot snap = GetStorageSnapshot();
        var vols = snap.Volumes.Select(v => new DiskVolumeObservation(
            v.Name, string.IsNullOrWhiteSpace(v.Label) ? null : v.Label, v.DriveType,
            string.IsNullOrWhiteSpace(v.FileSystem) ? null : v.FileSystem, v.IsReady,
            v.IsReady ? v.TotalBytes : null, v.IsReady ? v.FreeBytes : null,
            v.IsReady ? v.UsedBytes : null, v.IsReady ? v.UsedPercent : null)).ToList();

        return new SystemObservationEnvelope<DiskListObservationResult>(
            "1.0", "disk.list", now, "WindowsTelemetryProvider",
            SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [],
            new DiskListObservationResult(vols.Count, vols.Count(v => v.IsReady), snap.TotalCapacityBytes, snap.TotalFreeBytes, vols));
    }

    public SystemObservationEnvelope<DiskUsageObservationResult> GetDiskUsage(string? requestedPath)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string target = string.IsNullOrWhiteSpace(requestedPath) ? Environment.CurrentDirectory : requestedPath.Trim();

        if (target.StartsWith(@"\\", StringComparison.Ordinal) || target.StartsWith("//", StringComparison.Ordinal))
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unsupported, "BLOCKED_NETWORK_PATH", "standard_user",
                ["network_path_not_traversed_by_default"],
                new DiskUsageObservationResult(target, null, null, "volume_usage", false, true, null, "UNC/network paths are not traversed by default in SC.1."));
        }

        string resolved;
        try { resolved = Path.GetFullPath(target); }
        catch (Exception ex)
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "INVALID_PATH", "standard_user",
                [$"invalid_path:{ex.Message}"],
                new DiskUsageObservationResult(target, null, null, "volume_usage", false, false, null, "Path could not be resolved."));
        }

        bool exists = File.Exists(resolved) || Directory.Exists(resolved);
        bool isReparse = false;
        if (exists)
        {
            try { isReparse = (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0; } catch { }
        }

        string? root = Path.GetPathRoot(resolved);
        if (!exists || string.IsNullOrWhiteSpace(root))
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "PATH_NOT_FOUND", "standard_user",
                [$"path_not_found:{resolved}"],
                new DiskUsageObservationResult(target, resolved, root, "volume_usage", isReparse, false, null, "Target path does not exist or is inaccessible."));
        }

        try
        {
            var di = new DriveInfo(root);
            if (!di.IsReady)
            {
                return new SystemObservationEnvelope<DiskUsageObservationResult>(
                    "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                    SystemObservationProvenance.Unavailable, "VOLUME_NOT_READY", "standard_user",
                    [$"volume_not_ready:{di.Name}"],
                    new DiskUsageObservationResult(target, resolved, di.Name, "volume_usage", isReparse, di.DriveType == DriveType.Network, null, "Containing volume is not ready."));
            }

            long total = di.TotalSize;
            long avail = di.AvailableFreeSpace;
            long used = Math.Max(0, total - avail);
            double pct = total > 0 ? Math.Round((double)used / total * 100.0, 1) : 0.0;
            var vol = new DiskVolumeObservation(di.Name, string.IsNullOrWhiteSpace(di.VolumeLabel) ? null : di.VolumeLabel, di.DriveType.ToString(), di.DriveFormat, true, total, avail, used, pct);

            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.LiveProvider, "AVAILABLE", "standard_user", [],
                new DiskUsageObservationResult(target, resolved, di.Name, "volume_usage", isReparse, di.DriveType == DriveType.Network, vol,
                    "Reports containing volume usage (not a recursive directory-size scan; logical file size vs allocated disk space differs)."));
        }
        catch (UnauthorizedAccessException)
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.AccessDenied, "ACCESS_DENIED", "standard_user",
                ["volume_access_denied"],
                new DiskUsageObservationResult(target, resolved, root, "volume_usage", isReparse, false, null, "Access denied reading volume information."));
        }
    }

    public IReadOnlyList<(int Pid, string Name)> GetCachedPidHints(int maxCount = 25)
    {
        lock (_hintCacheLock)
        {
            if ((DateTimeOffset.UtcNow - _pidHintsAtUtc) > TimeSpan.FromSeconds(5) || _pidHints.Count == 0)
            {
                var snap = GetProcesses(limit: Math.Clamp(maxCount, 1, 50), sort: ProcessSortField.Memory, resolveOwners: false);
                _pidHints = snap.TopProcesses.Select(p => (p.Pid, p.Name)).ToList();
                _pidHintsAtUtc = DateTimeOffset.UtcNow;
            }
            return _pidHints;
        }
    }

    public IReadOnlyList<(int Port, string Protocol, string? ProcessName)> GetCachedPortHints(int maxCount = 25)
    {
        lock (_hintCacheLock)
        {
            if ((DateTimeOffset.UtcNow - _portHintsAtUtc) > TimeSpan.FromSeconds(5) || _portHints.Count == 0)
            {
                (var raw, _) = Win32SystemObservabilityInterop.EnumeratePortEndpoints();
                var names = BuildPidNameMap();
                _portHints = raw.Where(e => e.State is "LISTEN" or "BOUND")
                    .GroupBy(e => (e.LocalPort, e.Protocol))
                    .OrderBy(g => g.Key.LocalPort)
                    .Take(Math.Clamp(maxCount, 1, 50))
                    .Select(g => { var f = g.First(); names.TryGetValue(f.OwningPid, out string? n); return (f.LocalPort, f.Protocol, n); })
                    .ToList();
                _portHintsAtUtc = DateTimeOffset.UtcNow;
            }
            return _portHints;
        }
    }

    private static Dictionary<int, string> BuildPidNameMap()
    {
        var map = new Dictionary<int, string>(384);
        foreach (Process p in Process.GetProcesses())
        {
            try { map[p.Id] = p.ProcessName; } catch { } finally { p.Dispose(); }
        }
        return map;
    }

    private static PortEndpointObservation MapPortEndpoint(
        Win32SystemObservabilityInterop.RawPortEndpoint e, Dictionary<int, string> procNames, DateTimeOffset observedAtUtc)
    {
        string? pName = null;
        string pAccess = "OK";
        if (e.OwningPid == 0) pName = "System Idle Process";
        else if (e.OwningPid == 4) pName = "System";
        else if (procNames.TryGetValue(e.OwningPid, out string? found)) pName = found;
        else pAccess = "EXITED_OR_ACCESS_DENIED";

        return new PortEndpointObservation(e.Protocol, e.AddressFamily, e.LocalAddress, e.LocalPort,
            e.RemoteAddress, e.RemotePort, e.State, e.BindingScope, e.OwningPid, pName, pAccess, observedAtUtc);
    }
}
