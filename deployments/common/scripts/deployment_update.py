#!/usr/bin/env python3
"""Inspect and apply a verified OpenParrot deployment release."""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import fcntl
import getpass
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import urllib.parse
import urllib.request
import uuid


DEFAULT_CATALOG = "https://github.com/OpenParrotAi/openparrot-backend/releases/latest/download/openparrot-deployment-release.json"
MAX_CATALOG_BYTES = 1024 * 1024
MAX_BUNDLE_BYTES = 512 * 1024 * 1024
SCENARIOS = ("local-images", "home", "cloud-cloudflare", "cloud-namecheap")
PLACEHOLDERS = ("__GENERATE__", "__CONFIGURE", "__SCENARIO", "replace-with-", "example.invalid")
VERSION = re.compile(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?")
DIGEST = re.compile(r"[0-9a-f]{64}")
SAFE_NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]*")


class UpdateError(Exception):
    """An operator-safe error that never contains configuration values."""


def load_json(data, label):
    def unique(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise UpdateError(f"{label} contains a duplicate JSON key")
            result[key] = value
        return result
    try:
        return json.loads(data, object_pairs_hook=unique)
    except (ValueError, UnicodeError) as error:
        raise UpdateError(f"{label} is not valid JSON") from error


def sha256(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as stream:
        while block := stream.read(1024 * 1024):
            digest.update(block)
    return digest.hexdigest()


def parse_version(value):
    if not isinstance(value, str) or not VERSION.fullmatch(value):
        raise UpdateError("release version is invalid")
    core = value.split("-", 1)[0]
    return tuple(map(int, core.split(".")))


def validate_relative_path(value):
    if not isinstance(value, str) or not value or "\\" in value or "\x00" in value:
        raise UpdateError("release contains an invalid file path")
    path = PurePosixPath(value)
    if path.is_absolute() or any(part in ("", ".", "..") for part in path.parts):
        raise UpdateError("release contains an unsafe file path")
    return path


def deployment_path(root, relative, *, create_parents=False):
    relative = validate_relative_path(str(relative))
    current = root
    for part in relative.parts[:-1]:
        current = current/part
        if current.is_symlink() or (current.exists() and not current.is_dir()):
            raise UpdateError(f"managed path has an unsafe parent: {relative}")
        if create_parents and not current.exists():
            current.mkdir(mode=0o755)
    target = root.joinpath(*relative.parts)
    if target.is_symlink():
        raise UpdateError(f"managed path is a symbolic link: {relative}")
    return target


def parse_dotenv(content, label):
    values = {}
    try:
        lines = content.decode("utf-8").splitlines()
    except UnicodeError as error:
        raise UpdateError(f"{label} is not UTF-8") from error
    for number, line in enumerate(lines, 1):
        if not line or line.lstrip().startswith("#"):
            continue
        match = re.fullmatch(r"([A-Za-z_][A-Za-z0-9_]*)=(.*)", line)
        if not match:
            raise UpdateError(f"{label} contains an invalid assignment on line {number}")
        key, value = match.groups()
        if key in values:
            raise UpdateError(f"{label} contains duplicate variable {key}")
        values[key] = value
    return values


def rewrite_dotenv(content, updates):
    found = set()
    output = []
    for line in content.decode("utf-8").splitlines(keepends=True):
        match = re.match(r"([A-Za-z_][A-Za-z0-9_]*)=", line)
        if match and match.group(1) in updates:
            key = match.group(1)
            ending = "\r\n" if line.endswith("\r\n") else "\n"
            output.append(f"{key}={updates[key]}{ending}")
            found.add(key)
        else:
            output.append(line)
    if output and not output[-1].endswith(("\n", "\r")):
        output[-1] += "\n"
    for key in sorted(set(updates) - found):
        output.append(f"{key}={updates[key]}\n")
    return "".join(output).encode("utf-8")


class SameOriginRedirect(urllib.request.HTTPRedirectHandler):
    def __init__(self, origin):
        self.origin = origin

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        parsed = urllib.parse.urlparse(newurl)
        allowed = parsed.scheme == "https" and parsed.hostname == self.origin
        if self.origin == "github.com":
            allowed = parsed.scheme == "https" and parsed.hostname in {
                "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"}
        if not allowed:
            raise UpdateError("release download redirected to an untrusted origin")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def download(url, destination, maximum):
    parsed = urllib.parse.urlparse(url)
    if parsed.scheme != "https" or not parsed.hostname or parsed.username or parsed.password:
        raise UpdateError("release URLs must use HTTPS without embedded credentials")
    opener = urllib.request.build_opener(SameOriginRedirect(parsed.hostname))
    request = urllib.request.Request(url, headers={"User-Agent": "OpenParrot deployment updater/1"})
    try:
        with opener.open(request, timeout=60) as response, Path(destination).open("wb") as output:
            length = response.headers.get("Content-Length")
            if length and int(length) > maximum:
                raise UpdateError("release download exceeds its size limit")
            total = 0
            while block := response.read(1024 * 1024):
                total += len(block)
                if total > maximum:
                    raise UpdateError("release download exceeds its size limit")
                output.write(block)
    except UpdateError:
        raise
    except (OSError, ValueError) as error:
        raise UpdateError("release download failed") from error


def validate_catalog(document):
    if not isinstance(document, dict) or document.get("schemaVersion") != 1:
        raise UpdateError("unsupported release catalog schema")
    version = document.get("releaseVersion")
    parse_version(version)
    revision = document.get("sourceRevision")
    if not isinstance(revision, str) or not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise UpdateError("release source revision is invalid")
    artifact = document.get("publishedArtifact")
    if not isinstance(artifact, dict) or not SAFE_NAME.fullmatch(str(artifact.get("name", ""))):
        raise UpdateError("release artifact name is invalid")
    if not DIGEST.fullmatch(str(artifact.get("sha256", ""))):
        raise UpdateError("release artifact checksum is invalid")
    if type(artifact.get("size")) is not int or not 0 < artifact["size"] <= MAX_BUNDLE_BYTES:
        raise UpdateError("release artifact size is invalid")
    compatibility = document.get("compatibility")
    if not isinstance(compatibility, dict) or type(compatibility.get("postgresMajor")) is not int:
        raise UpdateError("release compatibility information is incomplete")
    if compatibility.get("databaseMigration") not in ("none", "fresh-install"):
        raise UpdateError("release database-migration policy is invalid")
    if not isinstance(compatibility.get("inPlaceFromVersions"), list):
        raise UpdateError("release compatibility versions are missing")
    for source in compatibility["inPlaceFromVersions"]:
        parse_version(source)
    legacy_revisions = compatibility.get("legacySourceRevisions")
    if (not isinstance(legacy_revisions, list) or not legacy_revisions
            or any(not isinstance(value, str) or not re.fullmatch(r"[0-9a-f]{40}", value)
                   for value in legacy_revisions)):
        raise UpdateError("release legacy-adoption revisions are missing")
    adoption = compatibility.get("legacyAdoption")
    if (not isinstance(adoption, dict) or type(adoption.get("allowed")) is not bool
            or type(adoption.get("postgresMajor")) is not int):
        raise UpdateError("release legacy-adoption policy is invalid")
    parse_version(compatibility.get("freshInstallBeforeVersion"))
    return document


def safe_extract(archive_path, destination, expected_size):
    seen = set()
    total = 0
    try:
        package = tarfile.open(archive_path, "r:gz")
    except (OSError, tarfile.TarError) as error:
        raise UpdateError("deployment bundle is not a valid gzip tar archive") from error
    with package:
        for member in package:
            name = validate_relative_path(member.name)
            if not name.parts or name.parts[0] != "openparrot" or name in seen:
                raise UpdateError("deployment bundle has an invalid or duplicate path")
            seen.add(name)
            if not (member.isfile() or member.isdir()):
                raise UpdateError("deployment bundle contains a link or special file")
            if len(seen) > 10000:
                raise UpdateError("deployment bundle contains too many entries")
            total += member.size
            expansion_limit = min(max(expected_size * 20, 64 * 1024 * 1024), MAX_BUNDLE_BYTES)
            if total > expansion_limit:
                raise UpdateError("deployment bundle expands beyond its safety limit")
            target = Path(destination).joinpath(*name.parts)
            target.parent.mkdir(parents=True, exist_ok=True)
            if member.isdir():
                target.mkdir(exist_ok=True)
                target.chmod(0o755)
                continue
            source = package.extractfile(member)
            if source is None:
                raise UpdateError("deployment bundle file could not be read")
            with target.open("xb") as output:
                shutil.copyfileobj(source, output)
            target.chmod(0o755 if member.mode & 0o111 else 0o644)


def validate_release_tree(stage, catalog, scenario):
    manifest_path = stage / "deployment-release.json"
    if not manifest_path.is_file() or manifest_path.is_symlink():
        raise UpdateError("deployment bundle has no safe release manifest")
    manifest = load_json(manifest_path.read_bytes(), "deployment manifest")
    if manifest.get("schemaVersion") != 1 or manifest.get("releaseVersion") != catalog["releaseVersion"]:
        raise UpdateError("deployment manifest does not match the release catalog")
    if manifest.get("sourceRevision") != catalog["sourceRevision"] or manifest.get("compatibility") != catalog["compatibility"]:
        raise UpdateError("deployment compatibility metadata does not match the catalog")
    if scenario not in manifest.get("scenarios", []):
        raise UpdateError("release does not support this deployment scenario")
    inventory = manifest.get("managedFiles")
    if not isinstance(inventory, dict) or not inventory:
        raise UpdateError("deployment manifest has no managed-file inventory")
    actual = set()
    for path in stage.rglob("*"):
        if path.is_symlink():
            raise UpdateError("deployment bundle contains a symbolic link")
        if path.is_file() and path != manifest_path:
            actual.add(path.relative_to(stage).as_posix())
    if actual != set(inventory):
        raise UpdateError("deployment bundle contents differ from its manifest")
    for relative, metadata in inventory.items():
        path = stage.joinpath(*validate_relative_path(relative).parts)
        if (not isinstance(metadata, dict) or not DIGEST.fullmatch(str(metadata.get("sha256", "")))
                or metadata.get("mode") not in (0o644, 0o755)):
            raise UpdateError("deployment manifest contains invalid file metadata")
        if sha256(path) != metadata["sha256"]:
            raise UpdateError("deployment bundle file checksum is invalid")
        if relative.endswith(("/.env", ".key", ".p12", ".pfx")):
            raise UpdateError("deployment bundle contains runtime credentials")
    schema_path = stage / "common/environment-schema.json"
    schema = load_json(schema_path.read_bytes(), "environment schema")
    try:
        variables = schema["scenarios"][scenario]["variables"]
    except (KeyError, TypeError) as error:
        raise UpdateError("environment schema does not describe this scenario") from error
    if schema.get("schemaVersion") != 1 or not isinstance(variables, dict):
        raise UpdateError("unsupported environment schema")
    return manifest, variables


def postgres_major():
    try:
        result = subprocess.run(
            ["docker", "exec", "openparrotai-postgres", "postgres", "--version"],
            capture_output=True, text=True, timeout=20)
    except (OSError, subprocess.TimeoutExpired):
        return None
    match = re.search(r"\b([0-9]+)(?:\.[0-9]+)?\b", result.stdout) if result.returncode == 0 else None
    return int(match.group(1)) if match else None


def value_required(metadata, values):
    required = metadata.get("required") is True
    condition = metadata.get("requiredWhen")
    if condition is not None:
        if not isinstance(condition, dict) or len(condition) != 1:
            raise UpdateError("environment schema contains an invalid condition")
        key, expected = next(iter(condition.items()))
        required = required or values.get(key) == expected
    return required


def validate_values(values, schema):
    errors = []
    for key, metadata in schema.items():
        if not isinstance(metadata, dict):
            raise UpdateError("environment schema contains invalid variable metadata")
        value = values.get(key, "")
        required = value_required(metadata, values)
        if required and (not value or any(marker in value for marker in PLACEHOLDERS)):
            errors.append((key, "required value is missing or still a placeholder"))
            continue
        if not value:
            continue
        kind = metadata.get("type")
        if kind == "boolean" and value not in ("true", "false"):
            errors.append((key, "must be true or false"))
        elif kind == "integer" and not re.fullmatch(r"[0-9]+", value):
            errors.append((key, "must be a non-negative integer"))
        minimum = metadata.get("minimumLength")
        if type(minimum) is int and len(value) < minimum:
            errors.append((key, f"must contain at least {minimum} characters"))
        if key.endswith("_IMAGE") and not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._:/-]*@sha256:[0-9a-f]{64}", value):
            errors.append((key, "must use an immutable image digest"))
    return errors


def build_environment_plan(root, stage, scenario, schema, supplied=None, *, trusted_defaults=True):
    supplied = supplied or {}
    current_path = root / scenario / ".env"
    if not current_path.is_file() or current_path.is_symlink() or current_path.stat().st_nlink != 1:
        raise UpdateError("installation has no safe .env file; run init first")
    current_stat = current_path.stat()
    if stat.S_IMODE(current_stat.st_mode) & 0o077 or current_stat.st_uid != os.geteuid():
        raise UpdateError("installed .env must be operator-owned and inaccessible to group or other users")
    current_bytes = current_path.read_bytes()
    current = parse_dotenv(current_bytes, "installed .env")
    old_defaults_path = deployment_path(root, f"{scenario}/defaults/openparrot.env")
    if old_defaults_path.is_file() and old_defaults_path.stat().st_nlink == 1:
        old_defaults = parse_dotenv(old_defaults_path.read_bytes(), "installed defaults")
    elif trusted_defaults:
        raise UpdateError("installed release defaults are missing or unsafe")
    else:
        old_defaults = {}
    new_defaults = parse_dotenv((stage/scenario/"defaults/openparrot.env").read_bytes(), "release defaults")
    desired = dict(current)
    changes, comparison = [], []
    for key, target in new_defaults.items():
        metadata = schema.get(key)
        if metadata is None:
            raise UpdateError(f"environment schema is missing {key}")
        before = current.get(key)
        if metadata.get("updatePolicy") == "release":
            after, reason = target, "Vom Release verwaltet"
        elif key in supplied:
            after, reason = supplied[key], "Benutzereingabe"
        elif before is None:
            after, reason = target, "Neue Einstellung"
        elif (trusted_defaults and key in old_defaults and before == old_defaults[key]
              and target != old_defaults[key]):
            after, reason = target, "Neuer Standardwert"
        else:
            after, reason = before, "Lokale Einstellung beibehalten"
        desired[key] = after
        entry = {"key": key, "before": before, "after": after,
                 "secret": metadata.get("secret") is True, "reason": reason}
        comparison.append(entry)
        if before != after:
            changes.append(entry)
    unknown = sorted(set(current) - set(new_defaults))
    errors = validate_values(desired, schema)
    updates = {change["key"]: change["after"] for change in changes}
    return {
        "currentPath": current_path,
        "currentBytes": current_bytes,
        "currentHash": hashlib.sha256(current_bytes).hexdigest(),
        "currentMode": stat.S_IMODE(current_stat.st_mode),
        "currentUid": current_stat.st_uid,
        "currentGid": current_stat.st_gid,
        "values": desired,
        "changes": changes,
        "comparison": comparison,
        "unknown": unknown,
        "errors": errors,
        "resultBytes": rewrite_dotenv(current_bytes, updates),
    }


def validate_target_compose(stage, scenario, env_bytes):
    with tempfile.NamedTemporaryFile(prefix="openparrot-compose-", mode="wb") as env_file:
        os.fchmod(env_file.fileno(), 0o600)
        env_file.write(env_bytes)
        env_file.flush()
        command = ["docker", "compose", "--project-directory", str(stage/scenario),
                   "--project-name", "openparrot-"+scenario, "--env-file", env_file.name]
        if scenario != "local-images":
            command.extend(["-f", str(stage/"common/compose/secure.yml")])
        command.extend(["-f", str(stage/scenario/"compose.yml"), "config", "--quiet"])
        environment = {key: value for key, value in os.environ.items()
                       if not key.startswith(("OPENPARROT_", "COMPOSE_"))
                       and key not in {"DOCKER_HOST", "DOCKER_CONTEXT"}}
        environment["COMPOSE_DISABLE_ENV_FILE"] = "true"
        try:
            result = subprocess.run(command, env=environment, stdout=subprocess.DEVNULL,
                                    stderr=subprocess.DEVNULL, timeout=60)
        except (OSError, subprocess.TimeoutExpired):
            return "target Compose configuration could not be checked"
        return None if result.returncode == 0 else "target Compose configuration is invalid"


def load_receipt(root):
    path = root / "deployment-release.json"
    if not path.exists():
        return None
    if not path.is_file() or path.is_symlink() or path.stat().st_nlink != 1:
        raise UpdateError("installed release receipt is unsafe")
    receipt = load_json(path.read_bytes(), "installed release receipt")
    if receipt.get("schemaVersion") != 1 or not isinstance(receipt.get("managedFiles"), dict):
        raise UpdateError("installed release receipt is unsupported")
    parse_version(receipt.get("releaseVersion"))
    for relative, metadata in receipt["managedFiles"].items():
        validate_relative_path(relative)
        if (not isinstance(metadata, dict) or not DIGEST.fullmatch(str(metadata.get("sha256", "")))
                or metadata.get("mode") not in (0o644, 0o755)):
            raise UpdateError("installed release receipt has invalid file metadata")
    return receipt


def installed_source_revision(root):
    path = root/"common/backend-images.lock.json"
    if not path.is_file() or path.is_symlink():
        return None
    document = load_json(path.read_bytes(), "installed backend image lock")
    revision = document.get("sourceRevision")
    return revision if isinstance(revision, str) and re.fullmatch(r"[0-9a-f]{40}", revision) else None


def managed_plan(root, stage, target_manifest, receipt):
    changed, local_changes, remove, observed = [], [], [], {}
    receipt_path = deployment_path(root, "deployment-release.json")
    observed["deployment-release.json"] = {
        "sha256": sha256(receipt_path) if receipt_path.is_file() else None,
        "mode": stat.S_IMODE(receipt_path.stat().st_mode) if receipt_path.is_file() else None,
    }
    target = target_manifest["managedFiles"]
    for relative, metadata in target.items():
        destination = deployment_path(root, relative)
        if (destination.is_symlink() or (destination.exists() and not destination.is_file())
                or (destination.exists() and destination.stat().st_nlink != 1)):
            raise UpdateError(f"managed path is unsafe: {relative}")
        actual = sha256(destination) if destination.exists() else None
        actual_mode = stat.S_IMODE(destination.stat().st_mode) if destination.exists() else None
        observed[relative] = {"sha256": actual, "mode": actual_mode}
        if actual != metadata["sha256"] or actual_mode != metadata["mode"]:
            changed.append(relative)
    if receipt:
        previous = receipt["managedFiles"]
        for relative, metadata in previous.items():
            validate_relative_path(relative)
            destination = deployment_path(root, relative)
            actual = sha256(destination) if destination.is_file() and not destination.is_symlink() else None
            actual_mode = stat.S_IMODE(destination.stat().st_mode) if destination.is_file() else None
            observed[relative] = {"sha256": actual, "mode": actual_mode}
            if actual != metadata.get("sha256") or actual_mode != metadata.get("mode"):
                local_changes.append(relative)
            if relative not in target and destination.exists():
                remove.append(relative)
    return {"changed": changed, "localChanges": local_changes, "remove": remove,
            "observed": observed}


def atomic_write(path, content, mode, previous=None, *, preserve_mode=False):
    path.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary = tempfile.mkstemp(prefix=".deployment-update-", dir=path.parent)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            if previous is not None:
                os.fchown(stream.fileno(), previous.st_uid, previous.st_gid)
                os.fchmod(stream.fileno(), stat.S_IMODE(previous.st_mode) if preserve_mode else mode)
            else:
                os.fchmod(stream.fileno(), mode)
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
        directory = os.open(path.parent, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def run(command, label, *, environment=None, timeout=7200):
    try:
        result = subprocess.run(command, env=environment, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise UpdateError(f"{label} could not complete") from error
    if result.returncode:
        raise UpdateError(f"{label} failed; inspect the local service logs")


def recovery_environment(root, scenario, identifier):
    path = root/scenario/"openparrot-backup.env"
    if (not path.is_file() or path.is_symlink() or path.stat().st_nlink != 1
            or stat.S_IMODE(path.stat().st_mode) != 0o600
            or path.stat().st_uid != os.geteuid()):
        raise UpdateError("openparrot-backup.env must be a regular operator-owned file with mode 0600")
    configured = parse_dotenv(path.read_bytes(), "backup environment")
    for key in configured:
        if not key.startswith(("RESTIC_", "AWS_", "OPENPARROT_BACKUP_")):
            raise UpdateError(f"backup environment contains unsupported variable {key}")
    environment = {key: value for key, value in os.environ.items()
                   if not key.startswith(("RESTIC_", "AWS_", "OPENPARROT_BACKUP_"))}
    environment.update(configured)
    compose_files = [root/scenario/"compose.yml"]
    if scenario != "local-images":
        compose_files.insert(0, root/"common/compose/secure.yml")
    environment.update({
        "OPENPARROT_BACKUP_DEPLOYMENT_ROOT": str(root/scenario),
        "OPENPARROT_BACKUP_ENV_FILE": str(root/scenario/".env"),
        "OPENPARROT_BACKUP_PROJECT_DIRECTORY": str(root/scenario),
        "OPENPARROT_BACKUP_PROJECT_NAME": "openparrot-"+scenario,
        "OPENPARROT_BACKUP_COMPOSE_FILES": " ".join(map(str, compose_files)),
        "OPENPARROT_BACKUP_SET_ID": identifier,
        "OPENPARROT_BACKUP_LEAVE_SERVICES_STOPPED": "true",
    })
    return environment


def save_journal(path, document):
    atomic_write(path, (json.dumps(document, indent=2, sort_keys=True)+"\n").encode(), 0o600,
                 path.stat() if path.exists() else None)


def verify_inspected_state(root, env_plan, file_plan):
    env_path = env_plan["currentPath"]
    if (not env_path.is_file() or env_path.is_symlink() or env_path.stat().st_nlink != 1):
        raise UpdateError("configuration changed after inspection; check the update again")
    env_stat = env_path.stat()
    if ({"sha256": sha256(env_path), "mode": stat.S_IMODE(env_stat.st_mode),
         "uid": env_stat.st_uid, "gid": env_stat.st_gid}
            != {"sha256": env_plan["currentHash"], "mode": env_plan["currentMode"],
                "uid": env_plan["currentUid"], "gid": env_plan["currentGid"]}):
        raise UpdateError("configuration changed after inspection; check the update again")
    for relative, expected in file_plan["observed"].items():
        path = deployment_path(root, relative)
        actual = {"sha256": sha256(path) if path.is_file() else None,
                  "mode": stat.S_IMODE(path.stat().st_mode) if path.is_file() else None}
        if actual != expected:
            raise UpdateError("deployment files changed after inspection; check the update again")


def snapshot_transaction(root, state, paths, env_plan):
    previous = state / "previous"
    previous.mkdir(mode=0o700)
    for relative in sorted(set(paths)):
        source = deployment_path(root, relative)
        if source.exists():
            if not source.is_file() or source.is_symlink() or source.stat().st_nlink != 1:
                raise UpdateError(f"cannot protect unsafe managed path: {relative}")
            destination = previous.joinpath(*PurePosixPath(relative).parts)
            destination.parent.mkdir(parents=True, exist_ok=True)
            atomic_write(destination, source.read_bytes(), stat.S_IMODE(source.stat().st_mode))
    env_copy = previous / "scenario.env"
    atomic_write(env_copy, env_plan["currentBytes"], 0o600)


def install_release(root, stage, manifest, env_plan, file_plan):
    for relative in file_plan["changed"]:
        source = stage.joinpath(*PurePosixPath(relative).parts)
        destination = deployment_path(root, relative, create_parents=True)
        previous = destination.stat() if destination.exists() else None
        atomic_write(destination, source.read_bytes(), manifest["managedFiles"][relative]["mode"], previous)
    for relative in file_plan["remove"]:
        path = deployment_path(root, relative)
        if path.exists():
            path.unlink()
    receipt = root / "deployment-release.json"
    atomic_write(receipt, (stage/"deployment-release.json").read_bytes(), 0o644,
                 receipt.stat() if receipt.exists() else None)
    env_path = env_plan["currentPath"]
    atomic_write(env_path, env_plan["resultBytes"], 0o600, env_path.stat(), preserve_mode=True)


def restore_transaction(root, state, changed, env_path):
    previous = state / "previous"
    for relative in changed:
        saved = previous.joinpath(*PurePosixPath(relative).parts)
        destination = deployment_path(root, relative, create_parents=True)
        if saved.exists():
            atomic_write(destination, saved.read_bytes(), stat.S_IMODE(saved.stat().st_mode),
                         destination.stat() if destination.exists() else None)
        elif destination.exists():
            destination.unlink()
    saved_env = previous / "scenario.env"
    atomic_write(env_path, saved_env.read_bytes(), 0o600, env_path.stat(), preserve_mode=True)


def display_plan(catalog, environment, files, compatibility, receipt, details=False):
    print(f"\nZielversion: {catalog['releaseVersion']} ({catalog['sourceRevision'][:12]})")
    print(f"Installationsstand: {receipt.get('releaseVersion') if receipt else 'ältere Installation ohne Versionsnachweis'}")
    print(f"PostgreSQL: {compatibility['detectedPostgres'] or 'nicht ermittelbar'}; benötigt: {compatibility['requiredPostgres']}")
    print(f"Deployment-Dateien: {len(files['changed'])} Änderungen, {len(files['remove'])} Entfernungen")
    file_differences = [("ändern", path) for path in files["changed"]] + [
        ("entfernen", path) for path in files["remove"]]
    if file_differences:
        shown_files = file_differences if details else file_differences[:10]
        for operation, path in shown_files:
            print(f"  {operation}: {path}")
        if len(shown_files) < len(file_differences):
            print(f"  ... {len(file_differences) - len(shown_files)} weitere (mit --details anzeigen)")
    if files["localChanges"]:
        print("Lokal geänderte verwaltete Dateien:")
        for path in files["localChanges"][:20]:
            print(f"  - {path}")
    shown = environment["comparison"] if details else environment["changes"]
    if shown:
        print("\nKonfigurationsvergleich:")
        for change in shown:
            before = "vorhanden (verborgen)" if change["secret"] and change["before"] else (change["before"] or "fehlt")
            after = "vorhanden (verborgen)" if change["secret"] and change["after"] else (change["after"] or "leer")
            print(f"  {change['key']}: {before} -> {after} ({change['reason']})")
    if not details:
        print(f"Unveränderte bekannte Einstellungen: {len(environment['comparison']) - len(environment['changes'])} (mit --details anzeigen)")
    if environment["unknown"]:
        print("\nUnbekannte lokale Variablen bleiben erhalten: " + ", ".join(environment["unknown"]))
    for warning in compatibility["warnings"]:
        print("WARNUNG: " + warning)
    for error in compatibility["errors"] + [f"{key}: {message}" for key, message in environment["errors"]]:
        print("BLOCKIERT: " + error)


def collect_missing(environment, schema):
    supplied = {}
    if not sys.stdin.isatty():
        return supplied
    for key, _ in environment["errors"]:
        metadata = schema[key]
        if metadata.get("updatePolicy") == "release":
            continue
        prompt = f"Wert für {key}: "
        supplied[key] = getpass.getpass(prompt) if metadata.get("secret") else input(prompt)
    return supplied


def compatibility_plan(catalog, receipt, detected_postgres, installed_revision=None):
    policy = catalog["compatibility"]
    errors, warnings = [], []
    required = policy["postgresMajor"]
    if policy.get("databaseMigration") != "none":
        errors.append("Das Zielrelease benötigt eine Datenmigration ohne freigegebenen automatischen Rückweg; Neuinstallation erforderlich")
    if detected_postgres is None:
        errors.append("PostgreSQL-Version konnte nicht geprüft werden; der Datenbankdienst muss laufen")
    elif detected_postgres != required:
        errors.append(f"PostgreSQL {detected_postgres} kann nicht automatisch auf {required} migriert werden; Neuinstallation erforderlich")
    if receipt:
        installed = receipt.get("releaseVersion")
        try:
            parse_version(installed)
        except UpdateError:
            errors.append("Installierte Release-Version ist ungültig")
        else:
            if installed not in policy["inPlaceFromVersions"]:
                errors.append(f"Für {installed} -> {catalog['releaseVersion']} ist keine sichere Migration freigegeben; Neuinstallation erforderlich")
    else:
        adoption = policy.get("legacyAdoption", {})
        if not adoption.get("allowed") or detected_postgres != adoption.get("postgresMajor"):
            errors.append("Die ältere Installation kann nicht sicher übernommen werden; Neuinstallation erforderlich")
        elif installed_revision not in policy.get("legacySourceRevisions", []):
            errors.append("Die Quellrevision der älteren Installation ist nicht für eine automatische Übernahme freigegeben; Neuinstallation erforderlich")
        else:
            warnings.append("Diese ältere Installation besitzt noch keinen Versionsnachweis. Unterschiede der Deployment-Dateien sind mit --details vollständig sichtbar und werden vor Änderungen gesichert.")
    if parse_version(catalog["releaseVersion"]) < parse_version(policy["freshInstallBeforeVersion"]):
        errors.append("Das Zielrelease ist nur als Neuinstallation zulässig")
    return {"requiredPostgres": required, "detectedPostgres": detected_postgres,
            "errors": errors, "warnings": warnings}


def execute_update(root, stage, scenario, catalog, manifest, env_plan, file_plan):
    identifier = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ-") + uuid.uuid4().hex[:12]
    scenario_root = root/scenario
    if not scenario_root.is_dir() or scenario_root.is_symlink():
        raise UpdateError("scenario directory is missing or unsafe")
    state_root = scenario_root/".deployment-updates"
    if state_root.is_symlink() or (state_root.exists() and not state_root.is_dir()):
        raise UpdateError("deployment update state directory is unsafe")
    state_root.mkdir(mode=0o700, exist_ok=True)
    if stat.S_IMODE(state_root.stat().st_mode) != 0o700 or state_root.stat().st_uid != os.geteuid():
        raise UpdateError("deployment update state directory must be mode 0700 and not a link")
    lock_path = state_root/"update.lock"
    with lock_path.open("a+b") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as error:
            raise UpdateError("another deployment update is already running") from error
        verify_inspected_state(root, env_plan, file_plan)
        state = state_root/identifier
        state.mkdir(mode=0o700)
        all_paths = set(file_plan["changed"] + file_plan["remove"] + ["deployment-release.json"])
        snapshot_transaction(root, state, all_paths, env_plan)
        journal_path = state/"journal.json"
        journal = {"schemaVersion": 1, "updateId": identifier, "status": "approved",
                   "releaseVersion": catalog["releaseVersion"], "sourceRevision": catalog["sourceRevision"],
                   "changedFiles": sorted(all_paths), "recoverySet": identifier}
        save_journal(journal_path, journal)
        environment = recovery_environment(root, scenario, identifier)
        backup_succeeded = False
        files_mutated = False
        services_started = False
        try:
            print(f"Erstelle und prüfe Wiederherstellungssatz {identifier} ...", flush=True)
            run(["bash", str(stage/"common/scripts/backup-openparrot.sh")],
                "verified backup", environment=environment)
            backup_succeeded = True
            journal["status"] = "backed-up"
            save_journal(journal_path, journal)
            verify_inspected_state(root, env_plan, file_plan)
            files_mutated = True
            install_release(root, stage, manifest, env_plan, file_plan)
            journal["status"] = "activating"
            save_journal(journal_path, journal)
            run([str(root/"openparrot"), scenario, "validate"], "new configuration validation")
            run([str(root/"openparrot"), scenario, "pull"], "release image download")
            journal["status"] = "starting-services"
            save_journal(journal_path, journal)
            services_started = True
            run([str(root/"openparrot"), scenario, "up", "--wait", "--wait-timeout", "300"],
                "service activation", timeout=600)
            journal["status"] = "verified"
            save_journal(journal_path, journal)
            print(f"Update auf {catalog['releaseVersion']} erfolgreich. Wiederherstellungssatz: {identifier}")
        except (UpdateError, OSError) as original_error:
            update_error = (original_error if isinstance(original_error, UpdateError)
                            else UpdateError("local update state could not be written safely"))
            journal["error"] = str(update_error)
            if not backup_succeeded:
                journal["status"] = "failed"
                save_journal(journal_path, journal)
                raise update_error
            if services_started:
                journal["status"] = "recovery-required"
                # Startup may have applied migrations or retained durable claims.
                # Keep the candidate configuration and data; never start old writers.
                try:
                    run([str(root/"openparrot"), scenario, "down"], "stop failed activation", timeout=180)
                except (UpdateError, OSError) as stop_error:
                    journal["stopError"] = str(stop_error)
                save_journal(journal_path, journal)
                raise UpdateError(
                    f"service activation failed; restore the matching complete recovery set before rollback: {identifier}") from update_error
            journal["status"] = "recovering"
            save_journal(journal_path, journal)
            try:
                if files_mutated:
                    restore_transaction(root, state, all_paths, env_plan["currentPath"])
                run([str(root/"openparrot"), scenario, "up", "--wait", "--wait-timeout", "300"],
                    "recovery activation", timeout=600)
                journal["status"] = "recovered"
                save_journal(journal_path, journal)
                raise UpdateError(f"update failed and the previous deployment configuration was restored; recovery set: {identifier}") from update_error
            except (UpdateError, OSError) as recovery_error:
                if journal.get("status") != "recovered":
                    journal["status"] = "recovery-required"
                    journal["recoveryError"] = str(recovery_error)
                    save_journal(journal_path, journal)
                raise


def fresh_install(stage, destination, scenario, catalog, assume_yes, dry_run=False):
    destination = destination.absolute()
    if destination.exists():
        raise UpdateError("fresh-install destination must not already exist")
    if (not destination.parent.is_dir() or destination.parent.is_symlink()
            or destination.parent.resolve(strict=True) != destination.parent):
        raise UpdateError("fresh-install destination parent must already exist and be safe")
    compose_files = [stage/scenario/"compose.yml"]
    if scenario != "local-images":
        compose_files.append(stage/"common/compose/secure.yml")
    fixed_names = set()
    for compose_file in compose_files:
        if compose_file.exists():
            fixed_names.update(re.findall(r"^[ \t]+container_name:[ \t]*([^\s#]+)",
                                          compose_file.read_text(), re.MULTILINE))
    try:
        containers = subprocess.run(
            ["docker", "ps", "--all", "--format", "{{.Names}}"],
            capture_output=True, text=True, timeout=20)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise UpdateError("Docker could not be checked for fresh-install collisions") from error
    if containers.returncode:
        raise UpdateError("Docker could not be checked for fresh-install collisions")
    collisions = fixed_names.intersection(containers.stdout.splitlines())
    if collisions:
        raise UpdateError("existing containers prevent a parallel fresh installation on this host: "
                          + ", ".join(sorted(collisions)) + "; use a separate host")
    print(f"Neuinstallation {catalog['releaseVersion']} nach {destination}")
    print("Vorhandene Anwendungsdaten und Geheimnisse werden nicht übernommen.")
    if dry_run:
        print("Prüfung abgeschlossen; das Ziel wurde nicht angelegt.")
        return
    if not assume_yes:
        if not sys.stdin.isatty():
            raise UpdateError("non-interactive fresh installation requires --yes")
        phrase = input(f"Zum Anlegen exakt 'INSTALL {catalog['releaseVersion']}' eingeben: ")
        if phrase != "INSTALL " + catalog["releaseVersion"]:
            print("Neuinstallation abgebrochen; das Ziel blieb unverändert.")
            return
    shutil.copytree(stage, destination, copy_function=shutil.copy2)
    try:
        run([str(destination/"openparrot"), scenario, "init"], "fresh installation initialization")
    except UpdateError:
        print(f"Die unvollständige Neuinstallation bleibt zur Prüfung unter {destination} erhalten.", file=sys.stderr)
        raise
    print(f"Neuinstallation vorbereitet: {destination}")
    print(f"Nächster Schritt: {destination}/openparrot {scenario} validate")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--scenario", choices=SCENARIOS, required=True)
    source = parser.add_mutually_exclusive_group()
    source.add_argument("--catalog", default=os.environ.get("OPENPARROT_UPDATE_CATALOG_URL", DEFAULT_CATALOG))
    source.add_argument("--catalog-file", type=Path, help="local catalog for an offline, pre-verified release")
    parser.add_argument("--check", action="store_true", help="show the plan without asking for approval")
    parser.add_argument("--yes", action="store_true", help="apply the displayed plan non-interactively")
    parser.add_argument("--details", action="store_true", help="show unchanged settings as well")
    parser.add_argument("--fresh-install", type=Path,
                        help="prepare a separate installation in an empty directory")
    args = parser.parse_args(argv)
    try:
        root = args.root.resolve(strict=True)
        scenario_root = root/args.scenario
        if not scenario_root.is_dir() or scenario_root.is_symlink():
            raise UpdateError("scenario directory is missing or unsafe")
        with tempfile.TemporaryDirectory(prefix="openparrot-update-") as temporary:
            work = Path(temporary)
            if args.catalog_file:
                if args.catalog_file.is_symlink():
                    raise UpdateError("local release catalog must not be a symbolic link")
                catalog_path = args.catalog_file.resolve(strict=True)
                if catalog_path.stat().st_size > MAX_CATALOG_BYTES:
                    raise UpdateError("local release catalog exceeds its size limit")
                catalog = validate_catalog(load_json(catalog_path.read_bytes(), "release catalog"))
                artifact = catalog_path.parent/catalog["publishedArtifact"]["name"]
                if not artifact.is_file() or artifact.is_symlink():
                    raise UpdateError("release artifact is missing beside the local catalog")
                if artifact.stat().st_size != catalog["publishedArtifact"]["size"]:
                    raise UpdateError("local release artifact does not match its published size")
                bundle_path = work/artifact.name
                shutil.copyfile(artifact, bundle_path)
            else:
                catalog_path = work/"catalog.json"
                download(args.catalog, catalog_path, MAX_CATALOG_BYTES)
                catalog = validate_catalog(load_json(catalog_path.read_bytes(), "release catalog"))
                artifact_url = urllib.parse.urljoin(args.catalog, catalog["publishedArtifact"]["name"])
                bundle_path = work/catalog["publishedArtifact"]["name"]
                download(artifact_url, bundle_path, catalog["publishedArtifact"]["size"])
            artifact = catalog["publishedArtifact"]
            if bundle_path.stat().st_size != artifact["size"] or sha256(bundle_path) != artifact["sha256"]:
                raise UpdateError("release artifact does not match its published size and checksum")
            safe_extract(bundle_path, work/"extracted", artifact["size"])
            stage = work/"extracted/openparrot"
            manifest, schema = validate_release_tree(stage, catalog, args.scenario)
            if args.fresh_install:
                fresh_install(stage, args.fresh_install, args.scenario, catalog, args.yes, args.check)
                return 0
            receipt = load_receipt(root)
            environment = build_environment_plan(
                root, stage, args.scenario, schema, trusted_defaults=receipt is not None)
            if environment["errors"] and not args.check:
                supplied = collect_missing(environment, schema)
                if supplied:
                    environment = build_environment_plan(
                        root, stage, args.scenario, schema, supplied,
                        trusted_defaults=receipt is not None)
            compose_error = validate_target_compose(stage, args.scenario, environment["resultBytes"])
            if compose_error:
                environment["errors"].append(("Compose", compose_error))
            files = managed_plan(root, stage, manifest, receipt)
            compatibility = compatibility_plan(catalog, receipt, postgres_major(),
                                               installed_source_revision(root))
            if files["localChanges"]:
                compatibility["errors"].append("Lokal geänderte verwaltete Dateien verhindern ein automatisches Überschreiben")
            display_plan(catalog, environment, files, compatibility, receipt, args.details)
            blocked = compatibility["errors"] or environment["errors"]
            if blocked:
                print(f"Neuinstallation auf einem separaten Host vorbereiten: ./openparrot {args.scenario} update --fresh-install /opt/openparrot")
                raise UpdateError("Update kann nicht sicher ausgeführt werden. Die vorhandene Installation bleibt unverändert.")
            if args.check:
                print("\nPrüfung abgeschlossen; es wurden keine Installationsdateien verändert.")
                return 0
            if not args.yes:
                if not sys.stdin.isatty():
                    raise UpdateError("non-interactive updates require --yes after reviewing --check output")
                phrase = input(f"\nZum Sichern und Aktualisieren exakt 'UPDATE {catalog['releaseVersion']}' eingeben: ")
                if phrase != "UPDATE " + catalog["releaseVersion"]:
                    print("Update abgebrochen; es wurden keine Installationsdateien verändert.")
                    return 0
            execute_update(root, stage, args.scenario, catalog, manifest, environment, files)
            return 0
    except UpdateError as error:
        parser.exit(1, f"openparrot update: {error}\n")
    except OSError:
        parser.exit(1, "openparrot update: required local files could not be accessed safely\n")


if __name__ == "__main__":
    main()
