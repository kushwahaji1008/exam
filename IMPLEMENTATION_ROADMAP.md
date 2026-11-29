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

### PHASE 4: Refactor `Assessment` (`ResultService`), `Proctoring` and `SignalR` Scaling
- **Maps to Findings:** `S-06, S-08, S-10, D-02, D-04, D-06, D-07, P-01, P-03, P-04, P-05, A-05, A-06`
- **Core Changes:**
  1. **Assessment (`ResultService`):**
     - Fix scoring bugs (`MultipleCorrect` empty `SelectedOptions`, `NegativeMarks` when disabled, explicit `PassingMarks == 0`, persisting `Percentage`, `ReopenAttempt` invalidation, `ChangeStatusAsync` respecting `AwaitingManualGrading`).
     - Use atomic updates for `GradeQuestion` + Outbox/event sync back to `ExamAttempt` (`ResultEvaluatedEvent` / `ManualGradeUpdatedEvent`); enforce unique `(ResultId)` and `(VerificationCode)` on `certificates`, redact PII on anonymous verification, enforce `ResultStatus == Published` strictly for Student queries, and replace full-exam `.ToListAsync()` rank scans with `CountDocumentsAsync` + projections.
  2. **Proctoring & SignalR Scaling (`ProctoringService`, `NotificationHub`, `LiveClassHub`):**
     - Extract inline Base64 `Snapshots` out of `ProctoringSession` into Object Storage + separate `proctoring_snapshots` metadata collection (fixing 16 MB BSON crash) and separate `proctoring_logs` indexed by `(AttemptId, Timestamp)`!
     - Fix `CalculateRiskScore` double-counting, replace fake `Task.Delay(100)` + `new Random(...)` with deterministic validation & async worker analysis queue (do NOT fail snapshot errors into fake cheating violations).
     - Enforce attempt ownership on `StartProctoring` and all Hub methods (`ProctoringHub`, `LiveClassHub` `ShareScreen` teacher role + enrollment check, `NotificationHub` claim guard + connection abort on invalid user).
     - **SignalR Multi-Instance Scale:** Switch `ExamSln\src\lib\signalr.ts` from forced `LongPolling` to `WebSockets` (with fallback), distinguish transient WebSocket disconnects from cheating (`NetworkDisconnect` tracked separately, never auto-suspending on reconnect), eliminate global `Clients.Group("proctors").SendAsync("LiveFrame", ...)` fan-out, and enforce reconnection recovery.
- **Exit Gate:** Zero 16 MB BSON snapshot overflows; SignalR multi-hub auth & ownership tests pass; no student can eavesdrop on `LiveClassHub` or spoof `ProctoringHub` violations.

---

### PHASE 5: Refactor `Wallet`, `Enrollment` and Transactional Financial Consistency
- **Maps to Findings:** `M-01, M-02, M-06, M-07, S-03, D-02, D-06, D-07, D-08`
- **Core Changes:**
  1. **Break Compile-Time Coupling:** Remove `CourseService` & `WalletService` `<ProjectReference>`s from `EnrollmentService.csproj`; interact cleanly through `Wallet.Contracts`, `Course.Contracts`, and `Examination.Contracts`; retire dead/misconfigured `WalletServiceClient` and restrict/lock down `InternalWalletController` (never public without verified auth/network isolation).
  2. **Financial ACID Guarantees (`Wallet`):**
     - Run data dedup script if needed and apply **unique index on `wallets.UserId`**, `(UserId, CourseId/ExamId/SeriesId)` on `enrollments`, and scoped unique `(UserId, IdempotencyKey)` on `wallet_transactions`.
     - Replace `DebitAsync` insert-before-balance-check (`S-03`) with **MongoDB Replica Set transaction** (`IClientSessionHandle.WithTransactionAsync`) performing: idempotency lookup -> atomic `Balance >= amount` check & `$inc` debit (`Math.Round(amount, 2)`) -> immutable `WalletTransaction` ledger insert -> `Enrollment` activation -> Outbox event (`EnrollmentActivatedEvent`) inside the single transaction! Ensure invariant `Balance == Opening + Credits - Debits` via integration verification.
     - Break `Auth <-> Wallet` circular dependency cleanly via Outbox event (`UserVerifiedWithReferralEvent` -> atomic dual 100-coin credit pair in one transaction -> `ReferralRewardedEvent`), preserving the dual 100-coin referral rule and closing partial-credit compensation holes.
     - Support renewable checkouts safely without permanent idempotency key collisions, reject unverified/zero-check price mismatches (`Course.DiscountPrice <= Course.Price`), and align `Enrollment.CheckAccess` rules across `CoursesController` and `EnrollmentController`.
- **Exit Gate:** Parallel `Task.WhenAll` double-spend tests (50 concurrent purchase attempts on 100-coin wallet) prove **exactly 1** debit, **0** negative balances, and **0** free enrollments; referral tests prove atomic dual 100-coin payout.

---

### PHASE 6: Refactor `Course`, `VideoClasses`, `Media`, `Notifications` and `Analytics`
- **Maps to Findings:** `A-06, M-03, M-07, S-05, S-06, S-09, D-03, D-04, D-05, D-06, D-07, P-04, P-05, P-08`
- **Core Changes:**
  1. **Course & VideoClasses (`Course`, `VideoClasses`):** Enforce `CreatedBy`/`InstructorIds` ownership on all edit/publish/section/curriculum/live-class mutations; fix duplicate-ID reorder deletion bug (`ReorderSections`/`Items`); add optimistic concurrency `Version`; route `VideoClasses` purchases cleanly through `Enrollment` contracts (preserving `/api/v1/videos/*` routes while unifying access checks & revenue visibility); redact all raw `ContentUrl`s across list/search/section/lesson endpoints (`CoursesController`, `CourseSectionsController`, `VideoControllers`); extract `LiveClass.ChatMessages` and add missing `exam_videos_db.courses` indexes.
  2. **Media Protection (`StorageService` -> `Media`):**
     - Preserve `MediaTicketService` HMAC-SHA256 `FixedTimeEquals` signing, moving signing secret to dedicated `MediaTicket:SecretKey` and **enforcing caller `userId` binding** in `FilesController.DownloadLocalFile` (removing the `hasJwtAuth` enrollment bypass!).
     - Introduce `media_assets` collection tracking `OwnerId`, `ResourceType`, `MimeType`, `SizeBytes`, `StorageKey`; lock `DELETE /api/v1/Files/delete-file` to `Owner` / `Admin`.
     - Stream uploads without full `MemoryStream` RAM buffering; move files off container writable disk onto **Private S3/GCS Object Storage** (or Nginx `X-Accel-Redirect` protected volume) removing public ACLs (`anyone/PublicRead`); improve MIME/content re-validation.
  3. **Notifications:** Replace `UsersDatabase` cross-DB queries (`M-03`) with event-synced `notification_recipients` projection; fix `GetUserId()` null-claim bug & `Teacher` IDOR on `MarkAsRead`/`Delete`; convert `Notification.Data` from `Dictionary<string,object>` to `Dictionary<string,string>`; fix `UpdatePreferences` partial `$set`; enforce channel preferences & add `{ UserId, IsRead, CreatedAt }` + TTL indexes on temporary alerts; consolidate both `EmailService` classes into `BuildingBlocks` MailKit sender.
  4. **Analytics:** Remove all 9 direct cross-DB `BsonDocument` handles (`M-03`); build projection collections (`exam_analytics_projections`, `student_analytics_projections`, `revenue_projections`) fed by Domain/Outbox events + backfill migration; replace `Results.Find(Empty).ToListAsync()` full scans with indexed MongoDB `$group`/`$facet` pipelines; add consolidated `/analytics/users/{id}/overview` & `/analytics/exams/{id}/summary` endpoints; replace truncated 42-line ASCII PDF helpers with shared multi-page `BuildingBlocks.Pdf`; enforce report ownership checks.
- **Exit Gate:** Zero cross-DB raw `BsonDocument` access remains; zero paid media leaks via list or `/Files/download/*`; `ExamPlatform.Tests` passes with full video/course/media/analytics regression verification.

---

### PHASE 7: Redis Distributed Caching, `ExamSolution.Worker` & Transactional Outbox Pattern
- **Maps to Findings:** `A-05, A-07, A-08, M-03, P-01, P-02, P-03, P-04, P-05`
- **Core Changes:**
  1. **Dedicated `Workers/ExamSolution.Worker` Process:** Separate background execution host (sharing `BuildingBlocks` & `Modules.*.Application/Infrastructure`) hosting:
     - `OutboxProcessorWorker`: Polls `outbox_messages` (`Pending`, indexed), claims batches atomically (`LockedUntilUtc`), executes idempotent consumers (`ProcessedMessages` inbox collection), applies exponential backoff + jitter, routes exhausted messages to `dead_letter_outbox`, honors `CancellationToken` graceful shutdown.
     - `AttemptExpirationWorker`: Scans expired active attempts (`Status in [InProgress, Paused] && ExpiresAt <= UtcNow`) and transitions/submits durably.
     - Async jobs migrated off HTTP request threads: large CSV validation/import (>500 rows option), result post-eval & analytics projection updates, certificate PDF generation, queued MailKit emails & bulk notifications, and async proctoring log/risk aggregation.
  2. **Redis Integration (`StackExchange.Redis`):**
     - SignalR Redis backplane (`AddStackExchangeRedis`) across `API` replicas + `NotificationHub`/`ProctoringHub`/`LiveClassHub`
     - Cache-aside + stampede-protected caching (`HybridCache` / `IDistributedCache` + single-flight lock + explicit invalidation hooks & TTLs) for: published `Exam` definitions, sanitized `Question` bundles, user RBAC permissions/security stamps, session revocation, temporary proctoring heartbeat state, and distributed Redis rate-limiting policies — with **graceful fallback to MongoDB if Redis temporarily drops**.
     - MongoDB remains authoritative for answers, attempts, results, wallet ledger, and enrollments.
- **Exit Gate:** Simulated Redis outage degrades cleanly to MongoDB without 500 errors or lost exam answers; simulated worker kill mid-batch recovers cleanly via idempotent Outbox retry; `POST /submit` latency drops <100 ms even under simulated SMTP stalls.

---

### PHASE 8: Docker, Nginx, Monitoring, CI/CD & Backups
- **Maps to Findings:** `A-08, A-10, P-01, P-07, P-08`
- **Core Changes:**
  1. **Containers & Reverse Proxy (`docker/`):** Non-root multi-stage `Dockerfile`s (`ExamSolution.Api`, `ExamSolution.Worker`, `ExamSln` static bundle), pinned image versions (`mcr.microsoft.com/dotnet/aspnet:9.0`, `mongo:8.0`, `redis:7-alpine`, `nginx:1.27-alpine`), `docker-compose.yml` & `docker-compose.staging.yml` with internal Docker network (MongoDB RS + Redis NEVER publicly exposed), `nginx.conf` (TLS termination, WebSocket `/hubs/*` upgrade, rate/connection guards, `X-Forwarded-For` matching `ForwardedHeadersMiddleware`, internal `X-Accel-Redirect` media route if disk volume used).
  2. **Observability (`BuildingBlocks/Observability`):** `Serilog` (masked PII/tokens, zero secrets logged) + `CorrelationId` + `OpenTelemetry` tracing + `/metrics` **Prometheus** exporter + **Grafana** dashboard JSON (API RPS/p95/p99, MongoDB write latency & RS lag, Redis hit ratio/latency, active attempts, autosave ACK rate, submit failures, SignalR connections, Outbox queue depth) + `/health/live` & `/health/ready`.
  3. **Backups & Scripts (`scripts/`):** Automated `mongodump` / oplog PITR backup script, S3/offsite sync, and **documented + tested restore runbook**.
  4. **GitHub Actions CI/CD (`.github/workflows/`):** `restore -> build -> unit/integration/architecture tests -> Roslyn/NuGet audit -> versioned Docker build + Trivy scan -> staging deploy + smoke tests -> manual-approval production rolling deploy`.
- **Exit Gate:** `docker compose up` boots full stack (Nginx + 2 API replicas + Worker + 3-node Mongo RS + Redis + Prometheus/Grafana); rolling restart of 1 API replica during an active test leaves attempt/SignalR intact.

---

### PHASE 9: Load Testing (`k6`), Security Testing & 5,000-Student Production Readiness Sign-Off
- **Maps to Findings:** `S-01..S-10, P-01..P-08`
- **Core Changes:**
  1. Build repeatable `Tests/LoadTests/` **`k6`** suite ramping **1,000 -> 3,000 -> 5,000 concurrent virtual exam students**:
     - Simultaneous login + token refresh
     - Simultaneous exam start (`T=0`) + question fetch
     - Sustained autosave (`PUT /attempts/{id}/responses/{qId}` with revisions & offline retry replay) + question navigation
     - SignalR WebSocket connections (`ProctoringHub` + `NotificationHub`)
     - Simultaneous exam submissions (`T=End`)
     - **Chaos tests:** Kill 1 API container mid-exam, drop Redis briefly, trigger MongoDB Primary `rs.stepDown()`.
  2. Run full automated OWASP/security verification suite (IDOR matrix, MFA bypass attempts, concurrent wallet double-spend, media download unauthorized tests, CSV/XSS injection tests).
- **Mandatory Acceptance Sign-Off Criteria (Never Claim 5k Capacity Until Observed Passing):**
  - **0** lost acknowledged exam answers
  - **0** duplicate wallet deductions or free purchases
  - **0** duplicate final submissions or missed deadline expirations
  - **0** unauthorized cross-student / cross-teacher data leaks
  - Measured p95/p99 latency within SLA (`Autosave p95 < 80 ms`, `Exam Start p95 < 300 ms`, `Submit p95 < 150 ms`, `0% 5xx` during normal & rolling restart tests).

---

## 3. Mandatory Per-Phase Verification Protocol (Phases 1–9)
At the completion of **every single phase** before advancing:
1. List every created and modified file.
2. Document exact architectural changes and any schema/API compatibility risks.
3. Run: `dotnet restore`, `dotnet build`, `UnitTests`, `ArchitectureTests`, and relevant `IntegrationTests`.
4. Fix 100% of compiler warnings/errors or test regressions.
5. Update `ARCHITECTURE_AUDIT.md`, `MODULE_DEPENDENCY_MAP.md`, `DATABASE_SCHEMA_AUDIT.md`, and `IMPLEMENTATION_ROADMAP.md` to reflect actual implemented state.
