# Build the Traefik gateway image

The gateway image packages the unchanged official Traefik 3.7.19 Linux binary
for AMD64 and ARM64. Its final stage uses `FROM scratch`: only Traefik,
Mozilla CA certificates, timezone data and original dependency notices are
included. There is no shell or package manager. Diagnostic commands run from
outside the container. The image runs as UID 65532, GID 10001.

## Requirements

Use Python 3.11 or newer, Go 1.26 or newer, OpenSSL, Docker with Buildx and
Trivy 0.77.0 or newer. The builder must support OCI exports and both Linux
architectures; Docker's containerd image store or an OCI-capable Buildx builder
is required. Cross-platform execution needs native workers or configured
emulation. The checks actually execute both binaries; merely advertising a
platform is insufficient.

Builds fetch public inputs without registry credentials. They use the exact
URLs, versions, sizes and SHA-256 values in `inputs.lock.json`. Existing cached
files with different bytes fail verification. Alpine is used only in the
materials stage, installing the supplied, hash-checked APKs without network
access. Neither Alpine nor its tools become part of the final image.

## Prepare and inspect a local candidate

From the repository root, choose a new output directory and a reusable cache:

```bash
python3 scripts/publication/traefik_image.py prepare --output /tmp/traefik-candidate --cache /tmp/traefik-cache
python3 scripts/publication/traefik_image.py plan --candidate /tmp/traefik-candidate
```

Fish:

```fish
python3 scripts/publication/traefik_image.py prepare --output /tmp/traefik-candidate --cache /tmp/traefik-cache
python3 scripts/publication/traefik_image.py plan --candidate /tmp/traefik-candidate
```

`prepare` verifies static ELF architecture and embedded Go build metadata,
collects original notices and complete module sources using the checksums
embedded in the official binary, and builds both images without pushing them.
It creates a multi-platform OCI layout, original per-platform archives,
CycloneDX SBOMs, Trivy reports and executed runtime probes. TLS, internal mTLS,
configuration reload and ACME storage are tested in a separate internal Docker
network with disposable test certificates and a separate volume. Running
installations and their certificate volumes are not used.

`plan` works offline. It checks the selected image graph, unchanged recipe and
candidate files, complete Go inventories and matching runtime evidence. Reports
must be at most 24 hours old and have no High/Critical findings. The result
identifies the exact candidate and multi-platform image SHA-256. Preparation
fails if required tools, sources, notices, packages or evidence are unavailable.

## Licenses and maintenance

Original notices are inside `/usr/share/licenses/traefik/` and in
`original-notices.tar.gz`. `corresponding-sources.tar.gz` includes the official
Traefik source archive, exact external Go module sources and certificate/timezone
sources. Keep these materials with the binaries. The image is not wholly covered
by the OpenParrot MIT license; its aggregate license metadata is `NOASSERTION`.

Security fixes inside Traefik require a new official binary release. Changing
the container around an old binary does not repair its embedded Go dependencies.
CA certificates and timezone data also need reviewed updates. Update the input
lock and recipe together, use a new revision tag, then repeat both architecture
checks. A local build never updates the default deployment pin automatically.

Deployments retain `/etc/traefik/dynamic`, `/certs` and `/letsencrypt/acme.json`,
with UID/GID 65532:10001 and existing ACME permissions. Use a verified deployment
bundle and recreate Traefik after an image update. No database migration is needed.

## Regression check

Run the dependency guard from the repository root before changing deployment or
workflow inputs. It rejects the retired registry, mirror and helper references
in executable inputs. Deliberate negative unit tests remain allowed.

```bash
python3 scripts/publication/check_traefik_dependencies.py
```

Fish:

```fish
python3 scripts/publication/check_traefik_dependencies.py
```
