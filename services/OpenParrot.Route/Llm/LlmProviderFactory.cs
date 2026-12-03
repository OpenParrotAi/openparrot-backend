using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Llm;

public interface ILlmProviderFactory
{
    ILlmProviderClient Resolve(LlmProviderKind provider);
}

public sealed class LlmProviderFactory(IEnumerable<ILlmProviderClient> providers) : ILlmProviderFactory
{
    private readonly Dictionary<LlmProviderKind, ILlmProviderClient> _providers =
        providers.ToDictionary(x => x.Provider, x => x);

    public ILlmProviderClient Resolve(LlmProviderKind provider)
    {
        if (_providers.TryGetValue(provider, out var client))
        {
            return client;
        }

        return _providers[LlmProviderKind.OpenAI];
    }
}
