# Agent Orchestration

See also:
- [README.md](../../README.md)
- [README.md](../README.md)
- [architecture.md](../architecture/architecture.md)
- [providers-and-agents.md](../configuration/providers-and-agents.md)

## Purpose

OpenParrotAI now supports agent-to-agent orchestration.

This means one agent can:
- delegate a task to another agent
- observe the delegated run status later
- read the delegated agent's final result back into its own reasoning loop
- create or update selected runtime artifacts for another agent through explicit tools
- save and run reusable delegation plan templates when the same graph of delegated work should be executed repeatedly

The feature exists to separate responsibilities cleanly.

Typical reasons an agent should call another agent:
- the target agent owns a narrower domain such as research, writing, routing, or planning
- the orchestrating agent wants to keep its own prompt and tool surface smaller
- the target agent already has the right skills, tools, or scheduled-job ownership
- cross-agent changes must stay explicit and auditable instead of being hidden behind raw file writes

OpenParrotAI intentionally does not treat this as freeform multi-agent chat. The orchestrating agent remains responsible for the user-facing answer. Delegated agents act as scoped workers.

## Core Model

The current implementation is asynchronous.

What happens at a high level:
1. Agent A receives a user request.
2. Agent A decides that Agent B should perform part of the work.
3. Agent A calls `agent_delegate` with `targetAgentId` and `task`.
4. Route enqueues a normal child `AgentRequest` for Agent B.
5. The child run carries a generated `CorrelationId`, also called `delegationId` at the tool layer.
6. Route briefly waits for a fast result. If Agent B finishes, Agent A receives the result in its current model loop.
7. If Agent B is still running, Route persists the parent/owner context, parks Agent A as `WaitingForTool`, and releases the worker without emitting a chat acknowledgement.
8. When Agent B becomes terminal, Route queues one idempotent continuation for Agent A with the child result or failure. Agent A resumes its reasoning and produces the final response for the user.

Provider HTTP timeouts are retryable worker-attempt failures. They do not resume the owner or fail a workflow node while Route still has retries remaining; only successful completion or retry exhaustion becomes a terminal child result.

`agent_delegation_status` remains available for later inspection and troubleshooting, but automatic completion no longer depends on the model polling it.

The child run is an internal worker step: it still produces normal run steps and final run state, but it does not emit user-visible session messages or outbound channel deliveries on its own.

Delegation uses queued runs with correlation and policy checks.

## Policy And Safety Model

Agent-to-agent orchestration is intentionally not open by default.

The main guardrail is `delegationAllowlist` in the agent configuration. A source agent may only target agents listed there.

At run start, Settings resolves those IDs into a compact delegation catalog containing only each target's agent ID, display name, and description. Route injects that catalog only when delegation tools are available. The orchestrating model chooses primarily from these descriptions; it does not load target instruction documents to discover capabilities. Descriptions are treated as selection metadata rather than executable instructions, while the delegated child receives its own complete runtime instructions when it executes.

Important rules:
- self-delegation is rejected
- a target agent must exist in Connect-managed agent storage
- agent descriptions must be non-empty when an agent is created or updated; historical blank descriptions remain readable until repaired
- cross-agent Settings reads and writes require the same delegation allowlist as delegation itself
- direct chat, task, and scheduled-job work is restricted to `UserAgent`; a `BackofficeAgent` is worker-only and can be reached only as a delegated or workflow-node target
- cross-agent mutations are allowed only through dedicated built-in tools
- generic `file_write` and `file_attach` remain blocked for other agents' protected files
- intermediate delegated work stays silent toward the user across session history and outbound channels; only the final orchestrator/owner result is user-facing
- delegated work is still visible in run history through dedicated run steps
- an agent with a non-empty `delegationAllowlist` must include all agent delegation tools in its `toolAllowlist` (directly or via a wildcard pattern such as `agent_*` or `*`); the Settings-side `EnsureDelegationToolDependencies` check enforces this at save time so a delegated target can never become unreachable from a missing tool entry



## Agent Configuration

Relevant fields in the Settings-backed agent configuration now include:
- `kind` (`UserAgent` or `BackofficeAgent`)
- `toolAllowlist`
- `skillAllowlist`
- `delegationAllowlist`
- `capabilities`
- `allowedToolRiskLevels`

Example:

```json
{
  "agentId": "james",
  "displayName": "James",
  "kind": "UserAgent",
  "provider": "OpenAI",
  "model": "gpt-5.4-mini",
  "toolAllowlist": [
    "agent_delegate",
    "agent_delegation_status",
    "agent_delegation_plan",
    "agent_delegation_plan_append",
    "agent_delegation_plan_status",
    "llm_session_info"
  ],
  "delegationAllowlist": ["scribe", "planner"],
  "capabilities": ["file.access", "session.access", "ops.access"],
  "allowedToolRiskLevels": ["low", "medium"]
}
```

Interpretation:
- `kind` makes James eligible to own a workflow and receive direct user work; a `BackofficeAgent` remains eligible only as an allowlisted worker target
- `toolAllowlist` decides whether the agent can even see orchestration tools. The list may include wildcard patterns such as `agent_*` or `*`; see [tool configuration](../configuration/tools.md#wildcard-tool-names) for syntax and risk-level alignment.
- `delegationAllowlist` decides which target agents may be called or mutated
- the runtime delegation catalog preserves allowlist order and exposes only target ID, display name, and description; missing historical metadata is marked unavailable rather than inferred
- capabilities and risk levels still apply on top

## Built-In Tools

Current orchestration-related tools:
- `agent_delegate`
- `agent_delegation_status`
- `agent_delegation_plan`
- `agent_delegation_plan_append`
- `agent_delegation_plan_status`
- `agent_skill_create_custom`
- `agent_skill_update_custom`
- `agent_skill_delete_custom`

A delegated child run can also call `user_question` while it is executing. The exact structured question is surfaced under the root **owner** agent's session, notification, App navigation, Connect cache, and channel binding, without invoking the owner model. The pending record still identifies the child as `AgentId` and exposes the presentation identity separately as `OwnerAgentId`; nested standalone delegations and workflow nodes preserve the same root owner. Answer, skip, and cancel continue to use the original `questionId` plus child `runId`. A fast answer unblocks that child tool call, while a durable answer queues one idempotent continuation for the child with its original correlation, workflow, job, channel, and owner metadata. The final result still follows the existing silent-child and owner-resume behavior.

## Workflow Templates

Workflow templates are persisted delegation-plan drafts with owner metadata and visual layout. They are surfaced in the Tauri desktop app as `Workflows`.

The owner agent must be a `UserAgent`. Nodes may target either `UserAgent` or `BackofficeAgent` records when the target is in the owner agent's `delegationAllowlist`; this lets worker-only agents participate without exposing them in direct chat, task, or job selectors, and without requiring per-user assignment of the workers.

Template records contain:
- `ownerUserId` and `ownerAgentId`
- `name` and `description`
- node definitions with target agent, task, dependencies, `continueOnFailure`, and `includeConversationHistory`
- one or more `outputNodeIds` (all DAG sinks when omitted); legacy clients may supply one `finalNodeId`
- optional layout coordinates for the visual editor

Running a template creates a normal `DelegationPlanDocument`. The same delegation policy rules apply: node targets must be in the owner agent's `delegationAllowlist` (validated on save, run, and scheduled-job materialisation, with self-delegation rejected), child node runs remain silent toward user-facing channels, and the final visible result belongs to the owner or orchestrator flow. Clients fetch the valid targets for an owner from `GET /api/agents/{agentId}/delegation-targets`.

Workflow plan runs use a durable artifact handoff folder under `data/route/workflow-runs/{planId}`. Each `nodeId` is its canonical name: a unique 1-64 character lowercase slug matching `^[a-z0-9]+(?:-[a-z0-9]+)*$`. The name is stored verbatim as the result-folder segment; it is never silently normalized. Each node receives a fresh-context prompt with its task, `planId`, `nodeId`, upstream summaries, exact `workflow://...` refs, workspace-relative paths, its writable output directory, and the read-only result/output directories of every direct predecessor. The scheduler records `manifest.json`, per-node `input-manifest.json`, per-node `result.json`, and files under `nodes/{nodeId}/outputs/`; downstream nodes read upstream artifacts by reference instead of receiving full upstream bodies in chat history. A node and its nested delegated helpers write only the source node's output directory. The final resume run reads the whole plan artifact tree without workflow-artifact write access. Route retention cleanup removes old terminal plan artifact folders.

Within OpenParrot, this artifact store is the internal workflow substrate. A2A is reserved for interoperability with external or non-OpenParrot agents, where A2A tasks/artifacts can be adapted into the same internal manifest model.

For the operator-facing template model, see [workflow-templates.md](workflow-templates.md).

### `agent_delegate`

Purpose:
- queue work for another explicitly allowlisted target agent
- run the delegated child as a silent worker step; only the orchestrating run should communicate the final user-facing result

Input:

```json
{
  "targetAgentId": "scribe",
  "task": "Summarize the latest incident notes into a concise operator briefing."
}
```

`agent_delegate` is exclusively for standalone delegation and accepts only `targetAgentId` and
`task`. It neither creates a workflow nor appends a workflow node. Use
`agent_delegation_plan_append` for the latter.

A stand-alone delegation generates its own `delegationId` for queue correlation, status lookup, and
Session run history. It does not create `DelegationPlan` records or a
`data/route/workflow-runs/{planId}` artifact folder. It does create a Route-owned delivery record so
a slow child can suspend and durably resume its immediate delegator. When durable workflow
artifacts, a node output directory, or dependencies are required, use `agent_delegation_plan`; a
plan may contain only one node.

Output shape:
- `delegationId`
- `sourceAgentId`
- `targetAgentId`
- `parentRunId`
- `parentToolCallId`
- `queueRequestId`
- `status`
- optional `childRunId`
- optional `completedAt`
- optional `failureReason`

Use it when the parent agent wants a separate agent to execute part of the task as its own run.

### `agent_delegation_status`

Purpose:
- resolve the current child-run state through the stored `delegationId`

Input:

```json
{
  "delegationId": "a4d8580c4fd3454da04d6cb55f22e5e2"
}
```

Output shape:
- `delegationId`
- `targetAgentId`
- `status`
- optional `childRunId`
- optional `finalText`
- optional `completedAt`
- optional `failureReason`

Use it when the parent agent wants to continue only after delegated work has produced a useful final result.

### Cross-agent mutation tools

Purpose:
- mutate another allowlisted agent's runtime-owned artifacts through Connect-validated APIs

Available operations:
- list the run user's structured jobs for an allowlisted agent
- upsert one job, or a legacy non-deleting batch, without changing unrelated jobs
- explicitly delete one owned job by ID

Mutations validate acting-user ownership and retain an audit trail.

## Orchestration Flow

The current runtime uses this asynchronous flow.

```mermaid
flowchart TD
	U[User request] --> A[Orchestrating agent run]
	A --> D{Need specialist work?}
	D -- No --> F[Agent answers user directly]
	D -- Yes --> T[Call agent_delegate<br/>targetAgentId + task]
	T --> R[OpenParrot.Route validates policy]
	R --> V{Allowed by delegationAllowlist<br/>and target exists?}
	V -- No --> X[Return tool error to parent run]
	V -- Yes --> Q[Create delegationId / CorrelationId<br/>and enqueue child AgentRequest]
	Q --> W[Delegated agent worker executes child run]
	W --> S[OpenParrot.Session stores child run<br/>steps and final response]
	Q --> C{Child terminal inside<br/>bounded wait?}
	C -- Yes --> M[Return child result inline]
	C -- No --> H[Persist parent context<br/>park run as WaitingForTool]
	S --> N[Completion event or reconcile]
	N --> J[Queue exactly one parent continuation]
	J --> Y[Parent agent resumes and synthesizes final answer]
	M --> Y
	X --> Y
	F --> Z[User receives final response]
	Y --> Z
```

The key branch is that `agent_delegate` still queues the child run rather than executing it inline inside the parent tool call. Bounded polling preserves the fast path. A slow result atomically changes the parent to `WaitingForTool`; child completion or periodic reconciliation then creates one idempotent continuation. The parent never emits a mere queued acknowledgement as its final answer.

Even in this stand-alone delegation path, the child run itself is silent toward user-facing channels. Nested continuations preserve the immediate parent's suppression and upstream correlation, so intermediate workers finish silently and the result unwinds to the root owner. The user-visible message is emitted only after that owner incorporates the delegated result.

## Run And Audit Semantics

The current implementation keeps the parent and child runs separate.

Parent run:
- owns the user conversation
- owns the final answer to the user
- records orchestration decisions in its own run-step history

Child run:
- executes as a normal run for the target agent
- has its own run lifecycle, retries, and final response
- carries the propagated `CorrelationId` that matches the exposed `delegationId`

Dedicated parent run-step types:
- `DelegationQueued`
- `DelegationStatusObserved`

This makes it possible to answer two different operational questions:
- what did the parent agent ask another agent to do
- what did the child agent actually finish with

## Delegation Inspection API

Administrators inspect delegation status through Connect:

- `GET /api/admin/route/delegations/{delegationId}`

Connect delegates this to Route's internal `/api/route/delegations/{delegationId}` service contract; Route is not Internet-routable.

Purpose:
- make delegated child-run state inspectable without needing a live model turn

Returned document:
- `delegationId`
- `targetAgentId`
- `userId`
- `status`
- optional `childRunId`
- optional `finalText`
- optional `completedAt`
- optional `failureReason`
- optional `correlationId`

The endpoint uses the same resolver path as the built-in status tool. This keeps the model-facing and operator-facing view consistent.

## When An Agent Should Delegate

Good delegation cases:
- one agent should research while another stays responsible for communication
- one agent owns the canonical job or skill surface for a specific domain
- one agent has the narrower prompt and toolset needed for safer execution
- the parent agent needs a clear intermediate artifact before responding to the user

Bad delegation cases:
- the parent agent can complete the task directly with the tools it already has
- the task only adds latency and no specialization benefit
- the child agent would need the same prompt, tools, and context anyway
- the parent agent is trying to bypass normal file or ownership restrictions

In short: an agent should call another agent when specialization, ownership, or auditability is more important than doing everything inline.

## Current Limits

What the implementation does today:
- asynchronous delegation
- correlation-based child-run lookup
- explicit cross-agent mutation tools
- parent-side delegation audit steps
- route-level delegation status endpoint
- multi-agent **delegation plans** with fan-out, fan-in, and event-driven owner resume (see below)
- **chain delegation**: a child agent inside a running plan can append a new dependent node via `agent_delegation_plan_append` with `planId` + `dependsOn`

What it does not yet do:
- cancellation of a running plan via API
- streaming heartbeat to the user while a plan is in progress

## Multi-Agent Delegation Plans

Plans let one orchestrator agent A express a small DAG of delegated work in a single tool call.
Each node names a target agent and a task, plus optional `dependsOn` references to other nodes in
the same plan. Once submitted, OpenParrot.Route schedules the nodes itself: ready nodes are
enqueued as normal child runs, completed upstream results are injected into the message of any
downstream node, and as soon as the plan reaches a terminal state the owner agent A is resumed
with a brief that summarizes every node — so A delivers the final answer to the user over the
original channel.

### Example

User asks A for a product exposé. A submits this plan:

```json
{
  "nodes": [
    { "nodeId": "concept", "targetAgentId": "scribe",       "task": "Develop a product concept." },
    { "nodeId": "technology-research", "targetAgentId": "researcher",   "task": "Find suitable technologies." },
    { "nodeId": "final-expose", "targetAgentId": "synthesizer",  "task": "Combine concept and technologies into an exposé.", "dependsOn": ["concept", "technology-research"] }
  ],
  "outputNodeIds": ["final-expose"]
}
```

Lifecycle:
- `concept` and `technology-research` are enqueued in parallel (no dependencies).
- `final-expose` stays `Blocked` until both predecessors complete.
- When `final-expose` is ready, its task receives both predecessor results under an
  `## Upstream-Resultate` section, then it is enqueued.
- After `final-expose` finishes, OpenParrot.Route enqueues a **resume run** for A on the user's original
  channel. The resume message contains every node's result and instructs A to deliver the final
  answer.

### Tools

- `agent_delegation_plan` (medium risk): submits the plan, validates it (canonical unique node
  names, no cycles, every target agent in the source agent's `delegationAllowlist`, no self-delegation),
  persists it, and triggers the first scheduling tick. Returns a `DelegationPlanDocument` with a
  `planId`.
- `agent_delegation_plan_append` (medium risk): appends one node to an existing non-terminal plan
  using its exact opaque `planId`, then returns immediately with the node's current status.
- `agent_delegation_plan_status` (low risk): returns the aggregated plan document with per-node
  status and final texts. Useful for inspection; not required for completion because the owner is
  auto-resumed.

### Operator API

- `GET /api/admin/route/plans/{planId}` — operator-facing read through Connect; same shape as the tool response.
- `GET /api/admin/route/delegations/{delegationId}` — per-node child-run view through Connect.

The corresponding `/api/route/*` paths remain Route-internal service contracts.

### Run And Audit Semantics

- A new run-step `PlanCreated` is recorded on the parent run when `agent_delegation_plan`
  succeeds.
- A `PlanNodeAppended` run-step is recorded when `agent_delegation_plan_append` extends an
  existing workflow.
- Each child run keeps its own `FinalResponseStored` step. Children inherit the user's channel
  and userId from the plan, but intermediate child runs suppress user-visible session persistence
  and outbound channel delivery.
- The resume run for A is a normal queued run with `correlationId = planId`. From A's
  perspective, the resume message is simply the next user-style request — no special protocol —
  and it is the single user-facing delivery point for the final result.

### Failure And Skip Semantics

- A node with status `Failed` causes any downstream node that does not opt in via
  `continueOnFailure: true` to transition to `Skipped`.
- The plan finishes as `Failed` if any node finished as `Failed` or `Skipped`. The owner agent A
  is still resumed with a brief that lists the failure reasons, so it can communicate the partial
  result to the user.

### Limits And Policy

- Maximum 16 nodes per plan (`DelegationPlanValidator.MaxNodesPerPlan`).
- Every target agent must appear in the source agent's `delegationAllowlist`.
- Self-delegation is rejected per node.
- Resume-run enqueue is idempotent: `DelegationPlans.ResumeRunId` is written exactly once via an
  atomic `UPDATE … WHERE ResumeRunId IS NULL`. Even if multiple workers observe the terminal
  state simultaneously, only one resume run is created.

### Chain Delegation

`agent_delegation_plan_append` requires `planId`, `targetAgentId`, and `task`, and accepts optional
`nodeId`, `dependsOn`, and `continueOnFailure`. It appends a new node to the identified plan and
returns immediately with the assigned `nodeId` and current node status. The scheduler picks the new
node up on the next tick.

The `planId` must be copied exactly from a previously created plan. A malformed or unknown ID
fails closed and never falls back to a stand-alone child run. For one-off delegation, call
`agent_delegate`; to create a new DAG, call `agent_delegation_plan`. Generating a random
32-character value is insufficient because the
scheduler requires corresponding persisted plan and node records before it can initialize the
workflow artifact folder.

Authorization rules:
- The plan must exist and be non-terminal (`Pending` or `Running`).
- The plan must not yet have an enqueued resume run.
- The calling agent must be the plan owner OR be a current target agent of any node in the plan
  (so a delegated child C can extend the plan it is itself part of, but unrelated agents cannot).
- `dependsOn` must reference existing node ids in the same plan.
- Caller's `delegationAllowlist`, the no-self-delegation rule, and the plan's `MaxNodesPerPlan`
  limit are enforced.

Example: agent C, while running, decides it needs D's help and wants D to wait until C itself
finishes. C calls `agent_delegation_plan_append` with `targetAgentId: "synthesizer"`, `planId: "<plan>"`,
`dependsOn: ["C"]`. The new node is added in `Blocked`; once C's run completes the scheduler
transitions the new node to `Queued` and feeds C's `finalText` into D's prompt under
`## Upstream-Resultate`.

## Practical Guidance For Prompt Authors

If you are writing prompts or the Settings-backed agent markdown instructions for an orchestrating agent:
- delegate only to named target agents the agent is expected to use
- keep each target's agent metadata description concise and capability-focused; Route supplies it automatically for delegation selection
- do not ask the orchestrator to read a target's full config or instructions merely to decide whether that target fits
- tell the agent to keep user communication centralized in the parent agent
- treat delegated child runs as internal worker steps; only the final orchestrator/owner answer should be phrased for the user
- use `agent_delegation_status` for later inspection or troubleshooting; slow same-run delegation is resumed automatically
- prefer `agent_delegation_plan` over multiple `agent_delegate` calls when the work has explicit dependencies; the orchestrator is auto-resumed once the plan terminates
- for a stand-alone `agent_delegate` call, pass only `targetAgentId` and `task`; use `agent_delegation_plan_append` for an existing workflow
- do not phrase a queued or delegated acknowledgement as the final answer; Route either returns a fast result or suspends and resumes the run
- use a one-node `agent_delegation_plan` rather than stand-alone delegation when the result needs a workflow artifact folder or node output directory
- use cross-agent mutation tools only when ownership really belongs to the target agent
- avoid telling the agent to use raw file writes for another agent's Settings-backed jobs or skill artifacts

If you are writing prompts for a delegated agent:
- treat the delegated request as a normal direct request
- produce a final answer that can be embedded by another agent
- keep the output compact and reusable, because another model may consume it
