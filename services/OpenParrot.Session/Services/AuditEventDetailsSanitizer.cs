using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Session.Services;

public sealed class AuditEventDetailsSanitizer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<string, string> KnownPlaintextSummaries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["queue empty"] = "queue_empty",
        ["dequeued request"] = "dequeued_request",
        ["chat is not registered for the agent telegram binding."] = "chat_not_registered",
        ["telegram message routed"] = "telegram_message_routed",
        ["expired"] = "expired",
        ["recent"] = "recent"
    };

    private static readonly Dictionary<string, IReadOnlySet<string>> AllowedKeysBySchema = new(StringComparer.Ordinal)
    {
        ["route.ingress.v1"] = new HashSet<string>(StringComparer.Ordinal)
        {
            "requestId",
            "routeStatus",
            "summary"
        },
        ["route.worker.v1"] = new HashSet<string>(StringComparer.Ordinal)
        {
            "runId",
            "attempt",
            "status",
            "worker",
            "error",
            "errorFingerprint",
            "summary"
        },
        ["connect.inbound.v1"] = new HashSet<string>(StringComparer.Ordinal)
        {
            "deletedMessages",
            "policy",
            "retryAfterSeconds",
            "partitionKind",
            "requestId",
            "routeStatus",
            "summary"
        },
        ["telegram.inbound.v1"] = new HashSet<string>(StringComparer.Ordinal)
        {
            "deletedMessages",
            "policy",
            "retryAfterSeconds",
            "partitionKind",
            "requestId",
            "routeStatus",
            "summary"
        },
        ["telegram.outbound.v1"] = new HashSet<string>(StringComparer.Ordinal)
        {
            "deliveryId",
            "reason",
            "fallback",
            "status",
            "telegramErrorCode",
            "telegramDescription",
            "summary"
        },
        ["telegram.chat_action.v1"] = new HashSet<string>(StringComparer.Ordinal)
        {
            "operationId",
            "action",
            "maxDurationSeconds",
            "reason",
            "error",
            "errorFingerprint",
            "summary"
        },
        ["audit.generic.v1"] = new HashSet<string>(StringComparer.Ordinal)
        {
            "requestId",
            "runId",
            "deliveryId",
            "operationId",
            "deletedMessages",
            "policy",
            "retryAfterSeconds",
            "partitionKind",
            "reason",
            "status",
            "routeStatus",
            "telegramErrorCode",
            "telegramDescription",
            "error",
            "errorFingerprint",
            "summary"
        }
    };

    public string Sanitize(AuditEvent auditEvent)
    {
        var schema = ResolveSchema(auditEvent);
        var allowedKeys = AllowedKeysBySchema[schema];
        var sanitized = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schema"] = schema
        };

        var redactions = new SortedSet<string>(StringComparer.Ordinal);
        var droppedFields = new SortedSet<string>(StringComparer.Ordinal);

        if (TryParseJsonObject(auditEvent.Details, out var jsonObject))
        {
            foreach (var property in jsonObject.EnumerateObject())
            {
                AddSanitizedField(allowedKeys, sanitized, redactions, droppedFields, NormalizeKey(property.Name), ExtractScalarValue(property.Value));
            }
        }
        else if (TryParseKeyValuePairs(auditEvent.Details, out var fields))
        {
            foreach (var field in fields)
            {
                AddSanitizedField(allowedKeys, sanitized, redactions, droppedFields, NormalizeKey(field.Key), field.Value);
            }
        }
        else
        {
            sanitized["summary"] = ToSummaryToken(auditEvent.Details);
            if (!KnownPlaintextSummaries.ContainsKey(auditEvent.Details.Trim()))
            {
                redactions.Add("summary");
                sanitized["summaryFingerprint"] = ComputeFingerprint(auditEvent.Details);
            }
        }

        if (redactions.Count > 0)
        {
            sanitized["redactions"] = redactions.ToArray();
        }

        if (droppedFields.Count > 0)
        {
            sanitized["droppedFields"] = droppedFields.ToArray();
        }

        return JsonSerializer.Serialize(sanitized, JsonOptions);
    }

    private static string ResolveSchema(AuditEvent auditEvent)
    {
        if (auditEvent.Service.StartsWith("OpenParrot.Route.Worker", StringComparison.Ordinal))
        {
            return "route.worker.v1";
        }

        if (auditEvent.Service.StartsWith("OpenParrot.Route", StringComparison.Ordinal))
        {
            return "route.ingress.v1";
        }

        if (auditEvent.Service.StartsWith("OpenParrot.Connect.TelegramDelivery", StringComparison.Ordinal))
        {
            return auditEvent.Action.StartsWith("TelegramChatAction", StringComparison.Ordinal)
                ? "telegram.chat_action.v1"
                : "telegram.outbound.v1";
        }

        if (auditEvent.Service.StartsWith("OpenParrot.Connect.TelegramPolling", StringComparison.Ordinal))
        {
            return "telegram.inbound.v1";
        }

        if (auditEvent.Service.StartsWith("OpenParrot.Connect", StringComparison.Ordinal))
        {
            return "connect.inbound.v1";
        }

        return "audit.generic.v1";
    }

    private static void AddSanitizedField(
        IReadOnlySet<string> allowedKeys,
        IDictionary<string, object?> sanitized,
        ISet<string> redactions,
        ISet<string> droppedFields,
        string key,
        object? value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (!allowedKeys.Contains(key))
        {
            droppedFields.Add(key);
            return;
        }

        if (value is null)
        {
            return;
        }

        if (IsSensitiveKey(key) || (value is string text && LooksSensitive(text)))
        {
            sanitized[key] = "redacted";
            redactions.Add(key);
            if (ShouldFingerprint(key) && value is string sensitiveText && !string.IsNullOrWhiteSpace(sensitiveText))
            {
                sanitized[$"{key}Fingerprint"] = ComputeFingerprint(sensitiveText);
            }
            return;
        }

        sanitized[key] = NormalizeScalarValue(value);
    }

    private static object NormalizeScalarValue(object value)
    {
        if (value is not string text)
        {
            return value;
        }

        if (long.TryParse(text, out var longValue))
        {
            return longValue;
        }

        if (double.TryParse(text, out var doubleValue))
        {
            return doubleValue;
        }

        if (bool.TryParse(text, out var boolValue))
        {
            return boolValue;
        }

        return text;
    }

    private static bool TryParseJsonObject(string details, out JsonElement root)
    {
        if (!string.IsNullOrWhiteSpace(details))
        {
            var trimmed = details.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using var document = JsonDocument.Parse(trimmed);
                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        root = document.RootElement.Clone();
                        return true;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        root = default;
        return false;
    }

    private static bool TryParseKeyValuePairs(string details, out IReadOnlyDictionary<string, string> values)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(details) || !details.Contains('=', StringComparison.Ordinal))
        {
            values = map;
            return false;
        }

        foreach (var segment in details.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = segment.IndexOf('=');
            if (separatorIndex <= 0)
            {
                continue;
            }

            var key = segment[..separatorIndex].Trim();
            var value = segment[(separatorIndex + 1)..].Trim();
            if (key.Length == 0)
            {
                continue;
            }

            map[key] = value;
        }

        values = map;
        return map.Count > 0;
    }

    private static object? ExtractScalarValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number when value.TryGetInt64(out var longValue) => longValue,
            JsonValueKind.Number when value.TryGetDouble(out var doubleValue) => doubleValue,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => null
        };
    }

    private static string NormalizeKey(string key)
    {
        var parts = new List<string>();
        var buffer = new StringBuilder();

        foreach (var ch in key)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer.Append(ch);
            }
            else if (buffer.Length > 0)
            {
                parts.Add(buffer.ToString());
                buffer.Clear();
            }
        }

        if (buffer.Length > 0)
        {
            parts.Add(buffer.ToString());
        }

        if (parts.Count == 0)
        {
            return string.Empty;
        }

        if (parts.Count == 1)
        {
            return LowercaseLeadingCharacter(parts[0]);
        }

        var normalized = new StringBuilder(parts[0].ToLowerInvariant());
        for (var index = 1; index < parts.Count; index++)
        {
            normalized.Append(char.ToUpperInvariant(parts[index][0]));
            if (parts[index].Length > 1)
            {
                normalized.Append(parts[index][1..]);
            }
        }

        return normalized.ToString();
    }

    private static string LowercaseLeadingCharacter(string value)
        => value.Length == 0 ? value : char.ToLowerInvariant(value[0]) + value[1..];

    private static string ToSummaryToken(string details)
    {
        var trimmed = details.Trim();
        if (KnownPlaintextSummaries.TryGetValue(trimmed, out var summary))
        {
            return summary;
        }

        return "redacted_free_text";
    }

    private static bool IsSensitiveKey(string key)
    {
        return key.Contains("token", StringComparison.OrdinalIgnoreCase)
            || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || key.Contains("password", StringComparison.OrdinalIgnoreCase)
            || key.Contains("message", StringComparison.OrdinalIgnoreCase)
            || key.Contains("text", StringComparison.OrdinalIgnoreCase)
            || key.Contains("body", StringComparison.OrdinalIgnoreCase)
            || key.Contains("content", StringComparison.OrdinalIgnoreCase)
            || key.Contains("subject", StringComparison.OrdinalIgnoreCase)
            || key.Contains("attachment", StringComparison.OrdinalIgnoreCase)
            || key.Contains("path", StringComparison.OrdinalIgnoreCase)
            || key.Contains("file", StringComparison.OrdinalIgnoreCase)
            || key.Contains("email", StringComparison.OrdinalIgnoreCase)
            || key.Contains("address", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "error", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldFingerprint(string key)
        => string.Equals(key, "error", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "summary", StringComparison.OrdinalIgnoreCase);

    private static bool LooksSensitive(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (value.Contains('@', StringComparison.Ordinal))
        {
            return true;
        }

        if (value.StartsWith("/", StringComparison.Ordinal) || value.Contains("\\", StringComparison.Ordinal))
        {
            return true;
        }

        if (value.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            return true;
        }

        return value.Length > 256 || IsJwtLike(value);
    }

    private static bool IsJwtLike(string value)
    {
        var firstDot = value.IndexOf('.');
        if (firstDot <= 0)
        {
            return false;
        }

        var secondDot = value.IndexOf('.', firstDot + 1);
        return secondDot > firstDot + 1 && secondDot < value.Length - 1;
    }

    private static string ComputeFingerprint(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }
}