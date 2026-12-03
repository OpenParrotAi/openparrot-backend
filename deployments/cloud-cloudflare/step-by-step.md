# Public Cloud Deployment With Cloudflare DNS

Traefik uses our public Scratch image on GHCR. No registry login is required.

This scenario runs the hardened mTLS stack behind Traefik and obtains public certificates with a Cloudflare DNS-01 challenge.

Public backend release images can be pulled without a registry login. If you explicitly configure a private registry, sign in to it with `docker login REGISTRY_HOST` before pulling.

[Shared installation checks and recovery](../common/operations/cloud-installation.md)
cover Ubuntu/Docker, SCP imports, Website startup and ACME permissions for both providers.

1. Point the desired application hostname at the Docker host and create a scoped Cloudflare token that may edit DNS records for that zone.
2. Initialize the deployment:

   ```bash
   ./openparrot cloud-cloudflare init
   ```

   Fish:

   ```fish
   ./openparrot cloud-cloudflare init
   ```

3. Edit `cloud-cloudflare/.env` and set:

   - `OPENPARROT_PUBLIC_HOST`
   - optional `OPENPARROT_WEBSITE_HOST` and `OPENPARROT_WEBSITE_WWW_HOST`
   - `OPENPARROT_TLS_ACME_EMAIL`
   - `CLOUDFLARE_DNS_API_TOKEN`
   - `OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL`
   - Every backend `OPENPARROT_*_IMAGE` placeholder: replace it with its complete immutable `name@sha256:<digest>` reference from the matching verified release bundle. Do not use a tag or a digest from another release.
   - `OPENPARROT_WEBSITE_IMAGE`: a digest or a tag such as `openparrot.ai/openparrot-website:latest`; a later pull can change the tagged image.

4. Provision permissions, validate, pull, and start:

   ```bash
   sudo ./openparrot cloud-cloudflare provision-permissions
   ./openparrot cloud-cloudflare validate
   ./openparrot cloud-cloudflare pull
   ./openparrot cloud-cloudflare up --wait --wait-timeout 300
   ./openparrot cloud-cloudflare status
   ```

   Fish:

   ```fish
   sudo ./openparrot cloud-cloudflare provision-permissions
   ./openparrot cloud-cloudflare validate
   ./openparrot cloud-cloudflare pull
   ./openparrot cloud-cloudflare up --wait --wait-timeout 300
   ./openparrot cloud-cloudflare status
   ```

5. Confirm `https://<public-host>/healthz`, point the matching Tauri desktop app 0.9.0 at that origin, complete the first administrator login, change the account password, replace the bootstrap value in `.env` with a new high-entropy disabled value, and run `./openparrot cloud-cloudflare smoke`.

Preserve the generated `certs/`, runtime folders, PostgreSQL volume, and `traefik-acme` volume. On ZimaOS, keep this repository on persistent storage and use the same helper over SSH; do not use ephemeral app storage for `data`, `workspace`, or certificates.

See [backup and restore](../common/operations/backup-and-restore.md).
