using System.Text;
using System.Text.Json;
using OpenParrot.Route.Services.Tools.Dispatch;
using OpenParrot.Route.Services.Tools.Infrastructure;
using OpenParrot.Shared.Contracts;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Settings;

public abstract class SettingsReadToolBase : IBuiltinTool
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;

    protected SettingsReadToolBase(IHttpClientFactory httpClientFactory, IConfiguration config)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
    }

    public abstract string Name { get; }

    protected abstract string ResourceType { get; }

    public async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var argumentsJson = AddResourceType(context.ArgumentsJson, ResourceType);
        var arguments = JsonSerializer.Deserialize<SettingsReadRequest>(argumentsJson, JsonOptionsSource.Web)
            ?? throw new InvalidOperationException("Tool arguments are invalid.");
        var client = _httpClientFactory.CreateClient(OpenParrot.Shared.Security.OpenParrotSecurity.InternalClientName);
        return ResourceType switch
        {
            "agent_config" => await SettingsTools.ReadAgentConfigAsync(context.AgentId, context.AgentConfig, arguments, client, _config, cancellationToken),
            "agent_markdown" => await SettingsTools.ReadAgentMarkdownAsync(context.AgentId, context.AgentConfig, arguments, client, _config, cancellationToken),
            "memory" => await SettingsTools.ReadMemoryAsync(context.AgentId, context.UserId, context.AgentConfig, arguments, client, _config, cancellationToken),
            "job" => await SettingsTools.ReadJobsStructuredAsync(context.AgentId, context.UserId, context.AgentConfig, arguments, client, _config, cancellationToken),
            "skill" => await SettingsTools.ReadSkillAsync(context.AgentId, context.UserId, context.AgentConfig, arguments, client, _config, cancellationToken),
            "tool_definition" => await SettingsTools.ReadToolDefinitionAsync(arguments, client, _config, cancellationToken),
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
}

public sealed class SettingsAgentConfigReadTool : SettingsReadToolBase
{
    public SettingsAgentConfigReadTool(IHttpClientFactory httpClientFactory, IConfiguration config)
        : base(httpClientFactory, config) { }
    public override string Name => "settings_agent_config_read";
    protected override string ResourceType => "agent_config";
}

public sealed class SettingsAgentMarkdownReadTool : SettingsReadToolBase
{
    public SettingsAgentMarkdownReadTool(IHttpClientFactory httpClientFactory, IConfiguration config)
        : base(httpClientFactory, config) { }
    public override string Name => "settings_agent_instructions_read";
    protected override string ResourceType => "agent_markdown";
}

public sealed class SettingsMemoryReadTool : SettingsReadToolBase
{
    public SettingsMemoryReadTool(IHttpClientFactory httpClientFactory, IConfiguration config)
        : base(httpClientFactory, config) { }
    public override string Name => "settings_memory_read";
    protected override string ResourceType => "memory";
}

public sealed class SettingsJobReadTool : SettingsReadToolBase
{
    public SettingsJobReadTool(IHttpClientFactory httpClientFactory, IConfiguration config)
        : base(httpClientFactory, config) { }
    public override string Name => "settings_job_read";
    protected override string ResourceType => "job";
}

public sealed class SettingsSkillReadTool : SettingsReadToolBase
{
    public SettingsSkillReadTool(IHttpClientFactory httpClientFactory, IConfiguration config)
        : base(httpClientFactory, config) { }
    public override string Name => "settings_skill_read";
    protected override string ResourceType => "skill";
}

public sealed class SettingsToolDefinitionReadTool : SettingsReadToolBase
{
    public SettingsToolDefinitionReadTool(IHttpClientFactory httpClientFactory, IConfiguration config)
        : base(httpClientFactory, config) { }
    public override string Name => "settings_tool_definition_read";
    protected override string ResourceType => "tool_definition";
}
