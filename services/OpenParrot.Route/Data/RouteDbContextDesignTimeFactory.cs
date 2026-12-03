using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace OpenParrot.Route.Data;

/// <summary>
/// Enables <c>dotnet ef migrations</c> / <c>database update</c> without booting the full web
/// host. Reads the service-specific connection string from the OpenParrot config environment variable.
/// </summary>
public sealed class RouteDbContextDesignTimeFactory : IDesignTimeDbContextFactory<RouteDbContext>
{
    public RouteDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("OpenParrot__RouteConnectionString")
            ?? throw new InvalidOperationException("OpenParrot__RouteConnectionString must be configured for design-time operations.");

        var options = new DbContextOptionsBuilder<RouteDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new RouteDbContext(options);
    }
}
