#!/usr/bin/env python3
"""Build, verify and deliver one immutable multi-platform Traefik candidate."""
import argparse
import base64
from datetime import datetime, timezone
import gzip
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request
import urllib.error
import urllib.parse
import uuid

import runtime_base as runtime
import traefik_materials as materials

REPOSITORY = materials.REPOSITORY
ARCHES = materials.ARCHES
RECIPE = materials.RECIPE
ROOT = materials.ROOT
INDEX_TYPE = runtime.INDEX_TYPE
MANIFEST_TYPE = runtime.MANIFEST_TYPE


def command(args, log=None, env=None):
    if args[0] == 'trivy':
        env = {k: v for k, v in os.environ.items() if not k.startswith('TRIVY_')}
    result = subprocess.run(args, stdout=log or subprocess.PIPE, stderr=log or subprocess.PIPE, timeout=3600, env=env)
    if result.returncode:
        # Commands may consult credential helpers. Never echo their diagnostics.
        raise RuntimeError('Command failed: ' + args[0] + ' ' + args[1] + '; inspect the local build/scan log if present')
    return result.stdout


def put_blob(layout, raw):
    digest = runtime.sha(raw)
    path = layout / 'blobs/sha256' / digest[7:]
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists() and runtime.regular(path).read_bytes() != raw:
        raise ValueError('Conflicting OCI blob')
    path.write_bytes(raw)
    return {'digest': digest, 'size': len(raw)}


def read_blob(layout, descriptor):
    digest = descriptor.get('digest', '')
    if not runtime.DIGEST.fullmatch(digest):
        raise ValueError('Invalid OCI digest')
    raw = runtime.regular(layout / 'blobs/sha256' / digest[7:], 512 * 1024**2).read_bytes()
    if runtime.sha(raw) != digest or len(raw) != descriptor.get('size'):
        raise ValueError('OCI blob checksum or size differs')
    return raw


def import_archive(path, layout, arch):
    """Import only OCI metadata and verified blobs; never extract filesystem tar entries."""
    with tarfile.open(runtime.regular(path)) as archive:
        entries = materials.members(archive)
        for member in entries:
            if member.isfile():
                name = member.name.removeprefix('./')
                if name in {'index.json', 'oci-layout'}:
                    continue
                if not re.fullmatch(r'blobs/sha256/[a-f0-9]{64}', name):
                    raise ValueError('Unexpected OCI archive file')
                raw = archive.extractfile(member).read()
                if put_blob(layout, raw)['digest'] != 'sha256:' + name.rsplit('/', 1)[-1]:
                    raise ValueError('OCI archive blob identity differs')
        top = json.loads(archive.extractfile('index.json').read())
    descriptors = top.get('manifests', [])
    while len(descriptors) == 1 and descriptors[0].get('mediaType') == INDEX_TYPE:
        descriptors = json.loads(read_blob(layout, descriptors[0])).get('manifests', [])
    if len(descriptors) != 1 or descriptors[0].get('mediaType') != MANIFEST_TYPE:
        raise ValueError('Exactly one OCI image manifest required per architecture')
    descriptor = {k: descriptors[0][k] for k in ('mediaType', 'digest', 'size')}
    descriptor['platform'] = {'os': 'linux', 'architecture': arch}
    return descriptor


def verify_layout(layout, lock):
    layout = Path(layout)
    raw = runtime.regular(layout / 'index.json', 32768).read_bytes()
    index = json.loads(raw)
    descriptors = index.get('manifests', [])
    if (index.get('schemaVersion') != 2 or index.get('mediaType') != INDEX_TYPE
            or [d.get('platform') for d in descriptors] != [{'os': 'linux', 'architecture': a} for a in ARCHES]):
        raise ValueError('Both exact Linux platform descriptors required')
    platforms = {}
    for arch, descriptor in zip(ARCHES, descriptors):
        if descriptor.get('mediaType') != MANIFEST_TYPE:
            raise ValueError('OCI image manifest required')
        manifest = json.loads(read_blob(layout, descriptor))
        config_raw = read_blob(layout, manifest['config'])
        config = json.loads(config_raw)
        if (config.get('architecture') != arch or config.get('os') != 'linux'
                or config.get('config', {}).get('User') != '65532:10001'
                or config.get('config', {}).get('Entrypoint') != ['/usr/bin/traefik']
                or config.get('config', {}).get('Labels', {}).get('org.opencontainers.image.version') != lock['tag']):
            raise ValueError('Unexpected Traefik runtime configuration')
        diffs = []
        for layer in manifest.get('layers', []):
            payload = read_blob(layout, layer)
            if layer.get('mediaType') != 'application/vnd.oci.image.layer.v1.tar+gzip':
                raise ValueError('Expected gzip OCI layer')
            diffs.append(runtime.sha(gzip.decompress(payload)))
        if not diffs or config.get('rootfs') != {'type': 'layers', 'diff_ids': diffs}:
            raise ValueError('OCI filesystem identities differ')
        platforms[arch] = {'manifest_digest': descriptor['digest'], 'config_digest': runtime.sha(config_raw)}
    return {'index_digest': runtime.sha(raw), 'platforms': platforms}


def recipe_hashes():
    names = [RECIPE / 'Dockerfile', RECIPE / 'inputs.lock.json',
             Path(__file__), Path(__file__).with_name('traefik_materials.py'),
             ROOT / 'scripts/publication/tests/test_traefik_runtime.py']
    return {str(p.relative_to(ROOT)): runtime.file_sha(p) for p in names}


def file_inventory(directory):
    result = {}
    for path in sorted(Path(directory).rglob('*')):
        if path.is_symlink():
            raise ValueError('Candidate contains a symlink')
        if path.is_file() and path != Path(directory) / 'candidate.json':
            result[path.relative_to(directory).as_posix()] = runtime.file_sha(path)
    return result


def current(timestamp):
    created = datetime.fromisoformat(timestamp.replace('Z', '+00:00'))
    if created.tzinfo is None or not -300 <= (datetime.now(timezone.utc) - created).total_seconds() <= 86400:
        raise ValueError('Scan/probe evidence is not current (maximum 24 hours)')


def verify_reports(output, graph, lock):
    acceptance = json.loads(runtime.regular(output / 'acceptance.json', 32768).read_bytes())
    current(acceptance['created_at'])
    if acceptance.get('graph') != graph or acceptance.get('tls_mtls_reload_acme') is not True:
        raise ValueError('Both platforms require successful TLS/mTLS/reload/ACME acceptance')
    for arch in ARCHES:
        report = json.loads(runtime.regular(output / f'{arch}.trivy.json', 64 * 1024**2).read_bytes())
        sbom = json.loads(runtime.regular(output / f'{arch}.cdx.json', 64 * 1024**2).read_bytes())
        probe = json.loads(runtime.regular(output / f'{arch}.probe.json', 32768).read_bytes())
        current(report['CreatedAt'])
        current(probe['created_at'])
        if report.get('Metadata', {}).get('ImageID') != graph['platforms'][arch]['config_digest']:
            raise ValueError('Scan does not identify the exact image configuration')
        packages = {(p.get('Name'), p.get('Version'))
                    for row in report.get('Results', []) if row.get('Type') == 'gobinary'
                    for p in row.get('Packages', [])}
        if (('stdlib', lock['go_version'].removeprefix('go')) not in packages
                and ('stdlib', 'v' + lock['go_version'].removeprefix('go')) not in packages):
            raise ValueError('Scan lacks the Go standard-library inventory')
        if not any(name == 'github.com/go-jose/go-jose/v4'
                   and (m := re.fullmatch(r'v(\d+)\.(\d+)\.(\d+)', str(ver)))
                   and tuple(int(g) for g in m.groups()) >= (4, 1, 6)
                   for name, ver in packages):
            raise ValueError('Scan lacks the corrected go-jose dependency')
        if len(packages) < 350 or len(sbom.get('components', [])) < 350:
            raise ValueError('Incomplete Go dependency inventory')
        waived = runtime.waived_ids(REPOSITORY)
        if any(v.get('Severity') in {'HIGH', 'CRITICAL'}
               and str(v.get('VulnerabilityID', '')).upper() not in waived
               for row in report.get('Results', [])
               for v in row.get('Vulnerabilities', [])):
            raise ValueError('Unresolved High/Critical image findings')
        if (probe.get('config_digest') != graph['platforms'][arch]['config_digest']
                or probe.get('platform') != 'linux/' + arch
                or probe.get('user') != '65532:10001' or probe.get('ping_status') != 200
                or probe.get('version') != lock['version']):
            raise ValueError('Missing successful hardened runtime probe')


def probe(image, arch, config_digest, lock):
    hardened = ['--platform', 'linux/' + arch, '--user', '65532:10001', '--read-only',
                '--cap-drop=ALL', '--security-opt=no-new-privileges', '--pids-limit=64',
                '--memory=256m', '--cpus=1', '--tmpfs=/tmp:rw,noexec,nosuid,nodev,size=16m']
    version = command(['docker', 'run', '--rm', '--network=none', *hardened, image, 'version']).decode()
    if not re.search(r'^Version:\s+' + re.escape(lock['version']) + r'\s*$', version, re.M):
        raise ValueError('Unexpected executed Traefik version')
    name = 'opci-traefik-' + uuid.uuid4().hex[:16]
    started = False
    try:
        command(['docker', 'run', '-d', '--name', name, '--network=none', *hardened,
                 image, '--ping=true', '--ping.entrypoint=probe', '--entrypoints.probe.address=:8080',
                 '--global.checknewversion=false', '--global.sendanonymoususage=false'])
        started = True
        for attempt in range(50):
            try:
                out = command(['docker', 'exec', name, '/usr/bin/traefik', 'healthcheck',
                               '--ping', '--ping.entrypoint=probe', '--entrypoints.probe.address=:8080']).decode()
                if 'OK:' in out:
                    return {'created_at': datetime.now(timezone.utc).isoformat(), 'platform': 'linux/' + arch,
                            'config_digest': config_digest, 'user': '65532:10001',
                            'version': lock['version'], 'ping_status': 200}
            except RuntimeError:
                time.sleep(0.2)
        raise ValueError('Hardened Traefik ping failed')
    finally:
        if started:
            command(['docker', 'rm', '-f', name])


def build(output, cache, lock):
    output, cache = Path(output).resolve(), Path(cache).resolve()
    if output.exists():
        raise ValueError('Use a new candidate directory')
    output.mkdir(parents=True)
    cache.mkdir(parents=True, exist_ok=True)
    context = materials.prepare_materials(output, cache, lock)
    build_prepared(output, context, lock)


def build_prepared(output, context, lock):
    layout = output / 'layout'
    layout.mkdir()
    descriptors = []
    for arch in ARCHES:
        target = output / (arch + '.tar')
        with (output / (arch + '.build.log')).open('xb') as log:
            command(['docker', 'buildx', 'build', '--platform', 'linux/' + arch, '--network=none',
                     '--provenance=false', '--sbom=false', '--build-arg', 'SOURCE_DATE_EPOCH=' + str(lock['source_date_epoch']),
                     '--output', f'type=oci,dest={target},oci-mediatypes=true,unpack=false,rewrite-timestamp=true',
                     str(context)], log)
        descriptors.append(import_archive(target, layout, arch))
    index = runtime.json_bytes({'schemaVersion': 2, 'mediaType': INDEX_TYPE, 'manifests': descriptors})
    (layout / 'index.json').write_bytes(index)
    (layout / 'oci-layout').write_bytes(b'{"imageLayoutVersion":"1.0.0"}')
    put_blob(layout, index)
    reachable = {runtime.sha(index)}
    for descriptor in descriptors:
        reachable.add(descriptor['digest'])
        manifest = json.loads(read_blob(layout, descriptor))
        reachable.update(d['digest'] for d in [manifest['config'], *manifest['layers']])
    for path in (layout / 'blobs/sha256').iterdir():
        if 'sha256:' + path.name not in reachable:
            path.unlink()
    graph = verify_layout(layout, lock)
    return check_prepared(output, lock)


def scan_input(layout, arch, target):
    index = json.loads((layout / 'index.json').read_bytes())
    descriptor = next(d for d in index['manifests'] if d['platform']['architecture'] == arch)
    manifest = json.loads(read_blob(layout, descriptor))
    for entry in [descriptor, manifest['config'], *manifest['layers']]:
        put_blob(target, read_blob(layout, entry))
    (target / 'index.json').write_bytes(runtime.json_bytes({'schemaVersion': 2, 'mediaType': INDEX_TYPE,
                                                          'manifests': [descriptor]}))
    (target / 'oci-layout').write_bytes(b'{"imageLayoutVersion":"1.0.0"}')


def check_prepared(output, lock):
    graph = verify_layout(output / 'layout', lock)
    config_path = output / 'trivy-config.json'
    config_path.write_bytes(b'{}')
    images = {}
    for arch in ARCHES:
        report = output / (arch + '.trivy.json')
        sbom = output / (arch + '.cdx.json')
        with tempfile.TemporaryDirectory(prefix='openparrot-traefik-scan-') as directory, (output / (arch + '.scan.log')).open('wb') as log:
            target = Path(directory).resolve()
            scan_input(output / 'layout', arch, target)
            base = ['trivy', 'image', '--input', str(target), '--config', str(config_path), '--ignorefile=/dev/null',
                    '--detection-priority=comprehensive', '--skip-version-check', '--skip-java-db-update',
                    '--db-repository', 'mirror.gcr.io/aquasec/trivy-db:2',
                    '--db-repository', 'ghcr.io/aquasecurity/trivy-db:2']
            command([*base, '--scanners=vuln', '--list-all-pkgs', '--format=json', '--output', str(report)], log)
            command([*base, '--format=cyclonedx', '--output', str(sbom)], log)
        image = f'openparrot-traefik-candidate:{graph["index_digest"][7:23]}-{arch}'
        loaded = command(['docker', 'image', 'load', '--input', str(output / (arch + '.tar'))]).decode()
        config = graph['platforms'][arch]['config_digest']
        identities = re.findall(r'Loaded image ID: (sha256:[a-f0-9]{64})', loaded)
        # Classic daemons identify images by configuration, containerd daemons
        # by manifest. Both must match the exact imported platform graph.
        if len(identities) != 1 or identities[0] not in {config, graph['platforms'][arch]['manifest_digest']}:
            raise ValueError('Docker loaded an unexpected image identity')
        command(['docker', 'tag', identities[0], image])
        images[arch] = image
        (output / (arch + '.probe.json')).write_bytes(runtime.json_bytes(probe(image, arch, config, lock)))
    with (output / 'acceptance.log').open('wb') as log:
        command([sys.executable, str(ROOT / 'scripts/publication/tests/test_traefik_runtime.py'), '-v'], log,
                env={**os.environ, 'OPENPARROT_TRAEFIK_TEST_IMAGES': json.dumps(images)})
    (output / 'acceptance.json').write_bytes(runtime.json_bytes({
        'created_at': datetime.now(timezone.utc).isoformat(), 'graph': graph, 'tls_mtls_reload_acme': True}))
    verify_reports(output, graph, lock)
    candidate = {'schema': 1, 'repository': REPOSITORY, 'tag': lock['tag'], 'graph': graph,
                 'recipe': recipe_hashes(), 'files': file_inventory(output)}
    (output / 'candidate.json').write_bytes(runtime.json_bytes(candidate))
    return plan(output, lock)


def plan(output, lock, expected=None):
    output = Path(output).resolve()
    path = runtime.regular(output / 'candidate.json', 4 * 1024**2)
    digest = runtime.file_sha(path)
    if expected is not None and expected != digest:
        raise ValueError('Candidate differs from explicitly selected SHA-256')
    candidate = json.loads(path.read_bytes())
    graph = verify_layout(output / 'layout', lock)
    if (candidate.get('schema') != 1 or candidate.get('repository') != REPOSITORY
            or candidate.get('tag') != lock['tag'] or candidate.get('graph') != graph
            or candidate.get('recipe') != recipe_hashes() or candidate.get('files') != file_inventory(output)):
        raise ValueError('Candidate files or build recipe changed')
    verify_reports(output, graph, lock)
    return {'reference': REPOSITORY + '@' + graph['index_digest'], 'tag': lock['tag'],
            'candidate_sha256': digest, 'graph': graph, 'published': False}


class Registry(runtime.Registry):
    """Bounded GHCR HTTPS transport using only explicitly scoped credentials.

    Reuse the existing credential-file validation, without a global registry
    login or an additional CLI. Authentication is never forwarded to blob CDNs.
    """
    def __init__(self, config):
        super().__init__(config)
        self.credentials = json.loads(runtime.regular(config).read_bytes())['hosts']['ghcr.io']
        self.token = None
        self.opener = urllib.request.build_opener(NoRedirect())
        self.base = 'https://ghcr.io/v2/openparrotai/traefik'

    def http(self, method, url, data=None, headers=None, limit=512 * 1024**2):
        request = urllib.request.Request(url, data=data, headers=headers or {}, method=method)
        try:
            response = self.opener.open(request, timeout=600)
        except urllib.error.HTTPError as error:
            response = error
        except OSError:
            raise RuntimeError('GHCR HTTPS transport failed') from None
        with response:
            body = response.read(limit + 1)
            if len(body) > limit:
                raise ValueError('Registry response exceeds verification bound')
            return response.status, dict(response.headers), body

    def authenticate(self):
        basic = base64.b64encode((self.credentials['user'] + ':' + self.credentials['pass']).encode()).decode()
        url = 'https://ghcr.io/token?service=ghcr.io&scope=repository:openparrotai/traefik:pull,push'
        status, _, body = self.http('GET', url, headers={'Authorization': 'Basic ' + basic}, limit=1024**2)
        if status != 200:
            raise RuntimeError('GHCR authentication failed (HTTP ' + str(status) + ')')
        self.token = json.loads(body).get('token')
        if not isinstance(self.token, str) or not self.token:
            raise ValueError('GHCR did not return an authentication token')

    def request(self, method, url, data=None, headers=None):
        parsed = urllib.parse.urlsplit(url)
        if parsed.scheme != 'https' or parsed.netloc != 'ghcr.io' or parsed.username or parsed.password:
            raise ValueError('Credentials are restricted to GHCR HTTPS')
        if self.token is None:
            self.authenticate()
        for attempt in range(2):
            result = self.http(method, url, data, {**(headers or {}), 'Authorization': 'Bearer ' + self.token})
            if result[0] != 401:
                return result
            self.authenticate()
        raise RuntimeError('GHCR authorization failed')

    def read(self, kind, digest):
        if kind not in {'manifest', 'blob'} or not (runtime.DIGEST.fullmatch(digest)
                or kind == 'manifest' and re.fullmatch(r'\d+\.\d+\.\d+-r\d+', digest)):
            raise ValueError('Invalid Traefik registry reference')
        headers = {'Accept': INDEX_TYPE + ', ' + MANIFEST_TYPE}
        status, response_headers, body = self.request('GET', self.base + '/' + ('manifests/' if kind == 'manifest' else 'blobs/') + digest,
                                                     headers=headers)
        if status == 404:
            raise runtime.MissingManifest()
        if kind == 'blob' and status == 307:
            location = response_headers.get('Location') or response_headers.get('location', '')
            url = urllib.parse.urlsplit(location)
            if url.scheme != 'https' or url.hostname != 'pkg-containers.githubusercontent.com' or url.username or url.password:
                raise ValueError('Unexpected GHCR blob redirect')
            status, _, body = self.http('GET', location)  # Intentionally no Authorization header.
        if status != 200:
            raise RuntimeError('GHCR read failed (HTTP ' + str(status) + ')')
        if runtime.DIGEST.fullmatch(digest) and runtime.sha(body) != digest:
            raise ValueError('GHCR content checksum differs')
        return body

    def upload_blob(self, layout, descriptor):
        digest = descriptor['digest']
        status, _, _ = self.request('HEAD', self.base + '/blobs/' + digest)
        if status == 200:
            return
        if status != 404:
            raise RuntimeError('GHCR blob preflight failed (HTTP ' + str(status) + ')')
        raw = read_blob(layout, descriptor)
        status, headers, _ = self.request('POST', self.base + '/blobs/uploads/', data=b'')
        if status != 202:
            raise RuntimeError('GHCR upload initialization failed (HTTP ' + str(status) + ')')
        location = urllib.parse.urljoin(self.base, headers.get('Location') or headers.get('location', ''))
        url = urllib.parse.urlsplit(location)
        if (url.scheme != 'https' or url.netloc != 'ghcr.io'
                or not url.path.startswith(('/v2/openparrotai/traefik/blobs/uploads/',
                                            '/v2/openparrotai/traefik/blobs/upload/'))):
            raise ValueError('Unexpected GHCR upload destination')
        location += ('&' if url.query else '?') + urllib.parse.urlencode({'digest': digest})
        status, _, _ = self.request('PUT', location, raw, {'Content-Type': 'application/octet-stream'})
        if status != 201:
            raise RuntimeError('GHCR blob upload failed (HTTP ' + str(status) + ')')

    def copy(self, layout, digest):
        layout = Path(layout)
        raw = runtime.regular(layout / 'blobs/sha256' / digest[7:]).read_bytes()
        if runtime.sha(raw) != digest:
            raise ValueError('Local registry material changed')
        manifest = json.loads(raw)
        if manifest.get('mediaType') == INDEX_TYPE:
            for descriptor in manifest['manifests']:
                read_blob(layout, descriptor)
                self.copy(layout, descriptor['digest'])
        elif manifest.get('mediaType') == MANIFEST_TYPE:
            for descriptor in [manifest['config'], *manifest['layers']]:
                self.upload_blob(layout, descriptor)
        else:
            raise ValueError('Unsupported OCI manifest type')
        self.put_manifest(digest, raw, manifest['mediaType'])

    def put_manifest(self, reference, raw, media_type):
        status, _, _ = self.request('PUT', self.base + '/manifests/' + reference, raw, {'Content-Type': media_type})
        if status != 201:
            raise RuntimeError('GHCR manifest upload failed (HTTP ' + str(status) + ')')


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def evidence(output, destination):
    """Separate immutable OCI artifact containing exact scans, notices and sources."""
    destination.mkdir()
    layers = []
    for name in ['candidate.json', 'modules.json', 'build-info.json', 'corresponding-sources.tar.gz',
                 'original-notices.tar.gz', 'acceptance.json', 'acceptance.log',
                 *(a + suffix for a in ARCHES for suffix in ('.trivy.json', '.cdx.json', '.probe.json'))]:
        descriptor = put_blob(destination, runtime.regular(output / name).read_bytes())
        layers.append({**descriptor, 'mediaType': 'application/octet-stream',
                       'annotations': {'org.opencontainers.image.title': name}})
    config = put_blob(destination, b'{}')
    manifest = runtime.json_bytes({'schemaVersion': 2, 'mediaType': MANIFEST_TYPE,
        'artifactType': 'application/vnd.openparrot.traefik.evidence.v1+json',
        'config': {**config, 'mediaType': 'application/vnd.oci.empty.v1+json'}, 'layers': layers})
    descriptor = {**put_blob(destination, manifest), 'mediaType': MANIFEST_TYPE}
    (destination / 'index.json').write_bytes(runtime.json_bytes({'schemaVersion': 2, 'manifests': [descriptor]}))
    (destination / 'oci-layout').write_bytes(b'{"imageLayoutVersion":"1.0.0"}')
    return descriptor['digest']


def readback(registry, layout, manifests):
    for path in sorted((layout / 'blobs/sha256').iterdir()):
        digest = 'sha256:' + path.name
        raw = registry.read('manifest' if digest in manifests else 'blob', digest)
        if raw != runtime.regular(path).read_bytes():
            raise ValueError('Registry readback differs from selected candidate')


def anonymous(reference):
    # Obtain a public pull token without consulting any credential source.
    if not reference.startswith(REPOSITORY + '@') or not runtime.DIGEST.fullmatch(reference.split('@')[-1]):
        raise ValueError('Unexpected anonymous image reference')
    opener = urllib.request.build_opener(NoRedirect())
    try:
        with opener.open('https://ghcr.io/token?service=ghcr.io&scope=repository:openparrotai/traefik:pull', timeout=60) as response:
            token = json.loads(response.read(1024**2))['token']
        request = urllib.request.Request('https://ghcr.io/v2/openparrotai/traefik/manifests/' + reference.split('@')[-1],
                    headers={'Authorization': 'Bearer ' + token, 'Accept': INDEX_TYPE + ', ' + MANIFEST_TYPE})
        with opener.open(request, timeout=60) as response:
            return response.read(1024**2)
    except (OSError, KeyError, ValueError):
        raise ValueError('Anonymous GHCR read failed; package must be public before pinning') from None


def publish(output, lock, expected, registry):
    output = Path(output).resolve()
    result = plan(output, lock, expected)
    graph = result['graph']
    manifests = {graph['index_digest'], *(p['manifest_digest'] for p in graph['platforms'].values())}
    with tempfile.TemporaryDirectory(prefix='openparrot-traefik-delivery-') as directory:
        temporary = Path(directory).resolve()
        evidence_layout = temporary / 'evidence'
        evidence_digest = evidence(output, evidence_layout)
        try:
            tagged = registry.read('manifest', lock['tag'])
        except runtime.MissingManifest:
            tagged = None
        if tagged is not None and runtime.sha(tagged) != graph['index_digest']:
            raise ValueError('Version tag already identifies another image; refusing overwrite')
        plan(output, lock, expected)
        registry.copy(evidence_layout, evidence_digest)
        readback(registry, evidence_layout, {evidence_digest})
        registry.copy(output / 'layout', graph['index_digest'])
        readback(registry, output / 'layout', manifests)
        registry.put_manifest(lock['tag'], (output / 'layout/index.json').read_bytes(), INDEX_TYPE)
        if runtime.sha(anonymous(result['reference'])) != graph['index_digest']:
            raise ValueError('Anonymous index digest differs')
        for platform in graph['platforms'].values():
            reference = REPOSITORY + '@' + platform['manifest_digest']
            if runtime.sha(anonymous(reference)) != platform['manifest_digest']:
                raise ValueError('Anonymous platform digest differs')
    return {**result, 'published': True, 'evidence_reference': REPOSITORY + '@' + evidence_digest}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='action', required=True)
    prepare = sub.add_parser('prepare')
    prepare.add_argument('--output', type=Path, required=True)
    prepare.add_argument('--cache', type=Path, required=True)
    for name in ('plan', 'publish'):
        action = sub.add_parser(name)
        action.add_argument('--candidate', type=Path, required=True)
        action.add_argument('--expected-candidate', required=name == 'publish')
        if name == 'publish':
            action.add_argument('--registry-config', type=Path, required=True)
    args = parser.parse_args()
    try:
        lock = materials.load_lock()
        if args.action == 'prepare':
            build(args.output, args.cache, lock)
            result = plan(args.output, lock)
        elif args.action == 'plan':
            result = plan(args.candidate, lock, args.expected_candidate)
        else:
            result = publish(args.candidate, lock, args.expected_candidate, Registry(args.registry_config))
        print(json.dumps(result, indent=2))
    except (OSError, ValueError, KeyError, RuntimeError, subprocess.SubprocessError) as error:
        print(type(error).__name__ + ': ' + str(error), file=__import__('sys').stderr)
        return 1
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
