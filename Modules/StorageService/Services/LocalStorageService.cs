using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace StorageService.Services
{
    public class LocalStorageService : IStorageService
    {
        private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".pdf"
        };

        private readonly string _contentRootPath;
        private readonly string _rootPath;
        private readonly ILogger<LocalStorageService> _logger;

        public LocalStorageService(IConfiguration configuration, IWebHostEnvironment environment, ILogger<LocalStorageService> logger)
        {
            _logger = logger;

            _contentRootPath = Path.GetFullPath(environment.ContentRootPath);

            // Base wwwroot path resolve karein
            var webRoot = string.IsNullOrWhiteSpace(environment.WebRootPath)
                ? Path.Combine(_contentRootPath, "wwwroot")
                : Path.GetFullPath(environment.WebRootPath);

            webRoot = webRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // Agar host environment ne khud double wwwroot\wwwroot de diya hai to single wwwroot rakhein
            var doubleWebRoot = Path.Combine("wwwroot", "wwwroot");
            if (webRoot.EndsWith(doubleWebRoot, StringComparison.OrdinalIgnoreCase))
            {
                webRoot = webRoot[..^("wwwroot".Length + 1)];
            }

            var configuredRoot = configuration["Storage:LocalRoot"]?.Trim();
            if (string.IsNullOrWhiteSpace(configuredRoot))
            {
                _rootPath = Path.Combine(webRoot, "storage", "uploads");
            }
            else
            {
                var normalized = configuredRoot
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);

                var isQualifiedWindowsPath = OperatingSystem.IsWindows() && Path.IsPathFullyQualified(normalized);

                if (isQualifiedWindowsPath)
                {
                    _rootPath = Path.GetFullPath(normalized);
                }
                else
                {
                    // Leading slashes aur repeated "app\" ya "wwwroot\" prefixes ko loop me strip karein
                    var relative = normalized.TrimStart(Path.DirectorySeparatorChar);
                    var appPrefix = "app" + Path.DirectorySeparatorChar;
                    var wwwrootPrefix = "wwwroot" + Path.DirectorySeparatorChar;

                    bool stripped;
                    do
                    {
                        stripped = false;
                        if (relative.StartsWith(appPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            relative = relative[appPrefix.Length..];
                            stripped = true;
                        }
                        if (relative.StartsWith(wwwrootPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            relative = relative[wwwrootPrefix.Length..];
                            stripped = true;
                        }
                    } while (stripped);

                    _rootPath = Path.GetFullPath(Path.Combine(webRoot, relative));
                }
            }


            Directory.CreateDirectory(_rootPath);
            Directory.CreateDirectory(Path.Combine(_rootPath, "course-materials"));
            Directory.CreateDirectory(Path.Combine(_rootPath, "thumbnails"));
        }

        public string RootPath => _rootPath;

        public (string RelativePath, string FullPath)? GetLocalPathsForUrl(string? fileUrl)
        {
            if (!MediaTicketService.TryParseLocalDownloadPath(fileUrl, out var folder, out var fileName))
                return null;

            var safeFolder = SanitizeSegment(folder, string.Empty);
            if (string.IsNullOrEmpty(safeFolder) || fileName.Contains("..") || Path.GetFileName(fileName) != fileName)
                return null;

            var fullPath = Path.GetFullPath(Path.Combine(_rootPath, safeFolder, fileName));
            var rel = Path.GetRelativePath(_contentRootPath, fullPath).Replace('\\', '/');
            var displayRelative = !rel.StartsWith("..", StringComparison.Ordinal) ? rel : fullPath;
            return (displayRelative, fullPath);
        }

        public async Task<string> UploadFileAsync(IFormFile file, string folderName)
        {
            var safeFolder = SanitizeSegment(folderName, "general");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!AllowedExtensions.Contains(ext))
                throw new InvalidOperationException("Unsupported file extension.");

            var targetFolder = Path.GetFullPath(Path.Combine(_rootPath, safeFolder));
            if (!targetFolder.StartsWith(_rootPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Invalid target folder.");

            Directory.CreateDirectory(targetFolder);

            var uniqueName = $"{Guid.NewGuid():N}_{DateTime.UtcNow.Ticks}{ext}";
            var fullPath = Path.GetFullPath(Path.Combine(targetFolder, uniqueName));
            if (!fullPath.StartsWith(targetFolder, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Invalid file path.");

            await using (var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await file.CopyToAsync(stream);
            }

            _logger.LogInformation("Stored file locally: {Folder}/{FileName} ({Bytes} bytes)", safeFolder, uniqueName, file.Length);
            return $"/api/v1/files/download/{safeFolder}/{uniqueName}";
        }

        public Task<bool> DeleteFileAsync(string fileUrl)
        {
            if (string.IsNullOrWhiteSpace(fileUrl)) return Task.FromResult(false);

            const string prefix = "/api/v1/files/download/";
            var pathPart = fileUrl.Trim();
            var idx = pathPart.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return Task.FromResult(false);

            var relative = pathPart[(idx + prefix.Length)..].TrimStart('/');
            var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return Task.FromResult(false);

            var safeFolder = SanitizeSegment(parts[0], string.Empty);
            var safeFileName = parts[1];
            if (string.IsNullOrEmpty(safeFolder) || safeFileName.Contains("..") || Path.GetFileName(safeFileName) != safeFileName)
                return Task.FromResult(false);

            var fullPath = Path.GetFullPath(Path.Combine(_rootPath, safeFolder, safeFileName));
            if (!fullPath.StartsWith(_rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(false);

            if (!File.Exists(fullPath)) return Task.FromResult(false);

            File.Delete(fullPath);
            return Task.FromResult(true);
        }

        public (bool Found, string FullPath, string ContentType) ResolveDownloadPath(string folder, string fileName)
        {
            var safeFolder = SanitizeSegment(folder, string.Empty);
            if (string.IsNullOrEmpty(safeFolder) ||
                string.IsNullOrWhiteSpace(fileName) ||
                fileName.Contains("..") ||
                Path.GetFileName(fileName) != fileName)
            {
                return (false, string.Empty, string.Empty);
            }

            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            if (!AllowedExtensions.Contains(ext))
                return (false, string.Empty, string.Empty);

            var fullPath = Path.GetFullPath(Path.Combine(_rootPath, safeFolder, fileName));
            if (!fullPath.StartsWith(_rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return (false, string.Empty, string.Empty);

            if (!File.Exists(fullPath))
                return (false, string.Empty, string.Empty);

            var contentType = ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".pdf" => "application/pdf",
                _ => "application/octet-stream"
            };

            return (true, fullPath, contentType);
        }

        private static string SanitizeSegment(string value, string fallback)
        {
            var cleaned = Regex.Replace(value ?? string.Empty, "[^a-zA-Z0-9_-]", "");
            return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
        }
    }
}
