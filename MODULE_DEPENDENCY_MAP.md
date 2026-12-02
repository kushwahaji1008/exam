# MODULE_DEPENDENCY_MAP.md

**Project:** ExamPlatform / ExamSolution  
**Scope:** Compile-Time (`ProjectReference`), Runtime DI (`Program.cs` & `CrossModuleAdapters.cs`), HTTP Client (`WalletServiceClient`), Direct MongoDB Cross-Database Access, and Frontend API Mapping  
**Audit Date:** 2026-11-29  

---

## 1. Module Inventory & Boundary Matrix

| Module | Path | Owned MongoDB Database | Cross-Module Code Dependencies | Cross-DB Mongo Reads/Writes | Cross-Module Interfaces Defined |
|---|---|---|---|---|---|
| **examsolution (Host)** | `backend\examsolution\` | Shared `IMongoClient` only | References **all 13 modules** | Mediates `CrossModuleAdapters` cross-DB reads | Implements 11 adapter classes |
| **AuthService** | `Modules\AuthService\` | `exam_auth_db` (`MongoDb:AuthDatabase`) | Logical -> `WalletService` (via `IReferralRewardHandler`) | Own DB only | `IReferralRewardHandler` (inside `AuthenticationService.cs`) |
| **ExamService** | `Modules\ExamService\` | `exam_exams_db` (`MongoDb:ExamDatabase`) | Logical -> `QuestionBankService`, `ExamAttemptService`, `ResultService` | Via host `ExamAnalyticsProviderAdapter` reading `Attempt`/`Result` DBs | `IExamAnalyticsProvider`, `IExamQuestionDetailResolver`, `IExamQuestionAutomation` |
| **QuestionBankService** | `Modules\QuestionBankService\` | `exam_questions_db` (`MongoDb:QuestionBankDatabase`) | None compile-time | Own DB only | None |
| **ExamAttemptService** | `Modules\ExamAttemptService\` | `exam_attempts_db` (`MongoDb:ExamAttemptDatabase`) | Logical -> `ExamService`, `QuestionBankService`, `EnrollmentService`, `ResultService` | Via adapters (`CrossModuleAdapters.cs`) | `IAttemptExamProvider`, `IAttemptSubmittedHandler` |
| **ResultService** | `Modules\ResultService\` | `exam_results_db` (`MongoDb:ResultDatabase`) | Logical -> `ExamAttemptService`, `ExamService`, `QuestionBankService`, `NotificationService` | `AttemptEvaluationSourceAdapter` mutates `exam_attempts_db` directly | `IAttemptEvaluationSource` |
| **ProctoringService** | `Modules\ProctoringService\` | `exam_proctoring_db` (`MongoDb:ProctoringDatabase`) | Logical -> `ExamAttemptService` (`IProctoringAttemptSuspender`) | Own DB only | `IProctoringAttemptSuspender` |
| **NotificationService** | `Modules\NotificationService\` | `exam_notifications_db` (`MongoDb:NotificationDatabase`) | Logical -> `AuthService` (`INotificationRecipientDirectory` via `NotificationRecipientDirectoryAdapter`) & <- `ResultService` | Own DB only (**Phase 6 removed `UsersDatabase` handle**; synced `notification_recipients`) | `INotificationRecipientDirectory` |
| **CourseService** | `Modules\CourseService\` | `course_db` (`MongoDb:CourseDatabase`) | Logical -> `EnrollmentService`, `StorageService` | Own DB only | `ICourseEnrollmentLookup`, `ICourseMediaSigner` |
| **EnrollmentService** | `Modules\EnrollmentService\` | `enrollment_db` (`MongoDb:EnrollmentDatabase`) | None compile-time (**Phase 5 removed `CourseService` & `WalletService` `<ProjectReference>`s & `WalletServiceClient`**); Logical -> `WalletService`, `CourseService`, `ExamService` via adapters | Own DB only (`enrollments`, `exam_enrollments`, `exam_series_enrollments`, `enrollment_outbox`) | `IWalletPaymentPort`, `ICoursePurchaseCatalog`, `IExamPurchaseCatalog` |
| **WalletService** | `Modules\WalletService\` | `wallet_db` (`MongoDb:WalletDatabase`) | Logical -> `AuthService` (`IWalletReferralService`) | Own DB only | `IWalletReferralService` |
| **VideoClassesService** | `Modules\VideoClassesService\` | `exam_videos_db` (`MongoDb:VideoClassesDatabase`) | Logical -> `WalletService` (`IVideoCoursePaymentHandler`) | Own DB only (YouTube embeds only) | `IVideoCoursePaymentHandler`, `IVideoMediaSigner` |
| **StorageService** | `Modules\StorageService\` | `exam_storage_db` (`MongoDb:StorageDatabase`) | Logical <- `CourseService`, `ProctoringService` | Own DB (`media_assets` for PDFs & images only; server video uploads disabled) | `IStorageService`, `MediaTicketService` |
| **AnalyticsService** | `Modules\AnalyticsService\` | `analytics_db` (`MongoDb:AnalyticsDatabase`) | Logical -> peer read projections via `IAnalyticsSourcePort` (`Host\ExamPlatform.HostComposition\Adapters\AnalyticsSourcePortAdapter`) | Own DB only (**Phase 6 removed all 9 cross-DB `BsonDocument` handles**) | `IAnalyticsSourcePort` |
| **ExamPlatform.HostComposition** | `Host\ExamPlatform.HostComposition\` | Adapter & worker coordination over module DBs + `_worker` job DB | References `BuildingBlocks\*` and `Modules\*` (shared composition root) | Never referenced by any module or `Tests\ArchitectureTests` policy | `HostModuleRegistrationExtensions`, `OutboxProcessorWorker`, `AttemptExpirationWorker`, `BackgroundJobWorker`, `CrossModuleAdapters` |
| **ExamSolution.Worker** | `Workers\ExamSolution.Worker\` | Shared MongoDB + Redis via `HostComposition` | References `Host\ExamPlatform.HostComposition` and `BuildingBlocks\*` | Dedicated background worker host (`WorkerHostFactory`, aligned `appsettings.Template.json` DB names, optional `/health/*` & `/metrics` HTTP server) | Runs `OutboxProcessorWorker`, `AttemptExpirationWorker`, `BackgroundJobWorker`, `PlatformMetricsCollectorService`, `WorkerObservabilityServer` |
| **Deployment & IaC (`docker/`, `scripts/`, `.github/`)** | `docker\`, `scripts\`, `.github\workflows\` | Internal bridge (`exam_internal`) + app bridge (`exam_app`) | Edge Nginx proxies `/` -> `frontend`, `/api/` -> `api-1/2`, `/hubs/` -> `api-1/2`; `prometheus` scrapes API & Worker `/metrics` | MongoDB 3-node RS (`mongo:8.0`) & `redis:7-alpine` isolated on `internal: true` network (never published externally) | [`docker-compose.yml`](file:///f:/New_folder/examsln_v2/backend/docker/docker-compose.yml), [`nginx.conf`](file:///f:/New_folder/examsln_v2/backend/docker/nginx/nginx.conf), [`backup-mongo.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/backup-mongo.sh), [`ci-cd.yml`](file:///f:/New_folder/examsln_v2/backend/.github/workflows/ci-cd.yml) |
| **Load, Security & Chaos Suites (`Tests/LoadTests/`, `Tests/ArchitectureTests/`, `Tests/ExamPlatform.Tests/`)** | `Tests\LoadTests\`, `Tests\ArchitectureTests\`, `Tests\ExamPlatform.Tests\` | Exercises HTTP/REST & SignalR WebSocket edges (`/api/v1/*`, `/hubs/*`) across all modules | `seed-loadtest.cjs` seeds HTTP entities into `Tests/LoadTests/data/seed-data.json`; `k6` scenarios & chaos scripts target Nginx/API cluster (`docker-compose.k6.yml`); `ExamPlatform.Tests` runs in-process `WebApplicationFactory` OWASP & concurrency suites | Read-only static/integration verification; `docker-compose.k6.yml` override isolates load-test rate-limit & pool tuning away from base [`docker-compose.yml`](file:///f:/New_folder/examsln_v2/backend/docker/docker-compose.yml) | [`full-exam-5k.js`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/scenarios/full-exam-5k.js), [`signalr-hubs-5k.js`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/scenarios/signalr-hubs-5k.js), [`chaos-exam-5k.js`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/chaos/chaos-exam-5k.js), [`Phase9OwaspSecurityTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ExamPlatform.Tests/Phase9OwaspSecurityTests.cs), [`Phase9ConcurrencyInvariantTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ExamPlatform.Tests/Phase9ConcurrencyInvariantTests.cs), [`Phase9VerificationTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ArchitectureTests/Phase9VerificationTests.cs) |

---

## 2. Dependency Diagrams

### Current Coupling Topology (Compile-Time, Adapter Cycles & Direct DB Bypasses)
```mermaid
flowchart LR
    Auth["AuthService<br/>(exam_auth_db)"]
    Wallet["WalletService<br/>(wallet_db)"]
    Enroll["EnrollmentService<br/>(enrollment_db)"]
    Course["CourseService<br/>(course_db)"]
    Video["VideoClassesService<br/>(exam_videos_db)"]
    Exam["ExamService<br/>(exam_exams_db)"]
    QB["QuestionBankService<br/>(exam_questions_db)"]
    Attempt["ExamAttemptService<br/>(exam_attempts_db)"]
    Result["ResultService<br/>(exam_results_db)"]
    Proctor["ProctoringService<br/>(exam_proctoring_db)"]
    Notif["NotificationService<br/>(exam_notifications_db)"]
    Storage["StorageService<br/>(Local/Drive/GCS)"]
    Analytics["AnalyticsService<br/>(analytics_db)"]

    %% Compile-time ProjectReferences
    Enroll == "ProjectReference + Concrete DI" ==> Course
    Enroll == "ProjectReference + Concrete DI" ==> Wallet

    %% Circular logical adapter loops
    Auth -. "IReferralRewardHandler" .-> Wallet
    Wallet -. "IWalletReferralService" .-> Auth
    Course -. "ICourseEnrollmentLookup" .-> Enroll
    Enroll -. "IExamPurchaseCatalog" .-> Exam
    Attempt -. "IAttemptExamProvider" .-> Enroll
    Attempt -. "IAttemptExamProvider" .-> Exam & QB
    Exam -. "IExamQuestionAutomation / Resolver" .-> QB
    Attempt -. "IAttemptSubmittedHandler" .-> Result
    Result -. "IAttemptEvaluationSource" .-> Exam & QB & Notif
    Proctor -. "IProctoringAttemptSuspender" .-> Attempt
    Video -. "IVideoCoursePaymentHandler" .-> Wallet
    Course & Video -. "MediaSigner" .-> Storage

    %% Direct Cross-DB Bypasses
    Notif -- "Raw BSON read: users" --> Auth
    Exam -- "Adapter direct DB read" --> Attempt & Result
    Result -- "Adapter direct DB write" --> Attempt
    Analytics -- "Raw BSON reads (9 DBs)" --> Auth & Exam & Attempt & Result & QB & Course & Enroll & Wallet & Video
```

### Target Modular Monolith Dependency Direction
```mermaid
flowchart TB
    Shared["BuildingBlocks & SharedKernel<br/>(Domain Primitives, Outbox/Events, Contracts DTOs, Security, Redis/Email/PDF)"]
    Contracts["Module.Contracts Assemblies<br/>(Pure Interfaces + Immutable Integration Events & Read DTOs)"]
    ModA["Module A (Auth / Exam / QB / Attempt / Result / Proctor / Course / Enroll / Wallet)"]
    ModB["Module B (Analytics / Notifications)"]
    Bus["In-Process Command Bus (MediatR) + Outbox Domain Event Dispatcher"]

    ModA --> Shared
    ModA --> Contracts
    ModB --> Shared
    ModB --> Contracts
    ModA -->|Emits Integration Events via Outbox| Bus
    Bus -->|Updates Projections / Sends Alerts| ModB
```

---

## 3. Dependency & Boundary Findings

### Finding M-01: Compile-Time `ProjectReference` Coupling in `EnrollmentService`
- **Existing implementation:** `Modules\EnrollmentService\EnrollmentService.csproj:14-15` declares `<ProjectReference Include="..\CourseService\CourseService.csproj" />` and `<ProjectReference Include="..\WalletService\WalletService.csproj" />`. `EnrollmentManager` (`Modules\EnrollmentService\Services\EnrollmentManager.cs:3-5,42-49`) directly injects concrete `WalletManager` and `CourseManagementService` instead of service ports, invoking `WalletManager.DebitAsync` and `_courseService.GetCourseByIdAsync` / `IncrementEnrollmentCountAsync`.
- **Identified problem:** `EnrollmentService` is compiled directly against the internal implementations of two peer modules (while inconsistent with its own `IExamPurchaseCatalog` port pattern used for `ExamService`). Meanwhile, `EnrollmentService\Clients\WalletServiceClient.cs` sits unused and broken alongside the direct C# reference.
- **Business impact:** Prevents independent evolution or extraction of `CourseService` or `WalletService`, allows `EnrollmentManager` to access internal MongoDB-coupled service classes, and complicates isolated unit testing of enrollment checkout logic.
- **Recommended solution:** Remove `<ProjectReference>` links to `CourseService` and `WalletService` from `EnrollmentService.csproj`. Introduce `IWalletDebitPort` (or `Wallet.Contracts`) and `ICoursePurchaseCatalog` inside `EnrollmentService` / shared `Contracts` assembly, implemented cleanly at the host/composition root or invoked via `MediatR` command/integration contracts.
- **Files affected:** `Modules\EnrollmentService\EnrollmentService.csproj`, `Modules\EnrollmentService\Services\EnrollmentManager.cs`, `Modules\EnrollmentService\Clients\WalletServiceClient.cs`, `examsolution\Services\CrossModuleAdapters.cs`.
- **Risk of modification:** **Low–Medium.** Straightforward interface extraction; verify `EnrollmentController` and all checkout tests remain intact.

---

### Finding M-02: Circular Logical Coupling Across Identity, Commerce, and Exam Modules
- **Existing implementation:** Multiple bi-directional cycles exist across module boundaries:
  1. `AuthService <-> WalletService`: `AuthenticationService` (`L32,1274,1329`) invokes `IReferralRewardHandler` (`AuthReferralRewardAdapter` -> `WalletManager.CreditReferralBonusPairAsync`), while `WalletController` (`L14,65,101`) invokes `IWalletReferralService` (`WalletReferralServiceAdapter` -> `AuthenticationService.GetUserReferralStatusAsync` / `ApplyReferralCodeAsync`).
  2. `CourseService <-> EnrollmentService -> CourseService`: `CoursesController` and `CourseCurriculumController` inject `ICourseEnrollmentLookup` (resolved in `Program.cs:275-276` directly to `EnrollmentManager`), while `EnrollmentManager` injects concrete `CourseManagementService`.
  3. `ExamService <-> ExamAttemptService <-> ResultService <-> EnrollmentService`: `AttemptExamProviderAdapter` calls `ExamManagementService` and `EnrollmentManager`; `EnrollmentManager` calls `IExamPurchaseCatalog` (`ExamManagementService`); `ExamAnalyticsProviderAdapter` reads `ExamAttemptService` & `ResultService` DBs; `AttemptSubmittedHandlerAdapter` invokes `EvaluationService`, which writes back to `ExamAttemptService`.
- **Identified problem:** DI only avoids `InvalidOperationException` (circular constructor resolution) by accident because controllers or secondary services hold one side of the cycle. Business workflows ping-pong across module boundaries synchronously.
- **Business impact:** Any attempt to inject `ICourseEnrollmentLookup` into `CourseManagementService` or `IWalletReferralService` into `WalletManager` triggers an immediate application startup crash (`Circular dependency detected`). Refactoring or extracting any module becomes entangled across 3–5 modules.
- **Recommended solution:** Break cycles by establishing clear ownership and event/read-model boundaries:
  - `WalletService` owns `ReferralRecord` + referral code balance/summary; `AuthService` emits `UserEmailVerifiedEvent` / `ReferralCodeAppliedEvent` via Outbox instead of calling `WalletManager` synchronously (or move referral code ownership fully to one Bounded Context).
  - `EnrollmentService` owns read projections / events (`StudentEnrolledInCourseEvent`, `CourseCatalogUpdatedEvent`) or reads via slim non-cyclic `ICourseCatalogReader` interface separated from `CourseManagementService` command handlers.
- **Files affected:** `AuthService\Services\AuthenticationService.cs`, `WalletService\Controllers\V1\WalletController.cs`, `WalletService\Services\WalletManager.cs`, `CourseService\*`, `EnrollmentService\*`, `examsolution\Program.cs`, `examsolution\Services\CrossModuleAdapters.cs`.
- **Risk of modification:** **Medium–High.** Breaking `Auth <-> Wallet` and `Attempt <-> Result` cycles changes sync return semantics if not paired with proper immediate/eventual UI feedback.

---

### Finding M-03: Shared-Database Anti-Pattern & Brittle Raw-BSON Coupling (`AnalyticsService` & `NotificationService`)
- **Existing implementation:**
  - `NotificationService\Services\MongoDbService.cs:16,49` directly opens `_authDbName` (`exam_auth_db`) as `UsersDatabase`, and `NotificationManagementService.cs:94-100,122-131,301-308` queries raw `BsonDocument` collection `"users"` reading field names `"UserId"`, `"_id"`, `"Email"`, `"Role"`, `"IsDeleted"` and hardcoding integer enum values `0=Student, 1=Teacher, 2=Admin, 3=SuperAdmin`.
  - `AnalyticsService\Services\MongoDbService.cs:40-50` and `AnalyticsManagementService.cs:24-440` directly read raw `BsonDocument` collections across **9 external databases** (`exam_auth_db`, `exam_exams_db`, `exam_attempts_db`, `exam_results_db`, `exam_questions_db`, `course_db`, `enrollment_db`, `wallet_db`, plus `exam_videos_db.student_progress` inline at `L382-384`), hardcoding field names (`"Status"`, `"IsDeleted"`, `"ScheduledStartTime"`, `"CreatedBy"`, `"Breakdown"`, `"IsPassed"`, `"Type"`, `"Amount"`) and magic integer enums (`Status == 3`, `[1,2]`, `[3,4]`, `[5,6,7]`, `2`, `4`).
- **Identified problem:** Both modules completely bypass the owning modules' public contracts and read private database internals via untyped `BsonDocument` lookups. Error-prone helper coercions (`ReadInt`, `ReadDouble`, `ReadBool` in `AnalyticsManagementService.cs:552-593`; `GetRoleValue` defaulting unknown values to `0/Student` in `NotificationManagementService.cs:301-308`) silently swallow schema drift.
- **Business impact:** Changing a single C# property name, moving an entity from `double` to `decimal`, serializing enums as strings, or normalizing a subdocument breaks dashboards, reports, and bulk notifications silently (returning `0`s or routing admin bulk emails to wrong users) with **zero compiler warnings**.
- **Recommended solution:** Eliminate cross-database access completely:
  - **AnalyticsService:** Maintain dedicated `analytics_db` pre-aggregated read projections (`exam_daily_stats`, `exam_overview_snapshots`, `student_analytics_summaries`, `revenue_ledger_summaries`) updated incrementally via Domain/Integration Events (`AttemptSubmitted`, `ResultEvaluated`, `EnrollmentCompleted`, `UserRegistered`, `QuestionAnswered`), or query slim `IAnalyticsQueryPort` contracts owned by each module.
  - **NotificationService:** Store minimal user contact/role projections (`notification_recipients`) synced from `AuthService` events (`UserCreated`, `UserEmailUpdated`, `UserRoleChanged`, `UserDeleted`) instead of scanning `exam_auth_db.users`.
- **Files affected:** `AnalyticsService\Services\MongoDbService.cs`, `AnalyticsService\Services\AnalyticsManagementService.cs`, `NotificationService\Services\MongoDbService.cs`, `NotificationService\Services\NotificationManagementService.cs`.
- **Risk of modification:** **High.** Requires backfilling initial projections for existing historical records before switching analytics/notifications away from cross-DB reads.

---

### Finding M-04: `CrossModuleAdapters.cs` Acting as Hidden Cross-DB Orchestrator & Transaction Script
- **Existing implementation:** `examsolution\Services\CrossModuleAdapters.cs` (576 lines) does far more than thin ACL translation:
  - `AttemptEvaluationSourceAdapter` (`L107-216`) directly injects `ExamAttemptService.Services.MongoDbService`, reads `ExamAttempt`, joins `Exam` and `Question` entities, writes back `ExamAttempt.Answers`/`Score`/`Status` directly (`L199-206`), and triggers `NotificationManagementService`.
  - `ExamAnalyticsProviderAdapter` (`L246-351`) directly injects `ExamAttemptService.Services.MongoDbService` and `ResultService.Services.MongoDbService`, downloads complete collections per exam into memory, and computes section/percentile metrics.
  - `ExamPurchaseCatalogAdapter` (`L541-555`) executes sequential N+1 queries across `ExamSeriesManagementService`.
- **Identified problem:** Host glue code reaches straight into internal `MongoDbService` collections of `ExamAttemptService` and `ResultService`, mutating another module's aggregates outside its service/domain invariant methods (`ExamAttempt` updates bypass `AttemptManagementService`).
- **Business impact:** Breaks module encapsulation permanently; if `ExamAttempt` persistence model changes (e.g., splitting `Answers` or adding optimistic concurrency), the host adapter silently breaks invariants or introduces race conditions.
- **Recommended solution:** Restrict each module's `MongoDbService` / persistence repositories to `internal` visibility inside its assembly so neither the host nor peer modules can query another module's collections directly. Expose narrow Application query/command ports (`IAttemptCommandPort`, `IResultAnalyticsPort`) or Domain Events (`AttemptEvaluatedEvent`) instead of cross-DB adapter code in the host.
- **Files affected:** `examsolution\Services\CrossModuleAdapters.cs`, `ExamAttemptService\Services\MongoDbService.cs`, `ResultService\Services\MongoDbService.cs`, `ExamService\*`.
- **Risk of modification:** **Medium.** Safe incremental refactor once module ports return typed DTOs instead of leaking DB access.

---

### Finding M-05: Inverted Port Definitions, Untyped `object` Contracts, and Optional DI (`= null`)
- **Existing implementation:**
  - `IExamQuestionDetailResolver` is declared inside an ASP.NET Controller file (`ExamService\Controllers\V1\ExamQuestionsController.cs:9-12`) and returns `Task<List<object>>`!
  - `IExamQuestionAutomation` (`ExamService\Services\ExamManagementService.cs:17-33`) defines `Questions` as `List<object>` (`CrossModuleAdapters.cs:414,442` casts `QuestionService.ToQuestionDto(q)` to `object`).
  - `ExamQuestionsController` (`L23`), `ExamManagementService` (`L44`), `AttemptManagementService` (`L22-23`), `EvaluationService` (`L20`), `AuthenticationService` (`L39`), and `ProctoringManagementService` (`L16`) inject required module dependencies with **`= null` default constructor parameters**, silently returning stub data (`{ id }`) or throwing late `InvalidOperationException` at runtime if DI wiring is omitted.
- **Identified problem:** Untyped `List<object>` contracts forfeit compile-time schema verification, confuse Swagger/serializers, and embed port definitions inside Presentation/Controller files. Optional `= null` service parameters hide broken DI graphs until runtime (`adminUsers.api.ts:106` note even reflects historical DI missing-service workarounds).
- **Business impact:** Silent runtime degradation (`GetQuestions` returning empty `{ id }` stubs instead of questions) or runtime `InvalidOperationException` crashes on misconfigured hosts/tests.
- **Recommended solution:** Move all module contract interfaces and strongly typed DTOs (`ExamQuestionSummaryDto`, `ImportedExamSectionDto`) into dedicated `*.Contracts` projects/folders (`ExamService.Contracts`, `QuestionBank.Contracts`, etc.) and make all required dependencies non-nullable constructor parameters validated at startup (`ValidateOnBuild` / `ValidateScopes`).
- **Files affected:** `ExamQuestionsController.cs`, `ExamManagementService.cs`, `AttemptManagementService.cs`, `EvaluationService.cs`, `AuthenticationService.cs`, `ProctoringManagementService.cs`, `CrossModuleAdapters.cs`, `Program.cs`.
- **Risk of modification:** **Low.** Pure compile-time signature cleanup verified immediately by existing integration tests and Swagger schema generation.

---

### Finding M-06: Dead & Broken `WalletServiceClient` HTTP Client Infrastructure
- **Existing implementation:** `Modules\EnrollmentService\Clients\WalletServiceClient.cs:6-62` defines an HTTP client calling relative path `"/api/internal/wallet/debit"` with `X-Internal-Service-Key`. `Program.cs:277` registers `AddScoped<WalletServiceClient>()` alongside raw `AddHttpClient()` (`L201`) with **no `BaseAddress`**, no timeout, no Polly retry/circuit breaker, and `EnrollmentManager` never injects it. Its DTO omits `Description` and hardcodes `SourceService = "EnrollmentService"`, diverging from `EnrollmentManager.DebitAsync` calls (`"CoursePurchase"`, `"ExamPurchase"`, `"ExamSeriesPurchase"`).
- **Identified problem:** Dead internal HTTP microservice scaffolding left over from an earlier split attempt. Because `HttpClient.BaseAddress` is unset, calling it throws `InvalidOperationException` at runtime.
- **Business impact:** Confuses developers into thinking `Enrollment <-> Wallet` communicates over resilient HTTP, increases DI/startup clutter, and represents dead unmaintained internal attack surface alongside `InternalWalletController`.
- **Recommended solution:** Since the target architecture is a Modular Monolith (with future microservice extraction path cleanly behind Application ports), remove `WalletServiceClient` and `InternalWalletController` (or keep internal HTTP strictly behind a feature-flagged microservice transport adapter outside core `EnrollmentService`), replacing direct `WalletManager` calls with an in-process `IWalletContract` port & Outbox/Saga orchestration.
- **Files affected:** `Modules\EnrollmentService\Clients\WalletServiceClient.cs`, `Modules\WalletService\Controllers\Internal\InternalWalletController.cs`, `examsolution\Program.cs`.
- **Risk of modification:** **Low** (first verify whether external scripts or `ApiIntegrationTests.cs:324,990` expect `/api/internal/wallet/*`; integration tests explicitly test `InternalWalletController`, so update tests in lockstep if removed/secured).

---

### Finding M-07: Cross-Module Data Contract Drift (`VideoClasses` vs `Course`, `ExamId` vs `Id`, `Taxonomy`)
- **Existing implementation:**
  1. `EnrollmentController.CheckAccess` (`EnrollmentController.cs:44-52`) only inspects `enrollment_db.enrollments` (returning `false` for free courses/teachers), diverging from `CoursesController.CheckCourseAccess` (`CoursesController.cs:322-328`) which grants access when `CoursePrice == 0` or `IsStaff()`.
  2. `VideoClassesService` bypasses `EnrollmentService` and `CourseService` completely, recording paid purchases in `wallet_db` as `SourceService = "VideoCoursePurchase"` and storing student enrollment in `exam_videos_db.student_progress`, making them invisible to `EnrollmentService` and `AnalyticsService` dashboard totals.
  3. `AttemptManagementService.CreateAndValidateAttemptAsync` (`L85`) persists the caller-supplied `examId` (which may be a Mongo/Entity GUID `Exam.Id` resolved by `GetExamByIdAsync`) onto `ExamAttempt.ExamId`, whereas `ExamAnalyticsProviderAdapter` (`L261`) and `Results` join on `exam.ExamId` (`"EXM-..."`), breaking attempt/result analytics joins when GUIDs are passed.
  4. `ExamService\Models\Exam.cs:262-346` duplicates CSV & Auto-Generation DTO classes defined in `QuestionBankService\Models\Question.cs:256-303`.
- **Identified problem:** Modules disagree on canonical identifiers (`Id` vs `ExamId`/`CourseId`), access rules, and purchase channels, and duplicate integration models across assemblies.
- **Business impact:** Students lose course access inconsistencies across endpoints, attempt results disappear from teacher analytics when started by GUID, and paid video course revenue vanishes from admin dashboards.
- **Recommended solution:** Enforce canonical external Aggregate IDs everywhere (`exam.ExamId` stored on `ExamAttempt` and `ExamResult` via `AttemptExamMetadata.ExamId`), unify course/exam/series entitlement evaluation inside `EnrollmentService` (single source of truth for access), share integration DTOs in `Contracts`, and route `VideoClassesService` purchases through `EnrollmentService`.
- **Files affected:** `AttemptManagementService.cs`, `EnrollmentController.cs`, `CoursesController.cs`, `VideoClassesService\*`, `Exam.cs`, `Question.cs`, `CrossModuleAdapters.cs`.
- **Risk of modification:** **Medium.** Normalizing `ExamAttempt.ExamId` cleanly prevents future orphan metrics; existing historical `ExamAttempt` records written with GUIDs need a one-time backfill script.

---

## 4. Target Inter-Module Communication Plan

| Workflow | Current Mechanism | Target Mechanism (Modular Monolith) |
|---|---|---|
| **Submit Exam -> Grade -> Notify** | Synchronous nested adapter chain across 4 modules + blocking SMTP | 1) `SubmitAttemptCommand` marks `Submitted` & writes Outbox event (or fast sync objective score + Outbox `AttemptEvaluatedEvent`) <br/> 2) Async `Result` + `Notification` + `Analytics` handlers via Outbox/Worker |
| **Course / Exam / Series Purchase** | Direct `WalletManager.DebitAsync` + `Enrollment` insert + `Course` count `$inc` (no tx) | `PurchaseItemCommand` uses MongoDB Replica Set Tx (when same cluster/DB or Saga + `WalletDebitReservation`) + emits `EnrollmentActivatedEvent` -> `Course` increments count |
| **Referral Signup / Code Apply** | Circular synchronous adapters (`Auth <-> Wallet`) + error-prone manual compensation | `Auth` verifies user & emits `UserVerifiedWithReferralEvent` -> `Wallet` handler credits dual 100 coins atomically in one `Wallet` DB tx and emits `ReferralRewardedEvent` -> `Auth` marks `ReferralRewarded` |
| **Proctor Suspends Student** | Sync `IProctoringAttemptSuspender` -> `TerminateAttemptAsync` (split-brain on error) | `SuspendSessionCommand` emits `ProctoringSessionSuspendedEvent` via Outbox -> `ExamAttempt` terminates attempt + closes WebSocket channel (or atomic handler) |
| **Analytics & Student Progress** | Cross-DB raw `BsonDocument` `.ToListAsync()` scans | Event-driven materialized views (`ExamStatsProjection`, `StudentSummaryProjection`, `RevenueProjection`) maintained by `Analytics` consumers |
| **Exam CSV / Random Generation** | `IExamQuestionAutomation` returning `List<object>` | Typed `IQuestionBankContracts` query/command returning strongly-typed DTOs (`ExamQuestionDto`), validated *before* DB commit |
