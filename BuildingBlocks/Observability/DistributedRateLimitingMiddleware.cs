using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace ExamPlatform.BuildingBlocks.Observability;

/// <summary>
/// Distributed fixed-window rate limiter for [EnableRateLimiting("auth")] endpoints.
/// Uses Redis atomic Lua INCR+PEXPIRE via IPlatformCache and gracefully falls back to per-node counters if Redis is down.
/// </summary>
public sealed class DistributedRateLimitingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly int _authPermitLimit;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public DistributedRateLimitingMiddleware(RequestDelegate next, IConfiguration configuration)
    {
        _next = next;
        _authPermitLimit = Math.Max(1, configuration.GetValue<int?>("RateLimiting:AuthPermitLimit") ?? 30);
    }

    public async Task InvokeAsync(HttpContext context, IPlatformCache cache)
    {
        var endpoint = context.GetEndpoint();
        var policy = endpoint?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;

        if (string.Equals(policy, "auth", StringComparison.OrdinalIgnoreCase))
        {
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var count = await cache.IncrementCounterAsync($"auth:{ip}", Window, context.RequestAborted);
            if (count > _authPermitLimit)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers["Retry-After"] = "60";
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(new
                {
                    message = "Too many requests. Please try again later."
                }, context.RequestAborted);
                return;
            }
        }

        await _next(context);
    }
}
