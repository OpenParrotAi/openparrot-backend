using OpenParrot.Shared.Security;

namespace OpenParrot.Connect.Services.Helpers;

/// <summary>
/// Admin-statistics helpers: a scope check plus a non-admin-user gate,
/// and a small URL builder for the time-bucketed range query string.
/// </summary>
internal static class StatisticsHelpers
{
    public static IResult? AuthorizeAdminStatistics(HttpContext httpContext, IConfiguration config)
    {
        var authResult = OpenParrotSecurity.Authorize(httpContext, config, OpenParrotCapabilities.MonitoringSettingsRead);
        if (authResult is not null)
        {
            return authResult;
        }

        var principal = OpenParrotPrincipal.From(httpContext);
        if (principal?.Kind == OpenParrotPrincipalKind.User && !principal.IsAdmin)
        {
            return Results.Forbid();
        }

        return null;
    }

    public static string AppendStatisticsRange(string baseUrl, DateTimeOffset? from, DateTimeOffset? to, string? extra = null)
    {
        var query = new List<string>();
        if (from.HasValue)
        {
            query.Add($"from={Uri.EscapeDataString(from.Value.UtcDateTime.ToString("o"))}");
        }
        if (to.HasValue)
        {
            query.Add($"to={Uri.EscapeDataString(to.Value.UtcDateTime.ToString("o"))}");
        }
        if (!string.IsNullOrEmpty(extra))
        {
            query.Add(extra);
        }

        return query.Count == 0
            ? baseUrl
            : $"{baseUrl}?{string.Join('&', query)}";
    }
}
