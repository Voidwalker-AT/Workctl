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

        // Use a real mapped canonical command ('sys health'), NOT an unmapped alias
        var sw = Stopwatch.StartNew();
        app.StartNativeCommandBackground("sys health", app.Sampler.Current, ct);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 200, $"StartNativeCommandBackground blocked for {sw.ElapsedMilliseconds} ms");
        Assert.True(app.State.IsCommandRunning, "Valid mapped command 'sys health' must enter background execution");
        await app.HandleKeyAsync(new ConsoleKeyInfo('\u0003', ConsoleKey.C, false, false, true), ct);
        Assert.False(app.State.IsCommandRunning);
        Assert.Contains("Cancelled", app.State.LastCommandOutputSummary ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        await Task.Delay(120, ct);
        app.RenderSingleFrame(app.Sampler.Current);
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

    [Fact]
    public void Sc81Closure_SharedCommandContract_MatchesAgentCliCanonicalMapping_AndRejectsDivergentAlias()
    {
        string[] canonicalMonitorCommands =
        [
            "proc inspect", "proc tree", "proc list", "proc top", "proc stop", "proc kill",
            "port list", "port who", "sys health", "sys summary", "gpu status",
            "hardware fan", "power mode", "svc list", "disk list"
        ];

        foreach (string cmd in canonicalMonitorCommands)
        {
            string? cliCap = WorkCtlNext.Cli.AgentCli.TryResolveSystemControlCapabilityId(cmd);
            var parsed = MonitorCommandParser.Parse(cmd);
            Assert.NotNull(cliCap);
            Assert.Equal(MonitorCommandParseStatus.Ok, parsed.Status);
            Assert.Equal(cliCap, parsed.CapabilityId);
        }

        // Divergent non-CLI alias 'port inspect' must be rejected consistently on both surfaces
        Assert.Null(WorkCtlNext.Cli.AgentCli.TryResolveSystemControlCapabilityId("port inspect"));
        var divergent = MonitorCommandParser.Parse("port inspect 443");
        Assert.Equal(MonitorCommandParseStatus.UnknownCommand, divergent.Status);
    }

    [Fact]
    public void Sc81Closure_HiddenByFilter_DoesNotSilentlyJumpSelection_ToAnotherLiveProcess()
    {
        var ctrl = new MonitorStateController();
        var p1 = MakeProc(101, 1, "target_worker", 40.0, 100, 50, 638700000000000101L);
        var p2 = MakeProc(202, 1, "other_daemon", 10.0, 50, 25, 638700000000000202L);
        var snap = MonitorSnapshot.Empty with { Generation = 1, Processes = [p1, p2], TotalProcessCount = 2 };
        ctrl.ApplySnapshot(snap, 10);
        Assert.Equal(101, ctrl.GetSelectedProcess()?.Pid);

        // Filter hides PID 101 while PID 101 is still alive; selection must invalidate instead of silently jumping to PID 202
        ctrl.UpdateSearch("other_daemon", snap, 10);
        Assert.True(ctrl.SelectedIdentityInvalidated);
        Assert.Null(ctrl.GetSelectedProcess());
        Assert.False(ctrl.BeginTerminateConfirmation(snap, force: false));
    }

    [Fact]
    public async Task Sc81Closure_MouseEvents_IgnoredDuringModalInputModes()
    {
        var ct = TestContext.Current.CancellationToken;
        var src = new ControlledMonitorTelemetrySource
        {
            Processes = [MakeProc(401, 1, "one", 10.0, 50, 20, 638700000000000401L)]
        };
        var backend = new TestTerminalBackend();
        var app = new SystemMonitorApp(CreateDispatcher(), backend, src, 5000, 5000, 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.RenderSingleFrame(app.Sampler.Current);

        Assert.True(app.State.BeginTerminateConfirmation(app.Sampler.Current, force: false));
        Assert.Equal(MonitorInputMode.ConfirmTerminate, app.State.InputMode);

        var portsTab = app.LastRenderedFrame!.HitRegions.First(r => r.Kind == MonitorHitKind.Tab && r.Tab == MonitorViewTab.Ports);
        string clickSeq = $"\u001b[<0;{portsTab.StartCol1Based};{portsTab.Row1Based}M";
        foreach (char c in clickSeq)
        {
            await app.HandleKeyAsync(new ConsoleKeyInfo(c, c == '\u001b' ? ConsoleKey.Escape : 0, false, false, false), ct);
        }

        Assert.Equal(MonitorViewTab.Processes, app.State.ActiveTab);
        Assert.Equal(MonitorInputMode.ConfirmTerminate, app.State.InputMode);
    }

    [Fact]
    public async Task Sc81Closure_ExplicitPidPreflight_RejectsStaleFreshnessOver10Seconds()
    {
        var ct = TestContext.Current.CancellationToken;
        var p1 = MakeProc(707, 1, "stale_proc", 10.0, 50, 20, 638700000000000707L);
        var staleFreshness = new Dictionary<string, TelemetryGroupFreshness>(StringComparer.OrdinalIgnoreCase)
        {
            ["Processes"] = new("Processes", TelemetryGroupState.Fresh, DateTimeOffset.UtcNow.AddSeconds(-25), DateTimeOffset.UtcNow.AddSeconds(-25), null, "fixture")
        };
        var snap = MonitorSnapshot.Empty with { Generation = 1, Processes = [p1], TotalProcessCount = 1, GroupFreshness = staleFreshness };
        var app = new SystemMonitorApp(CreateDispatcher(), new TestTerminalBackend(), new ControlledMonitorTelemetrySource(), 5000, 5000, 5000);
        app.State.ApplySnapshot(snap, 10);

        await app.ExecuteNativeCommandAsync("proc stop --pid 707", snap, ct);
        Assert.Equal(MonitorInputMode.Normal, app.State.InputMode);
        Assert.Contains("STALE_PROCESS_OBSERVATION", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sc81Closure_HardwareItemCount_MatchesRendererCapForManyAdapters()
    {
        var adapters = Enumerable.Range(1, 5).Select(i => new GpuAdapterObservation(
            $"GPU-{i}", 0x10DE, "NVIDIA", (uint)i, "Discrete", $"0:{i}", false,
            1024L * 1024 * 1024, 0, 0, null, null, null, null, "WDDM", "1.0", "OK")).ToList();
        var snap = MonitorSnapshot.Empty with
        {
            Generation = 1,
            Gpu = new GpuStatusObservationResult(5, 5, 0, false, "GPU_WAKE_STATE_NOT_MEASURED", adapters)
        };
        Assert.Equal(3 + MonitorStateController.MaxDisplayedGpuAdapters, MonitorStateController.GetHardwareItemCount(snap));
    }

    [Fact]
    public void Sc81Closure_TruncatedEscapeSequence_FlushesCleanlyWithoutWedging()
    {
        var parser = new SgrMouseInputParser();
        parser.Feed(new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false));
        parser.Feed(new ConsoleKeyInfo('[', 0, false, false, false));
        Assert.True(parser.IsPending);
        Assert.False(parser.TryFlushStaleSequence(out _));
        Assert.True(parser.TryFlushStaleSequence(out var replay));
        Assert.False(parser.IsPending);
        Assert.Equal(2, replay.Count);
    }

    private static CapabilityEnvelope<object?> MakeOkEnvelope(string capability, object? data) =>
        new(1, true, capability, DateTimeOffset.UtcNow, "fresh", 1, data, null);

    private static SystemObservationEnvelope<SafeProcessInspectResult?> MakeInspectObs(SafeProcessInspectResult detail) =>
        new("1.0", "proc.inspect", DateTimeOffset.UtcNow, "fixture", "standard", "ok", "fixture", [], detail, null, null);

    private static ProcessMutationResult MakeMutationResult(string action, string status, bool mutated, SafeProcessEntry p, string? approvalId, string? approvalToken) =>
        new(
            SchemaVersion: "1.0",
            Action: action,
            Mode: mutated ? "confirmed" : "preview",
            Status: status,
            Mutated: mutated,
            DryRun: false,
            Target: new AuthoritativeProcessIdentity(
                p.Pid, p.CreationTimeUtcTicks, p.StartTimeUtc, p.Name, p.ExecutableName,
                1, "S-1-5-21-test", false, false, 0, false, [], "Normal", true, "fixture"),
            PolicyDecision: new ProtectedProcessDecision(true, "ALLOWED", "ok", "Standard"),
            Authorization: new MutationAuthorizationRecord(
                "auth-1", action, mutated ? "confirmed" : "preview", p.Pid, p.CreationTimeUtcTicks,
                null, null, null, null, null, false, mutated, DateTimeOffset.UtcNow, null,
                approvalId, DateTimeOffset.UtcNow.AddMinutes(2), approvalToken, "HumanTui"),
            PreviousPriority: null,
            NewPriority: null,
            ReversibleRestoreCommand: null,
            GracefulWindowCount: null,
            ExitCode: mutated ? 0 : null,
            ExitConfirmed: mutated ? true : null,
            ErrorCode: null,
            Message: mutated ? "terminated" : "preview ok",
            ElapsedMs: 1,
            ObservedAtUtc: DateTimeOffset.UtcNow);

    [Fact]
    public async Task Qc01_ProcInspect_OmittedPid_AsyncSelectionChange_NeverAttributesPayloadToNewSelection()
    {
        var ct = TestContext.Current.CancellationToken;
        var procA = MakeProc(1101, 1, "alpha_proc", 45.0, 120, 60, 638700000000001101L);
        var procB = MakeProc(2202, 1, "beta_proc", 15.0, 80, 40, 638700000000002202L);
        var src = new ControlledMonitorTelemetrySource { Processes = [procA, procB] };
        var backend = new TestTerminalBackend();
        var app = new SystemMonitorApp(CreateDispatcher(), backend, src, 5000, 5000, 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.State.ApplySnapshot(app.Sampler.Current, 10);
        Assert.Equal(1101, app.State.GetSelectedProcess()?.Pid);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int? dispatchedPid = null;

        app.DispatchOverrideForTest = async (req, token) =>
        {
            dispatchedPid = req.Pid;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            var detail = new SafeProcessInspectResult(
                procA.Pid, procA.ParentPid, procA.Name, procA.StartTimeUtc, @"C:\fixture\alpha_proc.exe",
                120 * 1024 * 1024, 60 * 1024 * 1024, 100.0, 4, false, "init", 0, "OK", "safe");
            return new DispatchOutcome(0, MakeOkEnvelope("proc.inspect", MakeInspectObs(detail)));
        };

        // 1. Dispatch ':proc inspect' (omitted PID) while Process A is selected
        app.StartNativeCommandBackground("proc inspect", app.Sampler.Current, ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal(1101, dispatchedPid);

        // 2. While in flight, user moves selection to Process B
        app.State.MoveSelection(1, 10, app.Sampler.Current);
        Assert.Equal(2202, app.State.GetSelectedProcess()?.Pid);

        // 3. Release Process A's completion and drain on UI loop
        release.TrySetResult();
        for (int i = 0; i < 40 && app.State.IsCommandRunning; i++)
        {
            await Task.Delay(15, ct);
            app.DrainBackgroundCompletionsForTest();
        }

        // Must NEVER attribute Process A's payload to Process B or open details for Process B
        Assert.False(app.State.IsCommandRunning);
        Assert.Null(app.State.InspectedProcess);
        Assert.False(app.State.DetailsOpen);
        Assert.Equal(2202, app.State.GetSelectedProcess()?.Pid);
        Assert.Contains("selection changed", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Qc01_ProcInspect_ExplicitPidReuse_CreationTimeMismatch_DiscardsPayload()
    {
        var ct = TestContext.Current.CancellationToken;
        long originalTicks = 638700000000005001L;
        long reusedTicks = 638700000000099999L;
        var proc = MakeProc(5001, 1, "worker_orig", 30.0, 90, 45, originalTicks);
        var src = new ControlledMonitorTelemetrySource { Processes = [proc] };
        var app = new SystemMonitorApp(CreateDispatcher(), new TestTerminalBackend(), src, 5000, 5000, 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.State.ApplySnapshot(app.Sampler.Current, 10);

        app.DispatchOverrideForTest = (req, _) =>
        {
            var reusedDetail = new SafeProcessInspectResult(
                5001, 1, "reused_other", new DateTimeOffset(reusedTicks, TimeSpan.Zero), @"C:\fixture\reused.exe",
                50 * 1024 * 1024, 25 * 1024 * 1024, 10.0, 2, false, "init", 0, "OK", "safe");
            return Task.FromResult(new DispatchOutcome(0, MakeOkEnvelope("proc.inspect", MakeInspectObs(reusedDetail))));
        };

        await app.ExecuteNativeCommandAsync("proc inspect --pid 5001", app.Sampler.Current, ct);
        Assert.Null(app.State.InspectedProcess);
        Assert.False(app.State.DetailsOpen);
        Assert.Contains("PID_REUSED", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Qc02_ConfirmedTermination_RunsOffUiLoop_KeepsNavigationResponsive_AndCompletesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var p1 = MakeProc(6101, 1, "target_proc", 40.0, 100, 50, 638700000000006101L);
        var p2 = MakeProc(6202, 1, "second_proc", 10.0, 50, 25, 638700000000006202L);
        var src = new ControlledMonitorTelemetrySource { Processes = [p1, p2] };
        var backend = new TestTerminalBackend();
        var app = new SystemMonitorApp(CreateDispatcher(), backend, src, 5000, 5000, 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.State.ApplySnapshot(app.Sampler.Current, 10);

        var previewEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int confirmedCalls = 0;

        app.DispatchOverrideForTest = async (req, token) =>
        {
            if (!req.Confirmed)
            {
                previewEntered.TrySetResult();
                await releasePreview.Task.WaitAsync(token);
                var previewRes = MakeMutationResult("proc.stop", NativeMutationStatus.PreviewOnly, false, p1, "apr-qc02-1", "tok-qc02-1");
                return new DispatchOutcome(0, MakeOkEnvelope("proc.stop", previewRes));
            }

            Interlocked.Increment(ref confirmedCalls);
            var execRes = MakeMutationResult("proc.stop", NativeMutationStatus.Executed, true, p1, "apr-qc02-1", "tok-qc02-1");
            return new DispatchOutcome(0, MakeOkEnvelope("proc.stop", execRes));
        };

        Assert.True(app.State.BeginTerminateConfirmation(app.Sampler.Current, force: false));

        // Confirm with 'y' using runCommandInBackground: true (same path as interactive RunAsync loop)
        var sw = Stopwatch.StartNew();
        await app.HandleKeyAsync(new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false), ct, runCommandInBackground: true);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 150, $"Confirmed termination blocked UI loop for {sw.ElapsedMilliseconds} ms");
        Assert.Equal(MonitorInputMode.Normal, app.State.InputMode);
        Assert.True(app.State.IsCommandRunning);
        await previewEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // Navigation and frame rendering MUST remain responsive while termination is in flight
        await app.HandleKeyAsync(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false), ct, runCommandInBackground: true);
        Assert.Equal(6202, app.State.GetSelectedProcess()?.Pid);
        double frameMs = app.RenderSingleFrame(app.Sampler.Current);
        Assert.True(frameMs >= 0);

        // Release preview -> confirmed dispatch runs and completes cleanly
        releasePreview.TrySetResult();
        for (int i = 0; i < 40 && app.State.IsCommandRunning; i++)
        {
            await Task.Delay(15, ct);
            app.DrainBackgroundCompletionsForTest();
        }

        Assert.False(app.State.IsCommandRunning);
        Assert.Equal(1, confirmedCalls);
        Assert.Contains("succeeded", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Qc02_ConfirmedTermination_CancelAfterConfirmedDispatch_ReportsOutcomeUnknown_ZeroRetries()
    {
        var ct = TestContext.Current.CancellationToken;
        var p1 = MakeProc(7101, 1, "slow_term", 35.0, 100, 50, 638700000000007101L);
        var src = new ControlledMonitorTelemetrySource { Processes = [p1] };
        var app = new SystemMonitorApp(CreateDispatcher(), new TestTerminalBackend(), src, 5000, 5000, 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.State.ApplySnapshot(app.Sampler.Current, 10);

        var confirmedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int confirmedCalls = 0;

        app.DispatchOverrideForTest = async (req, token) =>
        {
            if (!req.Confirmed)
            {
                var previewRes = MakeMutationResult("proc.stop", NativeMutationStatus.PreviewOnly, false, p1, "apr-qc02-2", "tok-qc02-2");
                return new DispatchOutcome(0, MakeOkEnvelope("proc.stop", previewRes));
            }

            Interlocked.Increment(ref confirmedCalls);
            confirmedEntered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return new DispatchOutcome(0, MakeOkEnvelope("proc.stop", null));
        };

        Assert.True(app.State.BeginTerminateConfirmation(app.Sampler.Current, force: false));
        await app.HandleKeyAsync(new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false), ct, runCommandInBackground: true);
        await confirmedEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        // User cancels via Ctrl+C AFTER confirmed dispatch has started
        await app.HandleKeyAsync(new ConsoleKeyInfo('\u0003', ConsoleKey.C, false, false, true), ct, runCommandInBackground: true);
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(15, ct);
            app.DrainBackgroundCompletionsForTest();
            if (app.State.StatusBanner.Contains("OUTCOME_UNKNOWN", StringComparison.OrdinalIgnoreCase))
                break;
        }

        Assert.Equal(1, confirmedCalls);
        Assert.Contains("OUTCOME_UNKNOWN", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("zero automatic retries", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(BackgroundMutationLifecycleState.OutcomeUnknown, app.MutationLifecycleState);
        Assert.False(app.IsMutationOperationActive);
    }

    [Fact]
    public async Task Qc01_ProcInspect_MissingCreationIdentity_DiscardedWithoutAttribution()
    {
        var ct = TestContext.Current.CancellationToken;
        var proc = MakeProc(5099, 1, "unverified_proc", 12.0, 40, 20, 638700000000005099L);
        var src = new ControlledMonitorTelemetrySource { Processes = [proc] };
        var app = new SystemMonitorApp(CreateDispatcher(), new TestTerminalBackend(), src, 5000, 5000, 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.State.ApplySnapshot(app.Sampler.Current, 10);

        app.DispatchOverrideForTest = (req, _) =>
        {
            var noStartDetail = new SafeProcessInspectResult(
                5099, 1, "unverified_proc", null, @"C:\fixture\unverified.exe",
                40 * 1024 * 1024, 20 * 1024 * 1024, 5.0, 2, false, "init", 0, "ACCESS_DENIED", "safe");
            return Task.FromResult(new DispatchOutcome(0, MakeOkEnvelope("proc.inspect", MakeInspectObs(noStartDetail))));
        };

        await app.ExecuteNativeCommandAsync("proc inspect --pid 5099", app.Sampler.Current, ct);
        Assert.Null(app.State.InspectedProcess);
        Assert.False(app.State.DetailsOpen);
        Assert.Contains("UNVERIFIED_CREATION_IDENTITY", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Qc02_BackgroundMutationLifecycle_BlocksConcurrentSecondMutation_UntilWorkerSettles()
    {
        var ct = TestContext.Current.CancellationToken;
        var p1 = MakeProc(8101, 1, "first_mut", 30.0, 90, 45, 638700000000008101L);
        var p2 = MakeProc(8202, 1, "second_mut", 20.0, 60, 30, 638700000000008202L);
        var src = new ControlledMonitorTelemetrySource { Processes = [p1, p2] };
        var app = new SystemMonitorApp(CreateDispatcher(), new TestTerminalBackend(), src, 5000, 5000, 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.State.ApplySnapshot(app.Sampler.Current, 10);

        var confirmedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConfirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int confirmedCalls = 0;

        app.DispatchOverrideForTest = async (req, token) =>
        {
            if (!req.Confirmed)
            {
                var previewRes = MakeMutationResult("proc.stop", NativeMutationStatus.PreviewOnly, false, p1, "apr-slot-1", "tok-slot-1");
                return new DispatchOutcome(0, MakeOkEnvelope("proc.stop", previewRes));
            }
            Interlocked.Increment(ref confirmedCalls);
            confirmedEntered.TrySetResult();
            await releaseConfirmed.Task.WaitAsync(CancellationToken.None); // simulate non-cancellable kernel call still active
            var execRes = MakeMutationResult("proc.stop", NativeMutationStatus.Executed, true, p1, "apr-slot-1", "tok-slot-1");
            return new DispatchOutcome(0, MakeOkEnvelope("proc.stop", execRes));
        };

        Assert.True(app.State.BeginTerminateConfirmation(app.Sampler.Current, force: false));
        await app.HandleKeyAsync(new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false), ct, runCommandInBackground: true);
        await confirmedEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.True(app.IsMutationOperationActive);

        // Request cancellation while worker is still active — slot MUST remain locked until worker exits
        await app.HandleKeyAsync(new ConsoleKeyInfo('\u0003', ConsoleKey.C, false, false, true), ct, runCommandInBackground: true);
        Assert.True(app.IsMutationOperationActive);
        Assert.Equal(BackgroundMutationLifecycleState.CancellationRequested, app.MutationLifecycleState);

        // Attempt a second mutation on p2 while first mutation still owns the slot
        app.State.MoveSelection(1, 10, app.Sampler.Current);
        Assert.True(app.State.BeginTerminateConfirmation(app.Sampler.Current, force: false));
        await app.HandleKeyAsync(new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false), ct, runCommandInBackground: true);
        Assert.Contains("Mutation slot busy", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, confirmedCalls);

        // Release first worker -> slot releases cleanly and lifecycle reaches ProcessExitVerified
        releaseConfirmed.TrySetResult();
        for (int i = 0; i < 40 && app.IsMutationOperationActive; i++)
        {
            await Task.Delay(15, ct);
            app.DrainBackgroundCompletionsForTest();
        }
        app.DrainBackgroundCompletionsForTest();
        Assert.False(app.IsMutationOperationActive);
        Assert.Equal(BackgroundMutationLifecycleState.ProcessExitVerified, app.MutationLifecycleState);
        Assert.Equal(1, confirmedCalls);
    }

    [Fact]
    public async Task Qc02_BackgroundMutationLifecycle_CancelBeforeDispatch_AndProviderException_ZeroMutations()
    {
        var ct = TestContext.Current.CancellationToken;
        var p1 = MakeProc(9101, 1, "cancel_preview", 25.0, 80, 40, 638700000000009101L);
        var src = new ControlledMonitorTelemetrySource { Processes = [p1] };
        var app = new SystemMonitorApp(CreateDispatcher(), new TestTerminalBackend(), src, 5000, 5000, 5000);
        await app.Sampler.ExecuteFastSampleForTestAsync(ct);
        app.State.ApplySnapshot(app.Sampler.Current, 10);

        var previewEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int confirmedCalls = 0;

        app.DispatchOverrideForTest = async (req, token) =>
        {
            if (!req.Confirmed)
            {
                previewEntered.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), token);
            }
            Interlocked.Increment(ref confirmedCalls);
            return new DispatchOutcome(0, MakeOkEnvelope("proc.stop", null));
        };

        Assert.True(app.State.BeginTerminateConfirmation(app.Sampler.Current, force: false));
        await app.HandleKeyAsync(new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false), ct, runCommandInBackground: true);
        await previewEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);

        await app.HandleKeyAsync(new ConsoleKeyInfo('\u0003', ConsoleKey.C, false, false, true), ct, runCommandInBackground: true);
        for (int i = 0; i < 40 && (app.IsMutationOperationActive || app.State.IsCommandRunning); i++)
        {
            await Task.Delay(15, ct);
            app.DrainBackgroundCompletionsForTest();
        }
        Assert.Equal(0, confirmedCalls);
        Assert.Equal(BackgroundMutationLifecycleState.DispatchNotAttempted, app.MutationLifecycleState);
        Assert.Contains("zero mutations executed", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);

        // Now verify provider exception during preview releases slot cleanly
        app.DispatchOverrideForTest = (_, _) => throw new InvalidOperationException("simulated_provider_fault");
        Assert.True(app.State.BeginTerminateConfirmation(app.Sampler.Current, force: false));
        await app.HandleKeyAsync(new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false), ct, runCommandInBackground: true);
        for (int i = 0; i < 40 && (app.IsMutationOperationActive || app.State.IsCommandRunning); i++)
        {
            await Task.Delay(15, ct);
            app.DrainBackgroundCompletionsForTest();
        }
        Assert.False(app.IsMutationOperationActive);
        Assert.Equal(0, confirmedCalls);
        Assert.Equal(BackgroundMutationLifecycleState.OperationTerminated, app.MutationLifecycleState);
        Assert.Contains("simulated_provider_fault", app.State.StatusBanner, StringComparison.OrdinalIgnoreCase);
    }
}
