using OpenParrot.Settings.Services.Helpers;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Settings.Services.Endpoints;

/// <summary>
/// Route-only settings operations used by the settings tools during an agent run.
/// </summary>
internal sealed class RuntimeAgentSettingsEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        ConfigureRead(routes.MapGet("/api/settings/runtime/agents/{agentId}/configuration", async (
            HttpContext context,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!IsRoute(context))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var agent = await store.GetAgentAsync(agentId, cancellationToken);
            return agent is null ? Results.NotFound() : Results.Ok(agent);
        })
        .Produces<AgentConfiguration>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound), "runtime.GetAgentConfiguration", "Get an agent configuration for a Route run");

        ConfigureWrite(routes.MapPut("/api/settings/runtime/agents/{agentId}/configuration", async (
            HttpContext context,
            string agentId,
            AgentConfigurationUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!IsRoute(context))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                if (await store.GetAgentAsync(agentId, cancellationToken) is null)
                {
                    return Results.NotFound();
                }

                return Results.Ok(await store.UpsertAgentAsync(agentId, request, cancellationToken));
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
        .Produces<AgentConfiguration>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict), "runtime.UpdateAgentConfiguration", "Update an agent configuration for a Route run");

        ConfigureRead(routes.MapGet("/api/settings/runtime/agents/{agentId}/instructions", async (
            HttpContext context,
            string agentId,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!IsRoute(context))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var document = await store.GetAgentDocumentAsync(agentId, AgentDocumentType.Markdown, cancellationToken);
            return document is null
                ? Results.NotFound()
                : Results.Ok(ToMarkdownDocument(document));
        })
        .Produces<AgentMarkdownDocument>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound), "runtime.GetAgentInstructions", "Get agent instructions for a Route run");

        ConfigureWrite(routes.MapPut("/api/settings/runtime/agents/{agentId}/instructions", async (
            HttpContext context,
            string agentId,
            AgentMarkdownUpsert request,
            SettingsStore store,
            CancellationToken cancellationToken) =>
        {
            if (!IsRoute(context))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                var document = await store.UpsertAgentDocumentAsync(
                    agentId,
                    AgentDocumentType.Markdown,
                    new AgentDocumentUpsert(request.Markdown, "markdown"),
                    cancellationToken);
                return document is null
                    ? Results.NotFound()
                    : Results.Ok(ToMarkdownDocument(document));
            }
            catch (SettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .Produces<AgentMarkdownDocument>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound), "runtime.UpdateAgentInstructions", "Update agent instructions for a Route run");
    }

    private static bool IsRoute(HttpContext context) =>
        SettingsInternalServiceHelpers.IsNamedServiceCall(context, OpenParrotServicePrincipals.Route);

    private static AgentMarkdownDocument ToMarkdownDocument(AgentDocumentRecord document) =>
        new(document.AgentId, document.ContentText, document.UpdatedAt);

    private static void ConfigureRead(RouteHandlerBuilder endpoint, string name, string summary)
    {
        Configure(endpoint, name, summary, OpenParrotCapabilities.AgentRuntimeRead);
    }

    private static void ConfigureWrite(RouteHandlerBuilder endpoint, string name, string summary)
    {
        Configure(endpoint, name, summary, OpenParrotCapabilities.AgentRuntimeWrite);
    }

    private static void Configure(RouteHandlerBuilder endpoint, string name, string summary, string capability)
    {
        endpoint.RequireSettingsCapability(
                capability,
                allowedInternalServices: [OpenParrotServicePrincipals.Route])
            .WithName(name)
            .WithOpenParrot(metadata =>
            {
                metadata.Summary = summary;
                metadata.Internal = true;
                metadata.Tags = new List<string> { "runtime", "agents" };
                metadata.RequiredScopes.Add(capability);
            });
    }
}
