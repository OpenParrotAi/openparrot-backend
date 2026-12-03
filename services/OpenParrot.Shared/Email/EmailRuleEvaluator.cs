using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Email;

/// <summary>
/// Evaluates an inbound email against a set of routing rules and returns the winning rule.
/// First-match-wins; rules must be pre-ordered by <see cref="EmailRoutingRuleRecord.Priority"/> ascending
/// before calling <see cref="FirstMatch"/>. Only enabled rules are considered.
/// All string matches are case-insensitive; folder is an exact match, headers use substring (Contains).
/// Any null or empty filter on a rule means "match any".
/// </summary>
public static class EmailRuleEvaluator
{
    public static EmailRoutingRuleRecord? FirstMatch(
        string folder,
        string from,
        IReadOnlyList<string> to,
        string subject,
        IEnumerable<EmailRoutingRuleRecord> rulesInPriorityOrder)
    {
        folder ??= string.Empty;
        from ??= string.Empty;
        subject ??= string.Empty;
        to ??= Array.Empty<string>();

        foreach (var rule in rulesInPriorityOrder)
        {
            if (!rule.Enabled) continue;
            if (!MatchesFolder(rule.MatchFolder, folder)) continue;
            if (!Contains(rule.MatchFromContains, from)) continue;
            if (!ContainsAny(rule.MatchToContains, to)) continue;
            if (!Contains(rule.MatchSubjectContains, subject)) continue;
            return rule;
        }
        return null;
    }

    private static bool MatchesFolder(string? filter, string folder)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        return string.Equals(filter.Trim(), folder.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool Contains(string? filter, string haystack)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        return haystack.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAny(string? filter, IReadOnlyList<string> haystacks)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        foreach (var h in haystacks)
        {
            if (!string.IsNullOrEmpty(h) && h.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
