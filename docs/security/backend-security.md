# Backend security and operating limits

Clients, prompts, attachments and external responses are untrusted. Connect enforces authenticated user access; internal services use scoped authorization and mutual TLS. Egress constrains outbound destinations. Built-in tools and approved MCP servers remain subject to permissions; native external tools are disabled.

## Safe operation

- Publish only the intended HTTPS ingress. Keep databases, internal services and administrative infrastructure private. Do not enable development Swagger endpoints on public installations.
- Use unique credentials, restrict administrator access and rotate compromised or expired credentials. Never include secrets in logs or public reports.
- Preserve the Settings protection key ring and wrapping certificate together with database and file backups. Losing this material can make restored credentials unreadable. Validate recovery in isolation and maintain an off-host recovery copy.
- Monitor authentication failures, denied access, certificate expiry, queue overload and backup failures. Review uncertain external effects before retrying interrupted work.
- No built-in malware scanner is supplied. Scan untrusted files separately when your operating environment requires it.
- Pinned container images do not receive security updates automatically. A new High/Critical runtime finding fails the required image security check until a replacement passes. Rebuild and redeploy affected services to apply the replacement; an earlier clean scan does not establish current safety.
- Base-image scans require a complete report for each supported architecture. The Microsoft SDK scan processes layers serially and retries once when Trivy exits with an error. The vulnerability policy evaluates the successful report.

## Supported security posture

The maintained security review does **not approve an Internet-facing deployment with mutually untrusted users**. Moving internal findings to private documentation does not close them or grant release approval. Single-host recovery evidence is not proof of off-host disaster recovery. Operators must verify deployment-specific containment, credential rotation and isolated restore evidence before expanding access.

Prompt instructions and tool descriptions are not security boundaries. Approved providers and MCP servers receive the data required for their requests; assess their trust and configure minimum permissions. Application controls do not protect against a compromised host or a trusted administrator abusing access.

Use the [deployment guide](../../deployments/README.md), [backup and restore](../../deployments/common/operations/backup-and-restore.md), [internal PKI operations](../../deployments/common/operations/internal-pki.md) and [resilience guide](../operations/resilience.md). Report sensitive findings through the private vulnerability reporting channel described in [CONTRIBUTING](../../CONTRIBUTING.md).
