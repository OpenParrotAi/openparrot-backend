using System.Net.Http.Json;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;

namespace OpenParrot.Route.Services.Helpers;

/// <summary>
/// Best-effort audit-event emission. The Route service emits audit
/// events for queue enqueue/dequeue operations; failures are silently
/// swallowed because audit is observational and must not block the
/// primary request path.
/// </summary>
internal static class AuditEventHelpers
{
    public static async Task EmitAuditEventAsync(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        string sessionBaseUrl,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(OpenParrotSecurity.InternalClientName);
            var auditUrl = $"{sessionBaseUrl.TrimEnd('/')}/api/audit/events";
            await client.PostAsJsonAsync(auditUrl, auditEvent, cancellationToken);
        }
        catch
        {
            // Audit is best effort.
        }
    }
}
