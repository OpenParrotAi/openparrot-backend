import copy
from contextlib import contextmanager, redirect_stderr, redirect_stdout
import hashlib
import io
import json
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import unittest
from unittest import mock


ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "deployments/common/scripts"))
import image_pins
import registry_transfer_remote as REMOTE
import transfer_images as CLI


RAW = b'{"schemaVersion":2,"mediaType":"application/vnd.oci.image.index.v1+json"}'
DIGEST = "sha256:" + hashlib.sha256(RAW).hexdigest()
MANIFEST = {"schemaVersion": 1, "sourceRevision": "b" * 40, "images": {
    name: image_pins.REGISTRY_PREFIX + name + "@" + DIGEST for name in image_pins.IMAGE_NAMES}}
DESTINATIONS = CLI.destination_images(MANIFEST["images"], 5000)
SECRET = "secret-registry-token-must-not-be-logged"


class FakeDocker:
    def __init__(self):
        self.info = {"ServerVersion": "28.0.1", "OSType": "linux", "Architecture": "x86_64"}
        self.volume = None
        self.network = None
        self.container = None
        self.calls = []
        self.fail = None
        self.bad_image = False

    def run(self, argv, label, timeout=60):
        self.calls.append(argv)
        if self.fail and self.fail in label:
            raise REMOTE.TransferError("simulated " + self.fail + " failure")
        args = argv[len(REMOTE.DOCKER):]
        if args[0] == "info":
            return json.dumps(self.info)
        kind, action = args[:2]
        if kind in {"container", "network", "volume"} and action == "ls":
            return REMOTE.RESOURCE + "\n" if getattr(self, kind) is not None else ""
        if kind in {"container", "network", "volume"} and action == "inspect":
            return json.dumps([getattr(self, kind)])
        if kind == "volume" and action == "create":
            self.volume = {"Labels": {REMOTE.LABEL_KEY: REMOTE.LABEL_VALUE}, "Driver": "local", "Options": None}
        elif kind == "network" and action == "create":
            self.network = {"Labels": {REMOTE.LABEL_KEY: REMOTE.LABEL_VALUE}, "Driver": "bridge",
                            "Internal": False, "EnableIPv6": False, "Containers": {},
                            "Options": dict(REMOTE.NETWORK_OPTIONS)}
        elif kind == "container" and action == "run":
            self.container = {
                "Image": "sha256:registry-id",
                "Config": {"Labels": {REMOTE.LABEL_KEY: REMOTE.LABEL_VALUE}, "Image": REMOTE.REGISTRY_IMAGE,
                           "Entrypoint": ["/entrypoint.sh"], "Cmd": ["/etc/distribution/config.yml"],
                           "Env": ["REGISTRY_HTTP_ADDR=0.0.0.0:5000",
                                   "REGISTRY_STORAGE_FILESYSTEM_ROOTDIRECTORY=/var/lib/registry",
                                   "OTEL_TRACES_EXPORTER=none"]},
                "HostConfig": {"NetworkMode": REMOTE.RESOURCE, "Privileged": False,
                               "RestartPolicy": {"Name": "unless-stopped"},
                               "PortBindings": {"5000/tcp": [{"HostIp": "127.0.0.1", "HostPort": "5000"}]}},
                "Mounts": [{"Type": "volume", "Name": REMOTE.RESOURCE, "Destination": "/var/lib/registry", "RW": True}],
                "State": {"Running": True}, "NetworkSettings": {"Networks": {REMOTE.RESOURCE: {}}}}
        elif kind == "container" and action == "start":
            self.container["State"]["Running"] = True
        elif kind == "image" and action == "inspect":
            if args[-1] == REMOTE.REGISTRY_IMAGE:
                return json.dumps([{"Id": "sha256:registry-id", "Config": {
                    "Entrypoint": ["/entrypoint.sh"], "Cmd": ["/etc/distribution/config.yml"]}}])
            return json.dumps([{"RepoDigests": [args[-1]] if not self.bad_image else [],
                                "Os": "linux", "Architecture": REMOTE.ARCHITECTURES[self.info["Architecture"]]}])
        elif kind != "image" or action != "pull":
            raise AssertionError(argv)
        return ""

    def mutations(self):
        return [args for args in self.calls if args[len(REMOTE.DOCKER) + 1] in {"create", "run", "start", "pull"}]


class RemoteRegistryTests(unittest.TestCase):
    def setUp(self):
        self.docker = FakeDocker()
        self.socket_patch = mock.patch.object(REMOTE.socket, "socket")
        self.socket_patch.start()
        self.addCleanup(self.socket_patch.stop)

    def ensure(self):
        REMOTE.ensure_registry(self.docker, 5000)

    def test_creates_private_persistent_pinned_registry_and_reuses_it(self):
        self.ensure()
        self.assertEqual(4, len(self.docker.mutations()))
        self.assertIn("127.0.0.1:5000:5000", self.docker.calls[-1])
        self.assertIn("unless-stopped", self.docker.calls[-1])
        self.assertTrue(any("com.docker.network.bridge.host_binding_ipv4=127.0.0.1" in command
                            for command in self.docker.calls))
        self.docker.calls.clear()
        self.ensure()
        self.assertEqual([], self.docker.mutations())

    def test_restarts_owned_stopped_registry_without_recreating_data(self):
        self.ensure()
        self.docker.container["State"]["Running"] = False
        self.docker.calls.clear()
        self.ensure()
        self.assertEqual(1, len(self.docker.mutations()))
        self.assertEqual(["container", "start", REMOTE.RESOURCE], self.docker.calls[-1][len(REMOTE.DOCKER):])

    def test_requires_supported_linux_docker_host_before_changes(self):
        for overrides in ({"ServerVersion": "27.5.1"}, {"OSType": "windows"}, {"Architecture": "s390x"}):
            with self.subTest(overrides=overrides):
                self.docker = FakeDocker()
                self.docker.info.update(overrides)
                with self.assertRaises(REMOTE.TransferError):
                    self.ensure()
                self.assertFalse(self.docker.mutations())

    def test_refuses_unmanaged_or_modified_resources_without_mutation(self):
        self.ensure()
        baseline = copy.deepcopy(self.docker)
        changes = (
            ("volume", lambda x: x.update(Labels={})),
            ("volume", lambda x: x.update(Options={"device": "/etc"})),
            ("network", lambda x: x.update(Internal=True)),
            ("network", lambda x: x.update(Containers={"foreign": {"Name": "foreign"}})),
            ("container", lambda x: x["Config"].update(Labels={})),
            ("container", lambda x: x["HostConfig"].update(Privileged=True)),
            ("container", lambda x: x["HostConfig"].update(PublishAllPorts=True)),
            ("container", lambda x: x["HostConfig"]["PortBindings"]["5000/tcp"][0].update(HostIp="0.0.0.0")),
            ("container", lambda x: x["Config"].update(Entrypoint=["sh"])),
            ("container", lambda x: x.update(Image="sha256:foreign")),
            ("container", lambda x: x["Config"]["Env"].append("REGISTRY_PROXY_REMOTEURL=https://example.test")),
            ("container", lambda x: x["NetworkSettings"]["Networks"].update(foreign={})),
        )
        for kind, change in changes:
            with self.subTest(kind=kind, change=change):
                self.docker = copy.deepcopy(baseline)
                self.docker.calls.clear()
                change(getattr(self.docker, kind))
                with self.assertRaises(REMOTE.TransferError):
                    self.ensure()
                self.assertFalse(self.docker.mutations())

    def test_remote_port_conflict_is_checked_before_changes(self):
        REMOTE.socket.socket.return_value.__enter__.return_value.bind.side_effect = OSError()
        with self.assertRaisesRegex(REMOTE.TransferError, "port is already in use"):
            self.ensure()
        self.assertFalse(self.docker.mutations())

    def test_unexpected_daemon_network_defaults_never_publish_a_registry(self):
        original = self.docker.run

        def configured_daemon(argv, label, timeout=60):
            result = original(argv, label, timeout)
            if "network creation" in label:
                self.docker.network["Options"]["com.docker.network.bridge.trusted_host_interfaces"] = "eth0"
            return result

        self.docker.run = configured_daemon
        with self.assertRaisesRegex(REMOTE.TransferError, "network name/configuration"):
            self.ensure()
        self.assertIsNone(self.docker.container)
        self.assertFalse(any("image" in command for command in self.docker.mutations()))

    def test_pulls_exact_digest_and_checks_platform_for_all_images(self):
        self.docker.info["Architecture"] = "aarch64"
        REMOTE.verify_images(self.docker, DESTINATIONS, 5000)
        self.assertEqual(9, len(self.docker.mutations()))
        for command in self.docker.mutations():
            self.assertEqual("linux/arm64", command[-2])
            self.assertIn("@" + DIGEST, command[-1])

    def test_invalid_reference_never_reaches_docker_pull(self):
        for invalid in ("bad; touch /tmp/injected", "localhost:5000/openparrot-connect:latest"):
            values = dict(DESTINATIONS, connect=invalid)
            with self.assertRaises(REMOTE.TransferError):
                REMOTE.verify_images(self.docker, values, 5000)
            self.assertFalse(self.docker.mutations())

    def test_image_digest_mismatch_and_pull_failure_are_rejected(self):
        self.docker.bad_image = True
        with self.assertRaisesRegex(REMOTE.TransferError, "digest or platform"):
            REMOTE.verify_images(self.docker, DESTINATIONS, 5000)
        self.docker.bad_image = False
        self.docker.fail = "backend image pull"
        with self.assertRaises(REMOTE.TransferError):
            REMOTE.verify_images(self.docker, DESTINATIONS, 5000)

    def test_safe_error_response_never_contains_subprocess_diagnostics(self):
        with mock.patch.object(REMOTE.subprocess, "run", return_value=subprocess.CompletedProcess([], 1, "", SECRET)):
            stream = io.StringIO()
            with redirect_stdout(stream):
                self.assertEqual(1, REMOTE.entry({"action": "inspect", "port": 5000}))
            self.assertNotIn(SECRET, stream.getvalue())
            self.assertIn("error", json.loads(stream.getvalue()))


class TransferCliTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.manifest = Path(self.temp.name) / "lock.json"
        self.manifest.write_text(json.dumps(MANIFEST))
        self.output = Path(self.temp.name) / "cloud-images.env"
        self.argv = ["--remote", "cloud-test", "--manifest", str(self.manifest), "--output", str(self.output)]
        self.events = []
        self.commands = []
        self.connection = mock.Mock()
        self.connection.poll.return_value = None

        @contextmanager
        def fake_tunnel(args):
            self.events.append("tunnel")
            try:
                yield self.connection
            finally:
                self.events.append("closed")

        def remote(args, action, images=None):
            self.events.append(action)
            if action == "inspect":
                return {"platform": "linux/amd64"}
            if action == "ensure":
                return {"ready": True}
            self.assertEqual(DESTINATIONS, images)
            return {"verified": True}

        def command(argv, label, **kwargs):
            self.commands.append(argv)
            if "--config" in argv:
                self.events.append("source")
                return b'{"os":"linux","architecture":"amd64"}'
            if "--raw" in argv:
                return RAW
            return b""

        self.run = mock.Mock(side_effect=command)
        self.remote = mock.Mock(side_effect=remote)
        self.original_run = CLI.run
        self.patches = [mock.patch.object(CLI, "run", self.run), mock.patch.object(CLI, "remote_action", self.remote),
                        mock.patch.object(CLI, "tunnel", fake_tunnel),
                        mock.patch.object(CLI, "local_port_available"), mock.patch.object(CLI.shutil, "which", return_value="tool")]
        for patch in self.patches:
            patch.start()
            self.addCleanup(patch.stop)

    def main(self, argv=None):
        self.stdout, self.stderr = io.StringIO(), io.StringIO()
        with redirect_stdout(self.stdout), redirect_stderr(self.stderr):
            return CLI.main(self.argv if argv is None else argv)

    def test_success_preflights_all_sources_then_copies_and_verifies_before_output(self):
        self.assertEqual(0, self.main())
        self.assertEqual(["inspect"] + ["source"] * 9 + ["ensure", "tunnel", "verify", "closed"], self.events)
        assignments = dict(line.split("=", 1) for line in self.output.read_text().splitlines())
        self.assertEqual({image_pins.image_key(k): v for k, v in DESTINATIONS.items()}, assignments)
        self.assertEqual("", self.stdout.getvalue())
        self.assertEqual(0o600, self.output.stat().st_mode & 0o777)
        copies = [command for command in self.commands if command[1] == "copy"]
        self.assertEqual(9, len(copies))
        for command in copies:
            self.assertIn("--all", command)
            self.assertIn("--preserve-digests", command)
            self.assertIn("--dest-tls-verify=false", command)
            self.assertTrue(command[-2].startswith("docker://" + image_pins.REGISTRY_PREFIX))

    def test_stdout_contains_only_final_image_assignments(self):
        self.assertEqual(0, self.main(self.argv[:-2]))
        self.assertEqual(9, len(self.stdout.getvalue().splitlines()))
        self.assertTrue(all(line.startswith("OPENPARROT_") for line in self.stdout.getvalue().splitlines()))

    def test_dry_run_requires_no_tools_network_or_output_writes(self):
        self.output.write_text("existing")
        with mock.patch.object(CLI.shutil, "which", side_effect=AssertionError("must not check tools")):
            self.assertEqual(0, self.main(self.argv + ["--dry-run"]))
        self.assertEqual("existing", self.output.read_text())
        self.run.assert_not_called()
        self.remote.assert_not_called()
        self.assertEqual("", self.stdout.getvalue())

    def test_invalid_manifest_is_rejected_before_ssh(self):
        for value in (dict(MANIFEST, images={}), dict(MANIFEST, sourceRevision="wrong"),
                      dict(MANIFEST, images={k: v.replace(DIGEST, "latest") for k, v in MANIFEST["images"].items()})):
            self.manifest.write_text(json.dumps(value))
            self.assertEqual(1, self.main())
            self.remote.assert_not_called()
            self.assertFalse(self.output.exists())
        self.manifest.write_text('{"schemaVersion":1,"schemaVersion":1}')
        self.assertEqual(1, self.main())
        self.remote.assert_not_called()

    def test_unsafe_destination_and_output_are_rejected(self):
        for target in ("-oProxyCommand=evil", "user@host;evil", "user@host\n"):
            self.assertEqual(1, self.main(["--remote=" + target, "--manifest", str(self.manifest)]))
        for output in (self.manifest, self.manifest.parent / ".env", self.manifest.parent / ".env.production"):
            self.assertEqual(1, self.main(self.argv[:-2] + ["--output", str(output)]))
        self.output.symlink_to(self.manifest)
        self.assertEqual(1, self.main())
        self.remote.assert_not_called()

    def test_local_port_conflict_or_missing_tool_never_connects(self):
        with mock.patch.object(CLI, "local_port_available", side_effect=CLI.UpdateError("port in use")):
            self.assertEqual(1, self.main())
        with mock.patch.object(CLI.shutil, "which", return_value=None):
            self.assertEqual(1, self.main())
        self.remote.assert_not_called()

    def test_missing_source_architecture_aborts_before_registry_setup(self):
        self.run.side_effect = lambda *args, **kwargs: b'{"os":"linux","architecture":"arm64"}'
        self.assertEqual(1, self.main())
        self.assertEqual(["inspect"], self.events)
        self.assertFalse(self.output.exists())

    def test_failed_copy_digest_mismatch_or_disconnect_preserves_previous_output(self):
        self.output.write_text("previous")
        for failure in ("copy", "digest", "disconnect", "verify", "interrupt", "terminate"):
            with self.subTest(failure=failure):
                self.connection.poll.return_value = None
                self.events.clear()
                original_run = self.run.side_effect
                original_remote = self.remote.side_effect

                def command(argv, label, **kwargs):
                    if argv[1] == "copy" and failure in {"copy", "interrupt", "terminate"}:
                        if failure == "interrupt":
                            raise KeyboardInterrupt()
                        if failure == "terminate":
                            CLI.terminate_transfer(None, None)
                        raise CLI.UpdateError("copy failed")
                    if "--raw" in argv and failure == "digest":
                        return b"changed manifest"
                    return original_run(argv, label, **kwargs)

                def remote(args, action, images=None):
                    if action == "ensure" and failure == "disconnect":
                        self.connection.poll.return_value = 255
                    if action == "verify" and failure == "verify":
                        raise CLI.UpdateError("remote verification failed")
                    return original_remote(args, action, images)

                self.run.side_effect, self.remote.side_effect = command, remote
                expected = {"interrupt": 130, "terminate": 143}.get(failure, 1)
                self.assertEqual(expected, self.main())
                self.assertEqual("previous", self.output.read_text())
                self.assertEqual("", self.stdout.getvalue())
                self.assertIn("closed", self.events)
                self.run.side_effect, self.remote.side_effect = original_run, original_remote

    def test_skopeo_error_does_not_expose_authentication_output(self):
        with mock.patch.object(CLI.subprocess, "run", return_value=subprocess.CompletedProcess([], 1, b"", SECRET.encode())):
            # Exercise the actual command runner, bypassing the transfer fake.
            with self.assertRaises(CLI.UpdateError) as caught:
                self.original_run(["skopeo"], "authentication")
            self.assertNotIn(SECRET, str(caught.exception))


class SshTransportTests(unittest.TestCase):
    def test_invalid_or_missing_ssh_response_has_safe_action_context(self):
        args = type("Args", (), {"remote": "cloud-alias", "registry_port": 5000})()
        for output in (b"", SECRET.encode()):
            with mock.patch.object(CLI.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, output, SECRET.encode())):
                with self.assertRaisesRegex(CLI.UpdateError, "remote inspect returned no valid response") as caught:
                    CLI.remote_action(args, "inspect")
            self.assertNotIn(SECRET, str(caught.exception))

    def test_ssh_failures_are_reported_before_json_parsing_without_exposing_diagnostics(self):
        args = type("Args", (), {"remote": "cloud-alias", "registry_port": 5000})()
        cases = (
            (b"user@host: Permission denied (publickey).", "SSH authentication failed"),
            (b"Too many authentication failures", "SSH authentication failed"),
            (b"Host key verification failed.", "SSH host key verification failed"),
            (b"REMOTE HOST IDENTIFICATION HAS CHANGED!", "SSH host key verification failed"),
            (b"Bad owner or permissions on /private/config", "SSH rejected local configuration"),
            (b"UNPROTECTED PRIVATE KEY FILE!", "SSH rejected private key permissions"),
            (b"Could not resolve hostname unknown", "SSH could not resolve"),
            (b"Connection refused", "SSH connection refused"),
            (b"Connection timed out", "SSH destination is unreachable"),
            (b"unknown SSH error", "SSH connection failed"),
        )
        for stderr, expected in cases:
            for stdout in (b"", b'{"platform":"linux/amd64"}'):
                with self.subTest(stderr=stderr, stdout=stdout), mock.patch.object(
                        CLI.subprocess, "run", return_value=subprocess.CompletedProcess(
                            [], 255, stdout, stderr + b"\n" + SECRET.encode())):
                    with self.assertRaisesRegex(CLI.UpdateError, expected) as caught:
                        CLI.remote_action(args, "inspect")
                self.assertNotIn(SECRET, str(caught.exception))
                self.assertNotIn("invalid response", str(caught.exception))

    def test_authentication_failure_explains_remote_username_selection(self):
        message = CLI.ssh_failure(b"Permission denied (publickey).")
        self.assertIn("--remote USER@HOST", message)
        self.assertIn("User in ~/.ssh/config", message)

    def test_missing_remote_python_has_an_actionable_error(self):
        args = type("Args", (), {"remote": "cloud-alias", "registry_port": 5000})()
        with mock.patch.object(CLI.subprocess, "run", return_value=subprocess.CompletedProcess(
                [], 127, b"", b"exec: python3: not found\n" + SECRET.encode())):
            with self.assertRaisesRegex(CLI.UpdateError, "install Python 3.10 or newer") as caught:
                CLI.remote_action(args, "inspect")
        self.assertNotIn(SECRET, str(caught.exception))

    def test_remote_helper_error_is_preserved_for_docker_failures(self):
        args = type("Args", (), {"remote": "cloud-alias", "registry_port": 5000})()
        response = b'{"error":"Docker host inspection failed; check server Docker access"}'
        with mock.patch.object(CLI.subprocess, "run", return_value=subprocess.CompletedProcess(
                [], 1, response, SECRET.encode())):
            with self.assertRaisesRegex(CLI.UpdateError, "Docker host inspection failed") as caught:
                CLI.remote_action(args, "inspect")
        self.assertNotIn(SECRET, str(caught.exception))

    def test_remote_helper_payload_contains_no_credentials_and_quotes_bootstrap(self):
        args = type("Args", (), {"remote": "cloud-alias", "registry_port": 5000})()
        with mock.patch.object(CLI.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, b'{"platform":"linux/amd64"}', b"")) as run:
            self.assertEqual({"platform": "linux/amd64"}, CLI.remote_action(args, "inspect"))
        argv = run.call_args.args[0]
        self.assertIn("StrictHostKeyChecking=yes", argv)
        self.assertIn("BatchMode=yes", argv)
        self.assertEqual("cloud-alias", argv[-2])
        payload = json.loads(run.call_args.kwargs["input"])
        self.assertEqual({"action": "inspect", "port": 5000, "images": None}, payload["request"])
        self.assertNotIn(SECRET, json.dumps(payload))

    def test_tunnel_failure_terminates_only_its_own_process(self):
        args = type("Args", (), {"remote": "cloud-alias", "registry_port": 5000, "local_port": 15000})()
        process = mock.Mock()
        process.poll.side_effect = [255, 255]
        with mock.patch.object(CLI.subprocess, "Popen", return_value=process):
            with self.assertRaisesRegex(CLI.UpdateError, "disconnected"):
                with CLI.tunnel(args):
                    self.fail("must not enter disconnected tunnel")
        process.terminate.assert_not_called()
        process.wait.assert_called_once()

    def test_live_tunnel_is_closed_after_interrupt(self):
        args = type("Args", (), {"remote": "cloud-alias", "registry_port": 5000, "local_port": 15000})()
        process = mock.Mock()
        process.poll.return_value = None
        response = mock.MagicMock()
        response.__enter__.return_value.status = 200
        response.__enter__.return_value.headers = {"Docker-Distribution-Api-Version": "registry/2.0"}
        opener = mock.Mock()
        opener.open.return_value = response
        with mock.patch.object(CLI.subprocess, "Popen", return_value=process), \
                mock.patch.object(CLI.Path, "exists", return_value=True), \
                mock.patch.object(CLI.urllib.request, "build_opener", return_value=opener):
            with self.assertRaises(KeyboardInterrupt):
                with CLI.tunnel(args):
                    raise KeyboardInterrupt()
        process.terminate.assert_called_once()
        process.wait.assert_called_once_with(timeout=5)


if __name__ == "__main__":
    unittest.main()
