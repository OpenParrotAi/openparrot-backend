#!/usr/bin/env bash
# Test the native library shipped in a locally built service image.
set -Eeuo pipefail

[[ $# == 2 ]] || { echo "Usage: $0 SERVICE_IMAGE RUNTIME_IDENTIFIER" >&2; exit 2; }
image=$1
rid=$2
case "$rid" in
    linux-x64|linux-musl-x64) platform=linux/amd64 ;;
    linux-arm64|linux-musl-arm64) platform=linux/arm64 ;;
    *) echo "Unsupported runtime identifier: $rid" >&2; exit 2 ;;
esac
root=$(CDPATH='' cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
test_root=$(mktemp -d)
trap 'rm -rf -- "$test_root"' EXIT
chmod 755 "$test_root"
dotnet publish "$root/testing/imaging-smoke/OpenParrot.ImagingSmoke.csproj" \
    -c Release -r "$rid" --self-contained false \
    --artifacts-path "$test_root/artifacts" -o "$test_root/publish"
mkdir "$test_root/managed"
# Deliberately omit native libraries: the test must load them from the service image.
cp "$test_root/publish/"*.dll "$test_root/publish/"*.json "$test_root/managed/"
docker run --rm --platform "$platform" --network none --read-only \
    --cap-drop ALL --security-opt no-new-privileges --user 10001:10001 --tmpfs /tmp \
    -e LD_LIBRARY_PATH=/app \
    --mount "type=bind,src=$test_root/managed,dst=/test,readonly" \
    --mount "type=bind,src=$root/services/OpenParrot.Tests/Fixtures/Images,dst=/fixtures,readonly" \
    --entrypoint dotnet "$image" /test/OpenParrot.ImagingSmoke.dll /fixtures
