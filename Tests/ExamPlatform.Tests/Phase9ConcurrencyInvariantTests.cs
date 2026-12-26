using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthService.Models;
using ExamAttemptService.Models;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using WalletService.Domain;
using WalletService.Services;

namespace ExamPlatform.Tests;

[Collection("MongoIntegration")]
public class Phase9ConcurrencyInvariantTests : IClassFixture<ExamApiFactory>
{
    private readonly ExamApiFactory _factory;

    public Phase9ConcurrencyInvariantTests(ExamApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<(HttpClient Client, string UserId, string Email, string Token, string RefreshToken)> CreateUserClientAsync(
        UserRole role,
        string prefix)
    {
        var client = _factory.CreateClient();
        var unique = Guid.NewGuid().ToString("N")[..10];
        var email = $"{prefix}_{unique}@phase9load.example.com".ToLowerInvariant();
        var username = $"{prefix}_{unique}".ToLowerInvariant();
        const string password = "StrongPassword123!";

        (await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email,
            userName = username,
            password,
            confirmPassword = password,
            fullName = $"Phase9 {role} {unique}",
            phone = "9876543210",
            role = (int)UserRole.Student
        })).EnsureSuccessStatusCode();

        using (var scope = _factory.Services.CreateScope())
        {
            var mongo = scope.ServiceProvider.GetRequiredService<AuthService.Services.MongoDbService>();
            await mongo.Users.UpdateOneAsync(
                u => u.Email == email,
                Builders<User>.Update
                    .Set(u => u.IsApproved, true)
                    .Set(u => u.IsEmailVerified, true)
                    .Set(u => u.Role, role)
                    .Set(u => u.IsActive, true));
        }

        var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        JsonElement json;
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
            json = await confirmResp.Content.ReadFromJsonAsync<JsonElement>();
        }
        else
        {
            loginResp.EnsureSuccessStatusCode();
            json = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
        }
        var token = json.GetProperty("token").GetString()!;
        var refresh = json.GetProperty("refreshToken").GetString()!;
        var userId = json.GetProperty("user").GetProperty("userId").GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, userId, email, token, refresh);
    }

    [Fact]
    public async Task Phase9_ConcurrentExamDelivery_Revisions_IdempotentReplays_And_SimultaneousSubmits_ZeroLostAnswersAndZeroDuplicateResults()
    {
        var (teacherClient, _, _, _, _) = await CreateUserClientAsync(UserRole.Teacher, "p9exam_t");
        using var _t = teacherClient;

        // Seed 5 published questions
        var qIds = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
            {
                questionText = $"Phase 9 Concurrent Q{i + 1}",
                type = 0,
                options = new[] { new { id = "A", text = "Right" }, new { id = "B", text = "Wrong" } },
                correctAnswer = "A",
                marks = 4.0,
                difficultyId = "easy"
            });
            qResp.EnsureSuccessStatusCode();
            var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;
            (await teacherClient.PostAsync($"/api/v1/questions/{qId}/publish", null)).EnsureSuccessStatusCode();
            qIds.Add(qId);
        }

        var examResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Phase 9 Concurrent Student Exam",
            durationMinutes = 45,
            type = 0,
            questionIds = qIds,
            totalMarks = 20,
            passingMarks = 8,
            settings = new { showResultsImmediately = true }
        });
        examResp.EnsureSuccessStatusCode();
        var examId = (await examResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{examId}/activate", null)).EnsureSuccessStatusCode();

        const int studentCount = 5;
        var students = new List<(HttpClient Client, string UserId, string Email, string Token, string RefreshToken)>();
        for (int s = 0; s < studentCount; s++)
        {
            students.Add(await CreateUserClientAsync(UserRole.Student, $"p9stu{s}"));
        }

        try
        {
            // Run full exam workflow concurrently across all students
            var attemptIds = await Task.WhenAll(students.Select(async stu =>
            {
                // Simultaneous token refresh + exam start + questions fetch
                var refResp = await stu.Client.PostAsJsonAsync("/api/v1/auth/refresh-token", new
                {
                    token = stu.Token,
                    refreshToken = stu.RefreshToken
                });
                Assert.True((int)refResp.StatusCode < 500);
                if (refResp.IsSuccessStatusCode)
                {
                    var refJson = await refResp.Content.ReadFromJsonAsync<JsonElement>();
                    stu.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", refJson.GetProperty("token").GetString()!);
                }

                var startResp = await stu.Client.PostAsJsonAsync("/api/v1/attempts", new { examId });
                Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);
                var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>())
                    .GetProperty("attempt").GetProperty("id").GetString()!;

                var qsResp = await stu.Client.GetAsync($"/api/v1/attempts/{attemptId}/questions");
                Assert.Equal(HttpStatusCode.OK, qsResp.StatusCode);

                // Concurrent out-of-order autosaves + offline retry replay per question
                foreach (var qId in qIds)
                {
                    var keyHigh = $"key-{attemptId}-{qId}-rev3";
                    var highTask = stu.Client.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{qId}", new
                    {
                        selectedOption = "A",
                        revision = 3L,
                        clientRequestId = keyHigh
                    });
                    var lowTask = stu.Client.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{qId}", new
                    {
                        selectedOption = "B",
                        revision = 1L,
                        clientRequestId = $"key-{attemptId}-{qId}-rev1"
                    });

                    var pair = await Task.WhenAll(highTask, lowTask);
                    Assert.All(pair, r => Assert.True((int)r.StatusCode < 500));
                    Assert.Equal(HttpStatusCode.OK, pair[0].StatusCode);

                    // Offline reconnect replay with identical ClientRequestId
                    var replay = await stu.Client.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{qId}", new
                    {
                        selectedOption = "A",
                        revision = 3L,
                        clientRequestId = keyHigh
                    });
                    Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                    var replayJson = await replay.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.True(replayJson.GetProperty("idempotentReplay").GetBoolean());
                }

                // Simultaneous duplicate submit burst (5 concurrent POST /submit per student)
                var submitBurst = await Task.WhenAll(
                    Enumerable.Range(0, 5).Select(_ => stu.Client.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)));
                Assert.All(submitBurst, r => Assert.True((int)r.StatusCode < 500));
                Assert.Contains(submitBurst, r => r.StatusCode == HttpStatusCode.OK);

                return attemptId;
            }));

            // Verify invariants in database: 0 lost acknowledged answers, 0 duplicate results, highest revision "A" preserved
            using var scope = _factory.Services.CreateScope();
            var attemptDb = scope.ServiceProvider.GetRequiredService<ExamAttemptService.Services.MongoDbService>();
            var resultDb = scope.ServiceProvider.GetRequiredService<ResultService.Services.MongoDbService>();

            foreach (var attemptId in attemptIds)
            {
                var hydrated = await attemptDb.ExamAttempts.Find(a => a.Id == attemptId).FirstAsync();
                Assert.True(hydrated.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated);
                Assert.Equal(5, hydrated.Answers.Count);
                Assert.All(hydrated.Answers, ans => Assert.Equal("A", ans.SelectedOption));

                var resultsCount = await resultDb.Results.CountDocumentsAsync(r => r.AttemptId == attemptId);
                Assert.Equal(1, resultsCount);
            }
        }
        finally
        {
            foreach (var s in students) s.Client.Dispose();
        }
    }

    [Fact]
    public async Task Phase9_ConcurrentWalletDoubleSpend_And_OverdueDeadlineRecovery_PreserveAllInvariants()
    {
        var (teacherClient, _, _, _, _) = await CreateUserClientAsync(UserRole.Teacher, "p9wal_t");
        var (studentClient, studentId, _, _, _) = await CreateUserClientAsync(UserRole.Student, "p9wal_s");
        using var _t = teacherClient;
        using var _s = studentClient;

        // 1. Create an 80-coin course and 80-coin exam; fund student with 100 coins
        var courseResp = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Phase 9 80-Coin Course",
            description = "Double-spend check",
            coursePrice = 80m
        });
        courseResp.EnsureSuccessStatusCode();
        var courseId = (await courseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();

        var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Paid exam Q",
            type = 0,
            options = new[] { new { id = "o1", text = "Yes" }, new { id = "o2", text = "No" } },
            correctAnswer = "o1",
            marks = 4.0,
            difficultyId = "easy"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var examResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Phase 9 80-Coin Series Exam",
            durationMinutes = 30,
            type = 0,
            questionIds = new[] { qId },
            totalMarks = 4,
            passingMarks = 2
        });
        examResp.EnsureSuccessStatusCode();
        var examId = (await examResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{examId}/activate", null)).EnsureSuccessStatusCode();

        var seriesResp = await teacherClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Phase 9 80-Coin Series",
            description = "Double-spend check",
            price = 80m,
            isPublished = true,
            examIds = new[] { examId }
        });
        seriesResp.EnsureSuccessStatusCode();
        var seriesId = (await seriesResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        using (var scope = _factory.Services.CreateScope())
        {
            var walletMgr = scope.ServiceProvider.GetRequiredService<WalletManager>();
            var credit = await walletMgr.CreditAsync(studentId, 100m, $"p9_seed_{Guid.NewGuid():N}", "Seed", "Phase9 load fund");
            Assert.True(credit.Success);
        }

        // Fire 30 simultaneous checkout attempts across course & series
        var raceTasks = Enumerable.Range(0, 30).Select(i => i % 2 == 0
            ? studentClient.PostAsJsonAsync("/api/v1/Enrollment/buy", new { courseId })
            : studentClient.PostAsJsonAsync("/api/v1/Enrollment/buy-series", new { seriesId }));
        var raceResponses = await Task.WhenAll(raceTasks);

        Assert.Equal(1, raceResponses.Count(r => r.IsSuccessStatusCode));
        Assert.Equal(29, raceResponses.Count(r => r.StatusCode == HttpStatusCode.BadRequest));

        var balJson = await studentClient.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(20m, balJson.GetProperty("balance").GetDecimal());

        using (var scope = _factory.Services.CreateScope())
        {
            var walletDb = scope.ServiceProvider.GetRequiredService<WalletService.Services.MongoDbService>();
            var txns = await walletDb.WalletTransactions.Find(t => t.UserId == studentId).ToListAsync();
            Assert.Equal(20m, WalletDomainRules.ComputeLedgerBalance(0m, txns));
            Assert.Single(txns, t => t.Type == "DEBIT");
        }

        // 2. Verify missed deadline expiration recovery on an active overdue attempt
        var freeExamResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Phase 9 Deadline Recovery Exam",
            durationMinutes = 30,
            type = 0,
            questionIds = new[] { qId },
            totalMarks = 4,
            passingMarks = 2
        });
        freeExamResp.EnsureSuccessStatusCode();
        var freeExamId = (await freeExamResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{freeExamId}/activate", null)).EnsureSuccessStatusCode();

        var startResp = await studentClient.PostAsJsonAsync("/api/v1/attempts", new { examId = freeExamId });
        startResp.EnsureSuccessStatusCode();
        var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("attempt").GetProperty("id").GetString()!;

        using (var scope = _factory.Services.CreateScope())
        {
            var attemptDb = scope.ServiceProvider.GetRequiredService<ExamAttemptService.Services.MongoDbService>();
            await attemptDb.ExamAttempts.UpdateOneAsync(
                a => a.Id == attemptId,
                Builders<ExamAttempt>.Update.Set(a => a.ExpiresAt, DateTime.UtcNow.AddMinutes(-10)));

            var attemptMgr = scope.ServiceProvider.GetRequiredService<ExamAttemptService.Services.AttemptManagementService>();
            int expiredCount = await attemptMgr.ProcessExpiredAttemptsAsync();
            Assert.True(expiredCount >= 1);

            var updated = await attemptDb.ExamAttempts.Find(a => a.Id == attemptId).FirstAsync();
            Assert.True(updated.Status is AttemptStatus.Expired or AttemptStatus.Submitted or AttemptStatus.Evaluated);
        }
    }
}
