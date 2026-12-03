using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

/// <summary>
/// Event published on the in-memory <see cref="IRunEventHub"/> — surfaced to
/// web and Tauri app clients over SSE via the Connect proxy.
/// </summary>
/// <param name="Kind">
///   "run.started"    — payload: <see cref="Run"/>
///   "run.step"       — payload: <see cref="RunStep"/>
///   "run.completed"  — payload: <see cref="Run"/>
///   "run.failed"     — payload: <see cref="Run"/>
///   "heartbeat"      — payload: null
/// </param>
public sealed record RunEvent(string Kind, object? Payload, DateTimeOffset Timestamp);

public interface IRunEventHub
{
    /// <summary>Publishes an event for the given run. Non-blocking; drops if no subscribers.</summary>
    void Publish(string runId, RunEvent evt);

    /// <summary>
    /// Subscribes to live events for a run. The stream completes when the run emits a terminal
    /// event or the caller cancels. Slow subscribers can lose frames; this stream has no durable
    /// replay. The HTTP endpoint reconciles persisted Session state after subscribing and polls
    /// for terminal outcomes that were missed.
    /// </summary>
    IAsyncEnumerable<RunEvent> SubscribeAsync(string runId, CancellationToken cancellationToken);
}

/// <summary>
/// In-memory, per-process event hub. A single Route instance handles all live streams. Scale-out
/// would replace this with Redis pub/sub or a similar fan-out.
/// </summary>
public sealed class RunEventHub : IRunEventHub
{
    private readonly ConcurrentDictionary<string, List<Channel<RunEvent>>> _subscribers = new();

    internal int GetSubscriberCount(string runId)
    {
        if (!_subscribers.TryGetValue(runId, out var bucket)) return 0;
        lock (bucket) return bucket.Count;
    }

    public void Publish(string runId, RunEvent evt)
    {
        if (string.IsNullOrEmpty(runId))
        {
            return;
        }
        if (!_subscribers.TryGetValue(runId, out var channels))
        {
            return;
        }
        // Copy under lock to avoid racing with subscribe/unsubscribe.
        Channel<RunEvent>[] snapshot;
        lock (channels)
        {
            snapshot = channels.ToArray();
        }
        foreach (var channel in snapshot)
        {
            // Bounded channels drop older events under pressure; slow clients still receive the
            // most recent update once they drain.
            channel.Writer.TryWrite(evt);
            if (IsTerminal(evt))
            {
                channel.Writer.TryComplete();
            }
        }
        if (IsTerminal(evt))
        {
            // Remove this bucket. Late subscriptions reconcile terminal state through Session.
            lock (channels)
                ((ICollection<KeyValuePair<string, List<Channel<RunEvent>>>>)_subscribers).Remove(new(runId, channels));
        }
    }

    public async IAsyncEnumerable<RunEvent> SubscribeAsync(string runId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(runId))
        {
            yield break;
        }
        var channel = Channel.CreateBounded<RunEvent>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        List<Channel<RunEvent>> bucket;
        while (true)
        {
            bucket = _subscribers.GetOrAdd(runId, static _ => new List<Channel<RunEvent>>());
            lock (bucket)
            {
                if (!_subscribers.TryGetValue(runId, out var current) || !ReferenceEquals(current, bucket)) continue;
                bucket.Add(channel);
                break;
            }
        }
        try
        {
            await foreach (var evt in channel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return evt;
            }
        }
        finally
        {
            lock (bucket)
            {
                bucket.Remove(channel);
                if (bucket.Count == 0)
                    ((ICollection<KeyValuePair<string, List<Channel<RunEvent>>>>)_subscribers).Remove(new(runId, bucket));
            }
            channel.Writer.TryComplete();
        }
    }

    private static bool IsTerminal(RunEvent evt) =>
        evt.Kind is "run.completed" or "run.failed" or "run.cancelled" or "run.suspended";
}
