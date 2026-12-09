using System.Text;
using AnalyticsService.Services;
using AuthService.Domain;
using AuthService.Services;
using CourseService.Domain;
using CourseService.Models.V1;
using EnrollmentService.Services;
using ExamAttemptService.Domain;
using ExamAttemptService.Models;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Security;
using ExamService.Domain;
using ExamService.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ProctoringService.Domain;
using ProctoringService.Models;
using ProctoringService.Services;
using QuestionBankService.Domain;
using QuestionBankService.Models;
using QuestionBankService.Services;
using ResultService.Domain;
using ResultService.Models;
using ResultService.Services;
using StorageService.Services;
using WalletService.Domain;
using WalletService.Models;
using WalletService.Services;

namespace ExamPlatform.Tests;

public class UnitTests
{
    [Fact]
    public void TotpHelper_Rfc4648And6238_RoundTripsAndVerifiesValidCode()
    {
        // RFC 4648 known test vector: "12345678901234567890" -> "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"
        var raw = Encoding.ASCII.GetBytes("12345678901234567890");
        var base32 = TotpHelper.ToBase32(raw);
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", base32);
        Assert.Equal(raw, TotpHelper.FromBase32(base32));

        // RFC 6238 Appendix B test vector at t = 59s -> TOTP-SHA1 = 287082 (last 6 of 8 digits "94287082")
        var t59 = DateTimeOffset.FromUnixTimeSeconds(59).UtcDateTime;
        var code = TotpHelper.ComputeCode(base32, t59);
        Assert.Equal("287082", code);
        Assert.True(TotpHelper.VerifyCode(base32, code, t59));
        Assert.False(TotpHelper.VerifyCode(base32, "000000", t59));
        Assert.False(TotpHelper.VerifyCode(base32, "123456", DateTime.UtcNow));
    }

    [Fact]
    public void TotpHelper_GeneratesValidBase32SecretsAndHandlesDriftWindow()
    {
        var secret = TotpHelper.GenerateBase32Secret(20);
        Assert.Equal(32, secret.Length);

        var now = DateTime.UtcNow;
        var prevWindowCode = TotpHelper.ComputeCode(secret, now.AddSeconds(-30));
        Assert.True(TotpHelper.VerifyCode(secret, prevWindowCode, now, allowedDriftWindows: 1));
    }

    [Fact]
    public void EvaluationService_ScoresObjectiveAndManualAndNegativeMarkingAccurately()
    {
        // Correct MCQ
        var mcqCorrect = EvaluationService.EvaluateQuestion(new EvaluationQuestionInput
        {
            QuestionId = "q1",
            QuestionType = "MCQ",
            Marks = 4,
            CorrectAnswer = "opt-a",
            SelectedOption = "OPT-A"
        }, examNegativeMarking: true, examNegativePercentage: 0.25);

        Assert.True(mcqCorrect.IsCorrect);
        Assert.False(mcqCorrect.NeedsManualGrading);
        Assert.Equal(4.0, mcqCorrect.Score);

        // Wrong MCQ with exam negative marking percentage (25% of 4 = -1.0)
        var mcqWrong = EvaluationService.EvaluateQuestion(new EvaluationQuestionInput
        {
            QuestionId = "q2",
            QuestionType = "MCQ",
            Marks = 4,
            CorrectAnswer = "opt-a",
            SelectedOption = "opt-b"
        }, examNegativeMarking: true, examNegativePercentage: 0.25);

        Assert.False(mcqWrong.IsCorrect);
        Assert.Equal(-1.0, mcqWrong.Score);

        // Unattempted MCQ should NOT lose negative marks
        var mcqSkipped = EvaluationService.EvaluateQuestion(new EvaluationQuestionInput
        {
            QuestionId = "q3",
            QuestionType = "MCQ",
            Marks = 4,
            CorrectAnswer = "opt-a"
        }, examNegativeMarking: true, examNegativePercentage: 0.25);

        Assert.False(mcqSkipped.IsCorrect);
        Assert.Equal(0.0, mcqSkipped.Score);

        // MultipleCorrect set match
        var multi = EvaluationService.EvaluateQuestion(new EvaluationQuestionInput
        {
            QuestionId = "q4",
            QuestionType = "MultipleCorrect",
            Marks = 5,
            CorrectOptions = new List<string> { "o1", "o3" },
            SelectedOptions = new List<string> { "O3", "o1" }
        }, examNegativeMarking: false, examNegativePercentage: 0);

        Assert.True(multi.IsCorrect);
        Assert.Equal(5.0, multi.Score);

        // Subjective flagged for manual grading
        var subj = EvaluationService.EvaluateQuestion(new EvaluationQuestionInput
        {
            QuestionId = "q5",
            QuestionType = "Subjective",
            Marks = 10,
            TextAnswer = "Essay response"
        }, examNegativeMarking: false, examNegativePercentage: 0);

        Assert.True(subj.NeedsManualGrading);
        Assert.Equal(0.0, subj.Score);
    }

    [Fact]
    public void ProctoringRiskScore_AccountsForViolationsAndCapsAt100()
    {
        var session = new ProctoringSession
        {
            TabSwitchCount = 3,           // 6
            MultipleFacesDetected = 2,    // 20
            NoFaceDetectedCount = 1,      // 3
            Violations = new List<Violation>
            {
                new() { Severity = ViolationSeverity.Critical }, // 20
                new() { Severity = ViolationSeverity.High },     // 10
                new() { Severity = ViolationSeverity.Medium }    // 5
            }
        };

        var score = ProctoringManagementService.CalculateRiskScore(session);
        Assert.Equal(64.0, score);
        Assert.Equal(RiskLevel.High, ProctoringManagementService.GetRiskLevel(score));

        session.Violations.Add(new Violation { Severity = ViolationSeverity.Critical });
        session.Violations.Add(new Violation { Severity = ViolationSeverity.Critical });
        var capped = ProctoringManagementService.CalculateRiskScore(session);
        Assert.Equal(100.0, capped);
        Assert.Equal(RiskLevel.Critical, ProctoringManagementService.GetRiskLevel(capped));
    }

    [Fact]
    public void PdfHelpers_GenerateValidSpecCompliantPdfHeaderAndEof()
    {
        var certPdf = PdfDocumentHelper.BuildDocument("Certificate (Test)", new[] { "Line 1 \\ (test)", "Score: 95%" });
        var certText = Encoding.ASCII.GetString(certPdf);
        Assert.StartsWith("%PDF-1.4", certText);
        Assert.Contains("%%EOF", certText);
        Assert.Contains("xref", certText);

        var analyticsPdf = AnalyticsPdfHelper.BuildReportPdf("Analytics Report", new[] { "Users: 10" });
        var analyticsText = Encoding.ASCII.GetString(analyticsPdf);
        Assert.StartsWith("%PDF-1.4", analyticsText);
        Assert.Contains("%%EOF", analyticsText);

        var longLines = Enumerable.Range(1, 95).Select(i => $"Row {i:D3}: Metric summary value = {i * 10}");
        var multiPagePdf = AnalyticsPdfHelper.BuildReportPdf("Multi-Page Analytics Export", longLines);
        var multiPageText = Encoding.ASCII.GetString(multiPagePdf);
        Assert.StartsWith("%PDF-1.4", multiPageText);
        Assert.Contains("/Count 3", multiPageText);
        Assert.Contains("/Type /Page", multiPageText);
        Assert.Contains("%%EOF", multiPageText);
    }

    [Fact]
    public void YouTubeUrlHelper_ValidatesAndNormalizesOnlyYouTubeUrls()
    {
        Assert.True(ExamPlatform.BuildingBlocks.Security.YouTubeUrlHelper.TryBuildEmbedUrl(
            "https://www.youtube.com/watch?v=dQw4w9WgXcQ&feature=youtu.be",
            out var watchEmbed));
        Assert.Equal("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0&modestbranding=1", watchEmbed);

        Assert.True(ExamPlatform.BuildingBlocks.Security.YouTubeUrlHelper.TryNormalizeWatchUrl(
            "https://youtu.be/dQw4w9WgXcQ?si=abc123",
            out var canonicalWatch));
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", canonicalWatch);

        Assert.True(ExamPlatform.BuildingBlocks.Security.YouTubeUrlHelper.TryExtractVideoId(
            "https://youtube.com/shorts/abcdefghijk",
            out var shortsId));
        Assert.Equal("abcdefghijk", shortsId);

        Assert.False(ExamPlatform.BuildingBlocks.Security.YouTubeUrlHelper.TryExtractVideoId(
            "/api/v1/files/download/course-videos/sample.mp4",
            out _));
        Assert.False(ExamPlatform.BuildingBlocks.Security.YouTubeUrlHelper.TryExtractVideoId(
            "https://vimeo.com/123456789",
            out _));
        Assert.False(ExamPlatform.BuildingBlocks.Security.YouTubeUrlHelper.TryExtractVideoId(
            "javascript:alert(1)",
            out _));

        Assert.Throws<ArgumentException>(() =>
            ExamPlatform.BuildingBlocks.Security.YouTubeUrlHelper.RequireValidWatchUrl("https://evil.com/video.mp4"));
    }

    [Fact]
    public void QuestionService_ParseCsvRecords_HandlesBomEscapedQuotesAndMultilineFields()
    {
        const string csv = "\uFEFFQuestionText,Type,CodeSnippet\r\n" +
                           "\"What is \"\"Big-O\"\", really?\",CodeEvaluation,\"int f() {\n  return 1, 2;\n}\"\r\n\r\n" +
                           "Simple Q,Subjective,";

        var rows = QuestionService.ParseCsvRecords(csv);
        Assert.Equal(3, rows.Count);
        Assert.Equal("QuestionText", rows[0][0]);
        Assert.Equal("What is \"Big-O\", really?", rows[1][0]);
        Assert.Equal("CodeEvaluation", rows[1][1]);
        Assert.Equal("int f() {\n  return 1, 2;\n}", rows[1][2]);
        Assert.Equal("Simple Q", rows[2][0]);

        Assert.Throws<InvalidOperationException>(() =>
            QuestionService.ParseCsvRecords("QuestionText\n\"unterminated"));
    }

    [Fact]
    public void QuestionService_GenerateCsvTemplate_IsParseableAndContainsAllSamples()
    {
        var (bytes, contentType, fileName) = QuestionService.GenerateCsvTemplate();
        Assert.Contains("text/csv", contentType);
        Assert.Equal("questions_import_template.csv", fileName);

        var text = Encoding.UTF8.GetString(bytes);
        var records = QuestionService.ParseCsvRecords(text);
        Assert.True(records.Count >= 6); // Header + 5 sample question types
        Assert.Equal("QuestionText", records[0][0]);
        Assert.Contains("Category", records[0]);
        Assert.Contains("Subject", records[0]);
        Assert.Contains("Topic", records[0]);
        Assert.DoesNotContain("Tags", records[0]);
        Assert.Contains(records.Skip(1), r => r[1] == "MCQ");
        Assert.Contains(records.Skip(1), r => r[1] == "MultipleCorrect");
        Assert.Contains(records.Skip(1), r => r[1] == "TrueFalse");
    }

    [Fact]
    public void MediaTicketService_SignsAndVerifiesTicketsPerFileAndExpiry()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = "SuperSecretUnitTestKey_1234567890!" })
            .Build();

        var service = new MediaTicketService(config);
        var rawUrl = "/api/v1/files/download/course-videos/lecture1.mp4";
        var signed = service.CreateSignedStreamUrl(rawUrl, "user-42", TimeSpan.FromMinutes(10));

        Assert.Contains("?ticket=", signed);
        var ticket = Uri.UnescapeDataString(signed.Split("?ticket=")[1]);

        Assert.True(service.ValidateTicket(ticket, "course-videos", "lecture1.mp4", out var userId));
        Assert.Equal("user-42", userId);

        // Cannot reuse ticket on a different folder or file
        Assert.False(service.ValidateTicket(ticket, "course-materials", "lecture1.mp4", out _));
        Assert.False(service.ValidateTicket(ticket, "course-videos", "other.mp4", out _));
        Assert.False(service.ValidateTicket(ticket + "tamper", "course-videos", "lecture1.mp4", out _));

        // Expired ticket must be rejected
        var expired = service.CreateSignedStreamUrl(rawUrl, "user-42", TimeSpan.FromSeconds(-5));
        var expiredTicket = Uri.UnescapeDataString(expired.Split("?ticket=")[1]);
        Assert.False(service.ValidateTicket(expiredTicket, "course-videos", "lecture1.mp4", out _));
    }

    [Fact]
    public void QuestionService_GenerateExamSectionCsvTemplate_ContainsSectionColumnAndSamples()
    {
        var (bytes, contentType, fileName) = QuestionService.GenerateExamSectionCsvTemplate();
        Assert.Equal("text/csv; charset=utf-8", contentType);
        Assert.Equal("exam_section_questions_template.csv", fileName);
        Assert.True(bytes.Length > 3);

        var text = Encoding.UTF8.GetString(bytes);
        var records = QuestionService.ParseCsvRecords(text);
        Assert.True(records.Count >= 5); // Header + 4 section sample rows
        Assert.Equal("Section", records[0][0]);
        Assert.Equal("QuestionText", records[0][1]);
        Assert.DoesNotContain("Tags", records[0]);
        Assert.Contains(records.Skip(1), r => r[0] == "Section A - Core Concepts" && r[2] == "MCQ");
        Assert.Contains(records.Skip(1), r => r[0] == "Section A - Core Concepts" && r[2] == "MultipleCorrect");
        Assert.Contains(records.Skip(1), r => r[0] == "Section B - Aptitude & Code" && r[2] == "TrueFalse");
        Assert.Contains(records.Skip(1), r => r[0] == "Section B - Aptitude & Code" && r[2] == "CodeEvaluation");
    }

    [Fact]
    public void WalletAndPricing_ReferralRewardIs100_AndEffectivePriceHonorsValidDiscounts()
    {
        Assert.Equal(100m, WalletManager.ReferralRewardCoins);

        var freeSeries = new PurchaseableSeriesInfo { Price = 0m, DiscountPrice = 0m };
        Assert.Equal(0m, freeSeries.EffectivePrice);

        var seriesInfo = new PurchaseableSeriesInfo { Price = 200m, DiscountPrice = 140m };
        Assert.Equal(140m, seriesInfo.EffectivePrice);

        var invalidHigherDiscount = new PurchaseableSeriesInfo { Price = 80m, DiscountPrice = 120m };
        Assert.Equal(80m, invalidHigherDiscount.EffectivePrice);
    }

    [Fact]
    public void Phase2_IdentityDomainRules_EnforceRoleReservationsAndMfaTokens()
    {
        Assert.True(IdentityDomainRules.IsReservedSystemRoleName("Admin"));
        Assert.True(IdentityDomainRules.IsReservedSystemRoleName(" superadmin "));
        Assert.False(IdentityDomainRules.IsReservedSystemRoleName("TeachingAssistant"));
        Assert.Equal("user@example.com", IdentityDomainRules.NormalizeIdentifier("  USER@Example.COM "));

        const string signingKey = "Phase2SuperSecretJwtSigningKey_123456!";
        var token = IdentityDomainRules.CreateMfaChallengeToken("123456789", signingKey);
        Assert.True(IdentityDomainRules.ValidateMfaChallengeToken(token, "123456789", signingKey));
        Assert.False(IdentityDomainRules.ValidateMfaChallengeToken(token, "999999999", signingKey));
        Assert.False(IdentityDomainRules.ValidateMfaChallengeToken(token + "x", "123456789", signingKey));

        var expired = IdentityDomainRules.CreateMfaChallengeToken("123456789", signingKey, TimeSpan.FromSeconds(-10));
        Assert.False(IdentityDomainRules.ValidateMfaChallengeToken(expired, "123456789", signingKey));

        var secret = TotpHelper.GenerateBase32Secret(20);
        var now = DateTime.UtcNow;
        var code = TotpHelper.ComputeCode(secret, now);
        Assert.True(TotpHelper.VerifyCodeWithStep(secret, code, out long step, now));
        Assert.True(step > 0);
    }

    [Fact]
    public void Phase2_ExamAndQuestionDomainRules_ValidateSanitizationVersionsAndBoundedCsv()
    {
        var rawHtml = "<p>Read carefully</p><script>alert(1)</script><img src=x onerror=\"alert(2)\" /><a href=\"javascript:void(0)\">bad</a>";
        var cleaned = ExamDomainRules.SanitizeInstructionsHtml(rawHtml);
        Assert.NotNull(cleaned);
        Assert.DoesNotContain("<script", cleaned!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror=", cleaned!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", cleaned!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<p>Read carefully</p>", cleaned!);

        Assert.Equal("1.10", ExamDomainRules.ComputeNextMinorVersion(new[] { "1.0", "1.9" }, "1.9"));
        Assert.False(ExamDomainRules.ValidateScheduleAndScoring(DateTime.UtcNow.AddHours(2), DateTime.UtcNow, 100, 40).Valid);
        Assert.False(ExamDomainRules.ValidateScheduleAndScoring(null, null, 100, 120).Valid);
        Assert.False(ExamDomainRules.ValidateScheduleAndScoring(null, null, 100, 40, new[] { new ExamSection { Title = "S1", MarksPerQuestion = 2, NegativeMarksPerQuestion = 3 } }).Valid);
        Assert.True(ExamDomainRules.ValidateScheduleAndScoring(null, null, 100, 40, new[] { new ExamSection { Title = "S1", MarksPerQuestion = 4, NegativeMarksPerQuestion = 1 } }).Valid);

        Assert.False(QuestionDomainRules.ValidateMarks(10, 15).Valid);
        Assert.True(QuestionDomainRules.ValidateMarks(10, 2.5).Valid);

        var csvWithMultiline = "QuestionText,Type\r\n\"Line 1\nLine 2\",MCQ\r\n\"Second\",MCQ\r\n\"Third\",MCQ";
        var count = QuestionDomainRules.CountLogicalCsvDataRowsBounded(csvWithMultiline, 2, out bool exceeded);
        Assert.True(exceeded);
        Assert.Equal(3, count);

        Assert.StartsWith("'=", CsvSecuritySanitizer.EscapeCell("=CMD('calc')"));
    }

    [Fact]
    public void Phase3_AttemptDomainRules_ComputeDeadlinesTransitionsAndMembership()
    {
        Assert.Equal(6, (int)AttemptStatus.Terminated);

        var start = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var uncapped = AttemptDomainRules.ComputeEffectiveDeadlineUtc(start, 60, 10, 30);
        Assert.Equal(start.AddMinutes(70).AddSeconds(30), uncapped);

        var scheduledEnd = start.AddMinutes(45);
        var capped = AttemptDomainRules.ComputeEffectiveDeadlineUtc(start, 60, 10, 0, scheduledEnd, gracePeriodMinutes: 5);
        Assert.Equal(scheduledEnd.AddMinutes(5), capped);

        var pausedAt = start.AddMinutes(20);
        var pausedAttempt = new ExamAttempt
        {
            StartedAt = start,
            BaseDurationMinutes = 60,
            Status = AttemptStatus.Paused,
            LastPausedAt = pausedAt
        };
        Assert.Equal(40 * 60, AttemptDomainRules.ComputeRemainingSeconds(pausedAttempt, start.AddMinutes(55)));

        Assert.True(AttemptDomainRules.CanTransition(AttemptStatus.InProgress, AttemptStatus.Submitting));
        Assert.True(AttemptDomainRules.CanTransition(AttemptStatus.InProgress, AttemptStatus.Expired));
        Assert.False(AttemptDomainRules.CanTransition(AttemptStatus.Terminated, AttemptStatus.InProgress));

        var snapshotAttempt = new ExamAttempt { AllowedQuestionIds = new List<string> { "q-1", "q-2" } };
        Assert.True(AttemptDomainRules.IsQuestionAllowed(snapshotAttempt, "q-1"));
        Assert.False(AttemptDomainRules.IsQuestionAllowed(snapshotAttempt, "q-injected"));
    }

    [Fact]
    public void Phase4_ResultAndProctoringDomainRules_FixScoringAndFrameValidation()
    {
        // 1. Whitespace-only SelectedOptions must not count as attempted/negative-marked
        var whitespaceMulti = new EvaluationQuestionInput
        {
            QuestionId = "q-ws",
            QuestionType = "MultipleCorrect",
            Marks = 4,
            NegativeMarks = 1,
            CorrectOptions = new List<string> { "a", "b" },
            SelectedOptions = new List<string> { " ", "" }
        };
        var wsGrade = ResultDomainRules.EvaluateQuestion(whitespaceMulti, examNegativeMarking: true, examNegativePct: 0.25);
        Assert.Equal(0, wsGrade.Score);
        Assert.False(wsGrade.IsCorrect);

        // 2. NegativeMarks on question must NOT trigger penalty when examNegativeMarking is false
        var wrongWithDisabledNeg = new EvaluationQuestionInput
        {
            QuestionId = "q-no-neg",
            QuestionType = "MCQ",
            Marks = 5,
            NegativeMarks = 2,
            CorrectAnswer = "opt1",
            SelectedOption = "opt2"
        };
        var noNegGrade = ResultDomainRules.EvaluateQuestion(wrongWithDisabledNeg, examNegativeMarking: false, examNegativePct: 0.25);
        Assert.Equal(0, noNegGrade.Score);

        // 3. Numerical tolerance & explicit zero passing score
        var numInput = new EvaluationQuestionInput
        {
            QuestionId = "q-num",
            QuestionType = "Numerical",
            Marks = 3,
            CorrectAnswer = "3.14",
            TextAnswer = "3.1400"
        };
        Assert.True(ResultDomainRules.EvaluateQuestion(numInput, false, 0).IsCorrect);
        Assert.Equal(0, ResultDomainRules.ResolvePassingScore(100, 0, hasExplicitZero: true));
        Assert.Equal(40, ResultDomainRules.ResolvePassingScore(100, 0, hasExplicitZero: false));

        // 4. Lifecycle transition guard blocks publication while manual grading is pending
        Assert.False(ResultDomainRules.CanTransition(ResultStatus.AwaitingManualGrading, ResultStatus.Published, hasPendingManualGrading: true));
        Assert.False(ResultDomainRules.CanTransition(ResultStatus.AwaitingManualGrading, ResultStatus.Finalized, hasPendingManualGrading: true));
        Assert.True(ResultDomainRules.CanTransition(ResultStatus.Calculated, ResultStatus.Finalized, hasPendingManualGrading: false));
        Assert.True(ResultDomainRules.CanTransition(ResultStatus.Finalized, ResultStatus.Published, hasPendingManualGrading: false));

        // 5. Deterministic AI frame validation rejects invalid bytes without hallucinating violations
        var aiService = new AIAnalysisService(Microsoft.Extensions.Logging.Abstractions.NullLogger<AIAnalysisService>.Instance);
        var invalidAnalysis = aiService.ValidateAndAnalyzeFrame("not-a-valid-jpeg-payload");
        Assert.False(invalidAnalysis.FaceDetected);
        Assert.False(invalidAnalysis.MultipleFaces);
        Assert.False(invalidAnalysis.PhoneDetected);
        Assert.False(invalidAnalysis.BookDetected);

        var jpegBytes = new byte[128];
        jpegBytes[0] = 0xFF; jpegBytes[1] = 0xD8; jpegBytes[2] = 0xFF; jpegBytes[3] = 0xE0;
        jpegBytes[^2] = 0xFF; jpegBytes[^1] = 0xD9;
        var validBase64 = $"data:image/jpeg;base64,{Convert.ToBase64String(jpegBytes)}";
        var validAnalysis = aiService.ValidateAndAnalyzeFrame(validBase64);
        Assert.True(validAnalysis.FaceDetected);
        Assert.Equal(1.0, validAnalysis.ConfidenceScore);
        Assert.False(validAnalysis.PhoneDetected);

        // 6. Proctoring risk calculation excludes transient network drops and avoids counter double-counting
        var violations = new List<Violation>
        {
            new() { Type = ViolationType.NetworkDisconnect, Severity = ViolationSeverity.Critical },
            new() { Type = ViolationType.TabSwitch, Severity = ViolationSeverity.Critical }
        };
        Assert.Equal(22.0, ProctoringDomainRules.CalculateRiskScore(violations));
    }

    [Fact]
    public void Phase5_WalletDomainRules_And_CoursePricing_EnforceInvariants()
    {
        Assert.Equal(12.35m, WalletDomainRules.RoundCoins(12.345m));
        Assert.True(WalletDomainRules.CanDebit(100m, 60m));
        Assert.False(WalletDomainRules.CanDebit(59.99m, 60m));
        Assert.False(WalletDomainRules.CanDebit(100m, 0m));

        var txns = new[]
        {
            new WalletTransaction { Type = "CREDIT", Amount = 100m },
            new WalletTransaction { Type = "DEBIT", Amount = 60m },
            new WalletTransaction { Type = "CREDIT", Amount = 100m },
            new WalletTransaction { Type = "DEBIT", Amount = 80m }
        };
        Assert.Equal(60m, WalletDomainRules.ComputeLedgerBalance(0m, txns));

        var invalidCourse = new PurchaseableCourseInfo { CoursePrice = 80m, DiscountCoursePrice = 120m };
        Assert.False(invalidCourse.HasValidPricing);

        var discountedCourse = new PurchaseableCourseInfo { CoursePrice = 100m, DiscountCoursePrice = 75m };
        Assert.True(discountedCourse.HasValidPricing);
        Assert.Equal(75m, discountedCourse.EffectivePrice);
    }

    [Fact]
    public void ExamAndResultDomainRules_ComputeSectionTotalsAndSectionBreakdownAccurately()
    {
        var exam = new ExamService.Models.Exam
        {
            DefaultMarksPerQuestion = 1.0,
            Sections = new List<ExamService.Models.ExamSection>
            {
                new()
                {
                    Id = "s1",
                    Title = "Physics",
                    OrderIndex = 0,
                    MarksPerQuestion = 4.0,
                    NegativeMarksPerQuestion = 1.0,
                    QuestionIds = new List<string> { "q1", "q2" }
                },
                new()
                {
                    Id = "s2",
                    Title = "Math",
                    OrderIndex = 1,
                    MarksPerQuestion = 2.5,
                    NegativeMarksPerQuestion = 0.5,
                    QuestionIds = new List<string> { "q3", "q4" }
                }
            }
        };

        Assert.Equal(13.0, ExamService.Domain.ExamDomainRules.ComputeExamTotalMarks(exam));

        var grades = new List<QuestionGrade>
        {
            new() { QuestionId = "q1", SectionId = "s1", SectionTitle = "Physics", SectionOrderIndex = 0, MarksPerQuestion = 4.0, NegativeMarksPerQuestion = 1.0, MaxScore = 4.0, Score = 4.0, IsCorrect = true, Attempted = true },
            new() { QuestionId = "q2", SectionId = "s1", SectionTitle = "Physics", SectionOrderIndex = 0, MarksPerQuestion = 4.0, NegativeMarksPerQuestion = 1.0, MaxScore = 4.0, Score = -1.0, IsCorrect = false, Attempted = true },
            new() { QuestionId = "q3", SectionId = "s2", SectionTitle = "Math", SectionOrderIndex = 1, MarksPerQuestion = 2.5, NegativeMarksPerQuestion = 0.5, MaxScore = 2.5, Score = 0.0, IsCorrect = false, Attempted = false },
            new() { QuestionId = "q4", SectionId = "s2", SectionTitle = "Math", SectionOrderIndex = 1, MarksPerQuestion = 2.5, NegativeMarksPerQuestion = 0.5, MaxScore = 2.5, Score = 2.5, IsCorrect = true, Attempted = true }
        };

        var breakdown = ResultDomainRules.ComputeSectionBreakdown(grades);
        Assert.Equal(2, breakdown.Count);

        Assert.Equal("Physics", breakdown[0].SectionTitle);
        Assert.Equal(3.0, breakdown[0].TotalScore);
        Assert.Equal(8.0, breakdown[0].MaxScore);
        Assert.Equal(1, breakdown[0].CorrectCount);
        Assert.Equal(1, breakdown[0].WrongCount);
        Assert.Equal(1.0, breakdown[0].NegativeDeduction);

        Assert.Equal("Math", breakdown[1].SectionTitle);
        Assert.Equal(2.5, breakdown[1].TotalScore);
        Assert.Equal(5.0, breakdown[1].MaxScore);
        Assert.Equal(1, breakdown[1].UnattemptedCount);
        Assert.Equal(50.0, breakdown[1].Percentage);
    }

    [Fact]
    public void ExamDisplayIdHelper_And_AfterEndDeadline_FollowExactSpecification()
    {
        Assert.Equal("708692", ExamDisplayIdHelper.ExtractExamNumericPrefix6("EXM-708692"));
        Assert.Equal("000042", ExamDisplayIdHelper.ExtractExamNumericPrefix6("EXM-42"));

        Assert.Equal("708692001", ExamDisplayIdHelper.FormatQuestionDisplayId("EXM-708692", 1));
        Assert.Equal("708692012", ExamDisplayIdHelper.FormatQuestionDisplayId("EXM-708692", 12));
        Assert.Equal("70869200101", ExamDisplayIdHelper.FormatOptionDisplayId("708692001", 1));
        Assert.Equal("70869200104", ExamDisplayIdHelper.FormatOptionDisplayId("708692001", 4));

        var map = ExamDisplayIdHelper.BuildQuestionDisplayIdMap(
            "EXM-708692",
            new (int, IEnumerable<string>)[]
            {
                (1, new[] { "q3", "q4" }),
                (0, new[] { "q1", "q2" })
            },
            new[] { "q5" });

        Assert.Equal("708692001", map["q1"]);
        Assert.Equal("708692002", map["q2"]);
        Assert.Equal("708692003", map["q3"]);
        Assert.Equal("708692004", map["q4"]);
        Assert.Equal("708692005", map["q5"]);

        // Starting an attempt AFTER ScheduledEndTime has passed must still grant full base duration.
        var pastEnd = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var startedAfterEnd = pastEnd.AddHours(2);
        var effective = AttemptDomainRules.ComputeEffectiveDeadlineUtc(startedAfterEnd, 45, 0, 0, pastEnd, 0);
        Assert.Equal(startedAfterEnd.AddMinutes(45), effective);
    }

    [Fact]
    public void ExamDisplayIdHelper_CompactQuestionAndOptionNumbers_ResolveDeterministically()
    {
        Assert.True(ExamDisplayIdHelper.TryResolveQuestionNumber("1", "EXM-708692", out var q1));
        Assert.Equal(1, q1);
        Assert.True(ExamDisplayIdHelper.TryResolveQuestionNumber("Q2", "EXM-708692", out var q2));
        Assert.Equal(2, q2);
        Assert.True(ExamDisplayIdHelper.TryResolveQuestionNumber("#12", "EXM-708692", out var q12));
        Assert.Equal(12, q12);
        Assert.True(ExamDisplayIdHelper.TryResolveQuestionNumber("708692004", "EXM-708692", out var q4));
        Assert.Equal(4, q4);
        Assert.False(ExamDisplayIdHelper.TryResolveQuestionNumber("999999004", "EXM-708692", out _));

        Assert.True(ExamDisplayIdHelper.TryResolveOptionNumber("1", "708692001", out var o1));
        Assert.Equal(1, o1);
        Assert.True(ExamDisplayIdHelper.TryResolveOptionNumber("02", "708692001", out var o2));
        Assert.Equal(2, o2);
        Assert.True(ExamDisplayIdHelper.TryResolveOptionNumber("OPT3", "708692001", out var o3));
        Assert.Equal(3, o3);
        Assert.True(ExamDisplayIdHelper.TryResolveOptionNumber("B", "708692001", out var oB));
        Assert.Equal(2, oB);
        Assert.True(ExamDisplayIdHelper.TryResolveOptionNumber("70869200104", "708692001", out var oFull));
        Assert.Equal(4, oFull);
    }

    // private sealed class StubHostEnvironment(string contentRootPath) : IHostEnvironment
    // {
    //     public string EnvironmentName { get; set; } = Environments.Development;
    //     public string ApplicationName { get; set; } = "ExamPlatform.Tests";
    //     public string ContentRootPath { get; set; } = contentRootPath;
    //     public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    // }
    private sealed class StubHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "ExamPlatform.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.Combine(contentRootPath, "wwwroot");
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public async Task LocalStorageService_RelativeRoot_ResolvesInsideContentRoot_And_CourseDocPathsWork()
    {
        var tempBackendRoot = Path.Combine(Path.GetTempPath(), $"exm_local_root_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBackendRoot);
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:LocalRoot"] = "storage/uploads" })
                .Build();
            var env = new StubHostEnvironment(tempBackendRoot);
            var storage = new LocalStorageService(config, env, NullLogger<LocalStorageService>.Instance);

            var expectedMaterialsDir = Path.Combine(tempBackendRoot, "storage", "uploads", "course-materials");
            Assert.True(Directory.Exists(expectedMaterialsDir));
            Assert.Equal(Path.GetFullPath(Path.Combine(tempBackendRoot, "storage", "uploads")), storage.RootPath);

            var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n%TestDoc\n%%EOF");
            await using var ms = new MemoryStream(pdfBytes);
            var formFile = new Microsoft.AspNetCore.Http.FormFile(ms, 0, pdfBytes.Length, "file", "chapter1.pdf");

            var downloadUrl = await storage.UploadFileAsync(formFile, "course-materials");
            Assert.StartsWith("/api/v1/files/download/course-materials/", downloadUrl);

            var resolved = storage.GetLocalPathsForUrl(downloadUrl);
            Assert.NotNull(resolved);
            Assert.StartsWith("storage/uploads/course-materials/", resolved!.Value.RelativePath);
            Assert.True(File.Exists(resolved.Value.FullPath));
            Assert.StartsWith(tempBackendRoot, resolved.Value.FullPath);

            Assert.Equal(
                "/api/v1/files/download/course-materials/sample.pdf",
                CourseDomainRules.ValidateAndNormalizeContentUrl(CurriculumType.Document, "storage/uploads/course-materials/sample.pdf"));
            Assert.Equal(
                "/api/v1/files/download/course-materials/sample.pdf",
                CourseDomainRules.ValidateAndNormalizeContentUrl(CurriculumType.Document, "/api/v1/files/download/course-materials/sample.pdf?ticket=abc.123"));
            Assert.Equal(
                "storage/uploads/course-materials/sample.pdf",
                CourseDomainRules.ResolveLocalStoragePath("/api/v1/files/download/course-materials/sample.pdf?ticket=abc.123"));
        }
        finally
        {
            if (Directory.Exists(tempBackendRoot))
                Directory.Delete(tempBackendRoot, recursive: true);
        }
    }
}
