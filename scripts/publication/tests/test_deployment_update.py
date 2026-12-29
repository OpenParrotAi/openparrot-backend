import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import stat
import subprocess
import tarfile
import tempfile
import unittest
from unittest import mock


SCRIPT = Path(__file__).parents[3] / "deployments/common/scripts/deployment_update.py"
spec = importlib.util.spec_from_file_location("deployment_update", SCRIPT)
update = importlib.util.module_from_spec(spec)
spec.loader.exec_module(update)


def metadata(content, mode=0o644):
    return {"sha256": hashlib.sha256(content).hexdigest(), "mode": mode}


class DeploymentUpdateTests(unittest.TestCase):
    def test_dotenv_rejects_duplicates_and_rewrites_without_exposing_other_values(self):
        with self.assertRaises(update.UpdateError):
            update.parse_dotenv(b"A=one\nA=two\n", "test")
        source = b"# keep\nA=secret\nB=local\n"
        result = update.rewrite_dotenv(source, {"B": "release", "C": "new"})
        self.assertEqual(result, b"# keep\nA=secret\nB=release\nC=new\n")

    def test_environment_plan_updates_release_values_and_preserves_custom_values(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)/"installed"
            stage = Path(directory)/"release"
            for base in (root, stage):
                (base/"home/defaults").mkdir(parents=True)
            (root/"home/.env").write_text("IMAGE=old-image\nCUSTOM=mine\nUNCHANGED=old\n")
            (root/"home/.env").chmod(0o600)
            (root/"home/defaults/openparrot.env").write_text("IMAGE=old-image\nCUSTOM=old-default\nUNCHANGED=old\n")
            (stage/"home/defaults/openparrot.env").write_text("IMAGE=new-image\nCUSTOM=new-default\nUNCHANGED=new\nADDED=value\n")
            schema = {
                "IMAGE": {"type": "string", "required": True, "secret": False, "updatePolicy": "release"},
                "CUSTOM": {"type": "string", "required": False, "secret": False, "updatePolicy": "preserve"},
                "UNCHANGED": {"type": "string", "required": False, "secret": False, "updatePolicy": "preserve"},
                "ADDED": {"type": "string", "required": False, "secret": False, "updatePolicy": "preserve"},
            }
            receipt = {"managedFiles": {"home/defaults/openparrot.env": metadata(
                (root/"home/defaults/openparrot.env").read_bytes())}}
            plan = update.build_environment_plan(root, stage, "home", schema, receipt=receipt)
            self.assertEqual(plan["values"], {
                "IMAGE": "new-image", "CUSTOM": "mine", "UNCHANGED": "new", "ADDED": "value"})
            self.assertEqual(update.parse_dotenv(plan["resultBytes"], "result"), plan["values"])
            supplied = update.build_environment_plan(
                root, stage, "home", schema, {"IMAGE": "untrusted", "CUSTOM": "entered"})
            self.assertEqual(supplied["values"]["IMAGE"], "new-image")
            self.assertEqual(supplied["values"]["CUSTOM"], "entered")
            legacy = update.build_environment_plan(
                root, stage, "home", schema, receipt=None)
            self.assertEqual(legacy["values"]["UNCHANGED"], "old")
            (root/"home/defaults/openparrot.env").write_text("UNCHANGED=old\n")
            unverified = update.build_environment_plan(root, stage, "home", schema, receipt=receipt)
            self.assertEqual(unverified["values"]["UNCHANGED"], "old")
            self.assertFalse(unverified["trustedDefaults"])

    def test_mislabeled_secrets_survive_release_defaults_and_credentials_in_urls_are_hidden(self):
        with tempfile.TemporaryDirectory() as directory:
            root, stage = Path(directory)/"root", Path(directory)/"stage"
            (root/"home").mkdir(parents=True)
            (stage/"home/defaults").mkdir(parents=True)
            env = root/"home/.env"
            env.write_text("SERVICE_PASSWORD=test-password\nENDPOINT=https://user:pass@operator.test\n")
            env.chmod(0o600)
            (stage/"home/defaults/openparrot.env").write_text("SERVICE_PASSWORD=template\nENDPOINT=\n")
            schema = {"SERVICE_PASSWORD": {"secret": False, "updatePolicy": "release"}, "ENDPOINT": {}}
            plan = update.build_environment_plan(root, stage, "home", schema)
            self.assertEqual(env.read_bytes(), plan["resultBytes"])
            self.assertTrue(all(entry["secret"] for entry in plan["comparison"]))

    def test_website_is_outside_the_update_plan_even_with_a_legacy_release_schema(self):
        website = "OPENPARROT_WEBSITE_IMAGE"
        backend = "OPENPARROT_CONNECT_IMAGE"
        schema = {key: {"required": True, "updatePolicy": "release"} for key in (website, backend)}
        target = "registry/connect@sha256:" + "a"*64
        for value in ("openparrot.ai/openparrot-website:latest", "site@sha256:" + "b"*64, "", None):
            with self.subTest(value=value), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)/"root"
                stage = Path(directory)/"stage"
                scenario = "cloud-namecheap"
                for base in (root, stage):
                    (base/scenario/"defaults").mkdir(parents=True)
                local = f"{website}={value}\n" if value is not None else ""
                installed = root/scenario/".env"
                installed.write_text(local + f"{backend}=old\n")
                installed.chmod(0o600)
                (root/scenario/"defaults/openparrot.env").write_text(local)
                (stage/scenario/"defaults/openparrot.env").write_text(
                    f"{website}=site@sha256:__CONFIGURE_IMAGE_DIGEST__\n{backend}={target}\n")
                plan = update.build_environment_plan(root, stage, scenario, schema)
                self.assertEqual([], plan["errors"])
                self.assertEqual([backend], [item["key"] for item in plan["comparison"]])
                self.assertEqual((local + f"{backend}={target}\n").encode(), plan["resultBytes"])
        self.assertEqual([(backend, "must use an immutable image digest")],
                         update.validate_values({website: "site:latest", backend: "connect:latest"}, schema))

    def test_update_pull_excludes_website_and_never_falls_back_to_an_unscoped_pull(self):
        cli = (SCRIPT.parents[2]/"openparrot").read_text()
        functions = cli.split('\ncase "$action" in', 1)[0]
        script = functions + '''
compose() {
    case "$1" in
        config) printf '%s\\n' "$SERVICES" ;;
        pull) printf '%s\\n' "$*" ;;
        *) exit 99 ;;
    esac
}
validate_release_image_digests
pull_images
'''
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root/"cloud-namecheap").mkdir()
            def invoke(services, guided="1", website="site@sha256:invalid", backend="connect@sha256:" + "a"*64):
                (root/"cloud-namecheap/.env").write_text(
                    f"OPENPARROT_WEBSITE_IMAGE={website}\nOPENPARROT_CONNECT_IMAGE={backend}\n")
                return subprocess.run(
                    ["/bin/sh", "-c", script, str(root/"openparrot"), "cloud-namecheap", "pull"],
                    env=dict(os.environ, OPENPARROT_GUIDED_UPDATE=guided, SERVICES=services),
                    capture_output=True, text=True)
            services = "traefik\nopenparrotai-website\nopenparrotai-connect\nopenparrotai-postgres"
            result = invoke(services)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual("pull traefik openparrotai-connect openparrotai-postgres\n", result.stdout)
            for invalid in ("", "openparrotai-website", "--include-deps"):
                result = invoke(invalid)
                self.assertNotEqual(0, result.returncode)
                self.assertEqual("", result.stdout)
            self.assertNotEqual(0, invoke(services, backend="connect:latest").returncode)
            self.assertNotEqual(0, invoke(services, guided="").returncode)
            self.assertEqual("pull\n", invoke(services, guided="", website="site:latest").stdout)

    def test_environment_validation_handles_conditional_required_secret(self):
        schema = {
            "ENABLED": {"type": "boolean", "required": True},
            "SECRET": {"type": "string", "required": False,
                       "requiredWhen": {"ENABLED": "true"}, "minimumLength": 4},
        }
        self.assertEqual(update.validate_values({"ENABLED": "false", "SECRET": ""}, schema), [])
        errors = update.validate_values({"ENABLED": "true", "SECRET": ""}, schema)
        self.assertEqual(errors[0][0], "SECRET")
        self.assertTrue(update.validate_values({"ENABLED": "yes", "SECRET": "abcd"}, schema))

    def test_target_compose_uses_only_the_planned_environment(self):
        with tempfile.TemporaryDirectory() as directory, \
             mock.patch.dict(os.environ, {"OPENPARROT_INJECTED": "bad", "COMPOSE_FILE": "bad"}), \
             mock.patch.object(update.subprocess, "run",
                               return_value=mock.Mock(returncode=0)) as command:
            stage = Path(directory); (stage/"home").mkdir()
            (stage/"common/compose").mkdir(parents=True)
            error = update.validate_target_compose(stage, "home", b"VALUE=planned\n")
        self.assertIsNone(error)
        passed_environment = command.call_args.kwargs["env"]
        self.assertNotIn("OPENPARROT_INJECTED", passed_environment)
        self.assertNotIn("COMPOSE_FILE", passed_environment)
        self.assertEqual(passed_environment["COMPOSE_DISABLE_ENV_FILE"], "true")

    def test_backup_environment_is_data_and_cannot_override_update_scope(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory); (root/"home").mkdir()
            marker = root/"executed"
            backup_env = root/"home/openparrot-backup.env"
            backup_env.write_text(f"RESTIC_REPOSITORY=/backup\nRESTIC_PASSWORD=$(touch {marker})\n"
                                  "OPENPARROT_BACKUP_SET_ID=attacker\n")
            backup_env.chmod(0o600)
            environment = update.recovery_environment(
                root, "home", "20260924T120000Z-123456abcdef")
            self.assertFalse(marker.exists())
            self.assertEqual(environment["RESTIC_PASSWORD"], f"$(touch {marker})")
            self.assertEqual(environment["OPENPARROT_BACKUP_SET_ID"],
                             "20260924T120000Z-123456abcdef")

    def test_safe_extract_rejects_traversal_links_and_duplicate_paths(self):
        cases = ("../escape", "openparrot/link", "openparrot/repeated")
        for case in cases:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as directory:
                archive = Path(directory)/"bundle.tar.gz"
                with tarfile.open(archive, "w:gz") as package:
                    if case == "openparrot/link":
                        item = tarfile.TarInfo(case); item.type = tarfile.SYMTYPE; item.linkname = "/etc/passwd"
                        package.addfile(item)
                    else:
                        data = b"x"
                        item = tarfile.TarInfo(case); item.size = len(data)
                        package.addfile(item, io.BytesIO(data))
                        if case.endswith("repeated"):
                            package.addfile(item, io.BytesIO(data))
                with self.assertRaises(update.UpdateError):
                    update.safe_extract(archive, Path(directory)/"out", archive.stat().st_size)
                self.assertFalse((Path(directory)/"escape").exists())

    def test_release_tree_requires_exact_inventory_and_checksums(self):
        with tempfile.TemporaryDirectory() as directory:
            stage = Path(directory)
            (stage/"common").mkdir()
            schema = {"schemaVersion": 1, "scenarios": {"home": {"variables": {}}}}
            schema_bytes = (json.dumps(schema)+"\n").encode()
            (stage/"common/environment-schema.json").write_bytes(schema_bytes)
            manifest = {
                "schemaVersion": 1, "releaseVersion": "0.9.0", "sourceRevision": "a"*40,
                "scenarios": ["home"],
                "compatibility": {"postgresMajor": 18, "databaseMigration": "none",
                                  "inPlaceFromVersions": ["0.9.0", "2.1.0"],
                                  "legacyAdoption": {"allowed": True, "postgresMajor": 18},
                                  "legacySourceRevisions": ["c"*40],
                                  "freshInstallBeforeVersion": "0.9.0"},
                "managedFiles": {"common/environment-schema.json": metadata(schema_bytes)},
            }
            (stage/"deployment-release.json").write_text(json.dumps(manifest))
            catalog = {"schemaVersion": 1, "releaseVersion": "0.9.0", "sourceRevision": "a"*40,
                       "compatibility": manifest["compatibility"]}
            loaded, variables = update.validate_release_tree(stage, catalog, "home")
            self.assertEqual(loaded["releaseVersion"], "0.9.0")
            self.assertEqual(variables, {})
            (stage/"common/environment-schema.json").write_text("tampered")
            with self.assertRaises(update.UpdateError):
                update.validate_release_tree(stage, catalog, "home")

    def test_compatibility_allows_internal_2_1_on_postgres_18_but_blocks_older_sources(self):
        catalog = {"releaseVersion": "0.9.0", "compatibility": {
            "postgresMajor": 18, "databaseMigration": "none",
            "inPlaceFromVersions": ["0.9.0", "2.1.0"],
            "legacyAdoption": {"allowed": True, "postgresMajor": 18},
            "legacySourceRevisions": ["c"*40],
            "freshInstallBeforeVersion": "0.9.0"}}
        old_database = update.compatibility_plan(catalog, None, 17)
        self.assertTrue(any("Neuinstallation" in error for error in old_database["errors"]))
        unknown_release = update.compatibility_plan(catalog, {"releaseVersion": "2.0.0"}, 18)
        self.assertTrue(any("Neuinstallation" in error for error in unknown_release["errors"]))
        self.assertFalse(update.compatibility_plan(catalog, {"releaseVersion": "2.1.0"}, 18)["errors"])
        self.assertFalse(update.compatibility_plan(catalog, {"releaseVersion": "0.9.0"}, 18)["errors"])
        self.assertTrue(update.compatibility_plan(catalog, {"releaseVersion": "2.1.0"}, 17)["errors"])
        self.assertFalse(update.compatibility_plan(catalog, None, 18, "c"*40)["errors"])
        migration = json.loads(json.dumps(catalog))
        migration["compatibility"]["databaseMigration"] = "fresh-install"
        self.assertTrue(any("Datenmigration" in error for error in
                            update.compatibility_plan(migration, {"releaseVersion": "2.1.0"}, 18)["errors"]))

    def test_checked_in_policy_allows_internal_data_preserving_transition(self):
        root = Path(__file__).parents[3]
        release = json.loads((root/"release.json").read_text())
        policy = json.loads((root/"deployments/release-compatibility.json").read_text())
        catalog = {"releaseVersion": release["version"], "compatibility": policy}
        self.assertEqual(policy["databaseMigration"], "none")
        self.assertFalse(update.compatibility_plan(catalog, {"releaseVersion": "2.1.0"}, 18)["errors"])
        self.assertTrue(update.compatibility_plan(catalog, {"releaseVersion": "2.1.0"}, 17)["errors"])
        self.assertTrue(update.compatibility_plan(catalog, {"releaseVersion": "2.0.0"}, 18)["errors"])

    def test_managed_plan_detects_local_modification(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)/"root"; stage = Path(directory)/"stage"
            root.mkdir(); stage.mkdir()
            old = b"old"; new = b"new"
            (root/"file").write_bytes(b"locally changed")
            (stage/"file").write_bytes(new)
            receipt = {"managedFiles": {"file": metadata(old)}}
            manifest = {"managedFiles": {"file": metadata(new)}}
            plan = update.managed_plan(root, stage, manifest, receipt)
            self.assertEqual(plan["localChanges"], ["file"])
            self.assertEqual(plan["changed"], ["file"])

    def test_three_way_policy_preserves_custom_values_and_retires_only_old_defaults(self):
        old = {"Group": {"Default": 1, "Local": 2, "Retired": 3, "List": [1], "Bool": 1},
               "Removed": {"Drop": 5, "Custom": 9}}
        current = {"Group": {"Default": 1, "Local": 8, "Retired": 3, "List": [4], "Bool": True},
                   "Removed": {"Drop": 5, "Custom": 10}, "Extra": "keep"}
        target = {"Group": {"Default": 4, "Local": 7, "List": [5], "New": {"Key": 3}}}
        merged, changes, preserved = update.merge_policy(old, current, target)
        self.assertEqual(merged, {"Group": {"Default": 4, "Local": 8, "List": [4], "Bool": True,
                                              "New": {"Key": 3}},
                                  "Removed": {"Custom": 10}, "Extra": "keep"})
        self.assertEqual(set(preserved), {"Group.Local", "Group.List", "Group.Bool", "Removed.Custom", "Extra"})
        self.assertEqual(dict(changes), {"Group.Default": "neuer Standard", "Group.New.Key": "neu",
                                         "Group.Retired": "entfernt", "Removed.Drop": "entfernt"})
        adopted, _, _ = update.merge_policy({}, current, target)
        self.assertEqual(adopted["Group"]["Default"], 1)
        self.assertEqual(adopted["Group"]["Retired"], 3)
        self.assertEqual(adopted["Group"]["New"], {"Key": 3})

    def test_policy_rejects_ambiguous_documents_and_incompatible_local_types(self):
        for text in ('[]', '{"OpenParrot":null}', '{"OpenParrot":{"A":1,"a":2}}',
                     '{"OpenParrot":{"A:B":1}}', '{"OpenParrot":{"A":NaN}}'):
            with self.subTest(text=text), self.assertRaises(update.UpdateError):
                update.read_policy(text.encode(), "test")
        with self.assertRaisesRegex(update.UpdateError, "type conflicts"):
            update.merge_policy({"A": 1}, {"A": "custom"}, {"A": {"B": 2}})

    def test_runtime_files_are_never_managed_even_by_an_old_receipt(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name in (".env", "openparrot-policy.json", "openparrot-backup.env", "jwt/active-kid",
                         "data/attachments/entry", "certs/internal-ca.crt", "other.key", ".deployment-updates/log"):
                with self.subTest(name=name):
                    receipt = {"schemaVersion": 1, "releaseVersion": "0.9.6",
                               "managedFiles": {"home/" + name: metadata(b"old")}}
                    (root/"deployment-release.json").write_text(json.dumps(receipt))
                    with self.assertRaises(update.UpdateError):
                        update.load_receipt(root)
                    with self.assertRaises(update.UpdateError):
                        update.managed_plan(root, root, receipt, None)

    def test_registration_matches_only_the_current_installation_units_and_release_helper(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)/"operator directory"
            target = root/update.HOST_HELPER
            target.parent.mkdir(parents=True)
            target.write_bytes(b"new")
            unit = root/"openparrot-stack.service"
            unit.write_bytes(b"unit")
            config, installed = root/"host.json", root/"installed"
            installed.write_bytes(b"new")
            with mock.patch.multiple(update, HOST_CONFIG=config, HOST_PROGRAM=installed, UNITS=root):
                self.assertEqual(("nicht registriert", None), update.host_update(root, "home", root))
                registration = {"root": str(root), "scenario": "home", "operator": "operator"}
                config.write_text(json.dumps(registration))
                self.assertIsNone(update.host_update(root, "local-images", root)[1])
                command = update.host_update(root, "home", root)[1]
                self.assertIn(f"--root '{root}' --operator operator --scenario home", command)
                registration["unitSha256"] = {unit.name: update.sha256(unit)}
                config.write_text(json.dumps(registration))
                self.assertEqual(("aktuell", None), update.host_update(root, "home", root))
                unit.write_bytes(b"changed")
                self.assertEqual(command, update.host_update(root, "home", root)[1])
                unit.write_bytes(b"unit")
                installed.write_bytes(b"old")
                self.assertEqual(command, update.host_update(root, "home", root)[1])

    def test_mesh_status_reports_expired_leaf_and_scopes_timer_to_installation(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            certs = root/"home/certs"
            certs.mkdir(parents=True)
            for name in "internal-ca connect route session settings identity monitor egress workspace traefik-client".split():
                (certs/(name+".crt")).touch()
            def enddate(args, **kwargs):
                self.assertTrue(args[3].endswith(".crt"))
                year = "2001" if args[3].endswith("connect.crt") else "2099"
                return f"notAfter=Jan  1 00:00:00 {year} GMT"
            with mock.patch.object(update.subprocess, "check_output", side_effect=enddate):
                self.assertEqual("abgelaufen (connect)", update.certificate_status(root, "home"))
            with mock.patch.object(update, "UNITS", root), mock.patch.object(update.subprocess, "run") as run:
                self.assertEqual("nicht eingerichtet", update.renewal_status(root, "home"))
                (root/"openparrot-pki-home.timer").touch()
                service = root/"openparrot-pki-home.service"
                service.write_text(f'ExecStart="{root}/openparrot" home pki-renew --scheduled')
                self.assertEqual("Zuordnung prüfen", update.renewal_status(root/"other", "home"))
                run.assert_not_called()
                run.return_value.stdout = "active\n"
                self.assertEqual("aktiv", update.renewal_status(root, "home"))

    def test_new_release_path_colliding_with_local_file_blocks_before_backup(self):
        with tempfile.TemporaryDirectory() as directory:
            root, stage, manifest, plan, catalog, _ = self.transaction_fixture(directory)
            files = update.managed_plan(root, stage, manifest, {"managedFiles": {}})
            self.assertEqual(["openparrot"], files["localChanges"])
            with mock.patch.object(update, "run") as run, self.assertRaises(update.UpdateError):
                update.execute_update(root, stage, "home", catalog, manifest, plan, files)
            run.assert_not_called()
            self.assertFalse((root/"home/.deployment-updates").exists())

    def transaction_fixture(self, directory):
        root = Path(directory)/"root"; stage = Path(directory)/"stage"
        (root/"home").mkdir(parents=True); stage.mkdir()
        (root/"openparrot").write_text("old executable")
        (root/"openparrot").chmod(0o755)
        (root/"home/.env").write_text("VALUE=old\n")
        (root/"home/.env").chmod(0o600)
        (root/"home/openparrot-backup.env").write_text(
            "RESTIC_REPOSITORY=/backup\nRESTIC_PASSWORD=secret\n")
        (root/"home/openparrot-backup.env").chmod(0o600)
        (stage/"openparrot").write_text("new executable")
        (stage/"openparrot").chmod(0o755)
        manifest = {"schemaVersion": 1, "releaseVersion": "2.1.0", "sourceRevision": "b"*40,
                    "managedFiles": {"openparrot": metadata(b"new executable", 0o755)}}
        (stage/"deployment-release.json").write_text(json.dumps(manifest))
        env_plan = {"currentPath": root/"home/.env", "currentBytes": b"VALUE=old\n",
                    "currentHash": hashlib.sha256(b"VALUE=old\n").hexdigest(),
                    "currentMode": 0o600, "currentUid": os.geteuid(),
                    "currentGid": os.getegid(),
                    "resultBytes": b"VALUE=new\n", "values": {}}
        catalog = {"releaseVersion": "2.1.0", "sourceRevision": "b"*40}
        files = {"changed": ["openparrot"], "remove": [], "localChanges": [],
                 "observed": {"openparrot": metadata(b"old executable", 0o755)}}
        return root, stage, manifest, env_plan, catalog, files

    def test_policy_is_rechecked_after_backup_and_restored_on_validation_failure(self):
        for concurrent in (True, False):
            with self.subTest(concurrent=concurrent), tempfile.TemporaryDirectory() as directory:
                root, stage, manifest, plan, catalog, files = self.transaction_fixture(directory)
                active = root/"home/openparrot-policy.json"
                original = b'{"OpenParrot":{"Local":true}}'
                active.write_bytes(original)
                active.chmod(0o644)
                default = stage/update.POLICY_DEFAULT
                default.parent.mkdir(parents=True)
                default.write_text('{"OpenParrot":{"New":1}}')
                update.plan_policy(root, stage, "home", None, files)
                self.assertFalse(files["policy"]["trustedDefaults"])
                def command(args, label, **kwargs):
                    if concurrent and label == "verified backup":
                        active.write_bytes(original + b" ")
                    if label == "new configuration validation":
                        self.assertFalse(concurrent)
                        self.assertEqual(1, json.loads(active.read_bytes())["OpenParrot"]["New"])
                        raise update.UpdateError("invalid")
                with mock.patch.object(update, "run", side_effect=command), self.assertRaises(update.UpdateError):
                    update.execute_update(root, stage, "home", catalog, manifest, plan, files)
                self.assertEqual(original + (b" " if concurrent else b""), active.read_bytes())
                self.assertEqual(0o644, stat.S_IMODE(active.stat().st_mode))
                self.assertEqual("old executable", (root/"openparrot").read_text())
                self.assertEqual(plan["currentBytes"], (root/"home/.env").read_bytes())

    def test_transaction_installs_release_after_verified_backup(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture = self.transaction_fixture(directory)
            with mock.patch.object(update, "run") as command:
                update.execute_update(fixture[0], fixture[1], "home", fixture[4],
                                      fixture[2], fixture[3], fixture[5])
            self.assertEqual((fixture[0]/"openparrot").read_text(), "new executable")
            self.assertEqual((fixture[0]/"home/.env").read_text(), "VALUE=new\n")
            self.assertTrue((fixture[0]/"deployment-release.json").is_file())
            self.assertEqual(command.call_args_list[0].args[1], "verified backup")
            journals = list((fixture[0]/"home/.deployment-updates").glob("*/journal.json"))
            self.assertEqual(json.loads(journals[0].read_text())["status"], "verified")

    def test_cloud_transaction_uses_update_scope_and_starts_without_implicit_pulls(self):
        with tempfile.TemporaryDirectory() as directory:
            root, stage, manifest, plan, catalog, files = self.transaction_fixture(directory)
            (root/"home").rename(root/"cloud-namecheap")
            plan["currentPath"] = root/"cloud-namecheap/.env"
            with mock.patch.object(update, "run") as command:
                update.execute_update(root, stage, "cloud-namecheap", catalog, manifest, plan, files)
            actions = command.call_args_list[1:]
            self.assertEqual(["validate", "pull", "up"], [call.args[0][2] for call in actions])
            for call in actions:
                self.assertEqual("1", call.kwargs["environment"]["OPENPARROT_GUIDED_UPDATE"])
            self.assertEqual(["--pull", "never"], actions[-1].args[0][-2:])

    def test_validation_failure_restores_previous_files_and_environment(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture = self.transaction_fixture(directory)
            calls = [None, update.UpdateError("validation failed"), None]
            with mock.patch.object(update, "run", side_effect=calls):
                with self.assertRaises(update.UpdateError):
                    update.execute_update(fixture[0], fixture[1], "home", fixture[4],
                                          fixture[2], fixture[3], fixture[5])
            self.assertEqual((fixture[0]/"openparrot").read_text(), "old executable")
            self.assertEqual((fixture[0]/"home/.env").read_text(), "VALUE=old\n")
            self.assertFalse((fixture[0]/"deployment-release.json").exists())
            journals = list((fixture[0]/"home/.deployment-updates").glob("*/journal.json"))
            self.assertEqual(json.loads(journals[0].read_text())["status"], "recovered")

    def test_service_activation_failure_stops_candidate_without_starting_old_route(self):
        for stop_error in (None, update.UpdateError("stop failed")):
            with self.subTest(stop_error=stop_error), tempfile.TemporaryDirectory() as directory:
                fixture = self.transaction_fixture(directory)
                calls = [None, None, None, update.UpdateError("activation failed"), stop_error]
                with mock.patch.object(update, "run", side_effect=calls) as command:
                    with self.assertRaisesRegex(update.UpdateError, "matching complete recovery set"):
                        update.execute_update(fixture[0], fixture[1], "home", fixture[4],
                                              fixture[2], fixture[3], fixture[5])
                self.assertEqual((fixture[0]/"openparrot").read_text(), "new executable")
                self.assertEqual((fixture[0]/"home/.env").read_text(), "VALUE=new\n")
                self.assertEqual(command.call_count, 5)
                self.assertEqual(command.call_args.args[0][-1], "down")
                journals = list((fixture[0]/"home/.deployment-updates").glob("*/journal.json"))
                journal = json.loads(journals[0].read_text())
                self.assertEqual(journal["status"], "recovery-required")
                self.assertTrue(journal["recoverySet"])
                self.assertEqual("stopError" in journal, stop_error is not None)

    def test_interrupted_or_unresolved_transaction_blocks_next_backup(self):
        with tempfile.TemporaryDirectory() as directory:
            root, stage, manifest, plan, catalog, files = self.transaction_fixture(directory)
            state = root/"home/.deployment-updates"
            state.mkdir(mode=0o700)
            transaction = state/"20261018T120000Z-000000000001"
            transaction.mkdir(mode=0o700)
            journal = transaction/"journal.json"
            for status in ("backed-up", "activating", "starting-services", "recovering", "recovery-required"):
                journal.write_text(json.dumps({"status": status}))
                with mock.patch.object(update, "run") as run, self.assertRaisesRegex(update.UpdateError, "BLOCKIERT"):
                    update.execute_update(root, stage, "home", catalog, manifest, plan, files)
                run.assert_not_called()
            for status in ("failed", "recovered", "verified"):
                journal.write_text(json.dumps({"status": status}))
                update.check_previous_updates(root, "home")

    def test_backup_failure_changes_nothing_and_does_not_start_stopped_services(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture = self.transaction_fixture(directory)
            with mock.patch.object(update, "run", side_effect=update.UpdateError("backup failed")) as command:
                with self.assertRaises(update.UpdateError):
                    update.execute_update(fixture[0], fixture[1], "home", fixture[4],
                                          fixture[2], fixture[3], fixture[5])
            self.assertEqual(command.call_count, 1)
            self.assertEqual((fixture[0]/"openparrot").read_text(), "old executable")
            self.assertEqual((fixture[0]/"home/.env").read_text(), "VALUE=old\n")
            self.assertFalse((fixture[0]/"deployment-release.json").exists())
            journals = list((fixture[0]/"home/.deployment-updates").glob("*/journal.json"))
            self.assertEqual(json.loads(journals[0].read_text())["status"], "failed")

    def test_managed_file_change_after_preview_aborts_before_backup(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture = self.transaction_fixture(directory)
            (fixture[0]/"openparrot").write_text("concurrent edit")
            (fixture[0]/"openparrot").chmod(0o755)
            with mock.patch.object(update, "run") as command:
                with self.assertRaises(update.UpdateError):
                    update.execute_update(fixture[0], fixture[1], "home", fixture[4],
                                          fixture[2], fixture[3], fixture[5])
            command.assert_not_called()
            self.assertEqual((fixture[0]/"openparrot").read_text(), "concurrent edit")

    def test_environment_change_during_backup_aborts_before_install(self):
        with tempfile.TemporaryDirectory() as directory:
            fixture = self.transaction_fixture(directory)

            def command(*_args, **_kwargs):
                if (fixture[0]/"home/.env").read_text() == "VALUE=old\n":
                    (fixture[0]/"home/.env").write_text("VALUE=operator-edit\n")

            with mock.patch.object(update, "run", side_effect=command) as runner:
                with self.assertRaises(update.UpdateError):
                    update.execute_update(fixture[0], fixture[1], "home", fixture[4],
                                          fixture[2], fixture[3], fixture[5])
            self.assertEqual(runner.call_count, 2)
            self.assertEqual((fixture[0]/"home/.env").read_text(), "VALUE=operator-edit\n")
            self.assertEqual((fixture[0]/"openparrot").read_text(), "old executable")

    def test_fresh_install_requires_empty_target_and_rejects_container_collision(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            stage = root/"stage"; (stage/"home").mkdir(parents=True)
            (stage/"home/compose.yml").write_text("services:\n  app:\n    container_name: openparrotai-connect\n")
            (stage/"openparrot").write_text("#!/bin/sh\n")
            (stage/"openparrot").chmod(0o755)
            catalog = {"releaseVersion": "2.1.0"}
            completed = mock.Mock(returncode=0, stdout="openparrotai-connect\n")
            with mock.patch.object(update.subprocess, "run", return_value=completed):
                with self.assertRaises(update.UpdateError):
                    update.fresh_install(stage, root/"new", "home", catalog, True)
            self.assertFalse((root/"new").exists())

            completed.stdout = "unrelated\n"
            with mock.patch.object(update.subprocess, "run", return_value=completed), \
                 mock.patch.object(update, "run") as initialize:
                update.fresh_install(stage, root/"new", "home", catalog, True)
            self.assertTrue((root/"new/openparrot").is_file())
            self.assertEqual(initialize.call_args.args[1], "fresh installation initialization")


if __name__ == "__main__":
    unittest.main()
