using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Swagger;

namespace OpenParrot.Connect.Services.Endpoints;

internal sealed class ClientCompatibilityEndpointModule : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/client-compatibility", () => TypedResults.Ok(new ClientCompatibilityResponse(
            ClientCompatibility.SchemaVersion,
            ClientCompatibility.BackendVersion,
            ClientCompatibility.ApiContract,
            ClientCompatibility.MinimumAppVersion)))
        .WithName("GetClientCompatibility")
        .Produces<ClientCompatibilityResponse>(StatusCodes.Status200OK)
        .WithOpenParrot(metadata =>
        {
            metadata.Summary = "Get app compatibility requirements";
            metadata.Tags = ["compatibility"];
            metadata.Public = true;
        });
    }
}

internal sealed record ClientCompatibilityResponse(
    int SchemaVersion,
    string BackendVersion,
    int ApiContract,
    string MinimumAppVersion);
