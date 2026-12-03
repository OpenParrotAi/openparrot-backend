using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;

namespace OpenParrot.Settings.Services;

internal static class SettingsUserLifecycleFence
{
    internal static string HashUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("User ID is required.", nameof(userId));
        }

        // Keep the fence identity identical to Workspace's hashed user-root
        // normalization so case or Unicode representation cannot split them.
        var normalizedUserId = userId.Trim().Normalize().ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUserId)))
            .ToLowerInvariant();
    }

    internal static async Task AcquireAsync(
        SettingsDbContext db,
        string userIdHash,
        CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({userIdHash}, 0));",
            cancellationToken);
    }

    internal static async Task EnsureSchemaAsync(
        SettingsDbContext db,
        CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync(
            """
CREATE TABLE IF NOT EXISTS "UserErasureTombstones" (
    "UserIdHash" character varying(64) NOT NULL,
    "ErasedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_UserErasureTombstones" PRIMARY KEY ("UserIdHash")
);
""",
            cancellationToken);
    }
}
