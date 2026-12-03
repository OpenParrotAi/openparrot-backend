using Microsoft.AspNetCore.Routing;

namespace OpenParrot.Shared.Endpoints;

/// <summary>
/// Marks a class that owns a slice of a service's HTTP route table. Discovered
/// at startup by <see cref="EndpointModuleExtensions.AddEndpointModules"/> and
/// given the application's <see cref="IEndpointRouteBuilder"/> to register
/// routes against. Replaces the legacy inline endpoint block in
/// <c>Program.cs</c>.
/// </summary>
public interface IEndpointModule
{
    void MapEndpoints(IEndpointRouteBuilder routes);
}
