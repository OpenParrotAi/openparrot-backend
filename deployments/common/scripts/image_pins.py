"""Pure image-lock validation and lossless dotenv image replacement."""

from __future__ import annotations

import json
import os
import re


IMAGE_NAMES = (
    "connect", "workspace", "route", "session", "settings", "identity",
    "egress", "monitor", "monitor-socket-proxy",
)
SCENARIOS = ("local-images", "home", "cloud-cloudflare", "cloud-namecheap")
REGISTRY_PREFIX = os.environ.get("OPENPARROT_IMAGE_REGISTRY_PREFIX", "ghcr.io/openparrotai/openparrot-")
PIN = re.compile(r"[A-Za-z0-9][A-Za-z0-9._:/-]*@sha256:[0-9a-f]{64}")


class UpdateError(Exception):
    """A safe-to-display error; never include dotenv or subprocess output."""


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise UpdateError("JSON contains a duplicate key")
        result[key] = value
    return result


def load_json(data):
    try:
        return json.loads(data, object_pairs_hook=unique_object)
    except (ValueError, UnicodeError) as error:
        raise UpdateError("invalid JSON document") from error


def validate_images(images, *, published=True):
    if not isinstance(images, dict) or set(images) != set(IMAGE_NAMES):
        raise UpdateError("image lock must contain exactly the 9 backend images")
    for name, reference in images.items():
        if not isinstance(reference, str) or not PIN.fullmatch(reference):
            raise UpdateError(f"invalid immutable image reference for {name}")
        if published and not reference.startswith(REGISTRY_PREFIX + name + "@sha256:"):
            raise UpdateError(f"unexpected registry or image repository for {name}")
    return dict(sorted(images.items()))


def validate_manifest(manifest):
    if not isinstance(manifest, dict) or type(manifest.get("schemaVersion")) is not int or manifest["schemaVersion"] != 1:
        raise UpdateError("unsupported backend image manifest schema")
    revision = manifest.get("sourceRevision")
    if not isinstance(revision, str) or not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise UpdateError("manifest sourceRevision must be a full lowercase Git SHA")
    result = {"schemaVersion": 1, "sourceRevision": revision,
              "images": validate_images(manifest.get("images"))}
    for key, pattern in (("releaseVersion", r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"),
                         ("mergeRevision", r"[0-9a-f]{40}")):
        if key in manifest:
            value = manifest[key]
            if not isinstance(value, str) or not re.fullmatch(pattern, value):
                raise UpdateError(f"invalid manifest {key}")
            result[key] = value
    return result


def destination_images(images, registry_port):
    """Derive loopback references from published pins, never from supplied mappings."""
    if type(registry_port) is not int or not 1024 <= registry_port <= 65535:
        raise UpdateError("registry port must be an integer between 1024 and 65535")
    return {name: f"localhost:{registry_port}/openparrot-{name}@{reference.split('@')[1]}"
            for name, reference in validate_images(images).items()}


def image_key(name):
    return "OPENPARROT_" + name.upper().replace("-", "_") + "_IMAGE"


def assignment(content, key):
    encoded = key.encode("ascii")
    pattern = re.compile(
        rb"^(" + encoded + rb"=[ \t]*)(['\"]?)([^\s'\"#]+)\2([ \t]*(?:#[^\r\n]*)?\r?)$",
        re.MULTILINE,
    )
    matches = list(pattern.finditer(content))
    if len(re.findall(rb"^" + encoded + rb"=", content, re.MULTILINE)) != 1 or len(matches) != 1:
        raise UpdateError(f"expected exactly one valid {key} assignment")
    try:
        value = matches[0][3].decode("ascii")
    except UnicodeError as error:
        raise UpdateError(f"invalid value for {key}") from error
    return pattern, value


def rewrite_images(content, images, *, validate_previous=True):
    previous = {}
    for name, reference in images.items():
        pattern, previous[name] = assignment(content, image_key(name))
        content = pattern.sub(
            lambda match: match[1] + match[2] + reference.encode("ascii") + match[2] + match[4], content
        )
    if validate_previous:
        validate_images(previous, published=False)
    return content, dict(sorted(previous.items()))
