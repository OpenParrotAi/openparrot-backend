# Release Notes

## [Unreleased]

## [0.9.10]

- Add verified Ubuntu 24.04 source archives for `libsqlite3-0` version `3.45.1-1ubuntu2.15` on AMD64 and ARM64.

## [0.9.9]

- Add verified Ubuntu 24.04 source archives for `curl` and `libcurl4t64` version `8.5.0-2ubuntu10.18` on AMD64 and ARM64.

## [0.9.8]

- Guided updates now report CLI and autostart changes, merge verified defaults into nested deployment policies, protect operator-managed Website images and detect incomplete update transactions.

- Add optional daily mesh renewal with a two-year intermediate CA, live certificate reload, service health checks, rollback and expiry reporting for all four deployment scenarios.

- Exclude `OPENPARROT_WEBSITE_IMAGE` from guided update plans, digest checks and image pulls. Preserve local Website tags and digests, including with older release schemas.

- Use `smoke --health-only` in cloud startup guides. List the token, user ID and agent ID variables when the integration key gets a 403.

## [0.9.7]

- Update the exact Ubuntu 24.04 source and license records required by the backend service image inventories.

## [0.9.6]

- Adaption of configuration

## [0.9.5]

- Read release attachments in a single request so release verification and promotion can reuse an existing sealed candidate archive.

## [0.9.4]

- Scan separate AMD64 and ARM64 OCI layouts during release staging so Trivy checks both published image variants.

- Update the exact Ubuntu source and license records required by the backend image inventories.

## [0.9.3]

- First official release

- Run release validation and the full backend test suite after the release security scan passes. Run the .NET suite once for each release candidate.

## [0.9.2]

- Report missing release environment variables by name and explain local bot-token setup without exposing credentials. No runtime change or data migration.

- Add explicit recovery for a first release PR merged before state initialization, preserving its automatic version and validating its baseline, PR and notes. No runtime change or data migration.

## [0.9.1]

- Automatically assign one 0.9.x patch version to each merged release PR, retain unchanged image digests and resume publication without allocating another version. No automatic data migration or API compatibility change.

- Add SSH transfer and automatic backend activation to the demo updater while preserving other server settings.

## V0.9.0

- Add `deployments/update-demo --transfer`: transfer and verify published backend images through SSH, preserve their digests in local registry references, back up and update only backend pins in `.env`, then recreate affected services with health checks. Source registry access is needed only on the development computer. Dry-run, retry and explicit image rollback are supported; no bundle update or data migration is performed by this helper.

- Keep chat messages and referenced managed attachments until explicit deletion in every channel. Retain usage and minimal run/task statistics for 730 days by default while technical execution content still expires. Deploy Session migration **RetainedStatistics** before the app; verify effective `UsageDays=730` and `MaximumStatisticsRangeDays=730` overrides. No recovery of deleted history; storage grows, and downgrading Session re-enables automatic message deletion.

- [DOWNLOADS](DOWNLOADS.md) now brings together downloads, checksums, signature verification and installation. Own builds, local tests, configuration and recovery remain documented here. No runtime change or migration.

- Deployment templates and release bundles use matching public GHCR images. Server updates must be started explicitly; no data migration.

- Replace ImageSharp in Workspace, Identity and Settings with SkiaSharp 4.153.1. License secrets are no longer required. New GIF avatars become first-frame PNGs; existing avatars remain unchanged. Rebuild all three services with their native runtime packages; no data migration.


- Add own-vault picture upload, reading, hashtag search/editing and deletion in Workspace/Connect. Normalize uploads to 2048 pixels, protect _pictures and private metadata, enforce storage policies and optimistic tag versions. Deploy Workspace and Connect before the app. No database migration.

- Explain absolute local Restic repository paths, diagnose different init/backup working directories and verify service recovery after failed backups in both operator guides. Documentation only; no runtime change or migration.

- Clarify Restic initialization in the English/German backup guide: load the scenario backup settings as literal environment values before `restic init`, specify working directories and protect the configuration. Documentation only; no runtime change or migration.

- Add a bilingual backend build, transfer and update guide with two SeeCode decision diagrams, interactive HTML, SVG previews and editable JSON per language. Compare local build, transfer, installation and update options, distinguish saved release pins from local source and correct the tagged-build activation advice. Documentation only; no runtime change or migration.

- Group the selected agent’s chats into naturally sorted, collapsible project groups. Search project names and all saved chat titles; reorder chats within a group by dragging on desktop or using Move up/down on desktop and mobile. Group expansion and manual order synchronize between devices. Deploy Session with the additive ChatNavigation migration and Connect before the app; no additional packages or operating-system permissions.

- Fix project-folder preparation on case-sensitive filesystems. Persist readable, unique folder paths under projects/ and expose a read-only folder-status endpoint. Preserve existing legacy folders; project renames keep their folder paths. Apply the additive Settings ProjectFolders migration and update Settings, Workspace and Connect together before the app. No file moves or permission changes are required.

- Add English/German seecode diagrams for standalone subagent delegation, the web-search/Personal Vault tool loop and Project retrieval, with HTML/SVG, editable JSON and a bilingual guide. Documentation only; no runtime change or migration.

- Add English and German seecode flowcharts for the App chat-message path, ingress checks, agent/tool processing and answer retrieval, with interactive HTML, SVG previews and explanations in both languages. Documentation only; no runtime change or migration.

- Aligned documentation and operational files with the current feature set; clarified installation, update and backup instructions.

- Improve image-transfer SSH diagnostics: distinguish authentication, host-key, network, configuration-permission and missing-Python failures without exposing captured output. Explain explicit server account selection using `USER@HOST` or SSH `User`; no automatic root fallback.

- Add `deployments/transfer-images` for test-phase SSH transfer of the checkout's nine published backend pins through a persistent loopback Registry 3. Preserve all-platform manifest digests, verify exact server Docker references and platform, and publish image-only env assignments atomically. Configuration changes and application activation remain manual; Python/OpenSSH/Skopeo locally and Linux Docker Engine 28+ remotely are required. See [operations](deployments/common/operations/image-transfer.md).

- Fix localization reads and saves after sign-in in explicitly enabled, mesh-disabled Development installations using the legacy internal API key. Preserve operation scopes and user ownership for delegated tokens; reject the exception outside Development and for named services. Rebuild and recreate Settings; no new migration or frontend update is required.

- Add irreversible self account deletion in Profile with immediate disablement and session revocation. Cleanup starts after 14 days or earlier through an administrator, using durable resource/attachment manifests, write fences and anonymized usage/audits. Add administrator status and retry, additive Identity/Session/Route migrations and [bilingual restore/operations instructions](docs/operations/account-deletion.md). Deploy the complete backend before the app; backups keep their existing retention.

- Fix project-chat loading and assignment in explicitly enabled, mesh-disabled Development installations. Session retains named-service/scope and user-ownership checks; Connect forwards Session failure statuses instead of throwing a generic 500. Rebuild and recreate Session and Connect; no database migration.

- Allow the existing explicitly enabled, mesh-disabled Development authentication bridge on the project-files endpoint. Named Settings credentials and the project-index scope remain required for deployed service access; direct user and unrelated service tokens remain rejected. Rebuild and recreate Workspace. No database migration.

- Fix Traefik ingress routing for personal Projects in local source and all published deployment scenarios. Existing installations must refresh the deployment bundle and rerun validation or startup so the active Traefik configuration is rendered from the corrected template; backend service images and database migrations are unchanged.

- Fix Project detail loading by configuring Settings to reach Workspace in local source and all published deployment scenarios. Recreate the Settings container after updating the Compose configuration; backend service images and database migrations are unchanged.

- Added English and German app localization with independent account-synced date, number, clock and display-time-zone settings. Catalogs are maintained in releases only.
- Added a shared USD/EUR billing currency, import provenance and conflict review, atomic currency locking before usage or money limits, and neutral amount fields in API contract 2. Existing installations migrate to locked USD without amount changes. Update the complete backend before the contract-2 app.

- Add per-chat token and estimated USD cost details to the header fill indicator, with retained usage, pricing coverage, scoped read access and persistent run-to-chat attribution. Deploy Session with ChatSessionUsage migration and Connect before the app. Usage retention and limits remain unchanged.

- Add personal Projects linking cross-agent chats, vault sources and explicitly saved insights. On-demand retrieval shares a durable budget; self-hosted LM Studio/Ollama embeddings have labeled text-search fallback. Project chats disable global agent memory. Deploy the complete backend with Settings, Session and Route Projects migrations before the app; see [guide](docs/guides/projects.md).

- Merged security and resilience fixes; Compose, API, tests and setup guides keep built-ins/MCP as the active tool paths.
- Reconciled documentation across Docker, deployments, upgrades, API, security and public templates with built-ins/MCP.
- Built-ins and MCP remain available. Update the complete backend bundle before the app and refresh existing host autostart as described in the deployment guide.

- Refresh the existing OpenSSL packages during Debian-based image builds. Compose mount checks accept omission of a false create_host_path value.


- Bound SSE upstream opening and correlation lookup independently of stream lifetime; document 504 and volatile reconnect semantics. Keep scheduler restart fixtures independent of minute boundaries.

- Make PlanScheduler shutdown and asynchronous disposal idempotent and bounded.
- Map denied delegated Settings lookups during message admission to 403 without enqueueing or reflecting upstream errors.
- Issue new Home TLS certificates with explicit critical CA key usage and strict chain/hostname verification; retain existing authority until an explicit rotation.
- Recover ended worker claims after database acknowledgement failures without process restart or replay; pause new processing while local cleanup is pending and reflect it in readiness.
- Retire the obsolete internal Route dequeue endpoint with authenticated 409 (`route_dequeue_retired`); preserve queued work and activity. RouteWorker alone claims and acknowledges work; public Connect success contracts remain unchanged.
- Home initialization keeps CA signing authority outside Traefik runtime mounts and relocates legacy keys without changing trusted ingress certificates.
- Traefik configuration rendering is atomic and leaves identical files untouched, preventing transient default certificates during validation. JWT maintenance preserves provisioned runtime access; failed correlated-task updates keep Route claims pending without replay.
- Accept and upgrade .NET legacy wrapping transport during offline certificate rotation. Fail JWT maintenance before replacing public keys if hexadecimal encoding is unavailable or invalid. Remove historical plaintext Data Protection files after verified backup and re-key and block regenerated plaintext repositories.

- Native Linux fixes preserve PostgreSQL timestamp precision across provisioning/token replay, exclude unsafe indexed workflow artifacts without losing valid results, and keep email delivery running after individual timeouts. Backup verification consumes complete database streams.
- Fix the published shared image entrypoint to forward shutdown signals with exec; prevent SIGPIPE in backup service-inventory matching from skipping live writers. Add executable policies to retired Settings vault/workspace mutation routes.
- Retain Route claims through acknowledgement, reconcile interrupted runs without automatic replay, bound best-effort channel queues and rate-limit state, enforce internal/cleanup deadlines, and reconcile SSE with persisted run state. Add readiness probes and the additive DurableRouteClaims migration.

- Statistics now estimates missing historical model costs from current stored prices without modifying usage or user limits. Add Session-only provider-pricing access, cost-coverage counters and accurate unknown/partial reporting; preserve stored zero costs.

- Add approved Streamable HTTP MCP tools with discovery, revision checks, Egress execution and an independent demo-shop repository. Includes Settings migration and app setup.

- Replace multi-vault management with a fixed Personal Vault and a separate Workflow Results view; preserve current runtime vaults and result sharing. Add narrow user preferences and admin-only agent policy, enforce agent access independently of owner file access, retire legacy identity mutations, and redirect old workspace links. Deploy Settings migration and backend before the app.

- Start the first public backend version line at 0.9.0, with API contract 1 and minimum app version 0.9.0. Internal 2.1.0 installations on PostgreSQL 18 can update in place; internal 2.0 databases remain unsupported.

### Added
- Desktop clients can delete one complete App question-and-answer pair through a scoped chat action. Session clears stale model context and metrics and refreshes automatic chat titles; Connect blocks concurrent admission during deletion.
- A public Connect compatibility endpoint publishes the running backend version, API contract, and minimum app version. Version-aware clients are rejected before API execution when their declared contract or version is incompatible; legacy clients without headers remain allowed during rollout.
- An optional .NET 10 VS Code Dev Container with Codex extension and English/German Linux VM instructions, including a headless Ubuntu 24.04 Lima example, Docker socket permission troubleshooting, writable VM checkout guidance, and minimal-host setup fixes, for local development and Docker-based tests across host operating systems.
- The local source Compose ingress now binds to loopback for VM and SSH-tunnel development.
- A read-only, owner-scoped chat activity endpoint supplies model and active tool names without tool arguments or results.
- A shared English/German Cloud deployment entry and German Home, Cloudflare, and Namecheap scenario guides align the release bundle with the bilingual website documentation.
- [Feature] LM Studio is available as an OpenAI-compatible provider with optional Bearer authentication and dynamic model discovery.
- [Feature] Multiple named App chat sessions per user and agent, with isolated transcripts, drafts, questions and compression; safe deletion, legacy-history migration and shared long-term memory.
- A dedicated English/German `openparrot` deployment-tool guide now covers every command, safe operating practices, troubleshooting and task-oriented examples for installation, updates, backups, JWT rotation, PKI maintenance and legacy migrations.
- A local deployment-update assistant now verifies published HTTPS release bundles, compares configuration, checks required environment values, waits for explicit approval, creates verified recovery sets, restores deployment configuration after activation failures, blocks unsupported migrations, and can prepare a separate fresh installation.
- German-language Markdown counterparts for the architecture, context, configuration, deployment, guide, maintenance, operations, and security documentation.
- Fish-shell equivalents are included alongside every Bash example in the backend documentation.
- German counterparts were added for the common deployment backup, internal PKI, and PKI file-manifest documentation.

### Changed
- Version 1.0 no longer exposes the built-in `virus_scan` tool or ships a ClamAV sidecar. File, archive and workspace safeguards remain in place; deployments that require malware scanning must scan untrusted files externally. Updates remove the old container as an orphan while retaining its data volume for optional manual cleanup.
- Workspace- and workflow-result search endpoints accept an optional directory path and restrict results to that directory and its descendants.
- Cloud `provision-permissions` now prepares the actual Compose ACME volume without an image download, preserves account/certificate data and rejects unsafe storage; `up` checks access as Traefik before starting services.
- Namecheap and Cloudflare ingress request its shared public certificate only from the Website router; API routers retain TLS and reuse that certificate, avoiding overlapping DNS challenges for the application hostname.
- Cloud Website containers provide bounded, UID-101-owned tmpfs mounts for standard Nginx cache and PID paths, fixing read-only filesystem startup failures while preserving the read-only root and non-root execution.
- Deployment validation accepts tags for the Website image while retaining digest validation for explicit Website digests and the digest requirement for backend images.
- The deployment smoke test now bypasses inherited HTTP proxy settings for all local and internal checks, reads the case-sensitive Linux Compose environment names correctly, and requests its certificate-authenticated internal bearer token for the required `session` audience.
- Deployment validation now verifies that the configured Settings wrapping-certificate password decrypts the existing PFX and stops before service startup with recovery guidance instead of allowing Settings to enter a crash loop.
- `openparrot up` now starts PostgreSQL first and reconciles the four restricted application-role passwords from the validated scenario environment before starting dependent services, repairing retained volumes after a configured database password changes without deleting data.
- Provider save failures now return the Settings validation reason to the app; LAN-hosted LM Studio setup instructions explain the exact origin allowlist entry.
- Ollama now supports optional Bearer authentication over HTTP or HTTPS. HTTP credentials for Ollama and LM Studio require exact entries in both the provider and insecure-credential origin allowlists.
- Provider profiles can be saved again in the explicitly enabled local Development compatibility mode: Egress accepts authenticated legacy internal calls only while the mTLS mesh is disabled; production service-identity checks remain enforced.
- Personal-vault tools work again in the explicitly enabled local Development compatibility mode. Workspace accepts the authenticated legacy internal caller only with the mTLS mesh disabled and still enforces run ownership, agent assignment, and vault selection; production service identities remain mandatory.
- Local source and local-image monitoring proxies now receive only the supplementary host Docker-socket group required by their non-root runtime, with the numeric GID made explicit in local configuration and in the shared deployment workflow.
- Authenticated app requests through the local source stack no longer fail with HTTP 503 when the documented development-only internal API-key compatibility mode is enabled.

## V2.0.0 (internal)

### Changed
- [Breaking] Website and Connect are now the only Internet-reachable backends. Public Settings and Route aliases were removed, and Tauri client 2.0.0 is the minimum supported client for this release.

## V2.1.0 (internal)

- Prepared the versioned backend and deployment bundle used as the internal baseline for subsequent changes.

## V1.0.1 (internal)

### Added
- [Feature] Tauri administrators can inspect 48 hours of whole-stack CPU, memory, filesystem, network, block-I/O, health, restart, and correlated run activity, with configurable sustained threshold alerts.

### Changed
- [Fix] Workflow workers now keep deliverables inside their node artifact scope and defer requested personal-vault publication to the assigned owner continuation, preventing vault-policy failures for allowlisted backoffice nodes.
