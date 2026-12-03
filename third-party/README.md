# Third-party release materials

MIT covers original OpenParrotAI code only. OpenParrotAI invokes `iproute2` as a
separate command, so that use does not place OpenParrotAI under the GPL. The
published container image nevertheless includes and redistributes the GPL-licensed
`iproute2` binary. Its own license, notices and corresponding-source requirements
therefore remain applicable to that binary. The Debian and Alpine runtime images
can introduce more packages with the same redistribution requirements.

`scripts/publication/notices.py backend` collects restored NuGet license files.
If a package supplies only an SPDX expression, place its reviewed upstream
license/copyright text in `<PackageName>-<version>/LICENSE` here. Do not replace an
upstream notice with the project's MIT copyright.

`container-sources.json` records reviewed sources for each exact versioned SBOM
package URL.
Each package entry has this form (use real upstream sources and hashes):

```json
{
  "reviewed_by": "Jens Thirmeyer",
  "archives": [
    {"url": "https://upstream.example/source.tar.gz", "sha256": "<64 lowercase hexadecimal characters>"}
  ]
}
```

Include upstream sources, distribution patches and build instructions needed for
the exact shipped binaries. Keep required copyright notices with those materials.
The mapping binds the reviewed Ubuntu package versions to their complete source
descriptors and archives. New package versions require a new exact source review.
This technical source mapping does not change package licenses or approve a
product release.

PostgreSQL is referenced as a separate upstream image and is not republished by
this repository. Its license remains applicable to its use.

Source materials retain their original archive filenames. In particular, keep a
Debian `.dsc` beside the `.orig.tar.*` and `.debian.tar.*` files it names; renaming
them to hash-only filenames breaks source extraction. Review URLs must use
HTTPS without embedded credentials, query strings or fragments, and end in a
safe archive basename (`.dsc`, `.asc`, `.tar`, common compressed tar formats,
`.diff.gz`, `.zip` or `.tgz`). Checksums remain mandatory. Existing mismatched
files and symlink destinations fail the check. The JSON inventory records
those original filenames and must accompany the source files.

For a wholly missing OS license entry, `os-license-supplements.json` supplies an
exact package/version/architecture reference to the original copyright text in
`os-notices`. The content-addressed `LicenseRef-Ubuntu-Copyright-…` identifies
that full text; it does not guess an SPDX expression for compound notices. The
referenced standard license texts are included too. All text hashes, the standard
text inventory and the exact source bundle are checked. Missing entries, changed
texts, different versions/architectures or incomplete source descriptors fail.
Source materials are mandatory for every supplemented package. Vulnerability
checks remain separate and unchanged. Original scanner SBOM bytes are retained.

The check writes `<image>-license-supplement.json` with original SBOM hashes and
`<image>-os-license-materials.tar.gz` with the original notices. For a local image
check, supply the two `<image>-amd64.cdx.json` / `<image>-arm64.cdx.json` inventories
and use `python3 scripts/publication/check_image_sources.py <image> <assets>`.
`--source-cache <directory>` can keep source files outside the output directory.

`python3 scripts/publication/package_image_sources.py <assets> <source-cache>` requires successful source
receipts for all nine products and creates `backend-corresponding-sources.tar.gz`.
Inside it, `corresponding-source/` preserves original descriptor/archive names,
including `+` and `~`; `SOURCE-MANIFEST.json` records exact hashes and package
relationships. Existing different evidence is never overwritten. Keep the
license and source archives with the binaries and verify their download hashes.
