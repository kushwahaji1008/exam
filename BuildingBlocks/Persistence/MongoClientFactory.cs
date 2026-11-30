using ExamPlatform.BuildingBlocks.Common;
using Microsoft.Extensions.Configuration;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;

namespace ExamPlatform.BuildingBlocks.Persistence;

public sealed class MongoDbPoolOptions
{
    public string ConnectionString { get; set; } = "mongodb://localhost:27017";
    public int MaxConnectionPoolSize { get; set; } = 500;
    public int MinConnectionPoolSize { get; set; } = 5;
    public int WaitQueueTimeoutSeconds { get; set; } = 10;
    public int ServerSelectionTimeoutSeconds { get; set; } = 15;
    public int ConnectTimeoutSeconds { get; set; } = 10;
    public bool UseMajorityWriteConcern { get; set; } = true;
}

/// <summary>
/// Centralized MongoClient factory applying production connection pooling and resilience defaults.
/// </summary>
public static class MongoClientFactory
{
    public static MongoDbPoolOptions ReadOptions(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new MongoDbPoolOptions
        {
            ConnectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017",
            MaxConnectionPoolSize = Clamp(ReadInt(configuration["MongoDb:MaxConnectionPoolSize"], 500), 20, 2000),
            MinConnectionPoolSize = Clamp(ReadInt(configuration["MongoDb:MinConnectionPoolSize"], 5), 0, 250),
            WaitQueueTimeoutSeconds = Clamp(ReadInt(configuration["MongoDb:WaitQueueTimeoutSeconds"], 10), 1, 60),
            ServerSelectionTimeoutSeconds = Clamp(ReadInt(configuration["MongoDb:ServerSelectionTimeoutSeconds"], 15), 1, 60),
            ConnectTimeoutSeconds = Clamp(ReadInt(configuration["MongoDb:ConnectTimeoutSeconds"], 10), 1, 30),
            UseMajorityWriteConcern = ReadBool(configuration["MongoDb:UseMajorityWriteConcern"], true)
        };

        if (options.MinConnectionPoolSize > options.MaxConnectionPoolSize)
            options.MinConnectionPoolSize = options.MaxConnectionPoolSize;

        return options;
    }

    private static readonly HashSet<string> TrackedWriteCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "insert",
        "update",
        "findAndModify",
        "delete",
        "bulkWrite"
    };

    public static IMongoClient CreateClient(MongoDbPoolOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var settings = MongoClientSettings.FromConnectionString(options.ConnectionString);
        settings.MaxConnectionPoolSize = options.MaxConnectionPoolSize;
        settings.MinConnectionPoolSize = options.MinConnectionPoolSize;
        settings.WaitQueueTimeout = TimeSpan.FromSeconds(options.WaitQueueTimeoutSeconds);
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(options.ServerSelectionTimeoutSeconds);
        settings.ConnectTimeout = TimeSpan.FromSeconds(options.ConnectTimeoutSeconds);
        settings.RetryWrites = true;
        settings.RetryReads = true;

        if (options.UseMajorityWriteConcern)
        {
            settings.WriteConcern = WriteConcern.WMajority;
        }

        settings.ClusterConfigurator = builder =>
        {
            builder.Subscribe<CommandSucceededEvent>(e =>
            {
                if (TrackedWriteCommands.Contains(e.CommandName))
                {
                    ExamPlatformTelemetry.RecordMongoWrite(e.CommandName, e.Duration.TotalMilliseconds, succeeded: true);
                }
            });

            builder.Subscribe<CommandFailedEvent>(e =>
            {
                if (TrackedWriteCommands.Contains(e.CommandName))
                {
                    ExamPlatformTelemetry.RecordMongoWrite(e.CommandName, e.Duration.TotalMilliseconds, succeeded: false);
                }
            });
        };

        return new MongoClient(settings);
    }

    private static int ReadInt(string? raw, int fallback) =>
        int.TryParse(raw, out var parsed) ? parsed : fallback;

    private static bool ReadBool(string? raw, bool fallback) =>
        bool.TryParse(raw, out var parsed) ? parsed : fallback;

    private static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));
}
