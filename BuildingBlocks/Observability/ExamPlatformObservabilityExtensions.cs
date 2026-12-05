using System.Collections;
using System.Reflection;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace ExamPlatform.BuildingBlocks.Observability;

public static class ExamPlatformObservabilityExtensions
{
    /// <summary>
    /// Registers DI-scoped Serilog structured logging with PII/secret redaction and optional JSON console output.
    /// </summary>
    public static IServiceCollection AddExamPlatformSerilog(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        string serviceName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        if (configuration.GetValue<bool?>("Observability:EnableSerilog") == false)
        {
            return services;
        }

        var useJson = configuration.GetValue<bool?>("Observability:JsonLogs")
            ?? !environment.IsDevelopment();

        services.AddSerilog((_, loggerConfig) =>
        {
            loggerConfig
                .ReadFrom.Configuration(configuration)
                .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Connection", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Infrastructure", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
                .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Service", serviceName)
                .Enrich.WithProperty("Environment", environment.EnvironmentName)
                .Enrich.With<SensitiveDataMaskingEnricher>()
                .Destructure.With<SensitivePropertyDestructuringPolicy>();

            if (useJson)
            {
                loggerConfig.WriteTo.Console(new CompactJsonFormatter());
            }
            else
            {
                loggerConfig.WriteTo.Console(
                    outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] [{Service}] [{CorrelationId}] {Message:lj}{NewLine}{Exception}");
            }
        }, writeToProviders: false);

        return services;
    }

    /// <summary>
    /// Registers OpenTelemetry tracing and metrics with Prometheus scraping endpoint support on API hosts.
    /// </summary>
    public static IServiceCollection AddExamPlatformOpenTelemetry(
        this IServiceCollection services,
        IConfiguration configuration,
        string serviceName,
        bool exposeAspNetCorePrometheusEndpoint = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var otlpEndpoint = configuration["Observability:OtlpEndpoint"];
        Uri? validOtlpUri = Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var parsedUri)
            ? parsedUri
            : null;

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName: serviceName,
                serviceNamespace: ExamPlatformTelemetry.ServiceName,
                serviceVersion: ExamPlatformTelemetry.ServiceVersion,
                serviceInstanceId: Environment.MachineName))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(ExamPlatformTelemetry.ServiceName)
                    .AddAspNetCoreInstrumentation(options =>
                    {
                        options.RecordException = true;
                        options.Filter = ctx =>
                            !ctx.Request.Path.StartsWithSegments("/health") &&
                            !ctx.Request.Path.StartsWithSegments("/metrics");
                    })
                    .AddHttpClientInstrumentation(options =>
                    {
                        options.RecordException = true;
                    });

                if (validOtlpUri != null)
                {
                    tracing.AddOtlpExporter(otlp => otlp.Endpoint = validOtlpUri);
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(ExamPlatformTelemetry.ServiceName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();

                if (exposeAspNetCorePrometheusEndpoint)
                {
                    metrics.AddPrometheusExporter();
                }

                if (validOtlpUri != null)
                {
                    metrics.AddOtlpExporter(otlp => otlp.Endpoint = validOtlpUri);
                }
            });

        services.AddHostedService<PlatformMetricsCollectorService>();
        return services;
    }

    /// <summary>
    /// Maps the OpenMetrics/Prometheus scraping endpoint (/metrics).
    /// External access should be restricted at Nginx/reverse proxy level to monitoring scrapers only.
    /// </summary>
    public static IEndpointConventionBuilder MapExamPlatformPrometheusMetrics(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/metrics")
    {
        return endpoints.MapPrometheusScrapingEndpoint(pattern);
    }
}

public sealed class SensitiveDataMaskingEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (logEvent.Properties.Count == 0)
            return;

        var updates = new List<LogEventProperty>();
        foreach (var kvp in logEvent.Properties)
        {
            if (SensitiveDataMasker.IsSensitivePropertyName(kvp.Key))
            {
                updates.Add(new LogEventProperty(kvp.Key, new ScalarValue("[REDACTED]")));
                continue;
            }

            if (kvp.Value is ScalarValue { Value: string raw } && !string.IsNullOrEmpty(raw))
            {
                var redacted = SensitiveDataMasker.RedactText(raw);
                if (!string.Equals(redacted, raw, StringComparison.Ordinal))
                {
                    updates.Add(new LogEventProperty(kvp.Key, new ScalarValue(redacted)));
                }
            }
        }

        foreach (var updated in updates)
        {
            logEvent.AddOrUpdateProperty(updated);
        }
    }
}

public sealed class SensitivePropertyDestructuringPolicy : IDestructuringPolicy
{
    public bool TryDestructure(
        object value,
        ILogEventPropertyValueFactory propertyValueFactory,
        out LogEventPropertyValue result)
    {
        result = null!;
        if (value == null || value is string || value is IEnumerable || value.GetType().IsPrimitive)
            return false;

        var props = value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var hasSensitiveProperty = false;
        foreach (var prop in props)
        {
            if (SensitiveDataMasker.IsSensitivePropertyName(prop.Name))
            {
                hasSensitiveProperty = true;
                break;
            }
        }

        if (!hasSensitiveProperty)
            return false;

        var safeProps = new List<LogEventProperty>(props.Length);
        foreach (var prop in props)
        {
            if (prop.GetIndexParameters().Length > 0 || !prop.CanRead)
                continue;

            object? rawPropVal;
            try
            {
                rawPropVal = prop.GetValue(value);
            }
            catch
            {
                continue;
            }

            if (SensitiveDataMasker.IsSensitivePropertyName(prop.Name))
            {
                safeProps.Add(new LogEventProperty(prop.Name, new ScalarValue("[REDACTED]")));
            }
            else if (rawPropVal is string strVal)
            {
                safeProps.Add(new LogEventProperty(prop.Name, new ScalarValue(SensitiveDataMasker.RedactText(strVal))));
            }
            else
            {
                safeProps.Add(new LogEventProperty(prop.Name, propertyValueFactory.CreatePropertyValue(rawPropVal, destructureObjects: false)));
            }
        }

        result = new StructureValue(safeProps, value.GetType().Name);
        return true;
    }
}
