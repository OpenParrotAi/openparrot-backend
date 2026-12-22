#!/usr/bin/env python3
"""Prepare exact upstream binaries, original notices and corresponding sources."""
import base64
from concurrent.futures import ThreadPoolExecutor
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import re
import struct
import subprocess
import tarfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile

import runtime_base as runtime

ROOT = Path(__file__).resolve().parents[2]
RECIPE = ROOT / 'docker/traefik-image'
REPOSITORY = 'ghcr.io/openparrotai/traefik'
ARCHES = ('amd64', 'arm64')
NOTICE = re.compile(r'^(licen[cs]e|notice|copying|copyright)(?:[._-].*)?$', re.I)


def load_lock():
    lock = json.loads(runtime.regular(RECIPE / 'inputs.lock.json', 32768).read_bytes())
    if (lock.get('schema') != 1 or lock.get('repository') != REPOSITORY
            or not re.fullmatch(r'\d+\.\d+\.\d+', lock.get('version', ''))
            or not re.fullmatch(r'\d+\.\d+\.\d+-r\d+', lock.get('tag', ''))
            or not re.fullmatch(r'[a-f0-9]{40}', lock.get('source_revision', ''))
            or not re.fullmatch(r'alpine@sha256:[a-f0-9]{64}', lock.get('alpine_image', ''))
            or set(lock.get('binaries', {})) != set(ARCHES)
            or set(lock.get('packages', {})) != set(ARCHES)):
        raise ValueError('Invalid Traefik input lock')
    for item in [*lock['binaries'].values(), *lock['sources'],
                 *(p for packages in lock['packages'].values() for p in packages),
                 *lock.get('module_notices', {}).values()]:
        url = urllib.parse.urlsplit(item['url'])
        if (url.scheme != 'https' or url.username or url.password or url.query or url.fragment
                or url.hostname not in {'github.com', 'raw.githubusercontent.com',
                                       'dl-cdn.alpinelinux.org', 'distfiles.alpinelinux.org', 'www.iana.org'}
                or not re.fullmatch(r'[A-Za-z0-9_.+-]+', item['name'])
                or not re.fullmatch(r'[a-f0-9]{64}', item['sha256'])
                or type(item['bytes']) is not int or not 0 < item['bytes'] < 256 * 1024**2):
            raise ValueError('Invalid locked download')
    return lock


class Redirects(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, msg, headers, newurl):
        url = urllib.parse.urlsplit(newurl)
        if (url.scheme != 'https' or url.username or url.password
                or url.hostname not in {'release-assets.githubusercontent.com', 'github.com',
                                       'www.iana.org', 'data.iana.org', 'storage.googleapis.com'}):
            raise ValueError('Unexpected download redirect')
        return super().redirect_request(request, fp, code, msg, headers, newurl)


def download(item, target):
    """Cache only verified bytes. No credentials or external download programs."""
    target = Path(target)
    if target.exists() or target.is_symlink():
        if runtime.file_sha(runtime.regular(target, item['bytes'])) != 'sha256:' + item['sha256']:
            raise ValueError('Cached download checksum differs: ' + target.name)
        if target.stat().st_size != item['bytes']:
            raise ValueError('Cached download size differs')
        return target
    data = fetch(item['url'], item['bytes'])
    if len(data) != item['bytes'] or hashlib.sha256(data).hexdigest() != item['sha256']:
        raise ValueError('Download checksum or size differs: ' + item['name'])
    target.write_bytes(data)
    return target


def fetch(url, limit):
    # urllib uses no browser/Docker credentials. Redirect targets are constrained;
    # temporary signed asset URLs stay in memory and never enter receipts or logs.
    for attempt in range(1, 5):
        try:
            with urllib.request.build_opener(Redirects()).open(url, timeout=60) as response:
                data = response.read(limit + 1)
            break
        except urllib.error.HTTPError as err:
            if err.code not in (429, 500, 502, 503, 504) or attempt == 4:
                raise
            time.sleep(min(20, 2 * attempt))
        except (urllib.error.URLError, TimeoutError):
            if attempt == 4:
                raise
            time.sleep(min(20, 2 * attempt))
    if len(data) > limit:
        raise ValueError('Download exceeds verification bound')
    return data


def members(archive):
    entries = archive.getmembers()
    names = [m.name.removeprefix('./') for m in entries]
    if (len(entries) > 30000 or len(set(names)) != len(names)
            or sum(m.size for m in entries) > 1024**3
            or any(PurePosixPath(n).is_absolute() or '..' in PurePosixPath(n).parts
                   or '\\' in n or not (m.isfile() or m.isdir()) for n, m in zip(names, entries))):
        raise ValueError('Unsafe source or binary archive')
    return entries


def binary(archive_path, output, arch, lock):
    with tarfile.open(archive_path) as archive:
        entries = members(archive)
        if {m.name for m in entries} != {'traefik', 'LICENSE.md', 'CHANGELOG.md'}:
            raise ValueError('Unexpected official binary archive contents')
        data = archive.extractfile('traefik').read()
        if hashlib.sha256(data).hexdigest() != lock['binaries'][arch]['binary_sha256']:
            raise ValueError('Official binary differs')
        verify_elf(data, arch)
        output.write_bytes(data)
        output.chmod(0o755)
        return archive.extractfile('LICENSE.md').read()


def verify_elf(data, arch):
    if (len(data) < 64 or data[:6] != b'\x7fELF\x02\x01'
            or struct.unpack_from('<H', data, 18)[0] != {'amd64': 62, 'arm64': 183}[arch]):
        raise ValueError('Wrong ELF architecture or encoding')
    offset = struct.unpack_from('<Q', data, 32)[0]
    size, count = struct.unpack_from('<HH', data, 54)
    if not 56 <= size <= 256 or not 0 < count <= 100 or offset + size * count > len(data):
        raise ValueError('Invalid ELF program headers')
    if any(struct.unpack_from('<I', data, offset + i * size)[0] in {2, 3} for i in range(count)):
        raise ValueError('Scratch requires a static binary without dynamic linking')


def build_info(path, arch, lock):
    info = json.loads(subprocess.check_output(['go', 'version', '-m', '-json', str(path)], timeout=60))
    settings = {s['Key']: s['Value'] for s in info['Settings']}
    if (info['GoVersion'] != lock['go_version']
            or info['Main'] != {'Path': 'github.com/traefik/traefik/v3', 'Version': 'v' + lock['version']}
            or any(settings.get(k) != v for k, v in {
                'CGO_ENABLED': '0', 'GOOS': 'linux', 'GOARCH': arch,
                'vcs.revision': lock['source_revision'], 'vcs.modified': 'false'}.items())):
        raise ValueError('Official Go build metadata differs from the lock')
    return info


def module_hash(archive):
    """Go dirhash.HashZip: file names and per-file SHA-256, sorted bytewise."""
    entries = archive.infolist()
    if (len(entries) > 100000 or len({e.filename for e in entries}) != len(entries)
            or sum(e.file_size for e in entries) > 1024**3
            or any('..' in PurePosixPath(e.filename).parts or e.filename.startswith('/')
                   or '\\' in e.filename for e in entries)):
        raise ValueError('Unsafe Go module archive')
    lines = [hashlib.sha256(archive.read(name)).hexdigest() + '  ' + name + '\n'
             for name in sorted(archive.namelist())]
    return 'h1:' + base64.b64encode(hashlib.sha256(''.join(lines).encode()).digest()).decode()


def module_materials(module, cache, notices, supplements=None):
    escaped = lambda s: ''.join('!' + c.lower() if c.isupper() else c for c in s)
    path, version = module['Path'], module['Version']
    if not (re.fullmatch(r'[A-Za-z0-9./_-]+', path) and re.fullmatch(r'v[0-9A-Za-z.+-]+', version)
            and re.fullmatch(r'h1:[A-Za-z0-9+/]{43}=', module.get('Sum', ''))):
        raise ValueError('Unversioned or unsafe Go module')
    identity = hashlib.sha256((path + '@' + version).encode()).hexdigest()
    target = cache / (identity + '.zip')
    if target.is_symlink():
        raise ValueError('Module cache symlink')
    if not target.exists():
        data = fetch(f'https://proxy.golang.org/{escaped(path)}/@v/{escaped(version)}.zip', 128 * 1024**2)
        target.write_bytes(data)
    notice = notices / identity
    notice.mkdir()
    with zipfile.ZipFile(runtime.regular(target, 128 * 1024**2)) as archive:
        if module_hash(archive) != module['Sum']:
            raise ValueError('Go module checksum differs: ' + path)
        count = 0
        for name in archive.namelist():
            if NOTICE.fullmatch(PurePosixPath(name).name):
                data = archive.read(name)
                if not data or len(data) > 4 * 1024**2:
                    raise ValueError('Invalid original module notice')
                (notice / (str(count) + '-' + PurePosixPath(name).name)).write_bytes(data)
                count += 1
        if not count:
            supplement = (supplements or {}).get(path + '@' + version)
            if supplement is None:
                raise ValueError('Missing original license notices: ' + path)
            downloaded = download(supplement, cache / (identity + '-supplement-' + supplement['name']))
            (notice / ('0-' + supplement['name'])).write_bytes(downloaded.read_bytes())
            count = 1
    (notice / 'module.json').write_bytes(runtime.json_bytes(module))
    return {**module, 'archive': target.name, 'sha256': runtime.file_sha(target), 'notice_files': count}


def prepare_materials(output, cache, lock):
    context = output / 'context'
    notices = context / 'notices'
    notices.mkdir(parents=True)
    source_cache = cache / 'sources'
    source_cache.mkdir(exist_ok=True)
    sources = []
    for item in lock['sources']:
        path = download(item, source_cache / item['name'])
        sources.append(path)
        if item['name'] == 'LICENSE':
            (notices / 'Go-LICENSE').write_bytes(path.read_bytes())
        else:
            with tarfile.open(path) as archive:
                for member in members(archive):
                    if member.isfile() and (NOTICE.fullmatch(PurePosixPath(member.name).name)
                                           or member.name.endswith(('LICENSE.md', '/certdata.txt'))):
                        name = hashlib.sha256(member.name.encode()).hexdigest()[:12] + '-' + PurePosixPath(member.name).name
                        (notices / name).write_bytes(archive.extractfile(member).read())
    infos = []
    for arch in ARCHES:
        directory = context / 'binaries' / arch
        directory.mkdir(parents=True)
        path = download(lock['binaries'][arch], cache / lock['binaries'][arch]['name'])
        original_license = binary(path, directory / 'traefik', arch, lock)
        (notices / 'Traefik-LICENSE.md').write_bytes(original_license)
        infos.append(build_info(directory / 'traefik', arch, lock))
        packages = context / 'packages' / arch
        packages.mkdir(parents=True)
        for item in lock['packages'][arch]:
            target = cache / (arch + '-' + item['name'])
            (packages / item['name']).write_bytes(download(item, target).read_bytes())
    if infos[0]['Deps'] != infos[1]['Deps']:
        raise ValueError('Platform Go module inventories differ')
    modules = []
    for dependency in infos[0]['Deps']:
        actual = dependency.get('Replace', dependency)
        if actual.get('Path') == './pkg/config/dynamic/ext' and actual.get('Version') == '(devel)':
            continue  # Exact local sources are in the locked official source archive.
        modules.append(actual)
    module_cache = cache / 'modules'
    module_cache.mkdir(exist_ok=True)
    module_notices = notices / 'modules'
    module_notices.mkdir()
    supplements = lock.get('module_notices', {})
    with ThreadPoolExecutor(max_workers=6) as pool:
        records = list(pool.map(lambda m: module_materials(m, module_cache, module_notices, supplements), modules))
    (output / 'modules.json').write_bytes(runtime.json_bytes(records))
    (output / 'build-info.json').write_bytes(runtime.json_bytes(infos))
    # Original complete module sources accompany redistributed Go code, including
    # MPL components. No source material is replaced with an inferred license.
    with tarfile.open(output / 'corresponding-sources.tar.gz', 'w:gz') as archive:
        for path in sources:
            archive.add(path, arcname='sources/' + path.name)
        for record in records:
            archive.add(module_cache / record['archive'], arcname='modules/' + record['archive'])
        archive.add(output / 'modules.json', arcname='modules.json')
    for name in ('Dockerfile', 'inputs.lock.json'):
        (context / name).write_bytes((RECIPE / name).read_bytes())
    policy = json.loads((ROOT / 'third-party/os-license-supplements.json').read_bytes())
    mpl = next(item for item in policy['standard_licenses'] if item['name'] == 'MPL-2.0')
    text = (ROOT / 'third-party' / mpl['path']).read_bytes()
    if hashlib.sha256(text).hexdigest() != mpl['sha256']:
        raise ValueError('Original MPL license changed')
    (notices / 'MPL-2.0.txt').write_bytes(text)
    with tarfile.open(output / 'original-notices.tar.gz', 'w:gz') as archive:
        archive.add(notices, arcname='notices')
    return context
