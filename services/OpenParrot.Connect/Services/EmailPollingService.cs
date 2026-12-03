using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services;

/// <summary>Routes sanitized Egress poll results; it never receives mailbox credentials.</summary>
public sealed class EmailPollingService(
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    ConnectIngressRateLimiter ingressRateLimiter,
    AgentSettingsGateway settingsGateway,
    EgressChannelClient egress,
    AttachmentFileStore attachmentFileStore,
    ILogger<EmailPollingService> logger,
    IUserLifecycleClient? userLifecycle = null) : BackgroundService
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextPollAt = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var routeBaseUrl = (config["OpenParrot:RouteBaseUrl"] ?? "http://localhost:5092").TrimEnd('/');
        logger.LogInformation("Email polling service started through Egress.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var accounts = await settingsGateway.ListEmailAccountsAsync(stoppingToken);
                foreach (var account in accounts.Where(x => x.Enabled))
                {
                    if (account.OwnerUserId is not null && userLifecycle is not null
                        && !await userLifecycle.IsActiveAsync(account.OwnerUserId, stoppingToken)) continue;
                    var now = DateTimeOffset.UtcNow;
                    if (_nextPollAt.TryGetValue(account.AccountId, out var next) && next > now) continue;
                    try
                    {
                        var result = await egress.PollEmailAsync(account.AccountId, stoppingToken);
                        _nextPollAt[account.AccountId] = now.AddSeconds(Math.Max(30, result.PollingIntervalSeconds));
                        foreach (var item in result.Messages) await RouteAsync(item, routeBaseUrl, stoppingToken);
                    }
                    catch (Exception ex)
                    {
                        _nextPollAt[account.AccountId] = now.AddSeconds(30);
                        logger.LogWarning("Egress email poll for {AccountId} failed with {ExceptionType}.", account.AccountId, ex.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Email polling iteration failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RouteAsync(EgressEmailPollItem item, string routeBaseUrl, CancellationToken cancellationToken)
    {
        var attachments = new List<MessageAttachment>();
        foreach (var attachment in item.Message.Attachments ?? [])
        {
            attachments.Add(await attachmentFileStore.PersistAsync(item.TargetAgentId, attachment, cancellationToken, item.SenderAddress));
        }
        var retained = attachments.Count == 0 ? null : attachments;
        var inbound = item.Message with { Attachments = retained };
        var request = new AgentRequest(
            AgentId: item.TargetAgentId,
            UserId: item.SenderAddress,
            Message: BuildRoutedMessage(inbound),
            Channel: ChannelKind.Email,
            RequestedAt: DateTimeOffset.UtcNow,
            CorrelationId: BuildEmailInboundCorrelationId(inbound.AccountId, inbound.ImapUid, item.TargetAgentId),
            Attachments: retained);
        var lease = ingressRateLimiter.Acquire(
            ConnectIngressRateLimitPolicies.EmailPollingMailboxSender,
            $"email-polling:{inbound.AccountId}:{item.SenderAddress}", "mailbox", "email");
        if (!lease.IsAllowed) return;
        var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
        using var routeRequest = new HttpRequestMessage(HttpMethod.Post, $"{routeBaseUrl}/api/route") { Content = JsonContent.Create(request) };
        var idempotencyKey = OpenParrotSecurity.NormalizeIdempotencyKey(request.CorrelationId);
        if (idempotencyKey is not null) routeRequest.Headers.TryAddWithoutValidation(OpenParrotSecurity.IdempotencyKeyHeader, idempotencyKey);
        using var response = await client.SendAsync(routeRequest, cancellationToken);
        if (!response.IsSuccessStatusCode) logger.LogWarning("Route rejected email account {AccountId} UID {Uid}.", inbound.AccountId, inbound.ImapUid);
    }

    private static string BuildRoutedMessage(EmailInboundMessage message)
    {
        var builder = new StringBuilder().Append("[Email] From: ").AppendLine(message.From);
        if (!string.IsNullOrWhiteSpace(message.Subject)) builder.Append("Subject: ").AppendLine(message.Subject);
        return builder.AppendLine().Append(message.BodyText).ToString();
    }

    public static string BuildEmailInboundCorrelationId(string accountId, uint imapUid, string targetAgentId)
    {
        var raw = $"{accountId.Trim()}:{imapUid}:{targetAgentId.Trim()}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        return $"email:{hash}";
    }
}
