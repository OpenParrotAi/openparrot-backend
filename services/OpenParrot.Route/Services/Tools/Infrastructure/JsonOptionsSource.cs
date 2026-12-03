using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services.Tools.Infrastructure;

/// <summary>
/// Shared <see cref="JsonSerializerOptions"/> used by all tool HTTP and serialization paths.
/// Replaces the single <c>static readonly JsonSerializerOptions JsonOptions</c> field on <c>ToolExecutor</c>.
/// </summary>
public static class JsonOptionsSource
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JobExecutionModeJsonConverter(), new JsonStringEnumConverter() }
    };
}
