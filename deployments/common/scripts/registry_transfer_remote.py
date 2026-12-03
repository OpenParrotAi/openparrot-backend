"""Registry lifecycle and image verification, executed in memory over SSH."""

from __future__ import annotations

import json
import re
import socket
import subprocess


# Verified against the official library/registry:3 index on Docker Hub.
REGISTRY_IMAGE = "docker.io/library/registry:3@sha256:ddf754342cfc8acc51a56d5d0ab6af06826461864460636d8bd5c546dab2a7b8"
RESOURCE = "openparrot-image-transfer"
LABEL_KEY = "ai.openparrot.image-transfer"
LABEL_VALUE = "1"
NETWORK_OPTIONS = {"com.docker.network.bridge.host_binding_ipv4": "127.0.0.1",
                   "com.docker.network.bridge.gateway_mode_ipv4": "nat"}
ARCHITECTURES = {"x86_64": "amd64", "amd64": "amd64", "aarch64": "arm64", "arm64": "arm64"}
DOCKER = ["docker", "--host", "unix:///var/run/docker.sock"]


class TransferError(Exception):
    """Messages may be shown to users; subprocess output must never be included."""


class Commands:
    def run(self, argv, label, timeout=60):
        try:
            result = subprocess.run(argv, capture_output=True, text=True, timeout=timeout)
        except (OSError, subprocess.TimeoutExpired):
            raise TransferError(f"{label} could not complete") from None
        if result.returncode:
            raise TransferError(f"{label} failed; check server Docker access, image availability and port conflicts")
        return result.stdout


def docker(commands, arguments, label, timeout=60):
    return commands.run(DOCKER + arguments, label, timeout=timeout)


def document(value):
    try:
        return json.loads(value)
    except (ValueError, TypeError):
        raise TransferError("invalid Docker response") from None


def inspect_host(commands):
    info = document(docker(commands, ["info", "--format", "{{json .}}"], "Docker host inspection"))
    if not isinstance(info, dict) or info.get("OSType") != "linux":
        raise TransferError("the remote system Docker daemon must run Linux")
    version = str(info.get("ServerVersion", ""))
    match = re.match(r"^(\d+)\.", version)
    if not match or int(match[1]) < 28:
        raise TransferError("Docker Engine 28 or newer is required for loopback port isolation")
    architecture = ARCHITECTURES.get(info.get("Architecture"))
    if not architecture:
        raise TransferError("the server architecture must be linux/amd64 or linux/arm64")
    return {"platform": "linux/" + architecture}


def resource(commands, kind):
    field = "Names" if kind == "container" else "Name"
    arguments = [kind, "ls"]
    if kind == "container":
        arguments.append("--all")
    names = docker(commands, arguments + ["--format", "{{." + field + "}}"], "registry resource inventory")
    if RESOURCE not in names.splitlines():
        return None
    result = document(docker(commands, [kind, "inspect", RESOURCE], "registry resource inspection"))
    if not isinstance(result, list) or len(result) != 1 or not isinstance(result[0], dict):
        raise TransferError("invalid registry resource response")
    return result[0]


def owned(info):
    return isinstance(info.get("Labels"), dict) and info["Labels"].get(LABEL_KEY) == LABEL_VALUE


def validate_resources(volume, network, container, port):
    if volume is not None and (not owned(volume) or volume.get("Driver") != "local"
                               or volume.get("Options") not in (None, {})):
        raise TransferError("registry volume name/configuration conflict")
    if network is not None:
        if (not owned(network) or network.get("Driver") != "bridge" or network.get("Internal")
                or network.get("EnableIPv6") or network.get("Options") != NETWORK_OPTIONS):
            raise TransferError("registry network name/configuration conflict")
        peers = network.get("Containers") or {}
        if any(peer.get("Name") != RESOURCE for peer in peers.values()):
            raise TransferError("registry network contains unrelated containers")
    if container is None:
        return
    config = container.get("Config") or {}
    host = container.get("HostConfig") or {}
    mounts = container.get("Mounts") or []
    networks = (container.get("NetworkSettings") or {}).get("Networks") or {}
    if (volume is None or network is None or not owned(config) or config.get("Image") != REGISTRY_IMAGE
            or host.get("NetworkMode") != RESOURCE or set(networks) != {RESOURCE}
            or host.get("Privileged") or host.get("CapAdd")
            or host.get("PublishAllPorts")
            or host.get("RestartPolicy", {}).get("Name") != "unless-stopped"
            or host.get("PortBindings") != {"5000/tcp": [{"HostIp": "127.0.0.1", "HostPort": str(port)}]}
            or len(mounts) != 1 or mounts[0].get("Type") != "volume"
            or mounts[0].get("Name") != RESOURCE or mounts[0].get("Destination") != "/var/lib/registry"
            or not mounts[0].get("RW")):
        raise TransferError("registry container name/configuration conflict")
    environment = config.get("Env") or []
    required = {"REGISTRY_HTTP_ADDR=0.0.0.0:5000", "REGISTRY_STORAGE_FILESYSTEM_ROOTDIRECTORY=/var/lib/registry",
                "OTEL_TRACES_EXPORTER=none"}
    if not required.issubset(environment) or any(
            item.startswith("REGISTRY_") and item not in required for item in environment):
        raise TransferError("registry environment configuration conflict")


def ensure_registry(commands, port):
    inspect_host(commands)
    volume = resource(commands, "volume")
    network = resource(commands, "network")
    container = resource(commands, "container")
    validate_resources(volume, network, container, port)
    if container is not None:
        image = document(docker(commands, ["image", "inspect", REGISTRY_IMAGE], "registry image inspection"))
        if (not isinstance(image, list) or len(image) != 1 or container.get("Image") != image[0].get("Id")
                or any(container.get("Config", {}).get(key) != image[0].get("Config", {}).get(key)
                       for key in ("Entrypoint", "Cmd"))):
            raise TransferError("registry image or entrypoint configuration conflict")
    if container is not None and container.get("State", {}).get("Running"):
        return
    if container is not None:
        # Docker checks the configured binding when restarting. A bind probe here
        # can misidentify sockets in TIME_WAIT after the registry was stopped.
        docker(commands, ["container", "start", RESOURCE], "registry start")
        return
    with socket.socket() as listener:
        try:
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            listener.bind(("127.0.0.1", port))
        except OSError:
            raise TransferError("remote registry port is already in use") from None
    label = LABEL_KEY + "=" + LABEL_VALUE
    if volume is None:
        docker(commands, ["volume", "create", "--label", label, RESOURCE], "registry volume creation")
    if network is None:
        docker(commands, ["network", "create", "--driver", "bridge", "--label", label,
                          "--opt", "com.docker.network.bridge.host_binding_ipv4=127.0.0.1",
                          "--opt", "com.docker.network.bridge.gateway_mode_ipv4=nat", RESOURCE],
               "registry network creation")
    # Fail before publishing a container if daemon defaults add unexpected
    # routing settings or resources were changed concurrently.
    validate_resources(resource(commands, "volume"), resource(commands, "network"),
                       resource(commands, "container"), port)
    docker(commands, ["image", "pull", REGISTRY_IMAGE], "official registry image pull", timeout=900)
    docker(commands, ["container", "run", "--detach", "--name", RESOURCE, "--label", label,
                      "--network", RESOURCE, "--restart", "unless-stopped",
                      "--publish", f"127.0.0.1:{port}:5000",
                      "--volume", RESOURCE + ":/var/lib/registry",
                      "--env", "REGISTRY_HTTP_ADDR=0.0.0.0:5000",
                      "--env", "REGISTRY_STORAGE_FILESYSTEM_ROOTDIRECTORY=/var/lib/registry",
                      "--env", "OTEL_TRACES_EXPORTER=none", "--pull", "never", REGISTRY_IMAGE], "registry container creation")


def verify_images(commands, images, port):
    platform = inspect_host(commands)["platform"]
    if not isinstance(images, dict) or len(images) != 9:
        raise TransferError("expected nine destination images")
    for name, reference in images.items():
        if (not isinstance(name, str) or not re.fullmatch(r"[a-z]+(?:-[a-z]+)*", name)
                or not isinstance(reference, str) or not re.fullmatch(
                    rf"localhost:{port}/openparrot-{re.escape(name)}@sha256:[0-9a-f]{{64}}", reference)):
            raise TransferError("invalid destination image reference")
    for reference in images.values():
        docker(commands, ["image", "pull", "--platform", platform, reference], "backend image pull", timeout=1800)
        value = document(docker(commands, ["image", "inspect", reference], "backend image verification"))
        if (not isinstance(value, list) or len(value) != 1 or not isinstance(value[0], dict)
                or reference not in (value[0].get("RepoDigests") or [])
                or value[0].get("Os") != "linux" or value[0].get("Architecture") != platform.split("/")[1]):
            raise TransferError("backend image digest or platform verification failed")


def entry(request, commands=None):
    commands = commands or Commands()
    try:
        port = request.get("port")
        if type(port) is not int or not 1024 <= port <= 65535:
            raise TransferError("registry port must be between 1024 and 65535")
        action = request.get("action")
        if action == "inspect":
            response = inspect_host(commands)
        elif action == "ensure":
            ensure_registry(commands, port)
            response = {"ready": True}
        elif action == "verify":
            verify_images(commands, request.get("images"), port)
            response = {"verified": True}
        else:
            raise TransferError("unknown registry transfer action")
        print(json.dumps(response), flush=True)
        return 0
    except TransferError as error:
        print(json.dumps({"error": str(error)}), flush=True)
        return 1
    except (OSError, ValueError, TypeError, AttributeError, KeyError):
        # Keep remote Docker diagnostics and potentially sensitive config out of SSH output.
        print(json.dumps({"error": "registry transfer action failed; check Docker version/access, registry resource configuration, ports and image availability"}), flush=True)
        return 1
