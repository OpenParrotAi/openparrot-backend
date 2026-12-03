# User Workspaces

User workspaces are OpenParrotAI-managed, filesystem-backed note areas. Markdown and other supported text files use the managed workspace model; unsupported files remain manageable without an in-app content preview.

The general rule is:
- each managed workspace root lives under `/data/workspaces/users/user-<sha256(normalized-user-id)>/<workspace-uuid>` in the checked-in Compose stacks
- one user can own multiple managed workspaces
- when the user has at least one enabled managed workspace, exactly one enabled workspace is marked as the runtime personal vault

That means user workspaces and personal vaults are no longer separate primary storage models. A personal vault is the runtime role of one managed workspace.


## Fixed Personal Vault

User-managed multiple workspaces are retired. The app exposes one fixed Personal Vault and a separate workflow-results view. Existing UUID storage roots and file authorization remain in place. Read [Personal Vault](personal-vault.md) for preferences, administrative policy and upgrade behavior. Additional legacy workspaces are neither merged nor deleted.

## Original downloads and retired canvas support

`GET /api/workspaces/{workspaceId}/download?path=…` returns the original bytes as `application/octet-stream` with an attachment filename and private/no-store caching. Connect forwards managed files to Workspace and workflow results to Route, using the authenticated user and existing ownership, share, denied-folder and rooted-filesystem rules. The 10 MiB limit is checked before reading known oversized files and during every read, including unknown-length service responses. Oversized files return HTTP 413; no shortened download is returned.

The Excalidraw editor, parser and `vault_read_canvas` tool have been retired. Existing drawings remain ordinary files: listing, rename, move, delete and original download remain available. Preview returns metadata without text. Drawing contents are excluded from content search and project indexing. Creation kinds `canvas` and `excalidraw`, as well as direct drawing writes, return HTTP 400. The former `OpenParrot:Workspaces:Excalidraw:MaxFileBytes` setting is no longer used. No database or file conversion is needed. Update Workspace, Route, Settings and Connect before the app. Older apps lose drawing creation/editing when the backend is updated; original downloads need the new backend endpoint.
