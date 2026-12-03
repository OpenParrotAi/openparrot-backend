using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileSystemGlobbing;
using OpenParrot.Shared.Filesystem;

namespace OpenParrot.Shared.Tools.Search;

public sealed class FileSearchService
{
    private const long DefaultMaxFileBytes = 2L * 1024 * 1024;
    private const long HardCapMaxFileBytes = 16L * 1024 * 1024;
    private const int MaxReportedLineLength = 2000;

    public static readonly string[] BuiltInSkipDirectories =
    [
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        ".idea",
        "dist",
        "build",
        ".next",
        ".venv",
        "target"
    ];

    private readonly IConfiguration _config;

    public FileSearchService(IConfiguration config)
    {
        _config = config;
    }

    public GlobSearchResult Glob(
        IRootedFileSystemSession filesystem,
        string? requestedPath,
        Func<string, bool> isDenied,
        string pattern,
        bool includeDirectories,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var scope = filesystem.NormalizeRelativePath(requestedPath ?? string.Empty, allowRoot: true);
        var rootEntry = filesystem.GetEntry(scope, allowRoot: true);
        var matcher = CreateMatcher(pattern, "pattern");
        var skipDirectories = LoadSkipDirectories();
        var candidates = (rootEntry.Kind == RootedEntryKind.File
            ? [rootEntry]
            : filesystem.Enumerate(scope, recursive: true)).ToArray();
        var matchingFiles = candidates
            .Where(entry => entry.Kind == RootedEntryKind.File)
            .Select(entry => scope.Length == 0 ? entry.RelativePath : entry.RelativePath[(scope.Length + 1)..])
            .Where(relative => matcher.Match(relative).HasMatches)
            .ToArray();
        var results = new List<GlobSearchItem>();
        var truncated = false;

        foreach (var entry in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Kind == RootedEntryKind.Directory && !includeDirectories) continue;
            var relativeToScope = scope.Length == 0
                ? entry.RelativePath
                : entry.RelativePath.Length == scope.Length ? Path.GetFileName(entry.RelativePath) : entry.RelativePath[(scope.Length + 1)..];
            var matched = matcher.Match(relativeToScope).HasMatches
                || entry.Kind == RootedEntryKind.Directory
                    && matchingFiles.Any(path => path.StartsWith(relativeToScope.TrimEnd('/') + '/', StringComparison.Ordinal));
            if (!matched) continue;
            if (HasSkippedSegment(entry.RelativePath, skipDirectories) || isDenied(entry.RelativePath)) continue;
            results.Add(new GlobSearchItem(entry.RelativePath, entry.Kind == RootedEntryKind.Directory ? "directory" : "file"));
            if (results.Count < maxResults) continue;
            truncated = true;
            break;
        }

        return new GlobSearchResult(results, truncated);
    }

    public async Task<GrepSearchResult> GrepAsync(
        IRootedFileSystemSession filesystem,
        string? requestedPath,
        Func<string, bool> isDenied,
        string pattern,
        string includePattern,
        bool caseSensitive,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var scope = filesystem.NormalizeRelativePath(requestedPath ?? string.Empty, allowRoot: true);
        var rootEntry = filesystem.GetEntry(scope, allowRoot: true);
        var include = CreateMatcher(includePattern, "includePattern");
        var regex = CreateRegex(pattern, caseSensitive);
        var skipDirectories = LoadSkipDirectories();
        var maxFileBytes = Math.Min(ReadPositiveLong("OpenParrot:Tools:Search:MaxFileBytes", DefaultMaxFileBytes), HardCapMaxFileBytes);
        var candidates = rootEntry.Kind == RootedEntryKind.File
            ? [rootEntry]
            : filesystem.Enumerate(scope, recursive: true).Where(entry => entry.Kind == RootedEntryKind.File).ToArray();
        var matches = new List<GrepSearchMatch>();
        long scanned = 0, skippedTooLarge = 0, skippedBinary = 0, skippedDenied = 0, skippedExcluded = 0, skippedUnreadable = 0;
        var truncated = false;

        foreach (var entry in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativeToScope = scope.Length == 0
                ? entry.RelativePath
                : entry.RelativePath.Length == scope.Length ? Path.GetFileName(entry.RelativePath) : entry.RelativePath[(scope.Length + 1)..];
            if (!include.Match(relativeToScope).HasMatches || HasSkippedSegment(entry.RelativePath, skipDirectories)) { skippedExcluded++; continue; }
            if (isDenied(entry.RelativePath)) { skippedDenied++; continue; }
            if ((entry.Length ?? 0) > maxFileBytes) { skippedTooLarge++; continue; }

            string text;
            try { text = await filesystem.ReadAllTextAsync(entry.RelativePath, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or DecoderFallbackException) { skippedUnreadable++; continue; }
            if (text.IndexOf('\0') >= 0) { skippedBinary++; continue; }
            scanned++;
            var lines = text.Split('\n');
            for (var index = 0; index < lines.Length; index++)
            {
                Match match;
                try { match = regex.Match(lines[index]); }
                catch (RegexMatchTimeoutException) { continue; }
                if (!match.Success || match.Length == 0) continue;
                matches.Add(new GrepSearchMatch(entry.RelativePath, index + 1, match.Index + 1, Truncate(lines[index].TrimEnd('\r'), MaxReportedLineLength)));
                if (matches.Count < maxResults) continue;
                truncated = true;
                break;
            }
            if (truncated) break;
        }

        return new GrepSearchResult(matches, truncated, scanned, skippedBinary, skippedTooLarge, 0, skippedDenied, skippedExcluded, skippedUnreadable, maxFileBytes);
    }

    public HashSet<string> LoadSkipDirectories()
    {
        var section = _config.GetSection("OpenParrot:Tools:Search:SkipDirectories");
        var asArray = section.Get<string[]>();
        if (asArray is { Length: > 0 })
        {
            if (asArray.Length == 1 && (asArray[0].Contains(',') || asArray[0].Contains(';')))
            {
                return new HashSet<string>(
                    asArray[0].Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    StringComparer.OrdinalIgnoreCase);
            }
            return new HashSet<string>(asArray, StringComparer.OrdinalIgnoreCase);
        }

        var raw = section.Value;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            return new HashSet<string>(
                raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
        }

        return new HashSet<string>(BuiltInSkipDirectories, StringComparer.OrdinalIgnoreCase);
    }

    public static bool HasSkippedSegment(string relativePath, HashSet<string> skipDirectories)
    {
        foreach (var segment in relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (skipDirectories.Contains(segment))
            {
                return true;
            }
        }
        return false;
    }

    private static Matcher CreateMatcher(string pattern, string argumentName)
    {
        try
        {
            var matcher = new Matcher();
            matcher.AddInclude(pattern);
            return matcher;
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                $"The '{argumentName}' argument is not a valid glob: {ex.Message}", ex);
        }
    }

    private static Regex CreateRegex(string pattern, bool caseSensitive)
    {
        try
        {
            var options = RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
            if (!caseSensitive)
            {
                options |= RegexOptions.IgnoreCase;
            }
            return new Regex(pattern, options, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                $"The 'pattern' argument is not a valid regular expression: {ex.Message}", ex);
        }
    }

    private long ReadPositiveLong(string key, long fallback)
    {
        var raw = _config[key];
        return long.TryParse(raw, out var parsed) && parsed > 0 ? parsed : fallback;
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : string.Concat(value.AsSpan(0, maxLength), "...");
    }
}

public sealed record GlobSearchItem(string Path, string Type);

public sealed record GlobSearchResult(IReadOnlyList<GlobSearchItem> Results, bool Truncated);

public sealed record GrepSearchMatch(string Path, int Line, int Column, string Text);

public sealed record GrepSearchResult(
    IReadOnlyList<GrepSearchMatch> Matches,
    bool Truncated,
    long ScannedFiles,
    long SkippedBinary,
    long SkippedTooLarge,
    long SkippedSymlinks,
    long SkippedDenied,
    long SkippedExcluded,
    long SkippedUnreadable,
    long MaxFileBytes);
