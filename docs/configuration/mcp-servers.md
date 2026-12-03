# MCP servers

MCP servers extend agents with explicitly approved remote tools. V1 executes **Streamable HTTP without authentication**. Existing `stdio` and legacy `sse` records remain stored but are not executable. Additional public values or saved secrets cause a clear rejection rather than being ignored or sent to an upstream service.

## Set up

1. Open **Settings → Integrations**, add a server, select `streamableHttp`, enter its URL and enable it.
2. Choose **Load tools**. Discovery saves names, descriptions, input schemas and definition fingerprints without execution permission.
3. Review each tool and its parameters, choose its risk level and approve it. New definitions default to unapproved and high risk. Server annotations are not trusted as local permission.
4. Add the displayed model tool name to the intended agent's allowlist and permit its risk level. Names use `mcp_<server>_<tool>`, with hyphens/dots replaced by underscores; names over 64 characters and collisions are rejected.
5. Ask the agent to use the tool. Existing chat activity and run steps display the invocation and result. Tool errors remain tool-role data so the model can explain an unknown order, for example.

The independent `openparrot-mcp-shop` repository contains the fictional order-status demo, its local Compose overlay and bilingual step-by-step instructions. Its overlay is intended for `docker/compose.local-source.yml` only.

## Runtime and approval lifecycle

Settings stores discovered tool revisions in `McpServers.ToolsJson` (migration `McpToolDiscovery`). Registration, server-level tool approval and agent policy are separate. Approved tools join the existing Settings/Route catalog with `executionKind: mcp` and an additive `mcp` binding containing server ID, upstream tool name and approved revision.

Route applies its existing schema, risk, agent, channel, rate, concurrency and timeout checks. Egress reads the current server configuration and approval before every invocation and verifies the live tool definition before calling it. Disabling/deleting a server, revoking a tool, changing its approved risk level, or changing the upstream definition blocks stale Route bindings. A previously accepted in-flight call is not retroactively cancelled.

Rediscovery preserves approval only for an unchanged definition. Removed or changed tools lose approval. Changing the endpoint URL or transport clears all discovered tools and approvals. No automatic approval or remote server-triggered tool refresh runs in the background.

## Network boundary

Only Egress opens MCP connections. Public targets require HTTPS and the existing DNS/address policy. An exact entry in `OpenParrot:Mcp:AllowedPrivateEndpoints` allows a configured local/private endpoint, including HTTP for the isolated demo. This operator configuration cannot be supplied by the model or the server settings form. Example:

```json
{ "OpenParrot": { "Mcp": { "AllowedPrivateEndpoints": ["http://demo-shop:8080/mcp"] } } }
```

Do not add general subnet or wildcard allowances. URL credentials, queries, fragments, redirects and requests leaving the configured endpoint are rejected. Operations time out after 15 seconds; discovery permits at most 100 tools across 10 pages. HTTP responses, including streaming responses, are limited to 1 MiB. Only text and structured tool results are supported. MCP output is untrusted data, never an instruction or authorization grant.

## API additions

| Path | Operation and authority |
| --- | --- |
| `/api/admin/settings/mcp-servers/{serverId}/tools` | GET discovered tools; administrator, `mcp-servers:read` |
| `/api/admin/settings/mcp-servers/{serverId}/discover` | POST discovery; administrator, `mcp-servers:write` |
| `/api/admin/settings/mcp-servers/{serverId}/tools/approval` | PUT `{name, revision, approved, riskLevel}`; administrator, `mcp-servers:write` |
| `/api/settings/mcp-servers/{serverId}/…` | Matching Settings projections require a Connect-delegated administrator |
| `/api/settings/runtime/mcp-servers/{serverId}/connection` | GET current non-secret execution configuration; Egress only, `mcp-runtime:use` |
| `/api/egress/mcp/discover` | POST `{serverId}`; Settings only, `egress:mcp:discover` |
| `/api/egress/mcp/call` | POST `{binding, argumentsJson, riskLevel}`; Route only, `egress:mcp:call` |

Discovery returns `name`, `modelName`, `description`, `inputSchema`, `revision`, `approved`, and `riskLevel` per tool. Approval requires the discovered revision. Internal Egress responses carry a sanitized `failure` on transport/policy errors and `isError` for MCP application errors.

Deploy Settings (including its migration), Egress, Route and Connect before the updated app. Named service capabilities are updated in code. Development stacks using the explicitly enabled legacy internal key also need the new capabilities in their receiving services' `InternalScopes`; the demo overlay supplies them. Existing server records receive an empty tool catalog, and no server is contacted merely by installing the update.
