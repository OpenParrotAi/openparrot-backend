using System.Text.Json;
using OpenParrot.Route.Services.Tools.Dispatch;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Utility;

public sealed class ClockTool : IBuiltinTool
{
    public string Name => "clock";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var timezone = args.GetStringOrDefault("timezone");

        var utcNow = DateTimeOffset.UtcNow;
        var targetTimezone = ResolveTimezone(timezone);
        var localTime = TimeZoneInfo.ConvertTime(utcNow, targetTimezone);

        var json = JsonSerializer.Serialize(new
        {
            timezone = targetTimezone.Id,
            utc = utcNow,
            local = localTime,
            iso8601 = localTime.ToString("O")
        });

        return Task.FromResult(json);
    }

    private static TimeZoneInfo ResolveTimezone(string? timezone)
    {
        if (string.IsNullOrWhiteSpace(timezone))
        {
            return TimeZoneInfo.Utc;
        }

        return TimeZoneInfo.FindSystemTimeZoneById(timezone);
    }
}
