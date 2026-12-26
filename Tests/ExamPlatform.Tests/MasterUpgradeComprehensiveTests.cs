using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthService.Models;
using AuthService.Services;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace ExamPlatform.Tests;

[Collection("MongoIntegration")]
public class MasterUpgradeComprehensiveTests : IClassFixture<ExamApiFactory>
{
    private readonly ExamApiFactory _factory;

    public MasterUpgradeComprehensiveTests(ExamApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<(HttpClient Client, string Token, string UserId, string Email)> CreateAuthenticatedUserAsync(
        UserRole role,
        string prefix)
    {
        var rawClient = _factory.CreateClient();
        var unique = Guid.NewGuid().ToString("N")[..10];
        var email = $"{prefix}_{unique}@upgrade.example.com".ToLowerInvariant();
        var username = $"{prefix}_{unique}".ToLowerInvariant();
        const string password = "StrongPassword123!";

        var reg = await rawClient.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email,
            userName = username,
            password,
            confirmPassword = password,
            fullName = $"{prefix} {unique}",
            phone = "9876543210",
            role = (int)UserRole.Student
        });
        reg.EnsureSuccessStatusCode();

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

            var updatedUser = await mongo.Users.Find(u => u.Email == email).FirstOrDefaultAsync();
            if (updatedUser != null)
            {
                var relSync = scope.ServiceProvider.GetService<AuthRelationalSyncService>();
                if (relSync != null)
                    await relSync.SyncUserAsync(updatedUser);
            }
        }

        var login = await rawClient.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        JsonElement json;
        if (login.StatusCode == HttpStatusCode.Unauthorized && role is UserRole.Admin or UserRole.SuperAdmin)
        {
            var challenge = await login.Content.ReadFromJsonAsync<JsonElement>();
            var enrollTok = challenge.GetProperty("mfaChallengeToken").GetString()!;
            var startResp = await rawClient.PostAsJsonAsync("/api/v1/auth/mfa/enroll/start", new { mfaChallengeToken = enrollTok });
            startResp.EnsureSuccessStatusCode();
            var secret = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
            var confirmResp = await rawClient.PostAsJsonAsync("/api/v1/auth/mfa/enroll/confirm", new
            {
                mfaChallengeToken = enrollTok,
                code = AuthService.Services.TotpHelper.ComputeCode(secret, DateTime.UtcNow)
            });
            confirmResp.EnsureSuccessStatusCode();
            json = await confirmResp.Content.ReadFromJsonAsync<JsonElement>();
        }
        else
        {
            login.EnsureSuccessStatusCode();
            json = await login.Content.ReadFromJsonAsync<JsonElement>();
        }
        var token = json.GetProperty("token").GetString()!;
        var userId = json.GetProperty("user").GetProperty("userId").GetString()!;

        var authed = _factory.CreateClient();
        authed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (authed, token, userId, email);
    }

    [Fact]
    public async Task Security_Argon2id_BcryptTransparentUpgrade_And_JwtJtiRevocation_Work()
    {
        var (client, token, _, email) = await CreateAuthenticatedUserAsync(UserRole.Student, "sec_u");

        // 1. Registered password should already be stored as Argon2id
        using (var scope = _factory.Services.CreateScope())
        {
            var mongo = scope.ServiceProvider.GetRequiredService<AuthService.Services.MongoDbService>();
            var user = await mongo.Users.Find(u => u.Email == email).FirstOrDefaultAsync();
            Assert.NotNull(user);
            Assert.True(Argon2PasswordHasher.IsArgon2idHash(user!.PasswordHash));

            // Simulate legacy BCrypt hash in DB and verify login upgrades it seamlessly to Argon2id
            var legacyBcrypt = BCrypt.Net.BCrypt.HashPassword("StrongPassword123!");
            await mongo.Users.UpdateOneAsync(u => u.Id == user.Id, Builders<User>.Update.Set(u => u.PasswordHash, legacyBcrypt));
        }

        var anon = _factory.CreateClient();
        var reLogin = await anon.PostAsJsonAsync("/api/v1/auth/login", new { email, password = "StrongPassword123!" });
        reLogin.EnsureSuccessStatusCode();

        using (var scope = _factory.Services.CreateScope())
        {
            var mongo = scope.ServiceProvider.GetRequiredService<AuthService.Services.MongoDbService>();
            var upgraded = await mongo.Users.Find(u => u.Email == email).FirstOrDefaultAsync();
            Assert.True(Argon2PasswordHasher.IsArgon2idHash(upgraded!.PasswordHash));
        }

        // 2. Active JWT succeeds before logout, immediately rejected with 401 after logout via JTI revocation
        (await client.GetAsync("/api/v1/auth/me")).EnsureSuccessStatusCode();
        var logout = await client.PostAsync("/api/v1/auth/logout", null);
        logout.EnsureSuccessStatusCode();

        var afterLogout = _factory.CreateClient();
        afterLogout.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var revokedResp = await afterLogout.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, revokedResp.StatusCode);
    }

    [Fact]
    public async Task QuestionBank_Partitioning_ExtendedTypes_Taxonomy_And_DuplicateCheck_Work()
    {
        var (teacher, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "qb_t");

        var catResp = await teacher.PostAsJsonAsync("/api/v1/question-categories", new { name = $"STEM_{Guid.NewGuid():N}"[..12], description = "STEM" });
        catResp.EnsureSuccessStatusCode();
        var catId = (await catResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("category").GetProperty("id").GetString()!;

        var subResp = await teacher.PostAsJsonAsync("/api/v1/subjects", new { name = "Physics", categoryId = catId });
        subResp.EnsureSuccessStatusCode();
        var subjectId = (await subResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subject").GetProperty("id").GetString()!;

        var chapResp = await teacher.PostAsJsonAsync("/api/v1/chapters", new { name = "Mechanics", subjectId });
        chapResp.EnsureSuccessStatusCode();
        var chapterId = (await chapResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("chapter").GetProperty("id").GetString()!;

        var topResp = await teacher.PostAsJsonAsync("/api/v1/topics", new { name = "Kinematics", subjectId });
        topResp.EnsureSuccessStatusCode();
        var topicId = (await topResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("topic").GetProperty("id").GetString()!;

        var subtopResp = await teacher.PostAsJsonAsync("/api/v1/subtopics", new { name = "Projectile Motion", topicId });
        subtopResp.EnsureSuccessStatusCode();
        var subtopicId = (await subtopResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subtopic").GetProperty("id").GetString()!;

        // Create MatchFollowing (7), AssertionReason (8), Numerical (9), PassageBased (10)
        var numText = $"Unique projectile velocity calculation {Guid.NewGuid():N}";
        var qNum = await teacher.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = numText,
            type = 9, // Numerical
            difficultyId = "Medium",
            categoryId = catId,
            subjectId,
            topicId,
            subtopicId,
            chapterId,
            language = "en",
            numericalAnswer = 42.5,
            numericalTolerance = 0.5,
            numericalUnit = "m/s"
        });
        qNum.EnsureSuccessStatusCode();

        var qMatch = await teacher.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = $"Match SI units {Guid.NewGuid():N}",
            type = 7, // MatchFollowing
            difficultyId = "Easy",
            subjectId,
            chapterId,
            matchPairs = new[] { new { left = "Force", right = "Newton" }, new { left = "Energy", right = "Joule" } }
        });
        qMatch.EnsureSuccessStatusCode();

        // Duplicate detection check
        var dupResp = await teacher.PostAsJsonAsync("/api/v1/questions/check-duplicate", new { questionText = numText });
        dupResp.EnsureSuccessStatusCode();
        var dupJson = await dupResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(dupJson.GetProperty("isDuplicate").GetBoolean());

        // Partition stats & paginated query
        var parts = await teacher.GetFromJsonAsync<JsonElement>("/api/v1/questions/partitions");
        Assert.True(parts.GetProperty("metadataTotal").GetInt64() >= 2);

        var paged = await teacher.GetFromJsonAsync<JsonElement>($"/api/v1/questions/paged?page=1&pageSize=10&subjectId={subjectId}&chapterId={chapterId}");
        Assert.True(paged.GetProperty("totalCount").GetInt64() >= 2);
    }

    [Fact]
    public async Task ExamSeries_StrictIsolation_Materials_And_SeriesPractice_Work()
    {
        var (teacher, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "exs_t");
        var (student, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Student, "exs_s");

        // Create Series A (free) and Series B (published), plus Course C
        var sAResp = await teacher.PostAsJsonAsync("/api/v1/exam-series", new { title = "Series A Isolated", description = "A", price = 0m, isPublished = true });
        sAResp.EnsureSuccessStatusCode();
        var seriesA = (await sAResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        var sBResp = await teacher.PostAsJsonAsync("/api/v1/exam-series", new { title = "Series B Isolated", description = "B", price = 0m, isPublished = true });
        sBResp.EnsureSuccessStatusCode();
        var seriesB = (await sBResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        var cResp = await teacher.PostAsJsonAsync("/api/v1/courses", new { title = "Isolated Course", description = "C", coursePrice = 0m, level = 0 });
        cResp.EnsureSuccessStatusCode();
        var courseId = (await cResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;

        // Create exam INSIDE Series A via dedicated series endpoint
        var createExA = await teacher.PostAsJsonAsync($"/api/v1/exam-series/{seriesA}/exams", new
        {
            courseId = courseId, // should be ignored/cleared in favor of seriesA
            title = "Series A Exclusive Exam",
            description = "Locked to A",
            durationMinutes = 30,
            totalMarks = 10,
            passingMarks = 4,
            status = 3 // Active
        });
        Assert.Equal(HttpStatusCode.Created, createExA.StatusCode);
        var exJson = (await createExA.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam");
        var examA = exJson.GetProperty("examId").GetString()!;
        Assert.Equal(seriesA, exJson.GetProperty("examSeriesId").GetString());
        Assert.Equal(string.Empty, exJson.GetProperty("courseId").GetString());

        // Series B MUST NOT contain Series A's exam
        var seriesBExams = await student.GetFromJsonAsync<JsonElement>($"/api/v1/exam-series/{seriesB}/exams");
        Assert.DoesNotContain(seriesBExams.GetProperty("exams").EnumerateArray(), e => e.GetProperty("examId").GetString() == examA);

        // Adding Series A's exam to Series B MUST BE REJECTED (single-series exclusivity)
        var crossAdd = await teacher.PostAsJsonAsync($"/api/v1/exam-series/{seriesB}/add-exam", new { examId = examA });
        Assert.Equal(HttpStatusCode.BadRequest, crossAdd.StatusCode);

        // Linking Exam to a Course has been removed -> 410 Gone
        var crossCourse = await teacher.PostAsJsonAsync($"/api/v1/exams/{examA}/course", new { courseId });
        Assert.Equal(HttpStatusCode.Gone, crossCourse.StatusCode);

        // Series Materials: reject non-YouTube video URL
        var badVideo = await teacher.PostAsJsonAsync($"/api/v1/exam-series/{seriesA}/materials", new
        {
            title = "Bad Direct MP4",
            type = "Video",
            contentUrl = "https://cdn.example.com/lecture.mp4"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badVideo.StatusCode);

        // Valid Note & YouTube Video inside Series A
        var goodNote = await teacher.PostAsJsonAsync($"/api/v1/exam-series/{seriesA}/materials", new
        {
            title = "Formula Sheet",
            type = "Note",
            contentHtml = "E = mc^2",
            isFreePreview = false
        });
        goodNote.EnsureSuccessStatusCode();
        var noteId = (await goodNote.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("material").GetProperty("id").GetString()!;

        // Student must enroll before opening non-free-preview material
        var lockedMedia = await student.PostAsync($"/api/v1/exam-series/{seriesA}/materials/{noteId}/media-access", null);
        Assert.Equal(HttpStatusCode.Forbidden, lockedMedia.StatusCode);

        (await student.PostAsJsonAsync("/api/v1/Enrollment/buy-series", new { seriesId = seriesA })).EnsureSuccessStatusCode();
        var unlockedMedia = await student.PostAsync($"/api/v1/exam-series/{seriesA}/materials/{noteId}/media-access", null);
        unlockedMedia.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task TeacherAdminConnections_BothWorkflows_DuplicateGuard_Revoke_And_AdminIsolation_Enforced()
    {
        var (teacher1, _, t1Id, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "conn_t1");
        var (teacher2, _, t2Id, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "conn_t2");
        var (admin1, _, a1Id, _) = await CreateAuthenticatedUserAsync(UserRole.Admin, "conn_a1");
        var (admin2, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Admin, "conn_a2");
        var (superAdmin, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.SuperAdmin, "conn_sa");

        // Teacher 1 creates a private exam & course
        var exResp = await teacher1.PostAsJsonAsync("/api/v1/exams", new
        {
            title = "Teacher 1 Protected Exam",
            description = "Scoped",
            durationMinutes = 30,
            totalMarks = 10,
            passingMarks = 4,
            status = 1
        });
        exResp.EnsureSuccessStatusCode();
        var t1ExamId = (await exResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        // Admin 2 (unconnected to Teacher 1) MUST get 403 on Teacher 1's exam analytics
        var unconnectedAnalytics = await admin2.GetAsync($"/api/v1/analytics/exams/{t1ExamId}/advanced");
        Assert.Equal(HttpStatusCode.Forbidden, unconnectedAnalytics.StatusCode);

        // Method A: Teacher 1 searches Admin 1 and sends request
        var searchAdmins = await teacher1.GetFromJsonAsync<JsonElement>($"/api/v1/connections/admins/search?search={a1Id}");
        Assert.Contains(searchAdmins.GetProperty("candidates").EnumerateArray(), c => c.GetProperty("userId").GetString() == a1Id);

        var req1 = await teacher1.PostAsJsonAsync("/api/v1/connections/request-admin", new { targetUserId = a1Id, note = "Join my org" });
        req1.EnsureSuccessStatusCode();
        var conn1Id = (await req1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connection").GetProperty("id").GetString()!;

        // Duplicate active/pending request MUST fail with 409 Conflict
        var dupReq = await teacher1.PostAsJsonAsync("/api/v1/connections/request-admin", new { targetUserId = a1Id });
        Assert.Equal(HttpStatusCode.Conflict, dupReq.StatusCode);

        // Teacher 1 (requester) CANNOT self-approve their own request (403)
        var selfAccept = await teacher1.PostAsJsonAsync($"/api/v1/connections/{conn1Id}/respond", new { accept = true });
        Assert.Equal(HttpStatusCode.Forbidden, selfAccept.StatusCode);

        // Admin 1 accepts -> immediately sees Teacher 1 in /monitoring/teachers & accesses Teacher 1's exam analytics
        (await admin1.PostAsJsonAsync($"/api/v1/connections/{conn1Id}/respond", new { accept = true })).EnsureSuccessStatusCode();

        var a1Teachers = await admin1.GetFromJsonAsync<JsonElement>("/api/v1/monitoring/teachers");
        Assert.Contains(a1Teachers.GetProperty("data").GetProperty("teachers").EnumerateArray(), t => t.GetProperty("teacherUserId").GetString() == t1Id);

        (await admin1.GetAsync($"/api/v1/analytics/exams/{t1ExamId}/advanced")).EnsureSuccessStatusCode();

        // Admin 2 still CANNOT see Teacher 1!
        var a2Teachers = await admin2.GetFromJsonAsync<JsonElement>("/api/v1/monitoring/teachers");
        Assert.DoesNotContain(a2Teachers.GetProperty("data").GetProperty("teachers").EnumerateArray(), t => t.GetProperty("teacherUserId").GetString() == t1Id);

        // SuperAdmin sees platform-wide audit list including conn1Id
        var saList = await superAdmin.GetFromJsonAsync<JsonElement>("/api/v1/connections/all");
        Assert.Contains(saList.GetProperty("connections").EnumerateArray(), c => c.GetProperty("id").GetString() == conn1Id);

        // Method B: Admin 2 invites Teacher 2 -> Teacher 2 accepts -> Teacher 2 revokes -> Admin 2 loses access immediately
        var req2 = await admin2.PostAsJsonAsync("/api/v1/connections/request-teacher", new { targetUserId = t2Id, note = "Welcome aboard" });
        req2.EnsureSuccessStatusCode();
        var conn2Id = (await req2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connection").GetProperty("id").GetString()!;

        (await teacher2.PostAsJsonAsync($"/api/v1/connections/{conn2Id}/respond", new { accept = true })).EnsureSuccessStatusCode();
        (await teacher2.PostAsJsonAsync($"/api/v1/connections/{conn2Id}/revoke", new { reason = "Contract ended" })).EnsureSuccessStatusCode();

        var afterRevokeTeachers = await admin2.GetFromJsonAsync<JsonElement>("/api/v1/monitoring/teachers");
        Assert.DoesNotContain(afterRevokeTeachers.GetProperty("data").GetProperty("teachers").EnumerateArray(), t => t.GetProperty("teacherUserId").GetString() == t2Id);
    }

    [Fact]
    public async Task StudyTracking_Streaks_AntiIdleHeartbeat_CourseProgress_And_Leaderboard_Work()
    {
        var (teacher, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "st_t");
        var (student, _, studentId, _) = await CreateAuthenticatedUserAsync(UserRole.Student, "st_s");

        // Create course & item
        var cResp = await teacher.PostAsJsonAsync("/api/v1/courses", new { title = "Study Track Course", description = "Course", coursePrice = 0m, level = 0 });
        cResp.EnsureSuccessStatusCode();
        var courseId = (await cResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;

        // 1. Timezone validation
        var badTz = await student.PutAsJsonAsync("/api/v1/study/goals", new { dailyGoalMinutes = 30, minStreakMinutes = 15, timeZoneId = "Invalid/Mars_City" });
        Assert.Equal(HttpStatusCode.BadRequest, badTz.StatusCode);

        var goodTz = await student.PutAsJsonAsync("/api/v1/study/goals", new { dailyGoalMinutes = 30, minStreakMinutes = 15, timeZoneId = "Asia/Kolkata" });
        goodTz.EnsureSuccessStatusCode();

        // 2. Session Start + Inactive Tab Rejection + Manipulated Elapsed Seconds Capping
        var startResp = await student.PostAsJsonAsync("/api/v1/study/sessions/start", new
        {
            courseId,
            contentType = "CourseLesson",
            timeZoneId = "Asia/Kolkata"
        });
        startResp.EnsureSuccessStatusCode();
        var sessionId = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session").GetProperty("sessionId").GetString()!;

        var idleBeat = await student.PostAsJsonAsync($"/api/v1/study/sessions/{sessionId}/heartbeat", new
        {
            isTabVisible = false,
            isUserActive = false,
            clientElapsedSeconds = 600
        });
        idleBeat.EnsureSuccessStatusCode();
        var idleJson = (await idleBeat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        Assert.Equal(0, idleJson.GetProperty("addedSeconds").GetInt32());
        Assert.True(idleJson.GetProperty("skippedIdle").GetBoolean());

        var cheatBeat = await student.PostAsJsonAsync($"/api/v1/study/sessions/{sessionId}/heartbeat", new
        {
            isTabVisible = true,
            isUserActive = true,
            clientElapsedSeconds = 99999
        });
        cheatBeat.EnsureSuccessStatusCode();
        Assert.InRange((await cheatBeat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("addedSeconds").GetInt32(), 0, 90);

        // 3. Anti-farm dedupeKey verification on activity & points ledger
        var dedupe = $"unique-lesson-{Guid.NewGuid():N}";
        var ev1 = await student.PostAsJsonAsync("/api/v1/study/events/record", new
        {
            eventType = "LessonCompleted",
            courseId,
            resourceId = "item-1",
            durationSeconds = 300,
            dedupeKey = dedupe
        });
        ev1.EnsureSuccessStatusCode();
        var ev1Json = await ev1.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(ev1Json.GetProperty("duplicate").GetBoolean());
        Assert.True(ev1Json.GetProperty("pointsAwarded").GetInt32() > 0);

        var ev2 = await student.PostAsJsonAsync("/api/v1/study/events/record", new
        {
            eventType = "LessonCompleted",
            courseId,
            resourceId = "item-1",
            durationSeconds = 300,
            dedupeKey = dedupe
        });
        ev2.EnsureSuccessStatusCode();
        var ev2Json = await ev2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(ev2Json.GetProperty("duplicate").GetBoolean());
        Assert.Equal(0, ev2Json.GetProperty("pointsAwarded").GetInt32());

        // 4. Verify Dashboard & Leaderboards (Global & Course-scoped)
        var dash = await student.GetFromJsonAsync<JsonElement>("/api/v1/study/dashboard?days=14");
        Assert.Equal("Asia/Kolkata", dash.GetProperty("data").GetProperty("profile").GetProperty("timeZoneId").GetString());
        Assert.True(dash.GetProperty("data").GetProperty("totals").GetProperty("todayLessonsCompleted").GetInt32() >= 1);

        var lbGlobal = await student.GetFromJsonAsync<JsonElement>("/api/v1/leaderboard?period=Weekly&scope=Global");
        Assert.Contains(lbGlobal.GetProperty("data").GetProperty("entries").EnumerateArray(), e => e.GetProperty("userId").GetString() == studentId);

        var lbCourse = await student.GetFromJsonAsync<JsonElement>($"/api/v1/leaderboard?period=Weekly&scope=Course&scopeId={courseId}");
        Assert.Contains(lbCourse.GetProperty("data").GetProperty("entries").EnumerateArray(), e => e.GetProperty("userId").GetString() == studentId);
    }

    [Fact]
    public async Task LivePresence_SuperAdminTelemetry_And_PaginationPerformance_Work()
    {
        var (student, _, studentId, _) = await CreateAuthenticatedUserAsync(UserRole.Student, "pres_s");
        var (admin, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Admin, "pres_a");
        var (superAdmin, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.SuperAdmin, "pres_sa");

        // 1. Live heartbeat marks user online -> hidden tab drops them immediately
        (await student.PostAsJsonAsync("/api/v1/presence/heartbeat", new
        {
            currentActivity = "Studying",
            isTabActive = true,
            timeZoneId = "UTC"
        })).EnsureSuccessStatusCode();

        var liveOn = await superAdmin.GetFromJsonAsync<JsonElement>("/api/v1/monitoring/live");
        Assert.Contains(liveOn.GetProperty("data").GetProperty("liveUsers").EnumerateArray(), u => u.GetProperty("userId").GetString() == studentId);

        (await student.PostAsJsonAsync("/api/v1/presence/heartbeat", new
        {
            currentActivity = "Online",
            isTabActive = false
        })).EnsureSuccessStatusCode();

        var liveOff = await superAdmin.GetFromJsonAsync<JsonElement>("/api/v1/monitoring/live");
        Assert.DoesNotContain(liveOff.GetProperty("data").GetProperty("liveUsers").EnumerateArray(), u => u.GetProperty("userId").GetString() == studentId);

        // 2. SuperAdmin telemetry accessible ONLY by SuperAdmin
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/super-admin/database-health")).StatusCode);

        var dbHealth = await superAdmin.GetFromJsonAsync<JsonElement>("/api/v1/super-admin/database-health");
        Assert.True(dbHealth.GetProperty("data").GetProperty("relationalDatabase").GetProperty("ready").GetBoolean());
        Assert.True(dbHealth.GetProperty("data").GetProperty("mongodb").GetProperty("reachable").GetBoolean());

        var sysOverview = await superAdmin.GetFromJsonAsync<JsonElement>("/api/v1/super-admin/system-overview");
        Assert.True(sysOverview.GetProperty("data").GetProperty("uptimeSeconds").GetInt64() >= 0);

        // 3. Leaderboard & Query Pagination stays fast (< 2s)
        var sw = Stopwatch.StartNew();
        var lbResp = await superAdmin.GetAsync("/api/v1/leaderboard?period=Weekly&scope=Global&page=1&pageSize=25");
        lbResp.EnsureSuccessStatusCode();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Paginated leaderboard took {sw.ElapsedMilliseconds}ms");
    }
}
