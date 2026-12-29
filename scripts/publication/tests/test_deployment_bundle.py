import importlib.util
import io
from contextlib import redirect_stdout
from pathlib import Path
import tempfile
import unittest
import sys
import json
import tarfile
import shutil
import re
import posixpath
import urllib.parse
from unittest import mock

sys.path.insert(0,str(Path(__file__).parents[1]))

spec=importlib.util.spec_from_file_location('bundle',Path(__file__).parents[1]/'deployment_bundle.py')
bundle=importlib.util.module_from_spec(spec)
spec.loader.exec_module(bundle)

spec = importlib.util.spec_from_file_location(
    "deployment_update", Path(__file__).parents[3]/"deployments/common/scripts/deployment_update.py")
update = importlib.util.module_from_spec(spec)
spec.loader.exec_module(update)


class DeploymentTests(unittest.TestCase):
    def test_bundle_links_are_local_or_release_pinned(self):
        with tempfile.TemporaryDirectory() as directory:
            stage = Path(directory)
            (stage / 'common').mkdir()
            (stage / 'common/guide.md').write_text('guide')
            (stage / 'README.md').write_text(
                '[local](common/guide.md) [architecture](../docs/architecture/architecture.md#components)')
            (stage / 'RELEASE-NOTES-DEPLOYMENT.md').write_text('[projects](docs/guides/projects.md)')
            bundle.rewrite_bundle_documentation(stage, '0.9.0')
            self.assertIn('[local](common/guide.md)', (stage / 'README.md').read_text())
            self.assertIn('/blob/v0.9.0/docs/architecture/architecture.md#components',
                          (stage / 'README.md').read_text())
            self.assertIn('/blob/v0.9.0/docs/guides/projects.md',
                          (stage / 'RELEASE-NOTES-DEPLOYMENT.md').read_text())

    def test_requires_complete_real_trusted_registry_digests(self):
        with tempfile.TemporaryDirectory() as directory:
            path=Path(directory)/'images'
            lines=[f'ghcr.io/openparrotai/openparrot-{name}@sha256:'+('a'*64) for name in sorted(bundle.NAMES)]
            path.write_text('\n'.join(lines))
            self.assertEqual(set(bundle.load_images(path)),bundle.NAMES)
            for invalid in (lines[:-1],lines+[lines[0]],[line.replace('a'*64,'0'*64) for line in lines],
                            [line.replace('ghcr.io/openparrotai','private.example') for line in lines]):
                path.write_text('\n'.join(invalid))
                with self.assertRaises(ValueError): bundle.load_images(path)

    def package_fixture(self, directory):
        images={name:f'ghcr.io/openparrotai/openparrot-{name}@sha256:'+('a'*64)
                for name in bundle.NAMES}
        fixture=Path(directory)/'source'
        fixture.mkdir()
        root=Path(__file__).parents[3]
        shutil.copytree(root/'deployments',fixture/'deployments')
        for name in ('release.json','LICENSE','NOTICE','RELEASE-NOTES-DEPLOYMENT.md'):
            shutil.copyfile(root/name,fixture/name)
        # Collected dependency notices are generated and ignored by Git.
        # Structural packaging tests use their own explicit notice fixture.
        notices=fixture/'THIRD-PARTY-LICENSES'
        notices.mkdir()
        notice=b'Synthetic dependency notice for the packaging test only.\n'
        (notices/'test-notice.txt').write_bytes(notice)
        output=Path(directory)/'output'
        with mock.patch.object(bundle.subprocess,'check_output',return_value='b'*40):
            bundle.bundle(fixture,images,output)
        return fixture, images, output

    def test_bundle_rejects_operator_files(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture, images, _ = self.package_fixture(directory)
            (fixture/"deployments/home/openparrot-backup.env").write_text("RESTIC_PASSWORD=local")
            with mock.patch.object(bundle.subprocess, "check_output", return_value="b"*40), \
                    self.assertRaisesRegex(ValueError, "Runtime configuration"):
                bundle.bundle(fixture, images, Path(directory)/"unsafe")

    def test_guided_update_from_previous_release_in_every_scenario(self):
        with tempfile.TemporaryDirectory() as directory:
            _, _, output = self.package_fixture(directory)
            catalog = output/"openparrot-deployment-release.json"
            artifact = output/json.loads(catalog.read_bytes())["publishedArtifact"]["name"]
            update.safe_extract(artifact, Path(directory)/"release", artifact.stat().st_size)
            stage = Path(directory)/"release/openparrot"
            for scenario in bundle.SCENARIOS:
                with self.subTest(scenario=scenario):
                    root = Path(directory)/scenario
                    shutil.copytree(stage, root)
                    receipt = json.loads((root/"deployment-release.json").read_bytes())
                    receipt["releaseVersion"] = "0.9.6"
                    defaults = f"{scenario}/defaults/openparrot.env"
                    helper = "common/scripts/deployment_update.py"
                    (root/"openparrot").write_text("previous CLI")
                    (root/helper).write_text("previous assistant")
                    (root/defaults).write_text((root/defaults).read_text().replace(
                        "OPENPARROT_POSTGRES_COMMAND_TIMEOUT_SECONDS=30",
                        "OPENPARROT_POSTGRES_COMMAND_TIMEOUT_SECONDS=20"))
                    (root/update.POLICY_DEFAULT).write_text(
                        '{"OpenParrot":{"Postgres":{"CommandTimeoutSeconds":20}}}')
                    for relative in ("openparrot", helper, defaults, update.POLICY_DEFAULT):
                        receipt["managedFiles"][relative]["sha256"] = update.sha256(root/relative)
                    (root/"deployment-release.json").write_text(json.dumps(receipt))
                    active = root/scenario
                    policy = active/"openparrot-policy.json"
                    policy.write_text('{"OpenParrot":{"Postgres":{"CommandTimeoutSeconds":20},'
                                      '"Local":"private-policy-value"}}')
                    policy.chmod(0o644)
                    env = active/".env"
                    values = update.parse_dotenv((root/defaults).read_bytes(), "defaults")
                    supplied = {key: "private-test-value"*3 for key, value in values.items()
                                if any(marker in value for marker in update.PLACEHOLDERS)}
                    if scenario.startswith("cloud-"):
                        supplied["OPENPARROT_PUBLIC_HOST"] = "app.operator.test"
                    if scenario != "home":
                        supplied[update.WEBSITE_IMAGE] = "local/site:latest"
                    supplied["LOCAL_EXTENSION"] = "private-extension"
                    env.write_bytes(update.rewrite_dotenv((root/defaults).read_bytes(), supplied))
                    env.chmod(0o600)
                    backup = active/"openparrot-backup.env"
                    backup.write_text("RESTIC_PASSWORD=private-backup\nRESTIC_REPOSITORY=/test\n")
                    backup.chmod(0o600)
                    args = ["--root", str(root), "--scenario", scenario, "--catalog-file", str(catalog)]
                    def snapshot():
                        return {p: (p.stat().st_mtime_ns, update.sha256(p))
                                for p in root.rglob("*") if p.is_file()}
                    before = snapshot()
                    output_text = io.StringIO()
                    with redirect_stdout(output_text), mock.patch.object(update, "postgres_major", return_value=18), \
                            mock.patch.object(update, "validate_target_compose", return_value=None), \
                            mock.patch.object(update, "run") as command:
                        self.assertEqual(0, update.main(args + ["--check", "--details"]))
                        self.assertEqual(before, snapshot())
                        command.assert_not_called()
                        if scenario == "home":
                            backup.chmod(0o644)
                            with mock.patch("sys.stderr", new_callable=io.StringIO), self.assertRaises(SystemExit):
                                update.main(args + ["--yes"])
                            self.assertIn("BLOCKIERT: openparrot-backup.env", output_text.getvalue())
                            command.assert_not_called()
                            backup.chmod(0o600)
                        self.assertIn("CLI: wird aktualisiert", output_text.getvalue())
                        self.assertIn("OpenParrot.Postgres.CommandTimeoutSeconds: neuer Standard", output_text.getvalue())
                        self.assertEqual(0, update.main(args + ["--yes"]))
                    self.assertNotIn("private-", output_text.getvalue())
                    self.assertEqual("verified backup", command.call_args_list[0].args[1])
                    for relative in ("openparrot", helper):
                        self.assertEqual((stage/relative).read_bytes(), (root/relative).read_bytes())
                    self.assertEqual(before[backup], (backup.stat().st_mtime_ns, update.sha256(backup)))
                    after = update.parse_dotenv(env.read_bytes(), "updated")
                    self.assertEqual("30", after["OPENPARROT_POSTGRES_COMMAND_TIMEOUT_SECONDS"])
                    for key, value in supplied.items():
                        self.assertEqual(value, after[key])
                    merged = json.loads(policy.read_bytes())["OpenParrot"]
                    self.assertEqual(30, merged["Postgres"]["CommandTimeoutSeconds"])
                    self.assertEqual("private-policy-value", merged["Local"])
                    state = next((active/".deployment-updates").glob("*/journal.json"))
                    self.assertNotIn("private-", state.read_text())
                    self.assertEqual(before[policy][1], update.sha256(
                        state.parent/"previous"/scenario/policy.name))

    def test_bundle_is_self_describing_and_catalog_is_bound_to_bytes(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture, images, output = self.package_fixture(directory)
            policy_path = fixture/'deployments/release-compatibility.json'
            policy_bytes = (Path(__file__).parents[3]/'deployments/release-compatibility.json').read_bytes()
            source_versions = json.loads(policy_bytes)['inPlaceFromVersions']
            notice = (fixture/'THIRD-PARTY-LICENSES/test-notice.txt').read_bytes()
            catalog=json.loads((output/'openparrot-deployment-release.json').read_text())
            artifact=output/catalog['publishedArtifact']['name']
            self.assertEqual(catalog['publishedArtifact']['size'],artifact.stat().st_size)
            import hashlib
            self.assertEqual(catalog['publishedArtifact']['sha256'],hashlib.sha256(artifact.read_bytes()).hexdigest())
            with tarfile.open(artifact) as archive:
                lock = json.load(archive.extractfile('openparrot/common/backend-images.lock.json'))
                self.assertEqual(lock, json.loads((output/'backend-images.lock.json').read_text()))
                self.assertEqual(lock['images'], images)
                self.assertEqual(lock['sourceRevision'], 'b' * 40)
                for scenario in bundle.SCENARIOS:
                    traefik = archive.extractfile(f'openparrot/{scenario}/defaults/traefik.yml').read().decode()
                    self.assertIn('Path(`/api/client-compatibility`)', traefik, scenario)
                    self.assertNotIn('PathPrefix(`/api/client-compatibility`)', traefik, scenario)
                    defaults = archive.extractfile(f'openparrot/{scenario}/defaults/openparrot.env').read().decode()
                    for name, reference in images.items():
                        key = 'OPENPARROT_' + name.upper().replace('-', '_') + '_IMAGE'
                        self.assertEqual(re.findall(r'^' + key + r'=(.*)$', defaults, re.MULTILINE), [reference])
                release=json.load(archive.extractfile('openparrot/deployment-release.json'))
                self.assertEqual(policy_bytes,policy_path.read_bytes())
                self.assertEqual(list(dict.fromkeys(source_versions+[release['releaseVersion']])),
                                 release['compatibility']['inPlaceFromVersions'])
                schema=json.load(archive.extractfile('openparrot/common/environment-schema.json'))
                for scenario in bundle.SCENARIOS:
                    variables = schema['scenarios'][scenario]['variables']
                    self.assertEqual('release', variables['OPENPARROT_CONNECT_IMAGE']['updatePolicy'])
                    self.assertTrue(variables['OPENPARROT_CONNECT_IMAGE']['required'])
                    if scenario != 'home':
                        website = variables['OPENPARROT_WEBSITE_IMAGE']
                        self.assertEqual('preserve', website['updatePolicy'])
                        self.assertFalse(website['required'])
                # Every shipped guide must work from the standalone bundle.
                names = set(archive.getnames())
                self.assertIn('openparrot/RELEASE-NOTES-DEPLOYMENT.md', names)
                self.assertFalse(any(name.endswith('.de.md') for name in names))
                self.assertIn('openparrot/common/operations/guided-updates.md', names)
                self.assertNotIn('openparrot/common/operations/deployment-updates.md', names)
                for member in archive.getmembers():
                    if not member.name.endswith('.md') or not member.isfile():
                        continue
                    text = archive.extractfile(member).read().decode()
                    for target in re.findall(r'\[[^\]]*\]\(([^\s)]+)\)', text):
                        url = urllib.parse.urlsplit(target)
                        if url.scheme or url.netloc or not url.path:
                            continue
                        resolved = posixpath.normpath(posixpath.join(posixpath.dirname(member.name), url.path))
                        self.assertIn(resolved, names, member.name + ' -> ' + target)
                self.assertEqual(notice,archive.extractfile(
                    'openparrot/THIRD-PARTY-LICENSES/test-notice.txt').read())
            self.assertEqual(release['releaseVersion'], json.loads((fixture/'release.json').read_text())['version'])
            expected_contract=json.loads((fixture/'release.json').read_text())['apiContract']
            self.assertEqual(release['apiContract'],expected_contract)
            self.assertEqual(release['minimumAppVersion'],'0.9.0')
            self.assertEqual(catalog['apiContract'],expected_contract)
            self.assertEqual(catalog['minimumAppVersion'],'0.9.0')
            self.assertEqual(release['compatibility']['postgresMajor'],18)
            self.assertTrue(release['managedFiles']['openparrot']['mode'] & 0o111)
            variable=schema['scenarios']['home']['variables']['OPENPARROT_POSTGRES_PASSWORD']
            self.assertTrue(variable['required'])
            self.assertTrue(variable['secret'])

    def test_invalid_target_version_cannot_create_a_bundle(self):
        for version in (None,17,'0.9.2/../../other','latest'):
            with self.subTest(version=version),tempfile.TemporaryDirectory() as directory:
                root=Path(directory);(root/'deployments').mkdir()
                policy=Path(__file__).parents[3]/'deployments/release-compatibility.json'
                shutil.copyfile(policy,root/'deployments/release-compatibility.json')
                (root/'release.json').write_text(json.dumps({'version':version}))
                output=root/'output'
                with mock.patch.object(bundle.subprocess,'check_output') as git:
                    with self.assertRaises(ValueError):bundle.bundle(root,{},output)
                    git.assert_not_called()
                self.assertFalse(output.exists())

    def test_bundle_rejects_an_empty_source_compatibility_policy(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory); (root/'deployments').mkdir()
            source=Path(__file__).parents[3]
            shutil.copyfile(source/'release.json',root/'release.json')
            policy=json.loads((source/'deployments/release-compatibility.json').read_text())
            policy['inPlaceFromVersions']=[]
            (root/'deployments/release-compatibility.json').write_text(json.dumps(policy))
            with mock.patch.object(bundle.subprocess,'check_output') as git:
                with self.assertRaisesRegex(ValueError,'compatibility policy'):
                    bundle.bundle(root,{},root/'output')
                git.assert_not_called()


if __name__=='__main__': unittest.main()
