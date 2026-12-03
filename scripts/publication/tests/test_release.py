import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import os
import hashlib
import sys
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1]))
from test_github_delivery import FakeGitHub

spec = importlib.util.spec_from_file_location('release', Path(__file__).parents[1] / 'release.py')
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


class ReleaseTests(unittest.TestCase):
    def test_archives_ignore_filesystem_timestamps(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory)
            source=root/'licenses';source.mkdir()
            file=source/'LICENSE';file.write_text('Upstream license')
            release.archive(root/'first.tar.gz',[source])
            os.utime(file,(123456789,123456789))
            release.archive(root/'second.tar.gz',[source])
            self.assertEqual((root/'first.tar.gz').read_bytes(),(root/'second.tar.gz').read_bytes())

    def test_checksums_cover_all_assets_and_are_repeatable(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory)
            (root/'installer.exe').write_bytes(b'installer')
            (root/'sbom.json').write_bytes(b'{}')
            release.checksums(root)
            first=(root/'SHA256SUMS').read_bytes()
            release.checksums(root)
            self.assertEqual(first,(root/'SHA256SUMS').read_bytes())
            self.assertEqual(len(first.splitlines()),2)

    def publish_fixture(self, directory, github):
        env={'GITHUB_REPOSITORY':'OpenParrotAi/openparrot-backend','GITHUB_REF':'refs/tags/v1.0.0'}
        with tempfile.TemporaryDirectory() as source, \
             patch.object(release,'validate',return_value={'repository':env['GITHUB_REPOSITORY'],'version':'1.0.0'}), \
             patch.object(release.subprocess,'check_output',return_value='a'*40), \
             patch.dict(os.environ,env), patch.object(release,'request',side_effect=github.request) as api, \
             patch.object(release,'download_github_asset',side_effect=github.download):
            (Path(source)/'RELEASE-NOTES.md').write_text('Fixture release notes')
            release.publish(source,directory)
            return api.call_args_list

    def test_published_release_never_changes_assets(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);(root/'source.tar.gz').write_bytes(b'source')
            release.checksums(root)
            github=FakeGitHub('1.0.0')
            github.value={'id':1,'tag_name':'v1.0.0','draft':False}
            github.blobs={p.name:p.read_bytes() for p in root.iterdir()}
            calls=self.publish_fixture(directory,github)
            self.assertTrue(all(c.args[0]=='GET' for c in calls))
            self.assertEqual(github.writes,[])

    def test_retry_uploads_only_missing_draft_assets(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);(root/'source.tar.gz').write_bytes(b'source')
            github=FakeGitHub('1.0.0')
            github.value={'id':1,'tag_name':'v1.0.0','draft':True}
            github.blobs={'source.tar.gz':b'source'}
            calls=self.publish_fixture(directory,github)
            uploads=[c for c in calls if c.args[0]=='POST']
            self.assertEqual(len(uploads),1)
            self.assertIn('name=SHA256SUMS',uploads[0].args[1])
            self.assertEqual(calls[-1].args[0],'PATCH')

    def test_changed_draft_asset_blocks_publication(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);(root/'asset').write_bytes(b'changed')
            github=FakeGitHub('1.0.0')
            github.value={'id':1,'tag_name':'v1.0.0','draft':True}
            github.blobs={'asset':b'original'}
            with self.assertRaises(ValueError):self.publish_fixture(directory,github)
            self.assertFalse(any(method=='PATCH' for method,_ in github.writes))

    def test_empty_assets_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaises(ValueError): release.checksums(directory)


if __name__=='__main__': unittest.main()
