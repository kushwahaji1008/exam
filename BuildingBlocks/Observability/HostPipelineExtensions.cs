using System.Net;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Messaging;
using ExamPlatform.BuildingBlocks.Persistence;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using OverrideIPNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace ExamPlatform.BuildingBlocks.Observability;

public static class BuildingBlocksServiceCollectionExtensions
{
    /// <summary>
    /// Registers shared Clean Architecture BuildingBlocks, pooled MongoDB, CQRS dispatcher, security context, and health checks.
    /// </summary>
    public static IServiceCollection AddExamPlatformBuildingBlocks(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        SecretConfigurationValidator.ValidateHostConfiguration(configuration, environment);

        services.AddHttpContextAccessor();
        services.AddDataProtection();
        services.AddSingleton<IDateTimeProvider, SystemDateTimeProvider>();
        services.AddScoped<ICurrentUser, HttpContextCurrentUser>();
        services.AddScoped<IResourceAuthorizationService, ResourceOwnershipAuthorizationService>();
        services.AddDynamicPermissionAuthorization();
        services.AddSingleton<ITrafficTelemetryStore, TrafficMonitoringService>();
        services.AddSingleton<ISystemHealthProvider, SystemHealthService>();

        services.AddScoped<ICqrsDispatcher, NativeCqrsDispatcher>();
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(ValidationPipelineBehavior<,>));
        services.AddScoped<IEventPublisher, InProcessEventBus>();

        var poolOptions = MongoClientFactory.ReadOptions(configuration);
        services.AddSingleton(poolOptions);
        services.AddSingleton<IMongoClient>(_ => MongoClientFactory.CreateClient(poolOptions));
        services.AddScoped<IUnitOfWork, MongoUnitOfWork>();

        services.AddMemoryCache();
        services.AddSingleton<IOutboxWakeupSignal, ExamPlatform.BuildingBlocks.Messaging.ChannelOutboxWakeupSignal>();

        var redisConnection = configuration["Redis:ConnectionString"]
            ?? configuration.GetConnectionString("Redis");
        if (!string.IsNullOrWhiteSpace(redisConnection) &&
            !redisConnection.StartsWith("SET_VIA_ENV", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ =>
            {
                var config = StackExchange.Redis.ConfigurationOptions.Parse(redisConnection);
                config.AbortOnConnectFail = false;
                config.ConnectTimeout = 2000;
                config.SyncTimeout = 2000;
                config.ConnectRetry = 2;
                config.ReconnectRetryPolicy = new StackExchange.Redis.ExponentialRetry(1000);
                return StackExchange.Redis.ConnectionMultiplexer.Connect(config);
            });
        }

        services.AddSingleton<IPlatformCache>(sp => new ResilientRedisCache(
            sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ResilientRedisCache>>(),
            sp.GetService<StackExchange.Redis.IConnectionMultiplexer>()));

        services.AddSingleton<RedisFeatureStore>(sp => new RedisFeatureStore(
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RedisFeatureStore>>(),
            sp.GetService<StackExchange.Redis.IConnectionMultiplexer>()));

        services.AddExamPlatformRelationalDatabase(configuration);

        services.AddSingleton<MongoBackgroundJobQueue>();
        services.AddSingleton<IBackgroundJobQueue>(sp => sp.GetRequiredService<MongoBackgroundJobQueue>());
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<MongoBackgroundJobQueue>());

        services.AddSingleton<MongoIndexReadinessState>();
        services.AddHostedService<MongoIndexRegistryHostedService>();

        services.AddHealthChecks()
            .AddCheck("live", () => HealthCheckResult.Healthy("API host alive"), tags: new[] { "live" })
            .AddCheck<MongoReadinessHealthCheck>("mongodb_ready", tags: new[] { "ready" })
            .AddCheck<RelationalDbReadinessHealthCheck>("relational_db_ready", tags: new[] { "ready" })
            .AddCheck<RedisReadinessHealthCheck>("redis_cache", failureStatus: HealthStatus.Degraded, tags: new[] { "ready", "cache" });

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 2;

            // Default trusts loopback + Docker/RFC1918 proxy hops unless explicit proxies are supplied.
            var trustPrivateNetworks = configuration.GetValue<bool?>("ReverseProxy:TrustPrivateNetworks") ?? true;
            if (trustPrivateNetworks)
            {
                options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("10.0.0.0"), 8));
                options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("172.16.0.0"), 12));
                options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("192.168.0.0"), 16));
            }

            var configuredProxies = configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>();
            if (configuredProxies is not null)
            {
                foreach (var proxyIp in configuredProxies)
                {
                    if (IPAddress.TryParse(proxyIp, out var parsed))
                        options.KnownProxies.Add(parsed);
                }
            }
        });

        return services;
    }

    public static IApplicationBuilder UseExamPlatformSecurityHeaders(this IApplicationBuilder app, IHostEnvironment environment)
    {
        if (!environment.IsDevelopment())
        {
            app.UseHsts();
        }

        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            context.Response.Headers["X-Permitted-Cross-Domain-Policies"] = "none";
            context.Response.Headers["Permissions-Policy"] = "camera=(self), microphone=(self)";
            await next();
        });

        return app;
    }
}

public sealed class MongoReadinessHealthCheck : IHealthCheck
{
    private readonly IMongoClient _client;
    private readonly MongoIndexReadinessState _indexState;

    public MongoReadinessHealthCheck(IMongoClient client, MongoIndexReadinessState indexState)
    {
        _client = client;
        _indexState = indexState;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            await _client.GetDatabase("admin").RunCommandAsync<BsonDocument>(
                new BsonDocument("ping", 1),
                cancellationToken: cts.Token);

            return _indexState.IsReady
                ? HealthCheckResult.Healthy("MongoDB reachable and indexes initialized.")
                : HealthCheckResult.Degraded($"MongoDB reachable; index readiness pending/failed: {_indexState.LastError}");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("MongoDB ping failed.", ex);
        }
    }
}

public sealed class RedisReadinessHealthCheck : IHealthCheck
{
    private readonly IPlatformCache _cache;

    public RedisReadinessHealthCheck(IPlatformCache cache)
    {
        _cache = cache;
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var stats = _cache.GetStats();
        if (!stats.RedisConfigured)
            return Task.FromResult(HealthCheckResult.Healthy("Redis not configured; in-memory/MongoDB fallback active."));

        if (stats.RedisAvailable)
            return Task.FromResult(HealthCheckResult.Healthy($"Redis connected (hits={stats.Hits}, misses={stats.Misses})."));

        return Task.FromResult(HealthCheckResult.Degraded(
            $"Redis unavailable; degraded gracefully to local cache/MongoDB (errors={stats.RedisErrors}, fallbacks={stats.FallbackServed})."));
    }
}

public sealed class RelationalDbReadinessHealthCheck : IHealthCheck
{
    private readonly Microsoft.EntityFrameworkCore.IDbContextFactory<PlatformRelationalDbContext> _factory;
    private readonly RelationalDatabaseReadinessState _state;

    public RelationalDbReadinessHealthCheck(
        Microsoft.EntityFrameworkCore.IDbContextFactory<PlatformRelationalDbContext> factory,
        RelationalDatabaseReadinessState state)
    {
        _factory = factory;
        _state = state;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var canConnect = await db.Database.CanConnectAsync(cancellationToken);
            if (!canConnect)
                return HealthCheckResult.Unhealthy($"Relational DB ({_state.Provider}) connection failed.");

            return _state.IsReady
                ? HealthCheckResult.Healthy($"Relational DB ready ({_state.Provider}).")
                : HealthCheckResult.Degraded($"Relational DB reachable ({_state.Provider}), schema initialization pending: {_state.LastError}");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy($"Relational DB check failed ({_state.Provider}).", ex);
        }
    }
}
