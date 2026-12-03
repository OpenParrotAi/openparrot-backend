from pathlib import Path
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1]))
import check_image_sources as sources
import package_image_sources as package
import runtime_base as runtime
import test_os_license_evidence as notices


class RuntimeMaterialsTests(unittest.TestCase):
    def fixture(self, root):
        helper = notices.LicenseEvidenceTests(); helper.fixture(root)
        self.helper = helper
        for arch in ('amd64', 'arm64'):
            (helper.assets / f'connect-{arch}.cdx.json').rename(helper.assets / f'runtime-base-{arch}.cdx.json')
        with patch.object(sources.urllib.request, 'urlopen', side_effect=helper.download):
            sources.check('runtime-base', helper.assets, helper.review)
        package.package(helper.assets, helper.assets, helper.review, 'runtime-base')
        return helper.assets

    def test_real_source_notice_regeneration_is_offline_and_retains_original_sboms(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); assets = self.fixture(root)
            before = {p.name: p.read_bytes() for p in assets.glob('*.cdx.json')}
            with patch.object(runtime, 'ROOT', root), patch.object(sources.urllib.request, 'urlopen') as network:
                runtime.verify_source_materials(assets); network.assert_not_called()
            self.assertEqual(before, {p.name: p.read_bytes() for p in assets.glob('*.cdx.json')})

    def test_changed_license_missing_source_or_changed_receipt_blocks_resealing(self):
        for name in ('runtime-base-os-license-materials.tar.gz', 'runtime-base-corresponding-sources.tar.gz',
                     'runtime-base-corresponding-source.json', 'runtime-base-license-supplement.json'):
            with self.subTest(name=name), tempfile.TemporaryDirectory() as directory:
                root = Path(directory).resolve(); assets = self.fixture(root)
                (assets / name).write_bytes(b'changed evidence')
                with patch.object(runtime, 'ROOT', root), self.assertRaises((ValueError, tarfile.TarError)):
                    runtime.verify_source_materials(assets)

    def test_symlink_source_archive_entries_are_not_extracted(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); assets = self.fixture(root)
            with tarfile.open(assets / 'runtime-base-corresponding-sources.tar.gz', 'w:gz') as archive:
                info = tarfile.TarInfo('corresponding-source/file.dsc')
                info.type, info.linkname = tarfile.SYMTYPE, '/outside'
                archive.addfile(info)
            with patch.object(runtime, 'ROOT', root), self.assertRaises(ValueError): runtime.verify_source_materials(assets)

    def test_offline_check_rejects_missing_sources_before_any_network_request(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); helper = notices.LicenseEvidenceTests(); helper.fixture(root)
            with patch.object(sources.urllib.request, 'urlopen') as network:
                with self.assertRaises(ValueError): sources.check('connect', helper.assets, helper.review, offline=True)
                network.assert_not_called()
