using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace ExamPlatform.BuildingBlocks.Persistence;

public interface IMongoIndexDefinitionProvider
{
    string ModuleName { get; }
    Task EnsureIndexesAsync(CancellationToken cancellationToken = default);
}

public static class MongoIndexHelper
{
    public static async Task EnsureIndexAsync<TDocument>(
        IMongoCollection<TDocument> collection,
        CreateIndexModel<TDocument> model,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var indexName = model.Options?.Name ?? "unnamed";
        try
        {
            await collection.Indexes.CreateOneAsync(model, cancellationToken: cancellationToken);
        }
        catch (MongoCommandException ex) when (ex.Code is 85 or 86)
        {
            // Options/spec mismatch against pre-existing index: surface explicitly in logs rather than silently ignoring.
            logger?.LogWarning(
                ex,
                "Index specification conflict for {Collection}.{IndexName} (Code={Code}). Clean or migrate conflicting index.",
                collection.CollectionNamespace.CollectionName,
                indexName,
                ex.Code);
        }
        catch (MongoCommandException ex) when (ex.Code == 11000)
        {
            logger?.LogError(
                ex,
                "Duplicate key prevented unique index creation on {Collection}.{IndexName}. Data deduplication required.",
                collection.CollectionNamespace.CollectionName,
                indexName);
        }
    }
}

/// <summary>
/// Executes all module IMongoIndexDefinitionProvider registrations asynchronously at host startup.
/// </summary>
public sealed class MongoIndexRegistryHostedService : IHostedService
{
    private readonly IEnumerable<IMongoIndexDefinitionProvider> _providers;
    private readonly ILogger<MongoIndexRegistryHostedService> _logger;
    private readonly MongoIndexReadinessState _readiness;

    public MongoIndexRegistryHostedService(
        IEnumerable<IMongoIndexDefinitionProvider> providers,
        MongoIndexReadinessState readiness,
        ILogger<MongoIndexRegistryHostedService> logger)
    {
        _providers = providers;
        _readiness = readiness;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var provider in _providers)
        {
            try
            {
                await provider.EnsureIndexesAsync(cancellationToken);
                _logger.LogInformation("Verified MongoDB indexes for module {ModuleName}.", provider.ModuleName);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _readiness.MarkFailed(provider.ModuleName, ex.Message);
                _logger.LogError(ex, "Failed to verify MongoDB indexes for module {ModuleName}.", provider.ModuleName);
                throw;
            }
        }

        _readiness.MarkReady();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class MongoIndexReadinessState
{
    private volatile bool _isReady;
    private volatile string? _lastError;

    public bool IsReady => _isReady;
    public string? LastError => _lastError;

    public void MarkReady()
    {
        _lastError = null;
        _isReady = true;
    }

    public void MarkFailed(string module, string error)
    {
        _isReady = false;
        _lastError = $"{module}: {error}";
    }
}
