using System.Diagnostics;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ExamPlatform.BuildingBlocks.Observability;

/// <summary>
/// Replaces blocking Console.WriteLine middleware with structured, secret-masked request telemetry.
/// </summary>
public sealed class StructuredRequestLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<StructuredRequestLoggingMiddleware> _logger;

    public StructuredRequestLoggingMiddleware(
        RequestDelegate next,
        ILogger<StructuredRequestLoggingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/health") ||
            context.Request.Path.StartsWithSegments("/metrics"))
        {
            await _next(context);
            return;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            await _next(context);
        }
        finally
        {
            sw.Stop();
            var maskedPath = SensitiveDataMasker.RedactText(context.Request.Path.Value);
            var maskedQuery = SensitiveDataMasker.MaskQueryString(context.Request.QueryString.Value);
            var statusCode = context.Response.StatusCode;

            if (statusCode >= 500)
            {
                _logger.LogError(
                    "HTTP {Method} {Path}{Query} responded {StatusCode} in {ElapsedMs}ms (CorrelationId={CorrelationId})",
                    context.Request.Method,
                    maskedPath,
                    maskedQuery,
                    statusCode,
                    sw.ElapsedMilliseconds,
                    context.TraceIdentifier);
            }
            else if (sw.ElapsedMilliseconds >= 1000)
            {
                _logger.LogWarning(
                    "Slow HTTP {Method} {Path}{Query} responded {StatusCode} in {ElapsedMs}ms (CorrelationId={CorrelationId})",
                    context.Request.Method,
                    maskedPath,
                    maskedQuery,
                    statusCode,
                    sw.ElapsedMilliseconds,
                    context.TraceIdentifier);
            }
            else
            {
                _logger.LogInformation(
                    "HTTP {Method} {Path}{Query} responded {StatusCode} in {ElapsedMs}ms (CorrelationId={CorrelationId})",
                    context.Request.Method,
                    maskedPath,
                    maskedQuery,
                    statusCode,
                    sw.ElapsedMilliseconds,
                    context.TraceIdentifier);
            }
        }
    }
}
