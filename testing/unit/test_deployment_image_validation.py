from pathlib import Path
import re
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
PINNED = "registry.test/openparrot@sha256:" + "a" * 64
PROTECTED = (
    "CONNECT", "ROUTE", "SESSION", "WORKSPACE", "SETTINGS",
    "IDENTITY", "EGRESS", "MONITOR", "MONITOR_SOCKET_PROXY",
)


class DeploymentImageValidationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        source = (ROOT / "deployments/openparrot").read_text()
        # Exercise the CLI's actual validation functions without provisioning a host.
        names = ("fail", "env_value", "require_value", "validate_image_digest",
                 "validate_release_image_digests")
        cls.functions = "\n".join(
            re.search(rf"^{name}\(\) \{{\n.*?^\}}", source, re.M | re.S).group()
            for name in names
        )

    def validate(self, website=PINNED, scenario="cloud-namecheap", overrides=None):
        values = {f"OPENPARROT_{name}_IMAGE": PINNED for name in PROTECTED}
        if website is not None:
            values["OPENPARROT_WEBSITE_IMAGE"] = website
        values.update(overrides or {})
        with tempfile.TemporaryDirectory() as directory:
            env_file = Path(directory) / ".env"
            env_file.write_text("".join(f"{k}={v}\n" for k, v in values.items()))
            return subprocess.run(
                ["sh", "-eu", "-c", self.functions
                 + '\nenv_file=$1\nscenario=$2\nvalidate_release_image_digests',
                 "image-validation", str(env_file), scenario],
                capture_output=True, text=True,
            )

    def test_website_accepts_tags_and_valid_digests(self):
        for scenario in ("local-images", "cloud-cloudflare", "cloud-namecheap"):
            for website in ("openparrot.ai/openparrot-website:latest",
                            "localhost:5000/website:v2", PINNED):
                with self.subTest(scenario=scenario, website=website):
                    result = self.validate(website, scenario)
                    self.assertEqual(result.returncode, 0, result.stderr)

    def test_website_requires_a_configured_value(self):
        for website in (None, "", "__CONFIGURE_WEBSITE_IMAGE__"):
            with self.subTest(website=website):
                result = self.validate(website)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("OPENPARROT_WEBSITE_IMAGE", result.stderr)

    def test_explicit_website_digests_remain_validated(self):
        for website in ("website@sha256:abc", "website@sha256:" + "g" * 64,
                        "website@sha512:" + "a" * 128):
            with self.subTest(website=website):
                result = self.validate(website)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("OPENPARROT_WEBSITE_IMAGE", result.stderr)

    def test_other_images_still_require_valid_digests(self):
        for name in PROTECTED:
            for ref in ("registry.test/image:latest", "registry.test/image@sha256:abc"):
                with self.subTest(name=name, ref=ref):
                    key = f"OPENPARROT_{name}_IMAGE"
                    result = self.validate(overrides={key: ref})
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(key, result.stderr)

    def test_home_does_not_require_a_website(self):
        result = self.validate(None, "home")
        self.assertEqual(result.returncode, 0, result.stderr)


if __name__ == "__main__":
    unittest.main()
