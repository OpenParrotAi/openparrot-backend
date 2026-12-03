using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the per-channel (Telegram + Email) configuration routes:
/// <list type="bullet">
///   <item><c>GET    /api/settings/channels/telegram[/{channelId}]</c></item>
///   <item><c>PUT    /api/settings/channels/telegram/{channelId}</c></item>
///   <item><c>DELETE /api/settings/channels/telegram/{channelId}</c></item>
///   <item><c>GET    /api/settings/channels/email[/{accountId}]</c></item>
///   <item><c>PUT    /api/settings/channels/email/{accountId}</c></item>
///   <item><c>DELETE /api/settings/channels/email/{accountId}</c></item>
/// </list>
/// Email account settings enforce owner-only access for non-admin users.
/// </summary>
internal sealed class ChannelSettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/channels/telegram", async (
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.ListTelegramChannelsAsync(cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.TelegramSettingsRead, true, OpenParrotServicePrincipals.Connect)
        .WithName("app.GetChannelsTelegram")
        .WithOpenParrot(m =>
        {
            m.Summary = "List channels telegram";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramSettingsRead);
        });

        routes.MapGet("/api/settings/channels/telegram/{channelId}", async (
            string channelId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var channel = await store.GetTelegramChannelAsync(channelId, cancellationToken);
            return channel is null ? Results.NotFound() : Results.Ok(channel);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.TelegramSettingsRead, true, OpenParrotServicePrincipals.Connect)
        .WithName("app.GetChannelsTelegramBy_channelId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels telegram channelId";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramSettingsRead);
        });

        routes.MapPut("/api/settings/channels/telegram/{channelId}", async (
            string channelId,
            TelegramChannelSettingsUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await store.UpsertTelegramChannelAsync(channelId, request, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.TelegramSettingsWrite, adminOnly: true)
        .WithName("app.PutChannelsTelegramBy_channelId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels telegram channelId";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramSettingsWrite);
        });

        routes.MapDelete("/api/settings/channels/telegram/{channelId}", async (
            string channelId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return await store.DeleteTelegramChannelAsync(channelId, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .RequireSettingsCapability(OpenParrotCapabilities.TelegramSettingsWrite, adminOnly: true)
        .WithName("app.DeleteChannelsTelegramBy_channelId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels telegram channelId";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramSettingsWrite);
        });

        routes.MapGet("/api/settings/channels/email", async (
            HttpContext httpContext,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var accounts = await store.ListEmailAccountsAsync(cancellationToken);
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                accounts = accounts
                    .Where(x => !string.IsNullOrEmpty(x.OwnerUserId) && x.OwnerUserId == principal.UserId)
                    .ToArray();
            }

            return Results.Ok(accounts);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsRead, false, OpenParrotServicePrincipals.Connect)
        .WithName("app.GetChannelsEmail")
        .WithOpenParrot(m =>
        {
            m.Summary = "List channels email";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsRead);
        });

        routes.MapGet("/api/settings/channels/email/{accountId}", async (
            HttpContext httpContext,
            string accountId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var account = await store.GetEmailAccountAsync(accountId, cancellationToken);
            if (account is null)
            {
                return Results.NotFound();
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin
                && (string.IsNullOrEmpty(account.OwnerUserId) || account.OwnerUserId != principal.UserId))
            {
                return Results.NotFound();
            }

            return Results.Ok(account);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsRead, false, OpenParrotServicePrincipals.Connect)
        .WithName("app.GetChannelsEmailBy_accountId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsRead);
        });

        routes.MapPut("/api/settings/channels/email/{accountId}", async (
            HttpContext httpContext,
            string accountId,
            EmailAccountSettingsUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var existing = await store.GetEmailAccountAsync(accountId, cancellationToken);
                if (existing is not null && !string.IsNullOrEmpty(existing.OwnerUserId) && existing.OwnerUserId != principal.UserId)
                {
                    return Results.NotFound();
                }

                if (existing is not null && string.IsNullOrEmpty(existing.OwnerUserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                request = request with { OwnerUserId = principal.UserId, OwnerUserIdSpecified = true };
            }

            try
            {
                return Results.Ok(await store.UpsertEmailAccountAsync(accountId, request, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsWrite)
        .WithName("app.PutChannelsEmailBy_accountId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite);
        });

        routes.MapDelete("/api/settings/channels/email/{accountId}", async (
            HttpContext httpContext,
            string accountId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                var existing = await store.GetEmailAccountAsync(accountId, cancellationToken);
                if (existing is null)
                {
                    return Results.NotFound();
                }

                if (string.IsNullOrEmpty(existing.OwnerUserId) || existing.OwnerUserId != principal.UserId)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
            }

            return await store.DeleteEmailAccountAsync(accountId, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsWrite)
        .WithName("app.DeleteChannelsEmailBy_accountId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite);
        });
    }
}
