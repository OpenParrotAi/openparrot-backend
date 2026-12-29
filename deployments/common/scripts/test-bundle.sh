#!/bin/sh

set -eu

script_dir=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
bundle_root=$(CDPATH='' cd -- "$script_dir/../.." && pwd)
test_root=$(mktemp -d "${TMPDIR:-/tmp}/openparrot deployments.XXXXXX")
test_root=$(CDPATH='' cd -- "$test_root" && pwd)

cleanup() {
    rm -rf "$test_root"
}
trap cleanup EXIT INT TERM

cp -R "$bundle_root/." "$test_root/"

env_value() {
    file=$1
    key=$2
    awk -v key="$key" 'index($0, key "=") == 1 { print substr($0, length(key) + 2); exit }' "$file"
}

set_env() {
    file=$1
    key=$2
    value=$3
    tmp="$file.tmp"
    awk -v key="$key" -v value="$value" '
        index($0, key "=") == 1 { print key "=" value; next }
        { print }
    ' "$file" >"$tmp"
    mv "$tmp" "$file"
    chmod 600 "$file"
}

file_mode() {
    if stat -f '%Lp' "$1" >/dev/null 2>&1; then
        stat -f '%Lp' "$1"
    else
        stat -c '%a' "$1"
    fi
}

service_block() {
    config_file=$1
    service_name=$2
    awk -v service_name="$service_name" '
        $0 == "  " service_name ":" { capture=1; print; next }
        capture && /^  [A-Za-z0-9_.-]+:$/ { exit }
        capture { print }
    ' "$config_file"
}

for scenario in local-images home cloud-cloudflare cloud-namecheap; do
    "$test_root/openparrot" "$scenario" init >/dev/null
done

for scenario in local-images home cloud-cloudflare cloud-namecheap; do
    for name in monitor egress; do
        [ -f "$test_root/$scenario/certs/$name.crt" ] || {
            echo "PKI failure: $name certificate was not generated for $scenario" >&2
            exit 1
        }
    done
done

first_secret=$(env_value "$test_root/home/.env" OPENPARROT_SECURITY_CLIENT_API_KEY)
first_cert=$(openssl x509 -in "$test_root/home/certs/internal-ca.crt" -noout -fingerprint -sha256)
[ "$(file_mode "$test_root/home/.env")" = "600" ] || {
    echo "permission failure: scenario environment file is not mode 600" >&2
    exit 1
}
[ "$(file_mode "$test_root/home/openparrot-policy.json")" = "644" ] || {
    echo "permission failure: policy configuration is not mode 644" >&2
    exit 1
}
[ "$(file_mode "$test_root/common/postgres-init")" = "755" ] && [ "$(file_mode "$test_root/common/postgres-init/01-create-databases.sh")" = "755" ] || {
    echo "permission failure: PostgreSQL initialization mount is not mode 755" >&2
    exit 1
}
[ -x "$test_root/common/scripts/synchronize-postgres-passwords.sh" ] || {
    echo "permission failure: PostgreSQL password synchronization script is not executable" >&2
    exit 1
}
[ "$(file_mode "$test_root/home/certs/authority/internal-ca.key")" = "600" ] || {
    echo "permission failure: internal CA key is not mode 600" >&2
    exit 1
}
"$test_root/openparrot" home init >/dev/null
[ "$first_secret" = "$(env_value "$test_root/home/.env" OPENPARROT_SECURITY_CLIENT_API_KEY)" ] || {
    echo "idempotence failure: init replaced an existing secret" >&2
    exit 1
}
[ "$first_cert" = "$(openssl x509 -in "$test_root/home/certs/internal-ca.crt" -noout -fingerprint -sha256)" ] || {
    echo "idempotence failure: init rotated an existing CA" >&2
    exit 1
}
first_monitor_cert=$(openssl x509 -in "$test_root/home/certs/monitor.crt" -noout -fingerprint -sha256)
"$test_root/openparrot" home pki-issue >/dev/null
[ "$first_monitor_cert" = "$(openssl x509 -in "$test_root/home/certs/monitor.crt" -noout -fingerprint -sha256)" ] || {
    echo "idempotence failure: pki-issue replaced an existing leaf" >&2
    exit 1
}
cp "$test_root/home/certs/egress.key" "$test_root/home/certs/egress.key.saved"
cp "$test_root/home/certs/monitor.key" "$test_root/home/certs/egress.key"
if "$test_root/openparrot" home pki-issue >/dev/null 2>&1; then
    echo "PKI verification failure: pki-issue accepted a mismatched leaf pair" >&2
    exit 1
fi
mv "$test_root/home/certs/egress.key.saved" "$test_root/home/certs/egress.key"

interruption_old_cert="$test_root/egress-before-interruption.crt"
interruption_old_key="$test_root/egress-before-interruption.key"
mv "$test_root/home/certs/egress.crt" "$interruption_old_cert"
mv "$test_root/home/certs/egress.key" "$interruption_old_key"

fault_bin="$test_root/pki-fault-bin"
mkdir -p "$fault_bin"
real_mv=$(command -v mv)
# The single-quoted values below are the literal contents of the fault wrapper.
# shellcheck disable=SC2016
printf '%s\n' \
    '#!/bin/sh' \
    'set -eu' \
    '"${OPENPARROT_TEST_REAL_MV:?}" "$@"' \
    'for destination do :; done' \
    'case "$destination" in' \
    '    */egress.key) exit 99 ;;' \
    'esac' \
    >"$fault_bin/mv"
chmod 755 "$fault_bin/mv"

if PATH="$fault_bin:$PATH" OPENPARROT_TEST_REAL_MV="$real_mv" \
    "$test_root/openparrot" home pki-issue >/dev/null 2>&1; then
    echo "PKI interruption failure: pki-issue unexpectedly completed after the injected key-publish failure" >&2
    exit 1
fi
[ -f "$test_root/home/certs/egress.key" ] \
    && [ ! -e "$test_root/home/certs/egress.crt" ] \
    && [ -f "$test_root/home/certs/authority/leaf-staging/egress/manifest.v1" ] || {
    echo "PKI interruption failure: the injected failure did not leave a resumable staged pair" >&2
    exit 1
}
interrupted_key_id=$(openssl pkey -in "$test_root/home/certs/egress.key" -pubout -outform DER 2>/dev/null | openssl dgst -sha256)
staged_key_id=$(openssl pkey -in "$test_root/home/certs/authority/leaf-staging/egress/egress.key" -pubout -outform DER 2>/dev/null | openssl dgst -sha256)
[ "$interrupted_key_id" = "$staged_key_id" ] || {
    echo "PKI interruption failure: the published key does not match the owned staging pair" >&2
    exit 1
}

cp "$test_root/home/certs/egress.key" "$test_root/interrupted-egress.key"
cp "$test_root/home/certs/monitor.key" "$test_root/home/certs/egress.key"
if "$test_root/openparrot" home pki-issue >/dev/null 2>&1; then
    echo "PKI interruption failure: pki-issue resumed with a key that did not match its owned staging pair" >&2
    exit 1
fi
mv "$test_root/interrupted-egress.key" "$test_root/home/certs/egress.key"

"$test_root/openparrot" home pki-issue >/dev/null
[ -f "$test_root/home/certs/egress.crt" ] \
    && [ -f "$test_root/home/certs/egress.key" ] \
    && [ ! -e "$test_root/home/certs/authority/leaf-staging/egress" ] || {
    echo "PKI interruption failure: pki-issue did not complete and clean its owned staging pair" >&2
    exit 1
}
openssl verify -purpose sslclient \
    -CAfile "$test_root/home/certs/internal-ca.crt" \
    "$test_root/home/certs/egress.crt" >/dev/null
resumed_cert_key_id=$(openssl x509 -in "$test_root/home/certs/egress.crt" -pubkey -noout \
    | openssl pkey -pubin -outform DER 2>/dev/null \
    | openssl dgst -sha256)
resumed_private_key_id=$(openssl pkey -in "$test_root/home/certs/egress.key" -pubout -outform DER 2>/dev/null \
    | openssl dgst -sha256)
[ "$resumed_cert_key_id" = "$resumed_private_key_id" ] || {
    echo "PKI interruption failure: the resumed certificate and key do not match" >&2
    exit 1
}

mv "$test_root/home/certs/egress.crt" "$test_root/egress-incomplete.crt"
if "$test_root/openparrot" home pki-issue >/dev/null 2>&1; then
    echo "PKI verification failure: pki-issue accepted an arbitrary incomplete pair without owned staging" >&2
    exit 1
fi
mv "$test_root/egress-incomplete.crt" "$test_root/home/certs/egress.crt"

for scenario in local-images home cloud-cloudflare cloud-namecheap; do
    set_env "$test_root/$scenario/.env" OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL admin@operator.test
    set_env "$test_root/$scenario/.env" OPENPARROT_SECURITY_PROVIDER_ALLOWED_ORIGINS https://models.operator.test
    set_env "$test_root/$scenario/.env" OPENPARROT_DOCKER_SOCKET_GID "$(stat -c '%g' /var/run/docker.sock 2>/dev/null || stat -f '%g' /var/run/docker.sock)"
    for image_key in \
        OPENPARROT_WEBSITE_IMAGE OPENPARROT_CONNECT_IMAGE OPENPARROT_ROUTE_IMAGE \
        OPENPARROT_SESSION_IMAGE OPENPARROT_WORKSPACE_IMAGE OPENPARROT_SETTINGS_IMAGE \
        OPENPARROT_IDENTITY_IMAGE OPENPARROT_EGRESS_IMAGE \
        OPENPARROT_MONITOR_IMAGE OPENPARROT_MONITOR_SOCKET_PROXY_IMAGE
    do
        set_env "$test_root/$scenario/.env" "$image_key" \
            "openparrot.test/fixture@sha256:2222222222222222222222222222222222222222222222222222222222222222"
    done
    chmod 700 "$test_root/$scenario/data/workspaces" \
        "$test_root/$scenario/data/workspace-quarantine" "$test_root/$scenario/route-data"
done

for scenario in cloud-cloudflare cloud-namecheap; do
    set_env "$test_root/$scenario/.env" OPENPARROT_PUBLIC_HOST app.operator.test
done
set_env "$test_root/cloud-cloudflare/.env" OPENPARROT_TLS_ACME_EMAIL operator@operator.test
set_env "$test_root/cloud-cloudflare/.env" CLOUDFLARE_DNS_API_TOKEN fixture-cloudflare-token
set_env "$test_root/cloud-namecheap/.env" OPENPARROT_TLS_ACME_EMAIL operator@operator.test
set_env "$test_root/cloud-namecheap/.env" NAMECHEAP_API_USER fixture-user
set_env "$test_root/cloud-namecheap/.env" NAMECHEAP_API_KEY fixture-key

# Ownership and modes are exercised by test-workspace-permissions.sh, which
# mocks the privileged chown boundary. This unprivileged bundle-rendering test
# reports the expected post-provisioning metadata for its disposable runtime
# paths so it can continue through the full validation and rendering checks.
validation_bin="$test_root/validation-bin"
mkdir "$validation_bin"
real_stat=$(command -v stat)
printf '%s\n' \
    '#!/bin/sh' \
    'if [ "$1" = -c ] && [ "$2" = "%u" ]; then' \
    '    case "$3" in "$OPENPARROT_TEST_ROOT"/*/data/workspaces|"$OPENPARROT_TEST_ROOT"/*/data/workspace-quarantine|"$OPENPARROT_TEST_ROOT"/*/route-data) echo 10001; exit 0 ;; esac' \
    'fi' \
    'if [ "$1" = -c ] && [ "$2" = "%g" ]; then' \
    '    case "$3" in "$OPENPARROT_TEST_ROOT"/*) echo 10001; exit 0 ;; esac' \
    'fi' \
    'if [ "$1" = -c ] && [ "$2" = "%a" ]; then' \
    '    case "$3" in' \
    '        "$OPENPARROT_TEST_ROOT"/*/jwt/public) echo 755; exit 0 ;;' \
    '        "$OPENPARROT_TEST_ROOT"/*/jwt/private|"$OPENPARROT_TEST_ROOT"/home/certs/public) echo 750; exit 0 ;;' \
    '        "$OPENPARROT_TEST_ROOT"/*/certs/*.key|"$OPENPARROT_TEST_ROOT"/*/certs/settings-wrapper.pfx|"$OPENPARROT_TEST_ROOT"/*/jwt/active-kid|"$OPENPARROT_TEST_ROOT"/*/jwt/private/*.pem) echo 640; exit 0 ;;' \
    '        "$OPENPARROT_TEST_ROOT"/*/certs/*.crt|"$OPENPARROT_TEST_ROOT"/*/certs/public/*.crt|"$OPENPARROT_TEST_ROOT"/*/jwt/public/jwks.json) echo 644; exit 0 ;;' \
    '    esac' \
    'fi' \
    'exec "$OPENPARROT_TEST_REAL_STAT" "$@"' \
    >"$validation_bin/stat"
chmod 755 "$validation_bin/stat"
# ACME ownership and access have separate unit/Docker integration tests. Supply
# only the daemon metadata boundary here; Compose rendering still uses Docker.
real_docker=$(command -v docker)
cat >"$validation_bin/docker" <<'EOF'
#!/bin/sh
if [ "$1 $2" = 'volume inspect' ]; then
    case "$3" in
        openparrot-cloud-namecheap_traefik-acme|openparrot-cloud-cloudflare_traefik-acme)
            printf '[{"Driver":"local","Mountpoint":"%s/acme-fixture"}]\n' "$OPENPARROT_TEST_ROOT"
            exit 0 ;;
    esac
    exit 1
fi
exec "$OPENPARROT_TEST_REAL_DOCKER" "$@"
EOF
chmod 755 "$validation_bin/docker"
mkdir "$test_root/acme-fixture"
touch "$test_root/acme-fixture/acme.json"
if [ "$(id -u)" -eq 0 ]; then
    chown 65532:10001 "$test_root/acme-fixture" "$test_root/acme-fixture/acme.json"
    chmod 700 "$test_root/acme-fixture"
    chmod 600 "$test_root/acme-fixture/acme.json"
fi
for scenario in local-images home cloud-cloudflare cloud-namecheap; do
    PATH="$validation_bin:$PATH" OPENPARROT_TEST_ROOT="$test_root" \
        OPENPARROT_TEST_REAL_STAT="$real_stat" OPENPARROT_TEST_REAL_DOCKER="$real_docker" \
        DOCKER_HOST=unix:///var/run/docker.sock DOCKER_CONTEXT= \
        "$test_root/openparrot" "$scenario" validate >/dev/null
done

old_ca_fingerprint=$(openssl x509 -in "$test_root/home/certs/internal-ca.crt" -noout -fingerprint -sha256)
old_route_fingerprint=$(openssl x509 -in "$test_root/home/certs/route.crt" -noout -fingerprint -sha256)
pki_backup_root="$test_root/protected-pki-backups"
mkdir -p "$pki_backup_root"
real_docker=$(command -v docker)
pki_test_bin="$test_root/pki-test-bin"
mkdir -p "$pki_test_bin"
printf '%s\n' \
    '#!/bin/sh' \
    'set -eu' \
    'for argument do [ "$argument" = ps ] && exit "${OPENPARROT_TEST_PS_EXIT:-0}"; done' \
    'exec "${OPENPARROT_TEST_REAL_DOCKER:?}" "$@"' \
    >"$pki_test_bin/docker"
chmod 755 "$pki_test_bin/docker"
if PATH="$pki_test_bin:$PATH" OPENPARROT_TEST_REAL_DOCKER="$real_docker" OPENPARROT_TEST_PS_EXIT=99 \
    OPENPARROT_PKI_ROTATION_BACKUP_CONFIRMED=yes \
    "$test_root/openparrot" home pki-rotate "$pki_backup_root" >/dev/null 2>&1; then
    echo "PKI rotation failure: rotation proceeded without stopped-stack confirmation" >&2
    exit 1
fi
PATH="$pki_test_bin:$PATH" OPENPARROT_TEST_REAL_DOCKER="$real_docker" \
    OPENPARROT_PKI_ROTATION_BACKUP_CONFIRMED=yes \
    "$test_root/openparrot" home pki-rotate "$pki_backup_root" >/dev/null
[ "$old_ca_fingerprint" != "$(openssl x509 -in "$test_root/home/certs/internal-ca.crt" -noout -fingerprint -sha256)" ] || {
    echo "PKI rotation failure: internal CA did not change" >&2
    exit 1
}
[ "$old_route_fingerprint" != "$(openssl x509 -in "$test_root/home/certs/route.crt" -noout -fingerprint -sha256)" ] || {
    echo "PKI rotation failure: route leaf did not change" >&2
    exit 1
}
pki_backup=$(find "$pki_backup_root" -mindepth 1 -maxdepth 1 -type d | head -n 1)
[ -n "$pki_backup" ] && [ -s "$pki_backup/SHA256SUMS" ] && [ -s "$pki_backup/internal-ca.crt" ] || {
    echo "PKI rotation failure: verified old-authority backup was not retained" >&2
    exit 1
}
openssl verify -CAfile "$pki_backup/internal-ca.crt" "$test_root/home/certs/route.crt" >/dev/null 2>&1 && {
    echo "PKI rotation failure: obsolete CA still verifies the new route leaf" >&2
    exit 1
}

for scenario in local-images home cloud-cloudflare cloud-namecheap; do
    traefik_config="$test_root/$scenario/traefik/traefik.yml"
    if ! grep -Fq 'Path(`/api/client-compatibility`)' "$traefik_config" || \
        grep -Fq 'PathPrefix(`/api/client-compatibility`)' "$traefik_config"; then
        echo "Traefik exposure failure: $scenario must use an exact path for client compatibility" >&2
        exit 1
    fi
    for prefix in /api/projects /api/llm /api/invocations /api/workflows /api/jobs /api/runs; do
        grep -F "PathPrefix(\`$prefix\`)" "$traefik_config" >/dev/null
    done
    if grep -E 'service:[[:space:]]+openparrot-(settings|route)|^[[:space:]]+openparrot-(settings|route):|openparrotai-(settings|route)' "$traefik_config" >/dev/null; then
        echo "Traefik exposure failure: $scenario targets Settings or Route" >&2
        exit 1
    fi
done

awk '
    /^  certificates:/ { in_certificates = 1; next }
    in_certificates && /^  [^ ]/ { exit found ? 0 : 1 }
    in_certificates && index($0, "certFile: /certs/public/openparrot-home.crt") { found = 1 }
    END { exit found ? 0 : 1 }
' "$test_root/home/traefik/traefik.yml" || {
    echo "Home TLS failure: the ingress certificate is not registered for strict SNI" >&2
    exit 1
}

local_config="$test_root/local-images.config.yml"
home_config="$test_root/home.config.yml"
cloudflare_config="$test_root/cloudflare.config.yml"
namecheap_config="$test_root/namecheap.config.yml"

docker compose --project-directory "$test_root/local-images" \
    --env-file "$test_root/local-images/.env" \
    -f "$test_root/local-images/compose.yml" \
    config >"$local_config"
docker compose --project-directory "$test_root/home" \
    --env-file "$test_root/home/.env" \
    -f "$test_root/common/compose/secure.yml" -f "$test_root/home/compose.yml" \
    config >"$home_config"
docker compose --project-directory "$test_root/cloud-cloudflare" \
    --env-file "$test_root/cloud-cloudflare/.env" \
    -f "$test_root/common/compose/secure.yml" -f "$test_root/cloud-cloudflare/compose.yml" \
    config >"$cloudflare_config"
docker compose --project-directory "$test_root/cloud-namecheap" \
    --env-file "$test_root/cloud-namecheap/.env" \
    -f "$test_root/common/compose/secure.yml" -f "$test_root/cloud-namecheap/compose.yml" \
    config >"$namecheap_config"

for config in "$home_config" "$cloudflare_config" "$namecheap_config"; do
    if grep -E 'target:[[:space:]]+/certs$|source:[[:space:]].*/certs/authority|source:[[:space:]].*/certs/internal-ca\.key$' "$config" >/dev/null; then
        echo "PKI mount isolation failure: a secure container receives the complete PKI or CA signing key" >&2
        exit 1
    fi
done

for name in connect route session settings identity monitor egress workspace traefik-client; do
    [ "$(grep -F -c "./certs/live/$name:/mesh:ro" "$test_root/common/compose/secure.yml")" = "1" ] || {
        echo "PKI mount isolation failure: expected exactly one runtime mount for $name.key" >&2
        exit 1
    }
done

grep -F 'host_ip: 127.0.0.1' "$local_config" >/dev/null
grep -F 'OPENPARROT__Security__InternalMesh__Enabled: "true"' "$local_config" >/dev/null
grep -F 'https://openparrotai-connect:8443' "$local_config" >/dev/null
grep -F 'monitoring:write' "$local_config" >/dev/null
grep -F 'OPENPARROT__Security__InternalMesh__Enabled: "true"' "$home_config" >/dev/null
for rendered_config in "$local_config" "$home_config" "$cloudflare_config" "$namecheap_config"; do
    grep -F 'OPENPARROT__Security__AllowLegacyInternalApiKey: "false"' "$rendered_config" >/dev/null
    if grep -F 'OPENPARROT__Security__AllowLegacyInternalApiKey: "true"' "$rendered_config" >/dev/null; then
        echo "legacy internal API-key authentication unexpectedly enabled in $rendered_config" >&2
        exit 1
    fi
    [ "$(grep -c 'OPENPARROT__Security__ClientApiKeyEnabled: "true"' "$rendered_config")" -eq 1 ] || {
        echo "client API-key authentication must be enabled only on Connect in $rendered_config" >&2
        exit 1
    }
    grep -F 'OPENPARROT__Security__ClientUserId: smoke-test' "$rendered_config" >/dev/null
    grep -F 'OPENPARROT__Security__ClientAllowedAgentIds: jarvis' "$rendered_config" >/dev/null
    [ "$(grep -F -c 'OPENPARROT__Security__ProviderOrigins__AllowedOrigins: https://models.operator.test' "$rendered_config")" -eq 2 ] || {
        echo "provider origin policy must render identically on Settings and Egress in $rendered_config" >&2
        exit 1
    }
    [ "$(grep -F -c 'OPENPARROT__Llm__Ollama__BaseUrl: http://host.docker.internal:11434' "$rendered_config")" -eq 2 ] || {
        echo "Ollama's host-gateway URL must render identically on Settings and Egress in $rendered_config" >&2
        exit 1
    }
    identity_config=$(service_block "$rendered_config" openparrotai-identity)
    printf '%s\n' "$identity_config" | grep -F 'OPENPARROT__SettingsBaseUrl: https://openparrotai-settings:8443' >/dev/null
    printf '%s\n' "$identity_config" | grep -F 'OPENPARROT__WorkspaceBaseUrl: https://openparrotai-workspace:8443' >/dev/null
    connect_block=$(service_block "$rendered_config" openparrotai-connect)
    route_block=$(service_block "$rendered_config" openparrotai-route)
    settings_block=$(service_block "$rendered_config" openparrotai-settings)
    identity_block=$(service_block "$rendered_config" openparrotai-identity)
    egress_block=$(service_block "$rendered_config" openparrotai-egress)

    printf '%s\n' "$settings_block" | grep -F 'OPENPARROT__WorkspaceBaseUrl: https://openparrotai-workspace:8443' >/dev/null || {
        echo "project workspace wiring failure: Settings is missing WorkspaceBaseUrl in $rendered_config" >&2
        exit 1
    }

    printf '%s\n' "$connect_block" | grep -F 'OPENPARROT__EgressBaseUrl: https://openparrotai-egress:8443' >/dev/null || {
        echo "email channel wiring failure: Connect is missing the Egress URL in $rendered_config" >&2
        exit 1
    }
    printf '%s\n' "$connect_block" | awk '
        /^    depends_on:$/ { dependencies=1; next }
        dependencies && /^    [^ ]/ { dependencies=0 }
        dependencies && /^      openparrotai-egress:$/ { egress=1; next }
        egress && /^      [^ ]/ { egress=0 }
        dependencies && egress && /^        condition: service_healthy$/ { found=1 }
        END { exit found ? 0 : 1 }
    ' || {
        echo "email channel wiring failure: Connect must wait for healthy Egress in $rendered_config" >&2
        exit 1
    }
    printf '%s\n' "$connect_block" | grep -E '^      openparrotai-egress-control:( null)?$' >/dev/null || {
        echo "email channel wiring failure: Connect is missing the Egress control network in $rendered_config" >&2
        exit 1
    }

    for token_client_block in "$settings_block" "$egress_block"; do
        printf '%s\n' "$token_client_block" | grep -F 'OPENPARROT__IdentityBaseUrl:' >/dev/null || {
            echo "internal-auth wiring failure: a broker client is missing IdentityBaseUrl in $rendered_config" >&2
            exit 1
        }
    done
    printf '%s\n' "$settings_block" | grep -F 'openparrotai-identity:' >/dev/null
    printf '%s\n' "$egress_block" | grep -F 'openparrotai-identity:' >/dev/null
    printf '%s\n' "$identity_block" | grep -F 'openparrotai-egress-control:' >/dev/null

    printf '%s\n' "$route_block" | grep -F 'openparrotai-egress-control:' >/dev/null
    printf '%s\n' "$settings_block" | grep -F 'openparrotai-egress-control:' >/dev/null
    [ "$(grep -E -c '^      openparrotai-egress-control:( null)?$' "$rendered_config")" -eq 5 ] || {
        echo "egress isolation failure: unexpected control-network membership in $rendered_config" >&2
        exit 1
    }
    if printf '%s\n%s\n' "$route_block" "$settings_block" | grep -F 'openparrotai-public:' >/dev/null; then
        echo "egress isolation failure: Route or Settings retains a public network in $rendered_config" >&2
        exit 1
    fi

    printf '%s\n' "$egress_block" | grep -F 'openparrotai-egress-control:' >/dev/null
    printf '%s\n' "$egress_block" | grep -F 'openparrotai-egress-upstream:' >/dev/null
    [ "$(grep -E -c '^      openparrotai-egress-upstream:( null)?$' "$rendered_config")" -eq 1 ] || {
        echo "egress isolation failure: the Egress upstream network has another service in $rendered_config" >&2
        exit 1
    }
    if printf '%s\n' "$egress_block" | grep -E 'openparrotai-(public|internal|tool-control|tool-upstream):' >/dev/null; then
        echo "egress isolation failure: Egress has an unrelated network in $rendered_config" >&2
        exit 1
    fi

    if printf '%s\n' "$egress_block" | grep -F 'published:' >/dev/null; then
        echo "Egress must not publish a host port" >&2
        exit 1
    fi
done
grep -F 'rootCAs:' "$test_root/local-images/traefik/traefik.yml" >/dev/null
grep -E 'certFile: /mesh/g-[a-f0-9]{24}/traefik-client\.crt' "$test_root/local-images/traefik/traefik.yml" >/dev/null
[ "$(grep -F -c 'image: openparrot.test/fixture@sha256:2222222222222222222222222222222222222222222222222222222222222222' "$local_config")" -ge 4 ]
[ "$(grep -F -c 'image: openparrot.test/fixture@sha256:2222222222222222222222222222222222222222222222222222222222222222' "$home_config")" -ge 4 ]
grep -F 'published: "80"' "$home_config" >/dev/null
if grep -F 'certificatesresolvers.' "$home_config" >/dev/null; then
    echo "home scenario unexpectedly configures ACME" >&2
    exit 1
fi
grep -F 'certificatesresolvers.cloudflare.acme.dnschallenge.provider=cloudflare' "$cloudflare_config" >/dev/null
grep -F 'CF_DNS_API_TOKEN: fixture-cloudflare-token' "$cloudflare_config" >/dev/null
if grep -F 'NAMECHEAP_API_KEY' "$cloudflare_config" >/dev/null; then
    echo "Cloudflare scenario leaks Namecheap settings" >&2
    exit 1
fi
grep -F 'certificatesresolvers.namecheap.acme.dnschallenge.provider=namecheap' "$namecheap_config" >/dev/null
grep -F 'NAMECHEAP_API_KEY: fixture-key' "$namecheap_config" >/dev/null
if grep -F 'CF_DNS_API_TOKEN' "$namecheap_config" >/dev/null; then
    echo "Namecheap scenario leaks Cloudflare settings" >&2
    exit 1
fi

up_test_bin="$test_root/up-test-bin"
up_test_log="$test_root/up-test.log"
mkdir "$up_test_bin"
real_docker=$(command -v docker)
printf '%s\n' \
    '#!/bin/sh' \
    'set -eu' \
    'for argument do' \
    '    [ "$argument" != config ] || exec "$OPENPARROT_TEST_REAL_DOCKER" "$@"' \
    'done' \
    'printf "%s\\n" "$*" >>"$OPENPARROT_TEST_DOCKER_LOG"' \
    'case " $*" in' \
    '    *" exec -T openparrotai-postgres sh -s")' \
    '        input_bytes=$(wc -c)' \
    '        [ "$input_bytes" -gt 0 ] || exit 97' \
    '        ;;' \
    'esac' \
    >"$up_test_bin/docker"
chmod 755 "$up_test_bin/docker"
PATH="$up_test_bin:$validation_bin:$PATH" \
    OPENPARROT_TEST_REAL_DOCKER="$real_docker" \
    OPENPARROT_TEST_DOCKER_LOG="$up_test_log" \
    OPENPARROT_TEST_ROOT="$test_root" \
    OPENPARROT_TEST_REAL_STAT="$real_stat" \
    "$test_root/openparrot" home up --wait --wait-timeout 300 >/dev/null
awk '
    / up -d --wait --wait-timeout 180 openparrotai-postgres$/ { postgres=NR }
    / exec -T openparrotai-postgres sh -s$/ { synchronize=NR }
    / up -d --remove-orphans --wait --wait-timeout 300$/ { application=NR }
    END {
        valid = postgres && synchronize && application
        valid = valid && postgres < synchronize
        valid = valid && synchronize < application
        exit !valid
    }
' "$up_test_log" || {
    echo "startup orchestration did not synchronize PostgreSQL passwords before dependants" >&2
    exit 1
}

wrapper_password=$(env_value "$test_root/home/.env" OPENPARROT_SETTINGS_WRAPPING_CERTIFICATE_PASSWORD)
set_env "$test_root/home/.env" OPENPARROT_SETTINGS_WRAPPING_CERTIFICATE_PASSWORD incorrect-wrapper-password
if PATH="$validation_bin:$PATH" OPENPARROT_TEST_ROOT="$test_root" \
    OPENPARROT_TEST_REAL_STAT="$real_stat" \
    "$test_root/openparrot" home validate >"$test_root/wrapper-password-error.log" 2>&1; then
    echo "validation accepted an incorrect Settings wrapping-certificate password" >&2
    exit 1
fi
grep -F 'cannot decrypt certs/settings-wrapper.pfx' "$test_root/wrapper-password-error.log" >/dev/null || {
    echo "validation did not explain the Settings wrapping-certificate password mismatch" >&2
    exit 1
}
set_env "$test_root/home/.env" OPENPARROT_SETTINGS_WRAPPING_CERTIFICATE_PASSWORD "$wrapper_password"

smoke_test_bin="$test_root/smoke-test-bin"
mkdir "$smoke_test_bin"
# The following single-quoted values are the literal contents of the Docker wrapper.
# shellcheck disable=SC2016
printf '%s\n' \
    '#!/bin/sh' \
    'set -eu' \
    'if [ "$1" = compose ]; then exec "$OPENPARROT_TEST_REAL_DOCKER" "$@"; fi' \
    'case "$*" in' \
    '    *"/api/identity/internal/token"*)' \
    '        case "$*" in *"printenv OPENPARROT__IdentityBaseUrl"*) ;; *) exit 93 ;; esac' \
    '        case "$*" in *"printenv OPENPARROT__Security__InternalMesh__TrustedCaCertificatePath"*) ;; *) exit 92 ;; esac' \
    '        case "$*" in *"printenv OPENPARROT__Security__InternalMesh__ClientCertificatePath"*) ;; *) exit 91 ;; esac' \
    '        case "$*" in *"{\\\"audience\\\":\\\"session\\\"}"*) ;; *) exit 96 ;; esac' \
    '        printf "%s\\n" '\''{"accessToken":"test-service-token"}'\''' \
    '        ;;' \
    '    *"/api/audit/events"*) printf "%s" 201 ;;' \
    '    *) exit 95 ;;' \
    'esac' \
    >"$smoke_test_bin/docker"
# The following single-quoted values are the literal contents of the curl wrapper.
# shellcheck disable=SC2016
printf '%s\n' \
    '#!/bin/sh' \
    'set -eu' \
    '[ "$1" = --cacert ] && [ "$2" = "$OPENPARROT_TEST_ROOT/home/certs/public/openparrot-home-ca.crt" ] && [ "$3" = --no-insecure ] || exit 90' \
    'case "$*" in' \
    '    *"/healthz"*) printf "%s" 200 ;;' \
    '    *"/api/messages"*) printf "%s" 202 ;;' \
    '    *) exit 94 ;;' \
    'esac' \
    >"$smoke_test_bin/curl"
chmod 755 "$smoke_test_bin/docker" "$smoke_test_bin/curl"
run_home_smoke() {
    PATH="$smoke_test_bin:$validation_bin:$PATH" \
        OPENPARROT_TEST_REAL_DOCKER="$real_docker" \
        OPENPARROT_TEST_ROOT="$test_root" \
        OPENPARROT_TEST_REAL_STAT="$real_stat" \
        "$test_root/openparrot" home smoke "$@"
}
run_home_smoke >/dev/null || {
    echo "Home smoke test failed to use the Home CA or request a Session-audience internal token" >&2
    exit 1
}
health_result=$(run_home_smoke --health-only)
printf '%s\n' "$health_result" | grep -Fx 'smoke health check passed: connect=200' >/dev/null

set_env "$test_root/local-images/.env" OPENPARROT_SECURITY_CLIENT_API_KEY short-key
if "$test_root/openparrot" local-images validate >/dev/null 2>&1; then
    echo "validation unexpectedly accepted a weak enabled client API key" >&2
    exit 1
fi

echo "deployment bundle validation passed"
