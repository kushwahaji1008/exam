using System.Reflection;
using System.Security.Claims;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Messaging;
using ExamPlatform.BuildingBlocks.Persistence;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace ExamPlatform.Tests;

public class BuildingBlocksUnitTests
{
    private sealed class TestAggregate : AggregateRoot<string>
    {
        public string Title { get; private set; }
        public TestAggregate(string id, string title) : base(id) => Title = title;
        public void Rename(string next)
        {
            Title = Guard.NotNullOrWhiteSpace(next);
            IncrementVersion();
            RaiseDomainEvent(new TestRenamedEvent(Id, Title));
        }
    }

    private sealed record TestRenamedEvent(string Id, string Title) : DomainEventBase;

    private sealed record PingCommand(string Input) : ICommand<Result<string>>;
    private sealed class PingCommandValidator : IValidator<PingCommand>
    {
        public Task<IReadOnlyDictionary<string, string[]>> ValidateAsync(PingCommand request, CancellationToken ct = default)
        {
            IReadOnlyDictionary<string, string[]> errors = string.IsNullOrWhiteSpace(request.Input)
                ? new Dictionary<string, string[]> { ["Input"] = new[] { "Input cannot be empty." } }
                : new Dictionary<string, string[]>();
            return Task.FromResult(errors);
        }
    }
    private sealed class PingCommandHandler : ICommandHandler<PingCommand, Result<string>>
    {
        public Task<Result<string>> HandleAsync(PingCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result.Success($"pong:{command.Input.Trim()}"));
    }

    private sealed class SampleOwnedResource : IOwnedResource
    {
        public string? OwnerId { get; init; }
    }

    private sealed class StubHostEnvironment(string envName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "ExamPlatform";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public void AggregateRoot_And_Result_WorkCleanly()
    {
        var agg = new TestAggregate("EXM-1", "Initial");
        agg.Rename("  Updated Title ");

        Assert.Equal("Updated Title", agg.Title);
        Assert.Equal(1, agg.Version);
        Assert.Single(agg.DomainEvents);
        agg.ClearDomainEvents();
        Assert.Empty(agg.DomainEvents);

        var ok = Result.Success(42);
        var fail = Result.Failure<int>(Error.Validation("bad_req", "Invalid"));
        Assert.True(ok.IsSuccess);
        Assert.Equal(42, ok.Value);
        Assert.True(fail.IsFailure);
        Assert.Equal(ErrorType.Validation, fail.Error.Type);
        Assert.Throws<DomainException>(() => Guard.Positive(0));
    }

    [Fact]
    public async Task NativeCqrsDispatcher_RunsValidationPipelineAndHandler()
    {
        var services = new ServiceCollection();
        services.AddScoped<ICqrsDispatcher, NativeCqrsDispatcher>();
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(ValidationPipelineBehavior<,>));
        services.AddScoped<IValidator<PingCommand>, PingCommandValidator>();
        services.AddScoped<ICommandHandler<PingCommand, Result<string>>, PingCommandHandler>();

        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<ICqrsDispatcher>();

        await Assert.ThrowsAsync<ValidationException>(() => dispatcher.SendAsync(new PingCommand("   ")));
        var result = await dispatcher.SendAsync(new PingCommand(" hello "));
        Assert.True(result.IsSuccess);
        Assert.Equal("pong:hello", result.Value);
    }

    [Fact]
    public void HttpContextCurrentUser_And_ResourceAuth_HandleNumericAndNamedRolesSafely()
    {
        var claims = new[]
        {
            new Claim("userId", "teacher-1"),
            new Claim("role", "1"),
            new Claim(ClaimTypes.Role, "Teacher")
        };
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"))
        };
        var currentUser = new HttpContextCurrentUser(new HttpContextAccessor { HttpContext = httpContext });

        Assert.True(currentUser.IsAuthenticated);
        Assert.Equal("teacher-1", currentUser.UserId);
        Assert.Equal(new[] { "Teacher" }, currentUser.Roles);
        Assert.True(currentUser.IsStaff);
        Assert.False(currentUser.IsAdmin);

        var auth = new ResourceOwnershipAuthorizationService(currentUser);
        Assert.True(auth.CanAccess(new SampleOwnedResource { OwnerId = "teacher-1" }));
        Assert.False(auth.CanAccess(new SampleOwnedResource { OwnerId = "teacher-2" }));
        Assert.Throws<ForbiddenAccessException>(() =>
            auth.EnsureCanAccess(new SampleOwnedResource { OwnerId = "teacher-2" }));
    }

    [Fact]
    public void SecretConfigurationValidator_RejectsWeakOrPlaceholderKeysInProduction()
    {
        var prodConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "YourSuperSecretKeyForJWTTokenGeneration12345678901234567890"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() =>
            SecretConfigurationValidator.ValidateHostConfiguration(prodConfig, new StubHostEnvironment("Production")));

        var strongProdConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "8f4c19a2d7e60b341c92a4f8b6d0e3c7a1f5b9d2e4a8c6b0"
            })
            .Build();

        SecretConfigurationValidator.ValidateHostConfiguration(strongProdConfig, new StubHostEnvironment("Production"));
    }

    [Fact]
    public void Sanitizers_And_MongoPoolOptions_WorkAsExpected()
    {
        Assert.Equal("'=SUM(A1:A2)", CsvSecuritySanitizer.EscapeCell("=SUM(A1:A2)"));
        Assert.Equal("'+1+1", CsvSecuritySanitizer.EscapeCell("+1+1"));
        Assert.Equal("'=cmd|' /C calc'!A0", CsvSecuritySanitizer.EscapeCell("=cmd|' /C calc'!A0"));
        Assert.Equal("\"'=1,2\"", CsvSecuritySanitizer.EscapeCell("=1,2"));

        var masked = SensitiveDataMasker.MaskQueryString("?access_token=abc.def.ghi&page=1&ticket=xyz");
        Assert.Contains("access_token=[REDACTED]", masked);
        Assert.Contains("ticket=[REDACTED]", masked);
        Assert.Contains("page=1", masked);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MongoDb:MaxConnectionPoolSize"] = "99999",
                ["MongoDb:WaitQueueTimeoutSeconds"] = "0"
            })
            .Build();
        var opts = MongoClientFactory.ReadOptions(config);
        Assert.Equal(2000, opts.MaxConnectionPoolSize);
        Assert.Equal(1, opts.WaitQueueTimeoutSeconds);
    }

    private sealed class SampleCachePayload
    {
        public string Title { get; set; } = string.Empty;
        public int Version { get; set; }
    }

    private class ThrowingRedisProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_IsConnected")
                return true;

            throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Simulated Redis outage");
        }
    }

    [Fact]
    public async Task ResilientRedisCache_SingleFlight_PreventsStampede_AndIsolatesCachedReferences()
    {
        using var mem = new MemoryCache(new MemoryCacheOptions());
        var cache = new ResilientRedisCache(mem, NullLogger<ResilientRedisCache>.Instance, redis: null);
        int factoryCalls = 0;

        var tasks = Enumerable.Range(0, 100).Select(_ => cache.GetOrCreateAsync(
            "exam:def:stampede-test",
            async ct =>
            {
                Interlocked.Increment(ref factoryCalls);
                await Task.Delay(25, ct);
                return new SampleCachePayload { Title = "Stampede Safe", Version = 3 };
            },
            TimeSpan.FromMinutes(1)));

        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, factoryCalls);
        Assert.All(results, item =>
        {
            Assert.NotNull(item);
            Assert.Equal("Stampede Safe", item!.Title);
            Assert.Equal(3, item.Version);
        });

        // Mutating one returned instance must not pollute future cached reads
        results[0]!.Title = "Mutated Caller Copy";
        var cleanAgain = await cache.GetAsync<SampleCachePayload>("exam:def:stampede-test");
        Assert.NotNull(cleanAgain);
        Assert.Equal("Stampede Safe", cleanAgain!.Title);
    }

    [Fact]
    public async Task ResilientRedisCache_DegradesGracefullyOnRedisOutage_ForCacheGenerationsAndCounters()
    {
        using var mem = new MemoryCache(new MemoryCacheOptions());
        var brokenMux = DispatchProxy.Create<IConnectionMultiplexer, ThrowingRedisProxy>();
        var cache = new ResilientRedisCache(mem, NullLogger<ResilientRedisCache>.Instance, brokenMux);

        Assert.True(cache.IsRedisConfigured);

        var first = await cache.GetOrCreateAsync(
            "exam:def:fallback",
            _ => Task.FromResult<SampleCachePayload?>(new SampleCachePayload { Title = "From Mongo Fallback", Version = 1 }),
            TimeSpan.FromMinutes(1));
        var second = await cache.GetAsync<SampleCachePayload>("exam:def:fallback");

        Assert.Equal("From Mongo Fallback", first?.Title);
        Assert.Equal("From Mongo Fallback", second?.Title);

        var c1 = await cache.IncrementCounterAsync("auth:127.0.0.1", TimeSpan.FromMinutes(1));
        var c2 = await cache.IncrementCounterAsync("auth:127.0.0.1", TimeSpan.FromMinutes(1));
        Assert.Equal(1, c1);
        Assert.Equal(2, c2);

        var gen1 = await cache.GetGenerationAsync("qb");
        var gen2 = await cache.IncrementGenerationAsync("qb");
        Assert.True(gen2 > gen1);

        var stats = cache.GetStats();
        Assert.True(stats.RedisConfigured);
        Assert.False(stats.RedisAvailable);
        Assert.True(stats.RedisErrors > 0);
        Assert.True(stats.FallbackServed > 0);
    }

    [Fact]
    public async Task ChannelOutboxWakeupSignal_CoalescesAndIsolatesNamedChannels()
    {
        var signal = new ChannelOutboxWakeupSignal();
        signal.Signal("outbox");
        signal.Signal("jobs");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var outboxEnum = signal.WaitForSignalsAsync("outbox", cts.Token).GetAsyncEnumerator(cts.Token);
        await using var jobsEnum = signal.WaitForSignalsAsync("jobs", cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await outboxEnum.MoveNextAsync());
        Assert.Equal("outbox", outboxEnum.Current);

        Assert.True(await jobsEnum.MoveNextAsync());
        Assert.Equal("jobs", jobsEnum.Current);
    }
}
