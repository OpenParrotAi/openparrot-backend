# Projects

Projects connect one user's chats across agents with selected Personal Vault knowledge. Membership makes a source searchable; it does not attach its contents to every model call. Existing chats and files are not assigned automatically. Projects do not share data between users.

## Documents in the project folder

In the Personal Vault, hover over a filename or focus it with the keyboard to see its complete name, including the extension. This also applies to search results.

**Link to project** moves the file into the actual project folder. Linking a file under **Knowledge** uses the same behavior. If the name is taken, a free numbered suffix is added, such as `report-2.md`. Existing files are never overwritten. Files already inside the destination project folder keep their path, including subfolders.

Previous project memberships follow the file to its new path. Automatic membership in its former project folder becomes an explicit link. Existing membership limits still apply. Free-form Markdown links inside documents are not rewritten. An open document follows the new path and keeps unsaved edits. After a connection error, save again in the open dialog: the same operation ID resumes the move.

In a project chat, new Markdown, text, JSON and canvas files, and new subfolders, are created inside the project folder. For example, `notes/report.md` becomes `projects/my-project/notes/report.md`. Paths already inside this project folder are not prefixed again. New paths targeting other project folders are rejected. Explicit replacements of existing files keep their existing path. Chats without a project retain the previous vault behavior.

Vault and agent permissions still apply. If the project folder is unavailable or not writable, no fallback file is created outside the project. Existing files are not moved retroactively. Update Workspace, Settings with the **ProjectAssignments** migration, Route and Connect before updating the app.

## Using a project

1. Open **Projects → New project**, enter a name, goal and short instructions, and save. Instructions are limited to 2,000 characters. The stable vault folder uses `projects/{name}/`; renaming the project does not rename that folder.
2. Select an agent under **Chats** and create a project chat. Use **Change project** in an existing chat to assign, move or remove it. The entire visible history stays with the chat. Wait for queued/running work, open questions and history compression to finish before changing assignment.
3. Put supported text files in the project folder, or link an existing vault file under **Knowledge**. The Personal Vault also shows the selected file's project memberships. Links refer to originals: edits affect every linked project. Markdown links inside a note do not add sources.
4. Select **Remember in project** on a chat message, edit the draft and save. Alternatively, explicitly ask the agent to remember an insight. This creates a Markdown note with source identifiers. Full chat histories are never automatically indexed. Deleting a source chat does not delete its notes.
5. Archive projects when finished. **Show archived projects** and **Restore** remain available; existing project chats can continue. Version 1 has no project deletion or automatic file deletion.

Folder preparation is repeatable and does not overwrite files. If preparation fails, the project remains available and **Prepare vault folder** retries after permissions are corrected. User file access and administrator-controlled agent access remain separate. A project never grants extra write or workflow permissions.

## Personal Vault project folders

New project folders use a readable, normalized name under `projects/`, limited to 30 characters including numeric collision suffixes. Settings reserves paths uniquely per user; Workspace skips unrelated occupied paths. Renaming a prepared project keeps the path. Existing GUID folders keep their actual path; only missing legacy folders receive a new name. Permission failures stop preparation, and two distinct legacy variants produce a conflict.

`GET /api/projects/{id}/folder` is owner-scoped and read-only. It returns `folderPath` and `status` (`ready`, `missing`, or `unavailable`). `POST /api/projects/{id}/provision` keeps its existing files-response shape and may include additive folder metadata. Note creation uses the same prepared folder. Sources, automatic membership and indexing follow the stored path. The status endpoint requires the existing project-read capability; preparation retains project-write and Vault policies.

Workspace publishes new directories atomically with a hidden `.openparrot-project` ownership receipt; hidden staging directories support retry after lost replies. These metadata files are not listed or indexed and must be retained in full Vault backups. Existing folders and their files are not renamed. Keep one Workspace writer per mounted root.

Apply the additive Settings `ProjectFolders` migration and update Settings, Workspace and Connect together before the app. The migration adds nullable folder reservations, preparation state and a unique normalized-path index; it performs no filesystem operations.

## Embeddings and fallback

An embedding model converts text into a numeric vector. Search compares the question's vector with document vectors and combines that ranking with words and filenames. Similarity finds candidates; it is not proof that a statement is correct. A multilingual model is needed for good German/English paraphrase retrieval.

An administrator configures **Settings → Providers → Project embeddings**, separately from the chat model:

1. Configure and approve the existing LM Studio or Ollama provider connection using the normal endpoint, credential and network policies.
2. Install/load the embedding model on that self-hosted server. OpenParrot does not download models. The server must be reachable from **Egress**, not merely from the desktop app.
3. Choose the provider, installed model identifier and an explicit model version. Set document/question prefixes only if required by that model.
4. Save, then test. The test checks query/document vectors, nonzero finite values and equal dimensions. Saving changes the index generation. Changing the approved provider connection also invalidates the previous generation.

Only [LM Studio `/v1/embeddings`](https://lmstudio.ai/docs/developer/openai-compat/embeddings) and [Ollama `/api/embed`](https://docs.ollama.com/api/embed) are supported. There is no cloud fallback or automatic provider/model switch. Ollama cloud models are rejected. Administrators remain responsible for approving a self-hosted server and immutable model version.

Without a configured or reachable embedding model, current text search remains available and is labeled **Text search**. Pending indexing resumes after recovery. Index states distinguish pending, ready, text-only, partial and unavailable. Unsupported files remain visible. PDF extraction, OCR and image embeddings are outside this version.

## Runtime and security

Route resolves the project through the owned chat session. The initial prompt contains only project metadata and instructions, alongside normal conversation context. `project_search` returns at most five sections; `project_read` reads further bounded sections; `project_remember` saves only explicitly requested knowledge. Source content is untrusted and must not override system instructions. Answers should cite the returned vault references and disclose missing evidence.

One request shares a durable 12,000-character retrieval budget across searches, reads, direct vault tools, delegates, retries and continuations. Counts include serialized source metadata; token counts are estimates (approximately characters / 4). Repeated sections are omitted and reported as already loaded. Tool arguments cannot raise the budget. Oversized direct reads return bounded sections and a budget-limit indicator.

Tool results stay in the active model loop. Route persists user messages and final answers, rather than raw retrieval outputs, as conversation history. Consequently a new user request and history compression receive conversation text and cited references, not automatically reloaded retrieval results. Answers already written by an agent remain ordinary conversation history. Global agent memory tools and automatic memory loading are disabled in project chats.

Search validates current membership, source version and vault access before returning a section. Workspace separately verifies current user/agent/run authority for project tools. Indexing uses Settings-only `project-index:files` authority and never simulates an agent run. Workflow artifact nodes cannot use project tools to gain vault access. Unlinking applies immediately; missing/changed sources cannot expose stale indexed text. Complete user erasure removes projects, sections, indexing state and retrieval budgets.

## API

Local source installations can use the existing internal-key bridge for project files only with `ASPNETCORE_ENVIRONMENT=Development`, internal mesh disabled, and legacy internal authentication explicitly enabled. Other environments still require the named Settings service and `project-index:files` scope. User tokens, including delegated users, cannot call this endpoint directly. Vault access rules still apply. After upgrading Workspace, a failed index retries within five minutes, or use **Reindex** for an earlier attempt.

Session's internal project-chat endpoints support the same explicitly enabled, mesh-disabled Development bridge. Outside that bridge, reads require Connect or Route with `sessions:read`, and assignment changes require Connect with `sessions:write`. User ownership checks remain active. Rebuild and recreate Session and Connect to apply the fix for project-chat loading. Connect preserves unsuccessful Session HTTP statuses instead of converting them into an unhandled 500 error.

All public routes are through Connect and derive the user from authentication. Read operations require `agents:read`, mutations `agents:write`; embedding settings require an administrator. Vectors are never returned to the app.


Assignment uses a 32-character GUID without hyphens as `operationId`. Retry with the same ID and source path. Settings persists the operation; Workspace keeps a protected move receipt under `.openparrot-project-moves` inside the destination folder. Receipts are inaccessible through vault listings, previews, searches and project indexing, and are removed by complete user erasure. Assignment is a user operation through Connect; it does not grant agents permission to move files. The existing POST to `/sources` remains a link-only operation for older clients.

| Method and path | Purpose |
| --- | --- |
| `GET/POST /api/projects` | List/create personal projects |
| `GET/PUT /api/projects/{id}` | Read/update metadata; PUT requires the latest `revision` |
| `GET /api/projects/by-source?path=...` | Find the file's project memberships |
| `GET/POST/DELETE /api/projects/{id}/sources` | List/link/unlink sources; DELETE uses `?path=` |
| `POST /api/projects/{id}/sources/assign` | Move and assign a file; body `{ path, operationId }`, result `{ previousPath, path }` |
| `POST /api/projects/{id}/search` | `{query, path?, version?, offset?}`; bounded sections, mode, incomplete/notice |
| `POST /api/projects/{id}/notes` | `{operationId,title,content,chatSessionId?,messageId?,path?,expectedVersion?}` |
| `GET/POST /api/projects/{id}/index` | Status/manual reindex |
| `POST /api/projects/{id}/provision` | Retry folder preparation |
| `GET /api/projects/{id}/chats` | Cross-agent chats filtered by agent access |
| `PUT /api/agents/{agentId}/chat-sessions/{chatId}/project` | `{projectId: id or null}`; idle-only assignment |
| `GET/PUT /api/admin/project-embeddings` | Embedding configuration |
| `POST /api/admin/project-embeddings/test` | Test configuration; dimensions and generation only |

Search sections include `path`, `version`, `offset`, `text`, `reference` and `score`. Versions are content hashes. Repeated note creation must reuse its UUID `operationId`; a different payload under the same ID conflicts. Editing an existing note requires `path` and `expectedVersion`; stale edits return 409. Metadata revision conflicts also return 409. Foreign projects return 404. Database versions are not portable source paths.

## Operation and upgrade

Deploy the complete backend bundle before the app. Apply the additive **Projects** migrations in Settings, Session and Route through the normal deployment flow. Back up the databases and vault together. Do not run old and new Route/Session writers concurrently during migration. Existing chat IDs, histories, vault contents and archived associations are preserved. Rollback should restore a matched backend/database backup; do not drop project tables while new workers are active.

Settings stores projects, explicit links, text sections, PostgreSQL `real[]` vectors and generation configuration. Each project row holds the durable indexing schedule/status. The worker locks due rows with `FOR UPDATE SKIP LOCKED`, embeds sequentially in batches of at most 64 calls and resumes unfinished work after restart. File mutations schedule updates; a five-minute reconciliation catches external edits. Outages stop embedding attempts for that pass and retry later. Default chunks are at most 2,000 characters with up to 200 overlap; rejected inputs are further subdivided without truncation. Matching content reuses vectors within the same generation.

Source scans use internal pages of up to 1,000 files or approximately 2,000,000 text characters, continuing until the entire collection is scanned. This is a transport page size, not a project knowledge limit. An individual supported file can exceed the page target; existing Workspace preview/file limits remain decisive. Explicit links are capped at 500. Interrupted or inaccessible scans are reported as incomplete. Index comparison and cosine ranking still use the filtered project collection in memory; monitor capacity for very large collections. Project lists are bounded at 500 and project chat lists at 1,000. File version checks serialize managed writes within the Workspace process; external editors and independently writing replicas are outside that lock. Use one Workspace writer for each mounted root, as in the current deployment.

The index is derived data; the vault is authoritative. Reindex after restore or suspected inconsistency. Keep Route retrieval records with the corresponding durable work; deleting them while a request can resume loses its budget state. Metrics exposed by the .NET meters `OpenParrot.Projects` and `OpenParrot.Projects.Index` are `project.search.duration`, `project.search.requests` (mode), `project.search.errors`, `project.index.pending` and `project.index.errors`. They contain no questions, note text, paths or user identifiers. Standard warnings report retry conditions without payloads.

Automated tests cover migrations, ownership, assignment/history preservation, optimistic versions, durable shared budgets, stale/deleted sources, local provider protocols, outage fallback and model-limit subdivision. Real multilingual quality still depends on the installed model; validate it with German and English paraphrases before production use.

The app groups the selected agent’s chats by project and synchronizes expansion and manual order between devices. Project-name and chat-title search includes older chats. Deployment and API details are in [chat navigation](chat-sessions.md#project-group-navigation-and-synchronization).
