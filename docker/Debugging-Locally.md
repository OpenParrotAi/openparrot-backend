# Debugging Locally

This guide shows how to run one backend service from VS Code on your host machine while the rest of the stack keeps running in Docker.

The pattern is:

- keep the rest of the stack in Docker
- do not start the one service you want to debug in Docker
- point dependent containers at your host process through `host.docker.internal`
- run the target service from VS Code with development-friendly settings

The complete source stack must run on the Linux host described in the
[remote development guide](remote-development.md). In a macOS or Windows
workflow, use VS Code Remote SSH and run the debugger on that Linux host.
Version 1.0 requires only the ordinary Docker daemon.
The mixed-service override examples below predate the current service graph and
have not been validated with the current Compose stack. Use the
[remote development guide](remote-development.md) for a working full-stack
development and test path.

## When To Use This

Use this workflow when you want to:

- set breakpoints in one service
- change code and rerun quickly without rebuilding the full stack
- keep the rest of OpenParrotAI running in containers

The example below uses `OpenParrot.Session`, but the same pattern works for the other backend services.

## Local Docker Stack File

First complete the [source-stack setup](README.md), including the local keys and ordinary Docker daemon. Then use:

```bash
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml up --build
```

Fish:

```fish
cp docker/.env.local.example docker/.env.local
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml up --build
```

`compose.local-source.yml` is the checked-in local stack file in this repository.

## How The Mixed Setup Works

If `OpenParrot.Session` runs inside Docker, the other services call it on the internal Docker network at:

- `https://openparrotai-session:8443`

You can see that in [compose.local-source.yml](compose.local-source.yml):

- `openparrotai-route` sets `OPENPARROT__SessionBaseUrl`
- `openparrotai-connect` sets `OPENPARROT__SessionBaseUrl`

If you want to debug `OpenParrot.Session` locally instead, those callers must use your host machine instead of the container name. On macOS, Docker Desktop exposes:

- `host.docker.internal`

That means the callers should point to:

- `http://host.docker.internal:5259`

## Example: Debug OpenParrot.Session In VS Code

`OpenParrot.Session` already has a local development launch profile and exposes:

- `http://localhost:5259`
- `https://localhost:7192`

For the mixed Docker + VS Code workflow, use HTTP first unless you specifically want to debug the internal TLS path.

### 1. Keep Session Out Of Docker

Add a small override file so Docker does not start `openparrotai-session`, while `route` and `connect` call back to your host machine.

For example, create `docker/docker-compose.debug-session.yml`:

```yaml
services:
  openparrotai-session:
    profiles: ["manual"]

  openparrotai-route:
    environment:
      OPENPARROT__SessionBaseUrl: http://host.docker.internal:5259

  openparrotai-connect:
    depends_on: !override
      openparrotai-route:
        condition: service_healthy
      openparrotai-identity:
        condition: service_healthy
    environment:
      OPENPARROT__SessionBaseUrl: http://host.docker.internal:5259
```

Then start Docker with both files:

```bash
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml up --build
```

Fish:

```fish
docker compose --env-file docker/.env.local -f docker/compose.local-source.yml up --build
```

Because `openparrotai-session` is behind a manual profile, it will not be started by default. `!override` replaces the inherited `depends_on` block on `openparrotai-connect`, so Compose no longer requires the Session container to be active.

### 2. Run Session From VS Code

In VS Code, run the `OpenParrot.Session` project instead of the container.

If you use a `launch.json`, the important environment values are:

```json
{
  "name": "Debug OpenParrot.Session",
  "type": "coreclr",
  "request": "launch",
  "program": "${workspaceFolder}/services/OpenParrot.Session/bin/Debug/net10.0/OpenParrot.Session.dll",
  "cwd": "${workspaceFolder}/services/OpenParrot.Session",
  "env": {
    "ASPNETCORE_ENVIRONMENT": "Development",
    "ASPNETCORE_URLS": "http://localhost:5259",
    "OpenParrot__Security__InternalMesh__Enabled": "false",
    "OpenParrot__SessionConnectionString": "Host=localhost;Port=5432;Database=openparrot_session;Username=openparrot_session;Password=<OPENPARROT_SESSION_POSTGRES_PASSWORD>",
    "OpenParrot__Identity__Jwt__VerificationKeySetPath": "${workspaceFolder}/docker/jwt/public/jwks.json"
  }
}
```

Notes:

- `OpenParrot__Security__InternalMesh__Enabled=false` is important for the easy local debug path
- the connection string targets the `openparrotai-postgres` container, which `compose.local-source.yml` exposes on the host at `127.0.0.1:5432`; copy the Session-specific password from `OPENPARROT_SESSION_POSTGRES_PASSWORD`
- keep the `openparrotai-session` container stopped while the local process runs, so both do not compete on the same `openparrot_session` database

If you prefer, you can also launch the existing project profile from the C# tooling and add the same environment overrides.

### 3. Verify The Routing

Once Docker is up and the VS Code debugger is running `OpenParrot.Session`, test one path that goes through `Connect`, for example notifications.

`Connect` proxies notification calls through Session, so if the override is working, a request routed through `Connect` should hit your local debugger instead of a containerized Session instance.

## Example: Debug OpenParrot.Settings In VS Code

Use `http://localhost:5094` for the simple host-debug path. That matches the local Settings defaults used by the other services.

### 1. Keep Settings Out Of Docker

Add a small override file so Docker does not start `openparrotai-settings`, while `route` and `connect` call back to your host machine instead.

For example, create `docker/docker-compose.debug-settings.yml`:

```yaml
services:
  openparrotai-settings:
    profiles: ["manual"]

  openparrotai-route:
    depends_on: !override
      openparrotai-identity:
        condition: service_healthy
    environment:
      OPENPARROT__SettingsBaseUrl: http://host.docker.internal:5094

  openparrotai-connect:
    depends_on: !override
      openparrotai-route:
        condition: service_healthy
      openparrotai-session:
        condition: service_healthy
      openparrotai-identity:
        condition: service_healthy
    environment:
      OPENPARROT__SettingsBaseUrl: http://host.docker.internal:5094

  traefik:
    depends_on: !override
      openparrotai-website:
        condition: service_healthy
      openparrotai-connect:
        condition: service_healthy
      openparrotai-route:
        condition: service_healthy
      openparrotai-identity:
        condition: service_healthy
```

Then start Docker with both files:

```bash
docker compose \
  --env-file docker/.env.local \
  -f docker/compose.local-source.yml \
  up --build
```

Fish:

```fish
docker compose \
  --env-file docker/.env.local \
  -f docker/compose.local-source.yml \
  up --build
```

Because `openparrotai-settings` is behind a manual profile, it will not be started by default. The `!override` entries replace the inherited `depends_on` blocks so Compose no longer insists on the Settings container.

### 2. Run Settings From VS Code

In VS Code, run the `Debug OpenParrot.Settings` launch configuration instead of the container.

If you use a `launch.json`, the important environment values are:

```json
{
  "name": "Debug OpenParrot.Settings",
  "type": "coreclr",
  "request": "launch",
  "program": "${workspaceFolder}/services/OpenParrot.Settings/bin/Debug/net10.0/OpenParrot.Settings.dll",
  "cwd": "${workspaceFolder}/services/OpenParrot.Settings",
  "env": {
    "ASPNETCORE_ENVIRONMENT": "Development",
    "ASPNETCORE_URLS": "http://localhost:5094",
    "OpenParrot__Security__InternalMesh__Enabled": "false",
    "OpenParrot__SettingsConnectionString": "Host=localhost;Port=5432;Database=openparrot_settings;Username=openparrot_settings;Password=<OPENPARROT_SETTINGS_POSTGRES_PASSWORD>",
    "OpenParrot__Identity__Jwt__VerificationKeySetPath": "${workspaceFolder}/docker/jwt/public/jwks.json",
    "OpenParrot__SettingsProtectionKeysPath": "${workspaceFolder}/docker/data/.aspnet/openparrotai-settings-keys"
  }
}
```

Notes:

- `OpenParrot__Security__InternalMesh__Enabled=false` is important for the easy local debug path
- the connection string targets the `openparrotai-postgres` container, which `compose.local-source.yml` exposes on the host at `127.0.0.1:5432`; copy the Settings-specific password from `OPENPARROT_SETTINGS_POSTGRES_PASSWORD`
- pointing `OpenParrot__SettingsProtectionKeysPath` at the shared `.aspnet` folder keeps Data Protection keys stable across restarts
- keep the `openparrotai-settings` container stopped while the local process runs, so both do not compete on the same `openparrot_settings` database

### 3. Verify The Routing

Once Docker is up and the VS Code debugger is running `OpenParrot.Settings`, test one path that makes `Connect` or `Route` read from Settings, for example loading agents, channels, or other runtime configuration.

If the override is working, those internal service calls should hit your local debugger instead of the containerized Settings instance.

If you also need app traffic that goes directly to `/api/settings` through Traefik to hit your local process, add a matching Traefik dynamic-config override for that route as well. The override above only rewires the internal service-to-service callers.

## Why This Is Necessary

Inside a container:

- `localhost` means the container itself
- not your Mac

That is why the Docker services must use `host.docker.internal` and not `localhost`.

Without that override, `openparrotai-connect` and `openparrotai-route` will keep trying to reach `openparrotai-session` on the Docker network.

## If You Want To Debug A Different Service

Use the same pattern:

1. do not run that service in Docker
2. find every caller that depends on its base URL
3. if any caller still has `depends_on` on the removed container, replace that block with `depends_on: !override` in your debug override file
4. override those callers to use `http://host.docker.internal:<your-local-port>`
5. run the target service in VS Code on that port
6. disable internal mesh TLS locally if you want the simple host-debug path

Common override keys include:

- `OPENPARROT__SessionBaseUrl`
- `OPENPARROT__RouteBaseUrl`
- `OPENPARROT__SettingsBaseUrl`
- `OPENPARROT__IdentityBaseUrl`

## Caveats

- this is the easy local debugging path, not the production-like internal mTLS path
- if you leave internal mesh TLS enabled for the local process, you must also provide the same certificates and trust configuration that Docker uses
- when the local host process and the Docker container point at the same PostgreSQL database, stop the container's copy of that service first so the two do not process the same queue/state concurrently
- health checks for the removed container are no longer meaningful in this workflow

## Common Pitfall: `Connection refused` on the host ports

The host-published ports (`5091` Connect, `5093` Session, `5094` Settings,
`5095` Identity) only exist while the Docker stack is running.
If you stop the stack with `docker compose down` (or Ctrl+C a foreground
`up`), they go away, and the local service sees:

```
System.Net.Http.HttpRequestException: Connection refused (localhost:5093)
```

Before launching the debug session, make sure the stack is up:

```bash
docker compose \
  --env-file docker/.env.local \
  -f docker/compose.local-source.yml \
  -f docker/docker-compose.debug.yml \
  up -d --build
docker compose \
  --env-file docker/.env.local \
  -f docker/compose.local-source.yml \
  -f docker/docker-compose.debug.yml \
  ps
```

Fish:

```fish
docker compose \
  --env-file docker/.env.local \
  -f docker/compose.local-source.yml \
  -f docker/docker-compose.debug.yml \
  up -d --build
docker compose \
  --env-file docker/.env.local \
  -f docker/compose.local-source.yml \
  -f docker/docker-compose.debug.yml \
  ps
```

All services should show `running` / `healthy` before you hit "Start
Debugging" in VS Code.

## Debug OpenParrot.Session Without Stopping The Container

Use this when you want the rest of the stack in Docker but want VS Code
breakpoints inside the session container. The session image is rebuilt
from `docker/Dockerfile.service.debug`, which bakes in `vsdbg` and
exposes the debug port `4024` in addition to the normal `8080`.

1. Make sure `docker-compose.debug.yml` is the override you are using.
2. Start (or recreate) the stack:
   ```bash
   docker compose \
     --env-file docker/.env.local \
     -f docker/compose.local-source.yml \
     -f docker/docker-compose.debug.yml \
     up -d --build
   ```

   Fish:

   ```fish
   docker compose \
     --env-file docker/.env.local \
     -f docker/compose.local-source.yml \
     -f docker/docker-compose.debug.yml \
     up -d --build
   ```
3. In VS Code, run the `Attach to OpenParrot.Session (container)`
   configuration from `.vscode/launch.json`. Pick the `dotnet` process
   running `OpenParrot.Session.dll` when prompted.
4. Set breakpoints, then exercise the API through the normal entrypoint.

The host-published ports (`5091` Connect, `5093` Session, `5094`
Settings, `5095` Identity, `4024` Session debugger) only
exist while the stack is up. `5093/healthz` should respond `200 OK` and
`docker exec openparrotai-session ls /vsdbg/vsdbg` should print a path
to confirm the debug agent is installed.

Note: `docker-compose.debug.yml` adds `openparrotai-public` to the
session service via `networks: !override`. The base `x-backend-common`
anchor only places services on `openparrotai-internal`, and on Docker
Desktop host port publishing is silently skipped
for containers that are not also attached to the public network. Adding
the public network fixes the bind without changing internal routing,
because session has no inbound Traefik rule of its own.

## Recommended Workflow

For `OpenParrot.Session`:

1. create `docker/docker-compose.debug-session.yml`
2. start Docker with `compose.local-source.yml` plus the debug override
3. launch `OpenParrot.Session` from VS Code on `http://localhost:5259`
4. hit the app through the normal entrypoint
5. debug with breakpoints in VS Code
6. stop the local process and remove the override when you want the stack fully containerized again
