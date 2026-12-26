using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AuthService.Models;
using AuthService.Services;
using ClosedXML.Excel;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace ExamPlatform.Tests;

[Collection("MongoIntegration")]
public class EnhancementsIntegrationTests : IClassFixture<ExamApiFactory>
{
    private readonly ExamApiFactory _factory;

    public EnhancementsIntegrationTests(ExamApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<(HttpClient Client, string Token, string UserId, string Email)> CreateAuthenticatedUserAsync(
        UserRole role,
        string prefix,
        string? createdByUserId = null)
    {
        var rawClient = _factory.CreateClient();
        rawClient.Timeout = TimeSpan.FromMinutes(6);
        var unique = Guid.NewGuid().ToString("N")[..10];
        var email = $"{prefix}_{unique}@enhancements.example.com".ToLowerInvariant();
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
            var updateDef = Builders<User>.Update
                .Set(u => u.IsApproved, true)
                .Set(u => u.IsEmailVerified, true)
                .Set(u => u.Role, role)
                .Set(u => u.IsActive, true);
            if (!string.IsNullOrWhiteSpace(createdByUserId))
                updateDef = updateDef.Set(u => u.CreatedByUserId, createdByUserId);

            await mongo.Users.UpdateOneAsync(u => u.Email == email, updateDef);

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
        authed.Timeout = TimeSpan.FromMinutes(6);
        authed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (authed, token, userId, email);
    }

    [Fact]
    public async Task MultilingualExam_PerQuestionSwitching_And_HindiDevanagariResponseSheetPdf_Work()
    {
        var (teacher, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "bilingual_teacher");
        var (student, _, studentId, _) = await CreateAuthenticatedUserAsync(UserRole.Student, "bilingual_student");

        // 1. Set Student Preferred Exam Language = Hindi ("hi") + Roll Number
        var prefResp = await student.PutAsJsonAsync("/api/v1/auth/me/preferences", new
        {
            preferredExamLanguage = "hi",
            rollNumber = "REG-2026-0099",
            timeZoneId = "Asia/Kolkata"
        });
        prefResp.EnsureSuccessStatusCode();

        var mePrefs = await student.GetFromJsonAsync<JsonElement>("/api/v1/auth/me/preferences");
        Assert.Equal("hi", mePrefs.GetProperty("preferredExamLanguage").GetString());
        Assert.Equal("REG-2026-0099", mePrefs.GetProperty("rollNumber").GetString());

        // 2. Create two bilingual questions (Q1 has Hindi translation, Q2 also has Hindi + English)
        var q1Resp = await teacher.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "What is the capital of India?",
            questionTextHi = "भारत की राजधानी क्या है?",
            instructions = "Select the single correct option.",
            instructionsHi = "सही विकल्प चुनें।",
            type = 0,
            options = new[]
            {
                new { id = "o1", text = "New Delhi", textHi = "नई दिल्ली" },
                new { id = "o2", text = "Mumbai", textHi = "मुंबई" }
            },
            correctAnswer = "o1",
            explanation = "New Delhi is the capital of India.",
            explanationHi = "नई दिल्ली भारत की राजधानी है।",
            difficultyId = "easy",
            status = 2
        });
        q1Resp.EnsureSuccessStatusCode();
        var q1Id = (await q1Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var q2Resp = await teacher.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "Which planet is known as the Red Planet?",
            questionTextHi = "किस ग्रह को लाल ग्रह कहा जाता है?",
            instructions = "Choose the best answer.",
            instructionsHi = "सर्वोत्तम उत्तर चुनें।",
            type = 0,
            options = new[]
            {
                new { id = "p1", text = "Mars", textHi = "मंगल" },
                new { id = "p2", text = "Venus", textHi = "शुक्र" }
            },
            correctAnswer = "p1",
            explanation = "Mars appears reddish due to iron oxide.",
            explanationHi = "लौह ऑक्साइड के कारण मंगल लाल दिखाई देता है।",
            difficultyId = "easy",
            status = 2
        });
        q2Resp.EnsureSuccessStatusCode();
        var q2Id = (await q2Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        // 3. Create Exam inside Exam Series & activate
        var serResp = await teacher.PostAsJsonAsync("/api/v1/exam-series", new
        {
            title = "Bilingual Mock Series",
            description = "Hindi + English series",
            price = 0m,
            isPublished = true
        });
        serResp.EnsureSuccessStatusCode();
        var seriesId = (await serResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("seriesId").GetString()!;

        var exResp = await teacher.PostAsJsonAsync($"/api/v1/exam-series/{seriesId}/exams", new
        {
            title = "Bilingual GS Paper",
            durationMinutes = 30,
            type = 0,
            status = 3, // Active
            questionIds = new[] { q1Id, q2Id },
            defaultMarksPerQuestion = 2.0,
            defaultNegativeMarksPerQuestion = 0.5,
            totalMarks = 4.0,
            passingMarks = 1.0,
            settings = new { showResultsImmediately = false, enableAutoSubmit = true }
        });
        exResp.EnsureSuccessStatusCode();
        var examId = (await exResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam").GetProperty("examId").GetString()!;

        // 4. Student starts attempt -> DefaultLanguage = "hi", questions include Hindi + English fields
        var startResp = await student.PostAsJsonAsync("/api/v1/attempts", new { examId });
        startResp.EnsureSuccessStatusCode();
        var startJson = await startResp.Content.ReadFromJsonAsync<JsonElement>();
        var attemptId = startJson.GetProperty("attempt").GetProperty("id").GetString()!;
        Assert.Equal("hi", startJson.GetProperty("attempt").GetProperty("defaultLanguage").GetString());

        var attemptQuestions = await student.GetFromJsonAsync<JsonElement>($"/api/v1/attempts/{attemptId}/questions");
        Assert.Equal(2, attemptQuestions.GetArrayLength());
        var q1View = attemptQuestions.EnumerateArray().First(q => q.GetProperty("id").GetString() == q1Id);
        Assert.Equal("भारत की राजधानी क्या है?", q1View.GetProperty("questionTextHi").GetString());

        // 5. Answer both questions, switch ONLY Q2 to "en", ensure Q1 remains "hi" & answers + question bank remain intact
        (await student.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{q1Id}/answer", new { selectedOption = "o1" })).EnsureSuccessStatusCode();
        (await student.PostAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{q2Id}/answer", new { selectedOption = "p1" })).EnsureSuccessStatusCode();

        var switchResp = await student.PutAsJsonAsync($"/api/v1/attempts/{attemptId}/questions/{q2Id}/language", new { language = "en" });
        switchResp.EnsureSuccessStatusCode();
        var switchJson = await switchResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("en", switchJson.GetProperty("language").GetString());

        var attemptAfterSwitch = await student.GetFromJsonAsync<JsonElement>($"/api/v1/attempts/{attemptId}");
        var langPrefs = attemptAfterSwitch.GetProperty("questionLanguagePreferences");
        Assert.Equal("en", langPrefs.GetProperty(q2Id).GetString());
        Assert.False(langPrefs.TryGetProperty(q1Id, out _));

        // Original Question Bank question must be completely untouched
        var q2Original = await teacher.GetFromJsonAsync<JsonElement>($"/api/v1/questions/{q2Id}");
        Assert.Equal("किस ग्रह को लाल ग्रह कहा जाता है?", q2Original.GetProperty("questionTextHi").GetString());

        (await student.PostAsync($"/api/v1/attempts/{attemptId}/submit", null)).EnsureSuccessStatusCode();

        // 6. Upload Answer Key & evaluate WITHOUT publishing -> student Response Sheet PDF MUST be gated (403)
        (await teacher.PutAsJsonAsync($"/api/v1/exams/{examId}/answer-key", new
        {
            entries = new[]
            {
                new { questionId = q1Id, correctAnswer = "o1", correctOptions = new[] { "o1" } },
                new { questionId = q2Id, correctAnswer = "p1", correctOptions = new[] { "p1" } }
            },
            autoEvaluate = true,
            publishResults = false
        })).EnsureSuccessStatusCode();

        var evalResult = await teacher.GetFromJsonAsync<JsonElement>($"/api/v1/queries/attempts/{attemptId}/result");
        var resultId = evalResult.GetProperty("id").GetString()!;

        var lockedSheetResp = await student.GetAsync($"/api/v1/results/{resultId}/response-sheet/pdf");
        Assert.Equal(HttpStatusCode.Forbidden, lockedSheetResp.StatusCode);

        // 7. Publish Result -> student gets full Response Sheet JSON + official QuestPDF Hindi/English PDF
        (await teacher.PostAsync($"/api/v1/results/{resultId}/publish", null)).EnsureSuccessStatusCode();

        var sheetJson = await student.GetFromJsonAsync<JsonElement>($"/api/v1/results/{resultId}/response-sheet");
        Assert.Equal("REG-2026-0099", sheetJson.GetProperty("rollNumber").GetString());
        var sheetQuestions = sheetJson.GetProperty("questions").EnumerateArray().ToList();
        Assert.Equal("hi", sheetQuestions.First(q => q.GetProperty("questionId").GetString() == q1Id).GetProperty("selectedLanguage").GetString());
        Assert.Equal("en", sheetQuestions.First(q => q.GetProperty("questionId").GetString() == q2Id).GetProperty("selectedLanguage").GetString());

        var pdfResp = await student.GetAsync($"/api/v1/results/{resultId}/response-sheet/pdf?includeExplanations=true");
        pdfResp.EnsureSuccessStatusCode();
        Assert.Equal("application/pdf", pdfResp.Content.Headers.ContentType?.MediaType);
        var pdfBytes = await pdfResp.Content.ReadAsByteArrayAsync();
        Assert.True(pdfBytes.Length > 4000, $"Expected rich PDF response sheet, got {pdfBytes.Length} bytes.");
        var pdfHeader = Encoding.ASCII.GetString(pdfBytes.Take(5).ToArray());
        Assert.Equal("%PDF-", pdfHeader);
    }

    [Fact]
    public async Task QuestionBank_5000Limit_SpreadsheetValidation_XlsxCsv_And_AdminOnlyDelete_Work()
    {
        var (admin, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Admin, "qb_admin");
        var (teacher, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "qb_teacher");

        // Create taxonomy nodes for Admin-delete test
        var catResp = await admin.PostAsJsonAsync("/api/v1/question-categories", new { name = "Physics", description = "Science" });
        catResp.EnsureSuccessStatusCode();
        var catId = (await catResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("category").GetProperty("id").GetString()!;

        var subResp = await admin.PostAsJsonAsync("/api/v1/subjects", new { name = "Optics", categoryId = catId });
        subResp.EnsureSuccessStatusCode();
        var subId = (await subResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subject").GetProperty("id").GetString()!;

        var topResp = await admin.PostAsJsonAsync("/api/v1/topics", new { name = "Refraction", subjectId = subId });
        topResp.EnsureSuccessStatusCode();
        var topId = (await topResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("topic").GetProperty("id").GetString()!;

        // 1. Upload 2,600 CSV rows (exceeds old 2,000 limit; validates 5,000 support)
        var csv = new StringBuilder();
        csv.AppendLine("QuestionText,QuestionTextHi,Type,Option1,Option1Hi,Option2,Option2Hi,CorrectAnswer,Explanation,ExplanationHi,Difficulty");
        var batchTag = Guid.NewGuid().ToString("N")[..6];
        for (int i = 1; i <= 2600; i++)
        {
            csv.AppendLine($"\"Optics Question {batchTag}-{i}\",\"प्रकाशिकी प्रश्न {batchTag}-{i}\",MCQ,\"Alpha\",\"अल्फा\",\"Beta\",\"बीटा\",\"1\",\"Snells law\",\"स्नेल का नियम\",easy");
        }

        using (var form = new MultipartFormDataContent())
        {
            form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv.ToString())), "file", "bulk_2600.csv");
            form.Add(new StringContent(catId), "defaultCategoryId");
            form.Add(new StringContent(subId), "defaultSubjectId");
            form.Add(new StringContent(topId), "defaultTopicId");
            form.Add(new StringContent("false"), "dryRun");
            var importResp = await teacher.PostAsync("/api/v1/questions/import/file", form);
            importResp.EnsureSuccessStatusCode();
            var importJson = await importResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2600, importJson.GetProperty("importedCount").GetInt32());
        }

        // 2. Reject 5,001 rows cleanly
        var tooBigCsv = new StringBuilder();
        tooBigCsv.AppendLine("QuestionText,Type,Option1,Option2,CorrectAnswer");
        for (int i = 1; i <= 5001; i++)
        {
            tooBigCsv.AppendLine($"\"Overflow {i}\",MCQ,\"A\",\"B\",\"1\"");
        }
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(tooBigCsv.ToString())), "file", "bulk_5001.csv");
            var rejectResp = await teacher.PostAsync("/api/v1/questions/import/file", form);
            Assert.Equal(HttpStatusCode.BadRequest, rejectResp.StatusCode);
        }

        // 3. Test real Excel (.xlsx) validation + duplicate + error report download + import
        byte[] xlsxBytes;
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Questions");
            var headers = new[] { "QuestionText", "QuestionTextHi", "Type", "Option1", "Option1Hi", "Option2", "Option2Hi", "CorrectAnswer" };
            for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];

            // Valid row (missing translation check ok -> valid)
            ws.Cell(2, 1).Value = $"Excel Valid Q1 {batchTag}";
            ws.Cell(2, 2).Value = $"एक्सेल प्रश्न {batchTag}";
            ws.Cell(2, 3).Value = "MCQ";
            ws.Cell(2, 4).Value = "One";
            ws.Cell(2, 5).Value = "एक";
            ws.Cell(2, 6).Value = "Two";
            ws.Cell(2, 7).Value = "दो";
            ws.Cell(2, 8).Value = "1";

            // Invalid row (missing options)
            ws.Cell(3, 1).Value = "Broken Row No Options";
            ws.Cell(3, 3).Value = "MCQ";
            ws.Cell(3, 8).Value = "1";

            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            xlsxBytes = ms.ToArray();
        }

        string? validateJobId = null;
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new ByteArrayContent(xlsxBytes), "file", "bilingual.xlsx");
            form.Add(new StringContent("true"), "skipInvalidRows");
            var valResp = await teacher.PostAsync("/api/v1/questions/import/validate", form);
            valResp.EnsureSuccessStatusCode();
            var valJson = await valResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2, valJson.GetProperty("totalDetected").GetInt32());
            Assert.Equal(1, valJson.GetProperty("validCount").GetInt32());
            Assert.Equal(1, valJson.GetProperty("failedCount").GetInt32());
            validateJobId = valJson.GetProperty("jobId").GetString();
        }
        Assert.False(string.IsNullOrWhiteSpace(validateJobId));
        var errReportResp = await teacher.GetAsync($"/api/v1/questions/import/jobs/{validateJobId}/error-report");
        errReportResp.EnsureSuccessStatusCode();
        var errCsv = await errReportResp.Content.ReadAsStringAsync();
        Assert.Contains("RowNumber", errCsv);

        // 4. Teacher is STRICTLY FORBIDDEN (403) from deleting or bulk-deleting questions
        var previewByTeacher = await teacher.PostAsJsonAsync("/api/v1/questions/admin-delete/preview", new { subjectId = subId });
        Assert.Equal(HttpStatusCode.Forbidden, previewByTeacher.StatusCode);
        var execByTeacher = await teacher.PostAsJsonAsync("/api/v1/questions/admin-delete/execute", new { subjectId = subId, confirmDeletion = true });
        Assert.Equal(HttpStatusCode.Forbidden, execByTeacher.StatusCode);

        // 5. Admin previews by Topic, sees 2600 affected, executes soft-archive deletion
        var preview = await admin.PostAsJsonAsync("/api/v1/questions/admin-delete/preview", new { topicId = topId });
        preview.EnsureSuccessStatusCode();
        var previewJson = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2600, previewJson.GetProperty("totalAffected").GetInt32());

        var execute = await admin.PostAsJsonAsync("/api/v1/questions/admin-delete/execute", new { topicId = topId, confirmDeletion = true, reason = "Syllabus cleanup" });
        execute.EnsureSuccessStatusCode();
        var execJson = await execute.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2600, execJson.GetProperty("softArchivedCount").GetInt32());

        // Active bank list should show 0 remaining questions under that Topic
        var afterPreview = await admin.PostAsJsonAsync("/api/v1/questions/admin-delete/preview", new { topicId = topId });
        var afterJson = await afterPreview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, afterJson.GetProperty("totalAffected").GetInt32());
    }

    [Fact]
    public async Task StudyTracker_BrokenStreakReset_SeparatePointBuckets_And_GamificationBadgesLevels_Work()
    {
        var (admin, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Admin, "gam_admin");
        var (student, _, studentId, _) = await CreateAuthenticatedUserAsync(UserRole.Student, "gam_student");

        // 1. Server-only activity events must be rejected from client endpoint
        var spoofResp = await student.PostAsJsonAsync("/api/v1/study/events/record", new { eventType = "ExamPassed" });
        Assert.Equal(HttpStatusCode.BadRequest, spoofResp.StatusCode);

        // 2. Broken streak auto-reset in student timezone (LastQualifiedLocalDate = 2 days ago)
        using (var scope = _factory.Services.CreateScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PlatformRelationalDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync();
            var prof = await db.StudentStudyProfiles.FirstOrDefaultAsync(p => p.UserId == studentId);
            if (prof == null)
            {
                prof = new SqlStudentStudyProfile
                {
                    UserId = studentId,
                    TimeZoneId = "UTC",
                    CurrentStreak = 5,
                    LongestStreak = 5,
                    TotalActiveDays = 5,
                    LastQualifiedLocalDate = DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd")
                };
                db.StudentStudyProfiles.Add(prof);
            }
            else
            {
                prof.CurrentStreak = 5;
                prof.LongestStreak = 5;
                prof.LastQualifiedLocalDate = DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd");
            }
            await db.SaveChangesAsync();
        }

        var dashboardAfterMissedDay = await student.GetFromJsonAsync<JsonElement>("/api/v1/study/dashboard?days=30");
        var dashProfile = dashboardAfterMissedDay.GetProperty("data").GetProperty("profile");
        Assert.Equal(0, dashProfile.GetProperty("currentStreak").GetInt32());
        Assert.Equal(5, dashProfile.GetProperty("longestStreak").GetInt32());

        // 3. Record 1 valid learning activity (unlocks FIRST_STEP badge) + Separate point buckets & Level Promotion + Non-Inactivity Demotion
        var validActivityResp = await student.PostAsJsonAsync("/api/v1/study/events/record", new
        {
            eventType = "StudyMaterialOpened",
            courseId = "CRS-DEMO",
            itemId = "MAT-1",
            title = "Formula Handbook"
        });
        validActivityResp.EnsureSuccessStatusCode();

        var grantContent = await admin.PostAsJsonAsync($"/api/v1/gamification/users/{studentId}/adjust-points", new
        {
            pointsDelta = 120,
            category = "ContentEngagement",
            reason = "Completed foundational reading challenge"
        });
        grantContent.EnsureSuccessStatusCode();

        var grantTest = await admin.PostAsJsonAsync($"/api/v1/gamification/users/{studentId}/adjust-points", new
        {
            pointsDelta = 280,
            category = "TestPerformance",
            reason = "Outstanding mock series accuracy"
        });
        grantTest.EnsureSuccessStatusCode();

        var gamSummary = await student.GetFromJsonAsync<JsonElement>("/api/v1/gamification/summary");
        var data = gamSummary.GetProperty("data");
        var pointsObj = data.GetProperty("points");
        var levelObj = data.GetProperty("level");
        Assert.True(pointsObj.GetProperty("contentEngagementPoints").GetInt64() >= 120);
        Assert.Equal(280, pointsObj.GetProperty("testPerformancePoints").GetInt64());
        Assert.True(pointsObj.GetProperty("totalPoints").GetInt64() >= 400);
        Assert.NotEqual("BEGINNER", levelObj.GetProperty("currentLevelKey").GetString());

        // Enable configured non-inactivity demotion and trigger point adjustment downward
        (await admin.PutAsJsonAsync("/api/v1/gamification/settings", new
        {
            enableDemotion = true,
            demotionFloorLevelKey = "BEGINNER",
            preserveBadgesOnDemotion = true,
            contentMinutesPerPointBlock = 10,
            pointsPerContentBlock = 5,
            examScorePointMultiplier = 0.5,
            minPracticeScorePercentageForPoints = 30
        })).EnsureSuccessStatusCode();

        (await admin.PostAsJsonAsync($"/api/v1/gamification/users/{studentId}/adjust-points", new
        {
            pointsDelta = -280,
            category = "TestPerformance",
            reason = "Penalty reversal for voided test"
        })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/v1/gamification/users/{studentId}/adjust-points", new
        {
            pointsDelta = -115,
            category = "ContentEngagement",
            reason = "Content credit clawback"
        })).EnsureSuccessStatusCode();

        var gamAfterDemote = await student.GetFromJsonAsync<JsonElement>("/api/v1/gamification/summary");
        var demoteHistory = gamAfterDemote.GetProperty("data").GetProperty("levelHistory").EnumerateArray().ToList();
        Assert.Contains(demoteHistory, h => h.GetProperty("direction").GetString() == "Demoted");
    }

    [Fact]
    public async Task CourseHierarchy_ChapterUnitTests_CourseToExamRemoved_And_TeacherCollaboration_Work()
    {
        var (admin1, _, admin1Id, _) = await CreateAuthenticatedUserAsync(UserRole.Admin, "collab_admin1");
        var (teacherOwned, _, teacherOwnedId, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "collab_t1", createdByUserId: admin1Id);
        var (teacherConnected, _, teacherConnId, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "collab_tconn");
        var (teacherUnrelated, _, teacherUnrelId, _) = await CreateAuthenticatedUserAsync(UserRole.Teacher, "collab_unrel");
        var (student, _, _, _) = await CreateAuthenticatedUserAsync(UserRole.Student, "collab_student");

        // Connect teacherConnected <-> admin1 in Relational DB
        using (var scope = _factory.Services.CreateScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PlatformRelationalDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync();
            db.TeacherAdminConnections.Add(new SqlTeacherAdminConnection
            {
                TeacherUserId = teacherConnId,
                AdminUserId = admin1Id,
                InitiatedBy = "Admin",
                Status = "Accepted",
                ActivePairGuard = $"{teacherConnId}::{admin1Id}",
                RespondedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // 1. Admin1 sees ONLY teacherOwned & teacherConnected in /eligible-teachers
        var eligResp = await admin1.GetFromJsonAsync<JsonElement>("/api/v1/courses/eligible-teachers");
        var eligIds = eligResp.GetProperty("data").EnumerateArray().Select(t => t.GetProperty("userId").GetString()!).ToList();
        Assert.Contains(teacherOwnedId, eligIds);
        Assert.Contains(teacherConnId, eligIds);
        Assert.DoesNotContain(teacherUnrelId, eligIds);

        // Assigning unrelated teacher at creation fails with 403 Forbidden
        var badCourseResp = await admin1.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Blocked Course",
            description = "Test",
            coursePrice = 0m,
            assignedTeacherIds = new[] { teacherUnrelId }
        });
        Assert.Equal(HttpStatusCode.Forbidden, badCourseResp.StatusCode);

        // Create Course assigning teacherOwned (can manage chapters & assessments, CANNOT edit settings)
        var courseResp = await admin1.PostAsJsonAsync("/api/v1/courses", new
        {
            title = "Explorer Architecture Course",
            description = "Sections -> Chapters -> Contents",
            coursePrice = 0m,
            teacherAssignments = new[]
            {
                new
                {
                    teacherUserId = teacherOwnedId,
                    canManageSections = false,
                    canManageChapters = true,
                    canManageContent = true,
                    canManageAssessments = true,
                    canEditSettings = false
                }
            }
        });
        courseResp.EnsureSuccessStatusCode();
        var courseId = (await courseResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("courseId").GetString()!;
        (await admin1.PostAsync($"/api/v1/courses/{courseId}/publish", null)).EnsureSuccessStatusCode();

        // TeacherOwned CANNOT edit settings (403)
        Assert.Equal(HttpStatusCode.Forbidden, (await teacherOwned.PatchAsJsonAsync($"/api/v1/courses/{courseId}", new { title = "Hacked" })).StatusCode);

        // Verify Teacher History recorded
        var histResp = await admin1.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}/teachers/history");
        Assert.True(histResp.GetProperty("data").GetArrayLength() >= 1);

        // 2. Sections -> Chapters -> Contents + Move & Reorder
        var s1Id = (await (await admin1.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new { title = "Module 1" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sectionId").GetString()!;
        var s2Id = (await (await admin1.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections", new { title = "Module 2" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sectionId").GetString()!;

        var c1Resp = await teacherOwned.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{s1Id}/chapters", new { title = "Kinematics Intro", description = "Vectors" });
        c1Resp.EnsureSuccessStatusCode();
        var c1Id = (await c1Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("chapter").GetProperty("id").GetString()!;

        var c2Resp = await teacherOwned.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{s1Id}/chapters", new { title = "Newton Laws" });
        c2Resp.EnsureSuccessStatusCode();
        var c2Id = (await c2Resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("chapter").GetProperty("id").GetString()!;

        // Add YouTube Video & StudyNotes inside Chapter 1
        var vidResp = await teacherOwned.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{s1Id}/chapters/{c1Id}/contents", new
        {
            title = "Vectors Lecture",
            type = 0, // Video
            contentUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            durationSeconds = 300,
            isFreePreview = true
        });
        vidResp.EnsureSuccessStatusCode();
        var vidId = (await vidResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("item").GetProperty("id").GetString()!;

        // Move content vidId from c1 -> c2
        (await teacherOwned.PostAsJsonAsync($"/api/v1/courses/{courseId}/contents/{vidId}/move", new
        {
            targetSectionId = s1Id,
            targetChapterId = c2Id,
            targetOrderIndex = 0
        })).EnsureSuccessStatusCode();

        // 3. Create bilingual Question & Chapter UnitTest inside Chapter 2
        var qbResp = await teacherOwned.PostAsJsonAsync("/api/v1/questions", new
        {
            questionText = "SI unit of force?",
            questionTextHi = "बल की SI इकाई क्या है?",
            type = 0,
            options = new[]
            {
                new { id = "n1", text = "Newton", textHi = "न्यूटन" },
                new { id = "n2", text = "Joule", textHi = "जूल" }
            },
            correctAnswer = "n1",
            explanation = "F = m*a -> Newton",
            explanationHi = "बल की इकाई न्यूटन है",
            difficultyId = "easy",
            status = 2
        });
        qbResp.EnsureSuccessStatusCode();
        var qbId = (await qbResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("question").GetProperty("id").GetString()!;

        var unitTestResp = await teacherOwned.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{s1Id}/chapters/{c2Id}/assessments", new
        {
            title = "Laws of Motion Unit Test",
            description = "Chapter 2 Quiz",
            assessmentType = "UnitTest",
            questionIds = new[] { qbId },
            durationMinutes = 15,
            marksPerQuestion = 4.0,
            negativeMarksPerQuestion = 1.0,
            passingMarks = 2.0,
            isPublished = true
        });
        unitTestResp.EnsureSuccessStatusCode();
        var assessmentId = (await unitTestResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("assessment").GetProperty("assessmentId").GetString()!;

        // Tree reflects hierarchy accurately
        var treeJson = await student.GetFromJsonAsync<JsonElement>($"/api/v1/courses/{courseId}/tree");
        Assert.Equal(2, treeJson.GetProperty("data").GetProperty("sections").GetArrayLength());

        // 4. Student starts Chapter UnitTest, switches Q to Hindi, submits
        var startUnit = await student.PostAsJsonAsync($"/api/v1/courses/{courseId}/assessments/{assessmentId}/start", new { language = "en" });
        startUnit.EnsureSuccessStatusCode();
        var attemptId = (await startUnit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt").GetProperty("attemptId").GetString()!;

        var langSwitch = await student.PutAsJsonAsync($"/api/v1/courses/{courseId}/assessments/{assessmentId}/attempts/{attemptId}/questions/{qbId}/language", new { language = "hi" });
        langSwitch.EnsureSuccessStatusCode();

        var subUnit = await student.PostAsJsonAsync($"/api/v1/courses/{courseId}/assessments/{assessmentId}/attempts/{attemptId}/submit", new
        {
            answers = new[] { new { questionId = qbId, selectedOption = "n1" } }
        });
        subUnit.EnsureSuccessStatusCode();
        var graded = (await subUnit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attempt");
        Assert.True(graded.GetProperty("passed").GetBoolean());
        Assert.Equal(4.0, graded.GetProperty("score").GetDouble());

        // 5. Course-to-Exam linking deprecated -> 410 Gone
        var ex = await teacherOwned.PostAsJsonAsync("/api/v1/exams", new
        {
            courseId,
            title = "Standalone Exam",
            durationMinutes = 20,
            type = 0,
            totalMarks = 5,
            passingMarks = 2
        });
        ex.EnsureSuccessStatusCode();
        var examJson = (await ex.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exam");
        Assert.Equal(string.Empty, examJson.GetProperty("courseId").GetString());
        var exId = examJson.GetProperty("examId").GetString()!;
        Assert.Equal(HttpStatusCode.Gone, (await teacherOwned.PostAsJsonAsync($"/api/v1/exams/{exId}/course", new { courseId })).StatusCode);

        // Move chapter c2 to section 2
        (await teacherOwned.PostAsJsonAsync($"/api/v1/courses/{courseId}/sections/{s1Id}/chapters/{c2Id}/move", new
        {
            targetSectionId = s2Id,
            targetOrderIndex = 0
        })).EnsureSuccessStatusCode();
    }
}
