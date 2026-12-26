using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Terminal.Monitor;

public enum MonitorViewTab
{
    Processes = 1,
    System = 2,
    Ports = 3,
    Services = 4,
    Hardware = 5
}

public enum MonitorSortField
{
    Cpu = 0,
    Memory = 1,
    Pid = 2,
    Name = 3,
    Threads = 4
}

public enum TelemetryGroupState
{
    NotSampled = 0,
    Fresh = 1,
    Stale = 2,
    Error = 3,
    Unavailable = 4
}

/// <summary>
/// Per-group observation freshness & provenance record (MON-07).
/// Prevents a newer refresh in one telemetry tier from refreshing the apparent age of another group.
/// </summary>
public sealed record TelemetryGroupFreshness(
    string GroupName,
    TelemetryGroupState State,
    DateTimeOffset? LastAttemptedUtc,
    DateTimeOffset? LastSucceededUtc,
    string? LastError = null,
    string? Provenance = null)
{
    public double? AgeSeconds(DateTimeOffset nowUtc) =>
        LastSucceededUtc.HasValue ? Math.Max(0.0, (nowUtc - LastSucceededUtc.Value).TotalSeconds) : null;
}

/// <summary>
/// Authoritative process identity binding (PID + CreationTimeUtcTicks + Name) to prevent stale selection
/// or PID-reuse hazards across refreshes and before any mutating action dispatch.
/// </summary>
public readonly record struct ProcessIdentityKey(int Pid, long CreationTimeUtcTicks, string Name)
{
    public bool Matches(SafeProcessEntry entry) =>
        entry.Pid == Pid &&
        (CreationTimeUtcTicks == 0 || (entry.CreationTimeUtcTicks ?? 0) == CreationTimeUtcTicks);

    public bool IsPidReuseFor(SafeProcessEntry entry) =>
        entry.Pid == Pid &&
        CreationTimeUtcTicks > 0 &&
        entry.CreationTimeUtcTicks is > 0 &&
        entry.CreationTimeUtcTicks.Value != CreationTimeUtcTicks;
}

public sealed record ProcessActionBinding(
    int Pid,
    long CreationTimeUtcTicks,
    string ExpectedName,
    string? ExpectedExecutablePath,
    long SnapshotGeneration,
    DateTimeOffset? ProcessGroupObservedAtUtc = null);

public sealed record ProcessActionValidationResult(
    bool IsValid,
    string ReasonCode,
    string Message,
    SafeProcessEntry? VerifiedEntry = null);

public sealed record MonitorProcessTreeRow(
    SafeProcessEntry Entry,
    int Depth,
    bool HasChildren,
    bool IsExpanded,
    bool ParentVerified);

public sealed record MonitorProviderTiming(
    string ProviderName,
    double DurationMs,
    bool Succeeded,
    string? Error = null);

public sealed record MonitorShutdownReport(
    bool ShutdownCompleted,
    bool ShutdownTimedOut,
    bool WorkerCancellationRequested,
    bool WorkerTerminationVerified,
    IReadOnlyList<string> PendingWorkers,
    double ElapsedMs);

/// <summary>
/// Immutable state snapshot published monotonically by MonitorSamplingCoordinator and consumed lock-free by the render loop.
/// Preserves nullable metrics (MON-13) and per-group freshness (MON-07).
/// </summary>
public sealed record MonitorSnapshot(
    long Generation,
    DateTimeOffset ObservedAtUtc,
    double? CpuTotalPercent,
    IReadOnlyList<double> CpuHistory,
    long? MemoryUsedBytes,
    long? MemoryTotalBytes,
    double? MemoryUsedPercent,
    IReadOnlyList<double> MemoryHistory,
    int TotalProcessCount,
    int AccessDeniedProcessCount,
    IReadOnlyList<SafeProcessEntry> Processes,
    IReadOnlyList<DiskVolumeObservation> Disks,
    IReadOnlyList<PortEndpointObservation> Ports,
    IReadOnlyList<NetworkInterfaceObservation> NetworkInterfaces,
    IReadOnlyList<WindowsServiceObservation> Services,
    GpuStatusObservationResult? Gpu,
    ThermalStatusObservationResult? Thermal,
    FanStatusObservation? Fan,
    PowerModeStatusObservation? PowerMode,
    IReadOnlyList<MonitorProviderTiming> ProviderTimings,
    IReadOnlyList<string> DegradedReasons,
    string Provenance = SystemObservationProvenance.LiveProvider,
    bool IsControlledFixture = false,
    IReadOnlyList<double>? PerCoreCpuPercent = null,
    string CpuProvenance = "UNAVAILABLE",
    double? FastSamplingIntervalMs = null,
    int TotalThreadCount = 0,
    IReadOnlyDictionary<string, TelemetryGroupFreshness>? GroupFreshness = null)
{
    public static IReadOnlyDictionary<string, TelemetryGroupFreshness> EmptyGroupFreshness { get; } =
        new Dictionary<string, TelemetryGroupFreshness>(StringComparer.OrdinalIgnoreCase)
        {
            ["Processes"] = new("Processes", TelemetryGroupState.NotSampled, null, null),
            ["Cpu"] = new("Cpu", TelemetryGroupState.NotSampled, null, null),
            ["Memory"] = new("Memory", TelemetryGroupState.NotSampled, null, null),
            ["Storage"] = new("Storage", TelemetryGroupState.NotSampled, null, null),
            ["Network"] = new("Network", TelemetryGroupState.NotSampled, null, null),
            ["Ports"] = new("Ports", TelemetryGroupState.NotSampled, null, null),
            ["Services"] = new("Services", TelemetryGroupState.NotSampled, null, null),
            ["Gpu"] = new("Gpu", TelemetryGroupState.NotSampled, null, null),
            ["Thermal"] = new("Thermal", TelemetryGroupState.NotSampled, null, null),
            ["Fans"] = new("Fans", TelemetryGroupState.NotSampled, null, null),
            ["Power"] = new("Power", TelemetryGroupState.NotSampled, null, null),
        };

    public static MonitorSnapshot Empty { get; } = new(
        Generation: 0,
        ObservedAtUtc: DateTimeOffset.UtcNow,
        CpuTotalPercent: null,
        CpuHistory: [],
        MemoryUsedBytes: null,
        MemoryTotalBytes: null,
        MemoryUsedPercent: null,
        MemoryHistory: [],
        TotalProcessCount: 0,
        AccessDeniedProcessCount: 0,
        Processes: [],
        Disks: [],
        Ports: [],
        NetworkInterfaces: [],
        Services: [],
        Gpu: null,
        Thermal: null,
        Fan: null,
        PowerMode: null,
        ProviderTimings: [],
        DegradedReasons: ["initial_sampling_in_progress"],
        Provenance: SystemObservationProvenance.Partial,
        IsControlledFixture: false,
        PerCoreCpuPercent: [],
        CpuProvenance: "NOT_SAMPLED",
        FastSamplingIntervalMs: null,
        TotalThreadCount: 0,
        GroupFreshness: EmptyGroupFreshness);
}

public sealed record MonitorFastSampleResult(
    IReadOnlyList<SafeProcessEntry> Processes,
    int TotalCount,
    int AccessDeniedCount,
    double? CpuTotalPercent,
    long? MemUsed,
    long? MemTotal,
    double? MemPct,
    IReadOnlyList<double> PerCoreCpuPercent,
    string CpuProvenance,
    double? SamplingIntervalMs,
    int TotalThreadCount);

public sealed record MonitorHardwareSampleResult(
    GpuStatusObservationResult? Gpu,
    ThermalStatusObservationResult? Thermal,
    FanStatusObservation? Fan,
    PowerModeStatusObservation? PowerMode,
    IReadOnlyList<string> Degraded);

public sealed record MonitorPerformanceSummary(
    long FramesRendered,
    long SkippedNoOpFrames,
    int FrameSampleCount,
    double FrameP50Ms,
    double FrameP95Ms,
    double FrameP99Ms,
    double FrameMaxMs,
    int Missed1667MsDeadlines,
    double EffectiveRenderFps,
    int InputSampleCount,
    double InputP50Ms,
    double InputP95Ms,
    double InputMaxMs,
    int SampleCyclesCompleted,
    double SamplingP50Ms,
    double SamplingMaxMs);

public interface IMonitorTelemetrySource
{
    string SourceProvenance { get; }
    bool IsControlledFixture { get; }

    Task<(IReadOnlyList<SafeProcessEntry> Processes, int TotalCount, int AccessDeniedCount, double? CpuTotalPercent, long MemUsed, long MemTotal, double MemPct)>
        SampleFastAsync(CancellationToken ct);

    /// <summary>
    /// Extended fast sample carrying authoritative Win32 GetSystemTimes system CPU, per-core CPU,
    /// nullable memory semantics (MON-13), and sampling interval (MON-12).
    /// </summary>
    async Task<MonitorFastSampleResult> SampleFastDetailedAsync(CancellationToken ct)
    {
        var legacy = await SampleFastAsync(ct).ConfigureAwait(false);
        int threads = 0;
        foreach (var p in legacy.Processes) threads += Math.Max(0, p.ThreadCount);
        return new MonitorFastSampleResult(
            Processes: legacy.Processes,
            TotalCount: legacy.TotalCount,
            AccessDeniedCount: legacy.AccessDeniedCount,
            CpuTotalPercent: legacy.CpuTotalPercent,
            MemUsed: legacy.MemTotal > 0 ? legacy.MemUsed : null,
            MemTotal: legacy.MemTotal > 0 ? legacy.MemTotal : null,
            MemPct: legacy.MemTotal > 0 ? legacy.MemPct : null,
            PerCoreCpuPercent: [],
            CpuProvenance: IsControlledFixture ? "CONTROLLED_FIXTURE" : "LEGACY_SAMPLE",
            SamplingIntervalMs: null,
            TotalThreadCount: threads);
    }

    Task<(IReadOnlyList<DiskVolumeObservation> Disks, IReadOnlyList<PortEndpointObservation> Ports, IReadOnlyList<NetworkInterfaceObservation> NetIfs,
          GpuStatusObservationResult? Gpu, ThermalStatusObservationResult? Thermal, FanStatusObservation? Fan, PowerModeStatusObservation? PowerMode,
          IReadOnlyList<string> Degraded)>
        SampleMediumAsync(CancellationToken ct);

    /// <summary>
    /// Medium-tier core OS telemetry (Disks, Ports, Network) separated from hardware providers (MON-14)
    /// so inactive Hardware views do not repeatedly poll GPU/Thermal/Fan/Power providers.
    /// </summary>
    async Task<(IReadOnlyList<DiskVolumeObservation> Disks, IReadOnlyList<PortEndpointObservation> Ports, IReadOnlyList<NetworkInterfaceObservation> NetIfs, IReadOnlyList<string> Degraded)>
        SampleCoreMediumAsync(CancellationToken ct)
    {
        var med = await SampleMediumAsync(ct).ConfigureAwait(false);
        return (med.Disks, med.Ports, med.NetIfs, med.Degraded);
    }

    /// <summary>
    /// View-aware hardware telemetry (GPU, Thermal, Fan, Power) sampled only when Hardware/System view is active or explicitly requested (MON-14).
    /// </summary>
    async Task<MonitorHardwareSampleResult> SampleHardwareAsync(CancellationToken ct)
    {
        var med = await SampleMediumAsync(ct).ConfigureAwait(false);
        return new MonitorHardwareSampleResult(med.Gpu, med.Thermal, med.Fan, med.PowerMode, med.Degraded);
    }

    Task<(IReadOnlyList<WindowsServiceObservation> Services, IReadOnlyList<string> Degraded)>
        SampleServicesAsync(CancellationToken ct);

    Task<SafeProcessInspectResult?> InspectProcessAsync(int pid, CancellationToken ct);
}

/// <summary>
/// Production telemetry source that reuses WorkCtl's existing WindowsTelemetryProvider, Win32SystemInterop,
/// and Win32SystemObservabilityInterop directly without creating a second telemetry engine or spawning child processes.
/// Fixes MON-12 (authoritative GetSystemTimes + per-core NtQuerySystemInformation), MON-13 (nullable missing metrics),
/// and MON-14 (view-aware hardware sampling separation).
/// </summary>
public sealed class LiveWorkCtlMonitorTelemetrySource : IMonitorTelemetrySource
{
    private readonly WindowsTelemetryProvider _telemetry;
    private Dictionary<int, Win32SystemObservabilityInterop.NativeCpuIdentitySample>? _prevCpuSamples;
    private bool _hasSysTimes;
    private ulong _prevSysIdle;
    private ulong _prevSysKernel;
    private ulong _prevSysUser;
    private (ulong Idle, ulong Kernel, ulong User)[]? _prevPerCoreTimes;
    private long _prevFastTimestamp;
    private readonly int _logicalProcs = Math.Max(1, Environment.ProcessorCount);

    public string SourceProvenance => SystemObservationProvenance.LiveProvider;
    public bool IsControlledFixture => false;

    public LiveWorkCtlMonitorTelemetrySource(WindowsTelemetryProvider telemetry)
    {
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
    }

    public async Task<(IReadOnlyList<SafeProcessEntry> Processes, int TotalCount, int AccessDeniedCount, double? CpuTotalPercent, long MemUsed, long MemTotal, double MemPct)>
        SampleFastAsync(CancellationToken ct)
    {
        MonitorFastSampleResult detailed = await SampleFastDetailedAsync(ct).ConfigureAwait(false);
        return (
            detailed.Processes,
            detailed.TotalCount,
            detailed.AccessDeniedCount,
            detailed.CpuTotalPercent,
            detailed.MemUsed ?? 0,
            detailed.MemTotal ?? 0,
            detailed.MemPct ?? 0);
    }

    public Task<MonitorFastSampleResult> SampleFastDetailedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        long nowTs = Stopwatch.GetTimestamp();
        double? intervalMs = _prevFastTimestamp > 0
            ? Math.Round(Stopwatch.GetElapsedTime(_prevFastTimestamp, nowTs).TotalMilliseconds, 1)
            : null;
        _prevFastTimestamp = nowTs;

        // 1. Authoritative system-wide CPU via Win32 GetSystemTimes (MON-12)
        double? systemCpuPct = null;
        string cpuProv = "WIN32_GET_SYSTEM_TIMES_WARMUP";
        if (Win32SystemInterop.TryGetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            if (_hasSysTimes)
            {
                ulong dIdle = idle >= _prevSysIdle ? idle - _prevSysIdle : 0;
                ulong dKernel = kernel >= _prevSysKernel ? kernel - _prevSysKernel : 0;
                ulong dUser = user >= _prevSysUser ? user - _prevSysUser : 0;
                ulong total = dKernel + dUser;
                if (total > 0)
                {
                    ulong busy = total >= dIdle ? total - dIdle : 0;
                    systemCpuPct = Math.Round(Math.Clamp((double)busy / total * 100.0, 0.0, 100.0), 1);
                    cpuProv = "WIN32_GET_SYSTEM_TIMES";
                }
            }
            _prevSysIdle = idle;
            _prevSysKernel = kernel;
            _prevSysUser = user;
            _hasSysTimes = true;
        }
        else
        {
            cpuProv = "UNAVAILABLE";
        }

        // 2. Per-logical-core CPU via NtQuerySystemInformation (MON-12)
        double[] perCorePct = [];
        if (Win32SystemInterop.TryGetPerCoreCpuTimes(out var curCores))
        {
            if (_prevPerCoreTimes is not null && _prevPerCoreTimes.Length == curCores.Length)
            {
                perCorePct = new double[curCores.Length];
                for (int i = 0; i < curCores.Length; i++)
                {
                    ulong dIdle = curCores[i].Idle >= _prevPerCoreTimes[i].Idle ? curCores[i].Idle - _prevPerCoreTimes[i].Idle : 0;
                    ulong dKernel = curCores[i].Kernel >= _prevPerCoreTimes[i].Kernel ? curCores[i].Kernel - _prevPerCoreTimes[i].Kernel : 0;
                    ulong dUser = curCores[i].User >= _prevPerCoreTimes[i].User ? curCores[i].User - _prevPerCoreTimes[i].User : 0;
                    ulong tot = dKernel + dUser;
                    ulong busy = tot >= dIdle ? tot - dIdle : 0;
                    perCorePct[i] = tot > 0 ? Math.Round(Math.Clamp((double)busy / tot * 100.0, 0.0, 100.0), 1) : 0.0;
                }
            }
            _prevPerCoreTimes = curCores;
        }

        // 3. Per-process inventory + per-process CPU deltas
        IReadOnlyList<Win32SystemObservabilityInterop.NativeProcessRecord> inventory =
            Win32SystemObservabilityInterop.CaptureFastProcessInventory();
        Dictionary<int, Win32SystemObservabilityInterop.NativeCpuIdentitySample> currCpu =
            Win32SystemObservabilityInterop.CaptureNativeCpuIdentitySamples();

        Dictionary<int, Win32SystemObservabilityInterop.NativeCpuIdentitySample>? prev = _prevCpuSamples;
        _prevCpuSamples = currCpu;

        var entries = new List<SafeProcessEntry>(inventory.Count);
        int accessDenied = 0;
        int totalThreads = 0;

        foreach (var p in inventory)
        {
            if (p.AccessDenied) accessDenied++;
            totalThreads += Math.Max(0, p.ThreadCount);
            string access = p.AccessDenied ? SystemObservationProvenance.AccessDenied : "OK";
            double? totalCpuMs = p.HasProcessTimes ? Math.Round(p.TotalCpu100Ns / 10_000.0, 1) : null;
            double? cpuPct = null;

            if (prev is not null &&
                prev.TryGetValue(p.Pid, out var s1) &&
                currCpu.TryGetValue(p.Pid, out var s2))
            {
                cpuPct = WindowsTelemetryProvider.ComputeMatchedTopCpuPercent(
                    s1.CreationTimeUtcTicks, s2.CreationTimeUtcTicks, p.CreationTimeUtcTicks,
                    s1.TotalCpu100Ns, s2.TotalCpu100Ns,
                    s1.StopwatchTimestamp, s2.StopwatchTimestamp,
                    Stopwatch.Frequency, _logicalProcs);
                if (cpuPct.HasValue)
                    totalCpuMs = Math.Round(s2.TotalCpu100Ns / 10_000.0, 1);
            }

            DateTimeOffset? startUtc = p.CreationTimeUtcTicks > 0
                ? new DateTimeOffset(p.CreationTimeUtcTicks, TimeSpan.Zero)
                : null;

            entries.Add(new SafeProcessEntry(
                p.Pid,
                p.ParentPid,
                p.Name,
                startUtc,
                p.ExecutableName,
                p.HasMemoryInfo ? p.WorkingSetBytes : null,
                p.HasMemoryInfo ? p.PrivateMemoryBytes : null,
                cpuPct,
                totalCpuMs,
                p.ThreadCount,
                access,
                CreationTimeUtcTicks: p.CreationTimeUtcTicks > 0 ? p.CreationTimeUtcTicks : null,
                HasMemoryInfo: p.HasMemoryInfo));
        }

        // 4. Authoritative physical memory (nullable when unavailable - MON-13)
        long? memTotal = null;
        long? memUsed = null;
        double? memPct = null;
        if (ConsoleInterop.TryGetMemoryStatus(out var mem, out _) && mem.ullTotalPhys > 0)
        {
            memTotal = (long)mem.ullTotalPhys;
            memUsed = (long)(mem.ullTotalPhys - mem.ullAvailPhys);
            memPct = mem.dwMemoryLoad;
        }

        return Task.FromResult(new MonitorFastSampleResult(
            Processes: entries,
            TotalCount: inventory.Count,
            AccessDeniedCount: accessDenied,
            CpuTotalPercent: systemCpuPct,
            MemUsed: memUsed,
            MemTotal: memTotal,
            MemPct: memPct,
            PerCoreCpuPercent: perCorePct,
            CpuProvenance: cpuProv,
            SamplingIntervalMs: intervalMs,
            TotalThreadCount: totalThreads));
    }

    public Task<(IReadOnlyList<DiskVolumeObservation> Disks, IReadOnlyList<PortEndpointObservation> Ports, IReadOnlyList<NetworkInterfaceObservation> NetIfs, IReadOnlyList<string> Degraded)>
        SampleCoreMediumAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var degraded = new List<string>();

        IReadOnlyList<DiskVolumeObservation> disks = [];
        try { disks = _telemetry.GetDiskList().Data.Volumes; } catch (Exception ex) { degraded.Add($"disk:{ex.GetType().Name}"); }

        IReadOnlyList<PortEndpointObservation> ports = [];
        try { ports = _telemetry.GetPortList(limit: 250).Data.Endpoints; } catch (Exception ex) { degraded.Add($"ports:{ex.GetType().Name}"); }

        IReadOnlyList<NetworkInterfaceObservation> netIfs = [];
        try { netIfs = _telemetry.GetNetworkInterfaces().Data.Interfaces; } catch (Exception ex) { degraded.Add($"net:{ex.GetType().Name}"); }

        return Task.FromResult((disks, ports, netIfs, (IReadOnlyList<string>)degraded));
    }

    public Task<MonitorHardwareSampleResult> SampleHardwareAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var degraded = new List<string>();

        GpuStatusObservationResult? gpu = null;
        try { gpu = _telemetry.GetGpuStatus().Data; } catch (Exception ex) { degraded.Add($"gpu:{ex.GetType().Name}"); }

        ThermalStatusObservationResult? thermal = null;
        try { thermal = _telemetry.GetThermalStatus().Data; } catch (Exception ex) { degraded.Add($"thermal:{ex.GetType().Name}"); }

        FanStatusObservation? fan = null;
        try { fan = _telemetry.GetFanStatus().Data; } catch (Exception ex) { degraded.Add($"fan:{ex.GetType().Name}"); }

        PowerModeStatusObservation? power = null;
        try { power = _telemetry.GetPowerModeStatus().Data; } catch (Exception ex) { degraded.Add($"power:{ex.GetType().Name}"); }

        return Task.FromResult(new MonitorHardwareSampleResult(gpu, thermal, fan, power, degraded));
    }

    public async Task<(IReadOnlyList<DiskVolumeObservation> Disks, IReadOnlyList<PortEndpointObservation> Ports, IReadOnlyList<NetworkInterfaceObservation> NetIfs,
          GpuStatusObservationResult? Gpu, ThermalStatusObservationResult? Thermal, FanStatusObservation? Fan, PowerModeStatusObservation? PowerMode,
          IReadOnlyList<string> Degraded)>
        SampleMediumAsync(CancellationToken ct)
    {
        var core = await SampleCoreMediumAsync(ct).ConfigureAwait(false);
        var hw = await SampleHardwareAsync(ct).ConfigureAwait(false);
        var allDegraded = new List<string>(core.Degraded.Count + hw.Degraded.Count);
        allDegraded.AddRange(core.Degraded);
        allDegraded.AddRange(hw.Degraded);
        return (core.Disks, core.Ports, core.NetIfs, hw.Gpu, hw.Thermal, hw.Fan, hw.PowerMode, allDegraded);
    }

    public Task<(IReadOnlyList<WindowsServiceObservation> Services, IReadOnlyList<string> Degraded)>
        SampleServicesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var env = _telemetry.GetServiceList(limit: 200);
            return Task.FromResult<(IReadOnlyList<WindowsServiceObservation>, IReadOnlyList<string>)>(
                (env.Data.Services, env.DegradedReasons));
        }
        catch (Exception ex)
        {
            return Task.FromResult<(IReadOnlyList<WindowsServiceObservation>, IReadOnlyList<string>)>(
                ([], [$"services:{ex.GetType().Name}"]));
        }
    }

    public Task<SafeProcessInspectResult?> InspectProcessAsync(int pid, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return Task.FromResult(_telemetry.GetSafeProcessInspect(pid).Data);
        }
        catch
        {
            return Task.FromResult<SafeProcessInspectResult?>(null);
        }
    }
}
