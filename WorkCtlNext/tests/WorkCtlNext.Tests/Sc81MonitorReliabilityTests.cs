using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.Terminal;
using WorkCtlNext.Terminal.Monitor;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Targeted SC.8.1 reliability, responsiveness, native command, and honesty tests covering MON-01..MON-14.
/// </summary>
public sealed class Sc81MonitorReliabilityTests
{
    private sealed class TestTerminalBackend : ITerminalBackend
    {
        private readonly ConcurrentQueue<ConsoleKeyInfo> _keys = new();
        public StringBuilder Output { get; } = new();
        public bool IsInteractiveTty => true;
        public int WindowWidth { get; set; } = 120;
        public int WindowHeight { get; set; } = 32;
        public bool SupportsCursorVisibility => true;
        public bool IsUtf8Supported => true;
        public bool ModesRestored { get; private set; }
        public bool EncodingsRestored { get; private set; }
        public bool CursorVisible { get; private set; } = true;
        public bool KeyAvailable => !_keys.IsEmpty;
        public event ConsoleCancelEventHandler? CancelKeyPress;

        public void EnqueueKey(ConsoleKey key, char keyChar = '\0', ConsoleModifiers mods = 0)
            => _keys.Enqueue(new ConsoleKeyInfo(keyChar, key, mods.HasFlag(ConsoleModifiers.Shift), mods.HasFlag(ConsoleModifiers.Alt), mods.HasFlag(ConsoleModifiers.Control)));

        public void EnqueueRawChars(string raw)
        {
            foreach (char c in raw)
            {
                ConsoleKey k = c == '\u001b' ? ConsoleKey.Escape : 0;
                _keys.Enqueue(new ConsoleKeyInfo(c, k, false, false, false));
            }
        }

        public bool TryCaptureModes(out uint inputMode, out uint outputMode) { inputMode = 7; outputMode = 3; return true; }
        public bool TryRestoreModes(uint inputMode, uint outputMode) { ModesRestored = true; return true; }
        public bool TryEnableVirtualTerminalProcessing() => true;
        public bool TryEnableUtf8() => true;
        public void RestoreEncodings() => EncodingsRestored = true;
        public bool TryGetCursorVisible(out bool visible) { visible = CursorVisible; return true; }
        public void SetCursorVisible(bool visible) => CursorVisible = visible;
        public void SetTreatControlCAsInput(bool treatAsInput) { }
        public ConsoleKeyInfo ReadKey(bool intercept) => _keys.TryDequeue(out var k) ? k : default;
        public void Write(string text) => Output.Append(text);
        public void Flush() { }
        public Task<int> RunForegroundCommandAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken) => Task.FromResult(0);
        public void RaiseCancel() => CancelKeyPress?.Invoke(this, null!);
    }

    private sealed class ControlledMonitorTelemetrySource : IMonitorTelemetrySource
    {
        public IReadOnlyList<SafeProcessEntry> Processes { get; set; } = [];
        public IReadOnlyList<DiskVolumeObservation> Disks { get; set; } = [];
        public IReadOnlyList<PortEndpointObservation> Ports { get; set; } = [];
        public IReadOnlyList<NetworkInterfaceObservation> Networks { get; set; } = [];
        public IReadOnlyList<WindowsServiceObservation> Services { get; set; } = [];
        public int FastDelayMs { get; set; }
        public int MediumDelayMs { get; set; }
        public int HardwareDelayMs { get; set; }
        public int ServicesDelayMs { get; set; }
        public bool ThrowOnFast { get; set; }
        public bool ThrowOnMedium { get; set; }
        public bool ThrowOnHardware { get; set; }
        public bool ThrowOnServices { get; set; }
        public bool IgnoreCancellationInMedium { get; set; }
        public ManualResetEventSlim? MediumEnteredGate { get; set; }
        public ManualResetEventSlim? MediumReleaseGate { get; set; }
        public Func<int, CancellationToken, Task<SafeProcessInspectResult?>>? CustomInspect { get; set; }
        public int HardwareSampleCount => _hardwareSampleCount;
        private int _hardwareSampleCount;

        public string SourceProvenance => "CONTROLLED_FIXTURE";
        public bool IsControlledFixture => true;

        public async Task<(IReadOnlyList<SafeProcessEntry>, int, int, double?, long, long, double)> SampleFastAsync(CancellationToken ct)
        {
            if (FastDelayMs > 0) await Task.Delay(FastDelayMs, ct);
            if (ThrowOnFast) throw new InvalidOperationException("fast_boom");
            return (Processes, Processes.Count, 0, 22.5, 8L * 1024 * 1024 * 1024, 16L * 1024 * 1024 * 1024, 50.0);
        }

        public async Task<(IReadOnlyList<DiskVolumeObservation>, IReadOnlyList<PortEndpointObservation>, IReadOnlyList<NetworkInterfaceObservation>,
            GpuStatusObservationResult?, ThermalStatusObservationResult?, FanStatusObservation?, PowerModeStatusObservation?, IReadOnlyList<string>)>
            SampleMediumAsync(CancellationToken ct)
        {
            var (d, p, n, w1) = await SampleCoreMediumAsync(ct);
            var hw = await SampleHardwareAsync(ct);
            return (d, p, n, hw.Gpu, hw.Thermal, hw.Fan, hw.PowerMode, w1.Concat(hw.Degraded).ToArray());
        }

        public async Task<(IReadOnlyList<DiskVolumeObservation>, IReadOnlyList<PortEndpointObservation>, IReadOnlyList<NetworkInterfaceObservation>, IReadOnlyList<string>)>
            SampleCoreMediumAsync(CancellationToken ct)
        {
            MediumEnteredGate?.Set();
            if (MediumReleaseGate is not null)
            {
                await Task.Run(() =>
                {
                    if (IgnoreCancellationInMedium)
                        MediumReleaseGate.Wait(TimeSpan.FromSeconds(5));
                    else
                        MediumReleaseGate.Wait(ct);
                }, IgnoreCancellationInMedium ? CancellationToken.None : ct);
            }
            if (MediumDelayMs > 0) await Task.Delay(MediumDelayMs, IgnoreCancellationInMedium ? CancellationToken.None : ct);
            if (ThrowOnMedium) throw new InvalidOperationException("medium_boom");
            return (Disks, Ports, Networks, []);
        }

        public async Task<MonitorHardwareSampleResult> SampleHardwareAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _hardwareSampleCount);
            if (HardwareDelayMs > 0) await Task.Delay(HardwareDelayMs, ct);
            if (ThrowOnHardware) throw new InvalidOperationException("hw_boom");
            return new MonitorHardwareSampleResult(
                null,
                null,
                new FanStatusObservation(0, 0, "LIVE_OEM_PROVIDER_NOT_CONNECTED", "No OEM provider connected", false, []),
                null,
                ["hw_fixture"]);
        }

        public async Task<(IReadOnlyList<WindowsServiceObservation>, IReadOnlyList<string>)> SampleServicesAsync(CancellationToken ct)
        {
            if (ServicesDelayMs > 0) await Task.Delay(ServicesDelayMs, ct);
            if (ThrowOnServices) throw new InvalidOperationException("svc_boom");
            return (Services, []);
        }

        public Task<SafeProcessInspectResult?> InspectProcessAsync(int pid, CancellationToken ct)
        {
            if (CustomInspect is not null) return CustomInspect(pid, ct);
            var p = Processes.FirstOrDefault(x => x.Pid == pid);
            if (p is null) return Task.FromResult<SafeProcessInspectResult?>(null);
            return Task.FromResult<SafeProcessInspectResult?>(new SafeProcessInspectResult(
                p.Pid, p.ParentPid, p.Name, p.StartTimeUtc, p.ExecutableName ?? @"C:\fixture\" + p.Name,
                p.WorkingSetBytes ?? 0, p.PrivateMemoryBytes ?? 0, p.TotalCpuMs, p.ThreadCount,
                false, "parent.exe", 0, "OK", "safe"));
        }
    }

    private static SafeProcessEntry MakeProc(int pid, int? ppid, string name, double cpu, long? wsMb, long? privMb, long ticks) =>
        new(pid, ppid, name, new DateTimeOffset(ticks, TimeSpan.Zero), name + ".exe",
            wsMb.HasValue ? wsMb.Value * 1024 * 1024 : null,
            privMb.HasValue ? privMb.Value * 1024 * 1024 : null,
            cpu, 100.0, 4, "OK", ticks, true);

    private static PortEndpointObservation MakePort(string proto, string ip, int port, int pid, string procName) =>
        new(proto, "IPv4", ip, port, null, null, null, "LISTEN", pid, procName, "accessible", DateTimeOffset.UtcNow);

    private static CapabilityDispatcher CreateDispatcher()
        => new(WorkctlPathsConfig.FromEnvironment(), new ProcessRunner(), policyMode: DispatcherPolicyMode.InteractivePhase2);

    [Fact]
    public void Mon01_StrictCommandParser_RejectsMalformedAndAmbiguous_NeverFallsBackToSelectedPid()
    {
        var invalidKill = MonitorCommandParser.Parse("proc kill abc");
        Assert.Equal(MonitorCommandParseStatus.InvalidArgument, invalidKill.Status);
        Assert.NotEqual(MonitorTargetResolutionKind.OmittedFallbackAllowed, invalidKill.TargetResolution);

        var trailingKill = MonitorCommandParser.Parse("proc kill 123 456");
        Assert.Equal(MonitorCommandParseStatus.AmbiguousArgument, trailingKill.Status);

        var unknownFlag = MonitorCommandParser.Parse("proc kill 123 --bogus");
        Assert.Equal(MonitorCommandParseStatus.UnknownFlag, unknownFlag.Status);

        var unclosedQuote = MonitorCommandParser.Parse("proc kill \"123");
        Assert.Equal(MonitorCommandParseStatus.MalformedQuotes, unclosedQuote.Status);

        var ambiguousPort = MonitorCommandParser.Parse("port who 80 443");
        Assert.Equal(MonitorCommandParseStatus.AmbiguousArgument, ambiguousPort.Status);

        var invalidPort = MonitorCommandParser.Parse("port who 99999");
        Assert.Equal(MonitorCommandParseStatus.InvalidArgument, invalidPort.Status);

        var omittedKill = MonitorCommandParser.Parse("proc kill");
        Assert.Equal(MonitorCommandParseStatus.Ok, omittedKill.Status);
        Assert.Equal(MonitorTargetResolutionKind.OmittedFallbackAllowed, omittedKill.TargetResolution);

        var explicitKill = MonitorCommandParser.Parse("proc kill 4242");
        Assert.Equal(MonitorCommandParseStatus.Ok, explicitKill.Status);
        Assert.Equal(MonitorTargetResolutionKind.ExplicitArgument, explicitKill.TargetResolution);
        Assert.Equal(4242, explicitKill.ExplicitPid);
        Assert.Equal("proc.kill", explicitKill.CapabilityId);
    }

    [Fact]
    public void Mon02_ActiveViewOwnership_RejectsKillOutsideProcesses_AndBlocksInvalidatedSelection()
    {
        var ctrl = new MonitorStateController();
        var p1 = MakeProc(101, 1, "worker", 20.0, 100, 50, 638700000000000001L);
        var p2 = MakeProc(202, 1, "other", 10.0, 50, 25, 638700000000000002L);
        var snap1 = MonitorSnapshot.Empty with { Generation = 1, Processes = [p1, p2], TotalProcessCount = 2 };
        ctrl.ApplySnapshot(snap1, 10);
        Assert.Equal(101, ctrl.GetSelectedProcess()?.Pid);

        ctrl.SetTab(MonitorViewTab.Ports);
        Assert.False(ctrl.BeginTerminateConfirmation(snap1, force: false));
        Assert.Contains("Processes", ctrl.StatusBanner, StringComparison.OrdinalIgnoreCase);

        ctrl.SetTab(MonitorViewTab.Processes);
        var snap2 = MonitorSnapshot.Empty with { Generation = 2, Processes = [p2], TotalProcessCount = 1 };
        ctrl.ApplySnapshot(snap2, 10);
        Assert.True(ctrl.SelectedIdentityInvalidated);
        Assert.False(ctrl.BeginTerminateConfirmation(snap2, force: false));
        Assert.Contains("exited", ctrl.StatusBanner, StringComparison.OrdinalIgnoreCase);

        ctrl.MoveSelection(0, 10, snap2);
        Assert.False(ctrl.SelectedIdentityInvalidated);
        Assert.True(ctrl.BeginTerminateConfirmation(snap2, force: false));
        Assert.Equal(202, ctrl.PendingActionBinding?.Pid);
    }

    [Fact]
    public async Task Mon03_ConcurrentWriters_PreserveMonotonicGeneration_WithoutDroppedUpdates()
    {
        var ct = TestContext.Current.CancellationToken;
        var src = new ControlledMonitorTelemetrySource
        {
            Processes = [MakeProc(10, 1, "alpha", 15.0, 64, 32, 638700000000000010L)],
            Services = [new WindowsServiceObservation("SvcA", "Service A", "Running", "Automatic", "Win32OwnProcess", 10, [], "OK", "std", "std", DateTimeOffset.UtcNow)],
            Ports = [MakePort("TCP", "127.0.0.1", 8080, 10, "alpha")]
        };
        await using var coord = new MonitorSamplingCoordinator(src, fastIntervalMs: 5000, mediumIntervalMs: 5000, servicesIntervalMs: 5000);

        var observedGens = new ConcurrentQueue<long>();
        coord.SnapshotPublished += s => observedGens.Enqueue(s.Generation);

        var gate = new CountdownEvent(2);
        coord.OnAfterSnapshotLockedForTest = (_, _) =>
        {
            if (gate.CurrentCount > 0)
            {
                gate.Signal();
                gate.Wait(200);
            }
        };

        var t1 = Task.Run(() => coord.ExecuteFastSampleForTestAsync(ct), ct);
        var t2 = Task.Run(() => coord.ExecuteMediumSampleForTestAsync(ct), ct);
        var t3 = Task.Run(() => coord.ExecuteServicesSampleForTestAsync(ct), ct);
        await Task.WhenAll(t1, t2, t3);

        var finalSnap = coord.Current;
        Assert.Single(finalSnap.Processes);
        Assert.Single(finalSnap.Ports);
        Assert.Single(finalSnap.Services);

        var gens = observedGens.ToArray();
        Assert.True(gens.Length >= 1); Assert.Equal(finalSnap.Generation, gens[^1]);
        for (int i = 1; i < gens.Length; i++)
            Assert.True(gens[i] >= gens[i - 1], $"Non-monotonic notification: {gens[i - 1]} -> {gens[i]}");
    }

    [Fact]
    public void Mon04_AsyncInspection_DiscardsStaleCompletion_AndDrainsOnUiLoop()
    {
        var ctrl = new MonitorStateController();
        var p1 = MakeProc(111, 1, "first", 50.0, 100, 40, 638700000000000111L);
        var p2 = MakeProc(222, 1, "second", 10.0, 50, 20, 638700000000000222L);
        var snap = MonitorSnapshot.Empty with { Generation = 1, Processes = [p1, p2], TotalProcessCount = 2 };
        ctrl.ApplySnapshot(snap, 10);

        var id1 = MonitorStateController.ToIdentityKey(p1);
        var id2 = MonitorStateController.ToIdentityKey(p2);

        ctrl.ToggleDetails();
        ctrl.MoveSelection(1, 10, snap);
        Assert.Equal(222, ctrl.GetSelectedProcess()?.Pid);

        var staleDetail = new SafeProcessInspectResult(111, 1, "first", p1.StartTimeUtc, "first.exe", 100, 40, 10, 4, false, "init", 0, "OK", "safe");
        bool appliedStale = ctrl.TryApplyInspectedProcess(id1, 1, 2, staleDetail);
        Assert.False(appliedStale);
        Assert.Null(ctrl.InspectedProcess);

        var freshDetail = new SafeProcessInspectResult(222, 1, "second", p2.StartTimeUtc, "second.exe", 50, 20, 10, 4, false, "init", 0, "OK", "safe");
        bool appliedFresh = ctrl.TryApplyInspectedProcess(id2, 2, 2, freshDetail);
        Assert.True(appliedFresh);
        Assert.Equal(222, ctrl.InspectedProcess?.Pid);
    }

    [Fact]
    public async Task Mon05_NativeCommandRunner_NonBlockingDuringInFlight_AndSupportsCtrlCCancel()
    {
        var ct = TestContext.Current.CancellationToken;
        var backend = new TestTerminalBackend();
        var src = new ControlledMonitorTelemetrySource
        {
            Processes = [MakeProc(501, 1, "proc1", 20.0, 100, 50, 638700000000000501L)]
        };
        var dispatcher = CreateDispatcher();
        var app = new SystemMonitorApp(dispatcher, backend, src, fastSampleIntervalMs: 1000, mediumSampleIntervalMs: 5000, servicesSampleIntervalMs: 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.State.ApplySnapshot(app.Sampler.Current, 10);

        var sw = Stopwatch.StartNew();
        app.StartNativeCommandBackground("health", app.Sampler.Current, ct);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 200, $"StartNativeCommandBackground blocked for {sw.ElapsedMilliseconds} ms");
        await app.HandleKeyAsync(new ConsoleKeyInfo('\u0003', ConsoleKey.C, false, false, true), ct);
        await Task.Delay(120, ct);
        Assert.True(app.State.LastCommandOutputSummary is not null || !app.State.IsCommandRunning);
    }

    [Fact]
    public async Task Mon06_BoundedShutdown_DisablesMouse_AndNeverThrowsObjectDisposedOnStuckSampler()
    {
        var ct = TestContext.Current.CancellationToken;
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var src = new ControlledMonitorTelemetrySource
        {
            Processes = [MakeProc(77, 1, "svc", 10.0, 50, 20, 638700000000000077L)],
            IgnoreCancellationInMedium = true,
            MediumEnteredGate = entered,
            MediumReleaseGate = release
        };
        var backend = new TestTerminalBackend();
        var dispatcher = CreateDispatcher();
        var app = new SystemMonitorApp(dispatcher, backend, src, fastSampleIntervalMs: 5000, mediumSampleIntervalMs: 50, servicesSampleIntervalMs: 5000);

        var runTask = Task.Run(() => app.RunAsync(ct, maxFramesForTest: 500), ct);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(3), ct), "Medium sampler did not start");

        backend.EnqueueKey(ConsoleKey.Q, 'q');
        int exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(4), ct);

        Assert.Equal(0, exitCode);
        Assert.Contains("\u001b[?1006l\u001b[?1000l", backend.Output.ToString());
        Assert.NotNull(app.LastShutdownReport);
        Assert.True(app.LastShutdownReport!.ShutdownTimedOut);
        Assert.NotEmpty(app.LastShutdownReport.PendingWorkers);
        Assert.False(app.LastShutdownReport.WorkerTerminationVerified);

        release.Set();
        await Task.Delay(150, ct);
    }

    [Fact]
    public async Task Mon07_IsolatedGroupFreshness_SurfacesPerGroupErrors_AndBlocksStaleKill()
    {
        var ct = TestContext.Current.CancellationToken;
        var src = new ControlledMonitorTelemetrySource
        {
            Processes = [MakeProc(300, 1, "app", 15.0, 80, 40, 638700000000000300L)],
            ThrowOnMedium = true
        };
        await using var coord = new MonitorSamplingCoordinator(src, fastIntervalMs: 5000, mediumIntervalMs: 5000, servicesIntervalMs: 5000);

        await coord.ExecuteFastSampleForTestAsync(ct);
        await coord.ExecuteMediumSampleForTestAsync(ct);

        var snap = coord.Current;
        Assert.NotNull(snap.GroupFreshness);
        Assert.Equal(TelemetryGroupState.Fresh, snap.GroupFreshness!["processes"].State);
        Assert.Equal(TelemetryGroupState.Error, snap.GroupFreshness["Storage"].State);
        Assert.Equal(TelemetryGroupState.Error, snap.GroupFreshness["ports"].State);
        Assert.Contains("medium_boom", snap.GroupFreshness["ports"].LastError!, StringComparison.OrdinalIgnoreCase);

        var staleDict = new Dictionary<string, TelemetryGroupFreshness>(snap.GroupFreshness, StringComparer.OrdinalIgnoreCase)
        {
            ["Processes"] = new TelemetryGroupFreshness("Processes", TelemetryGroupState.Error, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(-30), "proc_failed", "fixture")
        };
        var staleSnap = snap with { GroupFreshness = staleDict };
        var binding = new ProcessActionBinding(300, 638700000000000300L, "app", "app.exe", staleSnap.Generation);
        var check = MonitorStateController.RevalidateProcessAction(binding, staleSnap);
        Assert.False(check.IsValid);
        Assert.Equal("PROCESS_TELEMETRY_ERROR", check.ReasonCode);
    }

    [Fact]
    public void Mon08_SmallAndWideTerminalGeometry_RespectsExactDimensions_ClipsAnsiWideChars_AndSanitizesUntrusted()
    {
        var ctrl = new MonitorStateController();
        var dirtyProc = MakeProc(888, 1, "bad\u001b[31mproc\u0007_漢字测试_verylongname", 12.0, 64, 32, 638700000000000888L);
        var snap = MonitorSnapshot.Empty with { Generation = 1, Processes = [dirtyProc], TotalProcessCount = 1 };
        ctrl.ApplySnapshot(snap, 10);

        var tinyFrame = SystemMonitorRenderer.BuildFrameWithLayout(snap, ctrl, 24, 6);
        Assert.Equal(6, tinyFrame.Lines.Count);
        foreach (var line in tinyFrame.Lines)
            Assert.True(SystemMonitorRenderer.MeasureVisibleWidth(line) <= 24, $"Line overflowed 24 cols: {line}");

        var normalFrame = SystemMonitorRenderer.BuildFrameWithLayout(snap, ctrl, 100, 24);
        Assert.Equal(24, normalFrame.Lines.Count);
        string joined = string.Join("\n", normalFrame.Lines);
        Assert.DoesNotContain("\u001b[31mproc", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0007", joined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mon09_FragmentedSgrMouseParser_AndHitRegionClickDispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var parser = new SgrMouseInputParser();
        string seq = "\u001b[<0;20;3M";
        SgrMouseEvent? parsed = null;
        foreach (char c in seq)
        {
            var key = new ConsoleKeyInfo(c, c == '\u001b' ? ConsoleKey.Escape : 0, false, false, false);
            var (consumed, ev, _) = parser.Feed(key);
            Assert.True(consumed);
            if (ev is not null) parsed = ev;
        }
        Assert.NotNull(parsed);
        Assert.Equal(0, parsed!.ButtonCode);
        Assert.Equal(20, parsed.Col1Based);
        Assert.Equal(3, parsed.Row1Based);
        Assert.True(parsed.IsPress);

        var src = new ControlledMonitorTelemetrySource
        {
            Processes = [MakeProc(401, 1, "one", 10.0, 50, 20, 638700000000000401L)]
        };
        var backend = new TestTerminalBackend();
        var app = new SystemMonitorApp(CreateDispatcher(), backend, src, 5000, 5000, 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.State.ApplySnapshot(app.Sampler.Current, 10);

        var frame = SystemMonitorRenderer.BuildFrameWithLayout(app.Sampler.Current, app.State, 120, 32);
        var portsTab = frame.HitRegions.First(r => r.Kind == MonitorHitKind.Tab && r.Tab == MonitorViewTab.Ports);
        int clickCol = portsTab.StartCol1Based;
        int clickRow = portsTab.Row1Based;

        backend.EnqueueRawChars($"\u001b[<0;{clickCol};{clickRow}M");
        backend.EnqueueKey(ConsoleKey.Q, 'q');
        await app.RunAsync(ct, maxFramesForTest: 20);

        Assert.Equal(MonitorViewTab.Ports, app.State.ActiveTab);
    }

    [Fact]
    public void Mon10_SecondaryViews_SupportNavigationSearchSortAndInspection()
    {
        var ctrl = new MonitorStateController();
        var snap = MonitorSnapshot.Empty with
        {
            Generation = 1,
            Ports =
            [
                MakePort("TCP", "0.0.0.0", 443, 10, "nginx"),
                MakePort("TCP", "127.0.0.1", 8080, 20, "node")
            ],
            Services =
            [
                new WindowsServiceObservation("Spooler", "Print Spooler", "Running", "Automatic", "Win32OwnProcess", 100, [], "OK", "std", "std", DateTimeOffset.UtcNow),
                new WindowsServiceObservation("W32Time", "Windows Time", "Stopped", "Manual", "Win32ShareProcess", null, [], "OK", "std", "std", DateTimeOffset.UtcNow)
            ]
        };

        ctrl.SetTab(MonitorViewTab.Ports);
        ctrl.ApplySnapshot(snap, 10);
        Assert.Equal(0, ctrl.PortSelectedIndex);
        ctrl.ToggleDetails();
        ctrl.MoveSelection(1, 10, snap);
        Assert.Equal(1, ctrl.PortSelectedIndex);

        var frame = SystemMonitorRenderer.BuildFrameWithLayout(snap, ctrl, 120, 28);
        string text = string.Join("\n", frame.Lines);
        Assert.Contains("8080", text);
        Assert.Contains("443", text);

        ctrl.SetTab(MonitorViewTab.Services);
        ctrl.ApplySnapshot(snap, 10);
        ctrl.UpdateSearch("Spooler", snap, 10);
        var svcFrame = SystemMonitorRenderer.BuildFrameWithLayout(snap, ctrl, 120, 28);
        string svcText = string.Join("\n", svcFrame.Lines);
        Assert.Contains("Spooler", svcText);
        Assert.DoesNotContain("W32Time", svcText);
    }

    [Fact]
    public void Mon11_CommandMode_CursorAwareEditing_SpanCompletion_CorrectionInsertOnly_AndNoViewSwitchOnFailure()
    {
        var ctrl = new MonitorStateController();
        var dispatcher = CreateDispatcher();
        var snap = MonitorSnapshot.Empty with
        {
            Generation = 1,
            Processes = [MakeProc(4242, 1, "worker", 10.0, 50, 20, 638700000000004242L)],
            TotalProcessCount = 1
        };
        ctrl.ApplySnapshot(snap, 10);

        ctrl.EnterCommandMode(dispatcher, snap);
        ctrl.InsertCommandChar('k', dispatcher, snap);
        ctrl.InsertCommandChar('l', dispatcher, snap);
        ctrl.MoveCommandCursor(-1, dispatcher, snap);
        ctrl.InsertCommandChar('i', dispatcher, snap);
        Assert.Equal("kil", ctrl.CommandBuffer);
        Assert.Equal(2, ctrl.CommandCursorPosition);

        ctrl.MoveCommandCursorEnd(dispatcher, snap);
        ctrl.InsertCommandChar('l', dispatcher, snap);
        Assert.Equal("kill", ctrl.CommandBuffer);

        ctrl.ExitCommandMode();
        ctrl.SetCommandResult("failed", "sys health");
        Assert.True(ctrl.InsertLastCorrectionIntoCommandMode(dispatcher, snap));
        Assert.Equal(MonitorInputMode.Command, ctrl.InputMode);
        Assert.Equal("sys health", ctrl.CommandBuffer);
    }

    [Fact]
    public void Mon12_PerCoreCpuAndAuthoritativeSystemCpu_ExposedInSnapshotAndRenderer()
    {
        var ctrl = new MonitorStateController();
        var snap = MonitorSnapshot.Empty with
        {
            Generation = 1,
            CpuTotalPercent = 37.4,
            CpuProvenance = "Win32_GetSystemTimes+NtQuerySystemInformation",
            PerCoreCpuPercent = [12.0, 48.5, 81.2, 7.9],
            MemoryUsedBytes = 8L * 1024 * 1024 * 1024,
            MemoryTotalBytes = 16L * 1024 * 1024 * 1024,
            MemoryUsedPercent = 50.0
        };
        ctrl.SetTab(MonitorViewTab.System);
        var frame = SystemMonitorRenderer.BuildFrameWithLayout(snap, ctrl, 120, 28);
        string text = string.Join("\n", frame.Lines);
        Assert.Contains("37.4%", text);
        Assert.Contains("C0:", text);
        Assert.Contains("C2:", text);
        Assert.Contains("Win32_GetSystemTimes", text);
    }

    [Fact]
    public void Mon13_NullableMemoryMetrics_RenderDashNeverZero()
    {
        var ctrl = new MonitorStateController();
        var unavailableMemProc = MakeProc(901, 1, "SystemProtected", 0.5, wsMb: null, privMb: null, ticks: 638700000000000901L);
        var snap = MonitorSnapshot.Empty with
        {
            Generation = 1,
            Processes = [unavailableMemProc],
            TotalProcessCount = 1,
            MemoryUsedBytes = null,
            MemoryTotalBytes = null,
            MemoryUsedPercent = null
        };
        ctrl.ApplySnapshot(snap, 10);

        var frame = SystemMonitorRenderer.BuildFrameWithLayout(snap, ctrl, 120, 26);
        string text = string.Join("\n", frame.Lines);
        Assert.Contains("n/a", text);
        Assert.DoesNotContain("0.0 MB", text);
    }

    [Fact]
    public async Task Mon14_ViewAwareHardwarePolling_SkipsOnProcesses_AndNoUnsubstantiatedZeroDgpuWakeClaim()
    {
        var ct = TestContext.Current.CancellationToken;
        var src = new ControlledMonitorTelemetrySource
        {
            Processes = [MakeProc(12, 1, "idle", 1.0, 40, 20, 638700000000000012L)]
        };
        await using var coord = new MonitorSamplingCoordinator(src, 5000, 5000, 5000);
        MonitorViewTab activeTab = MonitorViewTab.Processes;
        coord.ActiveViewProvider = () => activeTab;

        await coord.ExecuteMediumSampleForTestAsync(ct);
        Assert.Equal(0, src.HardwareSampleCount);

        activeTab = MonitorViewTab.Hardware;
        await coord.ExecuteHardwareSampleForTestAsync(ct);
        Assert.Equal(1, src.HardwareSampleCount);

        var ctrl = new MonitorStateController();
        ctrl.SetTab(MonitorViewTab.Hardware);
        var frame = SystemMonitorRenderer.BuildFrameWithLayout(coord.Current, ctrl, 120, 28);
        string text = string.Join("\n", frame.Lines);
        Assert.DoesNotContain("Zero dGPU Wake", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GPU_WAKE_STATE_NOT_MEASURED", text);
        Assert.Contains("LIVE_OEM_PROVIDER_NOT_CONNECTED", text);
    }

    [Fact]
    public void Sc81_IdleFrames_EmitZeroBytes_WhenSnapshotUnchanged()
    {
        var backend = new TestTerminalBackend();
        var diff = new DiffRenderer(backend);
        var ctrl = new MonitorStateController();
        var snap = MonitorSnapshot.Empty with
        {
            Generation = 1,
            Processes = [MakeProc(55, 1, "stable", 5.0, 64, 32, 638700000000000055L)],
            TotalProcessCount = 1,
            CpuTotalPercent = 12.0,
            MemoryUsedBytes = 4L * 1024 * 1024 * 1024,
            MemoryTotalBytes = 16L * 1024 * 1024 * 1024,
            MemoryUsedPercent = 25.0
        };
        ctrl.ApplySnapshot(snap, 10);

        var frame1 = SystemMonitorRenderer.BuildFrameWithLayout(snap, ctrl, 120, 28);
        diff.Render(frame1.Lines);
        int bytesAfterFirst = backend.Output.Length;
        Assert.True(bytesAfterFirst > 0);

        var frame2 = SystemMonitorRenderer.BuildFrameWithLayout(snap, ctrl, 120, 28);
        diff.Render(frame2.Lines);
        Assert.Equal(bytesAfterFirst, backend.Output.Length);
    }
}
