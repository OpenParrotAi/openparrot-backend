using System.Text.Json;
using OpenParrot.Route.Services.Tools.Contracts;

namespace OpenParrot.Route.Services.Tools.Infrastructure;

/// <summary>
/// Lightweight wrapper around <see cref="JsonDocument"/> that owns the document's lifetime
/// and exposes typed property accessors. Replaces the 34-times-duplicated
/// <c>using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);</c> pattern.
/// </summary>
public readonly struct JsonArgs : IDisposable
{
    private readonly JsonDocument? _document;

    private JsonArgs(JsonDocument? document)
    {
        _document = document;
    }

    public bool IsEmpty => _document is null;

    /// <summary>
    /// Parses <paramref name="json"/>, treating null/whitespace as an empty object.
    /// </summary>
    public static JsonArgs Open(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new JsonArgs(null);
        }

        return new JsonArgs(JsonDocument.Parse(json));
    }

    /// <summary>
    /// Parses an arbitrary <see cref="JsonDocument"/> that the caller already owns.
    /// </summary>
    public static JsonArgs From(JsonDocument document) => new(document);

    public JsonElement Root => _document?.RootElement ?? default;

    /// <summary>
    /// Drop-in replacement for the duplicated
    /// <c>JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json)</c> pattern.
    /// Returns a fresh <see cref="JsonDocument"/> the caller must dispose.
    /// </summary>
    public static JsonDocument Parse(string? json) =>
        JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);

    public bool TryGetElement(string propertyName, out JsonElement value)
    {
        if (_document is null)
        {
            value = default;
            return false;
        }

        return _document.RootElement.TryGetProperty(propertyName, out value);
    }

    public bool HasProperty(string propertyName) => TryGetElement(propertyName, out _);

    public string? GetStringOrDefault(string propertyName, string? defaultValue = null)
    {
        if (!TryGetElement(propertyName, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return defaultValue;
        }

        return element.GetString() ?? defaultValue;
    }

    public string GetRequiredString(string propertyName)
    {
        if (!TryGetElement(propertyName, out var element) || element.ValueKind != JsonValueKind.String)
        {
            throw RequiredString(propertyName);
        }

        return element.GetString()
            ?? throw RequiredString(propertyName);
    }

    public int GetIntOrDefault(string propertyName, int defaultValue)
    {
        if (!TryGetElement(propertyName, out var element))
        {
            return defaultValue;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt32(out var value) => value,
            JsonValueKind.String when int.TryParse(element.GetString(), out var parsed) => parsed,
            _ => defaultValue,
        };
    }

    public long GetLongOrDefault(string propertyName, long defaultValue)
    {
        if (!TryGetElement(propertyName, out var element))
        {
            return defaultValue;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt64(out var value) => value,
            JsonValueKind.String when long.TryParse(element.GetString(), out var parsed) => parsed,
            _ => defaultValue,
        };
    }

    public double GetDoubleOrDefault(string propertyName, double defaultValue)
    {
        if (!TryGetElement(propertyName, out var element))
        {
            return defaultValue;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetDouble(out var value) => value,
            JsonValueKind.String when double.TryParse(element.GetString(), out var parsed) => parsed,
            _ => defaultValue,
        };
    }

    public bool GetBoolOrDefault(string propertyName, bool defaultValue)
    {
        if (!TryGetElement(propertyName, out var element))
        {
            return defaultValue;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => defaultValue,
        };
    }

    public IReadOnlyList<string> GetStringArrayOrDefault(string propertyName, IReadOnlyList<string>? defaultValue = null)
    {
        if (!TryGetElement(propertyName, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return defaultValue ?? [];
        }

        var result = new List<string>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (s is not null)
                {
                    result.Add(s);
                }
            }
        }

        return result;
    }

    public void Dispose() => _document?.Dispose();

    private static ToolUsageException RequiredString(string propertyName) => new(
        "required_string_argument",
        ToolExecutionFailureKind.InvalidArguments,
        $"Tool argument '{propertyName}' is required and must be a string.",
        propertyName,
        "Retry with the required string argument.");
}
