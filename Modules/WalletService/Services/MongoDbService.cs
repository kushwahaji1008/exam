using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;
using WalletService.Models;

namespace WalletService.Services
{
    public class MongoDbService : IMongoIndexDefinitionProvider
    {
        private readonly IMongoDatabase _database;
        private readonly ILogger<MongoDbService>? _logger;

        public string ModuleName => "WalletService";

        public MongoDbService(
            IConfiguration configuration,
            IMongoClient? mongoClient = null,
            ILogger<MongoDbService>? logger = null)
        {
            _logger = logger;
            var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
            var databaseName = configuration["MongoDb:WalletDatabase"] ?? "wallet_db";

            var client = mongoClient ?? new MongoClient(connectionString);
            _database = client.GetDatabase(databaseName);
        }

        public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
        {
            await MongoIndexHelper.EnsureIndexAsync(Wallets, new CreateIndexModel<Wallet>(
                Builders<Wallet>.IndexKeys.Ascending(w => w.UserId),
                new CreateIndexOptions { Unique = true, Name = "idx_wallets_userId_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(WalletTransactions, new CreateIndexModel<WalletTransaction>(
                Builders<WalletTransaction>.IndexKeys.Ascending(t => t.UserId).Ascending(t => t.IdempotencyKey),
                new CreateIndexOptions { Unique = true, Name = "idx_wallet_txns_user_idempotency_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(WalletTransactions, new CreateIndexModel<WalletTransaction>(
                Builders<WalletTransaction>.IndexKeys.Ascending(t => t.UserId).Descending(t => t.Timestamp),
                new CreateIndexOptions { Name = "idx_wallet_txns_user_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Referrals, new CreateIndexModel<ReferralRecord>(
                Builders<ReferralRecord>.IndexKeys.Ascending(r => r.ReferredUserId),
                new CreateIndexOptions { Unique = true, Name = "idx_referrals_referred_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Referrals, new CreateIndexModel<ReferralRecord>(
                Builders<ReferralRecord>.IndexKeys.Ascending(r => r.ReferrerUserId).Descending(r => r.CreatedAt),
                new CreateIndexOptions { Name = "idx_referrals_referrer" }), _logger, cancellationToken);

            await MongoOutboxProcessor.EnsureStandardIndexesAsync(
                _database, "wallet_outbox", _logger, cancellationToken);
        }

        public IMongoDatabase Database => _database;
        public IMongoCollection<Wallet> Wallets => _database.GetCollection<Wallet>("wallets");
        public IMongoCollection<WalletTransaction> WalletTransactions => _database.GetCollection<WalletTransaction>("wallet_transactions");
        public IMongoCollection<ReferralRecord> Referrals => _database.GetCollection<ReferralRecord>("referrals");
        public IMongoCollection<OutboxMessage> WalletOutbox => _database.GetCollection<OutboxMessage>("wallet_outbox");
    }
}
