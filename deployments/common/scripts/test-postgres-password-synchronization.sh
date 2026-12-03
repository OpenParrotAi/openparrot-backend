#!/bin/sh

set -eu

script_dir=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
bundle_root=$(CDPATH='' cd -- "$script_dir/../.." && pwd)
container_name="openparrot-postgres-password-test-$$"
network_name="openparrot-postgres-password-test-$$"
postgres_image=postgres:18@sha256:4ef4dbc939d61acea57712655ddb4b4ab27419c913f94cca0cd57cb3ea3c2280

cleanup() {
    docker rm -f "$container_name" >/dev/null 2>&1 || true
    docker network rm "$network_name" >/dev/null 2>&1 || true
}
trap cleanup EXIT INT TERM

docker network create "$network_name" >/dev/null
docker run -d --name "$container_name" --network "$network_name" \
    -e POSTGRES_USER=openparrot \
    -e POSTGRES_PASSWORD=initial-admin-password \
    -e POSTGRES_DB=openparrot \
    -e OPENPARROT_ROUTE_POSTGRES_PASSWORD=initial-route-password \
    -e OPENPARROT_SESSION_POSTGRES_PASSWORD=initial-session-password \
    -e OPENPARROT_SETTINGS_POSTGRES_PASSWORD=initial-settings-password \
    -e OPENPARROT_IDENTITY_POSTGRES_PASSWORD=initial-identity-password \
    -v "$bundle_root/common/postgres-init:/docker-entrypoint-initdb.d:ro" \
    "$postgres_image" >/dev/null

attempt=0
until docker exec "$container_name" pg_isready -U openparrot -d openparrot >/dev/null 2>&1; do
    attempt=$((attempt + 1))
    [ "$attempt" -lt 60 ] || {
        docker logs "$container_name" >&2
        echo 'PostgreSQL did not become ready for the password synchronization test' >&2
        exit 1
    }
    sleep 1
done

docker exec -i \
    -e OPENPARROT_ROUTE_POSTGRES_PASSWORD="new-route-'password" \
    -e OPENPARROT_SESSION_POSTGRES_PASSWORD='new-session-password' \
    -e OPENPARROT_SETTINGS_POSTGRES_PASSWORD='new-settings-password' \
    -e OPENPARROT_IDENTITY_POSTGRES_PASSWORD='new-identity-password' \
    "$container_name" sh -s <"$script_dir/synchronize-postgres-passwords.sh"

for credential in \
    "openparrot_route:new-route-'password:openparrot_route" \
    'openparrot_session:new-session-password:openparrot_session' \
    'openparrot_settings:new-settings-password:openparrot_settings' \
    'openparrot_identity:new-identity-password:openparrot_identity'
do
    role=${credential%%:*}
    remainder=${credential#*:}
    password=${remainder%:*}
    database=${credential##*:}
    docker run --rm --network "$network_name" -e PGPASSWORD="$password" \
        "$postgres_image" psql --host "$container_name" \
        --username "$role" --dbname "$database" \
        --tuples-only --no-align --command 'SELECT current_user' \
        | grep -qx "$role"
done

if docker run --rm --network "$network_name" \
    -e PGPASSWORD=initial-identity-password "$postgres_image" \
    psql --host "$container_name" --username openparrot_identity \
    --dbname openparrot_identity --command 'SELECT 1' >/dev/null 2>&1; then
    echo 'the previous Identity password still authenticates' >&2
    exit 1
fi

echo 'PostgreSQL password synchronization passed'
