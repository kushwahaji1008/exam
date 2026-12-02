using System.Security.Claims;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ResultService.Models;
using ResultService.Services;

namespace ResultService.Controllers
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/certificates")]
    public class CertificatesController : ControllerBase
    {
        private sealed class CachedPdfPayload
        {
            public string Base64 { get; set; } = string.Empty;
        }

        private readonly EvaluationService _evalService;
        private readonly IPlatformCache? _cache;
        private readonly ICertificateAccessResolver? _accessResolver;

        public CertificatesController(
            EvaluationService evalService,
            IPlatformCache? cache = null,
            ICertificateAccessResolver? accessResolver = null)
        {
            _evalService = evalService;
            _cache = cache;
            _accessResolver = accessResolver;
        }

        private string? GetUserId() => User.FindFirst("userId")?.Value;
        private bool IsAdmin() => User.IsInRole("Admin") || User.IsInRole("SuperAdmin") || User.IsInRole("System");
        private bool IsStaff() => User.IsInRole("Teacher") || IsAdmin();

        [HttpGet]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> GetAll()
        {
            var certs = await _evalService.GetAllCertificatesAsync();
            if (IsAdmin())
                return Ok(certs);

            var teacherId = GetUserId();
            if (string.IsNullOrWhiteSpace(teacherId)) return Unauthorized();
            if (_accessResolver == null) return Ok(certs);

            var managedExamIds = (await _accessResolver.GetTeacherManagedExamIdsAsync(teacherId))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Ok(certs.Where(c => managedExamIds.Contains(c.ExamId)).ToList());
        }

        [HttpGet("{certificateId}")]
        [Authorize]
        public async Task<IActionResult> GetById(string certificateId)
        {
            var cert = await _evalService.GetCertificateByIdAsync(certificateId);
            if (cert == null) return NotFound(new { message = "Certificate not found" });

            var callerId = GetUserId();
            if (IsAdmin() || cert.UserId == callerId)
                return Ok(cert);

            if (User.IsInRole("Teacher") && !string.IsNullOrWhiteSpace(callerId))
            {
                if (_accessResolver == null || await _accessResolver.CanTeacherManageExamAsync(callerId, cert.ExamId))
                    return Ok(cert);
            }

            return Forbid();
        }

        [HttpPost("generate")]
        [Authorize]
        public async Task<IActionResult> Generate([FromBody] GenerateCertificateRequest req)
        {
            var result = await _evalService.GetResultByIdAsync(req.ResultId);
            if (result == null) return NotFound(new { message = "Result not found." });

            var callerId = GetUserId();
            if (!IsStaff())
            {
                if (result.UserId != callerId) return Forbid();
                if (result.Status != ResultStatus.Published)
                    return BadRequest(new { message = "Certificates are only available after results are published." });
            }
            else if (!IsAdmin())
            {
                if (string.IsNullOrWhiteSpace(callerId)) return Unauthorized();
                if (_accessResolver != null && !await _accessResolver.CanTeacherManageExamAsync(callerId, result.ExamId))
                    return Forbid();
            }

            try
            {
                var cert = await _evalService.GenerateCertificateAsync(req.ResultId, allowCalculatedForStaff: IsStaff());
                return Ok(cert);
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [HttpGet("{certificateId}/download")]
        [Authorize]
        public async Task<IActionResult> Download(string certificateId)
        {
            var cert = await _evalService.GetCertificateByIdAsync(certificateId);
            if (cert == null) return NotFound(new { message = "Certificate not found." });

            var callerId = GetUserId();
            if (!IsAdmin() && cert.UserId != callerId)
            {
                if (!User.IsInRole("Teacher") || string.IsNullOrWhiteSpace(callerId) ||
                    (_accessResolver != null && !await _accessResolver.CanTeacherManageExamAsync(callerId, cert.ExamId)))
                {
                    return Forbid();
                }
            }

            if (_cache != null)
            {
                var cached = await _cache.GetAsync<CachedPdfPayload>($"cert:pdf:{cert.Id}");
                if (cached != null && !string.IsNullOrEmpty(cached.Base64))
                {
                    return File(Convert.FromBase64String(cached.Base64), "application/pdf", $"Certificate_{cert.Id}.pdf");
                }
            }

            var result = await _evalService.GetResultByIdAsync(cert.ResultId);
            var pdfBytes = _evalService.GenerateCertificatePdf(cert, result);
            if (_cache != null)
            {
                await _cache.SetAsync(
                    $"cert:pdf:{cert.Id}",
                    new CachedPdfPayload { Base64 = Convert.ToBase64String(pdfBytes) },
                    TimeSpan.FromMinutes(10));
            }
            return File(pdfBytes, "application/pdf", $"Certificate_{cert.Id}.pdf");
        }

        [HttpGet("{certificateCode}/verify")]
        [AllowAnonymous]
        public async Task<IActionResult> Verify(string certificateCode)
        {
            var cert = await _evalService.VerifyCertificateAsync(certificateCode);
            if (cert == null) return NotFound(new { valid = false, message = "Invalid or fake certificate code." });
            return Ok(new
            {
                valid = true,
                certificate = new
                {
                    cert.Id,
                    cert.ResultId,
                    cert.ExamId,
                    cert.IssuedAt,
                    cert.CertificateUrl,
                    cert.VerificationCode
                }
            });
        }
    }
}
