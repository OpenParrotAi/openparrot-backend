using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class AgentRuntimeConfigResolverTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void Resolve_UsesStaticDefaults_WithoutLegacyAgentPrompt_WhenNoSettingsRuntimeExists()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:ToolAllowlist"] = "clock,weather,clock",
                ["OpenParrot:Agents:jarvis:SkillAllowlist"] = "slack,slack",
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe,planner,scribe",
                ["OpenParrot:Agents:jarvis:MaxToolIterations"] = "5",
                ["OpenParrot:Agents:jarvis:AllowedToolRiskLevels"] = "low,medium"
            })
            .Build();

        var resolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, CreateDisabledSettingsClient(config));

        var result = resolver.Resolve("jarvis");

        Assert.Equal("jarvis", result.DisplayName);
        Assert.Equal(LlmProviderKind.OpenAI, result.Provider);
        Assert.Equal("gpt-4o-mini", result.Model);
        Assert.Null(result.AgentMarkdown);
        Assert.Equal(["clock", "weather"], result.ToolAllowlist);
        Assert.Equal(["slack"], result.SkillAllowlist);
        Assert.Equal(["scribe", "planner"], result.DelegationAllowlist);
        Assert.Collection(
            result.DelegationTargets,
            target =>
            {
                Assert.Equal("scribe", target.AgentId);
                Assert.Equal("scribe", target.DisplayName);
                Assert.Equal("Description unavailable.", target.Description);
            },
            target => Assert.Equal("planner", target.AgentId));
        Assert.Equal(5, result.MaxToolIterations);
        Assert.Equal(["low", "medium"], result.AllowedToolRiskLevels);
        Assert.Null(result.Telegram);
    }

    [Fact]
    public void Resolve_DoesNotReadAgentFiles_AsFallback()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-runtime-config-{Guid.NewGuid():N}");
        var agentsRoot = Path.Combine(root, "agents");
        Directory.CreateDirectory(Path.Combine(agentsRoot, "jarvis"));

        File.WriteAllText(Path.Combine(agentsRoot, "jarvis", "agent.json"), JsonSerializer.Serialize(new AgentConfiguration(
            AgentId: "jarvis",
            DisplayName: "Jarvis",
            Description: "Main assistant",
            Provider: LlmProviderKind.OpenAI,
            Model: "gpt-4o-mini",
            UpdatedAt: DateTimeOffset.UtcNow,
            ToolAllowlist: ["clock"],
            MaxToolIterations: null,
            AllowedToolRiskLevels: ["high"])
        {
            SkillAllowlist = ["slack"],
            DelegationAllowlist = ["scribe"]
        }, JsonOptions));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:ConfigRoot"] = agentsRoot,
                ["OpenParrot:Agents:jarvis:MaxToolIterations"] = "4",
                ["OpenParrot:Agents:jarvis:AllowedToolRiskLevels"] = "low,medium"
            })
            .Build();

        var resolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, CreateDisabledSettingsClient(config));

        var result = resolver.Resolve("jarvis");

        Assert.Equal(LlmProviderKind.OpenAI, result.Provider);
        Assert.Equal("gpt-4o-mini", result.Model);
        Assert.Empty(result.ToolAllowlist);
        Assert.Empty(result.SkillAllowlist);
        Assert.Empty(result.DelegationAllowlist);
        Assert.Equal(4, result.MaxToolIterations);
        Assert.Equal(["low", "medium"], result.AllowedToolRiskLevels);
        Assert.Null(result.AgentMarkdown);
        Assert.Null(result.Telegram);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void Resolve_DoesNotUseLegacyTelegramSecretRefs()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Secrets:Telegram:Jarvis:BotToken"] = "jarvis-secret-token"
            })
            .Build();

        var resolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, CreateDisabledSettingsClient(config));

        var result = resolver.Resolve("jarvis");

        Assert.Null(result.Telegram);
    }

    [Fact]
    public void Resolve_UsesSettingsRuntime_WhenConfigured()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://openparrot-settings",
                ["OpenParrot:Security:InternalApiKey"] = "unit-test-internal-api-key-6c8a1e4f9b2d7530"
            })
            .Build();

        var httpFactory = new StubHttpClientFactory(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/agents/jarvis/runtime")
            {
                return JsonResponse(new AgentRuntimeSettingsDocument(
                    Agent: new AgentConfiguration(
                        AgentId: "jarvis",
                        DisplayName: "Jarvis",
                        Description: "Settings backed",
                        Provider: LlmProviderKind.Claude,
                        Model: "claude-3-5-sonnet",
                        UpdatedAt: DateTimeOffset.UtcNow,
                        ToolAllowlist: ["clock"],
                        MaxToolIterations: 6,
                        AllowedToolRiskLevels: ["low"])
                    {
                        SecondaryProvider = LlmProviderKind.OpenRouter,
                        SecondaryModel = "anthropic/claude-3.5-haiku",
                        SkillAllowlist = ["briefing"],
                        DelegationAllowlist = ["scribe", "legacy-worker"]
                    },
                    Workspace: new WorkspaceAgentSettingsRecord("Follow the shared workspace policy.", DateTimeOffset.UtcNow),
                    MarkdownDocument: new AgentDocumentRecord("jarvis", AgentDocumentType.Markdown, "markdown", "# Jarvis\n\nSettings markdown.", DateTimeOffset.UtcNow, 1, "etag"),
                    Jobs: [],
                    Skills: [],
                    Tools: [])
                {
                    DelegationTargets =
                    [
                        new DelegationTargetSummary("scribe", "Scribe", "Writes concise reports."),
                        new DelegationTargetSummary("scribe", "Duplicate", "Must be ignored."),
                        new DelegationTargetSummary("rogue", "Rogue", "Not allowlisted."),
                    ]
                });
            }

            if (request.RequestUri?.AbsolutePath == "/api/settings/runtime/agents/jarvis/channels/telegram/summary")
            {
                return JsonResponse(new TelegramChannelSettingsRecord(
                    ChannelId: "main-bot",
                    DisplayName: "Main bot",
                    Enabled: true,
                    HasBotToken: true,
                    BotTokenPreview: "********oken",
                    PollingEnabled: true,
                    ParseMode: "MarkdownV2",
                    UpdatedAt: DateTimeOffset.UtcNow,
                    AssignedAgentId: "jarvis",
                    AllowedUsers: [new TelegramChannelAllowedUserRecord("42", 42, DateTimeOffset.UtcNow)]));
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var resolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance, new RouteSettingsClient(config, httpFactory, NullLogger<RouteSettingsClient>.Instance));

        var result = resolver.Resolve("jarvis");

        Assert.Equal("Jarvis", result.DisplayName);
        Assert.Equal(LlmProviderKind.Claude, result.Provider);
        Assert.Equal("claude-3-5-sonnet", result.Model);
        Assert.Equal(LlmProviderKind.OpenRouter, result.SecondaryProvider);
        Assert.Equal("anthropic/claude-3.5-haiku", result.SecondaryModel);
        Assert.Equal("Follow the shared workspace policy.", result.GlobalInstructions);
        Assert.Equal(["clock"], result.ToolAllowlist);
        Assert.Equal(["briefing"], result.SkillAllowlist);
        Assert.Equal(["scribe", "legacy-worker"], result.DelegationAllowlist);
        Assert.Collection(
            result.DelegationTargets,
            target =>
            {
                Assert.Equal("scribe", target.AgentId);
                Assert.Equal("Scribe", target.DisplayName);
                Assert.Equal("Writes concise reports.", target.Description);
            },
            target =>
            {
                Assert.Equal("legacy-worker", target.AgentId);
                Assert.Equal("legacy-worker", target.DisplayName);
                Assert.Equal("Description unavailable.", target.Description);
            });
        Assert.Equal(6, result.MaxToolIterations);
        Assert.Equal("# Jarvis\n\nSettings markdown.", result.AgentMarkdown);
        Assert.NotNull(result.Telegram);
        Assert.True(result.Telegram!.Enabled);
        Assert.Null(result.Telegram.BotToken);
        Assert.Equal([42L], result.Telegram.AllowedChatIds);
        Assert.Equal("MarkdownV2", result.Telegram.ParseMode);
    }

    private static RouteSettingsClient CreateDisabledSettingsClient(IConfiguration config)
    {
        return new RouteSettingsClient(config, new StubHttpClientFactory(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)), NullLogger<RouteSettingsClient>.Instance);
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

    private static HttpResponseMessage JsonResponse<T>(T payload)
    {
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
    }
}
