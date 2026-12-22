#!/usr/bin/env python3
"""Stage and promote immutable first-party base images and their evidence artifacts.

Gitea stages sealed OCI layouts (image index + evidence artifact) into private
``ghcr.io/openparrotai/openparrot-staging-*`` packages. GitHub Actions in
``OpenParrotAi/openparrot-backend-staging`` (protected by the ``public-release``
environment) promotes the exact reviewed digests to public ``ghcr.io/openparrotai/*``
packages without rebuilding or writing mutable tags.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")

TARGETS: dict[str, dict[str, str]] = {
    "dotnet": {
        "staging_package": "openparrot-staging-dotnet-runtime-base",
        "staging_repo": "ghcr.io/openparrotai/openparrot-staging-dotnet-runtime-base",
        "public_repo": "ghcr.io/openparrotai/openparrot-dotnet-runtime-base",
    },
    "traefik": {
        "staging_package": "openparrot-staging-traefik",
        "staging_repo": "ghcr.io/openparrotai/openparrot-staging-traefik",
        "public_repo": "ghcr.io/openparrotai/traefik",
    },
}


def validate_target(target: str) -> dict[str, str]:
    if target not in TARGETS:
        raise ValueError(f"Unsupported base image target: {target}")
    return TARGETS[target]


def validate_digest(value: str, label: str = "digest") -> str:
    if not isinstance(value, str) or not DIGEST_RE.fullmatch(value):
        raise ValueError(f"Invalid {label}: expected sha256:<64 lowercase hex>")
    return value


def _sha256(data: bytes) -> str:
    return "sha256:" + hashlib.sha256(data).hexdigest()


def _github_get(path: str, token: str):
    req = urllib.request.Request(
        "https://api.github.com" + path,
        headers={
            "Authorization": "Bearer " + token,
            "Accept": "application/vnd.github+json",
            "X-GitHub-Api-Version": "2022-11-28",
        },
        method="GET",
    )
    try:
        with urllib.request.urlopen(req, timeout=60) as response:
            return json.load(response)
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise RuntimeError(f"GitHub API GET {path} failed (HTTP {error.code})") from error


def require_private_staging_package(package: str, token: str, *, must_exist: bool = False,
                                    fetch=_github_get) -> None:
    info = fetch("/orgs/OpenParrotAi/packages/container/" + package, token)
    if info is None:
        if must_exist:
            raise ValueError(f"Cannot verify private staging package: {package}")
        return
    if info.get("visibility") != "private":
        raise ValueError(f"Staging package {package} must be private")


def skopeo_login(directory: Path, name: str, registry: str, user: str, token: str, *,
                 run=subprocess.run) -> str:
    if not user or not token:
        raise ValueError("Explicit registry credentials are required")
    auth = str(directory / name)
    run(
        ["skopeo", "login", "--authfile", auth, "-u", user, "--password-stdin", registry],
        input=token.encode(),
        check=True,
    )
    return auth


def _inspect_raw(reference: str, auth: str | None = None, *, run=subprocess.run):
    cmd = ["skopeo", "inspect", "--raw"]
    if auth is None:
        cmd.append("--no-creds")
    else:
        cmd.extend(["--authfile", auth])
    cmd.append(reference)
    return run(cmd, capture_output=True)


def _is_missing_manifest(stderr: bytes) -> bool:
    return bool(re.search(rb"manifest unknown|manifest_unknown|name unknown|name_unknown|\b404\b", stderr, re.I))


def _verify_multiarch_index(raw: bytes, expected_digest: str) -> None:
    if _sha256(raw) != expected_digest:
        raise ValueError("OCI index digest mismatch")
    doc = json.loads(raw)
    platforms = {
        m.get("platform", {}).get("architecture")
        for m in doc.get("manifests", [])
        if m.get("platform", {}).get("os") == "linux"
    }
    if not {"amd64", "arm64"} <= platforms:
        raise ValueError("Multi-platform base image must contain linux/amd64 and linux/arm64")


def copy_by_digest(
    source_ref: str,
    target_repo: str,
    expected_digest: str,
    *,
    src_auth: str | None,
    dst_auth: str,
    multiarch: bool,
    verify_anonymous: bool = False,
    run=subprocess.run,
    sleep=time.sleep,
) -> dict[str, object]:
    """Copy one immutable OCI manifest/index by exact digest without mutable tags."""
    validate_digest(expected_digest, "expected_digest")
    target_ref = f"docker://{target_repo}@{expected_digest}"

    existing = _inspect_raw(target_ref, dst_auth, run=run)
    copied = False
    if existing.returncode == 0:
        if _sha256(existing.stdout) != expected_digest:
            raise ValueError(f"Existing remote manifest differs from {expected_digest}")
    else:
        if not _is_missing_manifest(existing.stderr):
            raise RuntimeError(f"Cannot verify whether {target_repo}@{expected_digest} exists")
        cmd = ["skopeo", "copy", "--retry-times", "5", "--preserve-digests"]
        if multiarch:
            cmd.append("--all")
        if src_auth is not None:
            cmd.extend(["--src-authfile", src_auth])
        cmd.extend(["--dest-authfile", dst_auth, source_ref, target_ref])
        for attempt in range(1, 5):
            try:
                run(cmd, check=True)
                break
            except subprocess.CalledProcessError:
                if attempt == 4:
                    raise
                sleep(3 * attempt)
        copied = True

    final = _inspect_raw(target_ref, dst_auth, run=run)
    if final.returncode != 0:
        raise RuntimeError(f"Readback failed for {target_repo}@{expected_digest}")
    if multiarch:
        _verify_multiarch_index(final.stdout, expected_digest)
    elif _sha256(final.stdout) != expected_digest:
        raise ValueError(f"Readback digest mismatch for {target_repo}@{expected_digest}")

    if verify_anonymous:
        anon = _inspect_raw(target_ref, None, run=run)
        if anon.returncode != 0:
            raise ValueError(f"Anonymous public readback failed for {target_repo}@{expected_digest}")
        if multiarch:
            _verify_multiarch_index(anon.stdout, expected_digest)
        elif _sha256(anon.stdout) != expected_digest:
            raise ValueError(f"Anonymous digest mismatch for {target_repo}@{expected_digest}")

    return {"reference": f"{target_repo}@{expected_digest}", "copied": copied}


def _verify_local_oci_blob(layout_dir: Path, digest: str, *, multiarch: bool) -> None:
    blob = layout_dir / "blobs" / "sha256" / digest.split(":", 1)[1]
    if not blob.is_file():
        raise ValueError(f"Local OCI layout {layout_dir} is missing blob {digest}")
    raw = blob.read_bytes()
    if multiarch:
        _verify_multiarch_index(raw, digest)
    elif _sha256(raw) != digest:
        raise ValueError(f"Local OCI blob checksum differs for {digest}")


def _skopeo_oci_source(layout_dir: Path, index_digest: str, work_dir: Path) -> str:
    """Wrap flat multi-manifest OCI layouts so skopeo selects the exact index."""
    index = json.loads((layout_dir / "index.json").read_text(encoding="utf-8"))
    if len(index.get("manifests", [])) <= 1:
        return f"oci:{layout_dir}"
    blob = layout_dir / "blobs" / "sha256" / index_digest.split(":", 1)[1]
    wrapper = work_dir / "oci-index-wrapper"
    wrapper.mkdir(parents=True, exist_ok=True)
    (wrapper / "blobs").symlink_to(layout_dir / "blobs")
    (wrapper / "oci-layout").write_text('{"imageLayoutVersion":"1.0.0"}', encoding="utf-8")
    (wrapper / "index.json").write_text(json.dumps({
        "schemaVersion": 2,
        "mediaType": "application/vnd.oci.image.index.v1+json",
        "manifests": [{
            "mediaType": "application/vnd.oci.image.index.v1+json",
            "digest": index_digest,
            "size": blob.stat().st_size,
            "annotations": {"org.opencontainers.image.ref.name": "base-image"},
        }],
    }, separators=(",", ":")), encoding="utf-8")
    return f"oci:{wrapper}:base-image"


def stage_oci_to_ghcr(
    target: str,
    layout_dir: Path,
    evidence_dir: Path,
    index_digest: str,
    evidence_digest: str,
    *,
    user: str,
    token: str,
    run=subprocess.run,
    fetch=_github_get,
) -> dict[str, object]:
    """Push sealed local OCI layout + evidence artifact to private staging GHCR."""
    cfg = validate_target(target)
    validate_digest(index_digest, "index_digest")
    validate_digest(evidence_digest, "evidence_digest")
    layout_dir = Path(layout_dir).resolve()
    evidence_dir = Path(evidence_dir).resolve()

    _verify_local_oci_blob(layout_dir, index_digest, multiarch=True)
    _verify_local_oci_blob(evidence_dir, evidence_digest, multiarch=False)

    require_private_staging_package(cfg["staging_package"], token, must_exist=False, fetch=fetch)
    with tempfile.TemporaryDirectory(prefix="openparrot-base-stage-") as tmp:
        tmp_path = Path(tmp)
        auth = skopeo_login(tmp_path, "ghcr.json", "ghcr.io", user, token, run=run)
        # Upload evidence before the image index so evidence is always available first.
        ev_res = copy_by_digest(
            f"oci:{evidence_dir}",
            cfg["staging_repo"],
            evidence_digest,
            src_auth=None,
            dst_auth=auth,
            multiarch=False,
            verify_anonymous=False,
            run=run,
        )
        img_source = _skopeo_oci_source(layout_dir, index_digest, tmp_path)
        img_res = copy_by_digest(
            img_source,
            cfg["staging_repo"],
            index_digest,
            src_auth=None,
            dst_auth=auth,
            multiarch=True,
            verify_anonymous=False,
            run=run,
        )
    require_private_staging_package(cfg["staging_package"], token, must_exist=True, fetch=fetch)
    return {
        "action": "stage",
        "target": target,
        "staging_image": img_res["reference"],
        "staging_evidence": ev_res["reference"],
        "image_copied": img_res["copied"],
        "evidence_copied": ev_res["copied"],
    }


def promote_staging_to_public(
    target: str,
    index_digest: str,
    evidence_digest: str,
    *,
    user: str,
    token: str,
    run=subprocess.run,
) -> dict[str, object]:
    """Promote exact reviewed digests from private staging GHCR to public GHCR."""
    cfg = validate_target(target)
    validate_digest(index_digest, "index_digest")
    validate_digest(evidence_digest, "evidence_digest")

    with tempfile.TemporaryDirectory(prefix="openparrot-base-promote-") as tmp:
        auth = skopeo_login(Path(tmp), "ghcr.json", "ghcr.io", user, token, run=run)
        # Verify both artifacts exist in private staging before copying.
        ev_src = f"docker://{cfg['staging_repo']}@{evidence_digest}"
        img_src = f"docker://{cfg['staging_repo']}@{index_digest}"
        ev_check = _inspect_raw(ev_src, auth, run=run)
        if ev_check.returncode != 0 or _sha256(ev_check.stdout) != evidence_digest:
            raise ValueError(f"Staging evidence artifact missing or mismatched: {ev_src}")
        img_check = _inspect_raw(img_src, auth, run=run)
        if img_check.returncode != 0:
            raise ValueError(f"Staging base image index missing: {img_src}")
        _verify_multiarch_index(img_check.stdout, index_digest)

        ev_res = copy_by_digest(
            ev_src,
            cfg["public_repo"],
            evidence_digest,
            src_auth=auth,
            dst_auth=auth,
            multiarch=False,
            verify_anonymous=True,
            run=run,
        )
        img_res = copy_by_digest(
            img_src,
            cfg["public_repo"],
            index_digest,
            src_auth=auth,
            dst_auth=auth,
            multiarch=True,
            verify_anonymous=True,
            run=run,
        )
    return {
        "action": "promote",
        "target": target,
        "public_image": img_res["reference"],
        "public_evidence": ev_res["reference"],
        "image_copied": img_res["copied"],
        "evidence_copied": ev_res["copied"],
        "anonymous_verified": True,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)

    stage_p = sub.add_parser("stage", help="Push local OCI layout + evidence to private staging GHCR")
    stage_p.add_argument("--target", required=True, choices=sorted(TARGETS))
    stage_p.add_argument("--layout", type=Path, required=True)
    stage_p.add_argument("--evidence", type=Path, required=True)
    stage_p.add_argument("--index-digest", required=True)
    stage_p.add_argument("--evidence-digest", required=True)

    promote_p = sub.add_parser("promote", help="Promote sealed digests from staging GHCR to public GHCR")
    promote_p.add_argument("--target", required=True, choices=sorted(TARGETS))
    promote_p.add_argument("--index-digest", required=True)
    promote_p.add_argument("--evidence-digest", required=True)

    args = parser.parse_args(argv)
    user = os.environ.get("REGISTRY_PUBLISH_USER", "").strip()
    token = os.environ.get("REGISTRY_PUBLISH_TOKEN", "").strip()
    try:
        if args.command == "stage":
            result = stage_oci_to_ghcr(
                args.target,
                args.layout,
                args.evidence,
                args.index_digest,
                args.evidence_digest,
                user=user,
                token=token,
            )
        else:
            result = promote_staging_to_public(
                args.target,
                args.index_digest,
                args.evidence_digest,
                user=user,
                token=token,
            )
        print(json.dumps(result, indent=2))
        return 0
    except (OSError, ValueError, KeyError, RuntimeError, subprocess.SubprocessError) as error:
        print(f"{type(error).__name__}: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
