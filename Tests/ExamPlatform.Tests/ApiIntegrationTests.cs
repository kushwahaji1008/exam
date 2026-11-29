using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AuthService.Models;
using AuthService.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace ExamPlatform.Tests;

public class ExamApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string TestInternalKey = "IntegrationTestInternalKey_987654321!";
    public string DbPrefix { get; } = $"itest_{Guid.NewGuid():N}"[..16];
    public string TempStorageRoot { get; } = Path.Combine(Path.GetTempPath(), $"examsln_uploads_{Guid.NewGuid():N}");

    private static readonly string[] DbSuffixes =
    {
        "auth", "exam", "result", "attempt", "notification", "question",
        "proctoring", "video", "course", "enrollment", "wallet", "analytics"
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("MongoDb:AuthDatabase", $"{DbPrefix}_auth");
        builder.UseSetting("MongoDb:ExamDatabase", $"{DbPrefix}_exam");
        builder.UseSetting("MongoDb:ResultDatabase", $"{DbPrefix}_result");
        builder.UseSetting("MongoDb:ExamAttemptDatabase", $"{DbPrefix}_attempt");
        builder.UseSetting("MongoDb:NotificationDatabase", $"{DbPrefix}_notification");
        builder.UseSetting("MongoDb:QuestionBankDatabase", $"{DbPrefix}_question");
        builder.UseSetting("MongoDb:ProctoringDatabase", $"{DbPrefix}_proctoring");
        builder.UseSetting("MongoDb:VideoClassesDatabase", $"{DbPrefix}_video");
        builder.UseSetting("MongoDb:CourseDatabase", $"{DbPrefix}_course");
        builder.UseSetting("MongoDb:EnrollmentDatabase", $"{DbPrefix}_enrollment");
        builder.UseSetting("MongoDb:WalletDatabase", $"{DbPrefix}_wallet");
        builder.UseSetting("MongoDb:AnalyticsDatabase", $"{DbPrefix}_analytics");
        builder.UseSetting("Email:Provider", "Log");
        builder.UseSetting("Storage:Provider", "Local");
        builder.UseSetting("Storage:LocalRoot", TempStorageRoot);
        builder.UseSetting("InternalAuth:ServiceKey", TestInternalKey);
        builder.UseSetting("RateLimiting:AuthPermitLimit", "500");
    }

    public async Task InitializeAsync()
    {
        _ = CreateClient();
        await Task.CompletedTask;
    }

    public new async Task DisposeAsync()
    {
        try
        {
            using var scope = Services.CreateScope();
            var client = scope.ServiceProvider.GetRequiredService<IMongoClient>();
            foreach (var suffix in DbSuffixes)
            {
                await client.DropDatabaseAsync($"{DbPrefix}_{suffix}");
            }
        }
        catch
        {
            // Ignore cleanup failure if factory never initialized
        }

        try
        {
            if (Directory.Exists(TempStorageRoot))
                Directory.Delete(TempStorageRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup errors
        }

        await base.DisposeAsync();
    }
}

public class ApiIntegrationTests : IClassFixture<ExamApiFactory>
{
    private readonly ExamApiFactory _factory;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public ApiIntegrationTests(ExamApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<(string UserId, string Token, string RefreshToken)> SeedAndLoginUserAsync(
        string email, UserRole role, string password = "Password123!")
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var mongo = scope.ServiceProvider.GetRequiredService<AuthService.Services.MongoDbService>();
            var existing = await mongo.Users.Find(u => u.Email == email).FirstOrDefaultAsync();
            if (existing == null)
            {
                var user = new User
                {
                    UserId = Random.Shared.Next(100_000_000, 999_999_999).ToString(),
                    Email = email,
                    UserName = email.Split('@')[0],
                    PasswordHash = BCrypt.Net.BCrypt.HashPassword(password),
                    FullName = $"{role} Test User",
                    Role = role,
                    IsActive = true,
                    IsEmailVerified = true,
                    IsApproved = true
                };
                await mongo.Users.InsertOneAsync(user);
            }
        }

        using var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return (
            doc.GetProperty("user").GetProperty("userId").GetString()!,
            doc.GetProperty("token").GetString()!,
            doc.GetProperty("refreshToken").GetString()!
        );
    }

    private async Task<string?> ReadOtpFromDbAsync(string email, bool phoneOtp = false)
    {
        using var scope = _factory.Services.CreateScope();
        var mongo = scope.ServiceProvider.GetRequiredService<AuthService.Services.MongoDbService>();
        var user = await mongo.Users.Find(u => u.Email == email.ToLowerInvariant()).FirstOrDefaultAsync();
        return phoneOtp ? user?.PhoneOtp : user?.Otp;
    }

    [Fact]
    public async Task Health_And_SecurityHeaders_WorkCorrectly()
    {
        using var client = _factory.CreateClient();
        var resp = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.True(resp.Headers.Contains("X-Content-Type-Options"));
        Assert.Equal("nosniff", resp.Headers.GetValues("X-Content-Type-Options").First());
    }

    [Fact]
    public async Task Auth_RegisterApprovalMfaPhonePatchRbacAndAudit_EndToEndWorks()
    {
        using var client = _factory.CreateClient();

        // 1. Self-registration as Admin must be blocked
        var adminRegResp = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email = $"badadmin_{Guid.NewGuid():N}@example.com",
            password = "Password123!",
            fullName = "Bad Admin",
            role = UserRole.Admin
        });
        Assert.Equal(HttpStatusCode.BadRequest, adminRegResp.StatusCode);

        // 2. Register Teacher -> Verify Email -> MUST NOT issue JWT until Admin approves
        var teacherEmail = $"teacher_{Guid.NewGuid():N}@example.com";
        var tReg = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email = teacherEmail,
            password = "Password123!",
            fullName = "Pending Teacher",
            role = UserRole.Teacher
        });
        tReg.EnsureSuccessStatusCode();

        var teacherOtp = await ReadOtpFromDbAsync(teacherEmail);
        Assert.False(string.IsNullOrEmpty(teacherOtp));

        // Wrong OTP rejected and tracked, right OTP succeeds without issuing JWT
        var badVerify = await client.PostAsJsonAsync("/api/v1/auth/verify-email", new { email = teacherEmail, otp = "000000" });
        Assert.Equal(HttpStatusCode.BadRequest, badVerify.StatusCode);

        var tVerify = await client.PostAsJsonAsync("/api/v1/auth/verify-email", new { email = teacherEmail, otp = teacherOtp });
        tVerify.EnsureSuccessStatusCode();
        var tVerifyBody = await tVerify.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(tVerifyBody.GetProperty("requiresApproval").GetBoolean());
        Assert.False(tVerifyBody.TryGetProperty("token", out var tokProp) && !string.IsNullOrEmpty(tokProp.GetString()));

        // Teacher login blocked until Admin approves
        var tLoginBlocked = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = teacherEmail, password = "Password123!" });
        Assert.Equal(HttpStatusCode.Unauthorized, tLoginBlocked.StatusCode);

        // Admin seeds + approves teacher + checks Roles/Permissions/Audit DI endpoints
        var (_, adminToken, _) = await SeedAndLoginUserAsync($"admin_{Guid.NewGuid():N}@example.com", UserRole.Admin);
        var teacherUserId = tVerifyBody.GetProperty("user").GetProperty("userId").GetString()!;

        using var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var approveResp = await adminClient.PostAsync($"/api/v1/users/{teacherUserId}/approve", null);
        approveResp.EnsureSuccessStatusCode();

        // Create Permission & Role, Patch Role (tests JsonElement BSON fix), Assign Role to userId (tests u.UserId lookup fix)
        var createPerm = await adminClient.PostAsJsonAsync("/api/v1/permissions", new { name = "exams.grade", description = "Can grade exams" });
        createPerm.EnsureSuccessStatusCode();
        var permId = (await createPerm.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("permissionId").GetString()!;

        var createRole = await adminClient.PostAsJsonAsync("/api/v1/roles", new { name = "Grader", description = "Grader role" });
        createRole.EnsureSuccessStatusCode();
        var roleId = (await createRole.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("roleId").GetString()!;

        var patchRole = await adminClient.PatchAsJsonAsync($"/api/v1/roles/{roleId}", new { description = "Updated grader role" });
        patchRole.EnsureSuccessStatusCode();

        var assignPerm = await adminClient.PostAsJsonAsync($"/api/v1/roles/{roleId}/permissions", new { permissionIds = new[] { permId } });
        assignPerm.EnsureSuccessStatusCode();

        var assignRoleUser = await adminClient.PostAsync($"/api/v1/roles/{roleId}/users/{teacherUserId}", null);
        assignRoleUser.EnsureSuccessStatusCode();

        // Now Teacher can log in
        var tLoginOk = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = teacherEmail, password = "Password123!" });
        tLoginOk.EnsureSuccessStatusCode();
        var tLoginJson = await tLoginOk.Content.ReadFromJsonAsync<JsonElement>();
        var teacherToken = tLoginJson.GetProperty("token").GetString()!;
        var teacherRefresh = tLoginJson.GetProperty("refreshToken").GetString()!;

        // Refresh token rotates and rejects old token replay
        var refreshOk = await client.PostAsJsonAsync("/api/v1/auth/refresh-token", new { token = teacherToken, refreshToken = teacherRefresh });
        refreshOk.EnsureSuccessStatusCode();
        var replayFail = await client.PostAsJsonAsync("/api/v1/auth/refresh-token", new { token = teacherToken, refreshToken = teacherRefresh });
        Assert.Equal(HttpStatusCode.Unauthorized, replayFail.StatusCode);

        var rotatedToken = (await refreshOk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        // Phone flow (tests PhoneService u.UserId fix) + Patch Me (tests JsonElement fix)
        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rotatedToken);

        var patchMe = await teacherClient.PatchAsJsonAsync("/api/v1/auth/me", new { fullName = "Approved Teacher Updated", gender = "Other" });
        patchMe.EnsureSuccessStatusCode();

        var addPhone = await teacherClient.PostAsJsonAsync("/api/v1/auth/phone/add", new { phoneNumber = "+15550199222" });
        addPhone.EnsureSuccessStatusCode();
        var phoneOtp = await ReadOtpFromDbAsync(teacherEmail, phoneOtp: true);
        Assert.False(string.IsNullOrEmpty(phoneOtp));
        var verifyPhone = await teacherClient.PostAsJsonAsync("/api/v1/auth/phone/verify", new { email = teacherEmail, otp = phoneOtp });
        verifyPhone.EnsureSuccessStatusCode();

        // Real TOTP MFA Setup -> Enable -> Login challenge
        var mfaSetup = await teacherClient.PostAsJsonAsync("/api/v1/auth/mfa/setup", new { method = "Authenticator" });
        mfaSetup.EnsureSuccessStatusCode();
        var secret = (await mfaSetup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;

        // Wrong hardcoded "123456" is unlikely unless it matches time window; verify real computed TOTP succeeds
        var totpCode = TotpHelper.ComputeCode(secret, DateTime.UtcNow);
        var mfaEnable = await teacherClient.PostAsJsonAsync("/api/v1/auth/mfa/enable", new { code = totpCode });
        mfaEnable.EnsureSuccessStatusCode();

        var mfaLogin = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = teacherEmail, password = "Password123!" });
        Assert.Equal(HttpStatusCode.Unauthorized, mfaLogin.StatusCode);
        var mfaChallengePayload = await mfaLogin.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(mfaChallengePayload.GetProperty("requiresMfa").GetBoolean());
        Assert.Equal(teacherUserId, mfaChallengePayload.GetProperty("userId").GetString());
        var mfaChallengeToken = mfaChallengePayload.GetProperty("mfaChallengeToken").GetString();
        Assert.False(string.IsNullOrEmpty(mfaChallengeToken));

        var liveTotpCode = TotpHelper.ComputeCode(secret, DateTime.UtcNow);

        // Missing challenge token must be rejected
        var missingTokenMfa = await client.PostAsJsonAsync("/api/v1/auth/mfa/challenge", new
        {
            userId = teacherUserId,
            code = liveTotpCode
        });
        Assert.Equal(HttpStatusCode.Unauthorized, missingTokenMfa.StatusCode);

        var completeMfa = await client.PostAsJsonAsync("/api/v1/auth/mfa/challenge", new
        {
            userId = teacherUserId,
            code = liveTotpCode,
            mfaChallengeToken
        });
        completeMfa.EnsureSuccessStatusCode();

        // Immediate replay in the same TOTP window must also be rejected
        var replayMfa = await client.PostAsJsonAsync("/api/v1/auth/mfa/challenge", new
        {
            userId = teacherUserId,
            code = liveTotpCode,
            mfaChallengeToken
        });
        Assert.Equal(HttpStatusCode.Unauthorized, replayMfa.StatusCode);

        // Audit logs recorded and queryable by Admin (forbidden for Teacher)
        var teacherAuditForbidden = await teacherClient.GetAsync("/api/v1/audit-security/audit-logs");
        Assert.Equal(HttpStatusCode.Forbidden, teacherAuditForbidden.StatusCode);

        var adminAuditOk = await adminClient.GetAsync($"/api/v1/audit-security/users/{teacherUserId}/audit-logs");
        adminAuditOk.EnsureSuccessStatusCode();
        var userActivity = await adminClient.GetAsync($"/api/v1/users/{teacherUserId}/activity");
        userActivity.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Course_Wallet_Enrollment_Storage_Workflow_WorksSafely()
    {
        var (teacherId, teacherToken, _) = await SeedAndLoginUserAsync($"teach_crs_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentId, studentToken, _) = await SeedAndLoginUserAsync($"stud_crs_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentClient = _factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 1. Storage security: reject spoofed executable disguised as .jpg
        using (var badForm = new MultipartFormDataContent())
        {
            var fakeImage = new ByteArrayContent(Encoding.ASCII.GetBytes("<html><script>alert(1)</script></html>"));
            fakeImage.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            badForm.Add(fakeImage, "file", "evil.jpg");
            var uploadBad = await teacherClient.PostAsync("/api/v1/files/upload-profile-image", badForm);
            Assert.Equal(HttpStatusCode.BadRequest, uploadBad.StatusCode);
        }

        // Valid PDF upload -> Local storage fallback -> Download -> Delete
        string uploadedUrl;
        using (var pdfForm = new MultipartFormDataContent())
        {
            var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%ValidTestPdf\n%%EOF");
            var pdfContent = new ByteArrayContent(pdfBytes);
            pdfContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            pdfForm.Add(pdfContent, "file", "syllabus.pdf");
            var uploadOk = await teacherClient.PostAsync("/api/v1/files/upload-course-pdf", pdfForm);
            uploadOk.EnsureSuccessStatusCode();
            uploadedUrl = (await uploadOk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
            Assert.StartsWith("/api/v1/files/download/", uploadedUrl);

            var downloadOk = await studentClient.GetAsync(uploadedUrl);
            downloadOk.EnsureSuccessStatusCode();
            var dlBytes = await downloadOk.Content.ReadAsByteArrayAsync();
            Assert.Equal(pdfBytes, dlBytes);
        }

        // 2. Internal Wallet key enforcement & credit/debit validation
        using var unauthInternal = _factory.CreateClient();
        var missingKeyResp = await unauthInternal.PostAsJsonAsync("/api/internal/wallet/credit", new
        {
            userId = studentId,
            amount = 100m,
            idempotencyKey = $"cred_{Guid.NewGuid():N}"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, missingKeyResp.StatusCode);

        unauthInternal.DefaultRequestHeaders.Add("X-Internal-Service-Key", ExamApiFactory.TestInternalKey);
        var creditResp = await unauthInternal.PostAsJsonAsync("/api/internal/wallet/credit", new
        {
            userId = studentId,
            amount = 100m,
            idempotencyKey = $"cred_{Guid.NewGuid():N}",
            referenceId = "TEST_TOPUP",
            description = "Test coins"
        });
        creditResp.EnsureSuccessStatusCode();

        // 3. Create Course, Section, Item, Patch Section/Item, Publish -> Purchase -> Check Access & Balance
        var createCourse = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Full Stack Architecture",
            description = "Deep backend engineering",
            level = 2,
            coursePrice = 40m
        });
        createCourse.EnsureSuccessStatusCode();
        var courseId = (await createCourse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;

        var addSection = await teacherClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new { title = "Module 1" });
        addSection.EnsureSuccessStatusCode();
        var sectionId = (await addSection.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sectionId").GetString()!;

        var patchSection = await teacherClient.PatchAsJsonAsync($"/api/v1/courses/{courseId}/sections/{sectionId}", new { title = "Module 1 - Patched" });
        patchSection.EnsureSuccessStatusCode();

        var addItem = await teacherClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{sectionId}/items", new
        {
            title = "Syllabus PDF",
            type = 1,
            contentUrl = uploadedUrl,
            isFreePreview = true,
            durationSeconds = 300
        });
        addItem.EnsureSuccessStatusCode();
        var itemId = (await addItem.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("itemId").GetString()!;

        var patchItem = await teacherClient.PatchAsJsonAsync($"/api/v1/courses/{courseId}/sections/{sectionId}/items/{itemId}", new { durationSeconds = 450 });
        patchItem.EnsureSuccessStatusCode();

        // Buying unpublished course fails
        var buyDraft = await studentClient.PostAsJsonAsync("/api/v1/enrollment/buy", new { courseId });
        Assert.Equal(HttpStatusCode.BadRequest, buyDraft.StatusCode);

        // Publish & Purchase (even if client tampers price=0, backend charges 40m!)
        await teacherClient.PostAsync($"/api/v1/courses/{courseId}/publish", null);
        var buyOk = await studentClient.PostAsJsonAsync("/api/v1/enrollment/buy", new { courseId, price = 0m });
        buyOk.EnsureSuccessStatusCode();

        var balanceResp = await studentClient.GetFromJsonAsync<JsonElement>("/api/v1/wallet/balance");
        Assert.Equal(60m, balanceResp.GetProperty("balance").GetDecimal());

        var txnsResp = await studentClient.GetFromJsonAsync<JsonElement>("/api/v1/wallet/transactions");
        Assert.True(txnsResp.GetProperty("totalRecords").GetInt64() >= 2);

        var accessResp = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}/access");
        Assert.True(accessResp.GetProperty("hasAccess").GetBoolean());

        var searchResp = await studentClient.GetFromJsonAsync<JsonElement>("/api/v1/courses/search?query=Architecture");
        Assert.True(searchResp.GetProperty("total").GetInt64() >= 1);
    }

    [Fact]
    public async Task EndToEnd_QuestionBank_Exam_Attempt_Evaluation_Certificate_Proctoring_Analytics()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_ex_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentAId, studentAToken, _) = await SeedAndLoginUserAsync($"studA_{Guid.NewGuid():N}@example.com", UserRole.Student);
        var (_, studentBToken, _) = await SeedAndLoginUserAsync($"studB_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentAClient = _factory.CreateClient();
        studentAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentAToken);

        using var studentBClient = _factory.CreateClient();
        studentBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentBToken);

        // 1. Create Category + Questions (MCQ + MultipleCorrect) & test lifecycle/review queue
        var catResp = await teacherClient.PostAsJsonAsync("/api/v1/question-categories", new { name = "CS Fundamentals" });
        catResp.EnsureSuccessStatusCode();

        var q1Resp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "What is 2 + 2?",
            type = 0, // MCQ
            options = new[] { new { id = "opt1", text = "4" }, new { id = "opt2", text = "5" } },
            correctAnswer = "opt1",
            marks = 5.0,
            negativeMarks = 1.0,
            difficultyId = "easy"
        });
        q1Resp.EnsureSuccessStatusCode();
        var q1Id = (await q1Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var q2Resp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Select prime numbers",
            type = 1, // MultipleCorrect
            options = new[] { new { id = "p2", text = "2" }, new { id = "p3", text = "3" }, new { id = "p4", text = "4" } },
            correctOptions = new[] { "p2", "p3" },
            marks = 5.0,
            difficultyId = "medium"
        });
        q2Resp.EnsureSuccessStatusCode();
        var q2Id = (await q2Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        // Publish & verify students are forbidden from calling /questions/bulk directly
        (await teacherClient.PostAsync($"/api/v1/questions/{q1Id}/publish", null)).EnsureSuccessStatusCode();
        (await teacherClient.PostAsync($"/api/v1/questions/{q2Id}/publish", null)).EnsureSuccessStatusCode();

        var studentBulkQ = await studentAClient.PostAsJsonAsync("/api/v1/questions/bulk", new[] { q1Id, q2Id });
        Assert.Equal(HttpStatusCode.Forbidden, studentBulkQ.StatusCode);

        // 2. Create Exam with ShowResultsImmediately = true, TotalMarks = 10, PassingMarks = 6
        var examResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "CRS-100",
            title = "Midterm Evaluation",
            description = "Automated scoring test",
            durationMinutes = 45,
            type = 0,
            questionIds = new[] { q1Id, q2Id },
            totalMarks = 10,
            passingMarks = 6,
            settings = new { showResultsImmediately = true, requireProctoring = true, enableAutoSubmit = true },
            grading = new { enableNegativeMarking = true, negativeMarkingPercentage = 0.25 }
        });
        examResp.EnsureSuccessStatusCode();
        var examId = (await examResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        // Activate exam
        (await teacherClient.PostAsync($"/api/v1/exams/{examId}/activate", null)).EnsureSuccessStatusCode();

        // 3. Student A starts attempt, checks sanitized questions, timer, navigation, saves both correct answers -> Submits
        var startResp = await studentAClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        startResp.EnsureSuccessStatusCode();
        var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        var attemptQs = await studentAClient.GetAsync($"/api/v1/attempts/{attemptId}/questions");
        attemptQs.EnsureSuccessStatusCode();
        var attemptQsText = await attemptQs.Content.ReadAsStringAsync();
        Assert.DoesNotContain("correctAnswer", attemptQsText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("What is 2 + 2?", attemptQsText);

        var timerResp = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/attempts/{attemptId}/timer");
        Assert.True(timerResp.GetProperty("timeRemainingSeconds").GetInt32() > 2500);

        (await studentAClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{q1Id}/answer", new { selectedOption = "opt1" })).EnsureSuccessStatusCode();
        (await studentAClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{q2Id}/answer", new { selectedOptions = new[] { "p2", "p3" } })).EnsureSuccessStatusCode();

        var navResp = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/attempts/{attemptId}/navigation");
        Assert.True(navResp.GetProperty("totalTimeRemainingSeconds").GetInt32() > 0);

        // Student B cannot access Student A's attempt
        var hijackAttempt = await studentBClient.GetAsync($"/api/v1/attempts/{attemptId}");
        Assert.Equal(HttpStatusCode.Forbidden, hijackAttempt.StatusCode);

        // 4. Proctoring session + violation updates risk score accurately immediately
        var procStart = await studentAClient.PostAsJsonAsync("/api/v1/proctoring/start", new { attemptId, examId });
        procStart.EnsureSuccessStatusCode();
        var sessionId = (await procStart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session").GetProperty("id").GetString()!;

        var violResp = await studentAClient.PostAsJsonAsync("/api/v1/proctoring/violation", new
        {
            sessionId,
            type = 0, // TabSwitch
            description = "Switched tab",
            severity = 3 // Critical (+20 + 2 = 22)
        });
        violResp.EnsureSuccessStatusCode();

        var sessionAfter = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/proctoring/session/{sessionId}");
        Assert.True(sessionAfter.GetProperty("riskScore").GetDouble() >= 22.0);
        Assert.Equal(HttpStatusCode.Forbidden, (await studentBClient.GetAsync($"/api/v1/proctoring/session/{sessionId}")).StatusCode);

        // 5. Student A submits attempt -> Auto-evaluation creates 10/10 result + sends Notification!
        var submitResp = await studentAClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null);
        submitResp.EnsureSuccessStatusCode();

        var resultResp = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        var resultId = resultResp.GetProperty("id").GetString()!;
        Assert.Equal(10.0, resultResp.GetProperty("totalScore").GetDouble());
        Assert.True(resultResp.GetProperty("isPassed").GetBoolean());

        // Student B cannot read Student A's result or report
        Assert.Equal(HttpStatusCode.Forbidden, (await studentBClient.GetAsync($"/api/v1/results/{resultId}")).StatusCode);

        // Breakdown, Rank, Report PDF
        var rankResp = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/results/{resultId}/rank");
        Assert.Equal(1, rankResp.GetProperty("rank").GetInt32());

        var reportPdfBytes = await studentAClient.GetByteArrayAsync($"/api/v1/results/{resultId}/report");
        Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(reportPdfBytes));

        // Certificate generation is idempotent, generates real PDF, verifies publicly
        var cert1 = await studentAClient.PostAsJsonAsync("/api/v1/certificates/generate", new { resultId });
        cert1.EnsureSuccessStatusCode();
        var certJson = await cert1.Content.ReadFromJsonAsync<JsonElement>();
        var certId = certJson.GetProperty("id").GetString()!;
        var verCode = certJson.GetProperty("verificationCode").GetString()!;

        var cert2 = await studentAClient.PostAsJsonAsync("/api/v1/certificates/generate", new { resultId });
        Assert.Equal(certId, (await cert2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString());

        var certPdfBytes = await studentAClient.GetByteArrayAsync($"/api/v1/certificates/{certId}/download");
        Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(certPdfBytes));

        using var anonClient = _factory.CreateClient();
        var verifyResp = await anonClient.GetFromJsonAsync<JsonElement>($"/api/v1/certificates/{verCode}/verify");
        Assert.True(verifyResp.GetProperty("valid").GetBoolean());

        // Notification pushed & accessible by owner only
        var notifs = await studentAClient.GetFromJsonAsync<JsonElement>("/api/v1/notifications/my-notifications");
        Assert.True(notifs.GetArrayLength() >= 1);

        // Analytics endpoints return real DB stats (and forbid Student B reading Student A's analytics)
        var analyticsA = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/analytics/users/{studentAId}");
        Assert.Equal(10.0, analyticsA.GetProperty("totalScore").GetDouble());
        Assert.Equal(HttpStatusCode.Forbidden, (await studentBClient.GetAsync($"/api/v1/analytics/users/{studentAId}")).StatusCode);

        var examStats = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}/statistics");
        Assert.Equal(1, examStats.GetProperty("totalAttempts").GetInt32());
        Assert.Equal(10.0, examStats.GetProperty("averageScore").GetDouble());

        // Offline Analytics Report create -> generate -> download valid PDF
        var repCreate = await teacherClient.PostAsJsonAsync("/api/v1/analytics/reports", new
        {
            name = "Midterm Summary",
            type = "ExamPerformance",
            filters = new Dictionary<string, string> { ["examId"] = examId }
        });
        repCreate.EnsureSuccessStatusCode();
        var repId = (await repCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        (await teacherClient.PostAsync($"/api/v1/analytics/reports/{repId}/generate", null)).EnsureSuccessStatusCode();
        var repPdfBytes = await teacherClient.GetByteArrayAsync($"/api/v1/analytics/reports/{repId}/download");
        Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(repPdfBytes));

        // 6. Test Proctor suspension terminates active attempt
        var attempt2Start = await studentBClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        attempt2Start.EnsureSuccessStatusCode();
        var attempt2Id = (await attempt2Start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        var proc2Start = await studentBClient.PostAsJsonAsync("/api/v1/proctoring/start", new { attemptId = attempt2Id, examId });
        proc2Start.EnsureSuccessStatusCode();
        var session2Id = (await proc2Start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session").GetProperty("id").GetString()!;

        (await teacherClient.PostAsync($"/api/v1/proctoring/session/{session2Id}/suspend?reason=MultipleFaces", null)).EnsureSuccessStatusCode();

        var terminatedAttempt = await studentBClient.GetFromJsonAsync<JsonElement>($"/api/v1/attempts/{attempt2Id}");
        Assert.Equal(6, terminatedAttempt.GetProperty("status").GetInt32()); // AttemptStatus.Terminated == 6
    }

    [Fact]
    public async Task QuestionBank_ExamVersions_FreeEnrollment_And_RateLimiting_Work()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_qb_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, reviewerToken, _) = await SeedAndLoginUserAsync($"teach_rev_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentId, studentToken, _) = await SeedAndLoginUserAsync($"stud_free_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var reviewerClient = _factory.CreateClient();
        reviewerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reviewerToken);

        using var studentClient = _factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 1. Free course ($0) enrollment succeeds even without prior wallet credit
        var freeCrsResp = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Free Orientation",
            description = "Free",
            level = 0,
            coursePrice = 0m
        });
        freeCrsResp.EnsureSuccessStatusCode();
        var freeCourseId = (await freeCrsResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/courses/{freeCourseId}/publish", null)).EnsureSuccessStatusCode();

        var freeEnroll = await studentClient.PostAsJsonAsync("/api/v1/enrollment/buy", new { courseId = freeCourseId });
        freeEnroll.EnsureSuccessStatusCode();

        // 2. Question Bank import -> duplicate -> review queue -> approve -> CSV export
        var importResp = await teacherClient.PostAsJsonAsync("/api/v1/questions/import", new
        {
            questions = new[]
            {
                new { questionText = "Imported Q1", type = 0, correctAnswer = "A", marks = 2.0, difficultyId = "easy" }
            }
        });
        importResp.EnsureSuccessStatusCode();
        var importedId = (await importResp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("questions")[0].GetProperty("id").GetString()!;

        var dupResp = await teacherClient.PostAsync($"/api/v1/questions/{importedId}/duplicate", null);
        dupResp.EnsureSuccessStatusCode();
        var dupId = (await dupResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("newQuestionId").GetString()!;
        Assert.NotEqual(importedId, dupId);

        (await teacherClient.PostAsync($"/api/v1/questions/{importedId}/submit-review", null)).EnsureSuccessStatusCode();
        var queue = await teacherClient.GetFromJsonAsync<JsonElement>("/api/v1/questions/review-queue");
        Assert.Contains(importedId, queue.GetRawText());

        // Maker-checker rule: self-approval is forbidden; peer reviewer approves
        var selfApproveResp = await teacherClient.PostAsJsonAsync($"/api/v1/questions/{importedId}/approve", new { comment = "Self" });
        Assert.Equal(HttpStatusCode.Forbidden, selfApproveResp.StatusCode);
        (await reviewerClient.PostAsJsonAsync($"/api/v1/questions/{importedId}/approve", new { comment = "LGTM" })).EnsureSuccessStatusCode();

        var exportResp = await teacherClient.PostAsJsonAsync("/api/v1/questions/export", new { format = "csv" });
        exportResp.EnsureSuccessStatusCode();
        var csv = await exportResp.Content.ReadAsStringAsync();
        Assert.Contains("Imported Q1", csv);

        // 3. Exam cloning, versions, sections & candidate blocking
        var exResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Blocked Candidate Exam",
            durationMinutes = 30,
            questionIds = new[] { importedId }
        });
        exResp.EnsureSuccessStatusCode();
        var exId = (await exResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{exId}/activate", null)).EnsureSuccessStatusCode();
        (await teacherClient.PostAsync($"/api/v1/exams/{exId}/candidates/{studentId}/block", null)).EnsureSuccessStatusCode();

        var blockedAttempt = await studentClient.PostAsJsonAsync("/api/v1/attempts", new { examId = exId });
        Assert.Equal(HttpStatusCode.BadRequest, blockedAttempt.StatusCode);

        var cloneResp = await teacherClient.PostAsync($"/api/v1/exams/{exId}/clone", null);
        cloneResp.EnsureSuccessStatusCode();
        var clonedId = (await cloneResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("newExamId").GetString()!;
        Assert.StartsWith("EXM-", clonedId);

        var verResp = await teacherClient.PostAsync($"/api/v1/exams/{exId}/versions", null);
        verResp.EnsureSuccessStatusCode();

        // 4. Rate limiter test on isolated low-limit factory
        using var rlFactory = _factory.WithWebHostBuilder(b => b.UseSetting("RateLimiting:AuthPermitLimit", "2"));
        using var rlClient = rlFactory.CreateClient();
        for (int i = 0; i < 2; i++)
        {
            await rlClient.PostAsJsonAsync("/api/v1/auth/login", new { email = "nobody@example.com", password = "x" });
        }
        var throttled = await rlClient.PostAsJsonAsync("/api/v1/auth/login", new { email = "nobody@example.com", password = "x" });
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }

    [Fact]
    public async Task QuestionBank_BulkCsvImport_TemplateValidationAndAutoGrading_Work()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_csv_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentId, studentToken, _) = await SeedAndLoginUserAsync($"stud_csv_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentClient = _factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 0. Swagger endpoint remains healthy with IFormFile CSV endpoint
        var swaggerResp = await teacherClient.GetAsync("/swagger/v1/swagger.json");
        swaggerResp.EnsureSuccessStatusCode();

        // 1. Authorization: Student cannot download template or import CSV
        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.GetAsync("/api/v1/questions/import/template")).StatusCode);
        using (var forbiddenForm = new MultipartFormDataContent())
        {
            forbiddenForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("QuestionText\nQ1")), "file", "q.csv");
            var forbiddenUpload = await studentClient.PostAsync("/api/v1/questions/import/csv", forbiddenForm);
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenUpload.StatusCode);
        }

        // 2. Teacher can download valid sample CSV template
        var tplResp = await teacherClient.GetAsync("/api/v1/questions/import/template");
        tplResp.EnsureSuccessStatusCode();
        Assert.Contains("text/csv", tplResp.Content.Headers.ContentType?.ToString() ?? string.Empty);
        var tplCsv = await tplResp.Content.ReadAsStringAsync();
        Assert.Contains("QuestionText,Type,OptionA", tplCsv);

        // 3. Security: reject non-.csv files and disguised binary files containing NUL bytes
        using (var badExtForm = new MultipartFormDataContent())
        {
            badExtForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("QuestionText\nTest")), "file", "payload.txt");
            Assert.Equal(HttpStatusCode.BadRequest, (await teacherClient.PostAsync("/api/v1/questions/import/csv", badExtForm)).StatusCode);
        }
        using (var binaryForm = new MultipartFormDataContent())
        {
            binaryForm.Add(new ByteArrayContent(new byte[] { 0x41, 0x00, 0x42, 0x43 }), "file", "evil.csv");
            Assert.Equal(HttpStatusCode.BadRequest, (await teacherClient.PostAsync("/api/v1/questions/import/csv", binaryForm)).StatusCode);
        }

        var mixedCsv = string.Join("\n",
            "QuestionText,Type,OptionA,OptionB,OptionC,OptionD,CorrectAnswer,CorrectOptions,Marks,NegativeMarks,Difficulty,Category,Subject,Topic,Explanation",
            "\"What is 2 + 2, reliably?\",MCQ,3,4,5,6,B,,2,0.5,Easy,Arithmetic,Elementary Math,Addition,Two plus two equals four",
            "Select all prime numbers,MultipleCorrect,2,4,5,9,,A|C,4,0,Medium,Arithmetic,Number Theory,Primes,2 and 5 are prime",
            "Earth orbits the Sun.,TrueFalse,,,,,True,,1,0,Easy,Astronomy,Planetary Science,Solar System,Simple astronomy fact",
            "Invalid broken MCQ without options,MCQ,,,,,A,,2,0,Easy,Arithmetic,Elementary Math,Addition,Missing options row");

        // 4. Dry-run validates and reports both valid rows and exact error row without persisting
        using (var dryForm = new MultipartFormDataContent())
        {
            dryForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(mixedCsv)), "file", "questions.csv");
            var dryResp = await teacherClient.PostAsync("/api/v1/questions/import/csv?dryRun=true&skipInvalidRows=true", dryForm);
            dryResp.EnsureSuccessStatusCode();
            var dryDoc = await dryResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(dryDoc.GetProperty("dryRun").GetBoolean());
            Assert.Equal(4, dryDoc.GetProperty("totalRows").GetInt32());
            Assert.Equal(3, dryDoc.GetProperty("importedCount").GetInt32());
            Assert.Equal(1, dryDoc.GetProperty("failedCount").GetInt32());
            Assert.Equal(5, dryDoc.GetProperty("errors")[0].GetProperty("rowNumber").GetInt32());
        }

        // Confirm dry-run wrote nothing to question bank
        var beforeList = await teacherClient.GetFromJsonAsync<List<JsonElement>>("/api/v1/questions?search=relia");
        Assert.Empty(beforeList!);

        // 5. Strict mode (skipInvalidRows=false) rejects entire upload with 400 and row error payload
        using (var strictForm = new MultipartFormDataContent())
        {
            strictForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(mixedCsv)), "file", "questions.csv");
            var strictResp = await teacherClient.PostAsync("/api/v1/questions/import/csv?skipInvalidRows=false", strictForm);
            Assert.Equal(HttpStatusCode.BadRequest, strictResp.StatusCode);
            var strictDoc = await strictResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(0, strictDoc.GetProperty("importedCount").GetInt32());
            Assert.Equal(1, strictDoc.GetProperty("failedCount").GetInt32());
        }

        // 6. Live partial upload with skipInvalidRows=true & defaultStatus=Published (4)
        string mcqId, multiId, tfId;
        using (var liveForm = new MultipartFormDataContent())
        {
            liveForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(mixedCsv)), "file", "questions.csv");
            var liveResp = await teacherClient.PostAsync("/api/v1/questions/import/csv?skipInvalidRows=true&defaultStatus=4", liveForm);
            liveResp.EnsureSuccessStatusCode();
            var liveDoc = await liveResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(liveDoc.GetProperty("dryRun").GetBoolean());
            Assert.Equal(3, liveDoc.GetProperty("importedCount").GetInt32());
            Assert.Equal(1, liveDoc.GetProperty("failedCount").GetInt32());

            var importedArr = liveDoc.GetProperty("questions");
            mcqId = importedArr[0].GetProperty("id").GetString()!;
            multiId = importedArr[1].GetProperty("id").GetString()!;
            tfId = importedArr[2].GetProperty("id").GetString()!;
            Assert.Equal(4, importedArr[0].GetProperty("status").GetInt32()); // Published
            Assert.NotNull(importedArr[0].GetProperty("categoryId").GetString());
            Assert.NotNull(importedArr[0].GetProperty("subjectId").GetString());
            Assert.NotNull(importedArr[0].GetProperty("topicId").GetString());
            Assert.Equal(0, importedArr[0].GetProperty("tags").GetArrayLength());
        }

        // Verify categories, subjects, and topics were auto-created hierarchically and filter cleanly
        var categories = await teacherClient.GetFromJsonAsync<List<JsonElement>>("/api/v1/question-categories");
        var arithmeticCat = categories!.First(c => c.GetProperty("name").GetString() == "Arithmetic");
        var arithmeticCatId = arithmeticCat.GetProperty("id").GetString()!;
        Assert.Contains(categories!, c => c.GetProperty("name").GetString() == "Astronomy");

        var arithmeticSubjects = await teacherClient.GetFromJsonAsync<List<JsonElement>>($"/api/v1/subjects?categoryId={arithmeticCatId}");
        Assert.Contains(arithmeticSubjects!, s => s.GetProperty("name").GetString() == "Elementary Math");
        Assert.Contains(arithmeticSubjects!, s => s.GetProperty("name").GetString() == "Number Theory");
        Assert.DoesNotContain(arithmeticSubjects!, s => s.GetProperty("name").GetString() == "Planetary Science");

        var elemMathSubId = arithmeticSubjects!.First(s => s.GetProperty("name").GetString() == "Elementary Math").GetProperty("id").GetString()!;
        var elemTopics = await teacherClient.GetFromJsonAsync<List<JsonElement>>($"/api/v1/topics?subjectId={elemMathSubId}");
        Assert.Single(elemTopics!);
        var additionTopicId = elemTopics![0].GetProperty("id").GetString()!;
        Assert.Equal("Addition", elemTopics[0].GetProperty("name").GetString());

        var filteredQuestions = await teacherClient.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/questions?categoryId={arithmeticCatId}&subjectId={elemMathSubId}&topicId={additionTopicId}");
        Assert.Single(filteredQuestions!);
        Assert.Equal(mcqId, filteredQuestions![0].GetProperty("id").GetString());

        // 7. End-to-End compatibility check: create exam with CSV-imported questions and verify student attempt auto-grades to 100%
        var mcqDetail = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/questions/{mcqId}");
        var multiDetail = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/questions/{multiId}");
        var tfDetail = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/questions/{tfId}");

        var mcqOptBId = mcqDetail.GetProperty("options")[1].GetProperty("id").GetString()!;
        Assert.Equal(mcqOptBId, mcqDetail.GetProperty("correctAnswer").GetString());

        var multiOptAId = multiDetail.GetProperty("options")[0].GetProperty("id").GetString()!;
        var multiOptCId = multiDetail.GetProperty("options")[2].GetProperty("id").GetString()!;
        var tfOptTrueId = tfDetail.GetProperty("options")[0].GetProperty("id").GetString()!;

        var examCreateResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "CSV Imported Question Exam",
            durationMinutes = 30,
            questionIds = new[] { mcqId, multiId, tfId }
        });
        examCreateResp.EnsureSuccessStatusCode();
        var examId = (await examCreateResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{examId}/activate", null)).EnsureSuccessStatusCode();

        var attemptStart = await studentClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        attemptStart.EnsureSuccessStatusCode();
        var attemptId = (await attemptStart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        (await studentClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{mcqId}/answer", new
        {
            selectedOption = mcqOptBId,
            selectedOptions = new[] { mcqOptBId }
        })).EnsureSuccessStatusCode();

        (await studentClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{multiId}/answer", new
        {
            selectedOptions = new[] { multiOptAId, multiOptCId }
        })).EnsureSuccessStatusCode();

        (await studentClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{tfId}/answer", new
        {
            selectedOption = tfOptTrueId,
            selectedOptions = new[] { tfOptTrueId }
        })).EnsureSuccessStatusCode();

        (await studentClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();

        var resultDoc = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        Assert.Equal(7.0, resultDoc.GetProperty("totalScore").GetDouble()); // 2 + 4 + 1 = 7
        Assert.Equal(7.0, resultDoc.GetProperty("maxScore").GetDouble());
        Assert.Equal(100.0, resultDoc.GetProperty("percentage").GetDouble());
        Assert.True(resultDoc.GetProperty("isPassed").GetBoolean());

        // Prevent unused warning on studentId
        Assert.False(string.IsNullOrEmpty(studentId));
    }

    [Fact]
    public async Task ProtectedMedia_CoursePdfsAndVideos_OpenOnlyOnPlatform_WithSignedStreamingAndAccessChecks()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_media_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentId, studentToken, _) = await SeedAndLoginUserAsync($"stud_media_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var anonClient = _factory.CreateClient();
        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentClient = _factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 1. Video upload signature check: reject HTML masquerading as MP4, reject Student upload
        using (var fakeVideoForm = new MultipartFormDataContent())
        {
            fakeVideoForm.Add(new ByteArrayContent(Encoding.ASCII.GetBytes("<html>not a video</html>")), "file", "fake.mp4");
            Assert.Equal(HttpStatusCode.BadRequest, (await teacherClient.PostAsync("/api/v1/files/upload-course-video", fakeVideoForm)).StatusCode);

            Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsync("/api/v1/files/upload-course-video", fakeVideoForm)).StatusCode);
        }

        // 2. Upload valid PDF and valid MP4
        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%PlatformOnlyPdf\n%%EOF");
        var mp4Bytes = new byte[] { 0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0x00, 0x00, 0x02, 0x00 };

        string pdfUrl;
        using (var pdfForm = new MultipartFormDataContent())
        {
            var c = new ByteArrayContent(pdfBytes);
            c.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            pdfForm.Add(c, "file", "notes.pdf");
            var up = await teacherClient.PostAsync("/api/v1/files/upload-course-pdf", pdfForm);
            up.EnsureSuccessStatusCode();
            pdfUrl = (await up.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
        }

        string videoUrl;
        using (var vidForm = new MultipartFormDataContent())
        {
            var c = new ByteArrayContent(mp4Bytes);
            c.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            vidForm.Add(c, "file", "lesson.mp4");
            var up = await teacherClient.PostAsync("/api/v1/files/upload-course-video", vidForm);
            up.EnsureSuccessStatusCode();
            videoUrl = (await up.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
            Assert.StartsWith("/api/v1/files/download/course-videos/", videoUrl);
        }

        // 3. Anonymous unauthenticated direct download of PDF or video is blocked (401)
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync(pdfUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync(videoUrl)).StatusCode);

        // 4. Paid Course with Free Preview Video + Locked PDF redacts locked ContentUrl & blocks unenrolled access
        var courseResp = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Protected Media Course",
            description = "PDF & Video lock test",
            level = 0,
            coursePrice = 50m
        });
        courseResp.EnsureSuccessStatusCode();
        var courseId = (await courseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();

        var secResp = await teacherClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new { title = "Protected Module" });
        secResp.EnsureSuccessStatusCode();
        var secId = (await secResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sectionId").GetString()!;

        var previewVidItemResp = await teacherClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{secId}/items", new
        {
            title = "Preview Lecture",
            type = 0,
            contentUrl = videoUrl,
            isFreePreview = true,
            durationSeconds = 120
        });
        previewVidItemResp.EnsureSuccessStatusCode();
        var previewVidItemId = (await previewVidItemResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("itemId").GetString()!;

        var lockedPdfItemResp = await teacherClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{secId}/items", new
        {
            title = "Locked Notes PDF",
            type = 1,
            contentUrl = pdfUrl,
            isFreePreview = false,
            durationSeconds = 0
        });
        lockedPdfItemResp.EnsureSuccessStatusCode();
        var lockedPdfItemId = (await lockedPdfItemResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("itemId").GetString()!;

        // Anonymous GET course redacts BOTH URLs
        var anonCourse = await anonClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}");
        var anonItems = anonCourse.GetProperty("sections")[0].GetProperty("items");
        Assert.Equal(string.Empty, anonItems[0].GetProperty("contentUrl").GetString());
        Assert.Equal(string.Empty, anonItems[1].GetProperty("contentUrl").GetString());

        // Unenrolled student sees preview URL, locked PDF URL is redacted & media-access is 403
        var unenrolledCourse = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}");
        var unenrolledItems = unenrolledCourse.GetProperty("sections")[0].GetProperty("items");
        Assert.Equal(videoUrl, unenrolledItems[0].GetProperty("contentUrl").GetString());
        Assert.Equal(string.Empty, unenrolledItems[1].GetProperty("contentUrl").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsync($"/api/v1/courses/{courseId}/items/{lockedPdfItemId}/media-access", null)).StatusCode);

        // Free preview video media-access succeeds with signed ticket; direct tab Sec-Fetch-Dest: document is blocked (403)
        var previewAccessResp = await studentClient.PostAsync($"/api/v1/courses/{courseId}/items/{previewVidItemId}/media-access", null);
        previewAccessResp.EnsureSuccessStatusCode();
        var signedVidUrl = (await previewAccessResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("streamUrl").GetString()!;
        Assert.Contains("?ticket=", signedVidUrl);

        using (var navReq = new HttpRequestMessage(HttpMethod.Get, signedVidUrl))
        {
            navReq.Headers.Add("Sec-Fetch-Dest", "document");
            navReq.Headers.Add("Sec-Fetch-Mode", "navigate");
            Assert.Equal(HttpStatusCode.Forbidden, (await anonClient.SendAsync(navReq)).StatusCode);
        }

        using (var videoStreamReq = new HttpRequestMessage(HttpMethod.Get, signedVidUrl))
        {
            videoStreamReq.Headers.Add("Sec-Fetch-Dest", "video");
            videoStreamReq.Headers.Range = new RangeHeaderValue(0, 7);
            var streamResp = await anonClient.SendAsync(videoStreamReq);
            Assert.Equal(HttpStatusCode.PartialContent, streamResp.StatusCode);
            Assert.Equal("inline", streamResp.Content.Headers.ContentDisposition?.DispositionType);
            Assert.True(streamResp.Headers.CacheControl?.NoStore);
        }

        // Top up wallet, enroll, and unlock PDF media-access
        using var internalClient = _factory.CreateClient();
        internalClient.DefaultRequestHeaders.Add("X-Internal-Service-Key", ExamApiFactory.TestInternalKey);
        (await internalClient.PostAsJsonAsync("/api/internal/wallet/credit", new
        {
            userId = studentId,
            amount = 100m,
            idempotencyKey = $"media_{Guid.NewGuid():N}",
            referenceId = "MEDIA_TEST",
            description = "Wallet topup"
        })).EnsureSuccessStatusCode();

        (await studentClient.PostAsJsonAsync("/api/v1/enrollment/buy", new { courseId })).EnsureSuccessStatusCode();

        var pdfAccessResp = await studentClient.PostAsync($"/api/v1/courses/{courseId}/items/{lockedPdfItemId}/media-access", null);
        pdfAccessResp.EnsureSuccessStatusCode();
        var signedPdfUrl = (await pdfAccessResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("streamUrl").GetString()!;
        Assert.Contains("?ticket=", signedPdfUrl);

        var fetchedPdfBytes = await studentClient.GetByteArrayAsync(signedPdfUrl);
        Assert.Equal(pdfBytes, fetchedPdfBytes);

        // 5. VideoClassesService lesson authorization & media-access
        var vcCreate = await teacherClient.PostAsJsonAsync("/api/v1/videos/courses", new
        {
            title = "Paid Video Course",
            description = "Protected playback",
            isFree = false
        });
        vcCreate.EnsureSuccessStatusCode();
        var vcId = (await vcCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("course").GetProperty("id").GetString()!;

        var chCreate = await teacherClient.PostAsJsonAsync($"/api/v1/videos/courses/{vcId}/chapters", new
        {
            courseId = vcId,
            title = "Chapter 1"
        });
        chCreate.EnsureSuccessStatusCode();
        var chId = (await chCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("chapter").GetProperty("id").GetString()!;

        var lesCreate = await teacherClient.PostAsJsonAsync("/api/v1/videos/lessons", new
        {
            chapterId = chId,
            title = "Protected MP4 Lesson",
            videoUrl,
            durationSeconds = 60,
            isFree = false
        });
        lesCreate.EnsureSuccessStatusCode();
        var lessonId = (await lesCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lesson").GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync($"/api/v1/videos/lessons/{lessonId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.GetAsync($"/api/v1/videos/lessons/{lessonId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsync($"/api/v1/videos/lessons/{lessonId}/media-access", null)).StatusCode);

        (await studentClient.PostAsync($"/api/v1/videos/courses/{vcId}/enroll", null)).EnsureSuccessStatusCode();
        var vcAccessResp = await studentClient.PostAsync($"/api/v1/videos/lessons/{lessonId}/media-access", null);
        vcAccessResp.EnsureSuccessStatusCode();
        var vcStreamUrl = (await vcAccessResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("streamUrl").GetString()!;
        Assert.Contains("?ticket=", vcStreamUrl);
    }

    [Fact]
    public async Task Exam_SectionWiseExclusiveCsvUpload_And_RandomAutoCreateBySubjectTopic_Work()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_exauto_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, studentToken, _) = await SeedAndLoginUserAsync($"stud_exauto_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentClient = _factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 1. Download section-wise exam CSV template & check RBAC on new exam endpoints
        var tplResp = await teacherClient.GetAsync("/api/v1/exams/import-questions-template");
        tplResp.EnsureSuccessStatusCode();
        var tplCsv = (await tplResp.Content.ReadAsStringAsync()).TrimStart('\uFEFF');
        Assert.StartsWith("Section,QuestionText,Type", tplCsv);

        using (var studCsvForm = new MultipartFormDataContent())
        {
            studCsvForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(tplCsv)), "file", "template.csv");
            Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsync("/api/v1/exams/import-questions-csv", studCsvForm)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsJsonAsync("/api/v1/exams/auto-generate-questions", new
        {
            rules = new[] { new { topic = "Optics", count = 1 } }
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsJsonAsync("/api/v1/exams/auto-create", new
        {
            title = "Student Forbidden Exam",
            durationMinutes = 30,
            rules = new[] { new { topic = "Optics", count = 1 } }
        })).StatusCode);

        // 2. Exam-only section-wise CSV upload (Dry Run then Live)
        var uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
        var secAText = $"ExamOnly Capital Q {uniqueSuffix}";
        var secBText = $"ExamOnly Primes Q {uniqueSuffix}";
        var examCsv = string.Join("\n",
            "Section,QuestionText,Type,OptionA,OptionB,OptionC,OptionD,CorrectAnswer,CorrectOptions,Marks,NegativeMarks,Difficulty,Explanation",
            $"\"Section A - Core\",\"{secAText}\",\"MCQ\",\"Paris\",\"Berlin\",\"Rome\",\"Madrid\",\"A\",\"\",2,0,\"Easy\",\"Capital of France\"",
            $"\"Section B - Logic\",\"{secBText}\",\"MultipleCorrect\",\"2\",\"4\",\"3\",\"6\",\"\",\"A|C\",4,0,\"Medium\",\"2 and 3 are prime\""
        );

        using (var dryForm = new MultipartFormDataContent())
        {
            dryForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(examCsv)), "file", "exam_sections.csv");
            var dryResp = await teacherClient.PostAsync("/api/v1/exams/import-questions-csv?dryRun=true", dryForm);
            dryResp.EnsureSuccessStatusCode();
            var dryDoc = await dryResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(dryDoc.GetProperty("dryRun").GetBoolean());
            Assert.Equal(2, dryDoc.GetProperty("totalRows").GetInt32());
            Assert.Equal(2, dryDoc.GetProperty("importedCount").GetInt32());
            Assert.Equal(0, dryDoc.GetProperty("failedCount").GetInt32());
            Assert.Equal(2, dryDoc.GetProperty("sections").GetArrayLength());
        }

        string q1Id, q2Id, q1CorrectOptId, q2CorrectOptAId, q2CorrectOptCId;
        using (var liveForm = new MultipartFormDataContent())
        {
            liveForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(examCsv)), "file", "exam_sections.csv");
            var liveResp = await teacherClient.PostAsync("/api/v1/exams/import-questions-csv?skipInvalidRows=false", liveForm);
            liveResp.EnsureSuccessStatusCode();
            var liveDoc = await liveResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(liveDoc.GetProperty("dryRun").GetBoolean());
            Assert.Equal(2, liveDoc.GetProperty("importedCount").GetInt32());

            var sectionsArr = liveDoc.GetProperty("sections");
            Assert.Equal(2, sectionsArr.GetArrayLength());

            var sec0 = sectionsArr[0];
            Assert.Equal("Section A - Core", sec0.GetProperty("sectionTitle").GetString());
            Assert.Equal(1, sec0.GetProperty("questionCount").GetInt32());
            Assert.Equal(2.0, sec0.GetProperty("totalMarks").GetDouble());
            var sec0Q = sec0.GetProperty("questions")[0];
            q1Id = sec0Q.GetProperty("id").GetString()!;
            Assert.True(sec0Q.GetProperty("isExamExclusive").GetBoolean());
            q1CorrectOptId = sec0Q.GetProperty("options")[0].GetProperty("id").GetString()!;

            var sec1 = sectionsArr[1];
            Assert.Equal("Section B - Logic", sec1.GetProperty("sectionTitle").GetString());
            Assert.Equal(1, sec1.GetProperty("questionCount").GetInt32());
            Assert.Equal(4.0, sec1.GetProperty("totalMarks").GetDouble());
            var sec1Q = sec1.GetProperty("questions")[0];
            q2Id = sec1Q.GetProperty("id").GetString()!;
            Assert.True(sec1Q.GetProperty("isExamExclusive").GetBoolean());
            q2CorrectOptAId = sec1Q.GetProperty("options")[0].GetProperty("id").GetString()!;
            q2CorrectOptCId = sec1Q.GetProperty("options")[2].GetProperty("id").GetString()!;
        }

        // Create Exam using section structure only (no global questionIds) and verify isolation from Question Bank
        var examCreateResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = $"Exclusive CSV Sections Exam {uniqueSuffix}",
            durationMinutes = 40,
            questionIds = Array.Empty<string>(),
            sections = new[]
            {
                new { title = "Section A - Core", description = "Part A", orderIndex = 0, questionIds = new[] { q1Id } },
                new { title = "Section B - Logic", description = "Part B", orderIndex = 1, questionIds = new[] { q2Id } }
            },
            totalMarks = 6,
            passingMarks = 3
        });
        examCreateResp.EnsureSuccessStatusCode();
        var examDto = (await examCreateResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam");
        var examId = examDto.GetProperty("examId").GetString()!;
        Assert.Equal(2, examDto.GetProperty("questionCount").GetInt32());
        Assert.Equal(2, examDto.GetProperty("sectionCount").GetInt32());

        (await teacherClient.PostAsync($"/api/v1/exams/{examId}/activate", null)).EnsureSuccessStatusCode();

        // Exam questions endpoint returns both exclusive questions bound to examId
        var examQsDoc = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}/questions");
        Assert.Equal(2, examQsDoc.GetProperty("questionIds").GetArrayLength());
        var boundQs = examQsDoc.GetProperty("questions").EnumerateArray().ToList();
        Assert.Equal(2, boundQs.Count);
        Assert.All(boundQs, q =>
        {
            Assert.True(q.GetProperty("isExamExclusive").GetBoolean());
            Assert.Equal(examId, q.GetProperty("exclusiveExamId").GetString());
        });

        // Shared Question Bank MUST NOT contain exam-exclusive CSV questions
        var bankQuestions = await teacherClient.GetFromJsonAsync<List<JsonElement>>("/api/v1/questions");
        Assert.DoesNotContain(bankQuestions!, q => q.GetProperty("id").GetString() == q1Id || q.GetProperty("id").GetString() == q2Id);
        Assert.DoesNotContain(bankQuestions!, q => q.GetProperty("questionText").GetString() == secAText || q.GetProperty("questionText").GetString() == secBText);

        // Student takes and passes the section-wise exclusive-question exam (100% auto-graded)
        var startResp = await studentClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        startResp.EnsureSuccessStatusCode();
        var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        (await studentClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{q1Id}/answer", new
        {
            selectedOption = q1CorrectOptId,
            selectedOptions = new[] { q1CorrectOptId }
        })).EnsureSuccessStatusCode();

        (await studentClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{q2Id}/answer", new
        {
            selectedOptions = new[] { q2CorrectOptAId, q2CorrectOptCId }
        })).EnsureSuccessStatusCode();

        (await studentClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();
        var attemptResult = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        Assert.Equal(6.0, attemptResult.GetProperty("totalScore").GetDouble());
        Assert.Equal(6.0, attemptResult.GetProperty("maxScore").GetDouble());
        Assert.Equal(100.0, attemptResult.GetProperty("percentage").GetDouble());
        Assert.True(attemptResult.GetProperty("isPassed").GetBoolean());

        // 3. Seed Question Bank with Subject/Topic questions and verify Random Auto-Generation + Auto-Create Exam
        var subName = $"Physics_{uniqueSuffix}";
        var topicOptics = $"Optics_{uniqueSuffix}";
        var topicThermo = $"Thermo_{uniqueSuffix}";
        var bankCsv = string.Join("\n",
            "QuestionText,Type,OptionA,OptionB,OptionC,OptionD,CorrectAnswer,Marks,Difficulty,Category,Subject,Topic",
            $"\"Optics Q1 {uniqueSuffix}\",\"MCQ\",\"Refraction\",\"Diffraction\",\"Reflection\",\"Dispersion\",\"A\",2,\"Easy\",\"Science\",\"{subName}\",\"{topicOptics}\"",
            $"\"Optics Q2 {uniqueSuffix}\",\"MCQ\",\"Concave\",\"Convex\",\"Plane\",\"Cylindrical\",\"B\",2,\"Easy\",\"Science\",\"{subName}\",\"{topicOptics}\"",
            $"\"Optics Q3 {uniqueSuffix}\",\"MCQ\",\"3e8\",\"3e6\",\"3e5\",\"3e4\",\"A\",2,\"Medium\",\"Science\",\"{subName}\",\"{topicOptics}\"",
            $"\"Optics Q4 {uniqueSuffix}\",\"MCQ\",\"Virtual\",\"Real\",\"Inverted\",\"None\",\"A\",2,\"Medium\",\"Science\",\"{subName}\",\"{topicOptics}\"",
            $"\"Thermo Q1 {uniqueSuffix}\",\"MCQ\",\"Energy conservation\",\"Entropy\",\"Zero Kelvin\",\"Pressure\",\"A\",3,\"Medium\",\"Science\",\"{subName}\",\"{topicThermo}\"",
            $"\"Thermo Q2 {uniqueSuffix}\",\"MCQ\",\"Entropy increases\",\"Force equals ma\",\"Constant volume\",\"Ideal gas\",\"A\",3,\"Medium\",\"Science\",\"{subName}\",\"{topicThermo}\"",
            $"\"Thermo Q3 {uniqueSuffix}\",\"MCQ\",\"Isochoric\",\"Adiabatic\",\"Isobaric\",\"Isothermal\",\"B\",3,\"Hard\",\"Science\",\"{subName}\",\"{topicThermo}\""
        );

        using (var bankForm = new MultipartFormDataContent())
        {
            bankForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(bankCsv)), "file", "bank_physics.csv");
            var seedResp = await teacherClient.PostAsync("/api/v1/questions/import/csv?skipInvalidRows=false&defaultStatus=4", bankForm);
            seedResp.EnsureSuccessStatusCode();
            var seedDoc = await seedResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(7, seedDoc.GetProperty("importedCount").GetInt32());
        }

        // Auto-generate sections randomly by Subject and Topic
        var autoGenResp = await teacherClient.PostAsJsonAsync("/api/v1/exams/auto-generate-questions", new
        {
            onlyPublished = true,
            allowPartial = false,
            rules = new object[]
            {
                new { sectionTitle = "Optics Section", subject = subName, topic = topicOptics, count = 2 },
                new { sectionTitle = "Thermo Section", subject = subName, topic = topicThermo, count = 2 }
            }
        });
        autoGenResp.EnsureSuccessStatusCode();
        var autoGenDoc = await autoGenResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(autoGenDoc.GetProperty("success").GetBoolean());
        Assert.Equal(4, autoGenDoc.GetProperty("totalQuestions").GetInt32());
        Assert.Equal(10.0, autoGenDoc.GetProperty("totalMarks").GetDouble()); // 2*2 + 2*3 = 10

        var genSections = autoGenDoc.GetProperty("sections");
        Assert.Equal(2, genSections.GetArrayLength());
        Assert.Equal(2, genSections[0].GetProperty("selectedCount").GetInt32());
        Assert.Equal(2, genSections[1].GetProperty("selectedCount").GetInt32());

        var selectedIds = genSections[0].GetProperty("questionIds").EnumerateArray().Select(x => x.GetString()!)
            .Concat(genSections[1].GetProperty("questionIds").EnumerateArray().Select(x => x.GetString()!))
            .ToList();
        Assert.Equal(4, selectedIds.Distinct().Count());
        Assert.DoesNotContain(q1Id, selectedIds);
        Assert.DoesNotContain(q2Id, selectedIds);

        // Requesting more questions than available with allowPartial=false returns 400 BadRequest
        var overflowResp = await teacherClient.PostAsJsonAsync("/api/v1/exams/auto-generate-questions", new
        {
            onlyPublished = true,
            allowPartial = false,
            rules = new object[]
            {
                new { sectionTitle = "Too Many", subject = subName, topic = topicOptics, count = 20 }
            }
        });
        Assert.Equal(HttpStatusCode.BadRequest, overflowResp.StatusCode);

        // Auto-create complete exam directly from Subject/Topic counts (Subject+Topic + Topic-only rule)
        var autoCreateResp = await teacherClient.PostAsJsonAsync("/api/v1/exams/auto-create", new
        {
            title = $"Auto Physics Exam {uniqueSuffix}",
            description = "Generated from Subject and Topic rules",
            durationMinutes = 45,
            type = 0, // MCQ
            status = 3, // Active
            onlyPublished = true,
            allowPartial = false,
            rules = new object[]
            {
                new { sectionTitle = "Optics Random", subject = subName, count = 3 },
                new { sectionTitle = "Thermo Random", topic = topicThermo, count = 2 }
            }
        });
        autoCreateResp.EnsureSuccessStatusCode();
        var autoCreateDoc = await autoCreateResp.Content.ReadFromJsonAsync<JsonElement>();
        var createdExam = autoCreateDoc.GetProperty("exam");
        var autoExamId = createdExam.GetProperty("examId").GetString()!;
        Assert.Equal(5, createdExam.GetProperty("questionCount").GetInt32());
        Assert.Equal(2, createdExam.GetProperty("sectionCount").GetInt32());

        var autoExamQs = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{autoExamId}/questions");
        Assert.Equal(5, autoExamQs.GetProperty("questionIds").GetArrayLength());
        var autoQsList = autoExamQs.GetProperty("questions").EnumerateArray().ToList();
        Assert.Equal(5, autoQsList.Select(q => q.GetProperty("id").GetString()).Distinct().Count());
        Assert.All(autoQsList, q => Assert.False(q.GetProperty("isExamExclusive").GetBoolean()));
    }

    [Fact]
    public async Task Wallet_Dual100CoinReferrals_And_ExamCourseSeriesPurchases_Work()
    {
        using var anonClient = _factory.CreateClient();

        // 1. Register & verify Student A cleanly without referral
        var emailA = $"refA_{Guid.NewGuid():N}@example.com";
        var regA = await anonClient.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email = emailA,
            password = "Password123!",
            fullName = "Referrer Alice",
            role = UserRole.Student
        });
        regA.EnsureSuccessStatusCode();
        var otpA = await ReadOtpFromDbAsync(emailA);
        var verA = await anonClient.PostAsJsonAsync("/api/v1/auth/verify-email", new { email = emailA, otp = otpA });
        verA.EnsureSuccessStatusCode();
        var docA = await verA.Content.ReadFromJsonAsync<JsonElement>();
        var tokenA = docA.GetProperty("token").GetString()!;
        var refCodeA = docA.GetProperty("user").GetProperty("referralCode").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(refCodeA));

        using var clientA = _factory.CreateClient();
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        var balA0 = await clientA.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(0m, balA0.GetProperty("balance").GetDecimal());

        // Invalid referral code during signup must fail explicitly
        var badReg = await anonClient.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email = $"badref_{Guid.NewGuid():N}@example.com",
            password = "Password123!",
            fullName = "Bad Code User",
            role = UserRole.Student,
            referralCode = "DOESNOTEXIST99"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badReg.StatusCode);

        // 2. Register Student B using Student A's referral code -> credits 100 coins to BOTH upon email OTP verification
        var emailB = $"refB_{Guid.NewGuid():N}@example.com";
        var regB = await anonClient.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email = emailB,
            password = "Password123!",
            fullName = "Referred Bob",
            role = UserRole.Student,
            referralCode = refCodeA
        });
        regB.EnsureSuccessStatusCode();

        // Prior to OTP verification, Student A must NOT yet receive referral bonus
        var balABeforeVerify = await clientA.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(0m, balABeforeVerify.GetProperty("balance").GetDecimal());

        var otpB = await ReadOtpFromDbAsync(emailB);
        var verB = await anonClient.PostAsJsonAsync("/api/v1/auth/verify-email", new { email = emailB, otp = otpB });
        verB.EnsureSuccessStatusCode();
        var docB = await verB.Content.ReadFromJsonAsync<JsonElement>();
        var tokenB = docB.GetProperty("token").GetString()!;
        var refCodeB = docB.GetProperty("user").GetProperty("referralCode").GetString()!;
        Assert.NotEqual(refCodeA, refCodeB);

        using var clientB = _factory.CreateClient();
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);

        // Both Student A and Student B now have +100 coins
        var balA1 = await clientA.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        var balB1 = await clientB.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(100m, balA1.GetProperty("balance").GetDecimal());
        Assert.Equal(100m, balB1.GetProperty("balance").GetDecimal());

        var summaryA = await clientA.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/referral");
        Assert.Equal(1, summaryA.GetProperty("totalReferrals").GetInt32());
        Assert.Equal(100m, summaryA.GetProperty("totalCoinsEarned").GetDecimal());
        Assert.Equal(100m, summaryA.GetProperty("rewardPerReferral").GetDecimal());

        var summaryB = await clientB.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/referral");
        Assert.Equal(refCodeA, summaryB.GetProperty("referredByCode").GetString());
        Assert.Equal(100m, summaryB.GetProperty("welcomeBonusEarned").GetDecimal());
        Assert.False(summaryB.GetProperty("canApplyReferralCode").GetBoolean());

        // 3. Anti-abuse guards on /referral/apply: no double claim, no self-referral, no circular referral
        Assert.Equal(HttpStatusCode.BadRequest, (await clientB.PostAsJsonAsync("/api/v1/Wallet/referral/apply", new { referralCode = refCodeA })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await clientA.PostAsJsonAsync("/api/v1/Wallet/referral/apply", new { referralCode = refCodeA })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await clientA.PostAsJsonAsync("/api/v1/Wallet/referral/apply", new { referralCode = refCodeB })).StatusCode);

        // 4. Verified Student C applies Student A's referral code from Wallet -> both earn +100 coins (A reaches 200, C reaches 100)
        var emailC = $"refC_{Guid.NewGuid():N}@example.com";
        (await anonClient.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email = emailC,
            password = "Password123!",
            fullName = "Applied Charlie",
            role = UserRole.Student
        })).EnsureSuccessStatusCode();
        var otpC = await ReadOtpFromDbAsync(emailC);
        var verC = await anonClient.PostAsJsonAsync("/api/v1/auth/verify-email", new { email = emailC, otp = otpC });
        verC.EnsureSuccessStatusCode();
        var tokenC = (await verC.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        using var clientC = _factory.CreateClient();
        clientC.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenC);

        var applyResp = await clientC.PostAsJsonAsync("/api/v1/Wallet/referral/apply", new { referralCode = refCodeA });
        applyResp.EnsureSuccessStatusCode();
        var applyDoc = await applyResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(100m, applyDoc.GetProperty("balance").GetDecimal());

        var balA2 = await clientA.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(200m, balA2.GetProperty("balance").GetDecimal());

        var summaryA2 = await clientA.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/referral");
        Assert.Equal(2, summaryA2.GetProperty("totalReferrals").GetInt32());
        Assert.Equal(200m, summaryA2.GetProperty("totalCoinsEarned").GetDecimal());

        // 5. Teacher creates Paid Course (80 coins), Paid Exam (price 120, discount 60 => effective 60), and Paid Exam Series (100 coins containing Exam 2)
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_wal_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Paid exam Q1?",
            type = 0,
            options = new[] { new { id = "optA", text = "42" }, new { id = "optB", text = "99" } },
            correctAnswer = "optA",
            marks = 5.0,
            difficultyId = "easy"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var crsResp = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Coin Paid Course",
            description = "Purchasable via referral coins",
            level = 0,
            coursePrice = 80m
        });
        crsResp.EnsureSuccessStatusCode();
        var courseId = (await crsResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();

        var ex1Resp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Paid Mock Test 1",
            durationMinutes = 30,
            questionIds = new[] { qId },
            totalMarks = 5,
            passingMarks = 2,
            price = 120m,
            discountPrice = 60m
        });
        ex1Resp.EnsureSuccessStatusCode();
        var exam1Id = (await ex1Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{exam1Id}/activate", null)).EnsureSuccessStatusCode();

        var ex2Resp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Series Mock Test 2",
            durationMinutes = 30,
            questionIds = new[] { qId },
            totalMarks = 5,
            passingMarks = 2,
            price = 90m
        });
        ex2Resp.EnsureSuccessStatusCode();
        var exam2Id = (await ex2Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{exam2Id}/activate", null)).EnsureSuccessStatusCode();

        var serResp = await teacherClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Pro Exam Series",
            description = "Unlocks bundled exams",
            price = 100m,
            discountPrice = 0m
        });
        serResp.EnsureSuccessStatusCode();
        var seriesId = (await serResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;
        (await teacherClient.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/add-exam", new { examId = exam2Id })).EnsureSuccessStatusCode();

        // 6. Paid Exam Gating + Purchase with Referral Coins (Student B: 100 coins -> buys 60-coin exam -> 40 coins left)
        var unpurchasedStart = await clientB.PostAsJsonAsync("/api/v1/attempts", new { examId = exam1Id });
        Assert.Equal(HttpStatusCode.BadRequest, unpurchasedStart.StatusCode);

        var accessBefore = await clientB.GetFromJsonAsync<JsonElement>($"/api/v1/Enrollment/check-exam-access/{exam1Id}");
        Assert.False(accessBefore.GetProperty("hasAccess").GetBoolean());
        Assert.Equal(60m, accessBefore.GetProperty("effectivePrice").GetDecimal());

        (await clientB.PostAsJsonAsync("/api/v1/Enrollment/buy-exam", new { examId = exam1Id })).EnsureSuccessStatusCode();

        // Re-buying same exam returns BadRequest without double-debiting
        Assert.Equal(HttpStatusCode.BadRequest, (await clientB.PostAsJsonAsync("/api/v1/Enrollment/buy-exam", new { examId = exam1Id })).StatusCode);

        var balB2 = await clientB.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(40m, balB2.GetProperty("balance").GetDecimal());

        var attemptAfterBuy = await clientB.PostAsJsonAsync("/api/v1/attempts", new { examId = exam1Id });
        attemptAfterBuy.EnsureSuccessStatusCode();

        // Student B with 40 coins cannot buy 80-coin Course
        var poorBuyCourse = await clientB.PostAsJsonAsync("/api/v1/Enrollment/buy", new { courseId });
        Assert.Equal(HttpStatusCode.BadRequest, poorBuyCourse.StatusCode);

        // 7. Student C (100 coins) buys 80-coin Course -> balance drops to 20 coins
        (await clientC.PostAsJsonAsync("/api/v1/Enrollment/buy", new { courseId })).EnsureSuccessStatusCode();
        var balC2 = await clientC.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(20m, balC2.GetProperty("balance").GetDecimal());
        var crsAccessC = await clientC.GetFromJsonAsync<JsonElement>($"/api/v1/Enrollment/check-access/{courseId}");
        Assert.True(crsAccessC.GetProperty("hasAccess").GetBoolean());

        // 8. Student A (200 coins) buys 100-coin Exam Series -> balance 100 coins, exam2 inside series unlocked & startable
        (await clientA.PostAsJsonAsync("/api/v1/Enrollment/buy-series", new { seriesId })).EnsureSuccessStatusCode();
        var balA3 = await clientA.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(100m, balA3.GetProperty("balance").GetDecimal());

        var exam2AccessA = await clientA.GetFromJsonAsync<JsonElement>($"/api/v1/Enrollment/check-exam-access/{exam2Id}");
        Assert.True(exam2AccessA.GetProperty("hasAccess").GetBoolean());

        var startSeriesExamA = await clientA.PostAsJsonAsync("/api/v1/attempts", new { examId = exam2Id });
        startSeriesExamA.EnsureSuccessStatusCode();

        // Passbook transactions filter works cleanly for Student A
        var debitTxns = await clientA.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/transactions?type=DEBIT");
        Assert.Equal(1, debitTxns.GetProperty("totalRecords").GetInt32());
        Assert.Equal(100m, debitTxns.GetProperty("transactions")[0].GetProperty("amount").GetDecimal());
        Assert.Equal("ExamSeriesPurchase", debitTxns.GetProperty("transactions")[0].GetProperty("sourceService").GetString());
    }

    [Fact]
    public async Task ExamCreation_AtomicStatusSectionsValidationAndUpdate_Work()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_excr_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentId, _, _) = await SeedAndLoginUserAsync($"stud_excr_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        // 1. Validation rejections (end < start, passing > total, discount > price)
        var now = DateTime.UtcNow;
        Assert.Equal(HttpStatusCode.BadRequest, (await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Invalid Schedule Exam",
            durationMinutes = 30,
            totalMarks = 50,
            passingMarks = 20,
            scheduledStartTime = now.AddHours(2),
            scheduledEndTime = now.AddHours(1)
        })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Invalid Passing Marks",
            durationMinutes = 30,
            totalMarks = 20,
            passingMarks = 30
        })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Invalid Discount",
            durationMinutes = 30,
            totalMarks = 20,
            passingMarks = 10,
            price = 50m,
            discountPrice = 90m
        })).StatusCode);

        // 2. Single atomic POST /api/v1/exams persists status (Active), blockedStudents, blank-title section normalization & price
        var createResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "",
            title = "Atomic Active Exam",
            description = "",
            durationMinutes = 45,
            scheduledStartTime = now.AddMinutes(-5),
            scheduledEndTime = now.AddHours(2),
            type = 2, // Mixed
            status = 3, // Active directly
            questionIds = Array.Empty<string>(),
            sections = new[]
            {
                new { title = "", description = "", orderIndex = 0, questionIds = Array.Empty<string>() },
                new { title = "Part B", description = "Second", orderIndex = 1, questionIds = Array.Empty<string>() }
            },
            totalMarks = 50,
            passingMarks = 20,
            price = 40m,
            discountPrice = 25m,
            allowedStudents = Array.Empty<string>(),
            blockedStudents = new[] { studentId }
        });
        createResp.EnsureSuccessStatusCode();
        var createdDto = (await createResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam");
        var examId = createdDto.GetProperty("examId").GetString()!;
        Assert.Equal(3, createdDto.GetProperty("status").GetInt32()); // ExamStatus.Active directly on create!
        Assert.Equal(2, createdDto.GetProperty("sectionCount").GetInt32());
        Assert.Equal(25m, createdDto.GetProperty("discountPrice").GetDecimal());

        var fetchedExam = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}");
        Assert.Equal("Section 1", fetchedExam.GetProperty("sections")[0].GetProperty("title").GetString());
        Assert.Equal(studentId, fetchedExam.GetProperty("blockedStudents")[0].GetString());

        // 3. PUT update tolerates empty section titles & omitted createdBy cleanly
        var putResp = await teacherClient.PutAsJsonAsync($"/api/v1/exams/{examId}", new
        {
            examId,
            courseId = "",
            title = "Updated Atomic Exam",
            description = "",
            durationMinutes = 60,
            type = 0,
            status = 3,
            questionIds = Array.Empty<string>(),
            sections = new[]
            {
                new { title = "", description = "", orderIndex = 0, questionIds = Array.Empty<string>() }
            },
            totalMarks = 100,
            passingMarks = 40,
            price = 0m,
            discountPrice = 0m,
            allowedStudents = Array.Empty<string>(),
            blockedStudents = Array.Empty<string>()
        });
        putResp.EnsureSuccessStatusCode();

        var afterPut = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}");
        Assert.Equal("Updated Atomic Exam", afterPut.GetProperty("title").GetString());
        Assert.Equal("Section 1", afterPut.GetProperty("sections")[0].GetProperty("title").GetString());
    }

    [Fact]
    public async Task Phase1_BuildingBlocks_Pipeline_And_HealthProbes_Work()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Correlation-Id", "phase1-corr-test-001");

        var liveResp = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);
        Assert.True(liveResp.Headers.TryGetValues("X-Correlation-Id", out var corrVals));
        Assert.Equal("phase1-corr-test-001", corrVals!.First());
        Assert.Equal("DENY", liveResp.Headers.GetValues("X-Frame-Options").First());

        var readyResp = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyResp.StatusCode);

        using var scope = _factory.Services.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetService<ExamPlatform.BuildingBlocks.Abstractions.ICqrsDispatcher>());
        Assert.NotNull(scope.ServiceProvider.GetService<ExamPlatform.BuildingBlocks.Abstractions.IUnitOfWork>());
        Assert.NotNull(scope.ServiceProvider.GetService<ExamPlatform.BuildingBlocks.Security.ICurrentUser>());
        Assert.NotNull(scope.ServiceProvider.GetService<ExamPlatform.BuildingBlocks.Security.IResourceAuthorizationService>());
        var poolOpts = scope.ServiceProvider.GetRequiredService<ExamPlatform.BuildingBlocks.Persistence.MongoDbPoolOptions>();
        Assert.Equal(500, poolOpts.MaxConnectionPoolSize);
    }

    [Fact]
    public async Task Phase2_Identity_Examination_And_QuestionBank_Hardening_Works()
    {
        var (adminId, adminToken, _) = await SeedAndLoginUserAsync($"adm_p2_{Guid.NewGuid():N}@example.com", UserRole.Admin);
        var (teacherAId, teacherAToken, _) = await SeedAndLoginUserAsync($"teachA_p2_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (teacherBId, teacherBToken, _) = await SeedAndLoginUserAsync($"teachB_p2_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentId, studentToken, _) = await SeedAndLoginUserAsync($"stud_p2_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        using var teacherAClient = _factory.CreateClient();
        teacherAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherAToken);

        using var teacherBClient = _factory.CreateClient();
        teacherBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherBToken);

        using var studentClient = _factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 1. Admin cannot create a SuperAdmin account or reserved system role names
        var createSuperAdmin = await adminClient.PostAsJsonAsync("/api/v1/users", new
        {
            email = $"escalate_{Guid.NewGuid():N}@example.com",
            password = "Password123!",
            fullName = "Blocked Escalation",
            role = UserRole.SuperAdmin
        });
        Assert.Equal(HttpStatusCode.Forbidden, createSuperAdmin.StatusCode);

        var createReservedRole = await adminClient.PostAsJsonAsync("/api/v1/roles", new
        {
            name = "Admin",
            description = "Attempt to shadow built-in Admin role"
        });
        Assert.Equal(HttpStatusCode.BadRequest, createReservedRole.StatusCode);

        // 2. QuestionBank: Formula-trigger export neutralization, self-approval block, and owner scoping
        var qCreate = await teacherAClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "=SUM(1,2) what is this formula?",
            type = 0,
            options = new[] { new { id = "a", text = "3" }, new { id = "b", text = "4" } },
            correctAnswer = "a",
            correctOptions = new[] { "a" },
            marks = 2.0,
            difficultyId = "easy"
        });
        qCreate.EnsureSuccessStatusCode();
        var qId = (await qCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        // Teacher B cannot view Teacher A's Draft question
        var teacherBReadDraft = await teacherBClient.GetAsync($"/api/v1/questions/{qId}");
        Assert.Equal(HttpStatusCode.Forbidden, teacherBReadDraft.StatusCode);

        // Self-approval blocked for Teacher A
        (await teacherAClient.PostAsync($"/api/v1/questions/{qId}/submit-review", null)).EnsureSuccessStatusCode();
        var selfApprove = await teacherAClient.PostAsJsonAsync($"/api/v1/questions/{qId}/approve", new { comment = "Self" });
        Assert.Equal(HttpStatusCode.Forbidden, selfApprove.StatusCode);

        // Peer Teacher B approves non-exclusive question, then Teacher A publishes it
        var peerApprove = await teacherBClient.PostAsJsonAsync($"/api/v1/questions/{qId}/approve", new { comment = "Looks good" });
        peerApprove.EnsureSuccessStatusCode();
        (await teacherAClient.PostAsync($"/api/v1/questions/{qId}/publish", null)).EnsureSuccessStatusCode();

        // Owner CSV export neutralizes formula cells
        var exportResp = await teacherAClient.PostAsJsonAsync("/api/v1/questions/export", new { format = "csv" });
        exportResp.EnsureSuccessStatusCode();
        var exportedCsv = await exportResp.Content.ReadAsStringAsync();
        Assert.Contains("'=SUM(1,2) what is this formula?", exportedCsv);

        // 3. Examination: Ownership isolation, HTML instruction sanitization, & student questionIds redaction
        var examCreate = await teacherAClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "CRS-P2",
            title = "Phase 2 Security Exam",
            durationMinutes = 30,
            type = 0,
            status = 1, // Published
            questionIds = new[] { qId },
            totalMarks = 2,
            passingMarks = 1,
            instructionsHtml = "<p>Welcome</p><script>alert('xss')</script><div onclick=\"evil()\">Safe</div>"
        });
        examCreate.EnsureSuccessStatusCode();
        var examId = (await examCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        // Teacher B cannot delete or modify Teacher A's exam or candidates/versions
        var teacherBDelete = await teacherBClient.DeleteAsync($"/api/v1/exams/{examId}");
        Assert.Equal(HttpStatusCode.Forbidden, teacherBDelete.StatusCode);
        var teacherBAddQ = await teacherBClient.PostAsJsonAsync($"/api/v1/exams/{examId}/questions", new { questionId = qId });
        Assert.Equal(HttpStatusCode.Forbidden, teacherBAddQ.StatusCode);

        // Student GET /exams/{examId} receives questionCount & sanitized instructions but empty questionIds
        var studentExam = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}");
        Assert.Equal(1, studentExam.GetProperty("questionCount").GetInt32());
        Assert.Equal(0, studentExam.GetProperty("questionIds").GetArrayLength());
        var sanitizedInstructions = studentExam.GetProperty("instructionsHtml").GetString() ?? string.Empty;
        Assert.DoesNotContain("<script", sanitizedInstructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick=", sanitizedInstructions, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Phase3_ExamAttemptEngine_AutosaveRevisionsIdempotencyDeadlinesAndOutbox_Work()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_p3_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentAId, studentAToken, _) = await SeedAndLoginUserAsync($"studA_p3_{Guid.NewGuid():N}@example.com", UserRole.Student);
        var (_, studentBToken, _) = await SeedAndLoginUserAsync($"studB_p3_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentAClient = _factory.CreateClient();
        studentAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentAToken);

        using var studentBClient = _factory.CreateClient();
        studentBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentBToken);

        var q1Resp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Phase 3 Question 1",
            type = 0,
            options = new[] { new { id = "opt1", text = "Wrong" }, new { id = "opt2", text = "Correct" } },
            correctAnswer = "opt2",
            correctOptions = new[] { "opt2" },
            marks = 4.0,
            difficultyId = "easy"
        });
        q1Resp.EnsureSuccessStatusCode();
        var q1Id = (await q1Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var qOtherResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Unrelated Bank Question",
            type = 0,
            options = new[] { new { id = "x1", text = "A" } },
            correctAnswer = "x1",
            correctOptions = new[] { "x1" },
            marks = 10.0,
            difficultyId = "easy"
        });
        qOtherResp.EnsureSuccessStatusCode();
        var qOtherId = (await qOtherResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var examCreate = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "CRS-P3",
            title = "Phase 3 Concurrent Exam",
            durationMinutes = 30,
            type = 0,
            status = 3, // Active
            questionIds = new[] { q1Id },
            totalMarks = 4,
            passingMarks = 2,
            settings = new { showResultsImmediately = true, enableAutoSubmit = true }
        });
        examCreate.EnsureSuccessStatusCode();
        var examId = (await examCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        // 1. Concurrent start requests return the exact same single active attempt
        var startTasks = await Task.WhenAll(
            studentAClient.PostAsJsonAsync("/api/v1/attempts", new { examId }),
            studentAClient.PostAsJsonAsync("/api/v1/attempts", new { examId }));
        startTasks[0].EnsureSuccessStatusCode();
        startTasks[1].EnsureSuccessStatusCode();
        var attemptId0 = (await startTasks[0].Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;
        var attemptId1 = (await startTasks[1].Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;
        Assert.Equal(attemptId0, attemptId1);
        var attemptId = attemptId0;

        // 2. Pause/Resume forbidden for students; allowed for Teacher
        var studentPause = await studentAClient.PostAsync($"/api/v1/attempts/{attemptId}/pause", null);
        Assert.Equal(HttpStatusCode.Forbidden, studentPause.StatusCode);
        (await teacherClient.PostAsync($"/api/v1/attempts/{attemptId}/pause", null)).EnsureSuccessStatusCode();
        (await teacherClient.PostAsync($"/api/v1/attempts/{attemptId}/resume", null)).EnsureSuccessStatusCode();

        // 3. Revisioned & idempotent autosave via PUT /responses/{questionId}
        var save1 = await studentAClient.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{q1Id}", new
        {
            selectedOption = "opt1",
            revision = 1,
            clientRequestId = "p3-req-1"
        });
        save1.EnsureSuccessStatusCode();
        var save1Json = await save1.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Saved", save1Json.GetProperty("status").GetString());
        Assert.Equal(1, save1Json.GetProperty("revision").GetInt64());

        // Exact retry with same clientRequestId -> IdempotentReplay
        var replay = await studentAClient.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{q1Id}", new
        {
            selectedOption = "opt1",
            revision = 1,
            clientRequestId = "p3-req-1"
        });
        replay.EnsureSuccessStatusCode();
        var replayJson = await replay.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(replayJson.GetProperty("idempotentReplay").GetBoolean());

        // Newer revision succeeds (opt2)
        var save2 = await studentAClient.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{q1Id}", new
        {
            selectedOption = "opt2",
            revision = 2,
            clientRequestId = "p3-req-2"
        });
        save2.EnsureSuccessStatusCode();

        // Out-of-order stale revision rejected with 409 Conflict
        var stale = await studentAClient.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{q1Id}", new
        {
            selectedOption = "opt1",
            revision = 1,
            clientRequestId = "p3-req-stale"
        });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // 4. Cross-exam question injection rejected on both PUT /responses and POST /sync
        var injectedSave = await studentAClient.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{qOtherId}", new
        {
            selectedOption = "x1",
            revision = 1,
            clientRequestId = "p3-inject"
        });
        Assert.Equal(HttpStatusCode.BadRequest, injectedSave.StatusCode);

        var injectedSync = await studentAClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/sync", new
        {
            answers = new[] { new { questionId = qOtherId, selectedOption = "x1" } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, injectedSync.StatusCode);

        // 5. Timer exposes authoritative serverUtcNow and expiresAt
        var timer = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/attempts/{attemptId}/timer");
        Assert.True(timer.TryGetProperty("serverUtcNow", out _));
        Assert.True(timer.TryGetProperty("expiresAt", out _));
        Assert.True(timer.GetProperty("timeRemainingSeconds").GetInt32() > 1000);

        // 6. Idempotent submission evaluates opt2 (4/4) and marks outbox Processed
        var submit1 = await studentAClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null);
        submit1.EnsureSuccessStatusCode();
        var submit2 = await studentAClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null);
        submit2.EnsureSuccessStatusCode();
        var submit2Json = await submit2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(submit2Json.GetProperty("alreadySubmitted").GetBoolean());

        var result = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        Assert.Equal(4.0, result.GetProperty("totalScore").GetDouble());

        // 7. Deadline enforcement + expiration sweeper auto-submits overdue attempt
        var bStart = await studentBClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        bStart.EnsureSuccessStatusCode();
        var attemptBId = (await bStart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        using (var scope = _factory.Services.CreateScope())
        {
            var attemptDb = scope.ServiceProvider.GetRequiredService<ExamAttemptService.Services.MongoDbService>();
            await attemptDb.ExamAttempts.UpdateOneAsync(
                a => a.Id == attemptBId,
                Builders<ExamAttemptService.Models.ExamAttempt>.Update.Set(a => a.ExpiresAt, DateTime.UtcNow.AddMinutes(-2)));
        }

        var lateSave = await studentBClient.PutAsJsonAsync($"/api/v1/attempts/{attemptBId}/responses/{q1Id}", new
        {
            selectedOption = "opt2",
            revision = 1,
            clientRequestId = "p3-late"
        });
        Assert.Equal(HttpStatusCode.BadRequest, lateSave.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var attemptService = scope.ServiceProvider.GetRequiredService<ExamAttemptService.Services.AttemptManagementService>();
            var expiredProcessed = await attemptService.ProcessExpiredAttemptsAsync();
            Assert.True(expiredProcessed >= 1);
        }

        var expiredB = await studentBClient.GetFromJsonAsync<JsonElement>($"/api/v1/attempts/{attemptBId}");
        Assert.True(expiredB.GetProperty("autoSubmitted").GetBoolean());
        Assert.Contains(expiredB.GetProperty("status").GetInt32(), new[] { 3, 4 }); // Submitted (3) or Evaluated (4)
        _ = studentAId;
    }
}
