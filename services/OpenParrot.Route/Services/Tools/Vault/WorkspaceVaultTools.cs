using OpenParrot.Route.Services.Tools.Dispatch;

namespace OpenParrot.Route.Services.Tools.Vault;

public abstract class WorkspaceVaultTool(IVaultPathResolver vault) : IBuiltinTool
{
    public abstract string Name { get; }
    public Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
        => vault.ExecuteAsync(context, Name, cancellationToken);
}

public sealed class VaultInfoTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_info"; }
public sealed class VaultReadNoteTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_read_note"; }
public sealed class VaultReadFileTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_read_file"; }
public sealed class VaultListFolderTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_list_folder"; }
public sealed class VaultSearchTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_search"; }
public sealed class VaultCreateNoteTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_create_note"; }
public sealed class VaultWriteFileTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_write_file"; }
public sealed class VaultAppendNoteTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_append_note"; }
public sealed class VaultDeleteNoteTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_delete_note"; }
public sealed class VaultCreateFolderTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_create_folder"; }
public sealed class VaultDeleteFolderTool(IVaultPathResolver vault) : WorkspaceVaultTool(vault) { public override string Name => "vault_delete_folder"; }
