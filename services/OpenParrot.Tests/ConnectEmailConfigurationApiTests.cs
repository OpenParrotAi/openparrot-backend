using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

public sealed class ConnectEmailConfigurationApiTests
{
    private static readonly DateTimeOffset UpdatedAt = new(2026, 8, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task OwnerPut_OverridesCallerSuppliedOwner_AndForwardsToSettings()
    {
        var root = CreateRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.Method == HttpMethod.Put
            && request.RequestUri?.AbsolutePath == "/api/settings/channels/email/mail-main"
                ? JsonResponse(HttpStatusCode.OK, Account("mail-main", "owner-user"))
                : JsonResponse(HttpStatusCode.NotFound, new { error = "unexpected" }));
        await using var factory = new ConnectEmailApiFactory(root, httpFactory);
        using var client = CreateUserClient(factory, "owner-user", UserRole.User);

        using var response = await client.PutAsJsonAsync(
            "/api/channels/email/accounts/mail-main",
            AccountUpsert(ownerUserId: "other-user"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(httpFactory.Requests);
        Assert.Equal(OpenParrotSecurity.InternalClientName, forwarded.ClientName);
        Assert.Equal(HttpMethod.Put, forwarded.Method);
        Assert.Equal("openparrot-settings", forwarded.Host);
        Assert.Equal("/api/settings/channels/email/mail-main", forwarded.Path);
        using var body = JsonDocument.Parse(forwarded.Body!);
        Assert.Equal("owner-user", body.RootElement.GetProperty("ownerUserId").GetString());
        Assert.True(body.RootElement.GetProperty("ownerUserIdSpecified").GetBoolean());

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task OtherUser_DownstreamOwnershipDenial_DoesNotRetryMutation()
    {
        var root = CreateRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.Method == HttpMethod.Put
            && request.RequestUri?.AbsolutePath == "/api/settings/channels/email/foreign-account"
                ? JsonResponse(HttpStatusCode.NotFound, new { error = "not found" })
                : JsonResponse(HttpStatusCode.InternalServerError, new { error = "unexpected" }));
        await using var factory = new ConnectEmailApiFactory(root, httpFactory);
        using var client = CreateUserClient(factory, "other-user", UserRole.User);

        using var response = await client.PutAsJsonAsync(
            "/api/channels/email/accounts/foreign-account",
            AccountUpsert(ownerUserId: "owner-user"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var forwarded = Assert.Single(httpFactory.Requests);
        Assert.Equal(HttpMethod.Put, forwarded.Method);
        Assert.Equal("/api/settings/channels/email/foreign-account", forwarded.Path);
        using var body = JsonDocument.Parse(forwarded.Body!);
        Assert.Equal("other-user", body.RootElement.GetProperty("ownerUserId").GetString());

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Admin_CanManageAnotherUsersAccount_WithoutOwnerRewrite()
    {
        var root = CreateRoot();
        var httpFactory = new RecordingHttpClientFactory(request =>
            request.Method == HttpMethod.Put
            && request.RequestUri?.AbsolutePath == "/api/settings/channels/email/mail-main"
                ? JsonResponse(HttpStatusCode.OK, Account("mail-main", "owner-user"))
                : JsonResponse(HttpStatusCode.NotFound, new { error = "unexpected" }));
        await using var factory = new ConnectEmailApiFactory(root, httpFactory);
        using var client = CreateUserClient(factory, "admin-user", UserRole.Admin);

        using var response = await client.PutAsJsonAsync(
            "/api/channels/email/accounts/mail-main",
            AccountUpsert(ownerUserId: "owner-user"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(httpFactory.Requests);
        using var body = JsonDocument.Parse(forwarded.Body!);
        Assert.Equal("owner-user", body.RootElement.GetProperty("ownerUserId").GetString());
        Assert.True(body.RootElement.GetProperty("ownerUserIdSpecified").GetBoolean());

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ClientPrincipal_IsDeniedBeforeSettingsCall()
    {
        var root = CreateRoot();
        var httpFactory = new RecordingHttpClientFactory(_ =>
            JsonResponse(HttpStatusCode.OK, new[] { Account("mail-main", "owner-user") }));
        await using var factory = new ConnectEmailApiFactory(root, httpFactory);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-client-api-key-7f9d2b4c8a6e1f35");

        using var response = await client.GetAsync("/api/channels/email/accounts");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(httpFactory.Requests);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task EmailConfigurationRoutes_ForwardExactSettingsPaths_AndUsePublicLocation()
    {
        var root = CreateRoot();
        var httpFactory = new RecordingHttpClientFactory(EmailConfigurationResponse);
        await using var factory = new ConnectEmailApiFactory(root, httpFactory);
        using var client = CreateUserClient(factory, "admin-user", UserRole.Admin);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/channels/email/accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/channels/email/accounts/mail-main")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PutAsJsonAsync("/api/channels/email/accounts/mail-main", AccountUpsert("owner-user"), JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/channels/email/accounts/mail-main")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/channels/email/accounts/mail-main/polling")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PutAsJsonAsync(
                "/api/channels/email/accounts/mail-main/polling",
                new EmailAccountPollingUpsert("INBOX", 60, true),
                JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/channels/email/accounts/mail-main/rules")).StatusCode);

        using var createRule = await client.PostAsJsonAsync(
            "/api/channels/email/accounts/mail-main/rules",
            RuleUpsert(),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, createRule.StatusCode);
        Assert.Equal(
            "/api/channels/email/accounts/mail-main/rules/rule-1",
            createRule.Headers.Location?.OriginalString);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/channels/email/accounts/mail-main/rules/rule-1")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PutAsJsonAsync(
                "/api/channels/email/accounts/mail-main/rules/rule-1",
                RuleUpsert(),
                JsonOptions)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await client.DeleteAsync("/api/channels/email/accounts/mail-main/rules/rule-1")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync(
                "/api/channels/email/accounts/mail-main/rules/reorder",
                new EmailRoutingRuleReorder(["rule-1"]),
                JsonOptions)).StatusCode);

        var expected = new HashSet<(HttpMethod Method, string Path)>
        {
            (HttpMethod.Get, "/api/settings/channels/email"),
            (HttpMethod.Get, "/api/settings/channels/email/mail-main"),
            (HttpMethod.Put, "/api/settings/channels/email/mail-main"),
            (HttpMethod.Delete, "/api/settings/channels/email/mail-main"),
            (HttpMethod.Get, "/api/settings/channels/email/mail-main/polling"),
            (HttpMethod.Put, "/api/settings/channels/email/mail-main/polling"),
            (HttpMethod.Get, "/api/settings/channels/email/mail-main/rules"),
            (HttpMethod.Post, "/api/settings/channels/email/mail-main/rules"),
            (HttpMethod.Get, "/api/settings/channels/email/mail-main/rules/rule-1"),
            (HttpMethod.Put, "/api/settings/channels/email/mail-main/rules/rule-1"),
            (HttpMethod.Delete, "/api/settings/channels/email/mail-main/rules/rule-1"),
            (HttpMethod.Post, "/api/settings/channels/email/mail-main/rules/reorder")
        };
        Assert.Equal(expected.Count, httpFactory.Requests.Count);
        Assert.Equal(expected, httpFactory.Requests.Select(request => (request.Method, request.Path)).ToHashSet());
        Assert.All(httpFactory.Requests, request =>
        {
            Assert.Equal(OpenParrotSecurity.InternalClientName, request.ClientName);
            Assert.Equal("openparrot-settings", request.Host);
        });

        Directory.Delete(root, recursive: true);
    }

    private static HttpResponseMessage EmailConfigurationResponse(HttpRequestMessage request)
    {
        var path = request.RequestUri?.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == "/api/settings/channels/email")
        {
            return JsonResponse(HttpStatusCode.OK, new[] { Account("mail-main", "owner-user") });
        }
        if (path == "/api/settings/channels/email/mail-main")
        {
            return request.Method switch
            {
                HttpMethod method when method == HttpMethod.Get || method == HttpMethod.Put
                    => JsonResponse(HttpStatusCode.OK, Account("mail-main", "owner-user")),
                HttpMethod method when method == HttpMethod.Delete
                    => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => JsonResponse(HttpStatusCode.MethodNotAllowed, new { error = "unexpected method" })
            };
        }
        if (path == "/api/settings/channels/email/mail-main/polling")
        {
            return request.Method == HttpMethod.Get || request.Method == HttpMethod.Put
                ? JsonResponse(HttpStatusCode.OK, Polling())
                : JsonResponse(HttpStatusCode.MethodNotAllowed, new { error = "unexpected method" });
        }
        if (path == "/api/settings/channels/email/mail-main/rules")
        {
            return request.Method switch
            {
                HttpMethod method when method == HttpMethod.Get
                    => JsonResponse(HttpStatusCode.OK, new[] { Rule() }),
                HttpMethod method when method == HttpMethod.Post
                    => JsonResponse(HttpStatusCode.Created, Rule()),
                _ => JsonResponse(HttpStatusCode.MethodNotAllowed, new { error = "unexpected method" })
            };
        }
        if (path == "/api/settings/channels/email/mail-main/rules/rule-1")
        {
            return request.Method switch
            {
                HttpMethod method when method == HttpMethod.Get || method == HttpMethod.Put
                    => JsonResponse(HttpStatusCode.OK, Rule()),
                HttpMethod method when method == HttpMethod.Delete
                    => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => JsonResponse(HttpStatusCode.MethodNotAllowed, new { error = "unexpected method" })
            };
        }
        if (request.Method == HttpMethod.Post
            && path == "/api/settings/channels/email/mail-main/rules/reorder")
        {
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return JsonResponse(HttpStatusCode.NotFound, new { error = "unexpected path" });
    }

    private static HttpClient CreateUserClient(
        WebApplicationFactory<OpenParrot.Connect.ConnectEntryPoint> factory,
        string userId,
        UserRole role)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt(userId, role));
        return client;
    }

    private static string IssueJwt(string userId, UserRole role) =>
        TestJwt.IssueAccessToken(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
                ["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer,
            }).Build(),
            userId,
            $"{userId}@example.com",
            userId,
            role);

    private static EmailAccountSettingsUpsert AccountUpsert(string? ownerUserId) => new(
        DisplayName: "Main mailbox",
        Enabled: true,
        ImapHost: "imap.example.com",
        ImapPort: 993,
        ImapUseSsl: true,
        ImapUsername: "mail@example.com",
        SmtpHost: "smtp.example.com",
        SmtpPort: 587,
        SmtpSecurity: "StartTls",
        SmtpUsername: "mail@example.com",
        FromAddress: "mail@example.com",
        OwnerUserId: ownerUserId,
        OwnerUserIdSpecified: true);

    private static EmailAccountSettingsRecord Account(string accountId, string ownerUserId) => new(
        accountId,
        "Main mailbox",
        true,
        "imap.example.com",
        993,
        true,
        "mail@example.com",
        true,
        "smtp.example.com",
        587,
        "StartTls",
        "mail@example.com",
        true,
        "mail@example.com",
        UpdatedAt,
        ownerUserId);

    private static EmailAccountPollingRecord Polling() =>
        new("mail-main", "INBOX", 60, 42, true, UpdatedAt);

    private static EmailRoutingRuleUpsert RuleUpsert() =>
        new("agent-1", MatchSubjectContains: "urgent");

    private static EmailRoutingRuleRecord Rule() =>
        new("rule-1", "mail-main", 100, null, null, null, "urgent", "agent-1", true, UpdatedAt);

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openparrot-connect-email-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object body) =>
        new(status)
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };

    private sealed class ConnectEmailApiFactory(
        string root,
        IHttpClientFactory httpClientFactory) : WebApplicationFactory<OpenParrot.Connect.ConnectEntryPoint>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Development);
            builder.UseSetting("OpenParrot:Agents:RootPath", root);
            builder.UseSetting("OpenParrot:Attachments:RootPath", Path.Combine(root, "_attachments"));
            builder.UseSetting("OpenParrot:SettingsBaseUrl", "http://openparrot-settings");
            builder.UseSetting("OpenParrot:RouteBaseUrl", "http://openparrot-route");
            builder.UseSetting("OpenParrot:SessionBaseUrl", "http://openparrot-session");
            builder.UseSetting("OpenParrot:Security:ClientApiKey", "unit-test-client-api-key-7f9d2b4c8a6e1f35");
            builder.UseSetting("OpenParrot:Security:ClientApiKeyEnabled", "true");
            builder.UseSetting("OpenParrot:Security:ClientUserId", "integration-user");
            builder.UseSetting("OpenParrot:Security:ClientAllowedAgentIds", "jarvis,agent-1,shared-helper,alice-agent,bob-agent");
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:Security:ClientScopes", string.Join(',',
                OpenParrotSecurity.ScopeMessagesWrite,
                OpenParrotSecurity.ScopeTelegramInbound,
                OpenParrotSecurity.ScopeQuestionsWrite,
                OpenParrotCapabilities.RunsRead));
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", OpenParrotJwt.DefaultIssuer);
            builder.ConfigureTestServices(services =>
            {
                TestAccessTokenLiveState.Add(services);
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton(httpClientFactory);
            });
        }
    }

    private sealed class RecordingHttpClientFactory(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : IHttpClientFactory
    {
        public ConcurrentQueue<RecordedRequest> Requests { get; } = [];

        public HttpClient CreateClient(string name) =>
            new(new RecordingHandler(this, responseFactory, name), disposeHandler: true);

        private sealed class RecordingHandler(
            RecordingHttpClientFactory owner,
            Func<HttpRequestMessage, HttpResponseMessage> responseFactory,
            string clientName) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                var body = request.Content is null
                    ? null
                    : await request.Content.ReadAsStringAsync(cancellationToken);
                owner.Requests.Enqueue(new RecordedRequest(
                    clientName,
                    request.RequestUri?.AbsolutePath ?? string.Empty,
                    request.RequestUri?.Host ?? string.Empty,
                    request.Method,
                    body));
                return responseFactory(request);
            }
        }
    }

    private sealed record RecordedRequest(
        string ClientName,
        string Path,
        string Host,
        HttpMethod Method,
        string? Body);
}
