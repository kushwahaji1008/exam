# SECURITY_AUDIT.md

**Project:** ExamPlatform / ExamSolution  
**Scope:** Authentication, RBAC/Ownership, Exam/Grading Integrity, Wallet & Enrollment Security, Protected Media/Storage, SignalR Hubs, Input Sanitization, Rate Limiting, Secrets & Frontend Auth (`ExamSln`)  
**Target Scale:** 1,000–5,000 Concurrent Examination Students  
**Audit Date:** 2026-11-29  

---

## 1. Executive Threat Model Summary

Our line-by-line source audit identified **6 CRITICAL**, **3 HIGH**, and **1 MEDIUM** systemic vulnerability classes affecting confidential exam questions, wallet coin balances, protected PDFs/videos, user authentication, and administrative controls. Every vulnerability below is verified directly against active controller, service, hub, and configuration source files.

---

## 2. Detailed Security Findings

### Finding S-01 [CRITICAL]: Plaintext Production Secrets & Credentials Committed in Configuration
- **Existing implementation:** `backend\examsolution\appsettings.json` contains live plaintext credentials committed directly into the repository directory (`backend\.gitignore:4` ignores it now, yet it exists locally with sensitive production/shared strings):
  - `MongoDb:ConnectionString` (`L13`): `"mongodb+srv://mnsingh:mnsingh@cluster0.wzd8jnb.mongodb.net/?appName=Cluster0"`
  - `InternalAuth:ServiceKey` (`L33`): `"qawsedrftgyhujikolp1234567890"`
  - `Jwt:Key` (`L38`): `"YourSuperSecretKeyForJWTTokenGeneration12345678901234567890"`
  - `SmtpSettings:SenderEmail` / `AppPassword` (`L62-63`): `"examsltn@gmail.com"` / `"ssle bwjd rmar ufhw"`
  - Furthermore, `AuthenticationService.cs:834` & `Program.cs:53` only check `Jwt:Key` for `"SET_VIA_ENV"`, whereas `InternalWalletController.cs:26` and `MediaTicketService.cs:12` accept placeholder or weak secrets silently.
- **Identified problem:** Anyone with read access to `appsettings.json` (or historical git commits) gains full database read/write access, ability to forge arbitrary `SuperAdmin` JWTs, sign valid media tickets, invoke `InternalWalletController` to credit arbitrary coins, and abuse the Gmail SMTP account.
- **Business impact:** Complete platform breach (database dump, unlimited fake wallet credits, exam answer exfiltration, impersonation of all staff/admins).
- **Recommended solution:** Immediately rotate the MongoDB Atlas password, `Jwt:Key` (>=256-bit CSPRNG), dedicated `MediaTicket:SecretKey`, `InternalAuth:ServiceKey`, and Gmail App Password. Scrub secret history if ever pushed (`git filter-repo`), keep `appsettings.json` limited to empty/`SET_VIA_ENV` placeholders, enforce startup `ValidateOnStart()` checks rejecting blank/`SET_VIA_ENV`/weak secrets, and inject secrets via Docker secrets / `.env` / cloud secret manager.
- **Files affected:** `backend\examsolution\appsettings.json`, `backend\examsolution\Program.cs`, `Modules\WalletService\Controllers\Internal\InternalWalletController.cs`, `Modules\StorageService\Services\MediaTicketService.cs`.
- **Risk of modification:** **Low (High operational impact if not coordinated).** Rotating `Jwt:Key` invalidates active tokens (users re-login once); rotating Mongo/SMTP credentials requires synchronized env update across host/containers.

---

### Finding S-02 [CRITICAL]: Passwordless MFA Authentication Bypass & Unauthenticated Account Lockout DoS
- **Existing implementation:**
  - `AuthController.MfaChallenge` (`AuthController.cs:418-426`, `[AllowAnonymous]`, NO rate limit) accepts `MfaChallengeRequest { UserId, Code }` (`User.cs:212-219`) and calls `AuthenticationService.MfaChallengeAsync` (`L695-727`).
  - `AuthController.VerifyRecoveryCode` (`AuthController.cs:450-458`, `[AllowAnonymous]`, NO rate limit) accepts `{ UserId, Code }` and calls `AuthenticationService.VerifyRecoveryCodeAsync` (`L751-787`).
  - `AuthenticationService.LoginAsync` (`L283`) returns `userId` in HTTP `401` body (`AuthController.cs:53`) without issuing a short-lived cryptographic MFA pending token. Neither `MfaChallengeAsync` nor `VerifyRecoveryCodeAsync` verifies prior password authentication! Additionally: `TotpHelper.VerifyCode` (`TotpHelper.cs:94-129`) does not block TOTP replay within the 90s drift window, `VerifyRecoveryCodeAsync:761-780` updates `MfaRecoveryCodes` non-atomically, and `MfaSecret`/`MfaRecoveryCodes` are stored plaintext in MongoDB (`User.cs:60-61`).
- **Identified problem:** Any unauthenticated attacker knowing (or enumerating) a target 9-digit `UserId` can (1) log directly into an MFA-enabled victim's account **without knowing their password** by guessing 6-digit TOTP or 8-hex recovery codes with zero rate limiting, OR (2) lock any MFA-enabled teacher/admin out permanently via 5 wrong guesses calling `HandleFailedLoginAttempt` (`L706,L763`). Also, `DisableMfa`, `EnableMfa`, `VerifyMfaSetup`, `GetRecoveryCodes`, and `RegenerateRecoveryCodes` (`AuthController.cs:388-448`) expose plaintext recovery codes without password step-up or rate limits.
- **Business impact:** Full passwordless account takeover of MFA-protected teachers/admins, or targeted lockout DoS against proctors/admins during live exams.
- **Recommended solution:** Issue a signed, short-lived, single-use `MfaChallengeToken` (5 min TTL, stored hashed in Redis/DB with `purpose=mfa_challenge`) only after password verification succeeds in `LoginAsync`; require both `MfaChallengeToken` + `Code` on `/mfa/challenge` and `/mfa/recovery-codes/verify`; apply strict `"auth"` rate limiting + per-token attempt counter; encrypt `MfaSecret` with Data Protection / AES-GCM; hash recovery codes with BCrypt/HMAC and consume atomically via `$pull`/`FindOneAndUpdate`; track last accepted TOTP timestep (`LastTotpStep`) to stop replay; require password re-verification on `/mfa/disable` and `/mfa/recovery-codes`.
- **Files affected:** `Modules\AuthService\Controllers\V1\AuthController.cs`, `Modules\AuthService\Services\AuthenticationService.cs`, `Modules\AuthService\Services\TotpHelper.cs`, `Modules\AuthService\Models\User.cs`, `ExamSln\src\api\auth.api.ts`.
- **Risk of modification:** **Medium.** Requires coordinated frontend update (`LoginPage.tsx` / `auth.api.ts`) to forward `mfaToken` returned by `Login` instead of raw `userId`.

---

### Finding S-03 [CRITICAL]: Wallet Zero-Coin Free-Purchase Race, Idempotency Key Reuse & Internal Key Gaps
- **Existing implementation:**
  1. `WalletManager.DebitAsync` (`WalletManager.cs:106-139`) inserts `WalletTransaction` (`InsertOneAsync(txn)` at `L108`) **before** attempting conditional debit `_wallets.FindOneAndUpdateAsync(w => w.UserId == userId && w.Balance >= amount, Inc(-amount))` (`L116-128`). If balance is insufficient (`result == null`), `L133` deletes `txn`.
  2. When concurrent `PurchaseCourseAsync`/`PurchaseExamAsync`/`PurchaseSeriesAsync` requests arrive using identical `idempotencyKey` (`$"ENR_BUY_{userId}_{courseId}"`, `EnrollmentManager.cs:83,155,214`), Request B hits `DuplicateKey` on `InsertOneAsync` and **`L112` immediately returns `(true, "Transaction already processed successfully.")`** — even if Request A failed balance check or hasn't finished debiting!
  3. Permanent deterministic keys (`ENR_BUY_{userId}_{id}`) block re-charging if an enrollment later changes from `Expired`/`Revoked` back to `Active`.
  4. `WalletService\Services\MongoDbService.cs:29-31` creates non-unique `idx_wallets_userId`, enabling split wallets per user on concurrent upserts.
  5. `InternalWalletController` (`InternalWalletController.cs:10-96`) checks only `X-Internal-Service-Key` without `[Authorize]`, IP allowlisting, rate limit, or `"SET_VIA_ENV"` rejection, and trusts arbitrary `SourceService` and `UserId`.
- **Identified problem:** Race condition lets a student with **0 coins** buy any paid course, exam, or exam series for free by sending 2 concurrent checkout requests.
- **Business impact:** Direct monetary/revenue loss (unlimited unpaid enrollment across the catalog) and inconsistent financial ledgers.
- **Recommended solution:** Execute wallet balance debit + transaction insert + enrollment inside a single **MongoDB Replica Set transaction** (`IClientSessionHandle.WithTransactionAsync`) after adding unique `idx_wallets_userId` and unique `(UserId, CourseId/ExamId/SeriesId)` indexes. Record explicit `TxnStatus` (`Pending`/`Succeeded`/`Failed`) or insert ledger row only *inside* the uncommitted transaction after `FindOneAndUpdate` confirms balance deduction; require per-checkout client `Idempotency-Key` (or include `attempt/checkout` nonce for renewals) scoped by `(UserId, IdempotencyKey)`; restrict/remove public exposure of `InternalWalletController`.
- **Files affected:** `Modules\WalletService\Services\WalletManager.cs`, `Modules\WalletService\Services\MongoDbService.cs`, `Modules\WalletService\Controllers\Internal\InternalWalletController.cs`, `Modules\EnrollmentService\Services\EnrollmentManager.cs`.
- **Risk of modification:** **Medium–High.** Core payment path; requires MongoDB Replica Set transaction testing under simulated concurrent load (`Task.WhenAll`).

---

### Finding S-04 [CRITICAL]: Exam Integrity Compromise — Cross-Exam Question Injection & Pre-Exam Question Scraping
- **Existing implementation:**
  1. **Cross-Exam Question Injection (`AttemptsController.SaveAnswer:177-200`, `SyncAttempt:409-423`, `CrossModuleAdapters.cs:132-140`, `EvaluationService.cs:79`):** Neither `SaveAnswerAsync` nor `SyncAnswersBulkAsync` checks whether `questionId` actually belongs to `exam.QuestionIds` / `exam.Sections[*].QuestionIds`. During evaluation, `AttemptEvaluationSourceAdapter.LoadEvaluationDataAsync:132` merges `attempt.Answers.Select(a => a.QuestionId)` directly into `questionIds`, calls `QuestionService.GetQuestionsByIdsAsync`, and scores them via `EvaluationService.cs:79` (`totalScore = breakdown.Sum(b => b.Score)`).
  2. **Pre-Exam / Paywall Question Leak (`ExamsController.GetExamById:83-107`, `ExamSectionsController.GetSections:21-29`, `QuestionsController.GetQuestionsByIds:428-440`):**
     - `GET /api/v1/exams/{examId}` and `GET /api/v1/exams/{examId}/sections` return `QuestionIds` and `Sections` to ANY authenticated student (even if unpaid, blocked, or before `ScheduledStartTime`).
     - `POST /api/v1/questions/bulk` (`[Authorize]` for any user including Students) returns full `QuestionDto` (`QuestionText` + `Options`) for up to 200 arbitrary `questionIds` per call with no check that the caller has an `InProgress` exam attempt containing those IDs!
  3. **Client-Trusted Timer (`ExamAttemptPage.tsx:214-224` & `AttemptManagementService.cs:181-358`):** `SaveAnswer`, `SyncAnswersBulk`, and `SubmitExam` never check `CalculateTimeRemainingSecondsAsync` or `exam.ScheduledEndTime` server-side; any student can pause indefinitely (`AttemptsController.PauseAttempt:87-97` only requires `[Authorize]`) or keep submitting answers via curl long after time expires.
- **Identified problem:** Students can (a) inflate exam scores arbitrarily by submitting answers for easy/known foreign `questionId`s from the DB (even exceeding exam `MaxScore`!), (b) scrape every question in paid or upcoming locked exams before starting, and (c) bypass exam time limits permanently.
- **Business impact:** Total invalidation of examination fairness, certification credibility, and exam monetization.
- **Recommended solution:**
  - Reject (`400 BadRequest` / `403`) any `SaveAnswer` / `SyncAttempt` `questionId` not present in the attempt's frozen `AllowedQuestionIds`; in `EvaluationService`, grade **only** questions listed on the exam/attempt snapshot.
  - Redact `QuestionIds` and `Section.QuestionIds` from `GET /exams/{id}` and `GET /exams/{id}/sections` for students; serve exam questions **exclusively** via `GET /api/v1/attempts/{attemptId}/questions` (scoped to the student's active attempt) and lock `POST /api/v1/questions/bulk` to `Teacher,Admin,SuperAdmin` (with creator/scope checks). Update `ExamAttemptPage.tsx:82` to call `GET /api/v1/attempts/{attemptId}/questions` (matching existing backend endpoint!).
  - Restrict `/pause` and `/resume` to proctors/staff (or capped configurable pause rules), enforce `DateTime.UtcNow <= DeadlineAt + GracePeriod` in `SaveAnswer`/`SubmitExam`, and run a server background expiration worker.
- **Files affected:** `AttemptManagementService.cs`, `AttemptsController.cs`, `CrossModuleAdapters.cs`, `ExamsController.cs`, `ExamSectionController.cs`, `QuestionsController.cs`, `ExamSln\src\pages\exams\ExamAttemptPage.tsx`.
- **Risk of modification:** **Medium.** Must update `ExamAttemptPage.tsx` to read questions from `/attempts/{attemptId}/questions` before locking `/questions/bulk` to staff!

---

### Finding S-05 [CRITICAL]: Paid Course & Media Protection Bypasses + Unscoped File Deletion
- **Existing implementation:**
  1. **Any JWT Bypasses Enrollment Check (`FilesController.DownloadLocalFile:98-106`):** `bool hasJwtAuth = User.Identity?.IsAuthenticated == true;` permits ANY authenticated user (even an unenrolled student with 0 purchases) to download any protected PDF or video directly using their bearer JWT without a signed ticket or course enrollment!
  2. **Shareable Tickets (`FilesController.cs:102`, `MediaTicketService.cs:30`):** Validates ticket but discards `out _` (`userId`), letting tickets be shared across users for 15 minutes; `Sec-Fetch-*` header checks (`L109-118`) are trivially spoofed outside browsers.
  3. **Anonymous Paid Content URL Leaks:** `CoursesController` (`GetAllCourses`, `GetFeaturedCourses`, `GetPopularCourses`, `GetRecommendedCourses`, `SearchCourses`, `GetCourseById` lines 37-110, 198-233), `CourseSectionsController` (`GetSections`, `GetSection` lines 21-43), `CourseCurriculumController` (`GetItems`, `line 38`), `VideosController` (`GetLessonsByChapter:132-137` — unauthenticated!), and `CourseService.IsStaff` (granting every `Teacher` paid URLs across all instructors) expose raw `ContentUrl`s.
  4. **Public Cloud ACLs:** `GoogleDriveStorageService.cs:93-98` grants `Permission { Type = "anyone", Role = "reader" }`, and `GcsStorageService.cs:38` sets `PredefinedObjectAcl.PublicRead`, exposing paid media publicly on Google servers.
  5. **Arbitrary File Deletion IDOR (`FilesController.DeleteFile:135-145`):** Requires only `[Authorize]` — any `Student` can delete any uploaded file on disk or Drive.
- **Identified problem:** Core requirement *"PDFs and videos open only on our platform"* and paid course paywalls can be bypassed trivially via `/api/v1/Files/download/*` with any student JWT or anonymous catalog endpoints.
- **Business impact:** Complete piracy of paid educational content and malicious deletion of all instructors' course media by any student account.
- **Recommended solution:** Remove `hasJwtAuth` shortcut in `DownloadLocalFile` — require a valid signed `MediaTicket` (or short-lived user-bound HMAC token / cookie + verified `userId == currentUserId` when authenticated), track uploaded file ownership metadata in MongoDB, restrict `DELETE /Files/delete-file` to file owner / `Admin`, redact `ContentUrl` across ALL list/search/section/lesson endpoints (returning signed `/api/v1/courses/{courseId}/items/{itemId}/media-access` URLs only after `Enrollment` or `IsFreePreview` + `Published` verification), and use private GCS/S3 buckets with short-lived V4 signed URLs.
- **Files affected:** `FilesController.cs`, `MediaTicketService.cs`, `GoogleDriveStorageService.cs`, `GcsStorageService.cs`, `CoursesController.cs`, `CourseSectionsController.cs`, `CourseCurriculumController.cs`, `VideoControllers.cs`.
- **Risk of modification:** **Medium.** Must update `ProtectedMediaViewer.tsx` and existing `ProtectedMedia_*` integration tests cleanly to ensure pdf.js/video streaming continues sending credentials + signed tickets seamlessly.

---

### Finding S-06 [CRITICAL]: Systemic Cross-Instructor & Cross-User IDORs Across Modules
- **Existing implementation:** Virtually all staff-only endpoints use `[Authorize(Roles = "Teacher,Admin,SuperAdmin")]` without checking resource ownership (`CreatedBy == currentUserId` or `InstructorIds.Contains(currentUserId)` unless `Admin`/`SuperAdmin`):
  - **ExamService (`ExamsController`, `ExamQuestionsController`, `ExamSectionsController`, `ExamCandidatesController`, `ExamVersionsController`, `ExamAnalyticsController`, `ExamSeriesController`):** Any Teacher can read Drafts, edit/patch/delete/publish/unpublish/archive/restore/clone another Teacher's exam, inject CSV questions into another Teacher's exam (`ImportExamQuestionsCsv`), read answers via `GET /exams/{id}/questions`, block all candidates, and **add another Teacher's paid exam into their own free `ExamSeries` (`ExamSeriesController.AddExam:64-71`) to steal paid access!**
  - **QuestionBankService (`QuestionsController`):** `PUT`/`PATCH`/`DELETE /{questionId}` check `CreatedBy`, **but** `publish`, `unpublish`, `archive` (bypassing `DELETE`'s check!), `restore`, `duplicate`, `versions`, `options`, `bulk-publish`, `bulk-archive`, `submit-review`, `approve` (self-approval allowed!), `reject`, `export`, and shared `categories`/`subjects`/`topics`/`difficulties`/`tags` mutations check NO ownership!
  - **CourseService & VideoClassesService:** Any Teacher can edit, hijack `InstructorIds`, publish/unpublish, delete sections/items, view competitor revenue stats, and mutate video courses/lessons/live classes owned by others.
  - **Proctoring (`ProctoringController.StartProctoring:28-37`):** Does not check `attempt.StudentId == callerId` — Student A can pass Student B's `AttemptId` to hijack or read Student B's active `ProctoringSession` (including webcam snapshots & violations).
  - **Notifications (`NotificationsController.cs:25-128`):** Missing `NameIdentifier` fallback + `string.Equals(null, null)` bug lets claims without `"userId"` send/read orphan `UserId = ""` notifications; `IsStaff()` (`L73,L95`) lets any `Teacher` mark read or **permanently delete Admins' notifications**!
  - **Analytics (`ReportsController.cs:30-63`, `ExamAnalyticsController`, `QuestionAnalyticsController`):** Any Teacher can read/download/delete Admin platform revenue reports and competitor exam stats.
- **Identified problem:** Multi-tenant instructor isolation and object-level authorization (`BOLA`/`IDOR`) are missing across 7 modules.
- **Business impact:** Unauthorized exam tampering, competitor answer theft, free paid-exam series bypass, student privacy breaches, and cross-teacher sabotage.
- **Recommended solution:** Implement centralized ASP.NET Resource-Based Authorization (`IAuthorizationHandler<ResourceOperationRequirement, IOwnedResource>`) verifying `(Admin || SuperAdmin) || resource.IsOwnedBy(currentUserId)` across every staff mutation/private-read command handler; enforce strict ownership on `AttemptId`, `NotificationId`, and `ReportId`; fix `NotificationsController.GetUserId()` null validation.
- **Files affected:** Controllers & Application handlers across `ExamService`, `QuestionBankService`, `CourseService`, `VideoClassesService`, `ProctoringService`, `NotificationService`, `ResultService`, `AnalyticsService`.
- **Risk of modification:** **Medium.** Must ensure legitimate shared-course co-instructors (`InstructorIds`) and `Admin`/`SuperAdmin` retain full access.

---

### Finding S-07 [HIGH]: Privilege Escalation, Session/JWT Revocation Gaps, Rate-Limit Bypasses & XSS Token Storage
- **Existing implementation:**
  1. **Role Escalation (`UserService.cs:94,129`, `RoleService.cs:29-39`):** `Admin` can create/promote users to `SuperAdmin` or delete `SuperAdmin`; `RoleController` permits creating a custom role named `"SuperAdmin"` which `GenerateJwtTokenAsync` emits as `ClaimTypes.Role`. `CreateUserAdminRequest.Password` lacks `[MinLength(6)]` (`User.cs:293`).
  2. **Stale Sessions & Unchecked JWTs (`Program.cs:64-73`, `AuthenticationService.cs:390-406,944-973`):** `ChangePasswordAsync`, `UserService.UpdateUserAsync` (role changes), `ResetUserMfaAsync`, and `RoleController` mutations do NOT revoke `Sessions`; JWT validation checks signature/expiry only (2h + 5m default ClockSkew), ignoring revoked sessions, deleted, or locked users.
  3. **Rate-Limit Bypasses (`Program.cs:106-117`, `AuthController.cs:283,290`):** `email/verify` and `email/resend-verification` invoke `[EnableRateLimiting]` methods via direct C# calls, bypassing ASP.NET rate-limit middleware; `refresh-token`, `check-email`, `check-username`, `validate-token`, `mfa/*`, `phone/resend-otp`, and `InternalWalletController` have 0 rate limits; `Program.cs` lacks `UseForwardedHeaders()`, causing Nginx to collapse all 5,000 users onto one `RemoteIpAddress` bucket!
  4. **Sensitive Data & Token Handling:** `GetUserById` returns raw `User` entity (`PasswordHash = "HIDDEN"`, OTP metadata); `AuthController.Logout` accepts `refreshToken` in URL `[FromQuery]`; SignalR sends `?access_token=` in URL (`Program.cs:82`, logged by middleware/Nginx); `ExamSln\src\lib\tokenStorage.ts:43` stores both JWT and Refresh Token in `localStorage`/`sessionStorage` (vulnerable to XSS exfiltration).
- **Identified problem:** Multiple paths allow escalation to `SuperAdmin`, persistent post-compromise JWT access up to 2h+, proxy rate-limit exhaustion, and token exposure in browser storage/URLs.
- **Business impact:** Compromised Admin account can elevate to SuperAdmin; stolen JWT stays active after password reset/logout; single Nginx proxy IP breaks login rate limits for all students simultaneously.
- **Recommended solution:** Restrict `SuperAdmin` creation/modification exclusively to `SuperAdmin`; reserve built-in role names (`Student`, `Teacher`, `Admin`, `SuperAdmin`) in `RoleService`; revoke sessions + store short-lived JWT revocation/security-stamp cache in Redis (15-min access token lifetime + rotating `HttpOnly; Secure; SameSite=Lax` refresh cookie); configure `ForwardedHeadersMiddleware` with known Nginx proxy IPs; migrate `/api/v1/auth/logout` and `/hubs/*` auth away from query strings (`POST` body / WebSocket ticket or `HttpOnly` cookie).
- **Files affected:** `UserService.cs`, `RoleService.cs`, `AuthenticationService.cs`, `AuthController.cs`, `Program.cs`, `ExamSln\src\lib\{tokenStorage.ts,apiClient.ts,signalr.ts}`.
- **Risk of modification:** **Medium–High** (cookie/token migration impacts CORS/frontend auth interceptors).

---

### Finding S-08 [HIGH]: SignalR Hub Spoofing & Unverified Group Broadcasting
- **Existing implementation:**
  - `ProctoringHub` (`ProctoringHub.cs:46-107`): `ReportViolation`, `SendFrame`, `MonitorStudent`, `StopMonitoring`, `SuspendStudent` perform **no check** that `Caller` owns `sessionId` (student) or `session.StudentId == studentId`. Worse, `SendFrame` (`L71`) broadcasts every student's raw webcam frame to the entire `"proctors"` group (`Clients.Group("proctors")`), and `ReportViolation` emits `"ViolationReported"` without writing to MongoDB. Null `userId` adds caller to group `"student_"`.
  - `LiveClassHub` (`LiveClassHub.cs:27-131`): `JoinClass`, `SendMessage`, `RaiseHand`, `VotePoll` never check course enrollment, payment, `LiveClass.Status`, or `EnableChat`/`EnableQA`; **`ShareScreen` (`L119`) lacks `[Authorize(Roles = "Teacher,Admin,SuperAdmin")]`**, allowing any student to hijack screen-share broadcasts.
- **Identified problem:** Any authenticated student can spoof proctoring violations/webcam feeds, hijack screen-share broadcasts in live classes, and eavesdrop on paid live-class chats/polls.
- **Business impact:** Disruption of live exams, false cheating alerts, privacy leak of student webcam frames to unintended connections, and unauthorized access to paid classes.
- **Recommended solution:** Enforce ownership and enrollment validation inside every Hub invocation (`ProctoringHub` verifies `session.StudentId == callerId`; `LiveClassHub` verifies enrollment + `Roles = Teacher,Admin,SuperAdmin` on `ShareScreen` + `EnableChat`/`LiveClass.Status == Live`); scope webcam live frames strictly to `monitoring_{sessionId}` only when proctor watching is authorized; reject hub connections with missing `userId` claim (`Context.Abort()`).
- **Files affected:** `ProctoringService\Hubs\ProctoringHub.cs`, `VideoClassesService\Hubs\LiveClassHub.cs`.
- **Risk of modification:** **Low.** Direct hub guard additions with clear client error (`HubException`) responses.

---

### Finding S-09 [HIGH]: Input Sanitization, Stored XSS, Email Relay, CSV Injection & Missing HTTP Security Headers
- **Existing implementation:**
  1. **Stored XSS (`Exam.InstructionsHtml`):** `ExamsController.UpdateExamInstructions:274-288` persists arbitrary raw HTML into `InstructionsHtml` without sanitization.
  2. **Arbitrary External HTML Email Relay (`NotificationManagementService.cs:60,90`, `NotificationService\Services\EmailService.cs:58`):** `Teacher`+ can call `POST /notifications` or `/bulk` passing external email strings containing `'@'` in `UserId`/`UserIds`; `EmailService` sends unescaped user `Title`/`Message` with `IsBodyHtml = true`.
  3. **CSV Formula Injection (`EvaluationService.cs:378`, `QuestionService.cs:2074`):** CSV export functions quote commas/quotes but fail to neutralize leading `=`, `+`, `-`, `@`, `\t`, `\r` cells (Excel/Calc DDE/formula execution).
  4. **Shallow Upload Magic-Byte Validation & Missing CORS `WithExposedHeaders`:** `FilesController` accepts polyglot payloads prefixed with 5–12 header bytes (`%PDF-`, `ftyp`); `GcsStorageService`/`GoogleDriveStorageService` skip folder/extension validation; `Program.cs:24-30` lacks `.WithExposedHeaders("Content-Range", "Accept-Ranges", "Content-Disposition")` and omits `HSTS` & CSP headers.
- **Identified problem:** Multiple injection vectors (stored HTML/XSS in instructions & emails, spreadsheet formula injection) and incomplete file/header hardening.
- **Business impact:** Browser XSS risking `localStorage` JWT theft (`S-07`), phishing abuse of platform Gmail domain, spreadsheet malware execution on staff machines, and broken CORS range headers.
- **Recommended solution:** Sanitize `InstructionsHtml` with `HtmlSanitizer` (allowlist only safe formatting tags), restrict `NotificationService` emails strictly to resolved registered platform users with HTML-encoded templates, neutralize CSV leading formula characters (`'`), add `CSP` (`default-src 'self'`), `X-Frame-Options`, `UseHsts()` behind TLS Nginx, validate MIME + re-encode images (e.g. `SkiaSharp`/`ImageSharp`), and expose safe range headers in CORS.
- **Files affected:** `ExamsController.cs`, `NotificationManagementService.cs`, `NotificationService\Services\EmailService.cs`, `EvaluationService.cs`, `QuestionService.cs`, `FilesController.cs`, `Program.cs`.
- **Risk of modification:** **Low.** Pure defensive sanitization and header additions.

---

### Finding S-10 [MEDIUM]: Account Enumeration, Non-Atomic Lockout Bypass, and Unpublished Result Leaks
- **Existing implementation:**
  - `ForgotPassword`, `ResendOtp`, `VerifyEmail` (`AuthenticationService.cs:155,327`) return explicit `"User not found."`; `CheckEmail` / `CheckUsername` allow unthrottled account enumeration; `LoginAsync` distinguishes locked/unverified/unapproved states and performs BCrypt timing check only when user exists (`L254`).
  - `HandleFailedLoginAttempt` (`L1374-1375`) computes `user.FailedLoginAttempts + 1` in memory without `$inc` — concurrent login bursts evade 5-attempt lockout!
  - `ResultsController` (`GetResult`, `GetFullReport`, `GetBreakdown`, `GetStudentRank`) & `ResultQueriesController` (`GetUserResults`, `GetAttemptResult`, `GetExamRanking`, `GetExamLeaderboard`) fail to consistently enforce `Result.Status == ResultStatus.Published` for students, leaking `PendingCalculation`, `AwaitingManualGrading`, and peer scores/`UserId`s.
- **Identified problem:** Attackers can enumerate valid student/teacher emails, bypass failed-login lockouts concurrently, and view unpublished or unfinalized grading/peer results.
- **Business impact:** Targeted credential-stuffing lists, brute-force password guessing resilience loss, and premature exposure of unmoderated exam scores/rankings.
- **Recommended solution:** Return generic `200 OK` responses on `ForgotPassword`/`ResendOtp` and normalized auth failure messages with dummy BCrypt work on unknown emails; use atomic `$inc` (`FindOneAndUpdate`) for `FailedLoginAttempts` and `OtpAttemptCount`; enforce `Status == Published` strictly for Student queries in `ResultService` and anonymize/restrict leaderboards to enrolled/exam-authorized participants when `ShowResultsImmediately` / published.
- **Files affected:** `AuthenticationService.cs`, `AuthController.cs`, `ResultsController.cs`, `ResultQueriesController.cs`, `EvaluationService.cs`.
- **Risk of modification:** **Low.** Confirm UI (`LoginPage.tsx`, `ForgotPasswordPage.tsx`, `ResultDetailPage.tsx`) handles generic messages and published status cleanly.
