using Npgsql;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class PostgresAuthorityIsolationTests(PostgresFixture postgres)
{
    [Fact]
    public async Task ApplicationRoles_OwnOnlyTheirDatabase_AndCannotCrossConnect()
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var authorities = new[] { "route", "session", "settings", "identity" }
            .Select(service => new Authority(
                $"op10_{service}_{suffix}",
                $"op10_{service}_db_{suffix}",
                $"op10-{service}-{suffix}-password"))
            .ToArray();

        try
        {
            await using (var admin = new NpgsqlConnection(postgres.AdminConnectionString))
            {
                await admin.OpenAsync();
                foreach (var authority in authorities)
                {
                    await ExecuteAsync(admin,
                        $"CREATE ROLE \"{authority.Role}\" LOGIN PASSWORD '{authority.Password}' " +
                        "NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;");
                    await ExecuteAsync(admin,
                        $"CREATE DATABASE \"{authority.Database}\" OWNER \"{authority.Role}\";");
                    await ExecuteAsync(admin,
                        $"REVOKE ALL ON DATABASE \"{authority.Database}\" FROM PUBLIC;");
                    await ExecuteAsync(admin,
                        $"GRANT CONNECT, TEMPORARY ON DATABASE \"{authority.Database}\" TO \"{authority.Role}\";");
                }

                foreach (var authority in authorities)
                {
                    await using var command = admin.CreateCommand();
                    command.CommandText = """
                        SELECT rolsuper, rolcreatedb, rolcreaterole, rolinherit, rolreplication
                        FROM pg_roles
                        WHERE rolname = @role;
                        """;
                    command.Parameters.AddWithValue("role", authority.Role);
                    await using var reader = await command.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.False(reader.GetBoolean(0));
                    Assert.False(reader.GetBoolean(1));
                    Assert.False(reader.GetBoolean(2));
                    Assert.False(reader.GetBoolean(3));
                    Assert.False(reader.GetBoolean(4));
                }
            }

            foreach (var authority in authorities)
            {
                await using var ownConnection = new NpgsqlConnection(ConnectionString(authority));
                await ownConnection.OpenAsync();
                await ExecuteAsync(ownConnection,
                    "CREATE TABLE authority_probe (id integer PRIMARY KEY); INSERT INTO authority_probe VALUES (1);");

                foreach (var other in authorities.Where(candidate => candidate != authority))
                {
                    var crossDatabase = new NpgsqlConnectionStringBuilder(ConnectionString(authority))
                    {
                        Database = other.Database,
                        Pooling = false
                    }.ConnectionString;
                    await using var deniedConnection = new NpgsqlConnection(crossDatabase);
                    var exception = await Assert.ThrowsAsync<PostgresException>(() => deniedConnection.OpenAsync());
                    Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, exception.SqlState);
                }
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
            await admin.OpenAsync();
            foreach (var authority in authorities)
            {
                await ExecuteAsync(admin, $"DROP DATABASE IF EXISTS \"{authority.Database}\" WITH (FORCE);");
            }

            foreach (var authority in authorities)
            {
                await ExecuteAsync(admin, $"DROP ROLE IF EXISTS \"{authority.Role}\";");
            }
        }
    }

    private string ConnectionString(Authority authority) =>
        new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
        {
            Database = authority.Database,
            Username = authority.Role,
            Password = authority.Password,
            MaxPoolSize = 2,
            ConnectionIdleLifetime = 1,
            ConnectionPruningInterval = 1
        }.ConnectionString;

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Authority(string Role, string Database, string Password);
}
