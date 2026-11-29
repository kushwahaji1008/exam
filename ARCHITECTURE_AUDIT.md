# ARCHITECTURE_AUDIT.md

**Project:** ExamPlatform / ExamSolution  
**Audit Scope:** Full Backend Solution (`f:\New_folder\examsln_v2\backend\`), All 13 Domain Modules, API Host (`examsolution`), Test Suite (`ExamPlatform.Tests`), and SPA Frontend (`f:\New_folder\examsln_v2\ExamSln\`)  
**Target Capacity:** 1,000–5,000 Concurrent Examination Students  
**Target Stack:** Modular Monolith (Clean Architecture, DDD, CQRS, Selective Event-Driven Architecture), Docker, Nginx, MongoDB Replica Set, Redis  
**Audit Date:** 2026-11-29  

---

## 1. Executive Summary & Verified Technology Inventory

Inspection of the actual source files (`.sln`, `.csproj`, `Program.cs`, `appsettings.json`, all controllers/services/models/hubs, `package.json`, `vite.config.ts`, and `ExamPlatform.Tests`) reveals that **ExamPlatform is currently an early-stage, tightly coupled Service-Organized Monolith masquerading as microservices**, rather than a Clean Architecture / DDD / CQRS Modular Monolith. While the codebase already contains valuable domain features (TOTP MFA, negative marking, section-wise CSV import, random bank generation, dual referral wallet, signed media streaming, SignalR hubs, and 20 automated tests), it exhibits critical structural, transactional, security, and horizontal-scaling gaps that prevent safe operation at **1,000–5,000 concurrent students**.

### Phase 1 Foundation Update (2026-11-29)
- Unified all 13 modules, `examsolution` host, `BuildingBlocks/*` (6 assemblies), `ArchitectureTests`, and `ExamPlatform.Tests` onto **`net9.0`** via [`Directory.Build.props`](file:///f:/New_folder/examsln_v2/backend/Directory.Build.props) with `0` NuGet/compiler warnings.
- Added [`BuildingBlocks.Common`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Common/BuildingBlocks.Common.csproj), [`BuildingBlocks.Abstractions`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Abstractions/BuildingBlocks.Abstractions.csproj), [`BuildingBlocks.Security`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Security/BuildingBlocks.Security.csproj), [`BuildingBlocks.Persistence`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Persistence/BuildingBlocks.Persistence.csproj), [`BuildingBlocks.Messaging`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Messaging/BuildingBlocks.Messaging.csproj), and [`BuildingBlocks.Observability`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Observability/BuildingBlocks.Observability.csproj).
- Replaced blocking `Console.WriteLine` middleware and `GlobalExceptionMiddleware` in [`Program.cs`](file:///f:/New_folder/examsln_v2/backend/examsolution/Program.cs) with `UseForwardedHeaders`, `CorrelationIdMiddleware`, `UnifiedExceptionMiddleware`, `StructuredRequestLoggingMiddleware`, `MongoClientFactory`, async `MongoIndexRegistryHostedService`, `/health/live` & `/health/ready`, and CORS `WithExposedHeaders`. Added [`appsettings.Template.json`](file:///f:/New_folder/examsln_v2/backend/examsolution/appsettings.Template.json) (`SecretConfigurationValidator` enforces production secret safety while keeping untracked local `appsettings.json` operational).

### Phase 2 Hardening Update (2026-11-29)
- **`AuthService` (`Identity`):** Added [`IdentityDomainRules`](file:///f:/New_folder/examsln_v2/backend/Modules/AuthService/Domain/IdentityDomainRules.cs) (reserved role checks, normalized identifiers, HMAC-SHA256 `mfaChallengeToken` issuance & `FixedTimeEquals` validation), moved `IReferralRewardHandler` into [`Contracts/IReferralRewardHandler.cs`](file:///f:/New_folder/examsln_v2/backend/Modules/AuthService/Contracts/IReferralRewardHandler.cs), added `EmailNormalized` / `UserNameNormalized` + `LastTotpTimeStep` replay guard + atomic recovery code `$pull` + atomic failed-attempt `$inc`, revoked sessions on password/role changes, added `SuperAdmin` escalation guards in [`UserController`](file:///f:/New_folder/examsln_v2/backend/Modules/AuthService/Controllers/V1/UserController.cs), added `[EnableRateLimiting("auth")]` across auth/MFA/phone/email endpoints, and migrated [`AuthService.Services.MongoDbService`](file:///f:/New_folder/examsln_v2/backend/Modules/AuthService/Services/MongoDbService.cs) to `IMongoIndexDefinitionProvider` (with partial unique index `ReferralCode > ""`).
- **`ExamService` (`Examination`):** Moved ports into [`Contracts/ExamModulePorts.cs`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamService/Contracts/ExamModulePorts.cs), added [`ExamDomainRules`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamService/Domain/ExamDomainRules.cs) (HTML instruction sanitization, schedule/pricing guards, semver minor version arithmetic) and [`ExamAuthorizationHelper`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamService/Controllers/V1/ExamAuthorizationHelper.cs), enforced ownership checks across all 7 exam controllers, stripped `questionIds`/`sections[*].questionIds` and candidate PII on student reads, fixed canonical `ExamId || Id` sub-resource filters and duplicate-safe section reordering, and filtered unpublished `ExamSeries` for non-staff callers.
- **`QuestionBankService` (`QuestionBank`):** Added [`QuestionDomainRules`](file:///f:/New_folder/examsln_v2/backend/Modules/QuestionBankService/Domain/QuestionDomainRules.cs) (status transition matrix, marks validation, bounded CSV row pre-counting), enforced owner scoping and maker-checker non-self-approval in [`QuestionsController`](file:///f:/New_folder/examsln_v2/backend/Modules/QuestionBankService/Controllers/V1/QuestionsController.cs), locked `POST /api/v1/questions/bulk` to staff roles, synced single-choice `CorrectAnswer` in option updates, normalized difficulty lookup + projected ID selection for random generation, applied `CsvSecuritySanitizer.EscapeCell` on CSV exports, and migrated `ExamSln` (`LoginPage.tsx`, `ExamAttemptPage.tsx`, `ExamDetailPage.tsx`, `auth.api.ts`, `attempts.api.ts`) cleanly.

### Phase 3 Exam Attempt Engine Update (2026-11-29)
- **Domain, Contracts & Snapshot Persistence (`ExamAttemptService`):** Moved ports into [`Contracts/AttemptModulePorts.cs`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamAttemptService/Contracts/AttemptModulePorts.cs) (adding `AttemptSubmittedIntegrationEvent`), added [`AttemptDomainRules`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamAttemptService/Domain/AttemptDomainRules.cs), implemented `IOwnedResource` and frozen exam snapshots (`AllowedQuestionIds`, `BaseDurationMinutes`, `ExpiresAt`, `ScheduledEndTime`, `GracePeriodMinutes`, `AutoSubmitOnExpiry`) on [`ExamAttempt`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamAttemptService/Models/V1/ExamAttempt.cs), preserved numeric `AttemptStatus` (`0..7`) + `Submitting = 8`, and extracted normalized collections `attempt_responses`, `attempt_activity_logs`, and `outbox_messages` in [`ExamAttemptService.Services.MongoDbService`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamAttemptService/Services/MongoDbService.cs) (`IMongoIndexDefinitionProvider`, unique partial active attempt index, unique `(AttemptId, QuestionId)` and partial unique `(AttemptId, ClientRequestId)` indexes).
- **Autosave CAS, Server Deadlines & Outbox:** Added `PUT /api/v1/attempts/{attemptId}/responses/{questionId}` (and routed legacy `/questions/{questionId}/answer` through it) in [`AttemptsController`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamAttemptService/Controllers/V1/AttemptsController.cs) and [`AttemptManagementService`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamAttemptService/Services/AttemptManagementService.cs) with monotonic revision CAS (`409 Conflict` on stale writes), idempotency key replay, cross-exam `AllowedQuestionIds` checks (`400`), server-side deadline enforcement, staff-only `/pause` & `/resume`, atomic `$set` flags, atomic `Submitting -> Submitted` transition + Replica Set transactional Outbox write, and registered [`AttemptExpirationHostedService`](file:///f:/New_folder/examsln_v2/backend/Modules/ExamAttemptService/Services/AttemptExpirationHostedService.cs) in [`Program.cs`](file:///f:/New_folder/examsln_v2/backend/examsolution/Program.cs) alongside [`CrossModuleAdapters.cs`](file:///f:/New_folder/examsln_v2/backend/examsolution/Services/CrossModuleAdapters.cs) updates.
- **Frontend Exam Resilience (`ExamSln`):** Added Zustand persistent recovery store [`useExamAttemptStore.ts`](file:///f:/New_folder/examsln_v2/ExamSln/src/store/useExamAttemptStore.ts) and upgraded [`ExamAttemptPage.tsx`](file:///f:/New_folder/examsln_v2/ExamSln/src/pages/exams/ExamAttemptPage.tsx) + [`attempts.api.ts`](file:///f:/New_folder/examsln_v2/ExamSln/src/api/attempts.api.ts) with offline queueing/reconnect retry flush, 450ms debounced text/code saves, honest save status badges, server-synced countdown (`serverUtcNow` / `expiresAt`), duplicate submit lock, and coalesced tab-switch reporting.

### Verified vs. Stated Stack Differences
| Component | Assumed / Prompt Context | Verified Reality in Codebase |
|---|---|---|
| **Backend Host** | .NET 8 / .NET 9 | `examsolution.csproj` and `ExamPlatform.Tests.csproj` target **`net9.0`**. All 13 module libraries target **`net8.0`**. |
| **Module SDKs** | Class libraries | All 13 module `.csproj` files use **`Sdk="Microsoft.NET.Sdk.Web"`** with `<OutputType>Library</OutputType>`, plus orphaned `launchSettings.json` and `*.http` files pointing to `/weatherforecast/`. |
| **Frontend (`ExamSln`)** | React 18 | `ExamSln/package.json` uses **React `19.0.0`**, **React Router DOM `7.4.0`**, **Tailwind CSS `4.1.0`** (`@tailwindcss/vite`), **Vite `6.2.3`**, **TypeScript `5.8.2`**, **Axios `1.8.4`**, **TanStack Query `5.71.0`**, **React Hook Form `7.55.0`**, **Zod `3.24.2`**, **SignalR `8.0.7`**, and **`pdfjs-dist` `6.5.438`**. |
| **Duplicate Empty Folder** | — | `f:\New_folder\examsln_v2\frontend\` exists on disk completely empty; active SPA is `f:\New_folder\examsln_v2\ExamSln\`. |
| **MongoDB Topology** | MongoDB Replica Set | Single `MongoClient` connecting via `appsettings.json` to an Atlas cluster string, logically split into **12 separate databases** (`exam_auth_db` through `analytics_db`) with **0 Replica Set transactions** (`IClientSessionHandle` unused). |
| **Redis** | Redis (caching & SignalR) | **Not present anywhere.** No `StackExchange.Redis`, no `IDistributedCache`, no `IMemoryCache`, no Redis SignalR backplane. |
| **Docker / Nginx IaC** | Docker / Nginx / VPS | **Not present in repository.** Zero `Dockerfile`, `.dockerignore`, `docker-compose.yml`, or `nginx.conf` files exist. (`ExamSln` only has `.htaccess` and `vercel.json`). |

---

## 2. Current vs. Target Architecture Diagrams

### Current Verified Architecture (Coupled Multi-DB Monolith)
```mermaid
flowchart LR
    SPA["React 19 SPA (ExamSln)<br/>SignalR forced LongPolling<br/>Tokens in localStorage"]
    Host["examsolution (.NET 9 Host)<br/>Console.WriteLine middleware<br/>Unforwarded FixedWindow RL<br/>SignalR In-Memory (No Backplane)"]

    subgraph Modules[".NET 8 Module Class Libraries (Sdk.Web)"]
        Auth["AuthService (1412-LOC God Service)"]
        Wallet["WalletService"]
        Enroll["EnrollmentService<br/>Direct ProjectRef to Course & Wallet"]
        Course["CourseService"]
        Video["VideoClassesService<br/>Duplicate Course/Enrollment Context"]
        Exam["ExamService"]
        QB["QuestionBankService (2174-LOC God Service)"]
        Attempt["ExamAttemptService"]
        Result["ResultService"]
        Proctor["ProctoringService (Stub Random AI)"]
        Notif["NotificationService"]
        Storage["StorageService (Local Disk / Public Cloud)"]
        Analytics["AnalyticsService"]
    end

    Adapters["CrossModuleAdapters.cs<br/>(Direct cross-DB reads & sync chains)"]
    Mongo[("MongoDB Atlas<br/>12 Logical Databases<br/>No Multi-Doc Transactions")]
    Disk[("Container/Host Disk<br/>/storage/uploads & RAM Streams")]

    SPA -->|HTTPS + ?access_token=| Host
    Host --> Modules
    Adapters --> Modules
    Enroll -->|Direct C# ProjectRef| Course & Wallet
    Analytics -->|Raw BsonDocument cross-DB reads| Mongo
    Notif -->|Raw BsonDocument read of auth users| Mongo
    Adapters -->|Attempt + Result cross-DB reads| Mongo
    Modules --> Mongo
    Storage --> Disk
```

### Target Production Modular Monolith Architecture
```mermaid
flowchart TB
    Nginx["Nginx Reverse Proxy<br/>TLS, ForwardedHeaders, WS Upgrade, X-Accel / CDN Edge"]
    SPA["React 19 SPA<br/>WebSocket SignalR + Cookie/Rotated Token Auth"]

    subgraph Kestrel["Stateless API Replicas (.NET 9 Modular Monolith)"]
        API["Versioned Controllers / Minimal Endpoints"]
        MediatR["CQRS Pipeline (MediatR: Commands, Queries, Validation, Auth Behaviors)"]
        Modules["Isolated Bounded-Context Modules<br/>(Domain -> Application -> Infrastructure -> Presentation)"]
        Outbox["Transactional Outbox Dispatcher & Background Workers"]
    end

    Redis[("Redis Cluster<br/>SignalR Backplane, Distributed Cache,<br/>Rate Limiting, Session Revocation")]
    MongoRS[("MongoDB Replica Set<br/>Scoped Transactions + Indexed Collections + Read Projections")]
    ObjStore[("S3 / GCS Private Object Storage<br/>Signed Streaming / CDN Edge")]

    Nginx --> API
    Nginx -.->|WebSockets| API
    SPA --> Nginx
    API --> MediatR --> Modules
    Modules --> MongoRS
    Modules --> Redis
    Modules --> Outbox --> Modules
    Modules --> ObjStore
```

---

## 3. Architectural Findings

### Finding A-01: Mixed Target Frameworks, `Sdk.Web` Class Libraries, and Package/Config Drift
- **Existing implementation:** `backend\examsolution\examsolution.csproj:3,8,12` and `Tests\ExamPlatform.Tests\ExamPlatform.Tests.csproj:4` target `net9.0` with `Swashbuckle.AspNetCore 7.2.0` and `Google.Cloud.Storage.V1 4.15.0`. All 13 modules under `backend\Modules\*\*Service.csproj` target `net8.0` with `Sdk="Microsoft.NET.Sdk.Web"`, `<OutputType>Library</OutputType>`, `Swashbuckle.AspNetCore 6.5.0`, `Google.Cloud.Storage.V1 4.10.0`, plus dead `Properties\launchSettings.json` and `*.http` files hitting `/weatherforecast/`.
- **Identified problem:** Modules implicitly pull the full `Microsoft.AspNetCore.App` framework into domain/application code and suffer NuGet version skew (`Swashbuckle` 6.5 vs 7.2, `Google.Cloud.Storage.V1` 4.10 vs 4.15) resolved implicitly by top-level host precedence. Unnecessary `Swashbuckle`/`Versioning` packages sit inside libraries whose domain models shouldn't depend on web frameworks.
- **Business impact:** Increases build complexity, hides transitive API breaks during .NET/package upgrades, prevents enforcing Clean Architecture compiler boundaries (`Domain` cannot depend on ASP.NET), and risks runtime dependency mismatches when deploying containerized releases.
- **Recommended solution:** Standardize all projects to `net9.0` via a centralized `Directory.Build.props` and Central Package Management (`Directory.Packages.props`). Convert module assemblies to `Microsoft.NET.Sdk` class libraries; reserve ASP.NET dependencies strictly for `Presentation` (controllers/hubs) or host composition; delete unused `*.http` and module `launchSettings.json` artifacts.
- **Files affected:** `backend\ExamPlatform.sln`, `backend\examsolution\examsolution.csproj`, all 13 `backend\Modules\*\*Service.csproj` and their `Properties\launchSettings.json` / `*.http`, `backend\Tests\ExamPlatform.Tests\ExamPlatform.Tests.csproj`.
- **Risk of modification:** **Low–Medium.** Straightforward SDK/TFM alignment; verify Swagger, SignalR, and `IFormFile` compilation after separating `Domain`/`Application` from ASP.NET references.

---

### Finding A-02: Absence of Clean Architecture Layering & Persistence Bleed into APIs
- **Existing implementation:** Every module has only `Controllers/`, `Models/`, and `Services/` (plus `Hubs/`/`Clients/`). Entities in `AuthService\Models\User.cs`, `ExamService\Models\Exam.cs`, `QuestionBankService\Models\Question.cs`, `CourseService\Models\V1\Course.cs`, `EnrollmentService\Models\Enrollment.cs`, `ResultService\Models\Result.cs`, `NotificationService\Models\Notification.cs`, and `ProctoringService\Models\ProctoringSession.cs` combine `[BsonId]`/`[BsonRepresentation]` persistence metadata, DataAnnotations (`[Required]`), and DTO classes in the same files. Controllers directly bind raw persistence entities (`ExamsController.UpdateExam:115`, `QuestionsController.UpdateQuestion:68`, `NotificationsController.UpdatePreferences:121`) and return raw persistence entities (`ExamsController.GetExamById:110`, `UserService.GetUserByIdAsync:110-123`, `CoursesController`, `ProctoringController`).
- **Identified problem:** Zero separation between Presentation, Application, Domain, and Infrastructure. Internal schema fields (`BsonId`, `AllowedStudents`, `BlockedStudents`, `ReviewHistory`, `PasswordHash = "HIDDEN"`, `Sessions`) leak across API boundaries or crash BSON updates (e.g., `UpdatePreferences` fails with immutable `_id`; `UpdateExam`/`UpdateQuestion` permit overposting of `Status`, `Version`, `IsExamExclusive`).
- **Business impact:** Causes mass-assignment security vulnerabilities, PII leakage, fragile API contracts where MongoDB schema changes immediately break React frontend types, and runtime `500` errors on entity serialization/replacement.
- **Recommended solution:** Restructure each module into four internal layers (`Domain`, `Application`, `Infrastructure`, `Presentation`) or vertical feature slices with strict persistence mapping (`MongoDbDocuments` isolated inside `Infrastructure`, mapped explicitly to immutable Response DTOs and validated Command DTOs in `Application`/`Presentation`). Ban raw entity binding or serialization at controller boundaries.
- **Files affected:** All module `Models\*`, `Controllers\*`, and `Services\*` directories across all 13 modules.
- **Risk of modification:** **Medium.** Requires updating controller/service signatures and verifying zero breaking contract changes against `ExamSln\src\types\*.ts` and `ExamPlatform.Tests`.

---

### Finding A-03: Anemic Domain Models, God Services, and Missing State Machines
- **Existing implementation:** Domain objects across all modules are anemic public-setter data structures. Business rules live inside giant procedural service classes (`QuestionService.cs` at **2,174 lines**, `AuthenticationService.cs` at **1,412 lines**, `ExamManagementService.cs` at **856 lines**, `AttemptManagementService.cs` at **586 lines**, `AnalyticsManagementService.cs` at **594 lines**) and inside controllers (`ExamsController` validates schedules/marks/pricing; `NotificationsController` checks `IsStaff()`). Lifecycle methods (`ExamManagementService.ChangeExamStatusAsync:409-417`, `QuestionService.UpdateQuestionStatusAsync:228-241`) accept any enum transition (e.g., `Archived -> Active`, `Rejected -> Published`).
- **Identified problem:** Invariants enforced in one HTTP controller method (`CreateExam`/`UpdateExam`) are bypassed in sibling flows (`PatchExamAsync`, `UpdateExamScheduleAsync`, `AutoCreateExamAsync`). Entities cannot guarantee their own consistency (e.g., `DiscountPrice <= Price`, `PassingMarks <= TotalMarks`, valid state transitions). Giant services violate Single Responsibility and hinder parallel feature work or unit testing without mocking MongoDB.
- **Business impact:** High defect rate (verified in recent bugs like `DifficultyId` storing strings vs GUIDs, `UpdateQuestionOption` failing to sync `CorrectAnswer`, broken `ExamVersion` restore), slow onboarding, and severe regression risk whenever core exam/auth workflows change.
- **Recommended solution:** Apply Tactical DDD: encapsulate state transitions, pricing, grading rules, wallet balance checks, and lifecycle invariants as behavior methods on Aggregate Roots (`Exam`, `ExamAttempt`, `Question`, `Wallet`, `User`) with private setters and domain exceptions (`DomainException` mapped cleanly in middleware). Decompose monolithic services into single-purpose Application Command/Query handlers.
- **Files affected:** `QuestionService.cs`, `AuthenticationService.cs`, `ExamManagementService.cs`, `AttemptManagementService.cs`, `EvaluationService.cs`, `CourseManagementService.cs`, `ProctoringManagementService.cs`, and entity classes across `Modules\*`.
- **Risk of modification:** **High.** Refactoring core business logic across active flows requires full regression coverage via integration and unit tests per vertical slice.

---

### Finding A-04: Absence of CQRS, Read/Write Separation, and Chatty Read Fan-Out
- **Existing implementation:** Reads and writes hit the exact same unprojected MongoDB entity models and synchronous services. On the read side, services load entire multi-hundred-KB documents (`Exam` with `AllowedStudents`/`Sections`, `ExamAttempt` with `ActivityLog`/`Answers`, `ProctoringSession` with inline Base64 `Snapshots`, `Results` with `Breakdown`) via `.ToListAsync()` without projections or pagination (`AnalyticsManagementService.GetStudentAnalyticsAsync:380` loads *all* results in the DB; `GetAttemptQuestionAsync` loads *all* questions in an exam to return 1). Meanwhile `ExamSln\src\api\analytics.api.ts:166-205` makes 8 parallel HTTP requests for user analytics and 5 for exam analytics, and `ExamAttemptPage.tsx:173-184` fires 3 concurrent backend calls per tab switch.
- **Identified problem:** There is no CQRS boundary: complex reporting/dashboard reads contend with high-frequency write collections (`exam_attempts`, `proctoring_sessions`, `wallet_transactions`), transmit massive unused nested arrays over the wire, and trigger severe HTTP + MongoDB amplification per user interaction.
- **Business impact:** At 1,000–5,000 concurrent exam students, read amplification saturates the 100-connection default MongoDB pool and causes p99 latency spikes and request timeouts on critical write endpoints (`/attempts`, `/answer`, `/submit`).
- **Recommended solution:** Adopt lightweight CQRS (`MediatR` + pipeline behaviors for validation, logging, idempotency, and caching):
  - **Command side:** Minimal atomic MongoDB updates (`$inc`, `$set`, `arrayFilters`) returning concise ACKs/IDs.
  - **Query side:** Direct `.Project(...)` MongoDB queries, MongoDB aggregation pipelines (`$group`/`$project`), Redis-cached read DTOs for hot exam/question/course catalogs, and consolidated BFF/query endpoints (e.g., `/analytics/users/{id}/overview`, `/analytics/exams/{id}/summary`).
- **Files affected:** `ExamsController`, `AttemptsController`, `QuestionsController`, `ResultsController`, `AnalyticsService` controllers & `AnalyticsManagementService.cs`, `ExamSln\src\api\analytics.api.ts`, `ExamSln\src\pages\exams\ExamAttemptPage.tsx`.
- **Risk of modification:** **Medium.** Read-side optimizations and new aggregated query endpoints can be rolled out incrementally while deprecating multi-call endpoints safely.

---

### Finding A-05: Missing Domain Events, Outbox Pattern, and Multi-Document Transactions
- **Existing implementation:** Cross-module business workflows execute via synchronous nested C# adapter chains in `CrossModuleAdapters.cs` without `IClientSessionHandle` transactions or an Outbox:
  1. `AttemptManagementService.SubmitExamAsync` -> `AttemptSubmittedHandlerAdapter` -> `EvaluationService.EvaluateAttemptAsync` -> `UpdateEvaluatedAttemptAsync` -> `NotifyResultPublishedAsync` -> blocking SMTP email (`NotificationService\Services\EmailService.cs`).
  2. `EnrollmentManager.PurchaseCourse/Exam/Series` -> `WalletManager.DebitAsync` (insert txn -> separate debit) -> insert `Enrollment` -> increment `Course.EnrollmentCount`.
  3. `AuthenticationService.ApplyReferralCodeAsync` -> `WalletManager.CreditReferralBonusPairAsync` -> manual compensation rollback on partial failure.
  4. `ProctoringManagementService.SuspendSessionAsync` -> `ProctoringAttemptSuspenderAdapter` -> `AttemptManagementService.TerminateAttemptAsync`.
  5. `ExamManagementService.ImportExamCsvAsync` -> `QuestionService.ImportExamQuestionsFromCsvAsync` inserts exclusive questions *before* validating exam existence or binding.
- **Identified problem:** Partial failure mid-chain leaves permanent distributed split-brain state: coins debited without enrollment granted, referrer credited +100 coins even when referee fails, attempts stuck in `Submitted` with no result, or exam submissions returning `500` because an SMTP server hiccupped after grading succeeded.
- **Business impact:** Direct financial loss/user support disputes, stuck student exams unable to see results, orphaned exam questions, and low submission throughput under burst load.
- **Recommended solution:**
  - Use **MongoDB Replica Set multi-document transactions** for intra-module/atomic state mutations and single-DB financial ledger + wallet balance commits.
  - Implement a **Transactional Outbox** collection (`outbox_messages`) written in the same transaction as domain state changes (`AttemptSubmittedEvent`, `ResultEvaluatedEvent`, `AttemptSuspendedByProctorEvent`, `UserVerifiedWithReferralEvent`), processed asynchronously with idempotent handlers by an in-process `BackgroundService` / worker (with retry + dead-letter handling).
- **Files affected:** `examsolution\Services\CrossModuleAdapters.cs`, `Program.cs`, `WalletManager.cs`, `EnrollmentManager.cs`, `AttemptManagementService.cs`, `EvaluationService.cs`, `ProctoringManagementService.cs`, `NotificationManagementService.cs`.
- **Risk of modification:** **High.** Changing synchronous submit-then-grade into eventual consistency requires updating client polling/SignalR UI on `ResultDetailPage` / `ResultsPage` or keeping fast sync objective grading decoupled cleanly from async notifications/analytics.

---

### Finding A-06: Duplicated Bounded Contexts & Infrastructure Implementations
- **Existing implementation:**
  1. **Courses & Video Courses Split:** `CourseService` (`course_db.courses`, `/api/v1/courses`, integrated with `EnrollmentService`) and `VideoClassesService` (`exam_videos_db.{courses,chapters,lessons,student_progress}`, `/api/v1/videos/*`, calling `WalletManager` directly via `VideoCoursePaymentAdapter`) implement competing course catalogs, media signing adapters (`ICourseMediaSigner` vs `IVideoMediaSigner`), and student enrollment stores.
  2. **Duplicated `EmailService`:** `AuthService\Services\EmailService.cs` uses **MailKit** (`Port 465/587`, throws on error) while `NotificationService\Services\EmailService.cs` uses legacy `System.Net.Mail.SmtpClient` (`EnableSsl = true`, returns `bool`).
  3. **Duplicated PDF Generators:** `ResultService\Services\PdfDocumentHelper.cs` and `AnalyticsService\Services\AnalyticsPdfHelper.cs` copy identical hand-rolled raw `%PDF-1.4` byte builders limited to 42 ASCII lines (truncating real reports/certificates).
- **Identified problem:** Business features diverge silently (`AnalyticsService` admin/revenue dashboards read `course_db`/`enrollment_db` and miss `VideoClassesService` revenue completely; `VideoCoursePaymentAdapter` bypasses `EnrollmentService`). Two SMTP stacks and two broken PDF generators double maintenance cost.
- **Business impact:** Inaccurate instructor/platform revenue numbers, fractured student UX across `/courses` vs `/video-classes`, corrupted non-ASCII student names (`?` replacement) and truncated multi-page reports.
- **Recommended solution:** Extract shared `BuildingBlocks.Email` (single MailKit pooled/background sender), `BuildingBlocks.Pdf` (proper library such as QuestPDF or multi-page generator), and `BuildingBlocks.Media` (`IMediaSigningService`). Converge `VideoClassesService` enrollment/checkout onto `EnrollmentService` and plan consolidation of `CourseService` and `VideoClassesService` under one unified Learning Content Bounded Context.
- **Files affected:** `Modules\CourseService\*`, `Modules\VideoClassesService\*`, `Modules\AuthService\Services\EmailService.cs`, `Modules\NotificationService\Services\EmailService.cs`, `Modules\ResultService\Services\PdfDocumentHelper.cs`, `Modules\AnalyticsService\Services\AnalyticsPdfHelper.cs`, `examsolution\Services\CrossModuleAdapters.cs`.
- **Risk of modification:** **Medium–High.** Consolidating `CourseService` & `VideoClassesService` impacts live DB collections and frontend routes (`/courses` vs `/video-classes`), requiring dual-read compatibility or data migration scripts.

---

### Finding A-07: Absence of Background Workers (`IHostedService`) & Blocking Startup/Request Work
- **Existing implementation:** `Program.cs` registers **zero `IHostedService` / `BackgroundService`** implementations. Index creation runs synchronously via `.GetAwaiter().GetResult()` inside every `MongoDbService` constructor. Attempt expiration (`AttemptStatus.Expired` is never transitioned), overdue auto-submission, bulk notifications/emails (`NotificationManagementService.SendBulkNotificationAsync`), snapshot AI analysis (`AIAnalysisService.AnalyzeImageAsync` calls `await Task.Delay(100)` returning `Random` hallucinations), and report PDF generation all run inline (or don't run at all) on HTTP threads.
- **Identified problem:** Time-critical exam lifecycle guarantees (closing expired attempts when students lose connectivity or close browsers) depend entirely on client-side `ExamAttemptPage.tsx` `setInterval`. Heavy tasks block Kestrel worker threads during peak concurrency.
- **Business impact:** Students keep unsubmitted exams open indefinitely after closing tabs; 5,000-user bulk notifications time out HTTP requests and throttle SMTP; startup threads risk ThreadPool starvation during container cold starts.
- **Recommended solution:** Introduce an async startup `IHostedService` for idempotent MongoDB index/migration setup (`EnsureIndexesAsync`), an `AttemptExpirationWorker` (scanning due deadlines via indexed `(Status, DeadlineAt)`), an `OutboxProcessorWorker`, a `NotificationEmailWorker` backed by `System.Threading.Channels` or Redis queue, and a background report/AI-proctoring pipeline.
- **Files affected:** `examsolution\Program.cs`, all 11 `MongoDbService.cs` files, `AttemptManagementService.cs`, `NotificationManagementService.cs`, `ProctoringManagementService.cs`, `AnalyticsManagementService.cs`.
- **Risk of modification:** **Medium.** Moving index creation and notifications off hot paths must ensure startup readiness probe waits until indexes exist.

---

### Finding A-08: Single-Node Stateful Dependencies Blocking Horizontal Scaling & Docker/Nginx Deployment
- **Existing implementation:**
  1. `Program.cs:199` calls bare `builder.Services.AddSignalR()` with in-memory group state (no Redis backplane).
  2. `ExamSln\src\lib\signalr.ts:9` hardcodes `transport: signalR.HttpTransportType.LongPolling`.
  3. `LocalStorageService` writes uploads to container filesystem (`/storage/uploads` or `Storage:LocalRoot`); `GoogleDriveStorageService` & `GcsStorageService` are unsafe/unwired.
  4. `Program.cs:109` partitions rate limiting by `httpContext.Connection.RemoteIpAddress` with **no `UseForwardedHeaders()`**.
  5. Repository contains **zero** `Dockerfile`, `.dockerignore`, `docker-compose.yml`, or `nginx.conf`.
- **Identified problem:** Deploying >1 backend container behind Nginx breaks SignalR broadcasts (`ProctoringHub`, `NotificationHub`, `LiveClassHub`), causes uploaded videos/PDFs to 404 across replicas, misidentifies every client IP as Nginx's internal bridge IP (locking all 5,000 students out on one 30-req/min `"auth"` bucket), and floods Nginx with LongPolling loops instead of persistent WebSockets.
- **Business impact:** Horizontal scaling is non-functional; platform is pinned to a single vertical server until Nginx/Docker/Redis/ObjectStorage architecture is added.
- **Recommended solution:** Add `Microsoft.AspNetCore.SignalR.StackExchangeRedis`, `ForwardedHeadersMiddleware` trusting only Docker/Nginx proxy CIDR, `HttpTransportType.WebSockets | LongPolling` on frontend, S3/GCS private object storage (with local Docker volume only for dev), Redis-backed distributed rate limiting, and canonical `Dockerfile` + `docker-compose.yml` + `nginx.conf` (with WebSocket `Upgrade` headers and TLS).
- **Files affected:** `examsolution\Program.cs`, `examsolution\examsolution.csproj`, `StorageService\*`, `ExamSln\src\lib\signalr.ts`, plus new deployment manifests (`Dockerfile`, `docker-compose.yml`, `nginx/nginx.conf`).
- **Risk of modification:** **Low–Medium** for infrastructure additions; **Low** for ForwardedHeaders and SignalR transport upgrade.

---

### Finding A-09: Host Pipeline, API Versioning, Swagger, & Validation Inconsistencies
- **Existing implementation:**
  - `Program.cs:296-301` writes unbuffered `Console.WriteLine($"[API HIT] ...")` on every HTTP request.
  - `Program.cs:138-152` registers both `v1` and `v2` Swagger docs titled `"Course Service API"`, while zero `v2` controllers exist and 4 controllers (`EnrollmentController`, `WalletController`, `FilesController`, `ExamSeriesController`) omit `[ApiVersion("1.0")]` (causing `InternalWalletController` at `api/internal/wallet` to leak into public Swagger `v1`).
  - Controllers use inconsistent route casing (`[controller]` -> `/Wallet`, `/Enrollment`, `/Files` vs lowercase `/exams`, `/courses`), bind raw `object` on `PATCH` (`AuthController:200`, `UserController:67`, `RoleController:67`, `CoursesController:164`, `CourseSectionsController:46`, `CourseCurriculumController:68`), and return `200 OK { success = false }` (`ResultsController`, `NotificationManagementService`) on failures instead of semantic `404`/`400` or RFC 7807 `ProblemDetails`.
- **Identified problem:** `Console.WriteLine` introduces global stdout lock contention under 5,000 concurrent users; broken Swagger contracts mislead frontend/API consumers and omit patch schemas; `200 OK { success = false }` breaks standard HTTP error handling and Axios interceptors.
- **Business impact:** Degraded throughput under load, brittle client error handling, exposure of internal admin endpoint topology in public Swagger docs, and unvalidated `PATCH` inputs.
- **Recommended solution:** Remove `Console.WriteLine` middleware in favor of structured `Serilog`/OpenTelemetry request logging; fix Swagger metadata (`ExamPlatform API v1`, remove empty `v2`, exclude `api/internal/*` via `[ApiExplorerSettings(IgnoreApi = true)]`), standardize typed `JsonPatch`/DTO patch requests with FluentValidation, and standardize RFC 7807 `ProblemDetails` across middleware and controllers.
- **Files affected:** `examsolution\Program.cs`, `GlobalExceptionMiddleware.cs`, `AuthController.cs`, `UserController.cs`, `RoleController.cs`, `CoursesController.cs`, `CourseSectionsController.cs`, `CourseCurriculumController.cs`, `ResultsController.cs`, `InternalWalletController.cs`.
- **Risk of modification:** **Low–Medium.** Fixing HTTP status codes on `ResultsController` or route casing (`/Wallet`, `/Enrollment`, `/Files`) must stay backward-compatible with `ExamSln\src\api\*` and `ApiIntegrationTests.cs` until frontend clients migrate.

---

### Finding A-10: Test Harness Coupled to External MongoDB Atlas & Dead Workspace Artifacts
- **Existing implementation:** `Tests\ExamPlatform.Tests\ExamApiFactory` (`ApiIntegrationTests.cs:15-83`) overrides only `MongoDb:*Database` names (`itest_{guid}_*`), leaving `MongoDb:ConnectionString` pointing at `appsettings.json:13` (MongoDB Atlas!). `ExamPlatform.Tests` has 10 unit tests and 10 integration tests; `ProctoringHub`, `NotificationHub`, `LiveClassHub`, race/concurrency tests, and `VideoClassesService` streaming have minimal or zero automated test coverage. Additionally, `f:\New_folder\examsln_v2\frontend\` is an empty leftover directory.
- **Identified problem:** Running `dotnet test` mutates a shared cloud Atlas cluster (creating/dropping 12 databases per run), making CI slow (~5.5 min), flaky offline, and dangerous if tests abort before `DisposeAsync`.
- **Business impact:** Cannot reliably gate PRs/deployments in CI/CD without risking cloud DB pollution or missing concurrency regressions before 5,000-student events.
- **Recommended solution:** Move integration tests to isolated ephemeral Dockerized MongoDB Replica Set via `Testcontainers.MongoDb` + Redis container (`appsettings.Testing.json`), remove real credentials from `appsettings.json`, add concurrency/race tests (attempt start, wallet double-spend, certificate unique generation, SignalR hub authorization), and remove the empty `frontend/` directory.
- **Files affected:** `Tests\ExamPlatform.Tests\ApiIntegrationTests.cs`, `Tests\ExamPlatform.Tests\ExamPlatform.Tests.csproj`, `backend\examsolution\appsettings.json`, `f:\New_folder\examsln_v2\frontend\`.
- **Risk of modification:** **Low.** Pure test & repository cleanup with zero runtime production risk.
