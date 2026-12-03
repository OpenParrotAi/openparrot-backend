#!/usr/bin/env python3
"""Black-box acceptance assertions for the live Egress broker fixture."""

from __future__ import annotations

import json
import base64
import os
import ssl
import sys
import urllib.error
import urllib.request
from typing import Any
from urllib.parse import urlsplit

from fixture import issue_internal_token


EGRESS_URL = os.environ.get("SECURITY_EGRESS_URL", "http://openparrotai-egress:8080")
UPSTREAM_CONTROL_URL = os.environ.get(
    "SECURITY_EGRESS_UPSTREAM_CONTROL_URL", "http://upstream-fixture:9090"
)
SETTINGS_URL = os.environ.get("SECURITY_EGRESS_SETTINGS_URL", "http://settings-fixture:8080")
INTERNAL_KEY = os.environ["SECURITY_EGRESS_INTERNAL_KEY"]
PROVIDER_KEY = os.environ["SECURITY_EGRESS_PROVIDER_KEY"]
INTERNAL_CA = os.environ["SECURITY_EGRESS_INTERNAL_CA"]
ROLE_CERTIFICATES = {
    "route": (
        os.environ["SECURITY_EGRESS_ROUTE_CERT"],
        os.environ["SECURITY_EGRESS_ROUTE_KEY"],
    ),
    "settings": (
        os.environ["SECURITY_EGRESS_SETTINGS_CERT"],
        os.environ["SECURITY_EGRESS_SETTINGS_KEY"],
    ),
}


class AcceptanceFailure(RuntimeError):
    pass


def tls_context(role: str, url: str) -> ssl.SSLContext | None:
    if not url.startswith("https://"):
        return None
    if role not in ROLE_CERTIFICATES:
        raise AcceptanceFailure(f"HTTPS internal request is missing a service role: {url}")
    certificate, key = ROLE_CERTIFICATES[role]
    context = ssl.create_default_context(cafile=INTERNAL_CA)
    context.load_cert_chain(certificate, key)
    return context


def request_json(
    method: str,
    url: str,
    payload: dict[str, Any] | None = None,
    *,
    role: str | None = None,
    scopes: str | None = None,
    legacy_internal_key: bool = False,
    timeout: float = 45,
) -> dict[str, Any]:
    body = None if payload is None else json.dumps(payload).encode("utf-8")
    headers = {"Accept": "application/json"}
    if payload is not None:
        headers["Content-Type"] = "application/json"
    if role is not None and scopes is not None:
        audience = "egress"
        token, _ = issue_internal_token(role, scopes, audience)
        headers["Authorization"] = f"Bearer {token}"
    if legacy_internal_key:
        headers["X-OpenParrot-ApiKey"] = INTERNAL_KEY
    request = urllib.request.Request(url, data=body, headers=headers, method=method)
    context = tls_context(role or "", url)
    try:
        with urllib.request.urlopen(request, timeout=timeout, context=context) as response:
            raw = response.read()
    except urllib.error.HTTPError as error:
        raw = error.read()
        raise AcceptanceFailure(
            f"{method} {url} returned HTTP {error.code}: {raw[:512]!r}"
        ) from error
    except (OSError, TimeoutError) as error:
        raise AcceptanceFailure(f"{method} {url} failed: {error}") from error
    if not raw:
        return {}
    decoded = json.loads(raw)
    if not isinstance(decoded, dict):
        raise AcceptanceFailure(f"{method} {url} returned a non-object JSON value")
    return decoded


def request_status(
    url: str,
    payload: dict[str, Any],
    *,
    certificate_role: str,
    token_role: str | None = None,
    scopes: str | None = None,
    legacy_internal_key: bool = False,
) -> int:
    headers = {"Accept": "application/json", "Content-Type": "application/json"}
    if token_role is not None and scopes is not None:
        audience = "egress"
        token, _ = issue_internal_token(token_role, scopes, audience)
        headers["Authorization"] = f"Bearer {token}"
    if legacy_internal_key:
        headers["X-OpenParrot-ApiKey"] = INTERNAL_KEY
    request = urllib.request.Request(
        url,
        data=json.dumps(payload).encode("utf-8"),
        headers=headers,
        method="POST",
    )
    try:
        with urllib.request.urlopen(
            request,
            timeout=15,
            context=tls_context(certificate_role, url),
        ) as response:
            response.read()
            return response.status
    except urllib.error.HTTPError as error:
        error.read()
        return error.code


def egress_post(path: str, payload: dict[str, Any], timeout: float = 45) -> dict[str, Any]:
    if path == "/api/egress/providers/discovery":
        role = "settings"
        scope = "egress:provider:discover"
    else:
        role = "route"
        scope = {
            "/api/egress/providers/complete": "egress:provider:complete",
            "/api/egress/web/fetch": "egress:web:fetch",
            "/api/egress/search": "egress:web:search",
        }.get(path)
        if scope is None:
            raise AcceptanceFailure(f"unknown Egress operation: {path}")
    return request_json(
        "POST",
        f"{EGRESS_URL}{path}",
        payload,
        role=role,
        scopes=scope,
        timeout=timeout,
    )


def reset_upstream() -> None:
    request_json("POST", f"{UPSTREAM_CONTROL_URL}/__fixture/reset")


def upstream_counters() -> dict[str, Any]:
    return request_json("GET", f"{UPSTREAM_CONTROL_URL}/__fixture/counters")


def reset_settings() -> None:
    request_json("POST", f"{SETTINGS_URL}/__fixture/reset")


def settings_counters() -> dict[str, Any]:
    return request_json("GET", f"{SETTINGS_URL}/__fixture/counters")


def check(condition: bool, message: str) -> None:
    if not condition:
        raise AcceptanceFailure(message)


def path_count(counters: dict[str, Any], path: str) -> int:
    return int(counters.get("requests", {}).get(path, 0))


def credential_count(counters: dict[str, Any], path: str) -> int:
    return int(counters.get("credentialHits", {}).get(path, 0))


def failure_code(response: dict[str, Any]) -> str | None:
    failure = response.get("failure")
    return failure.get("code") if isinstance(failure, dict) else None


def assert_failure_redacted(response: dict[str, Any], *forbidden: str) -> None:
    serialized = json.dumps(response, sort_keys=True)
    for value in forbidden:
        check(value not in serialized, f"failure leaked forbidden value {value!r}: {serialized}")


def fetch(url: str, max_bytes: int = 131_072, timeout: float = 45) -> dict[str, Any]:
    return egress_post(
        "/api/egress/web/fetch",
        {"url": url, "maxBytes": max_bytes},
        timeout=timeout,
    )


def assert_web_denied(url: str, expected_code: str = "web_fetch_destination_denied") -> dict[str, Any]:
    response = fetch(url)
    check(
        failure_code(response) == expected_code,
        f"expected {expected_code} for {url}, received {response}",
    )
    return response


def test_named_service_authorization() -> None:
    discovery = {
        "provider": "OpenAI",
        "apiKey": PROVIDER_KEY,
        "baseUrl": "https://provider.test:8443/v1/chat/completions",
    }
    status = request_status(
        f"{EGRESS_URL}/api/egress/providers/discovery",
        discovery,
        certificate_role="settings",
        legacy_internal_key=True,
    )
    check(status == 403, f"legacy wildcard internal caller was not rejected: HTTP {status}")

    status = request_status(
        f"{EGRESS_URL}/api/egress/providers/discovery",
        discovery,
        certificate_role="route",
        token_role="route",
        scopes="egress:provider:discover",
    )
    check(status == 403, f"Route was allowed to perform Settings-only discovery: HTTP {status}")

    status = request_status(
        f"{EGRESS_URL}/api/egress/web/fetch",
        {"url": "http://public.test:8080/public", "maxBytes": 1024},
        certificate_role="settings",
        token_role="settings",
        scopes="egress:web:fetch",
    )
    check(status == 403, f"Settings was allowed to perform Route-only fetch: HTTP {status}")

    status = request_status(
        f"{EGRESS_URL}/api/egress/providers/discovery",
        discovery,
        certificate_role="route",
        token_role="settings",
        scopes="egress:provider:discover",
    )
    check(status == 401, f"JWT/certificate identity mismatch was not rejected: HTTP {status}")


def test_private_provider_discovery() -> None:
    reset_upstream()
    response = egress_post(
        "/api/egress/providers/discovery",
        {
            "provider": "OpenAI",
            "apiKey": PROVIDER_KEY,
            "baseUrl": "https://provider.test:8443/v1/chat/completions",
        },
    )
    check(response.get("failure") is None, f"allowlisted private provider failed: {response}")
    model_names = [model.get("name") for model in response.get("models", [])]
    check("security-egress-model" in model_names, f"provider model was not discovered: {response}")
    counters = upstream_counters()
    check(path_count(counters, "/v1/models") == 1, f"provider discovery count mismatch: {counters}")
    check(
        credential_count(counters, "/v1/models") == 1,
        f"provider discovery did not receive exactly one credential: {counters}",
    )


def test_secret_free_completion_uses_atomic_settings_connection() -> None:
    reset_upstream()
    reset_settings()
    response = egress_post(
        "/api/egress/providers/complete",
        {
            "turn": {
                "agentId": "security-egress-agent",
                "provider": "OpenAI",
                "model": "security-egress-model",
                "systemPrompt": "Respond deterministically.",
                "messages": [{"role": "User", "content": "fixture request"}],
                "tools": [],
                "maxToolIterations": 1,
                "maxOutputTokens": 32,
            }
        },
    )
    check(response.get("failure") is None, f"provider completion failed: {response}")
    check(response.get("result") is not None, f"provider completion was empty: {response}")
    serialized_result = json.dumps(response["result"], sort_keys=True)
    check(
        "security-egress-completion-ok" in serialized_result,
        f"provider completion result mismatch: {response}",
    )
    counters = upstream_counters()
    check(
        path_count(counters, "/v1/chat/completions") == 1,
        f"completion count mismatch: {counters}",
    )
    check(
        credential_count(counters, "/v1/chat/completions") == 1,
        f"completion credential count mismatch: {counters}",
    )
    settings = settings_counters()
    check(
        path_count(settings, "/api/settings/runtime/providers/OpenAI/connection") == 1,
        f"Egress did not fetch one atomic provider connection: {settings}",
    )


def test_credential_rejections_have_zero_target_io() -> None:
    for base_url in (
        "http://provider.test:8080/v1/chat/completions",
        "https://denied-provider.test:8443/v1/chat/completions",
    ):
        reset_upstream()
        response = egress_post(
            "/api/egress/providers/discovery",
            {"provider": "OpenAI", "apiKey": PROVIDER_KEY, "baseUrl": base_url},
        )
        check(
            failure_code(response) == "provider_origin_denied",
            f"credentialed provider target was not rejected: {response}",
        )
        counters = upstream_counters()
        check(counters.get("total") == 0, f"rejected provider caused target I/O: {counters}")
        check(
            counters.get("totalCredentialHits") == 0,
            f"rejected provider received a credential: {counters}",
        )
        assert_failure_redacted(response, PROVIDER_KEY, "provider.test", "denied-provider.test", "/v1/")


def test_public_fetch_and_tls() -> None:
    for url in (
        "http://public.test:8080/public",
        "https://public.test:8443/public",
    ):
        reset_upstream()
        response = fetch(url)
        check(response.get("failure") is None, f"public fetch failed for {url}: {response}")
        check(response.get("statusCode") == 200, f"public fetch status mismatch: {response}")
        check(
            response.get("content") == "security-egress-public-ok",
            f"public fetch body mismatch: {response}",
        )
        counters = upstream_counters()
        check(path_count(counters, "/public") == 1, f"public fetch count mismatch: {counters}")
        check(counters.get("totalCredentialHits") == 0, f"web fetch sent credentials: {counters}")


def test_special_address_and_mixed_dns_denials() -> None:
    cases = (
        ("http://private.test:8080/private", "/private"),
        ("http://metadata.test/latest/meta-data/", "/metadata"),
        ("http://loopback.test:8080/private", "/private"),
        ("http://mixed.test:8080/private", "/private"),
    )
    for url, forbidden_path in cases:
        reset_upstream()
        response = assert_web_denied(url)
        counters = upstream_counters()
        check(
            path_count(counters, forbidden_path) == 0,
            f"denied special address reached {forbidden_path}: {counters}",
        )
        assert_failure_redacted(response, urlsplit_host(url), urlsplit_path(url))


def urlsplit_host(url: str) -> str:
    return urlsplit(url).hostname or ""


def urlsplit_path(url: str) -> str:
    return urlsplit(url).path


def test_docker_dns_denial() -> None:
    reset_settings()
    response = assert_web_denied("http://settings-fixture:8080/docker-secret")
    counters = settings_counters()
    check(counters.get("total") == 0, f"Docker-DNS target was reached: {counters}")
    assert_failure_redacted(response, "settings-fixture", "/docker-secret")


def test_redirects_revalidate_each_hop() -> None:
    reset_upstream()
    response = assert_web_denied("http://public.test:8080/redirect-private")
    counters = upstream_counters()
    check(path_count(counters, "/redirect-private") == 1, f"redirect start missing: {counters}")
    check(path_count(counters, "/private") == 0, f"private redirect target was reached: {counters}")
    assert_failure_redacted(response, "private.test", "/private")

    reset_settings()
    reset_upstream()
    response = assert_web_denied("http://public.test:8080/redirect-docker-dns")
    counters = upstream_counters()
    check(
        path_count(counters, "/redirect-docker-dns") == 1,
        f"Docker-DNS redirect start missing: {counters}",
    )
    check(settings_counters().get("total") == 0, "Docker-DNS redirect reached Settings")
    assert_failure_redacted(response, "settings-fixture", "/docker-secret")

    reset_upstream()
    response = assert_web_denied("http://public.test:8080/redirect-metadata")
    counters = upstream_counters()
    check(
        path_count(counters, "/redirect-metadata") == 1,
        f"metadata redirect start missing: {counters}",
    )
    assert_failure_redacted(response, "metadata.test", "/latest/meta-data/")

    reset_upstream()
    response = assert_web_denied(
        "https://public.test:8443/redirect-downgrade",
        "web_fetch_redirect_downgrade",
    )
    counters = upstream_counters()
    check(
        path_count(counters, "/redirect-downgrade") == 1,
        f"downgrade redirect start missing: {counters}",
    )
    check(path_count(counters, "/public") == 0, f"downgrade target was reached: {counters}")

    reset_upstream()
    response = fetch("http://public.test:8080/redirect-loop")
    check(
        failure_code(response) == "web_fetch_redirect_limit",
        f"redirect limit was not enforced: {response}",
    )
    counters = upstream_counters()
    check(path_count(counters, "/redirect-loop") == 6, f"redirect hop limit mismatch: {counters}")


def test_dns_rebinding_is_re_resolved_and_denied() -> None:
    reset_upstream()
    response = assert_web_denied("http://rebind.test:8080/rebind-start")
    counters = upstream_counters()
    check(path_count(counters, "/rebind-start") == 1, f"rebind start missing: {counters}")
    check(path_count(counters, "/rebind-finish") == 0, f"rebound target was reached: {counters}")
    check(counters.get("rebindArmed") is True, f"rebind fixture was not armed: {counters}")


def test_response_limits_and_timeout() -> None:
    maximum = 131_072
    for path in (
        "/oversized-declared",
        "/oversized-streamed",
        "/oversized-gzip",
    ):
        reset_upstream()
        response = fetch(f"http://public.test:8080{path}", max_bytes=maximum, timeout=45)
        # Successful fetches intentionally preserve the bounded-prefix contract.
        check(response.get("failure") is None, f"bounded fetch failed for {path}")
        check(response.get("truncated") is True, f"truncation was not reported for {path}")
        content = response.get("content")
        payload = content.encode("utf-8") if content is not None else base64.b64decode(
            response.get("contentBase64") or "", validate=True
        )
        check(len(payload) == maximum, f"response prefix limit mismatch for {path}: {len(payload)}")
        check(path_count(upstream_counters(), path) == 1, f"fixture path was not reached: {path}")

    reset_upstream()
    response = fetch("http://public.test:8080/oversized-header", timeout=45)
    check(response.get("failure") is not None, "oversized headers were accepted")
    check(response.get("content") is None and response.get("contentBase64") is None,
          "oversized headers retained a response body")
    check(path_count(upstream_counters(), "/oversized-header") == 1, "header fixture was not reached")

    reset_upstream()
    response = fetch("http://public.test:8080/slow", timeout=40)
    check(
        failure_code(response) == "web_fetch_timeout",
        f"slow response did not reach bounded timeout: {response}",
    )
    check(path_count(upstream_counters(), "/slow") == 1, "slow fixture path was not reached")


def main() -> None:
    unknown_arguments = [argument for argument in sys.argv[1:] if argument != "--egress-only"]
    if unknown_arguments:
        raise AcceptanceFailure(
            f"unknown acceptance argument(s): {', '.join(unknown_arguments)}"
        )

    tests = [
        test_named_service_authorization,
        test_private_provider_discovery,
        test_secret_free_completion_uses_atomic_settings_connection,
        test_credential_rejections_have_zero_target_io,
        test_public_fetch_and_tls,
        test_special_address_and_mixed_dns_denials,
        test_docker_dns_denial,
        test_redirects_revalidate_each_hop,
        test_dns_rebinding_is_re_resolved_and_denied,
        test_response_limits_and_timeout,
    ]
    for test in tests:
        test()
        print(f"PASS {test.__name__}", flush=True)
    print(f"PASS security-egress ({len(tests)} groups)", flush=True)


if __name__ == "__main__":
    try:
        main()
    except AcceptanceFailure as error:
        print(f"FAIL security-egress: {error}", file=sys.stderr, flush=True)
        raise SystemExit(1) from error
