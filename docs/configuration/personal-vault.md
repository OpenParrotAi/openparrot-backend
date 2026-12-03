# Personal Vault

Each user has one fixed, managed Personal Vault. Open **Personal Vault** to browse files directly. Organize projects in folders. Workflow results are available separately under **Workflows → Results** (on mobile, **Results**); they keep their sharing, editing and follow-up workflow features.

## Preferences and access

Open **Vault settings** to change instructions and the default folder for new files. Templates and link style are under advanced note settings. These are agent guidance, not permission grants.

Administrators open **Users → Personal Vault settings** to choose agent access: **No access**, **Read only**, or **Read and write**, and configure allowed write folders and denied folders. Existing file permissions remain an upper limit. Folder restrictions still apply to user file operations as well as agents. Switching agent access off leaves the user's existing file access and the vault identity unchanged. Administrators can also edit preferences and run the availability check under Diagnostics.

`AgentAccessMode` is independent of the existing storage `Enabled` and `AccessMode` fields. Runtime tools enforce the effective mode on every call, along with run/user/agent authority, tool permissions and path restrictions. Generic Route file operations cannot bypass the agent write restriction. Owner-scoped file APIs retain the existing storage permissions.

## API and conflicts

- `GET /api/users/me/vault` returns the fixed vault and provisions it through staged storage publication if no assignment exists.
- `PUT /api/users/me/vault/preferences` accepts only `instructionsMarkdown`, `defaultInboxFolder`, `templatesFolder`, and `linkStyle`.
- Administrators can update preferences through `PUT /api/users/{userId}/vault/preferences` and policy through `PUT /api/users/{userId}/vault/policy`. Policy fields are `agentAccessMode`, `allowedWriteFolders`, and `deniedFolders`; ordinary users cannot update policy.
- Old create, rename, full-profile update, and delete routes for vault/workspace management return HTTP 409. File operations and full user erasure remain available.

Creating a file does not overwrite existing content. Appending adds content; replacing a file requires an explicit overwrite operation. The old conflict preference is retained for compatibility but is no longer offered or presented to the agent as an enforced confirmation mechanism.

## Project folders

Project folders are created under `projects/` using a readable, unique name with at most 30 characters, including any numeric suffix. Existing project folders keep their actual path. Project renames do not rename prepared folders. The project overview shows the actual availability; **Prepare vault folder** creates missing directories without overwriting files or granting rights. Missing access is reported as unavailable, not as an absent folder.

Update Settings, Workspace and Connect with the additive Settings `ProjectFolders` migration before the app. Existing files are not moved. Include hidden project ownership and staging metadata in full Vault backups; see [Projects](../guides/projects.md).

## Upgrade

Deploy the updated backend, including its Settings database migration, before the updated app. Existing runtime vault IDs, roots, contents, names and folder policies are preserved; the migration initializes agent access from the existing access mode. New vaults default to read/write agent access. Provisioning is idempotent and never elects another legacy workspace merely because of its name.

Additional vaults are no longer offered. Their files and metadata are not deleted or merged. Back up retained legacy storage using existing operational procedures. Workflow-result storage, ownership, shares and snapshots are unchanged. Existing `/workspaces` app links redirect to `/vault` or `/workflows/results`, preserving file targets.

See [user workspaces](user-workspaces.md) and [Architecture overview](../architecture/architecture.md).

## Managed note pictures

The `_pictures` directory is reserved for note images. Uploads are checked by Workspace, auto-oriented, reduced to 2048 pixels per edge, stripped of metadata and re-encoded. Only the optimized copy is stored. Limits are 20 MiB input/output and 40 megapixels. PNG, JPEG, WebP and GIF are accepted; animation uses one frame. Hashtags are stored in hidden, protected `_pictures/.metadata` records, with atomic version-checked updates. Preserve this directory in vault backups.

Connect exposes `GET/POST /api/workspaces/{workspaceId}/pictures`, `GET /pictures/tags`, `GET/DELETE /pictures/{fileName}` and `PUT /pictures/{fileName}/tags` beneath the same workspace prefix. List query fields are `query`, repeated `tag`, `offset` and `limit` (1–100). Tags use AND matching before pagination. Upload JSON contains `fileName`, `base64Data`, `tags`; tag updates contain `tags` and `expectedVersion`. Records contain `path`, `fileName`, `contentType`, `width`, `height`, `size`, `tags`, `version`. Conflicting tag updates return 409. Binary responses are private/no-store. Authentication, own-vault binding, read/write scopes and storage policies apply to all operations; Connect delegates access to Workspace.

General API and agent file writes cannot modify the reserved directory or metadata. Dedicated picture deletion removes the corresponding metadata but does not rewrite notes. User erasure still removes all vault data. Deploy Workspace and Connect together before the desktop app; no database migration is required.

The upload endpoint has a separate 28 MiB JSON envelope limit for the base64-encoded 20 MiB image. Ordinary JSON and authentication request limits remain in force. Reverse proxies must permit this bounded upload; do not raise global JSON limits for it.

### Image processing and deployment

Workspace, Identity and Settings use the shared OpenParrot.Imaging library with SkiaSharp 4.153.1 and matching native runtime packages. No Six Labors license key or build secret is required. The MIT license and notices for bundled native components accompany distributions.

Rebuild and update all three services. Native Linux libraries are part of the publish output; do not remove them from container images. glibc and musl each require the matching architecture (amd64 or arm64). Processing uses the CPU and requires no GPU or extra fontconfig configuration. Existing pictures are not re-encoded; this switch requires no database migration.

User and agent avatars accept JPEG, PNG and GIF. The backend limits uploads to 8 MiB and 40 megapixels; the app retains its 5 MiB limit. The selected square crop is resized to 100 × 100 pixels. New animated uploads use only the first frame; GIF is stored as PNG and JPEG uses quality 90. Existing GIF avatars remain retrievable unchanged. Crop coordinates continue to refer to the decoded raster. Format and limits are checked server-side; invalid uploads do not replace an existing image.

For a local service-image check, run `bash docker/tests/imaging-native.test.sh IMAGE RUNTIME_IDENTIFIER`. Supported identifiers are `linux-x64`, `linux-arm64`, `linux-musl-x64` and `linux-musl-arm64`; the image and identifier must match. The test builds a small harness and loads the native image library exclusively from the service image. It requires .NET 10 and Docker, with existing emulation for foreign architectures. It does not publish or deploy anything.
