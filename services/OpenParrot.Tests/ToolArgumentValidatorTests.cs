using System.Text.Json;
using OpenParrot.Route.Services;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ToolArgumentValidatorTests
{
    [Fact]
    public void Validate_ReturnsSuccess_ForMatchingSchema()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "clock",
            "Read time",
            "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\"}},\"required\":[\"timezone\"]}",
            "builtin",
            1000);

        var result = validator.Validate(tool, "{\"timezone\":\"UTC\"}");

        Assert.True(result.IsValid);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Validate_ReturnsError_ForMissingRequiredProperty()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "clock",
            "Read time",
            "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\"}},\"required\":[\"timezone\"]}",
            "builtin",
            1000);

        var result = validator.Validate(tool, "{}");

        Assert.False(result.IsValid);
        Assert.Contains("Missing required tool argument 'timezone'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReturnsError_ForWrongPropertyType()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "clock",
            "Read time",
            "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\"}}}",
            "builtin",
            1000);

        var result = validator.Validate(tool, "{\"timezone\":123}");

        Assert.False(result.IsValid);
        Assert.Contains("must be of type 'string'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReturnsError_ForUnexpectedProperty_WhenAdditionalPropertiesDisabled()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "clock",
            "Read time",
            "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\"}},\"additionalProperties\":false}",
            "builtin",
            1000);

        var result = validator.Validate(tool, "{\"timezone\":\"UTC\",\"extra\":true}");

        Assert.False(result.IsValid);
        Assert.Contains("Unexpected tool argument 'extra'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReturnsError_ForValueOutsideEnum()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "clock",
            "Read time",
            "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\",\"enum\":[\"UTC\",\"Europe/Berlin\"]}}}",
            "builtin",
            1000);

        var result = validator.Validate(tool, "{\"timezone\":\"America/New_York\"}");

        Assert.False(result.IsValid);
        Assert.Contains("allowed enum values", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReturnsSuccess_ForEnumMatch()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "clock",
            "Read time",
            "{\"type\":\"object\",\"properties\":{\"timezone\":{\"type\":\"string\",\"enum\":[\"UTC\",\"Europe/Berlin\"]}}}",
            "builtin",
            1000);

        var result = validator.Validate(tool, "{\"timezone\":\"UTC\"}");

        Assert.True(result.IsValid);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Validate_ReturnsError_ForNestedMissingRequiredProperty()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "calendar.lookup",
            "Lookup calendar entries",
            "{\"type\":\"object\",\"properties\":{\"range\":{\"type\":\"object\",\"properties\":{\"start\":{\"type\":\"string\"},\"end\":{\"type\":\"string\"}},\"required\":[\"start\",\"end\"],\"additionalProperties\":false}},\"required\":[\"range\"],\"additionalProperties\":false}",
            "builtin",
            1000);

        var result = validator.Validate(tool, "{\"range\":{\"start\":\"2026-03-31T08:00:00Z\"}}");

        Assert.False(result.IsValid);
        Assert.Contains("Missing required tool argument 'range.end'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReturnsError_ForNestedUnexpectedProperty()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "calendar.lookup",
            "Lookup calendar entries",
            "{\"type\":\"object\",\"properties\":{\"range\":{\"type\":\"object\",\"properties\":{\"start\":{\"type\":\"string\"}},\"additionalProperties\":false}},\"additionalProperties\":false}",
            "builtin",
            1000);

        var result = validator.Validate(tool, "{\"range\":{\"start\":\"2026-03-31T08:00:00Z\",\"timezone\":\"UTC\"}}");

        Assert.False(result.IsValid);
        Assert.Contains("Unexpected tool argument 'range.timezone'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReturnsError_ForNestedArrayItemTypeMismatch()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "text_concat",
            "Join strings",
            "{\"type\":\"object\",\"properties\":{\"parts\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"parts\"],\"additionalProperties\":false}",
            "builtin",
            1000);

        var result = validator.Validate(tool, "{\"parts\":[\"a\",2,\"c\"]}");

        Assert.False(result.IsValid);
        Assert.Contains("tool argument 'parts[1]' must be of type 'string'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_UsesExternalCommandParametersSchema()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "echo_json",
            "Echoes the message",
            null,
            "external",
            1000,
            Command: new ExternalToolCommand(
                Path: "echo_json.sh",
                ParametersSchema: "{\"type\":\"object\",\"properties\":{\"message\":{\"type\":\"string\"}},\"required\":[\"message\"],\"additionalProperties\":false}"));

        var result = validator.Validate(tool, "{\"message\":\"hello\"}");

        Assert.True(result.IsValid);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_RejectsEmptyOrBlankRequiredString(string path)
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "folder_view",
            "List a folder",
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\",\"minLength\":1,\"pattern\":\"\\\\S\"}},\"required\":[\"path\"],\"additionalProperties\":false}",
            "builtin",
            1000);

        var result = validator.Validate(tool, JsonSerializer.Serialize(new { path }));

        Assert.False(result.IsValid);
        Assert.Equal("path", result.ArgumentPath);
        Assert.Contains(result.ErrorCode!, new[] { "string_too_short", "pattern_mismatch" });
    }

    [Fact]
    public void Validate_EnforcesStringArrayAndNumericBounds()
    {
        var validator = new ToolArgumentValidator();
        var tool = new ToolDefinition(
            "bounded",
            "Validate bounds",
            "{\"type\":\"object\",\"properties\":{\"label\":{\"type\":\"string\",\"maxLength\":3},\"items\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":2,\"items\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":5}}},\"required\":[\"label\",\"items\"],\"additionalProperties\":false}",
            "builtin",
            1000);

        var longString = validator.Validate(tool, "{\"label\":\"long\",\"items\":[1]}");
        var emptyArray = validator.Validate(tool, "{\"label\":\"ok\",\"items\":[]}");
        var largeNumber = validator.Validate(tool, "{\"label\":\"ok\",\"items\":[6]}");
        var tooManyItems = validator.Validate(tool, "{\"label\":\"ok\",\"items\":[1,2,3]}");

        Assert.Equal("string_too_long", longString.ErrorCode);
        Assert.Equal("array_too_short", emptyArray.ErrorCode);
        Assert.Equal("number_above_maximum", largeNumber.ErrorCode);
        Assert.Equal("items[0]", largeNumber.ArgumentPath);
        Assert.Equal("array_too_long", tooManyItems.ErrorCode);
    }
}
