namespace OpenParrot.Shared.Pricing;

using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Contracts;

/// <summary>
/// Static USD-per-1k-token price defaults for the LLM providers that
/// OpenParrot routes to. Prices are intentionally conservative and reflect
/// publicly listed rates as of April 2026; the values can be overridden at
/// runtime through configuration in <c>OpenParrot:Pricing:&lt;Provider&gt;:&lt;Model&gt;</c>.
/// </summary>
public static class ProviderRateCard
{
    public sealed record ModelRate(decimal InputUsdPer1k, decimal OutputUsdPer1k);

    private static readonly IReadOnlyDictionary<string, ModelRate> Rates =
        new Dictionary<string, ModelRate>(StringComparer.OrdinalIgnoreCase)
        {
            // OpenAI
            ["openai:gpt-4o"] = new(0.0050m, 0.0150m),
            ["openai:gpt-4o-mini"] = new(0.00015m, 0.00060m),
            ["openai:gpt-4-turbo"] = new(0.0100m, 0.0300m),
            ["openai:gpt-4"] = new(0.0300m, 0.0600m),
            ["openai:gpt-3.5-turbo"] = new(0.0005m, 0.0015m),
            ["openai:o1-preview"] = new(0.0150m, 0.0600m),
            ["openai:o1-mini"] = new(0.0030m, 0.0120m),

            // Anthropic
            ["claude:claude-3-5-sonnet"] = new(0.0030m, 0.0150m),
            ["claude:claude-3-5-haiku"] = new(0.0008m, 0.0040m),
            ["claude:claude-3-opus"] = new(0.0150m, 0.0750m),
            ["claude:claude-3-sonnet"] = new(0.0030m, 0.0150m),
            ["claude:claude-3-haiku"] = new(0.00025m, 0.00125m),

            // Google Gemini
            ["gemini:gemini-1.5-pro"] = new(0.00125m, 0.0050m),
            ["gemini:gemini-1.5-flash"] = new(0.000075m, 0.0003m),
            ["gemini:gemini-2.0-flash"] = new(0.0001m, 0.0004m),
        };

    /// <summary>
    /// Computes the estimated USD cost for a turn given input/output token
    /// counts. Returns <c>null</c> when no rate is known for the model or
    /// when token counts are missing — callers should treat this as
    /// "cost unavailable" rather than zero. Set useDefaultRates to false for
    /// statistics-only estimates that must use an explicit Settings snapshot.
    /// </summary>
    public static decimal? EstimateCost(
        string provider,
        string model,
        int? inputTokens,
        int? outputTokens,
        IConfiguration? config = null,
        IReadOnlyList<ProviderModelPricingRecord>? modelPricing = null,
        bool useDefaultRates = true, string currencyCode = "USD")
    {
        if (inputTokens is null && outputTokens is null)
        {
            return null;
        }

        var input = inputTokens.GetValueOrDefault();
        var output = outputTokens.GetValueOrDefault();

        var customPricing = ResolveModelPricing(provider, model, modelPricing?.Where(price => price.CurrencyCode == currencyCode).ToArray());
        if (customPricing is not null)
        {
            var customTotal = input / 1_000_000m * customPricing.InputPricePerMillionTokens.GetValueOrDefault()
                + output / 1_000_000m * customPricing.OutputPricePerMillionTokens.GetValueOrDefault();
            return decimal.Round(customTotal, 6, MidpointRounding.AwayFromZero);
        }

        var rate = useDefaultRates && currencyCode == "USD" ? Resolve(provider, model, config) : null;
        if (rate is null)
        {
            return null;
        }

        var total = input / 1000m * rate.InputUsdPer1k + output / 1000m * rate.OutputUsdPer1k;
        return decimal.Round(total, 6, MidpointRounding.AwayFromZero);
    }

    public static ProviderModelPricingRecord ResolveDefaultPerMillion(string provider, string model, IConfiguration? config = null)
    {
        var rate = Resolve(provider, model, config);
        if (rate is null)
        {
            return new ProviderModelPricingRecord(model, null, null);
        }

        return new ProviderModelPricingRecord(
            model,
            decimal.Round(rate.InputUsdPer1k * 1000m, 6, MidpointRounding.AwayFromZero),
            decimal.Round(rate.OutputUsdPer1k * 1000m, 6, MidpointRounding.AwayFromZero));
    }

    public static ModelRate? Resolve(string provider, string model, IConfiguration? config)
    {
        var normalizedProvider = (provider ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedModel = (model ?? string.Empty).Trim();

        if (config is not null && !string.IsNullOrEmpty(normalizedProvider) && !string.IsNullOrEmpty(normalizedModel))
        {
            var section = config.GetSection($"OpenParrot:Pricing:{normalizedProvider}:{normalizedModel}");
            if (section.Exists())
            {
                var input = section.GetValue<decimal?>("InputUsdPer1k");
                var output = section.GetValue<decimal?>("OutputUsdPer1k");
                if (input.HasValue && output.HasValue)
                {
                    return new ModelRate(input.Value, output.Value);
                }
            }
        }

        if (string.IsNullOrEmpty(normalizedProvider) || string.IsNullOrEmpty(normalizedModel))
        {
            return null;
        }

        var key = $"{normalizedProvider}:{normalizedModel}";
        if (Rates.TryGetValue(key, out var direct))
        {
            return direct;
        }

        // Fall back to the longest matching prefix (e.g. "claude-3-5-sonnet-20241022" → "claude-3-5-sonnet").
        ModelRate? best = null;
        var bestLength = 0;
        foreach (var (rateKey, rateValue) in Rates)
        {
            if (!rateKey.StartsWith(normalizedProvider + ":", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var prefix = rateKey[(normalizedProvider.Length + 1)..];
            if (normalizedModel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && prefix.Length > bestLength)
            {
                best = rateValue;
                bestLength = prefix.Length;
            }
        }

        return best;
    }

    private static ProviderModelPricingRecord? ResolveModelPricing(string provider, string model, IReadOnlyList<ProviderModelPricingRecord>? modelPricing)
    {
        if (modelPricing is null || modelPricing.Count == 0)
        {
            return null;
        }

        var normalizedModel = (model ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalizedModel))
        {
            return null;
        }

        var direct = modelPricing.FirstOrDefault(entry => string.Equals(entry.Model, normalizedModel, StringComparison.OrdinalIgnoreCase));
        if (HasUsablePricing(direct))
        {
            return direct;
        }

        // Support abstract settings entries such as "gpt-5.4-mini" for
        // concrete provider-returned model names like
        // "gpt-5.4-mini-2026-03-17" by choosing the longest matching prefix.
        ProviderModelPricingRecord? best = null;
        var bestLength = 0;
        foreach (var entry in modelPricing)
        {
            if (string.IsNullOrWhiteSpace(entry.Model) || !HasUsablePricing(entry))
            {
                continue;
            }

            var prefix = entry.Model.Trim();
            if (normalizedModel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && prefix.Length > bestLength)
            {
                best = entry;
                bestLength = prefix.Length;
            }
        }

        return best;
    }

    private static bool HasUsablePricing(ProviderModelPricingRecord? pricing)
    {
        return pricing is not null
            && pricing.InputPricePerMillionTokens.HasValue
            && pricing.OutputPricePerMillionTokens.HasValue;
    }
}
