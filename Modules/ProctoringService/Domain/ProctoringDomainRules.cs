using ProctoringService.Models;

namespace ProctoringService.Domain
{
    /// <summary>
    /// Pure domain logic for proctoring frame validation and violation risk scoring.
    /// </summary>
    public static class ProctoringDomainRules
    {
        public const int MaxSnapshotBytes = 5 * 1024 * 1024;
        public const int MinValidImageBytes = 64;

        public static bool TryDecodeImageBase64(string? rawInput, out byte[] bytes, out string contentType, out string extension)
        {
            bytes = Array.Empty<byte>();
            contentType = "image/jpeg";
            extension = ".jpg";

            if (string.IsNullOrWhiteSpace(rawInput))
                return false;

            var payload = rawInput.Trim();
            if (payload.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var commaIndex = payload.IndexOf(',');
                if (commaIndex <= 0 || commaIndex >= payload.Length - 1)
                    return false;

                var header = payload[..commaIndex];
                if (header.Contains("image/png", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = "image/png";
                    extension = ".png";
                }
                else if (header.Contains("image/webp", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = "image/webp";
                    extension = ".webp";
                }

                payload = payload[(commaIndex + 1)..];
            }

            if (payload.Length > 7 * 1024 * 1024)
                return false;

            try
            {
                bytes = Convert.FromBase64String(payload);
            }
            catch (FormatException)
            {
                return false;
            }

            if (bytes.Length < MinValidImageBytes || bytes.Length > MaxSnapshotBytes)
                return false;

            if (IsJpeg(bytes))
            {
                contentType = "image/jpeg";
                extension = ".jpg";
                return true;
            }

            if (IsPng(bytes))
            {
                contentType = "image/png";
                extension = ".png";
                return true;
            }

            if (IsWebp(bytes))
            {
                contentType = "image/webp";
                extension = ".webp";
                return true;
            }

            return false;
        }

        private static bool IsJpeg(ReadOnlySpan<byte> data) =>
            data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

        private static bool IsPng(ReadOnlySpan<byte> data) =>
            data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A;

        private static bool IsWebp(ReadOnlySpan<byte> data) =>
            data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
            && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';

        /// <summary>
        /// Single-source-of-truth risk computation from recorded violations (no counter double-counting).
        /// Transient network drops do not inflate cheating risk.
        /// </summary>
        public static double CalculateRiskScore(IEnumerable<Violation> violations)
        {
            double score = 0;

            foreach (var violation in violations)
            {
                if (violation.Type == ViolationType.NetworkDisconnect)
                    continue;

                double severityWeight = violation.Severity switch
                {
                    ViolationSeverity.Critical => 20,
                    ViolationSeverity.High => 10,
                    ViolationSeverity.Medium => 5,
                    _ => 2
                };

                double categoryWeight = violation.Type switch
                {
                    ViolationType.MultipleFaces => 10,
                    ViolationType.PhoneDetected => 10,
                    ViolationType.ScreenRecordingDetected or ViolationType.VMDetected => 8,
                    ViolationType.UnauthorizedDevice => 6,
                    ViolationType.BookDetected => 5,
                    ViolationType.NoFaceDetected => 3,
                    ViolationType.TabSwitch or ViolationType.WindowSwitch or ViolationType.FullscreenExit => 2,
                    ViolationType.AudioAnomaly => 2,
                    ViolationType.SuspiciousMovement or ViolationType.LookingAway => 1.5,
                    _ => 0
                };

                score += severityWeight + categoryWeight;
            }

            return Math.Round(Math.Min(score, 100), 2, MidpointRounding.AwayFromZero);
        }

        public static double CalculateSessionRiskScore(ProctoringSession session)
        {
            double score = 0;
            score += session.TabSwitchCount * 2;
            score += session.MultipleFacesDetected * 10;
            score += session.NoFaceDetectedCount * 3;
            score += session.SuspiciousMovementCount * 1.5;
            score += session.AudioAnomaliesCount * 2;

            foreach (var violation in session.Violations)
            {
                if (violation.Type == ViolationType.NetworkDisconnect)
                    continue;

                score += violation.Severity switch
                {
                    ViolationSeverity.Critical => 20,
                    ViolationSeverity.High => 10,
                    ViolationSeverity.Medium => 5,
                    _ => 2
                };
            }

            return Math.Round(Math.Min(score, 100), 2, MidpointRounding.AwayFromZero);
        }

        public static RiskLevel GetRiskLevel(double score)
        {
            if (score >= 70) return RiskLevel.Critical;
            if (score >= 40) return RiskLevel.High;
            if (score >= 20) return RiskLevel.Medium;
            return RiskLevel.Low;
        }
    }
}
