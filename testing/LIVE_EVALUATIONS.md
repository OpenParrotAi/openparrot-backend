# Live regression evaluations

Live evaluations exercise versioned skills, tasks, workflows, scheduled jobs,
and agent configurations against real language models. They complement the
deterministic pull-request tests and are report-only in the first version.

## Safety and reproducibility

Every scenario/profile/attempt starts a fresh copy of the secure, API-only Home
deployment using the exact backend image digests in a candidate lock. It has
new databases, certificates, signing keys, and storage. Services run with
`ASPNETCORE_ENVIRONMENT=Production` and expose a temporary localhost TLS port.
Existing ignored Home runtime files are never copied into the test bundle. The
candidate lock never builds or publishes images.

Provider credentials and test-account passwords are named in `suite.json` and
read only from environment variables. They are never copied to reports. The
runner records requested and observed models, token/cost usage, image digests,
and configuration hashes.

The default reference suite expects:

```bash
export OPENPARROT_EVAL_ADMIN_EMAIL=e2e-admin@example.test
export OPENPARROT_EVAL_ADMIN_PASSWORD='E2e-Admin-Password-123!'
export OPENPARROT_EVAL_USER_PASSWORD='use-a-test-only-password'
export OPENPARROT_EVAL_OPENROUTER_API_KEY='...'
```

Fish:

```fish
set -gx OPENPARROT_EVAL_ADMIN_EMAIL e2e-admin@example.test
set -gx OPENPARROT_EVAL_ADMIN_PASSWORD 'E2e-Admin-Password-123!'
set -gx OPENPARROT_EVAL_USER_PASSWORD 'use-a-test-only-password'
set -gx OPENPARROT_EVAL_OPENROUTER_API_KEY '...'
```

The runner writes the admin values into the freshly generated deployment. Use
dedicated provider credentials with a provider-side spending limit.

## Commands

Validate a suite without Docker or provider calls:

```bash
make -C testing eval-validate SUITE=reference
```

Fish:

```fish
make -C testing eval-validate SUITE=reference
```

Run the evaluation runner's offline contract tests:

```bash
make -C testing eval-test
```

Fish:

```fish
make -C testing eval-test
```

Run every scenario and profile:

```bash
make -C testing eval-run \
  SUITE=reference \
  CANDIDATE_LOCK=/absolute/path/to/candidate-images.json
```

Fish:

```fish
make -C testing eval-run \
  SUITE=reference \
  CANDIDATE_LOCK=/absolute/path/to/candidate-images.json
```

Select comma-separated scenarios or profiles and compare to an explicit prior
report:

```bash
make -C testing eval-run \
  SUITE=reference \
  CANDIDATE_LOCK=/absolute/path/to/candidate-images.json \
  PROFILES=all-terra,claude-researcher \
  SCENARIOS=workflow-verification \
  BASELINE=/absolute/path/to/reference-report.json
```

Fish:

```fish
make -C testing eval-run \
  SUITE=reference \
  CANDIDATE_LOCK=/absolute/path/to/candidate-images.json \
  PROFILES=all-terra,claude-researcher \
  SCENARIOS=workflow-verification \
  BASELINE=/absolute/path/to/reference-report.json
```

Compare two existing reports without calling a model:

```bash
make -C testing eval-compare \
  BASELINE=/absolute/path/to/reference-report.json \
  RESULT=/absolute/path/to/new-report.json
```

Fish:

```fish
make -C testing eval-compare \
  BASELINE=/absolute/path/to/reference-report.json \
  RESULT=/absolute/path/to/new-report.json
```

The committed `reference` suite demonstrates all four entry points: a
fact-checked chat skill, a task that must create a checked workspace artifact,
a two-node delegated workflow, and a one-minute scheduler job.

Reports are written below `testing/reports/evaluations/<run-id>/` as
`report.json`, `report.html`, and `junit.xml`. A run with a baseline also writes
`comparison.json`. The command returns success after a completed report even
when scenarios fail because live evaluations do not gate releases yet. Invalid
inputs or a failure before a report can be started return a nonzero status.

## Suite contract

Each directory under `evaluations/` contains `suite.json` plus referenced
Markdown and input files. A suite defines:

- provider connections and their environment-backed credentials;
- base agent definitions and named provider/model profiles;
- users, assignments, memory, vault files, skills, tasks, workflows, and jobs;
- a fixed evaluator model with rubric and reference facts;
- per-suite duration and token or cost limits;
- scenarios, hard rules, optional question answers, attempts, and quorum.

Every workspace readback has a stable `id`; hard rules address it as
`workspace.<id>.<field>`. Seed paths may contain nested directories, which the
provisioner creates through the public folder API before uploading the file.

Provider settings are keyed by provider kind in OpenParrot, so a suite may
define each kind once. Alternative models for that provider belong in its
`models` array and in named profiles. Secondary provider/model values are
cleared when agents are provisioned, preventing silent fallback.

Hard rules support `equals`, `contains`, `notContains`, `regex`, `exists`, and
`countAtLeast` against `output`, `run`, `steps`, `task`, `workflow`, or seeded
workspace readbacks. A positive evaluator decision cannot override a failed
hard rule. Candidate text is wrapped as untrusted JSON data in the judge prompt;
an evaluator tool call or invalid judge JSON is an evaluation error.

Job scenarios enable only their selected job and wait for the real scheduler.
Use a short explicit `testCron` and a timeout that covers the next occurrence.
Production cron expressions should live in product configuration, not in this
test-only field.

Version 1.0 supports built-ins and approved MCP tools. External HTTP dependencies default to suite-owned fixtures. A suite declares any permitted live service in `externalServices.live`, and an individual scenario opts in with `liveExternalServices`; each opt-in is copied to the attempt report as a variable data source.

Budgets are observed thresholds. The runner checks them between attempts and
during polling. A provider call already in flight can overshoot a limit. Prefer
a token budget unless every used model has reviewed pricing in the suite.

## Result meanings

- `passed`: all hard rules and the independent evaluator passed.
- `functional_failure`: the product completed but an assertion or evaluation
  failed, or the agent asked an unexpected question.
- `technical_error`: deployment, API, or provisioning failed.
- `evaluation_error`: the judge response was unusable or attempted a tool call.
- `incomplete`: the duration/budget limit or scenario timeout stopped the run.

All attempts remain in the report. Three passing attempts are an observed
result, not a statistical reliability guarantee. Baseline comparison is marked
`limited` if suite content, rubric, reference facts, or evaluator configuration
changed.
