using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace OpenParrot.Shared.Configuration;

/// <summary>
/// Loads the optional read-only P2 policy document before re-applying environment
/// variables, then provides strict readers for security and capacity policy.
/// Production callers use <see cref="RequiredInt32"/>/<see cref="RequiredInt64"/>
/// so missing values fail startup instead of silently falling back to source constants.
/// </summary>
public static class OpenParrotPolicyConfiguration
{
    public const string PolicyPathEnvironmentVariable = "OPENPARROT_POLICY_CONFIG_PATH";

    public static void AddPolicyFile(IConfigurationManager configuration)
    {
        var path = Environment.GetEnvironmentVariable(PolicyPathEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var fullPath = Path.GetFullPath(path.Trim());
        configuration.AddJsonFile(fullPath, optional: false, reloadOnChange: false);
        // WebApplication.CreateBuilder has already added the environment provider.
        // Re-add it so environment variables override the mounted JSON policy.
        configuration.AddEnvironmentVariables();
    }

    public static int Int32(
        IConfiguration configuration,
        IHostEnvironment environment,
        string key,
        int developmentValue,
        int minimum = 1,
        int maximum = int.MaxValue)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (environment.IsProduction())
            {
                throw Missing(key);
            }
            return Validate(key, developmentValue, minimum, maximum);
        }

        if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"{key} must be an integer.");
        }
        return Validate(key, value, minimum, maximum);
    }

    public static int RequiredInt32(
        IConfiguration configuration,
        string key,
        int minimum = 1,
        int maximum = int.MaxValue)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw Missing(key);
        }
        if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"{key} must be an integer.");
        }
        return Validate(key, value, minimum, maximum);
    }

    public static long RequiredInt64(
        IConfiguration configuration,
        string key,
        long minimum = 1,
        long maximum = long.MaxValue)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw Missing(key);
        }
        if (!long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"{key} must be an integer.");
        }
        return Validate(key, value, minimum, maximum);
    }

    public static long Int64(
        IConfiguration configuration,
        IHostEnvironment environment,
        string key,
        long developmentValue,
        long minimum = 1,
        long maximum = long.MaxValue)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (environment.IsProduction())
            {
                throw Missing(key);
            }
            return Validate(key, developmentValue, minimum, maximum);
        }

        if (!long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"{key} must be an integer.");
        }
        return Validate(key, value, minimum, maximum);
    }

    public static void RequireLessThanOrEqual(string lowerKey, long lower, string upperKey, long upper)
    {
        if (lower > upper)
        {
            throw new InvalidOperationException($"{lowerKey} must not exceed {upperKey}.");
        }
    }

    public static void RequireStrictlyIncreasing(params (string Key, long Value)[] values)
    {
        for (var index = 1; index < values.Length; index++)
        {
            if (values[index - 1].Value >= values[index].Value)
            {
                throw new InvalidOperationException($"{values[index - 1].Key} must be less than {values[index].Key}.");
            }
        }
    }

    public static void LogFingerprint(ILogger logger, string policyName, IEnumerable<KeyValuePair<string, object>> values)
    {
        var canonical = string.Join('\n', values
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture)}"));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        logger.LogInformation("Loaded {PolicyName} policy configuration. Fingerprint: {PolicyFingerprint}.", policyName, fingerprint);
    }

    public static void LogEffectivePolicy(IHost host)
    {
        var configuration = host.Services.GetRequiredService<IConfiguration>();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OpenParrot.Policy");
        var prefixes = new[]
        {
            "OpenParrot:Identity:AccessTokenSecurity:",
            "OpenParrot:Identity:RefreshToken:",
            "OpenParrot:Identity:AuthRateLimits:",
            "OpenParrot:Identity:Erasure:",
            "OpenParrot:Identity:PersonalVaultProvisioning:",
            "OpenParrot:Session:QueryLimits:",
            "OpenParrot:Session:UsageValidation:",
            "OpenParrot:Retention:",
            "OpenParrot:Audit:Outbox:",
            "OpenParrot:Limits:",
            "OpenParrot:Backup:"
        };
        var values = configuration.AsEnumerable()
            .Where(pair => pair.Value is not null && prefixes.Any(prefix => pair.Key.StartsWith(prefix, StringComparison.Ordinal)))
            .Select(pair => new KeyValuePair<string, object>(pair.Key, pair.Value!))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        if (values.Length == 0) return;
        LogFingerprint(logger, "P2", values);
        logger.LogInformation(
            "Effective non-secret P2 policy: {EffectivePolicySummary}",
            string.Join(", ", values.Select(pair => $"{pair.Key}={pair.Value}")));
    }

    private static int Validate(string key, int value, int minimum, int maximum)
    {
        if (value < minimum || value > maximum)
        {
            throw new InvalidOperationException($"{key} must be between {minimum} and {maximum}.");
        }
        return value;
    }

    private static long Validate(string key, long value, long minimum, long maximum)
    {
        if (value < minimum || value > maximum)
        {
            throw new InvalidOperationException($"{key} must be between {minimum} and {maximum}.");
        }
        return value;
    }

    private static InvalidOperationException Missing(string key) =>
        new($"{key} must be explicitly configured in Production through {PolicyPathEnvironmentVariable} or an OPENPARROT__ environment variable.");
}
