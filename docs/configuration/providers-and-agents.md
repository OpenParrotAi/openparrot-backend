# Providers And Agents

See also:
- [architecture.md](../architecture/architecture.md)
- [runtime-and-deployment.md](../deployment/runtime-and-deployment.md)
- [tools.md](tools.md)
- [dependencies-tools-skills-etc.md](dependencies-tools-skills.md)
- [agent-orchestration.md](../guides/agent-orchestration.md)
- [workflow-templates.md](../guides/workflow-templates.md)

## Purpose

This page describes the current provider, model, agent, pricing, and runtime-exposure model.

## Providers

The Egress service includes provider adapters for:

- OpenAI
- Claude
- Gemini
- LM Studio
- Ollama
- OpenRouter

Settings stores provider configuration. Provider API keys are protected as Settings secrets; base URLs, available/enabled model lists, model-pricing rows, and monthly budget caps are operational metadata.

At run start, Route reads only non-secret provider/model metadata. For each model turn it sends a secret-free request to Egress; Egress atomically resolves the current base URL and origin-bound key from Settings immediately before the upstream call. Route never receives the provider key or combines a cached URL with a newly rotated credential.

## Model Catalogs And Base URLs

Each provider has a default base URL, and operators may override it in Settings:

| Provider | Default behavior |
|---|---|
| OpenAI | Chat completions endpoint, model discovery through `/models` |
| Claude | Messages endpoint, model discovery through `/models` |
| Gemini | Gemini API base URL, model discovery through the provider model list |
| LM Studio | Optional Bearer token, OpenAI-compatible chat through `/v1/chat/completions`, model discovery through `/v1/models`; the in-process fallback is `http://localhost:1234/v1`, while Compose uses `http://host.docker.internal:1234/v1` |
| Ollama | Optional Bearer token, model discovery through `/api/tags` and chat through `/api/chat`; the in-process fallback is `http://localhost:11434`, while shipped Compose profiles use `http://host.docker.internal:11434` so Egress can reach the host |
| OpenRouter | Chat completions endpoint, model discovery through `/models`, pricing imported when exposed by the catalog |

Custom origins must be present in the operator-controlled
`OpenParrot:Security:ProviderOrigins:AllowedOrigins` list (comma-separated in a
scalar configuration value, or a normal configuration array). The built-in
origin for each provider is allowed automatically. Egress resolves and pins
every connection; non-exempt targets fail when any DNS answer is special-use,
and provider discovery/completion never follows redirects. An exact custom
provider entry is the administrator's explicit permission to use a private
address, but does not relax TLS validation and never affects general web fetch.

New keys are stored in a `v2` envelope bound to provider kind and canonical
origin. Changing origin without a replacement clears the key; a legacy or
origin-mismatched envelope is inert and shown as requiring re-entry. Any stored
credential requires HTTPS by default. Keyless Ollama and LM Studio may use
HTTP. To send an Ollama or LM Studio key over HTTP, the exact canonical origin
must appear in both `OpenParrot:Security:ProviderOrigins:AllowedOrigins` and
`OpenParrot:Security:ProviderOrigins:InsecureCredentialOrigins`; this explicit
exception sends the key and model traffic without transport encryption. Other
providers can never use the exception. Shipped Compose profiles configure
`http://host.docker.internal:11434` and
`http://host.docker.internal:1234/v1` on both Settings and Egress and include
both origins in the normal allowlist. The insecure-credential list remains
empty. Change the corresponding `OPENPARROT_LLM_OLLAMA_BASE_URL` or
`OPENPARROT_LLM_LMSTUDIO_BASE_URL` and the allowlist together when a service
runs elsewhere. Configure the separate
`OPENPARROT_SECURITY_PROVIDER_INSECURE_CREDENTIAL_ORIGINS` only when an HTTP
credential is intentionally accepted. A private provider CA may
be mounted below `certs/providers` and selected with
`OPENPARROT_EGRESS_PROVIDER_CA_BUNDLE_PATH`; origin approval never disables
normal certificate verification.

For LM Studio on another LAN host, enter a plain URL such as
`http://192.168.178.212:1234/v1` in the provider profile. Add
`http://192.168.178.212:1234` to
`OPENPARROT_SECURITY_PROVIDER_ALLOWED_ORIGINS` on the deployment host, keeping
any other required origins in the comma-separated list, then restart Settings
and Egress. The allowlist entry is an origin without `/v1`; Egress must be able
to reach the host and LM Studio must serve requests on its LAN interface.
Leave the API key blank for keyless HTTP. A rejected profile now reports the
Settings validation reason through Connect instead of a generic 400 response.

Egress connects within 10 seconds and caps response headers at 64 KiB.
Discovery and built-in search have a 30-second/4-MiB response budget. Provider
completion accepts at most a 32-MiB broker request and 16-MiB upstream response;
its remote-provider timeout defaults to 300 seconds and Ollama to 180 seconds,
with configured values clamped to 1–3600 seconds. Upstream error bodies are read
only to 16 KiB and their free text is never returned to callers.

Built-in Google search reuses a stored Gemini key only when that key is bound
to `https://generativelanguage.googleapis.com`; a custom-origin Gemini key is
never sent to Google. Operators that need a separate fixed-origin Google key
may set `OPENPARROT_GEMINI_SEARCH_API_KEY`, which Compose exposes only to
Egress. Tavily credentials are resolved just in time from Settings.

If hosted-provider discovery cannot run because an API key is missing, Settings falls back to the built-in provider catalog. Ollama and LM Studio instead perform discovery without an authorization header because authentication is optional. A provider marked `ReentryRequired` is not used for discovery or completion until an administrator explicitly supplies a replacement key. Operators can still save explicit model and pricing selections.

## Pricing And Budgets

Route records provider, model, input tokens, output tokens, and estimated USD cost after model turns. Session aggregates those `UsageRecord`s for Statistics and user usage-limit status.

Cost estimation uses this order:

1. Settings provider model-pricing rows, stored as USD per million input/output tokens.
2. Configuration overrides under `OpenParrot:Pricing:<provider>:<model>:InputUsdPer1k` and `OutputUsdPer1k`.
3. The built-in static provider rate card where a matching provider/model rate exists.

If no price is known, cost is recorded as unavailable rather than zero.

### Statistics-only historical estimates

Statistics fills missing historical estimates on read using the currently stored
prices for the same provider/model. Both token counts and both nonnegative rates
must be available. Existing amounts, including zero, remain authoritative. Each
request uses one pricing snapshot, and rounds each estimate to six decimal places.
The example 1,867,964 input tokens at $0.10/million plus 37,200 output tokens at
$0.50/million costs $0.205396. This is an estimate, not a provider invoice.

The overview, provider/model table, agent/user rankings, calendar and provider
budgets share this behavior. “Current prices” marks supplemental estimates;
“partial” means some calls still have no estimate; “Not available” means no call
in that group has a known cost. Zero-cost calls still show $0.00. Budget remaining
amounts and percentage indicators are unavailable while costs are incomplete.

To correct missing estimates:

1. Open Settings → Providers, edit the provider and save both prices per million
   tokens for the model.
2. Return to Statistics. Saving prices refreshes cached statistics, including the
   calendar; use Refresh after changes made elsewhere.
3. Check the current-price/partial labels. Later price changes may change these
   supplemental estimates again.

This never modifies stored usage or user dollar limits. Consequently, Statistics
may show more cost than the user's usage-limit status. There is no database
migration, backfill action or provider billing request. If Settings is unavailable,
stored costs remain visible and missing costs stay unknown; a pricing request is
limited to five seconds and does not reuse a stale snapshot.

The internal `GET /api/settings/runtime/provider-pricing` endpoint returns only
`provider`, `modelPricing` and `updatedAt`. It projects no credential columns and
is restricted to Session with `provider-pricing:read`; Session receives no
provider connection or key access. Runtime calls continue using Route's existing
price estimation and persistence path.

Statistics API responses add three disjoint counters: `knownCostRecordCount`
(stored costs), `reestimatedCostRecordCount` (supplemented on read) and
`unavailableCostRecordCount`. Cost totals remain numeric sums of available
estimates; clients must consult these counters to distinguish unknown from free.
Provider `remainingUsd` is null when any cost is unknown. Deploy Identity,
Settings, Session and Connect before the updated app. Custom Session service
scope overrides must include `provider-pricing:read`; default scopes already do.

Provider monthly USD/token budget caps in Settings are dashboard metadata for Statistics. They are not request enforcement. Per-user `UserUsageLimit` records are the runtime blocking mechanism for monthly token or estimated-USD limits.

## Agents

Settings owns the live `AgentConfiguration` records. Legacy files under `docker/workspace/agents/<agentId>` are retained for samples, import, export, and validation, but Route does not treat them as the runtime source of truth.

Important agent fields:

- `AgentId`, `DisplayName`, and `Description`; descriptions are required on save and serve as the compact capability summary used for metadata-first delegation selection
- `Kind`: `UserAgent` for direct user work or `BackofficeAgent` for delegated worker-only execution
- provider and model
- optional secondary provider and model for availability failover
- system prompt and Settings-backed agent documents
- `ToolAllowlist`, including literal tool names and `*` glob patterns
- `AllowedToolRiskLevels`
- `SkillAllowlist`
- `DelegationAllowlist`
- capabilities and maximum tool iterations
- optional owner user id for private agents

Connect filters visible agents by ownership and explicit user assignment. Route loads the runtime agent config from Settings when work begins.

### Per-Agent Provider Failover

An agent may configure one optional secondary provider/model pair. Every model turn starts with the primary pair. Route attempts the secondary once only when the primary cannot be reached, times out, returns HTTP 408 or 429, or returns a 5xx response. Missing credentials, other 4xx responses, malformed responses, internal processing errors, and caller cancellation do not trigger failover.

The next model turn tries the primary again, including turns that follow a secondary provider tool call. The same policy applies independently to every history-compression chunk. A secondary response is a normal model response: usage, pricing, run steps, and compression metadata use the provider and model that produced it. Failed primary attempts remain visible as failed model-response run steps, but failover does not add text to the user-facing answer.

Secondary provider and model values must be configured or cleared together and cannot duplicate the primary pair. If the secondary is absent or also fails, Route uses its existing run retry and terminal-failure behavior. There is no workspace default, tertiary chain, health probe, or circuit breaker.

For an agent with delegation targets, the Settings runtime snapshot also includes compact summaries for exactly the IDs in its `DelegationAllowlist`. Route exposes only those summaries to the orchestrating model and applies a prompt-visible length limit; target system prompts, Markdown instructions, skills, tools, and provider settings are not part of the routing catalog.

The `DelegationAllowlist` also constrains workflow-template node targets: Route rejects template saves and runs whose nodes target agents outside the owner agent's allowlist, and both workflow editors populate their node-target pickers from `GET /api/agents/{agentId}/delegation-targets`.

`UserAgent` is the compatibility default for existing records and payloads that omit `kind`. It is the only kind that may receive chats, tasks, and scheduled jobs or own a workflow. `BackofficeAgent` may still be assigned and targeted through delegation policy, but it is available only as a delegated child or workflow-node worker. Assignment controls which user may use an agent; kind independently controls which product surfaces may invoke it.

## Skills

Skills are markdown instruction assets stored in Settings. They have four independent policy dimensions:

- `Type`: `AgentSkill` or `UserSkill`
- `Availability`: `User` or `Global`
- `Editability`: `User` or `Global`
- `AgentAllowance`: `AlwaysAllowed` or `AllowanceRequired`

Route may expose visible, allowance-valid `AgentSkill` records for autonomous model selection. `UserSkill` records are reserved for explicit slash/prompt invocation by a user and are filtered by the same visibility and allowance rules. `SkillAllowlist` means "this agent may use these allowance-required skills." Visible `AlwaysAllowed` skills are available without per-agent approval. The apps therefore show only approval-required skills in agent approval controls.

## Tools

Route exposes tools only after resolving the agent's allowlist, channel policy, risk-level policy, capabilities, and current MCP approval. Built-ins and approved MCP tools share the model-facing tool contract. Unresolved existing assignments remain stored when other agent settings change.

Built-in workflow artifacts retain their existing storage and authorization boundaries; MCP remains a separate approved remote integration.

## User Context

User-scoped runs may receive:

- recent session history from Session
- per-(user, agent) memory from Settings
- active runtime personal-vault guidance from Settings
- current workspace/user assignment checks from Connect

App-channel runs also feed prompt input-token metrics back to Session for chat-history warning display.

## Workflow And Delegation Runs

Agent-to-agent delegation keeps child runs auditable while suppressing delegated intermediate replies from the user-visible transcript.

Workflow templates run a directed graph of delegated nodes. Route owns workflow artifacts under `data/route/workflow-runs/{planId}`. Downstream nodes receive upstream summaries and artifact references, not full upstream bodies copied through chat history.

## Operational Checks

After provider or agent changes:

1. Confirm Settings shows the expected provider, enabled model, pricing rows, and budget caps.
2. Confirm the target user is assigned to the agent in the Users page.
3. Inspect `GET /api/admin/route/{agentId}/tools` through the administrator gateway for effective tool exposure.
4. Run one message and inspect Route run steps plus Session usage records.
5. If blocking behavior matters, configure a low per-user usage limit and verify Route rejects new work once exceeded.
