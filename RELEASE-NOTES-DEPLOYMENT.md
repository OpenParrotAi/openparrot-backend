# Deployment Release Notes

## [Unreleased]

## [0.9.10]

- Backend downloads include the matching Ubuntu SQLite sources for both supported server architectures.

## [0.9.9]

- Backend downloads include the matching Ubuntu curl sources for both supported server architectures.

## [0.9.8]

- Use `./openparrot <scenario> update --check --details` to review CLI, Compose, backend images, configuration, mesh expiry and systemd status. Updates preserve local policy overrides and the Website image. For the first upgrade from an older assistant, run the reviewed target bundle’s assistant as described in the guided update instructions.

- You can now check internal certificate expiry and enable automatic renewal. Install the matching bundle and backend images, then follow the internal PKI guide for one-time setup during a maintenance window.

- Backend updates keep your Website image and skip its download. Keep a local copy available for restart.

- Cloud installation guides now check HTTPS before you set up a chat agent. If the full smoke test returns 403, the CLI explains how to retry with an authorized user.

## [0.9.7]

- Refresh Ubuntu 24.04 OS package source and license evidence for backend release staging.

## [0.9.6]

- Adaption of configuration

## [0.9.5]

- Backend release preparation can resume using the existing verified download archive.

## [0.9.4]

- Backend downloads are checked against both supported server architectures before they are staged.

## [0.9.3]

- First official release

- Backend release candidates pass security checks before the automated tests start.

## [0.9.2]

- Make missing credentials easier to identify when preparing a backend update. Existing installations and data remain unchanged.

- Allow the first backend update to be published after a missed setup step without skipping that update. Existing installations and data remain unchanged.

## [0.9.1]

- Backend releases receive an automatic patch version. Only changed services are rebuilt, so individual service versions may differ. Deployment still requires an explicit update command; existing data is not migrated by the versioning helper.

- The demo updater can transfer images through your computer and activate them with one command.

## [0.9.0]

- Update a compatible demo installation with one command even when its server cannot reach the source registry: `./deployments/update-demo --target demo-cloud --transfer`. Your computer transfers the images; the updater backs up image settings, applies the new references and restarts affected backend services with health checks. Add `--dry-run` for a preview. See [requirements and recovery](deployments/common/operations/image-transfer.md#transfer-and-activate-with-one-command). No application rebuild is needed; bundle upgrades and data migrations remain separate.

- Keep chat messages and referenced managed attachments until explicit deletion in every channel. Retain usage and minimal run/task statistics for 730 days by default while technical execution content still expires. Deploy Session migration **RetainedStatistics** before the app; verify effective `UsageDays=730` and `MaximumStatisticsRangeDays=730` overrides. No recovery of deleted history; storage grows, and downgrading Session re-enables automatic message deletion.

- [DOWNLOADS](DOWNLOADS.md) now brings together downloads, checksums, signature verification and installation. Own builds, local tests, configuration and recovery remain documented here. No runtime change or migration.

- Deployment templates and release bundles use matching public GHCR images. Server updates must be started explicitly; no data migration.

- Replace ImageSharp in Workspace, Identity and Settings with SkiaSharp 4.153.1. License secrets are no longer required. New GIF avatars become first-frame PNGs; existing avatars remain unchanged. Rebuild all three services with their native runtime packages; no data migration.


- Add own-vault picture upload, reading, hashtag search/editing and deletion in Workspace/Connect. Normalize uploads to 2048 pixels, protect _pictures and private metadata, enforce storage policies and optimistic tag versions. Deploy Workspace and Connect before the app. No database migration.

- Clarified download and verification instructions. No reinstall, configuration change or database migration required.

- The [backup troubleshooting guide](deployments/common/operations/backup-and-restore.md#repository-not-found) explains how to find an initialized repository when relative paths differ and check services after a failed backup. No application rebuild or migration is required.

- The [backup guide](deployments/common/operations/backup-and-restore.md) now shows how to supply repository, password and provider settings when initializing Restic. Existing backup repositories remain usable. No application rebuild or database migration is required.

- A new [backend delivery guide](docs/deployment/backend-delivery.md) explains which tool to use for building, publishing, transferring, installing or updating the backend. English and German decision diagrams show when activation is manual or automatic. No application rebuild, configuration change or database migration is required.

- Find chats in collapsible project groups sorted by name, with Projekt 2 before Projekt 10. Search also finds older chats. Move chats within a group using its menu or drag them on desktop; your order and open groups synchronize between devices. First update Session with the ChatNavigation migration, then Connect and the app. Older backends keep the existing flat chat list.

- Fix project-folder preparation on case-sensitive filesystems. Persist readable, unique folder paths under projects/ and expose a read-only folder-status endpoint. Preserve existing legacy folders; project renames keep their folder paths. Apply the additive Settings ProjectFolders migration and update Settings, Workspace and Connect together before the app. No file moves or permission changes are required.

- New English and German [agent workflow diagrams](docs/architecture/agent-workflows.md) explain delegation to subagents, researching and saving notes in the Personal Vault, and Project search. No application rebuild, configuration change or database migration is required.

- New architecture flowcharts explain how an App chat message becomes an answer. English and German interactive diagrams and guides are available in [architecture documentation](docs/architecture/chat-message-flow.md). No application rebuild, configuration change or database migration is required.

- Aligned documentation and operational files with the current feature set; clarified installation, update and backup instructions.

- SSH image transfer now reports login and connection problems directly. Specify the server account with `USER@HOST` or in your SSH configuration when it differs from your local login name. No application rebuild or database migration is required.

- Published backend images can now be transferred to a test cloud server over SSH with their digests preserved and verified. The new command prepares a private server registry and image settings; applying those settings and restarting the application remain manual. See [instructions](deployments/common/operations/image-transfer.md). No application image rebuild or database migration is needed.

- Fix the backend warning after sign-in caused by unavailable language and regional settings in local Development installations using the existing internal-key setup. Rebuild and recreate Settings, then focus the app or sign in again. No new database migration or app update is required; production authorization remains unchanged.

- Users can request irreversible account deletion in Profile. The account is disabled immediately; administrators can start cleanup earlier, otherwise it starts after 14 days. Add durable attachment/resource manifests, write fences, anonymized audits/usage and admin retry/status. Deploy the complete backend with additive Identity/Session/Route migrations before the app. Backups retain their normal expiry and require deletion replay after restore; see [operations](docs/operations/account-deletion.md).

- Fix the persistent project detail error when loading chats in local Development installations. Rebuild and recreate Session and Connect, then reopen the project. No database migration is required.

- Fix project source loading and indexing in local Development installations using the existing internal-key setup. Rebuild and recreate Workspace, then reopen the project. An index previously marked unavailable retries within five minutes; Reindex requests an earlier retry.

- Personal Projects now reach Connect through Traefik in every deployment scenario. Refresh the deployment bundle and run `./openparrot <scenario> validate` or `up` to regenerate the active Traefik configuration. No backend image rebuild or database migration is required.

- Project detail pages can now load their vault sources because Settings is connected to Workspace. Update the deployment bundle and recreate the Settings container; no backend image rebuild or database migration is required.

- Added English and German app localization with independent account-synced date, number, clock and display-time-zone settings. Catalogs are maintained in releases only.
- Added a shared USD/EUR billing currency, import provenance and conflict review, atomic currency locking before usage or money limits, and neutral amount fields in API contract 2. Existing installations migrate to locked USD without amount changes. Update the complete backend before the contract-2 app.

- Click the fill circle in any chat to see context fill, token totals and estimated costs. Compression is available inside the details. Missing costs and outdated values are labeled. Update Session with its ChatSessionUsage migration and then Connect before the app; existing usage retention and limits stay unchanged.

- Add personal Projects linking cross-agent chats, vault sources and explicitly saved insights. On-demand retrieval shares a durable budget; self-hosted LM Studio/Ollama embeddings have labeled text-search fallback. Project chats disable global agent memory. Deploy the complete backend with Settings, Session and Route Projects migrations before the app; see [guide](docs/guides/projects.md).

- Merged security and resilience fixes; Compose, API, tests and setup guides keep built-ins/MCP as the active tool paths.
- Reconciled documentation across Docker, deployments, upgrades, API, security and public templates with built-ins/MCP.
- Built-ins and MCP remain available. Update the complete backend bundle before the app and refresh existing host autostart as described in the deployment guide.

- Version 1.0 removes the built-in malware-scan tool and ClamAV service. Existing file, archive and workspace protections remain active. Deployments that require malware scanning must check untrusted files before providing them to OpenParrot. The update command removes the old container automatically; its unused signature volume remains available for optional manual deletion after verification.

- Backend image builds now install available fixes for the existing OpenSSL packages.


- Workflow scheduling now shuts down safely even when stop and cleanup overlap.
- Denied agent access during message admission now reports 403 instead of an internal error.
- New Home certificates pass strict TLS verification, including newer Python clients. Existing trusted certificates are retained until explicitly rotated.
- The obsolete internal Route dequeue URL now returns 409 without consuming work. Existing integrations must use Connect; public success responses remain unchanged.
- Home initialization keeps CA signing authority outside Traefik runtime mounts and relocates legacy keys without changing trusted ingress certificates.
- Validation preserves an unchanged HTTPS configuration and publishes changes atomically. JWT activation retains provisioned runtime access; interrupted task reconciliation remains visible until Session is reachable.
- Backend containers now receive shutdown signals directly. Backups fail safely when the service inventory cannot be read and consistently stop all configured writers.
- Interrupted work remains visible for manual review instead of silently disappearing or automatically repeating. Channel queues now reject overload; notifications remain best-effort. Reconnecting clients reconcile run state. Stop the previous backend before deployment; Route applies an additive PostgreSQL migration.
- Improved Linux timestamp consistency, workflow result publication and continued delivery after individual timeouts. Backup verification reads full streams; wrapping rotation supports the .NET legacy transport and upgrades it to OAEP.
- Statistics can now estimate previously missing model costs from current prices, with clear labels for incomplete or supplemental estimates. Saved usage and user limits stay unchanged. Update Identity, Settings, Session and Connect before the app; no migration is needed. Custom Session scopes need provider-pricing:read.

- MCP servers can now load and approve tools for agents. The optional local Demo Shop demonstrates fictional order status in chat. Update the backend, including the Settings migration, before the app; then approve the tool and add it to the agent allowlist.

- Personal Vault now opens your files directly. Workflow results remain under Workflows → Results (mobile: Results), including shared editing and follow-up runs. Users manage note preferences; admins manage agent access and folder restrictions. Install the updated backend with its Settings migration before this app. Existing runtime vaults and result shares stay intact; extra legacy vaults are hidden without deleting their data.

- Existing internal 2.1.0 installations on PostgreSQL 18 can update in place with their data through the deployment update assistant. Update the backend first, then manually replace internal 2.1.0 app builds with 0.9.0. Internal 2.0 databases remain unsupported.

- Desktop users can remove a complete question-and-answer pair after confirmation. Deploy Session and Connect before the updated desktop app; no new setting or permission is required.
- Workspace and workflow-result searches can now be limited to the selected folder, so the app does not show matches from elsewhere in the workspace.

- Namecheap and Cloudflare HTTPS setup now uses one shared certificate request for the application and Website names, avoiding overlapping DNS checks. Its ACME storage must be writable by Traefik's UID 65532.
- Cloud Website images using standard Nginx paths now start with the hardened deployment: temporary cache and PID directories are writable in bounded memory mounts; the rest of the filesystem remains read-only.
- `OPENPARROT_WEBSITE_IMAGE` can use a tag such as `openparrot.ai/openparrot-website:latest`. Tags can change on later pulls; backend images still require fixed digests.
- Connect now tells the OpenParrotAI app which API contract and minimum app version it requires. New apps block known-incompatible connections and offer an update; clients that do not yet send version headers remain allowed during the staged rollout.
- `./openparrot <scenario> smoke` now bypasses inherited proxy settings for local checks, reads the case-sensitive Linux Compose environment names correctly and supplies the required Session audience for its mTLS-authenticated internal token. Healthy secure deployments therefore no longer fail because of a proxy, empty Identity URL or invalid token request.
- Deployment validation now checks the Settings wrapping-certificate password before startup. A mismatched `.env` and PFX stops with recovery guidance instead of leaving Settings in a crash loop; restore the matching secret or re-export the same protected key pair, never replace it blindly.
- `./openparrot <scenario> up` now starts PostgreSQL first and synchronizes its four restricted application-role passwords with the validated scenario `.env` before starting dependent services. This repairs a retained database volume after a configured service password changed; no volume deletion is required.
- Provider setup errors now show the specific reason. For LM Studio on a LAN host, add its exact HTTP origin to `OPENPARROT_SECURITY_PROVIDER_ALLOWED_ORIGINS`, restart Settings and Egress, and use the host URL with `/v1` in the app.
- Local development from macOS or Windows now has a Linux VM and VS Code guide, including a headless Ubuntu 24.04 Lima example for Apple Silicon Macs, Docker socket permission troubleshooting, and writable VM checkout guidance. Minimal Linux setup now includes `bzip2` and numeric runtime-directory ownership. The optional Dev Container includes .NET 10 and Codex for editing; run the full Compose stack and Docker-based tests on the VM host.
- The source development HTTP port now listens on VM loopback; use VS Code port forwarding or an SSH tunnel from another machine.

- The app can show the current model or tool activity in a chat. Deploy Session and Connect before the updated app; no new setting or permission is needed.

- Home, Cloudflare, and Namecheap installation guides are now available in German, with one shared Cloud overview explaining the common deployment process.


- Configure LM Studio as a local OpenAI-compatible model provider, or protect LM Studio and Ollama with optional Bearer keys over HTTPS.
- Keys over HTTP remain disabled unless the operator explicitly lists the exact origin in both provider security allowlists; existing keyless Ollama remains compatible.

- Saving provider profiles works again in the explicitly enabled local development compatibility mode.
- Creating and updating personal-vault notes works again in that compatibility mode while the mTLS mesh is disabled. Run, agent and vault authorization checks remain active, and production deployments still require service identities.

- Create several chats with the same agent, name them automatically or manually, and delete them after confirmation. Desktop chat lists and the mobile picker keep conversations separate while long-term memory stays shared.
- Upgrade the backend first; existing history is preserved. Running work and pending questions block deletion.
- A new English/German `openparrot` deployment-tool guide explains every command with safe, task-oriented examples for installation, daily operation, updates, backups and security maintenance.
- The new guided update assistant compares a published release with the installation, checks required settings, waits for approval, verifies a recovery set, and blocks unsupported migrations. It can also prepare a separate fresh installation.
- The technical documentation is now available in German as well as English, including configuration, deployment, operation, maintenance, and security guidance.
- Shell examples now include Fish equivalents alongside Bash commands.
- Shared deployment backup and internal-PKI instructions are available in German.
- Local monitoring startup now documents and applies the host Docker-socket group to its non-root proxy, including the shared deployment workflow.
- Authenticated app requests work again in the local source stack when its documented development compatibility mode is enabled.

## Before deploying

- Run the relevant verification and deployment checks.
- Keep secrets out of configuration files, logs, and support tickets.
