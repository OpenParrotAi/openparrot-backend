#!/usr/bin/env python3
"""Require every tracked Bash/sh Markdown fence to have a Fish counterpart."""

from __future__ import annotations

import re
import subprocess
import sys
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
OPENING_FENCE = re.compile(
    r"^(?P<indent>[ \t]*)(?P<marker>`{3,}|~{3,})(?P<info>.*?)[ \t]*$"
)


def tracked_markdown() -> list[Path]:
    result = subprocess.run(
        ["git", "ls-files", "-z", "--", "*.md"],
        cwd=ROOT,
        check=True,
        capture_output=True,
    )
    return [ROOT / Path(item.decode()) for item in result.stdout.split(b"\0") if item]


def parse_opening_fence(line: str) -> tuple[str, str, str] | None:
    match = OPENING_FENCE.match(line)
    if match is None:
        return None
    info = match.group("info").strip()
    language = info.split(maxsplit=1)[0].lower() if info else ""
    return match.group("indent"), match.group("marker"), language


def find_closing_fence(lines: list[str], start: int, marker: str) -> int | None:
    closing = re.compile(rf"^[ \t]*{re.escape(marker[0])}{{{len(marker)},}}[ \t]*$")
    for index in range(start, len(lines)):
        if closing.match(lines[index]):
            return index
    return None


def next_nonblank(lines: list[str], start: int) -> int | None:
    for index in range(start, len(lines)):
        if lines[index].strip():
            return index
    return None


def display_path(path: Path) -> str:
    try:
        return str(path.relative_to(ROOT))
    except ValueError:
        return str(path)


def check_markdown(path: Path) -> tuple[list[str], int]:
    lines = path.read_text(encoding="utf-8").splitlines()
    failures: list[str] = []
    source_fences = 0
    index = 0

    while index < len(lines):
        opening = parse_opening_fence(lines[index])
        if opening is None or opening[2] not in {"bash", "sh"}:
            index += 1
            continue

        indent, marker, language = opening
        source_fences += 1
        closing = find_closing_fence(lines, index + 1, marker)
        location = f"{display_path(path)}:{index + 1}"
        if closing is None:
            failures.append(f"{location}: unclosed {language} fence")
            break

        label = next_nonblank(lines, closing + 1)
        if label is None or lines[label] not in {f"{indent}Fish:", f"{indent}**Fish:**"}:
            failures.append(f"{location}: expected an immediate 'Fish:' counterpart")
            index = closing + 1
            continue

        fish_index = next_nonblank(lines, label + 1)
        fish_opening = parse_opening_fence(lines[fish_index]) if fish_index is not None else None
        if (
            fish_opening is None
            or fish_opening[0] != indent
            or fish_opening[2] != "fish"
        ):
            failures.append(f"{location}: 'Fish:' must be followed by a fish fence")
            index = label + 1
            continue

        fish_closing = find_closing_fence(lines, fish_index + 1, fish_opening[1])
        if fish_closing is None:
            failures.append(f"{display_path(path)}:{fish_index + 1}: unclosed fish fence")
            break
        index = fish_closing + 1

    return failures, source_fences


def main() -> int:
    paths = [Path(argument).resolve() for argument in sys.argv[1:]] or tracked_markdown()
    failures: list[str] = []
    source_fences = 0
    for path in paths:
        path_failures, path_source_fences = check_markdown(path)
        failures.extend(path_failures)
        source_fences += path_source_fences

    if failures:
        print("Markdown shell-pair check failed:", file=sys.stderr)
        for failure in failures:
            print(f"- {failure}", file=sys.stderr)
        return 1

    print(f"Checked {len(paths)} Markdown files and {source_fences} Bash/sh fences.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
