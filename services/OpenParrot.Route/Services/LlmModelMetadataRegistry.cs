using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Services;

public static class LlmModelMetadataRegistry
{
    private static readonly Dictionary<(LlmProviderKind Provider, string Model), int> ContextWindows = new()
    {
        [(LlmProviderKind.OpenAI, "gpt-4o-mini")] = 128000,
        [(LlmProviderKind.OpenAI, "gpt-5.4-mini")] = 128000,
        [(LlmProviderKind.Claude, "claude-3-5-sonnet-latest")] = 200000,
        [(LlmProviderKind.Gemini, "gemini-2.0-flash")] = 1048576,
        [(LlmProviderKind.Ollama, "llama3.2")] = 128000
    };

    public static int? GetContextWindowTokens(LlmProviderKind provider, string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        return ContextWindows.TryGetValue((provider, model.Trim()), out var contextWindow)
            ? contextWindow
            : null;
    }

    public static int? GetContextWindowTokens(string? provider, string? model)
    {
        if (!Enum.TryParse<LlmProviderKind>(provider, ignoreCase: true, out var parsedProvider))
        {
            return null;
        }

        return GetContextWindowTokens(parsedProvider, model);
    }
}