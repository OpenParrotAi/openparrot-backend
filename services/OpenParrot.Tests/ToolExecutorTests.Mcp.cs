using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed partial class ToolExecutorTests
{
    [Fact]
    public async Task McpTool_UsesExistingArgumentRiskAndAgentChecksBeforeDispatch()
    {
        var tool = new McpToolRecord("get_order_status", "mcp_demo_shop_get_order_status", "Read order",
            """{"type":"object","properties":{"order_id":{"type":"string"}},"required":["order_id"],"additionalProperties":false}""",
            "revision", true, "low").ToDefinition("demo-shop");
        var runner = new RecordingMcpRunner();
        var executor = CreateExecutor([tool], mcpToolRunner: runner);
        var request = new ToolExecutionRequest("jarvis", ChannelKind.App, "run", "call", tool.Name, """{"order_id":"OP-1042"}""");
        Assert.True((await executor.ExecuteAsync(request, default)).Success);
        Assert.Equal(1, runner.Calls);
        Assert.False((await executor.ExecuteAsync(request with { ArgumentsJson = "{}" }, default)).Success);
        Assert.False((await executor.ExecuteAsync(request with { ToolName = "not-allowed" }, default)).Success);
        var highRisk = CreateExecutor([tool with { RiskLevel = "critical" }], mcpToolRunner: runner);
        Assert.False((await highRisk.ExecuteAsync(request, default)).Success);
        Assert.Equal(1, runner.Calls);
    }

    private sealed class RecordingMcpRunner : IMcpToolRunner
    {
        public int Calls { get; private set; }
        public Task<ToolExecutionResult> RunAsync(ToolExecutionRequest request, ToolDefinition tool, CancellationToken ct)
        { Calls++; return Task.FromResult(new ToolExecutionResult(tool.Name, """{"status":"shipped"}""", true)); }
    }
}
