using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenParrot.Shared.Contracts;

public static partial class ProjectText
{
    public const int RetrievalCharacters = 12000;
    public const int SectionCharacters = 2000;
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    public static string ConnectionVersion(string url, DateTimeOffset? updatedAt) => Hash(url + "\n" + updatedAt?.ToString("O"));
    public static string Path(string path)
    {
        var value = (path ?? throw new ArgumentException("A vault path is required.")).Trim().Replace('\\', '/');
        if (value.Length is 0 or > 1024 || value.StartsWith('/') || value.Contains(':') || value.Any(char.IsControl)
            || value.Split('/').Any(x => x is "" or "." or ".." || x.StartsWith('.')))
            throw new ArgumentException("A visible vault-relative file path is required.");
        return value;
    }
    public static bool Belongs(string path, string folder, IEnumerable<string> links) =>
        path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal) || links.Contains(path, StringComparer.Ordinal);
    public static IReadOnlyList<ProjectSection> Sections(string path, string text)
    {
        var version = Hash(text);
        var result = new List<ProjectSection>();
        for (var start = 0; start < text.Length;)
        {
            var end = Math.Min(start + SectionCharacters, text.Length);
            if (end < text.Length)
            {
                var boundary = text.LastIndexOf('\n', end - 1, end - start);
                if (boundary > start + SectionCharacters / 2) end = boundary + 1;
                if (char.IsHighSurrogate(text[end - 1])) end--;
            }
            var content = text[start..end];
            result.Add(new(path, version, start, content, "vault://personal/" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString))));
            if (end == text.Length) break;
            start = Math.Max(start + 1, end - 200);
            if (char.IsLowSurrogate(text[start])) start++;
        }
        return result;
    }
    public static double LexicalScore(string query, string path, string text)
    {
        var words = Words().Matches(query.ToLowerInvariant()).Select(x => x.Value).Distinct().Take(24).ToArray();
        return words.Sum(word => (path.Contains(word, StringComparison.OrdinalIgnoreCase) ? 3d : 0d)
            + (text.Contains(word, StringComparison.OrdinalIgnoreCase) ? 1d : 0d));
    }
    public static double Cosine(float[] left, float[] right)
    {
        if (left.Length == 0 || left.Length != right.Length) return 0;
        double dot = 0, a = 0, b = 0;
        for (var i = 0; i < left.Length; i++) { dot += (double)left[i] * right[i]; a += (double)left[i] * left[i]; b += (double)right[i] * right[i]; }
        return a == 0 || b == 0 ? 0 : dot / Math.Sqrt(a * b);
    }
    [GeneratedRegex(@"[\p{L}\p{N}_-]{2,}")]
    private static partial Regex Words();
}
