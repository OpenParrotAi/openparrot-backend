namespace OpenParrot.Session.Services.Helpers;

/// <summary>
/// Date-range resolution for the statistics endpoints. Lifted out of
/// <c>Program.cs</c> so the route handlers stay focused on HTTP plumbing.
/// </summary>
internal static class StatisticsQueryHelpers
{
    private const int DefaultRangeDays = 30;

    /// <summary>
    /// Resolves a (from, to) date range with a 30-day default window.
    /// Swaps the bounds if the caller passed an inverted range.
    /// </summary>
    public static (DateTimeOffset From, DateTimeOffset To) ResolveRange(DateTimeOffset? from, DateTimeOffset? to, int maximumDays)
    {
        var resolvedTo = to ?? DateTimeOffset.UtcNow;
        var resolvedFrom = from ?? resolvedTo.AddDays(-Math.Min(DefaultRangeDays, maximumDays));
        if (resolvedFrom > resolvedTo)
        {
            (resolvedFrom, resolvedTo) = (resolvedTo, resolvedFrom);
        }
        if (resolvedTo - resolvedFrom > TimeSpan.FromDays(maximumDays))
            throw new BadHttpRequestException($"Statistics ranges may not exceed {maximumDays} days.", StatusCodes.Status400BadRequest);
        return (resolvedFrom, resolvedTo);
    }
}
