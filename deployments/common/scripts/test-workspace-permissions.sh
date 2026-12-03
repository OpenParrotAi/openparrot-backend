#!/bin/sh
set -eu

script_dir=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
bundle_root=$(CDPATH='' cd -- "$script_dir/../.." && pwd)
test_root=$(mktemp -d "${TMPDIR:-/tmp}/openparrot-permissions.XXXXXX")
trap 'rm -rf "$test_root"' EXIT HUP INT TERM
cp "$bundle_root/openparrot" "$test_root/openparrot"
scenario_dir="$test_root/local-images"
mkdir -p "$scenario_dir/data/workspaces" "$scenario_dir/data/workspace-quarantine" \
    "$scenario_dir/route-data" "$scenario_dir/certs" "$scenario_dir/jwt/public" \
    "$scenario_dir/jwt/private" "$test_root/bin"
for name in connect route session settings identity monitor egress workspace traefik-client; do
    touch "$scenario_dir/certs/$name.crt" "$scenario_dir/certs/$name.key"
done
touch "$scenario_dir/certs/internal-ca.crt" "$scenario_dir/certs/settings-wrapper.crt" \
    "$scenario_dir/certs/settings-wrapper.pfx" \
    "$scenario_dir/jwt/public/jwks.json" "$scenario_dir/jwt/active-kid" "$scenario_dir/jwt/private/test.pem"
printf 'preserve me\n' > "$scenario_dir/data/workspaces/existing.txt"
chmod 640 "$scenario_dir/data/workspaces/existing.txt"
printf 'preserve artifact\n' > "$scenario_dir/route-data/existing.md"
chmod 640 "$scenario_dir/route-data/existing.md"
cat > "$scenario_dir/.env" <<EOF
OPENPARROT_POSTGRES_PASSWORD=test
OPENPARROT_ROUTE_POSTGRES_PASSWORD=test
OPENPARROT_SESSION_POSTGRES_PASSWORD=test
OPENPARROT_SETTINGS_POSTGRES_PASSWORD=test
OPENPARROT_IDENTITY_POSTGRES_PASSWORD=test
OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL=test@localhost
OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_PASSWORD=test-password
OPENPARROT_SECURITY_CLIENT_API_KEY_ENABLED=false
OPENPARROT_SECURITY_ALLOW_LEGACY_INTERNAL_API_KEY=false
OPENPARROT_DOCKER_SOCKET_GID=0
PRESERVED_VALUE=preserve-me
EOF
chmod 600 "$scenario_dir/.env"
env_uid=$(stat -c '%u' "$scenario_dir/.env")
env_gid=$(stat -c '%g' "$scenario_dir/.env")

docker_socket=/var/run/docker.sock
[ -S "$docker_socket" ] || { echo "Docker socket is required: $docker_socket" >&2; exit 1; }
docker_socket_uid=$(stat -c '%u' "$docker_socket")
docker_socket_gid=$(stat -c '%g' "$docker_socket")
docker_socket_mode=$(stat -c '%a' "$docker_socket")

# Exercise the complete privileged command without changing ownership on the host.
# Mock only identity/ownership operations; real chmod/stat verify filesystem modes.
export OPENPARROT_PERMISSION_TEST_ROOT="$test_root"
export OPENPARROT_PERMISSION_TEST_STAT="$(command -v stat)"
export OPENPARROT_PERMISSION_TEST_DOCKER_SOCKET="$docker_socket"
export OPENPARROT_PERMISSION_TEST_DOCKER_SOCKET_GID="$docker_socket_gid"
export OPENPARROT_PERMISSION_TEST_ENV_UID="$env_uid"
export OPENPARROT_PERMISSION_TEST_ENV_GID="$env_gid"
cat > "$test_root/bin/id" <<'EOF'
#!/bin/sh
[ "$*" = '-u' ] || exit 1
echo 0
EOF
cat > "$test_root/bin/chown" <<'EOF'
#!/bin/sh
[ "$#" = 2 ] || exit 1
if [ "$1" = "$OPENPARROT_PERMISSION_TEST_ENV_UID:$OPENPARROT_PERMISSION_TEST_ENV_GID" ]; then
    case "$2" in
        "$OPENPARROT_PERMISSION_TEST_ROOT/local-images/".env.tmp.*) exit 0 ;;
        *) exit 1 ;;
    esac
fi
[ "$#" = 2 ] && [ "$1" = '10001:10001' ] || exit 1
case "$2" in
    "$OPENPARROT_PERMISSION_TEST_ROOT/local-images/data/workspaces"|\
    "$OPENPARROT_PERMISSION_TEST_ROOT/local-images/data/workspace-quarantine"|\
    "$OPENPARROT_PERMISSION_TEST_ROOT/local-images/route-data") ;;
    *) exit 1 ;;
esac
printf '%s\n' "$2" >> "$OPENPARROT_PERMISSION_TEST_ROOT/ownership.log"
EOF
cat > "$test_root/bin/chgrp" <<'EOF'
#!/bin/sh
[ "$1" = 10001 ] || exit 1
shift
for path do
    printf '%s\n' "$path" >> "$OPENPARROT_PERMISSION_TEST_ROOT/group.log"
done
EOF
cat > "$test_root/bin/stat" <<'EOF'
#!/bin/sh
if [ "$1" = -c ] && [ "$2" = '%g' ]; then
    case "$3" in
        "$OPENPARROT_PERMISSION_TEST_ROOT/local-images/".env.tmp.*) echo 0; exit 0 ;;
    esac
fi
if [ "$1" = -c ] && [ "$2" = '%u' ]; then
    case "$3" in
        "$OPENPARROT_PERMISSION_TEST_ROOT/local-images/".env.tmp.*) echo 0; exit 0 ;;
    esac
fi
if [ "$1" = -c ] && [ "$2" = '%g' ] && [ "$3" = "$OPENPARROT_PERMISSION_TEST_DOCKER_SOCKET" ]; then
    echo "$OPENPARROT_PERMISSION_TEST_DOCKER_SOCKET_GID"
elif [ "$1" = -c ] && [ "$2" = '%g' ] && { grep -Fx -- "$3" "$OPENPARROT_PERMISSION_TEST_ROOT/ownership.log" >/dev/null 2>&1 || grep -Fx -- "$3" "$OPENPARROT_PERMISSION_TEST_ROOT/group.log" >/dev/null 2>&1; }; then
    echo 10001
elif [ "$1" = -c ] && [ "$2" = '%u' ]; then
    if grep -Fx -- "$3" "$OPENPARROT_PERMISSION_TEST_ROOT/ownership.log" >/dev/null 2>&1; then
        echo 10001
    else
        exec "$OPENPARROT_PERMISSION_TEST_STAT" "$@"
    fi
elif [ "$1" = -c ] && [ "$2" = '%u:%g' ] && grep -Fx -- "$3" "$OPENPARROT_PERMISSION_TEST_ROOT/ownership.log" >/dev/null 2>&1; then
    echo 10001:10001
else
    exec "$OPENPARROT_PERMISSION_TEST_STAT" "$@"
fi
EOF
chmod +x "$test_root/bin/"*

# Provisioning is idempotent and preserves existing data.
PATH="$test_root/bin:$PATH" sh "$test_root/openparrot" local-images provision-permissions
PATH="$test_root/bin:$PATH" sh "$test_root/openparrot" local-images provision-permissions
[ "$(wc -l < "$test_root/ownership.log")" -eq 6 ]
[ "$(awk -F= '$1 == "OPENPARROT_DOCKER_SOCKET_GID" { print $2 }' "$scenario_dir/.env")" = "$docker_socket_gid" ]
[ "$(awk -F= '$1 == "PRESERVED_VALUE" { print $2 }' "$scenario_dir/.env")" = preserve-me ]
[ "$(stat -c '%u' "$scenario_dir/.env")" = "$env_uid" ]
[ "$(stat -c '%g' "$scenario_dir/.env")" = "$env_gid" ]
[ "$(stat -c '%a' "$scenario_dir/.env")" = 600 ]

# A missing Docker socket GID entry is added without disturbing other values.
sed -i '/^OPENPARROT_DOCKER_SOCKET_GID=/d' "$scenario_dir/.env"
PATH="$test_root/bin:$PATH" sh "$test_root/openparrot" local-images provision-permissions
[ "$(awk -F= '$1 == "OPENPARROT_DOCKER_SOCKET_GID" { print $2 }' "$scenario_dir/.env")" = "$docker_socket_gid" ]
[ "$(awk -F= '$1 == "PRESERVED_VALUE" { print $2 }' "$scenario_dir/.env")" = preserve-me ]

[ "$(cat "$scenario_dir/data/workspaces/existing.txt")" = 'preserve me' ]
[ "$(stat -c '%a' "$scenario_dir/data/workspaces/existing.txt")" = 640 ]
[ "$(stat -c '%a' "$scenario_dir/data/workspaces")" = 700 ]
[ "$(stat -c '%a' "$scenario_dir/data/workspace-quarantine")" = 700 ]

[ "$(stat -c '%a' "$scenario_dir/route-data")" = 700 ]
[ "$(stat -c '%a' "$scenario_dir/route-data/existing.md")" = 640 ]
[ "$(cat "$scenario_dir/route-data/existing.md")" = 'preserve artifact' ]

mv "$scenario_dir/data/workspaces" "$scenario_dir/data/saved-workspaces"
ln -s saved-workspaces "$scenario_dir/data/workspaces"
if PATH="$test_root/bin:$PATH" sh "$test_root/openparrot" local-images provision-permissions > "$test_root/rejected.log" 2>&1; then
    echo 'provision-permissions accepted a symlinked storage root' >&2
    exit 1
fi
grep -F 'workspace storage directory is missing or unsafe' "$test_root/rejected.log" >/dev/null
rm "$scenario_dir/data/workspaces"
mv "$scenario_dir/data/saved-workspaces" "$scenario_dir/data/workspaces"
mv "$scenario_dir/route-data" "$scenario_dir/saved-route-data"
ln -s saved-route-data "$scenario_dir/route-data"
if PATH="$test_root/bin:$PATH" sh "$test_root/openparrot" local-images provision-permissions > "$test_root/rejected-route.log" 2>&1; then
    echo 'provision-permissions accepted a symlinked Route storage root' >&2
    exit 1
fi
grep -F 'workspace storage directory is missing or unsafe' "$test_root/rejected-route.log" >/dev/null
echo 'Runtime and Docker socket permission tests passed.'
