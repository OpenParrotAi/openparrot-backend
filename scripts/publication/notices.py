#!/usr/bin/env python3
"""Collect installed dependency license texts; fail on missing notices.

Run after restoring dependencies. This preserves upstream notices, it does not
relicense dependencies or replace a review of copyleft/source obligations.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import xml.etree.ElementTree as ET
import urllib.request
import urllib.error
import tomllib


def license_files(root):
    return sorted(p for p in root.rglob("*") if p.is_file()
                  and not p.is_symlink() and p.stat().st_size < 2000000
                  and re.search(r'(^|[-_.])(licen[cs]e|copying|notice|copyright)s?($|[-_.])', p.name, re.I)
                  and "node_modules" not in p.relative_to(root).parts[:-1])


def fetch_nuget_license(location, destination, override=None):
    """Use the package's own pinned source repository, never an unrelated MIT text."""
    metadata = {}
    for spec in location.glob('*.nuspec'):
        for entry in ET.parse(spec).iter():
            metadata[entry.tag.rsplit('}', 1)[-1]] = entry
    repository = metadata.get('repository')
    urls = []
    if override:
        urls.append(override)
    elif repository is not None:
        url = repository.get('url', '').removesuffix('.git')
        commit = repository.get('commit', '')
        match = re.fullmatch(r'https://github.com/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)', url)
        if match and re.fullmatch(r'[0-9a-f]{40}', commit):
            for filename in ('LICENSE', 'LICENSE.txt', 'LICENSE.TXT', 'LICENSE.md', 'License.md', 'COPYING', 'License.txt'):
                urls.append(f'https://raw.githubusercontent.com/{match[1]}/{commit}/{filename}')
    for url in urls:
        if not url.startswith('https://raw.githubusercontent.com/'):
            raise ValueError('License source must use the reviewed upstream GitHub source')
        try:
            with urllib.request.urlopen(url, timeout=30) as response:
                content = response.read()
        except urllib.error.HTTPError as error:
            if error.code == 404:
                continue
            raise
        if len(content) < 100 or b'<html' in content[:100].lower():
            raise ValueError('Invalid upstream license response')
        destination.mkdir(parents=True, exist_ok=True)
        (destination / 'LICENSE').write_bytes(content)
        (destination / 'SOURCE.json').write_text(json.dumps({
            'url': url, 'sha256': hashlib.sha256(content).hexdigest()}, indent=2) + '\n')
        return destination
    return destination


def collect(root, output, ecosystem, fetch_missing=False):
    root, output = Path(root).resolve(), Path(output).resolve()
    output.mkdir(parents=True, exist_ok=True)
    components = []
    missing = []
    vendor = root / 'third-party'
    overrides_path = vendor / 'upstream-licenses.json'
    overrides = json.loads(overrides_path.read_text()) if overrides_path.exists() else {}

    def add(name, version, location, expression=None):
        files = license_files(location)
        vendor_location = vendor / (name + '-' + version)
        files.extend(p for p in license_files(vendor_location) if p not in files)
        if not files:
            missing.append(name + "@" + version)
            return
        identifier = re.sub(r"[^A-Za-z0-9._-]", "_", name + "-" + version)
        directory = output / identifier
        directory.mkdir(exist_ok=True)
        hashes = {}
        for index, file in enumerate(files):
            target = f"{index}-{file.name}"
            shutil.copyfile(file, directory / target)
            hashes[target] = hashlib.sha256(file.read_bytes()).hexdigest()
        record = {"name": name, "version": version, "license": expression,
                  "notices": {identifier + "/" + n: h for n, h in hashes.items()}}
        provenance = vendor_location / 'SOURCE.json'
        if provenance.exists():
            record['provenance'] = json.loads(provenance.read_text())
        components.append(record)

    if ecosystem == "apps":
        lock = json.loads((root / "package-lock.json").read_text())
        for path, package in lock["packages"].items():
            if not path or package.get("dev") or package.get("link"):
                continue
            location = root / path
            if not location.exists() and package.get("optional"):
                continue  # Platform-specific optional dependency not distributed here.
            add(package.get("name") or path.rsplit("node_modules/", 1)[-1],
                package["version"], location, package.get("license"))
        metadata = json.loads(subprocess.check_output(
            ["cargo", "metadata", "--locked", "--format-version", "1"], cwd=root / "src-tauri"))
        # Include build/dev Rust packages too: an overinclusive notice bundle is
        # preferable to dropping a runtime transitive dependency.
        for package in metadata["packages"]:
            if package["source"] is not None:
                location = Path(package['manifest_path']).parent
                expression = package.get('license') or ''
                add(package["name"], package["version"], location, expression)
                # These unmodified registry sources accompany the binaries, so
                # recipients do not depend on an upstream link staying alive.
                if any(word in expression for word in ('MPL', 'GPL', 'CDDL', 'EPL')) and ' OR MIT' not in expression and not expression.startswith('MIT OR'):
                    source = location.parents[2] / 'cache' / location.parent.name / (location.name + '.crate')
                    lock = tomllib.loads((root/'src-tauri/Cargo.lock').read_text())
                    checksum = next(p['checksum'] for p in lock['package'] if p['name']==package['name'] and p['version']==package['version'])
                    if not source.is_file() or hashlib.sha256(source.read_bytes()).hexdigest()!=checksum:
                        raise ValueError('Missing or changed corresponding source archive: '+location.name)
                    destination=output/'corresponding-source'
                    destination.mkdir(exist_ok=True)
                    shutil.copyfile(source,destination/source.name)
        asset_manifest=vendor/'assets.json'
        if not asset_manifest.exists():
            raise ValueError('Missing bundled asset license inventory')
        for asset in json.loads(asset_manifest.read_text()):
            if asset.get('notice_review') != 'complete':
                missing.append(asset['name']+'@'+asset['version']+' bundled dependency notice review')
            add(asset['name'],asset['version'],vendor/(asset['name']+'-'+asset['version']),asset['license'])
        review_manifest=vendor/'release-reviews.json'
        if not review_manifest.exists():
            raise ValueError('Missing platform dependency review inventory')
        for name,status in json.loads(review_manifest.read_text()).items():
            if status != 'complete':
                missing.append(name+' review')
    elif ecosystem == "backend":
        cache = Path(os.environ.get("NUGET_PACKAGES", str(Path.home() / ".nuget/packages")))
        seen = set()
        for assets in (root / "services").glob("*/obj/project.assets.json"):
            if 'Tests' in assets.parts[-3]:
                continue
            data = json.loads(assets.read_text())
            for identity, package in data["libraries"].items():
                if package["type"] != "package" or identity in seen:
                    continue
                seen.add(identity)
                name, version = identity.split("/")
                location = cache / name.lower() / version.lower()
                # A THIRD-PARTY-NOTICES file alone is not the package's license.
                primary = [p for p in license_files(location) if 'license' in p.name.lower() or 'copying' in p.name.lower()]
                vendored = vendor / (name + '-' + version)
                if not primary and not license_files(vendored):
                    if fetch_missing:
                        fetch_nuget_license(location, vendored, overrides.get(identity))
                    if not license_files(vendored):
                        missing.append(identity)
                        continue
                expression = None
                for spec in location.glob('*.nuspec'):
                    for entry in ET.parse(spec).iter():
                        if entry.tag.rsplit('}', 1)[-1] == 'license':
                            expression = entry.text
                add(name, version, location, expression)
        if not seen:
            raise ValueError("Restore .NET dependencies before collecting notices")
    else:
        import importlib.metadata
        for distribution in importlib.metadata.distributions():
            name = distribution.metadata.get("Name", "unknown")
            # Build the tools release in an isolated venv so this inventory is
            # limited to the installed tool dependencies and packaging tools.
            paths = [Path(distribution.locate_file(p)) for p in (distribution.files or [])
                     if any(part.endswith('.dist-info') for part in p.parts)]
            if paths:
                info = next((p for p in paths if p.name == "METADATA"), paths[0]).parent
                add(name, distribution.version, info, distribution.metadata.get("License-Expression") or distribution.metadata.get("License"))
    (output / "dependencies.json").write_text(json.dumps(components, indent=2, sort_keys=True) + "\n")
    if missing:
        raise ValueError("Upstream license files are missing; vendor reviewed notices in third-party/: " + ", ".join(sorted(set(missing))))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ecosystem", choices=("apps", "backend", "tools"))
    parser.add_argument("--root", default=".")
    parser.add_argument("--output", default="THIRD-PARTY-LICENSES")
    parser.add_argument("--fetch-missing", action="store_true",
                        help="Fetch missing NuGet license text from the package's pinned upstream source")
    args = parser.parse_args()
    collect(args.root, args.output, args.ecosystem, args.fetch_missing)
