# Linux host startup

Version 1.0 starts the Compose stack with the ordinary Docker Engine. Linux, systemd, Python 3 and Docker Compose with `--wait` are required. Prepare the configuration, permissions, certificates and images using the scenario guide first. The bootstrap never builds or pulls images at boot.

## Install or update

From the backend checkout, for the source stack (Bash and Fish):

```sh
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml build
sudo python3 deployments/common/scripts/openparrot-host.py install --root . --operator "$USER" --scenario source
```

Fish:

```fish
bash -c 'sudo python3 deployments/common/scripts/openparrot-host.py install --root . --operator "$USER" --scenario source'
```

From an extracted deployment bundle, after explicitly pulling the release images:

```sh
sudo python3 common/scripts/openparrot-host.py install --root . --operator "$USER" --scenario home
```

Fish:

```fish
bash -c 'sudo python3 common/scripts/openparrot-host.py install --root . --operator "$USER" --scenario home'
```

Replace `home` with `local-images`, `cloud-cloudflare` or `cloud-namecheap` as
appropriate. The operator needs ordinary Docker access. One stack can be
registered per host, matching the fixed container names. Registration stores
`/etc/openparrot/host.json` and installs root-owned helpers under
`/usr/local/libexec/openparrot`. Compose runs as the registered operator; dotenv
files are never sourced as root.

The installer records a checksum for each generated unit in the registration.
Guided updates compare the installed helper with the target bundle and check
the stack unit against its recorded checksum. Older registrations need a
one-time refresh to establish this baseline. Review any local unit changes
before running the suggested installer command from the updated bundle.
Use the same root, operator and scenario. Installation restarts the stack with
the prepared images and preserves existing data and volumes.

## Start, stop and inspect

These commands work in Bash and Fish:

```sh
sudo systemctl start openparrot-stack.service
systemctl status openparrot-stack.service --no-pager
journalctl -u openparrot-stack.service -b --no-pager
sudo systemctl stop openparrot-stack.service
```

Fish:

```fish
bash -c 'sudo systemctl start openparrot-stack.service
systemctl status openparrot-stack.service --no-pager
journalctl -u openparrot-stack.service -b --no-pager
sudo systemctl stop openparrot-stack.service'
```

Stopping preserves containers and volumes. To prevent startup on the next boot:

```sh
sudo systemctl disable --now openparrot-stack.service
```

Fish:

```fish
bash -c 'sudo systemctl disable --now openparrot-stack.service'
```

To enable startup again:

```sh
sudo systemctl enable --now openparrot-stack.service
```

Fish:

```fish
bash -c 'sudo systemctl enable --now openparrot-stack.service'
```

For updates, stop the stack, explicitly build or pull the desired images, then
start it. Rerun installation when changing the registered configuration. Compose
waits for service health; inspect the journal and service logs if startup fails.
Egress remains part of the stack for MCP, providers and built-in network tools.

Test boot, Docker restart, stop and disable behavior on a disposable Linux host
before rollout. Automated contract tests do not replace that host-level check.
