# From a chat message to an answer

These three flowcharts show how an App-channel message travels through the current OpenParrotAI architecture. Start with the overview, then follow the ingress and execution diagrams. Each diagram is available in English and German. English filenames include `.en`; the original filenames contain the German diagrams. Open the HTML files in a browser to explore the animated paths; SVG previews show the complete flow.

## Overall flow

![Chat message flow through the OpenParrotAI architecture](chat-message-flow.en.svg)

[Interactive overview](chat-message-flow.en.html) · [Editable JSON](chat-message-flow.en.json) · [Deutsch](chat-message-flow.html)

1. The app sends the selected agent, chat session, message and optional attachments through Tauri to `POST /api/messages` over HTTPS.
2. Traefik forwards to Connect, the only external backend API entry point. Connect checks authentication, access and request limits, resolves the chat through Session and prepares attachments.
3. Connect submits the request to Route. Route stores it in a PostgreSQL-backed queue. Connect returns `202 Accepted` with the routed request ID. This confirms acceptance; the agent's answer is produced asynchronously.
4. A Route worker prepares the agent's context, calls the model through Egress and executes permitted tools when requested. Tool results become input to subsequent model calls.
5. Session stores the answer and run status. The app retrieves the stored conversation and activity through Connect. The backend run continues if the app disconnects.

| Component | Role in this flow |
| --- | --- |
| App / Tauri | Send the request, show pending activity and refresh stored messages. |
| Traefik / Connect | HTTPS ingress, authorization, validation, chat resolution, attachment preparation and read APIs. |
| Identity | Verify that the user access token and account are still active; Connect also validates the JWT. |
| Settings | Agent access, runtime configuration, instructions, skills and tool policies. |
| Route | Durable queue, workers, model turns, tool execution and continuations. |
| Session / PostgreSQL | Chat sessions, messages, runs, steps, usage and audit records. Route also persists its queue in PostgreSQL. |
| Workspace | Managed file access for tools, subject to user and agent permissions. Connect stores inbound attachments in managed attachment storage. |
| Egress / provider | Policy-controlled provider calls, web access and approved MCP integrations. |

Internal service calls use mutual TLS and restricted service scopes. Route and Settings do not have unrestricted internet access. Native external tool execution is disabled; built-ins and approved MCP integrations are active.

## Message ingress

![Message ingress and acceptance](chat-message-ingress.en.svg)

[Interactive ingress diagram](chat-message-ingress.en.html) · [Editable JSON](chat-message-ingress.en.json) · [Deutsch](chat-message-ingress.html)

The normal path is `send_chat_message` → HTTPS → Connect → Session chat resolution → Route queue → acceptance response. Connect scopes the request to the authenticated user, checks account and agent access, validates content and attachments, and enforces ingress rate limits. Active chat-history compression blocks a new message before attachment persistence. Route also checks usage limits, chat-scope locks and idempotency when enqueueing.

Every ingress check can return an error; the side branch illustrates rejection and groups the individual failure paths. For example, an invalid token returns `401`, denied access returns `403`, malformed content returns `400`, and active compression or conflicting idempotency returns `409`. Limits and unavailable upstream services can prevent acceptance. A rejected request does not receive a successful acceptance response; chat resolution or attachment preparation may already have occurred.

A recognized session-reset command clears the scoped conversation and returns a confirmation without starting an agent run. The charts focus on ordinary chat messages. Queue idempotency does not guarantee exactly-once external side effects.

## Agent execution and answer

![Agent execution, tool loop and answer retrieval](chat-message-execution.en.svg)

[Interactive execution diagram](chat-message-execution.en.html) · [Editable JSON](chat-message-execution.en.json) · [Deutsch](chat-message-execution.html)

The Route worker takes a queued request and rechecks whether processing is allowed. Settings supplies the agent configuration; Session supplies conversation history. Route creates the run and persists the user message before normal model processing. Explicit skills, project context and permitted memory can contribute to the prompt.

Provider completions travel through Egress. Route records model steps and token usage in Session. If the model requests tools, the tool executor checks permissions and executes allowed built-ins, managed Workspace operations or approved MCP calls through Egress. Tool results feed the next model turn. A user question or delegation can suspend the run durably; an answer or child result can queue a continuation that restores the saved context. The diagram groups these conditional waiting paths.

A final model response is stored as an assistant message, followed by the final run status. Iteration limits and terminal failures can end the run with a failure result. Provider failover and queue retries are bounded and depend on configuration and whether replay is safe; external effects are not guaranteed to occur exactly once. Check unclear outcomes before resending. Steps, usage and audits are persisted throughout processing, not only at the end.

The active chat view refreshes messages every **4 seconds** and invalidates the message query after successful sending. While the agent is working, activity is refreshed approximately every **1 second**, subject to view state and stopping conditions. This App flow polls stored messages and activity; the separate run-event SSE endpoint is not its answer delivery mechanism. Read access remains scoped to the user and chat.
