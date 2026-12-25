using System.Security.Cryptography;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using WorkCtlNext.Core;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Controlled disposable named-pipe OEM telemetry fixture tests (SC.6A.2 — 15 cases + opt-in guard)
/// and ProcessRunner real disposable child/descendant process-tree cleanup qualification tests.
/// Zero real OmenMon launches, zero live fan/EC writes, zero persistent host changes.
/// </summary>
public sealed class Sc6a2OmenMonPipeAndProcessRunnerTests
{
    private static async Task<OmenMonPipeTelemetryResult> RunDisposablePipeFixtureAsync(
        string payload,
        OmenMonPipeAdapterOptions? overrideOptions = null,
        bool disconnectImmediately = false,
        int serverWriteDelayMs = 0,
        CancellationToken ct = default)
    {
        string pipeName = $"WorkCtl_Test_OmenMonPipe_{Guid.NewGuid():N}";
        string hostExe = Process.GetCurrentProcess().MainModule!.FileName!;
        string hostSha;
        using (var fs = File.OpenRead(hostExe))
            hostSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        var opts = (overrideOptions ?? new OmenMonPipeAdapterOptions(Enabled: true, ObservedBoardId: "8C3F")) with
        {
            PipeName = pipeName,
            Enabled = overrideOptions?.Enabled ?? true,
            TrustedServerExecutablePath = overrideOptions?.TrustedServerExecutablePath ?? hostExe,
            TrustedServerSha256 = overrideOptions?.TrustedServerSha256 ?? hostSha
        };

        using var server = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server.WaitForConnectionAsync(ct);
                if (serverWriteDelayMs > 0) await Task.Delay(serverWriteDelayMs, ct);
                if (!disconnectImmediately)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(payload);
                    await server.WriteAsync(bytes, ct);
                    await server.FlushAsync(ct);
                }
            }
            catch { /* expected on cancel/disconnect tests */ }
            finally { try { server.Disconnect(); } catch { } }
        }, ct);

        var result = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(opts, ct: ct);
        try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2), ct); } catch { }
        return result;
    }

    [Fact]
    public async Task OEM00_DisabledByDefault_NeverConnects()
    {
        var opts = new OmenMonPipeAdapterOptions(Enabled: false, PipeName: "WorkCtl_Never_Connect_" + Guid.NewGuid().ToString("N"));
        var res = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(opts, ct: TestContext.Current.CancellationToken);
        Assert.False(res.ProviderConnected);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("PROVIDER_NOT_CONFIGURED", res.Status);
    }

    [Fact]
    public async Task OEM01_ValidSingleFanRpm_ParsedAndVerified()
    {
        var res = await RunDisposablePipeFixtureAsync("{\"cpu\":3200}\n", ct: TestContext.Current.CancellationToken);
        Assert.True(res.ProviderConnected);
        Assert.True(res.TelemetryAvailable);
        Assert.Equal("AVAILABLE", res.Status);
        Assert.Single(res.FanSensors);
        Assert.Equal("oem.fan.cpu", res.FanSensors[0].FanId);
        Assert.Equal(3200, res.FanSensors[0].Rpm);
    }

    [Fact]
    public async Task OEM02_ValidMultipleFans_CpuAndGpuRpmParsed()
    {
        var res = await RunDisposablePipeFixtureAsync("{\"cpu\":4022,\"gpu\":3623}\n", ct: TestContext.Current.CancellationToken);
        Assert.True(res.TelemetryAvailable);
        Assert.Equal(2, res.FanSensors.Count);
        Assert.Equal(4022, res.FanSensors[0].Rpm);
        Assert.Equal(3623, res.FanSensors[1].Rpm);
    }

    [Fact]
    public async Task OEM03_OptionalTemperatures_ParsedWithinSafeBounds()
    {
        var res = await RunDisposablePipeFixtureAsync("{\"cpu\":2900,\"gpu\":2600,\"cpu_temp_c\":62.5,\"gpu_temp_c\":54.0}\n", ct: TestContext.Current.CancellationToken);
        Assert.True(res.TelemetryAvailable);
        Assert.Equal(62.5, res.CpuTempCelsius);
        Assert.Equal(54.0, res.GpuTempCelsius);
    }

    [Fact]
    public async Task OEM04_MissingSensorField_IsAbsentNotZeroRpm()
    {
        var res = await RunDisposablePipeFixtureAsync("{\"cpu\":2500,\"gpu\":null}\n", ct: TestContext.Current.CancellationToken);
        Assert.True(res.TelemetryAvailable);
        Assert.Single(res.FanSensors);
        Assert.Equal("oem.fan.cpu", res.FanSensors[0].FanId);
    }

    [Fact]
    public async Task OEM05_NoSupportedSensorsInFrame_ReturnsNoSupportedSensors()
    {
        var res = await RunDisposablePipeFixtureAsync("{\"other\":123}\n", ct: TestContext.Current.CancellationToken);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("NO_SUPPORTED_SENSORS", res.Status);
        Assert.Empty(res.FanSensors);
    }

    [Fact]
    public async Task OEM06_InvalidUnits_Rejected()
    {
        var res = await RunDisposablePipeFixtureAsync("{\"cpu\":3000,\"units\":\"percent\"}\n", ct: TestContext.Current.CancellationToken);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("INVALID_UNITS", res.Status);
    }

    [Fact]
    public async Task OEM07_MalformedJsonAndOutOfRangeRpm_Rejected()
    {
        var r1 = await RunDisposablePipeFixtureAsync("{not-json\n", ct: TestContext.Current.CancellationToken);
        Assert.False(r1.TelemetryAvailable);
        Assert.Equal("MALFORMED_FRAME", r1.Status);

        var r2 = await RunDisposablePipeFixtureAsync("{\"cpu\":999999}\n", ct: TestContext.Current.CancellationToken);
        Assert.False(r2.TelemetryAvailable);
        Assert.Equal("MALFORMED_FRAME", r2.Status);
    }

    [Fact]
    public async Task OEM08_OversizedFrame_RejectedSafely()
    {
        string huge = "{\"cpu\":2000,\"pad\":\"" + new string('A', 6000) + "\"}\n";
        var res = await RunDisposablePipeFixtureAsync(huge, ct: TestContext.Current.CancellationToken);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("OVERSIZED_FRAME", res.Status);
    }

    [Fact]
    public async Task OEM09_StaleObservationTimestamp_Rejected()
    {
        string oldTs = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O");
        var res = await RunDisposablePipeFixtureAsync($"{{\"cpu\":2200,\"timestamp\":\"{oldTs}\"}}\n", ct: TestContext.Current.CancellationToken);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("STALE_OBSERVATION", res.Status);
    }

    [Fact]
    public async Task OEM10_ImmediateDisconnect_HandledCleanly()
    {
        var res = await RunDisposablePipeFixtureAsync("", disconnectImmediately: true, ct: TestContext.Current.CancellationToken);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("PROVIDER_DISCONNECTED", res.Status);
    }

    [Fact]
    public async Task OEM11_ConnectTimeout_NonExistentPipe_FailsBounded()
    {
        var opts = new OmenMonPipeAdapterOptions(Enabled: true, PipeName: "WorkCtl_NonExistent_" + Guid.NewGuid().ToString("N"), ConnectTimeoutMs: 120, ObservedBoardId: "8C3F");
        var res = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(opts, ct: TestContext.Current.CancellationToken);
        Assert.False(res.ProviderConnected);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("CONNECT_TIMEOUT_OR_UNAVAILABLE", res.Status);
    }

    [Fact]
    public async Task OEM12_Cancellation_ReturnsCancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var opts = new OmenMonPipeAdapterOptions(Enabled: true, PipeName: "WorkCtl_Cancel_" + Guid.NewGuid().ToString("N"), ObservedBoardId: "8C3F");
        var res = await OmenMonFanPipeTelemetryAdapter.ReadSingleSampleAsync(opts, ct: cts.Token);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("CANCELLED", res.Status);
    }

    [Fact]
    public async Task OEM13_UnexpectedProviderIdentity_Rejected()
    {
        var opts = new OmenMonPipeAdapterOptions(Enabled: true, ExpectedProviderIdentity: "OmenMon-Reborn", ObservedBoardId: "8C3F");
        var res = await RunDisposablePipeFixtureAsync("{\"provider\":\"UntrustedFake\",\"cpu\":2500}\n", overrideOptions: opts, ct: TestContext.Current.CancellationToken);
        Assert.False(res.TelemetryAvailable);
        Assert.False(res.ProviderIdentityVerified);
        Assert.Equal("UNEXPECTED_PROVIDER_IDENTITY", res.Status);
    }

    [Fact]
    public async Task OEM14_UnsupportedBoard_RefusesTelemetry()
    {
        var opts = new OmenMonPipeAdapterOptions(Enabled: true, ObservedBoardId: "9999", SupportedBoards: ["8C3F"]);
        var res = await RunDisposablePipeFixtureAsync("{\"cpu\":2500}\n", overrideOptions: opts, ct: TestContext.Current.CancellationToken);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("UNSUPPORTED_BOARD", res.HardwareCompatibilityStatus);
        Assert.Equal("UNSUPPORTED_BOARD_REJECTED", res.Status);
    }

    [Fact]
    public async Task OEM15_UnknownBoard_ReportsUnknownBoardCompatibility()
    {
        var opts = new OmenMonPipeAdapterOptions(Enabled: true, ObservedBoardId: null, SupportedBoards: ["8C3F"]);
        var res = await RunDisposablePipeFixtureAsync("{\"cpu\":2500}\n", overrideOptions: opts, ct: TestContext.Current.CancellationToken);
        Assert.False(res.TelemetryAvailable);
        Assert.Equal("UNKNOWN_BOARD", res.HardwareCompatibilityStatus);
    }

    [Fact]
    public void OEM16_HardwareProvidersDescriptor_IncludesOmenMonPipeHonestState()
    {
        var provider = new WindowsTelemetryProvider();
        var hw = provider.GetHardwareProviders();
        Assert.NotNull(hw);
        Assert.NotNull(hw.Data);
        Assert.Contains(hw.Data!.Providers, p => p.ProviderId == "oem.omenmon_fandata_pipe");
    }

    [Fact]
    public async Task PR01_ProcessRunner_BoundedOutputAndOwnedPidCaptured()
    {
        var runner = new ProcessRunner();
        var res = await runner.RunBoundedAsync(
            "cmd.exe",
            ["/c", "echo hello_workctl && echo err_line 1>&2"],
            workingDirectory: null,
            timeout: TimeSpan.FromSeconds(5),
            environmentOverrides: null,
            maxOutputBytes: 4096,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, res.ExitCode);
        Assert.False(res.TimedOut);
        Assert.False(res.Cancelled);
        Assert.True(res.ProcessId.HasValue && res.ProcessId.Value > 0);
        Assert.True(res.ProcessStartTimeUtc.HasValue);
        Assert.Contains("hello_workctl", res.Stdout);
        Assert.Contains("err_line", res.Stderr);
    }

    [Fact]
    public async Task PR02_ProcessRunner_OversizedOutputTruncatedDeterministically()
    {
        var runner = new ProcessRunner();
        var res = await runner.RunBoundedAsync(
            "powershell.exe",
            ["-NoProfile", "-Command", "Write-Output ('X' * 4000)"],
            workingDirectory: null,
            timeout: TimeSpan.FromSeconds(10),
            environmentOverrides: null,
            maxOutputBytes: 256,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, res.ExitCode);
        Assert.True(res.OutputTruncated);
        Assert.True(Encoding.UTF8.GetByteCount(res.Stdout) <= 512);
    }

    [Fact]
    public async Task PR03_ProcessRunner_TimeoutTerminatesChildAndGrandchildDescendantTree()
    {
        string pidFile = Path.Combine(Path.GetTempPath(), $"wc_pr_timeout_{Guid.NewGuid():N}.pid");
        try
        {
            var runner = new ProcessRunner();
            string script = $"$c = Start-Process -FilePath 'powershell.exe' -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 30' -PassThru -WindowStyle Hidden; [System.IO.File]::WriteAllText('{pidFile}', $c.Id.ToString()); Start-Sleep -Seconds 30";
            var res = await runner.RunBoundedAsync(
                "powershell.exe",
                ["-NoProfile", "-Command", script],
                workingDirectory: null,
                timeout: TimeSpan.FromMilliseconds(1500),
                environmentOverrides: null,
                maxOutputBytes: 4096,
                TestContext.Current.CancellationToken);

            Assert.True(res.TimedOut);
            Assert.True(res.TerminationAttempted);
            Assert.True(res.TerminationConfirmed);

            // Verify parent and grandchild (if spawned before timeout) are both exited
            if (res.ProcessId.HasValue) AssertProcessExited(res.ProcessId.Value);
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out int childPid))
            {
                await Task.Delay(250, TestContext.Current.CancellationToken);
                AssertProcessExited(childPid);
            }
        }
        finally { try { if (File.Exists(pidFile)) File.Delete(pidFile); } catch { } }
    }

    [Fact]
    public async Task PR04_ProcessRunner_CancellationTerminatesChildAndGrandchildDescendantTree()
    {
        string pidFile = Path.Combine(Path.GetTempPath(), $"wc_pr_cancel_{Guid.NewGuid():N}.pid");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1400));
            var runner = new ProcessRunner();
            string script = $"$c = Start-Process -FilePath 'powershell.exe' -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 30' -PassThru -WindowStyle Hidden; [System.IO.File]::WriteAllText('{pidFile}', $c.Id.ToString()); Start-Sleep -Seconds 30";
            var res = await runner.RunBoundedAsync(
                "powershell.exe",
                ["-NoProfile", "-Command", script],
                workingDirectory: null,
                timeout: TimeSpan.FromSeconds(20),
                environmentOverrides: null,
                maxOutputBytes: 4096,
                cts.Token);

            Assert.True(res.Cancelled);
            Assert.True(res.TerminationAttempted);
            Assert.True(res.TerminationConfirmed);

            if (res.ProcessId.HasValue) AssertProcessExited(res.ProcessId.Value);
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out int childPid))
            {
                await Task.Delay(250, TestContext.Current.CancellationToken);
                AssertProcessExited(childPid);
            }
        }
        finally { try { if (File.Exists(pidFile)) File.Delete(pidFile); } catch { } }
    }

    private static void AssertProcessExited(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            Assert.True(p.HasExited, $"Process {pid} was still alive after ProcessRunner cleanup.");
        }
        catch (ArgumentException)
        {
            // Process already exited and no longer exists — expected.
        }
    }
}