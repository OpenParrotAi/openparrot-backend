using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Owns the tool CRUD + runtime-config routes:
/// <list type="bullet">
///   <item><c>GET /api/settings/tools</c></item>
///   <item><c>GET /api/settings/tools/{name}</c></item>
///   <item><c>GET /api/settings/tools/{name}/runtime-config</c></item>
///   <item><c>PUT /api/settings/tools/{name}/runtime-config</c></item>
///   <item><c>POST /api/settings/tools</c></item>
///   <item><c>PUT /api/settings/tools/{name}</c></item>
///   <item><c>DELETE /api/settings/tools/{name}</c></item>
///   <item><c>POST /api/settings/runtime/tools/execution-bundle</c></item>
/// </list>
/// </summary>
internal sealed class ToolEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings/runtime/tools", async (
            HttpContext httpContext,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            return Results.Ok((await store.ListToolsAsync(cancellationToken))
                .Where(tool => tool.Enabled != false));
        })
        .RequireSettingsCapability(
            OpenParrotCapabilities.ToolsRuntimeRead,
            allowedInternalServices: [OpenParrotServicePrincipals.Route])
        .WithName("runtime.GetTools")
        .WithOpenParrot(m =>
        {
            m.Summary = "List tool definitions for Route";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ToolsRuntimeRead);
            m.Internal = true;
        });

        routes.MapGet("/api/settings/tools", async (
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await store.ListToolsAsync(cancellationToken));
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ToolsRead, adminOnly: true)
        .WithName("app.GetTools")
        .WithOpenParrot(m =>
        {
            m.Summary = "List tools";
            m.Tags = new List<string> { "tools" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ToolsRead);
        });

        routes.MapGet("/api/settings/tools/{name}", async (
            string name,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            var tool = await store.GetToolAsync(name, cancellationToken);
            return tool is null ? Results.NotFound() : Results.Ok(tool);
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ToolsRead, adminOnly: true)
        .WithName("app.GetToolsBy_name")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get tools name";
            m.Tags = new List<string> { "tools" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ToolsRead);
        });

        if (!NativeExternalTools.IsAvailable) return;

        routes.MapGet("/api/settings/tools/{name}/runtime-config", async (
            string name,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var runtimeConfig = await store.GetExternalToolRuntimeConfigAsync(name, cancellationToken);
                return runtimeConfig is null ? Results.NotFound() : Results.Ok(runtimeConfig);
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (SettingsForbiddenException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ToolsConfigure, adminOnly: true)
        .WithName("app.GetToolsBy_nameRuntimeconfig")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get tools name runtime-config";
            m.Tags = new List<string> { "tools" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ToolsConfigure);
        });

        routes.MapPut("/api/settings/tools/{name}/runtime-config", async (
            string name,
            ExternalToolRuntimeConfigUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await store.UpsertExternalToolRuntimeConfigAsync(name, request, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (SettingsForbiddenException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ToolsConfigure, adminOnly: true)
        .WithName("app.PutToolsBy_nameRuntimeconfig")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get tools name runtime-config";
            m.Tags = new List<string> { "tools" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ToolsConfigure);
        });

        routes.MapPost("/api/settings/tools", async (
            ToolCreate request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var created = await store.CreateToolAsync(request, cancellationToken);
                return Results.Created($"/api/settings/tools/{Uri.EscapeDataString(created.Name)}", created);
            }
            catch (SettingsConflictException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (SettingsForbiddenException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ToolsWrite, adminOnly: true)
        .WithName("app.PostTools")
        .WithOpenParrot(m =>
        {
            m.Summary = "List tools";
            m.Tags = new List<string> { "tools" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ToolsWrite);
        });

        routes.MapPut("/api/settings/tools/{name}", async (
            string name,
            ToolUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await store.UpsertToolAsync(name, request, cancellationToken));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (SettingsForbiddenException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ToolsWrite, adminOnly: true)
        .WithName("app.PutToolsBy_name")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get tools name";
            m.Tags = new List<string> { "tools" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ToolsWrite);
        });

        routes.MapDelete("/api/settings/tools/{name}", async (
            string name,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return await store.DeleteToolAsync(name, cancellationToken) ? Results.NoContent() : Results.NotFound();
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .RequireSettingsCapability(OpenParrotCapabilities.ToolsWrite, adminOnly: true)
        .WithName("app.DeleteToolsBy_name")
        .WithOpenParrot(m =>
        {
            m.Summary = "Get tools name";
            m.Tags = new List<string> { "tools" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ToolsWrite);
        });

        routes.MapPost("/api/settings/runtime/tools/execution-bundle", async (
            HttpContext httpContext,
            ToolRunnerExecutionBundleRequest request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!SettingsInternalServiceHelpers.IsInternalServiceCall(httpContext))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                var bundle = await store.GetToolRunnerExecutionBundleAsync(request, cancellationToken);
                return bundle is null ? Results.NotFound() : Results.Ok(bundle);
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
        .RequireSettingsCapability(
            OpenParrotCapabilities.ToolsRuntimeUse,
            allowedInternalServices: [OpenParrotServicePrincipals.ToolRunner])
        .WithName("app.PostRuntimeToolsExecutionBundle")
        .WithOpenParrot(m =>
        {
            m.Summary = "Resolve an atomic external-tool execution bundle";
            m.Tags = new List<string> { "runtime", "internal" };
            m.RequiredScopes.Add(OpenParrotCapabilities.ToolsRuntimeUse);
            m.Internal = true;
        });
    }
}
