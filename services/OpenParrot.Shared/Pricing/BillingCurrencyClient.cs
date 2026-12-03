using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Shared.Pricing;

public sealed class BillingCurrencyClient(IHttpClientFactory factory, IConfiguration configuration)
{
    public async Task<BillingCurrency> GetAsync(bool lockCurrency, CancellationToken ct, string? expectedCurrency = null)
    {
        var baseUrl = configuration["OpenParrot:SettingsBaseUrl"] ?? throw new InvalidOperationException("Settings service is required.");
        var expectation = lockCurrency && expectedCurrency is not null ? "?currencyCode=" + Uri.EscapeDataString(expectedCurrency) : "";
        var client = factory.CreateClient(OpenParrotSecurity.InternalClientName);
        using var request = new HttpRequestMessage(lockCurrency ? HttpMethod.Post : HttpMethod.Get,
            $"{baseUrl.TrimEnd('/')}/api/settings/runtime/billing-currency{(lockCurrency ? "/lock" : "")}{expectation}");
        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<BillingCurrency>(ct);
        if (result is null || !BillingCurrencies.IsSupported(result.CurrencyCode)) throw new InvalidOperationException("Invalid billing currency.");
        return result;
    }
}
