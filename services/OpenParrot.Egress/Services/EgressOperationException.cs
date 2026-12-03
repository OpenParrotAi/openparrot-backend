using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Egress.Services;

public sealed class EgressOperationException(EgressFailure failure, Exception? innerException = null)
    : Exception(failure.Message, innerException)
{
    public EgressFailure Failure { get; } = failure;
}

public static class EgressFailures
{
    public static EgressOperationException Configuration(
        string code,
        string message,
        int? statusCode = null,
        Exception? exception = null) =>
        new(new EgressFailure(code, EgressFailureKind.Configuration, message, statusCode), exception);

    public static EgressOperationException Policy(
        string code,
        string message,
        Exception? exception = null,
        int? statusCode = null) =>
        new(new EgressFailure(code, EgressFailureKind.Policy, message, statusCode), exception);

    public static EgressOperationException Availability(
        string code,
        string message,
        Exception? exception = null,
        int? statusCode = null) =>
        new(new EgressFailure(code, EgressFailureKind.Availability, message, statusCode), exception);

    public static EgressOperationException Response(string code, string message, int? statusCode = null, Exception? exception = null) =>
        new(new EgressFailure(code, EgressFailureKind.Response, message, statusCode), exception);

    public static bool IsAvailabilityStatus(System.Net.HttpStatusCode statusCode)
    {
        var numericStatus = (int)statusCode;
        return statusCode is System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests
            || numericStatus >= 500;
    }

    /// <summary>
    /// SocketsHttpHandler wraps exceptions raised by ConnectCallback in an
    /// HttpRequestException. Preserve the policy classification without ever
    /// surfacing the wrapped target or resolver details to callers.
    /// </summary>
    public static bool ContainsProviderOriginPolicyException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is ProviderOriginPolicyException)
            {
                return true;
            }
        }

        return false;
    }
}
