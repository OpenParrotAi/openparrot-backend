using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the internal-mTLS-only runtime email routes:
/// <list type="bullet">
///   <item><c>GET    /api/settings/runtime/email/accounts</c></item>
///   <item><c>GET    /api/settings/runtime/email/accounts/{accountId}</c></item>
///   <item><c>GET    /api/settings/runtime/users/{userId}/channels/email/accounts</c></item>
///   <item><c>GET    /api/settings/runtime/agents/{agentId}/email/accounts/{accountId}</c></item>
///   <item><c>POST   /api/settings/runtime/email/accounts/{accountId}/advance</c></item>
/// </list>
/// All five are additionally restricted to internal principals via
/// <see cref="SettingsInternalServiceHelpers.IsInternalServiceCall"/>.
/// </summary>
internal sealed class RuntimeEmailEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/runtime/email/accounts", async (
            HttpContext httpContext,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Ok(await store.ListEnabledEmailAccountRuntimesAsync(cancellationToken));
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.EmailRuntimePoll,
            allowedInternalServices: [OpenParrotServicePrincipals.Egress])
        .WithName("app.GetRuntimeEmailAccounts")
        .WithOpenParrot(m =>
        {
            m.Summary = "List runtime email accounts";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailRuntimePoll);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/runtime/email/accounts/{accountId}", async (
            HttpContext httpContext,
            string accountId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var runtime = await store.GetEmailAccountRuntimeAsync(accountId, cancellationToken);
            return runtime is null ? Results.NotFound() : Results.Ok(runtime);
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.EmailRuntimePoll,
            allowedInternalServices: [OpenParrotServicePrincipals.Egress])
        .WithName("app.GetRuntimeEmailAccountsBy_accountId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runtime email accounts accountId";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailRuntimePoll);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/runtime/users/{userId}/channels/email/accounts", async (
            HttpContext httpContext,
            string userId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Ok(await store.ListScheduledEmailDeliveryTargetsAsync(userId, cancellationToken));
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.EmailRuntimeSend,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetRuntimeUsersBy_userIdChannelsEmailAccounts")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runtime users userId channels email accounts";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailRuntimeSend);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/runtime/agents/{agentId}/email/accounts/{accountId}", async (
            HttpContext httpContext,
            string agentId,
            string accountId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var runtime = await store.GetEmailAccountRuntimeForAgentAsync(agentId, accountId, cancellationToken);
            return runtime is null ? Results.NotFound() : Results.Ok(runtime);
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.EmailRuntimeSend,
            allowedInternalServices: [OpenParrotServicePrincipals.Egress])
        .WithName("app.GetRuntimeAgentsBy_agentIdEmailAccountsBy_accountId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runtime agents agentId email accounts accountId";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailRuntimeSend);
            m.Internal = true;
        });

        routes.MapPost("/api/settings/runtime/email/accounts/{accountId}/advance", async (
            HttpContext httpContext,
            string accountId,
            uint uid,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            await store.AdvanceEmailAccountLastSeenUidAsync(accountId, uid, cancellationToken);
            return Results.NoContent();
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.EmailPollingAdvance,
            allowedInternalServices: [OpenParrotServicePrincipals.Egress])
        .WithName("app.PostRuntimeEmailAccountsBy_accountIdAdvance")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get runtime email accounts accountId advance";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailPollingAdvance);
            m.Internal = true;
        });
    }
}
