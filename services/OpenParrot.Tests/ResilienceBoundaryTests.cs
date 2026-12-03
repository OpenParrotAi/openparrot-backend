using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Connect.Services;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Filesystem;
using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ResilienceBoundaryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanScheduler_DisposalCancelsLoop_AndRepeatedOrConcurrentStopIsSafe(bool concurrent)
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var artifacts = new WorkflowArtifactStore(new WorkspacePathGuard(new ConfigurationBuilder().Build()));
        var scheduler = new PlanScheduler(provider.GetRequiredService<IServiceScopeFactory>(),
            new RunCompletedNotifier(NullLogger<RunCompletedNotifier>.Instance), artifacts,
            NullLogger<PlanScheduler>.Instance);
        await scheduler.StartAsync(CancellationToken.None);
        try
        {
            var dispose = scheduler.DisposeAsync().AsTask();
            var stop = concurrent ? scheduler.StopAsync(CancellationToken.None) : Task.CompletedTask;
            await Task.WhenAll(dispose, stop).WaitAsync(TimeSpan.FromSeconds(5));
            await scheduler.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            await scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await scheduler.StopAsync(CancellationToken.None); }
    }

    private static IConfiguration QueueConfig(int capacity) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["OpenParrot:Connect:Delivery:QueueCapacity"] = capacity.ToString(),
        ["OpenParrot:Connect:Delivery:MaximumQueuedBytes"] = "1024"
    }).Build();

    [Fact]
    public async Task FullDeliveryQueue_RejectsBeforeAdmission_AndKeepsAcceptedItems()
    {
        using var queue = new BoundedDeliveryQueue<string>("test", QueueConfig(1));
        await queue.QueueAsync("accepted", CancellationToken.None);
        Assert.Throws<DeliveryQueueFullException>(() => queue.QueueAsync("rejected", CancellationToken.None));
        Assert.Equal(1, queue.Count);
        await using var reader = queue.ReadAllAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("accepted", reader.Current);
        Assert.Equal(0, queue.BufferedBytes);
        await queue.QueueAsync("next", CancellationToken.None);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("next", reader.Current);
    }

    [Fact]
    public async Task DeliveryAdmission_IsBoundedByBytes_AndHonorsCancellation()
    {
        using var queue = new BoundedDeliveryQueue<string>("test", QueueConfig(10));
        Assert.Throws<DeliveryQueueFullException>(() => queue.QueueAsync(new string('x', 1024), CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => queue.QueueAsync("cancelled", cancelled.Token));
        Assert.Equal(0, queue.Count);
        await queue.QueueAsync(new string('x', 700), CancellationToken.None);
        Assert.Throws<DeliveryQueueFullException>(() => queue.QueueAsync(new string('x', 400), CancellationToken.None));
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public async Task ParallelDeliveryAdmission_NeverExceedsCapacity()
    {
        using var queue = new BoundedDeliveryQueue<int>("test", QueueConfig(7));
        var accepted = 0;
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(async () =>
        {
            try { await queue.QueueAsync(i, CancellationToken.None); Interlocked.Increment(ref accepted); }
            catch (DeliveryQueueFullException) { }
        })));
        Assert.Equal(7, accepted);
        Assert.Equal(7, queue.Count);
    }

    [Fact]
    public async Task EmailTimeout_FailsOneDelivery_ThenProcessesTheNext_WithoutResending()
    {
        using var queue = new EmailDeliveryQueue(QueueConfig(2));
        using var handler = new TimeoutThenSuccessHandler();
        var egress = new EgressChannelClient(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["OpenParrot:EgressBaseUrl"] = "http://egress" }).Build(),
            new DeliveryClientFactory(handler), new RootedFileSystem());
        using var service = new EmailDeliveryService(queue, egress, NullLogger<EmailDeliveryService>.Instance);
        var message = new EmailOutboundMessage("agent", "account", ["test@example.invalid"], null, "subject", "body");
        await queue.QueueAsync(new("one", message, DateTimeOffset.UtcNow), CancellationToken.None);
        await queue.QueueAsync(new("two", message, DateTimeOffset.UtcNow), CancellationToken.None);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.StartAsync(budget.Token);
        await handler.SecondDelivery.Task.WaitAsync(budget.Token);
        await service.StopAsync(budget.Token);
        Assert.Equal(2, handler.Calls);
    }

    private sealed class DeliveryClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class TimeoutThenSuccessHandler : HttpMessageHandler
    {
        public int Calls;
        public TaskCompletionSource SecondDelivery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Calls) == 1) throw new TaskCanceledException("dependency timeout");
            SecondDelivery.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new EgressEmailSendResult(true)) });
        }
    }

    [Fact]
    public void RatePartitions_AreBounded_ExpiredEntriesAreReclaimed_ActiveEntriesAreNotEvicted()
    {
        var clock = new ManualClock();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["OpenParrot:Connect:IngressRateLimits:MaximumPartitions"] = "2" }).Build();
        var limiter = new ConnectIngressRateLimiter(config, NullLogger<ConnectIngressRateLimiter>.Instance, clock);
        bool Acquire(string key) => limiter.Acquire(ConnectIngressRateLimitPolicies.InteractiveAgentRequest, key, "user", "app").IsAllowed;
        Assert.True(Acquire("a"));
        Assert.True(Acquire("b"));
        Assert.False(Acquire(new string('c', 10000)));
        Assert.Equal(2, limiter.PartitionCount);
        Assert.True(Acquire("a"));
        Assert.True(Acquire("a"));
        Assert.True(Acquire("a"));
        Assert.False(Acquire("a"));
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(Acquire("c"));
        Assert.Equal(1, limiter.PartitionCount);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 10, 4, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }
}
