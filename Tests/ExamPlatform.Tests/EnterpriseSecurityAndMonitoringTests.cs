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
}
