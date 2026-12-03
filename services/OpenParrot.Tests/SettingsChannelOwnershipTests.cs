using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using OpenParrot.Settings.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class SettingsChannelOwnershipTests(PostgresFixture postgres)
{
    private const string JwtIssuer = "openparrot.identity";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static string IssueJwt(string userId, UserRole role)
        => TestJwt.IssueAccessToken(BuildJwtConfig(), userId, $"{userId}@example.com", userId, role);

    private static string IssueDelegatedJwt(string userId, UserRole role, params string[] capabilities)
        => TestJwt.IssueDelegatedToken(
            BuildJwtConfig(),
            userId,
            role,
            OpenParrotServicePrincipals.Connect,
            OpenParrotServicePrincipals.Settings,
            capabilities,
            [$"user:{userId}"],
            "test-certificate-binding");

    private static IConfiguration BuildJwtConfig()
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Jwt:VerificationKeySetPath"] = TestJwtKeys.VerificationKeySetPath,
            ["OpenParrot:Identity:Jwt:Issuer"] = JwtIssuer,
        }).Build();

    [Fact]
    public async Task TelegramChannels_AreAdminOnly_ForDelegatedUsers()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("settings-ownership");

        await using var factory = new SettingsOwnershipFactory(connectionString);
        var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await UpsertTelegram(adminClient, "shared-bot");
        await UpsertTelegram(adminClient, "alice-bot");
        await UpsertTelegram(adminClient, "bob-bot");

        var aliceClient = factory.CreateClient();
        aliceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueDelegatedJwt(
                "user-alice",
                UserRole.User,
                OpenParrotCapabilities.TelegramSettingsRead,
                OpenParrotCapabilities.TelegramSettingsWrite));

        var aliceList = await aliceClient.GetAsync("/api/settings/channels/telegram");
        var foreignGet = await aliceClient.GetAsync("/api/settings/channels/telegram/bob-bot");
        var forgedResponse = await aliceClient.PutAsJsonAsync(
            "/api/settings/channels/telegram/alice-owned",
            new TelegramChannelSettingsUpsert(
                DisplayName: "Alice Owned",
                Enabled: true,
                BotToken: "123:alice",
                PollingEnabled: true,
                ParseMode: "Markdown",
                AllowedUsers: [new TelegramChannelAllowedUserUpsert("user-alice", 42)]),
            JsonOptions);

        Assert.Equal(HttpStatusCode.Forbidden, aliceList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, foreignGet.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forgedResponse.StatusCode);

        var delegatedAdmin = factory.CreateClient();
        delegatedAdmin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueDelegatedJwt(
                "admin-user",
                UserRole.Admin,
                OpenParrotCapabilities.TelegramSettingsRead));
        var adminList = await delegatedAdmin.GetFromJsonAsync<List<TelegramChannelSettingsRecord>>(
            "/api/settings/channels/telegram",
            JsonOptions);
        Assert.Equal(["alice-bot", "bob-bot", "shared-bot"], adminList!.Select(x => x.ChannelId).OrderBy(x => x).ToArray());

    }

    [Fact]
    public async Task EmailAccounts_AreScopedToOwner_AndUserUpsertOverridesOwner()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("settings-ownership");

        await using var factory = new SettingsOwnershipFactory(connectionString);
        var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        await UpsertEmail(adminClient, "shared-mail", null);
        await UpsertEmail(adminClient, "alice-mail", "user-alice");
        await UpsertEmail(adminClient, "bob-mail", "user-bob");

        var aliceClient = factory.CreateClient();
        aliceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            IssueDelegatedJwt(
                "user-alice",
                UserRole.User,
                OpenParrotCapabilities.EmailSettingsRead,
                OpenParrotCapabilities.EmailSettingsWrite));

        var aliceList = await aliceClient.GetFromJsonAsync<List<EmailAccountSettingsRecord>>("/api/settings/channels/email", JsonOptions);
        Assert.NotNull(aliceList);
        Assert.Equal(["alice-mail"], aliceList!.Select(x => x.AccountId).OrderBy(x => x).ToArray());

        var foreignGet = await aliceClient.GetAsync("/api/settings/channels/email/bob-mail");
        Assert.Equal(HttpStatusCode.NotFound, foreignGet.StatusCode);

        var forgedResponse = await aliceClient.PutAsJsonAsync(
            "/api/settings/channels/email/alice-owned",
            new EmailAccountSettingsUpsert(
                DisplayName: "Alice Mail",
                Enabled: true,
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapUseSsl: true,
                ImapUsername: "alice",
                ImapPassword: "imap-secret",
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: "StartTls",
                SmtpUsername: "alice",
                SmtpPassword: "smtp-secret",
                FromAddress: "alice@example.com")
            {
                OwnerUserId = "user-bob",
                OwnerUserIdSpecified = true
            },
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, forgedResponse.StatusCode);
        var stored = await forgedResponse.Content.ReadFromJsonAsync<EmailAccountSettingsRecord>(JsonOptions);
        Assert.NotNull(stored);
        Assert.Equal("user-alice", stored!.OwnerUserId);

    }

    [Theory]
    [InlineData(UserRole.User)]
    [InlineData(UserRole.Admin)]
    public async Task DirectUserJwt_IsDeniedAtSettingsBoundary(UserRole role)
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("settings-direct-user-denied");
        await using var factory = new SettingsOwnershipFactory(connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueJwt("direct-user", role));

        var response = await client.GetAsync("/api/settings/channels/email");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task BareConnectServiceToken_CanReadRuntimeAccountsButCannotWrite()
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync("settings-bare-connect-denied");
        await using var factory = new SettingsOwnershipFactory(connectionString);
        var client = factory.CreateClient();
        var token = TestJwt.IssueInternalServiceToken(
            BuildJwtConfig(),
            OpenParrotServicePrincipals.Connect,
            OpenParrotCapabilities.EmailSettingsRead);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var readResponse = await client.GetAsync("/api/settings/channels/email");
        Assert.Equal(HttpStatusCode.OK, readResponse.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestJwt.IssueInternalServiceToken(BuildJwtConfig(), OpenParrotServicePrincipals.Connect,
                OpenParrotCapabilities.EmailSettingsWrite));
        var response = await client.PutAsJsonAsync("/api/settings/channels/email/forbidden",
            new EmailAccountSettingsUpsert("Forbidden", true, "localhost", 993, true, "user"), JsonOptions);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static async Task UpsertTelegram(HttpClient client, string channelId)
    {
        var response = await client.PutAsJsonAsync(
            $"/api/settings/channels/telegram/{channelId}",
            new TelegramChannelSettingsUpsert(
                DisplayName: channelId,
                Enabled: true,
                BotToken: "123:test-token",
                PollingEnabled: true,
                ParseMode: "Markdown",
                AllowedUsers: [new TelegramChannelAllowedUserUpsert(channelId, 1234)]),
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task UpsertEmail(HttpClient client, string accountId, string? ownerUserId)
    {
        var response = await client.PutAsJsonAsync(
            $"/api/settings/channels/email/{accountId}",
            new EmailAccountSettingsUpsert(
                DisplayName: accountId,
                Enabled: true,
                ImapHost: "imap.example.com",
                ImapPort: 993,
                ImapUseSsl: true,
                ImapUsername: accountId,
                ImapPassword: "imap-secret",
                SmtpHost: "smtp.example.com",
                SmtpPort: 587,
                SmtpSecurity: "StartTls",
                SmtpUsername: accountId,
                SmtpPassword: "smtp-secret",
                FromAddress: $"{accountId}@example.com")
            {
                OwnerUserId = ownerUserId,
                OwnerUserIdSpecified = true
            },
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private sealed class SettingsOwnershipFactory(string connectionString) : WebApplicationFactory<SettingsStore>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("OpenParrot:SettingsConnectionString", connectionString);
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            builder.UseSetting("OpenParrot:Security:InternalScopes", string.Join(',', OpenParrotSecurity.ScopeSettingsRead, OpenParrotSecurity.ScopeSettingsWrite));
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", JwtIssuer);
            builder.UseSetting("OpenParrot:Security:InternalMesh:ServiceName", OpenParrotServicePrincipals.Settings);
        }
    }
}
