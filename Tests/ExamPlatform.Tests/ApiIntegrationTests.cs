using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AuthService.Models;
using AuthService.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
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
        "proctoring", "video", "course", "enrollment", "wallet", "analytics", "storage", "worker"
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
        builder.UseSetting("MongoDb:StorageDatabase", $"{DbPrefix}_storage");
        builder.UseSetting("MongoDb:WorkerDatabase", $"{DbPrefix}_worker");
        builder.UseSetting("Email:Provider", "Log");
        builder.UseSetting("Storage:Provider", "Local");
        builder.UseSetting("Storage:LocalRoot", TempStorageRoot);
        builder.UseSetting("InternalAuth:ServiceKey", TestInternalKey);
        builder.UseSetting("RateLimiting:AuthPermitLimit", "500");
        builder.UseSetting("MongoDb:ServerSelectionTimeoutSeconds", "30");
        builder.UseSetting("MongoDb:ConnectTimeoutSeconds", "20");
        builder.UseSetting("MongoDb:WaitQueueTimeoutSeconds", "30");
        builder.UseSetting("MongoDb:MinConnectionPoolSize", "0");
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

[Collection("MongoIntegration")]
public class ApiIntegrationTests : IClassFixture<ExamApiFactory>
{
    private readonly ExamApiFactory _factory;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public ApiIntegrationTests(ExamApiFactory factory)
    {
        _factory = factory;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Secret, string Password)> _mfaSecrets = new();

    private async Task<string> GetReauthTokenAsync(HttpClient authedClient, string userId)
    {
        var (secret, password) = _mfaSecrets[userId];
        var resp = await authedClient.PostAsJsonAsync("/api/v1/auth/reauthenticate", new
        {
            password,
            code = AuthService.Services.TotpHelper.ComputeCode(secret, DateTime.UtcNow)
        });
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("reauthToken").GetString()!;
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
        JsonElement doc;
        string? enrolledSecret = null;
        if (resp.StatusCode == HttpStatusCode.Unauthorized && role is UserRole.Admin or UserRole.SuperAdmin)
        {
            var challenge = await resp.Content.ReadFromJsonAsync<JsonElement>();
            var enrollTok = challenge.GetProperty("mfaChallengeToken").GetString()!;
            var startResp = await client.PostAsJsonAsync("/api/v1/auth/mfa/enroll/start", new { mfaChallengeToken = enrollTok });
            startResp.EnsureSuccessStatusCode();
            enrolledSecret = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
            var confirmResp = await client.PostAsJsonAsync("/api/v1/auth/mfa/enroll/confirm", new
            {
                mfaChallengeToken = enrollTok,
                code = AuthService.Services.TotpHelper.ComputeCode(enrolledSecret, DateTime.UtcNow)
            });
            confirmResp.EnsureSuccessStatusCode();
            doc = await confirmResp.Content.ReadFromJsonAsync<JsonElement>();
        }
        else
        {
            resp.EnsureSuccessStatusCode();
            doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        }
        var userId = doc.GetProperty("user").GetProperty("userId").GetString()!;
        if (enrolledSecret != null)
            _mfaSecrets[userId] = (enrolledSecret, password);
        return (
            userId,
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

        // Dynamic RBAC mutations are SuperAdmin-only; Admin gets 403 Forbidden
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsJsonAsync("/api/v1/permissions", new { name = "exams.grade", description = "Can grade exams" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsJsonAsync("/api/v1/roles", new { name = "Grader", description = "Grader role" })).StatusCode);

        var (_, superAdminToken, _) = await SeedAndLoginUserAsync($"super_{Guid.NewGuid():N}@example.com", UserRole.SuperAdmin);
        using var superAdminClient = _factory.CreateClient();
        superAdminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", superAdminToken);

        // Create Permission & Role, Patch Role (tests JsonElement BSON fix), Assign Role to userId (tests u.UserId lookup fix)
        var createPerm = await superAdminClient.PostAsJsonAsync("/api/v1/permissions", new { name = "exams.grade", description = "Can grade exams" });
        createPerm.EnsureSuccessStatusCode();
        var permId = (await createPerm.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("permissionId").GetString()!;

        var createRole = await superAdminClient.PostAsJsonAsync("/api/v1/roles", new { name = "Grader", description = "Grader role" });
        createRole.EnsureSuccessStatusCode();
        var roleId = (await createRole.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("roleId").GetString()!;

        var patchRole = await superAdminClient.PatchAsJsonAsync($"/api/v1/roles/{roleId}", new { description = "Updated grader role" });
        patchRole.EnsureSuccessStatusCode();

        var assignPerm = await superAdminClient.PostAsJsonAsync($"/api/v1/roles/{roleId}/permissions", new { permissionIds = new[] { permId } });
        assignPerm.EnsureSuccessStatusCode();

        var assignRoleUser = await superAdminClient.PostAsync($"/api/v1/roles/{roleId}/users/{teacherUserId}", null);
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

        // Enrollment consumed the current TOTP time step (replay prevention), so use the next 30s window step (+1 drift)
        var liveTotpCode = TotpHelper.ComputeCode(secret, DateTime.UtcNow.AddSeconds(30));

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

        // Valid PDF upload -> Local storage fallback -> Bare JWT blocked (401) without signed ticket
        string uploadedUrl;
        byte[] pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%ValidTestPdf\n%%EOF");
        using (var pdfForm = new MultipartFormDataContent())
        {
            var pdfContent = new ByteArrayContent(pdfBytes);
            pdfContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            pdfForm.Add(pdfContent, "file", "syllabus.pdf");
            var uploadOk = await teacherClient.PostAsync("/api/v1/files/upload-course-pdf", pdfForm);
            uploadOk.EnsureSuccessStatusCode();
            uploadedUrl = (await uploadOk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
            Assert.StartsWith("/api/v1/files/download/", uploadedUrl);

            // Phase 6: bare JWT without signed ticket cannot download protected course-materials
            var bareJwtBlocked = await studentClient.GetAsync(uploadedUrl);
            Assert.Equal(HttpStatusCode.Unauthorized, bareJwtBlocked.StatusCode);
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

        var mediaResp = await studentClient.PostAsync($"/api/v1/courses/{courseId}/items/{itemId}/media-access", null);
        mediaResp.EnsureSuccessStatusCode();
        var signedUrl = (await mediaResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("streamUrl").GetString()!;
        var dlBytes = await studentClient.GetByteArrayAsync(signedUrl);
        Assert.Equal(pdfBytes, dlBytes);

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
            difficultyId = "easy"
        });
        q1Resp.EnsureSuccessStatusCode();
        var q1Obj = (await q1Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question");
        var q1Id = q1Obj.GetProperty("id").GetString()!;
        Assert.False(q1Obj.TryGetProperty("correctAnswer", out _));
        Assert.False(q1Obj.TryGetProperty("marks", out _));
        Assert.False(q1Obj.TryGetProperty("negativeMarks", out _));
        Assert.False(q1Obj.TryGetProperty("explanation", out _));

        var q2Resp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Select prime numbers",
            type = 1, // MultipleCorrect
            options = new[] { new { id = "p2", text = "2" }, new { id = "p3", text = "3" }, new { id = "p4", text = "4" } },
            difficultyId = "medium"
        });
        q2Resp.EnsureSuccessStatusCode();
        var q2Id = (await q2Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        // Publish & verify students are forbidden from calling /questions/bulk directly
        (await teacherClient.PostAsync($"/api/v1/questions/{q1Id}/publish", null)).EnsureSuccessStatusCode();
        (await teacherClient.PostAsync($"/api/v1/questions/{q2Id}/publish", null)).EnsureSuccessStatusCode();

        var studentBulkQ = await studentAClient.PostAsJsonAsync("/api/v1/questions/bulk", new[] { q1Id, q2Id });
        Assert.Equal(HttpStatusCode.Forbidden, studentBulkQ.StatusCode);

        // 2. Create Exam with section-based marks (5 marks per question), TotalMarks = 10, PassingMarks = 6
        var examResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "CRS-100",
            title = "Midterm Evaluation",
            description = "Automated scoring test",
            durationMinutes = 45,
            type = 0,
            questionIds = Array.Empty<string>(),
            sections = new[]
            {
                new { title = "Core Section", description = "Part 1", orderIndex = 0, marksPerQuestion = 5.0, negativeMarksPerQuestion = 1.0, questionIds = new[] { q1Id, q2Id } }
            },
            defaultMarksPerQuestion = 5.0,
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

        // 5. Student A submits attempt -> PendingCalculation awaiting Answer Key -> Teacher uploads Answer Key -> Auto-matches to 10/10 + Notification!
        var submitResp = await studentAClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null);
        submitResp.EnsureSuccessStatusCode();

        // Single-attempt enforcement: Student A cannot start a second attempt once submitted
        var reexamResp = await studentAClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        Assert.Equal(HttpStatusCode.BadRequest, reexamResp.StatusCode);

        var pendingResults = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/exams/{examId}/results");
        Assert.Equal(0, pendingResults[0].GetProperty("status").GetInt32()); // PendingCalculation
        Assert.True(pendingResults[0].GetProperty("isAwaitingAnswerKey").GetBoolean());

        var saveKeyResp = await teacherClient.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new object[]
            {
                new { questionId = q1Id, correctAnswer = "opt1", correctOptions = new[] { "opt1" } },
                new { questionId = q2Id, correctOptions = new[] { "p2", "p3" } }
            },
            autoEvaluate = true,
            publishResults = true
        });
        saveKeyResp.EnsureSuccessStatusCode();

        var resultResp = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        var resultId = resultResp.GetProperty("id").GetString()!;
        Assert.Equal(10.0, resultResp.GetProperty("totalScore").GetDouble());
        Assert.True(resultResp.GetProperty("isPassed").GetBoolean());
        Assert.Single(resultResp.GetProperty("sectionBreakdown").EnumerateArray());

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
                new { questionText = "Imported Q1", type = 0, difficultyId = "easy" }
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
        Assert.Contains("QuestionText_En,QuestionText_Hi", tplCsv);
        Assert.Contains("OptionA_En,OptionA_Hi", tplCsv);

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
            "QuestionText,Type,OptionA,OptionB,OptionC,OptionD,Difficulty,Category,Subject,Topic",
            "\"What is 2 + 2, reliably?\",MCQ,3,4,5,6,Easy,Arithmetic,Elementary Math,Addition",
            "Select all prime numbers,MultipleCorrect,2,4,5,9,Medium,Arithmetic,Number Theory,Primes",
            "Earth orbits the Sun.,TrueFalse,,,,,Easy,Astronomy,Planetary Science,Solar System",
            "Invalid broken MCQ without options,MCQ,,,,,Easy,Arithmetic,Elementary Math,Addition");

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

        // 7. End-to-End compatibility check: create exam with CSV-imported questions + section marks, upload answer key post-exam -> verify 100%
        var mcqDetail = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/questions/{mcqId}");
        var multiDetail = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/questions/{multiId}");
        var tfDetail = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/questions/{tfId}");

        Assert.False(mcqDetail.TryGetProperty("correctAnswer", out _));
        var mcqOptBId = mcqDetail.GetProperty("options")[1].GetProperty("id").GetString()!;
        var multiOptAId = multiDetail.GetProperty("options")[0].GetProperty("id").GetString()!;
        var multiOptCId = multiDetail.GetProperty("options")[2].GetProperty("id").GetString()!;
        var tfOptTrueId = tfDetail.GetProperty("options")[0].GetProperty("id").GetString()!;

        var examCreateResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "CSV Imported Question Exam",
            durationMinutes = 30,
            questionIds = Array.Empty<string>(),
            sections = new[]
            {
                new { title = "Section 1", orderIndex = 0, marksPerQuestion = 2.0, negativeMarksPerQuestion = 0.5, questionIds = new[] { mcqId } },
                new { title = "Section 2", orderIndex = 1, marksPerQuestion = 4.0, negativeMarksPerQuestion = 0.0, questionIds = new[] { multiId } },
                new { title = "Section 3", orderIndex = 2, marksPerQuestion = 1.0, negativeMarksPerQuestion = 0.0, questionIds = new[] { tfId } }
            },
            settings = new { showResultsImmediately = true }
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

        (await teacherClient.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new object[]
            {
                new { questionId = mcqId, correctAnswer = mcqOptBId, correctOptions = new[] { mcqOptBId } },
                new { questionId = multiId, correctOptions = new[] { multiOptAId, multiOptCId } },
                new { questionId = tfId, correctAnswer = tfOptTrueId, correctOptions = new[] { tfOptTrueId } }
            },
            autoEvaluate = true,
            publishResults = true
        })).EnsureSuccessStatusCode();

        var resultDoc = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        Assert.Equal(7.0, resultDoc.GetProperty("totalScore").GetDouble()); // 2 + 4 + 1 = 7
        Assert.Equal(7.0, resultDoc.GetProperty("maxScore").GetDouble());
        Assert.Equal(100.0, resultDoc.GetProperty("percentage").GetDouble());
        Assert.True(resultDoc.GetProperty("isPassed").GetBoolean());
        Assert.Equal(3, resultDoc.GetProperty("sectionBreakdown").GetArrayLength());

        // Prevent unused warning on studentId
        Assert.False(string.IsNullOrEmpty(studentId));
    }

    [Fact]
    public async Task ProtectedMedia_CoursePdfsAndVideos_OpenOnlyOnPlatform_WithSignedStreamingAndAccessChecks()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_media_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentId, studentToken, _) = await SeedAndLoginUserAsync($"stud_media_{Guid.NewGuid():N}@example.com", UserRole.Student);
        var (_, otherStudentToken, _) = await SeedAndLoginUserAsync($"stud_other_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var anonClient = _factory.CreateClient();
        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentClient = _factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        using var otherStudentClient = _factory.CreateClient();
        otherStudentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", otherStudentToken);

        // 1. Self-hosted video uploads are disabled (YouTube-only video policy); students remain 403.
        using (var fakeVideoForm = new MultipartFormDataContent())
        {
            fakeVideoForm.Add(new ByteArrayContent(Encoding.ASCII.GetBytes("<html>not a video</html>")), "file", "fake.mp4");
            Assert.Equal(HttpStatusCode.BadRequest, (await teacherClient.PostAsync("/api/v1/files/upload-course-video", fakeVideoForm)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsync("/api/v1/files/upload-course-video", fakeVideoForm)).StatusCode);
        }

        // 2. Upload valid PDF (videos use YouTube URLs only)
        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%PlatformOnlyPdf\n%%EOF");
        string pdfUrl;
        using (var pdfForm = new MultipartFormDataContent())
        {
            var c = new ByteArrayContent(pdfBytes);
            c.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            pdfForm.Add(c, "file", "notes.pdf");
            var up = await teacherClient.PostAsync("/api/v1/files/upload-course-pdf", pdfForm);
            up.EnsureSuccessStatusCode();
            pdfUrl = (await up.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
            Assert.StartsWith("/api/v1/files/download/course-materials/", pdfUrl);
        }

        const string rawYouTubeUrl = "https://youtu.be/dQw4w9WgXcQ?si=sharetest";
        const string canonicalYouTubeUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
        const string expectedYouTubeEmbedUrl = "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0&modestbranding=1";

        // 3. Direct download of protected PDF without signed ticket is blocked (both anon and bare JWT 401!)
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync(pdfUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await studentClient.GetAsync(pdfUrl)).StatusCode);

        // 4. Paid Course with Free Preview YouTube Video + Locked PDF redacts locked ContentUrl & enforces YouTube-only URLs
        var courseResp = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Protected Media Course",
            description = "PDF & YouTube video lock test",
            level = 0,
            coursePrice = 50m
        });
        courseResp.EnsureSuccessStatusCode();
        var courseId = (await courseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();

        var secResp = await teacherClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new { title = "Protected Module" });
        secResp.EnsureSuccessStatusCode();
        var secId = (await secResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sectionId").GetString()!;

        // Non-YouTube or local video path is rejected (400 BadRequest)
        var rejectedVidResp = await teacherClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{secId}/items", new
        {
            title = "Disallowed Self-Hosted Video",
            type = 0,
            contentUrl = "/api/v1/files/download/course-videos/sample.mp4",
            isFreePreview = true,
            durationSeconds = 120
        });
        Assert.Equal(HttpStatusCode.BadRequest, rejectedVidResp.StatusCode);

        var previewVidItemResp = await teacherClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{secId}/items", new
        {
            title = "Preview Lecture",
            type = 0,
            contentUrl = rawYouTubeUrl,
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

        // Unenrolled student sees normalized preview YouTube URL, locked PDF URL is redacted & media-access is 403
        var unenrolledCourse = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}");
        var unenrolledItems = unenrolledCourse.GetProperty("sections")[0].GetProperty("items");
        Assert.Equal(canonicalYouTubeUrl, unenrolledItems[0].GetProperty("contentUrl").GetString());
        Assert.Equal(string.Empty, unenrolledItems[1].GetProperty("contentUrl").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsync($"/api/v1/courses/{courseId}/items/{lockedPdfItemId}/media-access", null)).StatusCode);

        // Free preview video media-access returns privacy-enhanced YouTube embed URL (no server-hosted stream)
        var previewAccessResp = await studentClient.PostAsync($"/api/v1/courses/{courseId}/items/{previewVidItemId}/media-access", null);
        previewAccessResp.EnsureSuccessStatusCode();
        var previewAccessJson = await previewAccessResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expectedYouTubeEmbedUrl, previewAccessJson.GetProperty("streamUrl").GetString());
        Assert.False(previewAccessJson.GetProperty("isLocalHosted").GetBoolean());
        Assert.Equal("youtube", previewAccessJson.GetProperty("provider").GetString());

        // Top up wallet, enroll, and unlock PDF media-access with signed ticket + ticket-owner binding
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

        // Direct tab navigation on protected PDF is blocked (403); another logged-in student cannot replay ticket (403)
        using (var navReq = new HttpRequestMessage(HttpMethod.Get, signedPdfUrl))
        {
            navReq.Headers.Add("Sec-Fetch-Dest", "document");
            navReq.Headers.Add("Sec-Fetch-Mode", "navigate");
            Assert.Equal(HttpStatusCode.Forbidden, (await anonClient.SendAsync(navReq)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await otherStudentClient.GetAsync(signedPdfUrl)).StatusCode);

        var fetchedPdfBytes = await studentClient.GetByteArrayAsync(signedPdfUrl);
        Assert.Equal(pdfBytes, fetchedPdfBytes);

        // 5. VideoClassesService YouTube-only enforcement, authorization & media-access
        var vcCreate = await teacherClient.PostAsJsonAsync("/api/v1/videos/courses", new
        {
            title = "Paid Video Course",
            description = "YouTube-only playback",
            isFree = false,
            price = 25m
        });
        vcCreate.EnsureSuccessStatusCode();
        var vcId = (await vcCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("course").GetProperty("id").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/videos/courses/{vcId}/publish", null)).EnsureSuccessStatusCode();

        var chCreate = await teacherClient.PostAsJsonAsync($"/api/v1/videos/courses/{vcId}/chapters", new
        {
            courseId = vcId,
            title = "Chapter 1"
        });
        chCreate.EnsureSuccessStatusCode();
        var chId = (await chCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("chapter").GetProperty("id").GetString()!;

        // Reject non-YouTube URL in VideoClassesService lesson
        var badVcLesson = await teacherClient.PostAsJsonAsync("/api/v1/videos/lessons", new
        {
            chapterId = chId,
            title = "Rejected Non-YouTube Lesson",
            videoUrl = "/api/v1/files/download/course-videos/bad.mp4",
            durationSeconds = 60
        });
        Assert.Equal(HttpStatusCode.BadRequest, badVcLesson.StatusCode);

        var lesCreate = await teacherClient.PostAsJsonAsync("/api/v1/videos/lessons", new
        {
            chapterId = chId,
            title = "Protected YouTube Lesson",
            videoUrl = rawYouTubeUrl,
            durationSeconds = 60,
            isFree = false
        });
        lesCreate.EnsureSuccessStatusCode();
        var lessonId = (await lesCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lesson").GetProperty("id").GetString()!;

        // Chapter lesson list redacts paid VideoUrl for unenrolled users
        var anonLessons = await anonClient.GetFromJsonAsync<JsonElement[]>($"/api/v1/videos/courses/chapters/{chId}/lessons");
        Assert.NotNull(anonLessons);
        Assert.Single(anonLessons!);
        Assert.Equal(string.Empty, anonLessons![0].GetProperty("videoUrl").GetString());

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync($"/api/v1/videos/lessons/{lessonId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.GetAsync($"/api/v1/videos/lessons/{lessonId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsync($"/api/v1/videos/lessons/{lessonId}/media-access", null)).StatusCode);

        (await studentClient.PostAsync($"/api/v1/videos/courses/{vcId}/enroll", null)).EnsureSuccessStatusCode();
        var vcAccessResp = await studentClient.PostAsync($"/api/v1/videos/lessons/{lessonId}/media-access", null);
        vcAccessResp.EnsureSuccessStatusCode();
        var vcAccessJson = await vcAccessResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expectedYouTubeEmbedUrl, vcAccessJson.GetProperty("streamUrl").GetString());
        Assert.False(vcAccessJson.GetProperty("isLocalHosted").GetBoolean());
        Assert.Equal("youtube", vcAccessJson.GetProperty("provider").GetString());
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
            "Section,QuestionText,Type,OptionA,OptionB,OptionC,OptionD,Difficulty",
            $"\"Section A - Core\",\"{secAText}\",\"MCQ\",\"Paris\",\"Berlin\",\"Rome\",\"Madrid\",\"Easy\"",
            $"\"Section B - Logic\",\"{secBText}\",\"MultipleCorrect\",\"2\",\"4\",\"3\",\"6\",\"Medium\""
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
            var sec0Q = sec0.GetProperty("questions")[0];
            q1Id = sec0Q.GetProperty("id").GetString()!;
            Assert.True(sec0Q.GetProperty("isExamExclusive").GetBoolean());
            q1CorrectOptId = sec0Q.GetProperty("options")[0].GetProperty("id").GetString()!;

            var sec1 = sectionsArr[1];
            Assert.Equal("Section B - Logic", sec1.GetProperty("sectionTitle").GetString());
            Assert.Equal(1, sec1.GetProperty("questionCount").GetInt32());
            var sec1Q = sec1.GetProperty("questions")[0];
            q2Id = sec1Q.GetProperty("id").GetString()!;
            Assert.True(sec1Q.GetProperty("isExamExclusive").GetBoolean());
            q2CorrectOptAId = sec1Q.GetProperty("options")[0].GetProperty("id").GetString()!;
            q2CorrectOptCId = sec1Q.GetProperty("options")[2].GetProperty("id").GetString()!;
        }

        // Create Exam using section structure only (no global questionIds) with section-level scoring and verify isolation from Question Bank
        var examCreateResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = $"Exclusive CSV Sections Exam {uniqueSuffix}",
            durationMinutes = 40,
            questionIds = Array.Empty<string>(),
            sections = new[]
            {
                new { title = "Section A - Core", description = "Part A", orderIndex = 0, marksPerQuestion = 2.0, negativeMarksPerQuestion = 0.0, questionIds = new[] { q1Id } },
                new { title = "Section B - Logic", description = "Part B", orderIndex = 1, marksPerQuestion = 4.0, negativeMarksPerQuestion = 0.0, questionIds = new[] { q2Id } }
            },
            totalMarks = 6,
            passingMarks = 3,
            settings = new { showResultsImmediately = true }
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

        // Upload Answer Key via CSV template/import after exam & auto-match
        var akTplResp = await teacherClient.GetAsync($"/api/v1/exams/{examId}/answer-key/template");
        akTplResp.EnsureSuccessStatusCode();
        var akCsv = string.Join("\n",
            "Section,QuestionId,QuestionText,Type,Options,CorrectAnswer,CorrectOptions",
            $"Section A - Core,{q1Id},\"{secAText}\",MCQ,\"\",A,",
            $"Section B - Logic,{q2Id},\"{secBText}\",MultipleCorrect,\"\",,A|C");
        using (var akForm = new MultipartFormDataContent())
        {
            akForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(akCsv)), "file", "ak.csv");
            var akResp = await teacherClient.PostAsync($"/api/v1/exams/{examId}/answer-key/import-csv?autoEvaluate=true&publishResults=true", akForm);
            akResp.EnsureSuccessStatusCode();
            var akDoc = await akResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2, akDoc.GetProperty("matchedCount").GetInt32());
        }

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
            "QuestionText,Type,OptionA,OptionB,OptionC,OptionD,Difficulty,Category,Subject,Topic",
            $"\"Optics Q1 {uniqueSuffix}\",\"MCQ\",\"Refraction\",\"Diffraction\",\"Reflection\",\"Dispersion\",\"Easy\",\"Science\",\"{subName}\",\"{topicOptics}\"",
            $"\"Optics Q2 {uniqueSuffix}\",\"MCQ\",\"Concave\",\"Convex\",\"Plane\",\"Cylindrical\",\"Easy\",\"Science\",\"{subName}\",\"{topicOptics}\"",
            $"\"Optics Q3 {uniqueSuffix}\",\"MCQ\",\"3e8\",\"3e6\",\"3e5\",\"3e4\",\"Medium\",\"Science\",\"{subName}\",\"{topicOptics}\"",
            $"\"Optics Q4 {uniqueSuffix}\",\"MCQ\",\"Virtual\",\"Real\",\"Inverted\",\"None\",\"Medium\",\"Science\",\"{subName}\",\"{topicOptics}\"",
            $"\"Thermo Q1 {uniqueSuffix}\",\"MCQ\",\"Energy conservation\",\"Entropy\",\"Zero Kelvin\",\"Pressure\",\"Medium\",\"Science\",\"{subName}\",\"{topicThermo}\"",
            $"\"Thermo Q2 {uniqueSuffix}\",\"MCQ\",\"Entropy increases\",\"Force equals ma\",\"Constant volume\",\"Ideal gas\",\"Medium\",\"Science\",\"{subName}\",\"{topicThermo}\"",
            $"\"Thermo Q3 {uniqueSuffix}\",\"MCQ\",\"Isochoric\",\"Adiabatic\",\"Isobaric\",\"Isothermal\",\"Hard\",\"Science\",\"{subName}\",\"{topicThermo}\""
        );

        using (var bankForm = new MultipartFormDataContent())
        {
            bankForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(bankCsv)), "file", "bank_physics.csv");
            var seedResp = await teacherClient.PostAsync("/api/v1/questions/import/csv?skipInvalidRows=false&defaultStatus=4", bankForm);
            seedResp.EnsureSuccessStatusCode();
            var seedDoc = await seedResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(7, seedDoc.GetProperty("importedCount").GetInt32());
        }

        // Auto-generate sections randomly by Subject and Topic with per-section marks
        var autoGenResp = await teacherClient.PostAsJsonAsync("/api/v1/exams/auto-generate-questions", new
        {
            onlyPublished = true,
            allowPartial = false,
            rules = new object[]
            {
                new { sectionTitle = "Optics Section", subject = subName, topic = topicOptics, count = 2, marksPerQuestion = 2.0 },
                new { sectionTitle = "Thermo Section", subject = subName, topic = topicThermo, count = 2, marksPerQuestion = 3.0 }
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
            questionText = "Paid series/course exam Q1?",
            type = 0,
            options = new[] { new { id = "optA", text = "42" }, new { id = "optB", text = "99" } },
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
            title = "Series Mock Test 1",
            durationMinutes = 30,
            questionIds = new[] { qId },
            totalMarks = 5,
            passingMarks = 2
        });
        ex1Resp.EnsureSuccessStatusCode();
        var exam1Id = (await ex1Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{exam1Id}/activate", null)).EnsureSuccessStatusCode();

        var ex2Resp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Course Included Exam 2",
            courseId,
            durationMinutes = 30,
            questionIds = new[] { qId },
            totalMarks = 5,
            passingMarks = 2
        });
        ex2Resp.EnsureSuccessStatusCode();
        var exam2Id = (await ex2Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/exams/{exam2Id}/activate", null)).EnsureSuccessStatusCode();

        // Series priced 120 with 60 discount (effective 60 coins) containing exam1Id
        var serResp = await teacherClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Pro Exam Series",
            description = "Unlocks bundled exams",
            price = 120m,
            discountPrice = 60m,
            isPublished = true
        });
        serResp.EnsureSuccessStatusCode();
        var seriesId = (await serResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;
        (await teacherClient.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/add-exam", new { examId = exam1Id })).EnsureSuccessStatusCode();

        // 6. Direct buy-exam is disabled; exam bundled in paid ExamSeries requires buying the series (60 coins -> 40 coins left)
        Assert.Equal(HttpStatusCode.BadRequest, (await clientB.PostAsJsonAsync("/api/v1/Enrollment/buy-exam", new { examId = exam1Id })).StatusCode);

        var unpurchasedStart = await clientB.PostAsJsonAsync("/api/v1/attempts", new { examId = exam1Id });
        Assert.Equal(HttpStatusCode.BadRequest, unpurchasedStart.StatusCode);

        var accessBefore = await clientB.GetFromJsonAsync<JsonElement>($"/api/v1/Enrollment/check-exam-access/{exam1Id}");
        Assert.False(accessBefore.GetProperty("hasAccess").GetBoolean());
        Assert.True(accessBefore.GetProperty("requiresCourseOrSeries").GetBoolean());

        (await clientB.PostAsJsonAsync("/api/v1/Enrollment/buy-series", new { seriesId })).EnsureSuccessStatusCode();

        // Re-buying same series returns BadRequest without double-debiting
        Assert.Equal(HttpStatusCode.BadRequest, (await clientB.PostAsJsonAsync("/api/v1/Enrollment/buy-series", new { seriesId })).StatusCode);

        var balB2 = await clientB.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(40m, balB2.GetProperty("balance").GetDecimal());

        var attemptAfterBuy = await clientB.PostAsJsonAsync("/api/v1/attempts", new { examId = exam1Id });
        attemptAfterBuy.EnsureSuccessStatusCode();

        // Student B with 40 coins cannot buy 80-coin Course
        var poorBuyCourse = await clientB.PostAsJsonAsync("/api/v1/Enrollment/buy", new { courseId });
        Assert.Equal(HttpStatusCode.BadRequest, poorBuyCourse.StatusCode);

        // 7. Student C (100 coins) buys 80-coin Course -> balance drops to 20 coins and exam2Id inside Course unlocks automatically
        (await clientC.PostAsJsonAsync("/api/v1/Enrollment/buy", new { courseId })).EnsureSuccessStatusCode();
        var balC2 = await clientC.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(20m, balC2.GetProperty("balance").GetDecimal());
        var crsAccessC = await clientC.GetFromJsonAsync<JsonElement>($"/api/v1/Enrollment/check-access/{courseId}");
        Assert.True(crsAccessC.GetProperty("hasAccess").GetBoolean());
        var courseExamStartC = await clientC.PostAsJsonAsync("/api/v1/attempts", new { examId = exam2Id });
        courseExamStartC.EnsureSuccessStatusCode();

        // 8. Student A (200 coins) buys a 100-coin Exam Series -> balance 100 coins, exam2 inside series unlocked & startable
        var ser2Resp = await teacherClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Master Exam Series",
            description = "100-coin bundle containing exam2",
            price = 100m,
            discountPrice = 0m,
            isPublished = true
        });
        ser2Resp.EnsureSuccessStatusCode();
        var series2Id = (await ser2Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;
        (await teacherClient.PostAsJsonAsync($"/api/v1/exam-series/{series2Id}/add-exam", new { examId = exam2Id })).EnsureSuccessStatusCode();

        (await clientA.PostAsJsonAsync("/api/v1/Enrollment/buy-series", new { seriesId = series2Id })).EnsureSuccessStatusCode();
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

        // 1. Validation rejections (end < start, passing > total, negativeMarks > marks)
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
            title = "Invalid Negative Marks",
            durationMinutes = 30,
            totalMarks = 20,
            passingMarks = 10,
            defaultMarksPerQuestion = 2.0,
            defaultNegativeMarksPerQuestion = 5.0
        })).StatusCode);

        // 2. Single atomic POST /api/v1/exams persists status (Active), blockedStudents, blank-title section normalization & section scoring (no exam price)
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
                new { title = "", description = "", orderIndex = 0, marksPerQuestion = 4.0, negativeMarksPerQuestion = 1.0, questionIds = Array.Empty<string>() },
                new { title = "Part B", description = "Second", orderIndex = 1, marksPerQuestion = 2.0, negativeMarksPerQuestion = 0.5, questionIds = Array.Empty<string>() }
            },
            defaultMarksPerQuestion = 2.5,
            defaultNegativeMarksPerQuestion = 0.5,
            totalMarks = 50,
            passingMarks = 20,
            allowedStudents = Array.Empty<string>(),
            blockedStudents = new[] { studentId }
        });
        createResp.EnsureSuccessStatusCode();
        var createdDto = (await createResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam");
        var examId = createdDto.GetProperty("examId").GetString()!;
        Assert.Equal(3, createdDto.GetProperty("status").GetInt32()); // ExamStatus.Active directly on create!
        Assert.Equal(2, createdDto.GetProperty("sectionCount").GetInt32());
        Assert.False(createdDto.TryGetProperty("price", out _));
        Assert.Equal(2.5, createdDto.GetProperty("defaultMarksPerQuestion").GetDouble());

        var fetchedExam = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}");
        Assert.Equal("Section 1", fetchedExam.GetProperty("sections")[0].GetProperty("title").GetString());
        Assert.Equal(4.0, fetchedExam.GetProperty("sections")[0].GetProperty("marksPerQuestion").GetDouble());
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
                new { title = "", description = "", orderIndex = 0, marksPerQuestion = 3.0, negativeMarksPerQuestion = 0.5, questionIds = Array.Empty<string>() }
            },
            totalMarks = 100,
            passingMarks = 40,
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
        Assert.Equal(HttpStatusCode.Forbidden, createReservedRole.StatusCode);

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
            defaultMarksPerQuestion = 4.0,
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

        // 6. Idempotent submission waits for post-exam Answer Key, then uploading key evaluates opt2 (4/4) and marks outbox Processed
        var submit1 = await studentAClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null);
        submit1.EnsureSuccessStatusCode();
        var submit2 = await studentAClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null);
        submit2.EnsureSuccessStatusCode();
        var submit2Json = await submit2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(submit2Json.GetProperty("alreadySubmitted").GetBoolean());

        // Single attempt enforcement: cannot retake once submitted
        var retakeResp = await studentAClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        Assert.Equal(HttpStatusCode.BadRequest, retakeResp.StatusCode);

        // Teacher uploads Answer Key post-exam -> evaluates Student A's submitted attempt to 4.0/4.0
        (await teacherClient.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new[] { new { questionId = q1Id, correctAnswer = "opt2", correctOptions = new[] { "opt2" } } },
            autoEvaluate = true,
            publishResults = true
        })).EnsureSuccessStatusCode();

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
            if (expiredProcessed == 0)
            {
                var attemptDb = scope.ServiceProvider.GetRequiredService<ExamAttemptService.Services.MongoDbService>();
                var sweptByHost = await attemptDb.ExamAttempts.Find(a => a.Id == attemptBId).FirstOrDefaultAsync();
                Assert.NotNull(sweptByHost);
                Assert.True(sweptByHost!.AutoSubmitted);
            }
            else
            {
                Assert.True(expiredProcessed >= 1);
            }
        }

        var expiredB = await studentBClient.GetFromJsonAsync<JsonElement>($"/api/v1/attempts/{attemptBId}");
        Assert.True(expiredB.GetProperty("autoSubmitted").GetBoolean());
        Assert.Contains(expiredB.GetProperty("status").GetInt32(), new[] { 3, 4 }); // Submitted (3) or Evaluated (4)
        _ = studentAId;
    }

    [Fact]
    public async Task Phase4_ResultsSecurity_Concurrency_ReopenInvalidation_ProctoringOffload_And_SignalRHubAuth_Work()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_p4_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, otherTeacherToken, _) = await SeedAndLoginUserAsync($"teach2_p4_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentAId, studentAToken, _) = await SeedAndLoginUserAsync($"studA_p4_{Guid.NewGuid():N}@example.com", UserRole.Student);
        var (_, studentBToken, _) = await SeedAndLoginUserAsync($"studB_p4_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentAClient = _factory.CreateClient();
        studentAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentAToken);

        using var studentBClient = _factory.CreateClient();
        studentBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentBToken);

        // 1. Create MCQ (2m in Sec 1) + two Subjective questions (4m each in Sec 2) => total 10 marks, ShowResultsImmediately = false
        var qMcq = await (await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Phase 4 MCQ",
            type = 0,
            options = new[] { new { id = "a", text = "No" }, new { id = "b", text = "Yes" } },
            difficultyId = "easy"
        })).Content.ReadFromJsonAsync<JsonElement>();
        var qMcqId = qMcq.GetProperty("question").GetProperty("id").GetString()!;

        var qSub1 = await (await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Explain CAP theorem",
            type = 3, // Subjective
            difficultyId = "medium"
        })).Content.ReadFromJsonAsync<JsonElement>();
        var qSub1Id = qSub1.GetProperty("question").GetProperty("id").GetString()!;

        var qSub2 = await (await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Explain Consistent Hashing",
            type = 3, // Subjective
            difficultyId = "medium"
        })).Content.ReadFromJsonAsync<JsonElement>();
        var qSub2Id = qSub2.GetProperty("question").GetProperty("id").GetString()!;

        var examCreate = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId = "CRS-P4",
            title = "Phase 4 Proctored Subjective Exam",
            durationMinutes = 45,
            type = 2, // Mixed
            status = 3, // Active
            questionIds = Array.Empty<string>(),
            sections = new[]
            {
                new { title = "Objective Part", orderIndex = 0, marksPerQuestion = 2.0, negativeMarksPerQuestion = 0.0, questionIds = new[] { qMcqId } },
                new { title = "Subjective Part", orderIndex = 1, marksPerQuestion = 4.0, negativeMarksPerQuestion = 0.0, questionIds = new[] { qSub1Id, qSub2Id } }
            },
            totalMarks = 10,
            passingMarks = 4,
            settings = new { showResultsImmediately = false, requireProctoring = true, enableAutoSubmit = true }
        });
        examCreate.EnsureSuccessStatusCode();
        var examId = (await examCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        // 2. Student A starts attempt; Student B cannot hijack Student A's attempt in proctoring/start
        var attemptResp = await studentAClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        attemptResp.EnsureSuccessStatusCode();
        var attemptId = (await attemptResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        var hijackProc = await studentBClient.PostAsJsonAsync("/api/v1/proctoring/start", new { attemptId, examId });
        Assert.Equal(HttpStatusCode.Forbidden, hijackProc.StatusCode);

        var startProc = await studentAClient.PostAsJsonAsync("/api/v1/proctoring/start", new { attemptId, examId });
        startProc.EnsureSuccessStatusCode();
        var sessionId = (await startProc.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session").GetProperty("id").GetString()!;

        // Valid snapshot is offloaded cleanly (storageUrl present, no imageBase64 retained on session)
        var jpegBytes = new byte[128];
        jpegBytes[0] = 0xFF; jpegBytes[1] = 0xD8; jpegBytes[2] = 0xFF; jpegBytes[3] = 0xE0;
        jpegBytes[^2] = 0xFF; jpegBytes[^1] = 0xD9;
        var jpegPayload = $"data:image/jpeg;base64,{Convert.ToBase64String(jpegBytes)}";

        var snapResp = await studentAClient.PostAsJsonAsync("/api/v1/proctoring/snapshot", new
        {
            sessionId,
            imageBase64 = jpegPayload,
            type = 0
        });
        snapResp.EnsureSuccessStatusCode();
        var snapJson = await snapResp.Content.ReadFromJsonAsync<JsonElement>();
        var storageUrl = snapJson.GetProperty("storageUrl").GetString()!;
        Assert.StartsWith("/api/v1/files/download/proctoring-snapshots/", storageUrl);
        Assert.True(snapJson.GetProperty("analysis").GetProperty("faceDetected").GetBoolean());

        var sessionView = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/proctoring/session/{sessionId}");
        Assert.True(sessionView.GetProperty("snapshotCount").GetInt32() >= 1);
        var storedSnap = sessionView.GetProperty("snapshots")[0];
        Assert.Contains("?ticket=", storedSnap.GetProperty("storageUrl").GetString() ?? string.Empty);
        Assert.False(storedSnap.TryGetProperty("imageBase64", out var b64Prop) && !string.IsNullOrEmpty(b64Prop.GetString()));

        // Corrupted frame returns 400 and does NOT fabricate random violations
        var badSnapResp = await studentAClient.PostAsJsonAsync("/api/v1/proctoring/snapshot", new
        {
            sessionId,
            imageBase64 = "corrupt-invalid-bytes",
            type = 0
        });
        Assert.Equal(HttpStatusCode.BadRequest, badSnapResp.StatusCode);

        // 3. Submit answers -> AwaitingManualGrading (unpublished results blocked from students!)
        (await studentAClient.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{qMcqId}", new { selectedOption = "b", revision = 1, clientRequestId = "p4-q1" })).EnsureSuccessStatusCode();
        (await studentAClient.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{qSub1Id}", new { textAnswer = "Consistency, Availability, Partition tolerance", revision = 1, clientRequestId = "p4-q2" })).EnsureSuccessStatusCode();
        (await studentAClient.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{qSub2Id}", new { textAnswer = "Hash ring with virtual nodes", revision = 1, clientRequestId = "p4-q3" })).EnsureSuccessStatusCode();
        (await studentAClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();

        // Teacher uploads post-exam answer key for MCQ -> auto-matches MCQ while subjective stays AwaitingManualGrading
        (await teacherClient.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new[] { new { questionId = qMcqId, correctAnswer = "b", correctOptions = new[] { "b" } } },
            autoEvaluate = true,
            publishResults = false
        })).EnsureSuccessStatusCode();

        // Student cannot view unpublished / awaiting-manual result or leaderboard
        Assert.Equal(HttpStatusCode.Forbidden, (await studentAClient.GetAsync($"/api/v1/queries/attempts/{attemptId}/result")).StatusCode);

        var teacherResults = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/exams/{examId}/results");
        var resultId = teacherResults[0].GetProperty("id").GetString()!;
        Assert.Equal(1, teacherResults[0].GetProperty("status").GetInt32()); // AwaitingManualGrading

        Assert.Equal(HttpStatusCode.Forbidden, (await studentAClient.GetAsync($"/api/v1/results/{resultId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await studentAClient.GetAsync($"/api/v1/results/{resultId}/report")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await studentAClient.GetAsync($"/api/v1/results/{resultId}/breakdown")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await studentAClient.GetAsync($"/api/v1/results/{resultId}/rank")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await studentAClient.PostAsJsonAsync("/api/v1/certificates/generate", new { resultId })).StatusCode);

        var publicLeaderboardBefore = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/exams/{examId}/leaderboard");
        Assert.Equal(0, publicLeaderboardBefore.GetProperty("leaderboard").GetArrayLength());

        // Teacher cannot publish before completing manual grades
        Assert.Equal(HttpStatusCode.BadRequest, (await teacherClient.PostAsync($"/api/v1/results/{resultId}/publish", null)).StatusCode);

        // Concurrent manual grades for qSub1 and qSub2 must NOT clobber each other!
        var gradeTasks = await Task.WhenAll(
            teacherClient.PutAsJsonAsync($"/api/v1/results/{resultId}/questions/{qSub1Id}/grade", new { score = 4.0 }),
            teacherClient.PutAsJsonAsync($"/api/v1/results/{resultId}/questions/{qSub2Id}/grade", new { score = 4.0 }));
        gradeTasks[0].EnsureSuccessStatusCode();
        gradeTasks[1].EnsureSuccessStatusCode();

        var afterGrades = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/results/{resultId}");
        Assert.Equal(10.0, afterGrades.GetProperty("totalScore").GetDouble());
        Assert.Equal(100.0, afterGrades.GetProperty("percentage").GetDouble());
        Assert.Equal(2, afterGrades.GetProperty("status").GetInt32()); // Calculated

        // Teacher finalizes & publishes -> Student A can view, leaderboard populates, certificate omits UserId PII on public verify
        (await teacherClient.PostAsync($"/api/v1/results/{resultId}/finalize", null)).EnsureSuccessStatusCode();
        (await teacherClient.PostAsync($"/api/v1/results/{resultId}/publish", null)).EnsureSuccessStatusCode();

        var publishedStudentView = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/results/{resultId}");
        Assert.Equal(10.0, publishedStudentView.GetProperty("totalScore").GetDouble());

        var publicLeaderboardAfter = await studentAClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/exams/{examId}/leaderboard");
        Assert.Equal(1, publicLeaderboardAfter.GetProperty("leaderboard").GetArrayLength());

        var certResp = await studentAClient.PostAsJsonAsync("/api/v1/certificates/generate", new { resultId });
        certResp.EnsureSuccessStatusCode();
        var verCode = (await certResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("verificationCode").GetString()!;

        using var anonClient = _factory.CreateClient();
        var verifyPublic = await anonClient.GetFromJsonAsync<JsonElement>($"/api/v1/certificates/{verCode}/verify");
        Assert.True(verifyPublic.GetProperty("valid").GetBoolean());
        var publicCertObj = verifyPublic.GetProperty("certificate");
        Assert.False(publicCertObj.TryGetProperty("userId", out _));

        // 4. SignalR Hub Auth & Isolation Tests (ProctoringHub, NotificationHub, LiveClassHub)
        await using var unauthNotifHub = BuildHubConnection("/hubs/notifications", token: null);
        await Assert.ThrowsAnyAsync<Exception>(() => unauthNotifHub.StartAsync());

        await using var studentAProcHub = BuildHubConnection("/hubs/proctoring", studentAToken);
        await using var studentBProcHub = BuildHubConnection("/hubs/proctoring", studentBToken);
        await using var monitorTeacherHub = BuildHubConnection("/hubs/proctoring", teacherToken);
        await using var idleTeacherHub = BuildHubConnection("/hubs/proctoring", otherTeacherToken);

        var monitorFrames = new List<string>();
        var idleTeacherFrames = new List<string>();
        monitorTeacherHub.On<JsonElement>("LiveFrame", payload => monitorFrames.Add(payload.GetProperty("sessionId").GetString()!));
        idleTeacherHub.On<JsonElement>("LiveFrame", payload => idleTeacherFrames.Add(payload.GetProperty("sessionId").GetString()!));

        await Task.WhenAll(
            studentAProcHub.StartAsync(),
            studentBProcHub.StartAsync(),
            monitorTeacherHub.StartAsync(),
            idleTeacherHub.StartAsync());

        // Student cannot invoke staff proctor operations or send frames into Student A's session
        await Assert.ThrowsAnyAsync<HubException>(() => studentAProcHub.InvokeAsync("SendAlertToStudent", studentAId, "spoof"));
        await Assert.ThrowsAnyAsync<HubException>(() => studentBProcHub.InvokeAsync("SendFrame", sessionId, jpegPayload));

        // Only monitoring teacher receives LiveFrame (no global "proctors" broadcast)
        await monitorTeacherHub.InvokeAsync("MonitorStudent", sessionId);
        await studentAProcHub.InvokeAsync("SendFrame", sessionId, jpegPayload);
        await Task.Delay(250);
        Assert.Single(monitorFrames);
        Assert.Empty(idleTeacherFrames);

        // LiveClassHub enrollment & instructor ShareScreen enforcement
        var vcResp = await (await teacherClient.PostAsJsonAsync("/api/v1/videos/courses", new
        {
            title = "Phase 4 Paid Video Course",
            description = "Protected classroom",
            isFree = false,
            price = 50m
        })).Content.ReadFromJsonAsync<JsonElement>();
        var vcCourseId = vcResp.GetProperty("course").GetProperty("id").GetString()!;

        var chapResp = await (await teacherClient.PostAsJsonAsync($"/api/v1/videos/courses/{vcCourseId}/chapters", new
        {
            courseId = vcCourseId,
            title = "Chapter 1"
        })).Content.ReadFromJsonAsync<JsonElement>();
        var chapId = chapResp.GetProperty("chapter").GetProperty("id").GetString()!;

        var lessonResp = await (await teacherClient.PostAsJsonAsync("/api/v1/videos/lessons", new
        {
            chapterId = chapId,
            title = "Live Workshop",
            type = 1 // LiveClass
        })).Content.ReadFromJsonAsync<JsonElement>();
        var lessonId = lessonResp.GetProperty("lesson").GetProperty("id").GetString()!;

        var lcResp = await (await teacherClient.PostAsJsonAsync("/api/v1/videos/live", new
        {
            lessonId,
            scheduledStartTime = DateTime.UtcNow.AddMinutes(-5),
            maxAttendees = 50,
            enableChat = true,
            enableQA = true
        })).Content.ReadFromJsonAsync<JsonElement>();
        var liveClassId = lcResp.GetProperty("liveClass").GetProperty("id").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/videos/live/{liveClassId}/start", null)).EnsureSuccessStatusCode();

        // Seed StudentProgress enrollment for Student A in paid video course
        using (var scope = _factory.Services.CreateScope())
        {
            var videoDb = scope.ServiceProvider.GetRequiredService<VideoClassesService.Services.MongoDbService>();
            await videoDb.StudentProgress.InsertOneAsync(new VideoClassesService.Models.StudentProgress
            {
                StudentId = studentAId,
                CourseId = vcCourseId,
                TotalLessons = 1
            });
        }

        await using var studentBLiveHub = BuildHubConnection("/hubs/liveclass", studentBToken);
        await using var studentALiveHub = BuildHubConnection("/hubs/liveclass", studentAToken);
        await using var teacherLiveHub = BuildHubConnection("/hubs/liveclass", teacherToken);
        await Task.WhenAll(studentBLiveHub.StartAsync(), studentALiveHub.StartAsync(), teacherLiveHub.StartAsync());

        // Unenrolled Student B rejected from joining paid live class; Student A allowed but cannot ShareScreen; Teacher can ShareScreen
        await Assert.ThrowsAnyAsync<HubException>(() => studentBLiveHub.InvokeAsync("JoinClass", liveClassId));
        await studentALiveHub.InvokeAsync("JoinClass", liveClassId);
        await Assert.ThrowsAnyAsync<HubException>(() => studentALiveHub.InvokeAsync("ShareScreen", liveClassId, true));
        await teacherLiveHub.InvokeAsync("ShareScreen", liveClassId, true);

        // 5. Reopening an evaluated attempt invalidates its stale Result & revokes its stale Certificate
        (await teacherClient.PostAsync($"/api/v1/attempts/{attemptId}/reopen", null)).EnsureSuccessStatusCode();
        var verifyAfterReopen = await anonClient.GetAsync($"/api/v1/certificates/{verCode}/verify");
        Assert.Equal(HttpStatusCode.NotFound, verifyAfterReopen.StatusCode);

        var staleResult = await teacherClient.GetFromJsonAsync<JsonElement>($"/api/v1/results/{resultId}");
        Assert.Equal(0, staleResult.GetProperty("status").GetInt32()); // ResultStatus.PendingCalculation
    }

    [Fact]
    public async Task Phase5_WalletAcidTransactions_ConcurrentDoubleSpendProtection_RenewalPricing_And_AccessParity_Work()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_p5_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentId, studentToken, _) = await SeedAndLoginUserAsync($"stud_p5_{Guid.NewGuid():N}@example.com", UserRole.Student);
        var (friendId, friendToken, _) = await SeedAndLoginUserAsync($"friend_p5_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var anonClient = _factory.CreateClient();
        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentClient = _factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        using var friendClient = _factory.CreateClient();
        friendClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", friendToken);

        // 1. Atomic referral reward pair grants +100 coins to BOTH users
        var refSummary = await studentClient.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/referral");
        var refCode = refSummary.GetProperty("referralCode").GetString()!;
        (await friendClient.PostAsJsonAsync("/api/v1/Wallet/referral/apply", new { referralCode = refCode })).EnsureSuccessStatusCode();

        var studentBal1 = await studentClient.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        var friendBal1 = await friendClient.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(100m, studentBal1.GetProperty("balance").GetDecimal());
        Assert.Equal(100m, friendBal1.GetProperty("balance").GetDecimal());
        _ = friendId;

        // 2. Course discount > base price validation + Free Draft vs Published access parity across Course & Enrollment modules
        var invalidDiscountCourse = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Invalid Pricing Course",
            description = "Bad discount",
            coursePrice = 80m,
            discountCoursePrice = 120m
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidDiscountCourse.StatusCode);

        var freeCourseResp = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Phase 5 Free Course",
            description = "Access parity test",
            coursePrice = 0m
        });
        freeCourseResp.EnsureSuccessStatusCode();
        var freeCourseId = (await freeCourseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;

        // While Draft, BOTH endpoints agree student does NOT have free access
        var draftCourseAccess = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{freeCourseId}/access");
        var draftEnrollAccess = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/Enrollment/check-access/{freeCourseId}");
        Assert.False(draftCourseAccess.GetProperty("hasAccess").GetBoolean());
        Assert.False(draftEnrollAccess.GetProperty("hasAccess").GetBoolean());

        (await teacherClient.PostAsync($"/api/v1/courses/{freeCourseId}/publish", null)).EnsureSuccessStatusCode();
        var pubCourseAccess = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{freeCourseId}/access");
        var pubEnrollAccess = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/Enrollment/check-access/{freeCourseId}");
        Assert.True(pubCourseAccess.GetProperty("hasAccess").GetBoolean());
        Assert.True(pubEnrollAccess.GetProperty("hasAccess").GetBoolean());

        // 3. 50 concurrent purchase attempts across a 60-coin Exam and a 60-coin Course on a 100-coin wallet -> EXACTLY 1 debit!
        var paidCourseResp = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Concurrent Course",
            description = "60 coins",
            coursePrice = 60m
        });
        paidCourseResp.EnsureSuccessStatusCode();
        var paidCourseId = (await paidCourseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/courses/{paidCourseId}/publish", null)).EnsureSuccessStatusCode();

        // Patch invalid discount > price must fail cleanly
        var badPatch = await teacherClient.PatchAsJsonAsync($"/api/v1/courses/{paidCourseId}", new { discountCoursePrice = 99m });
        Assert.Equal(HttpStatusCode.BadRequest, badPatch.StatusCode);

        var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Concurrent Exam Q",
            type = 0,
            options = new[] { new { id = "o1", text = "A" }, new { id = "o2", text = "B" } },
            difficultyId = "easy"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var seriesExamResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Concurrent Series Exam",
            durationMinutes = 30,
            status = 3, // Active
            questionIds = new[] { qId },
            totalMarks = 2,
            passingMarks = 1
        });
        seriesExamResp.EnsureSuccessStatusCode();
        var seriesExamId = (await seriesExamResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        var paidSeriesResp = await teacherClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Concurrent 60-Coin Series",
            description = "Race test",
            price = 60m,
            isPublished = true,
            examIds = new[] { seriesExamId }
        });
        paidSeriesResp.EnsureSuccessStatusCode();
        var paidSeriesId = (await paidSeriesResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        var raceTasks = Enumerable.Range(0, 50)
            .Select(i => i % 2 == 0
                ? studentClient.PostAsJsonAsync("/api/v1/Enrollment/buy-series", new { seriesId = paidSeriesId })
                : studentClient.PostAsJsonAsync("/api/v1/Enrollment/buy", new { courseId = paidCourseId }))
            .ToArray();

        var responses = await Task.WhenAll(raceTasks);
        int successCount = responses.Count(r => r.IsSuccessStatusCode);
        Assert.Equal(1, successCount);
        Assert.Equal(49, responses.Count(r => r.StatusCode == HttpStatusCode.BadRequest));

        var balAfterRace = await studentClient.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        decimal balanceNow = balAfterRace.GetProperty("balance").GetDecimal();
        Assert.Equal(40m, balanceNow);

        // Verify ledger invariant Sum(Credits) - Sum(Debits) == Balance == 40m
        bool courseWonRace;
        using (var scope = _factory.Services.CreateScope())
        {
            var walletDb = scope.ServiceProvider.GetRequiredService<WalletService.Services.MongoDbService>();
            var txns = await walletDb.WalletTransactions.Find(t => t.UserId == studentId).ToListAsync();
            Assert.Equal(40m, WalletService.Domain.WalletDomainRules.ComputeLedgerBalance(0m, txns));
            Assert.Single(txns, t => t.Type == "DEBIT");

            // 4. Renewal test: mark whichever enrollment won Expired and top up 100 coins -> re-purchase MUST charge 60 coins again!
            var enrollDb = scope.ServiceProvider.GetRequiredService<EnrollmentService.Services.MongoDbService>();
            courseWonRace = await enrollDb.Enrollments.Find(e => e.UserId == studentId && e.CourseId == paidCourseId).AnyAsync();
            if (courseWonRace)
            {
                await enrollDb.Enrollments.UpdateOneAsync(
                    e => e.UserId == studentId && e.CourseId == paidCourseId,
                    Builders<EnrollmentService.Models.Enrollment>.Update.Set(e => e.Status, EnrollmentService.Models.EnrollmentStatus.Expired));
            }
            else
            {
                await enrollDb.ExamSeriesEnrollments.UpdateOneAsync(
                    e => e.UserId == studentId && e.SeriesId == paidSeriesId,
                    Builders<EnrollmentService.Models.ExamSeriesEnrollment>.Update.Set(e => e.Status, EnrollmentService.Models.EnrollmentStatus.Expired));
            }

            var walletManager = scope.ServiceProvider.GetRequiredService<WalletService.Services.WalletManager>();
            var topUp = await walletManager.CreditAsync(studentId, 100m, $"TEST_TOPUP_{Guid.NewGuid():N}", "AdminTopUp", "Renewal test top up");
            Assert.True(topUp.Success);
        }

        // Now balance is 140 coins; renewing the expired item must charge 60 coins again (PurchaseCount == 2 -> 80 coins left)
        if (courseWonRace)
            (await studentClient.PostAsJsonAsync("/api/v1/Enrollment/buy", new { courseId = paidCourseId })).EnsureSuccessStatusCode();
        else
            (await studentClient.PostAsJsonAsync("/api/v1/Enrollment/buy-series", new { seriesId = paidSeriesId })).EnsureSuccessStatusCode();

        var balAfterRenewal = await studentClient.GetFromJsonAsync<JsonElement>("/api/v1/Wallet/balance");
        Assert.Equal(80m, balAfterRenewal.GetProperty("balance").GetDecimal());

        using (var scope = _factory.Services.CreateScope())
        {
            var enrollDb = scope.ServiceProvider.GetRequiredService<EnrollmentService.Services.MongoDbService>();
            if (courseWonRace)
            {
                var refreshed = await enrollDb.Enrollments.Find(e => e.UserId == studentId && e.CourseId == paidCourseId).FirstAsync();
                Assert.Equal(2, refreshed.PurchaseCount);
                Assert.Equal(EnrollmentService.Models.EnrollmentStatus.Active, refreshed.Status);
            }
            else
            {
                var refreshed = await enrollDb.ExamSeriesEnrollments.Find(e => e.UserId == studentId && e.SeriesId == paidSeriesId).FirstAsync();
                Assert.Equal(2, refreshed.PurchaseCount);
                Assert.Equal(EnrollmentService.Models.EnrollmentStatus.Active, refreshed.Status);
            }
        }

        // 5. InternalWalletController is locked down & hidden from Swagger
        var unauthInternal = await anonClient.PostAsJsonAsync("/api/internal/wallet/credit", new
        {
            userId = studentId,
            amount = 500m,
            idempotencyKey = "hack-credit-1"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthInternal.StatusCode);

        var swaggerJson = await anonClient.GetStringAsync("/swagger/v1/swagger.json");
        Assert.DoesNotContain("/api/internal/wallet", swaggerJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Phase6_Hardening_Ownership_Decoupling_And_AnalyticsTests()
    {
        var (_, adminToken, _) = await SeedAndLoginUserAsync($"admin_p6_{Guid.NewGuid():N}@example.com", UserRole.Admin);
        var (_, teacherAToken, _) = await SeedAndLoginUserAsync($"teachA_p6_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, teacherBToken, _) = await SeedAndLoginUserAsync($"teachB_p6_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentAId, studentAToken, _) = await SeedAndLoginUserAsync($"studA_p6_{Guid.NewGuid():N}@example.com", UserRole.Student);
        var (_, studentBToken, _) = await SeedAndLoginUserAsync($"studB_p6_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        using var teacherAClient = _factory.CreateClient();
        teacherAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherAToken);

        using var teacherBClient = _factory.CreateClient();
        teacherBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherBToken);

        using var studentAClient = _factory.CreateClient();
        studentAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentAToken);

        using var studentBClient = _factory.CreateClient();
        studentBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentBToken);

        // 1. CourseService ownership & duplicate-ID reorder guard
        var courseCreate = await teacherAClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Teacher A Owned Course",
            description = "Ownership boundary verification",
            level = 0,
            coursePrice = 20m
        });
        courseCreate.EnsureSuccessStatusCode();
        var courseId = (await courseCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;

        var s1Resp = await teacherAClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new { title = "Section 1" });
        s1Resp.EnsureSuccessStatusCode();
        var s1Id = (await s1Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sectionId").GetString()!;

        var s2Resp = await teacherAClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new { title = "Section 2" });
        s2Resp.EnsureSuccessStatusCode();
        var s2Id = (await s2Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sectionId").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PatchAsJsonAsync($"/api/v1/courses/{courseId}", new { title = "Hijacked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new { title = "Intruder" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).StatusCode);

        // Duplicate IDs in reorder must be rejected with 400 BadRequest
        var dupReorder = await teacherAClient.PatchAsJsonAsync($"/api/v1/courses/{courseId}/sections/reorder", new
        {
            orderedIds = new[] { s1Id, s1Id }
        });
        Assert.Equal(HttpStatusCode.BadRequest, dupReorder.StatusCode);

        (await teacherAClient.PatchAsJsonAsync($"/api/v1/courses/{courseId}/sections/reorder", new
        {
            orderedIds = new[] { s2Id, s1Id }
        })).EnsureSuccessStatusCode();

        // 2. VideoClassesService ownership
        var vcResp = await teacherAClient.PostAsJsonAsync("/api/v1/videos/courses", new
        {
            title = "Teacher A Video Series",
            description = "Ownership check",
            isFree = true
        });
        vcResp.EnsureSuccessStatusCode();
        var vcId = (await vcResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("course").GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PutAsJsonAsync($"/api/v1/videos/courses/{vcId}", new { title = "Hijack" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PostAsync($"/api/v1/videos/courses/{vcId}/publish", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PostAsJsonAsync($"/api/v1/videos/courses/{vcId}/chapters", new { courseId = vcId, title = "Unauthorized" })).StatusCode);

        // 3. StorageService asset delete ownership
        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%OwnerAssetTest\n%%EOF");
        string uploadedPdfUrl;
        using (var form = new MultipartFormDataContent())
        {
            var c = new ByteArrayContent(pdfBytes);
            c.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(c, "file", "owner.pdf");
            var up = await teacherAClient.PostAsync("/api/v1/Files/upload-course-pdf", form);
            up.EnsureSuccessStatusCode();
            uploadedPdfUrl = (await up.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
        }

        using (var delAsOther = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/Files/delete-file")
        {
            Content = JsonContent.Create(new { fileUrl = uploadedPdfUrl })
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.SendAsync(delAsOther)).StatusCode);
        }

        using (var delAsOwner = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/Files/delete-file")
        {
            Content = JsonContent.Create(new { fileUrl = uploadedPdfUrl })
        })
        {
            (await teacherAClient.SendAsync(delAsOwner)).EnsureSuccessStatusCode();
        }

        // 4. NotificationService decoupled recipient resolution & owner-only read/delete (no Teacher IDOR)
        var notifResp = await adminClient.PostAsJsonAsync("/api/v1/notifications", new
        {
            userId = studentAId,
            title = "Decoupled Email + InApp Alert",
            message = "Testing recipient directory port",
            channels = new[] { 0, 1 },
            data = new Dictionary<string, string> { ["source"] = "phase6" }
        });
        notifResp.EnsureSuccessStatusCode();
        var notifJson = await notifResp.Content.ReadFromJsonAsync<JsonElement>();
        var notifId = notifJson.GetProperty("notification").GetProperty("id").GetString()!;

        // Teacher must NOT be able to mark-as-read or delete Student A's notification
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherAClient.PostAsync($"/api/v1/notifications/{notifId}/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherAClient.DeleteAsync($"/api/v1/notifications/{notifId}")).StatusCode);

        (await studentAClient.PostAsync($"/api/v1/notifications/{notifId}/read", null)).EnsureSuccessStatusCode();
        (await studentAClient.DeleteAsync($"/api/v1/notifications/{notifId}")).EnsureSuccessStatusCode();

        // 5. AnalyticsService report ownership + overview endpoints + valid PDF export
        var repResp = await teacherAClient.PostAsJsonAsync("/api/v1/analytics/reports", new
        {
            name = "Teacher A Platform Snapshot",
            type = "Platform",
            filters = new Dictionary<string, string> { ["scope"] = "all" }
        });
        repResp.EnsureSuccessStatusCode();
        var reportId = (await repResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.GetAsync($"/api/v1/analytics/reports/{reportId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PostAsync($"/api/v1/analytics/reports/{reportId}/generate", null)).StatusCode);

        var teacherBReports = await teacherBClient.GetFromJsonAsync<JsonElement[]>("/api/v1/analytics/reports");
        Assert.NotNull(teacherBReports);
        Assert.DoesNotContain(teacherBReports!, r => r.GetProperty("id").GetString() == reportId);

        (await teacherAClient.PostAsync($"/api/v1/analytics/reports/{reportId}/generate", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.GetAsync($"/api/v1/analytics/reports/{reportId}/download")).StatusCode);

        var downloadedPdf = await teacherAClient.GetByteArrayAsync($"/api/v1/analytics/reports/{reportId}/download");
        Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(downloadedPdf));

        // Analytics dashboard/overview + student privacy boundary
        (await adminClient.GetAsync("/api/v1/analytics/admin-dashboard")).EnsureSuccessStatusCode();
        (await adminClient.GetAsync("/api/v1/analytics/revenue")).EnsureSuccessStatusCode();
        (await studentAClient.GetAsync($"/api/v1/analytics/users/{studentAId}/overview")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await studentBClient.GetAsync($"/api/v1/analytics/users/{studentAId}/overview")).StatusCode);
    }

    [Fact]
    public async Task EndToEnd_TenPlatformRequirements_AllWorkflowsAndSecurityWork()
    {
        var (_, adminToken, _) = await SeedAndLoginUserAsync($"admin_10_{Guid.NewGuid():N}@example.com", UserRole.Admin);
        var (_, superAdminToken, _) = await SeedAndLoginUserAsync($"super_10_{Guid.NewGuid():N}@example.com", UserRole.SuperAdmin);
        var (_, teacherAToken, _) = await SeedAndLoginUserAsync($"teachA10_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, teacherBToken, _) = await SeedAndLoginUserAsync($"teachB10_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (student1Id, student1Token, _) = await SeedAndLoginUserAsync($"stud1_10_{Guid.NewGuid():N}@example.com", UserRole.Student);
        var (_, student2Token, _) = await SeedAndLoginUserAsync($"stud2_10_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var superAdminClient = _factory.CreateClient();
        superAdminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", superAdminToken);
        using var teacherAClient = _factory.CreateClient();
        teacherAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherAToken);
        using var teacherBClient = _factory.CreateClient();
        teacherBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherBToken);
        using var student1Client = _factory.CreateClient();
        student1Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", student1Token);
        using var student2Client = _factory.CreateClient();
        student2Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", student2Token);

        // Req 8: Real profile image upload persists directly on User.ProfilePicture & serves with CORP header
        var pngHeader = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00 };
        using (var avatarForm = new MultipartFormDataContent())
        {
            var imgContent = new ByteArrayContent(pngHeader);
            imgContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            avatarForm.Add(imgContent, "file", "avatar.png");
            var upAvatar = await student1Client.PostAsync("/api/v1/Files/upload-profile-image", avatarForm);
            upAvatar.EnsureSuccessStatusCode();
            var avatarUrl = (await upAvatar.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;

            var meAfter = await student1Client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me");
            Assert.Equal(avatarUrl, meAfter.GetProperty("profilePicture").GetString());

            var imgFetch = await _factory.CreateClient().GetAsync(avatarUrl);
            imgFetch.EnsureSuccessStatusCode();
            Assert.True(imgFetch.Headers.TryGetValues("Cross-Origin-Resource-Policy", out var corpVals) && corpVals.Contains("cross-origin"));
        }

        // Req 4: Thumbnail upload endpoint (staff only) + CORP header & Course thumbnail
        using (var studThumbForm = new MultipartFormDataContent())
        {
            var c = new ByteArrayContent(pngHeader);
            c.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            studThumbForm.Add(c, "file", "thumb.png");
            Assert.Equal(HttpStatusCode.Forbidden, (await student1Client.PostAsync("/api/v1/Files/upload-thumbnail", studThumbForm)).StatusCode);
        }

        string uploadedThumbUrl;
        using (var thumbForm = new MultipartFormDataContent())
        {
            var c = new ByteArrayContent(pngHeader);
            c.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            thumbForm.Add(c, "file", "course-thumb.png");
            var upThumb = await teacherAClient.PostAsync("/api/v1/Files/upload-thumbnail", thumbForm);
            upThumb.EnsureSuccessStatusCode();
            uploadedThumbUrl = (await upThumb.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!;
        }

        // Req 9: Admin & SuperAdmin can give coins to any user; Teacher/Student are 403 Forbidden; unknown user is 404
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherAClient.PostAsJsonAsync("/api/v1/Wallet/admin/credit", new { userId = student1Id, amount = 50m, reason = "Nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminClient.PostAsJsonAsync("/api/v1/Wallet/admin/credit", new { userId = "MISSING-USER-999", amount = 50m, reason = "Nope" })).StatusCode);

        var grant1 = await adminClient.PostAsJsonAsync("/api/v1/Wallet/admin/credit", new { userId = student1Id, amount = 150m, reason = "Scholarship grant" });
        grant1.EnsureSuccessStatusCode();
        var grant2 = await superAdminClient.PostAsJsonAsync("/api/v1/Wallet/admin/credit", new { userId = student1Id, amount = 50m, reason = "SuperAdmin bonus" });
        grant2.EnsureSuccessStatusCode();

        var stuWallet = await adminClient.GetFromJsonAsync<JsonElement>($"/api/v1/Wallet/admin/user/{student1Id}");
        Assert.Equal(200m, stuWallet.GetProperty("balance").GetDecimal());

        // Req 10: Teacher can broadcast notifications like Admin
        var teacherBroadcast = await teacherAClient.PostAsJsonAsync("/api/v1/notifications/bulk", new
        {
            role = "Student",
            title = "Teacher Announcement",
            message = "Answer key will be uploaded shortly after the exam."
        });
        teacherBroadcast.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await student1Client.PostAsJsonAsync("/api/v1/notifications/bulk", new { role = "Student", title = "Spam", message = "Denied" })).StatusCode);

        var stuNotifs = await student1Client.GetFromJsonAsync<JsonElement>("/api/v1/notifications/my-notifications");
        Assert.Contains("Teacher Announcement", stuNotifs.GetRawText());

        // Req 2: Create Questions (no marks/neg/correct/explanation) + Exam with 2 weighted Sections
        var qaResp = await teacherAClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Section A Right Q",
            type = 0,
            options = new[] { new { id = "a1", text = "Correct" }, new { id = "a2", text = "Wrong" } },
            difficultyId = "easy"
        });
        qaResp.EnsureSuccessStatusCode();
        var qaId = (await qaResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var qbResp = await teacherAClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Section B Negative Q",
            type = 0,
            options = new[] { new { id = "b1", text = "TrueOpt" }, new { id = "b2", text = "FalseOpt" } },
            difficultyId = "medium"
        });
        qbResp.EnsureSuccessStatusCode();
        var qbId = (await qbResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var courseResp = await teacherAClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Gated Course Bundle",
            description = "Unlocks included exams",
            thumbnailUrl = uploadedThumbUrl,
            level = 0,
            coursePrice = 120m
        });
        courseResp.EnsureSuccessStatusCode();
        var courseId = (await courseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        Assert.Equal(uploadedThumbUrl, (await teacherAClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}")).GetProperty("thumbnailUrl").GetString());
        (await teacherAClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();

        // Exam inside Paid Course (+4 / -1 in Sec 1; +2 / -0.5 in Sec 2 -> TotalMarks = 6)
        var examResp = await teacherAClient.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId,
            title = "Section Weighted Exam",
            thumbnailUrl = uploadedThumbUrl,
            durationMinutes = 30,
            type = 0,
            status = 3, // Active
            questionIds = Array.Empty<string>(),
            sections = new[]
            {
                new { id = "sec-1", title = "Section Alpha", orderIndex = 0, marksPerQuestion = 4.0, negativeMarksPerQuestion = 1.0, questionIds = new[] { qaId } },
                new { id = "sec-2", title = "Section Beta", orderIndex = 1, marksPerQuestion = 2.0, negativeMarksPerQuestion = 0.5, questionIds = new[] { qbId } }
            },
            passingMarks = 2.5
        });
        examResp.EnsureSuccessStatusCode();
        var examDto = (await examResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam");
        var examId = examDto.GetProperty("examId").GetString()!;
        Assert.Equal(6.0, examDto.GetProperty("totalMarks").GetDouble());
        Assert.Equal(uploadedThumbUrl, examDto.GetProperty("thumbnailUrl").GetString());
        Assert.False(examDto.TryGetProperty("price", out _));

        // Req 5: Full ExamSeries management (Create, Update, Publish/Unpublish, Add/Remove Exam, Delete; owner-scoped)
        var serCreate = await teacherAClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Manageable Series",
            description = "Initial desc",
            thumbnailUrl = uploadedThumbUrl,
            price = 90m,
            discountPrice = 0m,
            isPublished = false,
            examIds = new[] { examId }
        });
        serCreate.EnsureSuccessStatusCode();
        var seriesId = (await serCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PutAsJsonAsync($"/api/v1/exam-series/{seriesId}", new { title = "Hack", price = 1m })).StatusCode);
        (await teacherAClient.PutAsJsonAsync($"/api/v1/exam-series/{seriesId}", new { title = "Updated Series Title", description = "Updated", thumbnailUrl = uploadedThumbUrl, price = 95m, discountPrice = 0m, isPublished = true, examIds = new[] { examId } })).EnsureSuccessStatusCode();
        (await teacherAClient.PostAsync($"/api/v1/exam-series/{seriesId}/unpublish", null)).EnsureSuccessStatusCode();
        (await teacherAClient.PostAsync($"/api/v1/exam-series/{seriesId}/publish", null)).EnsureSuccessStatusCode();
        (await teacherAClient.DeleteAsync($"/api/v1/exam-series/{seriesId}/exams/{examId}")).EnsureSuccessStatusCode();
        var updatedSeries = await teacherAClient.GetFromJsonAsync<JsonElement>($"/api/v1/exam-series/{seriesId}");
        Assert.Equal(0, updatedSeries.GetProperty("examIds").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.DeleteAsync($"/api/v1/exam-series/{seriesId}")).StatusCode);
        (await teacherAClient.DeleteAsync($"/api/v1/exam-series/{seriesId}")).EnsureSuccessStatusCode();

        // Req 6: Course-to-Exam linking removed -> ExamSeries gates examId until Student1 buys the series
        var gatedSerCreate = await teacherAClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Gated Paid Series",
            description = "Unlocks Section Weighted Exam",
            thumbnailUrl = uploadedThumbUrl,
            price = 50m,
            discountPrice = 0m,
            isPublished = true,
            examIds = new[] { examId }
        });
        gatedSerCreate.EnsureSuccessStatusCode();
        var gatedSeriesId = (await gatedSerCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        Assert.Equal(HttpStatusCode.BadRequest, (await student1Client.PostAsJsonAsync("/api/v1/Enrollment/buy-exam", new { examId })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await student1Client.PostAsJsonAsync("/api/v1/attempts", new { examId })).StatusCode);

        (await student1Client.PostAsJsonAsync("/api/v1/Enrollment/buy-series", new { seriesId = gatedSeriesId })).EnsureSuccessStatusCode();
        (await student1Client.PostAsJsonAsync("/api/v1/Enrollment/buy", new { courseId })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await student2Client.PostAsJsonAsync("/api/v1/attempts", new { examId })).StatusCode);

        // Req 1 & 2: Student1 takes exam (answers Sec A right [+4] and Sec B wrong [-0.5] = 3.5 / 6), submits, cannot retake
        var startResp = await student1Client.PostAsJsonAsync("/api/v1/attempts", new { examId });
        startResp.EnsureSuccessStatusCode();
        var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        (await student1Client.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{qaId}/answer", new { selectedOption = "a1" })).EnsureSuccessStatusCode();
        (await student1Client.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{qbId}/answer", new { selectedOption = "b2" })).EnsureSuccessStatusCode();
        (await student1Client.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.BadRequest, (await student1Client.PostAsJsonAsync("/api/v1/attempts", new { examId })).StatusCode);

        // Post-exam Answer Key uploaded -> computes 4.0 + (-0.5) = 3.5 section-by-section
        (await teacherAClient.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new[]
            {
                new { questionId = qaId, correctAnswer = "a1", correctOptions = new[] { "a1" } },
                new { questionId = qbId, correctAnswer = "b1", correctOptions = new[] { "b1" } }
            },
            autoEvaluate = true,
            publishResults = true
        })).EnsureSuccessStatusCode();

        var resultDoc = await student1Client.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        var resultId = resultDoc.GetProperty("id").GetString()!;
        Assert.Equal(3.5, resultDoc.GetProperty("totalScore").GetDouble());
        Assert.Equal(6.0, resultDoc.GetProperty("maxScore").GetDouble());
        Assert.True(resultDoc.GetProperty("isPassed").GetBoolean());
        var secBreakdown = resultDoc.GetProperty("sectionBreakdown").EnumerateArray().ToList();
        Assert.Equal(2, secBreakdown.Count);
        Assert.Equal(4.0, secBreakdown[0].GetProperty("totalScore").GetDouble());
        Assert.Equal(-0.5, secBreakdown[1].GetProperty("totalScore").GetDouble());

        // Req 3: Scoped Teacher certificate issuing (unrelated TeacherB -> 403; owner TeacherA -> 200 OK)
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherBClient.PostAsJsonAsync("/api/v1/certificates/generate", new { resultId })).StatusCode);
        var teacherCertResp = await teacherAClient.PostAsJsonAsync("/api/v1/certificates/generate", new { resultId });
        teacherCertResp.EnsureSuccessStatusCode();
        var certJson = await teacherCertResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrEmpty(certJson.GetProperty("verificationCode").GetString()));
    }

    [Fact]
    public async Task Admin_ManageStudentsAndTeachersOnly_WhileSuperAdminManagesAnything_Work()
    {
        var (adminId, adminToken, _) = await SeedAndLoginUserAsync($"adm_scope_{Guid.NewGuid():N}@example.com", UserRole.Admin);
        var (superId, superToken, _) = await SeedAndLoginUserAsync($"sup_scope_{Guid.NewGuid():N}@example.com", UserRole.SuperAdmin);
        var (studentId, _, _) = await SeedAndLoginUserAsync($"stu_scope_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        using var superClient = _factory.CreateClient();
        superClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", superToken);

        // 1. Admin CANNOT create a new Admin or SuperAdmin user
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsJsonAsync("/api/v1/users", new
        {
            email = $"bad_admin_{Guid.NewGuid():N}@example.com",
            password = "StrongPassword123!",
            fullName = "Blocked Admin",
            role = (int)UserRole.Admin,
            isActive = true,
            isEmailVerified = true
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsJsonAsync("/api/v1/users", new
        {
            email = $"bad_sup_{Guid.NewGuid():N}@example.com",
            password = "StrongPassword123!",
            fullName = "Blocked SuperAdmin",
            role = (int)UserRole.SuperAdmin,
            isActive = true,
            isEmailVerified = true
        })).StatusCode);

        // 2. Admin CAN create a Student & Teacher, but CANNOT promote them to Admin or target SuperAdmin/Admin accounts
        var createTeacher = await adminClient.PostAsJsonAsync("/api/v1/users", new
        {
            email = $"ok_teach_{Guid.NewGuid():N}@example.com",
            password = "StrongPassword123!",
            fullName = "Managed Teacher",
            role = (int)UserRole.Teacher,
            isActive = true,
            isEmailVerified = true
        });
        createTeacher.EnsureSuccessStatusCode();
        var managedTeacherId = (await createTeacher.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.PutAsJsonAsync($"/api/v1/users/{studentId}", new
        {
            fullName = "Try Escalate",
            role = (int)UserRole.Admin,
            isActive = true,
            isEmailVerified = true
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.PatchAsync($"/api/v1/users/{studentId}", JsonContent.Create(new { role = (int)UserRole.Admin }))).StatusCode);

        // Admin cannot view/edit/deactivate/lock/delete another Admin or SuperAdmin
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.GetAsync($"/api/v1/users/{adminId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.GetAsync($"/api/v1/users/{superId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsync($"/api/v1/users/{superId}/lock", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.DeleteAsync($"/api/v1/users/{adminId}")).StatusCode);

        // GET /api/v1/users as Admin returns only Student and Teacher roles
        var adminList = await adminClient.GetFromJsonAsync<JsonElement>($"/api/v1/users?searchQuery={managedTeacherId}");
        var listItems = adminList.GetProperty("data").EnumerateArray().ToList();
        Assert.Single(listItems);
        Assert.DoesNotContain(listItems, u => u.GetProperty("role").GetInt32() is (int)UserRole.Admin or (int)UserRole.SuperAdmin);

        // 3. SuperAdmin CAN create a new Admin user, manage Admin/Teacher/Student, and create custom roles
        var superCreateAdmin = await superClient.PostAsJsonAsync("/api/v1/users", new
        {
            email = $"ok_admin_{Guid.NewGuid():N}@example.com",
            password = "StrongPassword123!",
            fullName = "Super Created Admin",
            role = (int)UserRole.Admin,
            isActive = true,
            isEmailVerified = true
        });
        superCreateAdmin.EnsureSuccessStatusCode();
        var newAdminId = (await superCreateAdmin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetString()!;

        // Admin cannot edit or delete SuperAdmin-created Admin
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.GetAsync($"/api/v1/users/{newAdminId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await adminClient.PostAsync($"/api/v1/users/{newAdminId}/deactivate", null)).StatusCode);

        // SuperAdmin CAN manage that Admin and create/delete custom RBAC roles
        (await superClient.PostAsync($"/api/v1/users/{newAdminId}/deactivate", null)).EnsureSuccessStatusCode();
        var customRoleResp = await superClient.PostAsJsonAsync("/api/v1/roles", new { name = $"Reviewer_{Guid.NewGuid():N}"[..16], description = "Custom role" });
        customRoleResp.EnsureSuccessStatusCode();
        var customRoleId = (await customRoleResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("roleId").GetString()!;
        var reauthTok = await GetReauthTokenAsync(superClient, superId);
        var delRoleReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/roles/{customRoleId}");
        delRoleReq.Headers.Add("X-Reauth-Token", reauthTok);
        (await superClient.SendAsync(delRoleReq)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task RankTop15_CourseSeriesSearchAndDrilldown_And_ContactRequests_Work()
    {
        var (_, adminToken, _) = await SeedAndLoginUserAsync($"adm_rc_{Guid.NewGuid():N}@example.com", UserRole.Admin);
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"tch_rc_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, stu1Token, _) = await SeedAndLoginUserAsync($"st1_rc_{Guid.NewGuid():N}@example.com", UserRole.Student);
        var (_, stu2Token, _) = await SeedAndLoginUserAsync($"st2_rc_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);
        using var stu1Client = _factory.CreateClient();
        stu1Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", stu1Token);
        using var stu2Client = _factory.CreateClient();
        stu2Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", stu2Token);
        using var anonClient = _factory.CreateClient();

        // 1. Create Published Course + Unlinked Standalone Exam + Series-Linked Exam + Search by Name & ID
        var uniqueCourseTitle = $"Quantum Computing {Guid.NewGuid():N}"[..28];
        var crsResp = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = uniqueCourseTitle,
            description = "Deep dive course",
            level = 0,
            coursePrice = 0m
        });
        crsResp.EnsureSuccessStatusCode();
        var courseId = (await crsResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();

        // Search Course by CourseId AND by Name
        var crsById = await anonClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses?search={courseId}");
        Assert.Single(crsById.EnumerateArray());
        var crsByName = await anonClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses?search={Uri.EscapeDataString(uniqueCourseTitle)}");
        Assert.Single(crsByName.EnumerateArray());

        var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Qubit basic gate?",
            type = 0,
            options = new[] { new { id = "x1", text = "Hadamard" }, new { id = "x2", text = "Bubble" } },
            difficultyId = "easy"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var unlinkedResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Hidden Unlinked Exam",
            durationMinutes = 20,
            type = 0,
            status = 3,
            questionIds = new[] { qId },
            defaultMarksPerQuestion = 5.0,
            passingMarks = 2.0
        });
        unlinkedResp.EnsureSuccessStatusCode();
        var unlinkedExamId = (await unlinkedResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        var linkedExamResp = await teacherClient.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Series Leaderboard Exam",
            durationMinutes = 20,
            type = 0,
            status = 3,
            questionIds = new[] { qId },
            defaultMarksPerQuestion = 10.0,
            passingMarks = 5.0,
            settings = new { showResultsImmediately = false, enableAutoSubmit = true }
        });
        linkedExamResp.EnsureSuccessStatusCode();
        var linkedExamId = (await linkedExamResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        var uniqueSeriesTitle = $"Elite Mock Series {Guid.NewGuid():N}"[..28];
        var serResp = await teacherClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = uniqueSeriesTitle,
            description = "Free series bundle",
            price = 0m,
            discountPrice = 0m,
            isPublished = true,
            examIds = new[] { linkedExamId }
        });
        serResp.EnsureSuccessStatusCode();
        var seriesId = (await serResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        // Search ExamSeries by SeriesId & Name + click/open exams inside series
        var serById = await anonClient.GetFromJsonAsync<JsonElement>($"/api/v1/exam-series?search={seriesId}");
        Assert.Single(serById.EnumerateArray());
        var serByName = await anonClient.GetFromJsonAsync<JsonElement>($"/api/v1/exam-series?search={Uri.EscapeDataString(uniqueSeriesTitle)}");
        Assert.Single(serByName.EnumerateArray());

        var seriesExamsDoc = await stu1Client.GetFromJsonAsync<JsonElement>($"/api/v1/exam-series/{seriesId}/exams");
        Assert.Equal(linkedExamId, seriesExamsDoc.GetProperty("exams")[0].GetProperty("examId").GetString());

        // Student direct /api/v1/exams excludes unlinked standalone exam and includes linked exam
        var stuVisibleExams = await stu1Client.GetFromJsonAsync<JsonElement>("/api/v1/exams");
        var visibleExamIds = stuVisibleExams.EnumerateArray().Select(e => e.GetProperty("examId").GetString()).ToList();
        Assert.DoesNotContain(unlinkedExamId, visibleExamIds);
        Assert.Contains(linkedExamId, visibleExamIds);

        // Course-to-Exam linking has been deprecated and returns 410 Gone
        var linkResp = await teacherClient.PostAsJsonAsync($"/api/v1/exams/{unlinkedExamId}/course", new { courseId });
        Assert.Equal(HttpStatusCode.Gone, linkResp.StatusCode);

        // 2. Both students take linkedExamId -> before result publish, ranks/leaderboard do not leak scores
        var a1 = (await (await stu1Client.PostAsJsonAsync("/api/v1/attempts", new { examId = linkedExamId })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;
        (await stu1Client.PostAsJsonAsync($"/api/v1/attempts/{a1}/questions/{qId}/answer", new { selectedOption = "x1" })).EnsureSuccessStatusCode();
        (await stu1Client.PostAsync($"/api/v1/attempts/{a1}/submit", null)).EnsureSuccessStatusCode();

        var a2 = (await (await stu2Client.PostAsJsonAsync("/api/v1/attempts", new { examId = linkedExamId })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;
        (await stu2Client.PostAsJsonAsync($"/api/v1/attempts/{a2}/questions/{qId}/answer", new { selectedOption = "x2" })).EnsureSuccessStatusCode();
        (await stu2Client.PostAsync($"/api/v1/attempts/{a2}/submit", null)).EnsureSuccessStatusCode();

        var myRanksBefore = await stu1Client.GetFromJsonAsync<JsonElement>("/api/v1/queries/my-ranks");
        Assert.Equal(0, myRanksBefore.GetProperty("myRanks").GetArrayLength());
        Assert.True(myRanksBefore.GetProperty("awaitingReleaseCount").GetInt32() >= 1);

        // Publish answer key + results -> Student 1 is Rank #1, Student 2 is Rank #2 in Top 15 leaderboard!
        (await teacherClient.PutAsJsonAsync($"/api/v1/exams/{linkedExamId}/answer-key", new
        {
            entries = new[] { new { questionId = qId, correctAnswer = "x1", correctOptions = new[] { "x1" } } },
            autoEvaluate = true,
            publishResults = true
        })).EnsureSuccessStatusCode();

        var myRanksAfter1 = await stu1Client.GetFromJsonAsync<JsonElement>("/api/v1/queries/my-ranks");
        var stu1RankEntry = myRanksAfter1.GetProperty("myRanks").EnumerateArray().First(r => r.GetProperty("examId").GetString() == linkedExamId);
        Assert.Equal(1, stu1RankEntry.GetProperty("rank").GetInt32());
        Assert.Equal(2, stu1RankEntry.GetProperty("totalStudents").GetInt32());

        var leaderboardDoc = await stu2Client.GetFromJsonAsync<JsonElement>($"/api/v1/queries/exams/{linkedExamId}/leaderboard?top=15");
        var lbRows = leaderboardDoc.GetProperty("leaderboard").EnumerateArray().ToList();
        Assert.Equal(2, lbRows.Count);
        Assert.Equal(1, lbRows[0].GetProperty("rank").GetInt32());
        Assert.Equal(2, lbRows[1].GetProperty("rank").GetInt32());
        Assert.Equal(2, leaderboardDoc.GetProperty("myRank").GetProperty("rank").GetInt32());

        // 3. Contact Us / Request Course or Exam Series (anonymous + authenticated + Admin workflow)
        var publicContactResp = await anonClient.PostAsJsonAsync("/api/v1/contact", new
        {
            fullName = "Visitor Learner",
            email = "visitor@example.com",
            requestType = 1, // RequestCourse
            requestedItemTitle = "Kubernetes Mastery",
            subject = "Course request for DevOps",
            message = "Please add a Kubernetes course with lab quizzes."
        });
        Assert.Equal(HttpStatusCode.Created, publicContactResp.StatusCode);

        var studentContactResp = await stu1Client.PostAsJsonAsync("/api/v1/contact", new
        {
            fullName = "Student One",
            email = "st1@example.com",
            requestType = 2, // RequestExamSeries
            requestedItemTitle = "GATE 2027 Mock Series",
            subject = "Need full test series",
            message = "Please publish a 15-test mock series with section marking."
        });
        Assert.Equal(HttpStatusCode.Created, studentContactResp.StatusCode);
        var ticketId = (await studentContactResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetProperty("id").GetString()!;

        var myTickets = await stu1Client.GetFromJsonAsync<JsonElement>("/api/v1/contact/my");
        Assert.Single(myTickets.EnumerateArray());

        var adminTickets = await adminClient.GetFromJsonAsync<JsonElement>("/api/v1/contact?type=2");
        Assert.True(adminTickets.GetProperty("totalRecords").GetInt32() >= 1);

        (await adminClient.PatchAsJsonAsync($"/api/v1/contact/{ticketId}/status", new
        {
            status = 2, // Resolved
            adminNote = "Scheduled for release next week!"
        })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task SectionShuffle_ScheduleWindow_DisplayIds_And_AdvancedAnalytics_WorkEndToEnd()
    {
        var (teacher1Id, teacher1Token, _) = await SeedAndLoginUserAsync($"t1_adv_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, teacher2Token, _) = await SeedAndLoginUserAsync($"t2_adv_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, studentToken, _) = await SeedAndLoginUserAsync($"stu_adv_{Guid.NewGuid():N}@example.com", UserRole.Student);
        var (_, adminToken, _) = await SeedAndLoginUserAsync($"adm_adv_{Guid.NewGuid():N}@example.com", UserRole.Admin);

        using var t1Client = _factory.CreateClient();
        t1Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacher1Token);

        using var t2Client = _factory.CreateClient();
        t2Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacher2Token);

        using var stuClient = _factory.CreateClient();
        stuClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        using var admClient = _factory.CreateClient();
        admClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        // 1. Seed 4 questions across 2 sections for per-section shuffle & 9/11-digit display ID tests
        var qIds = new List<string>();
        for (int i = 1; i <= 4; i++)
        {
            var qr = await t1Client.PostAsJsonAsync("/api/v1/questions", new
            {
                questionText = $"Sectional Question #{i}",
                type = 0,
                options = new[]
                {
                    new { id = $"o{i}_1", text = "Correct" },
                    new { id = $"o{i}_2", text = "Distractor" }
                },
                difficultyId = "medium"
            });
            qr.EnsureSuccessStatusCode();
            qIds.Add((await qr.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!);
        }

        // Exam A: Past schedule window (started -3h, ended -1h) + RandomizeQuestions=true + 2 sections
        var now = DateTime.UtcNow;
        var createPastWindowResp = await t1Client.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Past Window Sectioned Shuffle Exam",
            durationMinutes = 30,
            scheduledStartTime = now.AddHours(-3),
            scheduledEndTime = now.AddHours(-1),
            type = 0,
            status = 3, // Active
            questionIds = Array.Empty<string>(),
            sections = new[]
            {
                new { title = "Physics", orderIndex = 0, marksPerQuestion = 2.0, negativeMarksPerQuestion = 0.5, questionIds = new[] { qIds[0], qIds[1] } },
                new { title = "Math", orderIndex = 1, marksPerQuestion = 3.0, negativeMarksPerQuestion = 1.0, questionIds = new[] { qIds[2], qIds[3] } }
            },
            defaultMarksPerQuestion = 2.0,
            totalMarks = 10.0,
            passingMarks = 4.0,
            settings = new { randomizeQuestions = true, showResultsImmediately = false, enableAutoSubmit = true }
        });
        createPastWindowResp.EnsureSuccessStatusCode();
        var examId = (await createPastWindowResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        // Exam B: Future ScheduledStartTime even with Status=Active -> MUST block opening before start!
        var createFutureResp = await t1Client.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Future Locked Active Exam",
            durationMinutes = 30,
            scheduledStartTime = now.AddHours(2),
            scheduledEndTime = now.AddHours(4),
            type = 0,
            status = 3, // Active, but future start time!
            questionIds = new[] { qIds[0] },
            totalMarks = 2.0,
            passingMarks = 1.0
        });
        createFutureResp.EnsureSuccessStatusCode();
        var futureExamId = (await createFutureResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        // Link both exams to a free published series so student can attempt them
        var seriesResp = await t1Client.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Schedule & DisplayID Series",
            description = "Verification series",
            price = 0m,
            discountPrice = 0m,
            isPublished = true,
            examIds = new[] { examId, futureExamId }
        });
        seriesResp.EnsureSuccessStatusCode();

        // Check future exam is STRICTLY blocked before ScheduledStartTime
        var futureAttemptResp = await stuClient.PostAsJsonAsync("/api/v1/attempts", new { examId = futureExamId });
        Assert.Equal(HttpStatusCode.BadRequest, futureAttemptResp.StatusCode);

        // Check after-end exam CAN open cleanly after ScheduledEndTime and receives full duration!
        var pastAttemptResp = await stuClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        pastAttemptResp.EnsureSuccessStatusCode();
        var pastAttemptDoc = (await pastAttemptResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt");
        var attemptId = pastAttemptDoc.GetProperty("id").GetString()!;
        var expiresAt = pastAttemptDoc.GetProperty("expiresAt").GetDateTime();
        Assert.True(expiresAt > DateTime.UtcNow.AddMinutes(20));

        // Verify per-section shuffle invariant + 9-digit Question Display ID + 11-digit Option Display ID
        var expectedPrefix6 = new string(examId.Where(char.IsDigit).ToArray()).PadLeft(6, '0')[^6..];
        var attemptQuestions = await stuClient.GetFromJsonAsync<JsonElement>($"/api/v1/attempts/{attemptId}/questions");
        var aqList = attemptQuestions.EnumerateArray().ToList();
        Assert.Equal(4, aqList.Count);
        Assert.Equal("Physics", aqList[0].GetProperty("sectionTitle").GetString());
        Assert.Equal("Physics", aqList[1].GetProperty("sectionTitle").GetString());
        Assert.Equal("Math", aqList[2].GetProperty("sectionTitle").GetString());
        Assert.Equal("Math", aqList[3].GetProperty("sectionTitle").GetString());

        foreach (var aq in aqList)
        {
            var dq = aq.GetProperty("displayQuestionId").GetString()!;
            Assert.Equal(9, dq.Length);
            Assert.StartsWith(expectedPrefix6, dq);
            var opts = aq.GetProperty("options").EnumerateArray().ToList();
            Assert.Equal(2, opts.Count);
            Assert.Equal($"{dq}01", opts[0].GetProperty("displayId").GetString());
            Assert.Equal($"{dq}02", opts[1].GetProperty("displayId").GetString());
        }

        // Answer Q1 (index 0 in canonical order -> displayId prefix+"001") right and submit
        var firstQ = aqList.First(q => q.GetProperty("id").GetString() == qIds[0]);
        var firstOptId = firstQ.GetProperty("options")[0].GetProperty("id").GetString()!;
        (await stuClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{qIds[0]}/answer", new { selectedOption = firstOptId })).EnsureSuccessStatusCode();
        (await stuClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();

        // Teacher verifies Answer Key workspace has 9-digit & 11-digit IDs, then saves answer key USING 9-digit & 11-digit display IDs!
        var akWorkspace = await t1Client.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}/answer-key");
        var wsSections = akWorkspace.GetProperty("sections").EnumerateArray().ToList();
        Assert.Equal($"{expectedPrefix6}001", wsSections[0].GetProperty("questions")[0].GetProperty("displayQuestionId").GetString());
        Assert.Equal($"{expectedPrefix6}00101", wsSections[0].GetProperty("questions")[0].GetProperty("options")[0].GetProperty("displayId").GetString());

        var saveKeyResp = await t1Client.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new[]
            {
                new { questionId = $"{expectedPrefix6}001", correctAnswer = $"{expectedPrefix6}00101", correctOptions = new[] { $"{expectedPrefix6}00101" } },
                new { questionId = $"{expectedPrefix6}002", correctAnswer = $"{expectedPrefix6}00201", correctOptions = new[] { $"{expectedPrefix6}00201" } },
                new { questionId = $"{expectedPrefix6}003", correctAnswer = $"{expectedPrefix6}00301", correctOptions = new[] { $"{expectedPrefix6}00301" } },
                new { questionId = $"{expectedPrefix6}004", correctAnswer = $"{expectedPrefix6}00401", correctOptions = new[] { $"{expectedPrefix6}00401" } }
            },
            autoEvaluate = true,
            publishResults = true
        });
        saveKeyResp.EnsureSuccessStatusCode();

        // Result breakdown must contain 9-digit displayQuestionId
        var resDoc = await stuClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        var firstGrade = resDoc.GetProperty("breakdown").EnumerateArray().First(g => g.GetProperty("questionId").GetString() == qIds[0]);
        Assert.Equal($"{expectedPrefix6}001", firstGrade.GetProperty("displayQuestionId").GetString());

        // Advanced Analytics RBAC + Teacher/Admin/Exam endpoints
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync("/api/v1/analytics/teacher/advanced")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync("/api/v1/analytics/admin/advanced")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await t1Client.GetAsync("/api/v1/analytics/admin/advanced")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await t2Client.GetAsync($"/api/v1/analytics/exams/{examId}/advanced")).StatusCode);

        var t1Adv = await t1Client.GetFromJsonAsync<JsonElement>("/api/v1/analytics/teacher/advanced");
        Assert.Equal(teacher1Id, t1Adv.GetProperty("teacherId").GetString());
        Assert.True(t1Adv.GetProperty("totalExams").GetInt64() >= 2);
        Assert.Equal(14, t1Adv.GetProperty("trend14Days").GetArrayLength());

        var exAdv = await t1Client.GetFromJsonAsync<JsonElement>($"/api/v1/analytics/exams/{examId}/advanced");
        Assert.Equal(2, exAdv.GetProperty("sectionBreakdown").GetArrayLength());
        Assert.Equal(4, exAdv.GetProperty("questionBreakdown").GetArrayLength());
        Assert.All(
            exAdv.GetProperty("questionBreakdown").EnumerateArray(),
            qb => Assert.StartsWith(expectedPrefix6, qb.GetProperty("displayQuestionId").GetString()!));

        var admAdv = await admClient.GetFromJsonAsync<JsonElement>("/api/v1/analytics/admin/advanced");
        Assert.True(admAdv.GetProperty("totalUsers").GetInt64() >= 4);
        Assert.True(admAdv.GetProperty("totalExams").GetInt64() >= 2);
        Assert.Equal(14, admAdv.GetProperty("trend14Days").GetArrayLength());
    }

    [Fact]
    public async Task QuestionBankPracticeKeys_RemainIsolatedFromExams_And_CompactQNoEvalAndStaffDrilldownWork()
    {
        var (_, teacher1Token, _) = await SeedAndLoginUserAsync($"teach_iso1_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, teacher2Token, _) = await SeedAndLoginUserAsync($"teach_iso2_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (_, studentToken, _) = await SeedAndLoginUserAsync($"stud_iso_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var t1Client = _factory.CreateClient();
        t1Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacher1Token);

        using var t2Client = _factory.CreateClient();
        t2Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacher2Token);

        using var stuClient = _factory.CreateClient();
        stuClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 1. Upload Question Bank CSV WITH CorrectOption & Explanation (for Course Practice Tests)
        var tag = Guid.NewGuid().ToString("N")[..8];
        var subName = $"ChemIso_{tag}";
        var topName = $"Bonding_{tag}";
        var qbCsv = string.Join("\n",
            "QuestionText,Type,OptionA,OptionB,OptionC,OptionD,CorrectOption,Explanation,Difficulty,Category,Subject,Topic",
            $"\"Iso Q1 {tag}\",\"MCQ\",\"Ionic\",\"Covalent\",\"Metallic\",\"Hydrogen\",\"A\",\"NaCl forms ionic bonds.\",\"Easy\",\"Science\",\"{subName}\",\"{topName}\"",
            $"\"Iso Q2 {tag}\",\"MCQ\",\"Two\",\"Three\",\"Four\",\"Six\",\"C\",\"Carbon is tetravalent.\",\"Easy\",\"Science\",\"{subName}\",\"{topName}\""
        );

        string q1Id, q2Id;
        using (var qbForm = new MultipartFormDataContent())
        {
            qbForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(qbCsv)), "file", "qb_keyed.csv");
            var upResp = await t1Client.PostAsync("/api/v1/questions/import/csv?skipInvalidRows=false&defaultStatus=4", qbForm);
            upResp.EnsureSuccessStatusCode();
            var upDoc = await upResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2, upDoc.GetProperty("importedCount").GetInt32());
            var qs = upDoc.GetProperty("questions").EnumerateArray().ToList();
            q1Id = qs[0].GetProperty("id").GetString()!;
            q2Id = qs[1].GetProperty("id").GetString()!;

            // Verify Question Bank itself stores CorrectOptions & Explanation
            Assert.Single(qs[0].GetProperty("correctOptions").EnumerateArray());
            Assert.Equal("NaCl forms ionic bonds.", qs[0].GetProperty("explanation").GetString());
        }

        // 2. Auto-create a Formal Exam selecting from that Question Bank subject/topic
        // Question Bank keys MUST NOT be copied into the Exam (Exam starts with empty AnswerKey)
        var autoExamResp = await t1Client.PostAsJsonAsync("/api/v1/exams/auto-create", new
        {
            title = $"Isolated Key Exam {tag}",
            durationMinutes = 30,
            type = 0,
            status = 3, // Active
            onlyPublished = true,
            allowPartial = false,
            rules = new[]
            {
                new { sectionTitle = "Chemistry", subject = subName, topic = topName, count = 2, marksPerQuestion = 4.0, negativeMarksPerQuestion = 1.0 }
            },
            settings = new { showResultsImmediately = true }
        });
        autoExamResp.EnsureSuccessStatusCode();
        var autoExamDoc = (await autoExamResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam");
        var examId = autoExamDoc.GetProperty("examId").GetString()!;
        Assert.False(autoExamDoc.GetProperty("hasAnswerKey").GetBoolean());

        // Exam question detail endpoints MUST NOT expose Question Bank correctOptions / correctAnswer / explanation
        var examQsDoc = await t1Client.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}/questions");
        foreach (var qEl in examQsDoc.GetProperty("questions").EnumerateArray())
        {
            Assert.False(qEl.TryGetProperty("correctAnswer", out _));
            Assert.False(qEl.TryGetProperty("correctOptions", out _));
            Assert.False(qEl.TryGetProperty("explanation", out _));
        }

        // Answer Key workspace starts empty and provides questionNo + options[*].optionNo
        var akWs = await t1Client.GetFromJsonAsync<JsonElement>($"/api/v1/exams/{examId}/answer-key");
        Assert.False(akWs.GetProperty("hasAnswerKey").GetBoolean());
        var wsQs = akWs.GetProperty("sections")[0].GetProperty("questions").EnumerateArray().ToList();
        Assert.Equal(2, wsQs.Count);
        Assert.Equal(1, wsQs[0].GetProperty("questionNo").GetInt32());
        Assert.Equal(2, wsQs[1].GetProperty("questionNo").GetInt32());
        Assert.Equal(1, wsQs[0].GetProperty("options")[0].GetProperty("optionNo").GetInt32());

        // Map canonical Q1 -> option index 2 ("Covalent"), Q2 -> option index 1 ("Two") intentionally DIFFERENT from Question Bank keys!
        // This proves formal evaluation uses the external Exam Answer Key, NEVER Question Bank keys.
        var qNo1Id = wsQs[0].GetProperty("questionId").GetString()!;
        var qNo2Id = wsQs[1].GetProperty("questionId").GetString()!;
        var qNo1Opt2Id = wsQs[0].GetProperty("options")[1].GetProperty("id").GetString()!;
        var qNo2Opt1Id = wsQs[1].GetProperty("options")[0].GetProperty("id").GetString()!;

        // 3. Student starts attempt, answers both questions matching our external key, and submits
        var startResp = await stuClient.PostAsJsonAsync("/api/v1/attempts", new { examId });
        startResp.EnsureSuccessStatusCode();
        var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        (await stuClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{qNo1Id}/answer", new { selectedOption = qNo1Opt2Id })).EnsureSuccessStatusCode();
        (await stuClient.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{qNo2Id}/answer", new { selectedOption = qNo2Opt1Id })).EnsureSuccessStatusCode();
        (await stuClient.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();

        // Result MUST be awaiting external answer key (NOT graded from Question Bank!) and stays hidden from students until published
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync($"/api/v1/queries/attempts/{attemptId}/result")).StatusCode);
        var preEvalResult = await t1Client.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        Assert.True(preEvalResult.GetProperty("isAwaitingAnswerKey").GetBoolean());

        // 4. Verify Answer Key CSV template starts with compact QuestionNo column, then upload TINY headerless 2-col CSV (1,2 and 2,1)
        var akTpl = await (await t1Client.GetAsync($"/api/v1/exams/{examId}/answer-key/template")).Content.ReadAsStringAsync();
        Assert.Contains("QuestionNo,QuestionId,Section", akTpl.TrimStart('\uFEFF'));

        const string tinyCsv = "1,2\n2,1\n";
        using (var tinyForm = new MultipartFormDataContent())
        {
            tinyForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(tinyCsv)), "file", "compact_key.csv");
            var compactResp = await t1Client.PostAsync($"/api/v1/exams/{examId}/answer-key/import-csv?autoEvaluate=true&publishResults=true", tinyForm);
            compactResp.EnsureSuccessStatusCode();
            var compactDoc = await compactResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2, compactDoc.GetProperty("matchedCount").GetInt32());
            Assert.Equal(0, compactDoc.GetProperty("failedCount").GetInt32());
        }

        // Student score must be 100% (8/8) evaluated from compact external key (1->opt2, 2->opt1)
        var postEvalResult = await stuClient.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        Assert.False(postEvalResult.GetProperty("isAwaitingAnswerKey").GetBoolean());
        Assert.Equal(8.0, postEvalResult.GetProperty("totalScore").GetDouble());
        Assert.Equal(100.0, postEvalResult.GetProperty("percentage").GetDouble());

        // 5. Verify Staff Results Drilldown Endpoints & RBAC
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync("/api/v1/queries/staff-exams-summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync($"/api/v1/queries/exams/{examId}/submissions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await t2Client.GetAsync($"/api/v1/queries/exams/{examId}/submissions")).StatusCode);

        var t1Summary = await t1Client.GetFromJsonAsync<List<JsonElement>>("/api/v1/queries/staff-exams-summary");
        var examSum = t1Summary!.First(x => x.GetProperty("examId").GetString() == examId);
        Assert.Equal(1, examSum.GetProperty("totalAttempts").GetInt32());
        Assert.Equal(1, examSum.GetProperty("evaluatedCount").GetInt32());
        Assert.Equal(1, examSum.GetProperty("publishedCount").GetInt32());
        Assert.True(examSum.GetProperty("hasAnswerKey").GetBoolean());

        var subsDoc = await t1Client.GetFromJsonAsync<JsonElement>($"/api/v1/queries/exams/{examId}/submissions");
        Assert.Equal(1, subsDoc.GetProperty("exam").GetProperty("totalAttempts").GetInt32());
        var subsList = subsDoc.GetProperty("submissions").EnumerateArray().ToList();
        Assert.Single(subsList);
        Assert.Equal(2, subsList[0].GetProperty("answeredCount").GetInt32());
        Assert.Equal(8.0, subsList[0].GetProperty("totalScore").GetDouble());
        Assert.Equal(1, subsList[0].GetProperty("rank").GetInt32());

        // Keep compiler clean on q1Id/q2Id
        Assert.NotEqual(q1Id, q2Id);
    }

    [Fact]
    public async Task Course_TopicWisePracticeTests_UseQuestionBankKeys_And_EnforceCourseEnrollment()
    {
        var (_, teacherToken, _) = await SeedAndLoginUserAsync($"teach_prac_{Guid.NewGuid():N}@example.com", UserRole.Teacher);
        var (studentId, studentToken, _) = await SeedAndLoginUserAsync($"stud_prac_{Guid.NewGuid():N}@example.com", UserRole.Student);

        using var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);

        using var studentClient = _factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);

        // 1. Seed Question Bank with 2 keyed MCQ questions (CorrectOption uploaded) + 1 unkeyed question under unique Subject/Topic
        var tag = Guid.NewGuid().ToString("N")[..8];
        var subName = $"PracSub_{tag}";
        var topName = $"PracTop_{tag}";
        var practiceCsv = string.Join("\n",
            "QuestionText,Type,OptionA,OptionB,OptionC,OptionD,CorrectOption,Explanation,Difficulty,Category,Subject,Topic",
            $"\"Kinematics Q1 {tag}\",\"MCQ\",\"5 m/s\",\"10 m/s\",\"15 m/s\",\"20 m/s\",\"B\",\"v = u + at = 10 m/s\",\"Easy\",\"Physics\",\"{subName}\",\"{topName}\"",
            $"\"Kinematics Q2 {tag}\",\"MCQ\",\"Scalar\",\"Vector\",\"Tensor\",\"Constant\",\"B\",\"Velocity has magnitude and direction.\",\"Easy\",\"Physics\",\"{subName}\",\"{topName}\"",
            $"\"Kinematics Unkeyed {tag}\",\"MCQ\",\"One\",\"Two\",\"Three\",\"Four\",\"\",\"\",\"Easy\",\"Physics\",\"{subName}\",\"{topName}\""
        );

        string q1RightOptId, q2WrongOptId;
        string subjectId, topicId;
        using (var qbForm = new MultipartFormDataContent())
        {
            qbForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(practiceCsv)), "file", "practice_qb.csv");
            var seedResp = await teacherClient.PostAsync("/api/v1/questions/import/csv?skipInvalidRows=false&defaultStatus=4", qbForm);
            seedResp.EnsureSuccessStatusCode();
            var seedDoc = await seedResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(3, seedDoc.GetProperty("importedCount").GetInt32());
            var qs = seedDoc.GetProperty("questions").EnumerateArray().ToList();
            subjectId = qs[0].GetProperty("subjectId").GetString()!;
            topicId = qs[0].GetProperty("topicId").GetString()!;
            q1RightOptId = qs[0].GetProperty("options")[1].GetProperty("id").GetString()!; // OptionB ("10 m/s")
            q2WrongOptId = qs[1].GetProperty("options")[0].GetProperty("id").GetString()!; // OptionA ("Scalar", wrong)
            var q1Id = qs[0].GetProperty("id").GetString()!;

            // 2. Teacher creates & publishes Paid Course (50 coins)
            var courseResp = await teacherClient.PostAsJsonAsync("/api/v1/courses", new
            {
                title = $"Practice Ready Course {tag}",
                description = "Includes topic-wise self-practice tests.",
                level = 0,
                coursePrice = 50m
            });
            courseResp.EnsureSuccessStatusCode();
            var courseId = (await courseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
            (await teacherClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();

            // 3. Unenrolled student CANNOT access practice catalog or start practice test (403 Forbidden)
            Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.GetAsync($"/api/v1/courses/{courseId}/practice/catalog")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/practice/start", new
            {
                subjectId,
                topicId,
                questionCount = 2
            })).StatusCode);

            // 4. Credit wallet & purchase course
            using var internalClient = _factory.CreateClient();
            internalClient.DefaultRequestHeaders.Add("X-Internal-Service-Key", ExamApiFactory.TestInternalKey);
            (await internalClient.PostAsJsonAsync("/api/internal/wallet/credit", new
            {
                userId = studentId,
                amount = 100m,
                idempotencyKey = $"prac_{Guid.NewGuid():N}",
                referenceId = "PRACTICE_TEST",
                description = "Course purchase topup"
            })).EnsureSuccessStatusCode();

            (await studentClient.PostAsJsonAsync("/api/v1/enrollment/buy", new { courseId })).EnsureSuccessStatusCode();

            // 5. Practice catalog shows exactly 2 keyed questions for our topic (unkeyed question excluded!)
            var catalogDoc = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}/practice/catalog");
            var topicEntry = catalogDoc.GetProperty("topics").EnumerateArray().First(t => t.GetProperty("id").GetString() == topicId);
            Assert.Equal(2, topicEntry.GetProperty("questionCount").GetInt32());

            // 6. Generate practice test -> correct answers & explanations are sanitized before submit
            var startResp = await studentClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/practice/start", new
            {
                subjectId,
                topicId,
                questionCount = 2
            });
            startResp.EnsureSuccessStatusCode();
            var sessionDoc = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session");
            var sessionId = sessionDoc.GetProperty("sessionId").GetString()!;
            Assert.Equal("InProgress", sessionDoc.GetProperty("status").GetString());
            var items = sessionDoc.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(2, items.Count);
            foreach (var it in items)
            {
                Assert.Equal(JsonValueKind.Null, it.GetProperty("correctAnswer").ValueKind);
                Assert.Equal(0, it.GetProperty("correctOptions").GetArrayLength());
                Assert.Equal(JsonValueKind.Null, it.GetProperty("explanation").ValueKind);
            }

            // 7. Submit 1 correct + 1 wrong answer -> immediate grading + explanation revealed
            var answersPayload = items.Select(it =>
            {
                var qId = it.GetProperty("questionId").GetString()!;
                var chosen = qId == q1Id ? q1RightOptId : q2WrongOptId;
                return new
                {
                    questionId = qId,
                    selectedOption = chosen,
                    selectedOptions = new[] { chosen }
                };
            }).ToList();

            var submitResp = await studentClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/practice/{sessionId}/submit", new
            {
                answers = answersPayload
            });
            submitResp.EnsureSuccessStatusCode();
            var gradedSession = (await submitResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session");
            Assert.Equal("Completed", gradedSession.GetProperty("status").GetString());
            Assert.Equal(1, gradedSession.GetProperty("score").GetInt32());
            Assert.Equal(2, gradedSession.GetProperty("maxScore").GetInt32());
            Assert.Equal(50.0, gradedSession.GetProperty("percentage").GetDouble());

            var gradedQ1 = gradedSession.GetProperty("items").EnumerateArray().First(it => it.GetProperty("questionId").GetString() == q1Id);
            Assert.True(gradedQ1.GetProperty("isCorrect").GetBoolean());
            Assert.Single(gradedQ1.GetProperty("correctOptions").EnumerateArray());
            Assert.Equal("v = u + at = 10 m/s", gradedQ1.GetProperty("explanation").GetString());

            // 8. Practice history lists completed attempt
            var historyList = await studentClient.GetFromJsonAsync<List<JsonElement>>($"/api/v1/courses/{courseId}/practice/history");
            Assert.Contains(historyList!, h => h.GetProperty("sessionId").GetString() == sessionId && h.GetProperty("status").GetString() == "Completed");
        }
    }

    private HubConnection BuildHubConnection(string hubPath, string? token) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, hubPath), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                if (!string.IsNullOrEmpty(token))
                {
                    options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                }
            })
            .Build();
}
