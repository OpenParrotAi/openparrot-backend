#!/usr/bin/env python3
"""Assert that an internal-only service namespace cannot bypass Egress."""

from __future__ import annotations

import os
import socket
import sys


def parse_target(value: str) -> tuple[str, int]:
    host, separator, raw_port = value.rpartition(":")
    if not separator or not host:
        raise ValueError(f"invalid host:port target {value!r}")
    return host, int(raw_port)


def main() -> None:
    role = os.environ.get("PROBE_ROLE", "internal-service")
    raw_targets = os.environ.get(
        "MUST_FAIL_TARGETS",
        "11.203.0.10:8080,1.1.1.1:80",
    )
    targets = [parse_target(value.strip()) for value in raw_targets.split(",") if value.strip()]
    if not targets:
        raise SystemExit("MUST_FAIL_TARGETS must contain at least one target")

    unexpected: list[str] = []
    for host, port in targets:
        try:
            with socket.create_connection((host, port), timeout=2):
                unexpected.append(f"{host}:{port}")
        except (OSError, TimeoutError, socket.gaierror):
            print(f"PASS {role} cannot connect directly to {host}:{port}", flush=True)

    if unexpected:
        print(
            f"FAIL {role} bypassed its internal-only network to: {', '.join(unexpected)}",
            file=sys.stderr,
        )
        raise SystemExit(1)


if __name__ == "__main__":
    main()
