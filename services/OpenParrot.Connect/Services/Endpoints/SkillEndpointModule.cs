using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Skills;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the skill routes (<c>/api/skills[/{name}]</c>). Skills are
/// always user-scoped: non-admin users can only manage their own
/// skills, admins can manage any.
/// </summary>
internal sealed class SkillEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/skills", async (
            HttpContext httpContext,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                return Results.Ok(await store.ListSkillsForUserAsync(principal.UserId, principal.IsAdmin, cancellationToken));
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("ListSkills")
        .WithOpenParrot(m =>
        {
            m.Summary = "List api skills";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapGet("/api/skills/{name}", async (
            HttpContext httpContext,
            string name,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                var skill = await store.GetSkillForUserAsync(principal.UserId, principal.IsAdmin, name, cancellationToken);
                return skill is null ? Results.NotFound() : Results.Ok(skill);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("GetSkill")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get name";
            m.Tags = new List<string>
            {
                "{name}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });

        routes.MapPost("/api/skills", async (
            HttpContext httpContext,
            SkillCreate request,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                var skill = await store.CreateSkillForUserAsync(principal.UserId, principal.IsAdmin, request, cancellationToken);
                return Results.Created($"/api/skills/{Uri.EscapeDataString(skill.Name)}", skill);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
            catch (AgentConfigurationConflictException ex)
            {
                return Results.Conflict(ex.Message);
            }
            catch (AgentSettingsAccessException ex)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message, title: "Skill access denied");
            }
        })
        .WithName("CreateSkill")
        .WithOpenParrot(m =>
        {
            m.Summary = "List api skills";
            m.Tags = new List<string>
            {
                "api",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapPut("/api/skills/{name}", async (
            HttpContext httpContext,
            string name,
            SkillUpsert request,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                var skill = await store.UpdateSkillForUserAsync(principal.UserId, principal.IsAdmin, name, request, cancellationToken);
                return skill is null ? Results.NotFound() : Results.Ok(skill);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
            catch (AgentConfigurationConflictException ex)
            {
                return Results.Conflict(ex.Message);
            }
            catch (AgentSettingsAccessException ex)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message, title: "Skill access denied");
            }
        })
        .WithName("UpsertSkill")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get name";
            m.Tags = new List<string>
            {
                "{name}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapGet("/api/skills/{name}/deletion-impact", async (
            HttpContext httpContext,
            string name,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                var existing = await store.GetSkillForUserAsync(principal.UserId, principal.IsAdmin, name, cancellationToken);
                if (existing is null)
                {
                    return Results.NotFound();
                }

                if (!principal.IsAdmin && !string.Equals(existing.OwnerUserId, principal.UserId, StringComparison.Ordinal))
                {
                    return Results.NotFound();
                }

                httpContext.Response.Headers.CacheControl = "no-store";
                var impact = await store.GetSkillDeletionImpactAsync(principal.UserId, principal.IsAdmin, existing.Name, cancellationToken);
                return impact is null ? Results.NotFound() : Results.Ok(impact);
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
        })
        .WithName("GetSkillDeletionImpact")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get live references to a skill before deletion";
            m.Tags = new List<string> { "api", "skills", "deletion-impact" };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });

        routes.MapDelete("/api/skills/{name}", async (
            HttpContext httpContext,
            string name,
            AgentSettingsGateway store,
            IConfiguration config,
            CancellationToken cancellationToken) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsWrite);
            if (authResult is not null)
            {
                return authResult;
            }

            var principal = OpenParrotPrincipal.From(httpContext);
            if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(principal.UserId))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                var deleted = await store.DeleteSkillForUserAsync(principal.UserId, principal.IsAdmin, name, cancellationToken);
                return deleted ? Results.NoContent() : Results.NotFound();
            }
            catch (AgentConfigurationValidationException ex)
            {
                return Results.BadRequest(ex.Message);
            }
            catch (AgentSettingsAccessException ex)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, detail: ex.Message, title: "Skill access denied");
            }
        })
        .WithName("DeleteSkill")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get name";
            m.Tags = new List<string>
            {
                "{name}",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsWrite);
        });
    }
}
