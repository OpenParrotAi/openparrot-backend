using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ToolRegistryTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void BuiltInCatalog_UsesProviderNeutralWebSearchName()
    {
        var tools = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary();

        Assert.True(tools.ContainsKey("web_search"));
        Assert.False(tools.ContainsKey("web_search_google"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("vault_read_canvas")]
    public void ListToolsForAgent_ReturnsOnlyAllowlistedBuiltIns_WhenSettingsIsDisabled(string unknownName)
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:CommandsRoot"] = Path.Combine(root, "tools"),
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Agents:jarvis:ToolAllowlist"] = $"clock,web_fetch,{unknownName}"
                })
                .Build();

            var settingsClient = CreateDisabledSettingsClient(config);
            var agentRuntimeConfigResolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, settingsClient);
            var registry = new FileBasedToolRegistry(config, agentRuntimeConfigResolver, settingsClient, NullLogger<FileBasedToolRegistry>.Instance);

            var tools = registry.ListToolsForAgent("jarvis");
            var unknown = registry.GetUnknownAllowedTools("jarvis");

            var names = tools.Select(x => x.Name).ToHashSet();
            Assert.Contains("clock", names);
            Assert.Contains("web_fetch", names);
            Assert.Contains("user_question", names);
            Assert.Contains("settings_skill_read", names);
            Assert.Equal(4, names.Count);
            Assert.Equal([unknownName], unknown);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_AlwaysOnUserQuestionToolIsOffered_WhenNoAllowlistIsConfigured()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:CommandsRoot"] = Path.Combine(root, "tools"),
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                })
                .Build();

            var settingsClient = CreateDisabledSettingsClient(config);
            var agentRuntimeConfigResolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, settingsClient);
            var registry = new FileBasedToolRegistry(config, agentRuntimeConfigResolver, settingsClient, NullLogger<FileBasedToolRegistry>.Instance);

            var tools = registry.ListToolsForAgent("jarvis");
            Assert.Equal(["user_question", "settings_skill_read"], tools.Select(t => t.Name).ToArray());
            Assert.Empty(registry.GetUnknownAllowedTools("jarvis"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_AlwaysOnUserQuestionToolIsAddedOnTopOfNormalAllowlist()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:CommandsRoot"] = Path.Combine(root, "tools"),
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Agents:jarvis:ToolAllowlist"] = "clock"
                })
                .Build();

            var settingsClient = CreateDisabledSettingsClient(config);
            var agentRuntimeConfigResolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, settingsClient);
            var registry = new FileBasedToolRegistry(config, agentRuntimeConfigResolver, settingsClient, NullLogger<FileBasedToolRegistry>.Instance);

            var tools = registry.ListToolsForAgent("jarvis").Select(t => t.Name).ToHashSet();
            Assert.Contains("clock", tools);
            Assert.Contains("user_question", tools);
            Assert.DoesNotContain("web_fetch", tools);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("file_write", "vault_write_file")]
    [InlineData("file_read", "vault_read_file")]
    [InlineData("file_*", "vault_write_file")]
    [InlineData("file_*", "vault_read_file")]
    public void ListToolsForAgent_AddsPersonalVaultSuccessors(string allowlist, string expectedSuccessor)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:ToolAllowlist"] = allowlist
            })
            .Build();

        var settingsClient = CreateDisabledSettingsClient(config);
        var resolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, settingsClient);
        var registry = new FileBasedToolRegistry(config, resolver, settingsClient, NullLogger<FileBasedToolRegistry>.Instance);

        var tools = registry.ListToolsForAgent("jarvis").Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains(expectedSuccessor, tools);
    }

    [Fact]
    public void ListToolsForAgent_UsesSettingsBackedTools_WhenSettingsIsEnabled()
    {
        var root = CreateCommandsRootWithScript();

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("clock", "echo_json"),
                [
                    new ToolDefinition(
                        "echo_json",
                        "Echoes a message.",
                        null,
                        "external",
                        1000,
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{\"message\":{\"type\":\"string\"}},\"required\":[\"message\"],\"additionalProperties\":false}",
                            Arguments: ["{{message}}"],
                            Runner: "sh"))]);

            var tools = registry.ListToolsForAgent("jarvis");

            var names = tools.Select(x => x.Name).ToHashSet();
            Assert.Contains("clock", names);
            Assert.DoesNotContain("echo_json", names);
            Assert.Contains("user_question", names);
            Assert.Contains("settings_skill_read", names);
            Assert.Equal(3, names.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_FiltersToolsByAllowedAgents_FromSettings()
    {
        var root = CreateCommandsRootWithScript();

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("echo_json", "other_tool"),
                [
                    new ToolDefinition(
                        "echo_json",
                        "Echoes a message.",
                        null,
                        "external",
                        1000,
                        AllowedAgents: ["jarvis"],
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                            Runner: "sh")),
                    new ToolDefinition(
                        "other_tool",
                        "Blocked for this agent.",
                        null,
                        "external",
                        1000,
                        AllowedAgents: ["other-agent"],
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                            Runner: "sh"))]);

            var tools = registry.ListToolsForAgent("jarvis");
            var names = tools.Select(x => x.Name).ToHashSet();
            Assert.DoesNotContain("echo_json", names);
            Assert.Contains("user_question", names);
            Assert.Contains("settings_skill_read", names);
            Assert.DoesNotContain("other_tool", names);
            Assert.Equal(2, names.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GetRegisteredTool_RejectsNativeHelper_WithoutDirectAllowlistEntry()
    {
        var root = CreateCommandsRootWithScript();

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("web_search"),
                [
                    new ToolDefinition(
                        "web_search_brave",
                        "Brave helper.",
                        null,
                        "external",
                        1000,
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}},\"required\":[\"query\"],\"additionalProperties\":false}",
                            Runner: "sh"))]);

            Assert.Null(registry.GetTool("jarvis", "web_search_brave"));
            Assert.Null(registry.GetRegisteredTool("jarvis", "web_search_brave"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GetRegisteredTool_StillHonorsAllowedAgents()
    {
        var root = CreateCommandsRootWithScript();

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("web_search"),
                [
                    new ToolDefinition(
                        "web_search_brave",
                        "Brave helper.",
                        null,
                        "external",
                        1000,
                        AllowedAgents: ["other-agent"],
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}},\"required\":[\"query\"],\"additionalProperties\":false}",
                            Runner: "sh"))]);

            Assert.Null(registry.GetRegisteredTool("jarvis", "web_search_brave"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_RejectsExternalTool_WhenCommandExistsUnderCommandsRoot_FromSettings()
    {
        var root = CreateCommandsRootWithScript();

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("echo_json"),
                [
                    new ToolDefinition(
                        "echo_json",
                        "Echoes a message.",
                        null,
                        "external",
                        1000,
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{\"message\":{\"type\":\"string\"}},\"required\":[\"message\"],\"additionalProperties\":false}",
                            Arguments: ["{{message}}"],
                            Runner: "sh"))]);

            Assert.DoesNotContain(registry.ListToolsForAgent("jarvis"), tool => tool.Name == "echo_json");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_IgnoresExternalTool_WithInvalidArgumentEnvironmentVariableName_FromSettings()
    {
        var root = CreateCommandsRootWithScript();

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("echo_json"),
                [
                    new ToolDefinition(
                        "echo_json",
                        "Echoes a message.",
                        null,
                        "external",
                        1000,
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{\"message\":{\"type\":\"string\"}},\"required\":[\"message\"],\"additionalProperties\":false}",
                            Arguments: ["{{message}}"],
                            Runner: "sh",
                            ArgumentEnvironmentVariables: new Dictionary<string, string>
                            {
                                ["BAD-NAME"] = "message"
                            }))]);

            var names = registry.ListToolsForAgent("jarvis").Select(t => t.Name).ToHashSet();
            Assert.DoesNotContain("echo_json", names);
            Assert.Contains("user_question", names);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_IgnoresExternalTool_WithWritableDirectoryOutsideWorkspaceRoot_FromSettings()
    {
        var root = CreateCommandsRootWithScript();

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("echo_json"),
                [
                    new ToolDefinition(
                        "echo_json",
                        "Echoes a message.",
                        null,
                        "external",
                        1000,
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{\"message\":{\"type\":\"string\"}},\"required\":[\"message\"],\"additionalProperties\":false}",
                            Runner: "sh",
                            WritableDirectory: "../escape"))]);

            var names = registry.ListToolsForAgent("jarvis").Select(t => t.Name).ToHashSet();
            Assert.DoesNotContain("echo_json", names);
            Assert.Contains("user_question", names);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_RejectsExternalTool_WithAdditionalReadOnlyDirectoriesInsideWorkspaceRoot_FromSettings()
    {
        var root = CreateCommandsRootWithScript();
        Directory.CreateDirectory(Path.Combine(root, "tool-data"));

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("echo_json"),
                [
                    new ToolDefinition(
                        "echo_json",
                        "Echoes a message.",
                        null,
                        "external",
                        1000,
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{\"message\":{\"type\":\"string\"}},\"required\":[\"message\"],\"additionalProperties\":false}",
                            Runner: "sh",
                            ReadOnlyDirectories: ["tool-data"]))]);

            Assert.DoesNotContain(registry.ListToolsForAgent("jarvis"), tool => tool.Name == "echo_json");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_IgnoresExternalTool_WhenRunnerIsBlockedByConfiguration_FromSettings()
    {
        var root = CreateCommandsRootWithScript();

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("echo_json"),
                [
                    new ToolDefinition(
                        "echo_json",
                        "Echoes a message.",
                        null,
                        "external",
                        1000,
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                            Runner: "sh"))],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:AllowedRunners"] = "exec"
                });

            var names = registry.ListToolsForAgent("jarvis").Select(t => t.Name).ToHashSet();
            Assert.DoesNotContain("echo_json", names);
            Assert.Contains("user_question", names);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_IgnoresSettingsExternalToolsByDefault()
    {
        var root = CreateCommandsRootWithScript();

        try
        {
            var registry = CreateSettingsBackedRegistry(
                root,
                CreateAgent("echo_json"),
                [
                    new ToolDefinition(
                        "echo_json",
                        "Echoes a message.",
                        null,
                        "external",
                        1000,
                        Command: new ExternalToolCommand(
                            Path: "echo_json.sh",
                            ParametersSchema: "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                            Runner: "sh"))
                ],
                settingsExternalToolsEnabled: null);

            var names = registry.ListToolsForAgent("jarvis").Select(t => t.Name).ToHashSet();
            Assert.DoesNotContain("echo_json", names);
            Assert.Contains("user_question", names);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ListToolsForAgent_ExpandsSettingsWildcardPattern()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:ToolAllowlist"] = "settings_*_read"
            })
            .Build();

        var settingsClient = CreateDisabledSettingsClient(config);
        var resolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, settingsClient);
        var registry = new FileBasedToolRegistry(config, resolver, settingsClient, NullLogger<FileBasedToolRegistry>.Instance);

        var tools = registry.ListToolsForAgent("jarvis").Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("settings_skill_read", tools);
        Assert.Contains("settings_job_read", tools);
        Assert.Contains("settings_agent_config_read", tools);
        Assert.Contains("settings_agent_instructions_read", tools);
        Assert.Contains("settings_memory_read", tools);
        Assert.Contains("settings_tool_definition_read", tools);
        Assert.DoesNotContain("settings_skill_write", tools);
    }

    [Fact]
    public void ListToolsForAgent_ExpandsSettingsStarPattern_ToAllSettingsTools()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:ToolAllowlist"] = "settings_*"
            })
            .Build();

        var settingsClient = CreateDisabledSettingsClient(config);
        var resolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, settingsClient);
        var registry = new FileBasedToolRegistry(config, resolver, settingsClient, NullLogger<FileBasedToolRegistry>.Instance);

        var tools = registry.ListToolsForAgent("jarvis").Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("settings_skill_read", tools);
        Assert.Contains("settings_skill_write", tools);
        Assert.Contains("settings_job_read", tools);
        Assert.Contains("settings_job_write", tools);
    }

    [Fact]
    public void ListToolsForAgent_RejectsSignedCommandEvenWhenEnabled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-signed-route-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var definition = new ToolDefinition(
                "signed_echo", "Signed test command.", null, "external", 1000,
                Command: new ExternalToolCommand(
                    "files/signed-echo/echo.sh", "{\"type\":\"object\"}",
                    Runner: "sh", Sandbox: ExternalToolSandboxMode.GVisor));
            var registry = CreateSettingsBackedRegistry(root, CreateAgent("signed_echo"),
                [definition], source: "signed-bundle");

            Assert.DoesNotContain(registry.ListToolsForAgent("jarvis"), tool => tool.Name == "signed_echo");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void GetAllowlistDiagnostics_ReportsUnmatchedPatternsAndUnknownLiteralsSeparately()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:ToolAllowlist"] = "settings_*_read,clock,no_such_tool"
            })
            .Build();

        var settingsClient = CreateDisabledSettingsClient(config);
        var resolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, settingsClient);
        var registry = new FileBasedToolRegistry(config, resolver, settingsClient, NullLogger<FileBasedToolRegistry>.Instance);

        var diagnostics = registry.GetAllowlistDiagnostics("jarvis");

        Assert.Empty(diagnostics.UnmatchedPatterns);
        Assert.Equal(new[] { "no_such_tool" }, diagnostics.UnknownLiteralNames);
    }

    [Fact]
    public void GetAllowlistDiagnostics_ReportsPatternsThatMatchNothing()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:ToolAllowlist"] = "no_such_*,clock,also_missing"
            })
            .Build();

        var settingsClient = CreateDisabledSettingsClient(config);
        var resolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, settingsClient);
        var registry = new FileBasedToolRegistry(config, resolver, settingsClient, NullLogger<FileBasedToolRegistry>.Instance);

        var diagnostics = registry.GetAllowlistDiagnostics("jarvis");

        Assert.Equal(new[] { "no_such_*" }, diagnostics.UnmatchedPatterns);
        Assert.Equal(new[] { "also_missing" }, diagnostics.UnknownLiteralNames);
    }

    private static string CreateCommandsRootWithScript()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-external-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "tools"));
        File.WriteAllText(Path.Combine(root, "tools", "echo_json.sh"), "#!/bin/sh\nprintf 'ok'\n");
        return root;
    }

    private static AgentConfiguration CreateAgent(params string[] toolAllowlist)
    {
        return new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "tooling",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow,
            ToolAllowlist: toolAllowlist,
            MaxToolIterations: 3);
    }

    private static FileBasedToolRegistry CreateSettingsBackedRegistry(
        string root,
        AgentConfiguration agent,
        IReadOnlyList<ToolDefinition> tools,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        string? settingsExternalToolsEnabled = "true",
        string source = "settings")
    {
        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
            ["OpenParrot:Tools:CommandsRoot"] = Path.Combine(root, "tools"),
            ["OpenParrot:Tools:WorkspaceRoot"] = root
        };

        if (settingsExternalToolsEnabled is not null)
        {
            settings["OpenParrot:Tools:AllowSettingsExternalTools"] = settingsExternalToolsEnabled;
        }

        if (extraSettings is not null)
        {
            foreach (var pair in extraSettings)
            {
                settings[pair.Key] = pair.Value;
            }
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var settingsClient = CreateEnabledSettingsClient(config, agent, tools, source);
        var agentRuntimeConfigResolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, settingsClient);
        return new FileBasedToolRegistry(config, agentRuntimeConfigResolver, settingsClient, NullLogger<FileBasedToolRegistry>.Instance);
    }

    private static RouteSettingsClient CreateDisabledSettingsClient(IConfiguration config)
    {
        return new RouteSettingsClient(config, new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), NullLogger<RouteSettingsClient>.Instance);
    }

    private static RouteSettingsClient CreateEnabledSettingsClient(IConfiguration config, AgentConfiguration agent, IReadOnlyList<ToolDefinition> tools, string source = "settings")
    {
        return new RouteSettingsClient(
            config,
            new StubHttpClientFactory(request =>
            {
                if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis/runtime")
                {
                    return JsonResponse(new AgentRuntimeSettingsDocument(
                        Agent: agent,
                        Workspace: new WorkspaceAgentSettingsRecord(string.Empty, DateTimeOffset.UtcNow),
                        MarkdownDocument: null,
                        Jobs: [],
                        Skills: [],
                        Tools: tools.Select(tool => ToToolRecord(tool, source)).ToArray()));
                }

                if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/tools")
                {
                    return JsonResponse(tools.Select(tool => ToToolRecord(tool, source)).ToArray());
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }),
            NullLogger<RouteSettingsClient>.Instance);
    }

    private static ToolRecord ToToolRecord(ToolDefinition definition, string source)
    {
        return new ToolRecord(
            definition.Name,
            definition,
            JsonSerializer.Serialize(definition, JsonOptions),
            DateTimeOffset.UtcNow,
            source,
            source != "signed-bundle");
    }

    private static HttpResponseMessage JsonResponse<T>(T payload)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
    }

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHttpMessageHandler(responseFactory), disposeHandler: true);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responseFactory(request));
        }
    }
}
