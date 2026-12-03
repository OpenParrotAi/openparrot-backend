using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenParrot.Identity.Data;
using OpenParrot.Identity.Services;
using OpenParrot.Shared.Contracts;
using OpenParrot.Shared.Security;
using Xunit;

namespace OpenParrot.Tests;

[Collection("postgres")]
public sealed class IdentityPersonalVaultProvisioningTests(PostgresFixture postgres)
{
    [Fact]
    public void ProvisioningPolicy_UsesDocumentedDefaults_AndRejectsInconsistentBounds()
    {
        var configuration = CreateConfiguration();
        var options = IdentitySecurityPolicyOptions.Load(configuration).PersonalVaultProvisioning;

        Assert.Equal(5, options.PollIntervalSeconds);
        Assert.Equal(5, options.RetryBaseSeconds);
        Assert.Equal(300, options.RetryMaximumSeconds);
        Assert.Equal(30, options.RequestTimeoutSeconds);
        Assert.Equal(60, options.LeaseSeconds);
        Assert.Equal(25, options.BatchSize);

        Assert.Throws<InvalidOperationException>(() => IdentitySecurityPolicyOptions.Load(
            CreateConfiguration(new Dictionary<string, string?>
            {
                ["OpenParrot:Identity:PersonalVaultProvisioning:RetryBaseSeconds"] = "301"
            })));
        Assert.Throws<InvalidOperationException>(() => IdentitySecurityPolicyOptions.Load(
            CreateConfiguration(new Dictionary<string, string?>
            {
                ["OpenParrot:Identity:PersonalVaultProvisioning:LeaseSeconds"] = "30"
            })));
    }

    [Fact]
    public async Task SavingNewUsers_CreatesOneJobEach_AndRollsBackJobsWhenTheUserSaveFails()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_personal_vault_atomic");
        var createdAt = WholeSecondUtcNow();

        await using (var db = CreateDb(connectionString))
        {
            var user = CreateUser("user-success", "success@example.test", createdAt);
            db.Users.Add(user);
            await db.SaveChangesAsync();

            user.DisplayName = "Updated";
            await db.SaveChangesAsync();
        }

        await using (var verification = CreateDb(connectionString))
        {
            var job = Assert.Single(await verification.PersonalVaultProvisioningJobs
                .AsNoTracking()
                .Where(candidate => candidate.UserId == "user-success")
                .ToListAsync());
            Assert.True(Guid.TryParseExact(job.WorkspaceId, "D", out _));
            Assert.Equal(createdAt, job.CreatedAt);
            Assert.Equal(createdAt, job.NextAttemptAt);
        }

        await using (var failing = CreateDb(connectionString))
        {
            failing.Users.AddRange(
                CreateUser("user-rollback-a", "duplicate@example.test", createdAt),
                CreateUser("user-rollback-b", "duplicate@example.test", createdAt));
            await Assert.ThrowsAsync<DbUpdateException>(() => failing.SaveChangesAsync());
        }

        await using (var verification = CreateDb(connectionString))
        {
            Assert.False(await verification.Users.AnyAsync(user => user.UserId.StartsWith("user-rollback")));
            Assert.False(await verification.PersonalVaultProvisioningJobs
                .AnyAsync(job => job.UserId.StartsWith("user-rollback")));
        }
    }

    [Fact]
    public async Task UserStore_RejectedValidationAndDuplicateEmail_CreateNoJobs()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_personal_vault_rejected_create");
        var now = WholeSecondUtcNow();
        await AddUserAndGetReservedWorkspaceAsync(
            connectionString,
            "existing-user",
            "existing@example.test",
            now);
        var configuration = CreateConfiguration();
        var policy = IdentitySecurityPolicyOptions.Load(configuration);

        await using (var db = CreateDb(connectionString))
        using (var issuer = new JwtTokenIssuer(configuration))
        {
            var tokens = new TokenService(
                db,
                configuration,
                issuer,
                SessionPolicyOptions.Load(configuration),
                policy,
                new MutableTimeProvider(now));
            var store = new UserStore(db, new PasswordHasher(), tokens);

            await Assert.ThrowsAsync<ArgumentException>(() => store.CreateAsync(
                new CreateUserRequest(string.Empty, "Invalid", "valid-password-123", UserRole.User),
                CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync(
                new CreateUserRequest("existing@example.test", "Duplicate", "valid-password-123", UserRole.Admin),
                CancellationToken.None));
        }

        await using var verification = CreateDb(connectionString);
        Assert.Single(await verification.Users.AsNoTracking().ToListAsync());
        Assert.Single(await verification.PersonalVaultProvisioningJobs.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task BootstrapAdmin_ReceivesExactlyOneProvisioningJob()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_personal_vault_bootstrap");
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Bootstrap:AdminEmail"] = "bootstrap@example.test",
            ["OpenParrot:Identity:Bootstrap:AdminPassword"] = "bootstrap-password-123",
            ["OpenParrot:Identity:Bootstrap:AdminDisplayName"] = "Bootstrap Admin"
        });
        await using var provider = CreateDbProvider(connectionString, configuration, addPasswordHasher: true);

        await AdminSeeder.SeedAsync(provider);
        await AdminSeeder.SeedAsync(provider);

        await using var db = CreateDb(connectionString);
        var admin = Assert.Single(await db.Users.AsNoTracking().ToListAsync());
        Assert.Equal(UserRole.Admin.ToString(), admin.Role);
        var job = Assert.Single(await db.PersonalVaultProvisioningJobs.AsNoTracking().ToListAsync());
        Assert.Equal(admin.UserId, job.UserId);
        Assert.True(Guid.TryParseExact(job.WorkspaceId, "D", out _));
    }

    [Fact]
    public async Task Worker_PreservesExistingEffectiveVault_CleansUnusedReservation_AndCompletesJob()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_personal_vault_success");
        var now = WholeSecondUtcNow();
        var reservedWorkspaceId = await AddUserAndGetReservedWorkspaceAsync(
            connectionString,
            "user-worker-success",
            "worker-success@example.test",
            now);
        var existingWorkspaceId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        var configuration = CreateConfiguration();
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        var handler = new ProvisioningHandler(
            "user-worker-success",
            existingWorkspaceId,
            now);
        await using var provider = CreateDbProvider(connectionString, configuration);
        using var issuer = new JwtTokenIssuer(configuration);
        var worker = new PersonalVaultProvisioningWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(handler),
            issuer,
            configuration,
            policy,
            new MutableTimeProvider(now),
            NullLogger<PersonalVaultProvisioningWorker>.Instance);

        Assert.Equal(1, await worker.ProcessBatchAsync(CancellationToken.None));
        Assert.Equal(0, await worker.ProcessBatchAsync(CancellationToken.None));

        await using (var db = CreateDb(connectionString))
        {
            Assert.False(await db.PersonalVaultProvisioningJobs.AnyAsync());
        }

        Assert.Collection(
            handler.Requests,
            request => AssertRequest(request, HttpMethod.Put, "workspace", $"/api/internal/users/user-worker-success/workspaces/{reservedWorkspaceId:D}"),
            request => AssertRequest(request, HttpMethod.Put, "settings", "/api/internal/users/user-worker-success/personal-vault"),
            request => AssertRequest(request, HttpMethod.Delete, "workspace", $"/api/internal/users/user-worker-success/workspaces/{reservedWorkspaceId:D}"));
        Assert.Contains(reservedWorkspaceId.ToString("D"), handler.Requests[1].Body, StringComparison.Ordinal);
        AssertIdentityServiceTokens(handler.Requests, configuration);
    }

    [Fact]
    public async Task ConcurrentWorkers_AtomicallyClaimAJobOnce()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_personal_vault_atomic_claim");
        var now = WholeSecondUtcNow();
        var reservedWorkspaceId = await AddUserAndGetReservedWorkspaceAsync(
            connectionString,
            "user-atomic-claim",
            "atomic-claim@example.test",
            now);
        var configuration = CreateConfiguration();
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        var handler = new ProvisioningHandler("user-atomic-claim", reservedWorkspaceId, now);
        await using var provider = CreateDbProvider(connectionString, configuration);
        using var issuer = new JwtTokenIssuer(configuration);

        PersonalVaultProvisioningWorker CreateWorker() => new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(handler),
            issuer,
            configuration,
            policy,
            new MutableTimeProvider(now),
            NullLogger<PersonalVaultProvisioningWorker>.Instance);

        var results = await Task.WhenAll(
            CreateWorker().ProcessBatchAsync(CancellationToken.None),
            CreateWorker().ProcessBatchAsync(CancellationToken.None));

        Assert.Equal(1, results.Sum());
        Assert.Single(handler.Requests, request => request.Host == "workspace");
        Assert.Single(handler.Requests, request => request.Host == "settings");
        await using var verification = CreateDb(connectionString);
        Assert.False(await verification.PersonalVaultProvisioningJobs.AnyAsync());
    }

    [Fact]
    public async Task Worker_RetainsAndBacksOffJobAfterWorkspaceFailure_ThenRetriesSuccessfully()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_personal_vault_retry");
        var now = WholeSecondUtcNow();
        var reservedWorkspaceId = await AddUserAndGetReservedWorkspaceAsync(
            connectionString,
            "user-worker-retry",
            "worker-retry@example.test",
            now);
        var configuration = CreateConfiguration();
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        var clock = new MutableTimeProvider(now);
        var handler = new ProvisioningHandler(
            "user-worker-retry",
            reservedWorkspaceId,
            now,
            failFirstWorkspacePut: true);
        await using var provider = CreateDbProvider(connectionString, configuration);
        using var issuer = new JwtTokenIssuer(configuration);
        var worker = new PersonalVaultProvisioningWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(handler),
            issuer,
            configuration,
            policy,
            clock,
            NullLogger<PersonalVaultProvisioningWorker>.Instance);

        Assert.Equal(1, await worker.ProcessBatchAsync(CancellationToken.None));
        await using (var failed = CreateDb(connectionString))
        {
            var job = await failed.PersonalVaultProvisioningJobs.AsNoTracking().SingleAsync();
            Assert.Equal(1, job.AttemptCount);
            Assert.Equal("workspace_stage_failed", job.LastErrorCode);
            Assert.Equal(now.AddSeconds(policy.PersonalVaultProvisioning.RetryBaseSeconds), job.NextAttemptAt);
            Assert.Null(job.LeaseId);
            Assert.Null(job.LeaseExpiresAt);
        }

        Assert.Equal(0, await worker.ProcessBatchAsync(CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(policy.PersonalVaultProvisioning.RetryBaseSeconds));
        Assert.Equal(1, await worker.ProcessBatchAsync(CancellationToken.None));

        await using (var completed = CreateDb(connectionString))
        {
            Assert.False(await completed.PersonalVaultProvisioningJobs.AnyAsync());
        }
        Assert.Equal(2, handler.Requests.Count(request => request.Host == "workspace"));
        Assert.Single(handler.Requests, request => request.Host == "settings");
        AssertIdentityServiceTokens(handler.Requests, configuration);
    }

    [Fact]
    public async Task Worker_RetainsAndRetriesJobAfterSettingsFailure()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_personal_vault_settings_retry");
        var now = WholeSecondUtcNow();
        var reservedWorkspaceId = await AddUserAndGetReservedWorkspaceAsync(
            connectionString,
            "user-settings-retry",
            "settings-retry@example.test",
            now);
        var configuration = CreateConfiguration();
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        var clock = new MutableTimeProvider(now);
        var handler = new ProvisioningHandler(
            "user-settings-retry",
            reservedWorkspaceId,
            now,
            failFirstSettingsPut: true);
        await using var provider = CreateDbProvider(connectionString, configuration);
        using var issuer = new JwtTokenIssuer(configuration);
        var worker = new PersonalVaultProvisioningWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(handler),
            issuer,
            configuration,
            policy,
            clock,
            NullLogger<PersonalVaultProvisioningWorker>.Instance);

        Assert.Equal(1, await worker.ProcessBatchAsync(CancellationToken.None));
        await using (var failed = CreateDb(connectionString))
        {
            var job = await failed.PersonalVaultProvisioningJobs.AsNoTracking().SingleAsync();
            Assert.Equal(1, job.AttemptCount);
            Assert.Equal("settings_publish_failed", job.LastErrorCode);
            Assert.Equal(now.AddSeconds(policy.PersonalVaultProvisioning.RetryBaseSeconds), job.NextAttemptAt);
        }

        clock.Advance(TimeSpan.FromSeconds(policy.PersonalVaultProvisioning.RetryBaseSeconds));
        Assert.Equal(1, await worker.ProcessBatchAsync(CancellationToken.None));

        await using var completed = CreateDb(connectionString);
        Assert.False(await completed.PersonalVaultProvisioningJobs.AnyAsync());
        Assert.Equal(2, handler.Requests.Count(request => request.Host == "workspace"));
        Assert.Equal(2, handler.Requests.Count(request => request.Host == "settings"));
    }

    [Fact]
    public async Task Erasure_CancelsUnclaimedProvisioningJob_InTheErasureTransaction()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_personal_vault_erasure_cancel");
        var now = WholeSecondUtcNow();
        await AddUserAndGetReservedWorkspaceAsync(
            connectionString,
            "user-erasure-cancel",
            "erasure-cancel@example.test",
            now);
        var configuration = CreateConfiguration();
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        var clock = new MutableTimeProvider(now);

        await using (var db = CreateDb(connectionString))
        using (var issuer = new JwtTokenIssuer(configuration))
        {
            var tokens = new TokenService(
                db,
                configuration,
                issuer,
                SessionPolicyOptions.Load(configuration),
                policy,
                clock);
            var erasure = new UserErasureService(db, tokens, policy, clock);

            var response = await erasure.RequestAsync("user-erasure-cancel", CancellationToken.None);
            Assert.NotNull(response);
        }

        await using var verification = CreateDb(connectionString);
        Assert.False(await verification.PersonalVaultProvisioningJobs.AnyAsync());
        Assert.True((await verification.Users.AsNoTracking().SingleAsync()).Disabled);
        var job = await verification.UserErasureJobs.AsNoTracking().SingleAsync();
        Assert.Equal("pending", job.Status);
        Assert.Equal("user-erasure-cancel", job.UserId);
    }

    [Fact]
    public async Task ErasureWorker_WaitsForActiveProvisioningLease_BeforeDownstreamCleanup()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_personal_vault_erasure_wait");
        var now = WholeSecondUtcNow();
        await AddUserAndGetReservedWorkspaceAsync(
            connectionString,
            "user-erasure-wait",
            "erasure-wait@example.test",
            now);
        var leaseExpiresAt = now.AddSeconds(30);
        await using (var db = CreateDb(connectionString))
        {
            var provisioning = await db.PersonalVaultProvisioningJobs.SingleAsync();
            provisioning.LeaseId = "active-provisioning-lease";
            provisioning.LeaseExpiresAt = leaseExpiresAt;
            await db.SaveChangesAsync();
        }

        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Erasure:RetryIntervalSeconds"] = "1"
        });
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        var clock = new MutableTimeProvider(now);
        await using var provider = CreateDbProvider(connectionString, configuration);
        using var issuer = new JwtTokenIssuer(configuration);

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var tokens = new TokenService(
                db,
                configuration,
                issuer,
                SessionPolicyOptions.Load(configuration),
                policy,
                clock);
            var erasure = new UserErasureService(db, tokens, policy, clock);
            Assert.NotNull(await erasure.RequestAsync("user-erasure-wait", CancellationToken.None));
        }

        var handler = new ErasureHandler();
        using var worker = new UserErasureWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(handler),
            issuer,
            configuration,
            policy,
            clock,
            NullLogger<UserErasureWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(async () =>
            {
                await using var db = CreateDb(connectionString);
                var erasure = await db.UserErasureJobs.AsNoTracking().SingleAsync();
                return erasure.NextAttemptAt == leaseExpiresAt;
            });
            Assert.Empty(handler.Requests);

            clock.Advance(leaseExpiresAt - now + TimeSpan.FromSeconds(1));
            await WaitUntilAsync(async () =>
            {
                await using var db = CreateDb(connectionString);
                return await db.UserErasureJobs.AsNoTracking().AnyAsync(job => job.Status == "completed");
            }, TimeSpan.FromSeconds(10));
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StopAsync(stop.Token);
        }

        Assert.Equal(8, handler.Requests.Count);
        AssertIdentityServiceTokens(handler.Requests, configuration);
        await using var verification = CreateDb(connectionString);
        Assert.False(await verification.Users.AnyAsync());
        Assert.False(await verification.PersonalVaultProvisioningJobs.AnyAsync());
        var completedJob = await verification.UserErasureJobs.AsNoTracking().SingleAsync();
        Assert.Equal("completed", completedJob.Status);
        Assert.Null(completedJob.UserId);
    }

    private async Task<string> CreateMigratedDatabaseAsync(string label)
    {
        var connectionString = await postgres.CreateDatabaseConnectionStringAsync(label);
        await using var db = CreateDb(connectionString);
        await db.Database.MigrateAsync();
        return connectionString;
    }

    private static IdentityDbContext CreateDb(string connectionString) => new(
        new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(connectionString)
            .Options);

    private static ServiceProvider CreateDbProvider(
        string connectionString,
        IConfiguration configuration,
        bool addPasswordHasher = false)
    {
        var services = new ServiceCollection()
            .AddSingleton(configuration)
            .AddDbContext<IdentityDbContext>(options => options.UseNpgsql(connectionString));
        if (addPasswordHasher) services.AddSingleton<PasswordHasher>();
        return services.BuildServiceProvider();
    }

    private static IConfiguration CreateConfiguration(IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var values = P2PolicyTestValues.ExamplePolicySettings()
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        values["OpenParrot:Identity:Jwt:Issuer"] = OpenParrotJwt.DefaultIssuer;
        values["OpenParrot:SessionBaseUrl"] = "http://session";
        values["OpenParrot:SettingsBaseUrl"] = "http://settings";
        values["OpenParrot:RouteBaseUrl"] = "http://route";
        values["OpenParrot:WorkspaceBaseUrl"] = "http://workspace";
        values["OpenParrot:ConnectBaseUrl"] = "http://connect";
        if (overrides is not null)
        {
            foreach (var (key, value) in overrides) values[key] = value;
        }
        return TestJwtKeys.WithKeys(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    private static UserEntity CreateUser(
        string userId,
        string email,
        DateTimeOffset createdAt,
        UserRole role = UserRole.User) => new()
    {
        UserId = userId,
        Email = email,
        DisplayName = userId,
        PasswordHash = "test-password-hash",
        Role = role.ToString(),
        CreatedAt = createdAt,
        UpdatedAt = createdAt
    };

    private static async Task<Guid> AddUserAndGetReservedWorkspaceAsync(
        string connectionString,
        string userId,
        string email,
        DateTimeOffset createdAt)
    {
        await using var db = CreateDb(connectionString);
        db.Users.Add(CreateUser(userId, email, createdAt));
        await db.SaveChangesAsync();
        var job = await db.PersonalVaultProvisioningJobs.AsNoTracking().SingleAsync();
        return Guid.ParseExact(job.WorkspaceId, "D");
    }

    private static void AssertRequest(
        RecordedRequest request,
        HttpMethod method,
        string host,
        string path)
    {
        Assert.Equal(method, request.Method);
        Assert.Equal(host, request.Host);
        Assert.Equal(path, request.Path);
    }

    private static void AssertIdentityServiceTokens(
        IEnumerable<RecordedRequest> requests,
        IConfiguration configuration)
    {
        foreach (var request in requests)
        {
            var expectedAudience = request.Host switch
            {
                "session" => OpenParrotServicePrincipals.Session,
                "settings" => OpenParrotServicePrincipals.Settings,
                "route" => OpenParrotServicePrincipals.Route,
                "workspace" => OpenParrotServicePrincipals.Workspace,
                "connect" => OpenParrotServicePrincipals.Connect,
                _ => throw new Xunit.Sdk.XunitException($"Unexpected downstream host '{request.Host}'.")
            };
            var expectedScope = request.Host switch
            {
                "session" => OpenParrotSecurity.ScopeSessionsWrite,
                "settings" => OpenParrotSecurity.ScopeSettingsWrite,
                "route" => OpenParrotSecurity.ScopeRouteWrite,
                "workspace" => OpenParrotCapabilities.WorkspaceStorageWrite,
                "connect" => OpenParrotCapabilities.UserAttachmentsErase,
                _ => throw new Xunit.Sdk.XunitException($"Unexpected downstream host '{request.Host}'.")
            };

            Assert.NotNull(request.BearerToken);
            Assert.True(OpenParrotJwt.TryValidateService(
                request.BearerToken!,
                configuration,
                expectedAudience,
                out var principal));
            Assert.NotNull(principal);
            Assert.Equal(
                OpenParrotServicePrincipals.Identity,
                principal!.FindFirst(OpenParrotJwt.ClaimPrincipal)?.Value);
            Assert.Equal(expectedScope, principal.FindFirst(OpenParrotJwt.ClaimScopes)?.Value);
        }
    }

    private static async Task WaitUntilAsync(
        Func<Task<bool>> predicate,
        TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < limit)
        {
            if (await predicate()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Condition was not met within {limit}.");
    }

    private static DateTimeOffset WholeSecondUtcNow() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Host,
        string Path,
        string Body,
        string? BearerToken);

    private sealed class StaticHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ProvisioningHandler(
        string userId,
        Guid effectiveWorkspaceId,
        DateTimeOffset now,
        bool failFirstWorkspacePut = false,
        bool failFirstSettingsPut = false) : HttpMessageHandler
    {
        private int _workspacePutCount;
        private int _settingsPutCount;
        private readonly ConcurrentQueue<RecordedRequest> _requests = new();

        public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            _requests.Enqueue(new RecordedRequest(
                request.Method,
                request.RequestUri!.Host,
                request.RequestUri.AbsolutePath,
                body,
                request.Headers.Authorization?.Parameter));

            if (request.RequestUri.Host == "workspace")
            {
                if (request.Method == HttpMethod.Put
                    && failFirstWorkspacePut
                    && Interlocked.Increment(ref _workspacePutCount) == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.RequestUri.Host == "settings")
            {
                if (failFirstSettingsPut && Interlocked.Increment(ref _settingsPutCount) == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new UserWorkspaceProfile(
                        userId,
                        effectiveWorkspaceId.ToString("D"),
                        "Personal Vault",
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
                        UpdatedAt: now))
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class ErasureHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<RecordedRequest> _requests = new();

        public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            _requests.Enqueue(new RecordedRequest(
                request.Method,
                request.RequestUri!.Host,
                request.RequestUri.AbsolutePath,
                body,
                request.Headers.Authorization?.Parameter));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new UserErasureDispatchResponse(true))
            };
        }
    }
}
