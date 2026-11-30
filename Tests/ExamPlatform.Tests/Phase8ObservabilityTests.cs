using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Observability;
using ExamPlatform.BuildingBlocks.Security;
using ExamSolution.Worker;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace ExamPlatform.Tests;

[Collection("MongoIntegration")]
public class Phase8ObservabilityTests
{
    [Fact]
    public void SensitiveDataMasker_And_SerilogEnricher_RedactSecretsTokensAndConnectionStrings()
    {
        var rawText = "GET /hubs/proctoring?access_token=jwt.secret.token Header=Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjMifQ.sig123 Mongo=mongodb+srv://admin:SuperSecretPass!@cluster0.mongodb.net/exam password=TopSecret99";
        var redacted = SensitiveDataMasker.RedactText(rawText);

        Assert.DoesNotContain("jwt.secret.token", redacted);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", redacted);
        Assert.DoesNotContain("SuperSecretPass!", redacted);
        Assert.DoesNotContain("TopSecret99", redacted);
        Assert.Contains("[REDACTED]", redacted);

        var sink = new CapturingSerilogSink();
        using var logger = new LoggerConfiguration()
            .Enrich.With<SensitiveDataMaskingEnricher>()
            .Destructure.With<SensitivePropertyDestructuringPolicy>()
            .WriteTo.Sink(sink)
            .CreateLogger();

        logger.Information("Auth payload {@Payload} with Password={Password} and Bearer={Token}",
            new { User = "student1", Password = "MyPassword123!", SecretKey = "abc123456", Note = "Bearer eyJaaaaaaaaa.bbbbbbbbb.cccccc" },
            "MyPassword123!",
            "eyJaaaaaaaaa.bbbbbbbbb.cccccc");

        var logEvent = Assert.Single(sink.Events);
        var rendered = string.Join(" ", logEvent.Properties.Select(p => p.ToString()));
        Assert.DoesNotContain("MyPassword123!", rendered);
        Assert.DoesNotContain("abc123456", rendered);
        Assert.DoesNotContain("eyJaaaaaaaaa", rendered);
        Assert.Contains("student1", rendered);
    }

    [Fact]
    public async Task PrometheusMetrics_HealthEndpoints_And_XAccelRedirect_WorkEndToEnd()
    {
        await using var factory = new ConfigurableExamApiFactory(builder =>
        {
            builder.UseSetting("Observability:EnableSerilog", "true");
            builder.UseSetting("Observability:JsonLogs", "true");
            builder.UseSetting("Storage:UseNginxAccelRedirect", "true");
        });

        await factory.InitializeAsync();
        using var client = factory.CreateClient();

        // Trigger domain telemetry samples + collector snapshot
        ExamPlatformTelemetry.RecordAutosave("ack", 18.4);
        ExamPlatformTelemetry.RecordSubmit("succeeded", 42.1);
        ExamPlatformTelemetry.RecordSignalRConnectionDelta("proctoring", 1);
        ExamPlatformTelemetry.RecordRedisOperation("get", 1.2);

        using (var scope = factory.Services.CreateScope())
        {
            var collector = scope.ServiceProvider.GetServices<IHostedService>()
                .OfType<PlatformMetricsCollectorService>()
                .Single();
            await collector.CollectOnceAsync();
        }

        // 1. Health endpoints
        var liveResp = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);

        var readyResp = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyResp.StatusCode);

        // 2. Prometheus scraping endpoint (/metrics)
        var metricsResp = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, metricsResp.StatusCode);
        var metricsBody = await metricsResp.Content.ReadAsStringAsync();

        Assert.Contains("http_server_request_duration_seconds_bucket", metricsBody);
        Assert.Contains("exam_platform_autosave_total", metricsBody);
        Assert.Contains("exam_platform_autosave_duration_ms_bucket", metricsBody);
        Assert.Contains("exam_platform_submit_total", metricsBody);
        Assert.Contains("exam_platform_submit_duration_ms_bucket", metricsBody);
        Assert.Contains("exam_platform_signalr_connections", metricsBody);
        Assert.Contains("exam_platform_mongo_write_duration_ms_bucket", metricsBody);
        Assert.Contains("exam_platform_redis_latency_ms_bucket", metricsBody);
        Assert.Contains("exam_platform_active_attempts", metricsBody);
        Assert.Contains("exam_platform_outbox_pending", metricsBody);
        Assert.Contains("exam_platform_redis_available", metricsBody);
        Assert.Contains("exam_platform_mongodb_ping_ms", metricsBody);
        Assert.Contains("exam_platform_mongodb_rs_lag_seconds", metricsBody);

        // Clean up SignalR connection delta
        ExamPlatformTelemetry.RecordSignalRConnectionDelta("proctoring", -1);

        // 3. X-Accel-Redirect internal Nginx media acceleration when enabled
        var filePath = Path.Combine(factory.TempStorageRoot, "profiles", "avatar_phase8.png");
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllBytesAsync(filePath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var downloadResp = await client.GetAsync("/api/v1/Files/download/profiles/avatar_phase8.png");
        Assert.Equal(HttpStatusCode.OK, downloadResp.StatusCode);
        Assert.True(downloadResp.Headers.TryGetValues("X-Accel-Redirect", out var accelValues));
        Assert.Equal("/_internal_storage/profiles/avatar_phase8.png", accelValues.Single());
    }

    [Fact]
    public async Task WorkerObservabilityServer_ExposesHealthAndPrometheusMetrics()
    {
        var port = GetFreeTcpPort();
        var builder = WorkerHostFactory.CreateBuilder(new[] { "--environment", "Development" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MongoDb:ConnectionString"] = "mongodb://localhost:27017",
            ["MongoDb:ServerSelectionTimeoutSeconds"] = "2",
            ["Jwt:Key"] = "Phase8WorkerStrongKey_7391B6E4A2C0F1D9_2026_Validated",
            ["Email:Provider"] = "Log",
            ["Observability:WorkerHttpPort"] = port.ToString(),
            ["Observability:CollectorIntervalSeconds"] = "0"
        });

        using var host = builder.Build();
        var workerHttp = host.Services.GetServices<IHostedService>()
            .OfType<WorkerObservabilityServer>()
            .Single();

        await workerHttp.StartAsync(CancellationToken.None);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var live = await http.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);

            ExamPlatformTelemetry.SetOutboxDepth("attempts", 3, 1);
            var metrics = await http.GetAsync("/metrics");
            Assert.Equal(HttpStatusCode.OK, metrics.StatusCode);
            var text = await metrics.Content.ReadAsStringAsync();

            Assert.Contains("process_working_set_bytes", text);
            Assert.Contains("exam_platform_outbox_pending{source=\"attempts\"} 3", text);
            Assert.Contains("exam_platform_outbox_dead_letters{source=\"attempts\"} 1", text);
        }
        finally
        {
            await workerHttp.StopAsync(CancellationToken.None);
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class CapturingSerilogSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
