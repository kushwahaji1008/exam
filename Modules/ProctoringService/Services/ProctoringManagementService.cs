using System.Security.Cryptography;
using System.Text.Json;
using ExamPlatform.BuildingBlocks.Abstractions;
using MongoDB.Driver;
using ProctoringService.Domain;
using ProctoringService.Models;

namespace ProctoringService.Services
{
    public class ProctoringManagementService
    {
        private const int MaxSnapshotHistory = 20;
        private const int MaxViolationHistory = 50;
        private readonly MongoDbService _mongoDb;
        private readonly AIAnalysisService _aiAnalysis;
        private readonly ILogger<ProctoringManagementService> _logger;
        private readonly IProctoringAttemptSuspender? _attemptSuspender;
        private readonly IProctoringAttemptVerifier? _attemptVerifier;
        private readonly IProctoringSnapshotStorage? _snapshotStorage;
        private readonly IPlatformCache? _cache;
        private readonly IBackgroundJobQueue? _backgroundJobQueue;

        public ProctoringManagementService(
            MongoDbService mongoDb,
            AIAnalysisService aiAnalysis,
            ILogger<ProctoringManagementService> logger,
            IProctoringAttemptSuspender? attemptSuspender = null,
            IProctoringAttemptVerifier? attemptVerifier = null,
            IProctoringSnapshotStorage? snapshotStorage = null,
            IPlatformCache? cache = null,
            IBackgroundJobQueue? backgroundJobQueue = null)
        {
            _mongoDb = mongoDb;
            _aiAnalysis = aiAnalysis;
            _logger = logger;
            _attemptSuspender = attemptSuspender;
            _attemptVerifier = attemptVerifier;
            _snapshotStorage = snapshotStorage;
            _cache = cache;
            _backgroundJobQueue = backgroundJobQueue;
        }

        public async Task<(bool Success, int StatusCode, string Message, ProctoringSession? Session)> TryStartSessionAsync(
            string attemptId,
            string examId,
            string studentId,
            bool skipOwnershipCheck = false)
        {
            if (string.IsNullOrWhiteSpace(attemptId) || string.IsNullOrWhiteSpace(examId) || string.IsNullOrWhiteSpace(studentId))
            {
                return (false, 400, "AttemptId, ExamId, and authenticated StudentId are required.", null);
            }

            if (!skipOwnershipCheck && _attemptVerifier != null)
            {
                var verification = await _attemptVerifier.VerifyAttemptOwnershipAsync(attemptId, studentId);
                if (!verification.Found)
                    return (false, 404, "Exam attempt not found.", null);
                if (!verification.IsOwner)
                    return (false, 403, "You are not authorized to start proctoring for this attempt.", null);
                if (!string.IsNullOrWhiteSpace(verification.ExamId) &&
                    !string.Equals(verification.ExamId, examId, StringComparison.Ordinal))
                {
                    return (false, 400, "Attempt does not belong to the specified exam.", null);
                }
                if (!verification.IsActive)
                    return (false, 400, "Cannot start proctoring for an inactive or already finished attempt.", null);
            }

            var existingSession = await GetActiveSessionByAttemptAsync(attemptId);
            if (existingSession != null)
            {
                return (true, 200, "Existing active proctoring session resumed.", existingSession);
            }

            var session = new ProctoringSession
            {
                AttemptId = attemptId,
                ExamId = examId,
                StudentId = studentId,
                StartedAt = DateTime.UtcNow,
                Status = SessionStatus.Active
            };

            try
            {
                await _mongoDb.ProctoringSessions.InsertOneAsync(session);
                return (true, 200, "Proctoring session started.", session);
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                var winner = await GetActiveSessionByAttemptAsync(attemptId);
                if (winner != null)
                    return (true, 200, "Existing active proctoring session resumed.", winner);
                throw;
            }
        }

        public async Task<ProctoringSession> StartSessionAsync(string attemptId, string examId, string studentId)
        {
            var outcome = await TryStartSessionAsync(attemptId, examId, studentId, skipOwnershipCheck: true);
            return outcome.Session ?? throw new InvalidOperationException(outcome.Message);
        }

        public async Task<ProctoringSession?> GetSessionAsync(string sessionId, string? signForUserId = null)
        {
            var session = await _mongoDb.ProctoringSessions.Find(s => s.Id == sessionId).FirstOrDefaultAsync();
            if (session != null && !string.IsNullOrWhiteSpace(signForUserId))
                SignSnapshotUrls(session, signForUserId);
            return session;
        }

        public async Task<ProctoringSession?> GetActiveSessionByAttemptAsync(string attemptId, string? signForUserId = null)
        {
            var session = await _mongoDb.ProctoringSessions
                .Find(s => s.AttemptId == attemptId && (s.Status == SessionStatus.Active || s.Status == SessionStatus.Flagged))
                .FirstOrDefaultAsync();
            if (session != null && !string.IsNullOrWhiteSpace(signForUserId))
                SignSnapshotUrls(session, signForUserId);
            return session;
        }

        public async Task<List<ProctoringSession>> GetSessionsByExamAsync(string examId, int page = 1, int pageSize = 100, string? signForUserId = null)
        {
            int safePage = Math.Max(1, page);
            int safeSize = Math.Clamp(pageSize, 1, 200);
            var sessions = await _mongoDb.ProctoringSessions
                .Find(s => s.ExamId == examId)
                .SortByDescending(s => s.StartedAt)
                .Skip((safePage - 1) * safeSize)
                .Limit(safeSize)
                .ToListAsync();

            if (!string.IsNullOrWhiteSpace(signForUserId))
            {
                foreach (var session in sessions)
                    SignSnapshotUrls(session, signForUserId);
            }

            return sessions;
        }

        public async Task<(List<ProctoringViolationLog> Items, long TotalCount)> GetSessionViolationsAsync(
            string sessionId,
            int page = 1,
            int pageSize = 50)
        {
            int safePage = Math.Max(1, page);
            int safeSize = Math.Clamp(pageSize, 1, 200);
            var filter = Builders<ProctoringViolationLog>.Filter.Eq(v => v.SessionId, sessionId);
            var total = await _mongoDb.ViolationLogs.CountDocumentsAsync(filter);
            var items = await _mongoDb.ViolationLogs
                .Find(filter)
                .SortByDescending(v => v.Timestamp)
                .Skip((safePage - 1) * safeSize)
                .Limit(safeSize)
                .ToListAsync();
            return (items, total);
        }

        public async Task<(List<ProctoringSnapshotRecord> Items, long TotalCount)> GetSessionSnapshotsAsync(
            string sessionId,
            int page = 1,
            int pageSize = 20,
            string? signForUserId = null)
        {
            int safePage = Math.Max(1, page);
            int safeSize = Math.Clamp(pageSize, 1, 100);
            var filter = Builders<ProctoringSnapshotRecord>.Filter.Eq(s => s.SessionId, sessionId);
            var total = await _mongoDb.SnapshotRecords.CountDocumentsAsync(filter);
            var items = await _mongoDb.SnapshotRecords
                .Find(filter)
                .SortByDescending(s => s.Timestamp)
                .Skip((safePage - 1) * safeSize)
                .Limit(safeSize)
                .ToListAsync();

            if (_snapshotStorage != null && !string.IsNullOrWhiteSpace(signForUserId))
            {
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.StorageUrl))
                        item.StorageUrl = _snapshotStorage.SignSnapshotUrl(item.StorageUrl, signForUserId);
                }
            }

            return (items, total);
        }

        private void SignSnapshotUrls(ProctoringSession session, string viewerUserId)
        {
            if (_snapshotStorage == null || string.IsNullOrWhiteSpace(viewerUserId))
                return;

            foreach (var snap in session.Snapshots)
            {
                if (!string.IsNullOrWhiteSpace(snap.StorageUrl))
                    snap.StorageUrl = _snapshotStorage.SignSnapshotUrl(snap.StorageUrl, viewerUserId);
            }

            foreach (var viol in session.Violations)
            {
                if (!string.IsNullOrWhiteSpace(viol.SnapshotUrl) && viol.SnapshotUrl.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                    viol.SnapshotUrl = _snapshotStorage.SignSnapshotUrl(viol.SnapshotUrl, viewerUserId);
            }
        }

        public async Task<bool> ReportViolationAsync(string sessionId, Violation violation, string? snapshotBase64 = null)
        {
            var session = await GetSessionAsync(sessionId);
            if (session == null || session.Status is SessionStatus.Suspended or SessionStatus.Completed)
                return false;

            if (!string.IsNullOrWhiteSpace(snapshotBase64) &&
                ProctoringDomainRules.TryDecodeImageBase64(snapshotBase64, out var imgBytes, out var contentType, out _))
            {
                var evidenceSnapshotId = Guid.NewGuid().ToString();
                var stored = await PersistOffloadedSnapshotAsync(
                    session,
                    evidenceSnapshotId,
                    imgBytes,
                    contentType,
                    SnapshotType.ViolationTriggered,
                    analysis: null);
                violation.SnapshotUrl = stored.StorageUrl;
            }

            var logEntry = new ProctoringViolationLog
            {
                Id = violation.Id,
                SessionId = session.Id,
                AttemptId = session.AttemptId,
                ExamId = session.ExamId,
                StudentId = session.StudentId,
                Timestamp = violation.Timestamp,
                Type = violation.Type,
                Description = violation.Description,
                Severity = violation.Severity,
                SnapshotUrl = violation.SnapshotUrl,
                Metadata = violation.Metadata ?? new Dictionary<string, object>()
            };

            await _mongoDb.ViolationLogs.InsertOneAsync(logEntry);

            var loggedViolations = await _mongoDb.ViolationLogs
                .Find(v => v.SessionId == sessionId)
                .SortByDescending(v => v.Timestamp)
                .Limit(1000)
                .Project(v => new Violation
                {
                    Id = v.Id,
                    Type = v.Type,
                    Severity = v.Severity,
                    Timestamp = v.Timestamp
                })
                .ToListAsync();

            var riskScore = ProctoringDomainRules.CalculateRiskScore(loggedViolations);
            var riskLevel = ProctoringDomainRules.GetRiskLevel(riskScore);

            var update = Builders<ProctoringSession>.Update
                .PushEach(s => s.Violations, new[] { violation }, slice: -MaxViolationHistory)
                .Inc(s => s.TotalViolations, 1)
                .Set(s => s.RiskScore, riskScore)
                .Set(s => s.RiskLevel, riskLevel);

            switch (violation.Type)
            {
                case ViolationType.TabSwitch:
                case ViolationType.WindowSwitch:
                    update = update.Inc(s => s.TabSwitchCount, 1);
                    break;
                case ViolationType.MultipleFaces:
                    update = update.Inc(s => s.MultipleFacesDetected, 1);
                    break;
                case ViolationType.NoFaceDetected:
                    update = update.Inc(s => s.NoFaceDetectedCount, 1);
                    break;
                case ViolationType.SuspiciousMovement:
                case ViolationType.LookingAway:
                    update = update.Inc(s => s.SuspiciousMovementCount, 1);
                    break;
                case ViolationType.AudioAnomaly:
                    update = update.Inc(s => s.AudioAnomaliesCount, 1);
                    break;
                case ViolationType.NetworkDisconnect:
                    update = update.Inc(s => s.NetworkDisconnectCount, 1);
                    break;
            }

            if (riskLevel == RiskLevel.Critical &&
                violation.Type != ViolationType.NetworkDisconnect &&
                session.Status == SessionStatus.Active)
            {
                update = update.Set(s => s.Status, SessionStatus.Flagged);
            }

            var result = await _mongoDb.ProctoringSessions.UpdateOneAsync(s => s.Id == sessionId, update);
            return result.MatchedCount > 0;
        }

        public async Task<bool> SubmitSnapshotAsync(string sessionId, Snapshot snapshot)
        {
            var session = await GetSessionAsync(sessionId);
            if (session == null || session.Status is SessionStatus.Suspended or SessionStatus.Completed)
                return false;

            if (!ProctoringDomainRules.TryDecodeImageBase64(snapshot.ImageBase64, out var imgBytes, out var contentType, out _))
                return false;

            snapshot.Analysis = await _aiAnalysis.AnalyzeImageAsync(snapshot.ImageBase64);
            var stored = await PersistOffloadedSnapshotAsync(
                session,
                snapshot.Id,
                imgBytes,
                contentType,
                snapshot.Type,
                snapshot.Analysis);

            snapshot.StorageUrl = stored.StorageUrl;
            snapshot.ContentType = contentType;
            snapshot.ByteLength = imgBytes.LongLength;
            snapshot.ImageBase64 = string.Empty; // Offloaded; never store raw image binaries in MongoDB

            var pushUpdate = Builders<ProctoringSession>.Update
                .PushEach(s => s.Snapshots, new[] { snapshot }, slice: -MaxSnapshotHistory)
                .Inc(s => s.SnapshotCount, 1);
            var pushResult = await _mongoDb.ProctoringSessions.UpdateOneAsync(s => s.Id == sessionId, pushUpdate);

            if (snapshot.Analysis != null)
            {
                if (snapshot.Analysis.MultipleFaces)
                    await ReportViolationAsync(sessionId, new Violation { Type = ViolationType.MultipleFaces, Description = "Multiple faces detected in frame", Severity = ViolationSeverity.High, SnapshotUrl = stored.StorageUrl });
                if (snapshot.Analysis.LookingAway)
                    await ReportViolationAsync(sessionId, new Violation { Type = ViolationType.LookingAway, Description = "Student looking away from screen", Severity = ViolationSeverity.Low, SnapshotUrl = stored.StorageUrl });
                if (snapshot.Analysis.PhoneDetected)
                    await ReportViolationAsync(sessionId, new Violation { Type = ViolationType.PhoneDetected, Description = "Mobile phone detected", Severity = ViolationSeverity.Critical, SnapshotUrl = stored.StorageUrl });
                if (snapshot.Analysis.BookDetected)
                    await ReportViolationAsync(sessionId, new Violation { Type = ViolationType.BookDetected, Description = "Books or notes detected", Severity = ViolationSeverity.High, SnapshotUrl = stored.StorageUrl });
            }

            return pushResult.MatchedCount > 0;
        }

        private async Task<ProctoringSnapshotRecord> PersistOffloadedSnapshotAsync(
            ProctoringSession session,
            string snapshotId,
            byte[] imageBytes,
            string contentType,
            SnapshotType type,
            AIAnalysis? analysis)
        {
            string sha256 = Convert.ToHexString(SHA256.HashData(imageBytes));
            string storageUrl = string.Empty;
            string? storageKey = null;

            if (_snapshotStorage != null)
            {
                try
                {
                    (storageUrl, storageKey) = await _snapshotStorage.SaveSnapshotAsync(
                        session.Id,
                        snapshotId,
                        imageBytes,
                        contentType);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Snapshot storage upload failed for session {SessionId}; retaining hash metadata only.", session.Id);
                }
            }

            var record = new ProctoringSnapshotRecord
            {
                Id = snapshotId,
                SessionId = session.Id,
                AttemptId = session.AttemptId,
                ExamId = session.ExamId,
                StudentId = session.StudentId,
                Timestamp = DateTime.UtcNow,
                Type = type,
                StorageUrl = storageUrl,
                StorageKey = storageKey,
                ContentType = contentType,
                ByteLength = imageBytes.LongLength,
                Sha256 = sha256,
                Analysis = analysis
            };

            await _mongoDb.SnapshotRecords.InsertOneAsync(record);
            return record;
        }

        public async Task<bool> SetMonitoringStateAsync(string sessionId, bool isLiveMonitored, string? proctorId)
        {
            var update = Builders<ProctoringSession>.Update
                .Set(s => s.IsLiveMonitored, isLiveMonitored)
                .Set(s => s.MonitoredBy, isLiveMonitored ? proctorId : null);
            var result = await _mongoDb.ProctoringSessions.UpdateOneAsync(s => s.Id == sessionId, update);
            return result.MatchedCount > 0;
        }

        public async Task<bool> SuspendSessionAsync(string sessionId, string reason)
        {
            var session = await GetSessionAsync(sessionId);
            if (session == null) return false;

            var suspensionViolation = new Violation
            {
                Type = ViolationType.SuspiciousMovement,
                Severity = ViolationSeverity.Critical,
                Description = $"Session suspended by proctor: {reason}"
            };

            await _mongoDb.ViolationLogs.InsertOneAsync(new ProctoringViolationLog
            {
                Id = suspensionViolation.Id,
                SessionId = session.Id,
                AttemptId = session.AttemptId,
                ExamId = session.ExamId,
                StudentId = session.StudentId,
                Timestamp = suspensionViolation.Timestamp,
                Type = suspensionViolation.Type,
                Severity = suspensionViolation.Severity,
                Description = suspensionViolation.Description
            });

            var update = Builders<ProctoringSession>.Update
                .Set(s => s.Status, SessionStatus.Suspended)
                .Set(s => s.EndedAt, DateTime.UtcNow)
                .Inc(s => s.TotalViolations, 1)
                .PushEach(s => s.Violations, new[] { suspensionViolation }, slice: -MaxViolationHistory);

            var result = await _mongoDb.ProctoringSessions.UpdateOneAsync(s => s.Id == sessionId, update);
            if (result.MatchedCount > 0 && _attemptSuspender != null && !string.IsNullOrEmpty(session.AttemptId))
            {
                await _attemptSuspender.SuspendAttemptAsync(session.AttemptId, reason);
            }
            if (_cache != null)
            {
                await _cache.RemoveAsync($"proctor:own:{sessionId}");
                await _cache.RemoveAsync($"proctor:hb:{sessionId}");
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> EndSessionAsync(string sessionId)
        {
            var update = Builders<ProctoringSession>.Update
                .Set(s => s.EndedAt, DateTime.UtcNow)
                .Set(s => s.Status, SessionStatus.Completed);

            var result = await _mongoDb.ProctoringSessions.UpdateOneAsync(
                s => s.Id == sessionId && s.Status != SessionStatus.Suspended,
                update);
            if (_cache != null)
            {
                await _cache.RemoveAsync($"proctor:own:{sessionId}");
                await _cache.RemoveAsync($"proctor:hb:{sessionId}");
            }
            if (result.MatchedCount > 0 && _backgroundJobQueue != null)
            {
                await _backgroundJobQueue.EnqueueAsync(
                    BackgroundJobTypes.ProctoringRiskRollup,
                    JsonSerializer.Serialize(new { sessionId }),
                    correlationId: sessionId,
                    idempotencyKey: $"proctor:rollup:end:{sessionId}");
            }
            return result.MatchedCount > 0;
        }

        public sealed class CachedHeartbeatOwnership
        {
            public string StudentId { get; set; } = string.Empty;
            public SessionStatus Status { get; set; }
        }

        public sealed class EphemeralHeartbeatState
        {
            public string SessionId { get; set; } = string.Empty;
            public DateTime LastHeartbeatAtUtc { get; set; }
            public bool? TabFocused { get; set; }
            public bool? CameraActive { get; set; }
            public bool? MicActive { get; set; }
        }

        public async Task<(bool Found, bool Forbidden, string SessionId, string Status, DateTime LastHeartbeatAtUtc, bool CachedInRedis)>
            RecordHeartbeatAsync(
                string sessionId,
                string callerUserId,
                bool isStaff,
                bool? tabFocused,
                bool? cameraActive,
                bool? micActive,
                CancellationToken cancellationToken = default)
        {
            CachedHeartbeatOwnership? ownership;
            if (_cache != null)
            {
                ownership = await _cache.GetOrCreateAsync(
                    $"proctor:own:{sessionId}",
                    async ct => (CachedHeartbeatOwnership?)await _mongoDb.ProctoringSessions
                        .Find(s => s.Id == sessionId)
                        .Project(s => new CachedHeartbeatOwnership { StudentId = s.StudentId, Status = s.Status })
                        .FirstOrDefaultAsync(ct),
                    TimeSpan.FromSeconds(60),
                    cancellationToken);
            }
            else
            {
                ownership = await _mongoDb.ProctoringSessions
                    .Find(s => s.Id == sessionId)
                    .Project(s => new CachedHeartbeatOwnership { StudentId = s.StudentId, Status = s.Status })
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (ownership == null)
                return (false, false, sessionId, string.Empty, default, false);

            if (!isStaff && ownership.StudentId != callerUserId)
                return (true, true, sessionId, ownership.Status.ToString(), default, false);

            var now = DateTime.UtcNow;
            bool cachedInRedis = false;
            if (_cache != null)
            {
                var prev = await _cache.GetAsync<EphemeralHeartbeatState>($"proctor:hb:{sessionId}", cancellationToken);
                var state = new EphemeralHeartbeatState
                {
                    SessionId = sessionId,
                    LastHeartbeatAtUtc = now,
                    TabFocused = tabFocused ?? prev?.TabFocused,
                    CameraActive = cameraActive ?? prev?.CameraActive,
                    MicActive = micActive ?? prev?.MicActive
                };
                await _cache.SetAsync($"proctor:hb:{sessionId}", state, TimeSpan.FromSeconds(90), cancellationToken);
                cachedInRedis = _cache.IsRedisAvailable;

                // Persist heartbeat to MongoDB at most once every 30s (or always if no previous cached heartbeat) to offload write load.
                if (prev == null || (now - prev.LastHeartbeatAtUtc) >= TimeSpan.FromSeconds(30))
                {
                    await _mongoDb.ProctoringSessions.UpdateOneAsync(
                        s => s.Id == sessionId,
                        Builders<ProctoringSession>.Update.Set(s => s.LastHeartbeatAt, now),
                        cancellationToken: cancellationToken);
                }
            }
            else
            {
                await _mongoDb.ProctoringSessions.UpdateOneAsync(
                    s => s.Id == sessionId,
                    Builders<ProctoringSession>.Update.Set(s => s.LastHeartbeatAt, now),
                    cancellationToken: cancellationToken);
            }

            return (true, false, sessionId, ownership.Status.ToString(), now, cachedInRedis);
        }

        public async Task RecalculateSessionRiskSummaryAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            var session = await _mongoDb.ProctoringSessions.Find(s => s.Id == sessionId).FirstOrDefaultAsync(cancellationToken);
            if (session == null) return;

            var logs = await _mongoDb.ViolationLogs
                .Find(v => v.SessionId == sessionId)
                .SortByDescending(v => v.Timestamp)
                .Limit(1000)
                .ToListAsync(cancellationToken);

            var violations = logs.Select(l => new Violation
            {
                Id = l.Id,
                Type = l.Type,
                Severity = l.Severity,
                Description = l.Description,
                SnapshotUrl = l.SnapshotUrl,
                Timestamp = l.Timestamp
            }).ToList();

            var riskScore = ProctoringDomainRules.CalculateRiskScore(violations);
            var riskLevel = ProctoringDomainRules.GetRiskLevel(riskScore);

            var update = Builders<ProctoringSession>.Update
                .Set(s => s.TotalViolations, (int)await _mongoDb.ViolationLogs.CountDocumentsAsync(v => v.SessionId == sessionId, cancellationToken: cancellationToken))
                .Set(s => s.TabSwitchCount, logs.Count(v => v.Type == ViolationType.TabSwitch))
                .Set(s => s.MultipleFacesDetected, logs.Count(v => v.Type == ViolationType.MultipleFaces))
                .Set(s => s.NoFaceDetectedCount, logs.Count(v => v.Type == ViolationType.NoFaceDetected))
                .Set(s => s.SuspiciousMovementCount, logs.Count(v => v.Type == ViolationType.SuspiciousMovement))
                .Set(s => s.AudioAnomaliesCount, logs.Count(v => v.Type == ViolationType.AudioAnomaly))
                .Set(s => s.NetworkDisconnectCount, logs.Count(v => v.Type == ViolationType.NetworkDisconnect))
                .Set(s => s.RiskScore, riskScore)
                .Set(s => s.RiskLevel, riskLevel);

            await _mongoDb.ProctoringSessions.UpdateOneAsync(s => s.Id == sessionId, update, cancellationToken: cancellationToken);
        }

        public static double CalculateRiskScore(ProctoringSession session) =>
            ProctoringDomainRules.CalculateSessionRiskScore(session);

        public static RiskLevel GetRiskLevel(double score) =>
            ProctoringDomainRules.GetRiskLevel(score);
    }
}
