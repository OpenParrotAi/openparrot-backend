using System.Text.Json;

namespace OpenParrot.Monitor.Services;

internal sealed class DockerProxyClient(IHttpClientFactory clients)
{
    public const string ClientName = "OpenParrot.DockerProxy";
    private readonly HttpClient _client = clients.CreateClient(ClientName);

    public Task<JsonDocument> InfoAsync(CancellationToken ct) => GetAsync("info", ct);
    public Task<JsonDocument> InspectAsync(string id, CancellationToken ct) => GetAsync($"containers/{id}/json", ct);
    public Task<JsonDocument> StatsAsync(string id, CancellationToken ct) => GetAsync($"containers/{id}/stats?stream=false", ct);

    public Task<JsonDocument> ListAsync(string project, CancellationToken ct)
    {
        var filters = JsonSerializer.Serialize(new Dictionary<string, string[]>
        {
            ["label"] = [$"com.docker.compose.project={project}", "ai.openparrot.monitor=true"]
        });
        return GetAsync($"containers/json?all=true&filters={Uri.EscapeDataString(filters)}", ct);
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        using var response = await _client.GetAsync(path, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }
}
