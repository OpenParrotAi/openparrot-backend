using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using OpenParrot.Shared.Endpoints;

namespace OpenParrot.Connect.Services.Endpoints;

/// <summary>
/// Owns the <c>/api/llm/providers</c> route. Returns the static catalog
/// of supported LLM providers that the admin UI uses to populate the
/// provider dropdown.
/// </summary>
internal sealed class LlmProviderEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/llm/providers", (HttpContext httpContext, IConfiguration config) =>
        {
            var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotSecurity.ScopeAgentsRead);
            if (authResult is not null)
            {
                return authResult;
            }

            return Results.Ok(LlmProviderCatalog.Entries);
        })
        .WithName("ListLlmProviders")
        .WithOpenParrot(m =>
        {
            m.Summary = "List providers";
            m.Tags = new List<string>
            {
                "providers",
            };
            m.RequiredScopes.Add(OpenParrotSecurity.ScopeAgentsRead);
        });
    }
}
