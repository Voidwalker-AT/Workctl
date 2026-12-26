using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Terminal.Monitor;

/// <summary>
/// Decoupled background telemetry sampler with bounded concurrency, monotonic snapshot publication (MON-03),
/// safe shutdown without disposing active worker resources (MON-06), per-group observation freshness (MON-07),
/// and view-aware hardware polling (MON-14).
/// </summary>
public sealed class MonitorSamplingCoordinator : IAsyncDisposable
{
    private const int HistoryCapacity = 60;

    private readonly IMonitorTelemetrySource _source;
    private readonly int _fastIntervalMs;
    private readonly int _mediumIntervalMs;
    private readonly int _hardwareIntervalMs;
    private readonly int _servicesIntervalMs;
    private readonly TimeSpan _shutdownTimeout;

    private readonly SemaphoreSlim _fastGate = new(1, 1);
    private readonly SemaphoreSlim _mediumGate = new(1, 1);
    private readonly SemaphoreSlim _hardwareGate = new(1, 1);
    private readonly SemaphoreSlim _servicesGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly object _notifyLock = new();

    private readonly List<double> _cpuHistory = new(HistoryCapacity);
    private readonly List<double> _memHistory = new(HistoryCapacity);
    private readonly List<double> _samplingDurationsMs = new(256);

    private volatile MonitorSnapshot _latest = MonitorSnapshot.Empty;
    private long _generation;
    private long _lastNotifiedGeneration;
    private int _sampleCycles;
    private volatile bool _servicesRequested;
    private volatile bool _hardwareRequested;
    private volatile bool _disposing;

    // Authoritative fast-tier cached state (read/written exclusively under _stateLock - MON-03)
    private double? _cpuTotal;
    private IReadOnlyList<double> _perCoreCpu = [];
    private string _cpuProvenance = "NOT_SAMPLED";
    private double? _fastIntervalObservedMs;
    private long? _memUsed;
    private long? _memTotal;
    private double? _memPct;
    private int _totalProcCount;
    private int _accessDeniedCount;
    private int _totalThreadCount;
    private IReadOnlyList<SafeProcessEntry> _processes = [];

    // Cached slower-tier payloads (read/written exclusively under _stateLock)
    private IReadOnlyList<DiskVolumeObservation> _disks = [];
    private IReadOnlyList<PortEndpointObservation> _ports = [];
    private IReadOnlyList<NetworkInterfaceObservation> _netIfs = [];
    private IReadOnlyList<WindowsServiceObservation> _services = [];
    private GpuStatusObservationResult? _gpu;
    private ThermalStatusObservationResult? _thermal;
    private FanStatusObservation? _fan;
    private PowerModeStatusObservation? _power;
    private IReadOnlyList<string> _mediumDegraded = [];
    private IReadOnlyList<string> _hardwareDegraded = [];
    private IReadOnlyList<string> _servicesDegraded = [];

    private MonitorProviderTiming _lastFastTiming = new("fast_proc", 0, true);
    private MonitorProviderTiming _lastMediumTiming = new("medium_os", 0, true);
    private MonitorProviderTiming _lastHardwareTiming = new("hardware", 0, true);
    private MonitorProviderTiming _lastServicesTiming = new("services", 0, true);

    private readonly Dictionary<string, TelemetryGroupFreshness> _groupFreshness =
        new(MonitorSnapshot.EmptyGroupFreshness, StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private Task? _fastLoopTask;
    private Task? _mediumLoopTask;
    private Task? _hardwareLoopTask;
    private Task? _servicesLoopTask;

    public MonitorSnapshot Current => _latest;
    public int SampleCyclesCompleted => Volatile.Read(ref _sampleCycles);
    public MonitorShutdownReport? LastShutdownReport { get; private set; }

    /// <summary>
    /// Optional callback returning the active monitor tab so hardware providers are only polled
    /// when Hardware/System view is active or explicitly requested (MON-14).
    /// </summary>
    public Func<MonitorViewTab>? ActiveViewProvider { get; set; }

    /// <summary>
    /// Optional deterministic test hook invoked right after a tier's snapshot is built &amp; assigned
    /// under lock, before notification delivery, enabling race-free concurrency verification (MON-03).
    /// </summary>
    internal Action<string, long>? OnAfterSnapshotLockedForTest { get; set; }

    public event Action<MonitorSnapshot>? SnapshotPublished;

    public MonitorSamplingCoordinator(
        IMonitorTelemetrySource source,
        int fastIntervalMs = 250,
        int mediumIntervalMs = 1000,
        int servicesIntervalMs = 4000,
        int hardwareIntervalMs = 2000,
        TimeSpan? shutdownTimeout = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _fastIntervalMs = Math.Clamp(fastIntervalMs, 50, 5000);
        _mediumIntervalMs = Math.Clamp(mediumIntervalMs, 250, 15000);
        _hardwareIntervalMs = Math.Clamp(hardwareIntervalMs, 500, 30000);
        _servicesIntervalMs = Math.Clamp(servicesIntervalMs, 1000, 30000);
        _shutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(2);
    }

    public void RequestServicesRefresh() => _servicesRequested = true;
    public void RequestHardwareRefresh() => _hardwareRequested = true;

    public void Start(CancellationToken externalToken = default)
    {
        if (_cts is not null || _disposing)
            return;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        CancellationToken ct = _cts.Token;

        _fastLoopTask = Task.Run(() => RunFastLoopAsync(ct), CancellationToken.None);
        _mediumLoopTask = Task.Run(() => RunMediumLoopAsync(ct), CancellationToken.None);
        _hardwareLoopTask = Task.Run(() => RunHardwareLoopAsync(ct), CancellationToken.None);
        _servicesLoopTask = Task.Run(() => RunServicesLoopAsync(ct), CancellationToken.None);
    }

    public async Task SampleOnceForTestAsync(bool includeMedium = true, bool includeServices = false, bool includeHardware = true, CancellationToken ct = default)
    {
        await ExecuteFastSampleAsync(ct).ConfigureAwait(false);
        if (includeMedium)
            await ExecuteMediumSampleAsync(ct).ConfigureAwait(false);
        if (includeHardware)
            await ExecuteHardwareSampleAsync(ct).ConfigureAwait(false);
        if (includeServices)
            await ExecuteServicesSampleAsync(ct).ConfigureAwait(false);
    }

    public Task ExecuteFastSampleForTestAsync(CancellationToken ct = default) => ExecuteFastSampleAsync(ct);
    public Task ExecuteMediumSampleForTestAsync(CancellationToken ct = default) => ExecuteMediumSampleAsync(ct);
    public Task ExecuteHardwareSampleForTestAsync(CancellationToken ct = default) => ExecuteHardwareSampleAsync(ct);
    public Task ExecuteServicesSampleForTestAsync(CancellationToken ct = default) => ExecuteServicesSampleAsync(ct);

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
                await ExecuteFastSampleAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunMediumLoopAsync(CancellationToken ct)
    {
        try
        {
            await ExecuteMediumSampleAsync(ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_mediumIntervalMs));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await ExecuteMediumSampleAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunHardwareLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            long lastRunTs = 0;
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                MonitorViewTab activeTab = ActiveViewProvider?.Invoke() ?? MonitorViewTab.Processes;
                bool viewNeedsHardware = activeTab is MonitorViewTab.Hardware or MonitorViewTab.System;
                bool due = _hardwareRequested ||
                    (viewNeedsHardware && (lastRunTs == 0 || Stopwatch.GetElapsedTime(lastRunTs).TotalMilliseconds >= _hardwareIntervalMs));
                if (!due)
                    continue;

                _hardwareRequested = false;
                lastRunTs = Stopwatch.GetTimestamp();
                await ExecuteHardwareSampleAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunServicesLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            long lastRunTs = 0;
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                MonitorViewTab activeTab = ActiveViewProvider?.Invoke() ?? MonitorViewTab.Processes;
                bool viewNeedsServices = activeTab == MonitorViewTab.Services;
                bool due = _servicesRequested ||
                    (viewNeedsServices && (lastRunTs == 0 || Stopwatch.GetElapsedTime(lastRunTs).TotalMilliseconds >= _servicesIntervalMs));
                if (!due)
                    continue;

                _servicesRequested = false;
                lastRunTs = Stopwatch.GetTimestamp();
                await ExecuteServicesSampleAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ExecuteFastSampleAsync(CancellationToken ct)
    {
        if (_disposing) return;
        bool acquired = false;
        try { acquired = await _fastGate.WaitAsync(0, ct).ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        if (!acquired) return;

        long t0 = Stopwatch.GetTimestamp();
        DateTimeOffset attemptUtc = DateTimeOffset.UtcNow;
        try
        {
            MonitorFastSampleResult fast = await _source.SampleFastDetailedAsync(ct).ConfigureAwait(false);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            DateTimeOffset successUtc = DateTimeOffset.UtcNow;

            MonitorSnapshot published;
            lock (_stateLock)
            {
                _cpuTotal = fast.CpuTotalPercent;
                _perCoreCpu = fast.PerCoreCpuPercent;
                _cpuProvenance = fast.CpuProvenance;
                _fastIntervalObservedMs = fast.SamplingIntervalMs;
                _memUsed = fast.MemUsed;
                _memTotal = fast.MemTotal;
                _memPct = fast.MemPct;
                _totalProcCount = fast.TotalCount;
                _accessDeniedCount = fast.AccessDeniedCount;
                _totalThreadCount = fast.TotalThreadCount;
                _processes = fast.Processes;

                if (fast.CpuTotalPercent.HasValue)
                {
                    if (_cpuHistory.Count >= HistoryCapacity) _cpuHistory.RemoveAt(0);
                    _cpuHistory.Add(fast.CpuTotalPercent.Value);
                }
                if (fast.MemPct.HasValue)
                {
                    if (_memHistory.Count >= HistoryCapacity) _memHistory.RemoveAt(0);
                    _memHistory.Add(fast.MemPct.Value);
                }
                if (_samplingDurationsMs.Count < 4096)
                    _samplingDurationsMs.Add(elapsedMs);

                _groupFreshness["Processes"] = new("Processes", TelemetryGroupState.Fresh, attemptUtc, successUtc, null, _source.SourceProvenance);
                _groupFreshness["Cpu"] = new("Cpu", fast.CpuTotalPercent.HasValue ? TelemetryGroupState.Fresh : TelemetryGroupState.NotSampled, attemptUtc, fast.CpuTotalPercent.HasValue ? successUtc : _groupFreshness["Cpu"].LastSucceededUtc, null, fast.CpuProvenance);
                _groupFreshness["Memory"] = new("Memory", fast.MemTotal.HasValue ? TelemetryGroupState.Fresh : TelemetryGroupState.Unavailable, attemptUtc, fast.MemTotal.HasValue ? successUtc : _groupFreshness["Memory"].LastSucceededUtc, null, _source.SourceProvenance);

                _lastFastTiming = new MonitorProviderTiming("fast_proc", Math.Round(elapsedMs, 2), true);
                published = BuildAndCommitSnapshotLocked();
            }

            OnAfterSnapshotLockedForTest?.Invoke("fast", published.Generation);
            Interlocked.Increment(ref _sampleCycles);
            NotifyMonotonic(published);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            MonitorSnapshot errSnap;
            lock (_stateLock)
            {
                _lastFastTiming = new MonitorProviderTiming("fast_proc", Math.Round(elapsedMs, 2), false, ex.Message);
                MarkGroupErrorLocked("Processes", attemptUtc, ex.Message);
                MarkGroupErrorLocked("Cpu", attemptUtc, ex.Message);
                MarkGroupErrorLocked("Memory", attemptUtc, ex.Message);
                errSnap = BuildAndCommitSnapshotLocked();
            }
            NotifyMonotonic(errSnap);
        }
        finally
        {
            SafeRelease(_fastGate);
        }
    }

    private async Task ExecuteMediumSampleAsync(CancellationToken ct)
    {
        if (_disposing) return;
        bool acquired = false;
        try { acquired = await _mediumGate.WaitAsync(0, ct).ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        if (!acquired) return;

        long t0 = Stopwatch.GetTimestamp();
        DateTimeOffset attemptUtc = DateTimeOffset.UtcNow;
        try
        {
            var med = await _source.SampleCoreMediumAsync(ct).ConfigureAwait(false);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            DateTimeOffset successUtc = DateTimeOffset.UtcNow;

            MonitorSnapshot published;
            lock (_stateLock)
            {
                _disks = med.Disks;
                _ports = med.Ports;
                _netIfs = med.NetIfs;
                _mediumDegraded = med.Degraded;
                _lastMediumTiming = new MonitorProviderTiming("medium_os", Math.Round(elapsedMs, 2), true);

                UpdateGroupFromDegradedLocked("Storage", "disk:", attemptUtc, successUtc, med.Degraded);
                UpdateGroupFromDegradedLocked("Ports", "ports:", attemptUtc, successUtc, med.Degraded);
                UpdateGroupFromDegradedLocked("Network", "net:", attemptUtc, successUtc, med.Degraded);

                published = BuildAndCommitSnapshotLocked();
            }

            OnAfterSnapshotLockedForTest?.Invoke("medium", published.Generation);
            NotifyMonotonic(published);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            MonitorSnapshot errSnap;
            lock (_stateLock)
            {
                _lastMediumTiming = new MonitorProviderTiming("medium_os", Math.Round(elapsedMs, 2), false, ex.Message);
                MarkGroupErrorLocked("Storage", attemptUtc, ex.Message);
                MarkGroupErrorLocked("Ports", attemptUtc, ex.Message);
                MarkGroupErrorLocked("Network", attemptUtc, ex.Message);
                errSnap = BuildAndCommitSnapshotLocked();
            }
            NotifyMonotonic(errSnap);
        }
        finally
        {
            SafeRelease(_mediumGate);
        }
    }

    private async Task ExecuteHardwareSampleAsync(CancellationToken ct)
    {
        if (_disposing) return;
        bool acquired = false;
        try { acquired = await _hardwareGate.WaitAsync(0, ct).ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        if (!acquired) return;

        long t0 = Stopwatch.GetTimestamp();
        DateTimeOffset attemptUtc = DateTimeOffset.UtcNow;
        try
        {
            MonitorHardwareSampleResult hw = await _source.SampleHardwareAsync(ct).ConfigureAwait(false);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            DateTimeOffset successUtc = DateTimeOffset.UtcNow;

            MonitorSnapshot published;
            lock (_stateLock)
            {
                _gpu = hw.Gpu;
                _thermal = hw.Thermal;
                _fan = hw.Fan;
                _power = hw.PowerMode;
                _hardwareDegraded = hw.Degraded;
                _lastHardwareTiming = new MonitorProviderTiming("hardware", Math.Round(elapsedMs, 2), true);

                UpdateGroupFromDegradedLocked("Gpu", "gpu:", attemptUtc, successUtc, hw.Degraded);
                UpdateGroupFromDegradedLocked("Thermal", "thermal:", attemptUtc, successUtc, hw.Degraded);
                UpdateGroupFromDegradedLocked("Fans", "fan:", attemptUtc, successUtc, hw.Degraded);
                UpdateGroupFromDegradedLocked("Power", "power:", attemptUtc, successUtc, hw.Degraded);

                published = BuildAndCommitSnapshotLocked();
            }

            OnAfterSnapshotLockedForTest?.Invoke("hardware", published.Generation);
            NotifyMonotonic(published);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            MonitorSnapshot errSnap;
            lock (_stateLock)
            {
                _lastHardwareTiming = new MonitorProviderTiming("hardware", Math.Round(elapsedMs, 2), false, ex.Message);
                MarkGroupErrorLocked("Gpu", attemptUtc, ex.Message);
                MarkGroupErrorLocked("Thermal", attemptUtc, ex.Message);
                MarkGroupErrorLocked("Fans", attemptUtc, ex.Message);
                MarkGroupErrorLocked("Power", attemptUtc, ex.Message);
                errSnap = BuildAndCommitSnapshotLocked();
            }
            NotifyMonotonic(errSnap);
        }
        finally
        {
            SafeRelease(_hardwareGate);
        }
    }

    private async Task ExecuteServicesSampleAsync(CancellationToken ct)
    {
        if (_disposing) return;
        bool acquired = false;
        try { acquired = await _servicesGate.WaitAsync(0, ct).ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        if (!acquired) return;

        long t0 = Stopwatch.GetTimestamp();
        DateTimeOffset attemptUtc = DateTimeOffset.UtcNow;
        try
        {
            var svc = await _source.SampleServicesAsync(ct).ConfigureAwait(false);
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            DateTimeOffset successUtc = DateTimeOffset.UtcNow;

            MonitorSnapshot published;
            lock (_stateLock)
            {
                _services = svc.Services;
                _servicesDegraded = svc.Degraded;
                _lastServicesTiming = new MonitorProviderTiming("services", Math.Round(elapsedMs, 2), true);
                UpdateGroupFromDegradedLocked("Services", "services:", attemptUtc, successUtc, svc.Degraded);

                published = BuildAndCommitSnapshotLocked();
            }

            OnAfterSnapshotLockedForTest?.Invoke("services", published.Generation);
            NotifyMonotonic(published);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            MonitorSnapshot errSnap;
            lock (_stateLock)
            {
                _lastServicesTiming = new MonitorProviderTiming("services", Math.Round(elapsedMs, 2), false, ex.Message);
                MarkGroupErrorLocked("Services", attemptUtc, ex.Message);
                errSnap = BuildAndCommitSnapshotLocked();
            }
            NotifyMonotonic(errSnap);
        }
        finally
        {
            SafeRelease(_servicesGate);
        }
    }

    private void UpdateGroupFromDegradedLocked(string group, string prefix, DateTimeOffset attemptUtc, DateTimeOffset successUtc, IReadOnlyList<string> degraded)
    {
        string? err = degraded.FirstOrDefault(d => d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (err is not null)
        {
            MarkGroupErrorLocked(group, attemptUtc, err);
        }
        else
        {
            _groupFreshness[group] = new(group, TelemetryGroupState.Fresh, attemptUtc, successUtc, null, _source.SourceProvenance);
        }
    }

    private void MarkGroupErrorLocked(string group, DateTimeOffset attemptUtc, string error)
    {
        DateTimeOffset? prevSuccess = _groupFreshness.TryGetValue(group, out var existing) ? existing.LastSucceededUtc : null;
        _groupFreshness[group] = new(group, TelemetryGroupState.Error, attemptUtc, prevSuccess, error, _source.SourceProvenance);
    }

    /// <summary>
    /// Atomically builds AND commits `_latest` inside `_stateLock` so no older generation can ever overwrite
    /// a newer generation (MON-03).
    /// </summary>
    private MonitorSnapshot BuildAndCommitSnapshotLocked()
    {
        long gen = ++_generation;
        var degraded = new List<string>();
        if (_accessDeniedCount > 0)
            degraded.Add($"protected_process_metadata_restricted:{_accessDeniedCount}");
        degraded.AddRange(_mediumDegraded);
        degraded.AddRange(_hardwareDegraded);
        degraded.AddRange(_servicesDegraded);

        string prov = _source.IsControlledFixture
            ? "CONTROLLED_FIXTURE"
            : (degraded.Count > 0 ? SystemObservationProvenance.Partial : _source.SourceProvenance);

        var freshnessCopy = new Dictionary<string, TelemetryGroupFreshness>(_groupFreshness, StringComparer.OrdinalIgnoreCase);

        var snap = new MonitorSnapshot(
            Generation: gen,
            ObservedAtUtc: DateTimeOffset.UtcNow,
            CpuTotalPercent: _cpuTotal,
            CpuHistory: _cpuHistory.ToArray(),
            MemoryUsedBytes: _memUsed,
            MemoryTotalBytes: _memTotal,
            MemoryUsedPercent: _memPct,
            MemoryHistory: _memHistory.ToArray(),
            TotalProcessCount: _totalProcCount,
            AccessDeniedProcessCount: _accessDeniedCount,
            Processes: _processes,
            Disks: _disks,
            Ports: _ports,
            NetworkInterfaces: _netIfs,
            Services: _services,
            Gpu: _gpu,
            Thermal: _thermal,
            Fan: _fan,
            PowerMode: _power,
            ProviderTimings: [_lastFastTiming, _lastMediumTiming, _lastHardwareTiming, _lastServicesTiming],
            DegradedReasons: degraded,
            Provenance: prov,
            IsControlledFixture: _source.IsControlledFixture,
            PerCoreCpuPercent: _perCoreCpu,
            CpuProvenance: _cpuProvenance,
            FastSamplingIntervalMs: _fastIntervalObservedMs,
            TotalThreadCount: _totalThreadCount,
            GroupFreshness: freshnessCopy);

        _latest = snap;
        return snap;
    }

    private void NotifyMonotonic(MonitorSnapshot published)
    {
        MonitorSnapshot? toNotify = null;
        lock (_notifyLock)
        {
            MonitorSnapshot newest = _latest;
            MonitorSnapshot candidate = newest.Generation >= published.Generation ? newest : published;
            if (candidate.Generation > _lastNotifiedGeneration)
            {
                _lastNotifiedGeneration = candidate.Generation;
                toNotify = candidate;
            }
        }

        if (toNotify is not null)
            SnapshotPublished?.Invoke(toNotify);
    }

    private static void SafeRelease(SemaphoreSlim gate)
    {
        try { gate.Release(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Safe deterministic shutdown (MON-06): cancels workers, awaits up to `_shutdownTimeout`,
    /// records exact `MonitorShutdownReport`, and NEVER disposes semaphores or CTS while any worker is still active.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _disposing = true;
        long t0 = Stopwatch.GetTimestamp();
        CancellationTokenSource? cts = Interlocked.Exchange(ref _cts, null);
        bool cancelRequested = false;
        var namedTasks = new List<(string Name, Task Task)>(4);

        if (cts is not null)
        {
            cancelRequested = true;
            try { cts.Cancel(); } catch { }
            if (_fastLoopTask is not null) namedTasks.Add(("fast", _fastLoopTask));
            if (_mediumLoopTask is not null) namedTasks.Add(("medium", _mediumLoopTask));
            if (_hardwareLoopTask is not null) namedTasks.Add(("hardware", _hardwareLoopTask));
            if (_servicesLoopTask is not null) namedTasks.Add(("services", _servicesLoopTask));
        }

        bool timedOut = false;
        if (namedTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(namedTasks.Select(x => x.Task)).WaitAsync(_shutdownTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                timedOut = true;
            }
            catch
            {
                // Worker exceptions are already observed inside each loop.
            }
        }

        var pending = namedTasks.Where(x => !x.Task.IsCompleted).Select(x => x.Name).ToArray();
        bool allStopped = pending.Length == 0;

        // Only dispose shared gates and CTS if ALL workers have verified termination (MON-06)
        if (allStopped)
        {
            cts?.Dispose();
            _fastGate.Dispose();
            _mediumGate.Dispose();
            _hardwareGate.Dispose();
            _servicesGate.Dispose();
        }

        LastShutdownReport = new MonitorShutdownReport(
            ShutdownCompleted: allStopped,
            ShutdownTimedOut: timedOut || !allStopped,
            WorkerCancellationRequested: cancelRequested,
            WorkerTerminationVerified: allStopped,
            PendingWorkers: pending,
            ElapsedMs: Math.Round(Stopwatch.GetElapsedTime(t0).TotalMilliseconds, 2));
    }
}
