# Private Home-Network Deployment

Traefik uses our public Scratch image on GHCR. No registry login is required.

This scenario uses internal service mTLS and a local ingress CA. It requires no public domain or ACME provider and should be reached only over the LAN or a VPN such as WireGuard or Tailscale.

Public backend release images can be pulled without a registry login. If you explicitly configure a private registry, sign in to it with `docker login REGISTRY_HOST` before pulling.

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

1. Initialize the environment and both certificate hierarchies:

   ```bash
   ./openparrot home init
   ```

   Fish:

   ```fish
   ./openparrot home init
   ```

   Fish:

   ```fish
   ./openparrot home init
   ```

2. Edit `home/.env`:

   - Set the administrator email. If you change `OPENPARROT_HOME_HOSTNAME` or add `OPENPARROT_HOME_CERT_IP`, remove the not-yet-deployed `home/certs/public` directory and rerun `init` so the certificate matches; never do this casually on an established deployment.
   - Replace every listed `OPENPARROT_*_IMAGE` placeholder, with its complete immutable `name@sha256:<digest>` reference from the matching verified release bundle. The Home scenario does not deploy the Website service. Do not use a tag or a digest from another release.
   - For an existing Home `.env`, remove `openparrotai-website` from `OPENPARROT_MONITOR_EXPECTED_SERVICES`. An existing `OPENPARROT_WEBSITE_IMAGE` entry is ignored and can be removed.
   - Do not retain `OPENPARROT_IDENTITY_JWT_SIGNING_KEY`. Older deployments
     should use `migrate-authorities` from the parent README during a maintenance
     window; it replaces the retired symmetric setting with the JWKS bundle.
3. Make the hostname resolve to the Docker host.
4. Install `home/certs/public/openparrot-home-ca.crt` as a trusted root on every client device.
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

7. Point Tauri desktop app 0.9.0 at `https://openparrot.home.arpa`, change the account password, create a second administrator and replace the bootstrap value in `.env` with a new high-entropy disabled value. Configure an agent and send it a first message in the app. The [deployment tool guide](../common/operations/openparrot-cli.md) describes the full command-line test with a user token.

Do not forward ports 80 or 443 from the public internet. On ZimaOS, copy this whole deployment repository to persistent storage and run the same commands over SSH; the Compose UI may also import `common/compose/secure.yml` followed by `home/compose.yml`, using `home/.env` and `home` as the project directory.

See [backup and restore](../common/operations/backup-and-restore.md) before storing important data.
