#!/usr/bin/env python3
"""Evaluation result rules, aggregation, report rendering, and comparison."""

from __future__ import annotations

import argparse
import html
import json
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path
from typing import Any


TERMINAL_FAILURES = {"technical_error", "evaluation_error", "incomplete"}


class EvaluationReportError(RuntimeError):
    pass


def get_path(value: Any, path: str | None) -> Any:
    if not path:
        return value
    current = value
    for part in path.split("."):
        if isinstance(current, list):
            try:
                current = current[int(part)]
            except (ValueError, IndexError) as error:
                raise KeyError(path) from error
        elif isinstance(current, dict) and part in current:
            current = current[part]
        else:
            raise KeyError(path)
    return current


def evaluate_rule(rule: dict[str, Any], sources: dict[str, Any]) -> dict[str, Any]:
    source = rule["source"]
    operator = rule["operator"]
    path = rule.get("path")
    try:
        actual = get_path(sources.get(source), path)
        exists = actual is not None
    except KeyError:
        actual = None
        exists = False
    expected = rule.get("expected")
    if operator == "exists":
        passed = exists == bool(expected if "expected" in rule else True)
    elif not exists:
        passed = False
    elif operator == "equals":
        passed = actual == expected
    elif operator == "contains":
        passed = str(expected) in (actual if isinstance(actual, str) else json.dumps(actual, sort_keys=True))
    elif operator == "notContains":
        passed = str(expected) not in (actual if isinstance(actual, str) else json.dumps(actual, sort_keys=True))
    elif operator == "regex":
        passed = re.search(str(expected), actual if isinstance(actual, str) else json.dumps(actual, sort_keys=True)) is not None
    elif operator == "countAtLeast":
        passed = hasattr(actual, "__len__") and len(actual) >= int(expected)
    else:
        raise EvaluationReportError(f"Unsupported rule operator: {operator}")
    return {
        "id": rule.get("id"),
        "source": source,
        "path": path,
        "operator": operator,
        "expected": expected,
        "actual": actual,
        "passed": passed,
    }


def parse_evaluator_response(text: str) -> dict[str, Any]:
    candidate = text.strip()
    if candidate.startswith("```"):
        lines = candidate.splitlines()
        if lines and lines[0].startswith("```"):
            lines = lines[1:]
        if lines and lines[-1].strip() == "```":
            lines = lines[:-1]
        candidate = "\n".join(lines).strip()
    try:
        value = json.loads(candidate)
    except json.JSONDecodeError as error:
        raise EvaluationReportError(f"Evaluator returned invalid JSON: {error}") from error
    if not isinstance(value, dict) or not isinstance(value.get("passed"), bool):
        raise EvaluationReportError("Evaluator response requires boolean 'passed'.")
    if not isinstance(value.get("reason"), str) or not value["reason"].strip():
        raise EvaluationReportError("Evaluator response requires non-empty 'reason'.")
    evidence = value.get("evidence", [])
    if not isinstance(evidence, list) or not all(isinstance(item, str) for item in evidence):
        raise EvaluationReportError("Evaluator response 'evidence' must be a string array.")
    return {"passed": value["passed"], "reason": value["reason"], "evidence": evidence}


@dataclass
class BudgetTracker:
    max_total_tokens: int | None
    max_cost_usd: float | None
    total_tokens: int = 0
    cost_usd: float = 0.0

    def add(self, input_tokens: int | None, output_tokens: int | None, cost_usd: float | None) -> None:
        self.total_tokens += int(input_tokens or 0) + int(output_tokens or 0)
        self.cost_usd += float(cost_usd or 0)

    def exhausted(self) -> bool:
        return (
            self.max_total_tokens is not None and self.total_tokens >= self.max_total_tokens
        ) or (
            self.max_cost_usd is not None and self.cost_usd >= self.max_cost_usd
        )

    def as_dict(self) -> dict[str, Any]:
        return {
            "maxTotalTokens": self.max_total_tokens,
            "maxCostUsd": self.max_cost_usd,
            "observedTotalTokens": self.total_tokens,
            "observedCostUsd": round(self.cost_usd, 8),
            "thresholdReached": self.exhausted(),
            "policy": "Observed threshold; an in-flight provider request can overshoot the limit.",
        }


def aggregate_report(report: dict[str, Any]) -> dict[str, Any]:
    grouped: dict[tuple[str, str], list[dict[str, Any]]] = {}
    for attempt in report.get("attempts", []):
        grouped.setdefault((attempt["scenarioId"], attempt["profileId"]), []).append(attempt)
    summaries = []
    for (scenario_id, profile_id), attempts in sorted(grouped.items()):
        required = int(attempts[0]["requiredPasses"])
        passed = sum(1 for attempt in attempts if attempt.get("classification") == "passed")
        classification = "passed" if passed >= required and len(attempts) >= int(attempts[0]["plannedAttempts"]) else "failed"
        if any(attempt.get("classification") in TERMINAL_FAILURES for attempt in attempts):
            classification = "incomplete" if any(attempt.get("classification") == "incomplete" for attempt in attempts) else "failed"
        duration = sum(float(attempt.get("durationSeconds", 0)) for attempt in attempts)
        total_tokens = sum(int(attempt.get("usage", {}).get("totalTokens", 0)) for attempt in attempts)
        cost = sum(float(attempt.get("usage", {}).get("estimatedCostUsd", 0)) for attempt in attempts)
        summaries.append({
            "scenarioId": scenario_id,
            "profileId": profile_id,
            "plannedAttempts": int(attempts[0]["plannedAttempts"]),
            "requiredPasses": required,
            "completedAttempts": len(attempts),
            "passedAttempts": passed,
            "successRate": round(passed / len(attempts), 4) if attempts else 0.0,
            "totalDurationSeconds": round(duration, 3),
            "averageDurationSeconds": round(duration / len(attempts), 3) if attempts else 0.0,
            "totalTokens": total_tokens,
            "estimatedCostUsd": round(cost, 8),
            "classification": classification,
            "observation": f"{passed}/{len(attempts)} observed attempts passed; this is not a statistical reliability claim.",
        })
    report["summaries"] = summaries
    classifications: dict[str, int] = {}
    for attempt in report.get("attempts", []):
        value = str(attempt.get("classification", "unknown"))
        classifications[value] = classifications.get(value, 0) + 1
    report["classificationCounts"] = classifications
    report["status"] = "passed" if summaries and all(item["classification"] == "passed" for item in summaries) else "failed"
    return report


def compatibility_key(report: dict[str, Any]) -> dict[str, Any]:
    suite = report.get("suite", {})
    evaluator = report.get("evaluator", {})
    return {
        "suiteId": suite.get("id"),
        "suiteVersion": suite.get("version"),
        "suiteHash": suite.get("sha256"),
        "evaluatorProvider": evaluator.get("providerId"),
        "evaluatorModel": evaluator.get("model"),
        "rubricHash": evaluator.get("rubricHash"),
        "referenceHash": evaluator.get("referenceHash"),
        "profiles": sorted(report.get("selection", {}).get("profiles", [])),
        "scenarios": sorted(report.get("selection", {}).get("scenarios", [])),
    }


def compare_reports(baseline: dict[str, Any], result: dict[str, Any]) -> dict[str, Any]:
    baseline_key = compatibility_key(baseline)
    result_key = compatibility_key(result)
    differences = [key for key in baseline_key if baseline_key[key] != result_key[key]]
    base_summaries = {(item["scenarioId"], item["profileId"]): item for item in baseline.get("summaries", [])}
    result_summaries = {(item["scenarioId"], item["profileId"]): item for item in result.get("summaries", [])}
    rows = []
    for key in sorted(set(base_summaries) | set(result_summaries)):
        before = base_summaries.get(key)
        after = result_summaries.get(key)
        before_status = before.get("classification") if before else "missing"
        after_status = after.get("classification") if after else "missing"
        if before_status == "passed" and after_status != "passed":
            change = "regression"
        elif before_status != "passed" and after_status == "passed":
            change = "improvement"
        elif before_status == after_status:
            change = "unchanged"
        else:
            change = "changed"
        rows.append({
            "scenarioId": key[0], "profileId": key[1],
            "baseline": before_status, "result": after_status, "change": change,
            "baselineSuccessRate": before.get("successRate") if before else None,
            "resultSuccessRate": after.get("successRate") if after else None,
            "baselineAverageDurationSeconds": before.get("averageDurationSeconds") if before else None,
            "resultAverageDurationSeconds": after.get("averageDurationSeconds") if after else None,
            "baselineTotalTokens": before.get("totalTokens") if before else None,
            "resultTotalTokens": after.get("totalTokens") if after else None,
            "baselineEstimatedCostUsd": before.get("estimatedCostUsd") if before else None,
            "resultEstimatedCostUsd": after.get("estimatedCostUsd") if after else None,
        })
    return {
        "schemaVersion": 1,
        "comparison": "limited" if differences else "comparable",
        "compatibilityDifferences": differences,
        "baselineRunId": baseline.get("runId"),
        "resultRunId": result.get("runId"),
        "rows": rows,
        "regressions": sum(1 for row in rows if row["change"] == "regression"),
    }


def write_json(path: Path, value: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def write_html(path: Path, report: dict[str, Any], comparison: dict[str, Any] | None = None) -> None:
    rows = "".join(
        "<tr>" + "".join(f"<td>{html.escape(str(value))}</td>" for value in (
            item["scenarioId"], item["profileId"], item["passedAttempts"],
            item["completedAttempts"], item["requiredPasses"], item["successRate"], item["classification"],
        )) + "</tr>" for item in report.get("summaries", [])
    )
    compare_section = ""
    if comparison:
        compare_rows = "".join(
            "<tr>" + "".join(f"<td>{html.escape(str(row[key]))}</td>" for key in (
                "scenarioId", "profileId", "baseline", "result",
                "baselineSuccessRate", "resultSuccessRate", "change"
            )) + "</tr>" for row in comparison["rows"]
        )
        compare_section = f"<h2>Baseline comparison ({html.escape(comparison['comparison'])})</h2><table><tr><th>Scenario</th><th>Profile</th><th>Baseline</th><th>Result</th><th>Baseline rate</th><th>Result rate</th><th>Change</th></tr>{compare_rows}</table>"
    document = f"""<!doctype html><html><head><meta charset="utf-8"><title>OpenParrot evaluation</title>
<style>body{{font:15px system-ui;margin:2rem;max-width:1100px}}table{{border-collapse:collapse;width:100%}}th,td{{padding:.55rem;border:1px solid #ccc;text-align:left}}pre{{white-space:pre-wrap}}</style></head>
<body><h1>OpenParrot evaluation: {html.escape(str(report.get('runId')))}</h1>
<p>Status: <strong>{html.escape(str(report.get('status')))}</strong></p>
<table><tr><th>Scenario</th><th>Profile</th><th>Passed</th><th>Completed</th><th>Required</th><th>Success rate</th><th>Status</th></tr>{rows}</table>
{compare_section}<h2>Machine-readable details</h2><pre>{html.escape(json.dumps(report, indent=2, sort_keys=True))}</pre></body></html>"""
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(document, encoding="utf-8")


def write_junit(path: Path, report: dict[str, Any]) -> None:
    attempts = report.get("attempts", [])
    suite = ET.Element("testsuite", {
        "name": f"openparrot-evaluation-{report.get('runId', 'unknown')}",
        "tests": str(len(attempts)),
        "failures": str(sum(item.get("classification") != "passed" for item in attempts)),
        "time": str(round(sum(float(item.get("durationSeconds", 0)) for item in attempts), 3)),
    })
    for item in attempts:
        case = ET.SubElement(suite, "testcase", {
            "classname": item["profileId"],
            "name": f"{item['scenarioId']} attempt {item['attempt']}",
            "time": str(item.get("durationSeconds", 0)),
        })
        usage = item.get("usage", {})
        properties = ET.SubElement(case, "properties")
        ET.SubElement(properties, "property", {
            "name": "totalTokens", "value": str(usage.get("totalTokens", 0))
        })
        ET.SubElement(properties, "property", {
            "name": "estimatedCostUsd", "value": str(usage.get("estimatedCostUsd", 0))
        })
        if item.get("classification") != "passed":
            failure = ET.SubElement(case, "failure", {"message": str(item.get("classification"))})
            failure.text = json.dumps({
                "error": item.get("error"), "hardRules": item.get("hardRules"),
                "evaluator": item.get("evaluator"), "evaluationError": item.get("evaluationError"),
            }, ensure_ascii=False, sort_keys=True)
        output = ET.SubElement(case, "system-out")
        output.text = str(item.get("output", ""))
    path.parent.mkdir(parents=True, exist_ok=True)
    ET.ElementTree(suite).write(path, encoding="utf-8", xml_declaration=True)


def load_report(path: Path) -> dict[str, Any]:
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        raise EvaluationReportError(f"Cannot read report {path}: {error}") from error
    if not isinstance(value, dict) or value.get("schemaVersion") != 1:
        raise EvaluationReportError(f"{path} is not an evaluation report.")
    return value


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--baseline", required=True, type=Path)
    parser.add_argument("--result", required=True, type=Path)
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    try:
        if args.out and args.out.resolve() in {args.baseline.resolve(), args.result.resolve()}:
            raise EvaluationReportError("Comparison output must not overwrite an input report.")
        comparison = compare_reports(load_report(args.baseline), load_report(args.result))
        if args.out:
            write_json(args.out, comparison)
        print(json.dumps(comparison, indent=2, sort_keys=True))
        return 0
    except EvaluationReportError as error:
        print(f"Evaluation comparison failed: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
