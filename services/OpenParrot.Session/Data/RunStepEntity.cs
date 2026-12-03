namespace OpenParrot.Session.Data;

public sealed class RunStepEntity
{
    public long Id { get; set; }
    public required string StepId { get; set; }
    public required string RunId { get; set; }
    public int StepOrder { get; set; }
    public int StepType { get; set; }
    public required string Status { get; set; }
    public string? Name { get; set; }
    public string? Input { get; set; }
    public string? Output { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Error { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
}
