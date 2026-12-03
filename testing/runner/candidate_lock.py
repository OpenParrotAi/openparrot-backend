#!/usr/bin/env python3
"""Validate immutable image evidence for a release-regression candidate."""

from __future__ import annotations

import argparse
from datetime import UTC, datetime, timedelta
import hashlib
import json
import re
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any


REQUIRED_IMAGES = frozenset(
    {
        "connect",
        "workspace",
        "route",
        "session",
        "settings",
        "identity",
        "egress",
        "monitor",
        "monitor-socket-proxy",
    }
)
REQUIRED_PLATFORMS = frozenset({"linux/amd64", "linux/arm64"})
DIGEST_REFERENCE = re.compile(r"^[^\s@]+@sha256:[0-9a-f]{64}$")
REVISION = re.compile(r"^[0-9a-f]{40}$")


class CandidateLockError(RuntimeError):
    pass


@dataclass(frozen=True)
class CandidateLockSummary:
    source_revision: str
    sha256: str
    path: Path
    images: int

    def as_dict(self) -> dict[str, Any]:
        return {
            "sourceRevision": self.source_revision,
            "sha256": self.sha256,
            "path": str(self.path),
            "images": self.images,
        }


def validate_lock(value: dict[str, Any]) -> None:
    if value.get("schemaVersion") != 1:
        raise CandidateLockError("schemaVersion must be 1.")
    source_revision = value.get("sourceRevision")
    if not isinstance(source_revision, str) or not REVISION.fullmatch(source_revision):
        raise CandidateLockError("sourceRevision must be a full lowercase Git SHA.")
    created_at = value.get("createdAt")
    if not isinstance(created_at, str):
        raise CandidateLockError("createdAt must be an ISO-8601 UTC timestamp.")
    try:
        timestamp = datetime.fromisoformat(created_at.replace("Z", "+00:00"))
    except ValueError as error:
        raise CandidateLockError("createdAt must be an ISO-8601 UTC timestamp.") from error
    if timestamp.tzinfo is None or timestamp.utcoffset() != timedelta(0):
        raise CandidateLockError("createdAt must use UTC.")
    images = value.get("images")
    if not isinstance(images, dict):
        raise CandidateLockError("images must be an object.")
    names = set(images)
    if names != REQUIRED_IMAGES:
        missing = sorted(REQUIRED_IMAGES - names)
        extra = sorted(names - REQUIRED_IMAGES)
        details = []
        if missing:
            details.append(f"missing: {', '.join(missing)}")
        if extra:
            details.append(f"unexpected: {', '.join(extra)}")
        raise CandidateLockError("images must match the release image set (" + "; ".join(details) + ").")
    for name, image in images.items():
        if not isinstance(image, dict):
            raise CandidateLockError(f"images.{name} must be an object.")
        reference = image.get("reference")
        if not isinstance(reference, str) or not DIGEST_REFERENCE.fullmatch(reference):
            raise CandidateLockError(
                f"images.{name}.reference must be an immutable sha256 digest reference."
            )
        platforms = image.get("platforms")
        if (
            not isinstance(platforms, list)
            or len(platforms) != len(REQUIRED_PLATFORMS)
            or set(platforms) != REQUIRED_PLATFORMS
        ):
            raise CandidateLockError(
                f"images.{name}.platforms must contain linux/amd64 and linux/arm64 exactly."
            )


def load_lock(path: Path) -> tuple[dict[str, Any], CandidateLockSummary]:
    resolved = path.resolve()
    try:
        value = json.loads(resolved.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        raise CandidateLockError(f"Cannot read {resolved}: {error}") from error
    if not isinstance(value, dict):
        raise CandidateLockError(f"{resolved} must contain a JSON object.")
    validate_lock(value)
    canonical = json.dumps(value, sort_keys=True, separators=(",", ":")).encode()
    return value, CandidateLockSummary(
        source_revision=value["sourceRevision"],
        sha256=hashlib.sha256(canonical).hexdigest(),
        path=resolved,
        images=len(value["images"]),
    )


def create_lock(digests_path: Path, source_revision: str, destination: Path) -> None:
    if not REVISION.fullmatch(source_revision):
        raise CandidateLockError("sourceRevision must be a full lowercase Git SHA.")
    images: dict[str, dict[str, Any]] = {}
    try:
        lines = digests_path.read_text(encoding="utf-8").splitlines()
    except OSError as error:
        raise CandidateLockError(f"Cannot read {digests_path}: {error}") from error
    for line_number, line in enumerate(lines, start=1):
        if not line.strip():
            continue
        name, separator, reference = line.partition("=")
        if not separator or not name or not reference:
            raise CandidateLockError(
                f"{digests_path}:{line_number} must be IMAGE=IMMUTABLE_REFERENCE."
            )
        if name in images:
            raise CandidateLockError(f"Duplicate image '{name}' in {digests_path}.")
        images[name] = {
            "reference": reference,
            "platforms": sorted(REQUIRED_PLATFORMS),
        }
    value = {
        "schemaVersion": 1,
        "sourceRevision": source_revision,
        "createdAt": datetime.now(UTC).isoformat().replace("+00:00", "Z"),
        "images": images,
    }
    validate_lock(value)
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text(
        json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8"
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("lock", type=Path, nargs="?")
    parser.add_argument("--json-out", type=Path)
    parser.add_argument("--expect-revision")
    parser.add_argument("--create-from-digests", type=Path)
    parser.add_argument("--source-revision")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    try:
        if args.create_from_digests:
            if args.lock or not args.source_revision or not args.output:
                raise CandidateLockError(
                    "Creation requires --create-from-digests, --source-revision, and --output only."
                )
            create_lock(args.create_from_digests, args.source_revision, args.output)
            lock_path = args.output
        else:
            if args.lock is None or args.source_revision or args.output:
                raise CandidateLockError("Validation requires a candidate lock path.")
            lock_path = args.lock
        _, summary = load_lock(lock_path)
        if args.expect_revision and summary.source_revision != args.expect_revision:
            raise CandidateLockError(
                "sourceRevision does not match --expect-revision "
                f"({summary.source_revision} != {args.expect_revision})."
            )
        payload = summary.as_dict()
        if args.json_out:
            args.json_out.parent.mkdir(parents=True, exist_ok=True)
            args.json_out.write_text(
                json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8"
            )
        print(
            f"Valid candidate lock for {summary.source_revision} with "
            f"{summary.images} immutable images (sha256:{summary.sha256})"
        )
        return 0
    except CandidateLockError as error:
        print(f"Candidate lock invalid: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
