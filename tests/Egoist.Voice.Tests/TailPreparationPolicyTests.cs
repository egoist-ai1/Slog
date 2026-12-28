using System.Diagnostics;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class TailPreparationPolicyTests
{
    [Fact]
    public void Missing_load_is_distinct_from_measured_idle_in_diagnostics()
    {
        var record = new RecognitionBreakdown(1, 1, 0, 0, 0, 1, 1, 0, 1, null, 0, 1, 0);
        Assert.Contains("sysBusy=n/a", RecognitionDiagnostics.Format(record));
        Assert.Contains("sysBusy=0%", RecognitionDiagnostics.Format(record with { SystemBusyPercent = 0 }));
    }

    [Fact]
    public void High_load_skips_the_initial_pause_but_allows_a_settled_continuation()
    {
        var policy = new TailPreparationPolicy();
        long start = Stopwatch.Frequency;
        Assert.True(policy.Defer(95, start, start + Stopwatch.Frequency / 4));
        Assert.False(policy.Defer(95, 2 * start, 2 * start + Stopwatch.Frequency / 3));
        Assert.True(policy.Defer(72, 3 * start, 3 * start + Stopwatch.Frequency / 4));
        Assert.False(policy.Defer(22, 4 * start, 4 * start + Stopwatch.Frequency / 4));
    }

    private static RecognitionDiagnostics.Snapshot Read(long ms, ulong idle, ulong total) => new()
    {
        Timestamp = Stopwatch.Frequency * ms / 1000, SystemIdle = idle, SystemTotal = total
    };

    [Theory]
    [InlineData(100, 100)]
    [InlineData(120, 80)]
    [InlineData(200, 0)]
    public void Valid_idle_and_busy_extremes_are_measurements(int idle, int expected)
    {
        Assert.Equal((double)expected, TailPreparationPolicy.Sample(Read(100, 100, 200),
            Read(320, (ulong)idle, 300)));
    }

    [Theory]
    [InlineData(100, 120, 300)]
    [InlineData(179, 120, 300)]
    [InlineData(1001, 120, 300)]
    [InlineData(320, 99, 300)]
    [InlineData(320, 101, 200)]
    [InlineData(320, 100, 199)]
    [InlineData(320, 201, 300)]
    public void Missing_stale_and_inconsistent_counters_never_look_like_idle(int ms, int idle, int total)
    {
        var end = Read(ms, (ulong)idle, (ulong)total);
        Assert.Null(TailPreparationPolicy.Sample(Read(100, 100, 200), end));
        Assert.Null(TailPreparationPolicy.Sample(default, end));
        Assert.Null(TailPreparationPolicy.Sample(end, default));
    }

    [Fact]
    public void Hysteresis_recovers_and_discards_late_results_without_extending_the_hold()
    {
        var policy = new TailPreparationPolicy();
        bool Hold(double busy, long ms) => policy.Defer(busy,
            (ms - 220) * Stopwatch.Frequency / 1000, ms * Stopwatch.Frequency / 1000);
        Assert.False(Hold(79.9, 1000));
        Assert.True(Hold(80, 1200));
        Assert.True(Hold(65.1, 1400));
        Assert.True(Hold(0, 1100));
        Assert.True(Hold(70, 1500));
        Assert.False(Hold(65, 1700));
        Assert.True(Hold(100, 1600));
        Assert.False(Hold(73, 2000));
        Assert.True(Hold(95, 2200));
        Assert.False(Hold(73, 5300));
    }
}
