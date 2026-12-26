using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Terminal.Monitor;

public sealed record SgrMouseEvent(int ButtonCode, int Col1Based, int Row1Based, bool IsPress);

/// <summary>
/// Stateful SGR 1006 mouse sequence parser (\x1b[&lt;Cb;Cx;CyM/m) that tolerates arbitrary
/// chunk fragmentation across ReadKey ticks without falsely swallowing standalone Escape keys (MON-09).
/// </summary>
public sealed class SgrMouseInputParser
{
    private readonly StringBuilder _buf = new(24);
    private bool _active;
    private int _idleTicks;

    public bool IsPending => _active;

    /// <summary>
    /// Feeds a key into the SGR parser. Returns:
    /// - Consumed = true, Event != null: complete mouse event parsed.
    /// - Consumed = true, Event == null: partial valid SGR prefix buffered, awaiting more chars.
    /// - Consumed = false: not an SGR mouse sequence; caller receives any buffered keys to replay.
    /// </summary>
    public (bool Consumed, SgrMouseEvent? Event, IReadOnlyList<ConsoleKeyInfo> ReplayKeys) Feed(ConsoleKeyInfo key)
    {
        _idleTicks = 0;
        if (!_active)
        {
            if (key.Key == ConsoleKey.Escape || key.KeyChar == '\u001b')
            {
                _active = true;
                _buf.Clear();
                _buf.Append('\u001b');
                return (true, null, []);
            }
            return (false, null, []);
        }

        char ch = key.KeyChar;
        if (_buf.Length == 1)
        {
            if (ch == '[')
            {
                _buf.Append(ch);
                return (true, null, []);
            }
            return AbortAndReplay(key);
        }

        if (_buf.Length == 2)
        {
            if (ch == '<')
            {
                _buf.Append(ch);
                return (true, null, []);
            }
            return AbortAndReplay(key);
        }

        if (ch is 'M' or 'm')
        {
            string body = _buf.ToString(3, _buf.Length - 3);
            _active = false;
            _buf.Clear();

            string[] parts = body.Split(';');
            if (parts.Length == 3 &&
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cb) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cx) &&
                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cy))
            {
                return (true, new SgrMouseEvent(cb, cx, cy, ch == 'M'), []);
            }
            return (true, null, []);
        }

        if ((char.IsDigit(ch) || ch == ';') && _buf.Length < 28)
        {
            _buf.Append(ch);
            return (true, null, []);
        }

        return AbortAndReplay(key);
    }

    /// <summary>
    /// Flushes a pending lone Escape key when no follow-up '[' arrived within the current tick.
    /// </summary>
    public bool TryFlushLoneEscape(out ConsoleKeyInfo escapeKey)
    {
        if (_active && _buf.Length == 1)
        {
            _active = false;
            _idleTicks = 0;
            _buf.Clear();
            escapeKey = new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false);
            return true;
        }
        escapeKey = default;
        return false;
    }

    /// <summary>
    /// Aborts and replays a truncated multi-byte escape prefix (e.g. partial CSI) after 2 idle ticks
    /// so the parser never wedges indefinitely awaiting bytes that will never arrive.
    /// </summary>
    public bool TryFlushStaleSequence(out IReadOnlyList<ConsoleKeyInfo> replayKeys)
    {
        if (_active && _buf.Length >= 2)
        {
            _idleTicks++;
            if (_idleTicks >= 2)
            {
                var replay = new List<ConsoleKeyInfo>(_buf.Length);
                for (int i = 0; i < _buf.Length; i++)
                {
                    char c = _buf[i];
                    replay.Add(c == '\u001b'
                        ? new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false)
                        : new ConsoleKeyInfo(c, 0, false, false, false));
                }
                _active = false;
                _idleTicks = 0;
                _buf.Clear();
                replayKeys = replay;
                return true;
            }
        }
        replayKeys = [];
        return false;
    }

    private (bool Consumed, SgrMouseEvent? Event, IReadOnlyList<ConsoleKeyInfo> ReplayKeys) AbortAndReplay(ConsoleKeyInfo currentKey)
    {
        var replay = new List<ConsoleKeyInfo>(_buf.Length + 1);
        for (int i = 0; i < _buf.Length; i++)
        {
            char c = _buf[i];
            replay.Add(c == '\u001b'
                ? new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false)
                : new ConsoleKeyInfo(c, 0, false, false, false));
        }
        replay.Add(currentKey);
        _active = false;
        _buf.Clear();
        return (false, null, replay);
    }
}

public enum BackgroundMutationLifecycleState
{
    Idle,
    OperationStillActive,
    CancellationRequested,
    DispatchNotAttempted,
    DispatchAttempted,
    OutcomeUnknown,
    OperationTerminated,
    ProcessExitVerified
}

/// <summary>
/// Integrated interactive system monitor targeting up to 60 FPS (16.67 ms frame budget)
/// by decoupling line-differential VT rendering (DiffRenderer) and input handling from
/// bounded background telemetry sampling (MonitorSamplingCoordinator).
/// Remediates MON-01, MON-02, MON-04, MON-05, MON-06, MON-08, MON-09, MON-10, MON-11, MON-14, QC-01, QC-02.
/// </summary>
public sealed class SystemMonitorApp
{
    public const double TargetFrameBudgetMs = 16.67;
    private const int MaxKeysPerFrameCoalesce = 16;

    private sealed record InspectionCompletion(ProcessIdentityKey Identity, long RequestGeneration, SafeProcessInspectResult? Detail);
    private sealed record CommandCompletion(
        string RawCommand,
        MonitorParsedCommand Parsed,
        DispatchOutcome? Outcome,
        string? ErrorMessage,
        bool WasCancelled,
        ProcessIdentityKey? TargetProcessIdentity = null,
        long InspectRequestGeneration = 0,
        string? PreformattedStatusMessage = null);

    private readonly CapabilityDispatcher _dispatcher;
    private readonly ITerminalBackend _backend;
    private readonly DiffRenderer _renderer;
    private readonly IMonitorTelemetrySource _telemetrySource;
    private readonly MonitorSamplingCoordinator _sampler;
    private readonly MonitorStateController _state = new();
    private readonly SgrMouseInputParser _mouseParser = new();
    private readonly bool _highContrast;
    private readonly bool _asciiOnly;
    private readonly int _targetFps;
    private readonly int _commandTimeoutMs;

    private readonly List<double> _frameSamplesMs = new(512);
    private readonly List<double> _inputLatencySamplesMs = new(256);
    private int _missedDeadlines;
    private volatile bool _dirty = true;
    private volatile bool _exitRequested;

    // UI-thread-drained async inspection state (MON-04)
    private readonly ConcurrentQueue<InspectionCompletion> _inspectionCompletions = new();
    private long _inspectRequestGen;
    private ProcessIdentityKey? _inFlightInspectIdentity;
    private CancellationTokenSource? _inspectCts;
    private Task? _activeInspectTask;

    // UI-thread-drained non-blocking bounded native command runner (MON-05)
    private readonly ConcurrentQueue<CommandCompletion> _commandCompletions = new();
    private CancellationTokenSource? _commandCts;
    private Task? _activeCommandTask;

    // Dedicated single-slot background mutation lifecycle ownership (QC-02)
    private CancellationTokenSource? _mutationCts;
    private Task? _activeMutationTask;
    private int _mutationSlotActive;
    private volatile BackgroundMutationLifecycleState _mutationLifecycleState = BackgroundMutationLifecycleState.Idle;

    // Last rendered frame with exact hit-region layout (MON-09)
    private MonitorRenderedFrame? _lastRenderedFrame;

    public MonitorStateController State => _state;
    public DiffRenderer Renderer => _renderer;
    public MonitorSamplingCoordinator Sampler => _sampler;
    public MonitorShutdownReport? LastShutdownReport => _sampler.LastShutdownReport;
    public MonitorRenderedFrame? LastRenderedFrame => _lastRenderedFrame;
    public BackgroundMutationLifecycleState MutationLifecycleState => _mutationLifecycleState;
    public bool IsMutationOperationActive => Volatile.Read(ref _mutationSlotActive) != 0;
    internal Func<CapabilityInvocationRequest, CancellationToken, Task<DispatchOutcome>>? DispatchOverrideForTest { get; set; }
    internal void DrainBackgroundCompletionsForTest() => DrainBackgroundCompletions();

    private Task<DispatchOutcome> DispatchCapabilityAsync(CapabilityInvocationRequest request, CancellationToken ct)
        => DispatchOverrideForTest is not null ? DispatchOverrideForTest(request, ct) : _dispatcher.DispatchAsync(request, ct);

    public SystemMonitorApp(
        CapabilityDispatcher dispatcher,
        ITerminalBackend? backend = null,
        IMonitorTelemetrySource? telemetrySource = null,
        int fastSampleIntervalMs = 250,
        int mediumSampleIntervalMs = 1000,
        int servicesSampleIntervalMs = 4000,
        bool highContrast = false,
        bool asciiOnly = false,
        int targetFps = 60,
        int commandTimeoutMs = 15000)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _backend = backend ?? new WindowsTerminalBackend();
        _renderer = new DiffRenderer(_backend);
        _telemetrySource = telemetrySource ?? new LiveWorkCtlMonitorTelemetrySource(dispatcher.Telemetry);
        _sampler = new MonitorSamplingCoordinator(
            _telemetrySource,
            fastSampleIntervalMs,
            mediumSampleIntervalMs,
            servicesSampleIntervalMs);
        _sampler.ActiveViewProvider = () => _state.ActiveTab;
        _highContrast = highContrast;
        _asciiOnly = asciiOnly;
        _targetFps = Math.Clamp(targetFps, 10, 60);
        _commandTimeoutMs = Math.Max(250, commandTimeoutMs);

        _sampler.SnapshotPublished += _ => _dirty = true;
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default, int? maxFramesForTest = null)
    {
        using var session = new TerminalSession(_backend);
        session.Enter();

        bool mouseEnabled = false;
        try
        {
            _backend.Write("\u001b[?1000h\u001b[?1006h");
            _backend.Flush();
            mouseEnabled = true;

            _sampler.Start(cancellationToken);

            int frameIntervalMs = Math.Max(1, (int)Math.Floor(1000.0 / _targetFps));
            using var frameTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(frameIntervalMs));
            int lastW = _backend.WindowWidth;
            int lastH = _backend.WindowHeight;
            int loopTicks = 0;

            // Render initial frame immediately before draining queued keys so fast headless sessions paint frame 0
            RenderIfNeeded(ref lastW, ref lastH, force: true);

            while (!_exitRequested && !cancellationToken.IsCancellationRequested && !session.CancelRequested)
            {
                // 1. Drain background inspection & command completions on UI loop (MON-04, MON-05)
                DrainBackgroundCompletions();

                // 2. Coalesce queued keyboard / SGR mouse input (up to MaxKeysPerFrameCoalesce per tick)
                int keysProcessed = 0;
                long inputT0 = Stopwatch.GetTimestamp();
                while (_backend.KeyAvailable && keysProcessed < MaxKeysPerFrameCoalesce && !_exitRequested)
                {
                    ConsoleKeyInfo key = _backend.ReadKey(intercept: true);
                    await HandleKeyAsync(key, cancellationToken, runCommandInBackground: true).ConfigureAwait(false);
                    keysProcessed++;
                }

                // If a lone Escape was buffered and no '[' followed immediately, flush it as normal Escape
                if (!_backend.KeyAvailable && _mouseParser.TryFlushLoneEscape(out ConsoleKeyInfo loneEsc))
                {
                    await HandleNormalOrModeKeyAsync(loneEsc, cancellationToken, runCommandInBackground: true).ConfigureAwait(false);
                    keysProcessed++;
                }
                else if (!_backend.KeyAvailable && _mouseParser.TryFlushStaleSequence(out var staleKeys))
                {
                    foreach (var sk in staleKeys)
                    {
                        await HandleNormalOrModeKeyAsync(sk, cancellationToken, runCommandInBackground: true).ConfigureAwait(false);
                        keysProcessed++;
                    }
                }

                if (keysProcessed > 0 && !_exitRequested)
                {
                    _dirty = true;
                    RenderIfNeeded(ref lastW, ref lastH, force: true);
                    double inputMs = Stopwatch.GetElapsedTime(inputT0).TotalMilliseconds;
                    if (_inputLatencySamplesMs.Count < 4096)
                        _inputLatencySamplesMs.Add(inputMs);
                }

                if (_exitRequested)
                    break;

                // 3. Detect terminal resize
                int curW = _backend.WindowWidth;
                int curH = _backend.WindowHeight;
                if (curW != lastW || curH != lastH)
                {
                    _renderer.Invalidate();
                    _dirty = true;
                }

                // 4. Render only when dirty (0-byte idle frames when unchanged)
                if (_dirty)
                {
                    RenderIfNeeded(ref lastW, ref lastH, force: false);
                }

                loopTicks++;
                if (maxFramesForTest.HasValue && loopTicks >= maxFramesForTest.Value)
                    break;

                try
                {
                    if (!await frameTimer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                        break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            return 0;
        }
        finally
        {
            // MON-06 / QC-02: Cancel & bound-wait background inspection, command, and mutation tasks cleanly
            CancelPendingInspection();
            CancelPendingCommand();
            CancelPendingMutation();
            await BoundWaitTaskAsync(_activeInspectTask, 500).ConfigureAwait(false);
            await BoundWaitTaskAsync(_activeCommandTask, 500).ConfigureAwait(false);
            await BoundWaitTaskAsync(_activeMutationTask, 500).ConfigureAwait(false);

            // MON-06: Unconditionally disable mouse tracking before TerminalSession restores alt-screen & cursor
            if (mouseEnabled)
            {
                try
                {
                    _backend.Write("\u001b[?1006l\u001b[?1000l");
                    _backend.Flush();
                }
                catch { }
            }

            await _sampler.DisposeAsync().ConfigureAwait(false);
        }
    }

    public double RenderSingleFrame(MonitorSnapshot? explicitSnapshot = null)
    {
        DrainBackgroundCompletions();
        MonitorSnapshot snap = explicitSnapshot ?? _sampler.Current;
        int w = Math.Max(1, _backend.WindowWidth);
        int h = Math.Max(1, _backend.WindowHeight);
        int viewportRows = ComputeProcessViewportRows(h);

        long t0 = Stopwatch.GetTimestamp();
        _state.ApplySnapshot(snap, viewportRows);
        MonitorRenderedFrame frame = SystemMonitorRenderer.BuildFrameWithLayout(
            snap, _state, w, h, _renderer.LastRenderMs, _highContrast, _asciiOnly);
        _lastRenderedFrame = frame;
        _renderer.Render(frame.Lines);
        double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        if (_frameSamplesMs.Count < 4096)
            _frameSamplesMs.Add(elapsedMs);
        if (elapsedMs > TargetFrameBudgetMs)
            _missedDeadlines++;

        return elapsedMs;
    }

    public MonitorPerformanceSummary GetPerformanceSummary()
    {
        double[] frames = _frameSamplesMs.ToArray();
        double[] inputs = _inputLatencySamplesMs.ToArray();
        double[] samples = _sampler.CopySamplingDurationsMs().ToArray();

        double fP50 = Percentile(frames, 50);
        double fP95 = Percentile(frames, 95);
        double fP99 = Percentile(frames, 99);
        double fMax = frames.Length > 0 ? frames.Max() : 0;
        double effectiveFps = fP50 > 0 ? Math.Min(60.0, Math.Round(1000.0 / Math.Max(1.0, fP50), 1)) : 0;

        return new MonitorPerformanceSummary(
            FramesRendered: _renderer.FramesRendered,
            SkippedNoOpFrames: _renderer.SkippedNoOpFrames,
            FrameSampleCount: frames.Length,
            FrameP50Ms: Math.Round(fP50, 3),
            FrameP95Ms: Math.Round(fP95, 3),
            FrameP99Ms: Math.Round(fP99, 3),
            FrameMaxMs: Math.Round(fMax, 3),
            Missed1667MsDeadlines: _missedDeadlines,
            EffectiveRenderFps: effectiveFps,
            InputSampleCount: inputs.Length,
            InputP50Ms: Math.Round(Percentile(inputs, 50), 3),
            InputP95Ms: Math.Round(Percentile(inputs, 95), 3),
            InputMaxMs: Math.Round(inputs.Length > 0 ? inputs.Max() : 0, 3),
            SampleCyclesCompleted: _sampler.SampleCyclesCompleted,
            SamplingP50Ms: Math.Round(Percentile(samples, 50), 3),
            SamplingMaxMs: Math.Round(samples.Length > 0 ? samples.Max() : 0, 3));
    }

    private void RenderIfNeeded(ref int lastW, ref int lastH, bool force)
    {
        if (!force && !_dirty)
            return;

        _dirty = false;
        lastW = _backend.WindowWidth;
        lastH = _backend.WindowHeight;
        RenderSingleFrame(_sampler.Current);
    }

    private int ComputeProcessViewportRows(int height)
    {
        int detailsHeight = (_state.ActiveTab == MonitorViewTab.Processes && _state.DetailsOpen && height >= 16) ? 4 : 0;
        return Math.Max(1, height - 6 - detailsHeight);
    }

    public Task HandleKeyAsync(ConsoleKeyInfo key, CancellationToken ct) =>
        HandleKeyAsync(key, ct, runCommandInBackground: false);

    internal async Task HandleKeyAsync(ConsoleKeyInfo key, CancellationToken ct, bool runCommandInBackground)
    {
        // MON-09: Stateful SGR mouse parser handles fragmented sequences across ticks
        var (consumed, mouseEvent, replayKeys) = _mouseParser.Feed(key);
        if (consumed)
        {
            if (mouseEvent is not null)
                HandleSgrMouseEvent(mouseEvent, _sampler.Current, ComputeProcessViewportRows(_backend.WindowHeight), ct);
            return;
        }

        if (replayKeys.Count > 0)
        {
            foreach (var rk in replayKeys)
                await HandleNormalOrModeKeyAsync(rk, ct, runCommandInBackground).ConfigureAwait(false);
            return;
        }

        await HandleNormalOrModeKeyAsync(key, ct, runCommandInBackground).ConfigureAwait(false);
    }

    private async Task HandleNormalOrModeKeyAsync(ConsoleKeyInfo key, CancellationToken ct, bool runCommandInBackground)
    {
        MonitorSnapshot snap = _sampler.Current;
        int viewportRows = ComputeProcessViewportRows(_backend.WindowHeight);

        if (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            // QC-02: Request cancellation on active mutation without prematurely releasing its slot or disposing CTS
            if (Volatile.Read(ref _mutationSlotActive) != 0)
            {
                _mutationLifecycleState = BackgroundMutationLifecycleState.CancellationRequested;
                CancelPendingMutation();
                _state.SetStatusBanner("Cancellation requested for active termination; waiting for operation to settle (mutation slot remains locked).");
                return;
            }
            // MON-05: Cancel running background command first before exiting
            if (_state.IsCommandRunning)
            {
                CancelPendingCommand();
                _state.SetCommandResult("Cancelled running native command.");
                return;
            }
            if (_state.InputMode != MonitorInputMode.Normal)
            {
                _state.CancelPendingAction();
                _state.ExitCommandMode();
                return;
            }
            _exitRequested = true;
            return;
        }

        switch (_state.InputMode)
        {
            case MonitorInputMode.ConfirmTerminate:
                await HandleConfirmTerminateKeyAsync(key, snap, ct, runCommandInBackground).ConfigureAwait(false);
                return;
            case MonitorInputMode.Search:
                HandleSearchKey(key, snap, viewportRows);
                return;
            case MonitorInputMode.Command:
                await HandleCommandModeKeyAsync(key, snap, ct, runCommandInBackground).ConfigureAwait(false);
                return;
        }

        // Normal Mode Navigation & Actions
        switch (key.Key)
        {
            case ConsoleKey.Q:
            case ConsoleKey.F10:
                _exitRequested = true;
                return;
            case ConsoleKey.Escape:
                if (_state.DetailsOpen)
                {
                    _state.CloseDetails();
                    CancelPendingInspection();
                }
                else if (!string.IsNullOrEmpty(_state.SearchQuery))
                {
                    _state.ClearSearch(snap, viewportRows);
                }
                return;
            case ConsoleKey.UpArrow:
                _state.MoveSelection(-1, viewportRows, snap);
                TriggerDetailsRefreshIfOpen(ct);
                return;
            case ConsoleKey.DownArrow:
                _state.MoveSelection(1, viewportRows, snap);
                TriggerDetailsRefreshIfOpen(ct);
                return;
            case ConsoleKey.PageUp:
                _state.MoveSelection(-Math.Max(1, viewportRows - 1), viewportRows, snap);
                TriggerDetailsRefreshIfOpen(ct);
                return;
            case ConsoleKey.PageDown:
                _state.MoveSelection(Math.Max(1, viewportRows - 1), viewportRows, snap);
                TriggerDetailsRefreshIfOpen(ct);
                return;
            case ConsoleKey.Home:
                _state.JumpHome(viewportRows, snap);
                TriggerDetailsRefreshIfOpen(ct);
                return;
            case ConsoleKey.End:
                _state.JumpEnd(viewportRows, snap);
                TriggerDetailsRefreshIfOpen(ct);
                return;
            case ConsoleKey.Tab:
                _state.CycleTab(key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -1 : 1);
                OnActiveTabChanged();
                return;
            case ConsoleKey.D1:
                _state.SetTab(MonitorViewTab.Processes);
                OnActiveTabChanged();
                return;
            case ConsoleKey.D2:
                _state.SetTab(MonitorViewTab.System);
                OnActiveTabChanged();
                return;
            case ConsoleKey.D3:
                _state.SetTab(MonitorViewTab.Ports);
                OnActiveTabChanged();
                return;
            case ConsoleKey.D4:
                _state.SetTab(MonitorViewTab.Services);
                OnActiveTabChanged();
                return;
            case ConsoleKey.D5:
                _state.SetTab(MonitorViewTab.Hardware);
                OnActiveTabChanged();
                return;
            case ConsoleKey.F2:
                // MON-11: Insert last deterministic correction into ':' command mode (insert-only, never auto-executes)
                _state.InsertLastCorrectionIntoCommandMode(_dispatcher, snap);
                return;
            case ConsoleKey.F5:
                if (_state.ActiveTab == MonitorViewTab.Processes)
                    _state.ToggleTreeMode(snap, viewportRows);
                return;
            case ConsoleKey.F6:
                _state.CycleSort(snap, viewportRows);
                return;
            case ConsoleKey.F9:
                // MON-02: Enforced active-view ownership (only Processes tab)
                _state.BeginTerminateConfirmation(snap, force: false);
                return;
            case ConsoleKey.Enter:
                HandleActiveViewEnter(snap, viewportRows, ct);
                return;
            case ConsoleKey.Spacebar:
                if (_state.ActiveTab == MonitorViewTab.Processes && _state.TreeMode)
                    _state.ToggleSelectedTreeExpand(snap, viewportRows);
                return;
        }

        switch (key.KeyChar)
        {
            case 'j':
                _state.MoveSelection(1, viewportRows, snap);
                TriggerDetailsRefreshIfOpen(ct);
                break;
            case 'k':
                // MON-10: Vim-style 'k' navigates up in ALL views
                _state.MoveSelection(-1, viewportRows, snap);
                TriggerDetailsRefreshIfOpen(ct);
                break;
            case 'K':
                // MON-02: Shift+K stop is active-view-owned (Processes only)
                _state.BeginTerminateConfirmation(snap, force: false);
                break;
            case '/':
                _state.EnterSearchMode();
                break;
            case ':':
                _state.EnterCommandMode(_dispatcher, snap);
                break;
            case 's':
                _state.CycleSort(snap, viewportRows);
                break;
            case 'r':
            case 'I':
                if (_state.ActiveTab == MonitorViewTab.Processes)
                    _state.ToggleSortOrder(snap, viewportRows);
                break;
            case 't':
                if (_state.ActiveTab == MonitorViewTab.Processes)
                    _state.ToggleTreeMode(snap, viewportRows);
                break;
            case '+':
            case '=':
                if (_state.ActiveTab == MonitorViewTab.Processes)
                    _state.SetSelectedTreeExpanded(true, snap, viewportRows);
                break;
            case '-':
                if (_state.ActiveTab == MonitorViewTab.Processes)
                    _state.SetSelectedTreeExpanded(false, snap, viewportRows);
                break;
            case '*':
                if (_state.ActiveTab == MonitorViewTab.Processes)
                    _state.ToggleAllTreeExpanded(snap, viewportRows);
                break;
            case 'd':
                HandleActiveViewInspect(snap, ct);
                break;
            case 'P':
                if (_state.ActiveTab == MonitorViewTab.Processes)
                    _state.SetSort(MonitorSortField.Cpu, snap, viewportRows);
                break;
            case 'M':
                if (_state.ActiveTab == MonitorViewTab.Processes)
                    _state.SetSort(MonitorSortField.Memory, snap, viewportRows);
                break;
            case 'N':
                if (_state.ActiveTab == MonitorViewTab.Processes)
                    _state.SetSort(MonitorSortField.Pid, snap, viewportRows);
                break;
        }
    }

    private void OnActiveTabChanged()
    {
        if (_state.ActiveTab != MonitorViewTab.Processes)
            CancelPendingInspection();
        if (_state.ActiveTab == MonitorViewTab.Services)
            _sampler.RequestServicesRefresh();
        if (_state.ActiveTab == MonitorViewTab.Hardware)
            _sampler.RequestHardwareRefresh();
    }

    private void HandleActiveViewEnter(MonitorSnapshot snap, int viewportRows, CancellationToken ct)
    {
        switch (_state.ActiveTab)
        {
            case MonitorViewTab.Processes:
                if (_state.TreeMode)
                {
                    _state.ToggleSelectedTreeExpand(snap, viewportRows);
                }
                else
                {
                    _state.ToggleDetails();
                    if (_state.DetailsOpen) TriggerDetailsRefreshIfOpen(ct);
                    else CancelPendingInspection();
                }
                break;
            default:
                HandleActiveViewInspect(snap, ct);
                break;
        }
    }

    private void HandleActiveViewInspect(MonitorSnapshot snap, CancellationToken ct)
    {
        switch (_state.ActiveTab)
        {
            case MonitorViewTab.Processes:
                _state.ToggleDetails();
                if (_state.DetailsOpen) TriggerDetailsRefreshIfOpen(ct);
                else CancelPendingInspection();
                break;
            case MonitorViewTab.Ports:
                if (_state.GetSelectedPort() is { } port)
                    _state.SetCommandResult($"Port {port.Protocol}/{port.LocalPort} ({port.LocalAddress}) owned by PID {port.OwningPid} ({port.ProcessName ?? "n/a"}) [{port.State ?? "n/a"}]");
                break;
            case MonitorViewTab.Services:
                if (_state.GetSelectedService() is { } svc)
                    _state.SetCommandResult($"Service {svc.ServiceName} ({svc.DisplayName}): State={svc.CurrentState}, Start={svc.StartType ?? "n/a"}, PID={(svc.ProcessId is > 0 ? svc.ProcessId.Value.ToString(CultureInfo.InvariantCulture) : "-")} [READ-ONLY]");
                break;
            case MonitorViewTab.System:
                string cpuStr = snap.CpuTotalPercent.HasValue ? $"{snap.CpuTotalPercent.Value:F1}%" : "n/a";
                string memStr = snap.MemoryUsedPercent.HasValue ? $"{snap.MemoryUsedPercent.Value:F1}%" : "n/a";
                _state.SetCommandResult($"System section {_state.SystemSectionIndex + 1}/{MonitorStateController.SystemSectionCount}: CPU={cpuStr} ({snap.CpuProvenance}), RAM={memStr}, Disks={snap.Disks.Count}, NICs={snap.NetworkInterfaces.Count}");
                break;
            case MonitorViewTab.Hardware:
                _state.SetCommandResult($"Hardware item {_state.HardwareItemIndex + 1}: WDDM GPU_WAKE_STATE_NOT_MEASURED; OEM fan/thermal LIVE_OEM_PROVIDER_NOT_CONNECTED; Power read-only.");
                break;
        }
    }

    private void HandleSearchKey(ConsoleKeyInfo key, MonitorSnapshot snap, int viewportRows)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            _state.ClearSearch(snap, viewportRows);
            return;
        }
        if (key.Key == ConsoleKey.Enter)
        {
            _state.ExitSearchKeepFilter();
            return;
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (_state.SearchQuery.Length > 0)
                _state.UpdateSearch(_state.SearchQuery[..^1], snap, viewportRows);
            return;
        }
        if (!char.IsControl(key.KeyChar))
        {
            _state.UpdateSearch(_state.SearchQuery + key.KeyChar, snap, viewportRows);
        }
    }

    private async Task HandleCommandModeKeyAsync(ConsoleKeyInfo key, MonitorSnapshot snap, CancellationToken ct, bool runCommandInBackground)
    {
        switch (key.Key)
        {
            case ConsoleKey.Escape:
                _state.ExitCommandMode();
                return;
            case ConsoleKey.Tab:
                _state.AcceptCommandGhost(_dispatcher, snap);
                return;
            case ConsoleKey.LeftArrow:
                _state.MoveCommandCursor(-1, _dispatcher, snap);
                return;
            case ConsoleKey.RightArrow:
                _state.MoveCommandCursor(1, _dispatcher, snap);
                return;
            case ConsoleKey.Home:
                _state.MoveCommandCursorHome(_dispatcher, snap);
                return;
            case ConsoleKey.End:
                _state.MoveCommandCursorEnd(_dispatcher, snap);
                return;
            case ConsoleKey.UpArrow:
                _state.CycleCommandCandidate(-1);
                return;
            case ConsoleKey.DownArrow:
                _state.CycleCommandCandidate(1);
                return;
            case ConsoleKey.Backspace:
                _state.DeleteCommandBackward(_dispatcher, snap);
                return;
            case ConsoleKey.Delete:
                _state.DeleteCommandForward(_dispatcher, snap);
                return;
            case ConsoleKey.Enter:
                string cmd = _state.CommandBuffer.Trim();
                _state.ExitCommandMode();
                if (!string.IsNullOrWhiteSpace(cmd))
                {
                    if (runCommandInBackground)
                        StartNativeCommandBackground(cmd, snap, ct);
                    else
                        await ExecuteNativeCommandAsync(cmd, snap, ct).ConfigureAwait(false);
                }
                return;
        }

        if (!char.IsControl(key.KeyChar))
        {
            _state.InsertCommandChar(key.KeyChar, _dispatcher, snap);
        }
    }

    private async Task HandleConfirmTerminateKeyAsync(ConsoleKeyInfo key, MonitorSnapshot snap, CancellationToken ct, bool runCommandInBackground)
    {
        if (key.KeyChar is not ('y' or 'Y'))
        {
            _state.CancelPendingAction();
            return;
        }

        ProcessActionBinding? binding = _state.PendingActionBinding;
        bool force = _state.PendingActionForce;
        _state.CancelPendingAction();

        if (binding is null)
            return;

        // Revalidate immediately against the latest snapshot before dispatch (MON-02, MON-07)
        MonitorSnapshot latest = _sampler.Current;
        ProcessActionValidationResult validation = MonitorStateController.RevalidateProcessAction(binding, latest);
        if (!validation.IsValid)
        {
            _state.SetCommandResult($"Rejected ({validation.ReasonCode}): {validation.Message}");
            return;
        }

        if (runCommandInBackground)
        {
            StartConfirmedTerminationBackground(binding, force, ct);
            return;
        }

        using var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cmdCts.CancelAfter(_commandTimeoutMs);
        string statusMessage = await ExecuteConfirmedTerminationCoreAsync(binding, force, cmdCts.Token).ConfigureAwait(false);
        _state.SetCommandResult(statusMessage);
    }

    /// <summary>
    /// Dispatches SC.3 confirmed termination (preview -> creation-time check -> approval token -> confirmed execution)
    /// off the UI/render loop with strict single-slot ownership and lifecycle tracking (QC-02).
    /// Zero automatic retries and zero automatic elevation.
    /// </summary>
    private void StartConfirmedTerminationBackground(ProcessActionBinding binding, bool force, CancellationToken ct)
    {
        string capId = force ? "proc.kill" : "proc.stop";
        if (Interlocked.CompareExchange(ref _mutationSlotActive, 1, 0) != 0)
        {
            _state.SetStatusBanner($"Mutation slot busy (state={_mutationLifecycleState}): wait for the active/unresolved termination to finish; zero concurrent mutations permitted.");
            return;
        }

        if (_state.IsCommandRunning)
        {
            Interlocked.Exchange(ref _mutationSlotActive, 0);
            _state.SetStatusBanner($"Command already running ('{_state.RunningCommandText}'). Press Ctrl+C to cancel it first.");
            return;
        }

        var mutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        mutCts.CancelAfter(_commandTimeoutMs);
        CancellationToken mutToken = mutCts.Token;
        _mutationCts = mutCts;
        _mutationLifecycleState = BackgroundMutationLifecycleState.OperationStillActive;
        string cmdLabel = $"{capId} --pid {binding.Pid}";
        var syntheticParsed = new MonitorParsedCommand(
            Status: MonitorCommandParseStatus.Ok,
            CapabilityId: capId,
            NormalizedText: cmdLabel,
            ExplicitPid: binding.Pid,
            ExplicitPort: null,
            TargetResolution: MonitorTargetResolutionKind.ExplicitArgument,
            ErrorMessage: null);
        _state.SetCommandRunning(cmdLabel);
        _dirty = true;

        _activeMutationTask = Task.Run(async () =>
        {
            try
            {
                string statusMessage = await ExecuteConfirmedTerminationCoreAsync(binding, force, mutToken).ConfigureAwait(false);
                _commandCompletions.Enqueue(new CommandCompletion(
                    cmdLabel,
                    syntheticParsed,
                    null,
                    null,
                    false,
                    PreformattedStatusMessage: statusMessage));
            }
            catch (Exception ex)
            {
                _mutationLifecycleState = BackgroundMutationLifecycleState.OperationTerminated;
                _commandCompletions.Enqueue(new CommandCompletion(
                    cmdLabel,
                    syntheticParsed,
                    null,
                    ex.Message,
                    false,
                    PreformattedStatusMessage: $"[{capId}] error for PID {binding.Pid}: {ex.Message}"));
            }
            finally
            {
                // Release mutation slot and dispose CTS ONLY after the worker finishes (never while active)
                Interlocked.CompareExchange(ref _mutationCts, null, mutCts);
                mutCts.Dispose();
                Interlocked.Exchange(ref _mutationSlotActive, 0);
                _dirty = true;
            }
        }, CancellationToken.None);
    }

    private async Task<string> ExecuteConfirmedTerminationCoreAsync(ProcessActionBinding binding, bool force, CancellationToken cmdToken)
    {
        string capId = force ? "proc.kill" : "proc.stop";
        bool confirmedDispatchStarted = false;
        try
        {
            DispatchOutcome previewOutcome = await DispatchCapabilityAsync(
                new CapabilityInvocationRequest(
                    CapabilityId: capId,
                    Pid: binding.Pid,
                    Confirmed: false,
                    DryRun: false,
                    ExpectedCreationTimeUtcTicks: binding.CreationTimeUtcTicks,
                    Caller: CallerSurface.HumanTui),
                cmdToken).ConfigureAwait(false);

            if (previewOutcome.ExitCode != 0 || previewOutcome.Envelope.Data is not ProcessMutationResult previewRes)
            {
                _mutationLifecycleState = BackgroundMutationLifecycleState.DispatchNotAttempted;
                return $"Preview {capId} for PID {binding.Pid} blocked/failed (exit {previewOutcome.ExitCode}): {previewOutcome.Envelope.Error?.Message ?? "preview failed"}";
            }

            string? approvalId = previewRes.Authorization?.ApprovalId;
            string? approvalToken = previewRes.Authorization?.ApprovalToken;
            long? livePreviewTicks = previewRes.Target?.CreationTimeUtcTicks;
            if (binding.CreationTimeUtcTicks <= 0 || livePreviewTicks is not long liveTicks || liveTicks <= 0)
            {
                _mutationLifecycleState = BackgroundMutationLifecycleState.DispatchNotAttempted;
                return $"Rejected (UNVERIFIED_CREATION_IDENTITY): PID {binding.Pid} creation timestamp unavailable during preview; zero mutations executed.";
            }

            if (liveTicks != binding.CreationTimeUtcTicks)
            {
                _mutationLifecycleState = BackgroundMutationLifecycleState.DispatchNotAttempted;
                return $"Rejected (PID_REUSED): PID {binding.Pid} creation timestamp changed during preview.";
            }

            if (string.IsNullOrWhiteSpace(approvalId) || string.IsNullOrWhiteSpace(approvalToken))
            {
                _mutationLifecycleState = BackgroundMutationLifecycleState.DispatchNotAttempted;
                return $"Preview {capId} for PID {binding.Pid} did not issue an SC.3 approval token ({previewRes.Status}): {previewRes.Message}";
            }

            confirmedDispatchStarted = true;
            _mutationLifecycleState = BackgroundMutationLifecycleState.DispatchAttempted;
            DispatchOutcome outcome = await DispatchCapabilityAsync(
                new CapabilityInvocationRequest(
                    CapabilityId: capId,
                    Pid: binding.Pid,
                    Confirmed: true,
                    DryRun: false,
                    ExpectedCreationTimeUtcTicks: liveTicks,
                    ApprovalId: approvalId,
                    ApprovalToken: approvalToken,
                    Caller: CallerSurface.HumanTui),
                cmdToken).ConfigureAwait(false);

            if (outcome.ExitCode == 0)
            {
                bool exitVerified = outcome.Envelope.Data is ProcessMutationResult mr && mr.ExitConfirmed == true;
                _mutationLifecycleState = exitVerified
                    ? BackgroundMutationLifecycleState.ProcessExitVerified
                    : BackgroundMutationLifecycleState.OperationTerminated;
                return $"Dispatched {capId} for PID {binding.Pid} ({binding.ExpectedName}) -- succeeded (exit 0{(exitVerified ? ", exit verified" : string.Empty)}).";
            }

            _mutationLifecycleState = BackgroundMutationLifecycleState.OperationTerminated;
            return $"Dispatched {capId} for PID {binding.Pid} -- blocked/failed (exit {outcome.ExitCode}): {outcome.Envelope.Error?.Message ?? (outcome.Envelope.Ok ? "ok" : "error")}";
        }
        catch (OperationCanceledException)
        {
            if (confirmedDispatchStarted)
            {
                _mutationLifecycleState = BackgroundMutationLifecycleState.OutcomeUnknown;
                return $"[{capId}] OUTCOME_UNKNOWN: confirmed termination for PID {binding.Pid} ({binding.ExpectedName}) was cancelled or timed out after dispatch started; inspect process state before retrying (zero automatic retries).";
            }
            _mutationLifecycleState = BackgroundMutationLifecycleState.DispatchNotAttempted;
            return $"[{capId}] cancelled before confirmed dispatch for PID {binding.Pid} ({binding.ExpectedName}); zero mutations executed.";
        }
        catch (Exception ex)
        {
            if (confirmedDispatchStarted)
            {
                _mutationLifecycleState = BackgroundMutationLifecycleState.OutcomeUnknown;
                return $"[{capId}] OUTCOME_UNKNOWN: provider/transport error after confirmed dispatch for PID {binding.Pid} ({binding.ExpectedName}): {ex.Message}; inspect process state before retrying (zero automatic retries).";
            }
            _mutationLifecycleState = BackgroundMutationLifecycleState.OperationTerminated;
            return $"[{capId}] error before confirmed dispatch for PID {binding.Pid}: {ex.Message}";
        }
    }

    /// <summary>
    /// Starts a native ':' command asynchronously off the render thread with bounded timeout &amp; Ctrl+C cancellation (MON-05).
    /// </summary>
    public void StartNativeCommandBackground(string rawCommand, MonitorSnapshot snap, CancellationToken ct)
    {
        if (TryHandleSynchronousCommandPreflight(rawCommand, snap, out MonitorParsedCommand parsed, out int? resolvedPid, out int? resolvedPort, out ProcessIdentityKey? resolvedInspectIdentity))
            return;

        if (_state.IsCommandRunning)
        {
            _state.SetCommandResult($"Command already running ('{_state.RunningCommandText}'). Press Ctrl+C to cancel it first.");
            return;
        }

        CancelPendingCommand();
        long inspectGen = parsed.CapabilityId == "proc.inspect" ? Interlocked.Increment(ref _inspectRequestGen) : 0;
        var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cmdCts.CancelAfter(_commandTimeoutMs);
        CancellationToken cmdToken = cmdCts.Token;
        _commandCts = cmdCts;
        _state.SetCommandRunning(parsed.NormalizedText);
        _dirty = true;

        _activeCommandTask = Task.Run(async () =>
        {
            try
            {
                DispatchOutcome outcome = await DispatchCapabilityAsync(
                    new CapabilityInvocationRequest(
                        CapabilityId: parsed.CapabilityId!,
                        Pid: resolvedPid,
                        Port: resolvedPort,
                        Caller: CallerSurface.HumanTui),
                    cmdToken).ConfigureAwait(false);
                _commandCompletions.Enqueue(new CommandCompletion(rawCommand, parsed, outcome, null, false, resolvedInspectIdentity, inspectGen));
            }
            catch (OperationCanceledException)
            {
                bool timedOut = !ct.IsCancellationRequested;
                _commandCompletions.Enqueue(new CommandCompletion(
                    rawCommand,
                    parsed,
                    null,
                    timedOut ? $"Command '{parsed.NormalizedText}' timed out or was cancelled." : "Command cancelled.",
                    true,
                    resolvedInspectIdentity,
                    inspectGen));
            }
            catch (Exception ex)
            {
                _commandCompletions.Enqueue(new CommandCompletion(rawCommand, parsed, null, ex.Message, false, resolvedInspectIdentity, inspectGen));
            }
            finally
            {
                Interlocked.CompareExchange(ref _commandCts, null, cmdCts);
                cmdCts.Dispose();
                _dirty = true;
            }
        }, CancellationToken.None);
    }

    public async Task ExecuteNativeCommandAsync(string rawCommand, MonitorSnapshot snap, CancellationToken ct)
    {
        if (TryHandleSynchronousCommandPreflight(rawCommand, snap, out MonitorParsedCommand parsed, out int? resolvedPid, out int? resolvedPort, out ProcessIdentityKey? resolvedInspectIdentity))
            return;

        long inspectGen = parsed.CapabilityId == "proc.inspect" ? Interlocked.Increment(ref _inspectRequestGen) : 0;
        using var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cmdCts.CancelAfter(_commandTimeoutMs);

        try
        {
            DispatchOutcome outcome = await DispatchCapabilityAsync(
                new CapabilityInvocationRequest(
                    CapabilityId: parsed.CapabilityId!,
                    Pid: resolvedPid,
                    Port: resolvedPort,
                    Caller: CallerSurface.HumanTui),
                cmdCts.Token).ConfigureAwait(false);
            ApplyCommandCompletion(new CommandCompletion(rawCommand, parsed, outcome, null, false, resolvedInspectIdentity, inspectGen), snap);
        }
        catch (OperationCanceledException)
        {
            ApplyCommandCompletion(new CommandCompletion(rawCommand, parsed, null, $"Command '{parsed.NormalizedText}' timed out or was cancelled.", true, resolvedInspectIdentity, inspectGen), snap);
        }
        catch (Exception ex)
        {
            ApplyCommandCompletion(new CommandCompletion(rawCommand, parsed, null, ex.Message, false, resolvedInspectIdentity, inspectGen), snap);
        }
    }

    private bool TryHandleSynchronousCommandPreflight(
        string rawCommand,
        MonitorSnapshot snap,
        out MonitorParsedCommand parsed,
        out int? resolvedPid,
        out int? resolvedPort,
        out ProcessIdentityKey? resolvedInspectIdentity)
    {
        resolvedPid = null;
        resolvedPort = null;
        resolvedInspectIdentity = null;

        // MON-01: Strict typed parsing -- invalid/ambiguous/unknown args NEVER fall back to selected process or port
        parsed = MonitorCommandParser.Parse(rawCommand);

        if (parsed.Status == MonitorCommandParseStatus.Empty)
            return true;

        if (parsed.Status == MonitorCommandParseStatus.BuiltInQuit)
        {
            _exitRequested = true;
            return true;
        }

        if (parsed.Status == MonitorCommandParseStatus.UnknownCommand)
        {
            var assessment = CommandOutcomeIntelligence.Assess(new CommandOutcomeClassificationInput(
                SessionId: "monitor",
                WorkspaceId: "monitor",
                ContextGeneration: snap.Generation,
                LifecycleState: CommandLifecycleState.Completed,
                KnownCatalogCommandId: null,
                ObservedSuccess: false,
                NativeExitCode: 2,
                PowerShellSucceeded: false,
                NonTerminatingErrorCount: 0,
                WasInterrupted: false,
                TransientEvidenceSnippet: $"Unknown command '{parsed.NormalizedText}'",
                Provenance: OutcomeEvidenceProvenance.StructuredProvider,
                StartedAtUtc: DateTimeOffset.UtcNow,
                CompletedAtUtc: DateTimeOffset.UtcNow,
                ElapsedMs: 1,
                ObservedCommandText: $"workctl {parsed.NormalizedText}"));
            string? hint = assessment.Corrections?.FirstOrDefault()?.SuggestedCommand;
            _state.SetCommandResult(
                hint is not null
                    ? $"Unknown command '{parsed.NormalizedText}'. Did you mean: {hint} (press F2 to insert, not executed)?"
                    : $"Unknown monitor command '{parsed.NormalizedText}'. Try: proc inspect, proc tree, port list, sys health, gpu status, hardware fan, power mode.",
                hint);
            return true;
        }

        if (parsed.Status != MonitorCommandParseStatus.Ok)
        {
            _state.SetCommandResult($"Rejected ({parsed.Status}): {parsed.ErrorMessage}");
            return true;
        }

        // Resolve target explicitly or via explicitly allowed omitted-target fallback
        if (parsed.CapabilityId is "proc.stop" or "proc.kill")
        {
            bool force = parsed.CapabilityId == "proc.kill";
            if (parsed.TargetResolution == MonitorTargetResolutionKind.OmittedFallbackAllowed)
            {
                if (_state.ActiveTab != MonitorViewTab.Processes)
                {
                    _state.SetCommandResult($"Rejected (WRONG_ACTIVE_VIEW): Omitting PID for '{parsed.CapabilityId}' requires the Processes view, or specify --pid <PID> explicitly.");
                    return true;
                }
                _state.BeginTerminateConfirmation(snap, force: force);
                return true;
            }

            // Explicit PID provided: locate exact process in current snapshot and open confirmation bound to it (never silent)
            int? explicitPid = parsed.ExplicitPid;
            SafeProcessEntry? explicitProc = snap.Processes.FirstOrDefault(p => p.Pid == explicitPid);
            if (explicitProc is null)
            {
                _state.SetCommandResult($"Rejected (PID_NOT_FOUND): PID {parsed.ExplicitPid} is not present in the current monitor snapshot.");
                return true;
            }

            if (snap.GroupFreshness is not null &&
                snap.GroupFreshness.TryGetValue("Processes", out var procFresh))
            {
                if (procFresh.State is TelemetryGroupState.Stale or TelemetryGroupState.Error)
                {
                    _state.SetCommandResult($"Rejected (TELEMETRY_STALE): Process telemetry is {procFresh.State}; refusing mutation for PID {explicitProc.Pid}.");
                    return true;
                }
                if (procFresh.LastSucceededUtc.HasValue &&
                    (DateTimeOffset.UtcNow - procFresh.LastSucceededUtc.Value).TotalSeconds > MonitorStateController.MaxProcessAgeSecondsForMutation)
                {
                    _state.SetCommandResult($"Rejected (STALE_PROCESS_OBSERVATION): Process telemetry age exceeds {MonitorStateController.MaxProcessAgeSecondsForMutation:F0}s limit; refusing mutation for PID {explicitProc.Pid}.");
                    return true;
                }
            }

            // Ensure Processes view and select exact target before confirmation
            _state.SetTab(MonitorViewTab.Processes);
            int idx = -1;
            var list = _state.TreeMode ? _state.VisibleTreeRows.Select(r => r.Entry).ToList() : _state.VisibleProcesses.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Pid == explicitProc.Pid) { idx = i; break; }
            }
            if (idx >= 0)
            {
                _state.SelectIndex(idx, ComputeProcessViewportRows(_backend.WindowHeight), snap);
                _state.BeginTerminateConfirmation(snap, force: force);
            }
            else
            {
                _state.SetCommandResult($"PID {explicitProc.Pid} ({explicitProc.Name}) is filtered out by active search; clear search to confirm interactively.");
            }
            return true;
        }

        if (parsed.CapabilityId == "proc.inspect")
        {
            if (parsed.TargetResolution == MonitorTargetResolutionKind.ExplicitArgument)
            {
                resolvedPid = parsed.ExplicitPid;
                if (resolvedPid.HasValue)
                {
                    int targetPid = resolvedPid.Value;
                    SafeProcessEntry? matched = snap.Processes.FirstOrDefault(p => p.Pid == targetPid);
                    resolvedInspectIdentity = matched is not null
                        ? MonitorStateController.ToIdentityKey(matched)
                        : new ProcessIdentityKey(targetPid, 0, string.Empty);
                }
            }
            else
            {
                SafeProcessEntry? sel = _state.ActiveTab == MonitorViewTab.Processes ? _state.GetSelectedProcess() : null;
                if (sel is not null)
                {
                    resolvedPid = sel.Pid;
                    resolvedInspectIdentity = MonitorStateController.ToIdentityKey(sel);
                }
            }

            if (!resolvedPid.HasValue || !resolvedInspectIdentity.HasValue)
            {
                _state.SetCommandResult("Rejected (NO_TARGET_PID): Select a process in the Processes view or specify a valid PID (e.g., proc inspect --pid 1234).");
                return true;
            }
        }
        else if (parsed.CapabilityId == "port.who")
        {
            if (parsed.TargetResolution == MonitorTargetResolutionKind.ExplicitArgument)
                resolvedPort = parsed.ExplicitPort;
            else
                resolvedPort = _state.GetSelectedPort()?.LocalPort;

            if (!resolvedPort.HasValue)
            {
                _state.SetCommandResult("Rejected (NO_TARGET_PORT): Select a port or specify a port number (e.g., port who 443).");
                return true;
            }
        }

        return false;
    }

    private void ApplyCommandCompletion(CommandCompletion comp, MonitorSnapshot snap)
    {
        if (_exitRequested)
            return;

        if (comp.PreformattedStatusMessage is not null)
        {
            _state.SetCommandResult(comp.PreformattedStatusMessage);
            return;
        }

        if (comp.Outcome is null)
        {
            _state.SetCommandResult($"[{comp.Parsed.CapabilityId}] {(comp.WasCancelled ? "cancelled" : "error")}: {comp.ErrorMessage}");
            return;
        }

        DispatchOutcome outcome = comp.Outcome;
        bool succeeded = outcome.ExitCode == 0 && outcome.Envelope.Ok;

        // MON-11: Never switch views on failed command dispatch
        if (!succeeded)
        {
            string errMsg = outcome.Envelope.Error?.Message ?? "command failed";
            _state.SetCommandResult($"[{comp.Parsed.CapabilityId}] failed (exit {outcome.ExitCode}): {errMsg}");
            return;
        }

        string capId = comp.Parsed.CapabilityId!;
        string detailSummary = FormatStructuredCommandSummary(capId, outcome.Envelope.Data);

        if (capId == "proc.inspect" && outcome.Envelope.Data is SystemObservationEnvelope<SafeProcessInspectResult?> env)
        {
            // QC-01: Bind strictly to dispatch-time ProcessIdentityKey + request generation; NEVER fall back to current selection.
            if (comp.TargetProcessIdentity is not { } targetId)
            {
                _state.SetCommandResult("[proc.inspect] discarded (MISSING_DISPATCH_IDENTITY): cannot attribute inspection payload.");
                return;
            }

            if (env.Data is null || env.Data.Pid != targetId.Pid)
            {
                _state.SetCommandResult($"[proc.inspect] discarded (PID_MISMATCH): expected PID {targetId.Pid}, got {env.Data?.Pid.ToString(CultureInfo.InvariantCulture) ?? "null"}.");
                return;
            }

            if (targetId.CreationTimeUtcTicks <= 0 || !env.Data.StartTimeUtc.HasValue)
            {
                _state.SetCommandResult($"[proc.inspect] discarded (UNVERIFIED_CREATION_IDENTITY): PID {targetId.Pid} creation identity unavailable.");
                return;
            }

            if (env.Data.StartTimeUtc.Value.UtcTicks != targetId.CreationTimeUtcTicks)
            {
                _state.SetCommandResult($"[proc.inspect] discarded (PID_REUSED): PID {targetId.Pid} creation timestamp changed between dispatch and completion.");
                return;
            }

            long latestGen = Volatile.Read(ref _inspectRequestGen);
            SafeProcessEntry? curSel = _state.ActiveTab == MonitorViewTab.Processes ? _state.GetSelectedProcess() : null;
            bool sameSel = curSel is not null && MonitorStateController.ToIdentityKey(curSel) == targetId;
            if (sameSel && comp.InspectRequestGeneration == latestGen && _state.TryApplyInspectedProcess(targetId, comp.InspectRequestGeneration, latestGen, env.Data))
            {
                if (!_state.DetailsOpen) _state.ToggleDetails();
            }
            else
            {
                string reason = !sameSel ? "selection changed" : "stale generation";
                _state.SetCommandResult($"[proc.inspect] exit={outcome.ExitCode} {detailSummary} ({reason}; details pane unchanged)");
                return;
            }
        }
        else if (capId == "proc.tree")
        {
            _state.SetTab(MonitorViewTab.Processes);
            if (!_state.TreeMode) _state.ToggleTreeMode(snap, ComputeProcessViewportRows(_backend.WindowHeight));
        }
        else if (capId is "port.list" or "port.who")
        {
            _state.SetTab(MonitorViewTab.Ports);
        }
        else if (capId is "gpu.status" or "fan.status" or "power.mode")
        {
            _state.SetTab(MonitorViewTab.Hardware);
            _sampler.RequestHardwareRefresh();
        }
        else if (capId is "sys.health" or "sys.summary" or "disk.list")
        {
            _state.SetTab(MonitorViewTab.System);
        }
        else if (capId == "svc.list")
        {
            _state.SetTab(MonitorViewTab.Services);
            _sampler.RequestServicesRefresh();
        }

        _state.SetCommandResult($"[{capId}] exit={outcome.ExitCode} {detailSummary}");
    }

    private static string FormatStructuredCommandSummary(string capId, object? data)
    {
        if (data is null) return "ok (exit 0)";

        return data switch
        {
            SystemObservationEnvelope<SafeProcessInspectResult?> p when p.Data is { } d =>
                $"PID {d.Pid} ({d.Name}), PPID={d.ParentPid?.ToString(CultureInfo.InvariantCulture) ?? "-"}, Children={d.ChildCount}, Protected={d.IsProtectedSystemProcess}",
            SystemObservationEnvelope<IReadOnlyList<PortEndpointObservation>> ports =>
                $"{ports.Data?.Count ?? 0} listening port endpoints observed",
            SystemObservationEnvelope<IReadOnlyList<WindowsServiceObservation>> svcs =>
                $"{svcs.Data?.Count ?? 0} Windows services observed (read-only)",
            SystemObservationEnvelope<GpuStatusObservationResult> gpu =>
                $"{gpu.Data?.Adapters?.Count ?? 0} WDDM GPU adapters (GPU_WAKE_STATE_NOT_MEASURED)",
            SystemObservationEnvelope<FanStatusObservation> fan =>
                $"Fan status={fan.Data?.CapabilityStatus ?? "n/a"}, live={fan.Data?.LiveReadableFanCount ?? 0}/{fan.Data?.FanCount ?? 0}",
            SystemObservationEnvelope<PowerModeStatusObservation> pm =>
                $"Supply={pm.Data?.SupplyState ?? "n/a"}, Effective={pm.Data?.EffectivePowerMode ?? "n/a"}",
            _ => "ok (exit 0)"
        };
    }

    private void DrainBackgroundCompletions()
    {
        long latestGen = Volatile.Read(ref _inspectRequestGen);
        while (_inspectionCompletions.TryDequeue(out var insp))
        {
            if (_state.TryApplyInspectedProcess(insp.Identity, insp.RequestGeneration, latestGen, insp.Detail))
                _dirty = true;
        }

        while (_commandCompletions.TryDequeue(out var comp))
        {
            ApplyCommandCompletion(comp, _sampler.Current);
            _dirty = true;
        }
    }

    private void TriggerDetailsRefreshIfOpen(CancellationToken ct)
    {
        if (!_state.DetailsOpen || _state.ActiveTab != MonitorViewTab.Processes)
            return;

        SafeProcessEntry? sel = _state.GetSelectedProcess();
        if (sel is null)
        {
            CancelPendingInspection();
            _state.ClearInspectedProcess();
            return;
        }

        ProcessIdentityKey identity = MonitorStateController.ToIdentityKey(sel);
        if (_inFlightInspectIdentity.HasValue && _inFlightInspectIdentity.Value == identity)
            return;

        CancelPendingInspection();
        long reqGen = Interlocked.Increment(ref _inspectRequestGen);
        _inFlightInspectIdentity = identity;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken inspectToken = cts.Token;
        _inspectCts = cts;

        _activeInspectTask = Task.Run(async () =>
        {
            try
            {
                SafeProcessInspectResult? detail = await _telemetrySource.InspectProcessAsync(identity.Pid, inspectToken).ConfigureAwait(false);
                if (!inspectToken.IsCancellationRequested)
                {
                    _inspectionCompletions.Enqueue(new InspectionCompletion(identity, reqGen, detail));
                    _dirty = true;
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                Interlocked.CompareExchange(ref _inspectCts, null, cts);
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void CancelPendingInspection()
    {
        _inFlightInspectIdentity = null;
        var cts = Interlocked.Exchange(ref _inspectCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }
    }

    private void CancelPendingCommand()
    {
        var cts = Interlocked.Exchange(ref _commandCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }
    }

    private void CancelPendingMutation()
    {
        var cts = Volatile.Read(ref _mutationCts);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }
    }

    private static async Task BoundWaitTaskAsync(Task? task, int timeoutMs)
    {
        if (task is null || task.IsCompleted)
            return;
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch { }
    }

    /// <summary>
    /// Dispatches parsed SGR mouse events against actual rendered hit regions (MON-09).
    /// </summary>
    private void HandleSgrMouseEvent(SgrMouseEvent ev, MonitorSnapshot snap, int viewportRows, CancellationToken ct)
    {
        if (!ev.IsPress || _state.InputMode != MonitorInputMode.Normal)
            return;

        // Wheel up (64) / Wheel down (65)
        if (ev.ButtonCode == 64)
        {
            _state.MoveSelection(-3, viewportRows, snap);
            TriggerDetailsRefreshIfOpen(ct);
            return;
        }
        if (ev.ButtonCode == 65)
        {
            _state.MoveSelection(3, viewportRows, snap);
            TriggerDetailsRefreshIfOpen(ct);
            return;
        }

        if (ev.ButtonCode != 0)
            return;

        // Ensure layout hit regions exist
        if (_lastRenderedFrame is null)
            RenderSingleFrame(snap);

        if (_lastRenderedFrame is null)
            return;

        foreach (var hit in _lastRenderedFrame.HitRegions)
        {
            if (ev.Row1Based == hit.Row1Based && ev.Col1Based >= hit.StartCol1Based && ev.Col1Based <= hit.EndCol1Based)
            {
                switch (hit.Kind)
                {
                    case MonitorHitKind.Tab when hit.Tab.HasValue:
                        _state.SetTab(hit.Tab.Value);
                        OnActiveTabChanged();
                        return;
                    case MonitorHitKind.SortColumn when hit.SortField.HasValue && _state.ActiveTab == MonitorViewTab.Processes:
                        _state.SetSort(hit.SortField.Value, snap, viewportRows);
                        return;
                    case MonitorHitKind.Row when hit.RowIndex.HasValue:
                        _state.SelectIndex(hit.RowIndex.Value, viewportRows, snap);
                        TriggerDetailsRefreshIfOpen(ct);
                        return;
                }
            }
        }
    }

    private static double Percentile(double[] values, double p)
    {
        if (values.Length == 0) return 0;
        Array.Sort(values);
        double idx = (p / 100.0) * (values.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        if (lo == hi) return values[lo];
        return values[lo] + (values[hi] - values[lo]) * (idx - lo);
    }
}
