#!/usr/bin/env python3
"""Verify the fixed runtime OCI graph; prepare or publish only that reviewed graph."""
import argparse
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import tempfile
from datetime import datetime, timezone

ROOT = Path(__file__).resolve().parents[2]
REPOSITORY = 'ghcr.io/openparrotai/openparrot-dotnet-runtime-base'
INDEX_TYPE = 'application/vnd.oci.image.index.v1+json'
MANIFEST_TYPE = 'application/vnd.oci.image.manifest.v1+json'
DIGEST = re.compile(r'sha256:[a-f0-9]{64}')
LOCK_PATH = ROOT / 'docker/runtime-base/package.lock.json'
ASSETS = frozenset(
    ['runtime-base-' + arch + suffix for arch in ('amd64', 'arm64')
     for suffix in ('.cdx.json', '.trivy.json', '.probe.json')]
    + ['runtime-base-corresponding-source.json', 'runtime-base-corresponding-sources.tar.gz',
       'runtime-base-license-supplement.json', 'runtime-base-os-license-materials.tar.gz',
       'trivy-db-metadata.json'])


def sha(data):
    return 'sha256:' + hashlib.sha256(data).hexdigest()


def json_bytes(value):
    return json.dumps(value, separators=(',', ':')).encode()


def regular(path, limit=None):
    path = Path(path).absolute()
    if any(p.is_symlink() for p in (path, *path.parents)) or not path.is_file():
        raise ValueError('A regular file without symlink parents is required')
    if limit is not None and path.stat().st_size > limit:
        raise ValueError('File exceeds verification bound')
    return path


def file_sha(path):
    with regular(path).open('rb') as stream:
        return 'sha256:' + hashlib.file_digest(stream, 'sha256').hexdigest()


def load_lock(path=LOCK_PATH):
    value = json.loads(regular(path, 32768).read_bytes())
    if (value.get('schema') != 1 or value.get('repository') != REPOSITORY
            or set(value.get('platforms', {})) != {'amd64', 'arm64'}):
        raise ValueError('Unexpected runtime package lock')
    for record in value['platforms'].values():
        if (not DIGEST.fullmatch(record.get('manifest_digest', ''))
                or not DIGEST.fullmatch(record.get('config_digest', ''))
                or type(record.get('manifest_size')) is not int or record['manifest_size'] <= 0):
            raise ValueError('Invalid locked platform identity')
    if sha(index_bytes(value)) != value.get('index_digest'):
        raise ValueError('Locked index differs from its platform descriptors')
    return value


def index_bytes(lock):
    return json_bytes({'schemaVersion': 2, 'mediaType': INDEX_TYPE, 'manifests': [
        {'mediaType': MANIFEST_TYPE, 'digest': lock['platforms'][arch]['manifest_digest'],
         'size': lock['platforms'][arch]['manifest_size'], 'platform': {'architecture': arch, 'os': 'linux'}}
        for arch in ('amd64', 'arm64')]})


def recipe(lock, context=ROOT / 'docker/runtime-base'):
    expected = {'Dockerfile', 'repair.sh', 'checksums.amd64', 'checksums.arm64', 'inputs.lock.json'}
    if set(lock.get('recipe_sha256', {})) != expected:
        raise ValueError('Exact reviewed recipe files required')
    for name, digest in lock['recipe_sha256'].items():
        if file_sha(Path(context) / name) != 'sha256:' + digest:
            raise ValueError('Runtime recipe differs: ' + name)


def graph(read, arch, lock):
    """Read only the locked platform graph, verifying every referenced byte."""
    if arch not in lock['platforms']:
        raise ValueError('Unsupported runtime architecture')
    expected = lock['platforms'][arch]
    blobs = {}

    def blob(digest, size=None):
        if not DIGEST.fullmatch(str(digest)):
            raise ValueError('Invalid OCI descriptor digest')
        raw = read(digest)
        if sha(raw) != digest or size is not None and len(raw) != size:
            raise ValueError('OCI blob checksum or size differs')
        blobs[digest] = raw
        return raw

    manifest = json.loads(blob(expected['manifest_digest'], expected['manifest_size']))
    if (manifest.get('schemaVersion') != 2 or manifest.get('mediaType') != MANIFEST_TYPE
            or manifest.get('config', {}).get('digest') != expected['config_digest']):
        raise ValueError('Runtime manifest/configuration differs')
    configuration = json.loads(blob(expected['config_digest'], manifest['config'].get('size')))
    if configuration.get('architecture') != arch or configuration.get('os') != 'linux':
        raise ValueError('Runtime configuration platform differs')
    layers = manifest.get('layers')
    if not isinstance(layers, list) or not layers or len(layers) > 64:
        raise ValueError('Runtime layers missing or excessive')
    for layer in layers:
        if layer.get('urls') or layer.get('mediaType') != 'application/vnd.oci.image.layer.v1.tar+gzip':
            raise ValueError('External or unexpected OCI layer')
        blob(layer.get('digest'), layer.get('size'))
    return blobs


def archive_graph(path, arch, lock):
    with tarfile.open(regular(path, 2 * 1024**3)) as archive:
        members = archive.getmembers()
        if len(members) > 512 or len({m.name for m in members}) != len(members):
            raise ValueError('Duplicate or excessive OCI archive members')
        for member in members:
            if (not member.isfile() and not member.isdir() or member.size > 1024**3
                    or not re.fullmatch(r'(?:oci-layout|index.json|blobs/?|blobs/sha256/?|blobs/sha256/[a-f0-9]{64})', member.name)):
                raise ValueError('Unsafe OCI archive member')
        names = {m.name: m for m in members if m.isfile()}
        layout = json.load(archive.extractfile(names['oci-layout']))
        if layout != {'imageLayoutVersion': '1.0.0'}:
            raise ValueError('Unexpected OCI layout version')
        def read(digest):
            name = 'blobs/sha256/' + digest.split(':')[1]
            if name not in names:
                raise ValueError('Locked OCI blob missing')
            return archive.extractfile(names[name]).read()
        return graph(read, arch, lock)


def stage_archives(archives, destination, lock):
    """Assemble the reviewed compact index without rewriting any image blob."""
    if set(archives) != {'amd64', 'arm64'} or any(len(v) != 2 for v in archives.values()):
        raise ValueError('Two independently built archives per platform are required')
    blobs = {}
    for arch, repeats in archives.items():
        if regular(repeats[0]).samefile(regular(repeats[1])):
            raise ValueError('Two distinct build archive files are required per platform')
        first, second = [archive_graph(p, arch, lock) for p in repeats]
        if first != second:
            raise ValueError('Repeated runtime graphs differ')
        for digest, raw in first.items():
            if digest in blobs and blobs[digest] != raw:
                raise ValueError('Conflicting shared OCI blob')
            blobs[digest] = raw
    raw = index_bytes(lock)
    blobs[lock['index_digest']] = raw
    destination = Path(destination).absolute()
    if destination.exists() or any(p.is_symlink() for p in destination.parents):
        raise ValueError('Use a new regular OCI layout directory')
    destination.mkdir()
    (destination / 'blobs/sha256').mkdir(parents=True)
    for digest, content in blobs.items():
        (destination / 'blobs/sha256' / digest.split(':')[1]).write_bytes(content)
    (destination / 'oci-layout').write_bytes(json_bytes({'imageLayoutVersion': '1.0.0'}))
    (destination / 'index.json').write_bytes(json_bytes({'schemaVersion': 2, 'mediaType': INDEX_TYPE,
        'manifests': [{'mediaType': INDEX_TYPE, 'digest': lock['index_digest'], 'size': len(raw),
                       'annotations': {'org.opencontainers.image.ref.name': 'runtime-base'}}]}))
    return verify_layout(destination, lock)


def verify_layout(layout, lock):
    layout = Path(layout).absolute()
    if not layout.is_dir() or any(p.is_symlink() for p in (layout, *layout.parents)):
        raise ValueError('Regular OCI layout directory required')
    if json.loads(regular(layout / 'oci-layout', 4096).read_bytes()) != {'imageLayoutVersion': '1.0.0'}:
        raise ValueError('Unexpected OCI layout version')
    wrapper = json.loads(regular(layout / 'index.json', 32768).read_bytes())
    expected = {'mediaType': INDEX_TYPE, 'digest': lock['index_digest'], 'size': len(index_bytes(lock)),
                'annotations': {'org.opencontainers.image.ref.name': 'runtime-base'}}
    if wrapper != {'schemaVersion': 2, 'mediaType': INDEX_TYPE, 'manifests': [expected]}:
        raise ValueError('OCI layout must name only the reviewed index')
    def read(digest):
        return regular(layout / 'blobs/sha256' / digest.split(':')[1], 1024**3).read_bytes()
    if read(lock['index_digest']) != index_bytes(lock):
        raise ValueError('OCI index bytes differ')
    blobs = {lock['index_digest']: index_bytes(lock)}
    for arch in ('amd64', 'arm64'):
        blobs.update(graph(read, arch, lock))
    entries = list(layout.rglob('*'))
    if any(p.is_symlink() for p in entries):
        raise ValueError('OCI layout must not contain symlinks')
    if {str(p.relative_to(layout)) for p in entries if p.is_dir()} != {'blobs', 'blobs/sha256'}:
        raise ValueError('Unreviewed OCI directories present')
    files = {str(p.relative_to(layout)) for p in entries if not p.is_dir()}
    allowed = {'oci-layout', 'index.json'} | {'blobs/sha256/' + d.split(':')[1] for d in blobs}
    if files != allowed:
        raise ValueError('Unreviewed OCI files or blobs present')
    return {'index_digest': lock['index_digest'], 'blobs': len(blobs),
            'platforms': {arch: row['manifest_digest'] for arch, row in lock['platforms'].items()}}


def scan_input(layout, arch, destination, lock):
    # Some Trivy versions select the first descriptor of a nested OCI index
    # despite --platform. Give the scanner exactly one already verified graph.
    verify_layout(layout, lock)
    if arch not in ('amd64', 'arm64'):
        raise ValueError('Unsupported scan architecture')
    def read(digest):
        return regular(Path(layout) / 'blobs/sha256' / digest.split(':')[1]).read_bytes()
    blobs = graph(read, arch, lock)
    destination = Path(destination).absolute()
    if destination.exists() or any(p.is_symlink() for p in destination.parents):
        raise ValueError('Use a new scan input directory')
    (destination / 'blobs/sha256').mkdir(parents=True)
    for digest, raw in blobs.items():
        (destination / 'blobs/sha256' / digest.split(':')[1]).write_bytes(raw)
    record = lock['platforms'][arch]
    (destination / 'oci-layout').write_bytes(json_bytes({'imageLayoutVersion': '1.0.0'}))
    (destination / 'index.json').write_bytes(json_bytes({'schemaVersion': 2, 'mediaType': INDEX_TYPE,
        'manifests': [{'mediaType': MANIFEST_TYPE, 'digest': record['manifest_digest'],
            'size': record['manifest_size'], 'platform': {'architecture': arch, 'os': 'linux'}}]}))
    return {'architecture': arch, 'config_digest': record['config_digest']}


def validate_native_daemon(info):
    """Recognize the existing nested rootless daemon, not its outer VM hostname."""
    if not isinstance(info, dict):
        raise ValueError('Native Docker metadata must be an object')
    status = {
        'nested_container_hostname': bool(re.fullmatch(r'[a-f0-9]{12}', str(info.get('Name', '')))),
        'native_amd64': info.get('Architecture') in ('x86_64', 'amd64'),
        'linux': info.get('OSType') == 'linux',
        'ubuntu_guest_kernel': bool(re.fullmatch(r'[0-9][A-Za-z0-9._+\-]{1,127}-generic', str(info.get('KernelVersion', '')))),
        'rootless': 'name=rootless' in (info.get('SecurityOptions') or []),
        'rootless_data_directory': info.get('DockerRootDir') == '/home/rootless/.local/share/docker',
        'containerd_image_store': ['driver-type', 'io.containerd.snapshotter.v1'] in (info.get('DriverStatus') or []),
        'eight_cpus': info.get('NCPU') == 8,
        'guest_memory_limit': type(info.get('MemTotal')) is int and 10 * 1024**3 <= info['MemTotal'] <= 14 * 1024**3,
    }
    print(json.dumps({'native_builder_preflight': status}), flush=True)
    if not all(status.values()):
        raise ValueError('Native build requires the reviewed disposable rootless AMD64 CI guest')
    return status


def validate_native_builder(output):
    drivers = re.findall(r'^Driver:[ \t]+([^\s]+)[ \t]*$', output, re.M)
    declared = re.findall(r'^\s*OCI exporter:[ \t]+(true|false)[ \t]*$', output, re.M)
    versions = re.findall(r'^BuildKit version:[ \t]+([A-Za-z0-9.+_-]{1,64})[ \t]*$', output, re.M)
    status = {'docker_driver': drivers == ['docker'],
              'declared_oci_exporter': declared[0] == 'true' if len(declared) == 1 else None,
              'buildkit_version': versions[0] if len(versions) == 1 else None}
    print(json.dumps({'native_builder_capabilities': status}), flush=True)
    if not status['docker_driver'] or declared == ['false'] or len(declared) > 1:
        raise ValueError('Selected native Docker builder does not support the required OCI export')
    return status


def verify_export_probe(path):
    """Validate a tiny scratch COPY export without executing the probe image."""
    payload = b'OpenParrot isolated native OCI export probe\n'
    with tarfile.open(regular(path, 1024**2)) as archive:
        members = archive.getmembers()
        if (len(members) > 32 or len({m.name for m in members}) != len(members)
                or any(not m.isfile() and not m.isdir() or m.size > 65536 for m in members)):
            raise ValueError('Invalid bounded OCI export probe')
        files = {m.name: m for m in members if m.isfile()}
        def read(digest):
            if not DIGEST.fullmatch(str(digest)):
                raise ValueError('Invalid probe descriptor')
            raw = archive.extractfile(files['blobs/sha256/' + digest.split(':')[1]]).read()
            if sha(raw) != digest:
                raise ValueError('Probe descriptor checksum differs')
            return raw
        index = json.load(archive.extractfile(files['index.json']))
        for _ in range(3):
            if index.get('schemaVersion') != 2 or len(index.get('manifests', [])) != 1:
                raise ValueError('Probe must contain one platform')
            descriptor = index['manifests'][0]
            raw = read(descriptor.get('digest'))
            if descriptor.get('size') != len(raw):
                raise ValueError('Probe descriptor size differs')
            if descriptor.get('mediaType') == MANIFEST_TYPE:
                manifest = json.loads(raw)
                record = {'manifest_digest': descriptor['digest'], 'manifest_size': len(raw),
                          'config_digest': manifest.get('config', {}).get('digest')}
                break
            if descriptor.get('mediaType') != INDEX_TYPE:
                raise ValueError('Unexpected probe descriptor type')
            index = json.loads(raw)
        else:
            raise ValueError('Excessive probe index nesting')
    blobs = archive_graph(path, 'amd64', {'platforms': {'amd64': record}})
    if len(manifest['layers']) != 1:
        raise ValueError('Probe must contain exactly one COPY layer')
    with gzip.GzipFile(fileobj=io.BytesIO(blobs[manifest['layers'][0]['digest']])) as compressed:
        content = compressed.read(65537)
    if len(content) > 65536:
        raise ValueError('Probe layer exceeds fixed bound')
    with tarfile.open(fileobj=io.BytesIO(content), mode='r:') as layer:
        members = layer.getmembers()
        if (len(members) != 1 or not members[0].isfile() or members[0].name != 'probe.txt'
                or members[0].size != len(payload) or layer.extractfile(members[0]).read() != payload):
            raise ValueError('Probe payload differs')
    return {'manifest_digest': record['manifest_digest'], 'config_digest': record['config_digest'],
            'payload_verified': True, 'probe_executed': False}


def native_build(revision, output, run=subprocess.run):
    """Two native AMD64 builds, restricted to the existing disposable CI guest."""
    lock = load_lock(); recipe(lock)
    if not re.fullmatch(r'[a-f0-9]{40}', revision):
        raise ValueError('Full source revision required')
    def command(args, **kwargs):
        result = run(args, cwd=ROOT, capture_output=True, text=True, timeout=kwargs.pop('timeout', 120), **kwargs)
        if result.returncode:
            raise RuntimeError('Runtime build prerequisite or command failed')
        return result.stdout
    if command(['git', 'rev-parse', 'HEAD']).strip() != revision or command(['git', 'status', '--porcelain', '--untracked-files=no']).strip():
        raise ValueError('Exact clean source revision required')
    info = json.loads(command(['docker', 'info', '--format', '{{json .}}']))
    validate_native_daemon(info)
    validate_native_builder(command(['docker', 'buildx', 'inspect']))
    output = Path(output).absolute(); output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory() as config:
        Path(config, 'config.json').write_text('{"auths":{}}')
        context = Path(config, 'probe'); context.mkdir()
        (context / 'Dockerfile').write_text('FROM scratch\nCOPY probe.txt /probe.txt\n')
        (context / 'probe.txt').write_bytes(b'OpenParrot isolated native OCI export probe\n')
        target = output / 'oci-export-probe.tar'
        args = ['docker', '--config', config, 'buildx', 'build', '--platform', 'linux/amd64',
                '--network=none', '--no-cache', '--provenance=false', '--sbom=false', '--output',
                f'type=oci,dest={target},oci-mediatypes=true,unpack=false', str(context)]
        with (output / 'oci-export-probe.build.log').open('x') as log:
            probe = run(args, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, text=True, timeout=180)
        if probe.returncode:
            raise RuntimeError('OCI export probe failed before runtime builds; inspect retained probe log')
        proof = verify_export_probe(target)
        (output / 'oci-export-probe.json').write_text(json.dumps(proof, indent=2) + '\n')
        print(json.dumps({'oci_export_probe': proof}), flush=True)
        from prepare_runtime_encoder import build as build_encoder
        from runtime_encoding import canonicalize
        encoder = build_encoder(output / 'encoder-tool')
        encodings = []
        for number in (1, 2):
            target = output / f'amd64-{number}.raw.tar'
            args = ['docker', '--config', config, 'buildx', 'build', '--platform', 'linux/amd64', '--no-cache',
                '--build-arg', 'SOURCE_DATE_EPOCH=1794096000', '--provenance=false', '--sbom=false',
                '--metadata-file', str(output / f'amd64-{number}.metadata.json'), '--output',
                f'type=oci,dest={target},oci-mediatypes=true,unpack=false,rewrite-timestamp=true', 'docker/runtime-base']
            with (output / f'amd64-{number}.build.log').open('x') as log:
                result = run(args, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, text=True, timeout=3600)
            if result.returncode:
                raise RuntimeError('Native base build failed; inspect retained build log')
            encoding = canonicalize(target, output / f'amd64-{number}.tar', encoder, lock)
            encodings.append(encoding)
            (output / f'amd64-{number}.encoding.json').write_text(json.dumps(encoding, indent=2) + '\n')
            print(json.dumps({'native_encoding': encoding}), flush=True)
        if encodings[0]['raw_manifest_digest'] != encodings[1]['raw_manifest_digest']:
            raise ValueError('Independent raw native OCI graphs differ')
    result = {'source_revision': revision, 'native_architecture': 'amd64', 'builds': 2,
              'manifest_digest': lock['platforms']['amd64']['manifest_digest'],
              'config_digest': lock['platforms']['amd64']['config_digest'],
              'encoding': encodings, 'raw_archives_preserved': True, 'published': False}
    (output / 'native-result.json').write_text(json.dumps(result, indent=2) + '\n')
    return result


def waived_ids(component, path=ROOT / 'security/vulnerability-waivers.json'):
    """Return active, policy-valid vulnerability IDs waived for one image component."""
    if not path.is_file():
        return set()
    document = json.loads(regular(path, 262144).read_bytes())
    if document.get('version') != 1 or not isinstance(document.get('waivers'), list):
        raise ValueError('Invalid vulnerability waiver policy')
    today = datetime.now(timezone.utc).date()
    required = {'id', 'component', 'owner', 'rationale', 'compensatingControls', 'createdAt', 'expiresAt'}
    ids = set()
    for waiver in document['waivers']:
        if not isinstance(waiver, dict) or set(waiver) != required:
            raise ValueError('Invalid vulnerability waiver entry')
        created = datetime.fromisoformat(waiver['createdAt']).date()
        expires = datetime.fromisoformat(waiver['expiresAt']).date()
        if expires < today or expires < created or (expires - created).days > 30:
            raise ValueError('Expired or invalid vulnerability waiver window')
        if waiver['component'] == component.lower():
            ids.add(waiver['id'].upper())
    return ids


def validate_assets(assets, lock):
    """Require actual scan inventories and probe records, not success flags alone."""
    assets = Path(assets).absolute()
    files = {p.name for p in assets.iterdir()}
    if files - {'candidate.json'} != ASSETS:
        raise ValueError('Exact runtime evidence files required')
    result = {}
    for name in sorted(ASSETS):
        path = regular(assets / name, 1024**3)
        if not path.stat().st_size:
            raise ValueError('Empty runtime evidence file')
        result[name] = {'sha256': file_sha(path), 'bytes': path.stat().st_size}
    def current_timestamp(value):
        if not isinstance(value, str):
            raise ValueError('Current timestamped scan evidence required')
        instant = datetime.fromisoformat(value.replace('Z', '+00:00'))
        if instant.tzinfo is None or not -300 <= (datetime.now(timezone.utc) - instant).total_seconds() <= 86400:
            raise ValueError('Runtime scan or vulnerability database is stale')
    current_timestamp(json.loads((assets / 'trivy-db-metadata.json').read_bytes()).get('UpdatedAt'))
    for arch in ('amd64', 'arm64'):
        report = json.loads((assets / f'runtime-base-{arch}.trivy.json').read_bytes())
        current_timestamp(report.get('CreatedAt'))
        if (report.get('ArtifactType') != 'container_image'
                or report.get('Metadata', {}).get('ImageID') != lock['platforms'][arch]['config_digest']
                or not isinstance(report.get('Results'), list) or not report['Results']):
            raise ValueError('Scan must identify the exact runtime configuration')
        packages = {}
        waived = waived_ids(REPOSITORY)
        for item in report['Results']:
            if not isinstance(item, dict):
                raise ValueError('Malformed runtime scan result')
            findings = item.get('Vulnerabilities') or []
            if not isinstance(findings, list) or any(not isinstance(v, dict)
                    or not isinstance(v.get('Severity'), str) for v in findings):
                raise ValueError('Malformed runtime vulnerability findings')
            if any(v['Severity'] in ('HIGH', 'CRITICAL')
                    and str(v.get('VulnerabilityID', '')).upper() not in waived for v in findings):
                raise ValueError('Runtime scan contains High/Critical findings')
            if item.get('Class') == 'os-pkgs':
                for package in item.get('Packages', []):
                    identity = package.get('ID')
                    if not isinstance(identity, str) or identity in packages:
                        raise ValueError('Duplicate or missing scanned OS package identity')
                    packages[identity] = package
        sbom = json.loads((assets / f'runtime-base-{arch}.cdx.json').read_bytes())
        components = [c for c in sbom.get('components', []) if str(c.get('purl', '')).startswith('pkg:deb/ubuntu/')]
        if sbom.get('bomFormat') != 'CycloneDX' or len(packages) != 97 or len(components) != 97:
            raise ValueError('Complete 97-package runtime scan/SBOM required')
        from os_license_evidence import package_identity
        seen = set()
        for component in components:
            purl = component.get('purl', '')
            name, full_version, architecture = package_identity(purl)
            identity = name + '@' + full_version
            package = packages.get(identity)
            if (identity in seen or not package or package.get('Name') != name
                    or component.get('name') != name or component.get('version') != full_version
                    or architecture not in (arch, 'all') or package.get('Arch') != architecture
                    or (package.get('Identifier') or {}).get('PURL') != purl):
                raise ValueError('Runtime original scan/SBOM package identity differs')
            epoch, release = package.get('Epoch', 0), package.get('Release')
            if (type(epoch) is not int or not 0 <= epoch <= 2147483647
                    or not isinstance(package.get('Version'), str) or not package['Version']
                    or release is not None and (not isinstance(release, str) or not release)):
                raise ValueError('Malformed runtime package version fields')
            scanned_version = (str(epoch) + ':' if epoch else '') + package['Version'] + ('-' + release if release else '')
            if scanned_version != full_version:
                raise ValueError('Runtime scan epoch/version/revision differs')
            seen.add(identity)
        if seen != set(packages):
            raise ValueError('Runtime original scan/SBOM package set differs')
        probe = json.loads((assets / f'runtime-base-{arch}.probe.json').read_bytes())
        if probe != {'architecture': arch, 'config_digest': lock['platforms'][arch]['config_digest'],
                     'uid': 1654, 'runtime': '10.0.16', 'aspnet': '10.0.16',
                     'apt': '2.8.4ubuntu0.1', 'libapt-pkg6.0t64': '2.8.4ubuntu0.1',
                     'executed': True, 'network': 'none', 'read_only': True, 'capabilities': 'none'}:
            raise ValueError('Executed runtime probe differs')
    verify_source_materials(assets)
    return result


def verify_source_materials(assets):
    """Re-run exact notice/source checks from the shipped archive, offline."""
    import check_image_sources
    import package_image_sources
    assets = Path(assets)
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory).resolve()
        cache, checked = root / 'cache', root / 'checked'
        cache.mkdir(); checked.mkdir()
        with tarfile.open(regular(assets / 'runtime-base-corresponding-sources.tar.gz', 1024**3)) as archive:
            members = archive.getmembers()
            if (not members or len(members) > 1024 or len({m.name for m in members}) != len(members)
                    or any(not m.isfile() or not re.fullmatch(r'corresponding-source/[A-Za-z0-9][A-Za-z0-9._+~\-]{0,199}', m.name)
                           or not 0 <= m.size <= 256 * 1024**2 for m in members)
                    or sum(m.size for m in members) > 1024**3):
                raise ValueError('Unsafe or excessive corresponding-source archive')
            named = {m.name.removeprefix('corresponding-source/'): m for m in members}
            metadata_member = named.pop('SOURCE-MANIFEST.json', None)
            if metadata_member is None or metadata_member.size > 4_000_000:
                raise ValueError('Corresponding-source manifest missing or excessive')
            metadata = json.load(archive.extractfile(metadata_member))
            if metadata.get('schema') != 1 or set(metadata.get('files', {})) != set(named):
                raise ValueError('Corresponding-source inventory differs')
            receipt_name = 'runtime-base-corresponding-source.json'
            if metadata.get('receipts') != {receipt_name: json.loads((assets / receipt_name).read_bytes())}:
                raise ValueError('Corresponding-source receipt differs')
            for name, member in named.items():
                expected = metadata['files'][name]
                if not re.fullmatch(r'[a-f0-9]{64}', str(expected)):
                    raise ValueError('Invalid corresponding-source checksum')
                with archive.extractfile(member) as source, (cache / name).open('xb') as target:
                    digest = hashlib.sha256()
                    while chunk := source.read(1024 * 1024):
                        digest.update(chunk); target.write(chunk)
                if digest.hexdigest() != expected:
                    raise ValueError('Shipped source file differs')
        for arch in ('amd64', 'arm64'):
            name = f'runtime-base-{arch}.cdx.json'
            (checked / name).write_bytes((assets / name).read_bytes())
        review = ROOT / 'third-party/container-sources.json'
        check_image_sources.check('runtime-base', checked, review, cache, offline=True)
        package_image_sources.package(checked, cache, review, 'runtime-base')
        for name in ('runtime-base-corresponding-source.json', 'runtime-base-license-supplement.json',
                     'runtime-base-os-license-materials.tar.gz', 'runtime-base-corresponding-sources.tar.gz'):
            if file_sha(checked / name) != file_sha(assets / name):
                raise ValueError('Revalidated license/source material differs')


def seal(layout, assets, revision, lock):
    if not re.fullmatch(r'[a-f0-9]{40}', revision):
        raise ValueError('Full reviewed source revision required')
    recipe(lock); graph_result = verify_layout(layout, lock)
    evidence = validate_assets(assets, lock)
    candidate = {'schema': 1, 'repository': REPOSITORY, 'source_revision': revision,
                 'index_digest': lock['index_digest'], 'graph': graph_result, 'assets': evidence,
                 'package_lock_sha256': file_sha(LOCK_PATH), 'published': False}
    path = Path(assets) / 'candidate.json'
    from os_license_evidence import immutable_file
    immutable_file(path, json.dumps(candidate, sort_keys=True, indent=2).encode() + b'\n')
    return plan(layout, assets, lock)


def evidence_manifest(assets, lock):
    """Bind all accompanying files to an immutable artifact in the same package."""
    layers = []
    for name in sorted(ASSETS | {'candidate.json'}):
        path = regular(Path(assets) / name, 1024**3)
        layers.append({'mediaType': 'application/gzip' if name.endswith('.tar.gz') else 'application/json',
                       'digest': file_sha(path), 'size': path.stat().st_size,
                       'annotations': {'org.opencontainers.image.title': name}})
    return json_bytes({'schemaVersion': 2, 'mediaType': MANIFEST_TYPE,
        'artifactType': 'application/vnd.openparrot.runtime-base.evidence.v1+json',
        'config': {'mediaType': 'application/vnd.oci.empty.v1+json', 'digest': sha(b'{}'), 'size': 2},
        'layers': layers, 'annotations': {'org.openparrot.runtime-base.index': lock['index_digest']}})


def stage_evidence(assets, destination, lock):
    manifest = evidence_manifest(assets, lock)
    digest = sha(manifest)
    destination = Path(destination)
    (destination / 'blobs/sha256').mkdir(parents=True, exist_ok=False)
    (destination / 'blobs/sha256' / digest.split(':')[1]).write_bytes(manifest)
    (destination / 'blobs/sha256' / sha(b'{}').split(':')[1]).write_bytes(b'{}')
    for layer in json.loads(manifest)['layers']:
        target = destination / 'blobs/sha256' / layer['digest'].split(':')[1]
        if not target.exists():
            shutil.copyfile(regular(Path(assets) / layer['annotations']['org.opencontainers.image.title']), target)
        if file_sha(target) != layer['digest']:
            raise ValueError('Evidence changed during OCI artifact staging')
    (destination / 'oci-layout').write_bytes(json_bytes({'imageLayoutVersion': '1.0.0'}))
    (destination / 'index.json').write_bytes(json_bytes({'schemaVersion': 2, 'mediaType': INDEX_TYPE,
        'manifests': [{'mediaType': MANIFEST_TYPE, 'digest': digest, 'size': len(manifest),
                      'annotations': {'org.opencontainers.image.ref.name': 'runtime-base-evidence'}}]}))
    return digest


def plan(layout, assets, lock, expected_candidate=None):
    """Offline only: no credential lookup, registry request or subprocess."""
    path = regular(Path(assets) / 'candidate.json', 131072)
    candidate_sha = file_sha(path)
    if expected_candidate is not None and candidate_sha != expected_candidate:
        raise ValueError('Candidate differs from explicitly reviewed SHA-256')
    candidate = json.loads(path.read_bytes())
    if (candidate.get('schema') != 1 or candidate.get('repository') != REPOSITORY
            or not re.fullmatch(r'[a-f0-9]{40}', candidate.get('source_revision', ''))
            or candidate.get('index_digest') != lock['index_digest']
            or candidate.get('package_lock_sha256') != file_sha(LOCK_PATH)
            or candidate.get('published') is not False):
        raise ValueError('Candidate identity differs from reviewed lock')
    recipe(lock)
    if verify_layout(layout, lock) != candidate.get('graph') or validate_assets(assets, lock) != candidate.get('assets'):
        raise ValueError('Candidate artifacts changed')
    return {'repository': REPOSITORY, 'reference': REPOSITORY + '@' + lock['index_digest'],
            'candidate_sha256': candidate_sha, 'platforms': candidate['graph']['platforms'],
            'asset_count': len(candidate['assets']), 'credentials_read': False,
            'evidence_reference': REPOSITORY + '@' + sha(evidence_manifest(assets, lock)),
            'network_used': False, 'published': False}


class MissingManifest(Exception):
    pass


class Registry:
    def __init__(self, config, run=subprocess.run):
        config = regular(config, 16384)
        if config.stat().st_uid != os.getuid() or config.stat().st_mode & 0o7777 != 0o600:
            raise ValueError('Scoped registry configuration must be owned by the caller and mode 0600')
        data = json.loads(config.read_bytes())
        if (data.get('version') != 1 or data.get('incDockerCred') is not False
                or data.get('incDockerCert') is not False or set(data.get('hosts', {})) != {'ghcr.io'}
                or set(data) != {'version', 'incDockerCred', 'incDockerCert', 'hosts'}):
            raise ValueError('Only explicitly scoped GHCR credentials are allowed')
        host = data['hosts']['ghcr.io']
        if (not isinstance(host, dict) or not set(host).issubset({'reg', 'user', 'pass'})
                or host.get('reg', 'ghcr.io') != 'ghcr.io'
                or not host.get('user') or not host.get('pass')):
            raise ValueError('Explicit GHCR login required; credential helpers and registry overrides are forbidden')
        self.run, self.env = run, {'PATH': os.environ.get('PATH', os.defpath), 'REGCTL_CONFIG': str(config)}

    def command(self, args):
        result = self.run(['regctl', *args], capture_output=True, timeout=3600, env=self.env)
        if result.returncode:
            text = result.stderr.decode(errors='replace').lower()
            if re.search(r'\b404\b', text) and ('not found' in text or 'manifest unknown' in text):
                raise MissingManifest()
            raise RuntimeError('Registry command failed; no absence or successful publication is inferred')
        return result.stdout

    def read(self, kind, digest):
        args = ['manifest', 'get', '--format', 'raw-body', REPOSITORY + '@' + digest] if kind == 'manifest' else ['blob', 'get', REPOSITORY, digest]
        return self.command(args)

    def copy(self, layout, digest):
        return self.command(['image', 'copy', '--force-recursive',
            'ocidir://' + str(Path(layout).absolute()) + '@' + digest, REPOSITORY + '@' + digest])


def remote_readback(registry, layout, lock, evidence_digest=None):
    manifest_digests = {evidence_digest} if evidence_digest else {lock['index_digest']} | {p['manifest_digest'] for p in lock['platforms'].values()}
    missing = False
    for path in sorted((Path(layout) / 'blobs/sha256').iterdir()):
        digest = 'sha256:' + path.name
        try:
            raw = registry.read('manifest' if digest in manifest_digests else 'blob', digest)
        except MissingManifest:
            missing = True
            continue
        if raw != regular(path).read_bytes():
            raise ValueError('Remote runtime content differs; refusing overwrite')
    if missing:
        raise MissingManifest()


def publish(layout, assets, lock, expected_candidate, registry):
    # A content-addressed destination writes no mutable tag and cannot replace
    # another image. Readback covers the index, both manifests and every blob.
    result = plan(layout, assets, lock, expected_candidate)
    # Make complete source/license materials readable before introducing the
    # binary image. The separate evidence digest needs no mutable referrer tag.
    with tempfile.TemporaryDirectory() as directory:
        evidence_layout = Path(directory).resolve() / 'evidence'
        evidence_digest = stage_evidence(assets, evidence_layout, lock)
        try:
            remote_readback(registry, evidence_layout, lock, evidence_digest)
        except MissingManifest:
            evidence_missing = True
        else:
            evidence_missing = False
        try:
            remote_readback(registry, layout, lock)
        except MissingManifest:
            image_missing = True
        else:
            image_missing = False
        plan(layout, assets, lock, expected_candidate)
        if evidence_missing:
            registry.copy(evidence_layout, evidence_digest)
            remote_readback(registry, evidence_layout, lock, evidence_digest)
            result['evidence_copy_performed'] = True
        else:
            result['evidence_copy_performed'] = False
        if image_missing:
            registry.copy(layout, lock['index_digest'])
            remote_readback(registry, layout, lock)
            result['registry_copy_performed'] = True
        else:
            result['registry_copy_performed'] = False
    return {**result, 'credentials_read': True, 'network_used': True,
            'published': True, 'visibility_changed': False, 'named_tags_written': False}


def product_pin_plan(lock, root=ROOT):
    """Describe exact later edits; never modify defaults or claim SDK acceptance."""
    runtime = 'mcr.microsoft.com/dotnet/aspnet:10.0@sha256:a4556ed033fa96f984bb7a8d348851cb2d36b1281dd2420070045f664fbb5f94'
    sdk = 'chainguard/dotnet-sdk:10.0.303-r2@sha256:3fb4da26165219fa601d4844f02ec061cdb1a143649a382dae48370125ee48e8'
    previous_sdk = 'mcr.microsoft.com/dotnet/sdk@sha256:bef136a371963aaa46ec97882845ef6f54dec15728bb4b128b1c2a400ffbc9b4'
    sdk_candidate = 'mcr.microsoft.com/dotnet/sdk@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e'
    previous = REPOSITORY + '@sha256:8e227bc5da6d5e220b6fdc48bb32a795cab6e958ee0d521f47189b58852dbae0'
    target = REPOSITORY + '@' + lock['index_digest']
    sources = {'original': runtime, 'applied': target}
    if previous != target:
        sources['previous'] = previous
    paths = {'docker/Dockerfile.service': 1, 'docker/image-specs.sh': 9,
             **{'services/OpenParrot.' + name + '/Dockerfile': 1 for name in ('Connect', 'Route', 'Session')},
             'docker/tests/build-and-transfer-production-images.test.sh': 1}
    edits, states, sdk_pins = [], set(), set()
    for name, count in paths.items():
        text = regular(Path(root) / name, 1024**2).read_text()
        matches = [state for state, reference in sources.items() if text.count(reference) == count]
        if len(matches) != 1 or any(text.count(reference) for state, reference in sources.items()
                                    if state != matches[0]):
            raise ValueError('Product pins are partial or differ from reviewed identities')
        state = matches[0]
        states.add(state)
        if state != 'applied':
            edits.append({'path': name, 'old': sources[state], 'new': target, 'occurrences': count})
        if name.endswith('Dockerfile') or name == 'docker/Dockerfile.service':
            allowed_sdks = (sdk,) if state == 'original' else (previous_sdk, sdk_candidate)
            matching_sdks = [pin for pin in (sdk, previous_sdk, sdk_candidate) if pin in text]
            if len(matching_sdks) != 1 or matching_sdks[0] not in allowed_sdks or text.count(matching_sdks[0]) != 1:
                raise ValueError('SDK pin differs from the reviewed runtime/SDK pair')
            selected_sdk = matching_sdks[0]
            sdk_pins.add(selected_sdk)
            if selected_sdk != sdk_candidate:
                edits.append({'path': name, 'old': selected_sdk, 'new': sdk_candidate, 'occurrences': 1})
    if len(states) != 1 or len(sdk_pins) != 1:
        raise ValueError('Mixed original, previous and applied product pins are forbidden')
    return {'applied': not edits, 'edits': edits, 'runtime_anonymous_pull_required': True,
            'sdk_candidate_requires_fresh_security_and_product_acceptance': True,
            'existing_base_recipe_scan_findings_remain_visible': True}


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='command', required=True)
    native = commands.add_parser('build-native')
    native.add_argument('--revision', required=True)
    native.add_argument('--output', type=Path, required=True)
    stage = commands.add_parser('stage')
    stage.add_argument('--amd64-repeat', nargs=2, required=True, type=Path)
    stage.add_argument('--arm64-repeat', nargs=2, required=True, type=Path)
    stage.add_argument('--output', required=True, type=Path)
    commands.add_parser('pin-plan')
    scan = commands.add_parser('scan-input')
    scan.add_argument('--layout', required=True, type=Path)
    scan.add_argument('--architecture', required=True, choices=('amd64', 'arm64'))
    scan.add_argument('--output', required=True, type=Path)
    for name in ('seal', 'plan', 'publish'):
        action = commands.add_parser(name)
        action.add_argument('--layout', required=True, type=Path)
        action.add_argument('--assets', required=True, type=Path)
        if name == 'seal': action.add_argument('--revision', required=True)
        if name == 'publish':
            action.add_argument('--expected-candidate-sha256', required=True)
            action.add_argument('--auth-file', required=True, type=Path)
    args = parser.parse_args()
    if args.command == 'build-native':
        print(json.dumps(native_build(args.revision, args.output)))
    elif args.command == 'stage':
        print(json.dumps(stage_archives({'amd64': args.amd64_repeat, 'arm64': args.arm64_repeat}, args.output, load_lock())))
    elif args.command == 'seal':
        print(json.dumps(seal(args.layout, args.assets, args.revision, load_lock())))
    elif args.command == 'plan':
        print(json.dumps(plan(args.layout, args.assets, load_lock())))
    elif args.command == 'pin-plan':
        print(json.dumps(product_pin_plan(load_lock()), indent=2))
    elif args.command == 'scan-input':
        print(json.dumps(scan_input(args.layout, args.architecture, args.output, load_lock())))
    else:
        lock = load_lock()
        plan(args.layout, args.assets, lock, args.expected_candidate_sha256)
        print(json.dumps(publish(args.layout, args.assets, lock, args.expected_candidate_sha256, Registry(args.auth_file))))
