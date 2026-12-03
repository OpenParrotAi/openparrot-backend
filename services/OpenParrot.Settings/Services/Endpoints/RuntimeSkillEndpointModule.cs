using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

internal sealed class RuntimeSkillEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        Configure(routes.MapPost("/api/settings/runtime/users/{userId}/agents/{agentId}/skills", (
            HttpContext context, string userId, string agentId, SkillCreate request, SettingsStore store, CancellationToken ct) =>
            MutateAsync(context, async () =>
            {
                var result = await store.CreateSkillForAgentAsync(agentId, request, userId, ct);
                return result is null
                    ? Results.NotFound()
                    : Results.Created($"/api/settings/skills/{Uri.EscapeDataString(result.Name)}", result);
            }))
            .Produces<SkillRecord>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict), "runtime.CreateUserSkillForAgent");

        Configure(routes.MapPut("/api/settings/runtime/users/{userId}/agents/{agentId}/skills/{name}", (
            HttpContext context, string userId, string agentId, string name, SkillUpsert request, SettingsStore store, CancellationToken ct) =>
            MutateAsync(context, async () =>
            {
                var result = await store.UpsertSkillForAgentAsync(agentId, name, request, userId, ct);
                return result is null ? Results.NotFound() : Results.Ok(result);
            }))
            .Produces<SkillRecord>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict), "runtime.UpsertUserSkillForAgent");

        Configure(routes.MapDelete("/api/settings/runtime/users/{userId}/agents/{agentId}/skills/{name}", (
            HttpContext context, string userId, string agentId, string name, SettingsStore store, CancellationToken ct) =>
            MutateAsync(context, async () =>
            {
                var deleted = await store.DeleteSkillForAgentAsync(agentId, name, userId, ct);
                return deleted switch
                {
                    true => Results.NoContent(),
                    _ => Results.NotFound()
                };
            }))
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound), "runtime.DeleteUserSkillForAgent");

        Configure(routes.MapPost("/api/settings/runtime/users/{userId}/skills", (
            HttpContext context, string userId, SkillCreate request, SettingsStore store, CancellationToken ct) =>
            MutateAsync(context, async () =>
            {
                var result = await store.CreateSkillAsync(request, userId, isAdmin: false, ct);
                return Results.Created($"/api/settings/skills/{Uri.EscapeDataString(result.Name)}", result);
            })), "runtime.CreateUserSkill");

        Configure(routes.MapPut("/api/settings/runtime/users/{userId}/skills/{name}", (
            HttpContext context, string userId, string name, SkillUpsert request, SettingsStore store, CancellationToken ct) =>
            MutateAsync(context, async () => Results.Ok(await store.UpsertSkillAsync(name, request, userId, isAdmin: false, ct)))),
            "runtime.UpsertUserSkill");

        Configure(routes.MapDelete("/api/settings/runtime/users/{userId}/skills/{name}", (
            HttpContext context, string userId, string name, SettingsStore store, CancellationToken ct) =>
            MutateAsync(context, async () => await store.DeleteSkillAsync(name, userId, isAdmin: false, ct)
                ? Results.NoContent() : Results.NotFound())), "runtime.DeleteUserSkill");
    }

    private static void Configure(RouteHandlerBuilder endpoint, string name)
    {
        endpoint.RequireSettingsCapability(OpenParrotCapabilities.SkillsRuntimeWrite,
                allowedInternalServices: [OpenParrotServicePrincipals.Route])
            .WithName(name)
            .WithOpenParrot(m =>
            {
                m.Summary = "Mutate a skill as the user of a Route run";
                m.Internal = true;
                m.Tags = new List<string> { "runtime", "skills" };
                m.RequiredScopes.Add(OpenParrotCapabilities.SkillsRuntimeWrite);
            });
    }

    private static async Task<IResult> MutateAsync(HttpContext context, Func<Task<IResult>> mutate)
    {
        // Only Route can assert its queued request's acting user. Store methods
        // enforce the same owner/editability rules as a regular user mutation.
        if (!SettingsInternalServiceHelpers.IsNamedServiceCall(context, OpenParrotServicePrincipals.Route))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        try { return await mutate(); }
        catch (SettingsForbiddenException ex) { return Results.Json(new { error = ex.Message }, statusCode: 403); }
        catch (SettingsConflictException ex) { return Results.Conflict(new { error = ex.Message }); }
        catch (SettingsValidationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    }
}
