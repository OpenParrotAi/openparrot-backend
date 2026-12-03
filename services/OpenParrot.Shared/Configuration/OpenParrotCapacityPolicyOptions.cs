using Microsoft.Extensions.Configuration;

namespace OpenParrot.Shared.Configuration;

/// <summary>Startup-only P2 capacity policy. Values are deliberately absent from source defaults.</summary>
public sealed class OpenParrotCapacityPolicyOptions
{
    public OpenParrotCapacityPolicyOptions(IConfiguration configuration)
    {
        AuthBodyBytes = Read(configuration, "OpenParrot:Limits:Http:AuthBodyBytes");
        AuthBodyCeilingBytes = Read(configuration, "OpenParrot:Limits:Http:AuthBodyCeilingBytes");
        JsonBodyBytes = Read(configuration, "OpenParrot:Limits:Http:JsonBodyBytes");
        JsonBodyCeilingBytes = Read(configuration, "OpenParrot:Limits:Http:JsonBodyCeilingBytes");
        ApiResponseBytes = Read(configuration, "OpenParrot:Limits:Http:ApiResponseBytes");
        ApiResponseCeilingBytes = Read(configuration, "OpenParrot:Limits:Http:ApiResponseCeilingBytes");
        ExternalErrorBodyBytes = Read(configuration, "OpenParrot:Limits:Http:ExternalErrorBodyBytes");

        AttachmentCount = ReadInt(configuration, "OpenParrot:Limits:Attachments:Count");
        AttachmentCountCeiling = ReadInt(configuration, "OpenParrot:Limits:Attachments:CountCeiling");
        AttachmentBytes = Read(configuration, "OpenParrot:Limits:Attachments:PerItemBytes");
        AttachmentBytesCeiling = Read(configuration, "OpenParrot:Limits:Attachments:PerItemCeilingBytes");
        AttachmentTotalBytes = Read(configuration, "OpenParrot:Limits:Attachments:DecodedTotalBytes");
        AttachmentTotalCeilingBytes = Read(configuration, "OpenParrot:Limits:Attachments:DecodedTotalCeilingBytes");
        PerUserAttachmentBytes = Read(configuration, "OpenParrot:Limits:Attachments:PerUserBytes");
        PerUserAttachmentCeilingBytes = Read(configuration, "OpenParrot:Limits:Attachments:PerUserCeilingBytes");

        ToolVisibleTextBytes = Read(configuration, "OpenParrot:Limits:Tools:VisibleTextBytes");
        ToolVisibleTextCeilingBytes = Read(configuration, "OpenParrot:Limits:Tools:VisibleTextCeilingBytes");
        WorkspacePreviewBytes = Read(configuration, "OpenParrot:Limits:Tools:WorkspacePreviewBytes");
        WorkspaceSearchFileBytes = Read(configuration, "OpenParrot:Limits:Tools:WorkspaceSearchFileBytes");
        WorkspaceImportTextBytes = Read(configuration, "OpenParrot:Limits:Tools:WorkspaceImportTextBytes");
        WorkspaceSearchCandidateCount = ReadInt(configuration, "OpenParrot:Limits:Tools:WorkspaceSearchCandidateCount");
        PerUserWorkspaceBytes = Read(configuration, "OpenParrot:Limits:Storage:PerUserWorkspaceBytes");
        PerUserWorkspaceCeilingBytes = Read(configuration, "OpenParrot:Limits:Storage:PerUserWorkspaceCeilingBytes");
        StorageWarningPercent = ReadInt(configuration, "OpenParrot:Limits:Storage:WarningPercent", 1, 99);
        StorageCriticalPercent = ReadInt(configuration, "OpenParrot:Limits:Storage:CriticalPercent", 2, 100);
        GlobalWriteReservePercent = ReadInt(configuration, "OpenParrot:Limits:Storage:GlobalWriteReservePercent", 1, 99);
        GlobalWriteReserveBytes = Read(configuration, "OpenParrot:Limits:Storage:GlobalWriteReserveBytes");
        GlobalFreeAlertPercent = ReadInt(configuration, "OpenParrot:Limits:Storage:GlobalFreeAlertPercent", 1, 99);

        Pair("AuthBody", AuthBodyBytes, AuthBodyCeilingBytes);
        Pair("JsonBody", JsonBodyBytes, JsonBodyCeilingBytes);
        Pair("ApiResponse", ApiResponseBytes, ApiResponseCeilingBytes);
        Pair("AttachmentCount", AttachmentCount, AttachmentCountCeiling);
        Pair("AttachmentPerItem", AttachmentBytes, AttachmentBytesCeiling);
        Pair("AttachmentTotal", AttachmentTotalBytes, AttachmentTotalCeilingBytes);
        Pair("PerUserAttachments", PerUserAttachmentBytes, PerUserAttachmentCeilingBytes);
        Pair("ToolVisibleText", ToolVisibleTextBytes, ToolVisibleTextCeilingBytes);
        if (WorkspacePreviewBytes > ToolVisibleTextCeilingBytes
            || WorkspaceSearchFileBytes > ToolVisibleTextCeilingBytes
            || WorkspaceImportTextBytes > ToolVisibleTextCeilingBytes)
            throw new InvalidOperationException("Workspace tool text limits must not exceed the tool-visible-text safety ceiling.");
        Pair("PerUserWorkspace", PerUserWorkspaceBytes, PerUserWorkspaceCeilingBytes);
        if (AttachmentBytes > AttachmentTotalBytes || AttachmentBytesCeiling > AttachmentTotalCeilingBytes)
            throw new InvalidOperationException("Attachment per-item limits must not exceed their decoded-total limits.");
        if (StorageWarningPercent >= StorageCriticalPercent)
            throw new InvalidOperationException("Storage warning percent must be lower than storage critical percent.");
        if (GlobalFreeAlertPercent <= GlobalWriteReservePercent)
            throw new InvalidOperationException("Global free-space alert percent must exceed the write-reserve percent.");
    }

    public long AuthBodyBytes { get; }
    public long AuthBodyCeilingBytes { get; }
    public long JsonBodyBytes { get; }
    public long JsonBodyCeilingBytes { get; }
    public long ApiResponseBytes { get; }
    public long ApiResponseCeilingBytes { get; }
    public long ExternalErrorBodyBytes { get; }
    public int AttachmentCount { get; }
    public int AttachmentCountCeiling { get; }
    public long AttachmentBytes { get; }
    public long AttachmentBytesCeiling { get; }
    public long AttachmentTotalBytes { get; }
    public long AttachmentTotalCeilingBytes { get; }
    public long PerUserAttachmentBytes { get; }
    public long PerUserAttachmentCeilingBytes { get; }
    public long ToolVisibleTextBytes { get; }
    public long ToolVisibleTextCeilingBytes { get; }
    public long WorkspacePreviewBytes { get; }
    public long WorkspaceSearchFileBytes { get; }
    public long WorkspaceImportTextBytes { get; }
    public int WorkspaceSearchCandidateCount { get; }
    public long PerUserWorkspaceBytes { get; }
    public long PerUserWorkspaceCeilingBytes { get; }
    public int StorageWarningPercent { get; }
    public int StorageCriticalPercent { get; }
    public int GlobalWriteReservePercent { get; }
    public long GlobalWriteReserveBytes { get; }
    public int GlobalFreeAlertPercent { get; }

    private static long Read(IConfiguration configuration, string key) => OpenParrotPolicyConfiguration.RequiredInt64(configuration, key);
    private static int ReadInt(IConfiguration configuration, string key, int minimum = 1, int maximum = int.MaxValue) =>
        OpenParrotPolicyConfiguration.RequiredInt32(configuration, key, minimum, maximum);
    private static void Pair(string label, long effective, long ceiling)
    {
        if (effective > ceiling) throw new InvalidOperationException($"{label} effective value must not exceed its safety ceiling.");
    }
}
