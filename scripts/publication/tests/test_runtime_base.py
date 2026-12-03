import io
import json
import shutil
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1]))
import runtime_base as runtime


class RuntimeBaseTests(unittest.TestCase):
    def fixture(self, root):
        self.lock = {'schema': 1, 'repository': runtime.REPOSITORY, 'platforms': {}}
        self.archives = {}
        for arch in ('amd64', 'arm64'):
            config = runtime.json_bytes({'architecture': arch, 'os': 'linux'})
            layer = ('compressed fixture layer ' + arch).encode()
            descriptor = lambda raw, media: {'mediaType': media, 'digest': runtime.sha(raw), 'size': len(raw)}
            manifest = runtime.json_bytes({'schemaVersion': 2, 'mediaType': runtime.MANIFEST_TYPE,
                'config': descriptor(config, 'application/vnd.oci.image.config.v1+json'),
                'layers': [descriptor(layer, 'application/vnd.oci.image.layer.v1.tar+gzip')]})
            self.lock['platforms'][arch] = {'manifest_digest': runtime.sha(manifest),
                'manifest_size': len(manifest), 'config_digest': runtime.sha(config)}
            path = root / (arch + '.tar')
            contents = {'oci-layout': b'{"imageLayoutVersion":"1.0.0"}', 'index.json': b'{}',
                        **{'blobs/sha256/' + runtime.sha(raw).split(':')[1]: raw for raw in (config, layer, manifest)}}
            with tarfile.open(path, 'w') as archive:
                for name, raw in contents.items():
                    item = tarfile.TarInfo(name); item.size = len(raw); archive.addfile(item, io.BytesIO(raw))
            second = root / (arch + '-repeat.tar')
            shutil.copyfile(path, second)
            self.archives[arch] = [path, second]
        self.lock['index_digest'] = runtime.sha(runtime.index_bytes(self.lock))

    def test_repeat_graphs_stage_exact_index_without_touching_archives(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); self.fixture(root)
            before = {arch: paths[0].read_bytes() for arch, paths in self.archives.items()}
            result = runtime.stage_archives(self.archives, root / 'layout', self.lock)
            self.assertEqual(self.lock['index_digest'], result['index_digest'])
            self.assertEqual(result, runtime.verify_layout(root / 'layout', self.lock))
            self.assertEqual(before, {arch: paths[0].read_bytes() for arch, paths in self.archives.items()})
            with self.assertRaises(ValueError): runtime.stage_archives(self.archives, root / 'layout', self.lock)

    def test_missing_changed_duplicate_or_path_escaping_archive_members_are_rejected(self):
        for mode in ('missing', 'changed', 'duplicate', 'escape', 'link'):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as directory:
                root = Path(directory).resolve(); self.fixture(root); path = self.archives['amd64'][0]
                with tarfile.open(path) as old:
                    rows = [(m.name, old.extractfile(m).read()) for m in old.getmembers()]
                if mode == 'missing': rows.pop()
                if mode == 'changed': rows[-1] = (rows[-1][0], b'changed')
                if mode == 'duplicate': rows.append(rows[-1])
                if mode == 'escape': rows.append(('../outside', b'bad'))
                with tarfile.open(path, 'w') as archive:
                    for name, raw in rows:
                        item = tarfile.TarInfo(name); item.size = len(raw); archive.addfile(item, io.BytesIO(raw))
                    if mode == 'link':
                        item = tarfile.TarInfo('blobs/sha256/' + 'a' * 64); item.type = tarfile.SYMTYPE
                        item.linkname = '/outside'; archive.addfile(item)
                with self.assertRaises((ValueError, KeyError)): runtime.stage_archives(self.archives, root / 'layout', self.lock)
                self.assertFalse((root / 'layout').exists())

    def test_layout_rejects_extra_blob_index_platform_and_symlink(self):
        for mode in ('extra', 'index', 'platform', 'link', 'directory'):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as directory:
                root = Path(directory).resolve(); self.fixture(root); layout = root / 'layout'
                runtime.stage_archives(self.archives, layout, self.lock)
                if mode == 'extra': (layout / 'blobs/sha256' / ('a' * 64)).write_bytes(b'extra')
                if mode == 'index': (layout / 'index.json').write_bytes(b'{}')
                if mode == 'platform':
                    path = layout / 'blobs/sha256' / self.lock['platforms']['amd64']['config_digest'].split(':')[1]
                    path.write_bytes(runtime.json_bytes({'architecture': 'arm64', 'os': 'linux'}))
                if mode == 'link': (layout / 'other').symlink_to(layout / 'blobs', target_is_directory=True)
                if mode == 'directory': (layout / 'other').mkdir()
                with self.assertRaises(ValueError): runtime.verify_layout(layout, self.lock)

    def test_changed_expected_index_or_recipe_is_not_silently_accepted(self):
        lock = runtime.load_lock(); runtime.recipe(lock)
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); path = root / 'lock.json'
            lock['index_digest'] = 'sha256:' + 'a' * 64
            path.write_text(json.dumps(lock))
            with self.assertRaises(ValueError): runtime.load_lock(path)
            with self.assertRaises(ValueError): runtime.recipe(runtime.load_lock(), root)

    def test_scan_input_contains_only_the_verified_requested_platform(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); self.fixture(root)
            runtime.stage_archives(self.archives, root / 'layout', self.lock)
            for arch in ('amd64', 'arm64'):
                target = root / ('scan-' + arch)
                result = runtime.scan_input(root / 'layout', arch, target, self.lock)
                index = json.loads((target / 'index.json').read_bytes())
                self.assertEqual(arch, result['architecture'])
                self.assertEqual(1, len(index['manifests']))
                self.assertEqual(self.lock['platforms'][arch]['manifest_digest'], index['manifests'][0]['digest'])
            with self.assertRaises(ValueError): runtime.scan_input(root / 'layout', 'other', root / 'other', self.lock)
            self.assertFalse((root / 'other').exists())

    def test_reusing_the_same_archive_is_not_a_repeat_build(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); self.fixture(root)
            self.archives['amd64'][1] = self.archives['amd64'][0]
            with self.assertRaises(ValueError): runtime.stage_archives(self.archives, root / 'layout', self.lock)
            self.assertFalse((root / 'layout').exists())

    def test_native_builder_refuses_physical_host_before_build_or_output(self):
        revision = 'a' * 40
        def run(args, **kwargs):
            if args[:3] == ['git', 'rev-parse', 'HEAD']: output = revision
            elif args[:2] == ['git', 'status']: output = ''
            elif args[:2] == ['docker', 'info']:
                output = json.dumps({'Name': 'beast', 'Architecture': 'x86_64', 'OSType': 'linux',
                                     'NCPU': 32, 'MemTotal': 32 * 1024**3})
            else: raise AssertionError('Unexpected execution')
            return subprocess.CompletedProcess(args, 0, output, '')
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory).resolve() / 'output'
            with self.assertRaises(ValueError): runtime.native_build(revision, target, run)
            self.assertFalse(target.exists())

    def test_native_builder_requires_rootless_docker_even_in_a_named_guest(self):
        revision = 'a' * 40
        def run(args, **kwargs):
            if args[:3] == ['git', 'rev-parse', 'HEAD']: output = revision
            elif args[:2] == ['git', 'status']: output = ''
            elif args[:2] == ['docker', 'info']:
                output = json.dumps({'Name': 'opci-' + 'a' * 24, 'Architecture': 'x86_64', 'OSType': 'linux',
                    'NCPU': 8, 'MemTotal': 12 * 1024**3, 'SecurityOptions': []})
            else: raise AssertionError('A rootful guest must fail before the build')
            return subprocess.CompletedProcess(args, 0, output, '')
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory).resolve() / 'output'
            with self.assertRaises(ValueError): runtime.native_build(revision, target, run)
            self.assertFalse(target.exists())

    def test_native_preflight_accepts_the_actual_nested_hostname_and_rejects_isolation_drift(self):
        info = {'Name': 'a' * 12, 'Architecture': 'x86_64', 'OSType': 'linux',
                'KernelVersion': '6.8.0-90-generic', 'SecurityOptions': ['name=rootless'],
                'DockerRootDir': '/home/rootless/.local/share/docker', 'NCPU': 8, 'MemTotal': 12 * 1024**3,
                'DriverStatus': [['driver-type', 'io.containerd.snapshotter.v1']]}
        self.assertTrue(all(runtime.validate_native_daemon(info).values()))
        for change in ({'Name': 'beast'}, {'Name': 'opci-' + 'a' * 24}, {'SecurityOptions': []},
                       {'KernelVersion': '6.18.0-cachyos'}, {'KernelVersion': '6.10.0-linuxkit'},
                       {'DockerRootDir': '/var/lib/docker'}, {'NCPU': 32},
                       {'MemTotal': 32 * 1024**3}, {'Architecture': 'aarch64'}, {'DriverStatus': []}):
            with self.subTest(change=change), self.assertRaises(ValueError):
                runtime.validate_native_daemon({**info, **change})

    def test_native_builder_capabilities_are_checked_without_changing_driver(self):
        valid = 'Driver: docker\nBuildKit version: v0.34.0\n OCI exporter: true\n'
        self.assertTrue(runtime.validate_native_builder(valid)['declared_oci_exporter'])
        self.assertIsNone(runtime.validate_native_builder('Driver: docker\n')['declared_oci_exporter'])
        for value in (valid.replace('true', 'false'), valid.replace('Driver: docker', 'Driver: remote'),
                      valid + 'Driver: docker\n', valid + ' OCI exporter: false\n'):
            with self.subTest(value=value), self.assertRaises(ValueError): runtime.validate_native_builder(value)
