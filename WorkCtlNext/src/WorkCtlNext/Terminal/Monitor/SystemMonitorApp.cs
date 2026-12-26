using System.Diagnostics;
using WorkCtlNext.Core;
using WorkCtlNext.Intelligence;
using WorkCtlNext.Providers;

namespace WorkCtlNext.Terminal.Monitor;

/// <summary>
/// Integrated interactive system monitor targeting up to 60 FPS (16.67 ms frame budget)
/// by decoupling line-differential VT rendering (DiffRenderer) and input handling from
/// bounded background telemetry sampling (MonitorSamplingCoordinator).
/// Reuses TerminalSession for alt-screen, cursor visibility, UTF-8, and Win32 console mode restoration,
/// and enables/disables SGR mouse tracking cleanly.
/// </summary>
public sealed class SystemMonitorApp
{
    public const double TargetFrameBudgetMs = 16.67;

    private readonly CapabilityDispatcher _dispatcher;
    private readonly ITerminalBackend _backend;
    private readonly DiffRenderer _renderer;
    private readonly IMonitorTelemetrySource _telemetrySource;
    private readonly MonitorSamplingCoordinator _sampler;
    private readonly MonitorStateController _state = new();
    private readonly bool _highContrast;
    private readonly bool _asciiOnly;
    private readonly int _targetFps;

    private readonly List<double> _frameSamplesMs = new(512);
    private readonly List<double> _inputLatencySamplesMs = new(256);
    private int _missedDeadlines;
    private volatile bool _dirty = true;
    private volatile bool _exitRequested;

    // Async inspection tracking (off render thread)
    private Task? _activeInspectTask;
    private int? _inspectingPid;

    public MonitorStateController State => _state;
    public DiffRenderer Renderer => _renderer;
    public MonitorSamplingCoordinator Sampler => _sampler;

    public SystemMonitorApp(
        CapabilityDispatcher dispatcher,
        ITerminalBackend? backend = null,
        IMonitorTelemetrySource? telemetrySource = null,
        int fastSampleIntervalMs = 250,
        int mediumSampleIntervalMs = 1000,
        int servicesSampleIntervalMs = 4000,
        bool highContrast = false,
        bool asciiOnly = false,
        int targetFps = 60)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _backend = backend ?? new WindowsTerminalBackend();
        _renderer = new DiffRenderer(_backend);
        _telemetrySource = telemetrySource ?? new LiveWorkCtlMonitorTelemetrySource(dispatcher.Telemetry);
        _sampler = new MonitorSamplingCoordinator(_telemetrySource, fastSampleIntervalMs, mediumSampleIntervalMs, servicesSampleIntervalMs);
        _highContrast = highContrast;
        _asciiOnly = asciiOnly;
        _targetFps = Math.Clamp(targetFps, 10, 60);

        _sampler.SnapshotPublished += _ => _dirty = true;
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default, int? maxFramesForTest = null)
    {
        using var session = new TerminalSession(_backend);
        session.Enter();

        // Enable SGR mouse tracking (button press/release + wheel) on interactive terminals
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

            while (!_exitRequested && !cancellationToken.IsCancellationRequested && !session.CancelRequested)
            {
                // 1. Drain pending keyboard / SGR mouse input immediately (non-blocking)
                while (_backend.KeyAvailable)
                {
                    long inputT0 = Stopwatch.GetTimestamp();
                    ConsoleKeyInfo key = _backend.ReadKey(intercept: true);
                    await HandleKeyAsync(key, cancellationToken).ConfigureAwait(false);
                    _dirty = true;

                    // Render immediately on user input for lowest input-to-visible latency
                    RenderIfNeeded(ref lastW, ref lastH, force: true);
                    double inputMs = Stopwatch.GetElapsedTime(inputT0).TotalMilliseconds;
                    if (_inputLatencySamplesMs.Count < 4096)
                        _inputLatencySamplesMs.Add(inputMs);

                    if (_exitRequested)
                        break;
                }

                if (_exitRequested)
                    break;

                // 2. Detect terminal resize
                int curW = _backend.WindowWidth;
                int curH = _backend.WindowHeight;
                if (curW != lastW || curH != lastH)
                {
                    _renderer.Invalidate();
                    _dirty = true;
                }

                // 3. Render only when dirty (no idle busy-loop redraws)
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
            // Unconditionally disable mouse tracking before TerminalSession restores alt-screen & cursor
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

    /// <summary>
    /// Renders a single frame directly (used for deterministic headless renderer microbenchmarks and tests).
    /// </summary>
    public double RenderSingleFrame(MonitorSnapshot? explicitSnapshot = null)
    {
        MonitorSnapshot snap = explicitSnapshot ?? _sampler.Current;
        int w = Math.Max(40, _backend.WindowWidth);
        int h = Math.Max(10, _backend.WindowHeight);
        int viewportRows = ComputeProcessViewportRows(h);

        long t0 = Stopwatch.GetTimestamp();
        _state.ApplySnapshot(snap, viewportRows);
        IReadOnlyList<string> lines = SystemMonitorRenderer.BuildFrame(
            snap, _state, w, h, _renderer.LastRenderMs, _highContrast, _asciiOnly);
        _renderer.Render(lines);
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

    public async Task HandleKeyAsync(ConsoleKeyInfo key, CancellationToken ct)
    {
        MonitorSnapshot snap = _sampler.Current;
        int viewportRows = ComputeProcessViewportRows(_backend.WindowHeight);

        // Handle SGR mouse escape sequences if emitted through ReadKey
        if (key.Key == ConsoleKey.Escape && _backend.KeyAvailable)
        {
            if (TryHandleSgrMouseEscape(snap, viewportRows))
                return;
        }

        if (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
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
                await HandleConfirmTerminateKeyAsync(key, snap, ct).ConfigureAwait(false);
                return;
            case MonitorInputMode.Search:
                HandleSearchKey(key, snap, viewportRows);
                return;
            case MonitorInputMode.Command:
                await HandleCommandModeKeyAsync(key, snap, ct).ConfigureAwait(false);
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
                if (_state.DetailsOpen) _state.ToggleDetails();
                else if (!string.IsNullOrEmpty(_state.SearchQuery)) _state.ClearSearch(snap, viewportRows);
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
                _state.JumpHome(viewportRows);
                TriggerDetailsRefreshIfOpen(ct);
                return;
            case ConsoleKey.End:
                _state.JumpEnd(viewportRows);
                TriggerDetailsRefreshIfOpen(ct);
                return;
            case ConsoleKey.Tab:
                _state.CycleTab(key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -1 : 1);
                if (_state.ActiveTab == MonitorViewTab.Services) _sampler.RequestServicesRefresh();
                return;
            case ConsoleKey.D1:
                _state.SetTab(MonitorViewTab.Processes);
                return;
            case ConsoleKey.D2:
                _state.SetTab(MonitorViewTab.System);
                return;
            case ConsoleKey.D3:
                _state.SetTab(MonitorViewTab.Ports);
                return;
            case ConsoleKey.D4:
                _state.SetTab(MonitorViewTab.Services);
                _sampler.RequestServicesRefresh();
                return;
            case ConsoleKey.D5:
                _state.SetTab(MonitorViewTab.Hardware);
                return;
            case ConsoleKey.F5:
                _state.ToggleTreeMode(snap, viewportRows);
                return;
            case ConsoleKey.F6:
                _state.CycleSort(snap, viewportRows);
                return;
            case ConsoleKey.F9:
                _state.BeginTerminateConfirmation(snap, force: false);
                return;
            case ConsoleKey.Enter:
                if (_state.ActiveTab == MonitorViewTab.Processes)
                {
                    if (_state.TreeMode) _state.ToggleSelectedTreeExpand(snap, viewportRows);
                    else
                    {
                        _state.ToggleDetails();
                        TriggerDetailsRefreshIfOpen(ct);
                    }
                }
                return;
            case ConsoleKey.Spacebar:
                if (_state.TreeMode) _state.ToggleSelectedTreeExpand(snap, viewportRows);
                return;
        }

        switch (key.KeyChar)
        {
            case 'j':
                _state.MoveSelection(1, viewportRows, snap);
                TriggerDetailsRefreshIfOpen(ct);
                break;
            case 'k':
                if (key.Modifiers == 0 && _state.ActiveTab == MonitorViewTab.Processes)
                {
                    // Vim-style 'k' moves up; Shift+K / F9 initiates confirmation-gated stop
                    _state.MoveSelection(-1, viewportRows, snap);
                    TriggerDetailsRefreshIfOpen(ct);
                }
                break;
            case 'K':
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
                _state.ToggleSortOrder(snap, viewportRows);
                break;
            case 't':
                _state.ToggleTreeMode(snap, viewportRows);
                break;
            case '+':
            case '=':
                _state.SetSelectedTreeExpanded(true, snap, viewportRows);
                break;
            case '-':
                _state.SetSelectedTreeExpanded(false, snap, viewportRows);
                break;
            case '*':
                _state.ToggleAllTreeExpanded(snap, viewportRows);
                break;
            case 'd':
                _state.ToggleDetails();
                TriggerDetailsRefreshIfOpen(ct);
                break;
            case 'P':
                _state.SetSort(MonitorSortField.Cpu, snap, viewportRows);
                break;
            case 'M':
                _state.SetSort(MonitorSortField.Memory, snap, viewportRows);
                break;
            case 'N':
                _state.SetSort(MonitorSortField.Pid, snap, viewportRows);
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

    private async Task HandleCommandModeKeyAsync(ConsoleKeyInfo key, MonitorSnapshot snap, CancellationToken ct)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            _state.ExitCommandMode();
            return;
        }
        if (key.Key == ConsoleKey.Tab)
        {
            _state.AcceptCommandGhost(_dispatcher, snap);
            return;
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (_state.CommandBuffer.Length > 0)
                _state.SetCommandBuffer(_state.CommandBuffer[..^1], _dispatcher, snap);
            return;
        }
        if (key.Key == ConsoleKey.Enter)
        {
            string cmd = _state.CommandBuffer.Trim();
            _state.ExitCommandMode();
            if (!string.IsNullOrWhiteSpace(cmd))
                await ExecuteNativeCommandAsync(cmd, snap, ct).ConfigureAwait(false);
            return;
        }
        if (!char.IsControl(key.KeyChar))
        {
            _state.SetCommandBuffer(_state.CommandBuffer + key.KeyChar, _dispatcher, snap);
        }
    }

    private async Task HandleConfirmTerminateKeyAsync(ConsoleKeyInfo key, MonitorSnapshot snap, CancellationToken ct)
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

        // Revalidate immediately against the latest snapshot before dispatch
        MonitorSnapshot latest = _sampler.Current;
        ProcessActionValidationResult validation = MonitorStateController.RevalidateProcessAction(binding, latest);
        if (!validation.IsValid)
        {
            _state.SetCommandResult($"Rejected ({validation.ReasonCode}): {validation.Message}");
            return;
        }

        // Step 1: SC.3 preview dispatch (Confirmed: false, DryRun: false) to validate policy and mint single-use ApprovalId + ApprovalToken
        string capId = force ? "proc.kill" : "proc.stop";
        DispatchOutcome previewOutcome = await _dispatcher.DispatchAsync(
            new CapabilityInvocationRequest(
                CapabilityId: capId,
                Pid: binding.Pid,
                Confirmed: false,
                DryRun: false,
                ExpectedCreationTimeUtcTicks: binding.CreationTimeUtcTicks,
                Caller: CallerSurface.HumanTui),
            ct).ConfigureAwait(false);

        if (previewOutcome.ExitCode != 0 || previewOutcome.Envelope.Data is not ProcessMutationResult previewRes)
        {
            _state.SetCommandResult($"Preview {capId} for PID {binding.Pid} blocked/failed (exit {previewOutcome.ExitCode}): {previewOutcome.Envelope.Error?.Message ?? "preview failed"}");
            return;
        }

        string? approvalId = previewRes.Authorization?.ApprovalId;
        string? approvalToken = previewRes.Authorization?.ApprovalToken;
        long? verifiedTicks = previewRes.Target?.CreationTimeUtcTicks ?? binding.CreationTimeUtcTicks;

        if (binding.CreationTimeUtcTicks > 0 && previewRes.Target?.CreationTimeUtcTicks is long liveTicks && liveTicks != binding.CreationTimeUtcTicks)
        {
            _state.SetCommandResult($"Rejected (PID_REUSED): PID {binding.Pid} creation timestamp changed during preview.");
            return;
        }

        if (string.IsNullOrWhiteSpace(approvalId) || string.IsNullOrWhiteSpace(approvalToken))
        {
            _state.SetCommandResult($"Preview {capId} for PID {binding.Pid} did not issue an SC.3 approval token ({previewRes.Status}): {previewRes.Message}");
            return;
        }

        // Step 2: SC.3 confirmed execution with revalidated identity + single-use ApprovalId/ApprovalToken
        DispatchOutcome outcome = await _dispatcher.DispatchAsync(
            new CapabilityInvocationRequest(
                CapabilityId: capId,
                Pid: binding.Pid,
                Confirmed: true,
                DryRun: false,
                ExpectedCreationTimeUtcTicks: verifiedTicks,
                ApprovalId: approvalId,
                ApprovalToken: approvalToken,
                Caller: CallerSurface.HumanTui),
            ct).ConfigureAwait(false);

        if (outcome.ExitCode == 0)
            _state.SetCommandResult($"Dispatched {capId} for PID {binding.Pid} ({binding.ExpectedName}) -- succeeded (exit 0).");
        else
            _state.SetCommandResult($"Dispatched {capId} for PID {binding.Pid} -- blocked/failed (exit {outcome.ExitCode}): {outcome.Envelope.Error?.Message ?? (outcome.Envelope.Ok ? "ok" : "error")}");
    }
    public async Task ExecuteNativeCommandAsync(string rawCommand, MonitorSnapshot snap, CancellationToken ct)
    {
        string normalized = rawCommand.Trim();
        if (normalized.StartsWith("workctl ", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[8..].Trim();

        string[] tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return;

        // Handle built-in monitor meta commands
        if (tokens[0].Equals("q", StringComparison.OrdinalIgnoreCase) || tokens[0].Equals("quit", StringComparison.OrdinalIgnoreCase))
        {
            _exitRequested = true;
            return;
        }

        SafeProcessEntry? sel = _state.GetSelectedProcess();
        int? pidArg = ParsePidArg(tokens) ?? sel?.Pid;
        int? portArg = ParsePortArg(tokens);

        string twoWord = tokens.Length >= 2 ? $"{tokens[0].ToLowerInvariant()} {tokens[1].ToLowerInvariant()}" : tokens[0].ToLowerInvariant();
        string? capId = twoWord switch
        {
            "proc inspect" => "proc.inspect",
            "proc tree" => "proc.tree",
            "proc list" => "proc.list",
            "proc top" => "proc.top",
            "proc stop" => "proc.stop",
            "proc kill" => "proc.kill",
            "port list" => "port.list",
            "port who" or "port inspect" => "port.who",
            "sys health" => "sys.health",
            "sys summary" => "sys.summary",
            "gpu status" => "gpu.status",
            "hardware fan" => "fan.status",
            "power mode" => "power.mode",
            "svc list" => "svc.list",
            "disk list" => "disk.list",
            _ => null
        };

        // Never allow silent mutation from ':' command mode without explicit confirmation flow
        if (capId is "proc.stop" or "proc.kill")
        {
            if (sel is not null && (pidArg is null || pidArg == sel.Pid))
            {
                _state.BeginTerminateConfirmation(snap, force: capId == "proc.kill");
                return;
            }
            _state.SetCommandResult($"Mutating '{twoWord}' requires selecting the target process and confirming interactively (zero silent mutations).");
            return;
        }

        if (capId is null)
        {
            // Reuse CommandOutcomeIntelligence + CommandCorrectionEngine for honest typo suggestions (insert-only, never auto-executes)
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
                TransientEvidenceSnippet: $"Unknown command '{normalized}'",
                Provenance: OutcomeEvidenceProvenance.StructuredProvider,
                StartedAtUtc: DateTimeOffset.UtcNow,
                CompletedAtUtc: DateTimeOffset.UtcNow,
                ElapsedMs: 1,
                ObservedCommandText: $"workctl {normalized}"));
            string? hint = assessment.Corrections?.FirstOrDefault()?.SuggestedCommand;
            _state.SetCommandResult(
                hint is not null
                    ? $"Unknown command '{normalized}'. Did you mean: {hint} (insert-only)?"
                    : $"Unknown monitor command '{normalized}'. Try: proc inspect, proc tree, port list, sys health, gpu status, hardware fan, power mode.",
                hint);
            return;
        }

        DispatchOutcome outcome = await _dispatcher.DispatchAsync(
            new CapabilityInvocationRequest(
                CapabilityId: capId,
                Pid: pidArg,
                Port: portArg,
                Caller: CallerSurface.HumanTui),
            ct).ConfigureAwait(false);

        if (capId == "proc.inspect" && outcome.ExitCode == 0 && outcome.Envelope.Data is SystemObservationEnvelope<SafeProcessInspectResult?> env)
        {
            _state.SetInspectedProcess(pidArg ?? 0, env.Data);
            if (!_state.DetailsOpen) _state.ToggleDetails();
        }
        else if (capId == "proc.tree")
        {
            if (!_state.TreeMode) _state.ToggleTreeMode(snap, ComputeProcessViewportRows(_backend.WindowHeight));
        }
        else if (capId is "port.list" or "port.who")
        {
            _state.SetTab(MonitorViewTab.Ports);
        }
        else if (capId is "gpu.status" or "fan.status" or "power.mode")
        {
            _state.SetTab(MonitorViewTab.Hardware);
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

        _state.SetCommandResult($"[{capId}] exit={outcome.ExitCode} status={(outcome.Envelope.Ok ? "ok" : "error")}");
    }

    private void TriggerDetailsRefreshIfOpen(CancellationToken ct)
    {
        if (!_state.DetailsOpen || _state.ActiveTab != MonitorViewTab.Processes)
            return;

        SafeProcessEntry? sel = _state.GetSelectedProcess();
        if (sel is null || _inspectingPid == sel.Pid)
            return;

        int pid = sel.Pid;
        _inspectingPid = pid;
        _activeInspectTask = Task.Run(async () =>
        {
            try
            {
                SafeProcessInspectResult? detail = await _telemetrySource.InspectProcessAsync(pid, ct).ConfigureAwait(false);
                _state.SetInspectedProcess(pid, detail);
                _dirty = true;
            }
            catch { }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Parses SGR 1006 mouse events (\x1b[&lt;Cb;Cx;CyM/m) for wheel scrolling, row click selection, and tab click switching.
    /// </summary>
    private bool TryHandleSgrMouseEscape(MonitorSnapshot snap, int viewportRows)
    {
        var chars = new List<char>(20);
        while (_backend.KeyAvailable && chars.Count < 24)
        {
            chars.Add(_backend.ReadKey(intercept: true).KeyChar);
            if (chars[^1] is 'M' or 'm')
                break;
        }
        string seq = new([.. chars]);
        if (!seq.StartsWith("[<", StringComparison.Ordinal) || (seq[^1] is not ('M' or 'm')))
            return false;

        string[] parts = seq[2..^1].Split(';');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], out int cb) ||
            !int.TryParse(parts[1], out int cx) ||
            !int.TryParse(parts[2], out int cy))
            return false;

        bool press = seq[^1] == 'M';
        if (!press) return true;

        // Wheel up (64) / Wheel down (65)
        if (cb == 64) { _state.MoveSelection(-3, viewportRows, snap); return true; }
        if (cb == 65) { _state.MoveSelection(3, viewportRows, snap); return true; }

        // Left click (0): Row 1 switches view tabs; Row >= 5 selects process row
        if (cb == 0)
        {
            if (cy == 1)
            {
                if (cx is >= 18 and <= 26) _state.SetTab(MonitorViewTab.Processes);
                else if (cx is >= 27 and <= 34) _state.SetTab(MonitorViewTab.System);
                else if (cx is >= 35 and <= 44) _state.SetTab(MonitorViewTab.Ports);
                else if (cx is >= 45 and <= 52) { _state.SetTab(MonitorViewTab.Services); _sampler.RequestServicesRefresh(); }
                else if (cx is >= 53 and <= 60) _state.SetTab(MonitorViewTab.Hardware);
                return true;
            }
            if (cy >= 5 && _state.ActiveTab == MonitorViewTab.Processes)
            {
                int clickedIdx = _state.ScrollOffset + (cy - 5);
                _state.SelectIndex(clickedIdx, viewportRows);
                return true;
            }
        }
        return true;
    }

    private static int? ParsePidArg(string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Equals("--pid", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length && int.TryParse(tokens[i + 1], out int p))
                return p;
            if (i >= 2 && int.TryParse(tokens[i], out int posPid))
                return posPid;
        }
        return null;
    }

    private static int? ParsePortArg(string[] tokens)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Equals("--port", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length && int.TryParse(tokens[i + 1], out int p))
                return p;
        }
        return null;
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
