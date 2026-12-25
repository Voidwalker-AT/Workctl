using System.Diagnostics;
using WorkCtlNext.Providers;
using Xunit;

namespace WorkCtlNext.Tests;

/// <summary>
/// Qualification tests closing NI-P01 and NI-P02:
/// - Completion hot-path methods NEVER block on synchronous provider calls (cold, expired, slow, failing, concurrent).
/// - Fresh empty snapshots are NOT repeatedly refreshed within TTL.
/// - Power mode list/inspect use a single consistent snapshot without duplicate Win32 reads.
/// </summary>
public sealed class Sc5b1NativeIntelligenceHotPathTests
{
    [Fact]
    public async Task NI_P01_ColdCache_ReturnsImmediatelyWithoutBlockingOnSlowProvider()
    {
        using var gate = new ManualResetEventSlim(false);
        int started = 0;
        var provider = new WindowsTelemetryProvider();
        provider.PowerPlanRefreshHookForTests = () =>
        {
            Interlocked.Increment(ref started);
            gate.Wait(TimeSpan.FromSeconds(5));
        };
        provider.PowerModeRefreshHookForTests = () =>
        {
            Interlocked.Increment(ref started);
            gate.Wait(TimeSpan.FromSeconds(5));
        };

        var sw = Stopwatch.StartNew();
        var planHints = provider.GetCachedPowerPlanHints();
        var modeHints = provider.GetCachedPowerModeHints();
        sw.Stop();

        try
        {
            Assert.True(sw.ElapsedMilliseconds < 150, $"Hot path took {sw.ElapsedMilliseconds}ms");
            Assert.NotNull(planHints);
            Assert.NotNull(modeHints);
            for (int w = 0; w < 25 && (provider.GetPowerHintCacheDiagnostics().PlanRefreshesStarted < 1 || provider.GetPowerHintCacheDiagnostics().ModeRefreshesStarted < 1); w++) await Task.Delay(20, TestContext.Current.CancellationToken);
            var diag = provider.GetPowerHintCacheDiagnostics();
            Assert.Equal(1, diag.PlanRefreshesStarted);
            Assert.Equal(1, diag.ModeRefreshesStarted);
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task NI_P01_ConcurrentColdCalls_CoalesceToSingleBackgroundRefresh()
    {
        using var gate = new ManualResetEventSlim(false);
        var provider = new WindowsTelemetryProvider();
        provider.PowerPlanRefreshHookForTests = () => gate.Wait(TimeSpan.FromSeconds(5));
        provider.PowerModeRefreshHookForTests = () => gate.Wait(TimeSpan.FromSeconds(5));

        try
        {
            var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
            {
                _ = provider.GetCachedPowerPlanHints();
                _ = provider.GetCachedPowerModeHints();
            })).ToArray();

            await Task.WhenAll(tasks);
            for (int w = 0; w < 25 && (provider.GetPowerHintCacheDiagnostics().PlanRefreshesStarted < 1 || provider.GetPowerHintCacheDiagnostics().ModeRefreshesStarted < 1); w++) await Task.Delay(20, TestContext.Current.CancellationToken);
            var diag = provider.GetPowerHintCacheDiagnostics();
            Assert.Equal(1, diag.PlanRefreshesStarted);
            Assert.Equal(1, diag.ModeRefreshesStarted);
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task NI_P01_BackgroundRefreshFailure_DoesNotCrashHotPathOrLoopSynchronously()
    {
        var provider = new WindowsTelemetryProvider();
        provider.PowerPlanRefreshHookForTests = () => throw new InvalidOperationException("simulated_provider_unavailable");
        provider.PowerModeRefreshHookForTests = () => throw new InvalidOperationException("simulated_provider_unavailable");

        var p1 = provider.GetCachedPowerPlanHints();
        var m1 = provider.GetCachedPowerModeHints();
        Assert.Empty(p1);
        Assert.Empty(m1);

        // Wait briefly for background refresh task to finish and record observation timestamp
        await Task.Delay(120, TestContext.Current.CancellationToken);

        // Subsequent hot-path call within TTL must NOT trigger repeated refresh on fresh empty snapshot
        var before = provider.GetPowerHintCacheDiagnostics();
        _ = provider.GetCachedPowerPlanHints();
        _ = provider.GetCachedPowerModeHints();
        var after = provider.GetPowerHintCacheDiagnostics();

        var planState = provider.GetPowerHintCacheState("plan");
        var modeState = provider.GetPowerHintCacheState("mode");
        Assert.NotNull(planState.LastRefreshAttemptUtc);
        Assert.NotNull(modeState.LastRefreshAttemptUtc);
        Assert.True(planState.InRetryBackoff);
        Assert.True(modeState.InRetryBackoff);
        Assert.Null(before.PlanObservedUtc);
        Assert.Null(before.ModeObservedUtc);
        Assert.Equal(before.PlanRefreshesStarted, after.PlanRefreshesStarted);
        Assert.Equal(before.ModeRefreshesStarted, after.ModeRefreshesStarted);
    }

    [Fact]
    public async Task NI_P01_ExpiredCache_TriggersCoalescedBackgroundRefreshWithoutBlocking()
    {
        var provider = new WindowsTelemetryProvider();
        provider.RefreshPowerModeHintsSync();
        provider.ExpirePowerHintCachesForTests();

        using var gate = new ManualResetEventSlim(false);
        provider.PowerModeRefreshHookForTests = () => gate.Wait(TimeSpan.FromSeconds(5));

        try
        {
            var sw = Stopwatch.StartNew();
            var hints = provider.GetCachedPowerModeHints();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 150, $"Expired hot path took {sw.ElapsedMilliseconds}ms");
            Assert.NotNull(hints);
            for (int w = 0; w < 25 && provider.GetPowerHintCacheDiagnostics().ModeRefreshesStarted < 1; w++) await Task.Delay(20, TestContext.Current.CancellationToken);
            var diag = provider.GetPowerHintCacheDiagnostics();
            Assert.Equal(1, diag.ModeRefreshesStarted);
        }
        finally
        {
            gate.Set();
            await Task.Delay(30, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void NI_P02_PowerModeListAndInspect_DistinguishDocumentedFromVerifiedWritable()
    {
        var provider = new WindowsTelemetryProvider();
        var list = provider.GetPowerModeList();
        var inspect = provider.GetPowerModeInspect("balanced");

        Assert.NotNull(list);
        Assert.NotNull(list.Data);
        Assert.NotEmpty(list.Data!.Modes);
        Assert.Contains(list.Data.Modes, m => m.ModeKey == "balanced");
        Assert.Contains(list.Data.Modes, m => m.ModeKey == "best-efficiency");
        Assert.Contains(list.Data.Modes, m => m.ModeKey == "best-performance");
        Assert.False(list.Data.Modes.Count == 0);

        Assert.NotNull(inspect);
        Assert.NotNull(inspect.Data);
        Assert.NotNull(inspect.Data!.TargetMode); Assert.False(inspect.Data.ProductionMutationEnabled);
        Assert.Equal("balanced", inspect.Data.TargetMode!.ModeKey);
    }
}