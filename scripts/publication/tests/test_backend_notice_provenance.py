import base64
import hashlib
import json
from pathlib import Path
import shutil
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0,str(Path(__file__).parents[1]))
import notices

ROOT=Path(__file__).parents[3]
PACKAGES=[('MailKit','4.18.2'),('MimeKit','4.18.2'),
 ('Microsoft.AspNetCore.DataProtection.EntityFrameworkCore','10.0.13'),
 ('Microsoft.EntityFrameworkCore','10.0.13'),('Microsoft.EntityFrameworkCore.Abstractions','10.0.13'),
 ('Microsoft.EntityFrameworkCore.Analyzers','10.0.13'),('System.Security.Cryptography.Pkcs','10.0.13')]


class BackendNoticeTests(unittest.TestCase):
    def test_exact_upstream_notices_have_hashes_and_package_source_identity(self):
        for name,version in PACKAGES:
            with self.subTest(package=name):
                directory=ROOT/'third-party'/f'{name}-{version}'
                license=(directory/'LICENSE').read_bytes()
                proof=json.loads((directory/'SOURCE.json').read_text())
                self.assertEqual(proof['package'],name)
                self.assertEqual(proof['version'],version)
                self.assertEqual(proof['sha256'],hashlib.sha256(license).hexdigest())
                self.assertIn(b'Permission is hereby granted, free of charge',license)
                self.assertEqual(proof['packageLicense'],'MIT')
                self.assertRegex(proof['source_commit'],r'^[a-f0-9]{40}$')
                self.assertIn('/'+proof['source_commit']+'/',proof['url'])
                self.assertTrue(proof['url'].startswith('https://raw.githubusercontent.com/'))
                self.assertEqual(proof['package_url'],f'https://api.nuget.org/v3-flatcontainer/{name.lower()}/{version}/{name.lower()}.{version}.nupkg')
                self.assertEqual(len(base64.b64decode(proof['package_sha512'])),64)
                self.assertTrue(proof['package_retrieved_from_official_nuget_and_matches_restored_archive'])
                if name in ('MailKit','MimeKit'):
                    self.assertEqual(proof['source_commit_evidence'],'SourceLink URL embedded in the exact NuGet portable PDB')
                    self.assertRegex(proof['portable_pdb_sha256'],r'^[a-f0-9]{64}$')
                else:
                    self.assertEqual(proof['source_commit_evidence'],'NuGet repository commit')

    def test_collection_includes_all_seven_missing_package_notices_and_provenance(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory)
            cache=root/'cache';vendor=root/'third-party';vendor.mkdir()
            assets=root/'services/Example/obj/project.assets.json';assets.parent.mkdir(parents=True)
            libraries={name+'/'+version:{'type':'package'} for name,version in PACKAGES}
            assets.write_text(json.dumps({'libraries':libraries}))
            for name,version in PACKAGES:
                location=cache/name.lower()/version;location.mkdir(parents=True)
                (location/(name+'.nuspec')).write_text('<package><metadata><license type="expression">MIT</license></metadata></package>')
                shutil.copytree(ROOT/'third-party'/f'{name}-{version}',vendor/f'{name}-{version}')
            output=root/'notices'
            with patch.dict('os.environ',{'NUGET_PACKAGES':str(cache)}):
                notices.collect(root,output,'backend')
                records=json.loads((output/'dependencies.json').read_text())
                self.assertEqual({r['name'] for r in records},{name for name,_ in PACKAGES})
                self.assertTrue(all(r['provenance']['source_commit'] for r in records))
                shutil.rmtree(vendor/'MailKit-4.18.2')
                with self.assertRaisesRegex(ValueError,'MailKit/4.18.2'):
                    notices.collect(root,root/'missing-output','backend')
