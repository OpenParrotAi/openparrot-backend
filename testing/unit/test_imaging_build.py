"""Keep the image pipeline deployable without proprietary build credentials."""
from pathlib import Path
import subprocess
import unittest
import xml.etree.ElementTree as ET
import yaml

ROOT = Path(__file__).resolve().parents[2]

class ImagingBuildTests(unittest.TestCase):
    def test_only_image_services_reference_imaging_and_linux_assets(self):
        consumers = set()
        for project in (ROOT / "services").glob("*/*.csproj"):
            tree = ET.parse(project)
            self.assertFalse(any(p.get("Include") == "SixLabors.ImageSharp" for p in tree.iter("PackageReference")))
            if any("OpenParrot.Imaging" in p.get("Include", "") for p in tree.iter("ProjectReference")):
                consumers.add(project.parent.name)
                native = [p for p in tree.iter("PackageReference") if p.get("Include") == "SkiaSharp.NativeAssets.Linux.NoDependencies"]
                self.assertEqual(["4.153.1"], [p.get("Version") for p in native])
        self.assertEqual({"OpenParrot.Workspace", "OpenParrot.Identity", "OpenParrot.Settings"}, consumers)

    def test_builds_do_not_reference_license_secrets(self):
        for name in ["docker/Dockerfile.service", "docker/image-specs.sh", "docker/compose.local-source.yml", ".github/workflows/release.yml", ".gitea/workflows/publish_images.yaml"]:
            content = (ROOT / name).read_text()
            self.assertNotIn("sixlabors", content.lower(), name)
        compose = yaml.safe_load((ROOT / "docker/compose.local-source.yml").read_text())
        self.assertNotIn("sixlabors_license", compose.get("secrets", {}))

    def test_docker_copies_imaging_before_restore_and_publish(self):
        dockerfile = (ROOT / "docker/Dockerfile.service").read_text()
        self.assertLess(dockerfile.index("COPY services/OpenParrot.Imaging/OpenParrot.Imaging.csproj"), dockerfile.index("dotnet restore"))
        self.assertLess(dockerfile.index("COPY services/OpenParrot.Imaging/ services/OpenParrot.Imaging/"), dockerfile.index("dotnet publish"))

    def test_shared_imaging_change_selects_all_three_consumers(self):
        result = subprocess.run(["bash", "docker/select-release-images.sh", "--changed-file", "services/OpenParrot.Imaging/RasterImages.cs"], cwd=ROOT, check=True, capture_output=True, text=True)
        self.assertEqual({"workspace", "identity", "settings"}, set(result.stdout.splitlines()))

if __name__ == "__main__":
    unittest.main()
