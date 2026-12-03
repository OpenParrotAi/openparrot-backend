# Deploying multiple chat sessions

Chat messages in every channel are retained until explicitly deleted, including after technical runs expire. Referenced managed attachments remain protected. The matching Session backend update is required; an app update alone does not stop old backends deleting messages. Usage retention defaults to 730 days. Already deleted messages are not restored.

[Architecture overview](../architecture/architecture.md)

## Upgrade sequence

1. Back up Session and Route databases together and retain the previous application images.
2. Pause external message ingress and scheduled jobs. Let active workers finish, then stop Route workers, schedulers and Connect. Preserve queued requests and durable unanswered questions.
3. Deploy Session first. Its EF migration creates one default chat for each existing agent/user/channel scope represented in messages, runs, questions, metrics or checkpoints and backfills those rows. Existing titles are **Previous chat**.
4. Deploy Route. Before hosted workers start, the resumable legacy migration resolves App default chat IDs through Session for queued requests, dead letters, workflows, standalone delegations and compression gates. Session must be reachable. Startup fails closed if this cannot finish.
5. Deploy Connect, then the new app. Resume ingress and jobs. Older clients without a chat ID keep using the default conversation; new clients require the new endpoints.
6. Verify that an existing conversation is still readable. Create a second chat, exchange messages in both, rename one and delete the idle one. Verify another user's chats are inaccessible and a busy chat returns 409 on deletion.

The feature needs no new package, external domain, service account, or configuration setting. Existing attachment retention settings still apply. Database rollback after additional conversations have been created is intentionally rejected: restoring a consistent pre-upgrade backup is the supported rollback, since merging independent model contexts would lose isolation.

## Operations and recovery

Session titles and message content must not be added to general logs. Use existing service error monitoring for failed requests, 409 conflicts and migration failures. A 409 while a chat is working is expected; persistent 409s after a worker crash require investigation.

A successful chat deletion leaves a Route gate whose operation ID starts with `delete-`. Retain this gate when the Session row is absent: it prevents stale work from being admitted. If Session still contains the chat and deletion definitely failed, stop the affected workers, verify no work can still run, and release that exact operation through the existing internal gate-release endpoint. Never release a gate merely because the caller timed out.

Dequeued requests have durable `ChatActivities` markers. After an unexpected process exit, reconcile each marker with its runs and any pending continuation before removing it. Keep affected workers stopped during reconciliation; finalize abandoned runs or restore the intended queue work first. Markers do not expire automatically, preventing deletion while an old worker might still publish results.

For verification, run the new `ChatSessionTests` and the Session, Route queue, compression, pending-question and workflow/delegation suites with PostgreSQL available. Run the app's `npm run check`, Rust tests and formatting checks. Generate and compare the affected OpenAPI documents. On Node versions whose experimental global Web Storage conflicts with jsdom, run frontend checks with `NODE_OPTIONS=--no-experimental-webstorage` (Bash) or `env NODE_OPTIONS=--no-experimental-webstorage npm run check` (Fish).


## API and data boundaries

An explicit `chatSessionId` identifies a conversation owned by a user and a user-facing agent within one channel. App users can create multiple conversations. Long-term memory remains scoped to the user and agent. An authentication session ID is unrelated.

Session owns chat metadata, transcripts, context checkpoints, metrics and questions. Route persists the origin chat ID in queued work, retries, dead letters, workflows and delegation continuations. A delegated child retains the origin chat while its messages and runs still identify the executing agent. Public reads validate the agent/user/channel tuple; trusted internal run-bound writes can retain the origin agent's chat. IDs alone never authorize access.

Connect exposes `GET/POST /api/agents/{agentId}/chat-sessions` and `PATCH/DELETE /api/agents/{agentId}/chat-sessions/{chatSessionId}` for the authenticated account. Lists use opaque cursors (default 30, maximum 100). PATCH accepts `{ "title": "Name" }` with a trimmed length of 1–120 characters. Create returns an empty chat; the first stored user text supplies a normalized title of at most 60 Unicode code points unless manually renamed. Response fields are `chatSessionId`, `agentId`, `title`, `createdAt`, `lastActivityAt`, `isWorking`, and `hasPendingQuestion`.

`GET /api/agents/{agentId}/chat-sessions/{chatSessionId}/activity` returns a small, uncached status for the authenticated user's App chat: `state` (`idle`, `waiting`, `thinking`, or `tool`), `runId`, `runCreatedAt`, and `toolName` only while a tool is running. Unknown or foreign chats return 404. Neither tool arguments nor results are exposed. The app polls only while its selected chat is working; deploy Session and Connect before the app for tool names.

Existing message/context/reset/compression endpoints accept `chatSessionId` as a query parameter; `/api/messages` accepts it in `AgentRequest`. Omitted IDs address the existing default conversation. Only a write may create a missing default, with a new random ID. Unknown, foreign and deleted explicit IDs are rejected. Read requests never recreate deleted chats. Other channels keep their existing behavior.

`DELETE /api/sessions/{agentId}/messages/{messageId}/pair?chatSessionId=...` removes one complete App turn for the authenticated user. Connect requires agent write access, verifies ownership and takes a temporary Route admission gate. Session accepts only a run containing exactly one user question and one assistant answer; incomplete, complex or active chats return 409 without changing history. A successful request returns 204 and releases the gate. The transaction also discards stale context summaries and input-token metrics and refreshes an automatic chat title from the remaining first question. Manual titles, technical run/audit/usage records and saved work results remain. Deploy Session and Connect before enabling the desktop app action.

Deletion acquires a durable Route gate under the same database advisory lock used for admission. Queue entries, dequeued activity markers, pending workflow resumes and suspended delegations block deletion. Session then locks the metadata row and checks active runs, pending questions and compression. Busy chats return 409. A successful deletion retains the content-free Route gate to reject stale admissions. Failed deletions release it when the failure is known; uncertain transport outcomes retain it for operator inspection. A crashed worker's activity marker also remains until reconciled; it must never expire blindly while execution might continue.

Messages and context are removed permanently. Audit, usage, long-term memory and separately saved work results keep their existing retention rules. Unreferenced attachments are collected by existing reference-aware retention cleanup, not deleted indiscriminately from shared storage. Deployment and recovery instructions are in the [migration guide](../guides/chat-sessions.md).

## Chat usage totals

Deploy Session first with migration **ChatSessionUsage**, then Connect, then the app. The migration adds nullable, indexed `UsageRecords.ChatSessionId` and backfills only rows whose surviving run matches run ID, agent, user and channel. New usage inherits this ID from the validated run, so its attribution survives run retention cleanup. Records with unavailable historical attribution remain unassigned; never infer them from agent or date alone.

`GET /api/agents/{agentId}/chat-sessions/{chatSessionId}/usage` returns `ChatSessionUsage` through Connect. Connect requires `agents:read`, checks user-facing agent access and forwards the authenticated user ID. Session uses the existing `sessions:read` internal authority and checks chat owner, origin agent and App channel before loading any usage or model prices. Unknown/foreign chats return 404. Both responses use `Cache-Control: no-store`.

The response contains `inputTokens`, `outputTokens`, `estimatedCost`, `currencyCode`, `usageRecordCount`, `knownCostRecordCount`, `reestimatedCostRecordCount`, `unavailableCostRecordCount`, `missingInputTokenRecordCount`, `missingOutputTokenRecordCount`, nullable `firstActivityAt`/`lastActivityAt`, and `usageRetentionDays`. Empty chats return zero totals and null timestamps. Totals include all retained calls with that chat ID, user and App channel, including other executing agents in delegations/workflows and compression. Clearing transcripts does not reset usage. The existing usage retention policy still deletes these records; no permanent aggregates are introduced.

Missing costs use the same read-only Settings pricing fallback as Statistics. Known saved costs, including zero, remain unchanged. Coverage counters distinguish incomplete or unknown costs and tokens. No provider invoice is requested; stored usage and user limits remain unchanged. The app fetches only while its details are open and active, with a four-second interval, and labels refresh failures and attribution gaps. Old backends display unavailable information.

Verify with `ChatUsageTests`, `StatisticsPricingTests`, the Connect `ChatUsageUsesAuthenticatedUserAndDeniesUnassignedAgents` test, and the affected OpenAPI snapshot tests. Confirm attribution after run deletion, unchanged totals after transcript clearing, and eventual deletion under the configured usage retention period.

## Project-group navigation and synchronization

Deploy Session with the additive **ChatNavigation** migration, then Connect and the app. The migration adds nullable chat sort positions and a separate navigation-preference table keyed by user, agent and group. Existing chats retain activity sorting until a user moves a chat. No Route migration or new operating-system permissions are required. Older app clients retain the original unfiltered list; new apps use the flat list if navigation endpoints return 404 or 405.

Connect exposes these account-scoped operations through the existing authenticated transport:

- `GET /api/agents/{agentId}/chat-navigation?search=...` returns groups with `groupKey`, `projectId`, total and matching-title counts, optional `collapsed`, `manualOrder` and `revision`. A group key is its project ID, or `unassigned`. Only groups containing App chats for this user and agent appear. Project names come from the existing project API.
- `GET /api/agents/{agentId}/chat-sessions?groupKey=...&search=...&revision=...` loads a group in pages of 30, at most 100. Search matches literal, case-insensitive title substrings, up to 120 characters; a matching project name is handled by the app requesting that group without a title filter. The original request without group filters remains ordered by activity. Cursors are bound to user, agent, group, search, sort mode and revision.
- `GET /api/agents/{agentId}/chat-sessions/{chatSessionId}` returns one owned App chat with activity flags, avoiding a scan through older list pages. Unknown or foreign chats return 404.
- `PATCH /api/agents/{agentId}/chat-navigation/groups/{groupKey}` accepts `revision` and either `collapsed` or `resetOrder: true`. Resetting restores activity sorting.
- `POST /api/agents/{agentId}/chat-navigation/groups/{groupKey}/move` accepts `revision`, `chatSessionId`, and `placement` (`up`, `down`, `before`, `after`). `before`/`after` also require `targetChatSessionId`; `up`/`down` do not accept a target. Both chats must belong to the same user, agent, App channel and group. Movement changes only navigation order and remains possible while a chat is working.

Connect requires `agents:read` or `agents:write`, checks agent access and derives the user solely from the authenticated principal. Session uses the existing scoped-user resolver and `sessions:read`/`sessions:write`. Revision conflicts return 409 and require a reload and a deliberate retry. Changes are transactional; the first move fixes the complete group order, including unloaded chats. New or newly assigned chats prepend to manually ordered groups; deleting or changing membership invalidates the affected group revision. Account/owned-agent erasure removes the preference records and existing write fences prevent their recreation.

Active apps refresh navigation and loaded groups every four seconds. Search temporarily expands matching groups without saving that expansion. Offline open/close changes remain temporary and are not replayed automatically; backend order changes require connectivity. No additional packages, external domains or local message storage are introduced.
