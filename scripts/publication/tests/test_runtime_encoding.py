import copy
from datetime import datetime, timezone
import gzip
import io
import json
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1]))
import runtime_base as runtime
import runtime_encoding as encoding
import prepare_runtime_encoder as preparation


def compressed(raw, level=6):
    value = bytearray(gzip.compress(raw, compresslevel=level, mtime=0))
    value[9] = 255
    return bytes(value)


class EncodingTests(unittest.TestCase):
    def fixture(self, directory, mode='valid'):
        self.encoder = directory / 'encoder'; self.encoder.write_bytes(b'fixed fixture encoder')
        self.policy = encoding.load_encoding_lock()
        self.policy['encoder_linux_amd64_sha256'] = runtime.file_sha(self.encoder).split(':')[1]
        payloads = [(('layer ' + str(i) + ' ') * 700).encode() for i in range(8)]
        config = runtime.json_bytes({'architecture': 'amd64', 'os': 'linux',
            'rootfs': {'type': 'layers', 'diff_ids': [runtime.sha(p) for p in payloads]}})
        descriptor = lambda raw, media: {'mediaType': media, 'digest': runtime.sha(raw), 'size': len(raw)}
        target_layers = [compressed(p) for p in payloads]
        manifest = {'schemaVersion': 2, 'mediaType': runtime.MANIFEST_TYPE,
            'config': descriptor(config, 'application/vnd.oci.image.config.v1+json'),
            'layers': [descriptor(p, 'application/vnd.oci.image.layer.v1.tar+gzip') for p in target_layers]}
        expected = json.dumps(manifest, indent=2).encode()
        self.lock = {'platforms': {'amd64': {'manifest_digest': runtime.sha(expected),
            'manifest_size': len(expected), 'config_digest': runtime.sha(config)}}}
        if mode == 'payload': payloads[7] += b'changed'
        if mode == 'config': config = runtime.json_bytes({'architecture': 'amd64', 'os': 'linux'})
        raw_layers = [compressed(p, 1 if i in (6, 7) else 6) for i, p in enumerate(payloads)]
        manifest['config'] = descriptor(config, 'application/vnd.oci.image.config.v1+json')
        manifest['layers'] = [descriptor(p, 'application/vnd.oci.image.layer.v1.tar+gzip') for p in raw_layers]
        raw_manifest = json.dumps(manifest, indent=2).encode()
        index = {'schemaVersion': 2, 'manifests': [dict(descriptor(raw_manifest, runtime.MANIFEST_TYPE),
            platform={'os': 'linux', 'architecture': 'arm64' if mode == 'platform' else 'amd64'})]}
        entries = {'oci-layout': b'{"imageLayoutVersion":"1.0.0"}', 'index.json': runtime.json_bytes(index),
            **{'blobs/sha256/' + runtime.sha(p).split(':')[1]: p for p in [config, raw_manifest, *raw_layers]}}
        if mode == 'checksum': entries['blobs/sha256/' + runtime.sha(raw_layers[0]).split(':')[1]] = b'changed'
        if mode == 'extra': entries['blobs/sha256/' + 'a' * 64] = b'extra'
        self.source = directory / 'raw.tar'
        with tarfile.open(self.source, 'w') as archive:
            for name, raw in entries.items():
                member = tarfile.TarInfo(name); member.size = len(raw)
                archive.addfile(member, io.BytesIO(raw))
            if mode == 'duplicate':
                member = tarfile.TarInfo('index.json'); member.size = 2
                archive.addfile(member, io.BytesIO(b'{}'))
            if mode == 'escape':
                member = tarfile.TarInfo('../outside'); member.size = 0
                archive.addfile(member, io.BytesIO())
        self.calls = []
        def run(args, **kwargs):
            self.calls.append(args)
            if args[-1] == '--describe':
                return subprocess.CompletedProcess(args, 0, json.dumps({'go': 'go1.26.10',
                    'module': 'github.com/klauspost/compress', 'version': 'v1.20.3', 'level': 6, 'mtime': 0}))
            kwargs['stdout'].write(compressed(kwargs['stdin'].read()))
            return subprocess.CompletedProcess(args, 0)
        self.run = run

    def test_encoding_reproduces_only_expected_graph_and_preserves_raw_bytes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); self.fixture(root)
            before = self.source.read_bytes()
            for name in ('one.tar', 'two.tar'):
                proof = encoding.canonicalize(self.source, root / name, self.encoder, self.lock,
                    policy=self.policy, run=self.run)
                self.assertEqual(8, proof['uncompressed_layers_verified'])
                self.assertEqual([6, 7], proof['encoded_layers'])
                runtime.archive_graph(root / name, 'amd64', self.lock)
            self.assertEqual((root / 'one.tar').read_bytes(), (root / 'two.tar').read_bytes())
            self.assertEqual(before, self.source.read_bytes())
            self.assertEqual(6, len(self.calls))

    def test_invalid_raw_inputs_stop_before_encoder_execution_or_output(self):
        for mode in ('payload', 'config', 'platform', 'checksum', 'extra', 'duplicate', 'escape'):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as directory:
                root = Path(directory).resolve(); self.fixture(root, mode)
                target = root / 'encoded.tar'
                with self.assertRaises((ValueError, KeyError)):
                    encoding.canonicalize(self.source, target, self.encoder, self.lock,
                        policy=self.policy, run=self.run)
                self.assertEqual([], self.calls)
                self.assertFalse(target.exists())

    def test_existing_outputs_and_substituted_encoder_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); self.fixture(root)
            target = root / 'encoded.tar'; target.write_bytes(b'keep')
            with self.assertRaises(ValueError):
                encoding.canonicalize(self.source, target, self.encoder, self.lock, policy=self.policy, run=self.run)
            self.assertEqual(b'keep', target.read_bytes())
            self.encoder.write_bytes(b'substituted')
            with self.assertRaises(ValueError):
                encoding.canonicalize(self.source, root / 'new.tar', self.encoder, self.lock,
                    policy=self.policy, run=self.run)
            self.assertEqual([], self.calls)

    def test_encoder_failure_or_different_encoding_cannot_create_accepted_archive(self):
        for failure in (True, False):
            with self.subTest(failure=failure), tempfile.TemporaryDirectory() as directory:
                root = Path(directory).resolve(); self.fixture(root); target = root / 'encoded.tar'
                def run(args, **kwargs):
                    if args[-1] == '--describe': return self.run(args, **kwargs)
                    kwargs['stdout'].write(b'wrong')
                    return subprocess.CompletedProcess(args, 1 if failure else 0)
                with self.assertRaises((RuntimeError, ValueError)):
                    encoding.canonicalize(self.source, target, self.encoder, self.lock, policy=self.policy, run=run)
                self.assertFalse(target.exists())

    def test_concurrent_destination_is_never_overwritten_and_staging_file_is_removed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); self.fixture(root); target = root / 'encoded.tar'
            def race(src, dst):
                Path(dst).write_bytes(b'concurrent owner')
                raise FileExistsError('fixture race')
            with patch.object(encoding.os, 'link', side_effect=race), self.assertRaises(FileExistsError):
                encoding.canonicalize(self.source, target, self.encoder, self.lock, policy=self.policy, run=self.run)
            self.assertEqual(b'concurrent owner', target.read_bytes())
            self.assertEqual({'raw.tar', 'encoder', 'encoded.tar'}, {p.name for p in root.iterdir()})


class EncoderPreparationTests(unittest.TestCase):
    def test_empty_incomplete_wrong_version_or_vulnerable_scan_is_not_accepted(self):
        policy = encoding.load_encoding_lock()
        valid = {'CreatedAt': datetime.now(timezone.utc).isoformat(), 'Results': [{'Type': 'gobinary',
            'Packages': [{'Name': 'stdlib', 'Version': 'v1.26.10'},
                         {'Name': 'github.com/klauspost/compress', 'Version': 'v1.20.3'}]}]}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory).resolve() / 'report.json'; path.write_text(json.dumps(valid))
            self.assertTrue(preparation.verify_scan(path, policy)['packages_verified'])
            for mode in ('empty', 'version', 'vulnerability', 'old'):
                value = copy.deepcopy(valid)
                if mode == 'empty': value['Results'] = []
                if mode == 'version': value['Results'][0]['Packages'][0]['Version'] = 'v1.25.7'
                if mode == 'vulnerability': value['Results'][0]['Vulnerabilities'] = [{'Severity': 'HIGH'}]
                if mode == 'old': value['CreatedAt'] = '2000-01-01T00:00:00Z'
                path.write_text(json.dumps(value))
                with self.subTest(mode=mode), self.assertRaises(ValueError): preparation.verify_scan(path, policy)

    def test_wrong_sdk_checksum_is_rejected_before_extraction(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); archive = root / 'sdk.tar.gz'; archive.write_bytes(b'wrong')
            with patch.object(tarfile, 'open') as extraction, self.assertRaises(ValueError):
                preparation.verified_sdk(archive, root, encoding.load_encoding_lock())
            extraction.assert_not_called()
