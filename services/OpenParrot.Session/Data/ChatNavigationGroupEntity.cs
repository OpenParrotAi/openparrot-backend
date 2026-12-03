namespace OpenParrot.Session.Data;

public sealed class ChatNavigationGroupEntity
{
    public long Id { get; set; }
    public required string UserId { get; set; }
    public required string AgentId { get; set; }
    public required string GroupKey { get; set; }
    public bool? Collapsed { get; set; }
    public bool ManualOrder { get; set; }
    public long Revision { get; set; }
}
