#!/usr/bin/env python3
"""Publish and verify the single generated image-pin commit after a public release."""
from __future__ import annotations

import argparse
import base64
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path, PurePosixPath
import re
import subprocess
import tarfile
import tempfile
import urllib.request


ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("public_pin_validation", ROOT / "deployments/common/scripts/image_pins.py")
pins = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pins)
REPOSITORY = "OpenParrotAi/openparrot-backend"
PREFIX = "ghcr.io/openparrotai/openparrot-"
LOCK = "deployments/common/backend-images.lock.json"
MANIFEST = "PUBLICATION-MANIFEST.json"
DEFAULTS = tuple(f"deployments/{scenario}/defaults/openparrot.env" for scenario in pins.SCENARIOS)


def git(root, *args, env=None):
    result = subprocess.run(["git", "-C", str(root), *args], env=env,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    if result.returncode:
        raise ValueError("Public image pins: Git operation failed: " + args[0])
    return result.stdout


def tree(root, revision):
    """Read committed regular files only; never execute code from the remote tree."""
    files = {}
    with tarfile.open(fileobj=io.BytesIO(git(root, "archive", revision))) as archive:
        for entry in archive:
            path = PurePosixPath(entry.name)
            if path.is_absolute() or ".." in path.parts or ".git" in path.parts or "\\" in entry.name:
                raise ValueError("Unsafe public tree path")
            if entry.isdir():
                continue
            if not entry.isfile():
                raise ValueError("Public image pins require regular files")
            files[entry.name] = (archive.extractfile(entry).read(), bool(entry.mode & 0o111))
    return files


def metadata(files):
    value = pins.load_json(files["release.json"][0])
    if value.get("repository") != REPOSITORY or not re.fullmatch(
            r"\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?", value.get("version", "")):
        raise ValueError("Image pin updates require public backend release metadata")
    return value


def prepare_tree(files, lock_bytes, revision):
    """Reproduce the entire permitted tree, preserving all unrelated bytes/modes."""
    metadata(files)
    lock = pins.load_json(lock_bytes)
    if (not isinstance(lock, dict) or set(lock) != {"schemaVersion", "sourceRevision", "images"}
            or type(lock["schemaVersion"]) is not int or lock["schemaVersion"] != 1
            or lock["sourceRevision"] != revision or not re.fullmatch(r"[0-9a-f]{40}", revision)):
        raise ValueError("Image lock must identify the exact public release commit")
    images = pins.validate_images(lock["images"], published=False)
    for name, reference in images.items():
        if not re.fullmatch(re.escape(PREFIX + name) + r"@sha256:[0-9a-f]{64}", reference) or reference.endswith("0" * 64):
            raise ValueError("Image lock requires real GHCR backend digests")
    result = dict(files)
    for path in DEFAULTS:
        content, executable = files[path]
        result[path] = (pins.rewrite_images(content, images, validate_previous=False)[0], executable)
    result[LOCK] = (lock_bytes, False)
    manifest = pins.load_json(files[MANIFEST][0])
    inventory = {path: {"sha256": hashlib.sha256(data).hexdigest(), "executable": executable}
                 for path, (data, executable) in files.items() if path != MANIFEST}
    if manifest != {"schemaVersion": 1, "files": inventory}:
        raise ValueError("Source publication manifest does not match its tree")
    for path in (*DEFAULTS, LOCK):
        data, executable = result[path]
        inventory[path] = {"sha256": hashlib.sha256(data).hexdigest(), "executable": executable}
    result[MANIFEST] = ((json.dumps({"schemaVersion": 1, "files": inventory},
                                  indent=2, sort_keys=True) + "\n").encode(), files[MANIFEST][1])
    return result


def verify_pin_commit(root, head, base):
    """Accept only one direct child with exactly the reproducible pin changes."""
    if git(root, "show", "-s", "--format=%P", head).decode().strip().split() != [base]:
        raise ValueError("Image pin commit must be a direct child of the release")
    before, after = tree(root, base), tree(root, head)
    expected = prepare_tree(before, after[LOCK][0], base)
    if after != expected or after == before:
        raise ValueError("Unexpected changes in public image pin commit")


def sync(remote, revision, lock_bytes, *, env=None, branch="main"):
    """Fast-forward main once, or safely skip a completed/superseded release."""
    if not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise ValueError("Expected a full public revision")
    with tempfile.TemporaryDirectory(prefix="openparrot-public-pins-") as directory:
        root = Path(directory)
        git(root, "init", "-q")
        git(root, "remote", "add", "origin", remote)
        for attempt in range(4):
            git(root, "fetch", "--no-tags", "origin", "refs/heads/" + branch, env=env)
            head = git(root, "rev-parse", "FETCH_HEAD").decode().strip()
            base = tree(root, revision)
            tag = "v" + metadata(base)["version"]
            git(root, "fetch", "--no-tags", "origin", "refs/tags/" + tag, env=env)
            if git(root, "rev-parse", "FETCH_HEAD").decode().strip() != revision:
                raise ValueError("Release tag differs from the built revision")
            expected = prepare_tree(base, lock_bytes, revision)
            if head != revision:
                current = tree(root, head)
                if metadata(current)["version"] == metadata(base)["version"]:
                    verify_pin_commit(root, head, revision)
                    if current != expected:
                        raise ValueError("Existing image pin commit differs from the published lock")
                    print("Public image pins are already current.")
                    return False
                # An older build may finish after a newer exported snapshot.
                git(root, "merge-base", "--is-ancestor", revision, head)
                newer_tag = "refs/tags/v" + metadata(current)["version"]
                git(root, "fetch", "--no-tags", "origin", newer_tag, env=env)
                newer_base = git(root, "rev-parse", "FETCH_HEAD").decode().strip()
                git(root, "merge-base", "--is-ancestor", revision, newer_base)
                if newer_base != head:
                    verify_pin_commit(root, head, newer_base)
                print("A newer public release is on main; skipping obsolete image pins.")
                return False
            git(root, "checkout", "-q", "-B", "main", head)
            for path in (*DEFAULTS, LOCK, MANIFEST):
                destination = root / path
                destination.parent.mkdir(parents=True, exist_ok=True)
                destination.write_bytes(expected[path][0])
                destination.chmod(0o755 if expected[path][1] else 0o644)
            git(root, "add", "--", *DEFAULTS, LOCK, MANIFEST)
            git(root, "-c", "user.name=OpenParrot Release Bot",
                "-c", "user.email=release@openparrot.ai", "-c", "core.hooksPath=/dev/null",
                "-c", "commit.gpgSign=false", "commit", "-q", "-m", "Pin public backend images for " + tag)
            verify_pin_commit(root, "HEAD", revision)
            try:
                git(root, "push", "origin", "HEAD:refs/heads/" + branch, env=env)
                print("Updated public deployment image pins for " + tag)
                return True
            except ValueError:
                if attempt == 3:
                    raise
        raise AssertionError("unreachable")


def published_lock(tag):
    """Read the immutable public asset, including on workflow retries."""
    from release import request
    release = request("GET", f"/repos/{REPOSITORY}/releases/tags/{tag}")
    if not release or release.get("draft") is not False or release.get("tag_name") != tag:
        raise ValueError("A published release is required before updating main")
    url = f"https://github.com/{REPOSITORY}/releases/download/{tag}/backend-images.lock.json"
    # Public download: do not forward the GitHub token to an asset CDN.
    with urllib.request.urlopen(url, timeout=60) as response:
        data = response.read(65537)
    if len(data) > 65536:
        raise ValueError("Published image lock is too large")
    return data


def main():
    argparse.ArgumentParser(description=__doc__).parse_args()
    revision = git(ROOT, "rev-parse", "HEAD").decode().strip()
    tag = "v" + metadata(tree(ROOT, revision))["version"]
    if os.environ.get("GITHUB_REPOSITORY") != REPOSITORY or os.environ.get("GITHUB_REF") != "refs/tags/" + tag:
        raise ValueError("Image pin publication requires the exact public release tag")
    if git(ROOT, "rev-parse", "refs/tags/" + tag).decode().strip() != revision:
        raise ValueError("Checkout differs from release tag")
    token = os.environ["GH_TOKEN"]
    if not token or "\n" in token or "\r" in token:
        raise ValueError("A publisher App installation token is required")
    env = dict(os.environ)
    env.update(GIT_CONFIG_COUNT="1", GIT_CONFIG_KEY_0="http.https://github.com/.extraheader",
               GIT_CONFIG_VALUE_0="Authorization: Basic " + base64.b64encode(
                   ("x-access-token:" + token).encode()).decode(), GIT_TERMINAL_PROMPT="0")
    sync(f"https://github.com/{REPOSITORY}.git", revision, published_lock(tag), env=env)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, pins.UpdateError) as error:
        raise SystemExit("Public image pin update failed: " + str(error)) from None
