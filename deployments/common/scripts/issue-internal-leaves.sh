#!/bin/sh

set -eu

if [ "$#" -lt 1 ]; then
    echo "usage: issue-internal-leaves.sh <certs-directory> [leaf-name ...]" >&2
    exit 2
fi

script_dir=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
pki_dir="$script_dir/../pki"
certs_dir=$1
authority_dir="$certs_dir/authority"
shift

command -v openssl >/dev/null 2>&1 || {
    echo "OpenSSL is required to issue internal certificates" >&2
    exit 1
}

[ -f "$certs_dir/internal-ca.crt" ] || {
    echo "missing internal CA certificate: $certs_dir/internal-ca.crt" >&2
    exit 1
}
[ -f "$authority_dir/internal-ca.key" ] || {
    echo "missing offline CA key: restore it temporarily to $authority_dir/internal-ca.key" >&2
    exit 1
}

if [ "$#" -eq 0 ]; then
    set -- connect route session settings identity monitor egress workspace traefik-client
fi

umask 077
mkdir -p "$authority_dir"
chmod 700 "$authority_dir"

staging_root="$authority_dir/leaf-staging"
if [ -e "$staging_root" ] || [ -L "$staging_root" ]; then
    [ -d "$staging_root" ] && [ ! -L "$staging_root" ] || {
        echo "leaf staging root is not an owned directory: $staging_root" >&2
        exit 1
    }
else
    mkdir "$staging_root"
fi
chmod 700 "$staging_root"

work_dir=
publish_tmp=

cleanup_temporary_files() {
    if [ -n "$work_dir" ]; then
        case "$work_dir" in
            "$authority_dir"/.leaf-work.*) rm -rf "$work_dir" ;;
        esac
    fi
    if [ -n "$publish_tmp" ]; then
        case "$publish_tmp" in
            "$certs_dir"/.leaf-publish.*|"$authority_dir"/.leaf-publish.*)
                rm -f "$publish_tmp"
                ;;
        esac
    fi
}

handle_termination() {
    trap - EXIT HUP INT TERM
    cleanup_temporary_files
    exit 1
}

trap cleanup_temporary_files EXIT
trap handle_termination HUP INT TERM

path_present() {
    [ -e "$1" ] || [ -L "$1" ]
}

expected_dns_name() {
    if [ "$1" = "traefik-client" ]; then
        printf '%s\n' openparrotai-traefik
    else
        printf 'openparrotai-%s\n' "$1"
    fi
}

certificate_key_id() {
    openssl x509 -in "$1" -pubkey -noout \
        | openssl pkey -pubin -outform DER 2>/dev/null \
        | openssl dgst -sha256
}

private_key_id() {
    openssl pkey -in "$1" -pubout -outform DER 2>/dev/null \
        | openssl dgst -sha256
}

certificate_id() {
    openssl x509 -in "$1" -outform DER \
        | openssl dgst -sha256
}

verify_leaf_pair() {
    verify_certificate=$1
    verify_key=$2
    verify_name=$3
    verify_label=$4

    [ -f "$verify_certificate" ] && [ -f "$verify_key" ] || {
        echo "$verify_label leaf pair is incomplete; refusing issuance: $verify_name" >&2
        return 1
    }
    openssl pkey -in "$verify_key" -check -noout >/dev/null 2>&1 || {
        echo "$verify_label private key is invalid; refusing issuance: $verify_name" >&2
        return 1
    }
    openssl verify -purpose sslclient \
        -CAfile "$certs_dir/internal-ca.crt" "$verify_certificate" >/dev/null || {
        echo "$verify_label certificate does not verify; refusing issuance: $verify_name" >&2
        return 1
    }
    if [ "$verify_name" != "traefik-client" ]; then
        openssl verify -purpose sslserver \
            -CAfile "$certs_dir/internal-ca.crt" "$verify_certificate" >/dev/null || {
            echo "$verify_label server certificate does not verify; refusing issuance: $verify_name" >&2
            return 1
        }
    fi
    verify_expected_dns=$(expected_dns_name "$verify_name")
    openssl x509 -in "$verify_certificate" -noout \
        -checkhost "$verify_expected_dns" >/dev/null || {
        echo "$verify_label certificate has the wrong DNS identity; refusing issuance: $verify_name" >&2
        return 1
    }
    verify_certificate_key_id=$(certificate_key_id "$verify_certificate")
    verify_private_key_id=$(private_key_id "$verify_key")
    [ "$verify_certificate_key_id" = "$verify_private_key_id" ] || {
        echo "$verify_label certificate and private key do not match; refusing issuance: $verify_name" >&2
        return 1
    }
}

stage_manifest() {
    manifest_certificate=$1
    manifest_key=$2
    manifest_name=$3
    manifest_ca_id=$(certificate_id "$certs_dir/internal-ca.crt")
    manifest_certificate_id=$(certificate_id "$manifest_certificate")
    manifest_key_id=$(private_key_id "$manifest_key")
    printf 'version=1\nname=%s\nca=%s\ncertificate=%s\nkey=%s\n' \
        "$manifest_name" \
        "$manifest_ca_id" \
        "$manifest_certificate_id" \
        "$manifest_key_id"
}

validate_owned_stage() {
    validate_stage_dir=$1
    validate_name=$2
    validate_stage_certificate="$validate_stage_dir/$validate_name.crt"
    validate_stage_key="$validate_stage_dir/$validate_name.key"
    validate_stage_manifest="$validate_stage_dir/manifest.v1"

    [ -d "$validate_stage_dir" ] && [ ! -L "$validate_stage_dir" ] || {
        echo "leaf staging path is not an owned directory; refusing issuance: $validate_name" >&2
        return 1
    }
    [ -f "$validate_stage_manifest" ] && [ ! -L "$validate_stage_manifest" ] || {
        echo "leaf staging ownership marker is missing; refusing issuance: $validate_name" >&2
        return 1
    }
    verify_leaf_pair \
        "$validate_stage_certificate" \
        "$validate_stage_key" \
        "$validate_name" \
        staged
    validate_expected_manifest=$(stage_manifest \
        "$validate_stage_certificate" \
        "$validate_stage_key" \
        "$validate_name")
    validate_actual_manifest=$(cat "$validate_stage_manifest")
    [ "$validate_actual_manifest" = "$validate_expected_manifest" ] || {
        echo "leaf staging ownership marker does not match its verified pair; refusing issuance: $validate_name" >&2
        return 1
    }
}

create_owned_stage() {
    create_name=$1
    create_stage_dir=$2

    work_dir=$(mktemp -d "$authority_dir/.leaf-work.XXXXXX")
    chmod 700 "$work_dir"
    create_stage_key="$work_dir/$create_name.key"
    create_stage_certificate="$work_dir/$create_name.crt"
    create_stage_csr="$work_dir/$create_name.csr"

    openssl ecparam -name prime256v1 -genkey -noout -out "$create_stage_key"
    openssl req -new \
        -key "$create_stage_key" \
        -out "$create_stage_csr" \
        -config "$pki_dir/$create_name.cnf"

    if [ -f "$authority_dir/internal-ca.srl" ]; then
        openssl x509 -req \
            -in "$create_stage_csr" \
            -CA "$certs_dir/internal-ca.crt" \
            -CAkey "$authority_dir/internal-ca.key" \
            -CAserial "$authority_dir/internal-ca.srl" \
            -extfile "$pki_dir/$create_name.cnf" \
            -extensions req_ext \
            -out "$create_stage_certificate" \
            -days 90 -sha256
    else
        openssl x509 -req \
            -in "$create_stage_csr" \
            -CA "$certs_dir/internal-ca.crt" \
            -CAkey "$authority_dir/internal-ca.key" \
            -CAcreateserial \
            -CAserial "$authority_dir/internal-ca.srl" \
            -extfile "$pki_dir/$create_name.cnf" \
            -extensions req_ext \
            -out "$create_stage_certificate" \
            -days 90 -sha256
    fi

    verify_leaf_pair \
        "$create_stage_certificate" \
        "$create_stage_key" \
        "$create_name" \
        staged
    stage_manifest \
        "$create_stage_certificate" \
        "$create_stage_key" \
        "$create_name" >"$work_dir/manifest.v1"
    chmod 600 "$create_stage_key" "$create_stage_csr" "$work_dir/manifest.v1"
    chmod 644 "$create_stage_certificate"
    [ -f "$authority_dir/internal-ca.srl" ] && chmod 600 "$authority_dir/internal-ca.srl"

    if path_present "$create_stage_dir"; then
        echo "leaf staging path appeared during issuance; refusing to overwrite: $create_name" >&2
        return 1
    fi
    mv "$work_dir" "$create_stage_dir"
    work_dir=
}

publish_missing_file() {
    publish_source=$1
    publish_destination=$2
    publish_mode=$3
    publish_name=$4

    if path_present "$publish_destination"; then
        echo "leaf destination appeared during publication; refusing to overwrite: $publish_name" >&2
        return 1
    fi
    publish_tmp=$(mktemp "$certs_dir/.leaf-publish.XXXXXX")
    cp "$publish_source" "$publish_tmp"
    chmod "$publish_mode" "$publish_tmp"
    if path_present "$publish_destination"; then
        echo "leaf destination appeared during publication; refusing to overwrite: $publish_name" >&2
        return 1
    fi
    mv "$publish_tmp" "$publish_destination"
    publish_tmp=
}

replace_staged_csr() {
    replace_source=$1
    replace_destination=$2
    publish_tmp=$(mktemp "$authority_dir/.leaf-publish.XXXXXX")
    cp "$replace_source" "$publish_tmp"
    chmod 600 "$publish_tmp"
    mv "$publish_tmp" "$replace_destination"
    publish_tmp=
}

complete_stage_publication() {
    complete_name=$1
    complete_stage_dir=$2
    complete_stage_certificate="$complete_stage_dir/$complete_name.crt"
    complete_stage_key="$complete_stage_dir/$complete_name.key"
    complete_final_certificate="$certs_dir/$complete_name.crt"
    complete_final_key="$certs_dir/$complete_name.key"

    if path_present "$complete_final_key"; then
        [ -f "$complete_final_key" ] || {
            echo "refusing to resume over a non-file private key: $complete_name" >&2
            return 1
        }
        complete_final_key_id=$(private_key_id "$complete_final_key")
        complete_stage_key_id=$(private_key_id "$complete_stage_key")
        [ "$complete_final_key_id" = "$complete_stage_key_id" ] || {
            echo "incomplete private key does not match the owned staging pair; refusing issuance: $complete_name" >&2
            return 1
        }
    else
        publish_missing_file \
            "$complete_stage_key" \
            "$complete_final_key" \
            600 \
            "$complete_name"
    fi

    if path_present "$complete_final_certificate"; then
        if [ ! -f "$complete_final_certificate" ] \
            || ! cmp -s "$complete_final_certificate" "$complete_stage_certificate"; then
            echo "incomplete certificate does not match the owned staging pair; refusing issuance: $complete_name" >&2
            return 1
        fi
    else
        publish_missing_file \
            "$complete_stage_certificate" \
            "$complete_final_certificate" \
            644 \
            "$complete_name"
    fi

    verify_leaf_pair \
        "$complete_final_certificate" \
        "$complete_final_key" \
        "$complete_name" \
        published
    replace_staged_csr \
        "$complete_stage_dir/$complete_name.csr" \
        "$authority_dir/$complete_name.csr"
    rm -rf "$complete_stage_dir"
    echo "issued internal certificate: $complete_name"
}

for name in "$@"; do
    case "$name" in
        connect|route|session|settings|identity|monitor|egress|workspace|traefik-client) ;;
        *)
            echo "unsupported internal certificate name: $name" >&2
            exit 2
            ;;
    esac

    [ -f "$pki_dir/$name.cnf" ] || {
        echo "missing OpenSSL leaf configuration: $pki_dir/$name.cnf" >&2
        exit 1
    }

    final_certificate="$certs_dir/$name.crt"
    final_key="$certs_dir/$name.key"
    stage_dir="$staging_root/$name"

    if [ -f "$final_certificate" ] && [ -f "$final_key" ]; then
        verify_leaf_pair "$final_certificate" "$final_key" "$name" existing
        if path_present "$stage_dir"; then
            validate_owned_stage "$stage_dir" "$name"
            complete_stage_publication "$name" "$stage_dir"
            continue
        fi
        echo "preserving existing internal certificate: $name"
        continue
    fi

    if path_present "$final_certificate" || path_present "$final_key"; then
        if ! path_present "$stage_dir"; then
            echo "refusing to overwrite incomplete leaf pair without an owned staging pair: $name" >&2
            exit 1
        fi
        validate_owned_stage "$stage_dir" "$name"
        complete_stage_publication "$name" "$stage_dir"
        continue
    fi

    if path_present "$stage_dir"; then
        validate_owned_stage "$stage_dir" "$name"
    else
        create_owned_stage "$name" "$stage_dir"
        validate_owned_stage "$stage_dir" "$name"
    fi
    complete_stage_publication "$name" "$stage_dir"
done
