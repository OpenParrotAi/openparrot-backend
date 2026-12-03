using OpenParrot.Route.Llm;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;

namespace OpenParrot.Route.Services;

public interface IMcpToolRunner
{
    Task<ToolExecutionResult> RunAsync(ToolExecutionRequest request, ToolDefinition tool, CancellationToken ct);
}

public sealed class McpToolRunner(RouteEgressClient egress) : IMcpToolRunner
{
    public async Task<ToolExecutionResult> RunAsync(ToolExecutionRequest request, ToolDefinition tool, CancellationToken ct)
    {
        var response = await egress.CallMcpAsync(new(tool.Mcp!, request.ArgumentsJson, tool.RiskLevel!), ct);
        if (response.Failure is { } failure)
        {
            var kind = failure.Kind == EgressFailureKind.Policy ? ToolExecutionFailureKind.PolicyDenied
                : failure.Code == "mcp_timeout" ? ToolExecutionFailureKind.Timeout : ToolExecutionFailureKind.Transient;
            return new(tool.Name, "{}", false, failure.Message, kind,
                new ToolFailureInfo(failure.Code, kind, failure.Message, IsModelCorrectable: false));
        }
        return new(tool.Name, response.ResultJson ?? "{}", !response.IsError,
            response.IsError ? "The MCP tool could not complete the request. See the tool result for details." : null,
            response.IsError ? ToolExecutionFailureKind.Upstream : null,
            response.IsError ? new ToolFailureInfo("mcp_tool_error", ToolExecutionFailureKind.Upstream,
                "The MCP tool reported an error. Check the tool result and the supplied arguments.", true) : null);
    }
}
