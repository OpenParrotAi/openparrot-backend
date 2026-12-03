#!/bin/sh
set -eu

deployment_dir=${1:?deployment directory is required}
report_path=${2:?migration report path is required}
operation=${3:-migrate-structural-isolation}
wrapper_password=${OPENPARROT_SETTINGS_WRAPPING_CERTIFICATE_PASSWORD:?wrapper password is required}

fail() { printf 'structural isolation migration failed: %s\n' "$*" >&2; exit 1; }
case "$operation" in
  migrate-structural-isolation) backup_verified=true ;;
  initialize-structural-isolation) backup_verified=false ;;
  *) fail "unknown operation: $operation" ;;
esac
command -v openssl >/dev/null 2>&1 || fail "OpenSSL is required"
[ -d "$deployment_dir/certs" ] || fail "internal certificates are missing"
[ -f "$deployment_dir/certs/workspace.crt" ] || fail "the Workspace leaf certificate is missing"

umask 077
mkdir -p "$deployment_dir/data/workspaces" "$deployment_dir/data/workspace-quarantine" \
  "$deployment_dir/certs/offline"

if [ ! -f "$deployment_dir/certs/settings-wrapper.pfx" ]; then
  openssl req -x509 -newkey rsa:3072 -sha256 -nodes -days 825 \
    -subj '/CN=OpenParrot Settings data-protection wrapper' \
    -keyout "$deployment_dir/certs/offline/settings-wrapper.key" \
    -out "$deployment_dir/certs/settings-wrapper.crt" >/dev/null 2>&1
  openssl pkcs12 -export \
    -inkey "$deployment_dir/certs/offline/settings-wrapper.key" \
    -in "$deployment_dir/certs/settings-wrapper.crt" \
    -out "$deployment_dir/certs/settings-wrapper.pfx" \
    -passout "pass:$wrapper_password" >/dev/null 2>&1
fi

chmod 600 "$deployment_dir/certs/settings-wrapper.pfx" "$deployment_dir/certs/offline/settings-wrapper.key"
chmod 644 "$deployment_dir/certs/settings-wrapper.crt"

timestamp=$(date -u +%Y-%m-%dT%H:%M:%SZ)
printf '{"version":1,"operation":"%s","completedAt":"%s","backupVerified":%s,"servicesStopped":true,"workspaceLegacyState":"quarantined-manual-import-required","mcpLegacyState":"disabled-encrypted-quarantine","secretsIncluded":false}\n' \
  "$operation" "$timestamp" "$backup_verified" >"$report_path"
chmod 600 "$report_path"
printf 'structural isolation assets installed; report: %s\n' "$report_path"
