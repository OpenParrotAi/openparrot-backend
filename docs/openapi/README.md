# OpenParrot OpenAPI / Swagger Artifacts

MCP endpoints remain available. Native external-tool package, signer and execution endpoints are disabled; ToolRunner exposes no OpenAPI document.

This directory contains the canonical, committed OpenAPI 3.0 (Swagger) JSON
documents for every HTTP service in the OpenParrot platform, including
internal-only broker APIs.

| File | Service | Purpose |
|------|---------|---------|
| `OpenParrot.Identity.openapi.json`  | `OpenParrot.Identity`  | Auth, users, sessions |
| `OpenParrot.Settings.openapi.json`  | `OpenParrot.Settings`  | Source-of-truth: agents, providers, channels, jobs, skills, tools, MCP servers, chat-history settings, workspaces, vault profiles |
| `OpenParrot.Connect.openapi.json`   | `OpenParrot.Connect`   | The sole external API ingress; proxies to Identity/Settings/Route/Session, owns Telegram/Email channels and workspace file APIs |
| `OpenParrot.Session.openapi.json`   | `OpenParrot.Session`   | Session, task, run, audit, notification, usage, usage-limit, chat-history metric, statistics storage |
| `OpenParrot.Route.openapi.json`     | `OpenParrot.Route`     | Route worker queue, dead letters, tool execution, SSE event stream, user-question answers, delegation plans, workflow artifacts |
| `OpenParrot.Egress.openapi.json`    | `OpenParrot.Egress`    | Internal provider discovery/completion, bounded built-in web/search and approved MCP egress |

Each document is the OpenAPI document emitted by the corresponding service.

## Regenerating

From the repository root, run the in-process snapshot tests with update mode:

```bash
OPENPARROT_UPDATE_OPENAPI_SNAPSHOTS=1 dotnet test services/OpenParrot.Tests/OpenParrot.Tests.csproj --filter OpenParrotOpenApiSnapshotTests
```

Fish:

```fish
env OPENPARROT_UPDATE_OPENAPI_SNAPSHOTS=1 dotnet test services/OpenParrot.Tests/OpenParrot.Tests.csproj --filter OpenParrotOpenApiSnapshotTests
```

Review the changed JSON, then rerun the same test without the environment
variable. Docker must be running: the database-backed tests start PostgreSQL 18 through Testcontainers. No external credentials are needed. Normal verification compares the committed files without regenerating them.

## Verifying the artifacts in CI

`services/OpenParrot.Tests/OpenParrotOpenApiSnapshotTests.cs` boots each
service in-process via `WebApplicationFactory<TEntryPoint>`, fetches the
live `/openapi/v1.json`, and asserts it matches the committed snapshot.

```bash
dotnet test services/OpenParrot.Tests --filter OpenParrotOpenApiSnapshotTests
```

Fish:

```fish
dotnet test services/OpenParrot.Tests --filter OpenParrotOpenApiSnapshotTests
```

If a test fails, regenerate the artifacts and commit the diff:

Run the update command above and review the diff. Shared tool reads and MCP administration/discovery/approval operations remain.

## Browsing the spec in a UI

When a service is running locally with `OpenParrot:OpenApi:Enabled=true`
(any Development-environment startup), Swagger UI is exposed at:

```
http://localhost:<port>/swagger
```

The OpenAPI document itself is at `/openapi/v1.json`.

## Security model

The artifacts use the standard OpenAPI 3 security schemes:

- `Bearer` — OpenParrot JWT issued by `POST /api/identity/auth/login`. Set
  in the "Authorize" dialog of Swagger UI.
- `ClientApiKey` — the `X-OpenParrot-ApiKey` header used by trusted integrations
  and app clients.
- `InternalMesh` — internal mTLS. The mesh boundary validates the client
  cert automatically; the spec documents this but consumers do not need to
  set any header.

### Auth scope annotations

Every operation that goes through `OpenParrotSecurity.Authorize(...)`
carries:

- a `security` requirement listing the `Bearer` scheme with the resolved
  scope(s) as the security scope value, and
- an `x-required-scopes` extension listing the same scope strings for
  tools that read the spec without honouring the security requirement.

Operations whose body calls `IsInternalServiceCall(httpContext)` are
additionally tagged with the `internal` tag and the `x-internal: true`
extension. The `OpenParrotDocumentFilter` rolls the count of internal
operations into the document description so consumers can see at a
glance how many routes are not for them.

## Caveats

- The `servers` block is normalised to an empty array by the snapshot
  test before comparison, so port-base changes do not produce spurious
  diffs.
- Generated documents reference the assemblies' shared DTOs via
  `$ref` to `components.schemas.*`. Schema names are the unqualified
  C# type names, so a record `OpenParrot.Shared.Contracts.AgentRequest`
  becomes the schema `AgentRequest` in every spec.
- Internal mTLS in the spec is purely documentary — Swagger UI does
  not present a way to attach a client certificate, so calls that
  require mTLS can be exercised only by callers on the internal mesh.

Chat session management and compatibility are documented in [API and migration guide](../guides/chat-sessions.md). The four management operations are exposed through Connect; internal Session and Route operations retain service authorization.

## Account lifecycle

The Connect and Identity documents include authenticated self-deletion, internal lifecycle checks and targeted attachment cleanup. User DTOs include the erasure job status, automatic UTC start, actual start and failure state. See [account deletion](../operations/account-deletion.md) for scopes, status codes and deployment order.
