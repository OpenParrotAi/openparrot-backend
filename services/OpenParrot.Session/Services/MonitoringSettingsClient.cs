using System.Net.Http.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Session.Services;

public sealed class MonitoringSettingsClient(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ILogger<MonitoringSettingsClient> logger)
{
    private readonly object sync = new();
    private MonitoringSettingsRecord cached = Defaults();

    public async Task<MonitoringSettingsRecord> GetAsync(CancellationToken cancellationToken)
    {
        try
        {
            var baseUrl = (configuration["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5080").TrimEnd('/');
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var value = await client.GetFromJsonAsync<MonitoringSettingsRecord>($"{baseUrl}/api/settings/runtime/monitoring", cancellationToken);
            if (value is not null)
            {
                value = value with { ServiceOverrides = new Dictionary<string, MonitoringServiceOverride>(value.ServiceOverrides, StringComparer.OrdinalIgnoreCase) };
                lock (sync) cached = value;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Monitoring settings are unavailable; using the last valid settings snapshot.");
        }

        lock (sync) return cached;
    }

    public static MonitoringSettingsRecord Defaults() => new(
        true, 60, new MonitoringThresholds(), new Dictionary<string, MonitoringServiceOverride>(StringComparer.OrdinalIgnoreCase),
        3, 3, 5, 3, 10, 30, 48, "02:00", DateTimeOffset.MinValue);
}
