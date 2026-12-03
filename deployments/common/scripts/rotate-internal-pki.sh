#!/bin/sh

set -eu

[ "$#" -eq 2 ] || { echo "usage: rotate-internal-pki.sh <certs-directory> <verified-backup-directory>" >&2; exit 2; }
[ "${OPENPARROT_PKI_ROTATION_BACKUP_CONFIRMED:-}" = yes ] || {
    echo "set OPENPARROT_PKI_ROTATION_BACKUP_CONFIRMED=yes after verifying the destination is protected storage" >&2
    exit 1
}

script_dir=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
certs_dir=$(CDPATH='' cd -- "$1" && pwd)
backup_parent=$2
services="connect route session settings identity monitor egress workspace traefik-client"
timestamp=$(date -u +%Y%m%dT%H%M%SZ)
backup_dir="$backup_parent/internal-pki-$timestamp"
stage=$(mktemp -d "${TMPDIR:-/tmp}/openparrot-pki-rotate.XXXXXX")
rollback=$(mktemp -d "$certs_dir/.pki-rollback.XXXXXX")
committed=false

cleanup() {
    rm -rf "$stage"
    if [ "$committed" = false ]; then
        for file in internal-ca.crt $services; do
            case "$file" in
                internal-ca.crt) names="internal-ca.crt" ;;
                *) names="$file.crt $file.key" ;;
            esac
            for name in $names; do
                [ -f "$rollback/$name" ] && mv "$rollback/$name" "$certs_dir/$name"
            done
        done
        if [ -d "$rollback/authority" ]; then
            [ ! -d "$certs_dir/authority" ] || mv "$certs_dir/authority" "$stage/failed-authority"
            mv "$rollback/authority" "$certs_dir/authority"
        fi
    fi
    rmdir "$rollback" 2>/dev/null || true
}
trap cleanup EXIT HUP INT TERM

[ -f "$certs_dir/internal-ca.crt" ] || { echo "missing current internal CA" >&2; exit 1; }
[ ! -e "$backup_dir" ] || { echo "backup destination already exists" >&2; exit 1; }
mkdir -p "$backup_dir"
chmod 700 "$backup_dir"

for name in internal-ca.crt $services; do
    if [ "$name" = internal-ca.crt ]; then
        files=internal-ca.crt
    else
        files="$name.crt $name.key"
    fi
    for file in $files; do
        [ -f "$certs_dir/$file" ] || { echo "missing current PKI file: $file" >&2; exit 1; }
        cp -p "$certs_dir/$file" "$backup_dir/$file"
        cmp -s "$certs_dir/$file" "$backup_dir/$file" || { echo "backup verification failed: $file" >&2; exit 1; }
    done
done
if command -v sha256sum >/dev/null 2>&1; then
    (cd "$backup_dir" && sha256sum ./*.crt ./*.key > SHA256SUMS && sha256sum -c SHA256SUMS >/dev/null)
else
    (cd "$backup_dir" && shasum -a 256 ./*.crt ./*.key > SHA256SUMS && shasum -a 256 -c SHA256SUMS >/dev/null)
fi

"$script_dir/generate-internal-pki.sh" "$stage/certs" >/dev/null
old_ca=$(openssl x509 -in "$certs_dir/internal-ca.crt" -outform DER | openssl dgst -sha256 | awk '{print $NF}')
new_ca=$(openssl x509 -in "$stage/certs/internal-ca.crt" -outform DER | openssl dgst -sha256 | awk '{print $NF}')
[ "$old_ca" != "$new_ca" ] || { echo "replacement CA unexpectedly matches the old CA" >&2; exit 1; }

for name in $services; do
    openssl verify -purpose sslclient -CAfile "$stage/certs/internal-ca.crt" "$stage/certs/$name.crt" >/dev/null
    if [ "$name" != traefik-client ]; then
        openssl verify -purpose sslserver -CAfile "$stage/certs/internal-ca.crt" "$stage/certs/$name.crt" >/dev/null
        openssl x509 -in "$stage/certs/$name.crt" -noout -checkhost "openparrotai-$name" >/dev/null
    fi
    cert_key=$(openssl x509 -in "$stage/certs/$name.crt" -pubkey -noout | openssl pkey -pubin -outform DER 2>/dev/null | openssl dgst -sha256)
    private_key=$(openssl pkey -in "$stage/certs/$name.key" -pubout -outform DER 2>/dev/null | openssl dgst -sha256)
    [ "$cert_key" = "$private_key" ] || { echo "replacement key mismatch: $name" >&2; exit 1; }
    ! openssl verify -CAfile "$certs_dir/internal-ca.crt" "$stage/certs/$name.crt" >/dev/null 2>&1 || {
        echo "old CA unexpectedly accepts replacement leaf: $name" >&2; exit 1;
    }
    ! openssl verify -CAfile "$stage/certs/internal-ca.crt" "$certs_dir/$name.crt" >/dev/null 2>&1 || {
        echo "replacement CA unexpectedly accepts obsolete leaf: $name" >&2; exit 1;
    }
done

mv "$certs_dir/internal-ca.crt" "$rollback/internal-ca.crt"
for name in $services; do
    mv "$certs_dir/$name.crt" "$rollback/$name.crt"
    mv "$certs_dir/$name.key" "$rollback/$name.key"
done
[ ! -d "$certs_dir/authority" ] || mv "$certs_dir/authority" "$rollback/authority"
mv "$stage/certs/internal-ca.crt" "$certs_dir/internal-ca.crt"
for name in $services; do
    mv "$stage/certs/$name.crt" "$certs_dir/$name.crt"
    mv "$stage/certs/$name.key" "$certs_dir/$name.key"
done
mv "$stage/certs/authority" "$certs_dir/authority"

for name in $services; do
    openssl verify -purpose sslclient -CAfile "$certs_dir/internal-ca.crt" "$certs_dir/$name.crt" >/dev/null
done
committed=true
rm -rf "$rollback"
printf '{"status":"ok","operation":"internal-pki-rotate","timestamp":"%s","oldCaSha256":"%s","newCaSha256":"%s","backup":"%s"}\n' \
    "$timestamp" "$old_ca" "$new_ca" "$backup_dir"
