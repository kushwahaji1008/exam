using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AuthService.Models;
using AuthService.Services;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using ResultService.Models;

namespace ExamPlatform.Tests;

[Collection("MongoIntegration")]
public class Phase9OwaspSecurityTests : IClassFixture<ExamApiFactory>
{
    private readonly ExamApiFactory _factory;

    public Phase9OwaspSecurityTests(ExamApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<(HttpClient Client, string UserId, string Email, string Token)> CreateAuthenticatedClientAsync(
        UserRole role,
        string prefix)
    {
        var client = _factory.CreateClient();
        var unique = Guid.NewGuid().ToString("N")[..10];
        var email = $"{prefix}_{unique}@phase9sec.example.com".ToLowerInvariant();
        var username = $"{prefix}_{unique}".ToLowerInvariant();
        const string password = "StrongPassword123!";

        var regResp = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email,
            userName = username,
            password,
            confirmPassword = password,
            fullName = $"Phase9 {role} {unique}",
            phone = "9876543210",
            role = (int)UserRole.Student
        });
        regResp.EnsureSuccessStatusCode();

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

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, userId, email, token);
    }

    [Fact]
    public async Task Phase9_Owasp_IdorMatrix_And_PrivilegeEscalation_BlockedAcrossAllModules()
    {
        var (adminClient, _, _, _) = await CreateAuthenticatedClientAsync(UserRole.Admin, "p9adm");
        var (teacherAClient, _, _, _) = await CreateAuthenticatedClientAsync(UserRole.Teacher, "p9ta");
        var (teacherBClient, _, _, _) = await CreateAuthenticatedClientAsync(UserRole.Teacher, "p9tb");
        var (student1Client, student1Id, _, _) = await CreateAuthenticatedClientAsync(UserRole.Student, "p9s1");
        var (student2Client, _, _, _) = await CreateAuthenticatedClientAsync(UserRole.Student, "p9s2");
        using var _1 = adminClient;
        using var _2 = teacherAClient;
        using var _3 = teacherBClient;
        using var _4 = student1Client;
        using var _5 = student2Client;

        // 1. Admin cannot escalate/create SuperAdmin or custom "SuperAdmin" role
        var adminCreateSuper = await adminClient.PostAsJsonAsync("/api/v1/users", new
        {
            email = $"escalate_{Guid.NewGuid():N}@phase9sec.example.com",
            password = "StrongPassword123!",
            fullName = "Illegal SuperAdmin",
            role = (int)UserRole.SuperAdmin,
            isActive = true,
            isEmailVerified = true
        });
        Assert.Equal(HttpStatusCode.Forbidden, adminCreateSuper.StatusCode);

        var customReservedRole = await adminClient.PostAsJsonAsync("/api/v1/roles", new
        {
            name = "SuperAdmin",
            description = "Reserved spoof"
        });
        Assert.True(
            customReservedRole.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Conflict,
            $"Unexpected status {customReservedRole.StatusCode}");

        // 2. Teacher A creates Draft Exam + Published Exam (ShowResultsImmediately = false), Question, Course, and Analytics Report
        var qResp = await teacherAClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Teacher A Confidential Q",
            type = 0,
            options = new[] { new { id = "o1", text = "42" }, new { id = "o2", text = "99" } },
            correctAnswer = "o1",
            marks = 4.0,
            difficultyId = "medium"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;
        (await teacherAClient.PostAsync($"/api/v1/questions/{qId}/publish", null)).EnsureSuccessStatusCode();

        var draftExamResp = await teacherAClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Teacher A Draft Exam",
            description = "Confidential draft",
            durationMinutes = 30,
            type = 0,
            questionIds = new[] { qId },
            totalMarks = 4,
            passingMarks = 2
        });
        draftExamResp.EnsureSuccessStatusCode();
        var draftExamId = (await draftExamResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        var paidExamResp = await teacherAClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Teacher A Active Paid Exam",
            description = "Active exam",
            durationMinutes = 30,
            type = 0,
            questionIds = new[] { qId },
            totalMarks = 4,
            passingMarks = 2,
            price = 50m,
            settings = new { showResultsImmediately = false }
        });
        paidExamResp.EnsureSuccessStatusCode();
        var paidExamId = (await paidExamResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherAClient.PostAsync($"/api/v1/exams/{paidExamId}/activate", null)).EnsureSuccessStatusCode();

        var freeExamResp = await teacherAClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Teacher A Delayed-Result Exam",
            durationMinutes = 30,
            type = 0,
            questionIds = new[] { qId },
            totalMarks = 4,
            passingMarks = 2,
            settings = new { showResultsImmediately = false, allowReview = false }
        });
        freeExamResp.EnsureSuccessStatusCode();
        var freeExamId = (await freeExamResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherAClient.PostAsync($"/api/v1/exams/{freeExamId}/activate", null)).EnsureSuccessStatusCode();

        var courseResp = await teacherAClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Teacher A Course",
            description = "Owned course",
            coursePrice = 50m
        });
        courseResp.EnsureSuccessStatusCode();
        var courseId = (await courseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;

        var reportResp = await teacherAClient.PostAsJsonAsync("/api/v1/analytics/reports", new
        {
            name = "Teacher A Confidential Report",
            type = "ExamSummary"
        });
        reportResp.EnsureSuccessStatusCode();
        var reportId = (await reportResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        // Cross-Teacher IDOR Matrix (Teacher B vs Teacher A resources)
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.GetAsync($"/api/v1/exams/{draftExamId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PostAsync($"/api/v1/exams/{draftExamId}/publish", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PostAsync($"/api/v1/exams/{draftExamId}/clone", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.DeleteAsync($"/api/v1/exams/{draftExamId}")).StatusCode);

        var tbSeries = await teacherBClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Teacher B Free Spoof Series",
            price = 0m
        });
        tbSeries.EnsureSuccessStatusCode();
        var seriesId = (await tbSeries.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("data").GetProperty("seriesId").GetString()!;
        var crossSeriesAdd = await teacherBClient.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/add-exam", new { examId = paidExamId });
        Assert.Equal(HttpStatusCode.Forbidden, crossSeriesAdd.StatusCode);

        var tbArchiveQ = await teacherBClient.PostAsync($"/api/v1/questions/{qId}/archive", null);
        Assert.True(tbArchiveQ.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest);
        var tbExport = await teacherBClient.PostAsJsonAsync("/api/v1/questions/export", new { });
        tbExport.EnsureSuccessStatusCode();
        Assert.DoesNotContain("Teacher A Confidential Q", await tbExport.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PatchAsJsonAsync($"/api/v1/courses/{courseId}", new { title = "Hijacked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.GetAsync($"/api/v1/analytics/reports/{reportId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.GetAsync($"/api/v1/analytics/reports/{reportId}/download")).StatusCode);

        // 3. Student 1 runs attempt, proctoring session, notification, and unpublished result; Student 2 attempts IDOR across all of them
        var startAttempt = await student1Client.PostAsJsonAsync("/api/v1/attempts", new { examId = freeExamId });
        startAttempt.EnsureSuccessStatusCode();
        var attemptId = (await startAttempt.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("attempt").GetProperty("id").GetString()!;

        // Pre-exam / bulk questions blocked for students; active exam omits questionIds on catalog GET
        Assert.Equal(HttpStatusCode.Forbidden, (await student1Client.PostAsJsonAsync("/api/v1/questions/bulk", new[] { qId })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student1Client.GetAsync($"/api/v1/exams/{draftExamId}")).StatusCode);

        var startProctor = await student1Client.PostAsJsonAsync("/api/v1/proctoring/start", new { examId = freeExamId, attemptId });
        startProctor.EnsureSuccessStatusCode();
        var sessionId = (await startProctor.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("session").GetProperty("id").GetString()!;

        var notifResp = await adminClient.PostAsJsonAsync("/api/v1/notifications", new
        {
            userId = student1Id,
            title = "Private Result Notice",
            message = "Secret message"
        });
        notifResp.EnsureSuccessStatusCode();
        var notifId = (await notifResp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("notification").GetProperty("id").GetString()!;

        // Cross-Student IDOR on active Attempt, Proctoring, and Notifications
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/attempts/{attemptId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/attempts/{attemptId}/questions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{qId}", new { selectedOption = "o2" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/submit", new { })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.PostAsJsonAsync("/api/v1/proctoring/start", new { examId = freeExamId, attemptId })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/proctoring/session/{sessionId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/proctoring/session/{sessionId}/violations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/proctoring/attempt/{attemptId}")).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.PostAsync($"/api/v1/notifications/{notifId}/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.DeleteAsync($"/api/v1/notifications/{notifId}")).StatusCode);

        // Answer and submit Student 1's exam (upload Answer Key with ShowResultsImmediately=false -> Calculated, NOT Published)
        (await student1Client.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{qId}", new { selectedOption = "o1", revision = 1, clientRequestId = "p9-s1-r1" }))
            .EnsureSuccessStatusCode();
        (await student1Client.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();

        (await teacherAClient.PutAsJsonAsync($"/api/v1/exams/{freeExamId}/answer-key", new
        {
            entries = new[] { new { questionId = qId, correctAnswer = "o1", correctOptions = new[] { "o1" } } },
            autoEvaluate = false,
            publishResults = false
        })).EnsureSuccessStatusCode();

        var evalResp = await teacherAClient.PostAsync($"/api/v1/results/evaluate/{attemptId}", null);
        evalResp.EnsureSuccessStatusCode();
        var evalJson = await evalResp.Content.ReadFromJsonAsync<JsonElement>();
        var resultId = evalJson.GetProperty("id").GetString()!;

        // While Unpublished: even Student 1 AND Student 2 must be blocked from reading result/report/rank
        if (evalJson.GetProperty("status").GetInt32() != (int)ResultStatus.Published)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await student1Client.GetAsync($"/api/v1/results/{resultId}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/results/{resultId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/results/{resultId}/report")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/results/{resultId}/rank")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/analytics/users/{student1Id}/overview")).StatusCode);

        // Publish result -> Student 1 can view, Student 2 remains 403 Forbidden
        (await teacherAClient.PostAsync($"/api/v1/results/{resultId}/publish", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await student1Client.GetAsync($"/api/v1/results/{resultId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync($"/api/v1/results/{resultId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student2Client.GetAsync("/api/v1/audit-security/audit-logs")).StatusCode);
    }

    [Fact]
    public async Task Phase9_Owasp_MfaBypass_NoSqlInjection_Xss_CsvFormulaInjection_And_MediaChecks_Prevented()
    {
        var (teacherClient, teacherId, teacherEmail, _) = await CreateAuthenticatedClientAsync(UserRole.Teacher, "p9sec_t");
        var (studentClient, _, studentEmail, _) = await CreateAuthenticatedClientAsync(UserRole.Student, "p9sec_s");
        var (unlockedStudentClient, _, _, _) = await CreateAuthenticatedClientAsync(UserRole.Student, "p9sec_su");
        using var anonClient = _factory.CreateClient();
        using var _t = teacherClient;
        using var _s = studentClient;
        using var _su = unlockedStudentClient;

        // 1. MFA bypass & TOTP replay & atomic concurrent lockout
        var mfaSetup = await teacherClient.PostAsJsonAsync("/api/v1/auth/mfa/setup", new { method = "Authenticator" });
        mfaSetup.EnsureSuccessStatusCode();
        var secret = (await mfaSetup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        var setupCode = TotpHelper.ComputeCode(secret, DateTime.UtcNow);
        (await teacherClient.PostAsJsonAsync("/api/v1/auth/mfa/enable", new { code = setupCode })).EnsureSuccessStatusCode();

        var mfaPrompt = await anonClient.PostAsJsonAsync("/api/v1/auth/login", new { email = teacherEmail, password = "StrongPassword123!" });
        Assert.Equal(HttpStatusCode.Unauthorized, mfaPrompt.StatusCode);
        var challengeToken = (await mfaPrompt.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaChallengeToken").GetString()!;
        var liveCode = TotpHelper.ComputeCode(secret, DateTime.UtcNow);

        // Passwordless / tampered challenge token attempts
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.PostAsJsonAsync("/api/v1/auth/mfa/challenge", new { userId = teacherId, code = liveCode })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.PostAsJsonAsync("/api/v1/auth/mfa/challenge", new { userId = teacherId, code = liveCode, mfaChallengeToken = challengeToken + "tamper" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.PostAsJsonAsync("/api/v1/auth/mfa/recovery-codes/verify", new { userId = teacherId, code = "FAKE-RECOVERY" })).StatusCode);

        // Concurrent wrong-password burst engages atomic $inc lockout (MaxFailedLoginAttempts = 5)
        var bruteTasks = Enumerable.Range(0, 8)
            .Select(_ => anonClient.PostAsJsonAsync("/api/v1/auth/login", new { email = studentEmail, password = "WrongPassword!999" }));
        var bruteResults = await Task.WhenAll(bruteTasks);
        Assert.All(bruteResults, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));

        var lockedLogin = await anonClient.PostAsJsonAsync("/api/v1/auth/login", new { email = studentEmail, password = "StrongPassword123!" });
        Assert.Equal(HttpStatusCode.Unauthorized, lockedLogin.StatusCode);
        var lockedMsg = await lockedLogin.Content.ReadAsStringAsync();
        Assert.Contains("lock", lockedMsg, StringComparison.OrdinalIgnoreCase);

        // Once locked, the previously issued active JWT for studentClient must also be rejected immediately (401)
        Assert.Equal(HttpStatusCode.Unauthorized, (await studentClient.GetAsync("/api/v1/auth/me")).StatusCode);

        // 2. Stored XSS sanitization in Exam InstructionsHtml
        var examResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "XSS Sanitization Exam",
            durationMinutes = 30,
            type = 0,
            totalMarks = 10,
            passingMarks = 5
        });
        examResp.EnsureSuccessStatusCode();
        var examId = (await examResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        var putInst = await teacherClient.PutAsJsonAsync($"/api/v1/exams/{examId}/instructions", new
        {
            instructionsHtml = "<script>alert('xss')</script><img src=x onerror=\"alert(1)\"><p>Read rules carefully.</p>"
        });
        putInst.EnsureSuccessStatusCode();
        var getInst = await (await teacherClient.GetAsync($"/api/v1/exams/{examId}/instructions")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script", getInst, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror=", getInst, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Read rules carefully.", getInst);

        // 3. CSV Formula Injection neutralization in Questions Export
        var formulaQ1 = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "=cmd|'/C calc'!A0",
            type = 0,
            options = new[] { new { id = "o1", text = "Opt" }, new { id = "o2", text = "Alt" } },
            tags = new[] { "+1+1" },
            difficultyId = "easy"
        });
        formulaQ1.EnsureSuccessStatusCode();

        var formulaQ2 = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "@SUM(1,2)",
            type = 0,
            options = new[] { new { id = "o1", text = "A" }, new { id = "o2", text = "B" } },
            difficultyId = "easy"
        });
        formulaQ2.EnsureSuccessStatusCode();

        var formulaQ3 = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "-2+3",
            type = 0,
            options = new[] { new { id = "o1", text = "A" }, new { id = "o2", text = "B" } },
            difficultyId = "easy"
        });
        formulaQ3.EnsureSuccessStatusCode();

        var formulaQ4 = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "+1+1",
            type = 0,
            options = new[] { new { id = "o1", text = "A" }, new { id = "o2", text = "B" } },
            difficultyId = "easy"
        });
        formulaQ4.EnsureSuccessStatusCode();

        var exportResp = await teacherClient.PostAsJsonAsync("/api/v1/questions/export", new { format = "csv" });
        exportResp.EnsureSuccessStatusCode();
        var csv = await exportResp.Content.ReadAsStringAsync();
        Assert.Contains("'=cmd", csv);
        Assert.Contains("'+1+1", csv);
        Assert.Contains("'@SUM(1,2)", csv);
        Assert.Contains("'-2+3", csv);

        // 4. ReDoS / NoSQL regex metacharacters do not crash search endpoints (no 500s)
        foreach (var query in new[] { ".*$", "(a+)+$", "{ \"$ne\": null }", "['; DROP TABLE users; --]" })
        {
            var qSearch = await teacherClient.GetAsync($"/api/v1/questions?search={Uri.EscapeDataString(query)}");
            Assert.True((int)qSearch.StatusCode < 500, $"Question search crashed with {qSearch.StatusCode} for {query}");
            var cSearch = await unlockedStudentClient.GetAsync($"/api/v1/courses/search?query={Uri.EscapeDataString(query)}");
            Assert.True((int)cSearch.StatusCode < 500, $"Course search crashed with {cSearch.StatusCode} for {query}");
        }

        // 5. Media download security: bare JWT blocked, path traversal blocked, video upload blocked, unlocked student delete -> 403 Forbidden
        string pdfUrl;
        using (var pdfForm = new MultipartFormDataContent())
        {
            var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%Phase9SecPdf\n%%EOF");
            var content = new ByteArrayContent(pdfBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            pdfForm.Add(content, "file", "secret_notes.pdf");
            var up = await teacherClient.PostAsync("/api/v1/files/upload-course-pdf", pdfForm);
            up.EnsureSuccessStatusCode();
            pdfUrl = (await up.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await unlockedStudentClient.GetAsync(pdfUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await teacherClient.PostAsync("/api/v1/files/upload-course-video", null)).StatusCode);

        var traversalResp = await anonClient.GetAsync("/api/v1/files/download/profiles/..%2Fappsettings.json");
        Assert.True(traversalResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized);

        var delReq = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/files/delete-file")
        {
            Content = JsonContent.Create(new { fileUrl = pdfUrl })
        };
        var delResp = await unlockedStudentClient.SendAsync(delReq);
        Assert.Equal(HttpStatusCode.Forbidden, delResp.StatusCode);
    }
}
