import hashlib
import json
import subprocess
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import image_handoff


class IndexCopyTests(unittest.TestCase):
    def copy(self, existing, architectures=("amd64", "arm64")):
        raw = json.dumps({"manifests": [{"platform": {"os": "linux", "architecture": a}} for a in architectures]}).encode()
        digest = "sha256:" + hashlib.sha256(raw).hexdigest()
        reads = iter((raw, existing, raw if existing is None else existing))
        def skopeo(args, **kwargs):
            if args[1] == "copy":
                self.assertIn("--all", args)
                self.assertIn("--preserve-digests", args)
                self.assertIn("docker://source@" + digest, args)
                self.copies += 1
                return subprocess.CompletedProcess(args, 0)
            data = next(reads)
            return subprocess.CompletedProcess(args, int(data is None), data, b"manifest unknown" if data is None else b"")
        self.copies = 0
        with patch.object(image_handoff.subprocess, "run", side_effect=skopeo):
            image_handoff.transfer("source", "target:v1", digest, "read.json", "write.json")

    def test_new_index_preserves_digest_and_platforms(self):
        self.copy(None)
        self.assertEqual(self.copies, 1)

    def test_collision_and_partial_index_are_rejected(self):
        for value, platforms in ((b"other image", ("amd64", "arm64")), (None, ("amd64",))):
            with self.assertRaises(ValueError):
                self.copy(value, platforms)
            self.assertEqual(self.copies, 0)
