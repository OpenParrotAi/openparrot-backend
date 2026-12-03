using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Configuration;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Settings.Services;

public static class SettingsSecurityAuditOutbox
{
    public static async Task AddErasureIfMissingAsync(
        SettingsDbContext db, UserErasureDispatchRequest request, DateTimeOffset now, CancellationToken ct)
    {
        var eventId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{request.JobId}:settings:erasure"))).ToLowerInvariant();
        if (await db.SecurityAuditOutbox.AnyAsync(row => row.EventId == eventId, ct)) return;
        db.SecurityAuditOutbox.Add(new SettingsSecurityAuditOutboxEntity
        {
            EventId = eventId,
            Scope = "erasure",
            Action = "EraseUserData",
            UserId = null,
            Status = "success",
            Details = "Settings-owned user data erasure dispatched.",
            CreatedAt = now,
            NextAttemptAt = now
        });
    }
}

public sealed class SettingsSecurityAuditOutboxRelay(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    OpenParrotAuditOutboxPolicyOptions policy,
    TimeProvider timeProvider,
    ILogger<SettingsSecurityAuditOutboxRelay> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RelayOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Settings security audit outbox relay iteration failed.");
            }
            await Task.Delay(TimeSpan.FromSeconds(policy.RelayIntervalSeconds), stoppingToken);
        }
    }

    internal async Task RelayOnceAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SettingsDbContext>();
        var now = timeProvider.GetUtcNow();
        var rows = await db.SecurityAuditOutbox
            .Where(row => row.DeliveredAt == null && row.DeadLetteredAt == null && (row.NextAttemptAt == null || row.NextAttemptAt <= now))
            .OrderBy(row => row.CreatedAt).Take(policy.BatchSize).ToListAsync(ct);
        var sessionBaseUrl = configuration["OpenParrot:SessionBaseUrl"]
            ?? throw new InvalidOperationException("OpenParrot:SessionBaseUrl must be configured.");
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        foreach (var row in rows)
        {
            try
            {
                using var response = await client.PostAsJsonAsync($"{sessionBaseUrl.TrimEnd('/')}/api/audit/events",
                    new AuditEvent(row.EventId, "settings", row.Scope, row.Action, null, row.UserId, row.Status, row.Details, row.CreatedAt), ct);
                response.EnsureSuccessStatusCode();
                row.DeliveredAt = now;
                row.LastErrorCode = null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                row.AttemptCount++;
                row.LastErrorCode = "audit_delivery_failed";
                if (row.AttemptCount >= policy.MaximumAttempts) row.DeadLetteredAt = now;
                else
                {
                    var exponent = Math.Min(row.AttemptCount - 1, 30);
                    var delay = Math.Min(policy.RetryMaximumSeconds, checked((long)policy.RetryBaseSeconds * (1L << exponent)));
                    row.NextAttemptAt = now.AddSeconds(delay);
                }
                logger.LogWarning("Settings security audit event {EventId} delivery attempt {AttemptCount} failed (HTTP status {StatusCode}).",
                    row.EventId, row.AttemptCount, ex is HttpRequestException httpError ? (int?)httpError.StatusCode : null);
            }
        }
        await db.SaveChangesAsync(ct);
        var cutoff = now.AddDays(-policy.DeadLetterRetentionDays);
        await db.SecurityAuditOutbox.Where(row => row.DeadLetteredAt != null && row.DeadLetteredAt < cutoff).ExecuteDeleteAsync(ct);
    }
}
