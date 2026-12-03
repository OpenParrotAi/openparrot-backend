using System.Reflection;
namespace OpenParrot.Connect.Services;

internal static class ClientCompatibility
{
    public const int SchemaVersion = 1;
    public const string AppVersionHeader = "X-OpenParrot-App-Version";
    public const string ApiContractsHeader = "X-OpenParrot-Api-Contracts";

    public static int ApiContract => int.Parse(AssemblyMetadata("OpenParrotApiContract"));
    public static string MinimumAppVersion => AssemblyMetadata("OpenParrotMinimumAppVersion");

    public static string BackendVersion
    {
        get
        {
            var informational = typeof(ClientCompatibility).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var candidate = informational?.Split('+', 2)[0]
                ?? typeof(ClientCompatibility).Assembly.GetName().Version?.ToString(3)
                ?? "0.0.0";
            return TryParseSemVer(candidate, out _) ? candidate : "0.0.0";
        }
    }

    private static string AssemblyMetadata(string key) =>
        typeof(ClientCompatibility).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == key).Value
        ?? throw new InvalidOperationException($"Missing assembly metadata: {key}");

    public static ClientCompatibilityDecision Evaluate(string? appVersion, string? apiContracts)
    {
        var hasVersion = !string.IsNullOrWhiteSpace(appVersion);
        var hasContracts = !string.IsNullOrWhiteSpace(apiContracts);
        if (!hasVersion && !hasContracts)
        {
            return ClientCompatibilityDecision.Legacy;
        }

        if (!hasVersion || !hasContracts || !TryParseSemVer(appVersion!, out var parsedVersion))
        {
            return ClientCompatibilityDecision.Invalid;
        }

        var contracts = apiContracts!.Split(',', StringSplitOptions.TrimEntries);
        if (contracts.Length == 0 || contracts.Any(value => !int.TryParse(value, out var parsed) || parsed <= 0))
        {
            return ClientCompatibilityDecision.Invalid;
        }

        if (!contracts.Any(value => int.Parse(value) == ApiContract))
        {
            return ClientCompatibilityDecision.Incompatible(
                $"This backend requires API contract {ApiContract}, which the app does not support.");
        }

        _ = TryParseSemVer(MinimumAppVersion, out var minimumVersion);
        if (Compare(parsedVersion, minimumVersion) < 0)
        {
            return ClientCompatibilityDecision.Incompatible(
                $"This backend requires OpenParrotAI app {MinimumAppVersion} or newer.");
        }

        return ClientCompatibilityDecision.Compatible;
    }

    private static bool TryParseSemVer(string value, out SemanticVersion version)
    {
        version = default;
        var buildParts = value.Split('+');
        if (buildParts.Length > 2
            || buildParts.Length == 2 && !ValidIdentifiers(buildParts[1], allowLeadingZeroes: true))
        {
            return false;
        }

        var versionParts = buildParts[0].Split('-', 2);
        var core = versionParts[0].Split('.');
        if (core.Length != 3
            || !TryParseNumber(core[0], out var major)
            || !TryParseNumber(core[1], out var minor)
            || !TryParseNumber(core[2], out var patch))
        {
            return false;
        }

        var prerelease = Array.Empty<PrereleaseIdentifier>();
        if (versionParts.Length == 2)
        {
            if (!ValidIdentifiers(versionParts[1], allowLeadingZeroes: false)) return false;
            prerelease = versionParts[1].Split('.').Select(ParseIdentifier).ToArray();
        }

        version = new SemanticVersion(major, minor, patch, prerelease);
        return true;
    }

    private static bool ValidIdentifiers(string value, bool allowLeadingZeroes) =>
        value.Split('.').All(identifier => identifier.Length > 0
            && identifier.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')
            && (allowLeadingZeroes
                || !identifier.All(char.IsAsciiDigit)
                || identifier.Length == 1
                || identifier[0] != '0'));

    private static bool TryParseNumber(string value, out ulong number)
    {
        if (value.Length == 0 || value.Length > 1 && value[0] == '0')
        {
            number = 0;
            return false;
        }
        return ulong.TryParse(value, out number);
    }

    private static PrereleaseIdentifier ParseIdentifier(string value) =>
        ulong.TryParse(value, out var number)
            ? new PrereleaseIdentifier(number, null)
            : new PrereleaseIdentifier(null, value);

    private static int Compare(SemanticVersion left, SemanticVersion right)
    {
        var core = left.Major.CompareTo(right.Major);
        if (core == 0) core = left.Minor.CompareTo(right.Minor);
        if (core == 0) core = left.Patch.CompareTo(right.Patch);
        if (core != 0) return core;
        if (left.Prerelease.Length == 0 && right.Prerelease.Length == 0) return 0;
        if (left.Prerelease.Length == 0) return 1;
        if (right.Prerelease.Length == 0) return -1;
        for (var index = 0; index < Math.Min(left.Prerelease.Length, right.Prerelease.Length); index++)
        {
            var comparison = Compare(left.Prerelease[index], right.Prerelease[index]);
            if (comparison != 0) return comparison;
        }
        return left.Prerelease.Length.CompareTo(right.Prerelease.Length);
    }

    private static int Compare(PrereleaseIdentifier left, PrereleaseIdentifier right)
    {
        if (left.Number.HasValue && right.Number.HasValue)
            return left.Number.Value.CompareTo(right.Number.Value);
        if (left.Number.HasValue) return -1;
        if (right.Number.HasValue) return 1;
        return string.Compare(left.Text, right.Text, StringComparison.Ordinal);
    }

    private readonly record struct SemanticVersion(
        ulong Major,
        ulong Minor,
        ulong Patch,
        PrereleaseIdentifier[] Prerelease);

    private readonly record struct PrereleaseIdentifier(ulong? Number, string? Text);
}

internal readonly record struct ClientCompatibilityDecision(string State, string? Message)
{
    public static ClientCompatibilityDecision Legacy => new("legacy", null);
    public static ClientCompatibilityDecision Invalid => new("invalid", null);
    public static ClientCompatibilityDecision Compatible => new("compatible", null);
    public static ClientCompatibilityDecision Incompatible(string message) => new("incompatible", message);
}
