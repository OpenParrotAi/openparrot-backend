namespace OpenParrot.Shared.Skills;

public static class SkillWorkspacePathNaming
{
    public static string CreateGlobalSkillSlug(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        var previousWasSeparator = false;

        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
                previousWasSeparator = false;
                continue;
            }

            if (!previousWasSeparator)
            {
                builder.Append('-');
                previousWasSeparator = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "skill" : slug;
    }
}