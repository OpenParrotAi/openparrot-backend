# Private Home-Network Deployment

Traefik uses our public Scratch image on GHCR. No registry login is required.

This scenario uses internal service mTLS and a local ingress CA. It requires no public domain or ACME provider and should be reached only over the LAN or a VPN such as WireGuard or Tailscale.

Public backend release images can be pulled without a registry login. If you explicitly configure a private registry, sign in to it with `docker login REGISTRY_HOST` before pulling.

## Prepare a fresh installation

This example uses Ubuntu or Debian with the app and backend on the same computer. Ports 80 and 443 must be available. For an existing installation, use the [guided update instructions](../common/operations/guided-updates.md).

Install Docker Engine and the Compose v2 plugin for [Ubuntu](https://docs.docker.com/engine/install/ubuntu/) or [Debian](https://docs.docker.com/engine/install/debian/). Your regular operator account needs access to the Docker daemon. Install the helper programs and check Docker:

```sh
sudo apt update
sudo apt install bash ca-certificates coreutils curl openssl python3 tar
sudo systemctl enable --now docker.service
docker version
docker compose version
```

[Download, verify and extract the deployment bundle](../../DOWNLOADS.md#verify-only-the-deployment-bundle-on-linux). Run the setup commands from the extracted `openparrot` directory.

## Website-free Home stack

Home is API-only: it does not route to or start `openparrotai-website`.
`home/compose.yml` disables Website with a Compose profile, while the shared
Traefik definition depends only on Connect. Keep these versioned files from the
same release when updating an existing deployment:

- `openparrot`
- `common/compose/secure.yml`
- `home/compose.yml`
- `home/defaults/traefik.yml`

Do not restore a Website dependency in the shared Traefik service. Cloud scenarios add that dependency in their own Compose overlays. After updating the files, run `./openparrot home init` to regenerate `home/traefik/traefik.yml`; `init` preserves the existing `.env` and policy contents, and sets `home/openparrot-policy.json` to mode `0644`. Do not add secrets to that policy file. It also sets `common/postgres-init/` and its initialization script to mode `0755` so the non-root PostgreSQL image can read its read-only mount.

## Configure and start the backend

1. Initialize the environment and both certificate hierarchies:

   ```bash
   ./openparrot home init
   ```

   Fish:

   ```fish
   ./openparrot home init
   ```

2. Edit `home/.env`:

   - Set `OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL` to your administrator email. `init` generates passwords, JWT keys and certificates. Keep `.env` private and use the generated `OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_PASSWORD` for your first sign-in.
   - Keep `OPENPARROT_HOME_HOSTNAME=openparrot.home.arpa` for this example. If you change `OPENPARROT_HOME_HOSTNAME` or add `OPENPARROT_HOME_CERT_IP` before the first deployment, remove the generated `home/certs/public` directory and rerun `init` so the certificate matches. For an existing deployment, follow the [PKI guide](../common/operations/internal-pki.md).
   - Replace every listed `OPENPARROT_*_IMAGE` placeholder, with its complete immutable `name@sha256:<digest>` reference from the matching verified release bundle. The Home scenario does not deploy the Website service. Do not use a tag or a digest from another release.
   - For an existing Home `.env`, remove `openparrotai-website` from `OPENPARROT_MONITOR_EXPECTED_SERVICES`. An existing `OPENPARROT_WEBSITE_IMAGE` entry is ignored and can be removed.
   - Older deployments can replace the retired `OPENPARROT_IDENTITY_JWT_SIGNING_KEY` with a JWKS bundle using [`migrate-authorities`](../common/operations/openparrot-cli.md#use-case-run-an-explicitly-required-legacy-migration) during a maintenance window.
3. Use `sudoedit /etc/hosts` to add this entry once when the app runs on the same computer. For an app on another computer, resolve the hostname to the backend's LAN address instead.

   ```text
   127.0.0.1 openparrot.home.arpa
   ```

4. Install `home/certs/public/openparrot-home-ca.crt` as a trusted root on every client device. Obtain the root CA from a deployment you control or trust. On Ubuntu or Debian, run:

   ```sh
   sudo install -m 0644 home/certs/public/openparrot-home-ca.crt \
     /usr/local/share/ca-certificates/openparrot-home-ca.crt
   sudo update-ca-certificates
   ```

   For other platforms, see the [app certificate guide](https://github.com/OpenParrotAi/openparrot-apps/blob/main/docs/usage.md#home-deployment-certificate). Fully quit and reopen the app after installing the CA.

5. Enable the ordinary Docker Engine and provision runtime permissions:

   ```sh
   sudo systemctl enable --now docker.service
   sudo ./openparrot home provision-permissions
   ```

   Fish:

   ```fish
   sudo systemctl enable --now docker.service
   sudo ./openparrot home provision-permissions
   ```

   Run `provision-permissions` on each target host before `validate`. It reads
   the numeric group ID (GID) of `/var/run/docker.sock` and automatically writes
   it to `OPENPARROT_DOCKER_SOCKET_GID` in `home/.env`. If `validate` reports a
   GID mismatch, rerun `provision-permissions`. To check the value on the target
   host, run `stat -c '%g' /var/run/docker.sock`.

   Protect the CA signing keys in offline storage. See the [internal PKI guide](../common/operations/internal-pki.md) for the signing material and runtime files.

6. Validate, pull, and start:

   ```bash
   ./openparrot home validate
   ./openparrot home pull
   ./openparrot home up
   ./openparrot home status
   ./openparrot home smoke --health-only
   ```

   Fish:

   ```fish
   ./openparrot home validate
   ./openparrot home pull
   ./openparrot home up
   ./openparrot home status
   ./openparrot home smoke --health-only
   ```

   Only `provision-permissions` above requires `sudo`; run `pull`, `up`, and
   `status` as the regular Compose operator. That account must be able to use
   the ordinary Docker daemon. `pull` loads all service images there.
   `up` starts PostgreSQL first and safely synchronizes the four restricted
   application-role passwords from `home/.env`; this also repairs a retained
   database volume after one of those configured passwords changed.

   `./openparrot home smoke --health-only` checks that Connect is reachable
   over HTTPS using `home/certs/public/openparrot-home-ca.crt`. Run it before
   configuring the first agent. Browsers and apps need the trusted root from
   step 4.

Do not forward ports 80 or 443 from the public internet. On ZimaOS, copy this whole deployment repository to persistent storage and run the same commands over SSH; the Compose UI may also import `common/compose/secure.yml` followed by `home/compose.yml`, using `home/.env` and `home` as the project directory.

## Connect the app and configure an agent

1. Install the [OpenParrotAI desktop app](https://github.com/OpenParrotAi/openparrot-apps) version supported by your backend release. Enter `https://openparrot.home.arpa` as the backend URL and sign in with the administrator email and generated bootstrap password from `home/.env`.
2. Under **Users**, create a second administrator and test its sign-in. Configure **Settings → Email accounts → Password reset sender** with an SMTP account you control. Under **Users**, request a reset for the bootstrap account, then sign out and choose **Enter reset token**. Use the emailed token to set a new password. Replace the bootstrap value in `home/.env` with a new high-entropy value that is unused as an account password and run `./openparrot home up` again. See [password reset email](../../docs/guides/email.md#system-password-reset-email).
3. Configure a provider, enable a model and create an agent that uses it. Assign the agent to your account and send a first chat message. Hosted providers may require credentials and charge for usage. Local model endpoints must be reachable from Egress. See [providers and agents](../../docs/configuration/providers-and-agents.md) and the [deployment tool guide](../common/operations/openparrot-cli.md).

See [backup and restore](../common/operations/backup-and-restore.md) before storing important data.
