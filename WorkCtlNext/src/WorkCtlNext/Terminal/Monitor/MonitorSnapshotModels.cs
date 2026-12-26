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
    long SnapshotGeneration);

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

/// <summary>
/// Immutable state snapshot published by MonitorSamplingCoordinator and consumed lock-free by the render loop.
/// </summary>
public sealed record MonitorSnapshot(
    long Generation,
    DateTimeOffset ObservedAtUtc,
    double? CpuTotalPercent,
    IReadOnlyList<double> CpuHistory,
    long MemoryUsedBytes,
    long MemoryTotalBytes,
    double MemoryUsedPercent,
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
    bool IsControlledFixture = false)
{
    public static MonitorSnapshot Empty { get; } = new(
        Generation: 0,
        ObservedAtUtc: DateTimeOffset.UtcNow,
        CpuTotalPercent: null,
        CpuHistory: [],
        MemoryUsedBytes: 0,
        MemoryTotalBytes: 0,
        MemoryUsedPercent: 0,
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
        IsControlledFixture: false);
}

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

    Task<(IReadOnlyList<DiskVolumeObservation> Disks, IReadOnlyList<PortEndpointObservation> Ports, IReadOnlyList<NetworkInterfaceObservation> NetIfs,
          GpuStatusObservationResult? Gpu, ThermalStatusObservationResult? Thermal, FanStatusObservation? Fan, PowerModeStatusObservation? PowerMode,
          IReadOnlyList<string> Degraded)>
        SampleMediumAsync(CancellationToken ct);

    Task<(IReadOnlyList<WindowsServiceObservation> Services, IReadOnlyList<string> Degraded)>
        SampleServicesAsync(CancellationToken ct);

    Task<SafeProcessInspectResult?> InspectProcessAsync(int pid, CancellationToken ct);
}

/// <summary>
/// Production telemetry source that reuses WorkCtl's existing WindowsTelemetryProvider and Win32SystemObservabilityInterop
/// directly without creating a second telemetry engine or spawning child processes per refresh.
/// </summary>
public sealed class LiveWorkCtlMonitorTelemetrySource : IMonitorTelemetrySource
{
    private readonly WindowsTelemetryProvider _telemetry;
    private Dictionary<int, Win32SystemObservabilityInterop.NativeCpuIdentitySample>? _prevCpuSamples;
    private readonly int _logicalProcs = Math.Max(1, Environment.ProcessorCount);

    public string SourceProvenance => SystemObservationProvenance.LiveProvider;
    public bool IsControlledFixture => false;

    public LiveWorkCtlMonitorTelemetrySource(WindowsTelemetryProvider telemetry)
    {
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
    }

    public Task<(IReadOnlyList<SafeProcessEntry> Processes, int TotalCount, int AccessDeniedCount, double? CpuTotalPercent, long MemUsed, long MemTotal, double MemPct)>
        SampleFastAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<Win32SystemObservabilityInterop.NativeProcessRecord> inventory =
            Win32SystemObservabilityInterop.CaptureFastProcessInventory();
        Dictionary<int, Win32SystemObservabilityInterop.NativeCpuIdentitySample> currCpu =
            Win32SystemObservabilityInterop.CaptureNativeCpuIdentitySamples();

        Dictionary<int, Win32SystemObservabilityInterop.NativeCpuIdentitySample>? prev = _prevCpuSamples;
        _prevCpuSamples = currCpu;

        var entries = new List<SafeProcessEntry>(inventory.Count);
        int accessDenied = 0;
        double sumCpuPct = 0;
        bool anyCpu = false;

        foreach (var p in inventory)
        {
            if (p.AccessDenied) accessDenied++;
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
                {
                    anyCpu = true;
                    sumCpuPct += cpuPct.Value;
                    totalCpuMs = Math.Round(s2.TotalCpu100Ns / 10_000.0, 1);
                }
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

        long memTotal = 0;
        long memUsed = 0;
        double memPct = 0;
        if (ConsoleInterop.TryGetMemoryStatus(out var mem, out _))
        {
            memTotal = (long)mem.ullTotalPhys;
            memUsed = (long)(mem.ullTotalPhys - mem.ullAvailPhys);
            memPct = mem.dwMemoryLoad;
        }

        double? cpuTotal = anyCpu ? Math.Round(Math.Clamp(sumCpuPct, 0.0, 100.0), 1) : null;
        return Task.FromResult<(IReadOnlyList<SafeProcessEntry>, int, int, double?, long, long, double)>(
            (entries, inventory.Count, accessDenied, cpuTotal, memUsed, memTotal, memPct));
    }

    public Task<(IReadOnlyList<DiskVolumeObservation> Disks, IReadOnlyList<PortEndpointObservation> Ports, IReadOnlyList<NetworkInterfaceObservation> NetIfs,
          GpuStatusObservationResult? Gpu, ThermalStatusObservationResult? Thermal, FanStatusObservation? Fan, PowerModeStatusObservation? PowerMode,
          IReadOnlyList<string> Degraded)>
        SampleMediumAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var degraded = new List<string>();

        IReadOnlyList<DiskVolumeObservation> disks = [];
        try { disks = _telemetry.GetDiskList().Data.Volumes; } catch (Exception ex) { degraded.Add($"disk:{ex.GetType().Name}"); }

        IReadOnlyList<PortEndpointObservation> ports = [];
        try { ports = _telemetry.GetPortList(limit: 250).Data.Endpoints; } catch (Exception ex) { degraded.Add($"ports:{ex.GetType().Name}"); }

        IReadOnlyList<NetworkInterfaceObservation> netIfs = [];
        try { netIfs = _telemetry.GetNetworkInterfaces().Data.Interfaces; } catch (Exception ex) { degraded.Add($"net:{ex.GetType().Name}"); }

        GpuStatusObservationResult? gpu = null;
        try { gpu = _telemetry.GetGpuStatus().Data; } catch (Exception ex) { degraded.Add($"gpu:{ex.GetType().Name}"); }

        ThermalStatusObservationResult? thermal = null;
        try { thermal = _telemetry.GetThermalStatus().Data; } catch (Exception ex) { degraded.Add($"thermal:{ex.GetType().Name}"); }

        FanStatusObservation? fan = null;
        try { fan = _telemetry.GetFanStatus().Data; } catch (Exception ex) { degraded.Add($"fan:{ex.GetType().Name}"); }

        PowerModeStatusObservation? power = null;
        try { power = _telemetry.GetPowerModeStatus().Data; } catch (Exception ex) { degraded.Add($"power:{ex.GetType().Name}"); }

        return Task.FromResult((disks, ports, netIfs, gpu, thermal, fan, power, (IReadOnlyList<string>)degraded));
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
