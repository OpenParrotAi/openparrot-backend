import datetime as dt
import importlib.util
import os
from pathlib import Path
import shutil
import stat
import subprocess
import tempfile
import unittest
from unittest import mock

DEPLOY = Path(__file__).resolve().parents[2] / "deployments"


def module(name):
    spec = importlib.util.spec_from_file_location(name, DEPLOY / "common/scripts" / (name + ".py"))
    result = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(result)
    return result


pki = module("mesh_pki")
host = module("openparrot-host")


class RenewalTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.root = Path(temp.name)
        cls.fixture = cls.root / "fixture"
        subprocess.run(["sh", DEPLOY / "common/scripts/generate-internal-pki.sh", cls.fixture],
                       capture_output=True, check=True)

    def setUp(self):
        temp = tempfile.TemporaryDirectory(dir=self.root)
        self.addCleanup(temp.cleanup)
        self.bundle = Path(temp.name)
        self.scenario = self.bundle / "cloud-namecheap"
        self.certs = self.scenario / "certs"
        shutil.copytree(self.fixture, self.certs)
        pki.sync(self.certs)

    def test_existing_installation_renews_all_pairs_offline_and_preserves_root_and_wrapper(self):
        shutil.copytree(DEPLOY / "common", self.bundle / "common")
        shutil.copy(DEPLOY / "openparrot", self.bundle)
        shutil.copytree(DEPLOY / "cloud-namecheap/defaults", self.scenario / "defaults")
        (self.scenario / ".env").write_text("OPENPARROT_PUBLIC_HOST=app.operator.test\n")
        docker = self.bundle / "docker"
        docker.write_text('#!/bin/sh\ncase " $* " in *" ps "*) exit 0;; *) exit 99;; esac\n')
        docker.chmod(0o755)
        env = dict(os.environ, PATH=str(self.bundle) + os.pathsep + os.environ["PATH"])

        def command(*args, ok=True):
            result = subprocess.run([self.bundle / "openparrot", self.scenario.name, *args], env=env,
                                    capture_output=True, text=True)
            self.assertEqual(ok, result.returncode == 0, result.stderr)
            return result.stdout

        c = self.certs
        (c / "settings-wrapper.pfx").write_bytes(b"fixture")
        root = (c / "internal-ca.crt").read_bytes()
        self.assertIn("connect", command("pki-status"))
        command("pki-setup")
        issuer = (c / "intermediate.crt").read_bytes()
        self.assertIn("intermediate", command("pki-status"))
        self.assertEqual(0o600, stat.S_IMODE((c / "online/intermediate.key").stat().st_mode))
        command("pki-renew", "--scheduled", ok=False)
        (c / "authority").rename(self.bundle / "offline")
        before = {f: (c / f).read_bytes() for f in pki.FILES}
        self.assertIn("No internal", command("pki-renew", "--scheduled"))
        self.assertEqual(before["connect.key"], (c / "connect.key").read_bytes())
        # Reissue Connect for one day to exercise the unattended path without --force.
        original_expiry = pki.inventory(c)["connect"]
        pki.issue(c, "connect", c / "intermediate.crt", c / "online/intermediate.key", 1)
        pki.sync(c)
        command("pki-renew", "--scheduled")
        self.assertGreaterEqual(pki.inventory(c)["connect"], original_expiry)
        self.assertEqual(root, (c / "internal-ca.crt").read_bytes())
        self.assertEqual(issuer, (c / "intermediate.crt").read_bytes())
        self.assertEqual(b"fixture", (c / "settings-wrapper.pfx").read_bytes())
        for f, old in before.items():
            self.assertNotEqual(old, (c / f).read_bytes())
        for n in pki.NAMES:
            live = c / "live" / n / "current"
            self.assertEqual([n + ".key"], [x.name for x in live.glob("*.key")])
            self.assertTrue((live / (n + ".key")).samefile(c / (n + ".key")))
        self.assertIn(os.readlink(c / "live/traefik-client/current"),
                      (self.scenario / "traefik/traefik.yml").read_text())
        pki.verify(c)
        pki.sync(c, check=True)

    def test_rollback_restores_each_pair_and_generation_on_postflight_failure(self):
        c = self.certs
        before = {n: os.readlink(c / "live" / n / "current") for n in pki.NAMES}
        stage = self.bundle / "staged"
        stage.mkdir()
        pki.stage_pairs(c, stage, False)
        with mock.patch.object(pki, "wait_healthy", side_effect=[ValueError("probe"), None]) as health, \
                mock.patch.object(pki.os, "chown"):
            with self.assertRaisesRegex(ValueError, "probe"):
                pki.publish(c, stage, False, True)
            self.assertEqual(2, health.call_count)
        for f in pki.FILES:
            self.assertEqual((self.fixture / f).read_bytes(), (c / f).read_bytes())
        for n, version in before.items():
            self.assertEqual(version, os.readlink(c / "live" / n / "current"))
        self.assertFalse((c / ".publishing").exists())
        pki.sync(c, check=True)

    def test_interruption_restores_partial_publication_and_rejects_repeated_recovery(self):
        c = self.certs
        stage = self.bundle / "new"
        stage.mkdir()
        pki.stage_pairs(c, stage, True)
        with mock.patch.object(pki, "sync", side_effect=OSError("interrupted")), \
                mock.patch.object(pki, "rollback", side_effect=OSError("restart")):
            with self.assertRaisesRegex(OSError, "restart"):
                pki.publish(c, stage, True, False)
        self.assertTrue((c / ".publishing").exists())
        self.assertTrue((c / "online/intermediate.key").exists())
        pki.rollback(c)
        self.assertFalse((c / "online").exists())
        self.assertFalse((c / "intermediate.crt").exists())
        for f in pki.FILES:
            self.assertEqual((self.fixture / f).read_bytes(), (c / f).read_bytes())
        with self.assertRaises(FileNotFoundError):
            pki.rollback(c)

    def test_invalid_key_and_incorrect_service_certificate_fail_verification(self):
        c = self.certs
        shutil.copyfile(c / "route.key", c / "connect.key")
        with self.assertRaisesRegex(ValueError, "does not match"):
            pki.verify(c)
        shutil.copyfile(c / "route.crt", c / "connect.crt")
        with self.assertRaisesRegex(ValueError, "DNS name"):
            pki.verify(c)

    def test_wrong_signer_and_linked_key_fail_before_publication(self):
        c = self.certs
        key = c / "authority/internal-ca.key"
        shutil.copyfile(c / "connect.key", key)
        with self.assertRaisesRegex(ValueError, "does not match"):
            pki.stage_pairs(c, self.bundle, True)
        key.unlink()
        key.symlink_to(self.fixture / "authority/internal-ca.key")
        with self.assertRaisesRegex(ValueError, "unsafe"):
            pki.stage_pairs(c, self.bundle, True)
        self.assertEqual((self.fixture / "connect.key").read_bytes(), (c / "connect.key").read_bytes())

    def test_setup_fails_closed_for_running_or_unknown_state(self):
        with mock.patch.object(pki, "cli", return_value=b"traefik\n"):
            with self.assertRaisesRegex(ValueError, "stop the stack"):
                pki.renew(self.certs, True, True, False)
            with self.assertRaisesRegex(ValueError, "partial stack"):
                pki.renew(self.certs, False, True, False)
        with mock.patch.object(pki, "cli", side_effect=OSError("Docker unavailable")):
            with self.assertRaises(OSError):
                pki.renew(self.certs, True, True, False)
        self.assertFalse((self.certs / "online").exists())

    def test_cross_service_public_files_never_copy_appended_private_data(self):
        for name in ("traefik-client.crt", "internal-ca.crt"):
            with (self.certs / name).open("ab") as stream:
                stream.write((self.certs / "traefik-client.key").read_bytes())
        pki.sync(self.certs)
        folder = self.certs / "live/connect/current"
        for name in ("traefik-client.crt", "trust.pem"):
            self.assertNotIn(b"PRIVATE KEY", (folder / name).read_bytes())

    def test_rejects_foreign_generation(self):
        link = self.certs / "live/route/current"
        link.unlink()
        link.symlink_to(self.fixture)
        with self.assertRaisesRegex(ValueError, "invalid mesh generation"):
            pki.sync(self.certs)

    def test_renewal_window_and_timer(self):
        now = dt.datetime.now(dt.timezone.utc)
        self.assertTrue(pki.report({"connect": now + dt.timedelta(days=30)}))
        self.assertFalse(pki.report({"connect": now + dt.timedelta(days=31)}))
        self.assertFalse(pki.report({"intermediate": now + dt.timedelta(days=60)}))
        for scenario in host.SCENARIOS[1:]:
            units = host.renewal_units(Path("/home/test/my bundle"), scenario, 501)
            self.assertIn("03:00:00", units[f"openparrot-pki-{scenario}.timer"])
            service = units[f"openparrot-pki-{scenario}.service"]
            self.assertIn("User=501", service)
            self.assertIn(f"{scenario} pki-renew --scheduled", service)
        with self.assertRaises(ValueError):
            host.renewal_units(Path("/home/test/%i"), "home", 501)
