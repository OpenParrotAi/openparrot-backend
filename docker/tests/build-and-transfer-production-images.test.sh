#!/usr/bin/env bash

set -Eeuo pipefail

test_dir=$(CDPATH='' cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
script="$test_dir/../build-and-transfer-production-images.sh"
test_root=$(mktemp -d "${TMPDIR:-/tmp}/openparrot-image-transfer-test.XXXXXX")

cleanup() {
    rm -rf -- "$test_root"
}
trap cleanup EXIT INT TERM

fail() {
    echo "build-and-transfer-production-images test: $*" >&2
    exit 1
}

assert_contains() {
    local haystack=$1
    local needle=$2
    [[ $haystack == *"$needle"* ]] || fail "expected output to contain: $needle"
}

assert_fails_with() {
    local expected=$1
    shift
    local output
    if output=$("$@" 2>&1); then
        fail "command unexpectedly succeeded: $*"
    fi
    assert_contains "$output" "$expected"
}

bash -n "$script"

dry_run_output=$("$script" \
    --dry-run \
    --platform linux/amd64 \
    --remote deploy@example.test \
    --image-prefix registry.example.test/team/openparrot \
    --tag test-release)

for service in connect route session settings identity egress workspace monitor monitor-socket-proxy; do
    assert_contains "$dry_run_output" "registry.example.test/team/openparrot-$service:test-release"
done
assert_contains "$dry_run_output" "SERVICE_PROJECT=services/OpenParrot.Connect/OpenParrot.Connect.csproj"
assert_contains "$dry_run_output" "SERVICE_PROJECT=services/OpenParrot.Route/OpenParrot.Route.csproj"
assert_contains "$dry_run_output" "SERVICE_PROJECT=services/OpenParrot.Egress/OpenParrot.Egress.csproj"
assert_contains "$dry_run_output" "SERVICE_PROJECT=services/OpenParrot.Monitor/OpenParrot.Monitor.csproj"
assert_contains "$dry_run_output" "SERVICE_PROJECT=services/OpenParrot.Monitor.SocketProxy/OpenParrot.Monitor.SocketProxy.csproj"
assert_contains "$dry_run_output" "RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3"
assert_contains "$dry_run_output" "docker save"
assert_contains "$dry_run_output" "scp"
assert_contains "$dry_run_output" "docker\\ load"

assert_fails_with "--platform is required with --dry-run" "$script" --dry-run
assert_fails_with "unsupported target platform 'linux/s390x'" "$script" --dry-run --platform linux/s390x

minimal_path="$test_root/minimal-bin"
mkdir -p "$minimal_path"
ln -s "$(command -v dirname)" "$minimal_path/dirname"
assert_fails_with "required command not found: docker" env PATH="$minimal_path" /bin/bash "$script" --platform linux/amd64

fake_bin="$test_root/fake-bin"
command_log="$test_root/commands.log"
mkdir -p "$fake_bin"

cat >"$fake_bin/docker" <<'EOF'
#!/usr/bin/env bash
set -eu
echo "docker $*" >>"$OPENPARROT_TEST_COMMAND_LOG"
case "${1:-} ${2:-}" in
    "buildx version") exit 0 ;;
    "buildx build")
        if [[ -n ${OPENPARROT_TEST_FAIL_BUILD_SERVICE:-} && " $* " == *"openparrot-${OPENPARROT_TEST_FAIL_BUILD_SERVICE}:"* ]]; then
            exit 23
        fi
        exit 0
        ;;
    "save registry.example.test"*) printf 'fake-image-archive' ;;
    *) exit 0 ;;
esac
EOF

cat >"$fake_bin/ssh" <<'EOF'
#!/usr/bin/env bash
set -eu
echo "ssh $*" >>"$OPENPARROT_TEST_COMMAND_LOG"
case "$*" in
    *"uname -m"*) printf '%s\n' "${OPENPARROT_TEST_REMOTE_ARCH:-x86_64}" ;;
    *"docker load"*)
        if [[ ${OPENPARROT_TEST_FAIL_REMOTE_LOAD:-false} == true ]]; then
            exit 42
        fi
        ;;
esac
EOF

cat >"$fake_bin/scp" <<'EOF'
#!/usr/bin/env bash
set -eu
echo "scp $*" >>"$OPENPARROT_TEST_COMMAND_LOG"
[[ ${OPENPARROT_TEST_FAIL_SCP:-false} != true ]]
EOF

chmod +x "$fake_bin/docker" "$fake_bin/ssh" "$fake_bin/scp"
export OPENPARROT_TEST_COMMAND_LOG="$command_log"
test_path="$fake_bin:$PATH"

run_with_fakes() {
    PATH="$test_path" "$script" \
        --remote deploy@example.test \
        --image-prefix registry.example.test/openparrot \
        --tag test-release
}

: >"$command_log"
run_with_fakes >/dev/null
[[ $(grep -c '^docker buildx build ' "$command_log") -eq 9 ]] || fail "expected nine image builds"
grep -F 'docker load' "$command_log" >/dev/null || fail "remote docker load was not called"

: >"$command_log"
assert_fails_with "unsupported remote architecture 's390x'" env OPENPARROT_TEST_REMOTE_ARCH=s390x PATH="$test_path" \
    "$script" --remote deploy@example.test --image-prefix registry.example.test/openparrot --tag test-release
if grep -F 'docker buildx build' "$command_log" >/dev/null; then
    fail "unsupported architecture should fail before building"
fi

: >"$command_log"
assert_fails_with "" env OPENPARROT_TEST_FAIL_BUILD_SERVICE=route PATH="$test_path" \
    "$script" --remote deploy@example.test --platform linux/amd64 --image-prefix registry.example.test/openparrot --tag test-release
if grep -F '^scp ' "$command_log" >/dev/null; then
    fail "a failed build must not start a transfer"
fi

: >"$command_log"
assert_fails_with "" env OPENPARROT_TEST_FAIL_SCP=true PATH="$test_path" \
    "$script" --remote deploy@example.test --platform linux/amd64 --image-prefix registry.example.test/openparrot --tag test-release
if grep -F 'docker load' "$command_log" >/dev/null; then
    fail "a failed transfer must not call docker load"
fi
grep -F 'rm -f --' "$command_log" >/dev/null || fail "a failed transfer did not clean up its partial remote archive"

: >"$command_log"
assert_fails_with "" env OPENPARROT_TEST_FAIL_REMOTE_LOAD=true PATH="$test_path" \
    "$script" --remote deploy@example.test --platform linux/amd64 --image-prefix registry.example.test/openparrot --tag test-release
grep -F 'docker load' "$command_log" >/dev/null || fail "remote load failure was not exercised"
grep -F 'rm -f --' "$command_log" >/dev/null || fail "remote archive cleanup was not attempted"

echo "build-and-transfer-production-images validation passed"
