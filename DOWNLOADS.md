# Downloads, installation and local builds

Download the deployment bundle and catalog for the intended version from [GitHub Releases](https://github.com/OpenParrotAi/openparrot-backend/releases). The nine backend images use immutable GHCR digests. The images can be downloaded without registry authentication.

## Verify downloads

Download all release assets into an empty directory. `SHA256SUMS` lists uploaded files; GitHub's automatically offered Source code archives are not included. On Linux:

```bash
sha256sum -c SHA256SUMS
```

Fish:

```fish
sha256sum -c SHA256SUMS
```


On macOS use `shasum -a 256 -c SHA256SUMS`. Compare individual downloads with their corresponding entries; missing other files are not a successful full-list check. Checksums are not digital publisher signatures.

### Verify only the deployment bundle on Linux

Download `openparrot-deployment-VERSION.tar.gz` and `SHA256SUMS` from the same release into an empty directory. Replace `VERSION` with that release's version.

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

After the archive reports **OK**, run the following in the same shell to extract it into a new installation directory and enter the bundle:

```sh
mkdir openparrot-local && tar -xzf "$BACKEND_ARCHIVE" -C openparrot-local && cd openparrot-local/openparrot
```

### Release assets

| File | Purpose |
|---|---|
| `openparrot-deployment-<version>.tar.gz` | Installation bundle with CLI, profiles, managed-file inventory and image digests |
| `openparrot-deployment-release.json` | Version, archive name, size, SHA-256 and compatibility |
| `backend-images.lock.json` | Exact nine GHCR references and the public source revision |
| `backend-source.tar.gz` | Source from the public version tag |
| `third-party-licenses.tar.gz` | License materials including LICENSE and NOTICE |
| `*-amd64.cdx.json`, `*-arm64.cdx.json` | Container software bills of materials; additional source archives may be included |

## Install and update

Extract the verified bundle into an empty directory. Use the `home` profile, which needs no private website. Follow the included `home/step-by-step.md` or the [Home guide](deployments/home/step-by-step.md).

```bash
cd openparrot
./openparrot home init
# Configure hostname, users and TLS in home/.env before continuing.
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up
./openparrot home smoke --health-only
```

Fish:

```fish
cd openparrot
./openparrot home init
# Configure hostname, users and TLS in home/.env before continuing.
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up
./openparrot home smoke --health-only
```


The release bundle contains final GHCR digests in `common/backend-images.lock.json`. Unpopulated source defaults are not a released deployment. The nine images at `ghcr.io/openparrotai/openparrot-<service>` support amd64 and arm64 and require no registry login. Report unavailable public images to release maintainers.

Before updating, run `./openparrot home update --check` and follow the [update guide](deployments/common/operations/guided-updates.md), including a verified backup. Supported source versions and migrations vary by release; use the release catalog and deployment notes.

## Build from public source

For your own builds, install Git, Python >=3.11, .NET 10 and Docker with Compose. Create a private environment file from `docker/.env.local.example` and complete JWT/security initialization using the [Docker guide](docker/README.md):

```bash
python3 scripts/publication/local_source.py --env-file /path/to/local.env -- up --build
```

Fish:

```fish
python3 scripts/publication/local_source.py --env-file /path/to/local.env -- up --build
```


The helper removes the website service, dependency and monitoring entry before building. Ingress serves Connect API routes without a landing page. Your own builds are not official release artifacts.

OpenParrotAI is [MIT licensed](LICENSE), Copyright (c) 2026 Jens Thirmeyer; commercial use is permitted. Dependencies retain their licenses. Keep license materials and observe [corresponding-source requirements for redistributed dependencies](third-party/README.md).
