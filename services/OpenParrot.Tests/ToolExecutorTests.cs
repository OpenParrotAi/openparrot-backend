using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Route.Data;
using OpenParrot.Route.Services;
using OpenParrot.Route.Services.Tools.Contracts;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Llm;
using Xunit;

namespace OpenParrot.Tests;

[Collection(ToolExecutorTestCollection.Name)]
public sealed partial class ToolExecutorTests
{
    private static readonly ToolDefinition VirusScanTestDefinition = new(
        "virus_scan",
        "Retained malware scan implementation used only by focused tests.",
        """{"type":"object","properties":{"path":{"type":"string","minLength":1,"pattern":"\\S"},"recursive":{"type":"boolean"},"maxFileBytes":{"type":"integer","minimum":1}},"required":["path"],"additionalProperties":false}""",
        "builtin",
        60000,
        RiskLevel: "low");

    [Fact]
    public async Task ExecuteAsync_ReturnsMathSum_ForMathAddTool()
    {
        var tool = new ToolDefinition(
            "math_add",
            "Add two numbers",
            "{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"number\"},\"b\":{\"type\":\"number\"}},\"required\":[\"a\",\"b\"],\"additionalProperties\":false}",
            "builtin",
            1000);
        var executor = CreateExecutor([tool]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-1",
            ToolName: "math_add",
            ArgumentsJson: "{\"a\":4.5,\"b\":5.5}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"sum\":10", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsConcatenatedText_ForTextConcatTool()
    {
        var tool = new ToolDefinition(
            "text_concat",
            "Join text values",
            "{\"type\":\"object\",\"properties\":{\"parts\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"separator\":{\"type\":\"string\"}},\"required\":[\"parts\"],\"additionalProperties\":false}",
            "builtin",
            1000);
        var executor = CreateExecutor([tool]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-1",
            ToolName: "text_concat",
            ArgumentsJson: "{\"parts\":[\"hello\",\"world\"],\"separator\":\" \"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("hello world", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsItemCount_ForArrayCountTool()
    {
        var tool = new ToolDefinition(
            "array_count",
            "Count array items",
            "{\"type\":\"object\",\"properties\":{\"items\":{\"type\":\"array\"}},\"required\":[\"items\"],\"additionalProperties\":false}",
            "builtin",
            1000);
        var executor = CreateExecutor([tool]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-1",
            ToolName: "array_count",
            ArgumentsJson: "{\"items\":[\"a\",\"b\",\"c\"]}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"count\":3", result.ResultJson, StringComparison.Ordinal);
    }

#if false // Route vault filesystem tests were replaced by Workspace API integration tests in P1-07.
    [Fact]
    public async Task ExecuteAsync_ReadsVaultNote_FromConfiguredUserVault()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-tool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(vaultRoot, "Projects"));
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, "Projects", "Plan.md"), "# Plan\n\nFind the bright thread.");

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_read_note"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readOnly"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-read",
                ToolCallId: "call-vault-read",
                ToolName: "vault_read_note",
                ArgumentsJson: "{\"path\":\"Projects/Plan.md\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("Projects/Plan.md", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("bright thread", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(vaultRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_SearchesVaultNotes_WithinCurrentUserVaultOnly()
    {
        var parentRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-search-{Guid.NewGuid():N}");
        var vaultRoot = Path.Combine(parentRoot, "Vault");
        var outsideRoot = Path.Combine(parentRoot, "Outside");
        Directory.CreateDirectory(Path.Combine(vaultRoot, "Projects"));
        Directory.CreateDirectory(Path.Combine(vaultRoot, "Private"));
        Directory.CreateDirectory(Path.Combine(vaultRoot, ".obsidian"));
        Directory.CreateDirectory(outsideRoot);
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, "Projects", "Plan.md"), "# Plan\n\nFind the bright thread.");
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, "Private", "Hidden.md"), "bright thread private");
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, ".obsidian", "Workspace.md"), "bright thread config");
        await File.WriteAllTextAsync(Path.Combine(outsideRoot, "Outside.md"), "bright thread outside");

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_search"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings",
                    ["OpenParrot:Tools:WorkspaceRoot"] = parentRoot
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readOnly"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-search",
                ToolCallId: "call-vault-search",
                ToolName: "vault_search",
                ArgumentsJson: "{\"query\":\"bright thread\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("Projects/Plan.md", result.ResultJson, StringComparison.Ordinal);
            Assert.DoesNotContain("Private/Hidden.md", result.ResultJson, StringComparison.Ordinal);
            Assert.DoesNotContain(".obsidian/Workspace.md", result.ResultJson, StringComparison.Ordinal);
            Assert.DoesNotContain("Outside.md", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(parentRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_SearchSkipsFormerDrawingContents()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-canvas-search-{Guid.NewGuid():N}");
        Directory.CreateDirectory(vaultRoot);
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, "Map.excalidraw"), CreateCanvasJson("canvas needle route"));

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_search"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readOnly"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-canvas-search",
                ToolCallId: "call-vault-canvas-search",
                ToolName: "vault_search",
                ArgumentsJson: "{\"query\":\"needle\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.DoesNotContain("Map.excalidraw", result.ResultJson, StringComparison.Ordinal);
            Assert.DoesNotContain("canvas needle route", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(vaultRoot, recursive: true);
        }
    }

    [Fact]
    public void BuiltInCatalog_DoesNotOfferRemovedCanvasTool()
    {
        Assert.False(OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary().ContainsKey("vault_read_canvas"));
    }

    [Fact]
    public async Task ExecuteAsync_ListsFormerDrawingsAsFiles()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-canvas-list-{Guid.NewGuid():N}");
        Directory.CreateDirectory(vaultRoot);
        await File.WriteAllTextAsync(Path.Combine(vaultRoot, "Map.excalidraw"), CreateCanvasJson("canvas context"));

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_list_folder"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readOnly"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-canvas-list",
                ToolCallId: "call-vault-canvas-list",
                ToolName: "vault_list_folder",
                ArgumentsJson: "{}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("Map.excalidraw", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"kind\":\"file\"", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(vaultRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RespectsMaxResults_ForVaultSearch()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-search-{Guid.NewGuid():N}");
        Directory.CreateDirectory(vaultRoot);
        for (var i = 0; i < 5; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(vaultRoot, $"Note{i}.md"), "shared needle");
        }

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_search"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readOnly"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-search-max",
                ToolCallId: "call-vault-search-max",
                ToolName: "vault_search",
                ArgumentsJson: "{\"query\":\"shared needle\",\"maxResults\":2}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"count\":2", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(vaultRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RequiresUserContext_ForVaultSearch()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-search-{Guid.NewGuid():N}");
        Directory.CreateDirectory(vaultRoot);

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_search"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readOnly"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-search-no-user",
                ToolCallId: "call-vault-search-no-user",
                ToolName: "vault_search",
                ArgumentsJson: "{\"query\":\"needle\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("user context", result.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(vaultRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsDisabledProfile_ForVaultSearch()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-search-{Guid.NewGuid():N}");
        Directory.CreateDirectory(vaultRoot);

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_search"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readOnly", enabled: false));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-search-disabled",
                ToolCallId: "call-vault-search-disabled",
                ToolName: "vault_search",
                ArgumentsJson: "{\"query\":\"needle\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("disabled", result.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(vaultRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsVaultTraversal()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-tool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(vaultRoot);

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_read_note"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readOnly"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-traversal",
                ToolCallId: "call-vault-traversal",
                ToolName: "vault_read_note",
                ArgumentsJson: "{\"path\":\"../outside.md\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("vault_path_denied", result.Failure?.Code);
            Assert.Equal(ToolExecutionFailureKind.PolicyDenied, result.FailureKind);
        }
        finally
        {
            Directory.Delete(vaultRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsVaultWrite_WhenProfileIsReadOnly()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-tool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(vaultRoot);

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_create_note"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readOnly"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-readonly",
                ToolCallId: "call-vault-readonly",
                ToolName: "vault_create_note",
                ArgumentsJson: "{\"path\":\"Inbox/New.md\",\"content\":\"hello\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("read-only", result.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(vaultRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DeletesVaultNote_WhenWriteAllowed()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-tool-{Guid.NewGuid():N}");
        var notePath = Path.Combine(vaultRoot, "Inbox", "DeleteMe.md");
        Directory.CreateDirectory(Path.GetDirectoryName(notePath)!);
        await File.WriteAllTextAsync(notePath, "temporary note");

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_delete_note"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readWrite"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-delete-note",
                ToolCallId: "call-vault-delete-note",
                ToolName: "vault_delete_note",
                ArgumentsJson: "{\"path\":\"Inbox/DeleteMe.md\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"deleted\":true", result.ResultJson, StringComparison.Ordinal);
            Assert.False(File.Exists(notePath));
        }
        finally
        {
            Directory.Delete(vaultRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_AppendsVaultNote_AtEndByDefault()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-tool-{Guid.NewGuid():N}");
        var notePath = Path.Combine(vaultRoot, "Inbox", "Note.md");
        Directory.CreateDirectory(Path.GetDirectoryName(notePath)!);
        await File.WriteAllTextAsync(notePath, "hello");

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_append_note"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readWrite"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-append-note-end",
                ToolCallId: "call-vault-append-note-end",
                ToolName: "vault_append_note",
                ArgumentsJson: "{\"path\":\"Inbox/Note.md\",\"content\":\" world\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"position\":\"end\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Equal("hello world", await File.ReadAllTextAsync(notePath));
        }
        finally
        {
            if (Directory.Exists(vaultRoot))
            {
                Directory.Delete(vaultRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExecuteAsync_AppendsVaultNote_AtStart_WhenPositionIsStart()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-tool-{Guid.NewGuid():N}");
        var notePath = Path.Combine(vaultRoot, "Inbox", "Note.md");
        Directory.CreateDirectory(Path.GetDirectoryName(notePath)!);
        await File.WriteAllTextAsync(notePath, "world");

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_append_note"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readWrite"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-append-note-start",
                ToolCallId: "call-vault-append-note-start",
                ToolName: "vault_append_note",
                ArgumentsJson: "{\"path\":\"Inbox/Note.md\",\"content\":\"hello \",\"position\":\"start\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"position\":\"start\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Equal("hello world", await File.ReadAllTextAsync(notePath));
        }
        finally
        {
            if (Directory.Exists(vaultRoot))
            {
                Directory.Delete(vaultRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExecuteAsync_PrependsVaultNote_CreatesFileWhenMissing()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-tool-{Guid.NewGuid():N}");
        var notePath = Path.Combine(vaultRoot, "Inbox", "BrandNew.md");
        Directory.CreateDirectory(Path.GetDirectoryName(notePath)!);

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_append_note"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readWrite"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-append-note-start-create",
                ToolCallId: "call-vault-append-note-start-create",
                ToolName: "vault_append_note",
                ArgumentsJson: "{\"path\":\"Inbox/BrandNew.md\",\"content\":\"fresh content\",\"position\":\"start\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"position\":\"start\"", result.ResultJson, StringComparison.Ordinal);
            Assert.True(File.Exists(notePath));
            Assert.Equal("fresh content", await File.ReadAllTextAsync(notePath));
        }
        finally
        {
            if (Directory.Exists(vaultRoot))
            {
                Directory.Delete(vaultRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsInvalidPosition_ForVaultAppendNote()
    {
        var vaultRoot = Path.Combine(Path.GetTempPath(), $"openparrot-vault-tool-{Guid.NewGuid():N}");
        var notePath = Path.Combine(vaultRoot, "Inbox", "Note.md");
        Directory.CreateDirectory(Path.GetDirectoryName(notePath)!);
        await File.WriteAllTextAsync(notePath, "hello");

        try
        {
            var tool = OpenParrot.Shared.Tools.BuiltInToolCatalog.CreateDictionary()["vault_append_note"];
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings"
                },
                CreateVaultProfileHttpClientFactory(vaultRoot, accessMode: "readWrite"));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vault-append-note-bad-position",
                ToolCallId: "call-vault-append-note-bad-position",
                ToolName: "vault_append_note",
                ArgumentsJson: "{\"path\":\"Inbox/Note.md\",\"content\":\" world\",\"position\":\"middle\"}",
                UserId: "user-alpha"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("position", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("hello", await File.ReadAllTextAsync(notePath));
        }
        finally
        {
            if (Directory.Exists(vaultRoot))
            {
                Directory.Delete(vaultRoot, recursive: true);
            }
        }
    }

#endif
    [Fact]
    public async Task ExecuteAsync_ForwardsVaultWriteFile_ToSelectedManagedWorkspace()
    {
        var profile = new UserVaultProfile(
            UserId: "user-alpha",
            WorkspaceId: "11111111-1111-4111-8111-111111111111",
            DisplayName: "Test Vault",
            IsRuntimePersonalVault: true,
            Enabled: true,
            AccessMode: "readWrite",
            InstructionsMarkdown: string.Empty,
            DefaultInboxFolder: null,
            TemplatesFolder: null,
            AllowedWriteFolders: [],
            DeniedFolders: [],
            LinkStyle: "wikilink",
            ConflictPolicy: "append",
            UpdatedAt: DateTimeOffset.UtcNow);
        string? forwardedBody = null;
        var httpClientFactory = new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/users/user-alpha/vault")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(profile) };
            }

            if (request.RequestUri?.AbsolutePath.EndsWith("/vault-tools/vault_write_file", StringComparison.Ordinal) == true)
            {
                forwardedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new WorkspaceVaultToolResponse("{\"path\":\"Exports/data.csv\",\"created\":true}"))
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })));
        var tool = BuiltInToolCatalog.All.Single(candidate => candidate.Name == "vault_write_file");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings",
                ["OpenParrot:WorkspaceBaseUrl"] = "http://workspace"
            },
            httpClientFactory);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-vault-write-file",
            ToolCallId: "call-vault-write-file",
            ToolName: tool.Name,
            ArgumentsJson: "{\"path\":\"Exports/data.csv\",\"content\":\"a,b\",\"overwrite\":false}",
            UserId: "user-alpha"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("Exports/data.csv", result.ResultJson, StringComparison.Ordinal);
        Assert.NotNull(forwardedBody);
        using var forwarded = JsonDocument.Parse(forwardedBody!);
        var argumentsJson = forwarded.RootElement.GetProperty("argumentsJson").GetString();
        Assert.Contains("\"overwrite\":false", argumentsJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, ToolExecutionFailureKind.InvalidArguments, "workspace_vault_arguments_invalid")]
    [InlineData(HttpStatusCode.NotFound, ToolExecutionFailureKind.InvalidResource, "workspace_vault_resource_unavailable")]
    [InlineData(HttpStatusCode.Conflict, ToolExecutionFailureKind.Conflict, "workspace_vault_conflict")]
    public async Task ExecuteAsync_ReturnsCorrectableFailure_ForRecoverableWorkspaceVaultResponse(
        HttpStatusCode statusCode,
        ToolExecutionFailureKind expectedKind,
        string expectedCode)
    {
        const string upstreamDetails = "sensitive upstream vault details";
        var tool = BuiltInToolCatalog.All.Single(candidate => candidate.Name == "vault_list_folder");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings",
                ["OpenParrot:WorkspaceBaseUrl"] = "http://workspace"
            },
            CreateWorkspaceVaultFailureHttpClientFactory(statusCode, upstreamDetails));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-vault-recovery",
            ToolCallId: "call-vault-recovery",
            ToolName: tool.Name,
            ArgumentsJson: "{\"path\":\"missing\"}",
            UserId: "user-alpha"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(expectedKind, result.FailureKind);
        Assert.NotNull(result.Failure);
        Assert.Equal(expectedCode, result.Failure.Code);
        Assert.True(result.Failure.IsModelCorrectable);
        Assert.DoesNotContain(upstreamDetails, result.SafeError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, ToolExecutionFailureKind.PolicyDenied, "workspace_vault_policy_denied")]
    [InlineData(HttpStatusCode.InternalServerError, ToolExecutionFailureKind.Internal, "workspace_vault_operation_failed")]
    public async Task ExecuteAsync_ReturnsTerminalFailure_ForNonRecoverableWorkspaceVaultResponse(
        HttpStatusCode statusCode,
        ToolExecutionFailureKind expectedKind,
        string expectedCode)
    {
        const string upstreamDetails = "sensitive upstream vault details";
        var tool = BuiltInToolCatalog.All.Single(candidate => candidate.Name == "vault_list_folder");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings",
                ["OpenParrot:WorkspaceBaseUrl"] = "http://workspace"
            },
            CreateWorkspaceVaultFailureHttpClientFactory(statusCode, upstreamDetails));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-vault-terminal",
            ToolCallId: "call-vault-terminal",
            ToolName: tool.Name,
            ArgumentsJson: "{\"path\":\"blocked\"}",
            UserId: "user-alpha"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(expectedKind, result.FailureKind);
        Assert.NotNull(result.Failure);
        Assert.Equal(expectedCode, result.Failure.Code);
        Assert.False(result.Failure.IsModelCorrectable);
        Assert.Null(result.Failure.RecoveryHint);
        Assert.DoesNotContain(upstreamDetails, result.SafeError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsValidationError_ForUnexpectedArgument()
    {
        var tool = new ToolDefinition(
            "math_add",
            "Add two numbers",
            "{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"number\"},\"b\":{\"type\":\"number\"}},\"required\":[\"a\",\"b\"],\"additionalProperties\":false}",
            "builtin",
            1000);
        var executor = CreateExecutor([tool]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-1",
            ToolName: "math_add",
            ArgumentsJson: "{\"a\":4,\"b\":5,\"c\":6}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Unexpected tool argument 'c'", result.Error, StringComparison.Ordinal);
        Assert.Equal(ToolExecutionFailureKind.InvalidArguments, result.FailureKind);
    }

    [Fact]
    public void BuiltInToolCatalog_UsesCanonicalCurrentModelGuidance()
    {
        Assert.All(BuiltInToolCatalog.All, tool =>
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            Assert.DoesNotContain("[System]", tool.Description, StringComparison.Ordinal);
            Assert.DoesNotContain("Nutze ", tool.Description, StringComparison.Ordinal);
            Assert.DoesNotContain("Arbeite ", tool.Description, StringComparison.Ordinal);
        });

        var fileWrite = BuiltInToolCatalog.All.Single(tool => tool.Name == "file_write");
        Assert.Contains("current node output directory", fileWrite.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("logical workflow://", fileWrite.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("personal vault", fileWrite.Description, StringComparison.OrdinalIgnoreCase);

        var vaultWriteFile = BuiltInToolCatalog.All.Single(tool => tool.Name == "vault_write_file");
        Assert.Contains("overwrite defaults to false", vaultWriteFile.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"default\":false", vaultWriteFile.JsonSchema, StringComparison.Ordinal);

        var vaultListFolder = BuiltInToolCatalog.All.Single(tool => tool.Name == "vault_list_folder");
        Assert.Contains("omit path or use '.'", vaultListFolder.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"default\":\".\"", vaultListFolder.JsonSchema, StringComparison.Ordinal);

        var userQuestion = BuiltInToolCatalog.All.Single(tool => tool.Name == "user_question");
        Assert.Contains("Schedule questions are persisted", userQuestion.Description, StringComparison.Ordinal);
        Assert.Contains("Answer and Skip resume", userQuestion.Description, StringComparison.Ordinal);
        Assert.Contains("Stop cancels", userQuestion.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ChannelKind.App, "file_write")]
    [InlineData(ChannelKind.Web, "file_write")]
    [InlineData(ChannelKind.Telegram, "file_write")]
    [InlineData(ChannelKind.Schedule, "file_write")]
    [InlineData(ChannelKind.App, "file_attach")]
    public async Task ExecuteAsync_RejectsGenericTextWrites_ForUserScopedNonWorkflowRuns(ChannelKind channel, string toolName)
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-personal-vault-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var tool = BuiltInToolCatalog.All.Single(candidate => candidate.Name == toolName);
            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?> { ["OpenParrot:Tools:WorkspaceRoot"] = root });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: channel,
                RunId: "run-user-file",
                ToolCallId: "call-user-file",
                ToolName: toolName,
                ArgumentsJson: "{\"path\":\"misplaced.txt\",\"content\":\"personal\"}",
                UserId: "user-1",
                DelegationOwnerAgentId: "owner-agent"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(ToolExecutionFailureKind.PolicyDenied, result.FailureKind);
            Assert.Equal("personal_vault_required", result.Failure?.Code);
            Assert.Contains("vault_write_file", result.Failure?.RecoveryHint, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "misplaced.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsVaultToolsRecoverably_ForWorkflowNodes()
    {
        var tool = BuiltInToolCatalog.All.Single(candidate => candidate.Name == "vault_info");
        var executor = CreateExecutor([tool]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "worker",
            Channel: ChannelKind.App,
            RunId: "run-workflow-vault",
            ToolCallId: "call-workflow-vault",
            ToolName: tool.Name,
            ArgumentsJson: "{}",
            UserId: "user-1",
            WorkflowArtifactPlanId: "plan-1",
            WorkflowArtifactNodeId: "node-1"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.PolicyDenied, result.FailureKind);
        Assert.Equal("workflow_node_vault_unavailable", result.Failure?.Code);
        Assert.True(result.Failure?.IsModelCorrectable);
        Assert.Contains("current node output directory", result.Failure?.RecoveryHint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ExecuteAsync_ReturnsCorrectableSafeFailure_ForBlankFolderViewPath(string path)
    {
        var folderView = BuiltInToolCatalog.All.Single(tool => tool.Name == "folder_view");
        var executor = CreateExecutor([folderView]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-folder-view-invalid",
            ToolCallId: "call-folder-view-invalid",
            ToolName: "folder_view",
            ArgumentsJson: JsonSerializer.Serialize(new { path })), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.InvalidArguments, result.FailureKind);
        Assert.NotNull(result.Failure);
        Assert.True(result.Failure.IsModelCorrectable);
        Assert.Equal("path", result.Failure.ArgumentPath);
        Assert.Contains("'.'", result.Failure.RecoveryHint, StringComparison.Ordinal);
        Assert.DoesNotContain("workspace root cannot", result.Failure.SafeMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsCorrectableFailure_WhenWorkflowNodeWritesOutsideOwnOutput()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), $"openparrot-workflow-write-recovery-{Guid.NewGuid():N}");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
            })
            .Build();
        var workspaceGuard = new OpenParrot.Route.Services.Tools.Workspace.WorkspacePathGuard(config);
        var artifactStore = new WorkflowArtifactStore(workspaceGuard);
        const string planId = "plan-write-recovery";
        const string nodeId = "node-current";

        try
        {
            var plan = new DelegationPlanEntity
            {
                PlanId = planId,
                OwnerAgentId = "jarvis",
                OwnerUserId = "user-1",
                Status = DelegationPlanStatus.Running.ToString(),
                UserPromptSnapshot = "write a result",
                CreatedAt = DateTimeOffset.UtcNow
            };
            var node = new DelegationNodeEntity
            {
                PlanId = planId,
                NodeId = nodeId,
                TargetAgentId = "jarvis",
                Task = "write a result",
                DependsOnJson = "[]",
                Status = DelegationNodeStatus.Running.ToString()
            };
            await artifactStore.EnsurePlanInitializedAsync(plan, CancellationToken.None);
            await artifactStore.PrepareNodeAsync(plan, node, [], CancellationToken.None);

            var fileWrite = BuiltInToolCatalog.All.Single(tool => tool.Name == "file_write");
            var executor = CreateExecutor(
                [fileWrite],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = workspaceRoot
                },
                workflowArtifactStore: artifactStore);
            var deniedPath = $"data/route/workflow-runs/{planId}/outputs/result.md";

            var denied = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-write-recovery",
                ToolCallId: "call-write-denied",
                ToolName: "file_write",
                ArgumentsJson: JsonSerializer.Serialize(new { path = deniedPath, content = "result" }),
                UserId: "user-1",
                WorkflowArtifactPlanId: planId,
                WorkflowArtifactNodeId: nodeId), CancellationToken.None);

            Assert.False(denied.Success);
            Assert.Equal(ToolExecutionFailureKind.PolicyDenied, denied.FailureKind);
            Assert.Equal("outside_workflow_write_scope", denied.Failure?.Code);
            Assert.True(denied.Failure?.IsModelCorrectable);
            Assert.Equal("path", denied.Failure?.ArgumentPath);
            Assert.Contains("current node output directory", denied.Failure?.RecoveryHint, StringComparison.Ordinal);
            Assert.DoesNotContain(planId, denied.SafeError, StringComparison.Ordinal);
            Assert.DoesNotContain(nodeId, denied.SafeError, StringComparison.Ordinal);
            Assert.False(File.Exists(workspaceGuard.ResolveWorkspacePath(deniedPath)));

            var correctedPath = $"data/route/workflow-runs/{planId}/nodes/{nodeId}/outputs/result.md";
            var corrected = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-write-recovery",
                ToolCallId: "call-write-corrected",
                ToolName: "file_write",
                ArgumentsJson: JsonSerializer.Serialize(new { path = correctedPath, content = "result" }),
                UserId: "user-1",
                WorkflowArtifactPlanId: planId,
                WorkflowArtifactNodeId: nodeId), CancellationToken.None);

            Assert.True(corrected.Success);
            Assert.Equal("result", await File.ReadAllTextAsync(workspaceGuard.ResolveWorkspacePath(correctedPath)));
        }
        finally
        {
            if (Directory.Exists(workspaceRoot))
            {
                Directory.Delete(workspaceRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExecuteAsync_SanitizesUnexpectedExceptionDetails()
    {
        const string secret = "secret-value-from-exception";
        var tool = new ToolDefinition(
            "throw_unexpected",
            "Throws for testing",
            "{\"type\":\"object\",\"additionalProperties\":false}",
            "builtin",
            1000);
        var executor = CreateExecutor(
            [tool],
            additionalBuiltinTool: new ThrowingBuiltinTool(tool.Name, secret));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-unexpected",
            ToolCallId: "call-unexpected",
            ToolName: tool.Name,
            ArgumentsJson: "{}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.Internal, result.FailureKind);
        Assert.Equal("tool_internal_error", result.Failure?.Code);
        Assert.False(result.Failure?.IsModelCorrectable);
        Assert.DoesNotContain(secret, result.SafeError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsValidationError_ForNestedArrayItemTypeMismatch()
    {
        var tool = new ToolDefinition(
            "text_concat",
            "Concatenate string parts",
            "{\"type\":\"object\",\"properties\":{\"parts\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"separator\":{\"type\":\"string\"}},\"required\":[\"parts\"],\"additionalProperties\":false}",
            "builtin",
            1000);
        var executor = CreateExecutor([tool]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-4",
            ToolName: "text_concat",
            ArgumentsJson: "{\"parts\":[\"a\",2],\"separator\":\"-\"}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("tool argument 'parts[1]' must be of type 'string'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsPolicyError_ForHighRiskTelegramTool()
    {
        var tool = new ToolDefinition(
            "calendar.delete",
            "Delete calendar entries",
            "{\"type\":\"object\"}",
            "builtin",
            1000,
            RiskLevel: "high");
        var executor = CreateExecutor(
            [tool],
            values: new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:Policy:Channels:Telegram:AllowedRiskLevels"] = "low"
            });

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.Telegram,
            RunId: "run-1",
            ToolCallId: "call-5",
            ToolName: "calendar.delete",
            ArgumentsJson: "{}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("risk level 'high' is blocked for channel 'Telegram'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsPolicyError_WhenRunnerIsBlockedForChannel()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-runner-channel-{Guid.NewGuid():N}");
        var commandsRoot = Path.Combine(root, "tools");
        Directory.CreateDirectory(commandsRoot);
        var scriptPath = Path.Combine(commandsRoot, "echo_args.sh");
        await File.WriteAllTextAsync(scriptPath, "#!/bin/sh\nprintf 'unused'\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            var tool = new ToolDefinition(
                "echo_args",
                "Echoes the argument.",
                null,
                "external",
                1000,
                RiskLevel: "low",
                Command: new ExternalToolCommand(
                    Path: "echo_args.sh",
                    ParametersSchema: "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                    Runner: "sh"));

            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:CommandsRoot"] = commandsRoot,
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Policy:Channels:Telegram:AllowedRunners"] = "exec"
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.Telegram,
                RunId: "run-runner-channel-block",
                ToolCallId: "call-runner-channel-block",
                ToolName: "echo_args",
                ArgumentsJson: "{}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("external_tools_disabled", result.Failure?.Code);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsPolicyError_WhenRunnerIsBlockedForRiskLevel()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-runner-risk-{Guid.NewGuid():N}");
        var commandsRoot = Path.Combine(root, "tools");
        Directory.CreateDirectory(commandsRoot);
        var scriptPath = Path.Combine(commandsRoot, "echo_args.sh");
        await File.WriteAllTextAsync(scriptPath, "#!/bin/sh\nprintf 'unused'\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            var tool = new ToolDefinition(
                "echo_args",
                "Echoes the argument.",
                null,
                "external",
                1000,
                RiskLevel: "medium",
                Command: new ExternalToolCommand(
                    Path: "echo_args.sh",
                    ParametersSchema: "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
                    Runner: "sh"));

            var executor = CreateExecutor(
                [tool],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:CommandsRoot"] = commandsRoot,
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Policy:RiskLevels:Medium:AllowedRunners"] = "exec"
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-runner-risk-block",
                ToolCallId: "call-runner-risk-block",
                ToolName: "echo_args",
                ArgumentsJson: "{}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("external_tools_disabled", result.Failure?.Code);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsRateLimitError_WhenAgentToolMinIntervalIsConfigured()
    {
        var tool = BuiltInToolCatalog.All.First(t => t.Name == "clock");
        var executor = CreateExecutor([tool], new Dictionary<string, string?>
        {
            ["OpenParrot:Tools:Policy:Agents:jarvis:Tools:clock:MinIntervalSeconds"] = "60"
        });
        var request = new ToolExecutionRequest("jarvis", ChannelKind.App, "run-rate", "call-1", "clock", "{}");
        var first = await executor.ExecuteAsync(request, CancellationToken.None);
        var second = await executor.ExecuteAsync(request with { ToolCallId = "call-2" }, CancellationToken.None);
        Assert.True(first.Success);
        Assert.False(second.Success);
        Assert.Equal("tool_rate_limited", second.Failure?.Code);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsConcurrencyError_WhenChannelToolLimitIsConfigured()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = CreateExecutor([new ToolDefinition("test_wait", "Wait", "{\"type\":\"object\"}", "builtin", 5000)],
            new Dictionary<string, string?> { ["OpenParrot:Tools:Policy:Channels:App:Tools:test_wait:MaxConcurrentExecutions"] = "1" },
            additionalBuiltinTool: new WaitingBuiltinTool(entered, release));
        var request = new ToolExecutionRequest("jarvis", ChannelKind.App, "run-concurrency", "call-1", "test_wait", "{}");
        var firstTask = executor.ExecuteAsync(request, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var second = await executor.ExecuteAsync(request with { ToolCallId = "call-2" }, CancellationToken.None);
            Assert.False(second.Success);
            Assert.Equal("tool_concurrency_limited", second.Failure?.Code);
        }
        finally { release.TrySetResult(); }
        Assert.True((await firstTask).Success);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsFileContent_ForExecuteFileReadTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "notes"));
        await File.WriteAllTextAsync(Path.Combine(root, "notes", "brief.txt"), "daily briefing");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_read")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-file-read",
                ToolName: "file_read",
                ArgumentsJson: "{\"path\":\"notes/brief.txt\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("daily briefing", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NormalizesAgentScopedSkillPath_ForFileReadTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-skill-alias-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "skills"));
        await File.WriteAllTextAsync(Path.Combine(root, "skills", "news-summary.md"), "skill body");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_read")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.Telegram,
                RunId: "run-skill-alias",
                ToolCallId: "call-skill-alias",
                ToolName: "file_read",
                ArgumentsJson: "{\"path\":\"agents/jarvis/skills/news-summary.md\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("skill body", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("skills/news-summary.md", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NormalizesVirtualWorkspaceAbsolutePath_ForFileReadTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-workspace-absolute-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "OpenParrot-Research", "wiki"));
        await File.WriteAllTextAsync(Path.Combine(root, "OpenParrot-Research", "wiki", "master-index.md"), "research index");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_read")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-workspace-absolute",
                ToolCallId: "call-workspace-absolute",
                ToolName: "file_read",
                ArgumentsJson: "{\"path\":\"/workspace/OpenParrot-Research/wiki/master-index.md\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("research index", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("OpenParrot-Research", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsDirectoryListing_WhenFileReadReceivesDirectoryPath()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-read-directory-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "OpenParrot-Research"));
        File.WriteAllText(Path.Combine(root, "OpenParrot-Research", "master-index.md"), "# Master Index");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_read")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-read-directory",
                ToolCallId: "call-read-directory",
                ToolName: "file_read",
                ArgumentsJson: "{\"path\":\"/workspace/OpenParrot-Research\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"entryType\":\"directory\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("master-index.md", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("folder_view", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsSettingsBackedSkillFileRead_WhenEnabled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-settings-standard-skill-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_read")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6395"
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-settings-standard-skill-read",
                ToolCallId: "call-settings-standard-skill-read",
                ToolName: "file_read",
                ArgumentsJson: "{\"path\":\"skills/morning-briefing.md\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("settings_skill_read", result.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsSettingsBackedMemoryFileRead_WhenEnabled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-settings-memory-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_read")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6494"
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-settings-memory-read",
                ToolCallId: "call-settings-memory-read",
                ToolName: "file_read",
                ArgumentsJson: "{\"path\":\"agents/jarvis/MEMORY.md\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("settings_memory_read", result.Error, StringComparison.Ordinal);
            Assert.Contains("memory", result.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReadsMemory_ThroughSettingsReadTool()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri is not null
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsoluteUri == "http://localhost:6494/api/settings/users/user-1/agents/jarvis/memory")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"agentId\":\"jarvis\",\"memory\":\"remember this\",\"updatedAt\":\"2026-04-15T09:30:00Z\",\"userId\":\"user-1\"}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_memory_read")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6494",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-read-memory",
            ToolCallId: "call-settings-read-memory",
            ToolName: "settings_memory_read",
            ArgumentsJson: "{}",
            UserId: "user-1"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("\"resourceType\":\"memory\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("remember this", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsSkill_ThroughDedicatedSettingsSkillReadTool()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri is not null
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsoluteUri == "http://localhost:6492/api/settings/skills/morning-briefing")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"name\":\"morning-briefing\",\"description\":\"Morning briefing\",\"markdown\":\"# Morning Briefing\",\"updatedAt\":\"2026-04-15T09:30:00Z\",\"ownerAgentId\":null,\"shortName\":null}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_read")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6492",
                ["OpenParrot:Agents:jarvis:SkillAllowlist"] = "morning-briefing"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-read-skill",
            ToolCallId: "call-settings-read-skill",
            ToolName: "settings_skill_read",
            ArgumentsJson: "{\"name\":\"morning-briefing\"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"resourceType\":\"skill\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("morning-briefing", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsCreatorOwnedSkill_WithoutAgentAllowance()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri?.AbsoluteUri == "http://localhost:6492/api/settings/skills/private-briefing"
                && request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"name\":\"private-briefing\",\"description\":\"Private briefing\",\"markdown\":\"# Private Briefing\",\"updatedAt\":\"2026-04-15T09:30:00Z\",\"ownerUserId\":\"user-1\",\"availability\":\"User\",\"agentAllowance\":\"AllowanceRequired\"}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.RequestUri}");
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_read")],
            new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6492" },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-read-owned-skill",
            ToolCallId: "call-settings-read-owned-skill",
            ToolName: "settings_skill_read",
            ArgumentsJson: "{\"name\":\"private-briefing\"}",
            UserId: "user-1"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("private-briefing", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesSkill_PreservesExistingDescription_WhenOnlyMarkdownChanges()
    {
        var requestPaths = new List<string>();
        var putBody = string.Empty;
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            requestPaths.Add($"{request.Method} {request.RequestUri}");

            if (request.RequestUri is not null
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsoluteUri == "http://localhost:6492/api/settings/skills/news-summary")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"name\":\"news-summary\",\"description\":\"Summarize the latest news in German.\",\"markdown\":\"# Old News Summary\",\"updatedAt\":\"2026-05-22T20:00:00Z\",\"ownerAgentId\":null,\"shortName\":null}")
                };
            }

            if (request.RequestUri is not null
                && request.Method == HttpMethod.Put
                && request.RequestUri.AbsoluteUri == "http://localhost:6492/api/settings/runtime/users/user-1/agents/jarvis/skills/news-summary")
            {
                putBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"name\":\"news-summary\",\"description\":\"Summarize the latest news in German.\",\"markdown\":\"# New News Summary\",\"updatedAt\":\"2026-05-22T20:01:00Z\",\"ownerAgentId\":null,\"shortName\":null}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.Method} {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_write")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6492",
                ["OpenParrot:Agents:jarvis:SkillAllowlist"] = "news-summary"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.Telegram,
            RunId: "run-settings-write-skill",
            ToolCallId: "call-settings-write-skill",
            ToolName: "settings_skill_write",
            ArgumentsJson: "{\"operation\":\"update\",\"name\":\"news-summary\",\"markdown\":\"# New News Summary\",\"skillType\":\"UserSkill\"}", UserId: "user-1"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal([
            "GET http://localhost:6492/api/settings/skills/news-summary",
            "PUT http://localhost:6492/api/settings/runtime/users/user-1/agents/jarvis/skills/news-summary"
        ], requestPaths);
        Assert.Contains("Summarize the latest news in German.", putBody, StringComparison.Ordinal);
        Assert.Contains("# New News Summary", putBody, StringComparison.Ordinal);
        Assert.Contains("\"skillType\":\"UserSkill\"", putBody, StringComparison.Ordinal);
        Assert.Contains("\"resourceType\":\"skill\"", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesSkill_SetsOwnerUserIdFromRequestUser_OnCreate()
    {
        var postBody = string.Empty;
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri is not null
                && request.Method == HttpMethod.Post
                && request.RequestUri.AbsoluteUri == "http://localhost:6492/api/settings/runtime/users/user-1/agents/jarvis/skills")
            {
                postBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"name\":\"private-briefing\",\"description\":\"Private briefing\",\"markdown\":\"# Private Briefing\",\"updatedAt\":\"2026-07-19T09:30:00Z\",\"ownerUserId\":\"user-1\"}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.Method} {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_write")],
            new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6492" },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-write-skill-owner-create",
            ToolCallId: "call-settings-write-skill-owner-create",
            ToolName: "settings_skill_write",
            ArgumentsJson: "{\"operation\":\"create\",\"name\":\"private-briefing\",\"description\":\"Private briefing\",\"markdown\":\"# Private Briefing\",\"skillType\":\"UserSkill\"}",
            UserId: "user-1"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("\"ownerUserId\":\"user-1\"", postBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesAllowanceRequiredSkill_WithOneAtomicSettingsCall()
    {
        var requests = new List<string>();
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            requests.Add($"{request.Method} {request.RequestUri}");
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                "http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/skills",
                request.RequestUri?.ToString());
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("{\"name\":\"restricted-skill\",\"description\":\"Restricted\",\"markdown\":\"# Restricted\",\"updatedAt\":\"2026-07-19T09:30:00Z\",\"ownerUserId\":\"user-1\",\"agentAllowance\":\"AllowanceRequired\"}")
            };
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_write")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "user-1",
            Channel: ChannelKind.App,
            RunId: "run-settings-write-restricted-skill",
            ToolCallId: "call-settings-write-restricted-skill",
            ToolName: "settings_skill_write",
            ArgumentsJson: "{\"operation\":\"create\",\"name\":\"restricted-skill\",\"description\":\"Restricted\",\"markdown\":\"# Restricted\",\"agentAllowance\":\"AllowanceRequired\"}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal([
            "POST http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/skills"
        ], requests);
    }

    [Fact]
    public async Task ExecuteAsync_ClassifiesSkillValidationRejection_AsCorrectableArgumentsFailure()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{}")
                };
            }

            if (request.Method == HttpMethod.Put)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"shortName is no longer supported for skills.\"}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.Method} {request.RequestUri}");
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_write")],
            new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6492" },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-write-skill-validation",
            ToolCallId: "call-settings-write-skill-validation",
            ToolName: "settings_skill_write",
            ArgumentsJson: "{\"name\":\"weather\",\"description\":\"Weather\",\"markdown\":\"# Weather\"}",
            UserId: "user-1"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.InvalidArguments, result.FailureKind);
        Assert.True(result.EffectiveFailure!.IsModelCorrectable);
        Assert.Contains("Do not send shortName or synonyms", result.EffectiveFailure.RecoveryHint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesSkill_SetsOwnerUserId_WhenUpsertCreatesNewSkill()
    {
        var putBody = string.Empty;
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri is not null
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsoluteUri == "http://localhost:6492/api/settings/skills/private-briefing")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{}")
                };
            }

            if (request.RequestUri is not null
                && request.Method == HttpMethod.Put
                && request.RequestUri.AbsoluteUri == "http://localhost:6492/api/settings/runtime/users/user-1/agents/jarvis/skills/private-briefing")
            {
                putBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"name\":\"private-briefing\",\"description\":\"Private briefing\",\"markdown\":\"# Private Briefing\",\"updatedAt\":\"2026-07-19T09:30:00Z\",\"ownerUserId\":\"user-1\"}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.Method} {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_write")],
            new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6492" },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-write-skill-owner-upsert",
            ToolCallId: "call-settings-write-skill-owner-upsert",
            ToolName: "settings_skill_write",
            ArgumentsJson: "{\"name\":\"private-briefing\",\"description\":\"Private briefing\",\"markdown\":\"# Private Briefing\",\"skillType\":\"UserSkill\"}",
            UserId: "user-1"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("\"ownerUserId\":\"user-1\"", putBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesSkill_PreservesExistingOwner_OnUpdate()
    {
        var putBody = string.Empty;
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri is not null
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsoluteUri == "http://localhost:6492/api/settings/skills/shared-briefing")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"name\":\"shared-briefing\",\"description\":\"Shared briefing\",\"markdown\":\"# Shared Briefing\",\"updatedAt\":\"2026-07-19T09:30:00Z\",\"ownerUserId\":\"user-2\"}")
                };
            }

            if (request.RequestUri is not null
                && request.Method == HttpMethod.Put
                && request.RequestUri.AbsoluteUri == "http://localhost:6492/api/settings/runtime/users/user-1/agents/jarvis/skills/shared-briefing")
            {
                putBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"name\":\"shared-briefing\",\"description\":\"Shared briefing\",\"markdown\":\"# Updated Briefing\",\"updatedAt\":\"2026-07-19T09:31:00Z\",\"ownerUserId\":\"user-2\"}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.Method} {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_write")],
            new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6492" },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-write-skill-owner-update",
            ToolCallId: "call-settings-write-skill-owner-update",
            ToolName: "settings_skill_write",
            ArgumentsJson: "{\"operation\":\"update\",\"name\":\"shared-briefing\",\"markdown\":\"# Updated Briefing\"}",
            UserId: "user-1"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.DoesNotContain("\"ownerUserId\":\"user-1\"", putBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsSkill_ThroughDedicatedSettingsSkillReadTool_WhenDirectLookupReturnsNotFound()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri is not null
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsoluteUri == "http://localhost:6493/api/settings/skills/morning-briefing")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{}")
                };
            }

            if (request.RequestUri is not null
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsoluteUri == "http://localhost:6493/api/settings/skills")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[{\"name\":\"morning-briefing\",\"description\":\"Morning briefing\",\"markdown\":\"# Morning Briefing\",\"updatedAt\":\"2026-04-15T09:30:00Z\",\"ownerAgentId\":null,\"shortName\":null}]")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_read")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6493",
                ["OpenParrot:Agents:jarvis:SkillAllowlist"] = "morning-briefing"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-read-skill-fallback",
            ToolCallId: "call-settings-read-skill-fallback",
            ToolName: "settings_skill_read",
            ArgumentsJson: "{\"name\":\"morning-briefing\"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"resourceType\":\"skill\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("morning-briefing", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsSettingsBackedAgentJsonFileRead_WhenEnabled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-settings-agentjson-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_read")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6594"
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-settings-agentjson-read",
                ToolCallId: "call-settings-agentjson-read",
                ToolName: "file_read",
                ArgumentsJson: "{\"path\":\"agents/jarvis/agent.json\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("settings_agent_config_read", result.Error, StringComparison.Ordinal);
            Assert.Contains("agent_config", result.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReadsAgentConfig_ThroughSettingsReadTool()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri is not null
                && request.Method == HttpMethod.Get
                && request.RequestUri.AbsoluteUri == "http://localhost:6094/api/settings/runtime/agents/jarvis/configuration")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"agentId\":\"jarvis\",\"displayName\":\"Jarvis\",\"description\":\"Ops assistant\",\"provider\":\"OpenAI\",\"model\":\"gpt-5.4-mini\",\"updatedAt\":\"2026-04-15T09:00:00Z\"}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_agent_config_read")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6094",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-read-agent-config",
            ToolCallId: "call-settings-read-agent-config",
            ToolName: "settings_agent_config_read",
            ArgumentsJson: "{}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"resourceType\":\"agent_config\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("gpt-5.4-mini", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsAgentInstructions_DirectlyFromSettings()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(
                "http://settings.test/api/settings/runtime/agents/jarvis/instructions",
                request.RequestUri?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"agentId\":\"jarvis\",\"markdown\":\"# Instructions\",\"updatedAt\":\"2026-04-15T09:00:00Z\"}")
            };
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_agent_instructions_read")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-read-agent-instructions",
            ToolCallId: "call-settings-read-agent-instructions",
            ToolName: "settings_agent_instructions_read",
            ArgumentsJson: "{}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("# Instructions", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesAgentConfig_DirectlyToSettings()
    {
        string? requestBody = null;
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal(
                "http://settings.test/api/settings/runtime/agents/jarvis/configuration",
                request.RequestUri?.ToString());
            requestBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"agentId\":\"jarvis\",\"displayName\":\"Jarvis\",\"description\":\"Updated\",\"provider\":\"OpenAI\",\"model\":\"gpt-5.4-mini\",\"updatedAt\":\"2026-04-15T09:00:00Z\"}")
            };
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_agent_config_write")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-write-agent-config",
            ToolCallId: "call-settings-write-agent-config",
            ToolName: "settings_agent_config_write",
            ArgumentsJson: "{\"agent\":{\"displayName\":\"Jarvis\",\"description\":\"Updated\",\"provider\":\"OpenAI\",\"model\":\"gpt-5.4-mini\"}}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("\"description\":\"Updated\"", requestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ClassifiesAgentConfigValidation_AsCorrectableArgumentsFailure()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            Assert.Equal(
                "http://settings.test/api/settings/runtime/agents/jarvis/configuration",
                request.RequestUri?.ToString());
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":\"description is required.\"}")
            };
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_agent_config_write")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-invalid-agent-config",
            ToolCallId: "call-settings-invalid-agent-config",
            ToolName: "settings_agent_config_write",
            ArgumentsJson: "{\"agent\":{\"displayName\":\"Jarvis\",\"description\":\" \",\"provider\":\"OpenAI\",\"model\":\"gpt-5.4-mini\"}}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.InvalidArguments, result.FailureKind);
        Assert.True(result.EffectiveFailure!.IsModelCorrectable);
    }

    [Fact]
    public async Task ExecuteAsync_WritesAgentInstructions_DirectlyToSettings()
    {
        string? requestBody = null;
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal(
                "http://settings.test/api/settings/runtime/agents/jarvis/instructions",
                request.RequestUri?.ToString());
            requestBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"agentId\":\"jarvis\",\"markdown\":\"# Updated instructions\",\"updatedAt\":\"2026-04-15T09:00:00Z\"}")
            };
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_agent_instructions_write")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-write-agent-instructions",
            ToolCallId: "call-settings-write-agent-instructions",
            ToolName: "settings_agent_instructions_write",
            ArgumentsJson: "{\"markdown\":\"# Updated instructions\"}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("# Updated instructions", requestBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("settings_agent_config_read", "{\"agentId\":\"scribe\"}", null)]
    [InlineData("settings_agent_instructions_read", "{\"agentId\":\"scribe\"}", null)]
    [InlineData("settings_memory_read", "{\"agentId\":\"scribe\"}", "user-1")]
    [InlineData("settings_job_read", "{\"agentId\":\"scribe\"}", null)]
    public async Task ExecuteAsync_RejectsNonAllowlistedCrossAgentSettingsRead_BeforeHttp(
        string toolName,
        string argumentsJson,
        string? userId)
    {
        var httpRequestCount = 0;
        using var httpClient = new HttpClient(new RecordingHandler(_ =>
        {
            httpRequestCount++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == toolName)],
            new Dictionary<string, string?>
            {
                ["OpenParrot:ConnectBaseUrl"] = "http://connect.test",
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: userId,
            Channel: ChannelKind.App,
            RunId: "run-cross-agent-settings-read",
            ToolCallId: "call-cross-agent-settings-read",
            ToolName: toolName,
            ArgumentsJson: argumentsJson), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("not in the delegation allowlist", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, httpRequestCount);
    }

    [Theory]
    [InlineData("settings_agent_config_write", "{\"agentId\":\"scribe\",\"agent\":{\"displayName\":\"Scribe\",\"description\":\"Writer\",\"provider\":\"OpenAI\",\"model\":\"gpt-5.4-mini\"}}", null)]
    [InlineData("settings_agent_instructions_write", "{\"agentId\":\"scribe\",\"markdown\":\"# Scribe\"}", null)]
    [InlineData("settings_memory_write", "{\"agentId\":\"scribe\",\"memory\":\"Remember this.\"}", "user-1")]
    [InlineData("settings_job_write", "{\"agentId\":\"scribe\",\"jobs\":[]}", null)]
    public async Task ExecuteAsync_RejectsNonAllowlistedCrossAgentSettingsWrite_BeforeHttp(
        string toolName,
        string argumentsJson,
        string? userId)
    {
        var httpRequestCount = 0;
        using var httpClient = new HttpClient(new RecordingHandler(_ =>
        {
            httpRequestCount++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == toolName)],
            new Dictionary<string, string?>
            {
                ["OpenParrot:ConnectBaseUrl"] = "http://connect.test",
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: userId,
            Channel: ChannelKind.App,
            RunId: "run-cross-agent-settings-write",
            ToolCallId: "call-cross-agent-settings-write",
            ToolName: toolName,
            ArgumentsJson: argumentsJson), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("not in the delegation allowlist", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, httpRequestCount);
    }

    [Fact]
    public async Task ExecuteAsync_AllowsAllowlistedCrossAgentSettingsRead()
    {
        var requestPaths = new List<string>();
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            requestPaths.Add(request.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"agentId\":\"scribe\",\"displayName\":\"Scribe\",\"description\":\"Writes reports\",\"provider\":\"OpenAI\",\"model\":\"gpt-5.4-mini\",\"updatedAt\":\"2026-04-15T09:00:00Z\"}")
            };
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_agent_config_read")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe",
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-allowlisted-settings-read",
            ToolCallId: "call-allowlisted-settings-read",
            ToolName: "settings_agent_config_read",
            ArgumentsJson: "{\"agentId\":\"scribe\"}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal(["http://settings.test/api/settings/runtime/agents/scribe/configuration"], requestPaths);
        Assert.Contains("\"agentId\":\"scribe\"", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsSettingsBackedMemoryFileWrite_WhenEnabled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-settings-memory-write-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_write")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6994"
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-settings-memory-write",
                ToolCallId: "call-settings-memory-write",
                ToolName: "file_write",
                ArgumentsJson: "{\"path\":\"agents/jarvis/MEMORY.md\",\"content\":\"persisted note\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("settings_memory_write", result.Error, StringComparison.Ordinal);
            Assert.Contains("memory", result.Error, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "agents", "jarvis", "MEMORY.md")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsSettingsBackedMemoryFileAttach_WhenEnabled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-settings-memory-attach-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_attach")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:SettingsBaseUrl"] = "http://localhost:7194"
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-settings-memory-attach",
                ToolCallId: "call-settings-memory-attach",
                ToolName: "file_attach",
                ArgumentsJson: "{\"path\":\"agents/jarvis/MEMORY.md\",\"content\":\"note\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("settings_memory_write", result.Error, StringComparison.Ordinal);
            Assert.Contains("memory", result.Error, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "agents", "jarvis", "MEMORY.md")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_WritesMemory_ThroughSettingsWriteTool()
    {
        string? requestBody = null;
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri is not null
                && request.Method == HttpMethod.Put
                && request.RequestUri.AbsoluteUri == "http://localhost:6294/api/settings/users/user-1/agents/jarvis/memory")
            {
                requestBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"agentId\":\"jarvis\",\"memory\":\"# Memory\\n\\nPersisted note\",\"updatedAt\":\"2026-04-15T10:00:00Z\",\"userId\":\"user-1\"}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_memory_write")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6294",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-write-memory",
            ToolCallId: "call-settings-write-memory",
            ToolName: "settings_memory_write",
            ArgumentsJson: "{\"memory\":\"Persisted note\",\"mode\":\"append\"}",
            UserId: "user-1"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"resourceType\":\"memory\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"mode\":\"append\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("Persisted note", requestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesMemory_ThroughSettingsWriteTool_WhenUsingMemoryAlias()
    {
        string? requestBody = null;
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri is not null
                && request.Method == HttpMethod.Put
                && request.RequestUri.AbsoluteUri == "http://localhost:6294/api/settings/users/user-1/agents/jarvis/memory")
            {
                requestBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"agentId\":\"jarvis\",\"memory\":\"# Memory\\n\\nPersisted note\",\"updatedAt\":\"2026-04-15T10:00:00Z\",\"userId\":\"user-1\"}")
                };
            }

            throw new InvalidOperationException($"unexpected http call: {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_memory_write")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://localhost:6294",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-write-memory-alias",
            ToolCallId: "call-settings-write-memory-alias",
            ToolName: "settings_memory_write",
            ArgumentsJson: "{\"memory\":\"Persisted note\",\"mode\":\"append\"}",
            UserId: "user-1"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"resourceType\":\"memory\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"mode\":\"append\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("Persisted note", requestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsFolderEntries_ForFolderViewTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-folder-list-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "notes", "archive"));
        await File.WriteAllTextAsync(Path.Combine(root, "notes", "brief.txt"), "daily briefing");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "folder_view")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-folder-list",
                ToolName: "folder_view",
                ArgumentsJson: "{\"path\":\"notes\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"count\":2", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"name\":\"archive\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"path\":\"notes/archive\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"type\":\"directory\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"name\":\"brief.txt\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"path\":\"notes/brief.txt\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"type\":\"file\"", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_CreatesRenamesAndDeletesFolders_ForFolderTools()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-folder-ops-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var executor = CreateExecutor(
                [
                    BuiltInToolCatalog.All.First(tool => tool.Name == "folder_create"),
                    BuiltInToolCatalog.All.First(tool => tool.Name == "folder_rename"),
                    BuiltInToolCatalog.All.First(tool => tool.Name == "folder_delete")
                ],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var createResult = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-folder-create",
                ToolName: "folder_create",
                ArgumentsJson: "{\"path\":\"notes/drafts\"}"), CancellationToken.None);

            Assert.True(createResult.Success);
            Assert.True(Directory.Exists(Path.Combine(root, "notes", "drafts")));

            var renameResult = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-folder-rename",
                ToolName: "folder_rename",
                ArgumentsJson: "{\"path\":\"notes/drafts\",\"newPath\":\"notes/archive\"}"), CancellationToken.None);

            Assert.True(renameResult.Success);
            Assert.True(Directory.Exists(Path.Combine(root, "notes", "archive")));
            Assert.False(Directory.Exists(Path.Combine(root, "notes", "drafts")));

            var deleteResult = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-folder-delete",
                ToolName: "folder_delete",
                ArgumentsJson: "{\"path\":\"notes\"}"), CancellationToken.None);

            Assert.True(deleteResult.Success);
            Assert.False(Directory.Exists(Path.Combine(root, "notes")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RenamesFile_ForFileRenameTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-file-rename-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "notes"));
        await File.WriteAllTextAsync(Path.Combine(root, "notes", "brief.txt"), "daily briefing");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_rename")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-file-rename",
                ToolName: "file_rename",
                ArgumentsJson: "{\"path\":\"notes/brief.txt\",\"newPath\":\"notes/final.txt\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.False(File.Exists(Path.Combine(root, "notes", "brief.txt")));
            Assert.True(File.Exists(Path.Combine(root, "notes", "final.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_OverwritesFile_ForExecuteFileWriteTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-write-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "report.txt"), "old");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_write")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-file-write",
                ToolName: "file_write",
                ArgumentsJson: "{\"path\":\"report.txt\",\"content\":\"new content\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("new content", await File.ReadAllTextAsync(Path.Combine(root, "report.txt")));
            Assert.Contains("\"existed\":true", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_AppendsAndCreatesFile_ForExecuteFileAttachTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-attach-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_attach")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-file-attach",
                ToolName: "file_attach",
                ArgumentsJson: "{\"path\":\"logs/output.txt\",\"content\":\"line-1\\n\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("line-1\n", await File.ReadAllTextAsync(Path.Combine(root, "logs", "output.txt")));
            Assert.Contains("\"existed\":false", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsWrites_ToProtectedSkillFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-protected-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "skills"));

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_write")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-protected-write",
                ToolName: "file_write",
                ArgumentsJson: "{\"path\":\"skills/weather-forecast.md\",\"content\":\"oops\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("Writing to protected workspace paths is not allowed.", result.Error);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsFetchedPayload_ForExecuteWebFetchTool()
    {
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "web_fetch");
        string? brokerBody = null;
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:EgressBaseUrl"] = "http://egress.test"
            },
            httpClientFactory: new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                Assert.Equal("http://egress.test/api/egress/web/fetch", request.RequestUri?.ToString());
                brokerBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(
                            new EgressWebFetchResponse(
                                "https://example.test/article",
                                200,
                                "OK",
                                "text/plain",
                                12,
                                false,
                                true,
                                "fetched body",
                                null),
                            new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-fetch",
            ToolName: "web_fetch",
            ArgumentsJson: "{\"url\":\"https://example.test/article\"}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("https://example.test/article", brokerBody, StringComparison.Ordinal);
        Assert.Contains("fetched body", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"statusCode\":200", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_FailsClearly_WhenWebSearchProviderIsNotConfigured()
    {
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "web_search");
        var executor = CreateExecutor([tool]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-search",
            ToolName: "web_search",
            ArgumentsJson: "{\"query\":\"openparrot route tools\"}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("Web search provider is not configured.", result.Error);
    }

    [Fact]
    public async Task ExecuteAsync_UsesGeminiGoogleSearch_ForConfiguredWebSearchTool()
    {
        var brokerBody = string.Empty;
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "web_search");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:EgressBaseUrl"] = "http://egress.test"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/search")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"provider\":\"Google\",\"hasTavilyApiKey\":false,\"externalToolName\":null,\"searchDepth\":\"basic\",\"maxResults\":5,\"includeAnswer\":true,\"updatedAt\":null}")
                    };
                }

                Assert.Equal("http://egress.test/api/egress/search", request.RequestUri?.ToString());
                brokerBody = request.Content is null
                    ? string.Empty
                    : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(
                            new EgressWebSearchResponse(
                                "{\"provider\":\"google\",\"query\":\"openparrot route tools\",\"model\":\"gemini-2.0-flash\",\"text\":\"Here is the grounded answer.\",\"searchQueries\":[\"openparrot route tools\"],\"sources\":[{\"title\":\"Source\",\"url\":\"https://example.test/source\"}]}"),
                            new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-search",
            ToolName: "web_search",
            ArgumentsJson: "{\"query\":\"openparrot route tools\"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"provider\":\"google\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("grounded answer", result.ResultJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("https://example.test/source", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("openparrot route tools", brokerBody, StringComparison.Ordinal);
        Assert.DoesNotContain("apiKey", brokerBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("baseUrl", brokerBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_UsesTavily_ForConfiguredWebSearchTool()
    {
        string? brokerBody = null;
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "web_search");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:EgressBaseUrl"] = "http://egress.test"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/search")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"provider\":\"Tavily\",\"hasTavilyApiKey\":true,\"externalToolName\":null,\"searchDepth\":\"basic\",\"maxResults\":5,\"includeAnswer\":true,\"updatedAt\":null}")
                    };
                }

                Assert.Equal("http://egress.test/api/egress/search", request.RequestUri?.ToString());
                brokerBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(
                            new EgressWebSearchResponse(
                                "{\"provider\":\"tavily\",\"query\":\"openparrot route tools\",\"answer\":\"Tavily answer\",\"responseTime\":\"1.0\",\"results\":[{\"title\":\"Tavily Source\",\"url\":\"https://example.test/tavily\",\"content\":\"summary\",\"score\":0.9}],\"sources\":[{\"title\":\"Tavily Source\",\"url\":\"https://example.test/tavily\"}],\"usage\":{\"credits\":1}}"),
                            new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-search",
            ToolName: "web_search",
            ArgumentsJson: "{\"query\":\"openparrot route tools\",\"maxResults\":3}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"provider\":\"tavily\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("Tavily answer", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("https://example.test/tavily", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"maxResults\":3", brokerBody, StringComparison.Ordinal);
        Assert.DoesNotContain("tvly-test", brokerBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_AllowsConfiguredExternalWebSearchHelper_WhenOnlyWebSearchIsAllowlisted()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"openparrot-web-search-implicit-helper-{Guid.NewGuid():N}");
        var commandsRoot = Path.Combine(root, "tools");
        Directory.CreateDirectory(commandsRoot);
        var scriptPath = Path.Combine(commandsRoot, "print_search.sh");
        await File.WriteAllTextAsync(scriptPath, "#!/bin/sh\ncat\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            string? dispatchedArguments = null;
            var webSearch = BuiltInToolCatalog.All.First(definition => definition.Name == "web_search");
            var extension = new ToolDefinition(
                "web_search_brave",
                "Brave helper.",
                null,
                "external",
                1000,
                RiskLevel: "low",
                Command: new ExternalToolCommand(
                    Path: "print_search.sh",
                    ParametersSchema: "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"},\"maxResults\":{\"type\":\"integer\"},\"searchDepth\":{\"type\":\"string\"},\"includeAnswer\":{\"type\":\"boolean\"}},\"required\":[\"query\"],\"additionalProperties\":false}",
                    Runner: "sh",
                    PassArgumentsJsonOnStdin: true));

            var executor = CreateExecutor(
                [webSearch],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                    ["OpenParrot:Tools:CommandsRoot"] = commandsRoot,
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Sandbox:AllowUnsandboxedExternalTools"] = "true"
                },
                new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
                {
                    if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/search")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"provider\":\"ExternalTool\",\"hasTavilyApiKey\":false,\"externalToolName\":\"web_search_brave\",\"searchDepth\":\"basic\",\"maxResults\":5,\"includeAnswer\":true,\"updatedAt\":null}")
                        };
                    }

                    if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/tools/web_search_brave/environment")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"toolName\":\"web_search_brave\",\"environmentVariables\":{}}")
                        };
                    }

                    throw new InvalidOperationException($"unexpected request {request.RequestUri}");
                }))),
                registeredTools: [webSearch, extension],
                externalToolRunner: new StubExternalToolRunner((request, definition, cancellationToken) =>
                {
                    dispatchedArguments = request.ArgumentsJson;
                    var resultJson = JsonSerializer.Serialize(new { stdout = request.ArgumentsJson });
                    return Task.FromResult(new ToolExecutionResult(definition.Name, resultJson, true));
                }));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-implicit-web-search",
                ToolCallId: "call-implicit-web-search",
                ToolName: "web_search",
                ArgumentsJson: "{\"query\":\"openparrot route tools\",\"maxResults\":3}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("external_tools_disabled", result.Failure?.Code);
            Assert.Null(dispatchedArguments);

        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_OmitsUnsupportedBuiltInWebSearchFields_ForExternalHelperSchema()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"openparrot-web-search-schema-shaped-{Guid.NewGuid():N}");
        var commandsRoot = Path.Combine(root, "tools");
        Directory.CreateDirectory(commandsRoot);
        var scriptPath = Path.Combine(commandsRoot, "echo_search_args.sh");
        await File.WriteAllTextAsync(scriptPath, "#!/bin/sh\ncat\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            string? dispatchedArguments = null;
            var webSearch = BuiltInToolCatalog.All.First(definition => definition.Name == "web_search");
            var extension = new ToolDefinition(
                "web_search_brave",
                "Brave helper.",
                null,
                "external",
                1000,
                RiskLevel: "low",
                Command: new ExternalToolCommand(
                    Path: "echo_search_args.sh",
                    ParametersSchema: "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"},\"maxResults\":{\"type\":\"integer\"},\"count\":{\"type\":\"integer\"}},\"required\":[\"query\"],\"additionalProperties\":false}",
                    Runner: "sh",
                    PassArgumentsJsonOnStdin: true));

            var executor = CreateExecutor(
                [webSearch],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                    ["OpenParrot:Tools:CommandsRoot"] = commandsRoot,
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Sandbox:AllowUnsandboxedExternalTools"] = "true"
                },
                new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
                {
                    if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/search")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"provider\":\"ExternalTool\",\"hasTavilyApiKey\":false,\"externalToolName\":\"web_search_brave\",\"searchDepth\":\"basic\",\"maxResults\":5,\"includeAnswer\":true,\"updatedAt\":null}")
                        };
                    }

                    if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/tools/web_search_brave/environment")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"toolName\":\"web_search_brave\",\"environmentVariables\":{}}")
                        };
                    }

                    throw new InvalidOperationException($"unexpected request {request.RequestUri}");
                }))),
                registeredTools: [webSearch, extension],
                externalToolRunner: new StubExternalToolRunner((request, definition, cancellationToken) =>
                {
                    dispatchedArguments = request.ArgumentsJson;
                    var resultJson = JsonSerializer.Serialize(new { stdout = request.ArgumentsJson });
                    return Task.FromResult(new ToolExecutionResult(definition.Name, resultJson, true));
                }));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-schema-shaped-web-search",
                ToolCallId: "call-schema-shaped-web-search",
                ToolName: "web_search",
                ArgumentsJson: "{\"query\":\"openparrot route tools\",\"maxResults\":3,\"searchDepth\":\"advanced\",\"includeAnswer\":false}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("external_tools_disabled", result.Failure?.Code);
            Assert.Null(dispatchedArguments);

        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsExternalToolError_ForConfiguredExternalWebSearchProvider()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"openparrot-web-search-external-{Guid.NewGuid():N}");
        var commandsRoot = Path.Combine(root, "tools");
        Directory.CreateDirectory(commandsRoot);
        var scriptPath = Path.Combine(commandsRoot, "fail_search.sh");
        await File.WriteAllTextAsync(scriptPath, "#!/bin/sh\necho boom >&2\nexit 7\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            var webSearch = BuiltInToolCatalog.All.First(definition => definition.Name == "web_search");
            var extension = new ToolDefinition(
                "web_search_fail",
                "Fails search for tests.",
                null,
                "external",
                1000,
                RiskLevel: "medium",
                Command: new ExternalToolCommand(
                    Path: "fail_search.sh",
                    ParametersSchema: "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"},\"maxResults\":{\"type\":\"integer\"},\"searchDepth\":{\"type\":\"string\"},\"includeAnswer\":{\"type\":\"boolean\"}},\"required\":[\"query\"],\"additionalProperties\":false}",
                    Runner: "sh",
                    PassArgumentsJsonOnStdin: true));

            var executor = CreateExecutor(
                [webSearch, extension],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                    ["OpenParrot:Tools:CommandsRoot"] = commandsRoot,
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                },
                new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
                {
                    if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/search")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"provider\":\"ExternalTool\",\"hasTavilyApiKey\":false,\"externalToolName\":\"web_search_fail\",\"searchDepth\":\"basic\",\"maxResults\":5,\"includeAnswer\":true,\"updatedAt\":null}")
                        };
                    }

                    if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/tools/web_search_fail/environment")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"toolName\":\"web_search_fail\",\"environmentVariables\":{},\"updatedAt\":null}")
                        };
                    }

                    throw new InvalidOperationException($"unexpected request {request.RequestUri}");
                }))),
                externalToolRunner: new StubExternalToolRunner((request, definition, cancellationToken) =>
                    Task.FromResult(new ToolExecutionResult(
                        definition.Name,
                        "{}",
                        false,
                        "The external tool could not complete the request.",
                        ToolExecutionFailureKind.Upstream,
                        new ToolFailureInfo(
                            "external_tool_failed",
                            ToolExecutionFailureKind.Upstream,
                            "The external tool could not complete the request.",
                            IsModelCorrectable: false)))));

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-search",
                ToolName: "web_search",
                ArgumentsJson: "{\"query\":\"openparrot route tools\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("external_tools_disabled", result.Failure?.Code);

        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsExternalWebSearchHelper_WhenWebSearchIsNotAllowlisted()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"openparrot-web-search-parent-blocked-{Guid.NewGuid():N}");
        var commandsRoot = Path.Combine(root, "tools");
        Directory.CreateDirectory(commandsRoot);
        var scriptPath = Path.Combine(commandsRoot, "print_search.sh");
        await File.WriteAllTextAsync(scriptPath, "#!/bin/sh\ncat\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            var webSearch = BuiltInToolCatalog.All.First(definition => definition.Name == "web_search");
            var extension = new ToolDefinition(
                "web_search_brave",
                "Brave helper.",
                null,
                "external",
                1000,
                RiskLevel: "low",
                Command: new ExternalToolCommand(
                    Path: "print_search.sh",
                    ParametersSchema: "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"}},\"required\":[\"query\"],\"additionalProperties\":false}",
                    Runner: "sh",
                    PassArgumentsJsonOnStdin: true));

            var executor = CreateExecutor(
                [extension],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                    ["OpenParrot:Tools:CommandsRoot"] = commandsRoot,
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Sandbox:AllowUnsandboxedExternalTools"] = "true"
                },
                new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
                {
                    if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/search")
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"provider\":\"ExternalTool\",\"hasTavilyApiKey\":false,\"externalToolName\":\"web_search_brave\",\"searchDepth\":\"basic\",\"maxResults\":5,\"includeAnswer\":true,\"updatedAt\":null}")
                        };
                    }

                    throw new InvalidOperationException($"unexpected request {request.RequestUri}");
                }))),
                registeredTools: [webSearch, extension]);

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-parent-blocked",
                ToolCallId: "call-parent-blocked",
                ToolName: "web_search",
                ArgumentsJson: "{\"query\":\"openparrot route tools\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("Tool is not registered or not allowed for the agent.", result.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DeletesFile_ForFileDeleteTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-file-delete-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "notes"));
        await File.WriteAllTextAsync(Path.Combine(root, "notes", "brief.txt"), "daily briefing");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_delete")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-file-delete",
                ToolName: "file_delete",
                ArgumentsJson: "{\"path\":\"notes/brief.txt\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.False(File.Exists(Path.Combine(root, "notes", "brief.txt")));
            Assert.Contains("\"deleted\":true", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsDirectory_ForFileDeleteTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-file-delete-directory-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "notes"));

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_delete")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-file-delete-directory",
                ToolName: "file_delete",
                ArgumentsJson: "{\"path\":\"notes\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("file, not a directory", result.Error, StringComparison.Ordinal);
            Assert.True(Directory.Exists(Path.Combine(root, "notes")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsCurrentSessionInfo_ForLlmSessionInfoTool()
    {
        string? requestPath = null;
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "llm_session_info");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:ConnectBaseUrl"] = "http://connect.test",
                ["OpenParrot:Agents:jarvis:Capabilities"] = "ops.access,file.access,web.access,session.access",
                ["OpenParrot:Agents:jarvis:Model"] = "gpt-5.4-mini"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPath = request.RequestUri?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"agentId\":\"jarvis\",\"userId\":\"u-1\",\"channel\":\"App\",\"runId\":\"run-1\",\"provider\":\"OpenAI\",\"model\":\"gpt-5.4-mini\",\"inputTokens\":120,\"outputTokens\":30,\"totalTokens\":150,\"observedAt\":\"2026-04-06T10:00:00Z\"}")
                };
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-session-info",
            ToolName: "llm_session_info",
            ArgumentsJson: "{}"), CancellationToken.None);

        Assert.True(result.Success);
    Assert.Equal("http://connect.test/api/sessions/jarvis/runtime-info?userId=u-1&channel=App", requestPath);
        Assert.Contains("\"provider\":\"OpenAI\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"inputTokens\":120", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"contextWindowTokens\":128000", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ClearsCurrentSession_ForSessionRestartTool()
    {
        string? requestPath = null;
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "session_restart");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:ConnectBaseUrl"] = "http://connect.test",
                ["OpenParrot:Agents:jarvis:Capabilities"] = "ops.access,file.access,web.access,session.access"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPath = request.RequestUri?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"agentId\":\"jarvis\",\"userId\":\"u-1\",\"channel\":\"App\",\"deletedMessageCount\":3,\"clearedAt\":\"2026-04-06T10:00:00Z\"}")
                };
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-session-reset",
            ToolName: "session_restart",
            ArgumentsJson: "{}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("http://connect.test/api/sessions/jarvis/messages?userId=u-1&channel=App", requestPath);
        Assert.Contains("\"deletedMessageCount\":3", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_QueuesDelegation_ForAllowlistedTargetAgent()
    {
        var requestPaths = new List<string>();
        string? routeRequestBody = null;
        var tools = BuiltInToolCatalog.All.Where(tool => tool.Name is "agent_delegate").ToArray();
        var executor = CreateExecutor(
            tools,
            new Dictionary<string, string?>
            {
                ["OpenParrot:ConnectBaseUrl"] = "http://connect.test",
                ["OpenParrot:RouteBaseUrl"] = "http://route.test",
                ["OpenParrot:SessionBaseUrl"] = "http://session.test",
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPaths.Add(request.RequestUri?.ToString() ?? string.Empty);

                if (request.RequestUri?.ToString() == "http://connect.test/api/agents/scribe")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"agentId\":\"scribe\",\"displayName\":\"Scribe\",\"provider\":\"OpenAI\",\"model\":\"gpt-4o-mini\",\"updatedAt\":\"2026-04-07T08:00:00Z\"}")
                    };
                }

                if (request.RequestUri?.ToString() == "http://route.test/api/route")
                {
                    routeRequestBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                    return new HttpResponseMessage(HttpStatusCode.Accepted)
                    {
                        Content = new StringContent("{\"requestId\":\"42\",\"agentId\":\"scribe\",\"queueName\":\"scribe\",\"enqueuedAt\":\"2026-04-07T08:01:00Z\"}")
                    };
                }

                if (request.RequestUri?.ToString()?.StartsWith("http://session.test/api/runs/by-correlation/", StringComparison.Ordinal) == true)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-parent",
            ToolCallId: "call-delegate",
            ToolName: "agent_delegate",
            ArgumentsJson: "{\"targetAgentId\":\"scribe\",\"task\":\"Summarize the release notes.\"}",
            DelegationOwnerAgentId: "root-owner",
            WorkflowArtifactPlanId: "plan-shared"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("http://connect.test/api/agents/scribe", requestPaths[0]);
        Assert.Equal("http://route.test/api/route", requestPaths[1]);
        Assert.StartsWith("http://session.test/api/runs/by-correlation/", requestPaths[2], StringComparison.Ordinal);
        Assert.NotNull(routeRequestBody);
        Assert.Contains("\"agentId\":\"scribe\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"userId\":\"u-1\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"message\":\"Summarize the release notes.\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"correlationId\":\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"suppressUserVisibleOutput\":true", routeRequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"delegationOwnerAgentId\":\"root-owner\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"delegationParent\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"sourceAgentId\":\"jarvis\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"sourceRunId\":\"run-parent\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"sourceToolCallId\":\"call-delegate\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"workflowArtifactPlanId\":\"plan-shared\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"sourceWorkflowArtifactPlanId\":\"plan-shared\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"sourceMessage\":\"Summarize the release notes.\"", routeRequestBody, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"queued\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"targetAgentId\":\"scribe\"", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsActionableError_WhenDelegationEnqueueIsForbidden()
    {
        var tools = BuiltInToolCatalog.All.Where(tool => tool.Name is "agent_delegate").ToArray();
        var executor = CreateExecutor(
            tools,
            new Dictionary<string, string?>
            {
                ["OpenParrot:ConnectBaseUrl"] = "http://connect.test",
                ["OpenParrot:RouteBaseUrl"] = "http://route.test",
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                if (request.RequestUri?.ToString() == "http://connect.test/api/agents/scribe")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"agentId\":\"scribe\",\"displayName\":\"Scribe\",\"provider\":\"OpenAI\",\"model\":\"gpt-4o-mini\",\"updatedAt\":\"2026-04-07T08:00:00Z\"}")
                    };
                }

                if (request.RequestUri?.ToString() == "http://route.test/api/route")
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("{\"error\":\"upstream_error\"}")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-parent",
            ToolCallId: "call-delegate-forbidden",
            ToolName: "agent_delegate",
            ArgumentsJson: "{\"targetAgentId\":\"scribe\",\"task\":\"Summarize the release notes.\"}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Delegation enqueue was forbidden (403)", result.Error, StringComparison.Ordinal);
        Assert.Contains("Identity-issued 'route' service principal", result.Error, StringComparison.Ordinal);
        Assert.Contains("OpenParrot:Security:Services:route:Scopes", result.Error, StringComparison.Ordinal);
        Assert.Contains("retrying agent_delegate will not resolve it", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsWorkflowArgumentsOnStandaloneDelegation_WithoutSideEffects()
    {
        var requestPaths = new List<string>();
        var tool = BuiltInToolCatalog.All.Single(definition => definition.Name == "agent_delegate");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPaths.Add(request.RequestUri?.ToString() ?? string.Empty);
                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-parent",
            ToolCallId: "call-delegate-invalid-plan",
            ToolName: "agent_delegate",
            ArgumentsJson: """
                {
                  "targetAgentId": "scribe",
                  "task": "Summarize the repository.",
                  "planId": "prod_repo_info_github"
                }
                """), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("unexpected_argument", result.Failure?.Code);
        Assert.Equal("planId", result.Failure?.ArgumentPath);
        Assert.DoesNotContain("prod_repo_info_github", result.SafeError, StringComparison.Ordinal);
        Assert.Empty(requestPaths);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsPlanAppendFields_WithoutPlanId()
    {
        var tool = BuiltInToolCatalog.All.Single(definition => definition.Name == "agent_delegation_plan_append");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe"
            });

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-parent",
            ToolCallId: "call-delegate-missing-plan",
            ToolName: "agent_delegation_plan_append",
            ArgumentsJson: """
                {
                  "targetAgentId": "scribe",
                  "task": "Summarize the repository.",
                  "nodeId": "summary"
                }
                """), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("missing_required_argument", result.Failure?.Code);
        Assert.Equal("planId", result.Failure?.ArgumentPath);
    }

    [Theory]
    [InlineData("nodeId", "\"summary\"")]
    [InlineData("dependsOn", "[\"root\"]")]
    [InlineData("continueOnFailure", "true")]
    public async Task ExecuteAsync_RejectsMeaningfulPlanAppendFields_WithBlankPlanId(
        string fieldName,
        string fieldValueJson)
    {
        var tool = BuiltInToolCatalog.All.Single(definition => definition.Name == "agent_delegation_plan_append");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe"
            });
        var argumentsJson = $$"""
            {
              "targetAgentId": "scribe",
              "task": "Summarize the repository.",
              "planId": "",
              "{{fieldName}}": {{fieldValueJson}}
            }
            """;

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-parent",
            ToolCallId: "call-delegate-blank-plan",
            ToolName: "agent_delegation_plan_append",
            ArgumentsJson: argumentsJson), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("string_too_short", result.Failure?.Code);
        Assert.Equal("planId", result.Failure?.ArgumentPath);
    }

    [Fact]
    public void BuiltInToolCatalog_SeparatesStandaloneAndWorkflowDelegationArguments()
    {
        var standaloneTool = BuiltInToolCatalog.All.Single(definition => definition.Name == "agent_delegate");
        var appendTool = BuiltInToolCatalog.All.Single(definition => definition.Name == "agent_delegation_plan_append");

        Assert.Contains("standalone task", standaloneTool.Description, StringComparison.Ordinal);
        Assert.Contains("does not create or modify workflows", standaloneTool.Description, StringComparison.Ordinal);
        Assert.Contains("existing non-terminal workflow", appendTool.Description, StringComparison.Ordinal);

        using var standaloneSchema = JsonDocument.Parse(standaloneTool.GetRequiredParametersSchema());
        var standaloneProperties = standaloneSchema.RootElement.GetProperty("properties");
        Assert.Equal(2, standaloneProperties.EnumerateObject().Count());
        Assert.True(standaloneProperties.TryGetProperty("targetAgentId", out _));
        Assert.True(standaloneProperties.TryGetProperty("task", out _));

        using var appendSchema = JsonDocument.Parse(appendTool.GetRequiredParametersSchema());
        var properties = appendSchema.RootElement.GetProperty("properties");
        var planIdDescription = properties.GetProperty("planId").GetProperty("description").GetString();
        Assert.Contains("Exact opaque 32-character ID", planIdDescription, StringComparison.Ordinal);
        Assert.Contains("Never invent this value", planIdDescription, StringComparison.Ordinal);
        Assert.Equal(WorkflowNodeNameValidator.MaxLength, properties.GetProperty("nodeId").GetProperty("maxLength").GetInt32());
        Assert.Equal(WorkflowNodeNameValidator.Pattern, properties.GetProperty("nodeId").GetProperty("pattern").GetString());
        var required = appendSchema.RootElement.GetProperty("required").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains("planId", required);
        Assert.Contains("targetAgentId", required);
        Assert.Contains("task", required);
    }

    [Fact]
    public async Task ExecuteAsync_DelegatesTask_WaitsForFastChildCompletion()
    {
        var correlationLookupCount = 0;
        var tools = BuiltInToolCatalog.All.Where(tool => tool.Name is "agent_delegate").ToArray();
        var executor = CreateExecutor(
            tools,
            new Dictionary<string, string?>
            {
                ["OpenParrot:ConnectBaseUrl"] = "http://connect.test",
                ["OpenParrot:RouteBaseUrl"] = "http://route.test",
                ["OpenParrot:SessionBaseUrl"] = "http://session.test",
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                if (request.RequestUri?.ToString() == "http://connect.test/api/agents/scribe")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"agentId\":\"scribe\",\"displayName\":\"Scribe\",\"provider\":\"OpenAI\",\"model\":\"gpt-4o-mini\",\"updatedAt\":\"2026-04-07T08:00:00Z\"}")
                    };
                }

                if (request.RequestUri?.ToString() == "http://route.test/api/route")
                {
                    return new HttpResponseMessage(HttpStatusCode.Accepted)
                    {
                        Content = new StringContent("{\"requestId\":\"42\",\"agentId\":\"scribe\",\"queueName\":\"scribe\",\"enqueuedAt\":\"2026-04-07T08:01:00Z\"}")
                    };
                }

                if (request.RequestUri?.ToString()?.StartsWith("http://session.test/api/runs/by-correlation/", StringComparison.Ordinal) == true)
                {
                    correlationLookupCount++;
                    if (correlationLookupCount == 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"runId\":\"child-run-1\",\"agentId\":\"scribe\",\"userId\":\"u-1\",\"channel\":\"App\",\"status\":\"Completed\",\"createdAt\":\"2026-04-07T08:00:00Z\",\"startedAt\":\"2026-04-07T08:00:02Z\",\"completedAt\":\"2026-04-07T08:00:10Z\",\"failureReason\":null,\"correlationId\":\"delegation-123\"}")
                    };
                }

                if (request.RequestUri?.ToString() == "http://session.test/api/runs/child-run-1/steps")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"items\":[{\"stepId\":\"step-1\",\"runId\":\"child-run-1\",\"stepOrder\":1,\"stepType\":\"FinalResponseStored\",\"status\":\"completed\",\"name\":\"final-response\",\"input\":null,\"output\":\"Delegated answer\",\"startedAt\":\"2026-04-07T08:00:10Z\",\"completedAt\":\"2026-04-07T08:00:10Z\",\"error\":null}],\"nextCursor\":null}")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-parent",
            ToolCallId: "call-delegate",
            ToolName: "agent_delegate",
            ArgumentsJson: "{\"targetAgentId\":\"scribe\",\"task\":\"Summarize the release notes.\"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"status\":\"completed\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"finalText\":\"Delegated answer\"", result.ResultJson, StringComparison.Ordinal);
        Assert.True(correlationLookupCount >= 2);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsDelegationStatus_WithFinalText()
    {
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "agent_delegation_status");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SessionBaseUrl"] = "http://session.test"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                if (request.RequestUri?.ToString() == "http://session.test/api/runs/by-correlation/delegation-123")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"runId\":\"child-run-1\",\"agentId\":\"scribe\",\"userId\":\"u-1\",\"channel\":\"App\",\"status\":\"Completed\",\"createdAt\":\"2026-04-07T08:00:00Z\",\"startedAt\":\"2026-04-07T08:00:02Z\",\"completedAt\":\"2026-04-07T08:00:10Z\",\"failureReason\":null,\"correlationId\":\"delegation-123\"}")
                    };
                }

                if (request.RequestUri?.ToString() == "http://session.test/api/runs/child-run-1/steps")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"items\":[{\"stepId\":\"step-1\",\"runId\":\"child-run-1\",\"stepOrder\":1,\"stepType\":\"FinalResponseStored\",\"status\":\"completed\",\"name\":\"final-response\",\"input\":null,\"output\":\"Delegated answer\",\"startedAt\":\"2026-04-07T08:00:10Z\",\"completedAt\":\"2026-04-07T08:00:10Z\",\"error\":null}],\"nextCursor\":null}")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-parent",
            ToolCallId: "call-status",
            ToolName: "agent_delegation_status",
            ArgumentsJson: "{\"delegationId\":\"delegation-123\"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"status\":\"completed\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"finalText\":\"Delegated answer\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"targetAgentId\":\"scribe\"", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_DelegationStatus_WaitsForCompletion_WhenInitiallyQueued()
    {
        var lookupCount = 0;
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "agent_delegation_status");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SessionBaseUrl"] = "http://session.test"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                if (request.RequestUri?.ToString() == "http://session.test/api/runs/by-correlation/delegation-123")
                {
                    lookupCount++;
                    if (lookupCount == 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"runId\":\"child-run-1\",\"agentId\":\"scribe\",\"userId\":\"u-1\",\"channel\":\"App\",\"status\":\"Completed\",\"createdAt\":\"2026-04-07T08:00:00Z\",\"startedAt\":\"2026-04-07T08:00:02Z\",\"completedAt\":\"2026-04-07T08:00:10Z\",\"failureReason\":null,\"correlationId\":\"delegation-123\"}")
                    };
                }

                if (request.RequestUri?.ToString() == "http://session.test/api/runs/child-run-1/steps")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"items\":[{\"stepId\":\"step-1\",\"runId\":\"child-run-1\",\"stepOrder\":1,\"stepType\":\"FinalResponseStored\",\"status\":\"completed\",\"name\":\"final-response\",\"input\":null,\"output\":\"Delegated answer\",\"startedAt\":\"2026-04-07T08:00:10Z\",\"completedAt\":\"2026-04-07T08:00:10Z\",\"error\":null}],\"nextCursor\":null}")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "u-1",
            Channel: ChannelKind.App,
            RunId: "run-parent",
            ToolCallId: "call-status",
            ToolName: "agent_delegation_status",
            ArgumentsJson: "{\"delegationId\":\"delegation-123\"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"status\":\"completed\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"finalText\":\"Delegated answer\"", result.ResultJson, StringComparison.Ordinal);
        Assert.True(lookupCount >= 2);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsStructuredJobs_ReturnsEmptyJobsArray()
    {
        var requestPaths = new List<string>();
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "settings_job_read");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPaths.Add(request.RequestUri?.ToString() ?? string.Empty);

                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("[]")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "user-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-read-empty-jobs",
            ToolName: "settings_job_read",
            ArgumentsJson: "{}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Single(requestPaths);
        Assert.Equal("http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs", requestPaths[0]);
        Assert.Contains("\"resourceType\":\"job\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"agentId\":\"jarvis\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"jobs\":[]", result.ResultJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("settings_job_read", "{}")]
    [InlineData("settings_job_write", "{\"operation\":\"delete\",\"jobId\":\"daily-briefing\"}")]
    public async Task ExecuteAsync_JobSettingsTools_RequireAuthenticatedUserContext(string toolName, string argumentsJson)
    {
        var executor = CreateExecutor([BuiltInToolCatalog.All.First(definition => definition.Name == toolName)]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-no-job-user",
            ToolCallId: "call-no-job-user",
            ToolName: toolName,
            ArgumentsJson: argumentsJson), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("authenticated user context", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ToolExecutionFailureKind.AuthenticationRequired, result.FailureKind);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsStructuredJobs_ForAllowlistedTargetAgent_ThroughSettingsRead()
    {
        var requestPaths = new List<string>();
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "settings_job_read");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPaths.Add(request.RequestUri?.ToString() ?? string.Empty);

                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/users/user-1/agents/scribe/jobs")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("[]")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "user-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-target-jobs-read",
            ToolName: "settings_job_read",
            ArgumentsJson: "{\"agentId\":\"scribe\"}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Single(requestPaths);
        Assert.Equal("http://settings.test/api/settings/runtime/users/user-1/agents/scribe/jobs", requestPaths[0]);
        Assert.Contains("\"agentId\":\"scribe\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"jobs\":[]", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesStructuredJobs_ForAllowlistedTargetAgent_ThroughSettingsWrite()
    {
        var requestPaths = new List<string>();
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "settings_job_write");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:Agents:jarvis:DelegationAllowlist"] = "scribe"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPaths.Add(request.RequestUri?.ToString() ?? string.Empty);

                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/users/user-1/agents/scribe/jobs/daily-briefing")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"agentId\":\"scribe\",\"jobId\":\"daily-briefing\",\"name\":\"Daily Briefing\",\"description\":\"Send it\",\"schedule\":\"0 6 * * *\",\"message\":\"Brief me\",\"enabled\":true,\"timeZone\":\"Europe/Berlin\",\"updatedAt\":\"2026-04-07T08:02:00Z\",\"creatorUserId\":\"user-1\",\"executionMode\":\"Message\"}")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "user-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-target-jobs-upsert",
            ToolName: "settings_job_write",
            ArgumentsJson: "{\"agentId\":\"scribe\",\"jobs\":[{\"jobId\":\"daily-briefing\",\"name\":\"Daily Briefing\",\"description\":\"Send it\",\"schedule\":\"0 6 * * *\",\"message\":\"Brief me\",\"enabled\":true,\"timeZone\":\"Europe/Berlin\",\"executionMode\":\"Message\"}]}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Single(requestPaths);
        Assert.Equal("http://settings.test/api/settings/runtime/users/user-1/agents/scribe/jobs/daily-briefing", requestPaths[0]);
        Assert.Contains("\"agentId\":\"scribe\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("daily-briefing", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesStructuredJobs_ForCurrentAgent_ThroughSettingsWrite()
    {
        var requestPaths = new List<string>();
        var requestBodies = new List<string>();
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "settings_job_write");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPaths.Add(request.RequestUri?.ToString() ?? string.Empty);
                requestBodies.Add(request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty);

                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/daily-briefing")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"agentId\":\"jarvis\",\"jobId\":\"daily-briefing\",\"name\":\"Daily Briefing\",\"description\":\"Send it\",\"schedule\":\"0 6 * * *\",\"message\":\"Brief me\",\"enabled\":true,\"timeZone\":\"Europe/Berlin\",\"updatedAt\":\"2026-04-08T19:29:00Z\",\"creatorUserId\":\"user-1\",\"executionMode\":\"Message\"}")
                    };
                }

                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/security-news-evening")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"agentId\":\"jarvis\",\"jobId\":\"security-news-evening\",\"name\":\"Security News Evening\",\"description\":\"Send it\",\"schedule\":\"15 21 * * *\",\"message\":\"Security News\",\"enabled\":true,\"timeZone\":\"Europe/Berlin\",\"updatedAt\":\"2026-04-08T19:30:00Z\",\"creatorUserId\":\"user-1\",\"executionMode\":\"Message\"}")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "user-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-self-jobs-upsert",
            ToolName: "settings_job_write",
            ArgumentsJson: "{\"jobs\":[{\"jobId\":\"daily-briefing\",\"name\":\"Daily Briefing\",\"description\":\"Send it\",\"schedule\":\"0 6 * * *\",\"message\":\"Brief me\",\"enabled\":true,\"timeZone\":\"Europe/Berlin\",\"executionMode\":\"Message\",\"creatorUserId\":\"user-jaz0n\"},{\"jobId\":\"security-news-evening\",\"name\":\"Security News Evening\",\"description\":\"Send it\",\"schedule\":\"15 21 * * *\",\"message\":\"Security News\",\"enabled\":true,\"timeZone\":\"Europe/Berlin\",\"executionMode\":\"Message\"}]}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, requestPaths.Count);
        Assert.Equal("http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/daily-briefing", requestPaths[0]);
        Assert.Equal("http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/security-news-evening", requestPaths[1]);
        Assert.All(requestBodies, body => Assert.Contains("\"creatorUserId\":\"user-1\"", body, StringComparison.Ordinal));
        Assert.DoesNotContain(requestBodies, body => body.Contains("user-jaz0n", StringComparison.Ordinal));
        Assert.Contains("\"agentId\":\"jarvis\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("daily-briefing", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("security-news-evening", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesSingleJob_ThroughSettingsWrite()
    {
        var requestPaths = new List<string>();
        string? requestBody = null;
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "settings_job_write");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPaths.Add(request.RequestUri?.ToString() ?? string.Empty);
                requestBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();

                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/daily-briefing" && request.Method == HttpMethod.Put)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"agentId\":\"jarvis\",\"jobId\":\"daily-briefing\",\"name\":\"Daily Briefing\",\"description\":\"Send it\",\"schedule\":\"0 6 * * *\",\"message\":\"Brief me\",\"enabled\":true,\"timeZone\":\"Europe/Berlin\",\"updatedAt\":\"2026-04-07T08:02:00Z\",\"creatorUserId\":\"user-1\",\"executionMode\":\"Message\"}")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "user-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-single-job",
            ToolName: "settings_job_write",
            ArgumentsJson: "{\"jobId\":\"daily-briefing\",\"job\":{\"jobId\":\"daily-briefing\",\"name\":\"Daily Briefing\",\"description\":\"Send it\",\"schedule\":\"0 6 * * *\",\"message\":\"Brief me\",\"enabled\":true,\"timeZone\":\"Europe/Berlin\",\"executionMode\":\"Message\"}}"), CancellationToken.None);

        Assert.True(result.Success, result.ResultJson);
        Assert.Single(requestPaths);
        Assert.Equal("http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/daily-briefing", requestPaths[0]);
        Assert.Contains("\"name\":\"Daily Briefing\"", requestBody, StringComparison.Ordinal);
        Assert.Contains("\"creatorUserId\":\"user-1\"", requestBody, StringComparison.Ordinal);
        Assert.Contains("\"agentId\":\"jarvis\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("\"operation\":\"upsert\"", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WritesSingleJob_NormalizesDirectExecutionModeAlias()
    {
        var requestPaths = new List<string>();
        string? requestBody = null;
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "settings_job_write");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPaths.Add(request.RequestUri?.ToString() ?? string.Empty);
                requestBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();

                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/sardinia-daily-17" && request.Method == HttpMethod.Put)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"agentId\":\"jarvis\",\"jobId\":\"sardinia-daily-17\",\"name\":\"Sardinia daily tip\",\"description\":\"Run the sardinia skill every day at 17:00.\",\"schedule\":\"0 17 * * *\",\"message\":\"/sardinia\",\"enabled\":true,\"timeZone\":\"UTC\",\"updatedAt\":\"2026-04-07T08:02:00Z\",\"creatorUserId\":\"user-1\",\"executionMode\":\"Message\"}")
                    };
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "user-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-single-job-direct",
            ToolName: "settings_job_write",
            ArgumentsJson: "{\"operation\":\"upsert\",\"jobId\":\"sardinia-daily-17\",\"job\":{\"jobId\":\"sardinia-daily-17\",\"name\":\"Sardinia daily tip\",\"description\":\"Run the sardinia skill every day at 17:00.\",\"schedule\":\"0 17 * * *\",\"message\":\"/sardinia\",\"enabled\":true,\"timeZone\":\"UTC\",\"creatorUserId\":\"\",\"executionMode\":\"direct\",\"delegationTemplateId\":\"\"},\"jobs\":[{\"jobId\":\"sardinia-daily-17\",\"name\":\"Sardinia daily tip\",\"description\":\"Run the sardinia skill every day at 17:00.\",\"schedule\":\"0 17 * * *\",\"message\":\"/sardinia\",\"enabled\":true,\"timeZone\":\"UTC\",\"creatorUserId\":\"\",\"executionMode\":\"direct\",\"delegationTemplateId\":\"\"}]}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Single(requestPaths);
        Assert.Equal("http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/sardinia-daily-17", requestPaths[0]);
        Assert.Contains("\"executionMode\":\"Message\"", requestBody, StringComparison.Ordinal);
        Assert.Contains("\"creatorUserId\":\"user-1\"", requestBody, StringComparison.Ordinal);
        Assert.Contains("\"jobId\":\"sardinia-daily-17\"", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_DeletesSingleJob_ThroughSettingsWrite()
    {
        var requestPaths = new List<string>();
        var tool = BuiltInToolCatalog.All.First(definition => definition.Name == "settings_job_write");
        var executor = CreateExecutor(
            [tool],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
            },
            new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
            {
                requestPaths.Add($"{request.Method} {request.RequestUri}");

                if (request.RequestUri?.ToString() == "http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/daily-briefing" && request.Method == HttpMethod.Delete)
                {
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                throw new InvalidOperationException($"unexpected request {request.RequestUri}");
            }))));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "user-1",
            Channel: ChannelKind.App,
            RunId: "run-1",
            ToolCallId: "call-delete-job",
            ToolName: "settings_job_write",
            ArgumentsJson: "{\"operation\":\"delete\",\"jobId\":\"daily-briefing\"}"), CancellationToken.None);

        Assert.True(result.Success, result.ResultJson);
        Assert.Single(requestPaths);
        Assert.Equal("DELETE http://settings.test/api/settings/runtime/users/user-1/agents/jarvis/jobs/daily-briefing", requestPaths[0]);
        Assert.Contains("\"operation\":\"delete\"", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltInToolCatalog_DefinesDedicatedSettingsTools_WithNarrowSchemas()
    {
        var expectedNames = new[]
        {
            "settings_agent_config_read",
            "settings_agent_config_write",
            "settings_agent_instructions_read",
            "settings_agent_instructions_write",
            "settings_memory_read",
            "settings_memory_write",
            "settings_job_read",
            "settings_job_write",
            "settings_skill_read",
            "settings_skill_write",
            "settings_tool_definition_read",
            "settings_tool_definition_write"
        };

        foreach (var name in expectedNames)
        {
            var tool = BuiltInToolCatalog.All.Single(definition => definition.Name == name);
            using var schema = JsonDocument.Parse(tool.GetRequiredParametersSchema());
            var properties = schema.RootElement.GetProperty("properties");
            Assert.False(properties.TryGetProperty("resourceType", out _));
            Assert.False(properties.TryGetProperty("content", out _));
        }
    }

    [Fact]
    public async Task ExecuteAsync_WritesMemory_ThroughDedicatedSettingsMemoryWriteTool()
    {
        string? requestBody = null;
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri?.ToString() == "http://settings.test/api/settings/users/user-1/agents/jarvis/memory"
                && request.Method == HttpMethod.Put)
            {
                requestBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"agentId\":\"jarvis\",\"memory\":\"Persisted note\",\"updatedAt\":\"2026-04-15T10:00:00Z\",\"userId\":\"user-1\"}")
                };
            }

            throw new InvalidOperationException($"unexpected request {request.Method} {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_memory_write")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:ConnectBaseUrl"] = "http://connect-must-not-be-used.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: "user-1",
            Channel: ChannelKind.App,
            RunId: "run-memory-dedicated",
            ToolCallId: "call-memory-dedicated",
            ToolName: "settings_memory_write",
            ArgumentsJson: "{\"memory\":\"Persisted note\",\"mode\":\"append\"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Persisted note", requestBody, StringComparison.Ordinal);
        Assert.Contains("\"resourceType\":\"memory\"", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsAllSharedSkills_WhenDedicatedSkillReadUsesWildcardName()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri?.ToString() == "http://settings.test/api/settings/skills")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[{\"name\":\"briefing\",\"description\":\"Briefing\",\"markdown\":\"# Briefing\",\"updatedAt\":\"2026-04-15T09:30:00Z\",\"ownerAgentId\":null,\"shortName\":null},{\"name\":\"not-allowed\",\"description\":\"No\",\"markdown\":\"# No\",\"updatedAt\":\"2026-04-15T09:30:00Z\",\"ownerAgentId\":null,\"shortName\":null}]")
                };
            }

            throw new InvalidOperationException($"unexpected request {request.Method} {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_read")],
            new Dictionary<string, string?>
            {
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:Agents:jarvis:SkillAllowlist"] = "briefing"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-skill-wildcard",
            ToolCallId: "call-skill-wildcard",
            ToolName: "settings_skill_read",
            ArgumentsJson: "{\"name\":\"*\"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"name\":\"*\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("briefing", result.ResultJson, StringComparison.Ordinal);
        Assert.DoesNotContain("not-allowed", result.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ReadsAllToolDefinitions_WhenDedicatedToolDefinitionReadUsesWildcardName()
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri?.ToString() == "http://settings.test/api/settings/tools")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[{\"name\":\"echo_json\",\"definition\":{\"name\":\"echo_json\",\"description\":\"Echo\",\"parametersJson\":\"{}\",\"kind\":\"external\",\"timeoutMs\":1000},\"updatedAt\":\"2026-04-15T09:30:00Z\"}]")
                };
            }

            throw new InvalidOperationException($"unexpected request {request.Method} {request.RequestUri}");
        }));

        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_tool_definition_read")],
            new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://settings.test" },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-tool-definition-wildcard",
            ToolCallId: "call-tool-definition-wildcard",
            ToolName: "settings_tool_definition_read",
            ArgumentsJson: "{\"name\":\"*\"}"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("\"name\":\"*\"", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains("echo_json", result.ResultJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("settings_agent_config_read", "{}", null, "\"agent\":null")]
    [InlineData("settings_agent_instructions_read", "{}", null, "\"markdown\":\"\"")]
    [InlineData("settings_memory_read", "{}", "user-1", "\"memory\":\"\"")]
    [InlineData("settings_job_read", "{}", "user-1", "\"jobs\":[]")]
    [InlineData("settings_skill_read", "{\"name\":\"missing-skill\"}", null, "\"skill\":null")]
    [InlineData("settings_tool_definition_read", "{\"name\":\"missing-tool\"}", null, "\"definition\":null")]
    public async Task ExecuteAsync_ReturnsSuccessfulFoundFalse_ForMissingSettingsResource(
        string toolName,
        string argumentsJson,
        string? userId,
        string expectedEmptyValue)
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            if (toolName == "settings_skill_read"
                && request.RequestUri?.AbsolutePath == "/api/settings/skills")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}")
            };
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == toolName)],
            new Dictionary<string, string?>
            {
                ["OpenParrot:ConnectBaseUrl"] = "http://connect.test",
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: userId,
            Channel: ChannelKind.App,
            RunId: "run-missing-settings-resource",
            ToolCallId: "call-missing-settings-resource",
            ToolName: toolName,
            ArgumentsJson: argumentsJson), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("\"found\":false", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains(expectedEmptyValue, result.ResultJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("settings_agent_config_read", "{}", null)]
    [InlineData("settings_agent_instructions_read", "{}", null)]
    [InlineData("settings_memory_read", "{}", "user-1")]
    [InlineData("settings_job_read", "{}", "user-1")]
    [InlineData("settings_skill_read", "{\"name\":\"briefing\"}", null)]
    [InlineData("settings_tool_definition_read", "{\"name\":\"echo_json\"}", null)]
    public async Task ExecuteAsync_ReturnsFoundTrue_ForExistingSettingsResource(
        string toolName,
        string argumentsJson,
        string? userId)
    {
        var responseJson = toolName switch
        {
            "settings_agent_config_read" => "{\"agentId\":\"jarvis\",\"displayName\":\"Jarvis\",\"description\":\"Assistant\",\"provider\":\"OpenAI\",\"model\":\"gpt-5.4-mini\",\"updatedAt\":\"2026-04-15T09:00:00Z\"}",
            "settings_agent_instructions_read" => "{\"agentId\":\"jarvis\",\"markdown\":\"# Instructions\",\"updatedAt\":\"2026-04-15T09:00:00Z\"}",
            "settings_memory_read" => "{\"agentId\":\"jarvis\",\"memory\":\"\",\"updatedAt\":\"2026-04-15T09:00:00Z\",\"userId\":\"user-1\"}",
            "settings_job_read" => "[]",
            "settings_skill_read" => "{\"name\":\"briefing\",\"description\":\"Briefing\",\"markdown\":\"# Briefing\",\"updatedAt\":\"2026-04-15T09:00:00Z\",\"ownerAgentId\":null,\"shortName\":null}",
            "settings_tool_definition_read" => "{\"name\":\"echo_json\",\"definition\":{\"name\":\"echo_json\",\"description\":\"Echo\",\"parametersJson\":\"{}\",\"kind\":\"external\",\"timeoutMs\":1000},\"updatedAt\":\"2026-04-15T09:00:00Z\"}",
            _ => throw new InvalidOperationException($"Unsupported test tool {toolName}.")
        };
        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseJson)
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == toolName)],
            new Dictionary<string, string?>
            {
                ["OpenParrot:ConnectBaseUrl"] = "http://connect.test",
                ["OpenParrot:SettingsBaseUrl"] = "http://settings.test",
                ["OpenParrot:Agents:jarvis:SkillAllowlist"] = "briefing"
            },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            UserId: userId,
            Channel: ChannelKind.App,
            RunId: "run-existing-settings-resource",
            ToolCallId: "call-existing-settings-resource",
            ToolName: toolName,
            ArgumentsJson: argumentsJson), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("\"found\":true", result.ResultJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("settings_skill_read", "http://settings.test/api/settings/skills", "\"skills\":[]")]
    [InlineData("settings_tool_definition_read", "http://settings.test/api/settings/tools", "\"tools\":[]")]
    public async Task ExecuteAsync_ReturnsFoundTrue_ForEmptySettingsWildcardCollection(
        string toolName,
        string expectedUrl,
        string expectedCollection)
    {
        using var httpClient = new HttpClient(new RecordingHandler(request =>
        {
            Assert.Equal(expectedUrl, request.RequestUri?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]")
            };
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == toolName)],
            new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://settings.test" },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-empty-settings-list",
            ToolCallId: "call-empty-settings-list",
            ToolName: toolName,
            ArgumentsJson: "{\"name\":\"*\"}"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("\"found\":true", result.ResultJson, StringComparison.Ordinal);
        Assert.Contains(expectedCollection, result.ResultJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ExecuteAsync_KeepsNonNotFoundSettingsReadResponsesAsFailures(HttpStatusCode statusCode)
    {
        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent("{\"error\":\"read failed\"}")
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_tool_definition_read")],
            new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://settings.test" },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-settings-read-failure",
            ToolCallId: "call-settings-read-failure",
            ToolName: "settings_tool_definition_read",
            ArgumentsJson: "{\"name\":\"echo_json\"}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Settings read failed", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_KeepsEmptySuccessfulSettingsReadResponseAsFailure()
    {
        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(string.Empty)
        }));
        var executor = CreateExecutor(
            [BuiltInToolCatalog.All.First(tool => tool.Name == "settings_tool_definition_read")],
            new Dictionary<string, string?> { ["OpenParrot:SettingsBaseUrl"] = "http://settings.test" },
            new StubHttpClientFactory(httpClient));

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-empty-settings-response",
            ToolCallId: "call-empty-settings-response",
            ToolName: "settings_tool_definition_read",
            ArgumentsJson: "{\"name\":\"echo_json\"}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public async Task ExecuteAsync_RejectsWildcardIdentifiers_ForDedicatedSettingsWrites()
    {
        var executor = CreateExecutor([BuiltInToolCatalog.All.First(tool => tool.Name == "settings_skill_write")]);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-wildcard-write",
            ToolCallId: "call-wildcard-write",
            ToolName: "settings_skill_write",
            ArgumentsJson: "{\"name\":\"*\",\"description\":\"No\",\"markdown\":\"# No\"}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("only supported for settings reads", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_FindsRegexMatchesAcrossFiles_ForExecuteFileGrepTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-grep-match-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        await File.WriteAllTextAsync(Path.Combine(root, "src", "Foo.cs"),
            "// TODO: implement\npublic class Foo {}\n// TODO: revisit\n");
        await File.WriteAllTextAsync(Path.Combine(root, "src", "Bar.cs"),
            "public class Bar { }\n");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_grep")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Search:IncludeDirectories:0"] = "src",
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-grep-match",
                ToolCallId: "call-grep-match",
                ToolName: "file_grep",
                ArgumentsJson: "{\"pattern\":\"TODO\",\"path\":\"src\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"count\":2", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("src/Foo.cs", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"line\":1", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RespectsIncludePattern_ForExecuteFileGrepTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-grep-include-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "a.cs"), "TODO marker\n");
        await File.WriteAllTextAsync(Path.Combine(root, "b.txt"), "TODO marker\n");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_grep")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-grep-include",
                ToolCallId: "call-grep-include",
                ToolName: "file_grep",
                ArgumentsJson: "{\"pattern\":\"TODO\",\"includePattern\":\"*.cs\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("a.cs", result.ResultJson, StringComparison.Ordinal);
            Assert.DoesNotContain("b.txt", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RespectsCaseSensitive_ForExecuteFileGrepTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-grep-case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "a.cs"), "TODO marker\ntodo lowercase\n");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_grep")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var sensitive = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-grep-case",
                ToolCallId: "call-grep-case",
                ToolName: "file_grep",
                ArgumentsJson: "{\"pattern\":\"TODO\",\"caseSensitive\":true}"), CancellationToken.None);

            Assert.True(sensitive.Success);
            Assert.Contains("\"count\":1", sensitive.ResultJson, StringComparison.Ordinal);

            var insensitive = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-grep-case",
                ToolCallId: "call-grep-case-insensitive",
                ToolName: "file_grep",
                ArgumentsJson: "{\"pattern\":\"TODO\",\"caseSensitive\":false}"), CancellationToken.None);

            Assert.True(insensitive.Success);
            Assert.Contains("\"count\":2", insensitive.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TruncatesAtMaxResults_ForExecuteFileGrepTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-grep-truncate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "many.cs"),
            string.Join("\n", Enumerable.Range(1, 50).Select(i => $"// TODO line {i}")));

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_grep")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-grep-truncate",
                ToolCallId: "call-grep-truncate",
                ToolName: "file_grep",
                ArgumentsJson: "{\"pattern\":\"TODO\",\"maxResults\":3}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"count\":3", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"truncated\":true", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_SkipsBinaryFiles_ForExecuteFileGrepTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-grep-binary-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var binaryPath = Path.Combine(root, "blob.bin");
        await using (var stream = new FileStream(binaryPath, FileMode.Create, FileAccess.Write))
        {
            stream.Write(new byte[] { 0x48, 0x00, 0x65, 0x00, 0x6C, 0x00, 0x6C, 0x6F });
        }

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_grep")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-grep-binary",
                ToolCallId: "call-grep-binary",
                ToolName: "file_grep",
                ArgumentsJson: "{\"pattern\":\"TODO\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"skippedBinary\":1", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"count\":0", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_SkipsTooLargeFiles_ForExecuteFileGrepTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-grep-toobig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var bigPath = Path.Combine(root, "big.txt");
        await File.WriteAllTextAsync(bigPath, new string('a', 4096) + "TODO marker\n");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_grep")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Search:MaxFileBytes"] = "1024",
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-grep-toobig",
                ToolCallId: "call-grep-toobig",
                ToolName: "file_grep",
                ArgumentsJson: "{\"pattern\":\"TODO\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"skippedTooLarge\":1", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsPathOutsideWorkspace_ForExecuteFileGrepTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-grep-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_grep")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-grep-outside",
                ToolCallId: "call-grep-outside",
                ToolName: "file_grep",
                ArgumentsJson: "{\"pattern\":\"TODO\",\"path\":\"/etc/passwd\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("must stay within", result.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_SkipsSettingsBackedArtifacts_ForExecuteFileGrepTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-grep-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "agents", "jarvis"));
        await File.WriteAllTextAsync(Path.Combine(root, "agents", "jarvis", "agent.md"), "# TODO legacy\n");
        await File.WriteAllTextAsync(Path.Combine(root, "open.md"), "TODO visible\n");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_grep")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:SettingsBaseUrl"] = "http://settings",
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-grep-settings",
                ToolCallId: "call-grep-settings",
                ToolName: "file_grep",
                ArgumentsJson: "{\"pattern\":\"TODO\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"count\":1", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"skippedDenied\":1", result.ResultJson, StringComparison.Ordinal);
            Assert.DoesNotContain("agents/jarvis/agent.md", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsMatchingFiles_ForExecuteFileGlobTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-glob-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        await File.WriteAllTextAsync(Path.Combine(root, "src", "Foo.cs"), "");
        await File.WriteAllTextAsync(Path.Combine(root, "src", "Bar.cs"), "");
        await File.WriteAllTextAsync(Path.Combine(root, "src", "Notes.txt"), "");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_glob")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-glob-files",
                ToolCallId: "call-glob-files",
                ToolName: "file_glob",
                ArgumentsJson: "{\"pattern\":\"src/**/*.cs\"}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("src/Foo.cs", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("src/Bar.cs", result.ResultJson, StringComparison.Ordinal);
            Assert.DoesNotContain("Notes.txt", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_IncludesDirectoriesWhenAsked_ForExecuteFileGlobTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-glob-dirs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src", "nested"));
        await File.WriteAllTextAsync(Path.Combine(root, "src", "Foo.cs"), "");

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_glob")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-glob-dirs",
                ToolCallId: "call-glob-dirs",
                ToolName: "file_glob",
                ArgumentsJson: "{\"pattern\":\"src/**/*.cs\",\"includeDirectories\":true}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("src/Foo.cs", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"type\":\"directory\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("src", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsPathOutsideWorkspace_ForExecuteFileGlobTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-glob-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_glob")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-glob-outside",
                ToolCallId: "call-glob-outside",
                ToolName: "file_glob",
                ArgumentsJson: "{\"pattern\":\"**/*.cs\",\"path\":\"/etc\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("must stay within", result.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TruncatesAtMaxResults_ForExecuteFileGlobTool()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-glob-truncate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        for (var i = 0; i < 10; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(root, $"file{i}.txt"), "");
        }

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_glob")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:Tools:Search:SkipDirectories"] = string.Empty
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-glob-truncate",
                ToolCallId: "call-glob-truncate",
                ToolName: "file_glob",
                ArgumentsJson: "{\"pattern\":\"*.txt\",\"maxResults\":3}"), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains("\"count\":3", result.ResultJson, StringComparison.Ordinal);
            Assert.Contains("\"truncated\":true", result.ResultJson, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ToolExecutor CreateExecutor(
        IReadOnlyList<ToolDefinition> tools,
        IDictionary<string, string?>? values = null,
        IHttpClientFactory? httpClientFactory = null,
        IReadOnlyList<ToolDefinition>? registeredTools = null,
        OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool? additionalBuiltinTool = null,
        IWorkflowArtifactStore? workflowArtifactStore = null,
        OpenParrot.Route.Services.Tools.External.IExternalToolRunner? externalToolRunner = null,
        IMcpToolRunner? mcpToolRunner = null,
        bool registerVirusScan = false)
    {
        var mergedValues = new Dictionary<string, string?>
        {
            ["OpenParrot:Agents:jarvis:AllowedToolRiskLevels"] = "low,medium",
            ["OpenParrot:Agents:jarvis:Capabilities"] = "ops.access,file.access,web.access"
        };

        if (values is not null)
        {
            foreach (var pair in values)
            {
                mergedValues[pair.Key] = pair.Value;
            }
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(mergedValues)
            .Build();
        var registry = new StubToolRegistry(tools, registeredTools ?? tools);
        var agentRuntimeConfigResolver = new AgentRuntimeConfigResolver(config, NullLogger<AgentRuntimeConfigResolver>.Instance);
        var toolPolicyService = new ToolPolicyService(config);
        var effectiveHttpClientFactory = httpClientFactory ?? new StubHttpClientFactory(new HttpClient(new RecordingHandler(_ => throw new InvalidOperationException("unexpected http call"))));
        var effectiveExternalToolRunner = externalToolRunner
            ?? new OpenParrot.Route.Services.Tools.External.ExternalToolRunner(
                config,
                effectiveHttpClientFactory,
                NullLogger<OpenParrot.Route.Services.Tools.External.ExternalToolRunner>.Instance);
        var settingsClient = new RouteSettingsClient(config, effectiveHttpClientFactory, NullLogger<RouteSettingsClient>.Instance);
        var workspaceGuard = new OpenParrot.Route.Services.Tools.Workspace.WorkspacePathGuard(config);
        var artifactStore = workflowArtifactStore ?? new WorkflowArtifactStore(workspaceGuard);
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IToolRegistry>(registry);
        services.AddSingleton<IToolArgumentValidator>(new ToolArgumentValidator());
        services.AddSingleton(agentRuntimeConfigResolver);
        services.AddSingleton<IToolPolicyService>(toolPolicyService);
        services.AddSingleton<IDelegationStatusResolver>(new DelegationStatusResolver(effectiveHttpClientFactory, config));
        services.AddSingleton<IHttpClientFactory>(effectiveHttpClientFactory);
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints(config));
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Infrastructure.HttpToolGateway(effectiveHttpClientFactory));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Execution.IToolConcurrencyLimiter>(new OpenParrot.Route.Services.Tools.Execution.ToolConcurrencyLimiter(config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Execution.IToolRateLimiter>(new OpenParrot.Route.Services.Tools.Execution.ToolRateLimiter(config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Workspace.IWorkspacePathGuard>(workspaceGuard);
        services.AddSingleton<IWorkflowArtifactStore>(artifactStore);
        services.AddSingleton(settingsClient);
        if (additionalBuiltinTool is not null)
        {
            services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(additionalBuiltinTool);
        }
        services.AddSingleton<OpenParrot.Route.Services.Tools.External.IExternalToolRunner>(effectiveExternalToolRunner);
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Archive.ArchiveExtractor(config, workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Archive.IArchiveExtractor>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Archive.ArchiveExtractor>());
        services.AddSingleton<OpenParrot.Route.Services.Tools.FileExtractAdapter>(sp => new OpenParrot.Route.Services.Tools.FileExtractAdapter(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Archive.IArchiveExtractor>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.FileExtractAdapter>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Archive.ArchiveCompressor(config, workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Archive.IArchiveCompressor>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Archive.ArchiveCompressor>());
        services.AddSingleton<OpenParrot.Route.Services.Tools.FileCompressAdapter>(sp => new OpenParrot.Route.Services.Tools.FileCompressAdapter(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Archive.IArchiveCompressor>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.FileCompressAdapter>());
        if (registerVirusScan)
        {
            services.AddSingleton(new OpenParrot.Route.Services.Tools.Security.VirusScanTool(config, new OpenParrot.Route.Services.Tools.Workspace.WorkspacePathGuard(config), new OpenParrot.Route.Services.Tools.Security.Clamd.ClamdClient()));
            services.AddSingleton<OpenParrot.Route.Services.Tools.Security.IVirusScanTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Security.VirusScanTool>());
            services.AddSingleton<OpenParrot.Route.Services.Tools.VirusScanAdapter>(sp => new OpenParrot.Route.Services.Tools.VirusScanAdapter(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Security.IVirusScanTool>()));
            services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.VirusScanAdapter>());
        }
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Utility.ClockTool());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Utility.ClockTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Utility.MathAddTool());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Utility.MathAddTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Utility.TextConcatTool());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Utility.TextConcatTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Utility.ArrayCountTool());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Utility.ArrayCountTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.LlmSession.LlmSessionInfoTool(effectiveHttpClientFactory, new OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints(config)));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.LlmSession.LlmSessionInfoTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.LlmSession.SessionRestartTool(effectiveHttpClientFactory, new OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints(config)));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.LlmSession.SessionRestartTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Workspace.Tools.FileReadTool(workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileReadTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Workspace.Tools.FileWriteTool(workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileWriteTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Workspace.Tools.FileAttachTool(workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileAttachTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Workspace.Tools.FileRenameTool(workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileRenameTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Workspace.Tools.FileDeleteTool(workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FileDeleteTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Workspace.Tools.FolderViewTool(config, workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderViewTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Workspace.Tools.FolderCreateTool(workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderCreateTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Workspace.Tools.FolderDeleteTool(workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderDeleteTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Workspace.Tools.FolderRenameTool(workspaceGuard, artifactStore));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Workspace.Tools.FolderRenameTool>());
        services.AddSingleton(new OpenParrot.Shared.Tools.Search.FileSearchService(config));
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Search.FileGrepTool(config, workspaceGuard, artifactStore, sp.GetRequiredService<OpenParrot.Shared.Tools.Search.FileSearchService>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Search.FileGrepTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Search.FileGlobTool(config, workspaceGuard, artifactStore, sp.GetRequiredService<OpenParrot.Shared.Tools.Search.FileSearchService>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Search.FileGlobTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Vault.VaultPathResolver(settingsClient, effectiveHttpClientFactory, config));
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultInfoTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultInfoTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultSearchTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultSearchTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultReadNoteTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultReadNoteTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultReadFileTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultReadFileTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultCreateNoteTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultCreateNoteTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultWriteFileTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultWriteFileTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultAppendNoteTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultAppendNoteTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultDeleteNoteTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultDeleteNoteTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultListFolderTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultListFolderTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultCreateFolderTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultCreateFolderTool>());
        services.AddSingleton(sp => new OpenParrot.Route.Services.Tools.Vault.VaultDeleteFolderTool(sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultPathResolver>()));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Vault.VaultDeleteFolderTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Web.WebFetchTool(effectiveHttpClientFactory, config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Web.WebFetchTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Web.WebSearchTool(settingsClient, effectiveHttpClientFactory, registry, new StubToolArgumentValidator(), new StubToolPolicyService(), effectiveExternalToolRunner, config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Web.WebSearchTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Email.EmailAccountResolver(settingsClient));
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Email.EmailFetchTool(effectiveHttpClientFactory, config, new OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints(config), new OpenParrot.Route.Services.Tools.Email.EmailAccountResolver(settingsClient)));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Email.EmailFetchTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Email.EmailSendTool(effectiveHttpClientFactory, config, new OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints(config), new OpenParrot.Route.Services.Tools.Email.EmailAccountResolver(settingsClient), new OpenParrot.Route.Services.Tools.Workspace.WorkspacePathGuard(config)));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Email.EmailSendTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Email.EmailMarkTool(effectiveHttpClientFactory, config, new OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints(config), new OpenParrot.Route.Services.Tools.Email.EmailAccountResolver(settingsClient)));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Email.EmailMarkTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsAgentConfigReadTool(effectiveHttpClientFactory, config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsAgentConfigReadTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsAgentConfigWriteTool(effectiveHttpClientFactory, config, NullLogger<OpenParrot.Route.Services.Tools.Settings.SettingsAgentConfigWriteTool>.Instance));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsAgentConfigWriteTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsAgentMarkdownReadTool(effectiveHttpClientFactory, config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsAgentMarkdownReadTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsAgentMarkdownWriteTool(effectiveHttpClientFactory, config, NullLogger<OpenParrot.Route.Services.Tools.Settings.SettingsAgentMarkdownWriteTool>.Instance));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsAgentMarkdownWriteTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsMemoryReadTool(effectiveHttpClientFactory, config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsMemoryReadTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsMemoryWriteTool(effectiveHttpClientFactory, config, NullLogger<OpenParrot.Route.Services.Tools.Settings.SettingsMemoryWriteTool>.Instance));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsMemoryWriteTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsJobReadTool(effectiveHttpClientFactory, config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsJobReadTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsJobWriteTool(effectiveHttpClientFactory, config, NullLogger<OpenParrot.Route.Services.Tools.Settings.SettingsJobWriteTool>.Instance));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsJobWriteTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsSkillReadTool(effectiveHttpClientFactory, config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsSkillReadTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsSkillWriteTool(effectiveHttpClientFactory, config, NullLogger<OpenParrot.Route.Services.Tools.Settings.SettingsSkillWriteTool>.Instance));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsSkillWriteTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsToolDefinitionReadTool(effectiveHttpClientFactory, config));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsToolDefinitionReadTool>());
        services.AddSingleton(new OpenParrot.Route.Services.Tools.Settings.SettingsToolDefinitionWriteTool(effectiveHttpClientFactory, config, NullLogger<OpenParrot.Route.Services.Tools.Settings.SettingsToolDefinitionWriteTool>.Instance));
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Settings.SettingsToolDefinitionWriteTool>());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolRegistry>(sp => {
            var path = "/tmp/openparrot-btr-diag-" + Environment.ProcessId + ".txt";
            var reg = new OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolRegistry();
            var enumerated = 0;
            try
            {
                foreach (var tool in sp.GetServices<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>())
                {
                    reg.Register(tool);
                    enumerated++;
                }
            }
            catch (Exception ex)
            {
                try { System.IO.File.AppendAllText(path, $"BTR-factory: EXCEPTION during enumeration: {ex.GetType().Name}: {ex.Message}\n"); } catch { }
            }
            try { System.IO.File.AppendAllText(path, $"BTR-factory: enumerated={enumerated}; reg count={reg.Snapshot().Count}\n"); } catch { }
            return reg;
        });
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolDispatcher>();
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinToolDispatcher>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Dispatch.BuiltinToolDispatcher>());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegateTool>();
        services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanAppendTool>();
        services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationStatusTool>();
        services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanTool>();
        services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanStatusTool>();
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegateTool>());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanAppendTool>());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationStatusTool>());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanTool>());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool>(sp => sp.GetRequiredService<OpenParrot.Route.Services.Tools.Delegation.AgentDelegationPlanStatusTool>());
        services.AddSingleton<OpenParrot.Route.Services.Tools.Delegation.IDelegationPlanDocumentBuilder>(new NullDelegationPlanDocumentBuilder());
        services.AddSingleton(sp => new ToolExecutor(
            sp.GetRequiredService<IToolRegistry>(),
            new ToolArgumentValidator(),
            agentRuntimeConfigResolver,
            toolPolicyService,
            effectiveExternalToolRunner,
            new OpenParrot.Route.Services.Tools.Execution.ToolConcurrencyLimiter(config),
            new OpenParrot.Route.Services.Tools.Execution.ToolRateLimiter(config),
            sp.GetRequiredService<OpenParrot.Route.Services.Tools.Dispatch.IBuiltinToolDispatcher>(),
            new OpenParrot.Route.Services.Tools.Infrastructure.ServiceEndpoints(config),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ToolExecutor>.Instance,
            mcpToolRunner));
        services.AddLogging();
        var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<ToolExecutor>();
    }

    private sealed class StubToolRegistry(IReadOnlyList<ToolDefinition> tools, IReadOnlyList<ToolDefinition> registeredTools) : IToolRegistry
    {
        public IReadOnlyList<ToolDefinition> ListToolsForAgent(string agentId) => tools;

        public ToolDefinition? GetTool(string agentId, string toolName) =>
            tools.FirstOrDefault(x => string.Equals(x.Name, toolName, StringComparison.OrdinalIgnoreCase));

        public ToolDefinition? GetRegisteredTool(string agentId, string toolName) =>
            registeredTools.FirstOrDefault(x => string.Equals(x.Name, toolName, StringComparison.OrdinalIgnoreCase));

        public IReadOnlyList<string> GetRegisteredToolNames() =>
            registeredTools.Select(tool => tool.Name).ToArray();

        public IReadOnlyList<string> GetUnknownAllowedTools(string agentId) => [];

        public ToolAllowlistDiagnostics GetAllowlistDiagnostics(string agentId) => new([], []);
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name = "") => client;
    }

    private sealed class StubExternalToolRunner(
        Func<ToolExecutionRequest, ToolDefinition, CancellationToken, Task<ToolExecutionResult>> run)
        : OpenParrot.Route.Services.Tools.External.IExternalToolRunner
    {
        public Task<ToolExecutionResult> RunAsync(
            ToolExecutionRequest request,
            ToolDefinition tool,
            CancellationToken cancellationToken) =>
            run(request, tool, cancellationToken);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responseFactory(request));
        }
    }

    private sealed class StubToolArgumentValidator : OpenParrot.Route.Services.IToolArgumentValidator
    {
        public OpenParrot.Route.Services.ToolArgumentValidationResult Validate(OpenParrot.Shared.Llm.ToolDefinition toolDefinition, string argumentsJson)
            => new(true, null);
    }

    private sealed class WaitingBuiltinTool(TaskCompletionSource entered, TaskCompletionSource release)
        : OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool
    {
        public string Name => "test_wait";
        public async Task<string> ExecuteAsync(OpenParrot.Route.Services.Tools.Dispatch.ToolContext context, CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return "{}";
        }
    }

    private sealed class ThrowingBuiltinTool(string name, string error) : OpenParrot.Route.Services.Tools.Dispatch.IBuiltinTool
    {
        public string Name => name;

        public Task<string> ExecuteAsync(OpenParrot.Route.Services.Tools.Dispatch.ToolContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(error);
    }

    private sealed class StubToolPolicyService : OpenParrot.Route.Services.IToolPolicyService
    {
        public OpenParrot.Route.Services.BlockedTool? EvaluateTool(string agentId, OpenParrot.Shared.Contracts.ChannelKind channel, OpenParrot.Route.Services.AgentRuntimeConfig agentConfig, OpenParrot.Shared.Llm.ToolDefinition tool)
            => null;

        public OpenParrot.Route.Services.ToolPolicyEvaluation EvaluateTools(string agentId, OpenParrot.Shared.Contracts.ChannelKind channel, OpenParrot.Route.Services.AgentRuntimeConfig agentConfig, System.Collections.Generic.IReadOnlyList<OpenParrot.Shared.Llm.ToolDefinition> tools)
            => new([], []);
    }

    private sealed class NullDelegationPlanDocumentBuilder : OpenParrot.Route.Services.Tools.Delegation.IDelegationPlanDocumentBuilder
    {
        public System.Threading.Tasks.Task<OpenParrot.Shared.Contracts.DelegationPlanDocument?> BuildAsync(string planId, System.Threading.CancellationToken cancellationToken)
            => System.Threading.Tasks.Task.FromResult<OpenParrot.Shared.Contracts.DelegationPlanDocument?>(null);
    }

    private static IHttpClientFactory CreateVaultProfileHttpClientFactory(
        string vaultRoot,
        string accessMode,
        bool enabled = true,
        IReadOnlyList<string>? deniedFolders = null)
    {
        var profile = new UserVaultProfile(
            UserId: "user-alpha",
            WorkspaceId: "11111111-1111-4111-8111-111111111111",
            DisplayName: "Test Vault",
            IsRuntimePersonalVault: true,
            Enabled: enabled,
            AccessMode: accessMode,
            InstructionsMarkdown: "Use project folders carefully.",
            DefaultInboxFolder: "Inbox",
            TemplatesFolder: "Templates",
            AllowedWriteFolders: ["Inbox"],
            DeniedFolders: deniedFolders ?? ["Private"],
            LinkStyle: "wikilink",
            ConflictPolicy: "append",
            UpdatedAt: DateTimeOffset.UtcNow);
        var json = JsonSerializer.Serialize(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/users/user-alpha/vault")
            {
                var content = new StringContent(json, System.Text.Encoding.UTF8);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = content
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })));
    }

    private static IHttpClientFactory CreateWorkspaceVaultFailureHttpClientFactory(
        HttpStatusCode statusCode,
        string responseBody)
    {
        var profile = new UserVaultProfile(
            UserId: "user-alpha",
            WorkspaceId: "11111111-1111-4111-8111-111111111111",
            DisplayName: "Test Vault",
            IsRuntimePersonalVault: true,
            Enabled: true,
            AccessMode: "readWrite",
            InstructionsMarkdown: string.Empty,
            DefaultInboxFolder: null,
            TemplatesFolder: null,
            AllowedWriteFolders: [],
            DeniedFolders: [],
            LinkStyle: "wikilink",
            ConflictPolicy: "append",
            UpdatedAt: DateTimeOffset.UtcNow);
        var profileJson = JsonSerializer.Serialize(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        return new StubHttpClientFactory(new HttpClient(new RecordingHandler(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/settings/users/user-alpha/vault")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(profileJson, System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (request.RequestUri?.AbsolutePath.Contains("/vault-tools/", StringComparison.Ordinal) == true)
            {
                return new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(responseBody)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })));
    }

    private static string CreateCanvasJson(string text, string? link = null)
        => JsonSerializer.Serialize(new
        {
            type = "excalidraw",
            version = 2,
            source = "https://openparrot.ai",
            elements = new object[]
            {
                new
                {
                    id = "text-1",
                    type = "text",
                    isDeleted = false,
                    text,
                    rawText = text,
                    link
                }
            },
            appState = new { name = "Canvas" },
            files = new Dictionary<string, object>()
        });

    [Fact]
    public async Task ExecuteAsync_RejectsWrites_ToOwnJobsFile()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-jobs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "agents", "jarvis"));

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_write")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-own-jobs-write",
                ToolName: "file_write",
                ArgumentsJson: "{\"path\":\"agents/jarvis/JOBS.md\",\"content\":\"updated\"}"), CancellationToken.None);

                Assert.False(result.Success);
                Assert.Equal("Writing to protected workspace paths is not allowed.", result.Error);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
        public async Task ExecuteAsync_RejectsWrites_ToLegacyDatedMemoryFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-memory-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "agents", "jarvis", "memories"));

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_attach")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-own-memory-write",
                ToolName: "file_attach",
                ArgumentsJson: "{\"path\":\"agents/jarvis/memories/2026-04-05_memory.md\",\"content\":\"note\"}"), CancellationToken.None);

                Assert.False(result.Success);
                Assert.Equal("Writing to protected workspace paths is not allowed.", result.Error);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsWrites_ToOtherAgentFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-foreign-agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "agents", "hacka"));

        try
        {
            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_write")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-1",
                ToolCallId: "call-foreign-agent-write",
                ToolName: "file_write",
                ArgumentsJson: "{\"path\":\"agents/hacka/JOBS.md\",\"content\":\"oops\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("Writing to protected workspace paths is not allowed.", result.Error);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ExtractsZipArchive_Successfully()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-extract-zip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var sourceDir = Path.Combine(root, "src");
            Directory.CreateDirectory(Path.Combine(sourceDir, "sub"));
            await File.WriteAllTextAsync(Path.Combine(sourceDir, "a.txt"), "hello");
            await File.WriteAllTextAsync(Path.Combine(sourceDir, "sub", "b.txt"), "world");

            var archivePath = Path.Combine(root, "bundle.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(sourceDir, archivePath);

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_extract")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-extract-zip",
                ToolCallId: "call-extract-zip",
                ToolName: "file_extract",
                ArgumentsJson: "{\"path\":\"bundle.zip\",\"destination\":\"out\"}"), CancellationToken.None);

            Assert.True(result.Success, result.Error);
            Assert.Contains("\"format\":\"zip\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(root, "out", "a.txt")));
            Assert.Equal("world", await File.ReadAllTextAsync(Path.Combine(root, "out", "sub", "b.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ExtractsTarGzArchive_Successfully()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-extract-targz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var sourceDir = Path.Combine(root, "src");
            Directory.CreateDirectory(sourceDir);
            await File.WriteAllTextAsync(Path.Combine(sourceDir, "note.txt"), "compressed");

            var tarPath = Path.Combine(root, "bundle.tar");
            System.Formats.Tar.TarFile.CreateFromDirectory(sourceDir, tarPath, includeBaseDirectory: false);
            var archivePath = Path.Combine(root, "bundle.tar.gz");
            using (var tarStream = File.OpenRead(tarPath))
            using (var gzStream = File.Create(archivePath))
            using (var compressor = new System.IO.Compression.GZipStream(gzStream, System.IO.Compression.CompressionLevel.Optimal))
            {
                await tarStream.CopyToAsync(compressor);
            }
            File.Delete(tarPath);

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_extract")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-extract-targz",
                ToolCallId: "call-extract-targz",
                ToolName: "file_extract",
                ArgumentsJson: "{\"path\":\"bundle.tar.gz\",\"destination\":\"out\"}"), CancellationToken.None);

            Assert.True(result.Success, result.Error);
            Assert.Contains("\"format\":\"tar.gz\"", result.ResultJson, StringComparison.Ordinal);
            Assert.Equal("compressed", await File.ReadAllTextAsync(Path.Combine(root, "out", "note.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsZipSlipEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-extract-slip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var archivePath = Path.Combine(root, "malicious.zip");
            using (var zipStream = File.Create(archivePath))
            using (var zip = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("../escape.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("payload");
            }

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_extract")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-extract-slip",
                ToolCallId: "call-extract-slip",
                ToolName: "file_extract",
                ArgumentsJson: "{\"path\":\"malicious.zip\",\"destination\":\"out\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("unsafe_archive_entry", result.Failure?.Code);
            Assert.Contains("unsafe entry", result.SafeError, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "escape.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_SkipsExistingFiles_WhenOverwriteFalse()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-extract-skip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var sourceDir = Path.Combine(root, "src");
            Directory.CreateDirectory(sourceDir);
            await File.WriteAllTextAsync(Path.Combine(sourceDir, "a.txt"), "new");

            var archivePath = Path.Combine(root, "bundle.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(sourceDir, archivePath);

            var destDir = Path.Combine(root, "out");
            Directory.CreateDirectory(destDir);
            await File.WriteAllTextAsync(Path.Combine(destDir, "a.txt"), "existing");

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_extract")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-extract-skip",
                ToolCallId: "call-extract-skip",
                ToolName: "file_extract",
                ArgumentsJson: "{\"path\":\"bundle.zip\",\"destination\":\"out\"}"), CancellationToken.None);

            Assert.True(result.Success, result.Error);
            Assert.Contains("\"skipped\":1", result.ResultJson, StringComparison.Ordinal);
            Assert.Equal("existing", await File.ReadAllTextAsync(Path.Combine(destDir, "a.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsUnsupportedExtension()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-extract-bad-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var archivePath = Path.Combine(root, "bundle.xyz");
            await File.WriteAllTextAsync(archivePath, "not an archive");

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_extract")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-extract-bad",
                ToolCallId: "call-extract-bad",
                ToolName: "file_extract",
                ArgumentsJson: "{\"path\":\"bundle.xyz\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal("archive_format_unsupported", result.Failure?.Code);
            Assert.Contains("unsupported", result.SafeError, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_CompressesFolder_AsZipByDefault()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-compress-zip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var sourceDir = Path.Combine(root, "src");
            Directory.CreateDirectory(Path.Combine(sourceDir, "sub"));
            await File.WriteAllTextAsync(Path.Combine(sourceDir, "a.txt"), "hello");
            await File.WriteAllTextAsync(Path.Combine(sourceDir, "sub", "b.txt"), "world");

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_compress")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-compress-zip",
                ToolCallId: "call-compress-zip",
                ToolName: "file_compress",
                ArgumentsJson: "{\"sources\":[\"src\"],\"destination\":\"bundle.zip\"}"), CancellationToken.None);

            Assert.True(result.Success, result.Error);
            Assert.Contains("\"format\":\"zip\"", result.ResultJson, StringComparison.Ordinal);

            var archivePath = Path.Combine(root, "bundle.zip");
            Assert.True(File.Exists(archivePath));

            using var archive = System.IO.Compression.ZipFile.OpenRead(archivePath);
            var keys = archive.Entries.Select(entry => entry.FullName.Replace('\\', '/')).ToHashSet();
            Assert.Contains("src/a.txt", keys);
            Assert.Contains("src/sub/b.txt", keys);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_CompressesFile_AsTarGz()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-compress-targz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "note.txt"), "tarred");

            var executor = CreateExecutor(
                [
                    BuiltInToolCatalog.All.First(tool => tool.Name == "file_compress"),
                    BuiltInToolCatalog.All.First(tool => tool.Name == "file_extract")
                ],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var compressResult = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-compress-targz",
                ToolCallId: "call-compress-targz",
                ToolName: "file_compress",
                ArgumentsJson: "{\"sources\":[\"note.txt\"],\"destination\":\"bundle.tar.gz\"}"), CancellationToken.None);

            Assert.True(compressResult.Success, compressResult.Error);
            Assert.Contains("\"format\":\"tar.gz\"", compressResult.ResultJson, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(root, "bundle.tar.gz")));

            var extractResult = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-compress-targz-roundtrip",
                ToolCallId: "call-compress-targz-roundtrip",
                ToolName: "file_extract",
                ArgumentsJson: "{\"path\":\"bundle.tar.gz\",\"destination\":\"out\"}"), CancellationToken.None);

            Assert.True(extractResult.Success, extractResult.Error);
            Assert.Equal("tarred", await File.ReadAllTextAsync(Path.Combine(root, "out", "note.txt")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_CompressesSingleFile_AsGzip()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-compress-gz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "note.txt"), "compress me");

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_compress")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-compress-gz",
                ToolCallId: "call-compress-gz",
                ToolName: "file_compress",
                ArgumentsJson: "{\"sources\":[\"note.txt\"],\"destination\":\"note.txt.gz\"}"), CancellationToken.None);

            Assert.True(result.Success, result.Error);
            Assert.Contains("\"format\":\"gz\"", result.ResultJson, StringComparison.Ordinal);

            var gzPath = Path.Combine(root, "note.txt.gz");
            Assert.True(File.Exists(gzPath));
            using var gz = new System.IO.Compression.GZipStream(File.OpenRead(gzPath), System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(gz);
            Assert.Equal("compress me", await reader.ReadToEndAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsMultipleSources_ForGzip()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-compress-gz-multi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "a.txt"), "a");
            await File.WriteAllTextAsync(Path.Combine(root, "b.txt"), "b");

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_compress")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-compress-gz-multi",
                ToolCallId: "call-compress-gz-multi",
                ToolName: "file_compress",
                ArgumentsJson: "{\"sources\":[\"a.txt\",\"b.txt\"],\"destination\":\"out.gz\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("single source file", result.Error, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "out.gz")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsRarCompression()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-compress-rar-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "note.txt"), "ignored");

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_compress")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-compress-rar",
                ToolCallId: "call-compress-rar",
                ToolName: "file_compress",
                ArgumentsJson: "{\"sources\":[\"note.txt\"],\"destination\":\"out.rar\",\"format\":\"rar\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("format", result.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RejectsOverwrite_WhenDestinationExists()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-tools-compress-overwrite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "note.txt"), "payload");
            var archivePath = Path.Combine(root, "bundle.zip");
            await File.WriteAllTextAsync(archivePath, "existing");

            var executor = CreateExecutor(
                [BuiltInToolCatalog.All.First(tool => tool.Name == "file_compress")],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                });

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-compress-overwrite",
                ToolCallId: "call-compress-overwrite",
                ToolName: "file_compress",
                ArgumentsJson: "{\"sources\":[\"note.txt\"],\"destination\":\"bundle.zip\"}"), CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("already exists", result.Error, StringComparison.Ordinal);
            Assert.Equal("existing", await File.ReadAllTextAsync(archivePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void VirusScan_IsNotRegisteredInProductionCatalog()
    {
        var tool = BuiltInToolCatalog.All.FirstOrDefault(t => t.Name == "virus_scan");
        Assert.Null(tool);
    }

    [Fact]
    public async Task VirusScan_DirectLegacyInvocation_IsRejectedWhenNotRegistered()
    {
        var executor = CreateExecutor(
            Array.Empty<ToolDefinition>());

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-vs-retired",
            ToolCallId: "call-vs-retired",
            ToolName: "virus_scan",
            ArgumentsJson: "{\"path\":\"sample.txt\"}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("not registered or not allowed", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VirusScan_Throws_WhenPathMissing()
    {
        var executor = CreateExecutor(
            [VirusScanTestDefinition],
            new Dictionary<string, string?>
            {
                ["OpenParrot:Tools:WorkspaceRoot"] = Path.GetTempPath()
            },
            registerVirusScan: true);

        var result = await executor.ExecuteAsync(new ToolExecutionRequest(
            AgentId: "jarvis",
            Channel: ChannelKind.App,
            RunId: "run-vs-missing",
            ToolCallId: "call-vs-missing",
            ToolName: "virus_scan",
            ArgumentsJson: "{}"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("path", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VirusScan_RejectsPathsOutsideWorkspaceRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-vs-escape-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var executor = CreateExecutor(
                [VirusScanTestDefinition],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                },
                registerVirusScan: true);

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vs-escape",
                ToolCallId: "call-vs-escape",
                ToolName: "virus_scan",
                ArgumentsJson: "{\"path\":\"../../etc/passwd\"}"), CancellationToken.None);

            Assert.False(result.Success);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task VirusScan_ReturnsUnavailable_WhenClamdNotReachable()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-vs-unavail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var filePath = Path.Combine(root, "hello.txt");
            await File.WriteAllTextAsync(filePath, "hello world");

            // Port 1 is almost never reachable; connection refusal keeps ping under its short timeout.
            var executor = CreateExecutor(
                [VirusScanTestDefinition],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:VirusScan:ClamdHost"] = "127.0.0.1",
                    ["OpenParrot:VirusScan:ClamdPort"] = "1",
                    ["OpenParrot:VirusScan:Enabled"] = "true"
                },
                registerVirusScan: true);

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vs-unavail",
                ToolCallId: "call-vs-unavail",
                ToolName: "virus_scan",
                ArgumentsJson: "{\"path\":\"hello.txt\"}"), CancellationToken.None);

            Assert.True(result.Success);
            using var doc = JsonDocument.Parse(result.ResultJson);
            Assert.Equal("unavailable", doc.RootElement.GetProperty("status").GetString());
            Assert.Contains("unreachable", doc.RootElement.GetProperty("reason").GetString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task VirusScan_ReturnsUnavailable_WhenNotExplicitlyEnabled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-vs-disabled-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var filePath = Path.Combine(root, "hello.txt");
            await File.WriteAllTextAsync(filePath, "hello world");

            var executor = CreateExecutor(
                [VirusScanTestDefinition],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root
                },
                registerVirusScan: true);

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vs-disabled",
                ToolCallId: "call-vs-disabled",
                ToolName: "virus_scan",
                ArgumentsJson: "{\"path\":\"hello.txt\"}"), CancellationToken.None);

            Assert.True(result.Success);
            using var doc = JsonDocument.Parse(result.ResultJson);
            Assert.Equal("unavailable", doc.RootElement.GetProperty("status").GetString());
            Assert.Contains("disabled", doc.RootElement.GetProperty("reason").GetString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task VirusScan_IntegrationEicar()
    {
        if (Environment.GetEnvironmentVariable("VIRUS_SCAN_INTEGRATION") != "1")
        {
            return; // skipped without a real clamd daemon
        }

        var host = Environment.GetEnvironmentVariable("VIRUS_SCAN_HOST") ?? "127.0.0.1";
        var port = Environment.GetEnvironmentVariable("VIRUS_SCAN_PORT") ?? "3310";

        var root = Path.Combine(Path.GetTempPath(), $"openparrot-vs-eicar-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            const string eicar = "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";
            var cleanPath = Path.Combine(root, "clean.txt");
            var eicarPath = Path.Combine(root, "eicar.com");
            await File.WriteAllTextAsync(cleanPath, "hello world");
            await File.WriteAllTextAsync(eicarPath, eicar);

            var executor = CreateExecutor(
                [VirusScanTestDefinition],
                new Dictionary<string, string?>
                {
                    ["OpenParrot:Tools:WorkspaceRoot"] = root,
                    ["OpenParrot:VirusScan:ClamdHost"] = host,
                    ["OpenParrot:VirusScan:ClamdPort"] = port,
                    ["OpenParrot:VirusScan:Enabled"] = "true"
                },
                registerVirusScan: true);

            var result = await executor.ExecuteAsync(new ToolExecutionRequest(
                AgentId: "jarvis",
                Channel: ChannelKind.App,
                RunId: "run-vs-eicar",
                ToolCallId: "call-vs-eicar",
                ToolName: "virus_scan",
                ArgumentsJson: "{\"path\":\".\"}"), CancellationToken.None);

            Assert.True(result.Success);
            using var doc = JsonDocument.Parse(result.ResultJson);
            Assert.Equal("infected", doc.RootElement.GetProperty("status").GetString());
            Assert.True(doc.RootElement.GetProperty("infected").GetInt64() >= 1);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
