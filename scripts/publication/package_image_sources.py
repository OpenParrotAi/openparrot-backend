#!/usr/bin/env python3
"""Pack verified source files without changing Debian descriptor filenames."""
import argparse
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import re
import tarfile
import tempfile
from urllib.parse import unquote, urlsplit

from deployment_bundle import NAMES

PROFILES = {
    'products': (NAMES, 'backend-corresponding-sources.tar.gz'),
    'runtime-base': (('runtime-base',), 'runtime-base-corresponding-sources.tar.gz'),
}


class HashingReader:
    def __init__(self, stream):
        self.stream = stream
        self.hash = hashlib.sha256()

    def read(self, size=-1):
        data = self.stream.read(size)
        self.hash.update(data)
        return data


def digest(path):
    result = hashlib.sha256()
    with path.open('rb') as stream:
        while chunk := stream.read(1024 * 1024):
            result.update(chunk)
    return result.hexdigest()


def package(assets, cache, review_path=Path('third-party/container-sources.json'), profile='products'):
    if profile not in PROFILES:
        raise ValueError('Unknown fixed source packaging profile')
    names, archive_name = PROFILES[profile]
    assets, cache = Path(assets), Path(cache)
    if any(path.is_symlink() or not path.is_dir() for path in (assets, cache)):
        raise ValueError('Source packaging requires regular directories')
    receipts = sorted(assets.glob('*-corresponding-source.json'))
    if {p.name for p in receipts} != {name + '-corresponding-source.json' for name in names}:
        raise ValueError('Exact source-compliance receipts required for profile ' + profile)
    reviews = json.loads(Path(review_path).read_bytes())['packages']
    files, manifests = {}, {}
    for path in receipts:
        if path.is_symlink() or not path.is_file() or path.stat().st_size > 4_000_000:
            raise ValueError('Invalid source receipt')
        receipt = json.loads(path.read_bytes())
        if not isinstance(receipt, dict):
            raise ValueError('Invalid source receipt')
        manifests[path.name] = receipt
        for purl, names in receipt.items():
            review = reviews.get(purl)
            if not isinstance(review, dict) or not review.get('reviewed_by'):
                raise ValueError('Source receipt has no exact reviewed package')
            expected = {}
            for row in review['archives']:
                url = urlsplit(row['url'])
                name = unquote(url.path.rsplit('/', 1)[-1])
                if (url.scheme != 'https' or not url.hostname or url.username or url.password
                        or url.query or url.fragment
                        or not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9._+~\-]{0,199}', name)
                        or not name.endswith(('.dsc','.asc','.tar','.tar.gz','.tar.xz','.tar.bz2',
                                              '.tar.zst','.tar.lz','.tar.lzma','.diff.gz','.zip','.tgz'))
                        or not re.fullmatch(r'[a-f0-9]{64}', str(row.get('sha256', '')))
                        or name in expected):
                    raise ValueError('Invalid source archive identity')
                expected[name] = row['sha256']
            if not isinstance(names, list) or len(names) != len(set(names)) or set(names) != set(expected):
                raise ValueError('Source receipt omits or adds an archive')
            for name, sha in expected.items():
                if name in files and files[name] != sha:
                    raise ValueError('Conflicting source archive identity')
                files[name] = sha
    for name, sha in files.items():
        path = cache / name
        if path.is_symlink() or not path.is_file() or digest(path) != sha:
            raise ValueError('Source cache differs from checked receipts')
    target = assets / archive_name
    if target.is_symlink() or target.exists() and not target.is_file():
        raise ValueError('Source archive destination must be a regular file')
    with tempfile.NamedTemporaryFile(dir=assets, prefix='.sources-', suffix='.tmp') as temporary:
        with gzip.GzipFile(filename='', fileobj=temporary, mode='wb', mtime=0) as compressed:
            with tarfile.open(fileobj=compressed, mode='w') as archive:
                for name, sha in sorted(files.items()):
                    path = cache / name
                    info = tarfile.TarInfo('corresponding-source/' + name)
                    info.size = path.stat().st_size
                    info.mode = 0o644
                    with path.open('rb') as stream:
                        reader = HashingReader(stream)
                        archive.addfile(info, reader)
                    if reader.hash.hexdigest() != sha:
                        raise ValueError('Source cache changed during packaging')
                metadata = json.dumps({'schema': 1, 'files': files, 'receipts': manifests},
                                      indent=2, sort_keys=True).encode() + b'\n'
                info = tarfile.TarInfo('corresponding-source/SOURCE-MANIFEST.json')
                info.size, info.mode = len(metadata), 0o644
                archive.addfile(info, io.BytesIO(metadata))
        temporary.flush()
        staged = Path(temporary.name)
        if target.exists():
            if target.stat().st_size != staged.stat().st_size or digest(target) != digest(staged):
                raise ValueError('Existing source archive differs; refusing overwrite')
        else:
            staged.chmod(0o644)
            os.link(staged, target)  # Atomic creation; never replace an existing asset.
    return {'files': len(files), 'sha256': digest(target), 'name': target.name}


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('assets')
    parser.add_argument('source_cache')
    parser.add_argument('--review', default='third-party/container-sources.json')
    parser.add_argument('--profile', choices=tuple(PROFILES), default='products')
    args = parser.parse_args()
    print(json.dumps(package(args.assets, args.source_cache, args.review, args.profile)))
