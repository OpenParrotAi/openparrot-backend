extern alias WorkspaceApp;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Endpoints;
using OpenParrot.Shared.Security;
using OpenParrot.Shared.Swagger;
using WorkspaceEntryPoint = WorkspaceApp::OpenParrot.Workspace.WorkspaceEntryPoint;
using Xunit;

namespace OpenParrot.Tests;

public sealed class WorkspaceProvisioningEndpointTests
{
    [Fact]
    public async Task OriginalFileDownload_RequiresExactDelegationAndKeepsBytes()
    {
        var root = CreateRoot();
        try
        {
            const string user = "download-user";
            const string workspace = "abababab-abab-4bab-8bab-abababababab";
            using var handler = new WorkspaceAuthorizationHandler(user, "agent", workspace, true, true);
            await using var factory = new WorkspaceFactory(root, authorizationHandler: handler);
            var config = factory.Services.GetRequiredService<IConfiguration>();
            using var client = factory.CreateClient();
            var endpoint = $"/api/workspace/users/{user}/workspaces/{workspace}/download?path=drawing.excalidraw";
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(endpoint)).StatusCode);
            client.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(config));
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync($"/api/internal/users/{user}/workspaces/{workspace}", null)).StatusCode);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(user))).ToLowerInvariant();
            var folder = Path.Combine(root, "users", $"user-{digest}", workspace);
            byte[] original = [0xff, 0xfe, 0, 0x80, 13, 10];
            await File.WriteAllBytesAsync(Path.Combine(folder, "drawing.excalidraw"), original);
            string Token(string resource) => TestJwt.IssueDelegatedToken(config, user, UserRole.User,
                OpenParrotServicePrincipals.Connect, OpenParrotServicePrincipals.Workspace,
                [OpenParrotCapabilities.WorkspaceStorageRead], [$"user:{user}", $"workspace:{resource}"], "download-test");
            client.DefaultRequestHeaders.Authorization = Bearer(Token("11111111-1111-4111-8111-111111111111"));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(endpoint)).StatusCode);
            client.DefaultRequestHeaders.Authorization = Bearer(Token(workspace));
            using var response = await client.GetAsync(endpoint);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(original, await response.Content.ReadAsByteArrayAsync());
            Assert.Equal("application/octet-stream", response.Content.Headers.ContentType!.MediaType);
            Assert.Contains("drawing.excalidraw", response.Content.Headers.ContentDisposition!.ToString());
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(endpoint.Replace("drawing.excalidraw", ".obsidian%2Fconfig.json"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(endpoint.Replace("drawing.excalidraw", "..%2Foutside"))).StatusCode);
            using (var large = File.Create(Path.Combine(folder, "large.bin"))) large.SetLength(10 * 1024 * 1024 + 1);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.GetAsync(endpoint.Replace("drawing.excalidraw", "large.bin"))).StatusCode);
            Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(folder, "drawing.excalidraw")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Pictures_RequireExactOwnerAndRoundTripTagsAndBytes()
    {
        var root = CreateRoot();
        try
        {
            const string user = "picture-owner";
            const string workspace = "abababab-abab-4bab-8bab-abababababab";
            using var handler = new WorkspaceAuthorizationHandler(user, "agent", workspace, true, true);
            await using var factory = new WorkspaceFactory(root, authorizationHandler: handler);
            var config = factory.Services.GetRequiredService<IConfiguration>();
            using var client = factory.CreateClient();
            var path = $"/api/workspace/users/{user}/workspaces/{workspace}/pictures";
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
            client.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(config));
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync($"/api/internal/users/{user}/workspaces/{workspace}", null)).StatusCode);
            string Token(string resource) => TestJwt.IssueDelegatedToken(config, user, UserRole.User,
                OpenParrotServicePrincipals.Connect, OpenParrotServicePrincipals.Workspace,
                [OpenParrotCapabilities.WorkspaceStorageRead, OpenParrotCapabilities.WorkspaceStorageWrite],
                [$"user:{user}", $"workspace:{resource}"], "test-binding");
            client.DefaultRequestHeaders.Authorization = Bearer(Token("11111111-1111-4111-8111-111111111111"));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
            client.DefaultRequestHeaders.Authorization = Bearer(Token(workspace));
            using var upload = await client.PostAsJsonAsync(path, new WorkspacePictureUpload("Test.png", Convert.ToBase64String(WorkspacePictureProcessorTests.Fixture("small.png")), ["#Projekt", "Anlage"]));
            Assert.True(upload.StatusCode == HttpStatusCode.OK, await upload.Content.ReadAsStringAsync());
            var picture = (await upload.Content.ReadFromJsonAsync<WorkspacePicture>())!;
            var page = await client.GetFromJsonAsync<WorkspacePicturePage>(path + "?tag=projekt&tag=anlage&offset=0&limit=1");
            Assert.Equal(picture.FileName, Assert.Single(page!.Items).FileName);
            using var content = await client.GetAsync(path + "/" + picture.FileName);
            Assert.Equal("image/png", content.Content.Headers.ContentType!.MediaType);
            Assert.True(content.Headers.CacheControl!.NoStore);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path + "/" + picture.FileName + "/tags", new WorkspacePictureTags([], "stale"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path + "/" + picture.FileName + "/tags", new WorkspacePictureTags(["neu"], picture.Version))).StatusCode);
            Assert.Equal(new[] { "neu" }, await client.GetFromJsonAsync<string[]>(path + "/tags"));
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path + "/" + picture.FileName)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path + "/" + picture.FileName)).StatusCode);
            Assert.Empty((await client.GetFromJsonAsync<WorkspacePicturePage>(path))!.Items);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ExactWorkspaceLifecycle_IsIdempotentAndMetadataIndependent()
    {
        var root = CreateRoot();
        try
        {
            await using var factory = new WorkspaceFactory(root);
            var configuration = factory.Services.GetRequiredService<IConfiguration>();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(configuration));
            const string userId = "User-Provisioning";
            const string workspaceId = "22222222-2222-4222-8222-222222222222";
            var path = $"/api/internal/users/{userId}/workspaces/{workspaceId}";

            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync(path, content: null)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync(path, content: null)).StatusCode);

            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(userId.ToLowerInvariant()))).ToLowerInvariant();
            var userRoot = Path.Combine(root, "users", $"user-{digest}");
            var workspaceRoot = Path.Combine(userRoot, workspaceId);
            var stagingRoot = Path.Combine(userRoot, $".staging-{workspaceId}");
            Assert.True(Directory.Exists(workspaceRoot));
            Directory.CreateDirectory(stagingRoot);

            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path)).StatusCode);
            Assert.False(Directory.Exists(workspaceRoot));
            Assert.False(Directory.Exists(stagingRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task ExactWorkspaceLifecycle_RequiresIdentityServiceAndWriteScope(string method)
    {
        var root = CreateRoot();
        try
        {
            await using var factory = new WorkspaceFactory(root);
            var configuration = factory.Services.GetRequiredService<IConfiguration>();
            const string path = "/api/internal/users/user-authorization/workspaces/44444444-4444-4444-8444-444444444444";
            var callers = new (string Name, string? Token, HttpStatusCode ExpectedStatus)[]
            {
                ("anonymous", null, HttpStatusCode.Unauthorized),
                ("direct user", TestJwt.IssueAccessToken(
                    configuration,
                    "user-authorization",
                    "user@example.test",
                    "User",
                    UserRole.User), HttpStatusCode.Unauthorized),
                ("Route with scope", TestJwt.IssueInternalServiceToken(
                    configuration,
                    OpenParrotServicePrincipals.Route,
                    OpenParrotCapabilities.WorkspaceStorageWrite), HttpStatusCode.Forbidden),
                ("Connect with scope", TestJwt.IssueInternalServiceToken(
                    configuration,
                    OpenParrotServicePrincipals.Connect,
                    OpenParrotCapabilities.WorkspaceStorageWrite), HttpStatusCode.Forbidden),
                ("Identity without scope", TestJwt.IssueInternalServiceToken(
                    configuration,
                    OpenParrotServicePrincipals.Identity,
                    OpenParrotSecurity.ScopeSettingsWrite), HttpStatusCode.Forbidden),
                ("Identity with scope", IssueIdentityToken(configuration), HttpStatusCode.NoContent)
            };

            foreach (var caller in callers)
            {
                using var client = factory.CreateClient();
                if (caller.Token is not null)
                {
                    client.DefaultRequestHeaders.Authorization = Bearer(caller.Token);
                }

                using var request = new HttpRequestMessage(new HttpMethod(method), path);
                using var response = await client.SendAsync(request);
                Assert.True(
                    response.StatusCode == caller.ExpectedStatus,
                    $"{caller.Name} calling {method} returned {(int)response.StatusCode}; expected {(int)caller.ExpectedStatus}.");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StagingLifecycle_EnforcesConnectActorAndDelegatedResources()
    {
        var root = CreateRoot();
        try
        {
            await using var factory = new WorkspaceFactory(root);
            var configuration = factory.Services.GetRequiredService<IConfiguration>();
            const string userId = "staging-owner";
            const string workspaceId = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
            var path = $"/api/workspace/users/{userId}/workspaces/{workspaceId}/staging";

            using (var delegated = factory.CreateClient())
            {
                delegated.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueDelegatedToken(
                    configuration,
                    userId,
                    UserRole.User,
                    OpenParrotServicePrincipals.Connect,
                    OpenParrotServicePrincipals.Workspace,
                    [OpenParrotCapabilities.WorkspaceStorageWrite],
                    [$"user:{userId}", $"workspace:{workspaceId}"],
                    "test-certificate-binding"));
                Assert.Equal(HttpStatusCode.NoContent, (await delegated.PutAsync(path, content: null)).StatusCode);
                Assert.Equal(HttpStatusCode.NoContent, (await delegated.DeleteAsync(path)).StatusCode);
            }

            using (var wrongResource = factory.CreateClient())
            {
                wrongResource.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueDelegatedToken(
                    configuration,
                    userId,
                    UserRole.User,
                    OpenParrotServicePrincipals.Connect,
                    OpenParrotServicePrincipals.Workspace,
                    [OpenParrotCapabilities.WorkspaceStorageWrite],
                    [$"user:{userId}", "workspace:eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee"],
                    "test-certificate-binding"));
                Assert.Equal(HttpStatusCode.Forbidden, (await wrongResource.PutAsync(path, content: null)).StatusCode);
            }

            using (var namedConnect = factory.CreateClient())
            {
                namedConnect.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueInternalServiceToken(
                    configuration,
                    OpenParrotServicePrincipals.Connect,
                    OpenParrotCapabilities.WorkspaceStorageWrite));
                Assert.Equal(HttpStatusCode.Forbidden, (await namedConnect.PutAsync(path, content: null)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await namedConnect.DeleteAsync(path)).StatusCode);
            }

            using (var legacyDevelopment = factory.CreateClient())
            {
                legacyDevelopment.DefaultRequestHeaders.Add(
                    OpenParrotSecurity.ApiKeyHeader,
                    "unit-test-internal-api-key-6c8a1e4f9b2d7530");
                Assert.Equal(HttpStatusCode.NoContent, (await legacyDevelopment.PutAsync(path, content: null)).StatusCode);
                Assert.Equal(HttpStatusCode.NoContent, (await legacyDevelopment.DeleteAsync(path)).StatusCode);
            }

            using (var identity = factory.CreateClient())
            {
                identity.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(configuration));
                Assert.Equal(HttpStatusCode.Forbidden, (await identity.PutAsync(path, content: null)).StatusCode);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StagingLifecycle_LegacyKeyIsRejectedOutsideDevelopment()
    {
        var root = CreateRoot();
        try
        {
            await using var factory = new WorkspaceFactory(root, Environments.Staging);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(
                OpenParrotSecurity.ApiKeyHeader,
                "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            using var response = await client.PutAsync(
                "/api/workspace/users/staging-owner/workspaces/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/staging",
                content: null);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Development", HttpStatusCode.OK)]
    [InlineData("Staging", HttpStatusCode.Forbidden)]
    public async Task VaultTools_LegacyRouteBridgeRequiresDevelopmentWithoutMesh(
        string environmentName,
        HttpStatusCode expectedStatus)
    {
        var root = CreateRoot();
        try
        {
            const string userId = "vault-owner";
            const string agentId = "vault-agent";
            const string runId = "vault-run";
            const string workspaceId = "abababab-abab-4bab-8bab-abababababab";
            var authorizationHandler = new WorkspaceAuthorizationHandler(
                userId,
                agentId,
                workspaceId,
                runAuthorized: true,
                agentAssigned: true);
            await using var factory = new WorkspaceFactory(root, environmentName, authorizationHandler);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(
                OpenParrotSecurity.ApiKeyHeader,
                "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            using var response = await client.PostAsJsonAsync(
                $"/api/workspace/users/{userId}/workspaces/{workspaceId}/vault-tools/vault_info?runId={runId}&agentId={agentId}",
                new WorkspaceVaultToolRequest("{}"));

            Assert.Equal(expectedStatus, response.StatusCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task VaultTools_LegacyRouteBridgeStillRequiresRunAuthorityAndAgentAssignment(
        bool runAuthorized,
        bool agentAssigned)
    {
        var root = CreateRoot();
        try
        {
            const string userId = "vault-owner";
            const string agentId = "vault-agent";
            const string workspaceId = "cdcdcdcd-cdcd-4dcd-8dcd-cdcdcdcdcdcd";
            var authorizationHandler = new WorkspaceAuthorizationHandler(
                userId,
                agentId,
                workspaceId,
                runAuthorized,
                agentAssigned);
            await using var factory = new WorkspaceFactory(root, authorizationHandler: authorizationHandler);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(
                OpenParrotSecurity.ApiKeyHeader,
                "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            using var response = await client.PostAsJsonAsync(
                $"/api/workspace/users/{userId}/workspaces/{workspaceId}/vault-tools/vault_info?runId=vault-run&agentId={agentId}",
                new WorkspaceVaultToolRequest("{}"));

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Development", HttpStatusCode.OK)]
    [InlineData("Staging", HttpStatusCode.Forbidden)]
    public async Task WorkspaceEntries_LegacyConnectBridgeRequiresDevelopmentWithoutMesh(
        string environmentName,
        HttpStatusCode expectedStatus)
    {
        var root = CreateRoot();
        try
        {
            const string userId = "vault-owner";
            const string agentId = "vault-agent";
            const string workspaceId = "edededed-eded-4ded-8ded-edededededed";
            var authorizationHandler = new WorkspaceAuthorizationHandler(
                userId,
                agentId,
                workspaceId,
                runAuthorized: false,
                agentAssigned: false);
            await using var factory = new WorkspaceFactory(root, environmentName, authorizationHandler);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(
                OpenParrotSecurity.ApiKeyHeader,
                "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            if (environmentName == Environments.Development)
            {
                using var provision = await client.PutAsync(
                    $"/api/workspace/users/{userId}/workspaces/{workspaceId}/staging",
                    content: null);
                Assert.Equal(HttpStatusCode.NoContent, provision.StatusCode);
            }

            using var response = await client.GetAsync(
                $"/api/workspace/users/{userId}/workspaces/{workspaceId}/entries");

            Assert.Equal(expectedStatus, response.StatusCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Development", false, true, true)]
    [InlineData("Staging", false, true, false)]
    [InlineData("Development", true, true, false)]
    [InlineData("Development", false, false, false)]
    public void LegacyStagingBridge_RequiresDevelopmentMeshDisabledAndExplicitOptIn(
        string environmentName,
        bool meshEnabled,
        bool legacyEnabled,
        bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Security:InternalMesh:Enabled"] = meshEnabled.ToString(),
            ["OpenParrot:Security:AllowLegacyInternalApiKey"] = legacyEnabled.ToString()
        }).Build();
        var environment = new TestHostEnvironment { EnvironmentName = environmentName };

        Assert.Equal(
            expected,
            OpenParrotSecurity.AllowLegacyInternalApiKeyForDevelopmentWithoutMesh(
                configuration,
                environment));
    }

    [Theory]
    [InlineData("Development", HttpStatusCode.OK)]
    [InlineData("Staging", HttpStatusCode.Forbidden)]
    public async Task ProjectFiles_LegacyBridgeIsLimitedToDevelopment(string environmentName, HttpStatusCode expected)
    {
        var root = CreateRoot();
        try
        {
            const string user = "project-owner";
            const string workspace = "edededed-eded-4ded-8ded-edededededed";
            using var handler = new WorkspaceAuthorizationHandler(user, "agent", workspace, false, false);
            await using var factory = new WorkspaceFactory(root, environmentName, handler);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(factory.Services.GetRequiredService<IConfiguration>()));
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync($"/api/internal/users/{user}/workspaces/{workspace}", null)).StatusCode);
            client.DefaultRequestHeaders.Authorization = null;
            client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

            using var response = await client.PostAsJsonAsync($"/api/internal/project-files/{user}",
                new ProjectFileRequest("Projects/" + new string('a', 32), []));
            Assert.Equal(expected, response.StatusCode);
            if (expected == HttpStatusCode.OK)
                Assert.Empty((await response.Content.ReadFromJsonAsync<ProjectFilesResponse>())!.Files);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectFolders_ProvisionAndNotesUseTheActualCanonicalDirectory(bool parentExists)
    {
        var root = CreateRoot();
        try
        {
            const string user = "folder-owner";
            const string workspace = "edededed-eded-4ded-8ded-edededededed";
            var projectId = new string('a', 32);
            using var handler = new WorkspaceAuthorizationHandler(user, "agent", workspace, false, false, "none");
            await using var factory = new WorkspaceFactory(root, authorizationHandler: handler);
            var config = factory.Services.GetRequiredService<IConfiguration>();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(config));
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync($"/api/internal/users/{user}/workspaces/{workspace}", null)).StatusCode);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(user))).ToLowerInvariant();
            var vault = Path.Combine(root, "users", "user-" + digest, workspace);
            if (parentExists) Directory.CreateDirectory(Path.Combine(vault, "projects"));
            client.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueInternalServiceToken(config, "settings", OpenParrotCapabilities.ProjectIndexFiles));
            var request = new ProjectFileRequest("projects/website-relaunch", [], UserOperation: true, ProjectId: projectId, RequireOwnership: true);
            var endpoint = $"/api/internal/project-files/{user}";
            using var status = await client.PostAsJsonAsync(endpoint, request with { FolderOnly = true });
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
            Assert.Equal("missing", (await status.Content.ReadFromJsonAsync<ProjectFilesResponse>())!.Folder!.Status);
            Assert.False(Directory.Exists(Path.Combine(vault, "projects", "website-relaunch")));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var prepared = await client.PostAsJsonAsync(endpoint, request with { Provision = true });
                Assert.Equal(HttpStatusCode.OK, prepared.StatusCode);
                Assert.Equal(new ProjectFolderStatus(request.FolderPath, "ready"), (await prepared.Content.ReadFromJsonAsync<ProjectFilesResponse>())!.Folder);
            }
            using var saved = await client.PostAsJsonAsync(endpoint, request with { Note = new ProjectNoteWrite(Guid.NewGuid().ToString("N"), "Decision", "Preserve this knowledge") });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            using var sources = await client.PostAsJsonAsync(endpoint, request);
            Assert.Equal(HttpStatusCode.OK, sources.StatusCode);
            var entries = (await sources.Content.ReadFromJsonAsync<ProjectFilesResponse>())!.Files;
            Assert.Contains(entries, f => f.Path.StartsWith(request.FolderPath + "/") && f.Text?.Contains("Preserve this knowledge") == true);
            Assert.DoesNotContain(entries, f => f.Path.Contains(".openparrot-project"));
            Assert.True(Directory.Exists(Path.Combine(vault, "projects", "website-relaunch")));
            Assert.DoesNotContain(Directory.EnumerateDirectories(vault), directory => Path.GetFileName(directory) == "Projects");
            using var agent = await client.PostAsJsonAsync(endpoint, request with { UserOperation = false, Provision = true });
            Assert.Equal(HttpStatusCode.Forbidden, agent.StatusCode);
            var projectDirectory = Path.Combine(vault, "projects", "website-relaunch");
            Directory.Delete(projectDirectory, recursive: true);
            File.WriteAllText(projectDirectory, "Occupied by a file");
            using var conflict = await client.PostAsJsonAsync(endpoint, request with { Note = new ProjectNoteWrite(Guid.NewGuid().ToString("N"), "Decision", "Do not overwrite") });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("Occupied by a file", File.ReadAllText(projectDirectory));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("settings", "project-index:files", HttpStatusCode.OK)]
    [InlineData("settings", "settings:read", HttpStatusCode.Forbidden)]
    [InlineData("route", "project-index:files", HttpStatusCode.Forbidden)]
    [InlineData("connect", "project-index:files", HttpStatusCode.Forbidden)]
    [InlineData("delegated", "project-index:files", HttpStatusCode.Forbidden)]
    [InlineData("anonymous", "", HttpStatusCode.Unauthorized)]
    public async Task ProjectFiles_RequiresSettingsServiceAndScope(string caller, string scope, HttpStatusCode expected)
    {
        var root = CreateRoot();
        try
        {
            const string user = "project-owner";
            const string workspace = "edededed-eded-4ded-8ded-edededededed";
            using var handler = new WorkspaceAuthorizationHandler(user, "agent", workspace, false, false);
            await using var factory = new WorkspaceFactory(root, authorizationHandler: handler);
            var config = factory.Services.GetRequiredService<IConfiguration>();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(config));
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync($"/api/internal/users/{user}/workspaces/{workspace}", null)).StatusCode);
            client.DefaultRequestHeaders.Authorization = caller switch
            {
                "anonymous" => null,
                "delegated" => Bearer(TestJwt.IssueDelegatedToken(config, user, UserRole.User,
                    OpenParrotServicePrincipals.Connect, OpenParrotServicePrincipals.Workspace,
                    [scope], [$"user:{user}", $"workspace:{workspace}"], "test-binding")),
                _ => Bearer(TestJwt.IssueInternalServiceToken(config, caller, scope))
            };
            using var response = await client.PostAsJsonAsync($"/api/internal/project-files/{user}",
                new ProjectFileRequest("Projects/" + new string('a', 32), []));
            Assert.Equal(expected, response.StatusCode);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task StagingLifecycle_MetadataDoesNotAllowlistBareConnectService()
    {
        var root = CreateRoot();
        try
        {
            await using var factory = new WorkspaceFactory(root);
            _ = factory.Services;
            var stagingEndpoints = factory.Services.GetServices<EndpointDataSource>()
                .SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .Where(endpoint => endpoint.RoutePattern.RawText?.EndsWith("/staging", StringComparison.Ordinal) == true)
                .ToArray();

            Assert.Equal(2, stagingEndpoints.Length);
            Assert.All(stagingEndpoints, endpoint =>
            {
                var executable = Assert.Single(
                    endpoint.Metadata.GetOrderedMetadata<OpenParrotExecutableAuthorizationPolicy>());
                Assert.Empty(executable.AllowedInternalServices);
                var operation = endpoint.Metadata.GetMetadata<OpenParrotOperationMetadata>();
                Assert.NotNull(operation);
                Assert.Empty(operation!.AllowedInternalServices);
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExactWorkspaceLifecycle_RejectsProvisioningAfterIdempotentUserErasure()
    {
        var root = CreateRoot();
        try
        {
            await using var factory = new WorkspaceFactory(root);
            var configuration = factory.Services.GetRequiredService<IConfiguration>();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(configuration));
            const string userId = "user-erased";
            const string workspaceId = "55555555-5555-4555-8555-555555555555";
            var workspacePath = $"/api/internal/users/{userId}/workspaces/{workspaceId}";
            var erasure = new UserErasureDispatchRequest(
                "erasure-job",
                userId,
                "erased-pseudonym",
                BatchSize: 25);

            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync(workspacePath, content: null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/internal/user-erasure", erasure)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/internal/user-erasure", erasure)).StatusCode);

            Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsync(workspacePath, content: null)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsync(workspacePath, content: null)).StatusCode);

            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();
            Assert.False(Directory.Exists(Path.Combine(root, "users", $"user-{digest}")));
            Assert.True(File.Exists(Path.Combine(
                root,
                ".openparrot-erasure-tombstones",
                $"user-{digest}.tombstone")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-workspace-api-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string IssueIdentityToken(IConfiguration configuration) =>
        TestJwt.IssueInternalServiceToken(
            configuration,
            OpenParrotServicePrincipals.Identity,
            OpenParrotCapabilities.WorkspaceStorageWrite);

    [Theory]
    [InlineData("none", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData("readOnly", HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData("readWrite", HttpStatusCode.OK, HttpStatusCode.OK)]
    public async Task AgentPolicy_IsEnforcedOnDirectTools_WithoutRestrictingOwnerFiles(string mode, HttpStatusCode readStatus, HttpStatusCode writeStatus)
    {
        var root = CreateRoot();
        try
        {
            const string userId = "policy-owner";
            const string agentId = "agent";
            const string workspaceId = "abababab-abab-4bab-8bab-abababababab";
            using var handler = new WorkspaceAuthorizationHandler(userId, agentId, workspaceId, true, true, mode);
            await using var factory = new WorkspaceFactory(root, authorizationHandler: handler);
            var config = factory.Services.GetRequiredService<IConfiguration>();
            using var identity = factory.CreateClient();
            identity.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(config));
            Assert.Equal(HttpStatusCode.NoContent, (await identity.PutAsync($"/api/internal/users/{userId}/workspaces/{workspaceId}", null)).StatusCode);
            var path = $"/api/workspace/users/{userId}/workspaces/{workspaceId}";
            using var owner = factory.CreateClient();
            owner.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueDelegatedToken(config, userId, UserRole.User,
                OpenParrotServicePrincipals.Connect, OpenParrotServicePrincipals.Workspace,
                [OpenParrotCapabilities.WorkspaceStorageRead, OpenParrotCapabilities.WorkspaceStorageWrite],
                [$"user:{userId}", $"workspace:{workspaceId}"], "test-binding"));
            using var ownerWrite = await owner.PostAsJsonAsync(path + "/files", new WorkspaceFileCreateRequest("", "owner.md", "Owner content"));
            Assert.True(ownerWrite.StatusCode == HttpStatusCode.OK, await ownerWrite.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(path + "/entries")).StatusCode);
            using var route = factory.CreateClient();
            route.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueInternalServiceToken(config, OpenParrotServicePrincipals.Route,
                OpenParrotCapabilities.WorkspaceStorageRead + "," + OpenParrotCapabilities.WorkspaceStorageWrite));
            const string authority = "?runId=run&agentId=agent";
            Assert.Equal(readStatus, (await route.PostAsJsonAsync(path + "/vault-tools/vault_read_note" + authority,
                new WorkspaceVaultToolRequest("{\"path\":\"owner.md\"}"))).StatusCode);
            Assert.Equal(writeStatus, (await route.PostAsJsonAsync(path + "/vault-tools/vault_create_note" + authority,
                new WorkspaceVaultToolRequest("{\"path\":\"agent.md\",\"content\":\"Agent content\"}"))).StatusCode);
            Assert.Equal(writeStatus, (await route.PostAsJsonAsync(path + "/files" + authority,
                new WorkspaceFileCreateRequest("", "direct.md", "Direct content"))).StatusCode);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("route", "readWrite", HttpStatusCode.OK)]
    [InlineData("route", "readOnly", HttpStatusCode.Forbidden)]
    [InlineData("legacy", "readWrite", HttpStatusCode.OK)]
    [InlineData("delegated", "readWrite", HttpStatusCode.Forbidden)]
    public async Task ProjectVaultTools_EnforceTheTrustedProjectContext(string caller, string mode, HttpStatusCode expected)
    {
        var root = CreateRoot();
        try
        {
            const string user = "project-owner";
            const string workspace = "abababab-abab-4bab-8bab-abababababab";
            using var handler = new WorkspaceAuthorizationHandler(user, "agent", workspace, true, true, mode);
            await using var factory = new WorkspaceFactory(root, authorizationHandler: handler);
            var config = factory.Services.GetRequiredService<IConfiguration>();
            using var setup = factory.CreateClient();
            setup.DefaultRequestHeaders.Authorization = Bearer(IssueIdentityToken(config));
            Assert.Equal(HttpStatusCode.NoContent, (await setup.PutAsync($"/api/internal/users/{user}/workspaces/{workspace}", null)).StatusCode);
            setup.DefaultRequestHeaders.Authorization = Bearer(TestJwt.IssueInternalServiceToken(config, "settings", OpenParrotCapabilities.ProjectIndexFiles));
            Assert.Equal(HttpStatusCode.OK, (await setup.PostAsJsonAsync($"/api/internal/project-files/{user}",
                new ProjectFileRequest("projects/demo", [], Provision: true, UserOperation: true, ProjectId: new string('a', 32)))).StatusCode);
            using var client = factory.CreateClient();
            if (caller == "legacy") client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            else client.DefaultRequestHeaders.Authorization = Bearer(caller == "route"
                ? TestJwt.IssueInternalServiceToken(config, "route", OpenParrotCapabilities.WorkspaceStorageWrite)
                : TestJwt.IssueDelegatedToken(config, user, UserRole.User, OpenParrotServicePrincipals.Connect,
                    OpenParrotServicePrincipals.Workspace, [OpenParrotCapabilities.WorkspaceStorageWrite],
                    [$"user:{user}", $"workspace:{workspace}"], "test-binding"));
            using var response = await client.PostAsJsonAsync($"/api/workspace/users/{user}/workspaces/{workspace}/vault-tools/vault_create_note?runId=run&agentId=agent",
                new WorkspaceVaultToolRequest("{\"path\":\"notes/new.md\",\"content\":\"Project document\"}", "projects/demo"));
            Assert.Equal(expected, response.StatusCode);
            if (expected == HttpStatusCode.OK)
            {
                var result = (await response.Content.ReadFromJsonAsync<WorkspaceVaultToolResponse>())!;
                using var json = System.Text.Json.JsonDocument.Parse(result.ResultJson);
                Assert.Equal("projects/demo/notes/new.md", json.RootElement.GetProperty("path").GetString());
            }
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(user))).ToLowerInvariant();
            var vault = Path.Combine(root, "users", "user-" + digest, workspace);
            Assert.False(Directory.Exists(Path.Combine(vault, "notes")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static AuthenticationHeaderValue Bearer(string token) => new("Bearer", token);

    private sealed class WorkspaceFactory(
        string root,
        string? authorizationEnvironmentName = null,
        WorkspaceAuthorizationHandler? authorizationHandler = null) : WebApplicationFactory<WorkspaceEntryPoint>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Development);
            builder.UseSetting("OpenParrot:OpenApi:Enabled", "false");
            builder.UseSetting("OpenParrot:Workspaces:Root", root);
            builder.UseSetting("OpenParrot:Limits:Storage:GlobalWriteReservePercent", "1");
            builder.UseSetting("OpenParrot:Limits:Storage:GlobalWriteReserveBytes", "1");
            builder.UseSetting("OpenParrot:Workspaces:QuarantineRoot", Path.Combine(root, "quarantine"));
            builder.UseSetting("OpenParrot:Security:InternalMesh:Enabled", "false");
            builder.UseSetting("OpenParrot:Security:InternalMesh:ServiceName", OpenParrotServicePrincipals.Workspace);
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting(
                "OpenParrot:Security:InternalScopes",
                $"{OpenParrotSecurity.ScopeSettingsRead},{OpenParrotSecurity.ScopeSettingsWrite},{OpenParrotCapabilities.WorkspaceStorageRead},{OpenParrotCapabilities.WorkspaceStorageWrite}");
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", OpenParrotJwt.DefaultIssuer);
            if (authorizationHandler is not null)
            {
                builder.UseSetting("OpenParrot:SessionBaseUrl", "http://session.test");
                builder.UseSetting("OpenParrot:SettingsBaseUrl", "http://settings.test");
            }
            if (!string.IsNullOrWhiteSpace(authorizationEnvironmentName))
            {
                builder.ConfigureTestServices(services => services.AddSingleton<IHostEnvironment>(
                    new TestHostEnvironment { EnvironmentName = authorizationEnvironmentName }));
            }
            if (authorizationHandler is not null)
            {
                builder.ConfigureTestServices(services =>
                    services.AddHttpClient(OpenParrotSecurity.InternalClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => authorizationHandler));
            }
        }
    }

    private sealed class WorkspaceAuthorizationHandler(
        string userId,
        string agentId,
        string workspaceId,
        bool runAuthorized,
        bool agentAssigned,
        string agentAccessMode = "readWrite") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.StartsWith("/api/internal/run-authority/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(
                    runAuthorized ? HttpStatusCode.OK : HttpStatusCode.NotFound));
            }

            if (path == $"/api/settings/users/{userId}/vault")
            {
                return JsonResponse(new UserVaultProfile(
                    userId,
                    workspaceId,
                    "Personal Vault",
                    true,
                    true,
                    "readWrite",
                    string.Empty,
                    null,
                    null,
                    [],
                    [],
                    "wikilink",
                    "append",
                    DateTimeOffset.UnixEpoch, AgentAccessMode: agentAccessMode));
            }

            if (path == $"/api/settings/users/{userId}/agents")
            {
                return JsonResponse(new UserAgentAssignmentsRecord(
                    userId,
                    agentAssigned ? [agentId] : [],
                    DateTimeOffset.UnixEpoch));
            }

            if (path == $"/api/settings/users/{userId}/workspaces/{workspaceId}")
            {
                return JsonResponse(new UserWorkspaceProfile(
                    userId,
                    workspaceId,
                    "Personal Vault",
                    true,
                    true,
                    "readWrite",
                    string.Empty,
                    null,
                    null,
                    [],
                    [],
                    "wikilink",
                    "append",
                    DateTimeOffset.UnixEpoch, AgentAccessMode: agentAccessMode));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> JsonResponse<T>(T value) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(value)
            });
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "OpenParrot.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
