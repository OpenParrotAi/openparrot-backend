# OpenParrot 0.9.0 P2 Policy Configuration

OpenParrot 0.9.0 requires PostgreSQL 18. An internal 2.1.0 installation on PostgreSQL 18 can update in place. Internal OpenParrot 2.0 databases and 2.0 backup dumps cannot be mounted, upgraded, or imported.

## Loading and precedence

Set `OPENPARROT_POLICY_CONFIG_PATH` to an absolute or deployment-mounted read-only JSON file. The service loads that file once during startup, then reapplies standard .NET environment configuration. An environment key such as `OPENPARROT__Limits__Http__AuthBodyBytes` therefore overrides `OpenParrot:Limits:Http:AuthBodyBytes` in JSON.

Policy does not hot reload and no Settings API can mutate it. Apply changes with a controlled restart. Every P2 option is parsed and cross-validated before listeners or background workers start. Secure/release Compose requires the policy mount and resource-control variables; missing, malformed, overflowing, or inconsistent values fail startup. Development and test values live only in checked-in development/test configuration and the example file.

The Statistics UI supports 365-day and 730-day ranges. Deploy Session migration **RetainedStatistics**, then set effective `OpenParrot:Session:QueryLimits:MaximumStatisticsRangeDays=730` and `OpenParrot:Retention:Session:UsageDays=730` before updating the app. `init` preserves existing policy files rather than replacing operator-managed values; environment variables override them. Query ranges accept 1–730 days, usage/archive retention 1–3650 days. Chat messages never expire automatically; `TerminalContentDays` applies only to technical execution data. See [retention and rollout](../operations/operations.md#chat-and-statistics-retention).

The canonical value template is [`openparrot-policy.example.json`](../../deployments/common/operations/openparrot-policy.example.json). It covers:

- `OpenParrot:Identity:AccessTokenSecurity`, `RefreshToken`, `AuthRateLimits`, `Erasure`, and `PersonalVaultProvisioning`;
- `OpenParrot:Session:QueryLimits` and `UsageValidation`;
- `OpenParrot:Retention:Session` and `OpenParrot:Audit:Outbox`;
- `OpenParrot:Limits:Http`, `Attachments`, `Storage`, `Tools`, and `Egress`;
- `OpenParrot:Backup` process and staging budgets.

Use `OpenParrot:Session:UsageValidation:MaximumEstimatedCost` for the maximum accepted estimated usage cost (default `10000`, permitted range `0.01`–`1000000`). `MaximumEstimatedCostUsd` remains a compatibility alias when the canonical key is absent from the effective configuration. If both keys exist, `MaximumEstimatedCost` takes precedence, including values from service defaults. An invalid canonical value fails validation rather than falling back to the alias. New policy files and environment overrides should use the canonical name.

`OpenParrot:Identity:PersonalVaultProvisioning` controls the durable new-user vault worker. The shipped policy polls every 5 seconds, starts retries at 5 seconds, caps exponential backoff at 300 seconds, gives downstream requests 30 seconds, leases claimed jobs for 60 seconds, and processes at most 25 jobs per batch. Provisioning itself cannot be disabled and has no maximum-attempt setting; invalid or inconsistent values fail startup with the rest of the policy.

Container memory, CPU, PID, tmpfs, concurrency, writable-capacity, and bounded log-retention controls remain deployment variables with the `OPENPARROT_*` prefix. Secure stacks require `OPENPARROT_LOG_MAX_SIZE` and `OPENPARROT_LOG_MAX_FILES` and apply them to every container. TLS versions, AEAD suites, curves, request middleware, timeouts, and trusted proxy CIDRs are read-only Traefik configuration. Secure configurations reject wildcard proxy trust.

At startup each service logs a SHA-256 fingerprint and a non-secret effective-policy summary. Preserve those records with deployment evidence so operators can prove the active policy. Secrets, credentials, connection strings, paths, and topology are excluded from this summary.

## Fixed semantics

Configuration cannot disable immediate token revocation, fail-closed Identity introspection, active-record retention, erasure, audit rollback, error redaction, PostgreSQL 18 enforcement, non-root containers, read-only roots, capability dropping, or `no-new-privileges`. Numeric settings tune bounded operation within validated safety ceilings; they do not turn those security rules off.

See [single-host resilience](../operations/resilience.md) for channel queue limits, internal/authentication deadlines, bounded rate-limit partitions and readiness probes.
