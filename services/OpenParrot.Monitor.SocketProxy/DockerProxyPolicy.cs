using System.Text.RegularExpressions;

namespace OpenParrot.Monitor.SocketProxy;

public static partial class DockerProxyPolicy
{
    [GeneratedRegex("^/containers/(?<id>[a-fA-F0-9]{12,64})/(?<operation>json|stats)$")]
    private static partial Regex ContainerPath();

    public static bool IsMethodAllowed(string method) => string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase);

    public static string? ResolveGetPath(string path, IReadOnlyDictionary<string, string> query)
    {
        if (path is "/_ping" or "/version" or "/info") return query.Count == 0 ? path : null;
        if (path == "/containers/json")
        {
            if (query.Keys.Any(key => key is not ("all" or "filters"))) return null;
            var values = new List<string>();
            if (query.TryGetValue("all", out var all)) values.Add($"all={Uri.EscapeDataString(all)}");
            if (query.TryGetValue("filters", out var filters)) values.Add($"filters={Uri.EscapeDataString(filters)}");
            return values.Count == 0 ? path : $"{path}?{string.Join('&', values)}";
        }

        var match = ContainerPath().Match(path);
        if (!match.Success) return null;
        var operation = match.Groups["operation"].Value;
        if (operation == "json" && query.Count > 0) return null;
        if (operation == "stats" && query.Keys.Any(key => key != "stream")) return null;
        return operation == "stats" ? $"{path}?stream=false" : path;
    }
}
