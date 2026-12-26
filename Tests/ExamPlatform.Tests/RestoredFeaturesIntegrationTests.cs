using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AuthService.Models;
using AuthService.Services;
using ExamAttemptService.Models;
using ExamPlatform.BuildingBlocks.Common;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using ResultService.Models;

namespace ExamPlatform.Tests;

[Collection("MongoIntegration")]
public class RestoredFeaturesIntegrationTests : IClassFixture<ExamApiFactory>
{
    private readonly ExamApiFactory _factory;

    public RestoredFeaturesIntegrationTests(ExamApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<(HttpClient Client, string Token, string UserId, string Email)> CreateAuthenticatedUserAsync(
        UserRole role,
        string prefix)
    {
        var rawClient = _factory.CreateClient();
        var unique = Guid.NewGuid().ToString("N")[..10];
        var email = $"{prefix}_{unique}@restored.example.com".ToLowerInvariant();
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
        string? enrolledSecret = null;
        if (login.StatusCode == HttpStatusCode.Unauthorized && role is UserRole.Admin or UserRole.SuperAdmin)
        {
            var challenge = await login.Content.ReadFromJsonAsync<JsonElement>();
            var enrollTok = challenge.GetProperty("mfaChallengeToken").GetString()!;
            var startResp = await rawClient.PostAsJsonAsync("/api/v1/auth/mfa/enroll/start", new { mfaChallengeToken = enrollTok });
            startResp.EnsureSuccessStatusCode();
            enrolledSecret = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
            var confirmResp = await rawClient.PostAsJsonAsync("/api/v1/auth/mfa/enroll/confirm", new
            {
                mfaChallengeToken = enrollTok,
                code = AuthService.Services.TotpHelper.ComputeCode(enrolledSecret, DateTime.UtcNow)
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
        if (enrolledSecret != null)
            _mfaSecrets[userId] = (enrolledSecret, password);

        var authed = _factory.CreateClient();
        authed.Timeout = TimeSpan.FromMinutes(6);
        authed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (authed, token, userId, email);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Secret, string Password)> _mfaSecrets = new();

    [Fact]
    public async Task HelpRequest_ScopedTeacherReply_Statuses_And_Notifications_Work()
    {
        var (superAdmin, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.SuperAdmin, "hr_sa");
        var (teacherA, _, teacherAId, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "hr_ta");
        var (teacherB, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "hr_tb");
        var (student, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Student, "hr_stu");

        var courseResp = await teacherA.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Thermodynamics Course",
            description = "Core thermal physics",
            coursePrice = 0m,
            level = 0
        });
        courseResp.EnsureSuccessStatusCode();
        var courseId = (await courseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;

        (await teacherA.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();
        (await student.PostAsJsonAsync("/api/v1/enrollment/buy", new { courseId })).EnsureSuccessStatusCode();

        // 1. Student submits Doubt ticket directed to Teacher A & Course
        var createResp = await student.PostAsJsonAsync("/api/v1/help-requests", new
        {
            requestType = 7, // Doubt
            courseId,
            assignedTeacherId = teacherAId,
            subject = "Second Law Entropy Doubt",
            message = "Why does total entropy increase in an irreversible adiabatic process?"
        });
        createResp.EnsureSuccessStatusCode();
        var createJson = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var ticketId = createJson.GetProperty("ticket").GetProperty("id").GetString()!;
        Assert.Equal(0, createJson.GetProperty("ticket").GetProperty("status").GetInt32()); // Pending

        // 2. Teacher A sees ticket in scoped list & posts a reply -> auto InProgress (1)
        var taList = await teacherA.GetFromJsonAsync<JsonElement>("/api/v1/help-requests");
        Assert.Contains(
            taList.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("id").GetString() == ticketId);

        var replyResp = await teacherA.PostAsJsonAsync($"/api/v1/help-requests/{ticketId}/replies", new
        {
            message = "Because irreversible heat transfer generates positive entropy production."
        });
        replyResp.EnsureSuccessStatusCode();
        var replyJson = await replyResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, replyJson.GetProperty("ticket").GetProperty("status").GetInt32()); // InProgress

        // 3. Student sees reply history AND receives InApp notification with deep-link ActionUrl
        var ticketDetail = await student.GetFromJsonAsync<JsonElement>($"/api/v1/help-requests/{ticketId}");
        Assert.Equal(1, ticketDetail.GetProperty("replies").GetArrayLength());

        var studentNotifsRaw = await student.GetStringAsync("/api/v1/notifications/my-notifications");
        Assert.Contains($"/contact?ticketId={ticketId}", studentNotifsRaw);

        // 4. Unrelated Teacher B is denied access (403 Forbid)
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherB.GetAsync($"/api/v1/help-requests/{ticketId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherB.PostAsJsonAsync($"/api/v1/help-requests/{ticketId}/replies", new
        {
            message = "Unauthorized reply"
        })).StatusCode);

        // 5. SuperAdmin sees ticket globally and resolves it; second complaint ticket can be Rejected
        var saList = await superAdmin.GetFromJsonAsync<JsonElement>("/api/v1/help-requests");
        Assert.Contains(
            saList.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("id").GetString() == ticketId);

        (await superAdmin.PatchAsJsonAsync($"/api/v1/help-requests/{ticketId}/status", new
        {
            status = "Resolved",
            adminNote = "Answered by faculty."
        })).EnsureSuccessStatusCode();

        var resolvedDetail = await student.GetFromJsonAsync<JsonElement>($"/api/v1/help-requests/{ticketId}");
        Assert.Equal(2, resolvedDetail.GetProperty("status").GetInt32()); // Resolved

        var complaintResp = await student.PostAsJsonAsync("/api/v1/contact", new
        {
            requestType = 6, // Complaint
            subject = "Duplicate fee complaint",
            message = "Checking rejected transition."
        });
        complaintResp.EnsureSuccessStatusCode();
        var complaintId = (await complaintResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetProperty("id").GetString()!;

        (await superAdmin.PatchAsJsonAsync($"/api/v1/contact/{complaintId}/status", new
        {
            status = "Rejected",
            adminNote = "No duplicate charge found."
        })).EnsureSuccessStatusCode();

        var rejectedDetail = await student.GetFromJsonAsync<JsonElement>($"/api/v1/help-requests/{complaintId}");
        Assert.Equal(3, rejectedDetail.GetProperty("status").GetInt32()); // Rejected
    }

    [Fact]
    public async Task StudentWeeklyAnalytics_SubjectTopicComparison_DwellTime_And_TeacherAccess_Work()
    {
        var (superAdmin, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.SuperAdmin, "wk_sa");
        var (teacherA, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "wk_ta");
        var (teacherB, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "wk_tb");
        var (student, _, studentId, _) = await CreateAuthenticatedUserAsync(UserRole.Student, "wk_stu");

        // Taxonomy setup
        var catResp = await superAdmin.PostAsJsonAsync("/api/v1/question-categories", new { name = "Science Weekly", description = "Science" });
        catResp.EnsureSuccessStatusCode();
        var catId = (await catResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("category").GetProperty("id").GetString()!;

        var subResp = await superAdmin.PostAsJsonAsync("/api/v1/subjects", new { name = "Optics Physics", categoryId = catId });
        subResp.EnsureSuccessStatusCode();
        var subId = (await subResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subject").GetProperty("id").GetString()!;

        var topResp = await superAdmin.PostAsJsonAsync("/api/v1/topics", new { name = "Snell Refraction", subjectId = subId });
        topResp.EnsureSuccessStatusCode();
        var topId = (await topResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("topic").GetProperty("id").GetString()!;

        var q1Resp = await teacherA.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Snell Law formula?",
            type = 0,
            categoryId = catId,
            subjectId = subId,
            topicId = topId,
            options = new[] { new { id = "a1", text = "n1 sin i = n2 sin r" }, new { id = "a2", text = "n1 cos i = n2 cos r" } },
            correctAnswer = "a1",
            status = 2
        });
        q1Resp.EnsureSuccessStatusCode();
        var q1Id = (await q1Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var q2Resp = await teacherA.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Unit of refractive index?",
            type = 0,
            categoryId = catId,
            subjectId = subId,
            topicId = topId,
            options = new[] { new { id = "b1", text = "Dimensionless" }, new { id = "b2", text = "Dioptre" } },
            correctAnswer = "b1",
            status = 2
        });
        q2Resp.EnsureSuccessStatusCode();
        var q2Id = (await q2Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var serResp = await teacherA.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Weekly Analytics Series",
            description = "Test series",
            price = 0m,
            isPublished = true
        });
        serResp.EnsureSuccessStatusCode();
        var seriesId = (await serResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        var exResp = await teacherA.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/exams", new
        {
            title = "Optics Mock Test Current",
            durationMinutes = 30,
            type = 0,
            status = 3,
            questionIds = new[] { q1Id, q2Id },
            defaultMarksPerQuestion = 4.0,
            defaultNegativeMarksPerQuestion = 1.0,
            totalMarks = 8.0,
            passingMarks = 4.0,
            settings = new { showResultsImmediately = false, enableAutoSubmit = true }
        });
        exResp.EnsureSuccessStatusCode();
        var examId = (await exResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        var startResp = await student.PostAsJsonAsync("/api/v1/attempts", new { examId });
        startResp.EnsureSuccessStatusCode();
        var attemptId = (await startResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("id").GetString()!;

        // Save Q1 right (18s dwell) & Q2 wrong (24s dwell)
        (await student.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{q1Id}", new
        {
            selectedOption = "a1",
            timeSpentSecondsDelta = 18
        })).EnsureSuccessStatusCode();
        (await student.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/responses/{q2Id}", new
        {
            selectedOption = "b2",
            timeSpentSecondsDelta = 24
        })).EnsureSuccessStatusCode();

        (await student.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();

        (await teacherA.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new[]
            {
                new { questionId = q1Id, correctAnswer = "a1", correctOptions = new[] { "a1" } },
                new { questionId = q2Id, correctAnswer = "b1", correctOptions = new[] { "b1" } }
            },
            autoEvaluate = true,
            publishResults = true
        })).EnsureSuccessStatusCode();

        // Seed a prior-week attempt + published result on a dedicated prior exam so AvailableWeeks & CompareWeek compute real deltas
        var prevDate = DateTime.UtcNow.AddDays(-7);
        var prevExamResp = await teacherA.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/exams", new
        {
            title = "Optics Mock Test Last Week",
            durationMinutes = 30,
            type = 0,
            status = 3,
            questionIds = new[] { q1Id, q2Id },
            defaultMarksPerQuestion = 4.0,
            defaultNegativeMarksPerQuestion = 1.0,
            totalMarks = 8.0,
            passingMarks = 4.0,
            settings = new { showResultsImmediately = false, enableAutoSubmit = true }
        });
        prevExamResp.EnsureSuccessStatusCode();
        var prevExamId = (await prevExamResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        var prevAttemptId = Guid.NewGuid().ToString();
        using (var scope = _factory.Services.CreateScope())
        {
            var attemptDb = scope.ServiceProvider.GetRequiredService<ExamAttemptService.Services.MongoDbService>();
            var resultDb = scope.ServiceProvider.GetRequiredService<ResultService.Services.MongoDbService>();

            await attemptDb.ExamAttempts.InsertOneAsync(new ExamAttempt
            {
                Id = prevAttemptId,
                ExamId = prevExamId,
                StudentId = studentId,
                StudentName = "Student Prev",
                Status = AttemptStatus.Evaluated,
                StartedAt = prevDate,
                SubmittedAt = prevDate.AddMinutes(10),
                TimeSpentMinutes = 10,
                QuestionTimeSpentSeconds = new Dictionary<string, int> { [q1Id] = 15, [q2Id] = 20 }
            });

            await resultDb.Results.InsertOneAsync(new ExamResult
            {
                AttemptId = prevAttemptId,
                ExamId = prevExamId,
                UserId = studentId,
                Status = ResultStatus.Published,
                IsAwaitingAnswerKey = false,
                TotalScore = 8.0,
                MaxScore = 8.0,
                PassingScore = 4.0,
                Percentage = 100.0,
                IsPassed = true,
                PublishedAt = prevDate.AddMinutes(11),
                Breakdown = new List<QuestionGrade>
                {
                    new() { QuestionId = q1Id, Attempted = true, IsCorrect = true, Score = 4, MaxScore = 4, SubjectId = subId, TopicId = topId, TimeSpentSeconds = 15 },
                    new() { QuestionId = q2Id, Attempted = true, IsCorrect = true, Score = 4, MaxScore = 4, SubjectId = subId, TopicId = topId, TimeSpentSeconds = 20 }
                }
            });
        }

        // 1. Student Weekly Analytics validates subject, topic, dwell time, revision flags, & comparison delta
        var weekly = await student.GetFromJsonAsync<JsonElement>($"/api/v1/analytics/users/{studentId}/weekly");
        Assert.True(weekly.GetProperty("availableWeeks").GetArrayLength() >= 2);
        Assert.Equal(JsonValueKind.Object, weekly.GetProperty("compareWeek").ValueKind);

        var selectedWeek = weekly.GetProperty("selectedWeek");
        Assert.Equal(50.0, selectedWeek.GetProperty("accuracyPercentage").GetDouble());
        Assert.Equal(-50.0, selectedWeek.GetProperty("accuracyDelta").GetDouble()); // 50% vs 100% last week!

        var opticsSub = selectedWeek.GetProperty("subjectBreakdown").EnumerateArray()
            .FirstOrDefault(s => s.GetProperty("subjectName").GetString() == "Optics Physics");
        Assert.Equal("Optics Physics", opticsSub.GetProperty("subjectName").GetString());
        Assert.Equal(42, opticsSub.GetProperty("timeSpentSeconds").GetInt32());

        Assert.Contains(
            selectedWeek.GetProperty("topicBreakdown").EnumerateArray(),
            t => t.GetProperty("topicName").GetString() == "Snell Refraction");
        Assert.Contains(
            selectedWeek.GetProperty("topicsRequiringRevision").EnumerateArray(),
            t => t.GetProperty("topicName").GetString() == "Snell Refraction");

        // 2. Teacher A (owner) can inspect student's weekly analytics & sees student in staff overview; Teacher B gets 403!
        var taView = await teacherA.GetAsync($"/api/v1/analytics/users/{studentId}/weekly");
        Assert.Equal(HttpStatusCode.OK, taView.StatusCode);

        var tbView = await teacherB.GetAsync($"/api/v1/analytics/users/{studentId}/weekly");
        Assert.Equal(HttpStatusCode.Forbidden, tbView.StatusCode);

        var staffOverview = await teacherA.GetFromJsonAsync<JsonElement>("/api/v1/analytics/staff/students");
        Assert.Contains(
            staffOverview.EnumerateArray(),
            s => s.GetProperty("userId").GetString() == studentId);
    }

    [Fact]
    public async Task RolePortals_SuperAdminConnections_AdminIsolation_And_UserIsActive_Work()
    {
        var (superAdmin, _, superAdminId, _) = await CreateAuthenticatedUserAsync(UserRole.SuperAdmin, "iso_sa");
        var (adminA, _, adminAId, _) = await CreateAuthenticatedUserAsync(UserRole.Admin, "iso_aa");
        var (adminB, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Admin, "iso_ab");
        var (_, _, teacherAId, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "iso_ta");

        // 1. SuperAdmin can hit /connections/my and /connections/request-teacher (previously 403)
        Assert.Equal(HttpStatusCode.OK, (await superAdmin.GetAsync("/api/v1/connections/my")).StatusCode);
        var saInvite = await superAdmin.PostAsJsonAsync("/api/v1/connections/request-teacher", new
        {
            targetUserId = teacherAId,
            note = "SuperAdmin invite check"
        });
        Assert.Equal(HttpStatusCode.OK, saInvite.StatusCode);

        // 2. Admin A creates Course & Series; Admin B CANNOT mutate Admin A's Course or Series (403 Forbid)
        var cResp = await adminA.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Admin A Owned Course",
            description = "Tenant isolated course",
            coursePrice = 0m,
            level = 0
        });
        cResp.EnsureSuccessStatusCode();
        var courseId = (await cResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;

        var sResp = await adminA.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Admin A Owned Series",
            description = "Tenant isolated series",
            price = 0m,
            isPublished = true
        });
        sResp.EnsureSuccessStatusCode();
        var seriesId = (await sResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, (await adminB.PatchAsJsonAsync($"/api/v1/courses/{courseId}", new
        {
            title = "Hijacked Course"
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await adminB.PutAsJsonAsync($"/api/v1/exam-series/{seriesId}", new
        {
            title = "Hijacked Series",
            description = "Hijacked",
            thumbnailUrl = "",
            price = 0m,
            discountPrice = 0m,
            isPublished = true
        })).StatusCode);

        // 3. Admin B CANNOT credit coins to Admin A (403 Forbid)
        Assert.Equal(HttpStatusCode.Forbidden, (await adminB.PostAsJsonAsync("/api/v1/wallet/admin/credit", new
        {
            userId = adminAId,
            amount = 500
        })).StatusCode);

        // 4. Admins cannot create or delete roles (SuperAdmin-only) and cannot assign roles to other Admins/SuperAdmins
        Assert.Equal(HttpStatusCode.Forbidden, (await adminA.PostAsJsonAsync("/api/v1/roles", new
        {
            name = $"Grader_{Guid.NewGuid():N}"[..16],
            description = "Blocked admin role creation"
        })).StatusCode);

        var customRoleResp = await superAdmin.PostAsJsonAsync("/api/v1/roles", new
        {
            name = $"Grader_{Guid.NewGuid():N}"[..16],
            description = "Scoped grader role"
        });
        Assert.Equal(HttpStatusCode.Created, customRoleResp.StatusCode);
        var customRoleId = (await customRoleResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("roleId").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden, (await adminB.PostAsync($"/api/v1/roles/{customRoleId}/users/{adminAId}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await adminA.DeleteAsync($"/api/v1/roles/{customRoleId}")).StatusCode);

        var (saSecret, saPassword) = _mfaSecrets[superAdminId];
        var reauthResp = await superAdmin.PostAsJsonAsync("/api/v1/auth/reauthenticate", new
        {
            password = saPassword,
            code = AuthService.Services.TotpHelper.ComputeCode(saSecret, DateTime.UtcNow)
        });
        reauthResp.EnsureSuccessStatusCode();
        var reauthTok = (await reauthResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reauthToken").GetString()!;
        var delReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/roles/{customRoleId}");
        delReq.Headers.Add("X-Reauth-Token", reauthTok);
        Assert.Equal(HttpStatusCode.OK, (await superAdmin.SendAsync(delReq)).StatusCode);

        // 5. UserDto in paginated /users list exposes real IsActive state when deactivated
        (await superAdmin.PostAsync($"/api/v1/users/{teacherAId}/deactivate", null)).EnsureSuccessStatusCode();
        var detail = await superAdmin.GetFromJsonAsync<JsonElement>($"/api/v1/users/{teacherAId}");
        Assert.False(detail.GetProperty("isActive").GetBoolean());

        var pagedUsers = await superAdmin.GetFromJsonAsync<JsonElement>($"/api/v1/users?searchQuery={Uri.EscapeDataString(teacherAId)}");
        var matchedUser = pagedUsers.GetProperty("data").EnumerateArray().FirstOrDefault(u => u.GetProperty("userId").GetString() == teacherAId);
        Assert.Equal(teacherAId, matchedUser.GetProperty("userId").GetString());
        Assert.False(matchedUser.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task PracticeMultiTopic_HeadingsAndPaged_And_CourseSeriesScope_Work()
    {
        var (adminClient, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Admin, "pr_adm");
        var (studentClient, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Student, "pr_stu");

        // Create 2 Categories, 2 Subjects, 2 Topics with Practice Questions
        var catSci = (await (await adminClient.PostAsJsonAsync("/api/v1/question-categories", new { name = "Science_" + Guid.NewGuid().ToString("N")[..5] }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("category").GetProperty("id").GetString()!;
        var catArt = (await (await adminClient.PostAsJsonAsync("/api/v1/question-categories", new { name = "Arts_" + Guid.NewGuid().ToString("N")[..5] }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("category").GetProperty("id").GetString()!;

        var subPhys = (await (await adminClient.PostAsJsonAsync("/api/v1/subjects", new { name = "Physics", categoryId = catSci }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subject").GetProperty("id").GetString()!;
        var subMath = (await (await adminClient.PostAsJsonAsync("/api/v1/subjects", new { name = "Math", categoryId = catSci }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subject").GetProperty("id").GetString()!;
        var subHist = (await (await adminClient.PostAsJsonAsync("/api/v1/subjects", new { name = "History", categoryId = catArt }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subject").GetProperty("id").GetString()!;

        var topOpt = (await (await adminClient.PostAsJsonAsync("/api/v1/topics", new { name = "Optics", subjectId = subPhys }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("topic").GetProperty("id").GetString()!;
        var topAlg = (await (await adminClient.PostAsJsonAsync("/api/v1/topics", new { name = "Algebra", subjectId = subMath }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("topic").GetProperty("id").GetString()!;
        var topAnc = (await (await adminClient.PostAsJsonAsync("/api/v1/topics", new { name = "Ancient", subjectId = subHist }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("topic").GetProperty("id").GetString()!;

        foreach (var (cid, sid, tid, label) in new[]
        {
            (catSci, subPhys, topOpt, "Optics Q"),
            (catSci, subMath, topAlg, "Algebra Q"),
            (catArt, subHist, topAnc, "History Q"),
        })
        {
            (await adminClient.PostAsJsonAsync("/api/v1/questions", new
            {
                questionText = $"{label} {Guid.NewGuid():N}",
                type = 0,
                categoryId = cid,
                subjectId = sid,
                topicId = tid,
                options = new[] { new { id = "opt1", text = "A" }, new { id = "opt2", text = "B" } },
                correctAnswer = "opt1",
                correctOptions = new[] { "opt1" }
            })).EnsureSuccessStatusCode();
        }

        // 1. Headings endpoint returns lightweight counts and paged returns filtered page only
        var headings = await adminClient.GetFromJsonAsync<JsonElement>("/api/v1/questions/headings");
        Assert.True(headings.GetProperty("totalQuestions").GetInt64() >= 3);
        var paged = await adminClient.GetFromJsonAsync<JsonElement>($"/api/v1/questions/paged?categoryId={catSci}&subjectId={subPhys}&page=1&pageSize=10");
        Assert.True(paged.GetProperty("totalCount").GetInt64() >= 1);

        // 2. Course with assigned Category/Subject scope restricts catalog & practice generation
        var cResp = await adminClient.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Science Scoped Course",
            description = "Practice scoped to Science subjects only",
            coursePrice = 0m,
            level = 0,
            assignedQuestionCategoryIds = new[] { catSci }
        });
        cResp.EnsureSuccessStatusCode();
        var courseId = (await cResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        (await adminClient.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();

        var catResp = await studentClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}/practice/catalog");
        var catSubs = catResp.GetProperty("subjects").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();
        Assert.Contains(subPhys, catSubs);
        Assert.Contains(subMath, catSubs);
        Assert.DoesNotContain(subHist, catSubs);

        // Attempting to start test with unassigned topic/subject returns 400 / empty
        var forbiddenSubStart = await studentClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/practice/start", new
        {
            subjectIds = new[] { subHist },
            topicIds = new[] { topAnc },
            questionCount = 5
        });
        Assert.Equal(HttpStatusCode.BadRequest, forbiddenSubStart.StatusCode);

        // Multi-topic across multiple allowed subjects succeeds
        var multiStart = await studentClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/practice/start", new
        {
            subjectIds = new[] { subPhys, subMath },
            topicIds = new[] { topOpt, topAlg },
            questionCount = 5
        });
        multiStart.EnsureSuccessStatusCode();
        var multiSession = (await multiStart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session");
        Assert.Equal(2, multiSession.GetProperty("totalQuestions").GetInt32());

        // 3. Series Question Scope update restricts series practice catalog
        var sResp = await adminClient.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Arts Scoped Series",
            description = "Scoped series",
            price = 0m,
            isPublished = true,
            assignedQuestionCategoryIds = new[] { catArt },
            assignedQuestionSubjectIds = new[] { subHist }
        });
        sResp.EnsureSuccessStatusCode();
        var seriesId = (await sResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        // Series requires enrollment=true by default unless updated, or let's enroll free / put scope
        (await adminClient.PutAsJsonAsync($"/api/v1/exam-series/{seriesId}/question-scope", new
        {
            categoryIds = new[] { catSci },
            subjectIds = new[] { subPhys }
        })).EnsureSuccessStatusCode();
        var sCatalog = await adminClient.GetFromJsonAsync<JsonElement>($"/api/v1/exam-series/{seriesId}/practice/catalog");
        var sSubs = sCatalog.GetProperty("subjects").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();
        Assert.Contains(subPhys, sSubs);
        Assert.DoesNotContain(subHist, sSubs);

        // 4. File size limits: 200KB for profile image, 500KB for thumbnail
        var validPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00 };
        var over200Kb = new byte[200 * 1024 + 100];
        Array.Copy(validPng, over200Kb, validPng.Length);
        var over500Kb = new byte[500 * 1024 + 100];
        Array.Copy(validPng, over500Kb, validPng.Length);

        using (var form = new MultipartFormDataContent())
        {
            var c = new ByteArrayContent(over200Kb);
            c.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(c, "file", "big_avatar.png");
            Assert.Equal(HttpStatusCode.BadRequest, (await studentClient.PostAsync("/api/v1/Files/upload-profile-image", form)).StatusCode);
        }

        using (var form = new MultipartFormDataContent())
        {
            var c = new ByteArrayContent(over500Kb);
            c.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(c, "file", "big_thumb.png");
            Assert.Equal(HttpStatusCode.BadRequest, (await adminClient.PostAsync("/api/v1/Files/upload-thumbnail", form)).StatusCode);
        }

        // 5. Nested sections in Courses & ExamSeries
        var courseRootSec = (await (await adminClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new
        {
            title = "Root Module"
        })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sectionId").GetString()!;

        var courseSubSec = (await (await adminClient.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new
        {
            title = "Nested Sub-Module",
            parentSectionId = courseRootSec
        })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sectionId").GetString()!;

        var cTree = (await adminClient.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}/tree")).GetProperty("data");
        var rootNode = cTree.GetProperty("sections").EnumerateArray().First(s => s.GetProperty("id").GetString() == courseRootSec);
        Assert.Contains(rootNode.GetProperty("subSections").EnumerateArray(), sub => sub.GetProperty("id").GetString() == courseSubSec);

        // Series nested sections + exam placement inside nested sub-section
        var sRootSec = (await (await adminClient.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/sections", new
        {
            title = "Series Root Section"
        })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("section").GetProperty("id").GetString()!;

        var sSubSec = (await (await adminClient.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/sections", new
        {
            title = "Series Sub-Section",
            parentSectionId = sRootSec
        })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("section").GetProperty("id").GetString()!;

        var nestedExamResp = await adminClient.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/exams", new
        {
            title = "Nested Series Exam",
            durationMinutes = 30,
            totalMarks = 10,
            passingMarks = 4,
            examSeriesSectionId = sSubSec
        });
        nestedExamResp.EnsureSuccessStatusCode();
        var nestedExamId = (await nestedExamResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        var sTree = (await adminClient.GetFromJsonAsync<JsonElement>($"/api/v1/exam-series/{seriesId}/tree")).GetProperty("data");
        var sRootNode = sTree.GetProperty("sections").EnumerateArray().First(s => s.GetProperty("id").GetString() == sRootSec);
        var sSubNode = sRootNode.GetProperty("subSections").EnumerateArray().First(s => s.GetProperty("id").GetString() == sSubSec);
        Assert.Contains(sSubNode.GetProperty("exams").EnumerateArray(), e => e.GetProperty("examId").GetString() == nestedExamId);
    }
}
