using System.Net.Http.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Monitor.Services;

internal sealed class MonitorSettingsClient(IHttpClientFactory clients, IConfiguration configuration)
{
    private readonly HttpClient _client = clients.CreateClient(OpenParrotSecurity.InternalClientName);
    private readonly string _baseUrl = (configuration["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5086").TrimEnd('/');
    private MonitoringSettingsRecord _last = Default();

    public async Task<MonitoringSettingsRecord> GetAsync(CancellationToken ct)
    {
        try
        {
            var settings = await _client.GetFromJsonAsync<MonitoringSettingsRecord>($"{_baseUrl}/api/settings/runtime/monitoring", ct);
            if (settings is not null) _last = settings;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        return _last;
    }

    private static MonitoringSettingsRecord Default() => new(
        true, 60, new MonitoringThresholds(), new Dictionary<string, MonitoringServiceOverride>(),
        3, 3, 5, 3, 10, 30, 48, "02:00", DateTimeOffset.MinValue);
}
