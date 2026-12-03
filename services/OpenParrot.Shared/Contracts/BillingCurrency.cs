namespace OpenParrot.Shared.Contracts;

public sealed record BillingCurrency(string CurrencyCode, bool Locked);
public sealed record BillingCurrencyChange(string CurrencyCode, bool ConfirmAmountsUnchanged);
public static class BillingCurrencies
{
    public static bool IsSupported(string? code) => code is "USD" or "EUR";
}
