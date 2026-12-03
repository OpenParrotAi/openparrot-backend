using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;

var phase = args.Single();
if (phase is not ("claim" or "tool" or "completed")) throw new ArgumentException("Unknown crash phase.");
var connection = Environment.GetEnvironmentVariable("OPENPARROT_CRASH_TEST_DATABASE")
    ?? throw new InvalidOperationException("An isolated test database is required.");
var services = new ServiceCollection();
services.AddDbContext<RouteDbContext>(o => o.UseNpgsql(connection));
services.AddSingleton<RouteExecutionContext>();
await using var provider = services.BuildServiceProvider();
using var scope = provider.CreateScope();
var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
await db.Database.MigrateAsync();
await db.Database.ExecuteSqlRawAsync("CREATE TABLE \"CrashTestEffects\" (\"Id\" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY)");
var queue = new RouteQueue(db);
await queue.EnqueueAsync(new AgentRequest("agent", "user", "interrupted process", ChannelKind.App,
    DateTimeOffset.UtcNow, ChatSessionId: "crash-chat"), CancellationToken.None);
var item = (await queue.DequeueNextAnyAsync(CancellationToken.None))!;
var execution = provider.GetRequiredService<RouteExecutionContext>();
using var claimScope = execution.Begin(item.QueueItemId);
await execution.BindRunAsync("crash-run", CancellationToken.None);
if (phase != "claim")
{
    // A durable external effect models a tool that has acted but has not returned yet.
    await db.Database.ExecuteSqlRawAsync("INSERT INTO \"CrashTestEffects\" DEFAULT VALUES");
}
if (phase == "completed") await execution.CompleteAsync(CancellationToken.None);
Console.WriteLine("claim-ready");
await Task.Delay(Timeout.InfiniteTimeSpan);

namespace OpenParrot.RouteCrashHarness
{
    public sealed class HarnessMarker;
}
