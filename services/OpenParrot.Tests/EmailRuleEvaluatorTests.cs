using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Email;
using Xunit;

namespace OpenParrot.Tests;

public class EmailRuleEvaluatorTests
{
    private static EmailRoutingRuleRecord Rule(
        string ruleId,
        string agentId,
        int priority,
        string? folder = null,
        string? from = null,
        string? to = null,
        string? subject = null,
        bool enabled = true)
        => new(
            RuleId: ruleId,
            AccountId: "acct",
            Priority: priority,
            MatchFolder: folder,
            MatchFromContains: from,
            MatchToContains: to,
            MatchSubjectContains: subject,
            TargetAgentId: agentId,
            Enabled: enabled,
            UpdatedAt: DateTimeOffset.UtcNow);

    [Fact]
    public void FirstMatch_ReturnsNull_WhenNoRules()
    {
        var result = EmailRuleEvaluator.FirstMatch("INBOX", "a@x.com", new[] { "b@y.com" }, "hello", Array.Empty<EmailRoutingRuleRecord>());
        Assert.Null(result);
    }

    [Fact]
    public void FirstMatch_CatchAll_Matches()
    {
        var r = Rule("r1", "jarvis", 100);
        var result = EmailRuleEvaluator.FirstMatch("INBOX", "a@x.com", new[] { "b@y.com" }, "anything", new[] { r });
        Assert.Equal("jarvis", result!.TargetAgentId);
    }

    [Fact]
    public void FirstMatch_RespectsPriorityOrder()
    {
        var rBilling = Rule("r1", "billing-bot", 10, subject: "invoice");
        var rCatchAll = Rule("r2", "jarvis", 100);
        var ordered = new[] { rBilling, rCatchAll };
        var result = EmailRuleEvaluator.FirstMatch("INBOX", "a@x.com", new[] { "b@y.com" }, "Monthly Invoice #42", ordered);
        Assert.Equal("billing-bot", result!.TargetAgentId);
    }

    [Fact]
    public void FirstMatch_CaseInsensitiveSubstring()
    {
        var r = Rule("r1", "agent", 10, from: "NoReply@Example.COM");
        var result = EmailRuleEvaluator.FirstMatch("INBOX", "noreply@example.com", new[] { "me@x.com" }, "hi", new[] { r });
        Assert.Equal("agent", result!.TargetAgentId);
    }

    [Fact]
    public void FirstMatch_FolderExactMatch()
    {
        var r = Rule("r1", "agent", 10, folder: "Support");
        Assert.Null(EmailRuleEvaluator.FirstMatch("INBOX", "a@x.com", new[] { "b@y.com" }, "hi", new[] { r }));
        Assert.NotNull(EmailRuleEvaluator.FirstMatch("Support", "a@x.com", new[] { "b@y.com" }, "hi", new[] { r }));
    }

    [Fact]
    public void FirstMatch_ToContains_ScansAllRecipients()
    {
        var r = Rule("r1", "agent", 10, to: "sales@");
        var result = EmailRuleEvaluator.FirstMatch("INBOX", "a@x.com", new[] { "me@x.com", "sales@x.com" }, "hi", new[] { r });
        Assert.Equal("agent", result!.TargetAgentId);
    }

    [Fact]
    public void FirstMatch_DisabledRule_IsSkipped()
    {
        var rDisabled = Rule("r1", "billing-bot", 10, subject: "invoice", enabled: false);
        var rCatchAll = Rule("r2", "jarvis", 100);
        var result = EmailRuleEvaluator.FirstMatch("INBOX", "a@x.com", new[] { "b@y.com" }, "invoice #1", new[] { rDisabled, rCatchAll });
        Assert.Equal("jarvis", result!.TargetAgentId);
    }

    [Fact]
    public void FirstMatch_AllFiltersMustMatch()
    {
        var r = Rule("r1", "agent", 10, from: "boss@", subject: "URGENT");
        Assert.Null(EmailRuleEvaluator.FirstMatch("INBOX", "boss@x.com", new[] { "me@x.com" }, "normal", new[] { r }));
        Assert.Null(EmailRuleEvaluator.FirstMatch("INBOX", "other@x.com", new[] { "me@x.com" }, "URGENT reply", new[] { r }));
        Assert.NotNull(EmailRuleEvaluator.FirstMatch("INBOX", "boss@x.com", new[] { "me@x.com" }, "URGENT reply", new[] { r }));
    }
}
