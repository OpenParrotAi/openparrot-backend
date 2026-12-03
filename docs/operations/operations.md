# Operations

See also:
- [README.md](../README.md)
- [README.md](README.md)
- [runtime-and-deployment.md](../deployment/runtime-and-deployment.md)
- [production-deployment.md](../deployment/cloudflare.md)
- [backup-and-restore.md](backup-and-restore.md)
- [telegram.md](../guides/telegram.md)
- [scheduling.md](../guides/scheduling.md)
- [Security overview](../security/backend-security.md) — operating requirements and current limitations

This page focuses on operation and maintenance. For primary setup and behavior details, prefer the source docs linked above and use this page for verification, troubleshooting, and runtime checks.

## Testing

When developing from macOS or Windows, run the full suite on the Linux VM
described in the [remote development guide](../../docker/remote-development.md).
The optional editor Dev Container has no Docker socket; PostgreSQL-backed tests
use Testcontainers and therefore need the VM's ordinary Docker daemon.

The repository includes an xUnit-based test project at [../services/OpenParrot.Tests](../../services/OpenParrot.Tests).

Current coverage areas:
- `OpenParrotSecurityTests`
	Covers API key authorization and scope behavior.
- `ConnectApiTests`
	Covers Telegram webhook routing and channel-specific delivery validation in Connect.
- `RouteWorkerServiceTests`
	Covers queued request processing, Telegram outbound delivery, retry behavior, and dead-letter handling.
- `SessionStoreTests` and `SessionApiTests`
	Cover durable run and run-step persistence, chat-history metric projection, scoped clear behavior, and Session run APIs.
- `UserUsageLimitServiceTests`
	Cover per-user monthly token/USD limit status, warning/exceeded thresholds, manual resets, partial-cost handling, and threshold notifications.
- `StatisticsServiceTests`
	Covers Session usage aggregation and configured provider budget calculations for USD and token caps.
- `ToolRegistryTests`, `ToolArgumentValidatorTests`, and `ToolExecutorTests`
	Cover tool registry loading, nested schema validation, built-in tool execution, and MCP approval policy.
- `AgentRunOrchestratorTests`, `OpenAiProviderClientTests`, `ClaudeProviderClientTests`, and `GeminiProviderClientTests`
	Cover orchestration loops and normalized provider behavior across all currently supported providers.
- `OllamaProviderClientTests`
	Covers local Ollama default-endpoint behavior, Settings-based `BaseUrl` overrides, and tool-call parsing.
- `IdentityApiTests`
	Covers admin login, refresh-token/session lifecycle, pairing-code redemption, password reset token redemption, avatar endpoints, and protection against removing the final enabled Admin.

Run the full test suite with:

```bash
dotnet test services/OpenParrot.slnx
```

Fish:

```fish
dotnet test services/OpenParrot.slnx
```

PostgreSQL-backed tests always use PostgreSQL 18. Alternate database-major image overrides are intentionally unsupported.

Current verified baseline:
- `dotnet test services/OpenParrot.slnx` is the expected full-suite validation command for the repository.
- PostgreSQL compatibility is verified against PostgreSQL 18; startup tests prove other majors are rejected.

The current tests are strongest around:
- authorization boundaries
- worker processing behavior
- Telegram delivery paths from Route to Connect
- file-backed agent configuration persistence
- run persistence and orchestration behavior
- tool allowlists, validation, and built-in execution
- MCP approval/revocation enforcement

The current tests are lighter around:
- end-to-end HTTP integration across all three services in one run
- webhook deployment behavior behind a real public endpoint
- production-grade LLM provider behavior under real upstream failures

Recommended smoke tests after configuration changes:
1. submit a message through `POST /api/messages`
2. verify Route accepts and processes the request
3. verify Session contains the generated reply
4. verify `/new` clears the scoped session immediately when used from Telegram or an app client
5. if `llm_session_info` is allowlisted, verify the agent can report provider, model, token usage, and context window for the current session
6. if Telegram is enabled, verify outbound delivery reaches the expected chat
7. if `OPENPARROT_SMOKE_TOOL_NAME` is configured, verify the Docker smoke script sees a completed built-in or approved MCP tool step for that tool
8. if user/password policy changed, trigger or request a password reset in the Tauri app and redeem the emailed token manually
9. if usage-limit policy changed, set a low limit on a test user, verify `/api/users/me/usage-limit` reports the state, and confirm new agent work returns a usage-limit response once exceeded
10. if chat-history warning settings changed, lower the threshold in Settings, run an App-channel chat, and verify the message list carries `warnForChatHistorySize=true`

For the Docker Compose stack, you can also run the bundled smoke test from [../docker/smoke-test.sh](../../docker/smoke-test.sh). It checks Connect health through Traefik, verifies `POST /api/messages` returns `202`, verifies Session accepts an internal audit write through the certificate-authenticated service-token path, and can optionally validate one available built-in or approved MCP tool end-to-end through a correlation-scoped run lookup. For production first-start checks, use [production-deployment.md](../deployment/cloudflare.md).

## Chat and statistics retention

Chat messages in all channels remain until explicitly deleted. There is no automatic message-retention switch or expiry. Clearing a chat, deleting a question/answer pair or chat, and account erasure remain available. Managed attachments remain protected while referenced by messages; unreferenced attachments expire under the existing Connect policy. Separately stored workflow artifacts retain their own lifecycle.

Session retains usage records and minimal run/task statistics for **730 days by default**. Before deleting terminal execution data, it archives only IDs, user/agent attribution, status and timestamps in the same transaction. Prompts, descriptions, results and error text are not copied. Statistics combines current and archived records without double counting. Runs and tasks are filtered by creation time, including the start and excluding the end of the selected range. Archive expiry uses creation time; usage expiry uses occurrence time. Active work is not deleted because of its age. Account erasure also removes the associated archives; usage anonymization is unchanged.

Session configuration:

| Key under `OpenParrot:Retention:Session` | Default | Purpose |
| --- | --- | --- |
| `TerminalContentDays` | 7 | Completed technical runs, steps and terminal tasks; never chat messages |
| `ResolvedStateDays` | 30 | Resolved questions, read notifications and completed compression operations |
| `AuditDays` | 90 | Audit events |
| `UsageDays` | 730 | Usage records and archived run/task statistics |
| `MonitoringHours` | 48 | Technical monitoring data |
| `CleanupIntervalSeconds` | 3600 | Session cleanup interval |
| `CleanupBatchSize` | 1000 | Maximum rows per cleanup category/batch |

`OpenParrot:Session:QueryLimits:MaximumStatisticsRangeDays` defaults to **730** and accepts 1–730 days. `UsageDays` remains configurable from 1 to 3650 days. Keeping data and allowing an individual query range are separate settings. The older `OpenParrot:Retention:{Enabled,RetentionDays,CleanupIntervalSeconds}` controls Route cleanup, not Session message retention. Connect uses `OpenParrot:Retention:AttachmentDays` (30 days by default) and removes only unreferenced attachments. If a reference service is unavailable or returns invalid data, attachment cleanup deletes no files.

To introduce this change:

1. Back up the Session database and attachment storage.
2. Update Session and apply migration **RetainedStatistics** before updating the app. It adds `RunStatistics` and `TaskStatistics`; existing rows are archived when next eligible for technical cleanup.
3. Check mounted policy files and environment overrides. Set `OpenParrot:Retention:Session:UsageDays=730` and `OpenParrot:Session:QueryLimits:MaximumStatisticsRangeDays=730`; environment equivalents use double underscores. Restart Session to apply the values. Changing shipped defaults does not override an existing policy file or environment variable.
4. Update the app. Statistics offers **1 year** (365 days) and **2 years** (730 days); the default stays 30 days and the calendar stays 53 weeks. Provider budgets remain current-month values, not historical snapshots. Tasks now follow the selected creation-date range.
5. Verify old chat messages and attachments remain accessible, statistics totals survive a cleanup pass, and expired technical rows still disappear. Monitor database/attachment storage and backup size as retained history grows.

Already deleted history cannot be reconstructed. The full two-year history builds up from data still available at rollout. Stored costs retain their values; missing costs estimated at current model prices can still change. Rolling back to an older Session version re-enables automatic message deletion. Do not downgrade without protecting the retained data.

## Troubleshooting

Common issues in the current runtime usually fall into one of these categories.

Telegram message arrives but nothing happens:
- Check that the target Telegram channel profile is enabled, assigned to the intended agent, and has polling enabled when polling is expected.
- Verify that the channel profile has a stored bot token and that the chat ID appears in the allowed user/chat table.
- Verify that the mapped workspace user is assigned to the target agent through `UserAgentAssignments`.
- Check Connect logs for Telegram polling failures and inspect `/workspace/data/connect/telegram-inbound-offsets.json` for stale or unexpectedly advanced offsets.
- If the source was recently rebuilt, confirm the running `openparrot-connect` container image is current; stale containers can keep old hosted-service behavior.

Telegram message is accepted but routed to the wrong agent:
- Check which Settings-backed Telegram channel profile owns the bot token that accepted the message.
- Confirm the channel profile's assigned agent is the expected one.
- Confirm the allowed `(userId, chatId)` row maps to the expected workspace user.
- For the full isolation model, see [telegram.md](../guides/telegram.md).

Telegram typing indicator keeps running after the answer:
- Confirm Route is running a build where chat-action cleanup resolves the Telegram chat ID through Settings allowed-user mapping.
- Inspect the run steps: a completed Telegram run should contain `final-response`, `telegram-outbound` requested, and `telegram-outbound` completed steps.
- Check Connect audit events for `TelegramChatActionStarted`, `TelegramChatActionStopped`, or `TelegramChatActionExpired`.
- If `TelegramChatActionExpired` appears without a stop event, Route likely could not call the stop path or used an older build.

Email inbound/outbound does not work:
- Verify the agent has at least one routing rule that targets it: `GET /api/agents/{agentId}/channels/email/accounts`. Each entry includes `accountEnabled` and `hasEnabledRule` — both must be `true` for inbound mail to reach the agent.
- Confirm the referenced `EmailAccount` is `enabled=true` and its IMAP/SMTP credentials save correctly (use the "Test connection" button in the Settings page).
- Confirm per-account polling is enabled: `GET /api/channels/email/accounts/{accountId}/polling`. IMAP polling runs per account (one connection shared by all agents whose rules target that account). The effective interval is `max(30s, pollingIntervalSeconds)`, default 300 s. Messages above the stored `LastSeenImapUid` watermark are evaluated against the account's routing rules; **the watermark advances to the max UID seen per batch, including unmatched messages (drop semantics)**.
- If duplicates appear after a reconnect, compare the account polling state with Route idempotency/audit records. Connect routes each IMAP UID with a stable `(accountId, imapUid, targetAgentId)` idempotency key, but IMAP UIDVALIDITY resets still require operator inspection of the polling state.
- Routing is first-match-wins in priority order (ascending). Rules are managed under `GET/POST /api/channels/email/accounts/{accountId}/rules` and reordered via `POST .../rules/reorder`. Filters are case-insensitive; folder is exact match, from/to/subject are substring. An empty filter means "match any".
- If an agent is routed to multiple accounts, the email tools require an explicit `accountId` argument; if routed to exactly one, it can be omitted.
- Agents must allowlist the `email_fetch`, `email_send`, or `email_mark` built-in tools explicitly; `email_send` and `email_mark` are treated as mutations and require the same confirmation gates as other write tools.
- Outgoing mail always uses the target account's configured `FromAddress`. The agent cannot override it through tool arguments.
- `email_mark` opens the mailbox in READ/WRITE mode and issues `+FLAGS`/`-FLAGS (\\Seen)`. This counts as state mutation on the mailbox; prefer `email_fetch` with `unseenOnly=true` followed by an explicit `email_mark` only when the message has been processed successfully.
- Legacy 1:1 agent↔account bindings are migrated automatically on Settings startup to catch-all rules (priority 100) under the previously bound account.
- SBOM entries: MailKit / MimeKit 4.16.0 (MIT), pinned above the patched version for `GHSA-9j88-vvj5-vhgr` (STARTTLS response injection).

Password reset email is not sent:
- Verify **Settings -> E-Mail -> Password reset sender** is enabled and saved with `From address`, SMTP host, port, security, and credentials.
- If **Test SMTP** returns HTTP 500, check Connect logs for `OpenParrot:EgressBaseUrl is required`. Connect needs `OPENPARROT__EgressBaseUrl` (default `https://openparrotai-egress:8443` in secure deployments), membership in `openparrotai-egress-control`, and an Egress `service_healthy` dependency. Local-source deployments use `http://openparrotai-egress:8080`.
- To apply the deployment wiring fix, update the installed Compose files and recreate Connect using the existing scenario and environment: from the deployment bundle directory, run `./openparrot <scenario> up --no-deps --force-recreate openparrotai-connect` after verifying Egress is healthy. An image-only update does not replace Compose files. No application image rebuild or database migration is required. Retry **Test SMTP**; it should report SMTP success or a connection/authentication failure instead of HTTP 500.
- Confirm the fixed account id `system-password-reset` is present through the administrator gateway at `GET /api/admin/settings/channels/email/system-password-reset` and is not being configured as a normal routed mailbox.
- Confirm Connect can resolve the account through Settings runtime data; the admin reset endpoint fails before token issuance if the account is unavailable, while the login-screen request endpoint still returns a neutral response.
- Check Connect logs for email delivery worker failures after an endpoint returns `202 Accepted`; accepted means queued or intentionally neutral, not necessarily delivered by SMTP.
- Verify the email contains the manual token and expiry, then enter it in the Tauri desktop app's password-reset form.
- For self-service requests, unknown email addresses, disabled users, missing SMTP configuration, and upstream failures intentionally produce the same neutral response as a successful request.

Let's Encrypt certificate is not issued:
- Compare the host setup against [production-deployment.md](../deployment/cloudflare.md), especially the Traefik dynamic router host rules and Cloudflare DNS-01 environment values.
- Confirm the production Traefik dynamic router uses the real `Host(...)` rule and `tls.certResolver=cloudflare` instead of the local localhost-only router file.
- Confirm the DNS A/AAAA record for the public host points at the Traefik host and Cloudflare hosts the authoritative zone.
- Confirm `CLOUDFLARE_DNS_API_TOKEN` has permission to edit DNS records in that zone and is visible to the Traefik container as `CF_DNS_API_TOKEN`.
- Confirm `OPENPARROT_TLS_ACME_EMAIL` is set to a real contact address and the `traefik-acme` volume is writable.
- Inspect Traefik logs for ACME challenge failures, especially invalid token scope, wrong zone, or DNS propagation delays.
- Verify the final certificate with `openssl s_client -connect <host>:443 -servername <host>` and check that the issuer is Let's Encrypt.

Admin access is accidentally constrained:
- Identity rejects deleting, disabling, or demoting the last enabled Admin. If an operation returns `409 Conflict`, create or enable another Admin before retrying.
- Disabled Admin users cannot sign in. At least one Admin must be both `role=Admin` and `disabled=false`.

Requests are queued but no reply is produced:
- Verify Route is running, because the worker lives inside `OpenParrot.Route`.
- Check Route logs for worker failures, retry messages, or dead-letter moves.
- Inspect `GET /api/admin/route/dead-letters` for requests that exceeded retry limits. The Operations page can replay a selected row or replay all visible rows after confirmation; replay resets the retry count and moves the request back into Route's queue.
- If the channel was Web, App, or Telegram, confirm whether the request was a literal `/new`; that path is intentionally handled in Connect and will not produce a queued model run.

Agent work is blocked by usage limits:
- Check the user's status through the Users page or `GET /api/admin/users/{userId}/usage-limit`.
- `Warning` means the user has crossed 80% but work still runs; `Exceeded` means Route rejects or blocks new agent work until the next automatic UTC-month reset or an admin manual reset.
- Token limits use input plus output tokens from Session `UsageRecord`s. USD limits use estimated cost and should be treated as estimate-based when `hasPartialCost=true`.
- For task dispatches, inspect the task's failure reason after a usage-limit response. For scheduled jobs, inspect notifications for "Job skipped". For workflows, inspect the node result and artifact `result.json` for the usage-limit failure.
- Provider budget cards on Statistics do not enforce blocking. Use per-user usage limits when runtime blocking is desired.

Agent run fails before a final reply is produced:
- Inspect Route run and run-step inspection endpoints first, because they give you the current orchestration view without needing to call Session directly.
- Query `GET /api/runs/{runId}` to confirm the overall run status and failure reason.
- Query `GET /api/runs/{runId}/steps` to inspect the exact model/tool sequence and the last failed step.
- Check whether the agent `ToolAllowlist` references unknown tool names.
- Administrators can query `GET /api/admin/route/{agentId}/tools` to confirm the effective tool set Route actually exposes.
- If a skill-driven run unexpectedly fails, verify the referenced skill markdown still has valid YAML frontmatter and was not edited into plain markdown.
- If a `settings_write` skill update fails with `description is required`, verify Route is running a build that preserves the existing skill description for markdown-only updates; otherwise retry with the current skill `description` included.
- Check for schema-validation failures such as nested required fields, enum mismatches, or rejected extra properties.
- If a model step reports an egress failure, inspect Egress health/logs and the provider credential state. Do not add an Internet network to Route or Settings as a workaround.
- If a provider key is `ReentryRequired`, rotate it if exposure is possible, then explicitly enter the replacement over HTTPS; allowlisting the old origin never revives quarantined ciphertext.
- For a private provider, confirm the exact canonical origin is in `OPENPARROT_SECURITY_PROVIDER_ALLOWED_ORIGINS`, the address is reachable from Egress, and any private CA is mounted below `certs/providers` and selected explicitly.
- For MCP failures, inspect current server approval, definition revision and Egress logs.

Workflow output is missing or too small:
- Inspect the plan document for `artifactManifestWorkspacePath`, per-node `resultWorkspacePath`, and `outputDirectoryWorkspacePath`.
- Node prompts intentionally receive upstream summaries and artifact refs instead of full upstream bodies. Use the workspace path with `file_read` when the worker or owner resume run needs full content.
- Workflow nodes and delegated helpers may read direct predecessor results/output folders and write only the current node output folder. Final resume runs are plan-wide read-only. Access to Route metadata, unrelated nodes, or other plans fails by design.
- If an old workflow artifact folder disappeared, check Route retention settings and whether the plan was terminal before the cutoff.

Replies are generated but not delivered to Telegram:
- Verify `OpenParrot:ConnectBaseUrl` is reachable from Route.
- If the failure happens during a deployment or container recreate, check whether Connect was restarting; Route retries Telegram outbound delivery for `OpenParrot:Telegram:OutboundMaxAttempts` with `OpenParrot:Telegram:OutboundRetryDelayMs` between attempts.
- Verify the Settings-backed Telegram channel profile has a stored bot token and is assigned to the agent that produced the run.
- Check whether Connect queued the outbound message and whether the delivery worker emitted a Telegram outbound audit event.
- Check whether Telegram rejected `sendMessage` due to invalid chat ID, bot permissions, or formatting.
- If Route succeeds but delivery still fails, compare the final run status with Connect logs; a `telegram-outbound` run step failure is separate from model or skill execution problems.

Session info or session reset behaves unexpectedly:
- Confirm the agent allowlists `llm_session_info` and `session_restart`.
- Confirm the agent has capability `session.access`.
- Inspect `GET /api/admin/route/{agentId}/tools` for the effective tool set Route actually exposes.
- If `/new` works but the tool does not, inspect the most recent `model-request` run step to confirm the tool was actually offered to the model.
- Remember that `llm_session_info` reports the latest observed model usage for the current session, not a cumulative total across all historical turns.

Agent configuration changes do not take effect:
- Confirm `OpenParrot:SettingsBaseUrl` is configured for Connect and Route.
- Verify the expected agent exists in `OpenParrot.Settings` and that the recent import or update succeeded.
- If you are validating a legacy import or exported sample, compare it against the current Settings-backed agent record instead of expecting Route to reload workspace agent files.
- For the current runtime model, see [providers-and-agents.md](../configuration/providers-and-agents.md).

Scheduled jobs do not run:
- Verify the agent has jobs stored in `OpenParrot.Settings`.
- Confirm the expected job is present in YAML frontmatter and has `enabled: true`.
- Confirm the structured job record has a non-empty `creatorUserId`; jobs without a creator user are skipped intentionally.
- If the job came from a legacy import, resave it through the admin `Jobs` page or the structured jobs API so `creatorUserId` is written.
- Check Route logs for scheduler-loop parsing or enqueue failures.
- Check whether the creator user's usage limit has been exceeded; skipped jobs emit a notification and advance scheduler state for that occurrence.
- Confirm Route can write to its PostgreSQL database (`openparrot_route`), because scheduler state is persisted there.
- If you are still validating a legacy file import, verify `docker/workspace/agents/<agentId>/JOBS.md` matches the imported document.
- For the file format and scheduler semantics, see [scheduling.md](../guides/scheduling.md).

Statistics costs or budgets are missing:
- Confirm Route can write usage records to Session; usage writes are best-effort and warnings appear in Route logs if `POST /api/usage` fails.
- Confirm model prices match the installation currency in provider settings. Bundled rates and legacy `InputUsdPer1k`/`OutputUsdPer1k` overrides apply only to USD. Missing prices stay unknown.
- Configure a provider money cap in Settings or `OpenParrot:Pricing:MonthlyMoneyCap:<provider>`. The cap uses the installation currency; legacy `MonthlyCapUsd` is read only for USD when its neutral replacement is absent. See [localization and currency](../localization.md) for upgrade and locking rules.
- Configure `OpenParrot:Pricing:MonthlyTokenCap:<provider>` to show remaining tokens such as `100,000 tokens left`.
- Remember that budgets are provider-level informational dashboard caps. They do not block Route from sending provider requests; use per-user usage limits for runtime blocking.
- Remember that live provider billing sync is not implemented; Statistics cost is an estimate based on recorded usage and configured/static rates.

Users cannot see or use the expected agents:
- Verify the agent itself is shared or owned by that same user; a private agent owned by someone else is blocked before assignments are considered.
- Verify the user's explicit assignment list through `GET /api/admin/users/{userId}/agents`.
- Remember that an empty assignment list means the user cannot use any agents, including shared ones.
- If the problem only affects task boards, session history, or direct message sends, verify the relevant Connect endpoint is one of the assignment-enforced paths and inspect Connect logs for `403` responses.
- If the issue appears only in the admin UI, reload the Users page and confirm the `Manage agents` dialog reflects the current allowlist and ownership state.

Retention cleanup does not remove expired rows:
- For Route, verify `OpenParrot:Retention:Enabled`; Session cleanup is always active for technical/statistical data.
- Check the relevant Session per-category cutoff or Route `RetentionDays`; chat messages never expire automatically.
- Check service logs for `retention cleanup failed` warnings.
- Remember that only terminal runs are purged from Session; running or incomplete runs are intentionally preserved.
- Remember that Route cleanup only targets dead-letter rows; queued work and scheduled-job state are intentionally preserved.

Requests through the local Traefik ingress fail or do not reach the expected service:
- Verify Traefik is running in the Compose stack.
- Confirm [../docker/traefik/traefik.yml](../../docker/traefik/traefik.yml) routes `/` to `http://openparrotai-website:8080` and every public API prefix to Connect. No router may target Settings or Route; their `/api/settings/*` and `/api/route/*` paths are internal service contracts only.
- If `curl -I http://localhost:8080/` returns website headers and `/healthz` reaches Connect, Traefik is serving the expected public routes.
- Recreate only the ingress service with `docker compose --env-file docker/.env.local -f docker/compose.local-source.yml up -d --force-recreate traefik` after changing local Traefik config.

Connect starts returning `429 Too Many Requests` unexpectedly:
- Check the `Retry-After` and `X-OpenParrot-RateLimit-Policy` response headers first; they tell you which Connect policy rejected the request and how long the caller should back off.
- In Docker Compose, inspect the matching `OPENPARROT_CONNECT_RATE_LIMIT_*` values in `docker/.env.local` or the production environment file and confirm they were propagated to the `openparrot-connect` container.
- Remember that Telegram and email polling have their own limits separate from synchronous inbound endpoints; raising only one side can still leave the other path throttled.
- If you need to disable a policy temporarily, set one of its limit values to `0`, restart Connect, and treat that as a short-lived mitigation rather than a steady-state configuration.
- Rate-limit audit records are written through Session with sanitized metadata only, so you can inspect the active policy name and retry hint without exposing raw user content.

LLM responses are mock or fallback text:
- This usually means the provider API key is missing or the upstream provider request failed.
- Check the provider entry in ProviderSettings, including whether the key requires re-entry.
- Verify Route can reach Egress and Egress can reach the Settings atomic runtime endpoint.
- Review Route for failover classification and Egress for sanitized upstream policy/status failures; upstream response bodies and target URLs are intentionally not logged or returned.

Unauthorized responses from internal service calls:
- Verify that the calling service presents a client certificate signed by the internal CA and that the certificate CN or SAN resolves to the expected service principal such as `connect` or `route`.
- In Docker, verify the configured `/certs/<service>.crt` file has a sibling `/certs/<service>.key` private key and that both were signed by `/certs/internal-ca.crt`.
- If custom scopes are configured, ensure the service principal still has the route, session, audit, telegram outbound, and settings read/write permissions it needs.
- `OPENPARROT_SECURITY_INTERNAL_SCOPES` configures only the legacy `X-OpenParrot-ApiKey` path. Identity-issued named principals use `OpenParrot:Security:Services:{service}:Scopes` (for example, `OpenParrot:Security:Services:route:Scopes`), configured on Identity, or the built-in defaults.
- If you are intentionally relying on the legacy compatibility path, confirm `OpenParrot:Security:AllowLegacyInternalApiKey=true` for that process and that the configured internal key still matches.
- Scope names use colon delimiters such as `route:write`, `sessions:write`, and `audit:write`; dot-delimited variants such as `route.write` will fail authorization.
- If the response is `403` rather than `401`, inspect the downstream endpoint for extra caller checks beyond scope validation. Endpoints that intend to allow any internal service principal must check for internal principal kind, not a hard-coded principal name such as `internal`.

Tool configuration:
- Use approved MCP tools under Integrations.
- Use [tools.md](../configuration/tools.md) as the primary reference for built-ins and MCP approval.
- Available definitions are built-ins or approved MCP revisions.

Docker Compose and host startup:
- Only the ordinary Docker daemon is required. Egress remains required for MCP and built-in network calls.
- See [host startup](../../deployments/common/operations/host-autostart.md).

## Observability

The current runtime uses a combination of service logs, session messages, audit events, and run records for operational visibility.

Primary observability surfaces:
- application logs from Connect, Route, and Session
- Route run inspection endpoints for current orchestration status
- persisted session messages in Session
- persisted audit events in Session
- persisted runs and run steps in Session
- Statistics usage and provider budget endpoints through Connect under `/api/admin/statistics/*`
- dead-letter storage in Route for failed requests

What to watch during operation:
- Connect logs for Telegram polling failures, webhook validation failures, and routing failures
- Route logs for worker retries, provider failures, and dead-letter moves
- Egress logs for MCP discovery, approval, definition or transport failures
- Session data for generated replies and audit history

Audit events are especially useful for reconstructing a request path across services because they capture:
- emitting service
- action name
- target agent
- user or chat identifier
- status
- freeform diagnostic details

Recommended minimum operational checks:
1. monitor Route for repeated retry or dead-letter events
2. inspect Session audit records for failed routing or delivery attempts
3. verify that expected Telegram chats produce both audit events and stored replies
4. review provider fallback responses if the system starts returning mock-like output
5. if using the local Docker Compose stack, verify `http://localhost:8080/` serves the public website and `/api/*` routes reach the expected backend services through Traefik
6. periodically verify retention cleanup is removing only expired technical/statistical data and dead-letter rows while retaining chat messages
7. verify revoked MCP approvals block stale bindings
8. verify tool policy still matches the intended channels and risk levels after config changes
9. verify Statistics shows recent usage, estimated cost, and configured monthly USD/token budget remaining after provider or pricing changes

## Operational Checklist

Before using OpenParrotAI in a shared or real-user environment, verify the following baseline items.

Core runtime:
1. Route, Session, and Connect are all running and reachable.
2. Every service that makes internal calls has a configured internal mesh client certificate whose CN or SAN identifies that service principal, every Docker PEM certificate has its sibling private key, and every backend trusts the same internal CA.
3. Shared or production environments set `OpenParrot:Security:AllowLegacyInternalApiKey=false` after Connect and Route can authenticate with service principal JWTs.
4. Route can reach Session and Connect using the configured base URLs.
5. The `openparrotai-postgres` database is reachable and each service can connect with its configured connection string.

Agent runtime:
1. `OpenParrot:SettingsBaseUrl` points to the intended Settings service.
2. Each required agent exists in `OpenParrot.Settings` with valid runtime data.
3. Provider and model values are valid for the selected backend.
4. System prompts are present where agent-specific behavior matters.

Telegram runtime:
1. Each Telegram channel profile is enabled only when it should accept traffic.
2. Each Telegram channel profile has a stored bot token and the intended assigned agent.
3. Each allowed chat row maps the Telegram chat ID to the intended OpenParrotAI user.
4. The mapped user is assigned to the target agent.
5. Polling is enabled intentionally for profiles that should use `getUpdates`.

LLM runtime:
1. The chosen provider API key is configured.
2. Route can reach Egress, Egress can reach Settings, and Egress can reach the approved upstream provider origin.
3. Fallback or mock responses are understood and acceptable for the environment.

Statistics runtime:
1. Route can reach Session and write usage records.
2. Provider/model pricing is covered by the built-in rate card or explicit pricing overrides.
3. Monthly USD caps are configured for providers that need remaining-spend visibility.
4. Monthly token caps are configured for providers that need remaining-token visibility.
5. Operators understand that Statistics budgets are visibility-only and not request enforcement.

Tools runtime:
1. Built-ins and approved MCP tools are the available catalog.
2. Test MCP discovery, revision approval, agent assignment and revocation.

Verification:
1. Submit a test message through Connect.
2. Confirm the request is processed by Route.
3. Confirm Session contains the generated reply.
4. If Telegram is enabled, confirm the reply reaches the expected chat.

## Known Limitations

The current runtime still has important limitations:

- no streaming response path exists yet
- provider support exists for OpenAI, Claude, Gemini, LM Studio, Ollama, and OpenRouter, but richer provider-specific capabilities are still not normalized yet
- no formal conversation or thread model beyond stored session messages exists yet
- no dedicated metrics or tracing backend is integrated yet
- queueing and dead-letter persistence live in the Route PostgreSQL database, backed by a single shared `openparrotai-postgres` instance rather than a distributed queue
- retention cleanup assumes the current PostgreSQL database model
- Statistics cost is estimated from recorded usage and configured/static pricing, not reconciled against live provider billing
- Statistics provider budgets are informational and do not yet enforce hard spending or token limits
- webhook deployment hardening and public internet exposure are only minimally addressed
- `llm_session_info` reports the latest observed usage for the current session, not a cumulative token ledger over the whole lifetime of that conversation

## Account deletion

For irreversible account deletion, start deadlines, cleanup failures and deletion replay after restoring an older backup, follow the [account deletion runbook](account-deletion.md). Preserve recent deletion evidence before a restore and complete cleanup before opening access.
