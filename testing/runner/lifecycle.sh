#!/usr/bin/env bash
set -euo pipefail

testing_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
repo_root="$(cd "${testing_root}/.." && pwd)"
mode="${1:-smoke}"
run_id="$(date -u +%Y%m%d%H%M%S)-$$"

export OPENPARROT_E2E_RUN_ID="${run_id}"
export COMPOSE_PROJECT_NAME="openparrot-e2e-${run_id}"
export E2E_REPORT_RUN_ID="${mode}-${run_id}"

set -a
# shellcheck disable=SC1091
source "${testing_root}/config/e2e.env"
set +a

if [[ ! -s "${repo_root}/docker/jwt/active-kid" ]]; then
  "${repo_root}/deployments/common/scripts/manage-jwt-keys.sh" prepare "${repo_root}/docker/jwt" >/dev/null
fi

report_dir="${testing_root}/reports/${E2E_REPORT_RUN_ID}"
mkdir -p "${report_dir}"

compose=(
  docker compose
  --env-file "${testing_root}/config/e2e.env"
  -f "${repo_root}/docker/compose.local-source.yml"
  -f "${testing_root}/compose/docker-compose.e2e.yml"
)

finish() {
  status=$?
  "${compose[@]}" logs --no-color >"${report_dir}/compose.log" 2>&1 || true
  if [[ "${KEEP_STACK:-0}" == "1" ]]; then
    echo "Keeping E2E stack ${COMPOSE_PROJECT_NAME}; reports: ${report_dir}"
  else
    "${compose[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true
  fi
  exit "${status}"
}
trap finish EXIT INT TERM

cd "${repo_root}"
python3 "${testing_root}/runner/coverage.py"
"${compose[@]}" up -d --build --wait

if [[ "${mode}" == "schema-readonly" ]]; then
  python3 "${testing_root}/runner/run_schemathesis.py" --profile readonly
else
  python3 "${testing_root}/runner/run.py" --run "${mode}" --skip-coverage
fi
