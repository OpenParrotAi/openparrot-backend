import importlib.util
import hashlib
import io
import json
from pathlib import Path
import tempfile
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0,str(Path(__file__).parents[1]))

spec=importlib.util.spec_from_file_location('sources',Path(__file__).parents[1]/'check_image_sources.py')
sources=importlib.util.module_from_spec(spec);spec.loader.exec_module(sources)
spec=importlib.util.spec_from_file_location('local',Path(__file__).parents[1]/'local_source.py')
local=importlib.util.module_from_spec(spec);spec.loader.exec_module(local)

class PublicImageTests(unittest.TestCase):
    def source_fixture(self, root, archives):
        purl='pkg:deb/ubuntu/example@1?arch=amd64'
        component={'purl':purl,'licenses':[{'license':{'id':'GPL-2.0-only'}}]}
        for arch in ('amd64','arm64'):
            (root/f'connect-{arch}.cdx.json').write_text(json.dumps({'components':[component]}))
        review=root/'review.json'
        review.write_text(json.dumps({'packages':{purl:{'reviewed_by':'test fixture','archives':archives}}}))
        return review,purl

    def test_debian_descriptor_and_archive_keep_matching_original_filenames(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory)
            contents={'example_1.dsc':b'Files:\n source.tar.xz\n','source.tar.xz':b'fixed source archive'}
            archives=[{'url':'https://example.test/'+name,'sha256':hashlib.sha256(data).hexdigest()}
                      for name,data in contents.items()]
            review,purl=self.source_fixture(root,archives)
            def download(url,**kwargs):return io.BytesIO(contents[url.rsplit('/',1)[-1]])
            with patch.object(sources.urllib.request,'urlopen',side_effect=download) as network:
                sources.check('connect',root,review)
                self.assertEqual(2,network.call_count)
                sources.check('connect',root,review)
                self.assertEqual(2,network.call_count)
            evidence=json.loads((root/'connect-corresponding-source.json').read_text())
            self.assertEqual(list(contents),evidence[purl])
            for name,data in contents.items():self.assertEqual(data,(root/name).read_bytes())

    def test_tampered_cached_archive_and_symlink_are_rejected_before_network(self):
        for symlink in (False,True):
            with self.subTest(symlink=symlink), tempfile.TemporaryDirectory() as directory:
                root=Path(directory);target=root/'outside';target.write_bytes(b'unchanged')
                path=root/'source.tar.xz'
                if symlink:path.symlink_to(target)
                else:path.write_bytes(b'changed cached archive')
                review,_=self.source_fixture(root,[{'url':'https://example.test/source.tar.xz',
                    'sha256':hashlib.sha256(b'expected').hexdigest()}])
                with patch.object(sources.urllib.request,'urlopen') as network:
                    with self.assertRaises(ValueError):sources.check('connect',root,review)
                    network.assert_not_called()
                self.assertEqual(b'unchanged',target.read_bytes())

    def test_unsafe_names_and_credential_bearing_urls_are_rejected_before_network(self):
        for suffix in ('%2e%2e%2fsource.tar.xz','%2Ftmp%2Fsource.tar.xz','source%5Cother.tar.xz',
                       'source.tar.xz?token=example','source.tar.xz#fragment','result.json'):
            with self.subTest(suffix=suffix),tempfile.TemporaryDirectory() as directory:
                root=Path(directory);review,_=self.source_fixture(root,[{
                    'url':'https://example.test/'+suffix,'sha256':'a'*64}])
                with patch.object(sources.urllib.request,'urlopen') as network:
                    with self.assertRaises(ValueError):sources.check('connect',root,review)
                    network.assert_not_called()
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);review,_=self.source_fixture(root,[{
                'url':'https://user:password@example.test/source.tar.xz','sha256':'a'*64}])
            with patch.object(sources.urllib.request,'urlopen') as network:
                with self.assertRaises(ValueError):sources.check('connect',root,review)
                network.assert_not_called()

    def test_bad_download_hash_writes_no_archive_or_success_manifest(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);review,_=self.source_fixture(root,[{
                'url':'https://example.test/source.tar.xz','sha256':'a'*64}])
            with patch.object(sources.urllib.request,'urlopen',return_value=io.BytesIO(b'wrong content')):
                with self.assertRaisesRegex(ValueError,'hash mismatch'):sources.check('connect',root,review)
            self.assertFalse((root/'source.tar.xz').exists())
            self.assertFalse((root/'connect-corresponding-source.json').exists())

    def test_redistributed_packages_require_complete_sources_before_download(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);review=root/'review.json'
            review.write_text('{"packages":{}}')
            for license in (None,'GPL-2.0-only','MPL-2.0'):
                component={'purl':'pkg:deb/debian/example@1?arch=amd64'}
                if license:component['licenses']=[{'license':{'id':license}}]
                for arch in ('amd64','arm64'):
                    (root/f'connect-{arch}.cdx.json').write_text(json.dumps({'components':[component]}))
                with patch.object(sources.urllib.request,'urlopen') as network:
                    with self.assertRaises(ValueError):sources.check('connect',root,review)
                    network.assert_not_called()

    def test_permissive_inventory_needs_no_source_download(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);review=root/'review.json'
            review.write_text('{"packages":{}}')
            for arch in ('amd64','arm64'):
                (root/f'connect-{arch}.cdx.json').write_text(json.dumps({'components':[{'purl':'pkg:apk/alpine/example@1','licenses':[{'license':{'id':'MIT'}}]}]}))
            sources.check('connect',root,review)
            self.assertEqual(json.loads((root/'connect-corresponding-source.json').read_text()),{})

    def test_local_stack_has_no_website_build_or_dependencies(self):
        config={'services':{'openparrotai-website':{'build':'../private'},'api':{'depends_on':{'openparrotai-website':{},'db':{}},'environment':{'Monitor__ExpectedServices':'openparrotai-website,api,db'}},'db':{},'other':{'depends_on':['db','openparrotai-website']}}}
        result=local.api_only(config)
        self.assertNotIn('openparrotai-website',result['services'])
        self.assertEqual(result['services']['api']['depends_on'],{'db':{}})
        self.assertEqual(result['services']['api']['environment']['Monitor__ExpectedServices'],'api,db')
        self.assertEqual(result['services']['other']['depends_on'],['db'])

if __name__=='__main__':unittest.main()
