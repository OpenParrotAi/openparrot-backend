# Security egress live acceptance fixture

This fixture runs the real `OpenParrot.Egress` image against deterministic targets. It checks named-service JWT/mTLS, provider requests, DNS, redirects, response limits, network separation and broker-down behavior. MCP discovery, approval and revocation are tested separately in the backend suite.

Docker with Compose/Buildx, OpenSSL and `xxd` are required. From the repository root, validate the configuration and run the fixture:

```bash
make -C testing security-egress-config
make -C testing security-egress
```

Fish:

```fish
make -C testing security-egress-config
make -C testing security-egress
```

The run creates temporary certificates, builds Egress, starts the isolated topology, executes the assertions, stops Egress and checks that no direct network fallback becomes available. It removes its containers, locally built fixture images, networks, volumes and certificates afterwards. No host ports are published. Set `KEEP_STACK=1` to retain a failed run; the command prints its cleanup instructions.

`security-egress-egress-only` remains an alias for the same checks.

## Topology

- `openparrotai-egress` joins its internal control network and the fixture's
  public/private upstream networks. Its control API uses the generated mesh CA,
  named service leaf certificates, and signed service JWTs.
- `settings-fixture` is control-only and returns one atomic, origin-bound
  OpenAI runtime connection. It also counts unexpected Docker-DNS access.
- `upstream-fixture` serves HTTP, ephemeral TLS, request counters, redirects,
  slow and oversized bodies, and an authoritative TTL-zero DNS server.
- `route-network-probe` and `settings-network-probe` join only the internal
  control network. They assert that neither a target on the upstream bridge nor
  an Internet address is directly reachable.
- `acceptance` is a test-only observer on the control and fixture networks. It
  uses ephemeral Route/Settings leaf certificates and test JWTs; it carries no
  production credential.

The controlled DNS cases include public, RFC1918, loopback, link-local metadata,
mixed public/loopback answers, Docker-DNS, and a rebind name. The rebind name
returns a public address for the first hop; the HTTP handler arms it so every
subsequent lookup returns a private address with TTL zero.

## Assertions

The live run proves:

- an exactly allowlisted private TLS provider succeeds with the mounted CA;
- Egress rejects the legacy wildcard caller, wrong service role, and
  certificate/JWT identity mismatch;
- a secret-free completion obtains one atomic connection from Settings;
- credentialed HTTP and a non-allowlisted credentialed origin fail before any
  target request or credential hit;
- public HTTP and HTTPS `web_fetch` succeed without credentials;
- private, loopback, metadata, mixed-answer, and Docker-DNS targets are denied;
- redirects revalidate each hop, cap at five, reject private/metadata/Docker
  targets, and reject HTTPS downgrade;
- a TTL-zero public-to-private DNS rebind is re-resolved and denied;
- successful declared, streamed and decompressed bodies retain exactly the bounded
  prefix with `truncated=true`; excessive headers and timeouts fail closed;
- Route/Settings topology has no direct upstream route, including after Egress
  is stopped, so broker outage cannot fall back to direct egress.

All sensitive-target checks inspect request counters, and credentialed
rejections additionally require zero credential hits. Failure responses are
checked for the provider key, target host, and target path.

The legacy internal test key exists only for a negative assertion and receives HTTP 403. All successful control calls use matching named-service JWT and mTLS identities.

The fixture gives only its temporary Egress leaf key to runtime UID 10001 with mode 0600. The isolated provisioning helper has no network, a read-only root filesystem and only the ownership/mode capabilities needed for that one file. Production certificates are never mounted in this fixture.

Settings and the fake Identity endpoint use distinct DNS origins so the internal authorization handler can select one audience without ambiguity. Public fixture certificates are readable; private keys remain restricted.

The fake HTTP server accepts bounded chunked JSON used by .NET token requests as well as Content-Length bodies; malformed, ambiguous and oversized framing is rejected. Eight focused Python tests cover this fixture boundary.
