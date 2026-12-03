using System.Text.Json;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Attachments;

public static class AttachmentReferenceCodec
{
    public static IReadOnlyList<string> ExtractStorageKeys(string? attachmentsJson, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(attachmentsJson))
        {
            return [];
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var keys = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(attachmentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            foreach (var attachment in document.RootElement.EnumerateArray())
            {
                if (!attachment.TryGetProperty("storagePath", out var pathElement)
                    || pathElement.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(pathElement.GetString()))
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(pathElement.GetString()!);
                if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    continue;
                }

                keys.Add(Path.GetRelativePath(root, fullPath).Replace(Path.DirectorySeparatorChar, '/'));
            }
        }
        catch (JsonException)
        {
        }

        return keys;
    }

    public static AttachmentReferencePage Page(IEnumerable<string> storageKeys, string? cursor, int? limit)
    {
        var offset = int.TryParse(cursor, out var parsed) && parsed >= 0 ? parsed : 0;
        var pageSize = Math.Clamp(limit ?? 1000, 1, 1000);
        var ordered = storageKeys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        var page = ordered.Skip(offset).Take(pageSize).ToArray();
        var next = offset + page.Length < ordered.Length ? (offset + page.Length).ToString() : null;
        return new AttachmentReferencePage(page, next);
    }
}
