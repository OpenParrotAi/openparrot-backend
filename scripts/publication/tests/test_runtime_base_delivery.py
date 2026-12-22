from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parents[1]))
import test_runtime_base as base_tests
import runtime_base as runtime


class RuntimeDeliveryTests(unittest.TestCase):
    def fixture(self, root):
        helper = base_tests.RuntimeBaseTests(); helper.fixture(root)
        self.lock, self.archives = helper.lock, helper.archives
        self.lock['recipe_sha256'] = runtime.load_lock()['recipe_sha256']
        self.lock_path = root / 'package.lock.json'
        self.lock_path.write_text(json.dumps(self.lock))
        self.layout, self.assets = root / 'layout', root / 'assets'
        runtime.stage_archives(self.archives, self.layout, self.lock)
        self.assets.mkdir()
        for name in runtime.ASSETS: (self.assets / name).write_bytes(b'fixture corresponding sources and notices')
        now = datetime.now(timezone.utc).isoformat()
        (self.assets / 'trivy-db-metadata.json').write_text(json.dumps({'UpdatedAt': now}))
        for arch in ('amd64', 'arm64'):
            components, packages = [], []
            for number in range(97):
                name = 'package' + str(number)
                purl = f'pkg:deb/ubuntu/{name}@1?arch={arch}&distro=ubuntu-24.04'
                components.append({'name': name, 'version': '1', 'purl': purl})
                packages.append({'Name': name, 'Version': '1', 'ID': name + '@1', 'Arch': arch,
                                 'Identifier': {'PURL': purl}})
            (self.assets / f'runtime-base-{arch}.cdx.json').write_text(json.dumps({'bomFormat': 'CycloneDX', 'components': components}))
            (self.assets / f'runtime-base-{arch}.trivy.json').write_text(json.dumps({
                'ArtifactType': 'container_image', 'CreatedAt': now,
                'Metadata': {'ImageID': self.lock['platforms'][arch]['config_digest']},
                'Results': [{'Class': 'os-pkgs', 'Packages': packages}]}))
            (self.assets / f'runtime-base-{arch}.probe.json').write_text(json.dumps({
                'architecture': arch, 'config_digest': self.lock['platforms'][arch]['config_digest'],
                'uid': 1654, 'runtime': '10.0.16', 'aspnet': '10.0.16', 'apt': '2.8.4ubuntu0.1',
                'libapt-pkg6.0t64': '2.8.4ubuntu0.1', 'executed': True, 'network': 'none',
                'read_only': True, 'capabilities': 'none'}))
        self.patches = [patch.object(runtime, 'LOCK_PATH', self.lock_path),
                        patch.object(runtime, 'verify_source_materials')]
        for item in self.patches: item.start(); self.addCleanup(item.stop)
        self.result = runtime.seal(self.layout, self.assets, 'a' * 40, self.lock)

    def registry(self):
        class FakeRegistry:
            values = {}
            writes = 0
            interrupt = False
            corrupt_readback = False
            def read(inner, kind, digest):
                if digest not in inner.values: raise runtime.MissingManifest()
                return inner.values[digest]
            def copy(inner, layout, digest):
                inner.writes += 1
                paths = list((Path(layout) / 'blobs/sha256').iterdir())
                for number, path in enumerate(paths):
                    inner.values['sha256:' + path.name] = path.read_bytes()
                    if inner.interrupt and number == 1: raise RuntimeError('transport interrupted')
                if inner.corrupt_readback: inner.values[digest] = b'corrupt'
        return FakeRegistry()

    def deliver(self, registry):
        return runtime.publish(self.layout, self.assets, self.lock, self.result['candidate_sha256'], registry)

    def test_offline_plan_does_not_execute_commands_or_read_registry_credentials(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory).resolve())
            with patch.object(runtime.subprocess, 'run', side_effect=AssertionError('external execution')):
                result = runtime.plan(self.layout, self.assets, self.lock)
            self.assertFalse(result['credentials_read']); self.assertFalse(result['network_used'])
            self.assertEqual(runtime.REPOSITORY + '@' + self.lock['index_digest'], result['reference'])

    def test_interrupted_digest_copy_resumes_and_identical_retry_writes_nothing(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory).resolve()); registry = self.registry(); registry.interrupt = True
            with self.assertRaises(RuntimeError): self.deliver(registry)
            registry.interrupt = False
            result = self.deliver(registry)
            self.assertTrue(result['published']); self.assertFalse(result['named_tags_written'])
            before = registry.writes
            self.assertFalse(self.deliver(registry)['registry_copy_performed'])
            self.assertEqual(before, registry.writes)

    def test_conflicting_existing_blob_is_rejected_even_when_other_blobs_are_missing(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory).resolve()); registry = self.registry()
            registry.values[self.lock['index_digest']] = b'wrong existing index'
            with self.assertRaises(ValueError): self.deliver(registry)
            self.assertEqual(0, registry.writes)

    def test_corrupt_readback_fails_publication_acceptance(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory).resolve()); registry = self.registry(); registry.corrupt_readback = True
            with self.assertRaises(ValueError): self.deliver(registry)

    def test_original_materials_are_bound_to_an_immutable_artifact_in_the_same_package(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve(); self.fixture(root)
            raw = runtime.evidence_manifest(self.assets, self.lock); manifest = json.loads(raw)
            self.assertEqual(runtime.REPOSITORY + '@' + runtime.sha(raw), self.result['evidence_reference'])
            self.assertEqual(runtime.ASSETS | {'candidate.json'},
                             {p['annotations']['org.opencontainers.image.title'] for p in manifest['layers']})
            digest = runtime.stage_evidence(self.assets, root / 'materials', self.lock)
            self.assertEqual(runtime.sha(raw), digest)
            self.assertEqual(self.lock['index_digest'], manifest['annotations']['org.openparrot.runtime-base.index'])

    def test_changed_candidate_evidence_or_scan_fails_before_any_registry_operation(self):
        for mode in ('candidate', 'finding', 'empty', 'wrong-config', 'stale', 'epoch', 'revision', 'probe', 'missing'):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as directory:
                self.fixture(Path(directory).resolve()); registry = self.registry()
                if mode == 'candidate':
                    p = self.assets / 'candidate.json'; d = json.loads(p.read_bytes()); d['repository'] += '-other'; p.write_text(json.dumps(d))
                elif mode == 'probe': (self.assets / 'runtime-base-amd64.probe.json').write_text('{}')
                elif mode == 'missing': (self.assets / 'runtime-base-corresponding-sources.tar.gz').unlink()
                else:
                    p = self.assets / 'runtime-base-amd64.trivy.json'; d = json.loads(p.read_bytes())
                    if mode == 'finding': d['Results'][0]['Vulnerabilities'] = [{'Severity': 'HIGH'}]
                    if mode == 'empty': d['Results'] = []
                    if mode == 'wrong-config': d['Metadata']['ImageID'] = 'sha256:' + 'a' * 64
                    if mode == 'stale': d['CreatedAt'] = (datetime.now(timezone.utc)-timedelta(days=2)).isoformat()
                    if mode == 'epoch': d['Results'][0]['Packages'][0]['Epoch'] = 1
                    if mode == 'revision': d['Results'][0]['Packages'][0]['Release'] = '2'
                    p.write_text(json.dumps(d))
                with self.assertRaises((ValueError, FileNotFoundError)): self.deliver(registry)
                self.assertEqual(0, registry.writes)

    def test_resealed_bad_scan_and_stale_database_are_still_rejected(self):
        for mode in ('finding', 'database'):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as directory:
                self.fixture(Path(directory).resolve()); (self.assets / 'candidate.json').unlink()
                if mode == 'finding':
                    p = self.assets / 'runtime-base-amd64.trivy.json'; d = json.loads(p.read_bytes())
                    d['Results'][0]['Vulnerabilities'] = [{'Severity': 'CRITICAL'}]; p.write_text(json.dumps(d))
                else:
                    (self.assets / 'trivy-db-metadata.json').write_text(json.dumps({'UpdatedAt': '2020-01-01T00:00:00Z'}))
                with self.assertRaises(ValueError): runtime.seal(self.layout, self.assets, 'a' * 40, self.lock)

    def test_registry_config_rejects_ambient_credentials_foreign_hosts_and_weak_permissions(self):
        with tempfile.TemporaryDirectory() as directory:
            p = Path(directory).resolve() / 'auth.json'
            good = {'version': 1, 'incDockerCred': False, 'incDockerCert': False,
                    'hosts': {'ghcr.io': {'reg': 'ghcr.io', 'user': 'fixture', 'pass': 'fixture-only'}}}
            for change in ({'incDockerCred': True}, {'hosts': {'other.test': {}}}, {'hosts': {'ghcr.io': {'credHelper': 'outside'}}}):
                p.write_text(json.dumps({**good, **change})); p.chmod(0o600)
                with self.assertRaises(ValueError): runtime.Registry(p)
            p.write_text(json.dumps(good)); p.chmod(0o644)
            with self.assertRaises(ValueError): runtime.Registry(p)
            p.chmod(0o600)
            denied = lambda *a, **k: subprocess.CompletedProcess(a, 1, b'', b'HTTP 403 denied fixture-only')
            registry = runtime.Registry(p, denied)
            with self.assertRaises(RuntimeError) as caught: registry.read('manifest', 'sha256:'+'a'*64)
            self.assertNotIn('fixture-only', str(caught.exception))

    def test_product_pin_plan_is_explicit_and_does_not_change_defaults(self):
        before = (runtime.ROOT / 'docker/Dockerfile.service').read_bytes()
        result = runtime.product_pin_plan(runtime.load_lock())
        self.assertTrue(result['applied']); self.assertTrue(result['runtime_anonymous_pull_required'])
        self.assertEqual([], result['edits'])
        self.assertEqual(before, (runtime.ROOT / 'docker/Dockerfile.service').read_bytes())

    def test_original_pin_state_is_reported_without_mutation_and_mixed_or_drifted_states_fail(self):
        lock = runtime.load_lock()
        new_runtime = runtime.REPOSITORY + '@' + lock['index_digest']
        old_runtime = 'mcr.microsoft.com/dotnet/aspnet:10.0@sha256:a4556ed033fa96f984bb7a8d348851cb2d36b1281dd2420070045f664fbb5f94'
        new_sdk = 'mcr.microsoft.com/dotnet/sdk@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e'
        old_sdk = 'chainguard/dotnet-sdk:10.0.303-r2@sha256:3fb4da26165219fa601d4844f02ec061cdb1a143649a382dae48370125ee48e8'
        names = ['docker/Dockerfile.service', 'docker/image-specs.sh',
            *['services/OpenParrot.' + service + '/Dockerfile' for service in ('Connect', 'Route', 'Session')],
            'docker/tests/build-and-transfer-production-images.test.sh']
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            original = {}
            for name in names:
                path = root / name; path.parent.mkdir(parents=True, exist_ok=True)
                original[name] = (runtime.ROOT / name).read_text().replace(new_runtime, old_runtime).replace(new_sdk, old_sdk)
                path.write_text(original[name])
            result = runtime.product_pin_plan(lock, root)
            self.assertFalse(result['applied']); self.assertEqual(10, len(result['edits']))
            self.assertEqual(original, {name: (root / name).read_text() for name in names})
            path = root / 'docker/image-specs.sh'
            for changed in (original['docker/image-specs.sh'].replace(old_runtime, new_runtime, 1),
                            original['docker/image-specs.sh'].replace(old_runtime, new_runtime),
                            original['docker/image-specs.sh'].replace(old_runtime, 'unreviewed:latest')):
                path.write_text(changed)
                with self.assertRaises(ValueError): runtime.product_pin_plan(lock, root)
            path.write_text(original['docker/image-specs.sh'])
            path = root / 'docker/Dockerfile.service'
            path.write_text(original['docker/Dockerfile.service'].replace(old_sdk, new_sdk))
            with self.assertRaises(ValueError): runtime.product_pin_plan(lock, root)

    def test_sdk_only_refresh_reports_all_edits_and_rejects_mixed_pins(self):
        lock = runtime.load_lock()
        previous = 'mcr.microsoft.com/dotnet/sdk@sha256:bef136a371963aaa46ec97882845ef6f54dec15728bb4b128b1c2a400ffbc9b4'
        current = 'mcr.microsoft.com/dotnet/sdk@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e'
        dockerfiles = ['docker/Dockerfile.service',
            *[f'services/OpenParrot.{service}/Dockerfile' for service in ('Connect', 'Route', 'Session')]]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            for name in (*dockerfiles, 'docker/image-specs.sh', 'docker/tests/build-and-transfer-production-images.test.sh'):
                path = root / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text((runtime.ROOT / name).read_text().replace(current, previous))
            result = runtime.product_pin_plan(lock, root)
            self.assertFalse(result['applied'])
            self.assertEqual(
                [{'path': name, 'old': previous, 'new': current, 'occurrences': 1} for name in dockerfiles],
                result['edits'])
            path = root / dockerfiles[0]
            path.write_text(path.read_text().replace(previous, current))
            with self.assertRaises(ValueError):
                runtime.product_pin_plan(lock, root)

    def test_runtime_refresh_reports_exact_edits_and_rejects_every_partial_transition(self):
        lock = runtime.load_lock()
        lock['index_digest'] = 'sha256:' + 'f' * 64
        previous = runtime.REPOSITORY + '@sha256:8e227bc5da6d5e220b6fdc48bb32a795cab6e958ee0d521f47189b58852dbae0'
        target = runtime.REPOSITORY + '@' + lock['index_digest']
        names = ['docker/Dockerfile.service', 'docker/image-specs.sh',
            *['services/OpenParrot.' + service + '/Dockerfile' for service in ('Connect', 'Route', 'Session')],
            'docker/tests/build-and-transfer-production-images.test.sh']
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            original = {}
            for name in names:
                path = root / name; path.parent.mkdir(parents=True, exist_ok=True)
                original[name] = (runtime.ROOT / name).read_text().replace(
                    runtime.REPOSITORY + '@' + runtime.load_lock()['index_digest'], previous)
                path.write_text(original[name])
            result = runtime.product_pin_plan(lock, root)
            self.assertFalse(result['applied'])
            self.assertEqual(6, len(result['edits']))
            self.assertEqual(14, sum(edit['occurrences'] for edit in result['edits']))
            self.assertTrue(all(edit['old'] == previous and edit['new'] == target for edit in result['edits']))
            self.assertEqual(original, {name: (root / name).read_text() for name in names})
            for name in names:
                for count in (1, original[name].count(previous)):
                    with self.subTest(path=name, count=count):
                        (root / name).write_text(original[name].replace(previous, target, count))
                        with self.assertRaises(ValueError): runtime.product_pin_plan(lock, root)
                        (root / name).write_text(original[name])
            for name in names:
                (root / name).write_text(original[name].replace(previous, target))
            applied = runtime.product_pin_plan(lock, root)
            self.assertTrue(applied['applied'])
            self.assertEqual([], applied['edits'])
            path = root / 'docker/image-specs.sh'
            path.write_text(path.read_text().replace(target, runtime.REPOSITORY + '@sha256:' + 'e' * 64))
            with self.assertRaises(ValueError): runtime.product_pin_plan(lock, root)
