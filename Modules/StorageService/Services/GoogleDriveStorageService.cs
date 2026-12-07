using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace StorageService.Services
{
    public class GoogleDriveStorageService : IStorageService
    {
        private readonly DriveService? _driveService;
        private readonly string _folderId;
        private readonly bool _allowPublicRead;
        private readonly ILogger<GoogleDriveStorageService> _logger;
        private readonly bool _isConfigured;

        public GoogleDriveStorageService(IConfiguration configuration, ILogger<GoogleDriveStorageService> logger)
        {
            _logger = logger;

            _folderId = configuration["GoogleDrive:FolderId"] ?? string.Empty;
            _allowPublicRead = configuration.GetValue<bool>("GoogleDrive:PublicRead");
            var credentialsPath = configuration["GoogleDrive:CredentialsPath"] ?? string.Empty;

            if (string.IsNullOrEmpty(_folderId) || _folderId.StartsWith("SET_VIA_ENV", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(credentialsPath) || credentialsPath.StartsWith("SET_VIA_ENV", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(credentialsPath))
            {
                _logger.LogWarning("GoogleDriveStorageService: Credentials not configured or file not found at '{Path}'.", credentialsPath);
                _isConfigured = false;
                _driveService = null;
                return;
            }

            try
            {
                GoogleCredential credential;
                using (var stream = new FileStream(credentialsPath, FileMode.Open, FileAccess.Read))
                {
                    credential = CredentialFactory
                        .FromStream<ServiceAccountCredential>(stream)
                        .ToGoogleCredential()
                        .CreateScoped(DriveService.Scope.Drive);
                }

                _driveService = new DriveService(new BaseClientService.Initializer
                {
                    HttpClientInitializer = credential,
                    ApplicationName = "LMS Platform"
                });
                _isConfigured = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GoogleDriveStorageService: Failed to initialize Google Drive client.");
                _isConfigured = false;
                _driveService = null;
            }
        }

        public async Task<string> UploadFileAsync(IFormFile file, string folderName)
        {
            if (!_isConfigured || _driveService == null)
                throw new InvalidOperationException("Google Drive storage is not configured. Set GoogleDrive__FolderId and GoogleDrive__CredentialsPath environment variables.");

            var fileExtension = Path.GetExtension(file.FileName);
            var uniqueFileName = $"{folderName}_{Guid.NewGuid()}_{DateTime.UtcNow.Ticks}{fileExtension}";

            var fileMetadata = new Google.Apis.Drive.v3.Data.File
            {
                Name = uniqueFileName,
                Parents = new List<string> { _folderId }
            };

            string fileId;
            await using (var readStream = file.OpenReadStream())
            {
                var request = _driveService.Files.Create(fileMetadata, readStream, file.ContentType);
                request.Fields = "id, webViewLink, webContentLink";

                var response = await request.UploadAsync();
                if (response.Status == Google.Apis.Upload.UploadStatus.Failed)
                    throw new InvalidOperationException("Google Drive upload failed.");

                fileId = request.ResponseBody?.Id ?? string.Empty;
                if (string.IsNullOrEmpty(fileId))
                    throw new InvalidOperationException("Google Drive upload succeeded without returning a file ID.");
            }

            if (_allowPublicRead || string.Equals(folderName, "profiles", StringComparison.OrdinalIgnoreCase))
            {
                var permission = new Google.Apis.Drive.v3.Data.Permission
                {
                    Type = "anyone",
                    Role = "reader"
                };
                await _driveService.Permissions.Create(permission, fileId).ExecuteAsync();
            }

            return $"https://drive.google.com/uc?id={fileId}";
        }

        public async Task<bool> DeleteFileAsync(string fileUrl)
        {
            if (!_isConfigured || _driveService == null || string.IsNullOrWhiteSpace(fileUrl))
                return false;

            try
            {
                string? fileId = null;
                if (Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri))
                {
                    var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
                    if (query.TryGetValue("id", out var idVals))
                        fileId = idVals.FirstOrDefault();
                }
                else
                {
                    fileId = fileUrl.Split("id=", StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Split('&')[0];
                }
                if (string.IsNullOrWhiteSpace(fileId)) return false;

                await _driveService.Files.Delete(fileId).ExecuteAsync();
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed deleting Google Drive file {FileUrl}.", fileUrl);
                return false;
            }
        }
    }
}
