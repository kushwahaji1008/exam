using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StorageService.Models;
using StorageService.Services;

namespace StorageService.Controllers.V1
{
    [ApiController]
    [Route("api/v1/[controller]")]
    [Authorize]
    public class FilesController : ControllerBase
    {
        private readonly IStorageService _storageService;
        private readonly LocalStorageService? _localStorage;
        private readonly MediaTicketService _ticketService;
        private readonly MongoDbService? _mongoDb;
        private readonly IConfiguration? _configuration;
        private readonly IProfileAvatarSyncPort? _avatarSyncPort;

        private static readonly string[] AllowedImageExtensions = { ".jpg", ".jpeg", ".png", ".webp" };
        private static readonly string[] AllowedDocumentExtensions = { ".pdf" };

        private const long MaxProfileImageSize = 200 * 1024; // 200 KB
        private const long MaxThumbnailSize = 500 * 1024;    // 500 KB
        private const long MultipartFormOverhead = 64 * 1024;
        private const long MaxPdfSize = 20 * 1024 * 1024;    // 20 MB

        public FilesController(
            IStorageService storageService,
            MediaTicketService ticketService,
            LocalStorageService? localStorage = null,
            MongoDbService? mongoDb = null,
            IConfiguration? configuration = null,
            IProfileAvatarSyncPort? avatarSyncPort = null)
        {
            _storageService = storageService;
            _ticketService = ticketService;
            _localStorage = localStorage;
            _mongoDb = mongoDb;
            _configuration = configuration;
            _avatarSyncPort = avatarSyncPort;
        }

        private string? GetUserId() =>
            User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        private bool IsAdmin() => User.IsInRole("Admin") || User.IsInRole("SuperAdmin");

        private async Task<(string? Url, IActionResult? Error)> UploadValidatedImageAsync(
            IFormFile? file,
            string folder,
            string ownerUserId,
            long maxSizeBytes,
            string label)
        {
            if (file == null || file.Length == 0) return (null, BadRequest(new { message = "No file uploaded." }));
            if (file.Length > maxSizeBytes)
                return (null, BadRequest(new { message = $"{label} must be under {maxSizeBytes / 1024}KB." }));

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!AllowedImageExtensions.Contains(ext))
                return (null, BadRequest(new { message = "Only JPG, PNG and WEBP are allowed." }));

            if (!await HasValidImageSignatureAsync(file, ext))
                return (null, BadRequest(new { message = "File content does not match declared image format." }));

            var url = await _storageService.UploadFileAsync(file, folder);
            await TrackUploadedAssetAsync(url, folder, file, ownerUserId);
            return (url, null);
        }

        [HttpPost("upload-profile-image")]
        [RequestSizeLimit(MaxProfileImageSize + MultipartFormOverhead)]
        public async Task<IActionResult> UploadProfileImage(IFormFile file)
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

            var (url, error) = await UploadValidatedImageAsync(
                file,
                "profiles",
                userId,
                MaxProfileImageSize,
                "Profile image size");
            if (error != null || url == null) return error ?? BadRequest(new { message = "Upload failed." });

            bool persistedOnProfile = false;
            if (_avatarSyncPort != null)
            {
                persistedOnProfile = await _avatarSyncPort.UpdateUserProfilePictureAsync(userId, url);
            }

            return Ok(new { url, persistedOnProfile, message = "Profile image uploaded successfully." });
        }

        [HttpPost("upload-thumbnail")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        [RequestSizeLimit(MaxThumbnailSize + MultipartFormOverhead)]
        public async Task<IActionResult> UploadThumbnail(IFormFile file)
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

            var (url, error) = await UploadValidatedImageAsync(
                file,
                "thumbnails",
                userId,
                MaxThumbnailSize,
                "Thumbnail image size");
            if (error != null || url == null) return error ?? BadRequest(new { message = "Upload failed." });

            return Ok(new { url, message = "Thumbnail uploaded successfully." });
        }

        [HttpPost("upload-course-pdf")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        [RequestSizeLimit(MaxPdfSize)]
        public async Task<IActionResult> UploadCoursePdf(IFormFile file)
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
            if (file == null || file.Length == 0) return BadRequest(new { message = "No file uploaded." });
            if (file.Length > MaxPdfSize) return BadRequest(new { message = "PDF size exceeds 20MB limit." });

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!AllowedDocumentExtensions.Contains(ext))
                return BadRequest(new { message = "Only PDF files are allowed." });

            if (!await HasValidPdfSignatureAsync(file))
                return BadRequest(new { message = "Invalid PDF file signature." });

            var url = await _storageService.UploadFileAsync(file, "course-materials");
            await TrackUploadedAssetAsync(url, "course-materials", file, userId);

            var parsedName = MediaTicketService.TryParseLocalDownloadPath(url, out _, out var localName)
                ? localName
                : file.FileName;
            var localPaths = _localStorage?.GetLocalPathsForUrl(url);

            return Ok(new
            {
                url,
                fileName = parsedName,
                originalFileName = file.FileName,
                localStoragePath = localPaths?.RelativePath,
                fullLocalPath = localPaths?.FullPath,
                message = "PDF uploaded successfully."
            });
        }

        [HttpPost("upload-course-video")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public IActionResult UploadCourseVideo()
        {
            return BadRequest(new
            {
                message = "Self-hosted video uploads are disabled. Upload course videos to YouTube and attach a valid YouTube URL instead."
            });
        }

        [HttpGet("download/{folder}/{fileName}")]
        [AllowAnonymous]
        public IActionResult DownloadLocalFile(string folder, string fileName, [FromQuery] string? ticket = null)
        {
            if (_localStorage == null) return NotFound();

            bool isPublicImageFolder =
                string.Equals(folder, "profiles", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(folder, "thumbnails", StringComparison.OrdinalIgnoreCase);
            if (!isPublicImageFolder)
            {
                if (!_ticketService.ValidateTicket(ticket, folder, fileName, out var tokenUserId))
                {
                    return Unauthorized(new { message = "A valid signed platform ticket is required to access protected media." });
                }

                if (User.Identity?.IsAuthenticated == true && !IsAdmin())
                {
                    var callerUserId = GetUserId();
                    if (string.IsNullOrWhiteSpace(callerUserId) ||
                        !string.Equals(tokenUserId, callerUserId, StringComparison.Ordinal))
                    {
                        return Forbid();
                    }
                }

                // Block opening protected course PDFs directly in an external browser tab.
                var fetchDest = Request.Headers["Sec-Fetch-Dest"].FirstOrDefault();
                var fetchMode = Request.Headers["Sec-Fetch-Mode"].FirstOrDefault();
                if (string.Equals(fetchDest, "document", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fetchMode, "navigate", StringComparison.OrdinalIgnoreCase))
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        message = "Direct browser navigation is disabled. Please view course materials inside the platform."
                    });
                }
            }

            var (found, fullPath, contentType) = _localStorage.ResolveDownloadPath(folder, fileName);
            if (!found) return NotFound(new { message = "File not found." });

            if (isPublicImageFolder)
            {
                Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
                Response.Headers["Cache-Control"] = "public, max-age=86400";
            }
            else
            {
                Response.Headers["Content-Disposition"] = "inline";
                Response.Headers["Cache-Control"] = "private, no-cache, max-age=0";
                Response.Headers["Pragma"] = "no-cache";
                Response.Headers["X-Content-Type-Options"] = "nosniff";
            }

            if (_configuration?.GetValue<bool>("Storage:UseNginxAccelRedirect") == true)
            {
                var relativePath = Path.GetRelativePath(_localStorage.RootPath, fullPath).Replace('\\', '/');
                Response.Headers["X-Accel-Redirect"] = $"/_internal_storage/{relativePath}";
                Response.ContentType = contentType;
                return Ok();
            }

            return PhysicalFile(fullPath, contentType, enableRangeProcessing: true);
        }

        [HttpDelete("delete-file")]
        public async Task<IActionResult> DeleteFile([FromBody] DeleteFileRequest request)
        {
            var callerUserId = GetUserId();
            if (string.IsNullOrWhiteSpace(callerUserId)) return Unauthorized();

            if (request == null || string.IsNullOrWhiteSpace(request.FileUrl))
                return BadRequest(new { message = "FileUrl is required." });

            if (!IsAdmin())
            {
                if (_mongoDb == null)
                    return Forbid();

                var asset = await _mongoDb.GetAssetByUrlAsync(request.FileUrl);
                if (asset == null || !string.Equals(asset.OwnerId, callerUserId, StringComparison.Ordinal))
                    return Forbid();
            }

            var success = await _storageService.DeleteFileAsync(request.FileUrl);
            if (!success) return NotFound(new { message = "Failed to delete file or file not found." });

            if (_mongoDb != null)
                await _mongoDb.DeleteAssetRecordAsync(request.FileUrl);

            return Ok(new { message = "File deleted successfully." });
        }

        private async Task TrackUploadedAssetAsync(string url, string folder, IFormFile file, string ownerId)
        {
            if (_mongoDb == null) return;

            var parsedName = MediaTicketService.TryParseLocalDownloadPath(url, out _, out var localName)
                ? localName
                : file.FileName;
            var localPaths = _localStorage?.GetLocalPathsForUrl(url);

            await _mongoDb.RecordAssetAsync(new MediaAsset
            {
                FileUrl = url,
                Folder = folder,
                FileName = parsedName,
                OwnerId = ownerId,
                ContentType = file.ContentType ?? "application/octet-stream",
                SizeBytes = file.Length,
                Provider = MediaTicketService.TryParseLocalDownloadPath(url, out _, out _) ? "Local" : "External",
                LocalStoragePath = localPaths?.RelativePath,
                CreatedAt = DateTime.UtcNow
            });
        }

        private static async Task<bool> HasValidImageSignatureAsync(IFormFile file, string ext)
        {
            var header = new byte[12];
            using var stream = file.OpenReadStream();
            int read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false);

            return ext switch
            {
                ".jpg" or ".jpeg" => read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
                ".png" => read >= 8 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
                                    && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A,
                ".webp" => read >= 12 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F'
                                      && header[8] == 'W' && header[9] == 'E' && header[10] == 'B' && header[11] == 'P',
                _ => false
            };
        }

        private static async Task<bool> HasValidPdfSignatureAsync(IFormFile file)
        {
            var header = new byte[1024];
            using var stream = file.OpenReadStream();
            int read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false);
            if (read < 5) return false;
            return header.AsSpan(0, read).IndexOf("%PDF-"u8) >= 0;
        }
    }

    public class DeleteFileRequest
    {
        [Required] public string FileUrl { get; set; } = string.Empty;
    }
}
