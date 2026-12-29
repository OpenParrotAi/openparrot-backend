# Guided deployment updates

Version 1.0 uses the ordinary Docker daemon only. Update the full deployment bundle before updating images. Egress remains required for MCP and built-in network tools.

The local update assistant compares an existing installation with a published,
self-describing deployment bundle before it changes anything. It preserves valid
local settings, checks required environment variables, creates a verified Restic
recovery set, and starts the selected release only after explicit approval.
The same update installs the shell command, the Python assistant, the other
bundled scripts and Compose files. There is no separate CLI package or npm
dependency. The running assistant finishes the transaction. Validation and
startup use the newly installed command.

## Requirements

- An installation made from a deployment bundle that contains
  `common/scripts/deployment_update.py`. If the installed assistant predates
  policy merging or Website preservation, use the assistant from a separately
  extracted, reviewed target bundle for both the first check and the approved
  run. This keeps the installed templates available for the comparison. For
  example, check a Home installation with the following command.

  ```bash
  python3 -I -B /media/openparrot/common/scripts/deployment_update.py \
    --root /opt/openparrot --scenario home \
    --catalog-file /media/openparrot-deployment-release.json --check
  ```

  Fish:

  ```fish
  bash -c 'python3 -I -B /media/openparrot/common/scripts/deployment_update.py \\
    --root /opt/openparrot --scenario home \\
    --catalog-file /media/openparrot-deployment-release.json --check'
  ```
- Python 3, Docker Engine, Docker Compose, OpenSSL, Restic and the normal
  deployment prerequisites.
- A configured `<scenario>/openparrot-backup.env`. The Restic repository must be
  initialized and accessible. Update recovery sets include runtime secrets and
  therefore require encrypted storage and protected recovery credentials.
- The ordinary PostgreSQL container must be running so its major version and all
  four databases can be checked and backed up.
- Registry authentication for the ordinary Docker daemon, where required.

The default catalog is the latest published GitHub release asset at
`OpenParrotAi/openparrot-backend`. Set `OPENPARROT_UPDATE_CATALOG_URL` or pass
`--catalog https://.../openparrot-deployment-release.json` for another reviewed
HTTPS release location. Redirects remain on the same origin; GitHub downloads
may redirect only to GitHub's release-asset origins. The catalog fixes the bundle
name, byte size and SHA-256 digest. The bundle carries a second matching manifest,
every managed-file checksum, the environment schema and compatibility rules.

## Check before updating

Substitute the installed scenario:

```bash
./openparrot home update --check
./openparrot home update --check --details
```

Fish:

```fish
bash -c './openparrot home update --check
./openparrot home update --check --details'
```

Fish uses the same command. The check downloads and verifies the release into a
temporary directory. It does not replace installation files, create backups,
pull images or restart containers. It reports:

- installed and target release identities;
- detected and required PostgreSQL major versions;
- CLI, script, Compose and backend image changes, including managed files to remove;
- conflicts with local edits, deleted files or a local file at a new release path;
- changes and retained overrides in the selected scenario's `openparrot-policy.json`;
- earliest internal mesh certificate expiry and the state of a matching systemd renewal timer, if present;
- systemd autostart registration and any recommended refresh;
- backup file permissions and repository configuration, without contacting Restic;
- environment values that change, while hiding secrets;
- unknown local variables, which are retained;
- missing, placeholder, invalid or conditionally required variables; and
- compatibility failures that require a fresh installation.

Configuration uses a three-way comparison. A local customization remains local.
A value still equal to the installed release default receives a changed release
default. Backend image references move to the published digests.
New settings receive the new default. Secrets are not displayed and an existing
credential is never regenerated merely because the template changed.
The normal view lists changes and the number of unchanged settings. `--details`
shows the current and proposed known environment values with secrets masked.
Unknown variables appear by name only.

For `openparrot-policy.json`, the assistant compares nested settings individually
and treats each array as a single value. It adds new settings and retires a
removed setting only if its value still matches the previous default. Modified
or unknown settings stay in place. Incompatible local types and ambiguous JSON
keys block the update. Details show setting paths and actions without values.
The active policy must be a regular file with mode `0644`. Changed policies are
formatted as JSON. Unchanged policies keep their original bytes.

The assistant trusts a previous template only when its checksum matches the
installed receipt. Without that baseline it retains existing local settings
and adds missing defaults. Release-managed backend images still advance.
Only the selected scenario's active configuration is merged. The assistant
reads `openparrot-backup.env` as data and leaves it, certificates, private keys,
JWT state and application data outside the managed file inventory. The
certificate preview reads public mesh certificates. Renewal and timer setup
remain separate operations.

When a registered autostart helper or unit needs a refresh, review the printed
`sudo` command and run it separately after the update succeeds. It restarts
the stack. The updater never installs privileged files itself. See
[host autostart](host-autostart.md).

Manage the Website image separately. Both `update --check` and `update` leave
`OPENPARROT_WEBSITE_IMAGE` out of the comparison and digest checks. The update
keeps your local reference, including a tag such as `:latest`, and skips the
Website download. On Cloud and Local Images, keep that image available in
Docker before approving the update. Compose still needs a working Website
service for Traefik to start. A standalone `pull` still includes Website
when the service is enabled.

If an installation predates deployment receipts, the assistant permits adoption
only when the release explicitly allows its installed backend source revision
and the detected PostgreSQL major matches. It shows a warning and treats the
target bundle as the first managed baseline. After that, a locally changed
managed file blocks automatic replacement until the customization is reconciled.

## Approve and execute

Run the command without `--check`:

```bash
./openparrot home update
```

Fish:

```fish
bash -c './openparrot home update'
```

The assistant first asks for any missing required values and recalculates the
plan. Type the displayed `UPDATE <version>` phrase only after reviewing it.
Automation may use `--yes`, but should first retain the output of a successful
`--check` from the same release catalog. The assistant rechecks managed files,
`.env` and the active policy after acquiring its lock and again after backup.
Concurrent edits abort the installation.

After approval it:

1. creates a protected local journal below
   `<scenario>/.deployment-updates/<update-id>/`;
2. stops application writers and creates one Restic recovery set tagged
   `backup-set-<update-id>`;
3. backs up `.env`, `openparrot-policy.json`, runtime certificates excluding offline authorities, JWT state, application files and four PostgreSQL custom-format dumps;
4. reads back database streams and runs `restic check --read-data` for the
   repository;
5. installs managed files and the merged configuration using atomic file replacements;
6. validates configuration, pulls the service images except Website, and starts Compose
   with health waiting; and
7. records `verified` only after those checks pass.

Normal retention preserves recovery sets through the `openparrot-update-protected` tag. Release them through an explicit, reviewed retention procedure after the deployment is accepted. Keep offline CA private keys through their separate offline recovery process. Cloud ACME keys are also reprovisioned instead of restored.

If validation or image download fails before startup, the assistant restores the
previous deployment files, `.env` and any changed policy from the protected
transaction copy and tries to restart the previous release. If startup itself
fails, it tries to stop the candidate and records `recovery-required`. It leaves
the candidate files in place because services may have written data.

An interrupted or unresolved update blocks the next update. Inspect
`<scenario>/.deployment-updates/<update-id>/journal.json` and verify the actual
service state. Keep services in maintenance during recovery. After completing
and verifying manual recovery, archive the entire unresolved transaction
directory in protected storage outside `.deployment-updates`. It contains
secrets. Use the displayed recovery-set identifier with the documented
[backup and restore procedure](backup-and-restore.md). Do not restore old data
after new external activity without evaluating data loss and duplicate actions.

## Offline reviewed release

Place the catalog and its exactly named bundle in one protected directory, verify
their origin through the release publication channel, and run:

```bash
./openparrot home update --catalog-file /media/release/openparrot-deployment-release.json --check
./openparrot home update --catalog-file /media/release/openparrot-deployment-release.json
```

Fish:

```fish
bash -c './openparrot home update --catalog-file /media/release/openparrot-deployment-release.json --check
./openparrot home update --catalog-file /media/release/openparrot-deployment-release.json'
```

The same size, checksum, inner-manifest and file-inventory checks apply.
For the first update of an older bundle, use the direct Python invocation shown
under Requirements for both `--check` and the approved run.

## Breaking changes and fresh installation

The release manifest explicitly lists allowed source versions, PostgreSQL major,
and whether an in-place database migration would be needed. The implemented
automatic path accepts only `databaseMigration: none`; every other value requires
a fresh installation. Unknown transitions are blocked. OpenParrot 2.0 data cannot
be upgraded or restored into 2.1/PostgreSQL 18, so that transition always offers
a fresh installation.

On a separate clean host, or a host without colliding fixed container names,
prepare a fresh installation at a path that does not exist yet:

```bash
./openparrot home update --fresh-install /opt/openparrot
```

Fish:

```fish
bash -c './openparrot home update --fresh-install /opt/openparrot'
```

The assistant verifies the same release, checks existing Docker container names,
copies the deployment and runs `init`. It does not import old data or secrets and
does not retire the previous installation. Complete the displayed configuration,
permission and validation steps before switching traffic. Port and external host
path conflicts depend on the values entered after initialization and are checked
during validation/startup; use a separate host when parallel operation cannot be
proven safe.
Add `--check` to perform the release, target-path, and collision checks without
creating the new installation.

## Release files

A verified release contains `openparrot-deployment-<version>.tar.gz`, `openparrot-deployment-release.json` with archive size, SHA-256, source revision and compatibility, and `backend-images.lock.json`. The bundle also contains the installed receipt `deployment-release.json` and `common/environment-schema.json`. The assistant accepts only explicitly supported version transitions and never executes arbitrary commands from downloaded metadata.

A release bundle also names its own exact version as a supported source for
reapplying that same immutable release. This does not admit other source
versions automatically. The existing PostgreSQL, migration, recovery, checksum
and approval checks still apply.
