namespace OpenParrot.Egress.Llm;

internal static class LocalProviderEndpointResolver
{
    public static string ResolveLmStudioChat(string baseUrl) => Resolve(
        baseUrl,
        "/v1/chat/completions",
        "/v1/models",
        "/v1");

    public static string ResolveLmStudioModels(string baseUrl) => Resolve(
        baseUrl,
        "/v1/models",
        "/v1/chat/completions",
        "/v1");

    public static string ResolveOllamaChat(string baseUrl) => Resolve(
        baseUrl,
        "/api/chat",
        "/api/tags",
        "/api");

    public static string ResolveOllamaModels(string baseUrl) => Resolve(
        baseUrl,
        "/api/tags",
        "/api/chat",
        "/api");

    private static string Resolve(
        string baseUrl,
        string targetSuffix,
        string alternateSuffix,
        string apiPrefix)
    {
        var trimmed = baseUrl.TrimEnd('/');
        if (trimmed.EndsWith(targetSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        if (trimmed.EndsWith(alternateSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat(trimmed.AsSpan(0, trimmed.Length - alternateSuffix.Length), targetSuffix);
        }
        if (trimmed.EndsWith(apiPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return $"{trimmed}{targetSuffix[apiPrefix.Length..]}";
        }
        return $"{trimmed}{targetSuffix}";
    }
}
