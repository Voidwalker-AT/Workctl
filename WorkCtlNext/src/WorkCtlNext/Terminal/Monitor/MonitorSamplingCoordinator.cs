using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Terminal.Monitor;

/// <summary>
/// Decoupled background telemetry sampler with bounded concurrency and per-tier cadences.
/// Publishes immutable MonitorSnapshot instances so the render thread never blocks on WMI,
/// Win32 process enumeration, network sockets, services, GPU, or OEM providers.
/// Stops all sampling deterministically on DisposeAsync().
/// </summary>
public sealed class MonitorSamplingCoordinator : IAsyncDisposable
{
    private const int HistoryCapacity = 60;

    private readonly IMonitorTelemetrySource _source;
    private readonly int _fastIntervalMs;
    private readonly int _mediumIntervalMs;
    private readonly int _servicesIntervalMs;
    private readonly SemaphoreSlim _fastGate = new(1, 1);
    private readonly SemaphoreSlim _mediumGate = new(1, 1);
    private readonly SemaphoreSlim _servicesGate = new(1, 1);
    private readonly object _stateLock = new();

    private readonly List<double> _cpuHistory = new(HistoryCapacity);
    private readonly List<double> _memHistory = new(HistoryCapacity);
    private readonly List<double> _samplingDurationsMs = new(256);

    private volatile MonitorSnapshot _latest = MonitorSnapshot.Empty;
    private long _generation;
    private int _sampleCycles;
    private volatile bool _servicesRequested;

    // Cached slower-tier payloads merged into every immutable snapshot publication.
    private IReadOnlyList<DiskVolumeObservation> _disks = [];
    private IReadOnlyList<PortEndpointObservation> _ports = [];
    private IReadOnlyList<NetworkInterfaceObservation> _netIfs = [];
    private IReadOnlyList<WindowsServiceObservation> _services = [];
    private GpuStatusObservationResult? _gpu;
    private ThermalStatusObservationResult? _thermal;
    private FanStatusObservation? _fan;
    private PowerModeStatusObservation? _power;
    private IReadOnlyList<string> _mediumDegraded = [];
    private IReadOnlyList<string> _servicesDegraded = [];
    private MonitorProviderTiming _lastFastTiming = new("fast_proc", 0, true);
    private MonitorProviderTiming _lastMediumTiming = new("medium_sys", 0, true);
    private MonitorProviderTiming _lastServicesTiming = new("services", 0, true);

    private CancellationTokenSource? _cts;
    private Task? _fastLoopTask;
    private Task? _mediumLoopTask;
    private Task? _servicesLoopTask;

    public MonitorSnapshot Current => _latest;
    public int SampleCyclesCompleted => Volatile.Read(ref _sampleCycles);

    public event Action<MonitorSnapshot>? SnapshotPublished;

    public MonitorSamplingCoordinator(
        IMonitorTelemetrySource source,
        int fastIntervalMs = 250,
        int mediumIntervalMs = 1000,
        int servicesIntervalMs = 4000)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _fastIntervalMs = Math.Clamp(fastIntervalMs, 50, 5000);
        _mediumIntervalMs = Math.Clamp(mediumIntervalMs, 250, 15000);
        _servicesIntervalMs = Math.Clamp(servicesIntervalMs, 1000, 30000);
    }

    public void RequestServicesRefresh() => _servicesRequested = true;

    public void Start(CancellationToken externalToken = default)
    {
        if (_cts is not null)
            return;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        CancellationToken ct = _cts.Token;

        _fastLoopTask = Task.Run(() => RunFastLoopAsync(ct), CancellationToken.None);
        _mediumLoopTask = Task.Run(() => RunMediumLoopAsync(ct), CancellationToken.None);
        _servicesLoopTask = Task.Run(() => RunServicesLoopAsync(ct), CancellationToken.None);
    }

    public async Task SampleOnceForTestAsync(bool includeMedium = true, bool includeServices = false, CancellationToken ct = default)
    {
        await ExecuteFastSampleAsync(ct).ConfigureAwait(false);
        if (includeMedium)
            await ExecuteMediumSampleAsync(ct).ConfigureAwait(false);
        if (includeServices)
            await ExecuteServicesSampleAsync(ct).ConfigureAwait(false);
    }

    public IReadOnlyList<double> CopySamplingDurationsMs()
    {
        lock (_stateLock)
            return _samplingDurationsMs.ToArray();
    }

    private async Task RunFastLoopAsync(CancellationToken ct)
    {
        try
        {
            await ExecuteFastSampleAsync(ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_fastIntervalMs));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await ExecuteFastSampleAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on clean shutdown.
        }
    }

    private async Task RunMediumLoopAsync(CancellationToken ct)
    {
        try
        {
            await ExecuteMediumSampleAsync(ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_mediumIntervalMs));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await ExecuteMediumSampleAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on clean shutdown.
        }
    }

    private async Task RunServicesLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            long lastRunTs = 0;
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                bool due = _servicesRequested ||
                    (lastRunTs > 0 && Stopwatch.GetElapsedTime(lastRunTs).TotalMilliseconds >= _servicesIntervalMs);
                if (!due)
                    continue;

                _servicesRequested = false;
                lastRunTs = Stopwatch.GetTimestamp();
                await ExecuteServicesSampleAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on clean shutdown.
        }
    }

    private async Task ExecuteFastSampleAsync(CancellationToken ct)
    {
        if (!await _fastGate.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        long t0 = Stopwatch.GetTimestamp();
        try
        {
            var fast = await _source.SampleFastAsync(ct).ConfigureAwait(false);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            MonitorSnapshot published;
            lock (_stateLock)
            {
                if (fast.CpuTotalPercent.HasValue)
                {
                    if (_cpuHistory.Count >= HistoryCapacity) _cpuHistory.RemoveAt(0);
                    _cpuHistory.Add(fast.CpuTotalPercent.Value);
                }
                if (_memHistory.Count >= HistoryCapacity) _memHistory.RemoveAt(0);
                _memHistory.Add(fast.MemPct);

                if (_samplingDurationsMs.Count < 4096)
                    _samplingDurationsMs.Add(elapsedMs);

                _lastFastTiming = new MonitorProviderTiming("fast_proc", Math.Round(elapsedMs, 2), true);
                published = BuildSnapshotLocked(
                    fast.CpuTotalPercent, fast.MemUsed, fast.MemTotal, fast.MemPct,
                    fast.TotalCount, fast.AccessDeniedCount, fast.Processes);
            }

            Interlocked.Increment(ref _sampleCycles);
            _latest = published;
            SnapshotPublished?.Invoke(published);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            lock (_stateLock)
            {
                _lastFastTiming = new MonitorProviderTiming("fast_proc", Math.Round(elapsedMs, 2), false, ex.Message);
            }
        }
        finally
        {
            _fastGate.Release();
        }
    }

    private async Task ExecuteMediumSampleAsync(CancellationToken ct)
    {
        if (!await _mediumGate.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        long t0 = Stopwatch.GetTimestamp();
        try
        {
            var med = await _source.SampleMediumAsync(ct).ConfigureAwait(false);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            MonitorSnapshot published;
            lock (_stateLock)
            {
                _disks = med.Disks;
                _ports = med.Ports;
                _netIfs = med.NetIfs;
                _gpu = med.Gpu;
                _thermal = med.Thermal;
                _fan = med.Fan;
                _power = med.PowerMode;
                _mediumDegraded = med.Degraded;
                _lastMediumTiming = new MonitorProviderTiming("medium_sys", Math.Round(elapsedMs, 2), true);

                MonitorSnapshot prev = _latest;
                published = BuildSnapshotLocked(
                    prev.CpuTotalPercent, prev.MemoryUsedBytes, prev.MemoryTotalBytes, prev.MemoryUsedPercent,
                    prev.TotalProcessCount, prev.AccessDeniedProcessCount, prev.Processes);
            }

            _latest = published;
            SnapshotPublished?.Invoke(published);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            lock (_stateLock)
            {
                _lastMediumTiming = new MonitorProviderTiming("medium_sys", Math.Round(elapsedMs, 2), false, ex.Message);
            }
        }
        finally
        {
            _mediumGate.Release();
        }
    }

    private async Task ExecuteServicesSampleAsync(CancellationToken ct)
    {
        if (!await _servicesGate.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        long t0 = Stopwatch.GetTimestamp();
        try
        {
            var svc = await _source.SampleServicesAsync(ct).ConfigureAwait(false);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            MonitorSnapshot published;
            lock (_stateLock)
            {
                _services = svc.Services;
                _servicesDegraded = svc.Degraded;
                _lastServicesTiming = new MonitorProviderTiming("services", Math.Round(elapsedMs, 2), true);

                MonitorSnapshot prev = _latest;
                published = BuildSnapshotLocked(
                    prev.CpuTotalPercent, prev.MemoryUsedBytes, prev.MemoryTotalBytes, prev.MemoryUsedPercent,
                    prev.TotalProcessCount, prev.AccessDeniedProcessCount, prev.Processes);
            }

            _latest = published;
            SnapshotPublished?.Invoke(published);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            lock (_stateLock)
            {
                _lastServicesTiming = new MonitorProviderTiming("services", Math.Round(elapsedMs, 2), false, ex.Message);
            }
        }
        finally
        {
            _servicesGate.Release();
        }
    }

    private MonitorSnapshot BuildSnapshotLocked(
        double? cpuTotal,
        long memUsed,
        long memTotal,
        double memPct,
        int totalProcCount,
        int accessDeniedCount,
        IReadOnlyList<SafeProcessEntry> processes)
    {
        long gen = Interlocked.Increment(ref _generation);
        var degraded = new List<string>();
        if (accessDeniedCount > 0)
            degraded.Add($"protected_process_metadata_restricted:{accessDeniedCount}");
        degraded.AddRange(_mediumDegraded);
        degraded.AddRange(_servicesDegraded);

        string prov = _source.IsControlledFixture
            ? "CONTROLLED_FIXTURE"
            : (degraded.Count > 0 ? SystemObservationProvenance.Partial : _source.SourceProvenance);

        return new MonitorSnapshot(
            Generation: gen,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CpuTotalPercent: cpuTotal,
            CpuHistory: _cpuHistory.ToArray(),
            MemoryUsedBytes: memUsed,
            MemoryTotalBytes: memTotal,
            MemoryUsedPercent: memPct,
            MemoryHistory: _memHistory.ToArray(),
            TotalProcessCount: totalProcCount,
            AccessDeniedProcessCount: accessDeniedCount,
            Processes: processes,
            Disks: _disks,
            Ports: _ports,
            NetworkInterfaces: _netIfs,
            Services: _services,
            Gpu: _gpu,
            Thermal: _thermal,
            Fan: _fan,
            PowerMode: _power,
            ProviderTimings: [_lastFastTiming, _lastMediumTiming, _lastServicesTiming],
            DegradedReasons: degraded,
            Provenance: prov,
            IsControlledFixture: _source.IsControlledFixture);
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            var tasks = new List<Task>(3);
            if (_fastLoopTask is not null) tasks.Add(_fastLoopTask);
            if (_mediumLoopTask is not null) tasks.Add(_mediumLoopTask);
            if (_servicesLoopTask is not null) tasks.Add(_servicesLoopTask);
            if (tasks.Count > 0)
            {
                try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { /* Bounded shutdown */ }
            }
            cts.Dispose();
        }
        _fastGate.Dispose();
        _mediumGate.Dispose();
        _servicesGate.Dispose();
    }
}
