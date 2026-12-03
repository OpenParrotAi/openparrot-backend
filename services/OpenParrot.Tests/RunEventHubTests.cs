using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

public sealed class RunEventHubTests
{
    [Fact]
    public async Task Subscribe_ReceivesEventsInOrder_AndCompletesOnTerminalEvent()
    {
        var hub = new RunEventHub();
        var runId = "run-1";
        var received = new List<RunEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var reader = Task.Run(async () =>
        {
            await foreach (var evt in hub.SubscribeAsync(runId, cts.Token))
            {
                received.Add(evt);
            }
        });

        await WaitForSubscribersAsync(hub, runId, 1, cts.Token);
        hub.Publish(runId, new RunEvent("run.started", new { runId }, DateTimeOffset.UtcNow));
        hub.Publish(runId, new RunEvent("run.step", new { stepOrder = 1 }, DateTimeOffset.UtcNow));
        hub.Publish(runId, new RunEvent("run.completed", new { runId }, DateTimeOffset.UtcNow));

        await reader; // terminal event closes the channel, reader completes.

        Assert.Equal(3, received.Count);
        Assert.Equal("run.started", received[0].Kind);
        Assert.Equal("run.step", received[1].Kind);
        Assert.Equal("run.completed", received[2].Kind);
    }

    [Fact]
    public async Task Publish_WithNoSubscribers_IsNoOp()
    {
        var hub = new RunEventHub();
        // Must not throw.
        hub.Publish("missing", new RunEvent("run.step", new { x = 1 }, DateTimeOffset.UtcNow));
        await Task.CompletedTask;
    }

    private static async Task WaitForSubscribersAsync(RunEventHub hub, string runId, int count, CancellationToken cancellationToken)
    {
        while (hub.GetSubscriberCount(runId) < count)
        {
            await Task.Delay(1, cancellationToken);
        }
    }

    [Fact]
    public async Task TwoSubscribers_EachSeeAllEvents()
    {
        var hub = new RunEventHub();
        var runId = "run-2";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var a = new List<RunEvent>();
        var b = new List<RunEvent>();
        var ta = Task.Run(async () =>
        {
            await foreach (var evt in hub.SubscribeAsync(runId, cts.Token)) a.Add(evt);
        });
        var tb = Task.Run(async () =>
        {
            await foreach (var evt in hub.SubscribeAsync(runId, cts.Token)) b.Add(evt);
        });

        await WaitForSubscribersAsync(hub, runId, 2, cts.Token);
        hub.Publish(runId, new RunEvent("run.step", new { i = 1 }, DateTimeOffset.UtcNow));
        hub.Publish(runId, new RunEvent("run.failed", new { reason = "boom" }, DateTimeOffset.UtcNow));

        await Task.WhenAll(ta, tb);

        Assert.Equal(2, a.Count);
        Assert.Equal(2, b.Count);
        Assert.Equal("run.failed", a[^1].Kind);
        Assert.Equal("run.failed", b[^1].Kind);
    }

    [Fact]
    public async Task Subscribe_StopsWhenCancelled()
    {
        var hub = new RunEventHub();
        var runId = "run-3";
        using var cts = new CancellationTokenSource();
        var received = new List<RunEvent>();

        var reader = Task.Run(async () =>
        {
            try
            {
                await foreach (var evt in hub.SubscribeAsync(runId, cts.Token))
                {
                    received.Add(evt);
                }
            }
            catch (OperationCanceledException) { /* expected */ }
        });

        await WaitForSubscribersAsync(hub, runId, 1, CancellationToken.None);
        hub.Publish(runId, new RunEvent("run.step", new { i = 1 }, DateTimeOffset.UtcNow));
        await Task.Delay(25);
        cts.Cancel();
        await reader;

        Assert.Single(received);
    }
}
