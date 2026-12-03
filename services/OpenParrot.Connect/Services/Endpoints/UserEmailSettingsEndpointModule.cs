using System.Net;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// User-facing email account configuration. Connect establishes the human
/// actor and delegates that actor to Settings, where account ownership is
/// enforced again before any account, polling, or routing-rule operation.
/// </summary>
internal sealed class UserEmailSettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        const string accountsPath = "/api/channels/email/accounts";

        routes.MapGet(accountsPath, async (
            HttpContext context,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsRead, out _);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.ListEmailAccountsAsync(ct)));
        })
        .WithName("ListUserEmailAccounts")
        .WithOpenParrot(Describe("List email accounts visible to the current user", OpenParrotCapabilities.EmailSettingsRead));

        routes.MapGet($"{accountsPath}/{{accountId}}", async (
            HttpContext context,
            string accountId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsRead, out _);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var account = await gateway.GetEmailAccountAsync(accountId, ct);
                return account is null ? Results.NotFound() : Results.Ok(account);
            });
        })
        .WithName("GetUserEmailAccount")
        .WithOpenParrot(Describe("Get an email account visible to the current user", OpenParrotCapabilities.EmailSettingsRead));

        routes.MapPut($"{accountsPath}/{{accountId}}", async (
            HttpContext context,
            string accountId,
            EmailAccountSettingsUpsert request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsWrite, out var principal);
            if (denied is not null) return denied;

            // A normal user can only create/update an account for themself.
            // Settings independently derives the same delegated subject and
            // enforces ownership for both existing and new records.
            if (!principal!.IsAdmin)
            {
                request = request with
                {
                    OwnerUserId = principal.UserId,
                    OwnerUserIdSpecified = true
                };
            }

            return await ExecuteAsync(async () =>
                Results.Ok(await gateway.UpsertEmailAccountAsync(accountId, request, ct)));
        })
        .WithName("PutUserEmailAccount")
        .WithOpenParrot(Describe("Create or update an email account", OpenParrotCapabilities.EmailSettingsWrite));

        routes.MapDelete($"{accountsPath}/{{accountId}}", async (
            HttpContext context,
            string accountId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsWrite, out _);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
                await gateway.DeleteEmailAccountAsync(accountId, ct) ? Results.NoContent() : Results.NotFound());
        })
        .WithName("DeleteUserEmailAccount")
        .WithOpenParrot(Describe("Delete an email account", OpenParrotCapabilities.EmailSettingsWrite));

        routes.MapGet($"{accountsPath}/{{accountId}}/polling", async (
            HttpContext context,
            string accountId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsRead, out _);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var polling = await gateway.GetEmailAccountPollingAsync(accountId, ct);
                return polling is null ? Results.NotFound() : Results.Ok(polling);
            });
        })
        .WithName("GetUserEmailAccountPolling")
        .WithOpenParrot(Describe("Get email account polling configuration", OpenParrotCapabilities.EmailSettingsRead));

        routes.MapPut($"{accountsPath}/{{accountId}}/polling", async (
            HttpContext context,
            string accountId,
            EmailAccountPollingUpsert request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsWrite, out _);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var polling = await gateway.UpsertEmailAccountPollingAsync(accountId, request, ct);
                return polling is null ? Results.NotFound() : Results.Ok(polling);
            });
        })
        .WithName("PutUserEmailAccountPolling")
        .WithOpenParrot(Describe("Update email account polling configuration", OpenParrotCapabilities.EmailSettingsWrite));

        routes.MapGet($"{accountsPath}/{{accountId}}/rules", async (
            HttpContext context,
            string accountId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsRead, out _);
            return denied ?? await ExecuteAsync(async () => Results.Ok(await gateway.ListEmailRoutingRulesAsync(accountId, ct)));
        })
        .WithName("ListUserEmailRoutingRules")
        .WithOpenParrot(Describe("List email routing rules", OpenParrotCapabilities.EmailSettingsRead));

        routes.MapPost($"{accountsPath}/{{accountId}}/rules", async (
            HttpContext context,
            string accountId,
            EmailRoutingRuleUpsert request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsWrite, out _);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var rule = await gateway.CreateEmailRoutingRuleAsync(accountId, request, ct);
                return rule is null
                    ? Results.NotFound()
                    : Results.Created(
                        $"{accountsPath}/{Uri.EscapeDataString(accountId)}/rules/{Uri.EscapeDataString(rule.RuleId)}",
                        rule);
            });
        })
        .WithName("CreateUserEmailRoutingRule")
        .WithOpenParrot(Describe("Create an email routing rule", OpenParrotCapabilities.EmailSettingsWrite));

        routes.MapGet($"{accountsPath}/{{accountId}}/rules/{{ruleId}}", async (
            HttpContext context,
            string accountId,
            string ruleId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsRead, out _);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var rule = await gateway.GetEmailRoutingRuleAsync(accountId, ruleId, ct);
                return rule is null ? Results.NotFound() : Results.Ok(rule);
            });
        })
        .WithName("GetUserEmailRoutingRule")
        .WithOpenParrot(Describe("Get an email routing rule", OpenParrotCapabilities.EmailSettingsRead));

        routes.MapPut($"{accountsPath}/{{accountId}}/rules/{{ruleId}}", async (
            HttpContext context,
            string accountId,
            string ruleId,
            EmailRoutingRuleUpsert request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsWrite, out _);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
            {
                var rule = await gateway.UpsertEmailRoutingRuleAsync(accountId, ruleId, request, ct);
                return rule is null ? Results.NotFound() : Results.Ok(rule);
            });
        })
        .WithName("PutUserEmailRoutingRule")
        .WithOpenParrot(Describe("Update an email routing rule", OpenParrotCapabilities.EmailSettingsWrite));

        routes.MapDelete($"{accountsPath}/{{accountId}}/rules/{{ruleId}}", async (
            HttpContext context,
            string accountId,
            string ruleId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsWrite, out _);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
                await gateway.DeleteEmailRoutingRuleAsync(accountId, ruleId, ct) ? Results.NoContent() : Results.NotFound());
        })
        .WithName("DeleteUserEmailRoutingRule")
        .WithOpenParrot(Describe("Delete an email routing rule", OpenParrotCapabilities.EmailSettingsWrite));

        routes.MapPost($"{accountsPath}/{{accountId}}/rules/reorder", async (
            HttpContext context,
            string accountId,
            EmailRoutingRuleReorder request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var denied = AuthorizeUser(context, config, OpenParrotCapabilities.EmailSettingsWrite, out _);
            if (denied is not null) return denied;
            return await ExecuteAsync(async () =>
                await gateway.ReorderEmailRoutingRulesAsync(accountId, request, ct) ? Results.NoContent() : Results.NotFound());
        })
        .WithName("ReorderUserEmailRoutingRules")
        .WithOpenParrot(Describe("Reorder email routing rules", OpenParrotCapabilities.EmailSettingsWrite));
    }

    private static IResult? AuthorizeUser(
        HttpContext context,
        IConfiguration config,
        string capability,
        out OpenParrotPrincipal? principal)
    {
        principal = null;
        var denied = ConnectAuthorizationHelpers.AuthorizePublic(context, config, capability);
        if (denied is not null)
        {
            return denied;
        }

        principal = OpenParrotPrincipal.From(context);
        return principal?.Kind == OpenParrotPrincipalKind.User
            && !string.IsNullOrWhiteSpace(principal.UserId)
                ? null
                : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (AgentConfigurationValidationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (AgentSettingsAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return Results.NotFound();
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static Action<OpenParrotOperationMetadata> Describe(string summary, string capability) => operation =>
    {
        operation.Summary = summary;
        operation.Description = "Requires a human user. Non-admin access is restricted to email accounts owned by the delegated subject.";
        operation.Tags = ["channels", "email", "accounts"];
        operation.RequiredScopes.Add(capability);
    };
}
