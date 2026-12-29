# Internal PKI Reference

All four deployment scenarios use private certificates to authenticate services to each other (mTLS). These certificates are separate from public HTTPS, DNS and the Home ingress CA. The deployment bundle requires Python 3.10 or later, OpenSSL 3 and a local Linux filesystem that supports hard links, directory links and file locking.

`init` keeps the existing CA. On first installation it generates an EC P-256 root CA valid for 3,650 days, eight service pairs and one Traefik client pair. Each pair lasts 90 days. The root key belongs in protected offline storage. Only its public certificate stays in `certs/internal-ca.crt`.

## Enable automatic renewal

Use the matching deployment bundle and backend images. Allow one maintenance window for the new mounts and the initial change of issuer. Use the same account that owns the deployment and its `.env` file. Replace `cloud-namecheap` with `home`, `cloud-cloudflare` or `local-images` as needed.

1. Check the system clock and your recovery backup. An expired service certificate can prevent the normal backup command from running. In that case use a verified existing recovery set or a protected offline snapshot. Never remove the certificate directory or use `down -v`.
2. Run `./openparrot cloud-namecheap pki-status` to see the expiration dates in UTC. Stop the stack with `./openparrot cloud-namecheap down`.
3. Temporarily restore the matching root key to `cloud-namecheap/certs/authority/internal-ca.key`. Use mode 0700 for the directory and 0600 for the key. Run `./openparrot cloud-namecheap init` on upgrade to prepare the mounts. Run `./openparrot cloud-namecheap pki-setup`. This replaces all nine service pairs and creates a 730-day intermediate CA that cannot issue further CAs. It also works when a service certificate has already expired. The root must have more than 730 days left.
4. Move the entire `cloud-namecheap/certs/authority` directory back to protected offline storage. Keep the new `certs/online/intermediate.key` on the host. Anyone with this key can impersonate services, so protect the deployment account as a signing authority. Keep a separate encrypted recovery copy of the issuer key and `intermediate.crt`. Normal Restic backups exclude the signing directories, staging files and local recovery directories.
5. Run `sudo ./openparrot cloud-namecheap provision-permissions`, then `./openparrot cloud-namecheap validate`. Pull the matching images with `./openparrot cloud-namecheap pull` if needed. Run `./openparrot cloud-namecheap up --wait --wait-timeout 300`, then `./openparrot cloud-namecheap smoke --health-only`. Stop on any error.
6. Run `sudo ./openparrot cloud-namecheap pki-auto-renew enable`. Check the first run with `sudo systemctl start openparrot-pki-cloud-namecheap.service` and `journalctl -u openparrot-pki-cloud-namecheap.service`. Use `systemctl list-timers openparrot-pki-cloud-namecheap.timer` to see the next check.

The systemd timer checks daily at 03:00 host time and catches up after downtime. It runs under the UID that owns the deployment environment with supplementary group 10001 and needs Docker access. Keep the bundle in the same trusted path. A root-operated installation requires a protected root-owned path. Use `sudo ./openparrot cloud-namecheap pki-auto-renew disable` before moving the installation, changing the CA, restoring a backup or doing maintenance. Disabling the timer leaves the issuer in place.

## Check expiry and recover from failures

- `pki-renew` replaces all nine keys and certificates when any service has at most 30 days left. `pki-renew --force` renews early. Without an intermediate, manual renewal needs the matching offline root temporarily restored. The scheduled job always requires the intermediate and refuses an online root. The command leaves stopped stacks stopped. Run `provision-permissions` before startup. For live manual renewal the operator needs group 10001 or root privileges and ownership of the installation.
- `validate` reports approaching expiry. The Monitor service's internal `/healthz` response includes `certificates` with the earliest expiry, issuer expiry and status. Service warnings escalate at 14 and 7 days. CA warnings start at 90 days. Monitor the systemd journal and failed units with your host alerting system. No external notification destination is configured.
- Before a change, the CLI checks the signing key, chain, client and server purposes, DNS identities and key pairs. It keeps the old credentials in a protected `certs/previous-*` directory. Archive or remove these private backups securely once the new set has been accepted.
- During routine renewal a running stack stays up. Each service switches to a complete pair on new connections. Old connections may finish while the previous certificate is still valid. The command checks each backend using its new public key and probes ingress. A failed check restores the previous set. An already expired set cannot restore service. For expired certificates, stop the stack and renew before starting again.
- If a power loss interrupts publication, disable the timer, stop the stack, run `./openparrot cloud-namecheap pki-recover` and inspect `pki-status`. Resolve the original failure, renew if necessary and repeat step 5. Keep the recovery directory and the original deployment together until recovery finishes.
- Repeat setup with the offline root before the intermediate has fewer than 90 days left. For full root rotation, first disable the timer, stop the stack and archive `certs/online` and `certs/intermediate.crt` together offline. Follow the [rotation procedure](openparrot-cli.md) and repeat setup with the new root. Replace the root if an issuer is compromised.

### Add Egress leaves to an existing installation

This procedure applies to an existing root-only installation. During a maintenance
window, restore the matching offline CA key to
`<scenario>/certs/authority/internal-ca.key`, then run:

```bash
./openparrot <scenario> pki-issue
sudo ./openparrot <scenario> provision-permissions
./openparrot <scenario> validate
```

Fish:

```fish
./openparrot <scenario> pki-issue
sudo ./openparrot <scenario> provision-permissions
./openparrot <scenario> validate
```

`pki-issue` is idempotent: it verifies and preserves complete existing
`egress` pairs. New pairs are verified under the protected
`certs/authority/leaf-staging` directory before either runtime file is
published. If publication is interrupted, a rerun resumes only when the
surviving runtime file matches that owned staging pair. An incomplete pair
without owned staging, a staging-manifest mismatch, or any invalid pair is
refused. Move `certs/authority` offline again before starting the stack. If the
matching CA key is unavailable, rotate the whole mesh in a planned maintenance
window; never copy or rename another service's leaf.

For immediate leaf revocation before replacement, set `OPENPARROT_SECURITY_INTERNAL_MESH_REVOKED_CERTIFICATE_THUMBPRINTS` to a comma-separated list of SHA-256 certificate thumbprints on every backend, then restart the services. This denylist is a containment control, not a substitute for rotating a compromised CA.

Verify a certificate manually with:

```bash
openssl verify -CAfile <scenario>/certs/live/identity/current/trust.pem <scenario>/certs/identity.crt
openssl x509 -in <scenario>/certs/identity.crt -noout -subject -issuer -dates -ext subjectAltName
```

Fish:

```fish
openssl verify -CAfile <scenario>/certs/live/identity/current/trust.pem <scenario>/certs/identity.crt
openssl x509 -in <scenario>/certs/identity.crt -noout -subject -issuer -dates -ext subjectAltName
```

The home public-ingress certificate is a separate hierarchy under `home/certs/public`; client devices must never trust the internal mesh CA.
