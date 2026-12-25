using WorkCtlNext.Core;
using System.Diagnostics;

namespace WorkCtlNext.Providers;

public sealed partial class WindowsTelemetryProvider
{
    public const string CpuNormalizationPercentOfTotalMachine = "percent_of_total_machine_cpu";

    private sealed record PidHintCache(long CapturedTimestamp, IReadOnlyList<(int Pid, string Name)> Items);
    private sealed record PortHintCache(long CapturedTimestamp, IReadOnlyList<(int Port, string Protocol, string? ProcessName)> Items);

    private volatile PidHintCache _pidHintCache = new(0, []);
    private volatile PortHintCache _portHintCache = new(0, []);
    private int _pidRefreshInFlight;
    private int _portRefreshInFlight;
    private static readonly TimeSpan HintCacheTtl = TimeSpan.FromSeconds(5);

    private static string CurrentPrivilege() => Win32SystemObservabilityInterop.QueryActualExecutionPrivilege();

    public SystemObservationEnvelope<ProcessObservationResult> GetSafeProcessList(
        int limit = 50,
        ProcessSortField sort = ProcessSortField.Memory,
        string? filter = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        int clamped = Math.Clamp(limit, 1, 500);

        IReadOnlyList<Win32SystemObservabilityInterop.NativeProcessRecord> inventory =
            Win32SystemObservabilityInterop.CaptureFastProcessInventory();

        IEnumerable<Win32SystemObservabilityInterop.NativeProcessRecord> query = inventory;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            string f = filter.Trim();
            query = query.Where(p =>
                p.Name.Contains(f, StringComparison.OrdinalIgnoreCase) ||
                (p.ExecutableName is not null && p.ExecutableName.Contains(f, StringComparison.OrdinalIgnoreCase)) ||
                p.Pid.ToString().Equals(f, StringComparison.Ordinal));
        }

        IOrderedEnumerable<Win32SystemObservabilityInterop.NativeProcessRecord> ordered = sort switch
        {
            ProcessSortField.Pid => query.OrderBy(p => p.Pid),
            ProcessSortField.Name => query.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Pid),
            _ => query.OrderByDescending(p => p.WorkingSetBytes).ThenBy(p => p.Pid)
        };

        int accessDenied = 0;
        var list = new List<SafeProcessEntry>(clamped);
        foreach (var p in ordered.Take(clamped))
        {
            string access = p.AccessDenied ? SystemObservationProvenance.AccessDenied : "OK";
            if (p.AccessDenied) accessDenied++;
            DateTimeOffset? startUtc = p.CreationTimeUtcTicks > 0 ? new DateTimeOffset(p.CreationTimeUtcTicks, TimeSpan.Zero) : null;
            double? totalCpuMs = p.HasProcessTimes ? Math.Round(p.TotalCpu100Ns / 10_000.0, 1) : null;

            list.Add(new SafeProcessEntry(
                p.Pid, p.ParentPid, p.Name, startUtc, p.ExecutableName,
                p.HasMemoryInfo ? p.WorkingSetBytes : null,
                p.HasMemoryInfo ? p.PrivateMemoryBytes : null,
                CpuPercent: null, TotalCpuMs: totalCpuMs, p.ThreadCount, access,
                CreationTimeUtcTicks: p.CreationTimeUtcTicks > 0 ? p.CreationTimeUtcTicks : null,
                HasMemoryInfo: p.HasMemoryInfo));
        }

        var degraded = accessDenied > 0 ? new List<string> { $"protected_process_metadata_restricted:{accessDenied}" } : new List<string>();
        var data = new ProcessObservationResult(inventory.Count, list.Count, accessDenied, CpuNormalizationPercentOfTotalMachine, null, false, list);

        return new SystemObservationEnvelope<ProcessObservationResult>(
            "1.0", "proc.list", now, "WindowsTelemetryProvider",
            accessDenied > 0 ? SystemObservationProvenance.Partial : SystemObservationProvenance.LiveProvider,
            "AVAILABLE", actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public async Task<SystemObservationEnvelope<ProcessObservationResult>> GetSafeProcessTopAsync(
        int limit = 20,
        int intervalMs = 250,
        CancellationToken cancellationToken = default)
    {
        int clampedLimit = Math.Clamp(limit, 1, 200);
        int clampedInterval = Math.Clamp(intervalMs, 100, 2000);
        int logicalProcs = Math.Max(1, Environment.ProcessorCount);
        string actualPriv = CurrentPrivilege();

        long overallT0 = Stopwatch.GetTimestamp();
        Dictionary<int, Win32SystemObservabilityInterop.NativeCpuIdentitySample> sample1 =
            Win32SystemObservabilityInterop.CaptureNativeCpuIdentitySamples();
        await Task.Delay(clampedInterval, cancellationToken).ConfigureAwait(false);
        Dictionary<int, Win32SystemObservabilityInterop.NativeCpuIdentitySample> sample2 =
            Win32SystemObservabilityInterop.CaptureNativeCpuIdentitySamples();
        long overallT1 = Stopwatch.GetTimestamp();
        DateTimeOffset observedAt = DateTimeOffset.UtcNow;
        double overallElapsedMs = Math.Max(1.0, (overallT1 - overallT0) * 1000.0 / Stopwatch.Frequency);

        IReadOnlyList<Win32SystemObservabilityInterop.NativeProcessRecord> inventory =
            Win32SystemObservabilityInterop.CaptureFastProcessInventory();

        var entries = new List<SafeProcessEntry>(inventory.Count);
        int accessDenied = 0;

        foreach (var p in inventory)
        {
            double? totalCpuMs = p.HasProcessTimes ? Math.Round(p.TotalCpu100Ns / 10_000.0, 1) : null;
            double? cpuPct = null;
            string access = p.AccessDenied ? SystemObservationProvenance.AccessDenied : "OK";
            if (p.AccessDenied) accessDenied++;

            if (sample1.TryGetValue(p.Pid, out var s1) &&
                sample2.TryGetValue(p.Pid, out var s2))
            {
                cpuPct = ComputeMatchedTopCpuPercent(
                    s1.CreationTimeUtcTicks, s2.CreationTimeUtcTicks, p.CreationTimeUtcTicks,
                    s1.TotalCpu100Ns, s2.TotalCpu100Ns,
                    s1.StopwatchTimestamp, s2.StopwatchTimestamp,
                    Stopwatch.Frequency, logicalProcs);
                if (cpuPct.HasValue)
                    totalCpuMs = Math.Round(s2.TotalCpu100Ns / 10_000.0, 1);
            }

            DateTimeOffset? startUtc = p.CreationTimeUtcTicks > 0 ? new DateTimeOffset(p.CreationTimeUtcTicks, TimeSpan.Zero) : null;
            entries.Add(new SafeProcessEntry(
                p.Pid, p.ParentPid, p.Name, startUtc, p.ExecutableName,
                p.HasMemoryInfo ? p.WorkingSetBytes : null,
                p.HasMemoryInfo ? p.PrivateMemoryBytes : null,
                cpuPct, totalCpuMs, p.ThreadCount, access,
                CreationTimeUtcTicks: p.CreationTimeUtcTicks > 0 ? p.CreationTimeUtcTicks : null,
                HasMemoryInfo: p.HasMemoryInfo));
        }

        var ordered = entries
            .OrderByDescending(e => e.CpuPercent ?? -1.0)
            .ThenByDescending(e => e.WorkingSetBytes ?? -1L)
            .Take(clampedLimit)
            .ToList();

        var degraded = accessDenied > 0 ? new List<string> { $"cpu_access_denied:{accessDenied}" } : new List<string>();
        var data = new ProcessObservationResult(entries.Count, ordered.Count, accessDenied, CpuNormalizationPercentOfTotalMachine, (int)Math.Round(overallElapsedMs), true, ordered);

        return new SystemObservationEnvelope<ProcessObservationResult>(
            "1.0", "proc.top", observedAt, "WindowsTelemetryProvider",
            accessDenied > 0 ? SystemObservationProvenance.Partial : SystemObservationProvenance.LiveProvider,
            "AVAILABLE", actualPriv, degraded, data,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<SafeProcessInspectResult?> GetSafeProcessInspect(int pid)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        if (pid <= 0)
        {
            return new SystemObservationEnvelope<SafeProcessInspectResult?>(
                "1.0", "proc.inspect", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "INVALID_ARGUMENT", actualPriv,
                ["invalid_pid: must be > 0"], null,
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        ProcessDetailedInspection? detail = InspectProcess(pid);
        if (detail is null)
        {
            return new SystemObservationEnvelope<SafeProcessInspectResult?>(
                "1.0", "proc.inspect", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "NOT_FOUND", actualPriv,
                [$"process_not_found:{pid}"], null,
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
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
            "AVAILABLE", actualPriv, degraded, result,
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<ProcessTreeObservationResult> GetSafeProcessTree(int limit = 200)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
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
            SystemObservationProvenance.LiveProvider, "AVAILABLE", actualPriv, [],
            new ProcessTreeObservationResult(snap.TotalProcessCount, roots, unverified, nodes),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<PortListObservationResult> GetPortList(
        string? protocolFilter = null, string? stateFilter = null, int limit = 200)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        (var raw, var errors) = Win32SystemObservabilityInterop.EnumeratePortEndpoints();
        var procLookup = BuildPidIdentityMap();

        IEnumerable<Win32SystemObservabilityInterop.RawPortEndpoint> query = raw;
        if (!string.IsNullOrWhiteSpace(protocolFilter))
            query = query.Where(e => string.Equals(e.Protocol, protocolFilter.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(stateFilter))
            query = query.Where(e => string.Equals(e.State, stateFilter.Trim(), StringComparison.OrdinalIgnoreCase));

        var allFiltered = query.OrderBy(e => e.LocalPort).ThenBy(e => e.Protocol, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.AddressFamily, StringComparer.OrdinalIgnoreCase).ToList();
        var mapped = allFiltered.Take(Math.Clamp(limit, 1, 1000)).Select(e => MapPortEndpoint(e, procLookup, now)).ToList();

        return new SystemObservationEnvelope<PortListObservationResult>(
            "1.0", "port.list", now, "WindowsTelemetryProvider",
            errors.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            errors.Count == 0 ? "AVAILABLE" : "DEGRADED", actualPriv, errors,
            new PortListObservationResult(allFiltered.Count, mapped.Count, protocolFilter, stateFilter, mapped,
                "A wildcard binding (0.0.0.0 or ::) is not proof of public Internet exposure, and a local port is not proof of HTTP health."),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<PortWhoObservationResult> GetPortWho(int port)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        if (port < 1 || port > 65535)
        {
            return new SystemObservationEnvelope<PortWhoObservationResult>(
                "1.0", "port.who", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "INVALID_ARGUMENT", actualPriv,
                ["invalid_port: must be between 1 and 65535"],
                new PortWhoObservationResult(port, 0, [], "Invalid port range."),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        (var raw, var errors) = Win32SystemObservabilityInterop.EnumeratePortEndpoints();
        var procLookup = BuildPidIdentityMap();
        var matches = raw.Where(e => e.LocalPort == port)
            .OrderBy(e => e.Protocol, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.AddressFamily, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.OwningPid)
            .Select(e => MapPortEndpoint(e, procLookup, now))
            .ToList();

        return new SystemObservationEnvelope<PortWhoObservationResult>(
            "1.0", "port.who", now, "WindowsTelemetryProvider",
            errors.Count == 0 ? SystemObservationProvenance.LiveProvider : SystemObservationProvenance.Partial,
            errors.Count == 0 ? "AVAILABLE" : "DEGRADED", actualPriv, errors,
            new PortWhoObservationResult(port, matches.Count, matches,
                "Returns all matching IPv4/IPv6 TCP and UDP endpoints. System-wide listeners are not automatically project-owned services."),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<DiskListObservationResult> GetDiskList()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        StorageSnapshot snap = GetStorageSnapshot();
        var vols = snap.Volumes.Select(v => new DiskVolumeObservation(
            v.Name, string.IsNullOrWhiteSpace(v.Label) ? null : v.Label, v.DriveType,
            string.IsNullOrWhiteSpace(v.FileSystem) ? null : v.FileSystem, v.IsReady,
            v.IsReady ? v.TotalBytes : null, v.IsReady ? v.FreeBytes : null,
            v.IsReady ? v.UsedBytes : null, v.IsReady ? v.UsedPercent : null)).ToList();

        return new SystemObservationEnvelope<DiskListObservationResult>(
            "1.0", "disk.list", now, "WindowsTelemetryProvider",
            SystemObservationProvenance.LiveProvider, "AVAILABLE", actualPriv, [],
            new DiskListObservationResult(vols.Count, vols.Count(v => v.IsReady), snap.TotalCapacityBytes, snap.TotalFreeBytes, vols),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    public SystemObservationEnvelope<DiskUsageObservationResult> GetDiskUsage(string? requestedPath)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string actualPriv = CurrentPrivilege();
        string target = string.IsNullOrWhiteSpace(requestedPath) ? Environment.CurrentDirectory : requestedPath.Trim();

        if (target.StartsWith(@"\\", StringComparison.Ordinal) || target.StartsWith("//", StringComparison.Ordinal))
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unsupported, "BLOCKED_NETWORK_PATH", actualPriv,
                ["network_path_not_traversed_by_default"],
                new DiskUsageObservationResult(target, null, null, "volume_usage", false, true, null, "UNC/network paths are not traversed by default in SC.1."),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        string resolved;
        try { resolved = Path.GetFullPath(target); }
        catch (Exception ex)
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "INVALID_PATH", actualPriv,
                [$"invalid_path:{ex.Message}"],
                new DiskUsageObservationResult(target, null, null, "volume_usage", false, false, null, "Path could not be resolved."),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        string? lexicalRoot = Path.GetPathRoot(resolved);
        if (!string.IsNullOrWhiteSpace(lexicalRoot) &&
            Win32SystemObservabilityInterop.GetDriveTypeKind(lexicalRoot) == Win32SystemObservabilityInterop.DRIVE_REMOTE)
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unsupported, "BLOCKED_NETWORK_PATH", actualPriv,
                ["mapped_network_drive_not_traversed_by_default"],
                new DiskUsageObservationResult(target, resolved, lexicalRoot, "volume_usage", false, true, null, "Mapped network drives (DRIVE_REMOTE) are not traversed by default in SC.1.", lexicalRoot),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        bool exists = File.Exists(resolved) || Directory.Exists(resolved);
        bool isReparse = false;
        if (exists)
        {
            try { isReparse = (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0; } catch { }
        }

        if (!exists)
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "PATH_NOT_FOUND", actualPriv,
                [$"path_not_found:{resolved}"],
                new DiskUsageObservationResult(target, resolved, lexicalRoot, "volume_usage", isReparse, false, null, "Target path does not exist or is inaccessible.", lexicalRoot),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        if (!Win32SystemObservabilityInterop.TryGetVolumePathName(resolved, out string volumeMountRoot) ||
            string.IsNullOrWhiteSpace(volumeMountRoot))
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "VOLUME_UNRESOLVED", actualPriv,
                [$"volume_unresolved:{resolved}"],
                new DiskUsageObservationResult(target, resolved, null, "volume_usage", isReparse, false, null, "Containing volume could not be resolved."),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        uint driveKind = Win32SystemObservabilityInterop.GetDriveTypeKind(volumeMountRoot);
        if (driveKind == Win32SystemObservabilityInterop.DRIVE_REMOTE)
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unsupported, "BLOCKED_NETWORK_PATH", actualPriv,
                ["network_volume_not_traversed_by_default"],
                new DiskUsageObservationResult(target, resolved, volumeMountRoot, "volume_usage", isReparse, true, null, "Network volumes (DRIVE_REMOTE) are not traversed by default in SC.1.", volumeMountRoot),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        if (!Win32SystemObservabilityInterop.TryGetDiskFreeSpaceEx(volumeMountRoot, out ulong availCaller, out ulong totalBytesU, out ulong totalFreeU))
        {
            return new SystemObservationEnvelope<DiskUsageObservationResult>(
                "1.0", "disk.usage", now, "WindowsTelemetryProvider",
                SystemObservationProvenance.Unavailable, "VOLUME_NOT_READY", actualPriv,
                [$"volume_not_ready:{volumeMountRoot}"],
                new DiskUsageObservationResult(target, resolved, volumeMountRoot, "volume_usage", isReparse, false, null, "Containing volume is not ready or inaccessible.", volumeMountRoot),
                RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
        }

        long total = unchecked((long)Math.Min(totalBytesU, (ulong)long.MaxValue));
        long avail = unchecked((long)Math.Min(availCaller, (ulong)long.MaxValue));
        long totalFree = unchecked((long)Math.Min(totalFreeU, (ulong)long.MaxValue));
        long used = Math.Max(0, total - totalFree);
        double pct = total > 0 ? Math.Round((double)used / total * 100.0, 1) : 0.0;

        string? label = null;
        string? fs = null;
        string driveTypeStr = driveKind switch
        {
            Win32SystemObservabilityInterop.DRIVE_FIXED => "Fixed",
            Win32SystemObservabilityInterop.DRIVE_REMOVABLE => "Removable",
            Win32SystemObservabilityInterop.DRIVE_CDROM => "CDRom",
            Win32SystemObservabilityInterop.DRIVE_RAMDISK => "Ram",
            _ => "Unknown"
        };
        try
        {
            if (volumeMountRoot.Length <= 3 && volumeMountRoot.EndsWith(":\\", StringComparison.Ordinal))
            {
                var di = new DriveInfo(volumeMountRoot);
                if (di.IsReady)
                {
                    label = string.IsNullOrWhiteSpace(di.VolumeLabel) ? null : di.VolumeLabel;
                    fs = di.DriveFormat;
                    driveTypeStr = di.DriveType.ToString();
                }
            }
        }
        catch { }

        var vol = new DiskVolumeObservation(volumeMountRoot, label, driveTypeStr, fs, true, total, avail, used, pct, TotalFreeBytes: totalFree);
        return new SystemObservationEnvelope<DiskUsageObservationResult>(
            "1.0", "disk.usage", now, "WindowsTelemetryProvider",
            SystemObservationProvenance.LiveProvider, "AVAILABLE", actualPriv, [],
            new DiskUsageObservationResult(target, resolved, volumeMountRoot, "volume_usage", isReparse, false, vol,
                "Resolved via GetVolumePathNameW + GetDiskFreeSpaceExW; UsedBytes = TotalBytes - TotalFreeBytes (not quota-limited AvailableBytes). Volume-scoped, not a recursive directory scan.",
                VolumeMountRoot: volumeMountRoot,
                QuotaAccountingNote: "UsedBytes = TotalBytes - TotalFreeBytes (volume-wide, quota-independent); FreeBytes = AvailableBytes (caller-visible, user quota-limited); TotalFreeBytes = volume-wide free bytes (quota-independent)."),
            RequiredPrivilege: "standard_user", ActualExecutionPrivilege: actualPriv);
    }

    /// <summary>
    /// Strictly non-blocking PID hints for structured completion. Returns the latest cached snapshot immediately
    /// and coalesces at most one background refresh when the cache is stale.
    /// </summary>
    internal static double? ComputeMatchedTopCpuPercent(
        long sample1CreationTicks,
        long sample2CreationTicks,
        long inventoryCreationTicks,
        long sample1Cpu100Ns,
        long sample2Cpu100Ns,
        long sample1Timestamp,
        long sample2Timestamp,
        long stopwatchFrequency,
        int logicalProcs)
    {
        if (sample1CreationTicks <= 0 ||
            sample1CreationTicks != sample2CreationTicks ||
            inventoryCreationTicks != sample2CreationTicks)
            return null;

        long deltaTicks = sample2Cpu100Ns - sample1Cpu100Ns;
        double procElapsedMs = (sample2Timestamp - sample1Timestamp) * 1000.0 / Math.Max(1L, stopwatchFrequency);
        if (deltaTicks < 0 || procElapsedMs <= 0.5)
            return null;

        double deltaMs = deltaTicks / 10_000.0;
        return Math.Round(Math.Clamp(deltaMs / (procElapsedMs * Math.Max(1, logicalProcs)) * 100.0, 0.0, 100.0), 2);
    }

    private static bool IsCacheFresh(long capturedTimestamp)
    {
        if (capturedTimestamp <= 0) return false;
        double elapsedSec = (Stopwatch.GetTimestamp() - capturedTimestamp) / (double)Stopwatch.Frequency;
        return elapsedSec >= 0 && elapsedSec <= HintCacheTtl.TotalSeconds;
    }

    /// <summary>
    /// Strictly non-blocking PID hints for structured completion. Uses monotonic Stopwatch age accounting:
    /// abstains (returns empty) when cache is expired while coalescing a single background refresh (ENTRY-05).
    /// </summary>
    public IReadOnlyList<(int Pid, string Name)> GetCachedPidHints(int maxCount = 25)
    {
        var current = _pidHintCache;
        int clamped = Math.Clamp(maxCount, 1, 50);
        bool fresh = IsCacheFresh(current.CapturedTimestamp);
        if (!fresh || current.Items.Count == 0)
        {
            if (Interlocked.CompareExchange(ref _pidRefreshInFlight, 1, 0) == 0)
            {
                _ = Task.Run(() =>
                {
                    try { RefreshPidHintsSync(50); }
                    catch { }
                    finally { Volatile.Write(ref _pidRefreshInFlight, 0); }
                });
            }
            if (!fresh) return [];
        }
        return current.Items.Count <= clamped ? current.Items : current.Items.Take(clamped).ToList();
    }

    /// <summary>
    /// Strictly non-blocking Port hints for structured completion. Uses monotonic Stopwatch age accounting:
    /// abstains (returns empty) when cache is expired while coalescing a single background refresh (ENTRY-05).
    /// </summary>
    public IReadOnlyList<(int Port, string Protocol, string? ProcessName)> GetCachedPortHints(int maxCount = 25)
    {
        var current = _portHintCache;
        int clamped = Math.Clamp(maxCount, 1, 50);
        bool fresh = IsCacheFresh(current.CapturedTimestamp);
        if (!fresh || current.Items.Count == 0)
        {
            if (Interlocked.CompareExchange(ref _portRefreshInFlight, 1, 0) == 0)
            {
                _ = Task.Run(() =>
                {
                    try { RefreshPortHintsSync(50); }
                    catch { }
                    finally { Volatile.Write(ref _portRefreshInFlight, 0); }
                });
            }
            if (!fresh) return [];
        }
        return current.Items.Count <= clamped ? current.Items : current.Items.Take(clamped).ToList();
    }

    internal void SeedExpiredPidHintsForTests(IReadOnlyList<(int Pid, string Name)> items)
    {
        long expiredTs = Math.Max(1L, Stopwatch.GetTimestamp() - (long)(Stopwatch.Frequency * (HintCacheTtl.TotalSeconds + 10)));
        _pidHintCache = new PidHintCache(expiredTs, items);
    }

    public void RefreshPidHintsSync(int maxCount = 50)
    {
        var inv = Win32SystemObservabilityInterop.CaptureFastProcessInventory();
        var items = inv.Where(p => p.Pid > 0)
            .OrderByDescending(p => p.HasMemoryInfo ? p.WorkingSetBytes : -1L)
            .ThenBy(p => p.Pid)
            .Take(Math.Clamp(maxCount, 1, 50))
            .Select(p => (p.Pid, p.Name))
            .ToList();
        _pidHintCache = new PidHintCache(Stopwatch.GetTimestamp(), items);
    }

    public void RefreshPortHintsSync(int maxCount = 50)
    {
        (var raw, _) = Win32SystemObservabilityInterop.EnumeratePortEndpoints();
        var names = BuildPidIdentityMap();
        var items = raw.Where(e => e.State is "LISTEN" or "BOUND")
            .GroupBy(e => (e.LocalPort, e.Protocol))
            .OrderBy(g => g.Key.LocalPort)
            .Take(Math.Clamp(maxCount, 1, 50))
            .Select(g =>
            {
                var f = g.First();
                string? name = f.OwningPid == 0 ? null : (names.TryGetValue(f.OwningPid, out var rec) ? rec.Name : null);
                return (f.LocalPort, f.Protocol, name);
            })
            .ToList();
        _portHintCache = new PortHintCache(Stopwatch.GetTimestamp(), items);
    }

    private static Dictionary<int, Win32SystemObservabilityInterop.NativeProcessRecord> BuildPidIdentityMap()
    {
        var inv = Win32SystemObservabilityInterop.CaptureFastProcessInventory();
        var map = new Dictionary<int, Win32SystemObservabilityInterop.NativeProcessRecord>(inv.Count);
        foreach (var rec in inv)
            map[rec.Pid] = rec;
        return map;
    }

    internal static PortEndpointObservation MapPortEndpoint(
        Win32SystemObservabilityInterop.RawPortEndpoint e,
        Dictionary<int, Win32SystemObservabilityInterop.NativeProcessRecord> procMap,
        DateTimeOffset observedAtUtc)
    {
        string? pName = null;
        string pAccess;
        string ownershipState;
        string attributionLevel;
        DateTimeOffset? createdUtc = null;

        if (e.OwningPid == 0)
        {
            pName = null;
            pAccess = "UNOWNED";
            ownershipState = "UNOWNED_KERNEL_OR_TIME_WAIT";
            attributionLevel = "UNOWNED";
        }
        else if (procMap.TryGetValue(e.OwningPid, out var rec))
        {
            pName = rec.Name;
            createdUtc = rec.CreationTimeUtcTicks > 0 ? new DateTimeOffset(rec.CreationTimeUtcTicks, TimeSpan.Zero) : null;
            pAccess = rec.AccessDenied ? SystemObservationProvenance.AccessDenied : "OK";
            if (!rec.AccessDenied && createdUtc.HasValue)
            {
                ownershipState = "VERIFIED_OWNED";
                attributionLevel = "OBSERVATIONAL_PID_JOIN";
            }
            else
            {
                ownershipState = "OBSERVED_PID_ONLY";
                attributionLevel = "OBSERVED_PID_ONLY";
            }
        }
        else if (e.OwningPid == 4)
        {
            pName = "System";
            pAccess = SystemObservationProvenance.AccessDenied;
            ownershipState = "OBSERVED_PID_ONLY";
            attributionLevel = "OBSERVED_PID_ONLY";
        }
        else
        {
            pAccess = "EXITED_OR_ACCESS_DENIED";
            ownershipState = "UNKNOWN_OR_EXITED";
            attributionLevel = "UNRESOLVED";
        }

        return new PortEndpointObservation(
            e.Protocol, e.AddressFamily, e.LocalAddress, e.LocalPort,
            e.RemoteAddress, e.RemotePort, e.State, e.BindingScope, e.OwningPid,
            pName, pAccess, observedAtUtc,
            ProcessCreationTimeUtc: createdUtc,
            OwnershipState: ownershipState,
            ScopeId: e.ScopeId,
            AttributionLevel: attributionLevel,
            MutationAuthoritative: false);
    }
}
