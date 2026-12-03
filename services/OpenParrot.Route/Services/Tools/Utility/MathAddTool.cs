using System.Text.Json;
using OpenParrot.Route.Services.Tools.Dispatch;
using JsonArgs = OpenParrot.Route.Services.Tools.Infrastructure.JsonArgs;

namespace OpenParrot.Route.Services.Tools.Utility;

public sealed class MathAddTool : IBuiltinTool
{
    public string Name => "math_add";

    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        using var args = JsonArgs.Open(context.ArgumentsJson);
        var left = args.GetDoubleOrDefault("a", 0);
        var right = args.GetDoubleOrDefault("b", 0);
        var sum = left + right;

        var json = JsonSerializer.Serialize(new
        {
            a = left,
            b = right,
            sum
        });

        return Task.FromResult(json);
    }
}
