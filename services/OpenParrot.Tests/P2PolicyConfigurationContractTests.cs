using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using OpenParrot.Shared.Configuration;
using Xunit;

namespace OpenParrot.Tests;

[Collection(ProcessEnvironmentTestCollection.Name)]
public sealed class P2PolicyConfigurationContractTests
{
    private const string EstimatedCostKey = "OpenParrot:Session:UsageValidation:MaximumEstimatedCost";
    private const string EstimatedCostAlias = "OpenParrot:Session:UsageValidation:MaximumEstimatedCostUsd";

    [Fact]
    public void EveryTypedP2Option_IsInDeploymentTemplateAndDocumentation()
    {
        var root = FindRepositoryRoot();
        var optionFiles = Directory.EnumerateFiles(Path.Combine(root, "services"), "*PolicyOptions.cs", SearchOption.AllDirectories);
        var keys = optionFiles
            .SelectMany(ExtractPolicyKeys)
            .Select(key => key == EstimatedCostAlias ? EstimatedCostKey : key)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();

        using var policy = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            root, "deployments", "common", "operations", "openparrot-policy.example.json")));
        var templateKeys = Flatten(policy.RootElement).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(keys);
        Assert.All(keys, key => Assert.Contains(key, templateKeys));
        Assert.DoesNotContain(EstimatedCostAlias, templateKeys);

        var documentation = File.ReadAllText(Path.Combine(root, "docs", "configuration", "p2-policy-configuration.md"));
        foreach (var family in new[] { "Identity", "Session", "Retention", "Audit", "Limits", "Backup" })
            Assert.Contains($"OpenParrot:{family}", documentation, StringComparison.Ordinal);

        var compose = File.ReadAllText(Path.Combine(root, "deployments", "common", "compose", "secure.yml"));
        Assert.Contains("${OPENPARROT_POLICY_CONFIG_PATH:?", compose, StringComparison.Ordinal);
        Assert.Contains(":/etc/openparrot/policy.json:ro", compose, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("125", null, "125")]
    [InlineData(null, "250", "250")]
    [InlineData("125", "250", "125")]
    [InlineData("125", "invalid", "125")]
    [InlineData("0.01", null, "0.01")]
    [InlineData(null, "1000000", "1000000")]
    public void SessionEstimatedCost_AcceptsCanonicalOrAlias_WithCanonicalPrecedence(
        string? canonical, string? alias, string expected)
    {
        var policy = new OpenParrot.Session.Services.SessionPolicyOptions(EstimatedCostConfiguration(canonical, alias));
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), policy.MaximumEstimatedCost);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "250")]
    [InlineData("invalid", "250")]
    [InlineData(null, "invalid")]
    [InlineData("0", null)]
    [InlineData(null, "-1")]
    [InlineData("1000001", null)]
    public void SessionEstimatedCost_RejectsMissingInvalidAndOutOfRangeValues(string? canonical, string? alias)
    {
        Assert.Throws<InvalidOperationException>(() =>
            new OpenParrot.Session.Services.SessionPolicyOptions(EstimatedCostConfiguration(canonical, alias)));
    }

    private static IConfiguration EstimatedCostConfiguration(string? canonical, string? alias)
    {
        var values = new Dictionary<string, string?>(P2PolicyTestValues.ExamplePolicySettings())
        {
            [EstimatedCostKey] = canonical,
            [EstimatedCostAlias] = alias
        };
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void EnvironmentOverride_WinsOverPolicyJson()
    {
        var path = Path.Combine(Path.GetTempPath(), $"openparrot-policy-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{\"OpenParrot\":{\"Limits\":{\"Http\":{\"AuthBodyBytes\":16384}}}}");
        var priorPath = Environment.GetEnvironmentVariable(OpenParrotPolicyConfiguration.PolicyPathEnvironmentVariable);
        var priorOverride = Environment.GetEnvironmentVariable("OPENPARROT__Limits__Http__AuthBodyBytes");
        try
        {
            Environment.SetEnvironmentVariable(OpenParrotPolicyConfiguration.PolicyPathEnvironmentVariable, path);
            Environment.SetEnvironmentVariable("OPENPARROT__Limits__Http__AuthBodyBytes", "32768");
            var configuration = new ConfigurationManager();
            OpenParrotPolicyConfiguration.AddPolicyFile(configuration);
            Assert.Equal("32768", configuration["OpenParrot:Limits:Http:AuthBodyBytes"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OpenParrotPolicyConfiguration.PolicyPathEnvironmentVariable, priorPath);
            Environment.SetEnvironmentVariable("OPENPARROT__Limits__Http__AuthBodyBytes", priorOverride);
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingAndInconsistentCapacityValues_FailStartupValidation()
    {
        Assert.Throws<InvalidOperationException>(() => new OpenParrotCapacityPolicyOptions(new ConfigurationBuilder().Build()));
        var values = CapacityValues();
        values["OpenParrot:Limits:Http:AuthBodyBytes"] = "65537";
        Assert.Throws<InvalidOperationException>(() => new OpenParrotCapacityPolicyOptions(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    private static Dictionary<string, string?> CapacityValues()
    {
        var policy = P2PolicyTestValues.CapacityPolicy();
        return new Dictionary<string, string?>
        {
            ["OpenParrot:Limits:Http:AuthBodyBytes"] = policy.AuthBodyBytes.ToString(),
            ["OpenParrot:Limits:Http:AuthBodyCeilingBytes"] = policy.AuthBodyCeilingBytes.ToString(),
            ["OpenParrot:Limits:Http:JsonBodyBytes"] = policy.JsonBodyBytes.ToString(),
            ["OpenParrot:Limits:Http:JsonBodyCeilingBytes"] = policy.JsonBodyCeilingBytes.ToString(),
            ["OpenParrot:Limits:Http:ApiResponseBytes"] = policy.ApiResponseBytes.ToString(),
            ["OpenParrot:Limits:Http:ApiResponseCeilingBytes"] = policy.ApiResponseCeilingBytes.ToString(),
            ["OpenParrot:Limits:Http:ExternalErrorBodyBytes"] = policy.ExternalErrorBodyBytes.ToString(),
            ["OpenParrot:Limits:Attachments:Count"] = policy.AttachmentCount.ToString(),
            ["OpenParrot:Limits:Attachments:CountCeiling"] = policy.AttachmentCountCeiling.ToString(),
            ["OpenParrot:Limits:Attachments:PerItemBytes"] = policy.AttachmentBytes.ToString(),
            ["OpenParrot:Limits:Attachments:PerItemCeilingBytes"] = policy.AttachmentBytesCeiling.ToString(),
            ["OpenParrot:Limits:Attachments:DecodedTotalBytes"] = policy.AttachmentTotalBytes.ToString(),
            ["OpenParrot:Limits:Attachments:DecodedTotalCeilingBytes"] = policy.AttachmentTotalCeilingBytes.ToString(),
            ["OpenParrot:Limits:Attachments:PerUserBytes"] = policy.PerUserAttachmentBytes.ToString(),
            ["OpenParrot:Limits:Attachments:PerUserCeilingBytes"] = policy.PerUserAttachmentCeilingBytes.ToString(),
            ["OpenParrot:Limits:Tools:VisibleTextBytes"] = policy.ToolVisibleTextBytes.ToString(),
            ["OpenParrot:Limits:Tools:VisibleTextCeilingBytes"] = policy.ToolVisibleTextCeilingBytes.ToString(),
            ["OpenParrot:Limits:Tools:WorkspacePreviewBytes"] = policy.WorkspacePreviewBytes.ToString(),
            ["OpenParrot:Limits:Tools:WorkspaceSearchFileBytes"] = policy.WorkspaceSearchFileBytes.ToString(),
            ["OpenParrot:Limits:Tools:WorkspaceImportTextBytes"] = policy.WorkspaceImportTextBytes.ToString(),
            ["OpenParrot:Limits:Tools:WorkspaceSearchCandidateCount"] = policy.WorkspaceSearchCandidateCount.ToString(),
            ["OpenParrot:Limits:Storage:PerUserWorkspaceBytes"] = policy.PerUserWorkspaceBytes.ToString(),
            ["OpenParrot:Limits:Storage:PerUserWorkspaceCeilingBytes"] = policy.PerUserWorkspaceCeilingBytes.ToString(),
            ["OpenParrot:Limits:Storage:WarningPercent"] = policy.StorageWarningPercent.ToString(),
            ["OpenParrot:Limits:Storage:CriticalPercent"] = policy.StorageCriticalPercent.ToString(),
            ["OpenParrot:Limits:Storage:GlobalWriteReservePercent"] = policy.GlobalWriteReservePercent.ToString(),
            ["OpenParrot:Limits:Storage:GlobalWriteReserveBytes"] = policy.GlobalWriteReserveBytes.ToString(),
            ["OpenParrot:Limits:Storage:GlobalFreeAlertPercent"] = policy.GlobalFreeAlertPercent.ToString()
        };
    }

    private static IEnumerable<string> ExtractPolicyKeys(string path)
    {
        var source = File.ReadAllText(path);
        var roots = Regex.Matches(source, "const\\s+string\\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\\s*=\\s*\"(?<value>OpenParrot:[^\"]+)\"")
            .ToDictionary(match => match.Groups["name"].Value, match => match.Groups["value"].Value, StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(source, "\"(?<key>OpenParrot:[^\"]+)\""))
        {
            var key = match.Groups["key"].Value;
            if (!roots.ContainsValue(key) && !key.Contains('{') && !key.EndsWith(':')) yield return key;
        }

        foreach (Match match in Regex.Matches(source, "\\$\"\\{(?<root>[A-Za-z_][A-Za-z0-9_]*)\\}(?<suffix>:?[A-Za-z][A-Za-z0-9]*)\""))
        {
            if (roots.TryGetValue(match.Groups["root"].Value, out var root))
                yield return root + match.Groups["suffix"].Value;
        }
    }

    private static IEnumerable<string> Flatten(JsonElement element, string prefix = "")
    {
        foreach (var property in element.EnumerateObject())
        {
            var key = string.IsNullOrEmpty(prefix) ? property.Name : $"{prefix}:{property.Name}";
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var child in Flatten(property.Value, key)) yield return child;
            }
            else yield return key;
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "services", "OpenParrot.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentTestCollection
{
    public const string Name = "Process environment serial";
}
