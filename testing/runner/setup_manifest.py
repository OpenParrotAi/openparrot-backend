#!/usr/bin/env python3
"""Validate the versioned reference setup used by release regression runs."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any


VALID_ID = re.compile(r"^[a-z0-9][a-z0-9-]*$")
VALID_ENV = re.compile(r"^[A-Z][A-Z0-9_]*$")
VALID_NODE_ID = re.compile(r"^[a-z0-9][a-z0-9-]{0,63}$")
DELEGATION_TOOLS = {
    "agent_delegate",
    "agent_delegation_plan_append",
    "agent_delegation_status",
    "agent_delegation_plan",
    "agent_delegation_plan_status",
}


class SetupManifestError(RuntimeError):
    pass


@dataclass(frozen=True)
class SetupManifestSummary:
    manifest_id: str
    version: int
    sha256: str
    path: Path

    def as_dict(self) -> dict[str, Any]:
        return {
            "id": self.manifest_id,
            "version": self.version,
            "sha256": self.sha256,
            "path": str(self.path),
        }


def _read_json(path: Path) -> dict[str, Any]:
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        raise SetupManifestError(f"Cannot read {path}: {error}") from error
    if not isinstance(value, dict):
        raise SetupManifestError(f"{path} must contain a JSON object.")
    return value


def _object_list(manifest: dict[str, Any], key: str) -> list[dict[str, Any]]:
    value = manifest.get(key)
    if not isinstance(value, list) or not value:
        raise SetupManifestError(f"{key} must be a non-empty array.")
    if not all(isinstance(item, dict) for item in value):
        raise SetupManifestError(f"{key} must contain only objects.")
    return value


def _string(item: dict[str, Any], key: str, context: str) -> str:
    value = item.get(key)
    if not isinstance(value, str) or not value.strip():
        raise SetupManifestError(f"{context}.{key} must be a non-empty string.")
    return value


def _id(item: dict[str, Any], key: str, context: str) -> str:
    value = _string(item, key, context)
    if not VALID_ID.fullmatch(value):
        raise SetupManifestError(f"{context}.{key} has invalid ID '{value}'.")
    return value


def _unique(items: list[dict[str, Any]], key: str, context: str) -> set[str]:
    values: set[str] = set()
    for index, item in enumerate(items):
        value = _id(item, key, f"{context}[{index}]")
        if value in values:
            raise SetupManifestError(f"Duplicate {context} {key} '{value}'.")
        values.add(value)
    return values


def _string_list(item: dict[str, Any], key: str, context: str) -> list[str]:
    value = item.get(key, [])
    if not isinstance(value, list) or not all(
        isinstance(entry, str) and entry for entry in value
    ):
        raise SetupManifestError(f"{context}.{key} must contain strings.")
    return value


def _require_references(
    values: list[str], available: set[str], context: str
) -> None:
    missing = sorted(set(values) - available)
    if missing:
        raise SetupManifestError(
            f"{context} references undefined IDs: {', '.join(missing)}."
        )


def _validate_dag(nodes: list[dict[str, Any]], context: str) -> set[str]:
    node_ids = _unique(nodes, "id", context)
    dependencies: dict[str, list[str]] = {}
    for index, node in enumerate(nodes):
        node_id = node["id"]
        if not VALID_NODE_ID.fullmatch(node_id):
            raise SetupManifestError(f"{context}[{index}].id is not a valid node ID.")
        depends_on = _string_list(node, "dependsOn", f"{context}[{index}]")
        _require_references(depends_on, node_ids, f"{context}[{index}].dependsOn")
        dependencies[node_id] = depends_on

    visiting: set[str] = set()
    visited: set[str] = set()

    def visit(node_id: str) -> None:
        if node_id in visiting:
            raise SetupManifestError(f"{context} contains a dependency cycle at '{node_id}'.")
        if node_id in visited:
            return
        visiting.add(node_id)
        for dependency in dependencies[node_id]:
            visit(dependency)
        visiting.remove(node_id)
        visited.add(node_id)

    for node_id in node_ids:
        visit(node_id)
    return node_ids


def validate_manifest(manifest: dict[str, Any]) -> None:
    if manifest.get("schemaVersion") != 1:
        raise SetupManifestError("schemaVersion must be 1.")
    manifest_id = manifest.get("id")
    if not isinstance(manifest_id, str) or not VALID_ID.fullmatch(manifest_id):
        raise SetupManifestError("id must be a lowercase, hyphenated ID.")
    version = manifest.get("version")
    if not isinstance(version, int) or isinstance(version, bool) or version < 1:
        raise SetupManifestError("version must be a positive integer.")

    provider = manifest.get("provider")
    if not isinstance(provider, dict):
        raise SetupManifestError("provider must be an object.")
    provider_id = _id(provider, "id", "provider")
    _string(provider, "kind", "provider")
    _string(provider, "model", "provider")
    api_key_env = _string(provider, "apiKeyEnv", "provider")
    if not VALID_ENV.fullmatch(api_key_env):
        raise SetupManifestError("provider.apiKeyEnv must be an environment variable name.")

    users = _object_list(manifest, "users")
    user_ids = _unique(users, "id", "users")
    for index, user in enumerate(users):
        _string(user, "email", f"users[{index}]")
        _string(user, "displayName", f"users[{index}]")
        password_env = _string(user, "passwordEnv", f"users[{index}]")
        if not VALID_ENV.fullmatch(password_env):
            raise SetupManifestError(
                f"users[{index}].passwordEnv must be an environment variable name."
            )

    skills = _object_list(manifest, "skills")
    skill_ids = _unique(skills, "id", "skills")
    for index, skill in enumerate(skills):
        if skill.get("kind") not in {"UserSkill", "AgentSkill"}:
            raise SetupManifestError(
                f"skills[{index}].kind must be UserSkill or AgentSkill."
            )
        _string(skill, "instructions", f"skills[{index}]")

    agents = _object_list(manifest, "agents")
    agent_ids = _unique(agents, "id", "agents")
    agent_by_id = {agent["id"]: agent for agent in agents}
    for index, agent in enumerate(agents):
        context = f"agents[{index}]"
        if agent.get("kind") not in {"UserAgent", "BackofficeAgent"}:
            raise SetupManifestError(f"{context}.kind is invalid.")
        _string(agent, "displayName", context)
        _string(agent, "description", context)
        _string(agent, "instructions", context)
        if agent.get("providerId") != provider_id:
            raise SetupManifestError(f"{context}.providerId must reference '{provider_id}'.")
        if agent.get("model") != provider.get("model"):
            raise SetupManifestError(f"{context}.model must match provider.model.")
        _require_references(_string_list(agent, "skills", context), skill_ids, f"{context}.skills")
        _require_references(
            _string_list(agent, "delegationAllowlist", context),
            agent_ids - {agent["id"]},
            f"{context}.delegationAllowlist",
        )
        tools = set(_string_list(agent, "toolAllowlist", context))
        if agent.get("delegationAllowlist") and not DELEGATION_TOOLS <= tools:
            missing = sorted(DELEGATION_TOOLS - tools)
            raise SetupManifestError(
                f"{context}.toolAllowlist lacks delegation tools: {', '.join(missing)}."
            )

    assignments = _object_list(manifest, "assignments")
    for index, assignment in enumerate(assignments):
        context = f"assignments[{index}]"
        user_id = _id(assignment, "userId", context)
        _require_references([user_id], user_ids, f"{context}.userId")
        assigned = _string_list(assignment, "agentIds", context)
        if not assigned:
            raise SetupManifestError(f"{context}.agentIds must not be empty.")
        _require_references(assigned, agent_ids, f"{context}.agentIds")

    for section in ("memory", "workspaces"):
        entries = _object_list(manifest, section)
        _unique(entries, "id", section)
        for index, entry in enumerate(entries):
            context = f"{section}[{index}]"
            user_id = _id(entry, "userId", context)
            _require_references([user_id], user_ids, f"{context}.userId")
            if section == "memory":
                agent_id = _id(entry, "agentId", context)
                _require_references([agent_id], agent_ids, f"{context}.agentId")
                _string(entry, "content", context)
            else:
                _string(entry, "name", context)

    workflows = _object_list(manifest, "workflows")
    workflow_ids = _unique(workflows, "id", "workflows")
    workflow_by_id = {workflow["id"]: workflow for workflow in workflows}
    for workflow_index, workflow in enumerate(workflows):
        context = f"workflows[{workflow_index}]"
        owner_user = _id(workflow, "ownerUserId", context)
        owner_agent = _id(workflow, "ownerAgentId", context)
        _require_references([owner_user], user_ids, f"{context}.ownerUserId")
        _require_references([owner_agent], agent_ids, f"{context}.ownerAgentId")
        if agent_by_id[owner_agent].get("kind") != "UserAgent":
            raise SetupManifestError(f"{context}.ownerAgentId must reference a UserAgent.")
        nodes = workflow.get("nodes")
        if not isinstance(nodes, list) or not nodes or not all(isinstance(node, dict) for node in nodes):
            raise SetupManifestError(f"{context}.nodes must be a non-empty object array.")
        node_ids = _validate_dag(nodes, f"{context}.nodes")
        delegated_agents = set(agent_by_id[owner_agent].get("delegationAllowlist", []))
        for node_index, node in enumerate(nodes):
            target = _id(node, "agentId", f"{context}.nodes[{node_index}]")
            _require_references([target], delegated_agents, f"{context}.nodes[{node_index}].agentId")
            _string(node, "prompt", f"{context}.nodes[{node_index}]")
        outputs = _string_list(workflow, "outputNodeIds", context)
        if not outputs:
            raise SetupManifestError(f"{context}.outputNodeIds must not be empty.")
        _require_references(outputs, node_ids, f"{context}.outputNodeIds")

    jobs = _object_list(manifest, "jobs")
    _unique(jobs, "id", "jobs")
    modes = {"Message", "DelegationTemplate"}
    for index, job in enumerate(jobs):
        context = f"jobs[{index}]"
        agent_id = _id(job, "agentId", context)
        owner_user = _id(job, "ownerUserId", context)
        _require_references([agent_id], agent_ids, f"{context}.agentId")
        _require_references([owner_user], user_ids, f"{context}.ownerUserId")
        _string(job, "cron", context)
        mode = job.get("mode")
        if mode not in modes:
            raise SetupManifestError(f"{context}.mode must be one of {sorted(modes)}.")
        if mode == "Message":
            _string(job, "message", context)
        else:
            workflow_id = _id(job, "workflowId", context)
            _require_references([workflow_id], workflow_ids, f"{context}.workflowId")
            workflow = workflow_by_id[workflow_id]
            if workflow["ownerAgentId"] != agent_id or workflow["ownerUserId"] != owner_user:
                raise SetupManifestError(
                    f"{context} owner and agent must match workflow '{workflow_id}'."
                )

    fixtures = manifest.get("fixtures")
    if not isinstance(fixtures, dict):
        raise SetupManifestError("fixtures must be an object.")
    for fixture in ("email", "telegram", "search"):
        if fixtures.get(fixture) is not True:
            raise SetupManifestError(f"fixtures.{fixture} must be true for the reference setup.")

    oracle = manifest.get("semanticOracle")
    if not isinstance(oracle, dict):
        raise SetupManifestError("semanticOracle must be an object.")
    samples = oracle.get("samples")
    required = oracle.get("requiredPasses")
    if (
        not isinstance(samples, int)
        or isinstance(samples, bool)
        or not isinstance(required, int)
        or isinstance(required, bool)
        or samples < 1
        or required < 1
        or required > samples
    ):
        raise SetupManifestError("semanticOracle requires 1 <= requiredPasses <= samples.")
    if oracle.get("providerId") != provider_id or oracle.get("model") != provider.get("model"):
        raise SetupManifestError("semanticOracle must use the manifest provider and model.")


def load_manifest(path: Path) -> tuple[dict[str, Any], SetupManifestSummary]:
    resolved = path.resolve()
    manifest = _read_json(resolved)
    validate_manifest(manifest)
    canonical = json.dumps(manifest, sort_keys=True, separators=(",", ":")).encode()
    summary = SetupManifestSummary(
        manifest_id=manifest["id"],
        version=manifest["version"],
        sha256=hashlib.sha256(canonical).hexdigest(),
        path=resolved,
    )
    return manifest, summary


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--json-out", type=Path)
    args = parser.parse_args()
    try:
        _, summary = load_manifest(args.manifest)
        payload = summary.as_dict()
        if args.json_out:
            args.json_out.parent.mkdir(parents=True, exist_ok=True)
            args.json_out.write_text(
                json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8"
            )
        print(
            f"Valid setup manifest {summary.manifest_id} v{summary.version} "
            f"sha256:{summary.sha256}"
        )
        return 0
    except SetupManifestError as error:
        print(f"Setup manifest invalid: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
