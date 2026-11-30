using Google.Cloud.Storage.V1;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace StorageService.Services
{
    public class GcsStorageService : IStorageService
    {
        private readonly string _bucketName;
        private readonly bool _allowPublicRead;
        private readonly StorageClient _storageClient;

        public GcsStorageService(IConfiguration configuration)
        {
            _bucketName = configuration["GoogleCloud:BucketName"]
                          ?? throw new ArgumentNullException("BucketName missing in appsettings.json");
            _allowPublicRead = configuration.GetValue<bool>("GoogleCloud:PublicRead");
            _storageClient = StorageClient.Create();
        }

        public async Task<string> UploadFileAsync(IFormFile file, string folderName)
        {
            var fileExtension = Path.GetExtension(file.FileName);
            var objectName = $"{folderName}/{Guid.NewGuid()}_{DateTime.UtcNow.Ticks}{fileExtension}";

            await using var readStream = file.OpenReadStream();
            var options = _allowPublicRead
                ? new UploadObjectOptions { PredefinedAcl = PredefinedObjectAcl.PublicRead }
                : null;

            var uploadedObject = await _storageClient.UploadObjectAsync(
                bucket: _bucketName,
                objectName: objectName,
                contentType: file.ContentType,
                source: readStream,
                options: options
            );

            return uploadedObject.MediaLink ?? $"https://storage.googleapis.com/{_bucketName}/{objectName}";
        }

        public async Task<bool> DeleteFileAsync(string fileUrl)
        {
            try
            {
                var prefixToRemove = $"https://storage.googleapis.com/{_bucketName}/";
                if (!fileUrl.StartsWith(prefixToRemove, StringComparison.OrdinalIgnoreCase)) return false;

                var objectName = fileUrl[prefixToRemove.Length..];
                await _storageClient.DeleteObjectAsync(_bucketName, objectName);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
