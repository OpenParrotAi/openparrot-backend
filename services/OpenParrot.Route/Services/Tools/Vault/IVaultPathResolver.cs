using OpenParrot.Route.Services.Tools.Dispatch;

namespace OpenParrot.Route.Services.Tools.Vault;

public interface IVaultPathResolver
{
    Task<string> ExecuteAsync(ToolContext context, string operation, CancellationToken cancellationToken);
}
