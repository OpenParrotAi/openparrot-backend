using System.Collections.Generic;

namespace OpenParrot.Shared.Tools;

public static class ToolRiskLevel
{
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";
    public const string Critical = "critical";

    public static readonly IReadOnlyList<string> Ordered = [Low, Medium, High, Critical];

    public static readonly IReadOnlySet<string> Known = new HashSet<string>(Ordered, StringComparer.OrdinalIgnoreCase);

    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return Known.Contains(trimmed) ? trimmed.ToLowerInvariant() : null;
    }

    public static int? Index(string? value)
    {
        var normalized = Normalize(value);
        if (normalized is null)
        {
            return null;
        }

        for (var i = 0; i < Ordered.Count; i++)
        {
            if (string.Equals(Ordered[i], normalized, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return null;
    }

    public static int Compare(string? left, string? right)
    {
        var l = Index(left) ?? -1;
        var r = Index(right) ?? -1;
        return l.CompareTo(r);
    }

    public static string? Max(IEnumerable<string?> values)
    {
        string? result = null;
        var bestIndex = -1;
        foreach (var value in values)
        {
            var idx = Index(value);
            if (idx is null)
            {
                continue;
            }

            if (idx.Value > bestIndex)
            {
                bestIndex = idx.Value;
                result = Ordered[idx.Value];
            }
        }

        return result;
    }

    public static bool Covers(string? cap, string? required)
    {
        var capIndex = Index(cap);
        var requiredIndex = Index(required);
        if (capIndex is null || requiredIndex is null)
        {
            return false;
        }

        return capIndex.Value >= requiredIndex.Value;
    }
}
