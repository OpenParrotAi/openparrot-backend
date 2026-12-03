using System.Text.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Pricing;
using Xunit;

namespace OpenParrot.Tests;

public sealed class LocalizationContractTests
{
    private static readonly LocalizationPreferences Valid = new("en", "DD.MM.YYYY", "de-DE", "h23", "Europe/Berlin");

    [Fact]
    public void IndependentPreferences_AllowOnlyPublishedValues()
    {
        Assert.True(Valid.IsValid());
        Assert.True((Valid with { Language = "de", TimeZone = "system" }).IsValid());
        Assert.False((Valid with { Language = "fr" }).IsValid());
        Assert.False((Valid with { DateFormat = "arbitrary" }).IsValid());
        Assert.False((Valid with { NumberLocale = "ar" }).IsValid());
        Assert.False((Valid with { HourCycle = "h24" }).IsValid());
        Assert.False((Valid with { TimeZone = "../../etc" }).IsValid());
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LocalizationPreferences>(
            """{"Language":"en","DateFormat":"DD.MM.YYYY","NumberLocale":"de-DE","HourCycle":"h23","TimeZone":"UTC","UserId":"other-user"}"""));
    }

    [Fact]
    public void EuroEstimates_RequireEuroPrices_AndNeverReuseUsdDefaults()
    {
        Assert.Null(ProviderRateCard.EstimateCost("openai", "gpt-4o", 1000, 1000, currencyCode: "EUR"));
        var euro = new ProviderModelPricingRecord("gpt-4o", 2m, 8m) { CurrencyCode = "EUR" };
        Assert.Equal(0.01m, ProviderRateCard.EstimateCost("openai", "gpt-4o", 1000, 1000, modelPricing: [euro], currencyCode: "EUR"));
        Assert.Null(ProviderRateCard.EstimateCost("openai", "gpt-4o", 1000, 1000, modelPricing: [euro], useDefaultRates: false, currencyCode: "USD"));
        Assert.Null(ProviderRateCard.EstimateCost("openai", "gpt-4o", null, null, modelPricing: [euro], currencyCode: "EUR"));
        Assert.False(BillingCurrencies.IsSupported("GBP"));
    }
}
