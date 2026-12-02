# DATABASE_SCHEMA_AUDIT.md

**Project:** ExamPlatform / ExamSolution  
**Database Engine:** MongoDB (`MongoDB.Driver` `3.0.0`, Target: Production MongoDB Replica Set)  
**Scope:** All 12 Logical Databases, 25+ Collections, Index Definitions, Query Patterns, Write Semantics & Document Design  
**Audit Date:** 2026-11-29  

---

## 1. MongoDB Topology & Database/Collection Catalog

A single `IMongoClient` singleton is registered in `examsolution\Program.cs:122` (`new MongoClient(sharedMongoConnectionString)` with default driver settings) and shared across 12 `MongoDbService` singletons representing separate logical MongoDB databases:

| Module | Config Key (`MongoDb:*`) | Default Database | Collections & Model Types |
|---|---|---|---|
| **AuthService** | `AuthDatabase` | `exam_auth_db` | `users` (`User`), `roles` (`Role`), `permissions` (`Permission`), `audit_logs` (`AuditLog`), `security_events` (`SecurityEvent`) |
| **ExamService** | `ExamDatabase` | `exam_exams_db` | `exams` (`Exam`), `exam_series` (`ExamSeries`) |
| **QuestionBankService** | `QuestionBankDatabase` | `exam_questions_db` | `questions` (`Question`), `question_versions` (`QuestionVersion`), `categories` (`Category`), `subjects` (`Subject`), `topics` (`Topic`), `difficulties` (`Difficulty`), `tags` (`Tag`) |
| **ExamAttemptService** | `ExamAttemptDatabase` | `exam_attempts_db` | `exam_attempts` (`ExamAttempt`) |
| **ResultService** | `ResultDatabase` | `exam_results_db` | `results` (`ExamResult`), `certificates` (`Certificate`) |
| **ProctoringService** | `ProctoringDatabase` | `exam_proctoring_db` | `proctoring_sessions` (`ProctoringSession`) |
| **NotificationService** | `NotificationDatabase` | `exam_notifications_db` | `notifications` (`Notification`), `templates` (`NotificationTemplate`), `preferences` (`UserNotificationPreferences`), `notification_recipients` (`NotificationRecipient`) |
| **CourseService** | `CourseDatabase` | `course_db` | `courses` (`Course`, embeds `Sections` -> `Items`; YouTube-only video `ContentUrl`, optimistic `Version`) |
| **EnrollmentService** | `EnrollmentDatabase` | `enrollment_db` | `enrollments` (`Enrollment`), `exam_enrollments` (`ExamEnrollment`), `exam_series_enrollments` (`ExamSeriesEnrollment`), `enrollment_outbox` (`OutboxMessage`) |
| **WalletService** | `WalletDatabase` | `wallet_db` | `wallets` (`Wallet`), `wallet_transactions` (`WalletTransaction`), `referrals` (`ReferralRecord`), `wallet_outbox` (`OutboxMessage`) |
| **VideoClassesService** | `VideoClassesDatabase` | `exam_videos_db` | `courses` (`Course`), `chapters` (`Chapter`), `lessons` (`Lesson`, YouTube-only video URLs), `student_progress` (`StudentProgress`, unique `{StudentId, CourseId}`), `comments` (`VideoComment`), `live_classes` (`LiveClass`, sliced `-200`), `live_class_messages` (`LiveClassChatRecord`) |
| **AnalyticsService** | `AnalyticsDatabase` | `analytics_db` | `reports` (`AnalyticsReport`), `exam_analytics_projections` (`ExamAnalyticsProjection`), `student_analytics_projections` (`StudentAnalyticsProjection`), `platform_analytics_projections` (`PlatformAnalyticsProjection`) |
| **StorageService** | `StorageDatabase` | `exam_storage_db` | `media_assets` (`MediaAsset` tracking uploaded PDFs & images ownership) |
| **BuildingBlocks / Worker Queue** | `WorkerDatabase` (or `<prefix>_worker` in isolated tests) | `exam_worker_db` | `background_jobs` (`OutboxMessage`), `background_job_results` (`BackgroundJobResult`), `processed_messages` (`ProcessedMessage`), `dead_letter_outbox` (`DeadLetterOutboxMessage`) |

### Phase 7 Outbox, Inbox, Worker Queue, Schema & Redis Additions (2026-11-30)
- **Outbox / Inbox / Dead-Letter Collections:** Standardized across `ExamAttemptService`, `NotificationService` (`notification_outbox`), `WalletService`, `EnrollmentService`, and `MongoBackgroundJobQueue` via [`MongoOutboxProcessor.cs`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Persistence/MongoOutboxProcessor.cs) and [`InboxAndDeadLetter.cs`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Persistence/InboxAndDeadLetter.cs):
  - `processed_messages`: unique compound index on `(MessageId, ConsumerName)` preventing duplicate side effects across retries/workers.
  - `dead_letter_outbox`: stores exhausted outbox/job messages beyond `MaxRetries`.
  - `background_jobs` + `background_job_results` (unique index `idx_job_results_jobId_unique` on `JobId`) tracking async jobs (`BackgroundJobTypes`: CSV question import, bulk notification dispatch, analytics exam/platform projections, certificate PDF pre-generation, proctoring risk rollup).
- **Entity Schema Additions:**
  - `User` (`AuthService`): added `SecurityStamp` field (`sst` JWT claim) rotated on password changes, token revocation, deactivation, locking, deletion, and role changes.
  - `ProctoringSession` (`ProctoringService`): added `LastHeartbeatAt` persisted with 30s throttle alongside Redis heartbeat keys.
- **Redis Keyspace (`ResilientRedisCache` / `IPlatformCache`, falling back cleanly to `IMemoryCache` on Redis unavailability):**
  - `exam:def:{examId}` — Published exam definition cache-aside (`2m` TTL, invalidated on Exam/Section/Question/Candidate/Version/CSV writes).
  - `qb:v{gen}:bundle:{hash}` — Generation-versioned QuestionBank question bundles invalidated atomically via `IncrementGenerationAsync("qb")`.
  - `auth:sec:{userId}` — User `SecurityStamp` + active lock snapshot (`60s` TTL) checked by `JwtBearerEvents.OnTokenValidated` (`ITokenSecurityValidator`).
  - `auth:perms:v{gen}:{userId}` — Generation-tokenized RBAC permissions invalidated on role/permission mutations.
  - `proctor:own:{sessionId}` & `proctor:hb:{sessionId}` — Proctoring session ownership and heartbeat cache keys.
  - `cert:pdf:{cert.Id}` — Pre-generated certificate PDF payload cache.
  - `"auth:{ip}"` counter via `IPlatformCache.IncrementCounterAsync` (`1m` fixed window) in [`DistributedRateLimitingMiddleware.cs`](file:///f:/New_folder/examsln_v2/backend/BuildingBlocks/Observability/DistributedRateLimitingMiddleware.cs).

### Phase 8 Observability, Template Parity & Backup Notes (2026-11-30)
- **API & Worker Template Database Parity:** Unified [`Workers/ExamSolution.Worker/appsettings.Template.json`](file:///f:/New_folder/examsln_v2/backend/Workers/ExamSolution.Worker/appsettings.Template.json) to match [`examsolution/appsettings.Template.json`](file:///f:/New_folder/examsln_v2/backend/examsolution/appsettings.Template.json) and module code defaults (`exam_auth_db`, `exam_exams_db`, `exam_results_db`, `exam_attempts_db`, `exam_notifications_db`, `exam_questions_db`, `exam_proctoring_db`, `exam_videos_db`, `course_db`, `enrollment_db`, `wallet_db`, `analytics_db`, `exam_storage_db`, `exam_worker_db`).
- **Replica Set Keyfile & Cache Guard:** Added [`mongo-entrypoint.sh`](file:///f:/New_folder/examsln_v2/backend/docker/mongo-init/mongo-entrypoint.sh) writing container-local `0400` keyfile and configurable `--wiredTigerCacheSizeGB` (`MONGO_WIREDTIGER_CACHE_GB`, default `0.5`) so 3 local `mongo:8.0` nodes do not overcommit host RAM.
- **Full-Cluster Oplog PITR Backup/Restore URI:** [`backup-mongo.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/backup-mongo.sh) and [`restore-mongo.sh`](file:///f:/New_folder/examsln_v2/backend/scripts/restore-mongo.sh) use `/?replicaSet=rs0&authSource=admin` (without `/admin` DB path, which `mongodump --oplog` requires for full-cluster oplog snapshots).

### Phase 9 Load Test Seeding & Concurrency Invariants (2026-12-02)
- **Isolated API-Driven Load Test Seed Artifact:** [`seed-loadtest.cjs`](file:///f:/New_folder/examsln_v2/backend/Tests/LoadTests/scripts/seed-loadtest.cjs) provisions 10 published MCQ questions (`/api/v1/questions`), a published/activated Free exam (`/api/v1/exams`), and virtual student accounts (`/api/v1/users`) into git-cleanable `Tests/LoadTests/data/seed-data.json` without mutating production schema indexes.
- **Verified Multi-Document & Atomic Store Invariants Under Concurrency:** [`Phase9ConcurrencyInvariantTests.cs`](file:///f:/New_folder/examsln_v2/backend/Tests/ExamPlatform.Tests/Phase9ConcurrencyInvariantTests.cs) verified across `ExamAttemptService`, `ResultService`, and `WalletService`: out-of-order autosave revisions preserve the highest revision without answer loss, idempotent replays remain duplicate-free, 5 simultaneous submit requests per attempt produce exactly 1 `ExamResult`, overdue attempt recovery cleanly finalizes expired attempts, and 30 concurrent wallet purchases on a 100-coin balance allow 1 purchase with exact `Balance == ComputeLedgerBalance` parity (`20m`).
- **Load-Test Compose Pool Override:** [`docker-compose.k6.yml`](file:///f:/New_folder/examsln_v2/backend/docker/docker-compose.k6.yml) raises `MongoDb__MaxConnectionPoolSize=1000` only when explicitly layered onto Docker load-test runs.

---

## 2. Database, Schema & Query Findings

### Finding D-01: Sync-Over-Async Index Initialization, Unconfigured `MongoClient` Pool & Silent Error Swallowing
- **Existing implementation:** `Program.cs:122` instantiates `new MongoClient(sharedMongoConnectionString)` with default `MongoClientSettings` (`MaxConnectionPoolSize = 100`, default timeouts). Every single one of the 12 `MongoDbService` constructors executes `EnsureIndexesAsync().GetAwaiter().GetResult()`, and their `TryCreateIndexAsync` helpers wrap `Indexes.CreateOneAsync(...)` in empty `catch (MongoCommandException ex) when (ex.Code is 85 or 86 or 11000) { }` blocks with zero logging.
- **Identified problem:**
  1. Blocking constructor calls freeze DI container resolution during startup and mask index creation conflicts (`85` = IndexOptionsConflict, `86` = IndexKeySpecsConflict, `11000` = DuplicateKey). If an existing index conflicts with a tightened unique/compound definition, MongoDB silently keeps the broken old index forever!
  2. Default `MaxConnectionPoolSize = 100` shared across 12 databases/modules cannot sustain 1,000–5,000 concurrent exam students making uncached DB calls; no explicit `WriteConcern.WMajority`, `RetryWrites = true`, `ReadPreference`, or `WaitQueueTimeout` is tuned for Replica Set deployments.
- **Business impact:** Silent missing/stale unique indexes cause data corruption in production; startup hangs under network latency; connection pool exhaustion (`MongoWaitQueueFullException`) hits at peak exam start.
- **Recommended solution:** Configure `MongoClientSettings` explicitly from environment (`MaxConnectionPoolSize = 400–600` per replica, `MinConnectionPoolSize = 50`, `WaitQueueTimeout = 10s`, `ServerSelectionTimeout = 5s`, `RetryWrites = true`, `WriteConcern.WMajority`). Replace `.GetAwaiter().GetResult()` with a single async `MongoIndexMigrationHostedService` that logs warnings/errors, handles idempotent index upgrades cleanly, and gates readiness (`/health/ready`).
- **Files affected:** `examsolution\Program.cs`, all 12 `Modules\*\Services\MongoDbService.cs`.
- **Risk of modification:** **Low–Medium.** Async index runner must run before accepting traffic; pre-cleaning duplicate documents is required before applying new `Unique = true` indexes on live production data.

---

### Finding D-02: Critical Missing Unique Indexes Enabling Duplicate Records & Split Financial State
- **Existing implementation:** Multiple business-unique keys lack `Unique = true` or partial unique filters across collections:
  - `wallet_db.wallets`: `idx_wallets_userId` (`WalletService\Services\MongoDbService.cs:29-31`) is **NOT Unique**, while `GetBalanceAsync` runs `FindOneAndUpdateAsync(..., IsUpsert = true)`.
  - `enrollment_db`: `idx_enrollments_user_course`, `idx_exam_enrollments_user_exam`, `idx_series_enrollments_user_series` (`EnrollmentService\Services\MongoDbService.cs:29-42`) are **all NON-UNIQUE** (and `EnrollmentId` has no unique index).
  - `exam_attempts_db.exam_attempts`: `idx_attempts_exam_student_status` (`ExamAttemptService\Services\MongoDbService.cs:29-31`) is **NON-UNIQUE** — no partial unique constraint prevents multiple `InProgress`/`Paused` attempts per `(ExamId, StudentId)`.
  - `exam_proctoring_db.proctoring_sessions`: `idx_proctoring_attemptId_status` (`ProctoringService\Services\MongoDbService.cs:29-31`) is **NON-UNIQUE**.
  - `exam_results_db.certificates`: `idx_certificates_resultId` and `idx_certificates_code` (`ResultService\Services\MongoDbService.cs:41-47`) are **NON-UNIQUE**.
  - `exam_exams_db.exams` (`idx_exams_examId`) and `exam_series` (`idx_exam_series_id`): **NON-UNIQUE**.
  - `exam_auth_db`: `users.Phone` (sparse, non-unique), `roles.Name` (non-unique), `permissions.Name` (non-unique).
  - `exam_questions_db`: `categories.Name`, `subjects(CategoryId, Name)`, `topics(SubjectId, Name)`, `difficulties.Name`, `tags.Name`: **zero unique constraints**.
  - `exam_notifications_db.preferences`: `idx_notif_prefs_userId` (`UserId`) is **NON-UNIQUE**.
  - `exam_videos_db.student_progress`: `idx_vc_progress_student_course` is **NON-UNIQUE**; `courses` has **zero indexes**.
- **Identified problem:** Application code uses TOCTOU read-then-insert (`AnyAsync` / `FirstOrDefaultAsync` then `InsertOneAsync`) or `Upsert` without backing unique indexes in MongoDB. Under concurrent requests, MongoDB happily inserts duplicate wallets, active attempts, enrollments, certificates, proctoring sessions, roles, and taxonomy items.
- **Business impact:** Split wallet balances across two `Wallet` rows per user, double active exam attempts bypassing timers, duplicate paid enrollments and double-counted `EnrollmentCount`, duplicate verification codes/certificates, and duplicate categories breaking taxonomy dropdowns.
- **Recommended solution:** Add deduplication data-fix migration scripts first, then enforce `Unique = true` indexes on `wallets.UserId`, `enrollments(UserId,CourseId)`, `exam_enrollments(UserId,ExamId)`, `exam_series_enrollments(UserId,SeriesId)`, `certificates.{ResultId,VerificationCode}`, `exams.ExamId`, `exam_series.SeriesId`, `preferences.UserId`, `student_progress(StudentId,CourseId)`, taxonomy `(ParentId, NormalizedName)`, `roles.NormalizedName`, `permissions.Name`, plus **partial unique indexes**:
  - `exam_attempts`: unique `{ ExamId: 1, StudentId: 1 }` with `PartialFilterExpression: { Status: { $in: [1, 2] } }` (`InProgress`, `Paused`)
  - `proctoring_sessions`: unique `{ AttemptId: 1 }` with `PartialFilterExpression: { Status: 0 }` (`Active`).
- **Files affected:** `MongoDbService.cs` and corresponding insert/upsert services across `WalletService`, `EnrollmentService`, `ExamAttemptService`, `ProctoringService`, `ResultService`, `ExamService`, `QuestionBankService`, `AuthService`, `NotificationService`, `VideoClassesService`.
- **Risk of modification:** **Medium–High on existing data.** Creating unique indexes on production DB fails (`E11000`) if duplicates already exist; requires an idempotent pre-migration dedup script before index creation.

---

### Finding D-03: Dead Indexes & Forced Full Collection Scans (`COLLSCAN`)
- **Existing implementation:**
  1. **Broken `idx_users_email` on Auth Hot Paths:** `AuthenticationService.cs:60,152,244,325,351,507` and `UserService.cs:75` query `u.Email.ToLower() == normalizedEmail`. In MongoDB, `$toLower` expressions prevent use of B-tree index `idx_users_email` (`{ Email: 1 }`) unless a matching collation or canonical lowercase field is stored and queried directly. Same pattern on unindexed `u.UserName.ToLower()` (`L513`) and `u.PendingEmail.ToLower()` (`L152,325`).
  2. **Refresh Token COLLSCAN:** `AuthenticationService.RefreshTokenAsync:414` and `RevokeTokenAsync:982` execute `u.Sessions.Any(s => s.RefreshToken == request.RefreshToken)` — **no index exists on `Sessions.RefreshToken`**.
  3. **Dead `$text` Index vs Regex COLLSCAN in QuestionBank:** `QuestionBankService\Services\MongoDbService.cs:37-39` builds `$text` index `idx_questions_text_search`, **yet `QuestionService.GetAllQuestionsAsync:83-87` runs `fb.Regex(q => q.QuestionText, new BsonRegularExpression(escaped, "i"))`**, forcing a full collection scan. Likewise `SelectRandomBankQuestionsAsync:937-938` queries `DifficultyId` with regex `^{diff}$`, `"i"`.
  4. **Course Regex Scan:** `CourseManagementService.SearchCoursesAsync:207-218` and `VideoClassesService.CourseManagementService.SearchCoursesAsync:191-196` run unanchored `BsonRegularExpression(..., "i")` across `Title`/`Description`/`CourseId`.
  5. **Catastrophic Analytics Scan:** `AnalyticsManagementService.GetStudentAnalyticsAsync:380` runs `_mongoDb.Results.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync()`, fetching **every single `ExamResult` in the database** on any user analytics endpoint call!
  6. **Unindexed Cross-DB Bulk Query:** `NotificationManagementService.SendBulkNotificationAsync:123-126` queries `exam_auth_db.users` by `{ IsDeleted: false, Role: roleVal }` — `idx_users_active` lacks `Role`.
- **Identified problem:** Critical, high-frequency queries (every user login, token refresh, question search, course search, student analytics load) bypass indexes completely and trigger `COLLSCAN`s reading full documents into memory.
- **Business impact:** Under 1,000–5,000 students logging in and refreshing 2-hour JWTs, full `users` table scans + massive `Results` downloads drive MongoDB CPU and disk IOPS to 100%, collapsing API responsiveness.
- **Recommended solution:** Store canonical `EmailNormalized`/`UserNameNormalized`/`PendingEmailNormalized` (lowercase) on `User` and query with direct equality (`==`); hash & extract `Sessions` or index `Sessions.RefreshTokenHash`; replace unanchored regex searches with `$text` search (with prefix/Atlas Search or dedicated `SearchKeywords`) and direct equality on `DifficultyId`; add `{ IsDeleted: 1, Role: 1, IsActive: 1 }` on `users`; immediately replace `GetStudentAnalyticsAsync` full scan with indexed `{ UserId: 1 }` + MongoDB `$facet`/`$group` aggregation.
- **Files affected:** `AuthService\{Models\User.cs, Services\AuthenticationService.cs, Services\MongoDbService.cs}`, `QuestionBankService\Services\QuestionService.cs`, `CourseService\Services\CourseManagementService.cs`, `AnalyticsService\Services\AnalyticsManagementService.cs`, `NotificationService\Services\NotificationManagementService.cs`.
- **Risk of modification:** **Medium.** Querying `EmailNormalized` requires backfilling existing `users` documents (ensure lowercase `Email` already holds normalized values or populate `EmailNormalized`).

---

### Finding D-04: BSON 16 MB Document Bloat & Unbounded Embedded Arrays
- **Existing implementation:**
  1. **`ProctoringSession.Snapshots` (`ProctoringSession.cs:49,67-74`, `ProctoringManagementService.cs:134-141`):** Stores raw `ImageBase64` snapshots (validated up to **5 MB per image**, `$slice: -50` = **up to 250 MB per document**) directly inside the `ProctoringSession` BSON document!
  2. **`ExamAttempt.ActivityLog` (`ExamAttempt.cs:35`, `AttemptManagementService.cs:509-522`):** `$push`es an entry on every start/pause/resume/save/sync/flag/navigate/submit with **no `$slice` cap**, and `GetAttemptByIdAsync` fetches the entire document on every API hit.
  3. **`LiveClass.ChatMessages` (`VideoClassesService\Models\VideoModels.cs:257`, `LiveClassService.cs:123-128`):** `$push`es unbounded chat messages directly into `LiveClass` document without `$slice` or separate collection.
  4. **`Exam.AllowedStudents` & `BlockedStudents` (`Exam.cs:59-60`), `Exam.Sections`, `Course.Sections`/`Items`, `User.Sessions` (`User.cs:71`):** All stored as unbounded embedded arrays on root aggregates, loaded on almost every `GET` or access check.
- **Identified problem:** MongoDB enforces a strict **16 MB hard limit per BSON document**. Inline Base64 proctoring images quickly shatter 16 MB; unbounded `ActivityLog`, `ChatMessages`, and 5,000+ `AllowedStudents` bloat working sets and force MongoDB + Kestrel to transfer multi-megabyte documents on routine reads.
- **Business impact:** Proctoring sessions crash with `BsonSerializationException` / `Document exceeds maximum size 16777216 bytes` mid-exam, halting violation recording/suspension; large `Exam` and `ExamAttempt` documents saturate network bandwidth under 5,000 concurrent students.
- **Recommended solution:**
  - Extract `Snapshots` (store JPEG blobs in S3/GCS Object Storage; persist only metadata rows `proctoring_snapshots` in MongoDB with `SessionId` FK + TTL), `ProctoringViolations` (if large), `AttemptActivityLogs` (`attempt_activity_logs` append-only collection + TTL), `LiveClassChatMessages` (`live_class_messages` append-only collection), `UserSessions` (`user_sessions` collection with TTL on `ExpiresAt` + unique `RefreshTokenHash`), `ExamAccessOverrides` / `ExamAllowedStudents`, and normalize `CourseSections`/`CurriculumItems` for large courses.
- **Files affected:** `ProctoringSession.cs`, `ProctoringManagementService.cs`, `ExamAttempt.cs`, `AttemptManagementService.cs`, `VideoModels.cs`, `LiveClassService.cs`, `User.cs`, `AuthenticationService.cs`, `Exam.cs`, `Course.cs`.
- **Risk of modification:** **High.** Collection normalization changes document layouts and requires migrating existing embedded subdocuments cleanly via dual-read or background migration scripts.

---

### Finding D-05: Missing Compound, Multikey, Sorting & TTL Indexes
- **Existing implementation:** Key queries filter + sort or inspect nested arrays without supporting indexes:
  - `exam_notifications_db.notifications`: `GetUserNotificationsAsync(unreadOnly: true)` filters `(UserId, IsRead: false)` and sorts `CreatedAt DESC`, yet `MongoDbService.cs:31-38` only has `(UserId, CreatedAt)` and `(UserId, IsRead)` separately; **`ExpiresAt` (`Notification.cs:48`) has NO TTL index** and is never purged.
  - `exam_auth_db.audit_logs` & `security_events`: indexed only by `(UserId, Timestamp DESC)`; global admin queries (`GetAllAuditLogsAsync`, `GetAllSecurityEventsAsync`) lack `{ Timestamp: -1 }` and `{ EventLevel: 1, Timestamp: -1 }`, plus **no TTL retention index**.
  - `wallet_db.wallet_transactions`: `idx_wallet_txns_user_ts` (`{ UserId: 1, Timestamp: -1 }`) omits `Type` when filtering `GetTransactionsAsync(..., type)` and has no `{ Type: 1 }` for analytics.
  - `exam_attempts_db.exam_attempts`: lacks `{ ExamId: 1, StartedAt: -1 }`, `{ Status: 1, DeadlineAt: 1 }` (needed for deadline worker), `{ StartedAt: -1 }`, and multikey `Answers.QuestionId`.
  - `exam_results_db.results`: lacks `{ ExamId: 1, Status: 1, TotalScore: -1, CalculatedAt: 1 }` (leaderboards/rank), `{ UserId: 1, CalculatedAt: -1 }`, `{ CalculatedAt: -1 }`, and multikey `Breakdown.QuestionId`.
  - `exam_exams_db`: lacks `{ Status: 1, ScheduledStartTime: 1 }`, `{ Status: 1, CreatedAt: -1 }`, `{ ParentExamId: 1, Version: 1 }`; `exam_series` lacks `{ IsPublished: 1, CreatedAt: -1 }`.
  - `exam_questions_db.questions`: only `{ SubjectId: 1, TopicId: 1, DifficultyId: 1 }`, `{ IsExamExclusive: 1, ExclusiveExamId: 1 }`, and dead `$text` exist; lacks `{ IsActive: 1, IsExamExclusive: 1, Status: 1, CreatedAt: -1 }`, `{ CategoryId: 1, SubjectId: 1, TopicId: 1 }`, `{ Status: 1, IsActive: 1, UpdatedAt: 1 }`, `{ CreatedBy: 1 }`.
  - `course_db.courses`: lacks `{ Status: 1, EnrollmentCount: -1, CreatedAt: -1 }`, `{ Status: 1, CreatedAt: -1 }`, `InstructorIds`.
  - `enrollment_db`: lacks `{ UserId: 1, Status: 1, EnrolledAt: -1 }`, `{ Status: 1 }`.
  - `exam_videos_db.courses`: **0 indexes** defined (`MongoDbService.cs:29-48`).
- **Identified problem:** Queries fall back to blocking in-memory `SORT` stages (which abort in MongoDB when sort buffer >32 MB / 100 MB) and full collection scans, while append-only logs/notifications grow unboundedly.
- **Business impact:** Query crashes (`QueryExceededMemoryLimitNoDiskUseAllowed`), high DB latency under exam/analytics load, and steadily inflating MongoDB Atlas/VPS storage costs.
- **Recommended solution:** Deploy the complete Index Matrix in Section 3 below following the **ESR rule** (Equality -> Sort -> Range), convert append-only collections (`notifications`, `audit_logs`, `security_events`, `proctoring_snapshots`) to include **TTL indexes**, and add explicit projections + pagination everywhere.
- **Files affected:** All 12 `MongoDbService.cs` files.
- **Risk of modification:** **Low–Medium.** Index builds on large collections should run in background / rolling index build without downtime.

---

### Finding D-06: Lost-Update Races, Non-Atomic Mutations & Dangerous Read-Modify-Replace Patterns
- **Existing implementation:**
  1. **`WalletManager.DebitAsync` (`WalletManager.cs:106-139`):** Inserts `WalletTransaction` *before* checking/deducting `Wallet.Balance`, and returns `true` on `DuplicateKey` (`line 112`) before verifying balance debit — enabling **0-coin free purchases under concurrent double-click**.
  2. **Whole-Array/Whole-Document Overwrites:**
     - `AttemptManagementService.SaveAnswerAsync:298`, `SyncAnswersBulkAsync:337`, `ToggleFlagAsync:370` read whole `ExamAttempt` and `.Set(a => a.Answers, ...)` without positional `$`/`arrayFilters` or `Status == InProgress` in filter — concurrent auto-saves lose answers and overwrite post-submit state.
     - `AuthenticationService`: `.Set(u => u.Sessions, activeSessions)` (`L223,287,448,719,778,823`) clobbers concurrent device logins; `HandleFailedLoginAttempt:1374-1375` sets `user.FailedLoginAttempts + 1` instead of `$inc`; `VerifyRecoveryCodeAsync` overwrites array without atomic pull.
     - `EvaluationService.GradeQuestionAsync:284` calls `ReplaceOneAsync` (concurrent staff grading two questions loses one grade).
     - `ProctoringManagementService.ReportViolationAsync:77-125` reads stale `Violations` and writes `RiskScore`; `SubmitSnapshotAsync` runs 5 sequential `ReportViolationAsync` loops overwriting `RiskScore`.
     - `LiveClassService.VotePollAsync:163`, `ProgressTrackingService.UpdateLessonProgressAsync:141-150`, `AddNoteAsync`, `AddBookmarkAsync` overwrite whole arrays/dictionaries.
     - `CourseManagementService.ReorderSectionsAsync:305-316` & `ReorderCurriculumItemsAsync:423-431` replace `Sections`/`Items` matching only `.Count ==` without distinct ID check — **passing `[idA, idA]` deletes `idB` permanently**.
     - `ExamManagementService.CreateNewVersionAsync:684-712` parses `double` version + runs two non-atomic writes, creating colliding `"1.1"` docs with duplicate `IsLatestVersion = true`.
     - `AttemptManagementService.ResumeAttemptAsync:169-170` adds `LastPausedAt` delta without checking `Status == Paused`, doubling paused time on concurrent requests.
- **Identified problem:** Absence of atomic MongoDB update operators (`$inc`, `$addToSet`, `$pull`, positional `$[elem]` `arrayFilters`), missing status preconditions in update filters, and absence of optimistic concurrency tokens (`Version` / `RowVersion` ETag checks on `ReplaceOneAsync`).
- **Business impact:** Silent data loss (student answers, grades, notes, sessions, poll votes, course sections), security bypasses (lockout & recovery replay), and direct revenue loss (free concurrent purchases).
- **Recommended solution:**
  - Use optimistic concurrency (`Version` long field incremented on every aggregate save and checked in filter `Builders<T>.Filter.Eq(x => x.Version, expectedVersion)`) on `Exam`, `Question`, `Course`, `ExamResult`.
  - Replace full-array `.Set(...)` with atomic operators: `$[elem]` `arrayFilters` / upsert-by-`(AttemptId, QuestionId)` for answers, `$pull`/`$push` with `$slice` (or normalized collections) for sessions/logs, `$inc` for failed logins/counters, and status-guarded filters (`Status == InProgress`, `Status == Paused`).
  - Wrap `Wallet.DebitAsync` and `Enrollment` creation in MongoDB Replica Set multi-document transactions (`StartTransactionAsync`).
- **Files affected:** `WalletManager.cs`, `AttemptManagementService.cs`, `AuthenticationService.cs`, `EvaluationService.cs`, `ProctoringManagementService.cs`, `CourseManagementService.cs`, `ExamManagementService.cs`, `LiveClassService.cs`, `ProgressTrackingService.cs`.
- **Risk of modification:** **Medium–High.** Updating answer persistence (`arrayFilters` or normalized `attempt_answers`) and adding concurrency versioning requires careful integration testing.

---

### Finding D-07: Data Type, Schema Consistency & BSON Serialization Bugs
- **Existing implementation:**
  1. **`Notification.Data` (`Notification.cs:34,182`) & `Violation.Metadata` (`ProctoringSession.cs:64`):** `Dictionary<string, object>` populated from ASP.NET `[FromBody]` (`System.Text.Json`) holds boxed `JsonElement` instances; **`MongoDB.Driver` 3.0.0 throws `NotSupportedException` / BSON serialization error** at runtime when inserting structured metadata!
  2. **`UserNotificationPreferences` Replacement Crash (`NotificationsController.cs:121`, `NotificationManagementService.cs:261-265`):** Accepting entity `UserNotificationPreferences` binds a fresh `Id` GUID on missing JSON `id`, causing `ReplaceOneAsync` to fail with immutable `_id` error.
  3. **`Question.DifficultyId` Type Confusion (`Question.cs:34`, `QuestionService.cs:1617-1635`):** Stores `Difficulty.Name` (`"Easy"`) when resolved via CSV/names vs `Difficulty.Id` GUID via UI/CRUD, breaking cross-filtering and auto-generation rules.
  4. **`ExamResult.Percentage` Not Persisted (`Result.cs:26`):** Computed getter-only property (`TotalScore / MaxScore * 100`), omitted by `MongoDB.Driver` during BSON serialization unless backed by a field or read consistently everywhere.
  5. **`ExamAttempt.ExamId` ID Mismatch (`AttemptManagementService.cs:85`):** Stores request-supplied GUID `Id` instead of canonical `Exam.ExamId` (`EXM-...`).
  6. **Wallet Monetary Scale (`WalletManager.cs:87,153`):** Accepts unrounded `decimal` (e.g., `10.1234m`) despite `Decimal128` serialization without scale enforcement.
- **Identified problem:** Mixed schema semantics (`DifficultyId` holding strings vs GUIDs, `ExamAttempt.ExamId` holding GUID vs `EXM-...`), unserialized types (`JsonElement`), and computed/immutable fields cause silent mismatches or HTTP 500 crashes.
- **Business impact:** Failed notification requests with custom metadata, broken preference saves, missing questions in auto-generated exams, missing results in analytics, and erratic decimal wallet balances.
- **Recommended solution:** Convert `Notification.Data` to `Dictionary<string, string>` (or explicit BSON string/primitive mapping); replace entity binding on `UpdatePreferences` with a `UpdateNotificationPreferencesDto` updating fields via `Builders<T>.Update.Set(...)`; normalize `DifficultyId` / `DifficultyLevel`; persist `Percentage` explicitly (or normalize via value object); store canonical `ExamId`; round/validate coin amounts to `2` decimal places (`MidpointRounding.AwayFromZero`).
- **Files affected:** `Notification.cs`, `NotificationsController.cs`, `NotificationManagementService.cs`, `Question.cs`, `QuestionService.cs`, `Result.cs`, `AttemptManagementService.cs`, `WalletManager.cs`.
- **Risk of modification:** **Medium.** Normalizing `DifficultyId` and `Attempt.ExamId` requires lightweight backward-compatible lookup / data backfill for legacy records.

---

### Finding D-08: Absent MongoDB Replica Set Multi-Document Transactions
- **Existing implementation:** Not a single `IMongoClient.StartSessionAsync()` / `WithTransactionAsync()` exists in the solution. Every multi-step operation (`PurchaseCourse` -> `DebitAsync` + `Enrollment` + `CourseCount`; `CreditReferralBonusPairAsync`; `SubmitExam` -> `Evaluate` + `UpdateAttempt`; `ImportExamQuestions` + `Categories/Subjects/Topics` + `Exam`; `CreateChapter` + `Course.TotalChapters`; `SuspendProctor` + `TerminateAttempt`) performs separate non-transactional writes across 12 separate logical databases.
- **Identified problem:** Even when deployed onto the target **MongoDB Replica Set**, the application cannot utilize ACID multi-document transactions across disparate collections—and importantly, MongoDB Replica Sets require databases/collections to reside on the **same MongoDB cluster/deployment** (which works cleanly across databases on one MongoDB Replica Set, OR simplifies when consolidated into logically prefixed/scoped collections in shared database(s) per cluster).
- **Business impact:** Guaranteed data corruption under partial failure, container restart (`SIGTERM` mid-checkout), or transient network errors during peak load.
- **Recommended solution:** Introduce a reusable `IUnitOfWork` / `MongoTransactionRunner` leveraging `IClientSessionHandle` (`WithTransactionAsync`) on the MongoDB Replica Set for atomic multi-document invariants (especially `Wallet` + `Transactions` + `ReferralRecords`, `Enrollment` + `CourseCount`, and domain entity + `OutboxMessage` commits!). Ensure any `StartTransaction` code pairs with transient retry (`WithTransactionAsync`) and unique constraints.
- **Files affected:** `WalletManager.cs`, `EnrollmentManager.cs`, `AttemptManagementService.cs`, `EvaluationService.cs`, `QuestionService.cs`, `VideoClassesService\Services\CourseManagementService.cs`, plus `BuildingBlocks.Persistence`.
- **Risk of modification:** **Medium–High.** Requires standalone dev environments (like integration tests and Docker Compose) to initialize MongoDB as a single-node Replica Set (`--replSet rs0`), since MongoDB transactions error on non-replica-set standalone nodes.

---

## 3. Recommended Production Index Matrix (Target Additions & Fixes)

| Database | Collection | Index Keys | Options / Notes |
|---|---|---|---|
| `exam_auth_db` | `users` | `{ EmailNormalized: 1 }` | **Unique** (replace `.ToLower()` queries) |
| `exam_auth_db` | `users` | `{ UserNameNormalized: 1 }` | **Unique** |
| `exam_auth_db` | `users` | `{ Phone: 1 }` | **Unique, Sparse** (replace non-unique) |
| `exam_auth_db` | `users` | `{ IsDeleted: 1, Role: 1, IsActive: 1, CreatedAt: -1 }` | Admin listing & role bulk filtering |
| `exam_auth_db` | `user_sessions` *(extracted)* | `{ RefreshTokenHash: 1 }` (Unique), `{ UserId: 1 }`, `{ ExpiresAt: 1 }` (**TTL `0s`**) | Replaces embedded `Sessions[]` COLLSCAN |
| `exam_auth_db` | `audit_logs`, `security_events` | `{ Timestamp: -1 }`, `{ EventLevel: 1, Timestamp: -1 }`, `{ Timestamp: 1 }` (**TTL e.g. 90–180d**) | Bounds storage & speeds global audit views |
| `exam_auth_db` | `roles`, `permissions` | `{ NormalizedName: 1 }` (**Unique**) | Prevents duplicate roles/permissions |
| `exam_exams_db` | `exams` | `{ ExamId: 1 }` (**Unique**), `{ Status: 1, ScheduledStartTime: 1 }`, `{ Status: 1, CreatedAt: -1 }`, `{ ParentExamId: 1, Version: 1 }`, `{ CreatedBy: 1, CreatedAt: -1 }` | Covers active/upcoming & versioning |
| `exam_exams_db` | `exam_series` | `{ SeriesId: 1 }` (**Unique**), `{ IsPublished: 1, CreatedAt: -1 }`, `{ ExamIds: 1 }` | Series lookups & publishing |
| `exam_questions_db` | `questions` | `{ IsActive: 1, IsExamExclusive: 1, Status: 1, CategoryId: 1, SubjectId: 1, TopicId: 1, DifficultyId: 1, CreatedAt: -1 }`, `{ ExclusiveExamId: 1 }`, `{ Status: 1, IsActive: 1, UpdatedAt: -1 }` | Covers bank filter + random selector + review queue |
| `exam_questions_db` | `categories/subjects/topics/difficulties/tags` | `{ NormalizedName: 1 }` / `{ ParentId: 1, NormalizedName: 1 }` (**Unique**) | Stops concurrent CSV duplicate taxonomy inserts |
| `exam_attempts_db` | `exam_attempts` | `{ ExamId: 1, StudentId: 1 }` (**Unique Partial: `Status in [Created, InProgress, Paused, Submitting]`**) | Prevents duplicate active attempts |
| `exam_attempts_db` | `exam_attempts` | `{ Status: 1, ExpiresAt: 1 }`, `{ ExamId: 1, StartedAt: -1 }`, `{ StartedAt: -1 }` | Authoritative server deadline worker & attempt queries |
| `exam_attempts_db` | `attempt_responses` *(new extraction)* | `{ AttemptId: 1, QuestionId: 1 }` (**Unique**), `{ AttemptId: 1, ClientRequestId: 1 }` (**Unique Sparse**) | Revision/CAS answer autosave without rewriting `Answers[]` |
| `exam_results_db` | `results` | `{ AttemptId: 1 }` (**Unique**), `{ StudentId: 1, ExamId: 1 }`, `{ ExamId: 1, Status: 1, TotalScore: -1, CalculatedAt: 1 }`, `{ UserId: 1, CalculatedAt: -1 }`, `{ CalculatedAt: -1 }` | Fast rank/leaderboards without `.ToListAsync()` |
| `exam_results_db` | `certificates` | `{ ResultId: 1 }` (**Unique**), `{ VerificationCode: 1 }` (**Unique**), `{ UserId: 1, IssuedAt: -1 }` | Eliminates duplicate certificate races |
| `exam_proctoring_db` | `proctoring_sessions` | `{ AttemptId: 1 }` (**Unique Partial: `Status == 0`**), `{ ExamId: 1, StartedAt: -1 }`, `{ Status: 1 }` | Prevents hijacked/duplicate proctoring sessions |
| `exam_proctoring_db` | `proctoring_logs` *(extracted)* | `{ AttemptId: 1, Timestamp: -1 }`, `{ SessionId: 1, Timestamp: -1 }` | Durable audit trail separate from session doc |
| `exam_proctoring_db` | `proctoring_snapshots` *(extracted)* | `{ SessionId: 1, CapturedAt: -1 }`, `{ ExpiresAt: 1 }` (**TTL**) | Fixes 16 MB BSON limit breach |
| `exam_notifications_db` | `notifications` | `{ UserId: 1, IsRead: 1, CreatedAt: -1 }`, `{ ExpiresAt: 1 }` (**TTL** for ephemeral alerts only) | Fixes unread filter+sort & cleans temporary alerts |
| `exam_notifications_db` | `preferences` | `{ UserId: 1 }` (**Unique**) | Prevents duplicate preference docs |
| `storage_db` / Shared | `media_assets` *(new)* | `{ BucketKey: 1 }` (**Unique**), `{ OwnerId: 1, CreatedAt: -1 }` | Ownership tracking for uploads & safe deletion |
| Shared / Module | `outbox_messages` *(new)* | `{ Status: 1, NextAttemptAtUtc: 1 }`, `{ ProcessedAtUtc: 1 }` | Transactional Outbox worker & idempotent retries |
| `course_db` | `courses` | `{ CourseId: 1 }` (**Unique**), `{ Status: 1, EnrollmentCount: -1, CreatedAt: -1 }`, `{ InstructorIds: 1 }` | Featured/popular & instructor lookups |
| `enrollment_db` | `enrollments`, `exam_enrollments`, `exam_series_enrollments` | `{ UserId: 1, CourseId/ExamId/SeriesId: 1 }` (**Unique**), `{ UserId: 1, Status: 1, EnrolledAt: -1 }` | Eliminates duplicate purchase/enrollment races |
| `wallet_db` | `wallets` | `{ UserId: 1 }` (**Unique** — CRITICAL!) | Prevents split wallet docs |
| `wallet_db` | `wallet_transactions` | `{ IdempotencyKey: 1 }` (**Unique** — include user/scope in key), `{ UserId: 1, Type: 1, Timestamp: -1 }`, `{ Type: 1, Timestamp: -1 }` | Covers filtered txn queries & revenue reads |
| `exam_videos_db` | `courses`, `student_progress` | `courses: { Status: 1, Category: 1, CreatedAt: -1 }`; `student_progress: { StudentId: 1, CourseId: 1 }` (**Unique**), `{ StudentId: 1, LastAccessedAt: -1 }` | Fixes completely unindexed video courses |
