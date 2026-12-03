import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[2]


def module(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / "deployments/common/scripts" / (name + ".py"))
    result = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(result)
    return result


acme = module("traefik-acme-storage")


class AcmeStorageTests(unittest.TestCase):
    def setUp(self):
        self.model = {"name": "openparrot-cloud-namecheap", "services": {"traefik": {
            "image": "traefik@test", "volumes": [{"type": "volume", "source": "traefik-acme", "target": "/letsencrypt"}]}},
            "volumes": {"traefik-acme": {"name": "custom-acme"}}}
        self.model["services"]["openparrotai-egress"] = {"image": "egress@sha256:" + "a" * 64}

    def test_resolves_actual_compose_volume_name(self):
        self.assertEqual(acme.storage(self.model), ("custom-acme", "traefik-acme", False))

    def test_rejects_bind_mount_and_driver_options(self):
        for field in ("bind", "driver", "options"):
            with self.subTest(field=field):
                self.setUp()
                if field == "bind":
                    self.model["services"]["traefik"]["volumes"][0]["type"] = "bind"
                else:
                    self.model["volumes"]["traefik-acme"].update(
                        {"driver": "nfs"} if field == "driver" else {"driver_opts": {"device": "/etc"}})
                with self.assertRaises(ValueError):
                    acme.storage(self.model)

    def test_rejects_remote_docker_before_changing_storage(self):
        with patch.dict(os.environ, {"DOCKER_HOST": "ssh://host", "DOCKER_CONTEXT": ""}), patch.object(acme, "docker") as docker:
            with self.assertRaises(ValueError):
                acme.main("provision", self.model)
            docker.assert_not_called()

    def test_creates_labelled_volume_without_pulling_an_image(self):
        responses = ["", "custom-acme", json.dumps([{"Driver": "local", "Mountpoint": "/test"}])]
        with patch.dict(os.environ, {"DOCKER_HOST": "unix:///var/run/docker.sock", "DOCKER_CONTEXT": ""}), \
                patch.object(acme.os, "geteuid", return_value=0), \
                patch.object(acme, "docker", side_effect=responses) as docker, \
                patch.object(acme, "permissions") as permissions:
            acme.main("provision", self.model)
            self.assertEqual(docker.call_args_list[1].args,
                             ("volume", "create", "--label", "com.docker.compose.project=openparrot-cloud-namecheap",
                              "--label", "com.docker.compose.volume=traefik-acme", "custom-acme"))
            permissions.assert_called_once_with("/test", True)

    def test_external_volume_is_not_created(self):
        self.model["volumes"]["traefik-acme"]["external"] = True
        with patch.dict(os.environ, {"DOCKER_HOST": "unix:///var/run/docker.sock", "DOCKER_CONTEXT": ""}), \
                patch.object(acme.os, "geteuid", return_value=0), patch.object(acme, "docker", return_value="") as docker:
            with self.assertRaises(ValueError):
                acme.main("provision", self.model)
            self.assertEqual(docker.call_count, 1)

    def test_runtime_check_uses_traefik_identity_without_network_or_credentials(self):
        with patch.dict(os.environ, {"DOCKER_HOST": "unix:///var/run/docker.sock", "DOCKER_CONTEXT": ""}), \
                patch.object(acme, "docker", side_effect=[json.dumps([{"Driver": "local"}]), ""]) as docker:
            acme.main("runtime-check", self.model)
            args = docker.call_args.args
            for flag in ("--user=65532:10001", "--network=none", "--pull=never", "--read-only", "--cap-drop=ALL"):
                self.assertIn(flag, args)
            self.assertIn("type=volume,src=custom-acme,dst=/letsencrypt,volume-nocopy", args)
            self.assertIn(self.model["services"]["openparrotai-egress"]["image"], args)
            self.assertIn("--entrypoint=/usr/bin/python3", args)
            self.assertIn(f"type=bind,src={Path(acme.__file__).resolve()},dst=/acme-check.py,readonly", args)
            self.assertEqual(args[-2:], ("/acme-check.py", "probe"))
            self.assertNotIn("--entrypoint=/bin/sh", args)
            self.assertNotIn("--env", args)

    def test_probe_checks_write_access_without_changing_certificates(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "acme.json"
            path.write_text('{"account":"preserve"}')
            with patch.object(acme, "permissions") as permissions:
                acme.probe(directory)
                permissions.assert_called_once_with(directory, False)
            self.assertEqual(path.read_text(), '{"account":"preserve"}')

    def test_probe_rejects_symlinks_and_missing_files_without_creating_them(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "acme.json"
            with patch.object(acme, "permissions"):
                with self.assertRaises(FileNotFoundError):
                    acme.probe(directory)
                self.assertFalse(path.exists())
                target = Path(directory) / "target"
                target.write_text("preserve")
                path.symlink_to(target)
                with self.assertRaises(OSError):
                    acme.probe(directory)
                self.assertEqual(target.read_text(), "preserve")

    def test_probe_rejects_a_directory_without_write_access(self):
        with tempfile.TemporaryDirectory() as directory:
            (Path(directory) / "acme.json").write_text("preserve")
            with patch.object(acme, "permissions"), patch.object(acme.os, "access", return_value=False):
                with self.assertRaisesRegex(ValueError, "not writable"):
                    acme.probe(directory)

    def test_preserves_existing_certificates_and_only_changes_two_owners(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "acme.json"
            path.write_text('{"account":"preserve"}')
            # Real file operations; simulate privileged chown and final ownership validation.
            real_stat = os.fstat
            def owned(fd):
                values = list(real_stat(fd))
                values[4:6] = [65532, 10001]
                return os.stat_result(values)
            with patch.object(acme.os, "fchown") as chown, patch.object(acme.os, "fstat", side_effect=owned):
                acme.permissions(directory, True)
                acme.permissions(directory, True)
                self.assertEqual(chown.call_count, 4)
            self.assertEqual(path.read_text(), '{"account":"preserve"}')
            self.assertEqual(path.stat().st_mode & 0o777, 0o600)
            self.assertEqual(Path(directory).stat().st_mode & 0o777, 0o700)

    def test_rejects_symlinks_hardlinks_and_special_files_before_chown(self):
        for kind in ("file-symlink", "directory-symlink", "hardlink", "fifo"):
            with self.subTest(kind=kind), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                target = root / "target"
                target.mkdir()
                outside = root / "outside"
                outside.write_text("preserve")
                file = target / "acme.json"
                if kind == "file-symlink":
                    file.symlink_to(outside)
                elif kind == "directory-symlink":
                    (root / "link").symlink_to(target, target_is_directory=True)
                    target = root / "link"
                elif kind == "hardlink":
                    os.link(outside, file)
                else:
                    os.mkfifo(file)
                with patch.object(acme.os, "fchown") as chown:
                    with self.assertRaises((OSError, ValueError)):
                        acme.permissions(str(target), True)
                    chown.assert_not_called()
                self.assertEqual(outside.read_text(), "preserve")

    def test_check_rejects_missing_storage_without_creating_it(self):
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaises(FileNotFoundError):
                acme.permissions(directory, False)
            self.assertEqual(list(Path(directory).iterdir()), [])






class CliPreflightTests(unittest.TestCase):
    def test_failed_preflight_prevents_database_and_application_start(self):
        source = (ROOT / "deployments/openparrot").read_text()
        for failure, arguments in (("acme", ["--wait"]), ("none", ["--wait"]),
                                   ("none", ["--pull", "never"])):
            with self.subTest(failure=failure, arguments=arguments), tempfile.TemporaryDirectory() as directory:
                script = Path(directory) / "openparrot"
                replacements = {
                    "validate": "echo validate",
                    "acme_storage": 'echo acme; [ "$PREFLIGHT_FAILURE" != acme ]',
                    "synchronize_postgres_passwords": "echo database",
                    "compose": 'echo "compose $*"',
                }
                modified = source
                for name, body in replacements.items():
                    modified = re.sub(rf"^{name}\(\) \{{\n.*?^\}}", f"{name}() {{\n{body}\n}}",
                                      modified, flags=re.M | re.S)
                script.write_text(modified)
                result = subprocess.run(["sh", str(script), "cloud-namecheap", "up", *arguments],
                                        env=dict(os.environ, PREFLIGHT_FAILURE=failure), text=True, capture_output=True)
                if failure == "none":
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(result.stdout.splitlines(), ["validate", "acme", "database",
                                                                  "compose up -d --remove-orphans " + " ".join(arguments)])
                else:
                    self.assertNotEqual(result.returncode, 0)
                    self.assertNotIn("database", result.stdout)
                    self.assertNotIn("compose up", result.stdout)


@unittest.skipUnless(os.environ.get("OPENPARROT_TEST_PYTHON_IMAGE"),
                     "Opt-in integration test requires a cached Python image plus Docker access")
class AcmeDockerIntegrationTests(unittest.TestCase):
    def test_real_volume_preserves_state_and_is_writable_by_traefik(self):
        import uuid
        name = "openparrot-acme-test-" + uuid.uuid4().hex
        subprocess.run(["docker", "volume", "create", name], check=True, capture_output=True)
        model = {"services": {"traefik": {
                  "volumes": [{"type": "volume", "source": "acme", "target": "/letsencrypt"}]},
                  "openparrotai-egress": {"image": os.environ["OPENPARROT_TEST_PYTHON_IMAGE"]}},
                 "volumes": {"acme": {"name": name}}}
        try:
            with self.assertRaises(subprocess.CalledProcessError):
                acme.main("runtime-check", model)
            script = '''import importlib.util
from pathlib import Path
spec = importlib.util.spec_from_file_location("acme", "/helper.py")
acme = importlib.util.module_from_spec(spec)
spec.loader.exec_module(acme)
path = Path("/storage/acme.json")
path.write_text('{"test-account":"preserve"}')
acme.permissions("/storage", True)
acme.permissions("/storage", True)
acme.permissions("/storage", False)
assert path.read_text() == '{"test-account":"preserve"}'
'''
            subprocess.run(["docker", "run", "--rm", "-i", "--pull=never", "--network=none", "--read-only",
                            "--user=0:0", "--cap-drop=ALL", "--cap-add=CHOWN", "--cap-add=FOWNER", "--cap-add=DAC_OVERRIDE",
                            "--security-opt=no-new-privileges", "--pids-limit=32", "--memory=128m",
                            "--mount", f"type=volume,src={name},dst=/storage,volume-nocopy",
                            "--mount", f"type=bind,src={ROOT}/deployments/common/scripts/traefik-acme-storage.py,dst=/helper.py,readonly",
                            "--entrypoint=/usr/bin/python3", os.environ["OPENPARROT_TEST_PYTHON_IMAGE"], "-"],
                           input=script, text=True, check=True, timeout=60)
            acme.main("runtime-check", model)
        finally:
            subprocess.run(["docker", "volume", "rm", name], check=True, capture_output=True)


if __name__ == "__main__":
    unittest.main()
