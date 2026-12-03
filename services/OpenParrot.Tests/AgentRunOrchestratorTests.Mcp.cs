using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.AspNetCore;
using OpenParrot.Egress.Services;
using OpenParrot.Route.Llm;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class AgentRunOrchestratorTests
{
    [Theory]
    [InlineData("OP-1042", "shipped")]
    [InlineData("OP-9999", "Order not found")]
    public async Task McpChatRoundTrip_PassesRealToolResultsToTheModel(string orderId, string expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMcpServer().WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<McpBrokerTests.DemoTools>();
        await using var server = builder.Build();
        server.MapMcp("/mcp");
        await server.StartAsync();
        var settings = new McpBrokerTests.McpSettings();
        var broker = new McpBroker(settings, new McpBrokerTests.TestOutbound(() => server.GetTestClient()), McpBrokerTests.Config());
        var tool = Assert.Single((await broker.DiscoverAsync(new("demo-shop"), default)).Tools) with { Approved = true, RiskLevel = "low" };
        settings.Connection = settings.Connection with { Tools = [tool] };
        var definition = tool.ToDefinition("demo-shop");
        var httpFactory = new StubHttpClientFactory(new HttpClient(new RecordingHttpMessageHandler(async (request, ct) =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/egress/mcp/call")
            {
                var call = await request.Content!.ReadFromJsonAsync<McpCallRequest>(McpJson.Options, ct);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(await broker.CallAsync(call!, ct), options: McpJson.Options) };
            }
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/api/sessions/hacker/messages")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<SessionMessage>()) };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true }) };
        })));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:SessionBaseUrl"] = "http://session", ["OpenParrot:ConnectBaseUrl"] = "http://connect",
            ["OpenParrot:EgressBaseUrl"] = "http://egress", ["OpenParrot:Agents:hacker:AllowedToolRiskLevels"] = "low"
        }).Build();
        var registry = new StubToolRegistry([definition]);
        var executor = ToolExecutor.CreateForTesting(registry, new ToolArgumentValidator(),
            new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance),
            new ToolPolicyService(config), new DelegationStatusResolver(httpFactory, config), httpFactory, config,
            mcpToolRunner: new McpToolRunner(new RouteEgressClient(config, httpFactory)));
        var model = new RecordingSequenceProviderFactory([
            new("Ollama", "demo", [new ToolCallOutput("call-1", tool.ModelName, System.Text.Json.JsonSerializer.Serialize(new { order_id = orderId }))], false, 10, 5),
            new("Ollama", "demo", [new TextOutput(expected)], true, 10, 5)
        ]);
        var orchestrator = new AgentRunOrchestrator(httpFactory, config, model, registry,
            new StubSkillRegistry(), new ToolPolicyService(config), executor, NullLogger<AgentRunOrchestrator>.Instance);
        var outcome = await orchestrator.ExecuteAsync(new AgentRequest("hacker", "u-1", $"Where is order {orderId}?", ChannelKind.App, DateTimeOffset.UtcNow),
            new AgentRuntimeConfig(LlmProviderKind.Ollama, "demo", [tool.ModelName], 3, ["low"]), default);
        Assert.Equal(RunStatus.Completed, outcome.Status);
        Assert.Equal(expected, outcome.FinalText);
        var secondTurn = model.Requests[1];
        Assert.Contains(secondTurn.Messages, message => message.Role == LlmMessageRole.Tool && message.Content.Contains(expected, StringComparison.Ordinal));
        Assert.DoesNotContain(secondTurn.Messages, message => message.Role == LlmMessageRole.User && message.Content.Contains(expected, StringComparison.Ordinal));
    }
}
