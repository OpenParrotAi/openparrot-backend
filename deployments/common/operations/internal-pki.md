# Internal PKI Reference

The home and cloud scenarios use a private CA for mutually authenticated TLS between Traefik and the backend services. `./openparrot <scenario> init` invokes `common/scripts/generate-internal-pki.sh` and writes the result to `<scenario>/certs`.

The generator creates an EC P-256 CA, 90-day service certificates for Connect, Route, Session, Settings, Identity, Monitor, Egress, and Workspace, and a 90-day Traefik client certificate. The service SANs match their Compose DNS names. Private keys are mode `600`; certificates are mode `644`. CA signing material is written under `certs/authority/`, which is never mounted into a container. Move that directory to offline, access-controlled storage immediately after initialization; keep `internal-ca.crt` in the scenario directory.

At runtime, Compose mounts the public CA plus only the current container's leaf certificate and private key. Connect also receives the public `traefik-client.crt` as the exact fingerprint anchor for ingress mTLS; it does not receive Traefik's private key. Traefik receives only its client pair (and the separate public-ingress pair in the home scenario). Do not replace these file mounts with a mount of the complete `certs/` directory.

Initialization never overwrites or rotates an existing CA. Renew leaves before their 90-day expiry using the offline CA. Rotate the internal PKI only as a controlled maintenance operation: stop the stack, back up the complete old certificate set, generate the complete replacement set together, verify every certificate, and restart all services together. Mixing certificates from two internal CAs prevents the stack from starting. Deployments created by an older release that still have `certs/internal-ca.key` must move that key offline before starting the stack.

### Add Egress leaves to an existing installation

An existing CA is never silently modified by `init`. During a maintenance
window, restore the matching offline CA key to
`<scenario>/certs/authority/internal-ca.key`, then run:

```bash
./openparrot <scenario> pki-issue
./openparrot <scenario> validate
```

Fish:

```fish
./openparrot <scenario> pki-issue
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
openssl verify -CAfile <scenario>/certs/internal-ca.crt <scenario>/certs/identity.crt
openssl x509 -in <scenario>/certs/identity.crt -noout -subject -issuer -dates -ext subjectAltName
```

Fish:

```fish
openssl verify -CAfile <scenario>/certs/internal-ca.crt <scenario>/certs/identity.crt
openssl x509 -in <scenario>/certs/identity.crt -noout -subject -issuer -dates -ext subjectAltName
```

The home public-ingress certificate is a separate hierarchy under `home/certs/public`; client devices must never trust the internal mesh CA.
