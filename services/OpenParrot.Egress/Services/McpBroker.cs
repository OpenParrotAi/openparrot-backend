using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Egress.Services;

public sealed partial class McpBroker(ISettingsRuntimeClient settings, IOutboundHttpClientFactory outbound, IConfiguration configuration)
{
    public async Task<McpDiscoverResponse> DiscoverAsync(McpDiscoverRequest request, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var connection = await settings.GetMcpConnectionAsync(request.ServerId, timeout.Token);
            if (connection.ServerId != request.ServerId) throw new McpPolicyException("MCP runtime configuration does not match the requested server.");
            using var http = CreateHttpClient(connection);
            await using var client = await ConnectAsync(connection, http, timeout.Token);
            return new(await ListAsync(client, connection.ServerId, timeout.Token));
        }
        catch (Exception ex) when (IsExpected(ex, ct)) { return new([], Failure(ex)); }
    }

    public async Task<McpCallResponse> CallAsync(McpCallRequest request, CancellationToken ct)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(request.Binding);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var connection = await settings.GetMcpConnectionAsync(request.Binding.ServerId, timeout.Token);
            if (connection.ServerId != request.Binding.ServerId) throw new McpPolicyException("MCP runtime configuration does not match the requested server.");
            var approved = connection.Tools.SingleOrDefault(x => x.Approved && x.Name == request.Binding.ToolName
                && x.Revision == request.Binding.Revision && x.RiskLevel == request.RiskLevel);
            if (approved is null) throw new McpPolicyException("The MCP tool is no longer approved. Reload its configuration.");
            using var http = CreateHttpClient(connection);
            await using var client = await ConnectAsync(connection, http, timeout.Token);
            var current = (await ListAsync(client, connection.ServerId, timeout.Token)).SingleOrDefault(x => x.Name == approved.Name);
            if (current?.Revision != approved.Revision)
                throw new McpPolicyException("The MCP tool definition changed. Discover and approve it again.");
            var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(request.ArgumentsJson)
                ?? throw new JsonException();
            var result = await client.CallToolAsync(approved.Name, arguments, cancellationToken: timeout.Token);
            if (result.Content.Any(block => block is not TextContentBlock))
                throw new McpException("Only text and structured MCP results are supported.");
            var json = JsonSerializer.Serialize(new
            {
                isError = result.IsError == true,
                structuredContent = result.StructuredContent,
                content = result.Content.OfType<TextContentBlock>().Select(x => x.Text).ToArray()
            }, McpJson.Options);
            return new(json, result.IsError == true);
        }
        catch (Exception ex) when (IsExpected(ex, ct)) { return new(null, Failure: Failure(ex)); }
    }

    private HttpClient CreateHttpClient(McpRuntimeConnection connection)
    {
        if (!connection.Enabled) throw new McpPolicyException("The MCP server is disabled.");
        if (connection.Transport != "streamableHttp")
            throw new McpPolicyException("This MCP transport is not executable. Use Streamable HTTP.");
        if (connection.HasUnsupportedConfiguration)
            throw new McpPolicyException("MCP authentication and additional configuration are not supported in this version.");
        var (target, allowPrivate) = ValidateTarget(connection.Url, configuration);
        var upstream = outbound.Create(target, allowPrivate, TimeSpan.FromSeconds(15));
        return new HttpClient(new McpBoundedHttpHandler(upstream, target), disposeHandler: true)
        { Timeout = TimeSpan.FromSeconds(15) };
    }

    public static (Uri Target, bool AllowPrivate) ValidateTarget(string? url, IConfiguration configuration)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target)
            || (target.Scheme != "https" && target.Scheme != "http")
            || target.UserInfo.Length > 0 || target.Query.Length > 0 || target.Fragment.Length > 0)
            throw new McpPolicyException("The MCP endpoint must be an HTTP(S) URL without credentials, query or fragment.");
        var allowed = configuration.GetSection("OpenParrot:Mcp:AllowedPrivateEndpoints").GetChildren()
            .Select(x => x.Value).Any(x => Uri.TryCreate(x, UriKind.Absolute, out var configured) && configured == target);
        if (target.Scheme != "https" && !allowed)
            throw new McpPolicyException("HTTP MCP endpoints require an exact operator network allowlist entry.");
        return (target, allowed);
    }

    private static Task<McpClient> ConnectAsync(McpRuntimeConnection connection, HttpClient http, CancellationToken ct) =>
        McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(connection.Url!), TransportMode = HttpTransportMode.StreamableHttp,
            ConnectionTimeout = TimeSpan.FromSeconds(10)
        }, http, ownsHttpClient: false), cancellationToken: ct);

    private static async Task<IReadOnlyList<McpToolRecord>> ListAsync(McpClient client, string serverId, CancellationToken ct)
    {
        var tools = new List<McpToolRecord>();
        string? cursor = null;
        for (var page = 0; page < 10; page++)
        {
            var result = await client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, ct);
            foreach (var tool in result.Tools)
            {
                if (tools.Count >= 100 || !ToolNamePattern().IsMatch(tool.Name)
                    || tool.InputSchema.ValueKind != JsonValueKind.Object)
                    throw new McpException("The MCP tool catalog is invalid or exceeds its limit.");
                var modelName = $"mcp_{serverId.Replace('-', '_').Replace('.', '_')}_{tool.Name.Replace('-', '_').Replace('.', '_')}";
                if (modelName.Length > 64 || !ToolNamePattern().IsMatch(modelName)
                    || tools.Any(x => string.Equals(x.ModelName, modelName, StringComparison.OrdinalIgnoreCase)))
                    throw new McpException("The MCP tool catalog contains unsupported or conflicting names.");
                var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(tool))));
                tools.Add(new(tool.Name, modelName, tool.Description ?? tool.Name, tool.InputSchema.GetRawText(), revision));
            }
            cursor = result.NextCursor;
            if (string.IsNullOrEmpty(cursor)) return tools;
        }
        throw new McpException("The MCP tool catalog exceeds its page limit.");
    }

    private static bool IsExpected(Exception ex, CancellationToken ct) =>
        ex is McpException or McpPolicyException or EgressOperationException or HttpRequestException or IOException or JsonException
            or ArgumentException or InvalidOperationException or NotSupportedException
        || ex is OperationCanceledException && !ct.IsCancellationRequested;

    private static EgressFailure Failure(Exception ex) => ex switch
    {
        McpPolicyException => new("mcp_policy_denied", EgressFailureKind.Policy, ex.Message),
        OperationCanceledException => new("mcp_timeout", EgressFailureKind.Availability, "The MCP server timed out."),
        EgressOperationException e => e.Failure,
        _ => new("mcp_unavailable", EgressFailureKind.Response, "The MCP server returned an invalid response or is unavailable.")
    };

    [GeneratedRegex("\\A[A-Za-z0-9_.-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ToolNamePattern();
}

public sealed class McpPolicyException(string message) : Exception(message);
