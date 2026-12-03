using OpenParrot.Shared.Llm;

namespace OpenParrot.Shared.Contracts;

public sealed record LlmProviderCatalogEntry(
    LlmProviderKind Provider,
    IReadOnlyList<string> Models
);