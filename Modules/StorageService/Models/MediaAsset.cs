using ExamPlatform.BuildingBlocks.Security;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace StorageService.Models;

[BsonIgnoreExtraElements]
public class MediaAsset : IOwnedResource
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string FileUrl { get; set; } = string.Empty;
    public string Folder { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Provider { get; set; } = "Local";
    public string? LocalStoragePath { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
