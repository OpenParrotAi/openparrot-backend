using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenParrot.Route.Services.Helpers;

/// <summary>
/// JSON options used by the Route service's run-proxy endpoints. Mirrors
/// the Connect <c>ForwardingHelpers.CreateSessionJsonOptions</c> pattern
/// (Web defaults + enum-as-string).
/// </summary>
internal static class RouteJsonOptions
{
    public static JsonSerializerOptions CreateRouteJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
