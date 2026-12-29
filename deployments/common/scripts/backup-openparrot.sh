#!/usr/bin/env bash

set -euo pipefail
umask 077

log() {
    printf '%s %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"
}

fail() {
    printf 'backup failed: %s\n' "$*" >&2
    exit 1
}

require_command() {
    command -v "$1" >/dev/null 2>&1 || fail "missing required command: $1"
}

copy_path() {
    local source_path=$1
    local destination_root=$2
    local relative_path

    if [[ ! -e "$source_path" ]]; then
        log "skip missing path: $source_path"
        return 0
    fi

    relative_path=${source_path#/}
    mkdir -p "$destination_root/$(dirname "$relative_path")"
    cp -a "$source_path" "$destination_root/$relative_path"
}

render_manifest() {
    local manifest_path=$1

    {
        printf 'format=openparrot-backup-manifest-v2\n'
        printf 'timestamp_utc=%s\n' "$timestamp"
        printf 'backup_set_id=%s\n' "${backup_set_id:-scheduled}"
        printf 'postgres_major=18\n'
        printf '\n[service-topology]\n'
        docker ps -a --filter 'name=openparrotai' --format '{{.Names}}\t{{.Image}}'
        printf '\n[image-digests]\n'
        docker ps -a --filter 'name=openparrotai' --format '{{.Image}}' | sort -u | while IFS= read -r image; do
            [[ -n "$image" ]] || continue
            docker image inspect "$image" --format '{{if .RepoDigests}}{{index .RepoDigests 0}}{{else}}no-repo-digest{{end}} {{.Id}}' 2>/dev/null || printf '%s unavailable\n' "$image"
        done
        printf '\n[configuration-checksums]\n'
        for compose_file in "${compose_files[@]}"; do
            sha256sum "$compose_file" | awk '{ print $1 }'
        done
        if [[ -f "$deployment_root/certs/internal-ca.crt" ]]; then
            sha256sum "$deployment_root/certs/internal-ca.crt" | awk '{ print $1 }'
        fi
    } >"$manifest_path"
}

compose() {
    local args=(--project-directory "$project_directory" --project-name "$project_name")

    if [[ -f "$env_file" ]]; then
        args+=(--env-file "$env_file")
    fi

    for compose_file in "${compose_files[@]}"; do
        args+=(-f "$compose_file")
    done

    docker compose "${args[@]}" "$@"
}

service_exists() {
    local service=$1
    local configured_services
    # grep -q can close a pipe early, causing Compose to fail with SIGPIPE under
    # pipefail and silently skipping an existing writer. Consume the inventory first.
    configured_services=$(compose config --services) || fail "cannot render Compose service inventory"
    grep -Fxq "$service" <<<"$configured_services"
}

service_running() {
    local service=$1
    [[ -n "$(compose ps -q --status running "$service" 2>/dev/null || true)" ]]
}

stop_write_services() {
    local service

    for service in "${services_to_pause[@]}"; do
        if ! service_exists "$service"; then
            log "skip service not in compose config: $service"
            continue
        fi

        if service_running "$service"; then
            log "stopping service: $service"
            stopped_services+=("$service")
            compose stop --timeout "$stop_timeout_seconds" "$service"
        else
            log "service not running, leaving stopped: $service"
        fi
    done
}

restart_stopped_services() {
    local index service

    if [[ ${#stopped_services[@]} -eq 0 ]]; then
        return 0
    fi

    for ((index=${#stopped_services[@]} - 1; index >= 0; index--)); do
        service=${stopped_services[$index]}
        log "starting service: $service"
        compose up -d --no-deps "$service"
    done
}

resolve_traefik_acme_volume() {
    local volume_name

    if docker volume inspect traefik-acme >/dev/null 2>&1; then
        printf '%s\n' traefik-acme
        return 0
    fi

    volume_name=$(docker inspect openparrotai-traefik \
        --format '{{range .Mounts}}{{if and (eq .Type "volume") (eq .Destination "/letsencrypt")}}{{.Name}}{{end}}{{end}}' \
        2>/dev/null || true)
    if [[ -n "$volume_name" ]] && docker volume inspect "$volume_name" >/dev/null 2>&1; then
        printf '%s\n' "$volume_name"
        return 0
    fi

    volume_name="${project_name}_traefik-acme"
    if docker volume inspect "$volume_name" >/dev/null 2>&1; then
        printf '%s\n' "$volume_name"
        return 0
    fi

    return 1
}

dump_postgres_databases() {
    require_command docker

    local databases=(openparrot_identity openparrot_session openparrot_settings openparrot_route)
    local database
    if ! docker exec "$postgres_container" pg_isready -U "$postgres_user" -q; then
        fail "PostgreSQL container '$postgres_container' is not ready; cannot dump databases"
    fi

    for database in "${databases[@]}"; do
        log "dumping PostgreSQL database (online): $database"
        # Custom-format dump (-Fc) supports selective pg_restore and runs online without blocking writers.
        if ! timeout "$database_process_timeout_seconds" docker exec "$postgres_container" pg_dump -U "$postgres_user" -d "$database" -Fc \
            | dd bs="$stream_buffer_bytes" status=none \
            | timeout "$restic_process_timeout_seconds" restic backup --stdin --stdin-filename "postgres/$database.dump" \
                --host "$restic_host" "${restic_tags[@]}" --tag database; then
            fail "pg_dump failed for database: $database"
        fi
        snapshot_id=$(timeout "$restic_process_timeout_seconds" restic snapshots \
            --host "$restic_host" --tag "$restic_filter_tag,database" --latest 1 --json \
            | python3 -c 'import json,sys; rows=json.load(sys.stdin); print(rows[-1]["short_id"] if rows else "")')
        [[ -n "$snapshot_id" ]] || fail "database backup snapshot could not be identified: $database"
        if ! timeout "$restic_process_timeout_seconds" restic dump "$snapshot_id" "postgres/$database.dump" \
            | timeout "$database_process_timeout_seconds" docker exec -i "$postgres_container" sh -c \
                'pg_restore -l >/dev/null; result=$?; cat >/dev/null; exit "$result"'; then
            fail "database backup could not be read back: $database"
        fi
    done
}

run_restic_backup() {
    require_command restic

    if [[ -n "$restic_repository" ]]; then
        export RESTIC_REPOSITORY="$restic_repository"
    fi

    [[ -n "${RESTIC_REPOSITORY:-}" ]] || fail "RESTIC_REPOSITORY or OPENPARROT_BACKUP_RESTIC_REPOSITORY must be set"

    log "writing bounded metadata and public material to encrypted restic storage"
    timeout "$restic_process_timeout_seconds" restic backup \
        --host "${restic_host}" \
        "${restic_tags[@]}" \
        --tag daily \
        "$snapshot_dir"

    for path in "${bulk_backup_paths[@]}"; do
        if [[ ! -e "$path" ]]; then
            if [[ -n "$backup_set_id" ]]; then
                fail "required update recovery path is missing: $path"
            fi
            continue
        fi
        log "streaming backup path directly to restic: $path"
        timeout "$restic_process_timeout_seconds" restic backup --host "$restic_host" \
            "${restic_tags[@]}" "${backup_excludes[@]}" --tag bulk "$path"
    done

    log "verifying restic repository can list snapshots"
    timeout "$restic_process_timeout_seconds" restic snapshots --host "$restic_host" --tag "$restic_filter_tag" --compact >/dev/null

    log "verifying manifest is present in restic repository"
    timeout "$restic_process_timeout_seconds" restic find --host "$restic_host" --tag "$restic_filter_tag" manifest.txt | grep -F 'manifest.txt' >/dev/null

    if [[ -z "$backup_set_id" ]]; then
        log "applying restic retention policy"
        timeout "$restic_process_timeout_seconds" restic forget \
            --host "${restic_host}" \
            --tag openparrot \
            --keep-daily "$keep_daily" \
            --keep-weekly "$keep_weekly" \
            --keep-monthly "$keep_monthly" \
            --keep-tag openparrot-update-protected \
            --prune
    else
        log "retaining protected update recovery set: $backup_set_id"
    fi
}

cleanup() {
    local exit_code=$?

    set +e
    trap - EXIT INT TERM
    if [[ "$services_paused" == "true" && ( "$backup_complete" != "true" || "$leave_services_stopped" != "true" ) ]]; then
        restart_stopped_services
    fi

    if [[ "$keep_staging" != "true" && -n "${staging_dir:-}" && -d "${staging_dir:-}" ]]; then
        rm -rf "$staging_dir"
    fi

    exit "$exit_code"
}

deployment_root=${OPENPARROT_BACKUP_DEPLOYMENT_ROOT:-/opt/openparrot}
env_file=${OPENPARROT_BACKUP_ENV_FILE:-/etc/openparrot/openparrot.env}
project_directory=${OPENPARROT_BACKUP_PROJECT_DIRECTORY:-$deployment_root}
project_name=${OPENPARROT_BACKUP_PROJECT_NAME:-openparrot}
backup_root=${OPENPARROT_BACKUP_STAGING_ROOT:?set OPENPARROT_BACKUP_STAGING_ROOT}
lock_file=${OPENPARROT_BACKUP_LOCK_FILE:-/var/lock/openparrot-backup.lock}
maximum_temporary_bytes=${OPENPARROT_BACKUP_MAXIMUM_TEMPORARY_BYTES:?set OPENPARROT_BACKUP_MAXIMUM_TEMPORARY_BYTES}
stale_directory_age_minutes=${OPENPARROT_BACKUP_STALE_DIRECTORY_AGE_MINUTES:?set OPENPARROT_BACKUP_STALE_DIRECTORY_AGE_MINUTES}
lock_timeout_seconds=${OPENPARROT_BACKUP_LOCK_TIMEOUT_SECONDS:?set OPENPARROT_BACKUP_LOCK_TIMEOUT_SECONDS}
restic_process_timeout_seconds=${OPENPARROT_BACKUP_RESTIC_PROCESS_TIMEOUT_SECONDS:?set OPENPARROT_BACKUP_RESTIC_PROCESS_TIMEOUT_SECONDS}
database_process_timeout_seconds=${OPENPARROT_BACKUP_DATABASE_PROCESS_TIMEOUT_SECONDS:?set OPENPARROT_BACKUP_DATABASE_PROCESS_TIMEOUT_SECONDS}
stream_buffer_bytes=${OPENPARROT_BACKUP_STREAM_BUFFER_BYTES:?set OPENPARROT_BACKUP_STREAM_BUFFER_BYTES}
stop_timeout_seconds=${OPENPARROT_BACKUP_STOP_TIMEOUT_SECONDS:-90}
restic_repository=${OPENPARROT_BACKUP_RESTIC_REPOSITORY:-}
restic_host=${OPENPARROT_BACKUP_RESTIC_HOST:-$(hostname)}
postgres_container=${OPENPARROT_BACKUP_POSTGRES_CONTAINER:-openparrotai-postgres}
postgres_user=${OPENPARROT_BACKUP_POSTGRES_USER:-openparrot}
keep_daily=${OPENPARROT_BACKUP_KEEP_DAILY:-7}
keep_weekly=${OPENPARROT_BACKUP_KEEP_WEEKLY:-4}
keep_monthly=${OPENPARROT_BACKUP_KEEP_MONTHLY:-12}
keep_staging=${OPENPARROT_BACKUP_KEEP_STAGING:-false}
backup_set_id=${OPENPARROT_BACKUP_SET_ID:-}
leave_services_stopped=${OPENPARROT_BACKUP_LEAVE_SERVICES_STOPPED:-false}
timestamp=${OPENPARROT_BACKUP_TIMESTAMP:-$(date -u +%Y%m%dT%H%M%SZ)}
staging_dir="$backup_root/staging/$timestamp"
snapshot_dir="$staging_dir/snapshot"
manifest_path="$snapshot_dir/manifest.txt"
services_paused=false
backup_complete=false
stopped_services=()
# PostgreSQL remains online for pg_dump. Application writers stay stopped while
# filesystem trees and all databases are captured as one recovery set.
services_to_pause=(
    openparrotai-connect openparrotai-route openparrotai-session
    openparrotai-settings openparrotai-identity openparrotai-workspace
    openparrotai-egress openparrotai-website
)
restic_tags=(--tag openparrot)
restic_filter_tag=openparrot
backup_excludes=(
    --exclude "$deployment_root/certs/authority"
    --exclude "$deployment_root/certs/offline"
    --exclude "$deployment_root/certs/online"
    --exclude "$deployment_root/certs/previous-*"
    --exclude "$deployment_root/certs/.issue-*"
)
if [[ -n "$backup_set_id" ]]; then
    [[ "$backup_set_id" =~ ^[0-9]{8}T[0-9]{6}Z-[0-9a-f]{12}$ ]] || fail "OPENPARROT_BACKUP_SET_ID has an invalid format"
    restic_tags+=(--tag "backup-set-$backup_set_id")
    restic_tags+=(--tag openparrot-update-protected)
    restic_filter_tag="openparrot,backup-set-$backup_set_id"
fi

if [[ -n "$restic_repository" ]]; then
    export RESTIC_REPOSITORY="$restic_repository"
fi
[[ -n "${RESTIC_REPOSITORY:-}" ]] || fail "RESTIC_REPOSITORY or OPENPARROT_BACKUP_RESTIC_REPOSITORY must be set"

if [[ -n "${OPENPARROT_BACKUP_COMPOSE_FILES:-}" ]]; then
    read -r -a compose_files <<<"$OPENPARROT_BACKUP_COMPOSE_FILES"
else
    compose_files=("$deployment_root/compose.yml")
    secure_compose="$deployment_root/../common/compose/secure.yml"
    if [[ -f "$secure_compose" ]]; then
        compose_files=("$secure_compose" "${compose_files[@]}")
    fi
fi

bulk_backup_paths=(
    "$env_file"
    "$deployment_root/certs"
    "$deployment_root/jwt"
    "$deployment_root/openparrot-policy.json"
    "$deployment_root/data"
    "$deployment_root/workspace"
    "$deployment_root/agent-workspaces"
    "$deployment_root/route-data"
    "$deployment_root/traefik"
)

if [[ -n "${OPENPARROT_BACKUP_EXTRA_PATHS:-}" ]]; then
    read -r -a extra_paths <<<"$OPENPARROT_BACKUP_EXTRA_PATHS"
    bulk_backup_paths+=("${extra_paths[@]}")
fi

trap cleanup EXIT INT TERM

require_command docker
require_command cp
require_command flock
require_command grep
require_command sort
require_command tail
require_command timeout
require_command sha256sum
require_command dd
require_command du
require_command find
require_command python3
require_command tar

mkdir -p "$(dirname "$lock_file")"
mkdir -m 0700 -p "$backup_root/staging"
find "$backup_root/staging" -mindepth 1 -maxdepth 1 -type d -mmin "+$stale_directory_age_minutes" -exec rm -rf -- {} +

exec 9>"$lock_file"
if ! flock -w "$lock_timeout_seconds" 9; then
    fail "another OpenParrot backup is already running"
fi

for compose_file in "${compose_files[@]}"; do
    [[ -f "$compose_file" ]] || fail "compose file not found: $compose_file"
done

mkdir -m 0700 -p "$snapshot_dir"

log "preparing OpenParrot backup snapshot at $snapshot_dir"
render_manifest "$manifest_path"

services_paused=true
stop_write_services

copy_path "$deployment_root/certs/internal-ca.crt" "$snapshot_dir"
for compose_file in "${compose_files[@]}"; do copy_path "$compose_file" "$snapshot_dir"; done

temporary_bytes=$(du -sb "$staging_dir" | awk '{ print $1 }')
if [[ "$temporary_bytes" -gt "$maximum_temporary_bytes" ]]; then
    fail "bounded backup metadata exceeds OPENPARROT_BACKUP_MAXIMUM_TEMPORARY_BYTES"
fi

# ACME storage contains private key material and is deliberately excluded.
# Restore provisions new certificates instead of recovering those keys.

run_restic_backup
dump_postgres_databases
if [[ -n "$backup_set_id" ]]; then
    log "reading and verifying all data in the restic repository"
    timeout "$restic_process_timeout_seconds" restic check --read-data >/dev/null
fi

backup_complete=true
if [[ "$leave_services_stopped" != "true" ]]; then
    restart_stopped_services
    services_paused=false
fi
log "backup completed successfully"
if [[ -n "$backup_set_id" ]]; then
    log "verified recovery set: $backup_set_id"
fi
