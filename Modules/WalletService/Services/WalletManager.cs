using System.Text.Json;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;
using WalletService.Domain;
using WalletService.Models;

namespace WalletService.Services
{
    public class WalletManager
    {
        public const decimal ReferralRewardCoins = 100m;

        private readonly IMongoDatabase _database;
        private readonly IMongoCollection<Wallet> _wallets;
        private readonly IMongoCollection<WalletTransaction> _transactions;
        private readonly IMongoCollection<ReferralRecord> _referrals;
        private readonly IMongoCollection<OutboxMessage> _outbox;
        private readonly IUnitOfWork? _unitOfWork;
        private readonly ILogger<WalletManager>? _logger;
        private readonly IOutboxWakeupSignal? _wakeupSignal;
        private readonly IEventPublisher? _eventPublisher;

        public WalletManager(
            MongoDbService mongoDb,
            IUnitOfWork? unitOfWork = null,
            ILogger<WalletManager>? logger = null,
            IOutboxWakeupSignal? wakeupSignal = null,
            IEventPublisher? eventPublisher = null)
        {
            _database = mongoDb.Database;
            _wallets = mongoDb.Wallets;
            _transactions = mongoDb.WalletTransactions;
            _referrals = mongoDb.Referrals;
            _outbox = mongoDb.WalletOutbox;
            _unitOfWork = unitOfWork;
            _logger = logger;
            _wakeupSignal = wakeupSignal;
            _eventPublisher = eventPublisher;
        }

        public async Task<Wallet> GetBalanceAsync(string userId)
        {
            var existing = await _wallets.Find(w => w.UserId == userId).FirstOrDefaultAsync();
            if (existing != null) return existing;

            var now = DateTime.UtcNow;
            var created = new Wallet
            {
                UserId = userId,
                Balance = 0m,
                CreatedAt = now,
                UpdatedAt = now
            };

            try
            {
                await _wallets.InsertOneAsync(created);
                return created;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                return await _wallets.Find(w => w.UserId == userId).FirstAsync();
            }
        }

        public async Task<(List<WalletTransaction> Items, long Total)> GetTransactionsAsync(
            string userId,
            int page = 1,
            int pageSize = 20,
            string? type = null)
        {
            var safePage = Math.Max(1, page);
            var safeSize = Math.Clamp(pageSize, 1, 100);
            var fb = Builders<WalletTransaction>.Filter;
            var filter = fb.Eq(t => t.UserId, userId);

            if (!string.IsNullOrWhiteSpace(type) &&
                (type.Equals("CREDIT", StringComparison.OrdinalIgnoreCase) ||
                 type.Equals("DEBIT", StringComparison.OrdinalIgnoreCase)))
            {
                filter = fb.And(filter, fb.Eq(t => t.Type, type.Trim().ToUpperInvariant()));
            }

            var total = await _transactions.CountDocumentsAsync(filter);
            var items = await _transactions.Find(filter)
                .SortByDescending(t => t.Timestamp)
                .Skip((safePage - 1) * safeSize)
                .Limit(safeSize)
                .ToListAsync();

            return (items, total);
        }

        private async Task<TResult> ExecuteWithOptionalTransactionAsync<TResult>(
            Func<IClientSessionHandle?, CancellationToken, Task<TResult>> action,
            CancellationToken cancellationToken = default)
        {
            var activeSession = MongoUnitOfWork.CurrentSession;
            if (activeSession != null)
            {
                return await action(activeSession, cancellationToken);
            }

            if (_unitOfWork != null)
            {
                try
                {
                    return await _unitOfWork.ExecuteInTransactionAsync(
                        async ct => await action(MongoUnitOfWork.CurrentSession, ct),
                        cancellationToken);
                }
                catch (Exception ex) when (IsUnsupportedTransactionTopology(ex))
                {
                    _logger?.LogDebug(ex, "MongoDB standalone topology detected; executing WalletManager without replica-set session.");
                }
            }

            return await action(null, cancellationToken);
        }

        private static bool IsUnsupportedTransactionTopology(Exception ex) =>
            ex is NotSupportedException ||
            ex.Message.Contains("Transaction numbers are only allowed on a replica set", StringComparison.OrdinalIgnoreCase);

        // ==========================================
        // DEBIT LOGIC (ACID Transaction + Conditional Balance Check + Ledger + Outbox)
        // ==========================================
        public Task<(bool Success, string Message)> DebitAsync(
            string userId,
            decimal amount,
            string idempotencyKey,
            string referenceId,
            string sourceService,
            string? description = null)
        {
            if (string.IsNullOrWhiteSpace(userId)) return Task.FromResult((false, "User ID is required."));
            var rounded = WalletDomainRules.RoundCoins(amount);
            if (rounded < 0) return Task.FromResult((false, "Debit amount cannot be negative."));
            if (rounded == 0) return Task.FromResult((true, "No payment required."));
            if (string.IsNullOrWhiteSpace(idempotencyKey)) return Task.FromResult((false, "Idempotency key is required."));

            var cleanDesc = string.IsNullOrWhiteSpace(description)
                ? $"Paid for {referenceId} via {sourceService}"
                : description.Trim();

            return ExecuteWithOptionalTransactionAsync(async (session, ct) =>
            {
                var existingTxn = session != null
                    ? await _transactions.Find(session, t => t.UserId == userId && t.IdempotencyKey == idempotencyKey).FirstOrDefaultAsync(ct)
                    : await _transactions.Find(t => t.UserId == userId && t.IdempotencyKey == idempotencyKey).FirstOrDefaultAsync(ct);

                if (existingTxn != null)
                {
                    if (string.Equals(existingTxn.Type, "DEBIT", StringComparison.OrdinalIgnoreCase) &&
                        existingTxn.Amount == rounded)
                    {
                        return (true, "Transaction already processed successfully.");
                    }
                    return (false, "Idempotency key conflict with a different transaction.");
                }

                var now = DateTime.UtcNow;
                var filter = Builders<Wallet>.Filter.And(
                    Builders<Wallet>.Filter.Eq(w => w.UserId, userId),
                    Builders<Wallet>.Filter.Gte(w => w.Balance, rounded));
                var update = Builders<Wallet>.Update
                    .Inc(w => w.Balance, -rounded)
                    .Set(w => w.UpdatedAt, now);

                var updated = session != null
                    ? await _wallets.FindOneAndUpdateAsync(
                        session,
                        filter,
                        update,
                        new FindOneAndUpdateOptions<Wallet> { ReturnDocument = ReturnDocument.After },
                        ct)
                    : await _wallets.FindOneAndUpdateAsync(
                        filter,
                        update,
                        new FindOneAndUpdateOptions<Wallet> { ReturnDocument = ReturnDocument.After },
                        ct);

                if (updated == null)
                {
                    var exists = session != null
                        ? await _wallets.Find(session, w => w.UserId == userId).AnyAsync(ct)
                        : await _wallets.Find(w => w.UserId == userId).AnyAsync(ct);
                    return exists
                        ? (false, "Insufficient coin balance. Earn 100 coins per referral or top up your wallet.")
                        : (false, "Wallet has 0 coins. Earn 100 coins per referral before purchasing.");
                }

                var txn = new WalletTransaction
                {
                    UserId = userId,
                    IdempotencyKey = idempotencyKey,
                    Amount = rounded,
                    Type = "DEBIT",
                    ReferenceId = referenceId,
                    SourceService = sourceService,
                    Description = cleanDesc,
                    Timestamp = now
                };

                var outboxMsg = new OutboxMessage
                {
                    EventType = nameof(WalletDebitedIntegrationEvent),
                    PayloadJson = JsonSerializer.Serialize(new WalletDebitedIntegrationEvent(
                        userId, rounded, referenceId, sourceService, idempotencyKey, now)),
                    IdempotencyKey = $"WALLET_OUTBOX_DEBIT_{userId}_{idempotencyKey}",
                    Status = OutboxMessageStatus.Pending,
                    NextAttemptAtUtc = now,
                    OccurredOnUtc = now
                };

                if (session != null)
                {
                    await _transactions.InsertOneAsync(session, txn, cancellationToken: ct);
                    await _outbox.InsertOneAsync(session, outboxMsg, cancellationToken: ct);
                }
                else
                {
                    try
                    {
                        await _transactions.InsertOneAsync(txn, cancellationToken: ct);
                        await _outbox.InsertOneAsync(outboxMsg, cancellationToken: ct);
                    }
                    catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                    {
                        // Compensate standalone debit increment cleanly if concurrent duplicate won
                        await _wallets.UpdateOneAsync(
                            w => w.UserId == userId,
                            Builders<Wallet>.Update.Inc(w => w.Balance, rounded).Set(w => w.UpdatedAt, DateTime.UtcNow),
                            cancellationToken: ct);
                        return (true, "Transaction already processed successfully.");
                    }
                }

                _wakeupSignal?.Signal("outbox");
                return (true, "Payment successful.");
            });
        }

        // ==========================================
        // CREDIT LOGIC (ACID Transaction + Upsert-Safe + Idempotent)
        // ==========================================
        public async Task<(bool Success, string Message)> CreditAsync(
            string userId,
            decimal amount,
            string idempotencyKey,
            string referenceId,
            string description,
            string sourceService = "InternalSystem")
        {
            if (string.IsNullOrWhiteSpace(userId)) return (false, "User ID is required.");
            var rounded = WalletDomainRules.RoundCoins(amount);
            if (rounded <= 0) return (false, "Credit amount must be greater than zero.");
            if (string.IsNullOrWhiteSpace(idempotencyKey)) return (false, "Idempotency key is required.");

            if (MongoUnitOfWork.CurrentSession == null)
            {
                await GetBalanceAsync(userId);
            }

            return await ExecuteWithOptionalTransactionAsync((session, ct) =>
                CreditInternalAsync(session, userId, rounded, idempotencyKey, referenceId, description, sourceService, ct));
        }

        private async Task<(bool Success, string Message)> CreditInternalAsync(
            IClientSessionHandle? session,
            string userId,
            decimal roundedAmount,
            string idempotencyKey,
            string referenceId,
            string description,
            string sourceService,
            CancellationToken ct)
        {
            var existingTxn = session != null
                ? await _transactions.Find(session, t => t.UserId == userId && t.IdempotencyKey == idempotencyKey).FirstOrDefaultAsync(ct)
                : await _transactions.Find(t => t.UserId == userId && t.IdempotencyKey == idempotencyKey).FirstOrDefaultAsync(ct);

            if (existingTxn != null)
            {
                return (true, "Transaction already processed.");
            }

            var now = DateTime.UtcNow;
            var txn = new WalletTransaction
            {
                UserId = userId,
                IdempotencyKey = idempotencyKey,
                Amount = roundedAmount,
                Type = "CREDIT",
                ReferenceId = referenceId,
                SourceService = sourceService,
                Description = description,
                Timestamp = now
            };

            if (session != null)
            {
                await _transactions.InsertOneAsync(session, txn, cancellationToken: ct);

                var wallet = await _wallets.Find(session, w => w.UserId == userId).FirstOrDefaultAsync(ct);
                if (wallet == null)
                {
                    await _wallets.InsertOneAsync(session, new Wallet
                    {
                        UserId = userId,
                        Balance = roundedAmount,
                        CreatedAt = now,
                        UpdatedAt = now
                    }, cancellationToken: ct);
                }
                else
                {
                    await _wallets.UpdateOneAsync(
                        session,
                        w => w.UserId == userId,
                        Builders<Wallet>.Update.Inc(w => w.Balance, roundedAmount).Set(w => w.UpdatedAt, now),
                        cancellationToken: ct);
                }
            }
            else
            {
                try
                {
                    await _transactions.InsertOneAsync(txn, cancellationToken: ct);
                }
                catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                {
                    return (true, "Transaction already processed.");
                }

                await GetBalanceAsync(userId);
                await _wallets.UpdateOneAsync(
                    w => w.UserId == userId,
                    Builders<Wallet>.Update.Inc(w => w.Balance, roundedAmount).Set(w => w.UpdatedAt, now),
                    cancellationToken: ct);
            }

            return (true, "Coins added successfully.");
        }

        // ==========================================
        // REFERRAL REWARD LOGIC (Atomic Dual 100-Coin Pair in One TX)
        // ==========================================
        public async Task<(bool Success, string Message)> CreditReferralBonusPairAsync(
            string referrerUserId,
            string referrerName,
            string referredUserId,
            string referredName,
            string referredEmail,
            string referralCode)
        {
            if (string.IsNullOrWhiteSpace(referrerUserId) || string.IsNullOrWhiteSpace(referredUserId))
                return (false, "Referrer and referred user IDs are required.");
            if (referrerUserId == referredUserId)
                return (false, "Self-referral is not permitted.");

            var safeCode = string.IsNullOrWhiteSpace(referralCode) ? "REFERRAL" : referralCode.Trim().ToUpperInvariant();
            var friendlyReferred = string.IsNullOrWhiteSpace(referredName) ? referredUserId : referredName.Trim();
            var friendlyReferrer = string.IsNullOrWhiteSpace(referrerName) ? referrerUserId : referrerName.Trim();

            if (MongoUnitOfWork.CurrentSession == null)
            {
                await GetBalanceAsync(referrerUserId);
                await GetBalanceAsync(referredUserId);
            }

            return await ExecuteWithOptionalTransactionAsync(async (session, ct) =>
            {
                var referrerResult = await CreditInternalAsync(
                    session,
                    referrerUserId,
                    ReferralRewardCoins,
                    $"REF_BONUS_REFERRER_{referredUserId}",
                    safeCode,
                    $"Referral reward: {friendlyReferred} joined using your code {safeCode} (+{ReferralRewardCoins} coins)",
                    "ReferralProgram",
                    ct);

                if (!referrerResult.Success)
                    return referrerResult;

                var refereeResult = await CreditInternalAsync(
                    session,
                    referredUserId,
                    ReferralRewardCoins,
                    $"REF_BONUS_REFEREE_{referredUserId}",
                    safeCode,
                    $"Referral welcome bonus from {friendlyReferrer} using code {safeCode} (+{ReferralRewardCoins} coins)",
                    "ReferralProgram",
                    ct);

                if (!refereeResult.Success)
                    return refereeResult;

                var now = DateTime.UtcNow;
                var existingReferral = session != null
                    ? await _referrals.Find(session, r => r.ReferredUserId == referredUserId).AnyAsync(ct)
                    : await _referrals.Find(r => r.ReferredUserId == referredUserId).AnyAsync(ct);

                if (!existingReferral)
                {
                    var record = new ReferralRecord
                    {
                        ReferrerUserId = referrerUserId,
                        ReferrerName = friendlyReferrer,
                        ReferredUserId = referredUserId,
                        ReferredUserName = friendlyReferred,
                        ReferredUserEmail = referredEmail ?? string.Empty,
                        ReferralCode = safeCode,
                        ReferrerCoins = ReferralRewardCoins,
                        ReferredCoins = ReferralRewardCoins,
                        CreatedAt = now
                    };

                    var outboxMsg = new OutboxMessage
                    {
                        EventType = nameof(ReferralRewardedIntegrationEvent),
                        PayloadJson = JsonSerializer.Serialize(new ReferralRewardedIntegrationEvent(
                            referrerUserId, referredUserId, ReferralRewardCoins, safeCode, now)),
                        IdempotencyKey = $"WALLET_OUTBOX_REF_{referredUserId}",
                        Status = OutboxMessageStatus.Pending,
                        NextAttemptAtUtc = now,
                        OccurredOnUtc = now
                    };

                    if (session != null)
                    {
                        await _referrals.InsertOneAsync(session, record, cancellationToken: ct);
                        await _outbox.InsertOneAsync(session, outboxMsg, cancellationToken: ct);
                    }
                    else
                    {
                        try
                        {
                            await _referrals.InsertOneAsync(record, cancellationToken: ct);
                            await _outbox.InsertOneAsync(outboxMsg, cancellationToken: ct);
                        }
                        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                        {
                            // Already recorded idempotently
                        }
                    }
                }

                _wakeupSignal?.Signal("outbox");
                return (true, $"Credited {ReferralRewardCoins} coins to both referrer and new user.");
            });
        }

        public async Task<(List<ReferralRecord> ReferralsAsReferrer, ReferralRecord? ReceivedReferral)> GetReferralDataAsync(string userId)
        {
            var asReferrer = await _referrals
                .Find(r => r.ReferrerUserId == userId)
                .SortByDescending(r => r.CreatedAt)
                .ToListAsync();

            var asReferred = await _referrals
                .Find(r => r.ReferredUserId == userId)
                .FirstOrDefaultAsync();

            return (asReferrer, asReferred);
        }

        public Task<OutboxProcessResult> ProcessOutboxAsync(
            int batchSize = 20,
            TimeSpan? baseRetryDelay = null,
            CancellationToken cancellationToken = default)
        {
            return MongoOutboxProcessor.ProcessBatchAsync(
                _database,
                "wallet_outbox",
                "WalletOutboxWorker",
                async (msg, ct) =>
                {
                    if (string.Equals(msg.EventType, nameof(WalletDebitedIntegrationEvent), StringComparison.Ordinal))
                    {
                        var evt = JsonSerializer.Deserialize<WalletDebitedIntegrationEvent>(msg.PayloadJson)
                            ?? throw new InvalidOperationException($"Invalid WalletDebitedIntegrationEvent for {msg.Id}.");
                        if (_eventPublisher != null)
                            await _eventPublisher.PublishAsync(evt, ct);
                    }
                    else if (string.Equals(msg.EventType, nameof(ReferralRewardedIntegrationEvent), StringComparison.Ordinal))
                    {
                        var evt = JsonSerializer.Deserialize<ReferralRewardedIntegrationEvent>(msg.PayloadJson)
                            ?? throw new InvalidOperationException($"Invalid ReferralRewardedIntegrationEvent for {msg.Id}.");
                        if (_eventPublisher != null)
                            await _eventPublisher.PublishAsync(evt, ct);
                    }
                },
                batchSize: batchSize,
                lockSeconds: 60,
                maxRetries: 5,
                baseRetryDelay: baseRetryDelay,
                logger: _logger,
                cancellationToken: cancellationToken);
        }
    }
}
