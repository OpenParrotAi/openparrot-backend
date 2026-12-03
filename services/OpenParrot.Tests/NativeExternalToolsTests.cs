using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class NativeExternalToolsTests
{
    [Fact]
    public void ServiceGrants_ExcludeNativeToolsEvenWithLegacyConfiguration()
    {
        var native = new[] { OpenParrotCapabilities.ToolsWrite, OpenParrotCapabilities.ToolsConfigure,
            OpenParrotCapabilities.ToolSignersManage, OpenParrotCapabilities.ToolRunnerInvoke, OpenParrotCapabilities.ToolsRuntimeUse };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Security:Services:route:Scopes"] = string.Join(',', native) + ",TOOLS.WRITE,tool-runner.invoke," + OpenParrotCapabilities.McpRuntimeUse
        }).Build();
        var scopes = OpenParrotServicePrincipals.Scopes(config, OpenParrotServicePrincipals.Route);
        Assert.Equal(OpenParrotCapabilities.McpRuntimeUse, scopes);
        Assert.DoesNotContain(OpenParrotServicePrincipals.ToolRunner, OpenParrotServicePrincipals.All);
        Assert.False(NativeExternalTools.IsAvailable);
    }
}
