#!/usr/bin/env python3
"""Load and validate versioned live-evaluation suites."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any
from urllib.parse import urlparse


VALID_ID = re.compile(r"^[a-z0-9][a-z0-9-]{0,63}$")
VALID_ENV = re.compile(r"^[A-Z][A-Z0-9_]*$")
PROVIDER_KINDS = {"OpenAI", "OpenRouter", "Claude", "Gemini", "Ollama"}
SCENARIO_KINDS = {"skill", "task", "workflow", "job"}
RULE_OPERATORS = {
    "equals", "contains", "notContains", "regex", "exists", "countAtLeast"
}
RULE_SOURCES = {"output", "run", "steps", "task", "workflow", "workspace"}


class EvaluationManifestError(RuntimeError):
    pass


@dataclass(frozen=True)
class EvaluationSuite:
    path: Path
    root: Path
    manifest: dict[str, Any]
    sha256: str

    @property
    def suite_id(self) -> str:
        return self.manifest["id"]

    @property
    def version(self) -> int:
        return self.manifest["version"]

    def read_text(self, relative_path: str) -> str:
        target = _safe_file(self.root, relative_path, "referenced file")
        try:
            return target.read_text(encoding="utf-8")
        except OSError as error:
            raise EvaluationManifestError(f"Cannot read {target}: {error}") from error

    def summary(self) -> dict[str, Any]:
        return {
            "id": self.suite_id,
            "version": self.version,
            "sha256": self.sha256,
            "path": str(self.path),
        }


def _read_json(path: Path) -> dict[str, Any]:
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        raise EvaluationManifestError(f"Cannot read {path}: {error}") from error
    if not isinstance(value, dict):
        raise EvaluationManifestError(f"{path} must contain a JSON object.")
    return value


def _id(value: Any, context: str) -> str:
    if not isinstance(value, str) or not VALID_ID.fullmatch(value):
        raise EvaluationManifestError(f"{context} must be a lowercase hyphenated ID.")
    return value


def _nonempty(value: Any, context: str) -> str:
    if not isinstance(value, str) or not value.strip():
        raise EvaluationManifestError(f"{context} must be a non-empty string.")
    return value


def _objects(value: Any, context: str, *, allow_empty: bool = False) -> list[dict[str, Any]]:
    if not isinstance(value, list) or (not value and not allow_empty):
        qualifier = "an array" if allow_empty else "a non-empty array"
        raise EvaluationManifestError(f"{context} must be {qualifier}.")
    if not all(isinstance(item, dict) for item in value):
        raise EvaluationManifestError(f"{context} must contain objects.")
    return value


def _unique(items: list[dict[str, Any]], context: str) -> set[str]:
    result: set[str] = set()
    for index, item in enumerate(items):
        item_id = _id(item.get("id"), f"{context}[{index}].id")
        if item_id in result:
            raise EvaluationManifestError(f"Duplicate {context} id '{item_id}'.")
        result.add(item_id)
    return result


def _refs(values: Any, available: set[str], context: str, *, allow_empty: bool = True) -> list[str]:
    if not isinstance(values, list) or (not allow_empty and not values) or not all(
        isinstance(value, str) and value for value in values
    ):
        raise EvaluationManifestError(f"{context} must contain string IDs.")
    missing = sorted(set(values) - available)
    if missing:
        raise EvaluationManifestError(f"{context} references undefined IDs: {', '.join(missing)}.")
    return values


def _safe_file(root: Path, relative: Any, context: str) -> Path:
    value = _nonempty(relative, context)
    candidate = Path(value)
    if candidate.is_absolute():
        raise EvaluationManifestError(f"{context} must be relative to the suite directory.")
    resolved = (root / candidate).resolve()
    try:
        resolved.relative_to(root.resolve())
    except ValueError as error:
        raise EvaluationManifestError(f"{context} escapes the suite directory.") from error
    if not resolved.is_file():
        raise EvaluationManifestError(f"{context} does not exist: {value}.")
    return resolved


def _workspace_path(value: Any, context: str) -> str:
    path = _nonempty(value, context)
    candidate = Path(path)
    if candidate.is_absolute() or path.startswith("/") or any(part in {"", ".", ".."} for part in candidate.parts):
        raise EvaluationManifestError(f"{context} must be a normalized relative workspace path.")
    return path


def _validate_provider(provider: dict[str, Any], context: str) -> None:
    if provider.get("kind") not in PROVIDER_KINDS:
        raise EvaluationManifestError(f"{context}.kind is unsupported.")
    api_key_env = provider.get("apiKeyEnv")
    if provider["kind"] == "Ollama" and api_key_env is None:
        pass
    elif not isinstance(api_key_env, str) or not VALID_ENV.fullmatch(api_key_env):
        raise EvaluationManifestError(f"{context}.apiKeyEnv must name an environment variable.")
    if "baseUrl" in provider:
        parsed = urlparse(_nonempty(provider["baseUrl"], f"{context}.baseUrl"))
        if parsed.scheme not in {"http", "https"} or not parsed.hostname or parsed.username or parsed.fragment:
            raise EvaluationManifestError(f"{context}.baseUrl must be an HTTP(S) URL without credentials or fragment.")
        if api_key_env is not None and parsed.scheme != "https":
            raise EvaluationManifestError(f"{context}.baseUrl must use HTTPS when credentials are configured.")
    models = _objects(provider.get("models"), f"{context}.models")
    model_names: set[str] = set()
    for index, model in enumerate(models):
        model_name = _nonempty(model.get("name"), f"{context}.models[{index}].name")
        if model_name in model_names:
            raise EvaluationManifestError(f"Duplicate {context}.models name '{model_name}'.")
        model_names.add(model_name)
        pricing = model.get("pricing")
        if pricing is not None:
            if not isinstance(pricing, dict) or any(
                not isinstance(pricing.get(key), (int, float)) or isinstance(pricing.get(key), bool) or pricing[key] < 0
                for key in ("inputPerMillionUsd", "outputPerMillionUsd")
            ):
                raise EvaluationManifestError(f"{context}.models[{index}].pricing is invalid.")


def _validate_dag(nodes: list[dict[str, Any]], context: str, agent_ids: set[str]) -> None:
    node_ids = _unique(nodes, context)
    dependencies: dict[str, list[str]] = {}
    for index, node in enumerate(nodes):
        _id(node.get("agentId"), f"{context}[{index}].agentId")
        if node["agentId"] not in agent_ids:
            raise EvaluationManifestError(f"{context}[{index}].agentId is undefined.")
        _nonempty(node.get("prompt"), f"{context}[{index}].prompt")
        dependencies[node["id"]] = _refs(node.get("dependsOn", []), node_ids, f"{context}[{index}].dependsOn")
    visiting: set[str] = set()
    visited: set[str] = set()

    def visit(node_id: str) -> None:
        if node_id in visiting:
            raise EvaluationManifestError(f"{context} contains a dependency cycle at '{node_id}'.")
        if node_id in visited:
            return
        visiting.add(node_id)
        for dependency in dependencies[node_id]:
            visit(dependency)
        visiting.remove(node_id)
        visited.add(node_id)

    for node_id in node_ids:
        visit(node_id)


def validate_manifest(manifest: dict[str, Any], root: Path) -> None:
    if manifest.get("schemaVersion") != 1:
        raise EvaluationManifestError("schemaVersion must be 1.")
    _id(manifest.get("id"), "id")
    version = manifest.get("version")
    if not isinstance(version, int) or isinstance(version, bool) or version < 1:
        raise EvaluationManifestError("version must be a positive integer.")

    admin = manifest.get("admin")
    if not isinstance(admin, dict):
        raise EvaluationManifestError("admin must be an object.")
    for key in ("emailEnv", "passwordEnv"):
        if not isinstance(admin.get(key), str) or not VALID_ENV.fullmatch(admin[key]):
            raise EvaluationManifestError(f"admin.{key} must name an environment variable.")

    providers = _objects(manifest.get("providers"), "providers")
    provider_ids = _unique(providers, "providers")
    provider_by_id = {item["id"]: item for item in providers}
    provider_kinds: set[str] = set()
    for index, provider in enumerate(providers):
        _validate_provider(provider, f"providers[{index}]")
        if provider["kind"] in provider_kinds:
            raise EvaluationManifestError(f"Provider kind '{provider['kind']}' may be configured only once.")
        provider_kinds.add(provider["kind"])

    users = _objects(manifest.get("users"), "users")
    user_ids = _unique(users, "users")
    for index, user in enumerate(users):
        _nonempty(user.get("email"), f"users[{index}].email")
        _nonempty(user.get("displayName"), f"users[{index}].displayName")
        value = user.get("passwordEnv")
        if not isinstance(value, str) or not VALID_ENV.fullmatch(value):
            raise EvaluationManifestError(f"users[{index}].passwordEnv must name an environment variable.")

    skills = _objects(manifest.get("skills"), "skills", allow_empty=True)
    skill_ids = _unique(skills, "skills")
    for index, skill in enumerate(skills):
        if skill.get("kind") not in {"UserSkill", "AgentSkill"}:
            raise EvaluationManifestError(f"skills[{index}].kind is invalid.")
        _safe_file(root, skill.get("instructionsFile"), f"skills[{index}].instructionsFile")

    agents = _objects(manifest.get("agents"), "agents")
    agent_ids = _unique(agents, "agents")
    for index, agent in enumerate(agents):
        context = f"agents[{index}]"
        if agent.get("kind") not in {"UserAgent", "BackofficeAgent"}:
            raise EvaluationManifestError(f"{context}.kind is invalid.")
        _nonempty(agent.get("displayName"), f"{context}.displayName")
        _safe_file(root, agent.get("instructionsFile"), f"{context}.instructionsFile")
        _refs(agent.get("skills", []), skill_ids, f"{context}.skills")
        delegated = _refs(agent.get("delegationAllowlist", []), agent_ids - {agent["id"]}, f"{context}.delegationAllowlist")
        tools = agent.get("toolAllowlist", [])
        if not isinstance(tools, list) or not all(isinstance(tool, str) and tool for tool in tools):
            raise EvaluationManifestError(f"{context}.toolAllowlist must contain strings.")
        if delegated and "agent_delegate" not in tools and "agent_delegation_plan" not in tools:
            raise EvaluationManifestError(f"{context} delegates agents but has no delegation tool.")

    profiles = _objects(manifest.get("profiles"), "profiles")
    profile_ids = _unique(profiles, "profiles")
    for index, profile in enumerate(profiles):
        assignments = profile.get("agents")
        if not isinstance(assignments, dict) or set(assignments) != agent_ids:
            raise EvaluationManifestError(f"profiles[{index}].agents must configure every defined agent exactly once.")
        for agent_id, assignment in assignments.items():
            if not isinstance(assignment, dict) or assignment.get("providerId") not in provider_ids:
                raise EvaluationManifestError(f"profiles[{index}].agents.{agent_id}.providerId is undefined.")
            _nonempty(assignment.get("model"), f"profiles[{index}].agents.{agent_id}.model")
            provider = provider_by_id[assignment["providerId"]]
            if assignment["model"] not in {model["name"] for model in provider["models"]}:
                raise EvaluationManifestError(f"profiles[{index}].agents.{agent_id}.model is not declared by its provider.")

    assignments = _objects(manifest.get("assignments"), "assignments")
    assigned: dict[str, set[str]] = {}
    for index, assignment in enumerate(assignments):
        if assignment.get("userId") not in user_ids:
            raise EvaluationManifestError(f"assignments[{index}].userId is undefined.")
        if assignment["userId"] in assigned:
            raise EvaluationManifestError(f"assignments contains duplicate user '{assignment['userId']}'.")
        assigned[assignment["userId"]] = set(_refs(assignment.get("agentIds"), agent_ids, f"assignments[{index}].agentIds", allow_empty=False))

    memory = _objects(manifest.get("memory", []), "memory", allow_empty=True)
    _unique(memory, "memory")
    for index, item in enumerate(memory):
        if item.get("userId") not in user_ids or item.get("agentId") not in agent_ids:
            raise EvaluationManifestError(f"memory[{index}] references an undefined user or agent.")
        _safe_file(root, item.get("contentFile"), f"memory[{index}].contentFile")

    workspaces = _objects(manifest.get("workspaces", []), "workspaces", allow_empty=True)
    workspace_ids = _unique(workspaces, "workspaces")
    for index, workspace in enumerate(workspaces):
        if workspace.get("userId") not in user_ids:
            raise EvaluationManifestError(f"workspaces[{index}].userId is undefined.")
        for file_index, seed in enumerate(_objects(workspace.get("files", []), f"workspaces[{index}].files", allow_empty=True)):
            _workspace_path(seed.get("path"), f"workspaces[{index}].files[{file_index}].path")
            _safe_file(root, seed.get("sourceFile"), f"workspaces[{index}].files[{file_index}].sourceFile")

    workflows = _objects(manifest.get("workflows", []), "workflows", allow_empty=True)
    workflow_ids = _unique(workflows, "workflows")
    for index, workflow in enumerate(workflows):
        if workflow.get("ownerUserId") not in user_ids or workflow.get("ownerAgentId") not in agent_ids:
            raise EvaluationManifestError(f"workflows[{index}] has an undefined owner.")
        nodes = _objects(workflow.get("nodes"), f"workflows[{index}].nodes")
        _validate_dag(nodes, f"workflows[{index}].nodes", agent_ids)
        node_ids = {node["id"] for node in nodes}
        _refs(workflow.get("outputNodeIds"), node_ids, f"workflows[{index}].outputNodeIds", allow_empty=False)
        if workflow.get("finalNodeId") is not None and workflow["finalNodeId"] not in node_ids:
            raise EvaluationManifestError(f"workflows[{index}].finalNodeId is undefined.")
        owner = next(agent for agent in agents if agent["id"] == workflow["ownerAgentId"])
        invalid_targets = sorted({node["agentId"] for node in nodes} - set(owner.get("delegationAllowlist", [])))
        if invalid_targets:
            raise EvaluationManifestError(
                f"workflows[{index}] targets agents outside its owner's delegation allowlist: {', '.join(invalid_targets)}."
            )

    jobs = _objects(manifest.get("jobs", []), "jobs", allow_empty=True)
    job_ids = _unique(jobs, "jobs")
    for index, job in enumerate(jobs):
        if job.get("ownerUserId") not in user_ids or job.get("agentId") not in agent_ids:
            raise EvaluationManifestError(f"jobs[{index}] references an undefined user or agent.")
        if job.get("mode") not in {"Message", "DelegationTemplate"}:
            raise EvaluationManifestError(f"jobs[{index}].mode is invalid.")
        if job["mode"] == "DelegationTemplate" and job.get("workflowId") not in workflow_ids:
            raise EvaluationManifestError(f"jobs[{index}].workflowId is undefined.")
        test_cron = _nonempty(job.get("testCron"), f"jobs[{index}].testCron")
        if len(test_cron.split()) != 5:
            raise EvaluationManifestError(f"jobs[{index}].testCron must be a five-field cron expression.")
        _nonempty(job.get("message", "Run the configured workflow."), f"jobs[{index}].message")

    tasks = _objects(manifest.get("tasks", []), "tasks", allow_empty=True)
    task_ids = _unique(tasks, "tasks")
    for index, task in enumerate(tasks):
        if task.get("userId") not in user_ids or task.get("agentId") not in agent_ids:
            raise EvaluationManifestError(f"tasks[{index}] references an undefined user or agent.")
        _nonempty(task.get("title"), f"tasks[{index}].title")
        _safe_file(root, task.get("descriptionFile"), f"tasks[{index}].descriptionFile")

    evaluator = manifest.get("evaluator")
    if not isinstance(evaluator, dict) or evaluator.get("providerId") not in provider_ids:
        raise EvaluationManifestError("evaluator.providerId is undefined.")
    _id(evaluator.get("agentId"), "evaluator.agentId")
    if evaluator["agentId"] in agent_ids:
        raise EvaluationManifestError("evaluator.agentId must not collide with a tested agent.")
    _nonempty(evaluator.get("model"), "evaluator.model")
    evaluator_provider = provider_by_id[evaluator["providerId"]]
    if evaluator["model"] not in {model["name"] for model in evaluator_provider["models"]}:
        raise EvaluationManifestError("evaluator.model is not declared by its provider.")
    _safe_file(root, evaluator.get("rubricFile"), "evaluator.rubricFile")
    if evaluator.get("referenceFile") is not None:
        _safe_file(root, evaluator["referenceFile"], "evaluator.referenceFile")

    defaults = manifest.get("defaults")
    if not isinstance(defaults, dict):
        raise EvaluationManifestError("defaults must be an object.")
    attempts = defaults.get("attempts", 3)
    required = defaults.get("requiredPasses", attempts)
    timeout = defaults.get("timeoutSeconds")
    if not isinstance(attempts, int) or isinstance(attempts, bool) or attempts < 1:
        raise EvaluationManifestError("defaults.attempts must be positive.")
    if not isinstance(required, int) or isinstance(required, bool) or not 1 <= required <= attempts:
        raise EvaluationManifestError("defaults requires 1 <= requiredPasses <= attempts.")
    if not isinstance(timeout, int) or isinstance(timeout, bool) or timeout < 1:
        raise EvaluationManifestError("defaults.timeoutSeconds must be positive.")

    budget = manifest.get("budget")
    if not isinstance(budget, dict) or not isinstance(budget.get("maxDurationSeconds"), int) or budget["maxDurationSeconds"] < 1:
        raise EvaluationManifestError("budget.maxDurationSeconds must be positive.")
    token_budget = budget.get("maxTotalTokens")
    cost_budget = budget.get("maxCostUsd")
    if token_budget is None and cost_budget is None:
        raise EvaluationManifestError("budget requires maxTotalTokens or maxCostUsd.")
    if token_budget is not None and (not isinstance(token_budget, int) or isinstance(token_budget, bool) or token_budget < 1):
        raise EvaluationManifestError("budget.maxTotalTokens must be positive.")
    if cost_budget is not None:
        if not isinstance(cost_budget, (int, float)) or isinstance(cost_budget, bool) or cost_budget <= 0:
            raise EvaluationManifestError("budget.maxCostUsd must be positive.")
        used_models = {(evaluator["providerId"], evaluator["model"])}
        for profile in profiles:
            used_models.update((value["providerId"], value["model"]) for value in profile["agents"].values())
        missing_pricing = []
        for provider_id, model_name in sorted(used_models):
            model = next(item for item in provider_by_id[provider_id]["models"] if item["name"] == model_name)
            if "pricing" not in model:
                missing_pricing.append(f"{provider_id}/{model_name}")
        if missing_pricing:
            raise EvaluationManifestError("Cost budget requires pricing for: " + ", ".join(missing_pricing) + ".")

    scenarios = _objects(manifest.get("scenarios"), "scenarios")
    _unique(scenarios, "scenarios")
    for index, scenario in enumerate(scenarios):
        context = f"scenarios[{index}]"
        kind = scenario.get("kind")
        if kind not in SCENARIO_KINDS:
            raise EvaluationManifestError(f"{context}.kind is invalid.")
        expected_ref = {"skill": skill_ids, "task": task_ids, "workflow": workflow_ids, "job": job_ids}[kind]
        ref_key = {"skill": "skillId", "task": "taskId", "workflow": "workflowId", "job": "jobId"}[kind]
        if scenario.get(ref_key) not in expected_ref:
            raise EvaluationManifestError(f"{context}.{ref_key} is undefined.")
        if kind == "skill":
            if scenario.get("agentId") not in agent_ids:
                raise EvaluationManifestError(f"{context}.agentId is undefined.")
            _safe_file(root, scenario.get("inputFile"), f"{context}.inputFile")
            scenario_user = scenario.get("userId", assignments[0]["userId"])
            if scenario_user not in user_ids or scenario["agentId"] not in assigned.get(scenario_user, set()):
                raise EvaluationManifestError(f"{context} requires its user to be assigned to the selected agent.")
        elif kind == "task":
            task = next(item for item in tasks if item["id"] == scenario["taskId"])
            if task["agentId"] not in assigned.get(task["userId"], set()):
                raise EvaluationManifestError(f"{context} task agent is not assigned to its user.")
        elif kind == "workflow":
            workflow = next(item for item in workflows if item["id"] == scenario["workflowId"])
            if workflow["ownerAgentId"] not in assigned.get(workflow["ownerUserId"], set()):
                raise EvaluationManifestError(f"{context} workflow owner agent is not assigned to its user.")
            if scenario.get("inputFile") is not None:
                _safe_file(root, scenario["inputFile"], f"{context}.inputFile")
            elif "input" in scenario:
                _nonempty(scenario["input"], f"{context}.input")
            else:
                raise EvaluationManifestError(f"{context} requires inputFile or input.")
        elif kind == "job":
            job = next(item for item in jobs if item["id"] == scenario["jobId"])
            if job["agentId"] not in assigned.get(job["ownerUserId"], set()):
                raise EvaluationManifestError(f"{context} job agent is not assigned to its user.")
        workspace_reads = _objects(scenario.get("workspaceReads", []), f"{context}.workspaceReads", allow_empty=True)
        _unique(workspace_reads, f"{context}.workspaceReads")
        for read_index, read in enumerate(workspace_reads):
            if read.get("workspaceId") not in workspace_ids:
                raise EvaluationManifestError(f"{context}.workspaceReads[{read_index}].workspaceId is undefined.")
            _workspace_path(read.get("path"), f"{context}.workspaceReads[{read_index}].path")
        rules = _objects(scenario.get("rules"), f"{context}.rules")
        _unique(rules, f"{context}.rules")
        for rule_index, rule in enumerate(rules):
            rule_context = f"{context}.rules[{rule_index}]"
            if rule.get("source") not in RULE_SOURCES or rule.get("operator") not in RULE_OPERATORS:
                raise EvaluationManifestError(f"{rule_context} has an unsupported source or operator.")
            if "path" in rule and (not isinstance(rule["path"], str) or not rule["path"]):
                raise EvaluationManifestError(f"{rule_context}.path must be a non-empty string.")
            if rule["operator"] != "exists" and "expected" not in rule:
                raise EvaluationManifestError(f"{rule_context}.expected is required.")
        question_answers = _objects(
            scenario.get("questionAnswers", []), f"{context}.questionAnswers", allow_empty=True
        )
        answer_headers: set[str] = set()
        for answer_index, answer in enumerate(question_answers):
            answer_context = f"{context}.questionAnswers[{answer_index}]"
            header = _nonempty(answer.get("header"), f"{answer_context}.header")
            if header in answer_headers:
                raise EvaluationManifestError(f"{context}.questionAnswers contains duplicate header '{header}'.")
            answer_headers.add(header)
            selected = answer.get("selectedLabels", [])
            if not isinstance(selected, list) or not all(isinstance(label, str) and label for label in selected):
                raise EvaluationManifestError(f"{answer_context}.selectedLabels must contain strings.")
            if "customText" in answer and answer["customText"] is not None and not isinstance(answer["customText"], str):
                raise EvaluationManifestError(f"{answer_context}.customText must be a string or null.")
        scenario_attempts = scenario.get("attempts", attempts)
        scenario_required = scenario.get("requiredPasses", required if scenario_attempts == attempts else scenario_attempts)
        if (
            not isinstance(scenario_attempts, int) or isinstance(scenario_attempts, bool)
            or not isinstance(scenario_required, int) or isinstance(scenario_required, bool)
            or not 1 <= scenario_required <= scenario_attempts
        ):
            raise EvaluationManifestError(f"{context} requires 1 <= requiredPasses <= attempts.")
        _refs(scenario.get("profiles", sorted(profile_ids)), profile_ids, f"{context}.profiles", allow_empty=False)

    external = manifest.get("externalServices", {"default": "fixture", "live": []})
    live_services = external.get("live", []) if isinstance(external, dict) else None
    if (
        not isinstance(external, dict)
        or external.get("default") != "fixture"
        or not isinstance(live_services, list)
        or not all(isinstance(item, str) and item.strip() for item in live_services)
        or len(set(live_services)) != len(live_services)
    ):
        raise EvaluationManifestError("externalServices must default to fixture and list explicit live services.")
    declared_live = set(live_services)
    for index, scenario in enumerate(scenarios):
        selected_live = scenario.get("liveExternalServices", [])
        if not isinstance(selected_live, list) or not all(isinstance(item, str) and item for item in selected_live):
            raise EvaluationManifestError(f"scenarios[{index}].liveExternalServices must contain service names.")
        missing = sorted(set(selected_live) - declared_live)
        if missing:
            raise EvaluationManifestError(
                f"scenarios[{index}].liveExternalServices references undeclared services: {', '.join(missing)}."
            )


def load_suite(path: Path) -> EvaluationSuite:
    resolved = path.resolve()
    manifest = _read_json(resolved)
    validate_manifest(manifest, resolved.parent)
    canonical = json.dumps(manifest, sort_keys=True, separators=(",", ":")).encode("utf-8")
    file_hashes: list[str] = []
    for file_path in sorted(resolved.parent.rglob("*")):
        if file_path.is_file() and file_path != resolved:
            file_hashes.append(str(file_path.relative_to(resolved.parent)))
            file_hashes.append(hashlib.sha256(file_path.read_bytes()).hexdigest())
    digest = hashlib.sha256(canonical + "\n".join(file_hashes).encode("utf-8")).hexdigest()
    return EvaluationSuite(resolved, resolved.parent, manifest, digest)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("manifest", type=Path)
    args = parser.parse_args()
    try:
        suite = load_suite(args.manifest)
        print(f"Valid evaluation suite {suite.suite_id} v{suite.version} sha256:{suite.sha256}")
        return 0
    except EvaluationManifestError as error:
        print(f"Evaluation suite invalid: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
