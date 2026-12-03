import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import github_handoff as handoff
import release


class HandoffTests(unittest.TestCase):
    def test_only_notes_can_change_after_sealing(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            file = root / "installer"
            file.write_bytes(b"tested bytes")
            release.checksums(root)
            checksum = handoff.digest(root / "SHA256SUMS")
            handoff.verify_files(root, checksum)
            file.write_bytes(b"replacement")
            with self.assertRaises(ValueError):
                handoff.verify_files(root, checksum)
            release.checksums(root)
            with self.assertRaises(ValueError):
                handoff.verify_files(root, checksum)

    def test_private_publication_uses_approved_notes_and_pinned_git_objects(self):
        product = json.loads((Path(__file__).resolve().parents[3] / "release.json").read_text())["repository"]
        version, sha = "1.2.3", "a" * 40
        tag = "v" + version
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            assets = work / "assets"
            assets.mkdir()
            content = b"candidate"
            sums = (hashlib.sha256(content).hexdigest() + "  package\n").encode()
            event = {"action": "published", "repository": {"full_name": product + "-staging", "private": True},
                     "release": {"id": 5, "tag_name": tag, "draft": False, "body": "Edited notes"}}
            (work / "event").write_text(json.dumps(event))
            (work / "release.json").write_text(json.dumps({"repository": product, "version": version}))
            def api(method, path):
                if "/git/ref/" in path:
                    return {"object": {"type": "commit", "sha": sha}}
                if "/assets?" in path:
                    if "page=2" in path:
                        return []
                    return [{"name": n, "id": i, "size": len(data)}
                            for i, (n, data) in enumerate((("package", content), ("SHA256SUMS", sums)), 1)]
                if path.endswith("/releases/5"):
                    return event["release"]
                return {"full_name": product, "private": False, "archived": False}
            def download(repository, ident, dest, size):
                self.assertEqual(repository, product + "-staging")
                dest.write_bytes(content if ident == 1 else sums)
            env = {"GITHUB_EVENT_PATH": str(work / "event"), "GITHUB_EVENT_NAME": "release",
                   "GH_TOKEN": "out", "STAGING_READ_TOKEN": "in"}
            from contextlib import ExitStack, chdir
            with ExitStack() as stack, chdir(work), patch.dict(os.environ, env):
                for target, params in ((handoff.subprocess, {"check_output": lambda *a, **k: sha}),
                                       (handoff, {"request": api, "download_github_asset": download,
                                         "read_seal": lambda *a: (sha, hashlib.sha256(sums).hexdigest())})):
                    stack.enter_context(patch.multiple(target, **params))
                if product.endswith("-backend"):
                    stack.enter_context(patch("image_handoff.copy_images"))
                push = stack.enter_context(patch.object(handoff, "push_source"))
                deliver = stack.enter_context(patch.object(handoff, "deliver_github_release"))
                handoff.publish(assets)
                push.assert_called_once_with(product, sha, tag, sha)
                self.assertEqual(deliver.call_args.args[2:5], (sha, version, "Edited notes"))
