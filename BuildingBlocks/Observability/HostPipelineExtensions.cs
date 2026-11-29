using System.Net;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Messaging;
using ExamPlatform.BuildingBlocks.Persistence;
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
        services.AddSingleton<IDateTimeProvider, SystemDateTimeProvider>();
        services.AddScoped<ICurrentUser, HttpContextCurrentUser>();
        services.AddScoped<IResourceAuthorizationService, ResourceOwnershipAuthorizationService>();

        services.AddScoped<ICqrsDispatcher, NativeCqrsDispatcher>();
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(ValidationPipelineBehavior<,>));
        services.AddScoped<IEventPublisher, InProcessEventBus>();

        var poolOptions = MongoClientFactory.ReadOptions(configuration);
        services.AddSingleton(poolOptions);
        services.AddSingleton<IMongoClient>(_ => MongoClientFactory.CreateClient(poolOptions));
        services.AddScoped<IUnitOfWork, MongoUnitOfWork>();

        services.AddSingleton<MongoIndexReadinessState>();
        services.AddHostedService<MongoIndexRegistryHostedService>();

        services.AddHealthChecks()
            .AddCheck("live", () => HealthCheckResult.Healthy("API host alive"), tags: new[] { "live" })
            .AddCheck<MongoReadinessHealthCheck>("mongodb_ready", tags: new[] { "ready" });

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 2;

            // Default trusts loopback + Docker/RFC1918 proxy hops unless explicit proxies are supplied.
            var trustPrivateNetworks = configuration.GetValue<bool?>("ReverseProxy:TrustPrivateNetworks") ?? true;
            if (trustPrivateNetworks)
            {
                options.KnownNetworks.Add(new OverrideIPNetwork(IPAddress.Parse("10.0.0.0"), 8));
                options.KnownNetworks.Add(new OverrideIPNetwork(IPAddress.Parse("172.16.0.0"), 12));
                options.KnownNetworks.Add(new OverrideIPNetwork(IPAddress.Parse("192.168.0.0"), 16));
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
