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
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await collection.Indexes.CreateOneAsync(model, cancellationToken: cancellationToken);
                return;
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
                return;
            }
            catch (MongoCommandException ex) when (ex.Code == 11000)
            {
                logger?.LogError(
                    ex,
                    "Duplicate key prevented unique index creation on {Collection}.{IndexName}. Data deduplication required.",
                    collection.CollectionNamespace.CollectionName,
                    indexName);
                return;
            }
            catch (Exception ex) when (ex is MongoConnectionException or TimeoutException && attempt == 1 && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(500, cancellationToken);
            }
        }
    }
}

/// <summary>
/// Executes all module IMongoIndexDefinitionProvider registrations concurrently in bounded batches at host startup.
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
        await Parallel.ForEachAsync(
            _providers,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken
            },
            async (provider, ct) =>
            {
                try
                {
                    await provider.EnsureIndexesAsync(ct);
                    _logger.LogInformation("Verified MongoDB indexes for module {ModuleName}.", provider.ModuleName);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _readiness.MarkFailed(provider.ModuleName, ex.Message);
                    _logger.LogError(ex, "Failed to verify MongoDB indexes for module {ModuleName}.", provider.ModuleName);
                    throw;
                }
            });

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

    public void MarkFailed(string moduleName, string error)
    {
        _isReady = false;
        _lastError = $"{moduleName}: {error}";
    }
}
