using OpenParrot.Shared.Llm;

namespace OpenParrot.Settings.Services.Helpers;

/// <summary>Parser helpers for the <see cref="LlmProviderKind"/> enum.</summary>
internal static class ProviderParsingHelpers
{
    /// <summary>Try to parse a raw provider name (case-insensitive) into a <see cref="LlmProviderKind"/>.</summary>
    public static bool TryParseProvider(string? raw, out LlmProviderKind provider) =>
        Enum.TryParse(raw?.Trim(), ignoreCase: true, out provider);
}
