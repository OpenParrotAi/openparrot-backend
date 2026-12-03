using Cronos;

namespace OpenParrot.Shared.Jobs;

public static class JobScheduleTimeZone
{
    public static TimeZoneInfo Resolve(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim());
        }
        catch (TimeZoneNotFoundException ex)
        {
            throw new ArgumentException($"Unknown time zone '{timeZoneId}'.", nameof(timeZoneId), ex);
        }
        catch (InvalidTimeZoneException ex)
        {
            throw new ArgumentException($"Invalid time zone '{timeZoneId}'.", nameof(timeZoneId), ex);
        }
    }

    public static IReadOnlyList<DateTimeOffset> GetOccurrences(CronExpression cron, string? timeZoneId, DateTimeOffset windowStartUtc, DateTimeOffset windowEndUtc)
    {
        if (windowStartUtc.UtcDateTime >= windowEndUtc.UtcDateTime)
        {
            return [];
        }

        var timeZone = Resolve(timeZoneId);
        return cron
            .GetOccurrences(windowStartUtc.UtcDateTime, windowEndUtc.UtcDateTime, timeZone, fromInclusive: false, toInclusive: true)
            .Select(value => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)))
            .ToArray();
    }
}