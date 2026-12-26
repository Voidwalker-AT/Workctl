using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using WorkCtlNext.Terminal;
using WorkCtlNext.Terminal.Monitor;
using Xunit;

namespace WorkCtlNext.Tests;

public sealed class Sc8InteractiveSystemMonitorTests
{
    private sealed class FakeTerminalBackend : ITerminalBackend
    {
        private readonly Queue<ConsoleKeyInfo> _keys = new();
        public StringBuilder Output { get; } = new();
        public bool IsInteractiveTty => true;
        public int WindowWidth { get; set; } = 120;
        public int WindowHeight { get; set; } = 32;
        public bool SupportsCursorVisibility => true;
        public bool IsUtf8Supported => true;
        public bool ModesCaptured { get; private set; }
        public bool ModesRestored { get; private set; }
        public bool EncodingsRestored { get; private set; }
        public bool CursorVisible { get; private set; } = true;
        public bool KeyAvailable => _keys.Count > 0;
        public event ConsoleCancelEventHandler? CancelKeyPress;

        public void EnqueueKey(ConsoleKey key, char keyChar = '\0', ConsoleModifiers mods = 0)
            => _keys.Enqueue(new ConsoleKeyInfo(keyChar, key, mods.HasFlag(ConsoleModifiers.Shift), mods.HasFlag(ConsoleModifiers.Alt), mods.HasFlag(ConsoleModifiers.Control)));

        public void EnqueueText(string text)
        {
            foreach (char c in text)
                _keys.Enqueue(new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false));
        }

        public bool TryCaptureModes(out uint inputMode, out uint outputMode) { ModesCaptured = true; inputMode = 7; outputMode = 3; return true; }
        public bool TryRestoreModes(uint inputMode, uint outputMode) { ModesRestored = true; return true; }
        public bool TryEnableVirtualTerminalProcessing() => true;
        public bool TryEnableUtf8() => true;
        public void RestoreEncodings() => EncodingsRestored = true;
        public bool TryGetCursorVisible(out bool visible) { visible = CursorVisible; return true; }
        public void SetCursorVisible(bool visible) => CursorVisible = visible;
        public void SetTreatControlCAsInput(bool treatAsInput) { }
        public ConsoleKeyInfo ReadKey(bool intercept) => _keys.Dequeue();
        public void Write(string text) => Output.Append(text);
        public void Flush() { }
        public Task<int> RunForegroundCommandAsync(string executable, string arguments, string workingDirectory, CancellationToken cancellationToken) => Task.FromResult(0);
        public void RaiseCancel() => CancelKeyPress?.Invoke(this, null!);
    }

    private sealed class FixtureTelemetrySource : IMonitorTelemetrySource
    {
        public IReadOnlyList<SafeProcessEntry> Processes { get; set; } = [];
        public int FastDelayMs { get; set; }
        public int MediumDelayMs { get; set; }
        public bool ThrowOnMedium { get; set; }
        public string SourceProvenance => "CONTROLLED_FIXTURE";
        public bool IsControlledFixture => true;

        public async Task<(IReadOnlyList<SafeProcessEntry>, int, int, double?, long, long, double)> SampleFastAsync(CancellationToken ct)
        {
            if (FastDelayMs > 0) await Task.Delay(FastDelayMs, ct);
            return (Processes, Processes.Count, 0, 24.5, 8L * 1024 * 1024 * 1024, 16L * 1024 * 1024 * 1024, 50.0);
        }

        public async Task<(IReadOnlyList<DiskVolumeObservation>, IReadOnlyList<PortEndpointObservation>, IReadOnlyList<NetworkInterfaceObservation>,
            GpuStatusObservationResult?, ThermalStatusObservationResult?, FanStatusObservation?, PowerModeStatusObservation?, IReadOnlyList<string>)>
            SampleMediumAsync(CancellationToken ct)
        {
            if (MediumDelayMs > 0) await Task.Delay(MediumDelayMs, ct);
            if (ThrowOnMedium) throw new InvalidOperationException("Simulated slow/unavailable provider failure");
            return ([], [], [], null, null,
                new FanStatusObservation(0, 0, "LIVE_OEM_PROVIDER_NOT_CONNECTED", "No OEM provider connected", false, []),
                null, ["simulated_controlled_fixture"]);
        }

        public Task<(IReadOnlyList<WindowsServiceObservation>, IReadOnlyList<string>)> SampleServicesAsync(CancellationToken ct)
            => Task.FromResult<(IReadOnlyList<WindowsServiceObservation>, IReadOnlyList<string>)>(([
                new WindowsServiceObservation("Spooler", "Print Spooler", "Running", "Automatic", "Win32OwnProcess", 1234, ["RPCSS"], "OK", "standard_user", "standard_user", DateTimeOffset.UtcNow)
            ], []));

        public Task<SafeProcessInspectResult?> InspectProcessAsync(int pid, CancellationToken ct)
        {
            var p = Processes.FirstOrDefault(x => x.Pid == pid);
            if (p is null) return Task.FromResult<SafeProcessInspectResult?>(null);
            return Task.FromResult<SafeProcessInspectResult?>(new SafeProcessInspectResult(
                p.Pid, p.ParentPid, p.Name, p.StartTimeUtc, p.ExecutableName ?? @"C:\fixture\" + p.Name,
                p.WorkingSetBytes ?? 0, p.PrivateMemoryBytes ?? 0, p.TotalCpuMs, p.ThreadCount,
                false, "parent.exe", 0, "OK", "safe"));
        }
    }

    private static CapabilityDispatcher CreateDispatcher()
        => new(WorkctlPathsConfig.FromEnvironment(), new ProcessRunner(), policyMode: DispatcherPolicyMode.InteractivePhase2);

    private static SafeProcessEntry MakeProc(int pid, int? ppid, string name, double cpu, long wsMb, long ticks, int threads = 4) =>
        new(pid, ppid, name, new DateTimeOffset(ticks, TimeSpan.Zero), name + ".exe",
            wsMb * 1024 * 1024, wsMb * 1024 * 1024 / 2, cpu, 100.0, threads, "OK", ticks, true);

    [Fact]
    public void Sc8_SelectionPreservedAcrossReorder_AndDetectsPidReuse()
    {
        var ctrl = new MonitorStateController();
        var p1 = MakeProc(100, 1, "alpha", 10.0, 100, 638700000000000001L);
        var p2 = MakeProc(200, 1, "beta", 50.0, 200, 638700000000000002L);
        var p3 = MakeProc(300, 1, "gamma", 5.0, 50, 638700000000000003L);

        var snap1 = MonitorSnapshot.Empty with { Generation = 1, Processes = [p1, p2, p3], TotalProcessCount = 3 };
        ctrl.ApplySnapshot(snap1, 10);
        // Sorted by CPU DESC: beta(200), alpha(100), gamma(300)
        Assert.Equal(200, ctrl.GetSelectedProcess()?.Pid);

        // Move selection to alpha(100)
        ctrl.MoveSelection(1, 10, snap1);
        Assert.Equal(100, ctrl.GetSelectedProcess()?.Pid);

        // Now alpha jumps to 90% CPU (reorders to index 0); selection must follow alpha by identity!
        var p1Hot = p1 with { CpuPercent = 90.0 };
        var snap2 = MonitorSnapshot.Empty with { Generation = 2, Processes = [p1Hot, p2, p3], TotalProcessCount = 3 };
        ctrl.ApplySnapshot(snap2, 10);
        Assert.Equal(100, ctrl.GetSelectedProcess()?.Pid);
        Assert.Equal(0, ctrl.SelectedIndex);

        // Now simulate PID reuse on PID 100 (different creation ticks & name)
        var reused = MakeProc(100, 1, "reused_proc", 95.0, 300, 638700009999999999L);
        var snap3 = MonitorSnapshot.Empty with { Generation = 3, Processes = [reused, p2, p3], TotalProcessCount = 3 };
        ctrl.ApplySnapshot(snap3, 10);
        Assert.Contains("reused", ctrl.StatusBanner, StringComparison.OrdinalIgnoreCase);

        // Pre-dispatch revalidation must REJECT binding against reused PID
        var staleBinding = new ProcessActionBinding(100, 638700000000000001L, "alpha", "alpha.exe", 2);
        var check = MonitorStateController.RevalidateProcessAction(staleBinding, snap3);
        Assert.False(check.IsValid);
        Assert.Equal("PID_REUSE_DETECTED", check.ReasonCode);

        // Protected PID 4 must always be rejected
        var sysBinding = new ProcessActionBinding(4, 1, "System", "System", 3);
        var sysCheck = MonitorStateController.RevalidateProcessAction(sysBinding, snap3);
        Assert.False(sysCheck.IsValid);
        Assert.Equal("PROTECTED_SYSTEM_PID", sysCheck.ReasonCode);
    }

    [Fact]
    public void Sc8_SearchSortAndExpandableProcessTree()
    {
        var ctrl = new MonitorStateController();
        var root = MakeProc(10, 0, "parent_app", 12.0, 200, 638700000000000010L, threads: 8);
        var child1 = MakeProc(11, 10, "worker_a", 5.0, 100, 638700000000000020L, threads: 2);
        var child2 = MakeProc(12, 10, "worker_b", 25.0, 50, 638700000000000030L, threads: 16);
        var snap = MonitorSnapshot.Empty with { Generation = 1, Processes = [root, child1, child2], TotalProcessCount = 3 };

        ctrl.ApplySnapshot(snap, 10);

        // Search by name
        ctrl.UpdateSearch("worker", snap, 10);
        Assert.Equal(2, ctrl.VisibleProcesses.Count);

        // Search by PID
        ctrl.UpdateSearch("12", snap, 10);
        Assert.Single(ctrl.VisibleProcesses);
        Assert.Equal(12, ctrl.VisibleProcesses[0].Pid);

        // Clear search & sort by Threads
        ctrl.ClearSearch(snap, 10);
        ctrl.SetSort(MonitorSortField.Threads, snap, 10);
        Assert.Equal(12, ctrl.VisibleProcesses[0].Pid);

        // Toggle Tree mode -> parent_app has 2 children, all expanded initially (3 rows)
        ctrl.ToggleTreeMode(snap, 10);
        Assert.True(ctrl.TreeMode);
        Assert.Equal(3, ctrl.VisibleTreeRows.Count);
        Assert.Equal(10, ctrl.VisibleTreeRows[0].Entry.Pid);
        Assert.True(ctrl.VisibleTreeRows[0].HasChildren);

        // Collapse root -> only 1 row visible
        ctrl.SelectIndex(0, 10);
        ctrl.ToggleSelectedTreeExpand(snap, 10);
        Assert.Single(ctrl.VisibleTreeRows);

        // Re-expand -> 3 rows visible again
        ctrl.ToggleSelectedTreeExpand(snap, 10);
        Assert.Equal(3, ctrl.VisibleTreeRows.Count);
    }

    [Fact]
    public async Task Sc8_TerminalRestoration_MouseDisable_AndSlowProviderIsolation()
    {
        var dispatcher = CreateDispatcher();
        var backend = new FakeTerminalBackend();
        var fixture = new FixtureTelemetrySource
        {
            Processes = [MakeProc(500, 1, "demo", 15.0, 128, 638700000000000500L)],
            MediumDelayMs = 400, // Simulated slow provider must NOT block rendering
            ThrowOnMedium = true
        };

        // Enqueue navigation + quit
        backend.EnqueueKey(ConsoleKey.DownArrow);
        backend.EnqueueKey(ConsoleKey.Q, 'q');

        var app = new SystemMonitorApp(dispatcher, backend, fixture, fastSampleIntervalMs: 80, mediumSampleIntervalMs: 300);
        int rc = await app.RunAsync(CancellationToken.None, maxFramesForTest: 20);

        Assert.Equal(0, rc);
        Assert.True(backend.ModesCaptured);
        Assert.True(backend.ModesRestored);
        Assert.True(backend.EncodingsRestored);
        Assert.True(backend.CursorVisible);

        string vt = backend.Output.ToString();
        // Verify alt-screen entered & exited, SGR mouse enabled & unconditionally disabled
        Assert.Contains("\u001b[?1049h", vt);
        Assert.Contains("\u001b[?1049l", vt);
        Assert.Contains("\u001b[?1000h\u001b[?1006h", vt);
        Assert.Contains("\u001b[?1006l\u001b[?1000l", vt);

        var perf = app.GetPerformanceSummary();
        Assert.True(perf.FramesRendered >= 1);
    }

    [Fact]
    public async Task Sc8_NativeCommandMode_InsertOnlyCompletion_AndZeroSilentMutation()
    {
        var dispatcher = CreateDispatcher();
        var backend = new FakeTerminalBackend();
        var fixture = new FixtureTelemetrySource
        {
            Processes = [MakeProc(Environment.ProcessId, 0, "dotnet_test", 3.0, 80, Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks)]
        };
        var app = new SystemMonitorApp(dispatcher, backend, fixture);
        await app.Sampler.SampleOnceForTestAsync(includeMedium: true, includeServices: false, ct: TestContext.Current.CancellationToken);
        app.RenderSingleFrame();

        // Enter ':' command mode -> type 'proc ' -> suggestions populated, never auto-executed
        app.State.EnterCommandMode(dispatcher, app.Sampler.Current);
        app.State.SetCommandBuffer("proc ", dispatcher, app.Sampler.Current);
        Assert.Equal(MonitorInputMode.Command, app.State.InputMode);
        Assert.NotEmpty(app.State.CommandSuggestions);

        // Execute read-only 'sys health' via CapabilityDispatcher
        await app.ExecuteNativeCommandAsync("sys health", app.Sampler.Current, CancellationToken.None);
        Assert.Equal(MonitorViewTab.System, app.State.ActiveTab);
        Assert.Contains("[sys.health] exit=0", app.State.StatusBanner);

        // Execute read-only 'hardware fan' -> switches to Hardware tab with honest provenance
        await app.ExecuteNativeCommandAsync("hardware fan", app.Sampler.Current, CancellationToken.None);
        Assert.Equal(MonitorViewTab.Hardware, app.State.ActiveTab);
        Assert.Contains("[fan.status] exit=0", app.State.StatusBanner);

        // Attempt 'proc kill' in command mode -> must NOT silently mutate; opens ConfirmTerminate instead
        app.State.SetTab(MonitorViewTab.Processes);
        await app.ExecuteNativeCommandAsync("proc kill", app.Sampler.Current, CancellationToken.None);
        Assert.Equal(MonitorInputMode.ConfirmTerminate, app.State.InputMode);
        app.State.CancelPendingAction();
        Assert.Equal(MonitorInputMode.Normal, app.State.InputMode);
    }

    [Fact]
    public async Task Sc8_LiveHostWorkflows_FixtureInspect_Tree_Port_AndAuthorizedTermination()
    {
        // Workflow A, B, D, E against harmless disposable fixtures on the live Windows host!
        var dispatcher = CreateDispatcher();
        var backend = new FakeTerminalBackend();
        var app = new SystemMonitorApp(dispatcher, backend);

        // 1. Launch harmless disposable fixture process (cmd /c ping -n 20 127.0.0.1 >nul)
        using var fixtureProc = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 20\"",
            CreateNoWindow = true,
            UseShellExecute = false
        })!;
        using var loopbackListener = new TcpListener(IPAddress.Loopback, 0);
        loopbackListener.Start();
        int boundPort = ((IPEndPoint)loopbackListener.LocalEndpoint).Port;

        try
        {
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await app.Sampler.SampleOnceForTestAsync(includeMedium: true, includeServices: false, ct: TestContext.Current.CancellationToken);
            var snap = app.Sampler.Current;

            // Workflow A: Observe live fixture process, search by PID, verify identity
            app.State.UpdateSearch(fixtureProc.Id.ToString(), snap, 20);
            Assert.Contains(app.State.VisibleProcesses, p => p.Pid == fixtureProc.Id);
            var matched = app.State.VisibleProcesses.First(p => p.Pid == fixtureProc.Id);
            Assert.NotNull(matched.CreationTimeUtcTicks);
            Assert.True(matched.CreationTimeUtcTicks > 0);

            // Workflow E: Observe disposable loopback listener in live Ports snapshot
            Assert.Contains(snap.Ports, ep => ep.LocalPort == boundPort && ep.OwningPid == Environment.ProcessId);

            // Workflow D: Authorized confirmation-gated kill of harmless fixture via monitor -> verify actual process exit
            app.State.SelectIndex(0, 20);
            bool armed = app.State.BeginTerminateConfirmation(snap, force: true);
            Assert.True(armed);
            await app.HandleKeyAsync(new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false), CancellationToken.None);
            bool exited = fixtureProc.WaitForExit(5000);
            Assert.True(exited, $"Expected harmless fixture PID {fixtureProc.Id} to exit after authorized monitor kill.");
        }
        finally
        {
            loopbackListener.Stop();
            try { if (!fixtureProc.HasExited) fixtureProc.Kill(entireProcessTree: true); } catch { }
            await app.Sampler.DisposeAsync();
        }
    }

    [Fact]
    public void Sc8_HeadlessRendererPerformance_250Processes_Under1667msBudget()
    {
        var dispatcher = CreateDispatcher();
        var backend = new FakeTerminalBackend { WindowWidth = 120, WindowHeight = 36 };
        var procs = Enumerable.Range(1, 250)
            .Select(i => MakeProc(1000 + i, i % 5 == 0 ? 1001 : 0, $"worker_{i:D3}", (i * 1.7) % 45.0, 20 + (i % 400), 638700000000000000L + i, threads: 2 + (i % 16)))
            .ToList();

        var fixture = new FixtureTelemetrySource { Processes = procs };
        var app = new SystemMonitorApp(dispatcher, backend, fixture);
        var snap = MonitorSnapshot.Empty with
        {
            Generation = 1,
            CpuTotalPercent = 37.2,
            CpuHistory = Enumerable.Range(0, 30).Select(i => (double)(15 + (i * 3) % 60)).ToArray(),
            MemoryUsedBytes = 9L * 1024 * 1024 * 1024,
            MemoryTotalBytes = 16L * 1024 * 1024 * 1024,
            MemoryUsedPercent = 56.2,
            MemoryHistory = Enumerable.Range(0, 30).Select(_ => 56.2).ToArray(),
            TotalProcessCount = procs.Count,
            Processes = procs
        };

        // Warm up JIT + render 60 frames with selection movement & resize
        app.RenderSingleFrame(snap);
        for (int f = 0; f < 60; f++)
        {
            if (f == 30) backend.WindowWidth = 90;
            app.State.MoveSelection(f % 2 == 0 ? 1 : -1, 28, snap);
            app.RenderSingleFrame(snap with { Generation = f + 2 });
        }

        var perf = app.GetPerformanceSummary();
        Assert.True(perf.FramesRendered >= 60);
        Assert.True(perf.FrameP95Ms < 16.67, $"Expected headless renderer p95 < 16.67 ms, observed {perf.FrameP95Ms} ms");
    }

    [Fact]
    public async Task Sc8_PerformanceAndLifecycleQualification_LiveSamplingAndHeadlessLoop()
    {
        var dispatcher = CreateDispatcher();
        var backend = new FakeTerminalBackend { WindowWidth = 120, WindowHeight = 36 };
        var procs = Enumerable.Range(1, 250)
            .Select(i => MakeProc(1000 + i, i % 5 == 0 ? 1001 : 0, $"worker_{i:D3}", (i * 1.7) % 45.0, 20 + (i % 400), 638700000000000000L + i, threads: 2 + (i % 16)))
            .ToList();

        var fixture = new FixtureTelemetrySource { Processes = procs };
        var app = new SystemMonitorApp(dispatcher, backend, fixture);
        var snap = MonitorSnapshot.Empty with
        {
            Generation = 1,
            CpuTotalPercent = 37.2,
            CpuHistory = Enumerable.Range(0, 30).Select(i => (double)(15 + (i * 3) % 60)).ToArray(),
            MemoryUsedBytes = 9L * 1024 * 1024 * 1024,
            MemoryTotalBytes = 16L * 1024 * 1024 * 1024,
            MemoryUsedPercent = 56.2,
            MemoryHistory = Enumerable.Range(0, 30).Select(_ => 56.2).ToArray(),
            TotalProcessCount = procs.Count,
            Processes = procs
        };

        // Warmup JIT
        app.RenderSingleFrame(snap);

        var inputLatenciesMs = new List<double>();
        var swInput = new System.Diagnostics.Stopwatch();

        // 180 active frames with realistic navigation, search, sort, tree, tab-switch, resize & churn
        for (int f = 0; f < 180; f++)
        {
            swInput.Restart();
            if (f % 30 == 10) app.State.ToggleTreeMode(snap, 28);
            else if (f % 30 == 15) app.State.CycleSort(snap, 28);
            else if (f % 30 == 20) app.State.UpdateSearch("worker_0", snap, 28);
            else if (f % 30 == 25) app.State.ClearSearch(snap, 28);
            else if (f == 90) backend.WindowWidth = 92;
            else if (f == 135) backend.WindowWidth = 120;
            else app.State.MoveSelection(f % 2 == 0 ? 1 : -1, 28, snap);
            swInput.Stop();
            inputLatenciesMs.Add(swInput.Elapsed.TotalMilliseconds);

            app.RenderSingleFrame(snap with { Generation = f + 2 });
        }

        // Measure 60 idle no-op frames (same generation, no state change)
        int writesBeforeIdle = backend.Output.Length;
        var idleSnap = snap with { Generation = 999 };
        app.RenderSingleFrame(idleSnap);
        int writesAfterFirstIdle = backend.Output.Length;
        for (int i = 0; i < 60; i++)
        {
            app.RenderSingleFrame(idleSnap);
        }
        int writesAfter60Idle = backend.Output.Length;
        var perf = app.GetPerformanceSummary();

        // Live Windows sampling lifecycle & resource footprint measurement
        using var selfProc = System.Diagnostics.Process.GetCurrentProcess();
        selfProc.Refresh();
        long memBefore = selfProc.PrivateMemorySize64;
        long wsBefore = selfProc.WorkingSet64;
        int handlesBefore = selfProc.HandleCount;
        int threadsBefore = selfProc.Threads.Count;

        var liveSource = new LiveWorkCtlMonitorTelemetrySource(dispatcher.Telemetry);
        var swFast = System.Diagnostics.Stopwatch.StartNew();
        var ct = TestContext.Current.CancellationToken; var fastSnap = await liveSource.SampleFastAsync(ct);
        swFast.Stop();

        var swMed = System.Diagnostics.Stopwatch.StartNew();
        var medSnap = await liveSource.SampleMediumAsync(ct);
        swMed.Stop();

        await using (var coord = new MonitorSamplingCoordinator(liveSource))
        {
            coord.Start(ct);
            await Task.Delay(1200, ct);
            selfProc.Refresh();
            long memDuring = selfProc.PrivateMemorySize64;
            long wsDuring = selfProc.WorkingSet64;
            int handlesDuring = selfProc.HandleCount;
            int threadsDuring = selfProc.Threads.Count;
            var cur = coord.Current;
            await coord.DisposeAsync();

            selfProc.Refresh();
            long memAfter = selfProc.PrivateMemorySize64;
            long wsAfter = selfProc.WorkingSet64;
            int handlesAfter = selfProc.HandleCount;
            int threadsAfter = selfProc.Threads.Count;

            Assert.True(cur.Generation >= 2, $"Expected live coordinator to publish >= 2 snapshots, got {cur.Generation}");
            Assert.True(perf.FrameP95Ms < 16.67, $"Headless frame p95 {perf.FrameP95Ms} ms exceeded 16.67 ms budget");

            string? outPath = Environment.GetEnvironmentVariable("SC8_PERF_OUT");
            if (!string.IsNullOrWhiteSpace(outPath))
            {
                inputLatenciesMs.Sort();
                double Pct(List<double> arr, double p) => arr.Count == 0 ? 0 : arr[Math.Min(arr.Count - 1, (int)Math.Floor((arr.Count - 1) * p))];
                var report = new
                {
                    schema = "workctl.sc8.perf_qualification.v1",
                    recorded_utc = DateTimeOffset.UtcNow.ToString("O"),
                    provenance = new
                    {
                        headless_renderer = "HEADLESS_RENDERER_MEASURED",
                        live_sampling = "LIVE_WINDOWS_TELEMETRY_MEASURED",
                        attended_desktop = "ATTENDED_DESKTOP_PENDING_OPERATOR"
                    },
                    headless_250_processes = new
                    {
                        frames_rendered = perf.FramesRendered,
                        frame_p50_ms = Math.Round(perf.FrameP50Ms, 3),
                        frame_p95_ms = Math.Round(perf.FrameP95Ms, 3),
                        frame_p99_ms = Math.Round(perf.FrameP99Ms, 3),
                        frame_max_ms = Math.Round(perf.FrameMaxMs, 3),
                        missed_16_67ms_deadlines = perf.Missed1667MsDeadlines,
                        effective_renderer_fps_at_p95 = perf.FrameP95Ms > 0 ? Math.Round(1000.0 / perf.FrameP95Ms, 1) : 0.0,
                        input_latency_p50_ms = Math.Round(Pct(inputLatenciesMs, 0.50), 4),
                        input_latency_p95_ms = Math.Round(Pct(inputLatenciesMs, 0.95), 4),
                        input_latency_max_ms = Math.Round(Pct(inputLatenciesMs, 1.00), 4),
                        idle_60_frames_writes_delta = writesAfter60Idle - writesAfterFirstIdle,
                        total_backend_writes = writesAfter60Idle - writesBeforeIdle
                    },
                    live_windows_sampling = new
                    {
                        fast_tier_proc_cpu_mem_ms = Math.Round(swFast.Elapsed.TotalMilliseconds, 2),
                        medium_tier_sys_ports_hw_ms = Math.Round(swMed.Elapsed.TotalMilliseconds, 2),
                        coordinator_1200ms_generations = cur.Generation,
                        observed_process_count = fastSnap.Processes.Count,
                        observed_port_count = medSnap.Ports.Count,
                        observed_disk_count = medSnap.Disks.Count,
                        observed_gpu_count = medSnap.Gpu?.Adapters?.Count ?? 0,
                        memory_before_bytes = memBefore,
                        memory_during_bytes = memDuring,
                        memory_after_dispose_bytes = memAfter,
                        working_set_before_bytes = wsBefore,
                        working_set_during_bytes = wsDuring,
                        working_set_after_dispose_bytes = wsAfter,
                        handles_before = handlesBefore,
                        handles_during = handlesDuring,
                        handles_after_dispose = handlesAfter,
                        threads_before = threadsBefore,
                        threads_during = threadsDuring,
                        threads_after_dispose = threadsAfter
                    }
                };
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                File.WriteAllText(outPath, System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
        }
    }
}
