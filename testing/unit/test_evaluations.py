from __future__ import annotations

import copy
from datetime import UTC, datetime
import importlib.util
import json
import sys
import tempfile
import time
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path
from types import SimpleNamespace
from unittest import mock


ROOT = Path(__file__).resolve().parents[2]
RUNNER = ROOT / "testing/runner"


def load_module(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


if str(RUNNER) not in sys.path:
    sys.path.insert(0, str(RUNNER))

CANDIDATE = load_module("candidate_lock", RUNNER / "candidate_lock.py")
MANIFEST = load_module("evaluation_manifest", RUNNER / "evaluation_manifest.py")
REPORT = load_module("evaluation_report", RUNNER / "evaluation_report.py")
PROVISION = load_module("evaluation_provision", RUNNER / "evaluation_provision.py")
DEPLOYMENT = load_module("evaluation_deployment", RUNNER / "evaluation_deployment.py")
EVALUATION = load_module("evaluation", RUNNER / "evaluation.py")


class EvaluationManifestTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.path = ROOT / "testing/evaluations/reference/suite.json"
        cls.manifest = json.loads(cls.path.read_text(encoding="utf-8"))

    def test_committed_suite_is_valid_and_stably_hashed(self) -> None:
        first = MANIFEST.load_suite(self.path)
        second = MANIFEST.load_suite(self.path)
        self.assertEqual("reference", first.suite_id)
        self.assertRegex(first.sha256, r"^[0-9a-f]{64}$")
        self.assertEqual(first.sha256, second.sha256)

    def test_workspace_path_traversal_is_rejected(self) -> None:
        value = copy.deepcopy(self.manifest)
        value["workspaces"][0]["files"][0]["path"] = "../outside.md"
        with self.assertRaisesRegex(MANIFEST.EvaluationManifestError, "normalized relative"):
            MANIFEST.validate_manifest(value, self.path.parent)

    def test_profile_must_configure_every_agent(self) -> None:
        value = copy.deepcopy(self.manifest)
        del value["profiles"][0]["agents"]["eval-reviewer"]
        with self.assertRaisesRegex(MANIFEST.EvaluationManifestError, "every defined agent"):
            MANIFEST.validate_manifest(value, self.path.parent)

    def test_duplicate_provider_kind_is_rejected(self) -> None:
        value = copy.deepcopy(self.manifest)
        duplicate = copy.deepcopy(value["providers"][0])
        duplicate["id"] = "second-provider"
        value["providers"].append(duplicate)
        with self.assertRaisesRegex(MANIFEST.EvaluationManifestError, "configured only once"):
            MANIFEST.validate_manifest(value, self.path.parent)

    def test_cost_budget_requires_every_model_price(self) -> None:
        value = copy.deepcopy(self.manifest)
        value["budget"]["maxCostUsd"] = 2.0
        with self.assertRaisesRegex(MANIFEST.EvaluationManifestError, "requires pricing"):
            MANIFEST.validate_manifest(value, self.path.parent)

    def test_undeclared_live_service_is_rejected(self) -> None:
        value = copy.deepcopy(self.manifest)
        value["scenarios"][0]["liveExternalServices"] = ["search"]
        with self.assertRaisesRegex(MANIFEST.EvaluationManifestError, "undeclared services"):
            MANIFEST.validate_manifest(value, self.path.parent)


class EvaluationReportTests(unittest.TestCase):
    def test_hard_rules_cover_structures_and_text(self) -> None:
        sources = {"output": "Parrot Labs: 42", "steps": [{"type": "tool"}]}
        self.assertTrue(REPORT.evaluate_rule({
            "source": "output", "operator": "regex", "expected": r"42$"
        }, sources)["passed"])
        self.assertTrue(REPORT.evaluate_rule({
            "source": "steps", "operator": "countAtLeast", "expected": 1
        }, sources)["passed"])
        self.assertFalse(REPORT.evaluate_rule({
            "source": "output", "operator": "contains", "expected": "unsupported"
        }, sources)["passed"])

    def test_evaluator_response_is_strict_but_accepts_a_json_fence(self) -> None:
        parsed = REPORT.parse_evaluator_response(
            '```json\n{"passed":true,"reason":"grounded","evidence":["42"]}\n```'
        )
        self.assertTrue(parsed["passed"])
        with self.assertRaisesRegex(REPORT.EvaluationReportError, "boolean 'passed'"):
            REPORT.parse_evaluator_response('{"passed":"yes","reason":"bad","evidence":[]}')

    def test_budget_is_an_observed_abort_threshold(self) -> None:
        budget = REPORT.BudgetTracker(10, 1.0)
        budget.add(4, 6, 0.25)
        self.assertTrue(budget.exhausted())
        self.assertIn("in-flight", budget.as_dict()["policy"])

    def test_three_of_three_aggregation_preserves_failure_categories(self) -> None:
        report = {"attempts": [
            {"scenarioId": "one", "profileId": "p", "plannedAttempts": 3, "requiredPasses": 3, "classification": "passed"},
            {"scenarioId": "one", "profileId": "p", "plannedAttempts": 3, "requiredPasses": 3, "classification": "functional_failure"},
            {"scenarioId": "one", "profileId": "p", "plannedAttempts": 3, "requiredPasses": 3, "classification": "evaluation_error"},
        ]}
        REPORT.aggregate_report(report)
        self.assertEqual("failed", report["summaries"][0]["classification"])
        self.assertEqual(1, report["classificationCounts"]["evaluation_error"])
        self.assertIn("not a statistical", report["summaries"][0]["observation"])

    def test_comparison_is_limited_when_evaluator_or_suite_changes(self) -> None:
        baseline = {
            "runId": "old", "suite": {"id": "s", "version": 1, "sha256": "a"},
            "evaluator": {"providerId": "p", "model": "judge", "rubricHash": "r", "referenceHash": "f"},
            "summaries": [{"scenarioId": "one", "profileId": "p", "classification": "passed"}],
        }
        result = copy.deepcopy(baseline)
        result["runId"] = "new"
        result["suite"]["sha256"] = "b"
        result["summaries"][0]["classification"] = "failed"
        comparison = REPORT.compare_reports(baseline, result)
        self.assertEqual("limited", comparison["comparison"])
        self.assertEqual(1, comparison["regressions"])

    def test_junit_contains_each_attempt_output_runtime_and_usage(self) -> None:
        report = {"runId": "run", "attempts": [{
            "scenarioId": "one", "profileId": "p", "attempt": 1,
            "classification": "functional_failure", "durationSeconds": 1.25,
            "usage": {"totalTokens": 12, "estimatedCostUsd": 0.02},
            "output": "candidate output", "hardRules": [{"passed": False}],
        }]}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "junit.xml"
            REPORT.write_junit(path, report)
            root = ET.parse(path).getroot()
        self.assertEqual("1", root.attrib["tests"])
        case = root.find("testcase")
        self.assertEqual("1.25", case.attrib["time"])
        self.assertEqual("candidate output", case.findtext("system-out"))
        properties = {item.attrib["name"]: item.attrib["value"] for item in case.findall("properties/property")}
        self.assertEqual("12", properties["totalTokens"])


class EvaluationFakeClient:
    def __init__(self, manifest: dict[str, object]) -> None:
        self.manifest = manifest
        self.access_token = None
        self.calls: list[tuple[str, str, object]] = []
        self.agent_bodies: dict[str, dict[str, object]] = {}
        self.agent_markdown: dict[str, str] = {}

    def request(self, method, path, body=None, expected=(200,)):
        self.calls.append((method, path, body))
        if path == "/api/auth/login":
            return {"accessToken": "test-token"}
        if method == "PUT" and path.startswith("/api/agents/") and "?createOnly=true" in path:
            self.agent_bodies[path.split("/")[3].split("?")[0]] = body
            return {}
        if method == "PUT" and path.startswith("/api/agents/") and path.endswith("/markdown"):
            self.agent_markdown[path.split("/")[3]] = body["markdown"]
            return {}
        if path.startswith("/api/admin/settings/providers/") and method == "GET":
            return {"enabledModels": [model["name"] for model in self.manifest["providers"][0]["models"]]}
        if path == "/api/admin/users" and method == "POST":
            return {"userId": "actual-user"}
        if path.startswith("/api/admin/settings/agents/") and path.endswith("/runtime"):
            agent_id = path.split("/")[-2]
            configured = self.agent_bodies[agent_id]
            return {
                "agent": configured,
                "markdownDocument": {"contentText": self.agent_markdown[agent_id]},
            }
        if path.endswith("/agents") and method == "GET":
            return {"agentIds": self.manifest["assignments"][0]["agentIds"] + [self.manifest["evaluator"]["agentId"]]}
        if "/memory?" in path and method == "GET":
            memory_path = ROOT / "testing/evaluations/reference/inputs/memory.md"
            return {"memory": memory_path.read_text(encoding="utf-8")}
        if path.endswith("/vaults") and method == "POST":
            return {"workspaceId": "actual-vault"}
        if path == "/api/tasks" and method == "POST":
            return {"taskId": "actual-task"}
        return {}


class EvaluationProvisioningTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.suite = MANIFEST.load_suite(ROOT / "testing/evaluations/reference/suite.json")

    def test_profile_is_read_back_without_fallback_and_nested_folders_are_created(self) -> None:
        client = EvaluationFakeClient(self.suite.manifest)
        environment = {
            "OPENPARROT_EVAL_ADMIN_EMAIL": "admin@example.test",
            "OPENPARROT_EVAL_ADMIN_PASSWORD": "admin-password",
            "OPENPARROT_EVAL_USER_PASSWORD": "user-password",
            "OPENPARROT_EVAL_OPENROUTER_API_KEY": "provider-key",
        }
        provisioner = PROVISION.EvaluationProvisioner(
            client, self.suite, self.suite.manifest["profiles"][0],
            self.suite.manifest["scenarios"][1], environment,
        )
        provisioner.login()
        result = provisioner.provision()
        self.assertEqual(
            {"provider": "OpenRouter", "model": "openai/gpt-5.6-terra"},
            result.effective_models["eval-orchestrator"],
        )
        agent_writes = [body for method, path, body in client.calls if method == "PUT" and path.startswith("/api/agents/") and "?createOnly=true" in path]
        self.assertTrue(agent_writes)
        self.assertTrue(all(body["secondaryProvider"] is None and body["secondaryModel"] is None for body in agent_writes))
        paths = [path for _, path, _ in client.calls]
        self.assertLess(paths.index("/api/workspaces/actual-vault/folders"), paths.index("/api/workspaces/actual-vault/files"))


class ControlledRunnerClient:
    def __init__(self, evaluator_mode: str = "valid") -> None:
        self.access_token = None
        self.evaluator_mode = evaluator_mode
        self.correlations: dict[str, str] = {}

    def request(self, method, path, body=None, expected=(200,)):
        if path == "/api/auth/login":
            return {"accessToken": "user-token"}
        if path == "/api/messages" and method == "POST":
            run_id = "judge-run" if body["agentId"] == "eval-judge" else "candidate-run"
            self.correlations[body["agentId"]] = body["correlationId"]
            return {}
        if path.startswith("/api/agents/") and path.endswith("/runs?limit=25"):
            agent_id = path.split("/")[3]
            run_id = "judge-run" if agent_id == "eval-judge" else "candidate-run"
            return {"items": [{"runId": run_id, "correlationId": self.correlations[agent_id]}]}
        if path == "/api/runs/candidate-run":
            return {"runId": "candidate-run", "agentId": "eval-orchestrator", "status": "Completed", "inputTokens": 10, "outputTokens": 5, "estimatedCostUsd": 0.01}
        if path == "/api/runs/judge-run":
            return {"runId": "judge-run", "agentId": "eval-judge", "status": "Completed", "inputTokens": 2, "outputTokens": 3, "estimatedCostUsd": 0.001}
        if path == "/api/runs/candidate-run/steps?limit=500":
            return {"items": [
                {"stepType": "ToolCallRequested", "provider": "OpenRouter", "model": "openai/gpt-5.6-terra"},
                {"stepType": "ToolCallCompleted"},
                {"stepType": "FinalResponseStored", "output": "Parrot Labs verification number 42"},
            ]}
        if path == "/api/runs/judge-run/steps?limit=500":
            steps = []
            if self.evaluator_mode == "tool":
                steps.append({"stepType": "ToolCallRequested", "provider": "OpenRouter", "model": "openai/gpt-5.6-terra"})
            steps.append({
                "stepType": "FinalResponseStored", "provider": "OpenRouter", "model": "openai/gpt-5.6-terra",
                "output": "not-json" if self.evaluator_mode == "invalid" else '{"passed":true,"reason":"grounded","evidence":["Parrot Labs","42"]}',
            })
            return {"items": steps}
        if path.startswith("/api/questions/pending"):
            return {"items": []}
        raise AssertionError(f"Unexpected request: {method} {path}")


class ControlledRunnerTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.suite = MANIFEST.load_suite(ROOT / "testing/evaluations/reference/suite.json")

    @staticmethod
    def provisioned():
        requested = {
            "eval-orchestrator": {"provider": "OpenRouter", "model": "openai/gpt-5.6-terra"},
            "eval-judge": {"provider": "OpenRouter", "model": "openai/gpt-5.6-terra"},
        }
        return SimpleNamespace(
            aliases={"eval-user": "actual-user", "reference-vault": "actual-vault"},
            checks=[{"resource": "agent", "id": "eval-orchestrator", "status": "verified"}],
            requested_models=requested, effective_models=requested, effective_agents={},
        )

    def execute(self, evaluator_mode: str = "valid"):
        client = ControlledRunnerClient(evaluator_mode)
        scenario = self.suite.manifest["scenarios"][0]
        budget = REPORT.BudgetTracker(1000, None)
        executor = EVALUATION.AttemptExecutor(
            self.suite, self.suite.manifest["profiles"][0], scenario,
            client, budget, time.monotonic() + 30, sleep=lambda _: None,
        )
        fake = mock.Mock()
        fake.login.return_value = None
        fake.provision.return_value = self.provisioned()
        with mock.patch.object(EVALUATION, "EvaluationProvisioner", return_value=fake), mock.patch.dict(
            EVALUATION.os.environ, {"OPENPARROT_EVAL_USER_PASSWORD": "user-password"}
        ):
            result = executor.execute()
        return result, budget

    def test_controlled_skill_tool_and_judge_complete_end_to_end(self) -> None:
        result, budget = self.execute()
        self.assertEqual("passed", result["classification"])
        self.assertEqual(20, budget.total_tokens)
        self.assertAlmostEqual(0.011, budget.cost_usd)
        self.assertEqual({"eval-orchestrator", "eval-judge"}, {
            item["agentId"] for item in result["observedModels"]
        })
        self.assertTrue(all(rule["passed"] for rule in result["hardRules"]))

    def test_evaluator_tool_call_is_a_separate_evaluation_error(self) -> None:
        result, _ = self.execute(evaluator_mode="tool")
        self.assertEqual("evaluation_error", result["classification"])
        self.assertIn("attempted to call a tool", result["evaluationError"])

    def test_invalid_evaluator_json_is_a_separate_evaluation_error(self) -> None:
        result, _ = self.execute(evaluator_mode="invalid")
        self.assertEqual("evaluation_error", result["classification"])
        self.assertIn("invalid JSON", result["evaluationError"])

    def test_controlled_workflow_maps_both_delegated_child_runs(self) -> None:
        scenario = self.suite.manifest["scenarios"][2]

        class WorkflowClient:
            def request(self, method, path, body=None, expected=(200,)):
                if method == "POST" and path.endswith("/runs"):
                    return {"planId": "plan-1"}
                if path.endswith("/runs?limit=25"):
                    return [{
                        "planId": "plan-1", "status": "Completed", "finalText": "Parrot Labs 42",
                        "nodes": [
                            {"nodeId": "research", "childRunId": "child-1"},
                            {"nodeId": "review", "childRunId": "child-2"},
                        ],
                    }]
                if path in {"/api/runs/child-1", "/api/runs/child-2"}:
                    run_id = path.rsplit("/", 1)[-1]
                    return {"runId": run_id, "agentId": run_id, "status": "Completed"}
                if path.endswith("/steps?limit=500"):
                    return {"items": [{"stepType": "FinalResponseStored", "output": "Parrot Labs 42"}]}
                if path.startswith("/api/questions/pending"):
                    return {"items": []}
                raise AssertionError(f"Unexpected request: {method} {path}")

        executor = EVALUATION.AttemptExecutor(
            self.suite, self.suite.manifest["profiles"][0], scenario, WorkflowClient(),
            REPORT.BudgetTracker(100, None), time.monotonic() + 10, sleep=lambda _: None,
        )
        executor.aliases = {"eval-user": "actual-user"}
        sources, runs = executor._invoke_workflow()
        self.assertEqual("Parrot Labs 42", sources["output"])
        self.assertEqual({"child-1", "child-2"}, {run["runId"] for run in runs})

    def test_exhausted_budget_stops_polling_before_another_request(self) -> None:
        executor = EVALUATION.AttemptExecutor(
            self.suite, self.suite.manifest["profiles"][0], self.suite.manifest["scenarios"][0],
            SimpleNamespace(), REPORT.BudgetTracker(1, None), time.monotonic() + 10,
        )
        executor.budget.add(1, 0, 0)
        fetch = mock.Mock(return_value={})
        with self.assertRaisesRegex(EVALUATION.IncompleteEvaluation, "budget threshold"):
            executor._poll(fetch, lambda _: False, "test")
        fetch.assert_not_called()

    def test_configured_question_is_answered_by_index(self) -> None:
        scenario = copy.deepcopy(self.suite.manifest["scenarios"][0])
        scenario["questionAnswers"] = [{"header": "Approval", "selectedLabels": ["Approve"]}]

        class QuestionClient:
            def __init__(self):
                self.answer = None

            def request(inner, method, path, body=None, expected=(200,)):
                if method == "GET":
                    return {"items": [{
                        "questionId": "q1", "runId": "r1", "channel": "App",
                        "questions": [{"header": "Approval"}],
                    }]}
                inner.answer = (path, body, expected)
                return {}

        client = QuestionClient()
        executor = EVALUATION.AttemptExecutor(
            self.suite, self.suite.manifest["profiles"][0], scenario, client,
            REPORT.BudgetTracker(100, None), time.monotonic() + 10,
        )
        executor.aliases = {"eval-user": "actual-user"}
        executor._resolve_questions("r1")
        self.assertEqual(0, client.answer[1]["answers"][0]["questionIndex"])
        self.assertEqual((202,), client.answer[2])

    def test_unexpected_question_fails_functionally(self) -> None:
        scenario = copy.deepcopy(self.suite.manifest["scenarios"][0])

        class QuestionClient:
            def request(self, method, path, body=None, expected=(200,)):
                return {"items": [{
                    "questionId": "q1", "runId": "r1", "channel": "App",
                    "questions": [{"header": "Unknown"}],
                }]}

        executor = EVALUATION.AttemptExecutor(
            self.suite, self.suite.manifest["profiles"][0], scenario, QuestionClient(),
            REPORT.BudgetTracker(100, None), time.monotonic() + 10,
        )
        executor.aliases = {"eval-user": "actual-user"}
        with self.assertRaisesRegex(EVALUATION.FunctionalFailure, "Unexpected agent question"):
            executor._resolve_questions("r1")


class EvaluationIsolationTests(unittest.TestCase):
    def test_constructor_failure_removes_fresh_attempt_directory(self) -> None:
        candidate = {"images": {
            name: {"reference": f"example.test/{name}@sha256:{'a' * 64}"}
            for name in CANDIDATE.REQUIRED_IMAGES
        }}
        with tempfile.TemporaryDirectory() as parent:
            target = Path(parent) / "attempt"

            def create_target(*_args, **_kwargs):
                target.mkdir()
                return str(target)

            with mock.patch.object(DEPLOYMENT.tempfile, "mkdtemp", side_effect=create_target), mock.patch.object(
                DEPLOYMENT.CandidateDeployment, "_plain_run",
                side_effect=DEPLOYMENT.EvaluationDeploymentError("initialization failed"),
            ):
                with self.assertRaises(DEPLOYMENT.EvaluationDeploymentError):
                    DEPLOYMENT.CandidateDeployment(
                        ROOT, candidate, SimpleNamespace(), "abc", [], Path(parent) / "reports",
                        "admin@example.test", "password", port=18443,
                    )
            self.assertFalse(target.exists())

    def test_start_failure_always_attempts_stack_teardown(self) -> None:
        deployment = object.__new__(DEPLOYMENT.CandidateDeployment)
        with mock.patch.object(
            deployment, "start", side_effect=DEPLOYMENT.EvaluationDeploymentError("start failed")
        ), mock.patch.object(deployment, "_capture_logs_best_effort") as capture, mock.patch.object(
            deployment, "stop"
        ) as stop:
            with self.assertRaises(DEPLOYMENT.EvaluationDeploymentError):
                deployment.__enter__()
        capture.assert_called_once_with()
        stop.assert_called_once_with()

    def test_runner_creates_a_distinct_deployment_for_every_repetition(self) -> None:
        candidate = {
            "schemaVersion": 1, "sourceRevision": "a" * 40,
            "createdAt": datetime.now(UTC).isoformat(),
            "images": {
                name: {
                    "reference": f"example.test/{name}@sha256:{'b' * 64}",
                    "platforms": ["linux/amd64", "linux/arm64"],
                }
                for name in CANDIDATE.REQUIRED_IMAGES
            },
        }

        class FakeDeployment:
            base_url = "https://localhost:18443"
            ca_file = Path("/tmp/evaluation-ca.crt")

            def __enter__(self):
                return self

            def __exit__(self, *_args):
                return None

        result = {
            "classification": "passed", "durationSeconds": 0.1, "hardRules": [],
            "evaluator": {"passed": True, "reason": "ok", "evidence": []},
            "output": "ok", "requestedModels": {}, "effectiveModels": {},
            "observedModels": [], "runs": [],
        }
        with tempfile.TemporaryDirectory() as directory:
            candidate_path = Path(directory) / "candidate.json"
            candidate_path.write_text(json.dumps(candidate), encoding="utf-8")
            args = SimpleNamespace(
                manifest=str(ROOT / "testing/evaluations/reference/suite.json"), suite=None,
                candidate_lock=str(candidate_path), baseline=None, profile=["all-terra"],
                scenario=["skill-fact-brief"], output=str(Path(directory) / "report"), run_id="isolation",
            )
            with mock.patch.object(
                EVALUATION, "CandidateDeployment", side_effect=lambda *_args, **_kwargs: FakeDeployment()
            ) as deployments, mock.patch.object(EVALUATION, "ApiClient", return_value=SimpleNamespace()), mock.patch.object(
                EVALUATION, "AttemptExecutor"
            ) as executor_type, mock.patch.dict(
                EVALUATION.os.environ, {
                    "OPENPARROT_EVAL_ADMIN_EMAIL": "admin@example.test",
                    "OPENPARROT_EVAL_ADMIN_PASSWORD": "admin-password",
                },
            ):
                executor_type.return_value.execute.return_value = result
                report, _ = EVALUATION.run_evaluation(args)
        self.assertEqual(3, deployments.call_count)
        attempt_ids = [call.args[3] for call in deployments.call_args_list]
        self.assertEqual(3, len(set(attempt_ids)))
        self.assertEqual(3, len(report["attempts"]))


if __name__ == "__main__":
    unittest.main()
