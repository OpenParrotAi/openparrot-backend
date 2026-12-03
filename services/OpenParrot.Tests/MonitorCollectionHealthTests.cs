using OpenParrot.Monitor.Services;
using Xunit;

namespace OpenParrot.Tests;

public sealed class MonitorCollectionHealthTests
{
    [Fact]
    public void Health_BecomesUnhealthyWithoutSuccessfulIngestion_AndRecoversOnSuccess()
    {
        var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 8, 16, 10, 0, 0, TimeSpan.Zero));
        var health = new MonitorCollectionHealth(clock);
        health.Configure(true, 60);

        Assert.Equal("starting", health.Snapshot().Status);
        Assert.True(health.Snapshot().Healthy);

        health.RecordAttempt();
        health.RecordFailure(new HttpRequestException("Response status code does not indicate success: 403 (Forbidden)."));
        clock.Advance(TimeSpan.FromSeconds(181));

        var failing = health.Snapshot();
        Assert.Equal("failing", failing.Status);
        Assert.False(failing.Healthy);
        Assert.Contains("403", failing.LastError, StringComparison.Ordinal);

        health.RecordSuccess();
        var recovered = health.Snapshot();
        Assert.Equal("ok", recovered.Status);
        Assert.True(recovered.Healthy);
        Assert.NotNull(recovered.LastSuccessfulIngestionAt);
        Assert.Null(recovered.LastError);
    }

    [Fact]
    public void Health_RemainsHealthyWhenCollectionIsDisabled()
    {
        var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 8, 16, 10, 0, 0, TimeSpan.Zero));
        var health = new MonitorCollectionHealth(clock);
        health.Configure(false, 60);
        clock.Advance(TimeSpan.FromHours(1));

        var snapshot = health.Snapshot();
        Assert.Equal("disabled", snapshot.Status);
        Assert.True(snapshot.Healthy);
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan value) => _now += value;
    }
}
