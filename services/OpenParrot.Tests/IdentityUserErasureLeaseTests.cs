using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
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
public sealed class IdentityUserErasureLeaseTests(PostgresFixture postgres)
{
    [Fact]
    public async Task ConcurrentErasureRequests_ReturnTheSameDurableJob()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_erasure_request_race");
        var now = WholeSecondUtcNow();
        var configuration = CreateConfiguration();
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        await AddUserAsync(connectionString, "request-race-user", now);

        async Task<UserErasureJobResponse?> RequestAsync()
        {
            await using var db = CreateDb(connectionString);
            using var issuer = new JwtTokenIssuer(configuration);
            var tokens = new TokenService(
                db,
                configuration,
                issuer,
                SessionPolicyOptions.Load(configuration),
                policy,
                new MutableTimeProvider(now));
            var service = new UserErasureService(db, tokens, policy, new MutableTimeProvider(now));
            return await service.RequestAsync("request-race-user", CancellationToken.None);
        }

        var responses = await Task.WhenAll(RequestAsync(), RequestAsync());

        Assert.All(responses, Assert.NotNull);
        Assert.Equal(responses[0]!.JobId, responses[1]!.JobId);
        await using var verification = CreateDb(connectionString);
        Assert.Single(await verification.UserErasureJobs.AsNoTracking().ToListAsync());
        Assert.False(await verification.PersonalVaultProvisioningJobs.AnyAsync());
        Assert.True((await verification.Users.AsNoTracking().SingleAsync()).Disabled);
    }

    [Fact]
    public async Task ConcurrentWorkers_ClaimOneErasureAttemptExactlyOnce()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_erasure_atomic_claim");
        var now = WholeSecondUtcNow();
        var configuration = CreateConfiguration();
        await RequestErasureAsync(connectionString, configuration, "atomic-claim-user", now);
        await using var provider = CreateDbProvider(connectionString);
        using var issuer = new JwtTokenIssuer(configuration);
        var handler = new BlockingFirstErasureHandler(HttpStatusCode.OK);

        UserErasureWorker CreateWorker() => new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(handler),
            issuer,
            configuration,
            IdentitySecurityPolicyOptions.Load(configuration),
            new MutableTimeProvider(now),
            NullLogger<UserErasureWorker>.Instance);

        using var firstWorker = CreateWorker();
        using var secondWorker = CreateWorker();
        var firstAttempt = firstWorker.ProcessOneAsync(CancellationToken.None);
        await handler.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await secondWorker.ProcessOneAsync(CancellationToken.None);
        Assert.Equal(1, handler.RequestCount);

        handler.Release();
        await firstAttempt;

        Assert.Equal(8, handler.RequestCount);
        await using var verification = CreateDb(connectionString);
        var job = await verification.UserErasureJobs.AsNoTracking().SingleAsync();
        Assert.Equal("completed", job.Status);
        Assert.Equal(1, job.AttemptCount);
        Assert.Null(job.LeaseId);
        Assert.Null(job.LeaseExpiresAt);
    }

    [Fact]
    public async Task ExpiredOwner_CannotOverwriteAReplacementWorkersCompletion()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_erasure_stale_owner");
        var now = WholeSecondUtcNow();
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Erasure:RetryIntervalSeconds"] = "1"
        });
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        var clock = new MutableTimeProvider(now);
        await RequestErasureAsync(connectionString, configuration, "stale-owner-user", now);
        await using var provider = CreateDbProvider(connectionString);
        using var issuer = new JwtTokenIssuer(configuration);
        var staleHandler = new BlockingFirstErasureHandler(HttpStatusCode.ServiceUnavailable);
        var replacementHandler = new SuccessfulErasureHandler();
        using var staleWorker = new UserErasureWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(staleHandler),
            issuer,
            configuration,
            policy,
            clock,
            NullLogger<UserErasureWorker>.Instance);
        using var replacementWorker = new UserErasureWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(replacementHandler),
            issuer,
            configuration,
            policy,
            clock,
            NullLogger<UserErasureWorker>.Instance);

        var staleAttempt = staleWorker.ProcessOneAsync(CancellationToken.None);
        await staleHandler.FirstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(policy.PersonalVaultProvisioning.LeaseSeconds + 1));

        await replacementWorker.ProcessOneAsync(CancellationToken.None);
        staleHandler.Release();
        await staleAttempt;

        Assert.Equal(1, staleHandler.RequestCount);
        Assert.Equal(8, replacementHandler.RequestCount);
        await using var verification = CreateDb(connectionString);
        var job = await verification.UserErasureJobs.AsNoTracking().SingleAsync();
        Assert.Equal("completed", job.Status);
        Assert.Equal(2, job.AttemptCount);
        Assert.Null(job.UserId);
        Assert.Null(job.LeaseId);
        Assert.Null(job.LeaseExpiresAt);
        Assert.False(await verification.Users.AnyAsync());
    }

    [Fact]
    public async Task DownstreamAttempt_IsBoundedAndRetainsLeaseUntilSafeRetry()
    {
        var connectionString = await CreateMigratedDatabaseAsync("identity_erasure_timeout");
        var now = WholeSecondUtcNow();
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["OpenParrot:Identity:Erasure:RetryIntervalSeconds"] = "1",
            ["OpenParrot:Identity:PersonalVaultProvisioning:RequestTimeoutSeconds"] = "1",
            ["OpenParrot:Identity:PersonalVaultProvisioning:LeaseSeconds"] = "2"
        });
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        await RequestErasureAsync(connectionString, configuration, "timeout-user", now);
        await using var provider = CreateDbProvider(connectionString);
        using var issuer = new JwtTokenIssuer(configuration);
        using var worker = new UserErasureWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(new NeverCompletingErasureHandler()),
            issuer,
            configuration,
            policy,
            new MutableTimeProvider(now),
            NullLogger<UserErasureWorker>.Instance);

        var stopwatch = Stopwatch.StartNew();
        await worker.ProcessOneAsync(CancellationToken.None);
        stopwatch.Stop();

        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5));
        await using var verification = CreateDb(connectionString);
        var job = await verification.UserErasureJobs.AsNoTracking().SingleAsync();
        Assert.Equal("retrying", job.Status);
        Assert.Equal(1, job.AttemptCount);
        Assert.NotNull(job.LeaseId);
        Assert.Equal(now.AddSeconds(2), job.LeaseExpiresAt);
        Assert.Equal(job.LeaseExpiresAt, job.NextAttemptAt);
    }

    [Fact]
    public async Task SelfDeletion_DisablesImmediately_AndStartsOnlyAtFourteenDays()
    {
        var connection = await CreateMigratedDatabaseAsync("identity_self_deletion");
        var now = WholeSecondUtcNow();
        var config = CreateConfiguration();
        var clock = new MutableTimeProvider(now);
        await RequestErasureAsync(connection, config, "self-user", now, selfService: true);
        await using var provider = CreateDbProvider(connection);
        using var issuer = new JwtTokenIssuer(config);
        var handler = new SuccessfulErasureHandler();
        using var worker = new UserErasureWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            new StaticHttpClientFactory(handler), issuer, config, IdentitySecurityPolicyOptions.Load(config), clock,
            NullLogger<UserErasureWorker>.Instance);
        await using (var db = CreateDb(connection))
        {
            Assert.True((await db.Users.SingleAsync()).Disabled);
            var job = await db.UserErasureJobs.SingleAsync();
            Assert.Equal(now.AddDays(14), job.AutomaticStartAt);
            Assert.Null(job.StartedAt);
            var tokens = new TokenService(db, config, issuer, SessionPolicyOptions.Load(config), IdentitySecurityPolicyOptions.Load(config), clock);
            var store = new UserStore(db, new PasswordHasher(), tokens);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateAsync("self-user", new UpdateUserRequest(Disabled: false), CancellationToken.None));
        }
        clock.Advance(TimeSpan.FromDays(14) - TimeSpan.FromSeconds(1));
        await worker.ProcessOneAsync(CancellationToken.None);
        Assert.Equal(0, handler.RequestCount);
        clock.Advance(TimeSpan.FromSeconds(1));
        await worker.ProcessOneAsync(CancellationToken.None);
        Assert.Equal(8, handler.RequestCount);
        await using var verification = CreateDb(connection);
        var completed = await verification.UserErasureJobs.SingleAsync();
        Assert.Equal("completed", completed.Status);
        Assert.Equal(now.AddDays(14), completed.StartedAt);
        Assert.Equal(completed.StartedAt!.Value.AddHours(24), completed.DeadlineAt);
        Assert.Null(completed.UserId);
        Assert.Empty(completed.AttachmentStorageKeys);
        Assert.False(await verification.Users.AnyAsync());
    }

    [Fact]
    public async Task AdminStart_PreservesJobAndOriginalAutomaticDeadline()
    {
        var connection = await CreateMigratedDatabaseAsync("identity_self_admin_start");
        var now = WholeSecondUtcNow();
        var config = CreateConfiguration();
        await RequestErasureAsync(connection, config, "self-user", now, selfService: true);
        await using var db = CreateDb(connection);
        using var issuer = new JwtTokenIssuer(config);
        var policy = IdentitySecurityPolicyOptions.Load(config);
        var clock = new MutableTimeProvider(now.AddDays(1));
        var tokens = new TokenService(db, config, issuer, SessionPolicyOptions.Load(config), policy, clock);
        var service = new UserErasureService(db, tokens, policy, clock);
        var original = await db.UserErasureJobs.AsNoTracking().SingleAsync();
        var accelerated = await service.RequestAsync("self-user", CancellationToken.None);
        Assert.Equal(original.JobId, accelerated!.JobId);
        Assert.Equal(original.AutomaticStartAt, accelerated.AutomaticStartAt);
        Assert.Equal(now.AddDays(1), accelerated.NextAttemptAt);
        Assert.Single(await db.UserErasureJobs.ToListAsync());
    }

    [Fact]
    public async Task ConcurrentAdministratorDeletions_PreserveOneEnabledAdministrator()
    {
        var connection = await CreateMigratedDatabaseAsync("erasure_admin_race");
        var now = WholeSecondUtcNow();
        var config = CreateConfiguration();
        await AddUserAsync(connection, "admin-a", now);
        await AddUserAsync(connection, "admin-b", now);
        await using (var seed = CreateDb(connection))
            await seed.Users.ExecuteUpdateAsync(x => x.SetProperty(u => u.Role, UserRole.Admin.ToString()));
        async Task<bool> DeleteAsync(string userId)
        {
            await using var db = CreateDb(connection);
            using var issuer = new JwtTokenIssuer(config);
            var policy = IdentitySecurityPolicyOptions.Load(config);
            var clock = new MutableTimeProvider(now);
            var tokens = new TokenService(db, config, issuer, SessionPolicyOptions.Load(config), policy, clock);
            try { await new UserErasureService(db, tokens, policy, clock).RequestAsync(userId, CancellationToken.None, selfService: true); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var accepted = await Task.WhenAll(DeleteAsync("admin-a"), DeleteAsync("admin-b"));
        Assert.Equal(1, accepted.Count(x => x));
        await using var verification = CreateDb(connection);
        Assert.Equal(1, await verification.Users.CountAsync(x => !x.Disabled));
        Assert.Single(await verification.UserErasureJobs.ToListAsync());
    }

    [Fact]
    public async Task AdministratorRetry_ResumesDeadLetterWithoutChangingItsStartOrCreatingAnotherJob()
    {
        var connection = await CreateMigratedDatabaseAsync("erasure_retry");
        var now = WholeSecondUtcNow();
        var config = CreateConfiguration();
        await RequestErasureAsync(connection, config, "retry-user", now);
        var policy = IdentitySecurityPolicyOptions.Load(config);
        await using (var seed = CreateDb(connection))
        {
            var job = await seed.UserErasureJobs.SingleAsync();
            job.Status = "dead-letter"; job.AttemptCount = policy.Erasure.MaximumAttempts;
            job.StartedAt = now; job.LastErrorCode = "downstream_erasure_failed";
            await seed.SaveChangesAsync();
        }
        await using var db = CreateDb(connection);
        using var issuer = new JwtTokenIssuer(config);
        var clock = new MutableTimeProvider(now.AddMinutes(1));
        var tokens = new TokenService(db, config, issuer, SessionPolicyOptions.Load(config), policy, clock);
        var retried = await new UserErasureService(db, tokens, policy, clock).RequestAsync("retry-user", CancellationToken.None);
        Assert.Equal("pending", retried!.Status); Assert.Equal(0, retried.AttemptCount);
        Assert.Equal(now, retried.StartedAt);
        await using var provider = CreateDbProvider(connection);
        using var worker = new UserErasureWorker(provider.GetRequiredService<IServiceScopeFactory>(), new StaticHttpClientFactory(new SuccessfulErasureHandler()), issuer,
            config, policy, clock, NullLogger<UserErasureWorker>.Instance);
        await worker.ProcessOneAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
        var completed = await db.UserErasureJobs.SingleAsync();
        Assert.Equal("completed", completed.Status); Assert.Equal(now, completed.StartedAt); Assert.Null(completed.UserId);
    }

    [Fact]
    public async Task SuccessfulPartialBatches_DoNotConsumeTheFailureBudget()
    {
        var connection = await CreateMigratedDatabaseAsync("erasure_partial_batches");
        var now = WholeSecondUtcNow();
        var config = CreateConfiguration(new Dictionary<string, string?> { ["OpenParrot:Identity:Erasure:MaximumAttempts"] = "1" });
        await RequestErasureAsync(connection, config, "batch-user", now);
        await using var provider = CreateDbProvider(connection);
        using var issuer = new JwtTokenIssuer(config);
        using var worker = new UserErasureWorker(provider.GetRequiredService<IServiceScopeFactory>(), new StaticHttpClientFactory(new PartialErasureHandler()), issuer,
            config, IdentitySecurityPolicyOptions.Load(config), new MutableTimeProvider(now), NullLogger<UserErasureWorker>.Instance);
        for (var batch = 0; batch < 2; batch++)
        {
            await worker.ProcessOneAsync(CancellationToken.None);
            await using var check = CreateDb(connection);
            var job = await check.UserErasureJobs.SingleAsync();
            Assert.Equal("retrying", job.Status); Assert.Equal(0, job.AttemptCount); Assert.Null(job.LastErrorCode);
            Assert.True(job.AttachmentsCollected); Assert.Equal(now, job.StartedAt);
        }
        await worker.ProcessOneAsync(CancellationToken.None);
        await using var final = CreateDb(connection);
        Assert.Equal("completed", (await final.UserErasureJobs.SingleAsync()).Status);
        Assert.Empty(await final.Users.ToListAsync());
    }

    private sealed class PartialErasureHandler : HttpMessageHandler
    {
        private int remainingBatches = 2;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var collect = request.Content is not null && (await request.Content.ReadAsStringAsync(ct)).Contains("\"collectAttachmentsOnly\":true", StringComparison.Ordinal);
            var completed = true;
            if (request.RequestUri!.Host == "session" && !collect && remainingBatches > 0)
            { remainingBatches--; completed = false; }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new UserErasureDispatchResponse(completed)) };
        }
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

    private static ServiceProvider CreateDbProvider(string connectionString) =>
        new ServiceCollection()
            .AddDbContext<IdentityDbContext>(options => options.UseNpgsql(connectionString))
            .BuildServiceProvider();

    private static async Task AddUserAsync(
        string connectionString,
        string userId,
        DateTimeOffset now)
    {
        await using var db = CreateDb(connectionString);
        db.Users.Add(new UserEntity
        {
            UserId = userId,
            Email = $"{userId}@example.test",
            DisplayName = userId,
            PasswordHash = "test-password-hash",
            Role = UserRole.User.ToString(),
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
    }

    private static async Task RequestErasureAsync(
        string connectionString,
        IConfiguration configuration,
        string userId,
        DateTimeOffset now, bool selfService = false)
    {
        await AddUserAsync(connectionString, userId, now);
        await using var db = CreateDb(connectionString);
        using var issuer = new JwtTokenIssuer(configuration);
        var policy = IdentitySecurityPolicyOptions.Load(configuration);
        var clock = new MutableTimeProvider(now);
        var tokens = new TokenService(
            db,
            configuration,
            issuer,
            SessionPolicyOptions.Load(configuration),
            policy,
            clock);
        var service = new UserErasureService(db, tokens, policy, clock);
        Assert.NotNull(await service.RequestAsync(userId, CancellationToken.None, selfService));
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

    private static DateTimeOffset WholeSecondUtcNow() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }

    private sealed class StaticHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class BlockingFirstErasureHandler(HttpStatusCode firstStatusCode) : HttpMessageHandler
    {
        private readonly TaskCompletionSource<bool> _firstRequestStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requestCount;

        public TaskCompletionSource<bool> FirstRequestStarted => _firstRequestStarted;
        public int RequestCount => Volatile.Read(ref _requestCount);

        public void Release() => _release.TrySetResult(true);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var requestNumber = Interlocked.Increment(ref _requestCount);
            if (requestNumber == 1)
            {
                _firstRequestStarted.TrySetResult(true);
                await _release.Task.WaitAsync(cancellationToken);
                if (firstStatusCode != HttpStatusCode.OK)
                {
                    return new HttpResponseMessage(firstStatusCode);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new UserErasureDispatchResponse(true))
            };
        }
    }

    private sealed class SuccessfulErasureHandler : HttpMessageHandler
    {
        private int _requestCount;
        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new UserErasureDispatchResponse(true))
            });
        }
    }

    private sealed class NeverCompletingErasureHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        }
    }
}
