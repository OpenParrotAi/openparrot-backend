using OpenParrot.Shared.Contracts;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the per-channel configuration routes:
/// <list type="bullet">
///   <item><c>/api/admin/settings/channels/telegram[/{channelId}]</c></item>
///   <item><c>/api/admin/settings/channels/email[/{accountId}]</c></item>
/// </list>
/// Email account settings enforce owner-only access for non-admin users.
/// </summary>
internal sealed class ChannelSettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/settings/channels/telegram", async (
            HttpContext httpContext,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.TelegramSettingsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            return Results.Ok(await gateway.ListTelegramChannelsAsync(cancellationToken));
        })
        .WithName("ListTelegramChannelSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "List channels telegram";
            m.Tags = new List<string>
            {
                "channels",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramSettingsRead);
        });

        routes.MapGet("/api/admin/settings/channels/telegram/{channelId}", async (
            HttpContext httpContext,
            string channelId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.TelegramSettingsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var channel = await gateway.GetTelegramChannelAsync(channelId, cancellationToken);
            if (channel is null)
            {
                return Results.NotFound();
            }

            return Results.Ok(channel);
        })
        .WithName("GetTelegramChannelSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels telegram channelId";
            m.Tags = new List<string>
            {
                "channels",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramSettingsRead);
        });

        routes.MapPut("/api/admin/settings/channels/telegram/{channelId}", async (
            HttpContext httpContext,
            string channelId,
            TelegramChannelSettingsUpsert request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.TelegramSettingsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            try
            {
                return Results.Ok(await gateway.UpsertTelegramChannelAsync(channelId, request, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("UpsertTelegramChannelSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels telegram channelId";
            m.Tags = new List<string>
            {
                "channels",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramSettingsWrite);
        });

        routes.MapDelete("/api/admin/settings/channels/telegram/{channelId}", async (
            HttpContext httpContext,
            string channelId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.TelegramSettingsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            try
            {
                return await gateway.DeleteTelegramChannelAsync(channelId, cancellationToken) ? Results.NoContent() : Results.NotFound();
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("DeleteTelegramChannelSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels telegram channelId";
            m.Tags = new List<string>
            {
                "channels",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.TelegramSettingsWrite);
        });

        routes.MapGet("/api/admin/settings/channels/email", async (
            HttpContext httpContext,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.EmailSettingsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var accounts = await gateway.ListEmailAccountsAsync(cancellationToken);
            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                accounts = accounts
                    .Where(x => string.IsNullOrEmpty(x.OwnerUserId) || x.OwnerUserId == principal.UserId)
                    .ToArray();
            }

            return Results.Ok(accounts);
        })
        .WithName("ListEmailAccountSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "List channels email";
            m.Tags = new List<string>
            {
                "channels",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsRead);
        });

        routes.MapGet("/api/admin/settings/channels/email/{accountId}", async (
            HttpContext httpContext,
            string accountId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.EmailSettingsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var account = await gateway.GetEmailAccountAsync(accountId, cancellationToken);
            if (account is null)
            {
                return Results.NotFound();
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin
                && !string.IsNullOrEmpty(account.OwnerUserId) && account.OwnerUserId != principal.UserId)
            {
                return Results.NotFound();
            }

            return Results.Ok(account);
        })
        .WithName("GetEmailAccountSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId";
            m.Tags = new List<string>
            {
                "channels",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsRead);
        });

        routes.MapPut("/api/admin/settings/channels/email/{accountId}", async (
            HttpContext httpContext,
            string accountId,
            EmailAccountSettingsUpsert request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.EmailSettingsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                if (string.IsNullOrEmpty(principal.UserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var existing = await gateway.GetEmailAccountAsync(accountId, cancellationToken);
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
                return Results.Ok(await gateway.UpsertEmailAccountAsync(accountId, request, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("UpsertEmailAccountSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId";
            m.Tags = new List<string>
            {
                "channels",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite);
        });

        routes.MapDelete("/api/admin/settings/channels/email/{accountId}", async (
            HttpContext httpContext,
            string accountId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.EmailSettingsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
            {
                var existing = await gateway.GetEmailAccountAsync(accountId, cancellationToken);
                if (existing is null)
                {
                    return Results.NotFound();
                }

                if (string.IsNullOrEmpty(existing.OwnerUserId) || existing.OwnerUserId != principal.UserId)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }
            }

            try
            {
                return await gateway.DeleteEmailAccountAsync(accountId, cancellationToken) ? Results.NoContent() : Results.NotFound();
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("DeleteEmailAccountSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId";
            m.Tags = new List<string>
            {
                "channels",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite);
        });
    }
}
