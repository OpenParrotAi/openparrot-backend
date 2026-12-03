#!/usr/bin/env python3
"""Disposable Production-mode deployment for one live-evaluation attempt."""

from __future__ import annotations

import os
import shutil
import socket
import subprocess
import tempfile
from pathlib import Path
from typing import Any

from candidate_lock import CandidateLockSummary


IMAGE_ENV = {
    "connect": "OPENPARROT_CONNECT_IMAGE",
    "workspace": "OPENPARROT_WORKSPACE_IMAGE",
    "route": "OPENPARROT_ROUTE_IMAGE",
    "session": "OPENPARROT_SESSION_IMAGE",
    "settings": "OPENPARROT_SETTINGS_IMAGE",
    "identity": "OPENPARROT_IDENTITY_IMAGE",
    "egress": "OPENPARROT_EGRESS_IMAGE",
    "monitor": "OPENPARROT_MONITOR_IMAGE",
    "monitor-socket-proxy": "OPENPARROT_MONITOR_SOCKET_PROXY_IMAGE",
}
HOME_RUNTIME_ENTRIES = {
    ".env", "certs", "data", "jwt", "openparrot-policy.json", "route-data", "tools"
}


class EvaluationDeploymentError(RuntimeError):
    pass


def _free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.bind(("127.0.0.1", 0))
        return int(listener.getsockname()[1])


def _set_env(path: Path, values: dict[str, str]) -> None:
    lines = path.read_text(encoding="utf-8").splitlines()
    remaining = dict(values)
    output = []
    for line in lines:
        key = line.partition("=")[0]
        if key in remaining:
            output.append(f"{key}={remaining.pop(key)}")
        else:
            output.append(line)
    output.extend(f"{key}={value}" for key, value in sorted(remaining.items()))
    path.write_text("\n".join(output) + "\n", encoding="utf-8")
    path.chmod(0o600)


class CandidateDeployment:
    def __init__(
        self,
        repo_root: Path,
        candidate: dict[str, Any],
        candidate_summary: CandidateLockSummary,
        attempt_id: str,
        allowed_origins: list[str],
        report_directory: Path,
        admin_email: str,
        admin_password: str,
        port: int | None = None,
    ) -> None:
        self.repo_root = repo_root
        self.candidate = candidate
        self.candidate_summary = candidate_summary
        self.attempt_id = attempt_id
        self.report_directory = report_directory
        self.port = _free_port() if port is None else port
        self.project_name = f"openparrot-eval-{attempt_id}"
        self.temp_root = Path(tempfile.mkdtemp(prefix=f"openparrot-eval-{attempt_id}-"))
        self.bundle_root = self.temp_root / "deployments"
        self.scenario_root = self.bundle_root / "home"
        self.environment = dict(os.environ)
        self.environment["OPENPARROT_EVAL_ATTEMPT_ID"] = attempt_id
        try:
            self.bundle_root.mkdir()
            shutil.copy2(repo_root / "deployments/openparrot", self.bundle_root / "openparrot")
            shutil.copytree(repo_root / "deployments/common", self.bundle_root / "common")
            shutil.copytree(
                repo_root / "deployments/home", self.scenario_root,
                ignore=lambda _source, names: sorted(HOME_RUNTIME_ENTRIES.intersection(names)),
            )
            defaults = self.scenario_root / "defaults/openparrot.env"
            _set_env(defaults, {
                "OPENPARROT_HOME_HOSTNAME": "localhost",
                "OPENPARROT_HOME_CERT_IP": "127.0.0.1",
            })
            self._plain_run([str(self.bundle_root / "openparrot"), "home", "init"])
            env_path = self.scenario_root / ".env"
            values = {
                "ASPNETCORE_ENVIRONMENT": "Production",
                "OPENPARROT_HTTPS_PORT": str(self.port),
                "OPENPARROT_HOME_HOSTNAME": "localhost",
                "OPENPARROT_HOME_CERT_IP": "127.0.0.1",
                "OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL": admin_email,
                "OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_PASSWORD": admin_password,
                "OPENPARROT_SECURITY_PROVIDER_ALLOWED_ORIGINS": ",".join(allowed_origins),
                "OPENPARROT_MONITOR_EXPECTED_SERVICES": "openparrotai-connect,openparrotai-route,openparrotai-session,openparrotai-settings,openparrotai-identity,openparrotai-egress,openparrotai-postgres,traefik",
            }
            for image_name, variable in IMAGE_ENV.items():
                values[variable] = candidate["images"][image_name]["reference"]
            _set_env(env_path, values)
            self.compose = [
                "docker", "compose", "--project-directory", str(self.scenario_root),
                "--project-name", self.project_name, "--env-file", str(env_path),
                "-f", str(self.bundle_root / "common/compose/secure.yml"),
                "-f", str(self.scenario_root / "compose.yml"),
                "-f", str(repo_root / "testing/compose/docker-compose.evaluation.yml"),
            ]
        except BaseException:
            shutil.rmtree(self.temp_root, ignore_errors=True)
            raise

    @property
    def base_url(self) -> str:
        return f"https://localhost:{self.port}"

    @property
    def ca_file(self) -> Path:
        return self.scenario_root / "certs/public/openparrot-home-ca.crt"

    def _plain_run(self, arguments: list[str]) -> None:
        try:
            subprocess.run(
                arguments, cwd=self.bundle_root, env=self.environment, check=True,
                text=True, capture_output=True,
            )
        except (OSError, subprocess.CalledProcessError) as error:
            detail = (error.stderr or error.stdout or "").strip() if isinstance(error, subprocess.CalledProcessError) else ""
            raise EvaluationDeploymentError(
                f"Deployment initialization failed: {detail or error}"
            ) from error

    def _run(self, arguments: list[str], *, check: bool = True, capture: bool = False) -> subprocess.CompletedProcess[str]:
        try:
            return subprocess.run(
                self.compose + arguments, cwd=self.scenario_root, env=self.environment,
                check=check, text=True, capture_output=capture,
            )
        except (OSError, subprocess.CalledProcessError) as error:
            detail = (error.stderr or error.stdout or "").strip() if isinstance(error, subprocess.CalledProcessError) else ""
            raise EvaluationDeploymentError(f"Docker Compose failed: {detail or error}") from error

    def start(self) -> None:
        self._run(["config", "--quiet"])
        self._run(["up", "-d", "--wait", "--remove-orphans"])

    def capture_logs(self) -> None:
        self.report_directory.mkdir(parents=True, exist_ok=True)
        result = self._run(["logs", "--no-color"], check=False, capture=True)
        (self.report_directory / "compose.log").write_text(
            (result.stdout or "") + (result.stderr or ""), encoding="utf-8"
        )

    def _capture_logs_best_effort(self) -> None:
        try:
            self.capture_logs()
        except (EvaluationDeploymentError, OSError):
            pass

    def stop(self) -> None:
        try:
            self._run(["down", "--volumes", "--remove-orphans"], check=False, capture=True)
        finally:
            shutil.rmtree(self.temp_root, ignore_errors=True)

    def __enter__(self) -> "CandidateDeployment":
        try:
            self.start()
            return self
        except BaseException:
            try:
                self._capture_logs_best_effort()
            finally:
                self.stop()
            raise

    def __exit__(self, exc_type, exc, traceback) -> None:
        try:
            self._capture_logs_best_effort()
        finally:
            self.stop()
