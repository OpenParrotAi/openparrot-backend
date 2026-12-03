# OpenParrot — Backend

**Your AI assistants, knowledge and workflows in one workspace.**

[Website](https://www.openparrot.ai) · [Documentation](https://docs.openparrot.ai) · [Downloads](https://github.com/OpenParrotAi/openparrot-backend/releases) · [Apps](https://github.com/OpenParrotAi/openparrot-apps)

## What is OpenParrot?

OpenParrot is a self-hosted AI assistant platform. Work with different agents, organize conversations into projects, keep knowledge in your Personal Vault and automate recurring work with tasks, jobs and workflows. You choose the model providers and the integrations your backend may use.

This repository contains the **backend**: the .NET 10 services, storage integration and deployment tools that power the [desktop and mobile apps](https://github.com/OpenParrotAi/openparrot-apps). Agents and workflows run on your backend, even when an app disconnects.

## Why OpenParrot?

- **Your deployment:** operate the platform on infrastructure you control.
- **Your models:** configure local or hosted providers, models and budgets.
- **Connected knowledge:** combine conversations with your own notes and project knowledge.
- **Controlled integrations:** assign agent permissions and explicitly approve MCP tools.

Self-hosting gives you control over the deployment. Data sent to a model provider or integration is still subject to that service's handling; choose and configure them accordingly.

## Key capabilities

| Capability | What it provides |
| --- | --- |
| Agents and chats | Assigned assistants, multiple conversations and agent delegation. |
| Projects and Personal Vault | Chat organization, Markdown knowledge and pictures; project retrieval with text search or a configured embedding model. |
| Tasks, jobs and workflows | Backend execution, schedules and workflows with delegated agents and saved results. |
| Models and providers | Adapters for OpenAI, Claude, Gemini, OpenRouter, Ollama and LM Studio. |
| Skills and tools | Configured skills, built-in tools and approved MCP integrations; native external tool execution is disabled. |
| Administration | Accounts, permissions, usage, costs and service monitoring. |

## Run locally on Linux

Use the **Home profile with published images** for a fresh installation on a Linux computer. It needs no source build, public domain or website image. This example uses Ubuntu/Debian and connects the app on the same computer at **`https://openparrot.home.arpa`**.

Home also serves the local network by default. Keep it on a trusted LAN or VPN and do not forward its ports from the Internet. For another client computer, resolve the hostname to the backend's LAN address and install the CA there too. This quickstart is for a new installation; see the [update guide](deployments/common/operations/guided-updates.md) for existing data.

### 1. Prepare the host and download

Install Docker Engine with the Compose v2 plugin using the Docker installation guide for [Ubuntu](https://docs.docker.com/engine/install/ubuntu/) or [Debian](https://docs.docker.com/engine/install/debian/). Your regular operator account must be able to use the ordinary Docker daemon. Install the helper programs:

```bash
sudo apt update
sudo apt install bash ca-certificates coreutils curl openssl python3 tar
sudo systemctl enable --now docker.service
docker version
docker compose version
```

Fish:

```fish
sudo apt update
sudo apt install bash ca-certificates coreutils curl openssl python3 tar
sudo systemctl enable --now docker.service
docker version
docker compose version
```

The backend and Traefik gateway are public GHCR images and require no registry login. The gateway uses our Scratch image `ghcr.io/openparrotai/traefik`; the verified deployment bundle pins its exact digest.

Download `openparrot-deployment-VERSION.tar.gz` and `SHA256SUMS` from the **same [GitHub release](https://github.com/OpenParrotAi/openparrot-backend/releases)** into an empty download directory. Use the Bash or Fish example below and replace `VERSION` with that release's version:

```bash
BACKEND_VERSION=VERSION
BACKEND_ARCHIVE="openparrot-deployment-${BACKEND_VERSION}.tar.gz"
sha256sum --check --strict <(
  awk -v file="$BACKEND_ARCHIVE" '
    $2 == file || $2 == "*" file { print; found=1 }
    END { if (!found) exit 1 }
  ' SHA256SUMS
)
```

Fish:

```fish
set BACKEND_VERSION VERSION
set BACKEND_ARCHIVE "openparrot-deployment-$BACKEND_VERSION.tar.gz"
sha256sum --check --strict (awk -v file="$BACKEND_ARCHIVE" '
  $2 == file || $2 == "*" file { print; found=1 }
  END { if (!found) exit 1 }
' SHA256SUMS | psub)
```

Continue only if the archive reports **OK**. This checks the selected file without requiring every other release asset; checksums are not publisher signatures. See [download verification](DOWNLOADS.md).

### 2. Initialize and configure

Extract the verified archive into a new installation directory:

```bash
mkdir openparrot-local
tar -xzf "$BACKEND_ARCHIVE" -C openparrot-local
cd openparrot-local/openparrot
./openparrot home init
```

Fish:

```fish
mkdir openparrot-local
tar -xzf "$BACKEND_ARCHIVE" -C openparrot-local
cd openparrot-local/openparrot
./openparrot home init
```

Open `home/.env` in a text editor. Set **`OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL`** to your administrator email and leave **`OPENPARROT_HOME_HOSTNAME=openparrot.home.arpa`** unchanged for this example. `init` generates the bootstrap password, database passwords, JWT keys and certificates. Keep this file private; it contains your first sign-in password.

A verified release bundle already contains matching immutable backend image digests. Keep those values together. A source checkout with placeholders is not an installation bundle. If you change the hostname before deployment, follow the [Home guide](deployments/home/step-by-step.md) to regenerate its ingress certificate.

Use `sudoedit /etc/hosts` to add the following entry **once** for the same-computer example:

```text
127.0.0.1 openparrot.home.arpa
```

Trust this installation's **root CA** on the computer running the app:

```bash
sudo install -m 0644 home/certs/public/openparrot-home-ca.crt \
  /usr/local/share/ca-certificates/openparrot-home-ca.crt
sudo update-ca-certificates
```

Fish:

```fish
sudo install -m 0644 home/certs/public/openparrot-home-ca.crt \
  /usr/local/share/ca-certificates/openparrot-home-ca.crt
sudo update-ca-certificates
```

Only install a CA from a deployment you control or trust. Use the `*-ca.crt` file, not the server certificate. Other systems are covered by the [app certificate guide](https://github.com/OpenParrotAi/openparrot-apps/blob/main/docs/usage.md#home-deployment-certificate).

### 3. Start the services

From the extracted `openparrot` directory:

```bash
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up
./openparrot home status
```

Fish:

```fish
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up
./openparrot home status
```

Only `provision-permissions` needs `sudo`; run the remaining deployment commands as your Docker operator. Wait for the services to become healthy. If validation fails, correct the reported configuration before continuing. Ports 80 and 443 must be available for the default configuration. Protect the CA signing keys using the [Home](deployments/home/step-by-step.md) and [internal PKI](deployments/common/operations/internal-pki.md) guides.

### 4. Sign in and use your first agent

Install the [OpenParrot app](https://github.com/OpenParrotAi/openparrot-apps#getting-started-on-linux), fully quit and reopen it after installing the CA, and enter **`https://openparrot.home.arpa`**. This is the API address for the app; Home does not provide a browser chat interface.

1. Sign in with your email and generated `OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_PASSWORD` from `home/.env`.
2. Create a second administrator under **Users**. To change the bootstrap password through the app, first configure **Settings → Email accounts → Password reset sender** with an SMTP account you control. Request a password reset for the bootstrap user under **Users**, sign out and choose **Enter reset token** on the sign-in screen. Enter the emailed token and a new password; see [password reset email](docs/guides/email.md#system-password-reset-email). Keep the second administrator available for recovery. Replace the bootstrap password in `.env` with a new high-entropy disabled value as described in the [Home guide](deployments/home/step-by-step.md), then run `./openparrot home up` again.
3. In the desktop administration settings, configure a provider and enable a model. Hosted models require your provider credentials and may incur charges; self-hosted models must be reachable from the backend's Egress service.
4. Configure an agent with that model, assign it to your user and send a first chat message. See [providers and agents](docs/configuration/providers-and-agents.md) for local model endpoints, permissions and setup details.

Check that Connect is reachable over HTTPS:

```bash
./openparrot home smoke --health-only
```

Fish:

```fish
./openparrot home smoke --health-only
```

For the full command-line test with a signed-in user, see the [deployment tool guide](deployments/common/operations/openparrot-cli.md). Check the app conversation for the model response. For diagnostics use `./openparrot home logs`; stop the stack with `./openparrot home down`. Avoid `down -v` when you want to keep your data. Read [backup and restore](deployments/common/operations/backup-and-restore.md) before storing important information.

## Architecture

[![OpenParrot backend architecture](docs/architecture/backend-overview.en.svg)](docs/architecture/backend-overview.en.html)

[Interactive diagram (download and open locally)](docs/architecture/backend-overview.en.html) · [Editable JSON](docs/architecture/backend-overview.en.json) · [Architecture guide](docs/architecture/architecture.md)

This overview groups **Traefik / Connect** and **Identity / Settings** for readability; each remains a separate service. Connect is the external API entrypoint. Backend services use HTTPS with mutual TLS and scoped authorization. Route orchestrates work, Session keeps history, Workspace owns managed files, and PostgreSQL stores durable service state. Egress controls calls to model providers, network integrations and approved MCP servers. Only selected connections are drawn.

Monitor and its restricted Docker socket proxy provide service monitoring and are omitted from the main request flow. Internal services and PostgreSQL must not be exposed directly. See the [security overview](docs/security/backend-security.md) for boundaries and current limitations.

## Documentation

The full project documentation is at **[docs.openparrot.ai](https://docs.openparrot.ai)**. Versioned repository guides include:

- [Documentation index](docs/README.md) · [Project overview](docs/overview.md)
- [Deployment and Home setup](deployments/README.md) · [Build from source](docker/README.md)
- [Providers and agents](docs/configuration/providers-and-agents.md) · [MCP integrations](docs/configuration/mcp-servers.md)
- [Operations](docs/operations/README.md) · [Backup and restore](deployments/common/operations/backup-and-restore.md)
- [API snapshots](docs/openapi/README.md) · [Release notes](RELEASE-NOTES.md)

## Feedback and participation

Report bugs and suggest features through [GitHub Issues](https://github.com/OpenParrotAi/openparrot-backend/issues). Read the [feedback guide](CONTRIBUTING.md), including private vulnerability reporting. Pull requests are currently not accepted; you may fork, modify and redistribute the code under its license.

## License

Original project code is licensed under [MIT](LICENSE), Copyright © 2026 Jens Thirmeyer. Commercial use is permitted. Dependencies retain their own licenses; see [NOTICE](NOTICE) and the [third-party information](third-party/README.md).
