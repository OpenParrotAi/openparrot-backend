import copy
import hashlib
import io
import os
import sys
from pathlib import Path
import tempfile
import unittest
import urllib.error
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).parents[1]))
import release as staging
import release


class FakeGitHub:
    def __init__(self, version, fail_upload=None):
        self.version = version
        self.fail_upload = fail_upload
        self.value = None
        self.blobs = {}
        self.writes = []

    def asset(self, name):
        data = self.blobs[name]
        return {"id": int.from_bytes(name.encode(), "big"), "name": name, "size": len(data),
                "digest": "sha256:" + hashlib.sha256(data).hexdigest()}

    def download(self, repository, asset_id, destination, size):
        name = next(name for name in self.blobs if self.asset(name)["id"] == asset_id)
        Path(destination).write_bytes(self.blobs[name])

    def request(self, method, path, data=None, **kwargs):
        if method == "GET":
            if "/git/ref/tags/" in path:
                return {"object": {"type": "commit", "sha": "a" * 40}}
            if path == "/repos/OpenParrotAi/openparrot-backend-publication-test":
                return {"id": 1449242212, "full_name": "OpenParrotAi/openparrot-backend-publication-test",
                        "private": True, "archived": False, "owner": {"login": "OpenParrotAi"}}
            if "page=2" in path:
                return []
            if "/assets?" in path:
                return [self.asset(name) for name in self.blobs]
            return [dict(self.value)] if self.value else []
        if method == "POST" and kwargs.get("raw"):
            if hasattr(data, "read"):
                data = data.read()
            from urllib.parse import parse_qs, urlsplit
            if self.fail_upload is not None and len(self.blobs) == self.fail_upload:
                raise RuntimeError("offline")
            name = parse_qs(urlsplit(path).query)["name"][0]
            if name in self.blobs:
                raise AssertionError("Existing asset uploaded again")
            self.blobs[name] = data
            self.writes.append((method, path))
            return self.asset(name)
        self.writes.append((method, path))
        if method == "POST":
            self.value = {"id": 2, **data}
        else:
            self.value.update(data)
        return dict(self.value)

class GitHubDeliveryTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.assets = Path(self.temporary.name)
        for name in ("transport-probe.json", "transport-probe-source.tar.gz", "SHA256SUMS"):
            (self.assets / name).write_bytes((name + " transport fixture only\n").encode())
        self.api = FakeGitHub("0.0.0-transport-test.1")

    def deliver(self, request=None, download=None):
        return staging.deliver_github_release(request or self.api.request,
            download or self.api.download, "a" * 40, self.api.version,
            "Private transport fixture; no product release acceptance.", self.assets,
            private_acceptance=True)

    def test_private_upload_interruption_resumes_and_published_retry_does_not_write(self):
        self.api.fail_upload = 1
        with self.assertRaisesRegex(RuntimeError, "offline"):
            self.deliver()
        self.assertTrue(self.api.value["draft"])
        saved = dict(self.api.blobs)
        self.api.fail_upload = None
        result = self.deliver()
        self.assertTrue(result["private_acceptance"])
        self.assertEqual(result["assets_verified"], 3)
        self.assertFalse(self.api.value["draft"])
        self.assertTrue(set(saved).issubset(self.api.blobs))
        self.api.writes.clear()
        self.deliver()
        self.assertEqual(self.api.writes, [])

    def test_private_destination_requires_exact_id_name_owner_and_visibility(self):
        original = self.api.request("GET", "/repos/OpenParrotAi/openparrot-backend-publication-test")
        for change in ({"id": 123}, {"private": False}, {"archived": True},
                       {"full_name": "OpenParrotAi/openparrot-backend"},
                       {"owner": {"login": "elsewhere"}}):
            def request(method, path, data=None, **kwargs):
                if path.endswith("/openparrot-backend-publication-test"):
                    return dict(copy.deepcopy(original), **change)
                return self.api.request(method, path, data, **kwargs)
            with self.subTest(change=change), self.assertRaisesRegex(ValueError, "identity"):
                self.deliver(request=request)
            self.assertEqual(self.api.writes, [])

    def test_changed_or_annotated_tag_is_rejected_before_writing(self):
        for value in ({"type": "commit", "sha": "b" * 40}, {"type": "tag", "sha": "a" * 40}):
            def request(method, path, data=None, **kwargs):
                if "/git/ref/tags/" in path:
                    return {"object": value}
                return self.api.request(method, path, data, **kwargs)
            with self.assertRaisesRegex(ValueError, "tag differs"):
                self.deliver(request=request)
            self.assertEqual(self.api.writes, [])

    def test_readback_corruption_keeps_release_draft(self):
        def corrupt(repository, asset_id, destination, size):
            Path(destination).write_bytes(b"corrupt")
        with self.assertRaisesRegex(ValueError, "readback differs"):
            self.deliver(download=corrupt)
        self.assertTrue(self.api.value["draft"])
        self.assertFalse(any(method == "PATCH" for method, _ in self.api.writes))

    def test_tag_change_during_upload_keeps_release_draft(self):
        tags = 0
        def request(method, path, data=None, **kwargs):
            nonlocal tags
            if "/git/ref/tags/" in path:
                tags += 1
                return {"object": {"type": "commit", "sha": ("a" if tags == 1 else "b") * 40}}
            return self.api.request(method, path, data, **kwargs)
        with self.assertRaisesRegex(ValueError, "tag changed"):
            self.deliver(request=request)
        self.assertTrue(self.api.value["draft"])


class GitHubDownloadTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.destination = Path(self.temporary.name) / "download"
        self.repository = "OpenParrotAi/openparrot-backend-publication-test"

    def download(self, opener, size=3):
        with patch.dict(os.environ, {"GH_TOKEN": "fixture-token"}), \
             patch.object(release.urllib.request, "build_opener", return_value=opener):
            release.download_github_asset(self.repository, 10, self.destination, size)

    def test_direct_stream_has_exact_size(self):
        opener = Mock()
        opener.open.return_value = io.BytesIO(b"abc")
        self.download(opener)
        self.assertEqual(self.destination.read_bytes(), b"abc")

    def test_signed_storage_redirect_has_no_authorization_header(self):
        opener = Mock()
        redirect = urllib.error.HTTPError("https://api.github.com", 302, "redirect",
            {"Location": "https://release-assets.githubusercontent.com/asset?signature=fixture"}, io.BytesIO())
        opener.open.side_effect = [redirect, io.BytesIO(b"abc")]
        self.download(opener)
        first, second = [call.args[0] for call in opener.open.call_args_list]
        self.assertEqual(first.get_header("Authorization"), "Bearer fixture-token")
        self.assertIsNone(second.get_header("Authorization"))

    def test_foreign_redirect_and_truncated_or_oversized_stream_are_rejected(self):
        opener = Mock()
        opener.open.side_effect = urllib.error.HTTPError("https://api.github.com", 302, "redirect",
            {"Location": "https://attacker.invalid/asset"}, io.BytesIO())
        with self.assertRaisesRegex(ValueError, "outside approved"):
            self.download(opener)
        self.assertEqual(opener.open.call_count, 1)
        for data in (b"ab", b"abcd"):
            self.destination.unlink(missing_ok=True)
            opener = Mock()
            opener.open.return_value = io.BytesIO(data)
            with self.assertRaises(ValueError):
                self.download(opener)

    def test_arbitrary_repository_is_rejected_before_network(self):
        self.repository = "OpenParrotAi/unapproved"
        opener = Mock()
        with self.assertRaisesRegex(ValueError, "identity"):
            self.download(opener)
        opener.open.assert_not_called()
