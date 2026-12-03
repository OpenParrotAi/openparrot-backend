#!/usr/bin/env python3
"""Small deterministic OpenAI-compatible fixture for E2E skill tests."""

from __future__ import annotations

import json
import os
import threading
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any


SCENARIO_PATH = Path(
    os.environ.get("E2E_PROVIDER_SCENARIOS", "/fixtures/scenarios.json")
)
REQUESTS: list[dict[str, Any]] = []
REQUESTS_LOCK = threading.Lock()


def load_fixture() -> dict[str, Any]:
    with SCENARIO_PATH.open("r", encoding="utf-8") as handle:
        fixture = json.load(handle)
    if not isinstance(fixture.get("scenarios"), list):
        raise ValueError("Provider fixture must contain a scenarios array.")
    return fixture


def request_text(payload: dict[str, Any]) -> str:
    return json.dumps(payload, ensure_ascii=False, sort_keys=True)


def find_scenario(
    fixture: dict[str, Any], payload: dict[str, Any]
) -> dict[str, Any] | None:
    serialized = request_text(payload)
    for scenario in fixture["scenarios"]:
        match = scenario.get("match", {})
        expected_model = match.get("model")
        if expected_model and payload.get("model") != expected_model:
            continue
        required_fragments = match.get("requestContains", [])
        if all(fragment in serialized for fragment in required_fragments):
            return scenario
    return None


class FixtureHandler(BaseHTTPRequestHandler):
    server_version = "OpenParrotE2EProvider/1"

    def do_GET(self) -> None:
        if self.path == "/healthz":
            self.send_json(HTTPStatus.OK, {"status": "healthy"})
            return

        if self.path == "/v1/models":
            fixture = load_fixture()
            models = fixture.get("models", ["e2e-stable-model"])
            self.send_json(
                HTTPStatus.OK,
                {
                    "object": "list",
                    "data": [
                        {"id": model, "object": "model", "created": 0, "owned_by": "e2e"}
                        for model in models
                    ],
                },
            )
            return

        if self.path == "/__e2e/requests":
            with REQUESTS_LOCK:
                requests = list(REQUESTS)
            self.send_json(HTTPStatus.OK, {"requests": requests})
            return

        self.send_json(HTTPStatus.NOT_FOUND, {"error": "not found"})

    def do_DELETE(self) -> None:
        if self.path != "/__e2e/requests":
            self.send_json(HTTPStatus.NOT_FOUND, {"error": "not found"})
            return
        with REQUESTS_LOCK:
            REQUESTS.clear()
        self.send_json(HTTPStatus.NO_CONTENT, None)

    def do_POST(self) -> None:
        if self.path != "/v1/chat/completions":
            self.send_json(HTTPStatus.NOT_FOUND, {"error": "not found"})
            return

        if not self.headers.get("Authorization", "").startswith("Bearer "):
            self.send_json(HTTPStatus.UNAUTHORIZED, {"error": "Bearer token required"})
            return

        try:
            payload = self.read_json()
            fixture = load_fixture()
            scenario = find_scenario(fixture, payload)
        except (ValueError, json.JSONDecodeError, OSError) as error:
            self.send_json(
                HTTPStatus.BAD_REQUEST,
                {"error": f"invalid fixture request: {error}"},
            )
            return

        with REQUESTS_LOCK:
            REQUESTS.append(payload)
            del REQUESTS[:-100]

        if scenario is None:
            self.send_json(
                HTTPStatus.UNPROCESSABLE_ENTITY,
                {
                    "error": (
                        "No deterministic provider scenario matched. "
                        "Add an explicit requestContains fixture."
                    )
                },
            )
            return

        response = scenario["response"]
        model = response.get("model", payload.get("model", "e2e-stable-model"))
        message: dict[str, Any] = {
            "role": "assistant",
            "content": response.get("content"),
        }
        finish_reason = "stop"
        if response.get("toolCalls"):
            message["tool_calls"] = response["toolCalls"]
            finish_reason = "tool_calls"

        self.send_json(
            HTTPStatus.OK,
            {
                "id": f"chatcmpl-{scenario['id']}",
                "object": "chat.completion",
                "created": 0,
                "model": model,
                "choices": [
                    {
                        "index": 0,
                        "message": message,
                        "finish_reason": finish_reason,
                    }
                ],
                "usage": response.get(
                    "usage",
                    {
                        "prompt_tokens": 32,
                        "completion_tokens": 8,
                        "total_tokens": 40,
                    },
                ),
            },
        )

    def read_json(self) -> dict[str, Any]:
        raw_length = self.headers.get("Content-Length", "0")
        length = int(raw_length)
        if length <= 0 or length > 2 * 1024 * 1024:
            raise ValueError("Content-Length must be between 1 byte and 2 MiB.")
        payload = json.loads(self.rfile.read(length))
        if not isinstance(payload, dict):
            raise ValueError("JSON request body must be an object.")
        return payload

    def send_json(self, status: HTTPStatus, payload: Any) -> None:
        body = b"" if payload is None else json.dumps(payload).encode("utf-8")
        self.send_response(status.value)
        if payload is not None:
            self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if body:
            self.wfile.write(body)

    def log_message(self, format_string: str, *args: Any) -> None:
        print(
            f"{self.client_address[0]} {format_string % args}",
            flush=True,
        )


def main() -> None:
    load_fixture()
    server = ThreadingHTTPServer(("0.0.0.0", 8080), FixtureHandler)
    print(
        f"OpenParrot E2E provider fixture listening on :8080 using {SCENARIO_PATH}",
        flush=True,
    )
    server.serve_forever()


if __name__ == "__main__":
    main()

