namespace OpenParrot.Route.Data;

public sealed class ProjectRunEntity
{
    public string RunId { get; set; } = "";
    public string BudgetId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string ChatSessionId { get; set; } = "";
    public string ProjectId { get; set; } = "";
}
public sealed class ProjectRetrievalEntity
{
    public string BudgetId { get; set; } = "";
    public string UserId { get; set; } = "";
    public int Characters { get; set; }
    public string SeenJson { get; set; } = "[]";
    public DateTimeOffset UpdatedAt { get; set; }
}
