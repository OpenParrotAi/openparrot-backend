using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace OpenParrot.Shared.Endpoints;

public static class EndpointPolicyEnforcementExtensions
{
    public static IApplicationBuilder UseOpenParrotEndpointPolicyEnforcement(this IApplicationBuilder app) =>
        app.UseMiddleware<OpenParrotEndpointPolicyEnforcementMiddleware>();

    public static IEndpointRouteBuilder ValidateOpenParrotEndpointPolicies(this IEndpointRouteBuilder routes)
    {
        var failures = routes.DataSources
            .SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(static endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api", StringComparison.OrdinalIgnoreCase) == true)
            .Select(endpoint => new
            {
                Endpoint = endpoint,
                Policies = endpoint.Metadata.GetOrderedMetadata<OpenParrotDeclaredEndpointPolicy>()
            })
            .Where(static entry => entry.Policies.Count != 1)
            .Select(static entry => $"{entry.Endpoint.DisplayName ?? entry.Endpoint.RoutePattern.RawText}: expected one executable OpenParrot policy, found {entry.Policies.Count}")
            .ToArray();

        if (failures.Length > 0)
        {
            throw new InvalidOperationException(
                "OpenParrot endpoint policy validation failed:\n" + string.Join("\n", failures));
        }
        return routes;
    }
}

internal sealed class OpenParrotEndpointPolicyEnforcementMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint is RouteEndpoint route
            && route.RoutePattern.RawText?.StartsWith("/api", StringComparison.OrdinalIgnoreCase) == true
            && endpoint.Metadata.GetOrderedMetadata<OpenParrotDeclaredEndpointPolicy>().Count != 1)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "endpoint_policy_denied" });
            return;
        }

        await next(context);
    }
}
