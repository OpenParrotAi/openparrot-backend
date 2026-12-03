import gzip
import io
import json
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).parents[1]))
import runtime_base as runtime


def export_fixture(path, *, mode='valid'):
    payload = b'OpenParrot isolated native OCI export probe\n'
    data = io.BytesIO()
    with tarfile.open(fileobj=data, mode='w') as layer:
        item = tarfile.TarInfo('../outside' if mode == 'escape' else 'probe.txt')
        item.size = len(payload)
        if mode == 'link': item.type = tarfile.SYMTYPE; item.linkname = '/outside'
        layer.addfile(item, io.BytesIO(payload if mode != 'changed' else b'X' * len(payload)))
    raw_layer = gzip.compress(data.getvalue())
    config = runtime.json_bytes({'os': 'linux', 'architecture': 'arm64' if mode == 'platform' else 'amd64'})
    descriptor = lambda raw, media: {'mediaType': media, 'digest': runtime.sha(raw), 'size': len(raw)}
    manifest = runtime.json_bytes({'schemaVersion': 2, 'mediaType': runtime.MANIFEST_TYPE,
        'config': descriptor(config, 'application/vnd.oci.image.config.v1+json'),
        'layers': [descriptor(raw_layer, 'application/vnd.oci.image.layer.v1.tar+gzip')]})
    index = runtime.json_bytes({'schemaVersion': 2, 'mediaType': runtime.INDEX_TYPE,
        'manifests': [descriptor(manifest, runtime.MANIFEST_TYPE)]})
    entries = {'oci-layout': runtime.json_bytes({'imageLayoutVersion': '1.0.0'}),
        'index.json': index,
        **{'blobs/sha256/' + runtime.sha(raw).split(':')[1]: raw for raw in (manifest, config, raw_layer)}}
    if mode == 'checksum': entries['blobs/sha256/' + runtime.sha(config).split(':')[1]] = b'{}'
    with tarfile.open(path, 'w') as archive:
        for name, raw in entries.items():
            item = tarfile.TarInfo(name); item.size = len(raw)
            archive.addfile(item, io.BytesIO(raw))
        if mode == 'duplicate':
            item = tarfile.TarInfo('index.json'); item.size = len(index)
            archive.addfile(item, io.BytesIO(index))


class RuntimeExportProbeTests(unittest.TestCase):
    def test_real_oci_graph_and_copy_payload_are_required(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory).resolve() / 'probe.tar'
            export_fixture(path)
            result = runtime.verify_export_probe(path)
            self.assertTrue(result['payload_verified'])
            self.assertFalse(result['probe_executed'])
            for mode in ('escape', 'link', 'changed', 'platform', 'checksum', 'duplicate'):
                with self.subTest(mode=mode):
                    export_fixture(path, mode=mode)
                    with self.assertRaises(ValueError): runtime.verify_export_probe(path)

    def test_probe_build_failure_stops_before_runtime_builds_and_removes_temporary_config(self):
        revision = 'a' * 40; builds = []; configs = []
        def run(args, **kwargs):
            if args[:3] == ['git', 'rev-parse', 'HEAD']: output = revision
            elif args[:2] == ['git', 'status']: output = ''
            elif args[:2] == ['docker', 'info']:
                output = json.dumps({'Name': 'a' * 12, 'Architecture': 'amd64', 'OSType': 'linux',
                    'KernelVersion': '6.8.0-90-generic', 'NCPU': 8, 'MemTotal': 12 * 1024**3,
                    'SecurityOptions': ['name=rootless'],
                    'DockerRootDir': '/home/rootless/.local/share/docker',
                    'DriverStatus': [['driver-type', 'io.containerd.snapshotter.v1']]})
            elif args[:3] == ['docker', 'buildx', 'inspect']:
                output = 'Driver: docker\nBuildKit version: v0.25.2\n'
            else:
                builds.append(args); configs.append(Path(args[2]))
                return subprocess.CompletedProcess(args, 1)
            return subprocess.CompletedProcess(args, 0, output, '')
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory).resolve() / 'output'
            with self.assertRaisesRegex(RuntimeError, 'OCI export probe failed'):
                runtime.native_build(revision, target, run)
            self.assertEqual(1, len(builds))
            self.assertIn('--network=none', builds[0])
            self.assertNotIn('docker/runtime-base', builds[0])
            self.assertFalse((target / 'native-result.json').exists())
            self.assertTrue((target / 'oci-export-probe.build.log').is_file())
        self.assertTrue(all(not path.exists() for path in configs))


if __name__ == '__main__':
    unittest.main()
