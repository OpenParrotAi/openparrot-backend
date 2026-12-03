#!/usr/bin/env bash

set -Eeuo pipefail

script_dir=$(CDPATH='' cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repo_root=$(CDPATH='' cd -- "$script_dir/.." && pwd)
# shellcheck source=image-specs.sh
source "$script_dir/image-specs.sh"

registry=${OPENPARROT_REGISTRY:?OPENPARROT_REGISTRY is required}
owner=${OPENPARROT_REGISTRY_OWNER:?OPENPARROT_REGISTRY_OWNER is required}
prefix=${OPENPARROT_IMAGE_PREFIX:?OPENPARROT_IMAGE_PREFIX is required}
source_sha=${GITEA_SHA:?GITEA_SHA is required}
candidate_lock=${OPENPARROT_CANDIDATE_LOCK_FILE:-candidate-images.json}

fail() {
    echo "publish-candidate-images: $*" >&2
    exit 1
}

[[ $source_sha =~ ^[0-9a-f]{40}$ ]] || fail "GITEA_SHA must be a full lowercase Git SHA"
command -v docker >/dev/null 2>&1 || fail "Docker is required to publish images"
command -v python3 >/dev/null 2>&1 || fail "Python 3 is required to create the candidate lock"
docker buildx version >/dev/null

digest_lines=$(mktemp "${TMPDIR:-/tmp}/openparrot-candidate-digests.XXXXXX")
cleanup() {
    rm -f -- "$digest_lines"
}
trap cleanup EXIT INT TERM

docker run --privileged --rm \
    docker.io/tonistiigi/binfmt:qemu-v10.2.3-68@sha256:400a4873b838d1b89194d982c45e5fb3cda4593fbfd7e08a02e76b03b21166f0 \
    --install amd64,arm64

builder_platforms=$(docker buildx inspect --bootstrap)
case "$builder_platforms" in
    *linux/amd64*linux/arm64*|*linux/arm64*linux/amd64*) ;;
    *) fail "Buildx builder does not support linux/amd64 and linux/arm64" ;;
esac

[[ -n ${OPENPARROT_REGISTRY_TOKEN:-} ]] || fail "OPENPARROT_REGISTRY_TOKEN is required"
printf '%s' "$OPENPARROT_REGISTRY_TOKEN" \
    | docker login "$registry" --username "$owner" --password-stdin

cache_ref="$registry/$owner/$prefix-build-cache:candidate"
declare -a cache_from=()
if docker buildx imagetools inspect "$cache_ref" >/dev/null 2>&1; then
    cache_from=(--cache-from "type=registry,ref=$cache_ref")
fi

publish_candidate() {
    local image_name=$1
    local dockerfile=$2
    shift 2

    local candidate_ref="$registry/$owner/$prefix-$image_name:candidate-$source_sha"
    local iid_file
    local digest
    iid_file=$(mktemp "${TMPDIR:-/tmp}/openparrot-candidate-${image_name}.XXXXXX")

    docker buildx build \
        --file "$dockerfile" \
        --tag "$candidate_ref" \
        --platform linux/amd64,linux/arm64 \
        --provenance=true \
        --sbom=true \
        --cache-to "type=registry,ref=$cache_ref,mode=max" \
        ${cache_from[@]+"${cache_from[@]}"} \
        --iidfile "$iid_file" \
        --push \
        "$@" \
        .
    digest=$(<"$iid_file")
    rm -f -- "$iid_file"
    case "$digest" in
        sha256:????????????????????????????????????????????????????????????????) ;;
        *) fail "invalid manifest digest for $image_name" ;;
    esac
    printf '%s=%s@%s\n' \
        "$image_name" "$registry/$owner/$prefix-$image_name" "$digest" \
        >>"$digest_lines"
}

cd "$repo_root"
while IFS= read -r image_name; do
    echo "Publishing candidate $image_name"
    openparrot_apply_image_spec "$image_name" publish_candidate
done < <(openparrot_image_names)

python3 testing/runner/candidate_lock.py \
    --create-from-digests "$digest_lines" \
    --source-revision "$source_sha" \
    --output "$candidate_lock"

echo "Published the immutable candidate set and wrote $candidate_lock."
