using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenParrot.Route.Llm;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Web;

public sealed class WebFetchTool : IBuiltinTool
{
    private readonly RouteEgressClient _egressClient;
    private readonly IConfiguration _config;

    public WebFetchTool(IHttpClientFactory httpClientFactory, IConfiguration config)
    {
        _egressClient = new RouteEgressClient(config, httpClientFactory);
        _config = config;
    }

    public string Name => "web_fetch";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var url = args.GetStringOrDefault("url");
        var targetUri = WebToolHelpers.ValidateWebUri(url);
        var parsedMaxBytes = args.GetIntOrDefault("maxBytes", 0);
        var maxBytes = parsedMaxBytes > 0
            ? WebToolHelpers.ClampMaxBytes(parsedMaxBytes, _config)
            : WebToolHelpers.GetDefaultWebResponseLimit(_config);

        var response = await _egressClient.FetchAsync(
            new EgressWebFetchRequest(targetUri.ToString(), maxBytes),
            cancellationToken);
        if (response.Failure is { } failure)
        {
            throw new ToolTerminalException(
                failure.Code,
                failure.Kind switch
                {
                    EgressFailureKind.Configuration => ToolExecutionFailureKind.Configuration,
                    EgressFailureKind.Policy => ToolExecutionFailureKind.PolicyDenied,
                    EgressFailureKind.Availability => ToolExecutionFailureKind.Transient,
                    _ => ToolExecutionFailureKind.Upstream
                },
                failure.Message);
        }

        return JsonSerializer.Serialize(new
        {
            url = response.Url,
            statusCode = response.StatusCode,
            reasonPhrase = response.ReasonPhrase,
            contentType = response.ContentType,
            contentLength = response.ContentLength,
            truncated = response.Truncated,
            isText = response.IsText,
            content = response.Content,
            contentBase64 = response.ContentBase64
        });
    }
}

/// <summary>
/// Shared helpers for the web tools (response-size limits, content-type sniffing,
/// Gemini response extraction, web URI validation, JSON scalar coercion).
/// </summary>
internal static class WebToolHelpers
{
    public static Uri ValidateWebUri(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("The url must be an absolute HTTP or HTTPS URL.");
        }

        return uri;
    }

    public static int GetDefaultWebResponseLimit(IConfiguration config)
    {
        var configured = config["OpenParrot:Tools:WebFetch:MaxBytes"];
        return int.TryParse(configured, out var parsed) ? ClampMaxBytes(parsed, config) : 131072;
    }

    public static int ClampMaxBytes(int requestedBytes, IConfiguration config)
    {
        var configuredCeiling = config["OpenParrot:Tools:WebFetch:HardMaxBytes"];
        var hardLimit = int.TryParse(configuredCeiling, out var parsedHardLimit) && parsedHardLimit > 0
            ? parsedHardLimit
            : 262144;

        return Math.Clamp(requestedBytes, 1, hardLimit);
    }

    public static async Task<byte[]> ReadLimitedBytesAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];

        while (buffer.Length < maxBytes)
        {
            var remaining = maxBytes - (int)buffer.Length;
            var bytesRead = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), cancellationToken);
            if (bytesRead == 0)
            {
                break;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, bytesRead), cancellationToken);
        }

        return buffer.ToArray();
    }

    public static bool IsTextContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        return contentType.Contains("text/", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("ecmascript", StringComparison.OrdinalIgnoreCase);
    }

    public static string DecodeText(byte[] bytes, string? charset)
    {
        try
        {
            var encoding = string.IsNullOrWhiteSpace(charset)
                ? Encoding.UTF8
                : Encoding.GetEncoding(charset);
            return encoding.GetString(bytes);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    public static string ExtractGeminiText(JsonElement candidate)
    {
        if (candidate.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (!candidate.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (!content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var combined = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                combined.Append(text.GetString());
            }
        }

        return combined.ToString();
    }

    public static string[] ExtractGeminiStringArray(JsonElement element, string propertyName, string childPropertyName)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(propertyName, out var container)
            || container.ValueKind != JsonValueKind.Object
            || !container.TryGetProperty(childPropertyName, out var array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    result.Add(s);
                }
            }
        }

        return result.ToArray();
    }

    public static object[] ExtractGeminiSources(JsonElement candidate)
    {
        if (candidate.ValueKind != JsonValueKind.Object
            || !candidate.TryGetProperty("groundingMetadata", out var grounding)
            || grounding.ValueKind != JsonValueKind.Object
            || !grounding.TryGetProperty("groundingChunks", out var chunks)
            || chunks.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var sources = new List<object>();
        foreach (var chunk in chunks.EnumerateArray())
        {
            if (chunk.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!chunk.TryGetProperty("web", out var web) || web.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? title = web.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String ? titleEl.GetString() : null;
            string? uri = web.TryGetProperty("uri", out var uriEl) && uriEl.ValueKind == JsonValueKind.String ? uriEl.GetString() : null;

            if (!string.IsNullOrWhiteSpace(uri))
            {
                sources.Add(new { title, url = uri });
            }
        }

        return sources.ToArray();
    }

    public static string? ReadJsonScalarAsString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            _ => null
        };
    }
}
