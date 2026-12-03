#!/bin/sh

set -eu

if [ "$#" -ne 1 ]; then
    echo "usage: generate-internal-pki.sh <certs-directory>" >&2
    exit 2
fi

script_dir=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
pki_dir="$script_dir/../pki"
certs_dir=$1
authority_dir="$certs_dir/authority"

command -v openssl >/dev/null 2>&1 || {
    echo "OpenSSL is required to generate the internal PKI" >&2
    exit 1
}

if [ -e "$certs_dir/internal-ca.crt" ]; then
    echo "internal PKI already exists: $certs_dir" >&2
    exit 0
fi

if [ -d "$certs_dir" ] && find "$certs_dir" -mindepth 1 -maxdepth 1 -print -quit | grep -q .; then
    echo "refusing to overwrite a partially populated certificate directory: $certs_dir" >&2
    exit 1
fi

umask 077
mkdir -p "$certs_dir" "$authority_dir"
chmod 700 "$authority_dir"

openssl ecparam -name prime256v1 -genkey -noout -out "$authority_dir/internal-ca.key"
openssl req -x509 -new -nodes \
    -key "$authority_dir/internal-ca.key" \
    -sha256 -days 3650 \
    -out "$certs_dir/internal-ca.crt" \
    -config "$pki_dir/openssl-ca.cnf"

"$script_dir/issue-internal-leaves.sh" "$certs_dir"
chmod 600 "$authority_dir"/*.key
echo "generated internal PKI in $certs_dir; move $authority_dir offline after initialization"
