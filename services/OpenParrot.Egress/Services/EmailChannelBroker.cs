using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Email;

namespace OpenParrot.Egress.Services;

/// <summary>
/// Sole owner of IMAP/SMTP connections. Results are bounded and contain no
/// credentials, hosts, or provider exception text.
/// </summary>
public sealed class EmailChannelBroker(SettingsRuntimeClient settings, ILogger<EmailChannelBroker> logger, EgressPolicyOptions policy)
{
    public async Task<EgressEmailSendResult> SendAsync(EgressEmailSendRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var message = request.Message;
            var account = message.BypassAgentRoutingValidation
                ? await settings.GetEmailAccountAsync(message.AccountId, cancellationToken)
                : await settings.GetEmailAccountForAgentAsync(message.AgentId, message.AccountId, cancellationToken);
            if (!account.Enabled || message.To.Count == 0)
            {
                return new(false, "email_account_unavailable", "The configured email account is unavailable.");
            }

            using var mime = BuildMessage(account, message, request.Attachments, policy);
            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(account.SmtpHost, account.SmtpPort, ParseSecurity(account.SmtpSecurity), cancellationToken);
            if (!string.IsNullOrWhiteSpace(account.SmtpUsername))
            {
                await smtp.AuthenticateAsync(account.SmtpUsername, account.SmtpPassword, cancellationToken);
            }
            await smtp.SendAsync(mime, cancellationToken);
            await smtp.DisconnectAsync(true, cancellationToken);
            return new(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("SMTP channel operation failed with {ExceptionType}.", ex.GetType().Name);
            return new(false, "email_send_failed", "The email provider rejected or could not complete the operation.");
        }
    }

    public async Task<IReadOnlyList<EgressEmailPollResult>> PollEnabledAsync(CancellationToken cancellationToken)
    {
        var accounts = await settings.ListEmailAccountsAsync(cancellationToken);
        var results = new List<EgressEmailPollResult>(accounts.Count);
        foreach (var account in accounts)
        {
            results.Add(await PollAsync(new EgressEmailPollRequest(account.AccountId), account, cancellationToken));
        }
        return results;
    }

    public async Task<EgressEmailPollResult> PollAsync(EgressEmailPollRequest request, CancellationToken cancellationToken)
    {
        var account = await settings.GetEmailAccountAsync(request.AccountId, cancellationToken);
        return await PollAsync(request, account, cancellationToken);
    }

    private async Task<EgressEmailPollResult> PollAsync(
        EgressEmailPollRequest request,
        EmailAccountRuntimeRecord account,
        CancellationToken cancellationToken)
    {
        if (!account.Enabled || account.EnabledRules.Count == 0)
        {
            return new(account.AccountId, account.PollingIntervalSeconds, [], account.LastSeenImapUid, account.Enabled);
        }

        try
        {
            using var imap = await ConnectImapAsync(account, cancellationToken);
            var folderName = string.IsNullOrWhiteSpace(account.Folder) ? "INBOX" : account.Folder;
            var folder = folderName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)
                ? imap.Inbox
                : await imap.GetFolderAsync(folderName, cancellationToken);
            await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            var query = account.LastSeenImapUid is { } lastSeen
                ? SearchQuery.Uids(new UniqueIdRange(new UniqueId(lastSeen + 1), UniqueId.MaxValue))
                : SearchQuery.NotSeen;
            var uids = await folder.SearchAsync(query, cancellationToken);
            var output = new List<EgressEmailPollItem>();
            var maxUid = account.LastSeenImapUid ?? 0;
            foreach (var uid in uids.OrderBy(x => x.Id).Take(Math.Clamp(request.MaximumMessages, 1, 100)))
            {
                maxUid = Math.Max(maxUid, uid.Id);
                var mime = await folder.GetMessageAsync(uid, cancellationToken);
                var sender = mime.From.Mailboxes.FirstOrDefault()?.Address ?? mime.From.ToString();
                var recipients = mime.To.Mailboxes.Select(x => x.Address).Concat(mime.Cc.Mailboxes.Select(x => x.Address)).ToArray();
                var rule = EmailRuleEvaluator.FirstMatch(folderName, sender, recipients, mime.Subject ?? string.Empty, account.EnabledRules);
                if (rule is null) continue;
                var attachments = await ReadAttachmentsAsync(mime, policy, cancellationToken);
                output.Add(new(rule.TargetAgentId, ToInbound(account.AccountId, rule.TargetAgentId, uid.Id, mime, attachments), sender));
            }
            await imap.DisconnectAsync(true, cancellationToken);
            if (maxUid > (account.LastSeenImapUid ?? 0))
            {
                await settings.AdvanceEmailAccountAsync(account.AccountId, maxUid, cancellationToken);
            }
            return new(account.AccountId, account.PollingIntervalSeconds, output, maxUid == 0 ? null : maxUid, true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning("IMAP poll for account {AccountId} failed with {ExceptionType}.", account.AccountId, ex.GetType().Name);
            throw EgressFailures.Availability("email_poll_failed", "The email provider could not complete the poll.", ex);
        }
    }

    public async Task<EmailFetchResult> FetchAsync(EgressEmailFetchRequest operation, CancellationToken cancellationToken)
    {
        var request = operation.Request;
        var account = await settings.GetEmailAccountForAgentAsync(request.AgentId, request.AccountId, cancellationToken);
        using var imap = await ConnectImapAsync(account, cancellationToken);
        var folderName = string.IsNullOrWhiteSpace(request.Folder) ? account.Folder : request.Folder;
        var folder = folderName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? imap.Inbox : await imap.GetFolderAsync(folderName, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        SearchQuery query = request.SinceUid is { } since
            ? SearchQuery.Uids(new UniqueIdRange(new UniqueId(since + 1), UniqueId.MaxValue))
            : request.UnseenOnly ? SearchQuery.NotSeen : SearchQuery.All;
        if (request.SinceUid is not null && request.UnseenOnly) query = SearchQuery.And(query, SearchQuery.NotSeen);
        var uids = await folder.SearchAsync(query, cancellationToken);
        var messages = new List<EmailInboundMessage>();
        foreach (var uid in uids.OrderByDescending(x => x.Id).Take(Math.Clamp(request.Limit, 1, 100)))
        {
            var mime = await folder.GetMessageAsync(uid, cancellationToken);
            messages.Add(ToInbound(account.AccountId, request.AgentId, uid.Id, mime, await ReadAttachmentsAsync(mime, policy, cancellationToken)));
        }
        await imap.DisconnectAsync(true, cancellationToken);
        return new(messages);
    }

    public async Task<EgressEmailOperationResult> MarkAsync(EgressEmailMarkRequest operation, CancellationToken cancellationToken)
    {
        try
        {
            var request = operation.Request;
            var account = await settings.GetEmailAccountForAgentAsync(request.AgentId, request.AccountId, cancellationToken);
            using var imap = await ConnectImapAsync(account, cancellationToken);
            var folderName = string.IsNullOrWhiteSpace(request.Folder) ? account.Folder : request.Folder;
            var folder = folderName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? imap.Inbox : await imap.GetFolderAsync(folderName, cancellationToken);
            await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            var uids = new[] { new UniqueId(request.ImapUid) };
            if (request.Read) await folder.AddFlagsAsync(uids, MessageFlags.Seen, true, cancellationToken);
            else await folder.RemoveFlagsAsync(uids, MessageFlags.Seen, true, cancellationToken);
            await imap.DisconnectAsync(true, cancellationToken);
            return new(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning("IMAP mark operation failed with {ExceptionType}.", ex.GetType().Name);
            return new(false, "email_mark_failed", "The email provider could not update the message.");
        }
    }

    public async Task<EmailAccountTestResult> TestAsync(EgressEmailTestRequest operation, CancellationToken cancellationToken)
    {
        var request = operation.Settings;
        var imapOk = false; string? imapError = null;
        var smtpOk = false; string? smtpError = null;
        try
        {
            if (string.IsNullOrWhiteSpace(request.ImapPassword)) throw new InvalidOperationException();
            using var imap = new ImapClient();
            await imap.ConnectAsync(request.ImapHost, request.ImapPort, request.ImapUseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable, cancellationToken);
            await imap.AuthenticateAsync(request.ImapUsername, request.ImapPassword, cancellationToken);
            await imap.DisconnectAsync(true, cancellationToken);
            imapOk = true;
        }
        catch { imapError = "IMAP authentication or connection failed."; }
        try
        {
            if (string.IsNullOrWhiteSpace(request.SmtpPassword)) throw new InvalidOperationException();
            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(request.SmtpHost, request.SmtpPort, ParseSecurity(request.SmtpSecurity), cancellationToken);
            await smtp.AuthenticateAsync(request.SmtpUsername, request.SmtpPassword, cancellationToken);
            await smtp.DisconnectAsync(true, cancellationToken);
            smtpOk = true;
        }
        catch { smtpError = "SMTP authentication or connection failed."; }
        return new(imapOk, imapError, smtpOk, smtpError);
    }

    private static async Task<ImapClient> ConnectImapAsync(EmailAccountRuntimeRecord account, CancellationToken cancellationToken)
    {
        var client = new ImapClient();
        try
        {
            await client.ConnectAsync(account.ImapHost, account.ImapPort, account.ImapUseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable, cancellationToken);
            await client.AuthenticateAsync(account.ImapUsername, account.ImapPassword, cancellationToken);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private static MimeMessage BuildMessage(EmailAccountRuntimeRecord account, EmailOutboundMessage message, IReadOnlyList<EgressChannelAttachment>? attachments, EgressPolicyOptions policy)
    {
        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(string.IsNullOrWhiteSpace(account.FromAddress) ? account.SmtpUsername : account.FromAddress));
        foreach (var value in message.To) mime.To.Add(MailboxAddress.Parse(value));
        foreach (var value in message.Cc ?? []) mime.Cc.Add(MailboxAddress.Parse(value));
        mime.Subject = message.Subject ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(message.InReplyToMessageId)) { mime.InReplyTo = message.InReplyToMessageId; mime.References.Add(message.InReplyToMessageId); }
        var builder = new BodyBuilder { TextBody = message.BodyText ?? string.Empty, HtmlBody = message.BodyHtml };
        long total = 0;
        foreach (var attachment in attachments ?? [])
        {
            var bytes = Convert.FromBase64String(attachment.Base64Data);
            total = checked(total + bytes.Length);
            if (bytes.Length > policy.EmailAttachmentBytes || total > policy.EmailMessageBytes || attachment.SizeBytes != bytes.Length) throw new InvalidDataException();
            builder.Attachments.Add(attachment.FileName, bytes, ContentType.Parse(attachment.MediaType));
        }
        mime.Body = builder.ToMessageBody();
        return mime;
    }

    private static async Task<IReadOnlyList<MessageAttachment>?> ReadAttachmentsAsync(MimeMessage mime, EgressPolicyOptions policy, CancellationToken cancellationToken)
    {
        var output = new List<MessageAttachment>();
        long total = 0;
        foreach (var part in mime.Attachments.OfType<MimePart>())
        {
            using var stream = new MemoryStream();
            await part.Content.DecodeToAsync(stream, cancellationToken);
            total = checked(total + stream.Length);
            if (stream.Length > policy.EmailAttachmentBytes || total > policy.EmailMessageBytes) throw new InvalidDataException();
            output.Add(new MessageAttachment(Guid.NewGuid().ToString("N"), AttachmentKind.Document, part.ContentType?.MimeType ?? "application/octet-stream", Convert.ToBase64String(stream.ToArray()), part.FileName ?? "attachment.bin", checked((int)stream.Length)));
        }
        return output.Count == 0 ? null : output;
    }

    private static EmailInboundMessage ToInbound(string accountId, string agentId, uint uid, MimeMessage mime, IReadOnlyList<MessageAttachment>? attachments) =>
        new(agentId, accountId, uid, mime.MessageId ?? string.Empty, mime.From.ToString(), mime.To.Mailboxes.Select(x => x.Address).ToArray(), mime.Cc.Mailboxes.Select(x => x.Address).ToArray(), mime.Subject ?? string.Empty, mime.TextBody ?? mime.HtmlBody ?? string.Empty, mime.HtmlBody, mime.Date, attachments);

    internal static SecureSocketOptions ParseSecurity(string value) => value switch
    {
        "None" => SecureSocketOptions.None,
        "SslOnConnect" => SecureSocketOptions.SslOnConnect,
        "StartTls" => SecureSocketOptions.StartTls,
        "StartTlsWhenAvailable" => SecureSocketOptions.StartTlsWhenAvailable,
        _ => SecureSocketOptions.Auto
    };
}
