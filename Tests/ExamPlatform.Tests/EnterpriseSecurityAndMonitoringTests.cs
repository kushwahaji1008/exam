using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthService.Domain;
using AuthService.Models;
using AuthService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace ExamPlatform.Tests;

[Collection("MongoIntegration")]
public class EnterpriseSecurityAndMonitoringTests : IClassFixture<ExamApiFactory>
{
    private readonly ExamApiFactory _factory;
    private const string StrongPassword = "StrongPassword123!";

    public EnterpriseSecurityAndMonitoringTests(ExamApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<User> SeedUserAsync(string prefix, UserRole role, bool mfaEnabled = false, string? mfaSecret = null)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var email = $"{prefix}_{id}@secverify.example.com".ToLowerInvariant();
        var user = new User
        {
            UserId = Random.Shared.Next(100_000_000, 999_999_999).ToString(),
            Email = email,
            EmailNormalized = email,
            UserName = $"{prefix}_{id}",
            UserNameNormalized = $"{prefix}_{id}",
            PasswordHash = AuthRelationalSyncService.HashPassword(StrongPassword),
            FullName = $"Test {role} {id}",
            Role = role,
            IsActive = true,
            IsApproved = true,
            IsEmailVerified = true,
            IsDeleted = false,
            MfaEnabled = mfaEnabled,
            MfaSecret = mfaSecret,
            CreatedAt = DateTime.UtcNow
        };

        using var scope = _factory.Services.CreateScope();
        var mongo = scope.ServiceProvider.GetRequiredService<AuthService.Services.MongoDbService>();
        await mongo.Users.InsertOneAsync(user);
        return user;
    }

    private async Task<(HttpClient Client, string Token, string RefreshToken, string TotpSecret, List<string> RecoveryCodes, string EnrolledCode)> EnrollAndLoginPrivilegedAsync(User user)
    {
        var client = _factory.CreateClient();
        var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = user.Email, password = StrongPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, loginResp.StatusCode);

        var loginJson = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(loginJson.GetProperty("requiresMfaEnrollment").GetBoolean());
        Assert.Equal("enrollment_required", loginJson.GetProperty("mfaStatus").GetString());
        Assert.False(loginJson.TryGetProperty("token", out _));
        var enrollToken = loginJson.GetProperty("mfaChallengeToken").GetString()!;

        var startResp = await client.PostAsJsonAsync("/api/v1/auth/mfa/enroll/start", new { mfaChallengeToken = enrollToken });
        startResp.EnsureSuccessStatusCode();
        var startJson = await startResp.Content.ReadFromJsonAsync<JsonElement>();
        var secret = startJson.GetProperty("secret").GetString()!;
        Assert.Contains("otpauth://totp/", startJson.GetProperty("qrCodeUrl").GetString());

        // Reject invalid OTP
        var badConfirm = await client.PostAsJsonAsync("/api/v1/auth/mfa/enroll/confirm", new { mfaChallengeToken = enrollToken, code = "000000" });
        Assert.Equal(HttpStatusCode.Unauthorized, badConfirm.StatusCode);

        var validCode = TotpHelper.ComputeCode(secret, DateTime.UtcNow);
        var confirmResp = await client.PostAsJsonAsync("/api/v1/auth/mfa/enroll/confirm", new { mfaChallengeToken = enrollToken, code = validCode });
        confirmResp.EnsureSuccessStatusCode();
        var confirmJson = await confirmResp.Content.ReadFromJsonAsync<JsonElement>();

        var token = confirmJson.GetProperty("token").GetString()!;
        var refresh = confirmJson.GetProperty("refreshToken").GetString()!;
        var recoveryCodes = confirmJson.GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.True(recoveryCodes.Count >= 8);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, token, refresh, secret, recoveryCodes, validCode);
    }

    private async Task<string> GetReauthTokenAsync(HttpClient client, string totpSecret)
    {
        var code = TotpHelper.ComputeCode(totpSecret, DateTime.UtcNow);
        var resp = await client.PostAsJsonAsync("/api/v1/auth/reauthenticate", new { password = StrongPassword, code });
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("reauthToken").GetString()!;
    }

    [Fact]
    public async Task Mandatory2FA_SuperAdminAndAdmin_CannotBypassEnrollmentOrDisable_AndReplayIsBlocked()
    {
        var superUser = await SeedUserAsync("sup_mfa", UserRole.SuperAdmin);
        var adminUser = await SeedUserAsync("adm_mfa", UserRole.Admin);

        var (supClient, _, _, supSecret, supCodes, supEnrolledCode) = await EnrollAndLoginPrivilegedAsync(superUser);
        var (admClient, _, _, admSecret, _, _) = await EnrollAndLoginPrivilegedAsync(adminUser);
        using var _1 = supClient;
        using var _2 = admClient;

        // 1. Neither SuperAdmin nor Admin can disable mandatory 2FA
        var supDisable = await supClient.PostAsJsonAsync("/api/v1/auth/mfa/disable", new
        {
            password = StrongPassword,
            code = TotpHelper.ComputeCode(supSecret, DateTime.UtcNow)
        });
        Assert.Equal(HttpStatusCode.Forbidden, supDisable.StatusCode);

        var admDisable = await admClient.PostAsJsonAsync("/api/v1/auth/mfa/disable", new
        {
            password = StrongPassword,
            code = TotpHelper.ComputeCode(admSecret, DateTime.UtcNow)
        });
        Assert.Equal(HttpStatusCode.Forbidden, admDisable.StatusCode);

        // 2. SuperAdmin second login requires MFA verify challenge (never bypasses)
        var anon = _factory.CreateClient();
        var login2 = await anon.PostAsJsonAsync("/api/v1/auth/login", new { email = superUser.Email, password = StrongPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, login2.StatusCode);
        var l2Json = await login2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("verify_required", l2Json.GetProperty("mfaStatus").GetString());
        var verifyToken = l2Json.GetProperty("mfaChallengeToken").GetString()!;

        // 3. Replaying the exact same OTP used during enrollment is blocked (deterministic even across Atlas latency!)
        var replayAttempt = await anon.PostAsJsonAsync("/api/v1/auth/mfa/challenge", new
        {
            userId = superUser.UserId,
            mfaChallengeToken = verifyToken,
            code = supEnrolledCode
        });
        Assert.Equal(HttpStatusCode.Unauthorized, replayAttempt.StatusCode);

        // 4. Raw UserId without challenge token is rejected (no passwordless bypass)
        var noTokenAttempt = await anon.PostAsJsonAsync("/api/v1/auth/mfa/challenge", new
        {
            userId = superUser.UserId,
            code = TotpHelper.ComputeCode(supSecret, DateTime.UtcNow.AddSeconds(30))
        });
        Assert.Equal(HttpStatusCode.Unauthorized, noTokenAttempt.StatusCode);

        // 5. Recovery code works ONCE and fails on reuse
        var usedCode = supCodes[0];
        var recOk = await anon.PostAsJsonAsync("/api/v1/auth/mfa/recovery-codes/verify", new
        {
            userId = superUser.UserId,
            mfaChallengeToken = verifyToken,
            code = usedCode
        });
        Assert.Equal(HttpStatusCode.OK, recOk.StatusCode);

        // Start a fresh challenge and try reusing the same recovery code -> must fail!
        var login3 = await anon.PostAsJsonAsync("/api/v1/auth/login", new { email = superUser.Email, password = StrongPassword });
        var v3Token = (await login3.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaChallengeToken").GetString()!;
        var recReuse = await anon.PostAsJsonAsync("/api/v1/auth/mfa/recovery-codes/verify", new
        {
            userId = superUser.UserId,
            mfaChallengeToken = v3Token,
            code = usedCode
        });
        Assert.Equal(HttpStatusCode.Unauthorized, recReuse.StatusCode);

        // 6. Expired challenge is rejected
        using (var scope = _factory.Services.CreateScope())
        {
            var mongo = scope.ServiceProvider.GetRequiredService<AuthService.Services.MongoDbService>();
            var hash = IdentityDomainRules.HashTokenSha256(v3Token);
            await mongo.MfaChallenges.UpdateOneAsync(c => c.TokenHash == hash, Builders<MfaChallengeDocument>.Update.Set(c => c.ExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        }
        var expiredAttempt = await anon.PostAsJsonAsync("/api/v1/auth/mfa/recovery-codes/verify", new
        {
            userId = superUser.UserId,
            mfaChallengeToken = v3Token,
            code = supCodes[1]
        });
        Assert.Equal(HttpStatusCode.Unauthorized, expiredAttempt.StatusCode);

        // 7. Recovery code summary NEVER returns plaintext codes!
        var summaryResp = await supClient.PostAsync("/api/v1/auth/mfa/recovery-codes", null);
        summaryResp.EnsureSuccessStatusCode();
        var summaryJson = await summaryResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, summaryJson.GetProperty("codes").GetArrayLength());
        Assert.Equal(supCodes.Count - 1, summaryJson.GetProperty("remainingCount").GetInt32());
    }

    [Fact]
    public async Task DynamicRbac_Reauth_PromotionTriggers2FA_DenyWins_AndImmediateRevocation()
    {
        var superUser = await SeedUserAsync("sup_rbac", UserRole.SuperAdmin);
        var adminUser = await SeedUserAsync("adm_rbac", UserRole.Admin);
        var studentUser = await SeedUserAsync("stu_rbac", UserRole.Student);

        var (supClient, _, _, supSecret, _, _) = await EnrollAndLoginPrivilegedAsync(superUser);
        var (admClient, _, _, _, _, _) = await EnrollAndLoginPrivilegedAsync(adminUser);

        var stuClient = _factory.CreateClient();
        var stuLogin = await stuClient.PostAsJsonAsync("/api/v1/auth/login", new { email = studentUser.Email, password = StrongPassword });
        stuLogin.EnsureSuccessStatusCode();
        var stuToken = (await stuLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        stuClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", stuToken);

        // 1. Normal user cannot access SuperAdmin/monitoring APIs
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync("/api/v1/monitoring/traffic/live")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync("/api/v1/monitoring/system-health")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync("/api/v1/roles")).StatusCode);

        // 2. Admin CANNOT create/modify/delete roles or permissions
        Assert.Equal(HttpStatusCode.Forbidden, (await admClient.PostAsJsonAsync("/api/v1/roles", new { name = "RogueRole" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admClient.PostAsJsonAsync("/api/v1/permissions", new { name = "rogue.perm" })).StatusCode);

        // 3. SuperAdmin creates custom role granting monitoring.traffic.view ONLY
        var roleResp = await supClient.PostAsJsonAsync("/api/v1/roles", new
        {
            name = $"TrafficViewer_{Guid.NewGuid():N}"[..20],
            description = "Read-only traffic viewer",
            requireMfa = false
        });
        roleResp.EnsureSuccessStatusCode();
        var roleId = (await roleResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("roleId").GetString()!;

        var allPerms = await supClient.GetFromJsonAsync<List<Permission>>("/api/v1/permissions");
        var trafficPerm = allPerms!.First(p => p.Name == PlatformPermissions.MonitoringTrafficView);
        var assignPermResp = await supClient.PutAsJsonAsync($"/api/v1/roles/{roleId}/permissions", new { permissionIds = new[] { trafficPerm.Id } });
        assignPermResp.EnsureSuccessStatusCode();

        // Assign custom role to student
        (await supClient.PostAsync($"/api/v1/roles/{roleId}/users/{studentUser.UserId}", null)).EnsureSuccessStatusCode();

        // Student IMMEDIATELY receives monitoring.traffic.view, NOT monitoring.health.view
        Assert.Equal(HttpStatusCode.OK, (await stuClient.GetAsync("/api/v1/monitoring/traffic/live")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync("/api/v1/monitoring/system-health")).StatusCode);

        // 4. Explicit Deny override beats role Allow immediately!
        (await supClient.PostAsJsonAsync($"/api/v1/users/{studentUser.UserId}/permissions", new
        {
            permissionName = PlatformPermissions.MonitoringTrafficView,
            effect = "Deny",
            reason = "Security test"
        })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.GetAsync("/api/v1/monitoring/traffic/live")).StatusCode);

        // 5. Role deletion requires step-up re-authentication token
        var deleteNoReauth = await supClient.DeleteAsync($"/api/v1/roles/{roleId}");
        Assert.Equal(HttpStatusCode.Forbidden, deleteNoReauth.StatusCode);

        // 6. Promoting student to Admin immediately invalidates their active non-2FA JWT!
        (await supClient.PutAsJsonAsync($"/api/v1/users/{studentUser.UserId}", new
        {
            fullName = studentUser.FullName,
            role = (int)UserRole.Admin,
            isActive = true,
            isEmailVerified = true
        })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, (await stuClient.GetAsync("/api/v1/auth/me")).StatusCode);

        // Re-login as promoted user -> forced mandatory 2FA enrollment!
        var promotedLogin = await _factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new { email = studentUser.Email, password = StrongPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, promotedLogin.StatusCode);
        Assert.True((await promotedLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requiresMfaEnrollment").GetBoolean());

        // 7. Re-auth allows deleting unused role
        (await supClient.DeleteAsync($"/api/v1/roles/{roleId}/users/{studentUser.UserId}")).EnsureSuccessStatusCode();
        var reauthTok = await GetReauthTokenAsync(supClient, supSecret);
        var delReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/roles/{roleId}");
        delReq.Headers.Add(IReauthenticationVerifier.HeaderName, reauthTok);
        Assert.Equal(HttpStatusCode.OK, (await supClient.SendAsync(delReq)).StatusCode);
    }

    [Fact]
    public async Task LastSuperAdminProtection_AuditChain_TrafficMetrics_And_SystemHealth_Work()
    {
        var superUser = await SeedUserAsync("sup_sole", UserRole.SuperAdmin);
        var (supClient, _, _, supSecret, _, _) = await EnrollAndLoginPrivilegedAsync(superUser);
        using var _ = supClient;

        // 1. Real system health telemetry returns valid OS/DB metrics
        var healthResp = await supClient.GetAsync("/api/v1/monitoring/system-health");
        healthResp.EnsureSuccessStatusCode();
        var healthJson = await healthResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(healthJson.GetProperty("os").GetProperty("processorCount").GetInt32() >= 1);
        Assert.True(healthJson.GetProperty("os").GetProperty("memoryWorkingSetMb").GetDouble() > 0);
        Assert.True(healthJson.GetProperty("dependencies").GetProperty("mongodb").GetProperty("reachable").GetBoolean());
        Assert.True(healthJson.GetProperty("dependencies").GetProperty("relationalDatabase").GetProperty("reachable").GetBoolean());

        // 2. Real traffic telemetry counts actual requests made
        var trafficResp = await supClient.GetAsync("/api/v1/monitoring/traffic/live");
        trafficResp.EnsureSuccessStatusCode();
        var trJson = await trafficResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(trJson.GetProperty("totalRequestsSinceBoot").GetInt64() >= 1);
        Assert.True(trJson.GetProperty("topEndpoints").GetArrayLength() >= 1);

        // 3. Audit log hash-chain integrity check passes
        var integrityResp = await supClient.GetAsync("/api/v1/security/audit-logs/verify-integrity");
        integrityResp.EnsureSuccessStatusCode();
        var intJson = await integrityResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(intJson.GetProperty("verified").GetBoolean());
        Assert.True(intJson.GetProperty("checkedCount").GetInt32() >= 1);

        // 4. Optional 2FA flow for normal student: setup -> enable -> login with TOTP -> disable with password+OTP
        var optStudent = await SeedUserAsync("opt_2fa", UserRole.Student);
        var optClient = _factory.CreateClient();
        var optLogin = await optClient.PostAsJsonAsync("/api/v1/auth/login", new { email = optStudent.Email, password = StrongPassword });
        optLogin.EnsureSuccessStatusCode();
        var optJwt = (await optLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        optClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", optJwt);

        var setup = await (await optClient.PostAsJsonAsync("/api/v1/auth/mfa/setup", new { method = "Authenticator" })).Content.ReadFromJsonAsync<JsonElement>();
        var optSecret = setup.GetProperty("secret").GetString()!;
        var enableResp = await optClient.PostAsJsonAsync("/api/v1/auth/mfa/enable", new { code = TotpHelper.ComputeCode(optSecret, DateTime.UtcNow) });
        enableResp.EnsureSuccessStatusCode();

        // Disable optional 2FA requires password + OTP
        var disableOk = await optClient.PostAsJsonAsync("/api/v1/auth/mfa/disable", new
        {
            password = StrongPassword,
            code = TotpHelper.ComputeCode(optSecret, DateTime.UtcNow.AddSeconds(30))
        });
        disableOk.EnsureSuccessStatusCode();

        // 5. Security Center 2FA dashboard never leaks TOTP secrets
        var twoFaResp = await supClient.GetStringAsync("/api/v1/security/2fa/users");
        Assert.DoesNotContain("mfaSecret", twoFaResp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mfaRecoveryCodes", twoFaResp, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SoleActiveSuperAdmin_CannotBeDeletedDeactivatedLockedOrDemoted()
    {
        // Clean isolated test using its own factory DB
        await using var isoFactory = new ExamApiFactory();
        var id = Guid.NewGuid().ToString("N")[..8];
        var email = $"sole_{id}@secverify.example.com".ToLowerInvariant();
        var sole = new User
        {
            UserId = Random.Shared.Next(100_000_000, 999_999_999).ToString(),
            Email = email,
            EmailNormalized = email,
            UserName = $"sole_{id}",
            UserNameNormalized = $"sole_{id}",
            PasswordHash = AuthRelationalSyncService.HashPassword(StrongPassword),
            FullName = "Sole SuperAdmin",
            Role = UserRole.SuperAdmin,
            IsActive = true,
            IsApproved = true,
            IsEmailVerified = true
        };

        using (var scope = isoFactory.Services.CreateScope())
        {
            var mongo = scope.ServiceProvider.GetRequiredService<AuthService.Services.MongoDbService>();
            await mongo.Users.InsertOneAsync(sole);
        }

        var client = isoFactory.CreateClient();
        var l1 = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password = StrongPassword });
        var enrollTok = (await l1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaChallengeToken").GetString()!;
        var start = await (await client.PostAsJsonAsync("/api/v1/auth/mfa/enroll/start", new { mfaChallengeToken = enrollTok })).Content.ReadFromJsonAsync<JsonElement>();
        var secret = start.GetProperty("secret").GetString()!;
        var confirm = await (await client.PostAsJsonAsync("/api/v1/auth/mfa/enroll/confirm", new { mfaChallengeToken = enrollTok, code = TotpHelper.ComputeCode(secret, DateTime.UtcNow) })).Content.ReadFromJsonAsync<JsonElement>();
        var jwt = confirm.GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/v1/users/{sole.UserId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/users/{sole.UserId}/deactivate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/users/{sole.UserId}/lock", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/v1/users/{sole.UserId}/suspend", new { reason = "test" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/v1/users/{sole.UserId}", new { fullName = "Demote", role = (int)UserRole.Admin, isActive = true, isEmailVerified = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync("/api/v1/auth/me")).StatusCode);
    }

    [Fact]
    public async Task ExamSeries_FreePreviewExams_AllowUnenrolledAttempt_WhileLockedExamsStayGated()
    {
        var teacherUser = await SeedUserAsync("prev_tch", UserRole.Teacher);
        var teacherLogin = await (await _factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new { email = teacherUser.Email, password = StrongPassword })).Content.ReadFromJsonAsync<JsonElement>();
        var teacherClient = _factory.CreateClient();
        teacherClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", teacherLogin.GetProperty("token").GetString()!);

        var stuUser = await SeedUserAsync("prev_stu", UserRole.Student);
        var stuLogin = await (await _factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new { email = stuUser.Email, password = StrongPassword })).Content.ReadFromJsonAsync<JsonElement>();
        var stuClient = _factory.CreateClient();
        stuClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", stuLogin.GetProperty("token").GetString()!);

        // Create published question
        var qResp = await teacherClient.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "What is 2 + 2?",
            type = 0,
            options = new[] { new { id = "A", text = "4" }, new { id = "B", text = "5" } },
            correctAnswer = "A",
            marks = 2.0,
            difficultyId = "easy"
        });
        qResp.EnsureSuccessStatusCode();
        var qId = (await qResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;
        (await teacherClient.PostAsync($"/api/v1/questions/{qId}/publish", null)).EnsureSuccessStatusCode();

        // Create paid published Exam Series
        var seriesResp = await teacherClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Paid Preview Series",
            description = "Series with free preview exam",
            price = 500m,
            discountPrice = 0m,
            isPublished = true
        });
        seriesResp.EnsureSuccessStatusCode();
        var seriesId = (await seriesResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        // Create two active exams inside the series (one preview, one locked)
        var previewCreate = await teacherClient.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/exams", new
        {
            title = "Preview Mock Test",
            durationMinutes = 30,
            type = 0,
            status = 3, // Active
            questionIds = new[] { qId },
            totalMarks = 2,
            passingMarks = 1,
            isFreePreview = true
        });
        previewCreate.EnsureSuccessStatusCode();
        var previewExamId = (await previewCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        var lockedCreate = await teacherClient.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/exams", new
        {
            title = "Full Paid Mock Test",
            durationMinutes = 30,
            type = 0,
            status = 3, // Active
            questionIds = new[] { qId },
            totalMarks = 2,
            passingMarks = 1,
            isFreePreview = false
        });
        lockedCreate.EnsureSuccessStatusCode();
        var lockedExamId = (await lockedCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        // Student cannot toggle free-preview flag
        Assert.Equal(HttpStatusCode.Forbidden, (await stuClient.PutAsJsonAsync($"/api/v1/exam-series/{seriesId}/exams/{lockedExamId}/free-preview", new { isFreePreview = true })).StatusCode);

        // Series listing exposes isFreePreview to student
        var seriesExams = await stuClient.GetFromJsonAsync<JsonElement>($"/api/v1/exam-series/{seriesId}/exams");
        var prevItem = seriesExams.GetProperty("exams").EnumerateArray().First(e => e.GetProperty("examId").GetString() == previewExamId);
        var lockItem = seriesExams.GetProperty("exams").EnumerateArray().First(e => e.GetProperty("examId").GetString() == lockedExamId);
        Assert.True(prevItem.GetProperty("isFreePreview").GetBoolean());
        Assert.False(lockItem.GetProperty("isFreePreview").GetBoolean());

        // Access checks
        var prevAccess = await stuClient.GetFromJsonAsync<JsonElement>($"/api/v1/enrollment/check-exam-access/{previewExamId}");
        Assert.True(prevAccess.GetProperty("hasAccess").GetBoolean());
        Assert.False(prevAccess.GetProperty("isPurchased").GetBoolean());
        Assert.True(prevAccess.GetProperty("isFreePreview").GetBoolean());

        var lockAccess = await stuClient.GetFromJsonAsync<JsonElement>($"/api/v1/enrollment/check-exam-access/{lockedExamId}");
        Assert.False(lockAccess.GetProperty("hasAccess").GetBoolean());
        Assert.False(lockAccess.GetProperty("isFreePreview").GetBoolean());

        // Un-enrolled student CAN start the free preview exam, CANNOT start the paid exam
        var startPreview = await stuClient.PostAsJsonAsync("/api/v1/attempts", new { examId = previewExamId });
        startPreview.EnsureSuccessStatusCode();
        var startLocked = await stuClient.PostAsJsonAsync("/api/v1/attempts", new { examId = lockedExamId });
        Assert.Equal(HttpStatusCode.BadRequest, startLocked.StatusCode);

        // Teacher disables free preview -> access flips back to locked
        (await teacherClient.PutAsJsonAsync($"/api/v1/exam-series/{seriesId}/exams/{previewExamId}/free-preview", new { isFreePreview = false })).EnsureSuccessStatusCode();
        var prevAccessOff = await stuClient.GetFromJsonAsync<JsonElement>($"/api/v1/enrollment/check-exam-access/{previewExamId}");
        Assert.False(prevAccessOff.GetProperty("hasAccess").GetBoolean());
        Assert.False(prevAccessOff.GetProperty("isFreePreview").GetBoolean());
    }

    [Fact]
    public async Task SuperAdmin_RefuseUserMfa_RevokesSessions_ForcesFreshEnrollment_AndClearsAfterReEnroll()
    {
        var supUser = await SeedUserAsync("ref_sup", UserRole.SuperAdmin);
        var admUser = await SeedUserAsync("ref_adm", UserRole.Admin);
        var stuUser = await SeedUserAsync("ref_stu", UserRole.Student);

        var (supClient, _, _, supSecret, _, _) = await EnrollAndLoginPrivilegedAsync(supUser);
        var (admClient, _, _, _, _, _) = await EnrollAndLoginPrivilegedAsync(admUser);

        // Student (optional role!) logs in and enables optional 2FA
        var anon = _factory.CreateClient();
        var stuLogin = await (await anon.PostAsJsonAsync("/api/v1/auth/login", new { email = stuUser.Email, password = StrongPassword })).Content.ReadFromJsonAsync<JsonElement>();
        var stuToken = stuLogin.GetProperty("token").GetString()!;
        var stuClient = _factory.CreateClient();
        stuClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", stuToken);
        var setup = await (await stuClient.PostAsJsonAsync("/api/v1/auth/mfa/setup", new { method = "Authenticator" })).Content.ReadFromJsonAsync<JsonElement>();
        var oldSecret = setup.GetProperty("secret").GetString()!;
        (await stuClient.PostAsJsonAsync("/api/v1/auth/mfa/enable", new { code = TotpHelper.ComputeCode(oldSecret, DateTime.UtcNow) })).EnsureSuccessStatusCode();

        // Admin cannot refuse MFA; SuperAdmin must pass X-Reauth-Token
        Assert.Equal(HttpStatusCode.Forbidden, (await admClient.PostAsJsonAsync($"/api/v1/security/2fa/users/{stuUser.UserId}/refuse", new { reason = "nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await supClient.PostAsJsonAsync($"/api/v1/security/2fa/users/{stuUser.UserId}/refuse", new { reason = "missing reauth" })).StatusCode);

        var reauthResp = await supClient.PostAsJsonAsync("/api/v1/auth/reauthenticate", new
        {
            password = StrongPassword,
            code = TotpHelper.ComputeCode(supSecret, DateTime.UtcNow)
        });
        reauthResp.EnsureSuccessStatusCode();
        var reauthToken = (await reauthResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reauthToken").GetString()!;

        const string refuseReason = "Suspected device compromise — create a new authenticator.";
        var refuseReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/security/2fa/users/{stuUser.UserId}/refuse")
        {
            Content = JsonContent.Create(new { reason = refuseReason })
        };
        refuseReq.Headers.Add("X-Reauth-Token", reauthToken);
        var refuseResp = await supClient.SendAsync(refuseReq);
        refuseResp.EnsureSuccessStatusCode();

        // Active session is revoked immediately
        Assert.Equal(HttpStatusCode.Unauthorized, (await stuClient.GetAsync("/api/v1/auth/me")).StatusCode);

        // Next login for this normally optional Student MUST force fresh enrollment with refusal reason (no JWT!)
        var reLogin = await anon.PostAsJsonAsync("/api/v1/auth/login", new { email = stuUser.Email, password = StrongPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, reLogin.StatusCode);
        var body = await reLogin.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MFA_ENROLLMENT_REQUIRED", body.GetProperty("message").GetString());
        Assert.True(body.GetProperty("mfaReenrollmentRequired").GetBoolean());
        Assert.Equal(refuseReason, body.GetProperty("mfaRejectedReason").GetString());
        var enrollTok = body.GetProperty("mfaChallengeToken").GetString()!;

        // 2FA directory exposes re-enrollment flag & reason without exposing secrets
        var dirJson = await supClient.GetStringAsync($"/api/v1/security/2fa/users?search={Uri.EscapeDataString(stuUser.UserId)}");
        Assert.Contains("\"mfaReenrollmentRequired\":true", dirJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mfaSecret", dirJson, StringComparison.OrdinalIgnoreCase);

        // Student enrolls a brand-new TOTP setup -> flag & reason cleared, authenticated session returned
        var enrollStart = await (await anon.PostAsJsonAsync("/api/v1/auth/mfa/enroll/start", new { mfaChallengeToken = enrollTok })).Content.ReadFromJsonAsync<JsonElement>();
        var newSecret = enrollStart.GetProperty("secret").GetString()!;
        Assert.NotEqual(oldSecret, newSecret);
        var confirmResp = await anon.PostAsJsonAsync("/api/v1/auth/mfa/enroll/confirm", new
        {
            mfaChallengeToken = enrollTok,
            code = TotpHelper.ComputeCode(newSecret, DateTime.UtcNow)
        });
        confirmResp.EnsureSuccessStatusCode();
        var confirmed = await confirmResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(confirmed.GetProperty("user").GetProperty("mfaReenrollmentRequired").GetBoolean());
        Assert.True(confirmed.GetProperty("user").GetProperty("mfaEnabled").GetBoolean());
    }

    [Fact]
    public async Task AndroidStudentClientHeader_BlocksNonStudentsAcrossAuthAndApis_AllowsStudents()
    {
        var supUser = await SeedUserAsync("and_sup", UserRole.SuperAdmin);
        var admUser = await SeedUserAsync("and_adm", UserRole.Admin);
        var tchUser = await SeedUserAsync("and_tch", UserRole.Teacher);
        var stuUser = await SeedUserAsync("and_stu", UserRole.Student);

        // Non-student login from Android client is rejected with 403 STUDENT_ONLY_CLIENT (no JWT / no MFA challenge)
        var androidAnon = _factory.CreateClient();
        androidAnon.DefaultRequestHeaders.Add("X-Client-App", "android-student");

        foreach (var blocked in new[] { supUser, admUser, tchUser })
        {
            var resp = await androidAnon.PostAsJsonAsync("/api/v1/auth/login", new { email = blocked.Email, password = StrongPassword });
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("STUDENT_ONLY_CLIENT", body.GetProperty("code").GetString());
        }

        // Non-student registration from Android client is rejected
        var badReg = await androidAnon.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email = $"bad_reg_{Guid.NewGuid():N}@secverify.example.com",
            userName = $"badreg_{Guid.NewGuid():N}"[..16],
            password = StrongPassword,
            confirmPassword = StrongPassword,
            fullName = "Blocked Teacher",
            role = (int)UserRole.Teacher
        });
        Assert.Equal(HttpStatusCode.Forbidden, badReg.StatusCode);

        // Even a web-issued Teacher JWT & refresh token cannot be used with X-Client-App: android-student
        var webTchLogin = await (await _factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new { email = tchUser.Email, password = StrongPassword })).Content.ReadFromJsonAsync<JsonElement>();
        var tchToken = webTchLogin.GetProperty("token").GetString()!;
        var tchRefresh = webTchLogin.GetProperty("refreshToken").GetString()!;

        var androidWithTchJwt = _factory.CreateClient();
        androidWithTchJwt.DefaultRequestHeaders.Add("X-Client-App", "android-student");
        androidWithTchJwt.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tchToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await androidWithTchJwt.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await androidAnon.PostAsJsonAsync("/api/v1/auth/refresh-token", new { token = tchToken, refreshToken = tchRefresh })).StatusCode);

        // Student logs in and accesses /auth/me & /refresh-token normally from Android client
        var stuLoginResp = await androidAnon.PostAsJsonAsync("/api/v1/auth/login", new { email = stuUser.Email, password = StrongPassword });
        stuLoginResp.EnsureSuccessStatusCode();
        var stuBody = await stuLoginResp.Content.ReadFromJsonAsync<JsonElement>();
        var stuToken = stuBody.GetProperty("token").GetString()!;
        var stuRefresh = stuBody.GetProperty("refreshToken").GetString()!;

        var androidStu = _factory.CreateClient();
        androidStu.DefaultRequestHeaders.Add("X-Client-App", "android-student");
        androidStu.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", stuToken);
        (await androidStu.GetAsync("/api/v1/auth/me")).EnsureSuccessStatusCode();

        var stuRefResp = await androidAnon.PostAsJsonAsync("/api/v1/auth/refresh-token", new { token = stuToken, refreshToken = stuRefresh });
        stuRefResp.EnsureSuccessStatusCode();
    }
}
