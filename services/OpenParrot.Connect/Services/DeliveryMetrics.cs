using System.Diagnostics.Metrics;

namespace OpenParrot.Connect.Services;

internal static class DeliveryMetrics
{
    private static readonly Meter Meter = new("OpenParrot.Connect.Delivery.Outcomes", "1.0.0");
    private static readonly Counter<long> Sent = Meter.CreateCounter<long>("openparrot.delivery.sent");
    private static readonly Counter<long> Failed = Meter.CreateCounter<long>("openparrot.delivery.failed");
    public static void Record(string channel, bool success) => (success ? Sent : Failed)
        .Add(1, new KeyValuePair<string, object?>("channel", channel));
}
