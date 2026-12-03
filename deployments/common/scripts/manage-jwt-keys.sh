#!/bin/sh
set -eu

action=${1:-}
key_root=${2:-}
key_id=${3:-}
[ -n "$action" ] && [ -n "$key_root" ] || {
  echo "usage: manage-jwt-keys.sh <prepare|activate|retire|rebuild> <jwt-root> [kid]" >&2
  exit 2
}

private_dir="$key_root/private"
public_dir="$key_root/public"
jwks_path="$public_dir/jwks.json"
active_path="$key_root/active-kid"
retirement_dir="$key_root/retirement"
command -v openssl >/dev/null 2>&1 || { echo "openssl is required" >&2; exit 1; }
command -v xxd >/dev/null 2>&1 || { echo "xxd is required for JWT public-key encoding" >&2; exit 1; }
umask 077
if [ ! -d "$private_dir" ]; then
  mkdir -p "$private_dir"
  chmod 700 "$private_dir"
fi
mkdir -p "$public_dir"
chmod 700 "$key_root"
chmod 755 "$public_dir"

base64url() {
  openssl base64 -A | tr '+/' '-_' | tr -d '='
}

rebuild() {
  tmp="$jwks_path.tmp.$$"
  printf '{"keys":[' >"$tmp"
  separator=''
  for private_key in "$private_dir"/*.pem; do
    [ -f "$private_key" ] || continue
    current_id=$(basename "$private_key" .pem)
    modulus=$(openssl rsa -in "$private_key" -noout -modulus | sed 's/^Modulus=//')
    case "$modulus" in ''|*[!0-9A-Fa-f]*) rm -f "$tmp"; echo "invalid RSA public modulus" >&2; return 1 ;; esac
    [ "${#modulus}" -ge 768 ] || { rm -f "$tmp"; echo "JWT RSA key must be at least 3072 bits" >&2; return 1; }
    n=$(printf '%s' "$modulus" | xxd -r -p | base64url)
    [ -n "$n" ] || { rm -f "$tmp"; echo "JWT public-key encoding failed" >&2; return 1; }
    printf '%s{"kty":"RSA","use":"sig","alg":"RS256","kid":"%s","n":"%s","e":"AQAB"}' "$separator" "$current_id" "$n" >>"$tmp"
    separator=','
  done
  printf ']}' >>"$tmp"
  chmod 644 "$tmp"
  mv "$tmp" "$jwks_path"
}

case "$action" in
  prepare)
    if [ -z "$key_id" ]; then
      key_id="jwt-$(date -u +%Y%m%dT%H%M%SZ)-$(openssl rand -hex 4)"
    fi
    case "$key_id" in *[!A-Za-z0-9._-]*) echo "invalid kid" >&2; exit 2 ;; esac
    [ ! -e "$private_dir/$key_id.pem" ] || { echo "key already exists: $key_id" >&2; exit 1; }
    openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$private_dir/$key_id.pem"
    chmod 600 "$private_dir/$key_id.pem"
    rebuild
    if [ ! -s "$active_path" ]; then
      printf '%s\n' "$key_id" >"$active_path"
      chmod 600 "$active_path"
    fi
    printf '%s\n' "$key_id"
    ;;
  activate)
    [ -n "$key_id" ] && [ -f "$private_dir/$key_id.pem" ] || { echo "unknown kid: $key_id" >&2; exit 1; }
    previous_id=''
    [ ! -s "$active_path" ] || previous_id=$(cat "$active_path")
    max_lifetime=${OPENPARROT_JWT_MAX_TOKEN_LIFETIME_SECONDS:-1800}
    clock_skew=${OPENPARROT_JWT_CLOCK_SKEW_SECONDS:-60}
    case "$max_lifetime:$clock_skew" in *[!0-9:]*) echo "invalid JWT retirement interval" >&2; exit 2 ;; esac
    printf '%s\n' "$key_id" >"$active_path"
    # Keep the provisioned group-read mode while switching the active key.
    active_mode=$(stat -c %a "$active_path" 2>/dev/null || stat -f %Lp "$active_path")
    [ "$active_mode" = 640 ] || chmod 600 "$active_path"
    if [ -n "$previous_id" ] && [ "$previous_id" != "$key_id" ]; then
      mkdir -p "$retirement_dir"
      chmod 700 "$retirement_dir"
      not_before=$(($(date +%s) + max_lifetime + clock_skew))
      printf '%s\n' "$not_before" >"$retirement_dir/$previous_id.not-before"
      chmod 600 "$retirement_dir/$previous_id.not-before"
    fi
    ;;
  retire)
    [ -n "$key_id" ] && [ -f "$private_dir/$key_id.pem" ] || { echo "unknown kid: $key_id" >&2; exit 1; }
    [ "$(cat "$active_path")" != "$key_id" ] || { echo "cannot retire the active kid" >&2; exit 1; }
    retirement_path="$retirement_dir/$key_id.not-before"
    [ -s "$retirement_path" ] || { echo "kid was not superseded through activate: $key_id" >&2; exit 1; }
    not_before=$(cat "$retirement_path")
    now=$(date +%s)
    [ "$now" -ge "$not_before" ] || { echo "kid cannot be retired before epoch $not_before" >&2; exit 1; }
    rm -f "$private_dir/$key_id.pem"
    rm -f "$retirement_path"
    rebuild
    ;;
  rebuild) rebuild ;;
  *) echo "unknown action: $action" >&2; exit 2 ;;
esac
