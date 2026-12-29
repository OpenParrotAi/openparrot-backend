#!/bin/sh

set -eu

ingress_url=${OPENPARROT_INGRESS_URL:-http://127.0.0.1:5091}
ingress_ca_cert=${OPENPARROT_INGRESS_CA_CERT:-}
client_api_key=${OPENPARROT_API_KEY:-${OPENPARROT_SECURITY_CLIENT_API_KEY:-}}
access_token=${OPENPARROT_SMOKE_ACCESS_TOKEN:-}
internal_mtls=${OPENPARROT_SMOKE_INTERNAL_MTLS:-true}
agent_id=${OPENPARROT_SMOKE_AGENT_ID:-jarvis}
user_id=${OPENPARROT_SMOKE_USER_ID:-smoke-test}
smoke_tool_name=${OPENPARROT_SMOKE_TOOL_NAME:-}
smoke_tool_trigger=${OPENPARROT_SMOKE_TOOL_TRIGGER:-[smoke-tool]}
message_text=${OPENPARROT_SMOKE_MESSAGE:-smoke test}
timestamp=$(date -u +%Y-%m-%dT%H:%M:%SZ)
correlation_id=${OPENPARROT_SMOKE_CORRELATION_ID:-smoke-$(date -u +%Y%m%d%H%M%S)-$$}
run_json=
run_id=
run_status=
message_payload=
internal_bearer_token=
internal_auth_header_name=
internal_auth_header_value=

if [ -n "$smoke_tool_name" ] && [ "$message_text" = "smoke test" ]; then
    message_text="$smoke_tool_trigger run $smoke_tool_name"
fi

ingress_curl() {
    set -- --noproxy '*' -sS -o /dev/null -w '%{http_code}' "$@"
    if [ -n "$ingress_ca_cert" ]; then
        set -- --cacert "$ingress_ca_cert" --no-insecure "$@"
    fi
    curl "$@"
}

docker_route_mtls_curl() {
    docker exec openparrotai-route sh -lc '
        ca=$(printenv OPENPARROT__Security__InternalMesh__TrustedCaCertificatePath)
        cert_path=$(printenv OPENPARROT__Security__InternalMesh__ClientCertificatePath)
        case "$cert_path" in
            *.crt|*.pem)
                key_path=${cert_path%.*}.key
                ;;
            *)
                echo "unsupported internal mesh certificate path: $cert_path" >&2
                exit 1
                ;;
        esac
        curl --silent --show-error --fail --noproxy "*" \
            --cacert "$ca" --cert "$cert_path" --key "$key_path" "$@"
    ' sh "$@"
}

docker_route_curl() {
    docker exec openparrotai-route curl "$@"
}

fetch_internal_bearer_token() {
    if [ -n "$internal_bearer_token" ]; then
        return 0
    fi

    token_json=$(docker exec openparrotai-route sh -lc '
        identity_base_url=$(printenv OPENPARROT__IdentityBaseUrl)
        ca=$(printenv OPENPARROT__Security__InternalMesh__TrustedCaCertificatePath)
        cert_path=$(printenv OPENPARROT__Security__InternalMesh__ClientCertificatePath)
        case "$cert_path" in
            *.crt|*.pem)
                key_path=${cert_path%.*}.key
                ;;
            *)
                echo "unsupported internal mesh certificate path: $cert_path" >&2
                exit 1
                ;;
        esac
        curl --silent --show-error --fail --noproxy "*" \
            --cacert "$ca" --cert "$cert_path" --key "$key_path" \
            -H "Content-Type: application/json" \
            -d "{\"audience\":\"session\"}" \
            "$identity_base_url/api/identity/internal/token"
    ' 2>/dev/null) || true

    internal_bearer_token=$(printf '%s' "$token_json" | sed -n 's/.*"accessToken":"\([^"]*\)".*/\1/p')
    [ -n "$internal_bearer_token" ]
}

configure_internal_auth() {
    if fetch_internal_bearer_token; then
        internal_auth_header_name=Authorization
        internal_auth_header_value="Bearer $internal_bearer_token"
        return 0
    fi

    fail "internal auth setup failed: could not obtain certificate-authenticated internal bearer token"
}

fail() {
    echo "$1" >&2
    exit 1
}

escape_json() {
    printf '%s' "$1" | sed 's/\\/\\\\/g; s/"/\\"/g'
}

wait_for_run_completion() {
    run_json=
    run_id=
    run_status=

    for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do
        run_json=$(docker_route_mtls_curl \
            -H "$internal_auth_header_name: $internal_auth_header_value" \
            "https://openparrotai-session:8443/api/runs/by-correlation/$correlation_id") || true

        if printf '%s' "$run_json" | grep -q '"runId"'; then
            run_id=$(printf '%s' "$run_json" | sed -n 's/.*"runId":"\([^"]*\)".*/\1/p')
            run_status=$(printf '%s' "$run_json" | sed -n 's/.*"status":"\([^"]*\)".*/\1/p')
            if [ "$run_status" = "Completed" ] || [ "$run_status" = "Failed" ]; then
                return 0
            fi
        fi

        sleep 1
    done

    return 1
}

case "$#:${1:-}" in
    0:) health_only=false ;;
    1:--health-only) health_only=true ;;
    *) fail "usage: smoke [--health-only]" ;;
esac

connect_health_code=$(ingress_curl "$ingress_url/healthz")
if [ "$connect_health_code" != "200" ]; then
    fail "connect health check failed: expected 200, got $connect_health_code"
fi
if [ "$health_only" = "true" ]; then
    echo "smoke health check passed: connect=200"
    exit 0
fi

if [ -n "$access_token" ]; then
    case "$access_token" in
        *[!A-Za-z0-9._-]*) fail "OPENPARROT_SMOKE_ACCESS_TOKEN must be a user access token" ;;
    esac
    [ -n "${OPENPARROT_SMOKE_USER_ID:-}" ] && [ -n "${OPENPARROT_SMOKE_AGENT_ID:-}" ] || \
        fail "user-token smoke requires OPENPARROT_SMOKE_USER_ID and OPENPARROT_SMOKE_AGENT_ID"
    ingress_auth_header="Authorization: Bearer $access_token"
else
    [ -n "$client_api_key" ] || fail "set OPENPARROT_SMOKE_ACCESS_TOKEN or OPENPARROT_SECURITY_CLIENT_API_KEY (or OPENPARROT_API_KEY)"
    ingress_auth_header="X-OpenParrot-ApiKey: $client_api_key"
fi

if [ "$internal_mtls" = "true" ]; then
    configure_internal_auth
fi

message_payload=$(printf '{"agentId":"%s","userId":"%s","message":"%s","channel":"App","requestedAt":"%s","correlationId":"%s"}' \
    "$(escape_json "$agent_id")" \
    "$(escape_json "$user_id")" \
    "$(escape_json "$message_text")" \
    "$timestamp" \
    "$(escape_json "$correlation_id")")

message_code=$(printf '%s\n' "$ingress_auth_header" | ingress_curl \
    -X POST "$ingress_url/api/messages" \
    -H @- \
    -H 'Content-Type: application/json' \
    -d "$message_payload")
if [ "$message_code" != "202" ]; then
    if [ "$message_code" = "403" ]; then
        if [ -z "$access_token" ]; then
            fail "message ingress check failed: expected 202, got 403. Connect health passed (200). The message sent with the integration key was denied.
For startup only, run smoke --health-only.
For a full test, set OPENPARROT_SMOKE_ACCESS_TOKEN, OPENPARROT_SMOKE_USER_ID and OPENPARROT_SMOKE_AGENT_ID for an active user with access to the agent."
        fi
        fail "message ingress check failed: expected 202, got 403. Check that the user is active and has access to the selected agent."
    fi
    fail "message ingress check failed: expected 202, got $message_code"
fi

audit_result=skipped
if [ "$internal_mtls" = "true" ]; then
    audit_code=$(docker_route_mtls_curl -o /dev/null -w '%{http_code}' \
        -X POST https://openparrotai-session:8443/api/audit/events \
        -H "$internal_auth_header_name: $internal_auth_header_value" \
        -H 'Content-Type: application/json' \
        -d "{\"eventId\":\"\",\"service\":\"smoke-test\",\"scope\":\"audit\",\"action\":\"internal-audit-write\",\"agentId\":\"$(escape_json "$agent_id")\",\"userId\":\"$(escape_json "$user_id")\",\"status\":\"ok\",\"details\":\"docker smoke test\",\"timestamp\":\"$timestamp\"}")
    if [ "$audit_code" != "201" ]; then
        fail "session audit check failed: expected 201, got $audit_code"
    fi
    audit_result=201
fi

if [ -n "$smoke_tool_name" ]; then
    if ! wait_for_run_completion; then
        fail "smoke check failed: no completed run found for correlationId $correlation_id"
    fi

    if [ -z "$run_id" ]; then
        fail "smoke check failed: no run found for correlationId $correlation_id"
    fi

    if [ "$run_status" != "Completed" ]; then
        echo "$run_json" >&2
        fail "smoke check failed: expected Completed run, got ${run_status:-unknown}"
    fi
fi

if [ -n "$smoke_tool_name" ]; then
    steps_json=$(docker_route_mtls_curl \
        -H "$internal_auth_header_name: $internal_auth_header_value" \
        "https://openparrotai-session:8443/api/runs/$run_id/steps")

    if ! printf '%s' "$steps_json" | grep -q '"name":"'"$smoke_tool_name"'"'; then
        echo "$steps_json" >&2
        fail "tool smoke check failed: run steps do not include tool $smoke_tool_name"
    fi

    if ! printf '%s' "$steps_json" | grep -q '"stepType":"ToolCallCompleted"'; then
        echo "$steps_json" >&2
        fail "tool smoke check failed: no completed tool call step found"
    fi

fi

echo "smoke test passed: connect=200 ingress=202 session-audit=$audit_result${smoke_tool_name:+ tool=$smoke_tool_name}${run_id:+ run=$run_id}"
