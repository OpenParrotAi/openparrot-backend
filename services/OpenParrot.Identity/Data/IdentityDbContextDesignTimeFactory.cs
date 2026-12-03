using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace OpenParrot.Identity.Data;

/// <summary>
/// Enables <c>dotnet ef migrations</c> / <c>database update</c> without booting the full web
/// host. Reads the service-specific connection string from the OpenParrot config environment variable.
/// The connection is not opened for <c>migrations add</c>.
/// </summary>
public sealed class IdentityDbContextDesignTimeFactory : IDesignTimeDbContextFactory<IdentityDbContext>
{
    public IdentityDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("OpenParrot__IdentityConnectionString")
            ?? throw new InvalidOperationException("OpenParrot__IdentityConnectionString must be configured for design-time operations.");

        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new IdentityDbContext(options);
    }
}
