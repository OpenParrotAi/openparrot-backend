#!/usr/bin/env bash

set -Eeuo pipefail

test_dir=$(CDPATH='' cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repository_root=$(CDPATH='' cd -- "$test_dir/../.." && pwd)
script="$repository_root/docker/publish-candidate-images.sh"
test_root=$(mktemp -d "${TMPDIR:-/tmp}/openparrot-candidate-images-test.XXXXXX")

cleanup() {
    rm -rf -- "$test_root"
}
trap cleanup EXIT INT TERM

fail() {
    echo "publish-candidate-images test: $*" >&2
    exit 1
}

bash -n "$script" "$repository_root/docker/image-specs.sh"

fake_bin="$test_root/fake-bin"
command_log="$test_root/commands.log"
candidate_lock="$test_root/candidate-images.json"
mkdir -p "$fake_bin"

cat >"$fake_bin/docker" <<'EOF'
#!/usr/bin/env bash
set -eu
echo "docker $*" >>"$OPENPARROT_TEST_COMMAND_LOG"
case "${1:-} ${2:-}" in
    "buildx version") exit 0 ;;
    "run --privileged") exit 0 ;;
    "login registry.example.test") cat >/dev/null; exit 0 ;;
    "buildx inspect") printf '%s\n' 'Platforms: linux/amd64,linux/arm64'; exit 0 ;;
    "buildx imagetools") exit 1 ;;
    "buildx build")
        iid_file=
        while [[ $# -gt 0 ]]; do
            case "$1" in
                --iidfile) iid_file=$2; shift 2 ;;
                *) shift ;;
            esac
        done
        [[ -n $iid_file ]]
        printf '%s' 'sha256:1111111111111111111111111111111111111111111111111111111111111111' >"$iid_file"
        exit 0
        ;;
    *)
        echo "unexpected docker invocation: $*" >&2
        exit 99
        ;;
esac
EOF
chmod +x "$fake_bin/docker"

(
    cd "$repository_root"
    PATH="$fake_bin:$PATH" \
    GITEA_SHA=0123456789abcdef0123456789abcdef01234567 \
    OPENPARROT_REGISTRY=registry.example.test \
    OPENPARROT_REGISTRY_OWNER=team \
    OPENPARROT_IMAGE_PREFIX=openparrot \
    OPENPARROT_REGISTRY_TOKEN=test-token \
    OPENPARROT_TEST_COMMAND_LOG="$command_log" \
    OPENPARROT_CANDIDATE_LOCK_FILE="$candidate_lock" \
    bash "$script" >/dev/null
)

source "$repository_root/docker/image-specs.sh"
expected_image_count=$(openparrot_image_names | wc -l)
[[ $(grep -c '^docker buildx build ' "$command_log") -eq "$expected_image_count" ]] \
    || fail "candidate publication did not build every image"
if grep -n 'release-latest' "$command_log" >/dev/null; then
    fail "candidate publication must not move release-latest"
fi
grep -F -- '--platform linux/amd64,linux/arm64' "$command_log" >/dev/null \
    || fail "multi-platform candidate build is missing"
grep -F -- ':candidate-0123456789abcdef0123456789abcdef01234567' "$command_log" >/dev/null \
    || fail "candidate tag does not contain the full source revision"
python3 "$repository_root/testing/runner/candidate_lock.py" "$candidate_lock" \
    --expect-revision 0123456789abcdef0123456789abcdef01234567 >/dev/null

echo "publish-candidate-images validation passed"
