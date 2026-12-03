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

Only `internal-ca.crt` and the relevant service's own `.crt`/`.key` pair are private-credential runtime mounts. Connect additionally receives the public `traefik-client.crt` fingerprint anchor, never its key. Move `authority/` to offline storage after issuance; it must never be mounted into a service or Traefik container.

The home scenario additionally requires:

```text
certs/public/
  openparrot-home-ca.crt
  openparrot-home.crt
  openparrot-home.key
```

CSR, serial, and OpenSSL configuration files may also be present. They belong in the protected backup set but are not mounted as runtime credentials.

The Home CA signer and serial belong under `certs/offline/home-ingress/`, mode 0700 with a mode-0600 key, never inside the `certs/public` Traefik mount. `init` relocates a legacy public-directory signer without changing the trusted CA or ingress certificate; an existing different offline signer is rejected. Offline authority is excluded from normal Restic recovery sets and needs separate protected retention.
