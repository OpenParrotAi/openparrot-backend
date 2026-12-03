"""Copy all platform manifests from the exact tested OCI index without rebuilding."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

from deployment_bundle import NAMES


def login(directory, name, registry, user, token):
    auth = str(directory / name)
    subprocess.run(["skopeo", "login", "--authfile", auth, "-u", user, "--password-stdin", registry],
                   input=token.encode(), check=True)
    return auth


def transfer(source, target, digest, src_auth, dst_auth):
    def inspect(reference, auth):
        return subprocess.run(["skopeo", "inspect", "--raw", "--authfile", auth, "docker://" + reference],
                              capture_output=True)

    original = inspect(source + "@" + digest, src_auth)
    original.check_returncode()
    if "sha256:" + hashlib.sha256(original.stdout).hexdigest() != digest:
        raise ValueError("Source index digest differs")
    platforms = {m.get("platform", {}).get("architecture") for m in json.loads(original.stdout)["manifests"]
                 if m.get("platform", {}).get("os") == "linux"}
    if not {"amd64", "arm64"} <= platforms:
        raise ValueError("Missing required backend platform")
    existing = inspect(target, dst_auth)
    if existing.returncode:
        if not re.search(rb"manifest unknown|manifest_unknown|name unknown|name_unknown", existing.stderr, re.I):
            raise RuntimeError("Cannot establish whether the destination tag exists")
        subprocess.run(["skopeo", "copy", "--all", "--preserve-digests", "--src-authfile", src_auth,
                        "--dest-authfile", dst_auth, "docker://" + source + "@" + digest,
                        "docker://" + target], check=True)
    final = inspect(target, dst_auth)
    final.check_returncode()
    if final.stdout != original.stdout:
        raise ValueError("Destination tag differs from the sealed index")


def private_package(package):
    from release import request
    previous = os.environ["GH_TOKEN"]
    try:
        os.environ["GH_TOKEN"] = os.environ["REGISTRY_PUBLISH_TOKEN"]
        return request("GET", "/orgs/OpenParrotAi/packages/container/" + package)
    finally:
        os.environ["GH_TOKEN"] = previous


def copy_images(directory, version, *, private):
    lock = json.loads((directory / "backend-images.lock.json").read_text())
    if set(lock["images"]) != NAMES or not re.fullmatch(r"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", version):
        raise ValueError("Invalid backend image set")
    with tempfile.TemporaryDirectory() as temporary:
        work = Path(temporary)
        ghcr = login(work, "ghcr.json", "ghcr.io", os.environ["REGISTRY_PUBLISH_USER"],
                     os.environ["REGISTRY_PUBLISH_TOKEN"])
        upstream = login(work, "source.json", os.environ["OPENPARROT_REGISTRY"],
                         os.environ["OPENPARROT_REGISTRY_OWNER"], os.environ["OPENPARROT_REGISTRY_TOKEN"]) if private else ghcr
        for name, value in sorted(lock["images"].items()):
            public_name = "ghcr.io/openparrotai/openparrot-" + name
            stage_name = "ghcr.io/openparrotai/openparrot-staging-" + name
            match = re.fullmatch(re.escape(public_name) + r"@(sha256:[0-9a-f]{64})", value)
            if not match:
                raise ValueError("Unexpected image lock entry")
            if private:
                package = "openparrot-staging-" + name
                # Package visibility is independent of repository visibility. Use the registry
                # operator identity for this check, including on the first push of a new package.
                package_info = private_package(package)
                if package_info and package_info["visibility"] != "private":
                    raise ValueError("Staging package must be private")
                source = os.environ["OPENPARROT_REGISTRY"] + "/" + os.environ["OPENPARROT_REGISTRY_OWNER"] + "/openparrot-" + name
            else:
                source = stage_name
            target = (stage_name if private else public_name) + ":v" + version
            transfer(source, target, match[1], upstream, ghcr)
            if private:
                info = private_package(package)
                if not info or info["visibility"] != "private":
                    raise ValueError("Cannot verify private staging package")
            else:
                raw = subprocess.check_output(["skopeo", "inspect", "--no-creds", "--raw", "docker://" + target])
                if "sha256:" + hashlib.sha256(raw).hexdigest() != match[1]:
                    raise ValueError("Anonymous public image verification failed")
                for arch in ("amd64", "arm64"):
                    config = json.loads(subprocess.check_output([
                        "skopeo", "inspect", "--no-creds", "--override-os", "linux",
                        "--override-arch", arch, "--config", "docker://" + target]))
                    if config.get("architecture") != arch or config.get("os") != "linux":
                        raise ValueError("Anonymous platform verification failed for " + name + "/" + arch)
