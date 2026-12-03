using System.Net;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Shared.Llm;

public enum LlmProviderFailureKind
{
    Availability,
    Configuration,
    Request,
    Response
}

public class LlmProviderCallException(
    LlmProviderKind provider,
    string model,
    LlmProviderFailureKind failureKind,
    string message,
    HttpStatusCode? statusCode = null,
    Exception? innerException = null) : Exception(message, innerException)
{
    public LlmProviderKind Provider { get; } = provider;
    public string Model { get; } = model;
    public LlmProviderFailureKind FailureKind { get; } = failureKind;
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public bool IsAvailabilityFailure => FailureKind == LlmProviderFailureKind.Availability;
}

public static class LlmProviderFailures
{
    public static LlmProviderCallException MissingRuntimeConnection(LlmProviderKind provider, string model) => new(
        provider,
        model,
        LlmProviderFailureKind.Configuration,
        $"LLM provider {provider} has no atomic runtime connection for model '{model}'.");

    public static LlmProviderCallException MissingApiKey(LlmProviderKind provider, string model) => new(
        provider,
        model,
        LlmProviderFailureKind.Configuration,
        $"LLM provider {provider} has no configured API key for model '{model}'.");

    public static LlmProviderCallException Transport(
        LlmProviderKind provider,
        string model,
        HttpRequestException exception)
    {
        var failureKind = exception.StatusCode switch
        {
            null => LlmProviderFailureKind.Availability,
            HttpStatusCode statusCode when (int)statusCode is >= 200 and <= 299 => LlmProviderFailureKind.Response,
            HttpStatusCode statusCode when IsAvailabilityStatus(statusCode) => LlmProviderFailureKind.Availability,
            _ => LlmProviderFailureKind.Request
        };
        return new LlmProviderCallException(
            provider,
            model,
            failureKind,
            failureKind == LlmProviderFailureKind.Availability
                ? $"LLM provider {provider} could not be reached while completing model '{model}'."
                : $"LLM provider {provider} returned an unusable response for model '{model}'.",
            exception.StatusCode,
            exception);
    }

    public static LlmProviderCallException MalformedResponse(
        LlmProviderKind provider,
        string model,
        Exception? innerException = null) => new(
            provider,
            model,
            LlmProviderFailureKind.Response,
            $"LLM provider {provider} returned a malformed response for model '{model}'.",
            innerException: innerException);

    public static LlmProviderCallException EmptyResponse(LlmProviderKind provider, string model) => new(
        provider,
        model,
        LlmProviderFailureKind.Response,
        $"LLM provider {provider} returned no usable output for model '{model}'.");

    public static LlmProviderCallException HttpResponse(
        LlmProviderKind provider,
        string model,
        HttpStatusCode statusCode,
        string details)
    {
        var kind = IsAvailabilityStatus(statusCode)
            ? LlmProviderFailureKind.Availability
            : LlmProviderFailureKind.Request;
        return new LlmProviderCallException(
            provider,
            model,
            kind,
            $"LLM provider {provider} rejected model '{model}': {details}",
            statusCode);
    }

    public static bool IsAvailabilityStatus(HttpStatusCode statusCode)
    {
        var numericStatus = (int)statusCode;
        return statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || numericStatus >= 500;
    }
}
