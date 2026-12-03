using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Jobs;
using Xunit;

namespace OpenParrot.Tests;

public sealed class JobRegistryTests
{
    [Fact]
    public void TryParseJobsDocument_ReturnsParsedJobs()
    {
        var ok = JobDocumentParser.TryParseJobsDocument(
            "jarvis",
            """
---
jobs:
  - id: daily-briefing
    name: Daily Briefing
    description: Send the daily morning briefing.
    schedule: "0 7 * * *"
    message: "Gib mir ein Morning Briefing"
    enabled: true
---

# Jobs
""",
            out var jobs,
            out var issues);

        Assert.True(ok);
        Assert.Empty(issues);
        var job = Assert.Single(jobs!);
        Assert.Equal("daily-briefing", job.JobId);
        Assert.Equal("jarvis", job.AgentId);
        Assert.Null(job.TimeZone);
    }

    [Fact]
    public void TryParseJobsDocument_ReportsDuplicateJobIds()
    {
        var ok = JobDocumentParser.TryParseJobsDocument(
            "jarvis",
            """
---
jobs:
  - id: daily-briefing
    name: First Job
    description: First.
    schedule: "0 7 * * *"
    message: "A"
    enabled: true
  - id: daily-briefing
    name: Second Job
    description: Second.
    schedule: "0 8 * * *"
    message: "B"
    enabled: false
---
""",
            out _,
            out var issues);

        Assert.False(ok);
        Assert.Contains(issues, issue => string.Equals(issue.JobId, "daily-briefing", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RenderJobsDocument_RoundTripsStructuredJobs()
    {
        var rendered = JobDocumentParser.RenderJobsDocument([
            new AgentJobDocumentEntry(
                JobId: "daily-briefing",
                Name: "Daily Briefing",
                Description: "Send the daily morning briefing.",
                Schedule: "0 6 * * *",
                Message: "Gib mir ein Morning Briefing",
                Enabled: true,
                TimeZone: "Europe/Berlin")
        ]);

        var ok = JobDocumentParser.TryParseStructuredJobsDocument(
            "jarvis",
            rendered,
            out var jobs,
            out var issues);

        Assert.True(ok);
        Assert.Empty(issues);
        var job = Assert.Single(jobs!);
        Assert.Equal("daily-briefing", job.JobId);
        Assert.Equal("0 6 * * *", job.Schedule);
        Assert.Equal("Europe/Berlin", job.TimeZone);
    }

    [Fact]
    public void TryParseStructuredJobsDocument_RejectsInvalidTimeZone()
    {
        var ok = JobDocumentParser.TryParseStructuredJobsDocument(
            "jarvis",
            """
---
jobs:
  - id: daily-briefing
    name: Daily Briefing
    description: Send the daily morning briefing.
    schedule: "0 6 * * *"
    message: "Gib mir ein Morning Briefing"
    enabled: true
    timeZone: "Mars/Olympus"
---
""",
            out _,
            out var issues);

        Assert.False(ok);
        Assert.Contains(issues, issue => issue.Message.Contains("invalid time zone", StringComparison.Ordinal));
    }
}