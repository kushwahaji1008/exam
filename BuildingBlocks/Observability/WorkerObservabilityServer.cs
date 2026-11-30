using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using ExamPlatform.BuildingBlocks.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExamPlatform.BuildingBlocks.Observability;

/// <summary>
/// Exposes internal /health/live, /health/ready, and /metrics (Prometheus text 0.0.4) endpoints
/// on the dedicated ExamSolution.Worker host when Observability:WorkerHttpPort > 0.
/// </summary>
public sealed class WorkerObservabilityServer : IHostedService
{
    private readonly HealthCheckService _healthCheckService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<WorkerObservabilityServer> _logger;
    private WebApplication? _httpApp;

    public WorkerObservabilityServer(
        HealthCheckService healthCheckService,
        IConfiguration configuration,
        ILogger<WorkerObservabilityServer> logger)
    {
        _healthCheckService = healthCheckService;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var port = _configuration.GetValue<int?>("Observability:WorkerHttpPort") ?? 0;
        if (port <= 0)
            return;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

        var app = builder.Build();
        app.MapGet("/health/live", () => WriteHealthAsync("live", cancellationToken: CancellationToken.None));
        app.MapGet("/health/ready", () => WriteHealthAsync("ready", cancellationToken: CancellationToken.None));
        app.MapGet("/metrics", () => Results.Text(PrometheusMeterTextCollector.Collect(), "text/plain; version=0.0.4; charset=utf-8"));

        _httpApp = app;
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Worker observability HTTP endpoint listening on port {Port}.", port);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_httpApp != null)
        {
            await _httpApp.StopAsync(cancellationToken).ConfigureAwait(false);
            await _httpApp.DisposeAsync().ConfigureAwait(false);
            _httpApp = null;
        }
    }

    private async Task<IResult> WriteHealthAsync(string requiredTag, CancellationToken cancellationToken)
    {
        var report = await _healthCheckService
            .CheckHealthAsync(reg => reg.Tags.Contains(requiredTag), cancellationToken)
            .ConfigureAwait(false);

        var statusCode = report.Status == HealthStatus.Unhealthy
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status200OK;

        return Results.Json(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.ToDictionary(
                kvp => kvp.Key,
                kvp => new { status = kvp.Value.Status.ToString(), description = kvp.Value.Description })
        }, statusCode: statusCode);
    }
}

/// <summary>
/// Thread-safe Prometheus 0.0.4 text serializer for ExamPlatform Meter and process/GC runtime gauges.
/// </summary>
internal static class PrometheusMeterTextCollector
{
    private static readonly ConcurrentDictionary<string, double> GaugeValues = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, double> CounterValues = new(StringComparer.Ordinal);
    private static readonly object SyncLock = new();
    private static readonly MeterListener Listener = CreateListener();

    private static MeterListener CreateListener()
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (string.Equals(instrument.Meter.Name, ExamPlatformTelemetry.ServiceName, StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };

        listener.SetMeasurementEventCallback<long>((inst, val, tags, _) => RecordSample(inst, tags, val));
        listener.SetMeasurementEventCallback<double>((inst, val, tags, _) => RecordSample(inst, tags, val));
        listener.Start();
        return listener;
    }

    private static void RecordSample(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags, double value)
    {
        var metricKey = FormatMetricKey(instrument.Name, tags);
        if (instrument is Counter<long> or Counter<double> or UpDownCounter<long> or UpDownCounter<double>)
        {
            lock (SyncLock)
            {
                CounterValues[metricKey] = CounterValues.GetValueOrDefault(metricKey) + value;
            }
        }
        else if (instrument is Histogram<double> or Histogram<long>)
        {
            var sumKey = FormatMetricKey($"{instrument.Name}_sum", tags);
            var countKey = FormatMetricKey($"{instrument.Name}_count", tags);
            lock (SyncLock)
            {
                CounterValues[sumKey] = CounterValues.GetValueOrDefault(sumKey) + value;
                CounterValues[countKey] = CounterValues.GetValueOrDefault(countKey) + 1;
            }
        }
        else
        {
            GaugeValues[metricKey] = value;
        }
    }

    public static string Collect()
    {
        Listener.RecordObservableInstruments();

        var sb = new StringBuilder(1024);
        sb.Append("# HELP process_working_set_bytes Current process working set memory in bytes.\n");
        sb.Append("# TYPE process_working_set_bytes gauge\n");
        sb.Append("process_working_set_bytes ").Append(Environment.WorkingSet.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("# HELP dotnet_gc_total_memory_bytes Total managed bytes allocated.\n");
        sb.Append("# TYPE dotnet_gc_total_memory_bytes gauge\n");
        sb.Append("dotnet_gc_total_memory_bytes ").Append(GC.GetTotalMemory(false).ToString(CultureInfo.InvariantCulture)).Append('\n');

        foreach (var kvp in GaugeValues.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            sb.Append(kvp.Key)
              .Append(' ')
              .Append(kvp.Value.ToString("G17", CultureInfo.InvariantCulture))
              .Append('\n');
        }

        KeyValuePair<string, double>[] countersSnapshot;
        lock (SyncLock)
        {
            countersSnapshot = CounterValues.OrderBy(k => k.Key, StringComparer.Ordinal).ToArray();
        }

        foreach (var kvp in countersSnapshot)
        {
            sb.Append(kvp.Key)
              .Append(' ')
              .Append(kvp.Value.ToString("G17", CultureInfo.InvariantCulture))
              .Append('\n');
        }

        return sb.ToString();
    }

    private static string FormatMetricKey(string name, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.Length == 0)
            return name;

        var sb = new StringBuilder(name.Length + 32);
        sb.Append(name).Append('{');
        for (int i = 0; i < tags.Length; i++)
        {
            if (i > 0) sb.Append(',');
            var val = tags[i].Value?.ToString()?.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) ?? string.Empty;
            sb.Append(tags[i].Key).Append("=\"").Append(val).Append('"');
        }
        sb.Append('}');
        return sb.ToString();
    }
}
