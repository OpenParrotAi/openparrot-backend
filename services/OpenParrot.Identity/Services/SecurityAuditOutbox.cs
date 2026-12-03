using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Identity.Services;

public static class SecurityAuditOutbox
{
    public static void Add(IdentityDbContext db, string scope, string action, string? userId, string details, DateTimeOffset now)
    {
        db.SecurityAuditOutbox.Add(new SecurityAuditOutboxEntity
        {
            EventId = Guid.NewGuid().ToString("N"),
            Scope = scope,
            Action = action,
            UserId = userId,
            Status = "success",
            Details = details.Length <= 1000 ? details : details[..1000],
            CreatedAt = now,
            NextAttemptAt = now
        });
    }
}

public sealed class SecurityAuditOutboxRelay(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    IdentitySecurityPolicyOptions policy,
    TimeProvider timeProvider,
    ILogger<SecurityAuditOutboxRelay> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RelayOnceAsync(stoppingToken); }
            catch (Exception ex) { logger.LogError(ex, "Security audit outbox relay iteration failed."); }
            await Task.Delay(TimeSpan.FromSeconds(policy.AuditOutbox.RelayIntervalSeconds), stoppingToken);
        }
    }

    internal async Task RelayOnceAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var now = timeProvider.GetUtcNow();
        var rows = await db.SecurityAuditOutbox
            .Where(x => x.DeliveredAt == null && x.DeadLetteredAt == null && (x.NextAttemptAt == null || x.NextAttemptAt <= now))
            .OrderBy(x => x.CreatedAt).Take(policy.AuditOutbox.BatchSize).ToListAsync(ct);
        if (rows.Count == 0)
        {
            await PruneDeadLettersAsync(db, now, ct);
            return;
        }

        var sessionBaseUrl = configuration["OpenParrot:SessionBaseUrl"]
            ?? throw new InvalidOperationException("OpenParrot:SessionBaseUrl must be configured.");
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        foreach (var row in rows)
        {
            try
            {
                using var response = await client.PostAsJsonAsync($"{sessionBaseUrl.TrimEnd('/')}/api/audit/events",
                    new AuditEvent(row.EventId, "identity", row.Scope, row.Action, null, row.UserId,
                        row.Status, row.Details, row.CreatedAt), ct);
                response.EnsureSuccessStatusCode();
                row.DeliveredAt = now;
                row.LastErrorCode = null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                row.AttemptCount++;
                row.LastErrorCode = "audit_delivery_failed";
                if (row.AttemptCount >= policy.AuditOutbox.MaximumAttempts)
                    row.DeadLetteredAt = now;
                else
                {
                    var exponent = Math.Min(row.AttemptCount - 1, 30);
                    var delay = Math.Min(policy.AuditOutbox.RetryMaximumSeconds,
                        checked((long)policy.AuditOutbox.RetryBaseSeconds * (1L << exponent)));
                    row.NextAttemptAt = now.AddSeconds(delay);
                }
                logger.LogWarning("Security audit event {EventId} delivery attempt {AttemptCount} failed.", row.EventId, row.AttemptCount);
            }
        }
        await db.SaveChangesAsync(ct);
        await PruneDeadLettersAsync(db, now, ct);
    }

    private async Task PruneDeadLettersAsync(IdentityDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now.AddDays(-policy.AuditOutbox.DeadLetterRetentionDays);
        await db.SecurityAuditOutbox.Where(x => x.DeadLetteredAt != null && x.DeadLetteredAt < cutoff)
            .ExecuteDeleteAsync(ct);
    }
}
