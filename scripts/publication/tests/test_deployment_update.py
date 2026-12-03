import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import stat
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
            plan = update.build_environment_plan(root, stage, "home", schema)
            self.assertEqual(plan["values"], {
                "IMAGE": "new-image", "CUSTOM": "mine", "UNCHANGED": "new", "ADDED": "value"})
            self.assertEqual(update.parse_dotenv(plan["resultBytes"], "result"), plan["values"])
            supplied = update.build_environment_plan(
                root, stage, "home", schema, {"IMAGE": "untrusted", "CUSTOM": "entered"})
            self.assertEqual(supplied["values"]["IMAGE"], "new-image")
            self.assertEqual(supplied["values"]["CUSTOM"], "entered")
            legacy = update.build_environment_plan(
                root, stage, "home", schema, trusted_defaults=False)
            self.assertEqual(legacy["values"]["UNCHANGED"], "old")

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
