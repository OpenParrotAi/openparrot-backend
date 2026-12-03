# Runtime And Deployment

Version 1.0 supports built-ins and approved MCP tools. See [deployment instructions](../../deployments/README.md).

Optional [Linux host autostart](../../deployments/common/operations/host-autostart.md) starts Compose through the ordinary Docker daemon.

> **Upgrade warning:** Provider credentials written before origin-bound `v2:`
> envelopes are deliberately not migrated or decrypted. Administrators must
> re-enter every legacy provider key after upgrading, and must rotate—not merely
> re-enter—any key suspected of prior exposure. Rolling back to a release that
> does not understand `v2:` also requires provider-key re-entry.

See also:
- [README.md](../README.md)
- [architecture.md](../architecture/architecture.md)
- [production-deployment.md](cloudflare.md)
- [production-deployment-home.md](home.md)
- [providers-and-agents.md](../configuration/providers-and-agents.md)
- [operations.md](../operations/operations.md)
- [security-backend.md](../security/backend-security.md)

## Purpose

This page is the compact runtime reference for local development and deployed OpenParrotAI stacks. It focuses on service wiring, persistent data, and the settings that most often change behavior at runtime.

## Local Docker Stack

The checked-in source-development stack is [../docker/compose.local-source.yml](../../docker/compose.local-source.yml). Follow the [local setup](../../docker/README.md) to prepare the environment, runtime keys and bind-mount permissions before starting it.

The local stack serves the public website at `http://localhost:8080/`. Traefik forwards API paths to Connect, which then proxies or routes to the internal services. Administrative workflows use the Tauri desktop app against the same origin.

The source-development stack intentionally uses HTTP service-to-service URLs and leaves the internal mesh disabled. Legacy internal API-key authentication is also disabled by default; developers who need cross-service source-stack workflows must explicitly opt into the documented local compatibility mode in [../docker/README.md](../../docker/README.md), or use the Local Images scenario, which now uses HTTPS plus mTLS internally.

Run the smoke test after the stack is healthy:

```bash
OPENPARROT_SMOKE_INTERNAL_MTLS=false \
OPENPARROT_INGRESS_URL=http://localhost:8080 \
bash docker/smoke-test.sh
```

Fish:

```fish
env OPENPARROT_SMOKE_INTERNAL_MTLS=false \
OPENPARROT_INGRESS_URL=http://localhost:8080 \
bash docker/smoke-test.sh
```

For debugging one backend service from the host while the rest of the stack stays in Docker, use [../docker/Debugging-Locally.md](../../docker/Debugging-Locally.md).

## Production Stacks

Published-image deployments are self-contained under [../deployments](../../deployments/README.md):

- [local images](../../deployments/local-images/step-by-step.md)
- [private home network](../../deployments/home/step-by-step.md)
- [public cloud with Cloudflare DNS](../../deployments/cloud-cloudflare/step-by-step.md)
- [public cloud with Namecheap DNS](../../deployments/cloud-namecheap/step-by-step.md)

All published-image scenarios use PEM certificates under the selected scenario's `certs/` directory and are operated with the deployment bundle's `openparrot` helper. Local Images retains loopback-only HTTP ingress while using the same HTTPS/mTLS internal service mesh as home and cloud.

Backend services receive only the internal CA certificate and their own PEM leaf certificate/private key. The CA private key is not mounted at runtime. Internal HTTP uses mTLS and Identity-issued service tokens. Traefik receives a dedicated client leaf for its HTTPS connection to Connect; Egress receives its own named leaf.

Route and Settings have no Internet-capable network. They reach Egress on a dedicated internal control network; Egress alone joins its separate upstream network. Approved MCP calls also use Egress.

### Client compatibility

The internal Connect-only ingress change removed the old public `/api/settings/*` and `/api/route/*` aliases without redirects. The first public 0.9.0 release requires API contract 1 and app version **0.9.0** or newer. Install the backend before replacing an internal 2.1.0 app build manually with 0.9.0.

## Service Data

The default Compose layouts preserve container-visible paths while using separate host roots:

- Workspace alone receives managed user data at `/data/workspaces` and derives immutable UUID roots. Connect retains only attachment and Connect-owned state mounts; Route retains only agent/Route-artifact/scratch partitions and streams attachments through Connect.
- Settings and Session receive no workspace or data mounts. Identity receives only its database plus JWT signing/verification material and purpose-specific certificates.
- Egress and Monitor receive the public JWKS plus their existing purpose-specific mounts.
- selected files under `/certs` for the internal mesh CA plus each service's own leaf certificate/private key in published-image stacks

Durable service state lives in **PostgreSQL 18**, served by the `openparrotai-postgres` container that every Compose stack includes. PostgreSQL 18 is the only supported database major for OpenParrot 0.9.0. Each service connects through a fixed non-superuser role that owns only its own database:

- Route: `openparrot_route`
- Session: `openparrot_session`
- Settings: `openparrot_settings`
- Identity: `openparrot_identity`

Settings owns runtime configuration, Session owns durable user/run/audit/usage state, and Route owns queue state, scheduler state, dead letters, and workflow-run artifact folders under `/workspace/data/route/workflow-runs/{planId}`. The Postgres data directory is persisted in the `openparrotai-postgres-data` volume. The operator `OPENPARROT_POSTGRES_USER` credential is never passed to application containers.

An internal 2.1.0 installation on PostgreSQL 18 can update to 0.9.0 in place with its data. Internal OpenParrot 2.0 databases cannot be mounted, upgraded, or imported into 0.9.0. New installations need a fresh PostgreSQL 18 volume.

## Configuration Shape

Environment variables use the standard .NET mapping where `OPENPARROT__A__B` becomes `OpenParrot:A:B`.
All adjustable P2 limits are defined in the read-only startup policy described
in [P2 policy configuration](../configuration/p2-policy-configuration.md). Compatible Linux
release hosts additionally load `deployments/common/security/openparrot-default.apparmor`
and render with `deployments/common/compose/linux-apparmor.yml`; portable hosts
may omit only that AppArmor overlay.

Common runtime keys:

| Area | Keys |
|---|---|
| Service URLs | `OpenParrot:RouteBaseUrl`, `SessionBaseUrl`, `ConnectBaseUrl`, `SettingsBaseUrl`, `IdentityBaseUrl`, `EgressBaseUrl` |
| Optional updater | Connect: `OpenParrot:UpdaterBaseUrl`, `Updater:SharedSecret`; sidecar: `OpenParrot:Updater:*` manifest, state, image override, Compose project/files, local registry, systemd service, and `ExecuteCommands` settings |
| PostgreSQL | `OpenParrot:RouteConnectionString`, `SessionConnectionString`, `SettingsConnectionString`, `IdentityConnectionString` (each a Postgres connection string), `Postgres:CommandTimeoutSeconds` |
| Client auth | `OpenParrot:Security:ClientApiKeyEnabled`, `ClientApiKey`, `ClientUserId`, `ClientAllowedAgentIds`, `ClientScopes`, and Identity-issued bearer JWTs |
| Internal mesh | `OpenParrot:Security:InternalMesh:Enabled`, `TrustedCaCertificatePath`, `ServerCertificatePath`, `ClientCertificatePath` |
| Legacy internal auth | `OpenParrot:Security:AllowLegacyInternalApiKey` and `InternalApiKey` (explicit migration compatibility only; disabled by default) |
| Identity JWT | `OpenParrot:Identity:Jwt:PrivateKeyDirectory` or `PrivateKeyPath` (Identity only), `ActiveKeyIdPath` or `ActiveKeyId` (Identity only), `VerificationKeySetPath` (public JWKS), and `Issuer` |
| Identity sessions | `OPENPARROT_IDENTITY_ADMIN_ACCESS_TOKEN_LIFETIME_SECONDS`, `OPENPARROT_IDENTITY_ADMIN_IDLE_TIMEOUT_SECONDS`, `OPENPARROT_IDENTITY_ADMIN_ABSOLUTE_LIFETIME_SECONDS`, `OPENPARROT_IDENTITY_END_USER_ACCESS_TOKEN_LIFETIME_SECONDS`, `OPENPARROT_IDENTITY_END_USER_IDLE_TIMEOUT_SECONDS`, `OPENPARROT_IDENTITY_END_USER_ABSOLUTE_LIFETIME_SECONDS` (or `OpenParrot:Identity:SessionPolicies:{Admin\|EndUserApp}:{AccessTokenLifetimeSeconds\|IdleTimeoutSeconds\|AbsoluteLifetimeSeconds}`) |
| Authentication abuse controls | `OpenParrot:Limits:Http:AuthBodyBytes`, `OpenParrot:Identity:AuthRateLimits:Policies:<PolicyName>:{BurstLimit,BurstWindowSeconds,SustainedLimit,SustainedWindowSeconds}`, `OpenParrot:Identity:SecurityCleanup:IntervalMinutes`, and `OpenParrot:Identity:PasswordReset:RetentionHours` |
| Route worker | `OpenParrot:RouteWorker:WorkerCount`, `MaxRetries`, `RetryDelayMs`, `ShutdownDrainTimeoutSeconds` |
| Egress | `OpenParrot:EgressBaseUrl`; `OpenParrot:Egress:ProviderCaBundlePath`; provider timeouts under `OpenParrot:Llm:*`; adjustable response/header/redirect limits live under `OpenParrot:Limits:Egress:*` |
| Provider origins | `OpenParrot:Security:ProviderOrigins:AllowedOrigins` (the same comma-separated administrator allowlist is supplied to Settings and Egress; invalid entries fail startup) |
| User prompts | `OpenParrot:UserQuestion:InteractiveWaitMs`, `MaxQuestionsPerCall`, `MaxOptionsPerQuestion`, `MaxPendingPerRun` |
| Telegram delivery | `OpenParrot:Telegram:MaxTypingSeconds`, `OutboundMaxAttempts`, `OutboundRetryDelayMs`, `ChatActionRefreshSeconds` |
| Retention | Session: `OpenParrot:Retention:Session:*`; Route: `OpenParrot:Retention:{Enabled,RetentionDays,CleanupIntervalSeconds}`; see [operations](../operations/operations.md#chat-and-statistics-retention) |

Identity validates session policies during startup. All values must be positive and satisfy `access <= idle <= absolute`. Defaults are:

| Policy | Access | Idle | Absolute | Applies to |
|---|---:|---:|---:|---|
| `Admin` | 900 seconds | 3,600 seconds | 43,200 seconds | every Admin account, regardless of login route |
| `EndUserApp` | 900 seconds | 2,592,000 seconds | 15,552,000 seconds | non-admin app users |

Compose exposes these as `OPENPARROT_IDENTITY_ADMIN_*_SECONDS` and `OPENPARROT_IDENTITY_END_USER_*_SECONDS`. The deprecated `OpenParrot:Identity:Jwt:AccessTokenLifetimeSeconds` and `RefreshTokenLifetimeSeconds` keys are accepted as `EndUserApp` compatibility aliases for one release; they never affect Admin defaults.

The Tauri desktop and mobile shells use these Identity role policies; neither shell owns a separate session lifetime. Restart Identity after changing a value. Users should sign in again after changing an absolute lifetime so the new session family limit is applied cleanly. Chat messages do not expire automatically. Usage and archived run/task statistics default to 730 days; technical execution data still defaults to seven days. Before the app update, deploy Session migration **RetainedStatistics** and check `OpenParrot:Retention:Session:UsageDays=730` and `OpenParrot:Session:QueryLimits:MaximumStatisticsRangeDays=730`, including policy/environment overrides. See [retention and rollout](../operations/operations.md#chat-and-statistics-retention).

## Runtime Limits And Warnings

Provider budget caps in Settings are visibility-only Statistics metadata. They do not stop work.

Runtime blocking is handled by Session-owned per-user usage limits. Route checks the user's status before queue insertion and again before execution. Exceeded users cannot start new interactive messages, task dispatches, scheduled jobs, or workflow nodes until the next UTC-month reset or an admin manual reset.

Chat-history size warnings are Settings-owned workspace settings with defaults of enabled and `80000` prompt input tokens. Route posts observed App-channel prompt metrics to Session, and clients surface warning state from Session messages.

## OpenAPI And Verification

The canonical endpoint documentation is committed under [openapi/](../openapi). Regenerate with:

```bash
OPENPARROT_UPDATE_OPENAPI_SNAPSHOTS=1 dotnet test services/OpenParrot.Tests/OpenParrot.Tests.csproj --filter OpenParrotOpenApiSnapshotTests
```

Fish:

```fish
env OPENPARROT_UPDATE_OPENAPI_SNAPSHOTS=1 dotnet test services/OpenParrot.Tests/OpenParrot.Tests.csproj --filter OpenParrotOpenApiSnapshotTests
```

Verify snapshots with:

```bash
dotnet test services/OpenParrot.Tests --filter OpenParrotOpenApiSnapshotTests
```

Fish:

```fish
dotnet test services/OpenParrot.Tests --filter OpenParrotOpenApiSnapshotTests
```

For operational smoke tests, retention checks, usage-limit checks, and troubleshooting, use [operations.md](../operations/operations.md).
