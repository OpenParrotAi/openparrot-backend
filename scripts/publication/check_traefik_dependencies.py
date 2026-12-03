#!/usr/bin/env python3
"""Reject retired gateway dependencies in executable build/deployment inputs."""
import argparse
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[2]
INPUT_ROOTS = ('.github', '.gitea/workflows', '.gitea/scripts', 'docker',
               'deployments', 'services', 'scripts', 'testing')
SUFFIXES = {'.yaml', '.yml', '.json', '.sh', '.py'}
RETIRED = re.compile(r'dhi\.io|traefik[-_]dhi|mirror_traefik_dhi|inspect_traefik_dhi', re.I)
SELF = 'scripts/publication/check_traefik_dependencies.py'


def violations(root):
    root = Path(root)
    found = []
    for prefix in INPUT_ROOTS:
        for path in sorted((root / prefix).rglob('*')):
            relative = path.relative_to(root)
            if any(part in {'__pycache__', 'node_modules', 'bin', 'obj', '.git'} for part in relative.parts):
                continue
            # Negative tests deliberately contain rejected references. Their
            # fixtures are data; executable Compose and workflow inputs still scan.
            if (path.name.startswith('test_') and path.suffix == '.py'
                    and any(part in {'tests', 'unit'} for part in relative.parts[:-1])):
                continue
            if relative.as_posix() == SELF:
                continue
            if path.suffix not in SUFFIXES and not path.name.startswith('Dockerfile'):
                continue
            if path.is_symlink():
                found.append(relative.as_posix() + ': symlink input is not allowed')
            elif path.is_file():
                for number, line in enumerate(path.read_text(encoding='utf-8').splitlines(), 1):
                    if RETIRED.search(line):
                        # Report locations, never potentially sensitive input text.
                        found.append(f'{relative.as_posix()}:{number}: retired gateway dependency')
    return found


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=ROOT)
    args = parser.parse_args()
    failures = violations(args.root)
    if failures:
        print('\n'.join(failures), file=sys.stderr)
        return 1
    print('Gateway dependency inputs use no retired registry or mirror.')
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
