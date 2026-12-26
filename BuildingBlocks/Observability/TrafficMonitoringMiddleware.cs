using System.Diagnostics;
using System.Security.Claims;
using System.Text.RegularExpressions;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ExamPlatform.BuildingBlocks.Observability;

/// <summary>
/// Captures anonymized, zero-PII HTTP traffic metrics (route template, method, status, duration, byte sizes).
/// Never captures request bodies, Authorization headers, cookies, passwords, OTPs, or query secrets.
/// </summary>
public sealed partial class TrafficMonitoringMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ITrafficTelemetryStore _store;

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.Compiled)]
    private static partial Regex GuidSegmentRegex();

    [GeneratedRegex(@"(?<=/)(\d{6,})(?=/|$)", RegexOptions.Compiled)]
    private static partial Regex NumericIdSegmentRegex();

    [GeneratedRegex(@"(?<=/)([0-9a-fA-F]{24})(?=/|$)", RegexOptions.Compiled)]
    private static partial Regex ObjectIdSegmentRegex();

    public TrafficMonitoringMiddleware(RequestDelegate next, ITrafficTelemetryStore store)
    {
        _next = next;
        _store = store;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (path.StartsWith("/metrics", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        _store.AdjustActiveRequests(1);
        var sw = Stopwatch.StartNew();
        try
        {
            await _next(context);
        }
        finally
        {
            sw.Stop();
            _store.AdjustActiveRequests(-1);

            var routePattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            var endpointTemplate = !string.IsNullOrWhiteSpace(routePattern)
                ? "/" + routePattern.TrimStart('/')
                    .Replace("v{version:apiVersion}", "v1", StringComparison.OrdinalIgnoreCase)
                : NormalizeFallbackPath(path);

            var userId = context.User?.FindFirst("userId")?.Value
                ?? context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            _store.RecordRequest(new TrafficSample(
                TimestampUtc: DateTime.UtcNow,
                Method: context.Request.Method,
                EndpointTemplate: endpointTemplate,
                StatusCode: context.Response.StatusCode,
                DurationMs: sw.Elapsed.TotalMilliseconds,
                BytesIn: Math.Max(0, context.Request.ContentLength ?? 0),
                BytesOut: Math.Max(0, context.Response.ContentLength ?? 0),
                RateLimited: context.Response.StatusCode == StatusCodes.Status429TooManyRequests,
                SourceIp: context.Connection.RemoteIpAddress?.ToString(),
                UserId: userId));
        }
    }

    private static string NormalizeFallbackPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var normalized = GuidSegmentRegex().Replace(path, "{id}");
        normalized = ObjectIdSegmentRegex().Replace(normalized, "{id}");
        normalized = NumericIdSegmentRegex().Replace(normalized, "{id}");
        return normalized.Length > 160 ? normalized[..160] : normalized;
    }
}
