using System.Text.Json;
using System.Text.RegularExpressions;
using OpenParrot.Shared.Llm;

namespace OpenParrot.ToolRunner;

internal static class WorkerArgumentValidator
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);

    public static bool IsValid(ToolDefinition definition, string argumentsJson)
    {
        try
        {
            using var schema = JsonDocument.Parse(definition.GetRequiredParametersSchema());
            using var arguments = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return Validate(schema.RootElement, arguments.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool Validate(JsonElement schema, JsonElement value)
    {
        if (schema.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String
            && !MatchesType(value, type.GetString()))
        {
            return false;
        }

        if (schema.TryGetProperty("enum", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && !choices.EnumerateArray().Any(choice => JsonElement.DeepEquals(choice, value)))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Object => ValidateObject(schema, value),
            JsonValueKind.Array => ValidateArray(schema, value),
            JsonValueKind.String => ValidateString(schema, value.GetString() ?? string.Empty),
            JsonValueKind.Number => ValidateNumber(schema, value),
            _ => true
        };
    }

    private static bool ValidateObject(JsonElement schema, JsonElement value)
    {
        if (schema.TryGetProperty("required", out var required)
            && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var requiredProperty in required.EnumerateArray())
            {
                if (requiredProperty.ValueKind != JsonValueKind.String
                    || !value.TryGetProperty(requiredProperty.GetString()!, out _))
                {
                    return false;
                }
            }
        }

        var properties = schema.TryGetProperty("properties", out var propertySchemas)
                         && propertySchemas.ValueKind == JsonValueKind.Object
            ? propertySchemas
            : default;
        var disallowAdditional = schema.TryGetProperty("additionalProperties", out var additional)
                                 && additional.ValueKind == JsonValueKind.False;
        foreach (var property in value.EnumerateObject())
        {
            if (properties.ValueKind == JsonValueKind.Object
                && properties.TryGetProperty(property.Name, out var propertySchema))
            {
                if (!Validate(propertySchema, property.Value))
                {
                    return false;
                }
            }
            else if (disallowAdditional)
            {
                return false;
            }
            else if (additional.ValueKind == JsonValueKind.Object && !Validate(additional, property.Value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValidateArray(JsonElement schema, JsonElement value)
    {
        var count = value.GetArrayLength();
        if (TryGetInt(schema, "minItems", out var min) && count < min
            || TryGetInt(schema, "maxItems", out var max) && count > max)
        {
            return false;
        }

        if (!schema.TryGetProperty("items", out var itemSchema)
            || itemSchema.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        return value.EnumerateArray().All(item => Validate(itemSchema, item));
    }

    private static bool ValidateString(JsonElement schema, string value)
    {
        if (TryGetInt(schema, "minLength", out var min) && value.Length < min
            || TryGetInt(schema, "maxLength", out var max) && value.Length > max)
        {
            return false;
        }

        return !schema.TryGetProperty("pattern", out var pattern)
               || pattern.ValueKind != JsonValueKind.String
               || Regex.IsMatch(value, pattern.GetString()!, RegexOptions.CultureInvariant, PatternTimeout);
    }

    private static bool ValidateNumber(JsonElement schema, JsonElement value)
    {
        if (!value.TryGetDouble(out var number))
        {
            return false;
        }

        return (!TryGetDouble(schema, "minimum", out var min) || number >= min)
               && (!TryGetDouble(schema, "maximum", out var max) || number <= max);
    }

    private static bool MatchesType(JsonElement value, string? type) => type?.ToLowerInvariant() switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true
    };

    private static bool TryGetInt(JsonElement schema, string name, out int value)
    {
        value = default;
        return schema.TryGetProperty(name, out var element)
               && element.ValueKind == JsonValueKind.Number
               && element.TryGetInt32(out value);
    }

    private static bool TryGetDouble(JsonElement schema, string name, out double value)
    {
        value = default;
        return schema.TryGetProperty(name, out var element)
               && element.ValueKind == JsonValueKind.Number
               && element.TryGetDouble(out value);
    }
}
