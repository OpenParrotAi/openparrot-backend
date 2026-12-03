# Development from macOS, Windows, or Linux

The complete source stack runs on a **Linux host**. A Linux VM makes that host available on macOS and Windows; a native Linux workstation can use the same steps without a VM. VS Code connects to the Linux host with Remote SSH. The optional Dev Container supplies a consistent .NET 10 editor environment and the Codex VS Code extension. Docker Compose and the ordinary Docker daemon stay on the Linux host.

The Dev Container is for editing and Docker-independent builds. It does not
mount a Docker socket. Run the full .NET suite (which uses Testcontainers),
Compose, and Docker-based acceptance tests in a terminal on the Linux host.
Do not give the editor container privileged Docker access to run these tests inside it.

## 1. macOS example: headless Ubuntu 24.04 with Lima

This example uses an **Apple Silicon Mac** and a lean Ubuntu VM with only a
shell and SSH, without a graphical desktop. VS Code's interface stays on macOS.
The VM runs Docker Engine and the backend. Check available Mac storage first:
the example allocates a virtual disk of up to 80 GiB, and Docker images and
builds need additional room. If only about 17 GiB is free, free up space before
creating the VM. Run these commands in a **macOS terminal**:

```sh
df -h ~
brew install lima
limactl create --name=openparrot --cpus=4 --memory=8 --disk=80 --mount-none --containerd=none template:ubuntu-24.04
limactl start openparrot
limactl shell openparrot
```

Fish:

```fish
bash -c 'df -h ~
brew install lima
limactl create --name=openparrot --cpus=4 --memory=8 --disk=80 --mount-none --containerd=none template:ubuntu-24.04
limactl start openparrot
limactl shell openparrot'
```

The [Ubuntu 24.04 Lima template](https://lima-vm.io/docs/templates/) needs no
desktop installation. `--mount-none` leaves Mac directories unmounted in the
guest, and `--containerd=none` avoids Lima's separate containerd setup. The
4 CPUs and 8 GiB RAM are example values; keep enough memory for macOS and the
containers. Use `exit` to leave the VM shell. Start or stop the VM later from
the **Mac terminal**:

```sh
limactl stop openparrot
limactl start openparrot
```

Fish:

```fish
bash -c 'limactl stop openparrot
limactl start openparrot'
```

Add this line near the top of the **Mac's** `~/.ssh/config` (create the file if
needed; preserve existing entries):

```sshconfig
Include ~/.lima/*/ssh.config
```

Check SSH from the **Mac terminal**. Lima names the host `lima-openparrot`:

```sh
ssh lima-openparrot
```

Fish:

```fish
bash -c 'ssh lima-openparrot'
```

Install the host tools in a **VM shell** (`limactl shell openparrot` or
`ssh lima-openparrot`). The Docker repository commands below target Ubuntu
24.04 on Apple Silicon (`noble`, `arm64`). They follow the official
[Docker Engine](https://docs.docker.com/engine/install/ubuntu/) and
[.NET 10](https://learn.microsoft.com/en-us/dotnet/core/install/linux-ubuntu-install)
instructions. Check `/etc/os-release` before using this block: a VM running
Ubuntu 26.04 needs Docker's `resolute` package source, not `noble`:

```sh
sudo apt-get update
sudo apt-get install -y ca-certificates curl git make python3 openssl xxd uidmap slirp4netns bzip2
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
sudo chmod a+r /etc/apt/keyrings/docker.asc
printf '%s\n' 'Types: deb' 'URIs: https://download.docker.com/linux/ubuntu' 'Suites: noble' 'Components: stable' 'Architectures: arm64' 'Signed-By: /etc/apt/keyrings/docker.asc' | sudo tee /etc/apt/sources.list.d/docker.sources >/dev/null
sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin docker-ce-rootless-extras dotnet-sdk-10.0
sudo systemctl enable --now docker.service
sudo usermod -aG docker "$USER"
```

Fish:

```fish
bash -c 'sudo apt-get update
sudo apt-get install -y ca-certificates curl git make python3 openssl xxd uidmap slirp4netns bzip2
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
sudo chmod a+r /etc/apt/keyrings/docker.asc
printf \'%s\\n\' \'Types: deb\' \'URIs: https://download.docker.com/linux/ubuntu\' \'Suites: noble\' \'Components: stable\' \'Architectures: arm64\' \'Signed-By: /etc/apt/keyrings/docker.asc\' | sudo tee /etc/apt/sources.list.d/docker.sources >/dev/null
sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin docker-ce-rootless-extras dotnet-sdk-10.0
sudo systemctl enable --now docker.service
sudo usermod -aG docker "$USER"'
```

Membership in the `docker` group grants root-equivalent control of this VM.
After `usermod`, use these commands in the terminals shown; `limactl` exists
only on the Mac, not inside Ubuntu:

| Terminal | Command |
| --- | --- |
| Current VM shell (`@lima-openparrot`) | `exit` |
| Separate macOS Terminal, outside VS Code Remote SSH | `limactl shell openparrot` |
| New VM shell | `id -nG` (must include `docker`), then `docker info --format '{{.OSType}}'` |

If a VS Code Remote SSH window was already open, disconnect and reconnect it
too; a new terminal in the old window can retain the old group list. To use
Docker immediately in an old VM shell, run `newgrp docker` there first; this
opens a child shell with the updated group. Clone the backend repository
**inside the VM**, onto its Linux filesystem. Use
your normal Git authentication when prompted; do not put a token in the URL:

```sh
mkdir -p ~/openparrotai
cd ~/openparrotai
git clone https://github.com/OpenParrotAi/openparrot-backend.git
cd openparrot-backend
```

Fish:

```fish
bash -c 'mkdir -p ~/openparrotai
cd ~/openparrotai
git clone https://github.com/OpenParrotAi/openparrot-backend.git
cd openparrot-backend'
```

The Mac checkout is not mounted into the VM. Continue with the Linux-host
checks below, then the [source-stack setup](README.md). Run Docker-based tests on the VM host.
In VS Code on the Mac, install **Remote - SSH**, choose **Remote-SSH: Connect
to Host...**, select `lima-openparrot`, and open
`~/openparrotai/openparrot-backend` in the VM. See
[Lima's VS Code guide](https://lima-vm.io/docs/examples/vscode/).

## 2. Prepare the Linux host

Create an amd64 or arm64 Linux VM with systemd and cgroup v2, or use an
equivalent Linux machine. Make it reachable through SSH from your workstation.
Install Docker Engine with the Compose plugin, the Docker rootless helpers,
`uidmap`, `slirp4netns`, `bzip2`, the .NET 10 SDK, Git, Python 3.11 or newer,
Make, OpenSSL, and `xxd`. On Ubuntu/Debian
with Docker CE, the rootless helper package is `docker-ce-rootless-extras`.
Use the [Docker installation guide](https://docs.docker.com/engine/install/)
for your distribution. Keep the backend checkout on the Linux filesystem.

Check the host before configuring OpenParrot. All commands in this section run
**inside the Linux VM**, not in a macOS or Windows terminal:

```sh
uname -s
test -f /sys/fs/cgroup/cgroup.controllers
id -nG
docker info --format '{{.OSType}}'
docker compose version
dotnet --version
stat -c '%g' /var/run/docker.sock
```

Fish:

```fish
bash -c 'uname -s
test -f /sys/fs/cgroup/cgroup.controllers
id -nG
docker info --format \'{{.OSType}}\'
docker compose version
dotnet --version
stat -c \'%g\' /var/run/docker.sock'
```

The outputs must include `Linux`, `docker` in the group list, `linux`, and a
.NET `10.x` SDK version. If `docker info` reports permission denied, the numeric
socket GID from `stat` alone does not prove that the current shell belongs to
that group. Check `stat -c '%G %g %a' /var/run/docker.sock` and
`getent group docker`. If your user is missing from the latter, run
`sudo usermod -aG docker "$USER"` in the VM. Exit every VM shell and reconnect
from macOS. Lima's SSH configuration can reuse a persistent master connection
with the old group list. If the new shell still lacks `docker`, run
`ssh -F ~/.lima/openparrot/ssh.config -O stop lima-openparrot` on the **Mac**,
then open a new VM shell. This stops reuse of the old SSH connection without
stopping the VM. If the group is still missing, stop and start the Lima VM. If
the Docker service is inactive, start it with
`sudo systemctl start docker` in the VM. See
[Docker's post-installation steps](https://docs.docker.com/engine/install/linux-postinstall/).
The numeric `stat` result belongs in `OPENPARROT_DOCKER_SOCKET_GID` in the VM's
`docker/.env.local`. A macOS `stat -f '%g'` value does not describe this daemon.

Use the [source-stack setup](README.md) for local secrets, PKI, JWT
keys, UID 10001 runtime directories, Compose validation, and startup. The
source-stack commands also run in the VM. Keep the two Docker daemons separate.

## 3. Open VS Code and Codex

Install VS Code, its Remote SSH extension, and the Dev Containers extension on
your workstation. Connect to the VM with **Remote SSH** and open the
`openparrot-backend` folder on the VM. The default workflow is to use the VM
terminal in that remote VS Code window for builds and tests. Install the Codex
extension in the remote window and sign in there.

For the optional editor container, run **Dev Containers: Reopen in Container**
from the remote VS Code window. The checked-in
[`../.devcontainer/devcontainer.json`](../.devcontainer/devcontainer.json)
installs .NET 10 tooling and requests the C# and Codex extensions. If VS Code
shows **Install in Dev Container** for Codex, select it and sign in in that
window. Codex then sees the checkout and tools inside the editor container;
it does not gain access to the Docker daemon. The Codex terminal command
can also run there if you install the Codex CLI separately. Containerized
Codex may need additional Linux sandbox capabilities; see the
[official Codex Dev Container guidance](https://learn.chatgpt.com/docs/agent-approvals-security#run-codex-in-dev-containers).

After opening the Dev Container, verify the editor toolchain in its terminal:

```sh
dotnet --info
dotnet build services/OpenParrot.slnx
```

Fish:

```fish
bash -c 'dotnet --info
dotnet build services/OpenParrot.slnx'
```

This build may download NuGet packages on first use. To run host-side commands,
open the checkout again in a Remote SSH window.

## 4. Run and test on the Linux host

For the Lima example, use `cd ~/openparrotai/openparrot-backend` in a **VM
terminal** before running the commands below. Check that `test -w .` succeeds:
a path under `/Users/...` can be a read-only macOS mount rather than the VM's
writable Linux checkout. Keep `docker/.env.local` in that Linux checkout.
Start the stack only after completing [the source-stack setup](README.md),
including certificates, JWT keys, and active runtime directories:

```sh
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml config --quiet
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml up --build
```

Fish:

```fish
bash -c 'docker compose --env-file docker/.env.local -f docker/compose.local-source.yml config --quiet
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml up --build'
```

After checking the source stack, stop it before starting the disposable
end-to-end suite: both stacks use fixed container names. Then run the full
.NET/PostgreSQL suite and the Compose-based smoke suite in a VM terminal. The
smoke suite starts and removes its own test stack:

```sh
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml down
dotnet test services/OpenParrot.slnx
make -C testing doctor
make -C testing run RUN=smoke
```

Fish:

```fish
bash -c 'docker compose --env-file docker/.env.local -f docker/compose.local-source.yml down
dotnet test services/OpenParrot.slnx
make -C testing doctor
make -C testing run RUN=smoke'
```

See [end-to-end testing](../testing/README.md) for other run profiles and the
isolated Egress security fixture. The VM needs enough resources for the
end-to-end stack or the PostgreSQL 18 test container used by the full .NET suite.

The source stack binds HTTP to VM loopback. In VS Code's Remote SSH window,
forward port **8080** in the Ports view and check
`http://localhost:8080/healthz` for HTTP 200 on your workstation. The root URL
returns HTTP 404 because this Compose file does not run the website.
Alternatively, create an SSH tunnel from a local terminal:

```sh
ssh -L 8080:127.0.0.1:8080 lima-openparrot
```

Fish:

```fish
bash -c 'ssh -L 8080:127.0.0.1:8080 lima-openparrot'
```

For another Linux host, replace `lima-openparrot` with its SSH host. Keep the
tunnel open while using the backend or desktop app. The connection
does not require a public VM port 8080. Do not run a second copy of the source
stack from the Dev Container.
