import base64
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import textwrap
from types import SimpleNamespace
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("public_pins", Path(__file__).parents[1] / "public_image_pins.py")
public_pins = importlib.util.module_from_spec(spec)
spec.loader.exec_module(public_pins)


def source_files():
    files = {"release.json": (json.dumps({"repository": public_pins.REPOSITORY,
                                         "version": "1.0.0"}).encode(), False),
             "unchanged": (b"keep executable\n", True)}
    defaults = b"# Keep comments\r\nOTHER=unchanged\r\n" + b"".join(
        (public_pins.pins.image_key(name) + '= "__PUBLIC_RELEASE_REQUIRED__" # image\r\n').encode()
        for name in public_pins.pins.IMAGE_NAMES)
    files.update({path: (defaults, False) for path in public_pins.DEFAULTS})
    return with_manifest(files)


def with_manifest(files):
    files = dict(files)
    inventory = {path: {"sha256": hashlib.sha256(data).hexdigest(), "executable": executable}
                 for path, (data, executable) in files.items() if path != public_pins.MANIFEST}
    files[public_pins.MANIFEST] = ((json.dumps({"schemaVersion": 1, "files": inventory},
                                            sort_keys=True, indent=2) + "\n").encode(), False)
    return files


def lock_bytes(revision, digest="a" * 64):
    return (json.dumps({"schemaVersion": 1, "sourceRevision": revision,
                       "images": {name: public_pins.PREFIX + name + "@sha256:" + digest
                                  for name in public_pins.pins.IMAGE_NAMES}}, indent=2) + "\n").encode()


def write_files(root, files):
    for path, (data, executable) in files.items():
        target = root / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        target.chmod(0o755 if executable else 0o644)


class PublicPinTests(unittest.TestCase):
    def test_private_published_release_transfers_pins_without_rebuilding(self):
        workflow = (Path(__file__).parents[3] / '.github/workflows/release.yml').read_text()
        self.assertIn('types: [published]', workflow)
        self.assertIn("github.repository == 'OpenParrotAi/openparrot-backend-staging'", workflow)
        self.assertIn('environment: public-release', workflow)
        self.assertIn('repositories: openparrot-backend\n', workflow)
        self.assertIn('run: python3 scripts/publication/github_handoff.py', workflow)
        self.assertNotIn('build_images.sh', workflow)
        self.assertNotIn('  push:', workflow)

    def test_app_token_is_passed_as_environment_only_git_authentication(self):
        revision = 'b' * 40
        token = 'fixture-installation-token'
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': public_pins.REPOSITORY,
                                     'GITHUB_REF': 'refs/tags/v1.0.0', 'GH_TOKEN': token}, clear=True), \
             patch.object(sys, 'argv', ['public_image_pins.py']), \
             patch.object(public_pins, 'git', return_value=(revision + '\n').encode()) as git, \
             patch.object(public_pins, 'tree', return_value=source_files()), \
             patch.object(public_pins, 'published_lock', return_value=lock_bytes(revision)), \
             patch.object(public_pins, 'sync') as sync:
            public_pins.main()
        env = sync.call_args.kwargs['env']
        self.assertEqual(env['GIT_CONFIG_KEY_0'], 'http.https://github.com/.extraheader')
        header = env['GIT_CONFIG_VALUE_0']
        self.assertEqual(base64.b64decode(header.removeprefix('Authorization: Basic ')).decode(),
                         'x-access-token:' + token)
        self.assertEqual(sync.call_args.args[0], 'https://github.com/OpenParrotAi/openparrot-backend.git')
        self.assertTrue(all('config' not in call.args for call in git.call_args_list))

    def test_updates_all_defaults_losslessly_and_binds_manifest(self):
        files = source_files()
        raw = lock_bytes("b" * 40)
        updated = public_pins.prepare_tree(files, raw, "b" * 40)
        self.assertEqual(updated[public_pins.LOCK], (raw, False))
        self.assertEqual(updated["unchanged"], files["unchanged"])
        for path in public_pins.DEFAULTS:
            self.assertIn(b"# Keep comments\r\nOTHER=unchanged\r\n", updated[path][0])
            for name, reference in json.loads(raw)["images"].items():
                self.assertIn((public_pins.pins.image_key(name) + '= "' + reference + '" # image\r\n').encode(), updated[path][0])
        self.assertEqual(updated, with_manifest(updated))

    def test_rejects_bad_locks_and_source_manifest(self):
        raw = lock_bytes("b" * 40)
        variants = [raw.replace(b'"schemaVersion": 1', b'"schemaVersion": true'),
                    raw.replace(b'b' * 40, b'c' * 40),
                    raw.replace(b'ghcr.io/openparrotai', b'unknown.example/images'),
                    raw.replace(b'a' * 64, b'0' * 64),
                    raw.replace(b'a' * 64, b'bad'),
                    raw.replace(b'"schemaVersion": 1', b'"schemaVersion": 1, "schemaVersion": 1')]
        missing = json.loads(raw)
        del missing["images"]["connect"]
        variants.append(json.dumps(missing).encode())
        extra = json.loads(raw)
        extra["images"]["unexpected"] = "unexpected"
        variants.append(json.dumps(extra).encode())
        for invalid in variants:
            with self.subTest(invalid=invalid[:60]):
                with self.assertRaises((ValueError, public_pins.pins.UpdateError)):
                    public_pins.prepare_tree(source_files(), invalid, "b" * 40)
        files = source_files()
        files["unchanged"] = (b"tampered", True)
        with self.assertRaisesRegex(ValueError, "manifest"):
            public_pins.prepare_tree(files, raw, "b" * 40)

    def test_missing_or_duplicate_assignment_is_rejected(self):
        for value in (b"OTHER=1\n", source_files()[public_pins.DEFAULTS[0]][0] * 2):
            files = source_files()
            files[public_pins.DEFAULTS[0]] = (value, False)
            with self.assertRaises(public_pins.pins.UpdateError):
                public_pins.prepare_tree(with_manifest(files), lock_bytes("b" * 40), "b" * 40)

    def fixture(self, directory):
        root = Path(directory)
        remote, work = root / "remote.git", root / "work"
        public_pins.git(root, "init", "--bare", "-q", str(remote))
        public_pins.git(root, "init", "-q", str(work))
        public_pins.git(work, "config", "user.name", "Test")
        public_pins.git(work, "config", "user.email", "test@example.invalid")
        write_files(work, source_files())
        public_pins.git(work, "add", ".")
        public_pins.git(work, "commit", "-qm", "source")
        revision = public_pins.git(work, "rev-parse", "HEAD").decode().strip()
        public_pins.git(work, "tag", "v1.0.0")
        public_pins.git(work, "remote", "add", "origin", str(remote))
        public_pins.git(work, "push", "origin", "HEAD:main", "refs/tags/v1.0.0")
        return remote, work, revision

    def test_publish_retry_and_immutable_tag(self):
        with tempfile.TemporaryDirectory() as directory:
            remote, _, revision = self.fixture(directory)
            self.assertTrue(public_pins.sync(str(remote), revision, lock_bytes(revision)))
            self.assertFalse(public_pins.sync(str(remote), revision, lock_bytes(revision)))
            head = public_pins.git(remote, "rev-parse", "main").decode().strip()
            public_pins.verify_pin_commit(remote, head, revision)
            self.assertEqual(public_pins.git(remote, "rev-parse", "v1.0.0").decode().strip(), revision)
            with self.assertRaisesRegex(ValueError, "differs"):
                public_pins.sync(str(remote), revision, lock_bytes(revision, "c" * 64))

    def test_extra_changes_and_modes_in_pin_commit_are_rejected(self):
        for changed_path in ("unchanged", public_pins.MANIFEST):
            with self.subTest(path=changed_path), tempfile.TemporaryDirectory() as directory:
                remote, work, revision = self.fixture(directory)
                expected = public_pins.prepare_tree(source_files(), lock_bytes(revision), revision)
                data, executable = expected[changed_path]
                expected[changed_path] = (data, not executable)
                write_files(work, expected)
                public_pins.git(work, "add", ".")
                public_pins.git(work, "commit", "-qm", "unexpected mode")
                with self.assertRaisesRegex(ValueError, "Unexpected changes"):
                    public_pins.verify_pin_commit(work, "HEAD", revision)

    def test_concurrent_new_release_is_not_overwritten(self):
        with tempfile.TemporaryDirectory() as directory:
            remote, work, revision = self.fixture(directory)
            newer = source_files()
            newer["release.json"] = (json.dumps({"repository": public_pins.REPOSITORY, "version": "1.0.1"}).encode(), False)
            write_files(work, with_manifest(newer))
            public_pins.git(work, "add", ".")
            public_pins.git(work, "commit", "-qm", "new source")
            public_pins.git(work, "tag", "v1.0.1")
            new_revision = public_pins.git(work, "rev-parse", "HEAD")
            original = public_pins.git
            raced = False

            def race(root, *args, **kwargs):
                nonlocal raced
                if args[0] == "push" and not raced:
                    raced = True
                    original(work, "push", "origin", "HEAD:main", "refs/tags/v1.0.1")
                return original(root, *args, **kwargs)

            with patch.object(public_pins, "git", side_effect=race):
                self.assertFalse(public_pins.sync(str(remote), revision, lock_bytes(revision)))
            self.assertTrue(raced)
            self.assertEqual(original(remote, "rev-parse", "main"), new_revision)

    def test_unexpected_main_same_version_is_not_overwritten(self):
        with tempfile.TemporaryDirectory() as directory:
            remote, work, revision = self.fixture(directory)
            (work / "unexpected").write_text("do not overwrite")
            public_pins.git(work, "add", ".")
            public_pins.git(work, "commit", "-qm", "unexpected")
            public_pins.git(work, "push", "origin", "HEAD:main")
            with self.assertRaises((ValueError, KeyError)):
                public_pins.sync(str(remote), revision, lock_bytes(revision))

    def test_downloads_published_asset_without_forwarding_credentials(self):
        asset = lock_bytes("b" * 40)
        response = {"draft": False, "tag_name": "v1.0.0"}
        with patch.dict(sys.modules, {"release": SimpleNamespace(request=lambda *args: response)}), \
             patch.object(public_pins.urllib.request, "urlopen", return_value=io.BytesIO(asset)) as download:
            self.assertEqual(public_pins.published_lock("v1.0.0"), asset)
            self.assertEqual(download.call_args.args, (
                "https://github.com/OpenParrotAi/openparrot-backend/releases/download/v1.0.0/backend-images.lock.json",))

    def test_unpublished_or_mismatched_release_never_downloads_lock(self):
        for response in (None, {"draft": True, "tag_name": "v1.0.0"},
                         {"draft": False, "tag_name": "v2.0.0"}):
            with self.subTest(response=response), \
                 patch.dict(sys.modules, {"release": SimpleNamespace(request=lambda *args: response)}), \
                 patch.object(public_pins.urllib.request, "urlopen") as download:
                with self.assertRaisesRegex(ValueError, "published release"):
                    public_pins.published_lock("v1.0.0")
                download.assert_not_called()

    def test_oversized_asset_is_rejected(self):
        response = {"draft": False, "tag_name": "v1.0.0"}
        with patch.dict(sys.modules, {"release": SimpleNamespace(request=lambda *args: response)}), \
             patch.object(public_pins.urllib.request, "urlopen", return_value=io.BytesIO(b"x" * 65537)):
            with self.assertRaisesRegex(ValueError, "too large"):
                public_pins.published_lock("v1.0.0")

    def test_remote_symlink_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            _, work, _ = self.fixture(directory)
            (work / "unsafe").symlink_to("/tmp/outside")
            public_pins.git(work, "add", ".")
            public_pins.git(work, "commit", "-qm", "symlink")
            with self.assertRaisesRegex(ValueError, "regular files"):
                public_pins.tree(work, "HEAD")

    def test_second_pin_commit_and_modified_digest_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            remote, work, revision = self.fixture(directory)
            public_pins.sync(str(remote), revision, lock_bytes(revision))
            public_pins.git(work, "fetch", "origin", "main")
            public_pins.git(work, "checkout", "-q", "FETCH_HEAD")
            public_pins.git(work, "commit", "--allow-empty", "-qm", "second pin commit")
            with self.assertRaisesRegex(ValueError, "direct child"):
                public_pins.verify_pin_commit(work, "HEAD", revision)
            public_pins.git(work, "checkout", "-q", revision)
            changed = public_pins.prepare_tree(source_files(), lock_bytes(revision), revision)
            changed[public_pins.LOCK] = (lock_bytes(revision, "c" * 64), False)
            write_files(work, changed)
            public_pins.git(work, "add", ".")
            public_pins.git(work, "commit", "-qm", "lock disagrees with defaults")
            with self.assertRaisesRegex(ValueError, "Unexpected changes"):
                public_pins.verify_pin_commit(work, "HEAD", revision)


if __name__ == "__main__":
    unittest.main()
