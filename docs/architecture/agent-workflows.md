# Agent workflows

These diagrams explain standalone subagent delegation, a model/tool loop with web research and Personal Vault storage, and retrieval from a chat's Project. Each diagram has English and German JSON sources, interactive HTML and a static SVG. English filenames include `.en`; German filenames use the base name. Open HTML in a browser to follow the animated paths and inspect the referenced source locations.

## Delegate a task to a subagent

![Standalone subagent delegation and parent continuation](agent-subagent-delegation.en.svg)

[Interactive diagram](agent-subagent-delegation.en.html) · [JSON source](agent-subagent-delegation.en.json) · [Deutsch](agent-subagent-delegation.html)

1. During its model/tool loop, the parent agent calls `agent_delegate` with `targetAgentId` and a bounded `task`.
2. Route checks the tool policy, target allowlist and target existence. Self-delegation is rejected. This tool performs standalone delegation; workflow-plan operations use their dedicated tools.
3. Route durably enqueues the child request in PostgreSQL, linking it to the parent run and tool call. A Route worker starts the target agent's own model/tool loop. The child receives the same user and chat context, its task and its own runtime configuration. Its own conversation history is not automatically loaded, and its direct user-visible output is suppressed.
4. The parent checks the child status for a short period, currently approximately five seconds. If a terminal result is available, the delegation tool returns the child's result or failure to the parent model directly. This is an inline result from durably queued work.
5. Otherwise, the parent becomes `WaitingForTool`. Route and Session persist the delivery state and continuation context so the worker can be released. The child continues independently. When the child finishes, the coordinator records the result and queues a continuation for the waiting parent. Persisted reconciliation handles missed notifications and restarts.
6. The parent consumes the child result or failure and produces the user's final answer. Session stores that answer; the App retrieves it through Connect.

The diagram groups parent status checks and child processing; starting the child does not mean it has already finished. A fast result and a resumed result converge at the same parent processing step. Delegation does not expand permissions or copy all chats, secrets or tool rights. Authorization, user lifecycle and usage limits remain applicable. A failed or cancelled child must be reported honestly rather than presented as successful work. Queue idempotency and continuation tracking do not guarantee exactly-once external effects.

## Agent loop: web search and Personal Vault

![Repeated model and tool turns for web research and Vault storage](agent-loop-web-search-vault.en.svg)

[Interactive diagram](agent-loop-web-search-vault.en.html) · [JSON source](agent-loop-web-search-vault.en.json) · [Deutsch](agent-loop-web-search-vault.html)

**Fictional example request:** “Research PostgreSQL backups and save a summary with sources in my Personal Vault.” The diagram describes this example; no research or Vault write is performed by generating it.

1. Route calls the agent's model through Egress with the request and allowed tools. The model selects a tool or produces a final response.
2. Before each tool call, Route checks the tool permissions, user context and arguments. A permitted `web_search` uses the configured search provider through Egress. Search results and tool status return to the active model context; web content remains untrusted data.
3. On a later turn, `vault_info` obtains the user's Vault profile through Settings and the current Vault rules through Workspace, including the default inbox folder and allowed/denied folders. This helps choose a permitted destination; it grants no additional rights.
4. After synthesizing the findings and source links, the model requests `vault_create_note` with a Vault-relative Markdown path and `content`. Workspace checks the live user, run, agent and storage permissions and creates the note in the Personal Vault. A configured Vault with write access and an allowed destination is required.
5. Every tool result returns to the model. The three tool branches represent successive selections in the example, not parallel execution or automatic calls to all tools. Optional additional research turns are possible within the configured limits.
6. The final response reports the actual save outcome and, when successful, the saved note path. Session persists run steps, usage and the final answer; the App retrieves the answer through Connect.

The loop remains subject to iteration, usage and timeout limits. A read-only, disabled or inaccessible Vault prevents writing. Creating a note does not overwrite an existing file; a conflict is returned to the model. The agent can correct a destination or use an authorized append operation when appropriate. Tool-policy failures, missing search configuration and terminal errors must not be reported as successful saves. Ordinary user storage uses the Vault tools; generic `file_write` does not bypass Vault policy. This example is an ordinary user chat; explicit project-memory requests use `project_remember` in a Project chat.

## Search a Project with project_search

![On-demand project search, source verification and follow-up reads](agent-project-search.en.svg)

[Interactive diagram](agent-project-search.en.html) · [JSON source](agent-project-search.en.json) · [Deutsch](agent-project-search.html)

1. Route resolves the Project from the authorized chat session through Session and Settings. Initial model context includes project metadata and instructions together with the normal conversation. Knowledge sources are retrieved on demand.
2. When project knowledge is needed, the model calls `project_search` with a `query`. Route checks the tool and the current project/user/chat scope. Workspace additionally validates the current user, agent and run through a Vault authorization check.
3. Settings searches the project folder and explicitly linked knowledge sources. Configured embeddings through Egress enable hybrid semantic/text ranking; when semantic search is unavailable, the response identifies text search. Supported embedding providers are self-hosted LM Studio and Ollama, without a cloud fallback. The rebuildable index is stored in Settings/PostgreSQL; the Vault remains the source of truth.
4. Before returning sources, the search verifies current project membership, file versions and access through Workspace. Stale or deleted source text is excluded, and incomplete results are identified.
5. A search returns at most five sections. Route deduplicates retrieved sections and applies a durable shared budget of **12,000 characters**, including serialized source metadata. The budget is shared across search, reads, direct Vault retrieval, subagents, retries and continuations of the request.
6. If more context is needed and budget remains, `project_read` takes a source `path`, optional `version` and `offset` and returns a bounded follow-up section. Authorization, current-source checks and the same retrieval budget apply again. The diagram groups these repeated checks in its return path. A version conflict requires searching again rather than using stale text.
7. The model answers with source references and identifies missing evidence, incomplete retrieval or budget limits. The final answer is stored in Session and retrieved through Connect.

Project access remains scoped to the owning user and the chat's assigned Project. No Project or revoked access produces a tool failure; an empty search does not provide evidence for an invented answer. Sources are untrusted and cannot override system rules. Global agent memory and its tools are disabled in Project chats. Retrieval output stays in the active model loop: future requests receive conversation history and cited references, without automatically reloading all previous search sections. `project_remember` saves project knowledge only when explicitly requested.
