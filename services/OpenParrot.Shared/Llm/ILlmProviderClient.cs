namespace OpenParrot.Shared.Llm;

public interface ILlmProviderClient
{
    LlmProviderKind Provider { get; }

    Task<LlmTurnResult> CompleteTurnAsync(LlmTurnRequest request, CancellationToken cancellationToken);
}
