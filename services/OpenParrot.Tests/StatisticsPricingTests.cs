using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class StatisticsPricingTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Statistics_ReestimateOnlyMissingCosts_AcrossAllAggregates_WithoutChangingLimitsOrStorage()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("statistics-pricing");
        await using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options);
        await db.Database.MigrateAsync();
        var now = DateTimeOffset.UtcNow;
        db.UsageRecords.AddRange(Row("missing", now, null), Row("stored", now, 1m), Row("free", now, 0m));
        await db.SaveChangesAsync();
        var handler = new PricingHandler();
        using var http = new HttpClient(handler);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
            ["OpenParrot:Pricing:MonthlyMoneyCap:OpenRouter"] = "10"
        }).Build();
        var pricing = new ProviderPricingClient(new ClientFactory(http), config, NullLogger<ProviderPricingClient>.Instance);
        var stats = new StatisticsService(db, P2PolicyTestValues.SessionPolicy(), P2PolicyTestValues.TimeProviderAt(now), pricing);
        var from = now.AddDays(-1);
        var to = now.AddDays(1);
        var provider = Assert.Single(await stats.GetUsageByProviderAsync(from, to, default));
        Assert.Equal(1.205396m, provider.EstimatedCost);
        Assert.Equal(2, provider.KnownCostRecordCount);
        Assert.Equal(1, provider.ReestimatedCostRecordCount);
        Assert.Equal(0, provider.UnavailableCostRecordCount);
        Assert.Equal(1, handler.Calls);
        var overview = await stats.GetOverviewAsync(from, to, default);
        var agent = Assert.Single(await stats.GetUsageByAgentAsync(from, to, default));
        var user = Assert.Single(await stats.GetUsageByUserAsync(from, to, default));
        var point = Assert.Single(await stats.GetUsageTimeseriesAsync(from, to, "day", default));
        var budget = Assert.Single(await stats.GetProviderBudgetsAsync(config, default));
        Assert.All(new[] { overview.EstimatedCost, agent.EstimatedCost, user.EstimatedCost, point.EstimatedCost, budget.SpentMonthToDate },
            cost => Assert.Equal(provider.EstimatedCost, cost));
        Assert.All(new[] { overview.ReestimatedCostRecordCount, agent.ReestimatedCostRecordCount, user.ReestimatedCostRecordCount, point.ReestimatedCostRecordCount, budget.ReestimatedCostRecordCount }, count => Assert.Equal(1, count));
        Assert.Equal(8.794604m, budget.RemainingAmount);

        handler.InputRate = 0.2m;
        var changed = Assert.Single(await stats.GetUsageByProviderAsync(from, to, default));
        Assert.Equal(1.392193m, changed.EstimatedCost);
        var limit = await new UserUsageLimitService(db).GetStatusAsync("user-1", default);
        Assert.Equal(1m, limit.EstimatedCost);
        Assert.True(limit.HasPartialCost);
        await db.SaveChangesAsync();
        Assert.Null((await db.UsageRecords.AsNoTracking().SingleAsync(x => x.UsageId == "missing")).EstimatedCost);
        Assert.Equal(0m, (await db.UsageRecords.AsNoTracking().SingleAsync(x => x.UsageId == "free")).EstimatedCost);
        Assert.Equal(1m, (await db.UsageRecords.AsNoTracking().SingleAsync(x => x.UsageId == "stored")).EstimatedCost);

        handler.Available = false;
        var unavailable = Assert.Single(await stats.GetUsageByProviderAsync(from, to, default));
        Assert.Equal(1m, unavailable.EstimatedCost);
        Assert.Equal(1, unavailable.UnavailableCostRecordCount);
        Assert.Equal(0, unavailable.ReestimatedCostRecordCount);
        Assert.Null(Assert.Single(await stats.GetProviderBudgetsAsync(config, default)).RemainingAmount);
    }

    [Fact]
    public async Task MissingPricesOrTokens_RemainUnknown_AndStoredZeroDoesNotFetchPrices()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("statistics-missing");
        await using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options);
        await db.Database.MigrateAsync();
        var now = DateTimeOffset.UtcNow;
        using var http = new HttpClient(new PricingHandler());
        var pricing = new ProviderPricingClient(new ClientFactory(http), new ConfigurationBuilder().Build(), NullLogger<ProviderPricingClient>.Instance);
        var stats = new StatisticsService(db, P2PolicyTestValues.SessionPolicy(), P2PolicyTestValues.TimeProviderAt(now), pricing);
        var missingTokens = Row("tokens", now, null); missingTokens.OutputTokens = null;
        var otherProvider = Row("other-provider", now, null); otherProvider.Provider = "OpenAI";
        var otherModel = Row("other-model", now, null); otherModel.Model = "unknown/model";
        var partial = Row("partial", now, null); partial.Model = "partial/model";
        db.UsageRecords.AddRange(missingTokens, otherProvider, otherModel, partial);
        await db.SaveChangesAsync();
        var overview = await stats.GetOverviewAsync(now.AddDays(-1), now.AddDays(1), default);
        Assert.Equal(0m, overview.EstimatedCost);
        Assert.Equal(4, overview.UnavailableCostRecordCount);
        Assert.Equal(0, overview.ReestimatedCostRecordCount);

        var handler = new PricingHandler();
        using var noFetchHttp = new HttpClient(handler);
        var noFetchStats = new StatisticsService(db, P2PolicyTestValues.SessionPolicy(), P2PolicyTestValues.TimeProviderAt(now),
            new ProviderPricingClient(new ClientFactory(noFetchHttp), new ConfigurationBuilder().Build(), NullLogger<ProviderPricingClient>.Instance));
        db.UsageRecords.Add(Row("free-only", now.AddDays(-3), 0m));
        await db.SaveChangesAsync();
        var free = await noFetchStats.GetOverviewAsync(now.AddDays(-4), now.AddDays(-2), default);
        Assert.Equal(0m, free.EstimatedCost);
        Assert.Equal(1, free.KnownCostRecordCount);
        Assert.Equal(0, free.UnavailableCostRecordCount);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ChatUsageReusesStatisticsPricingWithoutChangingStorageOrFetchingForForeignChats()
    {
        var connection = await postgres.CreateDatabaseConnectionStringAsync("chat-pricing");
        await using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options);
        await db.Database.MigrateAsync();
        var now = DateTimeOffset.UtcNow;
        var chat = await new SessionStore(db).CreateChatAsync("agent-1", "user-1", default);
        var rows = new[] { Row("missing", now, null), Row("stored", now, 1m), Row("free", now, 0m), Row("unavailable", now, null) };
        foreach (var row in rows) row.ChatSessionId = chat.ChatSessionId;
        rows[3].Model = "unknown/model";
        db.UsageRecords.AddRange(rows);
        await db.SaveChangesAsync();
        var handler = new PricingHandler();
        using var http = new HttpClient(handler);
        var pricing = new ProviderPricingClient(new ClientFactory(http), new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://settings.test" }).Build(), NullLogger<ProviderPricingClient>.Instance);
        var stats = new StatisticsService(db, P2PolicyTestValues.SessionPolicy(), P2PolicyTestValues.TimeProviderAt(now), pricing);
        Assert.Null(await stats.GetChatUsageAsync("agent-1", "foreign", chat.ChatSessionId, default));
        Assert.Equal(0, handler.Calls);
        var result = (await stats.GetChatUsageAsync("agent-1", "user-1", chat.ChatSessionId, default))!;
        Assert.Equal(1.205396m, result.EstimatedCost);
        Assert.Equal(2, result.KnownCostRecordCount);
        Assert.Equal(1, result.ReestimatedCostRecordCount);
        Assert.Equal(1, result.UnavailableCostRecordCount);
        Assert.Equal(2, await db.UsageRecords.CountAsync(x => x.EstimatedCost == null));
        Assert.Equal(0m, (await db.UsageRecords.SingleAsync(x => x.UsageId == "free")).EstimatedCost);
    }

    private static UsageRecordEntity Row(string id, DateTimeOffset now, decimal? cost) => new()
    {
        UsageId = id, RunId = "run-1", AgentId = "agent-1", UserId = "user-1", Channel = (int)ChannelKind.App,
        Provider = "OpenRouter", Model = "openai/gpt-6-luna", InputTokens = 1_867_964, OutputTokens = 37_200,
        EstimatedCost = cost, OccurredAt = now
    };

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class PricingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public decimal InputRate { get; set; } = 0.1m;
        public bool Available { get; set; } = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal("/api/settings/runtime/provider-pricing", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(Available ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
            {
                Content = JsonContent.Create(new[] { new ProviderPricingSnapshot("OpenRouter",
                    [new("openai/gpt-6-luna", InputRate, 0.5m), new("partial/model", 0.1m, null)], null) })
            });
        }
    }
}
