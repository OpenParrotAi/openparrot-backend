#!/bin/sh
set -eu

usage() {
  printf '%s\n' 'usage: structural-isolation-admin.sh <command> ...' \
    '  import-workspace <deployment-dir> <normalized-user-id> <source-dir> <workspace-uuid>' \
    '  reenter-mcp <connect-base-url> <bearer-token> <server-id> <request-json>' \
    '  verify-wrapper <settings-wrapper.pfx> <password>' \
    '  wrapper-diagnose <settings-command-prefix>' \
    '  wrapper-backup <settings-command-prefix> <backup-path>' \
    '  wrapper-restore <settings-command-prefix> <backup-path>' \
    '  wrapper-rotate <settings-command-prefix> <verified-backup-path> <new-wrapper.pfx> <new-password>' \
    '  emergency-rekey <settings-command-prefix> <verified-backup-path>'
}
fail() { printf 'structural isolation admin: %s\n' "$*" >&2; exit 1; }
[ "$#" -ge 1 ] || { usage >&2; exit 2; }
command=$1; shift

case "$command" in
  import-workspace)
    [ "$#" -eq 4 ] || fail "import-workspace requires deployment-dir, user-id, source-dir, and UUID"
    deployment=$1; user_id=$2; source=$3; workspace_id=$4
    printf '%s' "$workspace_id" | grep -Eq '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-4[0-9a-fA-F]{3}-[89aAbB][0-9a-fA-F]{3}-[0-9a-fA-F]{12}$' || fail "workspace id must be a UUIDv4"
    [ -d "$source" ] || fail "source directory is missing"
    [ -z "$(find "$source" -type l -print -quit)" ] || fail "source contains symbolic links"
    [ -z "$(find "$source" \( -type f -o -type d \) -prune -o -print -quit)" ] || fail "source contains special files"
    [ -z "$(find "$source" -type f -links +1 -print -quit)" ] || fail "source contains hard-linked files"
    normalized=$(printf '%s' "$user_id" | tr '[:upper:]' '[:lower:]' | awk '{$1=$1};1')
    user_hash=$(printf '%s' "$normalized" | openssl dgst -sha256 -r | awk '{print $1}')
    target="$deployment/data/workspaces/users/user-$user_hash/$workspace_id"
    [ ! -e "$target" ] || fail "target workspace already exists"
    mkdir -p "$(dirname "$target")" "$target"
    cp -R "$source"/. "$target"/
    printf 'imported workspace files into immutable root %s; create the matching Settings workspace record separately\n' "$target"
    ;;
  reenter-mcp)
    [ "$#" -eq 4 ] || fail "reenter-mcp requires base URL, bearer token, server id, and JSON file"
    base=$1; token=$2; server=$3; body=$4
    [ -s "$body" ] || fail "request JSON is missing"
    curl --fail --silent --show-error -X PUT -H "Authorization: Bearer $token" -H 'Content-Type: application/json' --data-binary "@$body" "$base/api/mcp-servers/$server"
    ;;
  verify-wrapper)
    [ "$#" -eq 2 ] || fail "verify-wrapper requires PFX path and password"
    openssl pkcs12 -in "$1" -passin "pass:$2" -noout >/dev/null || fail "wrapper cannot be decrypted"
    printf '%s\n' 'wrapper certificate is decryptable'
    ;;
  wrapper-diagnose)
    [ "$#" -eq 1 ] || fail "wrapper-diagnose requires the Settings command prefix"
    "$1" settings-wrapper-diagnose
    ;;
  wrapper-backup)
    [ "$#" -eq 2 ] || fail "wrapper-backup requires the Settings command prefix and backup path"
    "$1" settings-wrapper-backup "$2"
    ;;
  wrapper-restore)
    [ "$#" -eq 2 ] || fail "wrapper-restore requires the Settings command prefix and backup path"
    "$1" settings-wrapper-restore "$2"
    ;;
  wrapper-rotate)
    [ "$#" -eq 4 ] || fail "wrapper-rotate requires the Settings command prefix, verified backup, new PFX, and password"
    OPENPARROT__SETTINGS__WRAPPERBACKUPPATH=$2 \
      OPENPARROT__SETTINGS__NEWWRAPPINGCERTIFICATEPATH=$3 \
      OPENPARROT__SETTINGS__NEWWRAPPINGCERTIFICATEPASSWORD=$4 \
      "$1" settings-wrapper-rotate
    ;;
  emergency-rekey)
    [ "$#" -eq 2 ] || fail "emergency-rekey requires the Settings command prefix and verified backup"
    OPENPARROT__Settings__WrapperBackupPath="$2" \
    OPENPARROT__Settings__CompromisedDataProtectionKeyIds=all \
      "$1" settings-emergency-rekey
    ;;
  *) usage >&2; fail "unknown command: $command" ;;
esac
