# App and backend compatibility

Connect exposes `GET /api/client-compatibility` without authentication. Its response contains `schemaVersion`, the running `backendVersion`, `apiContract`, and `minimumAppVersion`. Release metadata in `release.json` is synchronized into the backend assembly, so the endpoint describes the deployed binary rather than a separately configured value.

The OpenParrotAI app sends `X-OpenParrot-App-Version` and the comma-separated `X-OpenParrot-Api-Contracts` header on backend requests. Connect permits requests when the current contract is present and the app version meets the minimum. It returns `409 client_incompatible` before endpoint execution otherwise. Requests with only one header or malformed values return `400 invalid_client_version`. Clients that send neither header remain allowed during the migration period.

The compatibility endpoint and `/api/auth/logout` are exempt from compatibility rejection. Authentication and authorization requirements on all other routes are unchanged.

Operators should publish compatible app packages and their release catalog before increasing `apiContract` or `minimumAppVersion` in a backend release. A new contract is required for an incompatible app-facing API change. Backward-compatible backend changes keep the existing contract.
