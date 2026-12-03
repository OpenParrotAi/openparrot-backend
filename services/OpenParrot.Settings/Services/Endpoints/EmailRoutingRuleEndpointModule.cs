using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Settings.Services.Helpers;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the per-account email routing rules:
/// <list type="bullet">
///   <item><c>GET    /api/settings/channels/email/{accountId}/rules</c></item>
///   <item><c>POST   /api/settings/channels/email/{accountId}/rules</c></item>
///   <item><c>GET    /api/settings/channels/email/{accountId}/rules/{ruleId}</c></item>
///   <item><c>PUT    /api/settings/channels/email/{accountId}/rules/{ruleId}</c></item>
///   <item><c>DELETE /api/settings/channels/email/{accountId}/rules/{ruleId}</c></item>
///   <item><c>POST   /api/settings/channels/email/{accountId}/rules/reorder</c></item>
/// </list>
/// </summary>
internal sealed class EmailRoutingRuleEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/channels/email/{accountId}/rules", async (
            HttpContext httpContext,
            string accountId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, accountId, cancellationToken))
            {
                return Results.NotFound();
            }
            return Results.Ok(await store.ListEmailRulesAsync(accountId, cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsRead)
        .WithName("app.GetChannelsEmailBy_accountIdRules")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId rules";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsRead);
        });

        routes.MapPost("/api/settings/channels/email/{accountId}/rules", async (
            HttpContext httpContext,
            string accountId,
            EmailRoutingRuleUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, accountId, cancellationToken))
            {
                return Results.NotFound();
            }
            try
            {
                var rule = await store.CreateEmailRuleAsync(accountId, request, cancellationToken);
                return rule is null ? Results.NotFound() : Results.Created($"/api/settings/channels/email/{accountId}/rules/{rule.RuleId}", rule);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsWrite)
        .WithName("app.PostChannelsEmailBy_accountIdRules")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId rules";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite);
        });

        routes.MapGet("/api/settings/channels/email/{accountId}/rules/{ruleId}", async (
            HttpContext httpContext,
            string accountId,
            string ruleId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, accountId, cancellationToken))
            {
                return Results.NotFound();
            }
            var rule = await store.GetEmailRuleAsync(accountId, ruleId, cancellationToken);
            return rule is null ? Results.NotFound() : Results.Ok(rule);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsRead)
        .WithName("app.GetChannelsEmailBy_accountIdRulesBy_ruleId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId rules ruleId";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsRead);
        });

        routes.MapPut("/api/settings/channels/email/{accountId}/rules/{ruleId}", async (
            HttpContext httpContext,
            string accountId,
            string ruleId,
            EmailRoutingRuleUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, accountId, cancellationToken))
            {
                return Results.NotFound();
            }
            try
            {
                var rule = await store.UpdateEmailRuleAsync(accountId, ruleId, request, cancellationToken);
                return rule is null ? Results.NotFound() : Results.Ok(rule);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsWrite)
        .WithName("app.PutChannelsEmailBy_accountIdRulesBy_ruleId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId rules ruleId";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite);
        });

        routes.MapDelete("/api/settings/channels/email/{accountId}/rules/{ruleId}", async (
            HttpContext httpContext,
            string accountId,
            string ruleId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, accountId, cancellationToken))
            {
                return Results.NotFound();
            }
            return await store.DeleteEmailRuleAsync(accountId, ruleId, cancellationToken) ? Results.NoContent() : Results.NotFound();
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsWrite)
        .WithName("app.DeleteChannelsEmailBy_accountIdRulesBy_ruleId")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId rules ruleId";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite);
        });

        routes.MapPost("/api/settings/channels/email/{accountId}/rules/reorder", async (
            HttpContext httpContext,
            string accountId,
            EmailRoutingRuleReorder request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!await SettingsResourceAuthorization.CanAccessEmailAccountAsync(httpContext, store, accountId, cancellationToken))
            {
                return Results.NotFound();
            }
            var ok = await store.ReorderEmailRulesAsync(accountId, request.OrderedRuleIds ?? Array.Empty<string>(), cancellationToken);
            return ok ? Results.NoContent() : Results.NotFound();
        })
        .RequireSettingsCapability(OpenParrotCapabilities.EmailSettingsWrite)
        .WithName("app.PostChannelsEmailBy_accountIdRulesReorder")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get channels email accountId rules reorder";
            m.Tags = new List<string> { "channels" };
            m.RequiredScopes.Add(OpenParrotCapabilities.EmailSettingsWrite);
        });
    }
}
