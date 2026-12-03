using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace OpenParrot.Session.Data;

/// <summary>
/// Enables <c>dotnet ef migrations</c> / <c>database update</c> without booting the full web
/// host. Reads the service-specific connection string from the OpenParrot config environment variable.
/// </summary>
public sealed class SessionDbContextDesignTimeFactory : IDesignTimeDbContextFactory<SessionDbContext>
{
    public SessionDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("OpenParrot__SessionConnectionString")
            ?? throw new InvalidOperationException("OpenParrot__SessionConnectionString must be configured for design-time operations.");

        var options = new DbContextOptionsBuilder<SessionDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new SessionDbContext(options);
    }
}
