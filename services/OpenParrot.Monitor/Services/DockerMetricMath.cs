namespace OpenParrot.Monitor.Services;

public static class DockerMetricMath
{
    public static double? CpuPercent(long? total, long? previousTotal, long? system, long? previousSystem, int onlineCpus)
    {
        var cpuDelta = total - previousTotal;
        var systemDelta = system - previousSystem;
        return cpuDelta > 0 && systemDelta > 0 ? 100d * cpuDelta.Value / systemDelta.Value * Math.Max(1, onlineCpus) : null;
    }
}

public sealed class DockerCounterRateTracker
{
    private readonly Dictionary<string, DockerCounters> _previous = new(StringComparer.Ordinal);

    public DockerRates Observe(string containerId, DockerCounters current)
    {
        if (!_previous.TryGetValue(containerId, out var previous) || current.At <= previous.At || current.HasReset(previous))
        {
            _previous[containerId] = current;
            return new(null, null, null, null);
        }
        var seconds = (current.At - previous.At).TotalSeconds;
        _previous[containerId] = current;
        return new((current.NetworkReceiveBytes - previous.NetworkReceiveBytes) / seconds,
            (current.NetworkTransmitBytes - previous.NetworkTransmitBytes) / seconds,
            (current.BlockReadBytes - previous.BlockReadBytes) / seconds,
            (current.BlockWriteBytes - previous.BlockWriteBytes) / seconds);
    }
}

public sealed record DockerCounters(long NetworkReceiveBytes, long NetworkTransmitBytes, long BlockReadBytes, long BlockWriteBytes, DateTimeOffset At)
{
    internal bool HasReset(DockerCounters before) => NetworkReceiveBytes < before.NetworkReceiveBytes
        || NetworkTransmitBytes < before.NetworkTransmitBytes || BlockReadBytes < before.BlockReadBytes || BlockWriteBytes < before.BlockWriteBytes;
}

public sealed record DockerRates(double? NetworkReceiveBytesPerSecond, double? NetworkTransmitBytesPerSecond, double? BlockReadBytesPerSecond, double? BlockWriteBytesPerSecond);
