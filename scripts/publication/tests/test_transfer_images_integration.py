"""Opt-in test against an explicitly selected disposable Linux Docker SSH host."""

from contextlib import redirect_stderr, redirect_stdout
import io
import hashlib
import json
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "deployments/common/scripts"))
import registry_transfer_remote as REMOTE
import transfer_images as CLI


@unittest.skipUnless(os.environ.get("OPENPARROT_TRANSFER_TEST_REMOTE"),
                     "set OPENPARROT_TRANSFER_TEST_REMOTE to a disposable SSH Docker host")
class RegistryTransferIntegrationTests(unittest.TestCase):
    def test_transfer_restart_and_digest_pull_over_real_ssh(self):
        self.assertIsNotNone(shutil.which("skopeo"), "install Skopeo before enabling integration")
        remote = os.environ["OPENPARROT_TRANSFER_TEST_REMOTE"]
        manifest = Path(os.environ.get("OPENPARROT_TRANSFER_TEST_MANIFEST",
                                       ROOT / "deployments/common/backend-images.lock.json"))

        def docker(*arguments):
            argv = CLI.ssh_options(remote) + ["exec " + shlex.join(REMOTE.DOCKER + list(arguments))]
            return subprocess.check_output(argv, timeout=180, stderr=subprocess.DEVNULL).decode()

        # Fail before changing anything if this host already has transfer resources.
        for kind in ("container", "network", "volume"):
            arguments = [kind, "ls"]
            if kind == "container":
                arguments.append("--all")
            arguments += ["--format", "{{.Names}}" if kind == "container" else "{{.Name}}"]
            self.assertNotIn(REMOTE.RESOURCE, docker(*arguments).splitlines(),
                             "integration requires a disposable host without transfer resources")

        with tempfile.TemporaryDirectory(prefix="openparrot-transfer-integration-") as directory:
            output = Path(directory) / "cloud-images.env"
            arguments = ["--remote", remote, "--manifest", str(manifest), "--output", str(output)]
            created = {}
            try:
                with redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()):
                    self.assertEqual(0, CLI.main(arguments))
                for kind in ("container", "network", "volume"):
                    created[kind] = json.loads(docker(kind, "inspect", REMOTE.RESOURCE))[0]
                rows = dict(line.split("=", 1) for line in output.read_text().splitlines())
                self.assertEqual(9, len(rows))
                before = json.loads(docker("container", "inspect", REMOTE.RESOURCE))[0]
                docker("container", "restart", REMOTE.RESOURCE)
                reference = next(iter(rows.values()))
                # Read every layer back through a real tunnel before copying again.
                # This detects loss of registry storage even if Docker cached the image.
                args = type("Args", (), {"remote": remote, "registry_port": 5000, "local_port": 15000})()
                with CLI.tunnel(args):
                    archive = Path(directory) / "readback.tar"
                    tunneled = reference.replace("localhost:5000/", "localhost:15000/", 1)
                    subprocess.check_call(["skopeo", "copy", "--all", "--preserve-digests",
                                           "--src-tls-verify=false", "docker://" + tunneled,
                                           "oci-archive:" + str(archive)],
                                          timeout=3600, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                    raw = subprocess.check_output(["skopeo", "inspect", "--raw", "oci-archive:" + str(archive)],
                                                  timeout=180, stderr=subprocess.DEVNULL)
                    self.assertEqual(reference.split("@")[1], "sha256:" + hashlib.sha256(raw).hexdigest())
                # Repeat the real tunnel transfer to prove resource reuse after restart.
                with redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()):
                    self.assertEqual(0, CLI.main(arguments))
                after = json.loads(docker("container", "inspect", REMOTE.RESOURCE))[0]
                self.assertEqual(before["Id"], after["Id"])
                self.assertEqual(before["Mounts"], after["Mounts"])
                docker("image", "pull", reference)
                info = json.loads(docker("image", "inspect", reference))[0]
                self.assertIn(reference, info["RepoDigests"])
            finally:
                # Only this test's newly created resources are removed; application
                # containers, source images and unrelated volumes are never touched.
                for kind, arguments in (("container", ["rm", "--force"]),
                                        ("network", ["rm"]), ("volume", ["rm"])):
                    if kind not in created:
                        continue
                    try:
                        current = json.loads(docker(kind, "inspect", REMOTE.RESOURCE))[0]
                        fields = ("Id",) if kind != "volume" else ("CreatedAt", "Mountpoint", "Labels")
                        if all(current.get(field) == created[kind].get(field) for field in fields):
                            docker(kind, *arguments, REMOTE.RESOURCE)
                    except subprocess.SubprocessError:
                        pass


if __name__ == "__main__":
    unittest.main()
