# Telegram

See also:
- [README.md](../../README.md)
- [README.md](../README.md)
- [overview.md](../overview.md)
- [architecture.md](../architecture/architecture.md)
- [providers-and-agents.md](../configuration/providers-and-agents.md)
- [email.md](email.md)

## Telegram Inbound Polling

`OpenParrot.Connect` can poll Telegram `getUpdates` and route incoming chat messages automatically.

For the full Telegram-related key list, see [runtime-and-deployment.md](../deployment/runtime-and-deployment.md).

The client API key used for Telegram inbound requests must include the `telegram:inbound` scope.

Behavior:
1. Connect loads enabled Settings-backed Telegram channel profiles that are assigned to an agent and have polling enabled.
2. Each Telegram channel profile is assigned to at most one agent. A channel may be saved unassigned as a draft, but unassigned channels are not polled for routing.
3. Non-empty Telegram messages are accepted only when the incoming chat ID appears in that channel profile's allowed user/chat table.
4. The allowed row maps `(channelId, chatId)` to a workspace `userId`; Connect also verifies that the user is currently assigned to the channel's agent before routing.
5. An exact `/new` is handled directly in Connect by clearing only the current Telegram session for that `agentId + resolved userId + Telegram` scope and queueing a reset confirmation back to Telegram.
6. All other accepted messages are mapped to `AgentRequest` with `Channel=Telegram`, the resolved workspace `UserId`, and a stable correlation/idempotency key derived from the Telegram update.
7. Audit events are persisted in Session.

## Telegram Message Flow

The following sequence diagram shows the end-to-end Telegram inbound and reply path:

```mermaid
sequenceDiagram
	autonumber
	actor U as Telegram User
	participant T as Telegram API
	participant C as OpenParrot.Connect
	participant R as OpenParrot.Route
	participant W as RouteWorker
	participant D as TelegramDeliveryService
	participant S as OpenParrot.Session

	T->>C: Polling update or webhook message
	C->>C: Resolve assigned channel + agent binding
	C->>C: Validate text + allowed chat/user row
	C->>C: Verify user is assigned to the agent
	C->>D: sendChatAction typing loop starts
	C->>R: POST /api/route (internal AgentRequest + Idempotency-Key)
	R->>R: Persist request in PostgreSQL queue (openparrot_route)
	R-->>C: 202 Accepted + requestId
	C->>S: POST /api/audit/events

	W->>R: Dequeue next queued request
	R-->>W: AgentRequest
	W->>W: Resolve provider, model, system prompt
	W->>W: Call LLM provider
	W->>S: POST /api/sessions/{agentId}/messages
	S-->>W: 201 Created

	alt Channel = Telegram
		W->>C: stop chat-action operation by correlation id
		W->>C: POST /api/channels/telegram/outbound
		C->>C: enqueue agent-bound outbound delivery
		C-->>W: 202 Accepted
		D->>T: sendMessage with assigned channel bot token
		T-->>D: OK
	end

	W->>S: POST /api/audit/events
```

From the moment a Telegram message arrives, the system processes it in these stages:

1. `OpenParrot.Connect` receives the message.
	This happens through polling (`getUpdates`) for the configured Telegram channel profile.
2. Connect validates that the message is eligible for processing.
	Only non-empty text messages and supported attachments are handled. The chat ID must be present in the channel profile's allowed users table.
3. Connect resolves the target agent from the Telegram channel profile and resolves the workspace user from `(channelId, chatId)`.
	That resolved user ID, not the Telegram chat ID, is used as the request context for sessions and memory.
4. If the incoming text is exactly `/new`, Connect clears only the current Telegram session for that agent and chat immediately and returns a confirmation message without sending the command to the LLM.
5. Otherwise Connect converts the Telegram payload into an internal `AgentRequest`.
	The resolved workspace user becomes `UserId`, the incoming text becomes `Message`, and `Channel` is set to `Telegram`.
6. Connect forwards the request to `OpenParrot.Route`.
	The request is sent to the internal `POST /api/route` contract with Connect's named mTLS identity and a narrow delegated service token. Route is not reachable through public ingress.
7. `OpenParrot.Route` persists the request in the PostgreSQL-backed queue (Route's `openparrot_route` database).
	At this stage, the request is accepted and queued, but no LLM response has been generated yet.
8. The Route background worker picks up the queued request asynchronously.
	It resolves the runtime agent configuration, including provider, model, and system prompt.
9. The worker calls the configured LLM provider.
	Depending on the agent configuration, this can be OpenAI, Claude, Gemini, LM Studio, Ollama, or OpenRouter.
10. The generated answer and the inbound user message are stored in `OpenParrot.Session`.
11. If the original channel was Telegram, Route stops the chat-action operation by the same correlation ID and queues the answer through `OpenParrot.Connect`.
	Connect's delivery worker then calls Telegram `sendMessage` with the assigned channel profile's bot token.
12. Audit events are written along the way.
	Inbound handling, routing, worker processing, retries, and Telegram outbound delivery are all tracked via audit events in Session.

## Example Agent Configuration

The current sample agent `james` exists in Settings and was originally imported from `docker/workspace/agents/james`.

Current Telegram shape for that sample:
- `telegram.enabled=true`
- `telegram.pollingEnabled=true`
- the Settings-backed Telegram channel profile is assigned to the agent
- the channel profile's allowed user/chat table contains the explicitly approved `(userId, chatId)` rows
- `telegram.botToken` is stored in the Settings-backed Telegram channel profile used by the agent binding

Replace the placeholder bot token and chat ID values before using the sample against real Telegram traffic.

## Telegram Delivery Mode

`OpenParrot.Connect` now supports Telegram delivery through polling-enabled channel profiles and agent-channel bindings.

When Telegram traffic starts a run, Connect starts Telegram `typing` immediately using the accepted Telegram chat ID and the route correlation ID. Route later resolves the same chat ID from the Settings channel binding when it stops the chat-action operation at run cleanup. Connect also expires a chat action at the configured maximum duration as a failsafe. The default cap is 3 minutes.

Outbound Telegram messages are accepted into Connect's process-local delivery queue and then sent once by the delivery worker. `202 Accepted` means Connect accepted the queued delivery, not that Telegram has accepted it. When one assistant response exceeds Telegram's per-message text limit, Connect now splits that response into multiple sequential `sendMessage` calls before delivery.

## Session Control In Telegram

Telegram users now have two practical session control options:

- Send `/new`
	Connect clears the current Telegram session immediately and sends a confirmation back without invoking the LLM.
- Ask James for session details
	When `llm_session_info` is allowlisted for the agent, James can report the latest observed provider, model, token usage, and context window size for the current Telegram session.

This means Telegram can now both continue a scoped conversation and deliberately restart or inspect that conversation when needed.

## Configuring Telegram Polling

To attach a Telegram bot to an OpenParrotAI agent, complete these steps:

1. Configure the agent through the Settings-backed agent API.
	Save the agent and assign users that may use it through `UserAgentAssignments`.
2. Provide the bot token.
	The preferred administration surface is Settings > Channels. Edit the Telegram profile with channel ID, display name, enabled state, polling state, parse mode, bot token, assigned agent, and allowed user/chat rows.
3. Add allowed users.
	Each chat ID is unique within the channel profile and maps to exactly one workspace user. When an agent is assigned, only users assigned to that agent may be added.
4. Complete the [local Docker setup](../../docker/README.md), then start the stack with its environment file:

```bash
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml up --build
```

Fish:

```fish
cp docker/.env.local.example docker/.env.local
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml up --build
```

5. Send a test message from an allowed chat.
	Connect resolves `(channelId, chatId)` to a workspace user, verifies that user may use the assigned agent, forwards the request to Route, and the chat should show `typing` while the run is being processed.

Administration note:
- Central provider and Telegram settings are administered through the Tauri desktop app's Settings page.
- Route runtime consumes the Settings-backed Telegram binding and does not resolve legacy per-agent bot token secret refs.

Polling note:
- In the current local sample, `james` is configured for polling mode.
- Telegram polling persists inbound update offsets under `/workspace/data/connect/telegram-inbound-offsets.json` when the workspace data mount is available. Override with `OpenParrot:Telegram:InboundOffsetPath` if Connect needs a different durable path. If the file is corrupt, Connect renames it with a `.corrupt.<timestamp>` suffix and resumes from offset `0`; duplicate replay is bounded by Route idempotency.

### Troubleshooting

- If the chat receives no answer, verify that the channel is assigned to the intended agent, the chat ID is present in the allowed users table, the mapped user is assigned to that agent, and the channel profile has a usable bot token.
- If Connect was rebuilt recently but Telegram polling appears inactive, rebuild and recreate the running `openparrot-connect` container. A stale image can contain the service class but miss the current hosted-service registration or runtime behavior.
- If messages are accepted but no new runs appear, inspect the inbound offset file and Session audit/run tables. The offset file lives at `/workspace/data/connect/telegram-inbound-offsets.json` by default.
- If long answers used to disappear, verify that Connect is running a build that includes Telegram message chunking; Telegram accepts only up to 4096 characters per `sendMessage` call.
- If `typing` never appears, check Connect logs and the `OpenParrot:Telegram:ChatActionRefreshSeconds` / `OpenParrot:Telegram:MaxTypingSeconds` settings passed through Docker.
- If `typing` stays alive after the answer was delivered, verify Route is running a build that resolves Telegram chat actions through the Settings allowed-user mapping rather than parsing `AgentRequest.UserId` as a chat ID. In the polling path, `UserId` is the workspace user ID, not the Telegram chat ID.

## Telegram Chat Isolation

Telegram messages are now isolated per agent and per bot.

Isolation rules:
1. Every Telegram channel profile is assigned to at most one agent.
2. Every inbound chat is validated against that channel profile's allowed `(userId, chatId)` rows.
3. Every accepted inbound request uses the resolved workspace `userId` as context.
4. Every outbound delivery includes `agentId` and `chatId`, and Connect resolves the assigned channel profile's bot token before sending.
5. Outbound delivery is queued and processed by a dedicated background service so Telegram delivery is separated from Route's run execution.

This means a Telegram message can only travel between one Telegram channel profile and one agent binding, and only for users that are assigned to that agent.

## Is The Telegram Chat Stored With The Agent Runtime?

Yes. Agent runtime and Telegram binding now meet through Settings-backed channel profiles:
- display name
- description
- provider
- model
- system prompt
- update timestamp
- assigned Telegram channel profile
- telegram bot token on the channel profile
- allowed user/chat rows on the channel profile
- telegram polling flag on the channel profile
- telegram default parse mode on the channel profile

The agent ID is still carried in the internal `AgentRequest`, but the Telegram chat is resolved to a workspace user before Route sees the request.

## Restricting Processing To Approved Telegram Chats

The current implementation uses a whitelist model.

Recommended controls:
1. Configure the exact allowed `(userId, chatId)` rows on each Telegram channel profile.
2. Keep each Telegram channel profile assigned to only the intended agent.
3. Keep `UserAgentAssignments` current so revoked users stop being able to use the agent through Telegram.

Effective behavior:
- If a chat ID is missing from the channel profile, Connect ignores the message.
- If the mapped user is no longer assigned to the channel's agent, Connect ignores the message.
- Empty allowed user rows mean no Telegram chats can route to the agent.

For strict isolation, use all of the following together:
- a unique Telegram channel profile per agent
- allowed user/chat rows for channel-level authorization
- user-agent assignments for workspace-user authorization
- the decoupled Connect delivery worker, which always resolves the correct bot from `agentId`

## `user_question` Interactive Prompts

`user_question` is the only always-on built-in tool that lets the model pause its run and present the user with one or more structured questions. On the Telegram channel, Route renders the question as a single Telegram message with an inline-keyboard markup and waits for the user to tap an option, tap "Type your own answer", or send a free-text reply.

### End-to-end flow

1. The model calls `user_question` with a `questions` array. The tool registers a pending entry in Route's `PendingQuestionRegistry` and publishes the `agent.question` + `agent.question.notification` events on the run stream.
2. Route POSTs the question to Connect's `POST /api/channels/{channelKind}/questions` (internal token required; `channelKind` is `telegram`, `app`, or `web`) with the full descriptor list, the `RunId`, the `QuestionId`, and (for Telegram) the inline-keyboard markup. Connect stores the question in `ConnectQuestionContextCache` for any channel; for Telegram it additionally sends the message through `TelegramDeliveryService.SendQuestionMessageAsync` and populates `TelegramPendingQuestionCache` for the bot-callback path.
3. The user answers the question. Telegram users tap an option button (or type a free-text reply); other-channel clients render the `agent.question` SSE event and answer through `POST /api/channels/{channelKind}/questions/{questionId}/answer`.
4. Telegram's `callback_query` updates flow through `TelegramPollingService.HandleCallbackQueryAsync`; non-Telegram clients POST through the new Connect answer endpoint. Both paths land at `TelegramAnswerPoster`, which forwards the answer to Route's internal `POST /api/route/runs/{runId}/questions/{questionId}/answer`.
5. Route's answer endpoint resolves the awaiting `TaskCompletionSource` in the `PendingQuestionRegistry`, which unblocks the `user_question` tool. The run resumes with `status: "answered"` and the answers are written into the session as a `UserAnswer` `SessionMessage`.

### Client-facing answer endpoint (non-Telegram)

For Tauri clients the question is consumed through the `agent.question` SSE event (which already carries `runId`, `agentId`, `channel`, and the full `questions` array). The client answers by POSTing to:

```
POST /api/channels/{channelKind}/questions/{questionId}/answer
Required OpenParrot scope: questions:write (messages:write or agents:read is accepted for older app clients)
```

with body `{ "runId": "...", "selectedLabels": [...], "customText": "..." }`. Connect validates `runId` and `channelKind` against its question cache, then forwards the answer to Route. See [tools.md](../configuration/tools.md#non-telegram-client-answer-surface-iteration-2) for the full contract and response codes.

### `callback_data` convention

Telegram limits `callback_data` to 64 bytes. The user_question inline keyboard uses this compact form:

- `q:{questionId}|opt|q:{questionIndex}:{optionIndex}` — a single option tap. For `single` questions this resolves the answer immediately. For `multiple` questions it toggles the option in the cache.
- `q:{questionId}|done|q:{questionIndex}` — the "✓ Done" footer for `multiple` questions; consolidates the toggled set and resolves the answer.
- `q:{questionId}|free|q:{questionIndex}` — the "Type your own answer" button. Switches the question into free-text mode; the next plain-text message the user sends becomes the answer.

The Cache:

- `TelegramPendingQuestionCache.Put` stores `QuestionId → (RunId, AgentId, ChatId, MessageId, Questions, Selected, AwaitingFreeTextForIndex, ExpiresAt)` with a default 11-minute TTL.
- `TelegramPendingQuestionCache.ToggleSelection` and `MarkAwaitingFreeText` update the entry in place; `BuildFinalSelections` returns the resolved option labels for a multi-select "done" tap.
- `ConsumeByAwaitingFreeText` matches an incoming free-text message to the chat that's currently in free-text mode.

### Failed answer path

If the question is no longer in the cache (timed out, dismissed, or the message was an old one), `TelegramPollingService` calls `answerCallbackQuery` with `showAlert: true` and a short text ("Question no longer pending"). The Telegram keyboard message is also rewritten with an `✓ Answered` suffix after a successful `done` / single-select resolution so the user can see at a glance that the interaction is complete.
