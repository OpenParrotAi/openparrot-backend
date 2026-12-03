using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Pricing;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class CurrencyUsageTests(PostgresFixture postgres)
{
    [Fact]
    public async Task EuroUsage_PreservesPrecisionAcrossStatisticsChatAndLimits_AndLocksBeforeWrite()
    {
        await using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(await postgres.CreateDatabaseConnectionStringAsync("euro-usage")).Options);
        await db.Database.MigrateAsync();
        var handler = new CurrencyHandler();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://settings.test" }).Build();
        var currency = new BillingCurrencyClient(new ClientFactory(handler), configuration);
        var now = DateTimeOffset.UtcNow;
        var store = new SessionStore(db);
        var chat = await store.CreateChatAsync("agent", "user", default);
        db.Runs.Add(new RunEntity { RunId = "run", AgentId = "agent", UserId = "user", Channel = (int)ChannelKind.App, ChatSessionId = chat.ChatSessionId, CreatedAt = now });
        db.RunSteps.Add(new RunStepEntity { RunId = "run", StepId = "step", Provider = "OpenAI", Model = "gpt-4o", Status = "completed", StepType = (int)RunStepType.ModelResponse });
        await db.SaveChangesAsync();
        var statistics = new StatisticsService(db, P2PolicyTestValues.SessionPolicy(), TimeProvider.System, billingCurrency: currency);
        var submission = new UsageRecordSubmission("run", "agent", "user", ChannelKind.App, "OpenAI", "gpt-4o", 1000, 1000, 0.123456m, now, StepId: "step", UsageId: "usage") { CurrencyCode = "EUR" };
        var saved = await statistics.AddUsageRecordAsync(submission, default);
        Assert.Equal("EUR", saved.CurrencyCode);
        Assert.True(handler.Locked);
        var overview = await statistics.GetOverviewAsync(now.AddMinutes(-1), now.AddMinutes(1), default);
        var chatUsage = await statistics.GetChatUsageAsync("agent", "user", chat.ChatSessionId, default);
        Assert.Equal("EUR", overview.CurrencyCode);
        Assert.Equal(0.123456m, overview.EstimatedCost);
        Assert.Equal("EUR", chatUsage!.CurrencyCode);
        Assert.Equal(overview.EstimatedCost, chatUsage.EstimatedCost);
        handler.Locked = false;
        var limits = new UserUsageLimitService(db, currency);
        var limit = await limits.UpsertAsync("user", new UserUsageLimitUpsert(UserUsageLimitKind.Money, MoneyLimit: 1m) { CurrencyCode = "EUR" }, default);
        Assert.True(handler.Locked);
        Assert.Equal("EUR", limit.CurrencyCode);
        Assert.Equal(0.876544m, limit.RemainingAmount);
        var bytes = await JsonContent.Create(submission).ReadAsStringAsync();
        Assert.DoesNotContain("Usd", bytes, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"currencyCode\":\"EUR\"", bytes);
    }

    private sealed class ClientFactory(CurrencyHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
    private sealed class CurrencyHandler : HttpMessageHandler
    {
        public bool Locked { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.Contains("currencyCode=EUR", request.RequestUri!.Query);
                Locked = true;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new BillingCurrency("EUR", Locked)) });
        }
    }
}
