import os
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).parents[3]
SOURCE = (ROOT / 'deployments/openparrot').read_text()
FUNCTION = SOURCE[SOURCE.index('render_traefik() {'):SOURCE.index('\ncompose() {')]


class TraefikRenderTests(unittest.TestCase):
    def render(self, root, scenario='home', path=None):
        script = '''set -eu
scenario_dir=$TEST_ROOT
defaults_dir=$TEST_ROOT/defaults
scenario=$TEST_SCENARIO
env_value() { printf '%s\\n' 'openparrot.home.arpa'; }
fail() { echo "$*" >&2; exit 1; }
''' + FUNCTION + '\nrender_traefik\n'
        env = dict(os.environ, TEST_ROOT=str(root), TEST_SCENARIO=scenario)
        if path:
            env['PATH'] = str(path) + os.pathsep + env['PATH']
        return subprocess.run(['/bin/sh', '-c', script], env=env, capture_output=True, text=True)

    def fixture(self, root):
        (root / 'defaults').mkdir()
        (root / 'defaults/traefik.yml').write_text('host: __APP_HOST__\ntls: enabled\n')

    def test_unchanged_render_preserves_watched_file_inode_and_timestamp(self):
        for scenario in ('home', 'local-images'):
            with self.subTest(scenario=scenario), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                self.fixture(root)
                self.assertEqual(0, self.render(root, scenario).returncode)
                target = root / 'traefik/traefik.yml'
                before = target.stat()
                self.assertEqual(0, self.render(root, scenario).returncode)
                after = target.stat()
                self.assertEqual((before.st_ino, before.st_mtime_ns), (after.st_ino, after.st_mtime_ns))
                self.assertEqual(0o644, after.st_mode & 0o777)
                self.assertEqual([], list(root.glob('.traefik-render.*')))

    def test_render_failure_preserves_active_configuration(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            self.assertEqual(0, self.render(root).returncode)
            target = root / 'traefik/traefik.yml'
            original = target.read_bytes()
            binary = root / 'bin'
            binary.mkdir()
            fake = binary / 'sed'
            fake.write_text('#!/bin/sh\nprintf partial\nexit 1\n')
            fake.chmod(0o755)
            self.assertNotEqual(0, self.render(root, path=binary).returncode)
            self.assertEqual(original, target.read_bytes())
            self.assertEqual([], list(root.glob('.traefik-render.*')))

    def test_configuration_symlink_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / 'traefik').mkdir()
            external = root / 'external'
            external.write_text('preserve')
            (root / 'traefik/traefik.yml').symlink_to(external)
            self.assertNotEqual(0, self.render(root).returncode)
            self.assertEqual('preserve', external.read_text())


class SmokeContractTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        binary = self.root / 'bin'
        binary.mkdir()
        self.captured = self.root / 'request'
        self.docker_called = self.root / 'docker-called'
        docker = binary / 'docker'
        docker.write_text('''#!/bin/sh
touch "$SMOKE_DOCKER_CALLED"
case "$*" in
    *'/api/audit/events'*) printf 201 ;;
    *) printf '{"accessToken":"test-only-internal-token"}' ;;
esac
''')
        docker.chmod(0o755)
        curl = binary / 'curl'
        curl.write_text('''#!/bin/sh
set -eu
if [ -n "$EXPECTED_CA" ]; then
    [ "$1" = --cacert ] && [ "$2" = "$EXPECTED_CA" ] && [ "$3" = --no-insecure ] || exit 90
    shift 3
fi
[ "$1" = --noproxy ] || exit 91
case "$*" in
    */healthz) printf '%s' "$SMOKE_HEALTH_STATUS" ;;
    *'/api/messages'*)
        IFS= read -r header
        printf '%s\\n%s\\n' "$header" "$*" > "$SMOKE_CAPTURE"
        printf '%s' "$SMOKE_MESSAGE_STATUS"
        ;;
    *) exit 92 ;;
esac
''')
        curl.chmod(0o755)
        self.env = dict(
            os.environ, PATH=str(binary) + os.pathsep + os.environ['PATH'],
            OPENPARROT_API_KEY='', OPENPARROT_SECURITY_CLIENT_API_KEY='test-only-client',
            OPENPARROT_SMOKE_INTERNAL_MTLS='true', OPENPARROT_SMOKE_TOOL_NAME='',
            OPENPARROT_SMOKE_ACCESS_TOKEN='', OPENPARROT_SMOKE_USER_ID='', OPENPARROT_SMOKE_AGENT_ID='',
            OPENPARROT_INGRESS_CA_CERT='', EXPECTED_CA='', SMOKE_CAPTURE=str(self.captured),
            SMOKE_DOCKER_CALLED=str(self.docker_called), SMOKE_HEALTH_STATUS='200', SMOKE_MESSAGE_STATUS='202',
        )

    def run_smoke(self, *arguments, **env):
        return subprocess.run(
            ['/bin/sh', str(ROOT / 'deployments/common/scripts/smoke-test.sh'), *arguments],
            env=self.env | env, capture_output=True, text=True,
        )

    def test_full_smoke_submits_on_app_channel_with_integration_key(self):
        result = self.run_smoke()
        self.assertEqual(0, result.returncode, result.stderr)
        header, arguments = self.captured.read_text().splitlines()
        self.assertEqual('X-OpenParrot-ApiKey: test-only-client', header)
        self.assertIn('"channel":"App"', arguments)
        self.assertIn('session-audit=201', result.stdout)

    def test_full_smoke_uses_user_token_and_home_ca(self):
        ca = str(self.root / 'Home CA.crt')
        result = self.run_smoke(
            OPENPARROT_INGRESS_CA_CERT=ca, EXPECTED_CA=ca,
            OPENPARROT_SMOKE_ACCESS_TOKEN='test.user.token', OPENPARROT_SMOKE_USER_ID='test-user',
            OPENPARROT_SMOKE_AGENT_ID='test-agent',
        )
        self.assertEqual(0, result.returncode, result.stderr)
        header, arguments = self.captured.read_text().splitlines()
        self.assertEqual('Authorization: Bearer test.user.token', header)
        self.assertNotIn('test.user.token', arguments)
        self.assertIn('"userId":"test-user"', arguments)
        self.assertIn('"agentId":"test-agent"', arguments)
        self.assertIn('session-audit=201', result.stdout)

    def test_health_only_needs_no_credentials_and_skips_message_and_audit(self):
        for status, exit_code in (('200', 0), ('503', 1)):
            with self.subTest(status=status):
                result = self.run_smoke('--health-only', OPENPARROT_SECURITY_CLIENT_API_KEY='',
                                        SMOKE_HEALTH_STATUS=status)
                self.assertEqual(exit_code, result.returncode, result.stderr)
                self.assertFalse(self.captured.exists())
                self.assertFalse(self.docker_called.exists())

    def test_integration_key_forbidden_recommends_authenticated_user(self):
        result = self.run_smoke(SMOKE_MESSAGE_STATUS='403')
        self.assertNotEqual(0, result.returncode)
        self.assertIn('expected 202, got 403', result.stderr)
        self.assertIn('smoke --health-only', result.stderr)
        for variable in ('ACCESS_TOKEN', 'USER_ID', 'AGENT_ID'):
            self.assertIn('OPENPARROT_SMOKE_' + variable, result.stderr)
        self.assertNotIn('test-only-client', result.stderr)

    def test_user_token_forbidden_reports_access_failure_without_retrying_with_key(self):
        result = self.run_smoke(
            SMOKE_MESSAGE_STATUS='403', OPENPARROT_SMOKE_ACCESS_TOKEN='test.user.token',
            OPENPARROT_SMOKE_USER_ID='test-user', OPENPARROT_SMOKE_AGENT_ID='test-agent',
        )
        self.assertNotEqual(0, result.returncode)
        self.assertIn('expected 202, got 403', result.stderr)
        self.assertIn('access to the selected agent', result.stderr)
        self.assertNotIn('test.user.token', result.stderr)
        self.assertEqual('Authorization: Bearer test.user.token', self.captured.read_text().splitlines()[0])

    def test_user_token_requires_a_user_and_agent(self):
        result = self.run_smoke(OPENPARROT_SMOKE_ACCESS_TOKEN='test.user.token')
        self.assertNotEqual(0, result.returncode)
        self.assertIn('OPENPARROT_SMOKE_USER_ID and OPENPARROT_SMOKE_AGENT_ID', result.stderr)
        self.assertFalse(self.captured.exists())
