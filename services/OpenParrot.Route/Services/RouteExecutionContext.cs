using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Route.Data;

namespace OpenParrot.Route.Services;

// One generation per process. AsyncLocal scopes link singleton orchestration to the claimed row.
public sealed class RouteExecutionContext(IServiceScopeFactory scopeFactory)
{
    public static string DefaultGeneration { get; } = Guid.NewGuid().ToString("N");
    public string ProcessGeneration { get; } = DefaultGeneration;
    private readonly AsyncLocal<long?> currentClaim = new();
    // Only workers that have ended execution register here. Stop admission while cleanup is
    // pending so a persistent database fault cannot grow this process-local set indefinitely.
    private readonly ConcurrentDictionary<long, byte> pendingReconciliation = new();
    public bool HasPendingReconciliation => !pendingReconciliation.IsEmpty;
    public long[] GetPendingReconciliationIds() => pendingReconciliation.Keys.ToArray();
    public void RequireReconciliation(long queueItemId) => pendingReconciliation.TryAdd(queueItemId, 0);
    public void ReconciliationCompleted(long queueItemId) => pendingReconciliation.TryRemove(queueItemId, out _);

    public IDisposable Begin(long queueItemId)
    {
        var previous = currentClaim.Value;
        currentClaim.Value = queueItemId;
        return new Scope(() => currentClaim.Value = previous);
    }

    public async Task BindRunAsync(string runId, CancellationToken ct)
    {
        if (currentClaim.Value is not { } id) return;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var updated = await db.QueueItems.Where(x => x.Id == id && x.ProcessGeneration == ProcessGeneration)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.RunId, runId), ct);
        if (updated != 1) throw new InvalidOperationException("The Route execution claim is no longer available.");
    }

    public async Task CompleteAsync(CancellationToken ct)
    {
        if (currentClaim.Value is not { } id) return;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        await db.QueueItems.Where(x => x.Id == id && x.ProcessGeneration == ProcessGeneration)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.ExecutionCompleted, true), ct);
    }

    private sealed class Scope(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
