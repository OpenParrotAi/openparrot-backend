#!/usr/bin/env python3
"""Resolve declarative E2E cases and execute them with lane-specific Hurl."""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from candidate_lock import CandidateLockError, CandidateLockSummary, load_lock
from setup_manifest import SetupManifestError, SetupManifestSummary, load_manifest


TESTING_ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = TESTING_ROOT.parent
COMPOSE_FILES = (
    REPO_ROOT / "docker" / "compose.local-source.yml",
    TESTING_ROOT / "compose" / "docker-compose.e2e.yml",
)
VALID_ID = re.compile(r"^[a-z0-9][a-z0-9-]*$")


class MetadataError(RuntimeError):
    pass


@dataclass(frozen=True)
class Case:
    case_id: str
    description: str
    lane: str
    steps_file: Path
    order: int
    serial_group: str | None
    tags: frozenset[str]
    covers: tuple[str, ...]
    metadata_file: Path


def read_json(path: Path) -> dict[str, Any]:
    try:
        with path.open("r", encoding="utf-8") as handle:
            value = json.load(handle)
    except (OSError, json.JSONDecodeError) as error:
        raise MetadataError(f"Cannot read {path}: {error}") from error
    if not isinstance(value, dict):
        raise MetadataError(f"{path} must contain a JSON object.")
    return value


def load_run(run_name: str) -> dict[str, Any]:
    if not VALID_ID.fullmatch(run_name):
        raise MetadataError(f"Invalid run name '{run_name}'.")
    path = TESTING_ROOT / "runs" / f"{run_name}.json"
    run = read_json(path)
    if run.get("id") != run_name:
        raise MetadataError(f"{path}: id must be '{run_name}'.")
    parallelism = run.get("parallelism", 1)
    if parallelism != 1:
        raise MetadataError(
            f"{path}: the initial runner requires parallelism=1; got {parallelism}."
        )
    return run


def load_run_setup(run: dict[str, Any]) -> SetupManifestSummary | None:
    raw_path = run.get("setupManifest")
    if raw_path is None:
        return None
    if not isinstance(raw_path, str) or not raw_path.endswith(".json"):
        raise MetadataError("setupManifest must be a JSON path relative to testing/.")
    path = (TESTING_ROOT / raw_path).resolve()
    try:
        path.relative_to((TESTING_ROOT / "setups").resolve())
    except ValueError as error:
        raise MetadataError("setupManifest must remain inside testing/setups/.") from error
    _, summary = load_manifest(path)
    return summary


def load_candidate(
    run: dict[str, Any], argument: str | None
) -> CandidateLockSummary | None:
    if not run.get("requiresCandidateLock", False):
        return None
    raw_path = argument or os.environ.get("CANDIDATE_LOCK")
    if not raw_path:
        raise MetadataError(
            "This run requires --candidate-lock PATH or the CANDIDATE_LOCK environment variable."
        )
    _, summary = load_lock(Path(raw_path))
    expected_revision = os.environ.get("EXPECTED_CANDIDATE_REVISION")
    if expected_revision and summary.source_revision != expected_revision:
        raise MetadataError(
            "Candidate source revision does not match EXPECTED_CANDIDATE_REVISION "
            f"({summary.source_revision} != {expected_revision})."
        )
    return summary


def load_cases() -> list[Case]:
    cases: list[Case] = []
    seen_ids: dict[str, Path] = {}
    for metadata_file in sorted((TESTING_ROOT / "cases").glob("**/case.json")):
        value = read_json(metadata_file)
        case_id = value.get("id")
        if not isinstance(case_id, str) or not VALID_ID.fullmatch(case_id):
            raise MetadataError(f"{metadata_file}: invalid or missing id.")
        if case_id in seen_ids:
            raise MetadataError(
                f"Duplicate case id '{case_id}' in {seen_ids[case_id]} and "
                f"{metadata_file}."
            )
        seen_ids[case_id] = metadata_file

        lane = value.get("lane")
        if lane not in {"public", "internal"}:
            raise MetadataError(
                f"{metadata_file}: lane must be 'public' or 'internal'."
            )

        raw_steps = value.get("stepsFile", "steps.hurl")
        if not isinstance(raw_steps, str) or not raw_steps.endswith(".hurl"):
            raise MetadataError(f"{metadata_file}: stepsFile must be a .hurl file.")
        steps_file = (metadata_file.parent / raw_steps).resolve()
        try:
            steps_file.relative_to(metadata_file.parent.resolve())
        except ValueError as error:
            raise MetadataError(
                f"{metadata_file}: stepsFile must remain inside the case directory."
            ) from error
        if not steps_file.is_file():
            raise MetadataError(f"{metadata_file}: missing {raw_steps}.")

        raw_tags = value.get("tags", [])
        raw_covers = value.get("covers", [])
        if not isinstance(raw_tags, list) or not all(
            isinstance(tag, str) and VALID_ID.fullmatch(tag) for tag in raw_tags
        ):
            raise MetadataError(f"{metadata_file}: tags must contain valid IDs.")
        if not isinstance(raw_covers, list) or not all(
            isinstance(operation, str) for operation in raw_covers
        ):
            raise MetadataError(f"{metadata_file}: covers must contain strings.")

        order = value.get("order", 100)
        if not isinstance(order, int) or order < 0:
            raise MetadataError(f"{metadata_file}: order must be a non-negative int.")

        serial_group = value.get("serialGroup")
        if serial_group is not None and (
            not isinstance(serial_group, str) or not VALID_ID.fullmatch(serial_group)
        ):
            raise MetadataError(f"{metadata_file}: invalid serialGroup.")

        cases.append(
            Case(
                case_id=case_id,
                description=str(value.get("description", "")),
                lane=lane,
                steps_file=steps_file,
                order=order,
                serial_group=serial_group,
                tags=frozenset(raw_tags),
                covers=tuple(raw_covers),
                metadata_file=metadata_file,
            )
        )
    return cases


def select_cases(run: dict[str, Any], cases: list[Case]) -> list[Case]:
    include = set(run.get("includeTags", []))
    exclude = set(run.get("excludeTags", []))
    if not all(isinstance(tag, str) and VALID_ID.fullmatch(tag) for tag in include):
        raise MetadataError("includeTags contains an invalid tag.")
    if not all(isinstance(tag, str) and VALID_ID.fullmatch(tag) for tag in exclude):
        raise MetadataError("excludeTags contains an invalid tag.")

    selected = [
        case
        for case in cases
        if (not include or bool(case.tags & include)) and not bool(case.tags & exclude)
    ]
    selected.sort(key=lambda case: (case.order, case.lane, case.case_id))
    if not selected:
        raise MetadataError(f"Run '{run['id']}' selects no cases.")
    return selected


def compose_command() -> list[str]:
    command = [
        "docker",
        "compose",
        "--env-file",
        str(TESTING_ROOT / "config" / "e2e.env"),
    ]
    for compose_file in COMPOSE_FILES:
        command.extend(["-f", str(compose_file)])
    return command


def report_id(run: dict[str, Any]) -> str:
    value = os.environ.get("E2E_REPORT_RUN_ID", run["id"])
    if not VALID_ID.fullmatch(value):
        raise MetadataError(f"Invalid E2E_REPORT_RUN_ID '{value}'.")
    return value


def write_resolved_run(
    run: dict[str, Any],
    selected: list[Case],
    destination: Path,
    setup: SetupManifestSummary | None = None,
    candidate: CandidateLockSummary | None = None,
) -> None:
    destination.parent.mkdir(parents=True, exist_ok=True)
    payload = {
        "run": run,
        "composeProject": os.environ.get("COMPOSE_PROJECT_NAME"),
        "setupManifest": setup.as_dict() if setup else None,
        "candidateLock": candidate.as_dict() if candidate else None,
        "cases": [
            {
                "id": case.case_id,
                "lane": case.lane,
                "order": case.order,
                "serialGroup": case.serial_group,
                "tags": sorted(case.tags),
                "covers": list(case.covers),
                "stepsFile": str(case.steps_file.relative_to(REPO_ROOT)),
            }
            for case in selected
        ],
    }
    destination.write_text(
        json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8"
    )


def execute_case(case: Case, run_report_id: str) -> None:
    service = f"hurl-{case.lane}"
    variables_file = f"/workspace/testing/config/{case.lane}.variables"
    case_path = f"/workspace/{case.steps_file.relative_to(REPO_ROOT)}"
    report_root = f"/reports/{run_report_id}"
    lane_arguments = (
        ["--header", "Host: localhost"] if case.lane == "public" else []
    )

    command = compose_command() + [
        "--profile",
        "test-tools",
        "run",
        "--rm",
        "--no-deps",
        service,
        "--test",
        "--jobs",
        "1",
        "--error-format",
        "long",
        "--file-root",
        "/workspace",
        "--variables-file",
        variables_file,
        "--secrets-file",
        "/workspace/testing/config/e2e.secrets",
        *lane_arguments,
        "--report-junit",
        f"{report_root}/hurl-junit.xml",
        "--report-html",
        f"{report_root}/hurl-html",
        "--report-json",
        f"{report_root}/hurl-json",
        case_path,
    ]
    print(
        f"\n[{case.order:03d}] {case.case_id} ({case.lane}) - {case.description}",
        flush=True,
    )
    subprocess.run(command, cwd=REPO_ROOT, check=True)


def validate_coverage(run: dict[str, Any], run_report_id: str) -> None:
    report = TESTING_ROOT / "reports" / run_report_id / "coverage.json"
    command = [
        sys.executable,
        str(TESTING_ROOT / "runner" / "coverage.py"),
        "--json-out",
        str(report),
    ]
    if not run.get("allowPlannedCoverage", True):
        command.append("--strict")
    subprocess.run(command, cwd=REPO_ROOT, check=True)


def print_cases(
    run: dict[str, Any],
    selected: list[Case],
    setup: SetupManifestSummary | None = None,
) -> None:
    print(f"{run['id']}: {run.get('description', '')}")
    if setup:
        print(
            f"  setup: {setup.manifest_id} v{setup.version} "
            f"sha256:{setup.sha256}"
        )
    for case in selected:
        tags = ",".join(sorted(case.tags))
        print(
            f"  {case.order:03d} {case.lane:8s} {case.case_id:36s} [{tags}]"
        )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--run", default="smoke")
    parser.add_argument("--list", action="store_true")
    parser.add_argument("--skip-coverage", action="store_true")
    parser.add_argument("--candidate-lock")
    args = parser.parse_args()

    try:
        run = load_run(args.run)
        setup = load_run_setup(run)
        selected = select_cases(run, load_cases())
        print_cases(run, selected, setup)
        if args.list:
            return 0

        candidate = load_candidate(run, args.candidate_lock)
        current_report_id = report_id(run)
        report_dir = TESTING_ROOT / "reports" / current_report_id
        write_resolved_run(
            run,
            selected,
            report_dir / "resolved-run.json",
            setup,
            candidate,
        )
        if not args.skip_coverage:
            validate_coverage(run, current_report_id)

        for case in selected:
            execute_case(case, current_report_id)
        print(f"\nRun '{run['id']}' completed successfully.")
        return 0
    except (
        CandidateLockError,
        MetadataError,
        SetupManifestError,
        subprocess.CalledProcessError,
    ) as error:
        print(f"E2E run failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
