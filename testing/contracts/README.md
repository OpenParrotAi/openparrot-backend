# OpenAPI coverage policy

`coverage-policy.json` acknowledges the exact committed API contracts and
defines implemented generated-test profiles. Case metadata supplies explicit
journey coverage. `exclusions.json` is reserved for reviewed exceptions.

Run:

```bash
make -C testing coverage
```

Fish:

```fish
make -C testing coverage
```

The normal check fails when an OpenAPI document changes or case metadata names
an unknown operation. Strict mode also fails while any operation remains
classified as `planned`:

```bash
make -C testing coverage-strict
```

Fish:

```fish
make -C testing coverage-strict
```

When an OpenAPI snapshot changes:

1. Review the operation and schema diff.
2. Add or update explicit Hurl journeys where required.
3. Confirm whether a generated profile covers the operation safely.
4. Update the corresponding SHA-256 only as part of that review.

An exclusion must contain:

```json
{
  "operation": "Connect:GET /api/streams/runs/{runId}",
  "reason": "Streaming responses do not terminate like request-response contracts.",
  "owner": "platform",
  "expires": "2026-12-31"
}
```

Expired exclusions fail the check.
