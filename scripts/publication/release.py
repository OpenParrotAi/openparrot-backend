#!/usr/bin/env python3
"""Validate public releases and publish immutable GitHub release assets."""
from __future__ import annotations

import argparse
import hashlib
import gzip
import json
import os
from pathlib import Path
import re
import subprocess
import tarfile
import tempfile
import tomllib
import urllib.error
import urllib.request
import urllib.parse


def validate(root):
    root = Path(root)
    release = json.loads((root / "release.json").read_text())
    # Import here so the archive/checksum functions remain usable in isolation.
    from sync_versions import synchronize
    synchronize(root)
    version = release["version"]
    if not re.fullmatch(r"\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?", version):
        raise ValueError("Invalid release version")
    if not re.fullmatch(r"OpenParrotAi/openparrot-(apps|backend)", release["repository"]):
        raise ValueError("Unexpected public repository")
    if release["repository"].endswith("-backend"):
        if type(release.get("apiContract")) is not int or release["apiContract"] < 1:
            raise ValueError("A positive apiContract is required")
        if not re.fullmatch(r"\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?", release.get("minimumAppVersion", "")):
            raise ValueError("A valid minimumAppVersion is required")
    if f"{version}" not in (root / "RELEASE-NOTES.md").read_text():
        raise ValueError("Release notes do not contain the public version")
    license_text = (root / "LICENSE").read_text()
    if "Copyright (c) 2026 Jens Thirmeyer" not in license_text or "Permission is hereby granted, free of charge" not in license_text:
        raise ValueError("MIT license or copyright is missing")
    if (root / "package.json").exists():
        for path in ("package.json", "package-lock.json", "src-tauri/tauri.conf.json"):
            value = json.loads((root / path).read_text())
            if value["version"] != version:
                raise ValueError("Version differs from release.json: " + path)
        if json.loads((root/'package.json').read_text()).get('license') != 'MIT' or json.loads((root/'package-lock.json').read_text())['packages'][''].get('license') != 'MIT':
            raise ValueError('npm license metadata must be MIT')
        if json.loads((root/'src-tauri/tauri.conf.json').read_text())['bundle'].get('license') != 'MIT':
            raise ValueError('Tauri bundle license must be MIT')
        for path in ("src-tauri/Cargo.toml", "src-tauri/crates/openparrot-core/Cargo.toml"):
            value = tomllib.loads((root / path).read_text())["package"]
            if value["version"] != version or value["license"] != "MIT":
                raise ValueError("Rust version/license mismatch: " + path)
        if type(release.get("mobile_build")) is not int or not 1 <= release["mobile_build"] <= 2100000000:
            raise ValueError("A positive mobile_build is required")
    return release


def request(method, path, data=None, *, raw=False):
    base = "https://uploads.github.com" if raw else "https://api.github.com"
    headers = {"Authorization": "Bearer " + os.environ["GH_TOKEN"],
               "Accept": "application/vnd.github+json", "X-GitHub-Api-Version": "2022-11-28",
               "Content-Type": "application/octet-stream" if raw else "application/json"}
    if raw and hasattr(data, "fileno"):
        headers["Content-Length"] = str(os.fstat(data.fileno()).st_size)
    payload = data if raw else (json.dumps(data).encode() if data is not None else None)
    req = urllib.request.Request(base + path, data=payload, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=120) as response:
            return json.load(response)
    except urllib.error.HTTPError as error:
        if error.code == 404 and method == "GET":
            return None
        raise RuntimeError(f"GitHub API {method} failed (HTTP {error.code})") from error


def checksums(directory):
    directory = Path(directory)
    entries = []
    for path in sorted(directory.iterdir()):
        if path.is_file() and path.name != "SHA256SUMS":
            entries.append(hashlib.sha256(path.read_bytes()).hexdigest() + "  " + path.name)
    if not entries:
        raise ValueError("No release assets were produced")
    (directory / "SHA256SUMS").write_text("\n".join(entries) + "\n")


def archive(destination, paths):
    """Stable archive bytes across retries, independent of extraction timestamps."""
    destination = Path(destination)
    destination.parent.mkdir(parents=True, exist_ok=True)
    with destination.open('wb') as output:
        with gzip.GzipFile(filename='', fileobj=output, mode='wb', mtime=0) as compressed:
            with tarfile.open(fileobj=compressed, mode='w') as package:
                for source in sorted(map(Path, paths)):
                    members = [source, *sorted(source.rglob('*'))] if source.is_dir() else [source]
                    for member in members:
                        if member.is_symlink():
                            raise ValueError('Release archives must not contain symlinks')
                        name = source.name if member == source else source.name + '/' + member.relative_to(source).as_posix()
                        info = package.gettarinfo(str(member), arcname=name)
                        info.uid = info.gid = info.mtime = 0
                        info.uname = info.gname = ''
                        info.mode = 0o755 if member.is_dir() or member.stat().st_mode & 0o111 else 0o644
                        if member.is_file():
                            with member.open('rb') as content:
                                package.addfile(info, content)
                        else:
                            package.addfile(info)


def publish(root, directory):
    metadata = validate(root)
    repository = metadata["repository"]
    if os.environ.get("GITHUB_REPOSITORY") != repository:
        raise ValueError("Release publication is restricted to the configured repository")
    tag = "v" + metadata["version"]
    sha = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    tag_sha = subprocess.check_output(["git", "rev-list", "-n", "1", tag], text=True).strip()
    if sha != tag_sha or os.environ.get("GITHUB_REF") != "refs/tags/" + tag:
        raise ValueError("Release job must build its exact version tag")
    if repository != "OpenParrotAi/openparrot-backend":
        raise ValueError("Backend publication requires its fixed product repository")
    checksums(directory)
    body = (Path(root) / "RELEASE-NOTES.md").read_text()
    deliver_github_release(request, download_github_asset, sha, metadata["version"], body, directory)



def download_github_asset(repository, asset_id, destination, size):
    """Stream and bound the asset; never send the API token to object storage."""
    if (repository not in {"OpenParrotAi/openparrot-backend",
                           "OpenParrotAi/openparrot-backend-publication-test",
                           "OpenParrotAi/openparrot-backend-staging"}
            or type(asset_id) is not int or asset_id <= 0
            or type(size) is not int or not 0 <= size <= 4 * 1024**3):
        raise ValueError("Invalid GitHub asset download identity or size")

    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, req, fp, code, msg, headers, newurl):
            return None

    opener = urllib.request.build_opener(NoRedirect())
    req = urllib.request.Request(
        f"https://api.github.com/repos/{repository}/releases/assets/{asset_id}",
        headers={"Authorization": "Bearer " + os.environ["GH_TOKEN"],
                 "Accept": "application/octet-stream", "X-GitHub-Api-Version": "2022-11-28"})
    try:
        response = opener.open(req, timeout=120)
    except urllib.error.HTTPError as error:
        if error.code != 302:
            raise ValueError(f"GitHub asset download failed (HTTP {error.code})") from None
        location = error.headers.get("Location", "")
        error.close()
        url = urllib.parse.urlsplit(location)
        if (url.scheme != "https" or url.hostname not in {
                "release-assets.githubusercontent.com", "objects.githubusercontent.com"}
                or url.username or url.password or url.port not in (None, 443) or url.fragment):
            raise ValueError("GitHub asset redirect is outside approved object storage")
        # The signed Location URL is used in memory only. Further redirects fail.
        try:
            response = opener.open(urllib.request.Request(location), timeout=120)
        except urllib.error.HTTPError as storage_error:
            raise ValueError(f"GitHub asset storage download failed (HTTP {storage_error.code})") from None
    with response, Path(destination).open("xb") as output:
        count = 0
        while chunk := response.read(1024 * 1024):
            count += len(chunk)
            if count > size:
                raise ValueError("GitHub asset exceeds expected size")
            output.write(chunk)
    if count != size:
        raise ValueError("GitHub asset download is truncated")


def digest(path):
    with Path(path).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def github_destination(request, *, private_acceptance=False, staging=False):
    """The rehearsal has one fixed destination and verifies its immutable ID."""
    if staging:
        repository = "OpenParrotAi/openparrot-backend-staging"
        value = request("GET", "/repos/" + repository)
        if not value or value["full_name"] != repository or value["private"] is not True or value["archived"]:
            raise ValueError("Expected the active private staging repository")
        return repository
    if not private_acceptance:
        return "OpenParrotAi/openparrot-backend"
    repository = "OpenParrotAi/openparrot-backend-publication-test"
    value = request("GET", "/repos/" + repository)
    if (not isinstance(value, dict) or value.get("id") != 1449242212
            or value.get("full_name") != repository or value.get("private") is not True
            or value.get("archived") is not False
            or value.get("owner", {}).get("login") != "OpenParrotAi"):
        raise ValueError("Private publication destination identity differs from approval")
    return repository


def deliver_github_release(request, download, sha, version, body, directory, *,
                           private_acceptance=False, staging=False):
    """Publish only after every uploaded or reused asset passes a byte readback.

    The caller verifies the candidate and transfers its immutable source tag.
    Rehearsal uses this same delivery path, with a fixed private destination;
    it does not update the production publication ledger.
    """
    if (not re.fullmatch(r"[0-9a-f]{40}", sha)
            or not re.fullmatch(r"\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?", version)):
        raise ValueError("Exact source commit and valid version are required")
    directory = Path(directory)
    paths = sorted(directory.iterdir())
    if not paths or any(p.is_symlink() or not p.is_file()
                        or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]*", p.name) for p in paths):
        raise ValueError("GitHub assets must be regular flat files with safe names")
    repository = github_destination(request, private_acceptance=private_acceptance, staging=staging)
    prefix = "/repos/" + repository
    tag = request("GET", prefix + "/git/ref/tags/v" + version)
    if (not isinstance(tag, dict) or tag.get("object", {}).get("type") != "commit"
            or tag["object"].get("sha") != sha):
        raise ValueError("GitHub tag differs from the exact candidate commit")
    candidates = []
    page = 1
    while True:
        batch = request("GET", prefix + f"/releases?per_page=100&page={page}")
        if not isinstance(batch, list):
            raise ValueError("Invalid GitHub release list")
        candidates.extend(r for r in batch if r["tag_name"] == "v" + version)
        if not batch:
            break
        page += 1
    if len(candidates) > 1:
        raise ValueError("Duplicate GitHub release")
    target = candidates[0] if candidates else request("POST", prefix + "/releases", {
        "tag_name": "v" + version, "target_commitish": sha, "name": "v" + version,
        "draft": True, "prerelease": "-" in version, "body": body})
    existing = {}
    page = 1
    while True:
        batch = request("GET", prefix + f'/releases/{target["id"]}/assets?per_page=100&page={page}')
        if not isinstance(batch, list):
            raise ValueError("Invalid GitHub asset list")
        for item in batch:
            if item["name"] in existing:
                raise ValueError("Duplicate GitHub asset")
            existing[item["name"]] = item
        if not batch:
            break
        page += 1
    if set(existing) - {p.name for p in paths}:
        raise ValueError("Unexpected GitHub release assets")
    with tempfile.TemporaryDirectory(prefix="openparrot-github-readback-") as temporary:
        for path in paths:
            item = existing.get(path.name)
            if item is None:
                if not target["draft"]:
                    raise ValueError("Published GitHub release is incomplete")
                with path.open("rb") as stream:
                    item = request("POST", prefix + f'/releases/{target["id"]}/assets?name=' +
                                   urllib.parse.quote(path.name), stream, raw=True)
            size, expected = path.stat().st_size, digest(path)
            if (item.get("name") != path.name or type(item.get("id")) is not int
                    or item["id"] <= 0 or item.get("size") != size
                    or item.get("digest") != "sha256:" + expected):
                raise ValueError("GitHub asset differs; refusing overwrite: " + path.name)
            downloaded = Path(temporary) / path.name
            download(repository, item["id"], downloaded, size)
            if downloaded.stat().st_size != size or digest(downloaded) != expected:
                raise ValueError("GitHub asset readback differs: " + path.name)
    # The upload may take minutes. Recheck identity and tag before making visible.
    github_destination(request, private_acceptance=private_acceptance, staging=staging)
    final_tag = request("GET", prefix + "/git/ref/tags/v" + version)
    if (not isinstance(final_tag, dict) or final_tag.get("object") != tag["object"]):
        raise ValueError("GitHub tag changed during asset transfer")
    if target["draft"] and not staging:
        target = request("PATCH", prefix + f'/releases/{target["id"]}',
                         {"draft": False, "body": body})
    return {"repository": repository, "release_id": target["id"], "tag": "v" + version,
            "commit": sha, "assets_verified": len(paths), "private_acceptance": private_acceptance}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("check", "checksums", "publish", "archive"))
    parser.add_argument("--root", default=".")
    parser.add_argument("--assets", default="release-assets")
    parser.add_argument("--output")
    parser.add_argument("--paths", nargs='+')
    args = parser.parse_args()
    if args.command == "check":
        print(json.dumps(validate(args.root)))
    elif args.command == "checksums":
        checksums(args.assets)
    elif args.command == "archive":
        if not args.output or not args.paths:
            parser.error('archive requires --output and --paths')
        archive(args.output, args.paths)
    else:
        publish(args.root, args.assets)


if __name__ == "__main__":
    main()
