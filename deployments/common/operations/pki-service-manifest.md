# PKI File Manifest

Every secure scenario requires:

```text
certs/
  internal-ca.crt
  connect.crt
  connect.key
  route.crt
  route.key
  session.crt
  session.key
  settings.crt
  settings.key
  identity.crt
  identity.key
  monitor.crt
  monitor.key
  workspace.crt
  workspace.key
  egress.crt
  egress.key
  traefik-client.crt
  traefik-client.key
```

The generator additionally emits signing material that is not required at runtime:

```text
certs/
  authority/
    internal-ca.key
    internal-ca.srl
    *.csr
```

The host mounts only `certs/live/<service>` read-only at `/mesh` for each service. The relative link `current` selects a complete generation. The leaf pair uses hard links to the scenario files. Each `trust.pem` starts with the public root and optionally includes the public intermediate. Connect also receives the public Traefik certificate. Monitor receives expiration dates in `expiry.json`. Traefik watches the versioned file paths in its dynamic configuration.

The optional two-year issuer uses `certs/intermediate.crt` and `certs/online/intermediate.key`. Keep the latter at mode 0600 in a private directory. Neither the online issuer key nor the offline root key belongs in a mount. See [renewal and recovery](internal-pki.md).

The home scenario additionally requires:

```text
certs/public/
  openparrot-home-ca.crt
  openparrot-home.crt
  openparrot-home.key
```

CSR, serial, and OpenSSL configuration files may also be present. They belong in the protected backup set but are not mounted as runtime credentials.

The Home CA signer and serial belong under `certs/offline/home-ingress/`, mode 0700 with a mode-0600 key, never inside the `certs/public` Traefik mount. `init` relocates a legacy public-directory signer without changing the trusted CA or ingress certificate; an existing different offline signer is rejected. Offline authority is excluded from normal Restic recovery sets and needs separate protected retention.
