using System.Globalization;
using OpenParrot.Shared.Pricing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Session.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Session.Services;

public sealed class UserUsageLimitService(SessionDbContext dbContext, BillingCurrencyClient? billingCurrency = null)
{
    private const decimal WarningRatio = 0.8m;

    public Task<UserUsageLimitStatus> GetStatusAsync(string userId, CancellationToken cancellationToken) =>
        GetStatusAsync(userId, DateTimeOffset.UtcNow, cancellationToken);

    internal async Task<UserUsageLimitStatus> GetStatusAsync(string userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var entity = await dbContext.UserUsageLimits.AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == normalizedUserId, cancellationToken);

        return await BuildStatusAsync(normalizedUserId, entity, now, cancellationToken);
    }

    public Task<UserUsageLimitStatus> UpsertAsync(string userId, UserUsageLimitUpsert upsert, CancellationToken cancellationToken) =>
        UpsertAsync(userId, upsert, DateTimeOffset.UtcNow, cancellationToken);

    internal async Task<UserUsageLimitStatus> UpsertAsync(string userId, UserUsageLimitUpsert upsert, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        ValidateUpsert(upsert);
        var currency = billingCurrency is null ? upsert.CurrencyCode : (await billingCurrency.GetAsync(upsert.Kind == UserUsageLimitKind.Money, cancellationToken, upsert.CurrencyCode)).CurrencyCode;
        if (!BillingCurrencies.IsSupported(upsert.CurrencyCode) || upsert.CurrencyCode != currency)
            throw new ArgumentException("Currency does not match the installation.");

        var entity = await dbContext.UserUsageLimits
            .FirstOrDefaultAsync(x => x.UserId == normalizedUserId, cancellationToken);

        if (upsert.Kind == UserUsageLimitKind.Unlimited)
        {
            if (entity is not null)
            {
                dbContext.UserUsageLimits.Remove(entity);
                await dbContext.SaveChangesAsync(cancellationToken);
            }

            return await BuildStatusAsync(normalizedUserId, null, now, cancellationToken);
        }

        entity ??= new UserUsageLimitEntity
        {
            UserId = normalizedUserId,
            UpdatedAt = now.ToUniversalTime()
        };

        entity.CurrencyCode = currency;
        entity.Kind = (int)upsert.Kind;
        entity.TokenLimit = upsert.Kind == UserUsageLimitKind.Tokens ? upsert.TokenLimit : null;
        entity.MoneyLimit = upsert.Kind == UserUsageLimitKind.Money ? upsert.MoneyLimit : null;
        entity.UpdatedAt = now.ToUniversalTime();

        if (dbContext.Entry(entity).State == EntityState.Detached)
        {
            dbContext.UserUsageLimits.Add(entity);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return await BuildStatusAsync(normalizedUserId, entity, now, cancellationToken);
    }

    public Task<UserUsageLimitStatus> ResetAsync(string userId, CancellationToken cancellationToken) =>
        ResetAsync(userId, DateTimeOffset.UtcNow, cancellationToken);

    internal async Task<UserUsageLimitStatus> ResetAsync(string userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var normalizedUserId = NormalizeUserId(userId);
        var entity = await dbContext.UserUsageLimits
            .FirstOrDefaultAsync(x => x.UserId == normalizedUserId, cancellationToken);

        if (entity is null)
        {
            return await BuildStatusAsync(normalizedUserId, null, now, cancellationToken);
        }

        // Match PostgreSQL timestamp precision before returning the reset boundary.
        entity.LastManualResetAt = new DateTimeOffset(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero);
        entity.UpdatedAt = now.ToUniversalTime();
        await dbContext.SaveChangesAsync(cancellationToken);

        return await BuildStatusAsync(normalizedUserId, entity, now, cancellationToken);
    }

    public Task<UserUsageLimitStatus?> EvaluateAndNotifyAsync(string? userId, CancellationToken cancellationToken) =>
        EvaluateAndNotifyAsync(userId, DateTimeOffset.UtcNow, cancellationToken);

    internal async Task<UserUsageLimitStatus?> EvaluateAndNotifyAsync(string? userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var status = await GetStatusAsync(userId, now, cancellationToken);
        if (status.Kind == UserUsageLimitKind.Unlimited || status.UsageRatio is null)
        {
            return status;
        }

        if (status.UsageRatio >= WarningRatio)
        {
            await TryCreateThresholdNotificationAsync(status, "warning", cancellationToken);
        }

        if (status.UsageRatio >= 1m)
        {
            await TryCreateThresholdNotificationAsync(status, "exceeded", cancellationToken);
        }

        return status;
    }

    private async Task<UserUsageLimitStatus> BuildStatusAsync(
        string userId,
        UserUsageLimitEntity? entity,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var currency = billingCurrency is null ? entity?.CurrencyCode ?? "USD" : (await billingCurrency.GetAsync(false, cancellationToken)).CurrencyCode;
        var nowUtc = now.ToUniversalTime();
        var monthStart = new DateTimeOffset(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var periodEnd = monthStart.AddMonths(1);
        var lastManualResetAt = entity?.LastManualResetAt?.ToUniversalTime();
        var periodStart = lastManualResetAt is { } resetAt && resetAt > monthStart && resetAt < periodEnd
            ? resetAt
            : monthStart;

        var usageRows = await LoadUsageAsync(userId, periodStart, periodEnd, cancellationToken);
        if (usageRows.Any(row => row.CurrencyCode != currency)) throw new InvalidOperationException("Mixed currencies cannot be aggregated.");
        var inputTokens = usageRows.Sum(x => (long)(x.InputTokens ?? 0));
        var outputTokens = usageRows.Sum(x => (long)(x.OutputTokens ?? 0));
        var totalTokens = inputTokens + outputTokens;
        var estimatedCost = decimal.Round(usageRows.Sum(x => x.EstimatedCost ?? 0m), 6, MidpointRounding.AwayFromZero);
        var hasPartialCost = usageRows.Any(x => !x.EstimatedCost.HasValue);

        var kind = entity is null ? UserUsageLimitKind.Unlimited : ParseKind(entity.Kind);
        var tokenLimit = kind == UserUsageLimitKind.Tokens && entity?.TokenLimit is > 0 ? entity.TokenLimit : null;
        var moneyLimit = kind == UserUsageLimitKind.Money && entity?.MoneyLimit is > 0m ? entity.MoneyLimit : null;

        decimal? ratio = kind switch
        {
            UserUsageLimitKind.Tokens when tokenLimit is > 0 => decimal.Round(totalTokens / (decimal)tokenLimit.Value, 6, MidpointRounding.AwayFromZero),
            UserUsageLimitKind.Money when moneyLimit is > 0m => decimal.Round(estimatedCost / moneyLimit.Value, 6, MidpointRounding.AwayFromZero),
            _ => null
        };

        var state = kind == UserUsageLimitKind.Unlimited
            ? UserUsageLimitState.Unlimited
            : ratio >= 1m
                ? UserUsageLimitState.Exceeded
                : ratio >= WarningRatio
                    ? UserUsageLimitState.Warning
                    : UserUsageLimitState.Normal;

        return new UserUsageLimitStatus(
            UserId: userId,
            Kind: kind,
            TokenLimit: tokenLimit,
            MoneyLimit: moneyLimit,
            PeriodStartUtc: periodStart,
            PeriodEndUtc: periodEnd,
            NextAutomaticResetUtc: periodEnd,
            LastManualResetAt: lastManualResetAt,
            InputTokens: inputTokens,
            OutputTokens: outputTokens,
            TotalTokens: totalTokens,
            EstimatedCost: estimatedCost,
            RemainingTokens: tokenLimit is null ? null : tokenLimit.Value - totalTokens,
            RemainingAmount: moneyLimit is null ? null : decimal.Round(moneyLimit.Value - estimatedCost, 6, MidpointRounding.AwayFromZero),
            UsageRatio: ratio,
            State: state,
            HasPartialCost: hasPartialCost) { CurrencyCode = currency };
    }

    private async Task<List<UsageRecordEntity>> LoadUsageAsync(
        string userId,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        return await dbContext.UsageRecords
            .AsNoTracking()
            .Where(record => record.UserId == userId && record.OccurredAt >= from && record.OccurredAt < to)
            .ToListAsync(cancellationToken);
    }

    private async Task TryCreateThresholdNotificationAsync(
        UserUsageLimitStatus status,
        string threshold,
        CancellationToken cancellationToken)
    {
        var notificationId = CreateNotificationId(status.UserId, status.PeriodStartUtc, threshold);
        var exists = await dbContext.UserNotifications.AsNoTracking()
            .AnyAsync(x => x.UserId == status.UserId && x.NotificationId == notificationId, cancellationToken);
        if (exists)
        {
            return;
        }

        var isExceeded = string.Equals(threshold, "exceeded", StringComparison.OrdinalIgnoreCase);
        var limitLabel = status.Kind == UserUsageLimitKind.Tokens
            ? $"{status.TokenLimit:N0} tokens"
            : $"{status.MoneyLimit:0.######} {status.CurrencyCode}";
        var usedLabel = status.Kind == UserUsageLimitKind.Tokens
            ? $"{status.TotalTokens:N0} tokens"
            : $"{status.EstimatedCost:0.######} {status.CurrencyCode}";

        dbContext.UserNotifications.Add(new UserNotificationEntity
        {
            NotificationId = notificationId,
            UserId = status.UserId,
            Source = "usage_limits",
            Severity = isExceeded ? "error" : "warning",
            Title = isExceeded ? "Usage limit reached" : "Usage limit warning",
            Message = isExceeded
                ? $"Your monthly agent usage limit of {limitLabel} has been reached. Agent work is paused until the limit resets or an admin resets it."
                : $"Your monthly agent usage is at least 80% of the {limitLabel} limit. Current usage: {usedLabel}.",
            CreatedAt = DateTimeOffset.UtcNow,
            MetadataJson = JsonSerializer.Serialize(new
            {
                status.UserId,
                status.Kind,
                status.PeriodStartUtc,
                status.PeriodEndUtc,
                threshold,
                status.UsageRatio,
                status.CurrencyCode,
                status.TokenLimit,
                status.MoneyLimit,
                status.TotalTokens,
                status.EstimatedCost
            })
        });

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            dbContext.ChangeTracker.Clear();
        }
    }

    private static void ValidateUpsert(UserUsageLimitUpsert upsert)
    {
        switch (upsert.Kind)
        {
            case UserUsageLimitKind.Unlimited:
                return;
            case UserUsageLimitKind.Tokens when upsert.TokenLimit is > 0:
                return;
            case UserUsageLimitKind.Money when upsert.MoneyLimit is > 0m:
                return;
            default:
                throw new ArgumentException("A positive token or money limit is required for the selected usage limit kind.");
        }
    }

    private static string NormalizeUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("userId is required.", nameof(userId));
        }

        return userId.Trim();
    }

    private static UserUsageLimitKind ParseKind(int raw) =>
        Enum.IsDefined(typeof(UserUsageLimitKind), raw)
            ? (UserUsageLimitKind)raw
            : UserUsageLimitKind.Unlimited;

    private static string CreateNotificationId(string userId, DateTimeOffset periodStart, string threshold)
    {
        var seed = $"{userId}:{periodStart.ToUniversalTime():O}:{threshold}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return $"usage-limit-{threshold}-{Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant()}";
    }
}
