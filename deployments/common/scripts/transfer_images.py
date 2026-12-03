"""Digest-preserving backend transfer through a private registry and SSH tunnel."""

from __future__ import annotations

import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request

from image_pins import UpdateError, destination_images, image_key, load_json, validate_manifest
from registry_transfer_remote import REGISTRY_IMAGE


SCRIPTS = Path(__file__).resolve().parent
DEPLOYMENTS = SCRIPTS.parents[1]
BOOTSTRAP = """import json, sys, types
payload = json.load(sys.stdin)
module = types.ModuleType('registry_transfer_remote')
exec(compile(payload['module'], 'registry_transfer_remote.py', 'exec'), module.__dict__)
sys.exit(module.entry(payload['request']))
"""


class TransferTerminated(Exception):
    """SIGTERM must unwind the tunnel context before exiting."""


def terminate_transfer(_number, _frame):
    raise TransferTerminated()


def progress(message):
    print(message, file=sys.stderr, flush=True)


def port(value):
    try:
        number = int(value)
    except ValueError:
        raise argparse.ArgumentTypeError("port must be an integer") from None
    if not 1024 <= number <= 65535:
        raise argparse.ArgumentTypeError("port must be between 1024 and 65535")
    return number


def ssh_options(remote, control_path=None):
    control_mode = "yes" if control_path else "no"
    return ["ssh", "-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "ConnectTimeout=15", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3",
            "-o", "ControlMaster=" + control_mode, "-o", "ControlPath=" + (control_path or "none"),
            "-o", "ControlPersist=no", "-o", "ForkAfterAuthentication=no", remote]


def ssh_failure(stderr):
    """Classify SSH errors without forwarding server banners or credential paths."""
    details = stderr.lower()
    if b"bad owner or permissions" in details:
        return "SSH rejected local configuration ownership/permissions; check your SSH configuration files"
    if b"host key verification failed" in details or b"remote host identification has changed" in details:
        return "SSH host key verification failed; verify the server fingerprint with SSH before retrying"
    if b"unprotected private key file" in details:
        return "SSH rejected private key permissions; restrict access to your SSH key"
    if b"permission denied" in details or b"too many authentication failures" in details:
        return ("SSH authentication failed; specify the server account with --remote USER@HOST or configure "
                "User in ~/.ssh/config, and load the matching key into ssh-agent")
    if b"could not resolve hostname" in details:
        return "SSH could not resolve the destination; check the hostname or SSH alias"
    if b"connection refused" in details:
        return "SSH connection refused; check the server and SSH port in ~/.ssh/config"
    if b"connection timed out" in details or b"no route to host" in details:
        return "SSH destination is unreachable; check the network, SSH port and ProxyJump configuration"
    return "SSH connection failed; check the destination, server account, host key and SSH configuration"


def run(argv, label, *, payload=None, timeout=60, allow_failure=False):
    try:
        result = subprocess.run(argv, input=payload, capture_output=True, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired):
        raise UpdateError(f"{label} could not complete") from None
    if Path(argv[0]).name == "ssh":
        if result.returncode == 255:
            raise UpdateError(ssh_failure(result.stderr))
        if result.returncode == 127:
            raise UpdateError("remote Python 3 could not start; install Python 3.10 or newer on the server")
    if result.returncode and not allow_failure:
        raise UpdateError(f"{label} failed; check SSH/registry authentication, connectivity and server configuration")
    return result.stdout


def remote_action(args, action, images=None):
    payload = json.dumps({"module": (SCRIPTS / "registry_transfer_remote.py").read_text(),
                          "request": {"action": action, "port": args.registry_port, "images": images}}).encode()
    command = ssh_options(args.remote) + ["exec python3 -c " + shlex.quote(BOOTSTRAP)]
    raw = run(command, "remote " + action, payload=payload,
              timeout=18000 if action == "verify" else 1000, allow_failure=True)
    try:
        response = load_json(raw)
    except UpdateError:
        raise UpdateError(f"remote {action} returned no valid response; check server Python/Docker access and SSH shell startup output") from None
    if isinstance(response, dict) and isinstance(response.get("error"), str):
        # Only the helper's explicit safe messages are emitted, never Docker diagnostics.
        raise UpdateError(response["error"])
    if not isinstance(response, dict):
        raise UpdateError("invalid or unsuccessful remote response")
    return response


def inspect_source(reference, platform):
    system, architecture = platform.split("/")
    response = load_json(run(["skopeo", "inspect", "--override-os", system, "--override-arch", architecture,
                              "--config", "docker://" + reference], "source image/platform inspection", timeout=180))
    if not isinstance(response, dict) or response.get("os") != system or response.get("architecture") != architecture:
        raise UpdateError("a source image does not provide the server platform")


def local_port_available(number):
    with socket.socket() as listener:
        try:
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            listener.bind(("127.0.0.1", number))
        except OSError:
            raise UpdateError("local SSH tunnel port is already in use; choose --local-port") from None


@contextmanager
def tunnel(args):
    # A private control socket confirms that this process established the forwarding,
    # rather than mistaking another local HTTP service for our registry.
    with tempfile.TemporaryDirectory(prefix="op-transfer-") as directory:
        control = str(Path(directory) / "ssh")
        command = ssh_options(args.remote, control)[:-1] + ["-N", "-o", "ExitOnForwardFailure=yes",
                    "-L", f"127.0.0.1:{args.local_port}:127.0.0.1:{args.registry_port}", args.remote]
        try:
            process = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                       stderr=subprocess.DEVNULL)
        except OSError:
            raise UpdateError("SSH tunnel could not start") from None
        try:
            deadline = time.monotonic() + 30
            opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
            while True:
                if process.poll() is not None:
                    raise UpdateError("SSH tunnel disconnected or forwarding failed")
                if Path(control).exists():
                    try:
                        with opener.open(f"http://127.0.0.1:{args.local_port}/v2/", timeout=1) as response:
                            if (response.status == 200 and response.headers.get("Docker-Distribution-Api-Version") == "registry/2.0"):
                                break
                    except OSError:
                        pass
                if time.monotonic() >= deadline:
                    raise UpdateError("registry did not become ready through the SSH tunnel")
                time.sleep(0.1)
            yield process
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
            else:
                process.wait()


def copy_image(name, source, args):
    digest = source.split("@")[1]
    repository = f"localhost:{args.local_port}/openparrot-{name}"
    target = repository + ":sha256-" + digest.split(":")[1]
    run(["skopeo", "copy", "--all", "--preserve-digests", "--dest-tls-verify=false",
         "docker://" + source, "docker://" + target], "digest-preserving image copy", timeout=3600)
    manifest = run(["skopeo", "inspect", "--raw", "--tls-verify=false", "docker://" + repository + "@" + digest],
                   "destination manifest verification", timeout=180)
    if "sha256:" + hashlib.sha256(manifest).hexdigest() != digest:
        raise UpdateError("destination manifest differs from the published digest")


def publish(content, output):
    if output is None:
        sys.stdout.write(content)
        sys.stdout.flush()
        return
    descriptor, temporary = tempfile.mkstemp(prefix=".openparrot-images-", dir=output.parent)
    try:
        with os.fdopen(descriptor, "w", encoding="ascii") as stream:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, output)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def prepare_images(args, manifest):
    """Return verified server references only after every image has been transferred."""
    manifest = validate_manifest(manifest)
    images = manifest["images"]
    destinations = destination_images(images, args.registry_port)
    progress(f"Published backend revision: {manifest['sourceRevision']}")
    if args.dry_run:
        progress(f"Would inspect {args.remote} (Linux Docker Engine >=28), set up {REGISTRY_IMAGE}")
        progress(f"Would persist the registry on 127.0.0.1:{args.registry_port} and tunnel via 127.0.0.1:{args.local_port}")
        for name, reference in images.items():
            progress(f"Would copy all platforms, preserve and verify digest: {reference} -> {destinations[name]}")
        progress("Would pull and verify all nine destination references before producing image assignments.")
        return
    for name in ("ssh", "skopeo"):
        if not shutil.which(name):
            raise UpdateError(f"required command not found: {name}")
    local_port_available(args.local_port)
    platform = remote_action(args, "inspect").get("platform")
    if platform not in {"linux/amd64", "linux/arm64"}:
        raise UpdateError("invalid server platform response")
    for name, reference in images.items():
        progress(f"Checking published {name} for {platform}")
        inspect_source(reference, platform)
    progress("Preparing persistent server registry")
    if remote_action(args, "ensure").get("ready") is not True:
        raise UpdateError("server registry setup was not confirmed")
    with tunnel(args) as connection:
        for name, reference in images.items():
            if connection.poll() is not None:
                raise UpdateError("SSH tunnel disconnected; retry the same manifest")
            progress(f"Transferring and verifying {name}")
            copy_image(name, reference, args)
        if connection.poll() is not None:
            raise UpdateError("SSH tunnel disconnected; retry the same manifest")
        progress("Pulling and verifying all nine images in server Docker")
        if remote_action(args, "verify", destinations).get("verified") is not True:
            raise UpdateError("server image verification was not confirmed")
    return destinations


def transfer(args, manifest):
    destinations = prepare_images(args, manifest)
    if destinations is None:
        return
    publish("".join(f"{image_key(name)}={reference}\n" for name, reference in destinations.items()), args.output)
    progress("All nine images verified. Apply the generated image assignments and activate the stack manually.")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--remote", required=True, help="SSH destination or alias from your SSH configuration")
    parser.add_argument("--manifest", type=Path, default=DEPLOYMENTS / "common/backend-images.lock.json")
    parser.add_argument("--registry-port", type=port, default=5000)
    parser.add_argument("--local-port", type=port, default=15000)
    parser.add_argument("--output", type=Path, help="atomic image-only env file; defaults to stdout")
    parser.add_argument("--dry-run", action="store_true", help="preview without connecting, copying or writing")
    args = parser.parse_args(argv)
    previous_handler = signal.signal(signal.SIGTERM, terminate_transfer)
    try:
        if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.@:\[\]-]*", args.remote):
            raise UpdateError("--remote must be an SSH destination or alias without options")
        manifest = validate_manifest(load_json(args.manifest.read_bytes()))
        if args.output is not None:
            if args.output.is_symlink() or (args.output.exists() and not args.output.is_file()):
                raise UpdateError("--output must be a regular file, not a link")
            if args.output.resolve() == args.manifest.resolve() or args.output.name.startswith(".env"):
                raise UpdateError("--output must not replace the source manifest or a deployment .env file")
            if not args.output.parent.is_dir():
                raise UpdateError("--output parent directory must already exist")
        transfer(args, manifest)
        return 0
    except UpdateError as error:
        progress(f"transfer-images: {error}. No image assignments were published; retry the same manifest after correcting the problem.")
        return 1
    except OSError:
        progress("transfer-images: input/output failed; check input files, SSH access and output permissions. No successful transfer was published.")
        return 1
    except KeyboardInterrupt:
        progress("transfer-images: interrupted; no image assignments published. Server registry data is retained; retry the same manifest.")
        return 130
    except TransferTerminated:
        progress("transfer-images: terminated; server registry data is retained; retry the same manifest.")
        return 143
    finally:
        signal.signal(signal.SIGTERM, previous_handler)
