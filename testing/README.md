# OpenParrot end-to-end testing

For macOS and Windows workstations, run these Docker-based tests on the Linux
VM described in the [remote development guide](../docker/remote-development.md),
outside the optional editor Dev Container. Stop the normal source stack before
starting an end-to-end run because both Compose projects use fixed container
names.

This folder contains the Docker Compose based end-to-end test system for
OpenParrot. The tests exercise built service containers through the same HTTP
boundaries as the clients and, separately, through the internal service
network.

The public runner can directly reach only Traefik and the deterministic
provider's test-only control API; Connect is reachable through Traefik. Direct
Route, Settings, Session, and Identity calls are reserved for explicitly
internal contract tests.

The initial implementation provides:

- isolated, disposable Compose data and workspace volumes;
- public and internal Hurl runners;
- declarative JSON run and case metadata;
- public health, bearer authentication, and user CRUD journeys;
- a deterministic OpenAI-compatible provider fixture and skill journey;
- durable human-in-the-loop answer, dismiss, and cancel journeys;
- an OpenAPI inventory and coverage-policy checker;
- a safe, read-only Schemathesis profile for the deployed services;
- JUnit, JSON, HTML, HAR, and Compose-log artifacts under `reports/`.

Local model evaluation commands and budget limits are described in [LIVE_EVALUATIONS.md](LIVE_EVALUATIONS.md).

## Prerequisites

- Docker with Compose v2 or newer
- Python 3.11 or newer on the host
- Enough resources to build and run the OpenParrot service images

Hurl and Schemathesis run from pinned or stable container images; they do not
need to be installed on the host.

## Local checks and known E2E limitation

Offline checks require no registry or publisher access:

```bash
python3 -m unittest discover -s scripts/publication/tests -v
make -C testing eval-test
make -C testing eval-validate SUITE=reference
```

Fish:

```fish
python3 -m unittest discover -s scripts/publication/tests -v
make -C testing eval-test
make -C testing eval-validate SUITE=reference
```

**Known limitation of this source tree:** The Compose E2E commands below currently require a test-configuration correction. `doctor` requires `OPENPARROT_DOCKER_SOCKET_GID` and `OPENPARROT_SETTINGS_WRAPPING_CERTIFICATE_PASSWORD`; even with these values set, the E2E overlay contains a website service without an image or build context. Private repository access does not resolve this. The independent local checks above remain available. Never use production credentials in test stacks.

## Quick start

From the repository root:

```bash
make -C testing doctor
make -C testing list RUN=smoke
make -C testing run RUN=smoke
```

Fish:

```fish
make -C testing doctor
make -C testing list RUN=smoke
make -C testing run RUN=smoke
```

Run the deterministic skill contract:

```bash
make -C testing run RUN=skills
```

Fish:

```fish
make -C testing run RUN=skills
```

Run the durable human-in-the-loop contracts:

```bash
make -C testing run RUN=human-in-loop
```

Fish:

```fish
make -C testing run RUN=human-in-loop
```

Run the safe generated OpenAPI checks:

```bash
make -C testing schema-readonly
```

Fish:

```fish
make -C testing schema-readonly
```

Run the purpose-scoped outbound security acceptance fixture:

```bash
make -C testing security-egress
```

Fish:

```fish
make -C testing security-egress
```

This standalone stack uses ephemeral TLS, controlled DNS, request counters,
private/special targets, redirects, rebinding, slow/oversized responses, and
internal-only Route/Settings network probes. See
[security-egress/README.md](security-egress/README.md) for its topology and
assertions. Validate only its rendered Compose configuration with
`make -C testing security-egress-config`.

Run the current pull-request profile:

```bash
make -C testing run RUN=pull-request
```

Fish:

```fish
make -C testing run RUN=pull-request
```

Validate the example live-evaluation suite without making provider calls:

```bash
make -C testing eval-validate SUITE=reference
```

Fish:

```fish
make -C testing eval-validate SUITE=reference
```

Every `run` command starts a fresh Compose project, waits for health checks,
executes the selected cases, captures reports and logs, and removes containers
and volumes. Set `KEEP_STACK=1` to retain a failed stack for investigation:

```bash
KEEP_STACK=1 make -C testing run RUN=skills
```

Fish:

```fish
env KEEP_STACK=1 make -C testing run RUN=skills
```

For an interactive stack:

```bash
make -C testing up
make -C testing execute RUN=smoke
make -C testing logs
make -C testing down
```

Fish:

```fish
make -C testing up
make -C testing execute RUN=smoke
make -C testing logs
make -C testing down
```

The interactive ingress defaults to <http://localhost:18080/>.

## Safety

The committed credentials in `config/e2e.env` and `config/e2e.secrets` are
deliberately insecure test-only values. They must never be reused outside the
disposable local E2E environment.

The E2E override replaces the base Compose `/data` and `/workspace` bind mounts
with project-scoped named volumes. It does not read or modify `docker/data` or
`docker/workspace`.
