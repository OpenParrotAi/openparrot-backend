# Fixed runtime base materials

This directory retains the reviewed Microsoft base and Ubuntu APT/libapt repair
recipe. `package.lock.json` records the exact previously reviewed AMD64/ARM64
manifest/configuration digests and the compact multi-platform index. Rebuilding
must match these identities; changing an expectation is a separate review.
The package target is `ghcr.io/openparrotai/openparrot-dotnet-runtime-base`.
Service Dockerfiles consume this fixed public runtime package directly; ordinary
product builds do not rebuild the repair recipe.

Use two independent OCI builds for each architecture. Emulated AMD64 on Docker
Desktop can introduce empty Rosetta cache directories and therefore does not
substitute for the native AMD64 comparison. Do not edit the recipe or discard
filesystem differences merely to obtain a matching hash.

The native build check requires an isolated rootless AMD64 daemon using the
containerd image store. It first exports a tiny scratch image with a fixed COPY
payload and verifies its complete OCI graph and payload without running the
probe image. A failed export or mismatched payload stops before either runtime
build. No additional BuildKit image is needed; the existing Docker driver is
retained. Both subsequent runtime builds must still match the locked identities.

The native checker preserves `amd64-N.raw.tar` and creates a separate
`amd64-N.tar`. Before encoding, it verifies the locked configuration and the
uncompressed digest of every layer. Only layers 6 and 7 are encoded using the
approved `klauspost/compress/gzip` 1.20.3, level 6 and Gzip time 0. File bytes,
base layers and configuration stay unchanged; the final blobs and manifest must
match the original package lock. Both independent raw manifests must also agree.
No old reference blob is substituted into the generated output.

`encoding.lock.json` pins the encoder executable and official Go 1.26.10 Linux
AMD64 SDK. Preparation uses temporary SDK/module/cache directories, verifies the
archive SHA-256, uses read-only Go module checksums with the public Go checksum
database, runs the Go tests and requires a current binary scan with a recognized
Go/compressor inventory and no High/Critical findings. It installs no global tool.
The build-only dependency notice is beside its source in `scripts/publication/runtime-encoder`.

To prepare and check the encoder on Linux AMD64:

```bash
python3 scripts/publication/prepare_runtime_encoder.py --output encoder-tools
```

Fish:

```fish
python3 scripts/publication/prepare_runtime_encoder.py --output encoder-tools
```

An optional `--archive` accepts a cached SDK file only with the same fixed size
and checksum. Output directories must be new. Native checks prepare the encoder
automatically after the tiny export probe and retain build/scan receipts beside
the raw and encoded build evidence.

To assemble only the reviewed blobs into a new local OCI layout:

```bash
python3 scripts/publication/runtime_base.py stage --amd64-repeat amd64-1.tar amd64-2.tar --arm64-repeat arm64-1.tar arm64-2.tar --output runtime-layout
```

Fish:

```fish
python3 scripts/publication/runtime_base.py stage --amd64-repeat amd64-1.tar amd64-2.tar --arm64-repeat arm64-1.tar arm64-2.tar --output runtime-layout
```

The input archives are never extracted into the project. Duplicate names, links,
path escapes, altered platform/configuration/layer bytes and unexpected staged
blobs fail verification. The index is assembled in the previously reviewed compact
serialization; image manifest, configuration and layer bytes are unchanged.

Keep the original `runtime-base-amd64.cdx.json` / `runtime-base-arm64.cdx.json`
inventories and their matching `.trivy.json` reports. Reports must include the
exact configuration ID, all 97 OS packages and no High/Critical finding. Both
reports and `trivy-db-metadata.json` must be no older than 24 hours. Keep executed
`.probe.json` records for both architectures, identifying UID 1654, .NET/ASP.NET
10.0.16, the two repaired package versions and the isolated run settings.

The existing exact-package source and notice gate applies to this image too.
After it succeeds, package this one image's receipt without inventing receipts
for the nine products:

```bash
python3 scripts/publication/package_image_sources.py runtime-assets source-cache --profile runtime-base
```

Fish:

```fish
python3 scripts/publication/package_image_sources.py runtime-assets source-cache --profile runtime-base
```

This creates `runtime-base-corresponding-sources.tar.gz`; the default `products`
profile still requires all nine product receipts. Include the original copyright
and standard-license materials, the supplement receipt and source receipt with
the archive. Their upstream package licenses remain applicable; the runtime image
is not described as wholly covered by the OpenParrot MIT license.

`runtime_base.py seal` binds a layout and the complete evidence directory to a
full reviewed source revision. `runtime_base.py plan` verifies the sealed files
entirely offline and reports the candidate SHA-256 and fixed destination. It
reconstructs source/license evidence offline from the shipped source archive.
Missing sources, changed notices, stale scans or changed evidence block it.
`runtime_base.py pin-plan` reports exact proposed changes from either the original
Microsoft runtime/SDK pair or the previous fixed public runtime package to the
reviewed package lock. Fully applied pins produce no changes. A public runtime
refresh preserves the reviewed SDK pin. Mixed, partial or unreviewed pins are
rejected. The command never edits files; SDK security and
product compatibility must still be checked for the actual source revision.

`runtime_base.py scan-input` creates a single-architecture Trivy input from the
fully verified layout. This prevents accidental selection of the first image in
a nested multi-platform index. The exact scan configuration ID is still required.

Complete sources, original notices, SBOMs, scans and the candidate receipt are
also bound into a separate immutable OCI evidence artifact in the same package.
The offline plan reports its digest; neither artifact uses a mutable tag.

The `build-native` entry point requires the explicitly validated disposable
rootless AMD64 build environment. It refuses physical daemons, rootful Docker,
wrong CPU/memory limits and an unpinned or dirty source checkout.
