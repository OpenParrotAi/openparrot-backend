using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace OpenParrot.Tests;

/// <summary>
/// Shared PostgreSQL test container (Testcontainers), started once per test collection. Each test
/// creates an isolated database via <see cref="CreateDatabaseConnectionStringAsync"/> and applies
/// the real EF Core migrations into it.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18")
        .WithDatabase("openparrot_test")
        .WithUsername("openparrot")
        .WithPassword("openparrot")
        .Build();

    public string AdminConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync() => await _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();

    /// <summary>Creates a fresh, uniquely-named database and returns an Npgsql connection string to it.</summary>
    public async Task<string> CreateDatabaseConnectionStringAsync(string label)
    {
        var databaseName = $"op_{label}_{Guid.NewGuid():N}".ToLowerInvariant();

        await using (var connection = new NpgsqlConnection(AdminConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE DATABASE \"{databaseName}\";";
            await command.ExecuteNonQueryAsync();
        }

        // Each test uses a uniquely-named database, i.e. a distinct connection string and therefore a
        // distinct Npgsql connection pool, all against the single shared container. Left at defaults the
        // idle connections from finished tests linger (300s idle-lifetime) and exhaust PostgreSQL's
        // default max_connections (100) -> "53300: sorry, too many clients already".
        //
        // Pooling stays ENABLED: production connection strings pool, and some service startup paths
        // (e.g. SettingsStore.MigrateLegacyEmailBindingsAsync) reopen db.Database.GetDbConnection() after
        // EF closes it -- which requires a pooled (not disposed) connection. Instead we cap each pool small
        // and prune idle connections aggressively so accumulation across sequential tests stays well under
        // the server limit.
        return new NpgsqlConnectionStringBuilder(AdminConnectionString)
        {
            Database = databaseName,
            MaxPoolSize = 10,
            ConnectionIdleLifetime = 2,
            ConnectionPruningInterval = 1
        }.ConnectionString;
    }
}

[CollectionDefinition("postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;
