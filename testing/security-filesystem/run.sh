#!/bin/sh
set -eu

docker compose -f testing/security-filesystem/compose.yml run --rm glibc
docker compose -f testing/security-filesystem/compose.yml run --rm musl
