import os
import shutil
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).parents[3]
BACKUP = ROOT/"deployments/common/scripts/backup-openparrot.sh"


@unittest.skipUnless(shutil.which("flock"), "requires Linux flock; run in the documented Linux environment")
class BackupRecoverySetTests(unittest.TestCase):
    def test_update_recovery_set_is_verified_and_leaves_writers_stopped(self):
        with tempfile.TemporaryDirectory(prefix='openparrot-pg-fixture-') as directory:
            root = Path(directory)
            deployment = root/"home"; fake_bin = root/"bin"
            fake_bin.mkdir(); deployment.mkdir()
            for path in ("certs", "jwt", "data", "workspace", "agent-workspaces",
                         "route-data", "traefik"):
                (deployment/path).mkdir()
            (deployment/".env").write_text("SECRET=value\n")
            (deployment/"openparrot-policy.json").write_text("{}\n")
            compose = deployment/"compose.yml"; compose.write_text("services: {}\n")
            docker_log = root/"docker.log"; restic_log = root/"restic.log"
            docker = fake_bin/"docker"
            docker.write_text("""#!/bin/sh
printf '%s\\n' "$*" >> "$FAKE_DOCKER_LOG"
case "$*" in
  *"compose "*"config --services"*)
    awk 'BEGIN { print "openparrotai-connect"; for(i=0;i<50000;i++) print "fixture-service-"i; print "openparrotai-postgres" }' || exit 141 ;;

  *"compose "*"ps -q --status running openparrotai-connect"*) printf 'container-id\\n' ;;
  *"compose "*"ps -q --status running"*) ;;
  "volume inspect "*) exit 1 ;;
  "inspect "*) exit 1 ;;
  "run --rm "*) tar -cf - --files-from /dev/null ;;
  "exec openparrotai-postgres pg_isready"*) exit 0 ;;
  *"exec openparrotai-postgres pg_dump"*) printf 'database-dump' ;;
  *"exec -i openparrotai-postgres sh -c"*)
    head -c 1 >/dev/null
    case "$*" in *"cat >/dev/null"*) cat >/dev/null ;; esac ;;
  *"image inspect"*) printf 'digest image-id\\n' ;;
esac
exit 0
""")
            restic = fake_bin/"restic"
            restic.write_text("""#!/bin/sh
printf '%s\\n' "$*" >> "$FAKE_RESTIC_LOG"
case "$1" in
  backup) case "$*" in *"--stdin"*) cat >/dev/null ;; esac ;;
  snapshots) printf '[{"short_id":"snapshot1"}]\\n' ;;
  dump) case "$*" in *"docker-volumes/"*) tar -cf - --files-from /dev/null ;; *) dd if=/dev/zero bs=65536 count=32 2>/dev/null || exit 141 ;; esac ;;
  find) printf '/manifest.txt\\n' ;;
  check) exit 0 ;;
esac
exit 0
""")
            docker.chmod(0o755); restic.chmod(0o755)
            environment = dict(os.environ)
            environment.update({
                "PATH": str(fake_bin)+os.pathsep+environment["PATH"],
                "FAKE_DOCKER_LOG": str(docker_log), "FAKE_RESTIC_LOG": str(restic_log),
                "RESTIC_REPOSITORY": str(root/"repository"), "RESTIC_PASSWORD": "secret",
                "OPENPARROT_BACKUP_DEPLOYMENT_ROOT": str(deployment),
                "OPENPARROT_BACKUP_ENV_FILE": str(deployment/".env"),
                "OPENPARROT_BACKUP_PROJECT_DIRECTORY": str(deployment),
                "OPENPARROT_BACKUP_PROJECT_NAME": "openparrot-home",
                "OPENPARROT_BACKUP_COMPOSE_FILES": str(compose),
                "OPENPARROT_BACKUP_STAGING_ROOT": str(root/"staging"),
                "OPENPARROT_BACKUP_LOCK_FILE": str(root/"backup.lock"),
                "OPENPARROT_BACKUP_MAXIMUM_TEMPORARY_BYTES": "1048576",
                "OPENPARROT_BACKUP_STALE_DIRECTORY_AGE_MINUTES": "60",
                "OPENPARROT_BACKUP_LOCK_TIMEOUT_SECONDS": "1",
                "OPENPARROT_BACKUP_RESTIC_PROCESS_TIMEOUT_SECONDS": "30",
                "OPENPARROT_BACKUP_DATABASE_PROCESS_TIMEOUT_SECONDS": "30",
                "OPENPARROT_BACKUP_STREAM_BUFFER_BYTES": "1024",
                "OPENPARROT_BACKUP_SET_ID": "20260924T120000Z-123456abcdef",
                "OPENPARROT_BACKUP_LEAVE_SERVICES_STOPPED": "true",
            })
            result = subprocess.run(["bash", str(BACKUP)], env=environment,
                                    capture_output=True, text=True, timeout=30)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("verified recovery set: 20260924T120000Z-123456abcdef", result.stdout)
            docker_calls = docker_log.read_text()
            self.assertIn("stop --timeout 90 openparrotai-connect", docker_calls)
            self.assertNotIn("up -d openparrotai-connect", docker_calls)
            restic_calls = restic_log.read_text()
            self.assertIn("--tag backup-set-20260924T120000Z-123456abcdef", restic_calls)
            self.assertIn("--tag openparrot-update-protected", restic_calls)
            self.assertIn("check --read-data", restic_calls)
            self.assertIn("\ncheck --read-data\n", "\n" + restic_calls)
            # A fixture path may contain "pg"; it is not a PostgreSQL argument.
            self.assertEqual(restic_calls.replace(str(root), "").count("pg"), 0)
            self.assertGreaterEqual(restic_calls.count("snapshots"), 5)

            fresh = subprocess.run(["bash", str(BACKUP)], env=environment,
                                   capture_output=True, text=True, timeout=30)
            self.assertEqual(fresh.returncode, 0, fresh.stderr)
            (deployment/"workspace").rmdir()
            docker_log.write_text("")
            failed = subprocess.run(["bash", str(BACKUP)], env=environment,
                                    capture_output=True, text=True, timeout=30)
            self.assertNotEqual(failed.returncode, 0)
            self.assertIn("required update recovery path is missing", failed.stderr)
            self.assertIn("up -d --no-deps openparrotai-connect", docker_log.read_text())


if __name__ == "__main__":
    unittest.main()
