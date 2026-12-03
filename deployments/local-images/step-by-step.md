# Local Deployment From Published Images

This scenario is for evaluating OpenParrot without a source checkout. It exposes HTTP only on `127.0.0.1:8080`; its backend mesh uses HTTPS/mTLS. Do not use the loopback ingress as a remote or production deployment.

Public backend release images can be pulled without a registry login. If you explicitly configure a private registry, sign in to it with `docker login REGISTRY_HOST` before pulling.

1. Initialize runtime files and generated secrets:

   ```bash
   ./openparrot local-images init
   ```

   Fish:

   ```fish
   ./openparrot local-images init
   ```

2. Edit `local-images/.env`:

   - Set `OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL`; optionally change the loopback port or replace the generated integration subject/agent binding. Do not enable the legacy internal API-key mode.
   - Replace every first-party `OPENPARROT_*_IMAGE` placeholder, with its complete immutable `name@sha256:<digest>` reference from the matching verified release bundle. Do not use a tag or a digest from another release.
3. Validate, pull, and start:

   ```bash
   ./openparrot local-images validate
   ./openparrot local-images pull
   ./openparrot local-images up
   ./openparrot local-images status
   ```

   Fish:

   ```fish
   ./openparrot local-images validate
   ./openparrot local-images pull
   ./openparrot local-images up
   ./openparrot local-images status
   ```

4. Point Tauri desktop app 0.9.0 at `http://localhost:8080` and sign in with the bootstrap credentials from `.env`.
5. Change the bootstrap password, create a second administrator, replace the bootstrap value in `.env` with a new high-entropy disabled value, and restart with `./openparrot local-images up`.
6. Verify the ingress with `./openparrot local-images smoke`; inspect logs with `./openparrot local-images logs`.

Runtime data lives in `local-images/data`, `local-images/workspace`, `local-images/certs`, and the named PostgreSQL volume. The internal CA signing key under `local-images/certs/authority` is not mounted into containers; move it to protected offline storage after initialization. Stop the stack with `./openparrot local-images down`.
