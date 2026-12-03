# Compute monitoring

OpenParrot collects observational metrics for containers explicitly labeled `ai.openparrot.monitor=true` in the collector's own Compose project. The Tauri desktop administrator dashboard is the only product UI; the mobile shell and website do not expose these endpoints.

## Security boundary

Only `openparrotai-monitor-socket-proxy` mounts `/var/run/docker.sock`. Docker does not enforce read-only behavior for a `:ro` socket mount, so the proxy enforces an exact GET allowlist for ping, version, info, container list/inspect, and one-shot stats. It has no public or application network attachment. `OpenParrot.Monitor` reaches it over the internal `openparrotai-monitor-control` network and posts batches to Session with the `monitoring:write` service scope. Secure deployments use the Monitor mTLS certificate.

The collector mounts `${OPENPARROT_DOCKER_ROOT_PATH:-/var/lib/docker}` at `/docker-root:ro` solely to obtain backing-filesystem capacity and free space. Override the host path when Docker uses another data root. It does not traverse volumes or calculate per-service stored-file size.

## Metrics and correlation

The default interval is 60 seconds and can be changed from 15 to 300 seconds under **Settings → Monitoring**. CPU follows Docker semantics: 100% is one logical core. Memory excludes inactive file cache when Docker reports it. PIDs, network rates, block-I/O rates, state, health, uptime, and restarts are recorded per Compose service. The first I/O observation, counter reset, and replacement container are warm-up points with null rates. Individual timeouts produce partial batches instead of losing healthy samples.

Run activity is joined by time-window overlap and includes user, agent, channel, status, and run identifiers. It means “activity during this compute window”; it is not exact user resource attribution.

## Retention and alerts

Samples and resolved alert history are retained for a fixed 48 hours. Session prunes once at startup and nightly at 02:00 UTC under a PostgreSQL advisory lock. All query ranges are clamped to the same window; active alert state remains until recovery.

CPU, memory, and disk defaults are warning 80% and critical 95%. Health/missing, stale collector, and restart-loop rules use sustained observations. Alerts open or escalate after three samples, recover after three samples below a five-point hysteresis band, and have a 30-minute recurrence cooldown. Per-service thresholds and alert families can be overridden or disabled. Warning and critical transitions produce native notifications while Tauri is running; recovery remains in Activity. Existing events are baselined on launch, and closed-app delivery is intentionally outside this monitor.

## Operations

- Keep the socket proxy isolated and never attach it to ingress or the general internal network.
- Treat compromise of the socket proxy as host-root compromise even though all Linux capabilities are dropped.
- Set `OPENPARROT_MONITOR_EXPECTED_SERVICES` to the stable Compose service keys when a deployment intentionally differs from the standard stack.
- The collector health endpoint allows a three-interval startup window, then returns `503` until a sample batch is successfully ingested. Its payload reports the last attempt, last successful ingestion, and a bounded last error.
