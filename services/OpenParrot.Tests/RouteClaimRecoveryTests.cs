using System.Net;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class RouteClaimRecoveryTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData("claim")]
    [InlineData("tool")]
    [InlineData("completed")]
    public async Task HardProcessKill_PreservesClaim_AndDoesNotRepeatDurableEffects(string phase)
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("route-process-kill");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(OpenParrot.RouteCrashHarness.HarnessMarker).Assembly.Location);
        start.ArgumentList.Add(phase);
        start.Environment["OPENPARROT_CRASH_TEST_DATABASE"] = connection;
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string? line;
            do { line = await process.StandardOutput.ReadLineAsync(budget.Token); }
            while (line is not null && line != "claim-ready");
            Assert.True(line == "claim-ready", "Crash harness failed to claim work.");
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(budget.Token);
            await errors;
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }

        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(o => o.UseNpgsql(connection));
        services.AddSingleton<RouteExecutionContext>();
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
        var row = await db.QueueItems.AsNoTracking().SingleAsync();
        Assert.Equal("crash-run", row.RunId);
        Assert.NotEqual(provider.GetRequiredService<RouteExecutionContext>().ProcessGeneration, row.ProcessGeneration);
        Assert.Single(await db.ChatActivities.ToListAsync());
        using var handler = new SessionHandler(phase == "completed" ? RunStatus.Completed : RunStatus.Running);
        var recovery = new RouteClaimRecoveryService(provider.GetRequiredService<IServiceScopeFactory>(), new Factory(handler),
            new ConfigurationBuilder().Build(), provider.GetRequiredService<RouteExecutionContext>(), NullLogger<RouteClaimRecoveryService>.Instance);
        Assert.True(await recovery.RecoverOneAsync(CancellationToken.None));
        Assert.False(await recovery.RecoverOneAsync(CancellationToken.None));
        Assert.Empty(await db.QueueItems.AsNoTracking().ToListAsync());
        Assert.Empty(await db.ChatActivities.AsNoTracking().ToListAsync());
        Assert.Null(await new RouteQueue(db).DequeueNextAnyAsync(CancellationToken.None));
        Assert.Equal(phase == "completed" ? 0 : 1, await db.DeadLetters.CountAsync());
        Assert.Equal(phase == "claim" ? 0 : 1,
            await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::integer AS \"Value\" FROM \"CrashTestEffects\"").SingleAsync());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(RunStatus.Running, false)]
    [InlineData(RunStatus.Completed, true)]
    [InlineData(RunStatus.WaitingForInput, true)]
    public async Task Restart_ReconcilesClaims_WithoutAutomaticReplay(RunStatus? persistedStatus, bool preserved)
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("route-claim-recovery");
        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(o => o.UseNpgsql(connection));
        services.AddScoped<RouteQueue>();
        services.AddSingleton<RouteExecutionContext>();
        await using var provider = services.BuildServiceProvider();
        long id;
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest("agent", "user", "side effects unknown", ChannelKind.App,
                DateTimeOffset.UtcNow, CorrelationId: "task-id", ChatSessionId: "chat"), CancellationToken.None);
            var claimed = (await queue.DequeueNextAnyAsync(CancellationToken.None))!;
            id = claimed.QueueItemId;
            Assert.Null(await queue.DequeueNextAnyAsync(CancellationToken.None));
            var row = await db.QueueItems.SingleAsync();
            Assert.Equal("side effects unknown", row.Message);
            row.ProcessGeneration = "previous-process";
            row.RunId = persistedStatus is null ? null : "run-id";
            await db.SaveChangesAsync();
        }
        using var handler = new SessionHandler(persistedStatus);
        var recovery = new RouteClaimRecoveryService(provider.GetRequiredService<IServiceScopeFactory>(), new Factory(handler),
            new ConfigurationBuilder().Build(), provider.GetRequiredService<RouteExecutionContext>(), NullLogger<RouteClaimRecoveryService>.Instance);
        Assert.True(await recovery.RecoverOneAsync(CancellationToken.None));
        Assert.False(await recovery.RecoverOneAsync(CancellationToken.None));
        using var verification = provider.CreateScope();
        var final = verification.ServiceProvider.GetRequiredService<RouteDbContext>();
        Assert.Empty(await final.QueueItems.ToListAsync());
        Assert.Empty(await final.ChatActivities.ToListAsync());
        Assert.Equal(preserved ? 0 : 1, await final.DeadLetters.CountAsync());
        Assert.Equal(!preserved, handler.TaskFailed);
        if (!preserved) Assert.Contains("manual review", (await final.DeadLetters.SingleAsync()).LastError);
        if (persistedStatus == RunStatus.Completed) Assert.False(handler.RunUpdated);
    }

    [Fact]
    public async Task Recovery_DoesNotSelectCurrentGenerationWhileWorkerIsLive()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("route-live-claim");
        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(o => o.UseNpgsql(connection));
        services.AddScoped<RouteQueue>();
        services.AddSingleton<RouteExecutionContext>();
        await using var provider = services.BuildServiceProvider();
        using (var setup = provider.CreateScope())
        {
            await setup.ServiceProvider.GetRequiredService<RouteDbContext>().Database.MigrateAsync();
            var queue = setup.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest("agent", "user", "running", ChannelKind.App,
                DateTimeOffset.UtcNow, ChatSessionId: "chat"), CancellationToken.None);
            await queue.DequeueNextAnyAsync(CancellationToken.None);
        }
        using var handler = new SessionHandler(RunStatus.Running);
        var recovery = new RouteClaimRecoveryService(provider.GetRequiredService<IServiceScopeFactory>(), new Factory(handler),
            new ConfigurationBuilder().Build(), provider.GetRequiredService<RouteExecutionContext>(), NullLogger<RouteClaimRecoveryService>.Instance);
        Assert.False(await recovery.RecoverOneAsync(CancellationToken.None));
        using var verification = provider.CreateScope();
        var db = verification.ServiceProvider.GetRequiredService<RouteDbContext>();
        Assert.Single(await db.QueueItems.ToListAsync());
        Assert.Single(await db.ChatActivities.ToListAsync());
        Assert.Empty(await db.DeadLetters.ToListAsync());
        Assert.False(handler.RunUpdated);
    }

    [Fact]
    public async Task SessionOutage_KeepsReconciliationPending_AfterPartialRunUpdate()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("route-claim-outage");
        var services = new ServiceCollection();
        services.AddDbContext<RouteDbContext>(o => o.UseNpgsql(connection));
        services.AddScoped<RouteQueue>();
        services.AddSingleton<RouteExecutionContext>();
        await using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            await db.Database.MigrateAsync();
            var queue = scope.ServiceProvider.GetRequiredService<RouteQueue>();
            await queue.EnqueueAsync(new AgentRequest("agent", "user", "message", ChannelKind.App, DateTimeOffset.UtcNow,
                CorrelationId: "task-id", ChatSessionId: "chat"), CancellationToken.None);
            await queue.DequeueNextAnyAsync(CancellationToken.None);
            var row = await db.QueueItems.SingleAsync();
            row.ProcessGeneration = "previous-process";
            row.RunId = "run-id";
            await db.SaveChangesAsync();
        }
        using var handler = new SessionHandler(RunStatus.Running) { FailTaskUpdate = true };
        var recovery = new RouteClaimRecoveryService(provider.GetRequiredService<IServiceScopeFactory>(), new Factory(handler),
            new ConfigurationBuilder().Build(), provider.GetRequiredService<RouteExecutionContext>(), NullLogger<RouteClaimRecoveryService>.Instance);
        await Assert.ThrowsAsync<HttpRequestException>(() => recovery.RecoverOneAsync(CancellationToken.None));
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RouteDbContext>();
            Assert.Single(await db.QueueItems.ToListAsync());
            Assert.Single(await db.ChatActivities.ToListAsync());
            Assert.Empty(await db.DeadLetters.ToListAsync());
            Assert.Null(await scope.ServiceProvider.GetRequiredService<RouteQueue>().DequeueNextAnyAsync(CancellationToken.None));
        }
        handler.FailTaskUpdate = false;
        Assert.True(await recovery.RecoverOneAsync(CancellationToken.None));
        using var finalScope = provider.CreateScope();
        var final = finalScope.ServiceProvider.GetRequiredService<RouteDbContext>();
        Assert.Empty(await final.QueueItems.ToListAsync());
        Assert.Empty(await final.ChatActivities.ToListAsync());
        Assert.Single(await final.DeadLetters.ToListAsync());
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
    private sealed class SessionHandler(RunStatus? status) : HttpMessageHandler
    {
        public bool TaskFailed { get; private set; }
        public bool RunUpdated { get; private set; }
        public bool FailTaskUpdate { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(status is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new Run("run-id", "agent", "user",
                        ChannelKind.App, status.Value, DateTimeOffset.UtcNow), options: new JsonSerializerOptions(JsonSerializerDefaults.Web)
                        { Converters = { new JsonStringEnumConverter() } }) });
            if (request.RequestUri!.AbsolutePath.Contains("/by-correlation/"))
            {
                if (FailTaskUpdate) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                TaskFailed = true;
            }
            if (request.Method == HttpMethod.Put) { RunUpdated = true; status = RunStatus.Failed; }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true }) });
        }
    }
}
