using OpenParrot.Shared.Contracts;

namespace OpenParrot.Shared.Llm;

public static class LlmProviderCatalog
{
    public static IReadOnlyList<LlmProviderCatalogEntry> Entries { get; } =
    [
        new(LlmProviderKind.OpenAI, ["gpt-4o-mini", "gpt-5.4-mini"]),
        new(LlmProviderKind.Claude, ["claude-3-5-sonnet-latest"]),
        new(LlmProviderKind.Gemini, ["gemini-2.0-flash"]),
        new(LlmProviderKind.LMStudio, []),
        new(LlmProviderKind.Ollama, ["llama3.2", "gemma4", "gemma4:e4b"]),
        new(LlmProviderKind.OpenRouter, ["openai/gpt-4o-mini", "anthropic/claude-3.5-haiku", "google/gemini-2.5-flash"])
    ];

    public static IReadOnlyList<string> GetModels(LlmProviderKind provider)
    {
        return Entries.FirstOrDefault(entry => entry.Provider == provider)?.Models ?? [];
    }

    public static bool IsSupportedModel(LlmProviderKind provider, string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return false;
        }

        return GetModels(provider).Contains(model.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    public static string NormalizeModel(LlmProviderKind provider, string? model)
    {
        var normalized = model?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException($"Model is required for provider '{provider}'.");
        }

        var match = GetModels(provider).FirstOrDefault(value => string.Equals(value, normalized, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new InvalidOperationException($"Model '{normalized}' is not supported for provider '{provider}'.");
        }

        return match;
    }
}
