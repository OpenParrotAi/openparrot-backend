using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Settings.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Settings.Services;

public sealed partial class SettingsStore
{
    private const long BillingLockId = 742103801;
    private async Task AcquireBillingLockAsync(CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({BillingLockId});", ct);

    private async Task InitializeImportedCurrencyAsync(BillingCurrencyEntity billing,
        IReadOnlyList<ProviderModelDiscoveryService.DiscoveredProviderModel> models, CancellationToken ct)
    {
        if (billing.Locked || billing.SelectionInitialized) return;
        var first = models.FirstOrDefault(model => (model.InputPricePerMillionTokens.HasValue || model.OutputPricePerMillionTokens.HasValue)
            && BillingCurrencies.IsSupported(model.CurrencyCode));
        if (first is null) return;
        billing.SelectionInitialized = true;
        billing.CurrencyCode = first.CurrencyCode;
        foreach (var provider in await db.ProviderSettings.ToListAsync(ct))
        {
            provider.CurrencyCode = billing.CurrencyCode;
            provider.ModelPricingJson = JsonSerializer.Serialize(DeserializeStoredProviderModelPricingRaw(provider.ModelPricingJson)
                .Select(price => price.CurrencyCode == billing.CurrencyCode ? price : new ProviderModelPricingRecord(price.Model, null, null)
                    { CurrencyCode = billing.CurrencyCode }), JsonOptions);
        }
    }

    public async Task<BillingCurrency> GetBillingCurrencyAsync(CancellationToken ct)
    {
        var row = await db.BillingCurrencies.AsNoTracking().SingleAsync(ct);
        return new(row.CurrencyCode, row.Locked);
    }

    public async Task<BillingCurrency> LockBillingCurrencyAsync(CancellationToken ct, string? expectedCurrency = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await AcquireBillingLockAsync(ct);
        var row = await db.BillingCurrencies.SingleAsync(ct);
        if (expectedCurrency is not null && row.CurrencyCode != expectedCurrency)
            throw new SettingsConflictException("Currency does not match the installation.");
        row.Locked = true;
        row.SelectionInitialized = true;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(row.CurrencyCode, row.Locked);
    }

    public async Task<BillingCurrency> ChangeBillingCurrencyAsync(BillingCurrencyChange request, CancellationToken ct)
    {
        if (!BillingCurrencies.IsSupported(request.CurrencyCode)) throw new SettingsValidationException("Unsupported currency.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await AcquireBillingLockAsync(ct);
        var row = await db.BillingCurrencies.SingleAsync(ct);
        if (row.CurrencyCode != request.CurrencyCode)
        {
            if (row.Locked) throw new SettingsConflictException("The billing currency is locked.");
            if (!request.ConfirmAmountsUnchanged) throw new SettingsValidationException("Confirm that amounts are not converted.");
            row.CurrencyCode = request.CurrencyCode;
            foreach (var provider in await db.ProviderSettings.ToListAsync(ct))
            {
                provider.CurrencyCode = row.CurrencyCode;
                var pricing = DeserializeStoredProviderModelPricingRaw(provider.ModelPricingJson)
                    .Select(price => price with { CurrencyCode = row.CurrencyCode, PriceSource = "manual" }).ToArray();
                provider.ModelPricingJson = JsonSerializer.Serialize(pricing, JsonOptions);
            }
            await db.SaveChangesAsync(ct);
        }
        row.SelectionInitialized = true;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(row.CurrencyCode, row.Locked);
    }
}
