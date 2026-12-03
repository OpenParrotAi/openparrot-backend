using Microsoft.Extensions.Configuration;
using Npgsql;
using OpenParrot.Shared.Data;
using Xunit;

namespace OpenParrot.Tests;

public sealed class OpenParrotPostgresConnectionTests
{
    [Fact]
    public void PrepareConnectionString_AppliesConfiguredCommandTimeout()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Postgres:CommandTimeoutSeconds"] = "45"
            })
            .Build();

        var connectionString = OpenParrotPostgresConnection.PrepareConnectionString(
            "Host=localhost;Port=5432;Database=openparrot_identity;Username=openparrot;Password=pw",
            config);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.Equal(45, builder.CommandTimeout);
        Assert.Equal("openparrot_identity", builder.Database);
    }

    [Fact]
    public void RequireSupportedMajor_Accepts18AndRejects17WithActionableSanitizedMessage()
    {
        OpenParrotPostgresConnection.RequireSupportedMajor(18);
        var exception = Assert.Throws<InvalidOperationException>(() =>
            OpenParrotPostgresConnection.RequireSupportedMajor(17));
        Assert.Contains("requires PostgreSQL 18", exception.Message, StringComparison.Ordinal);
        Assert.Contains("reports major version 17", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Host=", exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
