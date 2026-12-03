# Tools

## Version 1.0: built-ins and MCP

Use approved MCP tools under **Settings → Integrations**. Built-in tools, including Google/Tavily web search, remain available.

Tools are the callable operations that an agent can use while Route orchestrates a run. A tool is not just a prompt hint. It is a centrally defined contract with validation, policy checks, execution boundaries, and an auditable result.

Route owns tool policy and executes built-ins; approved MCP calls use Egress. The model never executes code directly: it requests a named tool with JSON arguments, Route applies model-facing policy, and the execution boundary validates the request again.

## Tool Model

A tool definition describes:

- what the tool is called
- what the tool is for
- which JSON arguments are valid
- whether the available tool is built-in or MCP
- which agents and channels may use it
- how long it may run
- which risk level and capability boundaries apply

At runtime, the effective tool set for an agent is the result of several layers:

1. the central registry says which tools exist
2. the agent allowlist says which of those tools may be offered
3. channel, capability, and risk policy narrow that set further
4. Route validates arguments again before execution

## Built-ins and MCP

### Built-In Tools

Built-in tools are defined in `BuiltInToolCatalog` and execute in-process inside Route.

Version 1.0 does not expose an integrated malware-scanning tool. Operators must scan untrusted files outside OpenParrot before making them available to an agent when their threat model requires it.

Characteristics:

- `executionKind` is `builtin`
- argument schema is stored in the top-level `jsonSchema`
- implementation lives in C# inside `ToolExecutor`
- there is no child process or command runner

Typical built-ins include:

- `clock`
- `file_read`
- `settings_skill_read`
- `settings_skill_write`
- `user_question`
- `vault_read_note`
- `vault_read_file`
- `vault_write_file`
- `web_fetch` (outbound HTTP is delegated to Egress)
- `web_search` (built-in Google/Tavily HTTP is delegated to Egress)

#### Always-on tools

`user_question` is the only always-on tool. `FileBasedToolRegistry.ListToolsForAgent` always appends it to an agent's effective toolset regardless of the per-agent `ToolAllowlist`, so the model can always pause its run and ask the user a structured question. The per-call policy layer (`ToolPolicyService.EvaluateTool`) still applies, so `user_question` is gated by `ToolDefinition.AllowedChannels` (defaults to all four: Telegram, App, Web, Schedule). The persisted allowlist on disk does **not** contain `user_question` — the Tauri agent editor surfaces it as a pinned "Always-on tools" badge and the save payload intentionally omits it. See [User Question Tool](#user-question-tool) below for the input/output contract.

Use built-ins when the operation is part of the core platform and should execute under Route's own process and service boundaries.

For user-scoped runs, `file_write` and `file_attach` target the wrong storage domain and are therefore hidden and rejected unless the run is writing a workflow-node artifact. User-owned files must use the selected personal vault. An agent allowed `file_write` implicitly receives `vault_write_file`, and an agent allowed `file_read` implicitly receives `vault_read_file`; persisted allowlists are not rewritten.

## Where Tool Definitions Come From

The available catalog combines `BuiltInToolCatalog` and approved MCP definitions from Settings.

In the app, **Tools** and `/tools` open the read-only built-in overview at `/tools/internal`. Configure MCP and Google/Tavily web search under **Settings → Integrations**.

Agent allowlists and wildcards apply only to the available catalog. Unresolved saved entries remain stored when other agent settings change, but are not selectable and grant no execution rights.

## Tool Definition Shape

The core contract is `ToolDefinition`.

Useful fields:

- `name`: unique tool name
- `description`: directive description shown to the model
- `jsonSchema`: top-level schema for built-ins
- `executionKind`: `builtin` or `mcp`
- `timeoutMs`: hard runtime bound
- `allowedAgents`: optional explicit agent allowlist
- `riskLevel`: policy label such as `low`, `medium`, or `high`
- `allowedChannels`: optional channel allowlist

## Settings-Backed Artifact Tools

Dedicated `settings_*` tools are the preferred model-facing path for runtime-owned artifacts such as agent config, agent markdown, user-scoped memory, structured jobs, skills, and tool definitions. Settings-backed skills must use `settings_skill_read` and `settings_skill_write`.

Important behavior:
- memory writes require a concrete `UserId` and target the per-(user, agent) memory document
- structured job reads and writes require a concrete `UserId`; creates and updates should use the single-job upsert, which preserves unrelated jobs and assigns ownership from the run user
- the legacy structured `jobs` array is a non-deleting batch upsert; deletion always requires an explicit job ID and delete operation
- `settings_skill_read` uses `name` for one available skill or `"*"` for all skills available to the caller; `settings_skill_write` updates one Settings-backed skill and may preserve existing metadata such as `description`, availability, editability, and agent allowance when the model supplies only revised markdown
- every dedicated Settings read returns `found: true` when the requested resource exists; a backend `404` becomes a successful `found: false` tool result with a typed empty value (`agent: null`, empty `markdown`/`memory`, `jobs: []`, `skill: null`, or `definition: null`) so the model can decide how to continue
- wildcard skill and tool-definition reads return `found: true` with an empty collection when no visible entries exist; authorization failures, invalid requests, timeouts, connectivity failures, and service errors remain failed tool calls
- file tools are rejected for Settings-backed runtime-owned artifacts so the model does not bypass Settings ownership

Agents should read the current Settings-backed artifact before partial updates that need to preserve unknown fields. Creating a new keyed job does not require a prior read.

## MCP Server Records

Configure and enable a Streamable HTTP server under **Settings → Integrations**, load its tools, approve the intended revisions and grant their displayed names to the agent. Discovery alone grants no execution permission. Egress rechecks current approval and the live definition before each invocation; revocation blocks stale Route bindings.

Version 1.0 executes unauthenticated Streamable HTTP. Stored `stdio` and legacy `sse` configurations are not executable. Additional values and secrets are rejected for execution. See [MCP servers](mcp-servers.md) for transport, network and approval details.

## Built-In Example

`web_search` is a built-in tool.

Why it is built-in:

- Route owns the stable model-facing contract and policy
- Egress calls the configured Google or Tavily provider
- the model sees one stable tool contract while operators change the configured provider behind it

Its schema is declared at the top level with `jsonSchema`; `ToolExecutor` dispatches the selected provider without performing outbound HTTP itself.

`web_fetch` has a 30-second budget, keeps the existing 128-KiB default result
limit, and clamps caller/configured values to a 256-KiB hard ceiling. Egress
rejects declared or streamed/decompressed overflow, follows at most five
redirects with fresh address validation and connection pinning at each hop, and
rejects an HTTPS-to-HTTP downgrade. Built-in Google/Tavily search follows no
redirects and uses the separate 4-MiB search response budget.

## Workspace Search Tools

Two read-only built-in tools help an agent discover and locate content inside its workspace before reading individual files.

### `file_glob`

Lists workspace-relative paths that match a glob pattern under the configured agent workspace. Supports `**` for recursive matching and runs in-process in Route. Use it to discover file paths before reading them.

Arguments:

- `pattern` (required): glob string, e.g. `**/*.cs` or `docs/**/*.md`. `**` matches any number of directory segments.
- `path` (optional): workspace-relative base directory. Defaults to the workspace root.
- `includeDirectories` (optional, default `false`): when `true`, the result also lists directories (subject to the skip-directory filter) alongside the matching files.
- `maxResults` (optional, 1–10000, default `1000`): upper bound on returned paths.

Returns a JSON payload with `{ path, pattern, includeDirectories, results: [{ path, type }], count, truncated }`. The `truncated` flag is `true` when more matches were available but `maxResults` capped the output.

Example call:

```json
{ "pattern": "src/**/*.cs", "includeDirectories": true }
```

### `file_grep`

Searches workspace files for a regex pattern and returns matched lines with the workspace-relative path, 1-based line number, and matched column. Runs in-process in Route. Read-only.

Arguments:

- `pattern` (required): .NET regular expression. `RegexOptions.NonBacktracking` is enabled to avoid catastrophic-backtracking blow-ups, and each call is bounded by a 2-second regex timeout.
- `path` (optional): workspace-relative file or directory to search. Defaults to the workspace root.
- `includePattern` (optional, default `**/*`): glob limiting which files are walked when `path` is a directory.
- `caseSensitive` (optional, default `false`).
- `maxResults` (optional, 1–1000, default `100`): upper bound on returned matches.

Returns a JSON payload with `{ path, pattern, includePattern, caseSensitive, matches: [{ path, line, column, text }], count, truncated, scannedFiles, skippedBinary, skippedTooLarge, skippedSymlinks, skippedDenied, skippedExcluded, skippedUnreadable, maxFileBytes }`.

Example call:

```json
{ "pattern": "TODO", "includePattern": "**/*.cs", "caseSensitive": false, "maxResults": 50 }
```

### Search Safety Guarantees

Both tools rely on `IWorkspacePathGuard` for path resolution, so every supplied `path` and every matched file must stay within the configured agent workspace — anything outside is rejected with the standard `must stay within` error.

For each candidate file the tools apply, in order:

1. **Symlink skip** — files with the `ReparsePoint` attribute are excluded from recursive search.
2. **Skip-directory filter** — directories whose name is in `OpenParrot:Tools:Search:SkipDirectories` (default `.git,node_modules,bin,obj,.vs,.idea,dist,build,.next,.venv,target`) are pruned before recursing into them. Operators can override this list per deployment via configuration.
3. **Settings-backed artifact rejection** — files matching `agents/<id>/agent.json`, `agents/<id>/agent.md`, `agents/<id>/memory.md`, or `skills/*.md` are skipped and counted under `skippedDenied`. This matches the existing behaviour of `file_read`, so the agent must use `settings_*` tools to inspect those resources.
4. **Size cap** — files larger than `OpenParrot:Tools:Search:MaxFileBytes` (default 2 MiB, hard-capped at 16 MiB) are skipped and counted under `skippedTooLarge`.
5. **Binary sniff** — the first `OpenParrot:Tools:Search:BinarySniffBytes` bytes (default 8192) are read; any `0x00` byte marks the file as binary and it is skipped (`skippedBinary`).

All filters are configurable so operators can tune the cost vs. coverage trade-off without code changes. Both tools are cataloged with `RiskLevel: "low"` and inherit the same per-agent allowlist, risk-level gate, and channel/agent gating as every other built-in.

## Operational Guidance

Use the built-in view to inspect platform tools and Integrations to discover and approve MCP tools. Check agent allowlists, risk, channel and capability policy when an available tool is missing.

Google and Tavily remain supported.

## Wildcard Tool Names

Per-agent `ToolAllowlist` entries may include wildcard patterns. A pattern is any string that contains `*`. The `*` matches zero or more characters anywhere in the tool name, the comparison is case-insensitive, and the pattern is anchored end-to-end when matched against a tool name.

Examples:

- `settings_*` matches every tool whose name starts with `settings_`.
- `settings_*_read` matches `settings_skill_read`, `settings_job_read`, `settings_agent_config_read`, `settings_agent_instructions_read`, `settings_memory_read`, and `settings_tool_definition_read`.
- `*_read` matches any read-half tool by suffix.
- `*` matches every registered tool.

Patterns are kept verbatim in the persisted allowlist. The runtime resolves them in two places:

- `Settings.GetRuntimeAsync` expands patterns against the union of the built-in catalog and the persisted `Tools` table, so the `RuntimeSnapshot.tools` field carries the resolved tool records.
- `Route.FileBasedToolRegistry.ListToolsForAgent` expands patterns through `AgentRuntimeConfigResolver.ResolveEffectiveToolAllowlist`. `ToolPolicyService` then evaluates the resolved tools as before, so risk-level, channel, capability, and runner policies are unchanged.

The agent editor hides tool names that a selected pattern already covers from the typeahead picker, and shows a small count of how many tools are absorbed. Operators can still add a literal entry to opt a single tool out of a pattern.

A pattern that matches no currently-registered tool is preserved and surfaced as a warning to administrators on `GET /api/admin/route/{agentId}/tools` under `unmatchedPatterns`. Tool deletion is blocked while any agent's allowlist contains a literal or a pattern that references the deleted tool; the rejection message names the agent and the pattern.

The agent's `allowedToolRiskLevels` must cover the highest `RiskLevel` of the tools the patterns resolve to. Settings enforces this at save time; the client computes the same minimum and disables the save button until the cap catches up.

## User Question Tool

`user_question` is the only built-in way to ask the user a structured question mid-run. It is always-on for every agent, cannot be removed from the per-agent `ToolAllowlist`, and the per-call policy layer still applies `ToolDefinition.AllowedChannels` (default: all four channels). On the `Schedule` channel the behavior depends on `OpenParrot:UserQuestion:EnableScheduleQuestions` (`OPENPARROT_USER_QUESTION_ENABLE_SCHEDULE_QUESTIONS`, default `false`): when off, the tool is a soft no-op returning `status: "unsupported_channel"` immediately so the run continues without blocking on a listener that does not exist; when on, the scheduled run suspends **immediately** (no interactive window — nobody watches a scheduled run) with a durable question that is mirrored into the creator's App chat, and the App may answer it (Connect accepts App-channel resolutions for Schedule-channel questions). The continuation run keeps the Schedule channel, so the final result still flows through the job's normal outbound delivery (Telegram/email targets plus the App mirror). If the durable persistence fails, the tool falls back to the soft no-op — a scheduled run is never suspended un-durably.

### Input

```json
{
  "questions": [
    {
      "header": "Confirm",
      "question": "Proceed with the deployment?",
      "type": "single",
      "options": [
        { "label": "Yes" },
        { "label": "No" }
      ]
    }
  ]
}
```

Each question has a short `header` (≤ 32 chars) shown as a tab-style label above the question, the full `question` text, and a `type` of `single`, `multiple`, or `open`. `single` and `multiple` require a non-empty `options` array; `open` accepts free text and must not have `options`. Set `allowCustom: true` to expose a "Type your own answer" button that switches the question into free-text mode (the next plain-text message the user sends becomes the answer). The tool supports at most 8 questions per call and 10 options per question by default; both caps are operator-tunable through `OpenParrot:UserQuestion:MaxQuestionsPerCall` and `OpenParrot:UserQuestion:MaxOptionsPerQuestion`.

#### Tunable limits

All four user_question limits are loaded from `IConfiguration` at call time. The shell-friendly form in `docker/.env.local` or a deployment scenario's `.env` is `OPENPARROT_USER_QUESTION_*`; the Compose files translate that into the .NET-recognised `OPENPARROT__UserQuestion__*` form, so the values reach the container's environment and end up in the configuration system. Both `docker/compose.local-source.yml` and `deployments/common/compose/secure.yml` wire all four keys on Route and Connect.

| Shell `.env` key | .NET config key | Default | Bounds |
|---|---|---|---|
| `OPENPARROT_USER_QUESTION_INTERACTIVE_WAIT_MS` | `OpenParrot:UserQuestion:InteractiveWaitMs` | `120000` (2 min) | `[0, 570_000]` ms |
| `OPENPARROT_USER_QUESTION_MAX_QUESTIONS_PER_CALL` | `OpenParrot:UserQuestion:MaxQuestionsPerCall` | `8` | `[1, 32]` |
| `OPENPARROT_USER_QUESTION_MAX_OPTIONS_PER_QUESTION` | `OpenParrot:UserQuestion:MaxOptionsPerQuestion` | `10` | `[1, 32]` |
| `OPENPARROT_USER_QUESTION_MAX_PENDING_PER_RUN` | `OpenParrot:UserQuestion:MaxPendingPerRun` | `4` | `[1, 64]` |

Exceeding the per-run pending cap throws `InvalidOperationException` so the orchestrator records a `ToolCallFailed` step; the run continues and the model can wait for the user to answer the existing question before asking again.

The deprecated `OPENPARROT_USER_QUESTION_TIMEOUT_MS` / `OpenParrot:UserQuestion:TimeoutMs` key is still read as a fallback for `InteractiveWaitMs` (capped at 570 000 ms) so existing operator configs keep working, but it no longer expires questions — questions never time out (see the durable lifecycle below). The interactive window must stay below the tool's catalog `TimeoutMs` (600 s), which is why the cap is 570 000 ms.

### Output

```json
{
  "answers": [
    { "header": "Confirm", "selectedLabels": ["Yes"], "customText": null }
  ],
  "status": "answered"   // "answered" | "dismissed" | "timeout" | "unsupported_channel"
}
```

The tool blocks the run only for the **interactive window** (`OpenParrot:UserQuestion:InteractiveWaitMs`, default 2 minutes). An answer inside the window returns `status: "answered"` in the same run — the fast path. `status: "dismissed"` is returned when the user explicitly skips the question while the run is still blocked. `status: "timeout"` survives only as a degraded fallback for the rare case where the durable question row could not be persisted (Session unreachable at question creation); a durable question **never** times out.

### Durable lifecycle: questions never expire

The question is persisted to Session's `PendingQuestions` store (plus a `user_question` notification, id `user-question-{questionId}`) *before* the tool blocks, so it survives Route restarts from the moment it exists. When the interactive window elapses — or the route worker shuts down — the tool does not expire the question: the orchestrator finalizes the run as **`WaitingForInput`** (a new non-terminal `RunStatus`), emits a `run.suspended` hub event, frees the worker, and the question stays `Pending` with **no deadline**. A task correlated with the run shows `WaitingForInput` on the task board.

Only the user resolves a pending question, in one of three ways:

- **Answer** — Route's internal `POST /api/route/runs/{runId}/questions/{questionId}/answer` contract. If the run is still blocked, it continues in-place. If it already suspended, Route conditionally resolves the durable row (`Pending → Answered`; a concurrent resolution loses with 404 `question_no_longer_pending`), persists the `UserAnswer` session message, and enqueues an idempotent **continuation run** (idempotency key `uq-resume-{questionId}`) whose synthetic message restates the full questions and answers — so it works even after retention pruned the original history. The continuation targets the asking `AgentId`, never the presentation owner, and reuses the original `CorrelationId`, workflow, job, channel, and delegation-owner context, flipping the task back to `InProgress` and completing delegation plan nodes normally.
- **Skip** — Route's internal `POST /api/route/runs/{runId}/questions/{questionId}/dismiss` contract. The agent receives an explicit dismissed outcome and continues without the answer (in-place on the fast path; via a continuation run that instructs the model to proceed with stated assumptions on the durable path).
- **Stop run** — Route's internal `POST /api/route/runs/{runId}/questions/{questionId}/cancel-run` contract. The waiting run is finalized as `Failed` with reason `cancelled_by_user` (a blocked run is unblocked by a `Cancelled` resolution and terminated by the orchestrator; a suspended run is finalized directly), and a `run.cancelled` hub event is published.

Clients reach these through Connect's proxies `POST /api/channels/{channelKind}/questions/{questionId}/answer|dismiss|cancel-run` (scope `questions:write`, with `messages:write`/`agents:read` accepted for older clients; the body carries `runId` as the trust anchor). Connect validates against its in-memory question cache and, on a miss, **falls through to Route's internal durable lookup** (`GET /api/route/questions/{questionId}`) — the cache TTL (`OpenParrot:UserQuestion:ContextCacheTtlSeconds`, default 15 min) is an optimization, never a deadline. Connect also enforces ownership: the caller's effective user id must match the durable record's user id. The pending inbox for clients is `GET /api/questions/pending` on Connect (scope `agents:read`, oldest-first).

### How the run event stream surfaces the question

When the model calls `user_question`, Route publishes two events on the run's `IRunEventHub`:

- `agent.question` with the full `AgentQuestionPayload` (descriptors, questionId, runId, asking `agentId`, optional presentation `ownerAgentId`, channel, toolCallId). Clients that want to render an in-stream UI subscribe to this event.
- `agent.question.notification` with a compact `AgentQuestionNotificationPayload` (questionId, runId, asking `agentId`, optional presentation `ownerAgentId`, channel, list of headers, preview text). Clients that want a generic "agent is waiting" notification subscribe to this event.

Both events flow through Route's internal `/api/route/runs/{runId}/stream` SSE endpoint and the public Connect proxy at `/api/streams/runs/{runId}` with no proxy-side changes.

### Session persistence

The tool writes two session messages so the chat transcript is complete. For a delegated question both messages are stored in the root owner's session, while the pending question and waiting run remain attached to the asking child:

- An `Assistant` message with `Kind: AgentQuestion` containing the serialized questions, posted immediately after the question is published.
- A `User` message with `Kind: UserAnswer` containing the serialized answers, posted only on a successful `status: "answered"` resolution.

Subsequent conversation turns can refer back to the question and answer.

### Telegram delivery

For runs whose `Channel == Telegram`, the tool also posts the question to Connect's `/api/channels/telegram/questions` endpoint, which renders it as a single Telegram message with an inline-keyboard markup. Delegated questions resolve the Telegram binding through the root owner agent, not the silent child. The user taps an option to answer, types free text, or taps "Type your own answer" to switch the question into free-text mode. Connect then POSTs the answer to Route's internal `/api/route/runs/{runId}/questions/{questionId}/answer` contract, which resolves the awaiting `TaskCompletionSource` in the route's `PendingQuestionRegistry`. See [telegram.md](../guides/telegram.md#user_question-interactive-prompts) for the full inline-keyboard protocol, the `q:{questionId}|...` `callback_data` convention, and the multi-select "✓ Done" pattern.

### Non-Telegram client answers

For any non-`Telegram`, non-`Schedule` channel (currently `App`, `Web`), the same internal delivery endpoint is used as for Telegram, but the channel-agnostic `ConnectQuestionContextCache` is the only effect — the user is reached through the agent.question SSE event. The Tauri app then answers through Connect's client-facing endpoint:

```
POST /api/channels/{channelKind}/questions/{questionId}/answer
Required OpenParrot scope: questions:write (messages:write or agents:read is accepted for older app clients)

{
  "runId":          "abc123...",
  "selectedLabels": ["Yes"],
  "customText":     null
}
```

Connect validates the `runId` and `channelKind` against its question cache, then forwards the answer to Route's internal answer endpoint. Returns `202` on success, `404` if the question is no longer pending, `409` if `runId`/`channelKind` don't match the cached entry, `400` for unsupported channels (Telegram uses the bot callback path; Schedule has no listener), `403` if `questions:write` and the compatibility `messages:write`/`agents:read` scopes are all missing. The client picks up the `runId` from the `agent.question` event it received on the SSE stream.

## Related Documents

- `runtime-design.md` for the broader runtime model
- `runtime-and-deployment.md` for deployment configuration and runtime flags
- `security-backend.md` for service and storage security boundaries
- `operations.md` for troubleshooting and operational checks
- `adr/0037-tool-allowlist-glob-patterns.md` for the wildcard and risk-level alignment decision

`vault_read_canvas` has been removed. Existing literal grants are treated as unknown tools and do not prevent the remaining tools from running. `vault_list_folder` lists former drawings as ordinary files; `vault_read_file` rejects their unsupported content.
