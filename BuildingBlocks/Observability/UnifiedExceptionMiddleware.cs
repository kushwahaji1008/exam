using System.Text.Json;
using ExamPlatform.BuildingBlocks.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExamPlatform.BuildingBlocks.Observability;

public sealed class UnifiedExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<UnifiedExceptionMiddleware> _logger;
    private readonly IHostEnvironment _environment;

    public UnifiedExceptionMiddleware(
        RequestDelegate next,
        ILogger<UnifiedExceptionMiddleware> logger,
        IHostEnvironment environment)
    {
        _next = next;
        _logger = logger;
        _environment = environment;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted)
                context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(context, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        var (statusCode, title, clientMessage, errors) = exception switch
        {
            ValidationException vex => (
                StatusCodes.Status400BadRequest,
                "Validation Failed",
                vex.Message,
                vex.Errors),
            ResourceNotFoundException nf => (
                StatusCodes.Status404NotFound,
                "Resource Not Found",
                nf.Message,
                (IReadOnlyDictionary<string, string[]>?)null),
            ForbiddenAccessException fb => (
                StatusCodes.Status403Forbidden,
                "Forbidden",
                fb.Message,
                (IReadOnlyDictionary<string, string[]>?)null),
            ConcurrencyException ce => (
                StatusCodes.Status409Conflict,
                "Concurrency Conflict",
                ce.Message,
                (IReadOnlyDictionary<string, string[]>?)null),
            ConflictException cf => (
                StatusCodes.Status409Conflict,
                "Conflict",
                cf.Message,
                (IReadOnlyDictionary<string, string[]>?)null),
            DomainException de => (
                StatusCodes.Status400BadRequest,
                "Domain Rule Violation",
                de.Message,
                (IReadOnlyDictionary<string, string[]>?)null),
            ArgumentException ae => (
                StatusCodes.Status400BadRequest,
                "Bad Request",
                ae.Message,
                (IReadOnlyDictionary<string, string[]>?)null),
            FormatException => (
                StatusCodes.Status400BadRequest,
                "Invalid Format",
                "Invalid input format.",
                (IReadOnlyDictionary<string, string[]>?)null),
            KeyNotFoundException knf => (
                StatusCodes.Status404NotFound,
                "Not Found",
                knf.Message,
                (IReadOnlyDictionary<string, string[]>?)null),
            UnauthorizedAccessException => (
                StatusCodes.Status401Unauthorized,
                "Unauthorized",
                "Unauthorized access.",
                (IReadOnlyDictionary<string, string[]>?)null),
            _ => (
                StatusCodes.Status500InternalServerError,
                "Internal Server Error",
                _environment.IsDevelopment() ? exception.Message : "An unexpected internal server error occurred.",
                (IReadOnlyDictionary<string, string[]>?)null)
        };

        _logger.LogError(
            exception,
            "Unhandled exception on {Method} {Path}. CorrelationId={CorrelationId}, StatusCode={StatusCode}",
            context.Request.Method,
            context.Request.Path,
            context.TraceIdentifier,
            statusCode);

        if (context.Response.HasStarted)
            return;

        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json";

        // Preserves { message, traceId } expected by ExamSln while adding RFC 7807 ProblemDetails fields.
        var payload = new Dictionary<string, object?>
        {
            ["type"] = $"https://httpstatuses.com/{statusCode}",
            ["title"] = title,
            ["status"] = statusCode,
            ["detail"] = clientMessage,
            ["message"] = clientMessage,
            ["traceId"] = context.TraceIdentifier,
            ["correlationId"] = context.TraceIdentifier
        };

        if (errors is not null && errors.Count > 0)
            payload["errors"] = errors;

        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
