# The `openparrot` deployment tool

Version 1.0 uses the ordinary Docker daemon only. Update the full deployment bundle before updating images. Egress remains required for MCP and built-in network tools.

`openparrot` is the operator-facing command for an OpenParrot deployment bundle.
It selects one supported scenario, validates its configuration and invokes Docker
Compose and the bundled maintenance helpers with the correct files. Use the copy
shipped in the release bundle; do not copy the script into another release.

This guide is for initial installation, normal operation, updates, backups and
occasional security maintenance. The specialized [guided update](guided-updates.md),
[backup and restore](backup-and-restore.md), and [internal PKI](internal-pki.md)
guides remain authoritative for their recovery details.

## Command model

Run commands from the extracted deployment directory:

```bash
./openparrot <scenario> <command> [arguments]
```

Fish:

```fish
bash -c './openparrot <scenario> <command> [arguments]'
```

Replace `<scenario>` with exactly one of these values and keep using that value
for the lifetime of the installation.

| Scenario | Intended use | Ingress |
|---|---|---|
| `local-images` | One-machine installation and local validation | Loopback HTTP |
| `home` | Recommended home or private-LAN installation | HTTPS with a local certificate |
| `cloud-cloudflare` | Public cloud host using Cloudflare DNS validation | Public HTTPS |
| `cloud-namecheap` | Public cloud host using Namecheap DNS validation | Public HTTPS |

The examples use `home`. Substitute the scenario that owns your `.env` and data.
Commands return a non-zero status when a prerequisite or operation fails. Stop
at the first error; do not continue a multi-step procedure by hand.

Use the deployment operator account for normal commands. It must own the
deployment files and be allowed to use Docker. Use `sudo` only where the guide
shows it, primarily for `provision-permissions`. Keep `<scenario>/.env` and
`<scenario>/openparrot-backup.env` owned by that operator with mode `0600`.
Never paste their values into logs or support requests.

## Command reference

| Command | Syntax | Purpose and important conditions |
|---|---|---|
| Initialize | `init` | Creates missing directories, `.env`, secrets, JWT material, certificates, policies and rendered Traefik configuration. Existing `.env` and policy files are preserved. |
| Set permissions | `provision-permissions` | Applies all required runtime owners and modes, and synchronizes the detected Docker socket GID in `.env`. Run with `sudo`, then return to the operator account. |
| Validate | `validate` | Checks required values, image digests, file permissions, certificates, the rendered Compose configuration without starting the stack. |
| Guided update | `update [options]` | Updates the CLI, helper scripts, Compose files and backend images. Merges defaults into `.env` and `openparrot-policy.json`. Common options are `--check`, `--details`, `--yes`, `--catalog`, `--catalog-file` and `--fresh-install`. |
| Authority migration | `migrate-authorities` | One-time release migration. Requires a verified backup, an explicit environment confirmation and all application services stopped. |
| Isolation migration | `migrate-structural-isolation` | One-time release migration after the authority migration. It has the same backup and maintenance-window requirements. |
| Prepare JWT key | `jwt-prepare [kid]` | Generates a new signing key and adds its public key to JWKS without making it active. The optional key ID may contain letters, digits, `.`, `_` and `-`. |
| Activate JWT key | `jwt-activate <kid>` | Makes a prepared key active and records the earliest safe retirement time for the previous key. |
| Retire JWT key | `jwt-retire <kid>` | Removes a superseded key only after the configured token lifetime and clock-skew interval has elapsed. It refuses to remove the active key. |
| Inspect the mesh | `pki-status` | Shows UTC expiry dates and warning levels for all internal certificates. |
| Prepare renewal | `pki-setup` | With the stack stopped, creates a two-year issuer and replaces all nine pairs. Requires the matching root key. |
| Renew service certificates | `pki-renew [--force]` | Replaces the set at 30 days remaining or immediately with `--force`. |
| Schedule checks | `pki-auto-renew enable` or `pki-auto-renew disable` | Registers or stops the daily systemd timer. Requires sudo. |
| Recover publication | `pki-recover` | Restores the previous set after an interrupted switch. |
| Issue PKI leaves | `pki-issue` | Uses a temporarily restored internal CA authority to issue missing Egress leaf certificates. |
| Rotate internal PKI | `pki-rotate <protected-backup-directory>` | Replaces the internal CA and every service leaf while the complete stack is stopped. Requires explicit backup confirmation. |
| Pull images | `pull` | Validates first, pulls the release-pinned service images into the ordinary Docker daemon. |
| Start services | `up [Compose options] [services]` | Validates first, checks cloud ACME access, starts PostgreSQL, synchronizes the four restricted application-role passwords from the scenario `.env`, then runs detached Compose with orphan removal. It can start the whole stack or selected services. |
| Stop services | `down [Compose options]` | Stops and removes the scenario's Compose stack. It preserves volumes unless destructive Compose options are supplied. |
| Show status | `status [Compose ps options]` | Shows containers and their state. |
| Show logs | `logs [Compose log options] [services]` | Shows all logs or only selected services. |
| Smoke test | `smoke [--health-only]` | Validates configuration and checks the HTTPS or HTTP health endpoint. The full test also submits a message and checks the internal audit path. |
| Backup | `backup` | Validates, parses the protected backup configuration as data and creates the documented Restic recovery set. |

Arguments after `up`, `down`, `status` and `logs` are passed to Docker Compose.
Review them before use. In particular, `down --volumes` deletes named volumes and
is not a routine stop command.

## Use case: prepare a new home installation

Run `init` once, edit the generated environment, provision permissions and only
then start services:

```bash
./openparrot home init
# Edit home/.env and replace every documented placeholder.
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up --wait --wait-timeout 300
./openparrot home status
./openparrot home smoke --health-only
```

Fish:

```fish
bash -c './openparrot home init
# Edit home/.env and replace every documented placeholder.
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up --wait --wait-timeout 300
./openparrot home status
./openparrot home smoke --health-only'
```

`provision-permissions` prepares the active runtime mounts and credentials and records the Docker socket group without changing the socket itself.

`pull` loads the service images into the ordinary Docker daemon. Use the operator account’s `docker login` for private registries.

Fish uses the same commands. `init` is safe to rerun when a release adds generated
directories or Traefik inputs: it preserves the existing `.env`, policy and
runtime data. Always inspect its output and rerun `validate` afterwards.

Do not start the stack while `certs/authority` is still on the deployment host. Move it to protected offline storage as described by the scenario and PKI guides.

## Use case: check a changed configuration

Run validation after editing `.env`, changing certificates, installing a release
bundle or modifying host permissions:

```bash
./openparrot home validate
```

Fish:

```fish
bash -c './openparrot home validate'
```

Validation is read-only with respect to containers. A failure names the setting
or file to correct. Common causes are a remaining `__CONFIGURE__` or
`__GENERATE__` placeholder, an image without an immutable `@sha256:` digest,
incorrect runtime directory ownership or certificate
files with unsafe permissions. Correct the reported condition instead of
weakening the validation.

## Use case: start, inspect and troubleshoot services

Start the complete deployment and wait for Compose health checks:

```bash
./openparrot home up --wait --wait-timeout 300
./openparrot home status
```

Fish:

```fish
bash -c './openparrot home up --wait --wait-timeout 300
./openparrot home status'
```

Follow recent logs for one service without exposing `.env`:

```bash
./openparrot home logs --tail 100 --follow openparrotai-connect
```

Fish:

```fish
bash -c './openparrot home logs --tail 100 --follow openparrotai-connect'
```

Recreate one service after an approved wiring change:

```bash
./openparrot home up --no-deps --force-recreate openparrotai-connect
```

Fish:

```fish
bash -c './openparrot home up --no-deps --force-recreate openparrotai-connect'
```

Check that Connect is reachable after startup or maintenance. `home smoke`
uses the local root CA at `home/certs/public/openparrot-home-ca.crt` to verify
HTTPS.

```bash
./openparrot home smoke --health-only
```

Fish:

```fish
bash -c './openparrot home smoke --health-only'
```

### Test message access

If `smoke` reports `message ingress check failed: expected 202, got 403`,
`/healthz` already returned 200. The message was refused. By default the CLI
uses the integration key, even if you are signed in to the app. For startup
alone, use `smoke --health-only`. On older bundles without this option, check
`https://<public-host>/healthz` directly for HTTP 200.

Older scripts may ignore user tokens. If `common/scripts/smoke-test.sh` lacks
`OPENPARROT_SMOKE_ACCESS_TOKEN`, use the app to test chat until you update the bundle.

For the full CLI test, first confirm that the signed-in user can chat with the
agent in the app. Get the token and user ID from the same `POST /api/auth/login`
response. In Bash, replace `cloud-namecheap` with your scenario if needed.
The prompts keep the token out of shell history and the subshell clears the
variables on exit.

| Variable | Value |
|---|---|
| `OPENPARROT_SMOKE_ACCESS_TOKEN` | Current `accessToken` from the login response |
| `OPENPARROT_SMOKE_USER_ID` | `user.userId` from the same login response |
| `OPENPARROT_SMOKE_AGENT_ID` | ID of an existing chat agent the user can access |

```bash
(
  set -e
  read -rsp 'Access token: ' OPENPARROT_SMOKE_ACCESS_TOKEN
  printf '\n'
  [ -n "$OPENPARROT_SMOKE_ACCESS_TOKEN" ] || exit 1
  read -rp 'User ID: ' OPENPARROT_SMOKE_USER_ID
  read -rp 'Agent ID: ' OPENPARROT_SMOKE_AGENT_ID
  export OPENPARROT_SMOKE_ACCESS_TOKEN OPENPARROT_SMOKE_USER_ID OPENPARROT_SMOKE_AGENT_ID
  ./openparrot cloud-namecheap smoke
)
```

Fish:

```fish
begin
    read -lsxP 'Access token: ' OPENPARROT_SMOKE_ACCESS_TOKEN
    and test -n "$OPENPARROT_SMOKE_ACCESS_TOKEN"
    and read -lxP 'User ID: ' OPENPARROT_SMOKE_USER_ID
    and read -lxP 'Agent ID: ' OPENPARROT_SMOKE_AGENT_ID
    and ./openparrot cloud-namecheap smoke
end
```

The full test checks that Connect accepts the message (`202`) and that Session
accepts an audit event over internal mTLS. A `403` with the integration key can
occur because the Settings agent lookup requires a delegated user identity.

### Stop services

For a routine stop, omit volume-removal flags:

```bash
./openparrot home down
```

Fish:

```fish
bash -c './openparrot home down'
```

## Use case: create a recovery backup

Copy the supplied example once, configure an encrypted off-host Restic repository
and protect the file before running the helper:

```bash
cp common/operations/openparrot-backup.env.example home/openparrot-backup.env
chmod 600 home/openparrot-backup.env
# Edit literal KEY=value entries and initialize the selected Restic repository once.
./openparrot home backup
```

Fish:

```fish
bash -c 'cp common/operations/openparrot-backup.env.example home/openparrot-backup.env
chmod 600 home/openparrot-backup.env
# Edit literal KEY=value entries and initialize the selected Restic repository once.
./openparrot home backup'
```

The file is parsed as data; shell quotes, substitutions and commands are not
evaluated. The backup briefly stops application writers, verifies database and
volume streams, then restarts only services that were previously running. A
successful command is required before relying on a schedule. Follow the
[backup and restore guide](backup-and-restore.md) for retention and restore drills.

## Use case: inspect and approve an update

If you have an older update assistant, follow the
[first update instructions](guided-updates.md#requirements) to use the new
comparison rules on the first run.

The update skips comparison, digest validation and download of
`OPENPARROT_WEBSITE_IMAGE`. If your installation runs Website, keep the
configured image available locally for the [restart](guided-updates.md#approve-and-execute).

Preview changes to the CLI, managed files, backend images and local settings
in the latest published release. The preview also reports certificate expiry
and systemd status. It leaves installation files and containers unchanged.

```bash
./openparrot home update --check
./openparrot home update --check --details
```

Fish:

```fish
bash -c './openparrot home update --check
./openparrot home update --check --details'
```

Resolve every `BLOCKIERT`/`BLOCKED` item and review the masked configuration
comparison. Then start the approved update and type the displayed confirmation
phrase:

```bash
./openparrot home update
```

Fish:

```fish
bash -c './openparrot home update'
```

Use `--yes` only in controlled automation after retaining a successful `--check`
for the same catalog. It removes the interactive phrase, not any safety check.

For a reviewed offline release, place its catalog and exactly named archive in
one protected directory:

```bash
./openparrot home update \
  --catalog-file /media/release/openparrot-deployment-release.json \
  --check
./openparrot home update \
  --catalog-file /media/release/openparrot-deployment-release.json
```

Fish:

```fish
bash -c './openparrot home update \\
  --catalog-file /media/release/openparrot-deployment-release.json \\
  --check
./openparrot home update \\
  --catalog-file /media/release/openparrot-deployment-release.json'
```

If compatibility checks require a clean installation, prepare it on a separate
host or a host without colliding fixed container names. The destination must not
exist:

```bash
./openparrot home update --fresh-install /opt/openparrot-new --check
./openparrot home update --fresh-install /opt/openparrot-new
```

Fish:

```fish
bash -c './openparrot home update --fresh-install /opt/openparrot-new --check
./openparrot home update --fresh-install /opt/openparrot-new'
```

The fresh installation does not import old secrets or data. See
[guided deployment updates](guided-updates.md) for recovery-set and rollback
behavior.

## Use case: rotate JWT signing keys

Record the current key ID and choose a new explicit ID so every command is easy
to audit:

```bash
old_kid=$(cat home/jwt/active-kid)
new_kid=jwt-2026-rotation
./openparrot home jwt-prepare "$new_kid"
sudo ./openparrot home provision-permissions
./openparrot home up --force-recreate
./openparrot home jwt-activate "$new_kid"
./openparrot home up --no-deps --force-recreate openparrotai-identity
```

Fish:

```fish
set old_kid (cat home/jwt/active-kid)
set new_kid jwt-2026-rotation
./openparrot home jwt-prepare $new_kid
sudo ./openparrot home provision-permissions
./openparrot home up --force-recreate
./openparrot home jwt-activate $new_kid
./openparrot home up --no-deps --force-recreate openparrotai-identity
```

Wait at least the configured maximum token lifetime plus clock skew. Retirement
fails closed if that time has not elapsed:

```bash
./openparrot home jwt-retire "$old_kid"
./openparrot home up --force-recreate
./openparrot home smoke --health-only
```

Fish:

```fish
./openparrot home jwt-retire $old_kid
./openparrot home up --force-recreate
./openparrot home smoke --health-only
```

## Use case: issue or rotate internal certificates

For routine renewal and expired service certificates follow the [internal PKI guide](internal-pki.md). It covers automatic renewal, the one-time maintenance window and recovery. The Egress command below only applies to installations without an intermediate CA.

For missing Egress leaves, temporarily restore the matching
`certs/authority` from protected offline storage, then run:

```bash
./openparrot home pki-issue
sudo ./openparrot home provision-permissions
./openparrot home validate
```

Fish:

```fish
bash -c './openparrot home pki-issue
sudo ./openparrot home provision-permissions
./openparrot home validate'
```

Move `certs/authority` offline again before starting or recreating services.

A complete CA rotation invalidates every old service certificate and requires a
maintenance window. First create a normal recovery backup, stop the complete
stack and choose protected storage for the certificate backup:

```bash
./openparrot home backup
./openparrot home down
OPENPARROT_PKI_ROTATION_BACKUP_CONFIRMED=yes \
  ./openparrot home pki-rotate /mnt/protected/openparrot-pki
sudo ./openparrot home provision-permissions
# Move home/certs/authority to protected offline storage.
./openparrot home validate
./openparrot home up --wait --wait-timeout 300
./openparrot home smoke --health-only
```

Fish:

```fish
bash -c './openparrot home backup
./openparrot home down
OPENPARROT_PKI_ROTATION_BACKUP_CONFIRMED=yes \\
  ./openparrot home pki-rotate /mnt/protected/openparrot-pki
sudo ./openparrot home provision-permissions
# Move home/certs/authority to protected offline storage.
./openparrot home validate
./openparrot home up --wait --wait-timeout 300
./openparrot home smoke --health-only'
```

Fish uses `env OPENPARROT_PKI_ROTATION_BACKUP_CONFIRMED=yes ./openparrot ...`
for the rotation command. Keep the generated backup until the replacement PKI
has been accepted. Follow the [internal PKI guide](internal-pki.md) for custody
and rollback rules.

## Use case: run an explicitly required legacy migration

Do not run migrations during routine operation. Use them only when the release
notes for the installed transition require them. Create and verify a backup, stop
the stack, then run both operations in order:

```bash
./openparrot home backup
./openparrot home down
OPENPARROT_AUTHORITY_MIGRATION_BACKUP_CONFIRMED=yes \
  ./openparrot home migrate-authorities
OPENPARROT_STRUCTURAL_MIGRATION_BACKUP_CONFIRMED=yes \
  ./openparrot home migrate-structural-isolation
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up --wait --wait-timeout 300
./openparrot home smoke --health-only
```

Fish:

```fish
./openparrot home backup
./openparrot home down
env OPENPARROT_AUTHORITY_MIGRATION_BACKUP_CONFIRMED=yes \
  ./openparrot home migrate-authorities
env OPENPARROT_STRUCTURAL_MIGRATION_BACKUP_CONFIRMED=yes \
  ./openparrot home migrate-structural-isolation
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up --wait --wait-timeout 300
./openparrot home smoke --health-only
```

Keep the migration reports and backups until the release is accepted. A blocked
guided update must not be bypassed with these migration commands.

## Troubleshooting

| Symptom | Safe next step |
|---|---|
| `run init first` | Run `./openparrot <scenario> init`, complete `.env`, then validate. |
| Placeholder or missing-value error | Compare `.env` with `<scenario>/defaults/openparrot.env` and provide the required deployment-specific value. |
| Image digest rejected | Use the exact release bundle defaults or the guided updater; do not replace a digest with a mutable tag. |
| Permission or owner error | Run `sudo ./openparrot <scenario> provision-permissions`, then retry as the deployment operator. |
| `password authentication failed` for an `openparrot_*` database role | Update to the fixed deployment bundle and rerun `up`. It starts PostgreSQL first and synchronizes the four restricted application-role passwords from the validated scenario `.env` before starting dependants. It does not remove the database volume. |
| `OPENPARROT_SETTINGS_WRAPPING_CERTIFICATE_PASSWORD cannot decrypt ...` | Do not replace the wrapper certificate: it protects persisted Settings keys. Restore the environment secret that created the PFX. If the matching `settings-wrapper.key` is available in protected offline storage, re-export the same certificate/key pair with the configured password after preserving the old PFX. If neither is available, restore the matching `.env` and wrapper material from a verified backup. |
| Compose or Docker unavailable | Restore access to the intended Docker daemon and rerun `validate`; do not change `DOCKER_HOST` merely to bypass the check. |
| A container is unhealthy | Run `status`, inspect that service with `logs --tail 100 <service>`, and keep dependent traffic stopped until the cause is known. |
| Backup environment rejected | Ensure it is a regular operator-owned file with mode `0600` and literal supported assignments only. |
| Update reports `BLOCKIERT`/`BLOCKED` | Correct the listed configuration or compatibility issue and rerun `update --check`; use a fresh installation when required. |
| JWT retirement refused | Wait until the timestamp established during activation; never delete key files manually. |
| PKI validation fails | Keep services stopped and restore the complete matching certificate set; never mix leaves from different internal CAs. |

When an operation fails after services were stopped, preserve its output and the
local update or migration journal. Avoid repeated destructive retries. Use the
linked recovery guide and the verified backup identifier to decide the next step.

For both cloud providers, `provision-permissions` also prepares ACME permissions.
Before starting services, `up` checks Traefik storage access and the Compose configuration.
See [cloud installation and recovery](cloud-installation.md).
