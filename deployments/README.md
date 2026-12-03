# OpenParrotAI deployment bundle

Start with the [build, image transfer and update overview](../docs/deployment/backend-delivery.md). Its decision diagrams lead to the appropriate tool; the guided assistant is the standard route for supported updates of existing installations.

For test-phase transfer of published backend images with their digests through
SSH, see [image transfer](common/operations/image-transfer.md). Activation is manual.

## Version 1.0 deployment and upgrade

Only the ordinary Docker Engine and Compose are required. Egress remains required for MCP and built-in network integrations.

Update the complete deployment bundle and backend images before the app. Run `init`, `provision-permissions`, `validate`, `pull`, and `up` as described below. Do not use `down -v` during an upgrade; preserve existing data and volumes.

If host autostart was configured, rerun the privileged host installer from the updated bundle with the same root, operator and scenario. See [host autostart](common/operations/host-autostart.md).

The image-only remote updater requires the updated Compose bundle first. MCP transport and approval restrictions remain unchanged.

Use the release-matched bundle from [GitHub Releases](https://github.com/OpenParrotAi/openparrot-backend/releases).
The public default is `home`, which disables the private website. See
[home/step-by-step.md](home/step-by-step.md) for setup, users, secrets, TLS and
runtime permission initialization. Public backend images require no registry login.
The Traefik gateway also uses our public, digest-pinned Scratch image on GHCR; no registry login is needed.

For an existing installation, inspect the current published release before
changing anything:

```bash
./openparrot home update --check
./openparrot home update --check --details
```

Fish:

```fish
bash -c './openparrot home update --check
./openparrot home update --check --details'
```

See [guided deployment updates](common/operations/guided-updates.md) for the
approval, verified-backup, rollback and fresh-install workflow.
The [`openparrot` deployment tool guide](common/operations/openparrot-cli.md)
documents every command with operational use cases and examples.

Run `provision-permissions` on each target host before `validate` to set
`OPENPARROT_DOCKER_SOCKET_GID` in `home/.env` automatically.

```bash
./openparrot home init
# Configure home/.env as described in the home guide.
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up
./openparrot home smoke --health-only
```

Fish:

```fish
./openparrot home init
# Configure home/.env as described in the home guide.
sudo ./openparrot home provision-permissions
./openparrot home validate
./openparrot home pull
./openparrot home up
./openparrot home smoke --health-only
```



Use a verified release bundle: its lock and all four scenario defaults contain the same nine GHCR digests. If a source checkout contains placeholders or no lock, use the references from the matching bundle. Cloud scenarios additionally need your own website image; start with `home`.
