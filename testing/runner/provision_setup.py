#!/usr/bin/env python3
"""Provision and verify a release setup through the public Connect API."""

from __future__ import annotations

import argparse
import json
import os
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Mapping, Protocol

from setup_manifest import SetupManifestError, load_manifest


class ProvisioningError(RuntimeError):
    pass


class JsonClient(Protocol):
    def request(
        self,
        method: str,
        path: str,
        body: dict[str, Any] | None = None,
        expected: tuple[int, ...] = (200,),
    ) -> Any: ...


class ApiClient:
    def __init__(self, base_url: str, timeout: float = 30.0, ca_file: Path | None = None) -> None:
        self.base_url = base_url.rstrip("/")
        self.timeout = timeout
        self.access_token: str | None = None
        self.ssl_context = ssl.create_default_context(cafile=str(ca_file)) if ca_file else None

    def request(
        self,
        method: str,
        path: str,
        body: dict[str, Any] | None = None,
        expected: tuple[int, ...] = (200,),
    ) -> Any:
        data = None if body is None else json.dumps(body).encode("utf-8")
        headers = {"Accept": "application/json"}
        if data is not None:
            headers["Content-Type"] = "application/json"
        if self.access_token:
            headers["Authorization"] = f"Bearer {self.access_token}"
        request = urllib.request.Request(
            self.base_url + path, data=data, headers=headers, method=method
        )
        try:
            with urllib.request.urlopen(request, timeout=self.timeout, context=self.ssl_context) as response:
                status = response.status
                payload = response.read()
        except urllib.error.HTTPError as error:
            detail = error.read().decode("utf-8", errors="replace")[:2000]
            raise ProvisioningError(
                f"{method} {path} returned HTTP {error.code}: {detail}"
            ) from error
        except urllib.error.URLError as error:
            raise ProvisioningError(f"{method} {path} failed: {error.reason}") from error
        if status not in expected:
            raise ProvisioningError(
                f"{method} {path} returned HTTP {status}; expected {expected}."
            )
        if not payload:
            return None
        try:
            return json.loads(payload)
        except json.JSONDecodeError as error:
            raise ProvisioningError(f"{method} {path} returned invalid JSON.") from error


@dataclass(frozen=True)
class ProvisioningResult:
    aliases: dict[str, str]
    checks: list[dict[str, str]]


def _env(environ: Mapping[str, str], name: str) -> str:
    value = environ.get(name)
    if not value:
        raise ProvisioningError(f"Required environment variable {name} is missing.")
    return value


def _quote(value: str) -> str:
    return urllib.parse.quote(value, safe="")


def _require_field(value: Any, key: str, context: str) -> Any:
    if not isinstance(value, dict) or key not in value:
        raise ProvisioningError(f"{context} response lacks '{key}'.")
    return value[key]


def _redact(value: Any) -> Any:
    if isinstance(value, dict):
        return {
            key: "[REDACTED]"
            if any(marker in key.lower() for marker in ("password", "apikey", "token", "secret"))
            else _redact(item)
            for key, item in value.items()
        }
    if isinstance(value, list):
        return [_redact(item) for item in value]
    return value


class SetupProvisioner:
    def __init__(
        self,
        client: JsonClient,
        manifest: dict[str, Any],
        environ: Mapping[str, str],
    ) -> None:
        self.client = client
        self.manifest = manifest
        self.environ = environ
        self.aliases: dict[str, str] = {}
        self.checks: list[dict[str, str]] = []

    def _record(self, resource: str, resource_id: str) -> None:
        self.checks.append({"resource": resource, "id": resource_id, "status": "verified"})

    def login(self, admin_email_env: str, admin_password_env: str) -> None:
        response = self.client.request(
            "POST",
            "/api/auth/login",
            {
                "email": _env(self.environ, admin_email_env),
                "password": _env(self.environ, admin_password_env),
                "deviceName": "openparrot-release-regression",
            },
        )
        token = _require_field(response, "accessToken", "login")
        if not isinstance(token, str) or not token:
            raise ProvisioningError("login accessToken is invalid.")
        if not hasattr(self.client, "access_token"):
            raise ProvisioningError("JSON client cannot retain an access token.")
        setattr(self.client, "access_token", token)

    def provision(self) -> ProvisioningResult:
        provider = self.manifest["provider"]
        provider_kind = provider["kind"]
        self.client.request(
            "PUT",
            f"/api/admin/settings/providers/{_quote(provider_kind)}",
            {
                "apiKey": _env(self.environ, provider["apiKeyEnv"]),
                "enabledModels": [provider["model"]],
            },
        )
        provider_readback = self.client.request(
            "GET", f"/api/admin/settings/providers/{_quote(provider_kind)}"
        )
        if provider["model"] not in _require_field(
            provider_readback, "enabledModels", "provider readback"
        ):
            raise ProvisioningError("Provider readback does not contain the configured model.")
        self._record("provider", provider["id"])

        for user in self.manifest["users"]:
            response = self.client.request(
                "POST",
                "/api/admin/users",
                {
                    "email": user["email"],
                    "displayName": user["displayName"],
                    "password": _env(self.environ, user["passwordEnv"]),
                    "role": user.get("role", "User"),
                },
                expected=(201,),
            )
            actual_id = _require_field(response, "userId", f"user {user['id']}")
            if not isinstance(actual_id, str) or not actual_id:
                raise ProvisioningError(f"user {user['id']} returned an invalid userId.")
            self.aliases[user["id"]] = actual_id
            self._record("user", user["id"])

        for skill in self.manifest["skills"]:
            self.client.request(
                "POST",
                "/api/skills",
                {
                    "name": skill["id"],
                    "description": f"Release regression {skill['kind']}",
                    "markdown": skill["instructions"],
                    "availability": "Global",
                    "editability": "Global",
                    "agentAllowance": "AllowanceRequired",
                    "skillType": skill["kind"],
                },
                expected=(201,),
            )
            self.client.request("GET", f"/api/skills/{_quote(skill['id'])}")
            self._record("skill", skill["id"])

        provider_kind = self.manifest["provider"]["kind"]
        for agent in self.manifest["agents"]:
            self.client.request(
                "PUT",
                f"/api/agents/{_quote(agent['id'])}?createOnly=true",
                {
                    "displayName": agent["displayName"],
                    "description": agent["description"],
                    "provider": provider_kind,
                    "model": agent["model"],
                    "toolAllowlist": agent["toolAllowlist"],
                    "maxToolIterations": 8,
                    "allowedToolRiskLevels": ["low", "medium", "high", "critical"],
                    "skillAllowlist": agent["skills"],
                    "delegationAllowlist": agent["delegationAllowlist"],
                    "kind": agent["kind"],
                    "ownerUserId": None,
                    "ownerUserIdSpecified": True,
                },
            )
            self.client.request(
                "PUT",
                f"/api/agents/{_quote(agent['id'])}/markdown",
                {"markdown": agent["instructions"]},
            )
            runtime = self.client.request(
                "GET", f"/api/admin/settings/agents/{_quote(agent['id'])}/runtime"
            )
            runtime_agent = _require_field(runtime, "agent", f"agent {agent['id']} runtime")
            if _require_field(
                runtime_agent, "model", f"agent {agent['id']} runtime.agent"
            ) != agent["model"]:
                raise ProvisioningError(f"agent {agent['id']} runtime model differs from setup.")
            self._record("agent", agent["id"])

        for assignment in self.manifest["assignments"]:
            actual_user = self.aliases[assignment["userId"]]
            path = f"/api/admin/users/{_quote(actual_user)}/agents"
            self.client.request("PUT", path, {"agentIds": assignment["agentIds"]})
            readback = self.client.request("GET", path)
            if set(_require_field(readback, "agentIds", "assignment readback")) != set(
                assignment["agentIds"]
            ):
                raise ProvisioningError(f"assignment for {assignment['userId']} differs from setup.")
            self._record("assignment", assignment["userId"])

        for memory in self.manifest["memory"]:
            actual_user = self.aliases[memory["userId"]]
            path = (
                f"/api/agents/{_quote(memory['agentId'])}/memory"
                f"?userId={_quote(actual_user)}"
            )
            self.client.request("PUT", path, {"content": memory["content"], "mode": "replace"})
            readback = self.client.request("GET", path)
            if _require_field(readback, "memory", "memory readback") != memory["content"]:
                raise ProvisioningError(f"memory {memory['id']} differs from setup.")
            self._record("memory", memory["id"])

        for workspace in self.manifest["workspaces"]:
            actual_user = self.aliases[workspace["userId"]]
            response = self.client.request(
                "POST",
                f"/api/users/{_quote(actual_user)}/vaults",
                {"name": workspace["name"], "enabled": True, "accessMode": "readWrite"},
            )
            actual_id = _require_field(response, "workspaceId", f"workspace {workspace['id']}")
            self.aliases[workspace["id"]] = actual_id
            self.client.request("GET", f"/api/users/{_quote(actual_user)}/vaults")
            self._record("workspace", workspace["id"])

        for workflow in self.manifest["workflows"]:
            actual_user = self.aliases[workflow["ownerUserId"]]
            path = f"/api/workflows/{_quote(workflow['id'])}"
            self.client.request(
                "PUT",
                path,
                {
                    "ownerUserId": actual_user,
                    "ownerAgentId": workflow["ownerAgentId"],
                    "name": workflow["id"],
                    "description": "Canonical release regression workflow",
                    "finalNodeId": workflow["outputNodeIds"][0],
                    "nodes": [
                        {
                            "nodeId": node["id"],
                            "targetAgentId": node["agentId"],
                            "task": node["prompt"],
                            "dependsOn": node["dependsOn"],
                        }
                        for node in workflow["nodes"]
                    ],
                    "layout": [],
                    "availability": "User",
                    "editability": "User",
                    "outputNodeIds": workflow["outputNodeIds"],
                },
            )
            self.client.request("GET", path)
            self._record("workflow", workflow["id"])

        for job in self.manifest["jobs"]:
            actual_user = self.aliases[job["ownerUserId"]]
            path = f"/api/agents/{_quote(job['agentId'])}/jobs/{_quote(job['id'])}"
            body = {
                "jobId": job["id"],
                "name": job["id"],
                "description": "Canonical release regression scheduled job",
                "schedule": job["cron"],
                "message": job.get("message", "Run the canonical release workflow."),
                "enabled": True,
                "timeZone": "UTC",
                "creatorUserId": actual_user,
                "executionMode": job["mode"],
                "delegationTemplateId": job.get("workflowId"),
            }
            self.client.request("PUT", path, body)
            self.client.request("GET", path)
            self._record("job", job["id"])

        orchestrator = next(
            agent for agent in self.manifest["agents"] if agent["kind"] == "UserAgent"
        )
        self.client.request(
            "GET", f"/api/invocations/catalog?agentId={_quote(orchestrator['id'])}"
        )
        self._record("invocation-catalog", orchestrator["id"])
        return ProvisioningResult(dict(self.aliases), list(self.checks))


def write_evidence(
    destination: Path,
    setup_summary: dict[str, Any],
    result: ProvisioningResult,
) -> None:
    payload = {
        "setupManifest": setup_summary,
        "aliases": result.aliases,
        "checks": result.checks,
    }
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text(
        json.dumps(_redact(payload), indent=2, sort_keys=True) + "\n", encoding="utf-8"
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--base-url", required=True)
    parser.add_argument("--evidence-out", type=Path, required=True)
    parser.add_argument(
        "--admin-email-env", default="OPENPARROT_E2E_ADMIN_EMAIL"
    )
    parser.add_argument(
        "--admin-password-env", default="OPENPARROT_E2E_ADMIN_PASSWORD"
    )
    args = parser.parse_args()
    try:
        manifest, summary = load_manifest(args.manifest)
        client = ApiClient(args.base_url)
        provisioner = SetupProvisioner(client, manifest, os.environ)
        provisioner.login(args.admin_email_env, args.admin_password_env)
        result = provisioner.provision()
        write_evidence(args.evidence_out, summary.as_dict(), result)
        print(
            f"Provisioned {summary.manifest_id} v{summary.version}; "
            f"verified {len(result.checks)} resources."
        )
        return 0
    except (ProvisioningError, SetupManifestError) as error:
        print(f"Setup provisioning failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
