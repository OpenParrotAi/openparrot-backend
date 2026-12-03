# Build the backend locally

The [shared overview with decision diagrams](../docs/deployment/backend-delivery.md) explains local builds, image transfer, installation and updates.

Install Docker with Compose and configure a host-owned secret file from
`.env.local.example`. Follow the JWT and local security setup described in
[the deployment guide](../deployments/home/step-by-step.md); the source stack
expects its JWT files under `docker/jwt`. Start the API-only source stack from
the repository root:

Traefik uses our public, digest-pinned Scratch image `ghcr.io/openparrotai/traefik`. No registry login is required. See [building Traefik locally](traefik-image/README.md).

```bash
python3 scripts/publication/local_source.py --env-file /path/to/local.env -- up --build
```

Fish:

```fish
python3 scripts/publication/local_source.py --env-file /path/to/local.env -- up --build
```

The helper removes the website and its dependency before building. It does not
require a sibling repository. API requests go through Connect on the configured
local HTTP port. For production, use the secure `home` release deployment bundle
with TLS and immutable public image digests, described in [DOWNLOADS.md](../DOWNLOADS.md).
Backend source builds use the digest-pinned public package
`ghcr.io/openparrotai/openparrot-dotnet-runtime-base` for .NET/ASP.NET
10.0.15 and the fixed SDK declared in the Dockerfiles. The runtime package can
be pulled without a registry login. Keep the shared Dockerfile, all nine image
specifications and standalone Dockerfiles on the same reviewed base pins.
Runtime licenses are package-specific: retain its original SBOM, notices and
corresponding sources. An unknown aggregate license label never exempts this
runtime from image scanning. Updating these source-build defaults does not
update an existing installation; rebuild and redeploy the affected services.

The original SBOMs, license notices and corresponding sources for this runtime
are available in the immutable OCI artifact
`ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:70a252f1c3a9f79d953875b5d23a6931c3d7049b0d6ce44cfc5594314374da62`.
