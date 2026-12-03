using System.Net;
using OpenParrot.Route.Services;
using Xunit;

namespace OpenParrot.Tests;

public sealed class HttpFailureSanitizerTests
{
    [Fact]
    public async Task DescribeAsync_ReturnsGenericError_WhenBodyIsJsonString()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("\"plain string error\"")
        };

        var result = await HttpFailureSanitizer.DescribeAsync(response, CancellationToken.None);

        Assert.Equal("status=400; error=upstream_error", result);
    }

    [Fact]
    public async Task DescribeAsync_RedactsMessage_WhenBodyContainsStructuredError()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("{" +
                "\"error\":{" +
                "\"code\":502," +
                "\"message\":\"secret body\"}}")
        };

        var result = await HttpFailureSanitizer.DescribeAsync(response, CancellationToken.None);

        Assert.Contains("status=502", result, StringComparison.Ordinal);
        Assert.Contains("errorCode=502", result, StringComparison.Ordinal);
        Assert.Contains("message=redacted", result, StringComparison.Ordinal);
        Assert.DoesNotContain("secret body", result, StringComparison.Ordinal);
    }
}