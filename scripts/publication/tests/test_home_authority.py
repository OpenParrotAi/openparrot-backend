import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).parents[3] / 'deployments/common/scripts/generate-home-certificate.sh'


@unittest.skipUnless(shutil.which('openssl'), 'requires deployment OpenSSL')
class HomeAuthorityTests(unittest.TestCase):
    def generate(self, root):
        result = subprocess.run(['/bin/sh', str(SCRIPT), str(root), 'openparrot.home.arpa'], capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)

    def test_ca_signer_is_outside_runtime_mount_and_leaf_verifies(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.generate(root)
            authority = root / 'offline/home-ingress'
            self.assertFalse((root / 'public/openparrot-home-ca.key').exists())
            self.assertEqual(0o700, authority.stat().st_mode & 0o777)
            self.assertEqual(0o600, (authority / 'openparrot-home-ca.key').stat().st_mode & 0o777)
            verified = subprocess.run(['openssl', 'verify', '-x509_strict', '-purpose', 'sslserver',
                                       '-verify_hostname', 'openparrot.home.arpa', '-CAfile', str(root / 'public/openparrot-home-ca.crt'),
                                       str(root / 'public/openparrot-home.crt')], capture_output=True)
            self.assertEqual(0, verified.returncode)

    def test_legacy_signer_moves_without_reissuing_trusted_certificates(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.generate(root)
            signer = root / 'offline/home-ingress/openparrot-home-ca.key'
            key = signer.read_bytes()
            leaf = (root / 'public/openparrot-home.crt').read_bytes()
            ca = (root / 'public/openparrot-home-ca.crt').read_bytes()
            signer.rename(root / 'public/openparrot-home-ca.key')
            self.generate(root)
            self.assertEqual(key, signer.read_bytes())
            self.assertEqual(leaf, (root / 'public/openparrot-home.crt').read_bytes())
            self.assertEqual(ca, (root / 'public/openparrot-home-ca.crt').read_bytes())
            self.assertFalse((root / 'public/openparrot-home-ca.key').exists())
            self.generate(root)
            self.assertEqual(leaf, (root / 'public/openparrot-home.crt').read_bytes())

    def test_mismatching_offline_signer_preserves_legacy_material(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.generate(root)
            signer = root / 'offline/home-ingress/openparrot-home-ca.key'
            original = signer.read_bytes()
            legacy = root / 'public/openparrot-home-ca.key'
            signer.rename(legacy)
            signer.write_bytes(b'unrelated-authority')
            result = subprocess.run(['/bin/sh', str(SCRIPT), str(root), 'openparrot.home.arpa'], capture_output=True)
            self.assertNotEqual(0, result.returncode)
            self.assertEqual(original, legacy.read_bytes())
            self.assertEqual(b'unrelated-authority', signer.read_bytes())

    def test_partial_restore_cannot_silently_replace_trusted_ca(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.generate(root)
            ca = (root / 'public/openparrot-home-ca.crt').read_bytes()
            signer = (root / 'offline/home-ingress/openparrot-home-ca.key').read_bytes()
            (root / 'public/openparrot-home.crt').unlink()
            result = subprocess.run(['/bin/sh', str(SCRIPT), str(root), 'openparrot.home.arpa'], capture_output=True)
            self.assertNotEqual(0, result.returncode)
            self.assertEqual(ca, (root / 'public/openparrot-home-ca.crt').read_bytes())
            self.assertEqual(signer, (root / 'offline/home-ingress/openparrot-home-ca.key').read_bytes())
