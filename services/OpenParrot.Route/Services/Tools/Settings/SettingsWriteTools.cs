using System.Text;
using System.Text.Json;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Settings;

public abstract class SettingsWriteToolBase : IBuiltinTool
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<SettingsWriteToolBase> _logger;

    protected SettingsWriteToolBase(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<SettingsWriteToolBase> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _logger = logger;
    }

    public abstract string Name { get; }

    protected abstract string ResourceType { get; }

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var argumentsJson = AddResourceType(context.ArgumentsJson, ResourceType);
        var arguments = JsonSerializer.Deserialize<SettingsWriteRequest>(argumentsJson, JsonOptionsSource.Web)
            ?? throw new InvalidOperationException("Tool arguments are invalid.");
        EnsureWriteDoesNotUseWildcard(ResourceType, arguments.Name);
        var client = _httpClientFactory.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        return ResourceType switch
        {
            "agent_config" => await SettingsTools.WriteAgentConfigAsync(context.AgentId, context.AgentConfig, arguments, client, _config, cancellationToken),
            "agent_markdown" => await SettingsTools.WriteAgentMarkdownAsync(context.AgentId, context.AgentConfig, arguments, client, _config, cancellationToken),
            "memory" => await SettingsTools.WriteMemoryAsync(context.AgentId, context.UserId, context.AgentConfig, arguments, client, _config, cancellationToken),
            "job" => await SettingsTools.WriteJobsStructuredAsync(context.AgentId, context.UserId, context.AgentConfig, arguments, client, _config, cancellationToken),
            "skill" => await SettingsTools.WriteSkillAsync(context.AgentId, context.UserId, context.AgentConfig, arguments, client, _config, _logger, cancellationToken),
            "tool_definition" => await SettingsTools.WriteToolDefinitionAsync(arguments, client, _config, cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported settings resourceType '{arguments.ResourceType}'.")
        };
    }

    private static string AddResourceType(string argumentsJson, string resourceType)
    {
        using var document = JsonArgs.Parse(argumentsJson);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("resourceType", resourceType);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "resourceType", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void EnsureWriteDoesNotUseWildcard(string resourceType, string? name)
    {
        if (string.Equals(resourceType, "skill", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(name)
            && string.Equals(name.Trim(), "*", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("name '*' is only supported for settings reads and cannot be used for skill writes.");
        }

        if (string.Equals(resourceType, "tool_definition", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(name)
            && string.Equals(name.Trim(), "*", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("name '*' is only supported for settings reads and cannot be used for tool definition writes.");
        }
    }
}

public sealed class SettingsAgentConfigWriteTool : SettingsWriteToolBase
{
    public SettingsAgentConfigWriteTool(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<SettingsAgentConfigWriteTool> logger)
        : base(httpClientFactory, config, logger) { }
    public override string Name => "settings_agent_config_write";
    protected override string ResourceType => "agent_config";
}

public sealed class SettingsAgentMarkdownWriteTool : SettingsWriteToolBase
{
    public SettingsAgentMarkdownWriteTool(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<SettingsAgentMarkdownWriteTool> logger)
        : base(httpClientFactory, config, logger) { }
    public override string Name => "settings_agent_instructions_write";
    protected override string ResourceType => "agent_markdown";
}

public sealed class SettingsMemoryWriteTool : SettingsWriteToolBase
{
    public SettingsMemoryWriteTool(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<SettingsMemoryWriteTool> logger)
        : base(httpClientFactory, config, logger) { }
    public override string Name => "settings_memory_write";
    protected override string ResourceType => "memory";
}

public sealed class SettingsJobWriteTool : SettingsWriteToolBase
{
    public SettingsJobWriteTool(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<SettingsJobWriteTool> logger)
        : base(httpClientFactory, config, logger) { }
    public override string Name => "settings_job_write";
    protected override string ResourceType => "job";
}

public sealed class SettingsSkillWriteTool : SettingsWriteToolBase
{
    public SettingsSkillWriteTool(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<SettingsSkillWriteTool> logger)
        : base(httpClientFactory, config, logger) { }
    public override string Name => "settings_skill_write";
    protected override string ResourceType => "skill";
}

public sealed class SettingsToolDefinitionWriteTool : SettingsWriteToolBase
{
    public SettingsToolDefinitionWriteTool(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<SettingsToolDefinitionWriteTool> logger)
        : base(httpClientFactory, config, logger) { }
    public override string Name => "settings_tool_definition_write";
    protected override string ResourceType => "tool_definition";
}
