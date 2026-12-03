# Backend architecture

[![Backend overview](backend-overview.en.svg)](backend-overview.en.html)

[Interactive overview](backend-overview.en.html) · [Diagram source](backend-overview.en.json)

OpenParrotAI runs as a set of .NET services with PostgreSQL persistence. Desktop and mobile apps communicate with Connect through the HTTPS reverse proxy. Deploy the complete, compatible backend bundle before updating clients.

| Component | Responsibility |
| --- | --- |
| Traefik / Connect | HTTPS ingress, authentication gateway, user APIs and channel delivery |
| Identity | Accounts, authentication and sessions |
| Settings | Configuration, permissions and protected credentials |
| Route | Scheduling, queued work and agent orchestration |
| Session | Chats, runs, usage and audit records |
| Workspace | Managed files and workspace access |
| Egress | Policy-controlled access to providers, web services and approved MCP servers |
| PostgreSQL | Durable service state |

Connect is the only external backend API entrypoint. An optional Website serves static pages through Traefik. Internal services use HTTPS with mutual TLS and scoped authorization; they and PostgreSQL must not be exposed directly. Route and Settings have no unrestricted Internet access.

Chats, tasks, jobs and workflows execute on the backend. Losing an app connection does not cancel a run. Interrupted work and uncertain delivery outcomes require inspection before retrying; the system cannot promise exactly-once external effects.

Only built-in tools and approved MCP integrations are active. Native external tool execution is disabled. Prompt text cannot grant permissions. File access and agent access remain constrained by the authenticated user and configured policies.

Use [deployment instructions](../../deployments/README.md), [configuration](../configuration/README.md), [operations](../operations/README.md), [API snapshots](../openapi/README.md) and the [security overview](../security/backend-security.md).
