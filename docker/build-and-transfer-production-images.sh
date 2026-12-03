#!/usr/bin/env bash

set -Eeuo pipefail

script_dir=$(CDPATH='' cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repository_root=$(CDPATH='' cd -- "$script_dir/.." && pwd)
# shellcheck source=image-specs.sh
source "$script_dir/image-specs.sh"

remote=${OPENPARROT_REMOTE:-root@cloud.openparrot.ai}
platform=${OPENPARROT_TARGET_PLATFORM:-}
image_prefix=${OPENPARROT_IMAGE_PREFIX:-openparrot.ai/openparrot}
tag=${OPENPARROT_IMAGE_TAG:-latest}
dry_run=false
temporary_directory=
remote_archive=
remote_archive_uploaded=false

usage() {
    cat <<'EOF'
Build all OpenParrot production images and transfer them to a Docker host.

Usage:
  docker/build-and-transfer-production-images.sh [options]

Options:
  --remote USER@HOST       SSH destination (default: root@cloud.openparrot.ai)
  --platform PLATFORM      linux/amd64 or linux/arm64 (default: detect remotely)
  --image-prefix PREFIX    Image prefix (default: openparrot.ai/openparrot)
  --tag TAG                Image tag (default: latest)
  --dry-run                Print commands without building, connecting, or copying
  --help                   Show this help

Environment equivalents:
  OPENPARROT_REMOTE
  OPENPARROT_TARGET_PLATFORM
  OPENPARROT_IMAGE_PREFIX
  OPENPARROT_IMAGE_TAG

Dry runs do not contact the remote host, so --platform is required with --dry-run.
EOF
}

fail() {
    echo "build-and-transfer-production-images: $*" >&2
    exit 1
}

require_option_value() {
    local option=$1
    local remaining=$2
    [[ $remaining -ge 2 ]] || fail "$option requires a value"
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --remote)
            require_option_value "$1" "$#"
            remote=$2
            shift 2
            ;;
        --platform)
            require_option_value "$1" "$#"
            platform=$2
            shift 2
            ;;
        --image-prefix)
            require_option_value "$1" "$#"
            image_prefix=$2
            shift 2
            ;;
        --tag)
            require_option_value "$1" "$#"
            tag=$2
            shift 2
            ;;
        --dry-run)
            dry_run=true
            shift
            ;;
        --help|-h)
            usage
            exit 0
            ;;
        *)
            fail "unknown option: $1"
            ;;
    esac
done

[[ -n $remote && $remote != -* && $remote != *[[:space:]]* ]] || fail "--remote must be a non-empty SSH destination without whitespace"
[[ $image_prefix =~ ^[A-Za-z0-9][A-Za-z0-9._/:_-]*$ ]] || fail "--image-prefix contains unsupported characters"
[[ $tag =~ ^[A-Za-z0-9_][A-Za-z0-9_.-]*$ ]] || fail "--tag is not a valid Docker tag"

validate_platform() {
    case "$platform" in
        linux/amd64|linux/arm64) ;;
        *) fail "unsupported target platform '$platform'; expected linux/amd64 or linux/arm64" ;;
    esac
}

require_command() {
    command -v "$1" >/dev/null 2>&1 || fail "required command not found: $1"
}

print_command() {
    printf '+'
    printf ' %q' "$@"
    printf '\n'
}

run_command() {
    print_command "$@"
    "$@"
}

cleanup() {
    local status=$?
    trap - EXIT INT TERM
    if [[ $remote_archive_uploaded == true && -n $remote_archive ]]; then
        # remote_archive is generated locally from a validated Docker tag and the PID.
        # shellcheck disable=SC2029
        ssh "$remote" "rm -f -- '$remote_archive'" >/dev/null 2>&1 || true
    fi
    if [[ -n $temporary_directory && -d $temporary_directory ]]; then
        rm -rf -- "$temporary_directory"
    fi
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

if [[ $dry_run == true ]]; then
    [[ -n $platform ]] || fail "--platform is required with --dry-run because dry runs do not contact the remote host"
else
    for command_name in docker ssh scp gzip mktemp; do
        require_command "$command_name"
    done
    docker buildx version >/dev/null 2>&1 || fail "Docker Buildx is required"

    if [[ -n $platform ]]; then
        ssh "$remote" 'command -v docker >/dev/null 2>&1 && command -v gzip >/dev/null 2>&1 && docker info >/dev/null 2>&1' \
            || fail "the remote host must provide an accessible Docker daemon and gzip"
    else
        remote_architecture=$(ssh "$remote" 'command -v docker >/dev/null 2>&1 && command -v gzip >/dev/null 2>&1 && docker info >/dev/null 2>&1 && uname -m') \
            || fail "could not inspect the remote Docker host"
        case "$remote_architecture" in
            x86_64|amd64) platform=linux/amd64 ;;
            aarch64|arm64) platform=linux/arm64 ;;
            *) fail "unsupported remote architecture '$remote_architecture'; use --platform only if the Docker host supports it" ;;
        esac
    fi
fi
validate_platform

declare -a images=()

build_image() {
    local service=$1
    local dockerfile=$2
    shift 2
    local image_ref="${image_prefix}-${service}:${tag}"
    images+=("$image_ref")
    local -a command=(
        docker buildx build
        --platform "$platform"
        --load
        --file "$repository_root/$dockerfile"
        --tag "$image_ref"
        "$@"
        "$repository_root"
    )
    if [[ $dry_run == true ]]; then
        print_command "${command[@]}"
    else
        run_command "${command[@]}"
    fi
}

echo "Building OpenParrot production images for $platform"
echo "Image prefix: $image_prefix"
echo "Image tag: $tag"
echo "Remote Docker host: $remote"

while IFS= read -r image_name; do
    openparrot_apply_image_spec "$image_name" build_image
done < <(openparrot_image_names)

archive_suffix=${tag//[!A-Za-z0-9_.-]/_}
remote_archive="/tmp/openparrot-production-images-${archive_suffix}-$$.tar.gz"

if [[ $dry_run == true ]]; then
    printf '+ docker save'
    printf ' %q' "${images[@]}"
    printf ' | gzip -1 > %q\n' '<temporary-archive>.tar.gz'
    print_command scp '<temporary-archive>.tar.gz' "${remote}:${remote_archive}"
    # remote_archive cannot contain shell metacharacters because tag is validated above.
    # shellcheck disable=SC2029
    print_command ssh "$remote" "gzip -dc -- '$remote_archive' | docker load"
    # shellcheck disable=SC2029
    print_command ssh "$remote" "rm -f -- '$remote_archive'"
    echo "Dry run complete; no images were built or transferred."
    exit 0
fi

temporary_directory=$(mktemp -d "${TMPDIR:-/tmp}/openparrot-production-images.XXXXXX")
local_archive="$temporary_directory/openparrot-production-images.tar.gz"

printf '+ docker save'
printf ' %q' "${images[@]}"
printf ' | gzip -1 > %q\n' "$local_archive"
docker save "${images[@]}" | gzip -1 >"$local_archive"

remote_archive_uploaded=true
run_command scp "$local_archive" "${remote}:${remote_archive}"
# remote_archive cannot contain shell metacharacters because tag is validated above.
# shellcheck disable=SC2029
run_command ssh "$remote" "gzip -dc -- '$remote_archive' | docker load"
# shellcheck disable=SC2029
run_command ssh "$remote" "rm -f -- '$remote_archive'"
remote_archive_uploaded=false

echo
echo "All OpenParrot production images were loaded on $remote."
echo "The running production stack was not restarted. Recreate it explicitly when ready, for example:"
echo "  ./openparrot cloud-namecheap up --force-recreate"
