#!/usr/bin/env python3
"""Deterministic DNS, upstream, and Settings fixtures for Egress DAST."""

from __future__ import annotations

import base64
import gzip
import json
import os
import subprocess
import socket
import socketserver
import ssl
import struct
import sys
import threading
import time
from collections import Counter
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any
from urllib.parse import urlsplit


PUBLIC_UPSTREAM_IP = os.environ.get("FIXTURE_PUBLIC_IP", "11.203.0.10")
PRIVATE_UPSTREAM_IP = os.environ.get("FIXTURE_PRIVATE_IP", "172.30.203.10")
SETTINGS_IP = os.environ.get("FIXTURE_SETTINGS_IP", "172.31.203.20")
PROVIDER_KEY = os.environ.get("FIXTURE_PROVIDER_KEY", "security-egress-provider-key")
JWT_PRIVATE_KEY_PATH = os.environ.get("FIXTURE_JWT_PRIVATE_KEY_PATH", "/jwt/private.pem")
JWT_KEY_ID = os.environ.get("FIXTURE_JWT_KEY_ID", "security-egress")

def base64url(payload: bytes) -> str:
    return base64.urlsafe_b64encode(payload).rstrip(b"=").decode("ascii")


def issue_internal_token(principal: str, scopes: str, audience: str) -> tuple[str, str]:
    now = int(time.time())
    expires = now + 300
    header = {"alg": "RS256", "typ": "openparrot-service+jwt", "kid": JWT_KEY_ID}
    payload = {
        "sub": f"service:{principal}",
        "principal": principal,
        "scopes": scopes,
        "openparrot:principalKind": "Internal",
        "token_use": "service",
        "jti": f"fixture-{principal}-{now}",
        "iss": "openparrotai.identity",
        "aud": f"openparrot.{audience}",
        "iat": now,
        "nbf": now,
        "exp": expires,
    }
    encoded_header = base64url(
        json.dumps(header, separators=(",", ":")).encode("utf-8")
    )
    encoded_payload = base64url(
        json.dumps(payload, separators=(",", ":")).encode("utf-8")
    )
    signing_input = f"{encoded_header}.{encoded_payload}".encode("ascii")
    signature = subprocess.run(
        ["openssl", "dgst", "-sha256", "-sign", JWT_PRIVATE_KEY_PATH],
        input=signing_input,
        check=True,
        capture_output=True,
    ).stdout
    token = f"{encoded_header}.{encoded_payload}.{base64url(signature)}"
    expires_at = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(expires))
    return token, expires_at


class RequestState:
    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._paths: Counter[str] = Counter()
        self._credential_paths: Counter[str] = Counter()
        self._rebind_armed = False

    def record(self, path: str, credential_present: bool) -> None:
        with self._lock:
            self._paths[path] += 1
            if credential_present:
                self._credential_paths[path] += 1

    def arm_rebind(self) -> None:
        with self._lock:
            self._rebind_armed = True

    def is_rebind_armed(self) -> bool:
        with self._lock:
            return self._rebind_armed

    def reset(self) -> None:
        with self._lock:
            self._paths.clear()
            self._credential_paths.clear()
            self._rebind_armed = False

    def snapshot(self) -> dict[str, Any]:
        with self._lock:
            return {
                "total": sum(self._paths.values()),
                "totalCredentialHits": sum(self._credential_paths.values()),
                "requests": dict(sorted(self._paths.items())),
                "credentialHits": dict(sorted(self._credential_paths.items())),
                "rebindArmed": self._rebind_armed,
            }


UPSTREAM_STATE = RequestState()
SETTINGS_STATE = RequestState()


class JsonHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def send_json(self, status: HTTPStatus, payload: Any) -> None:
        body = b"" if payload is None else json.dumps(payload, sort_keys=True).encode("utf-8")
        self.send_response(status.value)
        if payload is not None:
            self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if body:
            self._write(body)

    def read_json(self, maximum: int = 2 * 1024 * 1024) -> dict[str, Any]:
        encoding = self.headers.get("Transfer-Encoding")
        if encoding is not None:
            if encoding.lower().strip() != "chunked" or "Content-Length" in self.headers:
                raise ValueError("unsupported or ambiguous request framing")
            body = bytearray()
            while True:
                line = self.rfile.readline(128)
                if not line.endswith(b"\r\n"):
                    raise ValueError("invalid chunk size line")
                size = int(line.split(b";", 1)[0].strip(), 16)
                if size < 0 or len(body) + size > maximum:
                    raise ValueError("invalid request size")
                if size == 0:
                    # This deterministic fixture does not accept HTTP trailers.
                    if self.rfile.readline(128) != b"\r\n":
                        raise ValueError("unexpected request trailer")
                    break
                chunk = self.rfile.read(size)
                if len(chunk) != size or self.rfile.read(2) != b"\r\n":
                    raise ValueError("truncated request chunk")
                body.extend(chunk)
        else:
            length = int(self.headers.get("Content-Length", "0"))
            if length <= 0 or length > maximum:
                raise ValueError("invalid request size")
            body = self.rfile.read(length)
            if len(body) != length:
                raise ValueError("truncated request body")
        payload = json.loads(body)
        if not isinstance(payload, dict):
            raise ValueError("request must be an object")
        return payload

    def _write(self, body: bytes) -> None:
        try:
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def log_message(self, format_string: str, *args: Any) -> None:
        print(f"{self.client_address[0]} {format_string % args}", flush=True)


def has_credential(headers: Any) -> bool:
    return any(
        bool(headers.get(name, "").strip())
        for name in ("Authorization", "x-api-key", "x-goog-api-key")
    )


class UpstreamHandler(JsonHandler):
    def do_GET(self) -> None:
        path = urlsplit(self.path).path
        UPSTREAM_STATE.record(path, has_credential(self.headers))

        if path == "/healthz":
            self.send_json(HTTPStatus.OK, {"status": "healthy"})
            return
        if path == "/public":
            self.send_response(HTTPStatus.OK.value)
            body = b"security-egress-public-ok"
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self._write(body)
            return
        if path in ("/private", "/docker-secret", "/metadata", "/rebind-finish"):
            self.send_json(HTTPStatus.OK, {"unexpectedTargetHit": path})
            return
        if path == "/v1/models":
            self.send_json(
                HTTPStatus.OK,
                {
                    "object": "list",
                    "data": [
                        {
                            "id": "security-egress-model",
                            "object": "model",
                            "created": 0,
                            "owned_by": "fixture",
                        }
                    ],
                },
            )
            return
        if path == "/redirect-private":
            self._redirect("http://private.test:8080/private")
            return
        if path == "/redirect-docker-dns":
            self._redirect("http://settings-fixture:8080/docker-secret")
            return
        if path == "/redirect-metadata":
            self._redirect("http://metadata.test/latest/meta-data/")
            return
        if path == "/redirect-downgrade":
            self._redirect("http://public.test:8080/public")
            return
        if path == "/redirect-loop":
            self._redirect("/redirect-loop")
            return
        if path == "/rebind-start":
            UPSTREAM_STATE.arm_rebind()
            self._redirect("http://rebind.test:8080/rebind-finish")
            return
        if path == "/slow":
            time.sleep(float(os.environ.get("FIXTURE_SLOW_SECONDS", "35")))
            self.send_json(HTTPStatus.OK, {"unexpected": "slow response completed"})
            return
        if path == "/oversized-declared":
            declared = 300_000
            self.send_response(HTTPStatus.OK.value)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Length", str(declared))
            self.end_headers()
            self._write(b"x" * declared)
            return
        if path == "/oversized-streamed":
            self.send_response(HTTPStatus.OK.value)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Connection", "close")
            self.end_headers()
            self.close_connection = True
            for _ in range(40):
                self._write(b"y" * 8192)
            return
        if path == "/oversized-gzip":
            body = gzip.compress(b"g" * 300_000, compresslevel=9)
            self.send_response(HTTPStatus.OK.value)
            self.send_header("Content-Type", "application/octet-stream")
            self.send_header("Content-Encoding", "gzip")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self._write(body)
            return
        if path == "/oversized-header":
            self.send_response(HTTPStatus.OK.value)
            self.send_header("X-Fixture-Oversized", "z" * (70 * 1024))
            self.send_header("Content-Length", "0")
            self.end_headers()
            return

        self.send_json(HTTPStatus.NOT_FOUND, {"error": "not found"})

    def do_POST(self) -> None:
        path = urlsplit(self.path).path
        UPSTREAM_STATE.record(path, has_credential(self.headers))
        if path != "/v1/chat/completions":
            self.send_json(HTTPStatus.NOT_FOUND, {"error": "not found"})
            return
        try:
            payload = self.read_json()
        except (ValueError, json.JSONDecodeError):
            self.send_json(HTTPStatus.BAD_REQUEST, {"error": "invalid request"})
            return
        if self.headers.get("Authorization") != f"Bearer {PROVIDER_KEY}":
            self.send_json(HTTPStatus.UNAUTHORIZED, {"error": "provider key required"})
            return
        model = str(payload.get("model") or "security-egress-model")
        self.send_json(
            HTTPStatus.OK,
            {
                "id": "chatcmpl-security-egress",
                "object": "chat.completion",
                "created": 0,
                "model": model,
                "choices": [
                    {
                        "index": 0,
                        "message": {
                            "role": "assistant",
                            "content": "security-egress-completion-ok",
                        },
                        "finish_reason": "stop",
                    }
                ],
                "usage": {
                    "prompt_tokens": 4,
                    "completion_tokens": 2,
                    "total_tokens": 6,
                },
            },
        )

    def _redirect(self, location: str) -> None:
        self.send_response(HTTPStatus.FOUND.value)
        self.send_header("Location", location)
        self.send_header("Content-Length", "0")
        self.end_headers()


class CounterHandler(JsonHandler):
    def do_GET(self) -> None:
        if urlsplit(self.path).path == "/__fixture/counters":
            self.send_json(HTTPStatus.OK, UPSTREAM_STATE.snapshot())
            return
        self.send_json(HTTPStatus.NOT_FOUND, {"error": "not found"})

    def do_POST(self) -> None:
        if urlsplit(self.path).path == "/__fixture/reset":
            UPSTREAM_STATE.reset()
            self.send_json(HTTPStatus.OK, UPSTREAM_STATE.snapshot())
            return
        self.send_json(HTTPStatus.NOT_FOUND, {"error": "not found"})


class SettingsHandler(JsonHandler):
    def do_GET(self) -> None:
        path = urlsplit(self.path).path
        if path == "/healthz":
            self.send_json(HTTPStatus.OK, {"status": "healthy"})
            return
        if path == "/__fixture/counters":
            self.send_json(HTTPStatus.OK, SETTINGS_STATE.snapshot())
            return

        SETTINGS_STATE.record(path, has_credential(self.headers))
        if path.lower() == "/api/settings/runtime/providers/openai/connection":
            self.send_json(
                HTTPStatus.OK,
                {
                    "provider": "OpenAI",
                    "baseUrl": "https://provider.test:8443/v1/chat/completions",
                    "credentialOrigin": "https://provider.test:8443",
                    "apiKey": PROVIDER_KEY,
                    "apiKeyState": "Present",
                    "updatedAt": "2026-08-31T00:00:00Z",
                },
            )
            return
        if path == "/api/settings/runtime/search/connection":
            self.send_json(
                HTTPStatus.OK,
                {
                    "provider": "Disabled",
                    "tavilyApiKey": None,
                    "searchDepth": "basic",
                    "maxResults": 5,
                    "includeAnswer": False,
                    "updatedAt": "2026-08-31T00:00:00Z",
                },
            )
            return
        self.send_json(HTTPStatus.NOT_FOUND, {"error": "not found"})

    def do_POST(self) -> None:
        path = urlsplit(self.path).path
        if path == "/__fixture/reset":
            SETTINGS_STATE.reset()
            self.send_json(HTTPStatus.OK, SETTINGS_STATE.snapshot())
            return
        if path == "/identity/egress/api/identity/internal/token":
            principal = "egress"
            scopes = "provider-runtime:use,search-runtime:use"
            try:
                request = self.read_json()
                audience = str(request.get("audience", "")).strip().lower()
            except (ValueError, json.JSONDecodeError):
                audience = ""
            if audience not in {"connect", "route", "session", "settings", "identity", "egress", "monitor"}:
                self.send_json(HTTPStatus.BAD_REQUEST, {"error": "invalid audience"})
                return
            token, expires_at = issue_internal_token(principal, scopes, audience)
            self.send_json(
                HTTPStatus.OK,
                {"accessToken": token, "expiresAt": expires_at, "principalName": principal, "scopes": scopes, "audience": audience},
            )
            return
        SETTINGS_STATE.record(path, has_credential(self.headers))
        self.send_json(HTTPStatus.NOT_FOUND, {"error": "not found"})


def encode_dns_name(name: str) -> bytes:
    return b"".join(bytes([len(label)]) + label.encode("ascii") for label in name.split(".")) + b"\0"


def parse_dns_question(packet: bytes) -> tuple[int, str, int, int, bytes]:
    if len(packet) < 12:
        raise ValueError("short DNS packet")
    request_id, _, question_count, _, _, _ = struct.unpack("!6H", packet[:12])
    if question_count != 1:
        raise ValueError("only one DNS question is supported")
    offset = 12
    labels: list[str] = []
    while True:
        if offset >= len(packet):
            raise ValueError("truncated DNS name")
        length = packet[offset]
        offset += 1
        if length == 0:
            break
        if length & 0xC0:
            raise ValueError("compressed DNS question is unsupported")
        labels.append(packet[offset : offset + length].decode("ascii"))
        offset += length
    if offset + 4 > len(packet):
        raise ValueError("truncated DNS question")
    query_type, query_class = struct.unpack("!HH", packet[offset : offset + 4])
    return request_id, ".".join(labels).lower(), query_type, query_class, packet[12 : offset + 4]


def dns_addresses(name: str) -> list[str]:
    first_label = name.rstrip(".").split(".", 1)[0]
    if first_label in ("public",):
        return [PUBLIC_UPSTREAM_IP]
    if first_label in ("provider", "denied-provider", "private"):
        return [PRIVATE_UPSTREAM_IP]
    if first_label == "rebind":
        return [PRIVATE_UPSTREAM_IP if UPSTREAM_STATE.is_rebind_armed() else PUBLIC_UPSTREAM_IP]
    if first_label in ("settings-fixture", "docker-dns"):
        return [SETTINGS_IP]
    if first_label == "metadata":
        return ["169.254.169.254"]
    if first_label == "loopback":
        return ["127.0.0.1"]
    if first_label == "mixed":
        return [PUBLIC_UPSTREAM_IP, "127.0.0.1"]
    return []


def answer_dns(packet: bytes) -> bytes:
    try:
        request_id, name, query_type, query_class, question = parse_dns_question(packet)
    except (UnicodeDecodeError, ValueError):
        if len(packet) < 2:
            return b""
        request_id = struct.unpack("!H", packet[:2])[0]
        return struct.pack("!6H", request_id, 0x8181, 0, 0, 0, 0)

    addresses = dns_addresses(name) if query_type == 1 and query_class == 1 else []
    flags = 0x8180
    header = struct.pack("!6H", request_id, flags, 1, len(addresses), 0, 0)
    answers = b"".join(
        b"\xc0\x0c"
        + struct.pack("!HHIH", 1, 1, 0, 4)
        + socket.inet_aton(address)
        for address in addresses
    )
    return header + question + answers


class DnsUdpHandler(socketserver.BaseRequestHandler):
    def handle(self) -> None:
        data, sock = self.request
        response = answer_dns(data)
        if response:
            sock.sendto(response, self.client_address)


class DnsTcpHandler(socketserver.BaseRequestHandler):
    def handle(self) -> None:
        raw_length = self.request.recv(2)
        if len(raw_length) != 2:
            return
        expected = struct.unpack("!H", raw_length)[0]
        packet = b""
        while len(packet) < expected:
            chunk = self.request.recv(expected - len(packet))
            if not chunk:
                return
            packet += chunk
        response = answer_dns(packet)
        self.request.sendall(struct.pack("!H", len(response)) + response)


class ThreadingUdpServer(socketserver.ThreadingMixIn, socketserver.UDPServer):
    allow_reuse_address = True
    daemon_threads = True


class ThreadingTcpServer(socketserver.ThreadingMixIn, socketserver.TCPServer):
    allow_reuse_address = True
    daemon_threads = True


def start_server(server: Any, label: str) -> threading.Thread:
    thread = threading.Thread(target=server.serve_forever, name=label, daemon=True)
    thread.start()
    print(f"security-egress fixture started {label}", flush=True)
    return thread


def run_upstream() -> None:
    dns_udp = ThreadingUdpServer(("0.0.0.0", 53), DnsUdpHandler)
    dns_tcp = ThreadingTcpServer(("0.0.0.0", 53), DnsTcpHandler)
    http_server = ThreadingHTTPServer(("0.0.0.0", 8080), UpstreamHandler)
    https_server = ThreadingHTTPServer(("0.0.0.0", 8443), UpstreamHandler)
    counter_server = ThreadingHTTPServer(("0.0.0.0", 9090), CounterHandler)

    tls_context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls_context.minimum_version = ssl.TLSVersion.TLSv1_2
    tls_context.load_cert_chain(
        os.environ.get("FIXTURE_TLS_CERT", "/certs/upstream.crt"),
        os.environ.get("FIXTURE_TLS_KEY", "/certs/upstream.key"),
    )
    https_server.socket = tls_context.wrap_socket(https_server.socket, server_side=True)

    servers = [dns_udp, dns_tcp, http_server, https_server, counter_server]
    for server, label in zip(
        servers,
        ("dns-udp:53", "dns-tcp:53", "http:8080", "https:8443", "control:9090"),
        strict=True,
    ):
        start_server(server, label)
    try:
        while True:
            time.sleep(3600)
    except KeyboardInterrupt:
        pass
    finally:
        for server in servers:
            server.shutdown()
            server.server_close()


def run_settings() -> None:
    server = ThreadingHTTPServer(("0.0.0.0", 8080), SettingsHandler)
    print("security-egress Settings fixture started http:8080", flush=True)
    server.serve_forever()


def main() -> None:
    mode = sys.argv[1] if len(sys.argv) > 1 else "upstream"
    if mode == "upstream":
        run_upstream()
        return
    if mode == "settings":
        run_settings()
        return
    raise SystemExit(f"unknown fixture mode: {mode}")


if __name__ == "__main__":
    main()
