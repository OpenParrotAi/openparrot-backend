# Workflow Templates

Workflow templates are reusable delegation plans authored by an operator or user-facing client and stored as Route-owned plan-template records. They let a user run the same directed graph of delegated agent work repeatedly without asking one agent to reconstruct the graph from scratch each time.

## Relationship To Delegation

A single `agent_delegate` call creates one silent child run for one target agent. A workflow template describes a whole `DelegationPlan`: a directed acyclic graph of nodes, where each node delegates work to a target agent and may depend on earlier nodes.

Use a single delegation when one specialist agent should answer one subtask. Use a workflow template when the same multi-agent structure should be saved, reviewed, edited, and run again.

## Template Shape

A template stores:

- `templateId`: stable template identifier.
- `ownerUserId`: user that owns the template.
- `ownerAgentId`: agent that owns orchestration for the template.
- `name` and `description`: operator-facing metadata.
- `nodes`: canonical node name (`nodeId`), target agent, task text, dependencies, `continueOnFailure`, and `includeConversationHistory` per node.
- `outputNodeIds`: one or more nodes whose results are treated as co-primary workflow outputs. When omitted, every DAG sink is selected.
- `finalNodeId`: deprecated singleton compatibility field used by older clients.
- `layout`: canvas coordinates so the visual editor can reopen the graph as authored.

Running a template creates a normal `DelegationPlanDocument`. The template itself is configuration; the plan run is runtime state.

The owner must be a `UserAgent`, because it owns the user-facing workflow result. Node targets must be members of the owner agent's `delegationAllowlist`; they may be either `UserAgent` or `BackofficeAgent`, so backoffice agents are intentionally available here as silent workers even though they cannot receive direct chats, tasks, or scheduled jobs. A node target does not need to be assigned to the owner user — the allowlist is the policy. Existing agents with no stored kind are treated as `UserAgent`.

## Execution Semantics

Route enqueues nodes whose dependencies are satisfied. Each node becomes a silent delegated child run and is tracked independently. Nodes blocked by failed dependencies are skipped unless the downstream node explicitly has `continueOnFailure=true`.

The final visible answer remains the responsibility of the owner/orchestrating run. The owner receives all selected output nodes as co-primary results and emits one user-facing completion. Intermediate child runs remain auditable through run and run-step history, but they do not write user-visible chat history or channel replies on their own.

## Runtime Artifacts

Each plan run also gets a Route-owned artifact folder under the workspace data area:

```text
data/route/workflow-runs/{planId}/
  manifest.json
  nodes/{node-name}/input-manifest.json
  nodes/{node-name}/result.json
  nodes/{node-name}/outputs/
```

`nodeId` is the user-visible canonical node name and the literal `{node-name}` folder segment. It must be unique within the workflow and match `^[a-z0-9]+(?:-[a-z0-9]+)*$` with a maximum of 64 characters. Names are never silently normalized. Renaming a template node changes future runs only; active and historical run folders remain immutable.

Artifacts are addressed in prompts and status documents with logical `workflow://{planId}/...` refs plus workspace-relative paths. A downstream node receives every direct predecessor's result and output-directory refs, including empty output folders, rather than full upstream bodies pasted into chat history. It may read those direct predecessor paths and its own input manifest/output directory, but it may write only its own output directory. The conventional machine-readable deliverable is `nodes/{node-name}/outputs/result.json`; nodes may freely create, replace, rename, or remove it and any other files or subfolders beneath `outputs/`. In contrast, `nodes/{node-name}/result.json` is Route-owned lifecycle metadata and remains read-only. Nested standalone helpers inherit the source node's artifact scope. The final plan-resume run may read the complete plan artifact tree but cannot write workflow artifacts. Unrelated siblings, transitive-only ancestors, other plans, and Route-owned metadata remain inaccessible.

Workflow nodes are not given personal-vault tools or vault-profile instructions. This keeps allowlisted backoffice workers, which do not need a direct user assignment, inside the workflow artifact boundary. When a node task requests delivery to the user's vault, the node writes the deliverable to its own output directory and flags the deferred delivery in its summary; the assigned owner agent performs the vault write during the final plan-resume run.

When a user starts a workflow from a curated workflow result, Route copies the complete result into the new plan's private input tree before scheduling. Every node may read that start-time snapshot but cannot change it. Later edits to the canonical result do not affect the running plan, and the copied input is not included when the new plan publishes its own result.

When a node completes, Route records `result.json`, indexes files in the node output directory, and captures the node's final text as `outputs/final-response.md` when the node did not already create that file. The plan resume message sent to the owner agent contains concise node summaries, the run manifest, and final artifact refs. Route retention cleanup removes workflow-run artifact directories for terminal plans older than the configured retention cutoff, while preserving active plan directories.

Workflow runs also honor the owner user's usage limit. If a limit is exceeded before a template run starts, the run request is rejected. If a node is already queued when the limit is exceeded, Route marks that node failed, writes the failure into the node result document, and continues normal plan completion/skip semantics.

A2A remains the intended interoperability boundary for external or cross-framework agents. Internal OpenParrot workflows use the artifact folder and delegation-plan scheduler directly; an A2A adapter can later map A2A task artifacts into this manifest model.

## App UI

The Tauri desktop app exposes templates under `Work -> Workflows`. The page provides a canvas-style editor for canonical node names and result-folder previews, node layout, target agents, task text, dependencies, multi-output selection, run history, and template execution. New drafts infer every current sink until the author explicitly changes the output selection.

## Public API

Workflow clients use Connect's subject-bound surface:

- `GET /api/workflows` and `GET /api/workflows/{templateId}` list visible templates.
- `PUT /api/workflows/{templateId}` saves a template; `DELETE` on the same path removes one the caller is allowed to delete.
- `GET /api/workflows/{templateId}/deletion-impact` previews dependent records.
- `GET/POST /api/workflows/{templateId}/runs` lists or starts runs, and `POST /api/workflows/{templateId}/runs/{planId}/cancel` cancels one.
- `/api/workflows/{templateId}/shares` manages sharing grants subject to owner/admin policy.

Route's `/api/route/plan-templates/*` endpoints are internal service contracts and are not exposed through Traefik.

## Policy Notes

Workflow node targets are gated by the owner agent's `delegationAllowlist` — the same policy the `agent_delegate`, `agent_delegation_plan`, and `agent_delegation_plan_append` tools enforce. Route validates node targets on template save, on template run, and when a scheduled job materialises a template; self-delegation is rejected and the checks apply to every principal, including admins and internal callers. Connect enforces the same rule before forwarding, so violations fail early with the same message. Read, list, and delete stay ownership-gated only, so a template whose targets fell out of the allowlist remains visible and fixable but will not save or run until corrected.

The workflow editor populates its node-target picker from `GET /api/agents/{agentId}/delegation-targets`, which returns the owner agent's allowlisted targets (id, display name, description, kind). Callers must be admins/internal or have the owner agent assigned.

Conversation history inclusion is explicit per node so templates can keep worker context small unless prior user context is genuinely needed.

## See Also

- [agent-orchestration.md](agent-orchestration.md)
- [Architecture overview](../architecture/architecture.md)
