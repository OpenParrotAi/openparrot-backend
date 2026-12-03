using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace OpenParrot.Settings.Data;

/// <summary>
/// Enables <c>dotnet ef migrations</c> / <c>database update</c> without booting the full web
/// host. Reads the service-specific connection string from the OpenParrot config environment variable.
/// </summary>
public sealed class SettingsDbContextDesignTimeFactory : IDesignTimeDbContextFactory<SettingsDbContext>
{
    public SettingsDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("OpenParrot__SettingsConnectionString")
            ?? throw new InvalidOperationException("OpenParrot__SettingsConnectionString must be configured for design-time operations.");

        var options = new DbContextOptionsBuilder<SettingsDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new SettingsDbContext(options);
    }
}
