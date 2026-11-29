# PERFORMANCE_AUDIT.md

**Project:** ExamPlatform / ExamSolution  
**Target Capacity:** **1,000–5,000 Concurrent Examination Students**  
**Scope:** Hot Exam Delivery Path, SignalR Hubs & Frontend Client, Caching, MongoDB Query/Pool Tuning, Bulk Notifications, Proctoring Snapshots, Analytics Scans & Streaming Media  
**Audit Date:** 2026-11-29  

---

## 1. Concurrency Load Model (1,000–5,000 Concurrent Students)

During a typical synchronized online examination (5,000 students starting at `T = 00:00` and submitting around `T = 60:00`):
- **T = 00:00 Exam Start Burst:** ~5,000 login/refresh requests + 5,000 `POST /attempts` + 5,000 `GET /attempts/{id}/questions` + 10,000 SignalR connections (`/hubs/notifications` + `/hubs/proctoring`).
- **Active Session Steady State:** ~5,000 students answering questions (~1–2 answers/sec/20s per user = 250–500 answer saves/sec), timer syncs, tab-switch events, proctoring frame/snapshot uploads, and concurrent video-course streaming.
- **T = 60:00 Submit Burst:** 1,000–5,000 simultaneous `POST /attempts/{id}/submit` triggers grading, attempt updates, notifications, and email delivery.

Under the current codebase, **at least 8 severe bottlenecks** will exhaust connection pools, memory, threads, and NIC bandwidth well before reaching 5,000 concurrent students.

---

## 2. Detailed Performance Findings

### Finding P-01 [CRITICAL]: SignalR Forced LongPolling + Missing Redis Backplane + N×M Proctor Frame Broadcast Storm
- **Existing implementation:**
  1. `ExamSln\src\lib\signalr.ts:9` hardcodes `transport: signalR.HttpTransportType.LongPolling` for ALL SignalR connections (`/hubs/notifications`, `/hubs/proctoring`, `/hubs/liveclass`), disabling WebSockets entirely!
  2. `ExamAttemptPage.tsx:115-118` + `useNotificationHub.ts:12` open **2 concurrent SignalR LongPolling connections per exam-taking student** (up to **10,000 active LongPolling HTTP requests** cycling continuously under 5,000 students!).
  3. `examsolution\Program.cs:199` calls `builder.Services.AddSignalR()` with **no Redis backplane** and default `MaximumReceiveMessageSize = 32 KB`.
  4. `ProctoringHub.SendFrame` (`ProctoringHub.cs:60-73`) receives raw `frameBase64` and executes `await Clients.Group("proctors").SendAsync("LiveFrame", sessionId, frameBase64)` (`L71`) — broadcasting **every student's video frame to every connected proctor globally** regardless of whether that proctor is watching `monitoring_{sessionId}` (`L72`)!
- **Identified problem:** (a) LongPolling turns persistent bidirectional sockets into tens of thousands of re-negotiated HTTP request/response cycles per minute through Nginx/Kestrel; (b) `SendFrame` creates quadratic fan-out (`5,000 students × N proctors`) saturating Kestrel serialization & bandwidth (and breaks silently whenever a JPEG frame exceeds 32 KB!); (c) horizontal scaling behind Nginx fails without Redis backplane.
- **Business impact:** Immediate Nginx worker/file-descriptor exhaustion, dropped proctor alerts/suspensions, browser freezes on proctor dashboards, and inability to scale SignalR horizontally across containers.
- **Recommended solution:** Switch frontend `signalr.ts` to default `HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling` with `skipNegotiation: false` (or `true` when WebSockets-only behind Nginx); add `Microsoft.AspNetCore.SignalR.StackExchangeRedis`; remove the global `Clients.Group("proctors").SendAsync("LiveFrame", ...)` broadcast from `ProctoringHub.SendFrame` so live frames push **strictly** to `monitoring_{sessionId}` on demand (and route periodic AI snapshots via direct Object Storage presigned upload or compressed binary chunks); configure `MaximumReceiveMessageSize` appropriately (~256 KB if frames stay on SignalR, or WebRTC/upload).
- **Files affected:** `ExamSln\src\lib\signalr.ts`, `backend\examsolution\Program.cs`, `backend\examsolution\examsolution.csproj`, `Modules\ProctoringService\Hubs\ProctoringHub.cs`.
- **Risk of modification:** **Low.** Ensure `nginx.conf` sets `proxy_http_version 1.1`, `Upgrade`, and `Connection "upgrade"` for `/hubs/*`.

---

### Finding P-02 [CRITICAL]: Zero Caching Infrastructure & Massive MongoDB Read Amplification at Exam Start
- **Existing implementation:**
  - `Program.cs` registers **zero caching** (`IMemoryCache`, `IDistributedCache`, or Redis).
  - At exam start + question load (`CreateAndValidateAttemptAsync` -> `AttemptExamProviderAdapter` -> `GetAttemptQuestionsAsync`):
    1. `CreateAndValidateAttemptAsync` fetches full `Exam` (`GetExamByIdAsync:147-150`, NO `.Project(...)`, downloading entire `AllowedStudents`, `BlockedStudents`, `InstructionsHtml`, `Sections`).
    2. For paid exams, `EnrollmentManager.CheckExamAccessAsync:295` fetches the exact same full `Exam` doc **a second time in the same request** + executes N+1 `ExamSeries` reads (`CrossModuleAdapters.cs:541-555`).
    3. `GetAttemptQuestionsAsync:245-250` fetches full `Exam` **again**, then calls `QuestionService.GetQuestionsByIdsAsync:511-516` (`Find(In(Id, ids)).ToListAsync()` with **no `.Project(...)`**) — fetching `CorrectAnswer`, `CorrectOptions`, `Explanation`, `ReviewHistory` across 500,000 question reads (for 5,000 students × 100 questions) just to discard them in C#!
    4. Every `GetAttemptQuestionAsync` (`AttemptManagementService.cs:256-262`) reloads **the full `Exam` + ALL 100 `Question` docs** just to return 1 question! `GetNavigationStateAsync` (`L416,419`) fetches full `Exam` **twice** in one request; `/timer`, `/timer/sync`, `RecoverAttempt`, and `ResumeSession` all reload full `Exam` docs solely for `DurationMinutes` (while `/timer/sync` also writes unguarded `LastSyncedAt` + `$addToSet` `VisitedQuestions` on every poll!).
    5. Auth hot paths (`AuthenticationService.cs:244,414`) run unindexed `u.Email.ToLower()` and `u.Sessions.Any(...)` full collection scans on every login and 2-hour token refresh.
- **Identified problem:** All 5,000 students repeatedly hammer MongoDB for identical, static exam definitions, sections, and sanitized question payloads on every start, question change, and timer sync — amplifying 1 logical operation into 5–15 heavy unprojected MongoDB queries!
- **Business impact:** At 5,000 concurrent students, MongoDB Primary CPU, wire serialization bandwidth (~2 GB+ just for exam metadata + ~500K full question objects), and driver wait-queue saturate, causing 503/timeout failures right when exams start.
- **Recommended solution:** Add **Redis (`StackExchange.Redis` / `IDistributedCache` + local L1 `IMemoryCache` with short TTL/pub-sub invalidation)** to cache immutable/active exam metadata (`exam:meta:{examId}`) and sanitized question sets (`exam:questions:sanitized:{examId}`); invalidate cache keys on exam/question publish/update; remove `GetAttemptQuestionsAsync` full reload in `GetAttemptQuestionAsync`; batch `GetSeriesExamIdsAsync` via single `$in` query; add `.Project(...)` on every MongoDB query; store `DeadlineAt` directly on `ExamAttempt` so timer checks require **zero** cross-module `Exam` queries!
- **Files affected:** `examsolution\Program.cs`, `examsolution\Services\CrossModuleAdapters.cs`, `Modules\ExamService\Services\ExamManagementService.cs`, `Modules\QuestionBankService\Services\QuestionService.cs`, `Modules\ExamAttemptService\Services\AttemptManagementService.cs`, `Modules\AuthService\Services\AuthenticationService.cs`.
- **Risk of modification:** **Low–Medium.** Cache invalidation hooks on `UpdateExam`, `PublishExam`, `UpdateQuestion`, `UpdateSeries` must reliably evict cached keys.

---

### Finding P-03 [CRITICAL]: Synchronous Blocking Exam Submission Pipeline & Inline SMTP Email
- **Existing implementation:** `AttemptsController.SubmitExam` (`AttemptsController.cs:111-126`) -> `AttemptManagementService.SubmitExamAsync` -> `AttemptSubmittedHandlerAdapter` -> `EvaluationService.EvaluateAttemptAsync` runs a **long synchronous chain inline on the HTTP request thread**:
  - ~10+ sequential MongoDB round-trips across **5 databases**: reads/updates `ExamAttempt` (`L183,L192,L208`), checks existing `ExamResult`, loads `ExamAttempt` again (`CrossModuleAdapters.cs:128`), loads full `Exam` (`L131`), loads full `Questions` (`L140`), inserts `ExamResult` (`EvaluationService.cs:121`), re-reads `ExamAttempt` again (`CrossModuleAdapters.cs:186`) and overwrites full `Answers[]` (`L200`), re-reads `Exam` (`L212`), queries `exam_auth_db.users` (`NotificationManagementService.cs:100`), inserts `Notification` (`L70`), pushes SignalR, and **synchronously opens a fresh `System.Net.Mail.SmtpClient` TCP+TLS+AUTH connection to Gmail (`NotificationService\Services\EmailService.cs:46-63`) to send an email before HTTP 200 returns to the student!**
- **Identified problem:** Slow external Gmail SMTP latency (300–2,000+ ms per connection + Gmail concurrent-connection throttling/bans) plus 10+ cross-DB Mongo round-trips run inside the synchronous `POST /submit` critical path. And `BulkPublishAsync` (`EvaluationService.cs:252-260`) skips notifications while single `EvaluateAttemptAsync` blocks on them.
- **Business impact:** When 1,000–5,000 students hit auto-submit simultaneously at exam end, Kestrel threads block waiting on SMTP and MongoDB locks, exhausting the thread pool and failing `/submit` with HTTP 500/504 timeouts (even though grading already committed!).
- **Recommended solution:** Decouple post-submission work via Transactional Outbox / Background Queue:
  1. `SubmitAttemptCommand` marks `Attempt` as `Submitted` atomically (and optionally performs fast cached objective grading in <20 ms or dispatches `AttemptSubmittedEvent` immediately returning `202 Accepted` / `Submitted`).
  2. Offload ALL email sending (`SmtpClient` replaced by pooled/batched `MailKit` worker) and notification persistence strictly onto an async `BackgroundService` / queue consuming Outbox messages.
  3. Eliminate duplicate `Exam` / `ExamAttempt` re-reads across `EvaluateAttemptAsync` and `UpdateEvaluatedAttemptAsync`.
- **Files affected:** `Modules\ExamAttemptService\Services\AttemptManagementService.cs`, `Modules\ResultService\Services\EvaluationService.cs`, `Modules\NotificationService\Services\NotificationManagementService.cs`, `Modules\NotificationService\Services\EmailService.cs`, `examsolution\Services\CrossModuleAdapters.cs`.
- **Risk of modification:** **Medium–High.** If frontend navigates immediately to `/results` after `/submit` expecting synchronous instant score (`ShowResultsImmediately`), keep fast in-memory objective grading synchronous (single DB write + Outbox) while offloading Notification/Email/Analytics strictly asynchronously!

---

### Finding P-04 [CRITICAL]: Proctoring Snapshot Bloat, 100ms Fake AI Delay, & Bulk Notification Serial Storm
- **Existing implementation:**
  1. **Proctoring (`ProctoringManagementService.cs:130-158`, `AIAnalysisService.cs:35`):** Every `POST /api/v1/proctoring/snapshot` reads the full `ProctoringSession` (carrying up to 50 × 5 MB = 250 MB inline Base64 `Snapshots`), stalls synchronously for `await Task.Delay(100)` (`AIAnalysisService.cs:35`) returning `new Random(...)` fake alerts, pushes the snapshot into the 16 MB-capped session BSON doc, and then executes up to **5 sequential `ReportViolationAsync` calls**, each re-reading and overwriting the giant `ProctoringSession` document! Meanwhile `ProctoringController.GetExamSessions` (`L59-67`) returns ALL sessions with ALL inline Base64 snapshots in one unbounded JSON payload.
  2. **Bulk Notifications (`NotificationManagementService.cs:111-169`):** Fetches all full `BsonDocument` users (`PasswordHash`, `Sessions`) without projection, then loops sequentially per user (`foreach userId in userIds`): 1 preference read/upsert + 1 cross-DB user email lookup + 1 fresh `SmtpClient` TCP/TLS send + 1 `InsertOneAsync` + 1 SignalR send.
- **Identified problem:** Storing multi-MB binary JPEGs inside MongoDB arrays destroys working-set RAM and hits BSON's 16 MB hard ceiling; serial `foreach` bulk notifications for 5,000 students run 20,000+ sequential DB/SMTP I/O calls on one HTTP thread.
- **Business impact:** `ProctoringController.GetExamSessions` crashes OOM / times out exporting gigabytes of Base64 when a proctor opens `/proctoring`; bulk notifications hang until reverse proxy kills the request at 60s.
- **Recommended solution:** Store snapshot images in Object Storage (or temp/CDN bucket) keeping only tiny metadata refs in a separate `proctoring_snapshots` collection with TTL; drop fake `Task.Delay(100)` and run real/lightweight async ML analysis in a background worker consuming snapshots; return paginated lightweight summaries on `GetExamSessions` without Base64 payloads; batch bulk notifications using `InsertManyAsync`, group-level SignalR pushes (`role_Student`), and background queued email delivery.
- **Files affected:** `Modules\ProctoringService\{Controllers\ProctoringController.cs, Models\ProctoringSession.cs, Services\ProctoringManagementService.cs, Services\AIAnalysisService.cs}`, `Modules\NotificationService\{Services\NotificationManagementService.cs, Services\EmailService.cs}`.
- **Risk of modification:** **Medium.** Paginated summary DTOs on `GetExamSessions` must match fields used by `ExamSln\src\pages\proctoring\ProctoringPage.tsx`.

---

### Finding P-05 [CRITICAL]: Unbounded Full-Collection Scans & Multi-Request Chatty Burst in `AnalyticsService` & `ResultService`
- **Existing implementation:**
  1. **`AnalyticsManagementService.GetStudentAnalyticsAsync:380`:** `_mongoDb.Results.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync()` loads **EVERY `ExamResult` document in the entire database across all users and exams** into RAM on every request!
  2. **8-Request & 5-Request Frontend Fan-Out (`ExamSln\src\api\analytics.api.ts:166-205`):** Loading user analytics fires **8 concurrent HTTP calls** (each calling the identical `GetStudentAnalyticsAsync` full-DB scan **8× simultaneously**!); loading exam analytics fires **5 concurrent calls** (`QuestionAnalyticsController` likewise runs `GetQuestionAnalyticsAsync` identically across 5 routes).
  3. **In-Memory Aggregations Everywhere:** `AnalyticsManagementService.cs` (`L44,61-62,103-104,119,132,149,166-181,216,226,295-305,325-346,485-486,527`) and `ExamAnalyticsProviderAdapter` (`CrossModuleAdapters.cs:259-350`) download full unprojected `ExamAttempt` and `ExamResult` collections (including `Answers[]`, `ActivityLog[]`, `Breakdown[]`) into .NET RAM to compute averages/counts/percentiles!
  4. **`EvaluationService.GetStudentRankAsync:314-327`:** Downloads all N full `ExamResult` docs (up to 5,000 × nested `Breakdown[]`) for an exam solely to count `higherCount` and `belowOrEqual`! `QueryFilteredResultsAsync`, `ExportResultsCsvAsync`, and `ExportResultsPdfAsync` (`L353-408`) have zero limits/projections.
  5. **Unbounded Catalog Queries:** `QuestionService.GetAllQuestionsAsync:99` (when unpaginated), `SelectRandomBankQuestionsAsync:946` (loads 100% of matching candidate questions + all categories/subjects/topics to pick `Count` randomly), `ExamManagementService.GetAllExamsAsync` / `GetActiveExamsAsync` / `GetUpcomingExamsAsync`, `CourseManagementService.GetAllCoursesAsync`, `EnrollmentManager.GetMyCourses/Exams/Series`, `WalletManager.GetReferralDataAsync`.
- **Identified problem:** Classic N+1/full-scan/no-aggregation anti-patterns force MongoDB to stream entire databases over the network into Kestrel GC LOH/Gen2 heaps on simple dashboard/rank views.
- **Business impact:** When 1,000+ students check dashboards, ranks, or results after an exam finishes, multiple `Results.Find(Empty)` scans + 8× bursts instantly trigger Gen2 GC pauses and Out-Of-Memory (OOM) container kills.
- **Recommended solution:**
  - Replace `.ToListAsync()` statistics with **MongoDB Aggregation Pipelines** (`$match`, `$group`, `$avg`, `$min`, `$max`, `$unwind`), `CountDocumentsAsync` (for rank queries!), and `$sample` / ID-only projections (for random question selection).
  - Pre-compute analytics read-models in `analytics_db` via Domain Events (`ResultEvaluated`, `AttemptSubmitted`, `EnrollmentActivated`).
  - Consolidate `/analytics/users/{id}/overview` and `/analytics/exams/{id}/summary` single-call endpoints and add Redis short-TTL caching (30–60s) on dashboards, rankings, and leaderboards.
  - Enforce mandatory server-side pagination caps (`maxPageSize = 100`) on all list endpoints.
- **Files affected:** `AnalyticsManagementService.cs`, `AnalyticsService\Controllers\*`, `EvaluationService.cs`, `CrossModuleAdapters.cs`, `QuestionService.cs`, `ExamManagementService.cs`, `CourseManagementService.cs`, `EnrollmentManager.cs`, `WalletManager.cs`, `ExamSln\src\api\analytics.api.ts`.
- **Risk of modification:** **Medium.** Keep legacy sub-endpoints cached or backed by the same summary query during frontend transition.

---

### Finding P-06 [HIGH]: Answer Auto-Save Write Amplification, Double Reads & Client Clock Desync
- **Existing implementation:**
  1. `ExamAttemptPage.tsx:430-436,467-471`: Fires an immediate HTTP `POST /answer` on every single MCQ radio click (no debounce/batch queue) and fires **3 simultaneous requests** (`proctoring/violation`, `attempts/log`, SignalR `ReportViolation`) on every single tab switch (`L173-184`).
  2. `AttemptsController` (`SaveAnswer:180`, `ClearAnswer:211`, `MarkForReview:253`, `UnmarkForReview:266`, `SyncAttempt:413`, etc.) reads `GetAttemptByIdAsync` in the controller, and then `AttemptManagementService` immediately calls `GetAttemptByIdAsync` **a second time** (`L286,310,346,366,412`), mutates the entire `Answers` list in memory, **overwrites the entire `Answers[]` and `VisitedQuestions[]` arrays** (`L298,337`), and then fires a **second DB write** `LogActivityEventAsync` pushing to an **unbounded `ActivityLog[]` array** (`L509-522`).
- **Identified problem:** Every single click during an exam performs 2 full-doc reads + 2 full/growing-doc writes (`Answers[]` rewrite + `ActivityLog[]` growth), creating severe MongoDB WiredTiger document churn and lock contention per attempt at 500 saves/sec, plus lost-update races when bulk sync overlaps save!
- **Business impact:** High p99 save latency, lost student answers under rapid clicking or reconnect syncs, and growing `ExamAttempt` documents slowing every read.
- **Recommended solution:** Eliminate duplicate controller/service `GetAttemptByIdAsync` reads (pass ownership/attempt via MediatR handler once); update single answers atomically via `$set` on a `Dictionary`/keyed map or positional `$[elem]` `arrayFilters` (or upsert in a dedicated `attempt_answers` collection); extract `ActivityLog` to an append-only capped/separate log collection (sampled/async); coalesce tab-switch logging (`ReportViolation` already knows `attemptId`) to 1 request; debounce frontend saves (~300–500 ms) with an offline retry queue (`SyncAnswersBulk`) and authoritative server-clock offset (`serverUtcNow`).
- **Files affected:** `AttemptsController.cs`, `AttemptManagementService.cs`, `ExamAttempt.cs`, `ExamSln\src\pages\exams\ExamAttemptPage.tsx`.
- **Risk of modification:** **Medium.** Verify backward compatibility with existing answer format when evaluating in `EvaluationService` and restoring state on page refresh.

---

### Finding P-07 [HIGH]: MongoDB Connection Pool Saturation & Blocking Sync I/O on Hot Paths
- **Existing implementation:**
  - `Program.cs:122`: `new MongoClient(...)` leaves `MaxConnectionPoolSize = 100` across all 12 logical DBs.
  - `Program.cs:296-301`: `app.Use(async (context, next) => { Console.WriteLine($"[API HIT]..."); await next(); Console.WriteLine($"[API DONE]..."); });` executes **two synchronous blocking `Console.WriteLine` calls per HTTP request** (`stdout` holds an internal process-wide lock in .NET).
  - `GoogleDriveStorageService` (`Program.cs:287`, `AddScoped`): constructor synchronously opens disk credential files (`File.Exists` + `FileStream`) and instantiates `new DriveService(...)` on every HTTP request in that scope; `SmartStorageService:37` runs sync `File.Exists` on every call; `LocalStorageService` calls sync `File.Exists`/`File.Delete`/`Directory.CreateDirectory` on streaming/delete requests; all 12 `MongoDbService` singletons run `.GetAwaiter().GetResult()`.
- **Identified problem:** Global `stdout` locks serialize Kestrel response logging at 5,000 RPS; 100 MongoDB connections exhaust fast under uncached queries; sync disk I/O blocks ThreadPool workers.
- **Business impact:** ThreadPool starvation, cascading queue delays (`503`/`504`), and degraded throughput per CPU core in Docker containers.
- **Recommended solution:** Remove the custom `Console.WriteLine` middleware and replace with buffered asynchronous structured logging (`Serilog` Async sink / `ILogger`); tune `MongoClientSettings` (`MaxConnectionPoolSize = 400–600`, `MinConnectionPoolSize = 50`, `WaitQueueTimeout = 10s`); make `GoogleDriveStorageService` lazy/Singleton; eliminate sync disk calls on hot paths (keep path validation regex/metadata in Redis/MongoDB); run `EnsureIndexesAsync` via async `IHostedService`.
- **Files affected:** `examsolution\Program.cs`, all 12 `MongoDbService.cs`, `GoogleDriveStorageService.cs`, `SmartStorageService.cs`, `LocalStorageService.cs`.
- **Risk of modification:** **Low.** Pure infrastructure and configuration tuning with zero breaking API changes.

---

### Finding P-08 [HIGH]: Origin Bandwidth Saturation on Video/PDF Streaming, Upload RAM Spikes & Sync PDF Generation
- **Existing implementation:**
  1. **Origin Streaming & Cache Suppression (`FilesController.DownloadLocalFile:126-132`):** Serves up to 200 MB course videos & PDFs through Kestrel (`PhysicalFile(..., enableRangeProcessing: true)`) with `Cache-Control: private, no-store, no-cache, must-revalidate, max-age=0` (`L127`) + synchronous `File.Exists` per byte-range request (`LocalStorageService.cs:103`). Also `ExamSln\src\components\media\ProtectedMediaViewer.tsx:124` downloads the entire PDF via `apiClient.get(streamUrl, { responseType: 'arraybuffer' })` into browser memory before rendering.
  2. **200 MB Upload Buffering (`FilesController.UploadCourseVideo:76`, `GcsStorageService.cs:28-30`, `GoogleDriveStorageService.cs:76-80`):** Cloud adapters allocate a full `new MemoryStream()` in .NET RAM for 200 MB videos; `ParseCsvRecords` buffers 10 MB CSV files into two LOH `string`s (~40 MB RAM) *before* checking the 2,000-row cap (`QuestionService.cs:1051-1081`).
  3. **Synchronous Single-Page PDF Generation (`ResultService\PdfDocumentHelper.cs`, `AnalyticsService\AnalyticsPdfHelper.cs`, `AnalyticsController.DownloadReport:47-56`):** Blocking MongoDB queries + CPU string formatting run on HTTP request threads, capped silently at 42 ASCII lines.
- **Identified problem:** Streaming even 1,000 concurrent HD videos through Kestrel saturates ~1.5–5 Gbps on the API container NIC and disk IOPS; concurrent 200 MB uploads or large CSVs spike GC/OOM; single-host local disk breaks multi-replica containers.
- **Business impact:** Video buffering freezes during peak study/live periods, origin API becomes unresponsive for exam takers sharing the same host/container, and OOM restarts under concurrent teacher media/CSV uploads.
- **Recommended solution:** Offload static protected video/PDF delivery away from Kestrel — use **Nginx `X-Accel-Redirect` (internal protected location with zero-copy `sendfile`/`aio` and encrypted disk volume)** for VPS single-volume setups, or **Private S3 / Cloudflare R2 / GCS with short-lived Signed URLs / Signed Cookies + CDN** for horizontally scaled cloud deployments; stream uploads directly (`Stream` passthrough without `MemoryStream` copy, using `MultipartReader` for large files); parse CSV via `StreamReader.ReadLineAsync` with early row-limit abort; run heavy PDF report exports in a background job cached in object storage.
- **Files affected:** `FilesController.cs`, `LocalStorageService.cs`, `GcsStorageService.cs`, `GoogleDriveStorageService.cs`, `QuestionService.cs`, `ReportsController.cs`, `AnalyticsManagementService.cs`, `EvaluationService.cs`.
- **Risk of modification:** **Medium.** Switching to `X-Accel-Redirect` or CDN signed URLs must preserve platform-only `ValidateTicket` / `Sec-Fetch` / authorization guarantees enforced before serving bytes.
