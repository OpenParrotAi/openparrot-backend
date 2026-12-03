import copy
import io
import json
from pathlib import Path
import sys
import subprocess
import tarfile
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1]))
import check_image_sources as sources
import os_license_evidence as evidence


class LicenseEvidenceTests(unittest.TestCase):
    def fixture(self, root):
        review_root = root / 'third-party'
        notice_root = review_root / 'os-notices'
        notice_root.mkdir(parents=True)
        self.assets = root / 'assets'
        self.assets.mkdir()
        texts = [b'Original fixture license and copyright text.\n' * 5,
                 b'Referenced fixture standard license text.\n' * 5]
        entries = []
        for index, text in enumerate(texts):
            digest = evidence.sha256(text)
            (notice_root / (digest + '.txt')).write_bytes(text)
            entries.append({'name': 'fixture-' + str(index), 'path': 'os-notices/' + digest + '.txt', 'sha256': digest})
        original, patches = b'fixture source archive and build instructions', b'fixture distribution patch archive'
        self.downloads = {'example_2.0.orig.tar.xz': original, 'example_2.0-3.debian.tar.xz': patches}
        descriptor = 'Source: example-source\nVersion: 2.0-3\nChecksums-Sha256:\n'
        for name, content in self.downloads.items():
            descriptor += ' ' + evidence.sha256(content) + ' ' + str(len(content)) + ' ' + name + '\n'
        self.downloads['example_2.0-3.dsc'] = descriptor.encode()
        archives = [{'url': 'https://example.test/' + name, 'sha256': evidence.sha256(content)}
                    for name, content in self.downloads.items()]
        reviews, supplements = {}, {}
        for arch in ('amd64', 'arm64'):
            purl = 'pkg:deb/ubuntu/example@2.0-3?arch=' + arch + '&distro=ubuntu-24.04&epoch=1'
            component = {'name': 'example', 'version': '1:2.0-3', 'purl': purl, 'licenses': []}
            (self.assets / ('connect-' + arch + '.cdx.json')).write_text(json.dumps({'components': [component]}))
            reviews[purl] = {'reviewed_by': 'test fixture', 'source_name': 'example-source',
                             'source_version': '2.0-3', 'archives': copy.deepcopy(archives)}
            supplements[purl] = {'reviewed_by': 'test fixture', 'name': 'example', 'version': '1:2.0-3',
                'architecture': arch, 'source_name': 'example-source', 'source_version': '2.0-3',
                'source_archives_sha256': evidence.archive_fingerprint(archives),
                'standard_licenses_sha256': evidence.standard_fingerprint([entries[1]]),
                'notice': entries[0], 'license_reference': 'LicenseRef-Ubuntu-Copyright-' + entries[0]['sha256']}
        self.review = review_root / 'container-sources.json'
        self.policy_path = review_root / 'os-license-supplements.json'
        self.reviews, self.policy = {'schemaVersion': 1, 'packages': reviews}, {
            'schemaVersion': 1, 'packages': supplements, 'standard_licenses': [entries[1]]}
        self.save()
        self.original_boms = {p.name: p.read_bytes() for p in self.assets.glob('*.cdx.json')}

    def save(self):
        self.review.write_text(json.dumps(self.reviews))
        self.policy_path.write_text(json.dumps(self.policy))

    def download(self, url, **kwargs):
        return io.BytesIO(self.downloads[url.rsplit('/', 1)[-1]])

    def run_check(self):
        with patch.object(sources.urllib.request, 'urlopen', side_effect=self.download):
            sources.check('connect', self.assets, self.review)

    def test_exact_notices_sources_and_original_sboms_are_retained_on_retry(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory); self.fixture(root); self.run_check()
            receipt = json.loads((self.assets / 'connect-license-supplement.json').read_bytes())
            self.assertEqual(2, len(receipt['packages']))
            for arch in ('amd64', 'arm64'):
                data = self.original_boms['connect-' + arch + '.cdx.json']
                self.assertEqual(data, (self.assets / ('connect-' + arch + '.cdx.json')).read_bytes())
                self.assertEqual(evidence.sha256(data), receipt['original_sbom_sha256'][arch])
            with tarfile.open(self.assets / 'connect-os-license-materials.tar.gz') as archive:
                names = archive.getnames()
                self.assertEqual(3, len(names))
                self.assertTrue(all(x.isfile() for x in archive))
                inside = json.load(archive.extractfile('os-licenses/license-supplement.json'))
                self.assertEqual(receipt, inside)
            before = {p.name: (p.read_bytes(), p.stat().st_mtime_ns) for p in self.assets.iterdir()}
            with patch.object(sources.urllib.request, 'urlopen') as network:
                sources.check('connect', self.assets, self.review); network.assert_not_called()
            self.assertEqual(before, {p.name: (p.read_bytes(), p.stat().st_mtime_ns) for p in self.assets.iterdir()})

    def test_unknown_package_version_architecture_or_reference_blocks_before_download(self):
        mutations = [lambda p: p['packages'].clear(),
                     lambda p: next(iter(p['packages'].values())).update(version='1:2.0-4'),
                     lambda p: next(iter(p['packages'].values())).update(architecture='arm64'),
                     lambda p: next(iter(p['packages'].values())).update(license_reference='MIT'),
                     lambda p: next(iter(p['packages'].values())).update(reviewed_by='')]
        for mutate in mutations:
            with self.subTest(mutate=mutate), tempfile.TemporaryDirectory() as directory:
                self.fixture(Path(directory)); mutate(self.policy); self.save()
                with patch.object(sources.urllib.request, 'urlopen') as network:
                    with self.assertRaises(ValueError): sources.check('connect', self.assets, self.review)
                    network.assert_not_called()
                self.assertFalse((self.assets / 'connect-license-supplement.json').exists())

    def test_changed_or_missing_original_and_standard_texts_are_rejected(self):
        for standard in (False, True):
            for missing in (False, True):
                with self.subTest(standard=standard, missing=missing), tempfile.TemporaryDirectory() as directory:
                    self.fixture(Path(directory))
                    row = self.policy['standard_licenses'][0] if standard else next(iter(self.policy['packages'].values()))['notice']
                    path = self.review.parent / row['path']
                    if missing: path.unlink()
                    else: path.write_bytes(b'changed')
                    with patch.object(sources.urllib.request, 'urlopen') as network:
                        with self.assertRaises(ValueError): sources.check('connect', self.assets, self.review)
                        network.assert_not_called()

    def test_missing_standard_reference_and_symlink_escapes_are_rejected(self):
        for mode in ('missing-reference', 'unsafe-path', 'parent-symlink', 'inventory-symlink'):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as directory:
                root = Path(directory); self.fixture(root)
                if mode == 'missing-reference': self.policy['standard_licenses'] = []
                if mode == 'unsafe-path': next(iter(self.policy['packages'].values()))['notice']['path'] = '../outside'
                self.save()
                if mode == 'parent-symlink':
                    path = self.review.parent / 'os-notices'; path.rename(root / 'outside'); path.symlink_to(root / 'outside')
                if mode == 'inventory-symlink':
                    self.policy_path.rename(root / 'outside.json'); self.policy_path.symlink_to(root / 'outside.json')
                with self.assertRaises(ValueError): self.run_check()

    def test_source_identity_or_archive_list_change_is_rejected_before_download(self):
        for mutation in ('version', 'archive'):
            with self.subTest(mutation=mutation), tempfile.TemporaryDirectory() as directory:
                self.fixture(Path(directory)); row = next(iter(self.reviews['packages'].values()))
                if mutation == 'version': row['source_version'] = '2.0-4'
                else: row['archives'].pop()
                self.save()
                with patch.object(sources.urllib.request, 'urlopen') as network:
                    with self.assertRaises(ValueError): sources.check('connect', self.assets, self.review)
                    network.assert_not_called()

    def test_resealed_incomplete_or_wrong_source_descriptors_remain_rejected(self):
        for mutation in ('missing-patch', 'wrong-version', 'wrong-source', 'missing-descriptor', 'bad-declared-hash'):
            with self.subTest(mutation=mutation), tempfile.TemporaryDirectory() as directory:
                self.fixture(Path(directory))
                if mutation == 'wrong-version':
                    self.downloads['example_2.0-3.dsc'] = self.downloads['example_2.0-3.dsc'].replace(b'Version: 2.0-3', b'Version: 2.0-4')
                if mutation == 'wrong-source':
                    self.downloads['example_2.0-3.dsc'] = self.downloads['example_2.0-3.dsc'].replace(b'example-source', b'foreign-source')
                if mutation == 'bad-declared-hash':
                    old = evidence.sha256(self.downloads['example_2.0.orig.tar.xz']).encode()
                    self.downloads['example_2.0-3.dsc'] = self.downloads['example_2.0-3.dsc'].replace(old, b'f' * 64)
                if mutation == 'missing-patch': del self.downloads['example_2.0-3.debian.tar.xz']
                if mutation == 'missing-descriptor': del self.downloads['example_2.0-3.dsc']
                for purl, row in self.reviews['packages'].items():
                    row['archives'] = [{'url': 'https://example.test/' + name, 'sha256': evidence.sha256(content)}
                                       for name, content in self.downloads.items()]
                    self.policy['packages'][purl]['source_archives_sha256'] = evidence.archive_fingerprint(row['archives'])
                self.save()
                with self.assertRaises(ValueError): self.run_check()
                self.assertFalse((self.assets / 'connect-corresponding-source.json').exists())
                self.assertFalse((self.assets / 'connect-os-license-materials.tar.gz').exists())

    def test_openpgp_signature_headers_are_not_debian_version_fields(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory))
            name = 'example_2.0-3.dsc'
            self.downloads[name] += b'-----BEGIN PGP SIGNATURE-----\nVersion: Fixture GnuPG\n\nfixture\n-----END PGP SIGNATURE-----\n'
            for purl, row in self.reviews['packages'].items():
                for source in row['archives']:
                    if source['url'].endswith(name): source['sha256'] = evidence.sha256(self.downloads[name])
                self.policy['packages'][purl]['source_archives_sha256'] = evidence.archive_fingerprint(row['archives'])
            self.save(); self.run_check()

    def test_existing_evidence_cannot_be_silently_overwritten(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory)); path = self.assets / 'connect-os-license-materials.tar.gz'
            path.write_bytes(b'previous different artifact')
            with self.assertRaises(ValueError): self.run_check()
            self.assertEqual(b'previous different artifact', path.read_bytes())

    def test_unversioned_duplicate_or_foreign_distribution_package_urls_are_rejected(self):
        for purl in ('pkg:deb/ubuntu/example',
                     'pkg:deb/ubuntu/example@2?arch=amd64&arch=arm64&distro=ubuntu-24.04',
                     'pkg:deb/ubuntu/example@2?arch=amd64&distro=debian-12',
                     'pkg:deb/ubuntu/example@2?arch=amd64&distro=ubuntu-24.04&epoch=01',
                     'pkg:deb/ubuntu/../example@2?arch=amd64&distro=ubuntu-24.04'):
            with self.subTest(purl=purl), self.assertRaises(ValueError): evidence.package_identity(purl)

    def test_duplicate_standard_texts_or_source_archives_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory))
            with self.assertRaises(ValueError): evidence.standard_fingerprint(self.policy['standard_licenses'] * 2)
            row = next(iter(self.reviews['packages'].values()))
            with self.assertRaises(ValueError): evidence.archive_fingerprint(row['archives'] * 2)

    def test_unsafe_image_name_or_symlink_asset_directory_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory); self.fixture(root)
            with self.assertRaises(ValueError): sources.check('../outside', self.assets, self.review)
            link = root / 'linked'; link.symlink_to(self.assets)
            with self.assertRaises(ValueError): sources.check('connect', link, self.review)

    def test_committed_review_materials_are_self_contained_for_all_eighteen_package_urls(self):
        root = Path(__file__).parents[3]
        policy = evidence.load(root / 'third-party/os-license-supplements.json')
        reviews = json.loads((root / 'third-party/container-sources.json').read_bytes())['packages']
        self.assertEqual(18, len(policy['packages']))
        self.assertEqual(14, len(policy['standard_licenses']))
        for purl, record in policy['packages'].items():
            component = {'purl': purl, 'name': record['name'], 'version': record['version']}
            actual, materials = evidence.supplement(component, record['architecture'], policy,
                reviews[purl], root / 'third-party')
            self.assertEqual(15, len(materials))
            self.assertEqual(record['notice']['sha256'], actual['notice_sha256'])

    def test_git_checkout_with_windows_line_endings_keeps_exact_notice_bytes(self):
        attributes = (Path(__file__).parents[3] / '.gitattributes').read_bytes()
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory); source = root / 'source'; source.mkdir()
            def git(*args):
                subprocess.run(['git', *args], check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            git('-C', str(source), 'init', '-q')
            (source / '.gitattributes').write_bytes(attributes)
            notice = source / 'third-party/os-notices/fixture.txt'; notice.parent.mkdir(parents=True)
            original = b'Exact upstream notice.\nSecond line.\n'
            notice.write_bytes(original)
            git('-C', str(source), 'add', '.')
            git('-C', str(source), '-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '-qm', 'fixture')
            checkout = root / 'checkout'
            git('-c', 'core.autocrlf=true', 'clone', '-q', str(source), str(checkout))
            self.assertEqual(original, (checkout / notice.relative_to(source)).read_bytes())


if __name__ == '__main__':
    unittest.main()
