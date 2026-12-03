using System.Text.Json;

namespace OpenParrot.Route.Services;

public static class HttpFailureSanitizer
{
    public static async Task<string> DescribeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var statusCode = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (TryParseProblemDetails(body, out var details))
        {
            return $"status={statusCode}; {details}";
        }

        return $"status={statusCode}; error=upstream_error";
    }

    private static bool TryParseProblemDetails(string? body, out string details)
    {
        details = "error=upstream_error";
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var error = root.TryGetProperty("error", out var nestedError) && nestedError.ValueKind == JsonValueKind.Object
                ? nestedError
                : root;

            var parts = new List<string>();
            if (TryReadInt(error, "code", out var numericCode))
            {
                parts.Add($"errorCode={numericCode}");
            }

            if (TryReadString(error, "type", out var type))
            {
                parts.Add($"errorType={type}");
            }

            if (TryReadString(error, "status", out var status))
            {
                parts.Add($"errorStatus={status}");
            }

            if (TryReadString(error, "code", out var stringCode))
            {
                parts.Add($"errorCodeText={stringCode}");
            }

            if (HasString(error, "message") || HasString(error, "description") || HasString(root, "detail") || HasString(root, "title"))
            {
                parts.Add("message=redacted");
            }

            if (parts.Count == 0)
            {
                return false;
            }

            details = string.Join("; ", parts.Distinct(StringComparer.Ordinal));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadInt(JsonElement element, string propertyName, out int value)
    {
        value = default;
        return element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out value);
    }

    private static bool TryReadString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = property.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        value = raw.Length > 100 ? raw[..100] : raw;
        return true;
    }

    private static bool HasString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(property.GetString());
    }
}