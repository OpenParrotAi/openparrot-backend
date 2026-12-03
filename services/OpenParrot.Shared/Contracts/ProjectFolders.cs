using System.Globalization;
using System.Text;

namespace OpenParrot.Shared.Contracts;

public static class ProjectFolders
{
    public static string Name(string projectName, int number = 1)
    {
        var text = projectName.Trim().ToLowerInvariant().Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("ß", "ss");
        var slug = new StringBuilder();
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') slug.Append(ch);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        }
        var name = slug.ToString().Trim('-');
        if (name.Length == 0) name = "project";
        var suffix = number <= 1 ? "" : "-" + number.ToString(CultureInfo.InvariantCulture);
        return name[..Math.Min(name.Length, 30 - suffix.Length)].TrimEnd('-') + suffix;
    }

    public static bool IsLegacy(string path, string? projectId = null)
    {
        var parts = path.Split('/');
        return parts.Length == 2 && parts[0] is "Projects" or "projects"
            && Guid.TryParseExact(parts[1], "N", out _) && (projectId is null || parts[1] == projectId);
    }

    public static bool IsValid(string path)
    {
        if (IsLegacy(path)) return true;
        var parts = path.Split('/');
        return parts.Length == 2 && parts[0] == "projects" && parts[1].Length is > 0 and <= 30
            && parts[1][0] != '-' && parts[1][^1] != '-'
            && parts[1].All(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    }
}
