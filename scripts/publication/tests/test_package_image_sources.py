import hashlib
import json
from pathlib import Path
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1]))
import package_image_sources as pack


class PackageSourceTests(unittest.TestCase):
    def fixture(self, root):
        self.assets, self.cache = root / 'assets', root / 'cache'
        self.assets.mkdir(); self.cache.mkdir()
        self.content = {'example_1+fix~2.orig.tar.xz': b'exact original source file',
                        'example_1+fix~2.dsc': b'fixture source descriptor'}
        self.review = root / 'review.json'
        purl = 'pkg:deb/ubuntu/example@1?arch=amd64'
        self.review.write_text(json.dumps({'packages': {purl: {'reviewed_by': 'test fixture', 'archives': [
            {'url': 'https://example.test/' + name, 'sha256': hashlib.sha256(data).hexdigest()}
            for name, data in self.content.items()]}}}))
        for name, data in self.content.items(): (self.cache / name).write_bytes(data)
        for name in pack.NAMES:
            (self.assets / (name + '-corresponding-source.json')).write_text(json.dumps({purl: list(self.content)}))

    def test_all_nine_receipts_preserve_original_names_and_bytes_on_retry(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory))
            result = pack.package(self.assets, self.cache, self.review)
            output = self.assets / result['name']; before = (output.read_bytes(), output.stat().st_mtime_ns)
            with tarfile.open(output) as archive:
                self.assertEqual({'corresponding-source/' + n for n in self.content} |
                                 {'corresponding-source/SOURCE-MANIFEST.json'}, set(archive.getnames()))
                for name, data in self.content.items():
                    self.assertEqual(data, archive.extractfile('corresponding-source/' + name).read())
            self.assertEqual(result, pack.package(self.assets, self.cache, self.review))
            self.assertEqual(before, (output.read_bytes(), output.stat().st_mtime_ns))
            self.assertTrue(all(p.name.endswith('.json') or p.name == result['name'] for p in self.assets.iterdir()))

    def test_missing_receipt_or_unlisted_source_is_rejected(self):
        for mode in ('receipt', 'missing-source', 'extra-source'):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as directory:
                self.fixture(Path(directory))
                p = self.assets / 'connect-corresponding-source.json'
                if mode == 'receipt': p.unlink()
                else:
                    d = json.loads(p.read_bytes()); names = next(iter(d.values()))
                    if mode == 'missing-source': names.pop()
                    else: names.append('unreviewed.tar.gz')
                    p.write_text(json.dumps(d))
                with self.assertRaises(ValueError): pack.package(self.assets, self.cache, self.review)
                self.assertFalse((self.assets / 'backend-corresponding-sources.tar.gz').exists())

    def test_tampered_cache_or_symlink_cannot_be_packed(self):
        for mode in ('bytes', 'link'):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as directory:
                root = Path(directory); self.fixture(root); path = self.cache / next(iter(self.content))
                if mode == 'bytes': path.write_bytes(b'wrong bytes')
                else:
                    path.unlink(); path.symlink_to(root / 'outside')
                with self.assertRaises(ValueError): pack.package(self.assets, self.cache, self.review)

    def test_changed_existing_archive_is_not_overwritten(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory)); p = self.assets / 'backend-corresponding-sources.tar.gz'
            p.write_bytes(b'previous artifact')
            with self.assertRaises(ValueError): pack.package(self.assets, self.cache, self.review)
            self.assertEqual(b'previous artifact', p.read_bytes())
            self.assertFalse(list(self.assets.glob('.sources-*')))

    def test_bytes_changed_during_copy_never_create_a_release_archive(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory)); original = pack.HashingReader.read
            def changed(reader, size=-1):
                data = original(reader, size)
                if data:
                    data = b'X' + data[1:]
                    # Model changed bytes as consumed by both tar and the stream hash.
                    reader.hash = hashlib.sha256(data)
                return data
            with patch.object(pack.HashingReader, 'read', changed):
                with self.assertRaises(ValueError): pack.package(self.assets, self.cache, self.review)
            self.assertFalse((self.assets / 'backend-corresponding-sources.tar.gz').exists())

    def test_runtime_profile_requires_only_its_exact_receipt_and_preserves_source_bytes(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory))
            receipt = (self.assets / 'connect-corresponding-source.json').read_bytes()
            for path in self.assets.glob('*-corresponding-source.json'): path.unlink()
            path = self.assets / 'runtime-base-corresponding-source.json'
            path.write_bytes(receipt)
            result = pack.package(self.assets, self.cache, self.review, 'runtime-base')
            self.assertEqual('runtime-base-corresponding-sources.tar.gz', result['name'])
            with tarfile.open(self.assets / result['name']) as archive:
                for name, data in self.content.items():
                    self.assertEqual(data, archive.extractfile('corresponding-source/' + name).read())
            with self.assertRaises(ValueError): pack.package(self.assets, self.cache, self.review)
            (self.assets / 'connect-corresponding-source.json').write_bytes(receipt)
            with self.assertRaises(ValueError): pack.package(self.assets, self.cache, self.review, 'runtime-base')

    def test_unknown_profile_is_rejected_before_outputs(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory))
            with self.assertRaises(ValueError): pack.package(self.assets, self.cache, self.review, '../other')
            self.assertFalse(list(self.assets.glob('*.tar.gz')))
