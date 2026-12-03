using OpenParrot.Shared.Contracts;

namespace OpenParrot.Route.Services;

public sealed class UsageLimitExceededException(UserUsageLimitStatus status)
    : InvalidOperationException("The user's monthly agent usage limit has been reached.")
{
    public const string ProblemType = "usage_limit_exceeded";
    public UserUsageLimitStatus Status { get; } = status;

    public static IResult ToProblemResult(UserUsageLimitStatus status) =>
        Results.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            type: ProblemType,
            title: "Usage limit reached",
            detail: BuildDetail(status));

    public static string BuildDetail(UserUsageLimitStatus status)
    {
        return status.Kind switch
        {
            UserUsageLimitKind.Tokens => $"Monthly token usage limit reached for user {status.UserId}.",
            UserUsageLimitKind.Money => $"Monthly money usage limit reached for user {status.UserId}.",
            _ => $"Monthly usage limit reached for user {status.UserId}."
        };
    }
}
