using System.Text.Json;
using AnalyticsService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotificationService.Services;
using ProctoringService.Services;
using QuestionBankService.Services;
using ResultService.Services;

namespace ExamPlatform.HostComposition.Workers;

/// <summary>
/// Executes offloaded non-blocking jobs (analytics projections, certificate PDF pre-generation,
/// bulk CSV question imports, bulk notifications, proctoring risk rollups) off HTTP request threads.
/// </summary>
public sealed class BackgroundJobWorker : BackgroundService
{
    private static readonly TimeSpan FallbackPollInterval = TimeSpan.FromSeconds(10);

    private readonly MongoBackgroundJobQueue _jobQueue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOutboxWakeupSignal _wakeupSignal;
    private readonly IPlatformCache? _cache;
    private readonly ILogger<BackgroundJobWorker> _logger;
    private readonly SemaphoreSlim _wakeGate = new(0, 1);

    public BackgroundJobWorker(
        MongoBackgroundJobQueue jobQueue,
        IServiceScopeFactory scopeFactory,
        IOutboxWakeupSignal wakeupSignal,
        ILogger<BackgroundJobWorker> logger,
        IPlatformCache? cache = null)
    {
        _jobQueue = jobQueue;
        _scopeFactory = scopeFactory;
        _wakeupSignal = wakeupSignal;
        _logger = logger;
        _cache = cache;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pumpTask = PumpSignalsAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunSweepAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unhandled exception during background job sweep.");
                }

                try
                {
                    await _wakeGate.WaitAsync(FallbackPollInterval, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            await pumpTask.ConfigureAwait(false);
        }
    }

    public async Task<OutboxProcessResult> RunSweepAsync(CancellationToken cancellationToken = default)
    {
        int claimed = 0, succeeded = 0, retried = 0, dlq = 0, dedup = 0;
        const int batchSize = 10;

        for (int pass = 0; pass < 4 && !cancellationToken.IsCancellationRequested; pass++)
        {
            var res = await MongoOutboxProcessor.ProcessBatchAsync(
                _jobQueue.Database,
                MongoBackgroundJobQueue.JobsCollectionName,
                "BackgroundJobWorker",
                ExecuteJobAsync,
                batchSize: batchSize,
                lockSeconds: 120,
                maxRetries: 5,
                logger: _logger,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            claimed += res.Claimed;
            succeeded += res.Succeeded;
            retried += res.Retried;
            dlq += res.DeadLettered;
            dedup += res.Deduplicated;

            if (res.Claimed < batchSize)
                break;
        }

        return new OutboxProcessResult(claimed, succeeded, retried, dlq, dedup);
    }

    private async Task ExecuteJobAsync(OutboxMessage job, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;

        switch (job.EventType)
        {
            case BackgroundJobTypes.AnalyticsProjectExam:
            {
                using var doc = JsonDocument.Parse(job.PayloadJson);
                var examId = doc.RootElement.GetProperty("examId").GetString()
                    ?? throw new InvalidOperationException("Missing examId in AnalyticsProjectExam payload.");
                var analytics = sp.GetRequiredService<AnalyticsManagementService>();
                await analytics.RefreshExamProjectionAsync(examId, cancellationToken).ConfigureAwait(false);
                break;
            }
            case BackgroundJobTypes.CertificatePregenerate:
            {
                using var doc = JsonDocument.Parse(job.PayloadJson);
                var resultId = doc.RootElement.GetProperty("resultId").GetString()
                    ?? throw new InvalidOperationException("Missing resultId in CertificatePregenerate payload.");
                var evaluation = sp.GetRequiredService<EvaluationService>();
                var cert = await evaluation.GenerateCertificateAsync(resultId).ConfigureAwait(false);
                var result = await evaluation.GetResultByIdAsync(resultId).ConfigureAwait(false);
                var pdfBytes = evaluation.GenerateCertificatePdf(cert, result);
                if (_cache != null)
                {
                    await _cache.SetAsync(
                        $"cert:pdf:{cert.Id}",
                        new CachedPdfEnvelope { Base64 = Convert.ToBase64String(pdfBytes) },
                        TimeSpan.FromMinutes(10),
                        cancellationToken).ConfigureAwait(false);
                }
                await _jobQueue.SaveResultSummaryAsync(
                    job.Id,
                    job.EventType,
                    JsonSerializer.Serialize(new { certId = cert.Id, verificationCode = cert.VerificationCode, pdfBytes = pdfBytes.Length }),
                    cancellationToken).ConfigureAwait(false);
                break;
            }
            case BackgroundJobTypes.QuestionBankCsvImport:
            {
                var qService = sp.GetRequiredService<QuestionService>();
                var importRes = await qService.ProcessCsvImportJobAsync(job.PayloadJson).ConfigureAwait(false);
                await _jobQueue.SaveResultSummaryAsync(
                    job.Id,
                    job.EventType,
                    JsonSerializer.Serialize(new
                    {
                        importRes.TotalRows,
                        importRes.ImportedCount,
                        importRes.FailedCount,
                        importRes.Message
                    }),
                    cancellationToken).ConfigureAwait(false);
                break;
            }
            case BackgroundJobTypes.BulkNotificationDispatch:
            {
                var notifService = sp.GetRequiredService<NotificationManagementService>();
                var bulkRes = await notifService.ProcessBulkNotificationJobAsync(job.PayloadJson).ConfigureAwait(false);
                await _jobQueue.SaveResultSummaryAsync(
                    job.Id,
                    job.EventType,
                    JsonSerializer.Serialize(new { bulkRes.TotalSent, bulkRes.TotalFailed }),
                    cancellationToken).ConfigureAwait(false);
                break;
            }
            case BackgroundJobTypes.ProctoringRiskRollup:
            {
                using var doc = JsonDocument.Parse(job.PayloadJson);
                var sessionId = doc.RootElement.GetProperty("sessionId").GetString()
                    ?? throw new InvalidOperationException("Missing sessionId in ProctoringRiskRollup payload.");
                var proctoring = sp.GetRequiredService<ProctoringManagementService>();
                await proctoring.RecalculateSessionRiskSummaryAsync(sessionId, cancellationToken).ConfigureAwait(false);
                break;
            }
            default:
                _logger.LogWarning("Unknown background job type {JobType} on job {JobId}; ignoring safely.", job.EventType, job.Id);
                break;
        }
    }

    private sealed class CachedPdfEnvelope
    {
        public string Base64 { get; set; } = string.Empty;
    }

    private async Task PumpSignalsAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var _ in _wakeupSignal.WaitForSignalsAsync("jobs", stoppingToken).ConfigureAwait(false))
            {
                if (_wakeGate.CurrentCount == 0)
                {
                    try { _wakeGate.Release(); } catch (SemaphoreFullException) { }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
