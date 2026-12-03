using Microsoft.Extensions.Configuration;
using Npgsql;

namespace OpenParrot.Shared.Data;

/// <summary>
/// Normalizes the per-service PostgreSQL connection string and applies OpenParrot-wide
/// defaults such as the command timeout.
/// </summary>
public static class OpenParrotPostgresConnection
{
    public const int SupportedServerMajorVersion = 18;

    public static string PrepareConnectionString(string connectionString, IConfiguration config)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);

        var commandTimeout = ResolveCommandTimeoutSeconds(config);
        if (commandTimeout > 0)
        {
            builder.CommandTimeout = commandTimeout;
        }

        return builder.ConnectionString;
    }

    public static async Task ValidateServerVersionAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT current_setting('server_version_num')";
        var raw = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        if (!int.TryParse(raw, out var versionNumber))
        {
            throw new InvalidOperationException("PostgreSQL did not return a valid server_version_num value.");
        }

        RequireSupportedMajor(versionNumber / 10_000);
    }

    public static void RequireSupportedMajor(int major)
    {
        if (major != SupportedServerMajorVersion)
        {
            throw new InvalidOperationException(
                $"OpenParrot 2.1 requires PostgreSQL {SupportedServerMajorVersion}; the configured server reports major version {major}.");
        }
    }

    private static int ResolveCommandTimeoutSeconds(IConfiguration config)
    {
        var configured = config["OpenParrot:Postgres:CommandTimeoutSeconds"];

        return int.TryParse(configured, out var seconds)
            ? Math.Clamp(seconds, 1, 300)
            : 30;
    }
}
