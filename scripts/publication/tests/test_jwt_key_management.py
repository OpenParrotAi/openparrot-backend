import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).parents[3] / "deployments/common/scripts/manage-jwt-keys.sh"


@unittest.skipUnless(shutil.which("openssl"), "requires the deployment OpenSSL prerequisite")
class JwtKeyManagementTests(unittest.TestCase):
    def test_missing_hex_decoder_preserves_existing_public_keys(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            key_root = root / "jwt"
            public = key_root / "public"
            public.mkdir(parents=True)
            jwks = public / "jwks.json"
            jwks.write_text('{"keys":[]}\n')
            binary = root / "bin"
            binary.mkdir()
            (binary / "openssl").symlink_to(shutil.which("openssl"))
            result = subprocess.run(["/bin/sh", str(SCRIPT), "rebuild", str(key_root)],
                                    env=dict(os.environ, PATH=str(binary)), capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertIn("xxd is required", result.stderr)
            self.assertEqual('{"keys":[]}\n', jwks.read_text())

    def test_empty_modulus_encoding_cannot_replace_existing_public_keys(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            key_root = root / "jwt"
            private = key_root / "private"
            public = key_root / "public"
            private.mkdir(parents=True)
            public.mkdir()
            jwks = public / "jwks.json"
            jwks.write_text('{"keys":[]}\n')
            subprocess.run([shutil.which("openssl"), "genpkey", "-algorithm", "RSA",
                            "-pkeyopt", "rsa_keygen_bits:3072", "-out", str(private / "test.pem")],
                           check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            binary = root / "bin"
            binary.mkdir()
            decoder = binary / "xxd"
            decoder.write_text("#!/bin/sh\nexit 0\n")
            decoder.chmod(0o755)
            result = subprocess.run(["/bin/sh", str(SCRIPT), "rebuild", str(key_root)],
                                    env=dict(os.environ, PATH=str(binary) + os.pathsep + os.environ["PATH"]),
                                    capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertIn("JWT public-key encoding failed", result.stderr)
            self.assertEqual('{"keys":[]}\n', jwks.read_text())
            self.assertEqual([], list(public.glob("jwks.json.tmp.*")))
