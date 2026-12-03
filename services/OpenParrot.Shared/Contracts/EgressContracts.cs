using OpenParrot.Shared.Llm;

namespace OpenParrot.Shared.Contracts;

public enum EgressFailureKind
{
    Availability,
    Configuration,
    Policy,
    Request,
    Response
}

public sealed record EgressFailure(
    string Code,
    EgressFailureKind Kind,
    string Message,
    int? StatusCode = null);

public sealed record EgressDiscoveredProviderModel(
    string Name,
    decimal? InputPricePerMillionTokens,
    decimal? OutputPricePerMillionTokens)
{
    public string CurrencyCode { get; init; } = "USD";
}

public sealed record EgressProviderDiscoveryRequest(
    LlmProviderKind Provider,
    string? ApiKey,
    string? BaseUrl);

public sealed record EgressProviderDiscoveryResponse(
    IReadOnlyList<EgressDiscoveredProviderModel> Models,
    EgressFailure? Failure = null);

public sealed record EgressProviderCompletionRequest(LlmTurnRequest Turn);

public sealed record EgressProviderCompletionResponse(
    LlmTurnResult? Result,
    EgressFailure? Failure = null);

public sealed record EgressWebFetchRequest(string Url, int MaxBytes);

public sealed record EgressWebFetchResponse(
    string Url,
    int StatusCode,
    string? ReasonPhrase,
    string? ContentType,
    long? ContentLength,
    bool Truncated,
    bool IsText,
    string? Content,
    string? ContentBase64,
    EgressFailure? Failure = null);

public sealed record EgressWebSearchRequest(
    string Query,
    int? MaxResults,
    string? SearchDepth,
    bool? IncludeAnswer);

public sealed record EgressWebSearchResponse(
    string? ResultJson,
    EgressFailure? Failure = null);
