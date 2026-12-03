using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace OpenParrot.Shared.Tools;

public static class ToolAllowlistPattern
{
    public static bool IsPattern(string entry)
    {
        if (string.IsNullOrEmpty(entry))
        {
            return false;
        }

        return entry.IndexOf('*') >= 0;
    }

    public static bool IsValidPattern(string entry, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(entry))
        {
            error = "Pattern must not be empty.";
            return false;
        }

        if (entry.IndexOf('*') < 0)
        {
            return true;
        }

        try
        {
            _ = GlobToRegex(entry);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        return true;
    }

    public static bool Matches(string toolName, string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        if (pattern.IndexOf('*') < 0)
        {
            return string.Equals(toolName, pattern, StringComparison.OrdinalIgnoreCase);
        }

        var regex = GlobToRegex(pattern);
        return regex.IsMatch(toolName);
    }

    public static bool Matches(string toolName, IEnumerable<string> entries)
    {
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            if (Matches(toolName, entry.Trim()))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> Expand(IEnumerable<string> entries, IEnumerable<string> candidates)
    {
        var result = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var literals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var trimmed = entry.Trim();
            literals.Add(trimmed);
        }

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var canonical = candidate.Trim().ToLowerInvariant();
            if (literals.Contains(canonical))
            {
                result.Add(canonical);
                continue;
            }

            foreach (var literal in literals)
            {
                if (literal.IndexOf('*') >= 0 && Matches(canonical, literal))
                {
                    result.Add(canonical);
                    break;
                }
            }
        }

        return result.ToArray();
    }

    public static IReadOnlyList<string> Patterns(IEnumerable<string> entries)
    {
        return entries
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Where(IsPattern)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
    }

    public static IReadOnlyList<string> Literals(IEnumerable<string> entries)
    {
        return entries
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Where(value => !IsPattern(value))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
    }

    private static Regex GlobToRegex(string pattern)
    {
        var escaped = Regex.Escape(pattern).Replace("\\*", ".*");
        return new Regex("^" + escaped + "$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }
}
