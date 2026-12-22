#!/usr/bin/env bash

# Shared, declarative production-image definitions. Source this file rather
# than duplicating an image's Docker build arguments in another release tool.

openparrot_image_names() {
    printf '%s\n' \
        connect \
        workspace \
        route \
        session \
        settings \
        identity \
        egress \
        monitor \
        monitor-socket-proxy
}

openparrot_service_image_names() {
    openparrot_image_names
}

openparrot_image_exists() {
    local requested_image=$1
    local image_name
    while IFS= read -r image_name; do
        [[ $image_name == "$requested_image" ]] && return 0
    done < <(openparrot_image_names)
    return 1
}

# Invoke CALLBACK IMAGE_NAME DOCKERFILE [BUILD_ARGUMENT ...] for IMAGE_NAME.
openparrot_apply_image_spec() {
    local image_name=$1
    local callback=$2

    case "$image_name" in
        connect)
            "$callback" connect docker/Dockerfile.service \
                --build-arg SERVICE_PROJECT=services/OpenParrot.Connect/OpenParrot.Connect.csproj \
                --build-arg SERVICE_DLL=OpenParrot.Connect.dll \
                --build-arg RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3
            ;;
        workspace)
            "$callback" workspace docker/Dockerfile.service \
                --build-arg SERVICE_PROJECT=services/OpenParrot.Workspace/OpenParrot.Workspace.csproj \
                --build-arg SERVICE_DLL=OpenParrot.Workspace.dll \
                --build-arg RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3
            ;;
        route)
            "$callback" route docker/Dockerfile.service \
                --build-arg SERVICE_PROJECT=services/OpenParrot.Route/OpenParrot.Route.csproj \
                --build-arg SERVICE_DLL=OpenParrot.Route.dll \
                --build-arg RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3
            ;;
        session)
            "$callback" session docker/Dockerfile.service \
                --build-arg SERVICE_PROJECT=services/OpenParrot.Session/OpenParrot.Session.csproj \
                --build-arg SERVICE_DLL=OpenParrot.Session.dll \
                --build-arg RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3
            ;;
        settings)
            "$callback" settings docker/Dockerfile.service \
                --build-arg SERVICE_PROJECT=services/OpenParrot.Settings/OpenParrot.Settings.csproj \
                --build-arg SERVICE_DLL=OpenParrot.Settings.dll \
                --build-arg RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3
            ;;
        identity)
            "$callback" identity docker/Dockerfile.service \
                --build-arg SERVICE_PROJECT=services/OpenParrot.Identity/OpenParrot.Identity.csproj \
                --build-arg SERVICE_DLL=OpenParrot.Identity.dll \
                --build-arg RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3
            ;;
        egress)
            "$callback" egress docker/Dockerfile.service \
                --build-arg SERVICE_PROJECT=services/OpenParrot.Egress/OpenParrot.Egress.csproj \
                --build-arg SERVICE_DLL=OpenParrot.Egress.dll \
                --build-arg RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3
            ;;
        monitor)
            "$callback" monitor docker/Dockerfile.service \
                --build-arg SERVICE_PROJECT=services/OpenParrot.Monitor/OpenParrot.Monitor.csproj \
                --build-arg SERVICE_DLL=OpenParrot.Monitor.dll \
                --build-arg RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3
            ;;
        monitor-socket-proxy)
            "$callback" monitor-socket-proxy docker/Dockerfile.service \
                --build-arg SERVICE_PROJECT=services/OpenParrot.Monitor.SocketProxy/OpenParrot.Monitor.SocketProxy.csproj \
                --build-arg SERVICE_DLL=OpenParrot.Monitor.SocketProxy.dll \
                --build-arg RUNTIME_IMAGE=ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3
            ;;
        *)
            echo "unknown OpenParrot image: $image_name" >&2
            return 1
            ;;
    esac
}
