# Scheduling

See also:
- [README.md](../../README.md)
- [README.md](../README.md)
- [overview.md](../overview.md)
- [providers-and-agents.md](../configuration/providers-and-agents.md)
- [runtime-and-deployment.md](../deployment/runtime-and-deployment.md)
- [operations.md](../operations/operations.md)

This page is the primary reference for Settings-backed scheduled jobs in OpenParrotAI.

## Overview

OpenParrotAI stores scheduled jobs in `OpenParrot.Settings` as structured job records. Legacy files under `docker/workspace/agents/<agentId>/JOBS.md` remain useful only for import, validation, and shipped examples.

The current scheduling model works as follows:
- Route runs a scheduler loop that reads each agent's Settings-backed job definitions.
- Due jobs are enqueued as normal agent requests with channel `Schedule`.
- Each scheduled job is expected to carry a `creatorUserId` so the run executes inside one concrete user context.
- Scheduler state is persisted in the Route PostgreSQL database (openparrot_route) so the same scheduled occurrence is not enqueued twice after a restart.
- Scheduled runs reuse the normal Route worker and orchestrator path.
- Final responses are associated with the creator user and are currently mirrored into that user's app channel.
- Scheduled jobs honor the creator user's usage limit. If the limit is already exceeded, Route skips the occurrence, emits a notification, and advances scheduler state for that occurrence instead of retrying in a tight loop.

## Structured Format And Legacy Import

The runtime source of truth is the structured Settings record. A legacy file representation may still be used for import or validation:

```text
docker/workspace/agents/<agentId>/JOBS.md
```

Jobs are defined as structured records with the same core fields that previously appeared in YAML frontmatter. The markdown representation remains useful for import and validation, but Route schedules only from the synchronized structured job records in Settings.

Each job supports these fields:
- `id`
- `name`
- `description`
- `schedule`
- `message`
- `enabled`
- optional `timeZone`
- runtime-managed `creatorUserId` in structured storage

`creatorUserId` is not normally edited by hand in legacy YAML. It is stamped by the structured jobs workflow and by the admin Jobs page so the scheduler knows which user should own the resulting run and delivery path.

If `timeZone` is omitted, OpenParrotAI interprets the cron expression in UTC for backward compatibility. If `timeZone` is set, OpenParrotAI interprets the cron expression in that time zone and automatically follows DST changes.

Example from the shipped `james` agent:

```markdown
---
jobs:
  - id: daily-briefing
    name: Daily Briefing
    description: Sends the daily morning briefing for the user who owns the scheduled job.
    schedule: "0 4 * * *"
    message: "Gib mir ein Morning Briefing"
    enabled: true
  - id: evening-briefing
    name: Evening Briefing
    description: Sends the evening news for the user who owns the scheduled job.
    schedule: "7 18 * * *"
    message: "Gib mir die News"
    enabled: true
  - id: security-news-morning
    name: Security News Morning
    description: Sends current security news via the security-news skill.
    schedule: "0 6 * * *"
    message: "security-news"
    enabled: true
    timeZone: "Europe/Berlin"
  - id: security-news-noon
    name: Security News Noon
    description: Sends current security news via the security-news skill.
    schedule: "0 12 * * *"
    message: "security-news"
    enabled: true
    timeZone: "Europe/Berlin"
  - id: security-news-evening
    name: Security News Evening
    description: Sends current security news via the security-news skill.
    schedule: "0 18 * * *"
    message: "security-news"
    enabled: true
    timeZone: "Europe/Berlin"
---

# Jobs

Scheduled jobs for James are defined in the YAML frontmatter above.
```

Legacy imports may use a file such as `docker/workspace/agents/james/JOBS.md`, but the active runtime source of truth is the corresponding Settings job records.

## Management Interfaces

### HTTP API

`OpenParrot.Connect` exposes these job-specific endpoints backed by Settings:

1. `GET /api/agents/{agentId}/jobs` returns the current structured jobs as JSON.
2. `PUT /api/agents/{agentId}/jobs` upserts the listed jobs for one agent. **This endpoint is upsert-only — omitting a job from the list no longer deletes it.** Use the explicit `DELETE` endpoint below to remove individual jobs.
3. `GET /api/agents/{agentId}/jobs/{jobId}` returns a single structured job.
4. `PUT /api/agents/{agentId}/jobs/{jobId}` upserts a single structured job.
5. `DELETE /api/agents/{agentId}/jobs/{jobId}` deletes a single structured job.
6. `GET /api/jobs` lists the authenticated user's Settings-backed jobs. Administrators use `GET /api/admin/settings/jobs` for cross-user inspection and may filter by `agentId` and `creatorUserId`.

For callers that only need to store or delete a single job, the per-job endpoints (`/api/agents/{agentId}/jobs/{jobId}`) are preferred over the list endpoint so the rest of the agent's jobs are never touched.

Agent runs use Route-only Settings runtime endpoints for job management. Those endpoints scope reads to the run user, force that user as `creatorUserId`, and reject updates or deletes of jobs owned by someone else. A new job can therefore be upserted directly without first reading the full list.

### Tauri Desktop App

The Tauri desktop app exposes a dedicated `Jobs` page for the preferred operational workflow:

- choose the target user and agent explicitly
- create or edit schedules without hand-editing YAML
- persist `creatorUserId` together with the job record
- review jobs filtered by one user so recurring automations can be managed as user-owned work instead of anonymous agent-global timers

## Runtime Semantics

Scheduled jobs are not a separate execution path. Once a due occurrence is detected, Route enqueues a normal run request and the standard agent execution pipeline takes over.

Time zone handling works as follows:
- `schedule` plus `timeZone` is treated as local wall-clock time in that zone
- DST transitions are handled by Cronos based on the configured time zone: nonexistent spring-forward local times shift to the next valid instant, and ambiguous fall-back local times fire once at the first matching instant
- jobs without `timeZone` continue to run in UTC
- scheduler state stores the last scheduled occurrence as UTC; each pass evaluates `(LastScheduledAt, now]`
- if the host clock moves backward before the stored state, the scheduler treats the window as empty to avoid duplicate dispatch

That means scheduled runs:
- use the same resolved agent runtime configuration as interactive runs
- use `creatorUserId` as the effective `UserId` on the queued request
- use the same provider, model, prompt, tool, and skill policy enforcement
- produce the same persisted run and run-step records
- follow the same delivery path for the final response, but currently scoped to the creator user's app delivery target instead of a generic agent-wide channel
- do not reload prior `Schedule`-channel session history before the model turn, even though the scheduled run's own user and assistant messages are still persisted afterward

Important scheduler guards:
- jobs without `creatorUserId` are skipped and logged
- jobs whose creator user has exceeded their monthly usage limit are skipped and logged with a user notification
- legacy imported jobs should therefore be resaved through the Jobs page or the structured jobs API so `creatorUserId` is present
- the scheduler records state for skipped occurrences as well, so the same broken occurrence is not retried in a tight loop

This behavior is intentional. Scheduled jobs are treated as repeatable automations, not as one long background conversation. A due occurrence starts from the configured `message` plus the current runtime configuration, skills, and tools. If you need durable state across scheduled executions, store that state explicitly in files, memory artifacts, or external systems instead of relying on prior scheduled chat history to be rehydrated automatically.

For deployment, persistence, and service wiring details around that scheduler loop, see [runtime-and-deployment.md](../deployment/runtime-and-deployment.md).


## Example

The imported `james` sample currently includes multiple enabled jobs that used to be represented by `docker/workspace/agents/james/JOBS.md`:

- `daily-briefing`
- `evening-briefing`
- `security-news-morning`
- `security-news-noon`
- `security-news-evening`

The imported `hacker` sample additionally shows a delegated training workflow with a daily quiz plus reminder jobs that used to be represented by `docker/workspace/agents/hacker/JOBS.md`:

- `mitre-attck-daily`
- `mitre-attck-reminder-10`
- `mitre-attck-reminder-12`
- `mitre-attck-reminder-14`
- `mitre-attck-reminder-16`
- `mitre-attck-reminder-18`

Use `james` as the baseline for general-purpose assistant scheduling and `hacker` as the baseline for stateful specialist workflows that need an active question or reminder chain.

For a non-technical walkthrough of how a scheduled skill feels from a Telegram user's perspective, see [overview.md](../overview.md).
