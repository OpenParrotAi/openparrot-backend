using System.Globalization;
using System.Net;
using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Shared.Security;

/// <summary>
/// Canonical provider endpoint and credential-origin policy shared by Settings
/// and the outbound egress service. Keeping this policy in Shared prevents the
/// admission check and the eventual network connection from drifting apart.
/// </summary>
public static class ProviderOriginPolicy
{
    public const string AllowedOriginsConfigurationKey = "OpenParrot:Security:ProviderOrigins:AllowedOrigins";
    public const string InsecureCredentialOriginsConfigurationKey = "OpenParrot:Security:ProviderOrigins:InsecureCredentialOrigins";

    public static string ResolveEffectiveBaseUrl(
        LlmProviderKind provider,
        string? configuredBaseUrl,
        IConfiguration? configuration = null)
    {
        var normalized = NormalizeNullable(configuredBaseUrl);
        if (normalized is not null)
        {
            _ = ParseAbsoluteHttpUri(normalized);
            return normalized;
        }

        var configuredDefault = NormalizeNullable(configuration?[$"OpenParrot:Llm:{provider}:BaseUrl"]);
        var value = configuredDefault ?? GetBuiltInDefaultBaseUrl(provider);

        _ = ParseAbsoluteHttpUri(value);
        return value;
    }

    public static string GetBuiltInDefaultBaseUrl(LlmProviderKind provider)
    {
        return provider switch
        {
            LlmProviderKind.OpenAI => "https://api.openai.com/v1/chat/completions",
            LlmProviderKind.Claude => "https://api.anthropic.com/v1/messages",
            LlmProviderKind.Gemini => "https://generativelanguage.googleapis.com/v1beta",
            LlmProviderKind.LMStudio => "http://localhost:1234/v1",
            LlmProviderKind.Ollama => "http://localhost:11434",
            LlmProviderKind.OpenRouter => "https://openrouter.ai/api/v1/chat/completions",
            _ => throw new ProviderOriginPolicyException($"Unsupported provider '{provider}'.")
        };
    }

    public static string GetCanonicalOrigin(string absoluteUrl)
    {
        var uri = ParseAbsoluteHttpUri(absoluteUrl);
        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ProviderOriginPolicyException("Provider BaseUrl must include a host.");
        }

        var formattedHost = IPAddress.TryParse(host, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{address}]"
            : host;
        var defaultPort = scheme == Uri.UriSchemeHttps ? 443 : 80;
        var port = uri.IsDefaultPort ? defaultPort : uri.Port;
        return port == defaultPort
            ? $"{scheme}://{formattedHost}"
            : $"{scheme}://{formattedHost}:{port.ToString(CultureInfo.InvariantCulture)}";
    }

    public static bool OriginsMatch(
        LlmProviderKind provider,
        string? leftBaseUrl,
        string? rightBaseUrl,
        IConfiguration? configuration = null)
    {
        return string.Equals(
            GetCanonicalOrigin(ResolveEffectiveBaseUrl(provider, leftBaseUrl, configuration)),
            GetCanonicalOrigin(ResolveEffectiveBaseUrl(provider, rightBaseUrl, configuration)),
            StringComparison.Ordinal);
    }

    public static IReadOnlySet<string> ReadAllowedOrigins(IConfiguration configuration)
        => ReadConfiguredOrigins(configuration, AllowedOriginsConfigurationKey, requireHttp: false);

    public static IReadOnlySet<string> ReadInsecureCredentialOrigins(IConfiguration configuration)
        => ReadConfiguredOrigins(configuration, InsecureCredentialOriginsConfigurationKey, requireHttp: true);

    private static IReadOnlySet<string> ReadConfiguredOrigins(
        IConfiguration configuration,
        string configurationKey,
        bool requireHttp)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var values = new List<string>();
        var scalar = configuration[configurationKey];
        if (!string.IsNullOrWhiteSpace(scalar))
        {
            values.AddRange(scalar.Split(
                [',', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        values.AddRange(configuration.GetSection(configurationKey)
            .GetChildren()
            .Select(child => child.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!));

        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            var uri = ParseAbsoluteHttpUri(value);
            if ((uri.AbsolutePath.Length > 1 && uri.AbsolutePath != "/")
                || !string.IsNullOrEmpty(uri.Query))
            {
                throw new ProviderOriginPolicyException(
                    $"Entries in '{configurationKey}' must be exact origins without a path or query.");
            }
            if (requireHttp && uri.Scheme != Uri.UriSchemeHttp)
            {
                throw new ProviderOriginPolicyException(
                    $"Entries in '{configurationKey}' must use HTTP because HTTPS credentials do not require an insecure-transport exception.");
            }

            result.Add(GetCanonicalOrigin(value));
        }

        return result;
    }

    public static bool IsProviderOriginApproved(
        LlmProviderKind provider,
        string? configuredBaseUrl,
        IConfiguration configuration)
    {
        var effectiveUrl = ResolveEffectiveBaseUrl(provider, configuredBaseUrl, configuration);
        var effectiveOrigin = GetCanonicalOrigin(effectiveUrl);
        var defaultOrigin = GetCanonicalOrigin(GetBuiltInDefaultBaseUrl(provider));
        return string.Equals(effectiveOrigin, defaultOrigin, StringComparison.Ordinal)
            || ReadAllowedOrigins(configuration).Contains(effectiveOrigin);
    }

    public static void EnsureCredentialTransport(
        LlmProviderKind provider,
        string? configuredBaseUrl,
        bool hasCredential,
        IConfiguration? configuration = null)
    {
        var uri = ParseAbsoluteHttpUri(ResolveEffectiveBaseUrl(provider, configuredBaseUrl, configuration));
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return;
        }

        if (SupportsOptionalCredentials(provider) && !hasCredential)
        {
            return;
        }

        if (SupportsOptionalCredentials(provider)
            && hasCredential
            && configuration is not null)
        {
            var origin = GetCanonicalOrigin(uri.ToString());
            if (ReadAllowedOrigins(configuration).Contains(origin)
                && ReadInsecureCredentialOrigins(configuration).Contains(origin))
            {
                return;
            }
        }

        throw new ProviderOriginPolicyException(
            hasCredential
                ? $"Provider API keys require HTTPS unless an Ollama or LM Studio HTTP origin is listed in both '{AllowedOriginsConfigurationKey}' and '{InsecureCredentialOriginsConfigurationKey}'."
                : "HTTP provider endpoints are supported only for keyless Ollama or LM Studio.");
    }

    public static bool SupportsOptionalCredentials(LlmProviderKind provider) =>
        provider is LlmProviderKind.Ollama or LlmProviderKind.LMStudio;

    public static Uri ParseAbsoluteHttpUri(string absoluteUrl)
    {
        if (string.IsNullOrWhiteSpace(absoluteUrl)
            || !Uri.TryCreate(absoluteUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ProviderOriginPolicyException(
                "Provider BaseUrl must be an absolute HTTP(S) URL without embedded credentials or a fragment.");
        }

        return uri;
    }

    private static string? NormalizeNullable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class ProviderOriginPolicyException(string message) : ArgumentException(message);

/// <summary>
/// Deny-list for destinations that public-web and non-exempt provider traffic
/// must never reach. IPv4-mapped IPv6 addresses are normalized before testing.
/// </summary>
public static class OutboundAddressPolicy
{
    // IANA currently allocates ordinary globally routable IPv6 unicast from
    // 2000::/3. Treat every other IPv6 space as special-use unless an exact
    // provider-origin exemption was granted by the operator.
    private static readonly CidrRange GlobalIpv6Unicast = CidrRange.Parse("2000::/3");

    private static readonly CidrRange[] DeniedRanges =
    [
        CidrRange.Parse("0.0.0.0/8"),
        CidrRange.Parse("10.0.0.0/8"),
        CidrRange.Parse("100.64.0.0/10"),
        CidrRange.Parse("127.0.0.0/8"),
        CidrRange.Parse("169.254.0.0/16"),
        CidrRange.Parse("172.16.0.0/12"),
        CidrRange.Parse("192.0.0.0/24"),
        CidrRange.Parse("192.0.2.0/24"),
        CidrRange.Parse("192.88.99.0/24"),
        CidrRange.Parse("192.168.0.0/16"),
        CidrRange.Parse("198.18.0.0/15"),
        CidrRange.Parse("198.51.100.0/24"),
        CidrRange.Parse("203.0.113.0/24"),
        CidrRange.Parse("224.0.0.0/4"),
        CidrRange.Parse("240.0.0.0/4"),
        CidrRange.Parse("::/128"),
        CidrRange.Parse("::1/128"),
        CidrRange.Parse("::/96"),
        CidrRange.Parse("64:ff9b::/96"),
        CidrRange.Parse("64:ff9b:1::/48"),
        CidrRange.Parse("100::/64"),
        CidrRange.Parse("2001::/23"),
        CidrRange.Parse("2001:db8::/32"),
        CidrRange.Parse("2002::/16"),
        CidrRange.Parse("3fff::/20"),
        CidrRange.Parse("5f00::/16"),
        CidrRange.Parse("fc00::/7"),
        CidrRange.Parse("fec0::/10"),
        CidrRange.Parse("fe80::/10"),
        CidrRange.Parse("ff00::/8")
    ];

    public static bool IsDenied(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return DeniedRanges.Any(range => range.Contains(normalized))
            || normalized.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                && !GlobalIpv6Unicast.Contains(normalized);
    }

    public static void EnsureAllAllowed(IEnumerable<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        var materialized = addresses.ToArray();
        if (materialized.Length == 0 || materialized.Any(IsDenied))
        {
            throw new ProviderOriginPolicyException("The outbound destination resolved to a prohibited network address.");
        }
    }

    private sealed record CidrRange(byte[] Network, int PrefixLength)
    {
        public static CidrRange Parse(string value)
        {
            var parts = value.Split('/', 2);
            var address = IPAddress.Parse(parts[0]);
            return new CidrRange(address.GetAddressBytes(), int.Parse(parts[1], CultureInfo.InvariantCulture));
        }

        public bool Contains(IPAddress candidate)
        {
            var bytes = candidate.GetAddressBytes();
            if (bytes.Length != Network.Length)
            {
                return false;
            }

            var fullBytes = PrefixLength / 8;
            var remainingBits = PrefixLength % 8;
            for (var index = 0; index < fullBytes; index++)
            {
                if (bytes[index] != Network[index])
                {
                    return false;
                }
            }

            if (remainingBits == 0)
            {
                return true;
            }

            var mask = (byte)(0xff << (8 - remainingBits));
            return (bytes[fullBytes] & mask) == (Network[fullBytes] & mask);
        }
    }
}
