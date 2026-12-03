using OpenParrot.Shared.Contracts;
using OpenParrot.Connect.Services.Helpers;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the provider configuration routes:
/// <list type="bullet">
///   <item><c>/api/admin/settings/providers</c> list</item>
///   <item><c>/api/jobs</c> current-user settings-job listing</item>
///   <item><c>/api/admin/settings/providers/{provider}</c> CRUD + model refresh</item>
/// </list>
/// </summary>
internal sealed class ProviderSettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/admin/settings/providers", async (
            HttpContext httpContext,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.ProviderSettingsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            return Results.Ok(await gateway.ListProviderSettingsAsync(cancellationToken));
        })
        .WithName("ListProviderSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "List providers";
            m.Tags = new List<string>
            {
                "providers",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsRead);
        });

        routes.MapGet("/api/jobs", async (
            HttpContext httpContext,
            string? agentId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.JobsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Ok(await gateway.ListSettingsJobsAsync(agentId, principal.UserId, cancellationToken));
        })
        .WithName("ListSettingsJobs")
        .WithOpenParrot(m =>
        {
            m.Summary = "List jobs";
            m.Tags = new List<string>
            {
                "jobs",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsRead);
        });

        routes.MapGet("/api/admin/settings/jobs", async (
            HttpContext httpContext,
            string? agentId,
            string? creatorUserId,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.JobsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            return Results.Ok(await gateway.ListSettingsJobsAsync(agentId, creatorUserId, cancellationToken));
        })
        .WithName("ListAdminSettingsJobs")
        .WithOpenParrot(m =>
        {
            m.Summary = "List settings jobs as an administrator";
            m.Tags = new List<string> { "jobs", "admin", "settings" };
            m.RequiredScopes.Add(OpenParrotCapabilities.JobsRead);
        });

        routes.MapGet("/api/admin/settings/providers/{provider}", async (
            HttpContext httpContext,
            string provider,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.ProviderSettingsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            if (!Enum.TryParse<LlmProviderKind>(provider, true, out var parsedProvider))
            {
                return Results.BadRequest($"Unknown provider '{provider}'.");
            }

            return Results.Ok(await gateway.GetProviderSettingsAsync(parsedProvider, cancellationToken));
        })
        .WithName("GetProviderSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get providers provider";
            m.Tags = new List<string>
            {
                "providers",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsRead);
        });

        routes.MapPut("/api/admin/settings/providers/{provider}", async (
            HttpContext httpContext,
            string provider,
            ProviderSettingsUpsert request,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.ProviderSettingsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (!Enum.TryParse<LlmProviderKind>(provider, true, out var parsedProvider))
            {
                return Results.BadRequest($"Unknown provider '{provider}'.");
            }

            try
            {
                return Results.Ok(await gateway.UpsertProviderSettingsAsync(parsedProvider, request, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithName("UpsertProviderSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get providers provider";
            m.Tags = new List<string>
            {
                "providers",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsWrite);
        });

        routes.MapPost("/api/admin/settings/providers/{provider}/refresh-models", async (
            HttpContext httpContext,
            string provider,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.ProviderSettingsRefresh);
            if (authResult is not null)
            {
                return authResult;
            }

            if (!Enum.TryParse<LlmProviderKind>(provider, true, out var parsedProvider))
            {
                return Results.BadRequest($"Unknown provider '{provider}'.");
            }

            try
            {
                return Results.Ok(await gateway.RefreshProviderSettingsModelsAsync(parsedProvider, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("RefreshProviderSettingsModels")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get providers provider refresh-models";
            m.Tags = new List<string>
            {
                "providers",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsRefresh);
        });

        routes.MapDelete("/api/admin/settings/providers/{provider}", async (
            HttpContext httpContext,
            string provider,
            AgentSettingsGateway gateway,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = AdminAuthorizationHelpers.Authorize(httpContext, config, OpenParrotCapabilities.ProviderSettingsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            if (!Enum.TryParse<LlmProviderKind>(provider, true, out var parsedProvider))
            {
                return Results.BadRequest($"Unknown provider '{provider}'.");
            }

            try
            {
                return await gateway.DeleteProviderSettingsAsync(parsedProvider, cancellationToken) ? Results.NoContent() : Results.NotFound();
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("DeleteProviderSettings")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get providers provider";
            m.Tags = new List<string>
            {
                "providers",
            };
            m.RequiredScopes.Add(OpenParrotCapabilities.ProviderSettingsWrite);
        });
    }
}
