import json
import os
from pathlib import Path
import shutil
import subprocess
import unittest


ROOT = Path(__file__).resolve().parents[2]


@unittest.skipUnless(shutil.which("docker"), "Docker Compose CLI required")
class WebsiteRuntimeTests(unittest.TestCase):
    def test_cloud_website_has_private_bounded_nginx_writable_paths(self):
        for scenario in ("cloud-namecheap", "cloud-cloudflare"):
            with self.subTest(scenario=scenario):
                directory = ROOT / "deployments" / scenario
                result = subprocess.run(
                    ["docker", "compose", "--project-directory", str(directory),
                     "--env-file", str(directory / "defaults/openparrot.env"),
                     "-f", str(ROOT / "deployments/common/compose/secure.yml"),
                     "-f", str(directory / "compose.yml"),
                     "config", "--format", "json"],
                    env=dict(os.environ),
                    capture_output=True, text=True, check=True,
                )
                service = json.loads(result.stdout)["services"]["openparrotai-website"]
                self.assertTrue(service["read_only"])
                self.assertEqual(service["user"], "101:101")
                self.assertIn("ALL", service["cap_drop"])
                self.assertIn("no-new-privileges:true", service["security_opt"])
                mounts = dict(item.split(":", 1) for item in service["tmpfs"])
                self.assertEqual(set(mounts), {"/tmp", "/var/cache/nginx", "/run"})
                for path, size in (("/var/cache/nginx", "64m"), ("/run", "1m")):
                    options = set(mounts[path].split(","))
                    self.assertTrue({"rw", "noexec", "nosuid", "nodev", "uid=101",
                                     "gid=101", "mode=0700", f"size={size}"} <= options)
                self.assertIn("http://127.0.0.1:8080/", service["healthcheck"]["test"])


if __name__ == "__main__":
    unittest.main()
