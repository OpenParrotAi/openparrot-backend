#!/usr/bin/env bash
set -Eeuo pipefail

source docker/image-specs.sh
version=$(python3 -c 'import json; print(json.load(open("release.json"))["version"])')
revision=$(git rev-parse HEAD)
[[ ${GITHUB_REF:-} == "refs/tags/v$version" ]] || { echo 'Build the exact public release tag.' >&2; exit 1; }
[[ ${GITHUB_REPOSITORY:-} == OpenParrotAi/openparrot-backend ]] || exit 1
: "${GH_TOKEN:?GitHub package write token required}"
mkdir -p release-assets
work_dir=$(mktemp -d)
trap 'rm -rf -- "$work_dir"' EXIT
mkdir -p "$work_dir/sources"
export REGISTRY_AUTH_FILE="$work_dir/auth.json"
printf '%s' "$GH_TOKEN" | skopeo login --username "$GITHUB_ACTOR" --password-stdin ghcr.io

build_image() {
    local name=$1 dockerfile=$2
    shift 2
    local image="ghcr.io/openparrotai/openparrot-$name"
    local reference="$image:v$version"
    # A previous attempt may already have uploaded this immutable image. Only
    # reuse it when it identifies precisely this public source revision.
    local existing=false
    if skopeo inspect "docker://$reference" > "$work_dir/existing.json" 2>"$work_dir/inspect-error"; then
        existing=true
        python3 - "$work_dir/existing.json" "$revision" <<'PY'
import json,sys
image=json.load(open(sys.argv[1]))
if image.get('Labels',{}).get('org.opencontainers.image.revision') != sys.argv[2]:
    raise SystemExit('Existing image belongs to another revision; refusing overwrite')
PY
        skopeo copy --all "docker://$reference" "oci-archive:$work_dir/image.tar"
    else
        if ! rg -qi 'manifest unknown|name unknown|MANIFEST_UNKNOWN|NAME_UNKNOWN' "$work_dir/inspect-error"; then
            echo 'Cannot establish whether the image tag exists; refusing upload.' >&2
            exit 1
        fi
        docker buildx build --platform linux/amd64,linux/arm64 \
            --file "$dockerfile" --tag "$reference" \
            --build-arg LICENSE_DIRECTORY=THIRD-PARTY-LICENSES \
            --label "org.opencontainers.image.source=https://github.com/$GITHUB_REPOSITORY" \
            --label "org.opencontainers.image.revision=$revision" \
            --label "org.opencontainers.image.version=$version" \
            --label org.opencontainers.image.licenses=MIT \
            --provenance=false --sbom=false \
            --output "type=oci,dest=$work_dir/image.tar" "$@" .
    fi
    for platform in linux/amd64 linux/arm64; do
        arch=${platform#linux/}
        trivy image --input "$work_dir/image.tar" --platform "$platform" \
            --scanners vuln --severity HIGH,CRITICAL --exit-code 1
        trivy image --input "$work_dir/image.tar" --platform "$platform" \
            --scanners vuln,license --format cyclonedx --output "release-assets/$name-$arch.cdx.json"
    done
    # Source compliance for redistributed package binaries is checked before upload.
    python3 scripts/publication/check_image_sources.py "$name" release-assets --source-cache "$work_dir/sources"
    if [[ $existing == false ]]; then
        skopeo copy --all --preserve-digests "oci-archive:$work_dir/image.tar" "docker://$reference"
    fi
    skopeo inspect --raw "docker://$reference" > "$work_dir/manifest.json"
    digest=$(sha256sum "$work_dir/manifest.json" | cut -d ' ' -f 1)
    printf '%s@sha256:%s\n' "$image" "$digest" >> "$work_dir/images.txt"
    printf '%s\n' "$reference" >> "$work_dir/references.txt"
    rm -f "$work_dir/image.tar"
}

while IFS= read -r name; do
    openparrot_apply_image_spec "$name" build_image
done < <(openparrot_image_names)

python3 scripts/publication/package_image_sources.py release-assets "$work_dir/sources"

# First runs create private GHCR packages. Build and push the complete set, then
# report every package that an organization admin still needs to make public.
visibility_failed=0
while IFS= read -r reference; do
    if ! skopeo inspect --no-creds --raw "docker://$reference" >/dev/null; then
        echo "Anonymous GHCR pull failed: $reference" >&2
        visibility_failed=1
    fi
done < "$work_dir/references.txt"
[[ $visibility_failed == 0 ]] || {
    echo 'Set all listed GHCR packages to Public, then rerun this workflow.' >&2
    exit 1
}
python3 scripts/publication/deployment_bundle.py --images "$work_dir/images.txt" --output release-assets
