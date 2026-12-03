using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Identity.Services;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class IdentityApiTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private string _connectionString = null!;

    public async Task InitializeAsync() => _connectionString = await postgres.CreateDatabaseConnectionStringAsync("identity");

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("small.png")]
    [InlineData("animated.gif")]
    public async Task UserAvatar_NormalizesUploadsAndPreservesExistingGif(string fixture)
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        using var created = await client.PostAsJsonAsync("/api/identity/users", new CreateUserRequest("avatar@example.test", "Avatar", "password-123", UserRole.User), JsonOptions);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var user = (await created.Content.ReadFromJsonAsync<UserDto>(JsonOptions))!;
        var path = $"/api/identity/users/{user.UserId}/avatar";
        using var upload = new MultipartFormDataContent();
        // Declared MIME and extension deliberately differ from a GIF's actual format.
        var image = new ByteArrayContent(WorkspacePictureProcessorTests.Fixture(fixture));
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        upload.Add(image, "avatar", "avatar.png");
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync(path, upload)).StatusCode);
        using var read = await client.GetAsync(path);
        Assert.Equal("image/png", read.Content.Headers.ContentType!.MediaType);
        var bytes = await read.Content.ReadAsByteArrayAsync();
        using var bitmap = SkiaSharp.SKBitmap.Decode(bytes);
        Assert.Equal((100, 100), (bitmap.Width, bitmap.Height));
        if (fixture == "animated.gif") Assert.Equal(SkiaSharp.SKColors.Red, bitmap.GetPixel(50, 50));

        using var invalid = new MultipartFormDataContent();
        invalid.Add(new ByteArrayContent("not an image"u8.ToArray()), "avatar", "bad.png");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync(path, invalid)).StatusCode);
        Assert.Equal(bytes, await client.GetByteArrayAsync(path));
        var oldGif = WorkspacePictureProcessorTests.Fixture("animated.gif");
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<UserStore>().UpsertAvatarAsync(user.UserId, "image/gif", oldGif, default);
        using var legacy = await client.GetAsync(path);
        Assert.Equal("image/gif", legacy.Content.Headers.ContentType!.MediaType);
        Assert.Equal(oldGif, await legacy.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task DeleteOwnAccount_IgnoresForeignIds_RevokesSessions_AndCannotReactivate()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var created = await admin.PostAsJsonAsync("/api/identity/users", new CreateUserRequest("erase@example.test", "Erase", "password-123", UserRole.User), JsonOptions);
        var user = (await created.Content.ReadFromJsonAsync<UserDto>(JsonOptions))!;
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/identity/auth/login", new LoginRequest(user.Email, "password-123"), JsonOptions);
        var tokens = (await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        var deletion = await client.DeleteAsync("/api/identity/auth/account?userId=someone-else");
        Assert.Equal(HttpStatusCode.Accepted, deletion.StatusCode);
        var job = (await deletion.Content.ReadFromJsonAsync<UserErasureJobResponse>(JsonOptions))!;
        Assert.Equal(job.RequestedAt.AddDays(14), job.AutomaticStartAt);
        Assert.Null(job.StartedAt);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/identity/auth/refresh", new RefreshTokenRequest(tokens.RefreshToken), JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/identity/auth/login", new LoginRequest(user.Email, "password-123"), JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PatchAsJsonAsync($"/api/identity/users/{user.UserId}", new UpdateUserRequest(Disabled: false), JsonOptions)).StatusCode);
        var users = (await admin.GetFromJsonAsync<UserDto[]>("/api/identity/users", JsonOptions))!;
        Assert.True(users.Single(x => x.UserId == user.UserId).Disabled);
        Assert.False(users.Single(x => x.Role == UserRole.Admin).Disabled);
        Assert.Equal(job.JobId, users.Single(x => x.UserId == user.UserId).Erasure!.JobId);
    }

    [Fact]
    public async Task DeleteOwnAccount_RejectsInternalPrincipalAndLastEnabledAdmin()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/api/identity/auth/account")).StatusCode);
        client.DefaultRequestHeaders.Remove(OpenParrotSecurity.ApiKeyHeader);
        var login = await client.PostAsJsonAsync("/api/identity/auth/login", new LoginRequest("admin@openparrot.local", "changeme-on-first-login"), JsonOptions);
        var tokens = (await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync("/api/identity/auth/account")).StatusCode);
    }

    [Theory]
    [InlineData("Development", HttpStatusCode.OK)]
    [InlineData("Production", HttpStatusCode.Forbidden)]
    public async Task LifecycleCheck_LimitsLegacyBridgeToDevelopment_AndReflectsDisablement(string environment, HttpStatusCode expected)
    {
        await using var factory = new IdentityApiFactory(_connectionString, environment: environment,
            extraSettings: new Dictionary<string, string?> { ["OpenParrot:Security:InternalScopes"] = $"{OpenParrotSecurity.ScopeIdentityRead},{OpenParrotSecurity.ScopeIdentityWrite},{OpenParrotCapabilities.UserLifecycleRead}" });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var created = await client.PostAsJsonAsync("/api/identity/users", new CreateUserRequest("lifecycle@example.test", "Lifecycle", "password-123", UserRole.User), JsonOptions);
        var user = (await created.Content.ReadFromJsonAsync<UserDto>(JsonOptions))!;
        var url = $"/api/identity/internal/user-lifecycle/{user.UserId}";
        var response = await client.GetAsync(url);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            Assert.True((await response.Content.ReadFromJsonAsync<UserLifecycleResponse>())!.Active);
            Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync($"/api/identity/users/{user.UserId}", new UpdateUserRequest(Disabled: true), JsonOptions)).StatusCode);
            Assert.False((await client.GetFromJsonAsync<UserLifecycleResponse>(url))!.Active);
        }
    }

    [Fact]
    public async Task DeleteOwnAccount_RejectsDelegatedServiceToken()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["OpenParrot:Identity:Jwt:Issuer"] = "openparrot.identity" }).Build();
        var token = TestJwt.IssueDelegatedToken(config, "other-user", UserRole.User, OpenParrotServicePrincipals.Connect,
            OpenParrotServicePrincipals.Identity, [OpenParrotSecurity.ScopeIdentitySessionsWrite], ["user:other-user"], "binding");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Contains((await client.DeleteAsync("/api/identity/auth/account")).StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
    }

    [Fact]
    public async Task SeededAdmin_CanLogin_AndUseBearerToken()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();

        var login = await client.PostAsJsonAsync("/api/identity/auth/login", new LoginRequest("admin@openparrot.local", "changeme-on-first-login"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var tokens = await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(tokens);
        Assert.Equal(UserRole.Admin, tokens!.User.Role);
        Assert.Equal(SessionPolicyKind.Admin, tokens.SessionPolicy);
        Assert.NotNull(tokens.AbsoluteSessionExpiresAt);
        Assert.InRange(
            tokens.AccessTokenExpiresAt - DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(14),
            TimeSpan.FromMinutes(16));
        Assert.InRange(
            tokens.RefreshTokenExpiresAt - DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(59),
            TimeSpan.FromMinutes(61));
        Assert.InRange(
            tokens.AbsoluteSessionExpiresAt.Value - DateTimeOffset.UtcNow,
            TimeSpan.FromHours(11.9),
            TimeSpan.FromHours(12.1));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        var whoami = await client.GetAsync("/api/identity/whoami");
        Assert.Equal(HttpStatusCode.OK, whoami.StatusCode);
        var payload = await whoami.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("User", payload.GetProperty("kind").GetString());
        Assert.Equal("Admin", payload.GetProperty("role").GetString());
    }

    [Fact]
    public async Task Login_RejectsBadPassword()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();

        var login = await client.PostAsJsonAsync("/api/identity/auth/login", new LoginRequest("admin@openparrot.local", "nope"), JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);

        var payload = await login.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("Invalid email or password.", payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task InternalKey_CanCreateUser_AndNewUserCanLogin()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createResponse = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest("alice@example.com", "Alice", "super-secret-pw", UserRole.User),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<UserDto>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal("alice@example.com", created!.Email);
        Assert.Equal(UserRole.User, created.Role);

        var loginClient = factory.CreateClient();
        var login = await loginClient.PostAsJsonAsync("/api/identity/auth/login", new LoginRequest("alice@example.com", "super-secret-pw"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var tokens = await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(tokens);
        Assert.Equal(UserRole.User, tokens!.User.Role);
        Assert.Equal(SessionPolicyKind.EndUserApp, tokens.SessionPolicy);
        Assert.InRange(
            tokens.RefreshTokenExpiresAt - DateTimeOffset.UtcNow,
            TimeSpan.FromDays(29.9),
            TimeSpan.FromDays(30.1));
        Assert.InRange(
            tokens.AbsoluteSessionExpiresAt!.Value - DateTimeOffset.UtcNow,
            TimeSpan.FromDays(179.9),
            TimeSpan.FromDays(180.1));

        // User role cannot reach identity admin endpoints.
        loginClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        var listUsers = await loginClient.GetAsync("/api/identity/users");
        Assert.Equal(HttpStatusCode.Forbidden, listUsers.StatusCode);
    }

    [Fact]
    public async Task InternalServiceToken_RejectsRequestWithoutClientCertificate()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();

        var tokenResponse = await client.PostAsJsonAsync(
            "/api/identity/internal/token",
            new InternalServiceTokenRequest(OpenParrotServicePrincipals.Connect));
        Assert.Equal(HttpStatusCode.Unauthorized, tokenResponse.StatusCode);

        var payload = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var error = payload.GetProperty("error").GetString();
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public async Task LegacyInternalApiKey_CanBeDisabled_OutsideDevelopment()
    {
        await using var factory = new IdentityApiFactory(_connectionString, environment: "Production", allowLegacyInternalApiKey: false);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var response = await client.GetAsync("/api/identity/users");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AccessTokenIntrospection_AllowsOptedInLegacyKeyOnlyInDevelopmentWithoutMesh()
    {
        await using var developmentFactory = new IdentityApiFactory(_connectionString);
        var developmentClient = developmentFactory.CreateClient();
        developmentClient.DefaultRequestHeaders.Add(
            OpenParrotSecurity.ApiKeyHeader,
            "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var allowed = await developmentClient.PostAsJsonAsync(
            "/api/identity/internal/access-token-introspection",
            new AccessTokenIntrospectionRequest("missing-user", 1, "test-jti"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var result = await allowed.Content.ReadFromJsonAsync<AccessTokenIntrospectionResponse>(JsonOptions);
        Assert.NotNull(result);
        Assert.False(result!.Active);
        Assert.Equal("account_missing", result.Reason);

        await using var productionFactory = new IdentityApiFactory(
            _connectionString,
            environment: "Production",
            allowLegacyInternalApiKey: true);
        var productionClient = productionFactory.CreateClient();
        productionClient.DefaultRequestHeaders.Add(
            OpenParrotSecurity.ApiKeyHeader,
            "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var denied = await productionClient.PostAsJsonAsync(
            "/api/identity/internal/access-token-introspection",
            new AccessTokenIntrospectionRequest("missing-user", 1, "test-jti"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task PasswordReset_Roundtrip_ChangesPassword_AndIsSingleUse()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var user = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest("reset-me@example.com", "Reset Me", "old-password-123", UserRole.User),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, user.StatusCode);
        var userDto = await user.Content.ReadFromJsonAsync<UserDto>(JsonOptions);
        Assert.NotNull(userDto);

        var sessionLogin = await internalClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("reset-me@example.com", "old-password-123", "reset-test"),
            JsonOptions);
        var sessionTokens = await sessionLogin.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(sessionTokens);

        var issue = await internalClient.PostAsJsonAsync(
            $"/api/identity/users/{userDto!.UserId}/password-resets",
            new PasswordResetIssueRequest(Note: "test reset"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, issue.StatusCode);
        var reset = await issue.Content.ReadFromJsonAsync<PasswordResetIssueResponse>(JsonOptions);
        Assert.NotNull(reset);
        Assert.Equal(userDto.UserId, reset!.UserId);
        Assert.False(string.IsNullOrWhiteSpace(reset.Token));

        var publicClient = factory.CreateClient();
        var redeem = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(reset.Token, "new-password-456"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.NoContent, redeem.StatusCode);

        var refreshAfterReset = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(sessionTokens!.RefreshToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, refreshAfterReset.StatusCode);

        var oldLogin = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("reset-me@example.com", "old-password-123"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);

        var newLogin = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("reset-me@example.com", "new-password-456"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);

        var secondRedeem = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(reset.Token, "another-password-789"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, secondRedeem.StatusCode);
    }

    [Fact]
    public async Task PasswordReset_ConcurrentRedemption_AllowsExactlyOnePassword()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var created = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest("reset-race@example.com", "Reset Race", "old-password-123", UserRole.User),
            JsonOptions);
        var user = await created.Content.ReadFromJsonAsync<UserDto>(JsonOptions);
        Assert.NotNull(user);
        var initialLogin = await factory.CreateClient().PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("reset-race@example.com", "old-password-123"),
            JsonOptions);
        var initialTokens = await initialLogin.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(initialTokens);
        var issued = await internalClient.PostAsJsonAsync(
            $"/api/identity/users/{user!.UserId}/password-resets",
            new PasswordResetIssueRequest(),
            JsonOptions);
        var reset = await issued.Content.ReadFromJsonAsync<PasswordResetIssueResponse>(JsonOptions);
        Assert.NotNull(reset);

        var publicClient = factory.CreateClient();
        var first = publicClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(reset!.Token, "first-password-123"),
            JsonOptions);
        var second = publicClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(reset.Token, "second-password-123"),
            JsonOptions);
        var responses = await Task.WhenAll(first, second);

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.NoContent);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Unauthorized);
        var revokedRefresh = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(initialTokens!.RefreshToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedRefresh.StatusCode);
        await using (var sessionScope = factory.Services.CreateAsyncScope())
        {
            var sessionDb = sessionScope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var originalSession = await sessionDb.RefreshTokens.SingleAsync(
                token => token.TokenHash == TokenHasher.Hash(initialTokens.RefreshToken));
            Assert.NotNull(originalSession.RevokedAt);
        }
        var winningPassword = responses[0].StatusCode == HttpStatusCode.NoContent
            ? "first-password-123"
            : "second-password-123";
        var losingPassword = winningPassword == "first-password-123"
            ? "second-password-123"
            : "first-password-123";
        var winningLogin = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("reset-race@example.com", winningPassword),
            JsonOptions);
        var losingLogin = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("reset-race@example.com", losingPassword),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, winningLogin.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, losingLogin.StatusCode);
    }

    [Fact]
    public async Task PasswordReset_NewIssuance_ReplacesPriorToken()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var created = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest("reset-replace@example.com", "Reset Replace", "old-password-123", UserRole.User),
            JsonOptions);
        var user = await created.Content.ReadFromJsonAsync<UserDto>(JsonOptions);
        Assert.NotNull(user);

        async Task<PasswordResetIssueResponse> IssueAsync()
        {
            var response = await internalClient.PostAsJsonAsync(
                $"/api/identity/users/{user!.UserId}/password-resets",
                new PasswordResetIssueRequest(),
                JsonOptions);
            return (await response.Content.ReadFromJsonAsync<PasswordResetIssueResponse>(JsonOptions))!;
        }

        var first = await IssueAsync();
        var second = await IssueAsync();
        var publicClient = factory.CreateClient();
        var oldToken = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(first.Token, "first-password-123"),
            JsonOptions);
        var newToken = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(second.Token, "second-password-123"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.Unauthorized, oldToken.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, newToken.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        Assert.Equal(1, await db.PasswordResetTokens.CountAsync(token => token.UserId == user!.UserId));
    }

    [Fact]
    public async Task PasswordReset_ConcurrentIssuance_LeavesExactlyOneUsableToken()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var created = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest("reset-issue-race@example.com", "Reset Issue Race", "old-password-123", UserRole.User),
            JsonOptions);
        var user = await created.Content.ReadFromJsonAsync<UserDto>(JsonOptions);
        Assert.NotNull(user);

        var firstIssue = internalClient.PostAsJsonAsync(
            $"/api/identity/users/{user!.UserId}/password-resets",
            new PasswordResetIssueRequest(Note: "first"),
            JsonOptions);
        var secondIssue = internalClient.PostAsJsonAsync(
            $"/api/identity/users/{user.UserId}/password-resets",
            new PasswordResetIssueRequest(Note: "second"),
            JsonOptions);
        var issueResponses = await Task.WhenAll(firstIssue, secondIssue);
        Assert.All(issueResponses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        var resets = await Task.WhenAll(issueResponses.Select(response =>
            response.Content.ReadFromJsonAsync<PasswordResetIssueResponse>(JsonOptions)));
        Assert.All(resets, Assert.NotNull);

        var publicClient = factory.CreateClient();
        var redemptions = await Task.WhenAll(
            publicClient.PostAsJsonAsync(
                "/api/identity/auth/password-reset",
                new PasswordResetRedeemRequest(resets[0]!.Token, "first-password-123"),
                JsonOptions),
            publicClient.PostAsJsonAsync(
                "/api/identity/auth/password-reset",
                new PasswordResetRedeemRequest(resets[1]!.Token, "second-password-123"),
                JsonOptions));
        Assert.Single(redemptions, response => response.StatusCode == HttpStatusCode.NoContent);
        Assert.Single(redemptions, response => response.StatusCode == HttpStatusCode.Unauthorized);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        Assert.Equal(1, await db.PasswordResetTokens.CountAsync(token => token.UserId == user.UserId));
    }

    [Fact]
    public async Task PasswordReset_IssuanceRacingRedemption_LeavesNewestCommittedTokenUsable()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var created = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest("reset-mixed-race@example.com", "Reset Mixed Race", "old-password-123", UserRole.User),
            JsonOptions);
        var user = await created.Content.ReadFromJsonAsync<UserDto>(JsonOptions);
        Assert.NotNull(user);
        var initialIssue = await internalClient.PostAsJsonAsync(
            $"/api/identity/users/{user!.UserId}/password-resets",
            new PasswordResetIssueRequest(Note: "initial"),
            JsonOptions);
        var initialReset = await initialIssue.Content.ReadFromJsonAsync<PasswordResetIssueResponse>(JsonOptions);
        Assert.NotNull(initialReset);

        var publicClient = factory.CreateClient();
        var oldRedemptionTask = publicClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(initialReset!.Token, "racing-password-123"),
            JsonOptions);
        var replacementIssueTask = internalClient.PostAsJsonAsync(
            $"/api/identity/users/{user.UserId}/password-resets",
            new PasswordResetIssueRequest(Note: "replacement"),
            JsonOptions);
        var raceResponses = await Task.WhenAll(oldRedemptionTask, replacementIssueTask);
        Assert.True(raceResponses[0].StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Unauthorized);
        Assert.Equal(HttpStatusCode.OK, raceResponses[1].StatusCode);
        var replacement = await raceResponses[1].Content.ReadFromJsonAsync<PasswordResetIssueResponse>(JsonOptions);
        Assert.NotNull(replacement);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var liveToken = await db.PasswordResetTokens.SingleAsync(token => token.UserId == user.UserId);
            Assert.Equal(TokenHasher.Hash(replacement!.Token), liveToken.TokenHash);
            Assert.Null(liveToken.RedeemedAt);
        }

        var oldAgain = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(initialReset.Token, "old-token-password-123"),
            JsonOptions);
        var replacementRedemption = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(replacement!.Token, "replacement-password-123"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, oldAgain.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, replacementRedemption.StatusCode);
    }

    [Fact]
    public async Task PasswordReset_AccountThrottle_IsNeutralAndPreservesExistingToken()
    {
        var settings = new Dictionary<string, string?>
        {
            [$"OpenParrot:Identity:AuthRateLimits:Policies:{AuthRateLimitPolicies.PasswordResetRequestAccount}:BurstLimit"] = "1",
            [$"OpenParrot:Identity:AuthRateLimits:Policies:{AuthRateLimitPolicies.PasswordResetRequestAccount}:SustainedLimit"] = "1"
        };
        await using var factory = new IdentityApiFactory(_connectionString, extraSettings: settings);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var created = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest("reset-throttle@example.com", "Reset Throttle", "old-password-123", UserRole.User),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var first = await internalClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset-requests",
            new PasswordResetRequestRequest("reset-throttle@example.com"),
            JsonOptions);
        var issued = await first.Content.ReadFromJsonAsync<PasswordResetIssueResponse>(JsonOptions);
        var second = await internalClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset-requests",
            new PasswordResetRequestRequest("reset-throttle@example.com"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.NotNull(issued);
        var redeem = await factory.CreateClient().PostAsJsonAsync(
            "/api/identity/auth/password-reset",
            new PasswordResetRedeemRequest(issued!.Token, "new-password-123"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.NoContent, redeem.StatusCode);
    }

    [Fact]
    public async Task Login_SourceRateLimit_IsSharedAcrossApplicationInstances()
    {
        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:AuthRateLimits:TrustClientSourceHeaderWithoutMtls"] = "true",
            [$"OpenParrot:Identity:AuthRateLimits:Policies:{AuthRateLimitPolicies.LoginSource}:BurstLimit"] = "1",
            [$"OpenParrot:Identity:AuthRateLimits:Policies:{AuthRateLimitPolicies.LoginSource}:SustainedLimit"] = "1"
        };
        await using var firstFactory = new IdentityApiFactory(_connectionString, extraSettings: settings);
        await using var secondFactory = new IdentityApiFactory(_connectionString, extraSettings: settings);
        var source = new string('a', 64);
        var firstClient = firstFactory.CreateClient();
        firstClient.DefaultRequestHeaders.Add(AuthRequestSecurity.ClientSourceHeader, source);
        var secondClient = secondFactory.CreateClient();
        secondClient.DefaultRequestHeaders.Add(AuthRequestSecurity.ClientSourceHeader, source);

        var first = await firstClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("unknown-rate@example.com", "wrong-password"),
            JsonOptions);
        var second = await secondClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("unknown-rate@example.com", "wrong-password"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.True(second.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Equal(AuthRateLimitPolicies.LoginSource, Assert.Single(second.Headers.GetValues(AuthRequestSecurity.RateLimitPolicyHeader)));
        using var scope = firstFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var partitions = await db.AuthRateLimitBuckets.Select(bucket => bucket.PartitionHash).Distinct().ToListAsync();
        Assert.All(partitions, partition => Assert.Matches("^[0-9a-f]{64}$", partition));
        Assert.DoesNotContain(partitions, partition => partition.Contains("unknown-rate", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Login_SourceRateLimit_PersistsAcrossApplicationRestart()
    {
        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:AuthRateLimits:TrustClientSourceHeaderWithoutMtls"] = "true",
            [$"OpenParrot:Identity:AuthRateLimits:Policies:{AuthRateLimitPolicies.LoginSource}:BurstLimit"] = "1",
            [$"OpenParrot:Identity:AuthRateLimits:Policies:{AuthRateLimitPolicies.LoginSource}:SustainedLimit"] = "1"
        };
        var source = new string('c', 64);
        await using (var firstFactory = new IdentityApiFactory(_connectionString, extraSettings: settings))
        {
            var firstClient = firstFactory.CreateClient();
            firstClient.DefaultRequestHeaders.Add(AuthRequestSecurity.ClientSourceHeader, source);
            var first = await firstClient.PostAsJsonAsync(
                "/api/identity/auth/login",
                new LoginRequest("restart-rate@example.com", "wrong-password"),
                JsonOptions);
            Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        }

        await using var restartedFactory = new IdentityApiFactory(_connectionString, extraSettings: settings);
        var restartedClient = restartedFactory.CreateClient();
        restartedClient.DefaultRequestHeaders.Add(AuthRequestSecurity.ClientSourceHeader, source);
        var afterRestart = await restartedClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("restart-rate@example.com", "wrong-password"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.TooManyRequests, afterRestart.StatusCode);
    }

    [Fact]
    public async Task Login_UntrustedClientSourceHeader_CannotBypassPeerLimit()
    {
        var settings = new Dictionary<string, string?>
        {
            [$"OpenParrot:Identity:AuthRateLimits:Policies:{AuthRateLimitPolicies.LoginSource}:BurstLimit"] = "1",
            [$"OpenParrot:Identity:AuthRateLimits:Policies:{AuthRateLimitPolicies.LoginSource}:SustainedLimit"] = "1"
        };
        await using var factory = new IdentityApiFactory(_connectionString, extraSettings: settings);
        var firstClient = factory.CreateClient();
        firstClient.DefaultRequestHeaders.Add(AuthRequestSecurity.ClientSourceHeader, new string('a', 64));
        var secondClient = factory.CreateClient();
        secondClient.DefaultRequestHeaders.Add(AuthRequestSecurity.ClientSourceHeader, new string('b', 64));

        var first = await firstClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("untrusted-source@example.com", "wrong-password"),
            JsonOptions);
        var second = await secondClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("untrusted-source@example.com", "wrong-password"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    [Fact]
    public async Task Login_KnownAndUnknownInvalidPasswords_HaveComparableMedianLatency()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();
        await MeasureLoginAsync(client, "admin@openparrot.local");
        await MeasureLoginAsync(client, "unknown-timing@example.com");
        var known = new List<double>();
        var unknown = new List<double>();
        for (var index = 0; index < 5; index++)
        {
            known.Add(await MeasureLoginAsync(client, "admin@openparrot.local"));
            unknown.Add(await MeasureLoginAsync(client, "unknown-timing@example.com"));
        }

        known.Sort();
        unknown.Sort();
        var knownMedian = known[known.Count / 2];
        var unknownMedian = unknown[unknown.Count / 2];
        var allowedDelta = Math.Max(20, Math.Max(knownMedian, unknownMedian) * 0.25);
        Assert.InRange(Math.Abs(knownMedian - unknownMedian), 0, allowedDelta);
    }

    [Fact]
    public async Task AuthInputs_RejectOversizedPasswordsAndBodies()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();
        var tooLongPassword = await client.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", new string('x', 257)),
            JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, tooLongPassword.StatusCode);

        using var oversizedBody = new StringContent(
            JsonSerializer.Serialize(new { email = "admin@openparrot.local", password = new string('x', 20_000) }),
            System.Text.Encoding.UTF8,
            "application/json");
        var oversized = await client.PostAsync("/api/identity/auth/login", oversizedBody);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);

        using var chunkedBody = new ChunkedJsonContent(
            JsonSerializer.Serialize(new { email = "admin@openparrot.local", password = new string('x', 20_000) }));
        var oversizedChunked = await client.PostAsync("/api/identity/auth/login", chunkedBody);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedChunked.StatusCode);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(256)]
    public async Task PasswordPolicy_AcceptsBoundaryLengths(int passwordLength)
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var email = $"password-boundary-{passwordLength}@example.com";
        var password = new string('p', passwordLength);

        var create = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest(email, $"Boundary {passwordLength}", password, UserRole.User),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var login = await factory.CreateClient().PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest(email, password),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task IdentitySecurityCleanup_PrunesExpiredSecurityRows()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        _ = factory.CreateClient();
        var now = DateTimeOffset.UtcNow;
        var resetHash = TokenHasher.Hash($"cleanup-{Guid.NewGuid():N}");
        var partition = AuthRequestSecurity.HashPartition($"cleanup-{Guid.NewGuid():N}");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            db.PasswordResetTokens.Add(new PasswordResetTokenEntity
            {
                TokenHash = resetHash,
                UserId = "cleanup-user",
                IssuedAt = now.AddDays(-3),
                ExpiresAt = now.AddDays(-2)
            });
            db.AuthRateLimitBuckets.Add(new AuthRateLimitBucketEntity
            {
                PolicyName = AuthRateLimitPolicies.LoginSource,
                PartitionHash = partition,
                WindowKind = "burst",
                WindowStartedAt = now.AddHours(-2),
                WindowEndsAt = now.AddHours(-1),
                AttemptCount = 1
            });
            await db.SaveChangesAsync();
        }

        await factory.Services.GetRequiredService<IdentitySecurityCleanupService>().CleanupAsync(CancellationToken.None);

        await using var verificationScope = factory.Services.CreateAsyncScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        Assert.False(await verificationDb.PasswordResetTokens.AnyAsync(token => token.TokenHash == resetHash));
        Assert.False(await verificationDb.AuthRateLimitBuckets.AnyAsync(bucket => bucket.PartitionHash == partition));
    }

    private static async Task<double> MeasureLoginAsync(HttpClient client, string email)
    {
        var stopwatch = Stopwatch.StartNew();
        var response = await client.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest(email, "wrong-password"),
            JsonOptions);
        stopwatch.Stop();
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        return stopwatch.Elapsed.TotalMilliseconds;
    }

    [Fact]
    public async Task PasswordResetRequest_ByEmail_IssuesForKnownEnabledUser_AndHidesUnknownEmail()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var user = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest("self-reset@example.com", "Self Reset", "old-password-123", UserRole.User),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Created, user.StatusCode);
        var userDto = await user.Content.ReadFromJsonAsync<UserDto>(JsonOptions);
        Assert.NotNull(userDto);

        var issue = await internalClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset-requests",
            new PasswordResetRequestRequest("self-reset@example.com"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, issue.StatusCode);
        var reset = await issue.Content.ReadFromJsonAsync<PasswordResetIssueResponse>(JsonOptions);
        Assert.NotNull(reset);
        Assert.Equal(userDto!.UserId, reset!.UserId);
        Assert.Equal("self-reset@example.com", reset.Email);
        Assert.False(string.IsNullOrWhiteSpace(reset.Token));

        var unknown = await internalClient.PostAsJsonAsync(
            "/api/identity/auth/password-reset-requests",
            new PasswordResetRequestRequest("unknown@example.com"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.NoContent, unknown.StatusCode);
    }

    [Fact]
    public async Task PasswordResetRequest_ByEmail_RequiresInternalAuthorization()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/identity/auth/password-reset-requests",
            new PasswordResetRequestRequest("admin@openparrot.local"),
            JsonOptions);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task UserManagement_RejectsRemovingLastEnabledAdmin()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var usersResponse = await internalClient.GetAsync("/api/identity/users");
        Assert.Equal(HttpStatusCode.OK, usersResponse.StatusCode);
        var users = await usersResponse.Content.ReadFromJsonAsync<IReadOnlyList<UserDto>>(JsonOptions);
        var admin = Assert.Single(users!, user => user.Role == UserRole.Admin && !user.Disabled);

        var demote = await internalClient.PatchAsJsonAsync(
            $"/api/identity/users/{admin.UserId}",
            new UpdateUserRequest(Role: UserRole.User),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, demote.StatusCode);

        var disable = await internalClient.PatchAsJsonAsync(
            $"/api/identity/users/{admin.UserId}",
            new UpdateUserRequest(Disabled: true),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, disable.StatusCode);

        var delete = await internalClient.DeleteAsync($"/api/identity/users/{admin.UserId}");
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("role")]
    [InlineData("disable")]
    [InlineData("delete")]
    public async Task SecuritySensitiveAccountChanges_RevokeRefreshSessions(string mutation)
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");
        var email = $"{mutation}-session@example.com";
        var created = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest(email, $"{mutation} user", "old-password-123", UserRole.User),
            JsonOptions);
        var user = await created.Content.ReadFromJsonAsync<UserDto>(JsonOptions);
        Assert.NotNull(user);

        var publicClient = factory.CreateClient();
        var login = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest(email, "old-password-123", mutation),
            JsonOptions);
        var tokens = await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(tokens);

        HttpResponseMessage changed = mutation switch
        {
            "password" => await internalClient.PostAsJsonAsync(
                $"/api/identity/users/{user!.UserId}/password",
                new ChangePasswordRequest("new-password-456"),
                JsonOptions),
            "role" => await internalClient.PatchAsJsonAsync(
                $"/api/identity/users/{user!.UserId}",
                new UpdateUserRequest(Role: UserRole.Admin),
                JsonOptions),
            "disable" => await internalClient.PatchAsJsonAsync(
                $"/api/identity/users/{user!.UserId}",
                new UpdateUserRequest(Disabled: true),
                JsonOptions),
            "delete" => await internalClient.DeleteAsync($"/api/identity/users/{user!.UserId}"),
            _ => throw new InvalidOperationException($"Unknown mutation '{mutation}'.")
        };
        Assert.True(changed.IsSuccessStatusCode);

        var refresh = await publicClient.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(tokens!.RefreshToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
    }

    [Fact]
    public void InvalidSessionPolicy_FailsApplicationStartup()
    {
        using var factory = new IdentityApiFactory(_connectionString, extraSettings: new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:SessionPolicies:Admin:AccessTokenLifetimeSeconds"] = "3601",
            ["OpenParrot:Identity:SessionPolicies:Admin:IdleTimeoutSeconds"] = "3600"
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("access <= idle <= absolute", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForgedBearerToken_IsRejected()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-jwt");
        var whoami = await client.GetAsync("/api/identity/whoami");
        Assert.Equal(HttpStatusCode.Unauthorized, whoami.StatusCode);
    }

    [Fact]
    public async Task SessionInventory_Lists_OwnActiveSessions()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();

        var login = await client.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", "changeme-on-first-login", "admin-laptop"),
            JsonOptions);
        var tokens = await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(tokens);
        Assert.False(string.IsNullOrWhiteSpace(tokens!.SessionId));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        var sessionsResponse = await client.GetAsync("/api/identity/auth/sessions");
        Assert.Equal(HttpStatusCode.OK, sessionsResponse.StatusCode);

        var sessions = await sessionsResponse.Content.ReadFromJsonAsync<IReadOnlyList<RefreshTokenSessionRecord>>(JsonOptions);
        Assert.NotNull(sessions);
        var session = Assert.Single(sessions!);
        Assert.Equal(tokens.SessionId, session.SessionId);
        Assert.Equal("admin-laptop", session.DeviceName);
        Assert.True(session.Active);
    }

    [Fact]
    public async Task RefreshToken_RotatesAndRevokesOld()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();

        var login = await client.PostAsJsonAsync("/api/identity/auth/login", new LoginRequest("admin@openparrot.local", "changeme-on-first-login"), JsonOptions);
        var tokens = await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(tokens);

        var refreshed = await client.PostAsJsonAsync("/api/identity/auth/refresh", new RefreshTokenRequest(tokens!.RefreshToken), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = await refreshed.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotEqual(tokens.RefreshToken, rotated!.RefreshToken);

        // Old refresh token is now revoked.
        var replay = await client.PostAsJsonAsync("/api/identity/auth/refresh", new RefreshTokenRequest(tokens.RefreshToken), JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }

    [Fact]
    public async Task RefreshToken_Replay_Revokes_FullSessionFamily()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();

        var login = await client.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", "changeme-on-first-login", "admin-phone"),
            JsonOptions);
        var initial = await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(initial);

        var refreshed = await client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(initial!.RefreshToken, "admin-phone"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = await refreshed.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(rotated);
        Assert.Equal(initial.SessionId, rotated!.SessionId);

        var replay = await client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(initial.RefreshToken, "replay-device"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        var rotatedAfterReplay = await client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(rotated.RefreshToken, "admin-phone"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, rotatedAfterReplay.StatusCode);

        var whoamiClient = factory.CreateClient();
        whoamiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rotated.AccessToken);
        var sessionsResponse = await whoamiClient.GetAsync("/api/identity/auth/sessions?includeRevoked=true");
        Assert.Equal(HttpStatusCode.OK, sessionsResponse.StatusCode);
        var sessions = await sessionsResponse.Content.ReadFromJsonAsync<IReadOnlyList<RefreshTokenSessionRecord>>(JsonOptions);
        Assert.NotNull(sessions);
        var session = Assert.Single(sessions!);
        Assert.False(session.Active);
        Assert.Equal("ReplayDetected", session.RevocationReason);
        Assert.NotNull(session.ReplayDetectedAt);
    }

    [Fact]
    public async Task User_Can_Revoke_One_Of_Its_Own_Sessions()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var firstClient = factory.CreateClient();
        var secondClient = factory.CreateClient();

        var firstLogin = await firstClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", "changeme-on-first-login", "mobile-app"),
            JsonOptions);
        var firstTokens = await firstLogin.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(firstTokens);

        var secondLogin = await secondClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", "changeme-on-first-login", "tablet"),
            JsonOptions);
        var secondTokens = await secondLogin.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(secondTokens);

        firstClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", firstTokens!.AccessToken);
        var revokeResponse = await firstClient.DeleteAsync($"/api/identity/auth/sessions/{Uri.EscapeDataString(secondTokens!.SessionId!)}");
        Assert.Equal(HttpStatusCode.NoContent, revokeResponse.StatusCode);

        var revokedRefresh = await secondClient.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(secondTokens.RefreshToken, "tablet"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedRefresh.StatusCode);

        var stillActiveRefresh = await firstClient.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(firstTokens.RefreshToken, "mobile-app"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, stillActiveRefresh.StatusCode);
    }

    [Fact]
    public async Task Admin_Can_List_And_Revoke_User_Sessions()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var internalClient = factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add(OpenParrotSecurity.ApiKeyHeader, "unit-test-internal-api-key-6c8a1e4f9b2d7530");

        var createUser = await internalClient.PostAsJsonAsync(
            "/api/identity/users",
            new CreateUserRequest("charlie@example.com", "Charlie", "charlie-password-123", UserRole.User),
            JsonOptions);
        var user = await createUser.Content.ReadFromJsonAsync<UserDto>(JsonOptions);
        Assert.NotNull(user);

        var loginClient = factory.CreateClient();
        var login = await loginClient.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("charlie@example.com", "charlie-password-123", "charlie-mac"),
            JsonOptions);
        var tokens = await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(tokens);

        var listResponse = await internalClient.GetAsync($"/api/identity/users/{Uri.EscapeDataString(user!.UserId)}/sessions");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var sessions = await listResponse.Content.ReadFromJsonAsync<IReadOnlyList<RefreshTokenSessionRecord>>(JsonOptions);
        Assert.NotNull(sessions);
        var session = Assert.Single(sessions!);
        Assert.Equal(tokens!.SessionId, session.SessionId);

        var revokeAllResponse = await internalClient.DeleteAsync($"/api/identity/users/{Uri.EscapeDataString(user.UserId)}/sessions");
        Assert.Equal(HttpStatusCode.OK, revokeAllResponse.StatusCode);

        var refreshAfterAdminRevoke = await loginClient.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(tokens.RefreshToken, "charlie-mac"),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, refreshAfterAdminRevoke.StatusCode);
    }

    [Fact]
    public async Task SessionPolicy_EnforcesIdleAndAbsoluteDeadlines()
    {
        var instant = DateTimeOffset.UtcNow;
        var clock = new MutableTimeProvider(new DateTimeOffset(instant.UtcTicks - instant.UtcTicks % 10 + 1, TimeSpan.Zero));
        var settings = new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:SessionPolicies:Admin:AccessTokenLifetimeSeconds"] = "900",
            ["OpenParrot:Identity:SessionPolicies:Admin:IdleTimeoutSeconds"] = "3600",
            ["OpenParrot:Identity:SessionPolicies:Admin:AbsoluteLifetimeSeconds"] = "7200"
        };
        await using var factory = new IdentityApiFactory(_connectionString, timeProvider: clock, extraSettings: settings);
        var client = factory.CreateClient();

        var idleLogin = await client.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", "changeme-on-first-login", "idle-test"),
            JsonOptions);
        var idleTokens = await idleLogin.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(idleTokens);

        clock.Advance(TimeSpan.FromMinutes(61));
        var idleExpired = await client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(idleTokens!.RefreshToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, idleExpired.StatusCode);

        var absoluteLogin = await client.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", "changeme-on-first-login", "absolute-test"),
            JsonOptions);
        var current = await absoluteLogin.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(current);
        var absoluteDeadline = current!.AbsoluteSessionExpiresAt;

        clock.Advance(TimeSpan.FromMinutes(50));
        var firstRefresh = await client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(current.RefreshToken),
            JsonOptions);
        current = await firstRefresh.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(current);
        Assert.Equal(absoluteDeadline, current!.AbsoluteSessionExpiresAt);

        clock.Advance(TimeSpan.FromMinutes(50));
        var secondRefresh = await client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(current.RefreshToken),
            JsonOptions);
        current = await secondRefresh.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(current);
        Assert.Equal(absoluteDeadline, current!.RefreshTokenExpiresAt);

        clock.Advance(TimeSpan.FromMinutes(21));
        var absoluteExpired = await client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(current.RefreshToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, absoluteExpired.StatusCode);
    }

    [Fact]
    public async Task LogoutByRefreshToken_RevokesOnlyTheOwningSession()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();
        var first = await client.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", "changeme-on-first-login", "first"),
            JsonOptions);
        var firstTokens = await first.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        var second = await client.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", "changeme-on-first-login", "second"),
            JsonOptions);
        var secondTokens = await second.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(firstTokens);
        Assert.NotNull(secondTokens);

        var logout = await client.PostAsJsonAsync(
            "/api/identity/auth/logout",
            new LogoutRequest(firstTokens!.RefreshToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

        var firstRefresh = await client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(firstTokens.RefreshToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, firstRefresh.StatusCode);
        var secondRefresh = await client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(secondTokens!.RefreshToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, secondRefresh.StatusCode);
    }

    [Fact]
    public async Task ConcurrentRefresh_AllowsOnlyOneReplacementToken()
    {
        await using var factory = new IdentityApiFactory(_connectionString);
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync(
            "/api/identity/auth/login",
            new LoginRequest("admin@openparrot.local", "changeme-on-first-login", "concurrent"),
            JsonOptions);
        var tokens = await login.Content.ReadFromJsonAsync<AuthTokenResponse>(JsonOptions);
        Assert.NotNull(tokens);

        var first = client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(tokens!.RefreshToken),
            JsonOptions);
        var second = client.PostAsJsonAsync(
            "/api/identity/auth/refresh",
            new RefreshTokenRequest(tokens.RefreshToken),
            JsonOptions);
        var responses = await Task.WhenAll(first, second);

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Unauthorized);
    }

    private sealed class IdentityApiFactory(
        string connectionString,
        string environment = "Development",
        bool? allowLegacyInternalApiKey = null,
        TimeProvider? timeProvider = null,
        IReadOnlyDictionary<string, string?>? extraSettings = null) : WebApplicationFactory<OpenParrot.Identity.Data.IdentityDbContext>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            foreach (var (key, value) in P2PolicyTestValues.ExamplePolicySettings())
                builder.UseSetting(key, value);
            builder.UseSetting("OpenParrot:IdentityConnectionString", connectionString);
            builder.UseSetting("OpenParrot:Security:InternalApiKey", "unit-test-internal-api-key-6c8a1e4f9b2d7530");
            builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", "true");
            // The direct test host exercises the client-facing contract normally exposed through Connect.
            builder.UseSetting("OpenParrot:Security:InternalMesh:ServiceName", OpenParrotServicePrincipals.Connect);
            builder.UseSetting("OpenParrot:Security:InternalScopes", string.Join(',',
                OpenParrotSecurity.ScopeIdentityRead,
                OpenParrotSecurity.ScopeIdentityWrite));
            if (allowLegacyInternalApiKey is not null)
            {
                builder.UseSetting("OpenParrot:Security:AllowLegacyInternalApiKey", allowLegacyInternalApiKey.Value.ToString());
            }
            TestJwtKeys.Configure(builder);
            builder.UseSetting("OpenParrot:Identity:Jwt:Issuer", "openparrot.identity");
            builder.UseSetting("OpenParrot:Identity:Bootstrap:AdminEmail", "admin@openparrot.local");
            builder.UseSetting("OpenParrot:Identity:Bootstrap:AdminPassword", "changeme-on-first-login");
            builder.UseSetting("OpenParrot:Identity:Bootstrap:AdminDisplayName", "Administrator");
            foreach (var policyName in new[]
                     {
                         AuthRateLimitPolicies.LoginSource,
                         AuthRateLimitPolicies.LoginSourceAccount,
                         AuthRateLimitPolicies.PasswordResetRequestSource,
                         AuthRateLimitPolicies.PasswordResetRequestAccount,
                         AuthRateLimitPolicies.PasswordResetRedeemSource,
                         AuthRateLimitPolicies.PasswordResetRedeemToken
                     })
            {
                builder.UseSetting($"OpenParrot:Identity:AuthRateLimits:Policies:{policyName}:BurstLimit", "10000");
                builder.UseSetting($"OpenParrot:Identity:AuthRateLimits:Policies:{policyName}:SustainedLimit", "10000");
            }
            if (extraSettings is not null)
            {
                foreach (var (key, value) in extraSettings)
                {
                    builder.UseSetting(key, value);
                }
            }
            if (timeProvider is not null)
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(timeProvider);
                });
            }
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration)
        {
            _now = _now.Add(duration);
        }
    }

    private sealed class ChunkedJsonContent(string json) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            await stream.WriteAsync(bytes);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

}
