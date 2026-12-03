using OpenParrot.Shared.Tools;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ToolRiskLevelTests
{
    [Theory]
    [InlineData("low", 0)]
    [InlineData("medium", 1)]
    [InlineData("high", 2)]
    [InlineData("critical", 3)]
    public void Index_returns_known_position(string value, int expected)
    {
        Assert.Equal(expected, ToolRiskLevel.Index(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("unknown")]
    [InlineData(null)]
    public void Index_returns_null_for_unknown(string? value)
    {
        Assert.Null(ToolRiskLevel.Index(value));
    }

    [Fact]
    public void Index_is_case_insensitive()
    {
        Assert.Equal(0, ToolRiskLevel.Index("LOW"));
        Assert.Equal(2, ToolRiskLevel.Index("High"));
    }

    [Fact]
    public void Normalize_canonicalises_casing()
    {
        Assert.Equal("low", ToolRiskLevel.Normalize("LOW"));
        Assert.Equal("high", ToolRiskLevel.Normalize("High"));
        Assert.Equal("medium", ToolRiskLevel.Normalize("medium"));
    }

    [Fact]
    public void Normalize_returns_null_for_empty_or_unknown()
    {
        Assert.Null(ToolRiskLevel.Normalize(""));
        Assert.Null(ToolRiskLevel.Normalize("   "));
        Assert.Null(ToolRiskLevel.Normalize("unknown"));
    }

    [Fact]
    public void Max_returns_highest_known_level()
    {
        Assert.Equal("high", ToolRiskLevel.Max([null, "low", "high", "medium", "unknown"]));
        Assert.Equal("critical", ToolRiskLevel.Max(["low", "critical", "high"]));
        Assert.Null(ToolRiskLevel.Max([null, ""]));
        Assert.Null(ToolRiskLevel.Max(Array.Empty<string>()));
    }

    [Fact]
    public void Compare_orders_by_severity()
    {
        Assert.True(ToolRiskLevel.Compare("low", "high") < 0);
        Assert.True(ToolRiskLevel.Compare("high", "low") > 0);
        Assert.Equal(0, ToolRiskLevel.Compare("medium", "medium"));
    }

    [Theory]
    [InlineData("high", "low", true)]
    [InlineData("critical", "high", true)]
    [InlineData("low", "high", false)]
    [InlineData("medium", "high", false)]
    [InlineData("critical", "critical", true)]
    public void Covers_returns_true_when_cap_at_or_above_required(string cap, string required, bool expected)
    {
        Assert.Equal(expected, ToolRiskLevel.Covers(cap, required));
    }

    [Theory]
    [InlineData(null, "low", false)]
    [InlineData("low", null, false)]
    [InlineData(null, null, false)]
    public void Covers_returns_false_for_null_inputs(string? cap, string? required, bool expected)
    {
        Assert.Equal(expected, ToolRiskLevel.Covers(cap, required));
    }
}
