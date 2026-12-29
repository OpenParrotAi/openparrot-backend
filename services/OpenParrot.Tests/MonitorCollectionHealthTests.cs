using Microsoft.Extensions.Configuration;
using OpenParrot.Monitor.Services;
using Xunit;

namespace OpenParrot.Tests;

public sealed class MonitorCollectionHealthTests
{
    [Theory]
    [InlineData(31, "ok")]
    [InlineData(30, "due")]
    [InlineData(14, "warning")]
    [InlineData(7, "critical")]
    [InlineData(0, "expired")]
    public void Health_ReportsExpiryWithoutDisablingCollection(int days, string expected)
    {
        var now = DateTimeOffset.UtcNow;
        var path = Path.GetTempFileName();
        try
        {
            var configuration = new ConfigurationManager { ["OpenParrot:Monitoring:MeshExpiryPath"] = path };
            var health = new MonitorCollectionHealth(new AdjustableTimeProvider(now), configuration);
            Assert.Equal("unknown", health.Snapshot().Certificates?.Status);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, DateTimeOffset>
            {
                ["internal-ca"] = now.AddYears(5), ["connect"] = now.AddDays(days)
            }));
            Assert.Equal(expected, health.Snapshot().Certificates?.Status);
            Assert.True(health.Snapshot().Healthy);
        }
        finally { File.Delete(path); }
    }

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
