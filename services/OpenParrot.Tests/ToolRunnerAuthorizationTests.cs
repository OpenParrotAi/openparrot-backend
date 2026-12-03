using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenParrot.ToolRunner;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ToolRunnerAuthorizationTests
{
    [Theory]
    [InlineData("controller")]
    [InlineData("worker")]
    [InlineData("launcher")]
    public void ReleaseLock_PreventsEveryRoleFromStarting(string role)
    {
        using var factory = new DisabledFactory(role);
        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("external_tools_disabled", error.Message);
    }

    private sealed class DisabledFactory(string role) : WebApplicationFactory<ToolRunnerExecutionCoordinator>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("OpenParrot:ToolRunner:Role", role);
            builder.UseSetting("OpenParrot:Tools:AllowSettingsExternalTools", "true");
        }
    }
}
