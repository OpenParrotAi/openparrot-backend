#!/usr/bin/env bash
set -euo pipefail

fixture_root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "${fixture_root}/../.." && pwd)"
mode="${1:-run}"

case "${mode}" in
  run|--config|--egress-only) ;;
  *)
    echo "usage: $0 [run|--config|--egress-only]" >&2
    exit 2
    ;;
esac

state_root="$(mktemp -d "${TMPDIR:-/tmp}/openparrot-security-egress.XXXXXX")"
run_id="$(date -u +%Y%m%d%H%M%S)-$$"

export SECURITY_EGRESS_STATE_DIR="${state_root}"
export SECURITY_EGRESS_PROJECT_NAME="security-egress-${run_id}"
export SECURITY_EGRESS_INTERNAL_KEY="security-egress-internal-key-0000000000000001"
export SECURITY_EGRESS_PROVIDER_KEY="security-egress-provider-key-0000000000000001"

compose=(
  docker compose
  --project-name "${SECURITY_EGRESS_PROJECT_NAME}"
  --project-directory "${fixture_root}"
  -f "${fixture_root}/compose.yml"
)

cleanup() {
  status=$?
  trap - EXIT INT TERM
  if [[ "${status}" -ne 0 && "${mode}" != "--config" ]]; then
    echo "security-egress failed; relevant service logs follow" >&2
    "${compose[@]}" logs --no-color --tail 200 \
      openparrotai-egress >&2 || true
  fi
  if [[ "${KEEP_STACK:-0}" == "1" && "${mode}" != "--config" ]]; then
    echo "Keeping ${SECURITY_EGRESS_PROJECT_NAME}; certificates: ${state_root}"
    echo "Clean it with: SECURITY_EGRESS_STATE_DIR=${state_root} docker compose --project-name ${SECURITY_EGRESS_PROJECT_NAME} -f ${fixture_root}/compose.yml down --volumes --remove-orphans"
  else
    "${compose[@]}" --profile test-tools down --volumes --remove-orphans --rmi local >/dev/null 2>&1 || true
    case "${state_root}" in
      "${TMPDIR:-/tmp}"/openparrot-security-egress.*)
        rm -rf -- "${state_root}"
        ;;
      *)
        echo "refusing to remove unexpected fixture state path: ${state_root}" >&2
        ;;
    esac
  fi
  exit "${status}"
}
trap cleanup EXIT INT TERM

command -v docker >/dev/null
command -v openssl >/dev/null
docker compose version >/dev/null

"${repo_root}/deployments/common/scripts/generate-internal-pki.sh" \
  "${state_root}/internal" >/dev/null 2>&1
"${repo_root}/deployments/common/scripts/manage-jwt-keys.sh" \
  prepare "${state_root}/jwt" security-egress >/dev/null 2>&1
# Public trust/leaf certificates must be readable by the non-root service.
chmod 644 "${state_root}/internal/"*.crt

openssl req -x509 -newkey rsa:2048 -nodes -sha256 -days 2 \
  -subj "/CN=OpenParrot security-egress fixture CA/O=OpenParrotAI Test" \
  -keyout "${state_root}/security-egress-ca.key" \
  -out "${state_root}/security-egress-ca.crt" >/dev/null 2>&1

openssl req -newkey rsa:2048 -nodes -sha256 \
  -subj "/CN=provider.test/O=OpenParrotAI Test" \
  -keyout "${state_root}/upstream.key" \
  -out "${state_root}/upstream.csr" >/dev/null 2>&1

printf '%s\n' \
  'basicConstraints=critical,CA:false' \
  'keyUsage=critical,digitalSignature,keyEncipherment' \
  'extendedKeyUsage=serverAuth' \
  'subjectAltName=DNS:provider.test,DNS:public.test,DNS:rebind.test,DNS:denied-provider.test' \
  >"${state_root}/upstream.ext"

openssl x509 -req -sha256 -days 2 \
  -in "${state_root}/upstream.csr" \
  -CA "${state_root}/security-egress-ca.crt" \
  -CAkey "${state_root}/security-egress-ca.key" \
  -CAcreateserial \
  -extfile "${state_root}/upstream.ext" \
  -out "${state_root}/upstream.crt" >/dev/null 2>&1

chmod 600 "${state_root}"/*.key
chmod 644 "${state_root}"/*.crt

if [[ "${mode}" == "--config" ]]; then
  "${compose[@]}" --profile test-tools config --quiet
  echo "security-egress Compose configuration is valid"
  exit 0
fi

cd "${repo_root}"
# The real Egress image runs as UID 10001. Provision only its disposable
# fixture leaf; keep the key private rather than making every key readable.
docker run --rm --network none --read-only --user 0:0 \
  --cap-drop ALL --cap-add CHOWN --cap-add FOWNER \
  --security-opt no-new-privileges:true --pids-limit 16 --memory 32m --cpus 0.5 \
  --mount "type=bind,src=${state_root}/internal/egress.key,dst=/fixture-egress.key" \
  python:3.12-slim python -c \
  'import os; os.chown("/fixture-egress.key", 10001, 10001); os.chmod("/fixture-egress.key", 0o600)'
"${compose[@]}" up -d --build --wait \
  upstream-fixture \
  settings-fixture \
  openparrotai-egress
"${compose[@]}" --profile test-tools run --rm --no-deps \
  acceptance python /fixture/acceptance.py

"${compose[@]}" --profile test-tools run --rm route-network-probe
"${compose[@]}" --profile test-tools run --rm settings-network-probe

"${compose[@]}" stop --timeout 10 openparrotai-egress
"${compose[@]}" --profile test-tools run --rm broker-down-probe

echo "PASS security-egress acceptance"
