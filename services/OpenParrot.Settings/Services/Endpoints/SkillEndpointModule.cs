using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the per-user skill CRUD routes:
/// <list type="bullet">
///   <item><c>GET    /api/settings/skills</c></item>
///   <item><c>GET    /api/settings/skills/{name}</c></item>
///   <item><c>POST   /api/settings/skills</c></item>
///   <item><c>PUT    /api/settings/skills/{name}</c></item>
///   <item><c>DELETE /api/settings/skills/{name}</c></item>
/// </list>
/// Non-admin users see only their own skills.
/// </summary>
internal sealed class SkillEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/skills", async (
            HttpContext httpContext,
            string? ownerUserId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            var isRuntimeService = SettingsInternalServiceHelpers.IsNamedServiceCall(httpContext, OpenParrotServicePrincipals.Route);
            var isAdmin = SettingsInternalServiceHelpers.IsLegacyDevelopmentBootstrapCall(httpContext) || principal?.IsAdmin == true;
            var callerUserId = principal?.UserId;
            string? visibleToUserId = null;
            if (!isAdmin && !isRuntimeService)
            {
                if (principal?.Kind != OpenParrotPrincipalKind.User || string.IsNullOrWhiteSpace(callerUserId))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                if (!string.IsNullOrWhiteSpace(ownerUserId) && !string.Equals(ownerUserId, callerUserId, StringComparison.Ordinal))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                visibleToUserId = callerUserId;
                ownerUserId = null;
            }

            return Results.Ok(await store.ListSkillsAsync(ownerUserId, visibleToUserId, cancellationToken));
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.SkillsRead,
            OpenParrotCapabilities.SkillsRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetSkills")
        .WithOpenParrot(m =>
        {
            m.Summary = "List skills";
            m.Tags = new List<string> { "skills" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRead);
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRuntimeRead);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/skills/{name}", async (
            HttpContext httpContext,
            string name,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var principal = OpenParrotPrincipal.From(httpContext);
            var isRuntimeService = SettingsInternalServiceHelpers.IsNamedServiceCall(httpContext, OpenParrotServicePrincipals.Route);
            var isAdmin = SettingsInternalServiceHelpers.IsLegacyDevelopmentBootstrapCall(httpContext) || principal?.IsAdmin == true;
            var callerUserId = principal?.UserId;
            var skill = await store.GetSkillAsync(name, cancellationToken);
            if (skill is not null
                && !isAdmin
                && !isRuntimeService
                && skill.Availability != SkillAvailability.Global
                && !string.Equals(skill.OwnerUserId, callerUserId, StringComparison.Ordinal))
            {
                return Results.NotFound();
            }

            return skill is null ? Results.NotFound() : Results.Ok(skill);
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.SkillsRead,
            OpenParrotCapabilities.SkillsRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.GetSkillsBy_name")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get skills name";
            m.Tags = new List<string> { "skills" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRead);
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRuntimeRead);
            m.Internal = true;
        });

        routes.MapPost("/api/settings/skills", async (
            HttpContext httpContext,
            SkillCreate request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var principal = OpenParrotPrincipal.From(httpContext);
                var created = await store.CreateSkillAsync(request, principal?.UserId, SettingsInternalServiceHelpers.IsLegacyDevelopmentBootstrapCall(httpContext) || principal?.IsAdmin == true, cancellationToken);
                return Results.Created($"/api/settings/skills/{Uri.EscapeDataString(created.Name)}", created);
            }
            catch (SettingsForbiddenException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.SkillsWrite,
            OpenParrotCapabilities.SkillsRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.PostSkills")
        .WithOpenParrot(m =>
        {
            m.Summary = "List skills";
            m.Tags = new List<string> { "skills" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRuntimeWrite);
            m.Internal = true;
        });

        routes.MapPut("/api/settings/skills/{name}", async (
            HttpContext httpContext,
            string name,
            SkillUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var principal = OpenParrotPrincipal.From(httpContext);
                return Results.Ok(await store.UpsertSkillAsync(name, request, principal?.UserId, SettingsInternalServiceHelpers.IsLegacyDevelopmentBootstrapCall(httpContext) || principal?.IsAdmin == true, cancellationToken));
            }
            catch (SettingsForbiddenException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.SkillsWrite,
            OpenParrotCapabilities.SkillsRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.PutSkillsBy_name")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get skills name";
            m.Tags = new List<string> { "skills" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRuntimeWrite);
            m.Internal = true;
        });

        routes.MapDelete("/api/settings/skills/{name}", async (
            HttpContext httpContext,
            string name,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var principal = OpenParrotPrincipal.From(httpContext);
                return await store.DeleteSkillAsync(name, principal?.UserId, SettingsInternalServiceHelpers.IsLegacyDevelopmentBootstrapCall(httpContext) || principal?.IsAdmin == true, cancellationToken) ? Results.NoContent() : Results.NotFound();
            }
            catch (SettingsForbiddenException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
        })
        .RequireSettingsCapabilityOrRuntime(
            OpenParrotCapabilities.SkillsWrite,
            OpenParrotCapabilities.SkillsRuntimeWrite,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("app.DeleteSkillsBy_name")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get skills name";
            m.Tags = new List<string> { "skills" };
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsWrite);
            m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRuntimeWrite);
            m.Internal = true;
        });
    }
}
