# OpenParrotAI Overview

## What Is OpenParrotAI?

OpenParrotAI is a digital assistant platform that can be used through channels such as Telegram and email.

For non-technical readers, it helps to think of it like this:
- Connect is the reception desk. Messages arrive there.
- Route is the work area. That is where the assistant thinks, uses tools, and carries out tasks.
- Session is the memory. That is where chat history, answers, work logs, usage records, usage limits, and important events are stored.

Because of that, OpenParrotAI can do more than just answer questions. It can also:
- keep track of earlier conversation per user and channel
- read and write a user-specific Markdown knowledge base through dedicated vault tools when that user's selected runtime personal vault is available
- manage OpenParrotAI-owned user workspaces for signed-in users who need app-managed Markdown files separate from external vault mounts
- manage workspace files and download their originals from the app
- use tools such as web fetches or file access
- use approved MCP tools through Egress
- discover MCP tools, approve selected revisions and assign them to agents while Route and Egress enforce current policy
- use its own skills
- save and run reusable workflow templates that coordinate multiple delegated agents in a directed graph, with Route-owned artifacts for handoff between workflow nodes
- run recurring tasks at fixed times
- warn when an app chat history grows large enough to affect prompt size
- enforce per-user monthly agent usage limits when an administrator sets token or estimated-USD caps
- restart sessions deliberately when needed
- protect admin access and send temporary password-reset tokens when requested

If you want the detailed runtime and deployment rules for that note space, see [personal-vault.md](configuration/personal-vault.md).

## What Does That Mean In Daily Use?

OpenParrotAI is not just one chatbot. It is a platform for multiple assistants.

An agent such as `james` can, for example:
- answer questions on Telegram
- receive emails through shared inboxes, triage them, summarize them, or reply to them (see [email.md](guides/email.md))
- maintain personal notes, inbox captures, and linked Markdown documents inside the current user's selected runtime personal vault
- create and edit files in that user's OpenParrotAI-managed workspace from the Tauri app
- move files between workspace folders and download original files
- fetch information from the web
- save repeatable workflows as a skill
- run a saved workflow template when several specialist agents need to work in a fixed order
- remember what happened recently in a conversation
- send a message automatically every day without a person having to trigger it manually

If an administrator has configured a per-user usage limit and that user exceeds it, new agent work is paused until the next monthly reset or an admin manual reset. The app shows that state in the profile area and blocks chat, task, job, and workflow starts while the limit is exceeded.

That personal vault is not a shared workspace folder. It is the runtime role of one user-owned managed workspace and only becomes available when a run executes in that user's context.

## A Simple Mental Picture

Think of OpenParrotAI as a small digital back office:
- You send a message in Telegram.
- OpenParrotAI receives it.
- The right assistant works on the task.
- If needed, it uses tools.
- The result is stored and sent back to you.

If you continue the conversation later, the assistant can pick up the same context. If you want to start over with `/new`, that exact session is cleared and the next exchange begins fresh with the current rules, skills, and tools.

## Concrete Example: From Telegram To A Stock Skill

Imagine you want to receive the latest stock prices for Apple, Microsoft, and Facebook automatically every day at 12:00. In practice, Facebook would usually be referred to as Meta today, but for this simple example we will keep the familiar name.

### Step 1: You Talk To James In Telegram

You might write something like this:

"Create a skill that delivers the latest stock prices for Apple, Microsoft, and Facebook every day. The answer should be short and easy to read."

James can turn that into its own skill. A skill is simply a reusable instruction set. It describes what should be done, which sources make sense, and what the result should look like.

### Step 2: James Creates The Skill

The skill could effectively define the following:
- use a reliable online source for market data
- fetch the current prices for Apple, Microsoft, and Facebook or Meta
- answer in a compact format with name, price, daily change, and timestamp
- format the answer so it is easy to read in Telegram

The important point is this: the skill is not the daily message itself. It is the template James will follow later.

### Step 3: James Gets A Daily Schedule

After that, you still need a schedule. You could tell James something like:

"Run this skill every day at 12:00."

OpenParrotAI stores that as a scheduled job. That job triggers a new task every day at the selected time.

### Step 4: What Happens Every Day After That

Every day at 12:00, the following happens in the background:
1. The schedule detects that the job is due.
2. OpenParrotAI starts a new task for James.
3. James uses the saved skill.
4. James fetches the necessary web data.
5. The answer is assembled and sent to your Telegram.
6. The run is logged so it can be reviewed later.

If James has exceeded the user's configured usage limit, the scheduled occurrence is skipped with a notification instead of quietly spending more tokens.

### Step 5: What The Telegram Message Could Look Like

For example:

"Market update 12:00
Apple: 214.30 USD (+0.8%)
Microsoft: 431.90 USD (+0.5%)
Facebook/Meta: 518.10 USD (-0.2%)
As of: 12:00 Europe/Berlin"

The text is short, practical, and does not need a technical explanation for the recipient.

## What Is The Difference Between A Skill, A Job, And A Session?

- A skill describes how a task should be solved.
- A job determines when a task should be started automatically.
- A session is the current conversation context with a user in a channel such as Telegram or the Tauri app.

This matters because these three things are often confused:
- You can build one skill once and use it many times.
- You can run the same skill manually or through a scheduled job.
- You can restart a session with `/new` without deleting the skill or the job.

## What Can James Already Tell You About A Session?

James can already retrieve technical runtime information for the current session, for example:
- which provider was used
- which model produced the answer
- how many input and output tokens were last observed
- how large the known context window is

For app chats, OpenParrotAI also records prompt-size metrics after model turns. If the configured chat-history warning threshold is crossed, the app shows a warning so the user can decide whether to continue or start a fresh session.

That is not always important for non-technical users, but it is very useful during operation. It shows that OpenParrotAI does not just generate answers. It can also make it understandable how an answer was produced.

## MCP Integration Security

Integrations use approved MCP servers. Discovery grants no execution rights. Administrators approve specific definitions and assign them to agents; Egress rechecks the current approval and live definition before each invocation. MCP results remain untrusted data. See [MCP servers](configuration/mcp-servers.md).

## In Short

OpenParrotAI is a platform for practical assistants that can be used in everyday work.

In the simplest picture:
- Telegram is the chat channel.
- James is the assistant.
- Users can be limited to exactly the agents assigned to them.
- Users can also have monthly agent usage limits, separate from provider budget dashboards.
- The admin console is restricted to enabled administrators, and at least one enabled administrator must remain.
- Skills are reusable instructions.
- Some skills are always available when visible; other skills require explicit per-agent approval.
- Jobs are automatic schedules that can belong to one specific user.
- Workflows pass large node outputs through artifacts instead of stuffing every intermediate result into chat history.
- OpenParrotAI runs everything reliably in the background and keeps track of the history.

That turns an ordinary chatbot into an assistant that understands tasks, executes them in a structured way, and can also work independently on a schedule when needed.
