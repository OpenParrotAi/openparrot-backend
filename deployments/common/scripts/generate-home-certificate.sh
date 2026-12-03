#!/bin/sh

set -eu

if [ "$#" -lt 2 ] || [ "$#" -gt 3 ]; then
    echo "usage: generate-home-certificate.sh <certs-directory> <hostname> [ip-san]" >&2
    exit 2
fi

certs_dir=$1
hostname=$2
ip_san=${3:-}
public_dir="$certs_dir/public"
authority_dir="$certs_dir/offline/home-ingress"
ca_key="$authority_dir/openparrot-home-ca.key"

command -v openssl >/dev/null 2>&1 || {
    echo "OpenSSL is required to generate the home certificate" >&2
    exit 1
}

if [ -e "$public_dir/openparrot-home.crt" ]; then
    # Older bundles left the CA signer inside Traefik's mounted public directory.
    # Relocate only that signer, without changing the trusted CA or ingress leaf.
    if [ -e "$public_dir/openparrot-home-ca.key" ]; then
        [ ! -L "$public_dir/openparrot-home-ca.key" ] || { echo "Home CA signer must not be a symlink" >&2; exit 1; }
        umask 077
        mkdir -p "$authority_dir"
        [ ! -L "$certs_dir/offline" ] && [ ! -L "$authority_dir" ] && [ ! -L "$ca_key" ] || { echo "Home offline authority path must not be a symlink" >&2; exit 1; }
        chmod 700 "$authority_dir"
        if [ -e "$ca_key" ]; then
            cmp -s "$public_dir/openparrot-home-ca.key" "$ca_key" || { echo "Home offline signer differs; manual recovery required" >&2; exit 1; }
            rm "$public_dir/openparrot-home-ca.key"
        else
            mv "$public_dir/openparrot-home-ca.key" "$ca_key"
        fi
        chmod 600 "$ca_key"
    fi
    echo "home certificate already exists: $public_dir" >&2
    exit 0
fi

[ ! -e "$ca_key" ] && [ ! -L "$ca_key" ] && [ ! -e "$public_dir/openparrot-home-ca.crt" ] && [ ! -e "$public_dir/openparrot-home.key" ] || {
    echo "refusing to overwrite a partially populated Home certificate set; restore matching offline authority" >&2
    exit 1
}
umask 077
mkdir -p "$public_dir" "$authority_dir"
[ ! -L "$certs_dir/offline" ] && [ ! -L "$authority_dir" ] || { echo "Home offline authority path must not be a symlink" >&2; exit 1; }
chmod 700 "$authority_dir"
config="$public_dir/openparrot-home.cnf"

{
    echo '[req]'
    echo 'prompt = no'
    echo 'default_md = sha256'
    echo 'distinguished_name = subject'
    echo 'req_extensions = req_san'
    echo '[subject]'
    echo "CN = $hostname"
    echo 'O = OpenParrot Home'
    echo '[req_san]'
    echo 'subjectAltName = @alt_names'
    echo '[req_ext]'
    echo 'subjectAltName = @alt_names'
    echo 'extendedKeyUsage = serverAuth'
    echo 'basicConstraints = critical, CA:FALSE'
    echo 'keyUsage = critical, digitalSignature'
    echo 'subjectKeyIdentifier = hash'
    echo 'authorityKeyIdentifier = keyid,issuer'
    echo '[ca_ext]'
    echo 'basicConstraints = critical, CA:TRUE'
    echo 'keyUsage = critical, keyCertSign, cRLSign'
    echo 'subjectKeyIdentifier = hash'
    echo 'authorityKeyIdentifier = keyid:always'
    echo '[alt_names]'
    echo "DNS.1 = $hostname"
    if [ -n "$ip_san" ]; then
        echo "IP.1 = $ip_san"
    fi
} >"$config"

openssl ecparam -name prime256v1 -genkey -noout -out "$ca_key"
openssl req -x509 -new -nodes \
    -key "$ca_key" \
    -sha256 -days 3650 \
    -out "$public_dir/openparrot-home-ca.crt" \
    -config "$config" -extensions ca_ext \
    -subj '/O=OpenParrot Home/CN=OpenParrot Home CA'
openssl ecparam -name prime256v1 -genkey -noout -out "$public_dir/openparrot-home.key"
openssl req -new \
    -key "$public_dir/openparrot-home.key" \
    -out "$public_dir/openparrot-home.csr" \
    -config "$config"
openssl x509 -req \
    -in "$public_dir/openparrot-home.csr" \
    -CA "$public_dir/openparrot-home-ca.crt" \
    -CAkey "$ca_key" \
    -CAserial "$authority_dir/openparrot-home-ca.srl" -CAcreateserial \
    -out "$public_dir/openparrot-home.crt" \
    -days 825 -sha256 \
    -extfile "$config" -extensions req_ext
openssl verify -x509_strict -purpose sslserver -verify_hostname "$hostname" -CAfile "$public_dir/openparrot-home-ca.crt" "$public_dir/openparrot-home.crt" >/dev/null

chmod 600 "$public_dir"/*.key "$public_dir"/*.csr "$authority_dir"/*.key "$authority_dir"/*.srl
chmod 644 "$public_dir"/*.crt "$config"
echo "generated home TLS certificate for $hostname"
