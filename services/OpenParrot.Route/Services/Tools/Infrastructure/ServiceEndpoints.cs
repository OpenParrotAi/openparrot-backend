namespace OpenParrot.Route.Services.Tools.Infrastructure;

/// <summary>
/// Typed access to the OpenParrot cross-service base URLs.
/// Replaces the 21-times-duplicated <c>config["OpenParrot:ConnectBaseUrl"] ?? "http://localhost:5091"</c> literal pattern.
/// </summary>
public sealed class ServiceEndpoints
{
    public const string DefaultConnectBaseUrl = "http://localhost:5091";
    public const string DefaultSettingsBaseUrl = "http://localhost:5094";
    public const string DefaultRouteBaseUrl = "http://localhost:5092";
    public const string DefaultSessionBaseUrl = "http://localhost:5093";

    public string ConnectBaseUrl { get; }
    public string SettingsBaseUrl { get; }
    public string RouteBaseUrl { get; }
    public string SessionBaseUrl { get; }

    public ServiceEndpoints(IConfiguration config)
    {
        ConnectBaseUrl = (config["OpenParrot:ConnectBaseUrl"] ?? DefaultConnectBaseUrl).TrimEnd('/');
        SettingsBaseUrl = (config["OpenParrot:SettingsBaseUrl"] ?? DefaultSettingsBaseUrl).TrimEnd('/');
        RouteBaseUrl = (config["OpenParrot:RouteBaseUrl"] ?? DefaultRouteBaseUrl).TrimEnd('/');
        SessionBaseUrl = (config["OpenParrot:SessionBaseUrl"] ?? DefaultSessionBaseUrl).TrimEnd('/');
    }
}
