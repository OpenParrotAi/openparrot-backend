"""Reject tampered binaries, source archives, OCI graphs and publication evidence."""
import copy
from datetime import datetime, timezone, timedelta
import gzip
import hashlib
import io
import json
from pathlib import Path
import struct
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch, Mock
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import traefik_image as image
import traefik_materials as materials


class MaterialTests(unittest.TestCase):
    def elf(self, arch='amd64', kind=1):
        data = bytearray(120)
        data[:6] = b'\x7fELF\x02\x01'
        struct.pack_into('<H', data, 18, {'amd64': 62, 'arm64': 183}[arch])
        struct.pack_into('<Q', data, 32, 64)
        struct.pack_into('<HH', data, 54, 56, 1)
        struct.pack_into('<I', data, 64, kind)
        return data

    def test_static_binary_architecture_and_no_interpreter(self):
        materials.verify_elf(self.elf(), 'amd64')
        for data in (self.elf('arm64'), self.elf(kind=2), self.elf(kind=3), b'bad'):
            with self.assertRaises(ValueError):
                materials.verify_elf(data, 'amd64')

    def test_archives_reject_duplicates_links_and_path_escapes(self):
        for names in (['x', 'x'], ['../escape'], ['/absolute'], ['bad\\path']):
            with self.subTest(names=names):
                buffer = io.BytesIO()
                with tarfile.open(fileobj=buffer, mode='w') as archive:
                    for name in names:
                        archive.addfile(tarfile.TarInfo(name))
                buffer.seek(0)
                with tarfile.open(fileobj=buffer) as archive, self.assertRaises(ValueError):
                    materials.members(archive)
        buffer = io.BytesIO()
        with tarfile.open(fileobj=buffer, mode='w') as archive:
            entry = tarfile.TarInfo('link'); entry.type = tarfile.SYMTYPE; entry.linkname = '/outside'
            archive.addfile(entry)
        buffer.seek(0)
        with tarfile.open(fileobj=buffer) as archive, self.assertRaises(ValueError):
            materials.members(archive)

    def test_cached_downloads_must_have_exact_size_hash_and_no_symlink(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory).resolve() / 'file'
            path.write_bytes(b'actual')
            item = {'bytes': 6, 'sha256': hashlib.sha256(b'actual').hexdigest()}
            self.assertEqual(path, materials.download(item, path))
            for changed in ({**item, 'bytes': 7}, {**item, 'sha256': '0' * 64}):
                with self.assertRaises(ValueError):
                    materials.download(changed, path)
            link = path.with_name('link'); link.symlink_to(path)
            with self.assertRaises(ValueError):
                materials.download(item, link)

    def test_module_sources_must_match_embedded_go_hash_and_have_original_notice(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); cache = root / 'cache'; notices = root / 'notices'
            cache.mkdir(); notices.mkdir()
            data = io.BytesIO()
            with zipfile.ZipFile(data, 'w') as archive:
                archive.writestr('example.org/mod@v1.0.0/LICENSE', 'Original copyright')
            with zipfile.ZipFile(io.BytesIO(data.getvalue())) as archive:
                checksum = materials.module_hash(archive)
            module = {'Path': 'example.org/mod', 'Version': 'v1.0.0', 'Sum': checksum}
            with patch.object(materials, 'fetch', return_value=data.getvalue()):
                receipt = materials.module_materials(module, cache, notices)
            self.assertEqual(1, receipt['notice_files'])
            self.assertEqual(checksum, receipt['Sum'])
            bad = root / 'bad'; bad.mkdir()
            with self.assertRaisesRegex(ValueError, 'checksum'):
                materials.module_materials({**module, 'Sum': 'h1:' + 'A' * 43 + '='}, cache, bad)

    def test_locked_destinations_and_downloads(self):
        lock = materials.load_lock()
        self.assertEqual('ghcr.io/openparrotai/traefik', lock['repository'])
        self.assertEqual({'amd64', 'arm64'}, set(lock['binaries']))
        self.assertIn('FROM scratch', (materials.RECIPE / 'Dockerfile').read_text())
        self.assertIn('FROM ' + lock['alpine_image'], (materials.RECIPE / 'Dockerfile').read_text())


class CandidateTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory(); self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name).resolve(); self.layout = self.root / 'layout'; self.layout.mkdir()
        self.lock = materials.load_lock()
        self.descriptors = []
        for arch in image.ARCHES:
            layer = image.put_blob(self.layout, gzip.compress(b'filesystem'))
            config = {'architecture': arch, 'os': 'linux', 'config': {
                'User': '65532:10001', 'Entrypoint': ['/usr/bin/traefik'],
                'Labels': {'org.opencontainers.image.version': self.lock['tag']}},
                'rootfs': {'type': 'layers', 'diff_ids': [image.runtime.sha(b'filesystem')]}}
            config_descriptor = image.put_blob(self.layout, image.runtime.json_bytes(config))
            manifest = {'config': config_descriptor,
                        'layers': [{**layer, 'mediaType': 'application/vnd.oci.image.layer.v1.tar+gzip'}]}
            descriptor = image.put_blob(self.layout, image.runtime.json_bytes(manifest))
            self.descriptors.append({**descriptor, 'mediaType': image.MANIFEST_TYPE,
                                     'platform': {'os': 'linux', 'architecture': arch}})
        self.write_index()
        self.graph = image.verify_layout(self.layout, self.lock)
        now = datetime.now(timezone.utc).isoformat()
        self.write('acceptance.json', {'created_at': now, 'graph': self.graph, 'tls_mtls_reload_acme': True})
        packages = [{'Name': 'module' + str(n), 'Version': 'v1.0.0'} for n in range(350)]
        packages += [{'Name': 'stdlib', 'Version': 'v' + self.lock['go_version'][2:]},
                     {'Name': 'github.com/go-jose/go-jose/v4', 'Version': 'v4.1.6'}]
        self.report = {'CreatedAt': now, 'Results': [{'Type': 'gobinary', 'Packages': packages}],
                       'Metadata': {}}
        for arch in image.ARCHES:
            report = copy.deepcopy(self.report)
            report['Metadata']['ImageID'] = self.graph['platforms'][arch]['config_digest']
            self.write(arch + '.trivy.json', report)
            self.write(arch + '.cdx.json', {'components': packages})
            self.write(arch + '.probe.json', {'created_at': now, 'platform': 'linux/' + arch,
                'config_digest': self.graph['platforms'][arch]['config_digest'],
                'user': '65532:10001', 'version': self.lock['version'], 'ping_status': 200})
        self.seal()

    def write(self, name, value):
        (self.root / name).write_bytes(image.runtime.json_bytes(value))

    def write_index(self):
        self.write('layout/index.json', {'schemaVersion': 2, 'mediaType': image.INDEX_TYPE,
                                      'manifests': self.descriptors})

    def seal(self):
        self.write('candidate.json', {'schema': 1, 'repository': image.REPOSITORY, 'tag': self.lock['tag'],
            'graph': self.graph, 'recipe': image.recipe_hashes(), 'files': image.file_inventory(self.root)})

    def test_plan_is_offline_and_binds_exact_files(self):
        with patch.object(image.subprocess, 'run', side_effect=AssertionError('network/process')):
            result = image.plan(self.root, self.lock)
        self.assertFalse(result['published'])
        (self.root / 'extra').write_bytes(b'alteration')
        with self.assertRaisesRegex(ValueError, 'changed'):
            image.plan(self.root, self.lock)

    def test_digest_selection_and_changed_recipe_rejected_before_publication(self):
        registry = Mock()
        with self.assertRaisesRegex(ValueError, 'selected SHA-256'):
            image.publish(self.root, self.lock, 'sha256:' + '0' * 64, registry)
        registry.copy.assert_not_called()
        with patch.object(image, 'recipe_hashes', return_value={'different': 'recipe'}):
            with self.assertRaisesRegex(ValueError, 'changed'):
                image.plan(self.root, self.lock)

    def test_missing_platform_and_corrupted_blob_fail(self):
        self.descriptors.pop(); self.write_index()
        with self.assertRaises(ValueError):
            image.verify_layout(self.layout, self.lock)
        self.descriptors.append({**self.descriptors[0], 'platform': {'os': 'linux', 'architecture': 'arm64'}})
        self.write_index()
        with self.assertRaisesRegex(ValueError, 'configuration'):
            image.verify_layout(self.layout, self.lock)

    def test_findings_stale_reports_missing_inventory_and_wrong_image_fail(self):
        path = self.root / 'amd64.trivy.json'
        original = json.loads(path.read_bytes())
        for reason in ('finding', 'stale', 'empty', 'wrong-image'):
            report = copy.deepcopy(original)
            if reason == 'finding':
                report['Results'][0]['Vulnerabilities'] = [{'Severity': 'HIGH'}]
            elif reason == 'stale':
                report['CreatedAt'] = (datetime.now(timezone.utc) - timedelta(days=2)).isoformat()
            elif reason == 'empty':
                report['Results'] = []
            else:
                report['Metadata']['ImageID'] = 'sha256:' + '0' * 64
            self.write(path.name, report)
            with self.subTest(reason=reason), self.assertRaises(ValueError):
                image.verify_reports(self.root, self.graph, self.lock)

    def test_changed_version_tag_never_uploads(self):
        registry = Mock()
        registry.read.return_value = b'other image'
        expected = image.runtime.file_sha(self.root / 'candidate.json')
        with patch.object(image, 'evidence', return_value='sha256:' + 'a' * 64):
            with self.assertRaisesRegex(ValueError, 'refusing overwrite'):
                image.publish(self.root, self.lock, expected, registry)
        registry.copy.assert_not_called()
        registry.put_manifest.assert_not_called()


class TransportTests(unittest.TestCase):
    def test_credentials_never_go_to_another_host(self):
        registry = image.Registry.__new__(image.Registry)
        registry.authenticate = Mock(side_effect=AssertionError('credential access'))
        for url in ('http://ghcr.io/v2/', 'https://evil.example/v2/', 'https://ghcr.io@evil.example/'):
            with self.assertRaises(ValueError):
                registry.request('GET', url)
        registry.authenticate.assert_not_called()

    def test_blob_redirect_is_uncredentialed_and_restricted_to_github_cdn(self):
        registry = image.Registry.__new__(image.Registry); registry.base = 'https://ghcr.io/v2/openparrotai/traefik'
        data = b'original'; digest = image.runtime.sha(data)
        registry.request = Mock(return_value=(307, {'Location': 'https://evil.example/blob'}, b''))
        registry.http = Mock(return_value=(200, {}, data))
        with self.assertRaisesRegex(ValueError, 'redirect'):
            registry.read('blob', digest)
        registry.http.assert_not_called()
        registry.request.return_value = (307, {'Location': 'https://pkg-containers.githubusercontent.com/blob?sig=temporary'}, b'')
        self.assertEqual(data, registry.read('blob', digest))
        registry.http.assert_called_once_with('GET', 'https://pkg-containers.githubusercontent.com/blob?sig=temporary')

    def test_registry_reads_reject_changed_bytes_and_only_404_is_absence(self):
        registry = image.Registry.__new__(image.Registry); registry.base = 'https://ghcr.io/v2/openparrotai/traefik'
        digest = image.runtime.sha(b'original')
        registry.request = Mock(return_value=(200, {}, b'changed'))
        with self.assertRaisesRegex(ValueError, 'checksum'):
            registry.read('manifest', digest)
        for status in (401, 403, 429, 500):
            registry.request.return_value = (status, {}, b'')
            with self.assertRaises(RuntimeError):
                registry.read('manifest', digest)
        registry.request.return_value = (404, {}, b'')
        with self.assertRaises(image.runtime.MissingManifest):
            registry.read('manifest', digest)

    def test_upload_accepts_ghcr_upload_session_and_rejects_other_destinations(self):
        with tempfile.TemporaryDirectory() as directory:
            layout = Path(directory).resolve()
            descriptor = image.put_blob(layout, b'original')
            for location in ('/v2/openparrotai/traefik/blobs/upload/session',
                             '/v2/openparrotai/traefik/blobs/uploads/session?state=temporary'):
                registry = image.Registry.__new__(image.Registry); registry.base = 'https://ghcr.io/v2/openparrotai/traefik'
                registry.request = Mock(side_effect=[(404, {}, b''), (202, {'Location': location}, b''), (201, {}, b'')])
                registry.upload_blob(layout, descriptor)
                args = registry.request.call_args.args
                self.assertEqual('PUT', args[0]); self.assertTrue(args[1].startswith(registry.base + '/blobs/upload'))
                self.assertEqual(b'original', args[2])
            for location in ('https://evil.example/upload', '/v2/another/repo/blobs/upload/session'):
                registry.request = Mock(side_effect=[(404, {}, b''), (202, {'Location': location}, b'')])
                with self.assertRaises(ValueError):
                    registry.upload_blob(layout, descriptor)
                self.assertEqual(2, registry.request.call_count)


if __name__ == '__main__':
    unittest.main()
