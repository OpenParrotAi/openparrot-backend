#!/usr/bin/env python3
"""Validate the OpenAPI inventory and report E2E coverage classifications."""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
from collections import Counter, defaultdict
from datetime import date
from pathlib import Path
from typing import Any


TESTING_ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = TESTING_ROOT.parent
HTTP_METHODS = {"get", "post", "put", "patch", "delete", "head", "options", "trace"}


class CoverageError(RuntimeError):
    pass


def read_json(path: Path) -> Any:
    try:
        with path.open("r", encoding="utf-8") as handle:
            return json.load(handle)
    except (OSError, json.JSONDecodeError) as error:
        raise CoverageError(f"Cannot read {path}: {error}") from error


def spec_hash(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(128 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def load_operations(policy: dict[str, Any]) -> tuple[dict[str, dict[str, Any]], list[str]]:
    operations: dict[str, dict[str, Any]] = {}
    errors: list[str] = []
    for service, settings in policy["specs"].items():
        path = REPO_ROOT / settings["file"]
        actual_hash = spec_hash(path)
        if actual_hash != settings["sha256"]:
            errors.append(
                f"{service} contract hash changed: expected {settings['sha256']}, "
                f"got {actual_hash}. Review the API change and update coverage policy."
            )
        document = read_json(path)
        for api_path, path_item in document.get("paths", {}).items():
            for method, operation in path_item.items():
                if method.lower() not in HTTP_METHODS:
                    continue
                key = f"{service}:{method.upper()} {api_path}"
                if key in operations:
                    raise CoverageError(f"Duplicate operation key {key}.")
                operations[key] = {
                    "service": service,
                    "method": method.upper(),
                    "path": api_path,
                    "operationId": operation.get("operationId"),
                    "internal": operation.get("x-internal") is True,
                    "classification": settings.get("defaultClassification", "planned"),
                    "sources": [],
                }
    return operations, errors


def apply_generated_rules(
    operations: dict[str, dict[str, Any]], policy: dict[str, Any]
) -> list[str]:
    errors: list[str] = []
    for rule in policy.get("generatedRules", []):
        services = set(rule.get("services", []))
        methods = {method.upper() for method in rule.get("methods", [])}
        excluded_operations: set[str] = set()
        config_path = rule.get("config")
        if config_path:
            profile = read_json(REPO_ROOT / config_path)
            profile_services = profile.get("services", {})
            for service in services:
                service_profile = profile_services.get(service.lower())
                if not isinstance(service_profile, dict):
                    errors.append(
                        f"Generated profile {rule['profile']} has no config for "
                        f"service {service}."
                    )
                    continue
                for path in service_profile.get("excludePaths", {}):
                    for method in methods:
                        key = f"{service}:{method} {path}"
                        if key not in operations:
                            errors.append(
                                f"Generated profile {rule['profile']} excludes "
                                f"unknown operation: {key}"
                            )
                        excluded_operations.add(key)

        for key, operation in operations.items():
            if (
                operation["service"] in services
                and operation["method"] in methods
                and key not in excluded_operations
            ):
                operation["classification"] = "generated"
                operation["sources"].append(rule["profile"])
    return errors


def apply_exclusions(operations: dict[str, dict[str, Any]]) -> list[str]:
    errors: list[str] = []
    exclusions_path = TESTING_ROOT / "contracts" / "exclusions.json"
    exclusions = read_json(exclusions_path)
    for exclusion in exclusions.get("exclusions", []):
        key = exclusion.get("operation")
        if key not in operations:
            errors.append(f"Exclusion references unknown operation: {key}")
            continue
        required = ("reason", "owner", "expires")
        missing = [field for field in required if not exclusion.get(field)]
        if missing:
            errors.append(f"Exclusion {key} is missing: {', '.join(missing)}")
            continue
        try:
            expiry = date.fromisoformat(exclusion["expires"])
        except ValueError:
            errors.append(f"Exclusion {key} has invalid expiry date.")
            continue
        if expiry < date.today():
            errors.append(f"Exclusion {key} expired on {expiry.isoformat()}.")
            continue
        operations[key]["classification"] = "excluded"
        operations[key]["sources"].append(f"exclusion:{exclusion['owner']}")
    return errors


def apply_journeys(operations: dict[str, dict[str, Any]]) -> list[str]:
    errors: list[str] = []
    seen_case_ids: set[str] = set()
    for metadata_path in sorted((TESTING_ROOT / "cases").glob("**/case.json")):
        metadata = read_json(metadata_path)
        case_id = metadata.get("id")
        if not isinstance(case_id, str):
            errors.append(f"{metadata_path} has no valid case id.")
            continue
        if case_id in seen_case_ids:
            errors.append(f"Duplicate case id in coverage inventory: {case_id}")
        seen_case_ids.add(case_id)
        for key in metadata.get("covers", []):
            if key not in operations:
                errors.append(f"Case {case_id} references unknown operation: {key}")
                continue
            operations[key]["classification"] = "journey"
            operations[key]["sources"].append(f"case:{case_id}")
    return errors


def build_report(operations: dict[str, dict[str, Any]], errors: list[str]) -> dict[str, Any]:
    counts = Counter(
        operation["classification"] for operation in operations.values()
    )
    by_service: dict[str, Counter[str]] = defaultdict(Counter)
    for operation in operations.values():
        by_service[operation["service"]][operation["classification"]] += 1
        by_service[operation["service"]]["total"] += 1

    return {
        "summary": {
            "total": len(operations),
            "journey": counts["journey"],
            "generated": counts["generated"],
            "excluded": counts["excluded"],
            "planned": counts["planned"],
        },
        "services": {
            service: dict(sorted(counts.items()))
            for service, counts in sorted(by_service.items())
        },
        "errors": errors,
        "operations": [
            {"key": key, **operation}
            for key, operation in sorted(operations.items())
        ],
    }


def print_report(report: dict[str, Any]) -> None:
    print("OpenAPI E2E coverage")
    print("service    total  journey  generated  excluded  planned")
    for service, counts in report["services"].items():
        print(
            f"{service:10s}"
            f"{counts.get('total', 0):7d}"
            f"{counts.get('journey', 0):9d}"
            f"{counts.get('generated', 0):11d}"
            f"{counts.get('excluded', 0):10d}"
            f"{counts.get('planned', 0):9d}"
        )
    summary = report["summary"]
    print(
        "total "
        f"{summary['total']}: journey={summary['journey']}, "
        f"generated={summary['generated']}, excluded={summary['excluded']}, "
        f"planned={summary['planned']}"
    )
    for error in report["errors"]:
        print(f"ERROR: {error}", file=sys.stderr)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--strict", action="store_true")
    parser.add_argument("--json-out", type=Path)
    args = parser.parse_args()

    try:
        policy = read_json(TESTING_ROOT / "contracts" / "coverage-policy.json")
        operations, errors = load_operations(policy)
        errors.extend(apply_generated_rules(operations, policy))
        errors.extend(apply_exclusions(operations))
        errors.extend(apply_journeys(operations))
        report = build_report(operations, errors)
        print_report(report)
        if args.json_out:
            args.json_out.parent.mkdir(parents=True, exist_ok=True)
            args.json_out.write_text(
                json.dumps(report, indent=2, sort_keys=True) + "\n",
                encoding="utf-8",
            )
        if errors:
            return 1
        if args.strict and report["summary"]["planned"] > 0:
            print(
                "Strict coverage failed: planned operations remain.",
                file=sys.stderr,
            )
            return 1
        return 0
    except (CoverageError, KeyError, TypeError) as error:
        print(f"Coverage check failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
