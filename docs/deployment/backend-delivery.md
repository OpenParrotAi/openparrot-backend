# Build, transfer and update the backend

Which instructions match your goal? **For a supported update of an existing installation, normally use the guided update assistant.** It updates the deployment bundle together with the images and verifies recovery. The other routes serve development, initial installation or a deliberate image-only change.

An **image** is a service's executable package. The **deployment bundle** contains startup commands, Compose files and configuration templates. A **lock** records the exact published image versions. Images and bundle must be compatible.

## Which workflow do I need?

![Decision diagram: choose a backend workflow](backend-delivery-choice.en.svg)

[Interactive diagram](backend-delivery-choice.en.html) · [Editable JSON source](backend-delivery-choice.en.json)

| Your goal | Tool | Backend version source | Run on | Main requirements | Result / automatic activation |
|---|---|---|---|---|---|
| Build local code and copy it to a server | `docker/build-and-transfer-production-images.sh` | Current local source tree, including local changes | Development computer | Bash, Docker Buildx, SSH/SCP, gzip; server Docker access and gzip | Nine tagged images in server Docker; **no** activation |
| Transfer published images through your computer | `deployments/transfer-images` | Local or explicitly selected backend lock | Development computer | Python 3.10+, SSH, Skopeo; Linux server with Python 3.10+ and Docker ≥ 28 | Server registry preserving digests, loaded images and nine image assignments; **no** activation |
| Install or activate a release manually | `./openparrot <scenario> pull` and `up` | Image references in the scenario `.env` | Deployment server, inside the bundle | Matching bundle, configured `.env`, runtime permissions, Docker/Compose; registry access for `pull` | `pull` downloads images; `up` starts or recreates containers |
| Update an existing installation including its bundle | `./openparrot <scenario> update` | Published release bundle and its digests | Deployment server, inside the bundle | Python 3, Docker/Compose, OpenSSL, Restic, configured backup and supported version transition | After approval: verified backup, bundle/configuration update and activation |
| Update and activate only backend images over SSH | `deployments/update-demo`, optionally `--transfer` | Backend lock from `origin/main` by default, or a saved lock | Development computer | Python 3, Git for default source, SSH, target configuration; matching installed bundle; with `--transfer`: local Skopeo and server Docker ≥28 | Downloads or transfers images, backs up `.env`, replaces backend pins and automatically recreates affected services |

`<scenario>` means the scenario actually configured: `home`, `local-images`, `cloud-cloudflare` or `cloud-namecheap`. The server examples below use `home`. Cloud scenario configuration is explained in the [deployment guide](../../deployments/README.md).

## What does “current” mean?

- **Local source:** The build-and-transfer script builds files on your computer. They may include unpublished and uncommitted changes.
- **Saved release:** `transfer-images` reads `deployments/common/backend-images.lock.json` from the checkout. Use `--manifest` to select a saved lock from a verified release bundle. This option is required when a checkout contains placeholders or no lock.
- **Backend pins:** `update-demo` reads the lock from `origin/main` by default. Check its `sourceRevision`; use `--manifest` to select a particular release lock. A checkout without a lock requires this option.
- **Installed scenario:** `pull` downloads exactly the references in your `.env`. It does not discover a newer version. The guided update assistant defaults to the latest published GitHub release bundle; another verified source or an offline catalog can be explicitly selected.

A lock may also contain `releaseVersion` and `mergeRevision`. The updater displays the release version when present; `sourceRevision` remains the exact versioned source commit. The release version describes the complete image set. Unchanged services can retain their earlier image digest and service version, including when a release only updates documentation. Older locks without these optional fields remain supported. Neither a version number nor an image-only update grants migration compatibility.

A **tag** such as `:latest` is a name whose contents may change later. A **digest** such as `@sha256:…` identifies a fixed image version. The deployment tool requires valid digests for backend images. A matching tag or a short Docker image ID does not replace that evidence.

## 1. Build and transfer local source

Use this route to prepare your current code on a remote Docker host. It does not publish a release. Locally, you need Bash, Docker Buildx, SSH, SCP and gzip; the SSH account needs server Docker access and gzip.

In the backend checkout on your development computer; replace the path and server account:

```bash
cd /path/to/openparrot-backend
docker/build-and-transfer-production-images.sh --remote openparrot@server.example.net --dry-run --platform linux/amd64
docker/build-and-transfer-production-images.sh --remote openparrot@server.example.net --tag test
```

Fish:

```fish
bash -c 'cd /path/to/openparrot-backend
docker/build-and-transfer-production-images.sh --remote openparrot@server.example.net --dry-run --platform linux/amd64
docker/build-and-transfer-production-images.sh --remote openparrot@server.example.net --tag test'
```

The preview requires an explicit platform and makes no connection. Use `linux/arm64` if that is the server architecture. The real run detects server architecture when `--platform` is omitted. Use `--image-prefix` if you need a different image name prefix. Choose `--remote` deliberately; otherwise the script uses its fixed default destination.

**The transfer only prepares images.** The generated tags, `:latest` by default, do not satisfy the deployment tool's digest validation. Consequently, a subsequent `./openparrot … up --force-recreate` is not a generally working activation route for these builds. Do not bypass digest validation. For a deployment using fixed release digests, select a published release and one of the following routes.

Details: [Docker build and direct transfer](../../docker/README.md). For development and testing of the local source stack, follow the [Docker README](../../docker/README.md) and [remote development guide](../../docker/remote-development.md).

## How do published images reach the server?

The following choice covers **image-only routes with an already matching, configured bundle**. To update the bundle as well, start with [route 5](#5-update-an-existing-installation-with-the-assistant) instead.

![Decision diagram: transfer and activate published images](backend-image-activation.en.svg)

[Interactive diagram](backend-image-activation.en.html) · [Editable JSON source](backend-image-activation.en.json)

“Registry access” means access to the source registry, including any required login. With `transfer-images`, your computer accesses it; the server still needs Docker Hub access to initialize its private loopback registry. This route therefore does not provide a completely network-free initial installation.

## 2. Transfer published images with `transfer-images`

Choose this route when your computer can reach the source registry and you want to copy backend images to the server over SSH during testing. A local Docker daemon is not required. Skopeo copies the published images through an SSH tunnel into a private server registry, preserving digests. The registry binds only to loopback, on port 5000 by default, and stores transferred images persistently.

In the backend checkout on your development computer; use a saved lock from the selected release:

```bash
cd /path/to/openparrot-backend
./deployments/transfer-images --remote openparrot@server.example.net --manifest /path/to/backend-images.lock.json --dry-run
./deployments/transfer-images --remote openparrot@server.example.net --manifest /path/to/backend-images.lock.json --output /tmp/server-images.env
```

Fish:

```fish
bash -c 'cd /path/to/openparrot-backend
./deployments/transfer-images --remote openparrot@server.example.net --manifest /path/to/backend-images.lock.json --dry-run
./deployments/transfer-images --remote openparrot@server.example.net --manifest /path/to/backend-images.lock.json --output /tmp/server-images.env'
```

The preview needs no network access. Only after a successful transfer, copy the generated file:

```bash
scp /tmp/server-images.env openparrot@server.example.net:/tmp/server-images.env
```

Fish:

```fish
bash -c 'scp /tmp/server-images.env openparrot@server.example.net:/tmp/server-images.env'
```

On the server, make a protected backup of the scenario `.env` and replace **only the nine existing backend image assignments** with the generated lines. This file is not a complete `.env`; retain secrets and other settings without appending duplicate assignments. Its references belong to this server's registry. Then activate inside the matching, configured deployment bundle:

```bash
cd /opt/openparrot
./openparrot home validate
./openparrot home up --pull never
./openparrot home status
./openparrot home smoke --health-only
```

Fish:

```fish
bash -c 'cd /opt/openparrot
./openparrot home validate
./openparrot home up --pull never
./openparrot home status
./openparrot home smoke --health-only'
```

Provide required third-party images and, for cloud scenarios, the website separately beforehand. A successful image transfer does not update the bundle or server `.env` or restart application containers. SSH, Skopeo, storage and troubleshooting details: [Image transfer](../../deployments/common/operations/image-transfer.md).

## 3. Install or activate a release manually

For a **new installation**, use the complete, verified deployment bundle of the selected release. The server downloads the images recorded in the scenario `.env` directly from their registries. If needed, log the executing Docker user into private registries interactively.

On the server, inside the extracted bundle:

```bash
cd /opt/openparrot
./openparrot home init
```

Fish:

```fish
bash -c 'cd /opt/openparrot
./openparrot home init'
```

Now edit `home/.env` following the [home guide](../../deployments/home/step-by-step.md), particularly hostname, users and TLS. Then:

```bash
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up
./openparrot home status
./openparrot home smoke --health-only
```

Fish:

```fish
bash -c 'sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up
./openparrot home status
./openparrot home smoke --health-only'
```

`pull` does not update the bundle or `.env` or activate containers. `up` applies the configured image selection and recreates containers when changes require it. A simple Compose `restart` does not apply changed image references.

If all exact references already exist in server Docker, for example after `transfer-images`, skip `pull` and use `up --pull never`. A **manual image change in an existing installation** requires a compatible bundle, verified backups and satisfied release requirements; normally use [route 5](#5-update-an-existing-installation-with-the-assistant).

## 4. Update an existing installation with the assistant

This is the standard route for a supported version transition. The assistant updates managed bundle files and configuration together with the images. It requires Python 3, Docker/Compose, OpenSSL, Restic, a configured backup and the running PostgreSQL container; the detailed guide lists all prerequisites.

On the server, inside the **installed** bundle:

```bash
cd /opt/openparrot
./openparrot home update --check
./openparrot home update
```

Fish:

```fish
bash -c 'cd /opt/openparrot
./openparrot home update --check
./openparrot home update'
```

`--check` downloads and verifies the target release without replacing the installation, downloading images or restarting services. Review the plan; the second command requires explicit input `UPDATE <version>`. Only after approval does the assistant create a verified Restic backup, install the bundle and configuration and activate the images. Existing valid settings are preserved.

Automatic updates accept only supported transitions without database migration. For an unsupported migration, follow release instructions or the documented fresh installation route. For older bundles without the assistant, offline catalogs and recovery, see [Guided deployment updates](../../deployments/common/operations/guided-updates.md).

## 5. Update only backend images over SSH with `update-demo`

This route serves existing compatible installations when you want the development computer to request a backend image update **and immediate activation**. By default, the server downloads source pins directly from the registry. With `--transfer`, your computer transfers and verifies the images first, then the updater applies matching local registry references and activates them automatically. It derives references from the published lock rather than reading a manually edited assignment file. It does not update bundle files. Install the matching bundle first; do not use this route as a substitute for required bundle updates or migrations.

Create a local `deployments/targets.local.json` in the backend checkout. Preserve existing target configurations; the [example file](../../deployments/targets.example.json) shows other scenarios. A single target looks like this:

```json
{
  "schemaVersion": 1,
  "targets": {
    "test-server": {
      "ssh": "openparrot@server.example.net",
      "deploymentDirectory": "/opt/openparrot",
      "scenario": "home"
    }
  }
}
```

`deploymentDirectory` is the absolute path to the installed bundle containing its `openparrot` tool. Verify the SSH account, host key and server Python, Docker and registry access.

In the backend checkout on your development computer; choose the same saved lock for preview and activation:

```bash
cd /path/to/openparrot-backend
./deployments/update-demo --target test-server --manifest /path/to/backend-images.lock.json --dry-run
./deployments/update-demo --target test-server --manifest /path/to/backend-images.lock.json
```

Fish:

```fish
bash -c 'cd /path/to/openparrot-backend
./deployments/update-demo --target test-server --manifest /path/to/backend-images.lock.json --dry-run
./deployments/update-demo --target test-server --manifest /path/to/backend-images.lock.json'
```

Unlike the `transfer-images` preview, this dry run inspects the installation **over SSH**. Without `--manifest`, it fetches the lock from `origin/main`; a preview and subsequent run may then select different published versions.

If the server cannot reach the source registry, add `--transfer` to preview and
activation. For the configured `demo-cloud` target:

```bash
./deployments/update-demo --target demo-cloud --transfer --dry-run
./deployments/update-demo --target demo-cloud --transfer
```

Fish:

```fish
./deployments/update-demo --target demo-cloud --transfer --dry-run
./deployments/update-demo --target demo-cloud --transfer
```

Your computer needs Skopeo and source registry access; the server needs Docker
≥28 and Docker Hub access for initial registry setup. Preview performs no image
transfer. See [transfer and activation](../../deployments/common/operations/image-transfer.md#transfer-and-activate-with-one-command)
for port options, prerequisites and retries.

The real run downloads and verifies required images before backing up server `.env`, replacing only backend pins and recreating affected services. It then checks image versions and health. If it fails, an installation may already be partially changed; follow the reported instructions and explicit rollback command with its update ID. Invoke rollback without `--transfer`; it restores the recorded image references and requires their registry to remain accessible. It does not reverse database migrations. Tool: [`update-demo`](../../deployments/update-demo).

## Special cases and limits

- **Manual archive:** `docker image save`, SCP and `docker image load` are a special route. Whether exact `name@sha256:…` references survive depends on the Docker image store. Inspect every backend reference with `docker image inspect`; do not replace digests with tags. See [Cloud installation: SCP import](../../deployments/common/operations/cloud-installation.md#images-transferred-with-scp).
- **Backend only:** The three build/publication/transfer helpers and `update-demo` handle backend images. Website, Traefik and PostgreSQL need their own provisioning. In contrast, `openparrot pull/up` and the guided assistant work with the active services of the selected scenario.
- **Data and operations:** Activation can interrupt requests. Preserve existing volumes; do not use `down -v` during upgrades. Retain verified backups and previous pins. An image rollback does not replace data recovery; follow [Backup and recovery](../../deployments/common/operations/backup-and-restore.md) and release notes.
