using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Pricing;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ProviderRateCardTests
{
    [Fact]
    public void EstimateCost_OpenRouterScreenshot_UsesPerMillionPrices()
    {
        Assert.Equal(0.205396m, ProviderRateCard.EstimateCost("OpenRouter", "openai/gpt-6-luna",
            1_867_964, 37_200, modelPricing: [new("openai/gpt-6-luna", 0.1m, 0.5m)]));
    }

    [Fact]
    public void EstimateCost_StatisticsCanDisableStaticFallback()
    {
        Assert.Null(ProviderRateCard.EstimateCost("OpenAI", "gpt-4o-mini", 1000, 1000, useDefaultRates: false));
        Assert.NotNull(ProviderRateCard.EstimateCost("OpenAI", "gpt-4o-mini", 1000, 1000));
    }

    [Fact]
    public void EstimateCost_UsesAbstractSettingsPricing_ForVersionedModelName()
    {
        var estimated = ProviderRateCard.EstimateCost(
            provider: "OpenAI",
            model: "gpt-5.4-mini-2026-03-17",
            inputTokens: 1_000_000,
            outputTokens: 500_000,
            modelPricing:
            [
                new ProviderModelPricingRecord("gpt-5.4-mini", 1.00m, 4.00m)
            ]);

        Assert.Equal(3.00m, estimated);
    }

    [Fact]
    public void EstimateCost_PrefersExactSettingsPricing_OverAbstractPrefix()
    {
        var estimated = ProviderRateCard.EstimateCost(
            provider: "OpenAI",
            model: "gpt-5.4-mini-2026-03-17",
            inputTokens: 1_000_000,
            outputTokens: 500_000,
            modelPricing:
            [
                new ProviderModelPricingRecord("gpt-5.4-mini", 1.00m, 4.00m),
                new ProviderModelPricingRecord("gpt-5.4-mini-2026-03-17", 2.00m, 6.00m)
            ]);

        Assert.Equal(5.00m, estimated);
    }
}