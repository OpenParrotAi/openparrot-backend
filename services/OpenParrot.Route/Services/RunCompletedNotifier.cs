using System.Collections.Concurrent;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

/// <summary>
/// Payload published whenever an agent run reaches a terminal state. Used by the
/// <see cref="PlanScheduler"/> to react to delegation child-run completions without polling.
/// </summary>
public sealed record RunCompletedNotification(
    string RunId,
    string AgentId,
    string? CorrelationId,
    RunStatus Status,
    string FinalText,
    string? FailureReason);

/// <summary>
/// In-process pub/sub for <see cref="RunCompletedNotification"/>. Cross-process notifications are
/// not delivered — the <see cref="PlanScheduler"/> relies on a periodic reconcile sweep as
/// defense-in-depth.
/// </summary>
public interface IRunCompletedNotifier
{
    void Publish(RunCompletedNotification notification);
    IDisposable Subscribe(Func<RunCompletedNotification, CancellationToken, Task> handler);
}

public sealed class RunCompletedNotifier(ILogger<RunCompletedNotifier> logger) : IRunCompletedNotifier
{
    private readonly ConcurrentDictionary<Guid, Func<RunCompletedNotification, CancellationToken, Task>> _handlers = new();

    public void Publish(RunCompletedNotification notification)
    {
        foreach (var (id, handler) in _handlers)
        {
            // Fire-and-forget: subscriber failures must never block the publishing run.
            _ = Task.Run(async () =>
            {
                try
                {
                    await handler(notification, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "RunCompletedNotifier handler {HandlerId} failed for run {RunId}.", id, notification.RunId);
                }
            });
        }
    }

    public IDisposable Subscribe(Func<RunCompletedNotification, CancellationToken, Task> handler)
    {
        var id = Guid.NewGuid();
        _handlers[id] = handler;
        return new Subscription(() => _handlers.TryRemove(id, out _));
    }

    private sealed class Subscription(Action onDispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
            }
        }
    }
}
