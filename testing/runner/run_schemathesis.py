#!/usr/bin/env python3
"""Run the safe read-only Schemathesis profile against deployed services."""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
from pathlib import Path
from typing import Any


TESTING_ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = TESTING_ROOT.parent
VALID_ID = re.compile(r"^[a-z0-9][a-z0-9-]*$")
PROFILE_FILE = TESTING_ROOT / "contracts" / "schemathesis-readonly.json"


def load_profile() -> dict[str, Any]:
    try:
        profile = json.loads(PROFILE_FILE.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        raise RuntimeError(f"Cannot read {PROFILE_FILE}: {error}") from error
    if not isinstance(profile, dict) or profile.get("profile") != "readonly":
        raise RuntimeError(f"{PROFILE_FILE} must define the readonly profile.")
    if profile.get("method") != "GET":
        raise RuntimeError("The readonly profile must remain GET-only.")
    services = profile.get("services")
    if not isinstance(services, dict) or not services:
        raise RuntimeError(f"{PROFILE_FILE} must define at least one service.")
    return profile


def compose_command() -> list[str]:
    return [
        "docker",
        "compose",
        "--env-file",
        str(TESTING_ROOT / "config" / "e2e.env"),
        "-f",
        str(REPO_ROOT / "docker" / "compose.local-source.yml"),
        "-f",
        str(TESTING_ROOT / "compose" / "docker-compose.e2e.yml"),
    ]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--profile", choices=["readonly"], default="readonly")
    args = parser.parse_args()

    report_id = os.environ.get("E2E_REPORT_RUN_ID", "schema-readonly")
    if not VALID_ID.fullmatch(report_id):
        parser.error(f"Invalid E2E_REPORT_RUN_ID '{report_id}'.")
    internal_key = os.environ.get("OPENPARROT_SECURITY_INTERNAL_API_KEY")
    if not internal_key:
        parser.error("OPENPARROT_SECURITY_INTERNAL_API_KEY is not set.")

    profile = load_profile()
    checks = profile.get("checks", [])
    if not isinstance(checks, list) or not all(
        isinstance(check, str) and check for check in checks
    ):
        parser.error(f"{PROFILE_FILE}: checks must contain strings.")
    seed = profile.get("seed")
    if not isinstance(seed, int):
        parser.error(f"{PROFILE_FILE}: seed must be an integer.")

    failures = 0
    for service, service_profile in profile["services"].items():
        if not isinstance(service, str) or not VALID_ID.fullmatch(service):
            parser.error(f"{PROFILE_FILE}: invalid service id '{service}'.")
        if not isinstance(service_profile, dict):
            parser.error(f"{PROFILE_FILE}: service '{service}' must be an object.")
        spec_file = service_profile.get("spec")
        base_url = service_profile.get("baseUrl")
        exclude_paths = service_profile.get("excludePaths", {})
        if not isinstance(spec_file, str) or not spec_file.endswith(".json"):
            parser.error(f"{PROFILE_FILE}: service '{service}' has an invalid spec.")
        if not isinstance(base_url, str) or not base_url.startswith("http://"):
            parser.error(
                f"{PROFILE_FILE}: service '{service}' has an invalid baseUrl."
            )
        if not isinstance(exclude_paths, dict) or not all(
            isinstance(path, str)
            and path.startswith("/")
            and isinstance(reason, str)
            and reason
            for path, reason in exclude_paths.items()
        ):
            parser.error(
                f"{PROFILE_FILE}: service '{service}' has invalid excludePaths."
            )

        report_dir = f"/reports/{report_id}/schemathesis/{service}"
        command = compose_command() + [
            "--profile",
            "test-tools",
            "run",
            "--rm",
            "--no-deps",
            "schemathesis-internal",
            "run",
            f"/workspace/docs/openapi/{spec_file}",
            "--url",
            base_url,
            "--include-method",
            profile["method"],
            "--phases",
            "coverage",
            "--mode",
            "positive",
            "--checks",
            ",".join(checks),
            "--seed",
            str(seed),
            "--generation-deterministic",
            "--workers",
            "1",
            "--header",
            f"X-OpenParrot-ApiKey:{internal_key}",
            "--output-sanitize",
            "true",
            "--report",
            "junit,har",
            "--report-dir",
            report_dir,
        ]
        for path in exclude_paths:
            command.extend(["--exclude-path", path])
        print(f"\nSchemathesis read-only profile: {service}", flush=True)
        result = subprocess.run(command, cwd=REPO_ROOT, check=False)
        if result.returncode != 0:
            failures += 1

    print(
        "\nUpdater skipped: it is not present in the E2E Compose stack and "
        "requires an isolated Docker backend."
    )
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
