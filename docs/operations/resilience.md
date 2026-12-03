# Single-host resilience

This contract targets a public multi-user installation on one host. High availability and durable SSE replay are outside this release.

## Route claims and interrupted work

The additive `DurableRouteClaims` PostgreSQL migration retains each submission in `RouteQueueItems` until acknowledgement. Claiming with `FOR UPDATE SKIP LOCKED` records a process generation and timestamp; the run ID is persisted before Session creates the run. Claimed submissions remain attachment references and protect chat activity. Workers select only unclaimed rows.

Stop the previous Route process before updating. Do not run two generations concurrently: recovery deliberately treats older generations as interrupted. On startup and every two seconds, recovery reconciles an old claim with persisted Session state. Completed and suspended runs keep their outcome. An interrupted run becomes visibly failed and moves to the dead-letter list for manual review. Recovery reconciles correlated tasks and workflow/delegation state and removes activity/compression markers only after successful reconciliation. If Session is unavailable, the claim and activity remain; recovery retries the reconciliation, never the original execution. `/readyz` returns 503 while old claims remain.

A full run may retry a classified transient provider failure only before tools or response persistence introduce uncertain effects. Tools, workflow launch, interrupted processing and errors after a persisted outcome never trigger automatic full-run replay. Review the actual external effects, run steps and task status before using the existing manual dead-letter replay command. A retry is a new execution, not rollback.

The obsolete internal `GET /api/route/{agentId}/next` is retired: authenticated requests return 409 with `route_dequeue_retired`, including an empty queue, without claiming or acknowledging anything. Authentication and scopes remain required. Only RouteWorker consumes the queue through durable PostgreSQL claims. The existing enqueue Location is retained for compatibility and is not a status-query contract. Public Connect success responses remain unchanged.

If a worker has finished but PostgreSQL rejects acknowledgement or release, Route retains its claim ID locally, pauses new admission and retries reconciliation when dependencies recover. Live worker claims are never selected through this path. The local set is bounded by already active workers; a restart still recovers the persisted generation.

## Best-effort channel delivery

Telegram and email each accept at most 256 queued deliveries and 16 MiB of serialized payload by default. Configure `OpenParrot:Connect:Delivery:QueueCapacity` (1–4096) and `MaximumQueuedBytes` (1024–67108864). Limits apply independently to each channel and exclude the one item being sent by its worker.

202 means accepted into volatile memory. A saturated queue returns HTTP 503, problem code `delivery_queue_full`, and `Retry-After: 5` before admission. Accepted items are not evicted. There is no durable delivery outbox or automatic resend; restart loses queued items, and an interrupted send can have an unknown outcome. Do not blindly repeat a run to resend a notification.

Meters `OpenParrot.Connect.Delivery` and `OpenParrot.Connect.Delivery.Outcomes` expose `openparrot.delivery.queue_depth`, `queue_bytes`, `oldest_age_seconds`, `accepted`, `rejected`, `sent`, and `failed` with a bounded channel tag. A failure in delivery auditing does not request a resend.

## Budgets, overload and health

Internal HTTP calls have an explicit 100-second deadline, configurable by `OpenParrot:InternalHttpTimeoutSeconds` (1–3600). Identity token acquisition has its own 10-second deadline (`InternalAuthenticationTimeoutSeconds`, 1–60). The Route–Egress provider hop permits the existing provider budget of up to one hour plus one minute of mesh overhead (3660 seconds). Provider-specific Egress deadlines remain unchanged. Cleanup is limited to ten seconds; Route drains for the existing configured shutdown interval and waits at most ten more seconds after cancellation. A durable claim handles incomplete cleanup after restart.

Connect rate-limit partition state has at most 10000 entries by default (`OpenParrot:Connect:IngressRateLimits:MaximumPartitions`, 1–100000). Keys use full SHA-256 digests. Only entries idle for both rate windows are reclaimed; saturation rejects new partitions instead of resetting active limits. These limits remain local to one process.

`/healthz` checks process liveness. `/readyz` separately checks Route database access and claim reconciliation, or Connect's core internal dependencies, with a three-second budget. Probes report status only. In the secure mesh, readiness still requires the existing client-certificate boundary. These checks do not prove provider availability or disaster recovery.

## SSE reconnect

The run stream is a volatile single-host notification channel. It registers before reading the authorized Session snapshot, emits current state immediately, then checks persisted state every two seconds. A completed, failed or suspended snapshot closes the connection even if its terminal event was missed. Retrieve messages and paginated steps from Session after reconnect. `Last-Event-ID` is not a durable replay cursor; missed intermediate events can remain missed.

## Operational acceptance

Keep redacted evidence for Linux tests, actual image digests, claim/kill tests, queue saturation, dependency outages, credential rotation, runner destruction and an isolated restore. An implementation or ADR alone does not close a security finding. See the [Security overview](../security/backend-security.md), and [backup runbook](backup-and-restore.md).

The published service image uses `exec dotnet` so Docker signals reach .NET directly. The backup helper consumes the complete Compose service inventory before matching; a rendering failure aborts backup instead of skipping writers.

VS Code debug profiles read legacy development signing/client keys from `OPENPARROT_DEV_SIGNING_KEY` and `OPENPARROT_DEV_CLIENT_API_KEY`. Literal credentials were removed from the tracked launch configuration. Never reuse former debug keys for a deployed service; production uses the configured RSA signing-key lifecycle.

Backup verification drains each complete database stream after reading its table of contents; otherwise `pg_restore -l` can cause a false failure and leave a Restic lock. PostgreSQL timestamps returned by provisioning and token/session reset use stored microsecond precision. Workflow publication excludes indexed links and mount boundaries while retaining descriptor-based reads. Email delivery continues after an individual dependency timeout and records a failed delivery without resending it.

Settings wrapping rotation accepts the legacy RSA transport produced by the .NET certificate XML encryptor only in the offline, signed-backup maintenance path and replaces it with OAEP. The old certificate cannot decrypt the replacement. Historical plaintext Data Protection repositories must be removed after backup/re-key verification; generated `.aspnet` repositories are excluded from source control.

JWT maintenance requires OpenSSL and `xxd`; a missing decoder, invalid/undersized modulus, or empty public-key encoding aborts before replacing JWKS. The deployment retains the configured token-lifetime overlap before retiring an old signing key.

JWT activation and rebuild preserve the provisioned private-directory and active-key permissions. Traefik configuration rendering uses an atomic replacement and skips identical content, preventing transient empty configurations and default certificates during validation. A failed correlated-task HTTP update retains the Route claim for reconciliation without replay. The [native Linux test image](../../testing/linux-suite/README.md) includes all deployment prerequisites.

The Home CA signer is generated under `certs/offline/home-ingress`, outside the mounted public-ingress directory. Repeated `init` relocates legacy signing material without rotating the trusted CA or leaf; mismatching offline material fails closed. Legacy pre-claim runs without a retained queue row require manual inspection before migration; their lost submissions cannot be reconstructed by the new claim reconciler.

New Home CAs include critical basic constraints and signing key usage; server leaves have explicit serverAuth and signature usage. Generation verifies chain and hostname with OpenSSL strict X.509 mode. Existing certificates remain intact: older CAs without signing key usage can fail stricter clients and need coordinated, explicit replacement plus trust-store updates.

Denied Settings access during public message admission returns a static 403 before any Route enqueue. The response does not reflect the upstream exception or secret values. Successful assigned-user admission remains unchanged.

PlanScheduler stop and asynchronous disposal share ownership of cancellation resources; repeated or concurrent cleanup is safe. Its loop and cancellation callbacks have a ten-second shutdown budget. Native AMD64 testing exposed and reproduces the previous disposed-source race.

Do not roll back to a worker predating durable claims while retained claims exist: that worker cannot distinguish interrupted work from unclaimed submissions. Reconcile the retained work first, or restore a matching quiescent recovery set. The candidate preflight records queue/activity counts before migration.

Connect bounds opening upstream SSE headers by `OpenParrot:InternalHttpTimeoutSeconds` (default 100, 1–3600 seconds), independently of the ongoing stream. A run-ID opening timeout returns 504 before streaming; correlation streams already started with 200 emit `run.failed` and close. Correlation lookup has a separate total 30-second cancellation budget, including hung Session requests. Reconnect reads persisted state; `Last-Event-ID` provides no replay.
