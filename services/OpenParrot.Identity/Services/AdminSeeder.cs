using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Identity.Services;

/// <summary>
/// Seeds the initial admin user from configuration. Reads:
///   OpenParrot:Identity:Bootstrap:AdminEmail
///   OpenParrot:Identity:Bootstrap:AdminPassword
///   OpenParrot:Identity:Bootstrap:AdminDisplayName
/// If an admin already exists or email is missing, the seeder is a no-op.
/// </summary>
public static class AdminSeeder
{
    public static async Task SeedAsync(IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();

        var adminRole = UserRole.Admin.ToString();
        if (await db.Users.AnyAsync(u => u.Role == adminRole, ct))
        {
            return;
        }

        var email = config["OpenParrot:Identity:Bootstrap:AdminEmail"];
        var password = config["OpenParrot:Identity:Bootstrap:AdminPassword"];
        var displayName = config["OpenParrot:Identity:Bootstrap:AdminDisplayName"] ?? "Administrator";

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        db.Users.Add(new UserEntity
        {
            UserId = Guid.NewGuid().ToString("N"),
            Email = email.Trim().ToLowerInvariant(),
            DisplayName = displayName.Trim(),
            PasswordHash = hasher.Hash(password),
            Role = adminRole,
            Disabled = false,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync(ct);
    }
}
