using OpenParrot.Monitor.Services;
using Xunit;

namespace OpenParrot.Tests;

public sealed class DockerMetricMathTests
{
    [Fact]
    public void CpuUsesDockerOneLogicalCoreSemantics()
        => Assert.Equal(200, DockerMetricMath.CpuPercent(300, 100, 1_000, 600, 4));

    [Fact]
    public void CounterRatesWarmUp_Reset_AndSeparateReplacementContainers()
    {
        var tracker = new DockerCounterRateTracker();
        var start = new DateTimeOffset(2026, 8, 16, 10, 0, 0, TimeSpan.Zero);

        Assert.Null(tracker.Observe("one", new DockerCounters(100, 200, 300, 400, start)).NetworkReceiveBytesPerSecond);
        var rate = tracker.Observe("one", new DockerCounters(700, 800, 900, 1_000, start.AddMinutes(1)));
        Assert.Equal(10, rate.NetworkReceiveBytesPerSecond);
        Assert.Equal(10, rate.BlockWriteBytesPerSecond);
        Assert.Null(tracker.Observe("one", new DockerCounters(5, 5, 5, 5, start.AddMinutes(2))).NetworkReceiveBytesPerSecond);
        Assert.Null(tracker.Observe("replacement", new DockerCounters(5_000, 5_000, 5_000, 5_000, start.AddMinutes(2))).NetworkReceiveBytesPerSecond);
    }
}
