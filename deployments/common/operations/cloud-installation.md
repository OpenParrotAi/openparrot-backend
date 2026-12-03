# Cloud installation checks and recovery

These checks apply to **cloud-namecheap and cloud-cloudflare**. Run commands
from the deployment bundle directory. Replace `<scenario>` with your provider's
scenario. Configure `.env` before provisioning permissions. Use the local system
Docker daemon for Compose.

## Images transferred with SCP

For reliable digest-preserving transfer of the nine published backend images
during testing, use [transfer-images over SSH](image-transfer.md). It creates a
private server registry and leaves application configuration and activation manual.

An archive loaded with `docker image load --input openparrot-images.tar` populates
the ordinary Docker daemon. Export tagged references for the exact
release using `docker image save --output openparrot-images.tar <release-image-tags>`,
copy with `scp openparrot-images.tar root@<target>:/root/`, and load on the target.
Include all Compose images, including Website, Traefik and PostgreSQL,
for an installation without registry access. Both hosts need compatible CPU
architectures. Check every backend `name@sha256:...` from `.env` using
`docker image inspect`; tags or matching short IDs alone are insufficient.
Digest preservation across save/load depends on the Docker image store. If an
exact reference cannot be inspected after import, use a compatible image store
or pull the pinned image; do not replace the backend digest with a tag.

After importing all pinned images, run `up`. Skip `pull` for an offline installation.

## Website tags and Nginx startup

`OPENPARROT_WEBSITE_IMAGE=openparrot.ai/openparrot-website:latest` is accepted in
both cloud scenarios. A later pull may change that image; use an immutable digest
for reproducible deployments. Explicit Website digests are validated, and
backend digest requirements still apply.

The Website image must serve port 8080 as UID 101. The common Compose file now
provides bounded tmpfs mounts for `/var/cache/nginx` and `/run`, in addition to
`/tmp`, so standard Nginx cache/PID paths work with a read-only root filesystem.
For `website is unhealthy`, inspect `./openparrot <scenario> logs --tail 100
openparrotai-website` and check its port and startup errors. Do not make the
container root or disable its health check to hide a startup failure.

## ACME storage and TLS alerts

For both providers, `sudo ./openparrot <scenario> provision-permissions` creates
the Compose-resolved ACME volume if needed, sets its directory to
`65532:10001` / `0700` and creates or repairs `acme.json` as
`65532:10001` / `0600`. Existing accounts and certificates are preserved. Only
local Docker volumes without driver options are supported; unsafe links and
special files are rejected. No image download is needed for provisioning.
`validate` checks the volume and, when run as root, its permissions. For a normal
operator, `up` checks access as Traefik's UID using Python from the already loaded,
release-pinned Egress image before starting services. The Traefik Hardened Image
has no shell. The check runs without network access or service credentials and
preserves the existing account and certificates.

Only the Website router requests the certificate for the application, Website
and WWW hostnames; the API routers use the same certificate. This avoids
overlapping DNS-01 challenges for the application hostname. All configured
hostnames must be covered by the provider's DNS permissions. In Cloudflare's
`.env`, use `CLOUDFLARE_DNS_API_TOKEN`; Compose maps it to `CF_DNS_API_TOKEN` for
Traefik. Namecheap requires API access and the server's public IP on its allowlist.

For `SSL_ERROR_UNRECOGNIZED_NAME_ALERT`, inspect `./openparrot <scenario> logs
--tail 100 traefik`. `open /letsencrypt/acme.json: permission denied` means the
resolver could not load its storage. Rerun `provision-permissions` and restart
Traefik after successful validation. DNS `NXDOMAIN`, authorization or propagation
errors require checking the provider configuration and authoritative DNS.
Keep strict SNI enabled and preserve the ACME volume; deleting it loses account
and certificate state and can cause unnecessary issuance attempts. Verify each
hostname with `curl --fail https://<host>/` (application health: `/healthz`)
without disabling TLS verification. See
[Traefik's ACME documentation](https://doc.traefik.io/traefik/reference/install-configuration/tls/certificate-resolvers/acme/).
