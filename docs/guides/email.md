# Email

See also:
- [README.md](../../README.md)
- [README.md](../README.md)
- [overview.md](../overview.md)
- [architecture.md](../architecture/architecture.md)
- [operations.md](../operations/operations.md)
- [telegram.md](telegram.md)

## Overview

OpenParrotAI supports email as a first-class channel alongside Telegram and the app surfaces. Unlike Telegram (one bot per agent), email uses an **N:M routing rules model**:

- One or more `EmailAccount`s (shared IMAP/SMTP mailboxes) are defined globally.
- Each account owns an ordered list of **routing rules** that map inbound messages to target agents.
- A single agent can be routed to many accounts; a single account can fan out to many agents.
- Per account, one IMAP polling loop runs, shared by every agent whose rules target that account.

There is also one reserved SMTP-only system account, `system-password-reset`, used by Connect to send Identity password-reset tokens. It is configured from the Settings Email page but is hidden from normal mailbox routing and should not have polling or routing rules.

## Data Model

- **Email account** (`/api/channels/email/accounts/{accountId}`): IMAP + SMTP credentials, `fromAddress`, `enabled` flag. Passwords are encrypted at rest by the Settings service and never returned over the API.
- **Polling state** (`/api/channels/email/accounts/{accountId}/polling`): `folder` (default `INBOX`), `pollingIntervalSeconds` (minimum 30 s, default 300 s), `enabled`, `lastSeenImapUid` watermark. Advanced only by the Connect poller.
- **Routing rule** (`/api/channels/email/accounts/{accountId}/rules`): priority (ascending = higher), optional filters `matchFolder` (exact), `matchFromContains` / `matchToContains` / `matchSubjectContains` (substring, case-insensitive), `targetAgentId`, `enabled` flag. An empty filter means "match any".
- **Agent view** (`/api/agents/{agentId}/channels/email/accounts`): the list of accounts that route to a given agent, with `accountEnabled` and `hasEnabledRule` flags.

These are Connect-owned public routes. The Settings service retains equivalent `/api/settings/*` paths solely as authenticated internal contracts.

## Inbound Flow

1. `EmailPollingService` in `OpenParrot.Connect` iterates every enabled account at its configured interval (effective: `max(30s, pollingIntervalSeconds)`).
2. It connects via IMAP (SSL-on-connect or STARTTLS-when-available), opens the configured folder, and searches for UIDs above the stored `lastSeenImapUid` watermark. If no watermark exists, unseen-only search is used.
3. For each message, `EmailRuleEvaluator.FirstMatch` walks the enabled rules in priority order and returns the first match. Unmatched messages are **dropped** (not queued) but the watermark still advances to the max UID seen per batch.
4. On a match, Connect builds an `AgentRequest` with `Channel=Email`, `UserId` = sender address, `Message` = a compact header+body block, attaches IMAP attachments through `AttachmentFileStore`, and POSTs it to Route with a deterministic idempotency key derived from `(accountId, imapUid, targetAgentId)`.
5. Route schedules the run as for any other channel. The response is returned as a chat message to the agent's session (email channels are currently **chat-only**; there is no automatic reply email back to the sender).

Reconnect duplicate boundary:
- The primary duplicate guard is `lastSeenImapUid` per account.
- If Connect enqueues a UID but restarts before advancing the watermark, Route idempotency prevents a duplicate queue item for the same `(accountId, imapUid, targetAgentId)`.
- `UIDVALIDITY` is not persisted yet. If an IMAP provider recreates a mailbox or resets UID validity, inspect or reset the polling state before trusting the old UID watermark.

## Outbound Flow

An agent produces email only through tools. See [Agent Tools](#agent-tools) below.

1. The agent invokes `email_send` with `to`, `subject`, `bodyText` (and optionally `cc`, `bodyHtml`, `attachmentPaths`, `inReplyToMessageId`, `accountId`).
2. Route validates the arguments, resolves the target `EmailAccount` (see account resolution rules), resolves attachment paths against the workspace, and POSTs the message to Connect (`/api/channels/email/outbound`).
3. Connect queues the delivery; the `EmailDeliveryService` background worker sends it via SMTP using the account's stored credentials. The **From address is always the account's configured `fromAddress`** — agents cannot override it.

`202 Accepted` means Connect accepted the queued delivery, not that SMTP delivery has completed.

## System Password Reset Email

Password reset delivery reuses the same Connect email delivery queue but bypasses agent routing validation.

1. An admin triggers reset from the Tauri app's Users page, or a user requests a token from the login screen.
2. Connect resolves the fixed `system-password-reset` account through Settings runtime data.
3. Connect asks Identity to issue a 10-minute, single-use password reset token.
4. Connect queues an email containing the raw token and expiry to the target user's email address, then returns `202 Accepted`.
5. The user enters the token and a new password in the Tauri desktop app; Identity redeems the token and updates the password.

The raw reset token is never stored in Settings or Session and is returned by Identity only once to Connect for email composition.

## What The Agent Does With A Routed Email

When a rule matches, the runtime hands the email to the target agent as a normal chat turn. The agent's behavior is entirely driven by its system prompt, allowlisted tools, and the email content. Typical patterns:

- **Summarize and notify**: the agent is asked to condense the email into a short summary and post it to Telegram or another chat channel.
- **Extract structured data**: the agent uses built-in or shared skills to extract invoice data, ticket metadata, or calendar events, then stores them via `file_read`/`file_write` or task-board tools.
- **Triage and label**: the agent decides whether the message is actionable, and — if `email_mark` is allowlisted — flags it as read or leaves it unread so a human picks it up later.
- **Reply via email**: when `email_send` is allowlisted (high-risk tool, gated like other write tools), the agent can respond on the same account, quoting `inReplyToMessageId` to preserve threading.
- **Search the mailbox**: `email_fetch` (medium risk, read-only) lets the agent pull older messages from the same account on demand (e.g. "look up the last invoice from this sender").

Agents do **not** receive raw MIME. Connect hands them plain text (falling back to the HTML body when no text alternative exists), with attachments persisted under the agent workspace and referenced as shared file paths in the request.

## Agent Tools

All email tools are built-in and must be explicitly allowlisted per agent.

| Tool         | Risk   | Effect                                                                                                                                                                                                                 |
|--------------|--------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `email_fetch`| medium | Read-only IMAP fetch with filters (`folder`, `unseenOnly`, `limit`, `sinceUid`). Does not modify flags.                                                                                                                |
| `email_send` | high   | Sends email via SMTP. Treated as a mutation: requires confirmation gates. `from` cannot be overridden by the agent.                                                                                                   |
| `email_mark` | medium | Flips `\\Seen` on an IMAP UID. Opens the folder READ/WRITE. Treated as a mutation.                                                                                                                                    |

### Account Resolution

All three tools accept an optional `accountId` argument. Resolution:

- If the agent is routed to **exactly one** enabled account → `accountId` may be omitted; it is auto-resolved.
- If the agent is routed to **more than one** enabled account → `accountId` is required. The error lists the candidate account IDs.
- If the specified `accountId` is not routed to this agent, or the account is disabled, the call is rejected.

## Configuration In The Settings UI

Email accounts and their routing are managed in **Settings → Email accounts**.

The same page has a separate **Password reset sender** card. That card stores only the SMTP settings for the reserved `system-password-reset` account. It does not configure IMAP polling or routing rules, and the account is excluded from the normal Email accounts inventory.

1. **Create an account** by entering a *Name*. The `accountId` is auto-derived from the name (lowercase, non-alphanumeric runs collapsed to `-`). Fill in IMAP host/port/SSL, SMTP host/port/security, usernames, passwords, and the `fromAddress`.
2. Use **Test connection** before saving to validate IMAP login and SMTP authentication without persisting credentials.
3. In the account's edit dialog, the **Routing** panel lets you:
	- toggle polling on/off and pick the folder + interval,
	- add/edit/remove routing rules with a target agent and optional filters,
	- reorder rules with ↑ / ↓ (lower priority number = evaluated first).
4. On each agent's detail page, the **Routed email accounts** card shows the accounts that currently target that agent (read-only summary).

## Migration From The 1:1 Binding Model

Earlier OpenParrotAI versions used a 1:1 `AgentChannelBinding` (kind `Email`) plus an `AgentEmailBindingExtras` row per agent. On Settings startup:

- `MigrateLegacyEmailBindingsAsync` creates one catch-all rule (priority 100, no filters) per bound `(account, agent)` pair under the previously bound account.
- Polling state is moved from the per-agent extras row to the shared per-account `EmailAccountPollingStates` row (the max `LastSeenImapUid` wins, to avoid re-delivering already processed mail).
- The legacy binding rows and extras are then deleted.

The migration is idempotent and is skipped when the legacy tables do not exist (fresh installs).

## Security Notes

- Passwords are stored encrypted (data-protection-backed `SettingsSecretProtector`).
- The password reset sender's SMTP password uses the same encrypted storage as other email passwords.
- Narrow email runtime capabilities gate the internal Connect endpoints. Cross-service callers present a delegated token bound to their named mTLS identity; Connect's in-process polling service does not turn an end-user credential into runtime authority.
- MailKit/MimeKit are pinned at 4.16.0 or later for `GHSA-9j88-vvj5-vhgr` (STARTTLS response injection). See [Security overview](../security/backend-security.md).
- Outgoing mail cannot spoof the `from` address; agents only control subject/body/recipients.

## Troubleshooting

See the "Email inbound/outbound does not work" section in [operations.md](../operations/operations.md) for a step-by-step diagnosis checklist.
