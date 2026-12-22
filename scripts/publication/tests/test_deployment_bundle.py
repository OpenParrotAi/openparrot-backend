import importlib.util
from pathlib import Path
import tempfile
import unittest
import sys
import json
import tarfile
import shutil
import re
import posixpath
import urllib.parse
from unittest import mock

sys.path.insert(0,str(Path(__file__).parents[1]))

spec=importlib.util.spec_from_file_location('bundle',Path(__file__).parents[1]/'deployment_bundle.py')
bundle=importlib.util.module_from_spec(spec)
spec.loader.exec_module(bundle)


class DeploymentTests(unittest.TestCase):
    def test_bundle_links_are_local_or_release_pinned(self):
        with tempfile.TemporaryDirectory() as directory:
            stage = Path(directory)
            (stage / 'common').mkdir()
            (stage / 'common/guide.md').write_text('guide')
            (stage / 'README.md').write_text(
                '[local](common/guide.md) [architecture](../docs/architecture/architecture.md#components)')
            (stage / 'RELEASE-NOTES-DEPLOYMENT.md').write_text('[projects](docs/guides/projects.md)')
            bundle.rewrite_bundle_documentation(stage, '0.9.0')
            self.assertIn('[local](common/guide.md)', (stage / 'README.md').read_text())
            self.assertIn('/blob/v0.9.0/docs/architecture/architecture.md#components',
                          (stage / 'README.md').read_text())
            self.assertIn('/blob/v0.9.0/docs/guides/projects.md',
                          (stage / 'RELEASE-NOTES-DEPLOYMENT.md').read_text())

    def test_requires_complete_real_trusted_registry_digests(self):
        with tempfile.TemporaryDirectory() as directory:
            path=Path(directory)/'images'
            lines=[f'ghcr.io/openparrotai/openparrot-{name}@sha256:'+('a'*64) for name in sorted(bundle.NAMES)]
            path.write_text('\n'.join(lines))
            self.assertEqual(set(bundle.load_images(path)),bundle.NAMES)
            for invalid in (lines[:-1],lines+[lines[0]],[line.replace('a'*64,'0'*64) for line in lines],
                            [line.replace('ghcr.io/openparrotai','private.example') for line in lines]):
                path.write_text('\n'.join(invalid))
                with self.assertRaises(ValueError): bundle.load_images(path)

    def test_bundle_is_self_describing_and_catalog_is_bound_to_bytes(self):
        images={name:f'ghcr.io/openparrotai/openparrot-{name}@sha256:'+('a'*64)
                for name in bundle.NAMES}
        with tempfile.TemporaryDirectory() as directory:
            fixture=Path(directory)/'source'
            fixture.mkdir()
            root=Path(__file__).parents[3]
            shutil.copytree(root/'deployments',fixture/'deployments')
            for name in ('release.json','LICENSE','NOTICE','RELEASE-NOTES-DEPLOYMENT.md'):
                shutil.copyfile(root/name,fixture/name)
            policy_path=fixture/'deployments/release-compatibility.json'
            policy_bytes=policy_path.read_bytes()
            source_versions=json.loads(policy_bytes)['inPlaceFromVersions']
            # Collected dependency notices are generated and ignored by Git.
            # Structural packaging tests use their own explicit notice fixture.
            notices=fixture/'THIRD-PARTY-LICENSES'
            notices.mkdir()
            notice=b'Synthetic dependency notice for the packaging test only.\n'
            (notices/'test-notice.txt').write_bytes(notice)
            output=Path(directory)/'output'
            with mock.patch.object(bundle.subprocess,'check_output',return_value='b'*40):
                bundle.bundle(fixture,images,output)
            catalog=json.loads((output/'openparrot-deployment-release.json').read_text())
            artifact=output/catalog['publishedArtifact']['name']
            self.assertEqual(catalog['publishedArtifact']['size'],artifact.stat().st_size)
            import hashlib
            self.assertEqual(catalog['publishedArtifact']['sha256'],hashlib.sha256(artifact.read_bytes()).hexdigest())
            with tarfile.open(artifact) as archive:
                lock = json.load(archive.extractfile('openparrot/common/backend-images.lock.json'))
                self.assertEqual(lock, json.loads((output/'backend-images.lock.json').read_text()))
                self.assertEqual(lock['images'], images)
                self.assertEqual(lock['sourceRevision'], 'b' * 40)
                for scenario in bundle.SCENARIOS:
                    traefik = archive.extractfile(f'openparrot/{scenario}/defaults/traefik.yml').read().decode()
                    self.assertIn('Path(`/api/client-compatibility`)', traefik, scenario)
                    self.assertNotIn('PathPrefix(`/api/client-compatibility`)', traefik, scenario)
                    defaults = archive.extractfile(f'openparrot/{scenario}/defaults/openparrot.env').read().decode()
                    for name, reference in images.items():
                        key = 'OPENPARROT_' + name.upper().replace('-', '_') + '_IMAGE'
                        self.assertEqual(re.findall(r'^' + key + r'=(.*)$', defaults, re.MULTILINE), [reference])
                release=json.load(archive.extractfile('openparrot/deployment-release.json'))
                self.assertEqual(policy_bytes,policy_path.read_bytes())
                self.assertEqual(list(dict.fromkeys(source_versions+[release['releaseVersion']])),
                                 release['compatibility']['inPlaceFromVersions'])
                schema=json.load(archive.extractfile('openparrot/common/environment-schema.json'))
                # Every shipped guide must work from the standalone bundle.
                names = set(archive.getnames())
                self.assertIn('openparrot/RELEASE-NOTES-DEPLOYMENT.md', names)
                self.assertFalse(any(name.endswith('.de.md') for name in names))
                self.assertIn('openparrot/common/operations/guided-updates.md', names)
                self.assertNotIn('openparrot/common/operations/deployment-updates.md', names)
                for member in archive.getmembers():
                    if not member.name.endswith('.md') or not member.isfile():
                        continue
                    text = archive.extractfile(member).read().decode()
                    for target in re.findall(r'\[[^\]]*\]\(([^\s)]+)\)', text):
                        url = urllib.parse.urlsplit(target)
                        if url.scheme or url.netloc or not url.path:
                            continue
                        resolved = posixpath.normpath(posixpath.join(posixpath.dirname(member.name), url.path))
                        self.assertIn(resolved, names, member.name + ' -> ' + target)
                self.assertEqual(notice,archive.extractfile(
                    'openparrot/THIRD-PARTY-LICENSES/test-notice.txt').read())
            self.assertEqual(release['releaseVersion'], json.loads((fixture/'release.json').read_text())['version'])
            expected_contract=json.loads((fixture/'release.json').read_text())['apiContract']
            self.assertEqual(release['apiContract'],expected_contract)
            self.assertEqual(release['minimumAppVersion'],'0.9.0')
            self.assertEqual(catalog['apiContract'],expected_contract)
            self.assertEqual(catalog['minimumAppVersion'],'0.9.0')
            self.assertEqual(release['compatibility']['postgresMajor'],18)
            self.assertTrue(release['managedFiles']['openparrot']['mode'] & 0o111)
            variable=schema['scenarios']['home']['variables']['OPENPARROT_POSTGRES_PASSWORD']
            self.assertTrue(variable['required'])
            self.assertTrue(variable['secret'])

    def test_invalid_target_version_cannot_create_a_bundle(self):
        for version in (None,17,'0.9.2/../../other','latest'):
            with self.subTest(version=version),tempfile.TemporaryDirectory() as directory:
                root=Path(directory);(root/'deployments').mkdir()
                policy=Path(__file__).parents[3]/'deployments/release-compatibility.json'
                shutil.copyfile(policy,root/'deployments/release-compatibility.json')
                (root/'release.json').write_text(json.dumps({'version':version}))
                output=root/'output'
                with mock.patch.object(bundle.subprocess,'check_output') as git:
                    with self.assertRaises(ValueError):bundle.bundle(root,{},output)
                    git.assert_not_called()
                self.assertFalse(output.exists())

    def test_bundle_rejects_an_empty_source_compatibility_policy(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory); (root/'deployments').mkdir()
            source=Path(__file__).parents[3]
            shutil.copyfile(source/'release.json',root/'release.json')
            policy=json.loads((source/'deployments/release-compatibility.json').read_text())
            policy['inPlaceFromVersions']=[]
            (root/'deployments/release-compatibility.json').write_text(json.dumps(policy))
            with mock.patch.object(bundle.subprocess,'check_output') as git:
                with self.assertRaisesRegex(ValueError,'compatibility policy'):
                    bundle.bundle(root,{},root/'output')
                git.assert_not_called()


if __name__=='__main__': unittest.main()
