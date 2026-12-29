# Public cloud deployment

Cloudflare and Namecheap deployments use the same hardened Compose stack,
internal PKI, ordinary Docker Engine, deployment tool, and operational lifecycle. Choose
one DNS provider and keep its scenario name for the lifetime of the installation.

| DNS provider | Scenario | Provider-specific values |
|---|---|---|
| Cloudflare | `cloud-cloudflare` | `CLOUDFLARE_DNS_API_TOKEN` scoped to the selected zone |
| Namecheap | `cloud-namecheap` | `NAMECHEAP_API_USER`, `NAMECHEAP_API_KEY`, and the allowlisted server IP |

The shared process is:

```bash
./openparrot <scenario> init
# Edit <scenario>/.env: hostnames, ACME email, provider credentials,
# bootstrap administrator, and every immutable release image reference.
sudo ./openparrot <scenario> provision-permissions
./openparrot <scenario> validate
./openparrot <scenario> pull
./openparrot <scenario> up --wait --wait-timeout 300
./openparrot <scenario> status
./openparrot <scenario> smoke --health-only
```

Fish:

```fish
./openparrot <scenario> init
# Edit <scenario>/.env: hostnames, ACME email, provider credentials,
# bootstrap administrator, and every immutable release image reference.
sudo ./openparrot <scenario> provision-permissions
./openparrot <scenario> validate
./openparrot <scenario> pull
./openparrot <scenario> up --wait --wait-timeout 300
./openparrot <scenario> status
./openparrot <scenario> smoke --health-only
```

The startup check expects HTTP 200 from `/healthz`. Once you have assigned a
chat agent to an active user, [test message access](../../deployments/common/operations/openparrot-cli.md#test-message-access)
with that user's credentials.

Follow the provider-specific package guide for the exact environment values:
[Cloudflare](../../deployments/cloud-cloudflare/step-by-step.md) or
[Namecheap](../../deployments/cloud-namecheap/step-by-step.md). The complete
[openparrot CLI guide](../../deployments/common/operations/openparrot-cli.md)
covers runtime provisioning, backups, updates, and recovery.

[Installation checks and recovery](../../deployments/common/operations/cloud-installation.md) explain ordinary Docker setup, SCP image imports, Website tags and automatic ACME permissions.
