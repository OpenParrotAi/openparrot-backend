from __future__ import annotations

import copy
from datetime import UTC, datetime
import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]


def load_module(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


SETUP = load_module("setup_manifest", ROOT / "testing/runner/setup_manifest.py")
CANDIDATE = load_module("candidate_lock", ROOT / "testing/runner/candidate_lock.py")
PROVISION = load_module("provision_setup", ROOT / "testing/runner/provision_setup.py")


class SetupManifestTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.path = ROOT / "testing/setups/release-reference-v1/setup.json"
        cls.manifest = json.loads(cls.path.read_text(encoding="utf-8"))

    def test_committed_reference_setup_is_valid_and_stably_hashed(self) -> None:
        _, first = SETUP.load_manifest(self.path)
        _, second = SETUP.load_manifest(self.path)
        self.assertEqual("release-reference", first.manifest_id)
        self.assertEqual(1, first.version)
        self.assertRegex(first.sha256, r"^[0-9a-f]{64}$")
        self.assertEqual(first.sha256, second.sha256)

    def test_workflow_cycle_is_rejected(self) -> None:
        manifest = copy.deepcopy(self.manifest)
        manifest["workflows"][0]["nodes"][0]["dependsOn"] = ["verify"]
        with self.assertRaisesRegex(SETUP.SetupManifestError, "dependency cycle"):
            SETUP.validate_manifest(manifest)

    def test_workflow_target_must_be_delegated_by_owner(self) -> None:
        manifest = copy.deepcopy(self.manifest)
        manifest["agents"][2]["delegationAllowlist"] = ["release-researcher"]
        with self.assertRaisesRegex(SETUP.SetupManifestError, "undefined IDs: release-reviewer"):
            SETUP.validate_manifest(manifest)

    def test_orchestrator_requires_complete_delegation_tool_set(self) -> None:
        manifest = copy.deepcopy(self.manifest)
        manifest["agents"][2]["toolAllowlist"].remove("agent_delegation_plan")
        with self.assertRaisesRegex(SETUP.SetupManifestError, "agent_delegation_plan"):
            SETUP.validate_manifest(manifest)

    def test_semantic_quorum_must_be_achievable(self) -> None:
        manifest = copy.deepcopy(self.manifest)
        manifest["semanticOracle"]["requiredPasses"] = 4
        with self.assertRaisesRegex(SETUP.SetupManifestError, "requiredPasses"):
            SETUP.validate_manifest(manifest)


class CandidateLockTests(unittest.TestCase):
    @staticmethod
    def valid_lock() -> dict[str, object]:
        return {
            "schemaVersion": 1,
            "sourceRevision": "a" * 40,
            "createdAt": datetime.now(UTC).isoformat(),
            "images": {
                name: {
                    "reference": f"registry.example.test/openparrot/{name}@sha256:{'b' * 64}",
                    "platforms": ["linux/amd64", "linux/arm64"],
                }
                for name in CANDIDATE.REQUIRED_IMAGES
            },
        }

    def test_complete_digest_locked_candidate_is_valid(self) -> None:
        CANDIDATE.validate_lock(self.valid_lock())

    def test_tag_only_reference_is_rejected(self) -> None:
        value = self.valid_lock()
        value["images"]["connect"]["reference"] = "registry.example.test/openparrot/connect:latest"
        with self.assertRaisesRegex(CANDIDATE.CandidateLockError, "immutable"):
            CANDIDATE.validate_lock(value)

    def test_missing_image_is_rejected(self) -> None:
        value = self.valid_lock()
        del value["images"]["egress"]
        with self.assertRaisesRegex(CANDIDATE.CandidateLockError, "missing: egress"):
            CANDIDATE.validate_lock(value)

    def test_timestamp_must_be_timezone_aware(self) -> None:
        value = self.valid_lock()
        value["createdAt"] = "2026-09-10T12:00:00"
        with self.assertRaisesRegex(CANDIDATE.CandidateLockError, "UTC"):
            CANDIDATE.validate_lock(value)

    def test_timestamp_must_be_utc(self) -> None:
        value = self.valid_lock()
        value["createdAt"] = "2026-09-10T14:00:00+02:00"
        with self.assertRaisesRegex(CANDIDATE.CandidateLockError, "UTC"):
            CANDIDATE.validate_lock(value)

    def test_image_contract_matches_production_image_spec(self) -> None:
        import subprocess

        result = subprocess.run(
            [
                "/bin/bash",
                "-c",
                "source docker/image-specs.sh; openparrot_image_names",
            ],
            cwd=ROOT,
            check=True,
            capture_output=True,
            text=True,
        )
        self.assertEqual(CANDIDATE.REQUIRED_IMAGES, frozenset(result.stdout.splitlines()))

    def test_load_lock_produces_stable_hash(self) -> None:
        value = self.valid_lock()
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "candidate-images.json"
            path.write_text(json.dumps(value), encoding="utf-8")
            _, first = CANDIDATE.load_lock(path)
            _, second = CANDIDATE.load_lock(path)
        self.assertEqual(first.sha256, second.sha256)
        self.assertEqual(len(CANDIDATE.REQUIRED_IMAGES), first.images)

    def test_create_lock_from_builder_digest_lines(self) -> None:
        value = self.valid_lock()
        lines = "\n".join(
            f"{name}={image['reference']}" for name, image in value["images"].items()
        )
        with tempfile.TemporaryDirectory() as directory:
            digests = Path(directory) / "digests.txt"
            destination = Path(directory) / "candidate-images.json"
            digests.write_text(lines, encoding="utf-8")
            CANDIDATE.create_lock(digests, "c" * 40, destination)
            created, summary = CANDIDATE.load_lock(destination)
        self.assertEqual("c" * 40, summary.source_revision)
        self.assertEqual(set(value["images"]), set(created["images"]))
        self.assertTrue(created["createdAt"].endswith("Z"))


class FakeClient:
    def __init__(self, manifest: dict[str, object]) -> None:
        self.manifest = manifest
        self.access_token = None
        self.calls: list[tuple[str, str, object]] = []

    def request(self, method, path, body=None, expected=(200,)):
        self.calls.append((method, path, body))
        if path == "/api/auth/login":
            return {"accessToken": "do-not-write-this-token"}
        if path.startswith("/api/admin/settings/providers/") and method == "GET":
            return {"enabledModels": [self.manifest["provider"]["model"]]}
        if path == "/api/admin/users" and method == "POST":
            return {"userId": "actual-release-user"}
        if path.startswith("/api/admin/settings/agents/"):
            agent_id = path.split("/")[-2]
            agent = next(item for item in self.manifest["agents"] if item["id"] == agent_id)
            return {"agent": {"model": agent["model"]}}
        if path.endswith("/agents") and method == "GET":
            return {"agentIds": self.manifest["assignments"][0]["agentIds"]}
        if "/memory?" in path and method == "GET":
            return {"memory": self.manifest["memory"][0]["content"]}
        if path.endswith("/vaults") and method == "POST":
            return {"workspaceId": "actual-release-vault"}
        return {}


class ProvisioningTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.path = ROOT / "testing/setups/release-reference-v1/setup.json"
        cls.manifest = json.loads(cls.path.read_text(encoding="utf-8"))

    def test_setup_is_applied_in_dependency_order_and_read_back(self) -> None:
        client = FakeClient(self.manifest)
        environment = {
            "OPENPARROT_E2E_ADMIN_EMAIL": "admin@example.test",
            "OPENPARROT_E2E_ADMIN_PASSWORD": "admin-secret",
            "OPENPARROT_E2E_OPENROUTER_API_KEY": "provider-secret",
            "OPENPARROT_E2E_USER_PASSWORD": "user-secret",
        }
        provisioner = PROVISION.SetupProvisioner(client, self.manifest, environment)
        provisioner.login(
            "OPENPARROT_E2E_ADMIN_EMAIL", "OPENPARROT_E2E_ADMIN_PASSWORD"
        )
        result = provisioner.provision()

        self.assertEqual("do-not-write-this-token", client.access_token)
        self.assertEqual("actual-release-user", result.aliases["release-user"])
        self.assertEqual("actual-release-vault", result.aliases["release-vault"])
        self.assertEqual(14, len(result.checks))
        paths = [path for _, path, _ in client.calls]
        self.assertLess(
            paths.index("/api/admin/settings/providers/OpenRouter"),
            paths.index("/api/admin/users"),
        )
        self.assertLess(
            paths.index("/api/skills/release-brief"),
            paths.index("/api/agents/release-researcher?createOnly=true"),
        )
        self.assertLess(
            paths.index("/api/admin/users/actual-release-user/agents"),
            paths.index(
                "/api/agents/release-orchestrator/memory?userId=actual-release-user"
            ),
        )

    def test_missing_secret_fails_before_provider_write(self) -> None:
        client = FakeClient(self.manifest)
        provisioner = PROVISION.SetupProvisioner(client, self.manifest, {})
        with self.assertRaisesRegex(PROVISION.ProvisioningError, "ADMIN_EMAIL"):
            provisioner.login(
                "OPENPARROT_E2E_ADMIN_EMAIL", "OPENPARROT_E2E_ADMIN_PASSWORD"
            )
        self.assertEqual([], client.calls)

    def test_evidence_redacts_secret_shaped_fields(self) -> None:
        value = {
            "apiKey": "provider-secret",
            "nested": {"accessToken": "token", "safe": "visible"},
        }
        self.assertEqual("[REDACTED]", PROVISION._redact(value)["apiKey"])
        self.assertEqual("[REDACTED]", PROVISION._redact(value)["nested"]["accessToken"])
        self.assertEqual("visible", PROVISION._redact(value)["nested"]["safe"])


if __name__ == "__main__":
    unittest.main()
