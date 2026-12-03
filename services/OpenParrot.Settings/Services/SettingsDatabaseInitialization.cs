using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;

namespace OpenParrot.Settings.Services;

public static class SettingsDatabaseInitialization
{
    public static async Task MigrateAsync(SettingsDbContext db, CancellationToken ct)
    {
        // Keep the same connection and serialize empty-schema detection across replicas.
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_lock(742103802);", ct);
            try
            {
                await using var probe = db.Database.GetDbConnection().CreateCommand();
                probe.CommandText = "SELECT NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = current_schema() AND table_type = 'BASE TABLE');";
                var emptySchema = (bool)(await probe.ExecuteScalarAsync(ct))!;
                await db.Database.MigrateAsync(ct);
                // Fail closed after an interrupted first start: an existing schema
                // is never unlocked, even if it has no providers or usage yet.
                if (emptySchema)
                    await db.BillingCurrencies.ExecuteUpdateAsync(update => update.SetProperty(row => row.Locked, false), ct);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(742103802);", ct);
            }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
