#!/usr/bin/env python3
"""Provision local Docker ACME storage without downloading or starting an image."""

import json
import os
import re
import stat
import subprocess
import sys
from contextlib import contextmanager
from pathlib import Path


def docker(*args):
    return subprocess.check_output(["docker", *args], text=True, timeout=30)


def storage(model):
    mounts = [v for v in model["services"]["traefik"]["volumes"]
              if v["target"] == "/letsencrypt"]
    if len(mounts) != 1 or mounts[0]["type"] != "volume":
        raise ValueError("ACME storage must be a named Docker volume")
    volume = model["volumes"][mounts[0]["source"]]
    name = volume["name"]
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_.-]+", name):
        raise ValueError("invalid ACME volume name")
    if volume.get("driver", "local") != "local" or volume.get("driver_opts"):
        raise ValueError("ACME provisioning requires a local volume without driver options")
    return name, mounts[0]["source"], volume.get("external", False)


@contextmanager
def directory_fd(path):
    # Walk each ancestor without following symlinks, including the mount root.
    if not path.startswith("/") or any(p in (".", "..", "") for p in path.split("/")[1:]):
        raise ValueError("unsafe ACME mount path")
    fd = os.open("/", os.O_RDONLY | os.O_DIRECTORY)
    try:
        for component in path.split("/")[1:]:
            next_fd = os.open(component, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=fd)
            os.close(fd)
            fd = next_fd
        yield fd
    finally:
        os.close(fd)


def permissions(path, provision):
    with directory_fd(path) as directory:
        flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
        if provision:
            flags |= os.O_CREAT
        fd = os.open("acme.json", flags, 0o600, dir_fd=directory)
        try:
            info = os.fstat(fd)
            if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
                raise ValueError("acme.json must be a regular file without hard links")
            if provision:
                # Never truncate an existing account or certificates.
                os.fchown(fd, 65532, 10001)
                os.fchmod(fd, 0o600)
                os.fchown(directory, 65532, 10001)
                os.fchmod(directory, 0o700)
            for handle, mode in ((directory, 0o700), (fd, 0o600)):
                info = os.fstat(handle)
                if (info.st_uid, info.st_gid, stat.S_IMODE(info.st_mode)) != (65532, 10001, mode):
                    raise ValueError("ACME ownership/mode is invalid; run provision-permissions as root")
        finally:
            os.close(fd)


def main(action, model):
    name, key, external = storage(model)
    # Mountpoint paths belong to the daemon host, never to a remote Docker context.
    context = os.environ.get("DOCKER_CONTEXT")
    endpoint = None if context else os.environ.get("DOCKER_HOST")
    if not endpoint:
        endpoint = json.loads(docker("context", "inspect", *([context] if context else [])))[0]["Endpoints"]["docker"]["Host"]
    if endpoint not in ("unix:///var/run/docker.sock", "unix:///run/docker.sock"):
        raise ValueError("ACME provisioning requires the local system Docker socket")
    if action == "provision":
        if os.geteuid() != 0:
            raise ValueError("ACME provisioning requires root")
        # Check existence first; never implicitly create a declared external volume.
        names = docker("volume", "ls", "--format", "{{.Name}}").splitlines()
        if name not in names:
            if external:
                raise ValueError("external ACME volume does not exist")
            docker("volume", "create", "--label", "com.docker.compose.project=" + model["name"],
                   "--label", "com.docker.compose.volume=" + key, name)
    volume = json.loads(docker("volume", "inspect", name))[0]
    if volume["Driver"] != "local" or volume.get("Options"):
        raise ValueError("ACME volume must use the local driver without options")
    if action == "runtime-check":
        # Traefik DHI has no shell. Reuse Python from the already required,
        # release-pinned Egress image, with Traefik's UID and no service secrets.
        image = model["services"]["openparrotai-egress"]["image"]
        docker("run", "--rm", "--pull=never", "--network=none", "--read-only",
               "--user=65532:10001", "--cap-drop=ALL", "--security-opt=no-new-privileges",
               "--pids-limit=16", "--memory=64m", "--cpus=0.5",
               "--mount", f"type=volume,src={name},dst=/letsencrypt,volume-nocopy",
               "--mount", f"type=bind,src={Path(__file__).resolve()},dst=/acme-check.py,readonly",
               "--entrypoint=/usr/bin/python3", image, "/acme-check.py", "probe")
    elif os.geteuid() == 0:
        permissions(volume["Mountpoint"], action == "provision")
    else:
        print("ACME volume exists; up will check access as Traefik UID 65532")


def probe(path):
    permissions(path, False)
    with directory_fd(path) as directory:
        # Open for read/write without changing account or certificate contents.
        fd = os.open("acme.json", os.O_RDWR | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory)
        os.close(fd)
        if not os.access(".", os.W_OK, dir_fd=directory):
            raise ValueError("ACME directory is not writable by Traefik")


if __name__ == "__main__":
    try:
        action = sys.argv[1]
        if action == "probe":
            probe("/letsencrypt")
        elif action in ("provision", "check", "runtime-check"):
            main(action, json.load(sys.stdin))
        else:
            raise ValueError("invalid ACME action")
    except (OSError, ValueError, KeyError, IndexError, subprocess.SubprocessError) as error:
        # Do not print Compose's model: it includes credentials.
        detail = str(error) if type(error) is ValueError else type(error).__name__
        print(f"openparrot: ACME storage check failed ({detail}); "
              "run 'sudo ./openparrot <scenario> provision-permissions' with the local Docker daemon. "
              "See common/operations/cloud-installation.md.", file=sys.stderr)
        sys.exit(1)
