import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).parents[1]))
import base_image_handoff as handoff


def _sha(data: bytes) -> str:
    return "sha256:" + hashlib.sha256(data).hexdigest()


def _make_oci_layout(directory: Path, payload: bytes) -> str:
    digest = _sha(payload)
    blobs = directory / "blobs" / "sha256"
    blobs.mkdir(parents=True, exist_ok=True)
    (blobs / digest.split(":")[1]).write_bytes(payload)
    (directory / "oci-layout").write_text('{"imageLayoutVersion":"1.0.0"}')
    (directory / "index.json").write_text(json.dumps({"schemaVersion": 2, "manifests": [{"digest": digest, "size": len(payload)}]}))
    return digest


class FakeSkopeo:
    def __init__(self, initial: dict[str, bytes] | None = None):
        self.remote: dict[str, bytes] = dict(initial or {})
        self.anonymous_ok = True
        self.fail_next_copies = 0
        self.calls: list[list[str]] = []

    def __call__(self, cmd, **kwargs):
        self.calls.append(list(cmd))
        if cmd[:2] == ["skopeo", "login"]:
            return subprocess.CompletedProcess(cmd, 0, b"", b"")
        if cmd[:3] == ["skopeo", "inspect", "--raw"]:
            ref = cmd[-1]
            no_creds = "--no-creds" in cmd
            if no_creds and not self.anonymous_ok:
                return subprocess.CompletedProcess(cmd, 1, b"", b"unauthorized")
            if ref in self.remote:
                return subprocess.CompletedProcess(cmd, 0, self.remote[ref], b"")
            return subprocess.CompletedProcess(cmd, 1, b"", b"manifest unknown")
        if cmd[:2] == ["skopeo", "copy"]:
            if self.fail_next_copies > 0:
                self.fail_next_copies -= 1
                raise subprocess.CalledProcessError(1, cmd, b"", b"EOF")
            src, dst = cmd[-2], cmd[-1]
            if src.startswith("oci:"):
                layout = Path(src[len("oci:"):].rsplit(":", 1)[0])
                digest = dst.split("@", 1)[1]
                data = (layout / "blobs" / "sha256" / digest.split(":")[1]).read_bytes()
            else:
                data = self.remote[src]
            self.remote[dst] = data
            return subprocess.CompletedProcess(cmd, 0, b"", b"")
        raise AssertionError(f"Unexpected command: {cmd}")


class BaseImageHandoffTests(unittest.TestCase):
    def setUp(self):
        self.index_bytes = json.dumps({
            "schemaVersion": 2,
            "mediaType": "application/vnd.oci.image.index.v1+json",
            "manifests": [
                {"digest": "sha256:" + "1" * 64, "size": 100, "platform": {"os": "linux", "architecture": "amd64"}},
                {"digest": "sha256:" + "2" * 64, "size": 100, "platform": {"os": "linux", "architecture": "arm64"}},
            ],
        }, separators=(",", ":")).encode()
        self.evidence_bytes = json.dumps({"schemaVersion": 2, "artifactType": "application/vnd.openparrot.test"}).encode()

    def test_stage_pushes_evidence_before_image_and_enforces_private_staging(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            layout = root / "layout"
            ev = root / "evidence"
            idx_digest = _make_oci_layout(layout, self.index_bytes)
            ev_digest = _make_oci_layout(ev, self.evidence_bytes)

            skopeo = FakeSkopeo()
            res = handoff.stage_oci_to_ghcr(
                "dotnet", layout, ev, idx_digest, ev_digest,
                user="bot", token="secret", run=skopeo,
                fetch=lambda path, token: {"visibility": "private"},
            )
            self.assertTrue(res["evidence_copied"])
            self.assertTrue(res["image_copied"])
            copies = [c for c in skopeo.calls if c[:2] == ["skopeo", "copy"]]
            self.assertEqual(2, len(copies))
            self.assertIn(ev_digest, copies[0][-1])
            self.assertIn(idx_digest, copies[1][-1])
            self.assertIn("--all", copies[1])

    def test_stage_rejects_public_staging_package(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            idx_digest = _make_oci_layout(root / "layout", self.index_bytes)
            ev_digest = _make_oci_layout(root / "evidence", self.evidence_bytes)
            with self.assertRaisesRegex(ValueError, "must be private"):
                handoff.stage_oci_to_ghcr(
                    "traefik", root / "layout", root / "evidence", idx_digest, ev_digest,
                    user="bot", token="secret", run=FakeSkopeo(),
                    fetch=lambda path, token: {"visibility": "public"},
                )

    def test_promote_copies_from_staging_to_public_and_verifies_anonymous_readback(self):
        idx_digest = _sha(self.index_bytes)
        ev_digest = _sha(self.evidence_bytes)
        staging = handoff.TARGETS["dotnet"]["staging_repo"]
        skopeo = FakeSkopeo({
            f"docker://{staging}@{idx_digest}": self.index_bytes,
            f"docker://{staging}@{ev_digest}": self.evidence_bytes,
        })
        res = handoff.promote_staging_to_public(
            "dotnet", idx_digest, ev_digest, user="bot", token="secret", run=skopeo,
        )
        self.assertTrue(res["anonymous_verified"])
        self.assertTrue(res["image_copied"])
        self.assertTrue(res["evidence_copied"])
        # Second call is idempotent and does not recopy
        res2 = handoff.promote_staging_to_public(
            "dotnet", idx_digest, ev_digest, user="bot", token="secret", run=skopeo,
        )
        self.assertFalse(res2["image_copied"])
        self.assertFalse(res2["evidence_copied"])

    def test_promote_fails_when_anonymous_readback_fails(self):
        idx_digest = _sha(self.index_bytes)
        ev_digest = _sha(self.evidence_bytes)
        staging = handoff.TARGETS["traefik"]["staging_repo"]
        skopeo = FakeSkopeo({
            f"docker://{staging}@{idx_digest}": self.index_bytes,
            f"docker://{staging}@{ev_digest}": self.evidence_bytes,
        })
        skopeo.anonymous_ok = False
        with self.assertRaisesRegex(ValueError, "Anonymous public readback failed"):
            handoff.promote_staging_to_public(
                "traefik", idx_digest, ev_digest, user="bot", token="secret", run=skopeo,
            )

    def test_stage_wraps_flat_multi_manifest_oci_layout(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            layout = root / "layout"
            ev = root / "evidence"
            idx_digest = _make_oci_layout(layout, self.index_bytes)
            # Overwrite index.json with flat 2-manifest layout (like traefik_image.py)
            (layout / "index.json").write_bytes(self.index_bytes)
            ev_digest = _make_oci_layout(ev, self.evidence_bytes)

            skopeo = FakeSkopeo()
            res = handoff.stage_oci_to_ghcr(
                "traefik", layout, ev, idx_digest, ev_digest,
                user="bot", token="secret", run=skopeo,
                fetch=lambda path, token: {"visibility": "private"},
            )
            self.assertTrue(res["image_copied"])
            copies = [c for c in skopeo.calls if c[:2] == ["skopeo", "copy"]]
            self.assertTrue(copies[1][-2].endswith(":base-image"))

    def test_copy_by_digest_retries_on_transient_skopeo_eof(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ev = root / "evidence"
            ev_digest = _make_oci_layout(ev, self.evidence_bytes)
            skopeo = FakeSkopeo()
            skopeo.fail_next_copies = 2
            res = handoff.copy_by_digest(
                f"oci:{ev}",
                handoff.TARGETS["traefik"]["staging_repo"],
                ev_digest,
                src_auth=None,
                dst_auth="/tmp/auth.json",
                multiarch=False,
                run=skopeo,
                sleep=lambda _: None,
            )
            self.assertTrue(res["copied"])
            copies = [c for c in skopeo.calls if c[:2] == ["skopeo", "copy"]]
            self.assertEqual(3, len(copies))
            self.assertIn("--retry-times", copies[0])

    def test_rejects_invalid_target_or_digest(self):
        with self.assertRaises(ValueError):
            handoff.validate_target("unknown")
        with self.assertRaises(ValueError):
            handoff.validate_digest("sha256:not-hex")


if __name__ == "__main__":
    unittest.main()
