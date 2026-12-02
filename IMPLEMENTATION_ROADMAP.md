# IMPLEMENTATION_ROADMAP.md

**Project:** ExamPlatform / ExamSolution  
**Target State:** Production-Grade Distributed Modular Monolith (Clean Architecture, DDD, Selective CQRS, Transactional Outbox & Selective Event-Driven Architecture) on Docker + Nginx + .NET 9 + MongoDB Replica Set + Redis supporting **1,000–5,000 Concurrent Examination Students**  
**Transformation Rule:** Incremental, phase-by-phase refactoring preserving existing public routes, business logic, data integrity, and frontend integrations  
**Audit Date:** 2026-11-29  

---

## 1. Target Solution Structure & Architectural Decisions

### 1.1 Target Repository & Project Structure
Transform the existing `backend/` solution incrementally (preserving namespace/assembly compatibility during transition rather than executing a big-bang rename):
```text
backend/
  ├── Host/
  │   └── ExamSolution.Api/            # Evolved from examsolution/ (Program.cs, Middleware, Composition Root)
  ├── BuildingBlocks/
  │   ├── Common/                      # Guard clauses, Result/Error types, Deterministic IDs, Clock (TimeProvider)
  │   ├── Abstractions/                # CQRS ICommand/IQuery/IDispatcher, DomainEvent, IntegrationEvent, Contracts
  │   ├── Security/                    # Resource ownership authZ, JWT/Session revocation, Media HMAC utilities, Sanitization
  │   ├── Persistence/                 # Shared MongoClient pooling, Replica Set UoW/Session, Index Registry, OutboxStore
  │   ├── Messaging/                   # In-process Event Bus, Outbox Dispatcher abstractions, Idempotent Consumer base
  │   └── Observability/               # Serilog structured logging, OpenTelemetry tracing/metrics, HealthChecks, CorrelationId
  ├── Modules/                         # Preserve legacy assembly/namespace shims until each module slice completes
  │   ├── Identity/                    # (AuthService) -> Domain, Application, Infrastructure, Presentation
  │   ├── Examination/                 # (ExamService)
  │   ├── QuestionBank/                # (QuestionBankService)
  │   ├── ExamAttempt/                 # (ExamAttemptService) [HIGHEST CONCURRENCY PRIORITY]
  │   ├── Assessment/                  # (ResultService)
  │   ├── Proctoring/                  # (ProctoringService)
  │   ├── Wallet/                      # (WalletService)
  │   ├── Enrollment/                  # (EnrollmentService)
  │   ├── Course/                      # (CourseService)
  │   ├── VideoClasses/                # (VideoClassesService)
  │   ├── Media/                       # (StorageService)
  │   ├── Notifications/               # (NotificationService)
  │   └── Analytics/                   # (AnalyticsService)
  ├── Workers/
  │   └── ExamSolution.Worker/         # Dedicated IHostedService process: Outbox, Grading, Expiry, Emails, CSV, Analytics
  ├── Tests/
  │   ├── UnitTests/
  │   ├── IntegrationTests/            # Testcontainers MongoDB Replica Set + Redis
  │   ├── ArchitectureTests/           # NetArchTest rules enforcing Domain/App/Infra/Module boundaries
  │   └── LoadTests/                   # k6 scenarios for 1,000 / 3,000 / 5,000 concurrent students
  ├── docker/                          # API Dockerfile, Worker Dockerfile, Nginx reverse proxy, Compose staging/prod
  ├── scripts/                         # Mongo RS init, deduplication/migration scripts, backup & PITR restore scripts
  └── ExamPlatform.sln
```

### 1.2 Key Architectural Choices (Aligned with Existing Codebase)
1. **CQRS Implementation (Native Lightweight Dispatcher vs. MediatR):** Introduce a zero-magic native `ICommand<TResult>`, `IQuery<TResult>`, `ICommandHandler<,>`, `IQueryHandler<,>` + `ICqrsDispatcher` with explicit pipeline decorators (Validation, Authorization, Idempotency, Logging) inside `BuildingBlocks/Abstractions` rather than pulling heavy MediatR runtime reflection unless multi-handler `INotification` complexity later justifies it. Avoid generic repositories hiding MongoDB `$inc`, `arrayFilters`, `$group`, and partial filters.
2. **Preserve Backward API Compatibility (`ExamSln` & Existing Integration Tests):** Every modified/redesigned flow (such as `PUT /api/v1/attempts/{attemptId}/responses/{questionId}`) preserves existing routes (`POST /api/v1/attempts/{attemptId}/questions/{questionId}/answer`) as delegating adapters during transition, updating `ExamSln` in lockstep before deprecating legacy routes.

---

## 2. Ten-Phase Transformation Execution Plan (`PHASE 0` – `PHASE 9`)

### PHASE 0: Repository Audit and Architecture Documentation *(CURRENT PHASE — COMPLETE)*
- **Scope:** Inspect `.sln`, all `.csproj`, `Program.cs`, `appsettings.json`, all 13 modules (controllers, models, services, hubs, MongoDB collections/indexes), host adapters, tests, and `ExamSln` React frontend. Produce all 6 audit documents without modifying source files.
- **Deliverables Completed:**
  - `ARCHITECTURE_AUDIT.md`, `MODULE_DEPENDENCY_MAP.md`, `DATABASE_SCHEMA_AUDIT.md`, `SECURITY_AUDIT.md`, `PERFORMANCE_AUDIT.md`, `IMPLEMENTATION_ROADMAP.md`.
- **Gate:** Audit & roadmap reviewed and approved before any Phase 1+ source changes begin.

---

### PHASE 1: `BuildingBlocks`, Dependency Injection & Clean Architecture Foundation + Secrets Hygiene *(COMPLETED & VERIFIED — 2026-11-29)*
- **Maps to Findings:** `A-01, A-02, A-09, A-10, D-01, S-01, S-09, P-07`
- **Status:** Implemented across `Directory.Build.props`, 6 `BuildingBlocks/*` projects, `examsolution` Host DI/middleware/health probes, `appsettings.Template.json`, all 13 `.csproj` `.NET 9` unifications, `Tests/ArchitectureTests`, and `BuildingBlocksUnitTests` + `Phase1_BuildingBlocks_Pipeline_And_HealthProbes_Work`. Verified `dotnet restore`, `dotnet build` (`0 Warning(s), 0 Error(s)`), `ArchitectureTests` (`6/6`), and `ExamPlatform.Tests` (`26/26`).
- **Core Changes:**
  1. Unify all `.csproj` target frameworks to **`net9.0`** via `Directory.Build.props` + `Directory.Packages.props`; convert non-host modules off `Sdk="Microsoft.NET.Sdk.Web"` cleanly where separation starts.
  2. Scrub plaintext credentials from `backend\examsolution\appsettings.json` (`MongoDb:ConnectionString`, `Jwt:Key`, `InternalAuth:ServiceKey`, `SmtpSettings:AppPassword`), rotate exposed secrets, require environment-injected secrets with startup validation rejecting `"SET_VIA_ENV"` / short keys.
  3. Create `BuildingBlocks/{Common,Abstractions,Security,Persistence,Messaging,Observability}`:
     - `ICommand`/`IQuery` lightweight CQRS abstractions & FluentValidation pipeline
     - Shared `IMongoDbContextFactory` / `MongoClientSettings` pool tuning (`MaxConnectionPoolSize=500`, `WriteConcern.WMajority`, `RetryWrites=true`) & `IUnitOfWork` (Replica Set `IClientSessionHandle`)
     - Central async `MongoIndexRegistryHostedService` replacing `.GetAwaiter().GetResult()` constructors and silent `catch` blocks (`D-01`)
     - `UseForwardedHeaders()`, strict security headers (`HSTS`, `CSP`), CORS `WithExposedHeaders("Content-Range", "Accept-Ranges", "Content-Disposition")`, RFC 7807 `ProblemDetails` in `GlobalExceptionMiddleware`, replacing `Console.WriteLine` middleware with `Serilog`
     - Shared `IResourceAuthorizationService` / `TimeProvider` abstractions and initial `ArchitectureTests` project enforcing Clean Architecture & module boundary rules.
- **Exit Gate:** `dotnet restore && dotnet build`, `UnitTests`, `ArchitectureTests`, and `IntegrationTests` pass against local/Testcontainers Mongo RS; zero plaintext secrets in repo.

---

### PHASE 2: Refactor `Identity`, `Examination` and `QuestionBank` Modules *(COMPLETED & VERIFIED — 2026-11-29)*
- **Maps to Findings:** `S-02, S-04, S-06, S-07, S-09, S-10, A-03, A-06, D-02, D-03, D-06, D-07, P-02, P-08`
- **Status:** Implemented across `AuthService` (`IdentityDomainRules`, `IReferralRewardHandler`, `User`, `TotpHelper`, `AuthenticationService`, `UserService`, `RoleService`, `AuthController`, `UserController`, `MongoDbService`), `ExamService` (`ExamModulePorts`, `ExamDomainRules`, `ExamAuthorizationHelper`, `Exam`, `ExamSeries`, `ExamManagementService`, `ExamSeriesManagementService`, all 7 exam controllers, `MongoDbService`), `QuestionBankService` (`QuestionDomainRules`, `Question`, `QuestionService`, `QuestionsController`, `MongoDbService`), coordinated `ExamSln` frontend (`auth.types.ts`, `exam.types.ts`, `auth.api.ts`, `attempts.api.ts`, `LoginPage.tsx`, `ExamAttemptPage.tsx`, `ExamDetailPage.tsx`), and Phase 2 unit + integration tests (`UnitTests.cs`, `ApiIntegrationTests.cs`). Verified `npm run typecheck; npm run build`, `dotnet build ExamPlatform.sln -c Release --no-restore` (`0 Warning(s), 0 Error(s)`), `ArchitectureTests` (`6/6`), and `ExamPlatform.Tests` (`29/29`).
- **Core Changes:**
  1. **Identity (`AuthService`):**
     - Split `AuthenticationService.cs` (1,412 LOC) into CQRS handlers + `Domain` `User`/`Role`/`UserSession` aggregates.
     - **Security fixes (`S-02, S-07, S-10`):** Issue signed short-lived `MfaChallengeToken` from `Login` and require it on `/mfa/challenge` & `/mfa/recovery-codes/verify`; hash recovery codes + encrypt TOTP secrets + track `LastTotpStep` against replay; close all rate-limit bypasses (`email/verify`, `email/resend-verification`, `refresh-token`, `mfa/*`); fix `SuperAdmin` creation/rename escalation; revoke sessions + check security-stamp revocation on password/role/MFA changes; normalize `ForgotPassword`/`ResendOtp` messages against user enumeration; fix `HandleFailedLoginAttempt` with atomic `$inc`.
     - **DB fixes (`D-02, D-03, D-04`):** Add `EmailNormalized` & `UserNameNormalized` fields + unique index (eliminating `.ToLower()` `COLLSCAN`); extract embedded `User.Sessions` into `user_sessions` collection indexed by `RefreshTokenHash` + TTL.
  2. **Examination (`ExamService`):**
     - Split `ExamManagementService.cs` into Domain aggregate (`Exam`, `ExamSection`, state machine transitions `Draft -> Published -> Scheduled -> Active -> Completed -> Archived`) & CQRS handlers (`CreateExamCommand`, `PublishExamCommand`, etc.).
     - **Security/Integrity (`S-04, S-06, S-09`):** Enforce `CreatedBy`/`Admin` ownership checks across all 7 controllers (`Exams`, `ExamQuestions`, `ExamSections`, `ExamCandidates`, `ExamVersions`, `ExamAnalytics`, `ExamSeries.AddExam` monetization bypass); strip `QuestionIds` & `Sections[*].QuestionIds` from student-facing `GET /exams/{id}` and `GET /exams/{id}/sections`; sanitize `InstructionsHtml`; replace raw `[FromBody] Exam`/`object` endpoints with typed validated DTOs.
     - **Concurrency (`P-02, D-02, D-06`):** Add unique `ExamId`/`SeriesId` indexes, atomic `$inc` version counters in `CreateNewVersion`, and canonical `ExamId` resolution on all sub-endpoints.
  3. **QuestionBank (`QuestionBankService`):**
     - Decompose `QuestionService.cs` (2,174 LOC) into typed Domain/Application/Infrastructure slices & shared `QuestionBank.Contracts` (replacing `List<object>` and duplicated DTOs in `Exam.cs`).
     - Lock `POST /api/v1/questions/bulk` to `Teacher,Admin,SuperAdmin` once `ExamAttemptPage` uses `/attempts/{attemptId}/questions`; enforce ownership on `archive`/`publish`/`versions`/`options`/`bulk-publish`/`export`/`review` and enforce maker-checker rule (prevent self-approval); neutralize CSV formula injection (`=`, `+`, `-`, `@`); fix `DifficultyId` ID vs Name bug & dropped `Tags`; stream CSV parsing enforcing row cap *before* LOH allocation; fix `$text` search vs regex scan & use `$sample`/projected IDs for random generation.
- **Exit Gate:** Build & unit/integration/security tests verify MFA token requirement, zero cross-teacher IDORs, non-blocking CSV bounds, `$text`/index query plans, and full exam creation/import preservation.

---

### PHASE 3: Refactor `ExamAttempt` and Implement Reliable Autosave, Timer & Submission *(COMPLETED & VERIFIED — 2026-11-29)*
- **Maps to Findings:** `S-04, S-06, D-02, D-04, D-06, D-07, D-08, P-02, P-03, P-06, A-05, A-07, M-07`
- **Status:** Implemented across `ExamAttemptService` (`AttemptModulePorts`, `AttemptDomainRules`, `ExamAttempt` / `AttemptResponse` / `AttemptActivityLog`, `MongoDbService` unique partial & CAS indexes, `AttemptManagementService` atomic response CAS & transactional Outbox, `AttemptExpirationHostedService`, `AttemptsController`), host [`Program.cs`](file:///f:/New_folder/examsln_v2/backend/examsolution/Program.cs) + [`CrossModuleAdapters.cs`](file:///f:/New_folder/examsln_v2/backend/examsolution/Services/CrossModuleAdapters.cs), `ExamSln` (`useExamAttemptStore.ts`, `ExamAttemptPage.tsx`, `attempts.api.ts`, `exam.types.ts`), and Phase 3 tests (`UnitTests.cs`, `ApiIntegrationTests.cs`). Verified `npm run typecheck; npm run build` (`✓ 1863 modules transformed`), `dotnet restore`, `dotnet build ExamPlatform.sln -c Release --no-restore` (`0 Warning(s), 0 Error(s)`), `ArchitectureTests` (`6/6`), and `ExamPlatform.Tests` (`31/31`).
- **Core Changes:**
  1. **Attempt Domain State Machine & Canonical Identity:**
     - Introduce target lifecycle enum & state transition rules: `Created`, `InProgress`, `Submitting`, `Submitted`, `ResultPending`, `Evaluated`, `Expired`, `Cancelled` (keeping `Paused`/`Terminated`/`Invalidated` migration compatibility if present in legacy rows).
     - Store canonical `Exam.ExamId` (`EXM-...`), authoritative `StartedAt`, `ExpiresAt` (calculated server-side from `DurationMinutes + ExtraTimeGrantedMinutes`, capped at `ScheduledEndTime + GracePeriodMinutes`), and frozen `ExamSnapshot` (`AllowedQuestionIds`, `Grading`, `Settings`).
     - Enforce unique partial index `(ExamId, StudentId)` on active statuses (`Created`, `InProgress`, `Paused`, `Submitting`) and enforce `MaxAttempts` / schedule bounds cleanly.
  2. **Reliable Per-Question Autosave (`PUT /api/v1/attempts/{attemptId}/responses/{questionId}`):**
     - Preserve legacy `POST /api/v1/attempts/{attemptId}/questions/{questionId}/answer` routing into the same `SaveResponseCommand` handler during transition.
     - Authenticate student -> verify `attempt.StudentId == userId` -> verify `questionId ∈ attempt.AllowedQuestionIds` (closing cross-exam injection!) -> verify active status & `DateTime.UtcNow <= attempt.ExpiresAt` -> store individually in **`attempt_responses`** (`Id`, `AttemptId`, `StudentId`, `ExamId`, `QuestionId`, `Answer`, `Revision`, `ClientRequestId`, `CreatedAt`, `UpdatedAt`) with unique indexes `(AttemptId, QuestionId)` and sparse unique `(AttemptId, ClientRequestId)`.
     - Use atomic conditional compare-and-set (`Revision > currentRevision || ClientRequestId match -> idempotent replay`) so stale/out-of-order/retry requests never overwrite newer saved answers; extract `ActivityLog` into append-only `attempt_activity_logs` collection.
  3. **Authoritative Server Timer & Idempotent Submission (`POST /api/v1/attempts/{attemptId}/submit`):**
     - Restrict `/pause` & `/resume` to Staff/Proctors (or exam-configured rules) using atomic status preconditions.
     - Return `serverUtcNow`, `expiresAt`, and `remainingSeconds` from `attempt` directly without reading `Exam` on every tick; implement server deadline enforcement and background auto-expiry transition to `Expired`.
     - Make `SubmitExamCommand` idempotent via atomic conditional transition `InProgress -> Submitting -> Submitted` + durable Outbox event (`AttemptSubmittedIntegrationEvent`) inside a MongoDB Replica Set transaction (preserving synchronous instant objective result availability where `ShowResultsImmediately` is configured cleanly without blocking on SMTP).
  4. **Frontend Exam Resilience (`ExamSln`):**
     - Load questions via `GET /api/v1/attempts/{attemptId}/questions` (never `/questions/bulk`); introduce **Zustand** local exam recovery store tracking `revision`, `clientRequestId` (UUID), local offline buffer, network `online/offline` state, and explicit save badges (`Saving...` / `Saved at HH:mm:ss` / `Offline queued — will retry`), never displaying `"Saved"` until HTTP 200 ACK returns; debounce answer saves & coalesce tab-switch telemetry; synchronize countdown using `serverUtcNow` offset; enforce duplicate submit lock.
- **Exit Gate:** Concurrent stress integration tests verify zero duplicate active attempts, stale revision rejection, idempotent `ClientRequestId` replay, cross-exam `questionId` rejection (`400`), authoritative server expiration rejection, and crash/refresh recovery.

---

### PHASE 4: Refactor `Assessment` (`ResultService`), `Proctoring` and `SignalR` Scaling — ✅ Completed (2026-11-29)
- **Maps to Findings:** `S-06, S-08, S-10, D-02, D-04, D-06, D-07, P-01, P-03, P-04, P-05, A-05, A-06`
- **Core Changes:**
  1. **Assessment (`ResultService`):**
     - Fix scoring bugs (`MultipleCorrect` empty `SelectedOptions`, `NegativeMarks` when disabled, explicit `PassingMarks == 0`, persisting `Percentage`, `ReopenAttempt` invalidation, `ChangeStatusAsync` respecting `AwaitingManualGrading`).
     - Use atomic positional element updates + optimistic `Version` CAS for `GradeQuestionAsync` syncing back to `ExamAttempt`; enforce unique `(ResultId)` and `(VerificationCode)` on `certificates`, redact PII on anonymous verification, enforce `ResultStatus == Published` strictly for Student queries, sanitize CSV exports with `CsvSecuritySanitizer.EscapeCell`, and replace full-exam `.ToListAsync()` rank scans with indexed `CountDocumentsAsync`.
  2. **Proctoring & SignalR Scaling (`ProctoringService`, `NotificationHub`, `LiveClassHub`):**
     - Offload inline Base64 `Snapshots` out of `ProctoringSession` into `StorageService` + dedicated `proctoring_snapshots` metadata collection (signed HMAC ticket URLs on read; zero image blobs in MongoDB) and extract full violation audit logs into `proctoring_logs` indexed by `(SessionId, Timestamp)` and `(AttemptId, Timestamp)`.
     - Use single-source-of-truth risk calculation for logged violations (`NetworkDisconnect` excluded from cheating risk inflation), replace synthetic `Task.Delay(100)` + `new Random(...)` with deterministic frame validation, and enforce attempt ownership on `StartProctoring` and hub methods (`ProctoringHub`, `LiveClassHub` `ShareScreen` teacher role + paid-course enrollment check, `NotificationHub` claim guard).
     - **SignalR Multi-Instance Scale:** Wire optional `AddStackExchangeRedis` backplane (`Redis:ConnectionString`) + bounded message size (`1 MB`) in `Program.cs`, switch `ExamSln\src\lib\signalr.ts` from forced `LongPolling` to `WebSockets | LongPolling`, and isolate live video frames exclusively to `monitoring_{sessionId}` subscribers.
- **Exit Gate (Verified):** `0` Warnings / `0` Errors Release build; `ArchitectureTests` `6/6` passed; `ExamPlatform.Tests` `33/33` passed (including concurrent manual grading CAS, unpublished result gating, anonymized certificate verify, attempt reopen result/certificate revocation, snapshot offload + ticket signing, attempt hijack blocking, and real `HubConnection` SignalR authorization tests); `ExamSln` `npm run typecheck` + `npm run build` passed.

---

### PHASE 5: Refactor `Wallet`, `Enrollment` and Transactional Financial Consistency — ✅ Completed (2026-11-29)
- **Maps to Findings:** `M-01, M-02, M-06, M-07, S-03, D-02, D-06, D-07, D-08`
- **Core Changes:**
  1. **Break Compile-Time Coupling:** Removed `CourseService` & `WalletService` `<ProjectReference>`s from `EnrollmentService.csproj`; wired clean module ports (`IWalletPaymentPort`, `ICoursePurchaseCatalog`, `IExamPurchaseCatalog`, `ICourseEnrollmentLookup` via `CrossModuleAdapters.cs`); retired dead `WalletServiceClient`; tightened `ModularArchitectureTests` to enforce zero cross-module compile dependencies across all 13 modules; and locked down `InternalWalletController` (hiding from Swagger + enforcing `>= 16`-char internal service key).
  2. **Financial ACID Guarantees (`Wallet` & `Enrollment`):**
     - Added unique indexes on `wallets.UserId`, scoped `(UserId, IdempotencyKey)` on `wallet_transactions`, `referrals.ReferredUserId`, `enrollments.(UserId, CourseId)`, `exam_enrollments.(UserId, ExamId)`, and `exam_series_enrollments.(UserId, SeriesId)`, plus `wallet_outbox` & `enrollment_outbox`.
     - Replaced `DebitAsync` insert-before-balance-check (`S-03`) with MongoDB Replica Set `IUnitOfWork` transactions (`MongoUnitOfWork.CurrentSession`) executing conditional `Balance >= amount` deduction, ledger entry, enrollment upsert, and `EnrollmentActivatedIntegrationEvent` / `WalletDebitedIntegrationEvent` / `ReferralRewardedIntegrationEvent` outbox records atomically (`WalletDomainRules.ComputeLedgerBalance` invariant preserved).
     - Executed dual 100-coin referral rewards (`CreditReferralBonusPairAsync`) in a single atomic transaction; added cycle-versioned `PurchaseCount` keys (`_v{cycle}`) so expired enrollments require fresh payment; rejected `DiscountCoursePrice > CoursePrice` on course creation/patch; and aligned `CoursesController` + `EnrollmentController` `CheckAccess` parity.
- **Exit Gate (Verified):** `0` Warnings / `0` Errors Release build; `ArchitectureTests` `6/6` passed (zero peer module refs across all 13 modules); `ExamPlatform.Tests` `35/35` passed (including 50-thread concurrent `Task.WhenAll` double-spend test confirming `1` debit / `40m` balance / `Sum(Credits) - Sum(Debits) == Balance`, renewal billing verification, pricing & access parity checks, and locked internal wallet endpoint); `ExamSln` `npm run typecheck` + `npm run build` passed.

---

### PHASE 6: Refactor `Course`, `VideoClasses`, `Media`, `Notifications` and `Analytics` — ✅ Completed (2026-11-30)
- **Maps to Findings:** `A-06, M-03, M-07, S-05, S-06, S-09, D-03, D-04, D-05, D-06, D-07, P-04, P-05, P-08`
- **Core Changes:**
  1. **YouTube-Only Video Delivery (`Course`, `VideoClasses`, `Media`, `ExamSln`):** Enforced YouTube-only video URL validation & canonical/privacy embed generation via [`YouTubeUrlHelper`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Security/YouTubeUrlHelper.cs) (`youtube-nocookie.com/embed/{id}?rel=0&modestbranding=1`) and frontend [`youtube.ts`](file:///f:/New_folder/examsln_v2/ExamSln/src/lib/youtube.ts); disabled `/api/v1/Files/upload-course-video` (`400 BadRequest`) and video extensions in `LocalStorageService`; removed video upload UI and HTML5 `<video>` fallback in `ExamSln`.
  2. **Course & VideoClasses Hardening:** Enforced `CreatedBy`/`InstructorIds`/`InstructorId` ownership on course/section/curriculum/chapter/lesson/live-class mutations and `LiveClassHub` instructor actions; prevented duplicate-ID reorder data loss via `CourseDomainRules`; added optimistic `Version` concurrency on `Course`; redacted locked `ContentUrl` / `VideoUrl` across list/search/section/lesson endpoints; prevented silent free-enrollment bypass in `ProgressTrackingService.UpdateLessonProgressAsync`; extracted `live_class_messages` (`LiveClassChatRecord`) with `-200` array slicing; migrated `CourseService.Services.MongoDbService` and `VideoClassesService.Services.MongoDbService` to `IMongoIndexDefinitionProvider`.
  3. **Media Protection (`StorageService`):** Dedicated `MediaTicket:SecretKey` support (with fallback to `Jwt:Key`); closed `hasJwtAuth` bypass in `FilesController.DownloadLocalFile` (non-`profiles` files require valid HMAC ticket bound to authenticated caller `userId`); added `media_assets` (`MediaAsset`) tracking to enforce owner/Admin-only `delete-file`; switched `GcsStorageService` and `GoogleDriveStorageService` to direct streaming and private-by-default ACLs (`CS0618` resolved via `CredentialFactory`).
  4. **Notifications & Analytics Decoupling + Shared Multi-Page PDF:** Replaced `NotificationService` `UsersDatabase` cross-DB queries with `INotificationRecipientDirectory` + `notification_recipients` collection, removed `Teacher` IDOR on `MarkAsRead`/`DeleteNotification`, normalized `Notification.Data` (`Dictionary<string, string>`), fixed partial preference `$set` + channel filtering, and added compound + TTL indexes; removed all 9 direct `BsonDocument` cross-DB handles from `AnalyticsService`, added `IAnalyticsSourcePort` + `AnalyticsSourcePortAdapter` with server-side MongoDB aggregations and `exam_analytics_projections` / `student_analytics_projections` / `platform_analytics_projections`, added `/analytics/users/{userId}/overview` & `/analytics/exams/{examId}/summary`, enforced owner/Admin scoping on `ReportsController`, and consolidated multi-page PDF 1.4 generation into shared `BuildingBlocks.Common.PdfDocumentBuilder`. Upgraded `MongoIndexRegistryHostedService` to bounded parallel index creation (`MaxDegreeOfParallelism = 4`).
- **Exit Gate (Verified):** `0` Warnings / `0` Errors Release build; `ArchitectureTests` `6/6` passed (`0` cross-module compile dependencies); `ExamPlatform.Tests` `37/37` passed (including `YouTubeUrlHelper`, multi-page `PdfDocumentBuilder`, updated YouTube-only `ProtectedMedia_CoursePdfsAndVideos...`, and `Phase6_Hardening_Ownership_Decoupling_And_AnalyticsTests`); `ExamSln` `npm run typecheck` + `npm run build` passed.

---

### PHASE 7: Redis Distributed Caching, `ExamSolution.Worker` & Transactional Outbox Pattern — ✅ Completed (2026-11-30)
- **Maps to Findings:** `A-05, A-07, A-08, M-03, P-01, P-02, P-03, P-04, P-05`
- **Core Changes:**
  1. **Shared Composition Root (`Host/ExamPlatform.HostComposition`) & Dedicated `Workers/ExamSolution.Worker` Process:**
     - Extracted cross-module adapters, `AddExamPlatformModules()`, and `AddExamPlatformBackgroundWorkers()` into [`HostModuleRegistrationExtensions.cs`](file:///f:/New_folder/examsln_v2/backend/Host/ExamPlatform.HostComposition/HostModuleRegistrationExtensions.cs), enabling zero-duplication execution in both [`examsolution/Program.cs`](file:///f:/New_folder/examsln_v2/backend/examsolution/Program.cs) (controlled by `Worker:RunBackgroundWorkersInApiHost`, default `true`) and standalone [`Workers/ExamSolution.Worker/Program.cs`](file:///f:/New_folder/examsln_v2/backend/Workers/ExamSolution.Worker/Program.cs) (`WorkerHostFactory`).
     - Added [`OutboxProcessorWorker.cs`](file:///f:/New_folder/examsln_v2/backend/Host/ExamPlatform.HostComposition/Workers/OutboxProcessorWorker.cs), [`AttemptExpirationWorker.cs`](file:///f:/New_folder/examsln_v2/backend/Host/ExamPlatform.HostComposition/Workers/AttemptExpirationWorker.cs), and [`BackgroundJobWorker.cs`](file:///f:/New_folder/examsln_v2/backend/Host/ExamPlatform.HostComposition/Workers/BackgroundJobWorker.cs).
  2. **Transactional Outbox, Inbox Deduplication & Dead-Letter Queue (`BuildingBlocks` + Modules):**
     - Added [`MongoOutboxProcessor.cs`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Persistence/MongoOutboxProcessor.cs), [`InboxAndDeadLetter.cs`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Persistence/InboxAndDeadLetter.cs), and [`OutboxWakeupSignal.cs`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Messaging/OutboxWakeupSignal.cs) (`ChannelOutboxWakeupSignal`) for atomic `FindOneAndUpdateAsync` claim (`LockedUntilUtc`), crashed stale-lease recovery, unique `(MessageId, ConsumerName)` `processed_messages` inbox deduplication, exponential backoff + jitter, `dead_letter_outbox` routing, and graceful cancellation lease release.
     - Wired durable outbox dispatch & wakeup across `ExamAttemptService`, `NotificationService` (`notification_outbox`), `WalletService`, and `EnrollmentService`.
  3. **Durable Background Job Offloading (`MongoBackgroundJobQueue`):**
     - Offloaded heavy/blocking work off HTTP request threads onto [`MongoBackgroundJobQueue.cs`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Persistence/MongoBackgroundJobQueue.cs): queued SMTP email dispatch (`EmailStatus = Pending`), async bulk notifications (`?asyncMode=true` or `>50` users + `GET /api/v1/notifications/bulk/jobs/{jobId}`), async CSV question import (`?asyncMode=true` -> `202 Accepted` + `GET /api/v1/questions/import/jobs/{jobId}`), debounced exam/platform analytics projection updates (`AnalyticsProjectExam` / platform refresh), certificate PDF pre-generation (`CertificatePregenerate`), and `ProctoringRiskRollup` on session end.
  4. **Resilient Redis Caching, Security Stamps & Distributed Rate Limiting:**
     - Registered lazy non-blocking `IConnectionMultiplexer` (`AbortOnConnectFail = false`), SignalR Redis backplane, [`ResilientRedisCache.cs`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Persistence/ResilientRedisCache.cs) (`IPlatformCache` with single-flight lock + circuit breaker + local `IMemoryCache` fallback), `RedisReadinessHealthCheck` (`HealthStatus.Degraded`), and [`DistributedRateLimitingMiddleware.cs`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Observability/DistributedRateLimitingMiddleware.cs) for `"auth"` policy endpoints.
     - Implemented caching for published exam definitions (`exam:def:{examId}`), generation-tokenized question bundles (`qb:v{gen}:bundle:{hash}`), `User.SecurityStamp` (`sst` JWT claim + `JwtBearerEvents.OnTokenValidated` via [`AuthSecurityStampService.cs`](file:///f:/New_folder/examsln_v2/backend/Modules/AuthService/Services/AuthSecurityStampService.cs) + `auth:sec:{userId}`) & RBAC permissions (`auth:perms:v{gen}:{userId}`), throttled proctoring heartbeats (`proctor:hb:{sessionId}` / `POST /api/v1/proctoring/session/{sessionId}/heartbeat`), and cached certificate PDFs (`cert:pdf:{cert.Id}`). MongoDB remains authoritative for answers, attempts, results, wallet ledger, and enrollments.
- **Exit Gate (Verified):** Covered by [`Phase7WorkerArchitectureTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ArchitectureTests/Phase7WorkerArchitectureTests.cs), [`BuildingBlocksUnitTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ExamPlatform.Tests/BuildingBlocksUnitTests.cs), and [`Phase7IntegrationTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ExamPlatform.Tests/Phase7IntegrationTests.cs) (Exam/Question cache hit & write invalidation, immediate JWT `SecurityStamp` rejection on `/api/v1/auth/revoke-all-tokens` & deactivation, Redis outage graceful degradation, distributed rate limiting, slow-SMTP stall isolation on submit, crash recovery + inbox idempotency + dead-letter archival, and async CSV/analytics/certificate/proctoring background jobs) alongside clean full-solution verification below.

---

### PHASE 8: Docker, Nginx, Monitoring, CI/CD & Backups — ✅ Implemented & Verified (2026-11-30)
- **Maps to Findings:** `A-08, A-10, P-01, P-07, P-08`
- **Core Changes:**
  1. **Containers & Reverse Proxy (`docker/`):** Non-root multi-stage Dockerfiles ([`api.Dockerfile`](file:///f:/New_folder/examsln_v2/backend/docker/api.Dockerfile) `app` UID `1654`, [`worker.Dockerfile`](file:///f:/New_folder/examsln_v2/backend/docker/worker.Dockerfile) `app` UID `1654`, [`frontend.Dockerfile`](file:///f:/New_folder/examsln_v2/backend/docker/frontend.Dockerfile) `nginx` UID `101`), pinned images (`mcr.microsoft.com/dotnet/aspnet:9.0`, `mongo:8.0`, `redis:7-alpine`, `nginx:1.27-alpine`, `prom/prometheus:v3.2.1`, `grafana/grafana:11.5.2`), [`docker-compose.yml`](file:///f:/New_folder/examsln_v2/backend/docker/docker-compose.yml) & [`docker-compose.staging.yml`](file:///f:/New_folder/examsln_v2/backend/docker/docker-compose.staging.yml) with `internal: true` MongoDB RS & Redis network isolation, [`nginx.conf`](file:///f:/New_folder/examsln_v2/backend/docker/nginx/nginx.conf) (TLS termination, WebSocket `/hubs/*` `ip_hash`, rate/connection guards, `X-Forwarded-For`, external `404` on `/metrics`/`/swagger`, internal `X-Accel-Redirect` `/_internal_storage/` matched to [`FilesController.cs`](file:///f:/New_folder/examsln_v2/backend/Modules/StorageService/Controllers/V1/FilesController.cs)), plus API/Worker template DB parity fixes.
  2. **Observability (`BuildingBlocks/Observability` & `BuildingBlocks/Common`):** DI-scoped `Serilog` with `SensitiveDataMaskingEnricher` + `SensitivePropertyDestructuringPolicy`, `CorrelationIdMiddleware`, `OpenTelemetry` `1.18.0` tracing/metrics + `/metrics` Prometheus exporter, zero-dependency `ExamPlatformTelemetry` (`Meter`/`ActivitySource` across Mongo writes, Redis ops, SignalR hubs, autosave & submit outcomes), `PlatformMetricsCollectorService`, `WorkerObservabilityServer`, [`alerts.yml`](file:///f:/New_folder/examsln_v2/backend/docker/monitoring/alerts.yml), and provisioned Grafana [`examplatform-overview.json`](file:///f:/New_folder/examsln_v2/backend/docker/monitoring/grafana/dashboards/examplatform-overview.json).
  3. **Backups & Scripts (`scripts/`):** Automated `--oplog --gzip` RS backup ([`backup-mongo.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/backup-mongo.sh)) with S3/rclone sync, SHA-256 verification & restore ([`restore-mongo.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/restore-mongo.sh)), [`smoke-test.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/smoke-test.sh), [`rolling-deploy.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/rolling-deploy.sh), and [`ROLLING_DEPLOY_AND_RESTORE_RUNBOOK.md`](file:///f:/New_folder/examsln_v2/backend/scripts/ROLLING_DEPLOY_AND_RESTORE_RUNBOOK.md).
  4. **GitHub Actions CI/CD (`.github/workflows/`):** [`ci-cd.yml`](file:///f:/New_folder/examsln_v2/backend/.github/workflows/ci-cd.yml) (`restore -> build -> NuGet vulnerability audit -> ArchitectureTests -> Integration/UnitTests -> compose config validation -> Docker build + Trivy scan -> staging deploy & smoke tests -> manual-approval production rolling deploy`) and [`frontend-ci-cd.yml`](file:///f:/New_folder/examsln_v2/ExamSln/.github/workflows/frontend-ci-cd.yml).
- **Exit Gate (Verified Scope):**
  - Covered by [`Phase8InfrastructureArchitectureTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ArchitectureTests/Phase8InfrastructureArchitectureTests.cs) & [`Phase8ObservabilityTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ExamPlatform.Tests/Phase8ObservabilityTests.cs) plus full solution build/tests below and `docker compose config --quiet`.
  - Live Docker Compose rehearsal verified: non-root image builds & UIDs, healthy startup of 3-node Mongo `rs0` (`PRIMARY+2 SECONDARY`), Redis, 2 API replicas, Worker, Frontend, Nginx, Prometheus (`api-1`, `api-2`, `worker` targets `UP`), Grafana (`examplatform-overview` provisioned), HTTP->HTTPS `301`, TLS health `200`, blocked external `/metrics`/`/swagger` (`404`), and `mongodump --oplog` + `mongorestore --drop --oplogReplay` (`0` failures).
  - **Open item for staging/Phase 9 host:** Local Windows Docker Desktop daemon exited (`Docker Desktop is unable to start`) before executing the live `api-1` rolling restart during an active SignalR attempt; added `MONGO_WIREDTIGER_CACHE_GB=0.5` cap to reduce multi-node memory pressure and scheduled live rolling-restart rehearsal on staging / Phase 9 `k6` chaos run.

---

### PHASE 9: Load Testing (`k6`), Security Testing & 5,000-Student Production Readiness Sign-Off (Harness & Security/Concurrency Suites Implemented; Live 5k Cluster Run PENDING Docker/k6 Host)
- **Maps to Findings:** `S-01..S-10, P-01..P-08`
- **Core Changes Implemented:**
  1. Built repeatable `Tests/LoadTests/` **`k6`** suite ramping **1,000 -> 3,000 -> 5,000 concurrent virtual exam students** ([`full-exam-5k.js`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/scenarios/full-exam-5k.js), [`signalr-hubs-5k.js`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/scenarios/signalr-hubs-5k.js), [`exam-client.js`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/lib/exam-client.js), [`signalr-ws.js`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/lib/signalr-ws.js), [`seed-loadtest.cjs`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/scripts/seed-loadtest.cjs), [`docker-compose.k6.yml`](file:///f:/New_folder/examsln_v2/backend/docker/docker-compose.k6.yml)):
     - Simultaneous login + token refresh
     - Simultaneous exam start (`T=0`) + question fetch
     - Sustained autosave (`PUT /attempts/{id}/responses/{qId}` with revisions & offline retry replay) + question navigation
     - SignalR WebSocket connections (`ProctoringHub` + `NotificationHub`)
     - Simultaneous exam submissions (`T=End`)
     - **Chaos suite:** [`chaos-exam-5k.js`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/chaos/chaos-exam-5k.js) + [`chaos-kill-api.sh`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/chaos/chaos-kill-api.sh), [`chaos-drop-redis.sh`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/chaos/chaos-drop-redis.sh), [`chaos-mongo-stepdown.sh`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/chaos/chaos-mongo-stepdown.sh), and [`run-phase9-suite.sh`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/run-phase9-suite.sh).
  2. Implemented & ran automated OWASP/security & concurrency verification suites ([`Phase9OwaspSecurityTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ExamPlatform.Tests/Phase9OwaspSecurityTests.cs), [`Phase9ConcurrencyInvariantTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ExamPlatform.Tests/Phase9ConcurrencyInvariantTests.cs), [`Phase9VerificationTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ArchitectureTests/Phase9VerificationTests.cs)) covering cross-module IDOR & role escalation, MFA bypass attempts, brute-force lockout + JWT invalidation, XSS & CSV formula neutralization, NoSQL metacharacter search handling, unauthorized media/traversal protection, 30x parallel wallet double-spend prevention, parallel out-of-order autosaves/replays, simultaneous submissions, and overdue deadline recovery.
- **Mandatory Acceptance Sign-Off Status (Never Claim 5k Capacity Until Observed Passing):**
  - **[Verified in Integration/Concurrency Tests]** **0** lost acknowledged exam answers (parallel out-of-order revisions + idempotent replays)
  - **[Verified in Concurrency Tests]** **0** duplicate wallet deductions or free purchases (30 parallel debits against 100-coin balance)
  - **[Verified in Concurrency Tests]** **0** duplicate final submissions or missed deadline expirations (5 parallel submits per attempt -> 1 `ExamResult`; `ProcessExpiredAttemptsAsync` recovery)
  - **[Verified in OWASP Security Matrix]** **0** unauthorized cross-student / cross-teacher / privilege-escalation / unpublished-result data leaks
  - **[PENDING — Live Cluster Execution Required]** Measured 1,000 -> 3,000 -> 5,000 VU `k6` p95/p99 latency & chaos SLA sign-off (`Autosave p95 < 80 ms`, `Exam Start p95 < 300 ms`, `Submit p95 < 150 ms`, `0% 5xx` during normal & rolling restart tests) was **NOT executed locally** because `k6` is not installed and the local Docker Desktop daemon was stopped (`npipe:////./pipe/dockerDesktopLinuxEngine` unavailable). Run [`run-phase9-suite.sh`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/run-phase9-suite.sh) against a live Docker/staging cluster and complete [`PRODUCTION_READINESS_SIGNOFF_TEMPLATE.md`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/PRODUCTION_READINESS_SIGNOFF_TEMPLATE.md) before signing off on 5,000-student production capacity.

---

## 3. Mandatory Per-Phase Verification Protocol (Phases 1–9)
At the completion of **every single phase** before advancing:
1. List every created and modified file.
2. Document exact architectural changes and any schema/API compatibility risks.
3. Run: `dotnet restore`, `dotnet build`, `UnitTests`, `ArchitectureTests`, and relevant `IntegrationTests`.
4. Fix 100% of compiler warnings/errors or test regressions.
5. Update `ARCHITECTURE_AUDIT.md`, `MODULE_DEPENDENCY_MAP.md`, `DATABASE_SCHEMA_AUDIT.md`, and `IMPLEMENTATION_ROADMAP.md` to reflect actual implemented state.
