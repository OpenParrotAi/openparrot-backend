using OpenParrot.Shared.Tools;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ToolAllowlistPatternTests
{
    [Theory]
    [InlineData("clock", false)]
    [InlineData("settings_skill_read", false)]
    [InlineData("settings_*", true)]
    [InlineData("*", true)]
    [InlineData("settings_*_read", true)]
    [InlineData("*_read", true)]
    [InlineData("", false)]
    public void IsPattern_detects_glob_metacharacter(string entry, bool expected)
    {
        Assert.Equal(expected, ToolAllowlistPattern.IsPattern(entry));
    }

    [Fact]
    public void Matches_literal_is_case_insensitive_and_exact()
    {
        Assert.True(ToolAllowlistPattern.Matches("Clock", "clock"));
        Assert.True(ToolAllowlistPattern.Matches("CLOCK", "clock"));
        Assert.False(ToolAllowlistPattern.Matches("clock_2", "clock"));
    }

    [Fact]
    public void Matches_star_matches_zero_or_more_characters()
    {
        Assert.True(ToolAllowlistPattern.Matches("settings_skill_read", "settings_*_read"));
        Assert.True(ToolAllowlistPattern.Matches("settings_job_read", "settings_*_read"));
        Assert.True(ToolAllowlistPattern.Matches("settings_x_y_read", "settings_*_read"));
        Assert.True(ToolAllowlistPattern.Matches("settings_anything_read", "settings_*_read"));
        Assert.False(ToolAllowlistPattern.Matches("settings_read", "settings_*_read"));
        Assert.False(ToolAllowlistPattern.Matches("settings_skill_write", "settings_*_read"));
    }

    [Fact]
    public void Matches_alone_matches_everything()
    {
        Assert.True(ToolAllowlistPattern.Matches("clock", "*"));
        Assert.True(ToolAllowlistPattern.Matches("settings_skill_read", "*"));
        Assert.True(ToolAllowlistPattern.Matches("", "*"));
    }

    [Fact]
    public void Matches_in_collection_returns_true_if_any_match()
    {
        var entries = new[] { "clock", "settings_*_read" };
        Assert.True(ToolAllowlistPattern.Matches("settings_skill_read", entries));
        Assert.True(ToolAllowlistPattern.Matches("CLOCK", entries));
        Assert.False(ToolAllowlistPattern.Matches("file_read", entries));
    }

    [Fact]
    public void Expand_keeps_literals_and_adds_pattern_matches()
    {
        var entries = new[] { "clock", "settings_*_read" };
        var candidates = new[] { "clock", "settings_skill_read", "settings_job_read", "file_read", "settings_skill_write" };

        var expanded = ToolAllowlistPattern.Expand(entries, candidates);

        Assert.Equal(new[] { "clock", "settings_job_read", "settings_skill_read" }, expanded);
    }

    [Fact]
    public void Expand_dedupes_case_insensitive_and_sorts()
    {
        var entries = new[] { "Clock", "settings_*_read" };
        var candidates = new[] { "clock", "settings_skill_read", "SETTINGS_JOB_READ" };

        var expanded = ToolAllowlistPattern.Expand(entries, candidates);

        Assert.Equal(new[] { "clock", "settings_job_read", "settings_skill_read" }, expanded);
    }

    [Fact]
    public void Expand_alone_star_returns_every_candidate()
    {
        var entries = new[] { "*" };
        var candidates = new[] { "clock", "file_read" };

        var expanded = ToolAllowlistPattern.Expand(entries, candidates);

        Assert.Equal(new[] { "clock", "file_read" }, expanded);
    }

    [Fact]
    public void Expand_ignores_unmatched_patterns_silently()
    {
        var entries = new[] { "no_such_*" };
        var candidates = new[] { "clock", "file_read" };

        var expanded = ToolAllowlistPattern.Expand(entries, candidates);

        Assert.Empty(expanded);
    }

    [Fact]
    public void Expand_skips_blank_entries()
    {
        var entries = new[] { "", "  ", "clock" };
        var candidates = new[] { "clock" };

        var expanded = ToolAllowlistPattern.Expand(entries, candidates);

        Assert.Equal(new[] { "clock" }, expanded);
    }

    [Fact]
    public void Patterns_and_Literals_partition_entries()
    {
        var entries = new[] { "clock", "settings_*", "settings_skill_read", "*_read" };

        var patterns = ToolAllowlistPattern.Patterns(entries);
        var literals = ToolAllowlistPattern.Literals(entries);

        Assert.Equal(new[] { "*_read", "settings_*" }, patterns);
        Assert.Equal(new[] { "clock", "settings_skill_read" }, literals);
    }

    [Fact]
    public void IsValidPattern_accepts_literals()
    {
        Assert.True(ToolAllowlistPattern.IsValidPattern("clock", out var error));
        Assert.Null(error);
    }

    [Fact]
    public void IsValidPattern_accepts_well_formed_globs()
    {
        Assert.True(ToolAllowlistPattern.IsValidPattern("settings_*", out _));
        Assert.True(ToolAllowlistPattern.IsValidPattern("settings_*_read", out _));
        Assert.True(ToolAllowlistPattern.IsValidPattern("*", out _));
    }
}
