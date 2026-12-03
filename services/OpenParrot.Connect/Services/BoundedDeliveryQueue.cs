using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace OpenParrot.Connect.Services;

public sealed class DeliveryQueueFullException : Exception
{
    public DeliveryQueueFullException() : base("Outbound delivery capacity is exhausted.") { }
}

/// <summary>Bounded best-effort admission: a full queue rejects immediately, without dropping accepted items.</summary>
public sealed class BoundedDeliveryQueue<T> : IDisposable
{
    private readonly Meter Meter = new("OpenParrot.Connect.Delivery", "1.0.0");
    private readonly Counter<long> Accepted;
    private readonly Counter<long> Rejected;
    private readonly Channel<(T Item, int Bytes, DateTimeOffset At)> channel;
    private readonly object gate = new();
    private readonly long maximumBytes;
    private readonly string name;
    private long bufferedBytes;

    public BoundedDeliveryQueue(string name, IConfiguration? configuration = null)
    {
        this.name = name;
        Accepted = Meter.CreateCounter<long>("openparrot.delivery.accepted");
        Rejected = Meter.CreateCounter<long>("openparrot.delivery.rejected");
        var capacity = configuration?.GetValue<int?>("OpenParrot:Connect:Delivery:QueueCapacity") ?? 256;
        maximumBytes = configuration?.GetValue<long?>("OpenParrot:Connect:Delivery:MaximumQueuedBytes") ?? 16777216;
        if (capacity is < 1 or > 4096 || maximumBytes is < 1024 or > 67108864)
            throw new InvalidOperationException("Outbound queue capacity must be 1–4096 items and 1024–67108864 bytes.");
        channel = Channel.CreateBounded<(T, int, DateTimeOffset)>(new BoundedChannelOptions(capacity)
        { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });
        Meter.CreateObservableGauge("openparrot.delivery.queue_depth", () => new Measurement<int>(Count, new KeyValuePair<string, object?>("channel", name)));
        Meter.CreateObservableGauge("openparrot.delivery.queue_bytes", () => new Measurement<long>(BufferedBytes, new KeyValuePair<string, object?>("channel", name)));
        Meter.CreateObservableGauge("openparrot.delivery.oldest_age_seconds", () =>
            new Measurement<double>(channel.Reader.TryPeek(out var item) ? Math.Max(0, (DateTimeOffset.UtcNow - item.At).TotalSeconds) : 0,
                new KeyValuePair<string, object?>("channel", name)));
    }

    public void Dispose() => Meter.Dispose();

    public int Count => channel.Reader.Count;
    public long BufferedBytes { get { lock (gate) return bufferedBytes; } }

    public ValueTask QueueAsync(T item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var size = JsonSerializer.SerializeToUtf8Bytes(item).Length;
        lock (gate)
        {
            if (size > maximumBytes - bufferedBytes || !channel.Writer.TryWrite((item, size, DateTimeOffset.UtcNow)))
            {
                Rejected.Add(1, new KeyValuePair<string, object?>("channel", name));
                throw new DeliveryQueueFullException();
            }
            bufferedBytes += size;
        }
        Accepted.Add(1, new KeyValuePair<string, object?>("channel", name));
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<T> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var entry in channel.Reader.ReadAllAsync(ct))
        {
            lock (gate) bufferedBytes -= entry.Bytes;
            yield return entry.Item;
        }
    }
}
