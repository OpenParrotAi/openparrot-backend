#!/bin/sh

set -eu

repo_root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)

assert_compose_safety() {
    compose_file=$1
    env_file=$2
    source_compose=$3

    OPENPARROT_DOCKER_SOCKET_GID=956 \
    docker compose \
        --env-file "$env_file" \
        -f "$compose_file" \
        config --format json |
        OPENPARROT_SOURCE_COMPOSE="$source_compose" python3 -c '
import json
import os
import sys

services = json.load(sys.stdin)["services"]
if os.environ["OPENPARROT_SOURCE_COMPOSE"] == "1":
    ports = services["traefik"]["ports"]
    if not ports or any(port.get("host_ip") != "127.0.0.1" for port in ports):
        raise SystemExit("local source ingress must bind only to loopback")
expected = {"openparrotai-" + name for name in
            ("connect", "workspace", "route", "session", "settings", "identity",
             "egress", "monitor", "monitor-socket-proxy", "postgres")}
if set(services) - {"traefik", "openparrotai-website"} != expected:
    raise SystemExit("local Compose service inventory differs from the supported stack")
proxy = services["openparrotai-monitor-socket-proxy"]
if proxy.get("user") != "10001:10001" or "956" not in map(str, proxy.get("group_add", [])):
    raise SystemExit("monitor socket proxy must run non-root with the configured Docker socket group")
'
}

assert_compose_safety \
    "$repo_root/docker/compose.local-source.yml" \
    "$repo_root/docker/.env.local.example" 1
assert_compose_safety \
    "$repo_root/deployments/local-images/compose.yml" \
    "$repo_root/deployments/local-images/defaults/openparrot.env" 0

admin_password=$(sed -n 's/^OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_PASSWORD=//p' \
    "$repo_root/docker/.env.local.example")
password_length=${#admin_password}
[ "$password_length" -ge 8 ] && [ "$password_length" -le 256 ] || {
    echo "local bootstrap administrator password example must contain 8 to 256 characters" >&2
    exit 1
}

python3 "$repo_root/docker/tests/devcontainer-safety.test.py"

echo "local Compose safety checks passed"
