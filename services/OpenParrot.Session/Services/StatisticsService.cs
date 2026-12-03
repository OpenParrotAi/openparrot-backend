using Microsoft.EntityFrameworkCore;
using OpenParrot.Session.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Pricing;

namespace OpenParrot.Session.Services;

/// <summary>
/// Aggregates usage telemetry persisted in <see cref="UsageRecordEntity"/>
/// alongside operational counts from runs / tasks for the admin Statistics
/// surface. PostgreSQL performs the range filtering and the bounded result
/// sets are aggregated in memory for the admin dashboard.
/// </summary>
public sealed class StatisticsService(SessionDbContext dbContext, SessionPolicyOptions policy, TimeProvider timeProvider, ProviderPricingClient? pricingClient = null, BillingCurrencyClient? billingCurrency = null)
{
    private string currencyCode = "USD";
    public async Task<StatisticsOverview> GetOverviewAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var usage = await LoadUsageAsync(from, to, cancellationToken);

        var inputTokens = usage.Sum(x => (long)(x.InputTokens ?? 0));
        var outputTokens = usage.Sum(x => (long)(x.OutputTokens ?? 0));
        var estimatedCost = usage.Sum(x => x.EstimatedCost ?? 0m);

        var currentTasks = dbContext.Tasks.AsNoTracking()
            .Where(x => x.CreatedAt >= from && x.CreatedAt < to)
            .Select(x => new { x.TaskId, x.Status });
        var historicalTasks = dbContext.TaskStatistics.AsNoTracking()
            .Where(x => x.CreatedAt >= from && x.CreatedAt < to && !dbContext.Tasks.Any(task => task.TaskId == x.TaskId))
            .Select(x => new { x.TaskId, x.Status });
        var taskRows = await currentTasks.Concat(historicalTasks)
            .GroupBy(x => x.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var taskTotal = taskRows.Sum(r => r.Count);
        var tasksByStatus = taskRows.ToDictionary(
            r => ((AgentTaskStatus)r.Status).ToString(),
            r => r.Count,
            StringComparer.Ordinal);

        var runs = await LoadRunsAsync(from, to, cancellationToken);
        var runRows = runs.GroupBy(x => x.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToList();
        var runTotal = runRows.Sum(r => r.Count);
        var runsByStatus = runRows.ToDictionary(
            r => ((RunStatus)r.Status).ToString(),
            r => r.Count,
            StringComparer.Ordinal);

        var distinctUsers = runs.Where(x => !string.IsNullOrEmpty(x.UserId)).Select(x => x.UserId).Distinct().Count();
        var distinctAgents = runs.Select(x => x.AgentId).Distinct().Count();

        return new StatisticsOverview(
            From: from,
            To: to,
            UserCount: distinctUsers,
            AgentCount: distinctAgents,
            TaskTotal: taskTotal,
            TasksByStatus: tasksByStatus,
            JobCount: 0,
            JobsEnabled: 0,
            JobsDisabled: 0,
            RunTotal: runTotal,
            RunsByStatus: runsByStatus,
            InputTokens: inputTokens,
            OutputTokens: outputTokens,
            EstimatedCost: decimal.Round(estimatedCost, 6, MidpointRounding.AwayFromZero),
            UsageRecordCount: usage.Count,
            KnownCostRecordCount: usage.Count(x => x.EstimatedCost.HasValue && !x.IsReestimated),
            ReestimatedCostRecordCount: usage.Count(x => x.IsReestimated),
            UnavailableCostRecordCount: usage.Count(x => !x.EstimatedCost.HasValue)) { CurrencyCode = currencyCode };
    }

    public async Task<IReadOnlyList<StatisticsProviderUsage>> GetUsageByProviderAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var usage = await LoadUsageAsync(from, to, cancellationToken);
        return usage
            .GroupBy(x => new { x.Provider, x.Model })
            .Select(g => new StatisticsProviderUsage(
                g.Key.Provider,
                g.Key.Model,
                g.Sum(x => (long)(x.InputTokens ?? 0)),
                g.Sum(x => (long)(x.OutputTokens ?? 0)),
                decimal.Round(g.Sum(x => x.EstimatedCost ?? 0m), 6, MidpointRounding.AwayFromZero),
                g.Select(x => x.RunId).Distinct().Count(),
                g.Count(),
                g.Max(x => (DateTimeOffset?)x.OccurredAt),
                g.Count(x => x.EstimatedCost.HasValue && !x.IsReestimated),
                g.Count(x => x.IsReestimated),
                g.Count(x => !x.EstimatedCost.HasValue)) { CurrencyCode = currencyCode })
            .OrderByDescending(x => x.EstimatedCost)
            .ThenByDescending(x => x.InputTokens + x.OutputTokens)
            .ToList();
    }

    public async Task<IReadOnlyList<StatisticsAgentUsage>> GetUsageByAgentAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var usage = await LoadUsageAsync(from, to, cancellationToken);
        return usage
            .GroupBy(x => x.AgentId)
            .Select(g => new StatisticsAgentUsage(
                g.Key,
                g.Sum(x => (long)(x.InputTokens ?? 0)),
                g.Sum(x => (long)(x.OutputTokens ?? 0)),
                decimal.Round(g.Sum(x => x.EstimatedCost ?? 0m), 6, MidpointRounding.AwayFromZero),
                g.Select(x => x.RunId).Distinct().Count(),
                g.Count(),
                g.Max(x => (DateTimeOffset?)x.OccurredAt),
                g.Count(x => x.EstimatedCost.HasValue && !x.IsReestimated),
                g.Count(x => x.IsReestimated),
                g.Count(x => !x.EstimatedCost.HasValue)) { CurrencyCode = currencyCode })
            .OrderByDescending(x => x.EstimatedCost)
            .ThenByDescending(x => x.InputTokens + x.OutputTokens)
            .ToList();
    }

    public async Task<IReadOnlyList<StatisticsUserUsage>> GetUsageByUserAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var usage = await LoadUsageAsync(from, to, cancellationToken);
        return usage
            .Where(x => !string.IsNullOrEmpty(x.UserId))
            .GroupBy(x => x.UserId!)
            .Select(g => new StatisticsUserUsage(
                g.Key,
                g.Sum(x => (long)(x.InputTokens ?? 0)),
                g.Sum(x => (long)(x.OutputTokens ?? 0)),
                decimal.Round(g.Sum(x => x.EstimatedCost ?? 0m), 6, MidpointRounding.AwayFromZero),
                g.Select(x => x.RunId).Distinct().Count(),
                g.Count(),
                g.Max(x => (DateTimeOffset?)x.OccurredAt),
                g.Count(x => x.EstimatedCost.HasValue && !x.IsReestimated),
                g.Count(x => x.IsReestimated),
                g.Count(x => !x.EstimatedCost.HasValue)) { CurrencyCode = currencyCode })
            .OrderByDescending(x => x.EstimatedCost)
            .ThenByDescending(x => x.InputTokens + x.OutputTokens)
            .ToList();
    }

    public async Task<IReadOnlyList<StatisticsTimePoint>> GetUsageTimeseriesAsync(DateTimeOffset from, DateTimeOffset to, string bucket, CancellationToken cancellationToken)
    {
        var usage = await LoadUsageAsync(from, to, cancellationToken);
        var bucketSize = string.Equals(bucket, "hour", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromHours(1)
            : TimeSpan.FromDays(1);

        return usage
            .GroupBy(r => new
            {
                Bucket = TruncateToBucket(r.OccurredAt, bucketSize),
                r.Provider
            })
            .Select(g => new StatisticsTimePoint(
                g.Key.Bucket,
                g.Key.Provider,
                g.Sum(x => (long)(x.InputTokens ?? 0)),
                g.Sum(x => (long)(x.OutputTokens ?? 0)),
                decimal.Round(g.Sum(x => x.EstimatedCost ?? 0m), 6, MidpointRounding.AwayFromZero),
                g.Count(x => x.EstimatedCost.HasValue && !x.IsReestimated),
                g.Count(x => x.IsReestimated),
                g.Count(x => !x.EstimatedCost.HasValue)) { CurrencyCode = currencyCode })
            .OrderBy(p => p.Bucket)
            .ThenBy(p => p.Provider, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<StatisticsProviderBudget>> GetProviderBudgetsAsync(IConfiguration config, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var usage = await LoadUsageAsync(monthStart, now.AddDays(1), cancellationToken);

        var rows = usage
            .GroupBy(x => x.Provider)
            .Select(g => new
            {
                Provider = g.Key,
                InputTokens = g.Sum(x => (long)(x.InputTokens ?? 0)),
                OutputTokens = g.Sum(x => (long)(x.OutputTokens ?? 0)),
                EstimatedCost = g.Sum(x => x.EstimatedCost ?? 0m),
                RecordCount = g.Count(),
                KnownCostRecordCount = g.Count(x => x.EstimatedCost.HasValue && !x.IsReestimated),
                ReestimatedCostRecordCount = g.Count(x => x.IsReestimated),
                UnavailableCostRecordCount = g.Count(x => !x.EstimatedCost.HasValue)
            })
            .ToList();

        var capSection = config.GetSection("OpenParrot:Pricing:MonthlyMoneyCap");
        if (!capSection.Exists() && currencyCode == "USD") capSection = config.GetSection("OpenParrot:Pricing:MonthlyCapUsd");
        var tokenCapSection = config.GetSection("OpenParrot:Pricing:MonthlyTokenCap");
        var providers = new HashSet<string>(rows.Select(r => r.Provider), StringComparer.OrdinalIgnoreCase);
        if (capSection.Exists())
        {
            foreach (var entry in capSection.GetChildren())
            {
                if (!string.IsNullOrWhiteSpace(entry.Key))
                {
                    providers.Add(entry.Key);
                }
            }
        }
        if (tokenCapSection.Exists())
        {
            foreach (var entry in tokenCapSection.GetChildren())
            {
                if (!string.IsNullOrWhiteSpace(entry.Key))
                {
                    providers.Add(entry.Key);
                }
            }
        }

        var results = new List<StatisticsProviderBudget>(providers.Count);
        foreach (var provider in providers.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var row = rows.FirstOrDefault(r => string.Equals(r.Provider, provider, StringComparison.OrdinalIgnoreCase));
            var cap = ParseDecimal(capSection.GetSection(provider).Value);
            var tokenCap = ParseLong(tokenCapSection.GetSection(provider).Value);

            var spent = row?.EstimatedCost ?? 0m;
            var usedTokens = (row?.InputTokens ?? 0L) + (row?.OutputTokens ?? 0L);
            results.Add(new StatisticsProviderBudget(
                Provider: provider,
                MonthlyMoneyCap: cap,
                SpentMonthToDate: decimal.Round(spent, 6, MidpointRounding.AwayFromZero),
                RemainingAmount: cap is null || row?.UnavailableCostRecordCount > 0 ? null : decimal.Round(cap.Value - spent, 6, MidpointRounding.AwayFromZero),
                CapSource: cap is null ? ProviderBudgetSource.None : ProviderBudgetSource.Admin,
                MonthlyTokenCap: tokenCap,
                UsedMonthToDateTokens: usedTokens,
                RemainingTokens: tokenCap is null ? null : tokenCap.Value - usedTokens,
                TokenCapSource: tokenCap is null ? ProviderBudgetSource.None : ProviderBudgetSource.Admin,
                BillingSource: ProviderBudgetSource.None,
                ExternalAvailableAmount: null,
                ExternalTotalGrantedAmount: null,
                LiveFetchedAt: null,
                LiveError: null,
                InputTokens: row?.InputTokens ?? 0L,
                OutputTokens: row?.OutputTokens ?? 0L,
                RecordCount: row?.RecordCount ?? 0,
                MonthStartUtc: monthStart,
                KnownCostRecordCount: row?.KnownCostRecordCount ?? 0,
                ReestimatedCostRecordCount: row?.ReestimatedCostRecordCount ?? 0,
                UnavailableCostRecordCount: row?.UnavailableCostRecordCount ?? 0) { CurrencyCode = currencyCode });
        }

        return results;
    }

    public async Task<ChatSessionUsage?> GetChatUsageAsync(string agentId, string userId, string chatSessionId, CancellationToken cancellationToken)
    {
        // Origin chat ownership is checked separately: delegated runs may have a different agent.
        var ownsChat = await dbContext.ChatSessions.AsNoTracking().AnyAsync(chat =>
            chat.ChatSessionId == chatSessionId && chat.AgentId == agentId && chat.UserId == userId
            && chat.Channel == (int)ChannelKind.App, cancellationToken);
        if (!ownsChat) return null;

        var records = await dbContext.UsageRecords.AsNoTracking()
            .Where(record => record.ChatSessionId == chatSessionId && record.UserId == userId
                && record.Channel == (int)ChannelKind.App)
            .ToListAsync(cancellationToken);
        var usage = await ResolveCostsAsync(records, cancellationToken);
        return new ChatSessionUsage(
            records.Sum(record => (long)(record.InputTokens ?? 0)),
            records.Sum(record => (long)(record.OutputTokens ?? 0)),
            decimal.Round(usage.Sum(record => record.EstimatedCost ?? 0m), 6, MidpointRounding.AwayFromZero),
            records.Count,
            usage.Count(record => record.EstimatedCost.HasValue && !record.IsReestimated),
            usage.Count(record => record.IsReestimated),
            usage.Count(record => !record.EstimatedCost.HasValue),
            records.Count(record => !record.InputTokens.HasValue),
            records.Count(record => !record.OutputTokens.HasValue),
            records.Min(record => (DateTimeOffset?)record.OccurredAt),
            records.Max(record => (DateTimeOffset?)record.OccurredAt),
            policy.UsageDays) { CurrencyCode = currencyCode };
    }

    public async Task<UsageRecordEntity> AddUsageRecordAsync(UsageRecordSubmission submission, CancellationToken cancellationToken)
    {
        ValidateUsageShape(submission);
        var currency = billingCurrency is null ? submission.CurrencyCode : (await billingCurrency.GetAsync(true, cancellationToken, submission.CurrencyCode)).CurrencyCode;
        if (!BillingCurrencies.IsSupported(submission.CurrencyCode) || submission.CurrencyCode != currency)
            throw new ArgumentException("Currency does not match the installation.");
        var usageId = submission.UsageId!.Trim();
        var existing = await dbContext.UsageRecords.AsNoTracking()
            .SingleOrDefaultAsync(record => record.UsageId == usageId, cancellationToken);
        if (existing is not null)
            return existing;

        var run = await dbContext.Runs.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.RunId == submission.RunId, cancellationToken)
            ?? throw new ArgumentException("runId does not identify a stored run.");
        if (!string.Equals(run.AgentId, submission.AgentId, StringComparison.Ordinal)
            || !string.Equals(run.UserId, submission.UserId, StringComparison.Ordinal)
            || run.Channel != (int)submission.Channel
            || (!string.IsNullOrWhiteSpace(submission.JobId) && !string.Equals(run.JobId, submission.JobId, StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(submission.CorrelationId) && !string.Equals(run.CorrelationId, submission.CorrelationId, StringComparison.Ordinal)))
            throw new ArgumentException("The usage record does not match the stored run subject or resource claims.");

        var step = await dbContext.RunSteps.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.StepId == submission.StepId && candidate.RunId == submission.RunId, cancellationToken)
            ?? throw new ArgumentException("stepId does not identify a step belonging to the stored run.");
        if (!string.Equals(step.Provider, submission.Provider, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(step.Model, submission.Model, StringComparison.Ordinal))
            throw new ArgumentException("provider or model does not match the stored run step.");

        var entity = new UsageRecordEntity
        {
            UsageId = usageId,
            RunId = submission.RunId,
            ChatSessionId = run.ChatSessionId,
            StepId = string.IsNullOrWhiteSpace(submission.StepId) ? null : submission.StepId,
            AgentId = submission.AgentId,
            UserId = string.IsNullOrWhiteSpace(submission.UserId) ? null : submission.UserId,
            Channel = (int)submission.Channel,
            Provider = submission.Provider,
            Model = submission.Model,
            InputTokens = submission.InputTokens,
            OutputTokens = submission.OutputTokens,
            EstimatedCost = submission.EstimatedCost,
            CurrencyCode = currency,
            OccurredAt = submission.OccurredAt == default ? DateTimeOffset.UtcNow : submission.OccurredAt,
            JobId = string.IsNullOrWhiteSpace(submission.JobId) ? null : submission.JobId,
            CorrelationId = string.IsNullOrWhiteSpace(submission.CorrelationId) ? null : submission.CorrelationId
        };

        dbContext.UsageRecords.Add(entity);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            dbContext.Entry(entity).State = EntityState.Detached;
            existing = await dbContext.UsageRecords.AsNoTracking()
                .SingleOrDefaultAsync(record => record.UsageId == usageId, cancellationToken);
            if (existing is not null)
                return existing;
            throw;
        }
        return entity;
    }

    private void ValidateUsageShape(UsageRecordSubmission submission)
    {
        if (string.IsNullOrWhiteSpace(submission.UsageId) || submission.UsageId.Length > policy.MaximumUsageIdLength)
            throw new ArgumentException($"usageId is required and must not exceed {policy.MaximumUsageIdLength} characters.");
        if (string.IsNullOrWhiteSpace(submission.RunId) || string.IsNullOrWhiteSpace(submission.StepId)
            || string.IsNullOrWhiteSpace(submission.AgentId) || string.IsNullOrWhiteSpace(submission.UserId))
            throw new ArgumentException("runId, stepId, agentId and userId are required.");
        if (string.IsNullOrWhiteSpace(submission.Provider) || submission.Provider.Length > policy.MaximumProviderLength
            || string.IsNullOrWhiteSpace(submission.Model) || submission.Model.Length > policy.MaximumModelLength)
            throw new ArgumentException("provider or model is missing or exceeds its configured length.");
        if (submission.InputTokens is < 0 || submission.InputTokens > policy.MaximumInputTokens
            || submission.OutputTokens is < 0 || submission.OutputTokens > policy.MaximumOutputTokens
            || submission.EstimatedCost is < 0 || submission.EstimatedCost > policy.MaximumEstimatedCost)
            throw new ArgumentException("Usage values must be nonnegative and within the configured bounds.");

        var now = timeProvider.GetUtcNow();
        if (submission.OccurredAt == default
            || submission.OccurredAt < now.AddMinutes(-policy.OccurrencePastAllowanceMinutes)
            || submission.OccurredAt > now.AddMinutes(policy.OccurrenceFutureAllowanceMinutes))
            throw new ArgumentException("occurredAt is outside the configured occurrence-time allowance.");
    }

    private async Task<List<StatisticsUsage>> LoadUsageAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var records = await dbContext.UsageRecords
            .AsNoTracking()
            .Where(record => record.OccurredAt >= from && record.OccurredAt < to)
            .ToListAsync(cancellationToken);
        return await ResolveCostsAsync(records, cancellationToken);
    }

    private async Task<List<StatisticsUsage>> ResolveCostsAsync(List<UsageRecordEntity> records, CancellationToken cancellationToken)
    {
        currencyCode = billingCurrency is null ? records.FirstOrDefault()?.CurrencyCode ?? "USD" : (await billingCurrency.GetAsync(false, cancellationToken)).CurrencyCode;
        if (records.Any(record => record.CurrencyCode != currencyCode)) throw new InvalidOperationException("Mixed currencies cannot be aggregated.");
        var pricing = pricingClient is not null && records.Any(record => !record.EstimatedCost.HasValue)
            ? await pricingClient.GetAsync(cancellationToken)
            : [];

        var pricesByProvider = new Dictionary<string, ProviderModelPricingRecord[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in pricing)
        {
            if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Provider)) continue;
            pricesByProvider.TryAdd(snapshot.Provider, snapshot.ModelPricing?
                .Where(rate => rate is not null && rate.InputPricePerMillionTokens is >= 0 && rate.OutputPricePerMillionTokens is >= 0)
                .ToArray() ?? []);
        }

        return records.Select(record =>
        {
            var cost = record.EstimatedCost;
            if (!cost.HasValue && record.InputTokens is >= 0 && record.OutputTokens is >= 0)
            {
                // No static-rate fallback when Settings has no usable price.
                if (pricesByProvider.TryGetValue(record.Provider, out var rates) && rates.Length > 0)
                {
                    cost = ProviderRateCard.EstimateCost(record.Provider, record.Model,
                        record.InputTokens, record.OutputTokens, modelPricing: rates, useDefaultRates: false, currencyCode: currencyCode);
                }
            }
            return new StatisticsUsage(record, cost, !record.EstimatedCost.HasValue && cost.HasValue);
        }).ToList();
    }

    // Separate read model: estimates can never be written back through EF tracking.
    private sealed record StatisticsUsage(UsageRecordEntity Record, decimal? EstimatedCost, bool IsReestimated)
    {
        public string Provider => Record.Provider;
        public string Model => Record.Model;
        public string RunId => Record.RunId;
        public string AgentId => Record.AgentId;
        public string? UserId => Record.UserId;
        public int? InputTokens => Record.InputTokens;
        public int? OutputTokens => Record.OutputTokens;
        public DateTimeOffset OccurredAt => Record.OccurredAt;
    }

    private sealed record StatisticsRun(string RunId, string AgentId, string UserId, int Status);

    private async Task<List<StatisticsRun>> LoadRunsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var current = dbContext.Runs.AsNoTracking()
            .Where(run => run.CreatedAt >= from && run.CreatedAt < to)
            .Select(run => new { run.RunId, run.AgentId, run.UserId, run.Status });
        var historical = dbContext.RunStatistics.AsNoTracking()
            .Where(run => run.CreatedAt >= from && run.CreatedAt < to && !dbContext.Runs.Any(live => live.RunId == run.RunId))
            .Select(run => new { run.RunId, run.AgentId, run.UserId, run.Status });
        return await current.Concat(historical)
            .Select(run => new StatisticsRun(run.RunId, run.AgentId, run.UserId, run.Status))
            .ToListAsync(cancellationToken);
    }

    private static decimal? ParseDecimal(string? value)
    {
        return decimal.TryParse(value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static long? ParseLong(string? value)
    {
        return long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static DateTimeOffset TruncateToBucket(DateTimeOffset value, TimeSpan size)
    {
        var ticks = value.UtcTicks - value.UtcTicks % size.Ticks;
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
}
