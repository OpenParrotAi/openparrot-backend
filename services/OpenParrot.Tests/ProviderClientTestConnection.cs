using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Tests;

internal static class ProviderClientTestConnection
{
    public static ProviderConnectionScope Scope(
        LlmProviderKind provider,
        string? apiKey = "test-key",
        string? baseUrl = null)
    {
        var effectiveBaseUrl = baseUrl ?? ProviderOriginPolicy.GetBuiltInDefaultBaseUrl(provider);
        return new ProviderConnectionScope(new ProviderRuntimeConnectionRecord(
            provider,
            effectiveBaseUrl,
            ProviderOriginPolicy.GetCanonicalOrigin(effectiveBaseUrl),
            apiKey,
            string.IsNullOrWhiteSpace(apiKey)
                ? ProviderCredentialState.Missing
                : ProviderCredentialState.Present,
            DateTimeOffset.UtcNow));
    }
}
