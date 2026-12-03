using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Egress.Llm;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using OpenParrot.Shared.Security;

namespace OpenParrot.Egress.Services;

public sealed class ProjectEmbeddingService(IHttpClientFactory clients, IConfiguration config, ISettingsRuntimeClient settings,
    ProviderCompletionService completion, IProviderOutboundClientFactory outbound, ProviderConnectionScope connections)
{
    public async Task<ProjectEmbedResponse> EmbedAsync(ProjectEmbedRequest request, CancellationToken ct)
    {
        if (request.Inputs is null || request.Inputs.Count is 0 or > 16 || request.Inputs.Any(x => x is null || x.Length is 0 or > 2500)) throw new BadHttpRequestException("Embedding input is too large.");
        using var internalClient = clients.CreateClient(OpenParrotSecurity.InternalClientName);
        var configuration = await internalClient.GetFromJsonAsync<ProjectEmbeddingConfiguration>((config["OpenParrot:SettingsBaseUrl"] ?? "http://localhost:5094").TrimEnd('/') + "/api/settings/project-embeddings", ct)
            ?? throw new BadHttpRequestException("Embeddings are not configured.", 503);
        if (!Enum.TryParse<LlmProviderKind>(configuration.Provider, out var provider) || provider is not (LlmProviderKind.LMStudio or LlmProviderKind.Ollama))
            throw new BadHttpRequestException("A local embedding provider is required.", 503);
        var connection = await settings.GetProviderConnectionAsync(provider, ct);
        if (connection.Provider != provider) throw new BadHttpRequestException("Embedding provider connection does not match.", 503);
        if (configuration.ConnectionVersion != ProjectText.ConnectionVersion(connection.BaseUrl, connection.UpdatedAt))
            throw new BadHttpRequestException("Embedding connection changed. Retry with the current configuration.", 503);
        var host = new Uri(connection.BaseUrl).DnsSafeHost;
        if (host.Equals("ollama.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".ollama.com", StringComparison.OrdinalIgnoreCase)
            || configuration.Model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase))
            throw new BadHttpRequestException("Cloud embedding models are not permitted.", 403);
        completion.ValidateConnection(connection);
        using var scope = connections.Push(connection);
        var chatUrl = provider == LlmProviderKind.LMStudio ? LocalProviderEndpointResolver.ResolveLmStudioChat(connection.BaseUrl) : LocalProviderEndpointResolver.ResolveOllamaChat(connection.BaseUrl);
        var url = provider == LlmProviderKind.LMStudio ? chatUrl[..^"chat/completions".Length] + "embeddings" : chatUrl[..^"chat".Length] + "embed";
        using var client = outbound.CreateClient(provider, url);
        var prefix = request.Query ? configuration.QueryPrefix : configuration.DocumentPrefix;
        using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(new { model = configuration.Model, input = request.Inputs.Select(x => prefix + x).ToArray(), truncate = false }) };
        if (!string.IsNullOrEmpty(connection.ApiKey)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new BadHttpRequestException("Local embedding model rejected the request.", response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.RequestEntityTooLarge or System.Net.HttpStatusCode.UnprocessableEntity ? 422 : 503);
        await response.Content.LoadIntoBufferAsync(8_000_000, ct);
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (provider == LlmProviderKind.LMStudio && !body.RootElement.GetProperty("data").EnumerateArray()
            .Select(x => x.GetProperty("index").GetInt32()).Order().SequenceEqual(Enumerable.Range(0, request.Inputs.Count)))
            throw new BadHttpRequestException("Local provider returned invalid embedding indices.", 502);
        var vectors = provider == LlmProviderKind.Ollama
            ? body.RootElement.GetProperty("embeddings").Deserialize<float[][]>()!
            : body.RootElement.GetProperty("data").EnumerateArray().OrderBy(x => x.GetProperty("index").GetInt32()).Select(x => x.GetProperty("embedding").Deserialize<float[]>()!).ToArray();
        if (vectors.Length != request.Inputs.Count || vectors.Any(x => x is null || x.Length is 0 or > 16384 || x.Length != vectors[0].Length || x.Any(v => !float.IsFinite(v)) || !x.Any(v => v != 0)))
            throw new BadHttpRequestException("Local provider returned invalid embeddings.", 502);
        return new(configuration.Generation, vectors);
    }
}
