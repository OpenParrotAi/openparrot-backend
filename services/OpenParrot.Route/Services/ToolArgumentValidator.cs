using System.Text.Json;
using System.Text.RegularExpressions;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Services;

public sealed record ToolArgumentValidationResult(
    bool IsValid,
    string? Error,
    string? ErrorCode = null,
    string? ArgumentPath = null,
    string? RecoveryHint = null);

public interface IToolArgumentValidator
{
    ToolArgumentValidationResult Validate(ToolDefinition toolDefinition, string argumentsJson);
}

public sealed class ToolArgumentValidator : IToolArgumentValidator
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);

    public ToolArgumentValidationResult Validate(ToolDefinition toolDefinition, string argumentsJson)
    {
        try
        {
            using var schemaDocument = JsonDocument.Parse(toolDefinition.GetRequiredParametersSchema());
            using var argsDocument = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);

            var schemaRoot = schemaDocument.RootElement;
            var argsRoot = argsDocument.RootElement;
            return ValidateAgainstSchema(schemaRoot, argsRoot, null);
        }
        catch (InvalidOperationException ex)
        {
            return Invalid("invalid_schema", ex.Message, null);
        }
        catch (JsonException)
        {
            return Invalid("invalid_json", "Tool arguments must be valid JSON.", null);
        }
        catch (RegexMatchTimeoutException)
        {
            return Invalid("invalid_schema", "The tool argument schema contains an invalid pattern constraint.", null);
        }
        catch (ArgumentException)
        {
            return Invalid("invalid_schema", "The tool argument schema contains an invalid constraint.", null);
        }
    }

    private static ToolArgumentValidationResult ValidateAgainstSchema(JsonElement schema, JsonElement value, string? path)
    {
        if (schema.TryGetProperty("type", out var schemaType)
            && schemaType.ValueKind == JsonValueKind.String)
        {
            var expectedType = schemaType.GetString();
            if (!MatchesType(value, expectedType))
            {
                return Invalid("type_mismatch", FormatTypeError(path, expectedType), path);
            }
        }

        if (schema.TryGetProperty("enum", out var enumElement)
            && enumElement.ValueKind == JsonValueKind.Array
            && !MatchesEnum(value, enumElement))
        {
            return Invalid("enum_mismatch", FormatEnumError(path), path);
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var stringValidation = ValidateString(schema, value, path);
            if (!stringValidation.IsValid)
            {
                return stringValidation;
            }
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            var numberValidation = ValidateNumber(schema, value, path);
            if (!numberValidation.IsValid)
            {
                return numberValidation;
            }
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            var objectValidation = ValidateObject(schema, value, path);
            if (!objectValidation.IsValid)
            {
                return objectValidation;
            }
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            var arrayValidation = ValidateArray(schema, value, path);
            if (!arrayValidation.IsValid)
            {
                return arrayValidation;
            }
        }

        return Valid();
    }

    private static ToolArgumentValidationResult ValidateObject(JsonElement schema, JsonElement value, string? path)
    {
        var requiredProperties = GetRequiredProperties(schema);
        foreach (var property in requiredProperties)
        {
            if (!value.TryGetProperty(property, out _))
            {
                var argumentPath = JoinPath(path, property);
                return Invalid("missing_required_argument", $"Missing required {FormatArgumentName(argumentPath)}.", argumentPath);
            }
        }

        var propertySchemas = GetPropertySchemas(schema);
        if (schema.TryGetProperty("additionalProperties", out var additionalPropertiesElement))
        {
            foreach (var argumentProperty in value.EnumerateObject())
            {
                if (propertySchemas.ContainsKey(argumentProperty.Name))
                {
                    continue;
                }

                if (additionalPropertiesElement.ValueKind == JsonValueKind.False)
                {
                    var argumentPath = JoinPath(path, argumentProperty.Name);
                    return Invalid("unexpected_argument", $"Unexpected {FormatArgumentName(argumentPath)}.", argumentPath);
                }

                if (additionalPropertiesElement.ValueKind == JsonValueKind.Object)
                {
                    var additionalValidation = ValidateAgainstSchema(additionalPropertiesElement, argumentProperty.Value, JoinPath(path, argumentProperty.Name));
                    if (!additionalValidation.IsValid)
                    {
                        return additionalValidation;
                    }
                }
            }
        }

        foreach (var propertySchema in propertySchemas)
        {
            if (!value.TryGetProperty(propertySchema.Key, out var argumentValue))
            {
                continue;
            }

            var propertyValidation = ValidateAgainstSchema(propertySchema.Value, argumentValue, JoinPath(path, propertySchema.Key));
            if (!propertyValidation.IsValid)
            {
                return propertyValidation;
            }
        }

        return Valid();
    }

    private static ToolArgumentValidationResult ValidateArray(JsonElement schema, JsonElement value, string? path)
    {
        var length = value.GetArrayLength();
        if (TryGetInt32Constraint(schema, "minItems", out var minItems) && length < minItems)
        {
            return Invalid(
                "array_too_short",
                $"{FormatArgumentName(path)} must contain at least {minItems} item(s).",
                path);
        }

        if (TryGetInt32Constraint(schema, "maxItems", out var maxItems) && length > maxItems)
        {
            return Invalid(
                "array_too_long",
                $"{FormatArgumentName(path)} must contain at most {maxItems} item(s).",
                path);
        }

        if (!schema.TryGetProperty("items", out var itemsSchema)
            || itemsSchema.ValueKind != JsonValueKind.Object)
        {
            return Valid();
        }

        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            var itemValidation = ValidateAgainstSchema(itemsSchema, item, JoinPath(path, $"[{index}]"));
            if (!itemValidation.IsValid)
            {
                return itemValidation;
            }

            index++;
        }

        return Valid();
    }

    private static ToolArgumentValidationResult ValidateString(JsonElement schema, JsonElement value, string? path)
    {
        var text = value.GetString() ?? string.Empty;
        if (TryGetInt32Constraint(schema, "minLength", out var minLength) && text.Length < minLength)
        {
            return Invalid(
                "string_too_short",
                $"{FormatArgumentName(path)} must contain at least {minLength} character(s).",
                path);
        }

        if (TryGetInt32Constraint(schema, "maxLength", out var maxLength) && text.Length > maxLength)
        {
            return Invalid(
                "string_too_long",
                $"{FormatArgumentName(path)} must contain at most {maxLength} character(s).",
                path);
        }

        if (schema.TryGetProperty("pattern", out var patternElement)
            && patternElement.ValueKind == JsonValueKind.String
            && !Regex.IsMatch(text, patternElement.GetString()!, RegexOptions.CultureInvariant, PatternTimeout))
        {
            return Invalid(
                "pattern_mismatch",
                $"{FormatArgumentName(path)} does not match the required format.",
                path);
        }

        return Valid();
    }

    private static ToolArgumentValidationResult ValidateNumber(JsonElement schema, JsonElement value, string? path)
    {
        if (!value.TryGetDouble(out var number))
        {
            return Valid();
        }

        if (TryGetDoubleConstraint(schema, "minimum", out var minimum) && number < minimum)
        {
            return Invalid(
                "number_below_minimum",
                $"{FormatArgumentName(path)} must be at least {minimum}.",
                path);
        }

        if (TryGetDoubleConstraint(schema, "maximum", out var maximum) && number > maximum)
        {
            return Invalid(
                "number_above_maximum",
                $"{FormatArgumentName(path)} must be at most {maximum}.",
                path);
        }

        return Valid();
    }

    private static bool TryGetInt32Constraint(JsonElement schema, string name, out int value)
    {
        value = default;
        return schema.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out value);
    }

    private static bool TryGetDoubleConstraint(JsonElement schema, string name, out double value)
    {
        value = default;
        return schema.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetDouble(out value);
    }

    private static ToolArgumentValidationResult Valid() => new(true, null);

    private static ToolArgumentValidationResult Invalid(string code, string message, string? path) => new(
        false,
        message,
        code,
        path,
        "Retry using values that satisfy the tool's current argument schema.");

    private static HashSet<string> GetRequiredProperties(JsonElement schema)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!schema.TryGetProperty("required", out var requiredElement)
            || requiredElement.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in requiredElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                result.Add(item.GetString()!);
            }
        }

        return result;
    }

    private static Dictionary<string, JsonElement> GetPropertySchemas(JsonElement schema)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (!schema.TryGetProperty("properties", out var propertiesElement)
            || propertiesElement.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in propertiesElement.EnumerateObject())
        {
            result[property.Name] = property.Value;
        }

        return result;
    }

    private static string FormatTypeError(string? path, string? expectedType)
    {
        if (string.IsNullOrWhiteSpace(path) && string.Equals(expectedType, "object", StringComparison.OrdinalIgnoreCase))
        {
            return "Tool arguments must be a JSON object.";
        }

        return $"{FormatArgumentName(path)} must be of type '{expectedType}'.";
    }

    private static string FormatEnumError(string? path)
    {
        return $"{FormatArgumentName(path)} must match one of the allowed enum values.";
    }

    private static string FormatArgumentName(string? path)
    {
        return string.IsNullOrWhiteSpace(path) ? "tool arguments" : $"tool argument '{path}'";
    }

    private static string JoinPath(string? path, string segment)
    {
        if (segment.StartsWith("[", StringComparison.Ordinal))
        {
            return string.IsNullOrWhiteSpace(path) ? segment : $"{path}{segment}";
        }

        return string.IsNullOrWhiteSpace(path) ? segment : $"{path}.{segment}";
    }

    private static bool MatchesType(JsonElement value, string? expectedType)
    {
        return expectedType?.ToLowerInvariant() switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            _ => true
        };
    }

    private static bool MatchesEnum(JsonElement value, JsonElement enumElement)
    {
        foreach (var candidate in enumElement.EnumerateArray())
        {
            if (candidate.ValueKind != value.ValueKind)
            {
                continue;
            }

            if (candidate.ValueKind == JsonValueKind.String
                && string.Equals(candidate.GetString(), value.GetString(), StringComparison.Ordinal))
            {
                return true;
            }

            if (candidate.ValueKind == JsonValueKind.Number
                && candidate.ToString() == value.ToString())
            {
                return true;
            }

            if (candidate.ValueKind is JsonValueKind.True or JsonValueKind.False
                && candidate.GetBoolean() == value.GetBoolean())
            {
                return true;
            }

            if (candidate.ValueKind == JsonValueKind.Null)
            {
                return true;
            }
        }

        return false;
    }
}
