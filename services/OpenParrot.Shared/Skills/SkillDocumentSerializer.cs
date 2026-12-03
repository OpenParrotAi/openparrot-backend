using System.Text;

namespace OpenParrot.Shared.Skills;

public sealed record SkillDocument(
    string Name,
    string Description,
    string Markdown,
    string? OwnerAgentId = null,
    IReadOnlyList<string>? Synonyms = null
);

public static class SkillDocumentSerializer
{
    public static bool TryParse(string content, out SkillDocument? document, out string error)
    {
        document = null;

        if (!TryExtractFrontmatter(content, out var metadata, out var markdown, out error))
        {
            return false;
        }

        if (!metadata.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name))
        {
            error = "missing a non-empty 'name' header";
            return false;
        }

        if (!metadata.TryGetValue("description", out var description) || string.IsNullOrWhiteSpace(description))
        {
            error = "missing a non-empty 'description' header";
            return false;
        }

        metadata.TryGetValue("ownerAgentId", out var ownerAgentId);
        var synonyms = metadata.TryGetValue("synonyms", out var rawSynonyms)
            ? ParseYamlStringList(rawSynonyms)
            : [];
        document = new SkillDocument(
            name.Trim(),
            description.Trim(),
            markdown,
            string.IsNullOrWhiteSpace(ownerAgentId) ? null : ownerAgentId.Trim(),
            synonyms);
        error = string.Empty;
        return true;
    }

    public static string Render(SkillDocument document)
    {
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine($"name: {document.Name}");
        builder.AppendLine($"description: {document.Description}");
        if (!string.IsNullOrWhiteSpace(document.OwnerAgentId))
        {
            builder.AppendLine($"ownerAgentId: {document.OwnerAgentId}");
        }

        if (document.Synonyms is { Count: > 0 })
        {
            builder.AppendLine("synonyms:");
            foreach (var synonym in document.Synonyms)
            {
                builder.AppendLine($"  - {synonym}");
            }
        }

        builder.AppendLine("---");

        var markdown = document.Markdown?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(markdown))
        {
            builder.AppendLine();
            builder.AppendLine(markdown);
        }

        return builder.ToString();
    }

    private static bool TryExtractFrontmatter(string content, out Dictionary<string, string> metadata, out string markdown, out string error)
    {
        metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        markdown = string.Empty;
        error = string.Empty;

        using var reader = new StringReader(content);
        var firstLine = reader.ReadLine();
        if (!string.Equals(firstLine?.Trim(), "---", StringComparison.Ordinal))
        {
            error = "missing YAML frontmatter start marker";
            return false;
        }

        string? line;
        var foundClosingMarker = false;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.Equals(line.Trim(), "---", StringComparison.Ordinal))
            {
                foundClosingMarker = true;
                break;
            }

            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            var trimmedLine = line.Trim();
            var separatorIndex = trimmedLine.IndexOf(':');
            if (separatorIndex <= 0)
            {
                error = $"invalid frontmatter line '{trimmedLine}'";
                return false;
            }

            var key = trimmedLine[..separatorIndex].Trim();
            var value = NormalizeYamlScalar(trimmedLine[(separatorIndex + 1)..]);

            if (string.IsNullOrEmpty(value))
            {
                var listItems = new List<string>();
                while (true)
                {
                    var nextLine = reader.ReadLine();
                    if (nextLine is null)
                    {
                        error = "missing YAML frontmatter closing marker";
                        return false;
                    }

                    if (string.Equals(nextLine.Trim(), "---", StringComparison.Ordinal))
                    {
                        foundClosingMarker = true;
                        metadata[key] = string.Join("\n", listItems);
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(nextLine) || nextLine.TrimStart().StartsWith('#'))
                    {
                        continue;
                    }

                    var item = nextLine.Trim();
                    if (!item.StartsWith("-", StringComparison.Ordinal))
                    {
                        error = $"invalid frontmatter list item '{item}'";
                        return false;
                    }

                    listItems.Add(NormalizeYamlScalar(item[1..]));
                }

                if (foundClosingMarker)
                {
                    break;
                }

                continue;
            }

            metadata[key] = value;
        }

        if (!foundClosingMarker)
        {
            error = "missing YAML frontmatter closing marker";
            return false;
        }

        markdown = reader.ReadToEnd().TrimStart('\r', '\n');
        return true;
    }

    private static string NormalizeYamlScalar(string rawValue)
    {
        var value = rawValue.Trim();
        if (value.Length >= 2)
        {
            var first = value[0];
            var last = value[^1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\''))
            {
                return value[1..^1].Trim();
            }
        }

        return value;
    }

    private static IReadOnlyList<string> ParseYamlStringList(string rawValue)
    {
        return rawValue
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();
    }
}