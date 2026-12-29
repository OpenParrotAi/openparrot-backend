import hashlib
import importlib.util
import json
import os
from pathlib import Path
import pwd
import shutil
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / 'deployments/common/scripts/openparrot-host.py'
spec = importlib.util.spec_from_file_location('openparrot_host', SCRIPT)
host = importlib.util.module_from_spec(spec)
spec.loader.exec_module(host)

CONFIG = {'scenario': 'source', 'root': str(ROOT), 'operator': pwd.getpwuid(os.getuid()).pw_name}


class HostAutomationTests(unittest.TestCase):


    def test_diagnostics_bound_stderr_and_hung_children(self):
        self.assertEqual('ok', host.capture([sys.executable, '-c', 'print("ok",end="")']))
        with self.assertRaises(ValueError):
            host.capture([sys.executable, '-c', 'import sys;sys.stderr.write("x"*70000)'])
        with self.assertRaises(TimeoutError):
            host.capture([sys.executable, '-c', 'import time;time.sleep(60)'], timeout=.1)

    def test_units_keep_compose_unprivileged_and_retry_dependencies(self):
        units = host.units(CONFIG)
        self.assertEqual({'openparrot-stack.service'}, set(units))
        self.assertIn('Requires=docker.service', units['openparrot-stack.service'])
        self.assertIn('Restart=on-failure', units['openparrot-stack.service'])
        self.assertIn('RestartSec=15', units['openparrot-stack.service'])
        self.assertIn('ExecStop=', units['openparrot-stack.service'])
        self.assertNotIn('--build', units['openparrot-stack.service'])


    def test_compose_project_identity_is_preserved(self):
        self.assertNotIn('--project-name', host.compose_command(CONFIG))
        for scenario in host.SCENARIOS[1:]:
            config = dict(CONFIG, root=str(ROOT / 'deployments'), scenario=scenario)
            command = host.compose_command(config)
            self.assertIn('openparrot-' + scenario, command)

    def test_install_registers_checksums_of_rendered_stack_units(self):
        with tempfile.TemporaryDirectory() as directory:
            config = Path(directory)/"host.json"
            with patch.object(host, "CONFIG", config), patch.object(host.os, "geteuid", return_value=0), \
                    patch.object(host, "render_config", return_value=CONFIG.copy()), \
                    patch.object(host, "install_file") as write, patch.object(host.subprocess, "run"):
                host.install(SimpleNamespace(**CONFIG))
            contents = {call.args[0]: call.args[1] for call in write.call_args_list}
            registration = json.loads(contents[config])
            unit = Path("/etc/systemd/system/openparrot-stack.service")
            self.assertEqual({unit.name: hashlib.sha256(contents[unit].encode()).hexdigest()},
                             registration["unitSha256"])

    def test_atomic_registration_is_idempotent_and_rejects_symlinks(self):
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory) / 'host.json'
            host.atomic_write(target, '{}')
            inode = target.stat().st_ino
            host.atomic_write(target, '{}')
            self.assertEqual(inode, target.stat().st_ino)
            link = Path(directory) / 'link'
            link.symlink_to(target)
            with self.assertRaises(ValueError):
                host.atomic_write(link, 'changed')

    def test_privileged_installation_rejects_writable_parent(self):
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(ValueError, 'root-owned'):
                host.install_file(Path(directory) / 'program', 'must not be installed')

    @unittest.skipUnless(shutil.which('systemd-analyze'), 'systemd verification requires a systemd host')
    def test_systemd_units_verify(self):
        with tempfile.TemporaryDirectory() as directory:
            files = []
            for name, text in host.units(CONFIG).items():
                path = Path(directory) / name
                path.write_text(text)
                files.append(str(path))
            result = subprocess.run(['systemd-analyze', 'verify', '--man=no', *files],
                                    capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stderr)


    def test_every_compose_scenario_renders_supported_services(self):
        for scenario in host.SCENARIOS:
            if scenario == 'source':
                command = ['docker', 'compose', '--env-file', str(ROOT / 'docker/.env.local.example'),
                           '-f', str(ROOT / 'docker/compose.local-source.yml')]
            else:
                root = ROOT / 'deployments'
                command = ['docker', 'compose', '--env-file', str(root / scenario / 'defaults/openparrot.env')]
                if scenario != 'local-images':
                    command += ['-f', str(root / 'common/compose/secure.yml')]
                command += ['-f', str(root / scenario / 'compose.yml')]
            environment = dict(os.environ, OPENPARROT_DOCKER_SOCKET_GID='956')
            result = subprocess.run(command + ['config', '--format', 'json'], env=environment,
                                    capture_output=True, text=True, check=True)
            model = json.loads(result.stdout)
            with self.subTest(scenario=scenario):
                self.assertIn('openparrotai-egress', model['services'])
                expected = {'openparrotai-' + name for name in
                            ('connect', 'workspace', 'route', 'session', 'settings', 'identity',
                             'egress', 'monitor', 'monitor-socket-proxy', 'postgres')}
                self.assertEqual(expected, set(model['services']) - {'traefik', 'openparrotai-website'})


if __name__ == '__main__':
    unittest.main()
