#!/usr/bin/env python3
"""Keep the editor container separate from the two Docker daemons."""

import json
from pathlib import Path


root = Path(__file__).resolve().parents[2]
config = json.loads((root / ".devcontainer/devcontainer.json").read_text())

assert config["remoteUser"] != "root"
assert "openai.chatgpt" in config["customizations"]["vscode"]["extensions"]
assert not any(key in config for key in ("runArgs", "mounts", "dockerComposeFile", "privileged"))
assert "docker.sock" not in json.dumps(config)

print("Dev Container keeps Docker daemons on the Linux VM host")
