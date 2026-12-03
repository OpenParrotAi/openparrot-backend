using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services;

public sealed partial class SettingsStore
{
    public async Task<LocalizationPreferences?> GetLocalizationAsync(string userId, CancellationToken ct)
    {
        var row = await db.UserLocalizations.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == userId, ct);
        return row is null ? null : JsonSerializer.Deserialize<LocalizationPreferences>(row.PreferencesJson);
    }

    public async Task<LocalizationPreferences> SaveLocalizationAsync(string userId, LocalizationPreferences preferences, bool initializeOnly, CancellationToken ct)
    {
        if (!preferences.IsValid()) throw new SettingsValidationException("Unsupported localization preference.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var hash = SettingsUserLifecycleFence.HashUserId(userId);
        await SettingsUserLifecycleFence.AcquireAsync(db, hash, ct);
        if (await db.UserErasureTombstones.AnyAsync(x => x.UserIdHash == hash, ct))
            throw new SettingsConflictException("This account has been erased.");
        var row = await db.UserLocalizations.SingleOrDefaultAsync(x => x.UserId == userId, ct);
        if (row is not null && initializeOnly)
            return JsonSerializer.Deserialize<LocalizationPreferences>(row.PreferencesJson)!;
        if (row is null)
        {
            row = new UserLocalizationEntity { UserId = userId, PreferencesJson = "" };
            db.UserLocalizations.Add(row);
        }
        row.PreferencesJson = JsonSerializer.Serialize(preferences);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return preferences;
    }
}
