"""Encode verified native layer bytes without changing the reviewed OCI identity."""
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import re
import subprocess
import tarfile
import tempfile

import runtime_base as runtime

ENCODING_LOCK = runtime.ROOT / 'docker/runtime-base/encoding.lock.json'


def load_encoding_lock():
    value = json.loads(runtime.regular(ENCODING_LOCK, 32768).read_bytes())
    if (value.get('schema') != 1 or value.get('module') != 'github.com/klauspost/compress'
            or value.get('module_version') != 'v1.20.3' or value.get('go_version') != 'go1.26.10'
            or value.get('gzip_level') != 6 or value.get('gzip_mtime') != 0
            or value.get('encoded_layers') != [6, 7] or value.get('layer_count') != 8
            or value.get('go_archive_url') != 'https://dl.google.com/go/go1.26.10.linux-amd64.tar.gz'
            or value.get('go_archive_bytes') != 66936659
            or value.get('go_archive_sha256') != 'ccfe7ae822d2c2f41f4fe7c956199967a4dac22d0ee0d2b2bfdb440aab3b20c5'
            or not re.fullmatch('[a-f0-9]{64}', value.get('encoder_linux_amd64_sha256', ''))):
        raise ValueError('Unexpected runtime encoding policy')
    return value


def raw_graph(path, lock):
    """Discover a bounded raw descriptor; exact configuration remains mandatory."""
    with tarfile.open(runtime.regular(path, 2 * 1024**3)) as archive:
        members = archive.getmembers()
        if (len(members) > 512 or len({m.name for m in members}) != len(members)
                or any(not m.isfile() and not m.isdir() or m.size > 1024**3 for m in members)):
            raise ValueError('Invalid raw OCI archive')
        files = {m.name: m for m in members if m.isfile()}
        def small(name):
            member = files[name]
            if member.size > 32768:
                raise ValueError('Raw OCI metadata exceeds bound')
            return archive.extractfile(member).read()
        index = json.loads(small('index.json'))
        index_blobs = set()
        for _ in range(3):
            if index.get('schemaVersion') != 2 or len(index.get('manifests', [])) != 1:
                raise ValueError('Exactly one raw native platform required')
            descriptor = index['manifests'][0]
            if descriptor.get('platform') not in (None, {'architecture': 'amd64', 'os': 'linux'}):
                raise ValueError('Raw index platform differs')
            digest = descriptor.get('digest')
            if not runtime.DIGEST.fullmatch(str(digest)) or descriptor.get('urls'):
                raise ValueError('Invalid raw descriptor')
            raw = small('blobs/sha256/' + digest.split(':')[1])
            if runtime.sha(raw) != digest or len(raw) != descriptor.get('size'):
                raise ValueError('Raw descriptor checksum or size differs')
            if descriptor.get('mediaType') == runtime.MANIFEST_TYPE:
                manifest = json.loads(raw)
                expected = lock['platforms']['amd64']
                if manifest.get('config', {}).get('digest') != expected['config_digest']:
                    raise ValueError('Raw configuration differs from reviewed image')
                record = {'manifest_digest': digest, 'manifest_size': len(raw),
                          'config_digest': expected['config_digest']}
                break
            if descriptor.get('mediaType') != runtime.INDEX_TYPE:
                raise ValueError('Unexpected raw descriptor type')
            index_blobs.add(digest)
            index = json.loads(raw)
        else:
            raise ValueError('Excessive raw index nesting')
    # The shared verifier also checks every archive name, link, descriptor and blob.
    blobs = runtime.archive_graph(path, 'amd64', {'platforms': {'amd64': record}})
    expected_files = {'oci-layout', 'index.json'} | {
        'blobs/sha256/' + d.split(':')[1] for d in set(blobs) | index_blobs}
    if set(files) != expected_files:
        raise ValueError('Unreviewed raw OCI blobs or metadata present')
    return manifest, record, blobs


def describe_encoder(encoder, policy, run):
    encoder = runtime.regular(encoder, 16 * 1024**2)
    if runtime.file_sha(encoder) != 'sha256:' + policy['encoder_linux_amd64_sha256']:
        raise ValueError('Runtime encoder executable checksum differs')
    result = run([str(encoder), '--describe'], capture_output=True, text=True, timeout=10)
    expected = {'go': policy['go_version'], 'module': policy['module'],
                'version': policy['module_version'], 'level': 6, 'mtime': 0}
    if result.returncode or json.loads(result.stdout) != expected:
        raise ValueError('Runtime encoder build identity differs')
    return encoder


def canonicalize(source, destination, encoder, lock, *, policy=None, run=subprocess.run):
    policy = policy or load_encoding_lock()
    source = runtime.regular(source)
    destination = Path(destination).absolute()
    if destination.exists() or any(p.is_symlink() for p in destination.parents):
        raise ValueError('Use a new regular encoded archive path')
    manifest, raw_record, blobs = raw_graph(source, lock)
    config = json.loads(blobs[raw_record['config_digest']])
    diff_ids = config.get('rootfs', {}).get('diff_ids', [])
    if (len(manifest['layers']) != policy['layer_count'] or len(diff_ids) != policy['layer_count']
            or config.get('rootfs', {}).get('type') != 'layers'):
        raise ValueError('Raw layer inventory differs')
    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as directory:
        temporary = Path(directory).resolve()
        # Verify ALL layer contents before invoking the encoder, including base layers.
        selected = {}
        total = 0
        for number, descriptor in enumerate(manifest['layers']):
            digest = hashlib.sha256()
            size = 0
            selected[number] = temporary / f'layer-{number}.tar' if number in policy['encoded_layers'] else None
            with io.BytesIO() if selected[number] is None else selected[number].open('xb') as output:
                with gzip.GzipFile(fileobj=io.BytesIO(blobs[descriptor['digest']])) as compressed:
                    while chunk := compressed.read(1024**2):
                        size += len(chunk); total += len(chunk)
                        limit = 64 * 1024**2 if selected[number] else 512 * 1024**2
                        if size > limit or total > 1024**3:
                            raise ValueError('Raw uncompressed layers exceed encoding bounds')
                        digest.update(chunk)
                        if selected[number]: output.write(chunk)
            if 'sha256:' + digest.hexdigest() != diff_ids[number]:
                raise ValueError('Raw uncompressed layer identity differs')
        encoder = describe_encoder(encoder, policy, run)
        for number in policy['encoded_layers']:
            path = temporary / f'layer-{number}.gz'
            with selected[number].open('rb') as src, path.open('xb') as dst:
                result = run([str(encoder)], stdin=src, stdout=dst, stderr=subprocess.PIPE, timeout=180)
            if result.returncode:
                raise RuntimeError('Runtime layer encoding failed')
            raw = runtime.regular(path, 128 * 1024**2).read_bytes()
            digest = runtime.sha(raw)
            old = manifest['layers'][number]['digest']
            blobs[digest] = raw
            manifest['layers'][number]['digest'] = digest
            manifest['layers'][number]['size'] = len(raw)
            if old != digest and not any(d['digest'] == old for d in manifest['layers']):
                blobs.pop(old)
        # Keep the reviewed BuildKit manifest format. No reference blob is copied.
        raw = json.dumps(manifest, indent=2).encode()
        expected = lock['platforms']['amd64']
        if runtime.sha(raw) != expected['manifest_digest'] or len(raw) != expected['manifest_size']:
            raise ValueError('Encoded manifest differs from unchanged reviewed identity')
        blobs[expected['manifest_digest']] = raw
        if raw_record['manifest_digest'] != expected['manifest_digest']:
            blobs.pop(raw_record['manifest_digest'])
        verified = runtime.graph(lambda d: blobs[d], 'amd64', lock)
        entries = {'oci-layout': runtime.json_bytes({'imageLayoutVersion': '1.0.0'}),
            'index.json': runtime.json_bytes({'schemaVersion': 2, 'mediaType': runtime.INDEX_TYPE,
                'manifests': [{'mediaType': runtime.MANIFEST_TYPE, 'digest': expected['manifest_digest'],
                    'size': expected['manifest_size'], 'platform': {'architecture': 'amd64', 'os': 'linux'}}]}),
            **{'blobs/sha256/' + digest.split(':')[1]: content for digest, content in verified.items()}}
        staging = temporary / 'encoded.tar'
        with tarfile.open(staging, 'w', format=tarfile.USTAR_FORMAT) as archive:
            for name, content in sorted(entries.items()):
                member = tarfile.TarInfo(name); member.size = len(content); member.mode = 0o644
                archive.addfile(member, io.BytesIO(content))
        runtime.archive_graph(staging, 'amd64', lock)
        # Cross-filesystem-safe copy followed by a hard link prevents overwriting a
        # concurrently created destination. Neither raw archive nor old files change.
        fd, name = tempfile.mkstemp(dir=destination.parent)
        intermediate = Path(name)
        try:
            with os.fdopen(fd, 'wb') as output, staging.open('rb') as input_file:
                import shutil
                shutil.copyfileobj(input_file, output)
            os.link(intermediate, destination)
        finally:
            intermediate.unlink()
    return {'raw_manifest_digest': raw_record['manifest_digest'],
            'manifest_digest': expected['manifest_digest'], 'config_digest': expected['config_digest'],
            'raw_archive_sha256': runtime.file_sha(source),
            'encoded_archive_sha256': runtime.file_sha(destination),
            'uncompressed_layers_verified': len(diff_ids), 'encoded_layers': policy['encoded_layers'],
            'encoder_sha256': policy['encoder_linux_amd64_sha256'], 'raw_archive_preserved': True}
