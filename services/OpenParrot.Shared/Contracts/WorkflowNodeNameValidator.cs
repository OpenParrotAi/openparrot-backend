using System.Text.RegularExpressions;

namespace OpenParrot.Shared.Contracts;

/// <summary>
/// Defines the canonical workflow node name used by graph references and workflow artifact
/// directories. Canonical names are safe, portable path segments and are stored without
/// normalization.
/// </summary>
public static partial class WorkflowNodeNameValidator
{
    public const int MaxLength = 64;
    public const string Pattern = "^[a-z0-9]+(?:-[a-z0-9]+)*$";
    public const string FormatError =
        "Every node name must be a 1-64 character lowercase slug using letters and digits separated by single hyphens.";
    public const string DuplicateError = "Every node name must be unique (case-insensitive).";

    public static bool IsCanonical(string? nodeName)
    {
        if (nodeName is not { Length: > 0 and <= MaxLength })
        {
            return false;
        }

        var match = CanonicalNameRegex().Match(nodeName);
        return match.Success && match.Index == 0 && match.Length == nodeName.Length;
    }

    public static string? GetNameValidationError(string? nodeName)
        => IsCanonical(nodeName) ? null : FormatError;

    public static string? GetNamesValidationError(IReadOnlyList<DelegationPlanNodeSubmission>? nodes)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes ?? [])
        {
            if (!names.Add(node.NodeId))
            {
                return DuplicateError;
            }

            var error = GetNameValidationError(node.NodeId);
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalNameRegex();
}
