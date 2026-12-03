"""Deliver a sealed staging release. The annotated seal is protected by the v* tag rule."""
import base64
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

from release import deliver_github_release, digest, download_github_asset, request


def seal_assets(repository, tag, head, directory):
    ref = "/repos/" + repository + "/git"
    name = tag + "-candidate-seal"
    checksum = digest(directory / "SHA256SUMS")
    existing = request("GET", ref + "/ref/tags/" + name)
    if existing is None:
        obj = request("POST", ref + "/tags", {"tag": name, "message": checksum,
                      "object": head, "type": "commit"})
        request("POST", ref + "/refs", {"ref": "refs/tags/" + name, "sha": obj["sha"]})
    if read_seal(repository, tag) != (head, checksum):
        raise ValueError("Candidate seal differs from the approved version")


def read_seal(repository, tag):
    prefix = "/repos/" + repository + "/git"
    name = tag + "-candidate-seal"
    ref = request("GET", prefix + "/ref/tags/" + name)
    if not ref or ref["object"]["type"] != "tag":
        raise ValueError("Missing protected candidate seal")
    seal = request("GET", prefix + "/tags/" + ref["object"]["sha"])
    head, checksum = seal["object"]["sha"], seal["message"].strip()
    if (seal["tag"] != name or seal["object"]["type"] != "commit"
            or not re.fullmatch("[a-f0-9]{40}", head) or not re.fullmatch("[a-f0-9]{64}", checksum)):
        raise ValueError("Invalid candidate seal")
    return head, checksum


def verify_files(directory, checksum):
    sums = directory / "SHA256SUMS"
    if digest(sums) != checksum:
        raise ValueError("Release checksums differ from the protected seal")
    expected = {}
    for line in sums.read_text().splitlines():
        match = re.fullmatch(r"([0-9a-f]{64})  ([A-Za-z0-9][A-Za-z0-9._-]*)", line)
        if not match or match[2] in expected or match[2] == "SHA256SUMS":
            raise ValueError("Invalid checksum inventory")
        expected[match[2]] = match[1]
    actual = {p.name: digest(p) for p in directory.iterdir() if p.name != "SHA256SUMS"}
    if not expected or expected != actual:
        raise ValueError("Release attachments differ from the tested candidate")


def github_git(token):
    header = base64.b64encode(("x-access-token:" + token).encode()).decode()
    return {**os.environ, "GIT_TERMINAL_PROMPT": "0", "GIT_CONFIG_COUNT": "1",
            "GIT_CONFIG_KEY_0": "http.https://github.com/.extraheader",
            "GIT_CONFIG_VALUE_0": "Authorization: Basic " + header}


def push_source(product, head, tag, sha):
    subprocess.run(["git", "push", "--atomic", "https://github.com/" + product + ".git",
                    head + ":refs/heads/main", sha + ":refs/tags/" + tag],
                   env=github_git(os.environ["GH_TOKEN"]), check=True)


def publish(directory):
    metadata = json.loads(Path("release.json").read_text())
    product, version = metadata["repository"], metadata["version"]
    tag = "v" + version
    staging = product + "-staging"
    if product not in ("OpenParrotAi/openparrot-apps", "OpenParrotAi/openparrot-backend"):
        raise ValueError("Unknown product")
    event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())
    if (os.environ["GITHUB_EVENT_NAME"] != "release" or event["action"] != "published"
            or event["repository"]["full_name"] != staging or event["repository"]["private"] is not True
            or event["release"]["tag_name"] != tag or event["release"]["draft"]):
        raise ValueError("Only publishing the matching private release authorizes delivery")
    public_token = os.environ["GH_TOKEN"]
    os.environ["GH_TOKEN"] = os.environ["STAGING_READ_TOKEN"]
    prefix = "/repos/" + staging
    sha = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    source = request("GET", prefix + "/git/ref/tags/" + tag)
    if source["object"]["type"] != "commit" or source["object"]["sha"] != sha:
        raise ValueError("Staging release tag differs from checkout")
    head, checksum = read_seal(staging, tag)
    if head != sha:
        if product != "OpenParrotAi/openparrot-backend":
            raise ValueError("Unexpected staging main commit")
        from public_image_pins import verify_pin_commit
        verify_pin_commit(".", head, sha)
    release = request("GET", prefix + "/releases/" + str(int(event["release"]["id"])))
    if release["draft"] or release["tag_name"] != tag:
        raise ValueError("Staging release changed during approval")
    page = 1
    while True:
        assets = request("GET", prefix + f'/releases/{release["id"]}/assets?per_page=100&page={page}')
        if not assets:
            break
        for asset in assets:
            if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]*", asset["name"]):
                raise ValueError("Invalid attachment name")
            download_github_asset(staging, asset["id"], directory / asset["name"], asset["size"])
        page += 1
    verify_files(directory, checksum)
    os.environ["GH_TOKEN"] = public_token
    destination = request("GET", "/repos/" + product)
    if destination["full_name"] != product or destination["private"] or destination["archived"]:
        raise ValueError("Public repository identity differs")
    if product == "OpenParrotAi/openparrot-backend":
        from image_handoff import copy_images
        copy_images(directory, version, private=False)
    push_source(product, head, tag, sha)
    deliver_github_release(request, download_github_asset, sha, version,
                           event["release"]["body"] or "", directory)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as temporary:
        publish(Path(temporary))
