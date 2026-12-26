using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using ExamPlatform.HostComposition.Workers;
using ExamService.Models;
using ExamService.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using NotificationService.Models;
using NotificationService.Services;
using QuestionBankService.Models;
using QuestionBankService.Services;
using ResultService.Models;
using ResultService.Services;
using StackExchange.Redis;

namespace ExamPlatform.Tests;

public sealed class ConfigurableExamApiFactory : ExamApiFactory
{
    private readonly Action<IWebHostBuilder> _configure;

    public ConfigurableExamApiFactory(Action<IWebHostBuilder> configure)
    {
        _configure = configure;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        _configure(builder);
    }
}

public class SimulatedOutageRedisProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "get_IsConnected")
            return true;

        if (targetMethod?.Name == "Dispose")
            return null;

        if (targetMethod?.Name == "DisposeAsync")
            return ValueTask.CompletedTask;

        throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Simulated Redis outage in integration test");
    }
}

[Collection("MongoIntegration")]
public class Phase7IntegrationTests : IClassFixture<ExamApiFactory>
{
    private readonly ExamApiFactory _sharedFactory;

    public Phase7IntegrationTests(ExamApiFactory sharedFactory)
    {
        _sharedFactory = sharedFactory;
    }

    private static async Task<(string Token, string UserId, string Email)> SeedAndLoginUserAsync(
        ExamApiFactory factory,
        UserRole role,
        string emailPrefix)
    {
        var client = factory.CreateClient();
        var unique = Guid.NewGuid().ToString("N")[..10];
        var email = $"{emailPrefix}_{unique}@phase7.example.com".ToLowerInvariant();
        var username = $"{emailPrefix}_{unique}".ToLowerInvariant();
        const string password = "StrongPassword123!";

        var regResp = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email,
            userName = username,
            password,
            confirmPassword = password,
            fullName = $"Phase7 {role} {unique}",
            phone = "9876543210",
            role = (int)UserRole.Student
        });
        regResp.EnsureSuccessStatusCode();

        using (var scope = factory.Services.CreateScope())
        {
            var mongo = scope.ServiceProvider.GetRequiredService<AuthService.Services.MongoDbService>();
            var update = Builders<User>.Update
                .Set(u => u.IsApproved, true)
                .Set(u => u.IsEmailVerified, true)
                .Set(u => u.Role, role)
                .Set(u => u.IsActive, true);
            await mongo.Users.UpdateOneAsync(u => u.Email == email, update);
        }

        var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        JsonElement loginJson;
        if (loginResp.StatusCode == HttpStatusCode.Unauthorized && role is UserRole.Admin or UserRole.SuperAdmin)
        {
            var challenge = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
            var enrollTok = challenge.GetProperty("mfaChallengeToken").GetString()!;
            var startResp = await client.PostAsJsonAsync("/api/v1/auth/mfa/enroll/start", new { mfaChallengeToken = enrollTok });
            startResp.EnsureSuccessStatusCode();
            var secret = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
            var confirmResp = await client.PostAsJsonAsync("/api/v1/auth/mfa/enroll/confirm", new
            {
                mfaChallengeToken = enrollTok,
                code = AuthService.Services.TotpHelper.ComputeCode(secret, DateTime.UtcNow)
            });
            confirmResp.EnsureSuccessStatusCode();
            loginJson = await confirmResp.Content.ReadFromJsonAsync<JsonElement>();
        }
        else
        {
            loginResp.EnsureSuccessStatusCode();
            loginJson = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
        }

        var token = loginJson.GetProperty("token").GetString()!;
        var userId = loginJson.GetProperty("user").GetProperty("userId").GetString()!;
        return (token, userId, email);
    }

    [Fact]
    public async Task Phase7_ExamAndQuestionCache_HitAndInvalidateOnWrites()
    {
        var factory = _sharedFactory;

        var (teacherToken, _, _) = await SeedAndLoginUserAsync(factory, UserRole.Teacher, "p7cache_t");
        using var teacherClient = factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Initial Cache Question",
            type = 0,
            options = new[] { new { id = "o1", text = "A" }, new { id = "o2", text = "B" } },
            correctAnswer = "o1",
            marks = 4.0,
            difficultyId = "easy"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/questions/{qId}/publish", null)).EnsureSuccessStatusCode();

        var examResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "CRS-P7",
            title = "Initial Exam Title",
            description = "Cache testing",
            durationMinutes = 30,
            type = 0,
            questionIds = new[] { qId },
            totalMarks = 4,
            passingMarks = 2
        });
        examResp.EnsureSuccessStatusCode();
        var examId = (await examResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{examId}/publish", null)).EnsureSuccessStatusCode();

        var cache = factory.Services.GetRequiredService<IPlatformCache>();
        long hitsBefore = cache.GetStats().Hits;

        // First read populates cache; second read must hit cache
        (await teacherClient.GetAsync($"/api/v1/exams/{examId}")).EnsureSuccessStatusCode();
        (await teacherClient.GetAsync($"/api/v1/exams/{examId}")).EnsureSuccessStatusCode();
        Assert.True(cache.GetStats().Hits > hitsBefore);

        // Question bundle cache hit + O(1) generation invalidation
        long qbGenBefore;
        using (var scope = factory.Services.CreateScope())
        {
            var qSvc = scope.ServiceProvider.GetRequiredService<QuestionService>();
            var firstBundle = await qSvc.GetQuestionsByIdsAsync(new List<string> { qId });
            Assert.Single(firstBundle);
            Assert.Equal("Initial Cache Question", firstBundle[0].QuestionText);

            long hitsBeforeBundle2 = cache.GetStats().Hits;
            var secondBundle = await qSvc.GetQuestionsByIdsAsync(new List<string> { qId });
            Assert.True(cache.GetStats().Hits > hitsBeforeBundle2);
            qbGenBefore = await cache.GetGenerationAsync("qb");
        }

        // Update both Question and Exam via API and verify immediate cache eviction
        var patchExam = await teacherClient.PatchAsJsonAsync($"/api/v1/exams/{examId}", new { title = "Updated Exam Title V2" });
        patchExam.EnsureSuccessStatusCode();

        var patchQ = await teacherClient.PatchAsJsonAsync($"/api/v1/questions/{qId}", new { questionText = "Updated Cache Question V2" });
        patchQ.EnsureSuccessStatusCode();

        var examJson = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}");
        Assert.Equal("Updated Exam Title V2", examJson.GetProperty("title").GetString());

        long qbGenAfter = await cache.GetGenerationAsync("qb");
        Assert.True(qbGenAfter > qbGenBefore);

        using (var scope = factory.Services.CreateScope())
        {
            var qSvc = scope.ServiceProvider.GetRequiredService<QuestionService>();
            var updatedBundle = await qSvc.GetQuestionsByIdsAsync(new List<string> { qId });
            Assert.Equal("Updated Cache Question V2", updatedBundle[0].QuestionText);
        }
    }

    [Fact]
    public async Task Phase7_JwtSecurityStamp_ImmediateRejectionOnRevokeAndDeactivate()
    {
        var factory = _sharedFactory;

        var (adminToken, _, _) = await SeedAndLoginUserAsync(factory, UserRole.Admin, "p7adm");
        var (studentAToken, _, _) = await SeedAndLoginUserAsync(factory, UserRole.Student, "p7stuA");
        var (studentBToken, studentBId, _) = await SeedAndLoginUserAsync(factory, UserRole.Student, "p7stuB");

        using var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        using var stuAClient = factory.CreateClient();
        stuAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentAToken);

        using var stuBClient = factory.CreateClient();
        stuBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentBToken);

        // Active JWT passes initially
        Assert.Equal(HttpStatusCode.OK, (await stuAClient.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await stuBClient.GetAsync("/api/v1/auth/me")).StatusCode);

        // 1. User calls revoke-all-tokens -> existing JWT rejected immediately with 401
        (await stuAClient.PostAsync("/api/v1/auth/revoke-all-tokens", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stuAClient.GetAsync("/api/v1/auth/me")).StatusCode);

        // 2. Admin deactivates Student B -> existing JWT rejected immediately with 401
        (await adminClient.PostAsync($"/api/v1/users/{studentBId}/deactivate", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stuBClient.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Phase7_DistributedRateLimiting_EnforcesPermitLimitOnAuthEndpoints()
    {
        await using var factory = new ConfigurableExamApiFactory(b =>
        {
            b.UseSetting("RateLimiting:AuthPermitLimit", "2");
        });
        await factory.InitializeAsync();

        using var client = factory.CreateClient();
        var badPayload = new { email = "nobody@example.com", password = "WrongPassword1!" };

        var r1 = await client.PostAsJsonAsync("/api/v1/auth/login", badPayload);
        var r2 = await client.PostAsJsonAsync("/api/v1/auth/login", badPayload);
        var r3 = await client.PostAsJsonAsync("/api/v1/auth/login", badPayload);

        Assert.NotEqual(HttpStatusCode.TooManyRequests, r1.StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, r2.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, r3.StatusCode);
        Assert.True(r3.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task Phase7_SlowSmtpStall_DoesNotBlockSubmitHttp_AndEmailDispatchesAsyncViaOutbox()
    {
        await using var factory = new ConfigurableExamApiFactory(b =>
        {
            b.UseSetting("Email:SimulatedDelayMs", "10000");
            b.UseSetting("Worker:RunBackgroundWorkersInApiHost", "false");
        });
        await factory.InitializeAsync();

        var (teacherToken, _, _) = await SeedAndLoginUserAsync(factory, UserRole.Teacher, "p7smtp_t");
        var (studentToken, studentId, _) = await SeedAndLoginUserAsync(factory, UserRole.Student, "p7smtp_s");

        using var teacherClient = factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentClient = factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Fast Submit Question",
            type = 0,
            options = new[] { new { id = "a1", text = "Yes" }, new { id = "a2", text = "No" } },
            correctAnswer = "a1",
            marks = 5.0,
            difficultyId = "easy"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/questions/{qId}/publish", null)).EnsureSuccessStatusCode();

        var examResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "CRS-SMTP",
            title = "Async Notification Exam",
            durationMinutes = 30,
            type = 0,
            questionIds = new[] { qId },
            defaultMarksPerQuestion = 5.0,
            totalMarks = 5,
            passingMarks = 2,
            settings = new { showResultsImmediately = true, enableAutoSubmit = true }
        });
        examResp.EnsureSuccessStatusCode();
        var examId = (await examResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{examId}/activate", null)).EnsureSuccessStatusCode();

        // Warm JIT before timing attempt submit
        await studentClient.GetAsync("/api/v1/auth/me");

        var startResp = await studentClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        startResp.EnsureSuccessStatusCode();
        var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        (await studentClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{qId}/answer", new { selectedOption = "a1" })).EnsureSuccessStatusCode();

        var sw = Stopwatch.StartNew();
        var submitResp = await studentClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null);
        sw.Stop();
        submitResp.EnsureSuccessStatusCode();

        // Must NOT block on the 10,000ms SMTP stall!
        Assert.True(sw.ElapsedMilliseconds < 8500, $"Expected non-blocking submit < 8500ms despite 10000ms SMTP delay, actual: {sw.ElapsedMilliseconds}ms");

        // Publish answer key & results — notification/email dispatch goes via async outbox and MUST NOT block HTTP on the 10s SMTP stall
        var akSw = Stopwatch.StartNew();
        var akResp = await teacherClient.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new[] { new { questionId = qId, correctAnswer = "a1", correctOptions = new[] { "a1" } } },
            autoEvaluate = true,
            publishResults = true
        });
        akSw.Stop();
        akResp.EnsureSuccessStatusCode();
        Assert.True(akSw.ElapsedMilliseconds < 8500, $"Expected non-blocking answer-key evaluation < 8500ms despite 10000ms SMTP delay, actual: {akSw.ElapsedMilliseconds}ms");

        using (var scope = factory.Services.CreateScope())
        {
            var notifDb = scope.ServiceProvider.GetRequiredService<NotificationService.Services.MongoDbService>();
            var notif = await notifDb.Notifications
                .Find(n => n.UserId == studentId && n.Category == NotificationCategory.ResultPublished)
                .FirstOrDefaultAsync();
            Assert.NotNull(notif);
            Assert.Equal(DeliveryStatus.Pending, notif!.EmailStatus);

            var pendingOutbox = await notifDb.NotificationOutbox.CountDocumentsAsync(o => o.Status == OutboxMessageStatus.Pending);
            Assert.True(pendingOutbox >= 1);

            // Execute worker outbox sweep (triggers the 10,000ms simulated SMTP dispatch cleanly in background)
            var notifSvc = scope.ServiceProvider.GetRequiredService<NotificationManagementService>();
            var outboxSw = Stopwatch.StartNew();
            var batch = await notifSvc.ProcessEmailOutboxAsync();
            outboxSw.Stop();
            Assert.True(batch.Succeeded >= 1);
            Assert.True(outboxSw.ElapsedMilliseconds >= 9500, $"Expected outbox dispatch to execute 10000ms SMTP delay off the HTTP path, actual: {outboxSw.ElapsedMilliseconds}ms");

            var updatedNotif = await notifDb.Notifications.Find(n => n.Id == notif.Id).FirstOrDefaultAsync();
            Assert.Equal(DeliveryStatus.Sent, updatedNotif!.EmailStatus);

            var inbox = notifDb.Database.GetCollection<ProcessedMessage>(MongoOutboxProcessor.DefaultProcessedCollection);
            Assert.True(await inbox.Find(p => p.ConsumerName == "NotificationEmailWorker").AnyAsync());
        }
    }

    [Fact]
    public async Task Phase7_OutboxCrashRecovery_InboxIdempotency_And_DeadLetterArchival()
    {
        await using var factory = new ConfigurableExamApiFactory(b =>
        {
            b.UseSetting("Worker:RunBackgroundWorkersInApiHost", "false");
        });
        await factory.InitializeAsync();

        using var scope = factory.Services.CreateScope();
        var notifDb = scope.ServiceProvider.GetRequiredService<NotificationService.Services.MongoDbService>();
        var notifSvc = scope.ServiceProvider.GetRequiredService<NotificationManagementService>();

        // 1. Seed a stale crashed worker lease (Status == Processing && LockedUntilUtc < now)
        var notif = new Notification
        {
            UserId = "crash-user-1",
            Title = "Crash Recovery Notification",
            Message = "Testing atomic lease recovery",
            Channels = new List<NotificationChannel> { NotificationChannel.Email },
            EmailStatus = DeliveryStatus.Pending
        };
        await notifDb.Notifications.InsertOneAsync(notif);

        var crashedMsg = new OutboxMessage
        {
            EventType = nameof(EmailDispatchOutboxPayload),
            PayloadJson = JsonSerializer.Serialize(new EmailDispatchOutboxPayload(
                notif.Id, notif.UserId, "recovered@phase7.example.com", notif.Title, notif.Message)),
            IdempotencyKey = $"CRASH_{notif.Id}",
            Status = OutboxMessageStatus.Processing,
            LockedUntilUtc = DateTime.UtcNow.AddMinutes(-5),
            OccurredOnUtc = DateTime.UtcNow.AddMinutes(-6),
            NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(-6)
        };
        await notifDb.NotificationOutbox.InsertOneAsync(crashedMsg);

        var res1 = await notifSvc.ProcessEmailOutboxAsync();
        Assert.Equal(1, res1.Claimed);
        Assert.Equal(1, res1.Succeeded);

        var afterRecover = await notifDb.Notifications.Find(n => n.Id == notif.Id).FirstOrDefaultAsync();
        Assert.Equal(DeliveryStatus.Sent, afterRecover!.EmailStatus);

        // 2. Simulate duplicate replay after handler already completed -> inbox deduplicates
        await notifDb.NotificationOutbox.UpdateOneAsync(
            o => o.Id == crashedMsg.Id,
            Builders<OutboxMessage>.Update
                .Set(o => o.Status, OutboxMessageStatus.Pending)
                .Set(o => o.NextAttemptAtUtc, DateTime.UtcNow.AddSeconds(-1)));

        var resReplay = await notifSvc.ProcessEmailOutboxAsync();
        Assert.Equal(1, resReplay.Claimed);
        Assert.Equal(1, resReplay.Deduplicated);
        Assert.Equal(0, resReplay.Succeeded);

        // 3. Poison message exhausting max retries moves to dead_letter_outbox
        var poisonMsg = new OutboxMessage
        {
            EventType = nameof(EmailDispatchOutboxPayload),
            PayloadJson = "{corrupted-json",
            IdempotencyKey = "POISON_1",
            Status = OutboxMessageStatus.Pending,
            RetryCount = 4, // 5th failure exceeds maxRetries=5 -> DLQ
            OccurredOnUtc = DateTime.UtcNow.AddMinutes(-1),
            NextAttemptAtUtc = DateTime.UtcNow.AddSeconds(-1)
        };
        await notifDb.NotificationOutbox.InsertOneAsync(poisonMsg);

        var resPoison = await notifSvc.ProcessEmailOutboxAsync(baseRetryDelay: TimeSpan.FromMilliseconds(5));
        Assert.Equal(1, resPoison.DeadLettered);

        var dlqCollection = notifDb.Database.GetCollection<DeadLetterOutboxMessage>(MongoOutboxProcessor.DefaultDeadLetterCollection);
        var dlqRecord = await dlqCollection.Find(d => d.OriginalMessageId == poisonMsg.Id).FirstOrDefaultAsync();
        Assert.NotNull(dlqRecord);
        Assert.False(string.IsNullOrWhiteSpace(dlqRecord!.LastError));

        var poisonState = await notifDb.NotificationOutbox.Find(o => o.Id == poisonMsg.Id).FirstOrDefaultAsync();
        Assert.Equal(OutboxMessageStatus.DeadLettered, poisonState!.Status);
    }

    [Fact]
    public async Task Phase7_RedisOutage_DegradesGracefullyWithout500s_AcrossExamsAuthHeartbeatsAndRateLimit()
    {
        await using var factory = new ConfigurableExamApiFactory(b =>
        {
            b.ConfigureServices(services =>
            {
                services.RemoveAll<IConnectionMultiplexer>();
                services.AddSingleton(_ => DispatchProxy.Create<IConnectionMultiplexer, SimulatedOutageRedisProxy>());
            });
        });
        await factory.InitializeAsync();

        var (teacherToken, _, _) = await SeedAndLoginUserAsync(factory, UserRole.Teacher, "p7red_t");
        var (studentToken, _, _) = await SeedAndLoginUserAsync(factory, UserRole.Student, "p7red_s");

        using var teacherClient = factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);
        using var studentClient = factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // Health ready must not fail with 500/503 when only Redis is degraded
        var readyResp = await teacherClient.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyResp.StatusCode);

        var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Fallback Question",
            type = 0,
            options = new[] { new { id = "q1", text = "1" }, new { id = "q2", text = "2" } },
            correctAnswer = "q1",
            marks = 2.0,
            difficultyId = "easy"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var examResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "CRS-FAIL",
            title = "Redis Outage Exam",
            durationMinutes = 30,
            type = 0,
            questionIds = new[] { qId },
            totalMarks = 2,
            passingMarks = 1
        });
        examResp.EnsureSuccessStatusCode();
        var examId = (await examResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{examId}/activate", null)).EnsureSuccessStatusCode();

        // Repeated reads during Redis outage succeed via MongoDB/local cache fallback
        (await studentClient.GetAsync($"/api/v1/exams/{examId}")).EnsureSuccessStatusCode();
        (await studentClient.GetAsync("/api/v1/auth/me")).EnsureSuccessStatusCode();

        // Proctoring session + heartbeat also succeed cleanly during Redis outage
        var startResp = await studentClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        startResp.EnsureSuccessStatusCode();
        var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        var procStart = await studentClient.PostAsJsonAsync("/api/v1/proctoring/start", new { attemptId, examId });
        procStart.EnsureSuccessStatusCode();
        var sessionId = (await procStart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session").GetProperty("id").GetString()!;

        var hbResp = await studentClient.PostAsJsonAsync($"/api/v1/proctoring/session/{sessionId}/heartbeat", new
        {
            tabFocused = true,
            cameraActive = true,
            micActive = true
        });
        hbResp.EnsureSuccessStatusCode();

        var cacheStats = factory.Services.GetRequiredService<IPlatformCache>().GetStats();
        Assert.True(cacheStats.RedisConfigured);
        Assert.False(cacheStats.RedisAvailable);
        Assert.True(cacheStats.RedisErrors > 0);
        Assert.True(cacheStats.FallbackServed > 0);
    }

    [Fact]
    public async Task Phase7_BackgroundJobs_ExecuteAsyncCsvImport_AnalyticsProjection_Certificates_And_ProctoringRollup()
    {
        await using var factory = new ConfigurableExamApiFactory(b =>
        {
            b.UseSetting("Worker:RunBackgroundWorkersInApiHost", "false");
        });
        await factory.InitializeAsync();

        var (teacherToken, _, _) = await SeedAndLoginUserAsync(factory, UserRole.Teacher, "p7job_t");
        var (studentToken, _, _) = await SeedAndLoginUserAsync(factory, UserRole.Student, "p7job_s");

        using var teacherClient = factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);
        using var studentClient = factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 1. Async CSV Question Import -> 202 Accepted + worker processes job + questions appear
        var tplBytes = await teacherClient.GetByteArrayAsync("/api/v1/questions/import/template");
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(tplBytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("text/csv");
        form.Add(fileContent, "file", "import_async.csv");

        var csvResp = await teacherClient.PostAsync("/api/v1/questions/import/csv?asyncMode=true", form);
        Assert.Equal(HttpStatusCode.Accepted, csvResp.StatusCode);
        var csvJson = await csvResp.Content.ReadFromJsonAsync<JsonElement>();
        var csvJobId = csvJson.GetProperty("jobId").GetString()!;

        var worker = ActivatorUtilities.CreateInstance<BackgroundJobWorker>(factory.Services);
        var sweep1 = await worker.RunSweepAsync();
        Assert.True(sweep1.Succeeded >= 1);

        var jobStatus = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/questions/import/jobs/{csvJobId}");
        Assert.Equal("Processed", jobStatus.GetProperty("status").GetString());
        Assert.Contains("importedCount", jobStatus.GetProperty("resultSummaryJson").GetString()!, StringComparison.OrdinalIgnoreCase);

        // 2. Exam + Proctoring Heartbeat + EndSession + Submit -> Worker runs AnalyticsProjection, CertificatePregenerate & ProctoringRiskRollup
        var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Job Pipeline Q1",
            type = 0,
            options = new[] { new { id = "y", text = "Yes" }, new { id = "n", text = "No" } },
            correctAnswer = "y",
            marks = 10.0,
            difficultyId = "easy"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/questions/{qId}/publish", null)).EnsureSuccessStatusCode();

        var examResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "CRS-JOB",
            title = "Worker Pipeline Exam",
            durationMinutes = 30,
            type = 0,
            questionIds = new[] { qId },
            totalMarks = 10,
            passingMarks = 5,
            settings = new { showResultsImmediately = true, requireProctoring = true, enableAutoSubmit = true }
        });
        examResp.EnsureSuccessStatusCode();
        var examId = (await examResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{examId}/activate", null)).EnsureSuccessStatusCode();

        var startResp = await studentClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        startResp.EnsureSuccessStatusCode();
        var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        var procStart = await studentClient.PostAsJsonAsync("/api/v1/proctoring/start", new { attemptId, examId });
        procStart.EnsureSuccessStatusCode();
        var sessionId = (await procStart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session").GetProperty("id").GetString()!;

        (await studentClient.PostAsJsonAsync($"/api/v1/proctoring/session/{sessionId}/heartbeat", new { tabFocused = true })).EnsureSuccessStatusCode();
        (await studentClient.PostAsync($"/api/v1/proctoring/session/{sessionId}/end", null)).EnsureSuccessStatusCode();
        (await studentClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{qId}/answer", new { selectedOption = "y" })).EnsureSuccessStatusCode();
        (await studentClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();

        (await teacherClient.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new[] { new { questionId = qId, correctAnswer = "y", correctOptions = new[] { "y" } } },
            autoEvaluate = true,
            publishResults = true
        })).EnsureSuccessStatusCode();

        var sweep2 = await worker.RunSweepAsync();
        Assert.True(sweep2.Succeeded >= 3); // ProctoringRiskRollup + AnalyticsProjectExam + CertificatePregenerate

        using (var scope = factory.Services.CreateScope())
        {
            var analyticsDb = scope.ServiceProvider.GetRequiredService<AnalyticsService.Services.MongoDbService>();
            var proj = await analyticsDb.ExamProjections.Find(p => p.ExamId == examId).FirstOrDefaultAsync();
            Assert.NotNull(proj);

            var resultDb = scope.ServiceProvider.GetRequiredService<ResultService.Services.MongoDbService>();
            var cert = await resultDb.Certificates.Find(c => c.ExamId == examId).FirstOrDefaultAsync();
            Assert.NotNull(cert);

            var dlResp = await studentClient.GetAsync($"/api/v1/certificates/{cert!.Id}/download");
            dlResp.EnsureSuccessStatusCode();
            var pdfBytes = await dlResp.Content.ReadAsByteArrayAsync();
            Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(pdfBytes));
        }
    }
}
