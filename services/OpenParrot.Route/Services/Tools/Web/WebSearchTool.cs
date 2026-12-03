using OpenParrot.Shared.Security;
using System.Net.Http.Json;
using System.Text.Json;
using OpenParrot.Route.Llm;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.External;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Route.Services.Tools.Workspace;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Web;

/// <summary>
/// Internal record passed from the dispatcher to the per-provider strategies.
/// Owned by the dispatcher; populated from the parsed JSON arguments + the
/// settings-derived <c>WebSearchRuntimeSettingsRecord</c>.
/// </summary>
public sealed record WebSearchArguments(string Query, int? MaxResults, string? SearchDepth, bool? IncludeAnswer);

public interface IWebSearchProvider
{
    string ProviderName { get; }

    Task<string> SearchAsync(ToolContext context, WebSearchArguments arguments, CancellationToken cancellationToken);
}

public sealed class WebSearchTool : IBuiltinTool
{
    private readonly RouteSettingsClient _settingsClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IToolRegistry _toolRegistry;
    private readonly IToolArgumentValidator _toolArgumentValidator;
    private readonly IToolPolicyService _toolPolicyService;
    private readonly IExternalToolRunner _externalToolRunner;
    private readonly IConfiguration _config;
    private readonly RouteEgressClient _egressClient;

    public WebSearchTool(
        RouteSettingsClient settingsClient,
        IHttpClientFactory httpClientFactory,
        IToolRegistry toolRegistry,
        IToolArgumentValidator toolArgumentValidator,
        IToolPolicyService toolPolicyService,
        IExternalToolRunner externalToolRunner,
        IConfiguration config)
    {
        _settingsClient = settingsClient;
        _httpClientFactory = httpClientFactory;
        _toolRegistry = toolRegistry;
        _toolArgumentValidator = toolArgumentValidator;
        _toolPolicyService = toolPolicyService;
        _externalToolRunner = externalToolRunner;
        _config = config;
        _egressClient = new RouteEgressClient(config, httpClientFactory);
    }

    public string Name => "web_search";

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var arguments = WebSearchArgumentParser.Parse(context.ArgumentsJson);
        var settings = _settingsClient.GetWebSearchRuntime();
        if (settings is null || settings.Provider == WebSearchProviderKind.Disabled)
        {
            throw new ToolTerminalException(
                "web_search_not_configured",
                ToolExecutionFailureKind.Configuration,
                "Web search provider is not configured.");
        }

        if (settings.Provider == WebSearchProviderKind.ExternalTool && !NativeExternalTools.IsAvailable)
            throw new ToolTerminalException(NativeExternalTools.ErrorCode,
                ToolExecutionFailureKind.PolicyDenied, NativeExternalTools.Message);

        IWebSearchProvider provider = settings.Provider switch
        {
            WebSearchProviderKind.Google => new GoogleSearchProvider(_egressClient),
            WebSearchProviderKind.Tavily => new TavilySearchProvider(_egressClient),
            WebSearchProviderKind.ExternalTool when NativeExternalTools.IsAvailable => new ExternalToolSearchProvider(_settingsClient, _httpClientFactory, _toolRegistry, _toolArgumentValidator, _toolPolicyService, _externalToolRunner),
            _ => throw new ToolTerminalException(
                "web_search_provider_unsupported",
                ToolExecutionFailureKind.Configuration,
                "The configured web search provider is unsupported.")
        };
        return await provider.SearchAsync(context, arguments, cancellationToken);
    }
}

internal static class WebSearchArgumentParser
{
    public static WebSearchArguments Parse(string argumentsJson)
    {
        using var args = JsonArgs.Open(argumentsJson);
        var query = args.GetStringOrDefault("query");
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ToolUsageException(
                "query_blank",
                ToolExecutionFailureKind.InvalidArguments,
                "The query argument must not be blank.",
                argumentPath: "query",
                recoveryHint: "Provide a specific non-blank web search query.");
        }

        var maxResults = args.GetIntOrDefault("maxResults", 0);
        var searchDepth = args.GetStringOrDefault("searchDepth");
        var includeAnswer = args.TryGetElement("includeAnswer", out var incEl) && (incEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            ? (bool?)incEl.GetBoolean()
            : null;

        return new WebSearchArguments(
            query.Trim(),
            maxResults > 0 ? Math.Clamp(maxResults, 1, 20) : null,
            searchDepth,
            includeAnswer);
    }
}

internal sealed class GoogleSearchProvider : IWebSearchProvider
{
    private readonly RouteEgressClient _egressClient;

    public GoogleSearchProvider(RouteEgressClient egressClient)
    {
        _egressClient = egressClient;
    }

    public string ProviderName => "google";

    public async Task<string> SearchAsync(ToolContext context, WebSearchArguments arguments, CancellationToken cancellationToken)
    {
        var response = await _egressClient.SearchAsync(
            new EgressWebSearchRequest(
                arguments.Query,
                arguments.MaxResults,
                arguments.SearchDepth,
                arguments.IncludeAnswer),
            cancellationToken);
        if (response.Failure is { } failure)
        {
            throw new ToolTerminalException(
                failure.Code,
                MapFailureKind(failure.Kind),
                failure.Message);
        }
        return response.ResultJson
            ?? throw new ToolTerminalException(
                "web_search_response_empty",
                ToolExecutionFailureKind.Upstream,
                "The search provider returned an empty response.");
    }

    private static ToolExecutionFailureKind MapFailureKind(EgressFailureKind kind) => kind switch
    {
        EgressFailureKind.Configuration => ToolExecutionFailureKind.Configuration,
        EgressFailureKind.Policy => ToolExecutionFailureKind.PolicyDenied,
        EgressFailureKind.Availability => ToolExecutionFailureKind.Transient,
        _ => ToolExecutionFailureKind.Upstream
    };
}

internal sealed class TavilySearchProvider : IWebSearchProvider
{
    private readonly RouteEgressClient _egressClient;

    public TavilySearchProvider(RouteEgressClient egressClient)
    {
        _egressClient = egressClient;
    }

    public string ProviderName => "tavily";

    public async Task<string> SearchAsync(ToolContext context, WebSearchArguments arguments, CancellationToken cancellationToken)
    {
        var response = await _egressClient.SearchAsync(
            new EgressWebSearchRequest(
                arguments.Query,
                arguments.MaxResults,
                arguments.SearchDepth,
                arguments.IncludeAnswer),
            cancellationToken);
        if (response.Failure is { } failure)
        {
            throw new ToolTerminalException(
                failure.Code,
                failure.Kind switch
                {
                    EgressFailureKind.Configuration => ToolExecutionFailureKind.Configuration,
                    EgressFailureKind.Policy => ToolExecutionFailureKind.PolicyDenied,
                    EgressFailureKind.Availability => ToolExecutionFailureKind.Transient,
                    _ => ToolExecutionFailureKind.Upstream
                },
                failure.Message);
        }
        return response.ResultJson
            ?? throw new ToolTerminalException(
                "web_search_response_empty",
                ToolExecutionFailureKind.Upstream,
                "The search provider returned an empty response.");
    }
}

internal sealed class ExternalToolSearchProvider : IWebSearchProvider
{
    private readonly RouteSettingsClient _settingsClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IToolRegistry _toolRegistry;
    private readonly IToolArgumentValidator _toolArgumentValidator;
    private readonly IToolPolicyService _toolPolicyService;
    private readonly IExternalToolRunner _externalToolRunner;

    public ExternalToolSearchProvider(
        RouteSettingsClient settingsClient,
        IHttpClientFactory httpClientFactory,
        IToolRegistry toolRegistry,
        IToolArgumentValidator toolArgumentValidator,
        IToolPolicyService toolPolicyService,
        IExternalToolRunner externalToolRunner)
    {
        _settingsClient = settingsClient;
        _httpClientFactory = httpClientFactory;
        _toolRegistry = toolRegistry;
        _toolArgumentValidator = toolArgumentValidator;
        _toolPolicyService = toolPolicyService;
        _externalToolRunner = externalToolRunner;
    }

    public string ProviderName => "external";

    public async Task<string> SearchAsync(ToolContext context, WebSearchArguments arguments, CancellationToken cancellationToken)
    {
        var settings = _settingsClient.GetWebSearchRuntime()!;
        var toolName = settings.ExternalToolName?.Trim();
        if (string.IsNullOrWhiteSpace(toolName))
        {
            throw new ToolTerminalException(
                "external_web_search_not_configured",
                ToolExecutionFailureKind.Configuration,
                "The external web search tool is not configured.");
        }

        if (!toolName.StartsWith("web_search_", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("External web search tools must use a name that starts with 'web_search_'.");
        }

        var request = new ToolExecutionRequest(
            AgentId: context.AgentId,
            Channel: context.Channel,
            RunId: context.RunId,
            ToolCallId: context.ToolCallId,
            ToolName: context.Tool.Name,
            ArgumentsJson: context.ArgumentsJson,
            UserId: context.UserId,
            WorkflowPlanId: context.WorkflowPlanId,
            WorkflowNodeId: context.WorkflowNodeId,
            CorrelationId: context.CorrelationId,
            JobId: context.JobId,
            DelegationOwnerAgentId: context.DelegationOwnerAgentId,
            RequestMessage: context.RequestMessage,
            SuppressUserVisibleOutput: context.SuppressUserVisibleOutput,
            LoadConversationHistory: context.LoadConversationHistory,
            WorkflowArtifactPlanId: context.WorkflowArtifactPlanId,
            WorkflowArtifactNodeId: context.WorkflowArtifactNodeId);

        if (_toolRegistry.GetTool(request.AgentId, context.Tool.Name) is null)
        {
            throw new InvalidOperationException($"Tool '{context.Tool.Name}' is not allowed for agent '{request.AgentId}'.");
        }

        var tool = _toolRegistry.GetRegisteredTool(request.AgentId, toolName)
            ?? throw new InvalidOperationException($"External web search tool '{toolName}' is not registered or not allowed for the agent.");
        if (!tool.IsExternal())
        {
            throw new InvalidOperationException($"External web search tool '{toolName}' must be an external tool.");
        }

        var externalArgumentsJson = BuildExternalWebSearchArguments(tool, arguments, settings);
        var validation = _toolArgumentValidator.Validate(tool, externalArgumentsJson);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(validation.Error ?? $"Arguments are invalid for external web search tool '{toolName}'.");
        }

        var blocked = _toolPolicyService.EvaluateTool(request.AgentId, request.Channel, context.AgentConfig, tool);
        if (blocked is not null)
        {
            throw new InvalidOperationException(blocked.Reason);
        }

        var externalRequest = request with { ToolName = toolName, ArgumentsJson = externalArgumentsJson };
        var externalResult = await _externalToolRunner.RunAsync(externalRequest, tool, cancellationToken);
        if (!externalResult.Success)
        {
            throw new InvalidOperationException(externalResult.Error ?? $"External web search tool '{toolName}' failed.");
        }

        using var document = JsonDocument.Parse(externalResult.ResultJson);
        var root = document.RootElement;
        var stdout = root.TryGetProperty("stdout", out var stdoutElement) ? stdoutElement.GetString() : null;
        JsonElement? parsedStdout = null;
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            try
            {
                using var stdoutDocument = JsonDocument.Parse(stdout);
                parsedStdout = stdoutDocument.RootElement.Clone();
            }
            catch (JsonException)
            {
                parsedStdout = null;
            }
        }

        return JsonSerializer.Serialize(new
        {
            provider = "external",
            toolName,
            query = arguments.Query,
            result = parsedStdout,
            stdout = parsedStdout is null ? stdout : null
        });
    }

    private static string BuildExternalWebSearchArguments(OpenParrot.Shared.Llm.ToolDefinition tool, WebSearchArguments arguments, WebSearchRuntimeSettingsRecord settings)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["query"] = arguments.Query
        };

        var maxResults = arguments.MaxResults ?? settings.MaxResults;
        var searchDepth = arguments.SearchDepth ?? settings.SearchDepth;
        var includeAnswer = arguments.IncludeAnswer ?? settings.IncludeAnswer;
        var supportedProperties = GetTopLevelSchemaProperties(tool.GetRequiredParametersSchema());

        if (supportedProperties.Count == 0 || supportedProperties.Contains("maxResults"))
        {
            values["maxResults"] = maxResults;
        }
        else if (supportedProperties.Contains("count"))
        {
            values["count"] = maxResults;
        }

        if (supportedProperties.Count == 0 || supportedProperties.Contains("searchDepth"))
        {
            values["searchDepth"] = searchDepth;
        }

        if (supportedProperties.Count == 0 || supportedProperties.Contains("includeAnswer"))
        {
            values["includeAnswer"] = includeAnswer;
        }

        return JsonSerializer.Serialize(values);
    }

    private static HashSet<string> GetTopLevelSchemaProperties(string jsonSchema)
    {
        try
        {
            using var document = JsonDocument.Parse(jsonSchema);
            if (!document.RootElement.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in properties.EnumerateObject())
            {
                names.Add(property.Name);
            }

            return names;
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>
/// Static host accessors retained for backwards compatibility with older
/// test fixtures that reference the type names. All actual wiring is now
/// done via constructor parameters on the providers.
/// </summary>
internal static class WebSearchHostConfigAccessor
{
    public static IConfiguration? Current { get; set; }
}
