using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenParrot.Session.Data;
using OpenParrot.Session.Services;
using OpenParrot.Shared.Contracts;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class StatisticsServiceTests(PostgresFixture postgres)
{
    [Fact]
    public async Task GetProviderBudgets_ReturnsUsdAndTokenRemainingFromConfiguredCaps()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("statistics");

        {
            var options = new DbContextOptionsBuilder<SessionDbContext>()
                .UseNpgsql(databaseConnection)
                .Options;

            await using var dbContext = new SessionDbContext(options);
            await dbContext.Database.MigrateAsync();

            var now = DateTimeOffset.UtcNow;
            await SeedUsageAuthorityAsync(dbContext, "run-1", "step-1", "agent-1", "user-1", ChannelKind.App, "openai", "gpt-4o-mini", now);
            var service = new StatisticsService(dbContext, P2PolicyTestValues.SessionPolicy(), P2PolicyTestValues.TimeProviderAt(now));
            await service.AddUsageRecordAsync(new UsageRecordSubmission(
                RunId: "run-1",
                AgentId: "agent-1",
                UserId: "user-1",
                Channel: ChannelKind.App,
                Provider: "openai",
                Model: "gpt-4o-mini",
                InputTokens: 25_000,
                OutputTokens: 20_000,
                EstimatedCost: 5.44m,
                OccurredAt: now,
                StepId: "step-1",
                UsageId: "usage-1"), CancellationToken.None);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenParrot:Pricing:MonthlyMoneyCap:openai"] = "10.00",
                    ["OpenParrot:Pricing:MonthlyTokenCap:openai"] = "100000",
                    ["OpenParrot:Pricing:MonthlyTokenCap:claude"] = "50000"
                })
                .Build();

            var budgets = await service.GetProviderBudgetsAsync(config, CancellationToken.None);

            var openAi = Assert.Single(budgets, budget => budget.Provider == "openai");
            Assert.Equal(10.00m, openAi.MonthlyMoneyCap);
            Assert.Equal(5.44m, openAi.SpentMonthToDate);
            Assert.Equal(4.56m, openAi.RemainingAmount);
            Assert.Equal(ProviderBudgetSource.Admin, openAi.CapSource);
            Assert.Equal(100_000, openAi.MonthlyTokenCap);
            Assert.Equal(45_000, openAi.UsedMonthToDateTokens);
            Assert.Equal(55_000, openAi.RemainingTokens);
            Assert.Equal(ProviderBudgetSource.Admin, openAi.TokenCapSource);

            var claude = Assert.Single(budgets, budget => budget.Provider == "claude");
            Assert.Null(claude.MonthlyMoneyCap);
            Assert.Equal(50_000, claude.MonthlyTokenCap);
            Assert.Equal(50_000, claude.RemainingTokens);
        }
    }

    [Fact]
    public async Task GetUsageByProvider_IncludesCurrentDayUsageWithinSelectedRange()
    {
        var databaseConnection = await postgres.CreateDatabaseConnectionStringAsync("statistics");
        var occurredAt = new DateTimeOffset(2026, 5, 3, 16, 47, 7, TimeSpan.Zero);

        {
            var options = new DbContextOptionsBuilder<SessionDbContext>()
                .UseNpgsql(databaseConnection)
                .Options;

            await using var dbContext = new SessionDbContext(options);
            await dbContext.Database.MigrateAsync();

            await SeedUsageAuthorityAsync(dbContext, "run-1", "step-1", "jarvis", "user-1", ChannelKind.App,
                "OpenAI", "gpt-5.4-mini-2026-03-17", occurredAt);
            var service = new StatisticsService(dbContext, P2PolicyTestValues.SessionPolicy(), P2PolicyTestValues.TimeProviderAt(occurredAt));
            await service.AddUsageRecordAsync(new UsageRecordSubmission(
                RunId: "run-1",
                AgentId: "jarvis",
                UserId: "user-1",
                Channel: ChannelKind.App,
                Provider: "OpenAI",
                Model: "gpt-5.4-mini-2026-03-17",
                InputTokens: 793_286,
                OutputTokens: 9_331,
                EstimatedCost: 0.05394m,
                OccurredAt: occurredAt,
                StepId: "step-1",
                UsageId: "usage-1"), CancellationToken.None);

            var usage = await service.GetUsageByProviderAsync(
                new DateTimeOffset(2026, 4, 3, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 5, 3, 23, 59, 59, TimeSpan.Zero),
                CancellationToken.None);

            var openAi = Assert.Single(usage);
            Assert.Equal("OpenAI", openAi.Provider);
            Assert.Equal("gpt-5.4-mini-2026-03-17", openAi.Model);
            Assert.Equal(793_286, openAi.InputTokens);
            Assert.Equal(9_331, openAi.OutputTokens);
            Assert.Equal(0.05394m, openAi.EstimatedCost);
            Assert.Equal(1, openAi.RunCount);
        }
    }

    private static async Task SeedUsageAuthorityAsync(
        SessionDbContext db,
        string runId,
        string stepId,
        string agentId,
        string userId,
        ChannelKind channel,
        string provider,
        string model,
        DateTimeOffset occurredAt)
    {
        db.Runs.Add(new RunEntity
        {
            RunId = runId, AgentId = agentId, UserId = userId, Channel = (int)channel,
            Status = (int)RunStatus.Completed, CreatedAt = occurredAt
        });
        db.RunSteps.Add(new RunStepEntity
        {
            StepId = stepId, RunId = runId, StepOrder = 0, StepType = (int)RunStepType.ModelResponse,
            Status = "completed", StartedAt = occurredAt, CompletedAt = occurredAt,
            Provider = provider, Model = model
        });
        await db.SaveChangesAsync();
    }
}
