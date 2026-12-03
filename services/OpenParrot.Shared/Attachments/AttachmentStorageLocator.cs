using Microsoft.Extensions.Configuration;

namespace OpenParrot.Shared.Attachments;

public static class AttachmentStorageLocator
{
    private const string WorkspaceDataRoot = "/data";
    private const string WorkspaceAttachmentRoot = "/data/attachments";

    public static string ResolveRootPath(IConfiguration config)
    {
        var configured = config["OpenParrot:Attachments:RootPath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        if (Directory.Exists(WorkspaceDataRoot))
        {
            return WorkspaceAttachmentRoot;
        }

        return Path.Combine(Path.GetTempPath(), "openparrot-attachments");
    }

    /// <summary>
    /// The PostgreSQL connection string for the Session database, or null when it is not
    /// configured. Attachment files are physically shared between the Session and Route
    /// databases, so the retention pruner reads referenced paths from both.
    /// </summary>
    public static string? ResolveSessionConnectionString(IConfiguration config)
        => Normalize(config["OpenParrot:SessionConnectionString"]);

    /// <summary>
    /// The PostgreSQL connection string for the Route database, or null when it is not configured.
    /// </summary>
    public static string? ResolveRouteConnectionString(IConfiguration config)
        => Normalize(config["OpenParrot:RouteConnectionString"]);

    private static string? Normalize(string? configured)
        => string.IsNullOrWhiteSpace(configured) ? null : configured;
}
