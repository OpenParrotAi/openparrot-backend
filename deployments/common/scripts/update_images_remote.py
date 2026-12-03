"""Image-only remote transaction. Loaded into memory over SSH by update-demo."""

from __future__ import annotations

import copy
import fcntl
import json
import os
from pathlib import Path
import re
import signal
import stat
import subprocess
import tempfile
import time

from image_pins import (IMAGE_NAMES, SCENARIOS, UpdateError, assignment, destination_images, image_key,
                        load_json, rewrite_images, validate_images, validate_manifest)


SERVICES = {"openparrotai-" + name: name for name in IMAGE_NAMES}
UPDATE_ID = re.compile(r"[0-9]{8}T[0-9]{6}Z-[0-9a-f]{12}")
PENDING = {"prepared", "activating", "failed"}


def emit(**message):
    try:
        print(json.dumps(message, sort_keys=True), flush=True)
    except (BrokenPipeError, OSError):
        # The journal remains authoritative if the developer loses SSH.
        pass


class Commands:
    def run(self, argv, label, *, env=None, timeout=60, optional=False):
        try:
            result = subprocess.run(argv, env=env, capture_output=True, text=True, timeout=timeout)
        except (OSError, subprocess.TimeoutExpired) as error:
            raise UpdateError(f"{label} could not complete") from error
        if result.returncode:
            if optional:
                return None
            raise UpdateError(f"{label} failed (exit {result.returncode}); command output withheld to protect server secrets")
        return result.stdout


def signature(info):
    return (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns,
            info.st_mode, info.st_uid, info.st_gid)


def snapshot(path):
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
    with os.fdopen(fd, "rb") as stream:
        before = os.fstat(stream.fileno())
        if not stat.S_ISREG(before.st_mode) or before.st_nlink != 1:
            raise UpdateError("installation inputs must be regular files without hard links")
        content = stream.read()
        if signature(before) != signature(os.fstat(stream.fileno())):
            raise UpdateError("installation input changed during inspection")
    return content, before


def fsync_directory(path):
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def atomic_write(path, content, metadata=None):
    fd, temporary = tempfile.mkstemp(prefix=".image-update-", dir=path.parent)
    try:
        with os.fdopen(fd, "wb") as stream:
            if metadata is not None:
                info = os.fstat(stream.fileno())
                if (info.st_uid, info.st_gid) != (metadata.st_uid, metadata.st_gid):
                    os.fchown(stream.fileno(), metadata.st_uid, metadata.st_gid)
                os.fchmod(stream.fileno(), stat.S_IMODE(metadata.st_mode))
            else:
                os.fchmod(stream.fileno(), 0o600)
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
        fsync_directory(path.parent)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def healthy(container):
    state = container.get("State", {})
    return state.get("Running") is True and state.get("Health", {}).get("Status") == "healthy"


class Installation:
    def __init__(self, target, commands):
        if target.get("scenario") not in SCENARIOS:
            raise UpdateError("unknown deployment scenario")
        root = Path(target.get("deploymentDirectory", ""))
        if not root.is_absolute():
            raise UpdateError("deploymentDirectory must be absolute")
        self.root = root.resolve(strict=True)
        self.scenario = target["scenario"]
        self.directory = self.root / self.scenario
        if self.directory.is_symlink():
            raise UpdateError("scenario directory must not be a symlink")
        self.env_file = self.directory / ".env"
        self.state_dir = self.directory / ".image-updates"
        self.project = "openparrot-" + self.scenario
        self.commands = commands
        self.files = ([self.root / "common/compose/secure.yml"] if self.scenario != "local-images" else [])
        self.files.append(self.directory / "compose.yml")
        self.inputs = {path: snapshot(path) for path in [self.env_file, *self.files]}
        self.original, self.metadata = self.inputs[self.env_file]
        # Dotenv values, not the SSH login environment, define this installation.
        env_keys = {key.decode("ascii") for key in re.findall(rb"^([A-Za-z_][A-Za-z0-9_]*)=", self.original, re.MULTILINE)}
        self.environment = {key: value for key, value in os.environ.items()
                            if key not in env_keys and not key.startswith(("OPENPARROT_", "COMPOSE_"))
                            and key not in {"DOCKER_HOST", "DOCKER_CONTEXT"}}
        self.environment["COMPOSE_DISABLE_ENV_FILE"] = "true"
        self.docker = ["docker", "--host", "unix:///var/run/docker.sock"]
        self.compose = [*self.docker, "compose", "--project-directory", str(self.directory),
                        "--project-name", self.project, "--env-file", str(self.env_file)]
        for path in self.files:
            self.compose.extend(["-f", str(path)])

    def run(self, argv, label, **kwargs):
        return self.commands.run(argv, label, env=self.environment, **kwargs)

    def render(self, images=None):
        environment = dict(self.environment)
        if images:
            environment.update({image_key(name): value for name, value in images.items()})
        return load_json(self.commands.run([*self.compose, "config", "--format", "json"],
                         "Compose configuration validation", env=environment))

    def inspect(self, timeout=60):
        ids = self.run([*self.docker, "ps", "--all", "--filter", "label=com.docker.compose.project=" + self.project,
                        "--format", "{{.ID}}"], "container discovery", timeout=timeout).split()
        if not ids:
            raise UpdateError("no existing Compose installation found; initialize it before using image updates")
        containers = load_json(self.run([*self.docker, "inspect", *ids], "container inspection", timeout=timeout))
        by_service = {}
        for container in containers:
            labels = container.get("Config", {}).get("Labels", {})
            if labels.get("com.docker.compose.oneoff", "false").lower() == "true":
                continue
            service = labels.get("com.docker.compose.service")
            if not service:
                continue
            if service in by_service:
                raise UpdateError("scaled or duplicate service containers are unsupported")
            by_service[service] = container
        return by_service


    def assert_unchanged(self):
        for path, (content, metadata) in self.inputs.items():
            current, info = snapshot(path)
            if current != content or signature(info) != signature(metadata):
                raise UpdateError("installation files changed concurrently; no configuration was replaced")

    def records(self):
        if not self.state_dir.exists() and not self.state_dir.is_symlink():
            return []
        info = self.state_dir.lstat()
        if not stat.S_ISDIR(info.st_mode) or stat.S_IMODE(info.st_mode) != 0o700 or info.st_uid != os.geteuid():
            raise UpdateError("update state directory must be owned by the SSH operator with mode 0700")
        records = []
        for path in sorted(self.state_dir.glob("*.json")):
            data, metadata = snapshot(path)
            record = load_json(data)
            if (not isinstance(record, dict) or record.get("updateId") != path.stem
                    or not UPDATE_ID.fullmatch(path.stem) or metadata.st_mode & 0o077
                    or metadata.st_uid != os.geteuid()):
                raise UpdateError("invalid or unprotected update record")
            validate_images(record.get("previousImages"), published=False)
            validate_images(record.get("requestedImages"), published=False)
            records.append(record)
        return records

    def save(self, record):
        atomic_write(self.state_dir / (record["updateId"] + ".json"),
                     (json.dumps(record, indent=2, sort_keys=True) + "\n").encode())


def validate_models(before, after, previous, requested):
    for model, images in ((before, previous), (after, requested)):
        services = model.get("services", {})
        for service, image in SERVICES.items():
            if services.get(service, {}).get("image") != images[image]:
                raise UpdateError(f"Compose image wiring is incompatible for {service}")
    scrubbed = []
    for model in (before, after):
        model = copy.deepcopy(model)
        for service in SERVICES:
            model["services"][service]["image"] = "<backend-image>"
        scrubbed.append(model)
    if scrubbed[0] != scrubbed[1]:
        raise UpdateError("image replacement would alter unrelated Compose configuration")


def mismatch(service, container, images, image_ids=None):
    if not healthy(container):
        return True
    config = container.get("Config", {})
    if config.get("Image") != images[SERVICES[service]]:
        return True
    if image_ids and container.get("Image") != image_ids[SERVICES[service]]:
        return True
    return False


def service_order(affected, model, containers):
    ordered, visiting = [], set()

    def visit(service):
        if service in ordered:
            return
        if service in visiting:
            raise UpdateError("cyclic backend service dependencies are unsupported")
        visiting.add(service)
        for dependency, config in model["services"][service].get("depends_on", {}).items():
            if dependency in affected:
                visit(dependency)
            else:
                state = containers.get(dependency, {}).get("State", {})
                if not state.get("Running") or (config.get("condition") == "service_healthy" and not healthy(containers.get(dependency, {}))):
                    raise UpdateError(f"required dependency {dependency} is not ready; infrastructure is never started by this updater")
        visiting.remove(service)
        ordered.append(service)

    for service in sorted(affected):
        visit(service)
    return ordered


def apply_locked(installation, request):
    records = installation.records()
    rollback_id = request.get("rollback")
    if rollback_id:
        selected = next((record for record in records if record["updateId"] == rollback_id), None)
        if selected is None:
            raise UpdateError("rollback update record was not found")
        images = validate_images(selected["previousImages"], published=False)
        revision = selected.get("previousSourceRevision")
    else:
        manifest = validate_manifest(request.get("manifest"))
        images, revision = manifest["images"], manifest["sourceRevision"]
        if "registryPort" in request:
            images = destination_images(images, request["registryPort"])
    proposed, previous = rewrite_images(installation.original, images)
    pending = [record for record in records if record.get("status") in PENDING]
    record = None
    if pending:
        latest = pending[-1]
        if latest["requestedImages"] == images and latest.get("rollbackOf") == rollback_id:
            if previous not in (latest["requestedImages"], latest["previousImages"]):
                raise UpdateError("image pins changed since the interrupted update; reconcile them before retrying")
            record = latest
        elif not rollback_id:
            raise UpdateError(f"unfinished update {latest['updateId']}; retry its manifest or explicitly roll it back")

    installation.run([*installation.docker, "info"], "ordinary Docker access")
    before, after = installation.render(), installation.render(images)
    validate_models(before, after, previous, images)
    containers = installation.inspect()
    installed_ids = {}
    for name in sorted(set(SERVICES.values())):
        result = installation.run([*installation.docker, "image", "inspect", "--format", "{{.Id}}", images[name]],
                                  f"inspect current {name}", optional=True)
        installed_ids[name] = result.strip() if result else None
    affected = {service for service in SERVICES if mismatch(service, containers.get(service, {}), images, installed_ids)}
    for service, name in SERVICES.items():
        if previous[name] != images[name]:
            affected.add(service)
    ordered = service_order(affected, after, containers)
    update_id = record["updateId"] if record else request["updateId"]
    emit(status="preview", updateId=update_id, sourceRevision=revision,
         changes={name: {"before": previous[name], "after": images[name]} for name in images if previous[name] != images[name]},
         affectedServices=ordered, recovering=record is not None)
    if request.get("dryRun"):
        emit(status="dry-run", updateId=update_id)
        return
    installation.assert_unchanged()
    if not affected and proposed == installation.original:
        if record:
            record["status"] = "succeeded"
            installation.save(record)
        if rollback_id:
            for old in pending:
                if old is not record:
                    old.update(status="superseded", supersededBy=update_id)
                    installation.save(old)
        emit(status="current", updateId=record["updateId"] if record else None)
        return

    # Every pull finishes before the journal is prepared and .env is replaced.
    emit(status="pulling", updateId=update_id)
    image_ids = {}
    for name in sorted(set(SERVICES.values())):
        if any(SERVICES[service] == name for service in affected):
            installation.run([*installation.docker, "pull", images[name]], f"pull {name}", timeout=900)
        image_ids[name] = installation.run([*installation.docker, "image", "inspect", "--format", "{{.Id}}", images[name]],
                                            f"inspect {name}").strip()
    installation.assert_unchanged()
    if installation.render(images) != after:
        raise UpdateError("Compose inputs changed while pulling images")

    if record is None:
        installation.state_dir.mkdir(mode=0o700, exist_ok=True)
        installation.records()  # Check directory protection before storing secrets.
        backup = installation.state_dir / (update_id + ".env")
        if backup.exists() or (installation.state_dir / (update_id + ".json")).exists():
            raise UpdateError("update identifier already exists")
        atomic_write(backup, installation.original)
        prior = next((item for item in reversed(records) if item.get("status") == "succeeded"
                      and item["requestedImages"] == previous), {})
        record = {"schemaVersion": 1, "updateId": update_id, "status": "prepared", "rollbackOf": rollback_id,
                  "sourceRevision": revision, "previousSourceRevision": prior.get("sourceRevision"),
                  "previousImages": previous, "requestedImages": images}
        if "registryPort" in request:
            record.update(publishedImages=manifest["images"], registryPort=request["registryPort"])
        installation.save(record)
    try:
        installation.assert_unchanged()
        record.update(status="activating", affectedServices=ordered)
        installation.save(record)
        emit(status="activating", updateId=update_id)
        atomic_write(installation.env_file, proposed, installation.metadata)
        deadline = time.monotonic() + 300
        for service in ordered:
            remaining = int(deadline - time.monotonic())
            if remaining <= 0:
                raise UpdateError("backend health/image verification timed out during activation")
            installation.run([*installation.compose, "up", "-d", "--no-deps", "--no-build", "--pull", "never",
                              "--wait", "--wait-timeout", str(remaining), service],
                             f"activate {service}", timeout=remaining)
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise UpdateError("backend health/image verification timed out")
            running = installation.inspect(timeout=min(60, remaining))
            failed = [service for service in SERVICES if mismatch(service, running.get(service, {}), images, image_ids)]
            if not failed:
                break
            if time.monotonic() >= deadline:
                raise UpdateError("backend health/image verification timed out: " + ", ".join(sorted(failed)))
            time.sleep(min(2, max(0, deadline - time.monotonic())))
        record.update(status="succeeded", verifiedServices=sorted(SERVICES))
        record.pop("error", None)
        installation.save(record)
        if rollback_id:
            for old in pending:
                if old["updateId"] != update_id:
                    old.update(status="superseded", supersededBy=update_id)
                    installation.save(old)
        emit(status="succeeded", updateId=update_id, sourceRevision=revision)
    except BaseException as error:
        record.update(status="failed", error=str(error) if isinstance(error, UpdateError) else "activation interrupted or failed")
        try:
            installation.save(record)
        except OSError:
            pass
        emit(status="failed", updateId=update_id, error=record["error"])
        raise


def execute(request, commands=None):
    if not isinstance(request, dict) or not UPDATE_ID.fullmatch(str(request.get("updateId", ""))):
        raise UpdateError("invalid update identifier")
    if request.get("rollback") and not UPDATE_ID.fullmatch(str(request["rollback"])):
        raise UpdateError("invalid rollback identifier")
    if not request.get("rollback"):
        manifest = validate_manifest(request.get("manifest"))
        if "registryPort" in request:
            destination_images(manifest["images"], request["registryPort"])
    elif "registryPort" in request:
        raise UpdateError("rollback uses recorded image references; do not specify a registry port")
    target = request.get("target", {})
    if target.get("scenario") not in SCENARIOS or not Path(target.get("deploymentDirectory", "")).is_absolute():
        raise UpdateError("invalid installation target")
    directory = Path(target["deploymentDirectory"]) / target["scenario"]
    fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        try:
            # Lock the existing directory inode: even dry-run creates no lock file.
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as error:
            raise UpdateError("another image update holds the installation lock") from error
        installation = Installation(target, commands or Commands())
        apply_locked(installation, request)
    finally:
        os.close(fd)


def entry(request):
    signal.signal(signal.SIGHUP, signal.SIG_IGN)
    try:
        execute(request)
        return 0
    except UpdateError as error:
        emit(status="error", error=str(error))
    except (OSError, ValueError, KeyError, TypeError, KeyboardInterrupt):
        emit(status="error", error="remote update could not complete; inspect the server update record")
    return 1
