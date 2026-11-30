using ExamPlatform.BuildingBlocks.Persistence;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using StorageService.Models;

namespace StorageService.Services;

public class MongoDbService : IMongoIndexDefinitionProvider
{
    private readonly IMongoDatabase _database;
    private readonly ILogger<MongoDbService>? _logger;

    public string ModuleName => "StorageService";

    public MongoDbService(
        IConfiguration configuration,
        IMongoClient? mongoClient = null,
        ILogger<MongoDbService>? logger = null)
    {
        var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
        var databaseName = configuration["MongoDb:StorageDatabase"] ?? "exam_storage_db";

        var client = mongoClient ?? new MongoClient(connectionString);
        _database = client.GetDatabase(databaseName);
        _logger = logger;
    }

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
    {
        await MongoIndexHelper.EnsureIndexAsync(MediaAssets, new CreateIndexModel<MediaAsset>(
            Builders<MediaAsset>.IndexKeys.Ascending(a => a.FileUrl),
            new CreateIndexOptions { Unique = true, Name = "idx_media_fileUrl_unique" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(MediaAssets, new CreateIndexModel<MediaAsset>(
            Builders<MediaAsset>.IndexKeys.Ascending(a => a.OwnerId).Descending(a => a.CreatedAt),
            new CreateIndexOptions { Name = "idx_media_owner_createdAt" }), _logger, cancellationToken);
    }

    public IMongoCollection<MediaAsset> MediaAssets => _database.GetCollection<MediaAsset>("media_assets");

    public async Task RecordAssetAsync(MediaAsset asset)
    {
        var normalizedUrl = StripQuery(asset.FileUrl);
        asset.FileUrl = normalizedUrl;
        await MediaAssets.ReplaceOneAsync(
            a => a.FileUrl == normalizedUrl,
            asset,
            new ReplaceOptions { IsUpsert = true });
    }

    public async Task<MediaAsset?> GetAssetByUrlAsync(string fileUrl)
    {
        var normalizedUrl = StripQuery(fileUrl);
        return await MediaAssets.Find(a => a.FileUrl == normalizedUrl).FirstOrDefaultAsync();
    }

    public async Task DeleteAssetRecordAsync(string fileUrl)
    {
        var normalizedUrl = StripQuery(fileUrl);
        await MediaAssets.DeleteOneAsync(a => a.FileUrl == normalizedUrl);
    }

    private static string StripQuery(string rawUrl)
    {
        var trimmed = (rawUrl ?? string.Empty).Trim();
        var qIdx = trimmed.IndexOf('?', StringComparison.Ordinal);
        return qIdx >= 0 ? trimmed[..qIdx] : trimmed;
    }
}
