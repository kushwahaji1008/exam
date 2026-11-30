using ExamPlatform.BuildingBlocks.Security;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ProctoringService.Models
{
    [BsonIgnoreExtraElements]
    public class ProctoringSession : IOwnedResource
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [Required]
        public string AttemptId { get; set; } = string.Empty;

        [Required]
        public string StudentId { get; set; } = string.Empty;

        [Required]
        public string ExamId { get; set; } = string.Empty;

        [BsonIgnore]
        string? IOwnedResource.OwnerId => StudentId;

        public DateTime StartedAt { get; set; } = DateTime.UtcNow;

        public DateTime? EndedAt { get; set; }

        public SessionStatus Status { get; set; } = SessionStatus.Active;

        // Bounded recent violations cache for backwards-compatible session inspection;
        // full unbounded audit history lives in the dedicated proctoring_logs collection.
        public List<Violation> Violations { get; set; } = new();

        public int TotalViolations { get; set; } = 0;

        public int TabSwitchCount { get; set; } = 0;

        public int MultipleFacesDetected { get; set; } = 0;

        public int NoFaceDetectedCount { get; set; } = 0;

        public int SuspiciousMovementCount { get; set; } = 0;

        public int AudioAnomaliesCount { get; set; } = 0;

        public int NetworkDisconnectCount { get; set; } = 0;

        // Risk assessment
        public RiskLevel RiskLevel { get; set; } = RiskLevel.Low;

        public double RiskScore { get; set; } = 0;

        // Bounded recent snapshot metadata cache; image binaries are offloaded to StorageService
        // and full records live in the dedicated proctoring_snapshots collection.
        public List<Snapshot> Snapshots { get; set; } = new();

        public int SnapshotCount { get; set; } = 0;

        public bool IsLiveMonitored { get; set; } = false;

        public string? MonitoredBy { get; set; }

        public DateTime? LastHeartbeatAt { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class Violation
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public ViolationType Type { get; set; }
        public string Description { get; set; } = string.Empty;
        public ViolationSeverity Severity { get; set; }
        public string? SnapshotUrl { get; set; }
        public Dictionary<string, object> Metadata { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public class ProctoringViolationLog
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string SessionId { get; set; } = string.Empty;
        public string AttemptId { get; set; } = string.Empty;
        public string ExamId { get; set; } = string.Empty;
        public string StudentId { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public ViolationType Type { get; set; }
        public string Description { get; set; } = string.Empty;
        public ViolationSeverity Severity { get; set; }
        public string? SnapshotUrl { get; set; }
        public Dictionary<string, object> Metadata { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public class Snapshot
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;

        // Never persisted inside MongoDB proctoring_sessions documents (prevents 16MB BSON bloat)
        [BsonIgnore]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string ImageBase64 { get; set; } = string.Empty;

        public string? StorageUrl { get; set; }
        public string? ContentType { get; set; }
        public long ByteLength { get; set; }
        public SnapshotType Type { get; set; }
        public AIAnalysis? Analysis { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class ProctoringSnapshotRecord
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string SessionId { get; set; } = string.Empty;
        public string AttemptId { get; set; } = string.Empty;
        public string ExamId { get; set; } = string.Empty;
        public string StudentId { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public SnapshotType Type { get; set; }
        public string StorageUrl { get; set; } = string.Empty;
        public string? StorageKey { get; set; }
        public string ContentType { get; set; } = "image/jpeg";
        public long ByteLength { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public AIAnalysis? Analysis { get; set; }
    }

    public class AIAnalysis
    {
        public int FaceCount { get; set; }
        public bool FaceDetected { get; set; }
        public bool MultipleFaces { get; set; }
        public bool LookingAway { get; set; }
        public bool PhoneDetected { get; set; }
        public bool BookDetected { get; set; }
        public double ConfidenceScore { get; set; }
        public List<string> Warnings { get; set; } = new();
    }

    public enum SessionStatus
    {
        Active,
        Completed,
        Flagged,
        Suspended
    }

    public enum ViolationType
    {
        TabSwitch,
        WindowSwitch,
        MultipleFaces,
        NoFaceDetected,
        LookingAway,
        PhoneDetected,
        BookDetected,
        SuspiciousMovement,
        AudioAnomaly,
        FullscreenExit,
        NetworkDisconnect,
        UnauthorizedDevice,
        CopyPasteAttempt,
        RightClickAttempt,
        ScreenRecordingDetected,
        VMDetected
    }

    public enum ViolationSeverity
    {
        Low,
        Medium,
        High,
        Critical
    }

    public enum SnapshotType
    {
        Periodic,
        ViolationTriggered,
        Manual,
        StartOfExam,
        EndOfExam
    }

    public enum RiskLevel
    {
        Low,
        Medium,
        High,
        Critical
    }

    public class StartProctoringRequest
    {
        [Required]
        public string AttemptId { get; set; } = string.Empty;

        [Required]
        public string ExamId { get; set; } = string.Empty;
    }

    public class ReportViolationRequest
    {
        [Required]
        public string SessionId { get; set; } = string.Empty;

        [Required]
        public ViolationType Type { get; set; }

        public string Description { get; set; } = string.Empty;

        public ViolationSeverity Severity { get; set; } = ViolationSeverity.Medium;

        public string? SnapshotBase64 { get; set; }
    }

    public class SubmitSnapshotRequest
    {
        [Required]
        public string SessionId { get; set; } = string.Empty;

        [Required]
        public string ImageBase64 { get; set; } = string.Empty;

        public SnapshotType Type { get; set; } = SnapshotType.Periodic;
    }

    public class ProctoringHeartbeatRequest
    {
        public bool? TabFocused { get; set; }
        public bool? CameraActive { get; set; }
        public bool? MicActive { get; set; }
    }
}
