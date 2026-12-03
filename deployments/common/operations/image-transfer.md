# Transfer published backend images over SSH

The [overview with decision diagrams](../../../docs/deployment/backend-delivery.md) compares this route with local builds, direct registry pulls and automatic activation.

During testing, `deployments/transfer-images` copies the nine published backend
images from your checkout's `common/backend-images.lock.json` to a cloud server.
It preserves their manifest digests and verifies that server Docker can resolve
every destination reference. It produces nine image assignments for manual
activation. It does not build images, fetch Git, change the server `.env`, or
restart the application. Website, Traefik and PostgreSQL images are separate.

## One-time preparation

The development computer needs Python 3.10+, OpenSSH and Skopeo. For example,
install Skopeo with `sudo apt install skopeo` on Debian/Ubuntu,
`sudo pacman -S skopeo` on Arch, or `brew install skopeo` on macOS.
No local Docker daemon is required for the transfer.

The Linux server needs Python 3.10+ and Docker Engine **28 or newer**, with the
system daemon at `/var/run/docker.sock` accessible to the SSH user. It needs
outbound access to Docker Hub for the first pull of the official, digest-pinned
Registry 3 image. The source registry is accessed only from your computer;
source credentials are not sent to the server. Authenticate locally if needed:

```bash
skopeo login <source-registry>
```

Fish:

```fish
skopeo login <source-registry>
```

Replace the placeholder with the registry hostname from your backend lock.
Use Skopeo's interactive login or your existing credential store; do not put
tokens in command arguments or commit them.

Configure an SSH alias, for example:

```sshconfig
Host my-cloud-server
    HostName cloud.example.net
    User openparrot
    IdentityFile ~/.ssh/openparrot_cloud
```

Set `Port` and `ProxyJump` there when required. Connect once with
`ssh my-cloud-server`, verify the host key fingerprint, and load a protected
key into your SSH agent. The transfer uses strict host key checking and
noninteractive authentication.

When you pass a hostname without `USER@`, SSH selects the `User` from your SSH
configuration, or otherwise your local login name. That account may not exist
on the server. Set the server account in the alias above or pass it explicitly,
for example `--remote openparrot@cloud.example.net`. If your server is configured
for root login, use `--remote root@cloud.example.net` instead. The transfer never
guesses an account or automatically retries as root.

## Preview and transfer

Run from the backend checkout. The default manifest is the local
`deployments/common/backend-images.lock.json`; it is not refreshed from `main`.
The published backend revision is printed. In a public source checkout without
this lock, supply a saved backend lock from the deployment bundle using
`--manifest /path/to/backend-images.lock.json`.

```bash
./deployments/transfer-images --remote my-cloud-server --dry-run
./deployments/transfer-images --remote my-cloud-server --output /tmp/cloud-images.env
```

Fish:

```fish
./deployments/transfer-images --remote my-cloud-server --dry-run
./deployments/transfer-images --remote my-cloud-server --output /tmp/cloud-images.env
```

Dry-run needs neither SSH/Skopeo nor network access and writes no output file.
Real transfers first check all nine source images for the server architecture,
then create or reuse the server registry. All published platforms are copied
with Skopeo's `--all --preserve-digests`; manifest conversion is forbidden.
The server pulls its own `linux/amd64` or `linux/arm64` variant by digest and
verifies the exact reference, image OS and architecture.

| Option | Purpose |
|---|---|
| `--remote` | Required SSH destination or configured alias |
| `--manifest` | Saved published backend lock instead of the checkout default |
| `--registry-port` | Server loopback port; default `5000` |
| `--local-port` | Local SSH tunnel port; default `15000` |
| `--output` | Image-only file, atomically replaced after complete verification; default stdout |
| `--dry-run` | Preview without connecting or changing anything |

Ports must be between 1024 and 65535. Progress and safe error messages go to
stderr. Stdout contains only the verified image assignments. Output files have
mode `0600`; their parent directory must already exist. Do not name the output
`.env`, because it contains only image references, not your complete settings.
On failure or interruption, no new assignments are published; an existing
output file remains unchanged. Continue only after a successful exit status.

## Registry and storage

The tool owns a container, volume and dedicated bridge network named
`openparrot-image-transfer`, marked with the label
`ai.openparrot.image-transfer=1`. The registry publishes only
`127.0.0.1:<registry-port>` and uses `unless-stopped` for restart recovery.
Your computer reaches it through an SSH tunnel bound to `127.0.0.1` locally.
HTTP is used only for these loopback endpoints inside the SSH transport;
source registry TLS validation remains enabled. Docker daemon configuration
and the application's networks are not changed.

The server and its local users with Docker access must be trusted. No public
registry port, public DNS record or source-registry login on the server is needed.
Older Docker versions are rejected because of their loopback publishing
limitations ([Docker port documentation](https://docs.docker.com/engine/network/port-publishing/)).

The persistent volume stores all copied architectures and releases, in addition
to the image data pulled into Docker. Allow disk space for both. Layers are
reused across repetitions, but old releases are not automatically deleted and
no garbage collection is performed. Keep the volume for future pulls and
recovery. A stopped owned registry is restarted; conflicting names, ports,
labels, mounts, networks or container configuration cause an error without
replacing existing resources.

## Transfer and activate with one command

For an existing installation with a compatible bundle and database, use
`deployments/update-demo --transfer`. Configure the SSH alias, bundle directory
and scenario in `deployments/targets.local.json`; see the
[target example](../../targets.example.json) and
[backend delivery guide](../../../docs/deployment/backend-delivery.md).
Run from the backend checkout:

```bash
./deployments/update-demo --target demo-cloud --transfer --dry-run
./deployments/update-demo --target demo-cloud --transfer
```

Fish:

```fish
./deployments/update-demo --target demo-cloud --transfer --dry-run
./deployments/update-demo --target demo-cloud --transfer
```

Unlike standalone `transfer-images`, this defaults to the lock fetched from
`origin/main`. Add `--manifest /path/to/backend-images.lock.json` to both
commands to select the same saved release. All transfer prerequisites above
apply, plus Git for the default source and server Docker Compose with
`up --wait`. Source registry access and any Skopeo login are needed on your
computer only. The server needs Docker Hub for initial registry setup.

The command first inspects the installation, then transfers and verifies all
nine images. It rechecks the installation under a lock, pulls the local
references, saves a protected `.env` backup and replaces only the nine backend
image values. Secrets, comments, file permissions and other settings are
preserved. Affected backend containers are recreated in dependency order with
`--pull never`, followed by image and health checks. Website, PostgreSQL,
Traefik, volumes and bundle files are not updated.

`--dry-run` inspects over SSH and displays planned local references without
transferring images, provisioning a registry, editing `.env` or restarting
services. It does not verify source image availability. Use `--registry-port`
(default `5000`) and `--local-port` (default `15000`) with `--transfer` when
needed. `--all --transfer` processes configured targets sequentially with one
selected manifest and stops at the first failure.

Transfer or pull failure leaves application configuration and containers
untouched; registry resources and copied images may remain. Once activation
starts, failure may leave a partially updated application. Records and the
original `.env` remain in `<scenario>/.image-updates/`. Retry with `--transfer`,
the same manifest and registry port, or use the printed `--rollback <update-id>`
command **without `--transfer` or port options**. Rollback uses the exact previous
references; their registry must remain accessible. Retain the local registry
volume for retries and rollback. This is an image-only update, not the guided
bundle update or a data backup/migration.

## Activate manually

First ensure the server's complete deployment bundle matches the selected backend release, including its `openparrot` CLI and `common/scripts` helpers. Image transfer does not update these files.

Successful output contains references such as
`OPENPARROT_CONNECT_IMAGE=localhost:5000/openparrot-connect@sha256:...`.
The repository hostname changes to the server registry; the digest stays the
same. These references belong to that server.

Copy the generated file only after a successful transfer:

```bash
scp /tmp/cloud-images.env my-cloud-server:/tmp/cloud-images.env
```

Fish:

```fish
scp /tmp/cloud-images.env my-cloud-server:/tmp/cloud-images.env
```

On the server, back up the scenario's `.env`, then replace **only the nine
existing backend image lines** with the generated assignments. Preserve all
secrets and other settings; do not replace the complete `.env` with this file
or append duplicate assignments. Use a release compatible with the installed
bundle and database. Provide Website, Traefik and PostgreSQL separately before
startup. Then, from the deployment bundle, run for your actual cloud scenario:

```bash
./openparrot cloud-namecheap validate
./openparrot cloud-namecheap up --pull never
./openparrot cloud-namecheap status
```

Fish:

```fish
./openparrot cloud-namecheap validate
./openparrot cloud-namecheap up --pull never
./openparrot cloud-namecheap status
```

Use `cloud-cloudflare` instead where applicable. Startup is an explicit
operator action and may interrupt current requests. Keep the previous pins for
manual rollback; image rollback does not undo database migrations. The existing
`update-demo` command uses published source pins by default. Its `--transfer`
mode combines transfer and activation by deriving local references from the
same published lock; it does not read a manually edited assignment file.

## Failures and tests

`SSH authentication failed` means the SSH connection was rejected before the
remote Docker inspection. Check the selected server account (`USER@HOST` or
`User` in `~/.ssh/config`) and its SSH key/agent. Host key, local configuration
permissions, DNS and connection failures have separate messages. Missing remote
Python is reported separately from a Docker inspection error. If the connection
succeeds but the helper response is unreadable, check Python/Docker access and
shell startup scripts that print unsolicited output. Captured SSH/Docker output
is not printed, so banners and credential paths are not exposed.

If a local port is occupied, choose another `--local-port`. For remote conflicts,
inspect the named resources and use another server port when appropriate;
the tool never replaces an existing registry to change its configured port.
Check local Skopeo authentication for source errors and the server's Docker
access, version, disk space and architecture for server errors. Command output
is withheld to protect credentials. The tunnel is closed after success,
failure or interruption. Copied layers and loaded images remain on the server;
retry the same manifest after fixing the problem.

Run automated tests with:

```bash
python3 -m unittest discover -s scripts/publication/tests -p 'test_transfer_images*.py' -v
```

Fish:

```fish
python3 -m unittest discover -s scripts/publication/tests -p 'test_transfer_images*.py' -v
```

The integration test is skipped by default. To enable it, choose a **disposable**
Docker SSH host without any `openparrot-image-transfer` resources. Source
registry credentials must already be available locally. The test transfers
the nine lock images, restarts the registry, reads an image and all its layers
back through SSH with its original digest, and repeats the transfer to verify
resource reuse. It removes only its newly created registry container, network
and volume afterward; pulled backend image references remain in Docker.

```bash
OPENPARROT_TRANSFER_TEST_REMOTE=my-disposable-test-server python3 -m unittest discover -s scripts/publication/tests -p test_transfer_images_integration.py -v
```

Fish:

```fish
env OPENPARROT_TRANSFER_TEST_REMOTE=my-disposable-test-server python3 -m unittest discover -s scripts/publication/tests -p test_transfer_images_integration.py -v
```

Set `OPENPARROT_TRANSFER_TEST_MANIFEST` to use a different saved backend lock.
