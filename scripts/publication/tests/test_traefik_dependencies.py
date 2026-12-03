"""Exercise the gateway retirement guard on local and CI consumption paths."""
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import check_traefik_dependencies as guard


class GatewayDependencyTests(unittest.TestCase):
    def test_current_repository_has_no_executable_retired_dependency(self):
        self.assertEqual([], guard.violations(guard.ROOT))

    def test_rejects_registry_mirror_and_helpers_in_every_consumer(self):
        paths = ('deployments/common/compose/secure.yml', 'docker/Dockerfile.gateway',
                 '.github/workflows/build.yaml', '.gitea/workflows/security.yaml',
                 '.gitea/scripts/security.py', 'scripts/update.sh', 'scripts/test_update.py',
                 'services/Gateway/Dockerfile', 'testing/compose/integration.yml')
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name in paths:
                path = root / name; path.parent.mkdir(parents=True, exist_ok=True)
                for reference in ('dhi.io/traefik:old', 'ghcr.io/openparrotai/traefik-dhi@sha256:abc',
                                  'python3 mirror_traefik_dhi.py', 'inspect_traefik_dhi_signatures.py'):
                    with self.subTest(path=name, reference=reference):
                        path.write_text(reference + '\n')
                        failures = guard.violations(root)
                        self.assertEqual([name + ':1: retired gateway dependency'], failures)
                        self.assertNotIn(reference, failures[0])
                path.unlink()

    def test_public_digest_and_negative_tests_are_allowed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            files = {'docker/compose.yml': 'image: ghcr.io/openparrotai/traefik@sha256:' + 'a' * 64,
                     'scripts/publication/tests/test_negative.py': 'dhi.io/traefik',
                     guard.SELF: 'traefik-dhi', '.gitea/generated/old.json': 'dhi.io/traefik'}
            for name, text in files.items():
                path = root / name; path.parent.mkdir(parents=True, exist_ok=True); path.write_text(text)
            self.assertEqual([], guard.violations(root))

    def test_symlink_cannot_hide_a_deployment_input(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory); (root / 'docker').mkdir()
            (root / 'external').write_text('image: safe')
            (root / 'docker/compose.yml').symlink_to(root / 'external')
            self.assertEqual(['docker/compose.yml: symlink input is not allowed'], guard.violations(root))


if __name__ == '__main__':
    unittest.main()
