#!/usr/bin/env python3
"""Build the fixed runtime encoder using a verified temporary Go SDK."""
import argparse
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import tarfile
import tempfile
import urllib.request

import runtime_base as runtime
from runtime_encoding import load_encoding_lock


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def verified_sdk(archive, destination, policy):
    archive = runtime.regular(archive, policy['go_archive_bytes'])
    if archive.stat().st_size != policy['go_archive_bytes'] or runtime.file_sha(archive) != 'sha256:' + policy['go_archive_sha256']:
        raise ValueError('Go SDK archive checksum or size differs')
    with tarfile.open(archive) as source:
        members = source.getmembers()
        if (len(members) > 20000 or sum(m.size for m in members) > 1024**3
                or len({m.name for m in members}) != len(members)
                or any(not (m.name.startswith('go/') or m.name == 'go' and m.isdir()) or '..' in Path(m.name).parts
                       or not m.isfile() and not m.isdir() for m in members)):
            raise ValueError('Unsafe Go SDK archive')
        source.extractall(destination, filter='data')
    return destination / 'go/bin/go'


def verify_scan(report, policy):
    value = json.loads(runtime.regular(report, 16 * 1024**2).read_bytes())
    results = value.get('Results', [])
    packages = [p for row in results for p in row.get('Packages', [])]
    versions = {(p.get('Name'), p.get('Version')) for p in packages}
    if (('stdlib', 'v' + policy['go_version'].removeprefix('go')) not in versions
            or (policy['module'], policy['module_version']) not in versions
            or not any(row.get('Type') == 'gobinary' for row in results)):
        raise ValueError('Encoder scan lacks its exact binary package inventory')
    if any(v.get('Severity') in {'HIGH', 'CRITICAL'} for row in results for v in row.get('Vulnerabilities', [])):
        raise ValueError('Encoder has unresolved High/Critical findings')
    from datetime import datetime, timezone
    created = datetime.fromisoformat(value['CreatedAt'].replace('Z', '+00:00'))
    if created.tzinfo is None:
        raise ValueError('Encoder scan must include its timezone')
    age = (datetime.now(timezone.utc) - created).total_seconds()
    if not -300 <= age <= 86400:
        raise ValueError('Encoder scan is not current')
    return {'packages_verified': True, 'high_critical': 0, 'report_sha256': runtime.file_sha(report)}


def build(output, archive=None):
    if platform.system() != 'Linux' or platform.machine() not in {'x86_64', 'amd64'}:
        raise ValueError('Encoder preparation requires Linux AMD64')
    policy = load_encoding_lock()
    output = Path(output).absolute()
    if output.exists() or any(p.is_symlink() for p in output.parents):
        raise ValueError('Use a new encoder output directory')
    output.mkdir(parents=True)
    with tempfile.TemporaryDirectory(prefix='opci-runtime-encoder-') as directory:
        temporary = Path(directory).resolve()
        if archive is None:
            archive = temporary / 'go.tar.gz'
            request = urllib.request.Request(policy['go_archive_url'])
            with urllib.request.build_opener(NoRedirect()).open(request, timeout=60) as response, archive.open('xb') as target:
                size = 0
                while chunk := response.read(1024**2):
                    size += len(chunk)
                    if size > policy['go_archive_bytes']:
                        raise ValueError('Go SDK download exceeds fixed size')
                    target.write(chunk)
        go = verified_sdk(archive, temporary, policy)
        env = {key: value for key, value in os.environ.items()
               if key in {'PATH', 'TMPDIR', 'SSL_CERT_FILE', 'SSL_CERT_DIR'}}
        env.update(GOENV='off', GOTOOLCHAIN='local', GOWORK='off', GOPROXY='https://proxy.golang.org',
            GOSUMDB='sum.golang.org', GONOSUMDB='', GOPRIVATE='', GONOPROXY='',
            GOPATH=str(temporary / 'gopath'), GOCACHE=str(temporary / 'gocache'),
            GOOS='linux', GOARCH='amd64', GOAMD64='v1', CGO_ENABLED='0')
        source = Path(__file__).parent / 'runtime-encoder'
        binary = output / 'runtime-encoder'
        with (output / 'encoder-build.log').open('x') as log:
            for args in (['test', '-mod=readonly', './...'], ['mod', 'verify'],
                    ['build', '-mod=readonly', '-trimpath', '-buildvcs=false', '-ldflags=-buildid=', '-o', str(binary), '.']):
                result = subprocess.run([str(go), *args], cwd=source, env=env,
                    stdout=log, stderr=subprocess.STDOUT, timeout=600)
                if result.returncode:
                    raise RuntimeError('Encoder preparation failed; inspect encoder-build.log')
        if runtime.file_sha(binary) != 'sha256:' + policy['encoder_linux_amd64_sha256']:
            raise ValueError('Reproduced encoder binary differs from fixed checksum')
        from runtime_encoding import describe_encoder
        describe_encoder(binary, policy, subprocess.run)
        rootfs = temporary / 'rootfs/usr/bin'; rootfs.mkdir(parents=True)
        shutil.copyfile(binary, rootfs / 'runtime-encoder')
        (rootfs / 'runtime-encoder').chmod(0o755)
        config = temporary / 'trivy.yaml'; config.write_text('{}\n')
        report = output / 'encoder.trivy.json'
        args = ['trivy', 'rootfs', '--config', str(config), '--cache-dir', str(temporary / 'trivy-cache'),
                '--scanners', 'vuln', '--skip-java-db-update', '--detection-priority', 'comprehensive',
                '--db-repository', 'mirror.gcr.io/aquasec/trivy-db:2',
                '--db-repository', 'public.ecr.aws/aquasecurity/trivy-db:2',
                '--db-repository', 'ghcr.io/aquasecurity/trivy-db:2',
                '--format', 'json', '--output', str(report), str(rootfs.parent.parent)]
        with (output / 'encoder-scan.log').open('x') as log:
            result = subprocess.run(args, env=env, stdout=log, stderr=subprocess.STDOUT, timeout=600)
        if result.returncode:
            raise RuntimeError('Encoder security scan failed')
        scan = verify_scan(report, policy)
    receipt = {'go_version': policy['go_version'], 'go_archive_sha256': policy['go_archive_sha256'],
               'module': policy['module'], 'module_version': policy['module_version'],
               'encoder_sha256': policy['encoder_linux_amd64_sha256'], 'security_scan': scan,
               'global_tools_installed': False, 'registry_credentials_used': False}
    (output / 'encoder-build.json').write_text(json.dumps(receipt, indent=2) + '\n')
    return binary


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--archive', type=Path, help='optional cached archive, still checked against the fixed official SHA-256')
    args = parser.parse_args()
    print(json.dumps({'encoder': str(build(args.output, args.archive))}))
