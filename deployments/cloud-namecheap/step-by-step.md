# Public Cloud Deployment With Namecheap DNS

Traefik uses our public Scratch image on GHCR. No registry login is required.

This scenario runs the hardened mTLS stack behind Traefik and obtains public certificates with a Namecheap DNS-01 challenge.

Public backend release images can be pulled without a registry login. If you explicitly configure a private registry, sign in to it with `docker login REGISTRY_HOST` before pulling.

The Website router requests one certificate covering the application and Website
hostnames. API routers share that certificate without starting overlapping DNS
challenges. The `traefik-acme` volume must be writable by Traefik (UID:GID
`65532:10001`); its `acme.json` file must have mode `0600`. A permission error
disables the certificate resolver and prevents HTTPS from becoming available.

[Shared installation checks and recovery](../common/operations/cloud-installation.md)
cover Ubuntu/Docker, SCP imports, Website startup and ACME permissions for both providers.

1. Point the desired application hostname at the Docker host. Enable Namecheap API access and whitelist the host's public IP.
2. Initialize the deployment:

   ```bash
   ./openparrot cloud-namecheap init
   ```

   Fish:

   ```fish
   ./openparrot cloud-namecheap init
   ```

3. Edit `cloud-namecheap/.env` and set:

   - `OPENPARROT_PUBLIC_HOST`
   - optional `OPENPARROT_WEBSITE_HOST` and `OPENPARROT_WEBSITE_WWW_HOST`
   - `OPENPARROT_TLS_ACME_EMAIL`
   - `NAMECHEAP_API_USER` and `NAMECHEAP_API_KEY`
   - `OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL`
   - Every backend `OPENPARROT_*_IMAGE` placeholder: replace it with its complete immutable `name@sha256:<digest>` reference from the matching verified release bundle. Do not use a tag or a digest from another release.
   - `OPENPARROT_WEBSITE_IMAGE`: use a digest or a tag such as `openparrot.ai/openparrot-website:latest`. A later pull can change the image behind a tag.

4. Provision permissions, validate, pull, and start:

   ```bash
   sudo ./openparrot cloud-namecheap provision-permissions
   ./openparrot cloud-namecheap validate
   ./openparrot cloud-namecheap pull
   ./openparrot cloud-namecheap up --wait --wait-timeout 300
   ./openparrot cloud-namecheap status
   ./openparrot cloud-namecheap smoke --health-only
   ```

   Fish:

   ```fish
   sudo ./openparrot cloud-namecheap provision-permissions
   ./openparrot cloud-namecheap validate
   ./openparrot cloud-namecheap pull
   ./openparrot cloud-namecheap up --wait --wait-timeout 300
   ./openparrot cloud-namecheap status
   ./openparrot cloud-namecheap smoke --health-only
   ```

5. Expect `smoke health check passed: connect=200`. Point the matching desktop app at `https://<public-host>`, complete the first administrator login, change the account password and replace the bootstrap value in `.env` with a new high-entropy disabled value.

6. Configure a chat agent, assign it to your user and send a message in the app. For the optional message and audit test, follow the [CLI instructions](../common/operations/openparrot-cli.md#test-message-access). Running `./openparrot cloud-namecheap smoke` without a user token uses the integration key and can return `403` even when startup succeeded.

Preserve the generated `certs/`, runtime folders, PostgreSQL volume, and `traefik-acme` volume. On ZimaOS, keep this repository on persistent storage and use the same helper over SSH; do not use ephemeral app storage for `data`, `workspace`, or certificates.

See [backup and restore](../common/operations/backup-and-restore.md).
